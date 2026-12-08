using System.Collections;
using System.Globalization;

namespace PSWasm.Language;

// Behavioral guidance: PSCustomObjectConverter creates a custom object from a hashtable instead of retaining its type.
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L1806-L1825
// Browser-safe adaptation: a distinct case-insensitive property bag with member access, without a dictionary indexer or ETS.
internal sealed class PowerShellWasmCustomObject : Dictionary<string, object?>, IFormattable
{
    public PowerShellWasmCustomObject() : base(StringComparer.OrdinalIgnoreCase) { }

    public PowerShellWasmCustomObject(IDictionary properties) : this()
    {
        foreach (DictionaryEntry entry in properties)
        {
            this[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] = entry.Value;
        }
    }

    // PSObject.ToStringEmptyBaseObject applies the composite format to each direct property. A nested
    // PSCustomObject has an empty base string, as does the outer object if a property cannot be formatted.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshObject.cs#L1155-L1187
    public string ToString(string? format, IFormatProvider? provider)
    {
        try { return FormatProperties(this, FormatValue); }
        catch (FormatException) { return string.Empty; }

        string? FormatValue(object? value) => value switch
        {
            PowerShellWasmCustomObject => string.Empty,
            double number => number.ToString(format ?? "G15", provider),
            float number => number.ToString(format ?? "G7", provider),
            IFormattable formattable => formattable.ToString(format, provider),
            _ => value?.ToString()
        };
    }

    internal static string FormatProperties(IReadOnlyDictionary<string, object?> properties, Func<object?, string?> formatValue) =>
        properties.Count == 0 ? string.Empty : "@{" + string.Join("; ", properties.Select(item => item.Key + "=" + formatValue(item.Value))) + "}";
}
