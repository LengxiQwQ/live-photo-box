using LivePhotoBox.Models;

using LivePhotoBox.Media;

using LivePhotoBox.Media.Models;

using LivePhotoBox.Media.Workspace;

using LivePhotoBox.Services.Protocols;

using LivePhotoBox.Interop;

using NeutralMediaBundle = LivePhotoBox.Protocols.Cleaning.NeutralMediaBundle;

using System;

using System.Collections.Concurrent;

using System.Collections.Generic;

using System.Diagnostics;

using System.IO;

using System.Linq;

using System.Threading;

using System.Threading.Tasks;



namespace LivePhotoBox.Services

{

    internal sealed record StructuredMergeOptions

    {

        internal PreservationPolicy PreservationPolicy { get; init; } = PreservationPolicy.BestEffort;

        internal bool KeepVideoStabilizationEdges { get; init; }

        internal HuaweiTargetVariant HuaweiVariant { get; init; } = HuaweiTargetVariant.HuaweiV6;

        internal SamsungTargetVariant SamsungVariant { get; init; } = SamsungTargetVariant.Mpv3;

        internal UnspecifiedImageOrientationHandling UnspecifiedImageOrientationHandling { get; init; }

    }



    // 合并任务的运行配置项。

    public sealed class LivePhotoMergeRunOptions

    {

        internal StructuredMergeOptions StructuredOptions { get; init; } = new();

        // 输出目录路径。

        public required string OutputDirectory { get; init; }

        public required OutputProfile OutputProfile { get; init; }

        public bool KeepVideoStabilizationEdges { get; init; }

        // 命名规则索引（0=保留原名, 1=添加协议后缀, 2=自定义模板）。

        public int NamingRuleIndex { get; init; } = 0;

        // 自定义命名模板字符串（NamingRuleIndex==2 时使用）。

        public string? CustomNamingPattern { get; init; }

        // 最大并行任务数。

        public int MaxDegreeOfParallelism { get; init; } = Math.Min(Environment.ProcessorCount, 5);

        // 每批任务的启动间隔。

        public TimeSpan TaskStartInterval { get; init; } = TimeSpan.FromMilliseconds(250);

        // 是否覆盖已存在的输出文件（GUI 的 OverwriteExisting 选项）。

        public bool OverwriteExisting { get; init; } = false;

        // 是否在输出目录下保留源文件的相对子目录结构。

        public bool PreserveSubfolders { get; init; } = false;
        internal bool CaptureSourceAction { get; init; } = true;

        // 输入目录（PreserveSubfolders 为 true 时用于计算相对路径）。

        public string? InputDirectory { get; init; }

        // 预定的输出文件路径，仅跳过内部命名；覆盖仍须由 OverwriteExisting 授权。

        public string? OutputFilePath { get; init; }

        // 用户指定的封面（key photo）在视频时间轴上的位置（微秒）。

        // null = 自动跟随源视频自带的时间轴（Apple MOV mebx / vivo uuid box）；

        // 0   = 封面就是静止图片本身（视频起始帧）。

        // GUI 编辑页后续“选帧设为封面”也走此选项，无需改协议字节格式。

        public long? KeyPhotoTimestampUs { get; init; }

        internal Func<Stream, CancellationToken, Exception?>? ValidateEditedPhoto { get; init; }
        internal Func<Stream, ulong, ulong, CancellationToken, Exception?>? ValidateEditedMotion { get; init; }

        /// <summary>Explicit choice for this input only; batch invocation rejects it.</summary>

        public UnspecifiedImageOrientationHandling UnspecifiedImageOrientationHandling { get; init; }

    }



    // 实况照片合并运行器。

    // 将一组 MergeTask 分批并行执行合并操作，

    // 支持暂停/取消/进度回调；每个任务通过 MediaWorkspace 管理自己的临时文件。

    public static class LivePhotoMergeRunnerService

    {

        private static readonly ConcurrentDictionary<string, byte> s_outputPathCandidates =

            new(StringComparer.OrdinalIgnoreCase);



        // 批量运行合并任务。

        // 按 <see cref="LivePhotoMergeRunOptions.MaxDegreeOfParallelism"/> 分块并行处理，

        // 每个任务内部自动处理 HEIC 转换、视频转码、协议预处理与最终写入。

        // tasks: 待处理的任务集合。

        // options: 运行配置。

        // pauseEvent: 暂停信号量。

        // cancellationToken: 取消令牌。

        // onTaskStarted: 任务开始回调。

        // onTaskCompleted: 任务完成回调（参数：task, success, details, completedCount）。

        public static async Task RunAsync(

            IReadOnlyCollection<IMergeTaskInfo> tasks,

            LivePhotoMergeRunOptions options,

            ManualResetEventSlim pauseEvent,

            CancellationToken cancellationToken,

            Action<IMergeTaskInfo>? onTaskStarted,

            Action<IMergeTaskInfo, bool, string, int>? onTaskCompleted)

        {

            await RunWithOutcomesAsync(tasks, options, pauseEvent, cancellationToken, onTaskStarted,

                (task, outcome, count) =>

                {

                    if (outcome.Status != ProductOperationStatus.Cancelled)

                        onTaskCompleted?.Invoke(task, outcome.IsSuccess, outcome.Details, count);

                }).ConfigureAwait(false);

            // Compatibility API only. GUI/CLI consume normal cancellation

            // results from RunWithOutcomesAsync instead.

            cancellationToken.ThrowIfCancellationRequested();

        }



        internal static Task RunWithOutcomesAsync(

            IReadOnlyCollection<IMergeTaskInfo> tasks,

            LivePhotoMergeRunOptions options,

            ManualResetEventSlim pauseEvent,

            CancellationToken cancellationToken,

            Action<IMergeTaskInfo>? onTaskStarted,

            Action<IMergeTaskInfo, ProductOperationOutcome, int>? onTaskCompleted)

        {

            ArgumentNullException.ThrowIfNull(options);

            ArgumentNullException.ThrowIfNull(options.OutputProfile);

            if(options.StructuredOptions.PreservationPolicy == PreservationPolicy.Strict &&

               options.UnspecifiedImageOrientationHandling != UnspecifiedImageOrientationHandling.Reject)

                throw new ArgumentException("Unspecified image direction must be selected for one input, not applied to a batch.",nameof(options));

            if (options.TaskStartInterval < TimeSpan.Zero ||

                options.TaskStartInterval.TotalMilliseconds > uint.MaxValue - 1)

                throw new ArgumentOutOfRangeException(nameof(options.TaskStartInterval),

                    "Batch start interval must be non-negative and within the supported delay range.");

            if (cancellationToken.IsCancellationRequested) return Task.CompletedTask;

            return ProcessingPipelineRouter.RunRebuiltAsync("merge", () => RunRebuiltAsync(

                tasks, options, pauseEvent, cancellationToken, onTaskStarted, onTaskCompleted));

        }



        private static async Task RunRebuiltAsync(

            IReadOnlyCollection<IMergeTaskInfo> tasks,

            LivePhotoMergeRunOptions options,

            ManualResetEventSlim pauseEvent,

            CancellationToken cancellationToken,

            Action<IMergeTaskInfo>? onTaskStarted,

            Action<IMergeTaskInfo, ProductOperationOutcome, int>? onTaskCompleted)

        {

            if (cancellationToken.IsCancellationRequested) return;

            using var inputProtection = new SourceInputProtection(tasks.SelectMany(t => new[] { t.ImagePath, t.VideoPath }));

            int initiallyFailed = 0;

            bool Blocked(IMergeTaskInfo task) => inputProtection.FailedPaths.Contains(Path.GetFullPath(task.ImagePath)) ||

                (!string.IsNullOrEmpty(task.VideoPath) && inputProtection.FailedPaths.Contains(Path.GetFullPath(task.VideoPath)));

            if (!inputProtection.IsComplete)

            {

                foreach (var task in tasks.Where(t => t.Status != ProcessStatus.Success && Blocked(t)))

                {

                    var outcome = ProductOutcomeCompletion.Record(new ProductOperationOutcome {

                        OperationId=Guid.NewGuid(),StartedUtc=DateTimeOffset.UtcNow,CompletedUtc=DateTimeOffset.UtcNow,

                        Operation=ProductOperationKind.Merge,Status=ProductOperationStatus.Failed,

                        CompletionKind=ProductCompletionKind.NoOutput,Inputs=new[]{task.ImagePath,task.VideoPath},

                        RequestedDestination=options.OutputDirectory,

                        Diagnostic=new(){Stage=ProductOperationStage.Inspection,Category=ProductFailureCategory.Io,
                            InsightsFault = new("Inspection", "SourceProtectionFailed", "SourceProtection", "confirmed",
                                SubStage: "InputProtection", Category: "Io", NativeCode: "SourceProtectionFailed",
                                Fingerprint: LocalInsights.ComputeFingerprint("Merge", "Inspection", null, "SourceProtectionFailed", "SourceProtectionFailed", null)),
                            Message=inputProtection.Diagnostic ?? "来源保护未完成，未生成输出。"}});

                    onTaskCompleted?.Invoke(task,outcome,++initiallyFailed);

                }

            }

            var confirmed = new HashSet<(string Image, string Video)>();

            foreach (var scope in tasks.Where(t => t.SelectionIntent is SelectionIntent.AppleIdentity or SelectionIntent.VivoIdentity)

                .Select(t => t.SelectionScope).Where(scope => scope != null).Distinct())

            {

                var snapshot = await LivePhotoMergeScanService.ScanAsync(scope!, cancellationToken).ConfigureAwait(false);

                bool hasScopeReadOrEnumerationFailure = snapshot.Diagnostics.Any(d =>
                    d.Severity == ScanDiagnosticSeverity.Error &&
                    d.Stage is ScanDiagnosticStage.Enumeration or ScanDiagnosticStage.Read);
                if (snapshot.Status == ScanOperationStatus.Completed && !hasScopeReadOrEnumerationFailure)
                {
                    // Fast discovery marks DiscoveryIncomplete both for corrupt non-media files
                    // and for budget-exceeded / conflicting-ID media. Authoritatively verify each
                    // incomplete file so corrupt unrelated files never block valid pairs while
                    // duplicate/conflicting identities or unreadable files still fail closed.
                    bool scopeUnverified = false;
                    var collidingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var incompleteDiagnostics = snapshot.Diagnostics
                        .Where(d => d.DiagnosticCode == "DiscoveryIncomplete")
                        .ToArray();
                    if ((snapshot.IsPartial && incompleteDiagnostics.Length == 0) ||
                        incompleteDiagnostics.Any(d => string.IsNullOrWhiteSpace(d.PrimaryPath)))
                    {
                        scopeUnverified = true;
                    }
                    var incompletePaths = incompleteDiagnostics
                        .Where(d => !string.IsNullOrWhiteSpace(d.PrimaryPath))
                        .Select(d => d.PrimaryPath!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    if (!scopeUnverified && incompletePaths.Length > 0)
                    {
                        var inspector = new LivePhotoBox.Media.Inspection.SourceInspector();
                        foreach (string incompletePath in incompletePaths)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var fullCheck = await inspector.InspectForDiscoveryAsync(incompletePath, null, cancellationToken).ConfigureAwait(false);
                            if (fullCheck.Facts is { } facts)
                            {
                                if (!string.IsNullOrWhiteSpace(facts.PairingIdentifier))
                                {
                                    collidingIds.Add(facts.PairingIdentifier);
                                    if (scope!.Mode == PairingMode.Cid && Guid.TryParse(facts.PairingIdentifier, out var guid))
                                        collidingIds.Add(guid.ToString("D"));
                                }
                            }
                            else if (fullCheck.Failure is { } failure)
                            {
                                // Fail closed unless authoritative single-file full inspection proves the file
                                // is not a supported JPEG/HEIC/MP4/MOV container at all (Unsupported/Container,
                                // capability=0, unrecognized format). Truncated or malformed JPEG/HEIC/MP4/MOV
                                // containers (Malformed/Container) can still contain a colliding Apple/Vivo
                                // pairing identifier before the truncation point, so they MUST fail closed
                                // alongside protocol/metadata/ambiguous/IO failures.
                                bool provenHarmless =
                                    failure.Capability == 0 &&
                                    failure.Stage == LivePhotoBox.Media.Inspection.SourceInspectionStage.Container &&
                                    failure.Category == LivePhotoBox.Media.Inspection.SourceInspectionFailureCategory.Unsupported &&
                                    failure.Reason.Contains("unrecognized or unsupported", StringComparison.OrdinalIgnoreCase);
                                if (!provenHarmless)
                                {
                                    scopeUnverified = true;
                                    break;
                                }
                            }
                            else
                            {
                                scopeUnverified = true;
                                break;
                            }
                        }
                    }

                    if (!scopeUnverified)
                    {
                        foreach (var pair in snapshot.Pairs)
                        {
                            if (!string.IsNullOrWhiteSpace(pair.PairingIdentifier) && collidingIds.Contains(pair.PairingIdentifier))
                                continue;
                            if (TryNormalizePath(pair.ImagePath, out string fullImage) &&
                                TryNormalizePath(pair.VideoPath, out string fullVideo))
                                confirmed.Add((fullImage, fullVideo));
                        }
                    }
                }

            }

            if (OutputDirectoryAttempt.Ensure(options.OutputDirectory) is { } outputDirectoryFailure)

            {

                int failed = initiallyFailed;

                foreach (var task in tasks.Where(t => t.Status != ProcessStatus.Success && !Blocked(t)))

                    onTaskCompleted?.Invoke(task, ProductOutcomeCompletion.Record(new ProductOperationOutcome {

                        OperationId=Guid.NewGuid(),StartedUtc=DateTimeOffset.UtcNow,CompletedUtc=DateTimeOffset.UtcNow,

                        Operation=ProductOperationKind.Merge,Status=ProductOperationStatus.Failed,

                        CompletionKind=ProductCompletionKind.NoOutput,Inputs=new[]{task.ImagePath,task.VideoPath},

                        RequestedDestination=options.OutputDirectory,

                        Diagnostic=ProductOutcomeCompletion.Failure(outputDirectoryFailure,ProductOperationStage.Publication) }),++failed);

                return;

            }

            int completedCount = initiallyFailed;

            int batchSize = Math.Max(1, options.MaxDegreeOfParallelism);

            long? previousBatchStart = null;

            foreach (var batch in tasks.Where(task => task.Status != ProcessStatus.Success && !Blocked(task)).Chunk(batchSize))

            {

                if (previousBatchStart is long previous)

                {

                    TimeSpan remaining = options.TaskStartInterval - Stopwatch.GetElapsedTime(previous);

                    if (remaining > TimeSpan.Zero)

                        await Task.Delay(remaining, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                }

                await WaitPauseAsync(pauseEvent, cancellationToken).ConfigureAwait(false);

                if (cancellationToken.IsCancellationRequested) return;

                previousBatchStart = Stopwatch.GetTimestamp();



                var runningTasks = batch.Select(async task =>

                {

                    await WaitPauseAsync(pauseEvent, cancellationToken).ConfigureAwait(false);

                    onTaskStarted?.Invoke(task);



                    var result = await ProcessSinglePairRebuiltAsync(

                        task.ImagePath, task.VideoPath, task.BaseName, task.Index, options, task.SelectionIntent,

                        task.SelectionIntent is not (SelectionIntent.AppleIdentity or SelectionIntent.VivoIdentity) ||

                            (!string.IsNullOrEmpty(task.VideoPath) && confirmed.Contains((Path.GetFullPath(task.ImagePath).ToUpperInvariant(),Path.GetFullPath(task.VideoPath).ToUpperInvariant()))),

                        cancellationToken).ConfigureAwait(false);

                    if (result.Status == ProductOperationStatus.Cancelled)

                    {

                        onTaskCompleted?.Invoke(task, result, Volatile.Read(ref completedCount));

                        return;

                    }

                    int currentCompleted = Interlocked.Increment(ref completedCount);

                    onTaskCompleted?.Invoke(task, result, currentCompleted);

                });



                await Task.WhenAll(runningTasks).ConfigureAwait(false);

                if (cancellationToken.IsCancellationRequested) return;

            }

        }



        private static ProductOperationOutcome Unrecorded(ProductOperationOutcome outcome) => outcome;



        private static async Task<ProductOperationOutcome> ProcessSinglePairRebuiltAsync(

            string imagePath, string videoPath, string baseName, int taskIndex, LivePhotoMergeRunOptions options,

            SelectionIntent selectionIntent, bool selectionConfirmed, CancellationToken token,

            NeutralPreparationSessionCache? preparationCache = null)

        {

            using var cleanupScope = WorkspaceCleanupScope.Begin();

            var outcome = await ProcessSinglePairCoreAsync(imagePath, videoPath, baseName, taskIndex, options,

                selectionIntent, selectionConfirmed, token, preparationCache).ConfigureAwait(false);

            outcome = await CleanupCompletion.ApplyAsync(outcome, cleanupScope.Failures,

                options.OutputFilePath is { } requested ? Path.GetDirectoryName(Path.GetFullPath(requested))! : options.OutputDirectory,

                token).ConfigureAwait(false);

            if (outcome.Status == ProductOperationStatus.Success)
                outcome = outcome with
                {
                    SourceActionGuard = options.CaptureSourceAction ? CaptureSourceActionGuard(outcome.Inputs, outcome.CommittedOutputs, token) : null,
                    InsightsCamera = await LocalInsights.ReadCameraAsync(imagePath, token).ConfigureAwait(false)
                };
            else
                outcome = outcome with
                {
                    SourceActionGuard = null,
                    SourceProtocol = outcome.SourceProtocol ?? (selectionIntent == SelectionIntent.UserComposition ? SourceProtocol.NonLive : null),
                    InsightsCamera = outcome.Status == ProductOperationStatus.Cancelled
                        ? null
                        : await LocalInsights.ReadCameraAsync(imagePath, token).ConfigureAwait(false)
                };

            return ProductOutcomeCompletion.Record(outcome with { CompletedUtc = DateTimeOffset.UtcNow });

        }



        private static async Task<ProductOperationOutcome> ProcessSinglePairCoreAsync(

            string imagePath,

            string videoPath,

            string baseName,

            int taskIndex,

            LivePhotoMergeRunOptions options,

            SelectionIntent selectionIntent,

            bool selectionConfirmed,

            CancellationToken token,

            NeutralPreparationSessionCache? preparationCache = null)

        {

            var stopwatch = Stopwatch.StartNew();

            // An explicit path is known before preprocessing starts. Keep it

            // for diagnostics only; a failed merge must never delete it by path.

            string? finalOutputPath = options.OutputFilePath;

            string? candidateReservationKey = null;

            string? companionReservationKey = null;

            var baseline = new ProductOperationOutcome

            {

                OperationId = Guid.NewGuid(), StartedUtc = DateTimeOffset.UtcNow,

                Operation = ProductOperationKind.Merge,

                RequestedSelection = new() { TargetProtocol = options.OutputProfile?.TargetProtocol,

                    OutputFormat = options.OutputProfile?.Format,

                    PreservationPolicy = options.StructuredOptions.PreservationPolicy,

                    KeepVideoStabilizationEdges = options.KeepVideoStabilizationEdges || options.StructuredOptions.KeepVideoStabilizationEdges,

                    UnspecifiedImageOrientationHandling=options.UnspecifiedImageOrientationHandling,

                    TargetVersion = options.OutputProfile?.TargetProtocol switch

                    {

                        TargetProtocol.SamsungMotionPhoto => (uint)options.StructuredOptions.SamsungVariant,

                        TargetProtocol.HuaweiMovingPhoto => (uint)options.StructuredOptions.HuaweiVariant,

                        _ => 1

                    } },

                Inputs = string.IsNullOrEmpty(videoPath) ? new[] { imagePath } : new[] { imagePath, videoPath },

                RequestedDestination = options.OutputFilePath ?? options.OutputDirectory

            };

            NeutralMediaBundle? prepared = null;

            ProductCommittedArtifact[] committedOutputs = [];

            var notCarried = new List<NotCarriedItem>();

            IReadOnlyList<string> warnings = [];

            ProductOperationStage stage = ProductOperationStage.Selection;

            ProductOperationOutcome terminal;

            try

            {

                if (token.IsCancellationRequested)

                    return Unrecorded(baseline with { CompletedUtc=DateTimeOffset.UtcNow,

                        Status=ProductOperationStatus.Cancelled,CompletionKind=ProductCompletionKind.Cancelled,

                        Diagnostic=new(){Category=ProductFailureCategory.Cancelled,Message="用户取消，未生成输出。"} });

                ArgumentNullException.ThrowIfNull(options.OutputProfile);

                if (!selectionConfirmed)

                    return Unrecorded(baseline with { CompletedUtc = DateTimeOffset.UtcNow,

                        Status = ProductOperationStatus.Failed, CompletionKind = ProductCompletionKind.NoOutput,

                        Diagnostic = new() { Stage = stage, Category = ProductFailureCategory.Inspection,
                            InsightsFault = new(stage.ToString(), "SelectionUnconfirmed", "SelectionUnconfirmed", "confirmed",
                                SubStage: "BatchSelection", Category: "Inspection", NativeCode: "SelectionUnconfirmed",
                                Fingerprint: LocalInsights.ComputeFingerprint("Merge", stage.ToString(), null, "SelectionUnconfirmed", "SelectionUnconfirmed", null)),
                            Message = "Identity selection scope changed or is incomplete; rescan before processing this pair." } });

                if (await ProductInputAssessment.RejectionAsync(imagePath,

                    string.IsNullOrEmpty(videoPath) ? null : videoPath, token, selectionIntent).ConfigureAwait(false) is { } refusal)

                {

                    var diagnostic = ProductOutcomeCompletion.Failure(refusal.ToException(), ProductOperationStage.Inspection);

                    return Unrecorded(baseline with

                    {

                        CompletedUtc = DateTimeOffset.UtcNow,

                        Status = refusal.Category == LivePhotoBox.Media.Inspection.SourceInspectionFailureCategory.Unsupported

                            ? ProductOperationStatus.Unsupported : ProductOperationStatus.Failed,

                        Diagnostic = diagnostic

                    });

                }

                var orientationHandling = options.UnspecifiedImageOrientationHandling;

                if (options.StructuredOptions.PreservationPolicy == PreservationPolicy.BestEffort &&

                    orientationHandling == UnspecifiedImageOrientationHandling.Reject)

                {

                    orientationHandling = UnspecifiedImageOrientationHandling.UseStoredPixels;

                }

                MediaFormatRequirement requirement = options.OutputProfile.MediaRequirement with

                    { UnspecifiedImageOrientationHandling = orientationHandling,

                      KeepVideoStabilizationEdges = options.KeepVideoStabilizationEdges || options.StructuredOptions.KeepVideoStabilizationEdges,

                      PreferHardwareAcceleration = HardwareService.ShouldPreferHardwareAcceleration() };



                // Keep original file objects read-only until publication completes.

                // This also blocks hard-link/reparse aliases and late replacements

                // at the actual mutation boundary, not just during path selection.

                using var imageLease = SourceReadAttempt.Open(imagePath);

                using var videoLease = string.IsNullOrEmpty(videoPath) ? null : SourceReadAttempt.Open(videoPath);

                if (!imageLease.Succeeded || videoLease is { Succeeded: false })

                {

                    int code = !imageLease.Succeeded ? imageLease.Error : videoLease!.Error;

                    return Unrecorded(baseline with
                    {
                        CompletedUtc = DateTimeOffset.UtcNow, Status = ProductOperationStatus.Failed,
                        CompletionKind = ProductCompletionKind.NoOutput,
                        SourceProtocol = selectionIntent == SelectionIntent.UserComposition ? SourceProtocol.NonLive : null,
                        Diagnostic = new() { Stage = ProductOperationStage.Inspection, Category = ProductFailureCategory.Io,
                            InsightsFault = LocalInsights.DescribeWin32(code, "Inspection"),
                            Message = $"无法读取或保护来源文件（系统错误 {code}）；未生成输出。" }
                    });

                }

                var workspaceAttempt = MediaWorkspace.TryCreate(token);

                if (workspaceAttempt.Failure is { } workspaceFailure)

                    return Unrecorded(baseline with { CompletedUtc = DateTimeOffset.UtcNow,

                        Status = token.IsCancellationRequested ? ProductOperationStatus.Cancelled : ProductOperationStatus.Failed,

                        CompletionKind = token.IsCancellationRequested ? ProductCompletionKind.Cancelled : ProductCompletionKind.NoOutput,

                        Diagnostic = ProductOutcomeCompletion.Failure(workspaceFailure, ProductOperationStage.Extraction) });

                using var workspace = workspaceAttempt.Workspace!;

                stage = ProductOperationStage.Inspection;

                NeutralPreparationAttempt preparation;
                if (preparationCache is not null)
                {
                    preparation = await preparationCache.GetOrPrepareAsync(
                        imagePath,
                        string.IsNullOrEmpty(videoPath) ? null : videoPath,
                        requirement,
                        options.StructuredOptions.PreservationPolicy,
                        selectionIntent,
                        token).ConfigureAwait(false);
                }
                else
                {
                    preparation = selectionIntent == SelectionIntent.UserComposition && !string.IsNullOrEmpty(videoPath)

                        ? await new NeutralMediaService().TryCreateCompositionBundleAsync(imagePath, videoPath, workspace, requirement,

                            options.StructuredOptions.PreservationPolicy, token).ConfigureAwait(false)

                        : await new NeutralMediaService().TryCreateNeutralBundleAsync(

                        imagePath,

                        string.IsNullOrEmpty(videoPath) ? null : videoPath,

                        workspace,

                        requirement,

                        options.StructuredOptions.PreservationPolicy,

                        token).ConfigureAwait(false);
                }

                if (!preparation.Succeeded)

                {

                    var diagnostic = ProductOutcomeCompletion.Failure(preparation.Failure!, preparation.Stage, preparation.Execution);

                    return Unrecorded(baseline with

                    {

                        CompletedUtc = DateTimeOffset.UtcNow,

                        Status = token.IsCancellationRequested ? ProductOperationStatus.Cancelled : ProductOperationStatus.Failed,

                        CompletionKind = token.IsCancellationRequested ? ProductCompletionKind.Cancelled : ProductCompletionKind.NoOutput,

                        PreparationExecution = preparation.Execution,

                        CommittedOutputs = [],

                        Diagnostic = diagnostic

                    });

                }

                NeutralMediaBundle bundle = preparation.Bundle!;

                prepared = bundle;



                if (bundle.MotionVideo == null || !File.Exists(bundle.MotionVideo.Path))

                    throw new InvalidDataException("Rebuilt merge requires a Native-inspected motion video pair.");



                var coverAttempt = TryResolveNeutralCoverTimestamp(

                    bundle.Semantics.Timing,

                    options.KeyPhotoTimestampUs,

                    options.StructuredOptions.PreservationPolicy,

                    notCarried);

                if (coverAttempt.Failure is { } coverFailure)

                {

                    var diagnostic = ProductOutcomeCompletion.Failure(coverFailure, ProductOperationStage.Selection);

                    return Unrecorded(baseline with
                    {
                        CompletedUtc = DateTimeOffset.UtcNow,
                        Status = token.IsCancellationRequested ? ProductOperationStatus.Cancelled : ProductOperationStatus.Failed,
                        CompletionKind = token.IsCancellationRequested ? ProductCompletionKind.Cancelled : ProductCompletionKind.NoOutput,
                        SourceProtocol = bundle.SourceProvenance.Protocol,
                        PreparationSemantics = bundle.Semantics,

                        PreparationManifest = bundle.Manifest,

                        PreparationExecution = bundle.PreparationExecution,

                        CommittedOutputs = [],

                        Diagnostic = diagnostic

                    });

                }

                long presentationTimestampUs = coverAttempt.TimestampUs!.Value;

                bundle = bundle with { Semantics = bundle.Semantics with

                {

                    Timing = bundle.Semantics.Timing with { CoverTimestampUs = presentationTimestampUs }

                } };

                // 收集非阻塞的兼容性备注（如音频转 AAC、HDR 适配为 SDR 等），仅用于详情展示与日志记录，
                // 绝不将正常成品重定向至隔离目录或降级为警告状态。
                warnings = ProductExportAssessment.Warnings(bundle, notCarried);
                if (warnings.Count > 0)
                    LogService.Merge($"[{baseName}] 兼容适配说明：{string.Join(" | ", warnings)}");

                stage = ProductOperationStage.Selection;

                string outputName = LivePhotoMergeService.CreateOutputFileName(
                    baseName,
                    ProductSelectionAdapter.WriterProtocol(options.OutputProfile.TargetProtocol),
                    imagePath,
                    ProductSelectionAdapter.WriterFormat(options.OutputProfile.Format),
                    options.NamingRuleIndex,
                    customPattern: options.NamingRuleIndex == 2 ? options.CustomNamingPattern : null,
                    taskIndex: options.NamingRuleIndex == 2 ? taskIndex : null);

                string requestedOutputDirectory = options.OutputDirectory;
                if (options.OutputFilePath is null && options.PreserveSubfolders && !string.IsNullOrEmpty(options.InputDirectory))
                {
                    string? subDir = PathHelper.GetRelativeSubDirectory(options.InputDirectory, imagePath);
                    if (!string.IsNullOrEmpty(subDir))
                        requestedOutputDirectory = Path.Combine(requestedOutputDirectory, subDir);
                }

                string requestedOutputPath = options.OutputFilePath is { } requestedExplicitPath
                    ? Path.GetFullPath(requestedExplicitPath)
                    : Path.GetFullPath(Path.Combine(requestedOutputDirectory, outputName));

                string? companionExtension = DualFileCompanionExtension(options.OutputProfile.TargetProtocol);
                string? requestedCompanionPath = companionExtension is null ? null : Path.ChangeExtension(requestedOutputPath, companionExtension);

                // 绝不覆盖用户原文件（包含 NTFS 硬链接/符号链接同体检查）。
                if (((options.OutputFilePath != null || options.OverwriteExisting) &&
                     MatchesOriginalSourceInput(requestedOutputPath, imagePath, imageLease, videoPath, videoLease)) ||
                    (requestedCompanionPath is not null && (options.OutputFilePath != null || options.OverwriteExisting) &&
                     MatchesOriginalSourceInput(requestedCompanionPath, imagePath, imageLease, videoPath, videoLease)))
                    return Unrecorded(baseline with { CompletedUtc = DateTimeOffset.UtcNow,
                        Status = ProductOperationStatus.Failed, CompletionKind = ProductCompletionKind.NoOutput,
                        SourceProtocol = bundle.SourceProvenance.Protocol,
                        CommittedOutputs = [],
                        Diagnostic = new() { Stage = ProductOperationStage.Publication, Category = ProductFailureCategory.Io,
                            InsightsFault = new("Publication", "SourceOverwriteRefused", "SourceOverwriteRefused", "confirmed",
                                SubStage: "OverwriteGuard", Category: "Io", NativeCode: "SourceOverwriteRefused",
                                Fingerprint: LocalInsights.ComputeFingerprint("Merge", "Publication", null, "SourceOverwriteRefused", "SourceOverwriteRefused", null)),
                            Message = "Target publication cannot overwrite an original input." } });

                if (options.OutputFilePath != null)
                {
                    finalOutputPath = options.OutputFilePath;
                    if (OutputDirectoryAttempt.Ensure(Path.GetDirectoryName(finalOutputPath)!) is { } directoryFailure)
                        return Unrecorded(baseline with { CompletedUtc = DateTimeOffset.UtcNow,
                            Status = ProductOperationStatus.Failed, CompletionKind = ProductCompletionKind.NoOutput,
                            SourceProtocol = bundle.SourceProvenance.Protocol,
                            PreparationExecution = prepared?.PreparationExecution,
                            Diagnostic = ProductOutcomeCompletion.Failure(directoryFailure, ProductOperationStage.Publication) });
                }
                else
                {
                    string outputDirectory = requestedOutputDirectory;
                    if (OutputDirectoryAttempt.Ensure(outputDirectory) is { } directoryFailure)
                        return Unrecorded(baseline with { CompletedUtc = DateTimeOffset.UtcNow,
                            Status = ProductOperationStatus.Failed, CompletionKind = ProductCompletionKind.NoOutput,
                            SourceProtocol = bundle.SourceProvenance.Protocol,
                            PreparationExecution = prepared?.PreparationExecution,
                            Diagnostic = ProductOutcomeCompletion.Failure(directoryFailure, ProductOperationStage.Publication) });

                    finalOutputPath = Path.Combine(outputDirectory, outputName);
                    if (!options.OverwriteExisting)
                    {
                        (finalOutputPath, candidateReservationKey, companionReservationKey) = AllocateUniqueOutputPathCandidate(
                            outputDirectory,
                            outputName,
                            companionExtension);
                    }
                }

                string? finalCompanionPath = companionExtension is null ? null : Path.ChangeExtension(finalOutputPath, companionExtension);
                if (MatchesOriginalSourceInput(finalOutputPath, imagePath, imageLease, videoPath, videoLease) ||
                    (finalCompanionPath is not null && MatchesOriginalSourceInput(finalCompanionPath, imagePath, imageLease, videoPath, videoLease)))
                    return Unrecorded(baseline with { CompletedUtc = DateTimeOffset.UtcNow,
                        Status = ProductOperationStatus.Failed, CompletionKind = ProductCompletionKind.NoOutput,
                        SourceProtocol = bundle.SourceProvenance.Protocol,
                        CommittedOutputs = [],
                        Diagnostic = new() { Stage = ProductOperationStage.Publication, Category = ProductFailureCategory.Io,
                            InsightsFault = new("Publication", "SourceOverwriteRefused", "SourceOverwriteRefused", "confirmed",
                                SubStage: "OverwriteGuard", Category: "Io", NativeCode: "SourceOverwriteRefused",
                                Fingerprint: LocalInsights.ComputeFingerprint("Merge", "Publication", null, "SourceOverwriteRefused", "SourceOverwriteRefused", null)),
                            Message = "Target publication cannot overwrite an original input." } });

                stage = ProductOperationStage.Writer;
                LogService.Merge($"[{baseName}] 开始写入目标实况：protocol={options.OutputProfile.TargetProtocol}, format={options.OutputProfile.Format}, output='{finalOutputPath}'");

                var publication = await StructuredTargetWriterService.TryWriteAsync(
                    bundle, options.OutputProfile, finalOutputPath, workspace.RootDirectory,
                    options.OverwriteExisting, token,
                    preservationPolicy: options.StructuredOptions.PreservationPolicy,
                    huaweiVariant: options.StructuredOptions.HuaweiVariant,
                    samsungVariant: options.StructuredOptions.SamsungVariant,
                    oppoInitialCoverPolicy: options.OutputProfile.TargetProtocol == TargetProtocol.OppoLivePhoto
                        ? OppoInitialCoverPolicy.InitializeNewTargetAtCurrentCover
                        : OppoInitialCoverPolicy.RequireKnownOriginal,
                    publicationPathResolver: (targetNotes, path) =>
                    {
                        warnings = ProductExportAssessment.Warnings(bundle, notCarried.Concat(targetNotes));
                        return path;
                    }, validateEditedPhoto: options.ValidateEditedPhoto,
                    validateEditedMotion: options.ValidateEditedMotion).ConfigureAwait(false);

                if (publication.Failure is { } publicationFailure)
                {
                    LogService.Merge($"[{baseName}] 目标写入失败：{publicationFailure.Message}", LogLevel.Error, publicationFailure);
                    var diagnostic = ProductOutcomeCompletion.Failure(publicationFailure, ProductOperationStage.Writer);
                    return Unrecorded(baseline with
                    {
                        CompletedUtc = DateTimeOffset.UtcNow,
                        Status = token.IsCancellationRequested ? ProductOperationStatus.Cancelled : ProductOperationStatus.Failed,
                        CompletionKind = token.IsCancellationRequested ? ProductCompletionKind.Cancelled : ProductCompletionKind.NoOutput,
                        SourceProtocol = bundle.SourceProvenance.Protocol,
                        PreparationSemantics = bundle.Semantics,
                        PreparationManifest = bundle.Manifest,
                        PreparationExecution = bundle.PreparationExecution,
                        CommittedOutputs = [],
                        Diagnostic = diagnostic
                    });
                }

                var published = publication.Receipt!;
                committedOutputs = published.VideoPath is null
                    ? [new ProductCommittedArtifact { Role = "TargetLivePhoto", Path = published.FinalPath,
                        Sha256 = published.Sha256, ByteLength = published.ByteLength }]
                    : [new ProductCommittedArtifact { Role = "PrimaryImage", Path = published.FinalPath,
                        Sha256 = published.Sha256, ByteLength = published.ByteLength },
                       new ProductCommittedArtifact { Role = "MotionVideo", Path = published.VideoPath,
                           Sha256 = published.VideoSha256, ByteLength = published.VideoByteLength }];

                notCarried.AddRange(published.NotCarried);
                if (bundle.PreparationExecution is { } prepExec &&
                    prepExec.Image?.Truth.HdrGainMap == ConversionComponentOutcome.Degraded &&
                    !notCarried.Any(x => x.Item == "GainMap"))
                {
                    notCarried.Add(new NotCarriedItem
                    {
                        Item = "GainMap",
                        Reason = "Image HDR GainMap degraded to SDR during neutral preparation",
                        Outcome = PreservationOutcome.DegradedToSdr
                    });
                }

                stopwatch.Stop();
                LogService.Merge($"[{baseName}] 合成完成：{published.FinalPath} ({stopwatch.Elapsed.TotalSeconds:F2}s, notes={warnings.Count})");

                terminal = baseline with
                {
                    Status = ProductOperationStatus.Success,
                    CompletionKind = ProductCompletionKind.TargetCompleted,
                    Warnings = warnings,
                    SourceProtocol = bundle.SourceProvenance.Protocol,
                    PreparationSemantics = bundle.Semantics,
                    PreparationManifest = bundle.Manifest,
                    PreparationExecution = bundle.PreparationExecution,
                    CommittedOutputs = committedOutputs,
                    SourceActionGuard = null,
                    NotCarried = notCarried,
                    Diagnostic = new()
                    {
                        Stage = ProductOperationStage.Publication,
                        Message = ProductExportAssessment.Details(warnings, ResourceService.GetString("Task_Success"))
                    }
                };

            }

            catch (Exception ex)

            {

                stopwatch.Stop();

                NeutralPreparationDiagnostics.TryRead(ex, out var failurePreparation);

                var execution = failurePreparation?.Execution ?? prepared?.PreparationExecution;

                var diagnostic = ProductOutcomeCompletion.Failure(ex, stage, execution);

                if (ex is not OperationCanceledException)

                    LogService.Merge($"Rebuilt merge failed for {baseName}: {ex.Message} ({stopwatch.Elapsed.TotalSeconds:F2}s)", LogLevel.Error, ex);

                terminal = baseline with

                {

                    Status = ProductOutcomeCompletion.Status(ex, diagnostic),

                    SourceProtocol = prepared?.SourceProvenance.Protocol ?? SourceProtocol.NonLive,

                    PreparationSemantics = prepared?.Semantics,

                    PreparationManifest = prepared?.Manifest ?? [],

                    PreparationExecution = execution,

                    CommittedOutputs = committedOutputs,

                    NotCarried = notCarried,

                    Diagnostic = diagnostic with { Message = ex is OperationCanceledException ? ex.Message : ResourceService.Format("Task_Error", ex.Message) }

                };

            }

            finally

            {

                if (candidateReservationKey != null)

                    s_outputPathCandidates.TryRemove(candidateReservationKey, out _);

                if (companionReservationKey != null)

                    s_outputPathCandidates.TryRemove(companionReservationKey, out _);

            }

            // Includes workspace disposal and reservation release. No earlier

            // success record can escape if cleanup itself throws.

            return Unrecorded(terminal with { CompletedUtc = DateTimeOffset.UtcNow });

        }



        internal static bool MatchesOriginalSourceInput(
            string candidatePath,
            string imagePath,
            SourceReadAttempt imageLease,
            string? videoPath,
            SourceReadAttempt? videoLease)
        {
            string fullCandidate = Path.GetFullPath(candidatePath);
            if (string.Equals(fullCandidate, Path.GetFullPath(imagePath), StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(videoPath) && string.Equals(fullCandidate, Path.GetFullPath(videoPath), StringComparison.OrdinalIgnoreCase)))
                return true;

            if (!File.Exists(fullCandidate))
                return false;

            WindowsFileIdentity? imageId = null;
            WindowsFileIdentity? videoId = null;
            bool hasImageId = WindowsFileIdentity.TryCapture(imageLease.Handle, out imageId, out _);
            bool hasVideoId = videoLease is { Succeeded: true } && WindowsFileIdentity.TryCapture(videoLease.Handle, out videoId, out _);
            if (!hasImageId && !hasVideoId)
                return false;

            static bool SameObject(WindowsFileIdentity? candidate, WindowsFileIdentity? source) =>
                candidate is not null && source is not null &&
                candidate.VolumeSerialNumber == source.VolumeSerialNumber &&
                candidate.FileIndex == source.FileIndex;

            if (WindowsFileIdentity.TryCapture(fullCandidate, out WindowsFileIdentity? directId, out _))
            {
                if (SameObject(directId, imageId) || SameObject(directId, videoId))
                    return true;
                if (directId!.IsReparsePoint)
                {
                    using var resolved = SourceReadAttempt.Open(fullCandidate, share: 7, followReparsePoints: true);
                    if (resolved.Succeeded && WindowsFileIdentity.TryCapture(resolved.Handle, out WindowsFileIdentity? resolvedId, out _) &&
                        (SameObject(resolvedId, imageId) || SameObject(resolvedId, videoId)))
                        return true;
                }
            }

            return false;
        }

        internal static ProductSourceActionGuard? CaptureSourceActionGuard(IEnumerable<string> inputs, IEnumerable<ProductCommittedArtifact> outputs, CancellationToken token = default)

        {

            try

            {

                var attempt = ProductSourceActionGuard.TryCapture(inputs, outputs, token);

                if (attempt.Failure is { } failure) LogService.Warn("Source post-processing unavailable; export retained. " + failure.Message);

                return attempt.Guard;

            }

            catch (Exception ex) { LogService.Warn("Source post-processing unavailable; export retained. " + ex.Message); return null; }

        }



        internal sealed record CoverTimestampAttempt(long? TimestampUs, Exception? Failure);



        internal static long ResolveNeutralCoverTimestamp(NeutralTimingSemantics timing, long? requestedTimestampUs,

            PreservationPolicy preservationPolicy = PreservationPolicy.Strict, List<NotCarriedItem>? notCarried = null)

        {

            var attempt = TryResolveNeutralCoverTimestamp(timing, requestedTimestampUs, preservationPolicy, notCarried);

            if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();

            return attempt.TimestampUs!.Value;

        }



        internal static CoverTimestampAttempt TryResolveNeutralCoverTimestamp(

            NeutralTimingSemantics timing,

            long? requestedTimestampUs,

            PreservationPolicy preservationPolicy = PreservationPolicy.Strict,

            List<NotCarriedItem>? notCarried = null)

        {

            ArgumentNullException.ThrowIfNull(timing);



            CoverTimestampAttempt FirstFrameFallback()

            {

                long first = timing.FirstValidFrameTimestampUs ?? 0;

                if (!IsLegalCoverTimestamp(first,timing.DurationUs)) return new(null, new InvalidDataException("First valid video frame is unavailable."));

                bool wasLive = timing.EvidenceState != NeutralEvidenceState.NotApplicable && timing.EvidenceState != NeutralEvidenceState.Unknown;

                notCarried?.Add(new NotCarriedItem { Item = "CoverTimestamp", Reason = $"Source cover unavailable; using first valid video frame at {first}us; selected static image retained.",

                    Outcome = wasLive

                        ? (preservationPolicy == PreservationPolicy.Strict ? PreservationOutcome.Unsupported : PreservationOutcome.PartiallyPreserved)

                        : PreservationOutcome.DiscardedNotApplicable });

                return new(first, null);

            }



            if (requestedTimestampUs is long requested)

            {

                if (!IsLegalCoverTimestamp(requested, timing.DurationUs))

                {

                    if (preservationPolicy == PreservationPolicy.BestEffort && timing.DurationUs is long duration && duration > 0)

                    {

                        long clamped = timing.FirstValidFrameTimestampUs ?? 0;

                        if (!IsLegalCoverTimestamp(clamped, timing.DurationUs))

                            return new(null, new InvalidDataException("First valid video frame is unavailable."));

                        notCarried?.Add(new NotCarriedItem

                        {

                            Item = "CoverTimestamp",

                            Reason = $"Requested key-photo timestamp {requested}us outside video; using first valid frame at {clamped}us",

                            Outcome = PreservationOutcome.PartiallyPreserved

                        });

                        return new(clamped, null);

                    }

                    return new(null, new InvalidDataException("The requested key-photo timestamp must be within the known final video duration."));

                }



                return new(requested, null);

            }



            switch (timing.EvidenceState)

            {

                case NeutralEvidenceState.Verified:

                case NeutralEvidenceState.VerifiedPreserved:

                case NeutralEvidenceState.VerifiedConverted:

                    if (timing.CoverTimestampUs is not long verifiedTimestamp ||

                        !IsLegalCoverTimestamp(verifiedTimestamp, timing.DurationUs))

                    {

                        if (preservationPolicy == PreservationPolicy.BestEffort && timing.DurationUs is long duration && duration > 0)

                        {

                            long raw = timing.CoverTimestampUs ?? 0;

                            long clamped = timing.FirstValidFrameTimestampUs ?? 0;

                            notCarried?.Add(new NotCarriedItem

                            {

                                Item = "CoverTimestamp",

                                Reason = $"Source cover timestamp {raw}us unavailable/outside video; using first valid frame at {clamped}us",

                                Outcome = PreservationOutcome.PartiallyPreserved

                            });

                            return new(clamped, null);

                        }

                        return new(null, new InvalidDataException("Verified neutral cover timing must be within the known final video duration."));

                    }



                    return new(verifiedTimestamp, null);



                case NeutralEvidenceState.NotApplicable when timing.CoverTimestampUs is null && timing.DurationUs is > 0:

                    return FirstFrameFallback();



                case NeutralEvidenceState.NotApplicable:

                    if (preservationPolicy == PreservationPolicy.BestEffort && timing.DurationUs is > 0)

                        return FirstFrameFallback();

                    return new(null, new InvalidDataException("NotApplicable neutral timing cannot include a source cover timestamp."));



                default:

                    if (preservationPolicy == PreservationPolicy.BestEffort && timing.DurationUs is > 0)

                        return FirstFrameFallback();

                    return new(null, new InvalidDataException("Neutral cover timing is unknown; an explicit in-range key-photo timestamp is required."));

            }

        }



        private static bool IsLegalCoverTimestamp(long timestampUs, long? durationUs) =>

            timestampUs >= 0 && durationUs is long duration && duration > 0 && timestampUs < duration;



        // Choose a free-looking name without creating a placeholder file. The

        // publication transaction owns the final no-replace operation; if an

        // external writer wins after this candidate check, publication fails

        // closed and preserves that writer's object.

        private static bool TryNormalizePath(string? path, out string normalized)
        {
            normalized = string.Empty;
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                normalized = Path.GetFullPath(path).ToUpperInvariant();
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        private static string? DualFileCompanionExtension(TargetProtocol targetProtocol) => targetProtocol switch
        {
            TargetProtocol.AppleLivePhoto => ".MOV",
            TargetProtocol.VivoLegacyDualFile => ".MP4",
            _ => null
        };

        private static (string CandidatePath, string ReservationKey, string? CompanionReservationKey) AllocateUniqueOutputPathCandidate(

            string directory,

            string fileName,

            string? companionExtension = null)

        {

            string nameWithoutExtension = Path.GetFileNameWithoutExtension(fileName);

            string extension = Path.GetExtension(fileName);

            for (int ordinal = 1; ordinal < 999; ordinal++)

            {

                string candidateName = ordinal == 1

                    ? fileName

                    : $"{nameWithoutExtension} ({ordinal}){extension}";

                string candidate = Path.Combine(directory, candidateName);

                if (TryReserveCandidate(candidate, companionExtension, out string? reservationKey, out string? companionKey))

                    return (candidate, reservationKey!, companionKey);

            }



            while (true)

            {

                string candidate = Path.Combine(

                    directory,

                    $"{nameWithoutExtension} ({Guid.NewGuid():N}){extension}");

                if (TryReserveCandidate(candidate, companionExtension, out string? reservationKey, out string? companionKey))

                    return (candidate, reservationKey!, companionKey);

            }

        }



        private static bool TryReserveCandidate(string candidate, string? companionExtension, out string? reservationKey, out string? companionReservationKey)

        {

            string fullPath = Path.GetFullPath(candidate);
            string? companionPath = companionExtension is null
                ? null
                : Path.GetFullPath(Path.ChangeExtension(fullPath, companionExtension));
            bool reserveCompanion = companionPath is not null && !string.Equals(companionPath, fullPath, StringComparison.OrdinalIgnoreCase);

            reservationKey = null;
            companionReservationKey = null;

            if (File.Exists(fullPath) || Directory.Exists(fullPath))

                return false;

            if (reserveCompanion && (File.Exists(companionPath!) || Directory.Exists(companionPath!)))

                return false;

            if (!s_outputPathCandidates.TryAdd(fullPath, 0))

                return false;

            if (reserveCompanion && !s_outputPathCandidates.TryAdd(companionPath!, 0))

            {

                s_outputPathCandidates.TryRemove(fullPath, out _);

                return false;

            }



            if (File.Exists(fullPath) || Directory.Exists(fullPath) ||
                (reserveCompanion && (File.Exists(companionPath!) || Directory.Exists(companionPath!))))

            {

                s_outputPathCandidates.TryRemove(fullPath, out _);

                if (reserveCompanion)

                    s_outputPathCandidates.TryRemove(companionPath!, out _);

                return false;

            }



            reservationKey = fullPath;
            companionReservationKey = reserveCompanion ? companionPath : null;

            return true;

        }



        // Async pause-wait that does NOT block a thread-pool thread.

        // The paused worker is represented as an uncompleted Task rather than

        // a parked OS thread, so cancellation and Set() both propagate cleanly.

        private static async Task WaitPauseAsync(ManualResetEventSlim pauseEvent, CancellationToken token)

        {

            if (token.IsCancellationRequested) return;

            if (pauseEvent.IsSet) return;



            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Registered waits observe the signal without parking a worker.

            // Cancellation must retire the actual wait, not merely its proxy task.

            RegisteredWaitHandle wait = ThreadPool.RegisterWaitForSingleObject(

                pauseEvent.WaitHandle,

                static (state, _) => ((TaskCompletionSource<bool>)state!).TrySetResult(true),

                tcs, Timeout.Infinite, executeOnlyOnce: true);

            try

            {

                using var reg = token.Register(() => tcs.TrySetResult(false));

                await tcs.Task.ConfigureAwait(false);

            }

            finally

            {

                wait.Unregister(null);

            }

        }



        // 单个文件对合并处理。

        // imagePath: 源图片路径。

        // videoPath: 源视频路径。

        // baseName: 输出文件名基础部分。

        // options: 运行配置。

        // tempDir: 保留以兼容既有调用方；重建流程使用每次调用独占的 MediaWorkspace。

        // token: 取消令牌。

        // 返回: (是否成功, 结果描述)

        public static async Task<(bool IsSuccess, string Details)> ProcessSinglePairAsync(

            string imagePath,

            string videoPath,

            string baseName,

            int taskIndex,

            LivePhotoMergeRunOptions options,

            string tempDir,

            CancellationToken token)

        {

            _ = tempDir;

            ProductOperationOutcome outcome = await ProcessSinglePairWithOutcomeAsync(

                imagePath, videoPath, baseName, taskIndex, options, token).ConfigureAwait(false);

            if (outcome.Status == ProductOperationStatus.Cancelled) throw new OperationCanceledException(token);

            return (outcome.IsSuccess, outcome.Details);

        }



        internal static Task<ProductOperationOutcome> ProcessSinglePairWithOutcomeAsync(

            string imagePath, string videoPath, string baseName, int taskIndex,

            LivePhotoMergeRunOptions options, CancellationToken token,

            NeutralPreparationSessionCache? preparationCache = null)

        {

            ArgumentNullException.ThrowIfNull(options);

            return ProcessingPipelineRouter.RunRebuiltAsync("merge", () => ProcessSinglePairRebuiltAsync(

                imagePath, videoPath, baseName, taskIndex, options, SelectionIntent.UserComposition, true, token, preparationCache));

        }



        internal static Task<ProductOperationOutcome> ProcessSinglePairWithOutcomeAsync(

            string imagePath, string videoPath, string baseName, int taskIndex,

            LivePhotoMergeRunOptions options, string tempDir, CancellationToken token,

            NeutralPreparationSessionCache? preparationCache = null)

        {

            _ = tempDir;

            return ProcessSinglePairWithOutcomeAsync(imagePath, videoPath, baseName, taskIndex, options, token, preparationCache);

        }

    }

}
