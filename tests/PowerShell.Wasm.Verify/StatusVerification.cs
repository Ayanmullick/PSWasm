using System.Text.RegularExpressions;
using PSWasm;

internal static class StatusVerification
{
    public static async ValueTask VerifyAsync()
    {
        // Native PowerShell 7.6.1 outcomes cover status separately from retained errors and emitted streams.
        var cases = new (string Name, string Script, PowerShellWasmOutputRecord[] Expected, string? ErrorPattern)[]
        {
            ("direct automatic status interpolation observes preceding command", """
"initial=$?"
Write-Error 'direct-error'
"afterError=$?"
"afterString=$?"
""", [new("Output", "initial=True"), new("Error", "direct-error"), new("Output", "afterError=False"), new("Output", "afterString=True")], null),
            ("reading status is itself a successful expression", """
Write-Error 'read-error'
$?
$?
""", [new("Error", "read-error"), new("Output", "False"), new("Output", "True")], null),
            ("braced and adjacent automatic status interpolation", """
Write-Error 'braced-error'
"braced=${?}|adjacent=$?$?|suffix=$?suffix"
""", [new("Error", "braced-error"), new("Output", "braced=False|adjacent=FalseFalse|suffix=Falsesuffix")], null),
            ("subexpression interpolation can change status for later interpolation slots", """
Write-Error 'interpolation-error'
"before=$?|inside=$($?)|after=$?"
""", [new("Error", "interpolation-error"), new("Output", "before=False|inside=False|after=True")], null),
            ("assigning status captures the old value and succeeds", """
Write-Error 'saved-error'
$saved=$?
"saved=$saved|current=$?"
""", [new("Error", "saved-error"), new("Output", "saved=False|current=True")], null),
            ("parenthesized command capture preserves its failing status", """
$value=(Write-Error 'paren-error')
$saved=$?
"saved=$saved|null=$($null -eq $value)"
""", [new("Error", "paren-error"), new("Output", "saved=False|null=True")], null),
            ("subexpression capture follows the last executed statement", """
$value=$(Write-Error 'subexpression-error';'value')
$saved=$?
"saved=$saved|value=$value"
""", [new("Error", "subexpression-error"), new("Output", "saved=True|value=value")], null),
            ("array capture follows the last executed statement", """
$value=@(Write-Error 'array-error';'value')
$saved=$?
"saved=$saved|count=$($value.Count)|value=$($value[0])"
""", [new("Error", "array-error"), new("Output", "saved=True|count=1|value=value")], null),
            ("error-only subexpression and array captures remain failed", """
$value=$(Write-Error 'subexpression-only')
$subStatus=$?
$value=@(Write-Error 'array-only')
$arrayStatus=$?
"sub=$subStatus|array=$arrayStatus|count=$($value.Count)"
""", [new("Error", "subexpression-only"), new("Error", "array-only"), new("Output", "sub=False|array=False|count=0")], null),
            ("a nested error used as a successful command argument does not fail that command", """
Write-Output $(Write-Error 'argument-error';'value')
$saved=$?
"saved=$saved"
""", [new("Error", "argument-error"), new("Output", "value"), new("Output", "saved=True")], null),
            ("ordinary function errors do not directly fail the function invocation", """
function Emit-Error {Write-Error 'function-error'}
Emit-Error
"function=$?"
Emit-Error && 'function-and' || 'function-or'
""", [new("Error", "function-error"), new("Output", "function=True"), new("Error", "function-error"), new("Output", "function-and")], null),
            ("function body can observe failure while its caller sees success", """
function Report-Error {Write-Error 'inner-error';"inside=$?"}
Report-Error
"outside=$?"
""", [new("Error", "inner-error"), new("Output", "inside=False"), new("Output", "outside=True")], null),
            ("call-operator script block errors do not fail the outer invocation", """
& {Write-Error 'scriptblock-error'}
"outside=$?"
& {Write-Error 'scriptblock-value-error';'value'}
"withValue=$?"
""", [new("Error", "scriptblock-error"), new("Output", "outside=True"), new("Error", "scriptblock-value-error"), new("Output", "value"), new("Output", "withValue=True")], null),
            ("ForEach callback errors retain error records without failing its invocation", """
1,2 | ForEach-Object {Write-Error "foreach-$_";"inside=$?"}
"outside=$?"
""", [new("Error", "foreach-1"), new("Output", "inside=False"), new("Error", "foreach-2"), new("Output", "inside=False"), new("Output", "outside=True")], null),
            ("ForEach lifecycle callback errors do not become invocation failure", """
1 | ForEach-Object -Begin {Write-Error 'begin-error'} -Process {Write-Error 'process-error';$_} -End {Write-Error 'end-error'}
"outside=$?"
""", [new("Error", "begin-error"), new("Error", "process-error"), new("Output", "1"), new("Error", "end-error"), new("Output", "outside=True")], null),
            ("a failing upstream command fails the whole pipeline", """
Write-Error 'upstream-error' | ForEach-Object -Process {$_} -End {'downstream-end'}
"outside=$?"
""", [new("Error", "upstream-error"), new("Output", "downstream-end"), new("Output", "outside=False")], null),
            ("a failing downstream command fails the whole pipeline", """
'downstream-error' | Write-Error
"outside=$?"
""", [new("Error", "downstream-error"), new("Output", "outside=False")], null),
            ("a nested pipeline failure inside a callback stays local", """
1 | ForEach-Object {Write-Error 'nested-error' | Write-Output;"nested=$?";$_}
"outer=$?"
""", [new("Error", "nested-error"), new("Output", "nested=False"), new("Output", "1"), new("Output", "outer=True")], null),
            ("caught terminating errors expose failure at catch entry and retain Error", """
$before=$Error.Count
try {throw 'caught-error'} catch {"catch=$?"}
"after=$?|errors=$($Error.Count-$before)"
""", [new("Output", "catch=False"), new("Output", "after=True|errors=1")], null),
            ("try finally reflects the executed cleanup statements", """
try {Write-Error 'try-error'} finally {'cleanup'}
"after=$?"
""", [new("Error", "try-error"), new("Output", "cleanup"), new("Output", "after=True")], null),
            ("an empty catch retains the terminating error status", """
$before=$Error.Count
try {throw 'empty-catch'} catch {}
"after=$?|errors=$($Error.Count-$before)"
""", [new("Output", "after=False|errors=1")], null),
            ("caught failure followed by finally success leaves successful status", """
$before=$Error.Count
try {throw 'catch-finally-error'} catch {"catch=$?"} finally {"finally=$?"}
"after=$?|errors=$($Error.Count-$before)"
""", [new("Output", "catch=False"), new("Output", "finally=True"), new("Output", "after=True|errors=1")], null),
            ("catching expression errors follows the same status rules", """
$before=$Error.Count
try {1/0} catch {"catch=$?"}
"after=$?|errors=$($Error.Count-$before)"
""", [new("Output", "catch=False"), new("Output", "after=True|errors=1")], null),
            ("or recovery makes the pipeline chain succeed", """
Write-Error 'recover-error' || 'recovered'
"chain=$?"
""", [new("Error", "recover-error"), new("Output", "recovered"), new("Output", "chain=True")], null),
            ("a skipped and clause preserves the failing pipeline status", """
Write-Error 'skip-error' && 'unexpected'
"chain=$?"
""", [new("Error", "skip-error"), new("Output", "chain=False")], null),
            ("a skipped or clause preserves the successful pipeline status", """
'value' || 'unexpected'
"chain=$?"
""", [new("Output", "value"), new("Output", "chain=True")], null),
            ("pipeline chain decisions use status rather than output truthiness", """
$false && 'false-is-success'
$null && 'null-is-success'
@() && 'empty-is-success'
""", [new("Output", "False"), new("Output", "false-is-success"), new("Output", ""), new("Output", "null-is-success"), new("Output", "empty-is-success")], null),
            ("mixed pipeline chains update status after each executed branch", """
Write-Error 'mixed-error' && 'unexpected' || 'recovered' && 'after-recovery'
"chain=$?"
""", [new("Error", "mixed-error"), new("Output", "recovered"), new("Output", "after-recovery"), new("Output", "chain=True")], null),
            ("a chain assignment captures output and its final status", """
$value=Write-Error 'assigned-chain-error' || 'recovered'
$saved=$?
"saved=$saved|value=$value"
""", [new("Error", "assigned-chain-error"), new("Output", "saved=True|value=recovered")], null),
            ("ErrorAction Ignore fails status without adding an error record", """
$before=$Error.Count
Write-Error 'ignored-error' -ErrorAction Ignore
$saved=$?
"saved=$saved|errors=$($Error.Count-$before)"
""", [new("Output", "saved=False|errors=0")], null),
            ("ErrorAction SilentlyContinue fails status and retains the error", """
$before=$Error.Count
Write-Error 'silent-error' -ErrorAction SilentlyContinue
$saved=$?
"saved=$saved|errors=$($Error.Count-$before)"
""", [new("Output", "saved=False|errors=1")], null),
            ("warning and information streams do not fail commands", """
Write-Warning 'warning'
"warningStatus=$?"
Write-Information 'information' -InformationAction Continue
"informationStatus=$?"
""", [new("Warning", "warning"), new("Output", "warningStatus=True"), new("Information", "information"), new("Output", "informationStatus=True")], null),
            ("WarningAction Stop records a caught failure", """
$before=$Error.Count
try {Write-Warning 'stopping-warning' -WarningAction Stop} catch {"catch=$?"}
"after=$?|errors=$($Error.Count-$before)"
""", [new("Warning", "stopping-warning"), new("Output", "catch=False"), new("Output", "after=True|errors=1")], null),
            ("a normal statement after an error restores success but retains history", """
$before=$Error.Count
Write-Error 'history-error'
$value=42
"after=$?|value=$value|errors=$($Error.Count-$before)"
""", [new("Error", "history-error"), new("Output", "after=True|value=42|errors=1")], null),
            ("arithmetic errors write one Error record and retain the assignment target", """
$n=9; 'before'; $n=1/0; "after=$?/$n/$($Error.Count)/$($Error[0].FullyQualifiedErrorId)"
""", [new("Output", "before"), new("Error", "Attempted to divide by zero."), new("Output", "after=False/9/1/RuntimeException")], null),
            ("Ignore records remainder errors without writing them", """
$ErrorActionPreference='Ignore'; $n=9; $n %= 0; "$?/$n/$($Error.Count)/$($Error[0].FullyQualifiedErrorId)"
""", [new("Output", "False/9/1/RuntimeException")], null),
            ("silent arithmetic errors unwind finally before resuming the next statement", """
$ErrorActionPreference='SilentlyContinue'
try { [decimal]1 % 0; 'unexpected' } finally {"finally=$?"}
"after=$?/$($Error.Count)"
""", [new("Output", "finally=False"), new("Output", "after=False/1")], null),
            ("stopping arithmetic errors retain their inner type and message", """
$ErrorActionPreference='Stop'
try { 1/0; 'unexpected' } catch [DivideByZeroException] {"caught=$?/$($_.Exception.Message)/$($_.FullyQualifiedErrorId)"}
finally {"finally=$?"}
"$($Error.Count)"
""", [new("Output", "caught=False/Attempted to divide by zero./RuntimeException"), new("Output", "finally=True"), new("Output", "1")], null),
            ("a stopping arithmetic error escapes the host invocation", """
$ErrorActionPreference='Stop'; 1/0; 'unexpected'
""", [], "Attempted to divide by zero"),
            ("arithmetic errors fail their pipeline chain and resume inside a function", """
$ErrorActionPreference='Ignore'
1/0 || 'fallback'
function F {1/0; "function=$?"}; F; "caller=$?/$($Error.Count)"
""", [new("Output", "fallback"), new("Output", "function=False"), new("Output", "caller=True/2")], null),
            ("BigInteger overload and decimal overflow report their native wrapper errors", """
$ErrorActionPreference='SilentlyContinue'
1n % 0n; "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
79228162514264337593543950335d + 1; "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
79228162514264337593543950335d * 2n; "$?/$($Error[0].FullyQualifiedErrorId)"
1d + 1e300; "$?/$($Error[0].FullyQualifiedErrorId)"
(-9223372036854775808l * 18446744073709551615ul) -is [double]
""", [new("Output", "False/DotNetMethodException/Exception calling \"op_Modulus\" with \"2\" argument(s): \"Attempted to divide by zero.\""),
      new("Output", "False/RuntimeException/Value was either too large or too small for a Decimal."),
      new("Output", "False/DotNetMethodException"), new("Output", "False/System.OverflowException"), new("Output", "True")], null),
            ("invalid arithmetic text reports the operand conversion", """
$ErrorActionPreference='Ignore'
2 + 'bad'; "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
1n / 'bad'; "$?/$($Error[0].FullyQualifiedErrorId)"
'bad' - [double]1; "$?/$($Error[0].FullyQualifiedErrorId)"
""", [new("Output", "False/InvalidCastFromStringToInteger/Cannot convert value \"bad\" to type \"System.Int32\". Error: \"The input string 'bad' was not in a correct format.\""),
      new("Output", "False/MethodArgumentConversionInvalidCastArgument"), new("Output", "False/InvalidCastFromStringToDoubleOrSingle")], null),
            ("primitive casts retain their error IDs and preserve successful null conversions", """
$ErrorActionPreference='SilentlyContinue'; $n=9
$n=[int]'bad'; "cast=$?/$n/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
[char]'ab'; "char=$?/$($Error[0].FullyQualifiedErrorId)"
[decimal]'bad'; "decimal=$?/$($Error[0].FullyQualifiedErrorId)"
[datetime]$null; "date=$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
[timespan]$null; "span=$?/$($Error[0].FullyQualifiedErrorId)"
"nulls=$([int]$null)/$([bool]$null)/$([string]$null)"
""", [new("Output", "cast=False/9/InvalidCastFromStringToInteger/Cannot convert value \"bad\" to type \"System.Int32\". Error: \"The input string 'bad' was not in a correct format.\""),
      new("Output", "char=False/InvalidCastParseTargetInvocation"), new("Output", "decimal=False/InvalidCastFromStringToDecimal"),
      new("Output", "date=False/nullToObjectInvalidCast/Cannot convert null to type \"System.DateTime\"."),
      new("Output", "span=False/nullToObjectInvalidCast"), new("Output", "nulls=0/False/")], null),
            ("date parse errors retain the unrecognized word offset", """
$ErrorActionPreference='Ignore'
[datetime]'12/foo/2020'; "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
""", [new("Output", "False/InvalidCastParseTargetInvocationWithFormatProvider/Cannot convert value \"12/foo/2020\" to type \"System.DateTime\". Error: \"The string '12/foo/2020' was not recognized as a valid DateTime. There is an unknown word starting at index '3'.\"")], null),
            ("nonfinite BigInteger casts and overloads report the failing conversion", """
$ErrorActionPreference='Ignore'
[bigint]([double]0/0); "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
[bigint]([double]1/0); "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
1n + ([double]-1/0); "$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
""", [new("Output", "False/InvalidCastConstructorException/Cannot convert value \"NaN\" to type \"System.Numerics.BigInteger\". Error: \"The value is not a number.\""),
      new("Output", "False/InvalidCastConstructorException/Cannot convert value \"∞\" to type \"System.Numerics.BigInteger\". Error: \"BigInteger cannot represent infinity.\""),
      new("Output", "False/MethodArgumentConversionInvalidCastArgument/Cannot convert argument \"1\", with value: \"-∞\", for \"op_Addition\" to type \"System.Numerics.BigInteger\": \"Cannot convert value \"-∞\" to type \"System.Numerics.BigInteger\". Error: \"BigInteger cannot represent infinity.\"\"")], null),
            ("primitive array element failures preserve the native scalar or collection error", """
$ErrorActionPreference='Ignore'
[int[]]'bad'; "scalar=$?/$($Error[0].FullyQualifiedErrorId)"
[int[]]@(1,'bad'); "elements=$?/$($Error[0].FullyQualifiedErrorId)"
[int]@(1); "target=$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
try { [byte]256 } catch [System.InvalidCastException] {"caught=$?/$($_.FullyQualifiedErrorId)"}
""", [new("Output", "scalar=False/InvalidCastExceptionScalarToArray"), new("Output", "elements=False/InvalidCastFromStringToInteger"),
      new("Output", "target=False/ConvertToFinalInvalidCastException/Cannot convert the \"System.Object[]\" value of type \"System.Object[]\" to type \"System.Int32\"."),
      new("Output", "caught=False/InvalidCastIConvertible")], null),
            ("string and array repetition errors resume following statements", """
$ErrorActionPreference='Ignore'
'x' * -1; "string=$?/$($Error[0].FullyQualifiedErrorId)"
@(1) * -1; "array=$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
'x' * 'bad'; "count=$?/$($Error[0].FullyQualifiedErrorId)"
$true * 2; "type=$?/$($Error[0].FullyQualifiedErrorId)"
""", [new("Output", "string=False/System.ArgumentOutOfRangeException"),
      new("Output", "array=False/InvalidCastIConvertible/Cannot convert value \"-1\" to type \"System.UInt32\". Error: \"Value was either too large or too small for a UInt32.\""),
      new("Output", "count=False/InvalidCastFromStringToInteger"), new("Output", "type=False/NotADefinedOperationForType")], null),
            ("dictionary arithmetic errors preserve the original entries", """
$ErrorActionPreference='Ignore'; $h=@{x=1}
$h += $null; "kind=$?/$($Error[0].FullyQualifiedErrorId)/$($h.Count)"
$h += @{X=2}; "duplicate=$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)/$($h.x)"
""", [new("Output", "kind=False/AddHashTableToNonHashTable/1"),
      new("Output", "duplicate=False/System.ArgumentException/Item has already been added. Key in dictionary: 'x'  Key being added: 'X'/1")], null),
            ("numeric ordering reports the right operand and equality discards failed conversions", """
$ErrorActionPreference='SilentlyContinue'
10 -lt 'ten'; "order=$?/$($Error.Count)/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
10 -eq 'ten'; "equal=$?/$($Error.Count)"
try { (1,2) -cge 'ten' } catch [System.InvalidCastException] {"caught=$($_.FullyQualifiedErrorId)"}
try { 1 -lt @(1,2) } catch {$_.Exception.Message}
""", [new("Output", "order=False/1/InvalidCastFromStringToInteger/Cannot convert value \"ten\" to type \"System.Int32\". Error: \"The input string 'ten' was not in a correct format.\""),
      new("Output", "False"), new("Output", "equal=True/1"), new("Output", "caught=InvalidCastFromStringToInteger"),
      new("Output", "Could not compare \"1\" to \"1 2\". Error: \"Cannot convert the \"System.Object[]\" value of type \"System.Object[]\" to type \"System.Int32\".\"")], null),
            ("malformed regex match and split emit a CLR diagnostic and resume", """
'row' -match '['; "match=$?/$($Error.Count)/$($Error[0].FullyQualifiedErrorId)"
$ErrorActionPreference='SilentlyContinue'
@() -cnotmatch '['; "empty=$?/$($Error.Count)/$($Error[0].Exception.GetType().FullName)"
try { 'row' -split '(' } catch [System.Management.Automation.RuntimeException] {"split=$($_.Exception.GetType().FullName)/$($_.Exception.Message)"}
""", [new("Error", "Invalid pattern '[' at offset 1. Unterminated [] set."),
      new("Output", "match=False/1/System.Text.RegularExpressions.RegexParseException"),
      new("Output", "empty=False/2/System.Text.RegularExpressions.RegexParseException"),
      new("Output", "split=System.Text.RegularExpressions.RegexParseException/Invalid pattern '(' at offset 1. Not enough )'s.")], null),
            ("regex replacement wraps its pattern failure and exposes its typed cause", """
$ErrorActionPreference='Ignore'
'row' -replace '['; "replace=$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
try { 'row' -creplace '[' } catch [System.Text.RegularExpressions.RegexParseException] {"inner=$($_.Exception.Message)"}
'row' -replace 'a','b','c'; "arity=$?/$($Error[0].FullyQualifiedErrorId)"
""", [new("Output", "replace=False/InvalidRegularExpression/The regular expression pattern [ is not valid."),
      new("Output", "inner=Invalid pattern '[' at offset 1. Unterminated [] set."), new("Output", "arity=False/BadReplaceArgument")], null),
            ("invalid split arguments report native count and option errors", """
$ErrorActionPreference='Ignore'
'row' -split 'x','bad'; "count=$?/$($Error[0].FullyQualifiedErrorId)/$($Error[0].Exception.Message)"
'row' -split @(); "delimiter=$?/$($Error[0].FullyQualifiedErrorId)"
try { 'row' -split 'x',2,'SimpleMatch,Multiline' } catch [System.Management.Automation.ParseException] {"flags=$($_.FullyQualifiedErrorId)"}
'row' -split { $true },2,'RegexMatch'; "predicate=$?/$($Error[0].FullyQualifiedErrorId)"
""", [new("Output", "count=False/RuntimeException/Cannot convert value \"bad\" to type \"System.Int32\". Error: \"The input string 'bad' was not in a correct format.\""),
      new("Output", "delimiter=False/BadOperatorArgument"), new("Output", "flags=InvalidSplitOptionCombination"),
      new("Output", "predicate=False/InvalidSplitOptionWithPredicate")], null),
            ("wildcard errors resume, preserve their type, and defer validation on empty input", """
'row' -like '['; "after=$?/$($Error.Count)/$($Error[0].FullyQualifiedErrorId)"
$ErrorActionPreference='SilentlyContinue'; @() -cnotlike '['; "empty=$?/$($Error.Count)"
'row' -notlike '['; "silent=$?/$($Error.Count)"
try { (1,2) -cnotlike '[z-a]' } catch [System.Management.Automation.WildcardPatternException] {"typed=$?/$($_.Exception.GetType().FullName)/$($_.FullyQualifiedErrorId)"}
""", [new("Error", "The specified wildcard character pattern is not valid: ["), new("Output", "after=False/1/RuntimeException"),
      new("Output", "empty=True/1"), new("Output", "silent=False/2"),
      new("Output", "typed=False/System.Management.Automation.WildcardPatternException/RuntimeException")], null),
            ("format errors preserve the composite format target, offset, and native wrapper", """
'{1}' -f 'x'; "after=$?/$($Error.Count)/$($Error[0].FullyQualifiedErrorId)/$($Error[0].TargetObject)"
$ErrorActionPreference='SilentlyContinue'; '{z}' -f 'x'; "$?/$($Error[0].Exception.Message)"
try { '{0:d}' -f [double]2.5 } catch [System.FormatException] {'wrong'} catch [System.Management.Automation.RuntimeException] {"typed=$($_.FullyQualifiedErrorId)/$($_.Exception.Message)"}
'empty=<{0}>' -f $null; '{0}' -f ([byte[]](65,66)); '{1}' -f ([string[]]('a','b'))
""", [new("Error", "Error formatting a string: Index (zero based) must be greater than or equal to zero and less than the size of the argument list.."),
      new("Output", "after=False/1/FormatError/{1}"),
      new("Output", "False/Error formatting a string: Input string was not in a correct format. Failure to parse near offset 1. Expected an ASCII digit.."),
      new("Output", "typed=FormatError/Error formatting a string: Format specifier was invalid.."),
      new("Output", "empty=<>"), new("Output", "System.Byte[]"), new("Output", "b")], null),
            ("a wildcard error stops the invocation under Stop", """
$ErrorActionPreference='Stop'; 'row' -like '['; 'unexpected'
""", [], "specified wildcard character pattern is not valid"),
            ("a format error stops the invocation under Stop", """
$ErrorActionPreference='Stop'; '{1}' -f 'x'; 'unexpected'
""", [], "Error formatting a string"),
            ("uncaught terminating errors remain terminating", """
throw 'uncaught-status-error'
""", [], "uncaught-status-error"),
            ("empty conditional and function definitions preserve previous failure", """
Write-Error 'conditional-error' -ErrorAction SilentlyContinue
if($false){}
"if=$?"
Write-Error 'definition-error' -ErrorAction SilentlyContinue
function Defined-Only {1}
"definition=$?"
""", [new("Output", "if=False"), new("Output", "definition=False")], null),
            ("command conditions reset status after evaluation", """
if((Write-Error 'condition-error' -ErrorAction SilentlyContinue)){}
"after=$?"
if((Write-Error 'operand-error' -ErrorAction SilentlyContinue) -or -not $?) {"inside=$?"}
""", [new("Output", "after=True"), new("Output", "inside=True")], null),
            ("control statements preserve their last executed body status", """
if($true){Write-Error 'body-first' -ErrorAction SilentlyContinue;7}
"lastSuccess=$?"
if($true){8;Write-Error 'body-last' -ErrorAction SilentlyContinue}
"lastFailure=$?"
""", [new("Output", "7"), new("Output", "lastSuccess=True"), new("Output", "8"), new("Output", "lastFailure=False")], null),
            ("empty loops do not overwrite the incoming status", """
Write-Error 'while-error' -ErrorAction SilentlyContinue
while($false){}
"while=$?"
Write-Error 'foreach-empty-error' -ErrorAction SilentlyContinue
foreach($item in @()){}
"foreach=$?"
""", [new("Output", "while=False"), new("Output", "foreach=False")], null),
            ("loop body status survives loop completion", """
foreach($item in 1,2){Write-Error 'loop-body' -ErrorAction SilentlyContinue}
"after=$?"
""", [new("Output", "after=False")], null),
            ("pure computed expressions reset errors in their nested substitutions", """
$value="value=$(Write-Error 'computed-error' -ErrorAction SilentlyContinue)"
"after=$?|value=$value"
$value=1+$(Write-Error 'arithmetic-error' -ErrorAction SilentlyContinue;2)
"arithmetic=$?|value=$value"
""", [new("Output", "after=True|value=value="), new("Output", "arithmetic=True|value=3")], null),
            ("empty subexpression and array expressions restore successful status", """
Write-Error 'empty-subexpression' -ErrorAction SilentlyContinue
$value=$()
"sub=$?|null=$($null -eq $value)"
Write-Error 'empty-array' -ErrorAction SilentlyContinue
$value=@()
"array=$?|count=$($value.Count)"
""", [new("Output", "sub=True|null=True"), new("Output", "array=True|count=0")], null),
            ("producer and downstream callback share current automatic status", """
function Source-Status {Write-Error 'source-error' -ErrorAction SilentlyContinue;1;"producer=$?"}
Source-Status | ForEach-Object {"consumer=$?|value=$_"}
"outside=$?"
""", [new("Output", "consumer=False|value=1"), new("Output", "consumer=True|value=producer=True"), new("Output", "outside=True")], null),
            ("producer expression completion restores success after a callback error", """
function Source-Resume {1;"producer=$?"}
Source-Resume | ForEach-Object {if($_ -eq 1){Write-Error 'callback-error' -ErrorAction SilentlyContinue}else{$_}}
"outside=$?"
""", [new("Output", "producer=True"), new("Output", "outside=True")], null),
            ("ForEach lifecycle blocks observe global status transitions", """
Write-Error 'before-pipeline' -ErrorAction SilentlyContinue
1 | ForEach-Object -Begin {"begin=$?"} -Process {"process=$?";Write-Error 'process-failure' -ErrorAction SilentlyContinue} -End {"end=$?"}
"outside=$?"
""", [new("Output", "begin=False"), new("Output", "process=True"), new("Output", "end=False"), new("Output", "outside=True")], null),
            ("nested argument failures do not suppress successful and branch", """
Write-Output $(Write-Error 'chain-argument' -ErrorAction SilentlyContinue;'argument') && 'accepted'
"after=$?"
""", [new("Output", "argument"), new("Output", "accepted"), new("Output", "after=True")], null),
            ("caught terminating command errors retain history and recover normally", """
$before=$Error.Count
try {Write-Error 'terminating-command' -ErrorAction Stop} catch {"catch=$?"}
"after=$?|errors=$($Error.Count-$before)"
""", [new("Output", "catch=False"), new("Output", "after=True|errors=1")], null),
            ("successful expression interpolation completes after its inner failing command", """
"prefix=$(Write-Error 'interpolated-error' -ErrorAction SilentlyContinue)|inside=$?"
"outside=$?"
""", [new("Output", "prefix=|inside=False"), new("Output", "outside=True")], null),
            ("escaped and single quoted automatic status references stay literal", """
Write-Error 'literal-error' -ErrorAction SilentlyContinue
"escaped=`$?|actual=$?"
'single=$?'
""", [new("Output", "escaped=$?|actual=False"), new("Output", "single=$?")], null),
            ("pipeline failure is published after downstream End", """
Write-Error 'end-timing' -ErrorAction SilentlyContinue | ForEach-Object -Process {} -End {"end=$?"}; "after=$?"
""", [new("Output", "end=True"), new("Output", "after=False")], null),
            ("automatic status rejects direct assignment", """
try {$?=$false} catch {'read-only'}; "after=$?"
""", [new("Output", "read-only"), new("Output", "after=True")], null),
            ("automatic status rejects Set-Variable writes", """
try {Set-Variable -Name '?' -Value $false -ErrorAction Stop} catch {'read-only'}; "after=$?"
""", [new("Output", "read-only"), new("Output", "after=True")], null),
            ("automatic status rejects Clear-Variable", """
try {Clear-Variable -Name '?' -ErrorAction Stop} catch {'read-only'}; "after=$?"
""", [new("Output", "read-only"), new("Output", "after=True")], null),
            ("automatic status rejects Remove-Variable", """
try {Remove-Variable -Name '?' -ErrorAction Stop} catch {'read-only'}; "after=$?"
""", [new("Output", "read-only"), new("Output", "after=True")], null),
            ("condition reset inspects short-circuited commands but excludes script block bodies", """
Write-Error 'short-circuit-command' -ErrorAction SilentlyContinue
if($false -and (Write-Output 1)){}
"command=$?"
Write-Error 'short-circuit-block' -ErrorAction SilentlyContinue
if($false -and {Write-Output 1}){}
"scriptBlock=$?"
""", [new("Output", "command=True"), new("Output", "scriptBlock=False")], null),
            ("while for and do conditions reset status after command evaluation", """
while((Write-Error 'while-condition' -ErrorAction SilentlyContinue)){}
"while=$?"
for(;(Write-Error 'for-condition' -ErrorAction SilentlyContinue);){}
"for=$?"
do{}while((Write-Error 'do-condition' -ErrorAction SilentlyContinue))
"do=$?"
""", [new("Output", "while=True"), new("Output", "for=True"), new("Output", "do=True")], null),
            ("foreach and switch collections preserve failing command status", """
foreach($item in (Write-Error 'foreach-collection' -ErrorAction SilentlyContinue)){}
"foreach=$?"
switch((Write-Error 'switch-collection' -ErrorAction SilentlyContinue)){default{}}
"switch=$?"
""", [new("Output", "foreach=False"), new("Output", "switch=False")], null),
            ("for initializer commands do not receive condition status reset", """
for(Write-Error 'for-initializer' -ErrorAction SilentlyContinue;$false;){}
"initializer=$?"
""", [new("Output", "initializer=False")], null),
            ("condition reset finds commands nested in expandable strings", """
if("$(Write-Error 'string-condition' -ErrorAction SilentlyContinue)" -eq ''){}
"after=$?"
""", [new("Output", "after=True")], null),
            ("ErrorActionPreference Stop catches without emitting an error record twice", """
$before=$Error.Count
$ErrorActionPreference='Stop'
try {Write-Error 'preference-stop';'unexpected'} catch {"catch=$?"}
$ErrorActionPreference='Continue'
"errors=$($Error.Count-$before)"
""", [new("Output", "catch=False"), new("Output", "errors=1")], null),
            ("explicit error actions override a stopping preference", """
$before=$Error.Count
$ErrorActionPreference='Stop'
Write-Error 'override-ignore' -ErrorAction Ignore
$ignored=$?
Write-Error 'override-silent' -ErrorAction SilentlyContinue
$silent=$?
Write-Error 'override-continue' -ErrorAction Continue
$continued=$?
$ErrorActionPreference='Continue'
"ignored=$ignored|silent=$silent|continued=$continued|errors=$($Error.Count-$before)"
""", [new("Error", "override-continue"), new("Output", "ignored=False|silent=False|continued=False|errors=2")], null),
            ("terminating callback errors propagate outside the containing pipeline", """
$before=$Error.Count
try {1,2 | ForEach-Object {Write-Error 'callback-stop' -ErrorAction Stop;'unexpected'}} catch {"catch=$?"}
"errors=$($Error.Count-$before)"
""", [new("Output", "catch=False"), new("Output", "errors=1")], null),
            ("terminating function errors propagate to their caller", """
$before=$Error.Count
function Fail-Status {Write-Error 'function-stop' -ErrorAction Stop;'unexpected'}
try {Fail-Status} catch {"catch=$?"}
"errors=$($Error.Count-$before)"
""", [new("Output", "catch=False"), new("Output", "errors=1")], null),
            ("InformationAction Stop emits information before terminating", """
$before=$Error.Count
try {Write-Information 'stopping-information' -InformationAction Stop} catch {"catch=$?"}
"after=$?|errors=$($Error.Count-$before)"
""", [new("Information", "stopping-information"), new("Output", "catch=False"), new("Output", "after=True|errors=1")], null),
            ("uncaught stopping commands remain terminating", """
Write-Error 'uncaught-command-stop' -ErrorAction Stop
'unexpected'
""", [], "uncaught-command-stop"),
            ("nested stopping errors retain one history entry through finally", """
$before=$Error.Count
try {try {Write-Error 'nested-stop' -ErrorAction Stop} finally {"finally=$?"}} catch {"catch=$?"}
"after=$?|errors=$($Error.Count-$before)"
""", [new("Output", "finally=False"), new("Output", "catch=False"), new("Output", "after=True|errors=1")], null),
            ("escaped variable and substitution markers remain literal", """
$name='world'
"literal=`$name|actual=$name|braced=`${name}|sub=`$(1+2)"
"even=``$name|odd=```$name"
""", [new("Output", "literal=$name|actual=world|braced=${name}|sub=$(1+2)"), new("Output", "even=`world|odd=`$name")], null),
            ("here strings preserve quoting and expandable escape behavior", "$name='world'\n@\"\nliteral=`$name|actual=$name|tab=`tend\nline=`nnext\n\"@\n@'\nliteral=`$name|actual=$name|tab=`tend\nline=`nnext\n'@", [new("Output", "literal=$name|actual=world|tab=\tend\nline=\nnext"), new("Output", "literal=`$name|actual=$name|tab=`tend\nline=`nnext")], null),
            ("escaped substitution markers do not trigger condition status reset", """
Write-Error 'escaped-condition' -ErrorAction SilentlyContinue
if($false -and "`$(Write-Output 1)"){}
"after=$?"
""", [new("Output", "after=False")], null),
            ("computed member names preserve escaped variable markers", """
$name='other'
$map=@{'$name'=7;other=9}
$map."`$name"
$map."$name"
""", [new("Output", "7"), new("Output", "9")], null),
            ("automatic status rejects common-parameter capture targets", """
try {Write-Output 1 -OutVariable '?'} catch {'out-read-only'}
"out=$?"
try {Write-Output 1 -PipelineVariable '?'} catch {'pipeline-read-only'}
"pipeline=$?"
try {Write-Error 'captured' -ErrorVariable '?' -ErrorAction SilentlyContinue} catch {'error-read-only'}
"error=$?"
""", [new("Output", "out-read-only"), new("Output", "out=True"), new("Output", "pipeline-read-only"), new("Output", "pipeline=True"), new("Output", "error-read-only"), new("Output", "error=True")], null),
        };
        var failures = new List<string>();
        foreach (var (name, script, expected, errorPattern) in cases)
        {
            try
            {
                var runtime = new PowerShellWasmRuntime();
                if (errorPattern is null) AssertRecords(name, await runtime.ExecuteAsync(script), expected);
                else await AssertFailureAsync(name, runtime, script, errorPattern);
            }
            catch (Exception exception) { failures.Add($"{name}: {exception.Message}"); }
        }
        Console.WriteLine($"Automatic status scenarios: {cases.Length - failures.Count}/{cases.Length} passed.");
        if (failures.Count != 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine + Environment.NewLine, failures));
        }
    }

    private static async ValueTask AssertFailureAsync(string name, PowerShellWasmRuntime runtime, string script, string pattern)
    {
        Exception? failure = null;
        try { await runtime.ExecuteAsync(script); }
        catch (Exception exception) { failure = exception; }
        if (failure is null || !Regex.IsMatch(failure.Message, pattern, RegexOptions.IgnoreCase))
        {
            throw new InvalidOperationException($"{name}: expected error matching '{pattern}', received '{failure?.Message ?? "no error"}'.");
        }
    }

    private static void AssertRecords(string name, PowerShellWasmResult result, PowerShellWasmOutputRecord[] expected)
    {
        if (result.Records.SequenceEqual(expected)) return;
        var expectedText = string.Join(Environment.NewLine, expected.Select(static record => $"{record.Stream}: {record.Text}"));
        var actualText = string.Join(Environment.NewLine, result.Records.Select(static record => $"{record.Stream}: {record.Text}"));
        throw new InvalidOperationException(
            $"{name}{Environment.NewLine}Expected records:{Environment.NewLine}{expectedText}" +
            $"{Environment.NewLine}Actual records:{Environment.NewLine}{actualText}");
    }
}




