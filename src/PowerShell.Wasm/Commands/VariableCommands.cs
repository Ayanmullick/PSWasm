using System.Runtime.CompilerServices;
using PSWasm.Language;

namespace PSWasm.Commands;

internal sealed class GetVariableCommand() : NameParameterCommand("Get-Variable")
{
    public override IReadOnlyCollection<string> SwitchParameters => ["ValueOnly"];

    protected override async ValueTask InvokeBoundAsync(PowerShellWasmCommandContext context, string[] names, CancellationToken cancellationToken)
    {
        var valueOnly = context.Parameters.TryGetValue("ValueOnly", out var valueOnlyValue) &&
            PowerShellWasmCommandUtilities.ToBoolean(valueOnlyValue);
        var scope = VariableCommandUtilities.GetScope(context);
        var patterns = names.DefaultIfEmpty("*");
        await foreach (var variable in VariableCommandUtilities.ResolveNamesAsync(context, patterns, scope, "Get-Variable", cancellationToken))
        {
            await context.ExecutionContext.WriteOutputAsync(valueOnly ? variable.Value : CreateVariableRecord(variable.Key, variable.Value), cancellationToken);
        }
    }

    private static Dictionary<string, object?> CreateVariableRecord(string name, object? value) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = name,
            ["Value"] = value
        };
}

internal sealed class SetVariableCommand() : NameParameterCommand("Set-Variable", mandatory: true)
{
    protected override async ValueTask InvokeBoundAsync(PowerShellWasmCommandContext context, string[] names, CancellationToken cancellationToken)
    {
        if (names.Length == 0)
        {
            throw new InvalidOperationException("Set-Variable requires a variable name.");
        }

        var scope = VariableCommandUtilities.GetScope(context);
        var value = GetValue(context);
        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var variables = context.ExecutionContext.GetRawVariables(scope, searchParents: false);
            var matches = variables.Keys.Where(variableName => PowerShellWasmWildcardPattern.MatchesCommandName(variableName, name, context, nameof(SetVariableCommand))).ToArray();
            if (matches.Length == 0)
            {
                if (!PowerShellWasmWildcardPattern.ContainsWildcardCharacters(name)) context.ExecutionContext.SetNewVariable(name, value, scope);
                continue;
            }

            // Matched variable names are literal; only a new unscoped name can contain a scope qualifier.
            foreach (var match in matches)
                await VariableCommandUtilities.CompleteWriteAsync(
                    context.ExecutionContext.SetVariableAsync(match, value, scope ?? "local", cancellationToken), nameof(SetVariableCommand));
        }
    }

    private static object? GetValue(PowerShellWasmCommandContext context)
    {
        if (context.Parameters.TryGetValue("Value", out var value))
        {
            return value;
        }

        var nameArgumentCount = context.Parameters.ContainsKey("Name") ? 0 : 1;
        return context.Arguments.Count > nameArgumentCount ? context.Arguments[nameArgumentCount] : null;
    }
}

internal sealed class ClearVariableCommand() : NameParameterCommand("Clear-Variable", mandatory: true)
{
    protected override async ValueTask InvokeBoundAsync(PowerShellWasmCommandContext context, string[] names, CancellationToken cancellationToken)
    {
        if (names.Length == 0)
        {
            throw new InvalidOperationException("Clear-Variable requires a variable name.");
        }

        var scope = VariableCommandUtilities.GetScope(context);
        await foreach (var variable in VariableCommandUtilities.ResolveNamesAsync(context, names, scope, "Clear-Variable", cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await VariableCommandUtilities.CompleteWriteAsync(
                context.ExecutionContext.ClearVariableAsync(variable.Key, scope, cancellationToken), nameof(ClearVariableCommand));
        }
    }
}

internal sealed class RemoveVariableCommand() : NameParameterCommand("Remove-Variable", mandatory: true)
{
    protected override async ValueTask InvokeBoundAsync(PowerShellWasmCommandContext context, string[] names, CancellationToken cancellationToken)
    {
        if (names.Length == 0)
        {
            throw new InvalidOperationException("Remove-Variable requires a variable name.");
        }

        var scope = VariableCommandUtilities.GetScope(context) ?? "local";
        await foreach (var variable in VariableCommandUtilities.ResolveNamesAsync(context, names, scope, "Remove-Variable", cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            context.ExecutionContext.RemoveVariable(variable.Key, scope);
        }

    }
}

internal static class VariableCommandUtilities
{
    internal static async ValueTask CompleteWriteAsync(ValueTask write, string command)
    {
        try { await write; }
        catch (Exception error)
        {
            PowerShellWasmExecutionContext.QualifyVariableCommandError(error, command);
            throw;
        }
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

    public static async IAsyncEnumerable<KeyValuePair<string, object?>> ResolveNamesAsync(PowerShellWasmCommandContext context,
        IEnumerable<string> patterns, string? scope, string command,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var commandType = command.Replace("-", "") + "Command";
        foreach (var pattern in patterns)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var variables = context.ExecutionContext.GetRawVariables(scope);
            var matches = variables.Where(item => PowerShellWasmWildcardPattern.MatchesCommandName(item.Key, pattern, context, commandType))
                .OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase).ToArray();
            if (matches.Length == 0 && !PowerShellWasmWildcardPattern.ContainsWildcardCharacters(pattern))
            {
                await context.ExecutionContext.WriteCommandErrorAsync($"VariableNotFound,Microsoft.PowerShell.Commands.{commandType}",
                    "ItemNotFoundException", $"Cannot find a variable with the name '{pattern}'.", "ObjectNotFound", command, pattern, cancellationToken);
            }
            foreach (var match in matches) yield return match;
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
