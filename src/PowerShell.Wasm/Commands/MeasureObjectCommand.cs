using System.Globalization;

namespace PSWasm.Commands;

internal sealed class MeasureObjectCommand : IPowerShellWasmPipelineCommand
{
    internal const string CommandType = "Microsoft.PowerShell.Commands.MeasureObjectCommand";
    public IReadOnlyCollection<string> SwitchParameters =>
        ["StandardDeviation", "Sum", "AllStats", "Average", "Maximum", "Minimum", "Line", "Word", "Character", "IgnoreWhiteSpace"];

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        new Processor(context, hasPipelineInput);

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        var processor = CreateProcessor(context, context.PipelineInput.Count > 0);
        await processor.BeginAsync(cancellationToken);
        foreach (var record in context.PipelineInput) await processor.ProcessAsync(record, cancellationToken);
        await processor.CompleteAsync(cancellationToken);
    }

    // Behavioral guidance: MeasureObjectCommand.ProcessRecord reads each value before the producer resumes.
    // Browser adaptation resolves only allowlisted properties and calculates each field once per input.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Measure-Object.cs#L465-L554
    private sealed class Processor : IPowerShellWasmPipelineProcessor
    {
        private readonly PowerShellWasmCommandContext _context;
        private readonly bool _hasPipelineInput;
        private readonly IReadOnlyList<object?> _properties;
        private readonly Dictionary<string, Statistics> _statistics = new(StringComparer.OrdinalIgnoreCase);
        private readonly bool _measureSum, _measureAverage, _measureMin, _measureMax, _measureDeviation;
        private readonly bool _text, _lines, _words, _characters, _ignoreWhiteSpace;
        private int _record;
        private bool _nonNumericError;

        private sealed class Statistics
        {
            public int Count, LastRecord, Lines, Words, Characters;
            public double Sum, Variance;
            public object? Minimum, Maximum;
        }

        public Processor(PowerShellWasmCommandContext context, bool hasPipelineInput)
        {
            _context = context;
            _hasPipelineInput = hasPipelineInput;
            bool Requested(string name) => PowerShellWasmCommandUtilities.BindSwitch(context, name, "Measure-Object", CommandType);
            var all = Requested("AllStats");
            _measureSum = Requested("Sum") || all;
            _measureAverage = Requested("Average") || all;
            _measureMin = Requested("Minimum") || all;
            _measureMax = Requested("Maximum") || all;
            _measureDeviation = Requested("StandardDeviation") || all;
            _lines = Requested("Line");
            _words = Requested("Word");
            _characters = Requested("Character");
            _ignoreWhiteSpace = Requested("IgnoreWhiteSpace");
            _properties = PipelinePropertyUtilities.GetExpressions(context);
            if (context.Parameters.ContainsKey("Property") || context.Arguments.Count > 0)
                ValidateProperties(context);
            else
                _statistics.Add(string.Empty, new());

            // The supplied parameter names select the set even for -Word:$false or -Sum:$false.
            var parameters = context.Parameters;
            _text = parameters.ContainsKey("Line") || parameters.ContainsKey("Word") ||
                parameters.ContainsKey("Character") || parameters.ContainsKey("IgnoreWhiteSpace");
            if (_text && (parameters.ContainsKey("AllStats") || parameters.ContainsKey("Sum") ||
                parameters.ContainsKey("Average") || parameters.ContainsKey("Minimum") ||
                parameters.ContainsKey("Maximum") || parameters.ContainsKey("StandardDeviation")))
                throw context.ExecutionContext.CreateCmdletException("Measure-Object", CommandType, "ParameterBindingException",
                    "AmbiguousParameterSet", "InvalidArgument", Language.PowerShellWasmAstExecutor.AmbiguousSetMessage);
        }

        private void ValidateProperties(PowerShellWasmCommandContext context)
        {
            var input = context.Parameters.TryGetValue("Property", out var property) ? property : context.Arguments[0];
            if (_properties.Count == 0 || _properties.Any(p => p is null))
            {
                var reason = PowerShellWasmOutput.AsNull(input) is null
                    ? "The argument is null or empty. Provide an argument that is not null or empty, and then try the command again."
                    : "The argument is null, empty, or an element of the argument collection contains a null value. " +
                      "Supply a collection that does not contain any null values and then try the command again.";
                throw context.ExecutionContext.CreateCmdletException("Measure-Object", CommandType, "ParameterBindingValidationException",
                    "ParameterArgumentValidationError", "InvalidData", "Cannot validate argument on parameter 'Property'. " + reason);
            }
            foreach (var item in _properties)
            {
                var problem = item switch
                {
                    "" => "Cannot convert value \"\" to type \"Microsoft.PowerShell.Commands.PSPropertyExpression\". " +
                          "Error: \"Cannot process argument because the value of argument \"s\" is null. Change the value of argument \"s\" to a non-null value.\"",
                    System.Collections.IDictionary => "Cannot convert the \"System.Collections.Hashtable\" value of type " +
                        "\"System.Collections.Hashtable\" to type \"Microsoft.PowerShell.Commands.PSPropertyExpression\".",
                    _ => null
                };
                if (problem is not null)
                    throw context.ExecutionContext.CreateCmdletException("Measure-Object", CommandType, "ParameterBindingException",
                        "CannotConvertArgumentNoMessage", "InvalidArgument", "Cannot bind parameter 'Property'. " + problem);
            }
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
            _record++;
            if (_properties.Count == 0)
            {
                await MeasureAsync(_statistics[string.Empty], value, false, cancellationToken);
                return;
            }
            foreach (var expression in _properties)
            {
                if (expression is PowerShellWasmScriptBlock script)
                {
                    var stat = GetStatistics(script.SourceText ?? string.Empty);
                    if (stat.LastRecord == _record) continue;
                    // A failed expression contributes a null measurement. Only a successful expression
                    // with no output contributes numeric zero to the extrema.
                    var item = new PowerShellWasmPipelineInputItem(value, PowerShellWasmPipelineValue.GetVariables(record));
                    var (measured, _) = await PipelinePropertyUtilities.EvaluateScriptAsync(
                        _context.ExecutionContext, script, item, cancellationToken, emptyResult: _text ? null : 0);
                    await MeasureAsync(stat, measured, true, cancellationToken);
                    continue;
                }
                var pattern = PowerShellWasmCommandUtilities.ToInvariantString(expression);
                var names = SelectObjectCommand.ResolveExpansion(value, pattern, int.MaxValue);
                // A missing literal reserves its place and casing. Wildcards discover fields as they arrive.
                if (names.Length == 0 && pattern.IndexOfAny(['*', '?', '[']) < 0) GetStatistics(pattern);
                foreach (var name in names)
                {
                    var stat = GetStatistics(name);
                    if (stat.LastRecord != _record && SelectObjectCommand.TryReadExpansion(value, name, out var measured))
                        await MeasureAsync(stat, measured, false, cancellationToken);
                }
            }
        }

        private Statistics GetStatistics(string name)
        {
            if (!_statistics.TryGetValue(name, out var stat)) _statistics.Add(name, stat = new());
            return stat;
        }

        private async ValueTask MeasureAsync(Statistics stat, object? measured, bool calculated, CancellationToken cancellationToken)
        {
            // AnalyzeValue counts resolved properties before numeric validation. A present null contributes
            // zero to the mean and sample variance.
            // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Measure-Object.cs#L510-L643
            stat.LastRecord = _record;
            stat.Count++;
            measured = Language.PowerShellWasmNoteProperties.Base(PowerShellWasmOutput.AsNull(measured));
            if (_text)
            {
                // Direct input uses the base object. Calculated properties can produce a wrapped list of values.
                var text = measured switch
                {
                    Language.PowerShellWasmCustomObject when _properties.Count == 0 => string.Empty,
                    Language.PowerShellWasmCustomObject => PowerShellWasmCommandUtilities.ToInvariantString(measured),
                    Array when calculated => Language.PowerShellWasmAstExecutor.ToExpandableString(measured, " "),
                    _ => measured?.ToString() ?? string.Empty
                };
                MeasureText(stat, text);
                return;
            }
            if (_measureSum || _measureAverage || _measureDeviation)
            {
                double number = 0;
                if (measured is not null && !TryMeasureNumber(measured, out number))
                {
                    _nonNumericError = true;
                    var text = calculated && measured is Array
                        ? Language.PowerShellWasmAstExecutor.ToExpandableString(measured, " ")
                        : PowerShellWasmCommandUtilities.ToInvariantString(measured);
                    await _context.ExecutionContext.WriteCommandErrorAsync(
                        "NonNumericInputObject," + CommandType, "PSInvalidOperationException",
                        $"Input object \"{text}\" is not numeric.",
                        "InvalidType", "Measure-Object", measured, cancellationToken);
                    return;
                }
                // Adapt AnalyzeNumber's online sample variance. Retain its operation order for double precision.
                // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Measure-Object.cs#L767-L783
                if (_measureDeviation && stat.Count > 1)
                {
                    var delta = number - stat.Sum / (stat.Count - 1);
                    stat.Variance *= (stat.Count - 2.0) / (stat.Count - 1);
                    stat.Variance += delta * delta / stat.Count;
                }
                stat.Sum += number;
            }
            if (_measureMin) stat.Minimum = Extreme(_context, stat.Minimum, measured, minimum: true);
            if (_measureMax) stat.Maximum = Extreme(_context, stat.Maximum, measured, minimum: false);
        }

        // Adapt TextCountUtilities to a single pass per value. LF ends a line, while CR and other
        // Unicode whitespace delimit words. Character counts use UTF-16 code units.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Measure-Object.cs#L650-L759
        private void MeasureText(Statistics stat, string text)
        {
            if (text.Length == 0) return;
            if (_characters && !_ignoreWhiteSpace) stat.Characters += text.Length;
            if (!_lines && !_words && !(_characters && _ignoreWhiteSpace)) return;
            var inWord = false;
            foreach (var c in text)
            {
                if (_lines && c == '\n') stat.Lines++;
                if (char.IsWhiteSpace(c)) inWord = false;
                else
                {
                    if (_characters && _ignoreWhiteSpace) stat.Characters++;
                    if (_words && !inWord) stat.Words++;
                    inWord = true;
                }
            }
            if (_lines && text[^1] != '\n') stat.Lines++;
        }

        public async ValueTask CompleteAsync(CancellationToken cancellationToken)
        {
            // Like CreateGenericMeasureInfo, keep the unrounded doubles and preserve the original
            // extrema if either cannot convert to double.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Measure-Object.cs#L835-L938
            foreach (var (name, stat) in _statistics)
            {
                if (_properties.Count > 0 && stat.Count == 0) continue;
                if (_text)
                {
                    await _context.ExecutionContext.WriteOutputAsync(new Language.PowerShellWasmCustomObject
                    {
                        ["Lines"] = _lines ? stat.Lines : null,
                        ["Words"] = _words ? stat.Words : null,
                        ["Characters"] = _characters ? stat.Characters : null,
                        ["Property"] = _properties.Count > 0 ? name : null
                    }, cancellationToken);
                    continue;
                }
                var min = Comparable(stat.Minimum);
                var max = Comparable(stat.Maximum);
                var numeric = (min is null or double) && (max is null or double);
                await _context.ExecutionContext.WriteOutputAsync(new Language.PowerShellWasmCustomObject
                {
                    ["Count"] = stat.Count,
                    ["Average"] = _measureAverage && !_nonNumericError && stat.Count > 0 ? stat.Sum / stat.Count : null,
                    ["Sum"] = _measureSum && !_nonNumericError ? stat.Sum : null,
                    ["Maximum"] = numeric ? max : stat.Maximum,
                    ["Minimum"] = numeric ? min : stat.Minimum,
                    ["StandardDeviation"] = _measureDeviation && !_nonNumericError ? Math.Sqrt(stat.Variance) : null,
                    ["Property"] = _properties.Count > 0 ? name : null
                }, cancellationToken);
            }
        }
    }

    private static object? Comparable(object? value) =>
        value is not null && TryMeasureNumber(value, out var number) ? number : value;

    private static object? Extreme(PowerShellWasmCommandContext context, object? previous, object? current, bool minimum)
    {
        if (previous is null || ReferenceEquals(previous, current)) return current;
        // MeasureObjectCommand.Compare passes like-typed keys to LanguagePrimitives.Compare.
        // Distinct arrays of the same type have no intrinsic ordering.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Measure-Object.cs#L616-L643
        if (previous is Array && current is Array && previous.GetType() == current.GetType())
            throw context.ExecutionContext.CreateCmdletException("Measure-Object", "Microsoft.PowerShell.Commands.MeasureObjectCommand",
                "PSArgumentException", "Argument", "InvalidArgument", $"Cannot compare \"{previous}\" because it is not IComparable.");
        var left = Comparable(previous);
        var right = Comparable(current);
        var comparison = right is null ? (left is double number && number < 0 ? -1 : 1)
            : left is double a && right is double b ? a.CompareTo(b)
            : PowerShellWasmCommandUtilities.CompareText(PowerShellWasmCommandUtilities.ToInvariantString(left),
                PowerShellWasmCommandUtilities.ToInvariantString(right), caseSensitive: true);
        return (minimum ? comparison > 0 : comparison < 0) ? current : previous;
    }

    private static bool TryMeasureNumber(object? value, out double number)
    {
        if (value is string text)
        {
            text = text.Trim();
            if (text.Length == 0) { number = 0; return true; }
            if (double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out number))
                return true;
            if (!Language.PowerShellWasmNumericLiteral.TryParse(text, out value)) return false;
        }
        return PowerShellWasmCommandUtilities.TryToNumber(value, out number);
    }
}
