using HomeScript.Runtime;

namespace HomeScript.Tests
{
    public class InterpreterBasicsTests : InterpreterTestBase
    {
        [Theory]
        [InlineData("1 + 2 * 3", "7")]
        [InlineData("7 % 3 + 2 ** 10", "1025")]
        [InlineData("-7 % 3", "-1")]
        [InlineData("1 / 0", "Infinity")]
        [InlineData("0 / 0", "NaN")]
        [InlineData("'3' * '4'", "12")]
        [InlineData("'3' + 4", "34")]
        [InlineData("3 + 4 + '5'", "75")]
        [InlineData("[] + {}", "[object Object]")]
        [InlineData("[1, 2] + [3]", "1,23")]
        [InlineData("true + 1", "2")]
        [InlineData("null + 1", "1")]
        [InlineData("undefined + 1", "NaN")]
        [InlineData("'5' - - '2'", "7")]
        [InlineData("1 << 31", "-2147483648")]
        [InlineData("-1 >>> 0", "4294967295")]
        [InlineData("~5 & 0xFF | 0x100 ^ 1", "507")]
        [InlineData("1 ** NaN", "NaN")]
        public void Arithmetic_and_coercion(string code, string expected)
        {
            Assert.Equal(expected, Str(code));
        }

        [Theory]
        [InlineData("0.1 + 0.2", "0.30000000000000004")]
        [InlineData("1e21", "1e+21")]
        [InlineData("123456789012345680000", "123456789012345680000")]
        [InlineData("0.000001", "0.000001")]
        [InlineData("0.0000001", "1e-7")]
        [InlineData("1.5e-10", "1.5e-10")]
        [InlineData("-1e-7", "-1e-7")]
        [InlineData("2 ** 53", "9007199254740992")]
        [InlineData("100 / 3", "33.333333333333336")]
        [InlineData("(255).toString(16)", "ff")]
        [InlineData("(0.5).toString(2)", "0.1")]
        public void Number_to_string_follows_spec(string code, string expected)
        {
            Assert.Equal(expected, Str(code));
        }

        [Theory]
        [InlineData("1 == '1'", true)]
        [InlineData("0 == ''", true)]
        [InlineData("null == undefined", true)]
        [InlineData("null == 0", false)]
        [InlineData("NaN == NaN", false)]
        [InlineData("[1] == 1", true)]
        [InlineData("'1,2' == [1, 2]", true)]
        [InlineData("true == '1'", true)]
        [InlineData("1 === '1'", false)]
        [InlineData("0 === -0", true)]
        [InlineData("'b' > 'a'", true)]
        [InlineData("'10' < '9'", true)]
        [InlineData("'10' < 9", false)]
        [InlineData("undefined < 1", false)]
        [InlineData("null >= 0", true)]
        public void Equality_and_comparison(string code, bool expected)
        {
            Assert.Equal(expected ? "true" : "false", Str(code));
        }

        [Theory]
        [InlineData("typeof 1", "number")]
        [InlineData("typeof 'a'", "string")]
        [InlineData("typeof null", "object")]
        [InlineData("typeof undefined", "undefined")]
        [InlineData("typeof notDeclaredAnywhere", "undefined")]
        [InlineData("typeof function () {}", "function")]
        [InlineData("typeof []", "object")]
        [InlineData("typeof Object", "function")]
        public void Typeof(string code, string expected)
        {
            Assert.Equal(expected, Str(code));
        }

        [Fact]
        public void Strings_have_length_and_indexing()
        {
            Assert.Equal("5 e", Str("var s = 'hello'; s.length + ' ' + s[1]"));
            Assert.Equal("undefined", Str("'abc'[5]"));
        }

        [Fact]
        public void Template_literals_convert_values()
        {
            Assert.Equal("a=1, b=x,y, c=null", Str("var a = 1, b = ['x', 'y']; `a=${a}, b=${b}, c=${null}`"));
        }

        [Fact]
        public void Tagged_template_receives_cooked_and_raw_strings()
        {
            Assert.Equal("a\n|a\\n|5", Str("function tag(s, v) { return s[0] + '|' + s.raw[0] + '|' + v } tag`a\\n${5}`"));
        }

        [Fact]
        public void Logical_operators_short_circuit_and_return_operands()
        {
            Assert.Equal("[ 0, 'x', 'd', 0, 'y' ]", Eval("var calls = 0; function x() { calls++; return 'x' } [0 && x(), 0 || x(), null ?? 'd', 0 ?? 'd', 'y' || x()]"));
            Assert.Equal("1", Str("calls"));
        }

        [Fact]
        public void Logical_assignment()
        {
            Assert.Equal("[ 5, 0, 'set' ]", Eval("var a = null, b = 0, c; a ??= 5; b &&= 9; c ||= 'set'; [a, b, c]"));
        }

        [Fact]
        public void Optional_chaining_short_circuits_the_whole_chain()
        {
            Assert.Equal("[ undefined, undefined, 3, undefined ]", Eval("var o = { a: { b: () => 3 } }, n = null; [n?.x.y.z, n?.(), o.a?.b(), o.missing?.()]"));
        }

        [Fact]
        public void Completion_value_is_last_expression_statement()
        {
            Assert.Equal("3", Str("1; 2; if (true) { 3 }"));
        }

        [Fact]
        public void Comma_conditional_and_void()
        {
            Assert.Equal("[ 3, 'yes', undefined ]", Eval("[(1, 2, 3), 1 < 2 ? 'yes' : 'no', void 'x']"));
        }

        [Fact]
        public void Increment_and_compound_assignment()
        {
            Assert.Equal("[ 1, 3, 3, 12, 'ab' ]", Eval("var i = 1, s = 'a'; var r = [i++, ++i, i]; i *= 4; s += 'b'; r.push(i, s); r"));
            Assert.Equal("[ 2, 1 ]", Eval("var o = { n: 1 }; var old = o.n++; [o.n, old]"));
        }
    }
}
