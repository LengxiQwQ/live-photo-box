using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using LivePhotoBox.Media.Models;

namespace LivePhotoBox.Models;

/// <summary>
/// 编辑草稿中的单项变更类别，用于派生待保存摘要与编码边界。
/// </summary>
public enum EditDraftChangeKind
{
    CoverFrame = 0,
    ReplacedCover = 1,
    ExternalCoverEdit = 2,
    ReplacedVideo = 3,
    ExternalVideoEdit = 4,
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
    AutoFixDiagnostics = 18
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
    public int? SelectedCoverFrameIndex { get; init; }
    public long? SelectedCoverTimestampUs { get; init; }
    public string? ReplacedCoverPath { get; init; }
    public bool IsCoverExternallyEdited { get; init; }

    public string? ReplacedVideoPath { get; init; }
    public bool IsVideoExternallyEdited { get; init; }

    public int RotationDegrees { get; init; }
    public bool FlipHorizontal { get; init; }

    public long? TrimStartUs { get; init; }
    public long? TrimEndUs { get; init; }

    public int VolumePercent { get; init; } = 100;
    public bool RemoveAudioTrack { get; init; }

    public ImmutableHashSet<int> DeletedFrameIndices { get; init; } = ImmutableHashSet<int>.Empty;
    public ImmutableList<EditInsertedFrame> InsertedFrames { get; init; } = ImmutableList<EditInsertedFrame>.Empty;
    public ImmutableDictionary<int, string> ExternallyEditedFrames { get; init; } = ImmutableDictionary<int, string>.Empty;

    public TargetProtocol? TargetProtocol { get; init; }
    public OutputMediaFormat? TargetMediaFormat { get; init; }

    public DateTime? CaptureDateTimeOverride { get; init; }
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
            SelectedCoverFrameIndex = frameIndex,
            SelectedCoverTimestampUs = timestampUs,
            ReplacedCoverPath = null,
            IsCoverExternallyEdited = false
        };
    }

    public EditDraftState WithOriginalCover()
    {
        return this with
        {
            SelectedCoverFrameIndex = null,
            SelectedCoverTimestampUs = null,
            ReplacedCoverPath = null,
            IsCoverExternallyEdited = false
        };
    }

    public EditDraftState WithReplacedCover(string coverPath, bool externallyEdited = false)
    {
        if (string.IsNullOrWhiteSpace(coverPath))
            throw new ArgumentException("Cover path cannot be empty.", nameof(coverPath));

        return this with
        {
            SelectedCoverFrameIndex = null,
            SelectedCoverTimestampUs = null,
            ReplacedCoverPath = coverPath,
            IsCoverExternallyEdited = externallyEdited
        };
    }

    public EditDraftState WithReplacedVideo(string videoPath, bool externallyEdited = false)
    {
        if (string.IsNullOrWhiteSpace(videoPath))
            throw new ArgumentException("Video path cannot be empty.", nameof(videoPath));

        return this with
        {
            ReplacedVideoPath = videoPath,
            IsVideoExternallyEdited = externallyEdited
        };
    }

    public EditDraftState WithOriginalVideo()
    {
        return this with
        {
            ReplacedVideoPath = null,
            IsVideoExternallyEdited = false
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

    /// <summary>评估草稿相对于当前文档的所有变更与编码要求。</summary>
    public EditDraftEvaluation Evaluate(EditDocument? document = null)
    {
        var changes = new List<EditDraftChangeKind>();

        bool hasReplacedCover = !string.IsNullOrWhiteSpace(ReplacedCoverPath);
        bool hasSelectedFrameCover = !hasReplacedCover && IsCoverFrameDifferentFromDocument(document);
        bool hasCoverChange = hasReplacedCover || hasSelectedFrameCover;

        if (hasReplacedCover)
            changes.Add(IsCoverExternallyEdited ? EditDraftChangeKind.ExternalCoverEdit : EditDraftChangeKind.ReplacedCover);
        else if (hasSelectedFrameCover)
            changes.Add(EditDraftChangeKind.CoverFrame);

        bool hasVideoAssetChange = !string.IsNullOrWhiteSpace(ReplacedVideoPath);
        if (hasVideoAssetChange)
            changes.Add(IsVideoExternallyEdited ? EditDraftChangeKind.ExternalVideoEdit : EditDraftChangeKind.ReplacedVideo);

        bool hasRotation = RotationDegrees != 0;
        bool hasFlip = FlipHorizontal;
        bool hasTransformChange = hasRotation || hasFlip;
        if (hasRotation) changes.Add(EditDraftChangeKind.Rotation);
        if (hasFlip) changes.Add(EditDraftChangeKind.FlipHorizontal);

        bool hasTrimStart = TrimStartUs.HasValue && TrimStartUs.Value > 0;
        bool hasTrimEnd = TrimEndUs.HasValue && (document == null || document.DurationUs <= 0 || TrimEndUs.Value < document.DurationUs);
        bool hasTrimChange = hasTrimStart || hasTrimEnd;
        if (hasTrimChange) changes.Add(EditDraftChangeKind.TrimRange);

        bool hasAudioChange = RemoveAudioTrack || VolumePercent != 100;
        if (RemoveAudioTrack)
            changes.Add(EditDraftChangeKind.RemoveAudio);
        else if (VolumePercent != 100)
            changes.Add(EditDraftChangeKind.AudioVolume);

        bool hasDeletedFrames = DeletedFrameIndices.Count > 0;
        bool hasInsertedFrames = InsertedFrames.Count > 0;
        bool hasExternalFrames = ExternallyEditedFrames.Count > 0;
        bool hasFrameEdits = hasDeletedFrames || hasInsertedFrames || hasExternalFrames;
        if (hasDeletedFrames) changes.Add(EditDraftChangeKind.DeletedFrames);
        if (hasInsertedFrames) changes.Add(EditDraftChangeKind.InsertedFrames);
        if (hasExternalFrames) changes.Add(EditDraftChangeKind.ExternalFrameEdits);

        bool hasProtocolChange = TargetProtocol.HasValue;
        bool hasFormatChange = TargetMediaFormat.HasValue;
        bool hasProtocolOrFormatChange = hasProtocolChange || hasFormatChange;
        if (hasProtocolChange) changes.Add(EditDraftChangeKind.TargetProtocol);
        if (hasFormatChange) changes.Add(EditDraftChangeKind.TargetFormat);

        bool hasDateOverride = CaptureDateTimeOverride.HasValue &&
                               CaptureDateTimeOverride.Value != document?.Metadata.DateTaken;
        bool hasMetadataChange = hasDateOverride || StripGpsLocation || StripCameraModel;
        if (hasDateOverride) changes.Add(EditDraftChangeKind.CaptureDateTime);
        if (StripGpsLocation) changes.Add(EditDraftChangeKind.StripGps);
        if (StripCameraModel) changes.Add(EditDraftChangeKind.StripCameraModel);

        if (AutoFixDiagnostics) changes.Add(EditDraftChangeKind.AutoFixDiagnostics);

        bool requiresVideoReencode = hasTransformChange || hasTrimChange || hasAudioChange || hasFrameEdits;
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

        return SelectedCoverFrameIndex == other.SelectedCoverFrameIndex &&
               SelectedCoverTimestampUs == other.SelectedCoverTimestampUs &&
               StringComparer.OrdinalIgnoreCase.Equals(ReplacedCoverPath, other.ReplacedCoverPath) &&
               IsCoverExternallyEdited == other.IsCoverExternallyEdited &&
               StringComparer.OrdinalIgnoreCase.Equals(ReplacedVideoPath, other.ReplacedVideoPath) &&
               IsVideoExternallyEdited == other.IsVideoExternallyEdited &&
               RotationDegrees == other.RotationDegrees &&
               FlipHorizontal == other.FlipHorizontal &&
               TrimStartUs == other.TrimStartUs &&
               TrimEndUs == other.TrimEndUs &&
               VolumePercent == other.VolumePercent &&
               RemoveAudioTrack == other.RemoveAudioTrack &&
               DeletedFrameIndices.SetEquals(other.DeletedFrameIndices) &&
               InsertedFrames.SequenceEqual(other.InsertedFrames) &&
               DictionaryEquals(ExternallyEditedFrames, other.ExternallyEditedFrames) &&
               TargetProtocol == other.TargetProtocol &&
               TargetMediaFormat == other.TargetMediaFormat &&
               CaptureDateTimeOverride == other.CaptureDateTimeOverride &&
               StripGpsLocation == other.StripGpsLocation &&
               StripCameraModel == other.StripCameraModel &&
               AutoFixDiagnostics == other.AutoFixDiagnostics;
    }

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(SelectedCoverFrameIndex);
        hc.Add(SelectedCoverTimestampUs);
        hc.Add(ReplacedCoverPath, StringComparer.OrdinalIgnoreCase);
        hc.Add(IsCoverExternallyEdited);
        hc.Add(ReplacedVideoPath, StringComparer.OrdinalIgnoreCase);
        hc.Add(IsVideoExternallyEdited);
        hc.Add(RotationDegrees);
        hc.Add(FlipHorizontal);
        hc.Add(TrimStartUs);
        hc.Add(TrimEndUs);
        hc.Add(VolumePercent);
        hc.Add(RemoveAudioTrack);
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
        hc.Add(TargetProtocol);
        hc.Add(TargetMediaFormat);
        hc.Add(CaptureDateTimeOverride);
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
