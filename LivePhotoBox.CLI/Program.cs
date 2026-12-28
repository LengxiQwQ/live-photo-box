using LivePhotoBox.Cli.Commands;
using LivePhotoBox.Cli.Infrastructure;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using System;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;

namespace LivePhotoBox.Cli
{
    internal static class Program
    {
        static async Task<int> Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--internal-insights-flush")
            {
                InsightsUpload.ConfigureContext("Cli", ResolveCliDistribution());
                await InsightsUpload.FlushCliAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
                return 0;
            }
            using var cancellation = new CancellationTokenSource();
            int cancelPressCount = 0;
            ConsoleCancelEventHandler cancelHandler = (_, signal) =>
            {
                if (Interlocked.Increment(ref cancelPressCount) == 1)
                {
                    signal.Cancel = true;
                    cancellation.Cancel();
                    CliConsole.WriteHintLine("Cancelling... press Ctrl+C again to force exit.");
                }
                else
                {
                    signal.Cancel = false;
                }
            };
            Console.CancelKeyPress += cancelHandler;
            // UTF-8 console output (best-effort on headless/non-console handles)
            try { Console.OutputEncoding = Encoding.UTF8; }
            catch (IOException) { }
            CliConsole.EnableVirtualTerminalIfSupported();

            // Fast --version / -v: local-only info, no network or subprocesses.
            // `-v` is a root-level alias; subcommands keep their own `-v` (e.g. merge --verbose).
            if (args.Length == 1 && (args[0] == "--version" || args[0] == "-v"))
            {
                try { VersionInfo.PrintVersion(); }
                finally { Console.CancelKeyPress -= cancelHandler; }
                return 0;
            }

            // Initialize ResourceService — disk .resw first, embedded English fallback
            InitializeResourceService();

            // Initialize logging — CLI logs into its own subdirectory with a `cli` prefix,
            // keeping them distinct from the GUI's `app-*.log` files in the same Logs root.
            LogService.Initialize(subDirectory: "CLI", logFilePrefix: "cli");

            // --info: detailed local environment report (no network, no subprocesses for version info).
            // Mirrors the --version fast path; registered as a global option, not a subcommand.
            // 命令级日志：记录本次调用的完整命令行（可重放）与退出码、总耗时，让日志能还原现场。
            // try/finally：退出前 flush 日志 + 写 CLEAN SHUTDOWN 标记。
            // 没有 finally 这一步，Info 级日志（Scan/Merge 等）要等 5s 后台定时器才写盘，
            // 短命令进程一退出队列就全丢 —— 之前的 cli-*.log 全是 613 字节"空壳"就是这个原因。
            int exitCode = 0;
            var stopwatch = Stopwatch.StartNew();
            try
            {
                LogService.Info($"CLI invoked: {FormatCommandLine(args)}", LogSource.System);

                if (args.Length == 1 && args[0] == "--info")
                {
                    exitCode = await InfoCommand.RunAsync();
                }
                else
                {
                    // Build command tree
                    var scanMeasureCommand = ScanMeasureCommand.Create();
                    scanMeasureCommand.Hidden = true;
                    var coverCommand = CoverCommand.Create();

                    var root = new RootCommand(
                        "Convert images and videos into phone-compatible live photos.\n\n" +
                        "Quick start:\n" +
                        "  lpb protocols                       List what formats are available\n" +
                        "  lpb merge photo.jpg video.mp4       Convert one pair\n" +
                        "  lpb merge -d ./Photos -p huawei -y  Batch convert a folder\n" +
                        "  lpb split photo.jpg                 Split a live photo\n" +
                        "  lpb split ./Photos -y               Batch split a folder\n" +
                        "  lpb repair photo.jpg                Fix live photo metadata\n" +
                        "  lpb repair -d ./Photos -y           Batch fix a folder\n" +
                        "  lpb convert input.mov -o output.mp4 Convert media through Rebuilt Native\n" +
                        "  lpb --info                          Show detailed environment info")
                    {
                        scanMeasureCommand,
                        MergeCommand.Create(),
                        SplitCommand.Create(),
                        RepairCommand.Create(),
                        ConvertCommand.Create(),
                        ProtocolsCommand.Create(),
                        UpdateCommand.Create(),
                        UpdateCommand.CreateUpdate(),
                        InsightsCommand.Create(),
                        coverCommand
                    };

                    // Declare --info so `lpb --help` lists it (the fast path above handles actual invocation).
                    var infoOpt = new Option<bool>("--info") { Description = "Show detailed environment info (build date, runtime, platform, channel, location, native engine)" };
                    root.Add(infoOpt);
                    root.SetAction(async (parseResult, _) =>
                    {
                        if (parseResult.GetValue(infoOpt))
                            return await InfoCommand.RunAsync();
                        PrintParseError(parseResult, root);
                        return 1;
                    });

                    var parseResult = root.Parse(args);
                    if (parseResult.Errors.Count > 0)
                    {
                        PrintParseError(parseResult, root);
                        exitCode = 1;
                    }
                    else
                    {
                        bool shouldFlush = false;
                        try
                        {
                            string command = parseResult.CommandResult.Command.Name;
                            var options = parseResult.CommandResult.Command.Options;
                            bool dryRun = options.OfType<Option<bool>>().Any(option =>
                                option.Name == "--dry-run" && parseResult.GetValue(option));
                            bool variants = options.OfType<Option<bool>>().Any(option =>
                                option.Name == "--all-variants" && parseResult.GetValue(option));
                            bool selected = options.Any(option => option.Name is "--protocol" or "--format" &&
                                parseResult.GetResult(option) is { Implicit: false });
                            bool help = IsHelpArgs(args);
                            bool export = command is "merge" or "split" or "repair" or "convert" or "cover";
                            export &= !help;
                            bool isUpdateCmd = command is "update" or "update-check" && !help;
                            string distribution = ResolveCliDistribution();
                            if ((export && !dryRun) || isUpdateCmd)
                                InsightsUpload.EnsureInitialized("Cli", distribution);
                            else
                                InsightsUpload.ConfigureContext("Cli", distribution);
                            int invocationExitCode;
                            using (LocalInsights.Begin(command, export && !dryRun,
                                variants ? "BatchVariants" : selected || command == "convert" ? "Explicit" :
                                command is "merge" or "split" ? "Default" : "Unknown"))
                            {
                                try
                                {
                                    invocationExitCode = await parseResult.InvokeAsync(cancellationToken: cancellation.Token);
                                    if (!LocalInsights.HasRecordedItems)
                                    {
                                        if (cancellation.IsCancellationRequested) LocalInsights.SetTaskStatus("CancelledBeforeWork");
                                        else if (invocationExitCode != 0 || Environment.ExitCode != 0)
                                            LocalInsights.SetTaskStatus("PreparationFailed");
                                    }
                                }
                                catch (Exception error)
                                {
                                    if (!LocalInsights.HasRecordedItems)
                                        LocalInsights.SetTaskStatus(error is OperationCanceledException
                                            ? "CancelledBeforeWork" : "PreparationFailed");
                                    throw;
                                }
                            }
                            shouldFlush = ((export && !dryRun && LocalInsights.LastBatchRecorded) || isUpdateCmd) &&
                                InsightsUpload.HasSendableRecords();
                            // Command actions in System.CommandLine return 0 even when
                            // they set Environment.ExitCode themselves.
                            exitCode = invocationExitCode != 0
                                ? invocationExitCode
                                : Environment.ExitCode;
                        }
                        catch (Exception ex)
                        {
                            string cmdName = parseResult.CommandResult.Command.Name;
                            bool isDryRun = parseResult.CommandResult.Command.Options.OfType<Option<bool>>().Any(option =>
                                option.Name == "--dry-run" && parseResult.GetValue(option));
                            if (cmdName is "merge" or "split" or "repair" or "convert" or "cover"
                                && ex is not OperationCanceledException && !isDryRun)
                                InsightsUpload.QueueDiagnostic("CLI", LocalInsights.Describe(ex, "Command"));
                            OnUnhandledException(ex, args);
                            exitCode = 1;
                            bool failedExport = cmdName is "merge" or "split" or "repair" or "convert" or "cover" &&
                                !IsHelpArgs(args) && !isDryRun;
                            bool failedUpdate = cmdName is "update" or "update-check" && !IsHelpArgs(args);
                            shouldFlush = (failedExport || failedUpdate) && InsightsUpload.HasSendableRecords();
                        }
                        if (shouldFlush) InsightsUpload.TryStartCliFlush();
                    }
                }
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
                // 收尾 flush：命令级退出信息写盘 + CLEAN SHUTDOWN 标记。--version 快路径未初始化日志，此处无副作用。
                LogService.Info($"CLI exit code: {exitCode}, elapsed: {stopwatch.Elapsed.TotalSeconds:F2}s", LogSource.System);
                LogService.MarkCleanShutdown();
            }
            return exitCode;
        }

        // 解析错误（未知选项/命令、缺参数、参数类型不对、位置参数过多等）→ 一行错误 + 可能的
        // "Did you mean" 建议 + 帮助提示。不再整篇打印帮助。
        internal static void PrintParseError(ParseResult parseResult, RootCommand root)
        {
            Command activeCommand = parseResult.CommandResult?.Command ?? root;
            bool isRoot = ReferenceEquals(activeCommand, root);

            // Walk CommandResult parent chain so nested subcommands print e.g. "lpb insights status --help".
            var pathParts = new List<string>();
            for (var cur = parseResult.CommandResult; cur != null && !ReferenceEquals(cur.Command, root); cur = cur.Parent as CommandResult)
            {
                if (!string.IsNullOrEmpty(cur.Command.Name))
                    pathParts.Add(cur.Command.Name);
            }
            pathParts.Reverse();
            string commandPath = pathParts.Count == 0 ? "lpb" : "lpb " + string.Join(" ", pathParts);

            static IEnumerable<string> CollectOptionNames(Command cmd) =>
                cmd.Options.SelectMany(o => o.Aliases.Append(o.Name));

            string[] helpOptions = ["-h", "-?", "/?", "--help"];
            string[] rootBuiltInOptions = ["-h", "-?", "/?", "--help", "--version", "-v"];
            var scopedOptionAliases = (isRoot
                ? CollectOptionNames(root).Concat(rootBuiltInOptions)
                : CollectOptionNames(activeCommand).Concat(helpOptions))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var allOptionAliases = CollectOptionNames(root)
                .Concat(root.Subcommands.SelectMany(CollectOptionNames))
                .Concat(rootBuiltInOptions)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var scopedSet = new HashSet<string>(scopedOptionAliases, StringComparer.Ordinal);

            // Collect tokens consumed as values of recognized options (e.g. `-o -out`, `--key-timestamp -1.5`)
            // so option values starting with `-` are never misreported as unknown options, while unknown flags
            // swallowed by positional arguments (e.g. `merge --key-timestamp -1.5 --bogus-flag`) ARE caught.
            var boundOptionValueTokens = new HashSet<Token>();
            if (parseResult.CommandResult != null)
            {
                foreach (var child in parseResult.CommandResult.Children)
                {
                    if (child is OptionResult optResult)
                    {
                        foreach (var tok in optResult.Tokens)
                            boundOptionValueTokens.Add(tok);
                    }
                }
            }

            var candidateUnknowns = new List<string>();
            foreach (var tok in parseResult.Tokens.TakeWhile(t => t.Value != "--"))
            {
                if (boundOptionValueTokens.Contains(tok))
                    continue;
                string rawToken = tok.Value;
                if (rawToken.StartsWith('-')
                    && rawToken.Length > 1
                    && !scopedSet.Contains(rawToken)
                    && !double.TryParse(rawToken, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))
                {
                    candidateUnknowns.Add(rawToken);
                }
            }
            var unknownOptions = candidateUnknowns.Distinct(StringComparer.Ordinal).ToList();

            if (unknownOptions.Count > 0)
            {
                string[] suggestionPool = isRoot ? allOptionAliases : scopedOptionAliases;
                foreach (var opt in unknownOptions)
                    CliConsole.WriteErrorLine($"Error: Unknown option '{opt}'.{CliConsole.DidYouMean(opt, suggestionPool)}");
            }
            else
            {
                var messages = parseResult.Errors.Select(e => e.Message).ToList();
                // "Required command was not provided." 在已有更具体的"无法识别的命令/参数"错误时是纯噪音
                if (messages.Any(m => m.Contains("Unrecognized command or argument", StringComparison.Ordinal)))
                    messages.RemoveAll(m => m == "Required command was not provided.");

                string[] subcommandNames = activeCommand.Subcommands.Where(s => !s.Hidden).Select(s => s.Name).ToArray();
                if (messages.Count == 0 && subcommandNames.Length > 0)
                    messages.Add("Required command was not provided.");

                foreach (var raw in messages)
                {
                    string message = raw.Replace(" as expected type 'System.Int32'", " as a whole number");
                    if (message == "Required command was not provided.")
                    {
                        message = subcommandNames.Length > 0
                            ? $"No command specified. Try: {string.Join(", ", subcommandNames)}"
                            : "No command specified. Try: convert, merge, split, repair, protocols, update";
                    }
                    string? token = ExtractQuotedToken(message);
                    string suggestion = "";
                    if (token != null && !scopedSet.Contains(token))
                    {
                        suggestion = token.StartsWith('-')
                            ? CliConsole.DidYouMean(token, isRoot ? allOptionAliases : scopedOptionAliases)
                            : CliConsole.DidYouMean(token, subcommandNames);
                    }
                    CliConsole.WriteErrorLine($"Error: {message}{suggestion}");
                }
            }
            CliConsole.WriteHintLine($"Run '{commandPath} --help' to see usage and options.");
        }

        private static string? ExtractQuotedToken(string message)
        {
            var match = Regex.Match(message, "'([^']*)'");
            return match.Success ? match.Groups[1].Value : null;
        }

        // 未处理异常（命令处理器抛出的、未被内部 catch 捕获的）→ 记录进日志（含堆栈）+ 输出到 stderr。
        // 退出码由异常处理器中间件置 1；随后 Main 的 finally 会再写一条退出码日志 + CLEAN SHUTDOWN。
        private static void OnUnhandledException(Exception exception, string[] args)
        {
            LogService.Error($"Unhandled CLI exception: {exception}", exception, LogSource.System);
            if (exception is RebuiltPipelineNotReadyException rebuilt)
            {
                string rebuiltMessage = rebuilt.Message;
                if (args.Contains("--json", StringComparer.OrdinalIgnoreCase))
                {
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        status = "failed",
                        errorCode = "rebuilt_not_ready",
                        operation = rebuilt.Operation,
                        error = rebuiltMessage
                    }));
                }
                else
                {
                    CliConsole.WriteErrorLine($"Error: {rebuiltMessage}");
                }
                return;
            }
            string message = exception switch
            {
                FileNotFoundException e => $"File not found: {e.FileName ?? e.Message}",
                DirectoryNotFoundException e => $"Directory not found: {e.Message}",
                UnauthorizedAccessException e => $"Access denied: {e.Message}",
                IOException e => $"I/O error: {e.Message}",
                ArgumentException e => $"Invalid value: {e.Message}",
                _ => $"Unexpected error: {exception.Message}",
            };
            CliConsole.WriteErrorLine($"Error: {message}");
            CliConsole.WriteHintLine("This is likely a bug or an unusual input. Check the log for details (run 'lpb --info' for the log folder) and retry with --verbose.");
        }

        // 把命令行参数拼成一行可重放的文本（含空格的参数加引号），写进日志便于事后还原现场。
        private static string FormatCommandLine(string[] args)
        {
            return string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        }

        private static bool IsHelpArgs(string[] args) =>
            args.Contains("--help", StringComparer.Ordinal)
            || args.Contains("-h", StringComparer.Ordinal)
            || args.Contains("-?", StringComparer.Ordinal)
            || args.Contains("/?", StringComparer.Ordinal);

        private static string ResolveCliDistribution()
        {
            try
            {
                return InstallChannelDetector.GetChannel() switch
                {
                    CliInstallChannel.MicrosoftStore => "Store",
                    CliInstallChannel.WinGet => "Winget",
                    CliInstallChannel.Scoop => "Scoop",
                    CliInstallChannel.InnoSetup => "InnoSetup",
                    CliInstallChannel.PortableBundle or CliInstallChannel.PortableCli => "Portable",
                    _ => "Cli"
                };
            }
            catch
            {
                return "Cli";
            }
        }

        private static void InitializeResourceService()
        {
            // CLI is English-only. The complete English .resw is embedded in
            // LivePhotoBox.Core.dll at build time — no disk .resw needed.
            ResourceService.SetProvider(new ReswResourceProvider(reswDir: ""));
        }
    }
}
