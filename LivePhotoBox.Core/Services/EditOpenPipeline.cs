/*
 * EditOpenPipeline.cs
 *
 * 统一媒体打开与拖拽加载管线服务（C# Control Plane）。
 * 对应重构路线图 EP4 — Unified Open / Drag & Drop Pipeline。
 *
 * 核心架构原则：
 * 1. 统一入口：不论拖拽、列表点击、文件选择器均通过 OpenMediaAsync 提交。
 * 2. 严格代数与取消保护：请求自动递增 Generation，并终止前序进行的异步 inspection。
 * 3. 严格状态机：Closed -> Loading -> Ready。异常与取消强制 fail-closed（回到 Closed）。
 * 4. 独立于 UI 线程：无 WinUI / DispatcherQueue 依赖，完全可独立单元测试。
 * 5. 多文件/文件夹拖拽安全：自动发现成对实况照片，且仅自动打开第一个主媒体，杜绝竞态。
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;

namespace LivePhotoBox.Services;

/// <summary>
/// 统一媒体打开与拖拽加载管线。
/// </summary>
public sealed class EditOpenPipeline : IDisposable
{
    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".heic", ".heif", ".jpg", ".jpeg", ".png", ".webp", ".bmp"
    };

    private static readonly StringComparer NaturalFileNameComparer = StringComparer.Create(
        CultureInfo.InvariantCulture, CompareOptions.NumericOrdering | CompareOptions.IgnoreCase);

    private static readonly HashSet<string> SupportedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mov", ".mp4"
    };

    public static bool IsSupportedImage(string? ext) =>
        !string.IsNullOrEmpty(ext) && SupportedImageExtensions.Contains(ext);

    public static bool IsSupportedVideo(string? ext) =>
        !string.IsNullOrEmpty(ext) && SupportedVideoExtensions.Contains(ext);

    public static bool IsSupportedMedia(string? ext) =>
        IsSupportedImage(ext) || IsSupportedVideo(ext);

    private readonly object _stateLock = new();
    private readonly ISourceInspector _inspector;
    private int _generation;
    private CancellationTokenSource? _activeCts;

    /// <summary>当前正在查看/编辑的统一媒体文档领域模型（未就绪或已关闭为 null）</summary>
    public EditDocument? CurrentDocument { get; private set; }

    /// <summary>当前会话生命周期状态</summary>
    public EditSessionState SessionState { get; private set; } = EditSessionState.Closed;

    /// <summary>当前代数计数器</summary>
    public int CurrentGeneration => Volatile.Read(ref _generation);

    /// <summary>当前主媒体路径</summary>
    public string? CurrentPrimaryPath => CurrentDocument?.PrimaryPath;

    /// <summary>当前是否打开了有效文档</summary>
    public bool HasDocument => CurrentDocument != null;

    /// <summary>当前文档变更事件通知</summary>
    public event Action<EditDocument?>? DocumentChanged;

    /// <summary>会话状态变更事件通知</summary>
    public event Action<EditSessionState>? SessionStateChanged;

    public EditOpenPipeline(ISourceInspector? inspector = null)
    {
        _inspector = inspector ?? new SourceInspector();
    }

    /// <summary>
    /// 打开指定主媒体文件。
    /// </summary>
    public Task<bool> OpenMediaAsync(string primaryPath, CancellationToken cancellationToken = default)
    {
        return OpenMediaAsync(new EditOpenRequest(primaryPath), cancellationToken);
    }

    /// <summary>
    /// 执行统一媒体打开流程。
    /// 包含代数递增、前序取消、格式校验、状态机转换与 Native Inspection 接入。
    /// </summary>
    public async Task<bool> OpenMediaAsync(EditOpenRequest request, CancellationToken cancellationToken = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.PrimaryPath))
        {
            if (CurrentDocument == null)
            {
                SessionState = EditSessionState.Closed;
                SessionStateChanged?.Invoke(SessionState);
            }
            return false;
        }

        string primaryPath = request.PrimaryPath;
        string ext = Path.GetExtension(primaryPath);

        // 1. 输入校验：文件必须存在且格式受支持
        if (!File.Exists(primaryPath) || !IsSupportedMedia(ext))
        {
            if (CurrentDocument == null)
            {
                SessionState = EditSessionState.Closed;
                SessionStateChanged?.Invoke(SessionState);
            }
            return false;
        }

        // 2. 确立新的请求代数，并取消前序正在进行的异步任务
        int myGen;
        CancellationTokenSource? oldCts;
        CancellationToken token;
        lock (_stateLock)
        {
            myGen = Interlocked.Increment(ref _generation);
            oldCts = _activeCts;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeCts = cts;
            token = cts.Token;
            SessionState = EditSessionState.Loading;
        }
        try { oldCts?.Cancel(); } catch { }
        try { oldCts?.Dispose(); } catch { }

        // 3. 切换状态到 Loading 并创建初始占位文档
        SessionStateChanged?.Invoke(EditSessionState.Loading);

        // 3.5 纯多图帧序列打开（≥2 张图片直接创建 ImageSequence 文档）
        if (request.SequenceImagePaths is { Count: >= 2 } rawSeq)
        {
            var validSeq = rawSeq
                .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) && IsSupportedImage(Path.GetExtension(p)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (validSeq.Length >= 2)
            {
                var placeholder = EditDocument.FromImageSequence(validSeq);
                CurrentDocument = placeholder;
                DocumentChanged?.Invoke(CurrentDocument);

                try
                {
                    token.ThrowIfCancellationRequested();
                    if (myGen != Volatile.Read(ref _generation)) return false;

                    uint w = 0;
                    uint h = 0;
                    ImageContainer container = ImageContainer.Unknown;
                    EditMetadataFacts? seqMetadata = null;
                    string firstExt = Path.GetExtension(validSeq[0]);
                    bool isNativePhotoFmt = firstExt.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                            firstExt.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                                            firstExt.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
                                            firstExt.Equals(".heif", StringComparison.OrdinalIgnoreCase);

                    if (isNativePhotoFmt)
                    {
                        try
                        {
                            var facts = await _inspector.InspectAsync(validSeq[0], null, token).ConfigureAwait(false);
                            if (facts.PrimaryImage is { IsPresent: true } still)
                            {
                                w = (uint)Math.Max(0, still.Width);
                                h = (uint)Math.Max(0, still.Height);
                                container = still.Container;
                            }
                            var photo = await NativeMediaService.ReadPhotoMetadataAsync(validSeq[0], token).ConfigureAwait(false);
                            var color = await NativeMediaService.ReadEditorPhotoColorAsync(validSeq[0], facts.Protocol,
                                container, facts.GainMap?.IsPresent == true, token).ConfigureAwait(false);
                            seqMetadata = new EditMetadataFacts { DateTaken = photo?.CaptureTime, Photo = photo, PhotoColor = color };
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            LogService.Debug($"[EditOpenPipeline] Sequence first-image inspect skipped: {ex.Message}", LogSource.System);
                        }
                    }

                    token.ThrowIfCancellationRequested();
                    if (myGen != Volatile.Read(ref _generation)) return false;

                    var readyDoc = EditDocument.FromImageSequence(validSeq, w, h, container, seqMetadata);
                    return TryCommitReady(myGen, readyDoc);
                }
                catch (OperationCanceledException)
                {
                    TryFailClosed(myGen);
                    return false;
                }
                catch (Exception ex)
                {
                    LogService.Error($"[EditOpenPipeline] OpenMediaAsync(ImageSequence) failed: {ex.Message}", ex, LogSource.System);
                    TryFailClosed(myGen);
                    return false;
                }
            }
        }

        bool isVideo = IsSupportedVideo(ext);
        EditDocument initialDoc;
        if (isVideo)
        {
            initialDoc = EditDocument.FromVideo(primaryPath);
        }
        else if (!string.IsNullOrEmpty(request.MotionPath))
        {
            bool pairedExists = File.Exists(request.MotionPath);
            initialDoc = EditDocument.FromLivePhoto(
                primaryPath,
                request.MotionPath,
                LivePhotoType.DualFile,
                LivePhotoProtocolType.Unknown,
                pairState: pairedExists ? EditPairState.Complete : EditPairState.MissingVideo);
        }
        else
        {
            initialDoc = EditDocument.FromPhoto(primaryPath);
        }

        if (!TryCommitInitialDocument(myGen, initialDoc))
            return false;

        // 4. 异步执行 Native Inspection 探测媒体事实
        try
        {
            token.ThrowIfCancellationRequested();
            if (myGen != Volatile.Read(ref _generation))
                return false;

            SourceMediaFacts? facts = null;
            if (isVideo && string.IsNullOrEmpty(request.MotionPath))
            {
                try
                {
                    facts = await _inspector.InspectAsync(primaryPath, request.MotionPath, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is SourceInspectionException or NotSupportedException or InvalidDataException)
                {
                    LogService.Debug($"[EditOpenPipeline] InspectAsync skipped for standalone video '{primaryPath}', probing video directly: {ex.Message}", LogSource.System);
                }

                if (facts?.MotionVideo is not { IsPresent: true })
                {
                    var probe = await NativeMediaService.TryProbeVideoAsync(primaryPath, token).ConfigureAwait(false);
                    if (!probe.Succeeded || probe.Facts is not { } vf)
                    {
                        throw new InvalidDataException(probe.Diagnostic ?? $"Failed to probe standalone video '{primaryPath}'.");
                    }

                    token.ThrowIfCancellationRequested();
                    if (myGen != Volatile.Read(ref _generation))
                        return false;

                    int estFrames = vf.DurationSeconds > 0 && vf.Fps > 0
                        ? (int)Math.Round(vf.DurationSeconds * vf.Fps)
                        : 0;

                    var videoDoc = EditDocument.FromVideo(
                        primaryPath,
                        vf.Width,
                        vf.Height,
                        vf.DurationSeconds,
                        vf.Fps,
                        vf.Container,
                        vf.Codec,
                        vf.HasAudio) with
                    {
                        RotationDegrees = vf.RotationDegrees,
                        TotalFrames = estFrames,
                        Metadata = new EditMetadataFacts
                        {
                            Video = await NativeMediaService.ReadEditorVideoAsync(primaryPath, 0, 0, token).ConfigureAwait(false)
                        }
                    };
                    token.ThrowIfCancellationRequested();
                    return TryCommitReady(myGen, videoDoc);
                }
            }
            else
            {
                bool isNonNativeStill = ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                                        ext.Equals(".webp", StringComparison.OrdinalIgnoreCase) ||
                                        ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase);
                if (isNonNativeStill)
                {
                    var photoDoc = EditDocument.FromPhoto(primaryPath);
                    return TryCommitReady(myGen, photoDoc);
                }

                if (request.PreInspectedFacts != null)
                {
                    facts = request.PreInspectedFacts;
                }
                else
                {
                    try
                    {
                        facts = await _inspector.InspectAsync(primaryPath, request.MotionPath, token).ConfigureAwait(false);
                    }
                    catch (SourceInspectionException ex) when (
                        string.IsNullOrEmpty(request.MotionPath) &&
                        ex.Category == SourceInspectionFailureCategory.Ambiguous &&
                        ex.Stage == SourceInspectionStage.Pairing)
                    {
                        // Orphan pairing metadata on a standalone still photo (e.g. vivo legacy trailer or
                        // MPF+Apple-CID JPEG without its companion video): open cleanly as a NonLive still
                        // image so the user can inspect, edit, or compose it with a motion video.
                        var independent = await NativeMediaService.TryInspectComponentWithPlanAsync(
                            1, primaryPath, null, token).ConfigureAwait(false);
                        if (!independent.Succeeded || independent.Source is null)
                            throw;
                        using var independentPlan = independent.Source;
                        facts = independentPlan.Facts with { Protocol = SourceProtocol.NonLive, MotionVideo = null };
                    }
                }
            }

            token.ThrowIfCancellationRequested();
            if (myGen != Volatile.Read(ref _generation))
                return false;

            LivePhotoType livePhotoType = LivePhotoType.None;
            EditPairState pairState = EditPairState.NotApplicable;

            if (facts.Protocol != SourceProtocol.NonLive && facts.Protocol != SourceProtocol.Unknown)
            {
                if (!string.IsNullOrEmpty(request.MotionPath))
                {
                    livePhotoType = LivePhotoType.DualFile;
                    pairState = File.Exists(request.MotionPath) ? EditPairState.Complete : EditPairState.MissingVideo;
                }
                else if (facts.MotionVideo is { IsPresent: true, SourceIndex: 0 })
                {
                    livePhotoType = ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
                                    ext.Equals(".heif", StringComparison.OrdinalIgnoreCase)
                        ? LivePhotoType.SingleFileHeic
                        : LivePhotoType.SingleFileJpeg;
                }
            }

            EditMetadataFacts? metadata = null;
            if (facts.PrimaryImage is { IsPresent: true, Container: ImageContainer.Jpeg or ImageContainer.Heic } still)
            {
                var photo = await NativeMediaService.ReadPhotoMetadataAsync(primaryPath, token).ConfigureAwait(false);
                var color = await NativeMediaService.ReadEditorPhotoColorAsync(primaryPath, facts.Protocol,
                    still.Container, facts.GainMap?.IsPresent == true, token).ConfigureAwait(false);
                metadata = new EditMetadataFacts { DateTaken = photo?.CaptureTime, Photo = photo, PhotoColor = color };
            }
            if (facts.MotionVideo is { IsPresent: true } motion && pairState != EditPairState.MissingVideo)
            {
                string videoPath = request.MotionPath ?? primaryPath;
                var video = await NativeMediaService.ReadEditorVideoAsync(videoPath, Math.Max(0, motion.ByteOffset),
                    Math.Max(0, motion.ByteLength), token).ConfigureAwait(false);
                metadata = (metadata ?? new EditMetadataFacts()) with { Video = video };
            }

            var finalDoc = EditDocumentMapper.FromInspectedFacts(
                primaryPath,
                request.MotionPath,
                livePhotoType,
                pairState,
                facts,
                metadata);

            token.ThrowIfCancellationRequested();

            // 5. 原子提交就绪状态（在锁内校验代数，防止过时打开覆盖新文档）
            return TryCommitReady(myGen, finalDoc);
        }
        catch (OperationCanceledException)
        {
            TryFailClosed(myGen);
            return false;
        }
        catch (Exception ex)
        {
            LogService.Error($"[EditOpenPipeline] OpenMediaAsync failed for '{primaryPath}': {ex.Message}", ex, LogSource.System);
            TryFailClosed(myGen);
            return false;
        }
    }

    private bool TryCommitInitialDocument(int expectedGen, EditDocument doc)
    {
        lock (_stateLock)
        {
            if (expectedGen != _generation) return false;
            CurrentDocument = doc;
        }
        DocumentChanged?.Invoke(doc);
        return true;
    }

    private bool TryCommitReady(int expectedGen, EditDocument doc)
    {
        lock (_stateLock)
        {
            if (expectedGen != _generation) return false;
            CurrentDocument = doc;
            SessionState = EditSessionState.Ready;
        }
        DocumentChanged?.Invoke(doc);
        SessionStateChanged?.Invoke(EditSessionState.Ready);
        return true;
    }

    private void TryFailClosed(int expectedGen)
    {
        lock (_stateLock)
        {
            if (expectedGen != _generation) return;
            CurrentDocument = null;
            SessionState = EditSessionState.Closed;
        }
        DocumentChanged?.Invoke(null);
        SessionStateChanged?.Invoke(EditSessionState.Closed);
    }

    private void FailClosed()
    {
        lock (_stateLock)
        {
            CurrentDocument = null;
            SessionState = EditSessionState.Closed;
        }
        DocumentChanged?.Invoke(null);
        SessionStateChanged?.Invoke(EditSessionState.Closed);
    }

    /// <summary>
    /// 关闭当前会话并取消所有进行中的任务。
    /// </summary>
    public void Close()
    {
        CancellationTokenSource? oldCts;
        lock (_stateLock)
        {
            Interlocked.Increment(ref _generation);
            oldCts = _activeCts;
            _activeCts = null;
        }
        try { oldCts?.Cancel(); } catch { }
        try { oldCts?.Dispose(); } catch { }

        FailClosed();
    }

    /// <summary>
    /// 发现、展开并配对一组输入文件/目录路径中的合法媒体项。
    /// </summary>
    public Task<IReadOnlyList<EditOpenCandidate>> DiscoverCandidatesAsync(
        IEnumerable<string> paths,
        CancellationToken cancellationToken = default)
    {
        return DiscoverCandidatesAsync(paths, autoDiscoverCompanionInFolder: true, cancellationToken);
    }

    /// <summary>
    /// 发现、展开并配对一组输入文件/目录路径中的合法媒体项。
    /// 当传入单个文件且 <paramref name="autoDiscoverCompanionInFolder"/> 为 true 时，
    /// 会在同目录内执行协议认证配对（同文件名优先 + Apple CID / vivo ID 跨文件名匹配），
    /// 并对未通过协议认证的同名文件提供非强绑定的建议路径。
    /// </summary>
    public async Task<IReadOnlyList<EditOpenCandidate>> DiscoverCandidatesAsync(
        IEnumerable<string> paths,
        bool autoDiscoverCompanionInFolder,
        CancellationToken cancellationToken = default)
    {
        if (paths == null) return Array.Empty<EditOpenCandidate>();

        // 1. 展开目录并过滤受支持的媒体扩展名
        var allFiles = new List<string>();
        bool hasExplicitDirectoryInput = false;
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            if (Directory.Exists(p))
            {
                hasExplicitDirectoryInput = true;
                try
                {
                    var files = Directory.EnumerateFiles(p, "*.*", SearchOption.TopDirectoryOnly)
                        .Where(f => IsSupportedMedia(Path.GetExtension(f)));
                    allFiles.AddRange(files);
                }
                catch (Exception ex)
                {
                    LogService.Warn($"[EditOpenPipeline] Failed to enumerate directory '{p}': {ex.Message}", ex.ToString(), LogSource.System);
                }
            }
            else if (File.Exists(p) && IsSupportedMedia(Path.GetExtension(p)))
            {
                allFiles.Add(p);
            }
        }

        var existingPaths = allFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (existingPaths.Count == 0) return Array.Empty<EditOpenCandidate>();

        // 1.5 单文件打开：先识别单文件实况；若非单文件实况，再在同目录检索协议认证的双文件搭档
        if (existingPaths.Count == 1 && !hasExplicitDirectoryInput && autoDiscoverCompanionInFolder)
        {
            var singleCandidate = await DiscoverSingleFileWithCompanionAsync(existingPaths[0], cancellationToken).ConfigureAwait(false);
            return new[] { singleCandidate };
        }

        var images = existingPaths.Where(p => IsSupportedImage(Path.GetExtension(p))).ToList();
        var videos = existingPaths.Where(p => IsSupportedVideo(Path.GetExtension(p))).ToList();

        var pairedVideos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pairedImages = new Dictionary<string, (string VideoPath, SourceProtocol Protocol, SourceMediaFacts Facts)>(StringComparer.OrdinalIgnoreCase);

        // 2. 双文件配对识别（基于 Native Inspector）
        foreach (var imagePath in images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var videoPath in videos)
            {
                if (pairedVideos.Contains(videoPath)) continue;

                try
                {
                    var facts = await _inspector.InspectAsync(imagePath, videoPath, cancellationToken).ConfigureAwait(false);
                    if (facts.Protocol is SourceProtocol.AppleLivePhoto or SourceProtocol.VivoLegacyDualFile &&
                        facts.MotionVideo is { IsPresent: true, SourceIndex: 1 })
                    {
                        pairedImages[imagePath] = (videoPath, facts.Protocol, facts);
                        pairedVideos.Add(videoPath);
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogService.Debug($"[EditOpenPipeline] Dual-file inspect failed for '{imagePath}' and '{videoPath}': {ex.Message}", LogSource.System);
                }
            }
        }

        // 2.5 用户显式传入 1 图 + 1 视频且无原生协议配对：合并为“制作草稿”候选，避免丢弃第二个文件
        if (existingPaths.Count == 2 && images.Count == 1 && videos.Count == 1 && pairedImages.Count == 0)
        {
            var imgPath = images[0];
            var vidPath = videos[0];
            var (size, date) = ReadFileStats(imgPath, vidPath);
            return new[]
            {
                new EditOpenCandidate
                {
                    PrimaryPath = imgPath,
                    MotionPath = null,
                    ComposedVideoPath = vidPath,
                    LivePhotoType = LivePhotoType.None,
                    Protocol = SourceProtocol.NonLive,
                    AppendedVideoLength = 0,
                    TotalByteSize = size,
                    DateModified = date
                }
            };
        }

        // 2.6 用户传入 ≥2 张纯静态图片（不含视频、且均非单文件实况）：归并为一个“多图帧序列”制作候选（按文件名自然排序）
        if (images.Count >= 2 && videos.Count == 0 && pairedImages.Count == 0)
        {
            bool anyLivePhoto = false;
            foreach (var img in images)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string imgExt = Path.GetExtension(img);
                if (imgExt.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                    imgExt.Equals(".webp", StringComparison.OrdinalIgnoreCase) ||
                    imgExt.Equals(".bmp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try
                {
                    var facts = await _inspector.InspectAsync(img, null, cancellationToken).ConfigureAwait(false);
                    if (facts.MotionVideo is { IsPresent: true, SourceIndex: 0 } &&
                        facts.Protocol is not (SourceProtocol.NonLive or SourceProtocol.Unknown))
                    {
                        anyLivePhoto = true;
                        break;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            if (!anyLivePhoto)
            {
                var ordered = images
                    .OrderBy(p => Path.GetFileName(p), NaturalFileNameComparer)
                    .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                long totalBytes = 0;
                DateTime latestMod = DateTime.MinValue;
                foreach (var img in ordered)
                {
                    var (sz, dt) = ReadFileStats(img, null);
                    totalBytes += sz;
                    if (dt > latestMod) latestMod = dt;
                }
                return new[]
                {
                    new EditOpenCandidate
                    {
                        PrimaryPath = ordered[0],
                        MotionPath = null,
                        SequenceImagePaths = ordered,
                        LivePhotoType = LivePhotoType.None,
                        Protocol = SourceProtocol.NonLive,
                        AppendedVideoLength = 0,
                        TotalByteSize = totalBytes,
                        DateModified = latestMod
                    }
                };
            }
        }

        // 3. 构建候选事实列表
        var candidates = new List<EditOpenCandidate>();
        var processed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in existingPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (processed.Contains(path) || pairedVideos.Contains(path))
                continue;

            string ext = Path.GetExtension(path);
            bool isImage = IsSupportedImage(ext);
            LivePhotoType type = LivePhotoType.None;
            string? pairedVideo = null;
            SourceProtocol protocol = SourceProtocol.NonLive;
            long appendedLen = 0;
            SourceMediaFacts? inspectedFacts = null;

            if (isImage && pairedImages.TryGetValue(path, out var pair))
            {
                type = LivePhotoType.DualFile;
                pairedVideo = pair.VideoPath;
                protocol = pair.Protocol;
                inspectedFacts = pair.Facts;
            }
            else if (isImage)
            {
                try
                {
                    var facts = await _inspector.InspectAsync(path, null, cancellationToken).ConfigureAwait(false);
                    inspectedFacts = facts;
                    protocol = facts.Protocol;
                    if (facts.MotionVideo is { IsPresent: true, SourceIndex: 0 } motionVideo &&
                        protocol is not (SourceProtocol.NonLive or SourceProtocol.Unknown))
                    {
                        type = ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                            ? LivePhotoType.SingleFileJpeg
                            : LivePhotoType.SingleFileHeic;
                        appendedLen = motionVideo.ByteLength;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogService.Debug($"[EditOpenPipeline] Single-file inspect failed for '{path}': {ex.Message}", LogSource.System);
                }
            }

            var (size, date) = ReadFileStats(path, pairedVideo);

            candidates.Add(new EditOpenCandidate
            {
                PrimaryPath = path,
                MotionPath = pairedVideo,
                LivePhotoType = type,
                Protocol = protocol,
                AppendedVideoLength = appendedLen,
                TotalByteSize = size,
                DateModified = date,
                PreInspectedFacts = inspectedFacts
            });

            processed.Add(path);
            if (pairedVideo != null) processed.Add(pairedVideo);
        }

        return candidates;
    }

    private async Task<EditOpenCandidate> DiscoverSingleFileWithCompanionAsync(
        string singlePath,
        CancellationToken cancellationToken)
    {
        string ext = Path.GetExtension(singlePath);
        bool singleIsImage = IsSupportedImage(ext);
        SourceProtocol singleProtocol = SourceProtocol.NonLive;
        SourceMediaFacts? singleInspectedFacts = null;

        // 1. 先检查图片本身是否为单文件实况（避免无谓扫描目录）
        if (singleIsImage)
        {
            try
            {
                var facts = await _inspector.InspectAsync(singlePath, null, cancellationToken).ConfigureAwait(false);
                singleInspectedFacts = facts;
                singleProtocol = facts.Protocol;
                if (facts.MotionVideo is { IsPresent: true, SourceIndex: 0 } motionVideo &&
                    singleProtocol is not (SourceProtocol.NonLive or SourceProtocol.Unknown))
                {
                    var (singleSize, singleDate) = ReadFileStats(singlePath, null);
                    return new EditOpenCandidate
                    {
                        PrimaryPath = singlePath,
                        MotionPath = null,
                        LivePhotoType = ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                        ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                            ? LivePhotoType.SingleFileJpeg
                            : LivePhotoType.SingleFileHeic,
                        Protocol = singleProtocol,
                        AppendedVideoLength = motionVideo.ByteLength,
                        TotalByteSize = singleSize,
                        DateModified = singleDate,
                        PreInspectedFacts = facts
                    };
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogService.Debug($"[EditOpenPipeline] Single-file inspect failed for '{singlePath}': {ex.Message}", LogSource.System);
            }
        }

        // 2. 检索同目录异性媒体文件（只限同层目录）
        string? directory = Path.GetDirectoryName(singlePath);
        string? firstSameStemPartner = null;

        if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
        {
            List<string> siblings;
            try
            {
                siblings = Directory.EnumerateFiles(directory, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(f => !string.Equals(f, singlePath, StringComparison.OrdinalIgnoreCase) &&
                                (singleIsImage ? IsSupportedVideo(Path.GetExtension(f)) : IsSupportedImage(Path.GetExtension(f))))
                    .ToList();
            }
            catch (Exception ex)
            {
                LogService.Debug($"[EditOpenPipeline] Directory scan failed for '{directory}': {ex.Message}", LogSource.System);
                siblings = new List<string>();
            }

            if (siblings.Count > 0)
            {
                string targetStem = Path.GetFileNameWithoutExtension(singlePath);
                var sameStemSiblings = siblings
                    .Where(s => string.Equals(Path.GetFileNameWithoutExtension(s), targetStem, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                firstSameStemPartner = sameStemSiblings.FirstOrDefault();

                // Pass 1：同文件名协议校验
                foreach (var sibling in sameStemSiblings)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string imgPath = singleIsImage ? singlePath : sibling;
                    string vidPath = singleIsImage ? sibling : singlePath;
                    if (await TryVerifyDualFilePairAsync(imgPath, vidPath, cancellationToken).ConfigureAwait(false) is { } matchedPair)
                    {
                        var (pairSize, pairDate) = ReadFileStats(imgPath, vidPath);
                        return new EditOpenCandidate
                        {
                            PrimaryPath = imgPath,
                            MotionPath = vidPath,
                            LivePhotoType = LivePhotoType.DualFile,
                            Protocol = matchedPair.Protocol,
                            AppendedVideoLength = 0,
                            TotalByteSize = pairSize,
                            DateModified = pairDate,
                            PreInspectedFacts = matchedPair.Facts
                        };
                    }
                }

                // Pass 2：跨文件名协议标识匹配（Apple CID / vivo ID），仅在真实 SourceInspector 下启用快读
                if (_inspector is SourceInspector)
                {
                    var crossMatch = await TryFindCrossNameProtocolCompanionAsync(
                        singlePath, singleIsImage, siblings, cancellationToken).ConfigureAwait(false);
                    if (crossMatch != null)
                        return crossMatch;
                }
            }
        }

        // 3. 未找到认证搭档：回退单文件（若有同名异性文件，附带非阻塞关联建议，绝不静默强绑）
        var (size, date) = ReadFileStats(singlePath, null);
        return new EditOpenCandidate
        {
            PrimaryPath = singlePath,
            MotionPath = null,
            SuggestedCompanionPath = firstSameStemPartner,
            LivePhotoType = LivePhotoType.None,
            Protocol = singleProtocol,
            AppendedVideoLength = 0,
            TotalByteSize = size,
            DateModified = date,
            PreInspectedFacts = singleInspectedFacts
        };
    }

    private async Task<(SourceProtocol Protocol, SourceMediaFacts Facts)?> TryVerifyDualFilePairAsync(
        string imagePath,
        string videoPath,
        CancellationToken cancellationToken)
    {
        try
        {
            var facts = await _inspector.InspectAsync(imagePath, videoPath, cancellationToken).ConfigureAwait(false);
            if (facts.Protocol is SourceProtocol.AppleLivePhoto or SourceProtocol.VivoLegacyDualFile &&
                facts.MotionVideo is { IsPresent: true, SourceIndex: 1 })
            {
                return (facts.Protocol, facts);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Debug($"[EditOpenPipeline] Dual-file verification failed for '{imagePath}' + '{videoPath}': {ex.Message}", LogSource.System);
        }

        return null;
    }

    private async Task<EditOpenCandidate?> TryFindCrossNameProtocolCompanionAsync(
        string singlePath,
        bool singleIsImage,
        IReadOnlyList<string> siblings,
        CancellationToken cancellationToken)
    {
        try
        {
            using var session = new DiscoveryInspectionSession();
            uint expectedSelfRole = singleIsImage ? 1u : 2u;
            uint expectedSiblingRole = singleIsImage ? 2u : 1u;

            foreach (var cap in new[] { DiscoveryCapability.AppleId, DiscoveryCapability.VivoId })
            {
                cancellationToken.ThrowIfCancellationRequested();
                var selfCandidate = await session.ReadFastCandidateAsync(singlePath, cancellationToken, cap).ConfigureAwait(false);
                string? selfId = NormalizeDiscoveryId(selfCandidate?.Pairing, expectedSelfRole, cap);
                if (string.IsNullOrEmpty(selfId))
                    continue;

                foreach (var sibling in siblings)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sibCandidate = await session.ReadFastCandidateAsync(sibling, cancellationToken, cap).ConfigureAwait(false);
                    string? sibId = NormalizeDiscoveryId(sibCandidate?.Pairing, expectedSiblingRole, cap);
                    if (!string.Equals(selfId, sibId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string imgPath = singleIsImage ? singlePath : sibling;
                    string vidPath = singleIsImage ? sibling : singlePath;
                    if (await TryVerifyDualFilePairAsync(imgPath, vidPath, cancellationToken).ConfigureAwait(false) is { } matchedPair)
                    {
                        var (pairSize, pairDate) = ReadFileStats(imgPath, vidPath);
                        return new EditOpenCandidate
                        {
                            PrimaryPath = imgPath,
                            MotionPath = vidPath,
                            LivePhotoType = LivePhotoType.DualFile,
                            Protocol = matchedPair.Protocol,
                            AppendedVideoLength = 0,
                            TotalByteSize = pairSize,
                            DateModified = pairDate,
                            PreInspectedFacts = matchedPair.Facts
                        };
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Debug($"[EditOpenPipeline] Cross-name protocol discovery failed for '{singlePath}': {ex.Message}", LogSource.System);
        }

        return null;
    }

    private static string? NormalizeDiscoveryId(
        DiscoveryPairingCandidate? pairing,
        uint expectedRole,
        DiscoveryCapability cap)
    {
        if (pairing == null || pairing.Role != expectedRole || string.IsNullOrWhiteSpace(pairing.Identifier))
            return null;

        if (cap == DiscoveryCapability.AppleId)
            return Guid.TryParse(pairing.Identifier, out var uuid) ? uuid.ToString("D") : null;

        return pairing.Identifier.Trim();
    }

    private static (long Size, DateTime Date) ReadFileStats(string primaryPath, string? companionPath)
    {
        long size = 0;
        DateTime date = DateTime.MinValue;
        try
        {
            var fi = new FileInfo(primaryPath);
            size = fi.Length;
            date = fi.LastWriteTime;
            if (!string.IsNullOrEmpty(companionPath) && File.Exists(companionPath))
                size += new FileInfo(companionPath).Length;
        }
        catch
        {
        }

        return (size, date);
    }

    /// <summary>
    /// 处理拖拽文件集：自动识别所有候选媒体，但仅自动打开列表中的首个主媒体。
    /// 其余候选文件仅作为发现项返回，不进行并发抢占式打开。
    /// </summary>
    public async Task<EditDropResult> ProcessDroppedFilesAsync(
        IEnumerable<string> paths,
        CancellationToken cancellationToken = default)
    {
        var candidates = await DiscoverCandidatesAsync(paths, cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return new EditDropResult
            {
                Candidates = Array.Empty<EditOpenCandidate>(),
                OpenedRequest = null,
                Succeeded = false
            };
        }

        var first = candidates[0];
        var request = new EditOpenRequest(first.PrimaryPath, first.MotionPath)
        {
            SequenceImagePaths = first.SequenceImagePaths,
            PreInspectedFacts = first.PreInspectedFacts
        };
        bool opened = await OpenMediaAsync(request, cancellationToken).ConfigureAwait(false);

        return new EditDropResult
        {
            Candidates = candidates,
            OpenedRequest = request,
            Succeeded = opened
        };
    }

    public void Dispose()
    {
        Close();
    }
}
