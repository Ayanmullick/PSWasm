using System.Collections;
using System.Collections.Specialized;

namespace PSWasm.Language;

internal sealed partial class PowerShellWasmAstExecutor
{
    // Adapt CmdletParameterBinderController: remember the argument in named binding order, then evaluate
    // it in a child of the function scope per input. Only existing script values can execute in the browser.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L1117-L1166
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L1216-L1279
    internal sealed record DelayedArgument(ParameterDeclarationAst Parameter, PowerShellWasmScriptBlock Script)
    {
        public override string ToString() => Script.ToString();
    }

    private static bool NeedsDelayBinding(ParameterDeclarationAst parameter) =>
        NormalizeCastTypeName(parameter.TypeName ?? "object") is not ("object" or "object[]" or "scriptblock" or
            "scriptblock[]" or "system.management.automation.scriptblock" or "system.management.automation.scriptblock[]");

    private sealed record PipelineParameterBinding(string CommandName, ParameterDeclarationAst[] Candidates,
        Dictionary<string, object?> InitialValues, Dictionary<string, object?> BoundParameters, ParameterSetSelection? ParameterSets)
    {
        public List<ParameterDeclarationAst> Unbound { get; } = [.. Candidates];
        public List<ParameterDeclarationAst> BoundThisRecord { get; } = [];
        public DelayedArgument[] Delayed { get; } = BoundParameters.Values.OfType<DelayedArgument>().ToArray();

        // Native binding scans unbound parameters backwards and appends restored ones in binding order.
        // This affects which values reach $PSBoundParameters before a later parameter rejects the row.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L4176-L4251
        public void Restore(PowerShellWasmExecutionContext context)
        {
            foreach (var p in BoundThisRecord)
            {
                context.SetParameterVariable(p, InitialValues[p.Name], retainConstraint: false);
                Unbound.Add(p);
            }
            BoundThisRecord.Clear();
        }
    }

    private PipelineParameterBinding? CreatePipelineParameterBinding(PowerShellWasmScriptFunction function,
        Dictionary<string, object?> locals, ParameterSetSelection? parameterSets)
    {
        if (!function.Body.UsesCmdletBinding &&
            !function.Parameters.Any(p => p.ValueFromPipeline || p.ValueFromPipelineByPropertyName)) return null;

        var bound = (Dictionary<string, object?>)locals["PSBoundParameters"]!;
        var candidates = function.Parameters.Where(p =>
            (p.ValueFromPipeline || p.ValueFromPipelineByPropertyName) && !bound.ContainsKey(p.Name)).ToArray();
        var defaults = candidates.ToDictionary(p => p.Name, p => executionContext.GetRawVariable(p.Name), StringComparer.OrdinalIgnoreCase);
        return new(function.Name, candidates, defaults, bound, parameterSets);
    }

    // A binding failure restores the local values even for the last record, before end can observe them.
    // The separate mandatory check follows successful binding and preserves the properties that did bind.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L3147-L3217
    private async ValueTask<bool> BindPipelineRecordAsync(PipelineParameterBinding binding, object? input, CancellationToken token)
    {
        var bound = false;
        try { bound = await TryBindPipelineParametersAsync(binding, input, token); }
        finally { if (!bound) binding.Restore(executionContext); }
        if (!bound) return false;

        var missing = binding.Unbound.Where(p => p.IsMandatoryInSet(binding.ParameterSets?.Selected)).Select(p => p.Name).ToArray();
        if (missing.Length == 0) return true;
        await WritePipelineBindingErrorAsync(binding, input, "InputObjectMissingMandatory", "ParameterBindingException",
            $"The input object cannot be bound because it did not contain the information required to bind all mandatory parameters:  {string.Join(" ", missing)}", token);
        return false;
    }

    // Adapt CmdletParameterBinderController's four binding passes.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L3395-L3641
    private async ValueTask<bool> TryBindPipelineParametersAsync(PipelineParameterBinding binding, object? input, CancellationToken token)
    {
        // Delayed arguments precede the normal pipeline passes. The last successful value stays bound in end.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L3161-L3180
        foreach (var argument in binding.Delayed)
            if (!await BindDelayedArgumentAsync(binding, argument, input, token)) return false;

        binding.Restore(executionContext);
        binding.ParameterSets?.StartRecord();

        foreach (var (byProperty, coerce) in PipelineBindingPasses)
        {
            bool AtPass(ParameterSetAttribute a) => byProperty ? a.ByProperty : a.ByValue;
            var eligible = binding.Unbound.Where(p => binding.ParameterSets?.Allows(p, AtPass) ??
                (byProperty ? p.ValueFromPipelineByPropertyName : p.ValueFromPipeline)).ToArray();
            Array.Reverse(eligible);
            foreach (var group in binding.ParameterSets?.PipelineGroups(eligible, AtPass) ?? [eligible])
            {
                var countBeforePass = binding.BoundThisRecord.Count;
                foreach (var p in group)
                {
                    var value = input;
                    if (byProperty && !TryGetPipelineProperty(input, p, out value)) continue;

                    var original = value;
                    try
                    {
                        if (!coerce && p.TypeName is not null)
                        {
                            if (!TryBindParameterWithoutCoercion(p.TypeName, ref original, out value)) continue;
                        }
                        else if (coerce)
                        {
                            // A pipeline array cannot be coerced into a scalar string as if it were command-line text.
                            if (value is IList && NormalizeCastTypeName(p.TypeName ?? "object") == "string")
                                throw new InvalidCastException("Cannot convert value to type System.String.");
                            value = ConvertParameterValue(p, value, hasValue: true);
                        }
                    }
                    catch (Exception e) when (IsParameterConversionError(e))
                    {
                        if (!byProperty) continue;
                        await WritePipelineBindingErrorAsync(binding, input, "ParameterArgumentTransformationError",
                            "ParameterBindingArgumentTransformationException", ParameterTransformationError(p, value, e), token);
                        return false;
                    }

                    if (binding.ParameterSets?.Narrow(p, AtPass) == false) return await AmbiguousAsync();
                    if (!await SetPipelineArgumentAsync(binding, p, input, value, token)) return false;
                    binding.Unbound.Remove(p);
                    binding.BoundThisRecord.Add(p);
                }
                if (binding.BoundThisRecord.Count > countBeforePass) break;
            }
        }
        if (binding.ParameterSets?.Finish(binding.Candidates, binding.BoundThisRecord.Contains, pipelinePending: false, begin: false) == false)
            return await AmbiguousAsync();
        if (binding.BoundThisRecord.Count != 0 || binding.Delayed.Length != 0) return true;

        await WritePipelineBindingErrorAsync(binding, input, "InputObjectNotBound", "ParameterBindingException",
            "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
            "or the input and its properties do not match any of the parameters that take pipeline input.", token);
        return false;

        async ValueTask<bool> AmbiguousAsync()
        {
            await WritePipelineBindingErrorAsync(binding, input, "AmbiguousParameterSet", "ParameterBindingException", AmbiguousSetMessage, token);
            return false;
        }
    }

    // ScriptBlock.DoInvoke receives the record as both $_ and $input, without positional arguments.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L3660-L3765
    private async ValueTask<bool> BindDelayedArgumentAsync(PipelineParameterBinding binding, DelayedArgument argument,
        object? input, CancellationToken token)
    {
        var p = argument.Parameter;
        IReadOnlyList<object?> output;
        try
        {
            output = await argument.Script.InvokeCallbackAsync(input, [], null, PowerShellWasmScriptBlockInvocation.DelayBinding, token);
        }
        catch (Exception error) when (error is not (OperationCanceledException or ControlFlowException))
        {
            await WritePipelineBindingErrorAsync(binding, input, "ScriptBlockArgumentInvocationFailed", "ParameterBindingException",
                $"The input to the script block for parameter '{p.Name}' failed. {error.Message}", token);
            return false;
        }
        if (output.Count == 0)
        {
            await WritePipelineBindingErrorAsync(binding, input, "ScriptBlockArgumentNoOutput", "ParameterBindingException",
                $"Cannot evaluate parameter '{p.Name}' because its argument input did not produce any output.", token);
            return false;
        }

        object? value = output.Count == 1 ? output[0] : output;
        try { value = ConvertParameterValue(p, value, hasValue: true); }
        catch (Exception error) when (IsParameterConversionError(error))
        {
            await WritePipelineBindingErrorAsync(binding, input, "ParameterArgumentTransformationError",
                "ParameterBindingArgumentTransformationException", ParameterTransformationError(p, value, error), token);
            return false;
        }
        return await SetPipelineArgumentAsync(binding, p, input, value, token);
    }

    private async ValueTask<bool> SetPipelineArgumentAsync(PipelineParameterBinding binding, ParameterDeclarationAst p,
        object? input, object? value, CancellationToken token)
    {
        if (await ParameterValidationErrorAsync(p, value, token) is { } validation)
        {
            await WritePipelineValidationErrorAsync(binding, p, input, validation.Message, token, validation.Cause);
            return false;
        }
        if (MandatoryArgumentError(p, value) is { } mandatory)
        {
            await WritePipelineBindingErrorAsync(binding, input, mandatory.Id, "ParameterBindingValidationException", mandatory.Message, token);
            return false;
        }
        executionContext.SetParameterVariable(p, value, retainConstraint: false);
        binding.BoundParameters[p.Name] = value;
        return true;
    }

    private static readonly (bool ByProperty, bool Coerce)[] PipelineBindingPasses =
        [(false, false), (true, false), (false, true), (true, true)];

    private ValueTask WritePipelineBindingErrorAsync(PipelineParameterBinding binding, object? input, string id,
        string exceptionType, string message, CancellationToken token)
    {
        var category = exceptionType == "ParameterBindingException" ? "InvalidArgument" : "InvalidData";
        var error = executionContext.CreateParameterBindingError(binding.CommandName, id, exceptionType, message, input, category);
        return executionContext.WritePipelineBindingErrorAsync(binding.CommandName == "&" ? id : id + "," + binding.CommandName,
            exceptionType, message, input, token, scriptParameter: true, sourceError: error);
    }

    private InvalidOperationException ValidationBindingError(string? commandName, ParameterDeclarationAst parameter,
        object? target, string message, Exception? cause = null)
    {
        var prefix = $"Cannot validate argument on parameter '{parameter.Name}'. ";
        cause ??= PowerShellWasmExceptionTypes.Create("System.Management.Automation.ValidationMetadataException",
            message.StartsWith(prefix, StringComparison.Ordinal) ? message[prefix.Length..] : message);
        return executionContext.CreateValidationBindingError(commandName, message, cause, target);
    }

    private ValueTask WritePipelineValidationErrorAsync(PipelineParameterBinding binding, ParameterDeclarationAst parameter,
        object? input, string message, CancellationToken token, Exception? cause = null)
    {
        var error = ValidationBindingError(binding.CommandName, parameter, input, message, cause);
        return executionContext.WritePipelineBindingErrorAsync(binding.CommandName == "&" ? "ParameterArgumentValidationError" :
            "ParameterArgumentValidationError," + binding.CommandName, "ParameterBindingValidationException", message, input,
            token, scriptParameter: true, sourceError: error);
    }

    private static bool TryGetPipelineProperty(object? input, ParameterDeclarationAst parameter, out object? value)
    {
        if (TryReadProperty(parameter.Name, out value)) return true;
        foreach (var alias in parameter.Aliases)
            if (TryReadProperty(alias, out value)) return true;
        return false;

        bool TryReadProperty(string name, out object? result)
        {
            result = null;
            if (input is null) return false;
            if (input is PowerShellWasmCustomObject record) return record.TryGetValue(name, out result);
            // A hashtable's data keys are not ETS properties. Browser command records expose their property bags.
            if (input is Hashtable or OrderedDictionary)
                return (PowerShellWasmDotNetBridge.TryGetInstanceMember(input, name, out result) ||
                    TryGetCollectionProperty(input, name, out result)) && result is not PowerShellWasmDotNetMethod;
            return TryGetDirectMemberAccess(input, name, out result) && result is not PowerShellWasmDotNetMethod;
        }
    }
}
