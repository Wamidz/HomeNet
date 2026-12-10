using HomeScript.Runtime;

namespace HomeScript.Tests
{
    public class EngineHostTests : InterpreterTestBase
    {
        [Fact]
        public void Console_output_goes_to_host_handler()
        {
            Engine.Evaluate("console.log('hello', 42, { a: [1, 'x'] }, null); console.error('%s is %d years', 'Bo', 7.9)");
            Assert.Equal(new[] { "hello 42 { a: [ 1, 'x' ] } null", "Bo is 7.9 years" }, Log);
        }

        [Fact]
        public void Host_functions_can_be_called_from_script()
        {
            Engine.SetGlobal("hostAdd", Engine.CreateFunction("hostAdd", (thisValue, args) => args[0].AsNumber + args[1].AsNumber, 2));
            Assert.Equal("5", Str("hostAdd(2, 3)"));
        }

        [Fact]
        public void Host_can_call_script_functions()
        {
            Engine.Evaluate("function greet(name) { return 'Hi ' + name }");
            JsValue result = Engine.Call(Engine.GetGlobal("greet"), JsValue.Undefined, "Lee");
            Assert.Equal("Hi Lee", result.AsString);
        }

        [Fact]
        public void Host_callbacks_reenter_script()
        {
            Engine.SetGlobal("callTwice", Engine.CreateFunction("callTwice", (t, args) =>
            {
                JsFunction fn = args[0].AsFunction!;
                return fn.Call(JsValue.Undefined, new JsValue[] { 1 }).AsNumber + fn.Call(JsValue.Undefined, new JsValue[] { 2 }).AsNumber;
            }));
            Assert.Equal("30", Str("callTwice(x => x * 10)"));
        }

        [Fact]
        public void Uncaught_error_carries_js_stack()
        {
            JavaScriptException ex = Assert.Throws<JavaScriptException>(() => Engine.Evaluate("function inner() { throw new Error('deep') }\nfunction outer() { inner() }\nouter()", "app.js"));
            Assert.Equal("Error: deep", ex.Message);
            Assert.Equal("Uncaught Error: deep\n    at inner (app.js:1:26)\n    at outer (app.js:2:20)\n    at app.js:3:1", JsEngine.FormatUncaught(ex));
        }

        [Fact]
        public void Syntax_errors_raise_script_syntax_exception()
        {
            ScriptSyntaxException ex = Assert.Throws<ScriptSyntaxException>(() => Engine.Evaluate("var = 1", "bad.js"));
            Assert.Contains("bad.js(1,5)", ex.Message);
            Assert.NotEmpty(ex.Diagnostics);
        }

        [Fact]
        public void Step_limit_stops_infinite_loops()
        {
            Engine.Limits = new ExecutionLimits { MaxSteps = 50_000 };
            ExecutionLimitException ex = Assert.Throws<ExecutionLimitException>(() => Engine.Evaluate("while (true) {}"));
            Assert.Equal(LimitKind.Steps, ex.Kind);
        }

        [Fact]
        public void Timeout_stops_long_scripts_and_skips_finally()
        {
            Engine.Limits = new ExecutionLimits { Timeout = TimeSpan.FromMilliseconds(100) };
            ExecutionLimitException ex = Assert.Throws<ExecutionLimitException>(() => Engine.Evaluate("var ranFinally = false; try { for (;;) {} } catch (e) {} finally { ranFinally = true }"));
            Assert.Equal(LimitKind.Timeout, ex.Kind);
            Engine.Limits = new ExecutionLimits();
            Assert.Equal("false", Str("ranFinally"));
        }

        [Fact]
        public void Cancellation_token_stops_script_from_another_thread()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            Engine.Limits = new ExecutionLimits { CancellationToken = cts.Token };
            ExecutionLimitException ex = Assert.Throws<ExecutionLimitException>(() => Engine.Evaluate("for (;;) {}"));
            Assert.Equal(LimitKind.Cancelled, ex.Kind);
        }

        [Fact]
        public void Limits_reset_for_each_host_entry()
        {
            Engine.Limits = new ExecutionLimits { MaxSteps = 20_000 };
            for (int i = 0; i < 5; i++) Engine.Evaluate("for (var i = 0; i < 1000; i++) {}");
        }

        [Fact]
        public void Script_state_persists_between_evaluations()
        {
            Engine.Evaluate("var total = 1; let lexical = 2; function bump() { total++ }");
            Engine.Evaluate("bump(); bump();");
            Assert.Equal("5", Str("total + lexical"));
        }

        [Fact]
        public void Inspect_handles_cycles_and_nesting()
        {
            Assert.Equal("{ self: [Circular], list: [ 1, { deep: [Object] } ] }",
                Eval("var o = { list: [1, { deep: { deeper: { deepest: 1 } } }] }; var r = { self: null, list: o.list }; r.self = r; r"));
        }

        [Fact]
        public void Runs_a_small_program_end_to_end()
        {
            Engine.Evaluate(@"
                function Stack() { this.items = []; }
                Stack.prototype.push = function (x) { this.items.push(x); return this; };
                Stack.prototype.pop = function () { return this.items.pop(); };
                Object.defineProperty(Stack.prototype, 'size', { get: function () { return this.items.length; } });

                var s = new Stack().push(1).push(2).push(3);
                var out = [];
                while (s.size > 0) out.push(s.pop());
                console.log(out.join(' '), 'empty:', s.size === 0);
            ");
            Assert.Equal(new[] { "3 2 1 empty: true" }, Log);
        }

        [Fact]
        public void Time_spent_in_excluded_host_work_does_not_count_against_the_timeout()
        {
            var engine = new JsEngine(new ExecutionLimits { Timeout = TimeSpan.FromMilliseconds(200) });
            engine.SetGlobal("hostWait", engine.CreateFunction("hostWait", (t, a) =>
                engine.ExcludeFromTimeLimit(() => { Thread.Sleep(400); return JsValue.Undefined; })));
            Assert.Equal("done", engine.ToDisplayString(engine.Evaluate("hostWait(); 'done'")));
            Assert.Throws<ExecutionLimitException>(() => engine.Evaluate("var t = Date.now(); while (Date.now() - t < 400) {}"));
        }
    }
}
