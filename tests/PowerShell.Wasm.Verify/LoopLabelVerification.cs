using PSWasm;

internal static class LoopLabelVerification
{
    public static async ValueTask VerifyAsync()
    {
        // Observed by invoking each complete script in its own native PowerShell 7.6.10 runspace.
        var cases = new (string Name, string Script, string[] Expected)[]
        {
            ("nested foreach break on inner label", """
$out=foreach($i in 1,2){ :inside foreach($j in 1,2){ if($j -eq 1){ break inside }; 42 }; $i }; $out -join ','
""", ["1,2"]),
            ("following same-line command is a separate statement", """
:outer foreach($i in 1,2) { $i; break outer Write-Output discarded }; 'after'
:row foreach($i in 1,2) { $i; continue ('r'+'ow') Write-Output discarded }; 'done'
""", ["1", "after", "1", "2", "done"]),
            ("interpolated loop control in finally", """
try {} finally { :l while($true){ "$(break l)" }; "after" }
""", ["after"]),
            ("outer continue through switch and finally", """
:rows foreach($n in 1,2,3){ try { switch($n){ 2 {continue ROWS} default {"visit$n"} }; "end$n" } finally {"finally$n"} }
""", ["visit1", "end1", "finally1", "finally2", "visit3", "end3", "finally3"]),
            ("nearest duplicate label", """
:tag foreach($a in 1,2){ :TAG foreach($b in 1,2){ "$a/$b"; break tag }; "after$a" }
""", ["1/1", "after1", "2/1", "after2"]),
            ("for iterator reached after continue", """
$seen=:Items for($i=0;$i -lt 4;$i++){ foreach($x in 0){ if($i -lt 2){ continue 'items' }; $i } }; $seen -join ','
""", ["2,3"]),
            ("while break selects outer loop", """
$seen=@(); $n=0
:outer while($n -lt 4){ $n++; :inner while($true){ $seen += $n; break OUTER }; 'bad' }; $seen -join ','
""", ["1"]),
            ("do while and do until condition after continue", """
$i=0; :d do { $i++; for($j=0;$j -lt 1;$j++){ continue d }; 9 } while($i -lt 2)
$i; :u do { $i++; switch($i){default{continue u}}; 9 } until($i -ge 4); $i
""", ["2", "4"]),
            ("switch-label in a body and its default", """
:s switch(1,2,3,4){ 1 { 'first'; foreach($n in 0){ continue s } }; 3 { 'third'; break S }; default { "d$_"; continue 's' } }
'complete'
""", ["first", "d2", "third", "complete"]),
            ("dynamic variable and parenthesized label", """
:outer foreach($a in 1,2,3){ $name='out'; :inner foreach($b in 1,2){
    if($a -eq 1){ continue ($name+'er') }; $name='oUtEr'; 'exit'; break $name }; 'bad' }; 'done'
""", ["exit", "done"]),
            ("null and empty label select nearest loop", """
$v=$null; :outer foreach($a in 1,2){ foreach($b in 1,2){ $b; break $v }; foreach($b in 1,2){continue ""}; $a }
""", ["1", "1", "1", "2"]),
            ("switch target across function boundary", """
function Stop-Reading { break pick }
:pick switch(1,2) { default { $_; Stop-Reading; 99 } }; 'done'
""", ["1", "done"]),
            ("unmatched label terminates current script", """
'before'; try { foreach($a in 1){ break unknown }; 'bad' } finally { 'cleanup' }; 'also bad'
""", ["before", "cleanup"]),
            ("standalone continue terminates script", """
'before'; continue; 'after'
""", ["before"]),
            ("multiline label and same-line following statement", """
$n=1
:row
foreach($i in 1,2){ $n+=$i; continue row } $n
""", ["4"]),
            ("finally allows flow to locally declared loops", """
try {'try'} finally { :a foreach($x in 1,2){ for($y=0;$y -lt 2;$y++){ if($y -eq 0){ continue a } }; 'bad' }; 'cleanup' }
""", ["try", "cleanup"]),
            ("computed label evaluated once", """
$b=@{n=0}; function Get-Target { $b.n++; 'outer' }
:outer foreach($a in 1,2){ :inner foreach($i in 1,2){ 'hit'; break $(Get-Target) } }; $b.n
""", ["hit", "1"]),
            ("hashtable value captures labeled statement", """
$h=@{ Items=:items foreach($i in 1,2,3){ $i; if($i -eq 2){ break items } } }; $h.Items -join ','
""", ["1,2"]),
            ("nonlocal continue from a pipeline callback", """
:outer foreach($a in 1,2){ 1,2 | ForEach-Object { "$a/$_"; continue outer }; 'unreached' }; 'after'
""", ["1/1", "2/1", "after"]),
            ("labeled break preserves a function's earlier output", """
function Invoke-Stop { 'inside'; break close }
:close foreach($a in 1,2){ 'before'; Invoke-Stop; 'bad' }; 'after'
""", ["before", "inside", "after"]),
            ("partial assignment unwinds without committing its value", """
$v='old'; :stop foreach($a in 1){ $v=foreach($b in 1){ 'unassigned'; break stop } }; $v
""", ["unassigned", "old"])
        };
        var failures = new List<string>();
        foreach (var (name, script, expected) in cases)
        {
            try
            {
                var result = await new PowerShellWasmRuntime().ExecuteAsync(script);
                if (!result.Records.SequenceEqual(expected.Select(text => new PowerShellWasmOutputRecord("Output", text))))
                    failures.Add($"{name}: expected [{string.Join(" | ", expected)}], received [{result.Text}]");
            }
            catch (Exception error) { failures.Add($"{name}: {error.Message}"); }
        }
        var invalid = new[]
        {
            ":outer while($true) { try {} finally { break outer } }",
            "try {} finally { foreach($i in 1) { continue missing } }",
            "try {} finally { :inner foreach($i in 1) { $l='inner'; break $l } }"
        };
        foreach (var script in invalid)
        {
            try { new PowerShellWasmRuntime().Parse(script); failures.Add($"accepted flow out of finally: {script}"); }
            catch (InvalidOperationException error) when (error.Message.Contains("Finally", StringComparison.OrdinalIgnoreCase)) { }
        }
        var total = cases.Length + invalid.Length;
        Console.WriteLine($"Loop label scenarios: {total - failures.Count}/{total} passed.");
        if (failures.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
    }
}
