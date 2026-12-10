using System.Text;

namespace HomeScript.Runtime.Builtins
{
    // Array constructor, Array.from/of/isArray and the full Array.prototype. Methods are generic (they work on any
    // array-like "this"), with fast paths for plain dense arrays.
    public static class ArrayBuiltins
    {
        internal static JsObject Install(Realm realm)
        {
            var proto = new JsArray(realm.ObjectPrototype);

            NativeFunction ctor = realm.DefineConstructor("Array", 1, proto,
                (thisValue, args) => Construct(realm, proto, args),
                (args, newTarget) => Construct(realm, realm.PrototypeFromConstructor(newTarget, proto), args));
            realm.ArrayConstructor = ctor;
            realm.DefineSpeciesGetter(ctor);

            realm.DefineMethod(ctor, "isArray", 1, (t, args) => IsArray(Realm.Arg(args, 0)));
            realm.DefineMethod(ctor, "of", 0, (thisValue, args) =>
            {
                JsObject a = TypeConverter.IsConstructor(thisValue) && !ReferenceEquals(thisValue.AsObject, ctor)
                    ? realm.RequireObject(realm.Construct(thisValue, args.Length), "Array.of result")
                    : new JsArray(proto, args.Length);
                for (int k = 0; k < args.Length; k++) realm.CreateDataPropertyOrThrow(a, TypeConverter.IndexToString((uint)k), args[k]);
                realm.SetOrThrow(a, "length", args.Length);
                return a;
            });
            realm.DefineMethod(ctor, "from", 1, (thisValue, args) => From(realm, ctor, proto, thisValue, args));

            InstallPrototype(realm, proto);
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

        private static JsValue From(Realm realm, JsFunction arrayCtor, JsObject proto, JsValue thisValue, JsValue[] args)
        {
            JsValue items = Realm.Arg(args, 0);
            JsValue mapArg = Realm.Arg(args, 1);
            JsValue thisArg = Realm.Arg(args, 2);
            JsFunction? mapFn = mapArg.IsUndefined ? null : realm.RequireFunction(mapArg, Realm.Describe(mapArg));
            bool customCtor = TypeConverter.IsConstructor(thisValue) && !ReferenceEquals(thisValue.AsObject, arrayCtor);

            if (items.IsNullish) throw realm.TypeError($"{Realm.Describe(items)} is not iterable");
            JsValue usingIterator = realm.GetV(items, JsSymbol.Iterator.Key);
            if (!usingIterator.IsNullish)
            {
                JsObject a = customCtor ? realm.RequireObject(realm.Construct(thisValue), "Array.from result") : new JsArray(proto);
                double k = 0;
                foreach (JsValue next in IteratorBuiltins.Iterate(realm, items))
                {
                    JsValue v = mapFn != null ? mapFn.Call(thisArg, new[] { next, k }) : next;
                    realm.CreateDataPropertyOrThrow(a, TypeConverter.IndexKey(k), v);
                    k++;
                }
                realm.SetOrThrow(a, "length", k);
                return a;
            }

            JsObject arrayLike = TypeConverter.ToObject(realm, items);
            double len = LengthOfArrayLike(realm, arrayLike);
            JsObject result = customCtor ? realm.RequireObject(realm.Construct(thisValue, len), "Array.from result") : new JsArray(proto, (int)Math.Min(len, 1 << 20));
            for (double k = 0; k < len; k++)
            {
                JsValue kv = Get(arrayLike, k);
                JsValue v = mapFn != null ? mapFn.Call(thisArg, new[] { kv, k }) : kv;
                realm.CreateDataPropertyOrThrow(result, TypeConverter.IndexKey(k), v);
            }
            realm.SetOrThrow(result, "length", len);
            return result;
        }

        // ================================================================== helpers

        public static bool IsArray(JsValue v) => v.IsObject && v.AsObject is JsArray && v.AsObject is not JsArguments;

        public static double LengthOfArrayLike(Realm realm, JsObject o)
        {
            if (o is JsArray a) return a.Length;
            return TypeConverter.ToLength(realm, o.Get("length"));
        }

        // Kept for older call sites.
        public static double Length(Realm realm, JsObject o) => LengthOfArrayLike(realm, o);

        internal static JsValue Get(JsObject o, double index) =>
            index < uint.MaxValue ? o.GetIndex((uint)index) : o.Get(TypeConverter.IndexKey(index));

        internal static bool Has(JsObject o, double index)
        {
            if (o is JsArray a && index < uint.MaxValue && a.HasIndex((uint)index)) return true;
            return o.HasProperty(TypeConverter.IndexKey(index));
        }

        internal static void Set(Realm realm, JsObject o, double index, JsValue value)
        {
            if (o is JsArray a && index < uint.MaxValue - 1)
            {
                if (!a.SetIndex((uint)index, value)) throw realm.TypeError($"Cannot assign to read only property '{index}' of object");
                return;
            }
            realm.SetOrThrow(o, TypeConverter.IndexKey(index), value);
        }

        private static JsFunction Callback(Realm realm, JsValue[] args)
        {
            JsValue fn = Realm.Arg(args, 0);
            if (fn.AsFunction is { } f) return f;
            throw realm.TypeError($"{Realm.Describe(fn)} is not a function");
        }

        // ArraySpeciesCreate: honours constructor[Symbol.species] so subclasses get instances of themselves.
        internal static JsObject ArraySpeciesCreate(Realm realm, JsObject original, double length)
        {
            if (!IsArray(original)) return CreateSized(realm, length);
            JsValue c = original.Get("constructor");
            if (c.IsObject)
            {
                c = c.AsObject.Get(JsSymbol.Species.Key);
                if (c.IsNull) c = JsValue.Undefined;
            }
            if (c.IsUndefined || (c.IsObject && ReferenceEquals(c.AsObject, realm.ArrayConstructor))) return CreateSized(realm, length);
            if (!TypeConverter.IsConstructor(c)) throw realm.TypeError("object.constructor[Symbol.species] is not a constructor");
            return realm.RequireObject(realm.Construct(c, length), "species result");
        }

        private static JsArray CreateSized(Realm realm, double length)
        {
            if (length > uint.MaxValue - 1) throw realm.RangeError("Invalid array length");
            var a = new JsArray(realm.ArrayPrototype, (int)Math.Min(length, 1 << 16));
            if (length > 0) a.Set("length", length);
            return a;
        }

        // Guards against cycles ([a] where a contains itself) the way browsers do: the inner occurrence becomes "".
        [ThreadStatic] private static HashSet<JsObject>? _joining;

        private static string Join(Realm realm, JsObject o, string separator, bool locale)
        {
            _joining ??= new HashSet<JsObject>(ReferenceEqualityComparer.Instance);
            if (!_joining.Add(o)) return string.Empty;
            try
            {
                double len = LengthOfArrayLike(realm, o);
                var sb = new StringBuilder();
                for (double i = 0; i < len; i++)
                {
                    if (i > 0) sb.Append(separator);
                    JsValue v = Get(o, i);
                    if (v.IsNullish) continue;
                    sb.Append(locale ? TypeConverter.ToString(realm, realm.Invoke(v, "toLocaleString")) : TypeConverter.ToString(realm, v));
                }
                return sb.ToString();
            }
            finally
            {
                _joining.Remove(o);
            }
        }

        public static string Join(Realm realm, JsObject o, string separator) => Join(realm, o, separator, locale: false);

        // ================================================================== Array.prototype

        private static void InstallPrototype(Realm realm, JsObject proto)
        {
            JsObject O(JsValue t) => TypeConverter.ToObject(realm, t);

            realm.DefineMethod(proto, "at", 1, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                double rel = TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 0));
                double k = rel >= 0 ? rel : len + rel;
                return k < 0 || k >= len ? JsValue.Undefined : Get(o, k);
            });

            realm.DefineMethod(proto, "concat", 1, (t, args) =>
            {
                JsObject o = O(t);
                JsObject a = ArraySpeciesCreate(realm, o, 0);
                double n = 0;
                var items = new JsValue[args.Length + 1];
                items[0] = o;
                args.CopyTo(items, 1);
                foreach (JsValue e in items)
                {
                    if (IsConcatSpreadable(e))
                    {
                        JsObject eo = e.AsObject;
                        double len = LengthOfArrayLike(realm, eo);
                        if (n + len > 9007199254740991) throw realm.TypeError("Invalid array length");
                        for (double k = 0; k < len; k++, n++)
                        {
                            if (Has(eo, k)) realm.CreateDataPropertyOrThrow(a, TypeConverter.IndexKey(n), Get(eo, k));
                        }
                    }
                    else
                    {
                        realm.CreateDataPropertyOrThrow(a, TypeConverter.IndexKey(n), e);
                        n++;
                    }
                }
                realm.SetOrThrow(a, "length", n);
                return a;
            });

            realm.DefineMethod(proto, "copyWithin", 2, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                double to = TypeConverter.RelativeIndex(realm, Realm.Arg(args, 0), len, 0);
                double from = TypeConverter.RelativeIndex(realm, Realm.Arg(args, 1), len, 0);
                double final = TypeConverter.RelativeIndex(realm, Realm.Arg(args, 2), len, len);
                double count = Math.Min(final - from, len - to);
                int dir = 1;
                if (from < to && to < from + count)
                {
                    dir = -1;
                    from += count - 1;
                    to += count - 1;
                }
                for (; count > 0; count--, from += dir, to += dir)
                {
                    if (Has(o, from)) Set(realm, o, to, Get(o, from));
                    else realm.DeleteOrThrow(o, TypeConverter.IndexKey(to));
                }
                return o;
            });

            realm.DefineMethod(proto, "entries", 0, (t, args) => IteratorBuiltins.CreateArrayIterator(realm, O(t), IteratorBuiltins.ArrayIterationKind.Entries));
            realm.DefineMethod(proto, "keys", 0, (t, args) => IteratorBuiltins.CreateArrayIterator(realm, O(t), IteratorBuiltins.ArrayIterationKind.Keys));
            NativeFunction values = realm.DefineMethod(proto, "values", 0, (t, args) => IteratorBuiltins.CreateArrayIterator(realm, O(t), IteratorBuiltins.ArrayIterationKind.Values));
            proto.DefineData(JsSymbol.Iterator, values);
            realm.ArrayValuesFunction = values;

            realm.DefineMethod(proto, "every", 1, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                JsFunction fn = Callback(realm, args);
                JsValue thisArg = Realm.Arg(args, 1);
                for (double k = 0; k < len; k++)
                {
                    if (!Has(o, k)) continue;
                    if (!TypeConverter.ToBoolean(fn.Call(thisArg, new[] { Get(o, k), k, o }))) return false;
                }
                return true;
            });

            realm.DefineMethod(proto, "some", 1, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                JsFunction fn = Callback(realm, args);
                JsValue thisArg = Realm.Arg(args, 1);
                for (double k = 0; k < len; k++)
                {
                    if (!Has(o, k)) continue;
                    if (TypeConverter.ToBoolean(fn.Call(thisArg, new[] { Get(o, k), k, o }))) return true;
                }
                return false;
            });

            realm.DefineMethod(proto, "forEach", 1, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                JsFunction fn = Callback(realm, args);
                JsValue thisArg = Realm.Arg(args, 1);
                for (double k = 0; k < len; k++)
                {
                    if (Has(o, k)) fn.Call(thisArg, new[] { Get(o, k), k, o });
                }
                return JsValue.Undefined;
            });

            realm.DefineMethod(proto, "map", 1, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                JsFunction fn = Callback(realm, args);
                JsValue thisArg = Realm.Arg(args, 1);
                JsObject a = ArraySpeciesCreate(realm, o, len);
                for (double k = 0; k < len; k++)
                {
                    if (!Has(o, k)) continue;
                    realm.CreateDataPropertyOrThrow(a, TypeConverter.IndexKey(k), fn.Call(thisArg, new[] { Get(o, k), k, o }));
                }
                return a;
            });

            realm.DefineMethod(proto, "filter", 1, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                JsFunction fn = Callback(realm, args);
                JsValue thisArg = Realm.Arg(args, 1);
                JsObject a = ArraySpeciesCreate(realm, o, 0);
                double to = 0;
                for (double k = 0; k < len; k++)
                {
                    if (!Has(o, k)) continue;
                    JsValue v = Get(o, k);
                    if (TypeConverter.ToBoolean(fn.Call(thisArg, new[] { v, k, o }))) realm.CreateDataPropertyOrThrow(a, TypeConverter.IndexKey(to++), v);
                }
                return a;
            });

            realm.DefineMethod(proto, "fill", 1, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                JsValue value = Realm.Arg(args, 0);
                double k = TypeConverter.RelativeIndex(realm, Realm.Arg(args, 1), len, 0);
                double final = TypeConverter.RelativeIndex(realm, Realm.Arg(args, 2), len, len);
                for (; k < final; k++) Set(realm, o, k, value);
                return o;
            });

            DefineFind(realm, proto, "find", fromEnd: false, returnIndex: false);
            DefineFind(realm, proto, "findIndex", fromEnd: false, returnIndex: true);
            DefineFind(realm, proto, "findLast", fromEnd: true, returnIndex: false);
            DefineFind(realm, proto, "findLastIndex", fromEnd: true, returnIndex: true);

            realm.DefineMethod(proto, "flat", 0, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                double depth = Realm.Arg(args, 0).IsUndefined ? 1 : TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 0));
                if (depth < 0) depth = 0;
                JsObject a = ArraySpeciesCreate(realm, o, 0);
                Flatten(realm, a, o, len, 0, depth, null, JsValue.Undefined);
                return a;
            });

            realm.DefineMethod(proto, "flatMap", 1, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                JsFunction fn = Callback(realm, args);
                JsObject a = ArraySpeciesCreate(realm, o, 0);
                Flatten(realm, a, o, len, 0, 1, fn, Realm.Arg(args, 1));
                return a;
            });

            realm.DefineMethod(proto, "includes", 1, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                if (len == 0) return false;
                double k = TypeConverter.RelativeIndex(realm, Realm.Arg(args, 1), len, 0);
                JsValue search = Realm.Arg(args, 0);
                for (; k < len; k++)
                {
                    if (SameValueZero(Get(o, k), search)) return true;
                }
                return false;
            });

            realm.DefineMethod(proto, "indexOf", 1, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                if (len == 0) return -1;
                double k = TypeConverter.RelativeIndex(realm, Realm.Arg(args, 1), len, 0);
                JsValue search = Realm.Arg(args, 0);
                for (; k < len; k++)
                {
                    if (Has(o, k) && StrictEquals(Get(o, k), search)) return k;
                }
                return -1;
            });

            realm.DefineMethod(proto, "lastIndexOf", 1, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                if (len == 0) return -1;
                double k = len - 1;
                if (args.Length > 1)
                {
                    double n = TypeConverter.ToIntegerOrInfinity(realm, args[1]);
                    k = n >= 0 ? Math.Min(n, len - 1) : len + n;
                }
                JsValue search = Realm.Arg(args, 0);
                for (; k >= 0; k--)
                {
                    if (Has(o, k) && StrictEquals(Get(o, k), search)) return k;
                }
                return -1;
            });

            realm.DefineMethod(proto, "join", 1, (t, args) =>
            {
                JsObject o = O(t);
                string sep = Realm.Arg(args, 0).IsUndefined ? "," : TypeConverter.ToString(realm, Realm.Arg(args, 0));
                return Join(realm, o, sep, locale: false);
            });

            realm.DefineMethod(proto, "toString", 0, (t, args) =>
            {
                JsObject o = O(t);
                if (o.Get("join") is { IsObject: true } j && j.AsObject is JsFunction join) return join.Call(o, Array.Empty<JsValue>());
                return ObjectBuiltins.ObjectToString(realm, o);
            });

            realm.DefineMethod(proto, "toLocaleString", 0, (t, args) => Join(realm, O(t), ",", locale: true));

            realm.DefineMethod(proto, "pop", 0, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                if (len == 0)
                {
                    realm.SetOrThrow(o, "length", 0);
                    return JsValue.Undefined;
                }
                string key = TypeConverter.IndexKey(len - 1);
                JsValue last = o.Get(key);
                realm.DeleteOrThrow(o, key);
                realm.SetOrThrow(o, "length", len - 1);
                return last;
            });

            realm.DefineMethod(proto, "push", 1, (t, args) =>
            {
                JsObject o = O(t);
                if (o is JsArray array && array.DenseStorageIfSimple() is { } list && o.Prototype == realm.ArrayPrototype)
                {
                    if ((double)list.Count + args.Length > uint.MaxValue - 1) throw realm.TypeError("Pushing elements past the maximum array length");
                    list.AddRange(args);
                    array.DenseLengthChanged();
                    return array.Length;
                }
                double len = LengthOfArrayLike(realm, o);
                if (len + args.Length > 9007199254740991) throw realm.TypeError("Pushing elements past the maximum array length");
                foreach (JsValue v in args) Set(realm, o, len++, v);
                realm.SetOrThrow(o, "length", len);
                return len;
            });

            realm.DefineMethod(proto, "reduce", 1, (t, args) => Reduce(realm, O(t), args, fromEnd: false));
            realm.DefineMethod(proto, "reduceRight", 1, (t, args) => Reduce(realm, O(t), args, fromEnd: true));

            realm.DefineMethod(proto, "reverse", 0, (t, args) =>
            {
                JsObject o = O(t);
                if (o is JsArray array && array.DenseStorageIfSimple() is { } list)
                {
                    list.Reverse();
                    return o;
                }
                double len = LengthOfArrayLike(realm, o);
                double middle = Math.Floor(len / 2);
                for (double lower = 0; lower < middle; lower++)
                {
                    double upper = len - lower - 1;
                    bool lowerExists = Has(o, lower), upperExists = Has(o, upper);
                    JsValue lowerValue = lowerExists ? Get(o, lower) : JsValue.Undefined;
                    JsValue upperValue = upperExists ? Get(o, upper) : JsValue.Undefined;
                    if (lowerExists && upperExists)
                    {
                        Set(realm, o, lower, upperValue);
                        Set(realm, o, upper, lowerValue);
                    }
                    else if (upperExists)
                    {
                        Set(realm, o, lower, upperValue);
                        realm.DeleteOrThrow(o, TypeConverter.IndexKey(upper));
                    }
                    else if (lowerExists)
                    {
                        realm.DeleteOrThrow(o, TypeConverter.IndexKey(lower));
                        Set(realm, o, upper, lowerValue);
                    }
                }
                return o;
            });

            realm.DefineMethod(proto, "shift", 0, (t, args) =>
            {
                JsObject o = O(t);
                if (o is JsArray array && array.DenseStorageIfSimple() is { } list && o.Prototype == realm.ArrayPrototype)
                {
                    if (list.Count == 0) return JsValue.Undefined;
                    JsValue first = list[0];
                    list.RemoveAt(0);
                    array.DenseLengthChanged();
                    return first;
                }
                double len = LengthOfArrayLike(realm, o);
                if (len == 0)
                {
                    realm.SetOrThrow(o, "length", 0);
                    return JsValue.Undefined;
                }
                JsValue result = Get(o, 0);
                for (double k = 1; k < len; k++)
                {
                    if (Has(o, k)) Set(realm, o, k - 1, Get(o, k));
                    else realm.DeleteOrThrow(o, TypeConverter.IndexKey(k - 1));
                }
                realm.DeleteOrThrow(o, TypeConverter.IndexKey(len - 1));
                realm.SetOrThrow(o, "length", len - 1);
                return result;
            });

            realm.DefineMethod(proto, "unshift", 1, (t, args) =>
            {
                JsObject o = O(t);
                if (o is JsArray array && array.DenseStorageIfSimple() is { } list && o.Prototype == realm.ArrayPrototype)
                {
                    list.InsertRange(0, args);
                    array.DenseLengthChanged();
                    return array.Length;
                }
                double len = LengthOfArrayLike(realm, o);
                int count = args.Length;
                if (count > 0)
                {
                    if (len + count > 9007199254740991) throw realm.TypeError("Invalid array length");
                    for (double k = len; k > 0; k--)
                    {
                        double from = k - 1, to = k + count - 1;
                        if (Has(o, from)) Set(realm, o, to, Get(o, from));
                        else realm.DeleteOrThrow(o, TypeConverter.IndexKey(to));
                    }
                    for (int j = 0; j < count; j++) Set(realm, o, j, args[j]);
                }
                realm.SetOrThrow(o, "length", len + count);
                return len + count;
            });

            realm.DefineMethod(proto, "slice", 2, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                double k = TypeConverter.RelativeIndex(realm, Realm.Arg(args, 0), len, 0);
                double final = TypeConverter.RelativeIndex(realm, Realm.Arg(args, 1), len, len);
                double count = Math.Max(final - k, 0);
                JsObject a = ArraySpeciesCreate(realm, o, count);
                double n = 0;
                for (; k < final; k++, n++)
                {
                    if (Has(o, k)) realm.CreateDataPropertyOrThrow(a, TypeConverter.IndexKey(n), Get(o, k));
                }
                realm.SetOrThrow(a, "length", n);
                return a;
            });

            realm.DefineMethod(proto, "sort", 1, (t, args) =>
            {
                JsValue cmp = Realm.Arg(args, 0);
                if (!cmp.IsUndefined && !TypeConverter.IsCallable(cmp)) throw realm.TypeError("The comparison function must be either a function or undefined");
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                List<JsValue> sorted = SortIndexedProperties(realm, o, len, cmp.AsFunction, skipHoles: true);
                double i = 0;
                for (; i < sorted.Count; i++) Set(realm, o, i, sorted[(int)i]);
                for (; i < len; i++)
                {
                    if (Has(o, i)) realm.DeleteOrThrow(o, TypeConverter.IndexKey(i));
                }
                return o;
            });

            realm.DefineMethod(proto, "splice", 2, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                double start = TypeConverter.RelativeIndex(realm, Realm.Arg(args, 0), len, 0);
                double deleteCount;
                if (args.Length == 0) deleteCount = 0;
                else if (args.Length == 1) deleteCount = len - start;
                else deleteCount = Math.Clamp(TypeConverter.ToIntegerOrInfinity(realm, args[1]), 0, len - start);
                JsValue[] items = args.Length > 2 ? args[2..] : Array.Empty<JsValue>();
                if (len + items.Length - deleteCount > 9007199254740991) throw realm.TypeError("Invalid array length");

                if (o is JsArray array && array.DenseStorageIfSimple() is { } list && o.Prototype == realm.ArrayPrototype && IsPlainSpecies(realm, array))
                {
                    List<JsValue> removed = list.GetRange((int)start, (int)deleteCount);
                    list.RemoveRange((int)start, (int)deleteCount);
                    list.InsertRange((int)start, items);
                    array.DenseLengthChanged();
                    return realm.CreateArray(removed);
                }

                JsObject a = ArraySpeciesCreate(realm, o, deleteCount);
                for (double k = 0; k < deleteCount; k++)
                {
                    if (Has(o, start + k)) realm.CreateDataPropertyOrThrow(a, TypeConverter.IndexKey(k), Get(o, start + k));
                }
                realm.SetOrThrow(a, "length", deleteCount);

                int itemCount = items.Length;
                if (itemCount < deleteCount)
                {
                    for (double k = start; k < len - deleteCount; k++)
                    {
                        double from = k + deleteCount, to = k + itemCount;
                        if (Has(o, from)) Set(realm, o, to, Get(o, from));
                        else realm.DeleteOrThrow(o, TypeConverter.IndexKey(to));
                    }
                    for (double k = len; k > len - deleteCount + itemCount; k--) realm.DeleteOrThrow(o, TypeConverter.IndexKey(k - 1));
                }
                else if (itemCount > deleteCount)
                {
                    for (double k = len - deleteCount; k > start; k--)
                    {
                        double from = k + deleteCount - 1, to = k + itemCount - 1;
                        if (Has(o, from)) Set(realm, o, to, Get(o, from));
                        else realm.DeleteOrThrow(o, TypeConverter.IndexKey(to));
                    }
                }
                for (int j = 0; j < itemCount; j++) Set(realm, o, start + j, items[j]);
                realm.SetOrThrow(o, "length", len - deleteCount + itemCount);
                return a;
            });

            // ES2023 copying methods
            realm.DefineMethod(proto, "toReversed", 0, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                var items = new List<JsValue>();
                for (double k = len - 1; k >= 0; k--) items.Add(Get(o, k));
                return realm.CreateArray(items);
            });
            realm.DefineMethod(proto, "toSorted", 1, (t, args) =>
            {
                JsValue cmp = Realm.Arg(args, 0);
                if (!cmp.IsUndefined && !TypeConverter.IsCallable(cmp)) throw realm.TypeError("The comparison function must be either a function or undefined");
                JsObject o = O(t);
                return realm.CreateArray(SortIndexedProperties(realm, o, LengthOfArrayLike(realm, o), cmp.AsFunction, skipHoles: false));
            });
            realm.DefineMethod(proto, "toSpliced", 2, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                double start = TypeConverter.RelativeIndex(realm, Realm.Arg(args, 0), len, 0);
                double skip = args.Length == 0 ? 0 : args.Length == 1 ? len - start : Math.Clamp(TypeConverter.ToIntegerOrInfinity(realm, args[1]), 0, len - start);
                var items = new List<JsValue>();
                for (double k = 0; k < start; k++) items.Add(Get(o, k));
                if (args.Length > 2) items.AddRange(args[2..]);
                for (double k = start + skip; k < len; k++) items.Add(Get(o, k));
                return realm.CreateArray(items);
            });
            realm.DefineMethod(proto, "with", 2, (t, args) =>
            {
                JsObject o = O(t);
                double len = LengthOfArrayLike(realm, o);
                double rel = TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 0));
                double index = rel >= 0 ? rel : len + rel;
                if (index >= len || index < 0) throw realm.RangeError("Invalid index");
                var items = new List<JsValue>();
                for (double k = 0; k < len; k++) items.Add(k == index ? Realm.Arg(args, 1) : Get(o, k));
                return realm.CreateArray(items);
            });

            var unscopables = new JsObject(null);
            foreach (string name in new[] { "at", "copyWithin", "entries", "fill", "find", "findIndex", "findLast", "findLastIndex", "flat", "flatMap", "includes", "keys", "toReversed", "toSorted", "toSpliced", "values" })
            {
                unscopables.DefineOwnProperty(name, new PropertyDescriptor(true));
            }
            proto.DefineData(JsSymbol.Unscopables, unscopables, PropertyFlags.Configurable);
        }

        private static bool IsPlainSpecies(Realm realm, JsArray array)
        {
            if (array.GetOwnProperty("constructor") != null) return false;
            JsValue c = realm.ArrayPrototype.Get("constructor");
            if (!c.IsObject || !ReferenceEquals(c.AsObject, realm.ArrayConstructor)) return false;
            JsValue species = realm.ArrayConstructor.Get(JsSymbol.Species.Key);
            return species.IsObject && ReferenceEquals(species.AsObject, realm.ArrayConstructor);
        }

        private static bool IsConcatSpreadable(JsValue e)
        {
            if (!e.IsObject) return false;
            JsValue spreadable = e.AsObject.Get(JsSymbol.IsConcatSpreadable.Key);
            if (!spreadable.IsUndefined) return TypeConverter.ToBoolean(spreadable);
            return IsArray(e);
        }

        private static void DefineFind(Realm realm, JsObject proto, string name, bool fromEnd, bool returnIndex)
        {
            realm.DefineMethod(proto, name, 1, (t, args) =>
            {
                JsObject o = TypeConverter.ToObject(realm, t);
                double len = LengthOfArrayLike(realm, o);
                JsFunction fn = Callback(realm, args);
                JsValue thisArg = Realm.Arg(args, 1);
                for (double i = 0; i < len; i++)
                {
                    double k = fromEnd ? len - 1 - i : i;
                    JsValue v = Get(o, k);
                    if (TypeConverter.ToBoolean(fn.Call(thisArg, new[] { v, k, o }))) return returnIndex ? k : v;
                }
                return returnIndex ? -1 : JsValue.Undefined;
            });
        }

        private static double Flatten(Realm realm, JsObject target, JsObject source, double sourceLen, double start, double depth, JsFunction? mapper, JsValue thisArg)
        {
            double targetIndex = start;
            for (double k = 0; k < sourceLen; k++)
            {
                if (!Has(source, k)) continue;
                JsValue element = Get(source, k);
                if (mapper != null) element = mapper.Call(thisArg, new[] { element, k, source });
                if (depth > 0 && IsArray(element))
                {
                    JsObject eo = element.AsObject;
                    targetIndex = Flatten(realm, target, eo, LengthOfArrayLike(realm, eo), targetIndex, depth - 1, null, JsValue.Undefined);
                }
                else
                {
                    realm.CreateDataPropertyOrThrow(target, TypeConverter.IndexKey(targetIndex), element);
                    targetIndex++;
                }
            }
            return targetIndex;
        }

        private static JsValue Reduce(Realm realm, JsObject o, JsValue[] args, bool fromEnd)
        {
            double len = LengthOfArrayLike(realm, o);
            JsFunction fn = Callback(realm, args);
            double k = fromEnd ? len - 1 : 0;
            double step = fromEnd ? -1 : 1;
            bool InRange(double i) => fromEnd ? i >= 0 : i < len;

            JsValue acc;
            if (args.Length >= 2)
            {
                acc = args[1];
            }
            else
            {
                bool found = false;
                acc = JsValue.Undefined;
                for (; InRange(k) && !found; k += step)
                {
                    if (Has(o, k))
                    {
                        acc = Get(o, k);
                        found = true;
                    }
                }
                if (!found) throw realm.TypeError("Reduce of empty array with no initial value");
            }
            for (; InRange(k); k += step)
            {
                if (Has(o, k)) acc = fn.Call(JsValue.Undefined, new[] { acc, Get(o, k), k, o });
            }
            return acc;
        }

        // SortIndexedProperties + CompareArrayElements: undefined sorts last; the sort is stable (merge sort).
        internal static List<JsValue> SortIndexedProperties(Realm realm, JsObject o, double len, JsFunction? comparator, bool skipHoles)
        {
            var items = new List<JsValue>();
            int undefinedCount = 0;
            for (double k = 0; k < len; k++)
            {
                if (skipHoles && !Has(o, k)) continue;
                JsValue v = Get(o, k);
                if (v.IsUndefined) undefinedCount++;
                else items.Add(v);
            }

            JsValue[] sorted;
            if (comparator == null)
            {
                var keyed = items.Select(v => (Key: TypeConverter.ToString(realm, v), Value: v)).ToArray();
                MergeSort(keyed, (a, b) => string.CompareOrdinal(a.Key, b.Key));
                sorted = keyed.Select(p => p.Value).ToArray();
            }
            else
            {
                sorted = items.ToArray();
                MergeSort(sorted, (a, b) =>
                {
                    double r = TypeConverter.ToNumber(realm, comparator.Call(JsValue.Undefined, new[] { a, b }));
                    return double.IsNaN(r) || r == 0 ? 0 : r < 0 ? -1 : 1;
                });
            }

            var result = new List<JsValue>(sorted.Length + undefinedCount);
            result.AddRange(sorted);
            for (int i = 0; i < undefinedCount; i++) result.Add(JsValue.Undefined);
            return result;
        }

        // Stable, and tolerant of inconsistent comparators (Array.Sort can throw on those).
        internal static void MergeSort<T>(T[] items, Comparison<T> compare)
        {
            if (items.Length < 2) return;
            var buffer = new T[items.Length];
            for (int width = 1; width < items.Length; width *= 2)
            {
                for (int lo = 0; lo < items.Length; lo += 2 * width)
                {
                    int mid = Math.Min(lo + width, items.Length);
                    int hi = Math.Min(lo + 2 * width, items.Length);
                    int i = lo, j = mid, k = lo;
                    while (i < mid && j < hi) buffer[k++] = compare(items[j], items[i]) < 0 ? items[j++] : items[i++];
                    while (i < mid) buffer[k++] = items[i++];
                    while (j < hi) buffer[k++] = items[j++];
                }
                Array.Copy(buffer, items, items.Length);
            }
        }

        internal static bool StrictEquals(JsValue a, JsValue b) => Interpreter.Operators.StrictEquals(a, b);

        internal static bool SameValueZero(JsValue a, JsValue b) => Interpreter.Operators.SameValueZero(a, b);
    }
}
