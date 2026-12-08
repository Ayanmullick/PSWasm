using System.Collections;
using System.Collections.Specialized;

namespace PSWasm.Language;

internal sealed partial class PowerShellWasmAstExecutor
{
    private sealed record PipelineParameterBinding(string CommandName, ParameterDeclarationAst[] Candidates,
        Dictionary<string, object?> InitialValues, Dictionary<string, object?> BoundParameters, ParameterSetSelection? ParameterSets)
    {
        public HashSet<ParameterDeclarationAst> BoundThisRecord { get; } = [];
    }

    private PipelineParameterBinding? CreatePipelineParameterBinding(PowerShellWasmScriptFunction function,
        Dictionary<string, object?> locals, ParameterSetSelection? parameterSets)
    {
        if (!function.Body.UsesCmdletBinding &&
            !function.Parameters.Any(p => p.ValueFromPipeline || p.ValueFromPipelineByPropertyName)) return null;

        var bound = (Dictionary<string, object?>)locals["PSBoundParameters"]!;
        var candidates = function.Parameters.Reverse().Where(p =>
            (p.ValueFromPipeline || p.ValueFromPipelineByPropertyName) && !bound.ContainsKey(p.Name)).ToArray();
        var defaults = candidates.ToDictionary(p => p.Name, p => executionContext.GetRawVariable(p.Name), StringComparer.OrdinalIgnoreCase);
        return new(function.Name, candidates, defaults, bound, parameterSets);
    }

    // Adapt CmdletParameterBinderController's four binding passes. Only eligible, explicitly unbound parameters
    // participate. The local variable is restored between rows while PSBoundParameters retains the last binding.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L3395-L3641
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L4176-L4235
    private async ValueTask<bool> BindPipelineRecordAsync(PipelineParameterBinding binding, object? input, CancellationToken token)
    {
        foreach (var p in binding.BoundThisRecord)
            executionContext.SetParameterVariable(p, binding.InitialValues.GetValueOrDefault(p.Name), retainConstraint: false);
        binding.BoundThisRecord.Clear();
        binding.ParameterSets?.StartRecord();

        foreach (var (byProperty, coerce) in PipelineBindingPasses)
        {
            bool AtPass(ParameterSetAttribute a) => byProperty ? a.ByProperty : a.ByValue;
            var eligible = binding.Candidates.Where(p => !binding.BoundThisRecord.Contains(p) &&
                (binding.ParameterSets?.Allows(p, AtPass) ?? (byProperty ? p.ValueFromPipelineByPropertyName : p.ValueFromPipeline))).ToArray();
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
                    binding.BoundThisRecord.Add(p);
                }
                if (binding.BoundThisRecord.Count > countBeforePass) break;
            }
        }
        if (binding.ParameterSets?.Finish(binding.Candidates, binding.BoundThisRecord.Contains, pipelinePending: false, begin: false) == false)
            return await AmbiguousAsync();
        if (binding.BoundThisRecord.Count != 0)
        {
            var missing = binding.Candidates.Reverse().Where(p => p.IsMandatoryInSet(binding.ParameterSets?.Selected) &&
                !binding.BoundThisRecord.Contains(p)).Select(p => p.Name).ToArray();
            if (missing.Length == 0) return true;
            await WritePipelineBindingErrorAsync(binding, input, "InputObjectMissingMandatory", "ParameterBindingException",
                $"The input object cannot be bound because it did not contain the information required to bind all mandatory parameters:  {string.Join(" ", missing)}", token);
            return false;
        }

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

    private static readonly (bool ByProperty, bool Coerce)[] PipelineBindingPasses =
        [(false, false), (true, false), (false, true), (true, true)];

    private ValueTask WritePipelineBindingErrorAsync(PipelineParameterBinding binding, object? input, string id,
        string exceptionType, string message, CancellationToken token) =>
        executionContext.WritePipelineBindingErrorAsync(binding.CommandName == "&" ? id : id + "," + binding.CommandName,
            exceptionType, message, input, token, scriptParameter: true);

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
