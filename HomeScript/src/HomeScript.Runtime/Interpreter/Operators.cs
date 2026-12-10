using HomeScript.Syntax;

namespace HomeScript.Runtime.Interpreter
{
    // Binary operator semantics (ECMAScript 13.x): +, arithmetic, bitwise, comparison, equality, in, instanceof.
    internal static class Operators
    {
        public static JsValue Binary(Realm realm, BinaryOperator op, JsValue left, JsValue right)
        {
            // Fast path: both numbers
            if (left.IsNumber && right.IsNumber)
            {
                double a = left.AsNumber, b = right.AsNumber;
                switch (op)
                {
                    case BinaryOperator.Add: return a + b;
                    case BinaryOperator.Subtract: return a - b;
                    case BinaryOperator.Multiply: return a * b;
                    case BinaryOperator.Divide: return a / b;
                    case BinaryOperator.Modulo: return a % b;
                    case BinaryOperator.LessThan: return a < b;
                    case BinaryOperator.GreaterThan: return a > b;
                    case BinaryOperator.LessThanOrEqual: return a <= b;
                    case BinaryOperator.GreaterThanOrEqual: return a >= b;
                    case BinaryOperator.StrictEqual:
                    case BinaryOperator.Equal: return a == b;
                    case BinaryOperator.StrictNotEqual:
                    case BinaryOperator.NotEqual: return a != b;
                }
            }

            switch (op)
            {
                case BinaryOperator.Add: return Add(realm, left, right);
                case BinaryOperator.Subtract: return ToNumber(realm, left) - ToNumber(realm, right);
                case BinaryOperator.Multiply: return ToNumber(realm, left) * ToNumber(realm, right);
                case BinaryOperator.Divide: return ToNumber(realm, left) / ToNumber(realm, right);
                case BinaryOperator.Modulo: return ToNumber(realm, left) % ToNumber(realm, right);
                case BinaryOperator.Exponent: return Exponent(ToNumber(realm, left), ToNumber(realm, right));
                case BinaryOperator.LeftShift:
                    return TypeConverter.ToInt32(ToNumber(realm, left)) << (int)(TypeConverter.ToUint32(ToNumber(realm, right)) & 31);
                case BinaryOperator.RightShift:
                    return TypeConverter.ToInt32(ToNumber(realm, left)) >> (int)(TypeConverter.ToUint32(ToNumber(realm, right)) & 31);
                case BinaryOperator.UnsignedRightShift:
                    return (double)(TypeConverter.ToUint32(ToNumber(realm, left)) >> (int)(TypeConverter.ToUint32(ToNumber(realm, right)) & 31));
                case BinaryOperator.BitwiseAnd:
                    return TypeConverter.ToInt32(ToNumber(realm, left)) & TypeConverter.ToInt32(ToNumber(realm, right));
                case BinaryOperator.BitwiseOr:
                    return TypeConverter.ToInt32(ToNumber(realm, left)) | TypeConverter.ToInt32(ToNumber(realm, right));
                case BinaryOperator.BitwiseXor:
                    return TypeConverter.ToInt32(ToNumber(realm, left)) ^ TypeConverter.ToInt32(ToNumber(realm, right));
                case BinaryOperator.Equal: return LooseEquals(realm, left, right);
                case BinaryOperator.NotEqual: return !LooseEquals(realm, left, right);
                case BinaryOperator.StrictEqual: return StrictEquals(left, right);
                case BinaryOperator.StrictNotEqual: return !StrictEquals(left, right);
                case BinaryOperator.LessThan: return Compare(realm, left, right, leftFirst: true) == true;
                case BinaryOperator.GreaterThan: return Compare(realm, right, left, leftFirst: false) == true;
                case BinaryOperator.LessThanOrEqual: return Compare(realm, right, left, leftFirst: false) == false;
                case BinaryOperator.GreaterThanOrEqual: return Compare(realm, left, right, leftFirst: true) == false;
                case BinaryOperator.In: return In(realm, left, right);
                case BinaryOperator.Instanceof: return InstanceOf(realm, left, right);
                default: throw new InvalidOperationException($"Unknown operator {op}");
            }
        }

        private static double ToNumber(Realm realm, JsValue v) => v.IsNumber ? v.AsNumber : TypeConverter.ToNumber(realm, v);

        public static JsValue Add(Realm realm, JsValue left, JsValue right)
        {
            if (left.IsNumber && right.IsNumber) return left.AsNumber + right.AsNumber;
            if (left.IsString && right.IsString) return string.Concat(left.AsString, right.AsString);

            JsValue lp = TypeConverter.ToPrimitive(realm, left);
            JsValue rp = TypeConverter.ToPrimitive(realm, right);
            if (lp.IsString || rp.IsString)
            {
                return string.Concat(TypeConverter.ToStringNoObjects(lp), TypeConverter.ToStringNoObjects(rp));
            }
            return TypeConverter.ToNumberNoObjects(lp) + TypeConverter.ToNumberNoObjects(rp);
        }

        // Math.Pow differs from JS for 1 ** NaN and (+-1) ** Infinity, which are NaN in JS.
        public static double Exponent(double b, double e)
        {
            if (double.IsNaN(e)) return double.NaN;
            if (Math.Abs(b) == 1 && double.IsInfinity(e)) return double.NaN;
            return Math.Pow(b, e);
        }

        public static bool StrictEquals(JsValue a, JsValue b)
        {
            if (a.Type != b.Type) return false;
            return a.Type switch
            {
                JsValueType.Undefined or JsValueType.Null => true,
                JsValueType.Number => a.AsNumber == b.AsNumber, // NaN != NaN, 0 == -0
                JsValueType.Boolean => a.AsBoolean == b.AsBoolean,
                JsValueType.String => string.Equals(a.AsString, b.AsString, StringComparison.Ordinal),
                _ => a.Equals(b) // objects and symbols: identity
            };
        }

        // SameValueZero (used by includes, Map, Set later)
        public static bool SameValueZero(JsValue a, JsValue b)
        {
            if (a.IsNumber && b.IsNumber && double.IsNaN(a.AsNumber) && double.IsNaN(b.AsNumber)) return true;
            return StrictEquals(a, b);
        }

        // IsLooselyEqual (==)
        public static bool LooseEquals(Realm realm, JsValue a, JsValue b)
        {
            while (true)
            {
                if (a.Type == b.Type) return StrictEquals(a, b);
                if (a.IsNullish && b.IsNullish) return true;
                if (a.IsNullish || b.IsNullish) return false;

                if (a.IsNumber && b.IsString) return a.AsNumber == TypeConverter.StringToNumber(b.AsString);
                if (a.IsString && b.IsNumber) return TypeConverter.StringToNumber(a.AsString) == b.AsNumber;
                if (a.IsBoolean)
                {
                    a = a.AsBoolean ? 1 : 0;
                    continue;
                }
                if (b.IsBoolean)
                {
                    b = b.AsBoolean ? 1 : 0;
                    continue;
                }
                if (a.IsObject && !b.IsObject)
                {
                    a = TypeConverter.ToPrimitive(realm, a);
                    continue;
                }
                if (b.IsObject && !a.IsObject)
                {
                    b = TypeConverter.ToPrimitive(realm, b);
                    continue;
                }
                return false;
            }
        }

        // IsLessThan: true, false, or null for "undefined" (a NaN was involved).
        private static bool? Compare(Realm realm, JsValue x, JsValue y, bool leftFirst)
        {
            JsValue px, py;
            if (leftFirst)
            {
                px = TypeConverter.ToPrimitive(realm, x, TypeConverter.Hint.Number);
                py = TypeConverter.ToPrimitive(realm, y, TypeConverter.Hint.Number);
            }
            else
            {
                py = TypeConverter.ToPrimitive(realm, y, TypeConverter.Hint.Number);
                px = TypeConverter.ToPrimitive(realm, x, TypeConverter.Hint.Number);
            }

            if (px.IsString && py.IsString) return string.CompareOrdinal(px.AsString, py.AsString) < 0;

            double nx = TypeConverter.ToNumberNoObjects(px), ny = TypeConverter.ToNumberNoObjects(py);
            if (double.IsNaN(nx) || double.IsNaN(ny)) return null;
            return nx < ny;
        }

        private static bool In(Realm realm, JsValue key, JsValue target)
        {
            if (!target.IsObject)
            {
                throw realm.TypeError($"Cannot use 'in' operator to search for '{TypeConverter.ToString(realm, key)}' in {TypeConverter.ToStringNoObjects(target)}");
            }
            return target.AsObject.HasProperty(TypeConverter.ToPropertyKey(realm, key));
        }

        // InstanceofOperator: Symbol.hasInstance first, then OrdinaryHasInstance.
        public static bool InstanceOf(Realm realm, JsValue value, JsValue target)
        {
            if (!target.IsObject) throw realm.TypeError("Right-hand side of 'instanceof' is not an object");
            JsValue handler = target.AsObject.Get(JsSymbol.HasInstance.Key);
            if (!handler.IsNullish && !(handler.AsFunction is { } h && realm.Intrinsics.TryGetValue("%FunctionHasInstance%", out JsObject? intrinsic) && ReferenceEquals(h, intrinsic)))
            {
                JsFunction fnHandler = realm.RequireFunction(handler, "Symbol.hasInstance");
                return TypeConverter.ToBoolean(fnHandler.Call(target, new[] { value }));
            }
            if (target.AsObject is not JsFunction)
            {
                throw realm.TypeError("Right-hand side of 'instanceof' is not callable");
            }
            return OrdinaryHasInstance(realm, target, value);
        }

        public static bool OrdinaryHasInstance(Realm realm, JsValue target, JsValue value)
        {
            if (target.AsFunction is not { } fn) return false;
            while (fn is BoundFunction bound) fn = bound.Target;
            if (!value.IsObject) return false;

            JsValue proto = fn.Get("prototype");
            if (!proto.IsObject) throw realm.TypeError("Function has non-object prototype in instanceof check");
            for (JsObject? p = value.AsObject.Prototype; p != null; p = p.Prototype)
            {
                if (ReferenceEquals(p, proto.AsObject)) return true;
            }
            return false;
        }
    }
}
