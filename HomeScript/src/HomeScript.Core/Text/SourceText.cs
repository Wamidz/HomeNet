namespace HomeScript.Text
{
    // Script source plus a line table, so any offset can be mapped to a line and column cheaply.
    public sealed class SourceText
    {
        private readonly int[] _lineStarts;

        public string Text { get; }
        public string FileName { get; }

        public SourceText(string text, string fileName = "<script>")
        {
            Text = text ?? string.Empty;
            FileName = fileName ?? "<script>";
            _lineStarts = ComputeLineStarts(Text);
        }

        public int Length => Text.Length;
        public int LineCount => _lineStarts.Length;
        public char this[int index] => Text[index];

        public string GetText(TextSpan span) => Text.Substring(span.Start, Math.Min(span.Length, Text.Length - span.Start));

        // Zero-based line index containing the given offset.
        public int GetLineIndex(int offset)
        {
            int index = Array.BinarySearch(_lineStarts, offset);
            return index >= 0 ? index : ~index - 1;
        }

        public SourceLocation GetLocation(int offset)
        {
            offset = Math.Clamp(offset, 0, Text.Length);
            int line = GetLineIndex(offset);
            return new SourceLocation(line + 1, offset - _lineStarts[line] + 1);
        }

        public int GetLineStart(int lineIndex) => _lineStarts[lineIndex];

        public string GetLineText(int lineIndex)
        {
            int start = _lineStarts[lineIndex];
            int end = lineIndex + 1 < _lineStarts.Length ? _lineStarts[lineIndex + 1] : Text.Length;
            return Text.Substring(start, end - start).TrimEnd('\r', '\n', '\u2028', '\u2029');
        }

        // ECMAScript line terminators: LF, CR, CRLF, LS (U+2028), PS (U+2029).
        public static bool IsLineTerminator(char c) => c == '\n' || c == '\r' || c == '\u2028' || c == '\u2029';

        private static int[] ComputeLineStarts(string text)
        {
            var starts = new List<int> { 0 };
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                    starts.Add(i + 1);
                }
                else if (c == '\n' || c == '\u2028' || c == '\u2029')
                {
                    starts.Add(i + 1);
                }
            }
            return starts.ToArray();
        }
    }
}
