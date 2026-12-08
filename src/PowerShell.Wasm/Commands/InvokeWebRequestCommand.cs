using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace PSWasm.Commands;

internal sealed class InvokeWebRequestCommand(HttpClient httpClient) : IPowerShellWasmPipelineCommand
{
    public IReadOnlyCollection<string> SwitchParameters => ["SkipHttpErrorCheck"];

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        using var response = await WebRequestCommandUtilities.SendAsync(
            httpClient,
            context,
            "Invoke-WebRequest",
            cancellationToken);
        await context.ExecutionContext.WriteOutputAsync(
            WebRequestCommandUtilities.CreateResponseObject(response.Message, response.Content, response.BytesRead), cancellationToken);
    }
}

internal sealed class InvokeRestMethodCommand(HttpClient httpClient) : IPowerShellWasmPipelineCommand
{
    public IReadOnlyCollection<string> SwitchParameters => ["SkipHttpErrorCheck"];

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        using var response = await WebRequestCommandUtilities.SendAsync(
            httpClient,
            context,
            "Invoke-RestMethod",
            cancellationToken);

        if (string.IsNullOrWhiteSpace(response.Content))
        {
            return;
        }

        await context.ExecutionContext.WriteOutputAsync(WebRequestCommandUtilities.ConvertRestContent(response.Message, response.Content), cancellationToken);
    }
}

internal sealed class WebRequestCommandResponse(HttpResponseMessage message, string content, long bytesRead) : IDisposable
{
    public HttpResponseMessage Message { get; } = message;

    public string Content { get; } = content;
    public long BytesRead { get; } = bytesRead;

    public void Dispose() => Message.Dispose();
}

internal static class WebRequestCommandUtilities
{
    public static async Task<WebRequestCommandResponse> SendAsync(
        HttpClient httpClient,
        PowerShellWasmCommandContext context,
        string commandName,
        CancellationToken cancellationToken)
    {
        var uri = GetUri(context, commandName);
        using var request = new HttpRequestMessage(GetMethod(context), uri);

        AddHeaders(request, context);
        AddBody(request, context);

        var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        try
        {
            var skipHttpErrorCheck = context.Parameters.TryGetValue("SkipHttpErrorCheck", out var skipValue) &&
                PowerShellWasmCommandUtilities.ToBoolean(skipValue);
            var httpError = !skipHttpErrorCheck && !response.IsSuccessStatusCode;
            if (!httpError && commandName == "Invoke-RestMethod")
            {
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                return new(response, DecodeText(bytes, response.Content.Headers.ContentType?.CharSet), bytes.Length);
            }

            // The normal IWR path passes GetValueOrDefault(), while the shared error path preserves a missing length.
            // https://github.com/PowerShell/PowerShell/blob/v7.6.10/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/CoreCLR/InvokeWebRequestCommand.CoreClr.cs#L40-L53
            // https://github.com/PowerShell/PowerShell/blob/v7.6.10/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/Common/WebRequestPSCmdlet.Common.cs#L628-L636
            var length = response.Content.Headers.ContentLength;
            var body = await ReadResponseAsync(context.ExecutionContext, commandName, response.Content,
                httpError ? length : length.GetValueOrDefault(), cancellationToken);
            if (httpError)
                throw new InvalidOperationException($"{commandName} failed with HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");
            return new(response, body.Text, body.BytesRead);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    // Adapt WebResponseContentMemoryStream.Initialize to asynchronous browser fetch. Report each real read;
    // the transport determines how many bytes arrive together.
    // https://github.com/PowerShell/PowerShell/blob/v7.6.10/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/StreamHelper.cs#L194-L251
    private static async Task<(string Text, long BytesRead)> ReadResponseAsync(PowerShellWasmExecutionContext context, string command,
        HttpContent content, long? expected, CancellationToken token)
    {
        const string activity = "Reading web response stream";
        var totalSize = expected is long known ? DisplaySize(known) : "???";
        using var stream = await content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        var chunk = new byte[10000];
        while (true)
        {
            await ReportAsync($"Downloaded: {DisplaySize(buffer.Length)} of {totalSize}");
            var read = await stream.ReadAsync(chunk.AsMemory(), token);
            if (read == 0) break;
            buffer.Write(chunk, 0, read);
        }
        await ReportAsync($"Reading web response stream completed. Bytes downloaded: {buffer.Length}");
        var text = DecodeText(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), content.Headers.ContentType?.CharSet);
        return (text, buffer.Length);

        ValueTask ReportAsync(string status)
        {
            var percent = expected is > 0 ? $" - {Math.Min(100, buffer.Length * 100 / expected.Value)}%" : "";
            return context.WriteStreamCoreAsync("Progress", $"{activity} - {status}{percent}", token, command, stopMessage: activity);
        }
    }

    // StreamHelper.DecodeStream decodes all bytes, including any BOM. When no HTTP charset resolves, an HTML
    // meta or XML declaration in the first 1,024 characters can override UTF-8. Use encodings available to .NET.
    // https://github.com/PowerShell/PowerShell/blob/v7.6.10/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/StreamHelper.cs#L482-L543
    private static string DecodeText(ReadOnlySpan<byte> bytes, string? charset)
    {
        if (ResolveEncoding(charset) is { } specified) return specified.GetString(bytes);
        var text = Encoding.UTF8.GetString(bytes);
        var prefix = text.AsSpan(0, Math.Min(1024, text.Length));
        if (!prefix.Contains('<')) return text;
        var snippet = prefix.ToString();
        var match = HtmlCharset.Match(snippet);
        if (!match.Success) match = XmlEncoding.Match(snippet);
        return match.Success && ResolveEncoding(match.Groups[1].Value) is { } encoding ? encoding.GetString(bytes) : text;
    }

    private const RegexOptions CharsetOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex HtmlCharset = new("""<meta\s+[^<>]*?\bcharset\s*=\s*["']?([\w.:-]+)""", CharsetOptions);
    private static readonly Regex XmlEncoding = new("""<\?xml\s+[^<>]*?\bencoding\s*=\s*["']?([\w.:-]+)""", CharsetOptions);

    private static Encoding? ResolveEncoding(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        try { return Encoding.GetEncoding(name.Trim('"')); }
        catch (ArgumentException) { return null; }
    }

    // https://github.com/PowerShell/PowerShell/blob/v7.6.10/src/System.Management.Automation/engine/Utils.cs
    private static string DisplaySize(long bytes) => bytes switch
    {
        < 1024L => $"{bytes} Bytes",
        < (1L << 20) => $"{bytes / 1024d:0.0} KB",
        < (1L << 30) => $"{bytes / (double)(1L << 20):0.0} MB",
        < (1L << 40) => $"{bytes / (double)(1L << 30):0.000} GB",
        < (1L << 50) => $"{bytes / (double)(1L << 40):0.00000} TB",
        < (1L << 60) => $"{bytes / (double)(1L << 50):0.0000000} PB",
        _ => $"{bytes / (double)(1L << 60):0.000000000} EB"
    };

    public static Dictionary<string, object?> CreateResponseObject(HttpResponseMessage response, string content, long bytesRead)
    {
        var headers = response.Headers.Concat(response.Content.Headers)
            .ToDictionary(static item => item.Key, static item => FormatHeaderValue(item.Value), StringComparer.OrdinalIgnoreCase);
        var rawContent = BuildRawContent(response, headers, content);

        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["StatusCode"] = (int)response.StatusCode,
            ["StatusDescription"] = response.ReasonPhrase ?? response.StatusCode.ToString(),
            ["Headers"] = headers,
            ["Content"] = content,
            ["RawContent"] = rawContent,
            ["RawContentLength"] = bytesRead
        };
    }

    public static object? ConvertRestContent(HttpResponseMessage response, string content)
    {
        if (!ContentTypeIsJson(response.Content.Headers.ContentType?.MediaType))
        {
            return content;
        }

        try
        {
            return PowerShellWasmJson.ConvertFromJson(content);
        }
        catch (Exception error) when (error is FormatException or InvalidOperationException or System.Text.Json.JsonException)
        {
            // Return the decoded response when JSON conversion fails, as the native REST cmdlet does.
            // https://github.com/PowerShell/PowerShell/blob/v7.6.10/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/Common/InvokeRestMethodCommand.Common.cs#L125-L140
            return content;
        }
    }

    private static Uri GetUri(PowerShellWasmCommandContext context, string commandName)
    {
        var text = context.GetString("Uri") ??
            context.GetString("Url") ??
            context.Arguments.Select(PowerShellWasmCommandUtilities.ToInvariantString)
                .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException($"{commandName} requires a Uri.");
        }

        return new Uri(text, UriKind.RelativeOrAbsolute);
    }

    private static HttpMethod GetMethod(PowerShellWasmCommandContext context)
    {
        var method = context.GetString("CustomMethod") ?? context.GetString("Method") ?? "GET";
        return new HttpMethod(method.ToUpperInvariant());
    }

    private static void AddHeaders(HttpRequestMessage request, PowerShellWasmCommandContext context)
    {
        if (!OperatingSystem.IsBrowser() && context.GetString("UserAgent") is { Length: > 0 } userAgent)
        {
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        }

        if (!context.Parameters.TryGetValue("Headers", out var headers))
        {
            return;
        }

        foreach (var (name, value) in EnumerateDictionary(headers))
        {
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            request.Headers.TryAddWithoutValidation(name, EnumerateHeaderValues(value));
        }
    }

    private static void AddBody(HttpRequestMessage request, PowerShellWasmCommandContext context)
    {
        if (!context.Parameters.TryGetValue("Body", out var body))
        {
            return;
        }

        var contentType = context.GetString("ContentType") ?? GetContentTypeHeader(context);
        request.Content = CreateContent(body, contentType);
    }

    private static HttpContent CreateContent(object? body, string? contentType)
    {
        HttpContent content;
        if (body is System.Collections.IDictionary or IReadOnlyDictionary<string, object?> &&
            !ContentTypeIsJson(contentType))
        {
            content = new FormUrlEncodedContent(EnumerateDictionary(body)
                .Select(static item => new KeyValuePair<string, string>(item.Key,
                    PowerShellWasmCommandUtilities.ToInvariantString(item.Value))));
        }
        else
        {
            var text = body is System.Collections.IDictionary or IReadOnlyDictionary<string, object?>
                ? PowerShellWasmJson.ConvertToJson(body, compress: true, depth: 8)
                : PowerShellWasmCommandUtilities.ToInvariantString(body);
            content = new StringContent(text, Encoding.UTF8);
        }

        if (!string.IsNullOrWhiteSpace(contentType))
        {
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }

        return content;
    }

    private static string? GetContentTypeHeader(PowerShellWasmCommandContext context)
    {
        if (!context.Parameters.TryGetValue("Headers", out var headers))
        {
            return null;
        }

        foreach (var (name, value) in EnumerateDictionary(headers))
        {
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                return PowerShellWasmCommandUtilities.ToInvariantString(value);
            }
        }

        return null;
    }

    private static string BuildRawContent(HttpResponseMessage response, IReadOnlyDictionary<string, object?> headers, string content)
    {
        var builder = new StringBuilder();
        builder.Append("HTTP/").Append(response.Version).Append(' ')
            .Append((int)response.StatusCode).Append(' ')
            .AppendLine(response.ReasonPhrase);

        foreach (var header in headers)
        {
            builder.Append(header.Key).Append(": ")
                .AppendLine(FormatHeaderForRawContent(header.Value));
        }

        builder.AppendLine();
        builder.Append(content);
        return builder.ToString();
    }

    private static object? FormatHeaderValue(IEnumerable<string> values)
    {
        var array = values.Cast<object?>().ToArray();
        return array.Length == 1 ? array[0] ?? string.Empty : array;
    }

    private static string FormatHeaderForRawContent(object? value) =>
        value is object?[] array
            ? string.Join(", ", array.Select(PowerShellWasmCommandUtilities.ToInvariantString))
            : PowerShellWasmCommandUtilities.ToInvariantString(value);

    private static IEnumerable<KeyValuePair<string, object?>> EnumerateDictionary(object? value)
    {
        switch (value)
        {
            case IReadOnlyDictionary<string, object?> readOnlyDictionary:
                foreach (var item in readOnlyDictionary)
                {
                    yield return item;
                }

                yield break;
            case IDictionary<string, object?> dictionary:
                foreach (var item in dictionary)
                {
                    yield return item;
                }

                yield break;
            case System.Collections.IDictionary legacyDictionary:
                foreach (System.Collections.DictionaryEntry item in legacyDictionary)
                {
                    yield return new(
                        Convert.ToString(item.Key, CultureInfo.InvariantCulture) ?? string.Empty,
                        item.Value);
                }

                yield break;
            default:
                yield break;
        }
    }

    private static IEnumerable<string> EnumerateHeaderValues(object? value)
    {
        if (value is string or null)
        {
            yield return PowerShellWasmCommandUtilities.ToInvariantString(value);
            yield break;
        }

        if (value is System.Collections.IEnumerable enumerable)
        {
            foreach (var item in enumerable)
            {
                yield return PowerShellWasmCommandUtilities.ToInvariantString(item);
            }

            yield break;
        }

        yield return PowerShellWasmCommandUtilities.ToInvariantString(value);
    }

    private static bool ContentTypeIsJson(string? contentType) =>
        contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true;
}
