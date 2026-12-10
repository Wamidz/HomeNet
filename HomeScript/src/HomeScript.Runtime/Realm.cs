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
        URIError,
        AggregateError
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
        public JsObject SymbolPrototype { get; internal set; } = null!;
        public JsObject IteratorPrototype { get; internal set; } = null!;
        public JsObject ArrayIteratorPrototype { get; internal set; } = null!;
        public JsObject RegExpPrototype { get; internal set; } = null!;
        public JsObject DatePrototype { get; internal set; } = null!;
        public JsObject PromisePrototype { get; internal set; } = null!;
        public JsFunction PromiseConstructor { get; internal set; } = null!;
        public JsObject MapPrototype { get; internal set; } = null!;
        public JsObject SetPrototype { get; internal set; } = null!;
        public JsObject ArrayBufferPrototype { get; internal set; } = null!;
        public JsFunction ArrayConstructor { get; internal set; } = null!;
        public JsObject GlobalObject { get; }

        // Intrinsics the interpreter compares against for fast paths (array iteration, regexp exec).
        internal JsFunction ArrayValuesFunction { get; set; } = null!;
        internal JsFunction ArrayIteratorNext { get; set; } = null!;
        internal JsFunction StringIteratorFunction { get; set; } = null!;
        internal JsFunction RegExpExecFunction { get; set; } = null!;

        // RegExp.$1-$9, RegExp.lastMatch and friends (Annex B legacy statics)
        internal RegExpLegacyState RegExpLegacy { get; } = new RegExpLegacyState();

        // Named intrinsics for built-ins that need each other's objects (%TypedArray%, ...)
        internal Dictionary<string, JsObject> Intrinsics { get; } = new Dictionary<string, JsObject>(StringComparer.Ordinal);

        // Pending promise jobs (microtasks). The interpreter drains them after each top-level script or host call.
        private readonly Queue<Action> _jobs = new Queue<Action>();
        private readonly List<JsPromise> _unhandledRejections = new List<JsPromise>();

        private readonly Dictionary<ErrorType, JsObject> _errorPrototypes = new Dictionary<ErrorType, JsObject>();

        // Set by the interpreter so errors created anywhere get a "stack" property.
        internal Func<string>? StackTraceProvider { get; set; }

        // Compiles "new Function(params, body)"; installed by the interpreter.
        internal Func<string, string, JsValue>? DynamicFunctionFactory { get; set; }

        // Where console.log and friends send their output.
        public Action<ConsoleLevel, string> ConsoleOutput { get; set; } = (level, text) => Console.WriteLine(text);

        // Called for a promise that was rejected and still had no handler once the job queue drained.
        // The default prints "Uncaught (in promise) ..." to the console like browsers do.
        public Action<JsValue>? UnhandledRejection { get; set; }

        public Realm()
        {
            ObjectPrototype = new JsObject(null);
            FunctionPrototype = new NativeFunctionPrototype(this, ObjectPrototype);
            GlobalObject = new JsObject(ObjectPrototype);

            ObjectBuiltins.Install(this);
            FunctionBuiltins.Install(this);
            SymbolBuiltins.Install(this);
            IteratorBuiltins.Install(this);
            ArrayPrototype = ArrayBuiltins.Install(this);
            (StringPrototype, NumberPrototype, BooleanPrototype) = PrimitiveBuiltins.Install(this);
            StringBuiltins.Install(this);
            NumberBuiltins.Install(this);
            ErrorPrototype = ErrorBuiltins.Install(this, _errorPrototypes);
            MathBuiltins.Install(this);
            JsonBuiltins.Install(this);
            DateBuiltins.Install(this);
            RegExpBuiltins.Install(this);
            PromiseBuiltins.Install(this);
            CollectionBuiltins.Install(this);
            TypedArrayBuiltins.Install(this);
            ReflectBuiltins.Install(this);
            GlobalBuiltins.Install(this);
        }

        // ------------------------------------------------------------------ jobs (microtasks)

        public void EnqueueJob(Action job) => _jobs.Enqueue(job);

        public bool HasPendingJobs => _jobs.Count > 0;

        // Runs queued jobs until the queue is empty (jobs may queue more), then reports unhandled rejections.
        public void RunJobs()
        {
            while (_jobs.Count > 0)
            {
                Action job = _jobs.Dequeue();
                job();
            }
            if (_unhandledRejections.Count == 0) return;
            JsPromise[] pending = _unhandledRejections.ToArray();
            _unhandledRejections.Clear();
            foreach (JsPromise p in pending)
            {
                if (p.IsHandled) continue;
                if (UnhandledRejection != null) UnhandledRejection(p.Result);
                else ConsoleOutput(ConsoleLevel.Error, "Uncaught (in promise) " + DescribeThrown(p.Result));
            }
        }

        internal void TrackRejection(JsPromise promise, bool handled)
        {
            if (handled) _unhandledRejections.Remove(promise);
            else _unhandledRejections.Add(promise);
        }

        // ------------------------------------------------------------------ catching throws inside built-ins

        // True for exceptions that represent a JavaScript throw (catchable by try/catch and promise reactions).
        public static bool IsCatchable(Exception ex) => ex is JavaScriptException || ex is JsErrorSignal;

        // The thrown JS value for a catchable exception.
        public JsValue ThrownValue(Exception ex) => ex switch
        {
            JavaScriptException js => js.Value,
            JsErrorSignal signal => CreateError(signal.ErrorType, signal.Message),
            _ => throw new InvalidOperationException("Not a JavaScript exception", ex)
        };

        public static string DescribeThrown(JsValue value)
        {
            if (value.IsObject && value.AsObject is JsError e && e.GetOwnProperty("stack") is { IsAccessor: false, Value.IsString: true } stack)
            {
                return stack.Value.AsString;
            }
            return value.IsString ? value.AsString : ValueInspector.Inspect(value);
        }

        public JsObject GetErrorPrototype(ErrorType type) => _errorPrototypes[type];

        // The realm whose script is running on this thread (set by the interpreter for the duration of a host call).
        // Lets value-level code without a realm parameter run conversions that can call back into script.
        [ThreadStatic] internal static Realm? CurrentRealm;

        internal static Realm CurrentFor(JsObject o) => CurrentRealm ?? throw new InvalidOperationException("No script is running on this thread");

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

        public NativeFunction DefineMethod(JsObject target, JsSymbol key, int length, NativeCall call)
        {
            NativeFunction fn = CreateFunction(key.FunctionName, length, call);
            target.DefineData(key.Key, fn);
            return fn;
        }

        // Adds a configurable, non-enumerable getter (the shape of built-in accessors like RegExp.prototype.flags).
        public NativeFunction DefineGetter(JsObject target, string key, NativeCall getter, string? displayName = null)
        {
            NativeFunction fn = CreateFunction("get " + (displayName ?? key), 0, getter);
            target.DefineAccessor(key, fn, null, PropertyFlags.Configurable);
            return fn;
        }

        // Installs a constructor as a global and links it with its prototype.
        public NativeFunction DefineConstructor(string name, int length, JsObject prototype, NativeCall call, NativeConstruct construct)
        {
            NativeFunction ctor = CreateFunction(name, length, call, construct);
            ctor.DefineData("prototype", prototype, PropertyFlags.None);
            prototype.DefineData("constructor", ctor);
            GlobalObject.DefineData(name, ctor);
            return ctor;
        }

        // get [Symbol.species]() { return this; }
        public void DefineSpeciesGetter(JsFunction ctor) =>
            ctor.DefineAccessor(JsSymbol.Species.Key, CreateFunction("get [Symbol.species]", 0, (t, a) => t), null, PropertyFlags.Configurable);

        // The prototype an instance should get when constructed through newTarget (subclass-friendly).
        public JsObject PrototypeFromConstructor(JsObject? newTarget, JsObject fallback)
        {
            if (newTarget == null) return fallback;
            JsValue p = newTarget.Get("prototype");
            return p.IsObject ? p.AsObject : fallback;
        }

        // Construct(F, args) with the constructor check.
        public JsValue Construct(JsValue constructor, params JsValue[] args)
        {
            if (!TypeConverter.IsConstructor(constructor)) throw TypeError($"{Describe(constructor)} is not a constructor");
            var fn = (JsFunction)constructor.AsObject;
            return fn.Construct(args, fn);
        }

        // Invoke(V, P, args): looks up a method on any value and calls it.
        public JsValue Invoke(JsValue target, string key, params JsValue[] args)
        {
            JsValue method = GetV(target, key);
            return RequireFunction(method, JsSymbol.DisplayKey(key)).Call(target, args);
        }

        // GetV: property read that also works on primitives (through their prototype).
        public JsValue GetV(JsValue value, string key)
        {
            if (value.IsObject) return value.AsObject.Get(key, value);
            return TypeConverter.ToObject(this, value).Get(key, value);
        }

        // GetMethod: undefined/null mean "no method", anything else must be callable.
        public JsFunction? GetMethod(JsValue value, string key)
        {
            JsValue m = GetV(value, key);
            if (m.IsNullish) return null;
            return RequireFunction(m, JsSymbol.DisplayKey(key));
        }

        // SpeciesConstructor(O, default)
        public JsValue SpeciesConstructor(JsObject o, JsFunction defaultConstructor)
        {
            JsValue c = o.Get("constructor");
            if (c.IsUndefined) return defaultConstructor;
            if (!c.IsObject) throw TypeError("object.constructor is not an object");
            JsValue s = c.AsObject.Get(JsSymbol.Species.Key);
            if (s.IsNullish) return defaultConstructor;
            if (TypeConverter.IsConstructor(s)) return s;
            throw TypeError("object.constructor[Symbol.species] is not a constructor");
        }

        // Set(O, P, V, true): a failed write throws instead of being ignored.
        public void SetOrThrow(JsObject o, string key, JsValue value)
        {
            if (!o.Set(key, value, o)) throw TypeError($"Cannot assign to read only property '{JsSymbol.DisplayKey(key)}' of object");
        }

        public void CreateDataPropertyOrThrow(JsObject o, string key, JsValue value)
        {
            if (!o.DefineOwnProperty(key, new PropertyDescriptor(value))) throw TypeError($"Cannot define property {JsSymbol.DisplayKey(key)}, object is not extensible");
        }

        public void DeleteOrThrow(JsObject o, string key)
        {
            if (!o.Delete(key)) throw TypeError($"Cannot delete property '{JsSymbol.DisplayKey(key)}' of object");
        }

        // A short description of a value for error messages ("undefined", "42", "#<Object>", "function foo").
        public static string Describe(JsValue v)
        {
            if (v.IsString) return "\"" + (v.AsString.Length > 30 ? v.AsString.Substring(0, 27) + "..." : v.AsString) + "\"";
            if (v.IsSymbol) return v.AsSymbol.ToString();
            if (!v.IsObject) return TypeConverter.ToStringNoObjects(v);
            if (v.AsObject is JsFunction f) return "function " + f.DisplayName;
            return "#<" + v.AsObject.ClassName + ">";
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

        public JsObject RequireObject(JsValue value, string what)
        {
            if (value.IsObject) return value.AsObject;
            throw TypeError($"{what} is not an object");
        }

        // RequireObjectCoercible for "this" in String.prototype methods.
        public JsValue RequireCoercible(JsValue value, string method)
        {
            if (value.IsNullish) throw TypeError($"{method} called on null or undefined");
            return value;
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
