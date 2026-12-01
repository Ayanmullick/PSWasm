using PSWasm;

var runtime = new PowerShellWasmRuntime();

await ExpectLinesAsync(runtime, """
Get-Command Invoke-WebRequest
Get-Command Invoke-RestMethod
Get-Command Connect-AzAccount
Get-Command Get-AzAccessToken
Get-Command Invoke-AzRestMethod
Get-Command Invoke-AzRest
Get-Command New-DomSession
Get-Command Register-DomEvent
Get-Command Set-DomHtml
'optional commands excluded'
""", [
    "optional commands excluded"
]);

await ExpectLinesAsync(runtime, """
Get-Command ConvertTo-Html | Select-Object -ExpandProperty Name
[pscustomobject]@{Name='core';Status='<ok>'} | ConvertTo-Html -Fragment -Property Name,Status
""", [
    "ConvertTo-Html",
    "<table>",
    "<colgroup><col/><col/></colgroup>",
    "<tr><th>Name</th><th>Status</th></tr>",
    "<tr><td>core</td><td>&lt;ok&gt;</td></tr>",
    "</table>"
]);

await ExpectMissingCommandAsync(
    runtime,
    "Invoke-WebRequest -Uri 'https://example.test/'",
    "Invoke-WebRequest");

await ExpectMissingCommandAsync(
    runtime,
    "Invoke-RestMethod -Uri 'https://example.test/'",
    "Invoke-RestMethod");

await ExpectMissingCommandAsync(
    runtime,
    "Connect-AzAccount -ClientId 'client'",
    "Connect-AzAccount");

await ExpectMissingCommandAsync(
    runtime,
    "Get-AzAccessToken -ResourceUrl 'https://cosmos.azure.com/'",
    "Get-AzAccessToken");

await ExpectMissingCommandAsync(
    runtime,
    "Invoke-AzRestMethod -Path '/subscriptions/sub-1?api-version=2021-04-01'",
    "Invoke-AzRestMethod");

await ExpectMissingCommandAsync(
    runtime,
    "New-DomSession -Name Main -Target document",
    "New-DomSession");

await ExpectMissingCommandAsync(
    runtime,
    "Set-DomHtml '#output' '<strong>Ready</strong>'",
    "Set-DomHtml");

await ExpectRuntimeErrorAsync(
    runtime,
    "[Convert]::ToBase64String(@())",
    "Type literal [Convert] is not available in this browser-safe runtime.");

await ExpectLinesAsync(runtime, """
'MIXED'.ToLowerInvariant()
'  padded  '.Trim()
""", [
    "mixed",
    "padded"
]);

Console.WriteLine("PASS core flavor excludes optional DOM, web, crypto bridge, and Azure auth features");

static async ValueTask ExpectLinesAsync(PowerShellWasmRuntime runtime, string script, string[] expected)
{
    var result = await runtime.ExecuteAsync(script);
    var actual = result.Text.Split(Environment.NewLine, StringSplitOptions.None);
    if (!actual.SequenceEqual(expected))
    {
        Fail($"Expected lines:{Environment.NewLine}{string.Join(Environment.NewLine, expected)}{Environment.NewLine}Actual:{Environment.NewLine}{result.Text}");
    }
}

static async ValueTask ExpectMissingCommandAsync(PowerShellWasmRuntime runtime, string script, string name)
{
    var records = (await runtime.ExecuteAsync(script)).Records;
    if (records.Count != 1 || records[0].Stream != "Error" ||
        records[0].Text != $"Command '{name}' is not registered in this browser runtime.")
        Fail($"Expected a command-not-found error for '{name}'.");
}

static async ValueTask ExpectRuntimeErrorAsync(PowerShellWasmRuntime runtime, string script, string expectedMessage)
{
    try
    {
        await runtime.ExecuteAsync(script);
    }
    catch (InvalidOperationException error) when (error.Message.Equals(expectedMessage, StringComparison.Ordinal))
    {
        return;
    }

    Fail($"Expected runtime error '{expectedMessage}'.");
}

static void Fail(string message)
{
    Console.Error.WriteLine(message);
    Environment.ExitCode = 1;
    throw new InvalidOperationException(message);
}
