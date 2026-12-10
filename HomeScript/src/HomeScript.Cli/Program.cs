using HomeScript.Diagnostics;
using HomeScript.Lexing;
using HomeScript.Runtime;
using HomeScript.Runtime.Hosting;
using HomeScript.Syntax;
using HomeScript.Text;

namespace HomeScript.Cli
{
    // homescript <command> [file | -e "code"]
    //
    //   tokens   print the token stream with line:column positions
    //   ast      print the syntax tree (indented S-expressions; --compact for one line)
    //   check    report syntax errors only (exit code 1 if any)
    //   run      execute one or more scripts, then timers (--timeout ms, --max-steps n, --time, --virtual-time)
    //   repl     interactive prompt that evaluates each line (--ast prints syntax trees instead)
    internal static class Program
    {
        // The interpreter recurses on the C# stack, so scripts run on a thread with a generous stack.
        private const int ScriptThreadStackSize = 256 * 1024 * 1024;

        private static int Main(string[] args)
        {
            int exitCode = 0;
            var thread = new Thread(() => exitCode = MainCore(args), ScriptThreadStackSize);
            thread.Start();
            thread.Join();
            return exitCode;
        }

        private static int MainCore(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
            {
                PrintUsage();
                return args.Length == 0 ? 2 : 0;
            }

            string command = args[0].ToLowerInvariant();
            string[] rest = args.Skip(1).ToArray();

            try
            {
                return command switch
                {
                    "tokens" => WithSource(rest, Tokens),
                    "ast" => WithSource(rest, source => Ast(source, compact: rest.Contains("--compact"))),
                    "check" => WithSource(rest, Check),
                    "repl" => rest.Contains("--ast") ? AstRepl() : Repl(rest),
                    "run" => Run(rest),
                    _ => Unknown(command)
                };
            }
            catch (IOException ex)
            {
                Console.Error.WriteLine($"homescript: {ex.Message}");
                return 2;
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("HomeScript 0.3 - JavaScript engine for HomeNet");
            Console.WriteLine();
            Console.WriteLine("Usage: homescript <command> [file | -e \"code\"] [options]");
            Console.WriteLine("       homescript run a.js b.js ...   (files share one global, like <script> tags)");
            Console.WriteLine();
            Console.WriteLine("Commands:");
            Console.WriteLine("  tokens   Print the token stream with line:column positions");
            Console.WriteLine("  ast      Print the syntax tree (add --compact for a single line)");
            Console.WriteLine("  check    Report syntax errors (exit code 1 if there are any)");
            Console.WriteLine("  run      Execute a script");
            Console.WriteLine("  repl     Interactive prompt (add --ast to print syntax trees instead)");
            Console.WriteLine();
            Console.WriteLine("Options for run and repl:");
            Console.WriteLine("  --timeout <ms>     Stop a script that runs longer than this");
            Console.WriteLine("  --max-steps <n>    Stop a script after about n statements/iterations/calls");
            Console.WriteLine("  --time             (run) Print parse/run times per file and for the timer loop");
            Console.WriteLine("  --virtual-time     (run) Fire timers without waiting for their delay");
        }

        private static int Unknown(string command)
        {
            Console.Error.WriteLine($"homescript: unknown command '{command}'. Run 'homescript --help'.");
            return 2;
        }

        private static ExecutionLimits ParseLimits(string[] args)
        {
            var limits = new ExecutionLimits();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--timeout" && double.TryParse(args[i + 1], out double ms)) limits.Timeout = TimeSpan.FromMilliseconds(ms);
                if (args[i] == "--max-steps" && long.TryParse(args[i + 1], out long steps)) limits.MaxSteps = steps;
            }
            return limits;
        }

        private static JsEngine CreateEngine(string[] args)
        {
            var engine = new JsEngine(ParseLimits(args));
            engine.ConsoleOutput = (level, text) =>
            {
                if (level == ConsoleLevel.Error || level == ConsoleLevel.Warn)
                {
                    ConsoleColor previous = Console.ForegroundColor;
                    Console.ForegroundColor = level == ConsoleLevel.Error ? ConsoleColor.Red : ConsoleColor.Yellow;
                    Console.Error.WriteLine(text);
                    Console.ForegroundColor = previous;
                }
                else
                {
                    Console.WriteLine(text);
                }
            };
            return engine;
        }

        // run a.js [b.js ...] or run -e "code". Several files share one global object and run in order, like
        // <script> tags: an uncaught error in one file is reported and the next file still runs. Afterwards the
        // timer loop runs until no timers are left. --time prints how long each phase took.
        private static int Run(string[] args)
        {
            List<SourceText>? sources = CollectSources(args);
            if (sources == null) return 2;
            int exitCode = 0;
            bool time = args.Contains("--time");
            JsEngine engine = CreateEngine(args);
            var loop = new EventLoop { VirtualTime = args.Contains("--virtual-time") };
            loop.InstallTimerGlobals(engine);
            bool stoppedByLimit = false;
            loop.OnError = ex =>
            {
                switch (ex)
                {
                    case JavaScriptException js: WriteError(JsEngine.FormatUncaught(js)); exitCode = 1; break;
                    case ScriptSyntaxException syntax: WriteError(syntax.Message); exitCode = 1; break;
                    case ExecutionLimitException limit: WriteError("Stopped: " + limit.Message); stoppedByLimit = true; break;
                    default: throw ex;
                }
            };

            var total = System.Diagnostics.Stopwatch.StartNew();
            foreach (SourceText source in sources)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                ParseResult parsed = Parser.Parse(source);
                double parseMs = watch.Elapsed.TotalMilliseconds;
                if (parsed.HasErrors)
                {
                    PrintDiagnostics(source, parsed.Diagnostics);
                    exitCode = 1;
                    continue;
                }
                watch.Restart();
                int code = Execute(engine, () => engine.Execute(parsed), printResult: false);
                if (time) WriteTiming($"{source.FileName}: parse {parseMs:0} ms, run {watch.Elapsed.TotalMilliseconds:0} ms");
                if (code == 3) return 3;
                if (code != 0) exitCode = code;
            }

            var loopWatch = System.Diagnostics.Stopwatch.StartNew();
            using var stop = new CancellationTokenSource();
            loop.OnError += ex => { if (stoppedByLimit) stop.Cancel(); };
            int fired = loop.RunUntilIdle(stop.Token);
            if (stoppedByLimit) return 3;
            if (time)
            {
                WriteTiming($"timers: {fired} fired, {loopWatch.Elapsed.TotalMilliseconds:0} ms");
                WriteTiming($"total: {total.Elapsed.TotalMilliseconds:0} ms");
            }
            return exitCode;
        }

        private static void WriteTiming(string text)
        {
            ConsoleColor previous = Console.ForegroundColor;
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.Error.WriteLine("[time] " + text);
            Console.ForegroundColor = previous;
        }

        private static List<SourceText>? CollectSources(string[] args)
        {
            var positional = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] is "--timeout" or "--max-steps") i++;
                else if (!args[i].StartsWith("--", StringComparison.Ordinal)) positional.Add(args[i]);
            }
            if (positional.Count >= 2 && positional[0] == "-e") return new List<SourceText> { new SourceText(positional[1], "<eval>") };
            if (positional.Count >= 1 && positional[0] != "-e")
                return positional.Select(path => new SourceText(File.ReadAllText(path), Path.GetFileName(path))).ToList();
            Console.Error.WriteLine("homescript: expected a file name or -e \"code\".");
            return null;
        }

        // Runs script code and reports uncaught errors and limit stops. Exit codes: 0 ok, 1 error, 3 limit.
        private static int Execute(JsEngine engine, Func<JsValue> action, bool printResult)
        {
            try
            {
                JsValue result = action();
                if (printResult)
                {
                    ConsoleColor previous = Console.ForegroundColor;
                    Console.ForegroundColor = ConsoleColor.DarkGray;
                    Console.WriteLine(engine.Inspect(result));
                    Console.ForegroundColor = previous;
                }
                return 0;
            }
            catch (JavaScriptException ex)
            {
                WriteError(JsEngine.FormatUncaught(ex));
                return 1;
            }
            catch (ScriptSyntaxException ex)
            {
                WriteError(ex.Message);
                return 1;
            }
            catch (ExecutionLimitException ex)
            {
                WriteError("Stopped: " + ex.Message);
                return 3;
            }
        }

        private static void WriteError(string text)
        {
            ConsoleColor previous = Console.ForegroundColor;
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine(text);
            Console.ForegroundColor = previous;
        }

        // Resolves "file.js" or "-e code" into a SourceText and runs the action on it.
        private static int WithSource(string[] args, Func<SourceText, int> action)
        {
            var positional = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] is "--timeout" or "--max-steps") i++;
                else if (!args[i].StartsWith("--", StringComparison.Ordinal)) positional.Add(args[i]);
            }
            if (positional.Count >= 2 && positional[0] == "-e")
            {
                return action(new SourceText(positional[1], "<eval>"));
            }
            if (positional.Count >= 1 && positional[0] != "-e")
            {
                string path = positional[0];
                return action(new SourceText(File.ReadAllText(path), Path.GetFileName(path)));
            }
            Console.Error.WriteLine("homescript: expected a file name or -e \"code\".");
            return 2;
        }

        private static int Tokens(SourceText source)
        {
            LexResult result = Lexer.Tokenize(source);
            foreach (Token token in result.Tokens)
            {
                SourceLocation loc = source.GetLocation(token.Span.Start);
                string value = token.Kind switch
                {
                    TokenKind.StringLiteral or TokenKind.NoSubstitutionTemplate or TokenKind.TemplateHead
                        or TokenKind.TemplateMiddle or TokenKind.TemplateTail => "  = " + AstPrinter.Quote((string)token.Value!),
                    TokenKind.NumberLiteral => "  = " + AstPrinter.FormatNumber((double)token.Value!),
                    _ => string.Empty
                };
                string newline = token.NewlineBefore ? "  (after newline)" : string.Empty;
                Console.WriteLine($"{loc,-9} {token.Kind,-24} {Truncate(token.Text)}{value}{newline}");
            }
            foreach (Comment comment in result.Comments)
            {
                Console.WriteLine($"{source.GetLocation(comment.Span.Start),-9} {comment.Kind + "Comment",-24} {Truncate(comment.Text)}");
            }
            return PrintDiagnostics(source, result.Diagnostics);
        }

        private static int Ast(SourceText source, bool compact)
        {
            ParseResult result = Parser.Parse(source);
            Console.WriteLine(AstPrinter.Print(result.Program, pretty: !compact));
            return PrintDiagnostics(source, result.Diagnostics);
        }

        private static int Check(SourceText source)
        {
            ParseResult result = Parser.Parse(source);
            int code = PrintDiagnostics(source, result.Diagnostics);
            if (code == 0) Console.WriteLine($"{source.FileName}: no syntax errors ({result.Program.Body.Count} top-level statements).");
            return code;
        }

        private static int Repl(string[] args)
        {
            Console.WriteLine("HomeScript 0.2. Type JavaScript and press Enter. .exit or Ctrl+C to quit.");
            JsEngine engine = CreateEngine(args);
            var buffer = new System.Text.StringBuilder();
            while (true)
            {
                Console.Write(buffer.Length == 0 ? "> " : "... ");
                string? line = Console.ReadLine();
                if (line == null) return 0;
                if (buffer.Length == 0 && line.Trim() == ".exit") return 0;
                buffer.AppendLine(line);

                var source = new SourceText(buffer.ToString(), "<repl>");
                ParseResult parsed = Parser.Parse(source);
                // Keep reading lines while the input is merely unfinished (open brace, paren or template)
                if (parsed.HasErrors && IsIncomplete(parsed) && line.Trim().Length > 0) continue;
                buffer.Clear();

                if (parsed.HasErrors)
                {
                    PrintDiagnostics(source, parsed.Diagnostics);
                    continue;
                }
                Execute(engine, () => engine.Execute(parsed), printResult: true);
            }
        }

        private static bool IsIncomplete(ParseResult parsed) =>
            parsed.Diagnostics.All(d => d.Span.Start >= parsed.Source.Length - 1 || d.Message.Contains("end of input") || d.Code == Diagnostics.DiagnosticCodes.UnterminatedTemplate || d.Code == Diagnostics.DiagnosticCodes.UnterminatedComment);

        private static int AstRepl()
        {
            Console.WriteLine("HomeScript 0.2 parse REPL. Each line is parsed and its syntax tree printed. .exit to quit.");
            while (true)
            {
                Console.Write("> ");
                string? line = Console.ReadLine();
                if (line == null || line.Trim() == ".exit") return 0;
                if (line.Trim().Length == 0) continue;

                var source = new SourceText(line, "<repl>");
                ParseResult result = Parser.Parse(source);
                Console.WriteLine(AstPrinter.Print(result.Program, pretty: true));
                PrintDiagnostics(source, result.Diagnostics);
            }
        }

        // Prints diagnostics in MSBuild-style "file(line,col): error HS2001: ..." form with a caret under the spot.
        private static int PrintDiagnostics(SourceText source, IReadOnlyList<Diagnostic> diagnostics)
        {
            foreach (Diagnostic d in diagnostics)
            {
                ConsoleColor previous = Console.ForegroundColor;
                Console.ForegroundColor = d.Severity == DiagnosticSeverity.Error ? ConsoleColor.Red : ConsoleColor.Yellow;
                Console.Error.WriteLine(d.Format(source));
                Console.ForegroundColor = previous;

                int lineIndex = source.GetLineIndex(d.Span.Start);
                string lineText = source.GetLineText(lineIndex).Replace('\t', ' ');
                int column = d.Span.Start - source.GetLineStart(lineIndex);
                int width = Math.Max(1, Math.Min(d.Span.Length, lineText.Length - column));
                Console.Error.WriteLine("    " + lineText);
                Console.Error.WriteLine("    " + new string(' ', Math.Min(column, lineText.Length)) + new string('^', width));
            }
            return diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) ? 1 : 0;
        }

        private static string Truncate(string text)
        {
            text = text.Replace("\r", "\\r").Replace("\n", "\\n");
            return text.Length > 40 ? text.Substring(0, 37) + "..." : text;
        }
    }
}
