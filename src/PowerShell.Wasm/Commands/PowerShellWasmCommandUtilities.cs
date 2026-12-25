using System.Globalization;

namespace PSWasm.Commands;

// Bind the Name argument before the pipeline starts, including for an empty pipeline. Retain the
// bound names for completion so a supplied collection or enumerator is converted only once.
internal abstract class NameParameterCommand(string command, bool mandatory = false) : IPowerShellWasmPipelineCommand
{
    public virtual IReadOnlyCollection<string> SwitchParameters => [];

    public virtual IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput)
    {
        var names = GetNameArguments(context);
        var bound = new DelegatePowerShellWasmCommand((invocation, token) => InvokeBoundAsync(invocation, names, token));
        if (hasPipelineInput && (command is "Get-Variable" or "Clear-Variable" or "Remove-Variable" ||
            command == "Set-Variable" && names.Length == 0))
            return new PowerShellWasmPerRecordProcessor(bound, context, true);
        return new PowerShellWasmBufferedProcessor(bound, context, hasPipelineInput);
    }

    public ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken token) =>
        InvokeBoundAsync(context, GetNameArguments(context), token);

    protected abstract ValueTask InvokeBoundAsync(PowerShellWasmCommandContext context, string[] names, CancellationToken token);

    // Get-Command/Get-Variable apply ValidateNotNullOrEmpty to Name. The modifying variable cmdlets
    // use mandatory string[] binding, which distinguishes a null, an empty string, and an empty array.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ParameterBinderBase.cs#L688-L818
    protected string[] GetNameArguments(PowerShellWasmCommandContext context)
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
            if (AddNames(value, result) is { } invalid)
                throw InvalidName(invalid.Kind, invalid.Description, PowerShellWasmOutput.AsNull(value) is null);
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

    protected static (string Kind, string Description)? AddNames(object? value, List<string> result)
    {
        if (PowerShellWasmOutput.AsNull(value) is null) return ("Null", "null");
        var start = result.Count;
        foreach (var item in PowerShellWasmOutput.Enumerate(value))
        {
            if (item is null) return ("Null", "null");
            var text = PowerShellWasmCommandUtilities.ToInvariantString(item);
            if (text.Length == 0) return ("EmptyString", "an empty string");
            result.Add(text);
        }
        return result.Count == start ? ("EmptyArray", "an empty array") : null;
    }
}

internal static partial class PowerShellWasmCommandUtilities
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

    // ParameterBinderBase coerces a supplied value before running the range validator. Keep null distinct from zero.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ParameterBinderBase.cs#L460-L509
    internal static int BindInt32(PowerShellWasmCommandContext context, string name, object? value, string command,
        string commandType, Language.ParameterValidationRule? range)
    {
        value = PowerShellWasmOutput.AsNull(Language.PowerShellWasmNoteProperties.Base(value));
        int? number = null;
        if (value is not null)
        {
            if (value is System.Collections.IList)
            {
                const string reason = "Specified method is not supported.";
                var message = $"Cannot convert '{value.GetType()}' to the type 'System.Int32' required by parameter '{name}'. {reason}";
                throw context.ExecutionContext.CreateCmdletException(command, commandType, "ParameterBindingException",
                    "CannotConvertArgument", "InvalidArgument", message, new NotSupportedException(reason), "System.NotSupportedException");
            }
            try { number = (int)Language.PowerShellWasmAstExecutor.CastValue("int", value)!; }
            catch (Exception error) when (error is InvalidOperationException or InvalidCastException or FormatException or OverflowException)
            {
                var reason = value is DateTime date
                    ? $"Cannot convert value \"{date.ToString(CultureInfo.CurrentCulture)}\" to type \"System.Int32\". Error: \"Invalid cast from 'DateTime' to 'Int32'.\""
                    : Language.PowerShellWasmAstExecutor.PrimitiveCastDiagnostic(value, "System.Int32", error.GetBaseException()).Message;
                throw context.ExecutionContext.CreateCmdletException(command, commandType, "ParameterBindingException",
                    "CannotConvertArgumentNoMessage", "InvalidArgument", $"Cannot bind parameter '{name}'. {reason}",
                    new InvalidCastException(reason), Language.PowerShellWasmExceptionTypes.InvalidCast);
            }
        }

        if (range?.Validate(number) is { } failure)
            throw context.ExecutionContext.CreateCmdletException(command, commandType, "ParameterBindingValidationException",
                "ParameterArgumentValidationError", "InvalidData", $"Cannot validate argument on parameter '{name}'. {failure}",
                new InvalidOperationException(failure), "System.Management.Automation.ValidationMetadataException");
        return number.GetValueOrDefault();
    }

    // ParameterBinderBase treats a supplied null as a present switch and rejects string truthiness.
    // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/ParameterBinderBase.cs#L1085-L1166
    // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/ParameterBinderBase.cs#L1378-L1383
    public static bool BindSwitch(PowerShellWasmCommandContext context, string name, string command, string commandType)
    {
        if (!context.Parameters.TryGetValue(name, out var value)) return false;
        value = PowerShellWasmOutput.AsNull(Language.PowerShellWasmNoteProperties.Base(value));
        if (value is null) return true;
        if (value is bool or Language.PowerShellWasmSwitchParameter ||
            (Language.PowerShellWasmAstExecutor.IsComparisonNumber(value) && value is not System.Numerics.BigInteger))
            return ToBoolean(value);
        var typeName = Language.PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(value) ?? value.GetType().FullName;
        throw context.ExecutionContext.CreateCmdletException(command, commandType, "ParameterBindingException",
            "CannotConvertArgument", "InvalidArgument",
            $"Cannot convert '{typeName}' to the type 'System.Management.Automation.SwitchParameter' required by parameter '{name}'. ");
    }

    public static Exception DuplicateParameter(PowerShellWasmExecutionContext context, string name, string command, string commandType) =>
        context.CreateCmdletException(command, commandType, "ParameterBindingException", "ParameterAlreadyBound",
            "InvalidArgument", $"Cannot bind parameter because parameter '{name}' is specified more than once. " +
            "To provide multiple values to parameters that can accept multiple values, use the array syntax. For example, \"-parameter value1,value2,value3\".");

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
            ScopedItemOptions options => options != ScopedItemOptions.None,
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
            System.Collections.Specialized.OrderedDictionary => ["Count", "IsReadOnly", "Keys", "Values", "IsFixedSize", "SyncRoot", "IsSynchronized"],
            System.Collections.Hashtable => ["IsReadOnly", "IsFixedSize", "IsSynchronized", "Keys", "Values", "SyncRoot", "Count"],
            System.Collections.IDictionary => ["Count", "Keys", "Values", "IsReadOnly", "IsFixedSize", "IsSynchronized", "SyncRoot"],
            System.Collections.DictionaryEntry => ["Name", "Key", "Value"],
            Array => ["Length", "LongLength", "Rank", "SyncRoot", "IsReadOnly", "IsFixedSize", "IsSynchronized", "Count"],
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

    // LanguagePrimitives.Compare uses linguistic ordering. The compact browser build has no ICU
    // data in the .NET runtime, so it uses the browser's collator for the same comparison.
    // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/LanguagePrimitives.cs#L779-L819
    internal static int CompareText(string left, string right, bool caseSensitive)
    {
        if (left == right) return 0;
        if (OperatingSystem.IsBrowser()) return CompareBrowserText(left, right, caseSensitive);
        return CultureInfo.InvariantCulture.CompareInfo.Compare(left, right,
            caseSensitive ? CompareOptions.None : CompareOptions.IgnoreCase);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("browser")]
    [System.Runtime.InteropServices.JavaScript.JSImport("globalThis.pswasmCompareText")]
    private static partial int CompareBrowserText(string left, string right, bool caseSensitive);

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
