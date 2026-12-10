using HomeScript.Runtime;

namespace HomeScript.Tests
{
    // Date tests stick to UTC methods so they pass in any local time zone.
    public class BuiltinsDateRegExpTests : InterpreterTestBase
    {
        [Theory]
        [InlineData("new Date(Date.UTC(2024, 1, 29, 12, 30, 15, 250)).toISOString()", "2024-02-29T12:30:15.250Z")]
        [InlineData("Date.parse('2024-03-10T05:06:07Z')", "1710047167000")]
        [InlineData("Date.parse('2024-03-10T05:06:07.5+02:00')", "1710039967500")]
        [InlineData("new Date('2024-03-10').getTime()", "1710028800000")]
        [InlineData("new Date(0).toISOString()", "1970-01-01T00:00:00.000Z")]
        [InlineData("new Date(-1).getUTCFullYear()", "1969")]
        [InlineData("var d = new Date(Date.UTC(2020, 0, 31)); d.setUTCMonth(1); d.toISOString()", "2020-03-02T00:00:00.000Z")]
        [InlineData("var d = new Date(Date.UTC(2020, 11, 31, 23, 59, 59)); d.setUTCSeconds(60); d.getUTCFullYear()", "2021")]
        [InlineData("new Date(Date.UTC(2024, 0, 7)).getUTCDay()", "0")]
        [InlineData("new Date(Date.UTC(2024, 0, 7)).toUTCString()", "Sun, 07 Jan 2024 00:00:00 GMT")]
        [InlineData("isNaN(new Date('not a date')) + ',' + new Date(NaN).getTime() + ',' + String(new Date(NaN))", "true,NaN,Invalid Date")]
        [InlineData("Date.UTC(275760, 8, 13) + ',' + new Date(8.64e15 + 1).getTime()", "8640000000000000,NaN")]
        [InlineData("typeof Date.now() + ',' + (Date.now() > 1.7e12) + ',' + typeof Date()", "number,true,string")]
        [InlineData("new Date(2020, 5, 15, 10).getHours() + ',' + new Date(2020, 5, 15).getDate()", "10,15")]
        [InlineData("new Date(Date.UTC(2020, 0, 1)) - new Date(Date.UTC(2019, 11, 31))", "86400000")]
        [InlineData("var d = new Date(5); d.valueOf() + ',' + (d[Symbol.toPrimitive]('number')) + ',' + typeof (d + 1)", "5,5,string")]
        [InlineData("Date.parse('Tue, 05 Mar 2024 10:00:00 GMT')", "1709632800000")]
        [InlineData("Object.prototype.toString.call(new Date())", "[object Date]")]
        public void Dates(string code, string expected) => Assert.Equal(expected, Str(code));

        [Fact]
        public void Invalid_date_to_iso_string_throws_range_error()
        {
            Assert.StartsWith("RangeError", Throws("new Date(NaN).toISOString()"));
        }

        [Fact]
        public void Local_time_round_trips_through_components()
        {
            Assert.Equal("true", Str("var d = new Date(2023, 6, 4, 13, 14, 15, 16); var e = new Date(d.getFullYear(), d.getMonth(), d.getDate(), d.getHours(), d.getMinutes(), d.getSeconds(), d.getMilliseconds()); d.getTime() === e.getTime()"));
            Assert.Equal("true", Str("var d = new Date(); Math.abs(d.getTimezoneOffset()) <= 14 * 60"));
        }

        [Theory]
        [InlineData("/(\\d+)-(\\d+)/.exec('a 12-34 b').slice(1).join() + ',' + /(\\d+)-(\\d+)/.exec('a 12-34 b').index", "12,34,2")]
        [InlineData("var m = /(?<y>\\d{4})-(?<m>\\d\\d)/.exec('on 2024-05'); m.groups.y + '/' + m.groups.m + '/' + m[1]", "2024/05/2024")]
        [InlineData("'2024-05'.replace(/(?<y>\\d+)-(?<m>\\d+)/, '$<m>.$<y>')", "05.2024")]
        [InlineData("'John Smith'.replace(/(\\w+)\\s(\\w+)/, '$2, $1')", "Smith, John")]
        [InlineData("'aaa'.replace(/a/g, (m, off) => off)", "012")]
        [InlineData("'x-y_z'.replace(/[-_](.)/g, (_, c) => c.toUpperCase())", "xYZ")]
        [InlineData("'a1b22c333'.match(/\\d+/g).join()", "1,22,333")]
        [InlineData("[...'a1b2'.matchAll(/[a-z](\\d)/g)].map(m => m[1] + '@' + m.index).join()", "1@0,2@2")]
        [InlineData("'one  two three'.split(/\\s+/).join('|') + ',' + 'a,b'.split(/(,)/).join('|')", "one|two|three,a|,|b")]
        [InlineData("var r = /o/g; r.test('foo') + ',' + r.lastIndex + ',' + r.test('foo') + ',' + r.lastIndex + ',' + r.test('foo')", "true,2,true,3,false")]
        [InlineData("var r = /a/y; r.lastIndex = 1; r.test('ba') + ',' + r.test('ba')", "true,false")]
        [InlineData("/\\bfoo\\b/.test('a foo b') + ',' + /\\bfoo\\b/.test('afoob')", "true,false")]
        [InlineData("/^b$/m.test('a\\nb\\nc') + ',' + /^b$/.test('a\\nb')", "true,false")]
        [InlineData("/a.c/.test('a\\nc') + ',' + /a.c/s.test('a\\nc')", "false,true")]
        [InlineData("/\\d/.test('\u0663') + ',' + /\\w/.test('\u00E9') + ',' + /\\s/.test('\\u00a0')", "false,false,true")]
        [InlineData("/ABC/i.test('abc') + ',' + /[^]/.test('\\n') + ',' + /[]/.test('a')", "true,true,false")]
        [InlineData("/(a)|b/.exec('b')[1] === undefined", "true")]
        [InlineData("/(a)?\\1b/.test('b')", "true")]
        [InlineData("/\\u{1F600}/u.test('\\uD83D\\uDE00') + ',' + /^.$/u.test('\\uD83D\\uDE00') + ',' + /^.$/.test('\\uD83D\\uDE00')", "true,true,false")]
        [InlineData("/\\p{Lu}/u.test('\u00C9') + ',' + /\\p{L}+/u.exec('h\u00E9llo1')[0]", "true,h\u00E9llo")]
        [InlineData("/x/gimsuy.flags + ',' + /x/g.source + ',' + new RegExp('a/b').source + ',' + String(/a/gi)", "gimsuy,x,a\\/b,/a/gi")]
        [InlineData("new RegExp('\\\\d+', 'g').exec('ab123')[0] + ',' + RegExp(/x/g).global + ',' + new RegExp(/x/g, 'i').flags", "123,true,i")]
        [InlineData("/(?=a)a(?!b)/.test('ac') + ',' + /(?<=\\$)\\d+/.exec('cost $42')[0] + ',' + /(?<!\\$)\\b\\d+/.exec('$1 2')[0]", "true,42,2")]
        [InlineData("'aBc'.replace(/b/i, '[$`|$\\'|$$]')", "a[a|c|$]c")]
        [InlineData("/\\cJ/.test('\\n') + ',' + /\\x41\\101/.test('AA') + ',' + /[\\b]/.test('\\b')", "true,true,true")]
        [InlineData("/a{2,}/.test('aa') + ',' + /a{,2}/.test('a{,2}') + ',' + /]/.test(']') + ',' + /{/.test('{')", "true,true,true,true")]
        [InlineData("/(\\d+)/.exec('x42'); RegExp.$1", "42")]
        [InlineData("var re = /x/; re.exec = function() { return ['custom'] }; re.test('nope')", "true")]
        [InlineData("'abc'.replace({ [Symbol.replace]: (s, r) => s + r }, '!')", "abc!")]
        public void Regexps(string code, string expected) => Assert.Equal(expected, Str(code));

        [Fact]
        public void Invalid_regex_is_syntax_error()
        {
            Assert.StartsWith("SyntaxError", Throws("new RegExp('(')"));
            Assert.StartsWith("SyntaxError", Throws("new RegExp('a', 'gg')"));
            Assert.StartsWith("TypeError", Throws("'a'.matchAll(/a/)"));
        }
    }
}
