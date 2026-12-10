using System.Diagnostics;

namespace HomeScript.Runtime.Hosting
{
    // An HTML-style event loop for one JsEngine: a task queue that any thread may post to, plus timers
    // (setTimeout, setInterval, their clear functions) and queueMicrotask. Exactly one thread runs the loop and
    // owns the engine; everything that touches the engine must be posted to it.
    //
    // Microtasks (promise jobs) need no pumping here: the engine drains them whenever the outermost host call
    // (Evaluate, Execute, Call) returns, which is after every task, as the HTML spec asks.
    //
    //   Run(token)      blocks, waiting for work, until the token is cancelled (HomeNet: one thread per page)
    //   RunUntilIdle()  returns once no tasks or timers are left (the CLI, tests)
    public sealed class EventLoop
    {
        private sealed class Timer
        {
            public int Id;
            public long Seq;
            public double Due;
            public double Interval; // < 0 for one-shot timers
            public Action Callback = () => { };
        }

        private readonly object _lock = new object();
        private readonly Queue<Action> _tasks = new Queue<Action>();
        private readonly Dictionary<int, Timer> _timers = new Dictionary<int, Timer>();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _virtualNow;
        private int _nextId = 1;
        private long _nextSeq;
        private int _ownerThreadId;

        // With virtual time, RunUntilIdle jumps the clock straight to the next timer instead of sleeping.
        public bool VirtualTime { get; set; }

        // Timers never fire sooner than this after being set (HomeNet raises it to 1 s for background tabs).
        public double MinimumTimerDelay { get; set; }

        // Errors thrown by a task: uncaught JavaScriptException, ScriptSyntaxException, ExecutionLimitException.
        // Without a handler they are swallowed so one bad callback can't stop the loop.
        public Action<Exception>? OnError { get; set; }

        public int TasksRun { get; private set; }

        // Total time spent running tasks and timers (not waiting), so a host can see how busy its page is
        public double BusyMilliseconds { get; private set; }

        // Runs on the loop thread after every task (and its promise jobs), for host bookkeeping such as
        // HomeNet's batched re-render. Errors go to OnError.
        public Action? AfterTask { get; set; }

        // Milliseconds since the loop was created (virtual or real), for performance.now().
        public double Now => VirtualTime ? _virtualNow : _clock.Elapsed.TotalMilliseconds;

        public bool IsLoopThread => Environment.CurrentManagedThreadId == _ownerThreadId;

        public int PendingTimers
        {
            get { lock (_lock) return _timers.Count; }
        }

        // Thread-safe: queues a task to run on the loop thread.
        public void Post(Action task)
        {
            ArgumentNullException.ThrowIfNull(task);
            lock (_lock) _tasks.Enqueue(task);
            _wake.Set();
        }

        // Thread-safe. Returns the timer id (always > 0).
        public int SetTimer(Action callback, double delayMs, bool repeat)
        {
            ArgumentNullException.ThrowIfNull(callback);
            if (double.IsNaN(delayMs) || delayMs < 0) delayMs = 0;
            if (repeat && delayMs < 1) delayMs = 1;
            int id;
            lock (_lock)
            {
                id = _nextId++;
                _timers[id] = new Timer
                {
                    Id = id,
                    Seq = _nextSeq++,
                    Due = Now + Math.Max(delayMs, MinimumTimerDelay),
                    Interval = repeat ? delayMs : -1,
                    Callback = callback
                };
            }
            _wake.Set();
            return id;
        }

        public void ClearTimer(int id)
        {
            lock (_lock) _timers.Remove(id);
        }

        public void ClearAllTimers()
        {
            lock (_lock) _timers.Clear();
        }

        // Defines setTimeout, setInterval, clearTimeout, clearInterval and queueMicrotask on the engine's global
        // object. Call it from the loop thread (or before the loop starts).
        public void InstallTimerGlobals(JsEngine engine)
        {
            Realm realm = engine.Realm;
            JsValue Schedule(JsValue[] args, bool repeat)
            {
                JsValue handler = args.Length > 0 ? args[0] : JsValue.Undefined;
                double delay = args.Length > 1 ? TypeConverter.ToNumber(realm, args[1]) : 0;
                JsValue[] extra = args.Length > 2 ? args[2..] : Array.Empty<JsValue>();
                Action callback;
                if (handler.IsObject && handler.AsObject is JsFunction fn)
                {
                    callback = () => engine.Call(fn, JsValue.Undefined, extra);
                }
                else
                {
                    // setTimeout("code", ms): the string is evaluated as a script, like browsers do
                    string code = TypeConverter.ToString(realm, handler);
                    callback = () => engine.Evaluate(code, "<timer>");
                }
                return SetTimer(callback, delay, repeat);
            }
            JsValue Clear(JsValue[] args)
            {
                if (args.Length > 0 && args[0].IsNumber) ClearTimer((int)args[0].AsNumber);
                return JsValue.Undefined;
            }

            engine.SetGlobal("setTimeout", engine.CreateFunction("setTimeout", (t, a) => Schedule(a, repeat: false), 1));
            engine.SetGlobal("setInterval", engine.CreateFunction("setInterval", (t, a) => Schedule(a, repeat: true), 1));
            engine.SetGlobal("clearTimeout", engine.CreateFunction("clearTimeout", (t, a) => Clear(a), 1));
            engine.SetGlobal("clearInterval", engine.CreateFunction("clearInterval", (t, a) => Clear(a), 1));
            engine.SetGlobal("queueMicrotask", engine.CreateFunction("queueMicrotask", (t, a) =>
            {
                JsValue callback = a.Length > 0 ? a[0] : JsValue.Undefined;
                if (!callback.IsObject || callback.AsObject is not JsFunction fn) throw realm.TypeError("queueMicrotask: argument is not a function");
                realm.EnqueueJob(() => fn.Call(JsValue.Undefined, Array.Empty<JsValue>()));
                return JsValue.Undefined;
            }, 1));
        }

        // Runs tasks and timers until the token is cancelled. Waits (without spinning) while there is nothing to do.
        public void Run(CancellationToken cancellationToken)
        {
            _ownerThreadId = Environment.CurrentManagedThreadId;
            using CancellationTokenRegistration registration = cancellationToken.Register(() => _wake.Set());
            while (!cancellationToken.IsCancellationRequested)
            {
                if (RunOne(cancellationToken)) continue;
                double wait = MillisecondsUntilNextTimer();
                if (wait < 0) _wake.WaitOne();
                else if (wait > 0) _wake.WaitOne(TimeSpan.FromMilliseconds(Math.Min(wait, int.MaxValue)));
            }
        }

        // Runs until there are no tasks and no timers left. Intervals keep it running, so use maxTasks or a
        // token to bound it. Returns the number of tasks run.
        public int RunUntilIdle(CancellationToken cancellationToken = default, int maxTasks = int.MaxValue)
        {
            _ownerThreadId = Environment.CurrentManagedThreadId;
            int ran = 0;
            while (ran < maxTasks && !cancellationToken.IsCancellationRequested)
            {
                if (RunOne(cancellationToken)) { ran++; continue; }
                double wait = MillisecondsUntilNextTimer();
                if (wait < 0) break;
                if (wait > 0)
                {
                    if (VirtualTime) _virtualNow += wait;
                    else _wake.WaitOne(TimeSpan.FromMilliseconds(Math.Min(wait, int.MaxValue)));
                }
            }
            return ran;
        }

        // Runs one queued task, or else one due timer. Returns false when nothing was ready.
        private bool RunOne(CancellationToken cancellationToken)
        {
            Action? work = null;
            lock (_lock)
            {
                if (_tasks.Count > 0)
                {
                    work = _tasks.Dequeue();
                }
                else
                {
                    Timer? next = NextTimer();
                    if (next != null && next.Due <= Now)
                    {
                        if (next.Interval >= 0)
                        {
                            next.Due = Math.Max(next.Due + Math.Max(next.Interval, MinimumTimerDelay), Now);
                            next.Seq = _nextSeq++;
                        }
                        else
                        {
                            _timers.Remove(next.Id);
                        }
                        work = next.Callback;
                    }
                }
            }
            if (work == null) return false;
            if (cancellationToken.IsCancellationRequested) return true;

            TasksRun++;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                work();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                OnError?.Invoke(ex);
            }
            BusyMilliseconds += System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (AfterTask != null && !cancellationToken.IsCancellationRequested)
            {
                try
                {
                    AfterTask();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    OnError?.Invoke(ex);
                }
            }
            return true;
        }

        private Timer? NextTimer()
        {
            Timer? best = null;
            foreach (Timer t in _timers.Values)
            {
                if (best == null || t.Due < best.Due || (t.Due == best.Due && t.Seq < best.Seq)) best = t;
            }
            return best;
        }

        // -1 when there is no timer at all.
        private double MillisecondsUntilNextTimer()
        {
            lock (_lock)
            {
                if (_tasks.Count > 0) return 0;
                Timer? next = NextTimer();
                return next == null ? -1 : Math.Max(0, next.Due - Now);
            }
        }
    }
}
