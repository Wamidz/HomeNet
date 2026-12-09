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

            return errorProto;
        }

        private static NativeFunction MakeConstructor(Realm realm, ErrorType type, JsObject proto, JsObject ctorPrototype)
        {
            string name = type.ToString();
            JsValue Create(JsValue[] args, JsObject? newTarget)
            {
                // Subclass-friendly: use newTarget.prototype when it is an object
                JsObject p = proto;
                if (newTarget != null && newTarget.Get("prototype") is { IsObject: true } np) p = np.AsObject;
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
