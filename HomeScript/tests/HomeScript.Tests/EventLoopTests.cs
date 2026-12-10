using HomeScript.Runtime;
using HomeScript.Runtime.Hosting;

namespace HomeScript.Tests
{
    public class EventLoopTests : InterpreterTestBase
    {
        private readonly EventLoop _loop = new EventLoop { VirtualTime = true };
        private readonly List<Exception> _errors = new List<Exception>();

        public EventLoopTests()
        {
            _loop.InstallTimerGlobals(Engine);
            _loop.OnError = _errors.Add;
        }

        private string RunScript(string code)
        {
            Engine.Evaluate(code);
            _loop.RunUntilIdle(maxTasks: 10_000);
            return string.Join(" ", Log);
        }

        [Fact]
        public void Timers_fire_by_due_time_then_creation_order_after_microtasks()
        {
            Assert.Equal("sync micro t0a t0b t5 t10",
                RunScript(@"
                    setTimeout(() => console.log('t10'), 10);
                    setTimeout(() => console.log('t0a'));
                    setTimeout(() => console.log('t5'), 5);
                    setTimeout(() => console.log('t0b'), 0);
                    Promise.resolve().then(() => console.log('micro'));
                    console.log('sync');"));
        }

        [Fact]
        public void Microtasks_run_between_timer_tasks()
        {
            Assert.Equal("a a-micro b", RunScript(@"
                setTimeout(() => { console.log('a'); Promise.resolve().then(() => console.log('a-micro')) });
                setTimeout(() => console.log('b'));"));
        }

        [Fact]
        public void Interval_repeats_until_cleared_and_passes_arguments()
        {
            Assert.Equal("x1 x2 x3 done", RunScript(@"
                var n = 0;
                var id = setInterval(function (tag) { console.log(tag + (++n)); if (n === 3) { clearInterval(id); console.log('done') } }, 20, 'x');"));
            Assert.Equal(0, _loop.PendingTimers);
        }

        [Fact]
        public void Cleared_timeout_never_fires_and_string_handlers_are_evaluated()
        {
            Assert.Equal("kept", RunScript("var t = setTimeout(() => console.log('cleared'), 5); clearTimeout(t); setTimeout(\"console.log('kept')\", 1);"));
        }

        [Fact]
        public void Errors_in_callbacks_are_reported_and_the_loop_keeps_going()
        {
            Assert.Equal("after", RunScript("setTimeout(() => { throw new TypeError('bad') }); setTimeout(() => console.log('after'), 1);"));
            JavaScriptException ex = Assert.IsType<JavaScriptException>(Assert.Single(_errors));
            Assert.Contains("TypeError: bad", ex.Message);
        }

        [Fact]
        public void Minimum_delay_throttles_timers()
        {
            _loop.MinimumTimerDelay = 1000;
            Engine.Evaluate("var start = 0; setTimeout(() => console.log('late'), 1)");
            double before = _loop.Now;
            _loop.RunUntilIdle();
            Assert.True(_loop.Now - before >= 1000);
            Assert.Equal("late", Assert.Single(Log));
        }

        [Fact]
        public void Queue_microtask_runs_before_timers()
        {
            Assert.Equal("m t", RunScript("setTimeout(() => console.log('t')); queueMicrotask(() => console.log('m'));"));
            Assert.StartsWith("TypeError", Throws("queueMicrotask(1)"));
        }

        [Fact]
        public void Run_processes_tasks_posted_from_other_threads_until_cancelled()
        {
            var loop = new EventLoop();
            using var cts = new CancellationTokenSource();
            var results = new List<int>();
            var thread = new Thread(() => loop.Run(cts.Token));
            thread.Start();
            for (int i = 0; i < 5; i++)
            {
                int n = i;
                loop.Post(() => { lock (results) results.Add(n); });
            }
            loop.SetTimer(() => cts.Cancel(), 30, repeat: false);
            Assert.True(thread.Join(TimeSpan.FromSeconds(5)), "loop did not stop after cancellation");
            Assert.Equal(new[] { 0, 1, 2, 3, 4 }, results);
        }

        [Fact]
        public void BusyMilliseconds_counts_time_spent_running_tasks()
        {
            var loop = new EventLoop();
            loop.Post(() => System.Threading.Thread.Sleep(30));
            loop.Post(() => { });
            loop.RunUntilIdle();
            Assert.Equal(2, loop.TasksRun);
            Assert.InRange(loop.BusyMilliseconds, 25, 5000);
        }
    }
}
