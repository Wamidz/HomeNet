using System.Globalization;
using System.Numerics;
using System.Text;

namespace HomeScript.Runtime
{
    // Number-to-string conversion following ECMAScript Number::toString: the shortest digits that round-trip,
    // laid out in plain or exponent form by the spec's rules (1e21 and up, or below 1e-6, use exponents).
    public static class NumberFormatter
    {
        public static string ToJsString(double value)
        {
            if (double.IsNaN(value)) return "NaN";
            if (value == 0) return "0"; // also -0
            if (double.IsPositiveInfinity(value)) return "Infinity";
            if (double.IsNegativeInfinity(value)) return "-Infinity";
            if (value < 0) return "-" + ToJsString(-value);

            // Fast path for integers in the safe range
            if (value < 1e15 && value == Math.Floor(value))
            {
                return ((long)value).ToString(CultureInfo.InvariantCulture);
            }

            (string digits, int n) = ShortestDigits(value);
            int k = digits.Length;
            var sb = new StringBuilder();

            if (k <= n && n <= 21)
            {
                sb.Append(digits).Append('0', n - k);
            }
            else if (0 < n && n <= 21)
            {
                sb.Append(digits, 0, n).Append('.').Append(digits, n, k - n);
            }
            else if (-6 < n && n <= 0)
            {
                sb.Append("0.").Append('0', -n).Append(digits);
            }
            else
            {
                int e = n - 1;
                sb.Append(digits[0]);
                if (k > 1) sb.Append('.').Append(digits, 1, k - 1);
                sb.Append('e').Append(e >= 0 ? '+' : '-').Append(Math.Abs(e).ToString(CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------ toFixed / toExponential / toPrecision
        // These need exact decimal arithmetic (1.005.toFixed(2) is "1.00" because the double is slightly below
        // 1.005), so they work on the double's exact binary value with BigInteger.

        private static (BigInteger Mantissa, int Exponent) Decompose(double x)
        {
            long bits = BitConverter.DoubleToInt64Bits(x);
            int exp = (int)((bits >> 52) & 0x7FF);
            long frac = bits & 0xFFFFFFFFFFFFFL;
            if (exp == 0) exp = 1;
            else frac |= 1L << 52;
            return (frac, exp - 1075);
        }

        // round-half-up(x * 10^p), exactly.
        private static BigInteger ScaledRound(double x, int p)
        {
            (BigInteger m, int q) = Decompose(x);
            BigInteger num = m, den = BigInteger.One;
            if (q > 0) num <<= q;
            else den <<= -q;
            if (p > 0) num *= BigInteger.Pow(10, p);
            else den *= BigInteger.Pow(10, -p);
            return BigInteger.Divide(2 * num + den, 2 * den);
        }

        // Digits n (with exactly digitCount digits) and exponent e so that n * 10^(e - digitCount + 1) is closest to x.
        private static (string Digits, int Exponent) RoundToDigits(double x, int digitCount)
        {
            int e = (int)Math.Floor(Math.Log10(x));
            BigInteger low = BigInteger.Pow(10, digitCount - 1), high = low * 10;
            for (int guard = 0; guard < 4; guard++)
            {
                BigInteger n = ScaledRound(x, digitCount - 1 - e);
                if (n >= high) e++;
                else if (n < low) e--;
                else return (n.ToString(CultureInfo.InvariantCulture), e);
            }
            BigInteger last = ScaledRound(x, digitCount - 1 - e);
            return (last.ToString(CultureInfo.InvariantCulture), e);
        }

        public static string ToFixed(double x, int fractionDigits)
        {
            if (double.IsNaN(x)) return "NaN";
            if (Math.Abs(x) >= 1e21 || double.IsInfinity(x)) return ToJsString(x);
            bool negative = x < 0;
            x = Math.Abs(x);
            string digits = ScaledRound(x, fractionDigits).ToString(CultureInfo.InvariantCulture);
            if (fractionDigits > 0)
            {
                if (digits.Length <= fractionDigits) digits = new string('0', fractionDigits + 1 - digits.Length) + digits;
                digits = digits.Insert(digits.Length - fractionDigits, ".");
            }
            return negative ? "-" + digits : digits;
        }

        public static string ToExponential(double x, int? fractionDigits)
        {
            if (double.IsNaN(x)) return "NaN";
            if (double.IsInfinity(x)) return x > 0 ? "Infinity" : "-Infinity";
            bool negative = x < 0;
            x = Math.Abs(x);
            string digits;
            int e;
            if (x == 0)
            {
                digits = new string('0', (fractionDigits ?? 0) + 1);
                e = 0;
            }
            else if (fractionDigits == null)
            {
                (digits, int n) = ShortestDigits(x);
                e = n - 1;
            }
            else
            {
                (digits, e) = RoundToDigits(x, fractionDigits.Value + 1);
            }
            var sb = new StringBuilder();
            if (negative) sb.Append('-');
            sb.Append(digits[0]);
            if (digits.Length > 1) sb.Append('.').Append(digits, 1, digits.Length - 1);
            sb.Append('e').Append(e >= 0 ? '+' : '-').Append(Math.Abs(e).ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        public static string ToPrecision(double x, int precision)
        {
            if (double.IsNaN(x)) return "NaN";
            if (double.IsInfinity(x)) return x > 0 ? "Infinity" : "-Infinity";
            bool negative = x < 0;
            x = Math.Abs(x);
            string digits;
            int e;
            if (x == 0)
            {
                digits = new string('0', precision);
                e = 0;
            }
            else
            {
                (digits, e) = RoundToDigits(x, precision);
            }

            var sb = new StringBuilder();
            if (negative) sb.Append('-');
            if (e < -6 || e >= precision)
            {
                sb.Append(digits[0]);
                if (precision > 1) sb.Append('.').Append(digits, 1, digits.Length - 1);
                sb.Append('e').Append(e >= 0 ? '+' : '-').Append(Math.Abs(e).ToString(CultureInfo.InvariantCulture));
            }
            else if (e == precision - 1)
            {
                sb.Append(digits);
            }
            else if (e >= 0)
            {
                sb.Append(digits, 0, e + 1).Append('.').Append(digits, e + 1, digits.Length - e - 1);
            }
            else
            {
                sb.Append("0.").Append('0', -(e + 1)).Append(digits);
            }
            return sb.ToString();
        }

        // Returns (digits, n) with value = 0.digits x 10^n and no leading/trailing zeros in digits.
        private static (string, int) ShortestDigits(double value)
        {
            string r = value.ToString("R", CultureInfo.InvariantCulture);
            int exp = 0;
            int ePos = r.IndexOfAny(new[] { 'E', 'e' });
            string mantissa = r;
            if (ePos >= 0)
            {
                exp = int.Parse(r.AsSpan(ePos + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                mantissa = r.Substring(0, ePos);
            }

            int point = mantissa.IndexOf('.');
            string digits = point >= 0 ? mantissa.Remove(point, 1) : mantissa;
            int pointPos = point >= 0 ? point : mantissa.Length;

            int leading = 0;
            while (leading < digits.Length - 1 && digits[leading] == '0') leading++;
            digits = digits.Substring(leading).TrimEnd('0');
            if (digits.Length == 0) digits = "0";
            return (digits, pointPos - leading + exp);
        }

        // Number.prototype.toString(radix) for radix != 10.
        public static string ToRadixString(double value, int radix)
        {
            if (double.IsNaN(value)) return "NaN";
            if (double.IsInfinity(value)) return value > 0 ? "Infinity" : "-Infinity";
            if (value == 0) return "0";
            bool negative = value < 0;
            value = Math.Abs(value);

            double intPart = Math.Floor(value);
            double frac = value - intPart;
            const string chars = "0123456789abcdefghijklmnopqrstuvwxyz";
            var sb = new StringBuilder();
            if (intPart == 0) sb.Append('0');
            while (intPart >= 1)
            {
                double rem = intPart % radix;
                sb.Insert(0, chars[(int)rem]);
                intPart = Math.Floor(intPart / radix);
            }
            if (frac > 0)
            {
                sb.Append('.');
                for (int i = 0; i < 52 && frac > 0; i++)
                {
                    frac *= radix;
                    int d = (int)Math.Floor(frac);
                    sb.Append(chars[d]);
                    frac -= d;
                }
            }
            if (negative) sb.Insert(0, '-');
            return sb.ToString();
        }
    }
}
