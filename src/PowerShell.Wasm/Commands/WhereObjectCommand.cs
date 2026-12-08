using System.Text.RegularExpressions;
using PSWasm.Language;

namespace PSWasm.Commands;

internal sealed class WhereObjectCommand : IPowerShellWasmPipelineCommand
{
    private const string CommandType = "Microsoft.PowerShell.Commands.WhereObjectCommand";

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        new PowerShellWasmPerRecordProcessor(this, context, hasPipelineInput);

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        var scriptBlock = PowerShellWasmCommandUtilities.GetScriptBlock(context, "FilterScript", "Process");
        if (scriptBlock is not null)
        {
            foreach (var item in PowerShellWasmCommandUtilities.EnumeratePipelineInput(context.PipelineInput))
            {
                var filterOutput = await scriptBlock.InvokeCallbackAsync(item.Value, null, item.Variables,
                    PowerShellWasmScriptBlockInvocation.WhereFilter, cancellationToken);
                // Behavioral guidance: test the captured success result as a whole, after collapsing zero/one outputs.
                // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/InternalCommands.cs#L2233-L2254
                var matches = filterOutput.Count switch
                {
                    0 => false,
                    1 => PowerShellWasmCommandUtilities.ToBoolean(filterOutput[0]),
                    _ => true
                };
                if (matches)
                {
                    await context.ExecutionContext.WriteOutputAsync(PowerShellWasmPipelineValue.Wrap(item.Value, item.Variables), cancellationToken);
                }
            }

            return;
        }

        var propertyName = GetPropertyName(context);
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            return;
        }

        var comparison = GetComparison(context);
        var input = context.PipelineInput;
        if (context.Parameters.TryGetValue("InputObject", out var explicitInput))
        {
            if (input.Count > 0)
            {
                foreach (var item in PowerShellWasmCommandUtilities.EnumeratePipelineInput(input))
                    await context.ExecutionContext.WritePipelineBindingErrorAsync("InputObjectNotBound," + CommandType,
                        "ParameterBindingException", "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
                        "or the input and its properties do not match any of the parameters that take pipeline input.", item.Value, cancellationToken);
                return;
            }
            input = [explicitInput];
        }
        foreach (var item in PowerShellWasmCommandUtilities.EnumeratePipelineInput(input))
        {
            var (resolved, propertyValue) = await ResolvePropertyAsync(context.ExecutionContext, item.Value, propertyName, cancellationToken);
            if (!resolved) continue;
            bool matches;
            try { matches = Matches(propertyValue, comparison, context.ExecutionContext.OutputFieldSeparator); }
            catch (PowerShellWasmWildcardPattern.InvalidPatternException error)
            {
                var op = (comparison.CaseSensitive ? "C" : "I") + comparison.OperatorName.ToLowerInvariant();
                await context.ExecutionContext.WriteCommandErrorAsync("OperatorFailed," + CommandType, "PSInvalidOperationException",
                    $"The '{op}' operator failed: {error.Message}.", "InvalidOperation", "Where-Object", item.Value, cancellationToken);
                continue;
            }
            if (matches)
            {
                await context.ExecutionContext.WriteOutputAsync(PowerShellWasmPipelineValue.Wrap(item.Value, item.Variables), cancellationToken);
            }
        }
    }

    // WhereObjectCommand.GetValue checks a dictionary's exact key first, then matches ETS members.
    // The browser enumerates exposed data properties and attached notes without reflecting on CLR types.
    // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/System.Management.Automation/engine/InternalCommands.cs#L2327-L2390
    private static async ValueTask<(bool Resolved, object? Value)> ResolvePropertyAsync(
        PowerShellWasmExecutionContext execution, object? input, string pattern, CancellationToken token)
    {
        var source = PowerShellWasmNoteProperties.Base(input);
        if (source is null) return (true, null);
        if (source is System.Collections.IDictionary dictionary && source is not IReadOnlyDictionary<string, object?> && dictionary.Contains(pattern))
            return (true, dictionary[pattern]);
        if (!PowerShellWasmWildcardPattern.ContainsWildcardCharacters(pattern))
            return (true, PowerShellWasmCommandUtilities.GetMemberValue(input, pattern));

        var names = source is IReadOnlyDictionary<string, object?> properties ? properties.Keys
            : PowerShellWasmCommandUtilities.GetAdaptedPropertyNames(source);
        if (input is PowerShellWasmNoteProperties view) names = view.Notes.Keys.Concat(names);
        string[] matches;
        try
        {
            // Every native PSObject has members, even when its browser representation exposes no data properties.
            PowerShellWasmWildcardPattern.IsMatch(string.Empty, pattern, caseSensitive: false);
            matches = names.Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(name => PowerShellWasmWildcardPattern.IsMatch(name, pattern, caseSensitive: false)).ToArray();
        }
        catch (PowerShellWasmWildcardPattern.InvalidPatternException error)
        {
            throw execution.CreateCmdletException("Where-Object", CommandType, "WildcardPatternException", "RuntimeException",
                "NotSpecified", error.Message);
        }
        if (matches.Length == 0) return (true, null);
        if (matches.Length > 1)
        {
            await execution.WriteCommandErrorAsync("AmbiguousPropertyName," + CommandType, "PSArgumentException",
                $"Input name \"{pattern}\" is ambiguous. It can be resolved to multiple matched members. Possible matches include: {string.Join(' ', matches)}.",
                "InvalidArgument", "Where-Object", input, token);
            return (false, null);
        }
        if (PowerShellWasmCommandUtilities.TryGetMemberValue(input, matches[0], out var value)) return (true, value);
        return (true, PowerShellWasmCommandUtilities.TryGetAdaptedProperty(source, matches[0], out value) ? value : null);
    }

    private static string? GetPropertyName(PowerShellWasmCommandContext context)
    {
        if (context.Parameters.TryGetValue("Property", out var property))
        {
            return PowerShellWasmCommandUtilities.ToInvariantString(property);
        }

        return context.Arguments
            .Where(static argument => argument is not PowerShellWasmScriptBlock)
            .Select(PowerShellWasmCommandUtilities.ToInvariantString)
            .FirstOrDefault(static argument => !string.IsNullOrWhiteSpace(argument));
    }

    private static WhereObjectComparison GetComparison(PowerShellWasmCommandContext context)
    {
        foreach (var candidate in s_comparisons)
        {
            if (context.Parameters.TryGetValue(candidate.ParameterName, out var expected))
            {
                return candidate with { Expected = context.Parameters.GetValueOrDefault("Value", expected) };
            }
        }

        return new("Truthy", "Truthy", CaseSensitive: false, Expected: null);
    }

    private static bool Matches(object? value, WhereObjectComparison comparison, string separator) =>
        comparison.OperatorName switch
        {
            "Truthy" => PowerShellWasmCommandUtilities.ToBoolean(value),
            "EQ" => Compare(value, comparison.Expected, comparison.CaseSensitive) == 0,
            "NE" => Compare(value, comparison.Expected, comparison.CaseSensitive) != 0,
            "GE" => Compare(value, comparison.Expected, comparison.CaseSensitive) >= 0,
            "GT" => Compare(value, comparison.Expected, comparison.CaseSensitive) > 0,
            "LT" => Compare(value, comparison.Expected, comparison.CaseSensitive) < 0,
            "LE" => Compare(value, comparison.Expected, comparison.CaseSensitive) <= 0,
            "Like" or "NotLike" => WildcardMatch(value, comparison, separator),
            "Match" => Regex.IsMatch(
                PowerShellWasmCommandUtilities.ToInvariantString(value),
                PowerShellWasmCommandUtilities.ToInvariantString(comparison.Expected),
                RegexOptionsFor(comparison.CaseSensitive)),
            "NotMatch" => !Regex.IsMatch(
                PowerShellWasmCommandUtilities.ToInvariantString(value),
                PowerShellWasmCommandUtilities.ToInvariantString(comparison.Expected),
                RegexOptionsFor(comparison.CaseSensitive)),
            "Contains" => Contains(value, comparison.Expected, comparison.CaseSensitive),
            "NotContains" => !Contains(value, comparison.Expected, comparison.CaseSensitive),
            "In" => Contains(comparison.Expected, value, comparison.CaseSensitive),
            "NotIn" => !Contains(comparison.Expected, value, comparison.CaseSensitive),
            _ => false
        };

    private static int Compare(object? left, object? right, bool caseSensitive)
    {
        if (!caseSensitive)
        {
            return PowerShellWasmCommandUtilities.CompareValues(left, right);
        }

        return PowerShellWasmCommandUtilities.TryToNumber(left, out var leftNumber) &&
            PowerShellWasmCommandUtilities.TryToNumber(right, out var rightNumber)
                ? leftNumber.CompareTo(rightNumber)
                : string.Compare(
                    PowerShellWasmCommandUtilities.ToInvariantString(left),
                    PowerShellWasmCommandUtilities.ToInvariantString(right),
                    StringComparison.Ordinal);
    }

    // ParserOps.LikeOperator returns a Boolean for scalars and a collection of matching strings for arrays.
    // Where-Object tests that collection for truth. A single matching empty string is false; two are true.
    // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/System.Management.Automation/engine/lang/parserutils.cs#L1128-L1171
    private static bool WildcardMatch(object? value, WhereObjectComparison comparison, string separator)
    {
        var pattern = PowerShellWasmAstExecutor.ToExpandableString(comparison.Expected, separator);
        var negate = comparison.OperatorName == "NotLike";
        bool Match(string text) => PowerShellWasmWildcardPattern.IsMatch(text, pattern, comparison.CaseSensitive) != negate;
        value = PowerShellWasmNoteProperties.ForEnumeration(value);
        if (!PowerShellWasmAstExecutor.TryEnumerateCollectionOperatorOperand(value, out var items))
            return Match(PowerShellWasmAstExecutor.ToExpandableString(value, separator));
        var found = false;
        var truthy = false;
        foreach (var item in items)
        {
            var text = PowerShellWasmAstExecutor.ToExpandableString(item, separator);
            if (!Match(text)) continue;
            truthy = found || text.Length > 0;
            found = true;
        }
        return truthy;
    }

    private static bool Contains(object? collection, object? value, bool caseSensitive) =>
        Enumerate(collection).Any(item => Compare(item, value, caseSensitive) == 0);

    private static IEnumerable<object?> Enumerate(object? value)
    {
        if (value is null)
        {
            yield break;
        }

        if (value is string)
        {
            yield return value;
            yield break;
        }

        if (value is System.Collections.IEnumerable enumerable)
        {
            foreach (var item in enumerable)
            {
                yield return item;
            }

            yield break;
        }

        yield return value;
    }

    private static RegexOptions RegexOptionsFor(bool caseSensitive) =>
        caseSensitive ? RegexOptions.CultureInvariant : RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    private static readonly WhereObjectComparison[] s_comparisons =
    [
        new("EQ", "EQ", CaseSensitive: false, Expected: null),
        new("CEQ", "EQ", CaseSensitive: true, Expected: null),
        new("NE", "NE", CaseSensitive: false, Expected: null),
        new("CNE", "NE", CaseSensitive: true, Expected: null),
        new("GE", "GE", CaseSensitive: false, Expected: null),
        new("CGE", "GE", CaseSensitive: true, Expected: null),
        new("GT", "GT", CaseSensitive: false, Expected: null),
        new("CGT", "GT", CaseSensitive: true, Expected: null),
        new("LT", "LT", CaseSensitive: false, Expected: null),
        new("CLT", "LT", CaseSensitive: true, Expected: null),
        new("LE", "LE", CaseSensitive: false, Expected: null),
        new("CLE", "LE", CaseSensitive: true, Expected: null),
        new("Like", "Like", CaseSensitive: false, Expected: null),
        new("ILike", "Like", CaseSensitive: false, Expected: null),
        new("CLike", "Like", CaseSensitive: true, Expected: null),
        new("NotLike", "NotLike", CaseSensitive: false, Expected: null),
        new("INotLike", "NotLike", CaseSensitive: false, Expected: null),
        new("CNotLike", "NotLike", CaseSensitive: true, Expected: null),
        new("Match", "Match", CaseSensitive: false, Expected: null),
        new("CMatch", "Match", CaseSensitive: true, Expected: null),
        new("NotMatch", "NotMatch", CaseSensitive: false, Expected: null),
        new("CNotMatch", "NotMatch", CaseSensitive: true, Expected: null),
        new("Contains", "Contains", CaseSensitive: false, Expected: null),
        new("CContains", "Contains", CaseSensitive: true, Expected: null),
        new("NotContains", "NotContains", CaseSensitive: false, Expected: null),
        new("CNotContains", "NotContains", CaseSensitive: true, Expected: null),
        new("In", "In", CaseSensitive: false, Expected: null),
        new("CIn", "In", CaseSensitive: true, Expected: null),
        new("NotIn", "NotIn", CaseSensitive: false, Expected: null),
        new("CNotIn", "NotIn", CaseSensitive: true, Expected: null)
    ];

    private sealed record WhereObjectComparison(string ParameterName, string OperatorName, bool CaseSensitive, object? Expected);
}
