using PSWasm;

internal static class SplitOperatorVerification
{
    public static async ValueTask VerifyAsync()
    {
        // Expected output comes from native PowerShell 7.6.1.
        var cases = new (string Name, string Script, string[] Expected)[]
        {
            ("split: count_positive", "('a,b,c' -split ',',2) -join '|'", ["a|b,c"]),
            ("split: count_zero", "('a,b,c' -split ',',0) -join '|'", ["a|b|c"]),
            ("split: count_negative", "('a,b,c' -split ',',-2) -join '|'", ["a,b|c"]),
            ("split: count_one", "('a,b' -split ',',1) -join '|'", ["a,b"]),
            ("split: count_minus_one", "('a,b' -split ',',-1) -join '|'", ["a,b"]),
            ("split: count_large", "('a,b' -split ',',10) -join '|'", ["a|b"]),
            ("split: count_string", "('a,b,c' -split ',','2') -join '|'", ["a|b,c"]),
            ("split: count_round", "('a,b,c' -split ',',1.5) -join '|'", ["a|b,c"]),
            ("split: empty_fields", "(',a,,' -split ',') -join '|'", ["|a||"]),
            ("split: array_per_item", "(('a,b,c','x,y,z') -split ',',2) -join '|'", ["a|b,c|x|y,z"]),
            ("split: array_reverse", "(('a,b,c','x,y,z') -split ',',-2) -join '|'", ["a,b|c|x,y|z"]),
            ("split: empty_array", "(@() -split ',').Count", ["0"]),
            ("split: null_input", "($null -split ',').Count", ["1"]),
            ("split: null_pattern", "('ab' -split $null) -join '|'", ["|a|b|"]),
            ("split: string_array", "('ab' -split ',') -is [string[]]", ["True"]),
            ("split: capture", "('a,b;c' -split '([,;])',2) -join '|'", ["a|,|b;c"]),
            ("split: capture_right", "('a,b;c' -split '([,;])',-2) -join '|'", ["a,b|;|c"]),
            ("split: explicit_capture", "('a,b;c' -split '([,;])',0,'ExplicitCapture') -join '|'", ["a|b|c"]),
            ("split: explicit_named", "('a,b;c' -split '(?<d>[,;])',0,'ExplicitCapture') -join '|'", ["a|,|b|;|c"]),
            ("split: simple", "('a.b.c' -split '.',2,'SimpleMatch') -join '|'", ["a|b.c"]),
            ("split: abbreviation", "('a.b' -split '.',0,'Sim') -join '|'", ["a|b"]),
            ("split: flag_number", "('a.b' -split '.',0,1) -join '|'", ["a|b"]),
            ("split: case_default", "('aXaXb' -split 'x',2) -join '|'", ["a|aXb"]),
            ("split: case_sensitive", "('aXaXb' -csplit 'x',2) -join '|'", ["aXaXb"]),
            ("split: ignorecase", "('aXaXb' -csplit 'x',2,'SimpleMatch,IgnoreCase') -join '|'", ["a|aXb"]),
            ("split: explicit_empty", "('aXaXb' -split 'x',2,'') -join '|'", ["aXaXb"]),
            ("split: explicit_null", "('aXaXb' -split 'x',2,$null) -join '|'", ["a|aXb"]),
            ("split: regex_whitespace", "('aXbXc' -split ' x ',0,'IgnorePatternWhitespace,RegexMatch') -join '|'", ["a|b|c"]),
            ("split: singleline", "(\"a`nbX\" -csplit 'a.b',0,'Singleline') -join '|'", ["|X"]),
            ("split: multiline", "(\"a`nb\" -split '^b',0,'Multiline') -join '|'", ["a\n|"]),
            ("split: culture", "('aXb' -split 'x',0,'CultureInvariant') -join '|'", ["a|b"]),
            ("split: extra_tuple", "('aXb' -split 'x',0,$null,'unused') -join '|'", ["a|b"]),
            ("split: predicate", "('a,b,c' -split { $_ -eq ',' },2) -join '|'", ["a|b,c"]),
            ("split: predicate_reverse", "('a,b,c' -split { $_ -eq ',' },-2) -join '|'", ["a,b|c"]),
            ("split: predicate_trace", "$global:seen=''; $parts='a,b,c' -split { $global:seen += [string]$args[1]; $_ -eq ',' },-2; $parts -join '|'; $global:seen", ["a,b|c", "43"]),
            ("split: predicate_scope", "$n=0; $parts='abc' -split { $n++; $args[1] -eq 1 }; $parts -join '|'; $n", ["a|c", "0"]),
            ("split: predicate sees the invoking function parameter", """
$delimiter = 'a'
function Split-Text($delimiter) {
    ('a,b,c' -split { $_ -ceq $delimiter }) -join '|'
}
Split-Text ','
""", ["a|b|c"]),
            ("split: predicate can call a function from the invoking scope", """
function Split-Text($delimiter) {
    function Test-Delimiter($value) { $value -ceq $delimiter }
    ('x:y' -split { Test-Delimiter $_ }) -join '|'
}
Split-Text ':'
""", ["x|y"]),
            ("split: predicate shares mutable state and isolates local assignments", """
function Split-Text($label) {
    $state = @{ trace = '' }
    $parts = 'ab' -split { $state.trace += "$label/$_;"; $label = 'callback'; $false }
    $state.trace
    $label
    $parts -join '|'
}
Split-Text inner
""", ["inner/a;inner/b;", "inner", "ab"]),
            ("split: predicate inherits bound parameters until it declares its own", """
function Split-Text($delimiter) {
    $trace = @{ value = '' }
    $null = 'ab' -split { $trace.value += "$($PSBoundParameters['delimiter'])/"; $false }
    $trace.value
    $trace.value = ''
    $null = 'ab' -split { param($text, $index) $trace.value += "$($PSBoundParameters.Keys -join ','):$index/"; $false }
    $trace.value
}
Split-Text z
""", ["z/z/", "text,index:0/text,index:1/"]),
            ("split: predicate_count_one", "$global:seen=0; $parts='a,b' -split { $global:seen++; $true },1; $parts -join '|'; $global:seen", ["a,b", "0"]),
            ("split: predicate_binding", "('abc' -split {param($text,$i) ($text -eq 'abc') -and ($i -eq 1) -and ($_ -is [string]) }) -join '|'", ["a|c"]),
            ("split: predicate_input", "('abc' -split { $input.Count -eq 0 -and $_ -eq 'b' }) -join '|'", ["abc"]),
            ("split: unary_control", "(-split 'a  b') -join '|'", ["a|b"]),
            ("split: bad_count", "try { 'a' -split ',','bogus' } catch { 'caught' }", ["caught"]),
            ("split: bad_options", "try { 'a' -split ',',0,'bogus' } catch { 'caught' }", ["caught"]),
            ("split: bad_flags", "try { 'a' -split ',',0,'SimpleMatch,RegexMatch' } catch { 'caught' }", ["caught"]),
            ("split: unknown_bits", "try { 'a' -split ',',0,256 } catch { 'caught' }", ["caught"]),
            ("split: no_delimiter", "try { 'a' -split @() } catch { 'caught' }", ["caught"]),
            ("split: predicate_options", "try { 'a' -split { $true },0,'RegexMatch' } catch { 'caught' }", ["caught"]),
            ("split: regex_invalid", "try { 'a' -split '[',2 } catch { 'caught' }", ["caught"]),
            ("split: unary_trim", "(-split '  a b  ') -join '|'", ["a|b"]),
            ("split: unary_collection", "(-split (' a b ',' c d ')) -join '|'", ["a|b|c|d"]),
            ("split: unary_empty", "$parts=-split ''; $parts.Count; $parts -join '|'", ["1", ""]),
            ("split: unary_null", "$parts=-split $null; $parts.Count; $parts -join '|'", ["1", ""]),
            ("split: unary_empty_collection", "(-split @()).Count", ["0"]),
            ("split: unary_whitespace", "$parts=-split \" `t`n \"; $parts.Count; $parts -join '|'", ["1", ""]),
            ("split: unary_unicode", "(-csplit \" a b \") -join '|'", ["a|b"]),
            ("split: unary_commas", "(-split ' a b ',' c d ') -join '|'", ["System.String[]| c d "]),
            ("split: unary_array_type", "(-split 'one') -is [string[]]", ["True"]),
            ("split: unary_nested_ofs", "$OFS='-'; (-split (,(' a b ','c d '))) -join '|'", ["a|b|-c|d"]),
            ("split: unary_null_element", "(-split @(' a b ',$null,42)) -join '|'", ["a|b||42"]),
            ("split: unary_no_output", "(-split $()).Count", ["1"]),
            ("split: count_min_pattern", "try { 'a,b' -split ',',[int]::MinValue } catch { 'caught' }", ["caught"]),
            ("split: count_min_predicate", "try { 'a,b' -split { $_ -eq ',' },[int]::MinValue } catch { 'caught' }", ["caught"]),
            ("split: count_min_predicate_no_match", "('abc' -split { $false },[int]::MinValue) -join '|'", ["abc"]),
            ("split: two_abbreviations", "try { 'a.a' -split '.',0,'Sim,IgnoreC' } catch { 'caught' }", ["caught"]),
            ("split: mixed_abbreviation", "try { 'a.a' -split '.',0,'SimpleMatch,IgnoreC' } catch { 'caught' }", ["caught"]),
            ("split: array_flags", "('xAx' -csplit 'a',0,('RegexMatch','IgnoreCase')) -join '|'", ["x|x"]),
        };
        var failures = new List<string>();
        foreach (var (name, script, expected) in cases)
        {
            try
            {
                var result = await new PowerShellWasmRuntime().ExecuteAsync(script);
                if (!result.Records.SequenceEqual(expected.Select(text => new PowerShellWasmOutputRecord("Output", text))))
                    failures.Add($"{name}: expected [{string.Join(", ", expected)}]; got [{result.Text}].");
            }
            catch (Exception error) { failures.Add($"{name}: {error.Message}"); }
        }
        Console.WriteLine($"Split operator scenarios: {cases.Length - failures.Count}/{cases.Length} passed.");
        if (failures.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
    }
}
