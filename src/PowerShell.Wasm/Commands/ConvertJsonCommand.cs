using System.Globalization;
using System.Text;
using System.Text.Json;
using PSWasm.Language;

namespace PSWasm.Commands;

internal sealed class ConvertToJsonCommand : IPowerShellWasmPipelineCommand
{
    private const string CommandType = "Microsoft.PowerShell.Commands.ConvertToJsonCommand";
    // ConvertToJsonCommand's Int32 Depth defaults to 2 and uses ValidateRange(0, 100).
    // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/ConvertToJsonCommand.cs#L29-L41
    private static readonly ParameterRangeValidation DepthRange = new(0, 100);

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput)
    {
        var depth = BindDepth(context);
        var command = new DelegatePowerShellWasmCommand((bound, token) => WriteJsonAsync(bound, depth, token));
        return new PowerShellWasmBufferedProcessor(command, context, hasPipelineInput);
    }

    public IReadOnlyCollection<string> SwitchParameters => ["Compress"];

    public ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken) =>
        WriteJsonAsync(context, BindDepth(context), cancellationToken);

    internal static Exception MissingDepth(PowerShellWasmExecutionContext context) =>
        context.CreateCmdletException("ConvertTo-Json", CommandType, "ParameterBindingException", "MissingArgument", "InvalidArgument",
            "Missing an argument for parameter 'Depth'. Specify a parameter of type 'System.Int32' and try again.");

    // ReparseUnboundArguments finds missing values first. BindNamedParameters validates the first value
    // before rejecting a duplicate, preserving the token spelling for an inline or splatted argument.
    // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/System.Management.Automation/engine/ParameterBinderController.cs#L582-L644
    internal static Exception DuplicateDepth(PowerShellWasmCommandContext context, string name)
    {
        BindDepth(context);
        return context.ExecutionContext.CreateCmdletException("ConvertTo-Json", CommandType, "ParameterBindingException",
            "ParameterAlreadyBound", "InvalidArgument", $"Cannot bind parameter because parameter '{name}' is specified more than once. " +
            "To provide multiple values to parameters that can accept multiple values, use the array syntax. For example, \"-parameter value1,value2,value3\".");
    }

    private static int BindDepth(PowerShellWasmCommandContext context)
    {
        if (!context.Parameters.TryGetValue("Depth", out var value)) return 2;
        value = PowerShellWasmOutput.AsNull(PowerShellWasmNoteProperties.Base(value));
        int? depth = null;
        if (value is not null)
        {
            if (value is System.Collections.IList)
            {
                const string reason = "Specified method is not supported.";
                var message = $"Cannot convert '{value.GetType()}' to the type 'System.Int32' required by parameter 'Depth'. {reason}";
                throw context.ExecutionContext.CreateCmdletException("ConvertTo-Json", CommandType, "ParameterBindingException",
                    "CannotConvertArgument", "InvalidArgument", message, new NotSupportedException(reason), "System.NotSupportedException");
            }
            try { depth = (int)PowerShellWasmAstExecutor.CastValue("int", value)!; }
            catch (Exception error) when (error is InvalidOperationException or InvalidCastException or FormatException or OverflowException)
            {
                var reason = value is DateTime date
                    ? $"Cannot convert value \"{date.ToString(CultureInfo.CurrentCulture)}\" to type \"System.Int32\". Error: \"Invalid cast from 'DateTime' to 'Int32'.\""
                    : PowerShellWasmAstExecutor.PrimitiveCastDiagnostic(value, "System.Int32", error.GetBaseException()).Message;
                throw context.ExecutionContext.CreateCmdletException("ConvertTo-Json", CommandType, "ParameterBindingException",
                    "CannotConvertArgumentNoMessage", "InvalidArgument", $"Cannot bind parameter 'Depth'. {reason}",
                    new InvalidCastException(reason), PowerShellWasmExceptionTypes.InvalidCast);
            }
        }

        if (DepthRange.Validate(depth) is { } failure)
            throw context.ExecutionContext.CreateCmdletException("ConvertTo-Json", CommandType, "ParameterBindingValidationException",
                "ParameterArgumentValidationError", "InvalidData", $"Cannot validate argument on parameter 'Depth'. {failure}",
                new InvalidOperationException(failure), "System.Management.Automation.ValidationMetadataException");
        return depth!.Value;
    }

    private static async ValueTask WriteJsonAsync(PowerShellWasmCommandContext context, int depth, CancellationToken cancellationToken)
    {
        var input = GetInput(context);
        if (PowerShellWasmOutput.IsNoOutput(input)) return;
        var compress = context.Parameters.TryGetValue("Compress", out var compressValue) &&
            PowerShellWasmCommandUtilities.ToBoolean(compressValue);
        var execution = context.ExecutionContext;
        var json = PowerShellWasmJson.ConvertToJson(input, compress, depth, out var truncated, execution.OutputFieldSeparator);
        if (truncated)
        {
            var warning = $"Resulting JSON is truncated as serialization has exceeded the set depth of {depth}.";
            try { await execution.WriteStreamAsync("Warning", warning, cancellationToken); }
            catch (InvalidOperationException error) when (PowerShellWasmExceptionTypes.DisplayType(error) == PowerShellWasmExceptionTypes.PreferenceStop
                && string.Equals(execution.GetVariable("WarningPreference")?.ToString(), "Stop", StringComparison.OrdinalIgnoreCase))
            {
                throw execution.CreateCmdletException("ConvertTo-Json", CommandType, "ActionPreferenceStopException", "ActionPreferenceStop",
                    "OperationStopped", $"The running command stopped because the preference variable \"WarningPreference\" or common parameter is set to Stop: {warning}", stopScript: true);
            }
        }
        await execution.WriteOutputAsync(json, cancellationToken);
    }

    private static object? GetInput(PowerShellWasmCommandContext context)
    {
        if (context.Parameters.TryGetValue("InputObject", out var inputObject))
        {
            return PowerShellWasmOutput.AsNull(inputObject);
        }

        var input = context.PipelineInput.Count > 0
            ? PowerShellWasmCommandUtilities.EnumeratePipelineValues(context.PipelineInput).ToArray()
            : context.Arguments.ToArray();

        return input.Length switch
        {
            0 => PowerShellWasmOutput.NoOutput,
            1 => input[0],
            _ => input
        };
    }
}

internal sealed class ConvertFromJsonCommand : IPowerShellWasmPipelineCommand
{
    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        context.Parameters.ContainsKey("InputObject")
            ? new PowerShellWasmBufferedProcessor(this, context, hasPipelineInput)
            : new PowerShellWasmPerRecordProcessor(this, context, hasPipelineInput);

    public IReadOnlyCollection<string> SwitchParameters => ["NoEnumerate"];

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        var noEnumerate = PowerShellWasmCommandUtilities.ToBoolean(context.Parameters.GetValueOrDefault("NoEnumerate"));
        foreach (var input in GetInputs(context))
        {
            var json = PowerShellWasmCommandUtilities.ToInvariantString(input);
            if (string.IsNullOrWhiteSpace(json))
            {
                continue;
            }

            var value = PowerShellWasmJson.ConvertFromJson(json);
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

        return;
    }

    private static IEnumerable<object?> GetInputs(PowerShellWasmCommandContext context)
    {
        if (context.Parameters.TryGetValue("InputObject", out var inputObject))
        {
            yield return inputObject;
            yield break;
        }

        if (context.PipelineInput.Count > 0)
        {
            foreach (var input in PowerShellWasmCommandUtilities.EnumeratePipelineValues(context.PipelineInput))
            {
                yield return input;
            }

            yield break;
        }

        foreach (var argument in context.Arguments)
        {
            yield return argument;
        }
    }
}

internal static class PowerShellWasmJson
{
    private sealed class SerializationDepth(int maximum, string separator)
    {
        internal int Maximum { get; } = maximum;
        internal string Separator { get; } = separator;
        internal bool Exceeded { get; set; }
    }

    public static string ConvertToJson(object? value, bool compress, int depth) =>
        ConvertToJson(value, compress, depth, out _);

    internal static string ConvertToJson(object? value, bool compress, int depth, out bool depthExceeded, string separator = " ")
    {
        var limits = new SerializationDepth(depth, separator);
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = !compress });
        WriteJsonValue(writer, value, limits, currentDepth: 0);
        writer.Flush();
        depthExceeded = limits.Exceeded;
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static object? ConvertFromJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ReadJsonValue(document.RootElement);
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
            foreach (System.Collections.DictionaryEntry entry in dictionary) fields.Add(JsonKey(entry.Key), entry.Value);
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
            // Native JSON objects require string keys; stringifying raw dictionary keys can merge distinct entries.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/JsonObject.cs#L747-L776
            writer.WritePropertyName(JsonKey(item.Key));
            WriteJsonValue(writer, item.Value, depth, currentDepth + 1);
        }

        writer.WriteEndObject();
    }

    private static string JsonKey(object key) =>
        key as string ?? throw new InvalidOperationException("Cannot convert a dictionary with non-string keys to JSON.");

    private static void WriteArray(Utf8JsonWriter writer, System.Collections.IEnumerable array, SerializationDepth depth, int currentDepth)
    {
        writer.WriteStartArray();
        foreach (var item in array)
        {
            WriteJsonValue(writer, item, depth, currentDepth + 1);
        }

        writer.WriteEndArray();
    }

    private static object? ReadJsonValue(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject()
                .ToDictionary(static item => item.Name, static item => ReadJsonValue(item.Value), StringComparer.OrdinalIgnoreCase),
            JsonValueKind.Array => element.EnumerateArray().Select(ReadJsonValue).ToArray(),
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => ReadJsonNumber(element),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => null
        };

    private static object ReadJsonNumber(JsonElement element)
    {
        if (element.TryGetInt32(out var intValue))
        {
            return intValue;
        }

        if (element.TryGetInt64(out var longValue))
        {
            return longValue;
        }

        return element.GetDouble();
    }
}
