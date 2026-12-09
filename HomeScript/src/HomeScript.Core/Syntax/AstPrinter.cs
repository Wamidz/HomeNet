using System.Globalization;
using System.Text;

namespace HomeScript.Syntax
{
    // Prints an AST as S-expressions, e.g. "a = b + 1" -> (expr (= a (+ b 1))).
    // Compact mode puts everything on one line (handy in tests); pretty mode indents lists that don't fit in 80
    // columns (used by "homescript ast").
    public static class AstPrinter
    {
        public static string Print(Node node, bool pretty = false)
        {
            SExpr tree = Build(node);
            var sb = new StringBuilder();
            if (pretty) RenderPretty(tree, sb, 0);
            else RenderCompact(tree, sb);
            return sb.ToString();
        }

        // ------------------------------------------------------------------ S-expression model

        private abstract record SExpr;
        private sealed record Atom(string Text) : SExpr;
        private sealed record ListExpr(IReadOnlyList<SExpr> Items) : SExpr;

        private static SExpr A(string text) => new Atom(text);
        private static SExpr L(params SExpr[] items) => new ListExpr(items);
        private static SExpr L(string head, IEnumerable<SExpr> rest) => new ListExpr(new[] { A(head) }.Concat(rest).ToList());
        private static SExpr Opt(Node? node) => node == null ? A("_") : Build(node);

        private static SExpr Build(Node node)
        {
            switch (node)
            {
                case Program p: return L("program", p.Body.Select(Build));

                // statements
                case VariableDeclaration v:
                    return L(v.Kind.ToString().ToLowerInvariant(), v.Declarations.Select(d =>
                        d.Init == null ? L(A(d.Id.Name)) : L(A(d.Id.Name), Build(d.Init))));
                case FunctionDeclaration f:
                    return L(A("function"), A(f.Name.Name), Params(f.Params), Build(f.Body));
                case ExpressionStatement e: return L(A("expr"), Build(e.Expression));
                case BlockStatement b: return L("block", b.Body.Select(Build));
                case EmptyStatement: return L(A("empty"));
                case IfStatement i:
                    return i.Alternate == null
                        ? L(A("if"), Build(i.Test), Build(i.Consequent))
                        : L(A("if"), Build(i.Test), Build(i.Consequent), Build(i.Alternate));
                case ForStatement f: return L(A("for"), Opt(f.Init), Opt(f.Test), Opt(f.Update), Build(f.Body));
                case ForInStatement f: return L(A("for-in"), Build(f.Left), Build(f.Right), Build(f.Body));
                case ForOfStatement f: return L(A("for-of"), Build(f.Left), Build(f.Right), Build(f.Body));
                case WhileStatement w: return L(A("while"), Build(w.Test), Build(w.Body));
                case DoWhileStatement d: return L(A("do"), Build(d.Body), Build(d.Test));
                case ReturnStatement r: return r.Argument == null ? L(A("return")) : L(A("return"), Build(r.Argument));
                case BreakStatement br: return br.Label == null ? L(A("break")) : L(A("break"), A(br.Label.Name));
                case ContinueStatement c: return c.Label == null ? L(A("continue")) : L(A("continue"), A(c.Label.Name));
                case ThrowStatement t: return L(A("throw"), Build(t.Argument));
                case TryStatement t:
                {
                    var items = new List<SExpr> { A("try"), Build(t.Block) };
                    if (t.Handler != null) items.Add(L(A("catch"), t.Handler.Param == null ? A("_") : A(t.Handler.Param.Name), Build(t.Handler.Body)));
                    if (t.Finalizer != null) items.Add(L(A("finally"), Build(t.Finalizer)));
                    return new ListExpr(items);
                }
                case SwitchStatement s:
                    return L("switch", new[] { Build(s.Discriminant) }.Concat(s.Cases.Select(c =>
                        c.Test == null ? L("default", c.Consequent.Select(Build)) : L("case", new[] { Build(c.Test) }.Concat(c.Consequent.Select(Build))))));
                case LabeledStatement l: return L(A("label"), A(l.Label.Name), Build(l.Body));
                case DebuggerStatement: return L(A("debugger"));
                case WithStatement w: return L(A("with"), Build(w.Object), Build(w.Body));
                case ErrorStatement: return L(A("error"));

                // primary
                case Identifier id: return A(id.Name);
                case NumberLiteral n: return A(FormatNumber(n.Value));
                case StringLiteral s: return A(Quote(s.Value));
                case BooleanLiteral b: return A(b.Value ? "true" : "false");
                case NullLiteral: return A("null");
                case RegexLiteral r: return A("/" + r.Pattern + "/" + r.Flags);
                case ThisExpression: return A("this");
                case TemplateLiteral t:
                {
                    var items = new List<SExpr> { A("template") };
                    for (int i = 0; i < t.Quasis.Count; i++)
                    {
                        items.Add(A(Quote(t.Quasis[i].Cooked)));
                        if (i < t.Expressions.Count) items.Add(Build(t.Expressions[i]));
                    }
                    return new ListExpr(items);
                }
                case TaggedTemplateExpression t: return L(A("tagged"), Build(t.Tag), Build(t.Quasi));
                case ArrayExpression a: return L("array", a.Elements.Select(e => e == null ? A("<hole>") : Build(e)));
                case ObjectExpression o: return L("object", o.Properties.Select(Build));
                case Property p:
                {
                    SExpr key = p.Computed ? L(A("computed"), Build(p.Key)) : Build(p.Key);
                    string head = p.Kind switch
                    {
                        PropertyKind.Get => "get",
                        PropertyKind.Set => "set",
                        _ => p.Method ? "method" : p.Shorthand ? "shorthand" : "prop"
                    };
                    return p.Shorthand ? L(A(head), key) : L(A(head), key, Build(p.Value));
                }
                case SpreadElement s: return L(A("..."), Build(s.Argument));
                case FunctionExpression f:
                    return f.Name == null
                        ? L(A("function"), Params(f.Params), Build(f.Body))
                        : L(A("function"), A(f.Name.Name), Params(f.Params), Build(f.Body));
                case ArrowFunctionExpression a: return L(A("arrow"), Params(a.Params), Build(a.Body));

                // operators
                case UnaryExpression u: return L(A(OperatorFacts.ToText(u.Operator)), Build(u.Argument));
                case UpdateExpression u:
                    return L(A(u.Prefix ? "prefix" + OperatorFacts.ToText(u.Operator) : "postfix" + OperatorFacts.ToText(u.Operator)), Build(u.Argument));
                case BinaryExpression b: return L(A(OperatorFacts.ToText(b.Operator)), Build(b.Left), Build(b.Right));
                case LogicalExpression l: return L(A(OperatorFacts.ToText(l.Operator)), Build(l.Left), Build(l.Right));
                case AssignmentExpression a: return L(A(OperatorFacts.ToText(a.Operator)), Build(a.Target), Build(a.Value));
                case ConditionalExpression c: return L(A("?"), Build(c.Test), Build(c.Consequent), Build(c.Alternate));
                case SequenceExpression s: return L("seq", s.Expressions.Select(Build));

                // calls and members
                case CallExpression c: return L(c.Optional ? "call?" : "call", new[] { Build(c.Callee) }.Concat(c.Arguments.Select(Build)));
                case NewExpression n: return L("new", new[] { Build(n.Callee) }.Concat(n.Arguments.Select(Build)));
                case MemberExpression m:
                {
                    string head = (m.Computed ? "[]" : ".") + (m.Optional ? "?" : "");
                    return L(A(head), Build(m.Object), Build(m.Property));
                }
                case ChainExpression c: return L(A("chain"), Build(c.Expression));
                case ErrorExpression: return A("<error>");
            }

            return A("<" + node.GetType().Name + ">");
        }

        private static SExpr Params(IReadOnlyList<Parameter> parameters) =>
            L("params", parameters.Select(p =>
            {
                string name = (p.IsRest ? "..." : "") + p.Name.Name;
                return p.Default == null ? A(name) : L(A("="), A(name), Build(p.Default));
            }));

        public static string FormatNumber(double value)
        {
            if (double.IsNaN(value)) return "NaN";
            if (double.IsPositiveInfinity(value)) return "Infinity";
            if (double.IsNegativeInfinity(value)) return "-Infinity";
            if (value == Math.Floor(value) && Math.Abs(value) < 1e21) return value.ToString("0", CultureInfo.InvariantCulture);
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        public static string Quote(string value)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        // ------------------------------------------------------------------ rendering

        private static void RenderCompact(SExpr expr, StringBuilder sb)
        {
            if (expr is Atom atom)
            {
                sb.Append(atom.Text);
                return;
            }
            var list = (ListExpr)expr;
            sb.Append('(');
            for (int i = 0; i < list.Items.Count; i++)
            {
                if (i > 0) sb.Append(' ');
                RenderCompact(list.Items[i], sb);
            }
            sb.Append(')');
        }

        private static void RenderPretty(SExpr expr, StringBuilder sb, int indent)
        {
            var compact = new StringBuilder();
            RenderCompact(expr, compact);
            if (expr is Atom || compact.Length + indent <= 80)
            {
                sb.Append(compact);
                return;
            }

            var list = (ListExpr)expr;
            sb.Append('(');
            RenderCompact(list.Items[0], sb);
            for (int i = 1; i < list.Items.Count; i++)
            {
                sb.AppendLine();
                sb.Append(' ', indent + 2);
                RenderPretty(list.Items[i], sb, indent + 2);
            }
            sb.Append(')');
        }
    }
}
