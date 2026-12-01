<#
.SYNOPSIS
    Records the ordered output from native PowerShell and optionally compares the managed PSWasm runtime.
.DESCRIPTION
    Run in a fresh pwsh -NoProfile process from the selected LTS release. Set ReferenceVersion to its exact version.
    RuntimeAssembly is the PowerShell.Wasm.dll built for that same checkout. Omitting it generates browser inputs only.
    The returned object contains the scripts and expectations, the reference and assembly identities, and any mismatches.
#>
param(
    [Parameter(Mandatory)] [version]$ReferenceVersion,
    [string]$RuntimeAssembly
)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.ToString() -ne $ReferenceVersion.ToString()) {
    throw "Expected native PowerShell $ReferenceVersion. This process is running $($PSVersionTable.PSVersion)."
}

function Get-NativeRecords([string]$Script) {
    $shell = [powershell]::Create()
    try {
        # Tag success before merging diagnostics. An ErrorRecord deliberately redirected to success stays on that stream.
        $tagSuccess = 'Microsoft.PowerShell.Core\ForEach-Object { [pscustomobject]@{ Text = [string]$_ } }'
        $null = $shell.AddScript("& { & {`n$Script`n} | $tagSuccess } *>&1")
        $records = $shell.Invoke()
        if ($shell.InvocationStateInfo.State -ne 'Completed') {
            throw $shell.InvocationStateInfo.Reason
        }
        foreach ($record in $records) {
            $stream = switch ($record) {
                { $_ -is [System.Management.Automation.WarningRecord] } { 'Warning'; break }
                { $_ -is [System.Management.Automation.ErrorRecord] } { 'Error'; break }
                { $_ -is [System.Management.Automation.VerboseRecord] } { 'Verbose'; break }
                { $_ -is [System.Management.Automation.DebugRecord] } { 'Debug'; break }
                { $_ -is [System.Management.Automation.InformationRecord] } { 'Information'; break }
                default { 'Output' }
            }
            $text = if ($stream -eq 'Output') { $record.Text } else { [string]$record }
            [ordered]@{ stream = $stream; text = $text }
        }
    } finally {
        $shell.Dispose()
    }
}

# Invalid source begins with a write. The next invocation can detect partial execution in the same session.
$initialize = '$script:LanguageParityMarker = "before"'
$write = '$script:LanguageParityMarker = "after"'
$observe = '$script:LanguageParityMarker'

function Get-NativeParseErrorIds([string]$Script) {
    $tokens,$parseErrors = $null,$null
    $null = [System.Management.Automation.Language.Parser]::ParseInput($Script, [ref]$tokens, [ref]$parseErrors)
    if (!$parseErrors.Count) { throw "The native parser accepted a malformed example: $Script" }

    $shell = [powershell]::Create()
    try {
        $null = $shell.AddScript($initialize).Invoke()
        $shell.Commands.Clear()
        try { $null = $shell.AddScript($Script).Invoke() }
        catch { if ($shell.InvocationStateInfo.Reason -isnot [System.Management.Automation.ParseException]) { throw } }
        if ($shell.InvocationStateInfo.Reason -isnot [System.Management.Automation.ParseException]) {
            throw "Expected native parse rejection: $Script"
        }
        $shell.Commands.Clear()
        if ($shell.AddScript($observe).Invoke()[0] -cne 'before') { throw "Native parse failure ran a statement: $Script" }
    } finally {
        $shell.Dispose()
    }
    $parseErrors.ErrorId
}

function Test-ManagedParseRejection($Runtime, [string]$Script) {
    $null = $Runtime.ExecuteAsync($initialize).AsTask().GetAwaiter().GetResult()
    $parseRejected,$executionRejected = $false,$false
    try { $null = $Runtime.Parse($Script) } catch { $parseRejected = $true }
    try { $null = $Runtime.ExecuteAsync($Script).AsTask().GetAwaiter().GetResult() } catch { $executionRejected = $true }
    $marker = @($Runtime.ExecuteAsync($observe).AsTask().GetAwaiter().GetResult().Records)
    return $parseRejected -and $executionRejected -and $marker.Count -eq 1 -and
        $marker[0].Stream -ceq 'Output' -and $marker[0].Text -ceq 'before'
}

$assemblyHash = $null
if ($RuntimeAssembly) {
    $assemblyPath = (Resolve-Path -LiteralPath $RuntimeAssembly -ErrorAction Stop).Path
    Add-Type -LiteralPath $assemblyPath -ErrorAction Stop
    $assemblyHash = (Get-FileHash -LiteralPath $assemblyPath).Hash
}

$examples = & (Join-Path $PSScriptRoot 'Cases.ps1')
$mismatches = [System.Collections.Generic.List[object]]::new()
$cases = foreach ($entry in $examples.GetEnumerator()) {
    $script = $entry.Value.ToString().Trim()
    if ($entry.Value -is [string]) {
        $script = "$write`n$script"
        $ids = @(Get-NativeParseErrorIds $script)
        if ($RuntimeAssembly -and !(Test-ManagedParseRejection ([PSWasm.PowerShellWasmRuntime]::new()) $script)) {
            $mismatches.Add([ordered]@{ name = $entry.Key; error = 'Expected parse rejection before the marker assignment.' })
        }
        [ordered]@{ name = $entry.Key; script = $script; parseErrorIds = $ids }
        continue
    }
    $expected = @(Get-NativeRecords $script)
    if ($RuntimeAssembly) {
        $runtime = [PSWasm.PowerShellWasmRuntime]::new()
        try {
            $result = $runtime.ExecuteAsync($script).AsTask().GetAwaiter().GetResult()
            $actual = @($result.Records | ForEach-Object { [ordered]@{ stream = $_.Stream; text = $_.Text } })
            $expectedJson = ConvertTo-Json -InputObject $expected -Depth 4 -Compress
            $actualJson = ConvertTo-Json -InputObject $actual -Depth 4 -Compress
            if (-not [string]::Equals($expectedJson, $actualJson, [StringComparison]::Ordinal)) {
                $mismatches.Add([ordered]@{ name = $entry.Key; expected = $expected; actual = $actual })
            }
        } catch {
            $mismatches.Add([ordered]@{ name = $entry.Key; expected = $expected; error = $_.Exception.GetBaseException().Message })
        }
    }
    [ordered]@{ name = $entry.Key; script = $script; expected = $expected }
}

[pscustomobject]@{
    nativeVersion = $PSVersionTable.PSVersion.ToString()
    parseMarker = [ordered]@{ initialize = $initialize; observe = $observe; expected = 'before' }
    cases = @($cases)
    managed = if ($RuntimeAssembly) { [ordered]@{ assemblySha256 = $assemblyHash; failures = $mismatches.ToArray() } }
}
