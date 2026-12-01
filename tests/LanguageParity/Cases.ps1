# Each case runs in a fresh session. Strings must fail to parse. A 'terminates' block must start and then abort.
[ordered]@{
    'scope/top-level local and script qualifiers refer to the runspace root' = {
        $value = 1
        "$value/$local:value/$script:value/$global:value/$private:value"
        $local:value = 2
        "$value/$local:value/$script:value/$global:value"
    }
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
    'binding/ambiguous positions reject the call before its body runs' = {
        function Read-Column {
            param([Parameter(Position=0)]$Left, [Parameter(Position=0)]$Right)
            "body/$Left/$Right"
        }
        try { Read-Column x } catch { $_.FullyQualifiedErrorId }
        Read-Column -Left x -Right y
    }
    'binding/invalid advanced arguments retain their command error IDs' = {
        function Read-Quantity { [CmdletBinding()] param([int]$Quantity) $Quantity }
        $options = @{Quantity='oops'}
        try { Read-Quantity @options } catch { $_.FullyQualifiedErrorId }
        try { Read-Quantity -Quantity oops } catch { $_.FullyQualifiedErrorId }
        try { Read-Quantity oops } catch { $_.FullyQualifiedErrorId }
        Read-Quantity '12'
    }
    'binding/a failed call resumes at the next statement under SilentlyContinue' = {
        $ErrorActionPreference = 'SilentlyContinue'
        function Read-Quantity { [CmdletBinding()] param([int]$Quantity) "body/$Quantity" }
        Read-Quantity -Quantity oops
        "resumed/$?/$($Error[0].FullyQualifiedErrorId)"
    }
    'binding/visible conversion errors retain their position between success records' = {
        function Read-Quantity { [CmdletBinding()] param([int]$Quantity) $Quantity }
        'before'
        Read-Quantity -Quantity oops
        "after/$?"
    }
    'binding/naming one positional candidate allows the other to bind' = {
        function Read-Cell {
            param([Parameter(Position=0)][int]$Index, [Parameter(Position=0)][string]$Name, [Parameter(Position=1)]$Value)
            "$Index/$Name/$Value"
        }
        Read-Cell
        Read-Cell -Value content
        Read-Cell -Index 3 title -Value content
        try { Read-Cell -Index oops title } catch { $_.FullyQualifiedErrorId }
    }
    'binding/common action preferences convert before the advanced function runs' = {
        function Read-Preference {
            [CmdletBinding()] param()
            "$ErrorActionPreference/$WarningPreference"
        }
        Read-Preference -EA sil -wa '1'
        $options = @{wa='S'}
        try { Read-Preference @options } catch { $_.FullyQualifiedErrorId }
        try { Read-Preference -EA bogus } catch { $_.FullyQualifiedErrorId }
        try { Read-Preference -InformationAction Suspend } catch { $_.FullyQualifiedErrorId }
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
    'collections/dictionary slices keep missing positions and collection member lookup ignores case' = {
        $map = @{A=1; B=2}
        ($map['b','missing','a'] | ForEach-Object { if ($null -eq $_) { 'null' } else { $_ } }) -join ','
        $rows = @(@{Name='first'}, @{Name='second'})
        $rows.nAmE -join '|'
    }
    'collections/computed literal keys retain the partial dictionary on failure' = {
        $key = 'a'
        $saved = 'prior'
        try { $saved = [ordered]@{A=1; $key=2} } catch {
            "$($_.FullyQualifiedErrorId)/$($_.TargetObject.Count)/$($_.TargetObject['A'])"
        }
        $ErrorActionPreference = 'SilentlyContinue'
        $key = $null
        $saved = @{$key=2}
        "$saved/$?/$($Error[0].FullyQualifiedErrorId)"
    }
    'members/custom-object writes update existing properties and reject undeclared ones' = {
        $row = [pscustomobject]@{Name='first'}
        $row.nAmE = 'edited'
        $ErrorActionPreference = 'SilentlyContinue'
        $row.Missing = 3
        "$?/$($row.Name)/$($row.Missing)/$($Error[0].FullyQualifiedErrorId)"
        try { $row.Missing = 4 } catch [System.Management.Automation.SetValueException] { $_.Exception.Message }
        $map = @{}
        $map.Missing = 3
        $map.Missing
    }
    'scope/read-only automatic variables retain their value on assignment failure' = {
        $ErrorActionPreference = 'SilentlyContinue'
        $TRUE = 4
        "$?/$true/$($Error[0].FullyQualifiedErrorId)/$($Error[0].TargetObject)"
        try { $? = 2 } catch [System.Management.Automation.SessionStateUnauthorizedAccessException] { $_.Exception.Message }
    }
    'binding/explicit names override splats and pipeline properties can match aliases' = {
        function Format-Row($Name,$Kind) { "$Name/$Kind" }
        $options = @{Name='from-splat'; Kind='row'}
        Format-Row @options -Name explicit
        function Read-Label {
            param([Parameter(ValueFromPipelineByPropertyName)][Alias('n')][string]$Name)
            process { "label=$Name" }
        }
        [pscustomobject]@{n='ok'} | Read-Label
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
    'commands/resolution evaluates arguments and reports the missing name before the pipeline starts' = {
        $PSModuleAutoLoadingPreference = 'None'
        $ErrorActionPreference = 'SilentlyContinue'
        $script:count = 0
        function Send-Row { $script:count += 10; 'row' }
        Send-Row | Invoke-MissingPSWasmSample $($script:count += 1)
        "$?/$script:count/$($Error[0].FullyQualifiedErrorId)/$($Error[0].TargetObject)"
        try { & 'Invoke-MissingPSWasmSample' } catch [System.Management.Automation.CommandNotFoundException] { 'caught' }
    }
    'commands/null and empty call targets fail the statement' = {
        $ErrorActionPreference = 'SilentlyContinue'
        & $null
        "$?/$($Error[0].FullyQualifiedErrorId)"
        try { & '' } catch { $_.Exception.Message }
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
    'pipelines/a failed record obeys the command preference and the next record still binds' = {
        function Read-Value {
            param([Parameter(ValueFromPipelineByPropertyName)][int]$Num)
            process { "row=$Num" }
        }
        [pscustomobject]@{Num='bad'},[pscustomobject]@{Num='8'} | Read-Value -ErrorAction SilentlyContinue
        $Error[0].FullyQualifiedErrorId
        $Error[0].TargetObject.Num
        try { [pscustomobject]@{Num='bad'} | Read-Value -ErrorAction Stop } catch { 'caught' }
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
    'streams/only visible information records appear alongside success output' = {
        'before'
        Write-Information 'hidden'
        Write-Information 'shown' -InformationAction Continue
        Write-Information 'ignored' -InformationAction Ignore
        'after'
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
    'errors/division by zero records the error and resumes under SilentlyContinue' = {
        $ErrorActionPreference = 'SilentlyContinue'
        1/0
        "continued/$?/$($Error[0].FullyQualifiedErrorId)"
    }
    'errors/default preference preserves output around a failed assignment' = {
        $value = 9
        'before'
        $value = 1/0
        "after/$value"
    }
    'errors/division by zero remains catchable and runs finally' = {
        try { 1/0; 'unreachable' } catch [System.DivideByZeroException] {
            "caught/$($_.FullyQualifiedErrorId)"
        } finally { 'cleanup' }
    }
    'errors/Ignore retains an arithmetic error and allows pipeline fallback' = {
        $ErrorActionPreference = 'Ignore'
        1/0 || 'fallback'
        "after/$?/$($Error.Count)/$($Error[0].FullyQualifiedErrorId)"
    }
    'errors/numeric types retain the appropriate arithmetic diagnostic and prior assignment' = {
        $ErrorActionPreference = 'Ignore'
        $number = 4
        $number %= 0
        "$?/$number/$($Error[0].FullyQualifiedErrorId)"
        1n % 0n
        "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
        79228162514264337593543950335d + 1
        "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
    }
    'errors/cast and method failures preserve prior state under SilentlyContinue' = {
        $ErrorActionPreference = 'SilentlyContinue'
        $value = 'saved'
        $value = [int]'bad'
        "$value/$?/$($Error[0].FullyQualifiedErrorId)"
        $null.ToString()
        "continued/$?/$($Error[0].FullyQualifiedErrorId)"
    }
    'errors/collection operations and typed element conversions report their native error IDs' = {
        $ErrorActionPreference = 'Ignore'
        foreach ($op in { @(1) * -1 }, { @{A=1} + @{a=2} }, { [int[]]@(1,'bad') }, { [datetime]$null }) {
            try { & $op } catch { $_.FullyQualifiedErrorId }
        }
        try { [byte]256 } catch [System.InvalidCastException] { $_.FullyQualifiedErrorId }
    }
    'errors/failed array and list writes leave the collection available to the next statement' = {
        $ErrorActionPreference = 'SilentlyContinue'
        $array = @(1,2)
        $array[5] = 8
        "$?/$($Error[0].FullyQualifiedErrorId)/$($array -join ',')"
        $list = [System.Collections.Generic.List[int]]@(1,2)
        $list[-3] = 8
        "$?/$($Error[0].FullyQualifiedErrorId)/$($list -join ',')"
    }
    'errors/invalid indexes and string method arguments terminate the current statement' = {
        $ErrorActionPreference = 'SilentlyContinue'
        $null[0]
        "$?/$($Error[0].FullyQualifiedErrorId)"
        $a = @(1,2)
        $a['bad'] = 3
        "$?/$($Error[0].FullyQualifiedErrorId)/$($a -join ',')"
        'ab'.Substring(9)
        "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
    }
    'operators/malformed regex and invalid comparison operands leave later statements reachable' = {
        $ErrorActionPreference = 'SilentlyContinue'
        'row' -match '['
        "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
        'row' -replace '[','x'
        "$?/$($Error[0].FullyQualifiedErrorId)"
        'row' -split '['
        "$?/$($Error[0].FullyQualifiedErrorId)"
        10 -lt 'ten'
        "$?/$($Error[0].FullyQualifiedErrorId)"
    }
    'operators/invalid wildcard and format placeholders preserve the previous assignment' = {
        $ErrorActionPreference = 'SilentlyContinue'
        $label = 'saved'
        $label = 'row' -like '['
        "$?/$label/$($Error[0].FullyQualifiedErrorId)"
        $label = '{1}' -f 'row'
        "$?/$label/$($Error[0].FullyQualifiedErrorId)"
        try { 'row' -clike '[z-a]' } catch [System.Management.Automation.WildcardPatternException] {
            $_.Exception.Message
        }
        try { '{' -f 'row' } catch { $_.FullyQualifiedErrorId }
    }
    'control flow/malformed switch patterns end the switch before its default clause' = {
        $ErrorActionPreference = 'SilentlyContinue'
        switch -Regex ('one','two') { '[' { 'matched' } default { 'default' } }
        "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
        switch -Wildcard ('one','two') { '[' { 'matched' } default { 'default' } }
        "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
    }
    'binding/mandatory parameters validate supplied empty values before entering the function' = {
        function Read-Field { param([Parameter(Mandatory)][string]$Name) "field=$Name" }
        function Read-Rows { param([Parameter(Mandatory)][object[]]$Rows) "rows=$($Rows.Count)" }
        function Read-Label { param([Parameter(Mandatory)][AllowEmptyString()][string]$Name) "label=$Name" }
        $blank = @{Name=''}
        try { Read-Field @blank } catch { $_.FullyQualifiedErrorId }
        try { Read-Field } catch { $_.FullyQualifiedErrorId }
        try { Read-Rows -Rows @() } catch { $_.FullyQualifiedErrorId }
        Read-Label -Name ''
        Read-Field -Name row
    }
    'binding/static parameter sets select a default and reject conflicting arguments' = {
        function Read-Field {
            [CmdletBinding(DefaultParameterSetName='ById')]
            param([Parameter(ParameterSetName='ById', Position=0)][int]$Id,
                  [Parameter(ParameterSetName='ByName')][Alias('Title')][string]$Name)
            "$($PSCmdlet.ParameterSetName)/$Id/$Name"
        }
        Read-Field
        Read-Field 42
        $lookup = @{ Title='row' }
        Read-Field @lookup
        try { Read-Field -Name row -Id 3 } catch { $_.FullyQualifiedErrorId }
    }
    'pipelines/property binding selects the parameter set for each input record' = {
        function Select-Row {
            [CmdletBinding()]
            param([Parameter(Mandatory,ValueFromPipelineByPropertyName,ParameterSetName='ById')][int]$Id,
                  [Parameter(Mandatory,ValueFromPipelineByPropertyName,ParameterSetName='ByName')][string]$Name)
            begin { "begin/$($PSCmdlet.ParameterSetName)" }
            process { "$($PSCmdlet.ParameterSetName)/$Id/$Name" }
            end { "end/$($PSCmdlet.ParameterSetName)" }
        }
        [pscustomobject]@{Id=4},[pscustomobject]@{Name='row'} | Select-Row
    }
    'conversion/invalid date words and nonfinite BigInteger conversions retain diagnostic detail' = {
        $ErrorActionPreference = 'Ignore'
        [datetime]'12/foo/2020'
        "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
        [bigint]([double]0/0)
        "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
        1n + ([double]-1/0)
        "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
    }
    'streams/host separators and piped records retain their boundaries' = {
        Write-Host -Separator '|' 3,4
        Write-Host (@(1,2),@(),@(3,$null,4)) -Separator ':'
        Write-Host -Object (1,2) -Separator $null
        1,2 | Write-Host -Separator ','
    }
    'streams/null information data remains distinguishable from an empty string' = {
        Write-Information $null -InformationAction Continue -InformationVariable iv
        $record = Write-Information $null 6>&1
        "$($null -eq $iv[0].MessageData)/$($null -eq $record.MessageData)/$([string]$record)"
        Write-Information '' -InformationAction Continue
    }
    'errors/Stop terminates the invocation after division by zero' = @{ terminates = {
        $ErrorActionPreference = 'Stop'
        1/0
    }}
    'errors/Stop terminates the invocation after a parameter conversion failure' = @{ terminates = {
        $ErrorActionPreference = 'Stop'
        function Read-Quantity { [CmdletBinding()] param([int]$Quantity) $Quantity }
        Read-Quantity -Quantity oops
    }}
    'operators/callback replacement with captured digits' = {
        'p2 p8' -replace '\d', { ([int]$_.Value + 1).ToString() }
    }
    'interop/encode a UTF-8 label and recover the bytes from a web payload' = {
        $label = 'café'
        $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($label))
        $encoded
        [Convert]::FromBase64String($encoded) -join ','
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
