using System.Runtime.CompilerServices;

namespace HomeScript.Runtime
{
    public enum JsValueType : byte
    {
        Undefined,
        Null,
        Boolean,
        Number,
        String,
        Symbol,
        Object
    }

    // A JavaScript value. A small struct: numbers and booleans live in _number, strings and objects in _ref,
    // so passing values around doesn't allocate.
    public readonly struct JsValue : IEquatable<JsValue>
    {
        private readonly object? _ref;
        private readonly double _number;
        public JsValueType Type { get; }

        private JsValue(JsValueType type, double number, object? reference)
        {
            Type = type;
            _number = number;
            _ref = reference;
        }

        public static readonly JsValue Undefined = default;
        public static readonly JsValue Null = new JsValue(JsValueType.Null, 0, null);
        public static readonly JsValue True = new JsValue(JsValueType.Boolean, 1, null);
        public static readonly JsValue False = new JsValue(JsValueType.Boolean, 0, null);
        public static readonly JsValue NaN = new JsValue(JsValueType.Number, double.NaN, null);
        public static readonly JsValue Zero = new JsValue(JsValueType.Number, 0, null);
        // Array hole marker: reads as undefined but lets JsArray tell "missing" from "set to undefined".
        private static readonly object HoleMarker = new object();
        internal static readonly JsValue Hole = new JsValue(JsValueType.Undefined, 0, HoleMarker);
        internal bool IsHole => ReferenceEquals(_ref, HoleMarker);

        public static readonly JsValue EmptyString = new JsValue(JsValueType.String, 0, string.Empty);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static JsValue FromNumber(double value) => new JsValue(JsValueType.Number, value, null);
        public static JsValue FromBoolean(bool value) => value ? True : False;
        public static JsValue FromString(string value) => new JsValue(JsValueType.String, 0, value);
        public static JsValue FromObject(JsObject value) => new JsValue(JsValueType.Object, 0, value);
        public static JsValue FromSymbol(JsSymbol value) => new JsValue(JsValueType.Symbol, 0, value);

        public static implicit operator JsValue(double value) => FromNumber(value);
        public static implicit operator JsValue(int value) => FromNumber(value);
        public static implicit operator JsValue(bool value) => FromBoolean(value);
        public static implicit operator JsValue(string value) => FromString(value);
        public static implicit operator JsValue(JsObject value) => value == null ? Null : FromObject(value);
        public static implicit operator JsValue(JsSymbol value) => FromSymbol(value);

        public bool IsUndefined => Type == JsValueType.Undefined;
        public bool IsNull => Type == JsValueType.Null;
        public bool IsNullish => Type <= JsValueType.Null;
        public bool IsBoolean => Type == JsValueType.Boolean;
        public bool IsNumber => Type == JsValueType.Number;
        public bool IsString => Type == JsValueType.String;
        public bool IsSymbol => Type == JsValueType.Symbol;
        public bool IsObject => Type == JsValueType.Object;
        public bool IsFunction => _ref is JsFunction;

        public bool AsBoolean => _number != 0;
        public double AsNumber => _number;
        public string AsString => (string)_ref!;
        public JsObject AsObject => (JsObject)_ref!;
        public JsSymbol AsSymbol => (JsSymbol)_ref!;
        public JsFunction? AsFunction => _ref as JsFunction;
        public T? As<T>() where T : JsObject => _ref as T;

        // SameValueZero-ish structural equality for C# collections; JS equality lives in Operators.
        public bool Equals(JsValue other)
        {
            if (Type != other.Type) return false;
            return Type switch
            {
                JsValueType.Undefined or JsValueType.Null => true,
                JsValueType.Boolean => _number == other._number,
                JsValueType.Number => _number.Equals(other._number),
                JsValueType.String => string.Equals(AsString, other.AsString, StringComparison.Ordinal),
                _ => ReferenceEquals(_ref, other._ref)
            };
        }

        public override bool Equals(object? obj) => obj is JsValue v && Equals(v);

        public override int GetHashCode() => Type switch
        {
            JsValueType.Number => _number.GetHashCode(),
            JsValueType.Boolean => _number.GetHashCode(),
            JsValueType.String or JsValueType.Object or JsValueType.Symbol => _ref!.GetHashCode(),
            _ => (int)Type
        };

        public static bool operator ==(JsValue a, JsValue b) => a.Equals(b);
        public static bool operator !=(JsValue a, JsValue b) => !a.Equals(b);

        // Debug view; scripts see TypeConverter.ToString instead.
        public override string ToString() => Type switch
        {
            JsValueType.Undefined => "undefined",
            JsValueType.Null => "null",
            JsValueType.Boolean => AsBoolean ? "true" : "false",
            JsValueType.Number => NumberFormatter.ToJsString(_number),
            JsValueType.String => AsString,
            _ => _ref!.ToString() ?? "[object]"
        };
    }
}
