using System.Runtime.CompilerServices;
using PSWasm.Language;

namespace PSWasm.Commands;

// Get-Variable also accepts names by value. Clear/Remove only bind the Name property.
// Set-Variable has a separate pipeline implementation since it collects incoming values.
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Var.cs#L245-L246
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Var.cs#L1077-L1078
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Var.cs#L1226-L1227
internal abstract class VariableNameCommand(string command) : NameParameterCommand(command, mandatory: command != "Get-Variable")
{
    private readonly bool _get = command == "Get-Variable";
    private readonly string _type = "Microsoft.PowerShell.Commands." + command.Replace("-", "") + "Command";

    protected sealed override async ValueTask InvokeBoundAsync(PowerShellWasmCommandContext context, string[] names, CancellationToken token)
    {
        if (context.PipelineInput.Count == 0)
        {
            await InvokeNamesAsync(context, names, token);
            return;
        }

        foreach (var item in PowerShellWasmCommandUtilities.EnumeratePipelineValues(context.PipelineInput))
        {
            if (names.Length != 0 || !VariableCommandUtilities.TryGetName(item, out var name) && !_get)
            {
                await context.ExecutionContext.WritePipelineBindingErrorAsync("InputObjectNotBound," + _type, "ParameterBindingException",
                    VariableCommandUtilities.InputNotBound, item, token);
                continue;
            }
            var targets = new List<string>();
            if (AddNames(name, targets) is { } invalid)
            {
                var id = "ParameterArgumentValidationError" + (_get ? "" : invalid.Kind + "NotAllowed");
                var reason = PowerShellWasmOutput.AsNull(name) is null
                    ? "The argument is null or empty. Provide an argument that is not null or empty, and then try the command again."
                    : ParameterValidationRule.NullValueMessage;
                var message = _get ? $"Cannot validate argument on parameter 'Name'. {reason}"
                    : $"Cannot bind argument to parameter 'Name' because it is {invalid.Description}.";
                await context.ExecutionContext.WritePipelineBindingErrorAsync(id + "," + _type, "ParameterBindingValidationException", message, item, token);
                continue;
            }
            await InvokeNamesAsync(context, targets.ToArray(), token);
        }
    }

    protected abstract ValueTask InvokeNamesAsync(PowerShellWasmCommandContext context, string[] names, CancellationToken token);
}

internal sealed class GetVariableCommand() : VariableNameCommand("Get-Variable")
{
    public override IReadOnlyCollection<string> SwitchParameters => ["ValueOnly"];

    protected override async ValueTask InvokeNamesAsync(PowerShellWasmCommandContext context, string[] names, CancellationToken cancellationToken)
    {
        var valueOnly = PowerShellWasmCommandUtilities.BindSwitch(context, "ValueOnly", "Get-Variable", "Microsoft.PowerShell.Commands.GetVariableCommand");
        var scope = VariableCommandUtilities.GetScope(context);
        var patterns = names.DefaultIfEmpty("*");
        await foreach (var variable in VariableCommandUtilities.ResolveNamesAsync(context, patterns, scope, "Get-Variable", cancellationToken))
        {
            var result = valueOnly ? variable.Value : context.ExecutionContext.GetVariableRecord(variable.Key, variable.Value, scope);
            await context.ExecutionContext.WriteOutputAsync(result, cancellationToken);
        }
    }
}

// SetVariableCommand collects records for an explicit name. No value preserves an existing variable but creates a null new one.
// https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Var.cs#L758-L830
internal sealed class SetVariableCommand() : NameParameterCommand("Set-Variable", mandatory: true)
{
    internal const string CommandType = "Microsoft.PowerShell.Commands.SetVariableCommand";
    internal const string OptionType = "System.Management.Automation.ScopedItemOptions";
    private static readonly string[] OptionNames = Enum.GetNames<ScopedItemOptions>();
    public override IReadOnlyCollection<string> SwitchParameters => ["Force", "PassThru", "WhatIf", "Append"];

    public override IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        PowerShellWasmCommandUtilities.BindSwitch(context, "Append", "Set-Variable", CommandType)
            ? new AppendProcessor(context, GetNameArguments(context), hasPipelineInput)
            : base.CreateProcessor(context, hasPipelineInput);

    // SetVariableCommand snapshots the visible value before the pipeline runs. An explicit Value
    // appends a single item to a new list. Pipeline values use normal zero/one/many output collapse.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Var.cs#L710-L834
    private sealed class AppendProcessor(PowerShellWasmCommandContext context, string[] names, bool hasPipelineInput)
        : IPowerShellWasmPipelineProcessor
    {
        private readonly List<object?> _items = [];
        private readonly object? _value = GetValue(context);

        public ValueTask BeginAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var execution = context.ExecutionContext;
            if (names.Length == 0)
                throw execution.CreateCmdletException("Set-Variable", CommandType, "System.NullReferenceException",
                    "System.NullReferenceException", "NotSpecified", "Object reference not set to an instance of an object.");
            if (names.Length != 1)
                throw execution.CreateStatementError("System.InvalidOperationException",
                    "Operation is not valid due to the current state of the object.", "SetVariableAppend," + CommandType,
                    targetObject: names, category: "InvalidOperation", activity: "Set-Variable");

            // Lookup follows the supplied name, even when -Scope directs the eventual write elsewhere.
            var path = PowerShellWasmExecutionContext.ParseVariablePath(names[0]);
            if (execution.GetRawVariables(path.Scope).TryGetValue(path.Name, out var current))
            {
                if (current is IList<object?> list) _items.AddRange(list);
                else _items.Add(PowerShellWasmOutput.AsNull(current));
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask ProcessAsync(object? record, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var item = PowerShellWasmPipelineValue.Unwrap(record);
            if (!PowerShellWasmOutput.IsNoOutput(_value))
                return context.ExecutionContext.WritePipelineBindingErrorAsync("InputObjectNotBound," + CommandType,
                    "ParameterBindingException", VariableCommandUtilities.InputNotBound, item, token);
            if (!PowerShellWasmOutput.IsNoOutput(item)) _items.Add(item);
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteAsync(CancellationToken token)
        {
            object? result;
            if (!PowerShellWasmOutput.IsNoOutput(_value))
            {
                if (!hasPipelineInput) _items.Add(_value);
                result = _items;
            }
            else result = _items.Count switch { 0 => PowerShellWasmOutput.NoOutput, 1 => _items[0], _ => _items.ToArray() };
            return SetVariablesAsync(context, names, result, VariableCommandUtilities.GetScope(context), token);
        }
    }

    // Accept distinct prefixes and comma-delimited names without loading PowerShell assemblies
    // or providing general-purpose enum type lookup to the script.
    internal static ScopedItemOptions BindOptions(PowerShellWasmExecutionContext context, object? input)
    {
        var value = PowerShellWasmOutput.AsNull(input);
        if (value is null)
            throw context.CreateCmdletException("Set-Variable", CommandType, "ParameterBindingException", "ParameterBindingFailed",
                "WriteError", $"Cannot bind parameter 'Option' to the target. Exception setting \"Option\": \"Cannot convert null to type \"{OptionType}\" " +
                "due to enumeration values that are not valid. Specify one of the following enumeration values and try again. " +
                $"The possible enumeration values are \"{string.Join(",", OptionNames)}\".\"");
        var text = string.Join(",", PowerShellWasmOutput.Enumerate(value).Select(PowerShellWasmCommandUtilities.ToInvariantString));
        return ParseOptions(text, context);
    }

    internal static ScopedItemOptions ParseOptions(string text, PowerShellWasmExecutionContext? context = null)
    {
        var options = ScopedItemOptions.None;
        foreach (var word in text.Split(',', StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(word, out var number))
            {
                if ((uint)number > 31)
                    throw Invalid(" due to enumeration values that are not valid. Specify one of the following enumeration values and try again. " +
                        $"The possible enumeration values are \"{string.Join(",", OptionNames)}\".");
                options |= (ScopedItemOptions)number;
                continue;
            }
            var name = word.Length == 0 ? null : Array.Find(OptionNames, n => n.StartsWith(word, StringComparison.OrdinalIgnoreCase));
            if (name is null)
                throw Invalid($". Error: \"Unable to match the identifier name {text} to a valid enumerator name. " +
                    $"Specify one of the following enumerator names and try again:{Environment.NewLine}{string.Join(", ", OptionNames)}\"");
            options |= Enum.Parse<ScopedItemOptions>(name);
        }
        return options;

        Exception Invalid(string reason) => context is null ? new InvalidOperationException($"Invalid variable option '{text}'.") :
            context.CreateCmdletException("Set-Variable", CommandType, "ParameterBindingException",
            "CannotConvertArgumentNoMessage", "InvalidArgument", $"Cannot bind parameter 'Option'. Cannot convert value \"{text}\" to type \"{OptionType}\"{reason}");
    }

    protected override async ValueTask InvokeBoundAsync(PowerShellWasmCommandContext context, string[] names, CancellationToken cancellationToken)
    {
        if (PowerShellWasmCommandUtilities.BindSwitch(context, "Append", "Set-Variable", CommandType))
        {
            var processor = new AppendProcessor(context, names, context.PipelineInput.Count != 0);
            await processor.BeginAsync(cancellationToken);
            foreach (var record in context.PipelineInput) await processor.ProcessAsync(record, cancellationToken);
            await processor.CompleteAsync(cancellationToken);
            return;
        }
        var scope = VariableCommandUtilities.GetScope(context);
        var value = GetValue(context);
        if (names.Length == 0 && context.PipelineInput.Count == 0)
            throw new InvalidOperationException("Set-Variable requires a variable name.");

        if (context.PipelineInput.Count == 0)
        {
            await SetVariablesAsync(context, names, value, scope, cancellationToken);
            return;
        }

        var records = PowerShellWasmCommandUtilities.EnumeratePipelineValues(context.PipelineInput);
        var bindValue = PowerShellWasmOutput.IsNoOutput(value);
        if (names.Length != 0 && bindValue)
        {
            var items = records.ToArray();
            value = items.Length switch { 0 => PowerShellWasmOutput.NoOutput, 1 => items[0], _ => items };
        }
        else
        {
            foreach (var item in records)
            {
                // Name binds by property, but Value binds to the whole record. Hashtable keys are not properties.
                if (names.Length == 0 && VariableCommandUtilities.TryGetName(item, out var name))
                {
                    var targets = new List<string>();
                    if (AddNames(name, targets) is { } invalid)
                        await context.ExecutionContext.WritePipelineBindingErrorAsync($"ParameterArgumentValidationError{invalid.Kind}NotAllowed,{CommandType}",
                            "ParameterBindingValidationException", $"Cannot bind argument to parameter 'Name' because it is {invalid.Description}.", item, cancellationToken);
                    else
                        await SetVariablesAsync(context, targets, bindValue ? item : value, scope, cancellationToken);
                    continue;
                }

                var id = bindValue ? "InputObjectMissingMandatory" : "InputObjectNotBound";
                var message = bindValue
                    ? "The input object cannot be bound because it did not contain the information required to bind all mandatory parameters:  Name"
                    : VariableCommandUtilities.InputNotBound;
                await context.ExecutionContext.WritePipelineBindingErrorAsync(id + "," + CommandType, "ParameterBindingException", message, item, cancellationToken);
            }
        }
        if (names.Length != 0) await SetVariablesAsync(context, names, value, scope, cancellationToken);
    }

    private static async ValueTask SetVariablesAsync(PowerShellWasmCommandContext context, IEnumerable<string> names, object? value,
        string? scope, CancellationToken cancellationToken)
    {
        var options = context.Parameters.TryGetValue("Option", out var raw)
            ? raw is ScopedItemOptions bound ? bound : BindOptions(context.ExecutionContext, raw) : (ScopedItemOptions?)null;
        var force = PowerShellWasmCommandUtilities.BindSwitch(context, "Force", "Set-Variable", CommandType);
        var passThru = PowerShellWasmCommandUtilities.BindSwitch(context, "PassThru", "Set-Variable", CommandType);
        var whatIf = VariableCommandUtilities.WhatIf(context, "Set-Variable", CommandType);
        await foreach (var match in VariableCommandUtilities.ResolveNamesAsync(context, names, scope, "Set-Variable", cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (whatIf)
            {
                await VariableCommandUtilities.PreviewAsync(context, "Set", match.Key, cancellationToken, value);
                continue;
            }
            // Matched variable names are literal; only a new unscoped name can contain a scope qualifier.
            await context.ExecutionContext.WriteVariableCommandAsync("Set-Variable", match.Key, match.Create ? scope : scope ?? "local",
                value, options, force, passThru, cancellationToken, create: match.Create,
                description: PowerShellWasmOutput.AsNull(context.Parameters.GetValueOrDefault("Description")) is null
                    ? null : context.GetString("Description"));
        }
    }

    private static object? GetValue(PowerShellWasmCommandContext context)
    {
        if (context.Parameters.TryGetValue("Value", out var value))
        {
            return value;
        }

        var nameArgumentCount = context.Parameters.ContainsKey("Name") ? 0 : 1;
        return context.Arguments.Count > nameArgumentCount ? context.Arguments[nameArgumentCount] : PowerShellWasmOutput.NoOutput;
    }
}

internal sealed class ClearVariableCommand() : VariableNameCommand("Clear-Variable")
{
    public override IReadOnlyCollection<string> SwitchParameters => ["Force", "PassThru", "WhatIf"];

    protected override async ValueTask InvokeNamesAsync(PowerShellWasmCommandContext context, string[] names, CancellationToken cancellationToken)
    {
        if (names.Length == 0)
        {
            throw new InvalidOperationException("Clear-Variable requires a variable name.");
        }

        var scope = VariableCommandUtilities.GetScope(context);
        const string type = "Microsoft.PowerShell.Commands.ClearVariableCommand";
        var force = PowerShellWasmCommandUtilities.BindSwitch(context, "Force", "Clear-Variable", type);
        var passThru = PowerShellWasmCommandUtilities.BindSwitch(context, "PassThru", "Clear-Variable", type);
        var whatIf = VariableCommandUtilities.WhatIf(context, "Clear-Variable", type);
        await foreach (var variable in VariableCommandUtilities.ResolveNamesAsync(context, names, scope, "Clear-Variable", cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (whatIf)
            {
                await VariableCommandUtilities.PreviewAsync(context, "Clear", variable.Key, cancellationToken);
                continue;
            }
            await context.ExecutionContext.WriteVariableCommandAsync("Clear-Variable", variable.Key, scope, null, null,
                force, passThru, cancellationToken);
        }
    }
}

internal sealed class RemoveVariableCommand() : VariableNameCommand("Remove-Variable")
{
    public override IReadOnlyCollection<string> SwitchParameters => ["Force", "WhatIf"];

    protected override async ValueTask InvokeNamesAsync(PowerShellWasmCommandContext context, string[] names, CancellationToken cancellationToken)
    {
        if (names.Length == 0)
        {
            throw new InvalidOperationException("Remove-Variable requires a variable name.");
        }

        var scope = VariableCommandUtilities.GetScope(context) ?? "local";
        const string type = "Microsoft.PowerShell.Commands.RemoveVariableCommand";
        var force = PowerShellWasmCommandUtilities.BindSwitch(context, "Force", "Remove-Variable", type);
        var whatIf = VariableCommandUtilities.WhatIf(context, "Remove-Variable", type);
        await foreach (var variable in VariableCommandUtilities.ResolveNamesAsync(context, names, scope, "Remove-Variable", cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (whatIf)
            {
                await VariableCommandUtilities.PreviewAsync(context, "Remove", variable.Key, cancellationToken);
                continue;
            }
            await context.ExecutionContext.WriteVariableCommandAsync("Remove-Variable", variable.Key, scope, null, null,
                force, false, cancellationToken);
        }

    }
}

internal static class VariableCommandUtilities
{
    internal const string InputNotBound =
        "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
        "or the input and its properties do not match any of the parameters that take pipeline input.";

    internal static bool TryGetName(object? item, out object? name)
    {
        if (item is not (System.Collections.Hashtable or System.Collections.Specialized.OrderedDictionary) &&
            PowerShellWasmCommandUtilities.TryGetMemberValue(item, "Name", out name)) return true;
        name = item;
        return false;
    }

    internal static bool WhatIf(PowerShellWasmCommandContext context, string command, string type) =>
        context.Parameters.ContainsKey("WhatIf")
            ? PowerShellWasmCommandUtilities.BindSwitch(context, "WhatIf", command, type)
            : PowerShellWasmCommandUtilities.ToBoolean(context.ExecutionContext.GetRawVariable("WhatIfPreference"));

    // Preview the resolved target before changing a value, options, or scope. A preview never emits a PassThru record.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Var.cs#L968-L984
    internal static ValueTask PreviewAsync(PowerShellWasmCommandContext context, string verb, string name, CancellationToken token, object? value = null)
    {
        var suffix = verb == "Set" ? $" Value: {PowerShellWasmOutput.AsNull(value)}" : "";
        return context.ExecutionContext.WriteWhatIfAsync($"What if: Performing the operation \"{verb} variable\" on target \"Name: {name}{suffix}\".", token);
    }

    // Behavioral guidance: variable cmdlets select an exact -Scope view; only unscoped Get/Clear search parents.
    // Removal defaults to local. The cmdlet matches name patterns against that view.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Var.cs#L148-L160
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Var.cs#L1140-L1169
    public static string? GetScope(PowerShellWasmCommandContext context)
    {
        if (!context.Parameters.ContainsKey("Scope")) return null;
        var scope = context.GetString("Scope");
        return string.IsNullOrEmpty(scope)
            ? throw new InvalidOperationException("The Scope parameter cannot be null or empty.") : scope;
    }

    // Follow GetMatchingVariables: test literals before lookup, then filter the scoped names. A filtered
    // literal must never trigger Set-Variable creation or a VariableNotFound error. No provider expansion.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Var.cs#L93-L223
    public static async IAsyncEnumerable<(string Key, object? Value, bool Create)> ResolveNamesAsync(PowerShellWasmCommandContext context,
        IEnumerable<string> patterns, string? scope, string command,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var commandType = command.Replace("-", "") + "Command";
        var setting = command == "Set-Variable";
        var include = Filters("Include");
        var exclude = Filters("Exclude");
        foreach (var pattern in patterns)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var wildcard = PowerShellWasmWildcardPattern.ContainsWildcardCharacters(pattern);
            if (!wildcard && !Allowed(pattern)) continue;
            var variables = context.ExecutionContext.GetRawVariables(scope, searchParents: !setting);
            var matches = new List<KeyValuePair<string, object?>>();
            var found = false;
            foreach (var item in variables)
            {
                var nameMatch = PowerShellWasmWildcardPattern.MatchesCommandName(item.Key, pattern, context, commandType);
                var allowed = Allowed(item.Key);
                if (!nameMatch) continue;
                found = true;
                if (allowed) matches.Add(item);
            }
            if (!wildcard && !found)
            {
                if (setting) yield return (pattern, null, true);
                else await context.ExecutionContext.WriteCommandErrorAsync($"VariableNotFound,Microsoft.PowerShell.Commands.{commandType}",
                    "ItemNotFoundException", $"Cannot find a variable with the name '{pattern}'.", "ObjectNotFound", command, pattern, cancellationToken);
            }
            if (command == "Get-Variable") matches.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key));
            foreach (var match in matches) yield return (match.Key, match.Value, false);
        }

        string[] Filters(string name) => context.Parameters.TryGetValue(name, out var value)
            ? PowerShellWasmOutput.Enumerate(value).Select(PowerShellWasmCommandUtilities.ToInvariantString)
                .Where(static text => text.Length != 0).ToArray() : [];

        bool Allowed(string name)
        {
            // Both lists are evaluated even when the include list rejects the current name.
            var included = include.Length == 0 || MatchesAny(name, include);
            var excluded = exclude.Length != 0 && MatchesAny(name, exclude);
            return included && !excluded;
        }

        bool MatchesAny(string name, string[] filters)
        {
            foreach (var filter in filters)
                if (PowerShellWasmWildcardPattern.MatchesCommandName(name, filter, context, commandType)) return true;
            return false;
        }
    }

    public static IEnumerable<string> EnumerateNames(object? value)
    {
        foreach (var item in PowerShellWasmCommandUtilities.EnumerateInput([value]))
        {
            var name = PowerShellWasmCommandUtilities.ToInvariantString(item);
            if (!string.IsNullOrWhiteSpace(name))
            {
                yield return name;
            }
        }
    }

    // DOM session names expose the original simple '*' and '?' matching contract.
    public static bool NameMatches(string name, string pattern)
    {
        if (!HasWildcard(pattern))
        {
            return name.Equals(pattern, StringComparison.OrdinalIgnoreCase);
        }

        return MatchWildcard(name, pattern);
    }

    public static bool HasWildcard(string value) =>
        value.Contains('*', StringComparison.Ordinal) || value.Contains('?', StringComparison.Ordinal);

    private static bool MatchWildcard(string name, string pattern)
    {
        var nameIndex = 0;
        var patternIndex = 0;
        var starIndex = -1;
        var matchIndex = 0;

        while (nameIndex < name.Length)
        {
            if (patternIndex < pattern.Length &&
                (pattern[patternIndex] == '?' || char.ToUpperInvariant(pattern[patternIndex]) == char.ToUpperInvariant(name[nameIndex])))
            {
                nameIndex++;
                patternIndex++;
                continue;
            }

            if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starIndex = patternIndex++;
                matchIndex = nameIndex;
                continue;
            }

            if (starIndex != -1)
            {
                patternIndex = starIndex + 1;
                nameIndex = ++matchIndex;
                continue;
            }

            return false;
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
        {
            patternIndex++;
        }

        return patternIndex == pattern.Length;
    }
}
