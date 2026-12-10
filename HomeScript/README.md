# HomeScript

A JavaScript engine written from scratch in C#, for the HomeNet browser and, later, an IDE. It has no dependencies
on WPF or HomeNet: the browser will reference it, not the other way round.

## Layout

| Project | What it is |
| --- | --- |
| `src/HomeScript.Core` | Lexer, parser, AST and diagnostics. Plain `net10.0`, no dependencies. |
| `src/HomeScript.Runtime` | Tree-walking interpreter, values, objects, built-ins and the `JsEngine` host API. |
| `src/HomeScript.Cli` | The `homescript` command-line tool. |
| `tests/HomeScript.Tests` | xUnit tests. |

Inside Core:

- `Text/`: `SourceText` (source plus line table) and `TextSpan` / `SourceLocation`
- `Diagnostics/`: `Diagnostic`, `DiagnosticBag` and the stable `HS1xxx` (lexer) / `HS2xxx` (parser) codes
- `Lexing/`: `Lexer`, `Token`, `TokenKind`, comments
- `Syntax/`: `Ast.cs` (immutable records, ESTree-style), `Parser`, `AstPrinter`

## Running scripts

```csharp
var engine = new JsEngine(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(2) });
engine.ConsoleOutput = (level, text) => myConsole.Add(text);
engine.SetGlobal("hostAdd", engine.CreateFunction("hostAdd", (self, args) => args[0].AsNumber + args[1].AsNumber, 2));

JsValue v = engine.Evaluate("hostAdd(2, 3) * 2", "page.js");   // 10
JsValue fn = engine.GetGlobal("onClick");
engine.Call(fn, JsValue.Undefined, engine.CreateObject());      // call back into script
```

Errors the host sees:

- `ScriptSyntaxException`: the source didn't parse (all diagnostics attached)
- `JavaScriptException`: an uncaught `throw`; `JsEngine.FormatUncaught(ex)` gives `Uncaught TypeError: ...` plus the JS stack
- `ExecutionLimitException`: the script hit `MaxSteps`, `Timeout` or the `CancellationToken`. Scripts cannot catch
  this, and their `finally` blocks don't run, so a runaway script stops at once.

Deep recursion throws a normal, catchable `RangeError: Maximum call stack size exceeded` (`MaxCallDepth`, default
1000, plus a native stack check). The interpreter recurses on the C# stack, so hosts should run scripts on a thread
with a large stack (the CLI uses 256 MB).

## Parsing only

```csharp
ParseResult result = Parser.Parse(scriptText, "app.js");
foreach (Diagnostic d in result.Diagnostics)
    Console.WriteLine(d.Format(result.Source));   // app.js(3,14): error HS2002: ')' expected ...
Program program = result.Program;                  // always returned, even with errors
```

Every node has a `Span`; `result.Source.GetLocation(node.Span.Start)` gives line and column. `result.Tokens` and
`result.Comments` are kept for editor features such as colouring and folding.

## CLI

```
homescript tokens app.js        token stream with line:column
homescript ast app.js           indented syntax tree (--compact for one line)
homescript ast -e "a + b * c"   same, for inline code
homescript check app.js         syntax errors only, exit code 1 if any
homescript run app.js           execute a script (--timeout ms, --max-steps n)
homescript run a.js b.js c.js   several scripts sharing one global object, like <script> tags, then timers
                                (--time prints parse/run times, --virtual-time fires timers without waiting)
homescript run -e "console.log(1 + 1)"
homescript repl                 evaluate as you type (multi-line input; --ast prints trees instead)
```

Exit codes: 0 success, 1 syntax error or uncaught exception, 2 usage error, 3 stopped by a limit.

## What the parser handles (milestone 1)

ES5 in full, plus `let`/`const`, arrow functions, default and rest parameters, template literals (tagged too),
spread in calls/arrays/objects, shorthand properties and methods, computed keys, `**`, `??`, `?.`, logical
assignment, `for-of`, optional catch binding, numeric separators, and Annex B bits browsers still see
(legacy octal, `<!--` comments). Automatic semicolon insertion follows the spec, including the restricted
productions.

Not yet supported (reported as a diagnostic, then skipped so parsing continues): classes, destructuring,
generators, `async`/`await`, `import`/`export`.

Error recovery: the parser never throws on bad input. It reports a diagnostic, leaves an `ErrorStatement` or
`ErrorExpression`, resynchronises and keeps going, so one typo doesn't hide later problems. Absurdly deep nesting
stops with a diagnostic instead of overflowing the stack.

## What the interpreter handles (milestone 2)

Everything the parser accepts: var/let/const with hoisting and the temporal dead zone,
per-iteration `let` bindings in loops, closures, `this` binding rules (sloppy and strict), `new` with prototypes
and `instanceof`, getters/setters, property attributes, sparse arrays, `arguments`, default/rest parameters,
spread, labels, `switch`, `try`/`catch`/`finally` (including `finally` overriding `return`), `with`, optional
chaining, logical assignment, tagged templates, `new Function(...)`, and spec-accurate number formatting and
type coercion.

## Built-ins (milestone 3)

- **ES5 in full and the common ES2015+ library**: `Object` (all statics, `__proto__`, `__defineGetter__` and
  friends, integrity levels), `Function`, `Array` (every prototype method including `flat`, `findLast`, `toSorted`,
  `with`; species-aware), `String` (every method including `padStart`, `replaceAll`, `normalize`, `at`, the HTML
  methods), `Number` (exact `toFixed`/`toExponential`/`toPrecision`, radix `toString`), `Boolean`, `Math`, `JSON`
  (parse with reviver, stringify with replacer/indent/`toJSON`, cycle detection), `Date` (spec time maths, local
  time via `TimeZoneInfo`, ISO and legacy `Date.parse` formats), the `Error` family plus `AggregateError` and
  `Error.captureStackTrace`, URI functions, `escape`/`unescape`, `Reflect`, `globalThis`.
- **Symbol**: a real primitive type, the registry (`Symbol.for`/`keyFor`) and the well-known symbols, with
  `@@iterator`, `@@toPrimitive`, `@@hasInstance`, `@@toStringTag`, `@@species` and the regex symbols honoured.
- **Iterators**: the full protocol. `for-of`, spread and `Array.from` use it (with fast paths for plain arrays and
  strings) and close iterators on `break`, `return` and `throw`.
- **RegExp**: JS patterns are translated to .NET `Regex` (`RegExpTranslator`): ASCII `\d \w \s`, JS `\b`, JS line
  terminators for `.`/`^`/`$`, flags `dgimsuy`, named groups, backreferences to groups that haven't matched,
  lookbehind, `\u{...}` and `\p{...}`, Annex B escapes, sticky matching. Compiled programs are cached and every
  match has a 5 second timeout so a catastrophic pattern can't hang a tab. `exec`, `test`, `match`, `matchAll`,
  `replace` (with `$<name>` and function replacers), `search`, `split` and the legacy `RegExp.$1` statics.
- **Promise** with a spec job queue: `then`/`catch`/`finally`, `resolve`, `reject`, `all`, `allSettled`, `any`,
  `race`, `withResolvers`, `try`. Jobs run when the outermost host call returns (`Evaluate`, `Call`), so the host
  never has to pump them. Unhandled rejections are reported as `Uncaught (in promise) ...` through
  `ConsoleOutput`, or through `Realm.UnhandledRejection` if the host sets it.
- **Collections**: `Map`, `Set` (with the ES2025 set methods), `WeakMap`, `WeakSet`, `WeakRef`, `Map.groupBy` and
  `Object.groupBy`. Iteration survives deletes and inserts during the loop.
- **Binary data**: `ArrayBuffer`, `DataView` and the nine typed arrays (`Uint8Array` ... `Float64Array`), with the
  `%TypedArray%` methods.

Known gaps: no `Proxy`, `BigInt` or `Intl` (`toLocaleString` uses the invariant culture); astral characters inside
u-mode character classes are approximated; .NET keeps a capture from an earlier iteration of a repeated group
where JS resets it; `FinalizationRegistry` never calls back. Classes, destructuring, generators and async
functions are still parser-level gaps (bundles compiled to ES5 by Babel, like Jellyfin's, don't need them).

### Bundle smoke run

`samples/stub-dom.js` is a small in-memory DOM (elements, events, style sheets, `location`/`history`, storage, a
`fetch` that answers `{}`) for running real web bundles in the CLI. `samples/report-dom.js` prints what the page
built once the timers go quiet:

```
homescript run samples/stub-dom.js runtime.js 86.js main.js samples/report-dom.js --time --virtual-time
```

The milestone 3 exit test is a 1.4 MB webpack bundle with the same libraries as Jellyfin's web client (React 18,
MUI with Emotion, react-router, TanStack Query, the Jellyfin SDK, date-fns, DOMPurify, core-js, jQuery). It runs to
completion: React renders the MUI login card into `#root`, Emotion inserts 63 CSS rules, and the query fires its
`POST /Users/AuthenticateByName`. Release build, cold start: about 1.5 s in total (parse 0.35 s, module
evaluation and first render 0.6 s, scheduler and effects 0.4 s).

Smoke test: 1,764 npm modules from a local `node_modules` load and run to completion under a tiny CommonJS shim,
with no engine crashes across the 2,300 that parse.

## Roadmap

1. Lexer, parser, AST, diagnostics, CLI
2. Interpreter core: values, scopes, closures, objects and prototypes, exceptions, step/time limits; `homescript run`
3. Built-ins: ES5 library, Symbol, iterators, RegExp, Date, JSON, Math, Promise, Map/Set, typed arrays
4. HomeNet script host: per-tab script thread, event loop, `setTimeout`
5. DOM bindings in HomeNet: `getElementById`, `querySelector`, `textContent`, `innerHTML`, `addEventListener`
