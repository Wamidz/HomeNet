using HomeScript.Runtime;

namespace HomeScript.Tests
{
    public class BuiltinsArrayStringTests : InterpreterTestBase
    {
        [Theory]
        [InlineData("[3, 1, 10, 2].sort().join()", "1,10,2,3")]
        [InlineData("[3, 1, 10, 2].sort((a, b) => a - b).join()", "1,2,3,10")]
        [InlineData("[{ k: 1, v: 'a' }, { k: 0, v: 'b' }, { k: 1, v: 'c' }, { k: 0, v: 'd' }].sort((x, y) => x.k - y.k).map(o => o.v).join('')", "bdac")]
        [InlineData("[1, undefined, , 0].sort().length + ':' + [1, undefined, , 0].sort()[2]", "4:undefined")]
        [InlineData("var a = [1, 2, 3, 4, 5]; var r = a.splice(1, 2, 'x'); a.join() + '|' + r.join()", "1,x,4,5|2,3")]
        [InlineData("[1, 2, 3, 4].slice(-2).join() + '|' + [1, 2, 3].slice(1, -1).join()", "3,4|2")]
        [InlineData("[1, [2, [3, [4]]]].flat().length + ',' + [1, [2, [3, [4]]]].flat(Infinity).join()", "3,1,2,3,4")]
        [InlineData("[1, 2].flatMap(x => [x, x * 2]).join()", "1,2,2,4")]
        [InlineData("[1, 2, 3].reduce((a, b) => a + b) + ',' + [1, 2, 3].reduceRight((a, b) => a + '' + b, '')", "6,321")]
        [InlineData("[NaN].indexOf(NaN) + ',' + [NaN].includes(NaN) + ',' + [1, 2, 1].lastIndexOf(1)", "-1,true,2")]
        [InlineData("[5, 12, 8].find(x => x > 6) + ',' + [5, 12, 8].findIndex(x => x > 6) + ',' + [5, 12, 8].findLast(x => x > 6) + ',' + [5, 12, 8].findLastIndex(x => x > 100)", "12,1,8,-1")]
        [InlineData("[1, 2, 3].at(-1) + ',' + [1, 2, 3].at(5)", "3,undefined")]
        [InlineData("Array.from({ length: 3 }, (_, i) => i * i).join()", "0,1,4")]
        [InlineData("Array.from('h\u00E9llo').length + ',' + Array.of(7, 8).join()", "5,7,8")]
        [InlineData("new Array(3).fill(0).join() + '|' + [1, 2, 3, 4].fill(9, 1, 3).join()", "0,0,0|1,9,9,4")]
        [InlineData("[1, 2, 3, 4, 5].copyWithin(0, 3).join()", "4,5,3,4,5")]
        [InlineData("[1, 2, 3].reverse().join() + '|' + [1, 2, 3].toReversed().join() + '|' + [3, 1, 2].toSorted().join()", "3,2,1|3,2,1|1,2,3")]
        [InlineData("[1, 2, 3].with(1, 'x').join() + '|' + [1, 2, 3].toSpliced(0, 1).join()", "1,x,3|2,3")]
        [InlineData("[1, [2, 3]].toString() + '|' + [null, undefined, 1].join('-')", "1,2,3|--1")]
        [InlineData("[1, 2, 3].some(x => x > 2) + ',' + [1, 2, 3].every(x => x > 2)", "true,false")]
        [InlineData("var r = []; [1, , 3].forEach((v, i) => r.push(i)); r.join()", "0,2")]
        [InlineData("Array.isArray([]) + ',' + Array.isArray({ length: 0 })", "true,false")]
        [InlineData("Array.prototype.map.call('abc', c => c.toUpperCase()).join('')", "ABC")]
        [InlineData("[].concat(1, [2, 3], [[4]]).length", "4")]
        [InlineData("function MyArr(n) { this.length = n } MyArr[Symbol.species] = MyArr; var a = [1, 2, 3]; a.constructor = MyArr; var m = a.map(x => x); (m instanceof MyArr) + ',' + m.length", "true,3")]
        [InlineData("var a = [1, 2, 3]; a.length = 1; a.join() + ',' + a[2]", "1,undefined")]
        [InlineData("Object.groupBy([1, 2, 3, 4], x => x % 2 ? 'odd' : 'even').odd.join()", "1,3")]
        public void Arrays(string code, string expected) => Assert.Equal(expected, Str(code));

        [Theory]
        [InlineData("'Hello'.padStart(8, '*') + '|' + 'Hi'.padEnd(5, 'ab')", "***Hello|Hiaba")]
        [InlineData("'  x  '.trim() + '|' + '  x  '.trimStart() + '|' + '  x  '.trimEnd() + '|'", "x|x  |  x|")]
        [InlineData("'abc'.repeat(2) + ',' + 'abcdef'.slice(-3, -1) + ',' + 'abcdef'.substring(4, 1) + ',' + 'abcdef'.substr(-4, 2)", "abcabc,de,bcd,cd")]
        [InlineData("'a,b,,c'.split(',').length + ',' + 'abc'.split('').join('-') + ',' + 'a1b2c'.split(/\\d/).join() + ',' + 'abc'.split('', 2).join()", "4,a-b-c,a,b,c,a,b")]
        [InlineData("'Hello World'.indexOf('o') + ',' + 'Hello World'.lastIndexOf('o') + ',' + 'Hello'.includes('ell') + ',' + 'Hello'.startsWith('He') + ',' + 'Hello'.endsWith('lo', 5)", "4,7,true,true,true")]
        [InlineData("'\u0130'.toLowerCase().length + ',' + '\u00DF'.toUpperCase()", "2,SS")]
        [InlineData("'a-b-c'.replaceAll('-', '+') + ',' + 'aaa'.replace('a', '$&$&')", "a+b+c,aaaa")]
        [InlineData("'x'.codePointAt(0) + ',' + '\\uD83D\\uDE00'.codePointAt(0) + ',' + String.fromCodePoint(128512).length + ',' + String.fromCharCode(72, 105)", "120,128512,2,Hi")]
        [InlineData("'abc'.at(-1) + 'abc'.charAt(1) + 'abc'.charCodeAt(5)", "cbNaN")]
        [InlineData("String.raw`a\\n${1 + 1}b`", "a\\n2b")]
        [InlineData("'a'.localeCompare('b') + ',' + 'b'.localeCompare('a') + ',' + 'a'.localeCompare('a')", "-1,1,0")]
        [InlineData("'cafe\\u0301'.normalize('NFC').length", "4")]
        [InlineData("'ab'.concat(1, null) + ',' + 'abc'.search(/c/) + ',' + 'x'.isWellFormed()", "ab1null,2,true")]
        public void Strings(string code, string expected) => Assert.Equal(expected, Str(code));

        [Theory]
        [InlineData("(1.005).toFixed(2) + ',' + (1.45).toFixed(1) + ',' + (0).toFixed(2) + ',' + (-1.5).toFixed(0)", "1.00,1.4,0.00,-2")]
        [InlineData("(123.456).toFixed(10)", "123.4560000000")]
        [InlineData("(1e21).toFixed(2) + ',' + (0.000001).toFixed(7)", "1e+21,0.0000010")]
        [InlineData("(123456).toExponential(2) + ',' + (0.00015).toExponential() + ',' + (5).toExponential(0)", "1.23e+5,1.5e-4,5e+0")]
        [InlineData("(123.456).toPrecision(4) + ',' + (0.000123).toPrecision(2) + ',' + (123456).toPrecision(2) + ',' + (1.5).toPrecision(5)", "123.5,0.00012,1.2e+5,1.5000")]
        [InlineData("(255).toString(16) + ',' + (255).toString(2) + ',' + (-10.5).toString(16) + ',' + (0.5).toString(2)", "ff,11111111,-a.8,0.1")]
        [InlineData("Number('0x1F') + ',' + Number('  12  ') + ',' + Number('1e3') + ',' + Number('') + ',' + Number('12px')", "31,12,1000,0,NaN")]
        [InlineData("Number.parseFloat('3.14abc') + ',' + parseInt('08') + ',' + parseInt('ff', 16) + ',' + parseInt('0x10')", "3.14,8,255,16")]
        [InlineData("Number.isInteger(5.0) + ',' + Number.isSafeInteger(2 ** 53) + ',' + Number.isNaN('x') + ',' + isNaN('x')", "true,false,false,true")]
        [InlineData("Number.EPSILON > 0 && Number.MAX_SAFE_INTEGER === 9007199254740991", "true")]
        [InlineData("(1234.5).toLocaleString() !== ''", "true")]
        [InlineData("1e21 + ',' + 1e-7 + ',' + 123e-20 + ',' + (0.1 + 0.2)", "1e+21,1e-7,1.23e-18,0.30000000000000004")]
        public void Numbers(string code, string expected) => Assert.Equal(expected, Str(code));

        [Fact]
        public void Number_formatting_range_errors()
        {
            Assert.StartsWith("RangeError", Throws("(1).toFixed(101)"));
            Assert.StartsWith("RangeError", Throws("(1).toString(1)"));
            Assert.StartsWith("RangeError", Throws("(1).toPrecision(0)"));
        }
    }
}
