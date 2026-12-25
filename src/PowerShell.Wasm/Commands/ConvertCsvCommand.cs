using System.Globalization;
using System.Text;

namespace PSWasm.Commands;

// Adapt ConvertToCsvCommand and ExportCsvHelper to the pipeline and allowlisted browser properties.
// The first object determines the fields. Each output record is one CSV string, with no file access.
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/CsvCommands.cs#L711-L756
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/CsvCommands.cs#L914-L1101
internal sealed class ConvertToCsvCommand : IPowerShellWasmPipelineCommand
{
    private const string Command = "ConvertTo-Csv", CommandType = "Microsoft.PowerShell.Commands.ConvertToCsvCommand";
    private enum QuoteKind { Never, Always, AsNeeded }

    public IReadOnlyCollection<string> SwitchParameters => ["NoTypeInformation", "IncludeTypeInformation", "NoHeader"];

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        new Processor(context, hasPipelineInput);

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken token)
    {
        var processor = CreateProcessor(context, context.PipelineInput.Count > 0);
        await processor.BeginAsync(token);
        foreach (var record in context.PipelineInput) await processor.ProcessAsync(record, token);
        await processor.CompleteAsync(token);
    }

    private sealed class Processor(PowerShellWasmCommandContext context, bool hasPipelineInput) : IPowerShellWasmPipelineProcessor
    {
        private char _delimiter = ',';
        private QuoteKind _quotes = QuoteKind.Always;
        private HashSet<string>? _quoteFields;
        private IReadOnlyList<string>? _columns;
        private object? _input;
        private bool _explicit, _includeType, _noHeader;

        public ValueTask BeginAsync(CancellationToken token)
        {
            var p = context.Parameters;
            bool Flag(string name) => PowerShellWasmCommandUtilities.BindSwitch(context, name, Command, CommandType);
            _noHeader = Flag("NoHeader");
            _includeType = p.ContainsKey("NoTypeInformation") ? !Flag("NoTypeInformation") : Flag("IncludeTypeInformation");
            if (p.ContainsKey("IncludeTypeInformation") && p.ContainsKey("NoTypeInformation"))
                throw Conflict("CannotSpecifyIncludeTypeInformationAndNoTypeInformation", "IncludeTypeInformation", "NoTypeInformation");
            if (p.TryGetValue("UseQuotes", out var quotes))
                _quotes = PowerShellWasmCommonParameters.BindEnum<QuoteKind>("UseQuotes", quotes,
                    "Microsoft.PowerShell.Commands.BaseCsvWritingCommand+QuoteKind", ["Never", "Always", "AsNeeded"], BindingError);
            if (p.TryGetValue("QuoteFields", out var fields))
            {
                if (p.ContainsKey("UseQuotes")) throw Conflict("CannotSpecifyQuoteFieldsAndUseQuotes", "UseQuotes", "QuoteFields");
                _quoteFields = new(PowerShellWasmCommandUtilities.EnumerateInput([fields])
                    .Select(PowerShellWasmCommandUtilities.ToInvariantString), StringComparer.OrdinalIgnoreCase);
            }

            var args = context.Arguments;
            var i = 0;
            _explicit = p.TryGetValue("InputObject", out _input) || args.Count > 0;
            if (!p.ContainsKey("InputObject") && _explicit) _input = args[i++];
            if (p.TryGetValue("Delimiter", out var delimiter) || i < args.Count)
            {
                if (!p.ContainsKey("Delimiter")) delimiter = args[i];
                if (delimiter is null)
                    throw context.ExecutionContext.CreateCmdletException(Command, CommandType, "ParameterBindingValidationException",
                        "ParameterArgumentValidationError", "InvalidData", "Cannot validate argument on parameter 'Delimiter'. " +
                        "The argument is null. Provide a valid value for the argument, and then try running the command again.");
                try { _delimiter = Convert.ToChar(delimiter, CultureInfo.InvariantCulture); }
                catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
                {
                    throw BindingError("CannotConvertArgumentNoMessage",
                        $"Cannot bind parameter 'Delimiter'. Cannot convert value \"{delimiter}\" to type \"System.Char\". Error: \"{e.Message}\"");
                }
            }
            return ValueTask.CompletedTask;
        }

        private Exception BindingError(string id, string message) => context.ExecutionContext.CreateCmdletException(
            Command, CommandType, "ParameterBindingException", id, "InvalidArgument", message);

        private Exception Conflict(string id, string first, string second) => context.ExecutionContext.CreateCmdletException(
            Command, CommandType, "System.InvalidOperationException", id, "InvalidData",
            $"You must specify either the -{first} or -{second} parameters, but not both.");

        public async ValueTask ProcessAsync(object? record, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var item = PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(record));
            if (hasPipelineInput && _explicit)
            {
                await context.ExecutionContext.WritePipelineBindingErrorAsync("InputObjectNotBound," + CommandType, "ParameterBindingException",
                    "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
                    "or the input and its properties do not match any of the parameters that take pipeline input.", item, token);
                return;
            }
            if (item is null)
            {
                const string message = "Cannot bind argument to parameter 'InputObject' because it is null.";
                const string id = "ParameterArgumentValidationErrorNullNotAllowed", type = "ParameterBindingValidationException";
                if (!hasPipelineInput) throw context.ExecutionContext.CreateCmdletException(Command, CommandType, type, id, "InvalidData", message);
                await context.ExecutionContext.WritePipelineBindingErrorAsync(id + "," + CommandType, type, message, null, token);
                return;
            }
            if (_columns is null)
            {
                _columns = item switch
                {
                    // ExportCsvHelper appends extended properties after keys, retaining duplicate names.
                    Language.PowerShellWasmNoteProperties { Value: System.Collections.IDictionary } view =>
                        [.. FormatCommandUtilities.GetPropertyNames(view.Value), .. view.Notes.Keys],
                    System.Collections.IDictionary => FormatCommandUtilities.GetPropertyNames(item),
                    Array => ["Length", "LongLength", "Rank", "SyncRoot", "IsReadOnly", "IsFixedSize", "IsSynchronized", "Count"],
                    _ => SelectObjectCommand.ResolveExpansion(item, "*", int.MaxValue)
                };
                if (!_noHeader)
                {
                    if (_includeType)
                        await context.ExecutionContext.WriteOutputAsync("#TYPE " + Language.PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(item), token);
                    await WriteLine(null, token);
                }
            }
            await WriteLine(item, token);
        }

        private ValueTask WriteLine(object? row, CancellationToken token)
        {
            var line = new StringBuilder();
            var source = Language.PowerShellWasmNoteProperties.Base(row);
            for (var i = 0; i < _columns!.Count; i++)
            {
                if (i > 0) line.Append(_delimiter);
                var name = _columns[i];
                object? value = name;
                if (row is Language.PowerShellWasmCustomObject fields) fields.TryGetValue(name, out value);
                // Dictionary entries win over attached properties, including null entries that fail ToString.
                else if (source is System.Collections.IDictionary map && map.Contains(name))
                    value = map[name] ?? throw context.ExecutionContext.CreateCmdletException(Command, CommandType,
                        "System.NullReferenceException", "System.NullReferenceException", "NotSpecified",
                        "Object reference not set to an instance of an object.");
                else if (row is not null) SelectObjectCommand.TryReadExpansion(row, name, out value);
                if (value is null) continue;

                var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                var quote = _quoteFields?.Contains(name) ?? (_quotes == QuoteKind.Always ||
                    _quotes == QuoteKind.AsNeeded && text.AsSpan().IndexOfAny(_delimiter, '\n', '"') >= 0);
                if (quote) line.Append('"').Append(text.Replace("\"", "\"\"")).Append('"');
                else line.Append(text);
            }
            return line.Length == 0 ? ValueTask.CompletedTask : context.ExecutionContext.WriteOutputAsync(line.ToString(), token);
        }

        public ValueTask CompleteAsync(CancellationToken token) =>
            !hasPipelineInput && _explicit ? ProcessAsync(_input, token) : ValueTask.CompletedTask;
    }
}

// Adapt ConvertFromCsvCommand and ImportCsvHelper to browser strings. Carry header and warning
// state across inputs, but parse each pipeline value as its own CSV document, with no file access.
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/CsvCommands.cs#L784-L874
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/CsvCommands.cs#L1329-L1757
internal sealed class ConvertFromCsvCommand : IPowerShellWasmPipelineCommand
{
    private const string Command = "ConvertFrom-Csv", CommandType = "Microsoft.PowerShell.Commands.ConvertFromCsvCommand";
    private const string MissingHeaders = "One or more headers were not specified. Default names starting with \"H\" have been used in place of any missing headers.";
    private static readonly Language.NullValidation NotNull = new(Language.NullValidationKind.NotNull);
    private static readonly Language.NullValidation NotEmpty = new(Language.NullValidationKind.NotNullOrEmpty);

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        new Processor(context, hasPipelineInput);

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken token)
    {
        var processor = CreateProcessor(context, context.PipelineInput.Count != 0);
        await processor.BeginAsync(token);
        foreach (var item in context.PipelineInput) await processor.ProcessAsync(item, token);
        await processor.CompleteAsync(token);
    }

    private sealed class Processor(PowerShellWasmCommandContext context, bool hasPipelineInput) : IPowerShellWasmPipelineProcessor
    {
        private char _delimiter = ',';
        private object? _input;
        private string[]? _header;
        private bool _explicit, _validated, _warn, _hasType;

        public ValueTask BeginAsync(CancellationToken token)
        {
            var p = context.Parameters;
            var args = context.Arguments;
            var position = 0;
            _explicit = p.TryGetValue("InputObject", out _input);
            if (!_explicit && args.Count > 0) { _input = args[position++]; _explicit = true; }
            if (_explicit && InputFailure(_input) is { } reason) throw Invalid("InputObject", reason);

            if (p.TryGetValue("Delimiter", out var delimiter) || position < args.Count)
            {
                if (!p.ContainsKey("Delimiter")) delimiter = args[position];
                if (NotNull.Validate(delimiter) is { } failure) throw Invalid("Delimiter", failure);
                try { _delimiter = (char)Language.PowerShellWasmAstExecutor.CastValue("char", delimiter)!; }
                catch (Exception error) when (error is FormatException or InvalidCastException or InvalidOperationException or OverflowException)
                {
                    var detail = Language.PowerShellWasmAstExecutor.PrimitiveCastDiagnostic(delimiter, "System.Char", error).Message;
                    throw context.ExecutionContext.CreateCmdletException(Command, CommandType, "ParameterBindingException",
                        "CannotConvertArgumentNoMessage", "InvalidArgument", $"Cannot bind parameter 'Delimiter'. {detail}");
                }
            }
            if (p.TryGetValue("Header", out var headers))
            {
                if (NotNull.Validate(headers) is { } failure) throw Invalid("Header", failure);
                _header = PowerShellWasmCommandUtilities.EnumerateInput([headers])
                    .Select(PowerShellWasmCommandUtilities.ToInvariantString).ToArray();
                if (NotEmpty.Validate(_header) is { } empty) throw Invalid("Header", empty);
            }
            return ValueTask.CompletedTask;
        }

        // InputObject is PSObject[], so an empty string is a valid input document.
        private static string? InputFailure(object? input) => NotNull.Validate(input) ??
            (input is System.Collections.IList { Count: 0 } ? Language.ParameterValidationRule.NullValueMessage : null);

        private Exception Invalid(string parameter, string reason) => context.ExecutionContext.CreateCmdletException(
            Command, CommandType, "ParameterBindingValidationException", "ParameterArgumentValidationError", "InvalidData",
            $"Cannot validate argument on parameter '{parameter}'. {reason}",
            new InvalidOperationException(reason), "System.Management.Automation.ValidationMetadataException");

        public ValueTask ProcessAsync(object? record, CancellationToken token)
        {
            record = PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(record));
            if (_explicit)
                return context.ExecutionContext.WriteCommandErrorAsync("InputObjectNotBound," + CommandType, "ParameterBindingException",
                    "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
                    "or the input and its properties do not match any of the parameters that take pipeline input.", "InvalidArgument", Command, record, token);
            if (InputFailure(record) is { } reason)
                return context.ExecutionContext.WriteCommandErrorAsync("ParameterArgumentValidationError," + CommandType,
                    "ParameterBindingValidationException", $"Cannot validate argument on parameter 'InputObject'. {reason}",
                    "InvalidData", Command, record, token);
            return ReadAsync(record, token);
        }

        public ValueTask CompleteAsync(CancellationToken token) =>
            _explicit && !hasPipelineInput ? ReadAsync(_input, token) : ValueTask.CompletedTask;

        private async ValueTask ReadAsync(object? input, CancellationToken token)
        {
            if (_header is not null && !_validated) ValidateHeader();
            foreach (var item in PowerShellWasmCommandUtilities.EnumerateInput([input]))
            {
                var text = PowerShellWasmCommandUtilities.ToInvariantString(item);
                var start = 0;
                if (!_hasType && text.StartsWith('#'))
                {
                    var end = text.IndexOfAny(['\r', '\n']);
                    var first = end < 0 ? text : text[..end];
                    _hasType = first.StartsWith("#TYPE", StringComparison.OrdinalIgnoreCase) && first.AsSpan(5).Trim().Length != 0;
                    if (end < 0) continue;
                    start = end + (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 2 : 1);
                }

                foreach (var row in ParseRows(text, start, _delimiter))
                {
                    token.ThrowIfCancellationRequested();
                    if (_header is null)
                    {
                        while (row.Count > 1 && row[^1].Length == 0) row.RemoveAt(row.Count - 1);
                        if (row[0].StartsWith("#Fields: ", StringComparison.Ordinal)) row[0] = row[0][9..];
                        else if (row[0].StartsWith('#')) continue;
                        _header = row.ToArray();
                        ValidateHeader();
                        continue;
                    }
                    if (row.Count == 1 && row[0].Length == 0) continue;
                    if (_warn)
                    {
                        _warn = false;
                        await context.ExecutionContext.WriteStreamCoreAsync("Warning", MissingHeaders, token, Command);
                    }
                    var result = new Language.PowerShellWasmCustomObject { UseCompactDisplay = true };
                    for (var i = 0; i < _header.Length; i++) result[_header[i]] = i < row.Count ? row[i] : null;
                    await context.ExecutionContext.WriteOutputAsync(result, token);
                }
            }
        }

        private void ValidateHeader()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var missing = 0;
            for (var i = 0; i < _header!.Length; i++)
            {
                var name = _header[i];
                if (name.Length == 0) _header[i] = $"H{++missing}";
                else if (!names.Add(name))
                    throw context.ExecutionContext.CreateCmdletException(Command, CommandType, "ExtendedTypeSystemException",
                        "AlreadyPresentPSMemberInfoInternalCollectionAdd", "NotSpecified", $"The member \"{name}\" is already present.");
            }
            _warn = missing != 0;
            _validated = true;
        }
    }

    // Whitespace before a field is skipped. Quoted whitespace and embedded line breaks are data.
    // At EOF an unquoted trailing delimiter leaves the last column absent, unlike an explicit "".
    private static IEnumerable<List<string>> ParseRows(string text, int index, char delimiter)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        while (index < text.Length)
        {
            while (index < text.Length && text[index] != delimiter && text[index] is ' ' or '\t') index++;
            if (index == text.Length) break;
            field.Clear();
            var quoted = text[index] == '"' && delimiter != '"';
            var closed = false;
            if (quoted)
            {
                index++;
                while (index < text.Length)
                {
                    var ch = text[index++];
                    if (ch != '"') field.Append(ch);
                    else if (index < text.Length && text[index] == '"') { field.Append('"'); index++; }
                    else { closed = true; break; }
                }
            }

            // After a closing quote (or the first unquoted space), discard an all-blank
            // suffix but retain malformed nonblank text through the delimiter.
            var tail = closed ? index : -1;
            var keep = false;
            while (index < text.Length && text[index] != delimiter && text[index] is not ('\r' or '\n'))
            {
                var ch = text[index++];
                if (tail < 0)
                {
                    field.Append(ch);
                    if (ch is ' ' or '\t' or '"') { tail = index; keep = ch == '"'; }
                }
                else if (ch is not (' ' or '\t')) keep = true;
            }
            if (keep) field.Append(text, tail, index - tail);
            if (index < text.Length || field.Length > 0 || closed) row.Add(field.ToString());
            if (index == text.Length) break;
            var separator = text[index++];
            if (separator == delimiter) continue;
            if (separator == '\r' && index < text.Length && text[index] == '\n') index++;
            yield return row;
            row = [];
        }
        if (row.Count > 0) yield return row;
    }
}
