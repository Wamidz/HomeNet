using System.Globalization;

namespace HomeScript.Runtime.Builtins
{
    // Number constants and statics, and Number.prototype.toFixed/toExponential/toPrecision/toLocaleString.
    internal static class NumberBuiltins
    {
        public static void Install(Realm realm)
        {
            JsObject proto = realm.NumberPrototype;
            var ctor = (JsFunction)realm.GlobalObject.Get("Number").AsObject;

            ctor.DefineData("EPSILON", Math.Pow(2, -52), PropertyFlags.None);
            ctor.DefineData("MAX_SAFE_INTEGER", 9007199254740991, PropertyFlags.None);
            ctor.DefineData("MIN_SAFE_INTEGER", -9007199254740991, PropertyFlags.None);
            ctor.DefineData("MAX_VALUE", double.MaxValue, PropertyFlags.None);
            ctor.DefineData("MIN_VALUE", double.Epsilon, PropertyFlags.None);
            ctor.DefineData("NaN", double.NaN, PropertyFlags.None);
            ctor.DefineData("NEGATIVE_INFINITY", double.NegativeInfinity, PropertyFlags.None);
            ctor.DefineData("POSITIVE_INFINITY", double.PositiveInfinity, PropertyFlags.None);

            realm.DefineMethod(ctor, "isFinite", 1, (t, args) => Realm.Arg(args, 0) is { IsNumber: true } v && double.IsFinite(v.AsNumber));
            realm.DefineMethod(ctor, "isNaN", 1, (t, args) => Realm.Arg(args, 0) is { IsNumber: true } v && double.IsNaN(v.AsNumber));
            realm.DefineMethod(ctor, "isInteger", 1, (t, args) => Realm.Arg(args, 0) is { IsNumber: true } v && IsIntegral(v.AsNumber));
            realm.DefineMethod(ctor, "isSafeInteger", 1, (t, args) =>
                Realm.Arg(args, 0) is { IsNumber: true } v && IsIntegral(v.AsNumber) && Math.Abs(v.AsNumber) <= 9007199254740991);
            realm.DefineMethod(ctor, "parseFloat", 1, (t, args) => GlobalBuiltins.ParseFloat(TypeConverter.ToString(realm, Realm.Arg(args, 0))));
            realm.DefineMethod(ctor, "parseInt", 2, (t, args) =>
                GlobalBuiltins.ParseInt(TypeConverter.ToString(realm, Realm.Arg(args, 0)), TypeConverter.ToInt32(TypeConverter.ToNumber(realm, Realm.Arg(args, 1)))));

            double This(JsValue t) => PrimitiveBuiltins.ThisPrimitive(realm, t, JsValueType.Number, "Number").AsNumber;

            realm.DefineMethod(proto, "toFixed", 1, (t, args) =>
            {
                double x = This(t);
                double f = TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 0));
                if (f < 0 || f > 100) throw realm.RangeError("toFixed() digits argument must be between 0 and 100");
                return NumberFormatter.ToFixed(x, (int)f);
            });
            realm.DefineMethod(proto, "toExponential", 1, (t, args) =>
            {
                double x = This(t);
                JsValue fd = Realm.Arg(args, 0);
                double f = TypeConverter.ToIntegerOrInfinity(realm, fd);
                if (!double.IsFinite(x)) return NumberFormatter.ToJsString(x);
                if (f < 0 || f > 100) throw realm.RangeError("toExponential() argument must be between 0 and 100");
                return NumberFormatter.ToExponential(x, fd.IsUndefined ? null : (int)f);
            });
            realm.DefineMethod(proto, "toPrecision", 1, (t, args) =>
            {
                double x = This(t);
                JsValue pv = Realm.Arg(args, 0);
                if (pv.IsUndefined) return NumberFormatter.ToJsString(x);
                double p = TypeConverter.ToIntegerOrInfinity(realm, pv);
                if (!double.IsFinite(x)) return NumberFormatter.ToJsString(x);
                if (p < 1 || p > 100) throw realm.RangeError("toPrecision() argument must be between 1 and 100");
                return NumberFormatter.ToPrecision(x, (int)p);
            });
            realm.DefineMethod(proto, "toLocaleString", 0, (t, args) => ToLocaleString(This(t)));
        }

        private static bool IsIntegral(double d) => double.IsFinite(d) && Math.Floor(d) == d;

        // en-US style: grouping separators and at most three fraction digits (1234.5678 -> "1,234.568").
        public static string ToLocaleString(double x)
        {
            if (double.IsNaN(x)) return "NaN";
            if (double.IsInfinity(x)) return x > 0 ? "\u221E" : "-\u221E";
            if (x == 0) return double.IsNegative(x) ? "-0" : "0";
            return x.ToString("#,##0.###", CultureInfo.InvariantCulture);
        }
    }
}
