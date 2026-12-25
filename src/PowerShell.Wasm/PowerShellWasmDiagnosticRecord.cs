using PSWasm.Language;

namespace PSWasm;

// Browser representation of records written to the success pipe by MshCommandRuntime. Keep the
// message and script-visible properties without importing the host, serialization or desktop engine.
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshCommandRuntime.cs
internal sealed class PowerShellWasmDiagnosticRecord(string typeName, string message)
    : Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
{
    internal string TypeName => "System.Management.Automation." + typeName;
    // A command's specific explanation takes precedence over the underlying exception message.
    // https://github.com/PowerShell/PowerShell/blob/v7.6.11/src/System.Management.Automation/engine/ErrorPackage.cs#L1683-L1695
    public override string ToString() => typeName == "ErrorRecord" && TryGetValue("ErrorDetails", out var details)
        && details is PowerShellWasmDiagnosticRecord { TypeName: "System.Management.Automation.ErrorDetails" } explanation
        ? explanation.ToString() : message;

    internal static PowerShellWasmDiagnosticRecord MessageRecord(string stream, string message) =>
        new(stream + "Record", message) { ["Message"] = message };

    // Native InformationRecord.ToString falls back to the record's type name when MessageData is null.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/InformationRecord.cs#L170-L179
    internal static PowerShellWasmDiagnosticRecord Information(object? data, string[] tags, string source = "Write-Information") =>
        new("InformationRecord", data is null ? "System.Management.Automation.InformationRecord" : PowerShellWasmAstExecutor.ToInvariantString(data))
        {
            ["MessageData"] = data, ["Tags"] = tags, ["Source"] = source
        };

    // Write-Host wraps its printable message in HostInformationMessage and tags the InformationRecord for host display.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WriteConsoleCmdlet.cs#L103-L118
    internal static PowerShellWasmDiagnosticRecord Host(string message) =>
        Information(new PowerShellWasmDiagnosticRecord("HostInformationMessage", message) { ["Message"] = message },
            ["PSHOST"], "Write-Host");
}
