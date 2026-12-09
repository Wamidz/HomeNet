using HomeScript.Runtime;

namespace HomeScript.Tests
{
    public class InterpreterObjectTests : InterpreterTestBase
    {
        [Fact]
        public void Object_literals_with_all_property_forms()
        {
            Assert.Equal("{ '3': 3, a: 1, b: 2, computed: 4, method: 'm', spread: true }",
                Eval("var b = 2, k = 'computed', extra = { spread: true }; var o = { a: 1, b, '3': 3, [k]: 4, method() { return 'm' }, ...extra }; o.method = o.method(); o"));
        }

        [Fact]
        public void Integer_keys_enumerate_first_in_ascending_order()
        {
            Assert.Equal("[ '1', '10', 'b', 'a' ]", Eval("Object.keys({ b: 0, 10: 0, a: 0, 1: 0 })"));
        }

        [Fact]
        public void Getters_and_setters()
        {
            Assert.Equal("[ 10, 'set:5' ]", Eval("var log; var o = { _v: 10, get v() { return this._v }, set v(x) { log = 'set:' + x } }; var r = o.v; o.v = 5; [r, log]"));
        }

        [Fact]
        public void Define_property_read_only_is_ignored_in_sloppy_and_throws_in_strict()
        {
            Assert.Equal("1", Str("var o = {}; Object.defineProperty(o, 'x', { value: 1 }); o.x = 2; o.x"));
            Assert.Equal("TypeError: Cannot assign to read only property 'x' of object", Throws("'use strict'; var o2 = {}; Object.defineProperty(o2, 'x', { value: 1 }); o2.x = 2"));
        }

        [Fact]
        public void Non_enumerable_properties_are_skipped_by_for_in_and_keys()
        {
            Assert.Equal("[ 'a' ]", Eval("var o = { a: 1 }; Object.defineProperty(o, 'hidden', { value: 2, enumerable: false }); Object.keys(o)"));
        }

        [Fact]
        public void For_in_walks_prototype_chain_without_duplicates()
        {
            Assert.Equal("own,shared,", Str("var proto = { shared: 1, own: 'shadowed' }; var o = Object.create(proto); o.own = 1; var s = ''; for (var k in o) s += k + ','; s"));
        }

        [Fact]
        public void Delete_removes_properties()
        {
            Assert.Equal("[ true, false, undefined ]", Eval("var o = { a: 1 }; var r = delete o.a; [r, 'a' in o, o.a]"));
        }

        [Fact]
        public void In_operator_and_hasOwnProperty()
        {
            Assert.Equal("[ true, true, false ]", Eval("var o = { a: 1 }; ['a' in o, 'toString' in o, o.hasOwnProperty('toString')]"));
        }

        [Fact]
        public void Proto_literal_sets_prototype()
        {
            Assert.Equal("42", Str("var base = { answer: 42 }; var o = { __proto__: base }; o.answer"));
        }

        [Fact]
        public void Reading_property_of_null_throws_helpful_type_error()
        {
            Assert.Equal("TypeError: Cannot read properties of undefined (reading 'name')", Throws("var user; user.name"));
            Assert.Equal("TypeError: Cannot set properties of null (setting 'x')", Throws("var n = null; n.x = 1"));
        }

        [Fact]
        public void Valueof_and_tostring_drive_conversions()
        {
            Assert.Equal("[ 43, 'Money(42)' ]", Eval("var m = { valueOf() { return 42 }, toString() { return 'Money(42)' } }; [m + 1, String(m)]"));
        }

        [Fact]
        public void Arrays_holes_length_and_growth()
        {
            Assert.Equal("[ 3, <2 empty items>, 'x' ]", Eval("var a = [3]; a[3] = 'x'; a"));
            Assert.Equal("[ 1, 2 ]", Eval("var b = [1, 2, 3, 4]; b.length = 2; b"));
            Assert.Equal("[ 5, 'five' ]", Eval("var c = []; c[4] = 'five'; [c.length, c[4]]"));
            Assert.Equal("[ true, false ]", Eval("[Array.isArray([]), Array.isArray({ length: 0 })]"));
        }

        [Fact]
        public void Array_push_pop_join()
        {
            Assert.Equal("[ 3, 3, '1-2' ]", Eval("var a = [1]; var n = a.push(2, 3); var last = a.pop(); [n, last, a.join('-')]"));
        }

        [Fact]
        public void Large_sparse_index_does_not_allocate_huge_storage()
        {
            Assert.Equal("1000000001", Str("var a = []; a[1e9] = 1; a.length"));
        }

        [Fact]
        public void Error_objects_have_name_message_and_stack()
        {
            Assert.Equal("[ 'TypeError', 'bad', true, true ]", Eval("var e = new TypeError('bad'); [e.name, e.message, e instanceof Error, typeof e.stack === 'string']"));
            Assert.Equal("Error: msg", Str("String(new Error('msg'))"));
        }

        [Fact]
        public void Object_prototype_toString_reports_class()
        {
            Assert.Equal("[object Array]|[object Null]|[object Function]|[object Error]",
                Str("var ts = Object.prototype.toString; [ts.call([]), ts.call(null), ts.call(ts), ts.call(new Error())].join('|')"));
        }

        [Fact]
        public void Primitive_wrappers()
        {
            Assert.Equal("[ 'object', 'abc', 3, 'string' ]", Eval("var w = new String('abc'); [typeof w, w.valueOf(), w.length, typeof String(5)]"));
        }

        [Fact]
        public void Global_functions_parse_numbers()
        {
            Assert.Equal("[ 31, 8, 3.14, NaN, true, false ]", Eval("[parseInt('0x1F'), parseInt('1000', 2), parseFloat('3.14abc'), parseInt('abc'), isNaN('x'), isFinite(1/0)]"));
        }
    }
}
