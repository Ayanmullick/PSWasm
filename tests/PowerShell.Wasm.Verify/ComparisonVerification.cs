using PSWasm;

internal static class ComparisonVerification
{
    // Native PowerShell 7.6 LTS: character ordering is ordinal; equality folds case only for character text.
    internal static readonly (string Name, string Script, string[] Expected)[] CharacterCases =
    [
        ("indexed text", "$c='AB'[0]; $c -eq 'A'; $c -eq 'a'; $c -ceq 'A'; $c -ceq 'a'; $c -ne 'a'; $c -cne 'a'",
            ["True", "True", "True", "False", "False", "True"]),
        ("character operands", "[char]'A' -eq [char]'a'; [char]'A' -ceq [char]'a'; [char]'A' -lt [char]'a'; [char]'A' -clt [char]'a'",
            ["True", "False", "True", "True"]),
        ("ordinal ordering", "$c = 'AB'[0]; $c -lt 'B'; $c -gt '@'; $c -le 'a'; $c -ge 'a'; $c -cge 'A'; $c -cgt 'a'",
            ["True", "True", "True", "False", "True", "False"]),
        ("unicode folding", "[char]'é' -eq 'É'; [char]'é' -ceq 'É'; [char]'é' -gt 'É'; [char]'ß' -eq 'SS'",
            ["True", "False", "True", "False"]),
        ("integer code units", "[char]'A' -eq 65; [char]'A' -eq 97; [char]'A' -ceq 65; [char]'A' -lt 97; [char]65535 -ge 65535; [char]0 -le 0",
            ["True", "False", "True", "True", "True", "True"]),
        ("numeric asymmetry", "[char]'A' -eq 65.0; 65.0 -eq [char]'A'; [char]'A' -eq 65n; 65n -eq [char]'A'; [char]'0' -eq 0; 48 -eq [char]'0'",
            ["False", "True", "False", "True", "False", "True"]),
        ("null", "[char]0 -eq $null; [char]0 -gt $null; $null -lt [char]0; [char]0 -eq ''",
            ["False", "True", "True", "False"]),
        ("discarded equality conversions", "$c = [char]'A'; $c -eq 'AB'; $c -eq $true; $c -eq -1; $c -eq 65536; $c -eq (65,66); $c -ne 65d",
            ["False", "False", "False", "False", "False", "True"]),
        ("enum code unit", "$v = [System.Text.RegularExpressions.RegexOptions]65; [char]'A' -eq $v; [char]'A' -le $v; [int][char]$v",
            ["True", "True", "65"]),
        ("filtered items", "$r='a'..'c'; ($r -eq 'B') -join ','; ($r -ceq 'B').Count; ($r -ne 'B') -join ','; ($r -gt 'a') -join ','; ($r -eq 'B')[0] -is [char]",
            ["b", "0", "a,c", "b,c", "True"]),
        ("where object", "('a'..'c' | Where-Object { $_ -ge 'b' }) -join ','",
            ["b,c"]),
        ("containment", "$r='a'..'c'; $r -contains 'B'; 'B' -in $r; $r -ccontains 'B'; 'B' -cnotin $r; $r -contains 98; $r -contains 66",
            ["True", "True", "False", "True", "True", "False"]),
        ("string or char on left", "'a' -eq [char]'A'; 'a' -ceq [char]'A'; [char]'a' -eq 'A'; [char]'a' -ceq 'A'",
            ["True", "False", "True", "False"]),
        ("conversion failure id", "try { [char]'x' -gt 'word' } catch { $_.FullyQualifiedErrorId }; try { [char]'x' -lt 65536 } catch { $_.FullyQualifiedErrorId }",
            ["ComparisonFailure", "ComparisonFailure"]),
        ("typed errors", "try { [char]'A' -le $false } catch [System.Management.Automation.PSInvalidCastException] { 'bad cast' }; try { [char]'A' -le @(1,2) } catch [System.Management.Automation.PSInvalidCastException] { 'wrong' } catch { $_.FullyQualifiedErrorId }",
            ["bad cast", "ComparisonFailure"])
    ];

    public static async ValueTask VerifyAsync()
    {
        foreach (var (name, script, expected) in CharacterCases) await VerifyAsync(name, script, expected);
        await VerifyAsync("null values", """
$null -eq $null
$null -eq ''
'' -eq $null
$null -eq 0
0 -eq $null
$false -eq $null
$null -ne ''
$null -lt 0
0 -gt $null
$null -gt -1
-1 -lt $null
$null -le $null
$null -ge $null
$null -lt $null
$null -gt $null
""", ["True", "False", "False", "False", "False", "False", "True", "True", "True", "True",
            "True", "True", "True", "False", "False"]);

        await VerifyAsync("left-directed strings and numbers", """
'01' -eq 1
1 -eq '01'
'1.0' -eq 1
1 -eq '1.0'
'10' -lt 2
10 -lt '2'
'2' -gt 10
2 -gt '10'
1 -eq '1.1'
1 -eq '1.5'
1 -eq 1.1
[byte]255 -lt '256'
[long]1 -lt '1.5'
[decimal]'1.5' -eq '1.5'
0 -eq ''
1 -eq 'bad'
1 -ne 'bad'
try { 1 -lt 'bad' } catch { 'ordering-conversion-error' }
'Alpha' -eq 'alpha'
'Alpha' -ceq 'alpha'
""", ["False", "True", "False", "True", "True", "False", "True", "False", "False", "False",
            "False", "True", "True", "True", "True", "False", "True", "ordering-conversion-error", "True", "False"]);

        await VerifyAsync("left-directed booleans", """
$true -eq 'false'
$false -eq ''
$false -eq 'false'
$true -eq 2
2 -eq $true
1 -eq $true
$true -gt ''
$false -lt 'false'
$false -eq @()
$true -eq @(1, 2)
""", ["True", "True", "False", "True", "False", "True", "True", "True", "True", "True"]);

        await VerifyAsync("collection filtering and containment", """
(@($null, 0, '') -eq $null).Count
(@($null, 0, '') -ne $null).Count
(@('01', 1, '1') -eq 1) -join ','
(@('10', '2', '3') -lt 2) -join ','
@('01') -contains 1
@(1) -contains '01'
1 -in @('01')
'01' -in @(1)
@($null, '') -contains $null
@('') -contains $null
$null -contains $null
$null -in $null
@('Alpha') -contains 'alpha'
@('Alpha') -ccontains 'alpha'
@('bad') -notcontains 1
1 -notin @('bad')
""", ["1", "2", "1,1", "10", "False", "True", "False", "True", "True", "False", "True",
            "True", "True", "False", "True", "True"]);

        await VerifyAsync("string comparison with collection operands", """
$OFS = '|'
'1|2' -eq @(1, 2)
'1|2' -eq ([byte[]]@(1, 2))
'1|2' -ceq @(1, 2)
'1|2' -le @(1, 2)
'1|2' -ge @(1, 2)
""", ["True", "True", "True", "True", "True"]);

        await VerifyAsync("exact switch keeps textual matching", """
switch -Exact (1) {
    'bad' { 'wrong-invalid-text' }
    '01' { 'wrong-numeric-coercion' }
    '1' { 'one' }
}
switch -Exact ($true) {
    1 { 'wrong-boolean-coercion' }
    'true' { 'boolean' }
}
""", ["one", "boolean"]);
    }

    private static async ValueTask VerifyAsync(string scenario, string script, string[] expected)
    {
        var result = await new PowerShellWasmRuntime().ExecuteAsync(script);
        if (!result.Output.SequenceEqual(expected))
        {
            throw new InvalidOperationException(
                $"Comparison ({scenario}) expected:{Environment.NewLine}{string.Join(Environment.NewLine, expected)}" +
                $"{Environment.NewLine}Actual:{Environment.NewLine}{result.Text}");
        }
    }
}
