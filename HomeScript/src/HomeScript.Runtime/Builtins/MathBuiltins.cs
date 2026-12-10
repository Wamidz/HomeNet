namespace HomeScript.Runtime.Builtins
{
    // The Math object. Where .NET's Math differs from the JS definition (round, max/min with -0 and NaN,
    // pow edge cases, sign of zero) the JS behaviour is implemented explicitly.
    internal static class MathBuiltins
    {
        public static void Install(Realm realm)
        {
            JsObject math = realm.CreateObject();
            realm.GlobalObject.DefineData("Math", math);
            math.DefineData(JsSymbol.ToStringTag, "Math", PropertyFlags.Configurable);

            math.DefineData("E", Math.E, PropertyFlags.None);
            math.DefineData("LN10", Math.Log(10), PropertyFlags.None);
            math.DefineData("LN2", Math.Log(2), PropertyFlags.None);
            math.DefineData("LOG10E", 1 / Math.Log(10), PropertyFlags.None);
            math.DefineData("LOG2E", 1 / Math.Log(2), PropertyFlags.None);
            math.DefineData("PI", Math.PI, PropertyFlags.None);
            math.DefineData("SQRT1_2", Math.Sqrt(0.5), PropertyFlags.None);
            math.DefineData("SQRT2", Math.Sqrt(2), PropertyFlags.None);

            double N(JsValue[] args, int i) => TypeConverter.ToNumber(realm, Realm.Arg(args, i));
            void Unary(string name, Func<double, double> f) => realm.DefineMethod(math, name, 1, (t, args) => f(N(args, 0)));

            Unary("abs", Math.Abs);
            Unary("acos", Math.Acos);
            Unary("acosh", Math.Acosh);
            Unary("asin", Math.Asin);
            Unary("asinh", x => x == 0 ? x : Math.Asinh(x));
            Unary("atan", Math.Atan);
            Unary("atanh", Math.Atanh);
            Unary("cbrt", Cbrt);
            Unary("ceil", Math.Ceiling);
            Unary("cos", Math.Cos);
            Unary("cosh", Math.Cosh);
            Unary("exp", Math.Exp);
            Unary("expm1", Expm1);
            Unary("floor", Math.Floor);
            Unary("fround", x => (double)(float)x);
            Unary("log", Math.Log);
            Unary("log1p", Log1p);
            Unary("log10", Math.Log10);
            Unary("log2", Math.Log2);
            Unary("round", Round);
            Unary("sign", x => double.IsNaN(x) || x == 0 ? x : Math.Sign(x));
            Unary("sin", Math.Sin);
            Unary("sinh", x => x == 0 ? x : Math.Sinh(x));
            Unary("sqrt", Math.Sqrt);
            Unary("tan", Math.Tan);
            Unary("tanh", x => x == 0 ? x : Math.Tanh(x));
            Unary("trunc", Math.Truncate);
            Unary("clz32", x => uint.LeadingZeroCount(TypeConverter.ToUint32(x)));

            realm.DefineMethod(math, "atan2", 2, (t, args) => Math.Atan2(N(args, 0), N(args, 1)));
            realm.DefineMethod(math, "pow", 2, (t, args) => Interpreter.Operators.Exponent(N(args, 0), N(args, 1)));
            realm.DefineMethod(math, "imul", 2, (t, args) => TypeConverter.ToInt32(N(args, 0)) * TypeConverter.ToInt32(N(args, 1)));
            realm.DefineMethod(math, "random", 0, (t, args) => Random.Shared.NextDouble());

            realm.DefineMethod(math, "max", 2, (t, args) =>
            {
                double result = double.NegativeInfinity;
                bool nan = false;
                foreach (JsValue a in args)
                {
                    double v = TypeConverter.ToNumber(realm, a); // every argument is converted, even after a NaN
                    if (double.IsNaN(v)) nan = true;
                    else if (v > result || (v == 0 && result == 0 && !double.IsNegative(v))) result = v;
                }
                return nan ? double.NaN : result;
            });
            realm.DefineMethod(math, "min", 2, (t, args) =>
            {
                double result = double.PositiveInfinity;
                bool nan = false;
                foreach (JsValue a in args)
                {
                    double v = TypeConverter.ToNumber(realm, a);
                    if (double.IsNaN(v)) nan = true;
                    else if (v < result || (v == 0 && result == 0 && double.IsNegative(v))) result = v;
                }
                return nan ? double.NaN : result;
            });
            realm.DefineMethod(math, "hypot", 2, (t, args) =>
            {
                double[] values = args.Select(a => TypeConverter.ToNumber(realm, a)).ToArray();
                if (values.Any(double.IsInfinity)) return double.PositiveInfinity;
                if (values.Any(double.IsNaN)) return double.NaN;
                double max = values.Length == 0 ? 0 : values.Max(Math.Abs);
                if (max == 0) return 0;
                double sum = 0;
                foreach (double v in values) sum += (v / max) * (v / max);
                return max * Math.Sqrt(sum);
            });
        }

        // JS rounds .5 towards +Infinity and keeps -0 for -0.5 <= x < 0.
        public static double Round(double x)
        {
            if (double.IsNaN(x) || double.IsInfinity(x) || Math.Floor(x) == x) return x;
            if (x < 0 && x >= -0.5) return -0.0;
            double r = Math.Floor(x);
            return x - r >= 0.5 ? r + 1 : r;
        }

        // Math.Cbrt can be one ulp off for exact cubes (27 -> 3.0000000000000004); snap those back.
        private static double Cbrt(double x)
        {
            double r = Math.Cbrt(x);
            double rounded = Math.Round(r);
            return rounded * rounded * rounded == x ? rounded : r;
        }

        private static double Expm1(double x)
        {
            if (x == 0) return x;
            double u = Math.Exp(x);
            if (u == 1) return x;
            double um1 = u - 1;
            if (um1 == -1) return -1;
            if (double.IsInfinity(u)) return u;
            return um1 * x / Math.Log(u);
        }

        private static double Log1p(double x)
        {
            if (x == 0) return x;
            double u = 1 + x;
            if (u == 1) return x;
            return Math.Log(u) * x / (u - 1);
        }
    }
}
