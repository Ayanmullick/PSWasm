using System.Collections.ObjectModel;

namespace PSWasm.Language;

internal sealed partial class PowerShellWasmAstExecutor
{
    internal const string AmbiguousSetMessage = "Parameter set cannot be resolved using the specified named parameters. " +
        "One or more parameters issued cannot be used together or an insufficient number of parameters were provided.";

    // CmdletParameterBinderController.ValidateParameterSets and BindPipelineParameters restore the command-line
    // set flags before binding each new record. Keep only the static set metadata and a read-only script view.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs
    private sealed class ParameterSetSelection
    {
        private const string All = "__AllParameterSets";
        private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
        private readonly string? defaultSet;
        private readonly Dictionary<string, object?> cmdlet = new(StringComparer.OrdinalIgnoreCase);
        private string[] candidates, commandSets = [];
        private bool constrained, commandConstrained;
        public string? Selected { get; private set; }
        public IReadOnlyDictionary<string, object?> Cmdlet { get; }

        public ParameterSetSelection(IReadOnlyList<ParameterDeclarationAst> parameters, string? defaultSet)
        {
            this.defaultSet = string.IsNullOrEmpty(defaultSet) || Comparer.Equals(defaultSet, All) ? null : defaultSet;
            candidates = parameters.SelectMany(p => p.NamedParameterSets).OfType<string>().Prepend(this.defaultSet)
                .OfType<string>().Distinct(Comparer).ToArray();
            if (candidates.Length == 0) candidates = [All];
            Cmdlet = new ReadOnlyDictionary<string, object?>(cmdlet);
            SetVisible(this.defaultSet);
        }

        public bool Allows(ParameterDeclarationAst p, Func<ParameterSetAttribute, bool>? option = null) =>
            Attributes(p, option).Any(a => a.Set is null || candidates.Contains(a.Set, Comparer));

        private static IEnumerable<ParameterSetAttribute> Attributes(ParameterDeclarationAst p, Func<ParameterSetAttribute, bool>? option)
        {
            IEnumerable<ParameterSetAttribute> attributes = p.SetAttributes.Count != 0 ? p.SetAttributes :
                [new(null, p.Position, p.ValueFromPipeline, p.ValueFromPipelineByPropertyName, p.ValueFromRemainingArguments)];
            return option is null ? attributes : attributes.Where(option);
        }

        public bool Narrow(ParameterDeclarationAst p, Func<ParameterSetAttribute, bool>? option = null)
        {
            var names = Attributes(p, option).Select(a => a.Set).ToArray();
            if (names.Contains(null)) return true;
            candidates = candidates.Where(s => names.Contains(s, Comparer)).ToArray();
            constrained = true;
            return candidates.Length > 0;
        }

        public IEnumerable<T> PreferDefault<T>(IReadOnlyList<T> matches, Func<T, ParameterDeclarationAst> parameter,
            Func<ParameterSetAttribute, bool> option)
        {
            if (defaultSet is null || !candidates.Contains(defaultSet, Comparer)) return matches;
            var preferred = matches.Where(m => Attributes(parameter(m), option).Any(a => a.Set is null || Comparer.Equals(defaultSet, a.Set))).ToArray();
            // A common parameter alone does not select the default over a parameter that distinguishes another set.
            return preferred.Any(m => Attributes(parameter(m), option).Any(a => Comparer.Equals(defaultSet, a.Set))) ? preferred : matches;
        }

        public IEnumerable<ParameterDeclarationAst[]> PipelineGroups(ParameterDeclarationAst[] eligible,
            Func<ParameterSetAttribute, bool> option)
        {
            if (defaultSet is not null && candidates.Contains(defaultSet, Comparer))
            {
                var preferred = eligible.Where(p => Attributes(p, option).Any(a => a.Set is null || Comparer.Equals(a.Set, defaultSet))).ToArray();
                if (preferred.Length > 0)
                {
                    yield return preferred;
                    eligible = eligible.Except(preferred).ToArray();
                }
            }
            if (eligible.Length > 0) yield return eligible;
        }

        public bool Finish(IReadOnlyList<ParameterDeclarationAst> parameters, Func<ParameterDeclarationAst, bool> isBound,
            bool pipelinePending, bool begin)
        {
            if (begin) { commandSets = candidates; commandConstrained = constrained; }
            var defer = pipelinePending && parameters.Any(p => !isBound(p) && Allows(p, a => a.ByValue || a.ByProperty));
            string? selected = null;
            if (candidates.Length == 0) return false;
            if (candidates.Length == 1) selected = candidates[0];
            else if (defaultSet is not null && candidates.Contains(defaultSet, Comparer)) selected = defaultSet;
            else if (!defer)
            {
                // An unbound mandatory parameter on every set cannot discriminate between the declared sets.
                var possible = candidates.Where(s => !parameters.Any(p => !p.IsMandatoryInSet(null) &&
                    p.IsMandatoryInSet(s) && !isBound(p))).ToArray();
                if (possible.Length != 1) return false;
                selected = possible[0];
            }
            Selected = selected;
            SetVisible(selected is not null && (constrained || defaultSet is not null || candidates.Length > 1) ? selected : null);
            return true;
        }

        public void StartRecord() { candidates = commandSets; constrained = commandConstrained; }
        private void SetVisible(string? name) => cmdlet["ParameterSetName"] = name ?? All;
    }
}
