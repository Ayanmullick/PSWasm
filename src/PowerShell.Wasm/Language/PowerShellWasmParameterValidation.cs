using System.Globalization;

namespace PSWasm.Language;

// Adapted from ValidateEnumeratedArgumentsAttribute and ValidateRangeAttribute in PowerShell.
// The browser uses its existing primitive conversion and enumeration rules in place of LanguagePrimitives.
// https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/System.Management.Automation/engine/Attributes.cs#L172-L231
internal abstract record ParameterValidationRule
{
    internal const string NullValueMessage = "The argument is null, empty, or an element of the argument collection contains a null value. " +
        "Supply a collection that does not contain any null values and then try the command again.";
    internal const string NullElementMessage = "The argument is null. Provide a valid value for the argument, and then try running the command again.";

    internal static ParameterValidationRule ConstructionFailure(string attribute, string detail) =>
        new InvalidParameterValidation(new("ExceptionConstructingAttribute", "RuntimeException",
            $"The following exception occurred while constructing the attribute \"{attribute}\": \"{detail}\""));

    internal virtual string? Validate(object? value)
    {
        if (PowerShellWasmOutput.AsNull(value) is null)
            return NullValueMessage;
        foreach (var element in PowerShellWasmAstExecutor.Enumerate(value))
        {
            if (PowerShellWasmOutput.AsNull(element) is not { } item)
                return NullElementMessage;
            if (ValidateElement(item) is { } message) return message;
        }
        return null;
    }

    internal abstract string? ValidateElement(object element);
}

// Literal ValidateSet values use invariant linguistic comparison and a two-argument custom message format.
// https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/System.Management.Automation/engine/Attributes.cs#L1737-L1804
internal sealed record ParameterSetValidation(IReadOnlyList<string> Values, bool IgnoreCase = true, string? ErrorMessage = null) : ParameterValidationRule
{
    internal override string? ValidateElement(object element)
    {
        var text = PowerShellWasmAstExecutor.ToInvariantString(element);
        if (Values.Contains(text, IgnoreCase ? StringComparer.InvariantCultureIgnoreCase : StringComparer.InvariantCulture)) return null;
        var members = string.Join(CultureInfo.CurrentUICulture.TextInfo.ListSeparator, Values);
        if (!string.IsNullOrEmpty(ErrorMessage))
            return string.Format(CultureInfo.CurrentCulture, ErrorMessage, text, members);
        return $"The argument \"{text}\" does not belong to the set \"{members}\" specified by " +
            "the ValidateSet attribute. Supply an argument that is in the set and then try the command again.";
    }
}

internal sealed record ParameterMetadataError(string Id, string Type, string Message);

// Attribute constructors run on first invocation. Keeping the failure in metadata allows definition and parsing to succeed.
internal sealed record InvalidParameterValidation(ParameterMetadataError Error) : ParameterValidationRule
{
    internal override string? ValidateElement(object element) => throw new InvalidOperationException(Error.Message);
}

// PowerShell converts both bounds to their common type once. Argument conversion for comparison is separate
// from conversion to the declared parameter type. An Int32 range can round a Double without changing the parameter.
// https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/System.Management.Automation/engine/Attributes.cs#L970-L1315
internal sealed record ParameterRangeValidation(IComparable Minimum, IComparable Maximum) : ParameterValidationRule
{
    internal static ParameterValidationRule Create(object?[] arguments, string attributeName)
    {
        if (arguments is [{ } value]) return ParameterRangeKindValidation.Create(value, attributeName);
        if (arguments.Length != 2)
            return new InvalidParameterValidation(new("MethodCountCouldNotFindBest", "MethodException",
                $"Cannot find an overload for \".ctor\" and the argument count: \"{arguments.Length}\"."));
        if (arguments[0] is not { } min || arguments[1] is not { } max)
        {
            var name = arguments[0] is null ? "minRange" : "maxRange";
            return ConstructionFailure(attributeName, $"Cannot process argument because the value of argument \"{name}\" is null. " +
                $"Change the value of argument \"{name}\" to a non-null value.");
        }
        if (min.GetType() != max.GetType())
        {
            if (CommonRangeType(min.GetType(), max.GetType()) is not { } type ||
                !TryConvert(min, type, out var low) || !TryConvert(max, type, out var high))
                return new InvalidParameterValidation(new("MinRangeNotTheSameTypeOfMaxRange", "ValidationMetadataException",
                    $"The specified minimum range ({min.GetType().Name}) cannot be accepted because it is not the same type as the specified " +
                    $"maximum range ({max.GetType().Name}). Update the ValidateRange attribute for the parameter."));
            min = low;
            max = high;
        }
        if (min is not IComparable minimum || max is not IComparable maximum)
            return new InvalidParameterValidation(new("MinRangeNotIComparable", "ValidationMetadataException",
                "The specified minimum and maximum range must be comparable."));
        if (minimum.CompareTo(maximum) > 0)
            return new InvalidParameterValidation(new("MaxRangeSmallerThanMinRange", "ValidationMetadataException",
                "The specified maximum range cannot be accepted because it is less than the specified minimum range. Update the ValidateRange attribute for the parameter."));
        return new ParameterRangeValidation(minimum, maximum);
    }

    internal override string? ValidateElement(object element)
    {
        var type = Minimum.GetType();
        if (!TryConvert(element, type, out var converted)) return TypeMismatch(element, type);
        if (Minimum.CompareTo(converted) > 0)
            return $"The {converted} argument is less than the minimum allowed range of {Minimum}. Supply an argument that is greater than or equal to {Minimum} and then try the command again.";
        if (Maximum.CompareTo(converted) < 0)
            return $"The {converted} argument is greater than the maximum allowed range of {Maximum}. Supply an argument that is less than or equal to {Maximum} and then try the command again.";
        return null;
    }

    internal static string TypeMismatch(object element, Type target)
    {
        var type = PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(element);
        var name = type is null ? element.GetType().Name : PowerShellWasmDotNetBridge.GetSimpleTypeName(type);
        return $"The argument cannot be validated because its type \"{name}\" is not the same type ({target.Name}) as the " +
            $"maximum and minimum limits of the parameter. Make sure the argument is of type {target.Name} and then try the command again.";
    }

    internal static bool TryConvert(object input, Type type, out object result)
    {
        result = input;
        if (type == input.GetType()) return true;
        try
        {
            result = PowerShellWasmAstExecutor.CastValue(type.FullName!, input)!;
            return result is not null && result.GetType() == type;
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidCastException or ArgumentException or FormatException or OverflowException)
        {
            return false;
        }
    }

    internal static Type? CommonRangeType(Type left, Type right)
    {
        var a = Type.GetTypeCode(left);
        var b = Type.GetTypeCode(right);
        var signed = IsSigned(a) || IsSigned(b);
        return (TypeCode)Math.Max((int)a, (int)b) switch
        {
            <= TypeCode.Int32 => typeof(int),
            TypeCode.UInt32 => signed ? typeof(double) : typeof(uint),
            TypeCode.Int64 => typeof(long),
            TypeCode.UInt64 => signed ? typeof(double) : typeof(ulong),
            TypeCode.Single or TypeCode.Double => typeof(double),
            TypeCode.Decimal => typeof(decimal),
            _ => null
        };

        static bool IsSigned(TypeCode code) => code is TypeCode.SByte or TypeCode.Int16 or TypeCode.Int32 or TypeCode.Int64;
    }
}

internal enum ParameterRangeKind { Positive, NonNegative, Negative, NonPositive }

internal sealed record ParameterRangeKindValidation(ParameterRangeKind Kind) : ParameterValidationRule
{
    private static readonly string[] Names = Enum.GetNames<ParameterRangeKind>();

    internal static bool TryGetKind(string name, out ParameterRangeKind kind) =>
        Enum.TryParse(name, ignoreCase: true, out kind) && Enum.IsDefined(kind);

    internal static ParameterValidationRule Create(object? value, string attributeName)
    {
        if (value is ParameterRangeKind kind) return new ParameterRangeKindValidation(kind);
        var name = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        if (int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            if (Enum.IsDefined((ParameterRangeKind)number)) return new ParameterRangeKindValidation((ParameterRangeKind)number);
            return ConstructionFailure(attributeName,
                $"Cannot convert value \"{name}\" to type \"System.Management.Automation.ValidateRangeKind\" due to enumeration values that are not valid. " +
                "Specify one of the following enumeration values and try again. The possible enumeration values are \"Positive,NonNegative,Negative,NonPositive\".");
        }
        var matches = Names.Where(item => name.Length != 0 && item.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 1) return new ParameterRangeKindValidation(Enum.Parse<ParameterRangeKind>(matches[0]));
        var reason = matches.Length == 0
            ? $"Unable to match the identifier name {name} to a valid enumerator name. Specify one of the following enumerator names and try again:{Environment.NewLine}{string.Join(", ", Names)}"
            : $"The identifier name {name} cannot be processed because it is either too similar or identical to the following enumerator names: {string.Join(", ", matches)}. Use a more specific identifier name.";
        return ConstructionFailure(attributeName,
            $"Cannot convert value \"{name}\" to type \"System.Management.Automation.ValidateRangeKind\". Error: \"{reason}\"");
    }

    internal override string? ValidateElement(object element)
    {
        int sign;
        if (element is TimeSpan duration) sign = duration.CompareTo(TimeSpan.Zero);
        else
        {
            var type = ParameterRangeValidation.CommonRangeType(typeof(int), element.GetType());
            if (type is null || !ParameterRangeValidation.TryConvert(element, type, out var number))
                return ParameterRangeValidation.TypeMismatch(element, type ?? typeof(int));
            var zero = Convert.ChangeType(0, type, CultureInfo.InvariantCulture);
            sign = ((IComparable)number).CompareTo(zero);
            element = number;
        }
        var relation = Kind switch
        {
            ParameterRangeKind.Positive when sign <= 0 => "greater than",
            ParameterRangeKind.NonNegative when sign < 0 => "greater than or equal to",
            ParameterRangeKind.Negative when sign >= 0 => "less than",
            ParameterRangeKind.NonPositive when sign > 0 => "less than or equal to",
            _ => null
        };
        return relation is null ? null : $"The argument \"{element}\" cannot be validated because its value is not {relation} zero.";
    }
}
