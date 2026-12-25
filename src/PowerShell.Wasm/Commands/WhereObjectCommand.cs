using PSWasm.Language;
using Op = PSWasm.Language.PowerShellWasmBinaryOperator;

namespace PSWasm.Commands;

internal sealed class WhereObjectCommand : IPowerShellWasmPipelineCommand
{
    internal const string CommandType = "Microsoft.PowerShell.Commands.WhereObjectCommand";

    public IReadOnlyCollection<string> SwitchParameters => ["Not"];

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput)
    {
        var comparisons = ComparisonNames.Count(context.Parameters.ContainsKey);
        if (comparisons > 1 || comparisons > 0 && context.Parameters.ContainsKey("FilterScript"))
            throw context.ExecutionContext.CreateCmdletException("Where-Object", CommandType, "ParameterBindingException",
                "AmbiguousParameterSet", "InvalidArgument", PowerShellWasmAstExecutor.AmbiguousSetMessage);
        if (context.Parameters.ContainsKey("Not"))
        {
            PowerShellWasmCommandUtilities.BindSwitch(context, "Not", "Where-Object", CommandType);
            if (context.Parameters.ContainsKey("Value") || context.Parameters.ContainsKey("FilterScript") || GetComparison(context) is not null)
                throw context.ExecutionContext.CreateCmdletException("Where-Object", CommandType, "ParameterBindingException",
                    "AmbiguousParameterSet", "InvalidArgument", PowerShellWasmAstExecutor.AmbiguousSetMessage);
            var positional = context.Parameters.ContainsKey("Property") ? 0 : 1;
            if (context.Arguments.Count > positional)
            {
                var extra = PowerShellWasmOutput.AsNull(context.Arguments[positional]) ?? "$null";
                throw context.ExecutionContext.CreateCmdletException("Where-Object", CommandType, "ParameterBindingException",
                    "PositionalParameterNotFound", "InvalidArgument", $"A positional parameter cannot be found that accepts argument '{extra}'.");
            }
            if (string.IsNullOrEmpty(GetPropertyName(context)))
                throw context.ExecutionContext.CreateCmdletException("Where-Object", CommandType, "ParameterBindingValidationException",
                    "ParameterArgumentValidationError", "InvalidData", "Cannot validate argument on parameter 'Property'. " +
                    "The argument is null or empty. Provide an argument that is not null or empty, and then try the command again.");
        }
        return new PowerShellWasmPerRecordProcessor(this, context, hasPipelineInput);
    }

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        // Binding Not selects the unary property test even for -Not:$false. A positional block is then a property name.
        // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/InternalCommands.cs#L1955-L1969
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
        var negate = context.Parameters.ContainsKey("Not");
        var scriptBlock = negate ? null : PowerShellWasmCommandUtilities.GetScriptBlock(context, "FilterScript", "Process");
        if (scriptBlock is not null)
        {
            foreach (var item in PowerShellWasmCommandUtilities.EnumeratePipelineInput(input))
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
        if (string.IsNullOrEmpty(propertyName))
        {
            return;
        }

        var comparison = GetComparison(context);
        if (input.Count != 0 && !negate)
        {
            var hasValue = context.Parameters.ContainsKey("Value") || context.Arguments.Count > (context.Parameters.ContainsKey("Property") ? 0 : 1);
            if (comparison is not null && !hasValue)
                throw context.ExecutionContext.CreateCmdletException("Where-Object", CommandType, "PSArgumentException",
                    "ValueNotSpecifiedForWhereObject", "InvalidArgument", "The specified operator requires both the -Property and -Value parameters. " +
                    "Provide values for both parameters, and then try the command again.");
            if (comparison is null && hasValue)
                throw context.ExecutionContext.CreateCmdletException("Where-Object", CommandType, "PSArgumentException",
                    "OperatorNotSpecified", "InvalidArgument", "An operator is required to compare the two specified values. " +
                    "Include a valid operator in the command, and then try the command again. For example, Get-Process | Where-Object -Property Name -eq Idle");
        }
        foreach (var item in PowerShellWasmCommandUtilities.EnumeratePipelineInput(input))
        {
            var (resolved, propertyValue) = await ResolvePropertyAsync(context.ExecutionContext, item.Value, propertyName, cancellationToken);
            if (!resolved) continue;
            // Like WhereObjectCommand.ProcessRecord, test the operator's entire result for truth.
            // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/InternalCommands.cs#L2282-L2318
            var result = propertyValue;
            if (comparison is { } filter)
            {
                try { result = context.ExecutionContext.Executor.EvaluateOperator(propertyValue, filter.Operator, filter.Expected); }
                catch (InvalidOperationException error)
                {
                    var name = filter.Name.ToLowerInvariant();
                    var op = name[0] == 'c' ? "C" + name[1..] : "I" + name.TrimStart('i');
                    var badArgument = error.InnerException is ArgumentException;
                    var id = badArgument ? "BadOperatorArgument," : "OperatorFailed,";
                    var message = badArgument ? $"The argument to operator '{op}' is not valid: {error.Message}."
                        : $"The '{op}' operator failed: {error.InnerException?.Message ?? error.Message}.";
                    await context.ExecutionContext.WriteCommandErrorAsync(id + CommandType,
                        badArgument ? "PSArgumentException" : "PSInvalidOperationException", message,
                        badArgument ? "InvalidArgument" : "InvalidOperation", "Where-Object", item.Value, cancellationToken);
                    continue;
                }
            }
            if (PowerShellWasmCommandUtilities.ToBoolean(result) != negate)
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

    private static string GetPropertyName(PowerShellWasmCommandContext context) =>
        PowerShellWasmCommandUtilities.ToInvariantString(
            context.Parameters.GetValueOrDefault("Property", context.Arguments.FirstOrDefault()));

    private static (string Name, Op Operator, object? Expected)? GetComparison(PowerShellWasmCommandContext context)
    {
        foreach (var (name, op) in s_comparisons)
        {
            if (context.Parameters.ContainsKey(name))
            {
                var position = context.Parameters.ContainsKey("Property") ? 0 : 1;
                return (name, op, context.Parameters.GetValueOrDefault("Value", context.Arguments.ElementAtOrDefault(position)));
            }
        }
        return null;
    }

    internal static IEnumerable<string> ComparisonNames =>
        s_comparisons.Select(pair => pair.Name).Where(name => name is not ("ILike" or "INotLike"));

    private static readonly (string Name, Op Operator)[] s_comparisons =
    [
        ("EQ", Op.Equal),
        ("CEQ", Op.CaseSensitiveEqual),
        ("NE", Op.NotEqual),
        ("CNE", Op.CaseSensitiveNotEqual),
        ("GE", Op.GreaterThanOrEqual),
        ("CGE", Op.CaseSensitiveGreaterThanOrEqual),
        ("GT", Op.GreaterThan),
        ("CGT", Op.CaseSensitiveGreaterThan),
        ("LT", Op.LessThan),
        ("CLT", Op.CaseSensitiveLessThan),
        ("LE", Op.LessThanOrEqual),
        ("CLE", Op.CaseSensitiveLessThanOrEqual),
        ("Like", Op.Like),
        ("ILike", Op.Like),
        ("CLike", Op.CaseSensitiveLike),
        ("NotLike", Op.NotLike),
        ("INotLike", Op.NotLike),
        ("CNotLike", Op.CaseSensitiveNotLike),
        ("Match", Op.Match),
        ("CMatch", Op.CaseSensitiveMatch),
        ("NotMatch", Op.NotMatch),
        ("CNotMatch", Op.CaseSensitiveNotMatch),
        ("Contains", Op.Contains),
        ("CContains", Op.CaseSensitiveContains),
        ("NotContains", Op.NotContains),
        ("CNotContains", Op.CaseSensitiveNotContains),
        ("In", Op.In),
        ("CIn", Op.CaseSensitiveIn),
        ("NotIn", Op.NotIn),
        ("CNotIn", Op.CaseSensitiveNotIn)
    ];
}
