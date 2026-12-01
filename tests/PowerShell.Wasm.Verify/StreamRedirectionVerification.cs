using PSWasm;

internal static class StreamRedirectionVerification
{
    public static async ValueTask VerifyAsync()
    {
        const string sendChannels = """
function Send-Channels {
    'out'; Write-Error 'err'; Write-Warning 'warn'; Write-Verbose 'verbose' -Verbose
    Write-Debug 'debug' -Debug; Write-Information 'info' -InformationAction Continue
}
""" + "\n";
        PowerShellWasmOutputRecord output = new("Output", "out"), errorRecord = new("Error", "err"), warning = new("Warning", "warn");
        PowerShellWasmOutputRecord verbose = new("Verbose", "verbose"), debug = new("Debug", "debug"), information = new("Information", "info");

        // Each expected stream and text field was observed in native PowerShell 7.6.10, in emission order.
        var cases = new (string Name, string Script, PowerShellWasmOutputRecord[] Expected)[]
        {
            ("host separators preserve nested boundaries, null slots and individual pipeline records", """
Write-Host -Separator '|' 3,4
Write-Host (@(1,2),@(),@(3,$null,4)) -Separator ':'
Write-Host -Object (1,2) -Separator $null
1,2 | Write-Host -Separator ','
""", [new("Information", "3|4"), new("Information", "1:2::3::4"), new("Information", "12"),
                new("Information", "1"), new("Information", "2")]),
            ("host arguments, empty strings and redirected messages", """
Write-Host -NoNewline (1,2) (3,4)
Write-Host -Separator '/' ([ordered]@{Key=1}) ([pscustomobject][ordered]@{Name='red';Count=2})
Write-Host -Separator ',' '' 4 ''
$r=Write-Host -Separator '|' (1,2) 6>&1; "$($r.MessageData.Message)/$r"
""", [new("Information", "1 2 3 4"), new("Information", "[Key, 1]/@{Name=red; Count=2}"),
                new("Information", ",4,"), new("Output", "1|2/1|2")]),
            ("visible and redirected null information retain null message data", """
Write-Information $null -InformationAction Continue -InformationVariable iv
$r=Write-Information $null 6>&1
"$($null -eq $iv[0].MessageData)/$($null -eq $r.MessageData)/$([string]$r)"
Write-Information '' -InformationAction Continue
Write-Information -MessageData $null -InformationAction SilentlyContinue
Write-Host $null
""", [new("Information", "System.Management.Automation.InformationRecord"),
                new("Output", "True/True/System.Management.Automation.InformationRecord"), new("Information", ""), new("Information", "")]),
            ("diagnostic record filters and informational base type", """
function Send-Diagnostics {
    Write-Error 'err'; Write-Warning 'warn'; Write-Verbose 'verbose' -Verbose
    Write-Debug 'debug' -Debug; Write-Information 'info'
}
$records=@(Send-Diagnostics *>&1)
foreach($r in $records){
    "$($r.GetType().Name):$($r -is [System.Management.Automation.ErrorRecord]),$($r -is [System.Management.Automation.WarningRecord]),$($r -is [System.Management.Automation.VerboseRecord]),$($r -is [System.Management.Automation.DebugRecord]),$($r -is [System.Management.Automation.InformationRecord]),$($r -is [System.Management.Automation.InformationalRecord])"
}
""", Output("ErrorRecord:True,False,False,False,False,False", "WarningRecord:False,True,False,False,False,True",
                "VerboseRecord:False,False,True,False,False,True", "DebugRecord:False,False,False,True,False,True",
                "InformationRecord:False,False,False,False,True,False")),
            ("targeted warning merges inside expression and array subexpressions", """
$items=@('a'; $(Write-Warning 'w'; 'b') 3>&1; 'c')
foreach($r in $items){ "$($r.GetType().Name)|$r" }
$terms=@($(Write-Output 'x'; Write-Warning 'y' 3>&1; Write-Warning 'outside'; Write-Output 'z'))
$terms | ForEach-Object { "$($_.GetType().Name)|$_" }
""", [new("Output", "String|a"), new("Output", "WarningRecord|w"), new("Output", "String|b"),
                new("Output", "String|c"), new("Warning", "outside"), new("Output", "String|x"),
                new("Output", "WarningRecord|y"), new("Output", "String|z")]),
            ("literal colon parameter and stream merge in the same command", """
Write-Output -- -Param: 2>&1 x
Write-Output -- -Flag: 3>&1 (2+2)
""", Output("-Param:", "x", "-Flag:", "4")),
            ("string conversion of merged information retains its property bag", """
$payload=[pscustomobject][ordered]@{Name='red';Count=2}
$r=Write-Information $payload 6>&1
$r.MessageData -eq $payload
$r.MessageData.Count
[string]$r
"$($r.GetType().Name)|$($r.MessageData.Name)"
""", Output("True", "2", "@{Name=red; Count=2}", "InformationRecord|red")),
            ("success and append sinks preserve side effects", """
$state=@{n=0}
function Next-Value { $state.n++; $state.n }
Next-Value > $null
Next-Value >> $null
Next-Value 1>$null
Next-Value 1>>$null
"executed=$($state.n)"
""", Output("executed=4")),
            ("all six streams can be discarded independently", sendChannels + """
Send-Channels 1>$null
Send-Channels 2>$null
Send-Channels 3>$null
Send-Channels 4>$null
Send-Channels 5>$null
Send-Channels 6>$null
""", [errorRecord, warning, verbose, debug, information, output, warning, verbose, debug, information,
                output, errorRecord, verbose, debug, information, output, errorRecord, warning, debug, information,
                output, errorRecord, warning, verbose, information, output, errorRecord, warning, verbose, debug]),
            ("numbered append destinations use the same sink", sendChannels + """
Send-Channels 2>>$null 4>>$null 6>>$null
Send-Channels 1>>$null 3>>$null 5>>$null
""", [output, warning, debug, errorRecord, verbose, information]),
            ("wildcard sinks suppress all nonterminating records", sendChannels + """
'before'; Send-Channels *> $null
Send-Channels *>> $null; 'after'
""", Output("before", "after")),
            ("null variable spelling and automatic variable braces", """
Write-Output discarded >$NuLl
Write-Warning hidden 3>>${NULL}
Write-Output 'kept'
""", Output("kept")),
            ("captures see zero discarded output and preserve other streams", sendChannels + """
$a=@(Send-Channels >$null 2>$null 3>$null 4>$null 5>$null 6>$null)
$b=(Write-Output 'discarded' >$null)
"count=$($a.Count)|scalar=$($null -eq $b)"
""", Output("count=0|scalar=True")),
            ("sink on upstream success preserves lifecycle on empty input", """
function Receive-Row { begin { 'begin' } process { "row=$_" } end { 'end' } }
Write-Output 1,2,3 >$null | Receive-Row
""", Output("begin", "end")),
            ("sink on downstream preserves process side effects", """
$state=@{n=0}
1,2 | ForEach-Object { $state.n += $_; $_ } >$null
"sum=$($state.n)"
""", Output("sum=3")),
            ("merging error and discarding success in either spelling order", sendChannels + """
Send-Channels 2>&1 >$null
Send-Channels >$null 2>&1
""", [warning, verbose, debug, information, warning, verbose, debug, information]),
            ("merge all then discard a single stream in either spelling order", sendChannels + """
Send-Channels *>&1 3>$null
Send-Channels 3>$null *>&1
""", Output("out", "err", "warn", "verbose", "debug", "info", "out", "err", "warn", "verbose", "debug", "info")),
            ("discard all and merge one stream in either spelling order", sendChannels + """
Send-Channels *> $null 3>&1
Send-Channels 3>&1 *> $null
'after'
""", Output("after")),
            ("sink error keeps failed status and error history", """
$before=$Error.Count
Write-Error boom 2>$null
$?
"$($Error.Count-$before):$($Error[0].Exception.Message)"
""", Output("False", "1:boom")),
            ("stop still enters catch across the sink", """
try { Write-Error stop -ErrorAction Stop 2>$null } catch { "caught:$($_.Exception.Message)" }
Write-Warning 'visible'
""", [new("Output", "caught:stop"), new("Warning", "visible")]),
            ("stream variables observe suppressed output independently", """
Write-Output one,two -OutVariable outs >$null
Write-Error e -ErrorVariable errs 2>$null
Write-Warning w -WarningVariable warns 3>$null
Write-Information i -InformationVariable infos 6>$null
"out=$($outs -join ',')|err=$($errs.Count)|warn=$($warns.Count)|info=$($infos.Count)"
""", Output("out=one,two|err=1|warn=1|info=1")),
            ("default and ignored information plus host", """
$InformationPreference='Continue'
Write-Information gone 6>$null
Write-Host host 6>>$null
Write-Information hidden -InformationAction Ignore 6>$null
Write-Information visible
""", [new("Information", "visible")]),
            ("nested merge scope keeps the specific sink local", """
function Inner { Write-Warning first 3>$null; Write-Error err; Write-Warning second }
function Outer { Inner 2>$null; Write-Warning third }
Outer 3>&1 | ForEach-Object {"$($_.GetType().Name)|$_"}
Write-Warning after
""", [new("Output", "WarningRecord|second"), new("Output", "WarningRecord|third"), new("Warning", "after")]),
            ("subexpression and array expression discard and ordering", """
$items=@('a'; $(Write-Warning muted; 'b') 3>$null; $(Write-Warning visible; 'c') >$null; 'd')
"items=$($items -join ',')"
(2+3) >$null
'end'
""", [new("Warning", "visible"), new("Output", "items=a,b,d"), new("Output", "end")]),
            ("command text with marker and quoted redirection", """
Write-Output '2>$null' '*>$null'
Write-Output -- -Flag: >$null thing
Write-Output -- -Flag: 3>$null next
""", Output("2>$null", "*>$null", "-Flag:", "next")),
            ("no intervening space before redirection target at end of a command", """
Write-Output 'before'
Write-Warning 'drop' 3>$null; Write-Warning 'keep'
Write-Output 'after'
""", [new("Output", "before"), new("Warning", "keep"), new("Output", "after")]),
            ("directing output in a scriptblock leaves its caller unaffected", """
$x=& { Write-Output drop >$null; Write-Output keep }
"result=$x"
Write-Output final
""", Output("result=keep", "final")),
            ("adjacent expression forms discard only their emitted values", """
$v=7
1>$null
1+2>$null
$v>$null
42>>$null
(1)>$null
"kept=$v"
""", Output("kept=7")),
            ("generic command argument greater-than remains literal", """
$v='X'; function Show-Value { $args.Count; foreach($s in $args){ "<$s>" } }
Show-Value a>$null
Show-Value $v>$null
Write-Output a>$null
Write-Output $v>$null
""", Output("1", "<a>>", "1", "<X>>", "a>", "X>")),
            ("outer stream variables observe diagnostics hidden by nested sinks", """
function Send-Hidden {
    [CmdletBinding()] param()
    'start'; Write-Warning 'w' 3>$null; Write-Information 'i' -InformationAction Continue 6>$null
    Write-Error 'e' 2>$null; 'end'
}
$o=@(Send-Hidden -WarningVariable wv -InformationVariable iv -ErrorVariable ev -OutVariable ov *>&1)
"out=$($o -join ',')|ov=$($ov -join ',')|ev=$($ev.Count)|wv=$($wv.Count)|iv=$($iv.Count)"
""", Output("out=start,end|ov=start,end|ev=1|wv=1|iv=1")),
            ("producer output variables distinguish merge-to-success and discard", """
Write-Output 'o' -OutVariable success >$null
Write-Information 'i' -OutVariable merged 6>&1 >$null
Write-Information 'j' -OutVariable discard 6>$null
Write-Warning 'w' -OutVariable warning 3>$null
Write-Error 'e' -OutVariable errorOut 2>$null
"ov=$success|merged=$($merged.Count):$($merged[0].MessageData)|discard=$($discard.Count)|warning=$($warning.Count)|error=$($errorOut.Count)"
""", Output("ov=o|merged=1:i|discard=0|warning=0|error=0")),
            ("indexed values keep numbered stream redirection while casts consume a literal operand", """
$a=@(11,22)
$a[0]2>$null
$a[1] 3>>$null
'AB'[0] 2>$null
[int]2>$null
[int[]] 2>>$null
'end'
""", Output("11", "22", "A", "end")),
            ("contiguous member or index expressions delimit command redirection", """
$s='red'
Write-Output $s>$null
Write-Output $s.Length>$null
Write-Output $s[0]>$null
Write-Output $s.ToString()>>$null
Write-Output $s.Length 2>$null
'after'
""", Output("red>", "3", "after")),
            ("standalone null destination separated from a comment", """
Write-Output drop >$null <# comment between arguments #> tail
Write-Warning visible
'end'
""", [new("Warning", "visible"), new("Output", "end")]),
            ("captured and merged diagnostic records retain their identity", """
$e=Write-Error 'e' -ErrorVariable ev 2>&1
$w=Write-Warning 'w' -WarningVariable wv 3>&1
$i=Write-Information 'i' -InformationVariable iv 6>&1
$h=Write-Host 'h' -InformationVariable hv 6>&1
$second=Write-Warning 'w' 3>&1
"$($e -eq $ev[0])|$($w -eq $wv[0])|$($i -eq $iv[0])|$($h -eq $hv[0])|$($w -eq $second)"
"$($hv[0].Tags -join ',')|$($hv[0].MessageData.Message)"
""", Output("True|True|True|True|False", "PSHOST|h")),
            ("stream variables keep native diagnostic types when the emissions are discarded", """
Write-Error e -ErrorVariable ev 2>$null
Write-Warning w -WarningVariable wv 3>$null
Write-Information i -InformationVariable iv 6>$null
Write-Host h -InformationVariable hv 6>$null
"$($ev[0].GetType().Name):$($ev[0].Exception.Message)"
"$($wv[0].GetType().Name):$($wv[0].Message)"
"$($iv[0].GetType().Name):$($iv[0].MessageData)"
"$($hv[0].GetType().Name):$($hv[0].MessageData.Message)"
""", Output("ErrorRecord:e", "WarningRecord:w", "InformationRecord:i", "InformationRecord:h")),
            ("capture honors silently continue and ignore with null diagnostics", """
Write-Error quiet -ErrorAction SilentlyContinue -ErrorVariable ev 2>$null
Write-Error skip -ErrorAction Ignore -ErrorVariable ei 2>$null
Write-Warning soft -WarningAction SilentlyContinue -WarningVariable wv 3>$null
Write-Warning gone -WarningAction Ignore -WarningVariable wi 3>$null
Write-Information hidden -InformationAction SilentlyContinue -InformationVariable iv 6>$null
Write-Information none -InformationAction Ignore -InformationVariable ii 6>$null
"error=$($ev.Count):$($ev[0].Exception.Message)/$($ei.Count)"
"warning=$($wv.Count):$($wv[0].Message)/$($wi.Count)"
"info=$($iv.Count):$($iv[0].MessageData)/$($ii.Count)"
""", Output("error=1:quiet/0", "warning=1:soft/1", "info=1:hidden/1")),
            ("individual streams merge in lexical order", """
'begin'
Write-Error 'e' 2>&1
Write-Warning 'w' 3>&1
Write-Verbose 'v' -Verbose 4>&1
Write-Debug 'd' -Debug 5>&1
Write-Information 'i' 6>&1
'end'
""", Output("begin", "e", "w", "v", "d", "i", "end")),
            ("unselected streams keep identity and order", """
function Send-Mixed {
    'a'; Write-Warning 'w'; Write-Error 'e'; Write-Information 'i' -InformationAction Continue; 'b'
}
Send-Mixed 3>&1
Write-Warning 'outside'
""", [new("Output", "a"), new("Output", "w"), new("Error", "e"), new("Information", "i"),
                new("Output", "b"), new("Warning", "outside")]),
            ("all-stream merge and pipeline delivery", """
function Send-All {
    'a'; Write-Error 'e'; Write-Warning 'w'; Write-Verbose 'v' -Verbose
    Write-Debug 'd' -Debug; Write-Information 'i'; 'b'
}
Send-All *>&1 | ForEach-Object { "$($_.GetType().Name):$_" }
""", Output("String:a", "ErrorRecord:e", "WarningRecord:w", "VerboseRecord:v", "DebugRecord:d",
                "InformationRecord:i", "String:b")),
            ("error record and history are the same object", """
$before=$Error.Count
$r = Write-Error 'boom' 2>&1
$r.GetType().Name; $r.Exception.Message; $r -eq $Error[0]; $Error.Count-$before; [string]$r
""", Output("ErrorRecord", "boom", "True", "1", "boom")),
            ("non-error diagnostic records retain types and messages", """
$w=Write-Warning 'yellow' 3>&1
$v=Write-Verbose 'trace' -Verbose 4>&1
$d=Write-Debug 'check' -Debug 5>&1
foreach($r in @($w,$v,$d)){"$($r.GetType().Name)|$($r.Message)|$r"}
""", Output("WarningRecord|yellow|yellow", "VerboseRecord|trace|trace", "DebugRecord|check|check")),
            ("information payload and tags survive", """
$payload=[pscustomobject]@{Name='read';Count=3}
$r=Write-Information $payload -Tags 'one','two' 6>&1
$r.GetType().Name; $r.MessageData.Name; $r.MessageData.Count; $r.Tags -join ','
""", Output("InformationRecord", "read", "3", "one,two")),
            ("default and ignored information and host", """
$silent=@(Write-Information 'silent' 6>&1)
$ignored=@(Write-Information 'ignore' -InformationAction Ignore 6>&1)
$hostRecord=Write-Host 'hi' 6>&1
"info=$($silent.Count):$($silent[0].MessageData) ignored=$($ignored.Count)"
"$($hostRecord.GetType().Name)|$hostRecord|$($hostRecord.Tags -contains 'PSHOST')"
""", Output("info=1:silent ignored=0", "InformationRecord|hi|True")),
            ("silent diagnostics suppress records and error history matches native", """
$before=$Error.Count
$rows=@(Write-Verbose 'v' 4>&1; Write-Debug 'd' 5>&1; Write-Warning 'w' -WarningAction SilentlyContinue 3>&1
    Write-Error 'hidden' -ErrorAction SilentlyContinue 2>&1; Write-Error 'gone' -ErrorAction Ignore 2>&1)
"rows=$($rows.Count)|history=$($Error.Count-$before)|last=$($Error[0].Exception.Message)"
""", Output("rows=0|history=1|last=hidden")),
            ("captures isolate merged records and preserve the other streams", """
function Send-Both { 'a'; Write-Warning 'not captured'; Write-Error 'captured'; 'b' }
$items=@(Send-Both 2>&1)
"count=$($items.Count)"
$items | ForEach-Object {"$($_.GetType().Name)|$_"}
""", [new("Warning", "not captured"), new("Output", "count=3"), new("Output", "String|a"),
                new("Output", "ErrorRecord|captured"), new("Output", "String|b")]),
            ("redirection belongs to its pipeline stage", """
Write-Warning 'up' 3>&1 | ForEach-Object { "got:$($_.Message)"; Write-Warning 'down' }
Write-Warning 'left' | ForEach-Object { 'unexpected' } 3>&1
""", [new("Output", "got:up"), new("Warning", "down"), new("Warning", "left")]),
            ("nested command and function scopes restore the caller", """
function Inner { Write-Warning 'inner'; Write-Error 'error' }
function Outer { Inner 2>&1; Write-Warning 'outer' }
Outer 3>&1
Write-Warning 'after'
""", [new("Output", "inner"), new("Output", "error"), new("Output", "outer"), new("Warning", "after")]),
            ("two stream redirects in either order", """
function Send-Two { Write-Error 'e'; Write-Warning 'w'; Write-Information 'i' -InformationAction Continue }
Send-Two 2>&1 3>&1
Send-Two 3>&1 2>&1
""", [new("Output", "e"), new("Output", "w"), new("Information", "i"), new("Output", "e"),
                new("Output", "w"), new("Information", "i")]),
            ("wildcard and explicit streams may overlap", """
function Send-Two { Write-Warning 'w'; Write-Error 'e' }
Send-Two *>&1 3>&1
Send-Two 3>&1 *>&1
""", Output("w", "e", "w", "e")),
            ("merge before and between command arguments", """
Write-Warning 3>&1 -Message 'a'
Write-Warning -Message 'b' 3>&1
& {param($x) Write-Warning $x} 3>&1 'c'
""", Output("a", "b", "c")),
            ("quoted, escaped and variable spelling stays ordinary data", """
$r='3>&1'
Write-Output '3>&1' "2>&1" $r 'literal*>&1'
Write-Output -- -Flag '6>&1' 2>&1
""", Output("3>&1", "2>&1", "3>&1", "literal*>&1", "-Flag", "6>&1")),
            ("merged records can be filtered and selected by property", """
function Read-Notes { Write-Warning 'keep'; Write-Warning 'skip'; Write-Warning 'keep' }
Read-Notes 3>&1 | Where-Object { $_.Message -eq 'keep' } | Select-Object -First 1 | ForEach-Object { $_.Message }
""", Output("keep")),
            ("merged error pipeline status and recent errors", """
$before=$Error.Count
Write-Error 'bad' 2>&1
$?
"$($Error.Count-$before)|$($Error[0].Exception.Message)"
""", Output("bad", "False", "1|bad")),
            ("stopping error restores enclosing merge scope", """
try { Write-Error 'stop' -ErrorAction Stop 2>&1 } catch { "caught:$($_.Exception.Message)" }
Write-Warning 'live'
""", [new("Output", "caught:stop"), new("Warning", "live")]),
            ("switch predicate receives a real warning object", """
$w=Write-Warning 'pick' 3>&1
switch ($w) { { $_.Message -eq 'pick' } { 'chosen' } default { 'default' } }
""", Output("chosen")),
            ("typed error observers and output variables", """
Write-Error 'e' -ErrorVariable ev -OutVariable eo 2>&1
Write-Warning 'w' -WarningVariable wv -OutVariable wo 3>&1
Write-Information 'i' -InformationVariable iv -OutVariable io 6>&1
"err=$($ev.Count)/$($eo.Count)|warn=$($wv.Count)/$($wo.Count)|info=$($iv.Count)/$($io.Count)"
""", Output("e", "w", "i", "err=1/0|warn=1/0|info=1/1")),
            ("command expression redirection shares the subexpression stream", """
$items=@($(Write-Warning 'w'; 'p') 3>&1)
"count=$($items.Count)"
$items | ForEach-Object {"$($_.GetType().Name)|$_"}
""", Output("count=2", "WarningRecord|w", "String|p")),
            ("expression merge inside a parenthesized pipeline", """
$v=(Write-Warning 'record' 3>&1)
$v.Message
"inside=$(Write-Information 'information' 6>&1)"
""", Output("record", "inside=information")),
            ("redirected information follows host and information emission order", """
function Send-Notes { Write-Host 'a'; Write-Information 'b'; Write-Host 'c' }
Send-Notes 6>&1 | ForEach-Object { [string]$_ }
""", Output("a", "b", "c"))
        };

        var failures = new List<string>();
        foreach (var (name, script, expected) in cases)
        {
            try
            {
                var result = await new PowerShellWasmRuntime().ExecuteAsync(script);
                if (!result.Records.SequenceEqual(expected))
                    failures.Add($"{name}: expected [{Format(expected)}], received [{Format(result.Records)}]");
            }
            catch (Exception error) { failures.Add($"{name}: {error.Message}"); }
        }

        string[] invalidRedirects = [
            "Write-Output a >$null 1>>$null",
            "Write-Warning w 3>$null 3>&1",
            "Write-Warning w *>&1 *>$null",
            "Write-Output a 2>",
            "Write-Output ok 3>&1 3>&1",
            "Write-Output ok *>&1 *>&1",
            "Write-Output ok 1>&1",
            "Write-Output ok 3>&2",
            "1 3>&1 + 2"
        ];
        foreach (var call in invalidRedirects) await CheckParseRejectionAsync(call, failures);

        // File and computed destinations stay outside the browser runtime, even in an untaken branch.
        string[] fileRedirects = [
            "if ($false) { Write-Output dropped >$null<#x#>\n}",
            "if ($false) { Write-Output dropped >$null#x\n}",
            "if ($false) { Write-Output $s.Length>$null.Name\n}",
            "if ($false) { Write-Output a > '$null' }",
            "if ($false) { Write-Output a > \"$null\" }",
            "if ($false) { Write-Output a > $destination }",
            "if ($false) { Write-Output a > ($null) }",
            "if ($false) { Write-Error e 2>> $null-file }",
            "if ($false) { Write-Output a > $null.Name }",
            "if ($false) { Write-Output a > $local:null }",
            "if ($false) { Write-Output a > $null/path }",
            "if ($false) { Write-Output ok > 'unreachable-file' }",
            "if ($false) { Write-Output ok >> 'unreachable-file' }",
            "if ($false) { Write-Warning w 3> 'unreachable-file' }"
        ];
        foreach (var call in fileRedirects) await CheckParseRejectionAsync(call, failures);

        int count = cases.Length + invalidRedirects.Length + fileRedirects.Length;
        Console.WriteLine($"Stream redirection scenarios: {count - failures.Count}/{count} passed.");
        if (failures.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
    }

    private static async ValueTask CheckParseRejectionAsync(string call, List<string> failures)
    {
        var runtime = new PowerShellWasmRuntime();
        await runtime.ExecuteAsync("$Guard = 'unchanged'");
        try { await runtime.ExecuteAsync("$Guard = 'changed'\n" + call); }
        catch (InvalidOperationException)
        {
            if ((await runtime.ExecuteAsync("$Guard")).Text != "unchanged")
                failures.Add($"Executed statements before rejecting '{call}'.");
            return;
        }
        failures.Add($"Accepted redirection that should fail during parsing: '{call}'.");
    }

    private static PowerShellWasmOutputRecord[] Output(params string[] lines) =>
        lines.Select(text => new PowerShellWasmOutputRecord("Output", text)).ToArray();

    private static string Format(IEnumerable<PowerShellWasmOutputRecord> records) =>
        string.Join(" | ", records.Select(record => $"{record.Stream}: {record.Text}"));
}
