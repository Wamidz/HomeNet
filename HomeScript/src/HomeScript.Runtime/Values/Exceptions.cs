using HomeScript.Diagnostics;

namespace HomeScript.Runtime
{
    // A JavaScript "throw" travelling through C#. Scripts can catch it; if nothing does, the host sees it.
    public sealed class JavaScriptException : Exception
    {
        public JsValue Value { get; }

        public JavaScriptException(JsValue value) : base(Describe(value))
        {
            Value = value;
        }

        // "TypeError: x is not a function" for error objects, the value itself otherwise.
        private static string Describe(JsValue value)
        {
            if (value.IsObject)
            {
                JsObject o = value.AsObject;
                if (o.ClassName == "Error")
                {
                    JsValue name = o.Get("name");
                    JsValue message = o.Get("message");
                    string n = name.IsString ? name.AsString : "Error";
                    string m = message.IsString ? message.AsString : string.Empty;
                    return m.Length == 0 ? n : n + ": " + m;
                }
                return o.ToString();
            }
            return value.IsString ? value.AsString : value.ToString();
        }

        // The JS stack string ("TypeError: ...\n    at f (app.js:3:5)") when the value is an error object.
        public string? JsStack
        {
            get
            {
                if (!Value.IsObject) return null;
                PropertyDescriptor? desc = Value.AsObject.GetOwnProperty("stack");
                return desc != null && !desc.IsAccessor && desc.Value.IsString ? desc.Value.AsString : null;
            }
        }
    }

    // Thrown from value-level code that has no realm at hand (type conversions, array length checks). The
    // interpreter turns it into a real JS error of the given type, catchable by scripts like any other throw.
    public class JsErrorSignal : Exception
    {
        public ErrorType ErrorType { get; }

        public JsErrorSignal(ErrorType type, string message) : base(message)
        {
            ErrorType = type;
        }
    }

    public enum LimitKind
    {
        Steps,
        Timeout,
        Cancelled
    }

    // Raised when a script exceeds its step budget or time, or the host cancels it. Scripts cannot catch this:
    // try/catch and finally blocks do not run, so a runaway script stops immediately.
    public sealed class ExecutionLimitException : Exception
    {
        public LimitKind Kind { get; }

        public ExecutionLimitException(LimitKind kind, string message) : base(message)
        {
            Kind = kind;
        }
    }

    // The source failed to parse. Carries every diagnostic so hosts can show them all.
    public sealed class ScriptSyntaxException : Exception
    {
        public IReadOnlyList<Diagnostic> Diagnostics { get; }

        public ScriptSyntaxException(string message, IReadOnlyList<Diagnostic> diagnostics) : base(message)
        {
            Diagnostics = diagnostics;
        }
    }
}
