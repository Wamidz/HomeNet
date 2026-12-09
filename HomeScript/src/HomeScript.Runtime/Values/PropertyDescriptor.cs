namespace HomeScript.Runtime
{
    [Flags]
    public enum PropertyFlags : byte
    {
        None = 0,
        Writable = 1,
        Enumerable = 2,
        Configurable = 4,

        // Normal assignment-created property
        All = Writable | Enumerable | Configurable,
        // Built-in methods: writable and configurable but hidden from for-in
        Hidden = Writable | Configurable
    }

    // One own property: either a data property (Value) or an accessor (Getter/Setter).
    public sealed class PropertyDescriptor
    {
        public JsValue Value;
        public JsFunction? Getter;
        public JsFunction? Setter;
        public PropertyFlags Flags;

        public PropertyDescriptor(JsValue value, PropertyFlags flags = PropertyFlags.All)
        {
            Value = value;
            Flags = flags;
        }

        public PropertyDescriptor(JsFunction? getter, JsFunction? setter, PropertyFlags flags = PropertyFlags.Enumerable | PropertyFlags.Configurable)
        {
            Getter = getter;
            Setter = setter;
            Flags = flags & ~PropertyFlags.Writable;
            IsAccessor = true;
        }

        public bool IsAccessor { get; }
        public bool Writable => (Flags & PropertyFlags.Writable) != 0;
        public bool Enumerable => (Flags & PropertyFlags.Enumerable) != 0;
        public bool Configurable => (Flags & PropertyFlags.Configurable) != 0;
    }
}
