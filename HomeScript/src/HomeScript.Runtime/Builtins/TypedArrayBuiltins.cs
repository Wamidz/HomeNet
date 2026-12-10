using System.Buffers.Binary;
using System.Text;

namespace HomeScript.Runtime.Builtins
{
    public sealed class JsArrayBuffer : JsObject
    {
        public byte[] Data { get; private set; }
        public bool Detached { get; private set; }

        public JsArrayBuffer(JsObject? prototype, int byteLength) : base(prototype)
        {
            Data = new byte[byteLength];
        }

        public JsArrayBuffer(JsObject? prototype, byte[] data) : base(prototype)
        {
            Data = data;
        }

        public override string ClassName => "ArrayBuffer";

        public int ByteLength => Detached ? 0 : Data.Length;

        public void Detach()
        {
            Data = Array.Empty<byte>();
            Detached = true;
        }
    }

    public enum TypedArrayKind
    {
        Int8,
        Uint8,
        Uint8Clamped,
        Int16,
        Uint16,
        Int32,
        Uint32,
        Float32,
        Float64
    }

    // An integer-indexed exotic object: element reads and writes go straight to the backing ArrayBuffer.
    public sealed class JsTypedArray : JsObject
    {
        public TypedArrayKind Kind { get; }
        public JsArrayBuffer Buffer { get; }
        public int ByteOffset { get; }
        private readonly int _length;

        public JsTypedArray(JsObject? prototype, TypedArrayKind kind, JsArrayBuffer buffer, int byteOffset, int length) : base(prototype)
        {
            Kind = kind;
            Buffer = buffer;
            ByteOffset = byteOffset;
            _length = length;
        }

        public override string ClassName => Kind + "Array";

        public static int ElementSize(TypedArrayKind kind) => kind switch
        {
            TypedArrayKind.Int8 or TypedArrayKind.Uint8 or TypedArrayKind.Uint8Clamped => 1,
            TypedArrayKind.Int16 or TypedArrayKind.Uint16 => 2,
            TypedArrayKind.Int32 or TypedArrayKind.Uint32 or TypedArrayKind.Float32 => 4,
            _ => 8
        };

        public int ElementSizeBytes => ElementSize(Kind);
        public int Length => Buffer.Detached ? 0 : _length;
        public int ByteLength => Length * ElementSizeBytes;

        public double CheckedLength(Realm realm)
        {
            if (Buffer.Detached) throw realm.TypeError("Cannot perform operation on a detached ArrayBuffer");
            return _length;
        }

        public double GetElement(int index)
        {
            Span<byte> span = Buffer.Data.AsSpan(ByteOffset + index * ElementSizeBytes);
            return Kind switch
            {
                TypedArrayKind.Int8 => (sbyte)span[0],
                TypedArrayKind.Uint8 or TypedArrayKind.Uint8Clamped => span[0],
                TypedArrayKind.Int16 => BinaryPrimitives.ReadInt16LittleEndian(span),
                TypedArrayKind.Uint16 => BinaryPrimitives.ReadUInt16LittleEndian(span),
                TypedArrayKind.Int32 => BinaryPrimitives.ReadInt32LittleEndian(span),
                TypedArrayKind.Uint32 => BinaryPrimitives.ReadUInt32LittleEndian(span),
                TypedArrayKind.Float32 => BinaryPrimitives.ReadSingleLittleEndian(span),
                _ => BinaryPrimitives.ReadDoubleLittleEndian(span)
            };
        }

        public void SetElement(int index, double value)
        {
            Span<byte> span = Buffer.Data.AsSpan(ByteOffset + index * ElementSizeBytes);
            switch (Kind)
            {
                case TypedArrayKind.Int8: span[0] = (byte)TypeConverter.ToInt8(value); break;
                case TypedArrayKind.Uint8: span[0] = TypeConverter.ToUint8(value); break;
                case TypedArrayKind.Uint8Clamped: span[0] = TypeConverter.ToUint8Clamp(value); break;
                case TypedArrayKind.Int16: BinaryPrimitives.WriteInt16LittleEndian(span, TypeConverter.ToInt16(value)); break;
                case TypedArrayKind.Uint16: BinaryPrimitives.WriteUInt16LittleEndian(span, TypeConverter.ToUint16(value)); break;
                case TypedArrayKind.Int32: BinaryPrimitives.WriteInt32LittleEndian(span, TypeConverter.ToInt32(value)); break;
                case TypedArrayKind.Uint32: BinaryPrimitives.WriteUInt32LittleEndian(span, TypeConverter.ToUint32(value)); break;
                case TypedArrayKind.Float32: BinaryPrimitives.WriteSingleLittleEndian(span, (float)value); break;
                default: BinaryPrimitives.WriteDoubleLittleEndian(span, value); break;
            }
        }

        // CanonicalNumericIndexString: "1", "-0", "1.5", "NaN" are numeric keys; typed arrays never look them up elsewhere.
        private static bool TryNumericKey(string key, out double index)
        {
            if (TypeConverter.TryGetArrayIndex(key, out uint u))
            {
                index = u;
                return true;
            }
            index = double.NaN;
            if (key.Length == 0) return false;
            char c = key[0];
            if (!(char.IsAsciiDigit(c) || c == '-' || c == 'I' || c == 'N')) return false;
            if (key == "-0")
            {
                index = -0.0;
                return true;
            }
            double n = TypeConverter.StringToNumber(key);
            if (NumberFormatter.ToJsString(n) != key) return false;
            index = n;
            return true;
        }

        private bool IsValidIndex(double index) =>
            !Buffer.Detached && index == Math.Floor(index) && !(index == 0 && double.IsNegative(index)) && index >= 0 && index < _length;

        public override PropertyDescriptor? GetOwnProperty(string key)
        {
            if (TryNumericKey(key, out double index))
            {
                return IsValidIndex(index) ? new PropertyDescriptor(GetElement((int)index), PropertyFlags.All) : null;
            }
            return base.GetOwnProperty(key);
        }

        public override bool DefineOwnProperty(string key, PropertyDescriptor descriptor)
        {
            if (TryNumericKey(key, out double index))
            {
                if (!IsValidIndex(index) || descriptor.IsAccessor) return false;
                SetElement((int)index, TypeConverter.ToNumberNoObjects(descriptor.Value.IsObject ? JsValue.NaN : descriptor.Value));
                return true;
            }
            return base.DefineOwnProperty(key, descriptor);
        }

        public override JsValue Get(string key, JsValue receiver)
        {
            if (TryNumericKey(key, out double index)) return IsValidIndex(index) ? GetElement((int)index) : JsValue.Undefined;
            return base.Get(key, receiver);
        }

        public override bool Set(string key, JsValue value, JsValue receiver)
        {
            if (TryNumericKey(key, out double index) && ReferenceEquals(receiver.As<JsObject>(), this))
            {
                double n = value.IsNumber ? value.AsNumber : TypeConverter.ToNumber(Realm.CurrentFor(this), value);
                if (IsValidIndex(index)) SetElement((int)index, n);
                return true;
            }
            return base.Set(key, value, receiver);
        }

        public override JsValue GetIndex(uint index) => index < Length ? GetElement((int)index) : JsValue.Undefined;

        public override bool SetIndex(uint index, JsValue value) => Set(TypeConverter.IndexToString(index), value, this);

        public override bool Delete(string key)
        {
            if (TryNumericKey(key, out double index)) return !IsValidIndex(index);
            return base.Delete(key);
        }

        public override IEnumerable<string> OwnKeys()
        {
            var keys = new List<string>(Length);
            for (int i = 0; i < Length; i++) keys.Add(TypeConverter.IndexToString((uint)i));
            keys.AddRange(base.OwnKeys());
            return keys;
        }
    }

    // DataView
    public sealed class JsDataView : JsObject
    {
        public JsArrayBuffer Buffer { get; }
        public int ByteOffset { get; }
        public int ByteLength { get; }

        public JsDataView(JsObject? prototype, JsArrayBuffer buffer, int byteOffset, int byteLength) : base(prototype)
        {
            Buffer = buffer;
            ByteOffset = byteOffset;
            ByteLength = byteLength;
        }

        public override string ClassName => "DataView";
    }

    // ArrayBuffer, DataView, %TypedArray% and the nine concrete typed array constructors.
    internal static class TypedArrayBuiltins
    {
        public static void Install(Realm realm)
        {
            InstallArrayBuffer(realm);
            InstallDataView(realm);
            InstallTypedArrays(realm);
        }

        // ================================================================== ArrayBuffer

        private static void InstallArrayBuffer(Realm realm)
        {
            var proto = new JsObject(realm.ObjectPrototype);
            realm.ArrayBufferPrototype = proto;
            NativeFunction ctor = realm.DefineConstructor("ArrayBuffer", 1, proto,
                (t, args) => throw realm.TypeError("Constructor ArrayBuffer requires 'new'"),
                (args, newTarget) =>
                {
                    double len = TypeConverter.ToIndex(realm, Realm.Arg(args, 0));
                    if (len > int.MaxValue - 64) throw realm.RangeError("Array buffer allocation failed");
                    return new JsArrayBuffer(realm.PrototypeFromConstructor(newTarget, proto), (int)len);
                });
            realm.DefineSpeciesGetter(ctor);
            proto.DefineData(JsSymbol.ToStringTag, "ArrayBuffer", PropertyFlags.Configurable);

            realm.DefineMethod(ctor, "isView", 1, (t, args) => Realm.Arg(args, 0) is { IsObject: true } v && (v.AsObject is JsTypedArray || v.AsObject is JsDataView));

            JsArrayBuffer This(JsValue t) => t.IsObject && t.AsObject is JsArrayBuffer b ? b : throw realm.TypeError("Receiver is not an ArrayBuffer");
            realm.DefineGetter(proto, "byteLength", (t, args) => This(t).ByteLength);
            realm.DefineGetter(proto, "detached", (t, args) => This(t).Detached);
            realm.DefineMethod(proto, "slice", 2, (t, args) =>
            {
                JsArrayBuffer buffer = This(t);
                if (buffer.Detached) throw realm.TypeError("Cannot perform ArrayBuffer.prototype.slice on a detached ArrayBuffer");
                int len = buffer.ByteLength;
                int first = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 0), len, 0);
                int final = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 1), len, len);
                int newLen = Math.Max(final - first, 0);
                JsValue c = realm.SpeciesConstructor(buffer, ctor);
                JsArrayBuffer result;
                if (c.IsObject && ReferenceEquals(c.AsObject, ctor)) result = new JsArrayBuffer(proto, newLen);
                else result = realm.Construct(c, newLen).AsObject as JsArrayBuffer ?? throw realm.TypeError("Species constructor did not return an ArrayBuffer");
                if (result.ByteLength < newLen) throw realm.TypeError("Species constructor returned a too small ArrayBuffer");
                Array.Copy(buffer.Data, first, result.Data, 0, newLen);
                return result;
            });
            realm.DefineMethod(proto, "transfer", 0, (t, args) =>
            {
                JsArrayBuffer buffer = This(t);
                if (buffer.Detached) throw realm.TypeError("Cannot transfer a detached ArrayBuffer");
                int newLen = Realm.Arg(args, 0).IsUndefined ? buffer.ByteLength : (int)TypeConverter.ToIndex(realm, args[0]);
                var copy = new byte[newLen];
                Array.Copy(buffer.Data, copy, Math.Min(newLen, buffer.ByteLength));
                buffer.Detach();
                return new JsArrayBuffer(proto, copy);
            });
        }

        // ================================================================== DataView

        private static void InstallDataView(Realm realm)
        {
            var proto = new JsObject(realm.ObjectPrototype);
            realm.DefineConstructor("DataView", 1, proto,
                (t, args) => throw realm.TypeError("Constructor DataView requires 'new'"),
                (args, newTarget) =>
                {
                    if (!(Realm.Arg(args, 0) is { IsObject: true } b && b.AsObject is JsArrayBuffer buffer)) throw realm.TypeError("First argument to DataView constructor must be an ArrayBuffer");
                    double offset = TypeConverter.ToIndex(realm, Realm.Arg(args, 1));
                    if (buffer.Detached) throw realm.TypeError("Cannot construct a DataView on a detached ArrayBuffer");
                    if (offset > buffer.ByteLength) throw realm.RangeError($"Start offset {offset} is outside the bounds of the buffer");
                    double length = Realm.Arg(args, 2).IsUndefined ? buffer.ByteLength - offset : TypeConverter.ToIndex(realm, args[2]);
                    if (offset + length > buffer.ByteLength) throw realm.RangeError($"Invalid DataView length {length}");
                    return new JsDataView(realm.PrototypeFromConstructor(newTarget, proto), buffer, (int)offset, (int)length);
                });
            proto.DefineData(JsSymbol.ToStringTag, "DataView", PropertyFlags.Configurable);

            JsDataView This(JsValue t) => t.IsObject && t.AsObject is JsDataView v ? v : throw realm.TypeError("Receiver is not a DataView");
            realm.DefineGetter(proto, "buffer", (t, args) => This(t).Buffer);
            realm.DefineGetter(proto, "byteLength", (t, args) => This(t).ByteLength);
            realm.DefineGetter(proto, "byteOffset", (t, args) => This(t).ByteOffset);

            Span<byte> Slot(JsDataView view, JsValue requestIndex, int size)
            {
                double index = TypeConverter.ToIndex(realm, requestIndex);
                if (view.Buffer.Detached) throw realm.TypeError("Cannot perform DataView operation on a detached ArrayBuffer");
                if (index + size > view.ByteLength) throw realm.RangeError("Offset is outside the bounds of the DataView");
                return view.Buffer.Data.AsSpan(view.ByteOffset + (int)index, size);
            }

            void Accessors(string name, int size, Func<byte[], double> read, Func<double, byte[]> write)
            {
                realm.DefineMethod(proto, "get" + name, 1, (t, args) =>
                {
                    JsDataView view = This(t);
                    bool little = TypeConverter.ToBoolean(Realm.Arg(args, 1));
                    byte[] bytes = Slot(view, Realm.Arg(args, 0), size).ToArray();
                    if (!little && size > 1) Array.Reverse(bytes);
                    return read(bytes);
                });
                realm.DefineMethod(proto, "set" + name, 2, (t, args) =>
                {
                    JsDataView view = This(t);
                    double value = TypeConverter.ToNumber(realm, Realm.Arg(args, 1));
                    bool little = TypeConverter.ToBoolean(Realm.Arg(args, 2));
                    Span<byte> slot = Slot(view, Realm.Arg(args, 0), size);
                    byte[] bytes = write(value);
                    if (!little && size > 1) Array.Reverse(bytes);
                    bytes.CopyTo(slot);
                    return JsValue.Undefined;
                });
            }

            Accessors("Int8", 1, b => (sbyte)b[0], v => new[] { (byte)TypeConverter.ToInt8(v) });
            Accessors("Uint8", 1, b => b[0], v => new[] { TypeConverter.ToUint8(v) });
            Accessors("Int16", 2, b => BinaryPrimitives.ReadInt16LittleEndian(b), v => { var b = new byte[2]; BinaryPrimitives.WriteInt16LittleEndian(b, TypeConverter.ToInt16(v)); return b; });
            Accessors("Uint16", 2, b => BinaryPrimitives.ReadUInt16LittleEndian(b), v => { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, TypeConverter.ToUint16(v)); return b; });
            Accessors("Int32", 4, b => BinaryPrimitives.ReadInt32LittleEndian(b), v => { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, TypeConverter.ToInt32(v)); return b; });
            Accessors("Uint32", 4, b => BinaryPrimitives.ReadUInt32LittleEndian(b), v => { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, TypeConverter.ToUint32(v)); return b; });
            Accessors("Float32", 4, b => BinaryPrimitives.ReadSingleLittleEndian(b), v => { var b = new byte[4]; BinaryPrimitives.WriteSingleLittleEndian(b, (float)v); return b; });
            Accessors("Float64", 8, b => BinaryPrimitives.ReadDoubleLittleEndian(b), v => { var b = new byte[8]; BinaryPrimitives.WriteDoubleLittleEndian(b, v); return b; });
        }

        // ================================================================== %TypedArray%

        private static void InstallTypedArrays(Realm realm)
        {
            var taProto = new JsObject(realm.ObjectPrototype);
            NativeFunction taCtor = realm.CreateFunction("TypedArray", 0,
                (t, args) => throw realm.TypeError("Abstract class TypedArray not directly constructable"),
                (args, newTarget) => throw realm.TypeError("Abstract class TypedArray not directly constructable"));
            ObjectBuiltins.LinkConstructor(taCtor, taProto);
            realm.DefineSpeciesGetter(taCtor);
            realm.Intrinsics["%TypedArray%"] = taCtor;
            realm.Intrinsics["%TypedArray.prototype%"] = taProto;

            var ctors = new Dictionary<TypedArrayKind, NativeFunction>();
            var protos = new Dictionary<TypedArrayKind, JsObject>();
            foreach (TypedArrayKind kind in Enum.GetValues<TypedArrayKind>())
            {
                var proto = new JsObject(taProto);
                string name = kind + "Array";
                TypedArrayKind k = kind;
                NativeFunction ctor = realm.DefineConstructor(name, 3, proto,
                    (t, args) => throw realm.TypeError($"Constructor {name} requires 'new'"),
                    (args, newTarget) => Construct(realm, k, realm.PrototypeFromConstructor(newTarget, proto), args));
                ctor.Prototype = taCtor;
                ctor.DefineData("BYTES_PER_ELEMENT", JsTypedArray.ElementSize(kind), PropertyFlags.None);
                proto.DefineData("BYTES_PER_ELEMENT", JsTypedArray.ElementSize(kind), PropertyFlags.None);
                ctors[kind] = ctor;
                protos[kind] = proto;
                realm.Intrinsics["%" + name + "%"] = ctor;
            }

            JsTypedArray This(JsValue t, string method)
            {
                if (t.IsObject && t.AsObject is JsTypedArray ta)
                {
                    if (ta.Buffer.Detached) throw realm.TypeError($"Cannot perform {method} on a detached ArrayBuffer");
                    return ta;
                }
                throw realm.TypeError($"this is not a typed array.");
            }

            JsTypedArray SpeciesCreate(JsTypedArray exemplar, params JsValue[] args)
            {
                JsValue c = realm.SpeciesConstructor(exemplar, ctors[exemplar.Kind]);
                JsValue result = realm.Construct(c, args);
                if (!(result.IsObject && result.AsObject is JsTypedArray ta)) throw realm.TypeError("Species constructor did not return a TypedArray");
                if (args.Length == 1 && args[0].IsNumber && ta.Length < args[0].AsNumber) throw realm.TypeError("Species constructor returned a too short TypedArray");
                return ta;
            }

            JsTypedArray CreateFromConstructor(JsValue c, params JsValue[] args)
            {
                JsValue result = realm.Construct(c, args);
                if (!(result.IsObject && result.AsObject is JsTypedArray ta)) throw realm.TypeError("Constructor did not return a TypedArray");
                return ta;
            }

            // Statics
            realm.DefineMethod(taCtor, "from", 1, (t, args) =>
            {
                JsValue source = Realm.Arg(args, 0);
                JsFunction? mapFn = Realm.Arg(args, 1).IsUndefined ? null : realm.RequireFunction(args[1], "TypedArray.from: mapper");
                JsValue thisArg = Realm.Arg(args, 2);
                var values = new List<JsValue>();
                JsValue usingIterator = source.IsNullish ? JsValue.Undefined : realm.GetV(source, JsSymbol.Iterator.Key);
                if (!usingIterator.IsNullish) values.AddRange(IteratorBuiltins.Iterate(realm, source));
                else
                {
                    JsObject o = TypeConverter.ToObject(realm, source);
                    double len = ArrayBuiltins.LengthOfArrayLike(realm, o);
                    for (double i = 0; i < len; i++) values.Add(ArrayBuiltins.Get(o, i));
                }
                JsTypedArray target = CreateFromConstructor(t, values.Count);
                for (int i = 0; i < values.Count; i++)
                {
                    JsValue v = mapFn != null ? mapFn.Call(thisArg, new[] { values[i], i }) : values[i];
                    target.Set(TypeConverter.IndexToString((uint)i), v, target);
                }
                return target;
            });
            realm.DefineMethod(taCtor, "of", 0, (t, args) =>
            {
                JsTypedArray target = CreateFromConstructor(t, args.Length);
                for (int i = 0; i < args.Length; i++) target.Set(TypeConverter.IndexToString((uint)i), args[i], target);
                return target;
            });

            // Accessors
            realm.DefineGetter(taProto, "buffer", (t, args) => t.IsObject && t.AsObject is JsTypedArray ta ? ta.Buffer : throw realm.TypeError("this is not a typed array."));
            realm.DefineGetter(taProto, "byteLength", (t, args) => t.IsObject && t.AsObject is JsTypedArray ta ? ta.ByteLength : throw realm.TypeError("this is not a typed array."));
            realm.DefineGetter(taProto, "byteOffset", (t, args) => t.IsObject && t.AsObject is JsTypedArray ta ? (ta.Buffer.Detached ? 0 : ta.ByteOffset) : throw realm.TypeError("this is not a typed array."));
            realm.DefineGetter(taProto, "length", (t, args) => t.IsObject && t.AsObject is JsTypedArray ta ? ta.Length : throw realm.TypeError("this is not a typed array."));
            NativeFunction tagGetter = realm.CreateFunction("get [Symbol.toStringTag]", 0, (t, args) =>
                t.IsObject && t.AsObject is JsTypedArray ta ? ta.Kind + "Array" : JsValue.Undefined);
            taProto.DefineAccessor(JsSymbol.ToStringTag.Key, tagGetter, null, PropertyFlags.Configurable);

            // Iteration
            realm.DefineMethod(taProto, "entries", 0, (t, args) => IteratorBuiltins.CreateArrayIterator(realm, This(t, "entries"), IteratorBuiltins.ArrayIterationKind.Entries));
            realm.DefineMethod(taProto, "keys", 0, (t, args) => IteratorBuiltins.CreateArrayIterator(realm, This(t, "keys"), IteratorBuiltins.ArrayIterationKind.Keys));
            NativeFunction values = realm.DefineMethod(taProto, "values", 0, (t, args) => IteratorBuiltins.CreateArrayIterator(realm, This(t, "values"), IteratorBuiltins.ArrayIterationKind.Values));
            taProto.DefineData(JsSymbol.Iterator, values);

            JsFunction Fn(JsValue[] args) => realm.RequireFunction(Realm.Arg(args, 0), Realm.Describe(Realm.Arg(args, 0)));

            realm.DefineMethod(taProto, "at", 1, (t, args) =>
            {
                JsTypedArray ta = This(t, "at");
                double rel = TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 0));
                double k = rel >= 0 ? rel : ta.Length + rel;
                return k < 0 || k >= ta.Length ? JsValue.Undefined : ta.GetElement((int)k);
            });
            realm.DefineMethod(taProto, "copyWithin", 2, (t, args) =>
            {
                JsTypedArray ta = This(t, "copyWithin");
                int len = ta.Length;
                int to = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 0), len, 0);
                int from = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 1), len, 0);
                int final = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 2), len, len);
                int count = Math.Min(final - from, len - to);
                if (count > 0)
                {
                    int size = ta.ElementSizeBytes;
                    Array.Copy(ta.Buffer.Data, ta.ByteOffset + from * size, ta.Buffer.Data, ta.ByteOffset + to * size, count * size);
                }
                return ta;
            });
            realm.DefineMethod(taProto, "every", 1, (t, args) =>
            {
                JsTypedArray ta = This(t, "every");
                JsFunction fn = Fn(args);
                for (int i = 0; i < ta.Length; i++)
                {
                    if (!TypeConverter.ToBoolean(fn.Call(Realm.Arg(args, 1), new JsValue[] { ta.GetElement(i), i, ta }))) return false;
                }
                return true;
            });
            realm.DefineMethod(taProto, "some", 1, (t, args) =>
            {
                JsTypedArray ta = This(t, "some");
                JsFunction fn = Fn(args);
                for (int i = 0; i < ta.Length; i++)
                {
                    if (TypeConverter.ToBoolean(fn.Call(Realm.Arg(args, 1), new JsValue[] { ta.GetElement(i), i, ta }))) return true;
                }
                return false;
            });
            realm.DefineMethod(taProto, "fill", 1, (t, args) =>
            {
                JsTypedArray ta = This(t, "fill");
                double value = TypeConverter.ToNumber(realm, Realm.Arg(args, 0));
                int len = ta.Length;
                int k = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 1), len, 0);
                int final = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 2), len, len);
                for (; k < final && k < ta.Length; k++) ta.SetElement(k, value);
                return ta;
            });
            realm.DefineMethod(taProto, "filter", 1, (t, args) =>
            {
                JsTypedArray ta = This(t, "filter");
                JsFunction fn = Fn(args);
                var kept = new List<double>();
                for (int i = 0; i < ta.Length; i++)
                {
                    double v = ta.GetElement(i);
                    if (TypeConverter.ToBoolean(fn.Call(Realm.Arg(args, 1), new JsValue[] { v, i, ta }))) kept.Add(v);
                }
                JsTypedArray result = SpeciesCreate(ta, kept.Count);
                for (int i = 0; i < kept.Count; i++) result.SetElement(i, kept[i]);
                return result;
            });
            foreach ((string name, bool fromEnd, bool index) in new[] { ("find", false, false), ("findIndex", false, true), ("findLast", true, false), ("findLastIndex", true, true) })
            {
                realm.DefineMethod(taProto, name, 1, (t, args) =>
                {
                    JsTypedArray ta = This(t, name);
                    JsFunction fn = Fn(args);
                    int len = ta.Length;
                    for (int j = 0; j < len; j++)
                    {
                        int i = fromEnd ? len - 1 - j : j;
                        JsValue v = ta.GetIndex((uint)i);
                        if (TypeConverter.ToBoolean(fn.Call(Realm.Arg(args, 1), new JsValue[] { v, i, ta }))) return index ? i : v;
                    }
                    return index ? -1 : JsValue.Undefined;
                });
            }
            realm.DefineMethod(taProto, "forEach", 1, (t, args) =>
            {
                JsTypedArray ta = This(t, "forEach");
                JsFunction fn = Fn(args);
                for (int i = 0; i < ta.Length; i++) fn.Call(Realm.Arg(args, 1), new JsValue[] { ta.GetElement(i), i, ta });
                return JsValue.Undefined;
            });
            realm.DefineMethod(taProto, "includes", 1, (t, args) =>
            {
                JsTypedArray ta = This(t, "includes");
                int len = ta.Length;
                if (len == 0) return false;
                int k = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 1), len, 0);
                JsValue search = Realm.Arg(args, 0);
                for (; k < ta.Length; k++)
                {
                    if (ArrayBuiltins.SameValueZero(ta.GetElement(k), search)) return true;
                }
                return false;
            });
            realm.DefineMethod(taProto, "indexOf", 1, (t, args) =>
            {
                JsTypedArray ta = This(t, "indexOf");
                int len = ta.Length;
                if (len == 0) return -1;
                int k = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 1), len, 0);
                JsValue search = Realm.Arg(args, 0);
                for (; k < ta.Length; k++)
                {
                    if (ArrayBuiltins.StrictEquals(ta.GetElement(k), search)) return k;
                }
                return -1;
            });
            realm.DefineMethod(taProto, "lastIndexOf", 1, (t, args) =>
            {
                JsTypedArray ta = This(t, "lastIndexOf");
                int len = ta.Length;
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
                    if (k < ta.Length && ArrayBuiltins.StrictEquals(ta.GetElement((int)k), search)) return k;
                }
                return -1;
            });
            realm.DefineMethod(taProto, "join", 1, (t, args) =>
            {
                JsTypedArray ta = This(t, "join");
                string sep = Realm.Arg(args, 0).IsUndefined ? "," : TypeConverter.ToString(realm, args[0]);
                var sb = new StringBuilder();
                for (int i = 0; i < ta.Length; i++)
                {
                    if (i > 0) sb.Append(sep);
                    sb.Append(NumberFormatter.ToJsString(ta.GetElement(i)));
                }
                return sb.ToString();
            });
            realm.DefineMethod(taProto, "map", 1, (t, args) =>
            {
                JsTypedArray ta = This(t, "map");
                JsFunction fn = Fn(args);
                JsTypedArray result = SpeciesCreate(ta, ta.Length);
                for (int i = 0; i < ta.Length; i++)
                {
                    JsValue v = fn.Call(Realm.Arg(args, 1), new JsValue[] { ta.GetElement(i), i, ta });
                    result.Set(TypeConverter.IndexToString((uint)i), v, result);
                }
                return result;
            });
            foreach ((string name, bool right) in new[] { ("reduce", false), ("reduceRight", true) })
            {
                realm.DefineMethod(taProto, name, 1, (t, args) =>
                {
                    JsTypedArray ta = This(t, name);
                    JsFunction fn = Fn(args);
                    int len = ta.Length;
                    int k = right ? len - 1 : 0, step = right ? -1 : 1;
                    JsValue acc;
                    if (args.Length >= 2) acc = args[1];
                    else
                    {
                        if (len == 0) throw realm.TypeError("Reduce of empty array with no initial value");
                        acc = ta.GetElement(k);
                        k += step;
                    }
                    for (; k >= 0 && k < len; k += step) acc = fn.Call(JsValue.Undefined, new JsValue[] { acc, ta.GetIndex((uint)k), k, ta });
                    return acc;
                });
            }
            realm.DefineMethod(taProto, "reverse", 0, (t, args) =>
            {
                JsTypedArray ta = This(t, "reverse");
                for (int lo = 0, hi = ta.Length - 1; lo < hi; lo++, hi--)
                {
                    double a = ta.GetElement(lo);
                    ta.SetElement(lo, ta.GetElement(hi));
                    ta.SetElement(hi, a);
                }
                return ta;
            });
            realm.DefineMethod(taProto, "set", 1, (t, args) =>
            {
                JsTypedArray target = This(t, "set");
                double offset = TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 1));
                if (offset < 0) throw realm.RangeError("offset is out of bounds");
                JsValue source = Realm.Arg(args, 0);
                if (source.IsObject && source.AsObject is JsTypedArray src)
                {
                    if (src.Length + offset > target.Length) throw realm.RangeError("offset is out of bounds");
                    double[] copy = new double[src.Length];
                    for (int i = 0; i < copy.Length; i++) copy[i] = src.GetElement(i);
                    for (int i = 0; i < copy.Length; i++) target.SetElement((int)offset + i, copy[i]);
                    return JsValue.Undefined;
                }
                JsObject o = TypeConverter.ToObject(realm, source);
                double len = ArrayBuiltins.LengthOfArrayLike(realm, o);
                if (len + offset > target.Length) throw realm.RangeError("offset is out of bounds");
                for (double i = 0; i < len; i++)
                {
                    double v = TypeConverter.ToNumber(realm, ArrayBuiltins.Get(o, i));
                    if (offset + i < target.Length) target.SetElement((int)(offset + i), v);
                }
                return JsValue.Undefined;
            });
            realm.DefineMethod(taProto, "slice", 2, (t, args) =>
            {
                JsTypedArray ta = This(t, "slice");
                int len = ta.Length;
                int k = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 0), len, 0);
                int final = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 1), len, len);
                int count = Math.Max(final - k, 0);
                JsTypedArray result = SpeciesCreate(ta, count);
                for (int n = 0; k < final && k < ta.Length; k++, n++) result.Set(TypeConverter.IndexToString((uint)n), ta.GetElement(k), result);
                return result;
            });
            realm.DefineMethod(taProto, "sort", 1, (t, args) =>
            {
                JsValue cmp = Realm.Arg(args, 0);
                if (!cmp.IsUndefined && !TypeConverter.IsCallable(cmp)) throw realm.TypeError("The comparison function must be either a function or undefined");
                JsTypedArray ta = This(t, "sort");
                double[] items = SortedValues(realm, ta, cmp.AsFunction);
                for (int i = 0; i < items.Length && i < ta.Length; i++) ta.SetElement(i, items[i]);
                return ta;
            });
            realm.DefineMethod(taProto, "subarray", 2, (t, args) =>
            {
                if (!(t.IsObject && t.AsObject is JsTypedArray ta)) throw realm.TypeError("this is not a typed array.");
                int len = ta.Length;
                int begin = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 0), len, 0);
                int end = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 1), len, len);
                int newLength = Math.Max(end - begin, 0);
                JsValue c = realm.SpeciesConstructor(ta, ctors[ta.Kind]);
                return CreateFromConstructor(c, ta.Buffer, ta.ByteOffset + begin * ta.ElementSizeBytes, newLength);
            });
            realm.DefineMethod(taProto, "toLocaleString", 0, (t, args) =>
            {
                JsTypedArray ta = This(t, "toLocaleString");
                var parts = new List<string>();
                for (int i = 0; i < ta.Length; i++) parts.Add(NumberBuiltins.ToLocaleString(ta.GetElement(i)));
                return string.Join(",", parts);
            });
            taProto.DefineData("toString", realm.ArrayPrototype.Get("toString"));
            realm.DefineMethod(taProto, "toReversed", 0, (t, args) =>
            {
                JsTypedArray ta = This(t, "toReversed");
                var result = new JsTypedArray(protos[ta.Kind], ta.Kind, new JsArrayBuffer(realm.ArrayBufferPrototype, ta.ByteLength), 0, ta.Length);
                for (int i = 0; i < ta.Length; i++) result.SetElement(i, ta.GetElement(ta.Length - 1 - i));
                return result;
            });
            realm.DefineMethod(taProto, "toSorted", 1, (t, args) =>
            {
                JsValue cmp = Realm.Arg(args, 0);
                if (!cmp.IsUndefined && !TypeConverter.IsCallable(cmp)) throw realm.TypeError("The comparison function must be either a function or undefined");
                JsTypedArray ta = This(t, "toSorted");
                double[] items = SortedValues(realm, ta, cmp.AsFunction);
                var result = new JsTypedArray(protos[ta.Kind], ta.Kind, new JsArrayBuffer(realm.ArrayBufferPrototype, items.Length * ta.ElementSizeBytes), 0, items.Length);
                for (int i = 0; i < items.Length; i++) result.SetElement(i, items[i]);
                return result;
            });
            realm.DefineMethod(taProto, "with", 2, (t, args) =>
            {
                JsTypedArray ta = This(t, "with");
                double rel = TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 0));
                double index = rel >= 0 ? rel : ta.Length + rel;
                double value = TypeConverter.ToNumber(realm, Realm.Arg(args, 1));
                if (index < 0 || index >= ta.Length) throw realm.RangeError("Invalid typed array index");
                var result = new JsTypedArray(protos[ta.Kind], ta.Kind, new JsArrayBuffer(realm.ArrayBufferPrototype, ta.ByteLength), 0, ta.Length);
                for (int i = 0; i < ta.Length; i++) result.SetElement(i, i == index ? value : ta.GetElement(i));
                return result;
            });
        }

        private static double[] SortedValues(Realm realm, JsTypedArray ta, JsFunction? comparator)
        {
            double[] items = new double[ta.Length];
            for (int i = 0; i < items.Length; i++) items[i] = ta.GetElement(i);
            if (comparator == null)
            {
                ArrayBuiltins.MergeSort(items, (a, b) =>
                {
                    if (double.IsNaN(a)) return double.IsNaN(b) ? 0 : 1;
                    if (double.IsNaN(b)) return -1;
                    if (a < b) return -1;
                    if (a > b) return 1;
                    if (a == 0 && b == 0) return double.IsNegative(a) == double.IsNegative(b) ? 0 : double.IsNegative(a) ? -1 : 1;
                    return 0;
                });
            }
            else
            {
                ArrayBuiltins.MergeSort(items, (a, b) =>
                {
                    double r = TypeConverter.ToNumber(realm, comparator.Call(JsValue.Undefined, new JsValue[] { a, b }));
                    return double.IsNaN(r) || r == 0 ? 0 : r < 0 ? -1 : 1;
                });
            }
            return items;
        }

        private static JsValue Construct(Realm realm, TypedArrayKind kind, JsObject proto, JsValue[] args)
        {
            int size = JsTypedArray.ElementSize(kind);
            JsValue first = Realm.Arg(args, 0);

            if (!first.IsObject)
            {
                double length = TypeConverter.ToIndex(realm, first);
                if (length * size > int.MaxValue - 64) throw realm.RangeError($"Invalid typed array length: {length}");
                return new JsTypedArray(proto, kind, new JsArrayBuffer(realm.ArrayBufferPrototype, (int)length * size), 0, (int)length);
            }

            JsObject o = first.AsObject;
            if (o is JsArrayBuffer buffer)
            {
                double offset = TypeConverter.ToIndex(realm, Realm.Arg(args, 1));
                if (offset % size != 0) throw realm.RangeError($"start offset of {kind}Array should be a multiple of {size}");
                if (buffer.Detached) throw realm.TypeError("Cannot construct a typed array on a detached ArrayBuffer");
                int newLength;
                if (Realm.Arg(args, 2).IsUndefined)
                {
                    if (buffer.ByteLength % size != 0) throw realm.RangeError($"byte length of {kind}Array should be a multiple of {size}");
                    if (offset > buffer.ByteLength) throw realm.RangeError($"Start offset {offset} is outside the bounds of the buffer");
                    newLength = (buffer.ByteLength - (int)offset) / size;
                }
                else
                {
                    double len = TypeConverter.ToIndex(realm, args[2]);
                    if (offset + len * size > buffer.ByteLength) throw realm.RangeError($"Invalid typed array length: {len}");
                    newLength = (int)len;
                }
                return new JsTypedArray(proto, kind, buffer, (int)offset, newLength);
            }

            List<double> values;
            if (o is JsTypedArray src)
            {
                if (src.Buffer.Detached) throw realm.TypeError("Cannot construct a typed array from a detached ArrayBuffer");
                values = new List<double>(src.Length);
                for (int i = 0; i < src.Length; i++) values.Add(src.GetElement(i));
            }
            else
            {
                values = new List<double>();
                JsValue usingIterator = o.Get(JsSymbol.Iterator.Key);
                if (!usingIterator.IsNullish)
                {
                    foreach (JsValue v in IteratorBuiltins.Iterate(realm, o).ToList()) values.Add(TypeConverter.ToNumber(realm, v));
                }
                else
                {
                    double len = ArrayBuiltins.LengthOfArrayLike(realm, o);
                    for (double i = 0; i < len; i++) values.Add(TypeConverter.ToNumber(realm, ArrayBuiltins.Get(o, i)));
                }
            }
            var result = new JsTypedArray(proto, kind, new JsArrayBuffer(realm.ArrayBufferPrototype, values.Count * size), 0, values.Count);
            for (int i = 0; i < values.Count; i++) result.SetElement(i, values[i]);
            return result;
        }
    }
}
