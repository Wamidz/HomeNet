using HomeScript.Text;

namespace HomeScript.Syntax
{
    // The abstract syntax tree. Nodes are immutable records and every node carries the source span it was parsed
    // from, so tools can map any node back to a line and column. Shapes follow ESTree loosely so the names will be
    // familiar to anyone who has worked with other JavaScript tooling.

    public abstract record Node(TextSpan Span);

    public abstract record Statement(TextSpan Span) : Node(Span);

    public abstract record Expression(TextSpan Span) : Node(Span);

    public sealed record Program(TextSpan Span, IReadOnlyList<Statement> Body) : Node(Span);

    // ------------------------------------------------------------------ declarations

    public enum VariableKind
    {
        Var,
        Let,
        Const
    }

    public sealed record VariableDeclaration(TextSpan Span, VariableKind Kind, IReadOnlyList<VariableDeclarator> Declarations) : Statement(Span);

    public sealed record VariableDeclarator(TextSpan Span, Identifier Id, Expression? Init) : Node(Span);

    public sealed record Parameter(TextSpan Span, Identifier Name, Expression? Default, bool IsRest) : Node(Span);

    public sealed record FunctionDeclaration(TextSpan Span, Identifier Name, IReadOnlyList<Parameter> Params, BlockStatement Body) : Statement(Span);

    // ------------------------------------------------------------------ statements

    public sealed record ExpressionStatement(TextSpan Span, Expression Expression) : Statement(Span);

    public sealed record BlockStatement(TextSpan Span, IReadOnlyList<Statement> Body) : Statement(Span);

    public sealed record EmptyStatement(TextSpan Span) : Statement(Span);

    public sealed record IfStatement(TextSpan Span, Expression Test, Statement Consequent, Statement? Alternate) : Statement(Span);

    // Init is a VariableDeclaration or an Expression (or null).
    public sealed record ForStatement(TextSpan Span, Node? Init, Expression? Test, Expression? Update, Statement Body) : Statement(Span);

    // Left is a VariableDeclaration with one declarator, or an assignment target expression.
    public sealed record ForInStatement(TextSpan Span, Node Left, Expression Right, Statement Body) : Statement(Span);

    public sealed record ForOfStatement(TextSpan Span, Node Left, Expression Right, Statement Body) : Statement(Span);

    public sealed record WhileStatement(TextSpan Span, Expression Test, Statement Body) : Statement(Span);

    public sealed record DoWhileStatement(TextSpan Span, Statement Body, Expression Test) : Statement(Span);

    public sealed record ReturnStatement(TextSpan Span, Expression? Argument) : Statement(Span);

    public sealed record BreakStatement(TextSpan Span, Identifier? Label) : Statement(Span);

    public sealed record ContinueStatement(TextSpan Span, Identifier? Label) : Statement(Span);

    public sealed record ThrowStatement(TextSpan Span, Expression Argument) : Statement(Span);

    public sealed record TryStatement(TextSpan Span, BlockStatement Block, CatchClause? Handler, BlockStatement? Finalizer) : Statement(Span);

    // Param is null for "catch { ... }" (optional catch binding).
    public sealed record CatchClause(TextSpan Span, Identifier? Param, BlockStatement Body) : Node(Span);

    public sealed record SwitchStatement(TextSpan Span, Expression Discriminant, IReadOnlyList<SwitchCase> Cases) : Statement(Span);

    // Test is null for the "default:" case.
    public sealed record SwitchCase(TextSpan Span, Expression? Test, IReadOnlyList<Statement> Consequent) : Node(Span);

    public sealed record LabeledStatement(TextSpan Span, Identifier Label, Statement Body) : Statement(Span);

    public sealed record DebuggerStatement(TextSpan Span) : Statement(Span);

    public sealed record WithStatement(TextSpan Span, Expression Object, Statement Body) : Statement(Span);

    // Placeholder the parser leaves where it could not make sense of the source. A diagnostic always accompanies it.
    public sealed record ErrorStatement(TextSpan Span) : Statement(Span);

    // ------------------------------------------------------------------ primary expressions

    public sealed record Identifier(TextSpan Span, string Name) : Expression(Span);

    public sealed record NumberLiteral(TextSpan Span, double Value) : Expression(Span);

    public sealed record StringLiteral(TextSpan Span, string Value) : Expression(Span);

    public sealed record BooleanLiteral(TextSpan Span, bool Value) : Expression(Span);

    public sealed record NullLiteral(TextSpan Span) : Expression(Span);

    public sealed record RegexLiteral(TextSpan Span, string Pattern, string Flags) : Expression(Span);

    public sealed record ThisExpression(TextSpan Span) : Expression(Span);

    // Quasis always has exactly one more element than Expressions.
    public sealed record TemplateLiteral(TextSpan Span, IReadOnlyList<TemplateElement> Quasis, IReadOnlyList<Expression> Expressions) : Expression(Span);

    public sealed record TemplateElement(TextSpan Span, string Cooked, string Raw) : Node(Span);

    public sealed record TaggedTemplateExpression(TextSpan Span, Expression Tag, TemplateLiteral Quasi) : Expression(Span);

    // Null entries are holes: [1, , 3]
    public sealed record ArrayExpression(TextSpan Span, IReadOnlyList<Expression?> Elements) : Expression(Span);

    // Each entry is a Property or a SpreadElement.
    public sealed record ObjectExpression(TextSpan Span, IReadOnlyList<Node> Properties) : Expression(Span);

    public enum PropertyKind
    {
        Init,
        Get,
        Set
    }

    // Key is an Identifier (non-computed name), a StringLiteral or NumberLiteral, or any expression when Computed.
    public sealed record Property(TextSpan Span, PropertyKind Kind, Expression Key, Expression Value, bool Computed, bool Shorthand, bool Method) : Node(Span);

    public sealed record SpreadElement(TextSpan Span, Expression Argument) : Expression(Span);

    public sealed record FunctionExpression(TextSpan Span, Identifier? Name, IReadOnlyList<Parameter> Params, BlockStatement Body) : Expression(Span);

    // Body is a BlockStatement or, for concise arrows, an Expression.
    public sealed record ArrowFunctionExpression(TextSpan Span, IReadOnlyList<Parameter> Params, Node Body) : Expression(Span);

    // ------------------------------------------------------------------ operators

    public enum UnaryOperator
    {
        Minus,
        Plus,
        LogicalNot,
        BitwiseNot,
        Typeof,
        Void,
        Delete
    }

    public enum UpdateOperator
    {
        Increment,
        Decrement
    }

    public enum BinaryOperator
    {
        Add,
        Subtract,
        Multiply,
        Divide,
        Modulo,
        Exponent,
        LeftShift,
        RightShift,
        UnsignedRightShift,
        BitwiseAnd,
        BitwiseOr,
        BitwiseXor,
        Equal,
        NotEqual,
        StrictEqual,
        StrictNotEqual,
        LessThan,
        GreaterThan,
        LessThanOrEqual,
        GreaterThanOrEqual,
        In,
        Instanceof
    }

    public enum LogicalOperator
    {
        And,
        Or,
        NullishCoalescing
    }

    public enum AssignmentOperator
    {
        Assign,
        AddAssign,
        SubtractAssign,
        MultiplyAssign,
        DivideAssign,
        ModuloAssign,
        ExponentAssign,
        LeftShiftAssign,
        RightShiftAssign,
        UnsignedRightShiftAssign,
        BitwiseAndAssign,
        BitwiseOrAssign,
        BitwiseXorAssign,
        LogicalAndAssign,
        LogicalOrAssign,
        NullishAssign
    }

    public sealed record UnaryExpression(TextSpan Span, UnaryOperator Operator, Expression Argument) : Expression(Span);

    public sealed record UpdateExpression(TextSpan Span, UpdateOperator Operator, bool Prefix, Expression Argument) : Expression(Span);

    public sealed record BinaryExpression(TextSpan Span, BinaryOperator Operator, Expression Left, Expression Right) : Expression(Span);

    public sealed record LogicalExpression(TextSpan Span, LogicalOperator Operator, Expression Left, Expression Right) : Expression(Span);

    // Target is an Identifier or MemberExpression.
    public sealed record AssignmentExpression(TextSpan Span, AssignmentOperator Operator, Expression Target, Expression Value) : Expression(Span);

    public sealed record ConditionalExpression(TextSpan Span, Expression Test, Expression Consequent, Expression Alternate) : Expression(Span);

    public sealed record SequenceExpression(TextSpan Span, IReadOnlyList<Expression> Expressions) : Expression(Span);

    // ------------------------------------------------------------------ calls and members

    // Arguments may contain SpreadElement entries.
    public sealed record CallExpression(TextSpan Span, Expression Callee, IReadOnlyList<Expression> Arguments, bool Optional) : Expression(Span);

    public sealed record NewExpression(TextSpan Span, Expression Callee, IReadOnlyList<Expression> Arguments) : Expression(Span);

    // Property is an Identifier when not Computed (obj.name), any expression when Computed (obj[expr]).
    public sealed record MemberExpression(TextSpan Span, Expression Object, Expression Property, bool Computed, bool Optional) : Expression(Span);

    // Wraps a member/call chain that contains at least one "?.", marking how far the short-circuit reaches.
    public sealed record ChainExpression(TextSpan Span, Expression Expression) : Expression(Span);

    public sealed record ErrorExpression(TextSpan Span) : Expression(Span);

    public static class OperatorFacts
    {
        public static string ToText(UnaryOperator op) => op switch
        {
            UnaryOperator.Minus => "-",
            UnaryOperator.Plus => "+",
            UnaryOperator.LogicalNot => "!",
            UnaryOperator.BitwiseNot => "~",
            UnaryOperator.Typeof => "typeof",
            UnaryOperator.Void => "void",
            UnaryOperator.Delete => "delete",
            _ => op.ToString()
        };

        public static string ToText(UpdateOperator op) => op == UpdateOperator.Increment ? "++" : "--";

        public static string ToText(BinaryOperator op) => op switch
        {
            BinaryOperator.Add => "+",
            BinaryOperator.Subtract => "-",
            BinaryOperator.Multiply => "*",
            BinaryOperator.Divide => "/",
            BinaryOperator.Modulo => "%",
            BinaryOperator.Exponent => "**",
            BinaryOperator.LeftShift => "<<",
            BinaryOperator.RightShift => ">>",
            BinaryOperator.UnsignedRightShift => ">>>",
            BinaryOperator.BitwiseAnd => "&",
            BinaryOperator.BitwiseOr => "|",
            BinaryOperator.BitwiseXor => "^",
            BinaryOperator.Equal => "==",
            BinaryOperator.NotEqual => "!=",
            BinaryOperator.StrictEqual => "===",
            BinaryOperator.StrictNotEqual => "!==",
            BinaryOperator.LessThan => "<",
            BinaryOperator.GreaterThan => ">",
            BinaryOperator.LessThanOrEqual => "<=",
            BinaryOperator.GreaterThanOrEqual => ">=",
            BinaryOperator.In => "in",
            BinaryOperator.Instanceof => "instanceof",
            _ => op.ToString()
        };

        public static string ToText(LogicalOperator op) => op switch
        {
            LogicalOperator.And => "&&",
            LogicalOperator.Or => "||",
            _ => "??"
        };

        public static string ToText(AssignmentOperator op) => op switch
        {
            AssignmentOperator.Assign => "=",
            AssignmentOperator.AddAssign => "+=",
            AssignmentOperator.SubtractAssign => "-=",
            AssignmentOperator.MultiplyAssign => "*=",
            AssignmentOperator.DivideAssign => "/=",
            AssignmentOperator.ModuloAssign => "%=",
            AssignmentOperator.ExponentAssign => "**=",
            AssignmentOperator.LeftShiftAssign => "<<=",
            AssignmentOperator.RightShiftAssign => ">>=",
            AssignmentOperator.UnsignedRightShiftAssign => ">>>=",
            AssignmentOperator.BitwiseAndAssign => "&=",
            AssignmentOperator.BitwiseOrAssign => "|=",
            AssignmentOperator.BitwiseXorAssign => "^=",
            AssignmentOperator.LogicalAndAssign => "&&=",
            AssignmentOperator.LogicalOrAssign => "||=",
            _ => "??="
        };
    }
}
