using HomeScript.Syntax;
using HomeScript.Text;

namespace HomeScript.Runtime.Interpreter
{
    internal enum FunctionKind
    {
        Normal,   // function declarations and expressions: callable and constructible, own "prototype"
        Arrow,    // lexical this/arguments, not constructible
        Method    // object literal methods and accessors: not constructible
    }

    // A function written in JavaScript: its AST, the scope it closed over, and the source it came from.
    internal sealed class ScriptFunction : JsFunction
    {
        private bool _prototypeCreated;

        public JsInterpreter Interpreter { get; }
        public FunctionKind Kind { get; }
        public IReadOnlyList<Parameter> Parameters { get; }
        public Node Body { get; }                 // BlockStatement, or an Expression for concise arrows
        public Environment Scope { get; }
        public bool Strict { get; }
        public SourceText Source { get; }
        public TextSpan SourceSpan { get; }
        public FunctionScopeInfo Info { get; }
        public bool HasSimpleParameters { get; }

        public ScriptFunction(JsInterpreter interpreter, FunctionKind kind, string name, IReadOnlyList<Parameter> parameters,
            Node body, Environment scope, bool strict, SourceText source, TextSpan sourceSpan, FunctionScopeInfo info)
            : base(interpreter.Realm, interpreter.Realm.FunctionPrototype)
        {
            Interpreter = interpreter;
            Kind = kind;
            Parameters = parameters;
            Body = body;
            Scope = scope;
            Strict = strict;
            Source = source;
            SourceSpan = sourceSpan;
            Info = info;
            HasSimpleParameters = parameters.All(p => p.Default == null && !p.IsRest);

            int length = 0;
            foreach (Parameter p in parameters)
            {
                if (p.Default != null || p.IsRest) break;
                length++;
            }
            DefineNameAndLength(name, length);
            _prototypeCreated = kind != FunctionKind.Normal;
        }

        public string Name => DisplayName;

        public override JsValue Call(JsValue thisValue, JsValue[] arguments) =>
            Interpreter.CallFunction(this, thisValue, arguments, null);

        public override bool IsConstructor => Kind == FunctionKind.Normal;

        public override JsValue Construct(JsValue[] arguments, JsObject newTarget)
        {
            if (!IsConstructor) return base.Construct(arguments, newTarget);
            JsValue protoValue = newTarget.Get("prototype");
            JsObject proto = protoValue.IsObject ? protoValue.AsObject : Realm.ObjectPrototype;
            var instance = new JsObject(proto);
            JsValue result = Interpreter.CallFunction(this, instance, arguments, newTarget);
            return result.IsObject ? result : instance;
        }

        // The "prototype" object is created on first use: most functions are never used as constructors.
        private void EnsurePrototype()
        {
            if (_prototypeCreated) return;
            _prototypeCreated = true;
            JsObject proto = Realm.CreateObject();
            proto.DefineData("constructor", this);
            base.DefineOwnProperty("prototype", new PropertyDescriptor(proto, PropertyFlags.Writable));
        }

        public override PropertyDescriptor? GetOwnProperty(string key)
        {
            if (!_prototypeCreated && key == "prototype") EnsurePrototype();
            return base.GetOwnProperty(key);
        }

        public override bool DefineOwnProperty(string key, PropertyDescriptor descriptor)
        {
            if (!_prototypeCreated && key == "prototype") EnsurePrototype();
            return base.DefineOwnProperty(key, descriptor);
        }

        public override bool Delete(string key)
        {
            if (!_prototypeCreated && key == "prototype") EnsurePrototype();
            return base.Delete(key);
        }

        public override IEnumerable<string> OwnKeys()
        {
            EnsurePrototype();
            return base.OwnKeys();
        }

        public override string ToString() => Source.GetText(SourceSpan);
    }
}
