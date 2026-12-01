namespace PSWasm.Language;

// Mirrors SwitchParameter's value, Boolean conversion, equality, and display without loading the desktop engine.
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshCmdlet.cs#L75-L165
internal readonly struct PowerShellWasmSwitchParameter(bool isPresent)
{
    internal bool IsPresent { get; } = isPresent;

    internal static PowerShellWasmSwitchParameter FromValue(object? value) => value switch
    {
        null => default,
        bool present => new(present),
        PowerShellWasmSwitchParameter parameter => parameter,
        _ => throw new InvalidOperationException("Cannot convert this value to [switch].")
    };

    public override bool Equals(object? value) => value switch
    {
        bool present => IsPresent == present,
        PowerShellWasmSwitchParameter parameter => IsPresent == parameter.IsPresent,
        _ => false
    };

    public override int GetHashCode() => IsPresent.GetHashCode();
    public override string ToString() => IsPresent.ToString();
}
