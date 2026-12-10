namespace HomeScript.Runtime
{
    // Base class for every callable object.
    public abstract class JsFunction : JsObject
    {
        public Realm Realm { get; }

        protected JsFunction(Realm realm, JsObject? prototype) : base(prototype)
        {
            Realm = realm;
        }

        public override string ClassName => "Function";

        public abstract JsValue Call(JsValue thisValue, JsValue[] arguments);

        public virtual bool IsConstructor => false;

        public virtual JsValue Construct(JsValue[] arguments, JsObject newTarget)
        {
            throw Realm.TypeError($"{DisplayName} is not a constructor");
        }

        public string DisplayName
        {
            get
            {
                PropertyDescriptor? desc = GetOwnProperty("name");
                string name = desc != null && !desc.IsAccessor && desc.Value.IsString ? desc.Value.AsString : string.Empty;
                return name.Length == 0 ? "anonymous" : name;
            }
        }

        protected void DefineNameAndLength(string name, int length)
        {
            DefineData("length", length, PropertyFlags.Configurable);
            DefineData("name", name, PropertyFlags.Configurable);
        }
    }

    public delegate JsValue NativeCall(JsValue thisValue, JsValue[] arguments);

    public delegate JsValue NativeConstruct(JsValue[] arguments, JsObject newTarget);

    // A function implemented in C#. Optionally constructible (new X()).
    public sealed class NativeFunction : JsFunction
    {
        private readonly NativeCall _call;
        private readonly NativeConstruct? _construct;

        public NativeFunction(Realm realm, string name, int length, NativeCall call, NativeConstruct? construct = null)
            : base(realm, realm.FunctionPrototype)
        {
            _call = call;
            _construct = construct;
            DefineNameAndLength(name, length);
        }

        public override JsValue Call(JsValue thisValue, JsValue[] arguments) => _call(thisValue, arguments);

        // Set on the built-in iterator next() methods so iteration can skip creating result objects.
        internal string? IntrinsicNextKind { get; set; }

        public override bool IsConstructor => _construct != null;

        public override JsValue Construct(JsValue[] arguments, JsObject newTarget) =>
            _construct != null ? _construct(arguments, newTarget) : base.Construct(arguments, newTarget);

        public override string ToString() => $"function {DisplayName}() {{ [native code] }}";
    }

    // Result of Function.prototype.bind.
    public sealed class BoundFunction : JsFunction
    {
        public JsFunction Target { get; }
        public JsValue BoundThis { get; }
        public JsValue[] BoundArguments { get; }

        public BoundFunction(Realm realm, JsFunction target, JsValue boundThis, JsValue[] boundArguments)
            : base(realm, target.Prototype)
        {
            Target = target;
            BoundThis = boundThis;
            BoundArguments = boundArguments;

            double targetLength = target.Get("length") is { IsNumber: true } len ? len.AsNumber : 0;
            DefineNameAndLength("bound " + (target.Get("name") is { IsString: true } n ? n.AsString : string.Empty),
                (int)Math.Max(0, targetLength - boundArguments.Length));
        }

        private JsValue[] Combine(JsValue[] arguments)
        {
            if (BoundArguments.Length == 0) return arguments;
            var all = new JsValue[BoundArguments.Length + arguments.Length];
            BoundArguments.CopyTo(all, 0);
            arguments.CopyTo(all, BoundArguments.Length);
            return all;
        }

        public override JsValue Call(JsValue thisValue, JsValue[] arguments) => Target.Call(BoundThis, Combine(arguments));

        public override bool IsConstructor => Target.IsConstructor;

        public override JsValue Construct(JsValue[] arguments, JsObject newTarget) =>
            Target.Construct(Combine(arguments), ReferenceEquals(newTarget, this) ? Target : newTarget);
    }

    // Wrapper objects for primitives: new String("x"), and the receiver when calling methods on primitives in sloppy code.
    public sealed class JsPrimitiveObject : JsObject
    {
        public JsValue PrimitiveValue { get; }

        public JsPrimitiveObject(JsObject? prototype, JsValue primitive) : base(prototype)
        {
            PrimitiveValue = primitive;
        }

        public override string ClassName => PrimitiveValue.Type switch
        {
            JsValueType.String => "String",
            JsValueType.Number => "Number",
            JsValueType.Symbol => "Symbol",
            _ => "Boolean"
        };

        public override PropertyDescriptor? GetOwnProperty(string key)
        {
            if (PrimitiveValue.IsString)
            {
                string s = PrimitiveValue.AsString;
                if (key == "length") return new PropertyDescriptor(s.Length, PropertyFlags.None);
                if (TypeConverter.TryGetArrayIndex(key, out uint index) && index < s.Length)
                {
                    return new PropertyDescriptor(s[(int)index].ToString(), PropertyFlags.Enumerable);
                }
            }
            return base.GetOwnProperty(key);
        }

        public override IEnumerable<string> OwnKeys()
        {
            if (!PrimitiveValue.IsString) return base.OwnKeys();
            int n = PrimitiveValue.AsString.Length;
            return Enumerable.Range(0, n).Select(i => TypeConverter.IndexToString((uint)i)).Append("length").Concat(base.OwnKeys());
        }
    }

    // The arguments object: an array-like with Object.prototype as its prototype.
    public sealed class JsArguments : JsArray
    {
        public JsArguments(JsObject objectPrototype, JsValue[] values) : base(objectPrototype, values)
        {
        }

        public override string ClassName => "Arguments";
    }
}
