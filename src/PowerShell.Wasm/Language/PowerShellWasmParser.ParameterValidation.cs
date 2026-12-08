using System.Globalization;
using System.Text.RegularExpressions;

namespace PSWasm.Language;

public sealed partial class PowerShellWasmParser
{
    // Construct allowlisted PowerShell parameter attributes from their literal metadata, without reflection.
    // Invalid constructors and property values are reported when the function's metadata is requested.
    // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/System.Management.Automation/engine/Attributes.cs
    private static ParameterValidationRule? ReadAdditionalValidationRule(string name, IReadOnlyList<PowerShellWasmToken> tokens, int start, int end)
    {
        var kind = name.ToLowerInvariant();
        int expected = kind switch
        {
            "validatenotnull" or "validatenotnullorempty" or "validatenotnullorwhitespace" => 0,
            "validatepattern" or "validatescript" => 1,
            "validatelength" or "validatecount" => 2,
            _ => -1
        };
        if (expected < 0)
        {
            if (!name.StartsWith("Validate", StringComparison.OrdinalIgnoreCase)) return null;
            return kind is "validatedrive" or "validateuserdrive" or "validatetrusteddata"
                ? new InvalidParameterValidation(new("UnsupportedValidationAttribute", "RuntimeException",
                    $"The {name} validation attribute is unavailable in this browser runtime."))
                : new InvalidParameterValidation(new("CustomAttributeTypeNotFound", "RuntimeException",
                    $"Cannot find the type for custom attribute '{name}'. Make sure that the assembly that contains this type is loaded."));
        }

        var positional = new List<object?>();
        var properties = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var parts in ReadAttributeArguments(tokens, start, end))
        {
            if (parts[0].Kind != PowerShellWasmTokenKind.Identifier)
            {
                positional.Add(kind == "validatescript" && parts[0].Kind == PowerShellWasmTokenKind.LBrace
                    ? ParseExpression(parts) : ReadValidationConstant(parts));
                continue;
            }

            var property = parts[0].Text;
            var value = parts.Length == 1 ? true : ReadValidationConstant(parts[2..]);
            if (!properties.TryAdd(property, value))
                throw new InvalidOperationException($"Duplicate {name} attribute argument '{property}'.");
        }
        if (positional.Count != expected)
            return new InvalidParameterValidation(new("MethodCountCouldNotFindBest", expected == 0 ? "RuntimeException" : "MethodException",
                $"Cannot find an overload for \".ctor\" and the argument count: \"{positional.Count}\"."));

        foreach (string property in properties.Keys)
        {
            if (kind == "validatescript" && property.Equals("ErrorMessage", StringComparison.OrdinalIgnoreCase)) continue;
            if (kind == "validatepattern" && (property.Equals("Options", StringComparison.OrdinalIgnoreCase) ||
                property.Equals("ErrorMessage", StringComparison.OrdinalIgnoreCase))) continue;
            return new InvalidParameterValidation(new("PropertyNotFoundForType", "RuntimeException",
                $"Property '{property}' cannot be found for type 'System.Management.Automation.{name}Attribute'."));
        }

        return kind switch
        {
            "validatenotnull" => new NullValidation(NullValidationKind.NotNull),
            "validatenotnullorempty" => new NullValidation(NullValidationKind.NotNullOrEmpty),
            "validatenotnullorwhitespace" => new NullValidation(NullValidationKind.NotNullOrWhiteSpace),
            "validatepattern" => CreatePatternValidation(name, positional[0], properties),
            "validatescript" => CreateScriptValidation(name, positional[0], properties.GetValueOrDefault("ErrorMessage")),
            _ => CreateSizeValidation(name, kind == "validatelength", positional)
        };
    }

    private static ParameterValidationRule CreateScriptValidation(string name, object? value, object? message)
    {
        if (value is ScriptBlockExpressionAst block)
            return new ParameterScriptValidation(block, PowerShellWasmAstExecutor.ToInvariantString(message));
        var detail = value is null
            ? "Cannot process argument because the value of argument \"scriptBlock\" is not valid. Change the value of the \"scriptBlock\" argument and run the operation again."
            : $"Cannot convert the \"{value}\" value of type \"{value.GetType().FullName}\" to type \"System.Management.Automation.ScriptBlock\".";
        return ParameterValidationRule.ConstructionFailure(name, detail);
    }

    private static ParameterValidationRule CreateSizeValidation(string name, bool length, List<object?> bounds)
    {
        var limits = new int[2];
        for (int i = 0; i < limits.Length; i++)
        {
            var bound = bounds[i];
            try { limits[i] = (int)PowerShellWasmAstExecutor.CastValue("int", bound)!; }
            catch (Exception error) when (error is InvalidOperationException or InvalidCastException or FormatException or OverflowException or ArgumentException)
            {
                var diagnostic = PowerShellWasmAstExecutor.PrimitiveCastDiagnostic(bound, "System.Int32", error.GetBaseException());
                return ParameterValidationRule.ConstructionFailure(name, diagnostic.Message);
            }
            if (i == 0 ? limits[i] >= 0 : limits[i] > 0) continue;
            var arg = i == 0 ? "minLength" : "maxLength";
            return ParameterValidationRule.ConstructionFailure(name,
                $"Cannot process argument because the value of argument \"{arg}\" is out of range. Change argument \"{arg}\" to a value that is within range. " +
                $"(Parameter '{arg}'){Environment.NewLine}Actual value was {limits[i]}.");
        }

        var min = limits[0];
        var max = limits[1];
        if (min > max)
        {
            return length
                ? new InvalidParameterValidation(new("ValidateLengthMaxLengthSmallerThanMinLength", "ValidationMetadataException",
                    "The specified maximum character length of the argument is shorter than the specified minimum argument character length. Update the ValidateLength attribute for the parameter."))
                : new InvalidParameterValidation(new("ValidateRangeMaxLengthSmallerThanMinLength", "ValidationMetadataException",
                    "The specified maximum number of arguments for a parameter is fewer than the specified minimum number of arguments. Update the ValidateCount attribute for the parameter."));
        }
        return length ? new LengthValidation(min, max) : new CountValidation(min, max);
    }

    private static ParameterValidationRule CreatePatternValidation(string name, object? expression, Dictionary<string, object?> properties)
    {
        var pattern = PowerShellWasmAstExecutor.ToInvariantString(expression);
        if (pattern.Length == 0)
            return ParameterValidationRule.ConstructionFailure(name,
                "Cannot process argument because the value of argument \"regexPattern\" is not valid. Change the value of the \"regexPattern\" argument and run the operation again.");

        var options = RegexOptions.IgnoreCase;
        if (properties.TryGetValue("Options", out var rawOptions))
        {
            try
            {
                PowerShellWasmDotNetBridge.TryCast("System.Text.RegularExpressions.RegexOptions", rawOptions, out var cast);
                options = (RegexOptions)cast!;
            }
            catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
            {
                var names = string.Join(", ", Enum.GetNames<RegexOptions>());
                return new InvalidParameterValidation(new("PropertyAssignmentException", "RuntimeException",
                    $"Cannot convert value \"{rawOptions}\" to type \"System.Text.RegularExpressions.RegexOptions\". Error: \"Unable to match the identifier name {rawOptions} to a valid enumerator name. Specify one of the following enumerator names and try again:{Environment.NewLine}{names}\""));
            }
        }
        properties.TryGetValue("ErrorMessage", out var message);
        return new PatternValidation(pattern, options, Convert.ToString(message, CultureInfo.InvariantCulture));
    }
}
