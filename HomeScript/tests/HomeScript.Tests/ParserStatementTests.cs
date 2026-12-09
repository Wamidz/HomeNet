using static HomeScript.Tests.TestHelpers;

namespace HomeScript.Tests
{
    public class ParserStatementTests
    {
        [Fact]
        public void Parses_variable_declarations()
        {
            Assert.Equal("(program (var (a 1) (b)) (let (c (+ a 2))) (const (D 3)))", Parse("var a = 1, b; let c = a + 2; const D = 3;"));
        }

        [Fact]
        public void Let_is_an_identifier_when_no_binding_follows()
        {
            Assert.Equal("(program (expr (= let 5)))", Parse("let = 5"));
        }

        [Fact]
        public void Parses_function_declaration_with_defaults_and_rest()
        {
            Assert.Equal("(program (function add (params a (= b 1) ...more) (block (return (+ a b)))))", Parse("function add(a, b = 1, ...more) { return a + b; }"));
        }

        [Fact]
        public void Parses_if_else_chains()
        {
            Assert.Equal("(program (if a (expr b) (if c (block (expr d)) (expr e))))", Parse("if (a) b; else if (c) { d } else e;"));
        }

        [Fact]
        public void Dangling_else_binds_to_nearest_if()
        {
            Assert.Equal("(program (if a (if b (expr x) (expr y))))", Parse("if (a) if (b) x; else y;"));
        }

        [Fact]
        public void Parses_classic_for_loop()
        {
            Assert.Equal("(program (for (let (i 0)) (< i n) (postfix++ i) (block (expr (call f i)))))", Parse("for (let i = 0; i < n; i++) { f(i); }"));
            Assert.Equal("(program (for _ _ _ (break)))", Parse("for (;;) break;"));
        }

        [Fact]
        public void For_init_does_not_swallow_in_but_inner_parens_may()
        {
            Assert.Equal("(program (for (var (x (in a b))) _ _ (empty)))", Parse("for (var x = (a in b);;);"));
        }

        [Fact]
        public void Parses_for_in_and_for_of()
        {
            Assert.Equal("(program (for-in (var (k)) obj (expr k)) (for-of (const (v)) list (expr v)) (for-in (. o p) x (empty)))",
                Parse("for (var k in obj) k; for (const v of list) v; for (o.p in x);"));
        }

        [Fact]
        public void Parses_while_and_do_while()
        {
            Assert.Equal("(program (while (> n 0) (expr (postfix-- n))) (do (block (continue)) x) (expr y))", Parse("while (n > 0) n--; do { continue } while (x) y"));
        }

        [Fact]
        public void Parses_try_catch_finally_and_optional_binding()
        {
            Assert.Equal("(program (try (block (expr (call a))) (catch e (block (throw e))) (finally (block (expr (call b))))))",
                Parse("try { a() } catch (e) { throw e } finally { b() }"));
            Assert.Equal("(program (try (block) (catch _ (block))))", Parse("try {} catch {}"));
        }

        [Fact]
        public void Parses_switch_with_fallthrough_and_default()
        {
            Assert.Equal("(program (switch x (case 1) (case 2 (expr a) (break)) (default (expr b))))",
                Parse("switch (x) { case 1: case 2: a; break; default: b; }"));
        }

        [Fact]
        public void Parses_labels_with_break_and_continue()
        {
            Assert.Equal("(program (label outer (for _ _ _ (block (continue outer) (break outer)))))",
                Parse("outer: for (;;) { continue outer; break outer; }"));
        }

        [Fact]
        public void Return_inside_nested_functions_and_arrows()
        {
            Assert.Equal("(program (function f (params) (block (return (arrow (params) (block (return 1)))))))", Parse("function f() { return () => { return 1 } }"));
        }

        [Fact]
        public void Parses_misc_statements()
        {
            Assert.Equal("(program (empty) (debugger) (with o (expr x)) (block))", Parse(";debugger; with (o) x; {}"));
        }

        // ---------------------------------------------------------------- automatic semicolon insertion

        [Fact]
        public void Asi_inserts_semicolons_at_line_breaks()
        {
            Assert.Equal("(program (var (a 1)) (var (b 2)) (expr (call f)))", Parse("var a = 1\nvar b = 2\nf()"));
        }

        [Fact]
        public void Asi_before_close_brace_and_at_end()
        {
            Assert.Equal("(program (function f (params) (block (return 1))) (expr x))", Parse("function f() { return 1 } x"));
        }

        [Fact]
        public void Asi_return_followed_by_newline_returns_undefined()
        {
            Assert.Equal("(program (function f (params) (block (return) (expr 42))))", Parse("function f() {\n  return\n  42\n}"));
        }

        [Fact]
        public void Asi_postfix_increment_cannot_follow_newline()
        {
            Assert.Equal("(program (expr a) (expr (prefix++ b)))", Parse("a\n++b"));
        }

        [Fact]
        public void No_asi_when_next_line_continues_the_expression()
        {
            // The classic trap: a call on the next line continues the previous expression
            Assert.Equal("(program (var (a (call b (+ 1 2)))))", Parse("var a = b\n(1 + 2)"));
        }

        [Fact]
        public void Do_while_does_not_need_a_semicolon()
        {
            Assert.Equal("(program (do (expr x) y) (expr z))", Parse("do x; while (y) z"));
        }

        // ---------------------------------------------------------------- spans

        [Fact]
        public void Nodes_carry_source_spans()
        {
            var result = HomeScript.Syntax.Parser.Parse("let total = price * qty;");
            var decl = (HomeScript.Syntax.VariableDeclaration)result.Program.Body[0];
            var init = (HomeScript.Syntax.BinaryExpression)decl.Declarations[0].Init!;
            Assert.Equal("let total = price * qty;", result.Source.GetText(decl.Span));
            Assert.Equal("price * qty", result.Source.GetText(init.Span));
            Assert.Equal("qty", result.Source.GetText(init.Right.Span));
        }

        [Fact]
        public void Parses_a_realistic_page_script()
        {
            const string script = @"
(function () {
  'use strict';
  var items = document.querySelectorAll('.item');
  for (var i = 0; i < items.length; i++) {
    items[i].addEventListener('click', function (e) {
      e.preventDefault();
      var el = e.target, count = +el.dataset.count || 0;
      el.textContent = `Clicked ${++count} time${count === 1 ? '' : 's'}`;
      el.dataset.count = count;
    });
  }
  window.setTimeout(() => console.log('ready', { n: items.length }), 0);
})();";
            HomeScript.Syntax.ParseResult result = HomeScript.Syntax.Parser.Parse(script);
            Assert.Empty(result.Diagnostics);
            Assert.Single(result.Program.Body);
        }
    }
}
