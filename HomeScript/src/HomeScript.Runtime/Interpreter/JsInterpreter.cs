using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using HomeScript.Syntax;
using HomeScript.Text;

namespace HomeScript.Runtime.Interpreter
{
    internal enum CompletionType : byte
    {
        Normal,
        Return,
        Break,
        Continue
    }

    // Result of executing a statement. Exceptions travel as JavaScriptException, not as completions.
    internal readonly struct Completion
    {
        public readonly CompletionType Type;
        public readonly JsValue Value;
        public readonly string? Target; // label for break/continue

        public Completion(CompletionType type, JsValue value, string? target)
        {
            Type = type;
            Value = value;
            Target = target;
        }

        public static readonly Completion Normal = default;
        public static Completion Return(JsValue value) => new Completion(CompletionType.Return, value, null);
    }

    internal sealed class CallFrame
    {
        public string FunctionName;
        public SourceText Source;
        public int Position;

        public CallFrame(string functionName, SourceText source, int position)
        {
            FunctionName = functionName;
            Source = source;
            Position = position;
        }
    }

    // Tree-walking interpreter: executes the AST directly. One instance per engine; not thread-safe
    // (a HomeNet tab will own one engine and run it on its own script thread).
    internal sealed partial class JsInterpreter
    {
        public Realm Realm { get; }
        public ExecutionLimits Limits { get; set; } = new ExecutionLimits();

        private readonly ObjectEnvironment _globalObjectEnv;
        private readonly DeclarativeEnvironment _globalLexicalEnv;
        private readonly Dictionary<Node, object> _cache = new Dictionary<Node, object>(ReferenceEqualityComparer.Instance);
        private readonly List<CallFrame> _frames = new List<CallFrame>();

        private SourceText _source = new SourceText(string.Empty);
        private bool _strict;
        private int _hostDepth;
        private int _callDepth;
        private long _steps;
        private long _deadlineTicks;
        private JsValue _completionValue;

        public JsInterpreter(Realm realm)
        {
            Realm = realm;
            _globalObjectEnv = new ObjectEnvironment(realm.GlobalObject, isWith: false, outer: null);
            _globalLexicalEnv = new DeclarativeEnvironment(_globalObjectEnv);
            realm.StackTraceProvider = BuildStackTrace;
            realm.DynamicFunctionFactory = CreateDynamicFunction;
        }

        // ================================================================== host entry points

        // Runs a parsed program in the global scope and returns the value of the last expression statement.
        public JsValue RunProgram(ParseResult parsed)
        {
            return RunAsHost(() =>
            {
                Program program = parsed.Program;
                SourceText savedSource = _source;
                bool savedStrict = _strict;
                _source = parsed.Source;
                _completionValue = JsValue.Undefined;
                _frames.Add(new CallFrame(string.Empty, parsed.Source, 0));
                try
                {
                    FunctionScopeInfo info = GetFunctionInfo(program, program.Body, false, null);
                    _strict = info.Strict;
                    InstantiateGlobalDeclarations(info);
                    Completion c = ExecuteStatements(program.Body, _globalLexicalEnv);
                    return c.Type == CompletionType.Return ? c.Value : _completionValue;
                }
                finally
                {
                    _frames.RemoveAt(_frames.Count - 1);
                    _source = savedSource;
                    _strict = savedStrict;
                }
            });
        }

        // Calls a JS function from the host (event handlers, timers).
        public JsValue CallFromHost(JsFunction function, JsValue thisValue, JsValue[] arguments) =>
            RunAsHost(() => function.Call(thisValue, arguments));

        // Limits are measured from the outermost host entry; nested entries (a native calling back in) share them.
        // When the outermost entry finishes, queued promise jobs run (still under the same limits).
        private JsValue RunAsHost(Func<JsValue> action)
        {
            Realm? savedRealm = Realm.CurrentRealm;
            if (_hostDepth == 0)
            {
                _steps = 0;
                _deadlineTicks = Limits.Timeout.HasValue ? Stopwatch.GetTimestamp() + (long)(Limits.Timeout.Value.TotalSeconds * Stopwatch.Frequency) : long.MaxValue;
                Limits.CancellationToken.ThrowIfCancellationRequested();
            }
            Realm.CurrentRealm = Realm;
            _hostDepth++;
            try
            {
                JsValue result = action();
                if (_hostDepth == 1) Realm.RunJobs();
                return result;
            }
            catch (JsErrorSignal signal)
            {
                throw new JavaScriptException(Realm.CreateError(signal.ErrorType, signal.Message));
            }
            catch (OperationCanceledException)
            {
                throw new ExecutionLimitException(LimitKind.Cancelled, "Script was cancelled.");
            }
            finally
            {
                _hostDepth--;
                Realm.CurrentRealm = savedRealm;
                if (_hostDepth == 0)
                {
                    _callDepth = 0;
                    _frames.Clear();
                }
            }
        }

        // Runs queued promise jobs from the host (for hosts that queue work outside a script run).
        public void RunJobs() => RunAsHost(() => JsValue.Undefined);

        private void InstantiateGlobalDeclarations(FunctionScopeInfo info)
        {
            JsObject global = Realm.GlobalObject;
            foreach ((string name, bool _) in info.Lexical)
            {
                if (_globalLexicalEnv.HasBinding(name))
                {
                    throw Realm.SyntaxError($"Identifier '{name}' has already been declared");
                }
                PropertyDescriptor? existing = global.GetOwnProperty(name);
                if (existing != null && !existing.Configurable)
                {
                    throw Realm.SyntaxError($"Identifier '{name}' has already been declared");
                }
            }

            foreach (string name in info.VarNames)
            {
                if (_globalLexicalEnv.HasBinding(name)) throw Realm.SyntaxError($"Identifier '{name}' has already been declared");
                if (!global.HasOwnProperty(name))
                {
                    global.DefineOwnProperty(name, new PropertyDescriptor(JsValue.Undefined, PropertyFlags.Writable | PropertyFlags.Enumerable));
                }
            }

            foreach (FunctionDeclaration fd in info.Functions)
            {
                ScriptFunction fn = CreateFunction(fd.Name.Name, fd.Params, fd.Body, fd.Span, _globalLexicalEnv, FunctionKind.Normal);
                PropertyDescriptor? existing = global.GetOwnProperty(fd.Name.Name);
                if (existing == null || existing.Configurable)
                {
                    global.DefineOwnProperty(fd.Name.Name, new PropertyDescriptor(fn, PropertyFlags.Writable | PropertyFlags.Enumerable));
                }
                else
                {
                    global.Set(fd.Name.Name, fn);
                }
            }

            foreach ((string name, bool isConst) in info.Lexical)
            {
                _globalLexicalEnv.CreateBinding(name, JsValue.Undefined, mutable: !isConst, initialized: false);
            }
        }

        // ================================================================== limits

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Step()
        {
            if ((++_steps & 1023) == 0) CheckLimits();
        }

        // Runs host work (a modal alert, a synchronous network wait) without charging its time to the script's
        // Timeout: the deadline moves forward by however long the action took.
        public T ExcludeFromTimeLimit<T>(Func<T> action)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                return action();
            }
            finally
            {
                if (_deadlineTicks != long.MaxValue) _deadlineTicks += Stopwatch.GetTimestamp() - start;
            }
        }

        private void CheckLimits()
        {
            if (Limits.MaxSteps > 0 && _steps > Limits.MaxSteps)
            {
                throw new ExecutionLimitException(LimitKind.Steps, $"Script exceeded its step limit ({Limits.MaxSteps:N0} steps).");
            }
            if (Limits.CancellationToken.IsCancellationRequested)
            {
                throw new ExecutionLimitException(LimitKind.Cancelled, "Script was cancelled.");
            }
            if (_deadlineTicks != long.MaxValue && Stopwatch.GetTimestamp() > _deadlineTicks)
            {
                throw new ExecutionLimitException(LimitKind.Timeout, $"Script exceeded its time limit ({Limits.Timeout!.Value.TotalMilliseconds:N0} ms).");
            }
        }

        // ================================================================== call stack

        private void SetPosition(Node node)
        {
            if (_frames.Count > 0) _frames[^1].Position = node.Span.Start;
        }

        private string BuildStackTrace()
        {
            var sb = new StringBuilder();
            for (int i = _frames.Count - 1; i >= 0 && _frames.Count - i <= 20; i--)
            {
                CallFrame f = _frames[i];
                SourceLocation loc = f.Source.GetLocation(f.Position);
                if (sb.Length > 0) sb.Append('\n');
                string where = $"{f.Source.FileName}:{loc.Line}:{loc.Column}";
                sb.Append(f.FunctionName.Length == 0 ? $"    at {where}" : $"    at {f.FunctionName} ({where})");
            }
            return sb.ToString();
        }

        // ================================================================== caches

        private FunctionScopeInfo GetFunctionInfo(Node key, IReadOnlyList<Statement> body, bool outerStrict, IEnumerable<Node>? parameters)
        {
            if (_cache.TryGetValue(key, out object? cached)) return (FunctionScopeInfo)cached;
            FunctionScopeInfo info = ScopeAnalysis.AnalyzeFunction(body, outerStrict, parameters);
            _cache[key] = info;
            return info;
        }

        private BlockScopeInfo GetBlockInfo(Node key, IEnumerable<Statement> statements)
        {
            if (_cache.TryGetValue(key, out object? cached)) return (BlockScopeInfo)cached;
            BlockScopeInfo info = ScopeAnalysis.AnalyzeBlock(statements);
            _cache[key] = info;
            return info;
        }

        // ================================================================== identifiers

        private JsValue GetIdentifier(string name, Environment env)
        {
            for (Environment? e = env; e != null; e = e.Outer)
            {
                if (e is DeclarativeEnvironment d)
                {
                    Binding? b = d.TryGetBinding(name);
                    if (b != null)
                    {
                        if (!b.Initialized) throw Realm.ReferenceError($"Cannot access '{name}' before initialization");
                        return b.Value;
                    }
                }
                else if (e is ObjectEnvironment o)
                {
                    PropertyDescriptor? desc = o.BindingObject.FindProperty(name);
                    if (desc != null)
                    {
                        if (!desc.IsAccessor) return desc.Value;
                        return desc.Getter == null ? JsValue.Undefined : desc.Getter.Call(o.BindingObject, Array.Empty<JsValue>());
                    }
                }
            }
            throw Realm.ReferenceError($"{name} is not defined");
        }

        // Like GetIdentifier, but also reports the "this" for calls through a with() scope.
        private JsValue GetIdentifierForCall(string name, Environment env, out JsValue thisValue)
        {
            thisValue = JsValue.Undefined;
            for (Environment? e = env; e != null; e = e.Outer)
            {
                if (e is ObjectEnvironment { IsWithEnvironment: true } w && w.BindingObject.HasProperty(name))
                {
                    thisValue = w.BindingObject;
                    return w.BindingObject.Get(name);
                }
                if (e.HasBinding(name)) return GetIdentifier(name, e);
            }
            throw Realm.ReferenceError($"{name} is not defined");
        }

        private bool TryGetIdentifier(string name, Environment env, out JsValue value)
        {
            for (Environment? e = env; e != null; e = e.Outer)
            {
                if (e.HasBinding(name))
                {
                    value = GetIdentifier(name, e);
                    return true;
                }
            }
            value = JsValue.Undefined;
            return false;
        }

        private void SetIdentifier(string name, JsValue value, Environment env, bool strict)
        {
            for (Environment? e = env; e != null; e = e.Outer)
            {
                if (e is DeclarativeEnvironment d)
                {
                    Binding? b = d.TryGetBinding(name);
                    if (b != null)
                    {
                        if (!b.Initialized) throw Realm.ReferenceError($"Cannot access '{name}' before initialization");
                        if (!b.Mutable)
                        {
                            if (b.Deletable && !strict) return; // named function expression's own name: silently ignored in sloppy code
                            throw Realm.TypeError("Assignment to constant variable.");
                        }
                        b.Value = value;
                        return;
                    }
                }
                else if (e is ObjectEnvironment o && o.BindingObject.HasProperty(name))
                {
                    if (!o.BindingObject.Set(name, value) && strict)
                    {
                        throw Realm.TypeError($"Cannot assign to read only property '{name}' of object");
                    }
                    return;
                }
            }

            if (strict) throw Realm.ReferenceError($"{name} is not defined");
            Realm.GlobalObject.Set(name, value);
        }

        // Initialises a let/const binding in the scope that declared it.
        private void InitializeBinding(string name, JsValue value, Environment env)
        {
            for (Environment? e = env; e != null; e = e.Outer)
            {
                if (e is DeclarativeEnvironment d && d.TryGetBinding(name) is { } b)
                {
                    b.Value = value;
                    b.Initialized = true;
                    return;
                }
            }
            throw new InvalidOperationException($"No binding for '{name}'");
        }

        private JsValue ResolveThis(Environment env)
        {
            for (Environment? e = env; e != null; e = e.Outer)
            {
                if (e is FunctionEnvironment f) return f.ThisValue;
            }
            return Realm.GlobalObject;
        }

        private JsObject? ResolveNewTarget(Environment env)
        {
            for (Environment? e = env; e != null; e = e.Outer)
            {
                if (e is FunctionEnvironment f) return f.NewTarget;
            }
            return null;
        }

        // ================================================================== functions

        private ScriptFunction CreateFunction(string name, IReadOnlyList<Parameter> parameters, Node body, TextSpan span,
            Environment scope, FunctionKind kind)
        {
            IReadOnlyList<Statement> statements = body is BlockStatement block ? block.Body : Array.Empty<Statement>();
            FunctionScopeInfo info = GetFunctionInfo(body, statements, _strict, parameters);
            return new ScriptFunction(this, kind, name, parameters, body, scope, info.Strict, _source, span, info);
        }

        // [[Call]] for script functions: binds this, parameters, arguments, hoisted declarations, then runs the body.
        public JsValue CallFunction(ScriptFunction function, JsValue thisArgument, JsValue[] arguments, JsObject? newTarget)
        {
            if (++_callDepth > Limits.MaxCallDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                _callDepth--;
                throw Realm.RangeError("Maximum call stack size exceeded");
            }
            Step();

            SourceText savedSource = _source;
            bool savedStrict = _strict;
            _source = function.Source;
            _strict = function.Strict;
            _frames.Add(new CallFrame(function.Name == "anonymous" ? "<anonymous>" : function.Name, function.Source, function.SourceSpan.Start));

            try
            {
                DeclarativeEnvironment env;
                if (function.Kind == FunctionKind.Arrow)
                {
                    env = new DeclarativeEnvironment(function.Scope);
                }
                else
                {
                    JsValue thisValue = thisArgument;
                    if (!function.Strict)
                    {
                        if (thisValue.IsNullish) thisValue = Realm.GlobalObject;
                        else if (!thisValue.IsObject) thisValue = TypeConverter.ToObject(Realm, thisValue);
                    }
                    env = new FunctionEnvironment(function.Scope, function, thisValue, newTarget);
                }

                FunctionScopeInfo info = function.Info;
                if (info.UsesArguments && function.Kind != FunctionKind.Arrow)
                {
                    var argumentsObject = new JsArguments(Realm.ObjectPrototype, arguments);
                    argumentsObject.DefineData(JsSymbol.Iterator, Realm.ArrayValuesFunction);
                    env.CreateBinding("arguments", argumentsObject, mutable: true, initialized: true);
                }

                BindParameters(function, env, arguments);

                foreach (string name in info.VarNames) env.DeclareVar(name);
                foreach ((string name, bool isConst) in info.Lexical) env.CreateBinding(name, JsValue.Undefined, !isConst, initialized: false);
                foreach (FunctionDeclaration fd in info.Functions)
                {
                    ScriptFunction inner = CreateFunction(fd.Name.Name, fd.Params, fd.Body, fd.Span, env, FunctionKind.Normal);
                    env.CreateBinding(fd.Name.Name, inner, mutable: true, initialized: true);
                }

                if (function.Body is Expression concise)
                {
                    return Evaluate(concise, env);
                }

                Completion c = ExecuteStatements(((BlockStatement)function.Body).Body, env);
                return c.Type == CompletionType.Return ? c.Value : JsValue.Undefined;
            }
            finally
            {
                _frames.RemoveAt(_frames.Count - 1);
                _source = savedSource;
                _strict = savedStrict;
                _callDepth--;
            }
        }

        private void BindParameters(ScriptFunction function, DeclarativeEnvironment env, JsValue[] arguments)
        {
            IReadOnlyList<Parameter> parameters = function.Parameters;
            for (int i = 0; i < parameters.Count; i++)
            {
                Parameter p = parameters[i];
                JsValue value;
                if (p.IsRest)
                {
                    value = Realm.CreateArray(i < arguments.Length ? arguments[i..] : Array.Empty<JsValue>());
                }
                else
                {
                    value = i < arguments.Length ? arguments[i] : JsValue.Undefined;
                    if (value.IsUndefined && p.Default != null) value = EvaluateNamed(p.Default, env, p.Name.Name);
                }
                env.CreateBinding(p.Name.Name, value, mutable: true, initialized: true);
            }
        }

        // new Function(params, body): parsed as a function expression and closed over the global scope.
        private JsValue CreateDynamicFunction(string parameters, string body)
        {
            string text = $"(function anonymous({parameters}\n) {{\n{body}\n}})";
            ParseResult parsed = Parser.Parse(text, "<anonymous>");
            if (parsed.HasErrors) throw Realm.SyntaxError(parsed.Diagnostics[0].Message);
            var fe = (FunctionExpression)((ExpressionStatement)parsed.Program.Body[0]).Expression;

            SourceText savedSource = _source;
            bool savedStrict = _strict;
            _source = parsed.Source;
            _strict = false;
            try
            {
                return CreateFunction("anonymous", fe.Params, fe.Body, fe.Span, _globalLexicalEnv, FunctionKind.Normal);
            }
            finally
            {
                _source = savedSource;
                _strict = savedStrict;
            }
        }

        // Spread and argument lists: every value of an iterable (fast paths for plain arrays and strings).
        private IEnumerable<JsValue> IterateValues(JsValue value, Node site) =>
            Builtins.IteratorBuiltins.Iterate(Realm, value, () => Describe(site));

        // Short source text of an expression for error messages ("foo.bar is not a function").
        private string Describe(Node node)
        {
            string text = _source.GetText(node.Span).Replace('\n', ' ');
            return text.Length > 40 ? text.Substring(0, 37) + "..." : text;
        }
    }
}
