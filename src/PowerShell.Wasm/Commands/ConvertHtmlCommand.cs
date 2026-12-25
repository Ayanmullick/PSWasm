using System.Collections.Specialized;
using System.Globalization;
using System.Net;
using System.Text;
using PSWasm.Language;

namespace PSWasm.Commands;

internal sealed class ConvertToHtmlCommand : IPowerShellWasmPipelineCommand
{
    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        new Processor(context, hasPipelineInput);

    public IReadOnlyCollection<string> SwitchParameters => ["Fragment"];

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        var processor = CreateProcessor(context, context.PipelineInput.Count > 0);
        await processor.BeginAsync(cancellationToken);
        foreach (var record in context.PipelineInput) await processor.ProcessAsync(record, cancellationToken);
        await processor.CompleteAsync(cancellationToken);
    }

    // Adapt ConvertToHtmlCommand's table lifecycle for browser-safe data fields. A table exists
    // even with no input. The first record with resolved fields fixes the columns for all later rows.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/ConvertTo-Html.cs#L679-L745
    private sealed class Processor(PowerShellWasmCommandContext context, bool hasPipelineInput) : IPowerShellWasmPipelineProcessor
    {
        private readonly bool _fragment = PowerShellWasmCommandUtilities.ToBoolean(context.Parameters.GetValueOrDefault("Fragment"));
        private readonly IReadOnlyList<string> _requested = PowerShellWasmCommandUtilities.GetPropertyNames(context);
        private string[] _columns = [];

        private ValueTask Write(string line, CancellationToken token) => context.ExecutionContext.WriteOutputAsync(line, token);

        public async ValueTask BeginAsync(CancellationToken token)
        {
            if (!_fragment)
            {
                await Write("<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.0 Strict//EN\"  \"http://www.w3.org/TR/xhtml1/DTD/xhtml1-strict.dtd\">", token);
                await Write("<html xmlns=\"http://www.w3.org/1999/xhtml\">", token);
                await Write("<head>", token);
                if (context.Parameters.ContainsKey("Head"))
                {
                    foreach (var line in GetStringValues(context, "Head")) await Write(line, token);
                }
                else await Write($"<title>{context.GetString("Title") ?? "HTML TABLE"}</title>", token);
                await Write("</head><body>", token);
                foreach (var line in GetStringValues(context, "Body")) await Write(line, token);
            }

            foreach (var line in GetStringValues(context, "PreContent")) await Write(line, token);
            await Write("<table>", token);
        }

        public async ValueTask ProcessAsync(object? record, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var item = PowerShellWasmPipelineValue.Unwrap(record);
            if (hasPipelineInput && context.Parameters.ContainsKey("InputObject"))
            {
                await context.ExecutionContext.WritePipelineBindingErrorAsync("InputObjectNotBound,Microsoft.PowerShell.Commands.ConvertToHtmlCommand",
                    "ParameterBindingException", "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
                    "or the input and its properties do not match any of the parameters that take pipeline input.", item, token);
                return;
            }
            if (item is null || PowerShellWasmOutput.IsNoOutput(item)) return;
            if (_columns.Length == 0)
            {
                _columns = _requested.Count == 0 ? Columns(item, "*") : _requested.SelectMany(name => Columns(item, name)).ToArray();
                if (_columns.Length == 0) return;

                await Write("<colgroup>" + string.Concat(_columns.Select(static _ => "<col/>")) + "</colgroup>", token);
                // Also encode field names: a browser can render headers from untrusted JSON and CSV.
                await Write("<tr>" + string.Concat(_columns.Select(static name => $"<th>{WebUtility.HtmlEncode(name)}</th>")) + "</tr>", token);
            }

            var row = new StringBuilder("<tr>");
            foreach (var name in _columns)
            {
                object? value;
                if (item is OrderedDictionary) PowerShellWasmCommandUtilities.TryGetAdaptedProperty(item, name, out value);
                else if (item is PowerShellWasmCustomObject fields) fields.TryGetValue(name, out value);
                else SelectObjectCommand.TryReadExpansion(item, name, out value);
                var text = Convert.ToString(PowerShellWasmOutput.AsNull(value), CultureInfo.InvariantCulture);
                row.Append("<td>").Append(WebUtility.HtmlEncode(text)).Append("</td>");
            }
            await Write(row.Append("</tr>").ToString(), token);
        }

        private static string[] Columns(object item, string pattern)
        {
            // -InputObject binds an array as one object. Ordered dictionaries expose their
            // collection properties, unlike hashtables whose string keys become columns.
            string[]? adapted = item switch
            {
                Array => ["Length", "LongLength", "Rank", "SyncRoot", "IsReadOnly", "IsFixedSize", "IsSynchronized", "Count"],
                OrderedDictionary => ["Count", "IsReadOnly", "Keys", "Values", "IsFixedSize", "SyncRoot", "IsSynchronized"],
                _ => null
            };
            return adapted is null ? SelectObjectCommand.ResolveExpansion(item, pattern, int.MaxValue)
                : adapted.Where(name => PowerShellWasmWildcardPattern.IsMatch(name, pattern, caseSensitive: false)).ToArray();
        }

        public async ValueTask CompleteAsync(CancellationToken token)
        {
            if (!hasPipelineInput && context.Parameters.TryGetValue("InputObject", out var input))
                await ProcessAsync(input, token);
            await Write("</table>", token);
            foreach (var line in GetStringValues(context, "PostContent")) await Write(line, token);
            if (!_fragment) await Write("</body></html>", token);
        }
    }

    private static IEnumerable<string> GetStringValues(PowerShellWasmCommandContext context, string parameterName)
    {
        if (!context.Parameters.TryGetValue(parameterName, out var value)) yield break;
        foreach (var item in PowerShellWasmCommandUtilities.EnumerateInput([value]))
            yield return Convert.ToString(item, CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
