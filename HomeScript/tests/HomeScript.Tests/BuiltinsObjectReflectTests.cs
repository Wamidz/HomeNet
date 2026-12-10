using HomeScript.Runtime;

namespace HomeScript.Tests
{
    public class BuiltinsObjectReflectTests : InterpreterTestBase
    {
        [Theory]
        [InlineData("Object.entries({ a: 1, b: 2 }).join(';') + '|' + Object.values({ a: 1, b: 2 }).join()", "a,1;b,2|1,2")]
        [InlineData("Object.fromEntries([['a', 1], ['b', 2]]).b + ',' + Object.fromEntries(new Map([['x', 9]])).x", "2,9")]
        [InlineData("var t = Object.assign({ a: 1 }, null, { b: 2 }, 'xy'); JSON.stringify(t)", "{\"0\":\"x\",\"1\":\"y\",\"a\":1,\"b\":2}")]
        [InlineData("var o = Object.freeze({ a: 1, n: { b: 1 } }); o.a = 2; o.n.b = 2; delete o.a; [o.a, o.n.b, Object.isFrozen(o), Object.isFrozen(o.n)].join()", "1,2,true,false")]
        [InlineData("var o = Object.seal({ a: 1 }); o.a = 2; o.b = 3; delete o.a; [o.a, o.b, Object.isSealed(o), Object.isExtensible(o)].join()", "2,,true,false")]
        [InlineData("var p = { greet() { return 'hi' } }; var o = Object.create(p, { x: { value: 1, enumerable: true } }); o.greet() + o.x + (Object.getPrototypeOf(o) === p)", "hi1true")]
        [InlineData("Object.getPrototypeOf(Object.create(null)) === null", "true")]
        [InlineData("var d = Object.getOwnPropertyDescriptor({ get x() { return 1 } }, 'x'); [typeof d.get, d.set, d.enumerable, d.configurable].join()", "function,,true,true")]
        [InlineData("Object.keys(Object.getOwnPropertyDescriptors({ a: 1, b: 2 })).join()", "a,b")]
        [InlineData("Object.getOwnPropertyNames([1, 2]).join()", "0,1,length")]
        [InlineData("Object.is(NaN, NaN) + ',' + Object.is(0, -0) + ',' + Object.hasOwn({ a: 1 }, 'a')", "true,false,true")]
        [InlineData("var o = {}; o.__proto__ = { z: 1 }; o.z + ',' + ({ __proto__: null }).toString", "1,undefined")]
        [InlineData("var o = {}; o.__defineGetter__('g', () => 5); o.g + ',' + typeof o.__lookupGetter__('g')", "5,function")]
        [InlineData("Object.setPrototypeOf({}, Array.prototype) instanceof Array", "true")]
        [InlineData("({}).toString() + Object.prototype.toString.call(null) + Object.prototype.toString.call([]) + Object.prototype.toString.call(function() {})", "[object Object][object Null][object Array][object Function]")]
        [InlineData("var o = { a: 1 }; Object.defineProperties(o, { b: { get() { return this.a + 1 } } }); o.b + ',' + Object.keys(o).join()", "2,a")]
        [InlineData("Object.entries('ab').join(';')", "0,a;1,b")]
        [InlineData("function F() {} Object.defineProperty(F, 'prototype', { writable: false }); Object.defineProperty(F, 'prototype', { writable: false }); Object.getOwnPropertyDescriptor(F, 'prototype').writable", "false")]
        public void Object_statics(string code, string expected) => Assert.Equal(expected, Str(code));

        [Fact]
        public void Object_static_errors()
        {
            Assert.StartsWith("TypeError", Throws("Object.defineProperty(1, 'x', {})"));
            Assert.StartsWith("TypeError", Throws("Object.create(5)"));
            Assert.StartsWith("TypeError", Throws("var o = Object.preventExtensions({}); Object.defineProperty(o, 'x', { value: 1 })"));
            Assert.StartsWith("TypeError", Throws("'use strict'; var o = Object.freeze([1]); o.push(2)"));
        }

        [Theory]
        [InlineData("Reflect.ownKeys({ b: 1, [Symbol.iterator]: 0, 1: 0 }).length + ',' + Reflect.ownKeys({ b: 1, 1: 0 }).join()", "3,1,b")]
        [InlineData("Reflect.has({ a: 1 }, 'a') + ',' + Reflect.has([], 'length') + ',' + Reflect.has({}, 'toString')", "true,true,true")]
        [InlineData("var o = { get x() { return this.y } }; Reflect.get(o, 'x', { y: 'recv' })", "recv")]
        [InlineData("var o = Object.freeze({}); Reflect.set(o, 'a', 1) + ',' + Reflect.defineProperty(o, 'a', { value: 1 }) + ',' + Reflect.deleteProperty({ a: 1 }, 'a')", "false,false,true")]
        [InlineData("Reflect.apply(Math.max, null, [1, 3, 2]) + ',' + Reflect.construct(Date, [0]).getTime()", "3,0")]
        [InlineData("function A() { this.t = 'A-ran' } function B() {} B.prototype = Object.create(A.prototype); Reflect.construct(A, [], B).t + ',' + (Reflect.construct(A, [], B) instanceof B)", "A-ran,true")]
        [InlineData("Reflect.getPrototypeOf([]) === Array.prototype && Reflect.isExtensible({}) && !Reflect.isExtensible(Object.preventExtensions({}))", "true")]
        public void Reflect_methods(string code, string expected) => Assert.Equal(expected, Str(code));

        [Theory]
        [InlineData("var e = new Error('m', { cause: 'c' }); e.cause + ',' + e.message + ',' + (e instanceof Error)", "c,m,true")]
        [InlineData("var e = new AggregateError([1, 2], 'agg'); e.errors.length + ',' + e.name + ',' + e.message", "2,AggregateError,agg")]
        [InlineData("var o = {}; Error.captureStackTrace(o); typeof o.stack", "string")]
        [InlineData("function MyErr() {} MyErr.prototype = Object.create(TypeError.prototype); var e = Reflect.construct(TypeError, ['x'], MyErr); e.name = 'MyErr'; (e instanceof TypeError) + ',' + String(e)", "true,MyErr: x")]
        [InlineData("typeof globalThis + ',' + (globalThis.Array === Array)", "object,true")]
        public void Errors_and_globals(string code, string expected) => Assert.Equal(expected, Str(code));
    }
}
