using PSWasm;
using PSWasm.Language;

internal static class SplatForwardingVerification
{
    private const string Target = """
function Show-Call {
    param([Alias('t')]$Tag='unset', [switch]$Flag)
    "tag=<$Tag>|flag=$([bool]$Flag)|extra=<$($args -join ',')>|bound=$($PSBoundParameters.Count)"
}
""" + "\n";

    private const string Relay = """
function Relay { Show-Call @args }
""" + "\n";

    private const string Shape = """
function Show-Shape {
    param($Item='omitted')
    "bound=$($PSBoundParameters.ContainsKey('Item'))|null=$($null -eq $Item)|count=$($args.Count)"
}
""" + "\n";

    private const string ValueTypes = """
function Show-Values { $args.Count; foreach ($item in $args) { if ($null -eq $item) { '<null>' } else { "$($item.GetType().Name):$item" } } }
""" + "\n";

    private static void VerifyMarkerAst()
    {
        var script = new PowerShellWasmRuntime().Parse("Write-Output -- -Name.part --");
        if (script.Statements.Single() is not CommandStatementAst { Command: var call } ||
            call.Parameters is not [{ Name: "-", Value: null } marker] ||
            call.Arguments is not [{ Value: StringExpressionAst { Value: "-Name" } },
                                   { Value: StringExpressionAst { Value: ".part" } },
                                   { Value: StringExpressionAst { Value: "--" } }] ||
            !(marker.SourceOrder < call.Arguments[0].SourceOrder && call.Arguments[0].SourceOrder < call.Arguments[1].SourceOrder &&
              call.Arguments[1].SourceOrder < call.Arguments[2].SourceOrder))
            throw new InvalidOperationException("The command AST lost the marker or the ordering of its positional arguments.");
    }

    public static async ValueTask VerifyAsync()
    {
        VerifyMarkerAst();
        // Native PowerShell 7.6.10 distinguishes retained parameter tokens from strings with identical text.
        var cases = new (string Name, string Script, string[] Expected)[]
        {
            ("standalone marker and duplicate markers", Target + """
Show-Call --
Show-Call -- -- -Flag
Show-Call -- -- --
""", ["tag=<unset>|flag=False|extra=<>|bound=0", "tag=<-->|flag=False|extra=<-Flag>|bound=1",
                "tag=<-->|flag=False|extra=<-->|bound=1"]),
            ("bind preceding names and pass following names positionally", Target + """
Show-Call -- -Tag red -Flag
Show-Call -Flag -- -Tag red
Show-Call -Tag red -- -Flag
""", ["tag=<-Tag>|flag=False|extra=<red,-Flag>|bound=1", "tag=<-Tag>|flag=True|extra=<red>|bound=2",
                "tag=<red>|flag=False|extra=<-Flag>|bound=1"]),
            ("pending parameter crosses the marker", Target + """
Show-Call -Tag -- -Flag
Show-Call -Tag -- --
try { Show-Call -Tag -- } catch { 'missing-tag-value' }
""", ["tag=<-Flag>|flag=False|extra=<>|bound=1", "tag=<-->|flag=False|extra=<>|bound=1", "missing-tag-value"]),
            ("colon name and value stay distinct after the marker", ValueTypes + """
Show-Values -- -Tag:red -Flag:$false -Num:42 -Missing:$null
""", ["8", "String:-Tag:", "String:red", "String:-Flag:", "Boolean:False", "String:-Num:", "Int32:42",
                "String:-Missing:", "<null>"]),
            ("detached colon and expression values", ValueTypes + """
Show-Values -- -Name: (2+4) -Optional:
Show-Values -- -Names:one,two
""", ["3", "String:-Name:", "Int32:6", "String:-Optional:", "2", "String:-Names:", "Object[]:one two"]),
            ("argument expression types after the marker", ValueTypes + """
$n=4
Show-Values -- -switch -1 3 4+5 (2+2) $n "v$n"
""", ["7", "String:-switch", "String:-1", "Int32:3", "String:4+5", "Int32:4", "Int32:4", "String:v4"]),
            ("quoted escaped and computed markers are data", Target + """
$text='-'+'-'
Show-Call '--' -Flag
Show-Call "--" -Flag
Show-Call `-- -Flag
Show-Call -`- -Flag
Show-Call $text -Flag
Show-Call ('--') -Flag
""", Enumerable.Repeat("tag=<-->|flag=True|extra=<>|bound=2", 6).ToArray()),
            ("marker lookalikes remain positional text", Target + """
Show-Call --Flag -Flag
Show-Call --- -Flag
Show-Call '--Tag' -Flag
""", ["tag=<--Flag>|flag=True|extra=<>|bound=2", "tag=<--->|flag=True|extra=<>|bound=2",
                "tag=<--Tag>|flag=True|extra=<>|bound=2"]),
            ("recognized dash spellings terminate binding", Target + """
Show-Call –– -Flag
Show-Call —- -Flag
Show-Call -― -Flag
""", Enumerable.Repeat("tag=<-Flag>|flag=False|extra=<>|bound=1", 3).ToArray()),
            ("marker demotes forwarded tokens at call site", Target + Relay + """
Relay -- -Tag red -Flag
Relay -Flag -- -Tag red
""", ["tag=<-Tag>|flag=False|extra=<red,-Flag>|bound=1", "tag=<-Tag>|flag=True|extra=<red>|bound=2"]),
            ("forwarded and literal parameter tokens stay distinguishable", Target + """
function Send-Marked { Show-Call -- @args -Flag }
Send-Marked -Tag red
Send-Marked '--' -Flag
""", ["tag=<red>|flag=False|extra=<-Flag>|bound=1", "tag=<-->|flag=True|extra=<-Flag>|bound=2"]),
            ("mixed dictionary and array splats after marker", Target + """
$named=@{Tag='map'}
$seq='-Flag','tail'
Show-Call -- @named @seq -Tag other
Show-Call -- @seq
""", ["tag=<map>|flag=False|extra=<-Flag,tail,-Tag,other>|bound=1", "tag=<-Flag>|flag=False|extra=<tail>|bound=1"]),
            ("marker respects command and pipeline boundaries", Target + """
Show-Call -- -Flag | ForEach-Object { $_ }; Show-Call -Flag
Show-Call -- (Show-Call -Flag)
""", ["tag=<-Flag>|flag=False|extra=<>|bound=1", "tag=<unset>|flag=True|extra=<>|bound=1",
                "tag=<tag=<unset>|flag=True|extra=<>|bound=1>|flag=False|extra=<>|bound=1"]),
            ("both call operators preserve argument-mode marker", Target + """
& 'Show-Call' -- -Flag
. Show-Call -- -Flag
& {param($Name); "name=$Name|args=$($args -join ',')"} -- -Name x
""", ["tag=<-Flag>|flag=False|extra=<>|bound=1", "tag=<-Flag>|flag=False|extra=<>|bound=1", "name=-Name|args=x"]),
            ("explicit marker leaves command common parameters positional", Target + """
Show-Call -- -ErrorAction Stop
Show-Call -- -Verbose -Tag extra
""", ["tag=<-ErrorAction>|flag=False|extra=<Stop>|bound=1", "tag=<-Verbose>|flag=False|extra=<-Tag,extra>|bound=1"]),
            ("marker following splats and before named arrays", Target + """
$named=@{Tag='from-map'}
Show-Call @named -- -Flag
$seq='--','-Flag'
Show-Call @seq -Flag
""", ["tag=<from-map>|flag=False|extra=<-Flag>|bound=1", "tag=<-->|flag=True|extra=<-Flag>|bound=2"]),
            ("cmdlet receives named-looking input as positional values", """
Write-Output -- -InputObject two
Write-Output -- -NoEnumerate $true
""", ["-InputObject", "two", "-NoEnumerate", "True"]),
            ("parameter-like values retain spelling after the marker", ValueTypes + """
$x=5
Show-Values -- -Name:$x -Dash-Name --long:2 -Flag:$true
""", ["6", "String:-Name:", "Int32:5", "String:-Dash-Name", "String:--long:2", "String:-Flag:", "Boolean:True"]),
            ("marker combines with stream redirection", """
Write-Output -- -ErrorAction Stop 2>&1
""", ["-ErrorAction", "Stop"]),
            ("delimiter and literal values preserve Unicode spelling", ValueTypes + """
Show-Values —– –Name —flag:2 ―Keep ――
""", ["5", "String:–Name", "String:—flag:", "Int32:2", "String:―Keep", "String:――"]),
            ("adjacent parameter text and its following value", ValueTypes + """
$x=5
Show-Values -- -foo.bar -prefix$x -Label:one:two -Tag:-- -Note:
""", ["8", "String:-foo", "String:.bar", "String:-prefix$x", "String:-Label:", "String:one:two", "String:-Tag:", "String:--", "String:-Note:"]),
            ("parameter-shaped array elements before and after a marker", ValueTypes + """
Show-Values a,-q
Show-Values -- a,-q
Show-Values a,-q:v
Show-Values -- a,-q:v
""", ["1", "Object[]:a -q", "1", "Object[]:a -q", "2", "Object[]:a -q:", "String:v", "2", "Object[]:a -q:",
                "String:v"]),
            ("attached expression and scriptblock delimiters and expression decrement", Target + """
Show-Call --(1+2) -Flag
function Use-Body($Body,[switch]$Flag) { & $Body; [bool]$Flag; $args }
Use-Body --{ 'ok' } -Flag
$n=4
$n--
$n
--$n
$n
""", ["tag=<3>|flag=False|extra=<-Flag>|bound=1", "ok", "False", "-Flag", "3", "2"]),
            ("embedded and quoted dash words retain binding", Target + """
$x='suffix'
Show-Call --$x -Flag
Show-Call a-- -Flag
Show-Call --'suffix' -Flag
Show-Call —–"suffix" –Flag
Show-Call 'hello'-- -Flag
""", ["tag=<--suffix>|flag=True|extra=<>|bound=2", "tag=<a-->|flag=True|extra=<>|bound=2",
                "tag=<--suffix>|flag=True|extra=<>|bound=2", "tag=<—–suffix>|flag=True|extra=<>|bound=2",
                "tag=<hello>|flag=False|extra=<-Flag>|bound=1"]),
            ("genuine named and switch tokens", Target + Relay + """
Relay -Flag -Tag red;
Relay -t blue -Flag;
Relay -Tag green
""", ["tag=<red>|flag=True|extra=<>|bound=2", "tag=<blue>|flag=True|extra=<>|bound=2", "tag=<green>|flag=False|extra=<>|bound=1"]),
            ("quoted and constructed named-looking strings", Target + Relay + """
Relay '-Tag' red;
$text='-'+'Tag';
Relay $text red;
Relay "-Flag"
""", ["tag=<-Tag>|flag=False|extra=<red>|bound=1", "tag=<-Tag>|flag=False|extra=<red>|bound=1", "tag=<-Flag>|flag=False|extra=<>|bound=1"]),
            ("double hyphen named-looking literals", Target + Relay + """
Relay '--Tag' red;
$text='--'+'Flag';
Relay $text;
Relay '--' blue
""", ["tag=<--Tag>|flag=False|extra=<red>|bound=1", "tag=<--Flag>|flag=False|extra=<>|bound=1", "tag=<-->|flag=False|extra=<blue>|bound=1"]),
            ("plain array leaves named-looking strings positional", Target + """
$p='-Flag','-Tag','red';
Show-Call @p
""", ["tag=<-Flag>|flag=False|extra=<-Tag,red>|bound=1"]),
            ("unbound switch followed by a positional argument", Target + Relay + """
Relay -Flag red;
Relay -Flag $false;
Relay -Flag:$false red
""", ["tag=<red>|flag=True|extra=<>|bound=2", "tag=<False>|flag=True|extra=<>|bound=2", "tag=<False>|flag=True|extra=<red>|bound=2"]),
            ("forwarded explicit inline values", Target + Relay + """
Relay -Tag:red -Flag:$false;
Relay -Flag:$true -Tag:$null;
Relay -Tag:('-'+'Flag')
""", ["tag=<red>|flag=True|extra=<False>|bound=2", "tag=<>|flag=True|extra=<True>|bound=2", "tag=<-Flag>|flag=False|extra=<>|bound=1"]),
            ("forwarded ordinary argument value resembling a switch", Target + Relay + """
Relay -Tag '-Flag';
$x='-'+'Flag';
Relay -Tag $x;
Relay -Tag:'-Flag'
""", ["tag=<-Flag>|flag=False|extra=<>|bound=1", "tag=<-Flag>|flag=False|extra=<>|bound=1", "tag=<-Flag>|flag=False|extra=<>|bound=1"]),
            ("duplicate genuine names remain binding errors", Target + Relay + """
try { Relay -Tag red -Tag blue } catch { 'duplicate' };
try { Relay -Flag -Flag } catch { 'duplicate-switch' }
""", ["duplicate", "duplicate-switch"]),
            ("duplicate forwarded and explicit names", Target + """
function Relay { try { Show-Call -Tag fixed @args } catch { 'prior-duplicate' };
try { Show-Call @args -Tag fixed } catch { 'later-duplicate' } };
Relay -Tag extra;
Relay '-Tag'
""", ["prior-duplicate", "later-duplicate", "tag=<fixed>|flag=False|extra=<-Tag>|bound=1", "tag=<fixed>|flag=False|extra=<-Tag>|bound=1"]),
            ("unknown named token remains in simple function args", Target + Relay + """
Relay -Other red loose;
Relay -Other:$false loose
""", ["tag=<loose>|flag=False|extra=<-Other,red>|bound=1", "tag=<loose>|flag=False|extra=<-Other:,False>|bound=1"]),
            ("markers survive two wrappers", Target + Relay + """
function Relay-Again { Relay @args };
Relay-Again -Flag -Tag teal;
Relay-Again '-Flag'
""", ["tag=<teal>|flag=True|extra=<>|bound=2", "tag=<-Flag>|flag=False|extra=<>|bound=1"]),
            ("same arguments can feed two downstream calls", Target + """
function Relay { Show-Call @args;
Show-Call @args };
Relay -Flag -Tag teal
""", ["tag=<teal>|flag=True|extra=<>|bound=2", "tag=<teal>|flag=True|extra=<>|bound=2"]),
            ("bound parameter dictionary and remaining arguments", Target + """
function Relay { param([Alias('t')]$Tag);
Show-Call @PSBoundParameters @args };
Relay -t red -Flag;
Relay -t red '-Flag'
""", ["tag=<red>|flag=True|extra=<>|bound=2", "tag=<red>|flag=False|extra=<-Flag>|bound=1"]),
            ("ordinary array alias retains forwarding behavior", Target + """
function Relay { $p=$args;
Show-Call @p };
Relay -Tag red -Flag
""", ["tag=<red>|flag=True|extra=<>|bound=2"]),
            ("array subexpression and shallow copies preserve marked elements", Target + """
function Relay { $p=@($args);
Show-Call @p;
$p=$args + @();
Show-Call @p };
Relay -Tag red -Flag
""", ["tag=<red>|flag=True|extra=<>|bound=2", "tag=<red>|flag=True|extra=<>|bound=2"]),
            ("rebuilding string content removes forwarding behavior", Target + """
function Relay { $p=@("$($args[0])",$args[1]);
Show-Call @p;
$p=@((''+$args[0]),$args[1]);
Show-Call @p };
Relay -Tag red
""", ["tag=<-Tag>|flag=False|extra=<red>|bound=1", "tag=<-Tag>|flag=False|extra=<red>|bound=1"]),
            ("string cast and indexing a forwarded token", Target + """
function Relay { $v=[string]$args[0];
$p=@($v,$args[1]);
Show-Call @p;
$v=$args[0];
$p=@($v,$args[1]);
Show-Call @p };
Relay -Tag red
""", ["tag=<-Tag>|flag=False|extra=<red>|bound=1", "tag=<red>|flag=False|extra=<>|bound=1"]),
            ("ordinary positional passing of marked tokens", Target + """
function Relay { Show-Call $args[0] $args[1];
Show-Call -Tag $args[0] };
Relay -Flag red
""", ["tag=<-Flag>|flag=False|extra=<red>|bound=1", "tag=<-Flag>|flag=False|extra=<>|bound=1"]),
            ("native visible type and string members", """
function Relay { $v=$args[0];
$v.GetType().Name;
$v -is [string];
$v.Length;
$v[0];
$v.Substring(1);
$v.ToUpperInvariant();
[string]$v;
$v -eq '-Flag';
"$v" };
Relay -Flag
""", ["String", "True", "5", "-", "Flag", "-FLAG", "-Flag", "True", "-Flag"]),
            ("switch colon token displays spelling to the wrapper", """
function Relay { $args.Count;
foreach($v in $args){ if($null -eq $v) { '<null>' } else { "$($v.GetType().Name)|<$v>" } } };
Relay -Flag:$false -Tag:red -Other:$null
""", ["6", "String|<-Flag:>", "Boolean|<False>", "String|<-Tag:>", "String|<red>", "String|<-Other:>", "<null>"]),
            ("integer and boolean scalars each supply one argument", ValueTypes + """
$p=42;
Show-Values @p;
$p=$false;
Show-Values @p
""", ["1", "Int32:42", "1", "Boolean:False"]),
            ("strings splat their characters and an empty string supplies none", ValueTypes + """
$p='a b';
Show-Values @p;
$p='-Flag';
Show-Values @p;
$p='';
Show-Values @p
""", ["3", "Char:a", "Char: ", "Char:b", "5", "Char:-", "Char:F", "Char:l", "Char:a", "Char:g", "0"]),
            ("characters remain scalar", ValueTypes + """
$p=[char]'Z';
Show-Values @p
""", ["1", "Char:Z"]),
            ("null undefined and empty-array operands differ", Shape + """
$p=$null;
Show-Shape @p;
Show-Shape @undefined;
$p=@();
Show-Shape @p;
$p=,$null;
Show-Shape @p
""", ["bound=True|null=True|count=0", "bound=True|null=True|count=0", "bound=False|null=False|count=0", "bound=True|null=True|count=0"]),
            ("simple and ordered dictionaries bind named values", Target + """
$p=@{Tag='Ada';Flag=$false};
Show-Call @p;
$p=[ordered]@{Tag='Ben';Flag=$true};
Show-Call @p
""", ["tag=<Ada>|flag=False|extra=<>|bound=2", "tag=<Ben>|flag=True|extra=<>|bound=2"]),
            ("custom object is a single positional operand", """
function Capture { param($v);
$PSBoundParameters.Count;
$v.Name;
$args.Count };
$p=[pscustomobject]@{Name='Ada'};
Capture @p
""", ["1", "Ada", "0"]),
            ("ordinary arrays enumerate one level", """
function Capture { $args.Count;
$args[0] -is [array];
$args[0] -join ',';
$args[1] };
$p=@(@(1,2),3);
Capture @p
""", ["2", "True", "1,2", "3"]),
            ("direct invocation and scriptblock splatting", Target + """
function Relay { $f='Show-Call';
& $f @args;
& { param([switch]$Flag,$Tag) "$Flag|$Tag" } @args };
Relay -Flag -Tag red
""", ["tag=<red>|flag=True|extra=<>|bound=2", "True|red"]),
            ("forwarded trailing name consumes next ordinary argument", Target + """
function Relay { Show-Call @args red };
Relay -Tag
""", ["tag=<red>|flag=False|extra=<>|bound=1"]),
            ("two splats containing the same marker reject duplicates", Target + """
function Relay { $p=$args;
try { Show-Call @args @p } catch { 'duplicate' } };
Relay -Tag red
""", ["duplicate"]),
            ("scalar splats containing directly extracted marker", Target + """
function Relay { $p=$args[0];
Show-Call @p red };
Relay -Tag
""", ["tag=<->|flag=False|extra=<T,a,g,red>|bound=1"]),
            ("dictionary-splatted unmatched key through two functions", Target + Relay + """
$p=[ordered]@{Tag='teal';
Flag=$false};
Relay @p
""", ["tag=<teal>|flag=True|extra=<False>|bound=2"]),
            ("enumerator remains intact when splatted", """
function Capture { param($value);
$args.Count;
$value.MoveNext();
$value.Current };
$p=@(1,2).GetEnumerator();
Capture @p;
$p.MoveNext();
$p.Current
""", ["0", "True", "1", "True", "2"]),
            ("custom object identity survives a scalar splat", """
function Assign { param($entry);
$entry.Name='changed' };
$p=[pscustomobject]@{Name='before'};
Assign @p;
$p.Name
""", ["changed"]),
            ("typed dictionary keys with identical spelling retain separate entries", """
function Capture { $args.Count;
$args -join ',' };
$n=1;
$p=[ordered]@{$n='a';
'1'='b'};
Capture @p
""", ["4", "-1:,a,-1:,b"]),
            ("case-sensitive dictionary preserves unknown key spelling", """
function Capture { $args.Count;
$args -join ',' };
$p=[ordered]::new();
$p.Add('Key','a');
$p.Add('key','b');
Capture @p
""", ["4", "-Key:,a,-key:,b"]),
            ("explicit parameter overrides repeated dictionary keys", Target + """
$a=@{Tag='first'};
$b=@{Tag='second'};
try { Show-Call @a @b } catch { 'duplicate' };
Show-Call @a @b -Tag explicit;
Show-Call -Tag explicit @a @b
""", ["duplicate", "tag=<explicit>|flag=False|extra=<>|bound=1", "tag=<explicit>|flag=False|extra=<>|bound=1"]),
            ("forwarding to a registered command", """
function Relay { Write-Output @args };
$v=@(Relay -NoEnumerate @(1,2));
$v.Count;
$v[0].Count;
$v[0] -join ','
""", ["1", "2", "1,2"]),
            ("forwarded tokens after property or array access", Target + """
function Relay { $h=@{token=$args[0]};
$p=@($h.token,$args[1]);
Show-Call @p;
$p=@((($args[0]).ToUpperInvariant()),$args[1]);
Show-Call @p };
Relay -Tag red
""", ["tag=<red>|flag=False|extra=<>|bound=1", "tag=<-TAG>|flag=False|extra=<red>|bound=1"]),
            ("dictionary key spelling and trailing spaces", """
function Capture { $args -join '|' };
$p=[ordered]@{'name:'=1;'-dash'=2;'two  '=3;'three:  '=4;'  '=5};
Capture @p
""", ["-name:|1|--dash:|2|-two:  |3|-three:  |4|-  |5"]),
            ("colon and dash dictionary keys bind by their logical name", """
function Capture($Name){ "name=<$Name>|extra=<$($args -join '|')>" };
$p=@{'-Name'=7};
Capture @p;
$p=@{'Name:'=7};
Capture @p
""", ["name=<7>|extra=<>", "name=<>|extra=<-Name:|7>"]),
            ("empty dictionary key fails before function runs", """
function Capture { 'unexpected' };
$p=@{''=1};
try { Capture @p } catch { 'empty-key' }
""", ["empty-key"]),
            ("nested wrapper for ConvertTo-Json", """
function Send-Json { ConvertTo-Json @args }
function Relay { Send-Json @args }
Relay -Compress -Depth 2 -InputObject ([ordered]@{name='Ada';tags=@('a','b')})
""", ["{\"name\":\"Ada\",\"tags\":[\"a\",\"b\"]}"]),
            ("registered command name and invocation operators", """
function Send-Result { $cmd='Write-Output'; & $cmd @args }
$r=@(Send-Result -InputObject @(3,5) -NoEnumerate)
$r.Count; $r[0].Count; $r[0] -join ','
""", ["1", "2", "3,5"]),
            ("typed local declaration strips forwarding metadata", Target + """
function Relay { [string]$token=$args[0]; $p=@($token,$args[1]); Show-Call @p }
Relay -Tag red
""", ["tag=<-Tag>|flag=False|extra=<red>|bound=1"]),
            ("typed local reassignment strips forwarding metadata", Target + """
function Relay { [string]$token=''; $token=$args[0]; $p=@($token,$args[1]); Show-Call @p }
Relay -Tag red
""", ["tag=<-Tag>|flag=False|extra=<red>|bound=1"]),
            ("unary join creates plain text and untyped assignment retains the name", Target + """
function Relay { $token=$args[0]; $p=@($token,$args[1]); Show-Call @p; $p=@((-join $token),$args[1]); Show-Call @p }
Relay -Tag red
""", ["tag=<red>|flag=False|extra=<>|bound=1", "tag=<-Tag>|flag=False|extra=<red>|bound=1"])
        };

        var failures = new List<string>();
        foreach (var (name, script, expected) in cases)
        {
            try
            {
                var result = await new PowerShellWasmRuntime().ExecuteAsync(script);
                if (!result.Records.SequenceEqual(expected.Select(text => new PowerShellWasmOutputRecord("Output", text))))
                {
                    var actual = result.Records.Select(record => $"{record.Stream}: {record.Text}");
                    failures.Add($"{name}: expected [{string.Join(" | ", expected)}], received [{string.Join(" | ", actual)}]");
                }
            }
            catch (Exception error) { failures.Add($"{name}: {error.Message}"); }
        }

        Console.WriteLine($"Splat forwarding scenarios: {cases.Length - failures.Count}/{cases.Length} passed.");
        if (failures.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
        await VerifyHostMapAsync();
        await VerifyMarkerParseErrorsAsync();
    }

    private static async ValueTask VerifyMarkerParseErrorsAsync()
    {
        string[] invalidCalls = ["Write-Output -InputObject: -- -Flag", "Write-Output --,42", "Write-Output -- -Flag,42",
            "Write-Output a,--", "Write-Output -- a,--"];
        foreach (var call in invalidCalls)
        {
            var runtime = new PowerShellWasmRuntime();
            await runtime.ExecuteAsync("$Guard = 'unchanged'");
            try { await runtime.ExecuteAsync("$Guard = 'changed'\n" + call); }
            catch (InvalidOperationException)
            {
                if ((await runtime.ExecuteAsync("$Guard")).Text == "unchanged") continue;
                throw new InvalidOperationException($"Executed statements before rejecting '{call}'.");
            }
            throw new InvalidOperationException($"Accepted invalid argument syntax in '{call}'.");
        }
    }

    private static async ValueTask VerifyHostMapAsync()
    {
        var map = new ReadOnlyHostMap(new Dictionary<string, object?> { ["Tag"] = "host", ["Flag"] = true });
        var runtime = new PowerShellWasmRuntime();
        runtime.RegisterCommand("Get-HostParameters", new DelegatePowerShellWasmCommand(
            (command, token) => command.ExecutionContext.WriteOutputAsync(map, token)));
        var result = await runtime.ExecuteAsync(Target + """
$parameters=Get-HostParameters
Show-Call @parameters
Show-Call @parameters -Tag explicit
""");
        string[] expected = ["tag=<host>|flag=True|extra=<>|bound=2", "tag=<explicit>|flag=True|extra=<>|bound=2"];
        if (!result.Output.SequenceEqual(expected))
            throw new InvalidOperationException($"Read-only host dictionary splat produced [{string.Join(" | ", result.Output)}].");
    }

    // Exercise a registered command that returns only the read-only interface, without implementing IDictionary.
    private sealed class ReadOnlyHostMap(IReadOnlyDictionary<string, object?> entries) : IReadOnlyDictionary<string, object?>
    {
        public int Count => entries.Count;
        public IEnumerable<string> Keys => entries.Keys;
        public IEnumerable<object?> Values => entries.Values;
        public object? this[string key] => entries[key];
        public bool ContainsKey(string key) => entries.ContainsKey(key);
        public bool TryGetValue(string key, out object? value) => entries.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => entries.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
