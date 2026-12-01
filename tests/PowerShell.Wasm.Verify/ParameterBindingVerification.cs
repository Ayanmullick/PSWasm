using PSWasm;

internal static class ParameterBindingVerification
{
    public static async ValueTask VerifyAsync()
    {
        await VerifyAsync("CmdletBinding positional policy with remaining, named and pipeline arguments", """
function Read-Named { [CmdletBinding(PositionalBinding=$false)] param($Name, [Parameter(ValueFromRemainingArguments)][string[]]$Tail)
    "$Name/$($Tail -join ',')" }
Read-Named a b
Read-Named -Name fixed extra
function Read-Ordered { [CmdletBinding(PositionalBinding=$false)]
    param($Named, [Parameter(Position=4)]$Last, [Parameter(Position=0)]$First) "$First/$Last/$Named" }
Read-Ordered a b -Named c
try { Read-Ordered a b c } catch { $_.FullyQualifiedErrorId }
try { Read-Ordered -Unknown x } catch { $_.FullyQualifiedErrorId }
function Read-Row { [CmdletBinding(PositionalBinding=$false)]
    param([Parameter(ValueFromPipeline)]$Row, [Parameter(Position=0)]$Tag, [Parameter(ValueFromRemainingArguments)]$Rest)
    process { "$Row/$Tag/$($Rest -join ',')" } }
'a','b' | Read-Row label x y
function Read-Automatic { [CmdletBinding(PositionalBinding=$true)] param($First, $Second) "$First/$Second" }
Read-Automatic a b
& { [CmdletBinding(PositionalBinding=$false)]param($Name, [Parameter(ValueFromRemainingArguments)]$Tail) "$Name/$($Tail -join ',')" } a b
""", ["/a,b", "fixed/extra", "a/b/c", "PositionalParameterNotFound,Read-Ordered", "NamedParameterNotFound,Read-Ordered",
            "a/label/x,y", "b/label/x,y", "a/b", "/a,b"]);

        await VerifyAsync("CmdletBinding named sets and explicitly positioned switches", """
function Read-Set { [CmdletBinding(PositionalBinding=$true)]
    param([Parameter(ParameterSetName='Only')]$Name,[Parameter(ValueFromRemainingArguments)]$Rest) "$Name/$($Rest -join ',')" }
Read-Set a b
Read-Set -Name fixed a b
function Read-Switch { [CmdletBinding(PositionalBinding=$false)]
    param([Parameter(Position=0)][switch]$Flag,[Parameter(ValueFromRemainingArguments)]$Rest) "$Flag/$($Rest -join ',')" }
Read-Switch $true x
Read-Switch $false y
Read-Switch -Flag z
Read-Switch $null x
try { Read-Switch 1 x } catch { $_.FullyQualifiedErrorId }
""", ["/a,b", "fixed/a,b", "True/x", "False/y", "True/z", "False/x", "ParameterArgumentTransformationError,Read-Switch"]);

        await VerifyAsync("remaining arguments after named and positional binding", """
function Read-Tail { param([Alias('t')][Parameter(ValueFromRemainingArguments)][string[]]$Tail, $First)
    "$First|$($Tail -join '/')|$($PSBoundParameters.ContainsKey('Tail'))|$($args.Count)" }
Read-Tail
Read-Tail first
Read-Tail first a b c
Read-Tail -First x a b
Read-Tail -t a,b c
Read-Tail -unknown:2 x y z
$named=@{extra=3}; Read-Tail first word @named more
try { Read-Tail -t explicit -First f excess } catch { $_.FullyQualifiedErrorId }
try { Read-Tail -t explicit -other x } catch { $_.FullyQualifiedErrorId }
""", ["||False|0", "first||False|0", "first|a/b/c|True|0", "x|a/b|True|0", "c|a/b|True|0",
            "y|-unknown:/2/x/z|True|0", "first|word/more/-extra:/3|True|0",
            "PositionalParameterNotFound,Read-Tail", "NamedParameterNotFound,Read-Tail"]);

        await VerifyAsync("remaining argument scalar and collection conversions", """
function Read-Values { param([Parameter(ValueFromRemainingArguments)]$Values) "$($Values.GetType().Name):$($Values.Count)" }
function Read-Strings { param([Parameter(ValueFromRemainingArguments)][string[]]$Values) "$($Values.Count):$($Values -join '|')" }
function Read-Ints { param([Parameter(ValueFromRemainingArguments)][int[]]$Values) "$($Values.GetType().Name):$($Values -join '|')" }
function Read-Text { param([Parameter(ValueFromRemainingArguments)][string]$Text) $Text }
Read-Values singleton
Read-Values (1,2)
[string[]]$strings='a','b'; Read-Values $strings
Read-Strings $null; Read-Strings @()
$OFS='+'; Read-Strings (1,2) (3,4); Read-Text one two
Read-Ints 1 '2' 3; Read-Ints (4,5)
try { Read-Ints (1,2) 3 } catch { $_.FullyQualifiedErrorId }
try { Read-Text (1,2) } catch { $_.FullyQualifiedErrorId }
""", ["List`1:1", "Object[]:2", "String[]:2", "1:", "0:", "2:1+2|3+4", "one+two",
            "Int32[]:1|2|3", "Int32[]:4|5", "ParameterArgumentTransformationError,Read-Ints", "ParameterArgumentTransformationError,Read-Text"]);

        await VerifyAsync("remaining argument positions defaults and duplicate collectors", """
function Read-Position {param([Parameter(ValueFromRemainingArguments,Position=0)]$Rest,
    [Parameter(Position=3)]$Third,[Parameter(Position=1)]$First,$Named) "$First,$Third,$Named,$($Rest -join '|')" }
Read-Position a b c d
function Read-Default {param([Parameter(ValueFromRemainingArguments)]$Rest='default') "$Rest/$($PSBoundParameters.Count)"}
Read-Default
function Find-Tail {param([Parameter(ValueFromRemainingArguments)]$One,[Parameter(ValueFromRemainingArguments)]$Two)
    "$One/$Two" }
Find-Tail
Find-Tail -Two x y
try { Find-Tail a } catch { $_.FullyQualifiedErrorId }
function Read-False {param([Parameter(ValueFromRemainingArguments=$false)]$Value) $Value}
Read-False a; try { Read-False a b } catch { $_.FullyQualifiedErrorId }
""", ["a,b,,c|d", "default/0", "/", "y/x", "AmbiguousParameterSet,Find-Tail", "a", "PositionalParameterNotFound,Read-False"]);

        await VerifyAsync("remaining arguments with pipeline binding and forwarded unknown names", """
function Process-Row { param([Parameter(ValueFromPipeline)]$Row,[Parameter(ValueFromRemainingArguments)][string[]]$Rest)
    process { "$Row/$($Rest -join '|')" } }
1,2 | Process-Row -Rest x,y
function Read-Row {param([Parameter(ValueFromRemainingArguments,ValueFromPipeline)][string[]]$Rest)
    process { $Rest -join '|' } }
'a','b' | Read-Row
function Show-Forwarded([switch]$Flag,$Name) { "$Flag/$Name/$($args -join '|')" }
function Capture-Tail {param([Parameter(ValueFromRemainingArguments)]$Rest) Show-Forwarded @Rest}
Capture-Tail -Flag x
""", ["1/x|y", "2/x|y", "a", "b", "False/-Flag/x"]);

        await VerifyAsync("switch values are distinct from booleans", """
function Show-Flag([switch]$Flag) {
    "$($Flag.IsPresent)|$($Flag -is [switch])|$($Flag -is [bool])|$($PSBoundParameters.ContainsKey('Flag'))"
}
function Forward-Flag([switch]$Flag) { Show-Flag @PSBoundParameters }
Forward-Flag; Forward-Flag -Flag; Forward-Flag -Flag:$false
$off = [switch]$null
$off.GetType().FullName; $off.ToBool(); $off -eq $false; $false -eq $off; $off -eq 0
if ($off) { 'wrong' } else { 'absent' }
Write-Verbose hidden -Verbose:$off
function Receive-Bool([bool]$Flag) { $Flag -is [bool]; $Flag }
Receive-Bool $off
try { [switch]1 } catch { 'invalid-number' }
try { [switch]'false' } catch { 'invalid-string' }
""", ["False|True|False|False", "True|True|False|True", "False|True|False|True",
            "System.Management.Automation.SwitchParameter", "False", "True", "True", "False", "absent", "True", "False",
            "invalid-number", "invalid-string"]);

        await VerifyAsync("switch arrays and allowlisted members", """
$flags = [switch[]]@($true, $false)
$flags[0] = $false
$flags -is [switch[]]; $flags -is [bool[]]; $flags[0].IsPresent
($flags * 2).GetType().Name; $flags[0] | ConvertTo-Json -Compress
[switch]::new($true).ToString(); [switch]::Present.Equals($true); [switch]::Present.GetHashCode()
try { $flags[1] = 1 } catch { 'invalid-element' }
$flags[1].IsPresent
""", ["True", "False", "False", "SwitchParameter[]", "{\"IsPresent\":false}", "True", "True", "1", "invalid-element", "False"]);

        await VerifyAsync("switches and positional order", """
function Show-Binding {
    param([switch]$Flag, $Name='default', $Value='fallback')
    "$Flag|$Name|$Value|args=$($args -join ',')|bound=$($PSBoundParameters.Count)"
}
Show-Binding -Flag Ada 7
Show-Binding Ada -Flag 7
Show-Binding Ada 7 -Flag
Show-Binding -Flag:$false Ada 7
Show-Binding -Flag $false Ada
Show-Binding -Name Ada -Flag 7
Show-Binding
Show-Binding -Flag:$null
try { Show-Binding -Flag:'false' } catch { 'invalid-switch-string' }
try { Show-Binding -Flag:1 } catch { 'invalid-switch-number' }
""", ["True|Ada|7|args=|bound=3", "True|Ada|7|args=|bound=3", "True|Ada|7|args=|bound=3",
            "False|Ada|7|args=|bound=3", "True|False|Ada|args=|bound=3", "True|Ada|7|args=|bound=3",
            "False|default|fallback|args=|bound=0", "False|default|fallback|args=|bound=1",
            "invalid-switch-string", "invalid-switch-number"]);

        await VerifyAsync("aliases prefixes and bound parameters", """
function Show-Alias {
    param([Alias('n')]$Name, $Value)
    "$Name|$Value|bound=$($PSBoundParameters.Count)|canonical=$($PSBoundParameters['Name'])"
}
Show-Alias -n Ada 7
Show-Alias -Na Ada -Val 7
Show-Alias 7 -Name Ada
$named = @{Na='hash'; Val=8}
Show-Alias @named
try { Show-Alias -Name Ada -n Other } catch { 'duplicate-alias' }
try { Show-Alias -Name Ada -Name Other } catch { 'duplicate-name' }
function Ambiguous($Name, $Number) { 'should-not-run' }
try { Ambiguous -N value } catch { 'ambiguous-prefix' }
""", ["Ada|7|bound=2|canonical=Ada", "Ada|7|bound=2|canonical=Ada", "Ada|7|bound=2|canonical=Ada",
            "hash|8|bound=2|canonical=hash", "duplicate-alias", "duplicate-name", "ambiguous-prefix"]);

        await VerifyAsync("argument evaluation order", """
function Show-Order($Left, $Right) { "$Left,$Right" }
$counter = 0
Show-Order -Left (++$counter) (++$counter)
$counter
$counter = 0
Show-Order (++$counter) -Right (++$counter)
$counter
""", ["1,2", "2", "1,2", "2"]);

        await VerifyAsync("evaluate arguments before binding", """
function Show-Evaluation($Name, $Value) { "$Name|$Value" }
$counter = 0
try { Show-Evaluation -Name (++$counter) -Name (++$counter) (++$counter) }
catch { "duplicate-count=$counter" }
function Ambiguous-Evaluation($Name, $Number) { 'should-not-run' }
$counter = 0
try { Ambiguous-Evaluation -N (++$counter) (++$counter) }
catch { "ambiguous-count=$counter" }
$named = @{Name='first'}
Show-Evaluation @named ($named.Name='second')
$positionals = @('first')
Show-Evaluation @positionals ($positionals[0]='second')
""", ["duplicate-count=3", "ambiguous-count=2", "second|second", "second|second"]);

        await VerifyAsync("splat precedence and positional values", """
function Show-Splat {
    param([switch]$Flag, $Name='default', $Value='fallback')
    "$Flag|$Name|$Value|bound=$($PSBoundParameters.Count)"
}
$named = @{Flag=$false; Name='hash'}
Show-Splat @named -Name explicit
Show-Splat -Name explicit @named
$first = @{Name='first'}
$second = @{Name='second'}
try { Show-Splat @first @second } catch { 'duplicate-splat' }
$positionals = @($false, 'Ada')
Show-Splat @positionals
$positionals = @('-Name', 'Ada')
Show-Splat @positionals
function Forward-Bound {
    param([switch]$Flag, $Name, $Value)
    Show-Splat @PSBoundParameters
}
Forward-Bound -Flag:$false -Name forwarded -Value 9
""", ["False|explicit|fallback|bound=2", "False|explicit|fallback|bound=2", "duplicate-splat",
            "False|False|Ada|bound=2", "False|-Name|Ada|bound=2", "False|forwarded|9|bound=3"]);

        await VerifyAsync("explicit parameters override multiple splats", """
function Show-Override {
    param([Alias('n')]$Name, $Value)
    "$Name|$Value|bound=$($PSBoundParameters.Count)"
}
$first = @{Name='first'}
$second = @{Name='second'}
Show-Override @first @second -Name explicit
Show-Override -Name explicit @first @second
Show-Override @first -n explicit @second
Show-Override @first @second -Na explicit
""", ["explicit||bound=1", "explicit||bound=1", "explicit||bound=1", "explicit||bound=1"]);

        await VerifyAsync("missing values and defaults", """
function Show-Defaults {
    param($First=$Second, $Second='fallback')
    "$First/$Second/$($PSBoundParameters.Count)"
}
Show-Defaults -Second supplied
Show-Defaults
function Show-TypedDefaults {
    param([int]$Count, [string]$Text, [bool]$Enabled)
    "$Count|$($Text.Length)|$Enabled|$($null -eq $Text)|bound=$($PSBoundParameters.Count)"
}
Show-TypedDefaults
function Needs-Value { param([switch]$Flag, $Name); 'should-not-run' }
try { Needs-Value -Name -Flag } catch { 'missing-parameter-value' }
function Show-Null($Name) { "null=$($null -eq $Name)|bound=$($PSBoundParameters.Count)" }
Show-Null -Name:$null
""", ["supplied/supplied/1", "/fallback/0", "0|0|False|False|bound=0", "missing-parameter-value", "null=True|bound=1"]);

        await VerifyAsync("unknown simple function arguments", """
function Show-Unknown($Name, $Value) { "$Name|$Value|args=$($args -join ',')" }
Show-Unknown -Unused 9 Ada
Show-Unknown -Name Ada extra -Unused 9 tail
function Show-AllArgs { $args -join ','; $PSBoundParameters.Count }
Show-AllArgs -Flag Ada -Other:$false tail
$unknown = [ordered]@{Unused=9; Name='hash'; Other=$false}
Show-Unknown before @unknown after
$first = @{Unknown=1}
$second = @{Unknown=2}
Show-AllArgs @first @second
Show-AllArgs -Unknown A -Unknown B
""", ["Ada||args=-Unused,9", "Ada|extra|args=-Unused,9,tail", "-Flag,Ada,-Other:,False,tail", "0",
            "hash|before|args=after,-Unused:,9,-Other:,False", "-Unknown:,1,-Unknown:,2", "0",
            "-Unknown,A,-Unknown,B", "0"]);

        await VerifyAsync("built-in switches before positional values", """
$bindingName = 'ok'
Get-Variable -ValueOnly bindingName
ConvertTo-Json -Compress @{Name='A'}
@('bb', 'a', 'ccc') | Sort-Object -Descending Length
@('bb', 'a', 'ccc') | Sort-Object -Descending:$false Length
@(Select-String -CaseSensitive 'a' -InputObject 'A').Count
@(Select-String -CaseSensitive:$false 'a' -InputObject 'A').Count
(Select-String -AllMatches:$false 'a' -InputObject 'aa').Matches.Count
(Select-String -AllMatches 'a' -InputObject 'aa').Matches.Count
@(Select-String -NotMatch:$false 'a' -InputObject 'a').Count
$null -eq (@(1, 2) | Measure-Object -Sum:$false).Sum
$null -eq (@(1, 2) | Measure-Object -Average:$false).Average
$null -eq (@(1, 2) | Measure-Object -Minimum:$false).Minimum
$null -eq (@(1, 2) | Measure-Object -Maximum:$false).Maximum
(@('bb', 'a') | Measure-Object -Sum Length).Sum
""", ["ok", "{\"Name\":\"A\"}", "ccc", "bb", "a", "a", "bb", "ccc", "0", "1", "1", "2", "1",
            "True", "True", "True", "True", "3"]);
    }

    private static async ValueTask VerifyAsync(string scenario, string script, string[] expected)
    {
        var result = await new PowerShellWasmRuntime().ExecuteAsync(script);
        if (!result.Output.SequenceEqual(expected))
        {
            throw new InvalidOperationException(
                $"Parameter binding ({scenario}) expected:{Environment.NewLine}{string.Join(Environment.NewLine, expected)}" +
                $"{Environment.NewLine}Actual:{Environment.NewLine}{result.Text}");
        }
    }
}
