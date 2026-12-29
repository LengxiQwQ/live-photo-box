using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.IO;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Models;

/// <summary>
/// 编辑草稿中的单项变更类别，用于派生待保存摘要与编码边界。
/// </summary>
public enum EditDraftChangeKind
{
    CoverFrame = 0,
    ReplacedCover = 1,
    ReplacedVideo = 3,
    Rotation = 5,
    FlipHorizontal = 6,
    Trim = 7,
    AudioVolume = 8,
    RemoveAudio = 9,
    TargetProtocol = 13,
    TargetFormat = 14,
    CaptureDateTime = 15,
    StripGps = 16,
    StripCameraModel = 17,
    TimelineClips = 20,
    PhotoMetadata = 21,
    CanvasFitMode = 22,
    ClipAudio = 23
}

/// <summary>
/// 多图序列 / 外部图片尺寸与基准画布不一致时的适配方式。
/// </summary>
public enum SequenceCanvasFitMode
{
    /// <summary>保持原比例等比缩放（多余区域填充黑边，不裁切内容）</summary>
    ContainLetterbox = 0,
    /// <summary>保持原比例居中裁切填满画布</summary>
    CoverCrop = 1
}

/// <summary>
/// 封面图片来源语义类别（统一替代分散的 V1 封面字段）。
/// </summary>
public enum EditCoverSourceKind
{
    /// <summary>保持原静态照片作为封面</summary>
    OriginalStill = 0,
    /// <summary>用户替换为外部静态图片</summary>
    ExternalImage = 1,
    /// <summary>从时间轴上的某个帧/片段选取作为封面</summary>
    TimelineFrame = 2
}

/// <summary>
/// 统一的不可变封面选择事实模型（单一权威源，Wave 5 后完全取代分散的封面字段）。
/// </summary>
public sealed record EditCoverSelection
{
    public EditCoverSourceKind Kind { get; init; } = EditCoverSourceKind.OriginalStill;
    public string? ImagePath { get; init; }
    public Guid? OccurrenceId { get; init; }
    public Guid? ClipId { get; init; }
    public long? SourceUs { get; init; }
    public int? SourceFrameIndex { get; init; }
    public string? ExternalVideoPath { get; init; }
    public long? LinkedTimelineUs { get; init; }
    public bool FollowsClip { get; init; } = true;
    /// <summary>
    /// 指示该封面状态是否源于用户显式操作（选帧、换图或手动重对齐）；
    /// 自动跟随裁剪/剪辑而更新的锚点时间戳为 <c>false</c>，不触发“封面已修改”标记。
    /// </summary>
    public bool IsUserOverride { get; init; } = true;

    public bool Equals(EditCoverSelection? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return Kind == other.Kind &&
               StringComparer.OrdinalIgnoreCase.Equals(ImagePath, other.ImagePath) &&
               OccurrenceId == other.OccurrenceId &&
               ClipId == other.ClipId &&
               SourceUs == other.SourceUs &&
               SourceFrameIndex == other.SourceFrameIndex &&
               StringComparer.OrdinalIgnoreCase.Equals(ExternalVideoPath, other.ExternalVideoPath) &&
               LinkedTimelineUs == other.LinkedTimelineUs &&
               FollowsClip == other.FollowsClip &&
               IsUserOverride == other.IsUserOverride;
    }

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(Kind);
        hc.Add(ImagePath, StringComparer.OrdinalIgnoreCase);
        hc.Add(OccurrenceId);
        hc.Add(ClipId);
        hc.Add(SourceUs);
        hc.Add(SourceFrameIndex);
        hc.Add(ExternalVideoPath, StringComparer.OrdinalIgnoreCase);
        hc.Add(LinkedTimelineUs);
        hc.Add(FollowsClip);
        hc.Add(IsUserOverride);
        return hc.ToHashCode();
    }
}

/// <summary>
/// 基于当前打开文档对 <see cref="EditDraftState"/> 评估出的纯派生摘要。
/// </summary>
public sealed record EditDraftEvaluation
{
    public bool IsDirty { get; init; }
    public bool HasCoverChange { get; init; }
    public bool HasVideoAssetChange { get; init; }
    public bool HasTransformChange { get; init; }
    public bool HasTrimChange { get; init; }
    public bool HasAudioChange { get; init; }
    public bool HasFrameEdits { get; init; }
    public bool HasProtocolOrFormatChange { get; init; }
    public bool HasMetadataChange { get; init; }

    /// <summary>目标协议或封装格式要求视频转码（编解码器转换或 Apple All-Intra 转码）</summary>
    public bool RequiresFormatTranscode { get; init; }

    /// <summary>是否必须触发视频轨重新编码（否则可走无损 Copy Remux）</summary>
    public bool RequiresVideoReencode { get; init; }

    /// <summary>源图含 HDR GainMap 且选用视频帧作为新封面时，封面将生成 SDR</summary>
    public bool WillDegradeHdrCoverToSdr { get; init; }

    /// <summary>按固定顺序排列的变更类别清单</summary>
    public IReadOnlyList<EditDraftChangeKind> ChangeKinds { get; init; } = Array.Empty<EditDraftChangeKind>();
}

/// <summary>
/// 编辑页非破坏性编辑草稿模型（纯不可变事实记录，无文件 I/O 或 UI 依赖）。
/// 所有操作先修改草稿并进入撤销/重做栈，最后由保存副本管线一次性落盘。
/// </summary>
public sealed record EditDraftState
{
    /// <summary>统一封面选择事实模型（优先于分散的 V1 封面字段）。</summary>
    public EditCoverSelection? CoverSelection { get; init; }

    // [LEGACY V1 - WAVE 5 REMOVAL]
    // null = use the imported association. A position with no time explicitly
    // unlinks the still. Extraction coordinates below stay in source time.
    internal readonly record struct CoverPosition(long? TimelineUs, bool FollowsFrame);
    internal CoverPosition? Position { get; init; }

    public int? SelectedCoverFrameIndex { get; init; }
    public long? SelectedCoverTimestampUs { get; init; }
    public string? ReplacedCoverPath { get; init; }

    public string? ReplacedVideoPath { get; init; }

    public int RotationDegrees { get; init; }
    public bool FlipHorizontal { get; init; }

    public int VolumePercent { get; init; } = 100;
    public bool RemoveAudioTrack { get; init; }

    /// <summary>片段式波纹时间轴的视频片段序列（为空时表示尚未做片段级改写）</summary>
    public ImmutableList<TimelineVideoClip> VideoClips { get; init; } = ImmutableList<TimelineVideoClip>.Empty;

    /// <summary>片段式波纹时间轴的音频片段序列</summary>
    public ImmutableList<TimelineAudioClip> AudioClips { get; init; } = ImmutableList<TimelineAudioClip>.Empty;

    /// <summary>用户是否显式清空了时间轴上的所有音频片段（用于区分原本无音轨视频与主动清空音频）</summary>
    public bool AudioTrackExplicitlyCleared { get; init; }

    /// <summary>默认音画联动（分割/删段/拖边/换序时音视频同步）</summary>
    public bool IsAudioLinked { get; init; } = true;

    /// <summary>封面帧所属视频片段 ID（用于片段换序/切分时优先跟随原片段）</summary>
    public Guid? SelectedCoverClipId { get; init; }

    /// <summary>图片序列/外部图片的画布比例适配模式（等比黑边 / 居中铺满裁切）</summary>
    public SequenceCanvasFitMode CanvasFitMode { get; init; } = SequenceCanvasFitMode.ContainLetterbox;

    public TargetProtocol? TargetProtocol { get; init; }
    public OutputMediaFormat? TargetMediaFormat { get; init; }

    public DateTime? CaptureDateTimeOverride { get; init; }
    internal string PhotoMetadataChanges { get; init; } = string.Empty;

    /// <summary>
    /// 显式无损清除 GPS IFD 与动态视频位置信息的隐私意图标志（与 <see cref="PhotoMetadataChanges"/> 统一生效，零像素重编码）。
    /// </summary>
    public bool StripGpsLocation { get; init; }

    /// <summary>
    /// 显式无损清除相机/镜头型号及 QuickTime 机型键的隐私意图标志（与 <see cref="PhotoMetadataChanges"/> 统一生效，零像素重编码）。
    /// </summary>
    public bool StripCameraModel { get; init; }

    /// <summary>为指定文档创建干净初始草稿。</summary>
    public static EditDraftState CreateInitial(EditDocument? document = null)
    {
        _ = document;
        return new EditDraftState();
    }

    /// <summary>通过统一 <see cref="EditCoverSelection"/> 模型更新封面状态，并同步兼容 V1 字段。</summary>
    public EditDraftState WithCoverSelection(EditCoverSelection? selection)
    {
        if (selection is null)
            return WithOriginalCover();

        if (selection.Kind == EditCoverSourceKind.ExternalImage)
        {
            if (string.IsNullOrWhiteSpace(selection.ImagePath))
                throw new ArgumentException("ExternalImage cover selection requires a non-empty ImagePath.", nameof(selection));

            return this with
            {
                CoverSelection = selection,
                ReplacedCoverPath = selection.ImagePath,
                SelectedCoverFrameIndex = null,
                SelectedCoverTimestampUs = null,
                SelectedCoverClipId = null,
                Position = selection.LinkedTimelineUs.HasValue || !selection.FollowsClip
                    ? new CoverPosition(selection.LinkedTimelineUs, selection.FollowsClip)
                    : null
            };
        }

        if (selection.Kind == EditCoverSourceKind.TimelineFrame)
        {
            if (selection.SourceFrameIndex is < 0)
                throw new ArgumentOutOfRangeException(nameof(selection), "SourceFrameIndex must be >= 0.");
            if (selection.SourceUs is < 0)
                throw new ArgumentOutOfRangeException(nameof(selection), "SourceUs must be >= 0.");

            return this with
            {
                CoverSelection = selection,
                ReplacedCoverPath = null,
                SelectedCoverClipId = selection.ClipId,
                SelectedCoverFrameIndex = selection.SourceFrameIndex,
                SelectedCoverTimestampUs = selection.SourceUs,
                Position = selection.LinkedTimelineUs.HasValue || !selection.FollowsClip
                    ? new CoverPosition(selection.LinkedTimelineUs, selection.FollowsClip)
                    : null
            };
        }

        // OriginalStill
        return this with
        {
            CoverSelection = selection,
            ReplacedCoverPath = null,
            SelectedCoverClipId = null,
            SelectedCoverFrameIndex = null,
            SelectedCoverTimestampUs = null,
            Position = selection.IsUserOverride && (selection.LinkedTimelineUs.HasValue || !selection.FollowsClip)
                ? new CoverPosition(selection.LinkedTimelineUs, selection.FollowsClip)
                : null
        };
    }

    /// <summary>
    /// 在时间轴裁剪或剪辑后自动重新锚定封面对应时间戳：
    /// 若用户尚未主动修改封面（原静态照片未被覆盖），保持 <see cref="EditCoverSelection.IsUserOverride"/> 为 <c>false</c>
    /// 以避免误报“封面已修改”；若用户此前已显式换图/选帧/手动重对齐，则保留原有来源与 <c>IsUserOverride = true</c>。
    /// </summary>
    public EditDraftState WithReanchoredCover(long? linkedTimelineUs, bool preserveFollowsClip = false)
    {
        bool hasExplicitUserCover =
            CoverSelection is { IsUserOverride: true } ||
            (CoverSelection is null &&
             (!string.IsNullOrWhiteSpace(ReplacedCoverPath) ||
              SelectedCoverClipId.HasValue ||
              SelectedCoverFrameIndex.HasValue ||
              SelectedCoverTimestampUs.HasValue ||
              Position.HasValue));

        EditCoverSelection existing = ResolveEffectiveCoverSelection();
        EditCoverSelection reanchored = existing with
        {
            ClipId = preserveFollowsClip ? existing.ClipId : null,
            LinkedTimelineUs = linkedTimelineUs,
            FollowsClip = preserveFollowsClip && existing.FollowsClip,
            IsUserOverride = hasExplicitUserCover
        };
        return WithCoverSelection(reanchored);
    }

    /// <summary>解析当前生效的统一封面选择模型（自动桥接 V1 分散封面字段）。</summary>
    public EditCoverSelection ResolveEffectiveCoverSelection()
    {
        if (CoverSelection is not null)
            return CoverSelection;

        if (!string.IsNullOrWhiteSpace(ReplacedCoverPath))
        {
            return new EditCoverSelection
            {
                Kind = EditCoverSourceKind.ExternalImage,
                ImagePath = ReplacedCoverPath,
                LinkedTimelineUs = Position?.TimelineUs,
                FollowsClip = Position?.FollowsFrame ?? false
            };
        }

        if (SelectedCoverClipId.HasValue || SelectedCoverFrameIndex.HasValue || SelectedCoverTimestampUs.HasValue)
        {
            TimelineVideoClip? clip = SelectedCoverClipId is Guid cid
                ? VideoClips.FirstOrDefault(c => c.ClipId == cid)
                : null;
            return new EditCoverSelection
            {
                Kind = EditCoverSourceKind.TimelineFrame,
                ImagePath = clip?.DisplayImagePath,
                OccurrenceId = clip?.OccurrenceId,
                ClipId = SelectedCoverClipId,
                SourceUs = SelectedCoverTimestampUs,
                SourceFrameIndex = SelectedCoverFrameIndex,
                ExternalVideoPath = clip is { Kind: TimelineClipKind.ExternalVideo, AssetPath.Length: > 0 }
                    ? clip.AssetPath
                    : null,
                LinkedTimelineUs = Position?.TimelineUs,
                FollowsClip = Position?.FollowsFrame ?? true
            };
        }

        return new EditCoverSelection
        {
            Kind = EditCoverSourceKind.OriginalStill,
            LinkedTimelineUs = Position?.TimelineUs,
            FollowsClip = Position?.FollowsFrame ?? true
        };
    }

    public EditDraftState WithCoverFrame(int frameIndex, long timestampUs)
    {
        if (frameIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(frameIndex), "Frame index must be >= 0.");
        if (timestampUs < 0)
            throw new ArgumentOutOfRangeException(nameof(timestampUs), "Timestamp must be >= 0.");

        return this with
        {
            CoverSelection = null,
            Position = null,
            SelectedCoverClipId = null,
            SelectedCoverFrameIndex = frameIndex,
            SelectedCoverTimestampUs = timestampUs,
            ReplacedCoverPath = null
        };
    }

    public EditDraftState WithCoverClip(Guid clipId, long timestampUs)
    {
        if (timestampUs < 0)
            throw new ArgumentOutOfRangeException(nameof(timestampUs), "Timestamp must be >= 0.");

        return this with
        {
            CoverSelection = null,
            SelectedCoverFrameIndex = null,
            Position = null,
            SelectedCoverTimestampUs = timestampUs,
            SelectedCoverClipId = clipId,
            ReplacedCoverPath = null
        };
    }

    public EditDraftState WithOriginalCover()
    {
        return this with
        {
            CoverSelection = null,
            SelectedCoverFrameIndex = null,
            SelectedCoverTimestampUs = null,
            SelectedCoverClipId = null,
            Position = null,
            ReplacedCoverPath = null
        };
    }

    public EditDraftState WithReplacedCover(string coverPath)
    {
        if (string.IsNullOrWhiteSpace(coverPath))
            throw new ArgumentException("Cover path cannot be empty.", nameof(coverPath));

        return this with
        {
            CoverSelection = null,
            SelectedCoverFrameIndex = null,
            SelectedCoverTimestampUs = null,
            SelectedCoverClipId = null,
            Position = Position is { } anchor ? anchor with { FollowsFrame = false } : null,
            ReplacedCoverPath = coverPath
        };
    }

    public EditDraftState WithReplacedVideo(string videoPath)
    {
        if (string.IsNullOrWhiteSpace(videoPath))
            throw new ArgumentException("Video path cannot be empty.", nameof(videoPath));

        return ResetMotion() with { ReplacedVideoPath = videoPath };
    }

    public EditDraftState WithOriginalVideo() => ResetMotion();

    private EditDraftState ResetMotion()
    {
        EditCoverSelection? keptCoverSelection = CoverSelection is { Kind: EditCoverSourceKind.ExternalImage } ext
            ? ext with { LinkedTimelineUs = null, FollowsClip = false }
            : null;
        return WithResetTimelineClips() with
        {
            CoverSelection = keptCoverSelection,
            ReplacedVideoPath = null,
            Position = null,
            SelectedCoverTimestampUs = null,
            SelectedCoverFrameIndex = null,
            RotationDegrees = 0,
            FlipHorizontal = false,
            VolumePercent = 100,
            RemoveAudioTrack = false,
            AudioTrackExplicitlyCleared = false,
            IsAudioLinked = true,
            CanvasFitMode = SequenceCanvasFitMode.ContainLetterbox
        };
    }

    public bool UsesImageSequence(EditDocument doc)
    {
        if (!RemoveAudioTrack && AudioClips.Any(a => !a.IsSilenceSpacer && !a.IsMuted))
            return false;

        return VideoClips.Count == 0
            ? doc.MediaKind == EditMediaKind.ImageSequence && ReplacedVideoPath is null
            : VideoClips.All(c => c.Kind == TimelineClipKind.ExternalImage && c.DisplayImagePath != null);
    }

    public string? ExternalVideoSource => VideoClips.FirstOrDefault(c => c.Kind == TimelineClipKind.ExternalVideo || c.Original?.Kind == TimelineClipKind.ExternalVideo)?.AssetPath;

    /// <summary>
    /// 统一枚举草稿与可选文档引用的所有外部素材文件路径（自动去重并跳过定格占位符）。
    /// 供 <see cref="ValidateAssets"/> 与 <see cref="LivePhotoBox.Services.SourceFileOverwriteGuard"/> 共享。
    /// </summary>
    public IEnumerable<string> EnumerateExternalAssetPaths(EditDocument? doc = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static bool Accept(string? path, HashSet<string> visited) =>
            !string.IsNullOrWhiteSpace(path) && visited.Add(path);

        if (Accept(ReplacedCoverPath, seen)) yield return ReplacedCoverPath!;
        if (Accept(ReplacedVideoPath, seen)) yield return ReplacedVideoPath!;

        if (CoverSelection is { } cover)
        {
            if (Accept(cover.ImagePath, seen)) yield return cover.ImagePath!;
            if (Accept(cover.ExternalVideoPath, seen)) yield return cover.ExternalVideoPath!;
        }

        foreach (var clip in VideoClips)
        {
            if (Accept(clip.AssetPath, seen)) yield return clip.AssetPath!;
            if (Accept(clip.FrameImagePath, seen)) yield return clip.FrameImagePath!;
            if (Accept(clip.HeldImagePath, seen)) yield return clip.HeldImagePath!;
        }

        foreach (var audio in AudioClips)
        {
            if (Accept(audio.AssetPath, seen)) yield return audio.AssetPath!;
        }

        if (doc != null && VideoClips.Count == 0 && UsesImageSequence(doc))
        {
            foreach (string path in doc.SequenceImagePaths)
            {
                if (Accept(path, seen)) yield return path;
            }
        }
    }

    public void ValidateAssets(EditDocument doc)
    {
        foreach (string path in EnumerateExternalAssetPaths(doc))
        {
            if (!File.Exists(path))
                throw new FileNotFoundException($"找不到素材 {Path.GetFileName(path)} / Missing file", path);
        }
    }

    public EditDraftState RelinkAsset(string previous, string replacement)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(previous);
        ArgumentException.ThrowIfNullOrWhiteSpace(replacement);
        bool Match(string? path) => string.Equals(path, previous, StringComparison.OrdinalIgnoreCase);
        string? ReplacePath(string? path) => Match(path) ? replacement : path;
        return this with
        {
            CoverSelection = CoverSelection is null
                ? null
                : CoverSelection with
                {
                    ImagePath = ReplacePath(CoverSelection.ImagePath),
                    ExternalVideoPath = ReplacePath(CoverSelection.ExternalVideoPath)
                },
            ReplacedCoverPath = ReplacePath(ReplacedCoverPath),
            ReplacedVideoPath = ReplacePath(ReplacedVideoPath),
            VideoClips = VideoClips.ConvertAll(c => c with
            {
                AssetPath = ReplacePath(c.AssetPath),
                FrameImagePath = ReplacePath(c.FrameImagePath),
                HeldImagePath = ReplacePath(c.HeldImagePath)
            }),
            AudioClips = AudioClips.ConvertAll(c => c with { AssetPath = ReplacePath(c.AssetPath) })
        };
    }

    public EditDraftState WithRotationDelta(int deltaDegrees)
    {
        if (deltaDegrees % 90 != 0)
            throw new ArgumentOutOfRangeException(nameof(deltaDegrees), "Rotation delta must be a multiple of 90 degrees.");

        int normalized = ((RotationDegrees + deltaDegrees) % 360 + 360) % 360;
        return this with { RotationDegrees = normalized };
    }

    public EditDraftState WithToggleFlipHorizontal()
    {
        return this with { FlipHorizontal = !FlipHorizontal };
    }

    public EditDraftState WithAudio(int volumePercent, bool removeAudioTrack)
    {
        int clamped = Math.Clamp(volumePercent, 0, 200);
        return this with
        {
            VolumePercent = clamped,
            RemoveAudioTrack = removeAudioTrack
        };
    }

    public EditDraftState WithTargetOutput(TargetProtocol? protocol, OutputMediaFormat? format)
    {
        return this with
        {
            TargetProtocol = protocol,
            TargetMediaFormat = format
        };
    }

    public EditDraftState WithMetadataChanges(DateTime? captureDateTimeOverride, bool stripGps, bool stripCamera)
    {
        return this with
        {
            CaptureDateTimeOverride = captureDateTimeOverride,
            StripGpsLocation = stripGps,
            StripCameraModel = stripCamera
        };
    }

    public EditDraftState WithTimelineClips(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        bool? isAudioLinked = null,
        Guid? selectedCoverClipId = null,
        bool updateCoverClipId = false,
        bool? audioTrackExplicitlyCleared = null)
    {
        ArgumentNullException.ThrowIfNull(videoClips);
        ArgumentNullException.ThrowIfNull(audioClips);
        bool nextAudioCleared = audioTrackExplicitlyCleared
            ?? (audioClips.Count > 0
                ? false
                : (AudioTrackExplicitlyCleared || AudioClips.Count > 0));
        return this with
        {
            VideoClips = videoClips,
            AudioClips = audioClips,
            AudioTrackExplicitlyCleared = nextAudioCleared,
            IsAudioLinked = isAudioLinked ?? IsAudioLinked,
            SelectedCoverClipId = updateCoverClipId ? selectedCoverClipId : SelectedCoverClipId
        };
    }

    public EditDraftState WithAudioLinked(bool isAudioLinked)
    {
        if (IsAudioLinked == isAudioLinked)
            return this;
        return this with { IsAudioLinked = isAudioLinked };
    }

    public EditDraftState WithCanvasFitMode(SequenceCanvasFitMode mode)
    {
        if (CanvasFitMode == mode)
            return this;
        return this with { CanvasFitMode = mode };
    }

    public EditDraftState WithCoverFrame(int frameIndex, long timestampUs, Guid? clipId)
    {
        return WithCoverFrame(frameIndex, timestampUs) with { SelectedCoverClipId = clipId };
    }

    public EditDraftState WithResetTimelineClips()
    {
        bool resetCoverSelection = CoverSelection is { Kind: EditCoverSourceKind.TimelineFrame } or
                                                     { Kind: EditCoverSourceKind.OriginalStill, IsUserOverride: false };
        if (VideoClips.Count == 0 && AudioClips.Count == 0 && !AudioTrackExplicitlyCleared &&
            SelectedCoverClipId is null && Position is null && !resetCoverSelection)
            return this;
        return this with
        {
            VideoClips = ImmutableList<TimelineVideoClip>.Empty,
            AudioClips = ImmutableList<TimelineAudioClip>.Empty,
            AudioTrackExplicitlyCleared = false,
            Position = null,
            SelectedCoverClipId = null,
            CoverSelection = resetCoverSelection ? null : CoverSelection
        };
    }

    public bool HasModifiedTimelineClips(EditDocument? document = null)
    {
        if (VideoClips.Count == 0 && AudioClips.Count == 0)
            return false;

        if (VideoClips.Count > 0 && AudioClips.Count == 0 &&
            (AudioTrackExplicitlyCleared || (document?.HasAudio ?? false)))
        {
            return true;
        }

        long sourceDur = document?.DurationUs ?? (VideoClips.Count > 0 ? VideoClips[0].SourceDurationUs : 0L);
        bool sourceHasAudio = document?.HasAudio ?? AudioClips.Count > 0;
        return !TimelineProjection.IsUnmodifiedSingleSource(VideoClips, AudioClips, sourceDur, sourceHasAudio);
    }

    /// <summary>评估草稿相对于当前文档的所有变更与编码要求。</summary>
    public EditDraftEvaluation Evaluate(EditDocument? document = null)
    {
        var changes = new List<EditDraftChangeKind>();

        bool hasReplacedCover = !string.IsNullOrWhiteSpace(ReplacedCoverPath) ||
                                CoverSelection is { Kind: EditCoverSourceKind.ExternalImage, ImagePath.Length: > 0 };
        bool hasSelectedFrameCover = !hasReplacedCover && IsCoverFrameDifferentFromDocument(document);
        bool hasCoverPositionOverride = CoverSelection is not null
            ? CoverSelection.IsUserOverride &&
              (CoverSelection.Kind == EditCoverSourceKind.OriginalStill ||
               CoverSelection.LinkedTimelineUs.HasValue ||
               !CoverSelection.FollowsClip)
            : Position.HasValue;
        bool hasCoverChange = hasReplacedCover || hasSelectedFrameCover || hasCoverPositionOverride;

        if (hasReplacedCover)
            changes.Add(EditDraftChangeKind.ReplacedCover);
        else if (hasCoverChange)
            changes.Add(EditDraftChangeKind.CoverFrame);

        bool hasVideoAssetChange = !string.IsNullOrWhiteSpace(ReplacedVideoPath);
        if (hasVideoAssetChange)
            changes.Add(EditDraftChangeKind.ReplacedVideo);

        bool hasRotation = RotationDegrees != 0;
        bool hasFlip = FlipHorizontal;
        bool hasTransformChange = hasRotation || hasFlip;
        if (hasRotation) changes.Add(EditDraftChangeKind.Rotation);
        if (hasFlip) changes.Add(EditDraftChangeKind.FlipHorizontal);

        long sourceDur = document?.DurationUs is > 0
            ? document.DurationUs
            : (VideoClips.Count > 0 ? VideoClips[0].SourceDurationUs : 0L);

        bool isSingleSourceVideo = VideoClips.Count == 1 &&
                                   VideoClips[0].Kind == TimelineClipKind.VideoSource &&
                                   string.IsNullOrWhiteSpace(VideoClips[0].AssetPath) &&
                                   string.IsNullOrWhiteSpace(VideoClips[0].DisplayImagePath) &&
                                   !VideoClips[0].HasCustomTime;

        bool hasSingleClipTrim = isSingleSourceVideo &&
                                 (VideoClips[0].SourceStartUs > 0 ||
                                  (sourceDur > 0 && (sourceDur - VideoClips[0].SourceEndUs) > 1_000L));

        bool hasStructuralAudioChange = false;
        if (AudioClips.Count > 1)
        {
            hasStructuralAudioChange = true;
        }
        else if (AudioClips.Count == 1)
        {
            var ac = AudioClips[0];
            if (ac.IsSilenceSpacer ||
                !string.IsNullOrWhiteSpace(ac.AssetPath) ||
                !isSingleSourceVideo ||
                ac.SourceStartUs != VideoClips[0].SourceStartUs ||
                ac.SourceEndUs != VideoClips[0].SourceEndUs ||
                ac.FixedStartUs.GetValueOrDefault() != 0L ||
                ac.LinkedOffsetUs.GetValueOrDefault() != 0L)
            {
                hasStructuralAudioChange = true;
            }
        }

        bool hasAudioTrackRemovedInClips = AudioTrackExplicitlyCleared ||
                                           (VideoClips.Count > 0 && AudioClips.Count == 0 && (document?.HasAudio ?? false));
        bool hasClipAudioMutation = AudioClips.Any(ac =>
            !ac.IsSilenceSpacer &&
            (ac.IsMuted || ac.VolumePercent != 100 || !string.IsNullOrWhiteSpace(ac.AssetPath)));
        bool hasStructuralTimelineEdits = (VideoClips.Count > 0 && !isSingleSourceVideo) || hasStructuralAudioChange;

        bool hasTrimChange = hasSingleClipTrim;
        if (hasTrimChange && !hasStructuralTimelineEdits)
            changes.Add(EditDraftChangeKind.Trim);

        bool hasAudioChange = RemoveAudioTrack || hasAudioTrackRemovedInClips || VolumePercent != 100 || hasClipAudioMutation;
        if (RemoveAudioTrack || hasAudioTrackRemovedInClips)
        {
            changes.Add(EditDraftChangeKind.RemoveAudio);
        }
        else
        {
            if (VolumePercent != 100)
                changes.Add(EditDraftChangeKind.AudioVolume);
            if (hasClipAudioMutation)
                changes.Add(EditDraftChangeKind.ClipAudio);
        }

        bool hasFrameEdits = hasStructuralTimelineEdits;
        if (hasFrameEdits)
            changes.Add(EditDraftChangeKind.TimelineClips);

        bool hasProtocolChange = TargetProtocol.HasValue;
        bool hasFormatChange = TargetMediaFormat.HasValue;
        bool hasProtocolOrFormatChange = hasProtocolChange || hasFormatChange;
        if (hasProtocolChange) changes.Add(EditDraftChangeKind.TargetProtocol);
        if (hasFormatChange) changes.Add(EditDraftChangeKind.TargetFormat);

        bool hasDateOverride = CaptureDateTimeOverride.HasValue &&
                               (CaptureDateTimeOverride.Value != document?.Metadata.DateTaken || !string.IsNullOrWhiteSpace(ReplacedCoverPath));
        bool hasPhotoMetadata = !string.IsNullOrEmpty(PhotoMetadataChanges);
        bool hasMetadataChange = hasDateOverride || StripGpsLocation || StripCameraModel || hasPhotoMetadata;
        if (hasPhotoMetadata) changes.Add(EditDraftChangeKind.PhotoMetadata);
        if (hasDateOverride) changes.Add(EditDraftChangeKind.CaptureDateTime);
        if (StripGpsLocation) changes.Add(EditDraftChangeKind.StripGps);
        if (StripCameraModel) changes.Add(EditDraftChangeKind.StripCameraModel);

        bool hasCanvasFitChange = CanvasFitMode != SequenceCanvasFitMode.ContainLetterbox;
        if (hasCanvasFitChange) changes.Add(EditDraftChangeKind.CanvasFitMode);

        bool requiresFormatTranscode = false;
        if (document != null &&
            (hasProtocolChange || hasFormatChange) &&
            (document.IsLivePhoto || document.MediaKind == EditMediaKind.Video || !string.IsNullOrWhiteSpace(ReplacedVideoPath)) &&
            (!TargetProtocol.HasValue || OutputProfileResolver.GetSupportedFormatsForProtocol(TargetProtocol.Value).Count > 0))
        {
            var profile = OutputProfileResolver.ResolveEffective(document, this);
            var req = profile.MediaRequirement;
            bool codecMismatch = req.VideoCodec is not (VideoCodec.Copy or VideoCodec.Unknown) &&
                                 document.VideoCodec != VideoCodec.Unknown &&
                                 req.VideoCodec != document.VideoCodec;
            bool requiresAllIntra = req.RequireAllIntra && document.SourceProtocol != SourceProtocol.AppleLivePhoto;
            requiresFormatTranscode = codecMismatch || requiresAllIntra;
        }

        bool requiresVideoReencode = hasTransformChange || hasTrimChange || hasAudioChange || hasFrameEdits ||
                                     hasCanvasFitChange || requiresFormatTranscode ||
                                     (document != null && UsesImageSequence(document));
        bool willDegradeHdrCoverToSdr = document?.HasGainMap == true && hasSelectedFrameCover;

        return new EditDraftEvaluation
        {
            IsDirty = changes.Count > 0,
            HasCoverChange = hasCoverChange,
            HasVideoAssetChange = hasVideoAssetChange,
            HasTransformChange = hasTransformChange,
            HasTrimChange = hasTrimChange,
            HasAudioChange = hasAudioChange,
            HasFrameEdits = hasFrameEdits,
            HasProtocolOrFormatChange = hasProtocolOrFormatChange,
            HasMetadataChange = hasMetadataChange,
            RequiresFormatTranscode = requiresFormatTranscode,
            RequiresVideoReencode = requiresVideoReencode,
            WillDegradeHdrCoverToSdr = willDegradeHdrCoverToSdr,
            ChangeKinds = changes
        };
    }

    private bool IsCoverFrameDifferentFromDocument(EditDocument? document)
    {
        if (CoverSelection is { Kind: EditCoverSourceKind.TimelineFrame } sel)
        {
            if (sel.ClipId.HasValue || sel.OccurrenceId.HasValue || !string.IsNullOrWhiteSpace(sel.ImagePath) ||
                !string.IsNullOrWhiteSpace(sel.ExternalVideoPath))
            {
                return true;
            }
            var existingSel = document?.CurrentKeyPhoto;
            if (existingSel is null)
                return sel.SourceFrameIndex.HasValue || sel.SourceUs.HasValue;
            if (sel.SourceFrameIndex.HasValue && existingSel.FrameIndex >= 0)
                return sel.SourceFrameIndex.Value != existingSel.FrameIndex;
            if (sel.SourceUs.HasValue)
                return sel.SourceUs.Value != existingSel.TimestampUs;
            return false;
        }

        if (SelectedCoverClipId.HasValue || (Position.HasValue && SelectedCoverFrameIndex.HasValue))
            return true;

        if (!SelectedCoverFrameIndex.HasValue && !SelectedCoverTimestampUs.HasValue)
            return false;

        var existing = document?.CurrentKeyPhoto;
        if (existing is null)
            return true;

        if (SelectedCoverFrameIndex.HasValue && existing.FrameIndex >= 0)
            return SelectedCoverFrameIndex.Value != existing.FrameIndex;

        if (SelectedCoverTimestampUs.HasValue)
            return SelectedCoverTimestampUs.Value != existing.TimestampUs;

        return true;
    }

    public bool Equals(EditDraftState? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;

        return Equals(CoverSelection, other.CoverSelection) &&
               Position == other.Position &&
               SelectedCoverFrameIndex == other.SelectedCoverFrameIndex &&
               SelectedCoverTimestampUs == other.SelectedCoverTimestampUs &&
               StringComparer.OrdinalIgnoreCase.Equals(ReplacedCoverPath, other.ReplacedCoverPath) &&
               StringComparer.OrdinalIgnoreCase.Equals(ReplacedVideoPath, other.ReplacedVideoPath) &&
               RotationDegrees == other.RotationDegrees &&
               FlipHorizontal == other.FlipHorizontal &&
               VolumePercent == other.VolumePercent &&
               RemoveAudioTrack == other.RemoveAudioTrack &&
               VideoClips.SequenceEqual(other.VideoClips) &&
               AudioClips.SequenceEqual(other.AudioClips) &&
               AudioTrackExplicitlyCleared == other.AudioTrackExplicitlyCleared &&
               IsAudioLinked == other.IsAudioLinked &&
               SelectedCoverClipId == other.SelectedCoverClipId &&
               CanvasFitMode == other.CanvasFitMode &&
               TargetProtocol == other.TargetProtocol &&
               TargetMediaFormat == other.TargetMediaFormat &&
               CaptureDateTimeOverride == other.CaptureDateTimeOverride &&
               PhotoMetadataChanges == other.PhotoMetadataChanges &&
               StripGpsLocation == other.StripGpsLocation &&
               StripCameraModel == other.StripCameraModel;
    }

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(CoverSelection);
        hc.Add(Position);
        hc.Add(SelectedCoverFrameIndex);
        hc.Add(SelectedCoverTimestampUs);
        hc.Add(ReplacedCoverPath, StringComparer.OrdinalIgnoreCase);
        hc.Add(ReplacedVideoPath, StringComparer.OrdinalIgnoreCase);
        hc.Add(RotationDegrees);
        hc.Add(FlipHorizontal);
        hc.Add(VolumePercent);
        hc.Add(RemoveAudioTrack);
        hc.Add(VideoClips.Count);
        foreach (var vc in VideoClips)
            hc.Add(vc);
        hc.Add(AudioClips.Count);
        foreach (var ac in AudioClips)
            hc.Add(ac);
        hc.Add(AudioTrackExplicitlyCleared);
        hc.Add(IsAudioLinked);
        hc.Add(SelectedCoverClipId);
        hc.Add(CanvasFitMode);
        hc.Add(TargetProtocol);
        hc.Add(TargetMediaFormat);
        hc.Add(CaptureDateTimeOverride);
        hc.Add(PhotoMetadataChanges);
        hc.Add(StripGpsLocation);
        hc.Add(StripCameraModel);
        return hc.ToHashCode();
    }
}
