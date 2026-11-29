using System.Collections;
using System.Collections.Specialized;

namespace PSWasm.Language;

internal sealed partial class PowerShellWasmAstExecutor
{
    private sealed record PipelineParameterBinding(string CommandName, ParameterDeclarationAst[] Candidates,
        Dictionary<string, object?> InitialValues, Dictionary<string, object?> BoundParameters)
    {
        public HashSet<ParameterDeclarationAst> BoundThisRecord { get; } = [];
    }

    private PipelineParameterBinding? CreatePipelineParameterBinding(PowerShellWasmScriptFunction function,
        Dictionary<string, object?> locals)
    {
        if (!function.Body.UsesCmdletBinding &&
            !function.Parameters.Any(p => p.ValueFromPipeline || p.ValueFromPipelineByPropertyName)) return null;

        var bound = (Dictionary<string, object?>)locals["PSBoundParameters"]!;
        var candidates = function.Parameters.Reverse().Where(p =>
            (p.ValueFromPipeline || p.ValueFromPipelineByPropertyName) && !bound.ContainsKey(p.Name)).ToArray();
        var defaults = candidates.ToDictionary(p => p.Name, p => executionContext.GetRawVariable(p.Name), StringComparer.OrdinalIgnoreCase);
        return new(function.Name, candidates, defaults, bound);
    }

    // Adapt CmdletParameterBinderController's four binding passes. Only eligible, explicitly unbound parameters
    // participate. The local variable is restored between rows while PSBoundParameters retains the last binding.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L3395-L3641
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L4176-L4235
    private async ValueTask<bool> BindPipelineRecordAsync(PipelineParameterBinding binding, object? input, CancellationToken token)
    {
        foreach (var p in binding.BoundThisRecord)
            executionContext.SetParameterVariable(p, binding.InitialValues.GetValueOrDefault(p.Name), retainConstraint: true);
        binding.BoundThisRecord.Clear();

        foreach (var (byProperty, coerce) in PipelineBindingPasses)
        foreach (var p in binding.Candidates)
        {
            if (binding.BoundThisRecord.Contains(p) || !(byProperty ? p.ValueFromPipelineByPropertyName : p.ValueFromPipeline))
                continue;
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
            catch (Exception e) when (e is InvalidOperationException or InvalidCastException or ArgumentException or FormatException or OverflowException)
            {
                if (!byProperty) continue;
                var detail = e.Message;
                var cause = e.GetBaseException();
                if (cause is FormatException or OverflowException && p.TypeName is { } type &&
                    PowerShellWasmDotNetBridge.TryResolveTypeName(type, out var fullType))
                {
                    // PowerShell reports the original argument, including any characters considered as numeric suffixes.
                    var reason = cause is FormatException && value is string text &&
                        NormalizeCastTypeName(type) is "sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or
                            "long" or "ulong" or "float" or "double" or "decimal" or "bigint"
                        ? $"The input string '{text}' was not in a correct format." : cause.Message;
                    detail = $"Cannot convert value \"{ToInvariantString(value)}\" to type \"{fullType}\". Error: \"{reason}\"";
                }
                await WritePipelineBindingErrorAsync(binding, input, "ParameterArgumentTransformationError",
                    "ParameterBindingArgumentTransformationException",
                    $"Cannot process argument transformation on parameter '{p.Name}'. {detail}", token);
                return false;
            }

            if (GetInvalidSetValue(p, value) is { } invalid)
            {
                var message = $"Cannot validate argument on parameter '{p.Name}'. The argument \"{invalid}\" does not belong to the set " +
                    $"\"{string.Join(",", p.ValidateSet)}\" specified by the ValidateSet attribute. Supply an argument that is in the set and then try the command again.";
                await WritePipelineBindingErrorAsync(binding, input, "ParameterArgumentValidationError", "ParameterBindingValidationException", message, token);
                return false;
            }

            executionContext.SetParameterVariable(p, value, retainConstraint: true);
            binding.BoundParameters[p.Name] = value;
            binding.BoundThisRecord.Add(p);
        }
        if (binding.BoundThisRecord.Count != 0) return true;

        await WritePipelineBindingErrorAsync(binding, input, "InputObjectNotBound", "ParameterBindingException",
            "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
            "or the input and its properties do not match any of the parameters that take pipeline input.", token);
        return false;
    }

    private static readonly (bool ByProperty, bool Coerce)[] PipelineBindingPasses =
        [(false, false), (true, false), (false, true), (true, true)];

    private ValueTask WritePipelineBindingErrorAsync(PipelineParameterBinding binding, object? input, string id,
        string exceptionType, string message, CancellationToken token) =>
        executionContext.WritePipelineBindingErrorAsync(binding.CommandName == "&" ? id : id + "," + binding.CommandName,
            exceptionType, message, input, token);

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
