using HomeScript.Runtime;

namespace HomeScript.Tests
{
    public class InterpreterControlFlowTests : InterpreterTestBase
    {
        [Fact]
        public void Loops_with_break_and_continue()
        {
            Assert.Equal("1,3,5,", Str("var s = ''; for (var i = 0; i < 10; i++) { if (i % 2 == 0) continue; if (i > 5) break; s += i + ','; } s"));
            Assert.Equal("3", Str("var n = 0; while (true) { if (++n == 3) break } n"));
            Assert.Equal("1", Str("var m = 0; do { m++ } while (false); m"));
        }

        [Fact]
        public void Labeled_break_and_continue_reach_outer_loops()
        {
            Assert.Equal("00,10,20,", Str("var s = ''; outer: for (var i = 0; i < 3; i++) { for (var j = 0; j < 3; j++) { if (j == 1) continue outer; s += '' + i + j + ','; } } s"));
            Assert.Equal("found", Str("var r = 'none'; search: for (var a of [1, 2]) { for (var b of [3, 4]) { if (a * b == 6) { r = 'found'; break search; } } } r"));
            Assert.Equal("1", Str("var x = 0; block: { x = 1; break block; x = 2; } x"));
        }

        [Fact]
        public void Switch_falls_through_until_break()
        {
            Assert.Equal("bc", Str("var s = ''; switch (2) { case 1: s += 'a'; case 2: s += 'b'; case 3: s += 'c'; break; case 4: s += 'd'; } s"));
            Assert.Equal("default", Str("var t = ''; switch ('x') { case 'y': t = 'y'; break; default: t = 'default'; } t"));
            Assert.Equal("strict", Str("var u; switch ('1') { case 1: u = 'loose'; break; case '1': u = 'strict'; } u"));
        }

        [Fact]
        public void For_of_iterates_arrays_and_strings()
        {
            Assert.Equal("a1b234", Str("var s = ''; for (const ch of 'ab') s += ch + (s.length / 2 + 1); for (let n of [3, 4]) s += n; s"));
        }

        [Fact]
        public void For_of_on_non_iterable_throws()
        {
            Assert.Equal("TypeError: obj is not iterable", Throws("var obj = {}; for (var x of obj) {}"));
        }

        [Fact]
        public void Try_catch_finally_order()
        {
            Assert.Equal("try,catch:oops,finally", Str("var log = []; try { log.push('try'); throw 'oops' } catch (e) { log.push('catch:' + e) } finally { log.push('finally') } log.join()"));
        }

        [Fact]
        public void Finally_runs_on_return_and_can_override_it()
        {
            Assert.Equal("[ 'from try', true ]", Eval("var ran = false; function f() { try { return 'from try' } finally { ran = true } } [f(), ran]"));
            Assert.Equal("from finally", Str("function g() { try { return 'from try' } finally { return 'from finally' } } g()"));
        }

        [Fact]
        public void Errors_propagate_through_finally_without_catch()
        {
            Assert.Equal("[ 'inner', true ]", Eval("var cleaned = false, msg; try { try { throw new Error('inner') } finally { cleaned = true } } catch (e) { msg = e.message } [msg, cleaned]"));
        }

        [Fact]
        public void Any_value_can_be_thrown()
        {
            Assert.Equal("{ code: 42 }", Eval("var got; try { throw { code: 42 } } catch (e) { got = e } got"));
        }

        [Fact]
        public void Runtime_errors_are_catchable_js_errors()
        {
            Assert.Equal("[ 'ReferenceError', 'TypeError', 'RangeError' ]", Eval(
                "var names = []; try { missing } catch (e) { names.push(e.name) } try { null.x } catch (e) { names.push(e.name) } " +
                "try { new Array(-1) } catch (e) { names.push(e.name) } names"));
        }

        [Fact]
        public void Optional_catch_binding()
        {
            Assert.Equal("caught", Str("var r; try { throw 1 } catch { r = 'caught' } r"));
        }
    }
}
