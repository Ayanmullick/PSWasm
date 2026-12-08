using System.Collections;
using PSWasm.Language;

namespace PSWasm.Commands;

internal sealed class WriteStreamCommand(string streamName, params string[] parameterNames) : IPowerShellWasmPipelineCommand
{
    public IReadOnlyCollection<string> SwitchParameters => streamName == "Host" ? ["NoNewline"] : [];

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        context.Arguments.Count == 0 && !parameterNames.Any(context.Parameters.ContainsKey)
            ? new PowerShellWasmPerRecordProcessor(this, context, hasPipelineInput)
            : new PowerShellWasmBufferedProcessor(this, context, hasPipelineInput);

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        if (streamName.Equals("Host", StringComparison.OrdinalIgnoreCase))
        {
            var separator = HostObjectText(context.Parameters.GetValueOrDefault("Separator", " "));
            var active = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var hostMessage = GetMessage(context, separator, item => FormatHostObject(item, separator, active));
            await context.ExecutionContext.WriteStreamCoreAsync("Information", hostMessage, cancellationToken, "Write-Host", host: true);
            return;
        }

        var message = GetMessage(context, " ", PowerShellWasmCommandUtilities.ToInvariantString);
        if (streamName.Equals("Information", StringComparison.OrdinalIgnoreCase))
        {
            var input = context.Arguments.Count > 0 ? context.Arguments : context.PipelineInput;
            var data = context.Parameters.GetValueOrDefault("MessageData", context.Parameters.GetValueOrDefault("Message",
                input.Count == 1 ? input[0] : message));
            data = PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(data));
            var tags = context.Parameters.TryGetValue("Tags", out var tagValue)
                ? PowerShellWasmOutput.Enumerate(tagValue).Select(PowerShellWasmCommandUtilities.ToInvariantString).ToArray() : [];
            await context.ExecutionContext.WriteStreamCoreAsync(streamName, PowerShellWasmDiagnosticRecord.Information(data, tags),
                cancellationToken, "Write-Information");
        }
        else if (streamName.Equals("Progress", StringComparison.OrdinalIgnoreCase))
        {
            await context.ExecutionContext.WriteStreamCoreAsync(streamName, FormatProgress(context, message), cancellationToken,
                "Write-Progress", stopMessage: context.GetString("Activity") ?? message);
        }
        else if (streamName == "Error")
        {
            await context.ExecutionContext.WriteUserErrorAsync(message, context, cancellationToken);
        }
        else
        {
            await context.ExecutionContext.WriteStreamCoreAsync(streamName, message, cancellationToken, "Write-" + streamName);
        }

        return;
    }

    private string GetMessage(PowerShellWasmCommandContext context, string separator, Func<object?, string> format)
    {
        foreach (var name in parameterNames)
        {
            if (context.Parameters.TryGetValue(name, out var value))
            {
                return format(value);
            }
        }

        var input = context.Arguments.Count > 0 ? context.Arguments : context.PipelineInput;
        return string.Join(separator, input.Select(format));
    }

    // WriteHostCommand.ProcessObject recursively joins the members of each enumerable, including empty or null slots.
    // Browser custom objects and diagnostic records have dictionary-backed storage but expose scalar host messages.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WriteConsoleCmdlet.cs#L50-L90
    private static string FormatHostObject(object? value, string separator, HashSet<object> active)
    {
        value = PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(value));
        if (value is not IEnumerable items || value is string or PowerShellWasmCustomObject or PowerShellWasmDiagnosticRecord)
            return HostObjectText(value);

        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (!active.Add(items)) throw new InvalidOperationException("Write-Host cannot format a cyclic collection.");
        try { return string.Join(separator, items.Cast<object?>().Select(item => FormatHostObject(item, separator, active))); }
        finally { active.Remove(items); }
    }

    private static string HostObjectText(object? value) => value is PowerShellWasmCustomObject
        ? PowerShellWasmAstExecutor.ToInvariantString(value) : value?.ToString() ?? string.Empty;

    private static string FormatProgress(PowerShellWasmCommandContext context, string fallback)
    {
        var activity = context.GetString("Activity") ?? fallback;
        var status = context.GetString("Status");
        var percent = context.GetString("PercentComplete");
        var parts = new[] { activity, status, percent is null ? null : $"{percent}%" };
        return string.Join(" - ", parts.Where(static part => !string.IsNullOrWhiteSpace(part)));
    }
}
