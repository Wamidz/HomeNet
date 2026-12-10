using HomeScript.Runtime.Interpreter;
using HomeScript.Syntax;
using HomeScript.Text;

namespace HomeScript.Runtime
{
    // The public face of the engine. One JsEngine = one global object and its scripts. Not thread-safe: use it
    // from one thread at a time (HomeNet will give each tab its own engine on its own script thread).
    //
    //   var engine = new JsEngine();
    //   engine.SetGlobal("answer", 42);
    //   JsValue v = engine.Evaluate("answer * 2");        // 84
    //
    // Errors: ScriptSyntaxException (didn't parse), JavaScriptException (uncaught throw),
    // ExecutionLimitException (step/time limit or cancellation).
    public sealed class JsEngine
    {
        private readonly JsInterpreter _interpreter;

        public Realm Realm { get; }
        public JsObject Global => Realm.GlobalObject;

        public JsEngine(ExecutionLimits? limits = null)
        {
            Realm = new Realm();
            _interpreter = new JsInterpreter(Realm) { Limits = limits ?? new ExecutionLimits() };
        }

        public ExecutionLimits Limits
        {
            get => _interpreter.Limits;
            set => _interpreter.Limits = value ?? new ExecutionLimits();
        }

        // Receives console.log/info/warn/error/debug output. Defaults to Console.WriteLine.
        public Action<ConsoleLevel, string> ConsoleOutput
        {
            get => Realm.ConsoleOutput;
            set => Realm.ConsoleOutput = value;
        }

        public JsValue Evaluate(string code, string fileName = "<script>") => Execute(Parser.Parse(code, fileName));

        public JsValue Execute(ParseResult parsed)
        {
            if (parsed.HasErrors)
            {
                var first = parsed.Diagnostics.First(d => d.Severity == Diagnostics.DiagnosticSeverity.Error);
                throw new ScriptSyntaxException("SyntaxError: " + first.Format(parsed.Source), parsed.Diagnostics);
            }
            return _interpreter.RunProgram(parsed);
        }

        public JsValue Call(JsValue function, JsValue thisValue, params JsValue[] arguments)
        {
            if (!function.IsObject || function.AsObject is not JsFunction fn) throw Realm.TypeError("Value is not a function");
            return _interpreter.CallFromHost(fn, thisValue, arguments);
        }

        // For native functions that block on the host (a modal dialog, say): the time spent in action doesn't
        // count against ExecutionLimits.Timeout of the script that called them.
        public T ExcludeFromTimeLimit<T>(Func<T> action) => _interpreter.ExcludeFromTimeLimit(action);

        public JsValue GetGlobal(string name) => Global.Get(name);

        public void SetGlobal(string name, JsValue value) => Global.Set(name, value);

        public NativeFunction CreateFunction(string name, NativeCall body, int length = 0) => Realm.CreateFunction(name, length, body);

        public JsObject CreateObject() => Realm.CreateObject();

        public JsArray CreateArray(IEnumerable<JsValue>? items = null) => Realm.CreateArray(items);

        public string Inspect(JsValue value) => ValueInspector.Inspect(value);

        public string ToDisplayString(JsValue value) => TypeConverter.ToString(Realm, value);

        // "Uncaught TypeError: x is not a function\n    at f (app.js:3:5)" for showing in a console.
        public static string FormatUncaught(JavaScriptException ex) =>
            "Uncaught " + (ex.JsStack ?? (ex.Value.IsString ? ex.Value.AsString : ValueInspector.Inspect(ex.Value)));
    }
}
