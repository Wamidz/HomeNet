namespace HomeScript.Runtime.Interpreter
{
    // A variable binding in a declarative scope.
    internal sealed class Binding
    {
        public JsValue Value;
        public bool Mutable;
        public bool Initialized;   // false while in the temporal dead zone (let/const before their declaration)
        public bool Deletable;

        public Binding(JsValue value, bool mutable, bool initialized)
        {
            Value = value;
            Mutable = mutable;
            Initialized = initialized;
        }
    }

    // Scope chain node (ECMAScript "Environment Record"). Lookups walk Outer until a scope has the name.
    internal abstract class Environment
    {
        public Environment? Outer { get; }

        protected Environment(Environment? outer)
        {
            Outer = outer;
        }

        public abstract bool HasBinding(string name);
    }

    // Function bodies, blocks, catch clauses: names stored in a dictionary.
    internal class DeclarativeEnvironment : Environment
    {
        private Dictionary<string, Binding>? _bindings;

        public DeclarativeEnvironment(Environment? outer) : base(outer)
        {
        }

        public override bool HasBinding(string name) => _bindings != null && _bindings.ContainsKey(name);

        public Binding? TryGetBinding(string name) =>
            _bindings != null && _bindings.TryGetValue(name, out Binding? b) ? b : null;

        public Binding CreateBinding(string name, JsValue value, bool mutable, bool initialized)
        {
            _bindings ??= new Dictionary<string, Binding>(StringComparer.Ordinal);
            var binding = new Binding(value, mutable, initialized);
            _bindings[name] = binding;
            return binding;
        }

        // Declares "var"-style: keeps an existing binding (e.g. a parameter of the same name).
        public void DeclareVar(string name)
        {
            if (!HasBinding(name)) CreateBinding(name, JsValue.Undefined, mutable: true, initialized: true);
        }

        public bool DeleteBinding(string name)
        {
            Binding? b = TryGetBinding(name);
            if (b == null) return true;
            if (!b.Deletable) return false;
            _bindings!.Remove(name);
            return true;
        }

        // Per-iteration copy for "for (let i ...)" so each iteration's closures see their own i.
        public DeclarativeEnvironment CopyForIteration()
        {
            var copy = new DeclarativeEnvironment(Outer);
            if (_bindings != null)
            {
                foreach (KeyValuePair<string, Binding> kv in _bindings)
                {
                    copy.CreateBinding(kv.Key, kv.Value.Value, kv.Value.Mutable, kv.Value.Initialized);
                }
            }
            return copy;
        }
    }

    // The scope of a non-arrow function call: also holds "this" and the function itself.
    internal sealed class FunctionEnvironment : DeclarativeEnvironment
    {
        public JsValue ThisValue { get; }
        public ScriptFunction Function { get; }
        public JsObject? NewTarget { get; }

        public FunctionEnvironment(Environment? outer, ScriptFunction function, JsValue thisValue, JsObject? newTarget) : base(outer)
        {
            Function = function;
            ThisValue = thisValue;
            NewTarget = newTarget;
        }
    }

    // Names resolved as properties of an object: the global object, and "with (obj)" blocks.
    internal sealed class ObjectEnvironment : Environment
    {
        public JsObject BindingObject { get; }
        public bool IsWithEnvironment { get; }

        public ObjectEnvironment(JsObject bindingObject, bool isWith, Environment? outer) : base(outer)
        {
            BindingObject = bindingObject;
            IsWithEnvironment = isWith;
        }

        public override bool HasBinding(string name) => BindingObject.HasProperty(name);
    }
}
