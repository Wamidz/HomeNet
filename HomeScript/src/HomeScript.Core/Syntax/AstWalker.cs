namespace HomeScript.Syntax
{
    // Generic child enumeration for every AST node, in source order. Used for scope analysis by the interpreter
    // and handy for editor features (outline, find references) that need to visit the whole tree.
    public static class AstWalker
    {
        public static IEnumerable<Node> GetChildren(this Node node)
        {
            switch (node)
            {
                case Program p: return p.Body;
                case VariableDeclaration v: return v.Declarations;
                case VariableDeclarator d: return d.Init == null ? new Node[] { d.Id } : new Node[] { d.Id, d.Init };
                case Parameter p: return p.Default == null ? new Node[] { p.Name } : new Node[] { p.Name, p.Default };
                case FunctionDeclaration f: return new Node[] { f.Name }.Concat(f.Params).Append(f.Body);
                case ExpressionStatement e: return new Node[] { e.Expression };
                case BlockStatement b: return b.Body;
                case IfStatement i: return NonNull(i.Test, i.Consequent, i.Alternate);
                case ForStatement f: return NonNull(f.Init, f.Test, f.Update, f.Body);
                case ForInStatement f: return new[] { f.Left, f.Right, f.Body };
                case ForOfStatement f: return new[] { f.Left, f.Right, f.Body };
                case WhileStatement w: return new Node[] { w.Test, w.Body };
                case DoWhileStatement d: return new Node[] { d.Body, d.Test };
                case ReturnStatement r: return NonNull(r.Argument);
                case BreakStatement b: return NonNull(b.Label);
                case ContinueStatement c: return NonNull(c.Label);
                case ThrowStatement t: return new Node[] { t.Argument };
                case TryStatement t: return NonNull(t.Block, t.Handler, t.Finalizer);
                case CatchClause c: return NonNull(c.Param, c.Body);
                case SwitchStatement s: return new Node[] { s.Discriminant }.Concat(s.Cases);
                case SwitchCase c: return NonNull(c.Test).Concat(c.Consequent);
                case LabeledStatement l: return new Node[] { l.Label, l.Body };
                case WithStatement w: return new Node[] { w.Object, w.Body };
                case TemplateLiteral t: return Interleave(t);
                case TaggedTemplateExpression t: return new Node[] { t.Tag, t.Quasi };
                case ArrayExpression a: return a.Elements.Where(e => e != null).Cast<Node>();
                case ObjectExpression o: return o.Properties;
                case Property p: return p.Shorthand ? new Node[] { p.Value } : new Node[] { p.Key, p.Value };
                case SpreadElement s: return new Node[] { s.Argument };
                case FunctionExpression f: return NonNull(f.Name).Concat(f.Params).Append(f.Body);
                case ArrowFunctionExpression a: return a.Params.Cast<Node>().Append(a.Body);
                case UnaryExpression u: return new Node[] { u.Argument };
                case UpdateExpression u: return new Node[] { u.Argument };
                case BinaryExpression b: return new Node[] { b.Left, b.Right };
                case LogicalExpression l: return new Node[] { l.Left, l.Right };
                case AssignmentExpression a: return new Node[] { a.Target, a.Value };
                case ConditionalExpression c: return new Node[] { c.Test, c.Consequent, c.Alternate };
                case SequenceExpression s: return s.Expressions;
                case CallExpression c: return new Node[] { c.Callee }.Concat(c.Arguments);
                case NewExpression n: return new Node[] { n.Callee }.Concat(n.Arguments);
                case MemberExpression m: return new Node[] { m.Object, m.Property };
                case ChainExpression c: return new Node[] { c.Expression };
                default: return Array.Empty<Node>();
            }
        }

        // Depth-first, pre-order. The filter decides whether to descend into a node's children.
        public static IEnumerable<Node> DescendantsAndSelf(this Node node, Func<Node, bool>? descendInto = null)
        {
            var stack = new Stack<Node>();
            stack.Push(node);
            while (stack.Count > 0)
            {
                Node current = stack.Pop();
                yield return current;
                if (descendInto != null && !ReferenceEquals(current, node) && !descendInto(current)) continue;
                List<Node> children = current.GetChildren().ToList();
                for (int i = children.Count - 1; i >= 0; i--) stack.Push(children[i]);
            }
        }

        private static IEnumerable<Node> NonNull(params Node?[] nodes) => nodes.Where(n => n != null).Cast<Node>();

        private static IEnumerable<Node> Interleave(TemplateLiteral t)
        {
            for (int i = 0; i < t.Quasis.Count; i++)
            {
                yield return t.Quasis[i];
                if (i < t.Expressions.Count) yield return t.Expressions[i];
            }
        }
    }
}
