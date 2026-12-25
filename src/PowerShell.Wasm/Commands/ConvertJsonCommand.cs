using System.Globalization;
using System.Text;
using System.Text.Json;
using PSWasm.Language;

namespace PSWasm.Commands;

internal enum JsonEscapeHandling { Default, EscapeNonAscii, EscapeHtml }
internal readonly record struct JsonExportOptions(int Depth, bool Compress, bool AsArray = false,
    bool EnumsAsStrings = false, JsonEscapeHandling EscapeHandling = JsonEscapeHandling.Default);

internal sealed class ConvertToJsonCommand : IPowerShellWasmPipelineCommand
{
    private const string CommandType = "Microsoft.PowerShell.Commands.ConvertToJsonCommand";
    // ConvertToJsonCommand's Int32 Depth defaults to 2 and uses ValidateRange(0, 100).
    // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/ConvertToJsonCommand.cs#L29-L41
    private static readonly ParameterRangeValidation DepthRange = new(0, 100);

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        new OutputProcessor(context, GetOptions(context), hasPipelineInput);

    public IReadOnlyCollection<string> SwitchParameters => ["Compress", "EnumsAsStrings", "AsArray"];

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        var processor = CreateProcessor(context, context.PipelineInput.Count != 0);
        foreach (var item in context.PipelineInput) await processor.ProcessAsync(item, cancellationToken);
        await processor.CompleteAsync(cancellationToken);
    }

    internal static Exception MissingDepth(PowerShellWasmExecutionContext context) =>
        context.CreateCmdletException("ConvertTo-Json", CommandType, "ParameterBindingException", "MissingArgument", "InvalidArgument",
            "Missing an argument for parameter 'Depth'. Specify a parameter of type 'System.Int32' and try again.");

    // ReparseUnboundArguments finds missing values first. BindNamedParameters validates the first value
    // before rejecting a duplicate, preserving the token spelling for an inline or splatted argument.
    // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/System.Management.Automation/engine/ParameterBinderController.cs#L582-L644
    internal static Exception DuplicateParameter(PowerShellWasmCommandContext context, string name)
    {
        GetOptions(context);
        return PowerShellWasmCommandUtilities.DuplicateParameter(context.ExecutionContext, name, "ConvertTo-Json", CommandType);
    }

    private static JsonExportOptions GetOptions(PowerShellWasmCommandContext context)
    {
        var depth = 2;
        var escape = JsonEscapeHandling.Default;
        foreach (var (name, value) in context.Parameters)
        {
            if (name.Equals("Depth", StringComparison.OrdinalIgnoreCase))
                depth = PowerShellWasmCommandUtilities.BindInt32(context, "Depth", value, "ConvertTo-Json", CommandType, DepthRange);
            else if (name.Equals("EscapeHandling", StringComparison.OrdinalIgnoreCase))
                escape = PowerShellWasmCommonParameters.BindEnum<JsonEscapeHandling>("EscapeHandling",
                    PowerShellWasmOutput.AsNull(PowerShellWasmNoteProperties.Base(value)), "Newtonsoft.Json.StringEscapeHandling",
                    ["Default", "EscapeNonAscii", "EscapeHtml"], EscapeError);
        }
        return new(depth, Flag("Compress"), Flag("AsArray"), Flag("EnumsAsStrings"), escape);

        bool Flag(string name) => PowerShellWasmCommandUtilities.BindSwitch(context, name, "ConvertTo-Json", CommandType);
        Exception EscapeError(string id, string message)
        {
            var assignment = id == "ParameterBindingFailed";
            var type = assignment ? "System.Management.Automation.SetValueInvocationException" : PowerShellWasmExceptionTypes.InvalidCast;
            var detail = message[(message.IndexOf(". ", StringComparison.Ordinal) + 2)..];
            return context.ExecutionContext.CreateCmdletException("ConvertTo-Json", CommandType, "ParameterBindingException",
                id, assignment ? "WriteError" : "InvalidArgument", message, PowerShellWasmExceptionTypes.Create(type, detail), type);
        }
    }

    // PowerShell accumulates records, then applies AsArray before measuring depth. An explicit
    // array is one input record, while an empty pipeline produces no document.
    // https://github.com/PowerShell/PowerShell/blob/v7.6.11/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/ConvertToJsonCommand.cs#L91-L119
    private sealed class OutputProcessor(PowerShellWasmCommandContext context, JsonExportOptions options, bool hasPipelineInput)
        : IPowerShellWasmPipelineProcessor
    {
        private readonly List<object?> inputs = [];
        private readonly bool explicitInput = context.Parameters.ContainsKey("InputObject") || context.Arguments.Count != 0;

        public ValueTask BeginAsync(CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ProcessAsync(object? record, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            record = PowerShellWasmPipelineValue.Unwrap(record);
            if (PowerShellWasmOutput.IsNoOutput(record)) return ValueTask.CompletedTask;
            if (explicitInput)
                return context.ExecutionContext.WriteCommandErrorAsync("InputObjectNotBound," + CommandType, "ParameterBindingException",
                    "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
                    "or the input and its properties do not match any of the parameters that take pipeline input.",
                    "InvalidArgument", "ConvertTo-Json", record, token);
            inputs.Add(record);
            return ValueTask.CompletedTask;
        }

        public async ValueTask CompleteAsync(CancellationToken token)
        {
            if (!hasPipelineInput && explicitInput)
                inputs.Add(context.Parameters.TryGetValue("InputObject", out var input) ? input : context.Arguments[0]);
            if (inputs.Count == 0) return;
            var execution = context.ExecutionContext;
            var json = PowerShellWasmJson.ConvertToJson(inputs.Count == 1 && !options.AsArray ? inputs[0] : inputs,
                options, out var truncated, execution);
            if (truncated)
            {
                var warning = $"Resulting JSON is truncated as serialization has exceeded the set depth of {options.Depth}.";
                await execution.WriteStreamCoreAsync("Warning", warning, token, "ConvertTo-Json");
            }
            await execution.WriteOutputAsync(json, token);
        }
    }
}

internal sealed class ConvertFromJsonCommand : IPowerShellWasmPipelineCommand
{
    private const string CommandType = "Microsoft.PowerShell.Commands.ConvertFromJsonCommand";
    // The import limit counts JSON containers, defaults to 1024, and accepts positive Int32 values.
    // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/ConvertFromJsonCommand.cs#L37-L43
    private static readonly ParameterRangeKindValidation DepthRange = new(ParameterRangeKind.Positive);
    private static readonly string[] Switches = ["AsHashtable", "NoEnumerate"];


    internal static Exception MissingArgument(PowerShellWasmExecutionContext context, string name) =>
        context.CreateCmdletException("ConvertFrom-Json", CommandType, "ParameterBindingException", "MissingArgument", "InvalidArgument",
            $"Missing an argument for parameter '{name}'. Specify a parameter of type '{name switch { "DateKind" => "Microsoft.PowerShell.Commands.JsonDateKind", "Depth" => "System.Int32", _ => "System.String" }}' and try again.");

    internal static Exception DuplicateParameter(PowerShellWasmCommandContext context, string name)
    {
        GetOptions(context);
        BindSwitch(context, "NoEnumerate");
        return PowerShellWasmCommandUtilities.DuplicateParameter(context.ExecutionContext, name, "ConvertFrom-Json", CommandType);
    }

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput)
    {
        var options = GetOptions(context);
        var noEnumerate = BindSwitch(context, "NoEnumerate");
        var explicitInput = context.Parameters.TryGetValue("InputObject", out var input);
        if (!explicitInput && context.Arguments.Count != 0) { explicitInput = true; input = context.Arguments[0]; }
        if (input is not null) input = PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(input));
        if (explicitInput && input is null)
            throw context.ExecutionContext.CreateCmdletException("ConvertFrom-Json", CommandType, "ParameterBindingValidationException",
                "ParameterArgumentValidationErrorNullNotAllowed", "InvalidData", NullInputMessage);
        var positionalCount = context.Parameters.ContainsKey("InputObject") ? 0 : 1;
        if (context.Arguments.Count > positionalCount)
        {
            var extra = PowerShellWasmOutput.AsNull(context.Arguments[positionalCount]);
            var text = extra is null ? "$null" : Convert.ToString(extra, CultureInfo.CurrentCulture);
            throw context.ExecutionContext.CreateCmdletException("ConvertFrom-Json", CommandType, "ParameterBindingException",
                "PositionalParameterNotFound", "InvalidArgument", $"A positional parameter cannot be found that accepts argument '{text}'.");
        }
        return new InputProcessor(context, options, noEnumerate, hasPipelineInput, explicitInput, input);
    }

    public IReadOnlyCollection<string> SwitchParameters => Switches;

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        var processor = CreateProcessor(context, context.PipelineInput.Count != 0);
        foreach (var item in context.PipelineInput) await processor.ProcessAsync(item, cancellationToken);
        await processor.CompleteAsync(cancellationToken);
    }

    private const string NullInputMessage = "Cannot bind argument to parameter 'InputObject' because it is null.";

    // Binding failures occur as each record arrives. Successful strings are buffered until EndProcessing.
    private sealed class InputProcessor(PowerShellWasmCommandContext context, JsonImportOptions options, bool noEnumerate,
        bool hasPipelineInput, bool explicitInput, object? input) : IPowerShellWasmPipelineProcessor
    {
        private readonly List<string> inputs = [];
        public ValueTask BeginAsync(CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ProcessAsync(object? record, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            record = PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(record));
            if (explicitInput)
                return context.ExecutionContext.WriteCommandErrorAsync("InputObjectNotBound," + CommandType, "ParameterBindingException",
                    "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
                    "or the input and its properties do not match any of the parameters that take pipeline input.", "InvalidArgument", "ConvertFrom-Json", record, token);
            if (record is null)
                return context.ExecutionContext.WriteCommandErrorAsync("ParameterArgumentValidationErrorNullNotAllowed," + CommandType,
                    "ParameterBindingValidationException", NullInputMessage, "InvalidData", "ConvertFrom-Json", null, token);
            inputs.Add(PowerShellWasmCommandUtilities.ToInvariantString(record));
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteAsync(CancellationToken token)
        {
            if (!hasPipelineInput && explicitInput) inputs.Add(PowerShellWasmCommandUtilities.ToInvariantString(input));
            return ReadAsync(context, options, noEnumerate, inputs, token);
        }
    }

    private static JsonImportOptions GetOptions(PowerShellWasmCommandContext context) =>
        new(context.ExecutionContext, BindSwitch(context, "AsHashtable"), BindDateKind(context),
            context.Parameters.TryGetValue("Depth", out var depth)
                ? PowerShellWasmCommandUtilities.BindInt32(context, "Depth", depth, "ConvertFrom-Json", CommandType, DepthRange) : 1024);

    private static async ValueTask ReadAsync(PowerShellWasmCommandContext context, JsonImportOptions options, bool noEnumerate,
        IReadOnlyList<string> inputs, CancellationToken cancellationToken)
    {
        if (inputs.Count == 0) return;
        // EndProcessing first tries one complete record, then joins the lines if that record is incomplete
        // or produced null. A completed first record means each remaining record is a separate document.
        // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/ConvertFromJsonCommand.cs#L65-L119
        object? first;
        try { first = ParseDocument(inputs[0], retryIncomplete: inputs.Count > 1); }
        catch (JsonException) when (inputs.Count > 1)
        {
            await WriteAsync(ParseDocument(string.Join(Environment.NewLine, inputs)));
            return;
        }
        await WriteAsync(first);
        if (inputs.Count == 1) return;
        if (first is null) await WriteAsync(ParseDocument(string.Join(Environment.NewLine, inputs)));
        else
            for (var i = 1; i < inputs.Count; i++) await WriteAsync(ParseDocument(inputs[i]));

        // PowerShell wraps the JSON reader's failure as ArgumentException. Keep the browser BCL
        // reader's explanation and location as the inner failure, after any multiline retry.
        // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/JsonObject.cs#L236-L243
        object? ParseDocument(string text, bool retryIncomplete = false)
        {
            try { return PowerShellWasmJson.ConvertFromJson(text, options); }
            catch (JsonException error) when (!retryIncomplete)
            {
                throw context.ExecutionContext.CreateCmdletException("ConvertFrom-Json", CommandType, "System.ArgumentException",
                    "System.ArgumentException", "NotSpecified", $"Conversion from JSON failed with error: {error.Message}",
                    error, error.GetType().FullName);
            }
            catch (ArgumentOutOfRangeException error)
            {
                const string type = "System.ArgumentOutOfRangeException";
                throw context.ExecutionContext.CreateCmdletException("ConvertFrom-Json", CommandType, type, type,
                    "NotSpecified", error.Message);
            }
        }

        async ValueTask WriteAsync(object? value)
        {
            if (noEnumerate)
            {
                await context.ExecutionContext.WriteOutputAsync(value, cancellationToken);
            }
            else
            {
                // Behavioral guidance: ConvertFromJsonHelper enumerates unless NoEnumerate is specified.
                // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/ConvertFromJsonCommand.cs#L119-L131
                foreach (var item in PowerShellWasmOutput.Enumerate(value)) await context.ExecutionContext.WriteOutputAsync(item, cancellationToken);
            }
        }
    }

    private static JsonImportDateKind BindDateKind(PowerShellWasmCommandContext context)
    {
        if (!context.Parameters.TryGetValue("DateKind", out var value)) return JsonImportDateKind.Default;
        const string type = "Microsoft.PowerShell.Commands.JsonDateKind";
        const string available = "Default, Local, Utc, Offset, String";
        const string invalidValues = "due to enumeration values that are not valid. Specify one of the following enumeration " +
            "values and try again. The possible enumeration values are \"Default,Local,Utc,Offset,String\".";
        value = PowerShellWasmOutput.AsNull(PowerShellWasmNoteProperties.Base(value));
        if (value is null)
            throw context.ExecutionContext.CreateCmdletException("ConvertFrom-Json", CommandType, "ParameterBindingException",
                "ParameterBindingFailed", "WriteError", $"Cannot bind parameter 'DateKind' to the target. Exception setting \"DateKind\": " +
                $"\"Cannot convert null to type \"{type}\" {invalidValues}\"");
        var text = PowerShellWasmCommandUtilities.ToInvariantString(value);
        var name = text.Trim();
        var prefix = $"Cannot bind parameter 'DateKind'. Cannot convert value \"{text}\" to type \"{type}\"";
        int result = 0;
        if (int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric))
            result = numeric;
        else
        {
            foreach (var piece in name.Split(',', StringSplitOptions.TrimEntries))
            {
                var match = Enum.GetNames<JsonImportDateKind>().FirstOrDefault(n => piece.Length != 0 && n.StartsWith(piece, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    var reason = value is bool ? $"Invalid cast from 'System.Boolean' to '{type}'."
                        : piece.Length == 0 ? $"The identifier name  cannot be processed because it is either too similar or identical to the following enumerator names: {available}. Use a more specific identifier name."
                        : $"Unable to match the identifier name {piece} to a valid enumerator name. Specify one of the following enumerator names and try again:{Environment.NewLine}{available}";
                    throw Invalid($"{prefix}. Error: \"{reason}\"");
                }
                result |= (int)Enum.Parse<JsonImportDateKind>(match);
            }
        }
        if (result is < 0 or > (int)JsonImportDateKind.String) throw Invalid($"{prefix} {invalidValues}");
        return (JsonImportDateKind)result;
        Exception Invalid(string message) => context.ExecutionContext.CreateCmdletException("ConvertFrom-Json", CommandType,
            "ParameterBindingException", "CannotConvertArgumentNoMessage", "InvalidArgument", message);
    }

    private static bool BindSwitch(PowerShellWasmCommandContext context, string name) =>
        PowerShellWasmCommandUtilities.BindSwitch(context, name, "ConvertFrom-Json", CommandType);

}

internal sealed record JsonImportOptions(PowerShellWasmExecutionContext Context, bool AsHashtable, JsonImportDateKind DateKind, int Depth);

internal static class PowerShellWasmJson
{
    private sealed class SerializationDepth(JsonExportOptions options, PowerShellWasmExecutionContext? context)
    {
        internal int Maximum { get; } = options.Depth;
        internal string Separator { get; } = context?.OutputFieldSeparator ?? " ";
        internal bool EnumsAsStrings { get; } = options.EnumsAsStrings;
        internal bool Exceeded { get; set; }

        // Keep the failing dictionary as TargetObject. Keys such as 1 and "1" are distinct.
        // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/JsonObject.cs#L690-L713
        internal string JsonKey(System.Collections.IDictionary dictionary, object key)
        {
            if (key is string name) return name;
            if (context is null) throw new InvalidOperationException("Cannot convert a dictionary with non-string keys to JSON.");
            var type = PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(dictionary) ?? dictionary.GetType().FullName;
            throw context.CreateStatementError("System.InvalidOperationException",
                $"The type '{type}' is not supported for serialization or deserialization of a dictionary. Keys must be strings.",
                "NonStringKeyInDictionary,Microsoft.PowerShell.Commands.ConvertToJsonCommand", targetObject: dictionary,
                category: "InvalidOperation", activity: "ConvertTo-Json");
        }
    }

    public static string ConvertToJson(object? value, bool compress, int depth) =>
        ConvertToJson(value, new JsonExportOptions(depth, compress), out _);

    internal static string ConvertToJson(object? value, JsonExportOptions options, out bool depthExceeded,
        PowerShellWasmExecutionContext? context = null)
    {
        var limits = new SerializationDepth(options, context);
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = !options.Compress });
        WriteJsonValue(writer, value, limits, currentDepth: 0);
        writer.Flush();
        depthExceeded = limits.Exceeded;
        return FormatJsonEscapes(Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length), options.EscapeHandling);
    }

    // Match Json.NET escaping for keys and values. Keep Utf8JsonWriter for structure,
    // then restore any characters that the selected mode preserves. Consume whole
    // escape tokens so a literal "\\u1234" remains literal. The result is data, not HTML markup.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/JsonObject.cs#L493-L514
    // https://github.com/JamesNK/Newtonsoft.Json/blob/13.0.3/Src/Newtonsoft.Json/Utilities/JavaScriptUtils.cs#L178-L240
    private static string FormatJsonEscapes(string json, JsonEscapeHandling escape)
    {
        if (!json.Contains("\\u", StringComparison.Ordinal)) return json;
        var result = new StringBuilder(json.Length);
        int start = 0;
        for (int i = 0; i < json.Length; i++)
        {
            if (json[i] != '\\' || json[++i] != 'u') continue;
            result.Append(json, start, i - 1 - start);
            var ch = (char)int.Parse(json.AsSpan(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (ch is < ' ' or '\u0085' or '\u2028' or '\u2029' ||
                (escape == JsonEscapeHandling.EscapeNonAscii && ch > '\u007f') ||
                (escape == JsonEscapeHandling.EscapeHtml && ch is '<' or '>' or '&' or '"' or '\''))
                result.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
            else
            {
                if (ch is '"' or '\\') result.Append('\\');
                result.Append(ch);
            }
            i += 4;
            start = i + 1;
        }
        return result.Append(json, start, json.Length - start).ToString();
    }

    public static object? ConvertFromJson(string json, JsonImportOptions? options = null)
    {
        if (options is not null && string.IsNullOrWhiteSpace(json)) return null;
        var utf8 = Encoding.UTF8.GetBytes(json);
        using var document = JsonDocument.Parse(utf8.AsMemory(), options is null ? default
            : new JsonDocumentOptions { MaxDepth = options.Depth, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        return ReadJsonValue(document.RootElement, options, utf8);
    }

    private static void WriteJsonValue(Utf8JsonWriter writer, object? value, SerializationDepth depth, int currentDepth)
    {
        value = PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(value));
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        switch (value)
        {
            case Language.PowerShellWasmNoteProperties projected:
                WriteProjectedValue(writer, projected, depth, currentDepth);
                return;
            case string text:
                writer.WriteStringValue(text);
                return;
            case bool boolValue:
                writer.WriteBooleanValue(boolValue);
                return;
            // Browser-allowed enums have Int32 storage. Preserve undefined numeric values.
            // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/JsonObject.cs#L452-L470
            case System.Text.RegularExpressions.RegexOptions or PowerShellWasmWhereMode or ScopedItemOptions:
                var label = depth.EnumsAsStrings ? value.ToString() : null;
                if (label is not null && !int.TryParse(label, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    writer.WriteStringValue(label);
                else writer.WriteNumberValue(Convert.ToInt32(value, CultureInfo.InvariantCulture));
                return;
            case byte or sbyte or short or ushort or int or uint or long:
                writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                return;
            // Preserve numeric primitives, decimal precision, and arbitrary-size integers as JSON numbers.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/JsonObject.cs#L558-L583
            case ulong unsignedValue:
                writer.WriteNumberValue(unsignedValue);
                return;
            case System.Numerics.BigInteger bigInteger:
                writer.WriteRawValue(bigInteger.ToString(CultureInfo.InvariantCulture));
                return;
            case decimal decimalValue:
                WriteFloatingNumber(writer, decimalValue.ToString(CultureInfo.InvariantCulture));
                return;
            case float singleValue:
                if (float.IsFinite(singleValue)) WriteFloatingNumber(writer, singleValue.ToString("R", CultureInfo.InvariantCulture));
                else writer.WriteStringValue(singleValue.ToString(CultureInfo.InvariantCulture));
                return;
            case double doubleValue:
                if (double.IsFinite(doubleValue)) WriteFloatingNumber(writer, doubleValue.ToString("R", CultureInfo.InvariantCulture));
                else writer.WriteStringValue(doubleValue.ToString(CultureInfo.InvariantCulture));
                return;
            case DateTime dateTime:
                writer.WriteStringValue(dateTime);
                return;
            case DateTimeOffset dateTimeOffset:
                writer.WriteStringValue(dateTimeOffset);
                return;
            case char or Guid or Uri:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            // Native treats the root as depth zero and always preserves primitive values. Only a
            // complex value beyond the requested depth is replaced by its PowerShell string form.
            // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/JsonObject.cs#L503-L597
            case object when currentDepth > depth.Maximum:
                depth.Exceeded = true;
                writer.WriteStringValue(Language.PowerShellWasmAstExecutor.ToJsonDepthString(value, depth.Separator));
                return;
            case Language.PowerShellWasmSwitchParameter flag:
                writer.WriteStartObject();
                writer.WriteBoolean("IsPresent", flag.IsPresent);
                writer.WriteEndObject();
                return;
            case IReadOnlyDictionary<string, object?> readOnlyDictionary:
                WriteDictionary(writer, readOnlyDictionary, depth, currentDepth);
                return;
            case IDictionary<string, object?> dictionary:
                WriteDictionary(writer, dictionary, depth, currentDepth);
                return;
            case System.Collections.IDictionary legacyDictionary:
                WriteLegacyDictionary(writer, legacyDictionary, depth, currentDepth);
                return;
            case System.Collections.IEnumerable enumerable:
                WriteArray(writer, enumerable, depth, currentDepth);
                return;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
        }
    }

    private static void WriteFloatingNumber(Utf8JsonWriter writer, string text) =>
        writer.WriteRawValue(text.Contains('.') || text.Contains('E') || text.Contains('e') ? text : text + ".0");

    // AddPsProperties extends the serialized object. Dictionary entries take precedence with ordinal keys.
    // Strings and DateTime serialize as scalars even when selection has added instance properties.
    // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/JsonObject.cs#L615-L683
    private static void WriteProjectedValue(Utf8JsonWriter writer, Language.PowerShellWasmNoteProperties projected,
        SerializationDepth depth, int currentDepth)
    {
        var value = projected.Value;
        if (value is string or DateTime || projected.Notes.Count == 0)
        {
            WriteJsonValue(writer, value, depth, currentDepth);
            return;
        }

        if (currentDepth <= depth.Maximum && value is System.Collections.IDictionary dictionary)
        {
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (System.Collections.DictionaryEntry entry in dictionary) fields.Add(depth.JsonKey(dictionary, entry.Key), entry.Value);
            foreach (var note in projected.Notes) fields.TryAdd(note.Key, note.Value);
            WriteDictionary(writer, fields, depth, currentDepth);
            return;
        }

        var additional = projected.Notes.Where(note => note.Key != "value").ToArray();
        if (additional.Length == 0)
        {
            WriteJsonValue(writer, value, depth, currentDepth);
            return;
        }
        writer.WriteStartObject();
        writer.WritePropertyName("value");
        WriteJsonValue(writer, value, depth, currentDepth);
        foreach (var note in additional)
        {
            writer.WritePropertyName(note.Key);
            WriteJsonValue(writer, note.Value, depth, currentDepth + 1);
        }
        writer.WriteEndObject();
    }

    private static void WriteDictionary(
        Utf8JsonWriter writer,
        IEnumerable<KeyValuePair<string, object?>> dictionary,
        SerializationDepth depth,
        int currentDepth)
    {
        writer.WriteStartObject();
        foreach (var item in dictionary)
        {
            writer.WritePropertyName(item.Key);
            WriteJsonValue(writer, item.Value, depth, currentDepth + 1);
        }

        writer.WriteEndObject();
    }

    private static void WriteLegacyDictionary(
        Utf8JsonWriter writer,
        System.Collections.IDictionary dictionary,
        SerializationDepth depth,
        int currentDepth)
    {
        writer.WriteStartObject();
        foreach (System.Collections.DictionaryEntry item in dictionary)
        {
            writer.WritePropertyName(depth.JsonKey(dictionary, item.Key));
            WriteJsonValue(writer, item.Value, depth, currentDepth + 1);
        }

        writer.WriteEndObject();
    }

    private static void WriteArray(Utf8JsonWriter writer, System.Collections.IEnumerable array, SerializationDepth depth, int currentDepth)
    {
        writer.WriteStartArray();
        foreach (var item in array)
        {
            WriteJsonValue(writer, item, depth, currentDepth + 1);
        }

        writer.WriteEndArray();
    }

    private readonly record struct JsonChild(JsonElement Value, string? Name, int Index);

    private static object? ReadJsonValue(JsonElement element, JsonImportOptions? options, byte[] document)
    {
        // The caller may request any positive Int32 depth. Walk containers on the heap so correctly
        // bounded documents never exhaust the WebAssembly call stack during object construction.
        var pending = new Stack<(object Target, IEnumerator<JsonChild> Children)>();
        var root = ReadNode(element);
        try
        {
            while (pending.TryPeek(out var frame))
            {
                if (!frame.Children.MoveNext()) { pending.Pop().Children.Dispose(); continue; }
                var child = frame.Children.Current;
                var value = ReadNode(child.Value);
                if (frame.Target is object?[] array) array[child.Index] = value;
                else ((System.Collections.IDictionary)frame.Target).Add(child.Name!, value);
            }
        }
        finally
        {
            foreach (var frame in pending) frame.Children.Dispose();
        }
        return root;

        object? ReadNode(JsonElement node)
        {
            object target;
            switch (node.ValueKind)
            {
                case JsonValueKind.Array: target = new object?[node.GetArrayLength()]; break;
                case JsonValueKind.Object:
                    target = options is null ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                        : options.AsHashtable ? new PowerShellWasmOrderedHashtable() : new PowerShellWasmCustomObject();
                    break;
                case JsonValueKind.String: return options is null ? node.GetString() : PowerShellWasmJsonDate.Read(node, options.DateKind, document);
                case JsonValueKind.Number: return ReadJsonNumber(node, options is not null);
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                default: return null;
            }
            pending.Push((target, ReadChildren(node, options).GetEnumerator()));
            return target;
        }
    }

    private static IEnumerable<JsonChild> ReadChildren(JsonElement element, JsonImportOptions? options)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in element.EnumerateArray()) yield return new(item, null, index++);
            yield break;
        }
        // Invoke-RestMethod uses this reader for its existing string-keyed response dictionaries.
        if (options is null)
        {
            foreach (var item in element.EnumerateObject()) yield return new(item.Value, item.Name, 0);
            yield break;
        }

        // Newtonsoft's untyped object reader retains just the last occurrence of an exact key, at its
        // last position. Discard superseded values before validating even their nested properties.
        // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/JsonObject.cs#L193-L215
        var properties = element.EnumerateObject().Reverse().DistinctBy(item => item.Name, StringComparer.Ordinal).Reverse();
        var names = options.AsHashtable ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in properties)
        {
            // PSCustomObject property names must be nonempty and unique ignoring case.
            // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/JsonObject.cs#L226-L267
            var name = property.Name;
            if (names is not null)
            {
                if (name.Length == 0)
                    throw KeyError("EmptyKeyInJsonString", "The provided JSON includes a property whose name is an empty string, " +
                        "this is only supported using the -AsHashTable switch.");
                if (names.TryGetValue(name, out var previous))
                    throw KeyError("KeysWithDifferentCasingInJsonString", "Cannot convert the JSON string because it contains keys " +
                        $"with different casing. Please use the -AsHashTable switch instead. The key that was attempted to be added to the existing key '{previous}' was '{name}'.");
                names.Add(name);
            }
            yield return new(property.Value, name, 0);
        }

        Exception KeyError(string id, string message) => options.Context.CreateCmdletException("ConvertFrom-Json",
            "Microsoft.PowerShell.Commands.ConvertFromJsonCommand", "System.InvalidOperationException", id, "InvalidOperation", message);
    }

    private static object ReadJsonNumber(JsonElement element, bool nativeIntegerTypes)
    {
        if (!nativeIntegerTypes && element.TryGetInt32(out var intValue))
        {
            return intValue;
        }

        if (element.TryGetInt64(out var longValue))
        {
            return longValue;
        }

        if (nativeIntegerTypes && System.Numerics.BigInteger.TryParse(element.GetRawText(), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var largeInteger))
            return largeInteger;
        return element.GetDouble();
    }
}
