using HomeScript.Text;

namespace HomeScript.Diagnostics
{
    public enum DiagnosticSeverity
    {
        Error,
        Warning
    }

    // A problem found in a script. Code is stable (HS1xxx = lexer, HS2xxx = parser) so tools can filter on it.
    public sealed record Diagnostic(DiagnosticSeverity Severity, string Code, string Message, TextSpan Span)
    {
        public string Format(SourceText source)
        {
            SourceLocation loc = source.GetLocation(Span.Start);
            string severity = Severity == DiagnosticSeverity.Error ? "error" : "warning";
            return $"{source.FileName}({loc.Line},{loc.Column}): {severity} {Code}: {Message}";
        }

        public override string ToString() => $"{Code} {Span}: {Message}";
    }

    public sealed class DiagnosticBag : IEnumerable<Diagnostic>
    {
        private readonly List<Diagnostic> _items = new List<Diagnostic>();

        public int Count => _items.Count;
        public bool HasErrors => _items.Any(d => d.Severity == DiagnosticSeverity.Error);

        public void Add(Diagnostic diagnostic) => _items.Add(diagnostic);

        public void Error(string code, string message, TextSpan span) =>
            _items.Add(new Diagnostic(DiagnosticSeverity.Error, code, message, span));

        public void Warning(string code, string message, TextSpan span) =>
            _items.Add(new Diagnostic(DiagnosticSeverity.Warning, code, message, span));

        public IReadOnlyList<Diagnostic> ToList() => _items.OrderBy(d => d.Span.Start).ToList();

        public IEnumerator<Diagnostic> GetEnumerator() => _items.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // Central list of diagnostic codes, so messages stay consistent across the lexer and parser.
    public static class DiagnosticCodes
    {
        public const string UnexpectedCharacter = "HS1001";
        public const string UnterminatedString = "HS1002";
        public const string UnterminatedComment = "HS1003";
        public const string UnterminatedRegex = "HS1004";
        public const string UnterminatedTemplate = "HS1005";
        public const string InvalidNumber = "HS1006";
        public const string InvalidEscape = "HS1007";

        public const string UnexpectedToken = "HS2001";
        public const string ExpectedToken = "HS2002";
        public const string ExpectedExpression = "HS2003";
        public const string ExpectedIdentifier = "HS2004";
        public const string InvalidAssignmentTarget = "HS2005";
        public const string MissingInitializer = "HS2006";
        public const string IllegalStatement = "HS2007";
        public const string DuplicateDefault = "HS2008";
    }
}
