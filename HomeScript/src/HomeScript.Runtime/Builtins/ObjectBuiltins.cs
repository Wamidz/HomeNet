namespace HomeScript.Runtime.Builtins
{
    // Object constructor and Object.prototype. The core set needed by the interpreter; the rest of the
    // Object.* family arrives with the built-ins milestone.
    internal static class ObjectBuiltins
    {
        public static void Install(Realm realm)
        {
            JsObject proto = realm.ObjectPrototype;

            NativeFunction ctor = realm.CreateFunction("Object", 1,
                (thisValue, args) => ToObjectOrNew(realm, Realm.Arg(args, 0)),
                (args, newTarget) => ToObjectOrNew(realm, Realm.Arg(args, 0)));
            LinkConstructor(ctor, proto);
            realm.GlobalObject.DefineData("Object", ctor);

            realm.DefineMethod(proto, "hasOwnProperty", 1, (thisValue, args) =>
            {
                string key = TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 0));
                return TypeConverter.ToObject(realm, thisValue).HasOwnProperty(key);
            });
            realm.DefineMethod(proto, "isPrototypeOf", 1, (thisValue, args) =>
            {
                JsValue v = Realm.Arg(args, 0);
                if (!v.IsObject) return false;
                JsObject self = TypeConverter.ToObject(realm, thisValue);
                for (JsObject? p = v.AsObject.Prototype; p != null; p = p.Prototype)
                {
                    if (ReferenceEquals(p, self)) return true;
                }
                return false;
            });
            realm.DefineMethod(proto, "propertyIsEnumerable", 1, (thisValue, args) =>
            {
                string key = TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 0));
                PropertyDescriptor? desc = TypeConverter.ToObject(realm, thisValue).GetOwnProperty(key);
                return desc != null && desc.Enumerable;
            });
            realm.DefineMethod(proto, "toString", 0, (thisValue, args) => ObjectToString(realm, thisValue));
            realm.DefineMethod(proto, "toLocaleString", 0, (thisValue, args) =>
            {
                JsFunction fn = realm.RequireFunction(TypeConverter.ToObject(realm, thisValue).Get("toString", thisValue), "toString");
                return fn.Call(thisValue, Array.Empty<JsValue>());
            });
            realm.DefineMethod(proto, "valueOf", 0, (thisValue, args) => TypeConverter.ToObject(realm, thisValue));

            // Static methods
            realm.DefineMethod(ctor, "getPrototypeOf", 1, (thisValue, args) =>
                TypeConverter.ToObject(realm, Realm.Arg(args, 0)).Prototype is { } gp ? gp : JsValue.Null);
            realm.DefineMethod(ctor, "setPrototypeOf", 2, (thisValue, args) =>
            {
                JsValue target = Realm.Arg(args, 0);
                JsValue proto2 = Realm.Arg(args, 1);
                if (!proto2.IsObject && !proto2.IsNull) throw realm.TypeError("Object prototype may only be an Object or null");
                if (target.IsObject) SetPrototypeChecked(realm, target.AsObject, proto2.IsNull ? null : proto2.AsObject);
                return target;
            });
            realm.DefineMethod(ctor, "create", 2, (thisValue, args) =>
            {
                JsValue p = Realm.Arg(args, 0);
                if (!p.IsObject && !p.IsNull) throw realm.TypeError("Object prototype may only be an Object or null");
                var obj = new JsObject(p.IsNull ? null : p.AsObject);
                if (!Realm.Arg(args, 1).IsUndefined) DefineProperties(realm, obj, Realm.Arg(args, 1));
                return obj;
            });
            realm.DefineMethod(ctor, "keys", 1, (thisValue, args) =>
            {
                JsObject o = TypeConverter.ToObject(realm, Realm.Arg(args, 0));
                return realm.CreateArray(EnumerableOwnKeys(o).Select(k => (JsValue)k));
            });
            realm.DefineMethod(ctor, "getOwnPropertyNames", 1, (thisValue, args) =>
            {
                JsObject o = TypeConverter.ToObject(realm, Realm.Arg(args, 0));
                return realm.CreateArray(o.OwnKeys().Select(k => (JsValue)k));
            });
            realm.DefineMethod(ctor, "defineProperty", 3, (thisValue, args) =>
            {
                JsValue target = Realm.Arg(args, 0);
                if (!target.IsObject) throw realm.TypeError("Object.defineProperty called on non-object");
                string key = TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 1));
                DefineFromDescriptorObject(realm, target.AsObject, key, Realm.Arg(args, 2));
                return target;
            });
            realm.DefineMethod(ctor, "defineProperties", 2, (thisValue, args) =>
            {
                JsValue target = Realm.Arg(args, 0);
                if (!target.IsObject) throw realm.TypeError("Object.defineProperties called on non-object");
                DefineProperties(realm, target.AsObject, Realm.Arg(args, 1));
                return target;
            });
            realm.DefineMethod(ctor, "getOwnPropertyDescriptor", 2, (thisValue, args) =>
            {
                JsObject o = TypeConverter.ToObject(realm, Realm.Arg(args, 0));
                PropertyDescriptor? desc = o.GetOwnProperty(TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 1)));
                return desc == null ? JsValue.Undefined : FromPropertyDescriptor(realm, desc);
            });
        }

        // Wires F.prototype and F.prototype.constructor the way built-in constructors have them.
        public static void LinkConstructor(JsFunction ctor, JsObject prototype)
        {
            ctor.DefineData("prototype", prototype, PropertyFlags.None);
            prototype.DefineData("constructor", ctor);
        }

        private static JsValue ToObjectOrNew(Realm realm, JsValue v) =>
            v.IsNullish ? realm.CreateObject() : TypeConverter.ToObject(realm, v);

        public static void SetPrototypeChecked(Realm realm, JsObject target, JsObject? proto)
        {
            for (JsObject? p = proto; p != null; p = p.Prototype)
            {
                if (ReferenceEquals(p, target)) throw realm.TypeError("Cyclic __proto__ value");
            }
            if (!target.Extensible && !ReferenceEquals(target.Prototype, proto)) throw realm.TypeError("Object is not extensible");
            target.Prototype = proto;
        }

        public static string ObjectToString(Realm realm, JsValue thisValue)
        {
            if (thisValue.IsUndefined) return "[object Undefined]";
            if (thisValue.IsNull) return "[object Null]";
            return "[object " + TypeConverter.ToObject(realm, thisValue).ClassName + "]";
        }

        public static IEnumerable<string> EnumerableOwnKeys(JsObject o) =>
            o.OwnKeys().Where(k => o.GetOwnProperty(k) is { Enumerable: true }).ToList();

        private static void DefineProperties(Realm realm, JsObject target, JsValue props)
        {
            JsObject source = TypeConverter.ToObject(realm, props);
            foreach (string key in EnumerableOwnKeys(source))
            {
                DefineFromDescriptorObject(realm, target, key, source.Get(key));
            }
        }

        // ToPropertyDescriptor + DefineOwnProperty, with missing attributes defaulting to false.
        private static void DefineFromDescriptorObject(Realm realm, JsObject target, string key, JsValue descValue)
        {
            if (!descValue.IsObject) throw realm.TypeError("Property description must be an object");
            JsObject d = descValue.AsObject;
            PropertyDescriptor? existing = target.GetOwnProperty(key);

            bool Flag(string name, PropertyFlags flag) =>
                d.HasProperty(name) ? TypeConverter.ToBoolean(d.Get(name)) : existing != null && (existing.Flags & flag) != 0;

            PropertyFlags flags = PropertyFlags.None;
            if (Flag("enumerable", PropertyFlags.Enumerable)) flags |= PropertyFlags.Enumerable;
            if (Flag("configurable", PropertyFlags.Configurable)) flags |= PropertyFlags.Configurable;

            PropertyDescriptor newDesc;
            if (d.HasProperty("get") || d.HasProperty("set"))
            {
                if (d.HasProperty("value") || d.HasProperty("writable")) throw realm.TypeError("Invalid property descriptor. Cannot both specify accessors and a value or writable attribute");
                JsValue g = d.Get("get"), s = d.Get("set");
                if (!g.IsUndefined && !TypeConverter.IsCallable(g)) throw realm.TypeError("Getter must be a function");
                if (!s.IsUndefined && !TypeConverter.IsCallable(s)) throw realm.TypeError("Setter must be a function");
                JsFunction? getter = g.IsUndefined ? (d.HasProperty("get") ? null : existing?.Getter) : (JsFunction)g.AsObject;
                JsFunction? setter = s.IsUndefined ? (d.HasProperty("set") ? null : existing?.Setter) : (JsFunction)s.AsObject;
                newDesc = new PropertyDescriptor(getter, setter, flags);
            }
            else
            {
                if (Flag("writable", PropertyFlags.Writable)) flags |= PropertyFlags.Writable;
                JsValue value = d.HasProperty("value") ? d.Get("value") : existing is { IsAccessor: false } ? existing.Value : JsValue.Undefined;
                newDesc = new PropertyDescriptor(value, flags);
            }

            if (!target.DefineOwnProperty(key, newDesc)) throw realm.TypeError($"Cannot redefine property: {key}");
        }

        private static JsObject FromPropertyDescriptor(Realm realm, PropertyDescriptor desc)
        {
            JsObject o = realm.CreateObject();
            if (desc.IsAccessor)
            {
                o.Set("get", desc.Getter is { } g ? g : JsValue.Undefined);
                o.Set("set", desc.Setter is { } st ? st : JsValue.Undefined);
            }
            else
            {
                o.Set("value", desc.Value);
                o.Set("writable", desc.Writable);
            }
            o.Set("enumerable", desc.Enumerable);
            o.Set("configurable", desc.Configurable);
            return o;
        }
    }
}
