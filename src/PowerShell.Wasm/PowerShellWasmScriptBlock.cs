using PSWasm.Language;

namespace PSWasm;

internal enum PowerShellWasmScriptBlockInvocation { Host, ForEachProcess, ForEachBeginEnd, WhereFilter, Collection, CalculatedProperty, Delegate, SplitPredicate, SwitchPredicate, ReplaceEvaluator, Validation, DelayBinding }

public sealed class PowerShellWasmScriptBlock
{
    private readonly Func<object?, IReadOnlyList<object?>?, IReadOnlyDictionary<string, object?>?, PowerShellWasmScriptBlockInvocation, CancellationToken, ValueTask<IReadOnlyList<object?>>> _invoke;
    private readonly Func<object?, IReadOnlyList<object?>?, IReadOnlyDictionary<string, object?>?, PowerShellWasmScriptBlockInvocation, CancellationToken, ValueTask<PowerShellWasmResult>> _invokeResult;
    private readonly Func<PowerShellWasmCommandContext, bool, bool, IPowerShellWasmPipelineProcessor> _createCommandProcessor;
    private readonly Func<object?, IReadOnlyDictionary<string, object?>?, PowerShellWasmScriptBlockInvocation, CancellationToken, ValueTask> _invokeOutput;

    internal PowerShellWasmScriptBlock(
        Func<object?, IReadOnlyList<object?>?, IReadOnlyDictionary<string, object?>?, PowerShellWasmScriptBlockInvocation, CancellationToken, ValueTask<IReadOnlyList<object?>>> invoke,
        Func<object?, IReadOnlyList<object?>?, IReadOnlyDictionary<string, object?>?, PowerShellWasmScriptBlockInvocation, CancellationToken, ValueTask<PowerShellWasmResult>> invokeResult,
        IReadOnlyList<ParameterDeclarationAst> parameters,
        Func<PowerShellWasmCommandContext, bool, bool, IPowerShellWasmPipelineProcessor> createCommandProcessor,
        Func<object?, IReadOnlyDictionary<string, object?>?, PowerShellWasmScriptBlockInvocation, CancellationToken, ValueTask> invokeOutput,
        ScriptBlockExpressionAst expression)
    {
        _invoke = invoke;
        _invokeResult = invokeResult;
        _createCommandProcessor = createCommandProcessor;
        _invokeOutput = invokeOutput;
        Parameters = parameters;
        Expression = expression;
    }

    internal IReadOnlyList<ParameterDeclarationAst> Parameters { get; }
    internal ScriptBlockExpressionAst Expression { get; }
    internal bool UsesCmdletBinding => Expression.Body.UsesCmdletBinding;
    internal string? SourceText => Expression.SourceText;

    // A script block's string form is its body source, without its surrounding braces.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/lang/scriptblock.cs
    public override string ToString() => SourceText ?? string.Empty;

    internal IPowerShellWasmPipelineProcessor CreateCommandProcessor(PowerShellWasmCommandContext context,
        bool hasPipelineInput, bool dotSource) => _createCommandProcessor(context, hasPipelineInput, dotSource);

    internal ValueTask InvokeOutputAsync(
        object? input, IReadOnlyDictionary<string, object?>? variables, CancellationToken cancellationToken,
        PowerShellWasmScriptBlockInvocation invocation = PowerShellWasmScriptBlockInvocation.ForEachProcess) =>
        _invokeOutput(input, variables, invocation, cancellationToken);

    public ValueTask<IReadOnlyList<object?>> InvokeAsync(object? input = null, CancellationToken cancellationToken = default) =>
        _invoke(input, null, null, PowerShellWasmScriptBlockInvocation.Host, cancellationToken);

    public ValueTask<PowerShellWasmResult> InvokeResultAsync(
        object? input = null,
        IReadOnlyDictionary<string, object?>? variables = null,
        CancellationToken cancellationToken = default) =>
        _invokeResult(input, null, variables, PowerShellWasmScriptBlockInvocation.Host, cancellationToken);

    internal ValueTask<IReadOnlyList<object?>> InvokeCallbackAsync(
        object? input,
        IReadOnlyList<object?>? arguments,
        IReadOnlyDictionary<string, object?>? variables,
        PowerShellWasmScriptBlockInvocation invocation,
        CancellationToken cancellationToken) =>
        _invoke(input, arguments, variables, invocation, cancellationToken);
}
