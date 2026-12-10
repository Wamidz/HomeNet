namespace HomeScript.Runtime.Builtins
{
    // Symbol(), Symbol.for/keyFor, the well-known symbols and Symbol.prototype.
    internal static class SymbolBuiltins
    {
        public static void Install(Realm realm)
        {
            var proto = new JsObject(realm.ObjectPrototype);
            realm.SymbolPrototype = proto;

            NativeFunction ctor = realm.DefineConstructor("Symbol", 0, proto,
                (thisValue, args) =>
                {
                    JsValue d = Realm.Arg(args, 0);
                    return new JsSymbol(d.IsUndefined ? null : TypeConverter.ToString(realm, d));
                },
                (args, newTarget) => throw realm.TypeError("Symbol is not a constructor"));

            foreach ((string name, JsSymbol symbol) in JsSymbol.WellKnown)
            {
                ctor.DefineData(name, symbol, PropertyFlags.None);
            }

            realm.DefineMethod(ctor, "for", 1, (t, args) => JsSymbol.For(TypeConverter.ToString(realm, Realm.Arg(args, 0))));
            realm.DefineMethod(ctor, "keyFor", 1, (t, args) =>
            {
                JsValue s = Realm.Arg(args, 0);
                if (!s.IsSymbol) throw realm.TypeError($"{Realm.Describe(s)} is not a symbol");
                return s.AsSymbol.IsRegistered ? s.AsSymbol.Description! : JsValue.Undefined;
            });

            realm.DefineMethod(proto, "toString", 0, (t, args) => ThisSymbol(realm, t).ToString());
            realm.DefineMethod(proto, "valueOf", 0, (t, args) => ThisSymbol(realm, t));
            realm.DefineGetter(proto, "description", (t, args) => ThisSymbol(realm, t).Description is { } d ? d : JsValue.Undefined);
            NativeFunction toPrimitive = realm.CreateFunction("[Symbol.toPrimitive]", 1, (t, args) => ThisSymbol(realm, t));
            proto.DefineData(JsSymbol.ToPrimitive, toPrimitive, PropertyFlags.Configurable);
            proto.DefineData(JsSymbol.ToStringTag, "Symbol", PropertyFlags.Configurable);
        }

        private static JsSymbol ThisSymbol(Realm realm, JsValue thisValue)
        {
            if (thisValue.IsSymbol) return thisValue.AsSymbol;
            if (thisValue.IsObject && thisValue.AsObject is JsPrimitiveObject { PrimitiveValue.IsSymbol: true } p) return p.PrimitiveValue.AsSymbol;
            throw realm.TypeError("Symbol.prototype method called on incompatible receiver");
        }
    }
}
