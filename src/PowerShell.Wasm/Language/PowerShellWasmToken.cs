namespace PSWasm.Language;

// PowerShell source reference: src/System.Management.Automation/engine/parser/token.cs
// Ternary reference: TokenKind.QuestionMark, TokenKind.Colon, and TokenFlags.TernaryOperator.
// Browser note: this token model keeps only the token kinds currently needed by the PSWasm parser profile.
public enum PowerShellWasmTokenKind
{
    EndOfInput,
    NewLine,
    Semicolon,
    Pipe,
    PipelineChainAnd,
    PipelineChainOr,
    Equals,
    Question,
    Colon,
    Comma,
    LParen,
    RParen,
    LBrace,
    RBrace,
    LBracket,
    RBracket,
    At,
    AtLBrace,
    AtLParen,
    DollarLParen,
    Plus,
    PlusPlus,
    Minus,
    MinusMinus,
    Star,
    Slash,
    Remainder,
    DotDot,
    DoubleColon,
    QuestionDot,
    QuestionQuestion,
    Format,
    Not,
    Bnot,
    And,
    Or,
    Xor,
    Band,
    Bor,
    Bxor,
    Join,
    Ieq,
    Ine,
    Ige,
    Igt,
    Ilt,
    Ile,
    Ilike,
    Inotlike,
    Imatch,
    Inotmatch,
    Ireplace,
    Icontains,
    Inotcontains,
    Iin,
    Inotin,
    Iis,
    Inotis,
    Ias,
    Isplit,
    Ceq,
    Cne,
    Cge,
    Cgt,
    Clt,
    Cle,
    Clike,
    Cnotlike,
    Cmatch,
    Cnotmatch,
    Creplace,
    Ccontains,
    Cnotcontains,
    Cin,
    Cnotin,
    Csplit,
    Shl,
    Shr,
    Parameter,
    Variable,
    Number,
    StringLiteral,
    ExpandableStringLiteral,
    Identifier,
    Redirection
}

public readonly record struct PowerShellWasmToken(
    PowerShellWasmTokenKind Kind,
    string Text,
    int Offset,
    int Length,
    bool HasLeadingWhitespace)
{
    // Escaped dollars remain literal without inserting sentinel characters into the decoded public text.
    internal IReadOnlySet<int>? LiteralDollarOffsets { get; init; }
    internal IReadOnlySet<int>? VariableBoundaryOffsets { get; init; }
    internal bool IsEscapedText { get; init; }
    internal bool IsInCatch { get; init; }
    internal bool IsInFinally { get; init; }
    internal IReadOnlyList<string>? FinallyLoopLabels { get; init; }
    internal string? SourceScript { get; init; }
    internal bool HasDeferredMemberComment { get; init; }
}
