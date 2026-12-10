using System.Diagnostics;
using HomeScript.Runtime;

namespace HomeScript.Cli
{
    // A minimal timer loop for the CLI, in the spirit of Node's: setTimeout, setInterval, their clear functions and
    // queueMicrotask. Timers are not part of ECMAScript, so the engine leaves them to the host; HomeNet will drive
    // its own loop from the WPF dispatcher. Run() fires due timers in (due time, creation order) and returns when
    // none are left. With virtualTime the clock jumps straight to the next due timer instead of sleeping.
    internal sealed class HostEventLoop
    {
        private sealed class Timer
        {
            public int Id;
            public long Seq;
            public double Due;
            public double Interval; // < 0 for one-shot timers
            public JsValue Callback;
            public JsValue[] Arguments = Array.Empty<JsValue>();
        }

        private readonly JsEngine _engine;
        private readonly bool _virtualTime;
        private readonly Dictionary<int, Timer> _timers = new Dictionary<int, Timer>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _virtualNow;
        private int _nextId = 1;
        private long _nextSeq;

        public HostEventLoop(JsEngine engine, bool virtualTime)
        {
            _engine = engine;
            _virtualTime = virtualTime;
        }

        public int FiredCount { get; private set; }

        private double Now => _virtualTime ? _virtualNow : _clock.Elapsed.TotalMilliseconds;

        public void Install()
        {
            _engine.SetGlobal("setTimeout", _engine.CreateFunction("setTimeout", (t, a) => Add(a, repeat: false), 2));
            _engine.SetGlobal("setInterval", _engine.CreateFunction("setInterval", (t, a) => Add(a, repeat: true), 2));
            _engine.SetGlobal("clearTimeout", _engine.CreateFunction("clearTimeout", Clear, 1));
            _engine.SetGlobal("clearInterval", _engine.CreateFunction("clearInterval", Clear, 1));
            _engine.SetGlobal("queueMicrotask", _engine.CreateFunction("queueMicrotask", (t, a) =>
            {
                JsValue callback = a.Length > 0 ? a[0] : JsValue.Undefined;
                if (!callback.IsObject || callback.AsObject is not JsFunction fn) throw _engine.Realm.TypeError("queueMicrotask: callback is not a function");
                _engine.Realm.EnqueueJob(() => fn.Call(JsValue.Undefined, Array.Empty<JsValue>()));
                return JsValue.Undefined;
            }, 1));
        }

        private JsValue Add(JsValue[] args, bool repeat)
        {
            JsValue callback = args.Length > 0 ? args[0] : JsValue.Undefined;
            double delay = args.Length > 1 ? TypeConverter.ToNumber(_engine.Realm, args[1]) : 0;
            if (double.IsNaN(delay) || delay < 0) delay = 0;
            if (repeat && delay < 1) delay = 1;
            var timer = new Timer
            {
                Id = _nextId++,
                Seq = _nextSeq++,
                Due = Now + delay,
                Interval = repeat ? delay : -1,
                Callback = callback,
                Arguments = args.Length > 2 ? args[2..] : Array.Empty<JsValue>()
            };
            _timers[timer.Id] = timer;
            return JsValue.FromNumber(timer.Id);
        }

        private JsValue Clear(JsValue thisValue, JsValue[] args)
        {
            if (args.Length > 0 && args[0].IsNumber) _timers.Remove((int)args[0].AsNumber);
            return JsValue.Undefined;
        }

        // Fires timers until none remain. Uncaught errors in a callback are reported and the loop carries on.
        public void Run(Action<JavaScriptException> onError)
        {
            while (_timers.Count > 0)
            {
                Timer next = _timers.Values.MinBy(t => (t.Due, t.Seq))!;
                double wait = next.Due - Now;
                if (wait > 0)
                {
                    if (_virtualTime) _virtualNow = next.Due;
                    else Thread.Sleep(TimeSpan.FromMilliseconds(wait));
                }
                if (next.Interval >= 0)
                {
                    next.Due = Math.Max(next.Due + next.Interval, Now);
                    next.Seq = _nextSeq++;
                }
                else
                {
                    _timers.Remove(next.Id);
                }
                FiredCount++;
                try
                {
                    if (next.Callback.IsObject && next.Callback.AsObject is JsFunction)
                        _engine.Call(next.Callback, JsValue.Undefined, next.Arguments);
                    else if (next.Callback.IsString)
                        _engine.Evaluate(next.Callback.AsString, "<timer>");
                }
                catch (JavaScriptException ex)
                {
                    onError(ex);
                }
            }
        }
    }
}
