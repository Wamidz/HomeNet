using HomeScript.Syntax;

namespace HomeScript.Runtime.Interpreter
{
    internal sealed partial class JsInterpreter
    {
        private JsValue Evaluate(Expression expression, Environment env)
        {
            switch (expression)
            {
                case Identifier id: return GetIdentifier(id.Name, env);
                case NumberLiteral n: return n.Value;
                case StringLiteral s: return s.Value;
                case BooleanLiteral b: return b.Value;
                case NullLiteral: return JsValue.Null;
                case ThisExpression: return ResolveThis(env);

                case BinaryExpression bin:
                {
                    JsValue left = Evaluate(bin.Left, env);
                    JsValue right = Evaluate(bin.Right, env);
                    return Operators.Binary(Realm, bin.Operator, left, right);
                }

                case LogicalExpression log:
                {
                    JsValue left = Evaluate(log.Left, env);
                    return log.Operator switch
                    {
                        LogicalOperator.And => TypeConverter.ToBoolean(left) ? Evaluate(log.Right, env) : left,
                        LogicalOperator.Or => TypeConverter.ToBoolean(left) ? left : Evaluate(log.Right, env),
                        _ => left.IsNullish ? Evaluate(log.Right, env) : left
                    };
                }

                case UnaryExpression un: return EvaluateUnary(un, env);
                case UpdateExpression up: return EvaluateUpdate(up, env);
                case AssignmentExpression asg: return EvaluateAssignment(asg, env);

                case ConditionalExpression cond:
                    return TypeConverter.ToBoolean(Evaluate(cond.Test, env)) ? Evaluate(cond.Consequent, env) : Evaluate(cond.Alternate, env);

                case SequenceExpression seq:
                {
                    JsValue last = JsValue.Undefined;
                    foreach (Expression e in seq.Expressions) last = Evaluate(e, env);
                    return last;
                }

                case MemberExpression:
                case CallExpression:
                    return EvaluateChainPart(expression, env, out _, out _);

                case ChainExpression chain:
                {
                    JsValue value = EvaluateChainPart(chain.Expression, env, out _, out bool shortCircuited);
                    return shortCircuited ? JsValue.Undefined : value;
                }

                case NewExpression ne: return EvaluateNew(ne, env);

                case FunctionExpression fe: return CreateFunctionExpression(fe, env, fe.Name?.Name ?? string.Empty);
                case ArrowFunctionExpression af:
                    return CreateFunction(string.Empty, af.Params, af.Body, af.Span, env, FunctionKind.Arrow);

                case ArrayExpression arr: return EvaluateArray(arr, env);
                case ObjectExpression obj: return EvaluateObject(obj, env);
                case TemplateLiteral tpl: return EvaluateTemplate(tpl, env);
                case TaggedTemplateExpression tagged: return EvaluateTaggedTemplate(tagged, env);

                case RegexLiteral rl:
                    return Builtins.RegExpBuiltins.CreateFromLiteral(Realm, rl.Pattern, rl.Flags);
                case SpreadElement:
                    throw Realm.SyntaxError("Unexpected spread element");
                case ErrorExpression:
                    throw Realm.SyntaxError("Invalid or unexpected token");

                default:
                    throw new NotSupportedException($"Expression {expression.GetType().Name} is not supported.");
            }
        }

        // NamedEvaluation: anonymous functions take the name of what they're assigned to (let f = () => {} -> f.name == "f").
        private JsValue EvaluateNamed(Expression expression, Environment env, string name)
        {
            switch (expression)
            {
                case FunctionExpression { Name: null } fe:
                    return CreateFunctionExpression(fe, env, name);
                case ArrowFunctionExpression af:
                    return CreateFunction(name, af.Params, af.Body, af.Span, env, FunctionKind.Arrow);
                default:
                    return Evaluate(expression, env);
            }
        }

        private ScriptFunction CreateFunctionExpression(FunctionExpression fe, Environment env, string name)
        {
            if (fe.Name == null) return CreateFunction(name, fe.Params, fe.Body, fe.Span, env, FunctionKind.Normal);

            // A named function expression can refer to itself by name from a scope only it can see
            var funcEnv = new DeclarativeEnvironment(env);
            ScriptFunction fn = CreateFunction(fe.Name.Name, fe.Params, fe.Body, fe.Span, funcEnv, FunctionKind.Normal);
            Binding self = funcEnv.CreateBinding(fe.Name.Name, fn, mutable: false, initialized: true);
            self.Deletable = true; // marks "assignments are silently ignored in sloppy code"
            return fn;
        }

        // ------------------------------------------------------------------ members and calls

        // Evaluates member accesses and calls, threading the "this" value for method calls and the
        // short-circuit flag for optional chains (a?.b.c stops at a null "a" without evaluating the rest).
        private JsValue EvaluateChainPart(Expression expression, Environment env, out JsValue thisValue, out bool shortCircuited)
        {
            thisValue = JsValue.Undefined;
            shortCircuited = false;

            if (expression is MemberExpression m)
            {
                JsValue obj = EvaluateChainPart(m.Object, env, out _, out shortCircuited);
                if (shortCircuited) return JsValue.Undefined;
                if (m.Optional && obj.IsNullish)
                {
                    shortCircuited = true;
                    return JsValue.Undefined;
                }

                thisValue = obj;
                if (m.Computed)
                {
                    JsValue key = Evaluate(m.Property, env);
                    return GetMember(obj, key, m);
                }
                return GetProperty(obj, ((Identifier)m.Property).Name, m);
            }

            if (expression is CallExpression c)
            {
                JsValue callee;
                JsValue calleeThis;
                if (c.Callee is Identifier id)
                {
                    callee = GetIdentifierForCall(id.Name, env, out calleeThis);
                }
                else
                {
                    callee = EvaluateChainPart(c.Callee, env, out calleeThis, out shortCircuited);
                    if (shortCircuited) return JsValue.Undefined;
                }
                if (c.Optional && callee.IsNullish)
                {
                    shortCircuited = true;
                    return JsValue.Undefined;
                }

                JsValue[] args = EvaluateArguments(c.Arguments, env);
                if (!callee.IsObject || callee.AsObject is not JsFunction fn)
                {
                    throw Realm.TypeError($"{Describe(c.Callee)} is not a function");
                }
                SetPosition(c);
                return fn.Call(calleeThis, args);
            }

            if (expression is ChainExpression inner)
            {
                // Parenthesised chain: (a?.b).c -- the inner short-circuit doesn't propagate outwards
                JsValue v = EvaluateChainPart(inner.Expression, env, out thisValue, out bool innerShort);
                return innerShort ? JsValue.Undefined : v;
            }

            return Evaluate(expression, env);
        }

        private JsValue[] EvaluateArguments(IReadOnlyList<Expression> arguments, Environment env)
        {
            if (arguments.Count == 0) return Array.Empty<JsValue>();
            bool hasSpread = false;
            foreach (Expression a in arguments)
            {
                if (a is SpreadElement)
                {
                    hasSpread = true;
                    break;
                }
            }

            if (!hasSpread)
            {
                var values = new JsValue[arguments.Count];
                for (int i = 0; i < values.Length; i++) values[i] = Evaluate(arguments[i], env);
                return values;
            }

            var list = new List<JsValue>();
            foreach (Expression a in arguments)
            {
                if (a is SpreadElement spread) list.AddRange(IterateValues(Evaluate(spread.Argument, env), spread.Argument));
                else list.Add(Evaluate(a, env));
            }
            return list.ToArray();
        }

        private JsValue EvaluateNew(NewExpression ne, Environment env)
        {
            JsValue callee = Evaluate(ne.Callee, env);
            JsValue[] args = EvaluateArguments(ne.Arguments, env);
            if (!callee.IsObject || callee.AsObject is not JsFunction fn || !fn.IsConstructor)
            {
                throw Realm.TypeError($"{Describe(ne.Callee)} is not a constructor");
            }
            SetPosition(ne);
            return fn.Construct(args, fn);
        }

        // obj[key]: integer keys on arrays skip the string conversion.
        private JsValue GetMember(JsValue obj, JsValue key, Node site)
        {
            if (key.IsNumber && obj.IsObject && obj.AsObject is JsArray array)
            {
                double d = key.AsNumber;
                if (d >= 0 && d < uint.MaxValue && d == Math.Floor(d)) return array.GetIndex((uint)d);
            }
            if (obj.IsNullish) ThrowNullishRead(obj, TypeConverter.ToPropertyKey(Realm, key), site);
            return GetProperty(obj, TypeConverter.ToPropertyKey(Realm, key), site);
        }

        private JsValue GetProperty(JsValue obj, string key, Node site)
        {
            switch (obj.Type)
            {
                case JsValueType.Object:
                    return obj.AsObject.Get(key, obj);
                case JsValueType.String:
                {
                    string s = obj.AsString;
                    if (key == "length") return s.Length;
                    if (TypeConverter.TryGetArrayIndex(key, out uint index) && index < s.Length) return s[(int)index].ToString();
                    return Realm.StringPrototype.Get(key, obj);
                }
                case JsValueType.Number:
                    return Realm.NumberPrototype.Get(key, obj);
                case JsValueType.Boolean:
                    return Realm.BooleanPrototype.Get(key, obj);
                case JsValueType.Symbol:
                    return Realm.SymbolPrototype.Get(key, obj);
                default:
                    ThrowNullishRead(obj, key, site);
                    return JsValue.Undefined;
            }
        }

        private void ThrowNullishRead(JsValue obj, string key, Node site)
        {
            SetPosition(site);
            throw Realm.TypeError($"Cannot read properties of {TypeConverter.ToStringNoObjects(obj)} (reading '{JsSymbol.DisplayKey(key)}')");
        }

        private void PutProperty(JsValue obj, string key, JsValue value, Node site)
        {
            if (obj.IsObject)
            {
                if (!obj.AsObject.Set(key, value, obj) && _strict)
                {
                    throw Realm.TypeError($"Cannot assign to read only property '{key}' of object");
                }
                return;
            }
            if (obj.IsNullish)
            {
                SetPosition(site);
                throw Realm.TypeError($"Cannot set properties of {TypeConverter.ToStringNoObjects(obj)} (setting '{JsSymbol.DisplayKey(key)}')");
            }
            // Primitives: a setter on the prototype still runs; otherwise the write is dropped (TypeError in strict code)
            JsObject proto = obj.IsString ? Realm.StringPrototype : obj.IsNumber ? Realm.NumberPrototype : obj.IsSymbol ? Realm.SymbolPrototype : Realm.BooleanPrototype;
            PropertyDescriptor? desc = proto.FindProperty(key);
            if (desc is { IsAccessor: true, Setter: not null })
            {
                desc.Setter.Call(obj, new[] { value });
                return;
            }
            if (_strict) throw Realm.TypeError($"Cannot create property '{JsSymbol.DisplayKey(key)}' on {TypeConverter.TypeOf(obj)} '{(obj.IsSymbol ? obj.AsSymbol.ToString() : TypeConverter.ToStringNoObjects(obj))}'");
        }

        private void PutMember(JsValue obj, JsValue key, JsValue value, Node site)
        {
            if (key.IsNumber && obj.IsObject && obj.AsObject is JsArray array)
            {
                double d = key.AsNumber;
                if (d >= 0 && d < uint.MaxValue - 1 && d == Math.Floor(d))
                {
                    if (!array.SetIndex((uint)d, value) && _strict) throw Realm.TypeError($"Cannot assign to read only property '{d}' of object");
                    return;
                }
            }
            PutProperty(obj, TypeConverter.ToPropertyKey(Realm, key), value, site);
        }

        // ------------------------------------------------------------------ assignment

        private JsValue EvaluateAssignment(AssignmentExpression asg, Environment env)
        {
            if (asg.Operator == AssignmentOperator.Assign)
            {
                switch (asg.Target)
                {
                    case Identifier id:
                    {
                        JsValue value = EvaluateNamed(asg.Value, env, id.Name);
                        SetIdentifier(id.Name, value, env, _strict);
                        return value;
                    }
                    case MemberExpression m:
                    {
                        JsValue obj = Evaluate(m.Object, env);
                        JsValue key = m.Computed ? Evaluate(m.Property, env) : ((Identifier)m.Property).Name;
                        JsValue value = Evaluate(asg.Value, env);
                        PutMember(obj, key, value, m);
                        return value;
                    }
                    default:
                        throw Realm.SyntaxError("Invalid left-hand side in assignment");
                }
            }

            // Compound and logical assignment: read once, combine, write back
            switch (asg.Target)
            {
                case Identifier id:
                {
                    JsValue current = GetIdentifier(id.Name, env);
                    if (TryShortCircuit(asg.Operator, current)) return current;
                    JsValue value = CombineAssignment(asg, current, env, id.Name);
                    SetIdentifier(id.Name, value, env, _strict);
                    return value;
                }
                case MemberExpression m:
                {
                    JsValue obj = Evaluate(m.Object, env);
                    JsValue key = m.Computed ? Evaluate(m.Property, env) : ((Identifier)m.Property).Name;
                    JsValue current = GetMember(obj, key, m);
                    if (TryShortCircuit(asg.Operator, current)) return current;
                    JsValue value = CombineAssignment(asg, current, env, null);
                    PutMember(obj, key, value, m);
                    return value;
                }
                default:
                    throw Realm.SyntaxError("Invalid left-hand side in assignment");
            }
        }

        private static bool TryShortCircuit(AssignmentOperator op, JsValue current) => op switch
        {
            AssignmentOperator.LogicalAndAssign => !TypeConverter.ToBoolean(current),
            AssignmentOperator.LogicalOrAssign => TypeConverter.ToBoolean(current),
            AssignmentOperator.NullishAssign => !current.IsNullish,
            _ => false
        };

        private JsValue CombineAssignment(AssignmentExpression asg, JsValue current, Environment env, string? name)
        {
            if (asg.Operator is AssignmentOperator.LogicalAndAssign or AssignmentOperator.LogicalOrAssign or AssignmentOperator.NullishAssign)
            {
                return name != null ? EvaluateNamed(asg.Value, env, name) : Evaluate(asg.Value, env);
            }
            JsValue right = Evaluate(asg.Value, env);
            BinaryOperator op = asg.Operator switch
            {
                AssignmentOperator.AddAssign => BinaryOperator.Add,
                AssignmentOperator.SubtractAssign => BinaryOperator.Subtract,
                AssignmentOperator.MultiplyAssign => BinaryOperator.Multiply,
                AssignmentOperator.DivideAssign => BinaryOperator.Divide,
                AssignmentOperator.ModuloAssign => BinaryOperator.Modulo,
                AssignmentOperator.ExponentAssign => BinaryOperator.Exponent,
                AssignmentOperator.LeftShiftAssign => BinaryOperator.LeftShift,
                AssignmentOperator.RightShiftAssign => BinaryOperator.RightShift,
                AssignmentOperator.UnsignedRightShiftAssign => BinaryOperator.UnsignedRightShift,
                AssignmentOperator.BitwiseAndAssign => BinaryOperator.BitwiseAnd,
                AssignmentOperator.BitwiseOrAssign => BinaryOperator.BitwiseOr,
                _ => BinaryOperator.BitwiseXor
            };
            return Operators.Binary(Realm, op, current, right);
        }

        // Plain assignment to a target (used by for-in/for-of with expression targets).
        private void AssignTo(Expression target, JsValue value, Environment env)
        {
            switch (target)
            {
                case Identifier id:
                    SetIdentifier(id.Name, value, env, _strict);
                    break;
                case MemberExpression m:
                {
                    JsValue obj = Evaluate(m.Object, env);
                    JsValue key = m.Computed ? Evaluate(m.Property, env) : ((Identifier)m.Property).Name;
                    PutMember(obj, key, value, m);
                    break;
                }
                default:
                    throw Realm.SyntaxError("Invalid assignment target");
            }
        }

        // ------------------------------------------------------------------ unary and update

        private JsValue EvaluateUnary(UnaryExpression un, Environment env)
        {
            switch (un.Operator)
            {
                case UnaryOperator.Typeof:
                    if (un.Argument is Identifier id)
                    {
                        // typeof on an undeclared name is "undefined", not a ReferenceError
                        return TryGetIdentifier(id.Name, env, out JsValue v) ? TypeConverter.TypeOf(v) : "undefined";
                    }
                    return TypeConverter.TypeOf(Evaluate(un.Argument, env));

                case UnaryOperator.Delete:
                    return EvaluateDelete(un.Argument, env);

                case UnaryOperator.Void:
                    Evaluate(un.Argument, env);
                    return JsValue.Undefined;

                case UnaryOperator.LogicalNot:
                    return !TypeConverter.ToBoolean(Evaluate(un.Argument, env));

                case UnaryOperator.Minus:
                    return -TypeConverter.ToNumber(Realm, Evaluate(un.Argument, env));

                case UnaryOperator.Plus:
                    return TypeConverter.ToNumber(Realm, Evaluate(un.Argument, env));

                case UnaryOperator.BitwiseNot:
                    return ~TypeConverter.ToInt32(TypeConverter.ToNumber(Realm, Evaluate(un.Argument, env)));

                default:
                    throw new NotSupportedException(un.Operator.ToString());
            }
        }

        private JsValue EvaluateDelete(Expression target, Environment env)
        {
            switch (target)
            {
                case MemberExpression m:
                {
                    JsValue obj = Evaluate(m.Object, env);
                    string key = m.Computed ? TypeConverter.ToPropertyKey(Realm, Evaluate(m.Property, env)) : ((Identifier)m.Property).Name;
                    if (obj.IsNullish) throw Realm.TypeError($"Cannot convert {TypeConverter.ToStringNoObjects(obj)} to object");
                    if (!obj.IsObject) return true;
                    bool deleted = obj.AsObject.Delete(key);
                    if (!deleted && _strict) throw Realm.TypeError($"Cannot delete property '{key}' of {ValueInspector.Inspect(obj, 0)}");
                    return deleted;
                }
                case ChainExpression chain:
                    return EvaluateDelete(chain.Expression, env);
                case Identifier id:
                {
                    if (_strict) throw Realm.SyntaxError("Delete of an unqualified identifier in strict mode.");
                    for (Environment? e = env; e != null; e = e.Outer)
                    {
                        if (!e.HasBinding(id.Name)) continue;
                        return e switch
                        {
                            ObjectEnvironment o => o.BindingObject.Delete(id.Name),
                            DeclarativeEnvironment => false, // declared variables can't be deleted
                            _ => false
                        };
                    }
                    return true;
                }
                default:
                    Evaluate(target, env);
                    return true;
            }
        }

        private JsValue EvaluateUpdate(UpdateExpression up, Environment env)
        {
            double delta = up.Operator == UpdateOperator.Increment ? 1 : -1;
            switch (up.Argument)
            {
                case Identifier id:
                {
                    JsValue current = GetIdentifier(id.Name, env);
                    double old = current.IsNumber ? current.AsNumber : TypeConverter.ToNumber(Realm, current);
                    double updated = old + delta;
                    SetIdentifier(id.Name, updated, env, _strict);
                    return up.Prefix ? updated : old;
                }
                case MemberExpression m:
                {
                    JsValue obj = Evaluate(m.Object, env);
                    JsValue key = m.Computed ? Evaluate(m.Property, env) : ((Identifier)m.Property).Name;
                    double old = TypeConverter.ToNumber(Realm, GetMember(obj, key, m));
                    double updated = old + delta;
                    PutMember(obj, key, updated, m);
                    return up.Prefix ? updated : old;
                }
                default:
                    throw Realm.SyntaxError("Invalid left-hand side expression in update operation");
            }
        }

        // ------------------------------------------------------------------ literals

        private JsValue EvaluateArray(ArrayExpression arr, Environment env)
        {
            var items = new List<JsValue>(arr.Elements.Count);
            foreach (Expression? element in arr.Elements)
            {
                if (element == null) items.Add(JsArray.Hole);
                else if (element is SpreadElement spread) items.AddRange(IterateValues(Evaluate(spread.Argument, env), spread.Argument));
                else items.Add(Evaluate(element, env));
            }
            return Realm.CreateArray(items);
        }

        private JsValue EvaluateObject(ObjectExpression obj, Environment env)
        {
            JsObject result = Realm.CreateObject();
            foreach (Node member in obj.Properties)
            {
                if (member is SpreadElement spread)
                {
                    JsValue source = Evaluate(spread.Argument, env);
                    if (source.IsNullish) continue;
                    JsObject src = TypeConverter.ToObject(Realm, source);
                    foreach (string key in src.OwnKeys().ToList())
                    {
                        if (src.GetOwnProperty(key) is { Enumerable: true }) result.DefineOwnProperty(key, new PropertyDescriptor(src.Get(key)));
                    }
                    continue;
                }

                var p = (Property)member;
                string name = PropertyKeyName(p, env);
                string fnName = JsSymbol.IsSymbolKey(name) && JsSymbol.FromKey(name) is { } keySymbol ? keySymbol.FunctionName : name;

                switch (p.Kind)
                {
                    case PropertyKind.Init when p.Method:
                    {
                        var fe = (FunctionExpression)p.Value;
                        ScriptFunction method = CreateFunction(fnName, fe.Params, fe.Body, fe.Span, env, FunctionKind.Method);
                        result.DefineOwnProperty(name, new PropertyDescriptor(method));
                        break;
                    }
                    case PropertyKind.Init:
                    {
                        // { __proto__: x } sets the prototype (only the literal, non-computed, non-shorthand form)
                        if (name == "__proto__" && !p.Computed && !p.Shorthand)
                        {
                            JsValue proto = Evaluate(p.Value, env);
                            if (proto.IsObject) result.Prototype = proto.AsObject;
                            else if (proto.IsNull) result.Prototype = null;
                            break;
                        }
                        JsValue value = EvaluateNamed(p.Value, env, fnName);
                        result.DefineOwnProperty(name, new PropertyDescriptor(value));
                        break;
                    }
                    case PropertyKind.Get:
                    case PropertyKind.Set:
                    {
                        var fe = (FunctionExpression)p.Value;
                        string accessorName = (p.Kind == PropertyKind.Get ? "get " : "set ") + fnName;
                        ScriptFunction accessor = CreateFunction(accessorName, fe.Params, fe.Body, fe.Span, env, FunctionKind.Method);
                        PropertyDescriptor? existing = result.GetOwnProperty(name);
                        JsFunction? getter = p.Kind == PropertyKind.Get ? accessor : existing is { IsAccessor: true } ? existing.Getter : null;
                        JsFunction? setter = p.Kind == PropertyKind.Set ? accessor : existing is { IsAccessor: true } ? existing.Setter : null;
                        result.DefineOwnProperty(name, new PropertyDescriptor(getter, setter, PropertyFlags.Enumerable | PropertyFlags.Configurable));
                        break;
                    }
                }
            }
            return result;
        }

        private string PropertyKeyName(Property p, Environment env)
        {
            if (p.Computed) return TypeConverter.ToPropertyKey(Realm, Evaluate(p.Key, env));
            return p.Key switch
            {
                Identifier id => id.Name,
                StringLiteral s => s.Value,
                NumberLiteral n => NumberFormatter.ToJsString(n.Value),
                _ => TypeConverter.ToPropertyKey(Realm, Evaluate(p.Key, env))
            };
        }

        private JsValue EvaluateTemplate(TemplateLiteral tpl, Environment env)
        {
            if (tpl.Expressions.Count == 0) return tpl.Quasis[0].Cooked;
            var sb = new System.Text.StringBuilder(tpl.Quasis[0].Cooked);
            for (int i = 0; i < tpl.Expressions.Count; i++)
            {
                sb.Append(TypeConverter.ToString(Realm, Evaluate(tpl.Expressions[i], env)));
                sb.Append(tpl.Quasis[i + 1].Cooked);
            }
            return sb.ToString();
        }

        private JsValue EvaluateTaggedTemplate(TaggedTemplateExpression tagged, Environment env)
        {
            JsValue tag = EvaluateChainPart(tagged.Tag, env, out JsValue thisValue, out _);
            if (!tag.IsObject || tag.AsObject is not JsFunction fn) throw Realm.TypeError($"{Describe(tagged.Tag)} is not a function");

            // The strings array is created once per call site and reused, as the spec requires
            if (!_cache.TryGetValue(tagged, out object? cached))
            {
                JsArray strings = Realm.CreateArray(tagged.Quasi.Quasis.Select(q => (JsValue)q.Cooked));
                JsArray raw = Realm.CreateArray(tagged.Quasi.Quasis.Select(q => (JsValue)q.Raw));
                raw.Extensible = false;
                strings.DefineData("raw", raw, PropertyFlags.None);
                strings.Extensible = false;
                cached = strings;
                _cache[tagged] = cached;
            }

            var args = new JsValue[tagged.Quasi.Expressions.Count + 1];
            args[0] = (JsArray)cached;
            for (int i = 0; i < tagged.Quasi.Expressions.Count; i++) args[i + 1] = Evaluate(tagged.Quasi.Expressions[i], env);
            SetPosition(tagged);
            return fn.Call(thisValue, args);
        }
    }
}
