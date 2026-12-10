using HomeScript.Syntax;

namespace HomeScript.Runtime.Interpreter
{
    internal sealed partial class JsInterpreter
    {
        private static readonly string[] NoLabels = Array.Empty<string>();

        private Completion ExecuteStatements(IReadOnlyList<Statement> statements, Environment env)
        {
            for (int i = 0; i < statements.Count; i++)
            {
                Completion c = Execute(statements[i], env);
                if (c.Type != CompletionType.Normal) return c;
            }
            return Completion.Normal;
        }

        private Completion Execute(Statement statement, Environment env)
        {
            Step();
            switch (statement)
            {
                case ExpressionStatement es:
                    SetPosition(es);
                    _completionValue = Evaluate(es.Expression, env);
                    return Completion.Normal;

                case VariableDeclaration vd:
                    ExecuteVariableDeclaration(vd, env);
                    return Completion.Normal;

                case FunctionDeclaration:
                case EmptyStatement:
                case DebuggerStatement:
                    return Completion.Normal; // functions are hoisted when their scope is entered

                case ReturnStatement rs:
                    return Completion.Return(rs.Argument == null ? JsValue.Undefined : Evaluate(rs.Argument, env));

                case IfStatement ifs:
                    if (TypeConverter.ToBoolean(Evaluate(ifs.Test, env))) return Execute(ifs.Consequent, env);
                    return ifs.Alternate != null ? Execute(ifs.Alternate, env) : Completion.Normal;

                case BlockStatement block:
                    return ExecuteBlock(block, env);

                case ForStatement fs: return ExecuteFor(fs, env, NoLabels);
                case ForInStatement fi: return ExecuteForIn(fi, env, NoLabels);
                case ForOfStatement fo: return ExecuteForOf(fo, env, NoLabels);
                case WhileStatement ws: return ExecuteWhile(ws, env, NoLabels);
                case DoWhileStatement dw: return ExecuteDoWhile(dw, env, NoLabels);

                case BreakStatement bs:
                    return new Completion(CompletionType.Break, JsValue.Undefined, bs.Label?.Name);
                case ContinueStatement cs:
                    return new Completion(CompletionType.Continue, JsValue.Undefined, cs.Label?.Name);

                case ThrowStatement ts:
                {
                    JsValue value = Evaluate(ts.Argument, env);
                    SetPosition(ts);
                    throw new JavaScriptException(value);
                }

                case TryStatement tr: return ExecuteTry(tr, env);
                case SwitchStatement sw: return ExecuteSwitch(sw, env, NoLabels);
                case LabeledStatement ls: return ExecuteLabeled(ls, env);

                case WithStatement ws:
                {
                    if (_strict) throw Realm.SyntaxError("Strict mode code may not include a with statement");
                    JsObject obj = TypeConverter.ToObject(Realm, Evaluate(ws.Object, env));
                    return Execute(ws.Body, new ObjectEnvironment(obj, isWith: true, env));
                }

                case ErrorStatement:
                    throw Realm.SyntaxError("Invalid or unexpected token");

                default:
                    throw new NotSupportedException($"Statement {statement.GetType().Name} is not supported.");
            }
        }

        private void ExecuteVariableDeclaration(VariableDeclaration vd, Environment env)
        {
            foreach (VariableDeclarator d in vd.Declarations)
            {
                string name = d.Id.Name;
                if (vd.Kind == VariableKind.Var)
                {
                    if (d.Init != null)
                    {
                        JsValue value = EvaluateNamed(d.Init, env, name);
                        SetIdentifier(name, value, env, _strict);
                    }
                }
                else
                {
                    JsValue value = d.Init == null ? JsValue.Undefined : EvaluateNamed(d.Init, env, name);
                    InitializeBinding(name, value, env);
                }
            }
        }

        // Blocks with let/const/function declarations get their own scope; others reuse the current one.
        private Completion ExecuteBlock(BlockStatement block, Environment env)
        {
            BlockScopeInfo info = GetBlockInfo(block, block.Body);
            if (!info.NeedsScope) return ExecuteStatements(block.Body, env);

            DeclarativeEnvironment blockEnv = CreateBlockScope(info, env);
            return ExecuteStatements(block.Body, blockEnv);
        }

        private DeclarativeEnvironment CreateBlockScope(BlockScopeInfo info, Environment env)
        {
            var blockEnv = new DeclarativeEnvironment(env);
            foreach ((string name, bool isConst) in info.Lexical)
            {
                blockEnv.CreateBinding(name, JsValue.Undefined, !isConst, initialized: false);
            }
            foreach (FunctionDeclaration fd in info.Functions)
            {
                ScriptFunction fn = CreateFunction(fd.Name.Name, fd.Params, fd.Body, fd.Span, blockEnv, FunctionKind.Normal);
                blockEnv.CreateBinding(fd.Name.Name, fn, mutable: true, initialized: true);
                // Annex B: in sloppy code the function is also visible as a function-level var
                if (!_strict) SetIdentifier(fd.Name.Name, fn, env, strict: false);
            }
            return blockEnv;
        }

        // ------------------------------------------------------------------ loops

        // True to keep looping. On false, "exit" is what the loop statement completes with.
        private static bool ContinueLoop(Completion c, string[] labels, out Completion exit)
        {
            exit = Completion.Normal;
            switch (c.Type)
            {
                case CompletionType.Normal:
                    return true;
                case CompletionType.Continue when c.Target == null || Array.IndexOf(labels, c.Target) >= 0:
                    return true;
                case CompletionType.Break when c.Target == null || Array.IndexOf(labels, c.Target) >= 0:
                    return false;
                default:
                    exit = c;
                    return false;
            }
        }

        private Completion ExecuteWhile(WhileStatement ws, Environment env, string[] labels)
        {
            while (true)
            {
                Step();
                if (!TypeConverter.ToBoolean(Evaluate(ws.Test, env))) return Completion.Normal;
                if (!ContinueLoop(Execute(ws.Body, env), labels, out Completion exit)) return exit;
            }
        }

        private Completion ExecuteDoWhile(DoWhileStatement dw, Environment env, string[] labels)
        {
            while (true)
            {
                Step();
                if (!ContinueLoop(Execute(dw.Body, env), labels, out Completion exit)) return exit;
                if (!TypeConverter.ToBoolean(Evaluate(dw.Test, env))) return Completion.Normal;
            }
        }

        private Completion ExecuteFor(ForStatement fs, Environment env, string[] labels)
        {
            Environment loopEnv = env;
            bool perIteration = false;

            if (fs.Init is VariableDeclaration { Kind: not VariableKind.Var } lexical)
            {
                var decl = new DeclarativeEnvironment(env);
                foreach (VariableDeclarator d in lexical.Declarations)
                {
                    decl.CreateBinding(d.Id.Name, JsValue.Undefined, lexical.Kind != VariableKind.Const, initialized: false);
                }
                ExecuteVariableDeclaration(lexical, decl);
                loopEnv = decl;
                // Each iteration gets a fresh copy of "let" bindings so closures capture that iteration's value
                perIteration = lexical.Kind == VariableKind.Let;
            }
            else if (fs.Init is VariableDeclaration varDecl)
            {
                ExecuteVariableDeclaration(varDecl, env);
            }
            else if (fs.Init is Expression initExpr)
            {
                Evaluate(initExpr, env);
            }

            if (perIteration) loopEnv = ((DeclarativeEnvironment)loopEnv).CopyForIteration();

            while (true)
            {
                Step();
                if (fs.Test != null && !TypeConverter.ToBoolean(Evaluate(fs.Test, loopEnv))) return Completion.Normal;
                if (!ContinueLoop(Execute(fs.Body, loopEnv), labels, out Completion exit)) return exit;
                if (perIteration) loopEnv = ((DeclarativeEnvironment)loopEnv).CopyForIteration();
                if (fs.Update != null) Evaluate(fs.Update, loopEnv);
            }
        }

        private Completion ExecuteForIn(ForInStatement fi, Environment env, string[] labels)
        {
            if (fi.Left is VariableDeclaration { Kind: VariableKind.Var } legacy && legacy.Declarations[0].Init != null)
            {
                ExecuteVariableDeclaration(legacy, env); // Annex B: for (var x = 1 in o)
            }

            JsValue target = Evaluate(fi.Right, env);
            if (target.IsNullish) return Completion.Normal;
            JsObject obj = TypeConverter.ToObject(Realm, target);

            foreach (string key in EnumerateKeys(obj))
            {
                Step();
                if (!obj.HasProperty(key)) continue; // deleted during iteration
                Environment iterEnv = BindForTarget(fi.Left, key, env);
                if (!ContinueLoop(Execute(fi.Body, iterEnv), labels, out Completion exit)) return exit;
            }
            return Completion.Normal;
        }

        // for-in order: own enumerable keys, then the prototype's, skipping names already seen.
        private static List<string> EnumerateKeys(JsObject obj)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (JsObject? o = obj; o != null; o = o.Prototype)
            {
                foreach (string key in o.OwnStringKeys().ToList())
                {
                    if (!seen.Add(key)) continue;
                    PropertyDescriptor? desc = o.GetOwnProperty(key);
                    if (desc != null && desc.Enumerable) result.Add(key);
                }
            }
            return result;
        }

        private Completion ExecuteForOf(ForOfStatement fo, Environment env, string[] labels)
        {
            JsValue iterable = Evaluate(fo.Right, env);

            // Plain arrays and strings: walk them directly (no iterator objects, nothing to close)
            if (Builtins.IteratorBuiltins.IsPlainArrayIteration(Realm, iterable, out JsArray array))
            {
                for (uint i = 0; i < array.Length; i++)
                {
                    Step();
                    Environment iterEnv = BindForTarget(fo.Left, array.GetIndex(i), env);
                    if (!ContinueLoop(Execute(fo.Body, iterEnv), labels, out Completion exit)) return exit;
                }
                return Completion.Normal;
            }
            if (Builtins.IteratorBuiltins.IsPlainStringIteration(Realm, iterable, out string text))
            {
                foreach (JsValue ch in Builtins.IteratorBuiltins.StringCodePoints(text))
                {
                    Step();
                    Environment iterEnv = BindForTarget(fo.Left, ch, env);
                    if (!ContinueLoop(Execute(fo.Body, iterEnv), labels, out Completion exit)) return exit;
                }
                return Completion.Normal;
            }

            Builtins.IteratorRecord record = Builtins.IteratorBuiltins.GetIterator(Realm, iterable, () => Describe(fo.Right));
            while (record.TryStep(out JsValue value))
            {
                Step();
                Completion c;
                try
                {
                    Environment iterEnv = BindForTarget(fo.Left, value, env);
                    c = Execute(fo.Body, iterEnv);
                }
                catch (Exception ex) when (Realm.IsCatchable(ex))
                {
                    record.CloseSuppressed();
                    throw;
                }
                if (!ContinueLoop(c, labels, out Completion exit))
                {
                    record.Close(); // break, return or an outer continue: the iterator is told we stopped early
                    return exit;
                }
            }
            return Completion.Normal;
        }

        // Assigns the loop variable for for-in/for-of; let/const get a fresh scope per iteration.
        private Environment BindForTarget(Node left, JsValue value, Environment env)
        {
            if (left is VariableDeclaration decl)
            {
                string name = decl.Declarations[0].Id.Name;
                if (decl.Kind == VariableKind.Var)
                {
                    SetIdentifier(name, value, env, _strict);
                    return env;
                }
                var iterEnv = new DeclarativeEnvironment(env);
                iterEnv.CreateBinding(name, value, decl.Kind == VariableKind.Let, initialized: true);
                return iterEnv;
            }

            AssignTo((Expression)left, value, env);
            return env;
        }

        // ------------------------------------------------------------------ labels, switch, try

        private Completion ExecuteLabeled(LabeledStatement ls, Environment env)
        {
            var labels = new List<string>();
            Statement body = ls;
            while (body is LabeledStatement inner)
            {
                labels.Add(inner.Label.Name);
                body = inner.Body;
            }
            string[] labelArray = labels.ToArray();

            Completion c = body switch
            {
                ForStatement fs => ExecuteFor(fs, env, labelArray),
                ForInStatement fi => ExecuteForIn(fi, env, labelArray),
                ForOfStatement fo => ExecuteForOf(fo, env, labelArray),
                WhileStatement ws => ExecuteWhile(ws, env, labelArray),
                DoWhileStatement dw => ExecuteDoWhile(dw, env, labelArray),
                SwitchStatement sw => ExecuteSwitch(sw, env, labelArray),
                _ => Execute(body, env)
            };

            if (c.Type == CompletionType.Break && c.Target != null && labels.Contains(c.Target)) return Completion.Normal;
            return c;
        }

        private Completion ExecuteSwitch(SwitchStatement sw, Environment env, string[] labels)
        {
            JsValue discriminant = Evaluate(sw.Discriminant, env);
            BlockScopeInfo info = GetBlockInfo(sw, sw.Cases.SelectMany(c => c.Consequent));
            Environment caseEnv = info.NeedsScope ? CreateBlockScope(info, env) : env;

            int start = -1;
            for (int i = 0; i < sw.Cases.Count; i++)
            {
                Expression? test = sw.Cases[i].Test;
                if (test != null && Operators.StrictEquals(discriminant, Evaluate(test, caseEnv)))
                {
                    start = i;
                    break;
                }
            }
            if (start < 0)
            {
                for (int i = 0; i < sw.Cases.Count; i++)
                {
                    if (sw.Cases[i].Test == null)
                    {
                        start = i;
                        break;
                    }
                }
            }
            if (start < 0) return Completion.Normal;

            for (int i = start; i < sw.Cases.Count; i++)
            {
                Completion c = ExecuteStatements(sw.Cases[i].Consequent, caseEnv);
                if (c.Type == CompletionType.Break && (c.Target == null || Array.IndexOf(labels, c.Target) >= 0)) return Completion.Normal;
                if (c.Type != CompletionType.Normal) return c;
            }
            return Completion.Normal;
        }

        // try/catch/finally. Only JavaScript throws are catchable; execution-limit stops pass straight through
        // without running catch or finally, so a runaway script can't keep itself alive.
        private Completion ExecuteTry(TryStatement tr, Environment env)
        {
            Completion result;
            Exception? pending = null;

            try
            {
                result = ExecuteBlock(tr.Block, env);
            }
            catch (Exception ex) when (IsCatchable(ex))
            {
                result = Completion.Normal;
                if (tr.Handler != null)
                {
                    try
                    {
                        result = ExecuteCatch(tr.Handler, ToThrownValue(ex), env);
                    }
                    catch (Exception inner) when (IsCatchable(inner))
                    {
                        pending = inner;
                    }
                }
                else
                {
                    pending = ex;
                }
            }

            if (tr.Finalizer != null)
            {
                Completion f = ExecuteBlock(tr.Finalizer, env);
                if (f.Type != CompletionType.Normal) return f; // return/break in finally overrides
            }

            if (pending != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(pending).Throw();
            }
            return result;
        }

        private static bool IsCatchable(Exception ex) => Realm.IsCatchable(ex);

        private JsValue ToThrownValue(Exception ex) => Realm.ThrownValue(ex);

        private Completion ExecuteCatch(CatchClause handler, JsValue thrown, Environment env)
        {
            Environment catchEnv = env;
            if (handler.Param != null)
            {
                var d = new DeclarativeEnvironment(env);
                d.CreateBinding(handler.Param.Name, thrown, mutable: true, initialized: true);
                catchEnv = d;
            }
            return ExecuteBlock(handler.Body, catchEnv);
        }
    }
}
