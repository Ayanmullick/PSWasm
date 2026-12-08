using System.Globalization;

namespace PSWasm.Commands;

// Bind the Name argument before the pipeline starts, including for an empty pipeline. Retain the
// bound names for completion so a supplied collection or enumerator is converted only once.
internal abstract class NameParameterCommand(string command, bool mandatory = false) : IPowerShellWasmPipelineCommand
{
    public virtual IReadOnlyCollection<string> SwitchParameters => [];

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput)
    {
        var names = GetNameArguments(context);
        var bound = new DelegatePowerShellWasmCommand((invocation, token) => InvokeBoundAsync(invocation, names, token));
        return new PowerShellWasmBufferedProcessor(bound, context, hasPipelineInput);
    }

    public ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken token) =>
        InvokeBoundAsync(context, GetNameArguments(context), token);

    protected abstract ValueTask InvokeBoundAsync(PowerShellWasmCommandContext context, string[] names, CancellationToken token);

    // Get-Command/Get-Variable apply ValidateNotNullOrEmpty to Name. The modifying variable cmdlets
    // use mandatory string[] binding, which distinguishes a null, an empty string, and an empty array.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ParameterBinderBase.cs#L688-L818
    private string[] GetNameArguments(PowerShellWasmCommandContext context)
    {
        var result = new List<string>();
        var named = context.Parameters.TryGetValue("Name", out var name);
        if (named) Add(name);
        // Set-Variable's second positional argument is Value.
        var positional = command == "Set-Variable" ? context.Arguments.Take(named ? 0 : 1) : context.Arguments;
        foreach (var argument in positional) Add(argument);
        return result.ToArray();

        void Add(object? value)
        {
            if (PowerShellWasmOutput.AsNull(value) is null) throw InvalidName("Null", "null", scalarNull: true);
            var start = result.Count;
            foreach (var item in PowerShellWasmOutput.Enumerate(value))
            {
                if (item is null) throw InvalidName("Null", "null");
                var text = PowerShellWasmCommandUtilities.ToInvariantString(item);
                if (text.Length == 0) throw InvalidName("EmptyString", "an empty string");
                result.Add(text);
            }
            if (result.Count == start) throw InvalidName("EmptyArray", "an empty array");
        }

        Exception InvalidName(string kind, string description, bool scalarNull = false)
        {
            var commandType = "Microsoft.PowerShell.Commands." + command.Replace("-", "") + "Command";
            if (mandatory)
                return context.ExecutionContext.CreateCmdletException(command, commandType, "ParameterBindingValidationException",
                    "ParameterArgumentValidationError" + kind + "NotAllowed", "InvalidData", $"Cannot bind argument to parameter 'Name' because it is {description}.");
            var reason = scalarNull ? "The argument is null or empty. Provide an argument that is not null or empty, and then try the command again."
                : Language.ParameterValidationRule.NullValueMessage;
            return context.ExecutionContext.CreateCmdletException(command, commandType, "ParameterBindingValidationException",
                "ParameterArgumentValidationError", "InvalidData", $"Cannot validate argument on parameter 'Name'. {reason}",
                new InvalidOperationException(reason), "System.Management.Automation.ValidationMetadataException");
        }
    }
}

internal static class PowerShellWasmCommandUtilities
{
    public static IEnumerable<object?> EnumerateInput(IReadOnlyList<object?> input)
    {
        foreach (var item in input)
        {
            foreach (var value in Enumerate(PowerShellWasmPipelineValue.Unwrap(item)))
            {
                yield return PowerShellWasmPipelineValue.Unwrap(value);
            }
        }
    }

    public static IEnumerable<object?> EnumeratePipelineValues(IReadOnlyList<object?> input) =>
        EnumeratePipelineInput(input).Select(static item => item.Value);

    public static IEnumerable<PowerShellWasmPipelineInputItem> EnumeratePipelineInput(IReadOnlyList<object?> input)
    {
        // Pipeline input already consists of emitted records; do not enumerate a nested collection or discard a null record.
        foreach (var item in input)
        {
            var value = PowerShellWasmPipelineValue.Unwrap(item);
            if (!PowerShellWasmOutput.IsNoOutput(value))
            {
                yield return new(value, PowerShellWasmPipelineValue.GetVariables(item));
            }
        }
    }

    public static PowerShellWasmScriptBlock? GetScriptBlock(PowerShellWasmCommandContext context, params string[] parameterNames)
    {
        foreach (var name in parameterNames)
        {
            if (context.Parameters.TryGetValue(name, out var parameterValue) &&
                parameterValue is PowerShellWasmScriptBlock parameterScriptBlock)
            {
                return parameterScriptBlock;
            }
        }

        return context.Arguments.OfType<PowerShellWasmScriptBlock>().FirstOrDefault();
    }

    public static bool ToBoolean(object? value)
    {
        value = Language.PowerShellWasmNoteProperties.Base(PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(value)));
        return value switch
        {
            null => false,
            bool boolValue => boolValue,
            Language.PowerShellWasmSwitchParameter flag => flag.IsPresent,
            char character => character != '\0',
            System.Text.RegularExpressions.RegexOptions options => options != System.Text.RegularExpressions.RegexOptions.None,
            byte or sbyte or short or ushort or int or uint or long or ulong or float or double =>
                Convert.ToDouble(value, CultureInfo.InvariantCulture) != 0,
            decimal decimalValue => decimalValue != 0,
            System.Numerics.BigInteger bigInteger => !bigInteger.IsZero,
            string stringValue => stringValue.Length > 0,
            System.Collections.IList listValue => ToCollectionBoolean(listValue),
            _ => true
        };
    }

    // Match LanguagePrimitives.IsTrue(IList): a nested singleton collection is true when it is nonempty.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/LanguagePrimitives.cs#L1025-L1052
    private static bool ToCollectionBoolean(System.Collections.IList values) =>
        values.Count switch
        {
            0 => false,
            1 when PowerShellWasmPipelineValue.Unwrap(values[0]) is System.Collections.IList nested => nested.Count != 0,
            1 => ToBoolean(values[0]),
            _ => true
        };

    public static object? GetMemberValue(object? target, string memberName)
    {
        return TryGetMemberValue(target, memberName, out var value) ? value : null;
    }

    public static bool TryGetMemberValue(object? target, string memberName, out object? value)
    {
        target = PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(target));
        value = null;
        if (target is Language.PowerShellWasmNoteProperties view)
        {
            if (view.Notes.TryGetValue(memberName, out value)) return true;
            target = view.Value;
            if ((target is not System.Collections.IDictionary map || !map.Contains(memberName)) &&
                TryGetAdaptedProperty(target, memberName, out value)) return true;
        }
        if (target is null)
        {
            return false;
        }

        if (target is IReadOnlyDictionary<string, object?> readOnlyDictionary &&
            readOnlyDictionary.TryGetValue(memberName, out var readOnlyValue))
        {
            value = readOnlyValue;
            return true;
        }

        if (target is IDictionary<string, object?> dictionary && dictionary.TryGetValue(memberName, out value))
        {
            return true;
        }

        if (target is System.Collections.IDictionary legacyDictionary && legacyDictionary.Contains(memberName))
        {
            value = legacyDictionary[memberName];
            return true;
        }

        if (target is System.Collections.DictionaryEntry entry)
        {
            if (memberName.Equals("Key", StringComparison.OrdinalIgnoreCase) ||
                memberName.Equals("Name", StringComparison.OrdinalIgnoreCase)) value = entry.Key;
            else if (memberName.Equals("Value", StringComparison.OrdinalIgnoreCase)) value = entry.Value;
            else return false;
            return true;
        }
        if (target is Language.PowerShellWasmSwitchParameter flag && memberName.Equals("IsPresent", StringComparison.OrdinalIgnoreCase))
        {
            value = flag.IsPresent;
            return true;
        }
        if (target is Language.PowerShellWasmDictionaryBase &&
            Language.PowerShellWasmDotNetBridge.TryGetInstanceMember(target, memberName, out value))
            return value is not Language.PowerShellWasmDotNetMethod;

        if (TryGetCollectionProperty(target, memberName, out value))
        {
            return true;
        }

        return false;
    }

    internal static IEnumerable<string> GetAdaptedPropertyNames(object source) => source switch
        {
            string => ["Length"],
            Dictionary<string, object?> => [],
            System.Collections.IDictionary => ["Count", "Keys", "Values", "IsReadOnly", "IsFixedSize", "IsSynchronized", "SyncRoot"],
            System.Collections.DictionaryEntry => ["Name", "Key", "Value"],
            Array => ["Count", "Length", "LongLength", "Rank", "IsReadOnly", "IsFixedSize", "IsSynchronized", "SyncRoot"],
            System.Collections.IList => ["Count", "Capacity", "IsReadOnly", "IsFixedSize", "IsSynchronized", "SyncRoot"],
            Language.PowerShellWasmSwitchParameter => ["IsPresent"],
            Language.PowerShellWasmDotNetType => ["Name", "FullName"],
            DateTime or DateTimeOffset => ["Date", "DateTime", "Day", "DayOfWeek", "DayOfYear", "Hour", "Kind", "LocalDateTime", "Millisecond",
                "Minute", "Month", "Offset", "Second", "Ticks", "TimeOfDay", "UtcDateTime", "Year"],
            TimeSpan => ["Days", "Hours", "Minutes", "Seconds", "Milliseconds", "Ticks", "TotalDays", "TotalHours", "TotalMinutes", "TotalSeconds", "TotalMilliseconds"],
            TimeZoneInfo => ["Id", "DisplayName", "StandardName", "DaylightName", "BaseUtcOffset", "SupportsDaylightSavingTime"],
            _ => []
        };

    internal static bool TryGetAdaptedProperty(object source, string name, out object? value)
    {
        if (Language.PowerShellWasmDotNetBridge.TryGetInstanceMember(source, name, out value) && value is not Language.PowerShellWasmDotNetMethod) return true;
        if (source is System.Collections.ICollection collection)
        {
            if (name.Equals("SyncRoot", StringComparison.OrdinalIgnoreCase)) { value = collection.SyncRoot; return true; }
            if (name.Equals("IsSynchronized", StringComparison.OrdinalIgnoreCase)) { value = collection.IsSynchronized; return true; }
        }
        if (source is System.Collections.IList list)
        {
            if (name.Equals("IsFixedSize", StringComparison.OrdinalIgnoreCase)) { value = list.IsFixedSize; return true; }
            if (name.Equals("IsReadOnly", StringComparison.OrdinalIgnoreCase)) { value = list.IsReadOnly; return true; }
        }
        return Language.PowerShellWasmAstExecutor.TryGetCollectionProperty(source, name, out value);
    }

    public static int CompareValues(object? left, object? right)
    {
        if (Language.PowerShellWasmAstExecutor.IsComparisonNumber(left) &&
            Language.PowerShellWasmAstExecutor.IsComparisonNumber(right))
        {
            var comparison = Language.PowerShellWasmAstExecutor.CompareNumbers(left!, right!);
            if (!double.IsNaN(comparison)) return Math.Sign(comparison);
        }
        if (TryToNumber(left, out var leftNumber) && TryToNumber(right, out var rightNumber))
        {
            return leftNumber.CompareTo(rightNumber);
        }

        return string.Compare(ToInvariantString(left), ToInvariantString(right), StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryToNumber(object? value, out double number)
    {
        value = PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(value));
        switch (value)
        {
            case bool boolValue:
                number = boolValue ? 1 : 0;
                return true;
            case byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal:
                number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return true;
            case System.Numerics.BigInteger bigInteger:
                number = (double)bigInteger;
                return true;
            case string stringValue when double.TryParse(stringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                number = parsed;
                return true;
            default:
                number = 0;
                return false;
        }
    }

    // Language string conversion uses G15/G7; explicit .NET ToString retains its own formatting contract.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/LanguagePrimitives.cs#L3336-L3344
    public static string ToInvariantString(object? value) =>
        PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(value)) switch
        {
            double number => number.ToString("G15", CultureInfo.InvariantCulture),
            float number => number.ToString("G7", CultureInfo.InvariantCulture),
            System.Numerics.BigInteger number => number.ToString(CultureInfo.InvariantCulture),
            var other => Convert.ToString(other, CultureInfo.InvariantCulture) ?? string.Empty
        };

    public static string FormatValue(object? value) =>
        PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(value)) switch
        {
            null => string.Empty,
            IReadOnlyDictionary<string, object?> readOnlyDictionary => FormatDictionary(readOnlyDictionary),
            IDictionary<string, object?> dictionary => FormatDictionary(dictionary),
            System.Collections.IDictionary legacyDictionary => FormatLegacyDictionary(legacyDictionary),
            object?[] array => string.Join(Environment.NewLine, array.Select(FormatValue)),
            _ => ToInvariantString(value)
        };

    public static IReadOnlyList<string> GetPropertyNames(PowerShellWasmCommandContext context)
    {
        var names = new List<string>();
        if (context.Parameters.TryGetValue("Property", out var property))
        {
            AddNames(property);
        }

        foreach (var argument in context.Arguments)
        {
            if (argument is PowerShellWasmScriptBlock)
            {
                continue;
            }

            AddNames(argument);
        }

        return names;

        void AddNames(object? value)
        {
            foreach (var item in Enumerate(value))
            {
                var text = Convert.ToString(item, CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    names.Add(text);
                }
            }
        }
    }

    private static IEnumerable<object?> Enumerate(object? value)
    {
        value = Language.PowerShellWasmNoteProperties.ForEnumeration(value);
        value = PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(value));
        if (value is null)
        {
            yield break;
        }

        if (value is string)
        {
            yield return value;
            yield break;
        }

        if (value is System.Collections.IDictionary or IReadOnlyDictionary<string, object?>)
        {
            yield return value;
            yield break;
        }

        if (value is System.Collections.IEnumerable enumerable)
        {
            foreach (var item in enumerable)
            {
                yield return PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(item));
            }

            yield break;
        }

        if (value is System.Collections.IEnumerator enumerator)
        {
            while (enumerator.MoveNext()) yield return PowerShellWasmOutput.AsNull(PowerShellWasmPipelineValue.Unwrap(enumerator.Current));
            yield break;
        }

        yield return value;
    }

    private static bool TryGetCollectionProperty(object? target, string memberName, out object? value)
    {
        value = null;
        if (target is IReadOnlyDictionary<string, object?> readOnlyDictionary)
        {
            if (IsCountLike(memberName))
            {
                value = readOnlyDictionary.Count;
                return true;
            }

            if (memberName.Equals("Keys", StringComparison.OrdinalIgnoreCase))
            {
                value = readOnlyDictionary.Keys.Cast<object?>().ToArray();
                return true;
            }

            if (memberName.Equals("Values", StringComparison.OrdinalIgnoreCase))
            {
                value = readOnlyDictionary.Values.ToArray();
                return true;
            }
        }

        if (target is System.Collections.IDictionary dictionary)
        {
            if (target is System.Collections.Hashtable or System.Collections.Specialized.OrderedDictionary)
            {
                // Scalar Length is an expression fallback, not a dictionary property for command projection.
                if (memberName.Equals("Length", StringComparison.OrdinalIgnoreCase) ||
                    memberName.Equals("LongLength", StringComparison.OrdinalIgnoreCase)) return true;
            }
            if (IsCountLike(memberName))
            {
                value = dictionary.Count;
                return true;
            }

            if (memberName.Equals("Keys", StringComparison.OrdinalIgnoreCase))
            {
                value = dictionary.Keys.Cast<object?>().ToArray();
                return true;
            }

            if (memberName.Equals("Values", StringComparison.OrdinalIgnoreCase))
            {
                value = dictionary.Values.Cast<object?>().ToArray();
                return true;
            }
        }

        if (memberName.Equals("Length", StringComparison.OrdinalIgnoreCase) && target is string text)
        {
            value = text.Length;
            return true;
        }

        if (memberName.Equals("Count", StringComparison.OrdinalIgnoreCase) && target is string)
        {
            value = 1;
            return true;
        }

        if (IsCountLike(memberName))
        {
            value = Enumerate(target).Count();
            return true;
        }

        if (memberName.Equals("Rank", StringComparison.OrdinalIgnoreCase))
        {
            value = target is System.Collections.IEnumerable and not string ? 1 : 0;
            return true;
        }

        return false;
    }

    private static bool IsCountLike(string memberName) =>
        memberName.Equals("Count", StringComparison.OrdinalIgnoreCase) ||
        memberName.Equals("Length", StringComparison.OrdinalIgnoreCase) ||
        memberName.Equals("LongLength", StringComparison.OrdinalIgnoreCase);

    private static string FormatDictionary(IEnumerable<KeyValuePair<string, object?>> dictionary) =>
        "@{" + string.Join("; ", dictionary.Select(static item => $"{item.Key}={FormatValue(item.Value)}")) + "}";

    private static string FormatLegacyDictionary(System.Collections.IDictionary dictionary)
    {
        var items = new List<string>();
        foreach (System.Collections.DictionaryEntry item in dictionary)
        {
            items.Add($"{ToInvariantString(item.Key)}={FormatValue(item.Value)}");
        }

        return "@{" + string.Join("; ", items) + "}";
    }
}
