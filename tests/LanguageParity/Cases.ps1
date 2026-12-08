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
    'range/advanced parameters accept endpoints and reject invalid named and splatted input' = {
        function Get-Score {
            [CmdletBinding()] param([ValidateRange(0,100)][int]$Score)
            "body/$Score"
        }
        Get-Score 0
        Get-Score -Score 100
        $options = @{Score='75'}
        Get-Score @options
        $options.Score = 101
        try { Get-Score @options } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { Get-Score -Score -1 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { Get-Score high } catch { $_.FullyQualifiedErrorId }
    }
    'range/basic parameters validate explicit values and leave default values alone' = {
        function Get-Score([ValidateRange(0,100)][int]$Score=101) { "body/$Score" }
        Get-Score
        try { Get-Score 101 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        Get-Score 25
    }
    'range/whole pipeline records produce ordered validation errors and resume' = {
        function Get-Score {
            param([Parameter(ValueFromPipeline)][ValidateRange(0,100)][int]$Score)
            process { "body/$Score" }
        }
        0,101,'75' | Get-Score
        $Error[0].FullyQualifiedErrorId
    }
    'range/pipeline properties validate after conversion and skip the invalid record' = {
        function Get-Score {
            param([Parameter(ValueFromPipelineByPropertyName)][ValidateRange(0,100)][int]$Score)
            process { "body/$Score" }
        }
        @([pscustomobject]@{Score='25'}, [pscustomobject]@{Score=-1}, [pscustomobject]@{Score=100}) | Get-Score
        $Error[0].FullyQualifiedErrorId
    }
    'range/array elements validate individually and empty arrays pass' = {
        function Read-Scores([ValidateRange(1,3)][int[]]$Scores) { "body/$($Scores -join ',')" }
        Read-Scores 1,3
        Read-Scores @()
        try { Read-Scores 1,7,0 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
    }
    'range/integer bounds use integer conversion even for a double parameter' = {
        function Read-Rounded([ValidateRange(0,10)][double]$Number) { $Number }
        function Read-Reordered([double][ValidateRange(0,10)]$Number) { $Number }
        Read-Rounded '10.5'
        Read-Reordered '10.5'
        try { Read-Rounded 10.6 } catch { $_.Exception.Message }
        try { Read-Reordered 10.6 } catch { $_.Exception.Message }
    }
    'range/mixed numeric bounds and large integers keep their precision' = {
        function Read-Mixed([ValidateRange(-2,2.5)][double]$Number) { $Number }
        function Read-Large([ValidateRange(9007199254740992L,9007199254740993L)][long]$Number) { $Number }
        Read-Mixed 2.5
        try { Read-Mixed -2.1 } catch { $_.Exception.Message }
        Read-Large 9007199254740993L
        try { Read-Large 9007199254740994L } catch { $_.Exception.Message }
    }
    'range/named range kinds distinguish strict and inclusive zero bounds' = {
        function Read-Positive([ValidateRange('Positive')][double]$Number) { $Number }
        function Read-NonNegative([ValidateRange('NonNegative')][int]$Number) { $Number }
        function Read-Negative([ValidateRange('Negative')][int]$Number) { $Number }
        function Read-NonPositive([ValidateRange('NonPositive')][int]$Number) { $Number }
        Read-Positive 0.5
        Read-NonNegative 0
        Read-Negative -1
        Read-NonPositive 0
        try { Read-Positive 0 } catch { $_.Exception.Message }
        try { Read-NonNegative -1 } catch { $_.Exception.Message }
        try { Read-Negative 0 } catch { $_.Exception.Message }
        try { Read-NonPositive 1 } catch { $_.Exception.Message }
    }
    'range/multiple validators report the first failure in binding order' = {
        function Read-RangeFirst([ValidateSet(2,3)][ValidateRange(1,3)][int]$N) { $N }
        function Read-SetFirst([ValidateRange(1,3)][ValidateSet(2,3)][int]$N) { $N }
        try { Read-RangeFirst 8 } catch { $_.Exception.Message }
        try { Read-SetFirst 8 } catch { $_.Exception.Message }
    }
    'range/null input and null collection elements reject the call' = {
        function Read-Value([ValidateRange(0,2)]$Value) { 'body' }
        try { Read-Value $null } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { Read-Value @(1,$null) } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
    }
    'range/invalid metadata is reported when the function is called' = {
        function Read-Reversed([ValidateRange(100,0)][int]$N) { 'body' }
        function Read-Empty([ValidateRange()][int]$N) { 'body' }
        function Read-Three([ValidateRange(1,2,3)][int]$N) { 'body' }
        function Read-Kind([ValidateRange('Unknown')][int]$N) { 'body' }
        'declared'
        try { Read-Reversed 1 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { Read-Empty 1 } catch { $_.FullyQualifiedErrorId }
        try { Read-Three 1 } catch { $_.FullyQualifiedErrorId }
        try { Read-Kind 1 } catch { $_.FullyQualifiedErrorId }
    }
    'range/bounds accept constant expressions and allowlisted numeric constants' = {
        function Read-Small([ValidateRange(- 1,1+3)]$N) { $N }
        function Read-Max([ValidateRange([int]0,[int]::MaxValue)][long]$N) { $N }
        function Read-Kind([ValidateRange([System.Management.Automation.ValidateRangeKind]::Positive)][int]$N) { $N }
        Read-Small -1
        Read-Small 4
        try { Read-Small 5 } catch { $_.FullyQualifiedErrorId }
        Read-Max 2147483647
        try { Read-Kind 0 } catch { $_.FullyQualifiedErrorId }
        Read-Kind 1
    }
    'range/invalid constructor properties and null constructor arguments are deferred' = {
        function Read-Property([ValidateRange(1,2,Missing=$true)]$N) { $N }
        function Read-Null([ValidateRange($null)]$N) { $N }
        'declared'
        try { Read-Property 1 } catch { $_.FullyQualifiedErrorId }
        try { Read-Null 1 } catch { $_.FullyQualifiedErrorId }
    }
    'range/qualified attribute names and suffixed names enforce the same bounds' = {
        function Read-Count([System.Management.Automation.ValidateRangeAttribute(1,2)]$N) { $N }
        try { Read-Count 3 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        Read-Count 1
    }
    'range/basic and advanced parameter variables retain validation locally' = {
        function Read-Basic([ValidateRange(1,4)][int]$N=3) {
            try { $N = 5 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
            $N
        }
        function Read-Advanced {
            [CmdletBinding()] param([ValidateRange(1,4)][int]$N)
            try { $N = 5 } catch { $_.FullyQualifiedErrorId }
            $N
        }
        Read-Basic
        Read-Basic 2
        Read-Advanced 4
    }
    'range/parameter reassignment distinguishes named and pipeline-bound values' = {
        function Read-Value {
            param([Parameter(ValueFromPipeline)][ValidateRange(1,4)][int]$N)
            process {
                try { $N = 7 } catch { $_.FullyQualifiedErrorId }
                $N
            }
        }
        Read-Value -N 2
        2,3 | Read-Value
    }
    'validation/explicit case-sensitive patterns and sets preserve the matching rule' = {
        function Read-Pattern([ValidatePattern('^OK$',Options='None')][string]$Label) { $Label }
        function Read-Choice([ValidateSet('Left','Right',IgnoreCase=$false)][string]$Label) { $Label }
        try { Read-Pattern 'ok' } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        Read-Pattern 'OK'
        try { Read-Choice 'left' } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        Read-Choice 'Left'
    }
    'validation/length checks each converted string and accepts both endpoints' = {
        function Read-Labels([ValidateLength(2,4)][string[]]$Labels) { "body/$($Labels -join ',')" }
        Read-Labels 12,'four'
        try { Read-Labels 'OK','x' } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { Read-Labels 'extra' } catch { $_.Exception.Message }
        function Read-Raw([ValidateLength(2,4)]$Value) { 'body' }
        try { Read-Raw 42 } catch { $_.Exception.Message }
    }
    'validation/count checks the entire collection and uses exact-count diagnostics' = {
        function Read-Pair([ValidateCount(2,2)][int[]]$Items) { $Items -join ',' }
        Read-Pair 1,2
        try { Read-Pair 1 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { Read-Pair 1,2,3 } catch { $_.Exception.Message }
        function Read-Many([ValidateCount(0,2)]$Items) { 'body' }
        Read-Many $null
        Read-Many @{one=1; two=2}
        try { Read-Many 'abc' } catch { $_.Exception.Message }
        try { Read-Many 3 } catch { $_.Exception.Message }
    }
    'validation/patterns match each item case-insensitively and format custom messages' = {
        function Read-Codes([ValidatePattern('^A[0-9]+$')][string[]]$Codes) { $Codes -join ',' }
        Read-Codes 'a1','A2'
        try { Read-Codes 'a1','B3' } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        function Read-Digits([ValidatePattern('^[0-9]+$',ErrorMessage='Expected {1}, got {0}')]$Code) { $Code }
        Read-Digits 42
        try { Read-Digits 'bad' } catch { $_.Exception.Message }
    }
    'validation/null checks distinguish null values from empty strings and collections' = {
        function Read-Value([ValidateNotNull()]$Value) { 'body' }
        Read-Value ''
        Read-Value @()
        try { Read-Value $null } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { Read-Value @(1,$null) } catch { $_.Exception.Message }
    }
    'validation/nonempty checks distinguish strings, maps, and individual collection elements' = {
        function Read-Value([ValidateNotNullOrEmpty()]$Value) { 'body' }
        Read-Value ' '
        Read-Value @{Name=''}
        try { Read-Value $null } catch { $_.Exception.Message }
        try { Read-Value '' } catch { $_.Exception.Message }
        try { Read-Value @{} } catch { $_.Exception.Message }
        try { Read-Value @() } catch { $_.Exception.Message }
        try { Read-Value @('ok','') } catch { $_.Exception.Message }
    }
    'validation/whitespace checks scalar and array elements' = {
        function Read-Label([ValidateNotNullOrWhiteSpace()]$Value) { 'body' }
        Read-Label ' ok '
        try { Read-Label $null } catch { $_.Exception.Message }
        try { Read-Label '' } catch { $_.Exception.Message }
        try { Read-Label "`t" } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { Read-Label @('ok','  ') } catch { $_.Exception.Message }
    }
    'validation/mixed validators bind defaults, splats and property input' = {
        function Read-Label {
            param([Parameter(ValueFromPipelineByPropertyName)][ValidatePattern('^[a-z]+$')][ValidateLength(2,4)][string]$Label='?')
            process { "body/$Label" }
        }
        Read-Label
        $values = @{Label='1'}
        try { Read-Label @values } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        @([pscustomobject]@{Label='ok'}, [pscustomobject]@{Label='12'}, [pscustomobject]@{Label='fine'}) | Read-Label
        $Error[0].FullyQualifiedErrorId
    }
    'validation/malformed lengths, counts and patterns report their native failure phase' = {
        function Read-Length([ValidateLength(4,2)]$Value) { 'body' }
        function Read-Count([ValidateCount(-1,2)]$Value) { 'body' }
        function Read-Pattern([ValidatePattern('[')]$Value) { 'body' }
        function Read-Null([ValidateNotNull(1)]$Value) { 'body' }
        'declared'
        try { Read-Length 'abc' } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { Read-Count 1 } catch { $_.FullyQualifiedErrorId }
        try { Read-Pattern 'a' } catch { $_.FullyQualifiedErrorId }
        try { Read-Null 'a' } catch { $_.FullyQualifiedErrorId }
    }
    'range/numeric validation converts scalar bases and reports the native object or dictionary type' = {
        function Read-Count([ValidateRange(0,5)]$Item) { "body/$Item" }
        $custom = [pscustomobject]@{N=3}
        foreach ($value in @([psobject]'3',[pscustomobject]2,[pscustomobject]'9',$custom,@{N=3},[ordered]@{N=3},@(2,$custom))) {
            try { Read-Count $value } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        }
        try { Read-Count ([System.Management.Automation.PSCustomObject]$custom) } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
    }
    'validation/ValidateScript binds converted values by name position and splat and bypasses defaults' = {
        $global:Checks = 0
        function Get-Score {
            [CmdletBinding()]param([ValidateScript({ $global:Checks++; $_ -ge 1 },ErrorMessage='Score {0} is too small')][int]$Score=0)
            "body/$Score"
        }
        Get-Score
        Get-Score -Score '2'
        Get-Score 3
        $options = @{Score=0}
        try { Get-Score @options } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        $Checks
    }
    'validation/ValidateScript checks each array element until the first rejection' = {
        $global:Visited = ''
        function Read-Scores([ValidateScript({ $global:Visited += "[$_]"; $_ -gt 0 })][int[]]$Scores) { $Scores -join ',' }
        Read-Scores @()
        Read-Scores '1','2'
        try { Read-Scores 3,0,4 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        $Visited
    }
    'validation/ValidateScript rejects null before calling the predicate' = {
        $global:Calls = 0
        function Read-Value([ValidateScript({ $global:Calls++; $true })]$Value) { 'body' }
        foreach ($value in $null,@(1,$null)) {
            try { Read-Value -Value $value } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        }
        $Calls
    }
    'validation/ValidateScript invokes a scoped predicate with caller variables and mapped current item' = {
        $localText = 'caller'
        $minScore = 4
        $global:Observed = ''
        function Read-Score([ValidateScript({
            $global:Observed = "$PSItem/$($_)/$($args.Count)/$localText"
            $localText = 'predicate'
            $_ -ge $minScore
        })]$Number) { "body/$Number/$localText" }
        Read-Score 5
        $Observed
        $localText
    }
    'validation/ValidateScript applies native truth conversion to the captured success output' = {
        function Test-Empty([ValidateScript({ return @() },ErrorMessage='no result for {0}')]$N) { 'empty body' }
        function Test-Many([ValidateScript({ $false; $false })]$N) { 'many body' }
        function Test-Pipeline([ValidateScript({ $_ | Where-Object { $_ -ge 2 } },ErrorMessage='missing {0}')]$N) { "pipeline/$N" }
        try { Test-Empty 1 } catch { $_.Exception.Message }
        Test-Many 1
        Test-Pipeline 2
        try { Test-Pipeline 1 } catch { $_.Exception.Message }
    }
    'validation/ValidateScript keeps warning and error streams separate from the predicate output' = {
        function Test-Input([ValidateScript({ Write-Warning "checking $_"; Write-Error "warning sign" -ErrorAction Continue; $true })]$N) { "body/$N" }
        Test-Input 3
    }
    'validation/ValidateScript preserves thrown messages and the reported predicate in custom errors' = {
        function Read-Thrown([ValidateScript({ throw 'failed in validator' })]$N) { 'body' }
        function Read-Custom([ValidateScript({ $_ -gt 0 },ErrorMessage='Value {0} failed {1}')]$N) { 'body' }
        try { Read-Thrown 1 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { Read-Custom 0 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
    }
    'validation/ValidateScript pipeline binding rejects a record and resumes on the next one' = {
        $global:Calls = 0
        function Read-Score {
            param([Parameter(ValueFromPipelineByPropertyName)][ValidateScript({ $global:Calls++; $_ -gt 0 },ErrorMessage='Bad score {0}')][int]$Score)
            process { "row/$Score"; $Score = 0 }
        }
        @([pscustomobject]@{Score='3'},[pscustomobject]@{Score=0},[pscustomobject]@{Score='2'}) | Read-Score
        $Error[0].FullyQualifiedErrorId
        $Calls
    }
    'validation/ValidateScript retains function parameter constraints for subsequent writes' = {
        $global:Calls = 0
        function Read-Score([ValidateScript({ $global:Calls++; $_ -gt 0 })][int]$N) {
            try { $N = -1 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
            $N
            $N = '7'
            $N
        }
        Read-Score 3
        $Calls
    }
    'validation/ValidateScript declarations run on initial and subsequent variable writes' = {
        $global:Visited = ''
        [ValidateScript({ $global:Visited += "[$_]"; $_ -ge 0 })][int]$Score = '2'
        try { $Score = -1 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        $Score
        $Score = '4'
        $Score
        try { [ValidateScript({ $_ -lt 0 })][int]$Score = 5 } catch { $_.FullyQualifiedErrorId }
        try { $Score = -1 } catch { $_.FullyQualifiedErrorId }
        $Score
        $Visited
    }
    'validation/ValidateScript callback defaults and retained writes honor caller scope' = {
        $global:Visited = ''
        $Existing = 'old'
        1 | ForEach-Object {
            param([ValidateScript({ $global:Visited += "[$_]"; $_ -gt 0 })][int]$Existing=2)
            try { $Existing = 0 } catch { $_.FullyQualifiedErrorId }
            $Existing = 3
        }
        "caller/$Existing/$Visited"
        $global:Visited = ''
        1 | ForEach-Object {
            param([ValidateScript({ $global:Visited += "[$_]"; $_ -gt 0 })][int]$Fresh=2)
            $Fresh = 3
        }
        "fresh/$Fresh/$Visited"
    }
    'validation/ValidateScript rejected callback defaults preserve the value at the failed binding stage' = {
        $Existing = 'old'
        $global:Visits = 0
        try { 1 | ForEach-Object { param([ValidateScript({ $global:Visits++; $false })][int]$Existing=2); 'body' } }
        catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        "first/$Existing/$Visits"
        $Existing = 'old'
        $global:Visits = 0
        try { 1 | ForEach-Object { param([ValidateScript({ $global:Visits++; $Visits -lt 2 })][int]$Existing=2); 'body' } }
        catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        "second/$Existing/$Visits"
        $global:Visits = 0
        try { 1 | ForEach-Object { param([ValidateScript({ $global:Visits++; $false })][int]$Fresh=2); 'body' } }
        catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        "fresh/$Fresh/$Visits"
        @(Get-Variable -Name 'Fresh*').Count
    }
    'validation/ValidateScript invalid attribute construction is deferred until invocation' = {
        function Read-Empty([ValidateScript()]$N) { 'body' }
        function Read-WrongType([ValidateScript('$_ -gt 0')]$N) { 'body' }
        function Read-Two([ValidateScript({$true},{$false})]$N) { 'body' }
        function Read-Option([ValidateScript({$true},Other=1)]$N) { 'body' }
        'declared'
        try { Read-Empty 1 } catch { $_.FullyQualifiedErrorId }
        try { Read-WrongType 1 } catch { $_.FullyQualifiedErrorId }
        try { Read-Two 1 } catch { $_.FullyQualifiedErrorId }
        try { Read-Option 1 } catch { $_.FullyQualifiedErrorId }
    }
    'validation/custom object arguments in default and formatted validation messages' = {
        function Read-Plain([ValidateScript({ $false })]$Value) { 'body' }
        function Read-Script([ValidateScript({ $false },ErrorMessage='Invalid [{0:N2}]')]$Value) { 'body' }
        function Read-InvalidFormat([ValidateScript({ $false },ErrorMessage='Invalid [{0:Q}]')]$Value) { 'body' }
        function Read-Set([ValidateSet('ok',ErrorMessage='Invalid [{0:N2}]')]$Value) { 'body' }
        function Read-Pattern([ValidatePattern('^ok',ErrorMessage='Invalid [{0:N2}]')]$Value) { 'body' }
        $record = [pscustomobject]@{ Score=2; Values=1,2; Nested=[pscustomobject]@{ Id=3 }; Empty=$null }
        foreach ($command in 'Read-Plain','Read-Script','Read-Set','Read-Pattern') {
            try { & $command $record } catch { $_.Exception.Message }
        }
        try { Read-Script ([pscustomobject]@{}) } catch { $_.Exception.Message }
        try { Read-Script 2 } catch { $_.Exception.Message }
        try { Read-InvalidFormat $record } catch { $_.Exception.Message }
        try { [ValidateScript({ $false })]$Data = $record } catch { $_.Exception.Message }
    }
    'validation/custom message format failures retain their FormatException' = {
        function Test-Set([ValidateSet('yes',ErrorMessage='bad {2}')]$Text) { $Text }
        function Test-Pattern([ValidatePattern('^y',ErrorMessage='bad {2}')]$Text) { $Text }
        function Test-Script([ValidateScript({$false},ErrorMessage='bad {2}')]$Text) { $Text }
        foreach ($command in 'Test-Set','Test-Pattern','Test-Script') {
            try { & $command 'no' }
            catch [FormatException] { $_.FullyQualifiedErrorId; $_.Exception.Message }
            catch { 'unexpected handler' }
        }
    }
    'validation/failed range binding can be caught by its nested validation exception type' = {
        function Read-Score([ValidateRange(0,1)][int]$N) { 'body' }
        try { Read-Score 2 } catch [System.Management.Automation.ValidationMetadataException] {
            $_.Exception.GetType().Name; $_.Exception.Message
            $Error[0].Exception.InnerException.GetType().FullName
            $Error[0].CategoryInfo.Reason
        } catch { 'unexpected handler' }
    }
    'validation/pipeline failures retain the target record and skip only the invalid input' = {
        function Read-Score {
            param([Parameter(ValueFromPipeline)][ValidateRange(0,100)][int]$Score)
            process { "accepted $Score" }
        }
        2,101,75 | Read-Score -ErrorAction SilentlyContinue
        $failure = $Error[0]
        $failure.FullyQualifiedErrorId
        $failure.TargetObject
        $failure.CategoryInfo.Category
        $failure.CategoryInfo.Reason
        $failure.Exception.InnerException.Message
    }
    'variables/validated declarations retain constraints and failed writes preserve the previous value' = {
        [ValidateRange(0,10)][int]$Score = '5'
        try { $Score = 11 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        $Score
        $Score += 2
        $Score
        try { [ValidateRange(20,30)][int]$Score = 0 } catch { $_.FullyQualifiedErrorId }
        try { $Score = 12 } catch { $_.FullyQualifiedErrorId }
        $Score
        [int]$Score = 15
        $Score
    }
    'variables/initial declaration applies attributes in order and later writes transform before validation' = {
        try { [string][ValidateLength(1,3)]$Code = 42 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        $null -eq $Code
        [string][ValidateLength(1,3)]$Code = 'abc'
        $Code = 42
        "$Code/$($Code.GetType().Name)"
        [ValidateLength(1,3)][string]$Label = 42
        "$Label/$($Label.GetType().Name)"
        try { $Label = 'longer' } catch { $_.FullyQualifiedErrorId }
        $Label
    }
    'variables/validators on reads preserve values and invalid metadata is raised on assignment' = {
        $code = 'A7'
        [ValidatePattern('^Q')][string]$code
        [ValidatePattern('^A[0-9]$')]$code = 'A3'
        try { $code = 'B2' } catch { $_.FullyQualifiedErrorId }
        $code
        try { [ValidateNotNullOrEmpty()][string]$empty = '' } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        $null -eq $empty
        try { [ValidateRange(4,2)]$badRange = 3 } catch { $_.FullyQualifiedErrorId }
        $null -eq $badRange
    }
    'variables/failed type transformations retain validation state and the original input text' = {
        try { [ValidateRange(0,4)][int]$First = 'bad' } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        $null -eq $First
        [ValidateRange(0,4)][int]$Second = 2
        try { $Second = 'bad' } catch {
            $_.FullyQualifiedErrorId; $_.Exception.GetType().Name; $_.Exception.Message; $_.Exception.InnerException.GetType().Name
        }
        try { $Second = 'bad' } catch [System.Management.Automation.PSInvalidCastException] { $_.Exception.GetType().Name; $_.Exception.Message }
        $Second
    }
    'variables/initial and retained validators display null and collection values' = {
        try { [ValidateNotNull()]$A = $null } catch { $_.Exception.Message }
        try { [ValidateRange(1,2)]$B = @(1,4) } catch { $_.Exception.Message }
        [ValidateRange(1,3)]$D = @(2,3)
        try { $D = @(1,5) } catch { $_.Exception.Message }
        $D -join ','
    }
    'variables/local validation constraints and increments stay in their owning scope' = {
        $global:Count = 8
        & {
            [ValidateRange(0,2)][int]$local:Count = 1
            $Count++
            try { $Count++ } catch { $_.FullyQualifiedErrorId }
            $Count
        }
        $Count
    }
    'variables/variable cmdlets preserve constraints and qualify their own errors' = {
        [ValidateRange(1,3)][int]$N = 2
        Set-Variable N 3
        try { Set-Variable N 4 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { Clear-Variable N } catch { $_.FullyQualifiedErrorId }
        $N
    }
    'variables/scripted validation preserves exception identity and runs for each write' = {
        $global:checks = 0
        [ValidateScript({ $global:checks++; if ($_ -eq 0) { throw 'zero' }; $_ -lt 5 })]$N = 1
        $N,$other = 2,3
        try { $N,$other = 0,4 } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        foreach ($N in 1,2) { $N }
        try { Set-Variable N 8 } catch { $_.FullyQualifiedErrorId }
        "$N/$other/$global:checks"
    }
    'variables/output capture validates initial contents and retains the slot constraint' = {
        $global:checks = 0
        [ValidateScript({ $global:checks++; $true })]$capture = @(1,2)
        $null = Write-Output 3 -OutVariable +capture
        "$global:checks/$($capture -join ',')"
        $capture.GetType().Name
        $null = Write-Output 4 -OutVariable +capture
        "$global:checks/$($capture -join ',')"
        $null = Write-Output 5 -OutVariable capture
        "$global:checks/$($capture -join ',')"
        $capture = 6
        "$global:checks/$capture"
        $global:limit = 1
        [ValidateScript({ $_ -le $global:limit })]$held = 1
        $global:limit = 0
        try { $null = Write-Output 2 -OutVariable +held } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        $held
    }
    'variables/pipeline capture replaces dynamic validation and removes newly introduced slots' = {
        $global:checks = 0
        [ValidateScript({ $global:checks++; $true })][int]$slot = 1
        2,'label' | Write-Output -PipelineVariable slot | ForEach-Object { "$slot/$global:checks" }
        $null -eq $slot
        $slot = 'after'
        "$slot/$global:checks"
        $previous = 'outside'
        & {
            1 | Write-Output -PipelineVariable previous | ForEach-Object { $previous }
            $previous
        }
        $previous
    }
    'variables/live pipeline slots honor new constraints and detach when a variable is removed' = {
        $global:checks = 0
        [ValidateRange(0,4)]$slot = 1
        1,2 | Write-Output -PipelineVariable slot | ForEach-Object {
            "item/$_/$slot/$global:checks"
            [ValidateScript({ $global:checks++; $true })]$slot = 4
        }
        "after/$slot/$global:checks"
        1,2 | Write-Output -PipelineVariable slot | ForEach-Object {
            if ($_ -eq 1) { Remove-Variable slot; $slot = 'replacement' }
            "item/$_/$slot"
        }
        $slot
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
    'pipelines/expand stops at a missing property and identifies its input record' = {
        $first = [pscustomobject]@{ Id='first'; Child=2 }
        $missing = [pscustomobject]@{ Id='missing' }
        $last = [pscustomobject]@{ Id='last'; Child=4 }
        try {
            $first,$missing,$last | Select-Object -ExpandProperty Child -ErrorAction Stop | ForEach-Object { "item/$_" }
            'unexpected'
        } catch {
            $_.FullyQualifiedErrorId; $_.Exception.GetType().Name; $_.Exception.Message
            "$($_.CategoryInfo.Category)/$($_.TargetObject.Id)"
        }
        'after'
    }
    'pipelines/expand continues after a missing property and skips only null and empty collections' = {
        $rows = @(
            [pscustomobject]@{ V=1 }; [pscustomobject]@{ V=$null }; [pscustomobject]@{ V=@() }
            [pscustomobject]@{ Id='missing' }; [pscustomobject]@{ V=@(0,$null,'',$false,2) }
        )
        $rows | Select-Object -ExpandProperty V -ErrorVariable problems | ForEach-Object { "item/$_" }
        "$($problems.Count)/$($problems[0].FullyQualifiedErrorId)/$($problems[0].TargetObject.Id)"
    }
    'pipelines/expand computes selected properties once and updates the original custom children' = {
        $left = [pscustomobject]@{ N='left' }
        $right = [pscustomobject]@{ N='right' }
        $row = [pscustomobject]@{ Tag='parent'; Kids=@($left,$right) }
        $global:computed = 0
        $row | Select-Object Tag,@{n='Derived';e={ $global:computed++; "$($_.Tag)/$global:computed" }} -ExpandProperty Kids |
            ForEach-Object { "$($_.N)/$($_.Tag)/$($_.Derived)" }
        "$($left.Tag)/$($right.Derived)/$global:computed"
    }
    'pipelines/expand reports each property collision and keeps emitting children' = {
        $same = [pscustomobject]@{ N='same'; Tag='kept' }
        $next = [pscustomobject]@{ N='next' }
        $row = [pscustomobject]@{ Id='parent'; Tag='incoming'; More='extra'; Kids=@($same,$next,$next) }
        $row | Select-Object Tag,More -ExpandProperty Kids -ErrorVariable collisions |
            ForEach-Object { "$($_.N)/$($_.Tag)/$($_.More)" }
        "$($collisions.Count)/$($collisions[0].FullyQualifiedErrorId)/$($collisions[0].CategoryInfo.Category)"
        "$($collisions[0].TargetObject.Id)/$($same.Tag)/$($next.Tag)"
    }
    'pipelines/expand collision stop retains earlier note properties on the child' = {
        $kid = [pscustomobject]@{ Tag='kept' }
        $row = [pscustomobject]@{ Id='parent'; First=1; Tag='incoming'; Last=3; Kid=$kid }
        try {
            $row | Select-Object First,Tag,Last -ExpandProperty Kid -ErrorAction Stop | ForEach-Object { 'unexpected item' }
        } catch {
            $_.FullyQualifiedErrorId; $_.Exception.GetType().Name; $_.Exception.Message
            "$($_.CategoryInfo.Category)/$($_.TargetObject.Id)"
        }
        "$($kid.First)/$($kid.Tag)/$($kid.Last)"
    }
    'pipelines/expand attaches notes to scalar and collection outputs while preserving their base values' = {
        $map = @{ Tag='key' }
        $row = [pscustomobject]@{ Tag='note'; Kids=@(7,'abc',@(3,4),$map) }
        $items = @($row | Select-Object Tag -ExpandProperty Kids)
        foreach ($item in $items) { "$($item.GetType().Name)/$($item.Tag)" }
        "$($items[0] + 2)/$($items[1].Length)/$($items[2] -join ',')/$($items[3]['Tag'])"
        "$($row.Kids[0].Tag)/$($row.Kids[1].Tag)/$($row.Kids[2].Tag)/$($map.Tag)"
        $row = [pscustomobject]@{ Length=99; Kid='abc' }
        $value = $row | Select-Object Length -ExpandProperty Kid -ErrorAction SilentlyContinue -ErrorVariable collision
        "$($value.Length)/$($collision[0].FullyQualifiedErrorId)"
    }
    'pipelines/expand wildcard requires exactly one matching property on each input' = {
        $row = [pscustomobject]@{ Id='row'; First='yes'; Flag='other' }
        $row | Select-Object -ExpandProperty 'Fir*'
        foreach ($pattern in 'Absent*','F*') {
            try { $row | Select-Object -ExpandProperty $pattern -ErrorAction Stop }
            catch { $_.FullyQualifiedErrorId; $_.Exception.Message; "$($_.CategoryInfo.Category)/$($_.TargetObject.Id)" }
        }
    }
    'pipelines/unique compares both expanded values and their selected note properties' = {
        $rows = @(
            [pscustomobject]@{ N=1; Tag='a' }; [pscustomobject]@{ N=1; Tag='b' }
            [pscustomobject]@{ N=1; Tag='a' }; [pscustomobject]@{ N=2; Tag='a' }
        )
        $rows | Select-Object Tag -ExpandProperty N -Unique | ForEach-Object { "$_/$($_.Tag)" }
    }
    'pipelines/unique compares case and converts according to the left operand' = {
        @(1,'1',1,'x','X' | Select-Object -Unique) -join ','
        @(1,'01',1,'1' | Select-Object -Unique) -join ','
        @('01',1,'1' | Select-Object -Unique) -join ','
    }
    'pipelines/unique honors case-insensitive selection and explicit switch values' = {
        @('x','X','Y','y' | Select-Object -Unique -CaseInsensitive) -join ','
        @('x','x' | Select-Object -Unique:$false) -join ','
    }
    'pipelines/unique runs after head and tail selection' = {
        @(1,1,2,3,3 | Select-Object -First 2 -Last 2 -Unique) -join ','
        @(1,1,2 | Select-Object -First 2 -Unique) -join ','
    }
    'pipelines/unique compares expanded values and selected properties' = {
        $rows = @(
            [pscustomobject]@{Name='X'; Tags='a','A'}
            [pscustomobject]@{Name='x'; Tags='A','b'}
            [pscustomobject]@{Name='X'; Tags='b'}
        )
        @($rows | Select-Object -Unique Name | ForEach-Object { $_.Name }) -join ','
        @($rows | Select-Object -ExpandProperty Tags -Unique -CaseInsensitive) -join ','
    }
    'pipelines/unique emits records after the input completes' = {
        $count = 0
        1,1,2 | ForEach-Object { $count++; $_ } | Select-Object -Unique | ForEach-Object { "$_/$count" }
    }
    'pipelines/expanded collections enumerate again and wildcard selection retains string length' = {
        $group = [pscustomobject]@{ Items = ,@('a','b'); Team = 'Design' }
        $items = @($group | Select-Object Team -ExpandProperty Items)
        $items[0] | ForEach-Object { "value/$_" }
        $items[0].ToUpper() -join ','

        $tagged = [pscustomobject]@{ Item = 'hi'; Tag = 3 } | Select-Object Tag -ExpandProperty Item
        $all = $tagged | Select-Object *
        "$($all.Tag)/$($all.Length)/$($all.Value -eq $null)"
    }
    'pipelines/JSON output preserves the native base value and selected properties' = {
        function Get-Tagged($Item) {
            [pscustomobject]@{ Item = $Item; Tag = 'parent' } | Select-Object -ExpandProperty Item -Property Tag
        }
        Get-Tagged 7 | ConvertTo-Json -Compress
        Get-Tagged 'plain' | ConvertTo-Json -Compress
        Get-Tagged ([datetime]'2026-01-02T03:04:05') | ConvertTo-Json -Compress
        Get-Tagged ([datetimeoffset]'2026-01-02T03:04:05+00:00') | ConvertTo-Json -Compress
        Get-Tagged ([ordered]@{Tag='child';Name='A'}) | ConvertTo-Json -Compress
        Get-Tagged ([ordered]@{tag='child'}) | ConvertTo-Json -Compress
        $nested = Get-Tagged (,([int[]]@(1,2)))
        ConvertTo-Json -InputObject $nested -Compress
        [pscustomobject]@{Item=4;value='reserved'} | Select-Object -ExpandProperty Item -Property value | ConvertTo-Json -Compress
    }
    'json/depth zero and one preserve primitive types at the serialization boundary' = {
        $row = [pscustomobject]@{ N=2; Flag=$false; Empty=$null; Values=@(0,$true); Child=[pscustomobject]@{N=3;Flag=$true} }
        'zero'
        $row | ConvertTo-Json -Depth 0 -Compress
        'one'
        $row | ConvertTo-Json -Depth 1 -Compress
        ConvertTo-Json -InputObject @(0,$true,$null,'end') -Depth 0 -Compress
    }
    'json/depth defaults to two and warns once per command before the result' = {
        $row = [pscustomobject]@{ A=[ordered]@{B=[ordered]@{C=@(1,2); D=@(3,4)}}; Keep=@(1,$true,$null) }
        'before'
        $row | ConvertTo-Json -Compress -WarningVariable notices
        "after/$($notices.Count)"
        $row | ConvertTo-Json -Compress -Depth 2 -WarningAction SilentlyContinue -WarningVariable hidden
        "hidden/$($hidden.Count)"
        $row | ConvertTo-Json -Compress -Depth 3
    }
    'json/selected values keep numeric bases and array notes up to the requested depth' = {
        $rows = @([pscustomobject]@{N=7; Tags=@(1,2); Active=$true}; [pscustomobject]@{N=8; Tags=@(3,4); Active=$false})
        $items = @($rows | Select-Object Tags,Active -ExpandProperty N)
        ConvertTo-Json -InputObject $items -Depth 1 -Compress
        ConvertTo-Json -InputObject $items -Depth 2 -Compress
        [pscustomobject]@{ Wrapped=$items[0]; Flag=$false } | ConvertTo-Json -Depth 0 -Compress
    }
    'json/depth bounds circular input and converts only values beyond the selected depth' = {
        $ring = [ordered]@{N=1; Self=$null}
        $ring['Self'] = $ring
        $ring | ConvertTo-Json -Depth 1 -Compress
        $ring | ConvertTo-Json -Depth 0 -Compress
    }
    'json/depth converts explicit scalar arguments and accepts both endpoints' = {
        $row = [ordered]@{A=[ordered]@{B=@(1,2)}}
        foreach ($depth in '',$false,$true,'1',1.5,2.5,100) { $row | ConvertTo-Json -Depth $depth -Compress }
    }
    'json/depth binds abbreviations inline and in splats with explicit values taking precedence' = {
        $row = [ordered]@{A=@(1,2)}
        $WarningPreference = 'SilentlyContinue'
        $row | ConvertTo-Json -D 0 -Compress
        $row | ConvertTo-Json -De:0 -Compress
        $splat = @{dEp=0}
        $row | ConvertTo-Json @splat -Compress
        $row | ConvertTo-Json @splat -Dept 1 -Compress
        $row | ConvertTo-Json -Depth:1 @splat -Compress
    }
    'json/depth duplicate diagnostics preserve binding order and inline or splatted spelling' = {
        $first = @{d=0}
        $second = @{deP=1}
        foreach ($call in { 1 | ConvertTo-Json -Depth 0 -D 1 }, { 1 | ConvertTo-Json -D:0 -deP:1 },
            { 1 | ConvertTo-Json @first @second }, { 1 | ConvertTo-Json -Dep bad -D 1 },
            { 1 | ConvertTo-Json -Dept bad -D }) {
            try { & $call } catch {
                $_.FullyQualifiedErrorId; $_.Exception.Message
                "$($_.CategoryInfo.Category)/$($_.CategoryInfo.Activity)/$($_.Exception.GetType().Name)"
            }
        }
    }
    'json/depth rejects out of range null nonnumeric and collection arguments during binding' = {
        foreach ($depth in -1,101,$null,'bad',@(1),2147483648) {
            try { ConvertTo-Json -Depth $depth -InputObject 'unexpected' }
            catch {
                $_.FullyQualifiedErrorId; $_.Exception.GetType().Name; $_.Exception.Message
                "$($_.CategoryInfo.Category)/$($null -eq $_.TargetObject)"
            }
        }
        try { ConvertTo-Json -InputObject 'unexpected' -Depth } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { @() | ConvertTo-Json -Depth 101 } catch { $_.FullyQualifiedErrorId }
        $ErrorActionPreference = 'SilentlyContinue'
        'unexpected' | ConvertTo-Json -Depth 'invalid'
        "after/$?/$($Error[0].FullyQualifiedErrorId)"
    }
    'json/truncation with warning action Stop emits the warning and suppresses JSON output' = {
        try { [pscustomobject]@{ Values=@(1,2) } | ConvertTo-Json -Depth 0 -Compress -WarningAction Stop }
        catch { $_.FullyQualifiedErrorId; $_.Exception.GetType().Name; $_.Exception.Message }
        'after'
    }
    'collections/ArrayList constructors create empty mutable lists' = {
        $list = [System.Collections.ArrayList]::new()
        $null = $list.Add(5)
        $null = $list.Add(3)
        $list.Remove(5)
        $list -join ','
        $sized = [System.Collections.ArrayList]::new(5)
        $sized.Count
        $sized.Add('first')
        $sized.Count
    }
    'collections/ArrayList constructors convert capacity, copy contents, and reject invalid arguments' = {
        $sized = [Collections.ArrayList]::new('4')
        $sized.Capacity
        $copied = [Collections.ArrayList]::new(@(1,2))
        $copied -join ','
        try { $null = [Collections.ArrayList]::new($null) } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { $null = [Collections.ArrayList]::new(-2) } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { $null = [Collections.ArrayList]::new('bad') } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
        try { $null = [Collections.ArrayList]::new(1,2) } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
    }
    'pipelines/unique preserves explicit collection input and rejects extra pipeline input' = {
        $item = Select-Object -InputObject @(1,2) -Unique
        $item.GetType().Name
        $item -join ','
        $failed = @(1,2 | Select-Object -InputObject 'X' -Unique -ErrorAction SilentlyContinue)
        $failed.Count
        $Error[0].FullyQualifiedErrorId
    }
    'pipelines/unique distinguishes base objects from projected properties' = {
        @('1.4',1 | Select-Object -Unique).Count
        $first = [pscustomobject]@{N=1}
        $second = [pscustomobject]@{N='01'}
        @($first,$second | Select-Object -Unique).Count
        @($first,$second | Select-Object N -Unique).Count
        @($second,$first | Select-Object N -Unique).Count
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
