using HomeScript.Diagnostics;
using HomeScript.Syntax;

namespace HomeScript.Tests
{
    internal static class TestHelpers
    {
        // Parses source that must be valid and returns the compact S-expression of the whole program.
        public static string Parse(string source)
        {
            ParseResult result = Parser.Parse(source);
            Assert.True(result.Diagnostics.Count == 0,
                "Unexpected diagnostics:\n" + string.Join("\n", result.Diagnostics.Select(d => d.Format(result.Source))));
            return AstPrinter.Print(result.Program);
        }

        // Parses a single expression statement and returns just the expression's S-expression.
        public static string Expr(string source)
        {
            string program = Parse(source);
            const string prefix = "(program (expr ";
            Assert.StartsWith(prefix, program);
            return program.Substring(prefix.Length, program.Length - prefix.Length - 2);
        }

        // Parses source expected to contain errors and returns the diagnostic codes in source order.
        public static IReadOnlyList<Diagnostic> Errors(string source)
        {
            ParseResult result = Parser.Parse(source);
            Assert.NotEmpty(result.Diagnostics);
            return result.Diagnostics;
        }
    }
}
