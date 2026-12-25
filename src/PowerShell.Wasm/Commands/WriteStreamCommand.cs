using System.Collections;
using PSWasm.Language;

namespace PSWasm.Commands;

internal sealed class WriteStreamCommand(string streamName, params string[] parameterNames) : IPowerShellWasmPipelineCommand
{
    public IReadOnlyCollection<string> SwitchParameters => streamName switch
    {
        "Host" => ["NoNewline"],
        "Progress" => ["Completed"],
        _ => []
    };

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        streamName == "Progress" || (context.Arguments.Count == 0 && !parameterNames.Any(context.Parameters.ContainsKey))
            ? new PowerShellWasmPerRecordProcessor(this, context, hasPipelineInput)
            : new PowerShellWasmBufferedProcessor(this, context, hasPipelineInput);

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        if (streamName == "Progress")
        {
            await WriteProgressAsync(context, cancellationToken);
            return;
        }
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

    // WriteProgressCommand.ProcessRecord allows an omitted activity only for completion. The browser
    // exposes a text stream rather than a host progress hierarchy, but validates the hierarchy IDs.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WriteProgressCmdlet.cs#L17-L127
    private static ValueTask WriteProgressAsync(PowerShellWasmCommandContext context, CancellationToken token)
    {
        const string command = "Write-Progress", type = "Microsoft.PowerShell.Commands.WriteProgressCommand";
        var runtime = context.ExecutionContext;
        string Text(string name, string fallback)
        {
            if (!context.Parameters.TryGetValue(name, out var value)) return fallback;
            if (value is IList)
            {
                const string reason = "Specified method is not supported.";
                throw runtime.CreateCmdletException(command, type, "ParameterBindingException", "CannotConvertArgument",
                    "InvalidArgument", $"Cannot convert '{value.GetType()}' to the type 'System.String' required by parameter '{name}'. {reason}",
                    new NotSupportedException(reason), "System.NotSupportedException");
            }
            return PowerShellWasmCommandUtilities.ToInvariantString(value);
        }
        int Number(string name, int fallback, ParameterRangeValidation? range = null) =>
            context.Parameters.TryGetValue(name, out var value)
                ? PowerShellWasmCommandUtilities.BindInt32(context, name, value, command, type, range) : fallback;

        var activity = Text("Activity", "");
        var status = Text("Status", "Processing");
        if (status.Length == 0)
            throw runtime.CreateCmdletException(command, type, "ParameterBindingValidationException",
                "ParameterArgumentValidationError", "InvalidData", "Cannot validate argument on parameter 'Status'. " +
                "The argument is null or empty. Provide an argument that is not null or empty, and then try the command again.");
        var id = Number("Id", 0, new(0, int.MaxValue));
        var percent = Number("PercentComplete", -1, new(-1, 100));
        var parent = Number("ParentId", -1, new(-1, int.MaxValue));
        Number("SecondsRemaining", -1);
        Number("SourceId", 0);
        Text("CurrentOperation", "");
        var completed = PowerShellWasmCommandUtilities.BindSwitch(context, "Completed", command, type);
        if (context.PipelineInput.Count > 0)
            return runtime.WritePipelineBindingErrorAsync("InputObjectNotBound," + type, "ParameterBindingException",
                "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
                "or the input and its properties do not match any of the parameters that take pipeline input.",
                PowerShellWasmPipelineValue.Unwrap(context.PipelineInput[0]), token);
        if (activity.Length == 0 && !completed)
            throw runtime.CreateCmdletException(command, type, "System.ArgumentException", "MissingActivity",
                "InvalidArgument", "Missing value for mandatory parameter. (Parameter 'Activity')");
        if (parent == id)
            throw runtime.CreateCmdletException(command, type, "PSArgumentException", "Argument", "InvalidArgument",
                "ParentActivityId cannot be the same as the ActivityId.");
        var message = percent < 0 ? $"{activity} - {status}" : $"{activity} - {status} - {percent}%";
        return runtime.WriteStreamCoreAsync("Progress", message, token, command, stopMessage: activity);
    }
}
