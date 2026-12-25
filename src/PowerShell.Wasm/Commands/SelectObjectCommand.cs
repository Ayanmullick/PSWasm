using System.Globalization;
using PSWasm.Language;

namespace PSWasm.Commands;

internal sealed class SelectObjectCommand : IPowerShellWasmPipelineCommand
{
    internal const string CommandType = "Microsoft.PowerShell.Commands.SelectObjectCommand";
    // Select-Object applies the same nonnegative range to counts and each index.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Select-Object.cs#L126-L220
    private static readonly ParameterRangeValidation LimitRange = new(0, int.MaxValue);

    public IReadOnlyCollection<string> SwitchParameters => ["Wait", "Unique", "CaseInsensitive"];

    internal static string ResolveParameter(PowerShellWasmExecutionContext context, string name)
    {
        if (name.Length == 0) return name;
        if ("First".StartsWith(name, StringComparison.OrdinalIgnoreCase)) return "First";
        if ("Last".StartsWith(name, StringComparison.OrdinalIgnoreCase)) return "Last";
        if (name.Length >= 3 && "Index".StartsWith(name, StringComparison.OrdinalIgnoreCase)) return "Index";
        if (name.Length > 4 && "SkipIndex".StartsWith(name, StringComparison.OrdinalIgnoreCase)) return "SkipIndex";
        if (name.Length > 4 && "SkipLast".StartsWith(name, StringComparison.OrdinalIgnoreCase)) return "SkipLast";
        if (!"Skip".StartsWith(name, StringComparison.OrdinalIgnoreCase)) return name;
        if (name.Length == 4) return "Skip";
        throw context.CreateCmdletException("Select-Object", CommandType, "ParameterBindingException", "AmbiguousParameter",
            "InvalidArgument", $"Parameter cannot be processed because the parameter name '{name}' is ambiguous. " +
            "Possible matches include: -Skip -SkipLast -SkipIndex.");
    }

    internal static bool IsLimit(string name) => name is "First" or "Last" or "Skip" or "SkipLast" or "Index" or "SkipIndex";

    internal static Exception MissingLimit(PowerShellWasmExecutionContext context, string name) =>
        context.CreateCmdletException("Select-Object", CommandType, "ParameterBindingException", "MissingArgument", "InvalidArgument",
            $"Missing an argument for parameter '{name}'. Specify a parameter of type 'System.Int32{(name is "Index" or "SkipIndex" ? "[]" : "")}' and try again.");

    private static int[] BindIndices(PowerShellWasmCommandContext context, string name, object? value)
    {
        // Complete the Int32[] conversion before validating the range. A null element becomes zero,
        // whereas a null array fails validation. Native Index and SkipIndex sort a typed array in place.
        int ConvertIndex(object? index) => PowerShellWasmCommandUtilities.BindInt32(
            context, name, index, "Select-Object", CommandType, null);
        var indices = value is null ? null : value as int[] ?? PowerShellWasmOutput.Enumerate(value).Select(ConvertIndex).ToArray();
        if (LimitRange.Validate(indices) is { } failure)
            throw context.ExecutionContext.CreateCmdletException("Select-Object", CommandType, "ParameterBindingValidationException",
                "ParameterArgumentValidationError", "InvalidData", $"Cannot validate argument on parameter '{name}'. {failure}",
                new InvalidOperationException(failure), "System.Management.Automation.ValidationMetadataException");
        Array.Sort(indices!);
        return indices!;
    }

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
        private readonly string[]? _exclusions;
        private readonly int[]? _indices;
        private readonly bool _skipIndices;
        private readonly int _skip, _first, _last, _skipLast;
        private readonly bool _selectionSpecified, _wait, _hasPipelineInput;
        private readonly List<(PowerShellWasmPipelineInputItem Item, int NoteCount)>? _unique;
        private readonly CompareOptions _comparison;
        private readonly Queue<PowerShellWasmPipelineInputItem> _tail = new();
        private int _skipRemaining, _emitted, _nextIndex;

        public bool IsInputComplete { get; private set; }

        public Processor(PowerShellWasmCommandContext context, bool hasPipelineInput)
        {
            _context = context;
            _hasPipelineInput = hasPipelineInput;
            // Bind in argument order, before consuming input. A zero limit is distinct from an omitted limit.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ParameterBinderController.cs#L582-L644
            int? first = null, last = null, skip = null, skipLast = null;
            foreach (var (supplied, value) in context.NamedArguments ?? context.Parameters)
            {
                var name = ResolveParameter(context.ExecutionContext, supplied);
                switch (name)
                {
                    case "First": first = Bind(first); break;
                    case "Last": last = Bind(last); break;
                    case "Skip": skip = Bind(skip); break;
                    case "SkipLast": skipLast = Bind(skipLast); break;
                    case "Index":
                    case "SkipIndex":
                        if (_indices is not null)
                        {
                            if (_skipIndices != (name == "SkipIndex")) throw IncompatibleParameters();
                            throw PowerShellWasmCommandUtilities.DuplicateParameter(context.ExecutionContext, supplied, "Select-Object", CommandType);
                        }
                        _indices = BindIndices(context, name, value);
                        _skipIndices = name == "SkipIndex";
                        break;
                }

                int Bind(int? previous) => previous.HasValue
                    ? throw PowerShellWasmCommandUtilities.DuplicateParameter(context.ExecutionContext, supplied, "Select-Object", CommandType)
                    : PowerShellWasmCommandUtilities.BindInt32(context, name, value, "Select-Object", CommandType, LimitRange);
            }
            _first = first ?? 0;
            _last = last ?? 0;
            _skip = skip ?? 0;
            _skipLast = skipLast ?? 0;
            _selectionSpecified = first.HasValue || last.HasValue;
            _wait = BindSwitch("Wait");
            if (BindSwitch("Unique")) _unique = [];
            _comparison = BindSwitch("CaseInsensitive") ? CompareOptions.IgnoreCase : CompareOptions.None;
            var parameters = context.Parameters;
            if ((skipLast.HasValue && (_selectionSpecified || parameters.ContainsKey("Wait"))) ||
                (_indices is not null && (_selectionSpecified || skip.HasValue || skipLast.HasValue ||
                    parameters.ContainsKey("Property") || parameters.ContainsKey("ExcludeProperty") ||
                    parameters.ContainsKey("ExpandProperty") || (_skipIndices && parameters.ContainsKey("Wait")))))
                throw IncompatibleParameters();
            var positional = _indices is not null || parameters.ContainsKey("Property") ? 0 : 1;
            if (context.Arguments.Count > positional)
            {
                var extra = PowerShellWasmOutput.AsNull(context.Arguments[positional]) ?? "$null";
                throw context.ExecutionContext.CreateCmdletException("Select-Object", CommandType, "ParameterBindingException",
                    "PositionalParameterNotFound", "InvalidArgument", $"A positional parameter cannot be found that accepts argument '{extra}'.");
            }
            if (parameters.GetValueOrDefault("ExpandProperty") is System.Collections.IList names)
            {
                const string reason = "Specified method is not supported.";
                throw context.ExecutionContext.CreateCmdletException("Select-Object", CommandType, "ParameterBindingException",
                    "CannotConvertArgument", "InvalidArgument",
                    $"Cannot convert '{names.GetType()}' to the type 'System.String' required by parameter 'ExpandProperty'. {reason}",
                    new NotSupportedException(reason), "System.NotSupportedException");
            }
            _expandProperty = context.GetString("ExpandProperty");
            if (parameters.GetValueOrDefault("ExcludeProperty") is { } exclusions)
                _exclusions = PowerShellWasmOutput.Enumerate(exclusions).Select(pattern => pattern is not null
                    ? PowerShellWasmCommandUtilities.ToInvariantString(pattern)
                    : throw context.ExecutionContext.CreateCmdletException("Select-Object", CommandType, "PSArgumentNullException",
                        "ArgumentNull", "InvalidArgument", "Cannot process argument because the value of argument \"pattern\" is null. " +
                        "Change the value of argument \"pattern\" to a non-null value.")).ToArray();
            _properties = GetProperties(context, _exclusions is not null);
            _skipRemaining = _last == 0 || _first > 0 ? _skip : 0;

            bool BindSwitch(string name) => PowerShellWasmCommandUtilities.BindSwitch(context, name, "Select-Object", CommandType);
            Exception IncompatibleParameters() => context.ExecutionContext.CreateCmdletException("Select-Object", CommandType,
                "ParameterBindingException", "AmbiguousParameterSet", "InvalidArgument", PowerShellWasmAstExecutor.AmbiguousSetMessage);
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
            // ProcessIndexed advances through duplicate indices once per non-null record. Only inclusion can stop input early.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Select-Object.cs#L724-L822
            if (_indices is not null)
            {
                var position = _emitted++;
                var match = _nextIndex < _indices.Length && _indices[_nextIndex] == position;
                while (_nextIndex < _indices.Length && _indices[_nextIndex] == position) _nextIndex++;
                if (match != _skipIndices) await WriteItemAsync(item, cancellationToken);
                IsInputComplete = !_skipIndices && !_wait && _nextIndex == _indices.Length;
            }
            else if (_skipLast > 0)
            {
                _tail.Enqueue(item);
                if (_tail.Count > _skipLast) await WriteItemAsync(_tail.Dequeue(), cancellationToken);
            }
            else if (!_selectionSpecified || _emitted < _first)
            {
                _emitted++;
                await WriteItemAsync(item, cancellationToken);
                // The input record counts even if ExpandProperty produces no output or expands to many records.
                IsInputComplete = !_wait && _first > 0 && _last == 0 && _emitted >= _first;
            }
            else if (_last > 0)
            {
                var capacity = (long)_last + (_first == 0 ? _skip : 0);
                // Native SelectObjectQueue overflows its Int32 bound and dequeues an empty queue on the
                // first real record. Report that error without relying on overflow or allocating a large queue.
                if (capacity > int.MaxValue)
                    throw _context.ExecutionContext.CreateCmdletException("Select-Object", CommandType,
                        "System.InvalidOperationException", "System.InvalidOperationException", "NotSpecified", "Queue empty.");
                _tail.Enqueue(item);
                if (_tail.Count > capacity) _tail.Dequeue();
            }
        }

        public async ValueTask CompleteAsync(CancellationToken cancellationToken)
        {
            var skipTail = _first == 0 ? _skip : 0;
            while (_skipLast == 0 && _tail.Count > skipTail)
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
            List<KeyValuePair<string, object?>>? fields = null;
            if (_properties.Count > 0)
            {
                try { fields = await SelectPropertiesAsync(item, _properties, _exclusions, _context, cancellationToken); }
                catch (PowerShellWasmWildcardPattern.InvalidPatternException error) { throw WildcardError(error); }
            }
            if (!string.IsNullOrEmpty(_expandProperty))
            {
                // Select-Object evaluates the projected fields once per input before resolving its expansion.
                // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Select-Object.cs#L537-L566
                string[] names;
                try { names = ResolveExpansion(item.Value!, _expandProperty); }
                catch (PowerShellWasmWildcardPattern.InvalidPatternException error) { throw WildcardError(error); }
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
                // Keep projected fields on a record so it formats like other note-property objects.
                // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Select-Object.cs#L485-L509
                var properties = new PowerShellWasmCustomObject { UseCompactDisplay = true };
                foreach (var (name, value) in fields)
                    if (!properties.TryAdd(name, value))
                        await WriteExpansionErrorAsync("AlreadyExistingUserSpecifiedPropertyNoExpand",
                            $"The property cannot be processed because the property \"{name}\" already exists.",
                            "InvalidOperation", item.Value, cancellationToken);
                selected = properties;
            }
            await WriteSelectedAsync(item with { Value = selected }, cancellationToken);
        }

        private Exception WildcardError(PowerShellWasmWildcardPattern.InvalidPatternException error) =>
            _context.ExecutionContext.CreateStatementError("System.Management.Automation.WildcardPatternException",
                error.Message, "RuntimeException," + CommandType);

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
            if (_properties.Count != 0 && string.IsNullOrEmpty(_expandProperty) &&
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
            return leftText is null || rightText is null ? leftText == rightText
                : PowerShellWasmCommandUtilities.CompareText(leftText, rightText, _comparison == CompareOptions.None) == 0;
        }
    }

    private static IReadOnlyList<SelectProperty> GetProperties(PowerShellWasmCommandContext context, bool hasExclusions)
    {
        var properties = new List<SelectProperty>();
        var property = context.Parameters.TryGetValue("Property", out var named) ? named : context.Arguments.FirstOrDefault();
        if (property is not null)
        {
            var seenDictionary = false;
            foreach (var item in PowerShellWasmOutput.Enumerate(property))
                properties.Add(CreateProperty(context, PowerShellWasmNoteProperties.Base(item), ref seenDictionary));
        }

        // ExcludeProperty implies Property * even for expansion, which attaches the surviving fields as notes.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Select-Object.cs#L347-L379
        if (hasExclusions && properties.Count == 0) properties.Add(new("*", "*", HasLabel: false));
        return properties;
    }

    private static SelectProperty CreateProperty(PowerShellWasmCommandContext context, object? value, ref bool seenDictionary)
    {
        var (expression, label, _, _) = PipelinePropertyUtilities.ReadProperty(context, CommandType, value, ref seenDictionary);
        return string.IsNullOrEmpty(label)
            ? new(expression.ToString() ?? string.Empty, expression, HasLabel: false)
            : new(label, expression, HasLabel: true);
    }

    // SelectObjectCommand.ProcessParameter uses the resolved member spelling unless the caller
    // supplies a label. Filter the resolved source names before evaluating expressions or applying labels.
    // An unmatched literal creates a null field unless excluded. Unmatched wildcards create none.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Select-Object.cs#L434-L507
    private static async ValueTask<List<KeyValuePair<string, object?>>> SelectPropertiesAsync(
        PowerShellWasmPipelineInputItem item,
        IReadOnlyList<SelectProperty> properties,
        string[]? exclusions,
        PowerShellWasmCommandContext context,
        CancellationToken cancellationToken)
    {
        var result = new List<KeyValuePair<string, object?>>();
        foreach (var property in properties)
        {
            if (property.Expression is PowerShellWasmScriptBlock script)
            {
                if (Excluded(script.SourceText ?? string.Empty)) continue;
                if (property.Name.Length == 0)
                    throw context.ExecutionContext.CreateCmdletException("Select-Object", CommandType, "PSArgumentException",
                        "EmptyScriptBlockAndNoName", "InvalidArgument", "A property is an empty script block and does not provide a name.");
                // A failed calculation contributes a null column. Its original error stays in $Error.
                var (calculated, _) = await PipelinePropertyUtilities.EvaluateScriptAsync(
                    context.ExecutionContext, script, item, cancellationToken);
                result.Add(new(property.Name, calculated));
                continue;
            }
            var pattern = PowerShellWasmCommandUtilities.ToInvariantString(property.Expression);
            var names = ResolveExpansion(item.Value!, pattern, int.MaxValue);
            if (exclusions is not null) names = names.Where(name => !Excluded(name)).ToArray();
            if (names.Length == 0 && !HasWildcard(pattern) && !Excluded(pattern)) result.Add(new(property.Name, null));
            if (property.HasLabel && names.Length > 1)
            {
                await context.ExecutionContext.WriteCommandErrorAsync("RenamingMultipleResults," + CommandType,
                    "InvalidOperationException", "Cannot rename multiple results.", "InvalidOperation", "Select-Object",
                    item.Value, cancellationToken);
                continue;
            }
            foreach (var name in names)
            {
                TryReadExpansion(item.Value!, name, out var value);
                result.Add(new(property.HasLabel ? property.Name : name, value));
            }
        }
        return result;

        bool Excluded(string name) => exclusions is not null && Array.Exists(exclusions,
            pattern => PowerShellWasmWildcardPattern.IsMatch(name, pattern, caseSensitive: false));
    }

    // ResolveNames searches the hashtable's keys first. Only if no key matches this expression does
    // PowerShell search the original object's attached and adapted properties together.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/FormatAndOutput/common/Utilities/Mshexpression.cs#L161-L196
    internal static string[] ResolveExpansion(object input, string pattern, int limit = 2)
    {
        bool wildcard = HasWildcard(pattern);
        bool Matches(string name) => wildcard ? PowerShellWasmWildcardPattern.IsMatch(name, pattern, caseSensitive: false)
            : name.Equals(pattern, StringComparison.OrdinalIgnoreCase);
        var source = PowerShellWasmNoteProperties.Base(input)!;
        if (source is System.Collections.IDictionary and not System.Collections.Specialized.OrderedDictionary)
        {
            var keys = FormatCommandUtilities.GetPropertyNames(source).Where(Matches)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(limit).ToArray();
            if (keys.Length > 0) return keys;
        }
        // Limit wildcard discovery to browser-safe data properties. Scalar Count/Length from expression binding
        // are not real selected members (for instance, a string exposes Length but not Count).
        var names = PowerShellWasmCommandUtilities.GetAdaptedPropertyNames(source);
        if (input is PowerShellWasmNoteProperties view) names = view.Notes.Keys.Concat(names);
        var adapted = names.Where(name => Matches(name) && TryReadExpansion(input, name, out _))
            .Take(limit).ToArray();
        if (adapted.Length == 0 && !wildcard && PowerShellWasmDotNetBridge.TryGetInstanceMember(source, pattern, out var exact) &&
            exact is not PowerShellWasmDotNetMethod) return [pattern];
        return adapted;
    }

    internal static bool TryReadExpansion(object input, string name, out object? value)
    {
        if (input is PowerShellWasmNoteProperties view && view.Notes.TryGetValue(name, out value)) return true;
        var source = PowerShellWasmNoteProperties.Base(input)!;
        if (source is System.Collections.IDictionary dictionary and not System.Collections.Specialized.OrderedDictionary && dictionary.Contains(name))
        {
            value = dictionary[name];
            return true;
        }
        if (PowerShellWasmCommandUtilities.TryGetAdaptedProperty(source, name, out value)) return true;
        return PowerShellWasmCommandUtilities.TryGetMemberValue(source, name, out value);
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

    private sealed record SelectProperty(string Name, object? Expression, bool HasLabel);
}
