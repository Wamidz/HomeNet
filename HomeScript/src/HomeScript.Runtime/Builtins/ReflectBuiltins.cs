namespace HomeScript.Runtime.Builtins
{
    // The Reflect namespace: the object internal methods as functions.
    internal static class ReflectBuiltins
    {
        public static void Install(Realm realm)
        {
            JsObject reflect = realm.CreateObject();
            realm.GlobalObject.DefineData("Reflect", reflect);
            reflect.DefineData(JsSymbol.ToStringTag, "Reflect", PropertyFlags.Configurable);

            JsObject Target(JsValue[] args, string method) =>
                Realm.Arg(args, 0) is { IsObject: true } t ? t.AsObject : throw realm.TypeError($"Reflect.{method} called on non-object");

            realm.DefineMethod(reflect, "apply", 3, (t, args) =>
            {
                JsFunction fn = realm.RequireFunction(Realm.Arg(args, 0), Realm.Describe(Realm.Arg(args, 0)));
                JsValue list = Realm.Arg(args, 2);
                if (!list.IsObject) throw realm.TypeError("CreateListFromArrayLike called on non-object");
                return fn.Call(Realm.Arg(args, 1), FunctionBuiltins.CreateListFromArrayLike(realm, list));
            });
            realm.DefineMethod(reflect, "construct", 2, (t, args) =>
            {
                JsValue target = Realm.Arg(args, 0);
                if (!TypeConverter.IsConstructor(target)) throw realm.TypeError($"{Realm.Describe(target)} is not a constructor");
                JsValue newTarget = args.Length > 2 ? args[2] : target;
                if (!TypeConverter.IsConstructor(newTarget)) throw realm.TypeError($"{Realm.Describe(newTarget)} is not a constructor");
                JsValue list = Realm.Arg(args, 1);
                if (!list.IsObject) throw realm.TypeError("CreateListFromArrayLike called on non-object");
                return ((JsFunction)target.AsObject).Construct(FunctionBuiltins.CreateListFromArrayLike(realm, list), newTarget.AsObject);
            });
            realm.DefineMethod(reflect, "defineProperty", 3, (t, args) =>
            {
                JsObject o = Target(args, "defineProperty");
                string key = TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 1));
                return ObjectBuiltins.DefineFromDescriptorObject(realm, o, key, Realm.Arg(args, 2), throwOnFailure: false);
            });
            realm.DefineMethod(reflect, "deleteProperty", 2, (t, args) =>
                Target(args, "deleteProperty").Delete(TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 1))));
            realm.DefineMethod(reflect, "get", 2, (t, args) =>
            {
                JsObject o = Target(args, "get");
                JsValue receiver = args.Length > 2 ? args[2] : o;
                return o.Get(TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 1)), receiver);
            });
            realm.DefineMethod(reflect, "set", 3, (t, args) =>
            {
                JsObject o = Target(args, "set");
                JsValue receiver = args.Length > 3 ? args[3] : o;
                return o.Set(TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 1)), Realm.Arg(args, 2), receiver);
            });
            realm.DefineMethod(reflect, "getOwnPropertyDescriptor", 2, (t, args) =>
            {
                PropertyDescriptor? d = Target(args, "getOwnPropertyDescriptor").GetOwnProperty(TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 1)));
                return d == null ? JsValue.Undefined : ObjectBuiltins.FromPropertyDescriptor(realm, d);
            });
            realm.DefineMethod(reflect, "getPrototypeOf", 1, (t, args) => Target(args, "getPrototypeOf").Prototype is { } p ? p : JsValue.Null);
            realm.DefineMethod(reflect, "setPrototypeOf", 2, (t, args) =>
            {
                JsObject o = Target(args, "setPrototypeOf");
                JsValue p = Realm.Arg(args, 1);
                if (!p.IsObject && !p.IsNull) throw realm.TypeError("Object prototype may only be an Object or null: " + Realm.Describe(p));
                JsObject? proto = p.IsNull ? null : p.AsObject;
                if (ReferenceEquals(o.Prototype, proto)) return true;
                if (!o.Extensible) return false;
                for (JsObject? q = proto; q != null; q = q.Prototype)
                {
                    if (ReferenceEquals(q, o)) return false;
                }
                o.Prototype = proto;
                return true;
            });
            realm.DefineMethod(reflect, "has", 2, (t, args) => Target(args, "has").HasProperty(TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 1))));
            realm.DefineMethod(reflect, "isExtensible", 1, (t, args) => Target(args, "isExtensible").Extensible);
            realm.DefineMethod(reflect, "ownKeys", 1, (t, args) => realm.CreateArray(Target(args, "ownKeys").OwnKeys().Select(TypeConverter.KeyToValue).ToList()));
            realm.DefineMethod(reflect, "preventExtensions", 1, (t, args) =>
            {
                Target(args, "preventExtensions").Extensible = false;
                return true;
            });
        }
    }
}
