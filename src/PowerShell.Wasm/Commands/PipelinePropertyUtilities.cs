using PSWasm.Language;

namespace PSWasm.Commands;

internal static class PipelinePropertyUtilities
{
    internal static readonly object Missing = new();

    public static IReadOnlyList<object?> GetExpressions(PowerShellWasmCommandContext context)
    {
        var expressions = new List<object?>();
        if (context.Parameters.TryGetValue("Property", out var property))
            expressions.AddRange(PowerShellWasmCommandUtilities.EnumerateInput([property]));
        foreach (var argument in context.Arguments)
            expressions.AddRange(PowerShellWasmCommandUtilities.EnumerateInput([argument]));
        return expressions;
    }

    // Sort accepts directions and wildcard names. Group only accepts Expression and rejects wildcards.
    // ParameterProcessor remembers whether it has seen a dictionary when reporting validation IDs.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/OrderObjectBase.cs#L27-L45
    internal static (object Key, bool Descending) ReadOrderKey(PowerShellWasmCommandContext context,
        object? property, ref bool seenDictionary, bool? sortDescending = null)
    {
        var commandType = sortDescending.HasValue ? SortObjectCommand.CommandType : GroupObjectCommand.CommandType;
        var (expression, _, ascending, descending) = ReadProperty(context, commandType, property, ref seenDictionary);

        // Per-key direction overrides the command default unless Ascending and Descending conflict.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/OrderObjectBase.cs#L422-L455
        return (expression, ascending == descending ? sortDescending.GetValueOrDefault() : descending ?? !ascending.GetValueOrDefault());
    }

    // ParameterProcessor expands unique key prefixes and validates expressions before pipeline input.
    // Select accepts Name or Label, while only Sort supports Ascending and Descending.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/FormatAndOutput/common/Utilities/MshParameter.cs#L234-L405
    internal static (object Expression, string? Label, bool? Ascending, bool? Descending) ReadProperty(
        PowerShellWasmCommandContext context, string commandType, object? property, ref bool seenDictionary)
    {
        var selecting = commandType == SelectObjectCommand.CommandType;
        var sorting = commandType == SortObjectCommand.CommandType;
        string? label = null;
        const string expected = "{System.String, System.Management.Automation.ScriptBlock}";
        object? expression = PowerShellWasmOutput.AsNull(property);
        bool? ascending = null, descending = null;
        if (property is System.Collections.IDictionary map and not PowerShellWasmCustomObject)
        {
            seenDictionary = true;
            expression = null;
            foreach (System.Collections.DictionaryEntry entry in map)
            {
                if (entry.Key is not string name) throw Invalid("DictionaryKeyNonString",
                    $"The {PowerShellWasmDotNetBridge.GetSimpleTypeName(KeyType(entry.Key))} key type is not valid. The key must be a string.");
                if ((sorting || selecting) && name.Length == 0) throw Invalid("DictionaryKeyAmbiguous", selecting
                    ? "The  key is ambiguous; expression and name conflict."
                    : "The  key is ambiguous; expression and ascending conflict.");
                if ("Expression".StartsWith(name, StringComparison.OrdinalIgnoreCase))
                {
                    if (expression is not null) throw Duplicate(name, "expression");
                    expression = RequireValue(name, entry.Value);
                    if (expression is not (string or PowerShellWasmScriptBlock))
                        throw Invalid("DictionaryKeyIllegalValue1",
                            $"The \"{name}\" key has a type, {KeyType(expression)}, that is not valid; expected types are {expected}.");
                }
                else if (selecting && ("Name".StartsWith(name, StringComparison.OrdinalIgnoreCase) ||
                    "Label".StartsWith(name, StringComparison.OrdinalIgnoreCase)))
                {
                    if (label is not null) throw Duplicate(name, "name");
                    var value = RequireValue(name, entry.Value);
                    label = value as string ?? throw Invalid("DictionaryKeyIllegalValue2",
                        $"The \"{name}\" key has a type, {KeyType(value)}, that is not valid; expected type is System.String.");
                }
                else if (sorting && "Ascending".StartsWith(name, StringComparison.OrdinalIgnoreCase))
                {
                    if (ascending.HasValue) throw Duplicate(name, "ascending");
                    ascending = PowerShellWasmCommandUtilities.ToBoolean(entry.Value);
                }
                else if (sorting && "Descending".StartsWith(name, StringComparison.OrdinalIgnoreCase))
                {
                    if (descending.HasValue) throw Duplicate(name, "descending");
                    descending = PowerShellWasmCommandUtilities.ToBoolean(entry.Value);
                }
                else throw Invalid("DictionaryKeyIllegal", $"The {name} key is not valid.");
            }
            if (expression is null) throw Invalid("DictionaryKeyMandatoryEntry", "A mandatory entry for expression is missing.");
        }
        if (expression is not (string or PowerShellWasmScriptBlock))
            throw Invalid("DictionaryKeyUnknownType", expression is null
                ? $"The value of a parameter was null; one of the following types was expected: {expected}."
                : $"Cannot convert {KeyType(expression)} to one of the following types {expected}.");
        if (expression is "")
            throw seenDictionary
                ? Invalid("ExpressionEmptyString1", "The \"expression\" key cannot have an empty string value.")
                : Invalid("ExpressionEmptyString2", "An empty string value is not allowed.");
        if (commandType == GroupObjectCommand.CommandType && expression is string pattern && PowerShellWasmWildcardPattern.ContainsWildcardCharacters(pattern))
            throw seenDictionary
                ? Invalid("ExpressionGlobbing1", $"The \"expression\" key cannot have wildcard characters in value \"{pattern}\".")
                : Invalid("ExpressionGlobbing2", $"Wildcard characters are not allowed in \"{pattern}\".");

        return (expression, label, ascending, descending);

        object RequireValue(string name, object? value) => PowerShellWasmOutput.AsNull(value)
            ?? throw Invalid("DictionaryKeyMissingValue", $"The {name} key has no value.");

        static string KeyType(object value) => value switch
        {
            PowerShellWasmCustomObject => "System.Management.Automation.PSObject",
            PowerShellWasmScriptBlock => "System.Management.Automation.ScriptBlock",
            _ => PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(value) ?? "System.Object"
        };

        Exception Duplicate(string name, string canonical) => Invalid("DictionaryKeyDuplicate",
            $"The duplicated key \"{name}\" conflicts with \"{canonical}\".");

        Exception Invalid(string id, string details) => context.ExecutionContext.CreateCmdletException(
            selecting ? "Select-Object" : sorting ? "Sort-Object" : "Group-Object", commandType,
            "System.NotSupportedException", id, "InvalidArgument", "Specified method is not supported.", errorDetails: details);
    }

    // PSPropertyExpression captures a failed evaluation as a null value plus an exception.
    // Select and Measure use the value. Sort and Group also report the exception after evaluating the row.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/FormatAndOutput/common/Utilities/Mshexpression.cs
    internal static async ValueTask<(object? Value, Exception? Error)> EvaluateScriptAsync(
        PowerShellWasmExecutionContext context, PowerShellWasmScriptBlock scriptBlock,
        PowerShellWasmPipelineInputItem item, CancellationToken cancellationToken, object? emptyResult = null)
    {
        try
        {
            using var scope = context.EnterPropertyExpression();
            var result = await scriptBlock.InvokeCallbackAsync(item.Value, null, item.Variables,
                PowerShellWasmScriptBlockInvocation.CalculatedProperty, cancellationToken);
            return (result.Count switch { 0 => emptyResult, 1 => result[0], _ => result.ToArray() }, null);
        }
        catch (Exception error) when (error is InvalidOperationException or ArithmeticException or
            ArgumentException or InvalidCastException or FormatException)
        {
            return (null, error);
        }
    }

    // Evaluate all keys on a row, then report errors in key order. A failed expression is a present null key.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/OrderObjectBase.cs#L542-L617
    public static async ValueTask<object?[]> EvaluateAsync(PowerShellWasmExecutionContext context, string commandType,
        PowerShellWasmPipelineInputItem item, IReadOnlyList<object?> expressions, CancellationToken cancellationToken)
    {
        if (expressions.Count == 0) return [item.Value];
        var values = new object?[expressions.Count];
        List<Exception>? errors = null;
        for (var index = 0; index < expressions.Count; index++)
        {
            if (expressions[index] is PowerShellWasmScriptBlock scriptBlock)
            {
                var (value, error) = await EvaluateScriptAsync(context, scriptBlock, item, cancellationToken);
                values[index] = value;
                if (error is not null) (errors ??= []).Add(error);
            }
            else
            {
                var name = PowerShellWasmCommandUtilities.ToInvariantString(expressions[index]);
                if (!PowerShellWasmCommandUtilities.TryGetMemberValue(item.Value, name, out values[index]))
                    values[index] = Missing;
            }
        }
        if (errors is not null)
        {
            var command = commandType == GroupObjectCommand.CommandType ? "Group-Object" : "Sort-Object";
            foreach (var error in errors)
                await context.WriteOrderExpressionErrorAsync(command, commandType, error, item.Value, cancellationToken);
        }
        return values;
    }

    // ObjectCommandComparer orders absent properties last in either direction. Compare the base value
    // of an expanded field while preserving its attached properties on the emitted record.
    // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/Microsoft.PowerShell.Commands.Utility/commands/utility/ObjectCommandComparer.cs#L160-L225
    public static int Compare(IReadOnlyList<object?> left, IReadOnlyList<object?> right, bool caseSensitive,
        bool descending = false, IReadOnlyList<bool>? descendingKeys = null)
    {
        for (var index = 0; index < Math.Min(left.Count, right.Count); index++)
        {
            var a = ComparisonValue(left[index]);
            var b = ComparisonValue(right[index]);
            if (ReferenceEquals(a, b)) continue;
            if (a == Missing) return 1;
            if (b == Missing) return -1;
            var comparison = CompareKey(a, b, caseSensitive);
            if (comparison != 0) return (descendingKeys?[index] ?? descending) ? -comparison : comparison;
        }
        return left.Count.CompareTo(right.Count);
    }

    internal static object? ComparisonValue(object? key) =>
        PowerShellWasmNoteProperties.Base(PowerShellWasmOutput.AsNull(key));

    // TryCompare promotes two numbers, otherwise converts to the left type. ObjectCommandComparer
    // falls back to PSObject text on conversion failure and for non-comparable keys such as arrays.
    // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/LanguagePrimitives.cs#L895-L972
    private static int CompareKey(object? left, object? right, bool caseSensitive)
    {
        if (left is null) return IsNegative(right) ? 1 : -1;
        if (right is null) return IsNegative(left) ? -1 : 1;
        var numeric = PowerShellWasmAstExecutor.IsComparisonNumber(left);
        if (numeric && PowerShellWasmAstExecutor.IsComparisonNumber(right))
            return PowerShellWasmCommandUtilities.CompareValues(left, right);
        if (numeric || left is bool or char)
        {
            try
            {
                var operand = left.GetType() == right.GetType() ? right :
                    PowerShellWasmAstExecutor.CastValue(PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(left)!, right);
                return ((IComparable)left).CompareTo(operand);
            }
            catch (Exception error) when (error is InvalidOperationException or InvalidCastException or FormatException or OverflowException)
            {
                // Failed key conversions still participate in the text ordering.
            }
        }
        return PowerShellWasmCommandUtilities.CompareText(KeyText(left), KeyText(right), caseSensitive);
    }

    internal static string KeyText(object value) => value is System.Collections.IList
        ? PowerShellWasmAstExecutor.ToExpandableString(value, " ")
        : PowerShellWasmCommandUtilities.ToInvariantString(value);

    private static bool IsNegative(object? value) =>
        PowerShellWasmAstExecutor.IsComparisonNumber(value) &&
        PowerShellWasmAstExecutor.CompareNumbers(value!, 0) < 0;
}
