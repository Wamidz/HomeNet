using HomeScript.Syntax;

namespace HomeScript.Runtime.Interpreter
{
    // What a function body (or the whole program) declares, worked out once per AST node and cached.
    internal sealed class FunctionScopeInfo
    {
        public readonly List<string> VarNames = new List<string>();
        public readonly List<FunctionDeclaration> Functions = new List<FunctionDeclaration>();
        public readonly List<(string Name, bool IsConst)> Lexical = new List<(string, bool)>();
        public bool UsesArguments;
        public bool Strict;
        public bool UsesThisOrArguments;
    }

    // Block-level declarations: let/const and (block-scoped) function declarations.
    internal sealed class BlockScopeInfo
    {
        public readonly List<(string Name, bool IsConst)> Lexical = new List<(string, bool)>();
        public readonly List<FunctionDeclaration> Functions = new List<FunctionDeclaration>();
        public bool NeedsScope => Lexical.Count > 0 || Functions.Count > 0;
    }

    internal static class ScopeAnalysis
    {
        public static FunctionScopeInfo AnalyzeFunction(IReadOnlyList<Statement> body, bool outerStrict, IEnumerable<Node>? parameterNodes = null)
        {
            var info = new FunctionScopeInfo { Strict = outerStrict || HasUseStrict(body) };
            var seenVars = new HashSet<string>(StringComparer.Ordinal);

            foreach (Statement s in body)
            {
                if (s is FunctionDeclaration fd)
                {
                    info.Functions.Add(fd);
                }
                else if (s is VariableDeclaration { Kind: not VariableKind.Var } lex)
                {
                    foreach (VariableDeclarator d in lex.Declarations) info.Lexical.Add((d.Id.Name, lex.Kind == VariableKind.Const));
                }
                CollectVarNames(s, info.VarNames, seenVars, info.Strict, topLevel: true);
            }

            IEnumerable<Node> roots = body.Cast<Node>();
            if (parameterNodes != null) roots = roots.Concat(parameterNodes);
            foreach (Node root in roots)
            {
                foreach (Node n in root.DescendantsAndSelf(descendInto: x => x is not FunctionDeclaration && x is not FunctionExpression))
                {
                    if (n is Identifier { Name: "arguments" })
                    {
                        info.UsesArguments = true;
                        break;
                    }
                }
                if (info.UsesArguments) break;
            }
            return info;
        }

        public static BlockScopeInfo AnalyzeBlock(IEnumerable<Statement> statements)
        {
            var info = new BlockScopeInfo();
            foreach (Statement s in statements)
            {
                if (s is FunctionDeclaration fd) info.Functions.Add(fd);
                else if (s is VariableDeclaration { Kind: not VariableKind.Var } lex)
                {
                    foreach (VariableDeclarator d in lex.Declarations) info.Lexical.Add((d.Id.Name, lex.Kind == VariableKind.Const));
                }
            }
            return info;
        }

        // "use strict" directive prologue
        public static bool HasUseStrict(IReadOnlyList<Statement> body)
        {
            foreach (Statement s in body)
            {
                if (s is ExpressionStatement { Expression: StringLiteral lit })
                {
                    if (lit.Value == "use strict" && lit.Span.Length == 12) return true;
                    continue;
                }
                break;
            }
            return false;
        }

        // var declarations anywhere in the body (not inside nested functions). In sloppy code, function
        // declarations inside blocks also get a function-level var binding (Annex B.3.3).
        private static void CollectVarNames(Statement s, List<string> names, HashSet<string> seen, bool strict, bool topLevel)
        {
            void Add(string name)
            {
                if (seen.Add(name)) names.Add(name);
            }

            switch (s)
            {
                case VariableDeclaration { Kind: VariableKind.Var } v:
                    foreach (VariableDeclarator d in v.Declarations) Add(d.Id.Name);
                    break;
                case FunctionDeclaration fd:
                    if (!topLevel && !strict) Add(fd.Name.Name);
                    break;
                case BlockStatement b:
                    foreach (Statement c in b.Body) CollectVarNames(c, names, seen, strict, false);
                    break;
                case IfStatement i:
                    CollectVarNames(i.Consequent, names, seen, strict, false);
                    if (i.Alternate != null) CollectVarNames(i.Alternate, names, seen, strict, false);
                    break;
                case ForStatement f:
                    if (f.Init is VariableDeclaration fv) CollectVarNames(fv, names, seen, strict, false);
                    CollectVarNames(f.Body, names, seen, strict, false);
                    break;
                case ForInStatement f:
                    if (f.Left is VariableDeclaration fiv) CollectVarNames(fiv, names, seen, strict, false);
                    CollectVarNames(f.Body, names, seen, strict, false);
                    break;
                case ForOfStatement f:
                    if (f.Left is VariableDeclaration fov) CollectVarNames(fov, names, seen, strict, false);
                    CollectVarNames(f.Body, names, seen, strict, false);
                    break;
                case WhileStatement w:
                    CollectVarNames(w.Body, names, seen, strict, false);
                    break;
                case DoWhileStatement d:
                    CollectVarNames(d.Body, names, seen, strict, false);
                    break;
                case TryStatement t:
                    CollectVarNames(t.Block, names, seen, strict, false);
                    if (t.Handler != null) CollectVarNames(t.Handler.Body, names, seen, strict, false);
                    if (t.Finalizer != null) CollectVarNames(t.Finalizer, names, seen, strict, false);
                    break;
                case SwitchStatement sw:
                    foreach (SwitchCase c in sw.Cases)
                    {
                        foreach (Statement cs in c.Consequent) CollectVarNames(cs, names, seen, strict, false);
                    }
                    break;
                case LabeledStatement l:
                    CollectVarNames(l.Body, names, seen, strict, topLevel);
                    break;
                case WithStatement w:
                    CollectVarNames(w.Body, names, seen, strict, false);
                    break;
            }
        }
    }
}
