# Language parity

`Cases.ps1` supplies the same scripts to native PowerShell LTS, the managed runtime, and the published browser package. Each example starts in its own session. The native observer runs the script at the runspace root and records success output and visible diagnostics in order. Success values use PowerShell string conversion. To test object or array shape, have the script emit its type, count, or selected properties.

Use a script block for a case that returns normally. Use a string for malformed source. The harness records the native parse error IDs and checks that the script never reaches its first assignment. Use `@{ terminates = { ... } }` for a script that starts and then aborts. The harness compares the terminating error message with native PowerShell. A second invocation in the same session checks how far execution reached. For custom examples, pass a dictionary with the same format to `-Cases`.

Run the managed Release verifier and publish BrowserHost first. From the repository root, start a fresh `pwsh -NoProfile` process using the current PowerShell LTS update. Set `$ltsVersion` to the independently selected reference version. This example uses the default full-featured Release assembly.

```powershell
$assembly = './.WorkDir/build/bin/PowerShell.Wasm-d1w1c1a1/release/PowerShell.Wasm.dll'
$report = ./tests/LanguageParity/Measure-LanguageParity.ps1 -ReferenceVersion $ltsVersion -RuntimeAssembly $assembly
$run = New-Item -ItemType Directory -Path (Join-Path './.WorkDir/TestResults/Language' ([guid]::NewGuid().ToString('N'))) -Force
$report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $run.FullName 'native.json') -Encoding utf8
if ($report.managed.failures.Count) { throw ($report.managed.failures | ConvertTo-Json -Depth 8) }
```

To compare the published WebAssembly package, stage `native.json`, `compare-browser.mjs`, and the published browser assets in an isolated test site and open it on loopback. With the loader at `./app.js`, run the following JavaScript from that page.

```js
const { executePowerShellResult, createPowerShellSession } = await import('./app.js')
const { compareBrowserParity } = await import('./compare-browser.mjs')
const native = await (await fetch('./native.json')).json()
const report = await compareBrowserParity(native, executePowerShellResult, createPowerShellSession)
if (report.failures.length) throw new Error(JSON.stringify(report.failures, null, 2))
console.log(report)
```

The report captures the exact native version and the managed assembly SHA-256. Record the published package identity alongside the browser result when comparing builds.
