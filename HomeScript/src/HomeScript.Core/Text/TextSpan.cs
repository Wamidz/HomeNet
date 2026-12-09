namespace HomeScript.Text
{
    // A half-open range [Start, End) of character offsets in a SourceText.
    public readonly record struct TextSpan(int Start, int Length)
    {
        public int End => Start + Length;

        public static TextSpan FromBounds(int start, int end) => new TextSpan(start, Math.Max(0, end - start));

        public static TextSpan Cover(TextSpan first, TextSpan last) => FromBounds(first.Start, Math.Max(first.End, last.End));

        public bool Contains(int offset) => offset >= Start && offset < End;

        public bool OverlapsWith(TextSpan other) => Start < other.End && other.Start < End;

        public override string ToString() => $"[{Start}..{End})";
    }

    // A 1-based line/column position, as editors and error messages show it.
    public readonly record struct SourceLocation(int Line, int Column)
    {
        public override string ToString() => $"{Line}:{Column}";
    }
}
