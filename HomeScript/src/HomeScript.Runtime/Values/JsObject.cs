namespace HomeScript.Runtime
{
    // An ordinary JavaScript object: own properties in insertion order plus a prototype link.
    // Exotic objects (arrays, string wrappers, arguments) override the virtual "own property" methods.
    public class JsObject
    {
        private OrderedDictionary<string, PropertyDescriptor>? _properties;

        public JsObject? Prototype { get; set; }
        public bool Extensible { get; set; } = true;

        public JsObject(JsObject? prototype)
        {
            Prototype = prototype;
        }

        // Used by Object.prototype.toString: [object Array], [object Function], ...
        public virtual string ClassName => "Object";

        protected int OwnPropertyCount => _properties?.Count ?? 0;

        // ------------------------------------------------------------------ own properties

        public virtual PropertyDescriptor? GetOwnProperty(string key)
        {
            if (_properties != null && _properties.TryGetValue(key, out PropertyDescriptor? desc)) return desc;
            return null;
        }

        // Adds or replaces an own property, honouring non-configurable properties and non-extensible objects.
        public virtual bool DefineOwnProperty(string key, PropertyDescriptor descriptor)
        {
            PropertyDescriptor? existing = GetOwnProperty(key);
            if (existing == null)
            {
                if (!Extensible) return false;
                _properties ??= new OrderedDictionary<string, PropertyDescriptor>(StringComparer.Ordinal);
                _properties[key] = descriptor;
                return true;
            }
            if (!existing.Configurable)
            {
                // A non-configurable data property may still change value if it is writable
                if (!existing.IsAccessor && !descriptor.IsAccessor && existing.Writable)
                {
                    existing.Value = descriptor.Value;
                    if (!descriptor.Writable) existing.Flags &= ~PropertyFlags.Writable;
                    return true;
                }
                return false;
            }
            _properties![key] = descriptor;
            return true;
        }

        public virtual bool Delete(string key)
        {
            PropertyDescriptor? existing = GetOwnProperty(key);
            if (existing == null) return true;
            if (!existing.Configurable) return false;
            _properties!.Remove(key);
            return true;
        }

        // Own keys in spec order: integer-like keys ascending, then other strings in insertion order.
        public virtual IEnumerable<string> OwnKeys()
        {
            if (_properties == null) return Array.Empty<string>();
            List<string>? indices = null;
            var others = new List<string>(_properties.Count);
            foreach (string key in _properties.Keys)
            {
                if (TypeConverter.TryGetArrayIndex(key, out _)) (indices ??= new List<string>()).Add(key);
                else others.Add(key);
            }
            if (indices == null) return others;
            indices.Sort((a, b) => uint.Parse(a).CompareTo(uint.Parse(b)));
            indices.AddRange(others);
            return indices;
        }

        // ------------------------------------------------------------------ property access (with prototype chain)

        public PropertyDescriptor? FindProperty(string key)
        {
            for (JsObject? o = this; o != null; o = o.Prototype)
            {
                PropertyDescriptor? desc = o.GetOwnProperty(key);
                if (desc != null) return desc;
            }
            return null;
        }

        public bool HasProperty(string key) => FindProperty(key) != null;

        public bool HasOwnProperty(string key) => GetOwnProperty(key) != null;

        public JsValue Get(string key) => Get(key, this);

        public virtual JsValue Get(string key, JsValue receiver)
        {
            PropertyDescriptor? desc = FindProperty(key);
            if (desc == null) return JsValue.Undefined;
            if (!desc.IsAccessor) return desc.Value;
            return desc.Getter == null ? JsValue.Undefined : desc.Getter.Call(receiver, Array.Empty<JsValue>());
        }

        public bool Set(string key, JsValue value) => Set(key, value, this);

        // OrdinarySet: returns false when the assignment is refused (read-only, setter-less accessor, not extensible).
        public virtual bool Set(string key, JsValue value, JsValue receiver)
        {
            PropertyDescriptor? own = GetOwnProperty(key);
            if (own != null && !own.IsAccessor && ReferenceEquals(receiver.As<JsObject>(), this))
            {
                if (!own.Writable) return false;
                own.Value = value;
                return true;
            }

            PropertyDescriptor? desc = own ?? Prototype?.FindProperty(key);
            if (desc != null)
            {
                if (desc.IsAccessor)
                {
                    if (desc.Setter == null) return false;
                    desc.Setter.Call(receiver, new[] { value });
                    return true;
                }
                if (!desc.Writable) return false;
            }

            if (!receiver.IsObject) return false;
            JsObject target = receiver.AsObject;
            PropertyDescriptor? existing = target.GetOwnProperty(key);
            if (existing != null)
            {
                if (existing.IsAccessor || !existing.Writable) return false;
                existing.Value = value;
                return true;
            }
            return target.DefineOwnProperty(key, new PropertyDescriptor(value));
        }

        // Fast paths for integer keys; arrays override these to skip string conversion.
        public virtual JsValue GetIndex(uint index) => Get(TypeConverter.IndexToString(index));
        public virtual bool SetIndex(uint index, JsValue value) => Set(TypeConverter.IndexToString(index), value);

        // ------------------------------------------------------------------ helpers for built-in setup

        public void DefineData(string key, JsValue value, PropertyFlags flags = PropertyFlags.Hidden) =>
            DefineOwnProperty(key, new PropertyDescriptor(value, flags));

        public void DefineAccessor(string key, JsFunction? getter, JsFunction? setter, PropertyFlags flags = PropertyFlags.Configurable) =>
            DefineOwnProperty(key, new PropertyDescriptor(getter, setter, flags));

        public override string ToString() => $"[object {ClassName}]";
    }
}
