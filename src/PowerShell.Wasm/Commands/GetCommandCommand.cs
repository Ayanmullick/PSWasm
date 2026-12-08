using PSWasm.Language;

namespace PSWasm.Commands;

internal sealed class GetCommandCommand(Func<IEnumerable<string>> getCommandNames) : NameParameterCommand("Get-Command")
{
    protected override async ValueTask InvokeBoundAsync(PowerShellWasmCommandContext context, string[] patterns, CancellationToken cancellationToken)
    {
        var catalog = getCommandNames().ToArray();
        var names = new List<string>();
        if (patterns.Length == 0) names.AddRange(catalog);

        // EndProcessing sorts discovery results only when no name or at least one wildcard was supplied.
        // Only the already registered browser commands and script functions participate in discovery.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/GetCommandCommand.cs#L481-L488
        foreach (var pattern in patterns)
        {
            var previousCount = names.Count;
            names.AddRange(catalog.Where(name =>
                PowerShellWasmWildcardPattern.MatchesCommandName(name, pattern, context, nameof(GetCommandCommand))));
            if (names.Count == previousCount && !PowerShellWasmWildcardPattern.ContainsWildcardCharacters(pattern))
            {
                var message = $"The term '{pattern}' is not recognized as a name of a cmdlet, function, script file, or executable program." +
                    Environment.NewLine + "Check the spelling of the name, or if a path was included, verify that the path is correct and try again.";
                await context.ExecutionContext.WriteCommandErrorAsync("CommandNotFoundException,Microsoft.PowerShell.Commands.GetCommandCommand",
                    "CommandNotFoundException", message, "ObjectNotFound", "Get-Command", pattern, cancellationToken);
            }
        }

        var sort = patterns.Length == 0 || patterns.Any(PowerShellWasmWildcardPattern.ContainsWildcardCharacters);
        foreach (var name in sort ? names.Order(StringComparer.OrdinalIgnoreCase) : names.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await context.ExecutionContext.WriteOutputAsync(CreateCommandRecord(name), cancellationToken);
        }

        return;
    }

    private static Dictionary<string, object?> CreateCommandRecord(string name) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = name,
            ["CommandType"] = "BrowserCommand"
        };

}
