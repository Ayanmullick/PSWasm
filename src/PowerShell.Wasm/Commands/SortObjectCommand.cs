namespace PSWasm.Commands;

internal sealed class SortObjectCommand : IPowerShellWasmPipelineCommand
{
    internal const string CommandType = "Microsoft.PowerShell.Commands.SortObjectCommand";
    // Top and Bottom use distinct parameter sets and require positive Int32 counts.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Sort-Object.cs#L24-L63
    private static readonly Language.ParameterRangeValidation LimitRange = new(1, int.MaxValue);
    public IReadOnlyCollection<string> SwitchParameters => ["Stable", "Descending", "Unique", "CaseSensitive"];

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        new Processor(context, hasPipelineInput);

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        var processor = new Processor(context, context.PipelineInput.Count > 0);
        await processor.BeginAsync(cancellationToken);
        foreach (var record in context.PipelineInput) await processor.ProcessAsync(record, cancellationToken);
        await processor.CompleteAsync(cancellationToken);
    }

    // Behavioral guidance: SortObjectCommand.EndProcessing resolves keys after collecting the input.
    // Browser-safe adaptation uses runtime values and allowlisted property/script expressions, without native ETS.
    // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Sort-Object.cs#L239-L246
    private sealed class Processor : IPowerShellWasmPipelineProcessor
    {
        private readonly PowerShellWasmCommandContext _context;
        private readonly bool _descending, _unique, _caseSensitive, _hasPipelineInput;
        private readonly int _top, _bottom;
        private readonly List<PowerShellWasmPipelineInputItem> _input = [];

        public Processor(PowerShellWasmCommandContext context, bool hasPipelineInput)
        {
            _context = context;
            _hasPipelineInput = hasPipelineInput;
            _descending = PowerShellWasmCommandUtilities.BindSwitch(context, "Descending", "Sort-Object", CommandType);
            _unique = PowerShellWasmCommandUtilities.BindSwitch(context, "Unique", "Sort-Object", CommandType);
            _caseSensitive = PowerShellWasmCommandUtilities.BindSwitch(context, "CaseSensitive", "Sort-Object", CommandType);
            // Even a false switch selects the Stable parameter set. Sorting itself always preserves ties here.
            PowerShellWasmCommandUtilities.BindSwitch(context, "Stable", "Sort-Object", CommandType);
            _top = Limit("Top");
            _bottom = Limit("Bottom");
            if ((_top > 0 && _bottom > 0) || ((_top > 0 || _bottom > 0) && context.Parameters.ContainsKey("Stable")))
                throw context.ExecutionContext.CreateCmdletException("Sort-Object", CommandType, "ParameterBindingException",
                    "AmbiguousParameterSet", "InvalidArgument", Language.PowerShellWasmAstExecutor.AmbiguousSetMessage);

            int Limit(string name) => context.Parameters.TryGetValue(name, out var value)
                ? PowerShellWasmCommandUtilities.BindInt32(context, name, value, "Sort-Object", CommandType, LimitRange) : 0;
        }

        public ValueTask BeginAsync(CancellationToken cancellationToken) =>
            !_hasPipelineInput && _context.Parameters.TryGetValue("InputObject", out var input)
                ? ProcessAsync(input, cancellationToken) : ValueTask.CompletedTask;

        public ValueTask ProcessAsync(object? record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = PowerShellWasmPipelineValue.Unwrap(record);
            if (_hasPipelineInput && _context.Parameters.ContainsKey("InputObject"))
                return _context.ExecutionContext.WritePipelineBindingErrorAsync("InputObjectNotBound," + CommandType,
                    "ParameterBindingException", "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
                    "or the input and its properties do not match any of the parameters that take pipeline input.", value, cancellationToken);
            if (value is null || PowerShellWasmOutput.IsNoOutput(value)) return ValueTask.CompletedTask;
            var item = new PowerShellWasmPipelineInputItem(value, PowerShellWasmPipelineValue.GetVariables(record));
            _input.Add(item);
            return ValueTask.CompletedTask;
        }

        public async ValueTask CompleteAsync(CancellationToken cancellationToken)
        {
            // Sorting resolves keys after collecting input; grouping resolves keys on arrival.
            var (expressions, directions) = ResolveKeys();
            var items = new List<SortItem>(_input.Count);
            foreach (var item in _input)
                items.Add(new(item, await PipelinePropertyUtilities.EvaluateAsync(_context.ExecutionContext,
                    CommandType, item, expressions, cancellationToken), items.Count));

            // Like Heapify, break ties by input position but compare only keys for uniqueness.
            // Keep the existing full sort for browser-sized inputs, then take a window of the distinct rows.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Sort-Object.cs#L121-L165
            int CompareKeys(SortItem left, SortItem right) =>
                PipelinePropertyUtilities.Compare(left.Keys, right.Keys, _caseSensitive, _descending, directions);
            items.Sort((left, right) =>
            {
                var order = CompareKeys(left, right);
                return order != 0 ? order : left.Index.CompareTo(right.Index);
            });
            var count = items.Count;
            if (_unique && count > 1)
            {
                count = 1;
                for (var i = 1; i < items.Count; i++)
                    if (CompareKeys(items[count - 1], items[i]) != 0) items[count++] = items[i];
            }
            var start = _bottom > 0 ? Math.Max(0, count - _bottom) : 0;
            var end = _top > 0 ? Math.Min(count, _top) : count;
            for (var i = start; i < end; i++)
            {
                var item = items[i];
                await _context.ExecutionContext.WriteOutputAsync(
                    PowerShellWasmPipelineValue.Wrap(item.Input.Value, item.Input.Variables), cancellationToken);
            }
        }

        // As in OrderByProperty.ExpandExpressions, wildcard columns come from all input rows in name order.
        // Browser discovery stays within the same property surface as Select-Object.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/OrderObjectBase.cs#L273-L317
        private (IReadOnlyList<object?> Keys, IReadOnlyList<bool>? Directions) ResolveKeys()
        {
            var properties = PipelinePropertyUtilities.GetExpressions(_context);
            if (properties.Count == 0) return (properties, null);
            var keys = new List<object?>(properties.Count);
            var directions = new List<bool>(properties.Count);
            var seenDictionary = false;
            foreach (var property in properties)
            {
                var (key, descending) = PipelinePropertyUtilities.ReadOrderKey(_context, property, ref seenDictionary, _descending);
                if (key is string pattern && pattern.IndexOfAny(['*', '?', '[']) >= 0)
                {
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in _input)
                        names.UnionWith(SelectObjectCommand.ResolveExpansion(item.Value!, pattern, int.MaxValue));
                    foreach (var name in names.Order(StringComparer.OrdinalIgnoreCase))
                    {
                        keys.Add(name);
                        directions.Add(descending);
                    }
                }
                else
                {
                    keys.Add(key);
                    directions.Add(descending);
                }
            }
            return (keys, keys.Count == 0 ? null : directions);
        }
    }

    private sealed record SortItem(PowerShellWasmPipelineInputItem Input, object?[] Keys, int Index);
}
