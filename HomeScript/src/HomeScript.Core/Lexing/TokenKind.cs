namespace HomeScript.Lexing
{
    public enum TokenKind
    {
        EndOfFile,
        BadToken,

        // Literals and names
        Identifier,
        NumberLiteral,
        StringLiteral,
        RegexLiteral,
        NoSubstitutionTemplate, // `text`
        TemplateHead,           // `text${
        TemplateMiddle,         // }text${
        TemplateTail,           // }text`

        // Reserved words
        BreakKeyword,
        CaseKeyword,
        CatchKeyword,
        ClassKeyword,
        ConstKeyword,
        ContinueKeyword,
        DebuggerKeyword,
        DefaultKeyword,
        DeleteKeyword,
        DoKeyword,
        ElseKeyword,
        ExportKeyword,
        ExtendsKeyword,
        FalseKeyword,
        FinallyKeyword,
        ForKeyword,
        FunctionKeyword,
        IfKeyword,
        ImportKeyword,
        InKeyword,
        InstanceofKeyword,
        NewKeyword,
        NullKeyword,
        ReturnKeyword,
        SuperKeyword,
        SwitchKeyword,
        ThisKeyword,
        ThrowKeyword,
        TrueKeyword,
        TryKeyword,
        TypeofKeyword,
        VarKeyword,
        VoidKeyword,
        WhileKeyword,
        WithKeyword,

        // Punctuators
        OpenBrace,          // {
        CloseBrace,         // }
        OpenParen,          // (
        CloseParen,         // )
        OpenBracket,        // [
        CloseBracket,       // ]
        Dot,                // .
        DotDotDot,          // ...
        Semicolon,          // ;
        Comma,              // ,
        Less,               // <
        Greater,            // >
        LessEquals,         // <=
        GreaterEquals,      // >=
        EqualsEquals,       // ==
        BangEquals,         // !=
        EqualsEqualsEquals, // ===
        BangEqualsEquals,   // !==
        Plus,               // +
        Minus,              // -
        Star,               // *
        Slash,              // /
        Percent,            // %
        StarStar,           // **
        PlusPlus,           // ++
        MinusMinus,         // --
        LessLess,           // <<
        GreaterGreater,     // >>
        GreaterGreaterGreater, // >>>
        Ampersand,          // &
        Bar,                // |
        Caret,              // ^
        Bang,               // !
        Tilde,              // ~
        AmpersandAmpersand, // &&
        BarBar,             // ||
        QuestionQuestion,   // ??
        Question,           // ?
        QuestionDot,        // ?.
        Colon,              // :
        Equals,             // =
        PlusEquals,         // +=
        MinusEquals,        // -=
        StarEquals,         // *=
        SlashEquals,        // /=
        PercentEquals,      // %=
        StarStarEquals,     // **=
        LessLessEquals,     // <<=
        GreaterGreaterEquals, // >>=
        GreaterGreaterGreaterEquals, // >>>=
        AmpersandEquals,    // &=
        BarEquals,          // |=
        CaretEquals,        // ^=
        AmpersandAmpersandEquals, // &&=
        BarBarEquals,       // ||=
        QuestionQuestionEquals,   // ??=
        Arrow,              // =>
    }

    public static class TokenFacts
    {
        private static readonly Dictionary<string, TokenKind> Keywords = new Dictionary<string, TokenKind>(StringComparer.Ordinal)
        {
            ["break"] = TokenKind.BreakKeyword,
            ["case"] = TokenKind.CaseKeyword,
            ["catch"] = TokenKind.CatchKeyword,
            ["class"] = TokenKind.ClassKeyword,
            ["const"] = TokenKind.ConstKeyword,
            ["continue"] = TokenKind.ContinueKeyword,
            ["debugger"] = TokenKind.DebuggerKeyword,
            ["default"] = TokenKind.DefaultKeyword,
            ["delete"] = TokenKind.DeleteKeyword,
            ["do"] = TokenKind.DoKeyword,
            ["else"] = TokenKind.ElseKeyword,
            ["export"] = TokenKind.ExportKeyword,
            ["extends"] = TokenKind.ExtendsKeyword,
            ["false"] = TokenKind.FalseKeyword,
            ["finally"] = TokenKind.FinallyKeyword,
            ["for"] = TokenKind.ForKeyword,
            ["function"] = TokenKind.FunctionKeyword,
            ["if"] = TokenKind.IfKeyword,
            ["import"] = TokenKind.ImportKeyword,
            ["in"] = TokenKind.InKeyword,
            ["instanceof"] = TokenKind.InstanceofKeyword,
            ["new"] = TokenKind.NewKeyword,
            ["null"] = TokenKind.NullKeyword,
            ["return"] = TokenKind.ReturnKeyword,
            ["super"] = TokenKind.SuperKeyword,
            ["switch"] = TokenKind.SwitchKeyword,
            ["this"] = TokenKind.ThisKeyword,
            ["throw"] = TokenKind.ThrowKeyword,
            ["true"] = TokenKind.TrueKeyword,
            ["try"] = TokenKind.TryKeyword,
            ["typeof"] = TokenKind.TypeofKeyword,
            ["var"] = TokenKind.VarKeyword,
            ["void"] = TokenKind.VoidKeyword,
            ["while"] = TokenKind.WhileKeyword,
            ["with"] = TokenKind.WithKeyword,
        };

        public static TokenKind GetKeywordKind(string text) =>
            Keywords.TryGetValue(text, out TokenKind kind) ? kind : TokenKind.Identifier;

        public static bool IsKeyword(TokenKind kind) => kind >= TokenKind.BreakKeyword && kind <= TokenKind.WithKeyword;

        public static bool IsPunctuator(TokenKind kind) => kind >= TokenKind.OpenBrace;

        // Identifier or reserved word: anything usable as a property name after "." or in an object literal key.
        public static bool IsIdentifierName(TokenKind kind) => kind == TokenKind.Identifier || IsKeyword(kind);

        public static bool IsAssignmentOperator(TokenKind kind) =>
            kind == TokenKind.Equals ||
            (kind >= TokenKind.PlusEquals && kind <= TokenKind.QuestionQuestionEquals);
    }
}
