using HomeScript.Runtime;

namespace HomeScript.Tests
{
    public abstract class InterpreterTestBase
    {
        protected readonly JsEngine Engine = new JsEngine(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(10) });
        protected readonly List<string> Log = new List<string>();

        protected InterpreterTestBase()
        {
            Engine.ConsoleOutput = (level, text) => Log.Add(text);
        }

        // Runs code and returns the completion value inspected the way the REPL shows it ('str', [ 1, 2 ], ...).
        protected string Eval(string code) => Engine.Inspect(Engine.Evaluate(code));

        // Runs code and returns the completion value converted with JS String().
        protected string Str(string code) => Engine.ToDisplayString(Engine.Evaluate(code));

        // Runs code that must throw and returns "Name: message" of the uncaught error.
        protected string Throws(string code)
        {
            JavaScriptException ex = Assert.Throws<JavaScriptException>(() => Engine.Evaluate(code));
            return ex.Message;
        }
    }
}
