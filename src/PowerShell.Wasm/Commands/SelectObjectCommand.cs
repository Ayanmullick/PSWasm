using System.Globalization;
using PSWasm.Language;

namespace PSWasm.Commands;

internal sealed class SelectObjectCommand : IPowerShellWasmPipelineCommand
{
    public IReadOnlyCollection<string> SwitchParameters => ["Wait", "Unique", "CaseInsensitive"];

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        new Processor(context, hasPipelineInput);

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        var processor = new Processor(context, context.PipelineInput.Count != 0);
        await processor.BeginAsync(cancellationToken);
        foreach (var record in context.PipelineInput)
        {
            await processor.ProcessAsync(record, cancellationToken);
            if (processor.IsInputComplete) break;
        }
        await processor.CompleteAsync(cancellationToken);
    }

    // Behavioral guidance: SelectObjectQueue streams the head and retains a disjoint tail; positive First can stop input.
    // Browser adaptation delegates upstream interruption to the runtime pipeline, preserving awaited output delivery.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Select-Object.cs#L233-L336
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Select-Object.cs#L723-L751
    private sealed class Processor : IPowerShellWasmPipelineProcessor
    {
        private readonly PowerShellWasmCommandContext _context;
        private readonly string? _expandProperty;
        private readonly IReadOnlyList<SelectProperty> _properties;
        private readonly int _skip, _first, _last;
        private readonly bool _selectionSpecified, _wait, _hasPipelineInput;
        private readonly List<(PowerShellWasmPipelineInputItem Item, int NoteCount)>? _unique;
        private readonly CompareOptions _comparison;
        private readonly Queue<PowerShellWasmPipelineInputItem> _tail = new();
        private int _skipRemaining, _emitted;

        public bool IsInputComplete { get; private set; }

        public Processor(PowerShellWasmCommandContext context, bool hasPipelineInput)
        {
            _context = context;
            _hasPipelineInput = hasPipelineInput;
            _expandProperty = context.GetString("ExpandProperty");
            _properties = GetProperties(context);
            _skip = Math.Max(0, context.GetInt32("Skip", 0));
            _first = context.Parameters.ContainsKey("First") ? Math.Max(0, context.GetInt32("First", int.MaxValue)) : 0;
            _last = context.Parameters.ContainsKey("Last") ? Math.Max(0, context.GetInt32("Last", int.MaxValue)) : 0;
            _selectionSpecified = context.Parameters.ContainsKey("First") || context.Parameters.ContainsKey("Last");
            _wait = PowerShellWasmCommandUtilities.ToBoolean(context.Parameters.GetValueOrDefault("Wait"));
            if (PowerShellWasmCommandUtilities.ToBoolean(context.Parameters.GetValueOrDefault("Unique"))) _unique = [];
            _comparison = PowerShellWasmCommandUtilities.ToBoolean(context.Parameters.GetValueOrDefault("CaseInsensitive"))
                ? CompareOptions.IgnoreCase : CompareOptions.None;
            _skipRemaining = _last == 0 || _first > 0 ? _skip : 0;
        }

        public ValueTask BeginAsync(CancellationToken cancellationToken) =>
            !_hasPipelineInput && _context.Parameters.TryGetValue("InputObject", out var input)
                ? ProcessAsync(input, cancellationToken) : ValueTask.CompletedTask;

        public async ValueTask ProcessAsync(object? record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = PowerShellWasmPipelineValue.Unwrap(record);
            if (_hasPipelineInput && _context.Parameters.ContainsKey("InputObject"))
            {
                await _context.ExecutionContext.WritePipelineBindingErrorAsync("InputObjectNotBound,Microsoft.PowerShell.Commands.SelectObjectCommand",
                    "ParameterBindingException", "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
                    "or the input and its properties do not match any of the parameters that take pipeline input.", value, cancellationToken);
                return;
            }
            if (value is null || PowerShellWasmOutput.IsNoOutput(value)) return;
            if (_skipRemaining > 0)
            {
                _skipRemaining--;
                return;
            }

            var item = new PowerShellWasmPipelineInputItem(value, PowerShellWasmPipelineValue.GetVariables(record));
            if (!_selectionSpecified || _emitted < _first)
            {
                _emitted++;
                await WriteItemAsync(item, cancellationToken);
                // The input record counts even if ExpandProperty produces no output or expands to many records.
                IsInputComplete = !_wait && _first > 0 && _last == 0 && _emitted >= _first;
            }
            else if (_last > 0)
            {
                _tail.Enqueue(item);
                var capacity = (long)_last + (_first == 0 ? _skip : 0);
                if (_tail.Count > capacity) _tail.Dequeue();
            }
        }

        public async ValueTask CompleteAsync(CancellationToken cancellationToken)
        {
            var skipTail = _first == 0 ? _skip : 0;
            while (_tail.Count > skipTail)
            {
                await WriteItemAsync(_tail.Dequeue(), cancellationToken);
            }
            if (_unique is not null)
                foreach (var item in _unique)
                    await _context.ExecutionContext.WriteOutputAsync(
                        PowerShellWasmPipelineValue.Wrap(item.Item.Value, item.Item.Variables), cancellationToken);
        }

        private async ValueTask WriteItemAsync(PowerShellWasmPipelineInputItem item, CancellationToken cancellationToken)
        {
            var fields = _properties.Count == 0 ? null : await SelectPropertiesAsync(item, _properties, cancellationToken);
            if (!string.IsNullOrWhiteSpace(_expandProperty))
            {
                // Select-Object evaluates the projected fields once per input before resolving its expansion.
                // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Select-Object.cs#L537-L566
                string[] names;
                try { names = ResolveExpansion(item.Value!, _expandProperty); }
                catch (PowerShellWasmWildcardPattern.InvalidPatternException error)
                {
                    throw _context.ExecutionContext.CreateStatementError("System.Management.Automation.WildcardPatternException",
                        error.Message, "RuntimeException,Microsoft.PowerShell.Commands.SelectObjectCommand");
                }
                if (names.Length != 1)
                {
                    await WriteExpansionErrorAsync(names.Length == 0 ? "ExpandPropertyNotFound" : "MutlipleExpandProperties",
                        names.Length == 0 ? $"Property \"{_expandProperty}\" cannot be found." : "Multiple properties cannot be expanded.",
                        "InvalidArgument", item.Value, cancellationToken);
                    return;
                }
                TryReadExpansion(item.Value!, names[0], out var value);
                if (value is null) return;
                foreach (var output in PowerShellWasmOutput.Enumerate(value))
                {
                    if (output is null) continue;
                    var target = output;
                    if (fields?.Count > 0)
                    {
                        target = PowerShellWasmNoteProperties.ForProjection(output);
                        foreach (var (name, fieldValue) in fields)
                            if (!PowerShellWasmNoteProperties.TryAdd(target, name, fieldValue))
                                await WriteExpansionErrorAsync("AlreadyExistingUserSpecifiedPropertyExpand",
                                    $"The property cannot be processed because the property \"{name}\" already exists.",
                                    "InvalidOperation", item.Value, cancellationToken);
                    }
                    await WriteSelectedAsync(item with { Value = target }, cancellationToken, fields);
                }
                return;
            }

            object? selected = item.Value;
            if (fields is not null)
            {
                var properties = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var (name, value) in fields) properties[name] = value;
                selected = properties;
            }
            await WriteSelectedAsync(item with { Value = selected }, cancellationToken);
        }

        private ValueTask WriteExpansionErrorAsync(string id, string message, string category, object? input, CancellationToken token) =>
            _context.ExecutionContext.WriteCommandErrorAsync(id + ",Microsoft.PowerShell.Commands.SelectObjectCommand",
                "PSArgumentException", message, category, "Select-Object", input, token);

        // FilteredWriteObject compares each selected value to earlier selections; EndProcessing emits the survivors.
        // Property projections compare the earlier property value to the candidate, reversing the base-value operand order.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Select-Object.cs#L619-L678
        private ValueTask WriteSelectedAsync(PowerShellWasmPipelineInputItem item, CancellationToken cancellationToken,
            List<KeyValuePair<string, object?>>? notes = null)
        {
            if (_unique is null) return _context.ExecutionContext.WriteOutputAsync(
                PowerShellWasmPipelineValue.Wrap(item.Value, item.Variables), cancellationToken);
            var noteCount = notes?.Count ?? 0;
            if (!_unique.Exists(previous => previous.NoteCount == noteCount && SameSelection(item.Value, previous.Item.Value) &&
                (notes is null || notes.All(note => PowerShellWasmCommandUtilities.TryGetMemberValue(previous.Item.Value, note.Key, out var prior)
                    && SameValue(prior, note.Value))))) _unique.Add((item, noteCount));
            return ValueTask.CompletedTask;
        }

        private bool SameSelection(object? candidate, object? previous)
        {
            if (_properties.Count != 0 && string.IsNullOrWhiteSpace(_expandProperty) &&
                candidate is Dictionary<string, object?> fields && previous is Dictionary<string, object?> priorFields)
                return fields.Count == priorFields.Count && fields.All(pair =>
                    priorFields.TryGetValue(pair.Key, out var prior) && SameValue(prior, pair.Value));
            return SameValue(PowerShellWasmNoteProperties.Base(candidate), PowerShellWasmNoteProperties.Base(previous));
        }

        // ObjectCommandComparer uses language conversion to the left operand's type, then a culture-aware text fallback.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/ObjectCommandComparer.cs
        private bool SameValue(object? left, object? right)
        {
            if (Equals(left, right)) return true;
            if (left is null || right is null) return false;
            // Unprojected PSCustomObjects share the native PSCustomObject base; only explicitly selected fields participate.
            if (left is PowerShellWasmCustomObject && right is PowerShellWasmCustomObject) return true;
            if (PowerShellWasmAstExecutor.IsComparisonNumber(left) && PowerShellWasmAstExecutor.IsComparisonNumber(right))
                return PowerShellWasmAstExecutor.CompareNumbers(left, right) == 0;
            if (left is not string && left is IComparable comparable &&
                PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(left) is { } type)
            {
                try { return comparable.CompareTo(_context.ExecutionContext.ConvertOptimizedValue(type, right)) == 0; }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException or
                    InvalidCastException or OverflowException) { /* Unconvertible records use their display strings. */ }
            }
            var leftText = (string?)_context.ExecutionContext.ConvertOptimizedValue("string", left);
            var rightText = (string?)_context.ExecutionContext.ConvertOptimizedValue("string", right);
            return CultureInfo.CurrentCulture.CompareInfo.Compare(leftText, rightText, _comparison) == 0;
        }
    }

    private static IReadOnlyList<SelectProperty> GetProperties(PowerShellWasmCommandContext context)
    {
        var properties = new List<SelectProperty>();
        if (context.Parameters.TryGetValue("Property", out var property))
        {
            AddProperties(properties, property);
        }

        foreach (var argument in context.Arguments)
        {
            if (argument is PowerShellWasmScriptBlock)
            {
                continue;
            }

            AddProperties(properties, argument);
        }

        return properties;
    }

    private static void AddProperties(List<SelectProperty> properties, object? value)
    {
        foreach (var item in PowerShellWasmCommandUtilities.EnumerateInput([value]))
        {
            var property = CreateProperty(item, properties.Count);
            if (!string.IsNullOrWhiteSpace(property.Name))
            {
                properties.Add(property);
            }
        }
    }

    private static SelectProperty CreateProperty(object? value, int index)
    {
        if (TryAsDictionary(value, out var dictionary))
        {
            var name = GetAliasValue(dictionary, "Name", "Label", "N");
            var expression = GetAliasValue(dictionary, "Expression", "E");
            var expressionName = expression is string text && !string.IsNullOrWhiteSpace(text) ? text : null;
            return new(
                PowerShellWasmCommandUtilities.ToInvariantString(name ?? expressionName ?? $"Expression{index + 1}"),
                expression ?? name,
                IsCalculated: true);
        }

        var propertyName = PowerShellWasmCommandUtilities.ToInvariantString(value);
        return new(propertyName, propertyName, IsCalculated: false);
    }

    private static async ValueTask<List<KeyValuePair<string, object?>>> SelectPropertiesAsync(
        PowerShellWasmPipelineInputItem item,
        IReadOnlyList<SelectProperty> properties,
        CancellationToken cancellationToken)
    {
        var result = new List<KeyValuePair<string, object?>>();
        foreach (var property in properties)
        {
            foreach (var expandedProperty in ExpandProperty(item.Value, property))
            {
                result.Add(new(expandedProperty.Name, await EvaluatePropertyAsync(item, expandedProperty.Expression, cancellationToken)));
            }
        }

        return result;
    }

    private static IEnumerable<SelectProperty> ExpandProperty(object? item, SelectProperty property)
    {
        if (property.IsCalculated || property.Expression is not string expression || !HasWildcard(expression))
        {
            yield return property;
            yield break;
        }

        foreach (var propertyName in FormatCommandUtilities.GetPropertyNames(item)
            .Where(name => PowerShellWasmWildcardPattern.IsMatch(name, expression, caseSensitive: false)))
        {
            yield return new(propertyName, propertyName, IsCalculated: false);
        }
    }

    // PSPropertyExpression resolves dictionary keys first, falling back to adapted members only when no key matches.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/FormatAndOutput/common/Utilities/Mshexpression.cs
    private static string[] ResolveExpansion(object input, string pattern)
    {
        bool wildcard = HasWildcard(pattern);
        bool Matches(string name) => wildcard ? PowerShellWasmWildcardPattern.IsMatch(name, pattern, caseSensitive: false)
            : name.Equals(pattern, StringComparison.OrdinalIgnoreCase);
        var source = PowerShellWasmNoteProperties.Base(input)!;
        IEnumerable<string> names = source is System.Collections.IDictionary ? FormatCommandUtilities.GetPropertyNames(source) : [];
        if (input is PowerShellWasmNoteProperties view) names = view.Notes.Keys.Concat(names);
        var data = names.Where(Matches).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (data.Length > 0) return data;
        if (!wildcard && PowerShellWasmDotNetBridge.TryGetInstanceMember(source, pattern, out var exact) && exact is not PowerShellWasmDotNetMethod)
            return [pattern];
        // Limit wildcard discovery to browser-safe data properties. Scalar Count/Length from expression binding
        // are not real selected members (for instance, a string exposes Length but not Count).
        return PowerShellWasmCommandUtilities.GetAdaptedPropertyNames(source)
            .Where(name => Matches(name) && TryReadExpansion(input, name, out _)).Take(2).ToArray();
    }

    private static bool TryReadExpansion(object input, string name, out object? value)
    {
        if (input is PowerShellWasmNoteProperties view && view.Notes.TryGetValue(name, out value)) return true;
        var source = PowerShellWasmNoteProperties.Base(input)!;
        if (source is System.Collections.IDictionary dictionary && dictionary.Contains(name))
        {
            value = dictionary[name];
            return true;
        }
        if (PowerShellWasmCommandUtilities.TryGetAdaptedProperty(source, name, out value)) return true;
        return PowerShellWasmCommandUtilities.TryGetMemberValue(source, name, out value);
    }

    private static async ValueTask<object?> EvaluatePropertyAsync(
        PowerShellWasmPipelineInputItem item,
        object? expression,
        CancellationToken cancellationToken)
    {
        if (expression is PowerShellWasmScriptBlock scriptBlock)
        {
            var output = await scriptBlock.InvokeCallbackAsync(item.Value, null, item.Variables,
                PowerShellWasmScriptBlockInvocation.CalculatedProperty, cancellationToken);
            return output.Count switch
            {
                0 => null,
                1 => output[0],
                _ => output.ToArray()
            };
        }

        var propertyName = PowerShellWasmCommandUtilities.ToInvariantString(expression);
        return string.IsNullOrWhiteSpace(propertyName)
            ? null
            : PowerShellWasmCommandUtilities.GetMemberValue(item.Value, propertyName);
    }

    private static object? GetAliasValue(IReadOnlyDictionary<string, object?> dictionary, params string[] names)
    {
        foreach (var name in names)
        {
            if (dictionary.TryGetValue(name, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool TryAsDictionary(object? value, out IReadOnlyDictionary<string, object?> dictionary)
    {
        dictionary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        switch (value)
        {
            case IReadOnlyDictionary<string, object?> readOnlyDictionary:
                dictionary = new Dictionary<string, object?>(readOnlyDictionary, StringComparer.OrdinalIgnoreCase);
                return true;
            case IDictionary<string, object?> genericDictionary:
                dictionary = new Dictionary<string, object?>(genericDictionary, StringComparer.OrdinalIgnoreCase);
                return true;
            case System.Collections.IDictionary legacyDictionary:
                var converted = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (System.Collections.DictionaryEntry entry in legacyDictionary)
                {
                    var key = PowerShellWasmCommandUtilities.ToInvariantString(entry.Key);
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        converted[key] = entry.Value;
                    }
                }

                dictionary = converted;
                return true;
            default:
                return false;
        }
    }

    private static bool HasWildcard(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '`') index++;
            else if (value[index] is '*' or '?' or '[') return true;
        }
        return false;
    }

    private sealed record SelectProperty(string Name, object? Expression, bool IsCalculated);
}
