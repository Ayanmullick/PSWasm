using System.Globalization;
using System.Numerics;
using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using PSWasm.Commands;

namespace PSWasm.Language;

// PowerShell source references:
// - src/System.Management.Automation/engine/CommandProcessor.cs
// - src/System.Management.Automation/engine/CommandProcessorBase.cs
// - src/System.Management.Automation/engine/ParameterBinderController.cs
// - src/System.Management.Automation/engine/SessionState*.cs
// - src/System.Management.Automation/engine/parser/Compiler.cs
// Ternary reference: VisitTernaryExpression-style lazy conditional branch evaluation.
// Null coalescing assignment reference: compound assignment evaluates the right operand only when the left value is null.
// Browser note: this executor keeps only browser-safe command dispatch, state, expression, and pipeline behavior.
internal sealed partial class PowerShellWasmAstExecutor(
    PowerShellWasmExecutionContext executionContext,
    IReadOnlyDictionary<string, IPowerShellWasmCommand> commands)
{
    private const int MaximumLoopIterations = 10_000;
    private int _protectedTryDepth;

    public async ValueTask ExecuteAsync(ScriptAst script, CancellationToken cancellationToken)
    {
        try
        {
            if (script.HasNamedBlocks || script.UsesCmdletBinding)
            {
                var function = new PowerShellWasmScriptFunction(".", script.Parameters, script with { Parameters = [] });
                var processor = CreateFunctionProcessor(function, new Dictionary<string, object?>(), [], hasInput: false, dotSource: true);
                if (processor.Preparation is { } prepare) await prepare(cancellationToken);
                await processor.BeginAsync(cancellationToken);
                await processor.CompleteAsync(cancellationToken);
                return;
            }
            await ExecuteScriptAsync(script, cancellationToken);
        }
        catch (ControlFlowException flow) when (flow is ReturnFlowException or LoopFlowException)
        {
        }
    }

    private async ValueTask ExecuteStatementAsync(
        StatementAst statement,
        IReadOnlyList<object?> pipelineInput,
        CancellationToken cancellationToken)
    {
        switch (statement)
        {
            case AssignmentStatementAst assignment:
                await executionContext.AssignVariableAsync(assignment.VariableName, await EvaluateExpressionAsync(assignment.Value, cancellationToken), cancellationToken);
                break;
            case SettableAssignmentStatementAst assignment:
                await EvaluateSettableAssignmentAsync(
                    assignment.Target,
                    () => EvaluateExpressionAsync(assignment.Value, cancellationToken),
                    cancellationToken);
                break;
            case CompoundAssignmentStatementAst assignment:
                await EvaluateCompoundAssignmentAsync(assignment.VariableName, assignment.Operator, assignment.Value, cancellationToken);
                break;
            case SettableCompoundAssignmentStatementAst assignment:
                await EvaluateSettableCompoundAssignmentAsync(
                    assignment.Target,
                    assignment.Operator,
                    assignment.Value,
                    cancellationToken);
                break;
            case ParallelAssignmentStatementAst assignment:
                await AssignParallelAsync(assignment.VariableNames, await EvaluateExpressionAsync(assignment.Value, cancellationToken), cancellationToken);
                break;
            case VariableIncrementStatementAst increment:
                await IncrementVariableAsync(increment.VariableName, increment.Delta, cancellationToken);
                break;
            case SettableIncrementStatementAst increment:
                await EvaluateIncrementAsync(increment.Target, increment.Delta, isPrefix: true, cancellationToken);
                break;
            case StatementAssignmentAst assignment:
                await ExecuteStatementAssignmentAsync(assignment, cancellationToken);
                break;
            case SettableStatementAssignmentAst assignment:
                await ExecuteSettableStatementAssignmentAsync(assignment, cancellationToken);
                break;
            case ParallelStatementAssignmentAst assignment:
                await ExecuteParallelStatementAssignmentAsync(assignment, cancellationToken);
                break;
            case ExpressionStatementAst { Expression: IncrementExpressionAst increment }:
                await EvaluateIncrementAsync(increment.Target, increment.Delta, increment.IsPrefix, cancellationToken);
                break;
            case ExpressionStatementAst expression:
                await ExecuteExpressionOutputAsync(expression.Expression, cancellationToken);
                break;
            case CommandStatementAst command:
                await ExecuteCommandAsync(command.Command, pipelineInput, cancellationToken);
                break;
            case PipelineStatementAst pipeline:
                await ExecutePipelineAsync(pipeline, cancellationToken);
                break;
            case PipelineChainStatementAst pipelineChain:
                await ExecutePipelineChainAsync(pipelineChain, cancellationToken);
                break;
            case TryStatementAst tryStatement:
                await ExecuteTryStatementAsync(tryStatement, cancellationToken);
                break;
            case ThrowStatementAst throwStatement:
                await ExecuteThrowStatementAsync(throwStatement, cancellationToken);
                break;
            case IfStatementAst ifStatement:
                await ExecuteIfStatementAsync(ifStatement, cancellationToken);
                break;
            case ForEachStatementAst forEachStatement:
                await ExecuteForEachStatementAsync(forEachStatement, cancellationToken);
                break;
            case WhileStatementAst whileStatement:
                await ExecuteWhileStatementAsync(whileStatement, cancellationToken);
                break;
            case DoWhileStatementAst doWhileStatement:
                await ExecuteDoWhileStatementAsync(doWhileStatement, cancellationToken);
                break;
            case ForStatementAst forStatement:
                await ExecuteForStatementAsync(forStatement, cancellationToken);
                break;
            case SwitchStatementAst switchStatement:
                await ExecuteSwitchStatementAsync(switchStatement, cancellationToken);
                break;
            case FunctionDefinitionStatementAst functionDefinition:
                executionContext.SetFunction(new PowerShellWasmScriptFunction(
                    functionDefinition.Name,
                    functionDefinition.Parameters,
                    functionDefinition.Body));
                break;
            case ParamBlockStatementAst:
                throw new InvalidOperationException("A param block must be the first statement in a script or script block.");
            case MetadataAttributeStatementAst:
                break;
            case ReturnStatementAst returnStatement:
                // Return compiles its operand pipeline directly; parenthesized commands still capture as expressions.
                // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L5559-L5613
                if (returnStatement.Expression is StatementExpressionAst returnPipeline)
                {
                    await ExecuteStatementWithStatusAsync(returnPipeline.Statement, [], cancellationToken);
                }
                else if (returnStatement.Expression is not null)
                {
                    // A literal return does not reset $? before finally; commands in its operand still own their status.
                    if (returnStatement.Expression is IncrementExpressionAst increment)
                        await EvaluateIncrementAsync(increment.Target, increment.Delta, increment.IsPrefix, cancellationToken);
                    else
                        await executionContext.WriteExpressionOutputAsync(
                            await EvaluateExpressionAsync(returnStatement.Expression, cancellationToken), cancellationToken);
                }

                throw new ReturnFlowException();
            case LoopControlStatementAst flow:
                var label = flow.ConstantLabel ?? ToExpandableString(await EvaluateExpressionAsync(flow.Label!, cancellationToken));
                throw flow is BreakStatementAst ? new LoopBreakFlowException(label) : new LoopContinueFlowException(label);
        }
    }

    private async ValueTask ExecuteIfStatementAsync(IfStatementAst statement, CancellationToken cancellationToken)
    {
        foreach (var clause in statement.Clauses)
        {
            if (await EvaluateConditionAsync(clause.Condition, cancellationToken))
            {
                await ExecuteScriptAsync(clause.Body, cancellationToken);
                return;
            }
        }

        if (statement.ElseBlock is not null)
        {
            await ExecuteScriptAsync(statement.ElseBlock, cancellationToken);
        }
    }

    private async ValueTask ExecuteForEachStatementAsync(ForEachStatementAst statement, CancellationToken cancellationToken)
    {
        using var savedIterator = executionContext.SaveLoopIterator("foreach");
        var source = await EvaluateEnumerableSourceAsync(statement.Collection, cancellationToken);
        var iterator = GetLoopEnumerator(source, includeNull: false);
        executionContext.AssignVariable("foreach", iterator);
        while (iterator.MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await executionContext.AssignVariableAsync(statement.VariableName, iterator.Current, cancellationToken);
            try
            {
                await ExecuteScriptAsync(statement.Body, cancellationToken);
            }
            catch (LoopContinueFlowException flow) when (flow.Matches(statement.Label))
            {
                continue;
            }
            catch (LoopBreakFlowException flow) when (flow.Matches(statement.Label))
            {
                break;
            }
        }
    }

    private async ValueTask ExecuteWhileStatementAsync(WhileStatementAst statement, CancellationToken cancellationToken)
    {
        var iterations = 0;
        while (await EvaluateConditionAsync(statement.Condition, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++iterations > MaximumLoopIterations)
            {
                throw new InvalidOperationException($"The browser-safe while loop exceeded {MaximumLoopIterations} iterations.");
            }

            try
            {
                await ExecuteScriptAsync(statement.Body, cancellationToken);
            }
            catch (LoopContinueFlowException flow) when (flow.Matches(statement.Label))
            {
                continue;
            }
            catch (LoopBreakFlowException flow) when (flow.Matches(statement.Label))
            {
                break;
            }
        }
    }

    private async ValueTask ExecuteDoWhileStatementAsync(DoWhileStatementAst statement, CancellationToken cancellationToken)
    {
        var iterations = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++iterations > MaximumLoopIterations)
            {
                throw new InvalidOperationException($"The browser-safe do loop exceeded {MaximumLoopIterations} iterations.");
            }

            try
            {
                await ExecuteScriptAsync(statement.Body, cancellationToken);
            }
            catch (LoopContinueFlowException flow) when (flow.Matches(statement.Label))
            {
            }
            catch (LoopBreakFlowException flow) when (flow.Matches(statement.Label))
            {
                break;
            }

            var condition = await EvaluateConditionAsync(statement.Condition, cancellationToken);
            if (statement.Until ? condition : !condition)
            {
                break;
            }
        }
    }

    private async ValueTask ExecuteForStatementAsync(ForStatementAst statement, CancellationToken cancellationToken)
    {
        if (statement.Initializer is not null)
        {
            await ExecuteStatementDiscardingOutputAsync(statement.Initializer, cancellationToken);
        }

        var iterations = 0;
        while (statement.Condition is null || await EvaluateConditionAsync(statement.Condition, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++iterations > MaximumLoopIterations)
            {
                throw new InvalidOperationException($"The browser-safe for loop exceeded {MaximumLoopIterations} iterations.");
            }

            try
            {
                await ExecuteScriptAsync(statement.Body, cancellationToken);
            }
            catch (LoopContinueFlowException flow) when (flow.Matches(statement.Label))
            {
            }
            catch (LoopBreakFlowException flow) when (flow.Matches(statement.Label))
            {
                break;
            }

            if (statement.Iterator is not null)
            {
                await ExecuteStatementDiscardingOutputAsync(statement.Iterator, cancellationToken);
            }
        }
    }

    private async ValueTask ExecuteSwitchStatementAsync(SwitchStatementAst statement, CancellationToken cancellationToken)
    {
        var breakSwitch = false;
        using var savedIterator = executionContext.SaveLoopIterator("switch");
        var source = await EvaluateEnumerableSourceAsync(statement.Input, cancellationToken);
        var iterator = GetLoopEnumerator(source, includeNull: true);
        executionContext.AssignVariable("switch", iterator);
        while (iterator.MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = iterator.Current;
            var matched = false;
            var continueInput = false;

            using (executionContext.WithPipelineItem(input))
            {
                foreach (var clause in statement.Clauses)
                {
                    try
                    {
                        var pattern = await EvaluateExpressionAsync(clause.Pattern, cancellationToken);
                        // PSSwitchClauseEvalBinder invokes script-block conditions in a child scope with the input item in $_.
                        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs
                        var applies = pattern is PowerShellWasmScriptBlock predicate
                            ? ToBoolean(ToCapturedExpressionValue(await predicate.InvokeCallbackAsync(input, null, null,
                                PowerShellWasmScriptBlockInvocation.SwitchPredicate, cancellationToken)))
                            : SwitchMatches(input, pattern, statement.MatchMode, statement.CaseSensitive);
                        if (!applies) continue;
                        matched = true;
                        await ExecuteScriptAsync(clause.Body, cancellationToken);
                    }
                    catch (LoopContinueFlowException flow) when (flow.Matches(statement.Label))
                    {
                        continueInput = true;
                        break;
                    }
                    catch (LoopBreakFlowException flow) when (flow.Matches(statement.Label))
                    {
                        breakSwitch = true;
                        break;
                    }
                }

                if (breakSwitch)
                {
                    break;
                }

                if (continueInput)
                {
                    continue;
                }

                if (!matched)
                {
                    foreach (var defaultBlock in statement.DefaultBlocks)
                    {
                        try
                        {
                            await ExecuteScriptAsync(defaultBlock, cancellationToken);
                        }
                        catch (LoopContinueFlowException flow) when (flow.Matches(statement.Label))
                        {
                            continueInput = true;
                            break;
                        }
                        catch (LoopBreakFlowException flow) when (flow.Matches(statement.Label))
                        {
                            breakSwitch = true;
                            break;
                        }
                    }
                }
            }

            if (breakSwitch)
            {
                break;
            }
        }
    }

    private bool SwitchMatches(object? input, object? pattern, SwitchMatchMode matchMode, bool caseSensitive) =>
        Enumerate(pattern).Any(patternItem =>
        {
            if (matchMode == SwitchMatchMode.Regex)
            {
                var regex = patternItem as Regex ?? CompileOperatorRegex(ToInvariantString(patternItem), RegexOptionsFor(caseSensitive),
                    wrapParseError: true);
                return RegexMatch(input, regex);
            }

            return matchMode == SwitchMatchMode.Wildcard
                ? WildcardMatch(input, patternItem, caseSensitive)
                : CompareValues(ToInvariantString(input), ToInvariantString(patternItem), caseSensitive) == 0;
        });

    private async ValueTask ExecuteStatementAssignmentAsync(StatementAssignmentAst assignment, CancellationToken cancellationToken)
    {
        var output = await CaptureExpressionOutputAsync(
            () => ExecuteStatementAsync(assignment.Statement, [], cancellationToken), cancellationToken);
        await executionContext.AssignVariableAsync(assignment.VariableName, ToCapturedExpressionValue(output), cancellationToken);
    }

    private async ValueTask ExecuteSettableStatementAssignmentAsync(
        SettableStatementAssignmentAst assignment,
        CancellationToken cancellationToken)
    {
        await EvaluateSettableAssignmentAsync(assignment.Target, async () =>
        {
            var output = await CaptureExpressionOutputAsync(
                () => ExecuteStatementAsync(assignment.Statement, [], cancellationToken), cancellationToken);
            return ToCapturedExpressionValue(output);
        }, cancellationToken);
    }

    private async ValueTask ExecuteParallelStatementAssignmentAsync(
        ParallelStatementAssignmentAst assignment,
        CancellationToken cancellationToken)
    {
        var output = await CaptureExpressionOutputAsync(
            () => ExecuteStatementAsync(assignment.Statement, [], cancellationToken), cancellationToken, flushOnControlFlow: false);
        await AssignParallelAsync(assignment.VariableNames, output.ToArray(), cancellationToken);
    }

    private async ValueTask ExecuteStatementDiscardingOutputAsync(StatementAst statement, CancellationToken cancellationToken)
    {
        await CaptureExpressionOutputAsync(() => ExecuteStatementAsync(statement, [], cancellationToken), cancellationToken);
    }

    private async ValueTask ExecuteThrowStatementAsync(ThrowStatementAst statement, CancellationToken cancellationToken)
    {
        Exception error;
        if (statement.IsRethrow && executionContext.CurrentException is { } current)
        {
            error = current;
        }
        else
        {
            var value = statement.Expression is null ? null :
                PowerShellWasmOutput.AsNull(await EvaluateExpressionAsync(statement.Expression, cancellationToken));
            if (value is null || !executionContext.TryGetErrorException(value, out error!))
            {
                var message = value is null ? "ScriptHalted" : FormatThrowMessage(value);
                error = executionContext.CreateRuntimeException(message, value);
            }
        }
        ExceptionDispatchInfo.Capture(error).Throw();
    }

    private string FormatThrowMessage(object value)
    {
        // Native scalar custom-object conversion expands properties; nested/array custom objects use their empty ToString.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshObject.cs#L1130-L1182
        static string ItemText(object? item) => item is PowerShellWasmCustomObject ? string.Empty : ToInvariantString(item);
        return value switch
        {
            PowerShellWasmCustomObject custom => ToInvariantString(custom),
            System.Collections.IList items => string.Join(executionContext.OutputFieldSeparator, items.Cast<object?>().Select(ItemText)),
            _ => ItemText(value)
        };
    }

    private async ValueTask ExecuteTryStatementAsync(TryStatementAst statement, CancellationToken cancellationToken)
    {
        Exception? pending = null;

        try
        {
            _protectedTryDepth++;
            try { await ExecuteScriptAsync(statement.TryBlock, cancellationToken); }
            finally { _protectedTryDepth--; }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ControlFlowException flow)
        {
            pending = flow;
        }
        catch (Exception error)
        {
            if (statement.CatchClauses.Count == 0)
            {
                pending = error;
            }
            else
            {
                try
                {
                    string? selectedType = null;
                    var handler = statement.CatchClauses.Count == 1 && statement.CatchClauses[0].TypeNames.Count == 0
                        ? 0 : PowerShellWasmExceptionTypes.FindHandler(error, statement.CatchClauses, out selectedType);
                    if (handler < 0) pending = error;
                    else using (executionContext.WithCaughtException(error, selectedType))
                    {
                        await ExecuteScriptAsync(statement.CatchClauses[handler].Body, cancellationToken);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception catchError)
                {
                    pending = catchError;
                }
            }
        }

        if (statement.FinallyBlock is not null)
        {
            // Native pipelines retain the first stopping reason while allowing finally to run.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/pipeline.cs#L1445-L1458
            try { await ExecuteScriptAsync(statement.FinallyBlock, cancellationToken); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) when (pending is StopUpstreamFlowException) { }
        }

        if (pending is not null)
        {
            ExceptionDispatchInfo.Capture(pending).Throw();
        }
    }

    private async ValueTask ExecuteScriptAsync(ScriptAst script, CancellationToken cancellationToken)
    {
        using var parameterScope = script.Parameters.Count == 0
            ? null
            : executionContext.WithTemporaryVariables(
                await CreateParameterLocalsAsync(script.Parameters, null, [], null, bindInputToFirstParameter: false, null, cancellationToken));
        if (script.Parameters.Count != 0) executionContext.SetParameterConstraints(script.Parameters);

        foreach (var statement in script.Statements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ExecuteStatementWithStatusAsync(statement, [], cancellationToken);
        }
    }

    private async ValueTask ExecutePipelineChainAsync(PipelineChainStatementAst chain, CancellationToken cancellationToken)
    {
        var succeeded = await ExecuteStatementAndGetSuccessAsync(chain.First, cancellationToken);
        foreach (var clause in chain.Clauses)
        {
            var shouldExecute = clause.Operator == PipelineChainOperator.And ? succeeded : !succeeded;
            if (shouldExecute)
            {
                succeeded = await ExecuteStatementAndGetSuccessAsync(clause.Statement, cancellationToken);
            }
        }
    }

    private async ValueTask<bool> ExecuteStatementAndGetSuccessAsync(StatementAst statement, CancellationToken cancellationToken)
    {
        await ExecuteStatementWithStatusAsync(statement, [], cancellationToken);
        return executionContext.LastCommandSucceeded;
    }

    private async ValueTask ExecuteStatementWithStatusAsync(
        StatementAst statement,
        IReadOnlyList<object?> pipelineInput,
        CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteStatementAsync(statement, pipelineInput, cancellationToken);
            if (ShouldSetSuccess(statement)) executionContext.SetLastCommandSucceeded(true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ControlFlowException)
        {
            throw;
        }
        catch (Exception error)
        {
            executionContext.RecordException(error);
            executionContext.SetLastCommandSucceeded(false);
            if (await executionContext.TryReportStatementErrorAsync(error, _protectedTryDepth > 0, cancellationToken)) return;
            throw;
        }
    }

    // Adapt Compiler.ShouldSetExecutionStatusToSuccess: commands own their status; expressions reset only where native does.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L3256-L3404
    private static bool ShouldSetSuccess(StatementAst statement) => statement switch
    {
        ExpressionStatementAst expression => ShouldSetSuccess(expression.Expression),
        AssignmentStatementAst assignment => ShouldSetSuccess(assignment.Value),
        SettableAssignmentStatementAst assignment => ShouldSetSuccess(assignment.Value),
        CompoundAssignmentStatementAst assignment => ShouldSetSuccess(assignment.Value),
        SettableCompoundAssignmentStatementAst assignment => ShouldSetSuccess(assignment.Value),
        ParallelAssignmentStatementAst assignment => ShouldSetSuccess(assignment.Value),
        StatementAssignmentAst assignment => ShouldSetSuccess(assignment.Statement),
        SettableStatementAssignmentAst assignment => ShouldSetSuccess(assignment.Statement),
        ParallelStatementAssignmentAst assignment => ShouldSetSuccess(assignment.Statement),
        VariableIncrementStatementAst or SettableIncrementStatementAst => true,
        PipelineStatementAst { Elements: [ExpressionPipelineElementAst expression] } => ShouldSetSuccess(expression.Expression),
        _ => false
    };

    private static bool ShouldSetSuccess(ExpressionAst expression) => expression switch
    {
        ParenthesizedExpressionAst parenthesized => ShouldSetSuccess(parenthesized.Expression),
        StatementExpressionAst statement => ShouldSetSuccess(statement.Statement),
        SubexpressionAst subexpression => subexpression.Script.Statements.Count == 0,
        ScriptExpressionAst script => script.Script.Statements.Count == 0,
        ArraySubexpressionAst array => array.Script.Statements.Count == 0 ||
            (array.Script.Statements.Count == 1 && ShouldSetSuccess(array.Script.Statements[0])),
        AssignmentExpressionAst assignment => ShouldSetSuccess(assignment.Value),
        ParallelAssignmentExpressionAst assignment => ShouldSetSuccess(assignment.Value),
        SettableAssignmentExpressionAst assignment => ShouldSetSuccess(assignment.Value),
        CompoundAssignmentExpressionAst assignment => ShouldSetSuccess(assignment.Value),
        SettableCompoundAssignmentExpressionAst assignment => ShouldSetSuccess(assignment.Value),
        _ => true
    };

    // Native condition capture restores success after command-containing conditions, including a short-circuited command.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L2385-L2408
    private async ValueTask<bool> EvaluateConditionAsync(ExpressionAst expression, CancellationToken cancellationToken)
    {
        var value = expression switch
        {
            StatementExpressionAst statement => await EvaluateStatementExpressionAsync(statement.Statement, cancellationToken,
                flushOnControlFlow: false),
            ScriptExpressionAst script => ToCapturedExpressionValue(await CaptureExpressionOutputAsync(
                () => ExecuteScriptAsync(script.Script, cancellationToken), cancellationToken, flushOnControlFlow: false)),
            _ => await EvaluateExpressionAsync(expression, cancellationToken)
        };
        var result = ToBoolean(value);
        if (ContainsCommand(expression)) executionContext.SetLastCommandSucceeded(true);
        return result;
    }

    // Traverse our explicit AST, without reflection or entering deferred script-block/function bodies.
    private static bool ContainsCommand(PowerShellWasmAst? ast) => ast switch
    {
        CommandAst or CommandStatementAst or CommandPipelineElementAst => true,
        ScriptAst script => script.Statements.Any(ContainsCommand),
        ExpressionStatementAst statement => ContainsCommand(statement.Expression),
        ExpressionPipelineElementAst element => ContainsCommand(element.Expression),
        PipelineStatementAst pipeline => pipeline.Elements.Any(ContainsCommand),
        PipelineChainStatementAst chain => ContainsCommand(chain.First) || chain.Clauses.Any(ContainsCommand),
        PipelineChainClauseAst clause => ContainsCommand(clause.Statement),
        AssignmentStatementAst assignment => ContainsCommand(assignment.Value),
        SettableAssignmentStatementAst assignment => ContainsCommand(assignment.Target) || ContainsCommand(assignment.Value),
        CompoundAssignmentStatementAst assignment => ContainsCommand(assignment.Value),
        SettableCompoundAssignmentStatementAst assignment => ContainsCommand(assignment.Target) || ContainsCommand(assignment.Value),
        ParallelAssignmentStatementAst assignment => ContainsCommand(assignment.Value),
        StatementAssignmentAst assignment => ContainsCommand(assignment.Statement),
        SettableStatementAssignmentAst assignment => ContainsCommand(assignment.Target) || ContainsCommand(assignment.Statement),
        ParallelStatementAssignmentAst assignment => ContainsCommand(assignment.Statement),
        SettableIncrementStatementAst increment => ContainsCommand(increment.Target),
        TryStatementAst statement => ContainsCommand(statement.TryBlock) || statement.CatchClauses.Any(clause => ContainsCommand(clause.Body)) || ContainsCommand(statement.FinallyBlock),
        IfStatementAst statement => statement.Clauses.Any(ContainsCommand) || ContainsCommand(statement.ElseBlock),
        IfClauseAst clause => ContainsCommand(clause.Condition) || ContainsCommand(clause.Body),
        ForEachStatementAst statement => ContainsCommand(statement.Collection) || ContainsCommand(statement.Body),
        WhileStatementAst statement => ContainsCommand(statement.Condition) || ContainsCommand(statement.Body),
        DoWhileStatementAst statement => ContainsCommand(statement.Condition) || ContainsCommand(statement.Body),
        ForStatementAst statement => ContainsCommand(statement.Initializer) || ContainsCommand(statement.Condition) || ContainsCommand(statement.Iterator) || ContainsCommand(statement.Body),
        SwitchStatementAst statement => ContainsCommand(statement.Input) || statement.Clauses.Any(ContainsCommand) || statement.DefaultBlocks.Any(ContainsCommand),
        SwitchClauseAst clause => ContainsCommand(clause.Pattern) || ContainsCommand(clause.Body),
        ReturnStatementAst statement => ContainsCommand(statement.Expression),
        LoopControlStatementAst statement => ContainsCommand(statement.Label),
        ThrowStatementAst statement => ContainsCommand(statement.Expression),
        AssignmentExpressionAst assignment => ContainsCommand(assignment.Value),
        ParallelAssignmentExpressionAst assignment => ContainsCommand(assignment.Value),
        SettableAssignmentExpressionAst assignment => ContainsCommand(assignment.Target) || ContainsCommand(assignment.Value),
        CompoundAssignmentExpressionAst assignment => ContainsCommand(assignment.Value),
        SettableCompoundAssignmentExpressionAst assignment => ContainsCommand(assignment.Target) || ContainsCommand(assignment.Value),
        HashtableExpressionAst table => table.Entries.Any(ContainsCommand),
        HashtableEntryAst entry => ContainsCommand(entry.Key) || ContainsCommand(entry.Value),
        TypedHashtableExpressionAst table => ContainsCommand(table.Hashtable),
        ArrayExpressionAst array => array.Items.Any(ContainsCommand),
        CommandStringExpressionAst text => text.Parts.Any(ContainsCommand),
        ArraySubexpressionAst array => ContainsCommand(array.Script),
        SubexpressionAst subexpression => ContainsCommand(subexpression.Script),
        ParenthesizedExpressionAst parenthesized => ContainsCommand(parenthesized.Expression),
        StatementExpressionAst statement => ContainsCommand(statement.Statement),
        ScriptExpressionAst script => ContainsCommand(script.Script),
        CastExpressionAst cast => ContainsCommand(cast.Operand),
        MemberAccessExpressionAst member => ContainsCommand(member.Target),
        ComputedMemberAccessExpressionAst member => ContainsCommand(member.Target) || ContainsCommand(member.MemberName),
        NullConditionalMemberAccessExpressionAst member => ContainsCommand(member.Target),
        StaticMemberAccessExpressionAst member => ContainsCommand(member.Target),
        MethodInvocationExpressionAst method => ContainsCommand(method.Target) || method.Arguments.Any(ContainsCommand),
        IndexExpressionAst index => ContainsCommand(index.Target) || ContainsCommand(index.Index),
        UnaryExpressionAst unary => ContainsCommand(unary.Operand),
        IncrementExpressionAst increment => ContainsCommand(increment.Target),
        TernaryExpressionAst ternary => ContainsCommand(ternary.Condition) || ContainsCommand(ternary.IfTrue) || ContainsCommand(ternary.IfFalse),
        BinaryExpressionAst binary => ContainsCommand(binary.Left) || ContainsCommand(binary.Right),
        StringExpressionAst { IsExpandable: true } text => ContainsExpandableCommand(text),
        _ => false
    };

    private static bool ContainsExpandableCommand(StringExpressionAst text)
    {
        var value = text.Value;
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '$' || text.LiteralDollarOffsets?.Contains(index) == true ||
                !TryReadSubexpression(value, index, out var script, out var nextIndex)) continue;
            if (ContainsCommand(new PowerShellWasmParser().Parse(script, text.IsInCatch, text.IsInFinally))) return true;
            index = nextIndex - 1;
        }
        return false;
    }

    private async ValueTask ExecutePipelineAsync(PipelineStatementAst pipeline, CancellationToken cancellationToken)
    {
        var status = new PowerShellWasmExecutionContext.PipelineStatus();
        using var statusScope = executionContext.WithPipelineStatus(status);
        var caller = executionContext.CaptureActivation();
        var stages = new List<PipelineStage>();
        var preparedStages = new List<PreparedCommand>();
        var directExpressionInput = false;
        try
        {
            // Bind each stage once in the caller before any producer starts emitting records.
            foreach (var element in pipeline.Elements)
            {
                PreparedCommand prepared;
                if (element is CommandPipelineElementAst command)
                {
                    var soleCommand = pipeline.Elements.Count == 1 || pipeline.Elements.Count == 2 && directExpressionInput;
                    prepared = await PrepareCommandAsync(command.Command, cancellationToken, soleCommand);
                }
                else if (element is ExpressionPipelineElementAst expression)
                {
                    // Native expression input is evaluated before downstream binding/Begin; delivery starts afterward.
                    var input = await EvaluateEnumerableSourceAsync(expression.Expression, cancellationToken);
                    directExpressionInput = !PowerShellWasmOutput.IsNoOutput(input);
                    prepared = new(PowerShellWasmCommonParameters.From(new Dictionary<string, object?>()),
                        _ => new DelegateProcessor(_ => ValueTask.CompletedTask, complete: token =>
                            executionContext.WriteExpressionOutputAsync(input, token)));
                }
                else throw new InvalidOperationException("Unsupported pipeline element.");
                preparedStages.Add(prepared);
            }
            foreach (var prepared in preparedStages)
                stages.Add(new PipelineStage(executionContext, caller, prepared, stages.Count > 0));
            for (var index = 0; index < stages.Count - 1; index++) stages[index].Next = stages[index + 1];
            foreach (var stage in stages) await stage.PrepareAsync(cancellationToken);
            foreach (var stage in stages) await stage.InitializeCapturesAsync(cancellationToken);
            // Begin is lazy: an upstream Begin record starts its consumer before control returns to the producer.
            // Native Select-Object stops upstream stages, then completes only the stages after the requester.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/pipeline.cs#L606-L658
            var nextBegin = 0;
            var nextComplete = 0;
            while (nextComplete < stages.Count)
            {
                try
                {
                    while (nextBegin < stages.Count) await stages[nextBegin++].BeginAsync(cancellationToken);
                    while (nextComplete < stages.Count) await stages[nextComplete++].CompleteAsync(cancellationToken);
                }
                catch (StopUpstreamFlowException stop) when (stages.Contains(stop.Stage))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    status.Failed = stop.PipelineFailed;
                    var afterRequester = stages.IndexOf(stop.Stage) + 1;
                    nextBegin = Math.Max(nextBegin, afterRequester);
                    nextComplete = Math.Max(nextComplete, afterRequester);
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (ControlFlowException) { throw; }
        catch { status.Failed = true; throw; }
        finally
        {
            foreach (var stage in stages) await stage.DisposeAsync();
            executionContext.SetLastCommandSucceeded(!status.Failed);
        }
    }

    private async ValueTask ExecuteCommandAsync(
        CommandAst commandAst,
        IReadOnlyList<object?> pipelineInput,
        CancellationToken cancellationToken)
    {
        var status = new PowerShellWasmExecutionContext.PipelineStatus();
        using var statusScope = executionContext.WithPipelineStatus(status);
        try
        {
            var caller = executionContext.CaptureActivation();
            var prepared = await PrepareCommandAsync(commandAst, cancellationToken, pipelineInput.Count == 0);
            await using var stage = new PipelineStage(executionContext, caller, prepared, pipelineInput.Count > 0);
            await stage.PrepareAsync(cancellationToken);
            await stage.InitializeCapturesAsync(cancellationToken);
            await stage.BeginAsync(cancellationToken);
            foreach (var record in pipelineInput) await stage.ProcessAsync(record, cancellationToken);
            await stage.CompleteAsync(cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (ControlFlowException) { throw; }
        catch { status.Failed = true; throw; }
        finally
        {
            // Nested commands do not fail their caller's pipeline merely by writing a nonterminating error.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L521-L535
            executionContext.SetLastCommandSucceeded(!status.Failed);
        }
    }

    private async ValueTask<PreparedCommand> PrepareCommandAsync(CommandAst commandAst, CancellationToken cancellationToken, bool soleCommand)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var arguments = new List<object?>();
        var explicitNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var splatNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unknownSplatArguments = new List<object?>();

        // Behavioral reference: ScriptParameterBinderController binds named arguments before positional arguments.
        // https://github.com/PowerShell/PowerShell/blob/master/src/System.Management.Automation/engine/scriptparameterbindercontroller.cs#L70-L100
        // Preserve expression evaluation order while interpreting adjacent values using browser-safe parameter metadata.
        var entries = commandAst.Arguments.Cast<PowerShellWasmAst>().Concat(commandAst.Parameters)
            .OrderBy(entry => entry is CommandArgumentAst argument ? argument.SourceOrder : ((CommandParameterAst)entry).SourceOrder);
        var evaluatedEntries = new List<EvaluatedCommandArgument>();
        foreach (var entry in entries)
        {
            if (entry is CommandParameterAst { Name: "-", Value: null }) continue;
            var expression = entry is CommandArgumentAst argument ? argument.Value : ((CommandParameterAst)entry).Value;
            var value = expression is null ? true : await EvaluateExpressionAsync(expression, cancellationToken);
            value = PowerShellWasmOutput.AsCommandArgument(value);
            evaluatedEntries.Add(entry is CommandParameterAst parameter
                ? new(value, parameter.Name, HasValue: expression is not null, IsInline: parameter.IsInlineValue,
                    UsesSwitchSyntax: parameter.SourceOrder >= 0)
                : new(value, IsSplat: ((CommandArgumentAst)entry).IsSplat));
        }

        var commandName = commandAst.Name;
        var dotSource = commandName == ".";
        PowerShellWasmScriptBlock? scriptBlock = null;
        if (commandName is "&" or ".")
        {
            // Behavioral guidance: PipelineOps.AddCommand resolves an evaluated invocation target before binding.
            // https://github.com/PowerShell/PowerShell/blob/v7.5.2/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L94-L187
            // Browser scope: only scriptblocks and registered commands/functions; never files or native executables.
            if (evaluatedEntries.Count == 0 || evaluatedEntries[0] is not { Name: null, IsSplat: false })
            {
                throw new InvalidOperationException("The call operator requires a script block or registered command name.");
            }

            var target = evaluatedEntries[0].Value;
            evaluatedEntries.RemoveAt(0);
            scriptBlock = target as PowerShellWasmScriptBlock;
            if (scriptBlock is null)
            {
                commandName = ToExpandableString(target);
                if (string.IsNullOrEmpty(commandName))
                {
                    throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                        $"The expression after '{commandAst.Name}' in a pipeline element produced an object that was not valid. " +
                        "It must result in a command name, a script block, or a CommandInfo object.", "BadExpression");
                }
            }
        }

        executionContext.TryGetFunction(commandName, out var function);
        commands.TryGetValue(commandName, out var command);
        var isOutNull = scriptBlock is null && function is null && command is OutNullCommand;
        var isConvertToJson = scriptBlock is null && function is null && command is ConvertToJsonCommand;
        var isConvertFromJson = scriptBlock is null && function is null && command is ConvertFromJsonCommand;
        var isSetVariable = scriptBlock is null && function is null && command is SetVariableCommand;
        var builtIn = scriptBlock is null && function is null ? BuiltInBinding.For(command, commandName) : null;
        var isSelect = scriptBlock is null && function is null && command is SelectObjectCommand;
        string? repeatedJsonParameter = null;
        // A sole Out-Null is elided after evaluating its arguments, before binding or creating common capture variables.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L462-L502
        if (isOutNull && soleCommand) evaluatedEntries.Clear();
        ParameterDeclarationAst? BuiltInParameter(string name) => builtIn?.Resolve(this, executionContext, name);
        string BuiltInParameterName(string name) => isOutNull ? OutNullCommand.ResolveParameter(executionContext, name) : name;
        void BindJsonParameter(string canonicalName, string spelling, object? value)
        {
            if (!parameters.TryAdd(canonicalName, value)) repeatedJsonParameter ??= spelling;
        }
        var declarations = scriptBlock?.Parameters ?? function?.Parameters;
        var advanced = scriptBlock?.UsesCmdletBinding ?? function?.Body.UsesCmdletBinding ?? false;
        var bindingCommand = scriptBlock is null ? function?.Name ?? commandName : null;
        ParameterDeclarationAst? Lookup(string name) => ResolveParameter(declarations, name, advanced, bindingCommand);
        // Retain ordered Select-Object arguments so limit validation precedes any duplicate error.
        var orderedBinding = declarations is not null || isSelect;
        var explicitBindings = orderedBinding ? new List<KeyValuePair<string, object?>>() : null;
        var splatBindings = orderedBinding ? new List<KeyValuePair<string, object?>>() : null;
        if (evaluatedEntries.Any(entry => entry.IsSplat))
            evaluatedEntries = ExpandSplatArguments(evaluatedEntries);

        // PowerShell evaluates argument expressions before binding, including calls that fail to bind.
        // Collect explicit names first so they override the same name in every splat, regardless of source order.
        foreach (var entry in evaluatedEntries)
        {
            if (entry.Name is null) continue;
            var declared = Lookup(entry.Name);
            var formal = BuiltInParameter(entry.Name);
            if (builtIn is not null && formal is null) continue;
            var name = declared?.Name ?? formal?.Name ?? BuiltInParameterName(entry.Name);
            if (declarations is not null && declared is null) continue;
            if (!explicitNames.Add(name) && declarations is null)
            {
                if (isConvertToJson && name is "Depth" or "EscapeHandling") continue;
                if (isConvertFromJson) continue;
                if (isSelect && SelectObjectCommand.IsLimit(name)) continue;
                if (builtIn is not null)
                {
                    var supplied = entry.IsInline || formal?.TypeName == "switch" || IsCommonSwitch(name) ||
                        command!.SwitchParameters.Contains(name, StringComparer.OrdinalIgnoreCase);
                    throw builtIn.Duplicate(executionContext, supplied ? entry.Name : name);
                }
                if (isOutNull) throw OutNullCommand.BindingError(executionContext, "ParameterAlreadyBound",
                    $"Cannot bind parameter because parameter '{name}' is specified more than once.");
                throw new InvalidOperationException($"Parameter '-{name}' was specified more than once.");
            }
        }

        for (var index = 0; index < evaluatedEntries.Count; index++)
        {
            var entry = evaluatedEntries[index];
            if (entry.Name is null)
            {
                var value = entry.Value;
                if (entry.IsSplat)
                {
                    // The expansion pass leaves only dictionary splats for named binding.
                    foreach (var item in GetSplatParameters(value!))
                    {
                        if (string.IsNullOrEmpty(item.Key))
                            throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                                "Cannot process argument because the value of argument \"name\" is not valid. " +
                                "Change the value of the \"name\" argument and run the operation again.", "Argument");
                        var keyName = GetSplatBindingName(item.Key);
                        var declaration = Lookup(keyName);
                        var formal = BuiltInParameter(keyName);
                        if (builtIn is not null && formal is null)
                        {
                            arguments.Add(GetSplatParameterText(item.Key));
                            arguments.Add(PowerShellWasmOutput.AsCommandArgument(item.Value));
                            continue;
                        }
                        var name = declaration?.Name ?? formal?.Name ?? BuiltInParameterName(keyName);
                        if (declarations is not null && declaration is null)
                        {
                            var marker = executionContext.MarkSplatParameter(GetSplatParameterText(item.Key), item.Key);
                            unknownSplatArguments.Add(new UnboundCommandArgument(marker));
                            unknownSplatArguments.Add(new UnboundCommandArgument(PowerShellWasmOutput.AsCommandArgument(item.Value)));
                            continue;
                        }

                        if (explicitNames.Contains(name)) continue;
                        if (isConvertToJson && name is "Depth" or "EscapeHandling")
                        {
                            BindJsonParameter(name, keyName, PowerShellWasmOutput.AsCommandArgument(item.Value));
                            continue;
                        }
                        if (!splatNames.Add(name) && declarations is null && !(isSelect && SelectObjectCommand.IsLimit(name)))
                        {
                            if (isConvertFromJson) throw ConvertFromJsonCommand.DuplicateParameter(
                                new PowerShellWasmCommandContext(executionContext, parameters, arguments, []), keyName);
                            if (builtIn is not null) throw builtIn.Duplicate(executionContext, keyName);
                            throw new InvalidOperationException($"Parameter '-{name}' was supplied by more than one splat.");
                        }
                        parameters[name] = PowerShellWasmOutput.AsCommandArgument(item.Value);
                        splatBindings?.Add(new(isSelect ? keyName : name, parameters[name]));
                    }
                }
                else
                {
                    arguments.Add(value);
                }

                continue;
            }

            var declared = Lookup(entry.Name);
            var parameter = BuiltInParameter(entry.Name);
            if (builtIn is not null && parameter is null)
            {
                arguments.Add(entry.ForwardedText ?? "-" + entry.Name + (entry.IsInline ? ":" : ""));
                if (entry.HasValue) arguments.Add(entry.Value);
                continue;
            }
            var canonicalName = declared?.Name ?? parameter?.Name ?? BuiltInParameterName(entry.Name);
            if (!entry.HasValue && index + 1 < evaluatedEntries.Count && evaluatedEntries[index + 1] is { Name: null, IsSplat: false } next)
            {
                entry = entry with { HasValue = true, Value = next.Value };
                index++;
            }
            var parameterValue = entry.Value;
            if (isSetVariable && canonicalName == "Option" && !entry.HasValue)
                throw executionContext.CreateCmdletException("Set-Variable", SetVariableCommand.CommandType, "ParameterBindingException",
                    "MissingArgument", "InvalidArgument", $"Missing an argument for parameter 'Option'. Specify a parameter of type '{SetVariableCommand.OptionType}' and try again.");
            if (isSelect && SelectObjectCommand.IsLimit(canonicalName) && !entry.HasValue)
                throw SelectObjectCommand.MissingLimit(executionContext, canonicalName);
            if (isConvertFromJson && canonicalName is "DateKind" or "Depth" or "InputObject" && !entry.HasValue)
                throw ConvertFromJsonCommand.MissingArgument(executionContext, canonicalName);
            if (isConvertFromJson && parameters.ContainsKey(canonicalName))
                throw ConvertFromJsonCommand.DuplicateParameter(new PowerShellWasmCommandContext(executionContext, parameters, arguments, []),
                    canonicalName == "Depth" && !entry.IsInline ? canonicalName : entry.Name);
            if (declarations is not null && declared is null)
            {
                var marker = entry.ForwardedText ?? executionContext.MarkSplatParameter("-" + entry.Name + (entry.IsInline ? ":" : ""), entry.Name);
                arguments.Add(new UnboundCommandArgument(marker));
                if (entry.HasValue) arguments.Add(new UnboundCommandArgument(parameterValue));
                // In advanced binding an unknown named token skips the following positional token even when the
                // unknown name carried an inline value. Both values remain available to the remaining-arguments pass.
                if (entry.IsInline && declarations.Any(p => p.ValueFromRemainingArguments) &&
                    index + 1 < evaluatedEntries.Count && evaluatedEntries[index + 1] is { Name: null, IsSplat: false } following)
                {
                    arguments.Add(new UnboundCommandArgument(following.Value));
                    index++;
                }
                continue;
            }

            var isSwitch = declared is not null ? IsSwitchParameter(declared)
                : parameter?.TypeName == "switch" || IsCommonSwitch(canonicalName) ||
                  command?.SwitchParameters.Contains(canonicalName, StringComparer.OrdinalIgnoreCase) == true;
            if (parameter is not null && !entry.HasValue && !isSwitch && !(isConvertToJson && canonicalName == "Depth"))
            {
                var type = parameter.TypeName switch { "string" => "System.String", "int" => "System.Int32", _ => parameter.TypeName };
                throw builtIn!.Error(executionContext, "MissingArgument",
                    $"Missing an argument for parameter '{canonicalName}'. Specify a parameter of type '{type}' and try again.");
            }
            if (isSwitch && !entry.IsInline && entry.UsesSwitchSyntax)
            {
                parameters[canonicalName] = true;
                if (entry.HasValue) arguments.Add(parameterValue);
            }
            else
            {
                if (isConvertToJson && canonicalName is "Depth" or "EscapeHandling")
                {
                    if (!entry.HasValue) throw ConvertToJsonCommand.MissingDepth(executionContext);
                    BindJsonParameter(canonicalName, entry.IsInline ? entry.Name : canonicalName, parameterValue);
                    continue;
                }
                if (isOutNull && !isSwitch && !entry.HasValue)
                    throw OutNullCommand.BindingError(executionContext, "MissingArgument", $"Missing an argument for parameter '{canonicalName}'.");
                if (declared is not null && !isSwitch && !entry.HasValue)
                {
                    var fullType = declared.TypeName is { } type && PowerShellWasmDotNetBridge.TryResolveTypeName(type, out var resolved)
                        ? resolved : declared.TypeName ?? "System.Object";
                    throw CommandBindingError(bindingCommand, "MissingArgument",
                        $"Missing an argument for parameter '{canonicalName}'. Specify a parameter of type '{fullType}' and try again.");
                }

                parameters[canonicalName] = parameterValue;
            }
            explicitBindings?.Add(new(isSelect && entry.IsInline ? entry.Name : canonicalName, parameters[canonicalName]));
        }

        arguments.AddRange(unknownSplatArguments);
        builtIn?.BindPositions(parameters, arguments);
        if (isOutNull && arguments.Count != 0)
            throw OutNullCommand.BindingError(executionContext, "PositionalParameterNotFound",
                $"A positional parameter cannot be found that accepts argument '{ToInvariantString(arguments[0])}'.");
        // Simple functions can declare ordinary parameters named Verbose or OutVariable without enabling common behavior.
        var commonParameters = PowerShellWasmCommonParameters.From(declarations is not null && !advanced
            ? ReadOnlyDictionary<string, object?>.Empty : parameters);
        if (scriptBlock is not null)
        {
            var invocation = new PowerShellWasmCommandContext(executionContext, parameters, arguments, [])
                { NamedArguments = explicitBindings!.Concat(splatBindings!) };
            return new(commonParameters, hasInput => scriptBlock.CreateCommandProcessor(invocation, hasInput, dotSource),
                commandAst.MergedStreams, commandAst.SuppressedStreams);
        }

        if (function is not null)
        {
            return new(commonParameters, hasInput => CreateFunctionProcessor(function, explicitBindings!.Concat(splatBindings!), arguments, hasInput, dotSource, commonParameters),
                commandAst.MergedStreams, commandAst.SuppressedStreams);
        }

        if (command is null)
        {
            throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.CommandNotFound,
                $"Command '{commandName}' is not registered in this browser runtime.", "CommandNotFoundException",
                targetObject: commandName);
        }

        if (isSetVariable && parameters.TryGetValue("Option", out var option))
            parameters["Option"] = SetVariableCommand.BindOptions(executionContext, option);
        var context = new PowerShellWasmCommandContext(executionContext, parameters, arguments, [])
            { NamedArguments = isSelect ? explicitBindings!.Concat(splatBindings!) : null };
        if (repeatedJsonParameter is not null) throw ConvertToJsonCommand.DuplicateParameter(context, repeatedJsonParameter);
        builtIn?.Validate(context);
        if (command is FormatListCommand or FormatTableCommand) FormatCommandUtilities.ValidateProperties(context, command is FormatTableCommand);
        return new(commonParameters, hasInput => command is IPowerShellWasmPipelineCommand incremental
            ? incremental.CreateProcessor(context, hasInput)
            : CreateBufferedProcessor(hasInput, (input, token) => InvokeLegacyCommandAsync(command, context.WithPipelineInput(input), token)),
            commandAst.MergedStreams, commandAst.SuppressedStreams);
    }

    private sealed record UnboundCommandArgument(object? Value);

    private readonly record struct EvaluatedCommandArgument(object? Value, string? Name = null, bool HasValue = false,
        bool IsInline = false, bool IsSplat = false, bool UsesSwitchSyntax = true, string? ForwardedText = null);

    // PipelineOps.SplatEnumerableElement restores only marked parameter tokens. Their following value is a
    // separate argument, even when the original text in $args ended in a colon.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L343-L413
    private List<EvaluatedCommandArgument> ExpandSplatArguments(List<EvaluatedCommandArgument> entries)
    {
        var expanded = new List<EvaluatedCommandArgument>(entries.Count);
        foreach (var entry in entries)
        {
            if (!entry.IsSplat || IsSplatDictionary(entry.Value))
            {
                expanded.Add(entry);
                continue;
            }
            foreach (var item in EnumerateSplatArguments(entry.Value))
            {
                expanded.Add(item is string text && executionContext.GetSplatParameterName(text) is { } name
                    ? new(true, GetSplatBindingName(name), ForwardedText: text)
                    : new(PowerShellWasmOutput.AsCommandArgument(item)));
            }
        }
        return expanded;
    }

    private static bool IsSwitchParameter(ParameterDeclarationAst parameter) =>
        parameter.TypeName is not null && NormalizeCastTypeName(parameter.TypeName) == "switch";

    private Exception CommandBindingError(string? commandName, string id, string message, string type = "ParameterBindingException",
        Exception? inner = null, string? innerType = null) =>
        executionContext.CreateParameterBindingError(commandName, id, type, message, null,
            type is "ParameterBindingArgumentTransformationException" or "ParameterBindingValidationException"
                ? "InvalidData" : "InvalidArgument", inner, innerType);

    private static readonly ParameterDeclarationAst[] CommonParameterDeclarations =
    [
        Common("Verbose", "vb", "switch"), Common("Debug", "db", "switch"),
        Common("ErrorAction", "ea", PowerShellWasmCommonParameters.ActionPreferenceType),
        Common("WarningAction", "wa", PowerShellWasmCommonParameters.ActionPreferenceType),
        Common("InformationAction", "infa", PowerShellWasmCommonParameters.ActionPreferenceType),
        Common("ProgressAction", "proga", PowerShellWasmCommonParameters.ActionPreferenceType),
        Common("ErrorVariable", "ev", "string"), Common("WarningVariable", "wv", "string"), Common("InformationVariable", "iv", "string"),
        Common("OutVariable", "ov", "string"), Common("OutBuffer", "ob", "int"), Common("PipelineVariable", "pv", "string")
    ];

    private static ParameterDeclarationAst Common(string name, string alias, string type) => new(name, type, null, [alias], []);

    // MergedCommandParameterMetadata.GetMatchingParameter gives an exact name/alias priority, then prefers
    // a unique declared prefix over competing common parameter prefixes.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MergedCommandParameterMetadata.cs#L445-L566
    private ParameterDeclarationAst? ResolveParameter(IReadOnlyList<ParameterDeclarationAst>? declarations, string name,
        bool advanced, string? command, BuiltInBinding? builtIn = null)
    {
        if (declarations is null) return null;
        var available = advanced ? declarations.Concat(CommonParameterDeclarations) : declarations;
        var exact = available.FirstOrDefault(parameter => parameter.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
            || parameter.Aliases.Contains(name, StringComparer.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        var matches = available.Where(parameter => parameter.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)
            || parameter.Aliases.Any(alias => alias.StartsWith(name, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (matches.Length <= 1) return matches.FirstOrDefault();
        var declared = matches.Where(declarations.Contains).ToArray();
        if (declared.Length == 1) return declared[0];
        var message = $"Parameter cannot be processed because the parameter name '{name}' is ambiguous. " +
            $"Possible matches include: {string.Join(" ", matches.Select(p => "-" + p.Name))}.";
        throw builtIn?.Error(executionContext, "AmbiguousParameter", message) ?? CommandBindingError(command, "AmbiguousParameter", message);
    }

    private static bool IsCommonSwitch(string name) => name.ToLowerInvariant() is "debug" or "db" or "verbose" or "vb" or "whatif" or "wi";

    private async ValueTask InvokeLegacyCommandAsync(
        IPowerShellWasmCommand command, PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        var capturedOutput = new List<object?>();
        ExceptionDispatchInfo? pending = null;
        using (executionContext.CaptureOutput(capturedOutput))
        {
            try
            {
                await command.InvokeAsync(context, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                pending = ExceptionDispatchInfo.Capture(error);
            }
        }
        try { await executionContext.WriteCapturedOutputAsync(capturedOutput, cancellationToken); }
        catch when (pending is not null) { pending.Throw(); }
        pending?.Throw();
    }

    private static IPowerShellWasmPipelineProcessor CreateBufferedProcessor(
        bool hasInput, Func<IReadOnlyList<object?>, CancellationToken, ValueTask> invoke)
    {
        var input = new List<object?>();
        return new DelegateProcessor(
            _ => ValueTask.CompletedTask,
            (record, token) => { token.ThrowIfCancellationRequested(); input.Add(record); return ValueTask.CompletedTask; },
            token => invoke(hasInput ? input : [], token));
    }

    private sealed record PreparedCommand(PowerShellWasmCommonParameters Common,
        Func<bool, IPowerShellWasmPipelineProcessor> CreateProcessor,
        MergedStreams MergedStreams = MergedStreams.None, MergedStreams SuppressedStreams = MergedStreams.None);

    private sealed class DelegateProcessor(
        Func<CancellationToken, ValueTask> begin,
        Func<object?, CancellationToken, ValueTask>? process = null,
        Func<CancellationToken, ValueTask>? complete = null,
        Func<CancellationToken, ValueTask>? prepare = null) : IPowerShellWasmPipelineProcessor
    {
        public Func<CancellationToken, ValueTask>? Preparation => prepare;
        public ValueTask BeginAsync(CancellationToken token) => begin(token);
        public ValueTask ProcessAsync(object? record, CancellationToken token) => process?.Invoke(record, token) ?? ValueTask.CompletedTask;
        public ValueTask CompleteAsync(CancellationToken token) => complete?.Invoke(token) ?? ValueTask.CompletedTask;
    }

    // Behavioral guidance: native Pipe.Add pushes a record into the next command before its producer resumes.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/Pipe.cs#L393-L425
    // The browser implementation awaits that handoff without worker threads or synchronous task waits.
    private sealed class PipelineStage : IAsyncDisposable
    {
        private readonly PowerShellWasmExecutionContext _context;
        private readonly PowerShellWasmExecutionContext.Activation _caller;
        private readonly PowerShellWasmCommonParameters _common;
        private PowerShellWasmCommonParameters.Invocation? _captures;
        private readonly MergedStreams _mergedStreams;
        private readonly MergedStreams _suppressedStreams;
        private readonly IPowerShellWasmPipelineProcessor _processor;
        private bool _begun;
        private bool _completed;
        internal PipelineStage? Next { get; set; }

        internal PipelineStage(PowerShellWasmExecutionContext context, PowerShellWasmExecutionContext.Activation caller,
            PreparedCommand prepared, bool hasInput)
        {
            _context = context;
            _caller = caller;
            _common = prepared.Common;
            _mergedStreams = prepared.MergedStreams;
            _suppressedStreams = prepared.SuppressedStreams;
            _processor = prepared.CreateProcessor(hasInput);
        }

        // Command-line binding and default expressions see caller preferences and variables. A failed
        // pipeline preparation leaves every stage's common parameter capture variables untouched.
        internal ValueTask PrepareAsync(CancellationToken token) =>
            _processor.Preparation is { } prepare ? prepare(token) : ValueTask.CompletedTask;

        internal async ValueTask InitializeCapturesAsync(CancellationToken token) =>
            _captures = await _common.CreateInvocationAsync(_context, token);

        internal async ValueTask BeginAsync(CancellationToken token)
        {
            if (_begun) return;
            _begun = true;
            await InvokeAsync(_processor.BeginAsync, token);
        }

        internal async ValueTask ProcessAsync(object? record, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (_processor.IsInputComplete) throw new StopUpstreamFlowException(this, _caller.Status?.Failed == true);
            await BeginAsync(token);
            await InvokeAsync(ct => _processor.ProcessAsync(record, ct), token);
            if (_processor.IsInputComplete)
            {
                await CompleteAsync(token);
                throw new StopUpstreamFlowException(this, _caller.Status?.Failed == true);
            }
        }

        internal async ValueTask CompleteAsync(CancellationToken token)
        {
            if (_completed) return;
            _completed = true;
            await InvokeAsync(_processor.CompleteAsync, token);
        }

        private async ValueTask InvokeAsync(Func<CancellationToken, ValueTask> invoke, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var activation = _context.Activate(_caller);
            using var scriptCaller = _context.WithScriptCaller(_caller);
            using var preferences = _common.Apply(_context);
            using var diagnostics = _context.ObserveDiagnostics(_captures!.ObserveDiagnostic);
            using var output = _context.RouteOutput(EmitAsync);
            try { await invoke(token); }
            catch (OperationCanceledException) { throw; }
            catch (ControlFlowException) { throw; }
            catch (Exception error) { _context.RecordException(error); throw; }
        }

        private async ValueTask EmitAsync(object? record, CancellationToken token)
        {
            await _captures!.ObserveOutputAsync(record, token);
            if (PowerShellWasmExecutionContext.TryMergeStream(record, _mergedStreams, out var merged, out var information))
            {
                record = merged;
                if (information) await _captures.ObserveOutputAsync(merged, token);
            }
            if (PowerShellWasmExecutionContext.IsStreamSuppressed(record, _suppressedStreams)) return;
            if (PowerShellWasmExecutionContext.IsStreamRecord(record) || Next is null)
                await _context.WriteToPortAsync(_caller.Output, record, token);
            else await Next.ProcessAsync(record, token);
        }

        public ValueTask DisposeAsync() => _captures?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    // A command keeps its script frame while downstream consumers run in theirs. Each clause uses
    // the current stage's output and error routes. Native ScriptCommandProcessor.DoBegin/RunClause:
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ScriptCommandProcessor.cs#L323-L431
    private IPowerShellWasmPipelineProcessor CreateFunctionProcessor(
        PowerShellWasmScriptFunction function, IEnumerable<KeyValuePair<string, object?>> parameters,
        IReadOnlyList<object?> arguments, bool hasInput, bool dotSource, PowerShellWasmCommonParameters? common = null,
        PowerShellWasmExecutionContext.VariableFrame? closure = null)
    {
        var body = function.Body;
        var parameterSets = body.UsesCmdletBinding ? new ParameterSetSelection(function.Parameters, body.DefaultParameterSetName) : null;
        var end = body.HasNamedBlocks ? body.EndBlock : body;
        var input = new ArrayList();
        PowerShellWasmExecutionContext.VariableFrame? frame = null;
        PipelineParameterBinding? binding = null;

        async ValueTask InitializeAsync(CancellationToken token)
        {
            if (frame is not null) return;
            using var captured = closure is null ? null : executionContext.EnterFrame(closure);
            // Dot-sourcing preserves caller variables and functions while isolating invocation automatics.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ScriptCommandProcessor.cs#L625-L659
            using var scope = dotSource ? executionContext.WithTemporaryVariables(
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["_"] = executionContext.GetRawVariable("_"), ["args"] = executionContext.GetRawVariable("args"),
                    ["PSCmdlet"] = executionContext.GetRawVariable("PSCmdlet"),
                    ["input"] = executionContext.GetRawVariable("input"), ["PSBoundParameters"] = executionContext.GetRawVariable("PSBoundParameters")
                }) : executionContext.WithScriptScope(new Dictionary<string, object?>(), function.LocalTypes);
            executionContext.CurrentFrame.ScriptCommandName = function.Name is "&" or "." ? null : function.Name;
            // Simple functions publish PSBoundParameters only after their defaults have run.
            // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/ScriptCommandProcessor.cs#L629-L639
            var locals = await CreateParameterLocalsAsync(function.Parameters, parameters, arguments, null,
                bindInputToFirstParameter: false, variables: null, token, (parameter, value) =>
                    executionContext.SetParameterVariable(parameter, value,
                        retainConstraint: !dotSource && !PowerShellWasmExecutionContext.IsRootScopedParameter(parameter.Name)), function.Name,
                function.Body.UsesCmdletBinding ? function.Body.PositionalBinding : null, common, hasPipelineInput: hasInput, parameterSets: parameterSets);
            executionContext.SetVariable("args", locals["args"]);
            if (parameterSets is null) executionContext.SetVariable("PSBoundParameters", locals["PSBoundParameters"]);
            binding = CreatePipelineParameterBinding(function, locals, parameterSets);
            // Command preferences take effect for record binding and the body after command-line
            // arguments and defaults have bound successfully in the caller's preference environment.
            using var preferences = body.UsesCmdletBinding ? common?.Apply(executionContext) : null;
            frame = executionContext.CurrentFrame;
        }

        async ValueTask RunClauseAsync(ScriptAst clause, bool isEnd, CancellationToken token)
        {
            // Simple functions consume an enumerator. Advanced functions expose a reusable list in begin/process
            // and an array in end, matching the compiled script cmdlet's DoProcessRecord/DoEndProcessing.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/CompiledScriptBlock.cs#L2217-L2282
            object clauseInput = body.UsesCmdletBinding ? (isEnd ? input.ToArray() : input) : input.GetEnumerator();
            executionContext.SetVariable("input", clauseInput);
            try { await ExecuteScriptAsync(clause, token); }
            catch (ReturnFlowException) { } // Return exits only the active clause.
        }

        async ValueTask BeginAsync(CancellationToken token)
        {
            if (body.BeginBlock is null) return;
            await InitializeAsync(token);
            using var active = executionContext.EnterFrame(frame!);
            await RunClauseAsync(body.BeginBlock, isEnd: false, token);
        }

        async ValueTask ProcessAsync(object? record, CancellationToken token)
        {
            var value = PowerShellWasmPipelineValue.Unwrap(record);
            if (body.ProcessBlock is null && binding is null)
            {
                if (end is not null) input.Add(value);
                return;
            }
            await InitializeAsync(token);
            using var active = executionContext.EnterFrame(frame!);
            var variables = PowerShellWasmPipelineValue.GetVariables(record);
            using var recordScope = variables.Count == 0 ? null : executionContext.WithTemporaryVariables(variables);
            if (binding is not null && !await BindPipelineRecordAsync(binding, value, token)) return;
            input.Add(value);
            if (body.ProcessBlock is null) return;
            executionContext.SetVariable("_", value);
            await RunClauseAsync(body.ProcessBlock, isEnd: false, token);
            input.Clear();
        }

        async ValueTask CompleteAsync(CancellationToken token)
        {
            if (end is null && (hasInput || body.ProcessBlock is null)) return;
            await InitializeAsync(token);
            using var active = executionContext.EnterFrame(frame!);
            if (!hasInput && body.ProcessBlock is { } process)
            {
                executionContext.SetVariable("_", null);
                await RunClauseAsync(process, isEnd: false, token);
                input.Clear();
            }
            if (end is not null) await RunClauseAsync(end, isEnd: true, token);
        }

        // Basic function defaults are lazy until the first executing clause. Advanced command binding finishes
        // before upstream begin, including when the pipeline later produces zero records.
        return new DelegateProcessor(BeginAsync, ProcessAsync, CompleteAsync, body.UsesCmdletBinding ? InitializeAsync : null);
    }

    // PipelineOps.Splat enumerates the original entries before binding. Raw keys with the same spelling may coexist.
    // PSWasm represents custom-object properties with a dictionary internally, but splats the object as a scalar.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L343-L398
    private static bool IsSplatDictionary(object? value) =>
        value is not PowerShellWasmCustomObject &&
        value is IDictionary or IReadOnlyDictionary<string, object?> or IDictionary<string, object?>;

    // Registered host commands may supply managed string-keyed maps implementing only a generic dictionary interface.
    private static IEnumerable<KeyValuePair<string, object?>> GetSplatParameters(object value) =>
        value is IDictionary dictionary ? EnumerateEntries(dictionary) : (IEnumerable<KeyValuePair<string, object?>>)value;

    private static IEnumerable<KeyValuePair<string, object?>> EnumerateEntries(IDictionary dictionary)
    {
        foreach (DictionaryEntry entry in dictionary)
            yield return new(entry.Key.ToString() ?? string.Empty, entry.Value);
    }

    private static IEnumerable<object?> EnumerateSplatArguments(object? value)
    {
        if (value is IEnumerable enumerable and not PowerShellWasmCustomObject)
        {
            foreach (var item in enumerable) yield return item;
        }
        else yield return value;
    }

    // GetMatchingParameter removes one leading dash only for lookup; forwarded names retain their raw spelling.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MergedCommandParameterMetadata.cs#L445-L468
    private static string GetSplatBindingName(string name) =>
        name.Length > 0 && PowerShellWasmNumericLiteral.IsDash(name[0]) ? name[1..] : name;

    // GetParameterText preserves raw spelling in $args and inserts a missing colon before any trailing whitespace.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L417-L439
    private static string GetSplatParameterText(string name)
    {
        var end = name.AsSpan().TrimEnd().Length;
        return "-" + (end == 0 || name[end - 1] == ':' ? name : name.Insert(end, ":"));
    }

    private async ValueTask<object?> EvaluateExpressionAsync(ExpressionAst expression, CancellationToken cancellationToken)
    {
        switch (expression)
        {
            case BareWordExpressionAst bareWord:
                return bareWord.Value;
            case RedirectedExpressionAst redirected:
                return await EvaluateRedirectedExpressionAsync(redirected, cancellationToken);
            case NumberExpressionAst number:
                return number.Value;
            case StringExpressionAst text:
                return text.IsExpandable ? await ExpandStringAsync(text, cancellationToken) : text.Value;
            case CommandStringExpressionAst text:
                var argument = new StringBuilder();
                foreach (var part in text.Parts)
                    argument.Append(ToExpandableString(await EvaluateExpressionAsync(part, cancellationToken)));
                return argument.ToString();
            case VariableExpressionAst variable:
                return variable.IsEnvironment
                    ? executionContext.GetEnvironmentVariable(variable.Name) ?? string.Empty
                    : EvaluateVariable(variable.Name);
            case AssignmentExpressionAst assignment:
                return await EvaluateAssignmentAsync(assignment, cancellationToken);
            case ParallelAssignmentExpressionAst assignment:
                var parallelValue = assignment.Value is StatementExpressionAst statementValue
                    ? await EvaluateStatementExpressionAsync(statementValue.Statement, cancellationToken, flushOnControlFlow: false)
                    : await EvaluateExpressionAsync(assignment.Value, cancellationToken);
                return await AssignParallelAsync(assignment.VariableNames, parallelValue, cancellationToken);
            case SettableAssignmentExpressionAst assignment:
                return await EvaluateSettableAssignmentAsync(
                    assignment.Target, () => EvaluateExpressionAsync(assignment.Value, cancellationToken), cancellationToken);
            case CompoundAssignmentExpressionAst assignment:
                return await EvaluateCompoundAssignmentAsync(
                    assignment.VariableName,
                    assignment.Operator,
                    assignment.Value,
                    cancellationToken);
            case SettableCompoundAssignmentExpressionAst assignment:
                return await EvaluateSettableCompoundAssignmentAsync(
                    assignment.Target,
                    assignment.Operator,
                    assignment.Value,
                    cancellationToken);
            case HashtableExpressionAst hashtable:
                return await EvaluateHashtableAsync(hashtable, cancellationToken);
            case TypedHashtableExpressionAst typedHashtable:
                return await EvaluateTypedHashtableAsync(typedHashtable, cancellationToken);
            case ArrayExpressionAst array:
                return await EvaluateArrayAsync(array, cancellationToken);
            case ArraySubexpressionAst arraySubexpression:
                return await EvaluateArraySubexpressionAsync(arraySubexpression, cancellationToken);
            case SubexpressionAst subexpression:
                return await EvaluateScriptExpressionAsync(subexpression.Script, cancellationToken);
            case ScriptBlockExpressionAst scriptBlock:
                return CreateScriptBlock(scriptBlock);
            case ParenthesizedExpressionAst parenthesized:
                return await EvaluateExpressionAsync(parenthesized.Expression, cancellationToken);
            case StatementExpressionAst statement:
                return await EvaluateStatementExpressionAsync(statement.Statement, cancellationToken);
            case ScriptExpressionAst script:
                return await EvaluateScriptExpressionAsync(script.Script, cancellationToken);
            case TypeLiteralExpressionAst typeLiteral:
                return PowerShellWasmDotNetBridge.ResolveType(typeLiteral.TypeName);
            case CastExpressionAst cast:
                return await EvaluateCastAsync(cast, cancellationToken);
            case MemberAccessExpressionAst member:
                return await EvaluateMemberAccessAsync(member, cancellationToken);
            case ComputedMemberAccessExpressionAst member:
                return await EvaluateComputedMemberAccessAsync(member, cancellationToken);
            case NullConditionalMemberAccessExpressionAst member:
                return await EvaluateNullConditionalMemberAccessAsync(member, cancellationToken);
            case StaticMemberAccessExpressionAst member:
                return await EvaluateStaticMemberAccessAsync(member, cancellationToken);
            case MethodInvocationExpressionAst invocation:
                return await EvaluateMethodInvocationAsync(invocation, cancellationToken);
            case IndexExpressionAst index:
                return await EvaluateIndexAsync(index, cancellationToken);
            case UnaryExpressionAst unary:
                return await EvaluateUnaryAsync(unary, cancellationToken);
            case IncrementExpressionAst increment:
                return await EvaluateIncrementAsync(increment.Target, increment.Delta, increment.IsPrefix, cancellationToken);
            case TernaryExpressionAst ternary:
                return await EvaluateTernaryAsync(ternary, cancellationToken);
            case BinaryExpressionAst binary:
                return await EvaluateBinaryAsync(binary, cancellationToken);
            default:
                return null;
        }
    }

    private async ValueTask<object?> EvaluateRedirectedExpressionAsync(RedirectedExpressionAst redirected, CancellationToken token)
    {
        var output = new List<object?>();
        var caller = executionContext.CurrentOutputPort;
        using var route = executionContext.RouteOutput((record, ct) =>
        {
            if (PowerShellWasmExecutionContext.TryMergeStream(record, redirected.Streams, out var merged, out _))
                record = merged;
            if (PowerShellWasmExecutionContext.IsStreamSuppressed(record, redirected.SuppressedStreams)) return ValueTask.CompletedTask;
            if (PowerShellWasmExecutionContext.IsStreamRecord(record))
                return executionContext.WriteToPortAsync(caller, record, ct);
            output.Add(record);
            return ValueTask.CompletedTask;
        });
        var expression = redirected.Expression;
        while (expression is ParenthesizedExpressionAst group) expression = group.Expression;
        // Send the clause's records to their designated pipes as they arrive, retaining mixed-stream order.
        switch (expression)
        {
            case SubexpressionAst sub: await ExecuteScriptAsync(sub.Script, token); break;
            case StatementExpressionAst statement: await ExecuteStatementAsync(statement.Statement, [], token); break;
            case ScriptExpressionAst script: await ExecuteScriptAsync(script.Script, token); break;
            default:
                await executionContext.WriteExpressionOutputAsync(await EvaluateExpressionAsync(expression, token), token);
                break;
        }
        return ToCapturedExpressionValue(output);
    }

    private object? EvaluateVariable(string name) =>
        name.ToLowerInvariant() switch
        {
            "true" => true,
            "false" => false,
            "null" => null,
            _ => executionContext.GetRawVariable(name)
        };

    private async ValueTask<object?> EvaluateAssignmentAsync(AssignmentExpressionAst assignment, CancellationToken cancellationToken)
    {
        var value = await EvaluateExpressionAsync(assignment.Value, cancellationToken);
        return await executionContext.AssignVariableAsync(assignment.VariableName, value, cancellationToken);
    }

    // Behavioral guidance: Compiler's assignable values cache receivers/keys; index assignment evaluates the RHS first.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L6823-L6885
    // Browser-safe adaptation: capture existing variable/dictionary/list accessors, without dynamic binders or reflection.
    private async ValueTask<object?> EvaluateSettableAssignmentAsync(
        ExpressionAst target,
        Func<ValueTask<object?>> evaluateValue,
        CancellationToken cancellationToken)
    {
        target = UnwrapAssignmentTarget(target);
        if (target is ArrayExpressionAst arrayTarget)
            return await AssignArrayTargetsAsync(arrayTarget, await evaluateValue(), cancellationToken);
        // Plain member assignment captures its receiver/name before the value; index assignment evaluates the value first.
        var untypedTarget = target;
        while (untypedTarget is CastExpressionAst cast) untypedTarget = UnwrapAssignmentTarget(cast.Operand);
        AssignmentTarget? location = untypedTarget is MemberAccessExpressionAst or ComputedMemberAccessExpressionAst
            ? await ResolveAssignmentTargetAsync(target, cancellationToken)
            : null;
        var value = await evaluateValue();
        location ??= await ResolveAssignmentTargetAsync(target, cancellationToken);
        return await location.Value.Write(value);
    }

    private async ValueTask<object?[]> AssignArrayTargetsAsync(ArrayExpressionAst targets, object? value, CancellationToken token)
    {
        var values = Enumerate(value).ToArray();
        var assigned = new object?[targets.Items.Count];
        for (var i = 0; i < targets.Items.Count; i++)
        {
            var item = i >= values.Length ? null : i == targets.Items.Count - 1 && values.Length > targets.Items.Count
                ? values.Skip(i).ToArray() : values[i];
            var target = UnwrapAssignmentTarget(targets.Items[i]);
            if (target is ArrayExpressionAst nested) await AssignArrayTargetsAsync(nested, item, token);
            else await (await ResolveAssignmentTargetAsync(target, token)).Write(item);
            assigned[i] = item;
        }
        return assigned;
    }

    private static ExpressionAst UnwrapAssignmentTarget(ExpressionAst target)
    {
        while (target is ParenthesizedExpressionAst parenthesized) target = parenthesized.Expression;
        return target;
    }

    private async ValueTask<object?> EvaluateCompoundAssignmentAsync(
        string variableName,
        PowerShellWasmBinaryOperator op,
        ExpressionAst expression,
        CancellationToken cancellationToken)
    {
        var left = EvaluateVariableAssignmentTarget(variableName, expression);
        if (op == PowerShellWasmBinaryOperator.NullCoalesce && PowerShellWasmOutput.AsNull(left) is not null)
        {
            return await executionContext.AssignVariableAsync(variableName, left, cancellationToken);
        }

        var right = await EvaluateExpressionAsync(expression, cancellationToken);
        var value = op == PowerShellWasmBinaryOperator.NullCoalesce
            ? right
            : ApplyBinaryOperator(left, op, right);
        return await executionContext.AssignVariableAsync(variableName, value, cancellationToken);
    }

    private async ValueTask<object?> EvaluateSettableCompoundAssignmentAsync(
        ExpressionAst target,
        PowerShellWasmBinaryOperator op,
        ExpressionAst expression,
        CancellationToken cancellationToken)
    {
        var location = await ResolveAssignmentTargetAsync(target, cancellationToken, compoundValue: expression);
        var left = location.Read();
        if (op == PowerShellWasmBinaryOperator.NullCoalesce && PowerShellWasmOutput.AsNull(left) is not null)
        {
            // PowerShell skips the right operand, but still assigns through the captured target (which may be read-only).
            return await location.Write(left);
        }

        var right = await EvaluateExpressionAsync(expression, cancellationToken);
        var value = op == PowerShellWasmBinaryOperator.NullCoalesce
            ? right
            : ApplyBinaryOperator(left, op, right);
        return await location.Write(value);
    }

    private object? EvaluateVariableAssignmentTarget(string variableName, ExpressionAst? compoundValue = null)
    {
        if (variableName.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            return executionContext.GetEnvironmentVariable(variableName[4..]) ?? string.Empty;
        }

        return executionContext.ReadAssignmentVariable(variableName, compoundValue);
    }

    private async ValueTask<object?> EvaluateIncrementAsync(
        ExpressionAst target,
        int delta,
        bool isPrefix,
        CancellationToken cancellationToken)
    {
        var location = await ResolveAssignmentTargetAsync(target, cancellationToken);
        var current = location.Read();
        var updated = IncrementNumber(current, delta);
        await location.Write(updated);
        return isPrefix ? updated : PowerShellWasmOutput.AsNull(current) ?? 0;
    }

    // Behavioral guidance: ReduceAssignment reuses an assignable value for the read/write, including ??= write-back.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L979-L1008
    private readonly record struct AssignmentTarget(Func<object?> Read, Func<object?, ValueTask<object?>> Write);

    private async ValueTask<AssignmentTarget> ResolveAssignmentTargetAsync(
        ExpressionAst target,
        CancellationToken cancellationToken, bool useVariableAttributes = false, ExpressionAst? compoundValue = null)
    {
        target = UnwrapAssignmentTarget(target);
        if (target is CastExpressionAst)
        {
            var attributes = new List<CastExpressionAst>();
            while (target is CastExpressionAst cast)
            {
                attributes.Add(cast);
                target = cast.Operand;
            }
            var throughParentheses = target is ParenthesizedExpressionAst;
            target = UnwrapAssignmentTarget(target);
            // A cast just inside these parentheses reduces to its variable only when the local slot is optimized.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/ast.cs#L7970-L7981
            if (throughParentheses && target is CastExpressionAst { Operand: VariableExpressionAst nested } nestedCast &&
                !nested.IsEnvironment && executionContext.HasOptimizedVariable(nested.Name, nestedCast))
                target = nested;
            if (target is VariableExpressionAst { IsEnvironment: false } typedVariable)
            {
                object? ReadVariable() => executionContext.ReadAssignmentVariable(typedVariable.Name, compoundValue);
                return new AssignmentTarget(
                    () => throughParentheses ? ConvertTargetValue(ReadVariable()) : ReadVariable(),
                    value => executionContext.SetTypedVariableAsync(typedVariable.Name, value, attributes, throughParentheses || useVariableAttributes, cancellationToken));
            }
            var inner = await ResolveAssignmentTargetAsync(target, cancellationToken, throughParentheses, compoundValue);
            return new AssignmentTarget(throughParentheses ? () => ConvertTargetValue(inner.Read()) : inner.Read,
                value => inner.Write(ConvertTargetValue(value)));

            object? ConvertTargetValue(object? value)
            {
                foreach (var attribute in attributes.AsEnumerable().Reverse())
                    if (attribute.Validation is null) value = executionContext.ConvertOptimizedValue(attribute.TypeName, value);
                return value;
            }
        }
        switch (target)
        {
            case VariableExpressionAst variable:
                if (variable.IsEnvironment)
                {
                    return new AssignmentTarget(
                        () => executionContext.GetEnvironmentVariable(variable.Name) ?? string.Empty,
                        value => { executionContext.SetEnvironmentVariable(variable.Name, value is null ? null : ToInvariantString(value)); return ValueTask.FromResult(value); });
                }
                return new AssignmentTarget(
                    () => executionContext.ReadAssignmentVariable(variable.Name, compoundValue),
                    value => executionContext.AssignVariableAsync(variable.Name, value, cancellationToken));
            case MemberAccessExpressionAst member:
            {
                var receiver = await EvaluateExpressionAsync(member.Target, cancellationToken);
                return new AssignmentTarget(
                    () => EvaluateMemberAccess(receiver, member.MemberName), value => SetMemberValueAsync(receiver, member.MemberName, value, cancellationToken));
            }
            case ComputedMemberAccessExpressionAst { NullConditional: false } member:
            {
                var receiver = await EvaluateExpressionAsync(member.Target, cancellationToken);
                var name = ToInvariantString(await EvaluateExpressionAsync(member.MemberName, cancellationToken));
                return new AssignmentTarget(
                    () => EvaluateMemberAccess(receiver, name), value => SetMemberValueAsync(receiver, name, value, cancellationToken));
            }
            case IndexExpressionAst { NullConditional: false } index:
            {
                var receiver = await EvaluateExpressionAsync(index.Target, cancellationToken);
                var key = await EvaluateExpressionAsync(index.Index, cancellationToken);
                var keyOnly = HasObjectIndexConstraint(index.Index);
                var multipleIndexes = index.Index is ArrayExpressionAst { Items.Count: > 1 };
                return new AssignmentTarget(() => EvaluateIndex(receiver, key, keyOnly, multipleIndexes),
                    value => { SetIndexValue(receiver, key, value, keyOnly, multipleIndexes); return ValueTask.FromResult(value); });
            }
            default:
                throw new InvalidOperationException("Only variables, members, and indexers can be assigned in this browser-safe runtime.");
        }
    }

    private async ValueTask<PowerShellWasmHashtable> EvaluateHashtableAsync(
        HashtableExpressionAst hashtable,
        CancellationToken cancellationToken)
    {
        var result = new PowerShellWasmHashtable();
        await PopulateDictionaryAsync(result, hashtable, cancellationToken);
        return result;
    }

    // Behavioral guidance: literal keys retain their types and values are evaluated before duplicate validation.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L6520-L6547
    // Browser adaptation uses BCL dictionaries with the same case-insensitive string comparer, without ETS.
    private async ValueTask PopulateDictionaryAsync(IDictionary result, HashtableExpressionAst hashtable,
        CancellationToken cancellationToken)
    {
        foreach (var entry in hashtable.Entries)
        {
            var key = PowerShellWasmOutput.AsNull(await EvaluateExpressionAsync(entry.Key, cancellationToken));
            var value = await EvaluateExpressionAsync(entry.Value, cancellationToken);
            if (key is null)
                throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                    "A null key is not allowed in a hash literal.", "InvalidNullKey", targetObject: result);
            if (result.Contains(key))
                throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                    $"Duplicate keys '{ToInvariantString(key)}' are not allowed in hash literals.", "DuplicateKeyInHashLiteral",
                    targetObject: result);
            result.Add(key, value);
        }
    }

    private async ValueTask<object> EvaluateTypedHashtableAsync(
        TypedHashtableExpressionAst typedHashtable,
        CancellationToken cancellationToken)
    {
        if (!IsSupportedTypedHashtable(typedHashtable.TypeName))
        {
            throw new InvalidOperationException(
                $"Typed hashtable literal [{typedHashtable.TypeName}]@{{}} is not available in this browser-safe runtime.");
        }

        var typeName = typedHashtable.TypeName.Trim();
        var custom = typeName.Equals("pscustomobject", StringComparison.OrdinalIgnoreCase);
        if (custom || typeName.Equals("ordered", StringComparison.OrdinalIgnoreCase))
        {
            var values = new OrderedDictionary(StringComparer.OrdinalIgnoreCase);
            await PopulateDictionaryAsync(values, typedHashtable.Hashtable, cancellationToken);
            return custom ? new PowerShellWasmCustomObject(values) : values;
        }
        var table = await EvaluateHashtableAsync(typedHashtable.Hashtable, cancellationToken);
        return CastObjectExpression(typeName, table)!;
    }

    private static bool IsSupportedTypedHashtable(string typeName)
    {
        var normalized = typeName.Trim();
        return normalized.Equals("ordered", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("hashtable", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("System.Collections.Hashtable", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("Collections.Specialized.OrderedDictionary", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("System.Collections.Specialized.OrderedDictionary", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("pscustomobject", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("psobject", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("System.Management.Automation.PSCustomObject", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("System.Management.Automation.PSObject", StringComparison.OrdinalIgnoreCase);
    }

    private async ValueTask<object?[]> EvaluateArrayAsync(ArrayExpressionAst array, CancellationToken cancellationToken)
    {
        var result = new object?[array.Items.Count];
        for (var i = 0; i < array.Items.Count; i++)
        {
            result[i] = await EvaluateExpressionAsync(array.Items[i], cancellationToken);
        }

        return result;
    }

    private async ValueTask<object?[]> EvaluateArraySubexpressionAsync(
        ArraySubexpressionAst array,
        CancellationToken cancellationToken)
    {
        // Compiler.VisitArrayExpression directly evaluates a single pure expression, including ++/--.
        // https://github.com/PowerShell/PowerShell/blob/v7.5.2/src/System.Management.Automation/engine/parser/Compiler.cs#L5891-L5935
        // Multi-statement arrays and $() retain the ordinary statement-output suppression below.
        if (array.Script.Statements is [ExpressionStatementAst expression])
        {
            var value = await EvaluateOutputExpressionAsync(expression.Expression, cancellationToken);
            if (PowerShellWasmOutput.IsNoOutput(value)) return [];
            if (value is object?[] values) return values;
            return value is (IEnumerable or IEnumerator) and not string and not System.Collections.IDictionary
                and not IReadOnlyDictionary<string, object?> ? Enumerate(value).ToArray() : [value];
        }

        var output = new List<object?>();
        using (executionContext.CaptureOutput(output, captureStreams: false))
        {
            await ExecuteScriptAsync(array.Script, cancellationToken);
        }

        return executionContext.GetCapturedOutput(output).ToArray();
    }

    private async ValueTask ExecuteExpressionOutputAsync(ExpressionAst expression, CancellationToken cancellationToken)
    {
        await executionContext.WriteExpressionOutputAsync(
            await EvaluateOutputExpressionAsync(expression, cancellationToken), cancellationToken);
    }

    private async ValueTask<object?> EvaluateOutputExpressionAsync(ExpressionAst expression, CancellationToken cancellationToken)
    {
        var unwrapped = expression;
        while (unwrapped is ParenthesizedExpressionAst parenthesized) unwrapped = parenthesized.Expression;
        // A standalone captured pipeline retains partial success output on failure. In an operand or argument it does not.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/ast.cs#L7364-L7397
        return unwrapped switch
        {
            StatementExpressionAst statement => await EvaluateStatementExpressionAsync(statement.Statement, cancellationToken,
                flushOnError: true),
            SubexpressionAst subexpression => await EvaluateScriptExpressionAsync(subexpression.Script, cancellationToken,
                flushOnError: true),
            ScriptExpressionAst script => await EvaluateScriptExpressionAsync(script.Script, cancellationToken, flushOnError: true),
            ArraySubexpressionAst array => await EvaluateArraySubexpressionAsync(array, cancellationToken),
            _ => await EvaluateExpressionAsync(expression, cancellationToken)
        };
    }

    private async ValueTask<object?> EvaluateStatementExpressionAsync(
        StatementAst statement,
        CancellationToken cancellationToken,
        bool flushOnControlFlow = true,
        bool flushOnError = false)
    {
        var output = await CaptureExpressionOutputAsync(
            () => ExecuteStatementAsync(statement, [], cancellationToken), cancellationToken, flushOnControlFlow, flushOnError);
        return ToCapturedExpressionValue(output);
    }

    private async ValueTask<object?> EvaluateScriptExpressionAsync(
        ScriptAst script,
        CancellationToken cancellationToken,
        bool flushOnError = false)
    {
        var output = await CaptureExpressionOutputAsync(() => ExecuteScriptAsync(script, cancellationToken), cancellationToken,
            flushOnError: flushOnError);
        return ToCapturedExpressionValue(output);
    }

    // Assignment-style captures flush on return/break/continue, but discard partial output for an error.
    // Enumerable and command-condition captures deliberately do not flush; upstream stopping remains independent.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L2250-L2340
    private async ValueTask<IReadOnlyList<object?>> CaptureExpressionOutputAsync(
        Func<ValueTask> execute, CancellationToken cancellationToken, bool flushOnControlFlow = true, bool flushOnError = false)
    {
        var output = new List<object?>();
        try
        {
            using (executionContext.CaptureOutput(output, captureStreams: false)) await execute();
        }
        catch (ControlFlowException flow) when (flushOnControlFlow && flow is not StopUpstreamFlowException)
        {
            await executionContext.WriteCapturedOutputAsync(output, cancellationToken);
            throw;
        }
        catch (Exception error) when (flushOnError && error is not (ControlFlowException or OperationCanceledException))
        {
            await executionContext.WriteCapturedOutputAsync(output, cancellationToken);
            throw;
        }
        return executionContext.GetCapturedOutput(output);
    }

    private static object? ToCapturedExpressionValue(IReadOnlyList<object?> output) =>
        output.Count switch
        {
            0 => PowerShellWasmOutput.NoOutput,
            1 => output[0],
            _ => output.ToArray()
        };

    private PowerShellWasmScriptBlock CreateScriptBlock(ScriptBlockExpressionAst scriptBlock,
        PowerShellWasmExecutionContext.VariableFrame? closure = null)
    {
        PowerShellWasmVariableAnalysis.LocalSlots? localTypes = null;
        async ValueTask ExecuteBodyAsync(
            object? input,
            IReadOnlyList<object?>? arguments,
            IReadOnlyDictionary<string, object?>? variables,
            PowerShellWasmScriptBlockInvocation invocation,
            CancellationToken cancellationToken)
        {
            // Cmdlet callbacks use their command caller. Language constructs invoke from the active script scope.
            using var callerScope = invocation is PowerShellWasmScriptBlockInvocation.Collection or PowerShellWasmScriptBlockInvocation.SwitchPredicate
                or PowerShellWasmScriptBlockInvocation.ReplaceEvaluator or PowerShellWasmScriptBlockInvocation.SplitPredicate
                or PowerShellWasmScriptBlockInvocation.Validation or PowerShellWasmScriptBlockInvocation.DelayBinding
                ? null : executionContext.EnterScriptCaller();
            using var captured = closure is null ? null : executionContext.EnterFrame(closure);
            if (invocation == PowerShellWasmScriptBlockInvocation.Host)
            {
                var locals = await CreateParameterLocalsAsync(scriptBlock.Body.Parameters, null, arguments ?? [], input,
                    bindInputToFirstParameter: arguments is null, variables, cancellationToken,
                    positionalBinding: scriptBlock.Body.UsesCmdletBinding ? scriptBlock.Body.PositionalBinding : null,
                    parameterSets: scriptBlock.Body.UsesCmdletBinding ? new(scriptBlock.Body.Parameters, scriptBlock.Body.DefaultParameterSetName) : null);
                using var variableScope = executionContext.WithTemporaryVariables(locals);
                using var pipelineScope = executionContext.WithPipelineItem(input);
                executionContext.SetParameterConstraints(scriptBlock.Body.Parameters);
                await ExecuteStatementsAsync(cancellationToken);
                return;
            }

            // Cmdlet callbacks run in caller scope with a one-record input array; collection methods inherit input.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/InternalCommands.cs#L919-L934
            // Calculated properties instead use a child scope; none of these callbacks implicitly bind $_ as an argument.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/FormatAndOutput/common/Utilities/Mshexpression.cs#L310-L325
            var callbackLocals = variables is null ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, object?>(variables, StringComparer.OrdinalIgnoreCase);
            callbackLocals["args"] = executionContext.GetRawVariable("args");
            callbackLocals["PSBoundParameters"] = executionContext.GetRawVariable("PSBoundParameters");
            callbackLocals["_"] = PowerShellWasmOutput.IsNoOutput(input) ? executionContext.GetRawVariable("_") : input;
            callbackLocals["input"] = invocation switch
            {
                PowerShellWasmScriptBlockInvocation.ForEachProcess or PowerShellWasmScriptBlockInvocation.WhereFilter => new object?[] { input },
                PowerShellWasmScriptBlockInvocation.SplitPredicate => Array.Empty<object?>().GetEnumerator(),
                PowerShellWasmScriptBlockInvocation.Validation => Array.Empty<object?>().GetEnumerator(),
                PowerShellWasmScriptBlockInvocation.DelayBinding => input,
                PowerShellWasmScriptBlockInvocation.ForEachBeginEnd or PowerShellWasmScriptBlockInvocation.Delegate
                    => Array.Empty<object?>(),
                _ => executionContext.GetRawVariable("input")
            };

            // List action delegates also use a fresh child scope, with the item passed as an argument and inherited $_.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/lang/scriptblock.cs#L757-L810
            var childScope = invocation is PowerShellWasmScriptBlockInvocation.CalculatedProperty
                or PowerShellWasmScriptBlockInvocation.Delegate or PowerShellWasmScriptBlockInvocation.SplitPredicate
                or PowerShellWasmScriptBlockInvocation.SwitchPredicate or PowerShellWasmScriptBlockInvocation.Validation
                or PowerShellWasmScriptBlockInvocation.DelayBinding;
            HashSet<string>? existingValidatedParameters = null;
            foreach (var parameter in scriptBlock.Body.Parameters)
            {
                var rootScoped = PowerShellWasmExecutionContext.IsRootScopedParameter(parameter.Name);
                if ((!childScope || rootScoped) && parameter.ValidationRules.Count != 0 && executionContext.HasParameterVariable(parameter.Name))
                    (existingValidatedParameters ??= new(StringComparer.OrdinalIgnoreCase)).Add(parameter.Name);
                if (childScope || rootScoped) continue;
                var name = PowerShellWasmExecutionContext.GetParameterVariableName(parameter.Name);
                if (!executionContext.HasVariableInCurrentScope(name) && !callbackLocals.ContainsKey(name))
                    callbackLocals[name] = executionContext.GetRawVariable(parameter.Name);
            }
            using var callbackScope = childScope ? executionContext.WithScriptScope(callbackLocals,
                localTypes ??= PowerShellWasmVariableAnalysis.Analyze(scriptBlock.Body))
                : executionContext.WithTemporaryVariables(callbackLocals);
            var boundNames = new List<string>();
            var parameterBackups = new List<IDisposable>();
            try
            {
                await BindCallbackParametersAsync(scriptBlock.Body.Parameters, arguments ?? [], boundNames,
                    childScope ? null : parameterBackups, existingValidatedParameters,
                    invocation == PowerShellWasmScriptBlockInvocation.Delegate, cancellationToken);
                await ExecuteStatementsAsync(cancellationToken);
            }
            catch (Exception error) when (invocation is PowerShellWasmScriptBlockInvocation.ForEachProcess
                or PowerShellWasmScriptBlockInvocation.ForEachBeginEnd or PowerShellWasmScriptBlockInvocation.WhereFilter)
            {
                PowerShellWasmExecutionContext.QualifyVariableCommandError(error,
                    invocation == PowerShellWasmScriptBlockInvocation.WhereFilter ? "WhereObjectCommand" : "ForEachObjectCommand");
                throw;
            }
            finally
            {
                executionContext.ClearParameterConstraints(boundNames);
                foreach (var backup in parameterBackups) backup.Dispose();
            }
        }

        async ValueTask ExecuteStatementsAsync(CancellationToken cancellationToken)
        {
            // A callback invokes a single process or end clause. Command invocation (& or .) runs the lifecycle.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/CompiledScriptBlock.cs#L1371-L1395
            var body = scriptBlock.Body;
            if (body.BeginBlock is not null || (body.ProcessBlock is not null && body.EndBlock is not null))
                throw new InvalidOperationException("The script block cannot be invoked because it contains more than one clause.");
            var clause = body.ProcessBlock ?? body.EndBlock ?? body;
            try
            {
                foreach (var statement in clause.Statements)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await ExecuteStatementWithStatusAsync(statement, [], cancellationToken);
                }
            }
            catch (ReturnFlowException)
            {
            }
        }

        async ValueTask<IReadOnlyList<object?>> InvokeCoreAsync(
            object? input, IReadOnlyList<object?>? arguments, IReadOnlyDictionary<string, object?>? variables,
            PowerShellWasmScriptBlockInvocation invocation, bool captureStreams, CancellationToken cancellationToken)
        {
            var output = new List<object?>();
            using var outputScope = executionContext.CaptureOutput(output, captureStreams);
            await ExecuteBodyAsync(input, arguments, variables, invocation, cancellationToken);
            return captureStreams ? output : executionContext.GetCapturedOutput(output);
        }

        ValueTask<IReadOnlyList<object?>> InvokeAsync(
            object? input,
            IReadOnlyList<object?>? arguments,
            IReadOnlyDictionary<string, object?>? variables,
            PowerShellWasmScriptBlockInvocation invocation,
            CancellationToken cancellationToken) =>
            InvokeCoreAsync(input, arguments, variables, invocation, captureStreams: false, cancellationToken);

        async ValueTask<PowerShellWasmResult> InvokeResultAsync(
            object? input,
            IReadOnlyList<object?>? arguments,
            IReadOnlyDictionary<string, object?>? variables,
            PowerShellWasmScriptBlockInvocation invocation,
            CancellationToken cancellationToken) =>
            executionContext.CreateResult(await InvokeCoreAsync(input, arguments, variables, invocation, captureStreams: true, cancellationToken));

        async ValueTask InvokeOutputAsync(
            object? input, IReadOnlyDictionary<string, object?>? variables,
            PowerShellWasmScriptBlockInvocation invocation, CancellationToken cancellationToken)
        {
            var output = executionContext.CurrentOutputPort;
            using var outputScope = executionContext.RouteOutput((item, token) => executionContext.WriteToPortAsync(output,
                variables is null || PowerShellWasmExecutionContext.IsStreamRecord(item)
                    ? item : PowerShellWasmPipelineValue.Wrap(item, variables), token));
            await ExecuteBodyAsync(input, null, variables, invocation, cancellationToken);
        }

        var commandBody = new PowerShellWasmScriptFunction("&", scriptBlock.Body.Parameters, scriptBlock.Body with { Parameters = [] });
        return new PowerShellWasmScriptBlock(InvokeAsync, InvokeResultAsync, scriptBlock.Body.Parameters,
            (context, hasInput, dotSource) => CreateFunctionProcessor(commandBody, context.NamedArguments ?? context.Parameters,
                context.Arguments, hasInput, dotSource, PowerShellWasmCommonParameters.From(context.Parameters), closure),
            InvokeOutputAsync, scriptBlock);
    }

    // Callback arguments/defaults bind sequentially in the invocation scope; only declared parameters replace
    // PSBoundParameters. Existing parameter variables retain their mutations; newly introduced ones are temporary.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/CompiledScriptBlock.cs#L1288-L1355
    private async ValueTask BindCallbackParametersAsync(IReadOnlyList<ParameterDeclarationAst> parameters,
        IReadOnlyList<object?> arguments, List<string> boundNames, List<IDisposable>? parameterBackups, HashSet<string>? existingValidatedParameters,
        bool delegateInvocation, CancellationToken cancellationToken)
    {
        ValidateParameterMetadata(parameters);
        var bound = new PowerShellWasmBoundParameters();
        var emptyLocals = new Dictionary<string, object?>();
        var unbound = new List<object?>();
        var argumentIndex = 0;
        foreach (var parameter in parameters)
        {
            boundNames.Add(parameter.Name);
            object? value = null;
            var wasBound = TryTakePositionalArgument(arguments, ref argumentIndex, unbound, out value);
            var hasValue = wasBound || parameter.DefaultValue is not null;
            if (!wasBound && parameter.DefaultValue is not null)
                value = await EvaluateParameterDefaultAsync(parameter.DefaultValue, emptyLocals, cancellationToken);
            if (parameterBackups is not null && PowerShellWasmExecutionContext.IsRootScopedParameter(parameter.Name))
                parameterBackups.Add(executionContext.BackUpRootScopedCallbackParameter(parameter.Name));
            try { value = ConvertParameterValue(parameter, value, hasValue); }
            catch (InvalidOperationException error) when (delegateInvocation && parameter.TypeName is not null &&
                error.InnerException is FormatException or OverflowException or InvalidCastException)
            {
                // A delegate binds its typed argument before the body runs, so the cast itself is the method's cause.
                PowerShellWasmDotNetBridge.TryResolveTypeName(parameter.TypeName, out var targetType);
                var underlying = error.InnerException;
                var (_, message) = PrimitiveCastDiagnostic(value, targetType, underlying);
                if (underlying is FormatException && value is string text)
                    underlying = new FormatException($"The input string '{text}' was not in a correct format.");
                throw PowerShellWasmDotNetBridge.InstanceMethodError(executionContext, "ForEach", 1,
                    new InvalidCastException(message, underlying), innerType: PowerShellWasmExceptionTypes.InvalidCast);
            }
            var name = PowerShellWasmExecutionContext.GetParameterVariableName(parameter.Name);
            foreach (var rule in parameter.ValidationRules)
                await executionContext.ValidateVariableAsync(name, value, value, rule, addingAttribute: true, cancellationToken);
            executionContext.SetParameterVariable(parameter, value, retainConstraint: true);
            // BindArgumentsForScriptblockInvoke creates a PSVariable with attributes, then SessionStateScope copies
            // those attributes onto a pre-existing caller variable after installing its new value.
            // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/System.Management.Automation/engine/runtime/CompiledScriptBlock.cs
            if (existingValidatedParameters?.Contains(parameter.Name) == true)
                foreach (var rule in parameter.ValidationRules)
                    await executionContext.ValidateVariableAsync(name, value, value, rule, addingAttribute: true, cancellationToken);
            if (wasBound) bound[parameter.Name] = value;
        }
        executionContext.SetVariable("args", unbound.Concat(arguments.Skip(argumentIndex)).ToArray());
        if (parameters.Count != 0) executionContext.SetVariable("PSBoundParameters", bound);
    }

    private async ValueTask<Dictionary<string, object?>> CreateParameterLocalsAsync(
        IReadOnlyList<ParameterDeclarationAst> parameters,
        IEnumerable<KeyValuePair<string, object?>>? namedParameters,
        IReadOnlyList<object?> arguments,
        object? input,
        bool bindInputToFirstParameter,
        IReadOnlyDictionary<string, object?>? variables,
        CancellationToken cancellationToken,
        Action<ParameterDeclarationAst, object?>? bindInCurrentScope = null, string? commandName = null, bool? positionalBinding = null,
        PowerShellWasmCommonParameters? common = null, bool hasPipelineInput = false, ParameterSetSelection? parameterSets = null)
    {
        var locals = variables is null
            ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object?>(variables, StringComparer.OrdinalIgnoreCase);
        var boundParameters = new PowerShellWasmBoundParameters();
        var unboundArguments = new List<object?>();
        var argumentIndex = 0;
        var parameterValues = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        ValidateParameterMetadata(parameters);
        foreach (var parameter in parameters)
        {
            var value = ConvertSingleParameterValue(parameter, null, hasValue: false);
            parameterValues[parameter.Name] = value;
            if (!PowerShellWasmExecutionContext.IsRootScopedParameter(parameter.Name)) locals[parameter.Name] = value;
        }

        void BindParameter(ParameterDeclarationAst parameter, object? value)
        {
            parameterValues[parameter.Name] = value;
            if (!PowerShellWasmExecutionContext.IsRootScopedParameter(parameter.Name)) locals[parameter.Name] = value;
            if (bindInCurrentScope is not null) bindInCurrentScope(parameter, value);
            else if (PowerShellWasmExecutionContext.IsRootScopedParameter(parameter.Name))
                executionContext.SetParameterVariable(parameter, value, retainConstraint: false);
        }

        // Compiler.GetParameterMetaData assigns automatic positions to non-switch parameters unless an explicit
        // position or named parameter set supplies custom binding metadata.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L1248-L1275
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L1838-L1845
        bool usesAdvancedBinding = positionalBinding.HasValue || parameters.Any(p => p.RemainingArgumentsOption.HasValue);
        bool hasPositions = usesAdvancedBinding && parameters.Any(p => p.Position is not null and not int.MinValue);
        bool implicitPositions = positionalBinding != false && !hasPositions &&
            (!usesAdvancedBinding || !parameters.Any(p => p.NamedParameterSets.Count > 0));
        // Bind the named arguments first, including their conversions, before examining unbound positional slots.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L217-L249
        if (namedParameters is not null)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in namedParameters)
            {
                if (!seen.Add(name))
                    throw CommandBindingError(commandName, "ParameterAlreadyBound", $"Cannot bind parameter because parameter '{name}' is specified more than once. " +
                        "To provide multiple values to parameters that can accept multiple values, use the array syntax. For example, \"-parameter value1,value2,value3\".");
                if (parameters.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } declared)
                {
                    await BindArgumentAsync(declared, value);
                    if (parameterSets?.Narrow(declared) == false) throw CommandBindingError(commandName, "AmbiguousParameterSet", AmbiguousSetMessage);
                }
                else if (usesAdvancedBinding && common is not null &&
                    CommonParameterDeclarations.FirstOrDefault(p => p.Name == name) is { } shared)
                {
                    // The common binder records converted values without creating local parameter variables.
                    // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L1343-L1359
                    // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/ParameterBinderBase.cs#L612-L618
                    if (shared.TypeName == PowerShellWasmCommonParameters.ActionPreferenceType)
                        boundParameters[name] = common.BindActionPreference(name, value, (id, message) => CommandBindingError(commandName, id, message));
                    else if (IsSwitchParameter(shared))
                    {
                        if (value is not (null or bool or PowerShellWasmSwitchParameter) && !IsNumericValue(value))
                            throw CommandBindingError(commandName, "CannotConvertArgument",
                                $"Cannot convert '{PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(value)}' to the type 'System.Management.Automation.SwitchParameter' required by parameter '{name}'. ");
                        boundParameters[name] = new PowerShellWasmSwitchParameter(value is null || ToBoolean(value));
                    }
                    else
                    {
                        try { boundParameters[name] = ConvertParameterValue(shared, value, hasValue: true); }
                        catch (Exception error) when (IsParameterConversionError(error)) { throw TransformationError(shared, value, error); }
                    }
                }
            }
        }

        var available = parameters.Where(p => !boundParameters.ContainsKey(p.Name) &&
            (parameterSets?.Allows(p, a => !a.Remaining) ?? !p.ValueFromRemainingArguments)).ToArray();
        if (hasPositions && arguments.Count > 0)
        {
            // EvaluateUnboundPositionalParameters rejects conflicting positions even if the first argument would
            // use a different slot. Parameters in distinct sets can share a slot and try the same input value.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ParameterBinderController.cs#L709-L748
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ParameterBinderController.cs#L1102-L1220
            var slots = available.SelectMany(p => (p.SetAttributes.Count == 0 ? [new(null, p.Position, false, false, false)] : p.SetAttributes)
                .Where(a => a.Position is not null and not int.MinValue && !a.Remaining && (parameterSets?.Allows(p, b => b == a) ?? true))
                .Select(a => (Parameter: p, Attribute: a))).GroupBy(entry => entry.Attribute.Position).OrderBy(g => g.Key).ToArray();
            foreach (var slot in slots)
            {
                var sets = new HashSet<string?>(StringComparer.OrdinalIgnoreCase);
                if (slot.Any(e => !sets.Add(e.Attribute.Set)))
                    throw CommandBindingError(commandName, "AmbiguousPositionalParameterNoName", "Cannot bind positional parameters because no names were given.");
            }
            foreach (var slot in slots)
            {
                bool AtSlot(ParameterSetAttribute a) => a.Position == slot.Key && !a.Remaining;
                var choices = slot.Select(e => e.Parameter).Distinct().Where(p => parameterSets?.Allows(p, AtSlot) != false).ToArray();
                if (choices.Length == 0) continue;
                if (!TryTakePositionalArgument(arguments, ref argumentIndex, unboundArguments, out var value)) break;
                var exact = choices.Where(p => CanBindPosition(p, value, coerce: false)).ToArray();
                if (exact.Length == 0 && choices.Length > 1)
                    exact = choices.Where(p => CanBindPosition(p, value, coerce: true)).ToArray();
                var matches = exact.Length > 0 ? exact : choices;
                foreach (var p in parameterSets?.PreferDefault(matches, p => p, AtSlot) ?? matches)
                {
                    await BindArgumentAsync(p, value, isPositional: true);
                    if (parameterSets?.Narrow(p, AtSlot) == false) throw CommandBindingError(commandName, "AmbiguousParameterSet", AmbiguousSetMessage);
                }
            }
        }
        else if (implicitPositions)
            foreach (var p in available.Where(p => !IsSwitchParameter(p)))
            {
                if (!TryTakePositionalArgument(arguments, ref argumentIndex, unboundArguments, out var value)) break;
                await BindArgumentAsync(p, value, isPositional: true);
            }

        if (bindInputToFirstParameter && available.FirstOrDefault(p => !IsSwitchParameter(p) && !boundParameters.ContainsKey(p.Name)) is { } inputParameter)
            await BindArgumentAsync(inputParameter, input);

        unboundArguments.AddRange(arguments.Skip(argumentIndex).Select(value => value is UnboundCommandArgument token ? token.Value : value));
        if (usesAdvancedBinding && unboundArguments.Count != 0)
        {
            var candidates = parameters.Where(p => !boundParameters.ContainsKey(p.Name) &&
                (parameterSets?.Allows(p, a => a.Remaining) ?? p.ValueFromRemainingArguments)).ToArray();
            if (candidates.Length != 1)
            {
                if (candidates.Length > 1 || parameterSets?.Finish(parameters, AlreadyBound, hasPipelineInput, begin: true) == false)
                    throw CommandBindingError(commandName, "AmbiguousParameterSet", AmbiguousSetMessage);
                var (id, detail) = unboundArguments[0] is string name && executionContext.GetSplatParameterName(name) is { } unknown
                        ? ("NamedParameterNotFound", $"A parameter cannot be found that matches parameter name '{unknown}'.")
                        : ("PositionalParameterNotFound", $"A positional parameter cannot be found that accepts argument '{ToInvariantString(unboundArguments[0])}'.");
                throw CommandBindingError(commandName, id, detail);
            }
            var remainingParameter = candidates[0];
            await BindArgumentAsync(remainingParameter, unboundArguments, remaining: true);
            parameterSets?.Narrow(remainingParameter, a => a.Remaining);
        }

        if (parameterSets is not null)
        {
            if (!parameterSets.Finish(parameters, AlreadyBound, hasPipelineInput, begin: true))
                throw CommandBindingError(commandName, "AmbiguousParameterSet", AmbiguousSetMessage);
            locals["PSCmdlet"] = parameterSets.Cmdlet;
            if (bindInCurrentScope is not null) executionContext.SetVariable("PSCmdlet", parameterSets.Cmdlet);
            // Advanced defaults see the same bound dictionary as the body, excluding unbound defaults.
            // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L104-L170
            if (bindInCurrentScope is not null) executionContext.SetVariable("PSBoundParameters", boundParameters);
            else locals["PSBoundParameters"] = boundParameters;
        }
        var missing = parameters.Where(p => p.IsMandatoryInSet(parameterSets?.Selected) && !boundParameters.ContainsKey(p.Name) &&
            !(hasPipelineInput && (parameterSets?.Allows(p, a => a.ByValue || a.ByProperty) ??
                (p.ValueFromPipeline || p.ValueFromPipelineByPropertyName)))).Select(p => p.Name).ToArray();
        if (missing.Length != 0) throw CommandBindingError(commandName, "MissingMandatoryParameter",
            $"Cannot process command because of one or more missing mandatory parameters: {string.Join(" ", missing)}.");

        foreach (var parameter in parameters)
        {
            if (boundParameters.ContainsKey(parameter.Name)) continue;
            if (parameter.DefaultValue is not null)
            {
                var value = await EvaluateParameterDefaultAsync(parameter.DefaultValue,
                    bindInCurrentScope is null ? locals : null, cancellationToken);
                try { parameterValues[parameter.Name] = ConvertParameterValue(parameter, value, hasValue: true); }
                catch (Exception error) when (IsParameterConversionError(error)) { throw TransformationError(parameter, value, error); }
            }
            else if (parameter.AdditionalTypeNames.Count > 0)
            {
                parameterValues[parameter.Name] = ConvertParameterValue(parameter, null, hasValue: false);
            }
            BindParameter(parameter, parameterValues[parameter.Name]);
        }

        locals["PSBoundParameters"] = boundParameters;
        locals["args"] = usesAdvancedBinding ? Array.Empty<object?>() : unboundArguments.ToArray();
        return locals;

        bool AlreadyBound(ParameterDeclarationAst parameter) => boundParameters.ContainsKey(parameter.Name);

        bool CanBindPosition(ParameterDeclarationAst p, object? value, bool coerce)
        {
            if (!coerce) return p.TypeName is null || TryBindParameterWithoutCoercion(p.TypeName, ref value, out _);
            try { ConvertParameterValue(p, value, true, isPositional: true); return true; }
            catch (Exception error) when (IsParameterConversionError(error)) { return false; }
        }

        async ValueTask BindArgumentAsync(ParameterDeclarationAst p, object? argument, bool isPositional = false, bool remaining = false)
        {
            if (argument is PowerShellWasmScriptBlock block && !remaining &&
                parameterSets?.Allows(p, a => a.ByValue || a.ByProperty) == true && NeedsDelayBinding(p))
            {
                if (!hasPipelineInput)
                    throw executionContext.CreateParameterBindingError(commandName, "ScriptBlockArgumentNoInput", "ParameterBindingException",
                        $"Cannot evaluate parameter '{p.Name}' because its argument is specified as a script block and there is no input. " +
                        "A script block cannot be evaluated without input.", null, "MetadataError");
                if (isPositional)
                    throw CommandBindingError(commandName, "PositionalParameterNotFound",
                        $"A positional parameter cannot be found that accepts argument '{block}'.");
                // Reserve the parameter for set selection and mandatory checks. Convert only the per-record output.
                boundParameters[p.Name] = new DelayedArgument(p, block);
                return;
            }
            object? value;
            try
            {
                if (usesAdvancedBinding && !remaining && p.TypeName is not null && argument is not null)
                {
                    var type = NormalizeCastTypeName(p.TypeName);
                    if (type == "string" && argument is Array) throw new InvalidCastException("Cannot convert value to type System.String.");
                    if (type is "arraylist" or "system.collections.arraylist" && argument is not ArrayList)
                        argument = argument is ICollection collection ? new ArrayList(collection) :
                            throw new InvalidCastException($"Cannot convert the \"{ToInvariantString(argument)}\" value of type " +
                                $"\"{argument.GetType().FullName}\" to type \"System.Collections.ArrayList\".");
                }
                value = remaining ? BindRemainingArguments(p, unboundArguments) : ConvertParameterValue(p, argument, true, isPositional);
            }
            catch (Exception error) when (IsParameterConversionError(error)) { throw TransformationError(p, argument, error); }
            if (await ParameterValidationErrorAsync(p, value, cancellationToken) is { } validation)
                throw ValidationBindingError(commandName, p, null, validation.Message, validation.Cause);
            if (MandatoryArgumentError(p, value) is { } mandatory)
                throw CommandBindingError(commandName, mandatory.Id, mandatory.Message, "ParameterBindingValidationException");
            // Dot-sourced arguments that bound before a later error remain visible in the caller.
            BindParameter(p, value);
            boundParameters[p.Name] = value;
        }

        Exception TransformationError(ParameterDeclarationAst p, object? value, Exception error) =>
            CommandBindingError(commandName, "ParameterArgumentTransformationError", ParameterTransformationError(p, value, error),
                "ParameterBindingArgumentTransformationException", error, "System.Management.Automation.ArgumentTransformationMetadataException");
    }

    // CmdletParameterBinderController binds leftovers only after named and positional binding. A single
    // collection is passed through; several arguments keep their individual collection boundaries.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L1458-L1579
    private object? BindRemainingArguments(ParameterDeclarationAst parameter, List<object?> values)
    {
        for (int i = 0; i < values.Count; i++)
            if (values[i] is string text) values[i] = executionContext.AsPlainString(text);
        object? value = values.Count == 1 && IsOperatorCollection(values[0]) ? values[0] : values;
        var type = parameter.TypeName is null ? null : NormalizeCastTypeName(parameter.TypeName);
        if (type == "string[]" && value is not string[])
            value = Enumerate(value).Select(ToExpandableString).ToArray();
        else if (type == "string")
        {
            if (value is Array) throw new InvalidOperationException("Cannot convert an array argument to type System.String.");
            value = ToExpandableString(value);
        }
        return ConvertParameterValue(parameter, value, hasValue: true);
    }

    private static bool TryTakePositionalArgument(IReadOnlyList<object?> arguments, ref int index,
        List<object?> unboundArguments, out object? value)
    {
        while (index < arguments.Count)
        {
            value = arguments[index++];
            if (value is not UnboundCommandArgument unbound) return true;
            unboundArguments.Add(unbound.Value);
        }

        value = null;
        return false;
    }

    private static bool IsParameterConversionError(Exception error) =>
        error is InvalidOperationException or InvalidCastException or ArgumentException or FormatException or OverflowException;

    private static string ParameterTransformationError(ParameterDeclarationAst p, object? value, Exception error)
    {
        var detail = error.Message;
        var cause = error.GetBaseException();
        if (cause is FormatException or OverflowException && p.TypeName is { } type &&
            PowerShellWasmDotNetBridge.TryResolveTypeName(type, out var fullType))
        {
            // Retain the original numeric input, including suffixes, across native and resource-trimmed browser builds.
            var reason = cause is FormatException && value is string text &&
                NormalizeCastTypeName(type) is "sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or
                    "long" or "ulong" or "float" or "double" or "decimal" or "bigint"
                ? $"The input string '{text}' was not in a correct format." : cause.Message;
            detail = $"Cannot convert value \"{ToInvariantString(value)}\" to type \"{fullType}\". Error: \"{reason}\"";
        }
        else if (IsSwitchParameter(p) && value is not null)
            detail = $"Cannot convert the \"{ToInvariantString(value)}\" value of type \"{value.GetType().FullName}\" to type \"System.Management.Automation.SwitchParameter\".";
        return $"Cannot process argument transformation on parameter '{p.Name}'. {detail}";
    }

    // Adapt PowerShell's ordered argument converters using only allowlisted browser-safe types. Positional binding
    // first accepts an already-assignable value without coercion; named/default binding applies every converter.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ParameterBinderBase.cs#L385-L400
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L1812-L1865
    private object? ConvertParameterValue(ParameterDeclarationAst parameter, object? value, bool hasValue, bool isPositional = false)
    {
        if (isPositional && parameter.TypeName is not null &&
            TryBindParameterWithoutCoercion(parameter.TypeName, ref value, out var uncoerced)) return uncoerced;
        if (parameter.AdditionalTypeNames.Count == 0)
            return ConvertSingleParameterValue(parameter, value, hasValue);
        if (!hasValue)
        {
            value = ConvertSingleParameterValue(parameter, null, hasValue: false);
            // Native missing reference defaults are not marked IsSet and do not run argument transformations.
            if (value is null) return null;
        }
        foreach (var typeName in parameter.GetTypeNames().Reverse())
            value = executionContext.CompleteStringConversion(typeName, ConvertConstrainedValue(typeName, value, executionContext.OutputFieldSeparator));
        return value;
    }

    // The positional no-coercion pass can wrap a scalar or pack an array when its elements already have the target type.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ParameterBinderBase.cs#L824-L899
    private static bool TryBindParameterWithoutCoercion(string typeName, ref object? value, out object? result)
    {
        result = value;
        // Reference types other than string accept null on the native no-coercion pass.
        // Derive that from the existing allowlisted cast defaults, never arbitrary CLR type inspection.
        if (PowerShellWasmOutput.AsNull(value) is null) return ParameterTypeAcceptsNull(typeName);
        if (TypeMatches(value, typeName)) return true;
        var type = NormalizeCastTypeName(typeName);
        if (!type.EndsWith("[]", StringComparison.Ordinal)) return false;
        var elementType = type[..^2];
        var items = Enumerate(value).ToArray();
        // A failed trial must not consume an enumerator before the subsequent coercion pass sees its values.
        if (value is IEnumerator) value = items;
        var allowsNullElement = ParameterTypeAcceptsNull(elementType, arrayElement: true);
        if (!items.All(item => PowerShellWasmOutput.AsNull(item) is null
            ? allowsNullElement : TypeMatches(item, elementType))) return false;
        result = CastArrayValue(elementType, items);
        // Collection packing accepts null reference elements without applying scalar string-null conversion.
        if (result is Array array && allowsNullElement)
            for (var i = 0; i < items.Length; i++)
                if (PowerShellWasmOutput.AsNull(items[i]) is null) array.SetValue(null, i);
        return true;
    }

    private static bool ParameterTypeAcceptsNull(string typeName, bool arrayElement = false)
    {
        var type = NormalizeCastTypeName(typeName);
        if (type == "string") return arrayElement;
        if (type is "scriptblock" or "system.management.automation.scriptblock") return true;
        try { return CastValue(typeName, null) is null; }
        catch (Exception error) when (error is InvalidOperationException or InvalidCastException or ArgumentException or FormatException)
        {
            return false;
        }
    }

    private object? ConvertSingleParameterValue(ParameterDeclarationAst parameter, object? value, bool hasValue)
    {
        if (string.IsNullOrWhiteSpace(parameter.TypeName))
        {
            return value;
        }

        var type = NormalizeCastTypeName(parameter.TypeName);
        if (type is "scriptblock" or "system.management.automation.scriptblock" && value is PowerShellWasmScriptBlock or null)
            return value;
        if (type is "scriptblock[]" or "system.management.automation.scriptblock[]" && value is not null)
            return Enumerate(value).Cast<PowerShellWasmScriptBlock>().ToArray();
        if (type == "switch") return PowerShellWasmSwitchParameter.FromValue(PowerShellWasmOutput.AsNull(value));
        if (type == "bool") return hasValue ? ConvertConstrainedValue(type, value, executionContext.OutputFieldSeparator) : false;
        return hasValue || type is "int" or "long" or "byte" or "double" or "decimal" or "bool" or "string"
            ? executionContext.CompleteStringConversion(type, CastInScope(parameter.TypeName, value)) : value;
    }


    // ParameterBinderBase validates the converted value when a parameter is mandatory in any set.
    // Only a declared string rejects empty text; declared collections validate their direct elements once.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ParameterBinderBase.cs#L538-L545
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ParameterBinderBase.cs#L688-L818
    private static (string Id, string Message)? MandatoryArgumentError(ParameterDeclarationAst parameter, object? value)
    {
        if (parameter.MandatoryParameterSets.Count == 0) return null;
        var type = NormalizeCastTypeName(parameter.TypeName ?? "object");
        if (PowerShellWasmOutput.AsNull(value) is null) return parameter.AllowsNull ? null : Error("Null", "null");
        if (type == "string" && value is "" && !parameter.AllowsEmptyString) return Error("EmptyString", "an empty string");
        if (value is not IList list) return null;
        var array = type.EndsWith("[]", StringComparison.Ordinal);
        var element = array ? type[..^2] : null;
        if (!array)
        {
            if (!PowerShellWasmDotNetBridge.TryResolveTypeName(type, out var fullName)) return null;
            if (fullName.StartsWith("System.Collections.Generic.List[", StringComparison.Ordinal))
                element = NormalizeCastTypeName(fullName[(fullName.IndexOf('[') + 1)..^1]);
            else if (fullName != "System.Collections.ArrayList") return null;
        }
        if (list.Count == 0 && !parameter.AllowsEmptyCollection)
            return array ? Error("EmptyArray", "an empty array") : Error("EmptyCollection", "an empty collection");
        foreach (var item in list)
        {
            if (PowerShellWasmOutput.AsNull(item) is null && !parameter.AllowsNull) return Error("Null", "null");
            if (element == "string" && item is "" && !parameter.AllowsEmptyString) return Error("EmptyString", "an empty string");
        }
        return null;

        (string, string) Error(string kind, string description) =>
            ("ParameterArgumentValidationError" + kind + "NotAllowed", $"Cannot bind argument to parameter '{parameter.Name}' because it is {description}.");
    }

    private void ValidateParameterMetadata(IReadOnlyList<ParameterDeclarationAst> parameters)
    {
        foreach (var parameter in parameters)
            foreach (var rule in parameter.ValidationRules)
                if (rule is InvalidParameterValidation { Error: var error })
                    throw executionContext.CreateStatementError("System.Management.Automation." + error.Type, error.Message, error.Id);
    }


    // Default-value expressions have a return target and output pipe separate from the function body.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L2131-L2211
    private async ValueTask<object?> EvaluateParameterDefaultAsync(
        ExpressionAst expression,
        IReadOnlyDictionary<string, object?>? locals,
        CancellationToken cancellationToken)
    {
        using var parameterScope = locals is null || locals.Count == 0 ? null : executionContext.WithTemporaryVariables(locals);
        var output = new List<object?>();
        using var outputScope = executionContext.CaptureOutput(output, captureStreams: false);
        try
        {
            return PowerShellWasmOutput.AsNull(await EvaluateExpressionAsync(expression, cancellationToken));
        }
        catch (ReturnFlowException)
        {
            return PowerShellWasmOutput.AsNull(ToCapturedExpressionValue(executionContext.GetCapturedOutput(output)));
        }
        catch (ControlFlowException flow) when (flow is LoopBreakFlowException or LoopContinueFlowException)
        {
            return null;
        }
    }

    private async ValueTask<object?> EvaluateCastAsync(CastExpressionAst cast, CancellationToken cancellationToken)
    {
        var value = await EvaluateExpressionAsync(cast.Operand, cancellationToken);
        // A validator on a read has no effect. VariableOps attaches the attribute on assignment.
        if (cast.Validation is not null) return value;
        var type = NormalizeCastTypeName(cast.TypeName);
        var isArray = type.EndsWith("[]", StringComparison.Ordinal);
        var scalar = isArray ? type[..^2] : type;
        if (scalar is "sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong"
            or "float" or "double" or "decimal" or "bigint" or "char" or "switch")
        {
            if (!isArray) return CastPrimitive(scalar, value);
            return CastArrayValue(scalar, value, item => CastPrimitive(scalar, item, wrapScalar: !IsOperatorCollection(value)));
        }
        if (!isArray && scalar is "datetime" or "system.datetime" or "datetimeoffset" or "system.datetimeoffset" or "timespan" or "system.timespan")
            return CastTemporal(scalar, value);
        return executionContext.CompleteStringConversion(type, CastObjectExpression(cast.TypeName, value));
    }

    private object? CastObjectExpression(string typeName, object? value)
    {
        if (PowerShellWasmDotNetBridge.TryCastList(typeName, value, executionContext.OutputFieldSeparator, executionContext, out var list))
            return list;
        if (!typeName.Equals("System.Management.Automation.PSCustomObject", StringComparison.OrdinalIgnoreCase)) return CastInScope(typeName, value);
        try { return CastValueCore(typeName, value); }
        catch (InvalidCastException error) { throw CastError("ConvertToFinalInvalidCastException", error.Message); }
    }

    // ConvertNonNumericToString uses the current scope's separator and formats a collection one level deep.
    // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/LanguagePrimitives.cs#L3365-L3384
    // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/MshObject.cs#L1093-L1153
    private object? CastInScope(string typeName, object? value) =>
        IsOperatorCollection(PowerShellWasmNoteProperties.Base(value)) && NormalizeCastTypeName(typeName) is "string" or "string[]"
            ? ConvertConstrainedValue(typeName, value, executionContext.OutputFieldSeparator)
            : CastValue(typeName, value);

    private object? CastTemporal(string type, object? value)
    {
        PowerShellWasmDotNetBridge.TryResolveTypeName(type, out var fullName);
        if (PowerShellWasmOutput.AsNull(value) is null)
            throw CastError("nullToObjectInvalidCast", $"Cannot convert null to type \"{fullName}\".");
        if (value is string text)
        {
            try { return CastValueCore(type, text); }
            catch (FormatException error)
            {
                var reason = error.Message;
                // The trimmed BCL appends format arguments to the resource key, including the parser's word offset.
                // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/Common/src/System/SR.cs#L66-L92
                var unknownWord = $"Format_UnknownDateTimeWord, {text}, ";
                if (reason.StartsWith(unknownWord, StringComparison.Ordinal))
                    reason = $"The string '{text}' was not recognized as a valid DateTime. There is an unknown word starting at index '{reason[unknownWord.Length..]}'.";
                else if (reason.StartsWith("Format_", StringComparison.Ordinal))
                {
                    reason = fullName == "System.TimeSpan" ? $"String '{text}' was not recognized as a valid TimeSpan."
                        : $"String '{text}' was not recognized as a valid DateTime.";
                }
                throw CastError("InvalidCastParseTargetInvocationWithFormatProvider", ConversionMessage(text, fullName, reason));
            }
        }
        return CastValue(type, value);
    }

    // LanguagePrimitives selects the diagnostic by conversion path (string parsing, IConvertible, or final cast).
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/LanguagePrimitives.cs
    private object? CastPrimitive(string type, object? value, bool wrapScalar = false)
    {
        value = PowerShellWasmOutput.AsNull(PowerShellWasmNoteProperties.Base(value));
        try { return CastScalarValue(type, value); }
        catch (Exception error) when (error is FormatException or OverflowException or InvalidCastException or InvalidOperationException)
        {
            PowerShellWasmDotNetBridge.TryResolveTypeName(type, out var target);
            var (id, message) = PrimitiveCastDiagnostic(value, target, error);
            if (wrapScalar && id != "ConvertToFinalInvalidCastException")
                throw CastError("InvalidCastExceptionScalarToArray", ConversionMessage(ToInvariantString(value), target + "[]", message));
            if (wrapScalar)
                message = message.Replace($"to type \"{target}\"", $"to type \"{target}[]\"", StringComparison.Ordinal);
            throw CastError(id, message);
        }
    }

    private Exception CastError(string id, string message) => executionContext.CreateStatementError(
        PowerShellWasmExceptionTypes.Runtime, message, id, new InvalidCastException(message), PowerShellWasmExceptionTypes.InvalidCast,
        category: id == "RuntimeException" ? "NotSpecified" : "InvalidArgument");

    private static string ConversionMessage(string value, string target, string reason) =>
        $"Cannot convert value \"{value}\" to type \"{target}\". Error: \"{reason}\"";

    internal static (string Id, string Message) PrimitiveCastDiagnostic(object? value, string target, Exception error)
    {
        var text = ConversionDisplayText(value);
        var source = value is null ? null : PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(value);
        if (target == "System.Numerics.BigInteger" && TryGetNonfiniteNumber(value, out var nonfinite))
            return ("InvalidCastConstructorException", ConversionMessage(text, target, BigIntegerNonfiniteReason(nonfinite)));
        if (value is string && target != "System.Management.Automation.SwitchParameter")
        {
            if (target == "System.Char") return ("InvalidCastParseTargetInvocation",
                ConversionMessage(text, target, "String must be exactly one character long."));
            var reason = target == "System.Numerics.BigInteger" ? "The value could not be parsed."
                : error is OverflowException && BigInteger.TryParse(text, NumberStyles.Integer | NumberStyles.AllowThousands,
                    CultureInfo.InvariantCulture, out _) ? NumericOverflowMessage(target)
                : $"The input string '{text}' was not in a correct format.";
            var id = target switch
            {
                "System.Decimal" => "InvalidCastFromStringToDecimal",
                "System.Double" or "System.Single" => "InvalidCastFromStringToDoubleOrSingle",
                _ => "InvalidCastFromStringToInteger"
            };
            return (id, ConversionMessage(text, target, reason));
        }
        if (error is OverflowException || target == "System.Char" && value is not null && (IsNumericValue(value) || value is bool))
        {
            var reason = error is OverflowException ? NumericOverflowMessage(target)
                : value is BigInteger ? "Object must implement IConvertible." : $"Invalid cast from '{source?[(source.LastIndexOf('.') + 1)..]}' to 'Char'.";
            return (value is BigInteger && error is OverflowException ? "InvalidCastTargetInvocationExceptionop_Explicit" : "InvalidCastIConvertible",
                ConversionMessage(text, target, reason));
        }
        return ("ConvertToFinalInvalidCastException", $"Cannot convert the \"{text}\" value of type \"{source}\" to type \"{target}\".");
    }

    private static string NumericOverflowMessage(string target)
    {
        var description = target switch
        {
            "System.Byte" => "an unsigned byte", "System.SByte" => "a signed byte", "System.Char" => "a character",
            "System.Int16" => "an Int16", "System.Int32" => "an Int32", "System.Int64" => "an Int64",
            _ => "a " + target[(target.LastIndexOf('.') + 1)..]
        };
        return $"Value was either too large or too small for {description}.";
    }

    private static bool TryGetNonfiniteNumber(object? value, out double number)
    {
        number = value switch { double d => d, float f => f, _ => 0 };
        return !double.IsFinite(number);
    }

    private static string ConversionDisplayText(object? value)
    {
        if (!TryGetNonfiniteNumber(value, out var number)) return ToInvariantString(value);
        // Native conversion diagnostics interpolate the value in the host's culture. The invariant browser
        // build supplies the English diagnostic symbols used by PowerShell's en-US host.
        if (double.IsInfinity(number) && CultureInfo.CurrentCulture.Equals(CultureInfo.InvariantCulture))
            return number < 0 ? "-∞" : "∞";
        return number.ToString(CultureInfo.CurrentCulture);
    }

    private static string BigIntegerNonfiniteReason(double number) =>
        double.IsNaN(number) ? "The value is not a number." : "BigInteger cannot represent infinity.";

    internal static object? CastValue(string typeName, object? value)
    {
        try { return CastValueCore(typeName, value); }
        catch (Exception error) when (error is not OperationCanceledException && PowerShellWasmExceptionTypes.TryResolve(typeName, out _))
        {
            // A language cast presents PSInvalidCastException to typed catch, not its conversion implementation failure.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ExtendedTypeSystemException.cs#L565-L605
            throw PowerShellWasmExceptionTypes.CastFailure(error);
        }
    }

    private static object? CastValueCore(string typeName, object? value)
    {
        if (typeName.Trim().Equals("void", StringComparison.OrdinalIgnoreCase) ||
            typeName.Trim().Equals("System.Void", StringComparison.OrdinalIgnoreCase))
        {
            return PowerShellWasmOutput.NoOutput;
        }

        var normalizedType = NormalizeCastTypeName(typeName);
        if (normalizedType is "object" or "psobject" or "system.management.automation.psobject") return value;
        value = PowerShellWasmNoteProperties.Base(value);
        if (normalizedType == "string" && PowerShellWasmOutput.IsNoOutput(value)) return null;
        value = PowerShellWasmOutput.AsNull(value);
        if (normalizedType is "array" or "system.array")
            return value is null or Array ? value : Enumerate(value).ToArray();
        // The pscustomobject accelerator preserves scalar bases and projects dictionaries to note properties.
        // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/System.Management.Automation/engine/LanguagePrimitives.cs
        if (normalizedType == "pscustomobject")
            return value is IDictionary properties and not PowerShellWasmCustomObject ? new PowerShellWasmCustomObject(properties) : value;
        if (normalizedType == "system.management.automation.pscustomobject")
        {
            if (value is null) return null;
            var source = PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(value);
            throw new InvalidCastException($"Cannot convert the \"{ConversionDisplayText(value)}\" value of type \"{source}\" to type \"System.Management.Automation.PSCustomObject\".");
        }
        if (PowerShellWasmDotNetBridge.TryCast(typeName, value, out var dotNetValue))
        {
            return dotNetValue;
        }

        if (normalizedType.EndsWith("[]", StringComparison.Ordinal))
        {
            return CastArrayValue(normalizedType[..^2], value);
        }

        return CastScalarValue(normalizedType, value);
    }

    // ArgumentTypeConverterAttribute enforces scalar Boolean/switch constraints more strictly than an explicit cast.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/ArgumentTypeConverterAttribute.cs
    internal static object? ConvertConstrainedValue(string typeName, object? value, string separator)
    {
        var type = NormalizeCastTypeName(typeName);
        if (type is "void" or "system.void") throw new InvalidOperationException("A variable cannot have type void.");
        if (type is "object" or "psobject" or "system.management.automation.psobject") return value;
        if (type == "pscustomobject") return PowerShellWasmOutput.AsNull(value);
        value = PowerShellWasmNoteProperties.Base(value);
        if (type == "switch") return PowerShellWasmSwitchParameter.FromValue(PowerShellWasmOutput.AsNull(value));
        if (type == "bool")
        {
            value = PowerShellWasmOutput.AsNull(value);
            if (value is bool boolean) return boolean;
            if (value is PowerShellWasmSwitchParameter flag) return flag.IsPresent;
            if (IsNumericValue(value))
                return ToBoolean(value);
            var sourceType = value is null ? null : PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(value);
            throw new InvalidOperationException($"Cannot convert value \"{sourceType}\" to type \"System.Boolean\". " +
                "Boolean parameters accept only Boolean values and numbers, such as $True, $False, 1 or 0.");
        }
        if (type == "string" && IsOperatorCollection(value)) return ToExpandableString(value, separator);
        if (type == "string[]" && IsOperatorCollection(value))
            return CastArrayValue("string", value, item => ToExpandableString(item, separator));
        if (PowerShellWasmDotNetBridge.TryCastList(typeName, value, separator, null, out var list)) return list;
        return CastValue(typeName, value);
    }

    // Statically typed local tuple fields use a language conversion rather than PSVariable attribute transformation.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/ast.cs#L9504-L9549
    internal static object? ConvertOptimizedValue(string typeName, object? value, string separator) =>
        NormalizeCastTypeName(typeName) is "bool" or "switch" ? CastValue(typeName, value)
            : ConvertConstrainedValue(typeName, value, separator);

    private static object? CastArrayValue(string elementType, object? value, Func<object?, object?>? convertElement = null)
    {
        if (PowerShellWasmOutput.AsNull(value) is null) return null;
        if (elementType == "char" && value is string text) return text.ToCharArray();
        // Conversion to an assignable array type preserves identity, including reference-array covariance.
        var alreadyAssignable = elementType switch
        {
            "byte" => value is byte[],
            "sbyte" => value is sbyte[],
            "short" => value is short[],
            "ushort" => value is ushort[],
            "uint" => value is uint[],
            "ulong" => value is ulong[],
            "float" => value is float[],
            "decimal" => value is decimal[],
            "bigint" => value is BigInteger[],
            "char" => value is char[],
            "string" => value is string[],
            "int" => value is int[],
            "long" => value is long[],
            "double" => value is double[],
            "bool" => value is bool[],
            "switch" => value is PowerShellWasmSwitchParameter[],
            "object" => value is object[],
            _ => false
        };
        if (alreadyAssignable) return value;
        var values = Enumerate(value).Select(convertElement ?? (item => CastScalarValue(elementType, item))).ToArray();
        return elementType switch
        {
            "byte" => values.Select(item => Convert.ToByte(item, CultureInfo.InvariantCulture)).ToArray(),
            "sbyte" => values.Cast<sbyte>().ToArray(),
            "short" => values.Cast<short>().ToArray(),
            "ushort" => values.Cast<ushort>().ToArray(),
            "uint" => values.Cast<uint>().ToArray(),
            "ulong" => values.Cast<ulong>().ToArray(),
            "float" => values.Cast<float>().ToArray(),
            "decimal" => values.Cast<decimal>().ToArray(),
            "bigint" => values.Cast<BigInteger>().ToArray(),
            "char" => values.Cast<char>().ToArray(),
            "string" => values.Select(ToInvariantString).ToArray(),
            "int" => values.Select(item => Convert.ToInt32(item, CultureInfo.InvariantCulture)).ToArray(),
            "long" => values.Select(item => Convert.ToInt64(item, CultureInfo.InvariantCulture)).ToArray(),
            "double" => values.Select(item => Convert.ToDouble(item, CultureInfo.InvariantCulture)).ToArray(),
            "bool" => values.Select(ToBoolean).ToArray(),
            "switch" => values.Cast<PowerShellWasmSwitchParameter>().ToArray(),
            "object" => values,
            _ => throw new InvalidOperationException($"Cast type '[{elementType}[]]' is not available in this browser-safe runtime.")
        };
    }

    private static object? CastScalarValue(string typeName, object? value) =>
        typeName switch
        {
            "object" => value,
            "string" => ToInvariantString(value),
            "char" => ToCharacter(value),
            "bool" => ToBoolean(value),
            "sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong"
                or "float" or "double" or "decimal" or "bigint" => ConvertNumericValue(typeName, value),
            "switch" => PowerShellWasmSwitchParameter.FromValue(value),
            _ => throw new InvalidOperationException($"Cast type '[{typeName}]' is not available in this browser-safe runtime.")
        };

    // Character conversion accepts one UTF-16 code unit or an integral code; floating-point and Boolean values reject.
    // String-to-char-array conversion above preserves UTF-16 units, including surrogate pairs.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/LanguagePrimitives.cs#L4478-L4485
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/LanguagePrimitives.cs#L4564-L4575
    private static char ToCharacter(object? value) => PowerShellWasmOutput.AsNull(value) switch
    {
        null => '\0',
        char character => character,
        string text when text.Length == 1 => text[0],
        byte or sbyte or short or ushort or int or uint or long or ulong => (char)Convert.ToUInt16(value, CultureInfo.InvariantCulture),
            RegexOptions or ScopedItemOptions or PowerShellWasmWhereMode => Convert.ToChar(value, CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException("The value cannot be converted to System.Char.")
    };

    // Keep integral and decimal values exact; going through Double loses Int64/UInt64 precision.
    // BigInteger conversions are explicit because it deliberately does not implement IConvertible.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/LanguagePrimitives.cs
    private static object ConvertNumericValue(string typeName, object? value)
    {
        // Native tries the numeric scanner first; target-specific parsing is a fallback for grouped strings.
        if (typeName == "decimal" && value is string text &&
            !PowerShellWasmNumericLiteral.TryParse(text.Trim(), out _) &&
            decimal.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var grouped))
            return grouped;
        var number = ToArithmeticNumber(value);
        if (typeName == "bigint") return ToBigInteger(number);
        if (number is BigInteger big)
            return typeName switch
            {
                "sbyte" => (object)(sbyte)big, "byte" => (byte)big, "short" => (short)big, "ushort" => (ushort)big,
                "int" => (int)big, "uint" => (uint)big, "long" => (long)big, "ulong" => (ulong)big,
                "float" => (float)big, "double" => (double)big, "decimal" => (decimal)big,
                _ => throw new InvalidOperationException($"Unsupported numeric conversion [{typeName}].")
            };
        return typeName switch
        {
            "sbyte" => (object)Convert.ToSByte(number, CultureInfo.InvariantCulture),
            "byte" => Convert.ToByte(number, CultureInfo.InvariantCulture),
            "short" => Convert.ToInt16(number, CultureInfo.InvariantCulture),
            "ushort" => Convert.ToUInt16(number, CultureInfo.InvariantCulture),
            "int" => Convert.ToInt32(number, CultureInfo.InvariantCulture),
            "uint" => Convert.ToUInt32(number, CultureInfo.InvariantCulture),
            "long" => Convert.ToInt64(number, CultureInfo.InvariantCulture),
            "ulong" => Convert.ToUInt64(number, CultureInfo.InvariantCulture),
            "float" => Convert.ToSingle(number, CultureInfo.InvariantCulture),
            "double" => Convert.ToDouble(number, CultureInfo.InvariantCulture),
            "decimal" => Convert.ToDecimal(number, CultureInfo.InvariantCulture),
            _ => throw new InvalidOperationException($"Unsupported numeric conversion [{typeName}].")
        };
    }

    internal static string NormalizeCastTypeName(string typeName)
    {
        var normalized = typeName.Trim();
        var isArray = normalized.EndsWith("[]", StringComparison.Ordinal);
        if (isArray)
        {
            normalized = normalized[..^2];
        }

        normalized = normalized switch
        {
            var value when value.Equals("boolean", StringComparison.OrdinalIgnoreCase) => "bool",
            var value when value.Equals("switch", StringComparison.OrdinalIgnoreCase) => "switch",
            var value when value.Equals("switchparameter", StringComparison.OrdinalIgnoreCase) => "switch",
            var value when value.Equals("System.Management.Automation.SwitchParameter", StringComparison.OrdinalIgnoreCase) => "switch",
            var value when value.Equals("int32", StringComparison.OrdinalIgnoreCase) => "int",
            var value when value.Equals("int64", StringComparison.OrdinalIgnoreCase) => "long",
            var value when value.Equals("int16", StringComparison.OrdinalIgnoreCase) => "short",
            var value when value.Equals("uint16", StringComparison.OrdinalIgnoreCase) => "ushort",
            var value when value.Equals("uint32", StringComparison.OrdinalIgnoreCase) => "uint",
            var value when value.Equals("uint64", StringComparison.OrdinalIgnoreCase) => "ulong",
            var value when value.Equals("single", StringComparison.OrdinalIgnoreCase) => "float",
            var value when value.Equals("biginteger", StringComparison.OrdinalIgnoreCase)
                || value.Equals("numerics.biginteger", StringComparison.OrdinalIgnoreCase)
                || value.Equals("system.numerics.biginteger", StringComparison.OrdinalIgnoreCase) => "bigint",
            var value when value.Equals("System.String", StringComparison.OrdinalIgnoreCase) => "string",
            var value when value.Equals("System.Char", StringComparison.OrdinalIgnoreCase) => "char",
            var value when value.Equals("System.Boolean", StringComparison.OrdinalIgnoreCase) => "bool",
            var value when value.Equals("System.Int32", StringComparison.OrdinalIgnoreCase) => "int",
            var value when value.Equals("System.Int64", StringComparison.OrdinalIgnoreCase) => "long",
            var value when value.Equals("System.Double", StringComparison.OrdinalIgnoreCase) => "double",
            var value when value.Equals("System.Decimal", StringComparison.OrdinalIgnoreCase) => "decimal",
            var value when value.Equals("System.Byte", StringComparison.OrdinalIgnoreCase) => "byte",
            var value when value.Equals("System.SByte", StringComparison.OrdinalIgnoreCase) => "sbyte",
            var value when value.Equals("System.Int16", StringComparison.OrdinalIgnoreCase) => "short",
            var value when value.Equals("System.UInt16", StringComparison.OrdinalIgnoreCase) => "ushort",
            var value when value.Equals("System.UInt32", StringComparison.OrdinalIgnoreCase) => "uint",
            var value when value.Equals("System.UInt64", StringComparison.OrdinalIgnoreCase) => "ulong",
            var value when value.Equals("System.Single", StringComparison.OrdinalIgnoreCase) => "float",
            var value when value.Equals("System.Object", StringComparison.OrdinalIgnoreCase) => "object",
            _ => normalized.ToLowerInvariant()
        };

        return isArray ? normalized + "[]" : normalized;
    }

    private async ValueTask<object?> EvaluateMemberAccessAsync(
        MemberAccessExpressionAst member,
        CancellationToken cancellationToken)
    {
        var target = await EvaluateExpressionAsync(member.Target, cancellationToken);
        return EvaluateMemberAccess(target, member.MemberName);
    }

    private async ValueTask<object?> EvaluateComputedMemberAccessAsync(
        ComputedMemberAccessExpressionAst member,
        CancellationToken cancellationToken)
    {
        var target = await EvaluateExpressionAsync(member.Target, cancellationToken);
        if (member.NullConditional && PowerShellWasmOutput.AsNull(target) is null) return null;
        if (member.NullConditional) target = await EvaluateExpressionAsync(member.Target, cancellationToken);
        var memberName = ToInvariantString(await EvaluateExpressionAsync(member.MemberName, cancellationToken));
        return EvaluateMemberAccess(target, memberName);
    }

    private async ValueTask<object?> EvaluateNullConditionalMemberAccessAsync(
        NullConditionalMemberAccessExpressionAst member,
        CancellationToken cancellationToken)
    {
        var target = await EvaluateExpressionAsync(member.Target, cancellationToken);
        // PowerShell's null gate and selected access branch evaluate the receiver separately.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L6628-L6633
        return PowerShellWasmOutput.AsNull(target) is null ? null
            : EvaluateMemberAccess(await EvaluateExpressionAsync(member.Target, cancellationToken), member.MemberName);
    }

    private static object? EvaluateMemberAccess(object? target, string memberName)
    {
        target = PowerShellWasmOutput.AsNull(target);
        if (target is null)
        {
            return memberName.Equals("Count", StringComparison.OrdinalIgnoreCase) ||
                memberName.Equals("Length", StringComparison.OrdinalIgnoreCase) ? 0 : null;
        }

        if (TryGetDirectMemberAccess(target, memberName, out var directValue))
        {
            return directValue;
        }

        if (TryGetEnumeratedMemberAccess(PowerShellWasmNoteProperties.Base(target)!, memberName, out var enumeratedValue))
        {
            return enumeratedValue;
        }

        return IsSyntheticCountOrLength(memberName) ? 1 : null;
    }

    private static bool TryGetDirectMemberAccess(object target, string memberName, out object? value)
    {
        value = null;
        if (target is PowerShellWasmNoteProperties view)
        {
            if (view.Notes.TryGetValue(memberName, out value)) return true;
            target = view.Value;
        }
        // PowerShell's reserved psbase member set precedes key lookup, even for a dictionary with a "psbase" key.
        // https://github.com/PowerShell/PowerShell/blob/767990ba06f8579d69f99eec46057541374aa892/src/System.Management.Automation/engine/MshMemberInfo.cs#L4423-L4445
        if (target is Hashtable or OrderedDictionary or PowerShellWasmBoundParameters && memberName.Equals("psbase", StringComparison.OrdinalIgnoreCase))
        {
            value = new PowerShellWasmDictionaryBase((IDictionary)target);
            return true;
        }
        if (target is IReadOnlyDictionary<string, object?> readOnlyDictionary &&
            readOnlyDictionary.TryGetValue(memberName, out var readOnlyValue))
        {
            value = readOnlyValue;
            return true;
        }

        if (target is IDictionary<string, object?> dictionary &&
            dictionary.TryGetValue(memberName, out var dictionaryValue))
        {
            value = dictionaryValue;
            return true;
        }

        if (target is System.Collections.IDictionary legacyDictionary)
        {
            if (legacyDictionary.Contains(memberName))
            {
                value = legacyDictionary[memberName];
                return true;
            }
        }

        if (target is Dictionary<string, object?> fields && memberName.Equals("PSObject", StringComparison.OrdinalIgnoreCase))
        {
            value = new PowerShellWasmCustomObject { ["Properties"] = new PowerShellWasmCustomObject.Properties(fields) };
            return true;
        }

        if (PowerShellWasmDotNetBridge.TryGetInstanceMember(target, memberName, out var dotNetMember))
        {
            value = dotNetMember;
            return true;
        }

        if (target is not PowerShellWasmDiagnosticRecord && TryGetCollectionProperty(target, memberName, out var collectionValue))
        {
            value = collectionValue;
            return true;
        }

        return false;
    }

    private static bool TryGetEnumeratedMemberAccess(object target, string memberName, out object? value)
    {
        value = null;
        if (!IsMemberEnumerable(target)) return false;
        var selected = new List<object?>();
        Collect(target, new HashSet<object>(ReferenceEqualityComparer.Instance));
        // Unlike a void method invocation, property enumeration with no results is an actual null value.
        value = selected.Count == 0 ? null : ToCapturedExpressionValue(selected);
        return true;

        // Behavioral guidance: missing scalar members are omitted, adapted custom-object members yield null,
        // and successful property results flatten once. Only a missing member recurses through its receiver.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L3180-L3227
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L5462-L5508
        void Collect(object receiver, HashSet<object> active)
        {
            EnterMemberEnumeration(receiver, active);
            try
            {
                foreach (var item in Enumerate(receiver))
                {
                    if (item is not null && TryGetDirectMemberAccess(item, memberName, out var itemValue))
                        selected.AddRange(PowerShellWasmOutput.Enumerate(itemValue));
                    else if (IsSyntheticCountOrLength(memberName))
                        selected.Add(PowerShellWasmOutput.AsNull(item) is null ? 0 : 1);
                    else if (item is PowerShellWasmCustomObject)
                        selected.Add(null);
                    else if (IsMemberEnumerable(item))
                        Collect(item!, active);
                }
            }
            finally { active.Remove(receiver); }
        }
    }

    private static bool IsSyntheticCountOrLength(string memberName) =>
        memberName.Equals("Count", StringComparison.OrdinalIgnoreCase) ||
        memberName.Equals("Length", StringComparison.OrdinalIgnoreCase);

    private static bool IsMemberEnumerable(object? target) =>
        target is IEnumerable or IEnumerator &&
        target is not (string or IDictionary or IReadOnlyDictionary<string, object?>);

    private static void EnterMemberEnumeration(object target, HashSet<object> active)
    {
        // Browser-safe guard: cyclic receivers must fail normally, while repeated noncyclic references still enumerate.
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (!active.Add(target)) throw new InvalidOperationException("Cannot enumerate a member through a cyclic collection.");
    }

    private async ValueTask<object?> EvaluateStaticMemberAccessAsync(
        StaticMemberAccessExpressionAst member,
        CancellationToken cancellationToken)
    {
        var target = await EvaluateExpressionAsync(member.Target, cancellationToken);
        if (PowerShellWasmDotNetBridge.TryGetStaticMember(target, member.MemberName, out var value))
        {
            return value;
        }

        throw new InvalidOperationException($"Static member '{member.MemberName}' is not available on '{target}'.");
    }

    private async ValueTask<object?> EvaluateMethodInvocationAsync(
        MethodInvocationExpressionAst invocation,
        CancellationToken cancellationToken)
    {
        object? receiver;
        string memberName;
        if (invocation.Target is NullConditionalMemberAccessExpressionAst nullConditionalMember)
        {
            receiver = await EvaluateExpressionAsync(nullConditionalMember.Target, cancellationToken);
            if (PowerShellWasmOutput.AsNull(receiver) is null) return null;
            receiver = await EvaluateExpressionAsync(nullConditionalMember.Target, cancellationToken);
            memberName = nullConditionalMember.MemberName;
        }
        else if (invocation.Target is MemberAccessExpressionAst member)
        {
            receiver = await EvaluateExpressionAsync(member.Target, cancellationToken);
            memberName = member.MemberName;
        }
        else if (invocation.Target is ComputedMemberAccessExpressionAst computedMember)
        {
            receiver = await EvaluateExpressionAsync(computedMember.Target, cancellationToken);
            if (computedMember.NullConditional && PowerShellWasmOutput.AsNull(receiver) is null) return null;
            if (computedMember.NullConditional) receiver = await EvaluateExpressionAsync(computedMember.Target, cancellationToken);
            memberName = ToInvariantString(await EvaluateExpressionAsync(computedMember.MemberName, cancellationToken));
        }
        else
        {
            var target = await EvaluateExpressionAsync(invocation.Target, cancellationToken);
            var result = InvokeMethodTarget(target, await EvaluateMethodArgumentsAsync(invocation.Arguments, cancellationToken));
            return result is string text ? executionContext.AsPlainString(text) : result;
        }

        // Arguments and computed names run once, including an unhandled intrinsic overload.
        // Null-conditional receivers use PowerShell's separate gate and access evaluations above.
        var arguments = await EvaluateMethodArgumentsAsync(invocation.Arguments, cancellationToken);
        receiver = PowerShellWasmNoteProperties.Base(receiver);
        if (receiver is PowerShellWasmScriptBlock block &&
            (memberName.Equals("Invoke", StringComparison.OrdinalIgnoreCase) || memberName.Equals("InvokeReturnAsIs", StringComparison.OrdinalIgnoreCase)))
        {
            // Invoke collects all success records, while InvokeReturnAsIs uses normal expression shaping.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/lang/scriptblock.cs
            var context = new PowerShellWasmCommandContext(executionContext, new Dictionary<string, object?>(), arguments, []);
            var processor = block.CreateCommandProcessor(context, hasPipelineInput: false, dotSource: false);
            var records = await CaptureExpressionOutputAsync(async () =>
            {
                if (processor.Preparation is { } prepare) await prepare(cancellationToken);
                await processor.BeginAsync(cancellationToken);
                await processor.CompleteAsync(cancellationToken);
            }, cancellationToken);
            return memberName.Equals("Invoke", StringComparison.OrdinalIgnoreCase)
                ? new Collection<object?>(records.ToList()) : ToCapturedExpressionValue(records);
        }
        if (IsIntrinsicCollectionMethod(memberName))
        {
            var intrinsic = await TryInvokeIntrinsicCollectionMethodAsync(receiver, memberName, arguments, cancellationToken);
            if (intrinsic.Handled) return intrinsic.Value;
        }

        return InvokeInstanceMethod(receiver is string textReceiver ? executionContext.AsPlainString(textReceiver) : receiver, memberName, arguments);
    }

    private object? InvokeInstanceMethod(object? receiver, string memberName, IReadOnlyList<object?> arguments)
    {
        receiver = PowerShellWasmOutput.AsNull(receiver);
        if (receiver is null) throw InvokeMethodOnNull();
        // Bind the existing AST to a fresh local snapshot without exposing the engine or module system.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/lang/scriptblock.cs#L113-L125
        if (receiver is PowerShellWasmScriptBlock block && memberName.Equals("GetNewClosure", StringComparison.OrdinalIgnoreCase))
        {
            if (arguments.Count != 0) throw executionContext.CreateStatementError("System.Management.Automation.MethodException",
                $"Cannot find an overload for \"GetNewClosure\" and the argument count: \"{arguments.Count}\".", "MethodCountCouldNotFindBest");
            return CreateScriptBlock(block.Expression, executionContext.CaptureClosure());
        }
        if (PowerShellWasmDotNetBridge.TryGetInstanceMember(receiver, memberName, out var method) &&
            PowerShellWasmDotNetBridge.TryInvoke(method, arguments, out var value, executionContext)) return value;
        if (TryInvokeEnumeratedMethods(receiver, memberName, arguments, out value)) return value;
        // Resolve against the browser's allowlist only. Type descriptors keep the explicit interop restriction.
        if (receiver is not PowerShellWasmDotNetType && PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(receiver) is { } knownType)
            throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                $"Method invocation failed because [{knownType}] does not contain a method named '{memberName}'.", "MethodNotFound");
        throw MissingInstanceMethod(memberName);
    }

    // PSInvokeMemberBinder reports InvokeMethodOnNull for both direct calls and null members reached during enumeration.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L6695-L6698
    private InvalidOperationException InvokeMethodOnNull() => executionContext.CreateStatementError(
        PowerShellWasmExceptionTypes.Runtime, "You cannot call a method on a null-valued expression.", "InvokeMethodOnNull");

    private static InvalidOperationException MissingInstanceMethod(string name) =>
        new($"Method '{name}' is not available on this value in the browser-safe runtime.");

    private object? InvokeMethodTarget(object? target, IReadOnlyList<object?> arguments, bool viaForEach = false)
    {
        if (PowerShellWasmDotNetBridge.TryInvoke(target, arguments, out var value, executionContext, viaForEach))
        {
            return value;
        }

        throw new InvalidOperationException("Only allowlisted browser-safe .NET methods can be invoked.");
    }

    private async ValueTask<object?[]> EvaluateMethodArgumentsAsync(
        IReadOnlyList<ExpressionAst> arguments,
        CancellationToken cancellationToken)
    {
        var result = new object?[arguments.Count];
        for (var i = 0; i < arguments.Count; i++)
        {
            result[i] = await EvaluateExpressionAsync(arguments[i], cancellationToken);
        }

        return result;
    }

    private static bool IsIntrinsicCollectionMethod(string memberName) =>
        memberName.Equals("ForEach", StringComparison.OrdinalIgnoreCase) ||
        memberName.Equals("Where", StringComparison.OrdinalIgnoreCase);

    private async ValueTask<(bool Handled, object? Value)> TryInvokeIntrinsicCollectionMethodAsync(
        object? target,
        string memberName,
        IReadOnlyList<object?> arguments,
        CancellationToken cancellationToken)
    {
        if (memberName.Equals("ForEach", StringComparison.OrdinalIgnoreCase))
        {
            // A real List<T>.ForEach(Action<T>) takes precedence over PowerShell's intrinsic fallback.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L6815-L6885
            if (target is List<object?> or List<string> or List<int> or List<long> or List<double> or
                List<decimal> or List<bool> or List<byte> or List<DateTime>)
                return (true, await InvokeListForEachAsync(target, arguments, cancellationToken));
            if (arguments.Count == 0) throw MethodCountError(".ForEach(expression [, arguments...])", 0);
            return (true, await InvokeIntrinsicForEachAsync(target, arguments, cancellationToken));
        }

        // PowerShell binds the predicate, mode and count in order before advancing the input.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L6815-L6885
        if (arguments.Count is 0 or > 3)
            throw MethodCountError(".Where({ expression } [, mode [, numberToReturn]])", arguments.Count);
        var expression = PowerShellWasmOutput.AsNull(arguments[0]);
        if (expression is not null and not PowerShellWasmScriptBlock)
            throw CastError("ConvertToFinalInvalidCastException",
                $"Cannot convert the \"{ConversionDisplayText(expression)}\" value of type \"{PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(expression)}\" to type \"System.Management.Automation.ScriptBlock\".");
        var mode = arguments.Count > 1 ? BindWhereMode(arguments[1]) : PowerShellWasmWhereMode.Default;
        var count = arguments.Count > 2 ? (int)CastPrimitive("int", arguments[2])! : 0;
        if (count < 0)
            throw executionContext.CreateStatementError("System.ArgumentOutOfRangeException",
                "The 'numberToReturn' value provided to the third argument of the Where() operator must be greater than zero. " +
                "Please correct the argument's value and try running your script again. (Parameter 'numberToReturn')" +
                $"{Environment.NewLine}Actual value was {count}.", "System.ArgumentOutOfRangeException");
        return (true, await InvokeIntrinsicWhereAsync(target, (PowerShellWasmScriptBlock?)expression,
            mode, count, cancellationToken));
    }

    private Exception MethodCountError(string name, int count) =>
        executionContext.CreateStatementError("System.Management.Automation.MethodException",
            $"Cannot find an overload for \"{name}\" and the argument count: \"{count}\".", "MethodCountCouldNotFindBest");

    private PowerShellWasmWhereMode BindWhereMode(object? value)
    {
        value = PowerShellWasmOutput.AsNull(PowerShellWasmNoteProperties.Base(value));
        try { return PowerShellWasmDotNetBridge.ConvertWhereMode(value); }
        catch (InvalidOperationException) when (!IsOperatorCollection(value))
        {
            const string type = "System.Management.Automation.WhereOperatorSelectionMode";
            var text = ToInvariantString(value);
            var all = Enum.GetNames<PowerShellWasmWhereMode>();
            if (value is bool)
                throw CastError("InvalidCastIConvertible", ConversionMessage(text, type, $"Invalid cast from 'System.Boolean' to '{type}'."));
            if (value is null || long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                var id = value switch
                {
                    null => "nullToEnumInvalidCast",
                    byte or sbyte or short or ushort or int or uint or long or ulong => "UndefinedIntegerToEnum",
                    _ => "EnumParseUndefined"
                };
                var source = value is null ? "null" : $"value \"{text}\"";
                throw CastError(id, $"Cannot convert {source} to type \"{type}\" due to enumeration values that are not valid. " +
                    $"Specify one of the following enumeration values and try again. The possible enumeration values are \"{string.Join(",", all)}\".");
            }
            var names = all.Where(name => name.StartsWith(text, StringComparison.OrdinalIgnoreCase)).ToArray();
            throw CastError("SubstringDisambiguationEnumParseThrewAnException", EnumNameError(text, type, names, all));
        }
    }

    private async ValueTask<object?> InvokeListForEachAsync(object target,
        IReadOnlyList<object?> arguments, CancellationToken cancellationToken)
    {
        if (arguments.Count != 1) throw MethodCountError("ForEach", arguments.Count);
        var argument = PowerShellWasmOutput.AsNull(PowerShellWasmNoteProperties.Base(arguments[0]));
        if (argument is null)
            throw PowerShellWasmDotNetBridge.InstanceMethodError(executionContext, "ForEach", 1,
                new ArgumentNullException(null, "Value cannot be null. (Parameter 'action')"));
        if (argument is not PowerShellWasmScriptBlock action)
        {
            // Only the closed List<T> types selected above reach this method. No delegate construction or script evaluation.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CoreAdapter.cs#L1845-L1864
            var elementType = target.GetType().GenericTypeArguments[0];
            var actionType = $"System.Action`1[{elementType}]";
            var sourceType = argument is PowerShellWasmDotNetType ? "System.RuntimeType" : PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(argument);
            var input = argument is PowerShellWasmDotNetType type ? type.FullName : ConversionDisplayText(argument);
            var cause = argument is bool or char or DateTime
                ? new InvalidCastException($"Invalid cast from '{sourceType}' to 'System.Action`1[[{elementType.AssemblyQualifiedName}]]'.") : null;
            var detail = cause is not null ? ConversionMessage(input, actionType, cause.Message)
                : $"Cannot convert the \"{input}\" value of type \"{sourceType}\" to type \"{actionType}\".";
            throw executionContext.CreateStatementError("System.Management.Automation.MethodException",
                $"Cannot convert argument \"action\", with value: \"{input}\", for \"ForEach\" to type \"{actionType}\": \"{detail}\"",
                "MethodArgumentConversionInvalidCastArgument", new InvalidCastException(detail, cause), PowerShellWasmExceptionTypes.InvalidCast);
        }

        // The list enumerator retains version checks, including a change made by the final callback.
        // https://github.com/dotnet/runtime/blob/60629d14374c56f1cb51819049ad1fa529307f8d/src/libraries/System.Private.CoreLib/src/System/Collections/Generic/List.cs#L638-L658
        using var items = Enumerate(target).GetEnumerator();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { if (!items.MoveNext()) break; }
            catch (InvalidOperationException)
            {
                // Trimmed WebAssembly builds can replace the CLR diagnostic with a resource key.
                throw PowerShellWasmDotNetBridge.InstanceMethodError(executionContext, "ForEach", 1,
                    new InvalidOperationException("Collection was modified; enumeration operation may not execute."));
            }
            try
            {
                await action.InvokeCallbackAsync(PowerShellWasmOutput.NoOutput, [items.Current], null,
                    PowerShellWasmScriptBlockInvocation.Delegate, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException and not ControlFlowException)
            {
                // PowerShell passes through a failing method call inside a delegate without a second wrapper.
                // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CoreAdapter.cs#L611-L616
                var type = PowerShellWasmExceptionTypes.DisplayType(error);
                if (PowerShellWasmExceptionTypes.IsAssignableFrom("System.Management.Automation.MethodException", type)) throw;
                var cause = type is PowerShellWasmExceptionTypes.PreferenceStop or "System.Management.Automation.ValidationMetadataException"
                    ? type : PowerShellWasmExceptionTypes.Runtime;
                throw PowerShellWasmDotNetBridge.InstanceMethodError(executionContext, "ForEach", 1, error, innerType: cause);
            }
        }
        return PowerShellWasmOutput.NoOutput;
    }

    // Behavioral guidance: EnumerableOps.ForEach returns a collection, keeps member results nested, and
    // uses caller-scope callbacks. Only the existing browser-safe member/type allowlist is exposed here.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L2875-L3134
    private async ValueTask<object?> InvokeIntrinsicForEachAsync(object? target,
        IReadOnlyList<object?> arguments, CancellationToken cancellationToken)
    {
        var expression = PowerShellWasmOutput.AsNull(arguments[0]);
        if (expression is null)
            throw executionContext.CreateStatementError("System.ArgumentNullException",
                "Value cannot be null. (Parameter 'expression')", "System.ArgumentNullException");
        var remaining = arguments.Skip(1).ToArray();
        if (expression is PowerShellWasmDotNetType type)
        {
            if (type.FullName.EndsWith("[]", StringComparison.Ordinal))
            {
                var element = type.FullName[..^2];
                return CastArrayValue(NormalizeCastTypeName(element), Enumerate(target).ToArray(),
                    item => ConvertForEachItem(element, item, array: true));
            }
            if (type.FullName.StartsWith("System.Collections.Generic.List[", StringComparison.OrdinalIgnoreCase))
            {
                var list = (IList)CastValue(type.FullName, Array.Empty<object?>())!;
                foreach (var item in Enumerate(target))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    list.Add(CoerceListItemValue(list, item, (element, value) => ConvertForEachItem(element, value)));
                }
                return list;
            }
            return PowerShellWasmDotNetBridge.CreateIntrinsicTypedCollection(type.FullName, Enumerate(target), item =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ConvertForEachItem(type.FullName, item);
            });
        }

        var result = new Collection<object?>();
        if (expression is PowerShellWasmScriptBlock scriptBlock)
        {
            foreach (var item in Enumerate(target))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var output in await scriptBlock.InvokeCallbackAsync(item, remaining, null,
                    PowerShellWasmScriptBlockInvocation.Collection, cancellationToken)) result.Add(output);
            }
            return result;
        }

        var name = ToInvariantString(expression);
        var assignment = remaining.Length == 1 ? remaining[0] : remaining;
        foreach (var rawItem in Enumerate(target))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = PowerShellWasmOutput.AsNull(rawItem);
            // EnumerableOps uses the base Hashtable even when Select-Object attached a note with the same name.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L2999-L3017
            if (PowerShellWasmNoteProperties.Base(item) is Hashtable table)
            {
                if (remaining.Length == 0) result.Add(table[name]);
                else table[name] = PowerShellWasmOutput.AsNull(assignment);
                continue;
            }
            if (item is null)
            {
                if (remaining.Length != 0)
                {
                    const string reason = "Object reference not set to an instance of an object.";
                    throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.MethodInvocation,
                        $"Exception calling \"{name}\" with \"{remaining.Length}\" argument(s): \"{reason}\"",
                        "NullReferenceException", new NullReferenceException(reason), "System.NullReferenceException");
                }
                result.Add(null);
                continue;
            }
            if (name.Length == 0)
                throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                    "Cannot process argument because the value of argument \"name\" is not valid. " +
                    "Change the value of the \"name\" argument and run the operation again.", "Argument", category: "InvalidArgument");

            // Keep an attached field only when it matches. Other dictionaries expose real members, not their keys.
            if (item is PowerShellWasmNoteProperties attached && !attached.Notes.ContainsKey(name)) item = attached.Value;
            object? member;
            var found = item is PowerShellWasmNoteProperties or PowerShellWasmCustomObject or PowerShellWasmExecutionContext.VariableRecord
                ? TryGetDirectMemberAccess(item, name, out member)
                : PowerShellWasmDotNetBridge.TryGetInstanceMember(item, name, out member) ||
                    TryGetCollectionProperty(item, name, out member);
            if (!found)
            {
                if (remaining.Length != 0)
                    throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                        $"The ForEach() operator could not find a member '{name}' on the target object. " +
                        "Please verify that the named member exists and then try running your script again.",
                        "ForEachNonexistentMemberReference", targetObject: item);
                result.Add(null);
            }
            else if (member is PowerShellWasmDotNetMethod method)
                result.Add(PowerShellWasmOutput.AsNull(InvokeMethodTarget(method, remaining, viaForEach: true)));
            else if (remaining.Length == 0)
            {
                // EnumerableOps wraps a found property's value with PSObject.AsPSObject, which rejects null.
                if (PowerShellWasmOutput.AsNull(member) is null)
                    throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                        "Cannot process argument because the value of argument \"obj\" is null. " +
                        "Change the value of argument \"obj\" to a non-null value.", "ArgumentNull", category: "InvalidArgument");
                result.Add(member);
            }
            else if (item is PowerShellWasmCustomObject or PowerShellWasmExecutionContext.VariableRecord ||
                     item is IList && name.Equals("Capacity", StringComparison.OrdinalIgnoreCase) ||
                     item is PowerShellWasmNoteProperties view && view.Notes.ContainsKey(name))
                await SetMemberValueAsync(item, name, assignment, cancellationToken, viaForEach: true);
            else
            {
                var property = PowerShellWasmDotNetBridge.CanonicalPropertyName(name);
                throw executionContext.CreateStatementError("System.Management.Automation.SetValueException",
                    $"\"{property}\" is a ReadOnly property.", "ReadOnlyProperty");
            }
        }
        return result;
    }

    // EnumerableOps converts arrays in one operation, but binds Add(item) for typed collections.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L2886-L2952
    private object? ConvertForEachItem(string typeName, object? item, bool array = false)
    {
        var type = NormalizeCastTypeName(typeName);
        if (!array && item is IList && type is not ("object" or "string" or "bool"))
            throw MethodCountError("Add", 1);
        try
        {
            return type switch
            {
                "string" when IsOperatorCollection(item) => ToExpandableString(item, executionContext.OutputFieldSeparator),
                "datetime" or "system.datetime" or "datetimeoffset" or "system.datetimeoffset" or "timespan" or "system.timespan"
                    => CastTemporal(typeName, item),
                "sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong"
                    or "float" or "double" or "decimal" or "bigint" or "char" or "switch" => CastPrimitive(type, item),
                _ => CastValue(typeName, item)
            };
        }
        catch (InvalidOperationException error) when (error.InnerException is InvalidCastException)
        {
            PowerShellWasmDotNetBridge.TryResolveTypeName(typeName, out var target);
            if (array)
                throw CastError("InvalidCastExceptionEnumerableToArray",
                    ConversionMessage("System.Collections.Generic.List`1[System.Object]", target + "[]", error.Message));
            throw executionContext.CreateStatementError("System.Management.Automation.MethodException",
                $"Cannot convert argument \"item\", with value: \"{ConversionDisplayText(item)}\", for \"Add\" to type \"{target}\": \"{error.Message}\"",
                "MethodArgumentConversionInvalidCastArgument", error.InnerException, PowerShellWasmExceptionTypes.InvalidCast);
        }
    }

    // Where evaluates lazily: stopping modes leave an existing iterator at the last consumed item.
    // Split stops invoking the predicate once its match quota is reached, then drains the remainder.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L2658-L2866
    private async ValueTask<object?> InvokeIntrinsicWhereAsync(object? target, PowerShellWasmScriptBlock? predicate,
        PowerShellWasmWhereMode mode, int count, CancellationToken cancellationToken)
    {
        if (predicate is null) return SelectWithoutPredicate(target, mode, count, cancellationToken);
        if (mode is PowerShellWasmWhereMode.First or PowerShellWasmWhereMode.Last && count == 0) count = 1;
        var selected = new Collection<object?>();
        var rejected = new Collection<object?>();
        var skipping = mode == PowerShellWasmWhereMode.SkipUntil;
        foreach (var item in Enumerate(target))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mode == PowerShellWasmWhereMode.Split && count != 0 && selected.Count == count)
            {
                rejected.Add(item);
                continue;
            }
            var matches = mode == PowerShellWasmWhereMode.SkipUntil && !skipping ||
                ToBoolean(ToCapturedExpressionValue(await predicate.InvokeCallbackAsync(item, null, null,
                    PowerShellWasmScriptBlockInvocation.Collection, cancellationToken)));
            if (mode == PowerShellWasmWhereMode.Until)
            {
                if (matches) break;
                selected.Add(item);
            }
            else if (matches)
            {
                skipping = false;
                selected.Add(item);
                if (mode == PowerShellWasmWhereMode.Last && selected.Count > count) selected.RemoveAt(0);
            }
            else if (mode == PowerShellWasmWhereMode.Split) rejected.Add(item);

            if (count != 0 && selected.Count == count &&
                mode is not PowerShellWasmWhereMode.Last and not PowerShellWasmWhereMode.Split) break;
        }
        return mode == PowerShellWasmWhereMode.Split ? new object?[] { selected, rejected } : selected;
    }

    private object? SelectWithoutPredicate(object? target, PowerShellWasmWhereMode mode, int count,
        CancellationToken cancellationToken)
    {
        if (mode == PowerShellWasmWhereMode.Default)
            throw executionContext.CreateStatementError("System.InvalidOperationException",
                "If the expression passed to the Where() operator is null then you must specify a non-Default value for the selection mode argument. " +
                "Please change the value of the mode argument to a value other than Default and try running your script again.",
                "System.InvalidOperationException");
        if (count == 0) count = 1;
        using var iterator = Enumerate(target).GetEnumerator();
        bool MoveNext()
        {
            cancellationToken.ThrowIfCancellationRequested();
            return iterator.MoveNext();
        }
        if (mode == PowerShellWasmWhereMode.Last)
        {
            var tail = new Queue<object?>();
            while (MoveNext())
            {
                if (tail.Count == count) tail.Dequeue();
                tail.Enqueue(iterator.Current);
            }
            return tail.Count == 0 && count == 1 ? new object?[] { null } : tail.ToArray();
        }
        if (mode == PowerShellWasmWhereMode.SkipUntil)
        {
            for (var i = 0; i < count && MoveNext(); i++) { }
            var rest = new List<object?>();
            while (MoveNext()) rest.Add(iterator.Current);
            return rest.ToArray();
        }
        var head = new object?[count];
        for (var i = 0; i < count && MoveNext(); i++) head[i] = iterator.Current;
        if (mode != PowerShellWasmWhereMode.Split) return head;
        var remainder = new List<object?>();
        while (MoveNext()) remainder.Add(iterator.Current);
        return new object?[] { head, remainder.ToArray() };
    }

    private bool TryInvokeEnumeratedMethods(
        object target,
        string memberName,
        IReadOnlyList<object?> arguments,
        out object? value)
    {
        value = null;
        if (!IsMemberEnumerable(target)) return false;
        var selected = new List<object?>();
        var foundMethod = false;
        Collect(target, new HashSet<object>(ReferenceEqualityComparer.Instance));
        if (!foundMethod) throw MissingInstanceMethod(memberName);
        value = ToCapturedExpressionValue(selected);
        return true;

        // Retain the receiver and method name rather than invoking previously enumerated property values.
        // Earlier side effects survive failure, but return values are buffered until the complete traversal succeeds.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L3230-L3325
        void Collect(object receiver, HashSet<object> active)
        {
            EnterMemberEnumeration(receiver, active);
            try
            {
                foreach (var item in Enumerate(receiver))
                {
                    if (PowerShellWasmOutput.AsNull(item) is null) throw InvokeMethodOnNull();
                    if (PowerShellWasmDotNetBridge.TryGetInstanceMember(item!, memberName, out var method) &&
                        PowerShellWasmDotNetBridge.TryInvoke(method, arguments, out var itemValue, executionContext))
                    {
                        foundMethod = true;
                        selected.AddRange(PowerShellWasmOutput.Enumerate(itemValue));
                    }
                    else if (IsMemberEnumerable(item)) Collect(item!, active);
                    else throw MissingInstanceMethod(memberName);
                }
            }
            finally { active.Remove(receiver); }
        }
    }

    private async ValueTask<object?> EvaluateIndexAsync(IndexExpressionAst index, CancellationToken cancellationToken)
    {
        var target = await EvaluateExpressionAsync(index.Target, cancellationToken);
        // Native uses separate null-gate and access evaluations, so a nonnull receiver runs twice.
        // A null or no-output receiver produces actual null and skips the index expression entirely.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L6597-L6633
        if (index.NullConditional && PowerShellWasmOutput.AsNull(target) is null) return null;
        if (index.NullConditional) target = await EvaluateExpressionAsync(index.Target, cancellationToken);
        var indexValue = await EvaluateExpressionAsync(index.Index, cancellationToken);
        return EvaluateIndex(target, indexValue, HasObjectIndexConstraint(index.Index),
            index.Index is ArrayExpressionAst { Items.Count: > 1 });
    }

    // Explicit object casts select OrderedDictionary's key overload even when the runtime value is an Int32.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L6597-L6620
    private static bool HasObjectIndexConstraint(ExpressionAst index) => index switch
    {
        ParenthesizedExpressionAst parenthesized => HasObjectIndexConstraint(parenthesized.Expression),
        CastExpressionAst cast => NormalizeCastTypeName(cast.TypeName) is "object" or "psobject" or "system.management.automation.psobject",
        _ => false
    };

    // Native slicing preserves array identity and filters only AutomationNull, not actual null values.
    // Direct comma indexes on non-array indexers retain failed slots; one enumerable index filters them.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L4001-L4530
    private object? EvaluateIndex(object? receiver, object? key, bool keyOnly = false, bool multipleIndexes = false)
    {
        var (target, indexValue) = IndexOperands(receiver, key);
        if (target is PowerShellWasmCustomObject.Properties properties)
            return properties.Find(ToInvariantString(indexValue));
        if (TryGetDictionaryIndex(target, indexValue, keyOnly, multipleIndexes, out var dictionaryValue))
        {
            return dictionaryValue;
        }

        var slicing = IsOperatorCollection(indexValue);
        if (target is not string and not IList)
        {
            // Objects without an indexer are their own scalar element at 0/-1, including explicit enumerators.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/ArrayOps.cs#L271-L300
            return !slicing && (ValuesEqual(0, indexValue, false) || ValuesEqual(-1, indexValue, false))
                ? target : PowerShellWasmOutput.NoOutput;
        }

        var length = target is string text ? text.Length : ((IList)target).Count;
        object? Read(object? item)
        {
            item = PowerShellWasmOutput.AsNull(item);
            // GroupCollection uses its string indexer even for numeric-looking names, and returns an empty Group for misses.
            // https://github.com/dotnet/runtime/blob/60629d14374c56f1cb51819049ad1fa529307f8d/src/libraries/System.Text.RegularExpressions/src/System/Text/RegularExpressions/GroupCollection.cs#L38-L40
            if (target is GroupCollection namedGroups && item is string groupName) return namedGroups[groupName];
            // An unavailable conversion is an error; a supported conversion that fails returns a missing slot.
            if (!CanConvertIndex(item))
            {
                if (target is not (Array or string)) return PowerShellWasmOutput.NoOutput;
                // PSGetIndexBinder uses the receiver in this diagnostic when no integer conversion exists for the key.
                throw IndexConversionError(target);
            }
            try
            {
                var position = (int)ConvertNumericValue("int", item);
                if (position < 0) position += length;
                if (target is GroupCollection groups) return groups[position];
                if (position >= 0 && position < length)
                    return target is string characters ? characters[position] : ((IList)target)[position];
            }
            catch (Exception error) when (error is FormatException or OverflowException or InvalidOperationException) { }
            return slicing ? PowerShellWasmOutput.NoOutput : null;
        }

        if (!slicing) return Read(indexValue);
        var selected = new List<object?>();
        foreach (var item in Enumerate(indexValue))
        {
            var value = Read(item);
            if (multipleIndexes && target is not Array || !PowerShellWasmOutput.IsNoOutput(value)) selected.Add(value);
        }
        return selected.ToArray();
    }

    private static bool CanConvertIndex(object? value) =>
        value is null or bool or char or string or PowerShellWasmSwitchParameter || IsNumericValue(value);

    private (object Target, object Index) IndexOperands(object? receiver, object? key) =>
        (PowerShellWasmOutput.AsNull(PowerShellWasmNoteProperties.Base(receiver)) ?? throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
            "Cannot index into a null array.", "NullArray"),
         PowerShellWasmOutput.AsNull(key) ?? throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
            "Index operation failed; the array index evaluated to null.", "NullArrayIndex"));

    private Exception IndexConversionError(object value) => CastError("ConvertToFinalInvalidCastException",
        $"Cannot convert the \"{ConversionDisplayText(value)}\" value of type \"{PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(value)}\" to type \"System.Int32\".");

    private static bool TryGetDictionaryIndex(object target, object index, bool keyOnly, bool multipleIndexes, out object? value)
    {
        value = null;
        if (target is PowerShellWasmCustomObject) return false;
        var stringKeys = target is IDictionary<string, object?> or IReadOnlyDictionary<string, object?>;
        var dictionary = target as IDictionary;
        if (dictionary is null && target is IReadOnlyDictionary<string, object?> properties)
            dictionary = new Dictionary<string, object?>(properties, StringComparer.OrdinalIgnoreCase);
        if (dictionary is null)
        {
            return false;
        }
        var slicing = IsOperatorCollection(index);
        object? Read(object? key)
        {
            key = PowerShellWasmOutput.AsNull(key);
            // A null key is an invalid lookup. Native slicing filters that failed lookup independently
            // of valid keys whose stored value is null and keys absent from the dictionary.
            if (key is null) return PowerShellWasmOutput.NoOutput;
            if (stringKeys) key = ToInvariantString(key);
            if (!keyOnly && dictionary is OrderedDictionary ordered && key is int position)
            {
                // Native ordered reads permit negative indexes; writes use the strict BCL indexer.
                // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L4157-L4193
                if (position < 0) position += ordered.Count;
                return position >= 0 && position < ordered.Count ? ordered[position]
                    : slicing ? PowerShellWasmOutput.NoOutput : null;
            }
            return dictionary.Contains(key) ? dictionary[key] : null;
        }
        value = slicing ? Enumerate(index).Select(Read)
            .Where(item => multipleIndexes || !PowerShellWasmOutput.IsNoOutput(item)).ToArray() : Read(index);
        return true;
    }

    private async ValueTask<object> EvaluateUnaryAsync(UnaryExpressionAst unary, CancellationToken cancellationToken)
    {
        var value = PowerShellWasmNoteProperties.Base(await EvaluateExpressionAsync(unary.Operand, cancellationToken));
        // Behavioral guidance: Compiler.VisitUnaryExpression lowers +/- to numeric 0 +/- operand.
        // https://github.com/PowerShell/PowerShell/blob/v7.5.2/src/System.Management.Automation/engine/parser/Compiler.cs#L5460-L5478
        return unary.Operator switch
        {
            PowerShellWasmUnaryOperator.Plus => NumericArithmetic(0, value, PowerShellWasmBinaryOperator.Add),
            PowerShellWasmUnaryOperator.Minus => NumericArithmetic(0, value, PowerShellWasmBinaryOperator.Subtract),
            PowerShellWasmUnaryOperator.Not => !ToBoolean(value),
            PowerShellWasmUnaryOperator.BitwiseNot => BitwiseNot(value),
            PowerShellWasmUnaryOperator.Join => executionContext.AsPlainString(Join(value, string.Empty)),
            PowerShellWasmUnaryOperator.Split or PowerShellWasmUnaryOperator.CaseSensitiveSplit => SplitWhitespace(value),
            _ => value ?? string.Empty
        };
    }

    private async ValueTask<object?> EvaluateTernaryAsync(TernaryExpressionAst ternary, CancellationToken cancellationToken) =>
        ToBoolean(await EvaluateExpressionAsync(ternary.Condition, cancellationToken))
            ? await EvaluateExpressionAsync(ternary.IfTrue, cancellationToken)
            : await EvaluateExpressionAsync(ternary.IfFalse, cancellationToken);

    private async ValueTask<object?> EvaluateBinaryAsync(BinaryExpressionAst binary, CancellationToken cancellationToken)
    {
        var left = await EvaluateExpressionAsync(binary.Left, cancellationToken);
        if (binary.Operator == PowerShellWasmBinaryOperator.NullCoalesce)
        {
            return PowerShellWasmOutput.AsNull(left) ?? await EvaluateExpressionAsync(binary.Right, cancellationToken);
        }

        if (binary.Operator == PowerShellWasmBinaryOperator.LogicalAnd)
        {
            return ToBoolean(left) && ToBoolean(await EvaluateExpressionAsync(binary.Right, cancellationToken));
        }

        if (binary.Operator == PowerShellWasmBinaryOperator.LogicalOr)
        {
            return ToBoolean(left) || ToBoolean(await EvaluateExpressionAsync(binary.Right, cancellationToken));
        }

        if (binary.Operator is PowerShellWasmBinaryOperator.TypeIs or PowerShellWasmBinaryOperator.TypeIsNot or PowerShellWasmBinaryOperator.TypeAs)
        {
            var type = GetTypeOperatorName(binary.Right);
            var result = ApplyTypeOperator(left, binary.Operator, type);
            return binary.Operator == PowerShellWasmBinaryOperator.TypeAs ? executionContext.CompleteStringConversion(type, result) : result;
        }

        var right = await EvaluateExpressionAsync(binary.Right, cancellationToken);
        if (binary.Operator is PowerShellWasmBinaryOperator.Split or PowerShellWasmBinaryOperator.CaseSensitiveSplit)
            return await SplitAsync(left, right, binary.Operator == PowerShellWasmBinaryOperator.Split, cancellationToken);
        if (binary.Operator is PowerShellWasmBinaryOperator.Replace or PowerShellWasmBinaryOperator.CaseSensitiveReplace)
            return await ReplaceAsync(left, right, binary.Operator == PowerShellWasmBinaryOperator.CaseSensitiveReplace, cancellationToken);
        return EvaluateOperator(left, binary.Operator, right);
    }

    internal object? EvaluateOperator(object? left, PowerShellWasmBinaryOperator op, object? right)
    {
        if (!IsCollectionComparisonOperator(op) ||
            !TryEnumerateCollectionOperatorOperand(PowerShellWasmNoteProperties.ForEnumeration(left), out var items))
            return ApplyBinaryOperator(left, op, right);

        // ParserOps.LikeOperator returns the matching strings. Other comparisons retain the original elements.
        // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/lang/parserutils.cs#L1128-L1165
        if (op is PowerShellWasmBinaryOperator.Like or PowerShellWasmBinaryOperator.NotLike
            or PowerShellWasmBinaryOperator.CaseSensitiveLike or PowerShellWasmBinaryOperator.CaseSensitiveNotLike)
        {
            items = items.Select(ToExpandableString);
            right = ToExpandableString(right);
        }
        return items.Where(item => ApplyBinaryOperator(item, op, right) is true).ToArray();
    }

    internal static bool TryEnumerateCollectionOperatorOperand(
        object? value,
        out IEnumerable<object?> items)
    {
        items = [];
        if (value is null or string or System.Collections.IDictionary or IReadOnlyDictionary<string, object?> ||
            value is not (IEnumerable or IEnumerator))
        {
            return false;
        }

        items = Enumerate(value);
        return true;
    }

    private static bool IsCollectionComparisonOperator(PowerShellWasmBinaryOperator op) =>
        op is PowerShellWasmBinaryOperator.Equal
            or PowerShellWasmBinaryOperator.NotEqual
            or PowerShellWasmBinaryOperator.GreaterThan
            or PowerShellWasmBinaryOperator.GreaterThanOrEqual
            or PowerShellWasmBinaryOperator.LessThan
            or PowerShellWasmBinaryOperator.LessThanOrEqual
            or PowerShellWasmBinaryOperator.Like
            or PowerShellWasmBinaryOperator.NotLike
            or PowerShellWasmBinaryOperator.CaseSensitiveEqual
            or PowerShellWasmBinaryOperator.CaseSensitiveNotEqual
            or PowerShellWasmBinaryOperator.CaseSensitiveGreaterThan
            or PowerShellWasmBinaryOperator.CaseSensitiveGreaterThanOrEqual
            or PowerShellWasmBinaryOperator.CaseSensitiveLessThan
            or PowerShellWasmBinaryOperator.CaseSensitiveLessThanOrEqual
            or PowerShellWasmBinaryOperator.CaseSensitiveLike
            or PowerShellWasmBinaryOperator.CaseSensitiveNotLike;

    private object? ApplyBinaryOperator(object? left, PowerShellWasmBinaryOperator op, object? right)
    {
        left = PowerShellWasmNoteProperties.Base(left);
        right = PowerShellWasmNoteProperties.Base(right);
        object? result = op switch
        {
            PowerShellWasmBinaryOperator.Add => Add(left, right),
            PowerShellWasmBinaryOperator.Subtract => NumericArithmetic(left, right, op),
            PowerShellWasmBinaryOperator.Multiply => Multiply(left, right),
            PowerShellWasmBinaryOperator.Divide => NumericArithmetic(left, right, op),
            PowerShellWasmBinaryOperator.Remainder => NumericArithmetic(left, right, op),
            PowerShellWasmBinaryOperator.Range => CreateRange(left, right).ToArray(),
            PowerShellWasmBinaryOperator.Format => Format(left, right),
            PowerShellWasmBinaryOperator.LogicalXor => ToBoolean(left) ^ ToBoolean(right),
            PowerShellWasmBinaryOperator.BitwiseAnd or PowerShellWasmBinaryOperator.BitwiseOr
                or PowerShellWasmBinaryOperator.BitwiseXor => BitwiseBinary(left, right, op),
            PowerShellWasmBinaryOperator.Join => Join(left, right),
            PowerShellWasmBinaryOperator.ShiftLeft or PowerShellWasmBinaryOperator.ShiftRight => ShiftNumber(left, right, op),
            PowerShellWasmBinaryOperator.Equal => ValuesEqual(left, right, caseSensitive: false),
            PowerShellWasmBinaryOperator.NotEqual => !ValuesEqual(left, right, caseSensitive: false),
            PowerShellWasmBinaryOperator.GreaterThan => CompareValues(left, right, caseSensitive: false) > 0,
            PowerShellWasmBinaryOperator.GreaterThanOrEqual => CompareValues(left, right, caseSensitive: false) >= 0,
            PowerShellWasmBinaryOperator.LessThan => CompareValues(left, right, caseSensitive: false) < 0,
            PowerShellWasmBinaryOperator.LessThanOrEqual => CompareValues(left, right, caseSensitive: false) <= 0,
            PowerShellWasmBinaryOperator.Like => WildcardMatch(left, right, caseSensitive: false),
            PowerShellWasmBinaryOperator.NotLike => !WildcardMatch(left, right, caseSensitive: false),
            PowerShellWasmBinaryOperator.Match => MatchOperator(left, right, caseSensitive: false, negate: false),
            PowerShellWasmBinaryOperator.NotMatch => MatchOperator(left, right, caseSensitive: false, negate: true),
            PowerShellWasmBinaryOperator.Contains => Contains(left, right, caseSensitive: false),
            PowerShellWasmBinaryOperator.NotContains => !Contains(left, right, caseSensitive: false),
            PowerShellWasmBinaryOperator.In => Contains(right, left, caseSensitive: false),
            PowerShellWasmBinaryOperator.NotIn => !Contains(right, left, caseSensitive: false),
            PowerShellWasmBinaryOperator.TypeIs => TypeMatches(left, ToInvariantString(right)),
            PowerShellWasmBinaryOperator.TypeIsNot => !TypeMatches(left, ToInvariantString(right)),
            PowerShellWasmBinaryOperator.TypeAs => TryCastAs(ToInvariantString(right), left),
            PowerShellWasmBinaryOperator.CaseSensitiveEqual => ValuesEqual(left, right, caseSensitive: true),
            PowerShellWasmBinaryOperator.CaseSensitiveNotEqual => !ValuesEqual(left, right, caseSensitive: true),
            PowerShellWasmBinaryOperator.CaseSensitiveGreaterThan => CompareValues(left, right, caseSensitive: true) > 0,
            PowerShellWasmBinaryOperator.CaseSensitiveGreaterThanOrEqual => CompareValues(left, right, caseSensitive: true) >= 0,
            PowerShellWasmBinaryOperator.CaseSensitiveLessThan => CompareValues(left, right, caseSensitive: true) < 0,
            PowerShellWasmBinaryOperator.CaseSensitiveLessThanOrEqual => CompareValues(left, right, caseSensitive: true) <= 0,
            PowerShellWasmBinaryOperator.CaseSensitiveLike => WildcardMatch(left, right, caseSensitive: true),
            PowerShellWasmBinaryOperator.CaseSensitiveNotLike => !WildcardMatch(left, right, caseSensitive: true),
            PowerShellWasmBinaryOperator.CaseSensitiveMatch => MatchOperator(left, right, caseSensitive: true, negate: false),
            PowerShellWasmBinaryOperator.CaseSensitiveNotMatch => MatchOperator(left, right, caseSensitive: true, negate: true),
            PowerShellWasmBinaryOperator.CaseSensitiveContains => Contains(left, right, caseSensitive: true),
            PowerShellWasmBinaryOperator.CaseSensitiveNotContains => !Contains(left, right, caseSensitive: true),
            PowerShellWasmBinaryOperator.CaseSensitiveIn => Contains(right, left, caseSensitive: true),
            PowerShellWasmBinaryOperator.CaseSensitiveNotIn => !Contains(right, left, caseSensitive: true),
            _ => left
        };
        return result is string text ? executionContext.AsPlainString(text) : result;
    }

    private object? ApplyTypeOperator(object? left, PowerShellWasmBinaryOperator op, string typeName) =>
        op switch
        {
            PowerShellWasmBinaryOperator.TypeIs => TypeMatches(left, typeName),
            PowerShellWasmBinaryOperator.TypeIsNot => !TypeMatches(left, typeName),
            PowerShellWasmBinaryOperator.TypeAs => TryCastAs(typeName, left),
            _ => throw new InvalidOperationException($"Operator '{op}' is not a type operator.")
        };

    private static string GetTypeOperatorName(ExpressionAst expression) =>
        expression switch
        {
            TypeLiteralExpressionAst typeLiteral => typeLiteral.TypeName,
            ParenthesizedExpressionAst parenthesized => GetTypeOperatorName(parenthesized.Expression),
            StringExpressionAst text => text.Value,
            BareWordExpressionAst bareWord => bareWord.Value,
            _ => throw new InvalidOperationException("Type operators require a browser-safe type literal such as [string] or [int].")
        };

    private object? TryCastAs(string typeName, object? value)
    {
        try
        {
            return CastInScope(typeName, NormalizeCastTypeName(typeName) == "object" ? value : PowerShellWasmOutput.AsNull(value));
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or OverflowException)
        {
            return null;
        }
    }

    private static bool TypeMatches(object? value, string typeName)
    {
        value = PowerShellWasmOutput.AsNull(PowerShellWasmNoteProperties.Base(value));
        if (value is null)
        {
            return false;
        }

        if (PowerShellWasmDotNetBridge.TryTypeMatches(typeName, value, out var dotNetMatches))
        {
            return dotNetMatches;
        }

        return NormalizeCastTypeName(typeName) switch
        {
            "object" => true,
            "string" => value is string,
            "char" => value is char,
            "scriptblock" or "system.management.automation.scriptblock" => value is PowerShellWasmScriptBlock,
            "bool" => value is bool,
            "switch" => value is PowerShellWasmSwitchParameter,
            "int" => value is int,
            "long" => value is long,
            "double" => value is double,
            "decimal" => value is decimal,
            "byte" => value is byte,
            "sbyte" => value is sbyte,
            "short" => value is short,
            "ushort" => value is ushort,
            "uint" => value is uint,
            "ulong" => value is ulong,
            "float" => value is float,
            "bigint" => value is BigInteger,
            "object[]" => value is object?[],
            "string[]" => value.GetType() == typeof(string[]),
            "char[]" => value.GetType() == typeof(char[]),
            "bool[]" => value.GetType() == typeof(bool[]),
            "switch[]" => value is PowerShellWasmSwitchParameter[],
            "int[]" => value.GetType() == typeof(int[]),
            "long[]" => value.GetType() == typeof(long[]),
            "double[]" => value.GetType() == typeof(double[]),
            "byte[]" => value.GetType() == typeof(byte[]),
            "sbyte[]" => value.GetType() == typeof(sbyte[]),
            "short[]" => value.GetType() == typeof(short[]),
            "ushort[]" => value.GetType() == typeof(ushort[]),
            "uint[]" => value.GetType() == typeof(uint[]),
            "ulong[]" => value.GetType() == typeof(ulong[]),
            "float[]" => value.GetType() == typeof(float[]),
            "decimal[]" => value.GetType() == typeof(decimal[]),
            "bigint[]" => value.GetType() == typeof(BigInteger[]),
            _ => throw new InvalidOperationException($"Type operator target '[{typeName}]' is not available in this browser-safe runtime.")
        };
    }

    // Behavioral guidance: PSBinaryOperationBinder.BinaryAdd/BinaryMultiply dispatch on the left operand.
    // https://github.com/PowerShell/PowerShell/blob/v7.5.2/src/System.Management.Automation/engine/runtime/Binding/Binders.cs
    // Browser-safe adaptation: supported values only; no arbitrary operator overload or reflection dispatch.
    private object? Add(object? left, object? right)
    {
        left = PowerShellWasmOutput.AsNull(left);
        right = PowerShellWasmOutput.AsNull(right);
        if (left is null)
        {
            return right;
        }

        if (left is string or char)
        {
            return ToInvariantString(left) + ToExpandableString(right);
        }

        if (IsOperatorCollection(left))
        {
            return EnumerateOperatorOperand(left).Concat(EnumerateOperatorOperand(right)).ToArray();
        }

        if (left is System.Collections.IDictionary leftDictionary)
        {
            if (right is not System.Collections.IDictionary rightDictionary)
            {
                throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                    "A hash table can only be added to another hash table.", "AddHashTableToNonHashTable");
            }

            // Native dictionary addition preserves an ordered left operand and rejects duplicate keys.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/MiscOps.cs#L1407-L1461
            IDictionary result = leftDictionary is OrderedDictionary
                ? new OrderedDictionary(StringComparer.OrdinalIgnoreCase) : new PowerShellWasmHashtable();
            foreach (var dictionary in new[] { leftDictionary, rightDictionary })
            {
                foreach (System.Collections.DictionaryEntry entry in dictionary)
                {
                    if (result.Contains(entry.Key))
                    {
                        var existing = entry.Key is string key ? result.Keys.OfType<string>().First(
                            name => name.Equals(key, StringComparison.OrdinalIgnoreCase)) : entry.Key;
                        throw executionContext.CreateStatementError("System.ArgumentException",
                            $"Item has already been added. Key in dictionary: '{existing}'  Key being added: '{entry.Key}'",
                            "System.ArgumentException");
                    }
                    result.Add(entry.Key, entry.Value);
                }
            }

            return result;
        }

        return NumericArithmetic(left, right, PowerShellWasmBinaryOperator.Add);
    }

    private object? Multiply(object? left, object? right)
    {
        left = PowerShellWasmOutput.AsNull(left);
        right = PowerShellWasmOutput.AsNull(right);
        if (left is null)
        {
            return null;
        }

        if (left is string || IsOperatorCollection(left))
        {
            var countValue = right is string ? GetArithmeticOperand(right, 0) : right;
            var repetitions = left is string ? (long)(int)CastPrimitive("int", countValue)! : (uint)CastPrimitive("uint", countValue)!;
            if (repetitions > int.MaxValue && left is ICollection { Count: 0 }) repetitions = 0;
            var count = checked((int)repetitions);
            if (count < 0)
            {
                throw executionContext.CreateStatementError("System.ArgumentOutOfRangeException",
                    $"times ('{count}') must be a non-negative value. (Parameter 'times'){Environment.NewLine}Actual value was {count}.",
                    "System.ArgumentOutOfRangeException");
            }

            if (left is string text)
            {
                if (count == 0 || text.Length == 0)
                {
                    return string.Empty;
                }

                var result = new StringBuilder(checked(text.Length * count));
                for (var i = 0; i < count; i++)
                {
                    result.Append(text);
                }

                return result.ToString();
            }

            return left switch
            {
                string[] values => RepeatArray(values, count),
                int[] values when values.GetType() == typeof(int[]) => RepeatArray(values, count),
                long[] values when values.GetType() == typeof(long[]) => RepeatArray(values, count),
                double[] values when values.GetType() == typeof(double[]) => RepeatArray(values, count),
                decimal[] values when values.GetType() == typeof(decimal[]) => RepeatArray(values, count),
                byte[] values when values.GetType() == typeof(byte[]) => RepeatArray(values, count),
                sbyte[] values when values.GetType() == typeof(sbyte[]) => RepeatArray(values, count),
                short[] values when values.GetType() == typeof(short[]) => RepeatArray(values, count),
                ushort[] values when values.GetType() == typeof(ushort[]) => RepeatArray(values, count),
                uint[] values when values.GetType() == typeof(uint[]) => RepeatArray(values, count),
                ulong[] values when values.GetType() == typeof(ulong[]) => RepeatArray(values, count),
                float[] values when values.GetType() == typeof(float[]) => RepeatArray(values, count),
                BigInteger[] values when values.GetType() == typeof(BigInteger[]) => RepeatArray(values, count),
                bool[] values when values.GetType() == typeof(bool[]) => RepeatArray(values, count),
                PowerShellWasmSwitchParameter[] values => RepeatArray(values, count),
                char[] values when values.GetType() == typeof(char[]) => RepeatArray(values, count),
                DateTime[] values => RepeatArray(values, count),
                _ => RepeatArray(EnumerateOperatorOperand(left).ToArray(), count)
            };
        }

        if (left is bool or char && right is not BigInteger)
        {
            var rightType = right is null ? "$null" : PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(right);
            if (right is string or IDictionary || IsOperatorCollection(right))
                throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                    $"Method invocation failed because [{rightType}] does not contain a method named 'op_Multiply'.", "MethodNotFound");
            throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                $"The operation '[{PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(left)}] * [{rightType}]' is not defined.",
                "NotADefinedOperationForType");
        }

        return NumericArithmetic(left, right, PowerShellWasmBinaryOperator.Multiply);
    }

    private static T[] RepeatArray<T>(T[] values, int count)
    {
        if (values.Length == 0 || count == 0)
        {
            return [];
        }

        var result = new T[checked(values.Length * count)];
        for (var offset = 0; offset < result.Length; offset += values.Length)
        {
            Array.Copy(values, 0, result, offset, values.Length);
        }

        return result;
    }

    private static bool IsOperatorCollection(object? value) =>
        value is (IEnumerable or IEnumerator) and not string and not System.Collections.IDictionary
            and not IReadOnlyDictionary<string, object?>;

    // Unlike pipeline enumeration, concatenation retains explicit nulls and enumerates byte arrays.
    private static IEnumerable<object?> EnumerateOperatorOperand(object? value) =>
        IsOperatorCollection(value) ? Enumerate(value) : [value];

    private static object ToArithmeticNumber(object? value)
    {
        value = PowerShellWasmOutput.AsNull(value);
        if (value is null) return 0;
        if (value is bool boolean) return boolean ? 1 : 0;
        if (value is sbyte or byte or short or ushort) return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        if (value is char character) return (int)character;
        if (value is RegexOptions options) return (int)options;
        if (value is ScopedItemOptions scoped) return (int)scoped;
        if (value is PowerShellWasmActionPreference preference) return (int)preference;
        if (value is float single) return (double)single;
        if (value is int or uint or long or ulong or double or decimal or BigInteger) return value;
        if (value is string text)
        {
            return ParseArithmeticNumber(text);
        }

        throw new InvalidOperationException($"Value '{value}' is not numeric.");
    }

    private static object ParseArithmeticNumber(string text)
    {
        var token = text.Trim();
        if (token.Length == 0) return 0;
        if (PowerShellWasmNumericLiteral.TryParse(token, out var literal)) return literal;

        var multiplier = 1L;
        var units = new[] { "kb", "mb", "gb", "tb", "pb" };
        for (var i = 0; i < units.Length; i++)
        {
            if (token.EndsWith(units[i], StringComparison.OrdinalIgnoreCase))
            {
                multiplier = 1L << ((i + 1) * 10);
                token = token[..^2];
                break;
            }
        }

        if (token.Length == 0) throw new InvalidOperationException($"Value '{text}' is not numeric.");
        var negative = token.StartsWith('-');
        var unsigned = token[0] is '+' or '-' ? token[1..] : token;
        var radix = unsigned.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 16
            : unsigned.StartsWith("0b", StringComparison.OrdinalIgnoreCase) ? 2 : 10;
        var forceLong = token.EndsWith('l') || token.EndsWith('L');
        var forceDecimal = radix == 10 && (token.EndsWith('d') || token.EndsWith('D'));
        if (forceLong || forceDecimal)
        {
            token = token[..^1];
            unsigned = unsigned[..^1];
        }

        object value;
        if (radix != 10)
        {
            var digits = unsigned[2..];
            if (radix == 2 && digits.Length == 0
                || digits.Any(ch => radix == 2 ? ch is not ('0' or '1') : !char.IsAsciiHexDigit(ch)))
            {
                throw new InvalidOperationException($"Value '{text}' is not numeric.");
            }

            var bits = digits.Length == 0 ? 0UL : Convert.ToUInt64(digits, radix);
            if (!forceLong && (digits.Length <= (radix == 16 ? 8 : 32)
                || digits.Length < (radix == 16 ? 16 : 64) && bits <= int.MaxValue))
            {
                var integer = unchecked((int)bits);
                value = negative && integer == int.MinValue ? (object)-(long)integer : negative ? -integer : integer;
            }
            else
            {
                var integer = unchecked((long)bits);
                value = negative ? checked(-integer) : integer;
            }
        }
        else
        {
            var integerStyle = NumberStyles.Integer | NumberStyles.AllowThousands;
            var realStyle = NumberStyles.Float | NumberStyles.AllowThousands;
            if (forceDecimal)
            {
                value = decimal.Parse(token, realStyle, CultureInfo.InvariantCulture);
            }
            else if (!forceLong && int.TryParse(token, integerStyle, CultureInfo.InvariantCulture, out var integer))
            {
                value = integer;
            }
            else if (long.TryParse(token, integerStyle, CultureInfo.InvariantCulture, out var longInteger))
            {
                value = longInteger;
            }
            else
            {
                var number = double.Parse(token, realStyle, CultureInfo.InvariantCulture);
                value = forceLong ? (object)Convert.ToInt64(number) : number;
            }
        }

        if (multiplier == 1) return value;
        if (value is decimal decimalValue) return decimalValue * multiplier;
        if (value is double doubleValue) return doubleValue * multiplier;
        try
        {
            var scaled = checked(Convert.ToInt64(value, CultureInfo.InvariantCulture) * multiplier);
            return value is int && scaled is >= int.MinValue and <= int.MaxValue ? (object)(int)scaled : scaled;
        }
        catch (OverflowException)
        {
            return Convert.ToDouble(value, CultureInfo.InvariantCulture) * multiplier;
        }
    }

    // Behavioral guidance: numeric rank, signed/unsigned fallback, and explicit BigInteger overloads.
    // https://github.com/PowerShell/PowerShell/blob/v7.6.1/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L2149-L2238
    // Browser-safe subset: built-in numeric values only, without user-defined overloads or reflection.
    private object NumericArithmetic(object? left, object? right, PowerShellWasmBinaryOperator op)
    {
        var lhs = GetArithmeticOperand(left, right);
        var rhs = GetArithmeticOperand(right, left, op);
        var overloaded = lhs is BigInteger || rhs is BigInteger;
        const string decimalOverflow = "Value was either too large or too small for a Decimal.";
        if (lhs is decimal && rhs is double or BigInteger || lhs is double && rhs is decimal)
        {
            try { lhs = ToNumericDecimal(lhs); rhs = ToNumericDecimal(rhs); }
            catch (OverflowException)
            {
                if (overloaded) throw InvalidArithmeticArgument(op, 1, rhs, "System.Decimal", decimalOverflow);
                throw executionContext.CreateStatementError("System.OverflowException", decimalOverflow, "System.OverflowException");
            }
        }
        if (overloaded && (TryGetNonfiniteNumber(lhs, out var number) || TryGetNonfiniteNumber(rhs, out number)))
        {
            var index = lhs is double ? 0 : 1;
            throw InvalidArithmeticArgument(op, index, number, "System.Numerics.BigInteger", BigIntegerNonfiniteReason(number));
        }
        try { return CalculateNumericResult(lhs, rhs, op); }
        catch (DivideByZeroException)
        {
            // NumericOps wraps built-in division and remainder; BigInteger uses the overloaded CLR operators.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/NumericOps.cs#L49-L93
            // The browser's trimmed BCL can return a resource key as the default exception message.
            throw ArithmeticFailure(new DivideByZeroException("Attempted to divide by zero."), overloaded, op);
        }
        catch (OverflowException) when (lhs is decimal || rhs is decimal)
        {
            throw ArithmeticFailure(new OverflowException(decimalOverflow), overloaded, op);
        }
    }

    private Exception ArithmeticFailure(ArithmeticException inner, bool overloaded, PowerShellWasmBinaryOperator op) =>
        overloaded ? executionContext.CreateStatementError(PowerShellWasmExceptionTypes.MethodInvocation,
            $"Exception calling \"{ArithmeticOperatorMethod(op)}\" with \"2\" argument(s): \"{inner.Message}\"",
            "DotNetMethodException", inner, inner.GetType().FullName)
        : executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime, inner.Message,
            "RuntimeException", inner, inner.GetType().FullName, category: "NotSpecified");

    private object GetArithmeticOperand(object? value, object? other, PowerShellWasmBinaryOperator? rightOperandOf = null)
    {
        try { return ToArithmeticNumber(value); }
        catch (Exception error) when (value is string && error is FormatException or InvalidOperationException or OverflowException)
        {
            var type = other is not null && IsNumericValue(other) && other is not BigInteger
                ? PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(other)! : "System.Int32";
            if (other is BigInteger && rightOperandOf is { } op)
                throw InvalidArithmeticArgument(op, 1, value, "System.Numerics.BigInteger", "The value could not be parsed.");
            var (id, message) = PrimitiveCastDiagnostic(value, type, error);
            throw CastError(id, message);
        }
    }

    private Exception InvalidArithmeticArgument(PowerShellWasmBinaryOperator op, int index, object value, string target, string reason)
    {
        var text = ConversionDisplayText(value);
        var detail = $"Cannot convert value \"{text}\" to type \"{target}\". Error: \"{reason}\"";
        return executionContext.CreateStatementError("System.Management.Automation.MethodException",
            $"Cannot convert argument \"{index}\", with value: \"{text}\", for \"{ArithmeticOperatorMethod(op)}\" to type \"{target}\": \"{detail}\"",
            "MethodArgumentConversionInvalidCastArgument", new InvalidCastException(detail), PowerShellWasmExceptionTypes.InvalidCast);
    }

    private static string ArithmeticOperatorMethod(PowerShellWasmBinaryOperator op) => op switch
    {
        PowerShellWasmBinaryOperator.Add => "op_Addition", PowerShellWasmBinaryOperator.Subtract => "op_Subtraction",
        PowerShellWasmBinaryOperator.Multiply => "op_Multiply", PowerShellWasmBinaryOperator.Divide => "op_Division",
        PowerShellWasmBinaryOperator.Remainder => "op_Modulus",
        _ => throw new InvalidOperationException($"Operator '{op}' is not numeric arithmetic.")
    };

    internal static object NumericConstant(object? left, object? right, PowerShellWasmBinaryOperator op) => op switch
    {
        PowerShellWasmBinaryOperator.Add when left is string => (string)left + ToInvariantString(right),
        PowerShellWasmBinaryOperator.BitwiseAnd or PowerShellWasmBinaryOperator.BitwiseOr or PowerShellWasmBinaryOperator.BitwiseXor =>
            BitwiseBinary(left, right, op),
        _ => CalculateNumericResult(ToArithmeticNumber(left), ToArithmeticNumber(right), op)
    };

    private static object CalculateNumericResult(object lhs, object rhs, PowerShellWasmBinaryOperator op)
    {
        // Decimal's left-side overload takes precedence over BigInteger; other numeric left operands use BigInteger.
        if (lhs is BigInteger || rhs is BigInteger && lhs is not decimal)
        {
            var a = ToBigInteger(lhs);
            var b = ToBigInteger(rhs);
            return op switch
            {
                PowerShellWasmBinaryOperator.Add => a + b,
                PowerShellWasmBinaryOperator.Subtract => a - b,
                PowerShellWasmBinaryOperator.Multiply => a * b,
                PowerShellWasmBinaryOperator.Divide => a / b,
                PowerShellWasmBinaryOperator.Remainder => a % b,
                _ => throw new InvalidOperationException($"Operator '{op}' is not numeric arithmetic.")
            };
        }
        if (lhs is decimal || rhs is decimal)
        {
            var a = ToNumericDecimal(lhs);
            var b = ToNumericDecimal(rhs);
            return op switch
            {
                PowerShellWasmBinaryOperator.Add => a + b,
                PowerShellWasmBinaryOperator.Subtract => a - b,
                PowerShellWasmBinaryOperator.Multiply => a * b,
                PowerShellWasmBinaryOperator.Divide => a / b,
                PowerShellWasmBinaryOperator.Remainder => a % b,
                _ => throw new InvalidOperationException($"Operator '{op}' is not numeric arithmetic.")
            };
        }

        if (lhs is not double && rhs is not double)
        {
            // UInt64 with a negative signed operand requires Decimal; UInt32 with one requires Int64.
            if ((lhs is ulong || rhs is ulong) && (IsNegativeSigned(lhs) || IsNegativeSigned(rhs)))
            {
                try { return CalculateNumericResult(ToNumericDecimal(lhs), ToNumericDecimal(rhs), op); }
                catch (OverflowException) when (op == PowerShellWasmBinaryOperator.Multiply)
                {
                    return (double)(ToBigInteger(lhs) * ToBigInteger(rhs));
                }
            }
            var kind = lhs is ulong || rhs is ulong ? "ulong"
                : lhs is long || rhs is long ? "long"
                : lhs is uint || rhs is uint ? IsNegativeSigned(lhs) || IsNegativeSigned(rhs) ? "long" : "uint"
                : "int";
            var a = ToBigInteger(lhs);
            var b = ToBigInteger(rhs);
            if (op == PowerShellWasmBinaryOperator.Divide && a % b != BigInteger.Zero)
                return ToNumericDouble(lhs) / ToNumericDouble(rhs);
            var exact = op switch
            {
                PowerShellWasmBinaryOperator.Add => a + b,
                PowerShellWasmBinaryOperator.Subtract => a - b,
                PowerShellWasmBinaryOperator.Multiply => a * b,
                PowerShellWasmBinaryOperator.Divide => a / b,
                PowerShellWasmBinaryOperator.Remainder => a % b,
                _ => throw new InvalidOperationException($"Operator '{op}' is not numeric arithmetic.")
            };
            try
            {
                return kind switch
                {
                    "ulong" => (object)(ulong)exact, "long" => (long)exact,
                    "uint" => (uint)exact, _ => (int)exact
                };
            }
            catch (OverflowException)
            {
                // NumericOps uses floating arithmetic for 32-bit overflow. Long/ULong add/sub use Decimal,
                // while their multiplication uses BigInteger; its Double conversion has different rounding.
                // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/NumericOps.cs
                if (kind is "int" or "uint")
                {
                    var x = ToNumericDouble(lhs);
                    var y = ToNumericDouble(rhs);
                    return op switch
                    {
                        PowerShellWasmBinaryOperator.Add => x + y,
                        PowerShellWasmBinaryOperator.Subtract => x - y,
                        PowerShellWasmBinaryOperator.Multiply => x * y,
                        PowerShellWasmBinaryOperator.Divide => x / y,
                        _ => x % y
                    };
                }
                if (op is PowerShellWasmBinaryOperator.Add or PowerShellWasmBinaryOperator.Subtract)
                    return (double)(decimal)exact;
                return (double)exact;
            }
        }

        var first = ToNumericDouble(lhs);
        var second = ToNumericDouble(rhs);
        return op switch
        {
            PowerShellWasmBinaryOperator.Add => first + second,
            PowerShellWasmBinaryOperator.Subtract => first - second,
            PowerShellWasmBinaryOperator.Multiply => first * second,
            PowerShellWasmBinaryOperator.Divide => first / second,
            PowerShellWasmBinaryOperator.Remainder => first % second,
            _ => throw new InvalidOperationException($"Operator '{op}' is not numeric arithmetic.")
        };
    }

    private static bool IsNegativeSigned(object value) => value is int integer && integer < 0 || value is long wide && wide < 0;

    private static bool IsNumericValue(object? value) =>
        value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal or BigInteger;

    private static BigInteger ToBigInteger(object value) => value switch
    {
        BigInteger big => big,
        decimal number => new BigInteger(number),
        double number => new BigInteger(number),
        float number => new BigInteger(number),
        ulong number => new BigInteger(number),
        _ => new BigInteger(Convert.ToInt64(value, CultureInfo.InvariantCulture))
    };

    private static double ToNumericDouble(object value) =>
        value is BigInteger big ? (double)big : Convert.ToDouble(value, CultureInfo.InvariantCulture);

    private static decimal ToNumericDecimal(object value) =>
        value is BigInteger big ? (decimal)big : Convert.ToDecimal(value, CultureInfo.InvariantCulture);

    private static object ToBitwiseInteger(object? value)
    {
        var number = ToArithmeticNumber(value);
        if (number is not (double or decimal)) return number;
        if (number is decimal money)
        {
            var rounded = Math.Round(money);
            if (rounded is >= int.MinValue and <= int.MaxValue) return (int)rounded;
            if (rounded is >= long.MinValue and <= long.MaxValue) return (long)rounded;
            return checked((ulong)rounded);
        }
        var floating = Math.Round((double)number);
        return floating is >= int.MinValue and <= int.MaxValue ? (object)(int)floating
            : Convert.ToInt64(floating, CultureInfo.InvariantCulture);
    }

    private static object BitwiseNot(object? value) => value is RegexOptions options ? ~options :
        value is ScopedItemOptions scoped ? ~scoped : ToBitwiseInteger(value) switch
    {
        BigInteger big => (object)~big, ulong wide => ~wide, long wide => ~wide, uint unsigned => ~unsigned,
        int number => ~number, _ => throw new InvalidOperationException("The value cannot be used for a bitwise operation.")
    };

    private static object ShiftNumber(object? left, object? right, PowerShellWasmBinaryOperator op)
    {
        if (left is RegexOptions) throw new InvalidOperationException("Shift operators are undefined for RegexOptions.");
        var value = ToBitwiseInteger(left);
        var shift = (int)ConvertNumericValue("int", right);
        var shiftLeft = op == PowerShellWasmBinaryOperator.ShiftLeft;
        return value switch
        {
            BigInteger big => (object)(shiftLeft ? big << shift : big >> shift),
            ulong wide => shiftLeft ? wide << shift : wide >> shift,
            long wide => shiftLeft ? wide << shift : wide >> shift,
            uint unsigned => shiftLeft ? unsigned << shift : unsigned >> shift,
            int number => shiftLeft ? number << shift : number >> shift,
            _ => throw new InvalidOperationException("The value cannot be shifted.")
        };
    }

    private static object BitwiseBinary(object? left, object? right, PowerShellWasmBinaryOperator op)
    {
        var lhs = ToArithmeticNumber(left);
        if (left is ScopedItemOptions && right is string optionName) right = SetVariableCommand.ParseOptions(optionName);
        var rhs = left is RegexOptions && right is string name && Enum.TryParse<RegexOptions>(name, true, out var flags)
            ? (int)flags : ToArithmeticNumber(right);
        var big = lhs is BigInteger || rhs is BigInteger;
        var real = lhs is double or decimal || rhs is double or decimal;
        if (big && real) throw new InvalidOperationException("BigInteger bitwise operands must be integral.");
        string kind;
        if (real)
        {
            var signed = ToNumericDouble(lhs) < 0 || ToNumericDouble(rhs) < 0;
            kind = signed ? "long" : "ulong";
            lhs = ConvertNumericValue(kind, lhs);
            rhs = ConvertNumericValue(kind, rhs);
        }
        else kind = big ? "bigint" : lhs is ulong || rhs is ulong ? "ulong"
            : lhs is long || rhs is long ? "long" : lhs is uint || rhs is uint ? "uint" : "int";
        var a = ToBigInteger(lhs);
        var b = ToBigInteger(rhs);
        var result = op switch
        {
            PowerShellWasmBinaryOperator.BitwiseAnd => a & b,
            PowerShellWasmBinaryOperator.BitwiseOr => a | b,
            PowerShellWasmBinaryOperator.BitwiseXor => a ^ b,
            _ => throw new InvalidOperationException($"Operator '{op}' is not bitwise.")
        };
        if (left is RegexOptions && !real) return (RegexOptions)unchecked((int)(uint)(result & uint.MaxValue));
        if (left is ScopedItemOptions && !real) return (ScopedItemOptions)unchecked((int)(uint)(result & uint.MaxValue));
        return kind switch
        {
            "bigint" => (object)result, "ulong" => (ulong)(result & ulong.MaxValue), "long" => (long)result,
            "uint" => (uint)(result & uint.MaxValue), _ => (int)result
        };
    }

    // Compiler.GetRangeEnumerator streams a direct range in foreach, switch, or at the head of a pipeline.
    // Parentheses and ordinary value expressions still materialize an Object[].
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L5076-L5095
    private async ValueTask<object?> EvaluateEnumerableSourceAsync(ExpressionAst source, CancellationToken cancellationToken)
    {
        if (source is not BinaryExpressionAst { Operator: PowerShellWasmBinaryOperator.Range } range)
            return await EvaluateExpressionAsync(source, cancellationToken);
        var left = await EvaluateExpressionAsync(range.Left, cancellationToken);
        var right = await EvaluateExpressionAsync(range.Right, cancellationToken);
        return CreateRange(left, right).GetEnumerator();
    }

    // GenerateIteratorStatement consumes the actual source iterator. Explicit null is a switch item;
    // a foreach over null and both statements over empty pipeline output skip their bodies.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L4917-L5039
    private static IEnumerator GetLoopEnumerator(object? source, bool includeNull)
    {
        if (PowerShellWasmOutput.IsNoOutput(source) || source is null && !includeNull)
            return Array.Empty<object>().GetEnumerator();
        if (source is IEnumerable values and not string and not IDictionary and not IReadOnlyDictionary<string, object?>)
            return values.GetEnumerator();
        return source is IEnumerator iterator ? iterator : new object?[] { source }.GetEnumerator();
    }

    // Adapted from ParserOps.RangeOperator and AsChar. Digit strings use integer conversion, while an explicit
    // Char is a character endpoint even when it represents a digit.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/lang/parserutils.cs#L803-L879
    private RangeValues CreateRange(object? left, object? right)
    {
        static char? AsRangeChar(object? value) => value switch
        {
            char character => character,
            string { Length: 1 } text when !char.IsDigit(text[0]) => text[0],
            _ => null
        };

        if (AsRangeChar(left) is char first && AsRangeChar(right) is char last)
            return new(first, last, true);
        return new(Endpoint(PowerShellWasmOutput.AsNull(left)), Endpoint(PowerShellWasmOutput.AsNull(right)), false);

        // Keep the CLR endpoint failure as a statement error even when WebAssembly omits resource strings.
        int Endpoint(object? value)
        {
            try { return Convert.ToInt32(value); }
            catch (Exception error) when (error is FormatException or OverflowException or InvalidCastException)
            {
                var type = error.GetType().FullName!;
                var message = error switch
                {
                    FormatException => $"The input string '{value}' was not in a correct format.",
                    OverflowException => NumericOverflowMessage("System.Int32"),
                    _ when value is not null and not IConvertible &&
                        PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(value) is { } source =>
                        $"Unable to cast object of type '{source}' to type 'System.IConvertible'.",
                    _ => error.Message
                };
                throw executionContext.CreateStatementError(type, message, type);
            }
        }
    }

    internal readonly record struct RangeValues(int Start, int End, bool Characters)
    {
        private int Step => Start <= End ? 1 : -1;
        private object Value(int position) => Characters ? (object)(char)position : position;

        public object[] ToArray()
        {
            int count = checked((int)(Math.Abs((long)End - Start) + 1));
            var values = new object[count];
            int position = Start, step = Step;
            for (var i = 0; i < count; i++, position += step) values[i] = Value(position);
            return values;
        }

        public IEnumerator GetEnumerator() => new RangeEnumerator(this);

        // Unlike an array iterator, native range iterators retain the last Current after exhaustion
        // and expose the first endpoint immediately after Reset.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/lang/parserutils.cs#L1633-L1757
        internal sealed class RangeEnumerator(RangeValues range) : IEnumerator
        {
            private int _position = range.Start;
            private bool _beforeFirst = true;
            public object Current => range.Value(_position);
            public override string ToString() => range.Characters
                ? "System.Management.Automation.CharRangeEnumerator" : "System.Management.Automation.RangeEnumerator";

            public bool MoveNext()
            {
                if (_beforeFirst) _beforeFirst = false;
                else if (_position == range.End) return false;
                else _position += range.Step;
                return true;
            }

            public void Reset()
            {
                _beforeFirst = true;
                _position = range.Start;
            }
        }
    }

    // StringOps.FormatOperator spreads object[] only, and attaches the format string to its FormatError record.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/StringOps.cs#L65-L82
    private string Format(object? left, object? right)
    {
        var format = ToExpandableString(PowerShellWasmOutput.AsNull(left));
        var args = right as object?[] ?? [PowerShellWasmOutput.AsNull(right)];
        try { return string.Format(CultureInfo.InvariantCulture, format, args); }
        catch (FormatException error)
        {
            throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                $"Error formatting a string: {FormatErrorMessage(error.Message)}.", "FormatError", targetObject: format);
        }
    }

    // When resource strings are trimmed, ThrowHelper reports the composite format key, offset, and reason.
    // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/ThrowHelper.cs
    internal static string FormatErrorMessage(string message)
    {
        var fields = message.Split(", ", 3, StringSplitOptions.None);
        if (fields is ["Format_InvalidStringWithOffsetAndReason", var offset, var reason])
        {
            var detail = reason switch
            {
                "Format_UnclosedFormatItem" => "Format item ends prematurely.",
                "Format_ExpectedAsciiDigit" => "Expected an ASCII digit.",
                "Format_UnexpectedClosingBrace" => "Unexpected closing brace without a corresponding opening brace.",
                _ => reason
            };
            return $"Input string was not in a correct format. Failure to parse near offset {offset}. {detail}";
        }
        return fields[0] switch
        {
            "Format_IndexOutOfRange" => "Index (zero based) must be greater than or equal to zero and less than the size of the argument list.",
            "Format_InvalidString" => "Input string was not in a correct format.",
            "Argument_BadFormatSpecifier" => "Format specifier was invalid.",
            "Format_BadFormatSpecifier" when fields.Length > 1 => $"Format specifier '{fields[1]}' was invalid.",
            "Format_InvalidEnumFormatSpecification" => "Format string can be only \"G\", \"g\", \"X\", \"x\", \"F\", \"f\", \"D\" or \"d\".",
            "Format_InvalidGuidFormatSpecification" => "Format string can be only \"D\", \"d\", \"N\", \"n\", \"P\", \"p\", \"B\", \"b\", \"X\" or \"x\".",
            _ => message
        };
    }

    // Join uses IEnumerable, not IEnumerator; a plain iterator is stringified with $OFS and consumed as one operand.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/lang/parserutils.cs#L780-L794
    private string Join(object? left, object? right)
    {
        // Convert the separator first, even when the left operand is a plain iterator: conversion can consume it.
        var separator = ToExpandableString(right);
        return left is IEnumerator and not IEnumerable
            ? ToExpandableString(left)
            : ToExpandableString(left, separator);
    }

    // Behavioral references: PSBinaryOperationBinder's scalar comparisons and LanguagePrimitives.Equals/Compare.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L2866-L3075
    // Browser-safe adaptation: left-directed conversion for supported values, without arbitrary conversion/reflection hooks.
    private bool ValuesEqual(object? left, object? right, bool caseSensitive)
    {
        left = PowerShellWasmOutput.AsNull(left);
        right = PowerShellWasmOutput.AsNull(right);
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        try
        {
            // CharOps folds case only for a Char or a one-character string on the right.
            // Numeric operands instead convert to a UTF-16 code unit and compare exactly.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/NumericOps.cs#L885-L919
            if (left is char character)
            {
                var other = ToCharacter(right);
                return !caseSensitive && right is (char or string)
                    ? char.ToUpperInvariant(character) == char.ToUpperInvariant(other) : character == other;
            }
            return CompareValues(left, right, caseSensitive) == 0;
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or OverflowException
            or InvalidCastException or ArgumentException)
        {
            // An unsuccessful equality conversion is a non-match; ordering still reports the conversion failure.
            return false;
        }
    }

    private double CompareValues(object? left, object? right, bool caseSensitive)
    {
        left = PowerShellWasmOutput.AsNull(left);
        right = PowerShellWasmOutput.AsNull(right);
        if (left is null)
        {
            return right is null ? 0 : IsComparisonNumber(right) && CompareNumbers(right, 0) < 0 ? 1 : -1;
        }

        if (right is null)
        {
            return IsComparisonNumber(left) && CompareNumbers(left, 0) < 0 ? -1 : 1;
        }

        if (left is string text)
        {
            return PowerShellWasmCommandUtilities.CompareText(text, ToExpandableString(right), caseSensitive);
        }

        if (left is bool boolean)
        {
            return boolean.CompareTo(ToComparisonBoolean(right));
        }

        // Ordering calls Char.CompareTo after right-to-left conversion, even for case-insensitive operators.
        // Binders.BinaryComparison distinguishes a failed conversion from a type with no conversion at all.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L3291-L3360
        if (left is char character)
        {
            try { return character.CompareTo(ToCharacter(right)); }
            catch (Exception error) when (error is InvalidOperationException or OverflowException or InvalidCastException)
            {
                var (_, detail) = PrimitiveCastDiagnostic(right, "System.Char", error);
                throw ComparisonFailure(character, right, detail, right is IConvertible or BigInteger);
            }
        }

        if (left is ScopedItemOptions options)
            return options.CompareTo(right is ScopedItemOptions other ? other : SetVariableCommand.ParseOptions(ToInvariantString(right)));
        if (IsComparisonNumber(left))
        {
            try { return CompareNumbers(left, ToArithmeticNumber(right)); }
            catch (Exception error) when (error is FormatException or OverflowException or InvalidCastException or InvalidOperationException)
            {
                var target = PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(left)!;
                var (id, detail) = PrimitiveCastDiagnostic(right, target, error);
                if (right is string && left is not BigInteger) throw CastError(id, detail);
                throw ComparisonFailure(left, right, detail, right is IConvertible or BigInteger);
            }
        }

        var supportedType = left switch
        {
            DateTime => "datetime",
            DateTimeOffset => "datetimeoffset",
            TimeSpan => "timespan",
            Guid => "guid",
            RegexOptions => "System.Text.RegularExpressions.RegexOptions",
            _ => null
        };
        if (supportedType is not null && left is IComparable comparable)
        {
            try
            {
                var operand = left is DateTime or DateTimeOffset or TimeSpan ? CastTemporal(supportedType, right) : CastValue(supportedType, right);
                return comparable.CompareTo(operand);
            }
            catch (InvalidOperationException error) when (left is DateTime or DateTimeOffset or TimeSpan or RegexOptions)
            {
                throw ComparisonFailure(left, right, error.Message, right is IConvertible);
            }
        }

        if (left.Equals(right)) return 0;
        throw new InvalidOperationException("These values cannot be ordered in this browser-safe runtime.");
    }

    internal static bool IsComparisonNumber(object? value) => IsNumericValue(value);

    private Exception ComparisonFailure(object left, object right, string detail, bool hasConverter) =>
        executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
            $"Could not compare \"{ToExpandableString(left)}\" to \"{ToExpandableString(right)}\". Error: \"{detail}\"",
            "ComparisonFailure", hasConverter ? new InvalidCastException(detail) : null, hasConverter ? PowerShellWasmExceptionTypes.InvalidCast : null);

    internal static double CompareNumbers(object left, object right)
    {
        // BigInteger comparison converts its right operand, so reversing decimal/floating operands can change the result.
        if (left is BigInteger big) return big.CompareTo(ToBigInteger(right));
        if (left is decimal || right is decimal)
        {
            try { return ToNumericDecimal(left).CompareTo(ToNumericDecimal(right)); }
            catch (OverflowException) when (left is float or double || right is float or double)
            {
                // Decimal-to-real comparisons fall back to Double when the real operand is outside Decimal's range.
                var lhs = ToNumericDouble(left);
                var rhs = ToNumericDouble(right);
                return double.IsNaN(lhs) || double.IsNaN(rhs) ? double.NaN : lhs.CompareTo(rhs);
            }
        }

        if (left is float or double || right is float or double)
        {
            var first = ToNumericDouble(left);
            var second = ToNumericDouble(right);
            return double.IsNaN(first) || double.IsNaN(second) ? double.NaN : first.CompareTo(second);
        }

        return ToBigInteger(left).CompareTo(ToBigInteger(right));
    }

    private static bool ToComparisonBoolean(object? value)
    {
        if (IsComparisonNumber(value)) return ToBoolean(value);
        if (IsOperatorCollection(value))
        {
            var items = EnumerateOperatorOperand(value).ToArray();
            return items.Length > 1 || items.Length == 1 && ToComparisonBoolean(items[0]);
        }

        return ToBoolean(value);
    }

    private bool WildcardMatch(object? left, object? right, bool caseSensitive)
    {
        try { return PowerShellWasmWildcardPattern.IsMatch(ToExpandableString(left), ToExpandableString(right), caseSensitive); }
        catch (PowerShellWasmWildcardPattern.InvalidPatternException error)
        {
            throw executionContext.CreateStatementError("System.Management.Automation.WildcardPatternException",
                error.Message, "RuntimeException");
        }
    }

    // ParserOps.MatchOperator constructs the regex before enumerating input; only scalar matches set $Matches.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/lang/parserutils.cs#L1174-L1235
    private object MatchOperator(object? left, object? right, bool caseSensitive, bool negate)
    {
        var regex = right as Regex ?? CompileOperatorRegex(ToInvariantString(right), RegexOptionsFor(caseSensitive));
        return TryEnumerateCollectionOperatorOperand(left, out var items)
            ? items.Where(item => regex.IsMatch(ToInvariantString(item)) != negate).ToArray()
            : RegexMatch(left, regex) != negate;
    }

    private Regex CompileOperatorRegex(string pattern, RegexOptions options, bool wrapParseError = false)
    {
        try { return new Regex(pattern, options); }
        catch (RegexParseException error)
        {
            var detail = PowerShellWasmRegexDiagnostics.ParseMessage(pattern, error);
            var type = typeof(RegexParseException).FullName!;
            // Switch -Regex and -replace report InvalidRegularExpression with the pattern as TargetObject.
            throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                wrapParseError ? $"The regular expression pattern {pattern} is not valid." : detail,
                wrapParseError ? "InvalidRegularExpression" : type, new ArgumentException(detail), type,
                targetObject: wrapParseError ? pattern : null, exposeInner: !wrapParseError);
        }
    }

    private bool RegexMatch(object? left, Regex regex)
    {
        var match = regex.Match(ToInvariantString(left));
        if (match.Success)
        {
            // Native $Matches uses integer keys for numbered groups and string keys for named groups.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/lang/parserutils.cs#L1193-L1214
            var matches = new Hashtable(StringComparer.CurrentCultureIgnoreCase);
            foreach (var name in regex.GetGroupNames())
            {
                if (match.Groups[name].Success)
                {
                    object key = int.TryParse(name, out var number) ? number : name;
                    matches[key] = match.Groups[name].Value;
                }
            }

            executionContext.SetVariable("Matches", matches);
        }

        return match.Success;
    }

    // ParserOps.ReplaceOperator prepares the regex once and invokes the replacement block in the current scope with $_ set to a Match.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/lang/parserutils.cs#L891-L1019
    private async ValueTask<object> ReplaceAsync(object? left, object? right, bool caseSensitive, CancellationToken cancellationToken)
    {
        object? pattern = right, replacement = string.Empty;
        if (right is IList operands)
        {
            if (operands.Count > 2)
                throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                    $"The {(caseSensitive ? "-creplace" : "-replace")} operator allows only two elements to follow it, not {operands.Count}.",
                    "BadReplaceArgument", targetObject: operands);
            pattern = operands.Count > 0 ? operands[0] : string.Empty;
            if (operands.Count == 2) replacement = operands[1];
        }

        var regex = pattern as Regex ?? CompileOperatorRegex(ToExpandableString(pattern),
            caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase, wrapParseError: true);
        var callback = replacement as PowerShellWasmScriptBlock;
        var template = callback is null ? ToExpandableString(replacement) : string.Empty;

        async ValueTask<string> ReplaceItemAsync(object? item)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = ToExpandableString(item);
            if (callback is null) return executionContext.AsPlainString(regex.Replace(text, template));
            var match = regex.Match(text);
            if (!match.Success) return executionContext.AsPlainString(text);

            // Regex's MatchEvaluator is synchronous. Await each script in match order, including for a right-to-left regex.
            var replacements = new List<(int Index, int Length, string Text)>();
            for (; match.Success; match = match.NextMatch())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var output = await callback.InvokeCallbackAsync(match, null, null, PowerShellWasmScriptBlockInvocation.ReplaceEvaluator, cancellationToken);
                replacements.Add((match.Index, match.Length, ToExpandableString(ToCapturedExpressionValue(output))));
            }
            if (regex.RightToLeft) replacements.Reverse();
            var result = new StringBuilder(text.Length);
            var start = 0;
            foreach (var part in replacements)
            {
                result.Append(text, start, part.Index - start).Append(part.Text);
                start = part.Index + part.Length;
            }
            return result.Append(text, start, text.Length - start).ToString();
        }

        if (!TryEnumerateCollectionOperatorOperand(left, out var items)) return await ReplaceItemAsync(left);
        var strings = new List<object?>();
        foreach (var item in items) strings.Add(await ReplaceItemAsync(item));
        return strings.ToArray();
    }

    // Adapted from ParserOps.SplitOperatorImpl: unpack the right operand once and apply the
    // limit independently to each input string. Predicate callbacks use the browser script executor.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/lang/parserutils.cs#L494-L757
    private async ValueTask<object> SplitAsync(object? left, object? right, bool ignoreCase, CancellationToken cancellationToken)
    {
        var args = EnumerateOperatorOperand(right).ToArray();
        if (args.Length == 0) throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
            $"The argument to operator '-split' is not valid: {ToInvariantString(right)}.", "BadOperatorArgument");
        var count = 0;
        if (args.Length > 1)
        {
            try { count = (int)CastPrimitive("int", args[1])!; }
            catch (InvalidOperationException error) { throw CastError("RuntimeException", error.Message); }
        }
        var rawOptions = args.Length > 2 ? PowerShellWasmOutput.AsNull(args[2]) : null;
        var options = rawOptions is null or "" ? default : ParseSplitOptions(rawOptions);
        var content = EnumerateOperatorOperand(left).Select(ToExpandableString);

        if (args[0] is PowerShellWasmScriptBlock predicate)
        {
            if (rawOptions is not (null or ""))
                throw executionContext.CreateStatementError("System.Management.Automation.ParseException",
                    "Options are not allowed on the -split operator with a predicate.", "InvalidSplitOptionWithPredicate");
            if (count is 1 or -1) return content.ToList();
            var segments = new List<string>();
            foreach (var item in content)
                await SplitWithPredicateAsync(segments, item, predicate, count, cancellationToken);
            return segments.ToArray();
        }

        // In PowerShell an explicit empty option string suppresses the implicit IgnoreCase flag.
        if (ignoreCase && rawOptions is not "") options |= SplitOptions.IgnoreCase;
        var pattern = ToExpandableString(args[0]);
        if (options.HasFlag(SplitOptions.SimpleMatch))
        {
            if ((options & ~(SplitOptions.SimpleMatch | SplitOptions.IgnoreCase)) != 0)
                throw executionContext.CreateStatementError("System.Management.Automation.ParseException",
                    "The combination of options with the -split operator is not valid.", "InvalidSplitOptionCombination");
            pattern = Regex.Escape(pattern);
        }
        var regexOptions = count < 0 ? RegexOptions.RightToLeft : RegexOptions.None;
        if (options.HasFlag(SplitOptions.CultureInvariant)) regexOptions |= RegexOptions.CultureInvariant;
        if (options.HasFlag(SplitOptions.IgnorePatternWhitespace)) regexOptions |= RegexOptions.IgnorePatternWhitespace;
        if (options.HasFlag(SplitOptions.Multiline)) regexOptions |= RegexOptions.Multiline;
        if (options.HasFlag(SplitOptions.Singleline)) regexOptions |= RegexOptions.Singleline;
        if (options.HasFlag(SplitOptions.IgnoreCase)) regexOptions |= RegexOptions.IgnoreCase;
        if (options.HasFlag(SplitOptions.ExplicitCapture)) regexOptions |= RegexOptions.ExplicitCapture;
        var regex = CompileOperatorRegex(pattern, regexOptions);
        return content.SelectMany(item => regex.Split(item, count < 0 ? unchecked(-count) : count)).ToArray();
    }

    [Flags]
    private enum SplitOptions
    {
        SimpleMatch = 1, RegexMatch = 2, CultureInvariant = 4, IgnorePatternWhitespace = 8,
        Multiline = 16, Singleline = 32, IgnoreCase = 64, ExplicitCapture = 128
    }

    private SplitOptions ParseSplitOptions(object value)
    {
        var text = IsOperatorCollection(value) ? string.Join(",", EnumerateOperatorOperand(value).Select(ToInvariantString))
            : ToInvariantString(value);
        if (Enum.TryParse<SplitOptions>(text, true, out var options) && (uint)options <= byte.MaxValue)
            return options;
        // PowerShell also accepts an unambiguous prefix for a single option.
        var names = Enum.GetNames<SplitOptions>().Where(name => text.Length != 0 &&
            name.StartsWith(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (names.Length == 1) return Enum.Parse<SplitOptions>(names[0]);
        const string type = "System.Management.Automation.SplitOptions";
        var allNames = Enum.GetNames<SplitOptions>();
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            throw CastError("RuntimeException", $"Cannot convert value \"{text}\" to type \"{type}\" due to enumeration values that are not valid. " +
                $"Specify one of the following enumeration values and try again. The possible enumeration values are \"{string.Join(",", allNames)}\".");
        throw CastError("RuntimeException", EnumNameError(text, type, names, allNames));
    }

    private static string EnumNameError(string text, string type, string[] names, string[] allNames)
    {
        var reason = names.Length > 1
            ? $"The identifier name {text} cannot be processed because it is either too similar or identical to the following enumerator names: " +
                $"{string.Join(", ", names)}. Use a more specific identifier name."
            : $"Unable to match the identifier name {text} to a valid enumerator name. Specify one of the following enumerator names and try again:" +
                Environment.NewLine + string.Join(", ", allNames);
        return ConversionMessage(text, type, reason);
    }

    private static async ValueTask SplitWithPredicateAsync(List<string> result, string item,
        PowerShellWasmScriptBlock predicate, int count, CancellationToken cancellationToken)
    {
        var reverse = count < 0;
        var first = result.Count;
        var boundary = reverse ? item.Length : 0;
        for (var i = reverse ? item.Length - 1 : 0; i >= 0 && i < item.Length; i += reverse ? -1 : 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // PowerShell passes the current character in $_ and the entire string and UTF-16 offset as arguments.
            var output = await predicate.InvokeCallbackAsync(item[i].ToString(), new object?[] { item, i }, null,
                PowerShellWasmScriptBlockInvocation.SplitPredicate, cancellationToken);
            if (!ToBoolean(ToCapturedExpressionValue(output))) continue;
            result.Add(reverse ? item[(i + 1)..boundary] : item[boundary..i]);
            boundary = reverse ? i : i + 1;
            if (count != 0 && result.Count - first + 1 == Math.Abs(count)) break;
        }
        result.Add(reverse ? item[..boundary] : item[boundary..]);
        if (reverse) result.Reverse(first, result.Count - first);
    }

    // UnarySplitOperator trims each input string before splitting on whitespace. An empty string yields one field.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/lang/parserutils.cs#L481-L487
    private string[] SplitWhitespace(object? value) => EnumerateOperatorOperand(value)
        .SelectMany(item => Regex.Split(ToExpandableString(item).Trim(), @"\s+")).ToArray();

    private bool Contains(object? collection, object? value, bool caseSensitive) =>
        EnumerateOperatorOperand(collection).Any(item => ValuesEqual(item, value, caseSensitive));

    private static RegexOptions RegexOptionsFor(bool caseSensitive) =>
        caseSensitive ? RegexOptions.CultureInvariant : RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    internal static IEnumerable<object?> Enumerate(object? value)
    {
        value = PowerShellWasmNoteProperties.ForEnumeration(value);
        if (PowerShellWasmOutput.AsNull(value) is null)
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
                yield return item;
            }

            yield break;
        }

        if (value is IEnumerator iterator)
        {
            while (iterator.MoveNext()) yield return iterator.Current;
            yield break;
        }

        yield return value;
    }

    private static object?[] ToIndexableValues(object? value)
    {
        if (PowerShellWasmOutput.AsNull(value) is null)
        {
            return [];
        }

        if (value is string text)
        {
            return text.Select(static ch => ch.ToString()).Cast<object?>().ToArray();
        }

        if (value is System.Collections.IDictionary or IReadOnlyDictionary<string, object?>)
        {
            return [value];
        }

        if (value is System.Collections.IEnumerable enumerable)
        {
            return enumerable.Cast<object?>().ToArray();
        }

        if (value is IEnumerator) return Enumerate(value).ToArray();

        return [value];
    }

    internal static bool TryGetCollectionProperty(object? target, string memberName, out object? value)
    {
        value = null;
        // Only real collection properties belong here. Synthetic scalar Count/Length must not hide enumeration.
        if (target is Array array)
        {
            if (IsSyntheticCountOrLength(memberName)) value = array.Length;
            else if (memberName.Equals("LongLength", StringComparison.OrdinalIgnoreCase)) value = array.LongLength;
            else if (memberName.Equals("Rank", StringComparison.OrdinalIgnoreCase)) value = array.Rank;
            else return false;
            return true;
        }
        if (target is PowerShellWasmCustomObject) return false;
        if (target is ICollection collection && memberName.Equals("Count", StringComparison.OrdinalIgnoreCase))
        {
            value = collection.Count;
            return true;
        }
        if (target is IDictionary dictionary)
        {
            if (memberName.Equals("Keys", StringComparison.OrdinalIgnoreCase))
            {
                value = dictionary.Keys;
                return true;
            }
            if (memberName.Equals("Values", StringComparison.OrdinalIgnoreCase))
            {
                value = dictionary.Values;
                return true;
            }
        }

        if (memberName.Equals("Length", StringComparison.OrdinalIgnoreCase) && target is string text)
        {
            value = text.Length;
            return true;
        }

        return false;
    }

    // Follow PSSetMemberBinder's missing and read-only property errors using only browser-safe members.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L6217-L6231
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L6450-L6461
    private ValueTask<object?> SetMemberValueAsync(object? target, string memberName, object? value, CancellationToken token,
        bool viaForEach = false)
    {
        target = PowerShellWasmOutput.AsNull(target);
        if (target is PowerShellWasmNoteProperties view)
        {
            if (view.Notes.ContainsKey(memberName)) { view.Notes[memberName] = value; return ValueTask.FromResult(value); }
            target = view.Value;
        }
        if (target is PowerShellWasmCustomObject custom && !custom.ContainsKey(memberName))
            throw SettingError(PowerShellWasmExceptionTypes.Runtime, MissingPropertyMessage(memberName));
        if (target is PowerShellWasmExecutionContext.VariableRecord variable)
        {
            if (memberName.Equals("Value", StringComparison.OrdinalIgnoreCase) || memberName.Equals("Options", StringComparison.OrdinalIgnoreCase) ||
                memberName.Equals("Description", StringComparison.OrdinalIgnoreCase))
                return executionContext.SetVariableMemberAsync(variable, memberName, value, token);
            if (!memberName.Equals("Name", StringComparison.OrdinalIgnoreCase))
                throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime, MissingPropertyMessage(memberName),
                    "PropertyAssignmentException");
        }
        else if (TrySetDictionaryValue(target, memberName, value)) return ValueTask.FromResult(value);
        if (target is IList && memberName.Equals("Item", StringComparison.OrdinalIgnoreCase) ||
            target is string && memberName.Equals("Chars", StringComparison.OrdinalIgnoreCase))
            throw SettingError("System.Management.Automation.ExtendedTypeSystemException",
                "Cannot set the Value property for PSMemberInfo object of type \"System.Management.Automation.PSParameterizedProperty\".");

        // These scalar types expose only read-only properties through the bridge. Never discover setters by reflection.
        var scalar = target is DateTime or DateTimeOffset or TimeSpan or TimeZoneInfo or Regex or Capture;
        object? member = null;
        var knownMember = target is not null && PowerShellWasmDotNetBridge.TryGetInstanceMember(target, memberName, out member);
        if (target is IList list && knownMember && memberName.Equals("Capacity", StringComparison.OrdinalIgnoreCase))
        {
            var property = viaForEach ? "Capacity" : memberName;
            int capacity;
            try { capacity = (int)CastPrimitive("int", value)!; }
            catch (InvalidOperationException error)
            {
                throw executionContext.CreateStatementError("System.Management.Automation.SetValueInvocationException",
                    $"Exception setting \"{property}\": \"{error.Message}\"", viaForEach ? "CatchFromBaseAdapterSetValue" : "ExceptionWhenSetting",
                    error, PowerShellWasmExceptionTypes.InvalidCast);
            }
            if (capacity < list.Count)
            {
                const string reason = "capacity was less than the current size. (Parameter 'value')";
                throw executionContext.CreateStatementError("System.Management.Automation.SetValueInvocationException",
                    $"Exception setting \"{property}\": \"{reason}\"", viaForEach ? "CatchFromBaseAdapterSetValueTI" : "ExceptionWhenSetting",
                    new ArgumentOutOfRangeException(null, reason), "System.ArgumentOutOfRangeException");
            }
            PowerShellWasmDotNetBridge.ListCapacity(list, capacity);
            return ValueTask.FromResult(value);
        }
        if (knownMember && member is PowerShellWasmDotNetMethod)
            throw SettingError("System.Management.Automation.ExtendedTypeSystemException",
                "Cannot set the Value property for PSMemberInfo object of type \"System.Management.Automation.PSMethod\".");
        // Assignments never fan out to the collection's elements. Synthetic scalar Count/Length do not bind either.
        if (target is PowerShellWasmExecutionContext.VariableRecord || scalar && knownMember || TryGetCollectionProperty(target, memberName, out _) ||
            target is ICollection && (memberName.Equals("SyncRoot", StringComparison.OrdinalIgnoreCase) ||
                memberName.Equals("IsSynchronized", StringComparison.OrdinalIgnoreCase)) ||
            target is IList && (memberName.Equals("IsReadOnly", StringComparison.OrdinalIgnoreCase) ||
                memberName.Equals("IsFixedSize", StringComparison.OrdinalIgnoreCase)))
        {
            const string innerType = "System.Management.Automation.SetValueException";
            var message = $"'{memberName}' is a ReadOnly property.";
            throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime, message,
                "PropertyAssignmentException", PowerShellWasmExceptionTypes.Create(innerType, message), innerType);
        }
        if (scalar || target is null or ICollection or string or bool or char || IsNumericValue(target))
            throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime, MissingPropertyMessage(memberName),
                target is null ? "PropertyNotFound" : "PropertyAssignmentException");
        throw new InvalidOperationException($"Member '{memberName}' cannot be assigned in this browser-safe runtime.");

        Exception SettingError(string innerType, string message) =>
            executionContext.CreateStatementError("System.Management.Automation.SetValueInvocationException",
                $"Exception setting \"{memberName}\": \"{message}\"", "ExceptionWhenSetting",
                PowerShellWasmExceptionTypes.Create(innerType, message), innerType);

        static string MissingPropertyMessage(string name) =>
            $"The property '{name}' cannot be found on this object. Verify that the property exists and can be set.";
    }

    // PSSetIndexBinder selects a single indexer for writes. Arrays have a dedicated diagnostic for comma slices.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L4799-L4840
    private void SetIndexValue(object? receiver, object? key, object? value, bool keyOnly = false, bool multipleIndexes = false)
    {
        var (target, index) = IndexOperands(receiver, key);
        if (multipleIndexes && target is Array)
        {
            // ArrayOps.IndexStringMessage uses a comma separator and keeps the first 20 characters of a long slice.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Operations/ArrayOps.cs#L241-L248
            var description = string.Join(",", Enumerate(index).Select(ToInvariantString));
            if (description.Length > 20) description = description[..20] + " ...";
            throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                $"Array assignment to [{description}] failed because assignment to slices is not supported.", "ArraySliceAssignmentFailed");
        }
        if (multipleIndexes || target is PowerShellWasmCustomObject or PowerShellWasmExecutionContext.VariableRecord) throw CannotSetIndex(target);
        if (target is IDictionary dictionary)
        {
            if (target is IDictionary<string, object?>) index = ToInvariantString(index);
            if (!keyOnly && dictionary is OrderedDictionary ordered && index is int position)
            {
                if (position < 0 || position >= ordered.Count)
                    throw executionContext.CreateStatementError("System.ArgumentOutOfRangeException",
                        "Specified argument was out of the range of valid values. (Parameter 'index')", "System.ArgumentOutOfRangeException");
                ordered[position] = value;
            }
            else dictionary[index] = value;
            return;
        }
        if (TrySetDictionaryValue(target, ToInvariantString(index), value))
        {
            return;
        }

        if (target is System.Collections.IList list)
        {
            if (!CanConvertIndex(index)) throw list is Array ? IndexConversionError(index) : CannotSetIndex(target);
            var itemIndex = (int)CastPrimitive("int", index)!;
            if (itemIndex < 0)
            {
                itemIndex = list.Count + itemIndex;
            }

            // Unlike array conversion, InvokeIndexer cannot bind a pure PSCustomObject to a string setter.
            // https://github.com/PowerShell/PowerShell/blob/d81a58a5e0863fd40f152eb65fad7c8e4a74a8da/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L4652-L4664
            if (list is List<string> or Collection<string> && PowerShellWasmNoteProperties.Base(value) is PowerShellWasmCustomObject)
                throw CannotSetIndex(target);
            var assignedValue = CoerceListItemValue(list, value, CastIndexElement);
            if (itemIndex < 0 || itemIndex >= list.Count)
            {
                var (type, message) = list is Array
                    ? ("System.IndexOutOfRangeException", "Index was outside the bounds of the array.")
                    : ("System.ArgumentOutOfRangeException",
                        "Index was out of range. Must be non-negative and less than the size of the collection. (Parameter 'index')");
                throw executionContext.CreateStatementError(type, message, type);
            }

            list[itemIndex] = assignedValue;
            return;
        }

        throw CannotSetIndex(target);
    }

    private Exception CannotSetIndex(object target)
    {
        var type = target is PowerShellWasmCustomObject ? "System.Management.Automation.PSObject"
            : target.GetType().IsGenericType ? target.GetType().ToString() : PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(target);
        return executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
            $"Unable to index into an object of type \"{type}\".", "CannotIndex");
    }

    // Behavioral reference: PSSetIndexBinder.SetIndexArray converts to the collection's element type before assignment.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L4828-L4840
    // Browser-safe adaptation: use only supported array/list types; object collections retain heterogeneous values.
    private object? CastIndexElement(string type, object? value) =>
        type == "string" ? ToExpandableString(PowerShellWasmOutput.AsNull(value)) :
        type is "datetime" or "datetimeoffset" or "timespan" or "System.Management.Automation.WhereOperatorSelectionMode"
            ? CastValue(type, value) : CastPrimitive(type, value);

    private static object? CoerceListItemValue(System.Collections.IList list, object? value, Func<string, object?, object?>? convert = null)
    {
        var elementType = list switch
        {
            string[] or List<string> or Collection<string> => "string",
            char[] or List<char> or Collection<char> when list is not Array || list.GetType() == typeof(char[]) => "char",
            int[] or List<int> or Collection<int> when list is not Array || list.GetType() == typeof(int[]) => "int",
            long[] or List<long> or Collection<long> when list is not Array || list.GetType() == typeof(long[]) => "long",
            double[] or List<double> or Collection<double> when list is not Array || list.GetType() == typeof(double[]) => "double",
            decimal[] or List<decimal> or Collection<decimal> when list is not Array || list.GetType() == typeof(decimal[]) => "decimal",
            bool[] or List<bool> or Collection<bool> when list is not Array || list.GetType() == typeof(bool[]) => "bool",
            PowerShellWasmSwitchParameter[] => "switch",
            byte[] or List<byte> or Collection<byte> when list is not Array || list.GetType() == typeof(byte[]) => "byte",
            sbyte[] or Collection<sbyte> when list is not Array || list.GetType() == typeof(sbyte[]) => "sbyte",
            short[] or Collection<short> when list is not Array || list.GetType() == typeof(short[]) => "short",
            ushort[] or Collection<ushort> when list is not Array || list.GetType() == typeof(ushort[]) => "ushort",
            uint[] or Collection<uint> when list is not Array || list.GetType() == typeof(uint[]) => "uint",
            ulong[] or Collection<ulong> when list is not Array || list.GetType() == typeof(ulong[]) => "ulong",
            float[] or Collection<float> when list is not Array || list.GetType() == typeof(float[]) => "float",
            BigInteger[] or Collection<BigInteger> when list is not Array || list.GetType() == typeof(BigInteger[]) => "bigint",
            DateTime[] or List<DateTime> or Collection<DateTime> => "datetime",
            Collection<DateTimeOffset> => "datetimeoffset",
            Collection<TimeSpan> => "timespan",
            Collection<PowerShellWasmWhereMode> => "System.Management.Automation.WhereOperatorSelectionMode",
            _ => null
        };

        return elementType is null ? value : (convert ?? CastValue)(elementType, value);
    }

    private static bool TrySetDictionaryValue(object? target, string key, object? value)
    {
        value = PowerShellWasmOutput.AsNull(value);
        switch (target)
        {
            case IDictionary<string, object?> genericDictionary:
                genericDictionary[key] = value;
                return true;
            case System.Collections.IDictionary legacyDictionary:
                legacyDictionary[key] = value;
                return true;
            default:
                return false;
        }
    }

    private async ValueTask<string> ExpandStringAsync(StringExpressionAst text, CancellationToken cancellationToken)
    {
        var value = text.Value;
        var builder = new StringBuilder();
        for (var i = 0; i < value.Length;)
        {
            if (value[i] != '$' || text.LiteralDollarOffsets?.Contains(i) == true)
            {
                builder.Append(value[i++]);
                continue;
            }

            if (TryReadSubexpression(value, i, out var script, out var nextIndex))
            {
                builder.Append(await EvaluateExpandableSubexpressionAsync(script, text, cancellationToken));
                i = nextIndex;
                continue;
            }

            if (TryReadBracedVariable(value, i, text.VariableBoundaryOffsets, out var bracedName, out nextIndex))
            {
                builder.Append(ExpandVariable(bracedName));
                i = nextIndex;
                continue;
            }

            if (TryReadVariable(value, i, text.VariableBoundaryOffsets, out var name, out nextIndex))
            {
                builder.Append(ExpandVariable(name));
                i = nextIndex;
                continue;
            }

            builder.Append(value[i++]);
        }

        return builder.ToString();
    }

    private async ValueTask<string> EvaluateExpandableSubexpressionAsync(
        string script, StringExpressionAst text, CancellationToken cancellationToken)
    {
        var captured = await CaptureExpressionOutputAsync(
            () => ExecuteScriptAsync(new PowerShellWasmParser().Parse(script, text.IsInCatch, text.IsInFinally,
                finallyLoopLabels: text.FinallyLoopLabels), cancellationToken),
            cancellationToken);
        return captured.Count switch
        {
            0 => string.Empty,
            1 => ToExpandableString(captured[0]),
            _ => string.Join(executionContext.OutputFieldSeparator, captured.Select(ToExpandableString))
        };
    }

    private string ExpandVariable(string name)
    {
        if (name.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            return executionContext.GetEnvironmentVariable(name[4..]) ?? string.Empty;
        }

        return ToExpandableString(executionContext.GetVariable(name));
    }

    private static bool TryReadSubexpression(string value, int start, out string script, out int nextIndex)
        => PowerShellWasmParser.TryReadExpandableSubexpression(value, start, out script, out nextIndex);

    private static bool TryReadBracedVariable(string value, int start, IReadOnlySet<int>? boundaries,
        out string name, out int nextIndex)
    {
        name = string.Empty;
        nextIndex = start;
        return start + 1 < value.Length && value[start + 1] == '{' &&
            PowerShellWasmTokenizer.TryReadVariableName(value, start, out name, out nextIndex,
                inExpandableString: true, variableBoundaryOffsets: boundaries);
    }

    private static bool TryReadVariable(string value, int start, IReadOnlySet<int>? boundaries,
        out string name, out int nextIndex)
        => PowerShellWasmTokenizer.TryReadVariableName(value, start, out name, out nextIndex,
            inExpandableString: true, variableBoundaryOffsets: boundaries);

    // Native string conversion joins collections or consumes an iterator with $OFS, without recursively expanding elements.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshObject.cs#L1093-L1127
    private string ToExpandableString(object? value) => ToExpandableString(value, executionContext.OutputFieldSeparator);

    internal static string ToExpandableString(object? value, string separator) =>
        value is PowerShellWasmNoteProperties view ? ToExpandableString(view.Value, separator)
            : value is PowerShellWasmCustomObject custom ? ToInvariantString(custom)
            : IsOperatorCollection(value)
            ? string.Join(separator,
                Enumerate(value).Select(item => item is PowerShellWasmCustomObject ? string.Empty : ToInvariantString(item)))
            : ToInvariantString(value);

    // JsonObject.ProcessValue converts an over-depth aggregate using the invariant language string conversion.
    // Native pure PSObjects format their fields; nested PSObjects contribute an empty base string. Neither
    // field display nor array display descends recursively, including when a collection contains itself.
    // https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/JsonObject.cs#L549-L575
    internal static string ToJsonDepthString(object value, string separator)
    {
        var source = PowerShellWasmNoteProperties.Base(value)!;
        if (source is Dictionary<string, object?> properties)
            return PowerShellWasmCustomObject.FormatProperties(properties, ElementText);
        return IsOperatorCollection(source) ? string.Join(separator, Enumerate(source).Select(ElementText)) : ToInvariantString(source);

        static string ElementText(object? item)
        {
            var element = PowerShellWasmNoteProperties.Base(item);
            return element is Dictionary<string, object?> ? string.Empty : ToInvariantString(element);
        }
    }

    private static bool ToBoolean(object? value) =>
        PowerShellWasmOutput.AsNull(PowerShellWasmNoteProperties.Base(value)) switch
        {
            null => false,
            bool boolValue => boolValue,
            PowerShellWasmSwitchParameter flag => flag.IsPresent,
            RegexOptions options => options != RegexOptions.None,
            ScopedItemOptions options => options != ScopedItemOptions.None,
            byte byteValue => byteValue != 0,
            sbyte signedByte => signedByte != 0,
            short small => small != 0,
            ushort small => small != 0,
            int intValue => intValue != 0,
            uint unsigned => unsigned != 0,
            long longValue => longValue != 0,
            ulong unsigned => unsigned != 0,
            float single => single != 0,
            double doubleValue => doubleValue != 0,
            decimal decimalValue => decimalValue != 0,
            BigInteger big => !big.IsZero,
            string stringValue => stringValue.Length > 0,
            char character => character != '\0',
            System.Collections.IList list => ToCollectionBoolean(list),
            _ => true
        };

    private static bool ToCollectionBoolean(System.Collections.IList values) =>
        values.Count switch
        {
            0 => false,
            1 => values[0] is System.Collections.IList nested ? nested.Count != 0 : ToBoolean(values[0]),
            _ => true
        };

    internal static string ToInvariantString(object? value) => value switch
    {
        PowerShellWasmCustomObject record => record.ToString(null, CultureInfo.InvariantCulture),
        double number => number.ToString("G15", CultureInfo.InvariantCulture),
        float number => number.ToString("G7", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
    };

    // A value-producing multiple assignment emits its assigned slots, with a remainder array in the final slot.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/parser/Compiler.cs#L3524-L3531
    private async ValueTask<object?[]> AssignParallelAsync(IReadOnlyList<string> variableNames, object? value, CancellationToken token)
    {
        var values = Enumerate(value).ToArray();
        var assigned = new object?[variableNames.Count];
        for (var i = 0; i < variableNames.Count; i++)
        {
            object? assignedValue;
            if (i >= values.Length)
            {
                assignedValue = null;
            }
            else if (i == variableNames.Count - 1 && values.Length > variableNames.Count)
            {
                assignedValue = values.Skip(i).ToArray();
            }
            else
            {
                assignedValue = values[i];
            }

            await executionContext.AssignVariableAsync(variableNames[i], assignedValue, token);
            assigned[i] = assignedValue;
        }
        return assigned;
    }

    private async ValueTask IncrementVariableAsync(string variableName, int delta, CancellationToken token)
    {
        var value = EvaluateVariableAssignmentTarget(variableName);
        await executionContext.AssignVariableAsync(variableName, IncrementNumber(value, delta), token);
    }

    private object IncrementNumber(object? value, int delta)
    {
        value = PowerShellWasmOutput.AsNull(value);
        // PSUnaryOperationBinder rejects nonnumeric operands through the statement error path.
        // https://github.com/PowerShell/PowerShell/blob/v7.6.11/src/System.Management.Automation/engine/runtime/Binding/Binders.cs#L3338-L3368
        if (value is not null && (!IsNumericValue(value) || value is BigInteger))
        {
            var op = delta > 0 ? "++" : "--";
            var type = value is PowerShellWasmCustomObject ? "System.Management.Automation.PSObject"
                : PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(value) ?? "System.Object";
            throw executionContext.CreateStatementError(PowerShellWasmExceptionTypes.Runtime,
                $"The '{op}' operator works only on numbers. The operand is a '{type}'.", "OperatorRequiresNumber");
        }

        return NumericArithmetic(value, delta, PowerShellWasmBinaryOperator.Add);
    }

    private abstract class ControlFlowException : Exception
    {
    }

    private sealed class StopUpstreamFlowException(PipelineStage stage, bool pipelineFailed) : ControlFlowException
    {
        internal PipelineStage Stage { get; } = stage;
        internal bool PipelineFailed { get; } = pipelineFailed;
    }

    private sealed class ReturnFlowException : ControlFlowException
    {
    }

    // PowerShell matches loop targets case-insensitively while unwinding. An empty label selects the nearest target.
    // https://github.com/PowerShell/PowerShell/blob/767990ba06f8579d69f99eec46057541374aa892/src/System.Management.Automation/engine/parser/Compiler.cs#L4734-L4756
    private abstract class LoopFlowException(string label) : ControlFlowException
    {
        internal bool Matches(string? target) => label.Length == 0 || label.Equals(target, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class LoopBreakFlowException(string label) : LoopFlowException(label);
    private sealed class LoopContinueFlowException(string label) : LoopFlowException(label);
}
