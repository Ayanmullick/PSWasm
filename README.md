# PSWasm

PSWasm is a proof-of-concept WebAssembly runtime that runs browser-safe PowerShell-compatible scripts in static web pages. It does not require a build-time PowerShell-to-C# conversion step.

## Quick Start

Try the [hosted browser sample](https://ayanmullick.github.io/PSWasm/) or [edit the examples in CodePen](https://codepen.io/editor/ayanmullick/pen/019f76e7-bd33-7268-8024-cfbd0b365237?show=preview&presentation=true).

To use PSWasm in your own page, add the hosted loader to a page served over HTTP:

```html
<script type="pwsh">
$Name = 'PSWasm'
Write-Output "Hello $Name"
</script>

<script type="module" src="https://ayanmullick.github.io/PSWasm/app.js"></script>
```

PowerShell can also live in a same-origin `.ps1` file. The `web` flavor includes DOM interaction and browser HTTP commands:

```html
<script type="pwsh" src="./sample.ps1"></script>
<script type="module" src="https://ayanmullick.github.io/PSWasm/web/app.js"></script>
```

Inline and external scripts run in document order and share a runtime session. Browser fetch rules, including CORS, apply. For scripts that update the DOM directly, `data-pswasm-output="none"` hides the generated success-output box while preserving errors. See [Browser Usage](https://github.com/Ayanmullick/PSWasm/wiki/Browser-Usage).

## Build and Run Locally

Prerequisites: Git, the .NET 10 SDK selected by [global.json](global.json), the `wasm-tools` workload, and the `dotnet-serve` tool for the local server. PowerShell 7 is required for the repository's `.ps1` tooling. See [setup and validation details](https://github.com/Ayanmullick/PSWasm/wiki/Build-and-Validation#prerequisites).

Clone the repository, then publish and serve the browser sample:

```powershell
git clone https://github.com/Ayanmullick/PSWasm.git
cd PSWasm
dotnet publish ./samples/BrowserHost/PSWasm.BrowserHost.csproj -c Release -r browser-wasm `
  -o ./.WorkDir/build/publish/BrowserHost /p:UseAppHost=false
dotnet serve --directory ./.WorkDir/build/publish/BrowserHost/wwwroot --port 5010 --address 127.0.0.1
```

Open `http://127.0.0.1:5010/`. Publishing restores dependencies and builds the sample; add `--no-restore` only when matching restore assets already exist. Stop the server with Ctrl+C. Generated build output stays under `.WorkDir/build/`.

To build only the runtime, without publishing the browser sample:

```powershell
dotnet build ./src/PowerShell.Wasm/PowerShell.Wasm.csproj -c Release
```

## Package for a Static App

Use the hosted loader above, or publish files to serve with your app:

```powershell
pwsh -NoProfile -File ./tools/Publish-BrowserFlavors.ps1 -Flavor web
```

Copy `app.js`, `app.d.ts`, and `_framework/**` from `.WorkDir/build/publish/BrowserFlavors/web/wwwroot/` together. The public tooling has two entry points:

* [Publish-BrowserFlavors.ps1](tools/Publish-BrowserFlavors.ps1) publishes `core`, `web`, `AzAuth`, or `full` packages, with optional versioned hosting folders.
* [Measure-BrowserPayload.ps1](tools/Measure-BrowserPayload.ps1) reports raw and compressed payload sizes.

The `AzAuth` flavor adds user-delegated Entra authentication and authenticated Azure REST calls. See [Runtime Flavors and Payload Optimization](https://github.com/Ayanmullick/PSWasm/wiki/Runtime-Flavors-and-Payload-Optimization) and [Azure Auth Cmdlets](https://github.com/Ayanmullick/PSWasm/wiki/Azure-Auth-Cmdlets).

## Supported Scope

PSWasm targets the latest PowerShell LTS for its browser-safe language features. For example, `'C'..'A'` produces the characters C, B, A. If a hashtable has a key named `Count`, `$map.Count` reads that key and `$map.psbase.Count` gives the number of entries. See [Language Support](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support) for the supported semantics and [Build and Validation](https://github.com/Ayanmullick/PSWasm/wiki/Build-and-Validation#native-powershell-lts-parity) for the native, managed, and WebAssembly comparison procedure.

The [score example](samples/BrowserHost/wwwroot/index.html#score-csv) uses `-Score { $_ * 10 }` to transform each input before the function runs its `process` block. It returns CSV text that a page can display or offer for download. See [pipeline functions](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#pipeline-functions) for the binding rules.

The [CSV import example](samples/BrowserHost/wwwroot/index.html#import-rows) converts scores to integers and keeps invalid scores as `null`. The [ID extraction example](samples/BrowserHost/wwwroot/index.html#extract-ids) uses `ForEach-Object` to skip incomplete codes and count the errors. See [object pipeline commands](https://github.com/Ayanmullick/PSWasm/wiki/Browser-Commands#object-pipeline-commands).

For text IDs, `('2','02','10' | Sort-Object -Unique) -join ','` returns `02,10,2`. To sort by numeric value, use `Sort-Object { [int]$_ }`. Use `-CaseSensitive` with `Sort-Object` or `Group-Object` to keep `sku` and `SKU` distinct. See [object pipeline commands](https://github.com/Ayanmullick/PSWasm/wiki/Browser-Commands#object-pipeline-commands) for filtering, grouping, and measuring records.

When reading a JSON response, use `ConvertFrom-Json -AsHashtable` to preserve keys such as `id` and `ID` separately. Add `-DateKind String` to keep timestamps exactly as the API supplied them. [JSON import examples](https://github.com/Ayanmullick/PSWasm/wiki/Browser-Commands#importing-json).

The [BrowserHost label example](samples/BrowserHost/wwwroot/index.html) uses `.GetNewClosure()` to keep a title after a function returns, counts words with `Measure-Object -Word`, and exports a single card with `ConvertTo-Json -AsArray`. See [capturing a value](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#capturing-a-value).

Use static parameter sets when a browser function accepts a page number or a title. In the BrowserHost example, `[ValidateRange(1,100)][int]$Number` accepts the text `'12'` in a splat and rejects page `101` before the function body runs. [Example source](samples/BrowserHost/wwwroot/index.html) · [Parameter declarations](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#parameter-declarations).

The runtime includes PowerShell-style variables, arrays, hashtables, objects, operators, functions, control flow, [splatting and argument forwarding](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#splatting), pipelines, and a limited set of .NET helpers. You can send errors down the pipeline with `2>&1` or suppress their output with `2>$null`. See [output streams and redirection](https://github.com/Ayanmullick/PSWasm/wiki/Browser-Commands#write-commands-and-streams). Browser commands cover JSON/CSV/HTML conversion, DOM events and storage, HTTP requests, and optional Azure authentication.

Single-quoted strings stay literal; double-quoted strings expand variables and subexpressions. Use `--` to pass a parameter name as positional text, as in `Write-Output -- -NoEnumerate`. See [strings and command arguments](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#expandable-strings) for quoting, escapes, and argument boundaries.

Numeric literals include hexadecimal/binary notation, exponents, size multipliers, and typed suffixes. See [numeric literals](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#numeric-literals) for integer widths, decimal precision, and arbitrary-size integers.

Use a split limit to keep the rest of a field intact. For example, `'key=a=b' -split '=',2` returns `key` and `a=b`. To compute replacement text for each regex match, pass a script block to `-replace` and read the match from `$_`. See the [operator examples](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#operators) and [regular expressions](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#regular-expressions).

Use `[int]$Count = 1` to retain a variable's type across later assignments. See [typed variables](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#typed-variables) for conversion, arrays, scope, and assignment results. Compound and chained assignments can also capture output from a command, pipeline, or `if` statement. See the [assignment examples](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#member-and-index-assignment).

Use `$local:Name`, `$script:Name`, `$global:Name`, or `$private:Name` to select variable scope explicitly. For a counter shared by page functions, initialize `$script:Count = 0` and update it with `$script:Count += 1`. See [variable scope](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#variable-scope) for child scopes, session lifetime, and variable-command `-Scope` arguments.

Use `Set-Variable PageLimit 10 -Option ReadOnly` to prevent accidental reassignment. A forced update preserves the protection. See [variable options](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#variable-options) for examples and the difference between protecting a variable and changing an item it contains.

Functions also support `local:`, `script:`, `global:`, and `private:` declarations and calls. See [function scope](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#function-scope) for visibility and shared-session behavior.

Use `&` to invoke a script block or a registered command/function by name, or `.` to run a script block/function in the current scope. `return` accepts expressions, commands, and pipelines. See [binding, scope, and return behavior](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#control-flow-and-functions) for the browser-safe subset.

Use `[CmdletBinding(PositionalBinding=$false)]` to require named arguments for parameters without an explicit position. Use `[Parameter(ValueFromRemainingArguments)]` to collect extra arguments. Function parameters also support multiline declarations, aliases, defaults, and ordered type constraints. See [parameter declarations](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#parameter-declarations).

A failed parameter conversion in an advanced function skips its body. Inside `catch`, `$_.FullyQualifiedErrorId` identifies the binding error and the function. Outside a handler, the caller's `$ErrorActionPreference` controls whether execution continues. See [error handling](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#error-handling).

Use `begin`, `process`, and `end` to initialize a function, handle each piped record, and emit a final result. Parameters can bind the whole record or one of its properties. See the [pipeline function example](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#pipeline-functions).

Use `[ordered]@{...}` when dictionary insertion order matters. Ordinary hashtables have no guaranteed enumeration order. Quote string keys in indexed lookups, for example `$Headers['Content-Type']`. See [hashtables and ordered dictionaries](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#hashtables) for statement-valued entries, typed keys, indexing, and supported methods.

Array and string indexing supports negative positions and slices. See [indexing and slices](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#indexing-and-slices) for result shape, missing values, and character results. Use `${item}?.Name` or `${items}?[0]` for [null-conditional access](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#operators), parenthesized when passed to commands. Inline block comments after member names are supported; see [comments and line continuation](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#authoring-syntax) for placement rules.

Use `$Rows.Name` or `('one','two').ToUpperInvariant()` to access members across a collection. Use `$Rows[0].PSObject.Properties.Name` to discover the column names in a JSON or CSV record. See [collection member access](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#collection-member-access) for nested collections, result shape, and supported methods.

Use `.ForEach()` to transform items and `.Where()` to filter, limit, or split a collection. After `Select-Object -ExpandProperty`, you can [update fields attached to names](samples/BrowserHost/wwwroot/index.html#expanded-fields) or [change keys in a shared hashtable](samples/BrowserHost/wwwroot/index.html#expanded-hashtables). See [collection iteration and filtering](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#collection-iteration-and-filtering) for overloads, errors, and result shape.

Use `Select-Object -First` to stop a pipeline after the requested input, or add `-Wait` to consume the remaining input. To list a group's members with the team name attached to each one, use `Select-Object -ExpandProperty Members -Property Team`. See [object pipeline commands](https://github.com/Ayanmullick/PSWasm/wiki/Browser-Commands#object-pipeline-commands).

To show a leaderboard, use `$rows | Sort-Object Score -Descending -Top 3 | Select-Object Name,Score`. The [browser sample](samples/BrowserHost/wwwroot/index.html) also shows how to exclude fields with a splatted parameter and total the selected scores with `Measure-Object -AllStats`.

Use `$_` or `$PSItem` for the current item in pipeline callbacks; `param($Item)` does not receive that item implicitly. See [callback parameters, input, and scope](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#pipeline-callback-scope).

Use `$?`, `&&`, and `||` to inspect execution status and recover from failures. See [execution status and error handling](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#execution-status) for command boundaries, retained errors, and the supported subset.

Use typed `catch` clauses to select handlers, `finally` for cleanup, and `throw` to raise or rethrow errors. See [error handling](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support#error-handling) for supported exception types, handler selection, and browser-safe error descriptors.

For [whole-number form fields](samples/BrowserHost/wwwroot/index.html#whole-quantities), use `[int]::Parse($text)` to reject fractional input. A cast such as `[int]'1.5'` rounds to `2`. Convert numeric text before using `++` or `--`. Inside `catch`, `"$_"` gives the message. Use `$_.FullyQualifiedErrorId` and `$_.CategoryInfo.Category` to decide how to respond.

PSWasm does not provide the full desktop/server PowerShell host. Providers, native processes, profiles, remoting, jobs, unrestricted filesystem access, module autoloading, and arbitrary .NET reflection are outside its browser-safe scope.

## Documentation and Contributing

* [Runtime Scope](https://github.com/Ayanmullick/PSWasm/wiki/Runtime-Scope) and [Language Support](https://github.com/Ayanmullick/PSWasm/wiki/Language-Support): numeric types and operators, assignment evaluation, output capture and pipelines, and function binding
* [Browser Commands](https://github.com/Ayanmullick/PSWasm/wiki/Browser-Commands)
* [DOM Cmdlets](https://github.com/Ayanmullick/PSWasm/wiki/DOM-Cmdlets) and [DOM Cmdlet Reference](https://github.com/Ayanmullick/PSWasm/wiki/DOM-Cmdlet-Reference)
* [Browser Usage](https://github.com/Ayanmullick/PSWasm/wiki/Browser-Usage)
* [Azure Auth Cmdlets](https://github.com/Ayanmullick/PSWasm/wiki/Azure-Auth-Cmdlets) and [Invoke-AzRestMethod](https://github.com/Ayanmullick/PSWasm/wiki/Invoke-AzRestMethod)
* [Build and Validation](https://github.com/Ayanmullick/PSWasm/wiki/Build-and-Validation): prerequisites, maintainer checks, output cleanup, and GitHub Pages deployment
* [Browser DOM Smoke](tests/BrowserDomSmoke/README.md): run browser assertions and submit their JSON report
* [Architecture and Direction](https://github.com/Ayanmullick/PSWasm/wiki/Architecture-and-Direction)

Runtime verification, browser packaging, and DOM smoke checks are documented separately from the quick start.

## License

PSWasm is available under the [MIT License](https://choosealicense.com/licenses/mit/).
