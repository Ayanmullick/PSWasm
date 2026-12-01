using PSWasm;

internal static class RangeVerification
{
    // Expected records cross-checked against native PowerShell 7.6.10 LTS.
    internal static readonly (string Name, string Script, string[] Expected)[] Cases =
        [
            ("ascending", "$r = 'a'..'c'; $r -join ','; $r[0] -is [char]; $r -is [object[]]",
                ["a,b,c", "True", "True"]),
            ("descending", "('C'..'A') -join ','",
                ["C,B,A"]),
            ("singleton", "$r = 'z'..'z'; $r.Count; $r[0] -is [char]; $r -is [array]",
                ["1", "True", "True"]),
            ("variables_and_subexpressions", "$from = 'A'; $to = 'C'; ($from..($to.ToLowerInvariant().ToUpperInvariant())) -join ''",
                ["ABC"]),
            ("ordinal_punctuation", "('Z'..']') -join ''",
                ["Z[\\]"]),
            ("unicode", "$r = 'É'..'Ë'; $r -join ''; $r[1] -is [char]",
                ["ÉÊË", "True"]),
            ("explicit_digit_chars", "$r = [char]'1'..[char]'3'; $r -join ','; $r[0] -is [char]",
                ["1,2,3", "True"]),
            ("mixed_char_and_string", "$r = [char]'A'..'C'; $r -join ''; $r[-1] -is [char]",
                ["ABC", "True"]),
            ("digit_strings", "$r = '3'..'1'; $r -join ','; $r[0] -is [int]",
                ["3,2,1", "True"]),
            ("mixed_digit_string_and_char", "$r = '3'..[char]'5'; $r[0]; $r[-1]; $r.Count; $r[0] -is [int]",
                ["3", "53", "51", "True"]),
            ("char_and_number", "$r = [char]'A'..67; $r -join ','; $r[0] -is [int]",
                ["65,66,67", "True"]),
            ("decimal_strings", "(' +002 '..'004') -join ','",
                ["2,3,4"]),
            ("rounded_numeric_endpoints", "(1.5..3.5) -join ','",
                ["2,3,4"]),
            ("null_and_boolean", "($null..$true) -join ','",
                ["0,1"]),
            ("unicode_digit_strings", "try { '١'..'٣' } catch { 'caught' }",
                ["caught"]),
            ("mixed_digit_and_letter", "try { '9'..'A' } catch { 'caught' }",
                ["caught"]),
            ("multichar", "try { 'ab'..'c' } catch { 'caught' }",
                ["caught"]),
            ("empty_string", "try { ''..2 } catch { 'caught' }",
                ["caught"]),
            ("numeric_spellings", "try { '0x2'..3 } catch { 'hex' }; try { 3..'3.5' } catch { 'fraction' }",
                ["hex", "fraction"]),
            ("nonconvertible_endpoints", "try { (1,2)..3 } catch { 'array' }; try { 1n..2 } catch { 'bigint' }",
                ["array", "bigint"]),
            ("character_boundaries", "$low = [char]0..[char]2; $high = [char]65535..[char]65533; [int]$low[0]; [int]$low[-1]; [int]$high[0]; [int]$high[-1]",
                ["0", "2", "65535", "65533"]),
            ("pipeline_types", "'A'..'C' | ForEach-Object { \"$_/$($_ -is [char])\" }",
                ["A/True", "B/True", "C/True"]),
            ("foreach_direction", "foreach ($c in 'C'..'A') { if ($c -eq [char]'B') { continue }; $c }",
                ["C", "A"]),
            ("short_circuit_pipeline", "2147483647..-2147483648 | Select-Object -First 2",
                ["2147483647", "2147483646"]),
            ("short_circuit_foreach", "foreach ($n in -2147483648..2147483647) { $n; break }",
                ["-2147483648"]),
            ("materialized_overflow", "try { $r = -2147483648..2147483647; 'missed' } catch { 'caught' }",
                ["caught"]),
            ("parenthesized_overflow", "try { (-2147483648..2147483647) | Select-Object -First 1 } catch { 'caught' }",
                ["caught"]),
            ("direct_endpoint_order", "$i = 1; ($i++)..($i++) | ForEach-Object { $_ }; $i",
                ["1", "2", "3"]),
            ("foreach_current", "$s = foreach ($i in 1,2) { $foreach.Current }; $s -join ','",
                ["1,2"]),
            ("foreach_move_next", "foreach ($i in 1..4) { $i; if ($i -eq 1) { $foreach.MoveNext(); $foreach.Current } }",
                ["1", "True", "2", "3", "4"]),
            ("foreach_reset", "$once = $true; foreach ($x in 'a','b') { $x; if ($once) { $once = $false; $foreach.Reset() } }",
                ["a", "a", "b"]),
            ("foreach_nested_restore", "$foreach = 'saved'; foreach ($a in 1,2) { foreach ($b in 'z') { \"$a=$($foreach.Current)\" }; \"outer=$($foreach.Current)\" }; $foreach",
                ["1=z", "outer=1", "2=z", "outer=2", "saved"]),
            ("foreach_reassignment", "$foreach='saved'; foreach ($n in 1,2) { \"$n/$($foreach.Current)\"; $foreach='changed' }; $foreach",
                ["1/1", "2/", "saved"]),
            ("foreach_visible_to_function", "function Read-Cursor { $foreach.Current }; foreach ($i in 'a','b') { Read-Cursor; $local:foreach.Current }",
                ["a", "a", "b", "b"]),
            ("foreach_prior_iterator", "$entries=(1,2,3).GetEnumerator(); $null=$entries.MoveNext(); foreach ($n in $entries) { \"$n/$($foreach.Current)\" }",
                ["2/2", "3/3"]),
            ("foreach_captured_cursor", "foreach ($n in 1,2) { $cursor = $foreach; break }; $cursor.MoveNext(); $cursor.Current; $cursor.Reset(); $cursor.MoveNext(); $cursor.Current",
                ["True", "2", "True", "1"]),
            ("foreach_context_restore", "$foreach = 'saved'; try { foreach ($n in $($foreach = 'changed'; throw 'x')) {} } catch { 'caught' }; $foreach",
                ["caught", "saved"]),
            ("foreach_body_error_restore", "$foreach = 'saved'; try { foreach ($n in 1) { throw 'x' } } catch { 'caught' }; $foreach",
                ["caught", "saved"]),
            ("foreach_live_array", "$a='x','y'; foreach ($n in $a) { $foreach.Current; $a[1] = 'z' }",
                ["x", "z"]),
            ("foreach_null", "$foreach='saved'; foreach ($n in $null) { 'unexpected' }; $foreach",
                ["saved"]),
            ("foreach_scalar_dictionary", "$h = @{ label = 'x' }; foreach ($n in $h) { $foreach.Current.label }",
                ["x"]),
            ("foreach_range_cursor", "foreach ($n in 'b'..'d') { $cursor=$foreach }; $cursor.Current; $cursor.Reset(); $cursor.Current; $cursor.MoveNext(); $cursor.Current",
                ["d", "b", "True", "b"]),
            ("switch_current_move_next", "switch (1..4) { default { \"$_/$($switch.Current)\"; if ($_ -eq 1) { $switch.MoveNext(); $switch.Current } } }",
                ["1/1", "True", "2", "3/3", "4/4"]),
            ("switch_nested_restore", "$switch='saved'; switch ('outer') { default { switch ('inner') {default {$switch.Current}}; $switch.Current } }; $switch",
                ["inner", "outer", "saved"]),
            ("switch_foreach_independent", "foreach ($f in 'outer') { switch ('inner') {default {\"$($foreach.Current)/$($switch.Current)\"}} }",
                ["outer/inner"]),
            ("switch_null_and_empty", "switch ($null) { default { $null -eq $_; $null -eq $switch.Current } }; switch (@()) { default { 'unexpected' } }",
                ["True", "True"]),
            ("switch_empty_output", "function Send-Nothing {}; switch ((Send-Nothing)) { default { 'unexpected' } }; 'done'",
                ["done"]),
            ("switch_predicate", "switch (1,2) { { $switch.Current -eq 2 } { $_ } }",
                ["2"]),
            ("switch_range_early_exit", "switch (-2147483648..2147483647) { default { $switch.Current; break } }",
                ["-2147483648"]),
            ("switch_error_restore", "$switch='saved'; try { switch (1) { default { throw 'x' } } } catch { 'caught' }; $switch",
                ["caught", "saved"]),
            ("range_cursor_type", "foreach ($c in 'a'..'b') { $foreach.GetType().Name; $foreach.GetType().FullName; $foreach.ToString(); break }",
                ["CharRangeEnumerator", "System.Management.Automation.CharRangeEnumerator", "System.Management.Automation.CharRangeEnumerator"]),
            ("int_cursor_type", "switch (1..2) { default { $switch.GetType().Name; $switch.GetType().FullName; $switch.ToString(); break } }",
                ["RangeEnumerator", "System.Management.Automation.RangeEnumerator", "System.Management.Automation.RangeEnumerator"])
        ];

    public static async ValueTask VerifyAsync()
    {
        var failures = new List<string>();
        foreach (var (name, script, expected) in Cases)
        {
            try
            {
                var result = await new PowerShellWasmRuntime().ExecuteAsync(script);
                var records = expected.Select(value => new PowerShellWasmOutputRecord("Output", value));
                if (!result.Records.SequenceEqual(records)) failures.Add($"{name}: {result.Text}");
            }
            catch (Exception exception)
            {
                failures.Add($"{name}: {exception.Message}");
            }
        }
        Console.WriteLine($"Range and loop iterator scenarios: {Cases.Length - failures.Count}/{Cases.Length} passed.");
        if (failures.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
    }
}
