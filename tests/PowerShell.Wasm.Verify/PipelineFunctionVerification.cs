using PSWasm;

internal static class PipelineFunctionVerification
{
    private const string UnboundInputMessage =
        "The input object cannot be bound to any parameters for the command either because the command does not take pipeline " +
        "input or the input and its properties do not match any of the parameters that take pipeline input.";

    public static async ValueTask VerifyAsync()
    {
        // Native PowerShell 7.6.10 supplies these ordered stream records and parse-time side-effect checks.
        var cases = new (string Name, string Script, PowerShellWasmOutputRecord[]? Expected)[]
        {
            ("lifecycle and per-record input", """
function Show-Phase {
    param([Parameter(ValueFromPipeline)][string]$Item)
    begin { "B|$Item|input=$(@($input).Count)|bound=$($PSBoundParameters.ContainsKey('Item'))" }
    process { $items=@($input); "P|$Item|current=$_|input=$($items -join ',')|bound=$($PSBoundParameters['Item'])" }
    end { "E|$Item|input=$(@($input).Count)|bound=$($PSBoundParameters['Item'])" }
}
'one','two' | Show-Phase
""", Output("B||input=0|bound=False", "P|one|current=one|input=one|bound=one", "P|two|current=two|input=two|bound=two", "E|two|input=0|bound=two")),
            ("empty pipeline versus invocation without pipeline", """
function Show-Phase {
    param([Parameter(ValueFromPipeline)]$Item='default')
    begin {'B'}
    process {"P|$Item|input=$(@($input).Count)|bound=$($PSBoundParameters.ContainsKey('Item'))"}
    end {'E'}
}
@() | Show-Phase
'direct'; Show-Phase
""", Output("B", "E", "direct", "B", "P|default|input=0|bound=False", "E")),
            ("default body sees last bound item and all input", """
function Show-Final {
    param([Parameter(ValueFromPipeline)]$Item)
    $all=@($input)
    "last=$Item|items=$($all -join ',')|bound=$($PSBoundParameters['Item'])"
}
1,2,3 | Show-Final
""", Output("last=3|items=1,2,3|bound=3")),
            ("explicit arguments versus last bound pipeline property", """
function Read-Name {
    param([Parameter(ValueFromPipelineByPropertyName)][Alias('Label')][string]$Name)
    "last=$Name|canonical=$($PSBoundParameters.ContainsKey('Name'))|alias=$($PSBoundParameters.ContainsKey('Label'))"
}
[pscustomobject]@{Name='one'},[pscustomobject]@{Label='two'} | Read-Name
Read-Name -Label fixed
""", Output("last=two|canonical=True|alias=False", "last=fixed|canonical=True|alias=False")),
            ("property restored for rows missing it while whole object binds", """
function Show-Row {
    param([Parameter(ValueFromPipeline)]$Row, [Parameter(ValueFromPipelineByPropertyName)][Alias('Label')][string]$Name='default')
    process { "id=$($Row.Id)|name=$Name|bound=$($PSBoundParameters.ContainsKey('Name'))|value=$($PSBoundParameters['Name'])" }
}
$rows=@([pscustomobject]@{Id=1;Label='first'},[pscustomobject]@{Id=2},[pscustomobject]@{Id=3;Name='last'})
$rows | Show-Row
$rows | Show-Row -Name fixed
""", Output("id=1|name=first|bound=True|value=first", "id=2|name=default|bound=True|value=first", "id=3|name=last|bound=True|value=last", "id=1|name=fixed|bound=True|value=fixed", "id=2|name=fixed|bound=True|value=fixed", "id=3|name=fixed|bound=True|value=fixed")),
            ("exact property precedes conversion of input value", """
function Show-Length {
    param([Parameter(ValueFromPipeline,ValueFromPipelineByPropertyName)][int]$Length)
    process { "bound=$Length|type=$($Length.GetType().Name)" }
}
'12345',17 | Show-Length
""", Output("bound=5|type=Int32", "bound=17|type=Int32")),
            ("exact input value precedes property conversion", """
function Show-Length {
    param([Parameter(ValueFromPipeline,ValueFromPipelineByPropertyName)][string]$Length)
    process { "bound=$Length|type=$($Length.GetType().Name)" }
}
'abc' | Show-Length
""", Output("bound=abc|type=String")),
            ("conversion of whole object versus property conversion", """
function Read-Name {
    param([Parameter(ValueFromPipeline,ValueFromPipelineByPropertyName)][string]$Name)
    process { "name=$Name" }
}
[pscustomobject]@{Name='exact'},[pscustomobject]@{Name=12} | Read-Name
""", Output("name=exact", "name=@{Name=12}")),
            ("ineligible record reports an error and later rows still bind", """
function Read-Name {
    param([Parameter(ValueFromPipelineByPropertyName)][string]$Name)
    begin { 'B' }
    process { "P|$Name" }
    end { 'E' }
}
[pscustomobject]@{Name='first'},[pscustomobject]@{Id=2},[pscustomobject]@{Name='last'} | Read-Name
""", [
                new("Output", "B"),
                new("Output", "P|first"),
                new("Error", UnboundInputMessage),
                new("Output", "P|last"),
                new("Output", "E")
            ]),
            ("explicitly bound sole pipeline parameter rejects incoming records", """
function Read-Name {
    param([Parameter(ValueFromPipelineByPropertyName)][string]$Name)
    begin { "B|$Name" }
    process { "P|$Name" }
    end { "E|$Name" }
}
[pscustomobject]@{Name='incoming'} | Read-Name -Name fixed
""", [
                new("Output", "B|fixed"),
                new("Error", UnboundInputMessage),
                new("Output", "E|fixed")
            ]),
            ("plain function collects input without binding a parameter", """
function Read-All { param($Item='default'); $all=@($input); "$Item|$($all -join ',')|bound=$($PSBoundParameters.ContainsKey('Item'))" }
1,2 | Read-All
""", Output("default|1,2|bound=False")),
            ("explicit null pipeline supplies one record", """
function Read-Value {
    param([Parameter(ValueFromPipeline)]$Value)
    process { "null=$($null -eq $Value)|bound=$($PSBoundParameters.ContainsKey('Value'))|input=$(@($input).Count)" }
}
$null | Read-Value
""", Output("null=True|bound=True|input=1")),
            ("function phases interleave with downstream processing", """
$state=@{trace=''}
function Source {
    begin {$state.trace+='B'}
    process {$state.trace+="s$_"; $_; $state.trace+='r'}
    end {$state.trace+='E'}
}
function Sink {
    begin {$state.trace+='b'}
    process {$state.trace+="t$_"}
    end {$state.trace+='e'}
}
1,2 | Source | Sink
$state.trace
""", Output("Bbs1t1rs2t2rEe")),
            ("downstream early stop skips source tail and end", """
$state=@{trace=''}
function Source {
    begin {$state.trace+='B'}
    process {$state.trace+="p$_"; $_; $state.trace+='r'}
    end {$state.trace+='E'}
}
1..3 | Source | Select-Object -First 1
$state.trace
""", Output("1", "Bp1")),
            ("local scope persists between phases and is isolated after return", """
$label='caller'
function Count-Input {
    begin { $label='local'; $n=0 }
    process { ++$n; "$label|$n|$_" }
    end { "end|$n" }
}
4,5 | Count-Input
$label
""", Output("local|1|4", "local|2|5", "end|2", "caller")),
            ("named function reached by call and dot operators", """
function Update-Total {
    param([Parameter(ValueFromPipeline)]$Value)
    begin { $total=0 }
    process { $total+=$Value }
    end { $total }
}
$total=90; 1,2 | & 'Update-Total'; $total
3,4 | . Update-Total; $total
""", Output("3", "90", "7", "7")),
            ("script block by call and dot operators", """
$body={
    param([Parameter(ValueFromPipeline)]$Value)
    begin { $sum=0 }
    process { $sum+=$Value }
    end { $sum }
}
$sum=90; 1,2 | & $body; $sum
3,4 | . $body; $sum
""", Output("3", "90", "7", "7")),
            ("begin and end without process buffer input", """
function Read-Whole {
    begin { "B|$(@($input).Count)" }
    end { "E|$(@($input) -join ',')" }
}
1,2,3 | Read-Whole
@() | Read-Whole
""", Output("B|0", "E|1,2,3", "B|0", "E|")),
            ("phase order follows lifecycle independently of declaration order", """
function Source { end {'end'} process {"p$_"} begin {'begin'} }
1,2 | Source
""", Output("begin", "p1", "p2", "end")),
            ("return finishes the active phase invocation", """
function Read-Row {
    begin { 'before'; return; 'never' }
    process { "row=$_"; if($_ -eq 1){return}; 'tail' }
    end { 'end' }
}
1,2 | Read-Row
""", Output("before", "row=1", "row=2", "tail", "end")),
            ("phase output streams preserve source order", """
function Show-Row {
    begin { 'begin' }
    process { Write-Warning "warning=$_"; "row=$_" }
    end { Write-Warning 'finished'; 'end' }
}
1,2 | Show-Row
""", [
                new("Output", "begin"),
                new("Warning", "warning=1"),
                new("Output", "row=1"),
                new("Warning", "warning=2"),
                new("Output", "row=2"),
                new("Warning", "finished"),
                new("Output", "end")
            ]),
            ("direct invocation with explicit arguments before begin", """
function Show-Param {
    param([Parameter(ValueFromPipeline)][int]$Value=7)
    begin { "B|$Value|$($PSBoundParameters.ContainsKey('Value'))" }
    process { "P|$Value|$($null -eq $_)|$(@($input).Count)" }
    end { "E|$Value" }
}
Show-Param -Value 3
""", Output("B|3|True", "P|3|True|0", "E|3")),
            ("canonical property takes precedence over its alias", """
function Show-Name {
    param([Parameter(ValueFromPipelineByPropertyName)][Alias('Label')]$Name)
    process { "$Name|$($PSBoundParameters['Name'])|$($PSBoundParameters.ContainsKey('Label'))" }
}
[pscustomobject]@{Label='alias';Name='canonical'} | Show-Name
""", Output("canonical|canonical|False")),
            ("input conversion and final property conversion", """
function Read-Number {
    param([Parameter(ValueFromPipeline,ValueFromPipelineByPropertyName)][int]$N)
    process {"$N|$($N.GetType().Name)"}
}
'18',[pscustomobject]@{N='23'} | Read-Number
""", Output("18|Int32", "23|Int32")),
            ("observer sees binding failures as nonterminating and respects stop action", """
function Read-Name {
    param([Parameter(ValueFromPipelineByPropertyName)]$Name)
    process { "P|$Name" }
    end { 'end' }
}
try { [pscustomobject]@{Id=1} | Read-Name -ErrorAction Stop; 'unexpected' } catch { 'caught' }
""", Output("caught")),
            ("named blocks in nested functions retain independent scopes", """
function Outer {
    param([Parameter(ValueFromPipeline)]$Row)
    begin { function Inner { process { "inner=$_" } }; $n=0 }
    process { $n++; $Row | Inner }
    end { "outer=$n" }
}
'a','b' | Outer
""", Output("inner=a", "inner=b", "outer=2")),
            ("duplicate process phase", """
$Guard='changed'; function T { process {} process {} }
""", null),
            ("ordinary statement after a named phase", """
$Guard='changed'; function T { begin {} 'next' }
""", null),
            ("duplicate end in a script block", """
$Guard='changed'; $b={end {} end {}}
""", null),
            ("missing named phase body", """
$Guard='changed'; function T { begin {} process }
""", null),
            ("parameter block after a named phase", """
$Guard='changed'; function T { begin {} param($x) }
""", null),
            ("phase current item inherits caller until process updates it", """
function Observe {
    begin { "B|$_" }
    process { "P|$_"; $_="changed-$_" }
    end { "E|$_" }
}
'caller' | ForEach-Object { 1,2 | Observe; "after=$_"; @() | Observe; "after-empty=$_" }
""", Output("B|caller", "P|1", "P|2", "E|changed-2", "after=caller", "B|caller", "E|caller", "after-empty=caller")),
            ("dot invocation restores caller automatic current item", """
function Observe {
    begin { $localValue='begin'; "B|$_" }
    process {$localValue="local-$_"; $_="changed-$_"}
    end {"E|$_|$localValue"}
}
'caller' | ForEach-Object { $localValue='outer'; 3 | . Observe; "caller=$_|$localValue" }
""", Output("B|caller", "E|changed-3|local-3", "caller=caller|local-3")),
            ("single callback script blocks with individual and mixed named sections", """
1 | ForEach-Object {process {"process=$_"}}
2 | ForEach-Object {end {"end=$_"}}
try { 3 | ForEach-Object {begin {'unexpected'}} } catch { 'begin-rejected' }
try { 4 | ForEach-Object {process {'unexpected'} end {'unexpected'}} } catch { 'mixed-rejected' }
""", Output("process=1", "end=2", "begin-rejected", "mixed-rejected")),
            ("explicit true and false pipeline attribute flags", """
function Show-Row {
    param([Parameter(ValueFromPipeline=$true)]$Row, [Parameter(ValueFromPipelineByPropertyName=$false)]$Name='default')
    process {"row=$($Row.Name)|name=$Name|bound=$($PSBoundParameters.ContainsKey('Name'))"}
}
[pscustomobject]@{Name='Ada'} | Show-Row
""", Output("row=Ada|name=default|bound=False")),
            ("ordinary function named end remains callable", """
function Run-Ordinary { function end { 'ordinary' }; end }
Run-Ordinary
""", Output("ordinary")),
            ("named phase permits a newline before its body", """
function Run-Phase { process
{ 'row' } }
Run-Phase
""", Output("row")),
            ("pipeline flags are read from attribute argument names", """
function Read-Row {
    param(
        [Parameter(ValueFromPipeline)]$Row,
        [Parameter(ValueFromPipeline=$false,ValueFromPipelineByPropertyName)]$Label,
        [Parameter(HelpMessage='ValueFromPipeline')]$Text='fallback'
    )
    process { "$($Row.Id)|$Label|$Text|$($PSBoundParameters.ContainsKey('Text'))" }
}
[pscustomobject]@{Id=1;Label='label';Text='unexpected'} | Read-Row
""", Output("1|label|fallback|False")),
            ("semicolon cannot separate phase keyword and body", """
$Guard='changed'; function T { process;{1} }
""", null),
            ("nonconstant pipeline attribute value", """
$Guard='changed'; function T { param([Parameter(ValueFromPipeline=$global:flag)]$x) $x }
""", null),
            ("duplicate argument inside one parameter attribute", """
$Guard='changed'; function T { param([Parameter(ValueFromPipeline,ValueFromPipeline)]$x) $x }
""", null),
            ("dictionary keys are not adapted pipeline properties", """
function Read-Row {
    param([Parameter(ValueFromPipeline)]$Row,
          [Parameter(ValueFromPipelineByPropertyName)]$Name='absent',
          [Parameter(ValueFromPipelineByPropertyName)][int]$Count)
    process {"$Name|$Count|$($PSBoundParameters.ContainsKey('Name'))"}
}
@{Name='map';Count=99;Other=0},[ordered]@{Name='ordered';Count=98},[pscustomobject]@{Name='object';Count=7} | Read-Row
""", Output("absent|3|False", "absent|2|False", "object|7|True")),
            ("validation failure retains input record and subsequent valid row runs", """
function Accept-Group {
    param([Parameter(ValueFromPipelineByPropertyName)][ValidateSet('green','blue')][string]$Group)
    process { "ok=$Group" }
}
$Error.Clear()
$rows=[pscustomobject]@{Group='red';Id=1},[pscustomobject]@{Group='blue';Id=2}
$rows | Accept-Group -ErrorAction SilentlyContinue
$Error.Count; $Error[0].FullyQualifiedErrorId; $Error[0].TargetObject.Id; $Error[0].TargetObject.Group
""", Output("ok=blue", "1", "ParameterArgumentValidationError,Accept-Group", "1", "red")),
            ("failed conversion returns an input binding error then next record succeeds", """
function Accept-Number {
    param([Parameter(ValueFromPipeline)][int]$Count)
    process { "ok=$Count" }
}
$Error.Clear()
'not-a-number','12' | Accept-Number -ErrorAction SilentlyContinue
$Error.Count; $Error[0].FullyQualifiedErrorId; "target=$($Error[0].TargetObject)"
""", Output("ok=12", "1", "InputObjectNotBound,Accept-Number", "target=not-a-number")),
            ("optional parameters restore their declared default after a bound record", """
function Observe {
    param([Parameter(ValueFromPipeline)]$Row, [Parameter(ValueFromPipelineByPropertyName)]$Name='default')
    begin { $Name='from-begin' }
    process { "id=$($Row.Id)|name=$Name|key=$($PSBoundParameters.ContainsKey('Name'))|bound=$($PSBoundParameters['Name'])"; $Name="edit-$($Row.Id)" }
}
$rows=[pscustomobject]@{Id=1},[pscustomobject]@{Id=2},[pscustomobject]@{Id=3;Name='bound'},[pscustomobject]@{Id=4},[pscustomobject]@{Id=5}
$rows | Observe
""", Output("id=1|name=from-begin|key=False|bound=", "id=2|name=edit-1|key=False|bound=", "id=3|name=bound|key=True|bound=bound", "id=4|name=default|key=True|bound=bound", "id=5|name=edit-4|key=True|bound=bound")),
            ("advanced function with no pipeline parameter rejects each incoming record", """
function Observe {
    [CmdletBinding()] param($Text='default')
    begin { 'B' }
    process { "P|$Text" }
    end { 'E' }
}
$Error.Clear(); 1,2 | Observe -ErrorAction SilentlyContinue
$Error.Count; $Error[0].FullyQualifiedErrorId; $Error[0].TargetObject; $Error[1].TargetObject
Observe -Text direct
""", Output("B", "E", "2", "InputObjectNotBound,Observe", "2", "1", "B", "P|direct", "E")),
            ("output type metadata preserves ordinary function pipeline semantics", """
function Observe {
    [OutputType([string])] param($Text='default')
    process { "row=$_|text=$Text|bound=$($PSBoundParameters.ContainsKey('Text'))" }
}
1,2 | Observe
""", Output("row=1|text=default|bound=False", "row=2|text=default|bound=False")),
            ("absent and null alias properties preserve distinct bound keys and local state", """
function Observe {
    param([Parameter(ValueFromPipeline)]$Row,
          [Parameter(ValueFromPipelineByPropertyName)][Alias('AliasValue')]$Name='fallback')
    process { "id=$($Row.Id)|null=$($null -eq $Name)|value=<$Name>|bound=$($PSBoundParameters.ContainsKey('Name'))" }
}
$rows=[pscustomobject]@{Id=1},[pscustomobject]@{Id=2;AliasValue=$null},[pscustomobject]@{Id=3},[pscustomobject]@{Id=4;AliasValue='last'}
$rows | Observe
""", Output("id=1|null=False|value=<fallback>|bound=False", "id=2|null=True|value=<>|bound=True", "id=3|null=False|value=<fallback>|bound=True", "id=4|null=False|value=<last>|bound=True")),
            ("advanced typed string conversion of plain and custom objects", """
function Observe {
    param([Parameter(ValueFromPipeline)][string]$Text)
    process { "value=$Text|type=$($Text.GetType().Name)" }
}
'text',([pscustomobject][ordered]@{Name='Ada';Score=2}),42 | Observe
""", Output("value=text|type=String", "value=@{Name=Ada; Score=2}|type=String", "value=42|type=String")),
            ("process input repeatability distinguishes basic and advanced functions", """
function Basic { process { "$(@($input).Count)/$(@($input).Count)" } }
function Advanced { param([Parameter(ValueFromPipeline)]$Row); process { "$(@($input).Count)/$(@($input).Count)" } }
1,2 | Basic
1,2 | Advanced
""", Output("1/0", "1/0", "1/1", "1/1")),
            ("buffered end input repeatability distinguishes basic and advanced functions", """
function Basic { end { "$(@($input).Count)/$(@($input).Count)" } }
function Advanced { param([Parameter(ValueFromPipeline)]$Row); end { "$(@($input).Count)/$(@($input).Count)" } }
1,2 | Basic
1,2 | Advanced
""", Output("2/0", "2/2")),
            ("default evaluation before processing and empty pipelines", """
$state=@{trace=''}
function Source { $state.trace+='S'; 1; $state.trace+='T'; 2 }
function Basic { param($P=$($state.trace+='d'; 'default')); process { $state.trace+='p' } }
function Advanced { param([Parameter(ValueFromPipeline)]$Row, $P=$($state.trace+='D'; 'default')); process { $state.trace+='P' } }
Source | Basic; $state.trace
$state.trace=''; Source | Advanced; $state.trace
$state.trace=''; @() | Basic; "empty-basic=<$($state.trace)>"
$state.trace=''; @() | Advanced; "empty-advanced=<$($state.trace)>"
""", Output("SdpTp", "DSPTP", "empty-basic=<>", "empty-advanced=<D>")),
            ("explicit arguments evaluate once before all phases", """
$trace=@{n=0}
function Observe {
    param([Parameter(ValueFromPipeline)]$Row, $Seed)
    begin { "begin=$Seed" }
    process { "row=$Row|seed=$Seed" }
    end { "end=$Seed" }
}
1,2 | & 'Observe' -Seed (++$trace.n)
$trace.n
""", Output("begin=1", "row=1|seed=1", "row=2|seed=1", "end=1", "1")),
            ("defaults relative to upstream begin process and end", """
function Source { begin {$global:trace+='b'} process {$global:trace+='p';1} end {$global:trace+='e'} }
function BasicProcess($v=$($global:trace+='d';5)){process {$global:trace+='P'} end {$global:trace+='E'}}
function BasicEnd($v=$($global:trace+='d';5)){end {$global:trace+='E'}}
function BasicBegin($v=$($global:trace+='d';5)){begin {$global:trace+='B'} process {$global:trace+='P'} end {$global:trace+='E'}}
function Advanced {param([Parameter(ValueFromPipeline)]$Row,$v=$($global:trace+='d';5));process {$global:trace+='P'} end {$global:trace+='E'}}
$global:trace=''; Source | BasicProcess; $global:trace
$global:trace=''; Source | BasicEnd; $global:trace
$global:trace=''; Source | BasicBegin; $global:trace
$global:trace=''; Source | Advanced; $global:trace
""", Output("bpdPeE", "bpedE", "bdBpPeE", "dbpPeE")),
            ("inline parameters and separated named blocks can occur out of order", """
function Read-Inline([Parameter(ValueFromPipeline)]$Row) {
    eNd {'E'}; PROcess <# comment #>
    { "row=$Row" }; bEGin {'B'}
}
1,2 | Read-Inline
""", Output("B", "row=1", "row=2", "E")),
            ("property conversion errors preserve input and continue", """
function Read-Value {
    param([Parameter(ValueFromPipelineByPropertyName)][int]$Num)
    process { "row=$Num" }
}
[pscustomobject]@{Num='bad'},[pscustomobject]@{Num='8'} | Read-Value -ErrorAction SilentlyContinue
$Error[0].FullyQualifiedErrorId
$Error[0].Exception.Message
$Error[0].TargetObject.Num
""", Output("row=8", "ParameterArgumentTransformationError,Read-Value", "Cannot process argument transformation on parameter 'Num'. Cannot convert value \"bad\" to type \"System.Int32\". Error: \"The input string 'bad' was not in a correct format.\"", "bad")),
            ("custom objects expose only declared pipeline properties", """
function Read-Entry {
    param([Parameter(ValueFromPipeline)]$Row,
          [Parameter(ValueFromPipelineByPropertyName)]$Keys='missing',
          [Parameter(ValueFromPipelineByPropertyName)]$Count='missing')
    process { "$Keys/$Count" }
}
[pscustomobject]@{Name='row'},[pscustomobject]@{Keys='visible';Count=7} | Read-Entry
""", Output("missing/missing", "visible/7")),
            ("pipeline-bound keys follow native binding pass order", """
function Read-Fields {
    param([Parameter(ValueFromPipelineByPropertyName)]$Name,
          [Parameter(ValueFromPipelineByPropertyName)]$A,
          [Parameter(ValueFromPipelineByPropertyName)]$B)
    process { $PSBoundParameters.Keys -join ',' }
}
[pscustomobject]@{A=1;B=2;Name='n'} | Read-Fields
""", Output("B,A,Name")),
            ("qualified parameter attribute can bind within one shared named set", """
function Read-Entry {
    param([System.Management.Automation.ParameterAttribute(ParameterSetName='Row',ValueFromPipelineByPropertyName)][Alias('Label')]$Name,
          [Parameter(ParameterSetName='Row')]$Prefix)
    process {"$Prefix/$Name"}
}
[pscustomobject]@{Label='one'},[pscustomobject]@{Name='two'} | Read-Entry -Prefix item
""", Output("item/one", "item/two"))
        };

        var failures = new List<string>();
        foreach (var (name, script, expected) in cases)
        {
            var runtime = new PowerShellWasmRuntime();
            try
            {
                if (expected is null)
                {
                    await VerifyParseRejectionAsync(runtime, script);
                    continue;
                }

                var result = await runtime.ExecuteAsync(script);
                if (!result.Records.SequenceEqual(expected))
                    failures.Add($"{name}: expected [{Format(expected)}], received [{Format(result.Records)}]");
            }
            catch (Exception error) { failures.Add($"{name}: {error.Message}"); }
        }

        Console.WriteLine($"Pipeline function scenarios: {cases.Length - failures.Count}/{cases.Length} passed.");
        if (failures.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));

        // Distinct named parameter sets are outside the browser runtime's pipeline binding subset.
        await VerifyParseRejectionAsync(new PowerShellWasmRuntime(), """
$Guard='changed'
function Read-Set {
    param([Parameter(ParameterSetName='A',ValueFromPipeline)]$a, [Parameter(ParameterSetName='B')]$b)
    process {$a}
}
""", "multiple named parameter sets");
    }

    private static async ValueTask VerifyParseRejectionAsync(PowerShellWasmRuntime runtime, string script, string? expectedMessage = null)
    {
        await runtime.ExecuteAsync("$Guard='unchanged'");
        try { await runtime.ExecuteAsync(script); }
        catch (InvalidOperationException error) when (expectedMessage is null || error.Message.Contains(expectedMessage, StringComparison.OrdinalIgnoreCase))
        {
            if ((await runtime.ExecuteAsync("$Guard")).Text == "unchanged") return;
            throw new InvalidOperationException("Executed a statement before rejecting the declaration.");
        }
        throw new InvalidOperationException("Accepted a declaration that should be rejected.");
    }

    private static PowerShellWasmOutputRecord[] Output(params string[] lines) =>
        lines.Select(text => new PowerShellWasmOutputRecord("Output", text)).ToArray();

    private static string Format(IEnumerable<PowerShellWasmOutputRecord> records) =>
        string.Join(" | ", records.Select(record => $"{record.Stream}: {record.Text}"));
}
