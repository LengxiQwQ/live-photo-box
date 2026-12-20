using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.IO;
using LivePhotoBox.Media.Models;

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
    TrimRange = 7,
    AudioVolume = 8,
    RemoveAudio = 9,
    DeletedFrames = 10,
    InsertedFrames = 11,
    ExternalFrameEdits = 12,
    TargetProtocol = 13,
    TargetFormat = 14,
    CaptureDateTime = 15,
    StripGps = 16,
    StripCameraModel = 17,
    AutoFixDiagnostics = 18,
    MutedAudioRanges = 19,
    TimelineClips = 20,
    PhotoMetadata = 21,
    CanvasFitMode = 22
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
/// 草稿中待插入的视频帧指令。
/// </summary>
public sealed record EditInsertedFrame
{
    /// <summary>插入在该源帧索引之后（-1 表示插入到开头）</summary>
    public required int AfterFrameIndex { get; init; }

    /// <summary>待插入图片路径</summary>
    public required string ImagePath { get; init; }

    /// <summary>该插帧在视频中的持续时长（微秒，默认 33.33ms ≈ 30fps 一帧）</summary>
    public long DurationUs { get; init; } = 33_333;

    /// <summary>是否由时间轴当前帧复制而来的定格帧</summary>
    public bool IsFreezeCopy { get; init; }

    public bool Equals(EditInsertedFrame? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return AfterFrameIndex == other.AfterFrameIndex &&
               StringComparer.OrdinalIgnoreCase.Equals(ImagePath, other.ImagePath) &&
               DurationUs == other.DurationUs &&
               IsFreezeCopy == other.IsFreezeCopy;
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(
            AfterFrameIndex,
            StringComparer.OrdinalIgnoreCase.GetHashCode(ImagePath ?? string.Empty),
            DurationUs,
            IsFreezeCopy);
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

    public long? TrimStartUs { get; init; }
    public long? TrimEndUs { get; init; }

    public int VolumePercent { get; init; } = 100;
    public bool RemoveAudioTrack { get; init; }
    public ImmutableList<TimelineAudioRange> MutedAudioRanges { get; init; } = ImmutableList<TimelineAudioRange>.Empty;

    public ImmutableHashSet<int> DeletedFrameIndices { get; init; } = ImmutableHashSet<int>.Empty;
    public ImmutableList<EditInsertedFrame> InsertedFrames { get; init; } = ImmutableList<EditInsertedFrame>.Empty;
    public ImmutableDictionary<int, string> ExternallyEditedFrames { get; init; } = ImmutableDictionary<int, string>.Empty;

    /// <summary>片段式波纹时间轴的视频片段序列（为空时表示尚未做片段级改写）</summary>
    public ImmutableList<TimelineVideoClip> VideoClips { get; init; } = ImmutableList<TimelineVideoClip>.Empty;

    /// <summary>片段式波纹时间轴的音频片段序列</summary>
    public ImmutableList<TimelineAudioClip> AudioClips { get; init; } = ImmutableList<TimelineAudioClip>.Empty;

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
    public bool StripGpsLocation { get; init; }
    public bool StripCameraModel { get; init; }

    public bool AutoFixDiagnostics { get; init; }

    /// <summary>为指定文档创建干净初始草稿。</summary>
    public static EditDraftState CreateInitial(EditDocument? document = null)
    {
        _ = document;
        return new EditDraftState();
    }

    public EditDraftState WithCoverFrame(int frameIndex, long timestampUs)
    {
        if (frameIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(frameIndex), "Frame index must be >= 0.");
        if (timestampUs < 0)
            throw new ArgumentOutOfRangeException(nameof(timestampUs), "Timestamp must be >= 0.");

        return this with
        {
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

    private EditDraftState ResetMotion() =>
        WithResetTimelineClips().WithClearAllFrameEdits().WithClearMutedAudioRanges() with
        {
            ReplacedVideoPath = null, Position = null, SelectedCoverTimestampUs = null, SelectedCoverFrameIndex = null,
            TrimStartUs = null, TrimEndUs = null, RotationDegrees = 0, FlipHorizontal = false,
            VolumePercent = 100, RemoveAudioTrack = false, IsAudioLinked = true,
            CanvasFitMode = SequenceCanvasFitMode.ContainLetterbox
        };

    public bool UsesImageSequence(EditDocument doc) => VideoClips.Count == 0
        ? doc.MediaKind == EditMediaKind.ImageSequence && ReplacedVideoPath is null
        : VideoClips.All(c => c.Kind == TimelineClipKind.ExternalImage && c.DisplayImagePath != null);

    public string? ExternalVideoSource => VideoClips.FirstOrDefault(c => c.Kind == TimelineClipKind.ExternalVideo || c.Original?.Kind == TimelineClipKind.ExternalVideo)?.AssetPath;

    public void ValidateAssets(EditDocument doc)
    {
        if (VideoClips.Count == 0 && UsesImageSequence(doc))
            foreach (string path in doc.SequenceImagePaths) Require(path);
        foreach (var clip in VideoClips)
        {
            if (clip.DisplayImagePath is string image) Require(image);
            else if (clip.Kind == TimelineClipKind.ExternalVideo) Require(clip.AssetPath);
        }
        foreach (var frame in InsertedFrames) Require(frame.ImagePath);
        foreach (string path in ExternallyEditedFrames.Values) Require(path);
        if (ReplacedVideoPath != null) Require(ReplacedVideoPath);
        if (ReplacedCoverPath != null) Require(ReplacedCoverPath);

        static void Require(string? path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException($"找不到素材 {Path.GetFileName(path)} / Missing file", path);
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
            ReplacedCoverPath = ReplacePath(ReplacedCoverPath),
            ReplacedVideoPath = ReplacePath(ReplacedVideoPath),
            VideoClips = VideoClips.ConvertAll(c => c with
            {
                AssetPath = ReplacePath(c.AssetPath), FrameImagePath = ReplacePath(c.FrameImagePath)
            }),
            AudioClips = AudioClips.ConvertAll(c => c with { AssetPath = ReplacePath(c.AssetPath) }),
            InsertedFrames = InsertedFrames.ConvertAll(f => Match(f.ImagePath) ? f with { ImagePath = replacement } : f),
            ExternallyEditedFrames = ExternallyEditedFrames.SetItems(ExternallyEditedFrames
                .Where(kv => Match(kv.Value)).Select(kv => KeyValuePair.Create(kv.Key, replacement)))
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

    public EditDraftState WithTrimRange(long? startUs, long? endUs)
    {
        if (startUs is < 0)
            throw new ArgumentOutOfRangeException(nameof(startUs), "Trim start must be >= 0.");
        if (endUs is < 0)
            throw new ArgumentOutOfRangeException(nameof(endUs), "Trim end must be >= 0.");
        if (startUs.HasValue && endUs.HasValue && endUs.Value <= startUs.Value)
            throw new ArgumentException("Trim end must be greater than trim start.");

        return this with
        {
            TrimStartUs = startUs,
            TrimEndUs = endUs
        };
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

    public EditDraftState WithMutedAudioRanges(IEnumerable<TimelineAudioRange> mutedRanges, long totalDurationUs = 0L)
    {
        ArgumentNullException.ThrowIfNull(mutedRanges);
        IReadOnlyList<TimelineAudioRange> normalized = DesktopTimelineMath.NormalizeAudioRanges(mutedRanges, totalDurationUs);
        var nextList = normalized.Count == 0
            ? ImmutableList<TimelineAudioRange>.Empty
            : normalized.ToImmutableList();

        return MutedAudioRanges.SequenceEqual(nextList)
            ? this
            : this with { MutedAudioRanges = nextList };
    }

    public EditDraftState WithClearMutedAudioRanges()
    {
        return MutedAudioRanges.Count == 0
            ? this
            : this with { MutedAudioRanges = ImmutableList<TimelineAudioRange>.Empty };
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

    public EditDraftState WithToggleDeleteFrame(int frameIndex)
    {
        if (frameIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(frameIndex), "Frame index must be >= 0.");

        var updated = DeletedFrameIndices.Contains(frameIndex)
            ? DeletedFrameIndices.Remove(frameIndex)
            : DeletedFrameIndices.Add(frameIndex);

        return this with { DeletedFrameIndices = updated };
    }

    public EditDraftState WithDeletedFrameSet(ImmutableHashSet<int> deletedIndices)
    {
        ArgumentNullException.ThrowIfNull(deletedIndices);
        foreach (int idx in deletedIndices)
        {
            if (idx < 0)
                throw new ArgumentOutOfRangeException(nameof(deletedIndices), "Deleted frame index must be >= 0.");
        }

        return DeletedFrameIndices.SetEquals(deletedIndices)
            ? this
            : this with { DeletedFrameIndices = deletedIndices };
    }

    public EditDraftState WithInsertedFrame(EditInsertedFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.AfterFrameIndex < -1)
            throw new ArgumentOutOfRangeException(nameof(frame), "AfterFrameIndex must be >= -1.");
        if (string.IsNullOrWhiteSpace(frame.ImagePath))
            throw new ArgumentException("Inserted frame image path cannot be empty.", nameof(frame));
        if (frame.DurationUs <= 0)
            throw new ArgumentOutOfRangeException(nameof(frame), "DurationUs must be > 0.");

        return this with { InsertedFrames = InsertedFrames.Add(frame) };
    }

    public EditDraftState WithExternallyEditedFrame(int frameIndex, string editedImagePath)
    {
        if (frameIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(frameIndex), "Frame index must be >= 0.");
        if (string.IsNullOrWhiteSpace(editedImagePath))
            throw new ArgumentException("Edited image path cannot be empty.", nameof(editedImagePath));

        return this with
        {
            ExternallyEditedFrames = ExternallyEditedFrames.SetItem(frameIndex, editedImagePath)
        };
    }

    public EditDraftState WithRemovedExternallyEditedFrame(int frameIndex)
    {
        if (!ExternallyEditedFrames.ContainsKey(frameIndex))
            return this;
        return this with { ExternallyEditedFrames = ExternallyEditedFrames.Remove(frameIndex) };
    }

    public EditDraftState WithRemovedInsertedFramesAfter(int afterFrameIndex)
    {
        var remaining = InsertedFrames.RemoveAll(f => f.AfterFrameIndex == afterFrameIndex);
        return ReferenceEquals(remaining, InsertedFrames)
            ? this
            : this with { InsertedFrames = remaining };
    }

    public EditDraftState WithClearAllFrameEdits()
    {
        return this with
        {
            DeletedFrameIndices = ImmutableHashSet<int>.Empty,
            InsertedFrames = ImmutableList<EditInsertedFrame>.Empty,
            ExternallyEditedFrames = ImmutableDictionary<int, string>.Empty
        };
    }

    public EditDraftState WithAutoFixDiagnostics(bool enabled)
    {
        return this with { AutoFixDiagnostics = enabled };
    }

    public EditDraftState WithTimelineClips(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        bool? isAudioLinked = null,
        Guid? selectedCoverClipId = null,
        bool updateCoverClipId = false)
    {
        ArgumentNullException.ThrowIfNull(videoClips);
        ArgumentNullException.ThrowIfNull(audioClips);
        return this with
        {
            VideoClips = videoClips,
            AudioClips = audioClips,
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
        if (VideoClips.Count == 0 && AudioClips.Count == 0 && SelectedCoverClipId is null && Position is null)
            return this;
        return this with
        {
            VideoClips = ImmutableList<TimelineVideoClip>.Empty,
            AudioClips = ImmutableList<TimelineAudioClip>.Empty,
            Position = null,
            SelectedCoverClipId = null
        };
    }

    public bool HasModifiedTimelineClips(EditDocument? document = null)
    {
        if (VideoClips.Count == 0 && AudioClips.Count == 0)
            return false;

        // An explicit timeline with no audio must stay silent even if the original document
        // had no audio metadata until the editor probed the video.
        if (VideoClips.Count > 0 && AudioClips.Count == 0)
            return true;

        long sourceDur = document?.DurationUs ?? (VideoClips.Count > 0 ? VideoClips[0].SourceDurationUs : 0L);
        bool sourceHasAudio = document?.HasAudio ?? AudioClips.Count > 0;
        return !TimelineProjection.IsUnmodifiedSingleSource(VideoClips, AudioClips, sourceDur, sourceHasAudio);
    }

    /// <summary>评估草稿相对于当前文档的所有变更与编码要求。</summary>
    public EditDraftEvaluation Evaluate(EditDocument? document = null)
    {
        var changes = new List<EditDraftChangeKind>();

        bool hasReplacedCover = !string.IsNullOrWhiteSpace(ReplacedCoverPath);
        bool hasSelectedFrameCover = !hasReplacedCover && IsCoverFrameDifferentFromDocument(document);
        bool hasCoverChange = hasReplacedCover || hasSelectedFrameCover || Position.HasValue;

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

        bool hasTrimStart = TrimStartUs.HasValue && TrimStartUs.Value > 0;
        bool hasTrimEnd = TrimEndUs.HasValue && (document == null || document.DurationUs <= 0 || TrimEndUs.Value < document.DurationUs);
        bool hasTrimChange = hasTrimStart || hasTrimEnd;
        if (hasTrimChange) changes.Add(EditDraftChangeKind.TrimRange);

        bool hasMutedRanges = !RemoveAudioTrack && MutedAudioRanges.Count > 0;
        bool hasAudioChange = RemoveAudioTrack || VolumePercent != 100 || hasMutedRanges;
        if (RemoveAudioTrack)
            changes.Add(EditDraftChangeKind.RemoveAudio);
        else
        {
            if (VolumePercent != 100)
                changes.Add(EditDraftChangeKind.AudioVolume);
            if (hasMutedRanges)
                changes.Add(EditDraftChangeKind.MutedAudioRanges);
        }

        bool hasDeletedFrames = DeletedFrameIndices.Count > 0;
        bool hasInsertedFrames = InsertedFrames.Count > 0;
        bool hasExternalFrames = ExternallyEditedFrames.Count > 0;
        bool hasTimelineClips = HasModifiedTimelineClips(document);
        bool hasFrameEdits = hasDeletedFrames || hasInsertedFrames || hasExternalFrames || hasTimelineClips;
        if (hasDeletedFrames) changes.Add(EditDraftChangeKind.DeletedFrames);
        if (hasInsertedFrames) changes.Add(EditDraftChangeKind.InsertedFrames);
        if (hasExternalFrames) changes.Add(EditDraftChangeKind.ExternalFrameEdits);
        if (hasTimelineClips) changes.Add(EditDraftChangeKind.TimelineClips);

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

        if (AutoFixDiagnostics) changes.Add(EditDraftChangeKind.AutoFixDiagnostics);

        bool hasCanvasFitChange = CanvasFitMode != SequenceCanvasFitMode.ContainLetterbox;
        if (hasCanvasFitChange) changes.Add(EditDraftChangeKind.CanvasFitMode);

        bool requiresVideoReencode = hasTransformChange || hasTrimChange || hasAudioChange || hasFrameEdits ||
                                     hasCanvasFitChange || (document != null && UsesImageSequence(document));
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
            RequiresVideoReencode = requiresVideoReencode,
            WillDegradeHdrCoverToSdr = willDegradeHdrCoverToSdr,
            ChangeKinds = changes
        };
    }

    private bool IsCoverFrameDifferentFromDocument(EditDocument? document)
    {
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

        return Position == other.Position &&
               SelectedCoverFrameIndex == other.SelectedCoverFrameIndex &&
               SelectedCoverTimestampUs == other.SelectedCoverTimestampUs &&
               StringComparer.OrdinalIgnoreCase.Equals(ReplacedCoverPath, other.ReplacedCoverPath) &&
               StringComparer.OrdinalIgnoreCase.Equals(ReplacedVideoPath, other.ReplacedVideoPath) &&
               RotationDegrees == other.RotationDegrees &&
               FlipHorizontal == other.FlipHorizontal &&
               TrimStartUs == other.TrimStartUs &&
               TrimEndUs == other.TrimEndUs &&
               VolumePercent == other.VolumePercent &&
               RemoveAudioTrack == other.RemoveAudioTrack &&
               MutedAudioRanges.SequenceEqual(other.MutedAudioRanges) &&
               DeletedFrameIndices.SetEquals(other.DeletedFrameIndices) &&
               InsertedFrames.SequenceEqual(other.InsertedFrames) &&
               DictionaryEquals(ExternallyEditedFrames, other.ExternallyEditedFrames) &&
               VideoClips.SequenceEqual(other.VideoClips) &&
               AudioClips.SequenceEqual(other.AudioClips) &&
               IsAudioLinked == other.IsAudioLinked &&
               SelectedCoverClipId == other.SelectedCoverClipId &&
               CanvasFitMode == other.CanvasFitMode &&
               TargetProtocol == other.TargetProtocol &&
               TargetMediaFormat == other.TargetMediaFormat &&
               CaptureDateTimeOverride == other.CaptureDateTimeOverride &&
               PhotoMetadataChanges == other.PhotoMetadataChanges &&
               StripGpsLocation == other.StripGpsLocation &&
               StripCameraModel == other.StripCameraModel &&
               AutoFixDiagnostics == other.AutoFixDiagnostics;
    }

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(Position);
        hc.Add(SelectedCoverFrameIndex);
        hc.Add(SelectedCoverTimestampUs);
        hc.Add(ReplacedCoverPath, StringComparer.OrdinalIgnoreCase);
        hc.Add(ReplacedVideoPath, StringComparer.OrdinalIgnoreCase);
        hc.Add(RotationDegrees);
        hc.Add(FlipHorizontal);
        hc.Add(TrimStartUs);
        hc.Add(TrimEndUs);
        hc.Add(VolumePercent);
        hc.Add(RemoveAudioTrack);
        hc.Add(MutedAudioRanges.Count);
        foreach (var mr in MutedAudioRanges)
            hc.Add(mr);
        hc.Add(DeletedFrameIndices.Count);
        foreach (int idx in DeletedFrameIndices)
            hc.Add(idx);
        hc.Add(InsertedFrames.Count);
        foreach (var item in InsertedFrames)
            hc.Add(item);
        hc.Add(ExternallyEditedFrames.Count);
        foreach (var kv in ExternallyEditedFrames)
        {
            hc.Add(kv.Key);
            hc.Add(kv.Value, StringComparer.OrdinalIgnoreCase);
        }
        hc.Add(VideoClips.Count);
        foreach (var vc in VideoClips)
            hc.Add(vc);
        hc.Add(AudioClips.Count);
        foreach (var ac in AudioClips)
            hc.Add(ac);
        hc.Add(IsAudioLinked);
        hc.Add(SelectedCoverClipId);
        hc.Add(CanvasFitMode);
        hc.Add(TargetProtocol);
        hc.Add(TargetMediaFormat);
        hc.Add(CaptureDateTimeOverride);
        hc.Add(PhotoMetadataChanges);
        hc.Add(StripGpsLocation);
        hc.Add(StripCameraModel);
        hc.Add(AutoFixDiagnostics);
        return hc.ToHashCode();
    }

    private static bool DictionaryEquals(
        ImmutableDictionary<int, string> left,
        ImmutableDictionary<int, string> right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;
        foreach (var kv in left)
        {
            if (!right.TryGetValue(kv.Key, out var rhsVal))
                return false;
            if (!StringComparer.OrdinalIgnoreCase.Equals(kv.Value, rhsVal))
                return false;
        }
        return true;
    }
}
