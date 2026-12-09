using HomeScript.Text;

namespace HomeScript.Tests
{
    public class SourceTextTests
    {
        [Fact]
        public void Maps_offsets_to_one_based_line_and_column()
        {
            var text = new SourceText("ab\ncd\r\nef");
            Assert.Equal(new SourceLocation(1, 1), text.GetLocation(0));
            Assert.Equal(new SourceLocation(1, 3), text.GetLocation(2));
            Assert.Equal(new SourceLocation(2, 1), text.GetLocation(3));
            Assert.Equal(new SourceLocation(3, 2), text.GetLocation(8));
            Assert.Equal(3, text.LineCount);
        }

        [Fact]
        public void Treats_unicode_line_separators_as_line_breaks()
        {
            var text = new SourceText("a\u2028b\u2029c");
            Assert.Equal(new SourceLocation(3, 1), text.GetLocation(4));
            Assert.Equal("b", text.GetLineText(1));
        }

        [Fact]
        public void Span_cover_spans_both_ranges()
        {
            TextSpan span = TextSpan.Cover(new TextSpan(2, 3), new TextSpan(10, 2));
            Assert.Equal(2, span.Start);
            Assert.Equal(12, span.End);
        }
    }
}
