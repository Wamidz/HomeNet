using HomeScript.Runtime;

namespace HomeScript.Tests
{
    public class BuiltinsCoreTests : InterpreterTestBase
    {
        [Theory]
        [InlineData("typeof Symbol()", "symbol")]
        [InlineData("Symbol('x').toString()", "Symbol(x)")]
        [InlineData("Symbol('d').description", "d")]
        [InlineData("Symbol.for('k') === Symbol.for('k')", "true")]
        [InlineData("Symbol.keyFor(Symbol.for('k'))", "k")]
        [InlineData("Symbol('a') === Symbol('a')", "false")]
        [InlineData("var s = Symbol('s'); var o = {}; o[s] = 1; o.a = 2; Object.keys(o).length + ':' + Object.getOwnPropertySymbols(o).length", "1:1")]
        [InlineData("var s = Symbol(); var o = { [s]: 5 }; JSON.stringify(o) + o[s]", "{}5")]
        [InlineData("var o = { [Symbol.toPrimitive](h) { return h } }; `${o}` + (o + '') + (+{ [Symbol.toPrimitive]() { return 7 } })", "stringdefault7")]
        [InlineData("Object.prototype.toString.call({ [Symbol.toStringTag]: 'Foo' })", "[object Foo]")]
        [InlineData("var Even = { [Symbol.hasInstance](n) { return n % 2 === 0 } }; (2 instanceof Even) + ',' + (3 instanceof Even)", "true,false")]
        [InlineData("var o = { [Symbol.iterator]: function() {} }; o[Symbol.iterator].name", "[Symbol.iterator]")]
        public void Symbols(string code, string expected) => Assert.Equal(expected, Str(code));

        [Fact]
        public void Symbol_to_string_conversion_throws_type_error()
        {
            Assert.StartsWith("TypeError", Throws("Symbol() + ''"));
            Assert.Equal("caught", Str("try { `${Symbol()}` } catch (e) { e instanceof TypeError ? 'caught' : 'wrong' }"));
        }

        [Theory]
        [InlineData("var r = []; for (var x of [1, 2, 3]) r.push(x); r.join()", "1,2,3")]
        [InlineData("var r = []; for (var c of 'a\\uD83D\\uDE00b') r.push(c.length); r.join()", "1,2,1")]
        [InlineData("[...new Set([1, 1, 2])].join()", "1,2")]
        [InlineData("var it = [5, 6][Symbol.iterator](); var a = it.next(); var b = it.next(); var c = it.next(); [a.value, b.value, c.done].join()", "5,6,true")]
        [InlineData("[...['a', 'b'].entries()].join('|')", "0,a|1,b")]
        [InlineData("[...['a', 'b'].keys()].join()", "0,1")]
        [InlineData("var o = { from: 1, to: 3, [Symbol.iterator]() { var c = this.from, t = this.to; return { next: () => c <= t ? { value: c++, done: false } : { value: undefined, done: true } } } }; [...o].join()", "1,2,3")]
        [InlineData("Array.from(new Map([[1, 'a'], [2, 'b']]).values()).join()", "a,b")]
        [InlineData("var s = new Set([1, 2, 3, 4, 5]); [...s].slice(2).join() + '|' + Math.max(...s)", "3,4,5|5")]
        [InlineData("(function() { return [...arguments].join() })(7, 8)", "7,8")]
        [InlineData("var ip = Object.getPrototypeOf(Object.getPrototypeOf([][Symbol.iterator]())); ip[Symbol.iterator].call(ip) === ip", "true")]
        public void Iterators(string code, string expected) => Assert.Equal(expected, Str(code));

        [Fact]
        public void For_of_closes_iterator_on_break_and_throw()
        {
            Assert.Equal("closed:1", Str(@"
                var log = '';
                var it = { i: 0, [Symbol.iterator]() { return this }, next() { return { value: ++this.i, done: false } }, return() { log = 'closed:' + this.i; return {} } };
                for (var v of it) { if (v === 1) break }
                log"));
            Assert.Equal("closed:2|boom", Str(@"
                var log = '';
                var it = { i: 0, [Symbol.iterator]() { return this }, next() { return { value: ++this.i, done: false } }, return() { log = 'closed:' + this.i; return {} } };
                try { for (var v of it) { if (v === 2) throw new Error('boom') } } catch (e) { log += '|' + e.message }
                log"));
        }

        [Theory]
        [InlineData("JSON.stringify({ a: [1, 'x', null, true], b: { c: undefined, d: function() {} } })", "{\"a\":[1,\"x\",null,true],\"b\":{}}")]
        [InlineData("JSON.stringify([undefined, function() {}, NaN, Infinity])", "[null,null,null,null]")]
        [InlineData("JSON.stringify('a\"b\\n\\u0001')", "\"a\\\"b\\n\\u0001\"")]
        [InlineData("JSON.stringify({ a: 1, b: [1, 2] }, null, 2)", "{\n  \"a\": 1,\n  \"b\": [\n    1,\n    2\n  ]\n}")]
        [InlineData("JSON.stringify({ a: 1, b: 2, c: 3 }, ['a', 'c'])", "{\"a\":1,\"c\":3}")]
        [InlineData("JSON.stringify({ a: 1, b: 'x' }, (k, v) => typeof v === 'number' ? v * 10 : v)", "{\"a\":10,\"b\":\"x\"}")]
        [InlineData("JSON.stringify({ toJSON() { return 'custom' } })", "\"custom\"")]
        [InlineData("JSON.stringify(new Date(Date.UTC(2020, 0, 2, 3, 4, 5, 6)))", "\"2020-01-02T03:04:05.006Z\"")]
        [InlineData("JSON.stringify()", "undefined")]
        [InlineData("var o = JSON.parse('{\"a\":[1,2,{\"b\":null}],\"c\":\"\\\\u00e9\",\"d\":-1.5e2}'); [o.a[2].b, o.c.charCodeAt(0), o.d, o.a.length].join()", ",233,-150,3")]
        [InlineData("JSON.parse('[1,2,3]', (k, v) => Array.isArray(v) ? v : v * 2).join()", "2,4,6")]
        [InlineData("JSON.parse(' true ')", "true")]
        [InlineData("JSON.parse('\"\\\\ud83d\\\\ude00\"').length", "2")]
        public void Json(string code, string expected) => Assert.Equal(expected, Str(code));

        [Theory]
        [InlineData("JSON.parse('{a:1}')")]
        [InlineData("JSON.parse('[1,]')")]
        [InlineData("JSON.parse(\"'x'\")")]
        [InlineData("JSON.parse('')")]
        [InlineData("JSON.parse('01')")]
        public void Json_parse_rejects_invalid_input(string code) => Assert.StartsWith("SyntaxError", Throws(code));

        [Fact]
        public void Json_stringify_detects_cycles()
        {
            Assert.StartsWith("TypeError", Throws("var a = {}; a.self = a; JSON.stringify(a)"));
        }

        [Theory]
        [InlineData("Math.max(1, 5, 3) + Math.min(4, 2)", "7")]
        [InlineData("Math.max()", "-Infinity")]
        [InlineData("Math.max(1, NaN)", "NaN")]
        [InlineData("Math.round(2.5) + ',' + Math.round(-2.5) + ',' + Math.round(-0.4)", "3,-2,0")]
        [InlineData("Object.is(Math.round(-0.4), -0)", "true")]
        [InlineData("Math.trunc(-4.7) + ',' + Math.sign(-3) + ',' + Math.cbrt(27)", "-4,-1,3")]
        [InlineData("Math.hypot(3, 4)", "5")]
        [InlineData("Math.clz32(1) + ',' + Math.imul(0xffffffff, 5)", "31,-5")]
        [InlineData("Math.fround(5.5) + ',' + (Math.fround(5.05) === 5.05)", "5.5,false")]
        [InlineData("Math.pow(2, 10) + ',' + 2 ** 0.5 * 2 ** 0.5", "1024,2.0000000000000004")]
        [InlineData("var r = Math.random(); r >= 0 && r < 1", "true")]
        [InlineData("Math.abs(-7.25) + ',' + Math.floor(-1.5) + ',' + Math.ceil(1.2)", "7.25,-2,2")]
        [InlineData("Math.log2(8) + ',' + Math.log10(1000) + ',' + Math.expm1(0)", "3,3,0")]
        [InlineData("Object.prototype.toString.call(Math)", "[object Math]")]
        public void MathFunctions(string code, string expected) => Assert.Equal(expected, Str(code));

        [Theory]
        [InlineData("encodeURIComponent('a b&c/d?\u00E9')", "a%20b%26c%2Fd%3F%C3%A9")]
        [InlineData("encodeURI('http://x.y/a b?q=1&r=\u00E9#h')", "http://x.y/a%20b?q=1&r=%C3%A9#h")]
        [InlineData("decodeURIComponent('%E2%82%AC%20x')", "\u20AC x")]
        [InlineData("decodeURI('%2F%20')", "%2F ")]
        [InlineData("escape('a b+\u00E9')", "a%20b+%E9")]
        [InlineData("unescape('%u20AC%41')", "\u20ACA")]
        public void Uri_functions(string code, string expected) => Assert.Equal(expected, Str(code));

        [Fact]
        public void Malformed_uri_throws_uri_error()
        {
            Assert.StartsWith("URIError", Throws("decodeURIComponent('%E2%82')"));
        }
    }
}
