using PSWasm.Commands;

namespace PSWasm.Language;

internal sealed partial class PowerShellWasmAstExecutor
{
    // Browser command metadata is explicit. Custom hosts and script functions own their own signatures.
    // Native behavior: resolve names/aliases, bind named arguments first, then reject leftover arguments.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ParameterBinderController.cs#L414-L463
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L861-L943
    private sealed class BuiltInBinding(string command, ParameterDeclarationAst[] parameters, params string[] positions)
    {
        private const string PSObject = "System.Management.Automation.PSObject";
        private const string Block = "System.Management.Automation.ScriptBlock";
        private const string Unsupported = "unsupported";
        private static ParameterDeclarationAst P(string name, string type = "System.String", params string[] aliases) =>
            new(name, type, null, aliases, []);
        private static ParameterDeclarationAst Flag(string name, params string[] aliases) => P(name, "switch", aliases);
        private static ParameterDeclarationAst Reserved(string name) => P(name, Unsupported);
        private static readonly ParameterDeclarationAst Input = P("InputObject", PSObject);
        private static readonly ParameterDeclarationAst Property = P("Property", "System.Object[]");
        private static readonly ParameterDeclarationAst Name = P("Name", "System.String[]");
        private static readonly ParameterDeclarationAst Include = P("Include", "System.String[]");
        private static readonly ParameterDeclarationAst Exclude = P("Exclude", "System.String[]");
        private static readonly ParameterDeclarationAst WhatIf = Flag("WhatIf", "wi");
        private static readonly ParameterDeclarationAst Confirm = Flag("Confirm", "cf");

        // A reserved native name participates in prefix matching (e.g. -C for Culture/CaseSensitive)
        // but cannot silently select a different option or invoke an unsupported host facility.
        private static readonly BuiltInBinding GetVariable = new("Get-Variable",
            [Name, Flag("ValueOnly"), Include, Exclude, P("Scope")], "Name");
        private static readonly BuiltInBinding SetVariable = new("Set-Variable",
            [Name, P("Value", "System.Object"), Include, Exclude, P("Description"), P("Option", SetVariableCommand.OptionType),
             Flag("Force"), Reserved("Visibility"), Flag("PassThru"), Flag("Append"), P("Scope"), WhatIf, Confirm], "Name", "Value");
        private static readonly BuiltInBinding ClearVariable = new("Clear-Variable",
            [Name, Include, Exclude, Flag("Force"), Flag("PassThru"), P("Scope"), WhatIf, Confirm], "Name");
        private static readonly BuiltInBinding RemoveVariable = new("Remove-Variable",
            [Name, Include, Exclude, Flag("Force"), P("Scope"), WhatIf, Confirm], "Name");
        private static readonly BuiltInBinding Select = new("Select-Object",
            [Input, Property, P("ExcludeProperty", "System.String[]"), P("ExpandProperty"), Flag("Unique"), Flag("CaseInsensitive"),
             P("Last", "System.Int32"), P("First", "System.Int32"), P("Skip", "System.Int32"), P("SkipLast", "System.Int32"),
             Flag("Wait"), P("Index", "System.Int32[]"), P("SkipIndex", "System.Int32[]")], "Property");
        private static readonly BuiltInBinding Sort = new("Sort-Object",
            [Flag("Stable"), Flag("Descending"), Flag("Unique"), P("Top", "System.Int32"), P("Bottom", "System.Int32"),
             Input, Property, Reserved("Culture"), Flag("CaseSensitive")], "Property");
        private static readonly BuiltInBinding Group = new("Group-Object",
            [Flag("NoElement"), Flag("AsHashTable", "AHT"), Flag("AsString"), Input, Property,
             Reserved("Culture"), Flag("CaseSensitive")], "Property");
        private static readonly BuiltInBinding Measure = new("Measure-Object",
            [Input, P("Property", "Microsoft.PowerShell.Commands.PSPropertyExpression[]"), Flag("StandardDeviation"),
             Flag("Sum"), Flag("AllStats"), Flag("Average"), Flag("Maximum"), Flag("Minimum"),
             Flag("Line"), Flag("Word"), Flag("Character"), Flag("IgnoreWhiteSpace")], "Property");
        private static readonly BuiltInBinding Where = new("Where-Object",
            [Input, P("FilterScript", Block), P("Property"), P("Value", "System.Object"),
             .. WhereObjectCommand.ComparisonNames.Select(n => Flag(n, n.StartsWith('C') &&
                 n is not "Contains" ? [] : ["I" + n])), Flag("Not")], "Property", "Value");
        private static readonly BuiltInBinding ForEach = new("ForEach-Object",
            [Input, P("Begin", Block), P("Process", Block + "[]"), P("End", Block), P("RemainingScripts", Block + "[]"), P("MemberName"),
             P("ArgumentList", "System.Object[]", "Args")]);
        private static readonly BuiltInBinding FromJson = new("ConvertFrom-Json",
            [P("InputObject"), Flag("AsHashtable"), P("Depth", "System.Int32"), Flag("NoEnumerate"),
             P("DateKind", "Microsoft.PowerShell.Commands.JsonDateKind")], "InputObject");
        private static readonly BuiltInBinding ToJson = new("ConvertTo-Json",
            [P("InputObject", "System.Object"), P("Depth", "System.Int32"), Flag("Compress"), Flag("EnumsAsStrings"),
             Flag("AsArray"), P("EscapeHandling", "Newtonsoft.Json.StringEscapeHandling")], "InputObject");
        private static readonly BuiltInBinding ToCsv = new("ConvertTo-Csv",
            [Input, P("Delimiter", "System.Char"), Flag("IncludeTypeInformation", "ITI"), Flag("NoTypeInformation", "NTI"),
             P("QuoteFields", "System.String[]", "QF"), P("UseQuotes", "Microsoft.PowerShell.Commands.BaseCsvWritingCommand+QuoteKind", "UQ"),
             Flag("NoHeader")], "InputObject", "Delimiter");
        private static readonly BuiltInBinding FromCsv = new("ConvertFrom-Csv",
            [P("Delimiter", "System.Char"), P("InputObject", PSObject + "[]"), P("Header", "System.String[]")], "InputObject", "Delimiter");
        private static readonly BuiltInBinding ToHtml = new("ConvertTo-Html",
            [Input, Property, P("Body", "System.String[]"), P("Head", "System.String[]"), P("Title"), Flag("Fragment"),
             P("PostContent", "System.String[]"), P("PreContent", "System.String[]")], "Property", "Head", "Title", "Body");
        private static readonly BuiltInBinding FormatList = new("Format-List", [Property, Input], "Property");
        private static readonly BuiltInBinding FormatTable = new("Format-Table", [Flag("HideTableHeaders"), Property, Input], "Property");
        private static readonly BuiltInBinding SelectString = new("Select-String",
            [Input, P("Pattern", "System.String[]"), Flag("CaseSensitive"), Flag("NotMatch"), Flag("AllMatches")], "Pattern");
        private static readonly BuiltInBinding NewObject = new("New-Object",
            [P("TypeName"), P("ArgumentList", "System.Object[]", "Args")], "TypeName", "ArgumentList");
        private static readonly BuiltInBinding GetCommand = new("Get-Command", [Name], "Name");
        private static readonly BuiltInBinding Date = new("Get-Date", [P("Format"), Flag("Utc", "AsUTC")]);
        private static readonly BuiltInBinding Culture = new("Get-Culture", []);
        private static readonly BuiltInBinding UICulture = new("Get-UICulture", []);
        private static readonly BuiltInBinding Zone = new("Get-TimeZone", []);
        private static readonly BuiltInBinding OutString = new("Out-String", [Flag("Stream"), Input]);
        private static readonly BuiltInBinding Output = new("Write-Output", [Input, Flag("NoEnumerate")]);
        private static readonly BuiltInBinding Host = new("Write-Host",
            [P("Object", "System.Object", "Msg", "Message"), Flag("NoNewline"), P("Separator", "System.Object")]);
        private static readonly BuiltInBinding Information = new("Write-Information",
            [P("MessageData", "System.Object", "Msg", "Message"), P("Tags", "System.String[]")], "MessageData", "Tags");
        private static readonly BuiltInBinding Progress = new("Write-Progress",
            [P("Activity"), P("Status"), P("Id", "System.Int32"), P("PercentComplete", "System.Int32"),
             P("SecondsRemaining", "System.Int32"), P("CurrentOperation"), P("ParentId", "System.Int32"),
             Flag("Completed"), P("SourceId", "System.Int32")], "Activity", "Status", "Id");
        private static readonly ParameterDeclarationAst Message = P("Message", "System.String", "Msg");
        private static readonly BuiltInBinding WriteError = new("Write-Error",
            [Message, P("Category", "System.Management.Automation.ErrorCategory"), P("ErrorId"), P("TargetObject", "System.Object"),
             P("CategoryActivity", "System.String", "Activity"), P("CategoryReason", "System.String", "Reason"),
             P("CategoryTargetName", "System.String", "TargetName"), P("CategoryTargetType", "System.String", "TargetType")], "Message");
        private static readonly BuiltInBinding Warning = new("Write-Warning", [Message], "Message");
        private static readonly BuiltInBinding Debug = new("Write-Debug", [Message], "Message");
        private static readonly BuiltInBinding Verbose = new("Write-Verbose", [Message], "Message");

        internal static BuiltInBinding? For(IPowerShellWasmCommand? implementation, string name) => implementation switch
        {
            GetVariableCommand => GetVariable, SetVariableCommand => SetVariable,
            ClearVariableCommand => ClearVariable, RemoveVariableCommand => RemoveVariable,
            SelectObjectCommand => Select, MeasureObjectCommand => Measure, SortObjectCommand => Sort,
            GroupObjectCommand => Group, WhereObjectCommand => Where, ForEachObjectCommand => ForEach,
            ConvertFromJsonCommand => FromJson, ConvertToJsonCommand => ToJson,
            ConvertFromCsvCommand => FromCsv, ConvertToCsvCommand => ToCsv, ConvertToHtmlCommand => ToHtml,
            FormatListCommand => FormatList, FormatTableCommand => FormatTable,
            SelectStringCommand => SelectString, NewObjectCommand => NewObject, GetCommandCommand => GetCommand,
            GetDateCommand => Date, GetTimeZoneCommand => Zone,
            GetCultureCommand => name.Equals("Get-UICulture", StringComparison.OrdinalIgnoreCase) ? UICulture : Culture,
            WriteOutputCommand => Output, OutStringCommand => OutString,
            WriteStreamCommand => name.ToLowerInvariant() switch
            {
                "write-host" => Host, "write-information" => Information, "write-progress" => Progress,
                "write-error" => WriteError, "write-warning" => Warning, "write-debug" => Debug,
                "write-verbose" => Verbose, _ => null
            },
            _ => null
        };

        private readonly string _type = "Microsoft.PowerShell.Commands." + command.Replace("-", "") + "Command";
        private bool BindsRemaining => this == Host || this == Output;
        internal Exception Error(PowerShellWasmExecutionContext context, string id, string message) =>
            context.CreateCmdletException(command, _type, "ParameterBindingException", id, "InvalidArgument", message);
        internal Exception Duplicate(PowerShellWasmExecutionContext context, string name) =>
            PowerShellWasmCommandUtilities.DuplicateParameter(context, name, command, _type);

        internal ParameterDeclarationAst? Resolve(PowerShellWasmAstExecutor executor, PowerShellWasmExecutionContext context, string name)
        {
            var parameter = executor.ResolveParameter(parameters, name, true, command, this);
            if (parameter is not null && parameter.TypeName != Unsupported) return parameter;
            if (BindsRemaining) return null;
            throw Error(context, "NamedParameterNotFound", $"A parameter cannot be found that matches parameter name '{name}'.");
        }

        internal void BindPositions(Dictionary<string, object?> named, List<object?> arguments)
        {
            // Multi-position commands with optional values must fill only slots not supplied by name.
            if (this != FromCsv && this != ToCsv && this != ToHtml && this != Information && this != Progress) return;
            var next = 0;
            foreach (var position in positions)
            {
                if (next == arguments.Count) break;
                if (named.TryAdd(position, arguments[next])) next++;
            }
            arguments.RemoveRange(0, next);
        }

        internal void Validate(PowerShellWasmCommandContext context)
        {
            if (this == SetVariable && context.Parameters.GetValueOrDefault("Description") is System.Collections.IList list)
            {
                const string reason = "Specified method is not supported.";
                throw context.ExecutionContext.CreateCmdletException(command, _type, "ParameterBindingException",
                    "CannotConvertArgument", "InvalidArgument", $"Cannot convert '{list.GetType()}' to the type 'System.String' required by parameter 'Description'. {reason}",
                    new NotSupportedException(reason), "System.NotSupportedException");
            }
            // ConvertFrom-Json checks its mandatory InputObject before any extra positional values.
            if (!BindsRemaining && this != ForEach && this != FromJson)
            {
                var available = 0;
                foreach (var position in positions)
                    if (!context.Parameters.ContainsKey(position)) available++;
                if (context.Arguments.Count > available)
                {
                    var value = PowerShellWasmOutput.AsNull(context.Arguments[available]);
                    var extra = value is null ? "$null" : Convert.ToString(value, System.Globalization.CultureInfo.CurrentCulture);
                    throw Error(context.ExecutionContext, "PositionalParameterNotFound",
                        $"A positional parameter cannot be found that accepts argument '{extra}'.");
                }
            }
            foreach (var parameter in parameters)
            {
                if (parameter.TypeName != "switch" || !context.Parameters.ContainsKey(parameter.Name)) continue;
                var enabled = PowerShellWasmCommandUtilities.BindSwitch(context, parameter.Name, command, _type);
                if (parameter == Confirm && enabled)
                    throw Error(context.ExecutionContext, "ParameterBindingFailed",
                        "Interactive confirmation is unavailable in the browser. Use -WhatIf to preview the operation.");
            }
        }
    }
}
