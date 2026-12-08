using PSWasm.Language;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace PSWasm;

public sealed class PowerShellWasmExecutionContext
{
    private const string ErrorRecordDataKey = "PSWasm.ErrorRecord";

    private VariableFrame _frame = new(null, isOverlay: false);
    private Dictionary<string, object?> _variables => _frame.Values;
    private readonly Dictionary<string, string> _environment;
    private readonly Dictionary<int, Dictionary<string, object?>> _domSessions = [];
    private readonly List<object?> _errors = [];
    private readonly List<object?> _output = [];
    private readonly List<PipelineVariable> _pipelineVariables = [];
    private OutputPort? _outputPort;
    private DiagnosticObserver? _diagnosticObserver;
    private VariableFrame? _scriptCallerFrame;
    private PowerShellWasmAstExecutor? _scriptValidator;
    private int _nextDomSessionId = 1;
    private int _nextDomEventRegistrationId = 1;
    private bool _lastCommandSucceeded = true;
    private PipelineStatus? _pipelineStatus;
    private Exception? _currentException;
    private readonly ConditionalWeakTable<object, ErrorIdentity> _errorExceptions = new();
    private readonly ConditionalWeakTable<Exception, Dictionary<string, Dictionary<string, object?>>> _caughtDescriptors = new();
    private readonly ConditionalWeakTable<string, string> _splatParameterNames = new();

    // Native $args marks only unbound parameter-name strings with private PSObject metadata. Keep the same
    // identity across shallow copies and separate ExecuteAsync calls without changing the value's CLR type.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/scriptparameterbindercontroller.cs#L134-L223
    internal string MarkSplatParameter(string spelling, string name)
    {
        var text = new string(spelling.AsSpan());
        _splatParameterNames.Add(text, name);
        return text;
    }

    internal string? GetSplatParameterName(string text) => _splatParameterNames.TryGetValue(text, out var name) ? name : null;

    internal string AsPlainString(string text) => GetSplatParameterName(text) is null ? text : new string(text.AsSpan());

    internal object? ConvertOptimizedValue(string typeName, object? value) =>
        CompleteStringConversion(typeName, PowerShellWasmAstExecutor.ConvertOptimizedValue(typeName, value, OutputFieldSeparator));

    internal object? CompleteStringConversion(string typeName, object? value)
    {
        if (value is not (string or string[])) return value;
        var type = PowerShellWasmAstExecutor.NormalizeCastTypeName(typeName);
        if (type == "string" && value is string text) return AsPlainString(text);
        if (type == "string[]" && value is string[] strings && strings.Any(s => s is not null && GetSplatParameterName(s) is not null))
            return strings.Select(s => s is null ? null : AsPlainString(s)).ToArray();
        return value;
    }

    public PowerShellWasmExecutionContext(IDictionary<string, string>? environment = null, IPowerShellWasmDomHost? domHost = null)
    {
        _environment = environment is null ? new(StringComparer.OrdinalIgnoreCase) : new(environment, StringComparer.OrdinalIgnoreCase);
        DomHost = domHost;
        InitializeAutomaticVariables();
    }

    public IPowerShellWasmDomHost? DomHost { get; }
    public IReadOnlyList<PowerShellWasmOutputRecord> Records => _output.Where(IsVisibleOutput).Select(FormatRecord).ToArray();
    public IReadOnlyList<string> Output => Records.Select(FormatRecordLine).ToArray();
    public int ErrorCount => _errors.Count;
    internal bool LastCommandSucceeded => _lastCommandSucceeded;

    internal IDisposable WithPipelineStatus(PipelineStatus status)
    {
        var previous = _pipelineStatus;
        _pipelineStatus = status;
        return new ActionScope(() => _pipelineStatus = previous);
    }

    internal void ClearOutput() =>
        _output.Clear();

    public string? GetEnvironmentVariable(string name) =>
        _environment.TryGetValue(name, out var value) ? value : Environment.GetEnvironmentVariable(name);

    public void SetEnvironmentVariable(string name, string? value)
    {
        if (value is null)
        {
            _environment.Remove(name);
            return;
        }

        _environment[name] = value;
    }

    public object? GetVariable(string name) =>
        PowerShellWasmOutput.AsNull(GetRawVariable(name));

    public IReadOnlyDictionary<string, object?> GetVariables() =>
        GetRawVariables().ToDictionary(static item => item.Key, static item => PowerShellWasmOutput.AsNull(item.Value),
            StringComparer.OrdinalIgnoreCase);

    // Keep no-output values internally; callers of the public host API receive null without changing stored state.
    internal object? GetRawVariable(string name)
    {
        var path = ParseVariablePath(name);
        name = path.Name;
        if (name == "?") return _lastCommandSucceeded;
        if (name.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.Equals("null", StringComparison.OrdinalIgnoreCase)) return null;
        var start = path.Scope is null ? _frame : GetScopeStart(_frame, path.Scope);
        foreach (var frame in EnumerateScopeFrames(start, includeParents: path.Scope is null))
        {
            if (!IsVisibleVariable(frame, name, _frame)) continue;
            if (frame.Values.TryGetValue(name, out var value)) return GetVariableValue(frame, name, value);
        }
        return null;
    }

    // Scope-qualified reads select one scope; unqualified reads walk parents and skip their private variables.
    // Browser sessions have one root script/global scope; temporary invocation frames do not add scope depth.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/SessionStateVariableAPIs.cs#L1791-L1853
    internal IReadOnlyDictionary<string, object?> GetRawVariables(string? scope = null, bool searchParents = true)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var start = scope is null ? _frame : GetScopeStart(_frame, scope);
        foreach (var frame in EnumerateScopeFrames(start, includeParents: scope is null && searchParents))
            foreach (var item in frame.Values)
                if (!values.ContainsKey(item.Key) && (scope is not null || IsVisibleVariable(frame, item.Key, _frame)))
                    values[item.Key] = GetVariableValue(frame, item.Key, item.Value);
        values["?"] = _lastCommandSucceeded;
        values["true"] = true;
        values["false"] = false;
        values["null"] = null;
        if (values.TryGetValue("_", out var pipelineItem)) values["PSItem"] = pipelineItem;
        return values;
    }

    private object? GetVariableValue(VariableFrame frame, string name, object? value) =>
        frame.Parent is null && name.Equals("Error", StringComparison.OrdinalIgnoreCase) ? _errors.ToArray() : value;

    internal bool HasVariableInCurrentScope(string name)
    {
        name = UnaliasVariableName(name);
        for (var frame = _frame; frame is not null; frame = frame.Parent)
        {
            if (frame.Values.ContainsKey(name)) return true;
            if (!frame.IsOverlay) break;
        }
        return false;
    }

    internal bool HasParameterVariable(string name)
    {
        var target = ResolveVariableAssignment(_frame, name);
        return !target.ReplacePrivate && target.Frame.Values.ContainsKey(target.Name);
    }

    internal Dictionary<string, object?> NewDomSession(string? name, string? target)
    {
        var id = _nextDomSessionId++;
        var session = CreateDomSessionRecord(
            id,
            string.IsNullOrWhiteSpace(name) ? $"DomSession{id}" : name,
            string.IsNullOrWhiteSpace(target) ? "document" : target);

        _domSessions[id] = session;
        return CloneDomSession(session);
    }

    internal IReadOnlyList<Dictionary<string, object?>> GetDomSessions() =>
        _domSessions.Values.OrderBy(static session => session["Id"]).Select(CloneDomSession).ToArray();

    internal bool RemoveDomSession(int id) =>
        _domSessions.Remove(id);

    internal int GetNextDomEventRegistrationId() =>
        _nextDomEventRegistrationId++;

    internal PowerShellWasmResult CreateResult(IEnumerable<object?> output) =>
        new(output.Where(IsVisibleOutput).Select(FormatRecord).ToArray());

    public void SetVariable(string name, object? value, string? scope = null)
    {
        if (scope is null && name.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            SetEnvironmentVariable(name[4..], value is null ? null : Convert.ToString(value, CultureInfo.InvariantCulture));
            return;
        }

        SetFrameVariable(_frame, name, value, scope, commandWrite: true);
    }

    public async ValueTask SetVariableAsync(string name, object? value, string? scope = null, CancellationToken cancellationToken = default)
    {
        if (scope is null && name.StartsWith("env:", StringComparison.OrdinalIgnoreCase)) { SetVariable(name, value); return; }
        await SetFrameVariableAsync(_frame, name, value, scope, commandWrite: true, cancellationToken);
    }

    // Set-Variable creates a PSVariable when its literal Name does not match an existing entry. A qualifier can
    // then select an existing slot, replacing that slot's attributes and options instead of assigning its value.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/SessionStateScope.cs#L430-L490
    internal void SetNewVariable(string name, object? value, string? scope)
    {
        if (scope is null && name.StartsWith("env:", StringComparison.OrdinalIgnoreCase)) { SetVariable(name, value); return; }
        var target = ResolveVariableAssignment(_frame, name, scope);
        AssertWritableVariable(target.Name);
        if (target.Name.Equals("null", StringComparison.OrdinalIgnoreCase)) return;
        if (!target.ReplacePrivate && target.Frame.OptimizedTypes.TryGetValue(target.Name, out var localType))
            value = ConvertOptimizedValue(localType, value);
        target.Frame.Constraints.Remove(target.Name);
        target.Frame.PrivateNames.Remove(target.Name);
        StoreVariable(target, value, forcePrivate: true);
    }

    internal object? AssignVariable(string name, object? value)
    {
        if (name.StartsWith("env:", StringComparison.OrdinalIgnoreCase)) { SetVariable(name, value); return value; }
        return SetFrameVariable(_frame, name, value);
    }

    internal ValueTask<object?> AssignVariableAsync(string name, object? value, CancellationToken token)
    {
        if (name.StartsWith("env:", StringComparison.OrdinalIgnoreCase)) return ValueTask.FromResult(AssignVariable(name, value));
        return SetFrameVariableAsync(_frame, name, value, token: token);
    }

    public void ClearVariable(string name, string? scope = null)
    {
        AssertWritableVariable(name);
        if (scope is null && name.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            SetEnvironmentVariable(name[4..], null);
            return;
        }

        SetFrameVariable(_frame, name, null, scope);
    }

    public async ValueTask ClearVariableAsync(string name, string? scope = null, CancellationToken cancellationToken = default)
    {
        if (scope is null && name.StartsWith("env:", StringComparison.OrdinalIgnoreCase)) { ClearVariable(name); return; }
        await SetFrameVariableAsync(_frame, name, null, scope, token: cancellationToken);
    }

    public void RemoveVariable(string name, string? scope = null)
    {
        AssertWritableVariable(name);
        if (name.Equals("null", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Cannot remove variable null because it is read-only or constant.");
        if (scope is null && name.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            SetEnvironmentVariable(name[4..], null);
            return;
        }

        name = UnaliasVariableName(name);
        var frame = GetAssignmentFrame(GetScopeStart(_frame, scope ?? "local"), name);
        RemoveFrameVariable(frame, name);
    }

    private void RemoveFrameVariable(VariableFrame frame, string name)
    {
        foreach (var variable in _pipelineVariables) variable.Detach(frame, name);
        frame.Values.Remove(name);
        frame.Constraints.Remove(name);
        frame.PrivateNames.Remove(name);
    }

    internal bool HasOptimizedVariable(string name, CastExpressionAst read)
    {
        var target = ResolveVariableAssignment(_frame, name);
        return !target.ReplacePrivate && target.Frame.OptimizedTypes.ContainsKey(target.Name) &&
            !target.Frame.OptimizedTypes.PossiblyUnassignedReads.Contains(read);
    }

    // Type-constrained assignments replace attributes only after successful conversion; ordinary writes reuse them.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/VariableOps.cs#L17-L120
    internal async ValueTask<object?> SetTypedVariableAsync(string name, object? value, IReadOnlyList<CastExpressionAst> attributes,
        bool useVariableAttributes, CancellationToken token)
    {
        var target = ResolveVariableAssignment(_frame, name);
        var frame = target.Frame;
        name = target.Name;
        AssertWritableVariable(name);
        if (!target.ReplacePrivate && frame.OptimizedTypes.TryGetValue(name, out var localType) && !useVariableAttributes)
        {
            value = ConvertOptimizedValue(localType, value);
            StoreVariable(target, value);
            return value;
        }
        var constraint = VariableConstraint.FromAttributes(attributes);
        if (constraint.ValidationRules.Count > 0 && (target.ReplacePrivate || !frame.Values.ContainsKey(name)))
        {
            // AttributeCollection adds attributes from the innermost outward on a newly created PSVariable.
            // Existing variables transform first, then validate, when replacing or reusing their attributes.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/VariableOps.cs
            foreach (var attribute in attributes.Reverse())
            {
                if (attribute.Validation is { } validator) await ValidateVariableAsync(name, value, value, validator, addingAttribute: true, token);
                else value = TransformVariableValue(attribute.TypeName, value);
            }
        }
        else value = await constraint.ConvertAsync(value, this, name, token);
        // A parenthesized variable uses VariableOps even when its storage is a local tuple field. Transform the
        // incoming value first, then write an existing field in its declared type. A new PSVariable with attributes
        // cannot replace a reserved tuple field; the native error terminates this statement.
        // https://github.com/PowerShell/PowerShell/blob/767990ba06f8579d69f99eec46057541374aa892/src/System.Management.Automation/engine/SessionStateScope.cs#L424-L459
        if (!target.ReplacePrivate && frame.OptimizedTypes.TryGetValue(name, out localType))
        {
            if (!frame.Values.ContainsKey(name))
            {
                var error = PowerShellWasmExceptionTypes.Create(PowerShellWasmExceptionTypes.SessionStateUnauthorized,
                    $"Cannot overwrite variable {name} because the variable has been optimized. Try using the New-Variable or " +
                    "Set-Variable cmdlet (without any aliases), or dot-source the command that you are using to set the variable.");
                CreateErrorRecord(error, "SessionStateUnauthorizedAccessException", "VariableNotWritableRare")["TargetObject"] = name;
                error.Data[StatementErrorDataKey] = true;
                throw error;
            }
            StoreVariable(target, ConvertOptimizedValue(localType, value));
            return value;
        }
        StoreVariable(target, value);
        frame.Constraints[name] = constraint;
        return value;
    }

    internal void SetParameterConstraints(IReadOnlyList<ParameterDeclarationAst> parameters)
    {
        foreach (var parameter in parameters)
        {
            // Root-scoped parameters were bound eagerly, before subsequent parameter defaults were evaluated.
            if (IsRootScopedParameter(parameter.Name)) continue;
            var target = ResolveVariableAssignment(_frame, parameter.Name);
            target.Frame.Constraints[target.Name] = VariableConstraint.ForParameter(parameter);
        }
    }

    internal static bool IsRootScopedParameter(string name) =>
        name.StartsWith("global:", StringComparison.OrdinalIgnoreCase) || name.StartsWith("script:", StringComparison.OrdinalIgnoreCase);

    internal static string GetParameterVariableName(string name) => ParseVariablePath(name).Name;

    // ScriptParameterBinder replaces existing variable attributes; a newly created variable retains parameter attributes.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/scriptparameterbinder.cs#L101-L135
    internal void SetParameterVariable(ParameterDeclarationAst parameter, object? value, bool retainConstraint)
    {
        var target = ResolveVariableAssignment(_frame, parameter.Name);
        var (frame, name) = (target.Frame, target.Name);
        AssertWritableVariable(name);
        if (name.Equals("null", StringComparison.OrdinalIgnoreCase)) return;
        var existed = frame.Values.ContainsKey(name);
        if (!target.ReplacePrivate && frame.OptimizedTypes.TryGetValue(name, out var localType))
            value = ConvertOptimizedValue(localType, value);
        // Parameter binding replaces the variable's options too; only a private: parameter remains private.
        frame.PrivateNames.Remove(name);
        StoreVariable(target, value, forcePrivate: true);
        frame.Constraints.Remove(name);
        if (retainConstraint || !existed) frame.Constraints[name] = VariableConstraint.ForParameter(parameter);
    }

    internal void ClearParameterConstraints(IEnumerable<string> names)
    {
        foreach (var parameterName in names)
        {
            if (IsRootScopedParameter(parameterName)) continue;
            var target = ResolveVariableAssignment(_frame, parameterName);
            target.Frame.Constraints.Remove(target.Name);
        }
    }

    // Non-child callbacks back up the caller-local variable even when a parameter targets script/global scope.
    // Restoring that same variable retains its changed value but clears parameter attributes; absent locals remove the target.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/CompiledScriptBlock.cs#L1242-L1256
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/CompiledScriptBlock.cs#L1324-L1342
    internal IDisposable BackUpRootScopedCallbackParameter(string parameterName)
    {
        var target = ResolveVariableAssignment(_frame, parameterName);
        var local = GetAssignmentFrame(_frame, target.Name);
        var hadLocal = local.Values.ContainsKey(target.Name);
        return new ActionScope(() =>
        {
            if (hadLocal) local.Constraints.Remove(target.Name);
            else RemoveFrameVariable(target.Frame, target.Name);
        });
    }

    private void AssertWritableVariable(string name)
    {
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/QuestionMarkVariable.cs#L17-L39
        if (name == "?" || name.Equals("true", StringComparison.OrdinalIgnoreCase) || name.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            var canonical = name.ToLowerInvariant();
            throw CreateStatementError(PowerShellWasmExceptionTypes.SessionStateUnauthorized,
                $"Cannot overwrite variable {canonical} because it is read-only or constant.", "VariableNotWritable", targetObject: canonical);
        }
    }

    // FunctionLookupPath recognizes one scope prefix; other colon-containing names remain literal.
    // Declarations replace the function's private option, unlike ordinary assignment to an existing variable.
    // Browser sessions share one script/global root and do not expose provider or module function tables.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/SessionStateFunctionAPIs.cs#L498-L548
    internal void SetFunction(PowerShellWasmScriptFunction function)
    {
        var path = ParseFunctionPath(function.Name);
        if (path.Name.Length == 0) throw new InvalidOperationException("A scoped function declaration requires a name.");
        var frame = GetScopeFrame(path.Scope is null ? _frame : GetScopeStart(_frame, path.Scope));
        frame.Functions[path.Name] = function with { Name = path.Name };
        if (path.Scope?.Equals("private", StringComparison.OrdinalIgnoreCase) == true) frame.PrivateFunctionNames.Add(path.Name);
        else frame.PrivateFunctionNames.Remove(path.Name);
    }

    // Explicit qualifiers select one scope; unqualified lookup skips private ancestors and continues searching.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ScopedItemSearcher.cs#L204-L223
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ScopedItemSearcher.cs#L383-L418
    internal bool TryGetFunction(string name, out PowerShellWasmScriptFunction function)
    {
        var path = ParseFunctionPath(name);
        var start = path.Scope is null ? _frame : GetScopeStart(_frame, path.Scope);
        foreach (var frame in EnumerateScopeFrames(start, includeParents: path.Scope is null))
            if (IsVisibleFunction(frame, path.Name, _frame) && frame.Functions.TryGetValue(path.Name, out function!)) return true;
        function = null!;
        return false;
    }

    // Native discovery enumerates private ancestor functions even though invocation cannot resolve them.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/SessionStateFunctionAPIs.cs#L37-L62
    internal IEnumerable<string> GetFunctionNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var frame = _frame; frame is not null; frame = frame.Parent) names.UnionWith(frame.Functions.Keys);
        return names;
    }

    private static bool IsVisibleFunction(VariableFrame owner, string name, VariableFrame caller) =>
        !owner.PrivateFunctionNames.Contains(name) || ReferenceEquals(GetScopeFrame(owner), GetScopeFrame(caller));

    private static (string Name, string? Scope) ParseFunctionPath(string name)
    {
        var separator = name.IndexOf(':');
        if (separator < 0) return (name, null);
        var scope = name[..separator];
        return scope.Equals("local", StringComparison.OrdinalIgnoreCase) || scope.Equals("private", StringComparison.OrdinalIgnoreCase) ||
            scope.Equals("script", StringComparison.OrdinalIgnoreCase) || scope.Equals("global", StringComparison.OrdinalIgnoreCase)
            ? (name[(separator + 1)..], scope) : (name, null);
    }

    internal IDisposable WithScriptScope(IReadOnlyDictionary<string, object?> variables,
        PowerShellWasmVariableAnalysis.LocalSlots? optimizedTypes = null)
    {
        return PushVariableFrame(variables, isOverlay: false, optimizedTypes);
    }

    internal IDisposable WithTemporaryVariables(IReadOnlyDictionary<string, object?> variables)
    {
        return PushVariableFrame(variables, isOverlay: true);
    }

    // Compiler.AutomaticVarSaver captures the local iterator before evaluating the condition and restores it in finally.
    // The loop advances its own reference even when a script overwrites the visible variable.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L4917-L5041
    internal IDisposable SaveLoopIterator(string name)
    {
        var previous = GetRawVariable("local:" + name);
        return new ActionScope(() => AssignVariable(name, previous));
    }

    internal IDisposable WithPipelineItem(object? value)
    {
        return WithTemporaryVariables(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["_"] = value, ["PSItem"] = value
        });
    }

    // Catch saves/restores the current exception independently of pipeline activation and $_.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L5255-L5294
    internal IDisposable WithCaughtException(Exception error, string? selectedType = null)
    {
        var previous = _currentException;
        _currentException = error;
        error.Data.Remove(StatementErrorDataKey);
        var original = RecordException(error);
        var record = new Dictionary<string, object?>(original, StringComparer.OrdinalIgnoreCase);
        var identity = _errorExceptions.GetValue(original, _ => new(error, error, IsException: false));
        if (selectedType is not null && PowerShellWasmExceptionTypes.ReplacesCatchDescriptor(error) &&
            selectedType != PowerShellWasmExceptionTypes.DisplayType(error))
        {
            // Native typed catches can expose the inner exception while $Error retains its wrapper.
            // Bare rethrow uses _currentException; explicit throw of this record uses the selected inner identity.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ErrorPackage.cs#L1391-L1407
            var descriptor = GetCaughtDescriptor(error, selectedType);
            record["Exception"] = descriptor;
            if (record.TryGetValue("CategoryInfo", out var info) && info is Dictionary<string, object?> category)
                record["CategoryInfo"] = new Dictionary<string, object?>(category, StringComparer.OrdinalIgnoreCase)
                    { ["Reason"] = descriptor["TypeName"] };
            identity = _errorExceptions.GetValue(descriptor, _ => throw new InvalidOperationException("Missing exception identity."));
        }
        _errorExceptions.Add(record, identity with { Error = error, IsException = false });
        var variables = WithPipelineItem(record);
        return new ActionScope(() => { variables.Dispose(); _currentException = previous; });
    }

    internal Exception? CurrentException => _currentException;

    internal bool TryGetErrorException(object value, out Exception error)
    {
        error = null!;
        if (!_errorExceptions.TryGetValue(value, out var identity)) return false;
        error = identity.Error;
        if (identity.IsException || value is Dictionary<string, object?>)
        {
            // Throwing an exception constructs a new record/id; throwing an ErrorRecord preserves its id.
            // Both retain the same exception identity, including head-only history deduplication.
            var original = !identity.IsException && value is Dictionary<string, object?> caughtRecord
                ? caughtRecord : (Dictionary<string, object?>)error.Data[ErrorRecordDataKey]!;
            error = new InvalidOperationException(identity.Message ?? error.Message);
            var record = new Dictionary<string, object?>(original, StringComparer.OrdinalIgnoreCase);
            if (identity.IsException) record["FullyQualifiedErrorId"] = identity.ThrowId;
            if (identity.Descriptor is not null) record["Exception"] = identity.Descriptor;
            if (identity.SelectedType is { } selectedType)
            {
                PowerShellWasmExceptionTypes.ClassifyExplicitThrow(error, selectedType);
            }
            else if (PowerShellWasmExceptionTypes.TryGetDescriptorType(identity.Descriptor, out var exceptionType) &&
                (!identity.IsException || !PowerShellWasmExceptionTypes.IsAssignableFrom(PowerShellWasmExceptionTypes.Runtime, exceptionType)))
                PowerShellWasmExceptionTypes.ClassifyExplicitThrow(error, exceptionType);
            else PowerShellWasmExceptionTypes.CopyClassification(identity.Error, error);
            error.Data[ErrorRecordDataKey] = record;
            _errorExceptions.Add(record, identity with { Error = error, IsException = false, SelectedType = null });
        }
        return true;
    }

    // Throw accepts the original error/exception, or creates a RuntimeException for the converted value.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L2079-L2120
    internal Exception CreateRuntimeException(string message, string? errorId = null, Exception? inner = null, string? innerType = null)
    {
        var error = PowerShellWasmExceptionTypes.Create(PowerShellWasmExceptionTypes.Runtime, message, inner, innerType);
        CreateErrorRecord(error, "RuntimeException", errorId ?? message, "RuntimeException");
        return error;
    }

    public void WriteOutput(object? value)
    {
        if (PowerShellWasmOutput.IsNoOutput(PowerShellWasmPipelineValue.Unwrap(value))) return;
        WriteToPortSynchronously(_outputPort, value);
    }

    public ValueTask WriteOutputAsync(object? value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return PowerShellWasmOutput.IsNoOutput(PowerShellWasmPipelineValue.Unwrap(value))
            ? ValueTask.CompletedTask : WriteToPortAsync(_outputPort, value, cancellationToken);
    }

    internal async ValueTask WriteExpressionOutputAsync(object? value, CancellationToken cancellationToken)
    {
        foreach (var item in PowerShellWasmOutput.Enumerate(value)) await WriteOutputAsync(item, cancellationToken);
    }

    // Write-Host uses Information records tagged PSHOST: display bypasses SilentlyContinue, but Ignore and Stop still apply.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshCommandRuntime.cs#L740-L870
    // Browser-safe adaptation: emit an Information text record without native console colors or interactive host prompts.
    public void WriteHost(object? value)
    {
        var record = CreateHostRecord(value, out var preference);
        WriteOutput(record);
        ThrowForStoppingPreference(preference, "InformationPreference", record.Value);
    }

    public ValueTask WriteHostAsync(object? value, CancellationToken cancellationToken = default) =>
        WriteStreamCoreAsync("Information", value, cancellationToken, host: true);

    private PowerShellWasmStreamRecord CreateHostRecord(object? value, out string preference)
    {
        preference = GetPreferenceValue("InformationPreference", "SilentlyContinue");
        var message = Convert.ToString(PowerShellWasmOutput.AsNull(value), CultureInfo.InvariantCulture) ?? string.Empty;
        var visible = !preference.Equals("Ignore", StringComparison.OrdinalIgnoreCase);
        var diagnostic = PowerShellWasmDiagnosticRecord.Host(message);
        NotifyDiagnostic("Information", diagnostic);
        return new PowerShellWasmStreamRecord("Information", message, visible, diagnostic);
    }

    public void WriteStream(string streamName, object? value)
    {
        var record = CreateStreamRecord(streamName, value, out var preference);
        if (record is not null) WriteOutput(record);
        ThrowForStoppingPreference(preference, GetStreamPreferenceName(streamName), value);
    }

    public ValueTask WriteStreamAsync(string streamName, object? value, CancellationToken cancellationToken = default) =>
        WriteStreamCoreAsync(streamName, value, cancellationToken);

    // MshCommandRuntime.ActionPreferenceStopException identifies the emitting cmdlet after delivering its diagnostic.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshCommandRuntime.cs
    internal async ValueTask WriteStreamCoreAsync(string streamName, object? value, CancellationToken cancellationToken,
        string? command = null, bool host = false, string? stopMessage = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var record = host ? CreateHostRecord(value, out var preference) : CreateStreamRecord(streamName, value, out preference);
        if (record is not null) await WriteOutputAsync(record, cancellationToken);
        var preferenceName = GetStreamPreferenceName(streamName);
        if (command is not null && preference.Equals("Stop", StringComparison.OrdinalIgnoreCase))
        {
            var message = $"The running command stopped because the preference variable \"{preferenceName}\" or common parameter is set to Stop: {stopMessage ?? value?.ToString()}";
            var commandType = "Microsoft.PowerShell.Commands." + command.Replace("-", "", StringComparison.Ordinal) + "Command";
            throw CreateCmdletException(command, commandType, "ActionPreferenceStopException", "ActionPreferenceStop",
                "OperationStopped", message, stopScript: true);
        }
        ThrowForStoppingPreference(preference, preferenceName, value);
    }

    internal ValueTask WritePipelineBindingErrorAsync(string id, string type, string message, object? input, CancellationToken token,
        bool scriptParameter = false, Exception? sourceError = null) =>
        WriteStreamAsync("Error", new PipelineBindingError(id, type, message, input, scriptParameter, sourceError), token);

    // Write-Error reports invocation information from the calling script function, while its category activity remains Write-Error.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/Microsoft.PowerShell.Commands.Utility/commands/utility/Write.cs#L311-L362
    internal ValueTask WriteUserErrorAsync(string message, PowerShellWasmCommandContext context, CancellationToken token)
    {
        var category = context.Parameters.TryGetValue("Category", out var argument)
            ? PowerShellWasmCommonParameters.BindEnum<ErrorCategory>("Category", argument, "System.Management.Automation.ErrorCategory",
                ErrorCategoryNames, (bindingId, detail) => CreateCmdletException("Write-Error", "Microsoft.PowerShell.Commands.WriteErrorCommand",
                    "ParameterBindingException", bindingId, bindingId == "ParameterBindingFailed" ? "WriteError" : "InvalidArgument", detail))
            : ErrorCategory.NotSpecified;
        var id = context.GetString("ErrorId");
        if (string.IsNullOrEmpty(id)) id = PowerShellWasmExceptionTypes.WriteError;
        if (_frame.ScriptCommandName is { } caller) id += "," + caller;
        var error = PowerShellWasmExceptionTypes.Create(PowerShellWasmExceptionTypes.WriteError, message);
        var record = CreateErrorRecord(error, "WriteErrorException", id, message);
        var target = context.Parameters.GetValueOrDefault("TargetObject");
        var targetType = target is PowerShellWasmCustomObject ? "PSObject" : target is null ? ""
            : (PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(target) ?? target.GetType().Name).Split('.').Last();
        record["TargetObject"] = target;
        record["CategoryInfo"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Category"] = category.ToString(),
            ["Activity"] = CategoryDetail("CategoryActivity", "Write-Error"),
            ["Reason"] = CategoryDetail("CategoryReason", "WriteErrorException"),
            ["TargetName"] = CategoryDetail("CategoryTargetName", target is PowerShellWasmCustomObject custom
                ? custom.ToString(null, CultureInfo.InvariantCulture) : target?.ToString() ?? ""),
            ["TargetType"] = CategoryDetail("CategoryTargetType", targetType)
        };
        return WritePipelineBindingErrorAsync(id, "WriteErrorException", message, target, token, sourceError: error);

        string CategoryDetail(string name, string fallback) => context.GetString(name) is { Length: > 0 } text ? text : fallback;
    }

    private enum ErrorCategory
    {
        NotSpecified, OpenError, CloseError, DeviceError, DeadlockDetected, InvalidArgument, InvalidData, InvalidOperation,
        InvalidResult, InvalidType, MetadataError, NotImplemented, NotInstalled, ObjectNotFound, OperationStopped, OperationTimeout,
        SyntaxError, ParserError, PermissionDenied, ResourceBusy, ResourceExists, ResourceUnavailable, ReadError, WriteError,
        FromStdErr, SecurityError, ProtocolError, ConnectionError, AuthenticationError, LimitsExceeded, QuotaExceeded, NotEnabled
    }
    private static readonly string[] ErrorCategoryNames = Enum.GetNames<ErrorCategory>();

    internal ValueTask WriteCommandErrorAsync(string id, string type, string message, string category, string activity,
        object? target, CancellationToken token)
    {
        var error = PowerShellWasmExceptionTypes.Create("System.Management.Automation." + type, message);
        var record = CreateErrorRecord(error, type, id, message);
        record["TargetObject"] = target;
        record["CategoryInfo"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Category"] = category, ["Activity"] = activity, ["Reason"] = type,
            ["TargetName"] = PowerShellWasmAstExecutor.ToInvariantString(target),
            ["TargetType"] = target switch { null => "", string => "String", _ => "PSObject" }
        };
        return WritePipelineBindingErrorAsync(id, type, message, target, token, sourceError: error);
    }

    private sealed record PipelineBindingError(string Id, string Type, string Message, object? Input, bool ScriptParameter, Exception? SourceError)
    {
        public override string ToString() => Message;
    }

    private PowerShellWasmStreamRecord? CreateStreamRecord(string streamName, object? value, out string preference)
    {
        preference = "Continue";
        if (value is null) return null;
        var preferenceName = GetStreamPreferenceName(streamName);
        preference = preferenceName is null ? "Continue" : GetPreferenceValue(preferenceName, "Continue");
        var diagnostic = value as PowerShellWasmDiagnosticRecord;
        if (HasCommonStreamVariable(streamName))
        {
            diagnostic ??= streamName.Equals("Information", StringComparison.OrdinalIgnoreCase)
                ? PowerShellWasmDiagnosticRecord.Information(value, [])
                : PowerShellWasmDiagnosticRecord.MessageRecord("Warning", PowerShellWasmAstExecutor.ToInvariantString(value));
            NotifyDiagnostic(streamName, diagnostic);
        }
        if (preference.Equals("Ignore", StringComparison.OrdinalIgnoreCase))
        {
            if (streamName.Equals("Error", StringComparison.OrdinalIgnoreCase))
            {
                MarkPipelineFailed();
            }
            return HasCommonStreamVariable(streamName) ? new PowerShellWasmStreamRecord(streamName, value, IsVisible: false) : null;
        }

        // Write-Information delivers the record to captures and merged pipelines before stopping, without a host write.
        if (streamName == "Information" && preference.Equals("Stop", StringComparison.OrdinalIgnoreCase))
            return new(streamName, value, IsVisible: false,
                diagnostic ?? PowerShellWasmDiagnosticRecord.Information(value, []), MergeWhenSilent: true);

        if (preference.Equals("SilentlyContinue", StringComparison.OrdinalIgnoreCase))
        {
            if (streamName.Equals("Error", StringComparison.OrdinalIgnoreCase))
            {
                RecordError(value);
            }

            // Information records are delivered to an explicitly redirected pipe even under SilentlyContinue.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshCommandRuntime.cs#L748-L769
            if (streamName == "Information")
                return new(streamName, value, IsVisible: false,
                    diagnostic ?? PowerShellWasmDiagnosticRecord.Information(value, []), MergeWhenSilent: true);
            return HasCommonStreamVariable(streamName) ? new PowerShellWasmStreamRecord(streamName, value, IsVisible: false) : null;
        }

        if (streamName.Equals("Error", StringComparison.OrdinalIgnoreCase))
        {
            var errorRecord = RecordError(value);
            diagnostic = errorRecord;
            if (IsStoppingPreference(preference))
            {
                // A caught ActionPreferenceStop exposes the original error once, without writing it to the error pipe.
                // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshCommandRuntime.cs#L2892-L2918
                var error = CreateStoppingPreferenceException(preference, preferenceName, value);
                error.Data[ErrorRecordDataKey] = errorRecord;
                if (_errorExceptions.TryGetValue(errorRecord, out var original))
                    PowerShellWasmExceptionTypes.ClassifyPreferenceStop(error, original.Error);
                throw error;
            }
        }

        return new PowerShellWasmStreamRecord(streamName, value is PipelineBindingError binding ? binding.Message : value,
            Diagnostic: diagnostic);
    }

    private static void ThrowForStoppingPreference(string preference, string? preferenceName, object? value)
    {
        if (IsStoppingPreference(preference))
        {
            throw CreateStoppingPreferenceException(preference, preferenceName, value);
        }
    }

    private static InvalidOperationException CreateStoppingPreferenceException(string preference, string? preferenceName, object? value)
    {
        var message = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        var error = new InvalidOperationException(
            $"The running command stopped because the preference variable \"{preferenceName}\" is set to {preference}: {message}");
        PowerShellWasmExceptionTypes.ClassifyPreferenceStop(error);
        return error;
    }

    // $? belongs to the execution context, not to a function's variable frame.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ExecutionContext.cs#L958
    internal void SetLastCommandSucceeded(bool succeeded) => _lastCommandSucceeded = succeeded;

    // A cmdlet error fails its owning pipeline even when display/history are suppressed with Ignore.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshCommandRuntime.cs#L2863-L2876
    private void MarkPipelineFailed()
    {
        if (_pipelineStatus is not null) _pipelineStatus.Failed = true;
        else SetLastCommandSucceeded(false);
    }

    internal string OutputFieldSeparator =>
        GetPreferenceValue("OFS", " ");

    private const string StatementErrorDataKey = "PSWasm.StatementError";

    internal static void QualifyVariableCommandError(Exception error, string command)
    {
        if (error.Data[ErrorRecordDataKey] is IDictionary<string, object?> record &&
            record.TryGetValue("FullyQualifiedErrorId", out var id) && id is "ValidateSetFailure" or "RuntimeException" &&
            PowerShellWasmExceptionTypes.DisplayType(error) is "System.Management.Automation.ValidationMetadataException"
                or "System.Management.Automation.ArgumentTransformationMetadataException")
            record["FullyQualifiedErrorId"] = $"{id},Microsoft.PowerShell.Commands.{command}";
    }

    // CheckActionPreference sets error history and $? before applying the preference at the statement boundary.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L1704-L1799
    internal InvalidOperationException CreateStatementError(string typeName, string message, string errorId,
        Exception? inner = null, string? innerType = null, object? targetObject = null, bool exposeInner = false)
    {
        var error = PowerShellWasmExceptionTypes.Create(typeName, message, inner, innerType, exposeInner);
        var displayedType = PowerShellWasmExceptionTypes.DisplayType(error);
        var shortName = displayedType[(displayedType.LastIndexOf('.') + 1)..];
        var throwId = PowerShellWasmExceptionTypes.IsAssignableFrom(PowerShellWasmExceptionTypes.Runtime, displayedType) ? errorId : message;
        var record = CreateErrorRecord(error, shortName, errorId, throwId);
        if (targetObject is not null) record["TargetObject"] = targetObject;
        error.Data[StatementErrorDataKey] = true;
        return error;
    }

    private Dictionary<string, object?> GetCaughtDescriptor(Exception error, string type, string? message = null)
    {
        var descriptors = _caughtDescriptors.GetOrCreateValue(error);
        if (descriptors.TryGetValue(type, out var existing)) return existing;
        var text = message ?? error.InnerException?.Message ?? error.Message;
        var descriptor = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            { ["Message"] = text, ["TypeName"] = type.Split('.').Last() };
        descriptors.Add(type, descriptor);
        PowerShellWasmExceptionTypes.RegisterDescriptor(descriptor, type);
        _errorExceptions.Add(descriptor, new(error, descriptor, IsException: true, ThrowId: text,
            SelectedType: type, Descriptor: descriptor, Message: text));
        return descriptor;
    }

    internal InvalidOperationException CreateCmdletException(string command, string commandType, string type, string id,
        string category, string message, Exception? inner = null, string? innerType = null, bool stopScript = false)
    {
        var qualifiedId = id + "," + commandType;
        var fullType = type.Contains('.') ? type : "System.Management.Automation." + type;
        type = fullType.Split('.').Last();
        var error = PowerShellWasmExceptionTypes.Create(fullType, message, inner, innerType);
        var record = CreateErrorRecord(error, type, qualifiedId, qualifiedId);
        record["CategoryInfo"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Category"] = category, ["Activity"] = command, ["Reason"] = type, ["TargetName"] = "", ["TargetType"] = ""
        };
        if (innerType is not null)
            ((Dictionary<string, object?>)record["Exception"]!)["InnerException"] = GetCaughtDescriptor(error, innerType);
        if (!stopScript) error.Data[StatementErrorDataKey] = true;
        return error;
    }

    // ParameterBinderBase wraps the validator exception. The original remains available to a typed catch,
    // and pipeline binding supplies the input record as TargetObject.
    // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/System.Management.Automation/engine/ParameterBinderBase.cs
    internal InvalidOperationException CreateValidationBindingError(string? command, string message, Exception cause, object? target)
    {
        var id = command is null or "&" ? "ParameterArgumentValidationError" : "ParameterArgumentValidationError," + command;
        var causeType = PowerShellWasmExceptionTypes.ValidationCauseType(cause);
        var error = CreateStatementError("System.Management.Automation.ParameterBindingValidationException", message, id,
            cause, causeType, target);
        var record = (PowerShellWasmDiagnosticRecord)error.Data[ErrorRecordDataKey]!;
        var descriptor = (Dictionary<string, object?>)record["Exception"]!;
        descriptor["InnerException"] = GetCaughtDescriptor(error, causeType);
        record["CategoryInfo"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Category"] = "InvalidData", ["Reason"] = "ParameterBindingValidationException", ["Activity"] = command ?? "",
            ["TargetName"] = PowerShellWasmAstExecutor.ToInvariantString(target),
            ["TargetType"] = target is null ? "" : PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(target)?.Split('.').Last()
        };
        return error;
    }

    internal async ValueTask<bool> TryReportStatementErrorAsync(Exception error, bool inTry, CancellationToken token)
    {
        if (inTry || !error.Data.Contains(StatementErrorDataKey)) return false;
        error.Data.Remove(StatementErrorDataKey);
        var preference = GetPreferenceValue("ErrorActionPreference", "Continue");
        if (IsStoppingPreference(preference)) return false;
        if (!preference.Equals("Ignore", StringComparison.OrdinalIgnoreCase) &&
            !preference.Equals("SilentlyContinue", StringComparison.OrdinalIgnoreCase))
            await WriteOutputAsync(new PowerShellWasmStreamRecord("Error", error.Message,
                Diagnostic: (PowerShellWasmDiagnosticRecord)error.Data[ErrorRecordDataKey]!), token);
        return true;
    }

    internal Dictionary<string, object?> RecordException(Exception error)
    {
        var record = error.Data[ErrorRecordDataKey] as Dictionary<string, object?> ??
            CreateErrorRecord(error, PowerShellWasmExceptionTypes.DisplayType(error).Split('.').Last(),
                error.GetType().FullName ?? error.GetType().Name);
        // Only the latest error is deduplicated. An older error rethrown after another error returns to the head.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ExecutionContext.cs#L833-L857
        if (_errors.Count > 0 && _errors[0] is Dictionary<string, object?> head &&
            (ReferenceEquals(head, record) || _errorExceptions.TryGetValue(head, out var headIdentity) &&
                _errorExceptions.TryGetValue(record, out var recordIdentity) &&
                ReferenceEquals(headIdentity.ExceptionIdentity, recordIdentity.ExceptionIdentity))) return record;
        PushErrorRecord(record, error.ToString());
        return record;
    }

    internal IDisposable CaptureOutput(List<object?> output, bool captureStreams = true)
    {
        var previous = _outputPort;
        _outputPort = new OutputPort(previous, output, captureStreams, null);
        return new OutputScope(this, previous);
    }

    internal async ValueTask WriteCapturedOutputAsync(IEnumerable<object?> output, CancellationToken cancellationToken)
    {
        foreach (var item in output)
        {
            await WriteOutputAsync(item, cancellationToken);
        }
    }

    internal IDisposable RouteOutput(Func<object?, CancellationToken, ValueTask> route)
    {
        var previous = _outputPort;
        _outputPort = new OutputPort(previous, null, true, route);
        return new OutputScope(this, previous);
    }

    internal OutputPort? CurrentOutputPort => _outputPort;

    internal ValueTask WriteToPortAsync(OutputPort? port, object? value, CancellationToken cancellationToken)
    {
        for (; port is not null; port = port.Parent)
        {
            if (port.Output is not null)
            {
                if (!port.CaptureStreams && IsStreamRecord(value)) continue;
                port.Output.Add(value);
                return ValueTask.CompletedTask;
            }
            if (port.Route is not null) return port.Route(value, cancellationToken);
        }
        _output.Add(value);
        return ValueTask.CompletedTask;
    }

    private void WriteToPortSynchronously(OutputPort? port, object? value)
    {
        for (; port is not null; port = port.Parent)
        {
            if (port.Output is not null)
            {
                if (!port.CaptureStreams && IsStreamRecord(value)) continue;
                port.Output.Add(value);
                return;
            }
            if (port.Route is not null)
                throw new InvalidOperationException("Incremental pipeline producers must await WriteOutputAsync; synchronous commands use the buffered adapter.");
        }
        _output.Add(value);
    }

    internal static bool IsStreamRecord(object? value) => PowerShellWasmPipelineValue.Unwrap(value) is PowerShellWasmStreamRecord;

    internal static bool TryMergeStream(object? value, MergedStreams streams, out object? success, out bool information)
    {
        success = null;
        information = false;
        if (streams == MergedStreams.None || PowerShellWasmPipelineValue.Unwrap(value) is not PowerShellWasmStreamRecord record ||
            !(record.IsVisible || record.MergeWhenSilent)) return false;
        var stream = GetRedirectableStream(record);
        if ((streams & stream) == 0) return false;
        information = stream == MergedStreams.Information;
        var message = Convert.ToString(record.Value, CultureInfo.InvariantCulture) ?? string.Empty;
        var diagnostic = record.Diagnostic ?? (information ? PowerShellWasmDiagnosticRecord.Information(record.Value, [])
            : PowerShellWasmDiagnosticRecord.MessageRecord(record.StreamName, message));
        success = PowerShellWasmPipelineValue.Wrap(diagnostic, PowerShellWasmPipelineValue.GetVariables(value));
        return true;
    }

    internal static bool IsStreamSuppressed(object? value, MergedStreams streams)
    {
        if (streams == MergedStreams.None) return false;
        var stream = PowerShellWasmPipelineValue.Unwrap(value) is PowerShellWasmStreamRecord record
            ? GetRedirectableStream(record) : MergedStreams.Success;
        return (streams & stream) != 0;
    }

    private static MergedStreams GetRedirectableStream(PowerShellWasmStreamRecord record) => record.StreamName switch
    {
        "Error" => MergedStreams.Error, "Warning" => MergedStreams.Warning, "Verbose" => MergedStreams.Verbose,
        "Debug" => MergedStreams.Debug, "Information" => MergedStreams.Information, _ => MergedStreams.None
    };

    internal IReadOnlyList<object?> GetCapturedOutput(IEnumerable<object?> output) =>
        output.Select(PowerShellWasmPipelineValue.Unwrap)
            .Where(static item => item is not PowerShellWasmStreamRecord && !PowerShellWasmOutput.IsNoOutput(item))
            .ToArray();

    private void InitializeAutomaticVariables()
    {
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        var version = typeof(PowerShellWasmRuntime).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        _variables["?"] = true;
        _variables["args"] = Array.Empty<object?>();
        _variables["ConfirmPreference"] = "High";
        _variables["DebugPreference"] = "SilentlyContinue";
        _variables["EnabledExperimentalFeatures"] = Array.Empty<object?>();
        _variables["Error"] = Array.Empty<object?>();
        _variables["ErrorActionPreference"] = "Continue";
        _variables["ErrorView"] = "ConciseView";
        _variables["FormatEnumerationLimit"] = 4;
        _variables["HOME"] = "browser:/home";
        _variables["Host"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = "PSWasm Browser Host",
            ["Version"] = version,
            ["CurrentCulture"] = culture.Name,
            ["CurrentUICulture"] = uiCulture.Name
        };
        _variables["InformationPreference"] = "SilentlyContinue";
        _variables["input"] = Array.Empty<object?>();
        _variables["IsCoreCLR"] = true;
        _variables["IsLinux"] = false;
        _variables["IsMacOS"] = false;
        _variables["IsWindows"] = false;
        _variables["Matches"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        _variables["NestedPromptLevel"] = 0;
        _variables["OFS"] = " ";
        _variables["OutputEncoding"] = "utf-8";
        _variables["ProgressPreference"] = "Continue";
        _variables["PSBoundParameters"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        _variables["PSCommandPath"] = string.Empty;
        _variables["PSCulture"] = culture.Name;
        _variables["PSDefaultParameterValues"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        _variables["PSDebugContext"] = null;
        _variables["PSEdition"] = "Core";
        _variables["PSHOME"] = "browser:/pswasm";
        _variables["PSScriptRoot"] = string.Empty;
        _variables["PSUICulture"] = uiCulture.Name;
        _variables["PSVersionTable"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["PSVersion"] = "7.5.0",
            ["PSEdition"] = "Core",
            ["GitCommitId"] = "PSWasm",
            ["OS"] = "Browser",
            ["Platform"] = "Browser",
            ["PSCompatibleVersions"] = new object?[] { "7.5" },
            ["PSWasmVersion"] = version
        };
        _variables["PWD"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Path"] = "browser:/",
            ["Provider"] = "Browser"
        };
        _variables["ShellId"] = "PSWasm";
        _variables["StackTrace"] = null;
        _variables["VerbosePreference"] = "SilentlyContinue";
        _variables["WarningPreference"] = "Continue";
        _variables["WhatIfPreference"] = false;
    }

    private string GetPreferenceValue(string name, string fallback) =>
        Convert.ToString(GetVariable(name), CultureInfo.InvariantCulture) ?? fallback;

    private static bool IsStoppingPreference(string preference) =>
        preference.Equals("Stop", StringComparison.OrdinalIgnoreCase) ||
        preference.Equals("Break", StringComparison.OrdinalIgnoreCase) ||
        preference.Equals("Inquire", StringComparison.OrdinalIgnoreCase) ||
        preference.Equals("Suspend", StringComparison.OrdinalIgnoreCase);

    // WarningVariable/InformationVariable collect records even when the corresponding display is suppressed.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshCommandRuntime.cs#L716-L725
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshCommandRuntime.cs#L860-L870
    private static bool HasCommonStreamVariable(string streamName) =>
        streamName.Equals("Warning", StringComparison.OrdinalIgnoreCase) ||
        streamName.Equals("Information", StringComparison.OrdinalIgnoreCase);

    private static string? GetStreamPreferenceName(string streamName) =>
        streamName.ToLowerInvariant() switch
        {
            "debug" => "DebugPreference",
            "error" => "ErrorActionPreference",
            "information" => "InformationPreference",
            "progress" => "ProgressPreference",
            "verbose" => "VerbosePreference",
            "warning" => "WarningPreference",
            _ => null
        };

    private PowerShellWasmDiagnosticRecord RecordError(object? value)
    {
        MarkPipelineFailed();
        var message = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        var binding = value as PipelineBindingError;
        if (binding?.SourceError?.Data[ErrorRecordDataKey] is PowerShellWasmDiagnosticRecord boundRecord)
        {
            PushErrorRecord(boundRecord, null, binding.ScriptParameter);
            return boundRecord;
        }
        var error = PowerShellWasmExceptionTypes.Create(binding is null ? PowerShellWasmExceptionTypes.WriteError
            : "System.Management.Automation." + binding.Type, message);
        var record = CreateErrorRecord(error, binding?.Type ?? "WriteErrorException", binding?.Id ?? "PSWasm.WriteError", message);
        if (binding is not null) record["TargetObject"] = binding.Input;
        PushErrorRecord(record, null, binding?.ScriptParameter == true);
        return record;
    }

    private void PushErrorRecord(Dictionary<string, object?> record, string? stackTrace, bool skipCurrentObserver = false)
    {
        _errors.Insert(0, record);
        SetVariable("StackTrace", stackTrace);
        NotifyDiagnostic("Error", record, skipCurrentObserver);
    }

    // Behavioral guidance: ErrorRecord.Exception.Message in PowerShell's ErrorPackage.cs.
    // https://github.com/PowerShell/PowerShell/blob/v7.5.2/src/System.Management.Automation/engine/ErrorPackage.cs
    // Expose a small data descriptor, not a reflected CLR exception; retain Message for existing browser consumers.
    private PowerShellWasmDiagnosticRecord CreateErrorRecord(Exception error, string exception, string fullyQualifiedErrorId,
        string? exceptionThrowId = null)
    {
        var descriptor = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Message"] = error.Message, ["TypeName"] = exception
        };
        PowerShellWasmExceptionTypes.RegisterDescriptor(descriptor, PowerShellWasmExceptionTypes.DisplayType(error));
        var record = new PowerShellWasmDiagnosticRecord("ErrorRecord", error.Message)
        {
            ["Message"] = error.Message,
            ["Exception"] = descriptor,
            ["FullyQualifiedErrorId"] = fullyQualifiedErrorId
        };
        error.Data[ErrorRecordDataKey] = record;
        // Identity is private metadata: user-created lookalike dictionaries cannot impersonate exceptions.
        _errorExceptions.Add(record, new(error, error, IsException: false, Descriptor: descriptor, Message: error.Message));
        _errorExceptions.Add(descriptor, new(error, error, IsException: true, exceptionThrowId ?? error.Message,
            Descriptor: descriptor, Message: error.Message));
        return record;
    }

    private sealed record ErrorIdentity(Exception Error, object ExceptionIdentity, bool IsException, string? ThrowId = null,
        string? SelectedType = null, object? Descriptor = null, string? Message = null);

    private static Dictionary<string, object?> CreateDomSessionRecord(int id, string name, string target) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Id"] = id,
            ["Name"] = name,
            ["Target"] = target,
            ["State"] = "Opened",
            ["SessionType"] = "Dom"
        };

    private static Dictionary<string, object?> CloneDomSession(Dictionary<string, object?> session) =>
        new(session, StringComparer.OrdinalIgnoreCase);

    // A suspended producer retains its frames and output port while a downstream command resumes its caller.
    // Behavioral guidance: PowerShell's Pipe and command processor lifecycle; this adaptation is awaited and single-threaded.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/Pipe.cs
    internal Activation CaptureActivation() => new(_frame, _outputPort, _diagnosticObserver, _scriptCallerFrame, _pipelineStatus);

    internal VariableFrame CurrentFrame => _frame;

    internal IDisposable EnterFrame(VariableFrame frame)
    {
        var previous = _frame;
        _frame = frame;
        return new ActionScope(() => _frame = previous);
    }

    internal IDisposable Activate(Activation activation)
    {
        var previous = CaptureActivation();
        _frame = activation.Frame;
        _outputPort = activation.Output;
        _diagnosticObserver = activation.Diagnostics;
        _scriptCallerFrame = activation.ScriptCallerFrame;
        _pipelineStatus = activation.Status;
        return new ActionScope(() =>
        {
            _frame = previous.Frame;
            _outputPort = previous.Output;
            _diagnosticObserver = previous.Diagnostics;
            _scriptCallerFrame = previous.ScriptCallerFrame;
            _pipelineStatus = previous.Status;
        });
    }

    internal IDisposable WithScriptCaller(Activation caller)
    {
        var previous = _scriptCallerFrame;
        _scriptCallerFrame = caller.Frame;
        return new ActionScope(() => _scriptCallerFrame = previous);
    }

    internal IDisposable EnterScriptCaller()
    {
        var previous = _frame;
        _frame = _scriptCallerFrame ?? _frame;
        return new ActionScope(() => _frame = previous);
    }

    internal IDisposable ObserveDiagnostics(Action<string, object?> observe)
    {
        var previous = _diagnosticObserver;
        _diagnosticObserver = new DiagnosticObserver(previous, observe);
        return new ActionScope(() => _diagnosticObserver = previous);
    }

    private void NotifyDiagnostic(string stream, object? value, bool skipCurrentObserver = false)
    {
        // Script parameter binding reports a rejected input record to the caller before entering process.
        for (var observer = skipCurrentObserver ? _diagnosticObserver?.Parent : _diagnosticObserver; observer is not null; observer = observer.Parent)
            observer.Observe(stream, value);
    }

    internal ValueTask<object?> SetCaptureVariableAsync(Activation caller, string name, System.Collections.IList values, CancellationToken token) =>
        SetFrameVariableAsync(caller.Frame, name, values, token: token);

    // PipelineVariable installs a new PSVariable. Existing dynamic slots lose their attributes and end
    // empty, whereas newly introduced slots are removed, revealing any variable in the parent scope.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshCommandRuntime.cs#L968-L1015
    internal PipelineVariable OpenPipelineVariable(Activation caller, string name)
    {
        var target = ResolveVariableAssignment(caller.Frame, name);
        var existed = !target.ReplacePrivate && target.Frame.Values.ContainsKey(target.Name);
        SetNewVariable(name, null, null);
        var variable = new PipelineVariable(this, target.Frame, target.Name, existed);
        _pipelineVariables.Add(variable);
        return variable;
    }

    // Pipe keeps the PSVariable itself. Removing its name and creating a replacement during the pipeline
    // detaches the old slot. Later output updates that detached PSVariable without touching the replacement.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/Pipe.cs#L258-L287
    internal sealed class PipelineVariable(PowerShellWasmExecutionContext context, VariableFrame frame, string name, bool existed)
        : IAsyncDisposable
    {
        private bool _attached = true;

        internal void Detach(VariableFrame owner, string removed)
        {
            if (ReferenceEquals(frame, owner) && name.Equals(removed, StringComparison.OrdinalIgnoreCase)) _attached = false;
        }

        internal async ValueTask WriteAsync(object? value, CancellationToken token)
        {
            if (_attached) await context.SetFrameVariableAsync(frame, name, value, token: token);
        }

        public async ValueTask DisposeAsync()
        {
            context._pipelineVariables.Remove(this);
            try { await WriteAsync(null, CancellationToken.None); }
            catch (Exception error) when (error is InvalidOperationException or FormatException or InvalidCastException)
            {
                // Teardown silently leaves a slot whose newly installed constraints reject the null reset.
                return;
            }
            if (!existed) context.RemoveFrameVariable(frame, name);
        }
    }

    private IDisposable PushVariableFrame(IReadOnlyDictionary<string, object?> variables, bool isOverlay,
        PowerShellWasmVariableAnalysis.LocalSlots? optimizedTypes = null)
    {
        var previous = _frame;
        _frame = new VariableFrame(previous, isOverlay, optimizedTypes);
        foreach (var item in variables)
        {
            var path = ParseVariablePath(item.Key);
            _frame.Values[path.Name] = item.Value;
            if (path.Scope?.Equals("private", StringComparison.OrdinalIgnoreCase) == true) _frame.PrivateNames.Add(path.Name);
        }
        return new ActionScope(() => _frame = previous);
    }

    private static VariableFrame GetScopeFrame(VariableFrame frame)
    {
        while (frame.IsOverlay && frame.Parent is not null) frame = frame.Parent;
        return frame;
    }

    private static VariableFrame GetAssignmentFrame(VariableFrame frame, string name)
    {
        while (frame.IsOverlay && !frame.Values.ContainsKey(name) && frame.Parent is not null) frame = frame.Parent;
        return frame;
    }

    private static IEnumerable<VariableFrame> EnumerateScopeFrames(VariableFrame start, bool includeParents)
    {
        for (var frame = start; frame is not null; frame = frame.Parent)
        {
            yield return frame;
            if (!includeParents && !frame.IsOverlay) yield break;
        }
    }

    private static bool IsVisibleVariable(VariableFrame owner, string name, VariableFrame caller) =>
        !owner.PrivateNames.Contains(name) || ReferenceEquals(GetScopeFrame(owner), GetScopeFrame(caller));

    private static VariableFrame GetScopeStart(VariableFrame start, string scope)
    {
        if (scope.Equals("local", StringComparison.OrdinalIgnoreCase) || scope.Equals("private", StringComparison.OrdinalIgnoreCase))
            return start;
        if (scope.Equals("global", StringComparison.OrdinalIgnoreCase) || scope.Equals("script", StringComparison.OrdinalIgnoreCase))
        {
            while (GetScopeFrame(start).Parent is { } parent) start = parent;
            return start;
        }
        if (!int.TryParse(scope, NumberStyles.Integer, CultureInfo.InvariantCulture, out var depth) || depth < 0)
            throw new InvalidOperationException($"Scope '{scope}' must be Global, Local, Script, Private, or a non-negative scope number.");
        while (depth-- > 0)
            start = GetScopeFrame(start).Parent ?? throw new InvalidOperationException($"Scope number '{scope}' exceeds the active scope depth.");
        return start;
    }

    private static (string Name, string? Scope) ParseVariablePath(string name)
    {
        var separator = name.IndexOf(':');
        if (separator < 0) return (UnaliasVariableName(name), null);
        var scope = name[..separator];
        if (scope.Equals("local", StringComparison.OrdinalIgnoreCase) || scope.Equals("private", StringComparison.OrdinalIgnoreCase) ||
            scope.Equals("script", StringComparison.OrdinalIgnoreCase) || scope.Equals("global", StringComparison.OrdinalIgnoreCase))
            return (UnaliasVariableName(name[(separator + 1)..]), scope);
        throw new InvalidOperationException($"Variable namespace '{scope}:' is not available in this browser-safe runtime.");
    }

    private static VariableAssignment ResolveVariableAssignment(VariableFrame caller, string name, string? scope = null)
    {
        // An explicit cmdlet -Scope makes Name literal. A language qualifier can replace an inaccessible private slot.
        var path = scope is null ? ParseVariablePath(name) : (Name: UnaliasVariableName(name), Scope: (string?)scope);
        var start = path.Scope is null ? caller : GetScopeStart(caller, path.Scope);
        var frame = GetAssignmentFrame(start, path.Name);
        return new(frame, path.Name, path.Scope?.Equals("private", StringComparison.OrdinalIgnoreCase) == true,
            scope is null && !IsVisibleVariable(frame, path.Name, caller));
    }

    private static void StoreVariable(VariableAssignment target, object? value, bool forcePrivate = false)
    {
        var (frame, name, makePrivate, replacePrivate) = target;
        var isNew = replacePrivate || !frame.Values.ContainsKey(name);
        if (replacePrivate)
        {
            frame.Constraints.Remove(name);
            frame.PrivateNames.Remove(name);
        }
        frame.Values[name] = value;
        if (makePrivate && (isNew || forcePrivate)) frame.PrivateNames.Add(name);
    }

    private sealed record VariableAssignment(VariableFrame Frame, string Name, bool MakePrivate, bool ReplacePrivate);

    // $_ and $PSItem are names for the same slot, including parameter frames and variable cmdlets.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/MutableTuple.cs#L80-L135
    private static string UnaliasVariableName(string name) =>
        name.Equals("PSItem", StringComparison.OrdinalIgnoreCase) ? "_" : name;

    private object? SetFrameVariable(VariableFrame frame, string name, object? value, string? scope = null, bool commandWrite = false)
        => SetFrameVariableAsync(frame, name, value, scope, commandWrite).GetAwaiter().GetResult();

    private async ValueTask<object?> SetFrameVariableAsync(VariableFrame frame, string name, object? value, string? scope = null,
        bool commandWrite = false, CancellationToken? token = null)
    {
        var target = ResolveVariableAssignment(frame, name, scope);
        (frame, name) = (target.Frame, target.Name);
        AssertWritableVariable(name);
        if (name.Equals("null", StringComparison.OrdinalIgnoreCase)) return value;
        if (!target.ReplacePrivate && frame.OptimizedTypes.TryGetValue(name, out var localType))
        {
            value = ConvertOptimizedValue(localType, value);
            StoreVariable(target, value, commandWrite && scope is null);
            return value;
        }
        var originalValue = value;
        if (!target.ReplacePrivate && frame.Constraints.TryGetValue(name, out var constraint))
            value = await constraint.ConvertAsync(value, this, name, token);
        StoreVariable(target, value, commandWrite && scope is null);
        return originalValue;
    }

    private static bool IsVisibleOutput(object? value) =>
        PowerShellWasmPipelineValue.Unwrap(value) is not PowerShellWasmStreamRecord { IsVisible: false } &&
        !PowerShellWasmOutput.IsNoOutput(PowerShellWasmPipelineValue.Unwrap(value));

    private static PowerShellWasmOutputRecord FormatRecord(object? value) =>
        PowerShellWasmPipelineValue.Unwrap(value) switch
        {
            PowerShellWasmStreamRecord stream => new(stream.StreamName, FormatOutput(stream.Value)),
            _ => new("Output", FormatOutput(value))
        };

    private static string FormatRecordLine(PowerShellWasmOutputRecord record) =>
        record.Stream.Equals("Output", StringComparison.OrdinalIgnoreCase)
            ? record.Text
            : $"[{record.Stream}] {record.Text}";

    private static string FormatOutput(object? value) =>
        value switch
        {
            PowerShellWasmNoteProperties view => FormatOutput(view.Value),
            null => string.Empty,
            PowerShellWasmPipelineValue pipelineValue => FormatOutput(pipelineValue.Value),
            PowerShellWasmStreamRecord stream => FormatOutput(stream.Value),
            PowerShellWasmDiagnosticRecord diagnostic => diagnostic.ToString(),
            // Native default numeric display uses the same precision as language string conversion.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/LanguagePrimitives.cs#L309-L310
            double number => number.ToString("G15", CultureInfo.InvariantCulture),
            float number => number.ToString("G7", CultureInfo.InvariantCulture),
            System.Numerics.BigInteger number => number.ToString(CultureInfo.InvariantCulture),
            System.Collections.Hashtable hashtable => FormatHashtable(hashtable),
            System.Collections.Specialized.OrderedDictionary ordered => FormatHashtable(ordered),
            System.Collections.DictionaryEntry entry => FormatHashtableRows([(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty, FormatOutput(entry.Value))]),
            PowerShellWasmCustomObject customObject => FormatHashtable((IReadOnlyDictionary<string, object?>)customObject),
            Dictionary<string, object?> hashtable => "@{" + string.Join("; ", hashtable.Select(static item => $"{item.Key}={FormatOutput(item.Value)}")) + "}",
            object?[] array => string.Join(Environment.NewLine, array.Select(FormatOutput)),
            _ => value.ToString() ?? string.Empty
        };

    private static string FormatHashtable(IReadOnlyDictionary<string, object?> hashtable) =>
        FormatHashtableRows(hashtable.Select(static item => (Name: item.Key, Value: FormatOutput(item.Value))).ToArray());

    private static string FormatHashtable(System.Collections.IDictionary hashtable) =>
        FormatHashtableRows(hashtable.Cast<System.Collections.DictionaryEntry>()
            .Select(static item => (Name: Convert.ToString(item.Key, CultureInfo.InvariantCulture) ?? string.Empty, Value: FormatOutput(item.Value)))
            .ToArray());

    private static string FormatHashtableRows((string Name, string Value)[] rows)
    {
        if (rows.Length == 0)
        {
            return string.Empty;
        }

        var nameWidth = Math.Max("Name".Length, rows.Max(static row => row.Name.Length));
        var valueWidth = Math.Max("Value".Length, rows.Max(static row => row.Value.Length));

        var lines = new List<string>
        {
            JoinHashtableCells("Name", "Value", nameWidth, valueWidth),
            JoinHashtableCells("----", "-----", nameWidth, valueWidth)
        };
        lines.AddRange(rows.Select(row => JoinHashtableCells(row.Name, row.Value, nameWidth, valueWidth)));
        return string.Join(Environment.NewLine, lines);
    }

    private static string JoinHashtableCells(string name, string value, int nameWidth, int valueWidth) =>
        $"{name.PadRight(nameWidth)}  {value.PadRight(valueWidth)}".TrimEnd();

    private sealed record PowerShellWasmStreamRecord(string StreamName, object? Value, bool IsVisible = true,
        PowerShellWasmDiagnosticRecord? Diagnostic = null, bool MergeWhenSilent = false);

    internal sealed class VariableFrame(VariableFrame? parent, bool isOverlay, PowerShellWasmVariableAnalysis.LocalSlots? optimizedTypes = null)
    {
        internal VariableFrame? Parent { get; } = parent;
        internal string? ScriptCommandName { get; set; } = parent?.ScriptCommandName;
        internal bool IsOverlay { get; } = isOverlay;
        internal Dictionary<string, object?> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, VariableConstraint> Constraints { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal PowerShellWasmVariableAnalysis.LocalSlots OptimizedTypes { get; } = optimizedTypes ?? EmptySlots;
        private static readonly PowerShellWasmVariableAnalysis.LocalSlots EmptySlots = new();
        internal HashSet<string> PrivateNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, PowerShellWasmScriptFunction> Functions { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal HashSet<string> PrivateFunctionNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private object? TransformVariableValue(string typeName, object? value)
    {
        try
        {
            return CompleteStringConversion(typeName, PowerShellWasmAstExecutor.ConvertConstrainedValue(typeName, value, OutputFieldSeparator));
        }
        catch (Exception failure) when (failure is InvalidOperationException or InvalidCastException or FormatException or OverflowException or ArgumentException)
        {
            var cause = failure.GetBaseException();
            var message = failure.Message;
            if (cause is FormatException or OverflowException && PowerShellWasmDotNetBridge.TryResolveTypeName(typeName, out var fullName) &&
                PowerShellWasmAstExecutor.NormalizeCastTypeName(typeName) is "sbyte" or "byte" or "short" or "ushort" or
                    "int" or "uint" or "long" or "ulong" or "float" or "double" or "decimal" or "bigint")
                message = PowerShellWasmAstExecutor.PrimitiveCastDiagnostic(value, fullName, cause).Message;
            var error = CreateStatementError("System.Management.Automation.ArgumentTransformationMetadataException", message,
                "RuntimeException", failure, PowerShellWasmExceptionTypes.InvalidCast);
            var record = (PowerShellWasmDiagnosticRecord)error.Data[ErrorRecordDataKey]!;
            var descriptor = (Dictionary<string, object?>)record["Exception"]!;
            descriptor["InnerException"] = GetCaughtDescriptor(error, PowerShellWasmExceptionTypes.InvalidCast, message);
            throw error;
        }
    }

    internal IDisposable WithScriptValidator(PowerShellWasmAstExecutor executor)
    {
        var previous = _scriptValidator;
        _scriptValidator = executor;
        return new ActionScope(() => _scriptValidator = previous);
    }

    internal async ValueTask ValidateVariableAsync(string name, object? value, object? original, ParameterValidationRule validator,
        bool addingAttribute, CancellationToken? token)
    {
        if (validator is InvalidParameterValidation { Error: var error })
            throw CreateStatementError("System.Management.Automation." + error.Type, error.Message, error.Id);
        string? failure;
        if (validator is ParameterScriptValidation)
        {
            if (token is null || _scriptValidator is null)
                throw new InvalidOperationException("A variable with ValidateScript requires an asynchronous variable write during script execution.");
            failure = await _scriptValidator.CheckValidationAsync(validator, value, token.Value);
        }
        else failure = validator.Validate(value);
        if (failure is null) return;
        var display = PowerShellWasmOutput.AsNull(original) switch
        {
            null => addingAttribute ? "" : "$null",
            PowerShellWasmCustomObject record => record.ToString(null, CultureInfo.CurrentCulture),
            var item => item.ToString()
        };
        var message = addingAttribute
            ? $"The attribute cannot be added because variable {name} with value {display} would no longer be valid."
            : $"The variable cannot be validated because the value {display} is not a valid value for the {name} variable.";
        throw CreateStatementError("System.Management.Automation.ValidationMetadataException", message, "ValidateSetFailure");
    }

    internal sealed record VariableConstraint(IReadOnlyList<string> TypeNames, IReadOnlyList<ParameterValidationRule> ValidationRules)
    {
        internal static VariableConstraint ForParameter(ParameterDeclarationAst parameter) =>
            new(parameter.GetTypeNames().ToArray(), parameter.ValidationRules);

        internal static VariableConstraint FromAttributes(IReadOnlyList<CastExpressionAst> attributes) => new(
            attributes.Where(attribute => attribute.Validation is null).Select(attribute => attribute.TypeName).ToArray(),
            attributes.Reverse().Select(attribute => attribute.Validation).OfType<ParameterValidationRule>().ToArray());

        internal async ValueTask<object?> ConvertAsync(object? value, PowerShellWasmExecutionContext context, string name, CancellationToken? token)
        {
            var original = value;
            foreach (var typeName in TypeNames.Reverse())
                value = context.TransformVariableValue(typeName, value);
            foreach (var validator in ValidationRules)
                await context.ValidateVariableAsync(name, value, original, validator, addingAttribute: false, token);
            return value;
        }
    }

    internal sealed record OutputPort(OutputPort? Parent, List<object?>? Output, bool CaptureStreams,
        Func<object?, CancellationToken, ValueTask>? Route);
    internal sealed record DiagnosticObserver(DiagnosticObserver? Parent, Action<string, object?> Observe);
    internal sealed class PipelineStatus
    {
        internal bool Failed { get; set; }
    }

    internal sealed record Activation(VariableFrame Frame, OutputPort? Output, DiagnosticObserver? Diagnostics,
        VariableFrame? ScriptCallerFrame, PipelineStatus? Status);
    private sealed class OutputScope(PowerShellWasmExecutionContext context, OutputPort? previous) : IDisposable
    {
        public void Dispose() => context._outputPort = previous;
    }
    private sealed class ActionScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}

internal sealed record PowerShellWasmScriptFunction(
    string Name,
    IReadOnlyList<ParameterDeclarationAst> Parameters,
    ScriptAst Body)
{
    private PowerShellWasmVariableAnalysis.LocalSlots? _localTypes;
    internal PowerShellWasmVariableAnalysis.LocalSlots LocalTypes =>
        _localTypes ??= PowerShellWasmVariableAnalysis.Analyze(Body, Parameters);
}
