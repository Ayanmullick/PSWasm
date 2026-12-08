using System.Collections;
using System.Collections.Specialized;

namespace PSWasm.Language;

// ConvertFrom-Json -AsHashtable returns a Hashtable with ordered enumeration and case-sensitive keys.
// https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/JsonObject.cs#L345-L396
internal sealed class PowerShellWasmOrderedHashtable : Hashtable, IEnumerable
{
    internal const string TypeName = "System.Management.Automation.OrderedHashtable";
    private readonly OrderedDictionary entries = new();

    public override object? this[object key] { get => entries[key]; set => entries[key] = value; }
    public override int Count => entries.Count;
    public override ICollection Keys => entries.Keys;
    public override ICollection Values => entries.Values;
    public override void Add(object key, object? value) => entries.Add(key, value);
    public override void Clear() => entries.Clear();
    public override bool Contains(object key) => entries.Contains(key);
    public override bool ContainsKey(object key) => entries.Contains(key);
    public override bool ContainsValue(object? value) => entries.Values.Cast<object?>().Contains(value);
    public override void Remove(object key) => entries.Remove(key);
    public override IDictionaryEnumerator GetEnumerator() => entries.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public override void CopyTo(Array array, int arrayIndex) => entries.CopyTo(array, arrayIndex);
    public override string ToString() => TypeName;

    public override object Clone()
    {
        var copy = new PowerShellWasmOrderedHashtable();
        foreach (DictionaryEntry entry in entries) copy.Add(entry.Key, entry.Value);
        return copy;
    }
}
