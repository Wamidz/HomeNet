using HomeScript.Runtime;

namespace HomeScript.Tests
{
    public class BuiltinsAsyncCollectionTests : InterpreterTestBase
    {
        private string Logged(string code)
        {
            Engine.Evaluate(code);
            return string.Join(" ", Log);
        }

        [Fact]
        public void Promise_jobs_run_after_synchronous_code_in_order()
        {
            Assert.Equal("sync1 sync2 micro1 micro2 then-chain",
                Logged(@"
                    Promise.resolve().then(() => console.log('micro1')).then(() => console.log('then-chain'));
                    Promise.resolve().then(() => console.log('micro2'));
                    console.log('sync1'); console.log('sync2');"));
        }

        [Fact]
        public void Promise_combinators()
        {
            Assert.Equal("all:1,2,3 settled:fulfilled,rejected race:fast any:ok agg:AggregateError,2",
                Logged(@"
                    var out = [];
                    Promise.all([1, Promise.resolve(2), new Promise(r => r(3))]).then(v => out.push('all:' + v.join()))
                      .then(() => Promise.allSettled([Promise.resolve(1), Promise.reject(2)]))
                      .then(v => out.push('settled:' + v.map(x => x.status).join()))
                      .then(() => Promise.race([new Promise(() => {}), Promise.resolve('fast')]))
                      .then(v => out.push('race:' + v))
                      .then(() => Promise.any([Promise.reject(1), Promise.resolve('ok')]))
                      .then(v => out.push('any:' + v))
                      .then(() => Promise.any([Promise.reject(1), Promise.reject(2)]))
                      .catch(e => out.push('agg:' + e.name + ',' + e.errors.length))
                      .finally(() => console.log(out.join(' ')));"));
        }

        [Fact]
        public void Promise_resolution_adopts_thenables_and_errors_reject()
        {
            Assert.Equal("thenable:42 caught:bad finally-passthrough:7",
                Logged(@"
                    var out = [];
                    Promise.resolve({ then(r) { r(42) } }).then(v => out.push('thenable:' + v))
                      .then(() => new Promise(() => { throw new Error('bad') }))
                      .catch(e => out.push('caught:' + e.message))
                      .then(() => Promise.resolve(7).finally(() => 99))
                      .then(v => { out.push('finally-passthrough:' + v); console.log(out.join(' ')) });"));
        }

        [Fact]
        public void Unhandled_rejection_is_reported_and_handled_one_is_not()
        {
            string logged = Logged("Promise.reject(new Error('lost')); Promise.reject(1).catch(() => {});");
            Assert.StartsWith("Uncaught (in promise) Error: lost", logged);
            Assert.Single(Log);
        }

        [Fact]
        public void Promise_with_resolvers_and_type_checks()
        {
            Assert.Equal("done", Logged("var w = Promise.withResolvers(); w.promise.then(v => console.log(v)); w.resolve('done');"));
            Assert.StartsWith("TypeError", Throws("Promise()"));
            Assert.StartsWith("TypeError", Throws("new Promise(1)"));
        }

        [Theory]
        [InlineData("var m = new Map([[1, 'a'], ['1', 'b']]); m.set(NaN, 'n'); [m.get(1), m.get('1'), m.get(NaN), m.size].join()", "a,b,n,3")]
        [InlineData("var k = {}; var m = new Map(); m.set(k, 1).set('x', 2); m.delete(k); [m.has(k), m.size, [...m.keys()].join()].join()", "false,1,x")]
        [InlineData("var m = new Map([['a', 1], ['b', 2]]); var r = []; m.forEach((v, k) => r.push(k + v)); r.join() + '|' + [...m].join(';')", "a1,b2|a,1;b,2")]
        [InlineData("var m = new Map([[1, 1], [2, 2], [3, 3]]); var r = []; for (var e of m) { var k = e[0]; r.push(k); if (k === 1) { m.delete(2); m.set(4, 4) } } r.join()", "1,3,4")]
        [InlineData("var m = new Map(); m.set(-0, 'z'); Object.is([...m.keys()][0], 0) + ',' + m.get(0)", "true,z")]
        [InlineData("var s = new Set('hello'); [s.size, s.has('l'), [...s].join('')].join()", "4,true,helo")]
        [InlineData("var s = new Set([1, 2, 3]); s.delete(2); s.add(4); [...s.values()].join() + '|' + [...s.entries()][0].join()", "1,3,4|1,1")]
        [InlineData("[...new Set([1, 2, 3]).union(new Set([3, 4]))].join() + '|' + [...new Set([1, 2, 3]).intersection(new Set([2, 3, 9]))].join() + '|' + new Set([1]).isSubsetOf(new Set([1, 2]))", "1,2,3,4|2,3|true")]
        [InlineData("Map.groupBy([1, 2, 3], x => x % 2).get(1).join()", "1,3")]
        [InlineData("var wm = new WeakMap(); var k = {}; wm.set(k, 'v'); [wm.get(k), wm.has({}), wm.delete(k), wm.has(k)].join()", "v,false,true,false")]
        [InlineData("var ws = new WeakSet(); var k = {}; ws.add(k); ws.has(k) + ',' + ws.has({})", "true,false")]
        [InlineData("var o = {}; new WeakRef(o).deref() === o", "true")]
        [InlineData("Object.prototype.toString.call(new Map()) + Object.prototype.toString.call(new Set())", "[object Map][object Set]")]
        public void Collections(string code, string expected) => Assert.Equal(expected, Str(code));

        [Fact]
        public void Collection_errors()
        {
            Assert.StartsWith("TypeError", Throws("new WeakMap().set(1, 1)"));
            Assert.StartsWith("TypeError", Throws("Map()"));
            Assert.StartsWith("TypeError", Throws("Map.prototype.get.call({}, 1)"));
        }

        [Theory]
        [InlineData("var a = new Uint8Array([1, 2, 300, -1]); a.join()", "1,2,44,255")]
        [InlineData("new Uint8ClampedArray([300, -5, 1.5, 2.5]).join()", "255,0,2,2")]
        [InlineData("new Int16Array([40000]).join() + ',' + new Float32Array([0.1])[0].toFixed(8)", "-25536,0.10000000")]
        [InlineData("var b = new ArrayBuffer(8); var u = new Uint32Array(b); u[0] = 0x01020304; var v = new Uint8Array(b); v[0] + ',' + v[3] + ',' + b.byteLength", "4,1,8")]
        [InlineData("var a = new Int32Array(4); a[10] = 5; a.foo = 1; [a.length, a[10], a.foo, Object.keys(a).length].join()", "4,,1,5")]
        [InlineData("var a = Float64Array.from([3, 1, 2]); a.sort(); a.join() + '|' + a.map(x => x * 2).join() + '|' + a.filter(x => x > 1).constructor.name", "1,2,3|2,4,6|Float64Array")]
        [InlineData("var a = new Uint8Array([1, 2, 3, 4]); var s = a.subarray(1, 3); s[0] = 9; a.join() + '|' + a.slice(2).join()", "1,9,3,4|3,4")]
        [InlineData("var a = new Uint8Array(4); a.set([7, 8], 1); a.join()", "0,7,8,0")]
        [InlineData("var d = new DataView(new ArrayBuffer(4)); d.setUint16(0, 0x1234); d.getUint8(0) + ',' + d.getUint16(0, true) + ',' + d.getInt16(0)", "18,13330,4660")]
        [InlineData("var d = new DataView(new ArrayBuffer(8)); d.setFloat64(0, Math.PI, true); d.getFloat64(0, true) === Math.PI", "true")]
        [InlineData("[...new Uint8Array([5, 6])].join() + ',' + ArrayBuffer.isView(new Uint8Array(1)) + ',' + new ArrayBuffer(4).slice(1).byteLength", "5,6,true,3")]
        [InlineData("Object.prototype.toString.call(new Uint8Array(0)) + ',' + new Uint16Array(2).BYTES_PER_ELEMENT", "[object Uint8Array],2")]
        public void Typed_arrays(string code, string expected) => Assert.Equal(expected, Str(code));

        [Fact]
        public void Typed_array_range_errors()
        {
            Assert.StartsWith("RangeError", Throws("new Uint32Array(new ArrayBuffer(3))"));
            Assert.StartsWith("RangeError", Throws("new DataView(new ArrayBuffer(2)).getUint32(0)"));
            Assert.StartsWith("TypeError", Throws("Uint8Array(2)"));
        }
    }
}
