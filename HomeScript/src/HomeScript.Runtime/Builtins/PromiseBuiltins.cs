namespace HomeScript.Runtime.Builtins
{
    public enum PromiseState
    {
        Pending,
        Fulfilled,
        Rejected
    }

    // A Promise instance with its reaction lists (ECMA-262 section 27.2).
    public sealed class JsPromise : JsObject
    {
        internal readonly List<PromiseReaction> FulfillReactions = new List<PromiseReaction>();
        internal readonly List<PromiseReaction> RejectReactions = new List<PromiseReaction>();

        public PromiseState State { get; internal set; } = PromiseState.Pending;
        public JsValue Result { get; internal set; }
        public bool IsHandled { get; internal set; }

        public JsPromise(JsObject? prototype) : base(prototype)
        {
        }

        public override string ClassName => "Promise";
    }

    // { [[Promise]], [[Resolve]], [[Reject]] }
    public sealed class PromiseCapability
    {
        public JsObject Promise { get; }
        public JsFunction Resolve { get; }
        public JsFunction Reject { get; }

        public PromiseCapability(JsObject promise, JsFunction resolve, JsFunction reject)
        {
            Promise = promise;
            Resolve = resolve;
            Reject = reject;
        }
    }

    internal sealed class PromiseReaction
    {
        public PromiseCapability? Capability;
        public bool IsFulfill;
        public JsFunction? Handler;
    }

    public static class PromiseBuiltins
    {
        internal static void Install(Realm realm)
        {
            var proto = new JsObject(realm.ObjectPrototype);
            realm.PromisePrototype = proto;

            NativeFunction ctor = realm.DefineConstructor("Promise", 1, proto,
                (thisValue, args) => throw realm.TypeError("Promise constructor cannot be invoked without 'new'"),
                (args, newTarget) =>
                {
                    JsValue executor = Realm.Arg(args, 0);
                    if (executor.AsFunction is not { } exec) throw realm.TypeError($"Promise resolver {Realm.Describe(executor)} is not a function");
                    var promise = new JsPromise(realm.PrototypeFromConstructor(newTarget, proto));
                    (JsFunction resolve, JsFunction reject) = CreateResolvingFunctions(realm, promise);
                    try
                    {
                        exec.Call(JsValue.Undefined, new JsValue[] { resolve, reject });
                    }
                    catch (Exception ex) when (Realm.IsCatchable(ex))
                    {
                        reject.Call(JsValue.Undefined, new[] { realm.ThrownValue(ex) });
                    }
                    return promise;
                });
            realm.PromiseConstructor = ctor;
            realm.DefineSpeciesGetter(ctor);
            proto.DefineData(JsSymbol.ToStringTag, "Promise", PropertyFlags.Configurable);

            realm.DefineMethod(proto, "then", 2, (thisValue, args) =>
            {
                if (!thisValue.IsObject || thisValue.AsObject is not JsPromise promise) throw realm.TypeError($"Method Promise.prototype.then called on incompatible receiver {Realm.Describe(thisValue)}");
                JsValue c = realm.SpeciesConstructor(promise, ctor);
                PromiseCapability capability = NewPromiseCapability(realm, c);
                return PerformThen(realm, promise, Realm.Arg(args, 0), Realm.Arg(args, 1), capability);
            });
            realm.DefineMethod(proto, "catch", 1, (thisValue, args) => realm.Invoke(thisValue, "then", JsValue.Undefined, Realm.Arg(args, 0)));
            realm.DefineMethod(proto, "finally", 1, (thisValue, args) =>
            {
                JsObject promise = realm.RequireObject(thisValue, "Promise.prototype.finally receiver");
                JsValue c = realm.SpeciesConstructor(promise, ctor);
                JsValue onFinally = Realm.Arg(args, 0);
                if (onFinally.AsFunction is not { } fin) return realm.Invoke(promise, "then", onFinally, onFinally);

                NativeFunction thenFinally = realm.CreateFunction(string.Empty, 1, (t, a) =>
                {
                    JsValue value = Realm.Arg(a, 0);
                    JsValue result = fin.Call(JsValue.Undefined, Array.Empty<JsValue>());
                    JsObject p = PromiseResolve(realm, realm.RequireObject(c, "constructor"), result);
                    return realm.Invoke(p, "then", realm.CreateFunction(string.Empty, 0, (t2, a2) => value));
                });
                NativeFunction catchFinally = realm.CreateFunction(string.Empty, 1, (t, a) =>
                {
                    JsValue reason = Realm.Arg(a, 0);
                    JsValue result = fin.Call(JsValue.Undefined, Array.Empty<JsValue>());
                    JsObject p = PromiseResolve(realm, realm.RequireObject(c, "constructor"), result);
                    return realm.Invoke(p, "then", realm.CreateFunction(string.Empty, 0, (t2, a2) => throw new JavaScriptException(reason)));
                });
                return realm.Invoke(promise, "then", thenFinally, catchFinally);
            });

            realm.DefineMethod(ctor, "resolve", 1, (thisValue, args) =>
                PromiseResolve(realm, realm.RequireObject(thisValue, "Promise.resolve receiver"), Realm.Arg(args, 0)));
            realm.DefineMethod(ctor, "reject", 1, (thisValue, args) =>
            {
                PromiseCapability cap = NewPromiseCapability(realm, thisValue);
                cap.Reject.Call(JsValue.Undefined, new[] { Realm.Arg(args, 0) });
                return cap.Promise;
            });
            realm.DefineMethod(ctor, "withResolvers", 0, (thisValue, args) =>
            {
                PromiseCapability cap = NewPromiseCapability(realm, thisValue);
                JsObject o = realm.CreateObject();
                o.Set("promise", cap.Promise);
                o.Set("resolve", cap.Resolve);
                o.Set("reject", cap.Reject);
                return o;
            });
            realm.DefineMethod(ctor, "try", 1, (thisValue, args) =>
            {
                PromiseCapability cap = NewPromiseCapability(realm, thisValue);
                try
                {
                    JsValue result = realm.RequireFunction(Realm.Arg(args, 0), "Promise.try callback").Call(JsValue.Undefined, args.Length > 1 ? args[1..] : Array.Empty<JsValue>());
                    cap.Resolve.Call(JsValue.Undefined, new[] { result });
                }
                catch (Exception ex) when (Realm.IsCatchable(ex))
                {
                    cap.Reject.Call(JsValue.Undefined, new[] { realm.ThrownValue(ex) });
                }
                return cap.Promise;
            });

            realm.DefineMethod(ctor, "all", 1, (thisValue, args) => Combinator(realm, thisValue, Realm.Arg(args, 0), Kind.All));
            realm.DefineMethod(ctor, "allSettled", 1, (thisValue, args) => Combinator(realm, thisValue, Realm.Arg(args, 0), Kind.AllSettled));
            realm.DefineMethod(ctor, "any", 1, (thisValue, args) => Combinator(realm, thisValue, Realm.Arg(args, 0), Kind.Any));
            realm.DefineMethod(ctor, "race", 1, (thisValue, args) => Combinator(realm, thisValue, Realm.Arg(args, 0), Kind.Race));
        }

        // ================================================================== abstract operations

        public static (JsFunction Resolve, JsFunction Reject) CreateResolvingFunctions(Realm realm, JsPromise promise)
        {
            bool alreadyResolved = false;
            NativeFunction resolve = realm.CreateFunction(string.Empty, 1, (t, args) =>
            {
                if (alreadyResolved) return JsValue.Undefined;
                alreadyResolved = true;
                ResolvePromise(realm, promise, Realm.Arg(args, 0));
                return JsValue.Undefined;
            });
            NativeFunction reject = realm.CreateFunction(string.Empty, 1, (t, args) =>
            {
                if (alreadyResolved) return JsValue.Undefined;
                alreadyResolved = true;
                RejectPromise(realm, promise, Realm.Arg(args, 0));
                return JsValue.Undefined;
            });
            return (resolve, reject);
        }

        private static void ResolvePromise(Realm realm, JsPromise promise, JsValue resolution)
        {
            if (resolution.IsObject && ReferenceEquals(resolution.AsObject, promise))
            {
                RejectPromise(realm, promise, realm.CreateError(ErrorType.TypeError, "Chaining cycle detected for promise #<Promise>"));
                return;
            }
            if (!resolution.IsObject)
            {
                FulfillPromise(realm, promise, resolution);
                return;
            }
            JsValue then;
            try
            {
                then = resolution.AsObject.Get("then");
            }
            catch (Exception ex) when (Realm.IsCatchable(ex))
            {
                RejectPromise(realm, promise, realm.ThrownValue(ex));
                return;
            }
            if (then.AsFunction is not { } thenFn)
            {
                FulfillPromise(realm, promise, resolution);
                return;
            }
            // PromiseResolveThenableJob
            realm.EnqueueJob(() =>
            {
                (JsFunction res, JsFunction rej) = CreateResolvingFunctions(realm, promise);
                try
                {
                    thenFn.Call(resolution, new JsValue[] { res, rej });
                }
                catch (Exception ex) when (Realm.IsCatchable(ex))
                {
                    rej.Call(JsValue.Undefined, new[] { realm.ThrownValue(ex) });
                }
            });
        }

        private static void FulfillPromise(Realm realm, JsPromise promise, JsValue value)
        {
            List<PromiseReaction> reactions = promise.FulfillReactions.ToList();
            promise.FulfillReactions.Clear();
            promise.RejectReactions.Clear();
            promise.Result = value;
            promise.State = PromiseState.Fulfilled;
            foreach (PromiseReaction r in reactions) EnqueueReaction(realm, r, value);
        }

        public static void RejectPromise(Realm realm, JsPromise promise, JsValue reason)
        {
            List<PromiseReaction> reactions = promise.RejectReactions.ToList();
            promise.FulfillReactions.Clear();
            promise.RejectReactions.Clear();
            promise.Result = reason;
            promise.State = PromiseState.Rejected;
            if (!promise.IsHandled) realm.TrackRejection(promise, handled: false);
            foreach (PromiseReaction r in reactions) EnqueueReaction(realm, r, reason);
        }

        private static void EnqueueReaction(Realm realm, PromiseReaction reaction, JsValue argument)
        {
            realm.EnqueueJob(() =>
            {
                JsValue result;
                bool ok;
                if (reaction.Handler == null)
                {
                    result = argument;
                    ok = reaction.IsFulfill;
                }
                else
                {
                    try
                    {
                        result = reaction.Handler.Call(JsValue.Undefined, new[] { argument });
                        ok = true;
                    }
                    catch (Exception ex) when (Realm.IsCatchable(ex))
                    {
                        result = realm.ThrownValue(ex);
                        ok = false;
                    }
                }
                if (reaction.Capability == null) return;
                (ok ? reaction.Capability.Resolve : reaction.Capability.Reject).Call(JsValue.Undefined, new[] { result });
            });
        }

        // PerformPromiseThen. capability may be null when the result promise isn't needed.
        public static JsValue PerformThen(Realm realm, JsPromise promise, JsValue onFulfilled, JsValue onRejected, PromiseCapability? capability)
        {
            var fulfill = new PromiseReaction { Capability = capability, IsFulfill = true, Handler = onFulfilled.AsFunction };
            var reject = new PromiseReaction { Capability = capability, IsFulfill = false, Handler = onRejected.AsFunction };
            switch (promise.State)
            {
                case PromiseState.Pending:
                    promise.FulfillReactions.Add(fulfill);
                    promise.RejectReactions.Add(reject);
                    break;
                case PromiseState.Fulfilled:
                    EnqueueReaction(realm, fulfill, promise.Result);
                    break;
                default:
                    if (!promise.IsHandled) realm.TrackRejection(promise, handled: true);
                    EnqueueReaction(realm, reject, promise.Result);
                    break;
            }
            promise.IsHandled = true;
            return capability == null ? JsValue.Undefined : capability.Promise;
        }

        public static PromiseCapability NewPromiseCapability(Realm realm, JsValue c)
        {
            if (c.IsObject && ReferenceEquals(c.AsObject, realm.PromiseConstructor))
            {
                var promise = new JsPromise(realm.PromisePrototype);
                (JsFunction res, JsFunction rej) = CreateResolvingFunctions(realm, promise);
                return new PromiseCapability(promise, res, rej);
            }
            if (!TypeConverter.IsConstructor(c)) throw realm.TypeError($"{Realm.Describe(c)} is not a constructor");
            JsValue resolve = JsValue.Undefined, reject = JsValue.Undefined;
            NativeFunction executor = realm.CreateFunction(string.Empty, 2, (t, args) =>
            {
                if (!resolve.IsUndefined || !reject.IsUndefined) throw realm.TypeError("Promise executor has already been invoked with non-undefined arguments");
                resolve = Realm.Arg(args, 0);
                reject = Realm.Arg(args, 1);
                return JsValue.Undefined;
            });
            JsValue promiseObj = realm.Construct(c, executor);
            JsFunction resolveFn = realm.RequireFunction(resolve, "Promise resolve");
            JsFunction rejectFn = realm.RequireFunction(reject, "Promise reject");
            return new PromiseCapability(realm.RequireObject(promiseObj, "promise"), resolveFn, rejectFn);
        }

        public static JsObject PromiseResolve(Realm realm, JsObject c, JsValue x)
        {
            if (x.IsObject && x.AsObject is JsPromise)
            {
                JsValue xc = x.AsObject.Get("constructor");
                if (xc.IsObject && ReferenceEquals(xc.AsObject, c)) return x.AsObject;
            }
            PromiseCapability cap = NewPromiseCapability(realm, c);
            cap.Resolve.Call(JsValue.Undefined, new[] { x });
            return cap.Promise;
        }

        // Creates an already-resolved promise for host code.
        public static JsPromise Resolved(Realm realm, JsValue value) => (JsPromise)PromiseResolve(realm, realm.PromiseConstructor, value);

        // ================================================================== all / allSettled / any / race

        private enum Kind
        {
            All,
            AllSettled,
            Any,
            Race
        }

        private static JsValue Combinator(Realm realm, JsValue c, JsValue iterable, Kind kind)
        {
            PromiseCapability cap = NewPromiseCapability(realm, c);
            IteratorRecord? record = null;
            try
            {
                JsFunction promiseResolve = realm.RequireFunction(realm.RequireObject(c, "Promise constructor").Get("resolve"), "Promise resolve");
                record = IteratorBuiltins.GetIterator(realm, iterable);
                var values = new List<JsValue>();
                int remaining = 1;
                int index = 0;

                void Finish()
                {
                    if (kind == Kind.Any)
                    {
                        JsError error = realm.CreateError(ErrorType.AggregateError, "All promises were rejected");
                        error.DefineData("errors", realm.CreateArray(values));
                        cap.Reject.Call(JsValue.Undefined, new JsValue[] { error });
                    }
                    else
                    {
                        cap.Resolve.Call(JsValue.Undefined, new JsValue[] { realm.CreateArray(values) });
                    }
                }

                while (record.TryStep(out JsValue next))
                {
                    JsValue nextPromise = promiseResolve.Call(c, new[] { next });
                    if (kind == Kind.Race)
                    {
                        realm.Invoke(nextPromise, "then", cap.Resolve, cap.Reject);
                        continue;
                    }

                    int i = index++;
                    values.Add(JsValue.Undefined);
                    remaining++;
                    bool called = false;

                    NativeFunction Settle(Func<JsValue, JsValue> store) => realm.CreateFunction(string.Empty, 1, (t, args) =>
                    {
                        if (called) return JsValue.Undefined;
                        called = true;
                        values[i] = store(Realm.Arg(args, 0));
                        if (--remaining == 0) Finish();
                        return JsValue.Undefined;
                    });

                    JsObject Outcome(string status, string key, JsValue v)
                    {
                        JsObject o = realm.CreateObject();
                        o.Set("status", status);
                        o.Set(key, v);
                        return o;
                    }

                    switch (kind)
                    {
                        case Kind.All:
                            realm.Invoke(nextPromise, "then", Settle(v => v), cap.Reject);
                            break;
                        case Kind.AllSettled:
                            realm.Invoke(nextPromise, "then",
                                Settle(v => Outcome("fulfilled", "value", v)),
                                Settle(v => Outcome("rejected", "reason", v)));
                            break;
                        default: // Any
                            realm.Invoke(nextPromise, "then", cap.Resolve, Settle(v => v));
                            break;
                    }
                }

                if (kind != Kind.Race && --remaining == 0) Finish();
            }
            catch (Exception ex) when (Realm.IsCatchable(ex))
            {
                record?.CloseSuppressed();
                cap.Reject.Call(JsValue.Undefined, new[] { realm.ThrownValue(ex) });
            }
            return cap.Promise;
        }
    }
}
