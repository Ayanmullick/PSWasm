using PSWasm.Language;

namespace PSWasm.Commands;

// PowerShell's OutNullCommand binds InputObject by value and its ProcessRecord deliberately emits nothing.
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/FormatAndOutput/out-console/OutConsole.cs#L19-L35
internal sealed class OutNullCommand : IPowerShellWasmPipelineCommand, IPowerShellWasmPipelineProcessor
{
    private const string CommandType = "Microsoft.PowerShell.Commands.OutNullCommand";
    private static readonly string[] CommonNames = ["Verbose", "Debug", "ErrorAction", "WarningAction", "InformationAction",
        "ProgressAction", "ErrorVariable", "WarningVariable", "InformationVariable", "OutVariable", "OutBuffer", "PipelineVariable"];

    internal static string ResolveParameter(PowerShellWasmExecutionContext context, string name)
    {
        if ("InputObject".StartsWith(name, StringComparison.OrdinalIgnoreCase)) return "InputObject";
        var alias = name.ToLowerInvariant() switch
        {
            "vb" => "Verbose", "db" => "Debug", "ea" => "ErrorAction", "wa" => "WarningAction",
            "infa" => "InformationAction", "proga" => "ProgressAction", "ev" => "ErrorVariable",
            "wv" => "WarningVariable", "iv" => "InformationVariable", "ov" => "OutVariable",
            "ob" => "OutBuffer", "pv" => "PipelineVariable", _ => null
        };
        if (alias is not null) return alias;
        var matches = CommonNames.Where(candidate => candidate.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw BindingError(context, "NamedParameterNotFound", $"A parameter cannot be found that matches parameter name '{name}'."),
            _ => throw BindingError(context, "AmbiguousParameter", $"Parameter name '{name}' is ambiguous.")
        };
    }

    internal static Exception BindingError(PowerShellWasmExecutionContext context, string id, string message)
    {
        var error = PowerShellWasmExceptionTypes.Create("System.Management.Automation.ParameterBindingException", message);
        context.RecordException(error)["FullyQualifiedErrorId"] = id + "," + CommandType;
        return error;
    }

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        hasPipelineInput && context.Parameters.ContainsKey("InputObject")
            ? new PowerShellWasmPerRecordProcessor(this, context, true) : this;

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        if (!context.Parameters.ContainsKey("InputObject")) return;
        foreach (var item in context.PipelineInput)
            await context.ExecutionContext.WritePipelineBindingErrorAsync("InputObjectNotBound," + CommandType, "ParameterBindingException",
                "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
                "or the input and its properties do not match any of the parameters that take pipeline input.", item, cancellationToken);
    }

    public ValueTask BeginAsync(CancellationToken token) => ValueTask.CompletedTask;
    public ValueTask ProcessAsync(object? record, CancellationToken token) => ValueTask.CompletedTask;
    public ValueTask CompleteAsync(CancellationToken token) => ValueTask.CompletedTask;
}
