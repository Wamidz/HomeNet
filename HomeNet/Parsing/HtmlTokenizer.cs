using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace HomeNet.Parsing
{
    public enum HtmlTokenType
    {
        StartTag,
        EndTag,
        Text
    }

    public class HtmlToken
    {
        public HtmlTokenType Type { get; set; }
        public string Name { get; set; } = string.Empty;   // lower-case tag name for tags
        public string Text { get; set; } = string.Empty;   // decoded text for text tokens
        public bool SelfClosing { get; set; }
        public Dictionary<string, string> Attributes { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    // Forgiving, single-pass HTML tokenizer. Never throws on malformed markup: anything it can't
    // read as a tag is treated as text. Comments, doctypes and processing instructions are dropped.
    public class HtmlTokenizer
    {
        // Elements whose content is not markup. script/style are kept raw, textarea/title get entity decoding.
        private static readonly HashSet<string> RawTextElements = new HashSet<string> { "script", "style", "textarea", "title", "xmp" };
        private static readonly HashSet<string> DecodedRawTextElements = new HashSet<string> { "textarea", "title" };

        public List<HtmlToken> Tokenize(string html)
        {
            var tokens = new List<HtmlToken>();
            if (string.IsNullOrEmpty(html)) return tokens;

            html = html.Replace("\r\n", "\n").Replace('\r', '\n');
            int len = html.Length;
            int pos = 0;
            var text = new StringBuilder();

            while (pos < len)
            {
                char c = html[pos];

                if (c != '<' || pos + 1 >= len)
                {
                    int nextLt = html.IndexOf('<', pos + 1);
                    if (nextLt < 0) nextLt = len;
                    text.Append(html, pos, nextLt - pos);
                    pos = nextLt;
                    continue;
                }

                char next = html[pos + 1];

                // Comments: <!-- ... -->
                if (next == '!' && string.CompareOrdinal(html, pos, "<!--", 0, 4) == 0)
                {
                    int end = html.IndexOf("-->", pos + 4, StringComparison.Ordinal);
                    pos = end < 0 ? len : end + 3;
                    continue;
                }

                // Doctype, CDATA, processing instructions: skip to the next '>'
                if (next == '!' || next == '?')
                {
                    int close = html.IndexOf('>', pos + 2);
                    pos = close < 0 ? len : close + 1;
                    continue;
                }

                // End tag: </name ...>
                if (next == '/' && pos + 2 < len && char.IsLetter(html[pos + 2]))
                {
                    FlushText(tokens, text);

                    int p = pos + 2;
                    int nameStart = p;
                    while (p < len && !IsTagNameEnd(html[p])) p++;
                    string name = html.Substring(nameStart, p - nameStart).ToLowerInvariant();

                    int close = html.IndexOf('>', p);
                    pos = close < 0 ? len : close + 1;

                    tokens.Add(new HtmlToken { Type = HtmlTokenType.EndTag, Name = name });
                    continue;
                }

                // Start tag: <name attr=value ...>
                if (char.IsLetter(next))
                {
                    FlushText(tokens, text);

                    HtmlToken tag = ReadStartTag(html, pos, out int afterTag);
                    tokens.Add(tag);
                    pos = afterTag;

                    if (RawTextElements.Contains(tag.Name) && !tag.SelfClosing)
                    {
                        int closeIndex = html.IndexOf("</" + tag.Name, pos, StringComparison.OrdinalIgnoreCase);
                        if (closeIndex < 0) closeIndex = len;

                        string rawContent = html.Substring(pos, closeIndex - pos);
                        if (DecodedRawTextElements.Contains(tag.Name))
                        {
                            rawContent = WebUtility.HtmlDecode(rawContent);
                        }

                        if (rawContent.Length > 0)
                        {
                            tokens.Add(new HtmlToken { Type = HtmlTokenType.Text, Text = rawContent });
                        }

                        tokens.Add(new HtmlToken { Type = HtmlTokenType.EndTag, Name = tag.Name });

                        if (closeIndex >= len)
                        {
                            pos = len;
                        }
                        else
                        {
                            int close = html.IndexOf('>', closeIndex);
                            pos = close < 0 ? len : close + 1;
                        }
                    }
                    continue;
                }

                // A lone '<' that doesn't start a tag (e.g. "a < b") is plain text
                text.Append('<');
                pos++;
            }

            FlushText(tokens, text);
            return tokens;
        }

        private static HtmlToken ReadStartTag(string html, int start, out int endPos)
        {
            int len = html.Length;
            int p = start + 1;
            int nameStart = p;
            while (p < len && !IsTagNameEnd(html[p])) p++;

            var token = new HtmlToken
            {
                Type = HtmlTokenType.StartTag,
                Name = html.Substring(nameStart, p - nameStart).ToLowerInvariant()
            };

            while (p < len)
            {
                while (p < len && char.IsWhiteSpace(html[p])) p++;
                if (p >= len) break;

                char ch = html[p];
                if (ch == '>')
                {
                    p++;
                    break;
                }

                if (ch == '/')
                {
                    if (p + 1 < len && html[p + 1] == '>')
                    {
                        token.SelfClosing = true;
                        p += 2;
                        break;
                    }
                    p++;
                    continue;
                }

                // Attribute name
                int attrStart = p;
                while (p < len && !char.IsWhiteSpace(html[p]) && html[p] != '=' && html[p] != '>' &&
                       !(html[p] == '/' && p + 1 < len && html[p + 1] == '>'))
                {
                    p++;
                }

                if (p == attrStart)
                {
                    p++;
                    continue;
                }

                string attrName = html.Substring(attrStart, p - attrStart).ToLowerInvariant();
                string value = string.Empty;

                int afterName = p;
                while (p < len && char.IsWhiteSpace(html[p])) p++;

                if (p < len && html[p] == '=')
                {
                    p++;
                    while (p < len && char.IsWhiteSpace(html[p])) p++;

                    if (p < len && (html[p] == '"' || html[p] == '\''))
                    {
                        char quote = html[p];
                        int valueStart = p + 1;
                        int valueEnd = html.IndexOf(quote, valueStart);
                        if (valueEnd < 0) valueEnd = len;
                        value = html.Substring(valueStart, valueEnd - valueStart);
                        p = Math.Min(len, valueEnd + 1);
                    }
                    else
                    {
                        int valueStart = p;
                        while (p < len && !char.IsWhiteSpace(html[p]) && html[p] != '>') p++;
                        value = html.Substring(valueStart, p - valueStart);
                    }

                    value = WebUtility.HtmlDecode(value);
                }
                else
                {
                    // Boolean attribute (e.g. "checked"); rewind so the next attribute name isn't skipped
                    p = afterName;
                }

                // Per the HTML spec the first occurrence of a duplicated attribute wins
                if (!token.Attributes.ContainsKey(attrName))
                {
                    token.Attributes[attrName] = value;
                }
            }

            endPos = p;
            return token;
        }

        private static bool IsTagNameEnd(char c)
        {
            return char.IsWhiteSpace(c) || c == '>' || c == '/';
        }

        private static void FlushText(List<HtmlToken> tokens, StringBuilder text)
        {
            if (text.Length == 0) return;
            tokens.Add(new HtmlToken { Type = HtmlTokenType.Text, Text = WebUtility.HtmlDecode(text.ToString()) });
            text.Clear();
        }
    }
}
