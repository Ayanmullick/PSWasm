using System.Collections;
using System.Globalization;

namespace PSWasm.Language;

// Behavioral guidance: PSCustomObjectConverter creates a custom object from a hashtable instead of retaining its type.
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L1806-L1825
// Browser-safe adaptation: a case-insensitive property bag without a dictionary indexer or arbitrary CLR members.
internal sealed class PowerShellWasmCustomObject : Dictionary<string, object?>, IFormattable
{
    public PowerShellWasmCustomObject() : base(StringComparer.OrdinalIgnoreCase) { }

    // The browser host displays CSV rows and Select-Object projections in compact record form.
    // Language conversion and member access are the same as for any other custom object.
    internal bool UseCompactDisplay { get; init; }

    // PSObject.Properties lets a page discover columns in a custom object or imported row.
    // Project only the stored names and values, without inspecting CLR metadata or invoking getters.
    // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/MshObject.cs#L751-L768
    internal sealed class Properties(Dictionary<string, object?> fields) : IEnumerable
    {
        private static PowerShellWasmCustomObject Describe(KeyValuePair<string, object?> field) =>
            new() { ["Name"] = field.Key, ["Value"] = field.Value };

        public IEnumerator GetEnumerator()
        {
            foreach (var field in fields) yield return Describe(field);
        }

        internal object? Find(string name)
        {
            foreach (var field in fields)
                if (name.Equals(field.Key, StringComparison.OrdinalIgnoreCase)) return Describe(field);
            return null;
        }
    }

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
