using System.Runtime.CompilerServices;
using HomeScript.Diagnostics;
using HomeScript.Lexing;
using HomeScript.Text;

namespace HomeScript.Syntax
{
    public sealed class ParseResult
    {
        public SourceText Source { get; }
        public Program Program { get; }
        public IReadOnlyList<Token> Tokens { get; }
        public IReadOnlyList<Comment> Comments { get; }
        public IReadOnlyList<Diagnostic> Diagnostics { get; }

        public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

        public ParseResult(SourceText source, Program program, IReadOnlyList<Token> tokens, IReadOnlyList<Comment> comments, IReadOnlyList<Diagnostic> diagnostics)
        {
            Source = source;
            Program = program;
            Tokens = tokens;
            Comments = comments;
            Diagnostics = diagnostics;
        }
    }

    // Recursive-descent parser producing the AST in Ast.cs.
    //
    // Error handling is built for editors as much as for the browser: the parser never throws on bad input. It
    // reports a diagnostic, leaves an ErrorStatement/ErrorExpression in the tree, skips ahead to a sensible point
    // and carries on, so one typo doesn't hide every later problem. The one exception is input nested so deeply
    // that recursion would overflow the stack; that stops the parse with a diagnostic and returns what was built.
    //
    // Automatic semicolon insertion (ASI) follows the spec's three rules: a missing ";" is accepted before "}",
    // at the end of input, or when the next token starts on a new line. The "restricted productions" (return,
    // break, continue, throw and postfix ++/--) are handled where those constructs are parsed.
    public sealed class Parser
    {
        private const int MaxDepth = 1500;

        private readonly SourceText _source;
        private readonly List<Token> _tokens;
        private readonly int[] _matchingClose;
        private readonly DiagnosticBag _diagnostics = new DiagnosticBag();
        private int _pos;
        private int _depth;

        // Context flags
        private bool _noIn;          // inside a for(...) initialiser, where "in" ends the expression
        private int _functionDepth;  // > 0 inside a function body (return is legal)
        private int _loopDepth;      // > 0 inside a loop (continue is legal)
        private int _breakableDepth; // > 0 inside a loop or switch (unlabelled break is legal)
        private readonly List<string> _labels = new List<string>();

        private sealed class ParseAbortException : Exception
        {
        }

        private Parser(SourceText source, LexResult lexed)
        {
            _source = source;
            _tokens = lexed.Tokens.Where(t => t.Kind != TokenKind.BadToken).ToList();
            _matchingClose = ComputeMatchingClosers(_tokens);
            foreach (Diagnostic d in lexed.Diagnostics) _diagnostics.Add(d);
        }

        public static ParseResult Parse(SourceText source)
        {
            LexResult lexed = Lexer.Tokenize(source);
            var parser = new Parser(source, lexed);
            Program program = parser.ParseProgram();
            return new ParseResult(source, program, lexed.Tokens, lexed.Comments, parser._diagnostics.ToList());
        }

        public static ParseResult Parse(string text, string fileName = "<script>") => Parse(new SourceText(text, fileName));

        // ================================================================== token helpers

        private Token Current => _tokens[_pos];
        private Token PeekToken(int offset = 1) => _tokens[Math.Min(_pos + offset, _tokens.Count - 1)];
        private Token Previous => _tokens[Math.Max(0, _pos - 1)];
        private TokenKind Kind => Current.Kind;
        private bool AtEnd => Current.Kind == TokenKind.EndOfFile;

        private Token Advance()
        {
            Token t = Current;
            if (!AtEnd) _pos++;
            return t;
        }

        private bool At(TokenKind kind) => Current.Kind == kind;

        private bool AtContextual(string name) => Current.Kind == TokenKind.Identifier && (string?)Current.Value == name && Current.Text == name;

        private bool TryConsume(TokenKind kind)
        {
            if (Current.Kind != kind) return false;
            Advance();
            return true;
        }

        // Consumes the expected token, or reports it missing and continues as if it had been there.
        private Token Expect(TokenKind kind, string display)
        {
            if (Current.Kind == kind) return Advance();
            ReportExpected(display);
            return new Token(kind, new TextSpan(Current.Span.Start, 0), string.Empty, null, false);
        }

        private void ReportExpected(string display)
        {
            // Point at the end of the previous token when the problem is a missing token at a line break
            TextSpan span = Current.NewlineBefore && _pos > 0 ? new TextSpan(Previous.Span.End, 0) : Current.Span;
            _diagnostics.Error(DiagnosticCodes.ExpectedToken, $"'{display}' expected but found {Describe(Current)}.", span);
        }

        private static string Describe(Token token) => token.Kind switch
        {
            TokenKind.EndOfFile => "end of input",
            TokenKind.Identifier => $"identifier '{token.Text}'",
            TokenKind.NumberLiteral => $"number '{token.Text}'",
            TokenKind.StringLiteral => "string literal",
            TokenKind.RegexLiteral => "regular expression",
            TokenKind.NoSubstitutionTemplate or TokenKind.TemplateHead or TokenKind.TemplateMiddle or TokenKind.TemplateTail => "template literal",
            _ => $"'{token.Text}'"
        };

        private TextSpan SpanFrom(int startOffset) => TextSpan.FromBounds(startOffset, Math.Max(startOffset, Previous.Span.End));

        // Automatic semicolon insertion.
        private void ConsumeSemicolon()
        {
            if (TryConsume(TokenKind.Semicolon)) return;
            if (At(TokenKind.CloseBrace) || AtEnd || Current.NewlineBefore) return;
            ReportExpected(";");
        }

        private void EnterRecursion()
        {
            if (++_depth > MaxDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                _diagnostics.Error(DiagnosticCodes.UnexpectedToken, "Script is nested too deeply to parse.", Current.Span);
                throw new ParseAbortException();
            }
        }

        private void ExitRecursion() => _depth--;

        // ================================================================== program and statements

        private Program ParseProgram()
        {
            var body = new List<Statement>();
            try
            {
                while (!AtEnd)
                {
                    ParseStatementInto(body);
                }
            }
            catch (ParseAbortException)
            {
                // Diagnostic already reported; return the statements parsed so far
            }
            return new Program(TextSpan.FromBounds(0, _source.Length), body);
        }

        // Parses one statement and guarantees progress: if nothing was consumed the offending token is skipped.
        private void ParseStatementInto(List<Statement> list)
        {
            int before = _pos;
            list.Add(ParseStatement());
            if (_pos == before && !AtEnd)
            {
                Token bad = Advance();
                _diagnostics.Error(DiagnosticCodes.UnexpectedToken, $"Unexpected {Describe(bad)}.", bad.Span);
            }
        }

        private Statement ParseStatement()
        {
            EnterRecursion();
            try
            {
                return ParseStatementCore();
            }
            finally
            {
                ExitRecursion();
            }
        }

        private Statement ParseStatementCore()
        {
            switch (Kind)
            {
                case TokenKind.OpenBrace: return ParseBlock();
                case TokenKind.Semicolon:
                    return new EmptyStatement(Advance().Span);
                case TokenKind.VarKeyword:
                case TokenKind.ConstKeyword:
                    return ParseVariableStatement();
                case TokenKind.FunctionKeyword: return ParseFunctionDeclaration();
                case TokenKind.IfKeyword: return ParseIf();
                case TokenKind.ForKeyword: return ParseFor();
                case TokenKind.WhileKeyword: return ParseWhile();
                case TokenKind.DoKeyword: return ParseDoWhile();
                case TokenKind.ReturnKeyword: return ParseReturn();
                case TokenKind.BreakKeyword: return ParseBreakOrContinue(isBreak: true);
                case TokenKind.ContinueKeyword: return ParseBreakOrContinue(isBreak: false);
                case TokenKind.ThrowKeyword: return ParseThrow();
                case TokenKind.TryKeyword: return ParseTry();
                case TokenKind.SwitchKeyword: return ParseSwitch();
                case TokenKind.WithKeyword: return ParseWith();
                case TokenKind.DebuggerKeyword:
                {
                    int start = Advance().Span.Start;
                    ConsumeSemicolon();
                    return new DebuggerStatement(SpanFrom(start));
                }
                case TokenKind.ClassKeyword:
                case TokenKind.ImportKeyword:
                case TokenKind.ExportKeyword:
                    return ParseUnsupported($"'{Current.Text}' is not supported yet.");
                case TokenKind.CloseBrace:
                case TokenKind.CloseParen:
                case TokenKind.CloseBracket:
                case TokenKind.ElseKeyword:
                case TokenKind.CaseKeyword:
                case TokenKind.DefaultKeyword:
                case TokenKind.CatchKeyword:
                case TokenKind.FinallyKeyword:
                {
                    Token bad = Advance();
                    _diagnostics.Error(DiagnosticCodes.UnexpectedToken, $"Unexpected {Describe(bad)}.", bad.Span);
                    return new ErrorStatement(bad.Span);
                }
            }

            if (Kind == TokenKind.Identifier)
            {
                // "let" is only a keyword when a binding follows it; "let = 1" is a plain assignment
                if (AtContextual("let") && (PeekToken().Kind == TokenKind.Identifier || PeekToken().Kind == TokenKind.OpenBracket || PeekToken().Kind == TokenKind.OpenBrace))
                {
                    return ParseVariableStatement();
                }
                if (PeekToken().Kind == TokenKind.Colon)
                {
                    return ParseLabeled();
                }
            }

            return ParseExpressionStatement();
        }

        // Reports an unsupported construct and skips to the end of it (balanced braces), so parsing can resume.
        private Statement ParseUnsupported(string message)
        {
            int start = Current.Span.Start;
            _diagnostics.Error(DiagnosticCodes.IllegalStatement, message, Current.Span);
            int depth = 0;
            while (!AtEnd)
            {
                TokenKind k = Kind;
                Advance();
                if (k == TokenKind.OpenBrace) depth++;
                else if (k == TokenKind.CloseBrace && --depth <= 0) break;
                else if (k == TokenKind.Semicolon && depth == 0) break;
            }
            return new ErrorStatement(SpanFrom(start));
        }

        private BlockStatement ParseBlock()
        {
            int start = Expect(TokenKind.OpenBrace, "{").Span.Start;
            var body = new List<Statement>();
            while (!At(TokenKind.CloseBrace) && !AtEnd)
            {
                ParseStatementInto(body);
            }
            Expect(TokenKind.CloseBrace, "}");
            return new BlockStatement(SpanFrom(start), body);
        }

        private Statement ParseExpressionStatement()
        {
            int start = Current.Span.Start;
            Expression expr = ParseExpression();
            if (expr is ErrorExpression)
            {
                // Couldn't start an expression here; let ParseStatementInto skip the token
                return new ErrorStatement(expr.Span);
            }
            ConsumeSemicolon();
            return new ExpressionStatement(SpanFrom(start), expr);
        }

        private VariableKind ReadVariableKind()
        {
            Token t = Advance();
            return t.Kind switch
            {
                TokenKind.VarKeyword => VariableKind.Var,
                TokenKind.ConstKeyword => VariableKind.Const,
                _ => VariableKind.Let
            };
        }

        private Statement ParseVariableStatement()
        {
            VariableDeclaration decl = ParseVariableDeclaration(inForInit: false);
            ConsumeSemicolon();
            return decl with { Span = SpanFrom(decl.Span.Start) };
        }

        private VariableDeclaration ParseVariableDeclaration(bool inForInit)
        {
            int start = Current.Span.Start;
            VariableKind kind = ReadVariableKind();
            var declarators = new List<VariableDeclarator>();

            do
            {
                int declStart = Current.Span.Start;
                if (At(TokenKind.OpenBracket) || At(TokenKind.OpenBrace))
                {
                    _diagnostics.Error(DiagnosticCodes.IllegalStatement, "Destructuring declarations are not supported yet.", Current.Span);
                    SkipBalanced();
                    declarators.Add(new VariableDeclarator(SpanFrom(declStart), new Identifier(SpanFrom(declStart), "<error>"), null));
                    if (TryConsume(TokenKind.Equals)) ParseAssignment();
                    continue;
                }

                Identifier id = ParseBindingIdentifier();
                Expression? init = null;
                if (TryConsume(TokenKind.Equals))
                {
                    init = ParseAssignment();
                }
                else if (kind == VariableKind.Const && !(inForInit && (At(TokenKind.InKeyword) || AtContextual("of"))))
                {
                    _diagnostics.Error(DiagnosticCodes.MissingInitializer, "'const' declarations must be initialized.", id.Span);
                }
                declarators.Add(new VariableDeclarator(SpanFrom(declStart), id, init));
            }
            while (TryConsume(TokenKind.Comma));

            return new VariableDeclaration(SpanFrom(start), kind, declarators);
        }

        // Skips a bracketed region ([...] or {...}) including nested brackets.
        private void SkipBalanced()
        {
            int depth = 0;
            do
            {
                TokenKind k = Advance().Kind;
                if (k == TokenKind.OpenBrace || k == TokenKind.OpenBracket || k == TokenKind.OpenParen) depth++;
                else if (k == TokenKind.CloseBrace || k == TokenKind.CloseBracket || k == TokenKind.CloseParen) depth--;
            }
            while (depth > 0 && !AtEnd);
        }

        private Identifier ParseBindingIdentifier()
        {
            if (At(TokenKind.Identifier))
            {
                Token t = Advance();
                return new Identifier(t.Span, (string)t.Value!);
            }
            _diagnostics.Error(DiagnosticCodes.ExpectedIdentifier, $"Identifier expected but found {Describe(Current)}.", Current.Span);
            return new Identifier(new TextSpan(Current.Span.Start, 0), "<error>");
        }

        private Statement ParseFunctionDeclaration()
        {
            int start = Advance().Span.Start; // function
            if (At(TokenKind.Star))
            {
                _diagnostics.Error(DiagnosticCodes.IllegalStatement, "Generator functions are not supported yet.", Current.Span);
                Advance();
            }
            Identifier name = ParseBindingIdentifier();
            (List<Parameter> parameters, BlockStatement body) = ParseFunctionRest();
            return new FunctionDeclaration(SpanFrom(start), name, parameters, body);
        }

        // Parses "(params) { body }" with fresh loop/label context.
        private (List<Parameter>, BlockStatement) ParseFunctionRest()
        {
            List<Parameter> parameters = ParseParameterList();
            BlockStatement body = ParseFunctionBody();
            return (parameters, body);
        }

        private BlockStatement ParseFunctionBody()
        {
            bool savedNoIn = _noIn;
            int savedLoop = _loopDepth, savedBreakable = _breakableDepth;
            var savedLabels = new List<string>(_labels);
            _noIn = false;
            _loopDepth = 0;
            _breakableDepth = 0;
            _labels.Clear();
            _functionDepth++;
            try
            {
                return ParseBlock();
            }
            finally
            {
                _functionDepth--;
                _noIn = savedNoIn;
                _loopDepth = savedLoop;
                _breakableDepth = savedBreakable;
                _labels.Clear();
                _labels.AddRange(savedLabels);
            }
        }

        private List<Parameter> ParseParameterList()
        {
            var parameters = new List<Parameter>();
            Expect(TokenKind.OpenParen, "(");
            bool savedNoIn = _noIn;
            _noIn = false;
            while (!At(TokenKind.CloseParen) && !AtEnd)
            {
                int start = Current.Span.Start;
                bool isRest = TryConsume(TokenKind.DotDotDot);
                if (!At(TokenKind.Identifier))
                {
                    _diagnostics.Error(DiagnosticCodes.ExpectedIdentifier, $"Parameter name expected but found {Describe(Current)}.", Current.Span);
                    if (At(TokenKind.OpenBracket) || At(TokenKind.OpenBrace)) SkipBalanced();
                    else if (!At(TokenKind.Comma)) Advance();
                    if (!TryConsume(TokenKind.Comma)) break;
                    continue;
                }
                Identifier name = ParseBindingIdentifier();
                Expression? defaultValue = null;
                if (TryConsume(TokenKind.Equals)) defaultValue = ParseAssignment();
                parameters.Add(new Parameter(SpanFrom(start), name, defaultValue, isRest));
                if (isRest && At(TokenKind.Comma))
                {
                    _diagnostics.Error(DiagnosticCodes.UnexpectedToken, "A rest parameter must be last.", Current.Span);
                }
                if (!TryConsume(TokenKind.Comma)) break;
            }
            _noIn = savedNoIn;
            Expect(TokenKind.CloseParen, ")");
            return parameters;
        }

        private Statement ParseIf()
        {
            int start = Advance().Span.Start;
            Expression test = ParseParenthesizedCondition();
            Statement consequent = ParseStatement();
            Statement? alternate = null;
            if (TryConsume(TokenKind.ElseKeyword)) alternate = ParseStatement();
            return new IfStatement(SpanFrom(start), test, consequent, alternate);
        }

        private Expression ParseParenthesizedCondition()
        {
            Expect(TokenKind.OpenParen, "(");
            Expression test = WithIn(ParseExpression);
            Expect(TokenKind.CloseParen, ")");
            return test;
        }

        private Statement ParseLoopBody()
        {
            _loopDepth++;
            _breakableDepth++;
            try
            {
                return ParseStatement();
            }
            finally
            {
                _loopDepth--;
                _breakableDepth--;
            }
        }

        private Statement ParseWhile()
        {
            int start = Advance().Span.Start;
            Expression test = ParseParenthesizedCondition();
            Statement body = ParseLoopBody();
            return new WhileStatement(SpanFrom(start), test, body);
        }

        private Statement ParseDoWhile()
        {
            int start = Advance().Span.Start;
            Statement body = ParseLoopBody();
            Expect(TokenKind.WhileKeyword, "while");
            Expression test = ParseParenthesizedCondition();
            // ASI special case: a ";" after do-while is always optional
            TryConsume(TokenKind.Semicolon);
            return new DoWhileStatement(SpanFrom(start), body, test);
        }

        private Statement ParseFor()
        {
            int start = Advance().Span.Start;
            Expect(TokenKind.OpenParen, "(");

            Node? init = null;
            if (!At(TokenKind.Semicolon))
            {
                bool savedNoIn = _noIn;
                _noIn = true;
                try
                {
                    bool isLet = AtContextual("let") && (PeekToken().Kind == TokenKind.Identifier || PeekToken().Kind == TokenKind.OpenBracket || PeekToken().Kind == TokenKind.OpenBrace);
                    if (At(TokenKind.VarKeyword) || At(TokenKind.ConstKeyword) || isLet)
                    {
                        init = ParseVariableDeclaration(inForInit: true);
                    }
                    else
                    {
                        init = ParseExpression();
                    }
                }
                finally
                {
                    _noIn = savedNoIn;
                }
            }

            if (init != null && (At(TokenKind.InKeyword) || AtContextual("of")))
            {
                bool isOf = !At(TokenKind.InKeyword);
                ValidateForInLeft(init, isOf ? "for-of" : "for-in");
                Advance();
                Expression right = isOf ? WithIn(ParseAssignment) : WithIn(ParseExpression);
                Expect(TokenKind.CloseParen, ")");
                Statement loopBody = ParseLoopBody();
                return isOf
                    ? new ForOfStatement(SpanFrom(start), init, right, loopBody)
                    : new ForInStatement(SpanFrom(start), init, right, loopBody);
            }

            Expect(TokenKind.Semicolon, ";");
            Expression? test = At(TokenKind.Semicolon) ? null : WithIn(ParseExpression);
            Expect(TokenKind.Semicolon, ";");
            Expression? update = At(TokenKind.CloseParen) ? null : WithIn(ParseExpression);
            Expect(TokenKind.CloseParen, ")");
            Statement body = ParseLoopBody();
            return new ForStatement(SpanFrom(start), init, test, update, body);
        }

        private void ValidateForInLeft(Node left, string loopName)
        {
            if (left is VariableDeclaration decl)
            {
                if (decl.Declarations.Count != 1)
                {
                    _diagnostics.Error(DiagnosticCodes.IllegalStatement, $"Only one variable can be declared in a {loopName} loop.", decl.Span);
                }
                else if (decl.Declarations[0].Init != null && (decl.Kind != VariableKind.Var || loopName == "for-of"))
                {
                    _diagnostics.Error(DiagnosticCodes.IllegalStatement, $"A {loopName} loop variable cannot have an initializer.", decl.Declarations[0].Span);
                }
            }
            else if (left is Expression expr && !IsValidAssignmentTarget(expr))
            {
                _diagnostics.Error(DiagnosticCodes.InvalidAssignmentTarget, $"Invalid left-hand side in {loopName} loop.", expr.Span);
            }
        }

        private Statement ParseReturn()
        {
            Token keyword = Advance();
            if (_functionDepth == 0)
            {
                _diagnostics.Error(DiagnosticCodes.IllegalStatement, "'return' is only valid inside a function.", keyword.Span);
            }
            Expression? argument = null;
            // Restricted production: a line break after "return" ends the statement
            if (!At(TokenKind.Semicolon) && !At(TokenKind.CloseBrace) && !AtEnd && !Current.NewlineBefore)
            {
                argument = ParseExpression();
            }
            ConsumeSemicolon();
            return new ReturnStatement(SpanFrom(keyword.Span.Start), argument);
        }

        private Statement ParseBreakOrContinue(bool isBreak)
        {
            Token keyword = Advance();
            Identifier? label = null;
            if (At(TokenKind.Identifier) && !Current.NewlineBefore)
            {
                Token t = Advance();
                label = new Identifier(t.Span, (string)t.Value!);
                if (!_labels.Contains(label.Name))
                {
                    _diagnostics.Error(DiagnosticCodes.IllegalStatement, $"Undefined label '{label.Name}'.", label.Span);
                }
            }
            else if (isBreak && _breakableDepth == 0)
            {
                _diagnostics.Error(DiagnosticCodes.IllegalStatement, "'break' is only valid inside a loop or switch.", keyword.Span);
            }

            if (!isBreak && _loopDepth == 0)
            {
                _diagnostics.Error(DiagnosticCodes.IllegalStatement, "'continue' is only valid inside a loop.", keyword.Span);
            }

            ConsumeSemicolon();
            TextSpan span = SpanFrom(keyword.Span.Start);
            return isBreak ? new BreakStatement(span, label) : new ContinueStatement(span, label);
        }

        private Statement ParseThrow()
        {
            Token keyword = Advance();
            Expression argument;
            if (Current.NewlineBefore)
            {
                _diagnostics.Error(DiagnosticCodes.ExpectedExpression, "A line break is not allowed after 'throw'.", keyword.Span);
                argument = new ErrorExpression(new TextSpan(keyword.Span.End, 0));
            }
            else
            {
                argument = ParseExpression();
            }
            ConsumeSemicolon();
            return new ThrowStatement(SpanFrom(keyword.Span.Start), argument);
        }

        private Statement ParseTry()
        {
            int start = Advance().Span.Start;
            BlockStatement block = ParseBlock();
            CatchClause? handler = null;
            BlockStatement? finalizer = null;

            if (At(TokenKind.CatchKeyword))
            {
                int catchStart = Advance().Span.Start;
                Identifier? param = null;
                if (TryConsume(TokenKind.OpenParen))
                {
                    if (At(TokenKind.OpenBracket) || At(TokenKind.OpenBrace))
                    {
                        _diagnostics.Error(DiagnosticCodes.IllegalStatement, "Destructuring in catch is not supported yet.", Current.Span);
                        SkipBalanced();
                    }
                    else
                    {
                        param = ParseBindingIdentifier();
                    }
                    Expect(TokenKind.CloseParen, ")");
                }
                BlockStatement catchBody = ParseBlock();
                handler = new CatchClause(SpanFrom(catchStart), param, catchBody);
            }

            if (TryConsume(TokenKind.FinallyKeyword))
            {
                finalizer = ParseBlock();
            }

            if (handler == null && finalizer == null)
            {
                _diagnostics.Error(DiagnosticCodes.ExpectedToken, "'catch' or 'finally' expected.", Current.Span);
            }

            return new TryStatement(SpanFrom(start), block, handler, finalizer);
        }

        private Statement ParseSwitch()
        {
            int start = Advance().Span.Start;
            Expression discriminant = ParseParenthesizedCondition();
            Expect(TokenKind.OpenBrace, "{");
            var cases = new List<SwitchCase>();
            bool sawDefault = false;

            _breakableDepth++;
            try
            {
                while (!At(TokenKind.CloseBrace) && !AtEnd)
                {
                    int caseStart = Current.Span.Start;
                    Expression? test = null;
                    if (TryConsume(TokenKind.CaseKeyword))
                    {
                        test = WithIn(ParseExpression);
                    }
                    else if (At(TokenKind.DefaultKeyword))
                    {
                        Token d = Advance();
                        if (sawDefault)
                        {
                            _diagnostics.Error(DiagnosticCodes.DuplicateDefault, "A switch can only have one 'default' clause.", d.Span);
                        }
                        sawDefault = true;
                    }
                    else
                    {
                        Token bad = Advance();
                        _diagnostics.Error(DiagnosticCodes.ExpectedToken, $"'case' or 'default' expected but found {Describe(bad)}.", bad.Span);
                        continue;
                    }
                    Expect(TokenKind.Colon, ":");

                    var consequent = new List<Statement>();
                    while (!At(TokenKind.CaseKeyword) && !At(TokenKind.DefaultKeyword) && !At(TokenKind.CloseBrace) && !AtEnd)
                    {
                        ParseStatementInto(consequent);
                    }
                    cases.Add(new SwitchCase(SpanFrom(caseStart), test, consequent));
                }
            }
            finally
            {
                _breakableDepth--;
            }

            Expect(TokenKind.CloseBrace, "}");
            return new SwitchStatement(SpanFrom(start), discriminant, cases);
        }

        private Statement ParseWith()
        {
            int start = Advance().Span.Start;
            Expression obj = ParseParenthesizedCondition();
            Statement body = ParseStatement();
            return new WithStatement(SpanFrom(start), obj, body);
        }

        private Statement ParseLabeled()
        {
            Token t = Advance();
            var label = new Identifier(t.Span, (string)t.Value!);
            Advance(); // colon
            _labels.Add(label.Name);
            try
            {
                Statement body = ParseStatement();
                return new LabeledStatement(SpanFrom(t.Span.Start), label, body);
            }
            finally
            {
                _labels.RemoveAt(_labels.Count - 1);
            }
        }

        // ================================================================== expressions

        // Runs a sub-parse with "in" allowed again (inside brackets, parens, function bodies...).
        private T WithIn<T>(Func<T> parse)
        {
            bool saved = _noIn;
            _noIn = false;
            try
            {
                return parse();
            }
            finally
            {
                _noIn = saved;
            }
        }

        private Expression ParseExpression()
        {
            int start = Current.Span.Start;
            Expression first = ParseAssignment();
            if (!At(TokenKind.Comma)) return first;

            var list = new List<Expression> { first };
            while (TryConsume(TokenKind.Comma))
            {
                list.Add(ParseAssignment());
            }
            return new SequenceExpression(SpanFrom(start), list);
        }

        private Expression ParseAssignment()
        {
            EnterRecursion();
            try
            {
                return ParseAssignmentCore();
            }
            finally
            {
                ExitRecursion();
            }
        }

        private Expression ParseAssignmentCore()
        {
            if (IsArrowFunctionStart()) return ParseArrowFunction();

            int start = Current.Span.Start;
            Expression left = ParseConditional();

            if (TokenFacts.IsAssignmentOperator(Kind))
            {
                Token opToken = Advance();
                if (!IsValidAssignmentTarget(left))
                {
                    string message = left is ArrayExpression || left is ObjectExpression
                        ? "Destructuring assignment is not supported yet."
                        : "Invalid left-hand side in assignment.";
                    _diagnostics.Error(DiagnosticCodes.InvalidAssignmentTarget, message, left.Span);
                }
                Expression right = ParseAssignment();
                return new AssignmentExpression(SpanFrom(start), ToAssignmentOperator(opToken.Kind), left, right);
            }

            return left;
        }

        private static bool IsValidAssignmentTarget(Expression expr) =>
            expr is Identifier || (expr is MemberExpression m && !m.Optional) || expr is ErrorExpression;

        private static AssignmentOperator ToAssignmentOperator(TokenKind kind) => kind switch
        {
            TokenKind.Equals => AssignmentOperator.Assign,
            TokenKind.PlusEquals => AssignmentOperator.AddAssign,
            TokenKind.MinusEquals => AssignmentOperator.SubtractAssign,
            TokenKind.StarEquals => AssignmentOperator.MultiplyAssign,
            TokenKind.SlashEquals => AssignmentOperator.DivideAssign,
            TokenKind.PercentEquals => AssignmentOperator.ModuloAssign,
            TokenKind.StarStarEquals => AssignmentOperator.ExponentAssign,
            TokenKind.LessLessEquals => AssignmentOperator.LeftShiftAssign,
            TokenKind.GreaterGreaterEquals => AssignmentOperator.RightShiftAssign,
            TokenKind.GreaterGreaterGreaterEquals => AssignmentOperator.UnsignedRightShiftAssign,
            TokenKind.AmpersandEquals => AssignmentOperator.BitwiseAndAssign,
            TokenKind.BarEquals => AssignmentOperator.BitwiseOrAssign,
            TokenKind.CaretEquals => AssignmentOperator.BitwiseXorAssign,
            TokenKind.AmpersandAmpersandEquals => AssignmentOperator.LogicalAndAssign,
            TokenKind.BarBarEquals => AssignmentOperator.LogicalOrAssign,
            _ => AssignmentOperator.NullishAssign
        };

        // ---------------------------------------------------------------- arrow functions

        // "x =>" or "( ... ) =>": for the parenthesised form, find the matching ")" and look at the token after it.
        private bool IsArrowFunctionStart()
        {
            if (At(TokenKind.Identifier))
            {
                Token next = PeekToken();
                return next.Kind == TokenKind.Arrow && !next.NewlineBefore;
            }
            if (!At(TokenKind.OpenParen)) return false;
            int close = _matchingClose[_pos];
            if (close < 0) return false;
            Token after = _tokens[Math.Min(close + 1, _tokens.Count - 1)];
            return after.Kind == TokenKind.Arrow && !after.NewlineBefore;
        }

        // For each opening bracket token, the index of its matching closer (-1 if unbalanced). Computed once in
        // O(n) so arrow detection stays cheap even in heavily nested minified code.
        private static int[] ComputeMatchingClosers(List<Token> tokens)
        {
            var result = new int[tokens.Count];
            Array.Fill(result, -1);
            var stack = new Stack<int>();
            for (int i = 0; i < tokens.Count; i++)
            {
                switch (tokens[i].Kind)
                {
                    case TokenKind.OpenParen:
                    case TokenKind.OpenBracket:
                    case TokenKind.OpenBrace:
                    case TokenKind.TemplateHead:
                        stack.Push(i);
                        break;
                    case TokenKind.CloseParen:
                    case TokenKind.CloseBracket:
                    case TokenKind.CloseBrace:
                    case TokenKind.TemplateTail:
                        if (stack.Count > 0) result[stack.Pop()] = i;
                        break;
                }
            }
            return result;
        }

        private Expression ParseArrowFunction()
        {
            int start = Current.Span.Start;
            List<Parameter> parameters;
            if (At(TokenKind.Identifier))
            {
                Identifier id = ParseBindingIdentifier();
                parameters = new List<Parameter> { new Parameter(id.Span, id, null, false) };
            }
            else
            {
                parameters = ParseParameterList();
            }
            Expect(TokenKind.Arrow, "=>");

            Node body;
            if (At(TokenKind.OpenBrace))
            {
                body = ParseFunctionBody();
            }
            else
            {
                // Concise body: "in" is allowed again unless we're inside a for-init, matching the spec's [In] flag
                _functionDepth++;
                try
                {
                    body = ParseAssignment();
                }
                finally
                {
                    _functionDepth--;
                }
            }
            return new ArrowFunctionExpression(SpanFrom(start), parameters, body);
        }

        // ---------------------------------------------------------------- conditional and binary

        private Expression ParseConditional()
        {
            int start = Current.Span.Start;
            Expression test = ParseBinary(0);
            if (!TryConsume(TokenKind.Question)) return test;

            Expression consequent = WithIn(ParseAssignment);
            Expect(TokenKind.Colon, ":");
            Expression alternate = ParseAssignment();
            return new ConditionalExpression(SpanFrom(start), test, consequent, alternate);
        }

        // Binary operator precedence; higher binds tighter. Returns 0 for tokens that aren't binary operators.
        private int GetBinaryPrecedence(TokenKind kind)
        {
            switch (kind)
            {
                case TokenKind.QuestionQuestion: return 1;
                case TokenKind.BarBar: return 2;
                case TokenKind.AmpersandAmpersand: return 3;
                case TokenKind.Bar: return 4;
                case TokenKind.Caret: return 5;
                case TokenKind.Ampersand: return 6;
                case TokenKind.EqualsEquals:
                case TokenKind.BangEquals:
                case TokenKind.EqualsEqualsEquals:
                case TokenKind.BangEqualsEquals:
                    return 7;
                case TokenKind.Less:
                case TokenKind.Greater:
                case TokenKind.LessEquals:
                case TokenKind.GreaterEquals:
                case TokenKind.InstanceofKeyword:
                    return 8;
                case TokenKind.InKeyword:
                    return _noIn ? 0 : 8;
                case TokenKind.LessLess:
                case TokenKind.GreaterGreater:
                case TokenKind.GreaterGreaterGreater:
                    return 9;
                case TokenKind.Plus:
                case TokenKind.Minus:
                    return 10;
                case TokenKind.Star:
                case TokenKind.Slash:
                case TokenKind.Percent:
                    return 11;
                case TokenKind.StarStar:
                    return 12;
                default:
                    return 0;
            }
        }

        // Precedence climbing. "**" is right-associative; everything else is left-associative.
        private Expression ParseBinary(int minPrecedence)
        {
            int start = Current.Span.Start;
            Expression left = ParseUnary();

            while (true)
            {
                int precedence = GetBinaryPrecedence(Kind);
                if (precedence == 0 || precedence <= minPrecedence) break;

                Token op = Advance();
                Expression right = op.Kind == TokenKind.StarStar ? ParseBinary(precedence - 1) : ParseBinary(precedence);
                left = MakeBinary(SpanFrom(start), op.Kind, left, right);
            }
            return left;
        }

        private static Expression MakeBinary(TextSpan span, TokenKind op, Expression left, Expression right)
        {
            switch (op)
            {
                case TokenKind.AmpersandAmpersand: return new LogicalExpression(span, LogicalOperator.And, left, right);
                case TokenKind.BarBar: return new LogicalExpression(span, LogicalOperator.Or, left, right);
                case TokenKind.QuestionQuestion: return new LogicalExpression(span, LogicalOperator.NullishCoalescing, left, right);
            }

            BinaryOperator binary = op switch
            {
                TokenKind.Plus => BinaryOperator.Add,
                TokenKind.Minus => BinaryOperator.Subtract,
                TokenKind.Star => BinaryOperator.Multiply,
                TokenKind.Slash => BinaryOperator.Divide,
                TokenKind.Percent => BinaryOperator.Modulo,
                TokenKind.StarStar => BinaryOperator.Exponent,
                TokenKind.LessLess => BinaryOperator.LeftShift,
                TokenKind.GreaterGreater => BinaryOperator.RightShift,
                TokenKind.GreaterGreaterGreater => BinaryOperator.UnsignedRightShift,
                TokenKind.Ampersand => BinaryOperator.BitwiseAnd,
                TokenKind.Bar => BinaryOperator.BitwiseOr,
                TokenKind.Caret => BinaryOperator.BitwiseXor,
                TokenKind.EqualsEquals => BinaryOperator.Equal,
                TokenKind.BangEquals => BinaryOperator.NotEqual,
                TokenKind.EqualsEqualsEquals => BinaryOperator.StrictEqual,
                TokenKind.BangEqualsEquals => BinaryOperator.StrictNotEqual,
                TokenKind.Less => BinaryOperator.LessThan,
                TokenKind.Greater => BinaryOperator.GreaterThan,
                TokenKind.LessEquals => BinaryOperator.LessThanOrEqual,
                TokenKind.GreaterEquals => BinaryOperator.GreaterThanOrEqual,
                TokenKind.InKeyword => BinaryOperator.In,
                _ => BinaryOperator.Instanceof
            };
            return new BinaryExpression(span, binary, left, right);
        }

        // ---------------------------------------------------------------- unary and postfix

        private Expression ParseUnary()
        {
            EnterRecursion();
            try
            {
                return ParseUnaryCore();
            }
            finally
            {
                ExitRecursion();
            }
        }

        private Expression ParseUnaryCore()
        {
            int start = Current.Span.Start;
            UnaryOperator? op = Kind switch
            {
                TokenKind.Minus => UnaryOperator.Minus,
                TokenKind.Plus => UnaryOperator.Plus,
                TokenKind.Bang => UnaryOperator.LogicalNot,
                TokenKind.Tilde => UnaryOperator.BitwiseNot,
                TokenKind.TypeofKeyword => UnaryOperator.Typeof,
                TokenKind.VoidKeyword => UnaryOperator.Void,
                TokenKind.DeleteKeyword => UnaryOperator.Delete,
                _ => null
            };

            if (op.HasValue)
            {
                Advance();
                Expression argument = ParseUnary();
                return new UnaryExpression(SpanFrom(start), op.Value, argument);
            }

            if (At(TokenKind.PlusPlus) || At(TokenKind.MinusMinus))
            {
                Token t = Advance();
                Expression argument = ParseUnary();
                if (!IsValidAssignmentTarget(argument))
                {
                    _diagnostics.Error(DiagnosticCodes.InvalidAssignmentTarget, "Invalid operand for prefix increment/decrement.", argument.Span);
                }
                return new UpdateExpression(SpanFrom(start), t.Kind == TokenKind.PlusPlus ? UpdateOperator.Increment : UpdateOperator.Decrement, true, argument);
            }

            Expression expr = ParseLeftHandSide();

            // Restricted production: "a\n++b" is "a; ++b", not "a++; b"
            if ((At(TokenKind.PlusPlus) || At(TokenKind.MinusMinus)) && !Current.NewlineBefore)
            {
                Token t = Advance();
                if (!IsValidAssignmentTarget(expr))
                {
                    _diagnostics.Error(DiagnosticCodes.InvalidAssignmentTarget, "Invalid operand for postfix increment/decrement.", expr.Span);
                }
                return new UpdateExpression(SpanFrom(start), t.Kind == TokenKind.PlusPlus ? UpdateOperator.Increment : UpdateOperator.Decrement, false, expr);
            }

            return expr;
        }

        // ---------------------------------------------------------------- calls, members, new

        private Expression ParseLeftHandSide()
        {
            int start = Current.Span.Start;
            Expression expr = At(TokenKind.NewKeyword) ? ParseNew() : ParsePrimary();
            return ParseCallTail(start, expr, allowCalls: true);
        }

        private Expression ParseNew()
        {
            int start = Advance().Span.Start; // new
            if (At(TokenKind.Dot))
            {
                // new.target
                Advance();
                Token name = Advance();
                if (name.Text != "target")
                {
                    _diagnostics.Error(DiagnosticCodes.UnexpectedToken, "Only 'new.target' is valid here.", name.Span);
                }
                return new MemberExpression(SpanFrom(start), new Identifier(TextSpan.FromBounds(start, start + 3), "new"), new Identifier(name.Span, "target"), false, false);
            }

            int calleeStart = Current.Span.Start;
            Expression callee = At(TokenKind.NewKeyword) ? ParseNew() : ParsePrimary();
            // The callee of "new" takes member accesses but not calls: "new a.b.C()" calls C, not a.b
            callee = ParseCallTail(calleeStart, callee, allowCalls: false);

            List<Expression> args = At(TokenKind.OpenParen) ? ParseArguments() : new List<Expression>();
            return new NewExpression(SpanFrom(start), callee, args);
        }

        private Expression ParseCallTail(int start, Expression expr, bool allowCalls)
        {
            bool inOptionalChain = false;

            while (true)
            {
                switch (Kind)
                {
                    case TokenKind.Dot:
                    {
                        Advance();
                        Identifier name = ParsePropertyName();
                        expr = new MemberExpression(SpanFrom(start), expr, name, false, false);
                        continue;
                    }
                    case TokenKind.OpenBracket:
                    {
                        Advance();
                        Expression property = WithIn(ParseExpression);
                        Expect(TokenKind.CloseBracket, "]");
                        expr = new MemberExpression(SpanFrom(start), expr, property, true, false);
                        continue;
                    }
                    case TokenKind.QuestionDot when allowCalls:
                    {
                        Advance();
                        inOptionalChain = true;
                        if (At(TokenKind.OpenParen))
                        {
                            List<Expression> optArgs = ParseArguments();
                            expr = new CallExpression(SpanFrom(start), expr, optArgs, true);
                        }
                        else if (TryConsume(TokenKind.OpenBracket))
                        {
                            Expression property = WithIn(ParseExpression);
                            Expect(TokenKind.CloseBracket, "]");
                            expr = new MemberExpression(SpanFrom(start), expr, property, true, true);
                        }
                        else
                        {
                            Identifier name = ParsePropertyName();
                            expr = new MemberExpression(SpanFrom(start), expr, name, false, true);
                        }
                        continue;
                    }
                    case TokenKind.OpenParen when allowCalls:
                    {
                        List<Expression> args = ParseArguments();
                        expr = new CallExpression(SpanFrom(start), expr, args, false);
                        continue;
                    }
                    case TokenKind.NoSubstitutionTemplate:
                    case TokenKind.TemplateHead:
                    {
                        if (inOptionalChain)
                        {
                            _diagnostics.Error(DiagnosticCodes.UnexpectedToken, "Tagged templates cannot be used in an optional chain.", Current.Span);
                        }
                        TemplateLiteral quasi = ParseTemplateLiteral();
                        expr = new TaggedTemplateExpression(SpanFrom(start), expr, quasi);
                        continue;
                    }
                }
                break;
            }

            return inOptionalChain ? new ChainExpression(SpanFrom(start), expr) : expr;
        }

        // After "." any identifier name is allowed, including reserved words: obj.default, obj.class
        private Identifier ParsePropertyName()
        {
            if (TokenFacts.IsIdentifierName(Kind))
            {
                Token t = Advance();
                return new Identifier(t.Span, t.Value as string ?? t.Text);
            }
            _diagnostics.Error(DiagnosticCodes.ExpectedIdentifier, $"Property name expected but found {Describe(Current)}.", Current.Span);
            return new Identifier(new TextSpan(Current.Span.Start, 0), "<error>");
        }

        private List<Expression> ParseArguments()
        {
            Expect(TokenKind.OpenParen, "(");
            var args = new List<Expression>();
            bool savedNoIn = _noIn;
            _noIn = false;
            while (!At(TokenKind.CloseParen) && !AtEnd)
            {
                if (At(TokenKind.DotDotDot))
                {
                    int spreadStart = Advance().Span.Start;
                    Expression argument = ParseAssignment();
                    args.Add(new SpreadElement(SpanFrom(spreadStart), argument));
                }
                else
                {
                    Expression arg = ParseAssignment();
                    args.Add(arg);
                    if (arg is ErrorExpression) break;
                }
                if (!TryConsume(TokenKind.Comma)) break;
            }
            _noIn = savedNoIn;
            Expect(TokenKind.CloseParen, ")");
            return args;
        }

        // ---------------------------------------------------------------- primary

        private Expression ParsePrimary()
        {
            Token t = Current;
            switch (t.Kind)
            {
                case TokenKind.Identifier:
                    Advance();
                    return new Identifier(t.Span, (string)t.Value!);
                case TokenKind.NumberLiteral:
                    Advance();
                    return new NumberLiteral(t.Span, (double)t.Value!);
                case TokenKind.StringLiteral:
                    Advance();
                    return new StringLiteral(t.Span, (string)t.Value!);
                case TokenKind.TrueKeyword:
                    Advance();
                    return new BooleanLiteral(t.Span, true);
                case TokenKind.FalseKeyword:
                    Advance();
                    return new BooleanLiteral(t.Span, false);
                case TokenKind.NullKeyword:
                    Advance();
                    return new NullLiteral(t.Span);
                case TokenKind.ThisKeyword:
                    Advance();
                    return new ThisExpression(t.Span);
                case TokenKind.RegexLiteral:
                {
                    Advance();
                    var rv = (RegexValue)t.Value!;
                    return new RegexLiteral(t.Span, rv.Pattern, rv.Flags);
                }
                case TokenKind.NoSubstitutionTemplate:
                case TokenKind.TemplateHead:
                    return ParseTemplateLiteral();
                case TokenKind.OpenParen:
                {
                    int start = Advance().Span.Start;
                    Expression inner = WithIn(ParseExpression);
                    Expect(TokenKind.CloseParen, ")");
                    // Keep the parenthesised span so tools can highlight "(a + b)" as a whole
                    return inner is ErrorExpression ? inner : WithSpan(inner, SpanFrom(start));
                }
                case TokenKind.OpenBracket:
                    return ParseArrayLiteral();
                case TokenKind.OpenBrace:
                    return ParseObjectLiteral();
                case TokenKind.FunctionKeyword:
                    return ParseFunctionExpression();
                case TokenKind.SuperKeyword:
                    Advance();
                    _diagnostics.Error(DiagnosticCodes.UnexpectedToken, "'super' is not supported yet.", t.Span);
                    return new ErrorExpression(t.Span);
                case TokenKind.ClassKeyword:
                    ParseUnsupported("Class expressions are not supported yet.");
                    return new ErrorExpression(SpanFrom(t.Span.Start));
            }

            _diagnostics.Error(DiagnosticCodes.ExpectedExpression, $"Expression expected but found {Describe(t)}.", t.Span);
            return new ErrorExpression(new TextSpan(t.Span.Start, 0));
        }

        // Parenthesised expressions keep their inner node but widen the span; only simple cases are re-spanned so
        // operator nodes keep pointing at their operands.
        private static Expression WithSpan(Expression expr, TextSpan span) => expr switch
        {
            SequenceExpression s => s with { Span = span },
            _ => expr
        };

        private Expression ParseFunctionExpression()
        {
            int start = Advance().Span.Start; // function
            if (At(TokenKind.Star))
            {
                _diagnostics.Error(DiagnosticCodes.IllegalStatement, "Generator functions are not supported yet.", Current.Span);
                Advance();
            }
            Identifier? name = At(TokenKind.Identifier) ? ParseBindingIdentifier() : null;
            (List<Parameter> parameters, BlockStatement body) = ParseFunctionRest();
            return new FunctionExpression(SpanFrom(start), name, parameters, body);
        }

        private Expression ParseArrayLiteral()
        {
            int start = Advance().Span.Start; // [
            var elements = new List<Expression?>();
            bool savedNoIn = _noIn;
            _noIn = false;

            while (!At(TokenKind.CloseBracket) && !AtEnd)
            {
                if (At(TokenKind.Comma))
                {
                    Advance();
                    elements.Add(null); // hole
                    continue;
                }

                if (At(TokenKind.DotDotDot))
                {
                    int spreadStart = Advance().Span.Start;
                    Expression argument = ParseAssignment();
                    elements.Add(new SpreadElement(SpanFrom(spreadStart), argument));
                }
                else
                {
                    Expression element = ParseAssignment();
                    elements.Add(element);
                    if (element is ErrorExpression) break;
                }

                if (!At(TokenKind.CloseBracket)) Expect(TokenKind.Comma, ",");
            }

            _noIn = savedNoIn;
            Expect(TokenKind.CloseBracket, "]");
            return new ArrayExpression(SpanFrom(start), elements);
        }

        private Expression ParseObjectLiteral()
        {
            int start = Advance().Span.Start; // {
            var properties = new List<Node>();
            bool savedNoIn = _noIn;
            _noIn = false;

            while (!At(TokenKind.CloseBrace) && !AtEnd)
            {
                int before = _pos;
                properties.Add(ParseObjectMember());
                if (_pos == before)
                {
                    // No progress: skip the bad token
                    Token bad = Advance();
                    _diagnostics.Error(DiagnosticCodes.UnexpectedToken, $"Unexpected {Describe(bad)} in object literal.", bad.Span);
                }
                if (!At(TokenKind.CloseBrace))
                {
                    if (!TryConsume(TokenKind.Comma))
                    {
                        ReportExpected(",");
                        // Recover: stop at a token that clearly can't continue this object
                        if (At(TokenKind.Semicolon) || At(TokenKind.CloseParen) || At(TokenKind.CloseBracket)) break;
                    }
                }
            }

            _noIn = savedNoIn;
            Expect(TokenKind.CloseBrace, "}");
            return new ObjectExpression(SpanFrom(start), properties);
        }

        private Node ParseObjectMember()
        {
            int start = Current.Span.Start;

            if (At(TokenKind.DotDotDot))
            {
                Advance();
                Expression argument = ParseAssignment();
                return new SpreadElement(SpanFrom(start), argument);
            }

            // get/set accessors: "get name() {}" -- but "get: 1", "get() {}" and "get," are ordinary properties
            if ((AtContextual("get") || AtContextual("set")) && IsPropertyKeyStart(PeekToken().Kind))
            {
                bool isGetter = Current.Text == "get";
                Advance();
                (Expression accessorKey, bool accessorComputed) = ParsePropertyKey();
                int fnStart = Current.Span.Start;
                (List<Parameter> parameters, BlockStatement body) = ParseFunctionRest();
                if (isGetter && parameters.Count != 0)
                {
                    _diagnostics.Error(DiagnosticCodes.UnexpectedToken, "A getter cannot have parameters.", TextSpan.FromBounds(fnStart, body.Span.Start));
                }
                else if (!isGetter && parameters.Count != 1)
                {
                    _diagnostics.Error(DiagnosticCodes.UnexpectedToken, "A setter must have exactly one parameter.", TextSpan.FromBounds(fnStart, body.Span.Start));
                }
                var fn = new FunctionExpression(SpanFrom(fnStart), null, parameters, body);
                return new Property(SpanFrom(start), isGetter ? PropertyKind.Get : PropertyKind.Set, accessorKey, fn, accessorComputed, false, false);
            }

            bool keyIsPlainIdentifier = At(TokenKind.Identifier);
            (Expression key, bool computed) = ParsePropertyKey();
            if (key is ErrorExpression) return new Property(SpanFrom(start), PropertyKind.Init, key, key, false, false, false);

            if (TryConsume(TokenKind.Colon))
            {
                Expression value = ParseAssignment();
                return new Property(SpanFrom(start), PropertyKind.Init, key, value, computed, false, false);
            }

            if (At(TokenKind.OpenParen))
            {
                // Method shorthand: name(args) { ... }
                int fnStart = Current.Span.Start;
                (List<Parameter> parameters, BlockStatement body) = ParseFunctionRest();
                var fn = new FunctionExpression(SpanFrom(fnStart), null, parameters, body);
                return new Property(SpanFrom(start), PropertyKind.Init, key, fn, computed, false, true);
            }

            if (keyIsPlainIdentifier && !computed && (At(TokenKind.Comma) || At(TokenKind.CloseBrace)))
            {
                // Shorthand: { x } means { x: x }
                var id = (Identifier)key;
                return new Property(SpanFrom(start), PropertyKind.Init, key, new Identifier(id.Span, id.Name), false, true, false);
            }

            ReportExpected(":");
            // Recover from a forgotten colon ("{ a 1 }") by parsing the value anyway when one plainly follows
            Expression recovered = IsExpressionStart(Kind) && !Current.NewlineBefore
                ? ParseAssignment()
                : new ErrorExpression(new TextSpan(Current.Span.Start, 0));
            return new Property(SpanFrom(start), PropertyKind.Init, key, recovered, computed, false, false);
        }

        private static bool IsExpressionStart(TokenKind kind)
        {
            switch (kind)
            {
                case TokenKind.Identifier:
                case TokenKind.NumberLiteral:
                case TokenKind.StringLiteral:
                case TokenKind.RegexLiteral:
                case TokenKind.NoSubstitutionTemplate:
                case TokenKind.TemplateHead:
                case TokenKind.ThisKeyword:
                case TokenKind.TrueKeyword:
                case TokenKind.FalseKeyword:
                case TokenKind.NullKeyword:
                case TokenKind.FunctionKeyword:
                case TokenKind.NewKeyword:
                case TokenKind.TypeofKeyword:
                case TokenKind.VoidKeyword:
                case TokenKind.DeleteKeyword:
                case TokenKind.OpenParen:
                case TokenKind.OpenBracket:
                case TokenKind.OpenBrace:
                case TokenKind.Plus:
                case TokenKind.Minus:
                case TokenKind.Bang:
                case TokenKind.Tilde:
                case TokenKind.PlusPlus:
                case TokenKind.MinusMinus:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsPropertyKeyStart(TokenKind kind) =>
            TokenFacts.IsIdentifierName(kind) || kind == TokenKind.StringLiteral || kind == TokenKind.NumberLiteral || kind == TokenKind.OpenBracket;

        // Returns the key expression and whether it was computed ([expr]).
        private (Expression, bool) ParsePropertyKey()
        {
            Token t = Current;
            if (TokenFacts.IsIdentifierName(t.Kind))
            {
                Advance();
                return (new Identifier(t.Span, t.Value as string ?? t.Text), false);
            }
            if (t.Kind == TokenKind.StringLiteral)
            {
                Advance();
                return (new StringLiteral(t.Span, (string)t.Value!), false);
            }
            if (t.Kind == TokenKind.NumberLiteral)
            {
                Advance();
                return (new NumberLiteral(t.Span, (double)t.Value!), false);
            }
            if (t.Kind == TokenKind.OpenBracket)
            {
                Advance();
                Expression key = ParseAssignment();
                Expect(TokenKind.CloseBracket, "]");
                return (key, true);
            }

            _diagnostics.Error(DiagnosticCodes.ExpectedIdentifier, $"Property name expected but found {Describe(t)}.", t.Span);
            return (new ErrorExpression(new TextSpan(t.Span.Start, 0)), false);
        }

        // ---------------------------------------------------------------- templates

        private TemplateLiteral ParseTemplateLiteral()
        {
            int start = Current.Span.Start;
            var quasis = new List<TemplateElement>();
            var expressions = new List<Expression>();

            Token head = Advance();
            quasis.Add(MakeTemplateElement(head));
            if (head.Kind == TokenKind.NoSubstitutionTemplate)
            {
                return new TemplateLiteral(SpanFrom(start), quasis, expressions);
            }

            while (true)
            {
                expressions.Add(WithIn(ParseExpression));
                if (At(TokenKind.TemplateMiddle))
                {
                    quasis.Add(MakeTemplateElement(Advance()));
                    continue;
                }
                if (At(TokenKind.TemplateTail))
                {
                    quasis.Add(MakeTemplateElement(Advance()));
                    break;
                }
                // Missing "}" inside the substitution: report and close the template here
                ReportExpected("}");
                quasis.Add(new TemplateElement(new TextSpan(Current.Span.Start, 0), string.Empty, string.Empty));
                break;
            }

            return new TemplateLiteral(SpanFrom(start), quasis, expressions);
        }

        // Raw text is the source between the delimiters: ` or } at the start, ` or ${ at the end.
        private static TemplateElement MakeTemplateElement(Token token)
        {
            string text = token.Text;
            int prefix = 1;
            int suffix = token.Kind switch
            {
                TokenKind.TemplateHead or TokenKind.TemplateMiddle => 2,
                _ => text.EndsWith('`') && text.Length >= 2 ? 1 : 0
            };
            string raw = text.Length >= prefix + suffix ? text.Substring(prefix, text.Length - prefix - suffix) : string.Empty;
            return new TemplateElement(token.Span, (string?)token.Value ?? string.Empty, raw.Replace("\r\n", "\n").Replace('\r', '\n'));
        }
    }
}
