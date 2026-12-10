namespace HomeScript.Runtime
{
    // Array exotic object. Elements live in a dense list; holes are marked with a sentinel. Indices far past the
    // end (a[1e9] = 1) go to the ordinary property table instead, so they don't allocate a huge list.
    public class JsArray : JsObject
    {
        private const int MaxDenseGap = 1 << 16;

        private readonly List<JsValue> _dense;
        private uint _length;
        private bool _lengthWritable = true;

        public JsArray(JsObject? prototype, int capacity = 0) : base(prototype)
        {
            _dense = new List<JsValue>(capacity);
        }

        public JsArray(JsObject? prototype, IEnumerable<JsValue> items) : base(prototype)
        {
            _dense = new List<JsValue>(items);
            _length = (uint)_dense.Count;
        }

        public override string ClassName => "Array";

        public uint Length => _length;

        internal static JsValue Hole => JsValue.Hole;

        private static bool IsHole(JsValue v) => v.IsHole;

        public void Push(JsValue value)
        {
            if (_dense.Count == _length)
            {
                _dense.Add(value);
                _length++;
            }
            else
            {
                SetIndex(_length, value);
            }
        }

        // Elements 0..length-1 with holes read as undefined (used by spread, for-of, join...).
        public IEnumerable<JsValue> Elements()
        {
            for (uint i = 0; i < _length; i++) yield return GetIndex(i);
        }

        // The backing list when the array is a plain dense list (no holes, default attributes, writable length,
        // extensible), so built-ins like shift/splice can edit it directly. Callers must call DenseLengthChanged().
        internal List<JsValue>? DenseStorageIfSimple()
        {
            if (!_lengthWritable || !Extensible || _dense.Count != _length) return null;
            foreach (JsValue v in _dense)
            {
                if (IsHole(v)) return null;
            }
            return _dense;
        }

        internal void DenseLengthChanged() => _length = (uint)_dense.Count;

        public bool HasIndex(uint index)
        {
            if (index < _dense.Count) return !IsHole(_dense[(int)index]);
            return base.GetOwnProperty(TypeConverter.IndexToString(index)) != null;
        }

        public override JsValue GetIndex(uint index)
        {
            if (index < _dense.Count)
            {
                JsValue v = _dense[(int)index];
                if (!IsHole(v)) return v;
            }
            return Get(TypeConverter.IndexToString(index));
        }

        public override bool SetIndex(uint index, JsValue value)
        {
            if (index < _dense.Count && !IsHole(_dense[(int)index]))
            {
                _dense[(int)index] = value;
                return true;
            }
            if (index == _dense.Count && index >= _length && _lengthWritable && Extensible && Prototype?.FindProperty(TypeConverter.IndexToString(index)) == null)
            {
                _dense.Add(value);
                _length = index + 1;
                return true;
            }
            return Set(TypeConverter.IndexToString(index), value);
        }

        public override PropertyDescriptor? GetOwnProperty(string key)
        {
            if (key == "length")
            {
                return new PropertyDescriptor(JsValue.FromNumber(_length), _lengthWritable ? PropertyFlags.Writable : PropertyFlags.None);
            }
            if (TypeConverter.TryGetArrayIndex(key, out uint index) && index < _dense.Count)
            {
                JsValue v = _dense[(int)index];
                return IsHole(v) ? null : new PropertyDescriptor(v); // a copy: writes go through Set/DefineOwnProperty
            }
            return base.GetOwnProperty(key);
        }

        public override bool Set(string key, JsValue value, JsValue receiver)
        {
            if (ReferenceEquals(receiver.As<JsObject>(), this))
            {
                if (key == "length") return SetLength(value);
                if (TypeConverter.TryGetArrayIndex(key, out uint index))
                {
                    if (index < _dense.Count && !IsHole(_dense[(int)index]))
                    {
                        _dense[(int)index] = value;
                        return true;
                    }
                    // Inherited setters/read-only properties still apply
                    PropertyDescriptor? inherited = Prototype?.FindProperty(key);
                    if (inherited != null && (inherited.IsAccessor || !inherited.Writable)) return base.Set(key, value, receiver);
                    return DefineOwnProperty(key, new PropertyDescriptor(value));
                }
            }
            return base.Set(key, value, receiver);
        }

        public override bool DefineOwnProperty(string key, PropertyDescriptor descriptor)
        {
            if (key == "length")
            {
                if (descriptor.IsAccessor) return false;
                bool ok = SetLength(descriptor.Value);
                if (ok && !descriptor.Writable) _lengthWritable = false;
                return ok;
            }

            if (TypeConverter.TryGetArrayIndex(key, out uint index))
            {
                if (index >= _length && !_lengthWritable) return false;
                bool plain = !descriptor.IsAccessor && descriptor.Flags == PropertyFlags.All;

                if (plain && index < _dense.Count)
                {
                    _dense[(int)index] = descriptor.Value;
                    return true;
                }
                if (plain && index - (uint)_dense.Count <= MaxDenseGap && base.GetOwnProperty(key) == null && Extensible)
                {
                    while (_dense.Count < index) _dense.Add(Hole);
                    _dense.Add(descriptor.Value);
                    if (index >= _length) _length = index + 1;
                    return true;
                }
                // Non-default attributes or far-away index: store as an ordinary property
                if (index < _dense.Count) _dense[(int)index] = Hole;
                if (!base.DefineOwnProperty(key, descriptor)) return false;
                if (index >= _length) _length = index + 1;
                return true;
            }

            return base.DefineOwnProperty(key, descriptor);
        }

        public override bool Delete(string key)
        {
            if (key == "length") return false;
            if (TypeConverter.TryGetArrayIndex(key, out uint index) && index < _dense.Count)
            {
                if (index == _dense.Count - 1) _dense.RemoveAt((int)index);
                else _dense[(int)index] = Hole;
                return true;
            }
            return base.Delete(key);
        }

        public override IEnumerable<string> OwnKeys()
        {
            var keys = new List<string>();
            for (int i = 0; i < _dense.Count; i++)
            {
                if (!IsHole(_dense[i])) keys.Add(TypeConverter.IndexToString((uint)i));
            }
            List<string> rest = base.OwnKeys().ToList();
            // Sparse indices stored in the base table come first among the remaining keys (they're already sorted)
            int sparse = rest.TakeWhile(k => TypeConverter.TryGetArrayIndex(k, out _)).Count();
            keys.AddRange(rest.Take(sparse));
            keys.Add("length");
            keys.AddRange(rest.Skip(sparse));
            return keys;
        }

        private bool SetLength(JsValue value)
        {
            double number = value.IsNumber ? value.AsNumber : double.NaN;
            if (!value.IsNumber) number = TypeConverter.ToNumberNoObjects(value);
            uint newLength = (uint)number;
            if (newLength != number)
            {
                throw new RangeErrorSignal("Invalid array length");
            }
            if (!_lengthWritable) return newLength == _length;

            if (newLength < _length)
            {
                if (newLength < _dense.Count) _dense.RemoveRange((int)newLength, _dense.Count - (int)newLength);
                foreach (string key in base.OwnKeys().ToList())
                {
                    if (TypeConverter.TryGetArrayIndex(key, out uint i) && i >= newLength) base.Delete(key);
                }
            }
            _length = newLength;
            return true;
        }
    }

    // Thrown from deep inside value code (where no realm is at hand) and turned into a JS RangeError by the interpreter.
    public sealed class RangeErrorSignal : JsErrorSignal
    {
        public RangeErrorSignal(string message) : base(ErrorType.RangeError, message)
        {
        }
    }
}
