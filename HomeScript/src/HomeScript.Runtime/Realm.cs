using HomeScript.Runtime.Builtins;

namespace HomeScript.Runtime
{
    public enum ErrorType
    {
        Error,
        TypeError,
        RangeError,
        ReferenceError,
        SyntaxError,
        EvalError,
        URIError
    }

    // Error instances: an ordinary object whose class is "Error" (for Object.prototype.toString and inspection).
    public sealed class JsError : JsObject
    {
        public JsError(JsObject? prototype) : base(prototype)
        {
        }

        public override string ClassName => "Error";
    }

    // The set of intrinsic objects (prototypes, constructors, the global object) that scripts in one engine share.
    public sealed class Realm
    {
        public JsObject ObjectPrototype { get; }
        public JsObject FunctionPrototype { get; }
        public JsObject ArrayPrototype { get; private set; } = null!;
        public JsObject StringPrototype { get; private set; } = null!;
        public JsObject NumberPrototype { get; private set; } = null!;
        public JsObject BooleanPrototype { get; private set; } = null!;
        public JsObject ErrorPrototype { get; private set; } = null!;
        public JsObject GlobalObject { get; }

        private readonly Dictionary<ErrorType, JsObject> _errorPrototypes = new Dictionary<ErrorType, JsObject>();

        // Set by the interpreter so errors created anywhere get a "stack" property.
        internal Func<string>? StackTraceProvider { get; set; }

        // Compiles "new Function(params, body)"; installed by the interpreter.
        internal Func<string, string, JsValue>? DynamicFunctionFactory { get; set; }

        // Where console.log and friends send their output.
        public Action<ConsoleLevel, string> ConsoleOutput { get; set; } = (level, text) => Console.WriteLine(text);

        public Realm()
        {
            ObjectPrototype = new JsObject(null);
            FunctionPrototype = new NativeFunctionPrototype(this, ObjectPrototype);
            GlobalObject = new JsObject(ObjectPrototype);

            ObjectBuiltins.Install(this);
            FunctionBuiltins.Install(this);
            ArrayPrototype = ArrayBuiltins.Install(this);
            (StringPrototype, NumberPrototype, BooleanPrototype) = PrimitiveBuiltins.Install(this);
            ErrorPrototype = ErrorBuiltins.Install(this, _errorPrototypes);
            GlobalBuiltins.Install(this);
        }

        public JsObject GetErrorPrototype(ErrorType type) => _errorPrototypes[type];

        // ------------------------------------------------------------------ factories

        public JsObject CreateObject() => new JsObject(ObjectPrototype);

        public JsArray CreateArray(IEnumerable<JsValue>? items = null) =>
            items == null ? new JsArray(ArrayPrototype) : new JsArray(ArrayPrototype, items);

        public NativeFunction CreateFunction(string name, int length, NativeCall call, NativeConstruct? construct = null) =>
            new NativeFunction(this, name, length, call, construct);

        // Adds a non-enumerable method, the way built-in methods are defined.
        public NativeFunction DefineMethod(JsObject target, string name, int length, NativeCall call)
        {
            NativeFunction fn = CreateFunction(name, length, call);
            target.DefineData(name, fn);
            return fn;
        }

        public JsError CreateError(ErrorType type, string message, JsObject? prototype = null)
        {
            var error = new JsError(prototype ?? _errorPrototypes[type]);
            if (message.Length > 0) error.DefineData("message", message);
            string header = message.Length > 0 ? $"{type}: {message}" : type.ToString();
            if (prototype != null && prototype.Get("name") is { IsString: true } n)
            {
                header = message.Length > 0 ? $"{n.AsString}: {message}" : n.AsString;
            }
            string trace = StackTraceProvider?.Invoke() ?? string.Empty;
            error.DefineData("stack", trace.Length > 0 ? header + "\n" + trace : header);
            return error;
        }

        public JavaScriptException Throw(ErrorType type, string message) => new JavaScriptException(CreateError(type, message));

        public JavaScriptException TypeError(string message) => Throw(ErrorType.TypeError, message);
        public JavaScriptException RangeError(string message) => Throw(ErrorType.RangeError, message);
        public JavaScriptException ReferenceError(string message) => Throw(ErrorType.ReferenceError, message);
        public JavaScriptException SyntaxError(string message) => Throw(ErrorType.SyntaxError, message);

        // Helpers used by built-ins
        public static JsValue Arg(JsValue[] args, int index) => index < args.Length ? args[index] : JsValue.Undefined;

        public JsFunction RequireFunction(JsValue value, string what)
        {
            if (value.IsObject && value.AsObject is JsFunction fn) return fn;
            throw TypeError($"{what} is not a function");
        }
    }

    public enum ConsoleLevel
    {
        Log,
        Info,
        Warn,
        Error,
        Debug
    }

    // Function.prototype is itself callable (it accepts anything and returns undefined).
    internal sealed class NativeFunctionPrototype : JsFunction
    {
        public NativeFunctionPrototype(Realm realm, JsObject objectPrototype) : base(realm, objectPrototype)
        {
        }

        public override JsValue Call(JsValue thisValue, JsValue[] arguments) => JsValue.Undefined;
    }
}
