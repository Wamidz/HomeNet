namespace HomeScript.Runtime.Builtins
{
    // Error and its subclasses (TypeError, RangeError, ...). Instances get name, message and a stack string.
    internal static class ErrorBuiltins
    {
        public static JsObject Install(Realm realm, Dictionary<ErrorType, JsObject> prototypes)
        {
            JsObject errorProto = realm.CreateObject();
            NativeFunction errorCtor = MakeConstructor(realm, ErrorType.Error, errorProto, realm.FunctionPrototype);
            prototypes[ErrorType.Error] = errorProto;

            realm.DefineMethod(errorProto, "toString", 0, (thisValue, args) =>
            {
                if (!thisValue.IsObject) throw realm.TypeError("Error.prototype.toString called on non-object");
                JsObject o = thisValue.AsObject;
                JsValue n = o.Get("name"), m = o.Get("message");
                string name = n.IsUndefined ? "Error" : TypeConverter.ToString(realm, n);
                string msg = m.IsUndefined ? string.Empty : TypeConverter.ToString(realm, m);
                if (name.Length == 0) return msg;
                return msg.Length == 0 ? name : name + ": " + msg;
            });

            foreach (ErrorType type in new[] { ErrorType.TypeError, ErrorType.RangeError, ErrorType.ReferenceError, ErrorType.SyntaxError, ErrorType.EvalError, ErrorType.URIError })
            {
                var proto = new JsObject(errorProto);
                MakeConstructor(realm, type, proto, errorCtor);
                prototypes[type] = proto;
            }

            // AggregateError(errors, message, options)
            var aggregateProto = new JsObject(errorProto);
            prototypes[ErrorType.AggregateError] = aggregateProto;
            JsValue CreateAggregate(JsValue[] args, JsObject? newTarget)
            {
                JsObject p = realm.PrototypeFromConstructor(newTarget, aggregateProto);
                JsValue message = Realm.Arg(args, 1);
                JsError error = realm.CreateError(ErrorType.AggregateError, message.IsUndefined ? string.Empty : TypeConverter.ToString(realm, message), p);
                JsValue options = Realm.Arg(args, 2);
                if (options.IsObject && options.AsObject.HasProperty("cause")) error.DefineData("cause", options.AsObject.Get("cause"));
                error.DefineData("errors", realm.CreateArray(IteratorBuiltins.Iterate(realm, Realm.Arg(args, 0)).ToList()));
                return error;
            }
            NativeFunction aggregateCtor = realm.CreateFunction("AggregateError", 2, (t, args) => CreateAggregate(args, null), CreateAggregate);
            aggregateCtor.Prototype = errorCtor;
            ObjectBuiltins.LinkConstructor(aggregateCtor, aggregateProto);
            aggregateProto.DefineData("name", "AggregateError");
            aggregateProto.DefineData("message", string.Empty);
            realm.GlobalObject.DefineData("AggregateError", aggregateCtor);

            // V8 extensions that libraries probe for
            realm.DefineMethod(errorCtor, "captureStackTrace", 2, (t, args) =>
            {
                JsValue target = Realm.Arg(args, 0);
                if (!target.IsObject) throw realm.TypeError("Invalid argument");
                string trace = realm.StackTraceProvider?.Invoke() ?? string.Empty;
                string header = TypeConverter.ToString(realm, realm.Invoke(target, "toString"));
                target.AsObject.DefineData("stack", trace.Length > 0 ? header + "\n" + trace : header);
                return JsValue.Undefined;
            });
            errorCtor.DefineData("stackTraceLimit", 10, PropertyFlags.All);

            return errorProto;
        }

        private static NativeFunction MakeConstructor(Realm realm, ErrorType type, JsObject proto, JsObject ctorPrototype)
        {
            string name = type.ToString();
            JsValue Create(JsValue[] args, JsObject? newTarget)
            {
                // Subclass-friendly: use newTarget.prototype when it is an object
                JsObject p = realm.PrototypeFromConstructor(newTarget, proto);
                JsValue message = Realm.Arg(args, 0);
                JsError error = realm.CreateError(type, message.IsUndefined ? string.Empty : TypeConverter.ToString(realm, message), p);
                JsValue options = Realm.Arg(args, 1);
                if (options.IsObject && options.AsObject.HasProperty("cause")) error.DefineData("cause", options.AsObject.Get("cause"));
                return error;
            }

            NativeFunction ctor = realm.CreateFunction(name, 1, (thisValue, args) => Create(args, null), Create);
            ctor.Prototype = ctorPrototype;
            ObjectBuiltins.LinkConstructor(ctor, proto);
            proto.DefineData("name", name);
            proto.DefineData("message", string.Empty);
            realm.GlobalObject.DefineData(name, ctor);
            return ctor;
        }
    }
}
