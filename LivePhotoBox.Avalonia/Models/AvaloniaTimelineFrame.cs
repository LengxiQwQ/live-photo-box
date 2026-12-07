using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace LivePhotoBox.Avalonia.Models;

public enum TimelineState
{
    NotLoaded = 0,
    Loading = 1,
    Ready = 2,
    Failed = 3
}

/// <summary>
/// 轻量时间轴帧元数据模型（不直接持有位图，位图生命周期交由第 2 层有界缓存统一管理）。
/// </summary>
public sealed partial class AvaloniaTimelineFrame : ObservableObject
{
    public int FrameIndex { get; init; }
    public long TimestampUs { get; init; }
    public TimeSpan Timestamp => TimeSpan.FromTicks(Math.Max(0L, TimestampUs) * 10L);

    /// <summary>是否为视频流关键帧（IDR / I-Frame）</summary>
    public bool IsKeyframe { get; init; }

    /// <summary>是否对应源实况照片的静态主图所在位置</summary>
    public bool IsSourceStillFrame { get; init; }

    /// <summary>是否对应 OPPO 原始静态照片基准位置</summary>
    public bool IsOriginalPhoto { get; init; }

    /// <summary>当前帧是否为草稿中的生效封面帧</summary>
    [ObservableProperty]
    private bool _isStillPhoto;

    /// <summary>当前帧是否处于选中状态</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>是否位于裁剪区间之外</summary>
    [ObservableProperty]
    private bool _isTrimmedOut;

    /// <summary>是否被标记为删除帧</summary>
    [ObservableProperty]
    private bool _isMarkedDeleted;

    /// <summary>此帧之后插入的定格/外部图片数量</summary>
    [ObservableProperty]
    private int _insertedAfterCount;

    /// <summary>此帧之后插入帧累计时长（微秒）</summary>
    [ObservableProperty]
    private long _insertedAfterDurationUs;

    /// <summary>是否被外部应用编辑替换</summary>
    [ObservableProperty]
    private bool _isExternallyEditedFrame;
}
