namespace HomeScript.Runtime.Builtins
{
    // Function constructor and Function.prototype (call, apply, bind, toString).
    internal static class FunctionBuiltins
    {
        public static void Install(Realm realm)
        {
            JsObject proto = realm.FunctionPrototype;
            ((JsFunction)proto).DefineData("length", 0, PropertyFlags.Configurable);
            ((JsFunction)proto).DefineData("name", string.Empty, PropertyFlags.Configurable);

            // new Function("a", "b", "return a + b") compiles in the global scope (wired up by the interpreter)
            NativeFunction ctor = realm.CreateFunction("Function", 1,
                (thisValue, args) => CreateDynamicFunction(realm, args),
                (args, newTarget) => CreateDynamicFunction(realm, args));
            ObjectBuiltins.LinkConstructor(ctor, proto);
            realm.GlobalObject.DefineData("Function", ctor);

            realm.DefineMethod(proto, "call", 1, (thisValue, args) =>
            {
                JsFunction fn = realm.RequireFunction(thisValue, "Function.prototype.call target");
                JsValue[] rest = args.Length > 1 ? args[1..] : Array.Empty<JsValue>();
                return fn.Call(Realm.Arg(args, 0), rest);
            });

            realm.DefineMethod(proto, "apply", 2, (thisValue, args) =>
            {
                JsFunction fn = realm.RequireFunction(thisValue, "Function.prototype.apply target");
                return fn.Call(Realm.Arg(args, 0), CreateListFromArrayLike(realm, Realm.Arg(args, 1)));
            });

            realm.DefineMethod(proto, "bind", 1, (thisValue, args) =>
            {
                JsFunction fn = realm.RequireFunction(thisValue, "Bind target");
                JsValue[] bound = args.Length > 1 ? args[1..] : Array.Empty<JsValue>();
                return new BoundFunction(realm, fn, Realm.Arg(args, 0), bound);
            });

            NativeFunction hasInstance = realm.CreateFunction("[Symbol.hasInstance]", 1, (thisValue, args) =>
                Interpreter.Operators.OrdinaryHasInstance(realm, thisValue, Realm.Arg(args, 0)));
            proto.DefineData(JsSymbol.HasInstance, hasInstance, PropertyFlags.None);
            realm.Intrinsics["%FunctionHasInstance%"] = hasInstance;

            realm.DefineMethod(proto, "toString", 0, (thisValue, args) =>
            {
                if (thisValue.IsObject && thisValue.AsObject is JsFunction fn) return fn.ToString() ?? string.Empty;
                throw realm.TypeError("Function.prototype.toString requires that 'this' be a Function");
            });
        }

        // Turns an array-like (or null/undefined) into an argument list, for apply() and friends.
        public static JsValue[] CreateListFromArrayLike(Realm realm, JsValue value)
        {
            if (value.IsNullish) return Array.Empty<JsValue>();
            if (!value.IsObject) throw realm.TypeError("CreateListFromArrayLike called on non-object");
            JsObject o = value.AsObject;
            if (o is JsArray array) return array.Elements().ToArray();
            double len = TypeConverter.ToIntegerOrInfinity(realm, o.Get("length"));
            if (len > 1_000_000) throw realm.RangeError("Too many arguments in function call");
            var result = new JsValue[(int)Math.Max(0, len)];
            for (uint i = 0; i < result.Length; i++) result[i] = o.GetIndex(i);
            return result;
        }

        private static JsValue CreateDynamicFunction(Realm realm, JsValue[] args)
        {
            if (realm.DynamicFunctionFactory == null) throw realm.TypeError("Function constructor is not available");
            string[] parts = args.Select(a => TypeConverter.ToString(realm, a)).ToArray();
            string body = parts.Length > 0 ? parts[^1] : string.Empty;
            string parameters = parts.Length > 1 ? string.Join(",", parts[..^1]) : string.Empty;
            return realm.DynamicFunctionFactory(parameters, body);
        }
    }
}
