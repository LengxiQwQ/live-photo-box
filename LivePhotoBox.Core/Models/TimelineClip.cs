using System;
using System.Collections.Immutable;

namespace LivePhotoBox.Models;

/// <summary>
/// 片段式波纹时间轴中的视频片段类型。
/// </summary>
public enum TimelineClipKind
{
    /// <summary>来自主源动态视频的时间区间</summary>
    VideoSource = 0,
    /// <summary>从主源视频某帧生成的定格静态片段</summary>
    FreezeFrame = 1,
    /// <summary>外部静态图片片段</summary>
    ExternalImage = 2,
    /// <summary>外部视频片段（预留扩展）</summary>
    ExternalVideo = 3
}

/// <summary>
/// 不可变视频片段模型（EDL 基本单元）。
/// </summary>
public sealed record TimelineVideoClip
{
    /// <summary>单张静态画面（定格帧 / 外部图片）允许的最小时长（1ms）</summary>
    public const long MinPictureUs = 1_000L;

    /// <summary>视频片段默认最小分割/裁剪时长（33.33ms ≈ 1 帧 @30fps）</summary>
    public const long MinClipDurationUs = 33_333L;

    /// <summary>静态片段（定格帧 / 外部图片）允许无损拉伸的最大时长（10 秒）</summary>
    public const long MaxStaticClipDurationUs = 10_000_000L;

    /// <summary>片段唯一标识</summary>
    public required Guid ClipId { get; init; }

    internal Guid? EditGroupId { get; init; }

    // Original source bounds never change when the presentation time changes.
    internal readonly record struct OriginalPicture(TimelineClipKind Kind, long Start, long End, int Index);
    internal OriginalPicture? Original { get; init; }
    internal string? HeldImagePath { get; init; }
    internal double? BasePeriodUs { get; init; }
    internal double DefaultPeriodUs => BasePeriodUs ?? OriginalDurationUs;
    internal long OriginalDurationUs => Original is { } original ? original.End - original.Start : DurationUs;
    internal bool HasCustomTime => Original.HasValue;
    // Cuts retain this identity, while duplicating/importing a picture creates
    // a distinct occurrence even if both show the same source timestamp.
    internal Guid OccurrenceId { get; init; } = Guid.NewGuid();
    internal Guid? FrameOrigin { get; init; }
    internal Guid LogicalClipId => EditGroupId ?? ClipId;

    /// <summary>片段类型</summary>
    public TimelineClipKind Kind { get; init; } = TimelineClipKind.VideoSource;

    /// <summary>外部素材路径（主源视频或定格帧为 null）</summary>
    public string? AssetPath { get; init; }

    /// <summary>Replacement image for this occurrence of a frame, while retaining its source and duration.</summary>
    public string? FrameImagePath { get; init; }

    public string? DisplayImagePath => FrameImagePath ?? HeldImagePath ?? (Kind == TimelineClipKind.ExternalImage ? AssetPath : null);

    internal ImmutableArray<long> ExternalFrameStartUs { get; init; }

    /// <summary>在源素材中的起始时间（微秒；静态片段固定为 0）</summary>
    public long SourceStartUs { get; init; }

    /// <summary>在源素材中的结束时间（微秒；静态片段为当前持续时长）</summary>
    public long SourceEndUs { get; init; }

    /// <summary>源素材总时长（微秒，用于无损边缘拉回上限）</summary>
    public long SourceDurationUs { get; init; }

    /// <summary>定格帧对应的源视频帧索引（非定格片段为 -1）</summary>
    public int FreezeSourceFrameIndex { get; init; } = -1;

    /// <summary>片段当前有效时长（微秒）</summary>
    public long DurationUs => Math.Max(0L, SourceEndUs - SourceStartUs);

    /// <summary>是否为静态画面片段（定格帧或外部图片）</summary>
    public bool IsStatic => Kind is TimelineClipKind.FreezeFrame or TimelineClipKind.ExternalImage;

    public static TimelineVideoClip CreateSource(long sourceStartUs, long sourceEndUs, long sourceDurationUs, Guid? clipId = null)
    {
        long dur = Math.Max(0L, sourceDurationUs);
        long s = Math.Clamp(sourceStartUs, 0L, dur);
        long e = Math.Clamp(sourceEndUs, s, dur);
        return new TimelineVideoClip
        {
            ClipId = clipId ?? Guid.NewGuid(),
            Kind = TimelineClipKind.VideoSource,
            SourceStartUs = s,
            SourceEndUs = e,
            SourceDurationUs = dur
        };
    }

    public static TimelineVideoClip CreateFreezeFrame(int sourceFrameIndex, long durationUs = 500_000L, Guid? clipId = null)
    {
        long dur = Math.Clamp(durationUs, MinPictureUs, MaxStaticClipDurationUs);
        return new TimelineVideoClip
        {
            ClipId = clipId ?? Guid.NewGuid(),
            Kind = TimelineClipKind.FreezeFrame,
            SourceStartUs = 0L,
            SourceEndUs = dur,
            SourceDurationUs = MaxStaticClipDurationUs,
            FreezeSourceFrameIndex = Math.Max(0, sourceFrameIndex)
        };
    }

    public static TimelineVideoClip CreateExternalImage(string imagePath, long durationUs = 500_000L, Guid? clipId = null)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            throw new ArgumentException("Image path cannot be empty.", nameof(imagePath));
        long dur = Math.Clamp(durationUs, MinPictureUs, MaxStaticClipDurationUs);
        return new TimelineVideoClip
        {
            ClipId = clipId ?? Guid.NewGuid(),
            Kind = TimelineClipKind.ExternalImage,
            AssetPath = imagePath,
            SourceStartUs = 0L,
            SourceEndUs = dur,
            SourceDurationUs = MaxStaticClipDurationUs
        };
    }

    public static TimelineVideoClip CreateExternalVideo(string videoPath, long sourceDurationUs, long sourceStartUs = 0L, long? sourceEndUs = null, Guid? clipId = null)
    {
        if (string.IsNullOrWhiteSpace(videoPath))
            throw new ArgumentException("Video path cannot be empty.", nameof(videoPath));
        long dur = Math.Max(MinClipDurationUs, sourceDurationUs);
        long s = Math.Clamp(sourceStartUs, 0L, dur);
        long e = Math.Clamp(sourceEndUs ?? dur, s, dur);
        return new TimelineVideoClip
        {
            ClipId = clipId ?? Guid.NewGuid(),
            Kind = TimelineClipKind.ExternalVideo,
            AssetPath = videoPath,
            SourceStartUs = s,
            SourceEndUs = e,
            SourceDurationUs = dur
        };
    }

    public bool Equals(TimelineVideoClip? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return ClipId == other.ClipId &&
               EditGroupId == other.EditGroupId &&
               OccurrenceId == other.OccurrenceId &&
               FrameOrigin == other.FrameOrigin &&
               Original == other.Original &&
               BasePeriodUs == other.BasePeriodUs &&
               StringComparer.OrdinalIgnoreCase.Equals(HeldImagePath, other.HeldImagePath) &&
               Kind == other.Kind &&
               StringComparer.OrdinalIgnoreCase.Equals(AssetPath, other.AssetPath) &&
               StringComparer.OrdinalIgnoreCase.Equals(FrameImagePath, other.FrameImagePath) &&
               ImmutableLongArrayEquals(ExternalFrameStartUs, other.ExternalFrameStartUs) &&
               SourceStartUs == other.SourceStartUs &&
               SourceEndUs == other.SourceEndUs &&
               SourceDurationUs == other.SourceDurationUs &&
               FreezeSourceFrameIndex == other.FreezeSourceFrameIndex;
    }

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(ClipId);
        hc.Add(EditGroupId);
        hc.Add(OccurrenceId);
        hc.Add(FrameOrigin);
        hc.Add(Original);
        hc.Add(BasePeriodUs);
        hc.Add(HeldImagePath, StringComparer.OrdinalIgnoreCase);
        hc.Add(Kind);
        hc.Add(AssetPath, StringComparer.OrdinalIgnoreCase);
        hc.Add(FrameImagePath, StringComparer.OrdinalIgnoreCase);
        if (!ExternalFrameStartUs.IsDefault)
        {
            hc.Add(ExternalFrameStartUs.Length);
            for (int i = 0; i < ExternalFrameStartUs.Length; i++)
                hc.Add(ExternalFrameStartUs[i]);
        }
        hc.Add(SourceStartUs);
        hc.Add(SourceEndUs);
        hc.Add(SourceDurationUs);
        hc.Add(FreezeSourceFrameIndex);
        return hc.ToHashCode();
    }

    private static bool ImmutableLongArrayEquals(ImmutableArray<long> left, ImmutableArray<long> right)
    {
        if (left.IsDefault && right.IsDefault) return true;
        if (left.IsDefault || right.IsDefault) return false;
        return left.AsSpan().SequenceEqual(right.AsSpan());
    }
}

/// <summary>
/// 不可变音频片段模型（支持默认音画联动与独立静音/裁剪/音量调节）。
/// </summary>
public sealed record TimelineAudioClip
{
    public required Guid ClipId { get; init; }

    /// <summary>联动绑定的视频片段 ID（独立音频段为 null）</summary>
    public Guid? LinkedVideoClipId { get; init; }

    // Offsets are captured when an edit establishes placement. Older drafts keep their packed order.
    internal long? FixedStartUs { get; init; }
    internal long? LinkedOffsetUs { get; init; }

    /// <summary>外部音频素材路径（主源音轨为 null）</summary>
    public string? AssetPath { get; init; }

    /// <summary>在源音轨中的起始时间（微秒；静音占位段固定为 0）</summary>
    public long SourceStartUs { get; init; }

    /// <summary>在源音轨中的结束时间（微秒）</summary>
    public long SourceEndUs { get; init; }

    /// <summary>源音轨总时长（微秒）</summary>
    public long SourceDurationUs { get; init; }

    /// <summary>是否为静音占位（例如对应定格帧或用户单段静音）</summary>
    public bool IsMuted { get; init; }

    /// <summary>单段音量百分比（0..200，默认 100）</summary>
    public int VolumePercent { get; init; } = 100;

    /// <summary>是否为无源素材的纯静音填充段（例如插入定格帧时为保持后续同步生成的静音段）</summary>
    public bool IsSilenceSpacer { get; init; }

    public long DurationUs => Math.Max(0L, SourceEndUs - SourceStartUs);

    public static TimelineAudioClip CreateSource(
        long sourceStartUs,
        long sourceEndUs,
        long sourceDurationUs,
        Guid? linkedVideoClipId = null,
        bool isMuted = false,
        int volumePercent = 100,
        Guid? clipId = null)
    {
        long dur = Math.Max(0L, sourceDurationUs);
        long s = Math.Clamp(sourceStartUs, 0L, dur);
        long e = Math.Clamp(sourceEndUs, s, dur);
        return new TimelineAudioClip
        {
            ClipId = clipId ?? Guid.NewGuid(),
            LinkedVideoClipId = linkedVideoClipId,
            SourceStartUs = s,
            SourceEndUs = e,
            SourceDurationUs = dur,
            IsMuted = isMuted,
            VolumePercent = Math.Clamp(volumePercent, 0, 200),
            IsSilenceSpacer = false
        };
    }

    public static TimelineAudioClip CreateSilenceSpacer(long durationUs, Guid? linkedVideoClipId = null, Guid? clipId = null)
    {
        long dur = Math.Max(1L, durationUs);
        return new TimelineAudioClip
        {
            ClipId = clipId ?? Guid.NewGuid(),
            LinkedVideoClipId = linkedVideoClipId,
            SourceStartUs = 0L,
            SourceEndUs = dur,
            SourceDurationUs = TimelineVideoClip.MaxStaticClipDurationUs,
            IsMuted = true,
            VolumePercent = 0,
            IsSilenceSpacer = true
        };
    }

    public bool Equals(TimelineAudioClip? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return ClipId == other.ClipId &&
               LinkedVideoClipId == other.LinkedVideoClipId &&
               FixedStartUs == other.FixedStartUs &&
               LinkedOffsetUs == other.LinkedOffsetUs &&
               StringComparer.OrdinalIgnoreCase.Equals(AssetPath, other.AssetPath) &&
               SourceStartUs == other.SourceStartUs &&
               SourceEndUs == other.SourceEndUs &&
               SourceDurationUs == other.SourceDurationUs &&
               IsMuted == other.IsMuted &&
               VolumePercent == other.VolumePercent &&
               IsSilenceSpacer == other.IsSilenceSpacer;
    }

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(ClipId);
        hc.Add(LinkedVideoClipId);
        hc.Add(FixedStartUs);
        hc.Add(LinkedOffsetUs);
        hc.Add(AssetPath, StringComparer.OrdinalIgnoreCase);
        hc.Add(SourceStartUs);
        hc.Add(SourceEndUs);
        hc.Add(SourceDurationUs);
        hc.Add(IsMuted);
        hc.Add(VolumePercent);
        hc.Add(IsSilenceSpacer);
        return hc.ToHashCode();
    }
}

/// <summary>
/// 投影到有效波纹时间轴后的视频片段布局信息。
/// </summary>
public readonly record struct ProjectedVideoClip(
    int Index,
    TimelineVideoClip Clip,
    long TimelineStartUs,
    long TimelineEndUs)
{
    public long DurationUs => Math.Max(0L, TimelineEndUs - TimelineStartUs);
}

/// <summary>
/// 投影到有效波纹时间轴后的音频片段布局信息。
/// </summary>
public readonly record struct ProjectedAudioClip(
    int Index,
    TimelineAudioClip Clip,
    long TimelineStartUs,
    long TimelineEndUs)
{
    public long DurationUs => Math.Max(0L, TimelineEndUs - TimelineStartUs);
}

/// <summary>
/// 有效时间轴时间点映射到源视频素材与帧索引的精确结果。
/// </summary>
public readonly record struct TimelinePositionMapping(
    int ClipIndex,
    TimelineVideoClip Clip,
    long TimelineUs,
    long SourceUs,
    int SourceFrameIndex,
    bool IsStaticClip);

/// <summary>
/// 封面帧在当前有效时间轴上的位置解析结果。
/// </summary>
public readonly record struct TimelineCoverMapping(
    Guid ClipId,
    int ClipIndex,
    int SourceFrameIndex,
    long TimelineUs,
    long SourceUs);

/// <summary>
/// 片段编辑操作的结果快照。
/// </summary>
public readonly record struct TimelineEditResult(
    ImmutableList<TimelineVideoClip> VideoClips,
    ImmutableList<TimelineAudioClip> AudioClips,
    Guid? NextSelectedVideoClipId,
    Guid? NextSelectedAudioClipId,
    long NextPlayheadTimelineUs,
    bool Changed);
