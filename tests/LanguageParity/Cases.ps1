# Each script block runs in a fresh session. String entries hold source that the native parser must reject.
[ordered]@{
    'scope/private and script variables in nested functions' = {
        $script:value = 'outer'
        function Read-Child { "child=$value" }
        function Read-Parent { $private:value = 'parent'; Read-Child; "parent=$value" }
        Read-Parent
        "script=$script:value"
    }
    'scope/dot invocation updates the caller' = {
        $value = 'outer'
        & { $value = 'child'; $value }
        . { $value = 'shared' }
        $value
    }
    'binding/forwarded splat retains false and empty values' = {
        function Read-Options([string]$Text, [switch]$Enabled) { "[$Text]|$Enabled" }
        function Send-Options([string]$Text, [switch]$Enabled) { Read-Options @PSBoundParameters }
        $options = @{ Text = ''; Enabled = $false }
        Send-Options @options
    }
    'binding/disabled implicit positions preserve named arguments, explicit positions and remaining arguments' = {
        function Read-Fields {
            [CmdletBinding(PositionalBinding=$false)]
            param($Name, [Parameter(ValueFromRemainingArguments)][string[]]$Tail)
            "$Name/$($Tail -join ',')"
        }
        Read-Fields a b
        Read-Fields -Name header a b
        function Read-Column {
            [CmdletBinding(PositionalBinding=$false)]
            param([Parameter(ValueFromPipeline)]$Row, [Parameter(Position=2)]$Tag, [Parameter(ValueFromRemainingArguments)]$Tail)
            process { "$Row/$Tag/$($Tail -join ',')" }
        }
        'left','right' | Read-Column label x y
    }
    'binding/remaining arguments preserve tokens and nested collection boundaries' = {
        function Read-Options { param($Name, [Parameter(ValueFromRemainingArguments)][string[]]$Rest)
            "$Name/$($Rest -join '|')/$($args.Count)" }
        Read-Options site -Unknown:2 abc z
        Read-Options site ('a','b') c
        try { Read-Options -Name site -Rest explicit surplus } catch { $_.FullyQualifiedErrorId }
    }
    'binding/remaining arguments and pipeline records bind independently' = {
        function Read-Row {
            param([Parameter(ValueFromPipeline)]$Row, [Parameter(ValueFromRemainingArguments)][string[]]$Fields)
            process { "$Row/$($Fields -join ',')" }
        }
        'a','b' | Read-Row -Fields first,second
    }
    'operators/character range order and endpoint types' = {
        ('a'..'c') -join ','
        ('C'..'A') -join ','
        ('q'..'q')[0] -is [char]
        ('1'..'3')[0] -is [int]
    }
    'binding/switch identity across omitted, explicit false, and forwarded arguments' = {
        function Use-Flag([switch]$Flag) {
            "$($Flag.IsPresent)|$($Flag -is [switch])|$($Flag -is [bool])|$($PSBoundParameters.ContainsKey('Flag'))"
        }
        function Send-Flag([switch]$Flag) { Use-Flag @PSBoundParameters }
        Send-Flag
        Send-Flag -Flag
        Send-Flag -Flag:$false
    }
    'conversion/switch member, Boolean conversion, array assignment and serialization' = {
        $flags = [switch[]]@($true, $false)
        $flags[0] = $false
        $flags[0].ToBool()
        $flags -is [bool[]]
        $flags[0].GetType().FullName
        [switch]::Present -eq $true
        $flags[0] | ConvertTo-Json -Compress
        try { [switch]1 } catch { 'rejected' }
    }
    'conversion/typed assignment rounds and survives a failed conversion' = {
        [int]$value = 2.5
        $value
        try { $value = 'bad' } catch { 'caught' }
        $value
        $value -is [int]
    }
    'conversion/cast outside a parenthesized variable transforms the assignment result' = {
        function Set-LocalValues {
            $value = $null
            $result = ([int]($local:value) = '02')
            "$result/$($result.GetType().Name)/$($value.GetType().Name)"
            $value = 'word'
            $value
            [string]$text = '3'
            $result = ([int]($text) += 2)
            "$result/$($result.GetType().Name)/$($text.GetType().Name)"
        }
        Set-LocalValues
    }
    'conversion/uninitialized local and dynamically bound parenthesized targets' = {
        function Set-Reserved {
            $ErrorActionPreference = 'Ignore'
            [int]($value) = '2'
            "$?/$($Error[0].FullyQualifiedErrorId)"
            $value = 'after'; $value
        }
        function Set-Dynamic {
            . {}
            $result = ([int]($value) = '2')
            try { $value = 'word' } catch { 'retained' }
            "$result/$value/$($value.GetType().Name)"
        }
        Set-Reserved
        Set-Dynamic
    }
    'conversion/nested variable casts after a conditional assignment preserve the inner type' = {
        function Read-Conditional {
            if ($true) { $x = '3' }
            $v = ([int]([string]$x) += '02')
            "$v/$x/$($v.GetType().Name)/$($x.GetType().Name)"
        }
        Read-Conditional
    }
    'conversion/failed attribute transform on a parenthesized target resumes under Ignore' = {
        function Set-Invalid {
            $x = 1; $ErrorActionPreference = 'Ignore'
            [bool]($x) = 'bad'
            "$x/$($Error[0].FullyQualifiedErrorId)"
        }
        Set-Invalid
    }
    'collections/dictionary key and base member lookup' = {
        $map = @{ Count = 70; Keys = 'shadow' }
        $map.Count
        $map.psbase.Count
        $map.Keys
        ($map.psbase.Keys | Sort-Object) -join ','
    }
    'collections/ordered dictionary numeric keys and positions' = {
        $map = [ordered]@{ '0' = 'first'; '1' = 'second' }
        $map[0]
        $map['1']
        $map[1,0] -join ','
    }
    'members/collection enumeration through array-valued properties' = {
        $rows = @([pscustomobject]@{ Tags = @('one','two') }, [pscustomobject]@{ Tags = 'three' })
        $rows.Tags -join ','
        $rows.Count
    }
    'command expressions/parenthesized pipelines and captured shape' = {
        $empty = (Write-Output 1 | Where-Object { $_ -eq 2 })
        $single = (Write-Output 6 | ForEach-Object { $_ + 1 })
        $many = (Write-Output 6,7 | ForEach-Object { $_ + 1 })
        $null -eq $empty
        $single -is [int]
        $many -is [array]
        $many -join ','
    }
    'commands/mode switch for a literal parameter name and a signed value' = {
        Write-Output -- -NoEnumerate
        function Show-Type($v) { "$v|$($v -is [string])" }
        Show-Type -3
        Show-Type (-3)
    }
    'pipelines/property binding and lifecycle order' = {
        function Read-Label {
            param([Parameter(ValueFromPipelineByPropertyName)] [string]$Label)
            begin { 'start' }
            process { "row=$Label" }
            end { 'finish' }
        }
        @([pscustomobject]@{ Label = 'one' }, [pscustomobject]@{ Label = 'two' }) | Read-Label
    }
    'pipelines/early selection runs producer cleanup' = {
        function Send-Row {
            try { 'one'; 'two' } finally { $script:closed = $true }
        }
        $script:closed = $false
        Send-Row | Select-Object -First 1
        $script:closed
    }
    'streams/ordered warning and success with an intervening suppressed error' = {
        Write-Warning 'before'
        Write-Error 'hidden' 2>$null
        Write-Output 'after'
    }
    'streams/redirected error travels through the pipeline' = {
        Write-Error 'problem' 2>&1 | ForEach-Object { "saw: $_" }
    }
    'streams/nonterminating error and explicit error-to-success redirection' = {
        Write-Error 'visible'
        Write-Error 'redirected' 2>&1
        'completed'
    }
    'errors/typed catch with nested rethrow and finally' = {
        try {
            try { throw 'problem' }
            catch { throw }
            finally { 'inner cleanup' }
        } catch [System.Exception] {
            $_.Exception.Message
        } finally { 'outer cleanup' }
    }
    'operators/callback replacement with captured digits' = {
        'p2 p8' -replace '\d', { ([int]$_.Value + 1).ToString() }
    }
    'pipelines/newline before a pipe or fallback operator' = {
        'left','right'
        | ForEach-Object { "item=$_" }
        Write-Error 'hidden' 2>$null
        || Write-Output 'fallback'
    }
    'loops/foreach shares the current enumerator with the script' = {
        foreach ($n in 1..4) {
            "item=$n"
            if ($n -eq 1) { $null = $foreach.MoveNext(); "skipped=$($foreach.Current)" }
        }
    }
    'loops/labeled continue and break target the outer loop' = {
        :outer foreach ($row in 1..4) {
            foreach ($column in 1..3) {
                if ($row -eq 3) { break outer }
                if ($column -eq 2) { continue outer }
                "$row,$column"
            }
        }
        'done'
    }
    'parser/newline before double ampersand' = "Write-Output first`n&& Write-Output second"
    'parser/blank line before pipeline continuation' = "Write-Output first`n`n| Write-Output"
    'parser/value as a downstream pipeline element' = "Write-Output first | 42"
    'parser/unterminated double quoted string' = '"unfinished'
    'parser/missing parameter separator' = 'function Broken { param($left $right) }'
    'parser/type constraint on the current pipeline object in an unused function' = 'function Unused { [int]$_ = 2 }'
    'parser/innermost constraint on a local automatic variable' = '[object][int]$private:input = 1'
    'parser/void variable declaration' = '[void]$value = 1'
    'parser/matching and explicitly nonlocal automatic variable constraints' = {
        function Read-Values { [object[]]$args = 'a','b'; [int]$script:input = 4; $args.Count; $script:input }
        Read-Values
    }
    'operators/character comparisons preserve the left operand rules' = {
        (('a'..'c') -eq 'B') -join ','
        ('a'..'c') -contains 'b'
        $char = 'AB'[0]
        $char -lt 'B'
    }
}
