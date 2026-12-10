using System.Globalization;
using System.Text;

namespace HomeScript.Runtime.Builtins
{
    // encodeURI(Component), decodeURI(Component), escape and unescape.
    internal static class UriCoding
    {
        public const string UnreservedComponent = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.!~*'()";
        public const string UnreservedUri = UnreservedComponent + ";/?:@&=+$,#";

        public static string Encode(Realm realm, string s, string unescaped)
        {
            var sb = new StringBuilder(s.Length);
            Span<byte> utf8 = stackalloc byte[4];
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c < 128 && unescaped.IndexOf(c) >= 0)
                {
                    sb.Append(c);
                    continue;
                }
                int cp;
                if (char.IsLowSurrogate(c)) throw realm.Throw(ErrorType.URIError, "URI malformed");
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) throw realm.Throw(ErrorType.URIError, "URI malformed");
                    cp = char.ConvertToUtf32(c, s[++i]);
                }
                else
                {
                    cp = c;
                }
                int n = new Rune(cp).EncodeToUtf8(utf8);
                for (int b = 0; b < n; b++) sb.Append('%').Append(utf8[b].ToString("X2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        public static string Decode(Realm realm, string s, string reserved)
        {
            if (s.IndexOf('%') < 0) return s;
            var sb = new StringBuilder(s.Length);
            for (int k = 0; k < s.Length; k++)
            {
                char c = s[k];
                if (c != '%')
                {
                    sb.Append(c);
                    continue;
                }
                int start = k;
                int b = HexByte(realm, s, k);
                k += 2;
                if (b < 0x80)
                {
                    char ch = (char)b;
                    if (reserved.IndexOf(ch) >= 0) sb.Append(s, start, 3);
                    else sb.Append(ch);
                    continue;
                }
                int n = (b & 0xE0) == 0xC0 ? 2 : (b & 0xF0) == 0xE0 ? 3 : (b & 0xF8) == 0xF0 ? 4 : 0;
                if (n == 0) throw realm.Throw(ErrorType.URIError, "URI malformed");
                var bytes = new byte[n];
                bytes[0] = (byte)b;
                for (int j = 1; j < n; j++)
                {
                    k++;
                    if (k >= s.Length || s[k] != '%') throw realm.Throw(ErrorType.URIError, "URI malformed");
                    int next = HexByte(realm, s, k);
                    if ((next & 0xC0) != 0x80) throw realm.Throw(ErrorType.URIError, "URI malformed");
                    bytes[j] = (byte)next;
                    k += 2;
                }
                if (Rune.DecodeFromUtf8(bytes, out Rune rune, out int consumed) != System.Buffers.OperationStatus.Done || consumed != n)
                {
                    throw realm.Throw(ErrorType.URIError, "URI malformed");
                }
                sb.Append(rune.ToString());
            }
            return sb.ToString();
        }

        private static int HexByte(Realm realm, string s, int percentIndex)
        {
            if (percentIndex + 2 >= s.Length) throw realm.Throw(ErrorType.URIError, "URI malformed");
            int h = TypeConverter.DigitValue(s[percentIndex + 1]), l = TypeConverter.DigitValue(s[percentIndex + 2]);
            if (h < 0 || h > 15 || l < 0 || l > 15) throw realm.Throw(ErrorType.URIError, "URI malformed");
            return h * 16 + l;
        }

        public static string Escape(string s)
        {
            const string keep = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789@*_+-./";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (c < 128 && keep.IndexOf(c) >= 0) sb.Append(c);
                else if (c < 256) sb.Append('%').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
                else sb.Append("%u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        public static string Unescape(string s)
        {
            var sb = new StringBuilder(s.Length);
            for (int k = 0; k < s.Length; k++)
            {
                char c = s[k];
                if (c == '%')
                {
                    if (k + 5 < s.Length && s[k + 1] == 'u' && TryHex(s, k + 2, 4, out int u))
                    {
                        sb.Append((char)u);
                        k += 5;
                        continue;
                    }
                    if (k + 2 < s.Length && TryHex(s, k + 1, 2, out int b))
                    {
                        sb.Append((char)b);
                        k += 2;
                        continue;
                    }
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        private static bool TryHex(string s, int start, int count, out int value)
        {
            value = 0;
            for (int i = 0; i < count; i++)
            {
                int d = TypeConverter.DigitValue(s[start + i]);
                if (d < 0 || d > 15) return false;
                value = value * 16 + d;
            }
            return true;
        }
    }
}
