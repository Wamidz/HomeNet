using System.Globalization;
using System.Text;
using HomeScript.Diagnostics;
using HomeScript.Text;

namespace HomeScript.Lexing
{
    public sealed class LexResult
    {
        public SourceText Source { get; }
        public IReadOnlyList<Token> Tokens { get; }
        public IReadOnlyList<Comment> Comments { get; }
        public IReadOnlyList<Diagnostic> Diagnostics { get; }

        public LexResult(SourceText source, IReadOnlyList<Token> tokens, IReadOnlyList<Comment> comments, IReadOnlyList<Diagnostic> diagnostics)
        {
            Source = source;
            Tokens = tokens;
            Comments = comments;
            Diagnostics = diagnostics;
        }
    }

    // Turns source text into tokens. Never throws on bad input: problems become diagnostics and lexing continues,
    // which is what an editor needs while the user is half-way through typing.
    //
    // Two parts of JavaScript lexing depend on context, and both are handled here without help from the parser:
    //  - "/" starts a regex or is division depending on the previous token (see RegexAllowed).
    //  - "}" either closes a block or resumes a template literal; a stack remembers which "{" or "${" it closes.
    public sealed class Lexer
    {
        private readonly SourceText _source;
        private readonly string _text;
        private readonly List<Token> _tokens = new List<Token>();
        private readonly List<Comment> _comments = new List<Comment>();
        private readonly DiagnosticBag _diagnostics = new DiagnosticBag();
        private readonly Stack<bool> _braceStack = new Stack<bool>(); // true = opened by "${" in a template

        private int _pos;
        private bool _newlineBefore;
        private Token? _lastSignificant;

        private Lexer(SourceText source)
        {
            _source = source;
            _text = source.Text;
        }

        public static LexResult Tokenize(SourceText source)
        {
            var lexer = new Lexer(source);
            lexer.Run();
            return new LexResult(source, lexer._tokens, lexer._comments, lexer._diagnostics.ToList());
        }

        public static LexResult Tokenize(string text) => Tokenize(new SourceText(text));

        private char Current => _pos < _text.Length ? _text[_pos] : '\0';
        private char Peek(int offset = 1) => _pos + offset < _text.Length ? _text[_pos + offset] : '\0';
        private bool AtEnd => _pos >= _text.Length;

        private void Run()
        {
            // Hashbang line ("#!/usr/bin/env node") is treated as a comment
            if (_text.StartsWith("#!", StringComparison.Ordinal))
            {
                int start = _pos;
                while (!AtEnd && !SourceText.IsLineTerminator(Current)) _pos++;
                _comments.Add(new Comment(CommentKind.Line, TextSpan.FromBounds(start, _pos), _text.Substring(start, _pos - start)));
            }

            while (true)
            {
                SkipTrivia();
                if (AtEnd)
                {
                    Emit(TokenKind.EndOfFile, _pos, null);
                    return;
                }
                LexToken();
            }
        }

        private void Emit(TokenKind kind, int start, object? value)
        {
            var token = new Token(kind, TextSpan.FromBounds(start, _pos), _text.Substring(start, _pos - start), value, _newlineBefore || _tokens.Count == 0);
            _tokens.Add(token);
            if (kind != TokenKind.BadToken) _lastSignificant = token;
            _newlineBefore = false;
        }

        // ---------------------------------------------------------------- trivia

        private void SkipTrivia()
        {
            while (!AtEnd)
            {
                char c = Current;
                if (SourceText.IsLineTerminator(c))
                {
                    _newlineBefore = true;
                    _pos++;
                }
                else if (IsWhitespace(c))
                {
                    _pos++;
                }
                else if (c == '/' && Peek() == '/')
                {
                    SkipLineComment(_pos);
                }
                else if (c == '/' && Peek() == '*')
                {
                    SkipBlockComment();
                }
                else if (c == '<' && Peek() == '!' && Peek(2) == '-' && Peek(3) == '-')
                {
                    // Annex B: "<!--" starts a single-line comment (old inline scripts wrapped in HTML comments)
                    SkipLineComment(_pos);
                }
                else if (c == '-' && Peek() == '-' && Peek(2) == '>' && (_newlineBefore || _tokens.Count == 0))
                {
                    // Annex B: "-->" at the start of a line is a single-line comment
                    SkipLineComment(_pos);
                }
                else
                {
                    return;
                }
            }
        }

        private void SkipLineComment(int start)
        {
            while (!AtEnd && !SourceText.IsLineTerminator(Current)) _pos++;
            _comments.Add(new Comment(CommentKind.Line, TextSpan.FromBounds(start, _pos), _text.Substring(start, _pos - start)));
        }

        private void SkipBlockComment()
        {
            int start = _pos;
            _pos += 2;
            while (true)
            {
                if (AtEnd)
                {
                    _diagnostics.Error(DiagnosticCodes.UnterminatedComment, "Unterminated block comment.", TextSpan.FromBounds(start, _pos));
                    break;
                }
                if (Current == '*' && Peek() == '/')
                {
                    _pos += 2;
                    break;
                }
                if (SourceText.IsLineTerminator(Current)) _newlineBefore = true;
                _pos++;
            }
            _comments.Add(new Comment(CommentKind.Block, TextSpan.FromBounds(start, _pos), _text.Substring(start, _pos - start)));
        }

        private static bool IsWhitespace(char c) =>
            c == ' ' || c == '\t' || c == '\v' || c == '\f' || c == '\u00A0' || c == '\uFEFF' ||
            (c > 127 && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator);

        // ---------------------------------------------------------------- tokens

        private void LexToken()
        {
            int start = _pos;
            char c = Current;

            if (IsIdentifierStart(c) || c == '\\' || char.IsHighSurrogate(c))
            {
                LexIdentifierOrKeyword();
                return;
            }

            if (IsDecimalDigit(c) || (c == '.' && IsDecimalDigit(Peek())))
            {
                LexNumber();
                return;
            }

            switch (c)
            {
                case '"':
                case '\'':
                    LexString(c);
                    return;
                case '`':
                    _pos++;
                    LexTemplatePart(start, isHead: true);
                    return;
                case '{':
                    _pos++;
                    _braceStack.Push(false);
                    Emit(TokenKind.OpenBrace, start, null);
                    return;
                case '}':
                    _pos++;
                    if (_braceStack.Count > 0 && _braceStack.Pop())
                    {
                        LexTemplatePart(start, isHead: false);
                    }
                    else
                    {
                        Emit(TokenKind.CloseBrace, start, null);
                    }
                    return;
                case '/':
                    if (RegexAllowed())
                    {
                        LexRegex();
                    }
                    else
                    {
                        EmitPunctuator(Match("/=") ? TokenKind.SlashEquals : Single(TokenKind.Slash), start);
                    }
                    return;
            }

            TokenKind? kind = LexPunctuator();
            if (kind.HasValue)
            {
                Emit(kind.Value, start, null);
                return;
            }

            _pos++;
            if (char.IsLowSurrogate(Current)) _pos++;
            _diagnostics.Error(DiagnosticCodes.UnexpectedCharacter, $"Unexpected character '{_text.Substring(start, _pos - start)}'.", TextSpan.FromBounds(start, _pos));
            Emit(TokenKind.BadToken, start, null);
        }

        private void EmitPunctuator(TokenKind kind, int start) => Emit(kind, start, null);

        private TokenKind Single(TokenKind kind)
        {
            _pos++;
            return kind;
        }

        private bool Match(string text)
        {
            if (_pos + text.Length <= _text.Length && string.CompareOrdinal(_text, _pos, text, 0, text.Length) == 0)
            {
                _pos += text.Length;
                return true;
            }
            return false;
        }

        // Longest match first within each leading character.
        private TokenKind? LexPunctuator()
        {
            switch (Current)
            {
                case '(': return Single(TokenKind.OpenParen);
                case ')': return Single(TokenKind.CloseParen);
                case '[': return Single(TokenKind.OpenBracket);
                case ']': return Single(TokenKind.CloseBracket);
                case ';': return Single(TokenKind.Semicolon);
                case ',': return Single(TokenKind.Comma);
                case ':': return Single(TokenKind.Colon);
                case '~': return Single(TokenKind.Tilde);
                case '.':
                    if (Match("...")) return TokenKind.DotDotDot;
                    return Single(TokenKind.Dot);
                case '<':
                    if (Match("<<=")) return TokenKind.LessLessEquals;
                    if (Match("<<")) return TokenKind.LessLess;
                    if (Match("<=")) return TokenKind.LessEquals;
                    return Single(TokenKind.Less);
                case '>':
                    if (Match(">>>=")) return TokenKind.GreaterGreaterGreaterEquals;
                    if (Match(">>>")) return TokenKind.GreaterGreaterGreater;
                    if (Match(">>=")) return TokenKind.GreaterGreaterEquals;
                    if (Match(">>")) return TokenKind.GreaterGreater;
                    if (Match(">=")) return TokenKind.GreaterEquals;
                    return Single(TokenKind.Greater);
                case '=':
                    if (Match("===")) return TokenKind.EqualsEqualsEquals;
                    if (Match("==")) return TokenKind.EqualsEquals;
                    if (Match("=>")) return TokenKind.Arrow;
                    return Single(TokenKind.Equals);
                case '!':
                    if (Match("!==")) return TokenKind.BangEqualsEquals;
                    if (Match("!=")) return TokenKind.BangEquals;
                    return Single(TokenKind.Bang);
                case '+':
                    if (Match("++")) return TokenKind.PlusPlus;
                    if (Match("+=")) return TokenKind.PlusEquals;
                    return Single(TokenKind.Plus);
                case '-':
                    if (Match("--")) return TokenKind.MinusMinus;
                    if (Match("-=")) return TokenKind.MinusEquals;
                    return Single(TokenKind.Minus);
                case '*':
                    if (Match("**=")) return TokenKind.StarStarEquals;
                    if (Match("**")) return TokenKind.StarStar;
                    if (Match("*=")) return TokenKind.StarEquals;
                    return Single(TokenKind.Star);
                case '%':
                    if (Match("%=")) return TokenKind.PercentEquals;
                    return Single(TokenKind.Percent);
                case '&':
                    if (Match("&&=")) return TokenKind.AmpersandAmpersandEquals;
                    if (Match("&&")) return TokenKind.AmpersandAmpersand;
                    if (Match("&=")) return TokenKind.AmpersandEquals;
                    return Single(TokenKind.Ampersand);
                case '|':
                    if (Match("||=")) return TokenKind.BarBarEquals;
                    if (Match("||")) return TokenKind.BarBar;
                    if (Match("|=")) return TokenKind.BarEquals;
                    return Single(TokenKind.Bar);
                case '^':
                    if (Match("^=")) return TokenKind.CaretEquals;
                    return Single(TokenKind.Caret);
                case '?':
                    if (Match("??=")) return TokenKind.QuestionQuestionEquals;
                    if (Match("??")) return TokenKind.QuestionQuestion;
                    // "a?.5:b" is a conditional with .5, not optional chaining
                    if (Peek() == '.' && !IsDecimalDigit(Peek(2)))
                    {
                        _pos += 2;
                        return TokenKind.QuestionDot;
                    }
                    return Single(TokenKind.Question);
                default:
                    return null;
            }
        }

        // A "/" begins a regex unless the previous token ends an expression (then it's division).
        private bool RegexAllowed()
        {
            if (_lastSignificant == null) return true;
            switch (_lastSignificant.Kind)
            {
                case TokenKind.Identifier:
                case TokenKind.NumberLiteral:
                case TokenKind.StringLiteral:
                case TokenKind.RegexLiteral:
                case TokenKind.NoSubstitutionTemplate:
                case TokenKind.TemplateTail:
                case TokenKind.CloseParen:
                case TokenKind.CloseBracket:
                case TokenKind.ThisKeyword:
                case TokenKind.SuperKeyword:
                case TokenKind.TrueKeyword:
                case TokenKind.FalseKeyword:
                case TokenKind.NullKeyword:
                case TokenKind.PlusPlus:
                case TokenKind.MinusMinus:
                    return false;
                default:
                    // Remaining keywords (return, typeof, ...) and punctuators, including "}", allow a regex.
                    return true;
            }
        }

        // ---------------------------------------------------------------- identifiers

        private static bool IsIdentifierStart(char c) =>
            (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '$' || c == '_' ||
            (c > 127 && IsUnicodeIdStart(c));

        private static bool IsIdentifierPart(char c) =>
            IsIdentifierStart(c) || IsDecimalDigit(c) || c == '\u200C' || c == '\u200D' ||
            (c > 127 && IsUnicodeIdContinue(c));

        private static bool IsUnicodeIdStart(char c)
        {
            switch (CharUnicodeInfo.GetUnicodeCategory(c))
            {
                case UnicodeCategory.UppercaseLetter:
                case UnicodeCategory.LowercaseLetter:
                case UnicodeCategory.TitlecaseLetter:
                case UnicodeCategory.ModifierLetter:
                case UnicodeCategory.OtherLetter:
                case UnicodeCategory.LetterNumber:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsUnicodeIdContinue(char c)
        {
            switch (CharUnicodeInfo.GetUnicodeCategory(c))
            {
                case UnicodeCategory.NonSpacingMark:
                case UnicodeCategory.SpacingCombiningMark:
                case UnicodeCategory.DecimalDigitNumber:
                case UnicodeCategory.ConnectorPunctuation:
                    return true;
                default:
                    return false;
            }
        }

        private void LexIdentifierOrKeyword()
        {
            int start = _pos;
            var name = new StringBuilder();
            bool hadEscape = false;

            while (!AtEnd)
            {
                char c = Current;
                if (c == '\\')
                {
                    // Unicode escape inside an identifier: a or \u{61}
                    int escapeStart = _pos;
                    if (Peek() == 'u')
                    {
                        _pos += 2;
                        int? cp = ReadUnicodeEscapeBody(escapeStart);
                        if (cp.HasValue)
                        {
                            AppendCodePoint(name, cp.Value);
                            hadEscape = true;
                            continue;
                        }
                    }
                    else
                    {
                        _pos++;
                        _diagnostics.Error(DiagnosticCodes.InvalidEscape, "Invalid escape in identifier.", TextSpan.FromBounds(escapeStart, _pos));
                    }
                    continue;
                }

                if (char.IsHighSurrogate(c) && char.IsLowSurrogate(Peek()))
                {
                    // Astral-plane letters: accept as identifier characters
                    if (char.IsLetter(_text, _pos) || name.Length > 0)
                    {
                        name.Append(c).Append(Peek());
                        _pos += 2;
                        continue;
                    }
                    break;
                }

                bool ok = name.Length == 0 ? IsIdentifierStart(c) : IsIdentifierPart(c);
                if (!ok) break;
                name.Append(c);
                _pos++;
            }

            if (_pos == start)
            {
                // A lone surrogate or similar: consume it so lexing always makes progress
                _pos++;
                _diagnostics.Error(DiagnosticCodes.UnexpectedCharacter, "Unexpected character.", TextSpan.FromBounds(start, _pos));
                Emit(TokenKind.BadToken, start, null);
                return;
            }

            string text = name.ToString();
            // An escaped keyword ("if") is not a keyword: keep it an identifier
            TokenKind kind = hadEscape ? TokenKind.Identifier : TokenFacts.GetKeywordKind(text);
            Emit(kind, start, text);
        }

        // ---------------------------------------------------------------- numbers

        private static bool IsDecimalDigit(char c) => c >= '0' && c <= '9';
        private static bool IsHexDigit(char c) => IsDecimalDigit(c) || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

        private static int HexValue(char c) =>
            c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

        private void LexNumber()
        {
            int start = _pos;
            double value;

            if (Current == '0' && (Peek() == 'x' || Peek() == 'X'))
            {
                _pos += 2;
                value = ReadRadixDigits(16, start);
            }
            else if (Current == '0' && (Peek() == 'o' || Peek() == 'O'))
            {
                _pos += 2;
                value = ReadRadixDigits(8, start);
            }
            else if (Current == '0' && (Peek() == 'b' || Peek() == 'B'))
            {
                _pos += 2;
                value = ReadRadixDigits(2, start);
            }
            else if (Current == '0' && IsDecimalDigit(Peek()) && IsLegacyOctal())
            {
                // Annex B legacy octal: 0777
                _pos++;
                value = ReadRadixDigits(8, start);
            }
            else
            {
                value = ReadDecimal(start);
            }

            // BigInt suffix: parsed, value kept as a double for now
            if (Current == 'n') _pos++;

            if (!AtEnd && (IsIdentifierStart(Current) || IsDecimalDigit(Current)))
            {
                int badStart = _pos;
                while (!AtEnd && IsIdentifierPart(Current)) _pos++;
                _diagnostics.Error(DiagnosticCodes.InvalidNumber, "An identifier cannot start immediately after a number.", TextSpan.FromBounds(badStart, _pos));
            }

            Emit(TokenKind.NumberLiteral, start, value);
        }

        private bool IsLegacyOctal()
        {
            int i = _pos + 1;
            while (i < _text.Length && IsDecimalDigit(_text[i]))
            {
                if (_text[i] > '7') return false;
                i++;
            }
            return true;
        }

        private double ReadRadixDigits(int radix, int start)
        {
            double value = 0;
            int digits = 0;
            while (!AtEnd)
            {
                char c = Current;
                if (c == '_' && digits > 0 && IsHexDigit(Peek()))
                {
                    _pos++;
                    continue;
                }
                if (!IsHexDigit(c)) break;
                int d = HexValue(c);
                if (d >= radix) break;
                value = value * radix + d;
                digits++;
                _pos++;
            }
            if (digits == 0)
            {
                _diagnostics.Error(DiagnosticCodes.InvalidNumber, "Expected digits after the number prefix.", TextSpan.FromBounds(start, _pos));
            }
            return value;
        }

        private double ReadDecimal(int start)
        {
            var sb = new StringBuilder();
            ReadDigitsInto(sb);
            if (Current == '.')
            {
                sb.Append('.');
                _pos++;
                ReadDigitsInto(sb);
            }
            if (Current == 'e' || Current == 'E')
            {
                int expStart = _pos;
                sb.Append('e');
                _pos++;
                if (Current == '+' || Current == '-')
                {
                    sb.Append(Current);
                    _pos++;
                }
                if (!IsDecimalDigit(Current))
                {
                    _diagnostics.Error(DiagnosticCodes.InvalidNumber, "Expected digits in the exponent.", TextSpan.FromBounds(expStart, _pos));
                    sb.Append('0');
                }
                ReadDigitsInto(sb);
            }

            string s = sb.ToString();
            if (s.StartsWith('.')) s = "0" + s;
            if (s.EndsWith('.')) s += "0";
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : double.NaN;
        }

        private void ReadDigitsInto(StringBuilder sb)
        {
            while (!AtEnd)
            {
                char c = Current;
                if (IsDecimalDigit(c))
                {
                    sb.Append(c);
                    _pos++;
                }
                else if (c == '_' && sb.Length > 0 && IsDecimalDigit(Peek()))
                {
                    _pos++; // numeric separator 1_000_000
                }
                else
                {
                    break;
                }
            }
        }

        // ---------------------------------------------------------------- strings and templates

        private void LexString(char quote)
        {
            int start = _pos;
            _pos++;
            var sb = new StringBuilder();

            while (true)
            {
                if (AtEnd || (SourceText.IsLineTerminator(Current) && Current != '\u2028' && Current != '\u2029'))
                {
                    _diagnostics.Error(DiagnosticCodes.UnterminatedString, "Unterminated string literal.", TextSpan.FromBounds(start, _pos));
                    break;
                }
                char c = Current;
                if (c == quote)
                {
                    _pos++;
                    break;
                }
                if (c == '\\')
                {
                    ReadEscape(sb, inTemplate: false);
                    continue;
                }
                sb.Append(c);
                _pos++;
            }

            Emit(TokenKind.StringLiteral, start, sb.ToString());
        }

        // Called with _pos just after "`" (head) or "}" (continuation). Reads up to "`" or "${".
        private void LexTemplatePart(int start, bool isHead)
        {
            var sb = new StringBuilder();
            while (true)
            {
                if (AtEnd)
                {
                    _diagnostics.Error(DiagnosticCodes.UnterminatedTemplate, "Unterminated template literal.", TextSpan.FromBounds(start, _pos));
                    Emit(isHead ? TokenKind.NoSubstitutionTemplate : TokenKind.TemplateTail, start, sb.ToString());
                    return;
                }

                char c = Current;
                if (c == '`')
                {
                    _pos++;
                    Emit(isHead ? TokenKind.NoSubstitutionTemplate : TokenKind.TemplateTail, start, sb.ToString());
                    return;
                }
                if (c == '$' && Peek() == '{')
                {
                    _pos += 2;
                    _braceStack.Push(true);
                    Emit(isHead ? TokenKind.TemplateHead : TokenKind.TemplateMiddle, start, sb.ToString());
                    return;
                }
                if (c == '\\')
                {
                    ReadEscape(sb, inTemplate: true);
                    continue;
                }
                if (c == '\r')
                {
                    // Template values normalise CRLF and CR to LF
                    _pos++;
                    if (Current == '\n') _pos++;
                    sb.Append('\n');
                    continue;
                }
                sb.Append(c);
                _pos++;
            }
        }

        // Reads one escape sequence starting at a backslash and appends its cooked value.
        private void ReadEscape(StringBuilder sb, bool inTemplate)
        {
            int escapeStart = _pos;
            _pos++; // backslash
            if (AtEnd) return;

            char c = Current;
            _pos++;
            switch (c)
            {
                case 'n': sb.Append('\n'); return;
                case 't': sb.Append('\t'); return;
                case 'r': sb.Append('\r'); return;
                case 'b': sb.Append('\b'); return;
                case 'f': sb.Append('\f'); return;
                case 'v': sb.Append('\v'); return;
                case '\r':
                    if (Current == '\n') _pos++;
                    return; // line continuation
                case '\n':
                case '\u2028':
                case '\u2029':
                    return; // line continuation
                case 'x':
                    if (IsHexDigit(Current) && IsHexDigit(Peek()))
                    {
                        sb.Append((char)(HexValue(Current) * 16 + HexValue(Peek())));
                        _pos += 2;
                    }
                    else
                    {
                        _diagnostics.Error(DiagnosticCodes.InvalidEscape, "Invalid hexadecimal escape sequence.", TextSpan.FromBounds(escapeStart, _pos));
                    }
                    return;
                case 'u':
                    int? cp = ReadUnicodeEscapeBody(escapeStart);
                    if (cp.HasValue) AppendCodePoint(sb, cp.Value);
                    return;
                default:
                    if (c >= '0' && c <= '7')
                    {
                        if (c == '0' && !IsDecimalDigit(Current))
                        {
                            sb.Append('\0');
                            return;
                        }
                        if (inTemplate)
                        {
                            _diagnostics.Error(DiagnosticCodes.InvalidEscape, "Octal escapes are not allowed in template literals.", TextSpan.FromBounds(escapeStart, _pos));
                            return;
                        }
                        // Annex B legacy octal escape: up to three digits, value <= 255
                        int value = c - '0';
                        int maxDigits = c <= '3' ? 2 : 1;
                        for (int i = 0; i < maxDigits && Current >= '0' && Current <= '7'; i++)
                        {
                            value = value * 8 + (Current - '0');
                            _pos++;
                        }
                        sb.Append((char)value);
                        return;
                    }
                    // Any other character escapes to itself: \' \" \\ \/ \a ...
                    sb.Append(c);
                    return;
            }
        }

        // Reads the part after "\u": either XXXX or {X...}. Returns null (and reports) when malformed.
        private int? ReadUnicodeEscapeBody(int escapeStart)
        {
            if (Current == '{')
            {
                _pos++;
                int value = 0;
                int digits = 0;
                while (IsHexDigit(Current))
                {
                    value = value * 16 + HexValue(Current);
                    if (value > 0x10FFFF) break;
                    digits++;
                    _pos++;
                }
                if (Current == '}' && digits > 0 && value <= 0x10FFFF)
                {
                    _pos++;
                    return value;
                }
                _diagnostics.Error(DiagnosticCodes.InvalidEscape, "Invalid Unicode escape sequence.", TextSpan.FromBounds(escapeStart, _pos));
                return null;
            }

            if (IsHexDigit(Current) && IsHexDigit(Peek(1)) && IsHexDigit(Peek(2)) && IsHexDigit(Peek(3)))
            {
                int value = (HexValue(Current) << 12) | (HexValue(Peek(1)) << 8) | (HexValue(Peek(2)) << 4) | HexValue(Peek(3));
                _pos += 4;
                return value;
            }

            _diagnostics.Error(DiagnosticCodes.InvalidEscape, "Invalid Unicode escape sequence.", TextSpan.FromBounds(escapeStart, _pos));
            return null;
        }

        // Lone surrogate halves (\uD83D) are kept as raw UTF-16 units; a following \uDE00 completes the pair.
        private static void AppendCodePoint(StringBuilder sb, int cp)
        {
            if (cp >= 0xD800 && cp <= 0xDFFF) sb.Append((char)cp);
            else sb.Append(char.ConvertFromUtf32(cp));
        }

        // ---------------------------------------------------------------- regex

        private void LexRegex()
        {
            int start = _pos;
            _pos++; // opening slash
            bool inClass = false;
            var pattern = new StringBuilder();

            while (true)
            {
                if (AtEnd || SourceText.IsLineTerminator(Current))
                {
                    _diagnostics.Error(DiagnosticCodes.UnterminatedRegex, "Unterminated regular expression literal.", TextSpan.FromBounds(start, _pos));
                    Emit(TokenKind.RegexLiteral, start, new RegexValue(pattern.ToString(), string.Empty));
                    return;
                }
                char c = Current;
                if (c == '\\')
                {
                    pattern.Append(c);
                    _pos++;
                    if (!AtEnd && !SourceText.IsLineTerminator(Current))
                    {
                        pattern.Append(Current);
                        _pos++;
                    }
                    continue;
                }
                if (c == '[') inClass = true;
                else if (c == ']') inClass = false;
                else if (c == '/' && !inClass)
                {
                    _pos++;
                    break;
                }
                pattern.Append(c);
                _pos++;
            }

            int flagsStart = _pos;
            while (!AtEnd && IsIdentifierPart(Current)) _pos++;
            string flags = _text.Substring(flagsStart, _pos - flagsStart);

            Emit(TokenKind.RegexLiteral, start, new RegexValue(pattern.ToString(), flags));
        }
    }
}
