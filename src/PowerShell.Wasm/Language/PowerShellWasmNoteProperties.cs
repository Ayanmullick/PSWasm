namespace PSWasm.Language;

// Select-Object attaches PSNoteProperty instances to the output PSObject. A custom object's property
// bag is shared with its aliases. Ordinary base values get a wrapper, leaving the original untouched.
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Select-Object.cs
internal sealed class PowerShellWasmNoteProperties(object value)
{
    internal object Value { get; } = value;
    internal Dictionary<string, object?> Notes { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal static object ForProjection(object value) =>
        value is PowerShellWasmNoteProperties or Dictionary<string, object?> ? value : new PowerShellWasmNoteProperties(value);

    internal static object? Base(object? value) => value is PowerShellWasmNoteProperties view ? view.Value : value;

    internal static object? ForEnumeration(object? value) =>
        value is PowerShellWasmNoteProperties { Value: System.Collections.IEnumerable and not string and not System.Collections.IDictionary
            and not IReadOnlyDictionary<string, object?> or System.Collections.IEnumerator } view ? view.Value : value;

    internal static bool TryAdd(object target, string name, object? value)
    {
        if (target is Dictionary<string, object?> properties) return properties.TryAdd(name, value);
        var view = (PowerShellWasmNoteProperties)target;
        // Keys are not ETS members of a Hashtable, and PowerShell's scalar Count is not an adapted property.
        // Methods may be shadowed by a note, while an adapted property (such as String.Length) may not.
        if (Commands.PowerShellWasmCommandUtilities.TryGetAdaptedProperty(view.Value, name, out _)) return false;
        return view.Notes.TryAdd(name, value);
    }

    public override string ToString() => PowerShellWasmAstExecutor.ToInvariantString(Value);
}
