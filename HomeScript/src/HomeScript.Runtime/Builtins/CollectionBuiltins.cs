using System.Runtime.CompilerServices;

namespace HomeScript.Runtime.Builtins
{
    // Insertion-ordered hash table behind Map and Set. Deleted entries leave tombstones so live iterators keep
    // their place (JS iterators see entries added during iteration and skip deleted ones). Tombstones are
    // compacted away when no iterator is active.
    public sealed class OrderedTable
    {
        private struct Entry
        {
            public JsValue Key;
            public JsValue Value;
            public bool Deleted;
        }

        private readonly List<Entry> _entries = new List<Entry>();
        private readonly Dictionary<JsValue, int> _index = new Dictionary<JsValue, int>();
        private int _deleted;
        private int _activeIterators;

        public int Count => _entries.Count - _deleted;

        // SameValueZero keys: -0 is stored as +0
        private static JsValue Normalize(JsValue key) => key.IsNumber && key.AsNumber == 0 ? JsValue.Zero : key;

        public bool Has(JsValue key) => _index.ContainsKey(Normalize(key));

        public bool TryGet(JsValue key, out JsValue value)
        {
            if (_index.TryGetValue(Normalize(key), out int i))
            {
                value = _entries[i].Value;
                return true;
            }
            value = JsValue.Undefined;
            return false;
        }

        public void Set(JsValue key, JsValue value)
        {
            key = Normalize(key);
            if (_index.TryGetValue(key, out int i))
            {
                Entry e = _entries[i];
                e.Value = value;
                _entries[i] = e;
                return;
            }
            _index[key] = _entries.Count;
            _entries.Add(new Entry { Key = key, Value = value });
        }

        public bool Delete(JsValue key)
        {
            key = Normalize(key);
            if (!_index.TryGetValue(key, out int i)) return false;
            _index.Remove(key);
            _entries[i] = new Entry { Deleted = true };
            _deleted++;
            MaybeCompact();
            return true;
        }

        public void Clear()
        {
            _index.Clear();
            for (int i = 0; i < _entries.Count; i++)
            {
                if (!_entries[i].Deleted)
                {
                    _entries[i] = new Entry { Deleted = true };
                    _deleted++;
                }
            }
            MaybeCompact();
        }

        private void MaybeCompact()
        {
            if (_activeIterators > 0 || _deleted < 16 || _deleted < _entries.Count / 2) return;
            _entries.RemoveAll(e => e.Deleted);
            _deleted = 0;
            _index.Clear();
            for (int i = 0; i < _entries.Count; i++) _index[_entries[i].Key] = i;
        }

        // Walks live entries, including ones added during the walk.
        public IEnumerable<(JsValue Key, JsValue Value)> Entries()
        {
            _activeIterators++;
            bool released = false;
            try
            {
                for (int i = 0; i < _entries.Count; i++)
                {
                    Entry e = _entries[i];
                    if (e.Deleted) continue;
                    yield return (e.Key, e.Value);
                }
                _activeIterators--;
                released = true;
                MaybeCompact();
            }
            finally
            {
                if (!released) _activeIterators--;
            }
        }
    }

    public sealed class JsMap : JsObject
    {
        public OrderedTable Table { get; } = new OrderedTable();
        public JsMap(JsObject? prototype) : base(prototype) { }
        public override string ClassName => "Map";
    }

    public sealed class JsSet : JsObject
    {
        public OrderedTable Table { get; } = new OrderedTable();
        public JsSet(JsObject? prototype) : base(prototype) { }
        public override string ClassName => "Set";
    }

    public sealed class JsWeakMap : JsObject
    {
        public ConditionalWeakTable<object, StrongBox<JsValue>> Table { get; } = new ConditionalWeakTable<object, StrongBox<JsValue>>();
        public JsWeakMap(JsObject? prototype) : base(prototype) { }
        public override string ClassName => "WeakMap";
    }

    public sealed class JsWeakSet : JsObject
    {
        public ConditionalWeakTable<object, object> Table { get; } = new ConditionalWeakTable<object, object>();
        public JsWeakSet(JsObject? prototype) : base(prototype) { }
        public override string ClassName => "WeakSet";
    }

    public sealed class JsWeakRef : JsObject
    {
        public WeakReference<object> Target { get; }
        public JsWeakRef(JsObject? prototype, object target) : base(prototype) => Target = new WeakReference<object>(target);
        public override string ClassName => "WeakRef";
    }

    // Map, Set, WeakMap, WeakSet, WeakRef and FinalizationRegistry.
    internal static class CollectionBuiltins
    {
        public static void Install(Realm realm)
        {
            InstallMap(realm);
            InstallSet(realm);
            InstallWeakMap(realm);
            InstallWeakSet(realm);
            InstallWeakRefs(realm);
        }

        private static T This<T>(Realm realm, JsValue thisValue, string method) where T : JsObject =>
            thisValue.IsObject && thisValue.AsObject is T t ? t : throw realm.TypeError($"Method {method} called on incompatible receiver {Realm.Describe(thisValue)}");

        // Weak collections accept objects and non-registered symbols as keys.
        private static bool CanBeHeldWeakly(JsValue v) => v.IsObject || (v.IsSymbol && !v.AsSymbol.IsRegistered);

        private static object WeakKey(JsValue v) => v.IsObject ? v.AsObject : v.AsSymbol;

        private static void InstallMap(Realm realm)
        {
            var proto = new JsObject(realm.ObjectPrototype);
            realm.MapPrototype = proto;
            NativeFunction ctor = realm.DefineConstructor("Map", 0, proto,
                (t, args) => throw realm.TypeError("Constructor Map requires 'new'"),
                (args, newTarget) =>
                {
                    var map = new JsMap(realm.PrototypeFromConstructor(newTarget, proto));
                    JsValue iterable = Realm.Arg(args, 0);
                    if (iterable.IsNullish) return map;
                    JsFunction adder = realm.RequireFunction(map.Get("set"), "'map.set'");
                    foreach (JsValue entry in IteratorBuiltins.Iterate(realm, iterable))
                    {
                        if (!entry.IsObject) throw realm.TypeError($"Iterator value {Realm.Describe(entry)} is not an entry object");
                        adder.Call(map, new[] { entry.AsObject.Get("0"), entry.AsObject.Get("1") });
                    }
                    return map;
                });
            realm.DefineSpeciesGetter(ctor);
            proto.DefineData(JsSymbol.ToStringTag, "Map", PropertyFlags.Configurable);

            realm.DefineMethod(proto, "get", 1, (t, args) => This<JsMap>(realm, t, "Map.prototype.get").Table.TryGet(Realm.Arg(args, 0), out JsValue v) ? v : JsValue.Undefined);
            realm.DefineMethod(proto, "set", 2, (t, args) =>
            {
                This<JsMap>(realm, t, "Map.prototype.set").Table.Set(Realm.Arg(args, 0), Realm.Arg(args, 1));
                return t;
            });
            realm.DefineMethod(proto, "has", 1, (t, args) => This<JsMap>(realm, t, "Map.prototype.has").Table.Has(Realm.Arg(args, 0)));
            realm.DefineMethod(proto, "delete", 1, (t, args) => This<JsMap>(realm, t, "Map.prototype.delete").Table.Delete(Realm.Arg(args, 0)));
            realm.DefineMethod(proto, "clear", 0, (t, args) =>
            {
                This<JsMap>(realm, t, "Map.prototype.clear").Table.Clear();
                return JsValue.Undefined;
            });
            realm.DefineGetter(proto, "size", (t, args) => This<JsMap>(realm, t, "get Map.prototype.size").Table.Count);
            realm.DefineMethod(proto, "forEach", 1, (t, args) =>
            {
                JsMap map = This<JsMap>(realm, t, "Map.prototype.forEach");
                JsFunction fn = realm.RequireFunction(Realm.Arg(args, 0), Realm.Describe(Realm.Arg(args, 0)));
                JsValue thisArg = Realm.Arg(args, 1);
                foreach ((JsValue k, JsValue v) in map.Table.Entries()) fn.Call(thisArg, new[] { v, k, map });
                return JsValue.Undefined;
            });

            JsNativeIterator Iterator(JsValue t, string method, Func<JsValue, JsValue, JsValue> select)
            {
                JsMap map = This<JsMap>(realm, t, method);
                return IteratorBuiltins.CreateNativeIterator(realm, "%MapIteratorPrototype%", "Map Iterator", map.Table.Entries().Select(e => select(e.Key, e.Value)));
            }
            realm.DefineMethod(proto, "keys", 0, (t, args) => Iterator(t, "Map.prototype.keys", (k, v) => k));
            realm.DefineMethod(proto, "values", 0, (t, args) => Iterator(t, "Map.prototype.values", (k, v) => v));
            NativeFunction entries = realm.DefineMethod(proto, "entries", 0, (t, args) => Iterator(t, "Map.prototype.entries", (k, v) => realm.CreateArray(new[] { k, v })));
            proto.DefineData(JsSymbol.Iterator, entries);

            realm.DefineMethod(ctor, "groupBy", 2, (t, args) =>
            {
                JsFunction fn = realm.RequireFunction(Realm.Arg(args, 1), "callback");
                var map = new JsMap(proto);
                double k = 0;
                foreach (JsValue v in IteratorBuiltins.Iterate(realm, realm.RequireCoercible(Realm.Arg(args, 0), "Map.groupBy")))
                {
                    JsValue key = fn.Call(JsValue.Undefined, new[] { v, k++ });
                    if (!map.Table.TryGet(key, out JsValue group))
                    {
                        group = realm.CreateArray();
                        map.Table.Set(key, group);
                    }
                    ((JsArray)group.AsObject).Push(v);
                }
                return map;
            });
        }

        private static void InstallSet(Realm realm)
        {
            var proto = new JsObject(realm.ObjectPrototype);
            realm.SetPrototype = proto;
            NativeFunction ctor = realm.DefineConstructor("Set", 0, proto,
                (t, args) => throw realm.TypeError("Constructor Set requires 'new'"),
                (args, newTarget) =>
                {
                    var set = new JsSet(realm.PrototypeFromConstructor(newTarget, proto));
                    JsValue iterable = Realm.Arg(args, 0);
                    if (iterable.IsNullish) return set;
                    JsFunction adder = realm.RequireFunction(set.Get("add"), "'set.add'");
                    foreach (JsValue v in IteratorBuiltins.Iterate(realm, iterable)) adder.Call(set, new[] { v });
                    return set;
                });
            realm.DefineSpeciesGetter(ctor);
            proto.DefineData(JsSymbol.ToStringTag, "Set", PropertyFlags.Configurable);

            realm.DefineMethod(proto, "add", 1, (t, args) =>
            {
                JsSet set = This<JsSet>(realm, t, "Set.prototype.add");
                JsValue v = Realm.Arg(args, 0);
                if (!set.Table.Has(v)) set.Table.Set(v, v);
                return t;
            });
            realm.DefineMethod(proto, "has", 1, (t, args) => This<JsSet>(realm, t, "Set.prototype.has").Table.Has(Realm.Arg(args, 0)));
            realm.DefineMethod(proto, "delete", 1, (t, args) => This<JsSet>(realm, t, "Set.prototype.delete").Table.Delete(Realm.Arg(args, 0)));
            realm.DefineMethod(proto, "clear", 0, (t, args) =>
            {
                This<JsSet>(realm, t, "Set.prototype.clear").Table.Clear();
                return JsValue.Undefined;
            });
            realm.DefineGetter(proto, "size", (t, args) => This<JsSet>(realm, t, "get Set.prototype.size").Table.Count);
            realm.DefineMethod(proto, "forEach", 1, (t, args) =>
            {
                JsSet set = This<JsSet>(realm, t, "Set.prototype.forEach");
                JsFunction fn = realm.RequireFunction(Realm.Arg(args, 0), Realm.Describe(Realm.Arg(args, 0)));
                JsValue thisArg = Realm.Arg(args, 1);
                foreach ((JsValue k, JsValue _) in set.Table.Entries()) fn.Call(thisArg, new[] { k, k, set });
                return JsValue.Undefined;
            });

            JsNativeIterator Iterator(JsValue t, string method, bool entries)
            {
                JsSet set = This<JsSet>(realm, t, method);
                return IteratorBuiltins.CreateNativeIterator(realm, "%SetIteratorPrototype%", "Set Iterator",
                    set.Table.Entries().Select(e => entries ? (JsValue)realm.CreateArray(new[] { e.Key, e.Key }) : e.Key));
            }
            NativeFunction values = realm.DefineMethod(proto, "values", 0, (t, args) => Iterator(t, "Set.prototype.values", false));
            proto.DefineData("keys", values);
            proto.DefineData(JsSymbol.Iterator, values);
            realm.DefineMethod(proto, "entries", 0, (t, args) => Iterator(t, "Set.prototype.entries", true));

            // ES2025 set methods (with set-like arguments simplified to Sets and arrays-of-values via keys())
            OrderedTable OtherKeys(JsValue other)
            {
                var table = new OrderedTable();
                if (other.IsObject && other.AsObject is JsSet s)
                {
                    foreach ((JsValue k, JsValue _) in s.Table.Entries()) table.Set(k, k);
                    return table;
                }
                JsObject o = realm.RequireObject(other, "Set operation argument");
                JsValue keys = realm.Invoke(o, "keys");
                IteratorRecord rec = new IteratorRecord(realm, keys, realm.RequireObject(keys, "keys iterator").Get("next"));
                while (rec.TryStep(out JsValue v)) table.Set(v, v);
                return table;
            }
            JsSet NewSet(IEnumerable<JsValue> items)
            {
                var result = new JsSet(proto);
                foreach (JsValue v in items) result.Table.Set(v, v);
                return result;
            }
            realm.DefineMethod(proto, "union", 1, (t, args) =>
            {
                JsSet set = This<JsSet>(realm, t, "Set.prototype.union");
                OrderedTable other = OtherKeys(Realm.Arg(args, 0));
                return NewSet(set.Table.Entries().Select(e => e.Key).Concat(other.Entries().Select(e => e.Key)).ToList());
            });
            realm.DefineMethod(proto, "intersection", 1, (t, args) =>
            {
                JsSet set = This<JsSet>(realm, t, "Set.prototype.intersection");
                OrderedTable other = OtherKeys(Realm.Arg(args, 0));
                return NewSet(set.Table.Entries().Select(e => e.Key).Where(other.Has).ToList());
            });
            realm.DefineMethod(proto, "difference", 1, (t, args) =>
            {
                JsSet set = This<JsSet>(realm, t, "Set.prototype.difference");
                OrderedTable other = OtherKeys(Realm.Arg(args, 0));
                return NewSet(set.Table.Entries().Select(e => e.Key).Where(k => !other.Has(k)).ToList());
            });
            realm.DefineMethod(proto, "symmetricDifference", 1, (t, args) =>
            {
                JsSet set = This<JsSet>(realm, t, "Set.prototype.symmetricDifference");
                OrderedTable other = OtherKeys(Realm.Arg(args, 0));
                var items = set.Table.Entries().Select(e => e.Key).Where(k => !other.Has(k)).ToList();
                items.AddRange(other.Entries().Select(e => e.Key).Where(k => !set.Table.Has(k)));
                return NewSet(items);
            });
            realm.DefineMethod(proto, "isSubsetOf", 1, (t, args) =>
            {
                JsSet set = This<JsSet>(realm, t, "Set.prototype.isSubsetOf");
                OrderedTable other = OtherKeys(Realm.Arg(args, 0));
                return set.Table.Entries().All(e => other.Has(e.Key));
            });
            realm.DefineMethod(proto, "isSupersetOf", 1, (t, args) =>
            {
                JsSet set = This<JsSet>(realm, t, "Set.prototype.isSupersetOf");
                OrderedTable other = OtherKeys(Realm.Arg(args, 0));
                return other.Entries().All(e => set.Table.Has(e.Key));
            });
            realm.DefineMethod(proto, "isDisjointFrom", 1, (t, args) =>
            {
                JsSet set = This<JsSet>(realm, t, "Set.prototype.isDisjointFrom");
                OrderedTable other = OtherKeys(Realm.Arg(args, 0));
                return !set.Table.Entries().Any(e => other.Has(e.Key));
            });
        }

        private static void InstallWeakMap(Realm realm)
        {
            var proto = new JsObject(realm.ObjectPrototype);
            realm.DefineConstructor("WeakMap", 0, proto,
                (t, args) => throw realm.TypeError("Constructor WeakMap requires 'new'"),
                (args, newTarget) =>
                {
                    var map = new JsWeakMap(realm.PrototypeFromConstructor(newTarget, proto));
                    JsValue iterable = Realm.Arg(args, 0);
                    if (iterable.IsNullish) return map;
                    JsFunction adder = realm.RequireFunction(map.Get("set"), "'weakmap.set'");
                    foreach (JsValue entry in IteratorBuiltins.Iterate(realm, iterable))
                    {
                        if (!entry.IsObject) throw realm.TypeError($"Iterator value {Realm.Describe(entry)} is not an entry object");
                        adder.Call(map, new[] { entry.AsObject.Get("0"), entry.AsObject.Get("1") });
                    }
                    return map;
                });
            proto.DefineData(JsSymbol.ToStringTag, "WeakMap", PropertyFlags.Configurable);

            realm.DefineMethod(proto, "get", 1, (t, args) =>
            {
                JsWeakMap map = This<JsWeakMap>(realm, t, "WeakMap.prototype.get");
                JsValue key = Realm.Arg(args, 0);
                return CanBeHeldWeakly(key) && map.Table.TryGetValue(WeakKey(key), out StrongBox<JsValue>? box) ? box.Value : JsValue.Undefined;
            });
            realm.DefineMethod(proto, "set", 2, (t, args) =>
            {
                JsWeakMap map = This<JsWeakMap>(realm, t, "WeakMap.prototype.set");
                JsValue key = Realm.Arg(args, 0);
                if (!CanBeHeldWeakly(key)) throw realm.TypeError($"Invalid value used as weak map key");
                map.Table.AddOrUpdate(WeakKey(key), new StrongBox<JsValue>(Realm.Arg(args, 1)));
                return t;
            });
            realm.DefineMethod(proto, "has", 1, (t, args) =>
            {
                JsWeakMap map = This<JsWeakMap>(realm, t, "WeakMap.prototype.has");
                JsValue key = Realm.Arg(args, 0);
                return CanBeHeldWeakly(key) && map.Table.TryGetValue(WeakKey(key), out _);
            });
            realm.DefineMethod(proto, "delete", 1, (t, args) =>
            {
                JsWeakMap map = This<JsWeakMap>(realm, t, "WeakMap.prototype.delete");
                JsValue key = Realm.Arg(args, 0);
                return CanBeHeldWeakly(key) && map.Table.Remove(WeakKey(key));
            });
        }

        private static void InstallWeakSet(Realm realm)
        {
            var proto = new JsObject(realm.ObjectPrototype);
            realm.DefineConstructor("WeakSet", 0, proto,
                (t, args) => throw realm.TypeError("Constructor WeakSet requires 'new'"),
                (args, newTarget) =>
                {
                    var set = new JsWeakSet(realm.PrototypeFromConstructor(newTarget, proto));
                    JsValue iterable = Realm.Arg(args, 0);
                    if (iterable.IsNullish) return set;
                    JsFunction adder = realm.RequireFunction(set.Get("add"), "'weakset.add'");
                    foreach (JsValue v in IteratorBuiltins.Iterate(realm, iterable)) adder.Call(set, new[] { v });
                    return set;
                });
            proto.DefineData(JsSymbol.ToStringTag, "WeakSet", PropertyFlags.Configurable);

            realm.DefineMethod(proto, "add", 1, (t, args) =>
            {
                JsWeakSet set = This<JsWeakSet>(realm, t, "WeakSet.prototype.add");
                JsValue v = Realm.Arg(args, 0);
                if (!CanBeHeldWeakly(v)) throw realm.TypeError("Invalid value used in weak set");
                set.Table.AddOrUpdate(WeakKey(v), true);
                return t;
            });
            realm.DefineMethod(proto, "has", 1, (t, args) =>
            {
                JsWeakSet set = This<JsWeakSet>(realm, t, "WeakSet.prototype.has");
                JsValue v = Realm.Arg(args, 0);
                return CanBeHeldWeakly(v) && set.Table.TryGetValue(WeakKey(v), out _);
            });
            realm.DefineMethod(proto, "delete", 1, (t, args) =>
            {
                JsWeakSet set = This<JsWeakSet>(realm, t, "WeakSet.prototype.delete");
                JsValue v = Realm.Arg(args, 0);
                return CanBeHeldWeakly(v) && set.Table.Remove(WeakKey(v));
            });
        }

        private static void InstallWeakRefs(Realm realm)
        {
            var proto = new JsObject(realm.ObjectPrototype);
            realm.DefineConstructor("WeakRef", 1, proto,
                (t, args) => throw realm.TypeError("Constructor WeakRef requires 'new'"),
                (args, newTarget) =>
                {
                    JsValue target = Realm.Arg(args, 0);
                    if (!CanBeHeldWeakly(target)) throw realm.TypeError("WeakRef: target must be an object");
                    return new JsWeakRef(realm.PrototypeFromConstructor(newTarget, proto), WeakKey(target));
                });
            proto.DefineData(JsSymbol.ToStringTag, "WeakRef", PropertyFlags.Configurable);
            realm.DefineMethod(proto, "deref", 0, (t, args) =>
            {
                JsWeakRef r = This<JsWeakRef>(realm, t, "WeakRef.prototype.deref");
                if (!r.Target.TryGetTarget(out object? target)) return JsValue.Undefined;
                return target is JsObject o ? o : (JsSymbol)target;
            });

            // Cleanup callbacks are never called: the engine has no hook into .NET garbage collection for them.
            var registryProto = new JsObject(realm.ObjectPrototype);
            realm.DefineConstructor("FinalizationRegistry", 1, registryProto,
                (t, args) => throw realm.TypeError("Constructor FinalizationRegistry requires 'new'"),
                (args, newTarget) =>
                {
                    realm.RequireFunction(Realm.Arg(args, 0), "FinalizationRegistry: cleanup");
                    return new JsObject(realm.PrototypeFromConstructor(newTarget, registryProto));
                });
            registryProto.DefineData(JsSymbol.ToStringTag, "FinalizationRegistry", PropertyFlags.Configurable);
            realm.DefineMethod(registryProto, "register", 2, (t, args) => JsValue.Undefined);
            realm.DefineMethod(registryProto, "unregister", 1, (t, args) => false);
        }
    }
}
