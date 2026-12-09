using System.Globalization;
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
