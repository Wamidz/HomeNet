namespace HomeScript.Runtime.Builtins
{
    // String, Number and Boolean as conversion functions and wrapper constructors, with their prototypes'
    // toString/valueOf. String and Number methods (slice, toFixed, ...) arrive with the built-ins milestone.
    internal static class PrimitiveBuiltins
    {
        public static (JsObject, JsObject, JsObject) Install(Realm realm)
        {
            var stringProto = new JsPrimitiveObject(realm.ObjectPrototype, JsValue.EmptyString);
            var numberProto = new JsPrimitiveObject(realm.ObjectPrototype, JsValue.Zero);
            var booleanProto = new JsPrimitiveObject(realm.ObjectPrototype, JsValue.False);

            NativeFunction stringCtor = realm.CreateFunction("String", 1,
                (thisValue, args) => args.Length == 0 ? JsValue.EmptyString : args[0].IsSymbol ? args[0].AsSymbol.ToString() : TypeConverter.ToString(realm, args[0]),
                (args, newTarget) => new JsPrimitiveObject(realm.PrototypeFromConstructor(newTarget, stringProto), args.Length == 0 ? JsValue.EmptyString : TypeConverter.ToString(realm, args[0])));
            ObjectBuiltins.LinkConstructor(stringCtor, stringProto);
            realm.GlobalObject.DefineData("String", stringCtor);

            NativeFunction numberCtor = realm.CreateFunction("Number", 1,
                (thisValue, args) => args.Length == 0 ? 0 : TypeConverter.ToNumber(realm, args[0]),
                (args, newTarget) => new JsPrimitiveObject(realm.PrototypeFromConstructor(newTarget, numberProto), args.Length == 0 ? 0 : TypeConverter.ToNumber(realm, args[0])));
            ObjectBuiltins.LinkConstructor(numberCtor, numberProto);
            realm.GlobalObject.DefineData("Number", numberCtor);

            NativeFunction booleanCtor = realm.CreateFunction("Boolean", 1,
                (thisValue, args) => TypeConverter.ToBoolean(Realm.Arg(args, 0)),
                (args, newTarget) => new JsPrimitiveObject(realm.PrototypeFromConstructor(newTarget, booleanProto), TypeConverter.ToBoolean(Realm.Arg(args, 0))));
            ObjectBuiltins.LinkConstructor(booleanCtor, booleanProto);
            realm.GlobalObject.DefineData("Boolean", booleanCtor);

            realm.DefineMethod(stringProto, "toString", 0, (thisValue, args) => ThisPrimitive(realm, thisValue, JsValueType.String, "String"));
            realm.DefineMethod(stringProto, "valueOf", 0, (thisValue, args) => ThisPrimitive(realm, thisValue, JsValueType.String, "String"));

            realm.DefineMethod(numberProto, "toString", 1, (thisValue, args) =>
            {
                double n = ThisPrimitive(realm, thisValue, JsValueType.Number, "Number").AsNumber;
                JsValue r = Realm.Arg(args, 0);
                int radix = r.IsUndefined ? 10 : (int)TypeConverter.ToIntegerOrInfinity(realm, r);
                if (radix < 2 || radix > 36) throw realm.RangeError("toString() radix must be between 2 and 36");
                return radix == 10 ? NumberFormatter.ToJsString(n) : NumberFormatter.ToRadixString(n, radix);
            });
            realm.DefineMethod(numberProto, "valueOf", 0, (thisValue, args) => ThisPrimitive(realm, thisValue, JsValueType.Number, "Number"));

            realm.DefineMethod(booleanProto, "toString", 0, (thisValue, args) =>
                ThisPrimitive(realm, thisValue, JsValueType.Boolean, "Boolean").AsBoolean ? "true" : "false");
            realm.DefineMethod(booleanProto, "valueOf", 0, (thisValue, args) => ThisPrimitive(realm, thisValue, JsValueType.Boolean, "Boolean"));

            return (stringProto, numberProto, booleanProto);
        }

        // thisNumberValue / thisStringValue / thisBooleanValue
        internal static JsValue ThisPrimitive(Realm realm, JsValue thisValue, JsValueType type, string name)
        {
            if (thisValue.Type == type) return thisValue;
            if (thisValue.IsObject && thisValue.AsObject is JsPrimitiveObject p && p.PrimitiveValue.Type == type) return p.PrimitiveValue;
            throw realm.TypeError($"{name}.prototype method called on incompatible receiver");
        }
    }
}
