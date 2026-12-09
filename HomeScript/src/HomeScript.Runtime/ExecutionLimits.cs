namespace HomeScript.Runtime
{
    // Guards against runaway scripts. Limits apply to each top-level Evaluate/Call from the host; nested calls
    // made by the script share the budget of the outermost entry.
    public sealed class ExecutionLimits
    {
        // Statements, loop iterations and calls count as steps. 0 = unlimited.
        public long MaxSteps { get; set; }

        // Maximum nesting of JavaScript function calls (deeper calls throw a catchable RangeError).
        public int MaxCallDepth { get; set; } = 1000;

        // Wall-clock budget per top-level entry. Null = unlimited.
        public TimeSpan? Timeout { get; set; }

        // Lets the host stop a script from another thread (e.g. when a tab navigates away).
        public CancellationToken CancellationToken { get; set; }

        public static ExecutionLimits Unlimited => new ExecutionLimits();

        public ExecutionLimits Clone() => (ExecutionLimits)MemberwiseClone();
    }
}
