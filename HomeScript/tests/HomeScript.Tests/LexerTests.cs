using HomeScript.Diagnostics;
using HomeScript.Lexing;

namespace HomeScript.Tests
{
    public class LexerTests
    {
        private static List<Token> Lex(string source, bool allowErrors = false)
        {
            LexResult result = Lexer.Tokenize(source);
            if (!allowErrors) Assert.Empty(result.Diagnostics);
            return result.Tokens.ToList();
        }

        private static TokenKind[] Kinds(string source) => Lex(source).Select(t => t.Kind).ToArray();

        [Fact]
        public void Lexes_keywords_identifiers_and_punctuators()
        {
            Assert.Equal(
                new[] { TokenKind.VarKeyword, TokenKind.Identifier, TokenKind.Equals, TokenKind.NumberLiteral, TokenKind.Semicolon, TokenKind.EndOfFile },
                Kinds("var x = 1;"));
        }

        [Fact]
        public void Uses_longest_match_for_operators()
        {
            Assert.Equal(
                new[] { TokenKind.GreaterGreaterGreaterEquals, TokenKind.BangEqualsEquals, TokenKind.StarStarEquals, TokenKind.QuestionQuestionEquals, TokenKind.Arrow, TokenKind.DotDotDot, TokenKind.EndOfFile },
                Kinds(">>>= !== **= ??= => ..."));
        }

        [Fact]
        public void Question_dot_before_digit_is_conditional()
        {
            Assert.Equal(
                new[] { TokenKind.Identifier, TokenKind.Question, TokenKind.NumberLiteral, TokenKind.Colon, TokenKind.Identifier, TokenKind.EndOfFile },
                Kinds("a?.5:b"));
            Assert.Equal(TokenKind.QuestionDot, Lex("a?.b")[1].Kind);
        }

        [Theory]
        [InlineData("42", 42)]
        [InlineData("3.25", 3.25)]
        [InlineData(".5", 0.5)]
        [InlineData("5.", 5)]
        [InlineData("1e3", 1000)]
        [InlineData("2.5E-1", 0.25)]
        [InlineData("0xFF", 255)]
        [InlineData("0o17", 15)]
        [InlineData("0b101", 5)]
        [InlineData("017", 15)]
        [InlineData("019", 19)]
        [InlineData("1_000_000", 1000000)]
        public void Lexes_number_literals(string source, double expected)
        {
            Token token = Lex(source)[0];
            Assert.Equal(TokenKind.NumberLiteral, token.Kind);
            Assert.Equal(expected, (double)token.Value!);
        }

        [Theory]
        [InlineData("'abc'", "abc")]
        [InlineData("\"a\\nb\\tc\"", "a\nb\tc")]
        [InlineData("'\\x41\\u0042\\u{43}'", "ABC")]
        [InlineData("'it\\'s'", "it's")]
        [InlineData("'a\\\nb'", "ab")]
        [InlineData("'\\101'", "A")]
        [InlineData("'\\0'", "\0")]
        [InlineData("'\\uD83D\\uDE00'", "😀")]
        public void Decodes_string_escapes(string source, string expected)
        {
            Token token = Lex(source)[0];
            Assert.Equal(TokenKind.StringLiteral, token.Kind);
            Assert.Equal(expected, (string)token.Value!);
        }

        [Fact]
        public void Reports_unterminated_string_and_keeps_going()
        {
            LexResult result = Lexer.Tokenize("'abc\nx");
            Assert.Contains(result.Diagnostics, d => d.Code == DiagnosticCodes.UnterminatedString);
            Assert.Equal(TokenKind.Identifier, result.Tokens[1].Kind);
        }

        [Fact]
        public void Slash_is_regex_at_expression_start_and_division_after_operand()
        {
            List<Token> tokens = Lex("x = /a[/]b/g; y = a / b / c;");
            Token regex = tokens[2];
            Assert.Equal(TokenKind.RegexLiteral, regex.Kind);
            Assert.Equal(new RegexValue("a[/]b", "g"), regex.Value);
            Assert.Equal(2, tokens.Count(t => t.Kind == TokenKind.Slash));
        }

        [Fact]
        public void Regex_allowed_after_keyword_like_return()
        {
            Assert.Equal(TokenKind.RegexLiteral, Lex("return /x/.test(s)")[1].Kind);
        }

        [Fact]
        public void Lexes_template_with_nested_braces_in_substitution()
        {
            List<Token> tokens = Lex("`a${ {b: 1}.b }c${d}e`");
            Assert.Equal(TokenKind.TemplateHead, tokens[0].Kind);
            Assert.Equal("a", tokens[0].Value);
            Assert.Contains(tokens, t => t.Kind == TokenKind.TemplateMiddle && (string)t.Value! == "c");
            Assert.Contains(tokens, t => t.Kind == TokenKind.TemplateTail && (string)t.Value! == "e");
        }

        [Fact]
        public void Lexes_nested_templates()
        {
            TokenKind[] kinds = Kinds("`x${`y${z}`}`");
            Assert.Equal(
                new[] { TokenKind.TemplateHead, TokenKind.TemplateHead, TokenKind.Identifier, TokenKind.TemplateTail, TokenKind.TemplateTail, TokenKind.EndOfFile },
                kinds);
        }

        [Fact]
        public void Records_comments_and_newline_flags()
        {
            LexResult result = Lexer.Tokenize("a // one\n/* two\n */ b /* three */ c");
            Assert.Equal(3, result.Comments.Count);
            Assert.True(result.Tokens[1].NewlineBefore);   // b: line comment ended a line
            Assert.False(result.Tokens[2].NewlineBefore);  // c: block comment on the same line
        }

        [Fact]
        public void Multiline_block_comment_counts_as_newline()
        {
            List<Token> tokens = Lex("a /*\n*/ b");
            Assert.True(tokens[1].NewlineBefore);
        }

        [Fact]
        public void Skips_html_comment_markers_and_hashbang()
        {
            Assert.Equal(new[] { TokenKind.Identifier, TokenKind.EndOfFile }, Kinds("#!/usr/bin/env node\n<!-- hide\nx\n--> done"));
        }

        [Fact]
        public void Escaped_keyword_is_an_identifier()
        {
            Token token = Lex("\\u0069f")[0];
            Assert.Equal(TokenKind.Identifier, token.Kind);
            Assert.Equal("if", token.Value);
        }

        [Fact]
        public void Accepts_unicode_identifiers()
        {
            Token token = Lex("café_ñ")[0];
            Assert.Equal(TokenKind.Identifier, token.Kind);
            Assert.Equal("café_ñ", token.Value);
        }

        [Fact]
        public void Reports_unexpected_character_with_its_span()
        {
            LexResult result = Lexer.Tokenize("a # b");
            Diagnostic d = Assert.Single(result.Diagnostics);
            Assert.Equal(DiagnosticCodes.UnexpectedCharacter, d.Code);
            Assert.Equal(2, d.Span.Start);
        }

        [Fact]
        public void Token_spans_point_at_source_text()
        {
            List<Token> tokens = Lex("let  answer = 42");
            Assert.Equal(5, tokens[1].Span.Start);
            Assert.Equal(6, tokens[1].Span.Length);
            Assert.Equal("answer", tokens[1].Text);
        }
    }
}
