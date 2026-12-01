using PSWasm;

internal static class ParameterSetVerification
{
    public static async ValueTask VerifyAsync()
    {
        await VerifyAsync("named, default, aliases and splats", """
function Read-Choice { [CmdletBinding(DefaultParameterSetName='ById')]param(
    [Parameter(ParameterSetName='ById')][Alias('i')]$Id,[Parameter(ParameterSetName='ByName')]$Name)
    "$($PSCmdlet.ParameterSetName)/$Id/$Name"
}
Read-Choice; Read-Choice -i 4; $opts=@{Name='x'}; Read-Choice @opts
try { Read-Choice -Id 1 -Name x } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
""", ["ById//", "ById/4/", "ByName//x", "AmbiguousParameterSet,Read-Choice", "Parameter set cannot be resolved using the specified named parameters. One or more parameters issued cannot be used together or an insufficient number of parameters were provided."]);

        await VerifyAsync("ambiguous empty call and independent nested invocations", """
function Inner { [CmdletBinding()]param() $PSCmdlet.ParameterSetName }
function Outer { [CmdletBinding()]param([Parameter(ParameterSetName='Red')]$R,[Parameter(ParameterSetName='Blue')]$B,
    $Name=$PSCmdlet.ParameterSetName) "$Name/$($PSCmdlet.ParameterSetName)"; Inner; $PSCmdlet.ParameterSetName }
try { Outer } catch {$_.FullyQualifiedErrorId}
Outer -R 1; Outer -B 2
""", ["AmbiguousParameterSet,Outer", "Red/Red", "__AllParameterSets", "Red", "Blue/Blue", "__AllParameterSets", "Blue"]);

        await VerifyAsync("explicit positions prefer native type then the default set", """
function Read-Slot { [CmdletBinding(DefaultParameterSetName='Number')]param(
    [Parameter(Position=0,ParameterSetName='Text')][string]$Text,
    [Parameter(Position=0,ParameterSetName='Number')][int]$Number)
    "$($PSCmdlet.ParameterSetName)/$Text/$Number"
}
Read-Slot 7; Read-Slot seven; Read-Slot -Text named
try { Read-Slot -Text named 3 } catch { $_.FullyQualifiedErrorId }
""", ["Number//7", "Text/seven/0", "Text/named/0", "PositionalParameterNotFound,Read-Slot"]);

        await VerifyAsync("pipeline records select a new set for each matching type", """
function Read-Row { [CmdletBinding(DefaultParameterSetName='Text')]param(
    [Parameter(ValueFromPipeline,ParameterSetName='Number')][int]$Number,
    [Parameter(ValueFromPipeline,ParameterSetName='Text')][string]$Text)
    begin {"begin/$($PSCmdlet.ParameterSetName)"}
    process {"$($PSCmdlet.ParameterSetName)/$Number/$Text"}
    end {"end/$($PSCmdlet.ParameterSetName)"}
}
3,'seven',4 | Read-Row
""", ["begin/Text", "Number/3/", "Text/0/seven", "Number/4/", "end/Number"]);

        await VerifyAsync("property pipeline ambiguity does not stop subsequent records", """
function Read-Row { param([Parameter(ValueFromPipelineByPropertyName,ParameterSetName='First')][Alias('F')]$First,
    [Parameter(ValueFromPipelineByPropertyName,ParameterSetName='Last')]$Last)
    begin {"begin/$($PSCmdlet.ParameterSetName)"}
    process {"$($PSCmdlet.ParameterSetName)/$First/$Last"}
}
@([pscustomobject]@{F='a'},[pscustomobject]@{First='b';Last='c'},[pscustomobject]@{Last='d'}) | Read-Row -ErrorAction SilentlyContinue
$Error[0].FullyQualifiedErrorId
""", ["begin/__AllParameterSets", "First/a/", "Last//d", "AmbiguousParameterSet,Read-Row"]);

        await VerifyAsync("per-set pipeline and position attributes on a shared parameter", """
function Read-Fields { [CmdletBinding()]param(
    [Parameter(ParameterSetName='ById')]$Id,[Parameter(ParameterSetName='ByName')]$Name,
    [Parameter(ParameterSetName='ById',Position=0,ValueFromPipeline)]
    [Parameter(ParameterSetName='ByName',Position=1,ValueFromPipelineByPropertyName)]$Value)
    process {"$($PSCmdlet.ParameterSetName)/$Value"}
}
Read-Fields -Id 7 first; Read-Fields -Name x second
'third' | Read-Fields -Id 3
[pscustomobject]@{Value='fourth'} | Read-Fields -Name label
""", ["ById/first", "ByName/second", "ById/third", "ByName/fourth"]);

        await VerifyAsync("dot invocation restores caller cmdlet and set-specific mandatory checks", """
function Outer { [CmdletBinding(DefaultParameterSetName='A')]param([Parameter(ParameterSetName='A')]$A,[Parameter(ParameterSetName='B')]$B)
    . { [CmdletBinding()]param(); $PSCmdlet.ParameterSetName }
    $PSCmdlet.ParameterSetName
}
Outer -B blue
function Read-Required { [CmdletBinding()]param([Parameter(ParameterSetName='A',Mandatory)]$A,[Parameter(ParameterSetName='B')]$B)
    $PSCmdlet.ParameterSetName }
Read-Required; Read-Required -A red
""", ["__AllParameterSets", "B", "B", "A"]);

        await VerifyAsync("unresolved sets precede leftover argument errors", """
function Read-Set {param([Parameter(ParameterSetName='One')]$A,[Parameter(ParameterSetName='Two')]$B) $PSCmdlet.ParameterSetName}
try { Read-Set x } catch { $_.FullyQualifiedErrorId }
try { Read-Set -A a x } catch { $_.FullyQualifiedErrorId }
function Read-Rest { [CmdletBinding(DefaultParameterSetName='Two')]param(
    [Parameter(ValueFromRemainingArguments,ParameterSetName='One')]$A,
    [Parameter(ValueFromRemainingArguments,ParameterSetName='Two')]$B) $PSCmdlet.ParameterSetName }
try { Read-Rest x y } catch { $_.FullyQualifiedErrorId; $_.Exception.Message }
""", ["AmbiguousParameterSet,Read-Set", "PositionalParameterNotFound,Read-Set", "AmbiguousParameterSet,Read-Rest", "Parameter set cannot be resolved using the specified named parameters. One or more parameters issued cannot be used together or an insufficient number of parameters were provided."]);

        await VerifyAsync("mandatory set selection only considers the current pipeline record", """
function Read-Row { param([Parameter(ValueFromPipelineByPropertyName)]$Common,
    [Parameter(ValueFromPipelineByPropertyName,ParameterSetName='X',Mandatory)]$X,
    [Parameter(ValueFromPipelineByPropertyName,ParameterSetName='Y')]$Y)
    process {"$($PSCmdlet.ParameterSetName)/$Common/$X/$Y"}
}
@([pscustomobject]@{X=1},[pscustomobject]@{Common=2},[pscustomobject]@{Y=3}) | Read-Row
function Read-Value { param([Parameter(ParameterSetName='X')]$X,[Parameter(ParameterSetName='Y')]$Y,
    [Parameter(ParameterSetName='X',Mandatory)][Parameter(ParameterSetName='Y',ValueFromPipeline)]$Value)
    begin {'begin'} process {$PSCmdlet.ParameterSetName}
}
try { 5 | Read-Value -X x } catch { $_.FullyQualifiedErrorId }
""", ["X//1/", "Y/2//", "Y///3", "MissingMandatoryParameter,Read-Value"]);

        await VerifyAsync("default pipeline set binds a matching property before competing conversions", """
function Read-Pair { [CmdletBinding(DefaultParameterSetName='First')]param(
    [Parameter(ValueFromPipelineByPropertyName,ParameterSetName='First')][int]$X,
    [Parameter(ValueFromPipelineByPropertyName,ParameterSetName='Last')][int]$Y)
    process {"$($PSCmdlet.ParameterSetName)/$X/$Y"}
}
[pscustomobject]@{X='4';Y='bad'} | Read-Pair
[pscustomobject]@{Y='5'} | Read-Pair
""", ["First/4/0", "Last/0/5"]);
    }

    private static async ValueTask VerifyAsync(string scenario, string script, string[] expected)
    {
        var result = await new PowerShellWasmRuntime().ExecuteAsync(script);
        if (result.Records.Any(r => r.Stream != "Output") || !result.Output.SequenceEqual(expected))
        {
            throw new InvalidOperationException($"Parameter set selection ({scenario}) expected {string.Join(", ", expected)}. " +
                $"Actual: {result.Text}");
        }
    }
}
