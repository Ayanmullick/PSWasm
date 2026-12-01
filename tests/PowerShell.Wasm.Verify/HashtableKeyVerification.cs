using PSWasm;

internal static class HashtableKeyVerification
{
    public static async ValueTask VerifyAsync()
    {
        // Native PowerShell 7.6.10 supplies the record values and distinguishes parse-time and runtime failures.
        var evaluated = new (string Name, string Script, string[] Expected)[]
        {
            ("psbase count and key take distinct paths", """
$h=@{Count=70}; $h.Count; $h.psbase.Count; $h['Count']; @{}.psbase.Count
""", ["70", "1", "70", "0"]),
            ("psbase reserved name and computed lookup", """
$h=@{PSBASE='key'; Count=12}; $viewName='pSbAsE'; $property='cOuNt'
$h.$viewName.$property; $h['psbase']; $h.psbase='updated'; $h['PSBASE']; $h.PSBASE.Count
""", ["2", "key", "updated", "2"]),
            ("psbase ordered key and value collisions", """
$h=[ordered]@{Count=70;Keys='k';Values='v'}
$h.Keys; $h.Values; $h.psbase.Keys -join ','; $h.psbase.Values -join ','; $h.psbase.Count
""", ["k", "v", "Count,Keys,Values", "70,k,v", "3"]),
            ("psbase saved view tracks mutations", """
$h=@{Count=10; ContainsKey='shadow'}; $v=$h.psbase
$v.Count; $h.ContainsKey; $v.ContainsKey('count'); $v.Add('two',2); $v.ContainsValue(2)
$h['two']; $v.Count; $v.Remove('two'); $v.Count; $v.Clear(); $v.Count
""", ["2", "shadow", "True", "True", "2", "3", "2", "0"]),
            ("psbase ordinary keys and readonly assignment", """
$h=@{Other='hidden'; IsReadOnly='key'}; $v=$h.psbase
$h.IsReadOnly; $v.IsReadOnly; $v.IsFixedSize; $v.IsSynchronized; $null -eq $v.Other
try { $v.Count=99 } catch { 'readonly' }; $v.Count; $h.ContainsKey('Count')
""", ["key", "False", "False", "False", "True", "readonly", "2", "False"]),
            ("psbase ordered methods live collection properties", """
$h=[ordered]@{Keys=1;Values=2}; $v=$h.psbase; $keys=$v.Keys; $values=$v.Values
$v.Insert(1,'new',3); $v.Keys -join ','; $keys -join ','; $values -join ','; $v.RemoveAt(0); $v.Keys -join ','
""", ["Keys,new,Values", "Keys,new,Values", "1,3,2", "new,Values"]),
            ("psbase case-sensitive dictionary key and view type", """
$h=[hashtable]::new(); $h.Add('count',9); $h.Count; $h.count; $h.psbase.COUNT
$v=$h.psbase; $v -is [hashtable]; $v.GetType().FullName; $v.ToString(); $null -eq $v['count']
""", ["1", "9", "1", "False", "System.Management.Automation.PSObject", "System.Collections.Hashtable", "True"]),
            ("psbase pipeline member selection", """
$v=([ordered]@{Count=7;Keys=8;Values=9}).psbase
$v | Select-Object -ExpandProperty Count
($v | ForEach-Object -MemberName Keys) -join ','
$v | Where-Object Count -eq 3 | ForEach-Object { $_.Count }
""", ["3", "Count,Keys,Values", "3"]),
            ("psbase bound clone and enumerator", """
$h=@{Count=4}; $v=$h.psbase; $copy=$v.Clone(); $copy.Count=5; $h.Count; $copy.Count
$it=$v.GetEnumerator(); $it.MoveNext(); $it.Key; $it.Value; $it.MoveNext()
""", ["4", "5", "True", "Count", "4", "False"]),
            ("quoted and simple literal keys", """
$h=@{word=1; 'content-type'=2; 'foo.bar'=3; '2*3'=4; '1,2'=5}
$h['word','content-type','foo.bar','2*3','1,2'] -join ','
""", ["1,2,3,4,5"]),
            ("ordered and custom object punctuation keys", """
$h=[ordered]@{'content-type'=1; 'foo.bar'=2}; $h.Keys -join '/'
$o=[pscustomobject]@{'content-type'=3; 'foo.bar'=4}; $o.'content-type'; $o.'foo.bar'
""", ["content-type/foo.bar", "3", "4"]),
            ("grouped arithmetic and comma keys", """
$h=@{(2*3)='six'; (1,2)='pair'}
$h[6]; foreach ($key in $h.Keys) { if ($key -is [array]) { $key -join ','; $h.ContainsKey($key) } }
""", ["six", "1,2", "True"]),
            ("variable and member keys", """
$key='name'; $h=@{$key='string'; $key.Length='length'; $false='bool'}
$h['name']; $h[4]; $h[$false]
""", ["string", "length", "bool"]),
            ("static member and index keys", """
$keys=@('header'); $h=@{[int]::MaxValue='limit'; $keys[0]='first'}
$h[2147483647]; $h['header']
""", ["limit", "first"]),
            ("null key evaluates value before raising error", """
$log=''; try { $h=@{$null=$($log+='v';1)} } catch { 'caught' }; $log
""", ["caught", "v"]),
            ("interpolated duplicate evaluates both values", """
$key='a'; $log=''; $value='old'
try { $value=@{'A'=$($log+='1';1); "$key"=$($log+='2';2)} } catch { 'duplicate' }
$log; $value
""", ["duplicate", "12", "old"]),
            ("literal dollar and expandable keys coexist", """
$key='value'; $h=@{'$key'=1; "$key"=2; "end$"=3; "a`$b"=4}
$h['$key','value','end$','a$b'] -join ','
""", ["1,2,3,4"]),
            ("quoted variable grouped command and array subscripts", """
$h=@{foo=1}; $key='foo'; $h['foo']=7
$h[$key]; $h[(Write-Output foo)]; $h[$(Write-Output foo)]; $h[@('foo')]
""", ["7", "7", "7", "7"]),
            ("quoted and computed subscript writes", """
$h=[ordered]@{}; $key='one'; $h[$key]=1; $h[(Write-Output two)]=2; $h['foo.bar']=3
$h['one','two','foo.bar'] -join ','
""", ["1,2,3"]),
            ("variable dictionary slice", """
$h=@{a=1;b=$null}; $keys='a',$null,'missing','b'; $r=$h[$keys]
$r.Count; $r -join '/'; @($r | ForEach-Object { $_ }).Count; @($r[1]).Count; @($r[2]).Count
""", ["3", "1//", "3", "1", "1"]),
            ("inline dictionary slice", """
$h=@{a=1;b=$null}; $r=$h['a',$null,'missing','b']
$r.Count; $r -join '/'; @($r | ForEach-Object { $_ }).Count; @($r[1]).Count; @($r[2]).Count; @($r[3]).Count
""", ["4", "1///", "3", "0", "1", "1"]),
            ("variable ordered dictionary slice", """
$h=[ordered]@{a=1;b=$null}; $keys='a',$null,'missing','b'; $r=$h[$keys]
$r.Count; $r -join '/'; @($r | ForEach-Object { $_ }).Count; @($r[1]).Count; @($r[2]).Count
""", ["3", "1//", "3", "1", "1"]),
            ("inline ordered dictionary slice", """
$h=[ordered]@{a=1;b=$null}; $r=$h['a',$null,'missing','b']
$r.Count; $r -join '/'; @($r | ForEach-Object { $_ }).Count; @($r[1]).Count; @($r[2]).Count; @($r[3]).Count
""", ["4", "1///", "3", "0", "1", "1"]),
            ("null scalar and single-item slice", """
$h=@{a=1}; $o=[ordered]@{a=1}
try { $h[$null] } catch { 'hash-null' }; try { $o[$null] } catch { 'ordered-null' }
$h[,$null].Count; $o[,$null].Count; @($h['missing']).Count; @($o['missing']).Count
""", ["hash-null", "ordered-null", "0", "0", "1", "1"]),
            ("header selection browser sample", """
$Headers = @{ 'Content-Type' = 'text/plain'; Accept = 'text/html' }; $Requested = 'Accept', $null, 'Content-Type'; "Headers: $($Headers[$Requested] -join ', ')"
""", ["Headers: text/html, text/plain"]),
            ("unicode and underscore identifier keys", """
$h=@{_2=1; Δ2 <# key comment #> =2}; $h['_2','Δ2'] -join ','
""", ["1,2"]),
            ("cast and unary keys", """
$value='23'; $h=@{[int]$value='number'; -not $false='boolean'}; $h[23]; $h[$true]
""", ["number", "boolean"]),
            ("unary plus numeric and quoted keys are distinct", """
$h=@{+1='int'; '1'='text'}; $h[1]; $h['1']
""", ["int", "text"]),
            ("unary plus duplicate is evaluated at runtime", """
$log=''; try { $h=@{+1=$($log+='1';1);1=$($log+='2';2)} } catch { 'duplicate' }; $log
""", ["duplicate", "12"]),
            ("grouped function call and literal command argument", """
function Get-Key { 'first' }; $h=@{first=7}; $h[(Get-Key)]; Write-Output original
""", ["7", "original"]),
            ("switch literal wildcard and dynamic clauses", """
$pattern='dyn'; switch -Wildcard ('bare','quoted','dynamic','scoped','-foo') {
 bare {'one'}; 'quo*' {'two'}; "$pattern*" {'three'}; {$_ -eq 'scoped'} {'four'}; -foo {'five'}
}
""", ["one", "two", "three", "four", "five"]),
            ("escaped opening parentheses keep literal dollar keys", """
$h=@{"$`(1)"=1}; $h.Keys; $h['$(1)']
$h=@{
@"
$`(2)
"@ = 2
}; $h.Keys; $h['$(2)']
""", ["$(1)", "1", "$(2)", "2"]),
            ("genuine subexpression interpolation in a key", """
$n=2; $h=@{"key$($n+1)"='found'}; $h.Keys; $h['key3']
""", ["key3", "found"])
        };
        var rejected = new (string Name, string Expression, bool Duplicate)[]
        {
            ("unquoted hyphenated literal key", "@{content-type=1}", false),
            ("unquoted dotted ordered key", "[ordered]@{foo.bar=1}", false),
            ("unquoted hyphenated custom object key", "[pscustomobject]@{content-type=1}", false),
            ("ungrouped arithmetic literal key", "@{2*3=1}", false),
            ("ungrouped comma literal key", "@{1,2=1}", false),
            ("double quoted terminal dollar duplicate", "@{'$'=1;\"$\"=2}", true),
            ("escaped dollar ordered duplicate", "[ordered]@{'a$b'=1;\"a`$b\"=2}", true),
            ("custom object literal dollar duplicate", "[pscustomobject]@{'end$'=1;\"END$\"=2}", true),
            ("unquoted index read", "$h=@{foo=1}; $h[foo]", false),
            ("unquoted negative-looking index", "$h=@{}; $h[-foo]", false),
            ("unquoted digit-prefixed index", "$h=@{}; $h[1z]", false),
            ("unquoted slice operands", "$h=@{}; $h[a,b]", false),
            ("unquoted later slice operand", "$h=@{}; $h['b',foo]", false),
            ("unquoted binary index operand", "$h=@{}; $h['x' + foo]", false),
            ("ungrouped command index", "$h=@{}; $h[Write-Output]", false),
            ("null conditional bare index", "$h=$null; ${h}?[key]", false),
            ("bare index write", "$h=@{}; $h[foo]=1", false),
            ("cast key with a bare operand", "@{[int]word=1}", false),
            ("unary key with a bare operand", "@{-not false=1}", false),
            ("bare identifier with a combining mark", "@{á=1}", false),
            ("negative numeric and string duplicate", "@{-1=1;'-1'=2}", true),
            ("unquoted standalone binary operand", "1 + bare", false),
            ("unquoted binary operand inside index subexpression", "$h=@{}; $h[$(1 + bare)]", false),
            ("unquoted method argument", "'a'.Replace(a,'b')", false),
            ("unquoted parameter default", "function F { param($x=bare) $x }; F", false),
            ("escaped opening parenthesis duplicate", "@{'$(1)'=1;\"$`(1)\"=2}", true)
        };

        var failures = new List<string>();
        foreach (var (name, script, expected) in evaluated)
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

        foreach (var (name, expression, duplicate) in rejected)
        {
            var runtime = new PowerShellWasmRuntime();
            await runtime.ExecuteAsync("$Guard='unchanged'");
            try
            {
                await runtime.ExecuteAsync("$Guard='changed'; " + expression);
                failures.Add($"{name}: accepted invalid syntax");
            }
            catch (InvalidOperationException error)
            {
                if (duplicate && !error.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase))
                    failures.Add($"{name}: expected a duplicate key error, received '{error.Message}'");
                if ((await runtime.ExecuteAsync("$Guard")).Text != "unchanged")
                    failures.Add($"{name}: executed a statement before rejecting the script");
            }
        }

        var total = evaluated.Length + rejected.Length;
        Console.WriteLine($"Hashtable key scenarios: {total - failures.Count}/{total} passed.");
        if (failures.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
    }
}
