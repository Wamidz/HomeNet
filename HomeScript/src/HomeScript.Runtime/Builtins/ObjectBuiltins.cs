namespace HomeScript.Runtime.Builtins
{
    // Object constructor, the Object.* statics and Object.prototype (including the Annex B __proto__ accessor
    // and __defineGetter__ family that older libraries still use).
    public static class ObjectBuiltins
    {
        internal static void Install(Realm realm)
        {
            JsObject proto = realm.ObjectPrototype;

            NativeFunction ctor = null!;
            ctor = realm.CreateFunction("Object", 1,
                (thisValue, args) => ToObjectOrNew(realm, Realm.Arg(args, 0)),
                (args, newTarget) =>
                {
                    if (newTarget != null && !ReferenceEquals(newTarget, ctor))
                    {
                        return new JsObject(realm.PrototypeFromConstructor(newTarget, proto));
                    }
                    return ToObjectOrNew(realm, Realm.Arg(args, 0));
                });
            LinkConstructor(ctor, proto);
            realm.GlobalObject.DefineData("Object", ctor);

            InstallPrototype(realm, proto);
            InstallStatics(realm, ctor);
        }

        private static void InstallPrototype(Realm realm, JsObject proto)
        {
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
            realm.DefineMethod(proto, "toLocaleString", 0, (thisValue, args) => realm.Invoke(thisValue, "toString"));
            realm.DefineMethod(proto, "valueOf", 0, (thisValue, args) => TypeConverter.ToObject(realm, thisValue));

            // Annex B
            NativeFunction protoGetter = realm.CreateFunction("get __proto__", 0, (thisValue, args) =>
                TypeConverter.ToObject(realm, thisValue).Prototype is { } p ? p : JsValue.Null);
            NativeFunction protoSetter = realm.CreateFunction("set __proto__", 1, (thisValue, args) =>
            {
                realm.RequireCoercible(thisValue, "Object.prototype.__proto__");
                JsValue p = Realm.Arg(args, 0);
                if (!thisValue.IsObject || (!p.IsObject && !p.IsNull)) return JsValue.Undefined;
                SetPrototypeChecked(realm, thisValue.AsObject, p.IsNull ? null : p.AsObject);
                return JsValue.Undefined;
            });
            proto.DefineAccessor("__proto__", protoGetter, protoSetter, PropertyFlags.Configurable);

            realm.DefineMethod(proto, "__defineGetter__", 2, (thisValue, args) =>
            {
                JsObject o = TypeConverter.ToObject(realm, thisValue);
                JsFunction getter = realm.RequireFunction(Realm.Arg(args, 1), "Object.prototype.__defineGetter__: Expecting function");
                string key = TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 0));
                PropertyDescriptor? existing = o.GetOwnProperty(key);
                JsFunction? setter = existing is { IsAccessor: true } ? existing.Setter : null;
                if (!o.DefineOwnProperty(key, new PropertyDescriptor(getter, setter, PropertyFlags.Enumerable | PropertyFlags.Configurable)))
                {
                    throw realm.TypeError($"Cannot redefine property: {JsSymbol.DisplayKey(key)}");
                }
                return JsValue.Undefined;
            });
            realm.DefineMethod(proto, "__defineSetter__", 2, (thisValue, args) =>
            {
                JsObject o = TypeConverter.ToObject(realm, thisValue);
                JsFunction setter = realm.RequireFunction(Realm.Arg(args, 1), "Object.prototype.__defineSetter__: Expecting function");
                string key = TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 0));
                PropertyDescriptor? existing = o.GetOwnProperty(key);
                JsFunction? getter = existing is { IsAccessor: true } ? existing.Getter : null;
                if (!o.DefineOwnProperty(key, new PropertyDescriptor(getter, setter, PropertyFlags.Enumerable | PropertyFlags.Configurable)))
                {
                    throw realm.TypeError($"Cannot redefine property: {JsSymbol.DisplayKey(key)}");
                }
                return JsValue.Undefined;
            });
            realm.DefineMethod(proto, "__lookupGetter__", 1, (thisValue, args) =>
            {
                JsObject o = TypeConverter.ToObject(realm, thisValue);
                PropertyDescriptor? d = o.FindProperty(TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 0)));
                return d is { IsAccessor: true, Getter: { } g } ? g : JsValue.Undefined;
            });
            realm.DefineMethod(proto, "__lookupSetter__", 1, (thisValue, args) =>
            {
                JsObject o = TypeConverter.ToObject(realm, thisValue);
                PropertyDescriptor? d = o.FindProperty(TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 0)));
                return d is { IsAccessor: true, Setter: { } s } ? s : JsValue.Undefined;
            });
        }

        private static void InstallStatics(Realm realm, JsFunction ctor)
        {
            JsObject Obj(JsValue[] args) => TypeConverter.ToObject(realm, Realm.Arg(args, 0));

            realm.DefineMethod(ctor, "getPrototypeOf", 1, (thisValue, args) => Obj(args).Prototype is { } gp ? gp : JsValue.Null);
            realm.DefineMethod(ctor, "setPrototypeOf", 2, (thisValue, args) =>
            {
                JsValue target = realm.RequireCoercible(Realm.Arg(args, 0), "Object.setPrototypeOf");
                JsValue p = Realm.Arg(args, 1);
                if (!p.IsObject && !p.IsNull) throw realm.TypeError("Object prototype may only be an Object or null: " + Realm.Describe(p));
                if (target.IsObject) SetPrototypeChecked(realm, target.AsObject, p.IsNull ? null : p.AsObject);
                return target;
            });
            realm.DefineMethod(ctor, "create", 2, (thisValue, args) =>
            {
                JsValue p = Realm.Arg(args, 0);
                if (!p.IsObject && !p.IsNull) throw realm.TypeError("Object prototype may only be an Object or null: " + Realm.Describe(p));
                var obj = new JsObject(p.IsNull ? null : p.AsObject);
                if (!Realm.Arg(args, 1).IsUndefined) DefineProperties(realm, obj, Realm.Arg(args, 1));
                return obj;
            });
            realm.DefineMethod(ctor, "keys", 1, (thisValue, args) => realm.CreateArray(EnumerableOwnKeys(Obj(args)).Select(k => (JsValue)k)));
            realm.DefineMethod(ctor, "values", 1, (thisValue, args) =>
            {
                JsObject o = Obj(args);
                var values = new List<JsValue>();
                foreach (string key in o.OwnStringKeys().ToList())
                {
                    if (o.GetOwnProperty(key) is { Enumerable: true }) values.Add(o.Get(key));
                }
                return realm.CreateArray(values);
            });
            realm.DefineMethod(ctor, "entries", 1, (thisValue, args) =>
            {
                JsObject o = Obj(args);
                var entries = new List<JsValue>();
                foreach (string key in o.OwnStringKeys().ToList())
                {
                    if (o.GetOwnProperty(key) is { Enumerable: true }) entries.Add(realm.CreateArray(new[] { (JsValue)key, o.Get(key) }));
                }
                return realm.CreateArray(entries);
            });
            realm.DefineMethod(ctor, "fromEntries", 1, (thisValue, args) =>
            {
                JsValue iterable = realm.RequireCoercible(Realm.Arg(args, 0), "Object.fromEntries");
                JsObject result = realm.CreateObject();
                foreach (JsValue entry in IteratorBuiltins.Iterate(realm, iterable))
                {
                    if (!entry.IsObject) throw realm.TypeError($"Iterator value {Realm.Describe(entry)} is not an entry object");
                    JsObject e = entry.AsObject;
                    string key = TypeConverter.ToPropertyKey(realm, e.Get("0"));
                    result.DefineOwnProperty(key, new PropertyDescriptor(e.Get("1")));
                }
                return result;
            });
            realm.DefineMethod(ctor, "getOwnPropertyNames", 1, (thisValue, args) => realm.CreateArray(Obj(args).OwnStringKeys().Select(k => (JsValue)k)));
            realm.DefineMethod(ctor, "getOwnPropertySymbols", 1, (thisValue, args) =>
                realm.CreateArray(Obj(args).OwnSymbolKeys().Select(TypeConverter.KeyToValue)));
            realm.DefineMethod(ctor, "defineProperty", 3, (thisValue, args) =>
            {
                JsValue target = Realm.Arg(args, 0);
                if (!target.IsObject) throw realm.TypeError("Object.defineProperty called on non-object");
                string key = TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 1));
                DefineFromDescriptorObject(realm, target.AsObject, key, Realm.Arg(args, 2), throwOnFailure: true);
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
                JsObject o = Obj(args);
                PropertyDescriptor? desc = o.GetOwnProperty(TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 1)));
                return desc == null ? JsValue.Undefined : FromPropertyDescriptor(realm, desc);
            });
            realm.DefineMethod(ctor, "getOwnPropertyDescriptors", 1, (thisValue, args) =>
            {
                JsObject o = Obj(args);
                JsObject result = realm.CreateObject();
                foreach (string key in o.OwnKeys().ToList())
                {
                    PropertyDescriptor? desc = o.GetOwnProperty(key);
                    if (desc != null) result.DefineOwnProperty(key, new PropertyDescriptor(FromPropertyDescriptor(realm, desc)));
                }
                return result;
            });
            realm.DefineMethod(ctor, "assign", 2, (thisValue, args) =>
            {
                JsObject to = Obj(args);
                for (int i = 1; i < args.Length; i++)
                {
                    if (args[i].IsNullish) continue;
                    JsObject from = TypeConverter.ToObject(realm, args[i]);
                    foreach (string key in from.OwnKeys().ToList())
                    {
                        if (from.GetOwnProperty(key) is { Enumerable: true }) realm.SetOrThrow(to, key, from.Get(key));
                    }
                }
                return to;
            });
            realm.DefineMethod(ctor, "is", 2, (thisValue, args) => SameValue(Realm.Arg(args, 0), Realm.Arg(args, 1)));
            realm.DefineMethod(ctor, "hasOwn", 2, (thisValue, args) => Obj(args).HasOwnProperty(TypeConverter.ToPropertyKey(realm, Realm.Arg(args, 1))));

            realm.DefineMethod(ctor, "preventExtensions", 1, (thisValue, args) =>
            {
                JsValue o = Realm.Arg(args, 0);
                if (o.IsObject) o.AsObject.Extensible = false;
                return o;
            });
            realm.DefineMethod(ctor, "isExtensible", 1, (thisValue, args) => Realm.Arg(args, 0) is { IsObject: true } o && o.AsObject.Extensible);
            realm.DefineMethod(ctor, "freeze", 1, (thisValue, args) =>
            {
                JsValue o = Realm.Arg(args, 0);
                if (o.IsObject) SetIntegrityLevel(realm, o.AsObject, frozen: true);
                return o;
            });
            realm.DefineMethod(ctor, "seal", 1, (thisValue, args) =>
            {
                JsValue o = Realm.Arg(args, 0);
                if (o.IsObject) SetIntegrityLevel(realm, o.AsObject, frozen: false);
                return o;
            });
            realm.DefineMethod(ctor, "isFrozen", 1, (thisValue, args) => !(Realm.Arg(args, 0) is { IsObject: true } o) || TestIntegrityLevel(o.AsObject, frozen: true));
            realm.DefineMethod(ctor, "isSealed", 1, (thisValue, args) => !(Realm.Arg(args, 0) is { IsObject: true } o) || TestIntegrityLevel(o.AsObject, frozen: false));

            realm.DefineMethod(ctor, "groupBy", 2, (thisValue, args) =>
            {
                JsFunction fn = realm.RequireFunction(Realm.Arg(args, 1), "callback");
                var groups = new Dictionary<string, List<JsValue>>(StringComparer.Ordinal);
                var order = new List<string>();
                double k = 0;
                foreach (JsValue v in IteratorBuiltins.Iterate(realm, realm.RequireCoercible(Realm.Arg(args, 0), "Object.groupBy")))
                {
                    string key = TypeConverter.ToPropertyKey(realm, fn.Call(JsValue.Undefined, new[] { v, k++ }));
                    if (!groups.TryGetValue(key, out List<JsValue>? list))
                    {
                        groups[key] = list = new List<JsValue>();
                        order.Add(key);
                    }
                    list.Add(v);
                }
                var result = new JsObject(null);
                foreach (string key in order) result.DefineOwnProperty(key, new PropertyDescriptor(realm.CreateArray(groups[key])));
                return result;
            });
        }

        // ================================================================== helpers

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
            if (ReferenceEquals(target.Prototype, proto)) return;
            for (JsObject? p = proto; p != null; p = p.Prototype)
            {
                if (ReferenceEquals(p, target)) throw realm.TypeError("Cyclic __proto__ value");
            }
            if (!target.Extensible) throw realm.TypeError("#<Object> is not extensible");
            if (target == realm.ObjectPrototype) throw realm.TypeError("Immutable prototype object '#<Object>' cannot have their prototype set");
            target.Prototype = proto;
        }

        private static readonly HashSet<string> BuiltinTags = new HashSet<string>(StringComparer.Ordinal)
        {
            "Array", "Arguments", "Function", "Error", "Boolean", "Number", "String", "Date", "RegExp"
        };

        // Object.prototype.toString: "[object Tag]" with Symbol.toStringTag taking precedence.
        public static string ObjectToString(Realm realm, JsValue thisValue)
        {
            if (thisValue.IsUndefined) return "[object Undefined]";
            if (thisValue.IsNull) return "[object Null]";
            JsObject o = TypeConverter.ToObject(realm, thisValue);
            string builtinTag = BuiltinTags.Contains(o.ClassName) ? o.ClassName : "Object";
            JsValue tag = o.Get(JsSymbol.ToStringTag.Key, thisValue);
            return "[object " + (tag.IsString ? tag.AsString : builtinTag) + "]";
        }

        // Own enumerable string keys, in property order (Object.keys, for JSON and spread of string keys).
        public static IEnumerable<string> EnumerableOwnKeys(JsObject o) =>
            o.OwnStringKeys().Where(k => o.GetOwnProperty(k) is { Enumerable: true }).ToList();

        // SameValue: like === but NaN equals NaN and +0 differs from -0.
        public static bool SameValue(JsValue a, JsValue b)
        {
            if (a.IsNumber && b.IsNumber)
            {
                double x = a.AsNumber, y = b.AsNumber;
                if (double.IsNaN(x) && double.IsNaN(y)) return true;
                if (x == 0 && y == 0) return double.IsNegative(x) == double.IsNegative(y);
                return x == y;
            }
            return Interpreter.Operators.StrictEquals(a, b);
        }

        private static void SetIntegrityLevel(Realm realm, JsObject o, bool frozen)
        {
            if (o is JsTypedArray ta && frozen && ta.Length > 0) throw realm.TypeError("Cannot freeze array buffer views with elements");
            o.Extensible = false;
            foreach (string key in o.OwnKeys().ToList())
            {
                PropertyDescriptor? desc = o.GetOwnProperty(key);
                if (desc == null) continue;
                if (o is JsTypedArray && TypeConverter.TryGetArrayIndex(key, out _)) continue;
                PropertyDescriptor updated;
                if (desc.IsAccessor)
                {
                    updated = new PropertyDescriptor(desc.Getter, desc.Setter, desc.Flags & ~PropertyFlags.Configurable);
                }
                else
                {
                    PropertyFlags flags = desc.Flags & ~PropertyFlags.Configurable;
                    if (frozen) flags &= ~PropertyFlags.Writable;
                    updated = new PropertyDescriptor(desc.Value, flags);
                }
                ForceDefine(o, key, desc, updated);
            }
        }

        // Applies a stricter descriptor even where the existing property is already non-configurable
        // (making a non-configurable writable property read-only is allowed).
        private static void ForceDefine(JsObject o, string key, PropertyDescriptor existing, PropertyDescriptor updated)
        {
            if (existing.Configurable || o is JsArray || o is JsPrimitiveObject)
            {
                o.DefineOwnProperty(key, updated);
                return;
            }
            if (!existing.IsAccessor && !updated.Writable) existing.Flags &= ~PropertyFlags.Writable;
        }

        private static bool TestIntegrityLevel(JsObject o, bool frozen)
        {
            if (o.Extensible) return false;
            foreach (string key in o.OwnKeys())
            {
                PropertyDescriptor? desc = o.GetOwnProperty(key);
                if (desc == null) continue;
                if (desc.Configurable) return false;
                if (frozen && !desc.IsAccessor && desc.Writable) return false;
            }
            return true;
        }

        private static void DefineProperties(Realm realm, JsObject target, JsValue props)
        {
            JsObject source = TypeConverter.ToObject(realm, props);
            var descriptors = new List<(string, JsValue)>();
            foreach (string key in source.OwnKeys().ToList())
            {
                if (source.GetOwnProperty(key) is { Enumerable: true }) descriptors.Add((key, source.Get(key)));
            }
            foreach ((string key, JsValue desc) in descriptors) DefineFromDescriptorObject(realm, target, key, desc, throwOnFailure: true);
        }

        // ToPropertyDescriptor + DefineOwnProperty, with missing attributes defaulting to false (or to the existing
        // property's attributes when it already exists). Returns false (or throws) when the definition is refused.
        public static bool DefineFromDescriptorObject(Realm realm, JsObject target, string key, JsValue descValue, bool throwOnFailure)
        {
            if (!descValue.IsObject) throw realm.TypeError("Property description must be an object: " + Realm.Describe(descValue));
            JsObject d = descValue.AsObject;
            PropertyDescriptor? existing = target.GetOwnProperty(key);

            bool Flag(string name, PropertyFlags flag) =>
                d.HasProperty(name) ? TypeConverter.ToBoolean(d.Get(name)) : existing != null && (existing.Flags & flag) != 0;

            PropertyFlags flags = PropertyFlags.None;
            if (Flag("enumerable", PropertyFlags.Enumerable)) flags |= PropertyFlags.Enumerable;
            if (Flag("configurable", PropertyFlags.Configurable)) flags |= PropertyFlags.Configurable;

            PropertyDescriptor newDesc;
            bool hasGet = d.HasProperty("get"), hasSet = d.HasProperty("set");
            if (hasGet || hasSet)
            {
                if (d.HasProperty("value") || d.HasProperty("writable")) throw realm.TypeError("Invalid property descriptor. Cannot both specify accessors and a value or writable attribute");
                JsValue g = hasGet ? d.Get("get") : JsValue.Undefined, s = hasSet ? d.Get("set") : JsValue.Undefined;
                if (!g.IsUndefined && !TypeConverter.IsCallable(g)) throw realm.TypeError("Getter must be a function: " + Realm.Describe(g));
                if (!s.IsUndefined && !TypeConverter.IsCallable(s)) throw realm.TypeError("Setter must be a function: " + Realm.Describe(s));
                JsFunction? getter = hasGet ? g.AsFunction : existing is { IsAccessor: true } ? existing.Getter : null;
                JsFunction? setter = hasSet ? s.AsFunction : existing is { IsAccessor: true } ? existing.Setter : null;
                newDesc = new PropertyDescriptor(getter, setter, flags);
            }
            else
            {
                bool writable = d.HasProperty("writable") ? TypeConverter.ToBoolean(d.Get("writable")) : existing is { IsAccessor: false } && existing.Writable;
                if (writable) flags |= PropertyFlags.Writable;
                JsValue value = d.HasProperty("value") ? d.Get("value") : existing is { IsAccessor: false } ? existing.Value : JsValue.Undefined;
                newDesc = new PropertyDescriptor(value, flags);
            }

            if (existing != null && !existing.Configurable && !CompatibleWithNonConfigurable(existing, newDesc, d))
            {
                if (throwOnFailure) throw realm.TypeError($"Cannot redefine property: {JsSymbol.DisplayKey(key)}");
                return false;
            }
            if (!target.DefineOwnProperty(key, newDesc))
            {
                if (throwOnFailure) throw realm.TypeError(existing == null ? $"Cannot define property {JsSymbol.DisplayKey(key)}, object is not extensible" : $"Cannot redefine property: {JsSymbol.DisplayKey(key)}");
                return false;
            }
            return true;
        }

        // ValidateAndApplyPropertyDescriptor's rules for changing a non-configurable property.
        private static bool CompatibleWithNonConfigurable(PropertyDescriptor existing, PropertyDescriptor next, JsObject spec)
        {
            if (next.Configurable) return false;
            if (spec.HasProperty("enumerable") && next.Enumerable != existing.Enumerable) return false;
            if (existing.IsAccessor != next.IsAccessor) return false;
            if (existing.IsAccessor)
            {
                return ReferenceEquals(existing.Getter, next.Getter) && ReferenceEquals(existing.Setter, next.Setter);
            }
            if (!existing.Writable)
            {
                if (next.Writable) return false;
                return !spec.HasProperty("value") || SameValue(existing.Value, next.Value);
            }
            return true;
        }

        public static JsObject FromPropertyDescriptor(Realm realm, PropertyDescriptor desc)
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
