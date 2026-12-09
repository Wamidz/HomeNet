using HomeScript.Diagnostics;
using HomeScript.Syntax;
using static HomeScript.Tests.TestHelpers;

namespace HomeScript.Tests
{
    public class ParserDiagnosticTests
    {
        [Fact]
        public void Reports_missing_close_paren_with_location()
        {
            ParseResult result = Parser.Parse("foo(1, 2\nbar()");
            Diagnostic d = Assert.Single(result.Diagnostics);
            Assert.Equal(DiagnosticCodes.ExpectedToken, d.Code);
            Assert.Contains("')'", d.Message);
            Assert.Equal("<script>(1,9): error HS2002: ')' expected but found identifier 'bar'.", d.Format(result.Source));
        }

        [Fact]
        public void Recovers_and_reports_multiple_errors()
        {
            ParseResult result = Parser.Parse("var = 1;\nlet ok = 2;\nfoo(;\nlet fine = 3;");
            Assert.True(result.Diagnostics.Count >= 2);
            Assert.Contains(result.Diagnostics, d => d.Code == DiagnosticCodes.ExpectedIdentifier);
            Assert.Contains(result.Diagnostics, d => d.Code == DiagnosticCodes.ExpectedExpression);
            // The valid declarations around the errors still make it into the tree
            Assert.Contains(result.Program.Body, s => s is VariableDeclaration v && v.Declarations[0].Id.Name == "ok");
            Assert.Contains(result.Program.Body, s => s is VariableDeclaration v && v.Declarations[0].Id.Name == "fine");
        }

        [Fact]
        public void Recovers_from_missing_colon_in_object_literal()
        {
            ParseResult result = Parser.Parse("x = { a 1, b: 2 };");
            Diagnostic d = Assert.Single(result.Diagnostics);
            Assert.Contains("':'", d.Message);
            Assert.Equal("(program (expr (= x (object (prop a 1) (prop b 2)))))", AstPrinter.Print(result.Program));
        }

        [Fact]
        public void Unexpected_closing_tokens_are_skipped()
        {
            ParseResult result = Parser.Parse("a; ) ] b;");
            Assert.Equal(2, result.Diagnostics.Count);
            Assert.Equal(4, result.Program.Body.Count); // a, error, error, b
        }

        [Theory]
        [InlineData("return 1", DiagnosticCodes.IllegalStatement)]
        [InlineData("break;", DiagnosticCodes.IllegalStatement)]
        [InlineData("while (x) { function f() { continue; } }", DiagnosticCodes.IllegalStatement)]
        [InlineData("const x;", DiagnosticCodes.MissingInitializer)]
        [InlineData("1 = 2", DiagnosticCodes.InvalidAssignmentTarget)]
        [InlineData("a + b++ = c", DiagnosticCodes.InvalidAssignmentTarget)]
        [InlineData("switch (x) { default: default: }", DiagnosticCodes.DuplicateDefault)]
        [InlineData("try {}", DiagnosticCodes.ExpectedToken)]
        [InlineData("a b", DiagnosticCodes.ExpectedToken)]
        [InlineData("throw\nx", DiagnosticCodes.ExpectedExpression)]
        [InlineData("for (let a, b of c);", DiagnosticCodes.IllegalStatement)]
        [InlineData("break nowhere;", DiagnosticCodes.IllegalStatement)]
        public void Reports_semantic_errors(string source, string code)
        {
            Assert.Contains(Errors(source), d => d.Code == code);
        }

        [Fact]
        public void Unsupported_class_is_reported_and_skipped()
        {
            ParseResult result = Parser.Parse("class A { m() { return 1 } }\nvar after = 1;");
            Assert.Contains(result.Diagnostics, d => d.Message.Contains("not supported"));
            Assert.Contains(result.Program.Body, s => s is VariableDeclaration);
        }

        [Fact]
        public void Lexer_diagnostics_are_included_in_parse_result()
        {
            ParseResult result = Parser.Parse("var s = 'unterminated\nvar t = 1;");
            Assert.Contains(result.Diagnostics, d => d.Code == DiagnosticCodes.UnterminatedString);
        }

        [Fact]
        public void Deep_nesting_is_reported_instead_of_crashing()
        {
            string source = new string('(', 20000) + "1" + new string(')', 20000);
            ParseResult result = Parser.Parse(source);
            Assert.Contains(result.Diagnostics, d => d.Message.Contains("nested too deeply"));
        }

        [Fact]
        public void Never_throws_on_garbage_input()
        {
            string[] inputs = { "", "}", "((((", "{[(", "function", "var", "x.", "a ? b", "`${", "/*", "'", "new", "for (", "=>", "...", "?.", "@#!" };
            foreach (string input in inputs)
            {
                ParseResult result = Parser.Parse(input);
                Assert.NotNull(result.Program);
            }
        }

        [Fact]
        public void Valid_source_produces_no_diagnostics()
        {
            Assert.Equal("(program)", Parse("  // just a comment\n"));
        }
    }
}
