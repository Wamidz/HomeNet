namespace HomeScript.Runtime.Builtins
{
    // An iterator implemented in C# (array, string, map, set and regexp-match iterators). The JS-visible
    // next() lives on a per-kind prototype and checks that the receiver is an iterator of that kind.
    public sealed class JsNativeIterator : JsObject
    {
        private IEnumerator<JsValue>? _source;

        public string Kind { get; }

        public JsNativeIterator(JsObject prototype, string kind, IEnumerator<JsValue> source) : base(prototype)
        {
            Kind = kind;
            _source = source;
        }

        public override string ClassName => Kind;

        public bool TryNext(out JsValue value)
        {
            if (_source != null)
            {
                bool moved;
                try
                {
                    moved = _source.MoveNext();
                }
                catch
                {
                    _source = null;
                    throw;
                }
                if (moved)
                {
                    value = _source.Current;
                    return true;
                }
                _source.Dispose();
                _source = null;
            }
            value = JsValue.Undefined;
            return false;
        }
    }

    // One in-progress iteration over a JS iterator (GetIterator's Iterator Record).
    public sealed class IteratorRecord
    {
        private readonly Realm _realm;

        public JsValue Iterator { get; }
        public JsValue NextMethod { get; }
        public bool Done { get; private set; }

        public IteratorRecord(Realm realm, JsValue iterator, JsValue nextMethod)
        {
            _realm = realm;
            Iterator = iterator;
            NextMethod = nextMethod;
        }

        // IteratorStep + IteratorValue. Returns false when the iterator is done. If next() throws, the record is
        // marked done so the iterator is not closed afterwards (as the spec requires).
        public bool TryStep(out JsValue value)
        {
            value = JsValue.Undefined;
            if (Done) return false;
            Done = true;

            // Fast path for our own iterators: no result object allocation
            if (Iterator.IsObject && Iterator.AsObject is JsNativeIterator native && NextMethod.AsFunction is NativeFunction nf && nf.IntrinsicNextKind == native.Kind)
            {
                if (!native.TryNext(out value)) return false;
                Done = false;
                return true;
            }

            JsFunction next = _realm.RequireFunction(NextMethod, "iterator.next");
            JsValue result = next.Call(Iterator, Array.Empty<JsValue>());
            if (!result.IsObject) throw _realm.TypeError($"Iterator result {Realm.Describe(result)} is not an object");
            JsObject r = result.AsObject;
            if (TypeConverter.ToBoolean(r.Get("done"))) return false;
            value = r.Get("value");
            Done = false;
            return true;
        }

        // IteratorClose for a normal completion (break, return): errors from return() propagate.
        public void Close()
        {
            if (Done) return;
            Done = true;
            JsFunction? ret = _realm.GetMethod(Iterator, "return");
            if (ret == null) return;
            JsValue result = ret.Call(Iterator, Array.Empty<JsValue>());
            if (!result.IsObject) throw _realm.TypeError("Iterator result is not an object");
        }

        // IteratorClose for a throw completion: return() is called but its errors are dropped in favour of the original.
        public void CloseSuppressed()
        {
            if (Done) return;
            Done = true;
            try
            {
                JsFunction? ret = _realm.GetMethod(Iterator, "return");
                ret?.Call(Iterator, Array.Empty<JsValue>());
            }
            catch (Exception ex) when (Realm.IsCatchable(ex))
            {
            }
        }
    }

    // %IteratorPrototype%, the native iterator prototypes, and the iteration helpers built-ins and the interpreter share.
    public static class IteratorBuiltins
    {
        internal static void Install(Realm realm)
        {
            var iteratorProto = new JsObject(realm.ObjectPrototype);
            realm.DefineMethod(iteratorProto, JsSymbol.Iterator, 0, (t, a) => t);
            realm.IteratorPrototype = iteratorProto;

            realm.ArrayIteratorPrototype = CreateIteratorPrototype(realm, "Array Iterator", out NativeFunction arrayNext);
            realm.ArrayIteratorNext = arrayNext;
            realm.Intrinsics["%StringIteratorPrototype%"] = CreateIteratorPrototype(realm, "String Iterator", out _);
            realm.Intrinsics["%MapIteratorPrototype%"] = CreateIteratorPrototype(realm, "Map Iterator", out _);
            realm.Intrinsics["%SetIteratorPrototype%"] = CreateIteratorPrototype(realm, "Set Iterator", out _);
            realm.Intrinsics["%RegExpStringIteratorPrototype%"] = CreateIteratorPrototype(realm, "RegExp String Iterator", out _);
        }

        private static JsObject CreateIteratorPrototype(Realm realm, string kind, out NativeFunction next)
        {
            var proto = new JsObject(realm.IteratorPrototype);
            next = realm.DefineMethod(proto, "next", 0, (thisValue, args) =>
            {
                if (!thisValue.IsObject || thisValue.AsObject is not JsNativeIterator it || it.Kind != kind)
                {
                    throw realm.TypeError($"next method called on incompatible receiver {Realm.Describe(thisValue)}");
                }
                return it.TryNext(out JsValue value) ? CreateIterResult(realm, value, false) : CreateIterResult(realm, JsValue.Undefined, true);
            });
            next.IntrinsicNextKind = kind;
            proto.DefineData(JsSymbol.ToStringTag, kind, PropertyFlags.Configurable);
            return proto;
        }

        public static JsObject CreateIterResult(Realm realm, JsValue value, bool done)
        {
            JsObject r = realm.CreateObject();
            r.DefineOwnProperty("value", new PropertyDescriptor(value));
            r.DefineOwnProperty("done", new PropertyDescriptor(done));
            return r;
        }

        public static JsNativeIterator CreateNativeIterator(Realm realm, string prototypeName, string kind, IEnumerable<JsValue> source) =>
            new JsNativeIterator(realm.Intrinsics[prototypeName], kind, source.GetEnumerator());

        // ------------------------------------------------------------------ array iterators

        public enum ArrayIterationKind
        {
            Keys,
            Values,
            Entries
        }

        public static JsNativeIterator CreateArrayIterator(Realm realm, JsObject array, ArrayIterationKind kind) =>
            new JsNativeIterator(realm.ArrayIteratorPrototype, "Array Iterator", ArrayIteration(realm, array, kind).GetEnumerator());

        private static IEnumerable<JsValue> ArrayIteration(Realm realm, JsObject o, ArrayIterationKind kind)
        {
            for (double i = 0; ; i++)
            {
                double length = o is JsTypedArray ta ? ta.CheckedLength(realm) : ArrayBuiltins.LengthOfArrayLike(realm, o);
                if (i >= length) yield break;
                switch (kind)
                {
                    case ArrayIterationKind.Keys:
                        yield return i;
                        break;
                    case ArrayIterationKind.Values:
                        yield return o.Get(TypeConverter.IndexKey(i));
                        break;
                    default:
                        yield return realm.CreateArray(new JsValue[] { i, o.Get(TypeConverter.IndexKey(i)) });
                        break;
                }
            }
        }

        // String iteration by code point (surrogate pairs stay together).
        public static IEnumerable<JsValue> StringCodePoints(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    yield return s.Substring(i, 2);
                    i++;
                }
                else
                {
                    yield return s[i].ToString();
                }
            }
        }

        // ------------------------------------------------------------------ GetIterator and friends

        // GetIterator(obj, sync). "describe" names the value in the "is not iterable" error.
        public static IteratorRecord GetIterator(Realm realm, JsValue value, Func<string>? describe = null)
        {
            JsValue method = value.IsNullish ? JsValue.Undefined : realm.GetV(value, JsSymbol.Iterator.Key);
            if (!TypeConverter.IsCallable(method))
            {
                throw realm.TypeError($"{describe?.Invoke() ?? Realm.Describe(value)} is not iterable");
            }
            JsValue iterator = method.AsFunction!.Call(value, Array.Empty<JsValue>());
            if (!iterator.IsObject) throw realm.TypeError("Result of the Symbol.iterator method is not an object");
            return new IteratorRecord(realm, iterator, iterator.AsObject.Get("next"));
        }

        // True when iterating this value would just walk an array with the built-in array iterator, so callers
        // can index the array directly instead of going through iterator objects.
        public static bool IsPlainArrayIteration(Realm realm, JsValue value, out JsArray array)
        {
            array = null!;
            if (!value.IsObject || value.AsObject is not JsArray a) return false;
            if (!ReferenceEquals(a.Get(JsSymbol.Iterator.Key, a).AsFunction, realm.ArrayValuesFunction)) return false;
            if (!ReferenceEquals(realm.ArrayIteratorPrototype.Get("next").AsFunction, realm.ArrayIteratorNext)) return false;
            array = a;
            return true;
        }

        public static bool IsPlainStringIteration(Realm realm, JsValue value, out string text)
        {
            text = string.Empty;
            string? s = value.IsString ? value.AsString
                : value.IsObject && value.AsObject is JsPrimitiveObject { PrimitiveValue.IsString: true } w ? w.PrimitiveValue.AsString : null;
            if (s == null) return false;
            if (!ReferenceEquals(realm.StringPrototype.Get(JsSymbol.Iterator.Key).AsFunction, realm.StringIteratorFunction)) return false;
            if (value.IsObject && value.AsObject.HasOwnProperty(JsSymbol.Iterator.Key)) return false;
            text = s;
            return true;
        }

        // Every value an iterable produces. Arrays and strings with untouched built-in iterators skip the
        // protocol. If the consumer stops early (or throws), the iterator is closed.
        public static IEnumerable<JsValue> Iterate(Realm realm, JsValue value, Func<string>? describe = null)
        {
            if (IsPlainArrayIteration(realm, value, out JsArray array))
            {
                for (uint i = 0; i < array.Length; i++) yield return array.GetIndex(i);
                yield break;
            }
            if (IsPlainStringIteration(realm, value, out string text))
            {
                foreach (JsValue v in StringCodePoints(text)) yield return v;
                yield break;
            }

            IteratorRecord record = GetIterator(realm, value, describe);
            try
            {
                while (record.TryStep(out JsValue item)) yield return item;
            }
            finally
            {
                record.CloseSuppressed();
            }
        }
    }
}
