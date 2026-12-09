using HomeScript.Runtime;

namespace HomeScript.Tests
{
    public class InterpreterFunctionTests : InterpreterTestBase
    {
        [Fact]
        public void Default_and_rest_parameters()
        {
            Assert.Equal("[ 11, 6, 2 ]", Eval("function f(a, b = a + 10, ...rest) { return [b, a + rest.length, rest.length] } [f(1)[0], f(4, 0, 'x', 'y')[1], f(4, 0, 'x', 'y')[2]]"));
        }

        [Fact]
        public void Arguments_object()
        {
            Assert.Equal("[ 3, 'b', '[object Arguments]' ]", Eval("function f() { return [arguments.length, arguments[1], Object.prototype.toString.call(arguments)] } f('a', 'b', 'c')"));
        }

        [Fact]
        public void Arrow_functions_use_lexical_this_and_arguments()
        {
            Assert.Equal("[ 'obj', 2 ]", Eval("var o = { name: 'obj', run: function () { return [(() => this.name)(), (() => arguments.length)()] } }; o.run(1, 2)"));
        }

        [Fact]
        public void This_depends_on_how_a_function_is_called()
        {
            Assert.Equal("[ true, 'm', undefined, 'bound' ]", Eval(
                "function sloppy() { return this === globalThis } " +
                "function strict() { 'use strict'; return this } " +
                "var o = { n: 'm', get: function () { return this.n } }; " +
                "[sloppy(), o.get(), strict(), o.get.call({ n: 'bound' })]"));
        }

        [Fact]
        public void Call_apply_and_bind()
        {
            Assert.Equal("[ 6, 6, 6, 'bound sum', 1 ]", Eval(
                "function sum(a, b, c) { return a + b + c } var b = sum.bind(null, 1); " +
                "[sum.call(null, 1, 2, 3), sum.apply(null, [1, 2, 3]), b(2, 3), b.name, b.length - 1]"));
        }

        [Fact]
        public void Constructors_prototypes_and_instanceof()
        {
            Assert.Equal("[ 'Rex says woof', true, true, false, true ]", Eval(
                "function Animal(name) { this.name = name } Animal.prototype.speak = function () { return this.name + ' says ' + this.sound() }; " +
                "function Dog(name) { Animal.call(this, name) } Dog.prototype = Object.create(Animal.prototype); Dog.prototype.constructor = Dog; " +
                "Dog.prototype.sound = function () { return 'woof' }; var d = new Dog('Rex'); " +
                "[d.speak(), d instanceof Dog, d instanceof Animal, Animal.prototype.hasOwnProperty('sound'), d.constructor === Dog]"));
        }

        [Fact]
        public void Constructor_returning_object_overrides_this()
        {
            Assert.Equal("1", Str("function F() { this.a = 2; return { a: 1 } } new F().a"));
            Assert.Equal("2", Str("function G() { this.a = 2; return 5 } new G().a"));
        }

        [Fact]
        public void Arrows_and_methods_are_not_constructors()
        {
            Assert.Equal("TypeError: A is not a constructor", Throws("var A = () => {}; new A()"));
            Assert.Equal("TypeError: o.m is not a constructor", Throws("var o = { m() {} }; new o.m()"));
        }

        [Fact]
        public void Calling_a_non_function_names_the_expression()
        {
            Assert.Equal("TypeError: obj.missing is not a function", Throws("var obj = {}; obj.missing()"));
        }

        [Fact]
        public void Functions_have_name_and_length()
        {
            Assert.Equal("[ 'f', 2, 'g', 'anon', 0 ]", Eval("function f(a, b) {} var g = function () {}; var o = { anon: () => {} }; [f.name, f.length, g.name, o.anon.name, (function (...r) {}).length]"));
        }

        [Fact]
        public void Function_constructor_compiles_in_global_scope()
        {
            Assert.Equal("42", Str("var k = 40; new Function('a', 'return a + k')(2)"));
        }

        [Fact]
        public void Function_toString_returns_source()
        {
            Assert.Equal("function add(a, b) { return a + b }", Str("function add(a, b) { return a + b } add.toString()"));
        }

        [Fact]
        public void Deep_recursion_throws_catchable_range_error()
        {
            Assert.Equal("RangeError", Str("function r() { return r() } var name; try { r() } catch (e) { name = e.name } name"));
            // The engine still works afterwards
            Assert.Equal("ok", Str("'ok'"));
        }

        [Fact]
        public void Spread_in_calls_and_arrays()
        {
            Assert.Equal("[ 0, 1, 2, 3, 'a', 'b' ]", Eval("function f(...a) { return a } var xs = [1, 2]; [0, ...xs, ...f(3), ...'ab']"));
        }
    }
}
