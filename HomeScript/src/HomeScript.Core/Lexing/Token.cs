using HomeScript.Text;

namespace HomeScript.Lexing
{
    // One lexical token. Value holds the decoded literal: double for numbers, the cooked string for strings and
    // template parts, a RegexValue for regex literals, and the identifier name for identifiers and keywords.
    public sealed record Token(TokenKind Kind, TextSpan Span, string Text, object? Value, bool NewlineBefore)
    {
        public override string ToString() => $"{Kind} '{Text}' {Span}";
    }

    public sealed record RegexValue(string Pattern, string Flags);

    public enum CommentKind
    {
        Line,
        Block
    }

    // Comments are kept out of the token stream but recorded here so editors can colour and fold them.
    public sealed record Comment(CommentKind Kind, TextSpan Span, string Text);
}
