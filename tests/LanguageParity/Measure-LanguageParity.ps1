<#
.SYNOPSIS
    Records the ordered output from native PowerShell and optionally compares the managed PSWasm runtime.
.DESCRIPTION
    Run in a fresh pwsh -NoProfile process from the selected LTS release. Set ReferenceVersion to its exact version.
    RuntimeAssembly is the PowerShell.Wasm.dll built for that same checkout. Omitting it generates browser inputs only.
    Supply Cases to compare your own named examples in the same format as Cases.ps1.
    The returned object contains the scripts and expectations, the reference and assembly identities, and any mismatches.
#>
param(
    [Parameter(Mandatory)] [version]$ReferenceVersion,
    [string]$RuntimeAssembly,
    [System.Collections.IDictionary]$Cases
)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.ToString() -ne $ReferenceVersion.ToString()) {
    throw "Expected native PowerShell $ReferenceVersion. This process is running $($PSVersionTable.PSVersion)."
}

function Get-NativeRecords([string]$Script) {
    if (-not ('PSWasm.LanguageParity.NativeRecordHost' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot 'NativeRecordHost.cs')
    }
    foreach ($record in [PSWasm.LanguageParity.NativeRecordHost]::Capture($Script)) {
        [ordered]@{ stream = $record.Stream; text = $record.Text }
    }
}

# Invalid source begins with a write. The next invocation can detect partial execution in the same session.
$initialize = '$script:LanguageParityMarker = "before"'
$write = '$script:LanguageParityMarker = "after"'
$observe = '$script:LanguageParityMarker'

function Get-NativeRejection([string]$Script, [bool]$DuringParse, [string]$ExpectedMarker) {
    $shell = [powershell]::Create()
    try {
        $null = $shell.AddScript($initialize).Invoke()
        $shell.Commands.Clear()
        try { $null = $shell.AddScript($Script).Invoke() }
        catch { if ($shell.InvocationStateInfo.State -ne 'Failed') { throw } }
        $failure = $shell.InvocationStateInfo.Reason
        if (!$failure -or ($failure -is [System.Management.Automation.ParseException]) -ne $DuringParse) {
            throw "Native PowerShell did not reject the example at the expected phase: $Script"
        }
        $shell.Commands.Clear()
        if ($shell.AddScript($observe).Invoke()[0] -cne $ExpectedMarker) { throw "Unexpected native marker: $Script" }
        if ($DuringParse) { return @{ parseErrorIds = @($failure.Errors.ErrorId) } }
        return @{ termination = [ordered]@{ errorId = $failure.ErrorRecord.FullyQualifiedErrorId; message = $failure.Message; expectedMarker = $ExpectedMarker } }
    } finally {
        $shell.Dispose()
    }
}

function Test-ManagedRejection($Runtime, [string]$Script, [bool]$DuringParse, [string]$ExpectedMarker, $Rejection) {
    $null = $Runtime.ExecuteAsync($initialize).AsTask().GetAwaiter().GetResult()
    $parseRejected,$executionRejected = $false,$false
    try { $null = $Runtime.Parse($Script) } catch { $parseRejected = $true }
    try { $null = $Runtime.ExecuteAsync($Script).AsTask().GetAwaiter().GetResult() } catch {
        $executionRejected = $true
        $message = $_.Exception.InnerException.Message
    }
    $marker = @($Runtime.ExecuteAsync($observe).AsTask().GetAwaiter().GetResult().Records)
    return $parseRejected -eq $DuringParse -and $executionRejected -and ($DuringParse -or $message -ceq $Rejection.termination.message) -and
        $marker.Count -eq 1 -and
        $marker[0].Stream -ceq 'Output' -and $marker[0].Text -ceq $ExpectedMarker
}

$assemblyHash = $null
if ($RuntimeAssembly) {
    $assemblyPath = (Resolve-Path -LiteralPath $RuntimeAssembly -ErrorAction Stop).Path
    Add-Type -LiteralPath $assemblyPath -ErrorAction Stop
    $assemblyHash = (Get-FileHash -LiteralPath $assemblyPath).Hash
}

if ($null -eq $Cases) { $Cases = & (Join-Path $PSScriptRoot 'Cases.ps1') }
if (!$Cases.Count) { throw 'At least one native comparison case is required.' }
$mismatches = [System.Collections.Generic.List[object]]::new()
$results = foreach ($entry in $Cases.GetEnumerator()) {
    $duringParse = $entry.Value -is [string]
    if ($duringParse -or $entry.Value -is [hashtable]) {
        $expectedMarker = if ($duringParse) { 'before' } else { 'entered' }
        $script = if ($duringParse) { "$write`n$($entry.Value)" } else {
            '$script:LanguageParityMarker = "entered"' + "`n$($entry.Value.terminates)`n$write"
        }
        $rejection = Get-NativeRejection $script $duringParse $expectedMarker
        if ($RuntimeAssembly -and !(Test-ManagedRejection ([PSWasm.PowerShellWasmRuntime]::new()) $script $duringParse $expectedMarker $rejection)) {
            $mismatches.Add([ordered]@{ name = $entry.Key; error = "Expected native rejection with marker '$expectedMarker'."; expected = $rejection })
        }
        $case = [ordered]@{ name = $entry.Key; script = $script }
        if ($duringParse) { $case.parseErrorIds = $rejection.parseErrorIds }
        else { $case.termination = $rejection.termination }
        $case
        continue
    }
    $script = $entry.Value.ToString().Trim()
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
    cases = @($results)
    managed = if ($RuntimeAssembly) { [ordered]@{ assemblySha256 = $assemblyHash; failures = $mismatches.ToArray() } }
}
