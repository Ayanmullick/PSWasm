using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PSWasm.Language;

// Behavior of PowerShell's literal parameter validation attributes. The browser works with its own
// value representations and constructs only the rules recognized by the parser.
// https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/System.Management.Automation/engine/Attributes.cs
internal sealed record LengthValidation(int Minimum, int Maximum) : ParameterValidationRule
{
    internal override string? ValidateElement(object element)
    {
        if (element is not string text)
            return "The ValidateLength attribute cannot be applied to a parameter that is not a string or string[] parameter. Make the parameter a string or string[] parameter.";
        if (text.Length < Minimum)
            return $"The character length ({text.Length}) of the argument is too short. Specify an argument with a length that is greater than or equal to \"{Minimum}\", and then try the command again.";
        if (text.Length > Maximum)
            return $"The character length of the {text.Length} argument is too long. Shorten the character length of the argument so it is fewer than or equal to \"{Maximum}\" characters, and then try the command again.";
        return null;
    }
}

internal sealed record CountValidation(int Minimum, int Maximum) : ParameterValidationRule
{
    internal override string? Validate(object? value)
    {
        value = PowerShellWasmOutput.AsNull(value);
        return value is null ? CheckCount(0) : ValidateElement(value);
    }

    internal override string? ValidateElement(object element) => element switch
    {
        string text => CheckCount(text.Length),
        PowerShellWasmCustomObject => NotCollection,
        ICollection collection => CheckCount(collection.Count),
        IEnumerable items => CheckCount(items.Cast<object?>().Count()),
        IEnumerator iterator => CheckCount(PowerShellWasmOutput.Enumerate(iterator).Count()),
        _ => NotCollection
    };

    private const string NotCollection = "The ValidateCount attribute cannot be applied to a non-array parameter. Either remove the attribute from the parameter or make the parameter an array parameter.";

    private string? CheckCount(int count)
    {
        if (count >= Minimum && count <= Maximum) return null;
        return Minimum == Maximum
            ? $"The parameter requires exactly {Minimum} value(s) - {count} value(s) were provided."
            : $"The parameter requires at least {Minimum} value(s) and no more than {Maximum} value(s) - {count} value(s) were provided.";
    }
}

internal sealed record PatternValidation(string Pattern, RegexOptions Options, string? ErrorMessage) : ParameterValidationRule
{
    internal override string? ValidateElement(object element)
    {
        string text = element is PowerShellWasmCustomObject
            ? PowerShellWasmAstExecutor.ToInvariantString(element)
            : element.ToString() ?? string.Empty;
        try
        {
            if (Regex.IsMatch(text, Pattern, Options)) return null;
            return string.IsNullOrEmpty(ErrorMessage)
                ? $"The argument \"{text}\" does not match the \"{Pattern}\" pattern. Supply an argument that matches \"{Pattern}\" and try the command again."
                : string.Format(CultureInfo.CurrentCulture, ErrorMessage, text, Pattern);
        }
        catch (RegexParseException error)
        {
            throw PowerShellWasmExceptionTypes.Create("System.Text.RegularExpressions.RegexParseException",
                PowerShellWasmRegexDiagnostics.ParseMessage(Pattern, error));
        }
    }
}

internal enum NullValidationKind { NotNull, NotNullOrEmpty, NotNullOrWhiteSpace }

internal sealed record NullValidation(NullValidationKind Kind) : ParameterValidationRule
{
    private const string Null = "The argument is null. Provide a valid value for the argument, and then try running the command again.";
    private const string Empty = "The argument is null or empty. Provide an argument that is not null or empty, and then try the command again.";
    private const string EmptyCollection = "The argument is null, empty, or an element of the argument collection contains a null value. Supply a collection that does not contain any null values and then try the command again.";
    private const string NullCollection = "The argument has a null value, or an element of the argument collection contains a null value. Provide a collection that does not contain any null values, and then try the command again.";
    private const string WhiteSpace = "The argument is null, empty, or consists of only white-space characters. Provide an argument that contains non white-space characters, and then try the command again.";
    private const string WhiteSpaceCollection = "An element of the argument collection is null, empty, or consists of only white-space characters. Supply a collection that does not contain any those values and then try the command again.";

    internal override string? Validate(object? value)
    {
        value = PowerShellWasmOutput.AsNull(value);
        return value is null ? (Kind == NullValidationKind.NotNull ? Null : Empty) : ValidateElement(value);
    }

    internal override string? ValidateElement(object element)
    {
        if (element is string text) return CheckString(text, inCollection: false);
        if (element is IDictionary table && element is not PowerShellWasmCustomObject)
            return Kind != NullValidationKind.NotNull && table.Count == 0 ? EmptyCollection : null;
        if (element is not IList list) return null;
        if (list.Count == 0 && Kind != NullValidationKind.NotNull) return EmptyCollection;
        foreach (object? item in list)
        {
            if (PowerShellWasmOutput.AsNull(item) is null) return Kind == NullValidationKind.NotNull ? NullCollection : EmptyCollection;
            if (item is string s && CheckString(s, inCollection: true) is { } error) return error;
        }
        return null;
    }

    private string? CheckString(string text, bool inCollection) => Kind switch
    {
        NullValidationKind.NotNullOrWhiteSpace when string.IsNullOrWhiteSpace(text) => inCollection ? WhiteSpaceCollection : WhiteSpace,
        NullValidationKind.NotNullOrEmpty when text.Length == 0 => inCollection ? EmptyCollection : Empty,
        _ => null
    };
}
