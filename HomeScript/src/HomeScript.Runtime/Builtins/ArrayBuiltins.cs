using System.Text;

namespace HomeScript.Runtime.Builtins
{
    // Array constructor plus the handful of Array.prototype methods the core language leans on
    // (push/pop for building lists, join/toString for string conversion). The full method set comes later.
    internal static class ArrayBuiltins
    {
        public static JsObject Install(Realm realm)
        {
            var proto = new JsArray(realm.ObjectPrototype);

            NativeFunction ctor = realm.CreateFunction("Array", 1,
                (thisValue, args) => Construct(realm, proto, args),
                (args, newTarget) => Construct(realm, proto, args));
            ObjectBuiltins.LinkConstructor(ctor, proto);
            realm.GlobalObject.DefineData("Array", ctor);

            realm.DefineMethod(ctor, "isArray", 1, (thisValue, args) => Realm.Arg(args, 0).As<JsArray>() is { } a && a is not JsArguments);

            realm.DefineMethod(proto, "push", 1, (thisValue, args) =>
            {
                JsObject o = TypeConverter.ToObject(realm, thisValue);
                if (o is JsArray array)
                {
                    foreach (JsValue v in args) array.Push(v);
                    return array.Length;
                }
                double len = Length(realm, o);
                foreach (JsValue v in args) o.Set(TypeConverter.ToPropertyKey(realm, len++), v);
                o.Set("length", len);
                return len;
            });

            realm.DefineMethod(proto, "pop", 0, (thisValue, args) =>
            {
                JsObject o = TypeConverter.ToObject(realm, thisValue);
                double len = Length(realm, o);
                if (len == 0)
                {
                    o.Set("length", 0);
                    return JsValue.Undefined;
                }
                string key = TypeConverter.ToPropertyKey(realm, len - 1);
                JsValue last = o.Get(key);
                o.Delete(key);
                o.Set("length", len - 1);
                return last;
            });

            realm.DefineMethod(proto, "join", 1, (thisValue, args) =>
            {
                JsObject o = TypeConverter.ToObject(realm, thisValue);
                string sep = Realm.Arg(args, 0).IsUndefined ? "," : TypeConverter.ToString(realm, Realm.Arg(args, 0));
                return Join(realm, o, sep);
            });

            realm.DefineMethod(proto, "toString", 0, (thisValue, args) =>
            {
                JsObject o = TypeConverter.ToObject(realm, thisValue);
                if (o.Get("join") is { IsObject: true } j && j.AsObject is JsFunction join) return join.Call(o, Array.Empty<JsValue>());
                return ObjectBuiltins.ObjectToString(realm, o);
            });

            return proto;
        }

        private static JsValue Construct(Realm realm, JsObject proto, JsValue[] args)
        {
            if (args.Length == 1 && args[0].IsNumber)
            {
                double n = args[0].AsNumber;
                if (n < 0 || n != Math.Floor(n) || n > uint.MaxValue - 1) throw realm.RangeError("Invalid array length");
                var sized = new JsArray(proto);
                sized.Set("length", n);
                return sized;
            }
            return new JsArray(proto, args);
        }

        public static double Length(Realm realm, JsObject o)
        {
            if (o is JsArray a) return a.Length;
            double len = TypeConverter.ToIntegerOrInfinity(realm, o.Get("length"));
            return Math.Clamp(len, 0, 9007199254740991);
        }

        // Guards against cycles ([a] where a contains itself) the way browsers do: the inner occurrence becomes "".
        [ThreadStatic] private static HashSet<JsObject>? _joining;

        public static string Join(Realm realm, JsObject o, string separator)
        {
            _joining ??= new HashSet<JsObject>(ReferenceEqualityComparer.Instance);
            if (!_joining.Add(o)) return string.Empty;
            try
            {
                double len = Length(realm, o);
                var sb = new StringBuilder();
                for (uint i = 0; i < len; i++)
                {
                    if (i > 0) sb.Append(separator);
                    JsValue v = o.GetIndex(i);
                    if (!v.IsNullish) sb.Append(TypeConverter.ToString(realm, v));
                }
                return sb.ToString();
            }
            finally
            {
                _joining.Remove(o);
            }
        }
    }
}
