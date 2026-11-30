using PSWasm;

internal static class ReplaceOperatorVerification
{
    public static async ValueTask VerifyAsync()
    {
        // Expected records, including their stream order, were observed in native PowerShell 7.6.10.
        var cases = new (string Name, string Script, PowerShellWasmOutputRecord[] Expected)[]
        {
            ("regex operands preserve match options and split uses its own flags", """
'A' -match ([regex]'a')
'A' -cmatch ([regex]::new('a','IgnoreCase'))
'a1a2' -match ([regex]::new('a.','RightToLeft'))
$Matches[0]
('A','a','b' -notmatch ([regex]'a')) -join ','
('aAb' -csplit ([regex]::new('a','IgnoreCase'))) -join ','
('aAb' -split ([regex]'a')) -join ','
""", [new("Output", "False"), new("Output", "True"), new("Output", "True"), new("Output", "a2"),
                new("Output", "A,b"), new("Output", ",Ab"), new("Output", ",,b")]),

            ("implicit match and case switches", """
'aAb' -replace 'a',{ $_.Value.ToUpper() }
'aAb' -ireplace 'a',{ $PSItem.Index }
'aAb' -creplace 'a',{ $_.Index }
""", Output("AAb", "01b", "0Ab")),
            ("scalar collection and empty input", """
$single = 'aa' -replace 'a',{ 'x' }
$one = @('aa') -replace 'a',{ 'x' }
$none = @() -replace 'a',{ 'x' }
"$($single -is [string])|$($one -is [array])|$($one.Count)|$($none.Count)"
""", Output("True|True|1|0")),
            ("collection order and unmatched elements", """
$state = @{ Calls = 0 }
$r = 'a7','none','b76' -replace '[0-9]',{ $state.Calls++; $state.Calls }
$r -join '|'
$state.Calls
""", Output("a1|none|b23", "3")),
            ("null and numeric input", """
$r = ($null,12,$false) -replace '^',{ '>' }
$r -join '|'
($null -replace '^',{ 'empty' })
""", Output(">|>12|>False", "empty")),
            ("literal substitution and callback dollars", """
'ab' -replace '(a)(b)','$2$1'
'ab' -replace '(a)(b)',{ '$2$1' }
'ab' -replace 'a',$null
'ab' -replace 'a'
""", Output("ba", "$2$1", "b", "b")),
            ("numeric array and null replacement operands", """
'aa' -replace 'a',42
$OFS = '|'
'aa' -replace 'a',('x','y')
'ab' -replace 'a',@()
""", Output("4242", "x|yx|y", "b")),
            ("missing and multiple callback outputs", """
'a-a' -replace 'a',{ }
'a-a' -replace 'a',{ $null }
'aa' -replace 'a',{ 1; 2 }
$OFS = '|'
'aa' -replace 'a',{ 1; 2 }
'aa' -replace 'a',{ return 'x' }
""", Output("-", "-", "1 21 2", "1|21|2", "xx")),
            ("collection returned as a single object", """
$OFS = ':'
'ab' -replace 'a',{ ,@(1,2) }
'ab' -replace 'a',{ $false }
'ab' -replace 'z',{ throw 'unreached' }
""", Output("1:2b", "Falseb", "ab")),
            ("zero-length matches and position", """
'ab' -replace '(?=.)|$',{ "[$($_.Index)/$($_.Length)]" }
'' -replace '^$',{ "[$($_.Success)]" }
""", Output("[0/0]a[1/0]b[2/0]", "[True]")),
            ("numbered named and missing captures", """
'ab a' -replace '(?<first>a)(b)?',{
    $groups = $_.Groups
    $numbered = $groups[1]
    "$($groups.Count):$($groups[0].Value)/$($numbered.Value)/$($groups['first'].Value)/$($numbered.Success)/$($groups['missing'].Success)"
}
""", Output("3:ab/b/a/True/False 3:a//a/False/False")),
            ("group and match source positions", """
'xxabyy' -replace '(?<letter>a)b',{
    $g = $_.Groups['letter']
    "$($_.Index),$($_.Length),$($_.Value),$($g.Index),$($g.Length),$($g.Value)"
}
""", Output("xx2,2,ab,2,1,ayy")),
            ("repeated captures", """
'aba' -replace '(?<letter>.)+',{
    $captures = $_.Groups['letter'].Captures
    "$($captures.Count)/$($captures[0].Value)/$($captures[1].Index)/$($captures[2].Length)"
}
""", Output("3/a/1/1")),
            ("callback scope and shared state", """
function Format-Pair($label) {
    $state = @{ Seen = '' }
    $r = 'ab' -replace '.',{
        $state.Seen += "$label/$_;"
        $label = 'inner'
        $_.Value
    }
    "$r|$label|$($state.Seen)"
}
Format-Pair 'outer'
""", Output("ab|inner|outer/a;inner/b;")),
            ("retains outer matches and pipeline item", """
'abc' -match '(b)' | Out-Null
'outer' | ForEach-Object {
    $r = 'a' -replace '(a)',{ "$($Matches[1]):$($PSItem.Value)" }
    "$r|$_|$($Matches[1])"
}
""", Output("b:a|outer|b")),
            ("nested replacements restore current match", """
'ab' -replace '.',{
    $before = $_.Value
    $inner = '1' -replace '.',{ $_.Index }
    "$before/$inner/$($_.Value);"
}
""", Output("a/0/a;b/0/b;")),
            ("callback has no positional match parameter", """
'a' -replace 'a',{ param($value) "$($null -eq $value)/$($args.Count)/$($_.Value)" }
""", Output("True/0/a")),
            ("warning and nonterminating error", """
'xa' -replace '.',{
    Write-Warning "warn $_"
    Write-Error "err $_"
    $_.Value.ToUpper()
}
'after'
""", [new("Warning", "warn x"), new("Error", "err x"), new("Warning", "warn a"),
                new("Error", "err a"), new("Output", "XA"), new("Output", "after")]),
            ("stopping error during replacement", """
$state = @{ Seen = '' }
try {
    $r = 'abc' -replace '.',{
        $state.Seen += $_.Value
        if ($_.Value -eq 'b') { Write-Error 'stop on b' -ErrorAction Stop }
        'X'
    }
    'unreached'
} catch { 'caught' }
$state.Seen
'after'
""", Output("caught", "ab", "after")),
            ("throw leaves incomplete assignment untouched", """
$r = 'before'
try { $r = 'ab' -replace '.',{ if ($_.Index -eq 1) { throw 'halt' }; 'x' } }
catch { $_.Exception.Message }
$r
""", Output("halt", "before")),
            ("explicit script block operand", """
$rule = { "$($PSItem.Length)" }
$argsForReplace = '(ab)',$rule
'ab-c' -replace $argsForReplace
""", Output("2-c")),
            ("invalid pattern and operand count", """
try { 'x' -replace '[',{ 'unreached' } } catch { 'invalid pattern' }
try { 'x' -replace @('x','y','z') } catch { 'too many operands' }
'after'
""", Output("invalid pattern", "too many operands", "after")),
            ("nested caller function lookup", """
function Format-Text($prefix) {
    function Get-Mark($text) { "$prefix/$text" }
    'a' -replace 'a',{ Get-Mark $_.Value }
}
Format-Text 'outside'
""", Output("outside/a")),
            ("caller arguments and underscored variable", """
function Invoke-Rule {
    $_ = 'old'
    $r = 'x' -replace 'x',{ "$($args.Count)/$($args[0])/$PSItem"; $_ = 'new' }
    "$r|$_|$($args[0])"
}
Invoke-Rule 'sentinel'
""", Output("0//x|old|sentinel")),
            ("successive writes to separator", """
$OFS = ':'
$r = 'xy' -replace '.',{ $OFS = $_.Value; 1; 2 }
"$r|$OFS"
""", Output("1x21y2|y")),
            ("output order across a collection", """
'1','3' -replace '\d',{ Write-Warning "warn $_"; $_.Value }
'after'
""", [new("Warning", "warn 1"), new("Warning", "warn 3"), new("Output", "1"), new("Output", "3"),
                new("Output", "after")]),
            ("optional empty string pattern", """
'ab' -replace $null,{ $_.Index }
'ab' -replace '',{ $_.Index }
""", Output("0a1b2", "0a1b2")),
            ("empty replacement tuple", """
'x' -replace @()
'x' -replace @('x')
""", Output("x", "")),
            ("prebuilt regex options override operator switch", """
$opt = [Text.RegularExpressions.RegexOptions]::IgnoreCase -bor [Text.RegularExpressions.RegexOptions]::RightToLeft
$re = [regex]::new('a',$opt)
$state = @{ Trace = '' }
$r = 'aBAa' -creplace $re,{
    $state.Trace += "$($_.Index),"
    "[$($_.Index)]"
}
"$r|$($state.Trace)"
""", Output("[0]B[2][3]|3,2,0,")),
            ("case sensitive prebuilt regex under insensitive operator", """
$re = [regex]'A'
'aA' -ireplace $re,{ $_.Index }
'aA' -replace $re,'x'
""", Output("a1", "ax")),
            ("invalid pattern native error ID", """
try { 'word' -replace '[',{ 'unreached' } } catch { $_.FullyQualifiedErrorId }
try { 'word' -replace '[','x' } catch { $_.FullyQualifiedErrorId }
""", Output("InvalidRegularExpression", "InvalidRegularExpression")),
            ("excess operand native error ID", """
try { 'word' -replace 'a','b','c' } catch { $_.FullyQualifiedErrorId }
try { 'word' -creplace @('a',{ 'x' },'c') } catch { $_.FullyQualifiedErrorId }
""", Output("BadReplaceArgument", "BadReplaceArgument")),
            ("inherited pipeline input and fresh argument list", """
function Format-Input {
    $r = 'xx' -replace 'x',{ "$($args.Count)/$(@($input) -join ',');" }
    $r
}
1,2 | Format-Input 'outer'
""", Output("0/1,2;0/;")),
            ("caller binding dictionary and callback parameter block", """
function Format-Text($prefix) {
    $first = 'x' -replace '.',{ "$($PSBoundParameters.ContainsKey('prefix'))/$($PSBoundParameters.Count)" }
    $second = 'x' -replace '.',{ param($missing) "$($PSBoundParameters.ContainsKey('prefix'))/$($PSBoundParameters.Count)/$($null -eq $missing)" }
    "$first|$second|$($PSBoundParameters['prefix'])"
}
Format-Text -prefix blue
""", Output("True/1|False/0/True|blue"))
        };

        var failures = new List<string>();
        foreach (var (name, script, expected) in cases)
        {
            try
            {
                var result = await new PowerShellWasmRuntime().ExecuteAsync(script);
                if (!result.Records.SequenceEqual(expected))
                    failures.Add($"{name}: expected [{Format(expected)}], received [{Format(result.Records)}].");
            }
            catch (Exception error) { failures.Add($"{name}: {error.Message}"); }
        }

        Console.WriteLine($"Replace operator scenarios: {cases.Length - failures.Count}/{cases.Length} passed.");
        if (failures.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
    }

    private static PowerShellWasmOutputRecord[] Output(params string[] lines) =>
        lines.Select(text => new PowerShellWasmOutputRecord("Output", text)).ToArray();

    private static string Format(IEnumerable<PowerShellWasmOutputRecord> records) =>
        string.Join(" | ", records.Select(record => $"{record.Stream}: {record.Text}"));
}
