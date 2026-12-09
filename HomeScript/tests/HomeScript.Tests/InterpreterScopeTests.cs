using HomeScript.Runtime;

namespace HomeScript.Tests
{
    public class InterpreterScopeTests : InterpreterTestBase
    {
        [Fact]
        public void Var_and_function_declarations_are_hoisted()
        {
            Assert.Equal("[ undefined, 'hoisted' ]", Eval("var r = [v, f()]; var v = 1; function f() { return 'hoisted' } r"));
        }

        [Fact]
        public void Let_has_a_temporal_dead_zone()
        {
            Assert.Equal("ReferenceError: Cannot access 'x' before initialization", Throws("{ x; let x = 1; }"));
        }

        [Fact]
        public void Const_cannot_be_reassigned()
        {
            Assert.Equal("TypeError: Assignment to constant variable.", Throws("const c = 1; c = 2;"));
        }

        [Fact]
        public void Block_scoping_shadows_outer_bindings()
        {
            Assert.Equal("[ 2, 1 ]", Eval("let x = 1; var inner; { let x = 2; inner = x; } [inner, x]"));
        }

        [Fact]
        public void Let_in_for_loop_creates_a_binding_per_iteration()
        {
            Assert.Equal("[ 0, 1, 2 ]", Eval("var fs = []; for (let i = 0; i < 3; i++) fs.push(() => i); [fs[0](), fs[1](), fs[2]()]"));
            Assert.Equal("[ 3, 3, 3 ]", Eval("var gs = []; for (var j = 0; j < 3; j++) gs.push(() => j); [gs[0](), gs[1](), gs[2]()]"));
        }

        [Fact]
        public void Closures_keep_their_own_state()
        {
            Assert.Equal("[ 1, 2, 1 ]", Eval("function counter() { var n = 0; return () => ++n } var a = counter(), b = counter(); [a(), a(), b()]"));
        }

        [Fact]
        public void Undeclared_name_throws_reference_error()
        {
            Assert.Equal("ReferenceError: nope is not defined", Throws("nope + 1"));
        }

        [Fact]
        public void Sloppy_assignment_to_undeclared_creates_global_but_strict_throws()
        {
            Assert.Equal("5", Str("(function () { implicitGlobal = 5 })(); implicitGlobal"));
            Assert.Equal("ReferenceError: strictUndeclared is not defined", Throws("'use strict'; strictUndeclared = 1"));
        }

        [Fact]
        public void Global_var_becomes_property_of_global_object()
        {
            Assert.Equal("[ 7, 7, 8 ]", Eval("var gv = 7; globalThis.other = 8; [gv, globalThis.gv, other]"));
        }

        [Fact]
        public void Let_redeclaration_across_scripts_is_an_error()
        {
            Engine.Evaluate("let once = 1;");
            Assert.Equal("SyntaxError: Identifier 'once' has already been declared", Throws("let once = 2;"));
        }

        [Fact]
        public void Named_function_expression_sees_its_own_name()
        {
            Assert.Equal("120", Str("var fact = function f(n) { return n <= 1 ? 1 : n * f(n - 1) }; fact(5)"));
            Assert.Equal("undefined", Str("typeof f"));
        }

        [Fact]
        public void Block_function_declarations_are_visible_after_the_block_in_sloppy_code()
        {
            Assert.Equal("inner", Str("{ function blockFn() { return 'inner' } } blockFn()"));
        }

        [Fact]
        public void With_statement_resolves_names_on_the_object()
        {
            Assert.Equal("3", Str("var o = { a: 1, b: 2 }; with (o) { a + b }"));
        }

        [Fact]
        public void Catch_parameter_is_scoped_to_the_catch_block()
        {
            Assert.Equal("[ 'boom', 'outer' ]", Eval("var e = 'outer', got; try { throw 'boom' } catch (e) { got = e } [got, e]"));
        }
    }
}
