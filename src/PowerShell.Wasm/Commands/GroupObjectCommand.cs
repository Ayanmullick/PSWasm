namespace PSWasm.Commands;

internal sealed class GroupObjectCommand : IPowerShellWasmPipelineCommand
{
    internal const string CommandType = "Microsoft.PowerShell.Commands.GroupObjectCommand";
    public IReadOnlyCollection<string> SwitchParameters => ["NoElement", "AsHashTable", "AsString", "CaseSensitive"];

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        new Processor(context, hasPipelineInput);

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        var processor = new Processor(context, context.PipelineInput.Count > 0);
        await processor.BeginAsync(cancellationToken);
        foreach (var record in context.PipelineInput) await processor.ProcessAsync(record, cancellationToken);
        await processor.CompleteAsync(cancellationToken);
    }

    // Behavioral guidance: GroupObjectCommand.ProcessRecord evaluates keys as records arrive; EndProcessing emits groups.
    // Browser-safe adaptation uses the supported property/script expression subset.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Group-Object.cs#L387-L407
    private sealed class Processor : IPowerShellWasmPipelineProcessor
    {
        private readonly PowerShellWasmCommandContext _context;
        private IReadOnlyList<object?> _expressions;
        private readonly bool _caseSensitive, _noElement, _asHashTable, _asString, _hasPipelineInput;
        private readonly List<(object?[] Keys, object? Value)> _entries = [];
        private readonly Type?[] _keyTypes;
        private bool _mixedTypes;

        public Processor(PowerShellWasmCommandContext context, bool hasPipelineInput)
        {
            _context = context;
            _hasPipelineInput = hasPipelineInput;
            _expressions = PipelinePropertyUtilities.GetExpressions(context);
            bool Requested(string name) => PowerShellWasmCommandUtilities.BindSwitch(context, name, "Group-Object", CommandType);
            _noElement = Requested("NoElement");
            _asHashTable = Requested("AsHashTable");
            _asString = Requested("AsString");
            _caseSensitive = Requested("CaseSensitive");
            _keyTypes = new Type?[Math.Max(_expressions.Count, 1)];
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
                await _context.ExecutionContext.WritePipelineBindingErrorAsync("InputObjectNotBound," + CommandType,
                    "ParameterBindingException", "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
                    "or the input and its properties do not match any of the parameters that take pipeline input.", value, cancellationToken);
                return;
            }
            if (value is null || PowerShellWasmOutput.IsNoOutput(value)) return;
            // As in ProcessRecord, validate the table options only upon receiving the first real row.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Group-Object.cs#L387-L411
            if (_entries.Count == 0)
            {
                var keysToGroup = new object[_expressions.Count];
                var seenDictionary = false;
                for (var i = 0; i < keysToGroup.Length; i++)
                    keysToGroup[i] = PipelinePropertyUtilities.ReadOrderKey(_context, _expressions[i], ref seenDictionary).Key;
                if (_asString && !_asHashTable)
                    throw InvalidOptions("The command cannot be run because the AsString parameter requires that you specify the AsHashtable parameter.", true);
                if (_asHashTable && !_asString && _expressions.Count > 1)
                    throw InvalidOptions("The command cannot be run because using the AsHashTable parameter with more than one property requires adding the AsString parameter.",
                        _expressions.ToArray());
                _expressions = keysToGroup;
            }
            var item = new PowerShellWasmPipelineInputItem(value, PowerShellWasmPipelineValue.GetVariables(record));
            var keys = await PipelinePropertyUtilities.EvaluateAsync(_context.ExecutionContext, CommandType,
                item, _expressions, cancellationToken);
            _entries.Add((keys, _noElement ? null : value));
            // Upstream UpdateOrderPropertyTypeInfo ignores absent and null keys when deciding whether to sort.
            // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Group-Object.cs#L439-L505
            for (var i = 0; i < keys.Length && !_mixedTypes; i++)
            {
                var key = PipelinePropertyUtilities.ComparisonValue(keys[i]);
                if (key is null || key == PipelinePropertyUtilities.Missing) continue;
                _keyTypes[i] ??= key.GetType();
                _mixedTypes = _keyTypes[i] != key.GetType();
            }
        }

        private Exception InvalidOptions(string message, object target) => _context.ExecutionContext.CreateStatementError(
            "System.ArgumentException", message, "ArgumentException," + CommandType,
            targetObject: target, category: "InvalidArgument", activity: "Group-Object");

        public async ValueTask CompleteAsync(CancellationToken cancellationToken)
        {
            if (_entries.Count == 0) return;
            // Match whole tuples, never the comma-delimited display name. As in DoOrderedGrouping, only
            // adjacent keys need comparison after sorting. Mixed types are compared in encounter order.
            // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Group-Object.cs#L279-L353
            // Compare tuple components without recursively hashing a nested (possibly cyclic) array.
            var lookup = new Dictionary<object?[], GroupBucket>(EqualityComparer<object?[]>.Create(
                (a, b) => a.AsSpan().SequenceEqual(b),
                keys => ((System.Collections.IStructuralEquatable)keys).GetHashCode(EqualityComparer<object>.Default)));
            var groups = new List<GroupBucket>();
            // As in GroupObjectCommand, sorting and group membership use the same case mode.
            // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Group-Object.cs#L413-L426
            var comparer = Comparer<object?[]>.Create((a, b) => PipelinePropertyUtilities.Compare(a, b, _caseSensitive));
            var entries = _mixedTypes ? _entries.AsEnumerable() : _entries.OrderBy(entry => entry.Keys, comparer);
            foreach (var (keys, value) in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (var i = 0; i < keys.Length; i++)
                    keys[i] = keys[i] == PipelinePropertyUtilities.Missing ? null : PowerShellWasmOutput.AsNull(keys[i]);
                var tuple = LookupTuple(keys);
                if (!lookup.TryGetValue(tuple, out var group))
                {
                    var match = _mixedTypes
                        ? groups.Find(candidate => comparer.Compare(candidate.Values, keys) == 0)
                        : groups.Count > 0 && comparer.Compare(groups[^1].Values, keys) == 0 ? groups[^1] : null;
                    if (match is null)
                    {
                        var name = string.Join(", ", keys.Select((key, i) => key is null ? null :
                            FormatKey(key, _expressions.Count > 0 && _expressions[i] is not PowerShellWasmScriptBlock))
                            .Where(text => text is not null));
                        match = new(name, keys);
                        groups.Add(match);
                    }
                    lookup[tuple] = group = match;
                }
                // GroupInfoNoElement increments Count without retaining members. Group remains an empty collection.
                // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Group-Object.cs#L105-L139
                group.Count++;
                if (!_noElement) (group.Items ??= []).Add(value);
            }
            if (_asHashTable)
            {
                await WriteTableAsync(groups, cancellationToken);
                return;
            }
            foreach (var group in groups)
                await _context.ExecutionContext.WriteOutputAsync(new Language.PowerShellWasmCustomObject
                {
                    ["Values"] = group.Values,
                    ["Count"] = group.Count,
                    ["Group"] = group.Members,
                    ["Name"] = group.Name
                }, cancellationToken);
        }

        // EndProcessing uses the underlying key unless AsString requests the group's display name.
        // Keep the table local until every key succeeds so an invalid key never yields a partial lookup.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Group-Object.cs#L514-L546
        private ValueTask WriteTableAsync(List<GroupBucket> groups, CancellationToken cancellationToken)
        {
            var table = new System.Collections.Hashtable(groups.Count,
                _caseSensitive ? StringComparer.CurrentCulture : StringComparer.CurrentCultureIgnoreCase);
            foreach (var group in groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = _asString ? group.Name : PipelinePropertyUtilities.ComparisonValue(group.Values[0]);
                if (key is null || table.ContainsKey(key))
                {
                    const string message = "The objects grouped by this property cannot be expanded because there is a key duplication. " +
                        "Provide a valid value for the property, and then try again.";
                    const string id = message + "," + CommandType;
                    var error = _context.ExecutionContext.CreateStatementError("System.Exception", message, id,
                        category: "InvalidArgument", activity: "Group-Object");
                    return _context.ExecutionContext.WritePipelineBindingErrorAsync(id, "Exception", message,
                        null, cancellationToken, sourceError: error);
                }
                table.Add(key, group.Members);
            }
            return _context.ExecutionContext.WriteOutputAsync(table, cancellationToken);
        }
    }

    // The tuple lookup uses the base object's ToString for non-comparable values. Array and ArrayList
    // keys therefore match by type, even though sorting compares their elements as text. Keep Values intact.
    // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/Microsoft.PowerShell.Commands.Utility/commands/utility/ObjectCommandComparer.cs#L78-L132
    private static object?[] LookupTuple(object?[] keys)
    {
        object?[]? tuple = null;
        for (var i = 0; i < keys.Length; i++)
            if (PipelinePropertyUtilities.ComparisonValue(keys[i]) is System.Collections.IList items)
                (tuple ??= (object?[])keys.Clone())[i] = items.GetType().TypeHandle;
        return tuple ?? keys;
    }

    // GroupInfo.BuildName braces a direct collection property. A calculated key or a pipeline
    // item arrives wrapped in a PSObject and uses its space-separated display text instead.
    // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Group-Object.cs#L141-L169
    private static string FormatKey(object key, bool property) => property && key is System.Collections.ICollection items
        ? "{" + string.Join(", ", items.Cast<object?>().Select(PowerShellWasmCommandUtilities.ToInvariantString)) + "}"
        : PipelinePropertyUtilities.KeyText(key);

    private sealed record GroupBucket(string Name, object?[] Values)
    {
        public int Count { get; set; }
        public List<object?>? Items { get; set; }
        public object?[] Members => Items?.ToArray() ?? Array.Empty<object?>();
    }
}
