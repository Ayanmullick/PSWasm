namespace PSWasm.Language;

// PowerShell source reference: src/System.Management.Automation/engine/parser/ast.cs
// Ternary reference: System.Management.Automation.Language.TernaryExpressionAst.
// Member-access reference: System.Management.Automation.Language.MemberExpressionAst, including null-conditional member access.
// Browser note: this is a small AST profile for PSWasm, not a verbatim copy of SMA's full AST hierarchy.
public abstract record PowerShellWasmAst;

public sealed record ScriptAst(IReadOnlyList<StatementAst> Statements, IReadOnlyList<ParameterDeclarationAst> Parameters) : PowerShellWasmAst
{
    public ScriptAst(IReadOnlyList<StatementAst> Statements)
        : this(Statements, [])
    {
    }

    // As in the native AST, each named phase has its own statement list; Statements represents an ordinary body.
    public ScriptAst? BeginBlock { get; init; }
    public ScriptAst? ProcessBlock { get; init; }
    public ScriptAst? EndBlock { get; init; }
    public bool HasNamedBlocks => BeginBlock is not null || ProcessBlock is not null || EndBlock is not null;
    public bool UsesCmdletBinding { get; init; }
    public bool PositionalBinding { get; init; } = true;
    public string? DefaultParameterSetName { get; init; }
}

public abstract record StatementAst : PowerShellWasmAst;

public sealed record AssignmentStatementAst(string VariableName, ExpressionAst Value) : StatementAst;

public sealed record SettableAssignmentStatementAst(ExpressionAst Target, ExpressionAst Value) : StatementAst;

public sealed record CompoundAssignmentStatementAst(
    string VariableName,
    PowerShellWasmBinaryOperator Operator,
    ExpressionAst Value) : StatementAst;

public sealed record SettableCompoundAssignmentStatementAst(
    ExpressionAst Target,
    PowerShellWasmBinaryOperator Operator,
    ExpressionAst Value) : StatementAst;

public sealed record ParallelAssignmentStatementAst(IReadOnlyList<string> VariableNames, ExpressionAst Value) : StatementAst;

public sealed record VariableIncrementStatementAst(string VariableName, int Delta) : StatementAst;

public sealed record SettableIncrementStatementAst(ExpressionAst Target, int Delta) : StatementAst;

public sealed record StatementAssignmentAst(string VariableName, StatementAst Statement) : StatementAst;

public sealed record SettableStatementAssignmentAst(ExpressionAst Target, StatementAst Statement) : StatementAst;

public sealed record ParallelStatementAssignmentAst(IReadOnlyList<string> VariableNames, StatementAst Statement) : StatementAst;

public sealed record ExpressionStatementAst(ExpressionAst Expression) : StatementAst;

public sealed record CommandStatementAst(CommandAst Command) : StatementAst;

public sealed record PipelineStatementAst(IReadOnlyList<PipelineElementAst> Elements) : StatementAst;

public sealed record PipelineChainStatementAst(
    StatementAst First,
    IReadOnlyList<PipelineChainClauseAst> Clauses) : StatementAst;

public sealed record PipelineChainClauseAst(PipelineChainOperator Operator, StatementAst Statement) : PowerShellWasmAst;

public sealed record TryStatementAst(
    ScriptAst TryBlock,
    IReadOnlyList<ScriptAst> CatchBlocks,
    ScriptAst? FinallyBlock) : StatementAst
{
    // Keep original constructor, deconstruction, and record updates authoritative for catch bodies.
    public IReadOnlyList<IReadOnlyList<string>> CatchTypeNames { get; init; } = [];
    public IReadOnlyList<CatchClauseAst> CatchClauses => CatchBlocks.Select((body, index) =>
        new CatchClauseAst(index < CatchTypeNames.Count ? CatchTypeNames[index] : [], body)).ToArray();
}

public sealed record CatchClauseAst(IReadOnlyList<string> TypeNames, ScriptAst Body) : PowerShellWasmAst;

public sealed record IfStatementAst(
    IReadOnlyList<IfClauseAst> Clauses,
    ScriptAst? ElseBlock) : StatementAst;

public sealed record IfClauseAst(ExpressionAst Condition, ScriptAst Body) : PowerShellWasmAst;

// The native LabeledStatementAst associates a name with loops and switch.
// https://github.com/PowerShell/PowerShell/blob/767990ba06f8579d69f99eec46057541374aa892/src/System.Management.Automation/engine/parser/Parser.cs#L2299-L2339
public abstract record LabeledStatementAst : StatementAst
{
    public string? Label { get; init; }
}

public sealed record ForEachStatementAst(string VariableName, ExpressionAst Collection, ScriptAst Body) : LabeledStatementAst;

public sealed record WhileStatementAst(ExpressionAst Condition, ScriptAst Body) : LabeledStatementAst;

public sealed record DoWhileStatementAst(ScriptAst Body, ExpressionAst Condition, bool Until) : LabeledStatementAst;

public sealed record ForStatementAst(
    StatementAst? Initializer,
    ExpressionAst? Condition,
    StatementAst? Iterator,
    ScriptAst Body) : LabeledStatementAst;

public sealed record SwitchStatementAst(
    ExpressionAst Input,
    IReadOnlyList<SwitchClauseAst> Clauses,
    IReadOnlyList<ScriptAst> DefaultBlocks,
    SwitchMatchMode MatchMode,
    bool CaseSensitive) : LabeledStatementAst;

public sealed record SwitchClauseAst(ExpressionAst Pattern, ScriptAst Body) : PowerShellWasmAst;

public enum SwitchMatchMode
{
    Wildcard,
    Exact,
    Regex
}

public sealed record FunctionDefinitionStatementAst(
    string Name,
    IReadOnlyList<ParameterDeclarationAst> Parameters,
    ScriptAst Body) : StatementAst;

public sealed record ParamBlockStatementAst(IReadOnlyList<ParameterDeclarationAst> Parameters) : StatementAst;

public sealed record ParameterDeclarationAst(
    string Name,
    string? TypeName,
    ExpressionAst? DefaultValue,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<string> ValidateSet) : PowerShellWasmAst
{
    // Keep the original constructor/deconstruction and primary TypeName authoritative for AST consumers.
    public IReadOnlyList<string> AdditionalTypeNames { get; init; } = [];
    internal IReadOnlyList<ParameterValidationRule> ValidationRules { get; init; } =
        ValidateSet.Count == 0 ? [] : [new ParameterSetValidation(ValidateSet)];
    public bool ValueFromPipeline { get; init; }
    public bool ValueFromPipelineByPropertyName { get; init; }
    public bool ValueFromRemainingArguments => RemainingArgumentsOption == true;
    internal bool? RemainingArgumentsOption { get; init; }
    internal int? Position { get; init; }
    internal bool HasParameterAttribute { get; init; }
    internal IReadOnlyList<string?> NamedParameterSets { get; init; } = [];
    internal IReadOnlyList<ParameterSetAttribute> SetAttributes { get; init; } = [];
    internal IReadOnlyList<string?> MandatoryParameterSets { get; init; } = [];
    internal bool AllowsNull { get; init; }
    internal bool AllowsEmptyString { get; init; }
    internal bool AllowsEmptyCollection { get; init; }
    internal bool IsMandatoryInSet(string? name) =>
        MandatoryParameterSets.Any(set => set is null || string.Equals(set, name, StringComparison.OrdinalIgnoreCase));
    internal IEnumerable<string> GetTypeNames() => TypeName is null ? AdditionalTypeNames : AdditionalTypeNames.Prepend(TypeName);
}

public sealed record MetadataAttributeStatementAst(string Name) : StatementAst
{
    public bool PositionalBinding { get; init; } = true;
    public string? DefaultParameterSetName { get; init; }
}

internal sealed record ParameterSetAttribute(string? Set, int? Position, bool ByValue, bool ByProperty, bool Remaining);

public sealed record ReturnStatementAst(ExpressionAst? Expression) : StatementAst;

public sealed record ThrowStatementAst(ExpressionAst? Expression) : StatementAst
{
    public bool IsRethrow { get; init; }
}

public abstract record LoopControlStatementAst : StatementAst
{
    public ExpressionAst? Label { get; init; }
    internal string? ConstantLabel => Label switch
    {
        null => string.Empty,
        BareWordExpressionAst name => name.Value,
        StringExpressionAst text when text.IsConstant => text.Value,
        _ => null
    };
}

public sealed record BreakStatementAst : LoopControlStatementAst;

public sealed record ContinueStatementAst : LoopControlStatementAst;

public abstract record PipelineElementAst : PowerShellWasmAst;

public sealed record ExpressionPipelineElementAst(ExpressionAst Expression) : PipelineElementAst;

public sealed record CommandPipelineElementAst(CommandAst Command) : PipelineElementAst;

public sealed record CommandAst(
    string Name,
    IReadOnlyList<CommandParameterAst> Parameters,
    IReadOnlyList<CommandArgumentAst> Arguments) : PowerShellWasmAst
{
    internal MergedStreams MergedStreams { get; init; }
    internal MergedStreams SuppressedStreams { get; init; }
}

[Flags]
internal enum MergedStreams
{
    None = 0, Error = 1, Warning = 2, Verbose = 4, Debug = 8, Information = 16, Success = 32,
    All = Error | Warning | Verbose | Debug | Information
}

public sealed record CommandParameterAst(string Name, ExpressionAst? Value) : PowerShellWasmAst
{
    public int SourceOrder { get; init; } = -1;
    public bool IsInlineValue { get; init; }
}

public sealed record CommandArgumentAst(ExpressionAst Value, bool IsSplat = false) : PowerShellWasmAst
{
    public int SourceOrder { get; init; } = -1;
}

public enum PipelineChainOperator
{
    And,
    Or
}

public abstract record ExpressionAst : PowerShellWasmAst;

public sealed record BareWordExpressionAst(string Value) : ExpressionAst;

public sealed record NumberExpressionAst(object Value) : ExpressionAst;

public sealed record CommandStringExpressionAst(IReadOnlyList<ExpressionAst> Parts) : ExpressionAst;

public sealed record StringExpressionAst(string Value, bool IsExpandable) : ExpressionAst
{
    internal IReadOnlySet<int>? LiteralDollarOffsets { get; init; }
    internal IReadOnlySet<int>? VariableBoundaryOffsets { get; init; }
    internal bool IsInCatch { get; init; }
    internal bool IsInFinally { get; init; }
    internal IReadOnlyList<string>? FinallyLoopLabels { get; init; }
    internal bool IsConstant
    {
        get
        {
            if (!IsExpandable) return true;
            for (var index = Value.IndexOf('$'); index >= 0; index = Value.IndexOf('$', index + 1))
            {
                if (LiteralDollarOffsets?.Contains(index) == true) continue;
                if (Value.AsSpan(index).StartsWith("$(", StringComparison.Ordinal) ||
                    PowerShellWasmTokenizer.TryReadVariableName(Value, index, out _, out _,
                        inExpandableString: true, VariableBoundaryOffsets)) return false;
            }
            return true;
        }
    }
}

public sealed record VariableExpressionAst(string Name, bool IsEnvironment) : ExpressionAst;

public sealed record AssignmentExpressionAst(string VariableName, ExpressionAst Value) : ExpressionAst;

public sealed record ParallelAssignmentExpressionAst(IReadOnlyList<string> VariableNames, ExpressionAst Value) : ExpressionAst;

public sealed record SettableAssignmentExpressionAst(ExpressionAst Target, ExpressionAst Value) : ExpressionAst;

public sealed record CompoundAssignmentExpressionAst(
    string VariableName,
    PowerShellWasmBinaryOperator Operator,
    ExpressionAst Value) : ExpressionAst;

public sealed record SettableCompoundAssignmentExpressionAst(
    ExpressionAst Target,
    PowerShellWasmBinaryOperator Operator,
    ExpressionAst Value) : ExpressionAst;

public sealed record HashtableExpressionAst(IReadOnlyList<HashtableEntryAst> Entries) : ExpressionAst;

public sealed record HashtableEntryAst(ExpressionAst Key, ExpressionAst Value) : PowerShellWasmAst;

public sealed record TypedHashtableExpressionAst(string TypeName, HashtableExpressionAst Hashtable) : ExpressionAst;

public sealed record ArrayExpressionAst(IReadOnlyList<ExpressionAst> Items) : ExpressionAst;

public sealed record ArraySubexpressionAst(ScriptAst Script) : ExpressionAst;

public sealed record SubexpressionAst(ScriptAst Script) : ExpressionAst;

public sealed record ScriptBlockExpressionAst(ScriptAst Body) : ExpressionAst
{
    internal string? SourceText { get; init; }
}

public sealed record ParenthesizedExpressionAst(ExpressionAst Expression) : ExpressionAst;

internal sealed record RedirectedExpressionAst(ExpressionAst Expression, MergedStreams Streams, MergedStreams SuppressedStreams) : ExpressionAst;

public sealed record StatementExpressionAst(StatementAst Statement) : ExpressionAst;

public sealed record ScriptExpressionAst(ScriptAst Script) : ExpressionAst;

public sealed record TypeLiteralExpressionAst(string TypeName) : ExpressionAst;

public sealed record CastExpressionAst(string TypeName, ExpressionAst Operand) : ExpressionAst
{
    internal ParameterValidationRule? Validation { get; init; }
}

public sealed record MemberAccessExpressionAst(ExpressionAst Target, string MemberName) : ExpressionAst;

public sealed record ComputedMemberAccessExpressionAst(ExpressionAst Target, ExpressionAst MemberName) : ExpressionAst
{
    public bool NullConditional { get; init; }
}

public sealed record NullConditionalMemberAccessExpressionAst(ExpressionAst Target, string MemberName) : ExpressionAst;

public sealed record StaticMemberAccessExpressionAst(ExpressionAst Target, string MemberName) : ExpressionAst;

public sealed record MethodInvocationExpressionAst(ExpressionAst Target, IReadOnlyList<ExpressionAst> Arguments) : ExpressionAst;

public sealed record IndexExpressionAst(ExpressionAst Target, ExpressionAst Index) : ExpressionAst
{
    public bool NullConditional { get; init; }
}

public sealed record UnaryExpressionAst(PowerShellWasmUnaryOperator Operator, ExpressionAst Operand) : ExpressionAst;

public sealed record IncrementExpressionAst(ExpressionAst Target, int Delta, bool IsPrefix) : ExpressionAst;

public sealed record TernaryExpressionAst(ExpressionAst Condition, ExpressionAst IfTrue, ExpressionAst IfFalse) : ExpressionAst;

public sealed record BinaryExpressionAst(ExpressionAst Left, PowerShellWasmBinaryOperator Operator, ExpressionAst Right) : ExpressionAst;

public enum PowerShellWasmUnaryOperator
{
    Plus,
    Minus,
    Not,
    BitwiseNot,
    Join,
    Split,
    CaseSensitiveSplit
}

public enum PowerShellWasmBinaryOperator
{
    Add,
    Subtract,
    Multiply,
    Divide,
    Remainder,
    Range,
    Format,
    LogicalAnd,
    LogicalOr,
    LogicalXor,
    BitwiseAnd,
    BitwiseOr,
    BitwiseXor,
    Join,
    Split,
    CaseSensitiveSplit,
    ShiftLeft,
    ShiftRight,
    NullCoalesce,
    Equal,
    NotEqual,
    GreaterThan,
    GreaterThanOrEqual,
    LessThan,
    LessThanOrEqual,
    Like,
    NotLike,
    Match,
    NotMatch,
    Replace,
    Contains,
    NotContains,
    In,
    NotIn,
    TypeIs,
    TypeIsNot,
    TypeAs,
    CaseSensitiveEqual,
    CaseSensitiveNotEqual,
    CaseSensitiveGreaterThan,
    CaseSensitiveGreaterThanOrEqual,
    CaseSensitiveLessThan,
    CaseSensitiveLessThanOrEqual,
    CaseSensitiveLike,
    CaseSensitiveNotLike,
    CaseSensitiveMatch,
    CaseSensitiveNotMatch,
    CaseSensitiveReplace,
    CaseSensitiveContains,
    CaseSensitiveNotContains,
    CaseSensitiveIn,
    CaseSensitiveNotIn
}
