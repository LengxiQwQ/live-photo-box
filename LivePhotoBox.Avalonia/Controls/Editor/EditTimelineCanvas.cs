using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using LivePhotoBox.Avalonia.Media;
using LivePhotoBox.Avalonia.Services;
using LivePhotoBox.Avalonia.ViewModels;
using LivePhotoBox.Models;

namespace LivePhotoBox.Avalonia.Controls.Editor;

/// <summary>
/// 悬停胶片帧缩略图放大镜浮层数据。
/// </summary>
public readonly record struct TimelineHoverLoupeInfo(
    int FrameIndex,
    double ViewportX,
    string Caption,
    string? BadgeText = null,
    bool IsDeletedBadge = false);

/// <summary>
/// 剪映式片段波纹时间轴画布控件（Clip-First Ripple NLE）：
///   1. 彻底移除 V/A 轨道头徽章、全局 [ ] 裁剪括号与红斜线僵尸层，空间全部还给视频胶片与声波；
///   2. 单击即选中整段 Clip（独立圆角卡片 + 2px 切缝 + 选中态左右 6px 无损收边把手）；
///   3. 拖拽片段左右边无损收放（含向外拉回源素材），拖拽片段主体支持换序（带插入线预览）；
///   4. 拖拽标尺/播放头带 7px 磁吸（吸附切缝、封面帧、首尾），标尺与时间码全程显示剪后有效时长；
///   5. 音频轨按 AudioClip 渲染真实切片声波，支持联动高亮、单段静音灰线、独立选中与边缘裁剪。
/// </summary>
public sealed class EditTimelineCanvas : Control
{
    public const double CanvasHeightDip = 120.0;
    public const double BasePixelsPerSecond = 240.0;
    public const double MinZoomFactor = 0.15;
    public const double MaxZoomFactor = 16.0;
    private const double TrackHorizontalPadding = 10.0;
    private const double RulerHeight = 22.0;
    private const double FilmstripTop = 26.0;
    private const double FilmstripHeight = 52.0;
    private const double FilmstripBottom = FilmstripTop + FilmstripHeight;
    private const double WaveformTop = 83.0;
    private const double WaveformHeight = 30.0;
    private const double WaveformBottom = WaveformTop + WaveformHeight;
    private const double CoverPinCenterY = FilmstripTop - 2.0;
    private const double EdgeHitThresholdPx = 7.0;
    private const double SnapThresholdPx = 7.0;
    private const double ReorderDragThresholdPx = 8.0;
    private const double ProportionalBaseFrameWidth = 44.0;

    private enum CanvasDragKind
    {
        None = 0,
        ScrubPlayhead = 1,
        TrimVideoStart = 2,
        TrimVideoEnd = 3,
        TrimAudioStart = 4,
        TrimAudioEnd = 5,
        ReorderVideoClip = 6,
        ReorderAudioClip = 7,
        MiddlePan = 8
    }

    private EditViewModel? _viewModel;
    private double _viewportLeft;
    private double _viewportWidth = 480.0;
    private double _zoomFactor = 1.0;
    private bool _needsInitialFit = true;
    private TimelineDisplayMode _displayMode = TimelineDisplayMode.FitToWidth;
    private TimeSpan? _livePlaybackPosition;
    private IPointer? _capturedPointer;
    private Visual? _viewportReference;

    // 16ms 三档定速越界自动滚屏
    private DispatcherTimer? _autoScrollTimer;
    private long _lastAutoScrollTimestamp;
    private bool _hasLastPointerViewportX;
    private double _lastPointerViewportX;

    // 指针与拖拽状态
    private CanvasDragKind _dragKind = CanvasDragKind.None;
    private Guid _dragClipId;
    private int _dragOrigClipIndex = -1;
    private double _dragStartCanvasX;
    private double _dragCurrentCanvasX;
    private double _dragStartViewportX;
    private double _dragStartScrollOffsetX;
    private double _dragStartPixelsPerUs;
    private long _dragAnchorUs;
    private bool _reorderDraggingActive;
    private int _reorderTargetIndex = -1;

    // 悬停、边缘方向指示与吸附状态
    private double? _hoverCanvasX;
    private double? _hoverCanvasY;
    private Guid? _hoveredVideoClipId;
    private Guid? _hoveredAudioClipId;
    private Guid? _hoveredEdgeClipId;
    private bool _hoveredEdgeIsStart;
    private bool _hoveredEdgeIsAudio;
    private double? _activeSnapGuideX;

    private static Cursor? _trimStartBracketCursor;
    private static Cursor? _trimEndBracketCursor;

    private readonly Dictionary<(string Text, bool IsDark), FormattedText> _rulerTextCache = new();
    private readonly Dictionary<(string Text, bool IsDark), FormattedText> _badgeTextCache = new();
    private readonly Dictionary<string, Bitmap?> _externalImageThumbCache = new(StringComparer.OrdinalIgnoreCase);

    public double ZoomFactor => _zoomFactor;
    public TimelineDisplayMode DisplayMode => _displayMode;
    public bool IsPointerDragging => _dragKind != CanvasDragKind.None;

    public void ToggleDisplayMode()
    {
        _displayMode = _displayMode == TimelineDisplayMode.FitToWidth
            ? TimelineDisplayMode.FrameProportional
            : TimelineDisplayMode.FitToWidth;
        InvalidateVisual();
    }

    public Visual? ViewportReference
    {
        get => _viewportReference;
        set => _viewportReference = value;
    }

    public event Action? UserSeekStarted;
    public event Action<string?>? HoverReadoutChanged;
    public event Action<TimelineHoverLoupeInfo?>? HoverLoupeChanged;
    public event Action<ProjectedVideoClip, long, Point>? VideoClipContextMenuRequested;
    public event Action<ProjectedAudioClip, long, Point>? AudioClipContextMenuRequested;
    public event Action<double>? ScrollOffsetRequested;

    private readonly record struct Palette(
        IBrush TrackBg,
        IBrush RulerBg,
        IPen RulerBorderPen,
        IPen RulerMajorTickPen,
        IPen RulerMinorTickPen,
        IBrush RulerTextBrush,
        IBrush PlaceholderEven,
        IBrush PlaceholderOdd,
        IPen ClipIdleBorderPen,
        IPen ClipHoverBorderPen,
        IPen ClipSelectedBorderPen,
        IPen LinkedAudioBorderPen,
        IBrush ClipHandleBrush,
        IPen ClipHandleGripPen,
        IBrush StaticClipBadgeBg,
        IBrush StaticClipBadgeFg,
        IBrush ReorderGhostFill,
        IPen ReorderInsertPen,
        IBrush CurrentPinFill,
        IPen PinStrokePen,
        IBrush StarFill,
        IBrush AudioTrackBg,
        IBrush AudioMutedBg,
        IPen AudioGridLinePen,
        IBrush AudioEmptyTextBrush,
        IBrush WaveformActive,
        IBrush WaveformPeakCap,
        IBrush WaveformClipAccent,
        IBrush WaveformDimmed,
        IPen WaveformBaselinePen,
        IPen HoverGhostPen,
        IPen SnapGuidePen,
        IBrush PlayheadSpanTint,
        IBrush PlayheadSpanBarBrush,
        IBrush PlayheadFill,
        IPen PlayheadLinePen,
        IPen PlayheadHaloPen,
        IPen PlayheadCapStrokePen);

    private static readonly Palette LightPalette = CreatePalette(isDark: false);
    private static readonly Palette DarkPalette = CreatePalette(isDark: true);
    private static readonly Typeface UiTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"));
    private static readonly Typeface UiSemiBoldTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyle.Normal, FontWeight.SemiBold);
    private static readonly StreamGeometry UnitPlayheadCapGeometry = CreateUnitPlayheadCapGeometry();
    private static readonly StreamGeometry UnitFivePointStarGeometry = CreateUnitFivePointStarGeometry();

    public EditTimelineCanvas()
    {
        Height = CanvasHeightDip;
        ClipToBounds = true;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.SubpixelAntialias);
        TextOptions.SetBaselinePixelAlignment(this, BaselinePixelAlignment.Aligned);
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
    }

    public void AttachViewModel(EditViewModel? vm)
    {
        _viewModel = vm;
        InvalidateVisual();
    }

    public void ResetForNewDocument()
    {
        _zoomFactor = 1.0;
        _needsInitialFit = true;
        CancelActiveDrag();
        ClearExternalImageCache();
        InvalidateVisual();
    }

    /// <summary>
    /// 一键缩放到刚好适配视口（两边严丝合缝顶住、不留白边，对标 PR 的 \ 键）。
    /// </summary>
    public bool FitToViewport()
    {
        long effUs = GetEffectiveTotalUs();
        if (effUs <= 0L || _viewportWidth <= TrackHorizontalPadding * 2.0 + 10.0)
            return false;

        double targetTrackW = Math.Max(40.0, _viewportWidth - TrackHorizontalPadding * 2.0);
        double effSec = effUs / 1_000_000.0;
        if (_displayMode == TimelineDisplayMode.FrameProportional && _viewModel != null)
        {
            double fps = _viewModel.EffectiveTimelineFps;
            double estFrames = Math.Max(1.0, effSec * fps);
            _zoomFactor = Math.Clamp(targetTrackW / (estFrames * ProportionalBaseFrameWidth), MinZoomFactor, MaxZoomFactor);
        }
        else
        {
            _zoomFactor = Math.Clamp((targetTrackW / effSec) / BasePixelsPerSecond, MinZoomFactor, MaxZoomFactor);
        }

        _needsInitialFit = false;
        InvalidateVisual();
        return true;
    }

    public void ResetZoomToDefault100()
    {
        _zoomFactor = 1.0;
        _needsInitialFit = false;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopAutoScrollTimer();
        base.OnDetachedFromVisualTree(e);
    }

    public void SetZoomFactor(double zoom)
    {
        _zoomFactor = Math.Clamp(zoom, MinZoomFactor, MaxZoomFactor);
        _needsInitialFit = false;
        InvalidateVisual();
    }

    public void UpdateViewport(double viewportLeft, double viewportWidth)
    {
        _viewportLeft = Math.Max(0.0, viewportLeft);
        if (viewportWidth > 1.0)
            _viewportWidth = viewportWidth;
        if (_needsInitialFit && GetEffectiveTotalUs() > 0L && _viewportWidth > TrackHorizontalPadding * 2.0 + 10.0)
        {
            FitToViewport();
            return;
        }
        InvalidateVisual();
    }

    public void SyncPlaybackPosition(TimeSpan? position)
    {
        _livePlaybackPosition = position;
        InvalidateVisual();
    }

    private double GetPixelsPerUs()
    {
        if (_displayMode == TimelineDisplayMode.FrameProportional && _viewModel != null)
        {
            double fps = _viewModel.EffectiveTimelineFps;
            return (fps * ProportionalBaseFrameWidth * _zoomFactor) / 1_000_000.0;
        }

        // PR 式绝对固定比例尺（100% = 240 px/s，15%~1600% 自由缩放）：
        // 拖拽裁剪/分割/波纹删除绝不改变比例尺与缩放百分比；缩小可自然留白，放大可超出画布滚屏。
        return (BasePixelsPerSecond * _zoomFactor) / 1_000_000.0;
    }

    public double GetCanvasWidth()
    {
        long effUs = GetEffectiveTotalUs();
        double contentW = effUs > 0L ? effUs * GetPixelsPerUs() : 0.0;
        return Math.Max(_viewportWidth, TrackHorizontalPadding * 2.0 + contentW);
    }

    private double GetTrackWidth()
    {
        long effUs = GetEffectiveTotalUs();
        return Math.Max(1.0, effUs * GetPixelsPerUs());
    }

    public double EffectiveUsToCanvasX(long effectiveUs)
    {
        if (effectiveUs <= 0L) return TrackHorizontalPadding;
        return TrackHorizontalPadding + effectiveUs * GetPixelsPerUs();
    }

    public long CanvasXToEffectiveUs(double canvasX)
    {
        long totalUs = GetEffectiveTotalUs();
        if (totalUs <= 0L) return 0L;
        double ppu = GetPixelsPerUs();
        if (ppu <= 0.0) return 0L;
        long raw = (long)Math.Round((canvasX - TrackHorizontalPadding) / ppu);
        return Math.Clamp(raw, 0L, totalUs);
    }

    private long GetEffectiveTotalUs()
    {
        if (_viewModel == null) return 0L;
        long eff = _viewModel.EffectiveTimelineDurationUs;
        return eff > 0L ? eff : _viewModel.TotalDurationUs;
    }

    public void RequestVisibleTilePrefetch()
    {
        var vm = _viewModel;
        if (vm == null || !vm.HasEffectiveMotionVideo || vm.TimelineFrames.Count == 0)
            return;

        var proj = vm.CurrentTimelineProjection;
        long[] pts = vm.GetCachedTimelineFrameStartUs();
        long srcTotal = vm.TotalDurationUs;
        double tileAspect = Math.Clamp(vm.EffectiveVideoAspectRatio, 0.55, 2.2);
        double tileW = Math.Max(28.0, FilmstripHeight * tileAspect);
        var indices = new HashSet<int>();

        for (int c = 0; c < proj.VideoClips.Count; c++)
        {
            var pc = proj.VideoClips[c];
            if (pc.Clip.Kind == TimelineClipKind.FreezeFrame)
            {
                if (pc.Clip.FreezeSourceFrameIndex >= 0 && pc.Clip.FreezeSourceFrameIndex < vm.TimelineFrames.Count)
                    indices.Add(pc.Clip.FreezeSourceFrameIndex);
                continue;
            }
            if (pc.Clip.Kind != TimelineClipKind.VideoSource) continue;

            double clipL = EffectiveUsToCanvasX(pc.TimelineStartUs);
            double clipR = EffectiveUsToCanvasX(pc.TimelineEndUs);
            if (clipR < _viewportLeft - 200.0 || clipL > _viewportLeft + _viewportWidth + 200.0)
                continue;

            int tileCount = Math.Max(1, (int)Math.Ceiling((clipR - clipL) / tileW));
            for (int t = 0; t < tileCount; t++)
            {
                double u = (t + 0.5) / tileCount;
                long srcUs = pc.Clip.SourceStartUs + (long)Math.Round(u * pc.Clip.DurationUs);
                int fIdx = EditTimelineMetrics.FindNearestFrameIndex(pts, srcUs);
                if (fIdx >= 0 && fIdx < vm.TimelineFrames.Count)
                    indices.Add(fIdx);
            }
        }

        if (vm.CurrentCoverFrameIndex >= 0 && vm.CurrentCoverFrameIndex < vm.TimelineFrames.Count)
            indices.Add(vm.CurrentCoverFrameIndex);
        if (vm.PlayheadFrameIndex >= 0 && vm.PlayheadFrameIndex < vm.TimelineFrames.Count)
            indices.Add(vm.PlayheadFrameIndex);

        if (indices.Count > 0)
            vm.FrameCache.RequestFilmstripIndices(new List<int>(indices));
    }

    public void CancelActiveDrag()
    {
        StopAutoScrollTimer();
        _hasLastPointerViewportX = false;
        if (_dragKind is CanvasDragKind.TrimVideoStart or CanvasDragKind.TrimVideoEnd or CanvasDragKind.TrimAudioStart or CanvasDragKind.TrimAudioEnd)
            _viewModel?.CancelClipEdgeTrim();

        _dragKind = CanvasDragKind.None;
        _reorderDraggingActive = false;
        _reorderTargetIndex = -1;
        _activeSnapGuideX = null;
        ReleaseCaptureSafe();
        Cursor = Cursor.Default;
        InvalidateVisual();
    }

    // ══════════════════════════════════════════════════════════════
    //  纯渲染 Render(DrawingContext)
    // ══════════════════════════════════════════════════════════════

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double canvasW = Bounds.Width;
        if (canvasW <= 1.0) return;

        bool isDark = ActualThemeVariant == ThemeVariant.Dark;
        Palette p = isDark ? DarkPalette : LightPalette;
        context.FillRectangle(p.TrackBg, new Rect(0, 0, canvasW, CanvasHeightDip));

        var vm = _viewModel;
        if (vm == null || !vm.HasEffectiveMotionVideo || vm.TimelineFrames.Count == 0)
            return;

        var proj = vm.CurrentTimelineProjection;
        long effectiveTotalUs = GetEffectiveTotalUs();
        if (effectiveTotalUs <= 0L)
            return;

        DrawRulerLane(context, effectiveTotalUs, isDark, p);
        DrawVideoClipsLane(context, vm, proj, isDark, p);
        DrawAudioClipsLane(context, vm, proj, isDark, p);
        DrawHoverGhostCursor(context, p);
        DrawMagneticSnapGuide(context, p);
        DrawCoverMarker(context, vm, p);
        DrawPlayhead(context, vm, p);
    }

    private void DrawRulerLane(DrawingContext ctx, long effectiveTotalUs, bool isDark, Palette p)
    {
        double canvasW = GetCanvasWidth();
        double ppu = GetPixelsPerUs();
        ctx.FillRectangle(p.RulerBg, new Rect(0, 0, canvasW, RulerHeight));
        ctx.DrawLine(p.RulerBorderPen, new Point(0, RulerHeight - 0.5), new Point(canvasW, RulerHeight - 0.5));

        if (ppu <= 0.0) return;
        long rulerMaxUs = Math.Max(effectiveTotalUs, (long)Math.Ceiling((canvasW - TrackHorizontalPadding) / ppu));
        long majorStepUs = DesktopTimelineMath.ComputeRulerMajorStepUs(Math.Max(1L, effectiveTotalUs), Math.Max(1.0, effectiveTotalUs * ppu));
        long minorStepUs = Math.Max(1L, majorStepUs / 4L);
        double visLeft = Math.Max(0.0, _viewportLeft - 60.0);
        double visRight = _viewportLeft + _viewportWidth + 60.0;

        for (long stepIdx = 0; ; stepIdx++)
        {
            long t = stepIdx * minorStepUs;
            if (t > rulerMaxUs) break;

            double x = Math.Floor(TrackHorizontalPadding + t * ppu) + 0.5;
            if (x < visLeft) continue;
            if (x > visRight) break;

            if (stepIdx % 4 == 0)
            {
                ctx.DrawLine(p.RulerMajorTickPen, new Point(x, 14.0), new Point(x, RulerHeight - 1.0));
                double sec = t / 1_000_000.0;
                string label = majorStepUs < 100_000L
                    ? $"{sec.ToString("F2", CultureInfo.InvariantCulture)}s"
                    : $"{sec.ToString("F1", CultureInfo.InvariantCulture)}s";
                FormattedText ft = GetOrCreateRulerText(label, isDark, p.RulerTextBrush);
                double textX = Math.Min(canvasW - 34.0, x + 3.0);
                ctx.DrawText(ft, new Point(textX, 1.5));
            }
            else
            {
                ctx.DrawLine(p.RulerMinorTickPen, new Point(x, 18.0), new Point(x, RulerHeight - 1.0));
            }
        }
    }

    private void DrawVideoClipsLane(DrawingContext ctx, EditViewModel vm, TimelineProjection proj, bool isDark, Palette p)
    {
        long[] pts = vm.GetCachedTimelineFrameStartUs();
        int count = vm.TimelineFrames.Count;
        double tileAspect = Math.Clamp(vm.EffectiveVideoAspectRatio, 0.55, 2.2);
        double tileW = Math.Max(28.0, FilmstripHeight * tileAspect);
        int nearestFallbackDist = Math.Max(10, count / 4);
        bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
        double fps = vm.EffectiveTimelineFps;
        var effectiveSlices = proj.ComputeEffectiveFrameSlices(pts, vm.TotalDurationUs, fps);
        double avgFrameWidthPx = effectiveSlices.Count > 0 ? GetTrackWidth() / effectiveSlices.Count : 0.0;
        bool usePerFrameTileGrid = _displayMode == TimelineDisplayMode.FrameProportional || avgFrameWidthPx >= 30.0;

        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var pc = proj.VideoClips[i];
            double rawL = EffectiveUsToCanvasX(pc.TimelineStartUs);
            double rawR = EffectiveUsToCanvasX(pc.TimelineEndUs);
            double insetL = i > 0 ? 1.0 : 0.0;
            double insetR = i < proj.VideoClips.Count - 1 ? 1.0 : 0.0;
            double clipL = rawL + insetL;
            double clipR = Math.Max(clipL + 4.0, rawR - insetR);

            if (clipR < _viewportLeft - 40.0 || clipL > _viewportLeft + _viewportWidth + 40.0)
                continue;

            var clipRect = new Rect(clipL, FilmstripTop, clipR - clipL, FilmstripHeight);
            bool isSelected = vm.SelectedVideoClipId == pc.Clip.ClipId;
            bool isHovered = _hoveredVideoClipId == pc.Clip.ClipId;

            using (ctx.PushClip(new RoundedRect(clipRect, 5.0)))
            {
                if (pc.Clip.Kind == TimelineClipKind.ExternalImage)
                {
                    Bitmap? extBmp = TryGetExternalImageBitmap(pc.Clip.AssetPath);
                    DrawRepeatedThumbTiles(ctx, extBmp, clipRect, tileW, p);
                    DrawStaticClipBadge(ctx, clipRect, $"{(isZh ? "图片" : "Img")} {pc.DurationUs / 1_000_000.0:F1}s", isDark, p);
                }
                else if (pc.Clip.Kind == TimelineClipKind.ExternalVideo)
                {
                    ctx.FillRectangle(p.PlaceholderEven, clipRect);
                    ctx.FillRectangle(p.ReorderGhostFill, clipRect);
                    string name = !string.IsNullOrWhiteSpace(pc.Clip.AssetPath)
                        ? Path.GetFileNameWithoutExtension(pc.Clip.AssetPath)
                        : (isZh ? "外部视频" : "Ext Video");
                    if (name.Length > 14) name = name[..14] + "…";
                    DrawStaticClipBadge(ctx, clipRect, $"{name} · {pc.DurationUs / 1_000_000.0:F1}s", isDark, p);
                }
                else if (pc.Clip.Kind == TimelineClipKind.FreezeFrame)
                {
                    int fIdx = Math.Clamp(pc.Clip.FreezeSourceFrameIndex, 0, Math.Max(0, count - 1));
                    using var lease = vm.FrameCache.TryAcquireFilmstripBitmapOrNearest(fIdx, out _, nearestFallbackDist);
                    DrawRepeatedThumbTiles(ctx, lease?.Bitmap, clipRect, tileW, p);
                    DrawStaticClipBadge(ctx, clipRect, $"{(isZh ? "定格" : "Freeze")} {pc.DurationUs / 1_000_000.0:F1}s", isDark, p);
                }
                else if (usePerFrameTileGrid)
                {
                    // 方格模式 / 高倍放大模式：严格一帧一格渲染 + 帧分隔线 + #帧号角标
                    for (int s = 0; s < effectiveSlices.Count; s++)
                    {
                        var sl = effectiveSlices[s];
                        if (sl.ClipIndex != i) continue;
                        double fl = EffectiveUsToCanvasX(sl.TimelineStartUs);
                        double fr = EffectiveUsToCanvasX(sl.TimelineEndUs);
                        if (fr < _viewportLeft - 24.0 || fl > _viewportLeft + _viewportWidth + 24.0)
                            continue;

                        double fw = Math.Max(1.0, fr - fl);
                        var dest = new Rect(fl, FilmstripTop, fw + 0.5, FilmstripHeight);
                        using var lease = sl.SourceFrameIndex >= 0
                            ? vm.FrameCache.TryAcquireFilmstripBitmapOrNearest(sl.SourceFrameIndex, out _, nearestFallbackDist)
                            : null;
                        if (lease != null)
                        {
                            Rect srcRect = ComputeAspectFillSourceRect(lease.Bitmap, dest.Width, dest.Height);
                            ctx.DrawImage(lease.Bitmap, srcRect, dest);
                        }
                        else
                        {
                            ctx.FillRectangle((s & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, dest);
                        }

                        if (fl > clipL + 1.0)
                        {
                            double sepX = Math.Floor(fl) + 0.5;
                            ctx.DrawLine(p.ClipIdleBorderPen, new Point(sepX, FilmstripTop), new Point(sepX, FilmstripBottom));
                        }

                        if (fw >= 36.0 && sl.SourceFrameIndex >= 0)
                        {
                            string numText = $"#{sl.SourceFrameIndex + 1}";
                            FormattedText ft = GetOrCreateBadgeText(numText, isDark, p.StaticClipBadgeFg);
                            var badgeRect = new Rect(fl + 3.0, FilmstripBottom - 15.0, ft.Width + 6.0, 12.0);
                            ctx.FillRectangle(p.StaticClipBadgeBg, badgeRect, 3.0f);
                            ctx.DrawText(ft, new Point(badgeRect.X + 3.0, badgeRect.Y + (badgeRect.Height - ft.Height) * 0.5));
                        }
                    }
                }
                else
                {
                    int tileCount = Math.Max(1, (int)Math.Ceiling(clipRect.Width / tileW));
                    double actualTileW = clipRect.Width / tileCount;
                    for (int t = 0; t < tileCount; t++)
                    {
                        double tx = clipRect.X + t * actualTileW;
                        if (tx + actualTileW < _viewportLeft - 20.0 || tx > _viewportLeft + _viewportWidth + 20.0)
                            continue;

                        double u = (t + 0.5) / tileCount;
                        long srcUs = pc.Clip.SourceStartUs + (long)Math.Round(u * pc.Clip.DurationUs);
                        int repIdx = EditTimelineMetrics.FindNearestFrameIndex(pts, srcUs);
                        var dest = new Rect(tx, FilmstripTop, actualTileW + 0.5, FilmstripHeight);
                        using var lease = repIdx >= 0
                            ? vm.FrameCache.TryAcquireFilmstripBitmapOrNearest(repIdx, out _, nearestFallbackDist)
                            : null;
                        if (lease != null)
                        {
                            Rect srcRect = ComputeAspectFillSourceRect(lease.Bitmap, dest.Width, dest.Height);
                            ctx.DrawImage(lease.Bitmap, srcRect, dest);
                        }
                        else
                        {
                            ctx.FillRectangle((t & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, dest);
                        }
                    }
                }
            }

            // 片段卡片边框与选中态无损收边把手
            IPen borderPen = isSelected ? p.ClipSelectedBorderPen : (isHovered ? p.ClipHoverBorderPen : p.ClipIdleBorderPen);
            ctx.DrawRectangle(null, borderPen, new Rect(clipRect.X + 0.75, clipRect.Y + 0.75, Math.Max(2.0, clipRect.Width - 1.5), clipRect.Height - 1.5), 5.0f, 5.0f);

            if ((isSelected || isHovered) && clipRect.Width >= 22.0)
            {
                DrawClipEdgeHandles(ctx, clipRect, isSelected, p);
            }

            // PR 风格方向方括号高亮：清晰指示正在裁剪哪一段的哪一侧（左 [ 或 右 ]）
            bool activeEdgeStart = (_dragKind == CanvasDragKind.TrimVideoStart && _dragClipId == pc.Clip.ClipId) ||
                                   (_dragKind == CanvasDragKind.None && !_hoveredEdgeIsAudio && _hoveredEdgeClipId == pc.Clip.ClipId && _hoveredEdgeIsStart);
            bool activeEdgeEnd = (_dragKind == CanvasDragKind.TrimVideoEnd && _dragClipId == pc.Clip.ClipId) ||
                                 (_dragKind == CanvasDragKind.None && !_hoveredEdgeIsAudio && _hoveredEdgeClipId == pc.Clip.ClipId && !_hoveredEdgeIsStart);
            if (activeEdgeStart) DrawDirectionalTrimBracket(ctx, clipRect, isStartEdge: true, p);
            if (activeEdgeEnd) DrawDirectionalTrimBracket(ctx, clipRect, isStartEdge: false, p);
        }

        // 片段拖拽换序时的幽灵块与插入指示线
        if (_dragKind == CanvasDragKind.ReorderVideoClip && _reorderDraggingActive && _reorderTargetIndex >= 0)
        {
            double ghostW = 72.0;
            var ghostRect = new Rect(_dragCurrentCanvasX - ghostW * 0.5, FilmstripTop + 3.0, ghostW, FilmstripHeight - 6.0);
            ctx.FillRectangle(p.ReorderGhostFill, ghostRect, 5.0f);
            ctx.DrawRectangle(null, p.ClipSelectedBorderPen, ghostRect, 5.0f, 5.0f);

            double insertX = _reorderTargetIndex >= proj.VideoClips.Count
                ? EffectiveUsToCanvasX(proj.EffectiveVideoDurationUs)
                : EffectiveUsToCanvasX(proj.VideoClips[_reorderTargetIndex].TimelineStartUs);
            insertX = Math.Floor(insertX) + 0.5;
            ctx.DrawLine(p.ReorderInsertPen, new Point(insertX, FilmstripTop - 4.0), new Point(insertX, FilmstripBottom + 4.0));
        }
    }

    private void DrawAudioClipsLane(DrawingContext ctx, EditViewModel vm, TimelineProjection proj, bool isDark, Palette p)
    {
        bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
        double trackW = GetTrackWidth();
        var fullAudioRect = new Rect(TrackHorizontalPadding, WaveformTop, trackW, WaveformHeight);

        if (!vm.HasAudioTrack || proj.AudioClips.Count == 0 || vm.FrameCache.WaveformState == TimelineWaveformState.NoAudio)
        {
            ctx.FillRectangle(p.AudioTrackBg, fullAudioRect, 4.0f);
            string emptyLabel = !vm.HasAudioTrack ? (isZh ? "无音轨" : "No audio") : (isZh ? "已移除音频" : "Audio removed");
            FormattedText ft = GetOrCreateRulerText(emptyLabel, isDark, p.AudioEmptyTextBrush);
            double visCenterX = Math.Clamp(_viewportLeft + _viewportWidth * 0.5, TrackHorizontalPadding + 24.0, Math.Max(TrackHorizontalPadding + 24.0, TrackHorizontalPadding + trackW - 24.0));
            ctx.DrawText(ft, new Point(visCenterX - ft.Width * 0.5, WaveformTop + (WaveformHeight - ft.Height) * 0.5));
            return;
        }

        IReadOnlyList<float> peaks = vm.AudioWaveformPeaks;
        long srcTotalUs = Math.Max(1L, vm.TotalDurationUs);
        double baseY = WaveformBottom - 3.5;
        double maxBarH = WaveformHeight - 7.5;
        const double barW = 2.5;
        const double barPitch = 4.0;

        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            double rawL = EffectiveUsToCanvasX(pa.TimelineStartUs);
            double rawR = EffectiveUsToCanvasX(pa.TimelineEndUs);
            double insetL = i > 0 ? 1.0 : 0.0;
            double insetR = i < proj.AudioClips.Count - 1 ? 1.0 : 0.0;
            double aL = rawL + insetL;
            double aR = Math.Max(aL + 4.0, rawR - insetR);

            if (aR < _viewportLeft - 40.0 || aL > _viewportLeft + _viewportWidth + 40.0)
                continue;

            var aRect = new Rect(aL, WaveformTop, aR - aL, WaveformHeight);
            bool isSelected = vm.SelectedAudioClipId == pa.Clip.ClipId;
            bool isLinkedHighlight = !isSelected && vm.IsAudioLinked && vm.SelectedVideoClipId.HasValue && pa.Clip.LinkedVideoClipId == vm.SelectedVideoClipId;
            bool isHovered = _hoveredAudioClipId == pa.Clip.ClipId;
            bool clipMuted = vm.DraftRemoveAudio || pa.Clip.IsMuted || pa.Clip.IsSilenceSpacer;

            using (ctx.PushClip(new RoundedRect(aRect, 4.0)))
            {
                ctx.FillRectangle(clipMuted ? p.AudioMutedBg : p.AudioTrackBg, aRect);
                double midY = Math.Floor(WaveformTop + WaveformHeight * 0.5) + 0.5;
                ctx.DrawLine(p.AudioGridLinePen, new Point(aL, midY), new Point(aR, midY));
                ctx.DrawLine(p.WaveformBaselinePen, new Point(aL, Math.Floor(baseY) + 0.5), new Point(aR, Math.Floor(baseY) + 0.5));

                if (clipMuted || peaks.Count == 0)
                {
                    if (aRect.Width >= 34.0)
                    {
                        string tag = pa.Clip.IsSilenceSpacer ? (isZh ? "静音段" : "Silent") : (isZh ? "已静音" : "Muted");
                        FormattedText ft = GetOrCreateBadgeText(tag, isDark, p.AudioEmptyTextBrush);
                        ctx.DrawText(ft, new Point(aRect.X + (aRect.Width - ft.Width) * 0.5, aRect.Y + (aRect.Height - ft.Height) * 0.5));
                    }
                }
                else
                {
                    double volMult = Math.Clamp((vm.DraftVolumePercent / 100.0) * (pa.Clip.VolumePercent / 100.0), 0.0, 2.0);
                    double innerL = aL + 2.5;
                    double innerR = aR - 2.5;
                    double usableW = Math.Max(1.0, innerR - innerL);
                    int cols = Math.Max(1, (int)Math.Floor(usableW / barPitch));
                    double srcUStart = Math.Clamp((double)pa.Clip.SourceStartUs / srcTotalUs, 0.0, 1.0);
                    double srcUEnd = Math.Clamp((double)pa.Clip.SourceEndUs / srcTotalUs, srcUStart, 1.0);

                    for (int col = 0; col < cols; col++)
                    {
                        double bx = innerL + col * barPitch;
                        if (bx + barW < _viewportLeft - 8.0 || bx > _viewportLeft + _viewportWidth + 8.0)
                            continue;

                        double u0 = srcUStart + ((double)col / cols) * (srcUEnd - srcUStart);
                        double u1 = srcUStart + ((double)(col + 1) / cols) * (srcUEnd - srcUStart);
                        double peak = SampleSpectrumPeak(peaks, u0, u1);
                        double level = Math.Clamp(peak * volMult, 0.0, 1.0);
                        double barH = Math.Clamp(2.0 + level * (maxBarH - 2.0), 2.0, maxBarH);
                        double barTop = baseY - barH;
                        ctx.FillRectangle(p.WaveformActive, new Rect(bx, barTop, barW, barH), 1.0f);
                        if (barH >= 6.0)
                        {
                            IBrush capBrush = level >= 0.92 ? p.WaveformClipAccent : p.WaveformPeakCap;
                            ctx.FillRectangle(capBrush, new Rect(bx, barTop, barW, 1.5), 0.75f);
                        }
                    }
                }
            }

            IPen borderPen = isSelected
                ? p.ClipSelectedBorderPen
                : (isLinkedHighlight ? p.LinkedAudioBorderPen : (isHovered ? p.ClipHoverBorderPen : p.ClipIdleBorderPen));
            ctx.DrawRectangle(null, borderPen, new Rect(aRect.X + 0.75, aRect.Y + 0.75, Math.Max(2.0, aRect.Width - 1.5), aRect.Height - 1.5), 4.0f, 4.0f);

            if (isSelected && aRect.Width >= 20.0)
            {
                DrawClipEdgeHandles(ctx, aRect, isSelected: true, p);
            }

            bool activeAudioStart = (_dragKind == CanvasDragKind.TrimAudioStart && _dragClipId == pa.Clip.ClipId) ||
                                    (_dragKind == CanvasDragKind.None && _hoveredEdgeIsAudio && _hoveredEdgeClipId == pa.Clip.ClipId && _hoveredEdgeIsStart);
            bool activeAudioEnd = (_dragKind == CanvasDragKind.TrimAudioEnd && _dragClipId == pa.Clip.ClipId) ||
                                  (_dragKind == CanvasDragKind.None && _hoveredEdgeIsAudio && _hoveredEdgeClipId == pa.Clip.ClipId && !_hoveredEdgeIsStart);
            if (activeAudioStart) DrawDirectionalTrimBracket(ctx, aRect, isStartEdge: true, p);
            if (activeAudioEnd) DrawDirectionalTrimBracket(ctx, aRect, isStartEdge: false, p);

            // 锁链矢量图标：取代“链”字，一眼分辨哪些音频段已绑定、哪些已解绑
            if (pa.Clip.LinkedVideoClipId.HasValue && aRect.Width >= 24.0)
            {
                DrawChainLinkBadge(ctx, aRect.X + 4.0, aRect.Y + 3.0, p);
            }
        }

        // 独立音频段拖拽换序幽灵块与插入线
        if (_dragKind == CanvasDragKind.ReorderAudioClip && _reorderDraggingActive && _reorderTargetIndex >= 0)
        {
            double ghostW = 64.0;
            var ghostRect = new Rect(_dragCurrentCanvasX - ghostW * 0.5, WaveformTop + 2.0, ghostW, WaveformHeight - 4.0);
            ctx.FillRectangle(p.ReorderGhostFill, ghostRect, 4.0f);
            ctx.DrawRectangle(null, p.ClipSelectedBorderPen, ghostRect, 4.0f, 4.0f);

            double insertX = _reorderTargetIndex >= proj.AudioClips.Count
                ? EffectiveUsToCanvasX(proj.EffectiveAudioDurationUs)
                : EffectiveUsToCanvasX(proj.AudioClips[_reorderTargetIndex].TimelineStartUs);
            insertX = Math.Floor(insertX) + 0.5;
            ctx.DrawLine(p.ReorderInsertPen, new Point(insertX, WaveformTop - 3.0), new Point(insertX, WaveformBottom + 3.0));
        }
    }

    private static void DrawDirectionalTrimBracket(DrawingContext ctx, Rect rect, bool isStartEdge, Palette p)
    {
        const double armW = 7.0;
        const double thick = 2.5;
        IBrush brush = p.PlayheadSpanBarBrush;
        if (isStartEdge)
        {
            // PR 风格左方括号 [
            ctx.FillRectangle(brush, new Rect(rect.X, rect.Y, thick, rect.Height), 1.0f);
            ctx.FillRectangle(brush, new Rect(rect.X, rect.Y, armW, thick), 1.0f);
            ctx.FillRectangle(brush, new Rect(rect.X, rect.Bottom - thick, armW, thick), 1.0f);
        }
        else
        {
            // PR 风格右方括号 ]
            ctx.FillRectangle(brush, new Rect(rect.Right - thick, rect.Y, thick, rect.Height), 1.0f);
            ctx.FillRectangle(brush, new Rect(rect.Right - armW, rect.Y, armW, thick), 1.0f);
            ctx.FillRectangle(brush, new Rect(rect.Right - armW, rect.Bottom - thick, armW, thick), 1.0f);
        }
    }

    private static void DrawChainLinkBadge(DrawingContext ctx, double x, double y, Palette p)
    {
        var bg = new Rect(x, y, 14.0, 12.0);
        ctx.FillRectangle(p.StaticClipBadgeBg, bg, 3.0f);

        // 两个互扣圆角小环（矢量锁链图标）
        var pen = new Pen(p.StaticClipBadgeFg, 1.25);
        ctx.DrawRectangle(null, pen, new Rect(x + 2.5, y + 3.8, 5.2, 4.4), 2.0f, 2.0f);
        ctx.DrawRectangle(null, pen, new Rect(x + 6.3, y + 3.8, 5.2, 4.4), 2.0f, 2.0f);
    }

    private static void DrawClipEdgeHandles(DrawingContext ctx, Rect rect, bool isSelected, Palette p)
    {
        double hW = isSelected ? 5.5 : 3.5;
        double hH = Math.Min(rect.Height - 8.0, 26.0);
        if (hH < 8.0) return;
        double hy = rect.Y + (rect.Height - hH) * 0.5;

        var leftRect = new Rect(rect.X + 1.5, hy, hW, hH);
        var rightRect = new Rect(rect.Right - 1.5 - hW, hy, hW, hH);
        ctx.FillRectangle(p.ClipHandleBrush, leftRect, 2.0f);
        ctx.FillRectangle(p.ClipHandleBrush, rightRect, 2.0f);

        if (isSelected)
        {
            double gxL = leftRect.X + leftRect.Width * 0.5;
            double gxR = rightRect.X + rightRect.Width * 0.5;
            ctx.DrawLine(p.ClipHandleGripPen, new Point(gxL, hy + 5.0), new Point(gxL, hy + hH - 5.0));
            ctx.DrawLine(p.ClipHandleGripPen, new Point(gxR, hy + 5.0), new Point(gxR, hy + hH - 5.0));
        }
    }

    private void DrawRepeatedThumbTiles(DrawingContext ctx, Bitmap? bmp, Rect clipRect, double tileW, Palette p)
    {
        int tileCount = Math.Max(1, (int)Math.Ceiling(clipRect.Width / tileW));
        double actualW = clipRect.Width / tileCount;
        for (int t = 0; t < tileCount; t++)
        {
            var dest = new Rect(clipRect.X + t * actualW, clipRect.Y, actualW + 0.5, clipRect.Height);
            if (bmp != null)
            {
                Rect srcRect = ComputeAspectFillSourceRect(bmp, dest.Width, dest.Height);
                ctx.DrawImage(bmp, srcRect, dest);
            }
            else
            {
                ctx.FillRectangle((t & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, dest);
            }
        }
    }

    private void DrawStaticClipBadge(DrawingContext ctx, Rect clipRect, string text, bool isDark, Palette p)
    {
        if (clipRect.Width < 36.0) return;
        FormattedText ft = GetOrCreateBadgeText(text, isDark, p.StaticClipBadgeFg);
        double pillW = Math.Min(clipRect.Width - 10.0, ft.Width + 8.0);
        var pill = new Rect(clipRect.X + 5.0, clipRect.Y + 4.0, pillW, 14.0);
        ctx.FillRectangle(p.StaticClipBadgeBg, pill, 3.0f);
        ctx.DrawText(ft, new Point(pill.X + 4.0, pill.Y + (pill.Height - ft.Height) * 0.5));
    }

    private void DrawCoverMarker(DrawingContext ctx, EditViewModel vm, Palette p)
    {
        var cov = vm.GetEffectiveCoverMapping();
        if (!cov.HasValue) return;
        double cx = EffectiveUsToCanvasX(cov.Value.TimelineUs);
        const double r = 6.5;
        ctx.DrawEllipse(p.CurrentPinFill, p.PinStrokePen, new Point(cx, CoverPinCenterY), r, r);
        using (ctx.PushTransform(Matrix.CreateScale(4.0, 4.0) * Matrix.CreateTranslation(cx, CoverPinCenterY)))
        {
            ctx.DrawGeometry(p.StarFill, null, UnitFivePointStarGeometry);
        }
    }

    private void DrawHoverGhostCursor(DrawingContext ctx, Palette p)
    {
        if (_hoverCanvasX is not double hx || _dragKind != CanvasDragKind.None)
            return;
        double x = Math.Floor(hx) + 0.5;
        ctx.DrawLine(p.HoverGhostPen, new Point(x, RulerHeight), new Point(x, WaveformBottom));
    }

    private void DrawMagneticSnapGuide(DrawingContext ctx, Palette p)
    {
        if (_activeSnapGuideX is not double gx)
            return;
        double x = Math.Floor(gx) + 0.5;
        ctx.DrawLine(p.SnapGuidePen, new Point(x, 0.0), new Point(x, WaveformBottom + 2.0));
    }

    /// <summary>
    /// Premiere Pro 风格离散帧左边界对齐播放头 + 帧宽指示横杠（Frame Span Bar）：
    /// 竖线精准停在当前帧左边界，顶部向右伸出当前 1 帧宽度横杠罩住整帧，放大/方格模式下清晰指明选中哪一帧。
    /// </summary>
    private void DrawPlayhead(DrawingContext ctx, EditViewModel vm, Palette p)
    {
        bool isPlaying = vm.IsTimelinePlaying && _livePlaybackPosition.HasValue;
        long posUs = isPlaying
            ? Math.Max(0L, _livePlaybackPosition!.Value.Ticks / 10L)
            : vm.PlayheadEffectiveUs;
        double x = Math.Floor(EffectiveUsToCanvasX(posUs)) + 0.5;

        long frameEndUs = isPlaying
            ? posUs + (long)Math.Round(1_000_000.0 / vm.EffectiveTimelineFps)
            : (vm.PlayheadEffectiveFrameEndUs > posUs
                ? vm.PlayheadEffectiveFrameEndUs
                : posUs + (long)Math.Round(1_000_000.0 / vm.EffectiveTimelineFps));
        double rightX = Math.Max(x + 6.0, Math.Floor(EffectiveUsToCanvasX(Math.Min(GetEffectiveTotalUs(), frameEndUs))) + 0.5);
        double spanW = Math.Max(6.0, rightX - x);

        // 1. 标尺与胶片顶部的当前整帧高亮罩层
        ctx.FillRectangle(p.PlayheadSpanTint, new Rect(x, 1.5, spanW, RulerHeight - 2.0));
        if (!isPlaying && spanW >= 10.0)
            ctx.FillRectangle(p.PlayheadSpanTint, new Rect(x, FilmstripTop, spanW, FilmstripHeight));

        // 2. PR 风格帧宽指示横杠 [x .. rightX] + 右端小竖勾
        ctx.FillRectangle(p.PlayheadSpanBarBrush, new Rect(x, RulerHeight - 3.0, spanW, 2.5), 0.75f);
        if (spanW >= 8.5)
            ctx.FillRectangle(p.PlayheadSpanBarBrush, new Rect(rightX - 1.5, RulerHeight - 5.5, 1.5, 5.0), 0.5f);

        // 3. 左对齐播放头竖线与顶部五角帽
        ctx.DrawLine(p.PlayheadHaloPen, new Point(x, 11.0), new Point(x, WaveformBottom + 2.0));
        ctx.DrawLine(p.PlayheadLinePen, new Point(x, 11.0), new Point(x, WaveformBottom + 2.0));
        using (ctx.PushTransform(Matrix.CreateTranslation(x, 0.0)))
        {
            ctx.DrawGeometry(p.PlayheadFill, p.PlayheadCapStrokePen, UnitPlayheadCapGeometry);
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  指针交互：单击选整段 / 拖边无损收放 / 拖主体换序 / 磁吸标尺
    // ══════════════════════════════════════════════════════════════

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var vm = _viewModel;
        if (vm == null || !vm.HasEffectiveMotionVideo || vm.TimelineFrames.Count == 0)
            return;

        Point pos = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        var proj = vm.CurrentTimelineProjection;

        if (props.IsMiddleButtonPressed)
        {
            _dragKind = CanvasDragKind.MiddlePan;
            _dragStartViewportX = GetViewportX(e);
            _dragStartScrollOffsetX = _viewportLeft;
            CapturePointerSafe(e.Pointer);
            Cursor = new Cursor(StandardCursorType.SizeAll);
            e.Handled = true;
            return;
        }

        if (props.IsRightButtonPressed)
        {
            long clickUs = CanvasXToEffectiveUs(pos.X);
            if (pos.Y >= WaveformTop && pos.Y <= WaveformBottom)
            {
                var hitA = HitTestAudioClip(proj, pos.X);
                if (hitA.HasValue)
                {
                    vm.SelectAudioClip(hitA.Value.Clip.ClipId);
                    vm.SeekEffectiveTimelineUs(clickUs, emitPreview: true);
                    AudioClipContextMenuRequested?.Invoke(hitA.Value, clickUs, pos);
                }
            }
            else if (pos.Y >= FilmstripTop && pos.Y <= FilmstripBottom)
            {
                var hitV = HitTestVideoClip(proj, pos.X);
                if (hitV.HasValue)
                {
                    vm.SelectVideoClip(hitV.Value.Clip.ClipId);
                    vm.SeekEffectiveTimelineUs(clickUs, emitPreview: true);
                    VideoClipContextMenuRequested?.Invoke(hitV.Value, clickUs, pos);
                }
            }
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
            return;

        Focus();
        UserSeekStarted?.Invoke();

        // 1. 标尺区或封面星标区：拖动播放头
        if (pos.Y < FilmstripTop)
        {
            long snappedUs = ApplyMagneticSnap(CanvasXToEffectiveUs(pos.X), proj, vm, out double? snapX);
            _activeSnapGuideX = snapX;
            _dragKind = CanvasDragKind.ScrubPlayhead;
            vm.SeekEffectiveTimelineUs(snappedUs, emitPreview: true);
            CapturePointerSafe(e.Pointer);
            e.Handled = true;
            return;
        }

        // 2. 视频片段区（严格区分切缝左侧 ] 与右侧 [，不串边）
        bool additiveSelect = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (pos.Y >= FilmstripTop && pos.Y <= FilmstripBottom)
        {
            if (HitTestVideoClipEdge(proj, pos.X, out ProjectedVideoClip edgeClipV, out bool isStartV))
            {
                vm.SelectVideoClip(edgeClipV.Clip.ClipId, additive: additiveSelect);
                _dragKind = isStartV ? CanvasDragKind.TrimVideoStart : CanvasDragKind.TrimVideoEnd;
                _dragClipId = edgeClipV.Clip.ClipId;
                _dragStartCanvasX = pos.X;
                _dragStartPixelsPerUs = GetPixelsPerUs();
                _dragAnchorUs = CanvasXToEffectiveUs(pos.X);
                _lastPointerViewportX = GetViewportX(e);
                _hasLastPointerViewportX = true;
                vm.BeginClipEdgeTrim();
                CapturePointerSafe(e.Pointer);
                Cursor = GetDirectionalTrimCursor(isStartV);
                e.Handled = true;
                return;
            }

            var hitV = HitTestVideoClip(proj, pos.X);
            if (hitV.HasValue)
            {
                vm.SelectVideoClip(hitV.Value.Clip.ClipId, additive: additiveSelect);

                // 单击选整段 + 定位播放头到点击处（便于“点一下 -> 点分割”两步完成）；若拖拽 > 8px 且有多段则转为拖拽换序
                long clickUs = ApplyMagneticSnap(CanvasXToEffectiveUs(pos.X), proj, vm, out _);
                vm.SeekEffectiveTimelineUs(clickUs, emitPreview: true);

                if (proj.VideoClips.Count > 1)
                {
                    _dragKind = CanvasDragKind.ReorderVideoClip;
                    _dragClipId = hitV.Value.Clip.ClipId;
                    _dragOrigClipIndex = hitV.Value.Index;
                    _dragStartCanvasX = pos.X;
                    _dragCurrentCanvasX = pos.X;
                    _lastPointerViewportX = GetViewportX(e);
                    _hasLastPointerViewportX = true;
                    _reorderDraggingActive = false;
                    _reorderTargetIndex = hitV.Value.Index;
                    CapturePointerSafe(e.Pointer);
                }
                e.Handled = true;
                return;
            }
        }

        // 3. 音频片段区（严格区分切缝左右侧 + 双向一体绑定裁剪）
        if (pos.Y >= WaveformTop && pos.Y <= WaveformBottom)
        {
            if (HitTestAudioClipEdge(proj, pos.X, out ProjectedAudioClip edgeClipA, out bool isStartA))
            {
                vm.SelectAudioClip(edgeClipA.Clip.ClipId, additive: additiveSelect);
                _dragKind = isStartA ? CanvasDragKind.TrimAudioStart : CanvasDragKind.TrimAudioEnd;
                _dragClipId = edgeClipA.Clip.ClipId;
                _dragStartCanvasX = pos.X;
                _dragStartPixelsPerUs = GetPixelsPerUs();
                _dragAnchorUs = CanvasXToEffectiveUs(pos.X);
                _lastPointerViewportX = GetViewportX(e);
                _hasLastPointerViewportX = true;
                vm.BeginClipEdgeTrim();
                CapturePointerSafe(e.Pointer);
                Cursor = GetDirectionalTrimCursor(isStartA);
                e.Handled = true;
                return;
            }

            var hitA = HitTestAudioClip(proj, pos.X);
            if (hitA.HasValue)
            {
                vm.SelectAudioClip(hitA.Value.Clip.ClipId, additive: additiveSelect);

                long clickUs = CanvasXToEffectiveUs(pos.X);
                vm.SeekEffectiveTimelineUs(clickUs, emitPreview: true);

                // 未绑定的音频段支持独立拖拽换序；已绑定的音频段拖动时联动移动对应视频段
                if (!hitA.Value.Clip.LinkedVideoClipId.HasValue && proj.AudioClips.Count > 1)
                {
                    _dragKind = CanvasDragKind.ReorderAudioClip;
                    _dragClipId = hitA.Value.Clip.ClipId;
                    _dragOrigClipIndex = hitA.Value.Index;
                    _dragStartCanvasX = pos.X;
                    _dragCurrentCanvasX = pos.X;
                    _lastPointerViewportX = GetViewportX(e);
                    _hasLastPointerViewportX = true;
                    _reorderDraggingActive = false;
                    _reorderTargetIndex = hitA.Value.Index;
                    CapturePointerSafe(e.Pointer);
                }
                else if (hitA.Value.Clip.LinkedVideoClipId.HasValue && proj.VideoClips.Count > 1)
                {
                    var linkedV = proj.FindVideoClip(hitA.Value.Clip.LinkedVideoClipId.Value);
                    if (linkedV.HasValue)
                    {
                        _dragKind = CanvasDragKind.ReorderVideoClip;
                        _dragClipId = linkedV.Value.Clip.ClipId;
                        _dragOrigClipIndex = linkedV.Value.Index;
                        _dragStartCanvasX = pos.X;
                        _dragCurrentCanvasX = pos.X;
                        _lastPointerViewportX = GetViewportX(e);
                        _hasLastPointerViewportX = true;
                        _reorderDraggingActive = false;
                        _reorderTargetIndex = linkedV.Value.Index;
                        CapturePointerSafe(e.Pointer);
                    }
                }
                e.Handled = true;
                return;
            }
        }

        // 点击空白处取消选中
        vm.ClearClipSelection();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var vm = _viewModel;
        if (vm == null || !vm.HasEffectiveMotionVideo || vm.TimelineFrames.Count == 0)
            return;

        Point pos = e.GetPosition(this);
        _hoverCanvasX = pos.X;
        _hoverCanvasY = pos.Y;
        var proj = vm.CurrentTimelineProjection;

        if (_dragKind == CanvasDragKind.MiddlePan)
        {
            double deltaVp = GetViewportX(e) - _dragStartViewportX;
            ScrollOffsetRequested?.Invoke(_dragStartScrollOffsetX - deltaVp);
            e.Handled = true;
            return;
        }

        if (_dragKind == CanvasDragKind.ScrubPlayhead)
        {
            _lastPointerViewportX = GetViewportX(e);
            _hasLastPointerViewportX = true;
            UpdateAutoScrollTimerState();
            ApplyDragStepAtCanvasX(pos.X, vm, proj);
            e.Handled = true;
            return;
        }

        if (_dragKind is CanvasDragKind.TrimVideoStart or CanvasDragKind.TrimVideoEnd or CanvasDragKind.TrimAudioStart or CanvasDragKind.TrimAudioEnd)
        {
            _lastPointerViewportX = GetViewportX(e);
            _hasLastPointerViewportX = true;
            UpdateAutoScrollTimerState();
            ApplyDragStepAtCanvasX(pos.X, vm, proj);
            e.Handled = true;
            return;
        }

        if (_dragKind is CanvasDragKind.ReorderVideoClip or CanvasDragKind.ReorderAudioClip)
        {
            _lastPointerViewportX = GetViewportX(e);
            _hasLastPointerViewportX = true;
            UpdateAutoScrollTimerState();
            ApplyDragStepAtCanvasX(pos.X, vm, proj);
            e.Handled = true;
            return;
        }

        // 空闲悬停：更新光标、悬停高亮、读数与放大镜
        UpdateHoverState(vm, proj, pos);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragKind == CanvasDragKind.None) return;

        StopAutoScrollTimer();
        _hasLastPointerViewportX = false;
        var kind = _dragKind;
        _dragKind = CanvasDragKind.None;
        _activeSnapGuideX = null;
        ReleaseCaptureSafe();
        Cursor = Cursor.Default;

        if (kind is CanvasDragKind.TrimVideoStart or CanvasDragKind.TrimVideoEnd or CanvasDragKind.TrimAudioStart or CanvasDragKind.TrimAudioEnd)
        {
            _viewModel?.CommitClipEdgeTrim();
        }
        else if (kind == CanvasDragKind.ReorderVideoClip && _reorderDraggingActive && _reorderTargetIndex >= 0)
        {
            int targetIdx = _reorderTargetIndex > _dragOrigClipIndex
                ? _reorderTargetIndex - 1
                : _reorderTargetIndex;
            _viewModel?.CommitReorderVideoClip(_dragClipId, targetIdx);
        }
        else if (kind == CanvasDragKind.ReorderAudioClip && _reorderDraggingActive && _reorderTargetIndex >= 0)
        {
            int targetIdx = _reorderTargetIndex > _dragOrigClipIndex
                ? _reorderTargetIndex - 1
                : _reorderTargetIndex;
            _viewModel?.CommitReorderAudioClip(_dragClipId, targetIdx);
        }

        _reorderDraggingActive = false;
        _reorderTargetIndex = -1;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_dragKind != CanvasDragKind.None)
            CancelActiveDrag();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_dragKind != CanvasDragKind.None) return;
        _hoverCanvasX = null;
        _hoverCanvasY = null;
        _hoveredVideoClipId = null;
        _hoveredAudioClipId = null;
        _hoveredEdgeClipId = null;
        Cursor = Cursor.Default;
        HoverReadoutChanged?.Invoke(null);
        HoverLoupeChanged?.Invoke(null);
        InvalidateVisual();
    }

    private void UpdateHoverState(EditViewModel vm, TimelineProjection proj, Point pos)
    {
        _hoveredVideoClipId = null;
        _hoveredAudioClipId = null;
        _hoveredEdgeClipId = null;
        bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
        long hoverUs = CanvasXToEffectiveUs(pos.X);

        if (pos.Y >= FilmstripTop && pos.Y <= FilmstripBottom)
        {
            if (HitTestVideoClipEdge(proj, pos.X, out ProjectedVideoClip edgeV, out bool isStartV))
            {
                _hoveredVideoClipId = edgeV.Clip.ClipId;
                _hoveredEdgeClipId = edgeV.Clip.ClipId;
                _hoveredEdgeIsStart = isStartV;
                _hoveredEdgeIsAudio = false;
                Cursor = GetDirectionalTrimCursor(isStartV);
                string edgeTag = isStartV ? (isZh ? "裁左端 [" : "Trim In [") : (isZh ? "裁右端 ]" : "Trim Out ]");
                HoverReadoutChanged?.Invoke($"{edgeTag} · {(isZh ? "片段" : "Clip")} {edgeV.Index + 1}");
                HoverLoupeChanged?.Invoke(null);
                return;
            }

            var hitV = HitTestVideoClip(proj, pos.X);
            if (hitV.HasValue)
            {
                _hoveredVideoClipId = hitV.Value.Clip.ClipId;
                Cursor = new Cursor(StandardCursorType.Hand);

                string timeStr = EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0);
                string caption = proj.VideoClips.Count > 1
                    ? $"{(isZh ? "片段" : "Clip")} {hitV.Value.Index + 1} · {timeStr}"
                    : timeStr;
                HoverReadoutChanged?.Invoke(caption);

                var mapped = proj.MapTimelineToSource(hoverUs, vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs);
                if (mapped.HasValue && mapped.Value.SourceFrameIndex >= 0 && mapped.Value.SourceFrameIndex < vm.TimelineFrames.Count)
                {
                    string? badge = mapped.Value.SourceFrameIndex == vm.CurrentCoverFrameIndex
                        ? (isZh ? "封面" : "KEY")
                        : null;
                    HoverLoupeChanged?.Invoke(new TimelineHoverLoupeInfo(
                        mapped.Value.SourceFrameIndex, pos.X - _viewportLeft, caption, badge, false));
                }
                else
                {
                    HoverLoupeChanged?.Invoke(null);
                }
                return;
            }
        }
        else if (pos.Y >= WaveformTop && pos.Y <= WaveformBottom)
        {
            if (HitTestAudioClipEdge(proj, pos.X, out ProjectedAudioClip edgeA, out bool isStartA))
            {
                _hoveredAudioClipId = edgeA.Clip.ClipId;
                _hoveredEdgeClipId = edgeA.Clip.ClipId;
                _hoveredEdgeIsStart = isStartA;
                _hoveredEdgeIsAudio = true;
                Cursor = GetDirectionalTrimCursor(isStartA);
                string edgeTag = isStartA ? (isZh ? "裁音频左端 [" : "Trim Audio In [") : (isZh ? "裁音频右端 ]" : "Trim Audio Out ]");
                HoverReadoutChanged?.Invoke($"{edgeTag} · {EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0)}");
                HoverLoupeChanged?.Invoke(null);
                return;
            }

            var hitA = HitTestAudioClip(proj, pos.X);
            if (hitA.HasValue)
            {
                _hoveredAudioClipId = hitA.Value.Clip.ClipId;
                Cursor = new Cursor(StandardCursorType.Hand);
                HoverReadoutChanged?.Invoke($"{(isZh ? "音频" : "Audio")} · {EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0)}");
                HoverLoupeChanged?.Invoke(null);
                return;
            }
        }

        Cursor = pos.Y < FilmstripTop ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
        HoverReadoutChanged?.Invoke(EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0));
        HoverLoupeChanged?.Invoke(null);
    }

    private void ApplyDragStepAtCanvasX(double canvasX, EditViewModel vm, TimelineProjection proj)
    {
        if (_dragKind == CanvasDragKind.ScrubPlayhead)
        {
            long snappedUs = ApplyMagneticSnap(CanvasXToEffectiveUs(canvasX), proj, vm, out double? snapX);
            _activeSnapGuideX = snapX;
            vm.SeekEffectiveTimelineUs(snappedUs, emitPreview: true);
            HoverReadoutChanged?.Invoke(EditViewModel.FormatTabularSeconds(snappedUs / 1_000_000.0));
            HoverLoupeChanged?.Invoke(null);
            InvalidateVisual();
            return;
        }

        if (_dragKind is CanvasDragKind.TrimVideoStart or CanvasDragKind.TrimVideoEnd)
        {
            double ppu = _dragStartPixelsPerUs > 0.0 ? _dragStartPixelsPerUs : GetPixelsPerUs();
            long deltaUs = ppu > 0.0 ? (long)Math.Round((canvasX - _dragStartCanvasX) / ppu) : 0L;
            vm.PreviewVideoClipEdgeTrim(_dragClipId, isStartEdge: _dragKind == CanvasDragKind.TrimVideoStart, deltaUs);
            HoverReadoutChanged?.Invoke(EditViewModel.FormatTabularSeconds(vm.PlayheadEffectiveUs / 1_000_000.0));
            HoverLoupeChanged?.Invoke(null);
            InvalidateVisual();
            return;
        }

        if (_dragKind is CanvasDragKind.TrimAudioStart or CanvasDragKind.TrimAudioEnd)
        {
            double ppu = _dragStartPixelsPerUs > 0.0 ? _dragStartPixelsPerUs : GetPixelsPerUs();
            long deltaUs = ppu > 0.0 ? (long)Math.Round((canvasX - _dragStartCanvasX) / ppu) : 0L;
            vm.PreviewAudioClipEdgeTrim(_dragClipId, isStartEdge: _dragKind == CanvasDragKind.TrimAudioStart, deltaUs);
            HoverReadoutChanged?.Invoke(EditViewModel.FormatTabularSeconds(vm.PlayheadEffectiveUs / 1_000_000.0));
            HoverLoupeChanged?.Invoke(null);
            InvalidateVisual();
            return;
        }

        if (_dragKind is CanvasDragKind.ReorderVideoClip or CanvasDragKind.ReorderAudioClip)
        {
            _dragCurrentCanvasX = canvasX;
            if (!_reorderDraggingActive && Math.Abs(canvasX - _dragStartCanvasX) >= ReorderDragThresholdPx)
            {
                _reorderDraggingActive = true;
                Cursor = new Cursor(StandardCursorType.Hand);
            }

            if (_reorderDraggingActive)
            {
                _reorderTargetIndex = _dragKind == CanvasDragKind.ReorderAudioClip
                    ? ComputeAudioReorderInsertIndex(proj, canvasX)
                    : ComputeReorderInsertIndex(proj, canvasX);
                HoverLoupeChanged?.Invoke(null);
                InvalidateVisual();
            }
        }
    }

    private void UpdateAutoScrollTimerState()
    {
        if (_dragKind == CanvasDragKind.None || _dragKind == CanvasDragKind.MiddlePan || !_hasLastPointerViewportX)
        {
            StopAutoScrollTimer();
            return;
        }

        double maxScroll = Math.Max(0.0, GetCanvasWidth() - _viewportWidth);
        if (maxScroll <= 1.0)
        {
            StopAutoScrollTimer();
            return;
        }

        var (tier, dir) = ComputeThreeTierAutoScroll(_lastPointerViewportX, _viewportWidth);
        if (tier == TimelineAutoScrollTier.None || dir == 0)
        {
            StopAutoScrollTimer();
            return;
        }

        if (_autoScrollTimer == null)
        {
            _lastAutoScrollTimestamp = Stopwatch.GetTimestamp();
            _autoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _autoScrollTimer.Tick += OnAutoScrollTick;
            _autoScrollTimer.Start();
        }
    }

    private void StopAutoScrollTimer()
    {
        if (_autoScrollTimer != null)
        {
            _autoScrollTimer.Stop();
            _autoScrollTimer = null;
        }
    }

    private void OnAutoScrollTick(object? sender, EventArgs e)
    {
        var vm = _viewModel;
        if (vm == null || _dragKind == CanvasDragKind.None || _dragKind == CanvasDragKind.MiddlePan || !_hasLastPointerViewportX)
        {
            StopAutoScrollTimer();
            return;
        }

        var (tier, dir) = ComputeThreeTierAutoScroll(_lastPointerViewportX, _viewportWidth);
        if (tier == TimelineAutoScrollTier.None || dir == 0)
        {
            StopAutoScrollTimer();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dtSec = Math.Clamp((now - _lastAutoScrollTimestamp) / (double)Stopwatch.Frequency, 0.005, 0.05);
        _lastAutoScrollTimestamp = now;

        double speedPxPerSec = tier switch
        {
            TimelineAutoScrollTier.Slow => 180.0,
            TimelineAutoScrollTier.Medium => 420.0,
            TimelineAutoScrollTier.Fast => 820.0,
            _ => 0.0
        };

        double maxScroll = Math.Max(0.0, GetCanvasWidth() - _viewportWidth);
        double nextScroll = Math.Clamp(_viewportLeft + dir * speedPxPerSec * dtSec, 0.0, maxScroll);
        if (Math.Abs(nextScroll - _viewportLeft) > 0.1)
        {
            ScrollOffsetRequested?.Invoke(nextScroll);
            double clampedVpX = Math.Clamp(_lastPointerViewportX, 0.0, _viewportWidth);
            ApplyDragStepAtCanvasX(nextScroll + clampedVpX, vm, vm.CurrentTimelineProjection);
        }
    }

    private static (TimelineAutoScrollTier Tier, int Direction) ComputeThreeTierAutoScroll(double vpX, double vpW)
    {
        const double innerZone = 26.0;
        if (vpX < innerZone)
        {
            double beyond = innerZone - vpX;
            if (beyond > 72.0) return (TimelineAutoScrollTier.Fast, -1);
            if (beyond > 26.0) return (TimelineAutoScrollTier.Medium, -1);
            return (TimelineAutoScrollTier.Slow, -1);
        }
        if (vpX > vpW - innerZone)
        {
            double beyond = vpX - (vpW - innerZone);
            if (beyond > 72.0) return (TimelineAutoScrollTier.Fast, 1);
            if (beyond > 26.0) return (TimelineAutoScrollTier.Medium, 1);
            return (TimelineAutoScrollTier.Slow, 1);
        }
        return (TimelineAutoScrollTier.None, 0);
    }

    private bool HitTestVideoClipEdge(TimelineProjection proj, double canvasX, out ProjectedVideoClip clip, out bool isStartEdge)
    {
        clip = default;
        isStartEdge = false;
        double bestDist = EdgeHitThresholdPx + 0.01;
        bool found = false;

        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var pc = proj.VideoClips[i];
            double l = EffectiveUsToCanvasX(pc.TimelineStartUs);
            double r = EffectiveUsToCanvasX(pc.TimelineEndUs);
            if (r - l < 14.0) continue;

            // 切缝左侧严格归左段右边缘 ]，切缝右侧严格归右段左边缘 [
            if (canvasX >= l - EdgeHitThresholdPx && canvasX <= l + EdgeHitThresholdPx)
            {
                bool onLeftSideOfSeam = i > 0 && canvasX < l;
                if (!onLeftSideOfSeam)
                {
                    double d = Math.Abs(canvasX - l);
                    if (d < bestDist) { bestDist = d; clip = pc; isStartEdge = true; found = true; }
                }
            }
            if (canvasX >= r - EdgeHitThresholdPx && canvasX <= r + EdgeHitThresholdPx)
            {
                bool onRightSideOfSeam = i < proj.VideoClips.Count - 1 && canvasX >= r;
                if (!onRightSideOfSeam)
                {
                    double d = Math.Abs(canvasX - r);
                    if (d < bestDist) { bestDist = d; clip = pc; isStartEdge = false; found = true; }
                }
            }
        }
        return found;
    }

    private bool HitTestAudioClipEdge(TimelineProjection proj, double canvasX, out ProjectedAudioClip clip, out bool isStartEdge)
    {
        clip = default;
        isStartEdge = false;
        double bestDist = EdgeHitThresholdPx + 0.01;
        bool found = false;

        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            double l = EffectiveUsToCanvasX(pa.TimelineStartUs);
            double r = EffectiveUsToCanvasX(pa.TimelineEndUs);
            if (r - l < 14.0) continue;

            if (canvasX >= l - EdgeHitThresholdPx && canvasX <= l + EdgeHitThresholdPx)
            {
                bool onLeftSideOfSeam = i > 0 && canvasX < l;
                if (!onLeftSideOfSeam)
                {
                    double d = Math.Abs(canvasX - l);
                    if (d < bestDist) { bestDist = d; clip = pa; isStartEdge = true; found = true; }
                }
            }
            if (canvasX >= r - EdgeHitThresholdPx && canvasX <= r + EdgeHitThresholdPx)
            {
                bool onRightSideOfSeam = i < proj.AudioClips.Count - 1 && canvasX >= r;
                if (!onRightSideOfSeam)
                {
                    double d = Math.Abs(canvasX - r);
                    if (d < bestDist) { bestDist = d; clip = pa; isStartEdge = false; found = true; }
                }
            }
        }
        return found;
    }

    private static Cursor GetDirectionalTrimCursor(bool isStartEdge)
    {
        try
        {
            if (isStartEdge)
                return _trimStartBracketCursor ??= CreateBracketTrimCursor(isStartEdge: true);
            return _trimEndBracketCursor ??= CreateBracketTrimCursor(isStartEdge: false);
        }
        catch
        {
            return new Cursor(StandardCursorType.SizeWestEast);
        }
    }

    /// <summary>
    /// 生成 PR 风格方向裁剪光标：左边缘 [→，右边缘 ←]（红/白高对比，零外部图片依赖）。
    /// </summary>
    private static Cursor CreateBracketTrimCursor(bool isStartEdge)
    {
        const int size = 24;
        var wb = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = wb.Lock())
        {
            byte[] buf = new byte[size * size * 4];
            void Plot(int x, int y, byte r, byte g, byte b, byte a = 255)
            {
                if (x < 0 || x >= size || y < 0 || y >= size) return;
                int off = (y * size + x) * 4;
                buf[off] = b; buf[off + 1] = g; buf[off + 2] = r; buf[off + 3] = a;
            }
            void FillRect(int x0, int y0, int w, int h, byte r, byte g, byte b)
            {
                for (int y = y0; y < y0 + h; y++)
                    for (int x = x0; x < x0 + w; x++)
                        Plot(x, y, r, g, b);
            }

            // 白色描边 + PR 红色主体 [ 或 ]
            if (isStartEdge)
            {
                // 外描边
                FillRect(6, 3, 4, 18, 255, 255, 255);
                FillRect(6, 3, 9, 4, 255, 255, 255);
                FillRect(6, 17, 9, 4, 255, 255, 255);
                // 红色主体 [
                FillRect(7, 4, 2, 16, 239, 68, 68);
                FillRect(7, 4, 7, 2, 239, 68, 68);
                FillRect(7, 18, 7, 2, 239, 68, 68);
                // 向右小箭头 →
                FillRect(12, 11, 7, 2, 255, 255, 255);
                FillRect(16, 9, 2, 6, 255, 255, 255);
                FillRect(18, 10, 2, 4, 255, 255, 255);
                FillRect(13, 11, 6, 2, 239, 68, 68);
            }
            else
            {
                // 外描边
                FillRect(14, 3, 4, 18, 255, 255, 255);
                FillRect(9, 3, 9, 4, 255, 255, 255);
                FillRect(9, 17, 9, 4, 255, 255, 255);
                // 红色主体 ]
                FillRect(15, 4, 2, 16, 239, 68, 68);
                FillRect(10, 4, 7, 2, 239, 68, 68);
                FillRect(10, 18, 7, 2, 239, 68, 68);
                // 向左小箭头 ←
                FillRect(5, 11, 7, 2, 255, 255, 255);
                FillRect(6, 9, 2, 6, 255, 255, 255);
                FillRect(4, 10, 2, 4, 255, 255, 255);
                FillRect(5, 11, 6, 2, 239, 68, 68);
            }

            Marshal.Copy(buf, 0, fb.Address, buf.Length);
        }
        return new Cursor(wb, new PixelPoint(12, 12));
    }

    private ProjectedVideoClip? HitTestVideoClip(TimelineProjection proj, double canvasX)
    {
        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var pc = proj.VideoClips[i];
            double l = EffectiveUsToCanvasX(pc.TimelineStartUs);
            double r = EffectiveUsToCanvasX(pc.TimelineEndUs);
            if (canvasX >= l - 2.0 && canvasX <= r + 2.0)
                return pc;
        }
        return null;
    }

    private ProjectedAudioClip? HitTestAudioClip(TimelineProjection proj, double canvasX)
    {
        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            double l = EffectiveUsToCanvasX(pa.TimelineStartUs);
            double r = EffectiveUsToCanvasX(pa.TimelineEndUs);
            if (canvasX >= l - 2.0 && canvasX <= r + 2.0)
                return pa;
        }
        return null;
    }

    private int ComputeReorderInsertIndex(TimelineProjection proj, double canvasX)
    {
        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var pc = proj.VideoClips[i];
            double midX = (EffectiveUsToCanvasX(pc.TimelineStartUs) + EffectiveUsToCanvasX(pc.TimelineEndUs)) * 0.5;
            if (canvasX < midX)
                return i;
        }
        return proj.VideoClips.Count;
    }

    private int ComputeAudioReorderInsertIndex(TimelineProjection proj, double canvasX)
    {
        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            double midX = (EffectiveUsToCanvasX(pa.TimelineStartUs) + EffectiveUsToCanvasX(pa.TimelineEndUs)) * 0.5;
            if (canvasX < midX)
                return i;
        }
        return proj.AudioClips.Count;
    }

    private long ApplyMagneticSnap(long rawUs, TimelineProjection proj, EditViewModel vm, out double? snapGuideX)
    {
        snapGuideX = null;
        double rawX = EffectiveUsToCanvasX(rawUs);
        double bestDist = SnapThresholdPx + 0.01;
        long bestUs = rawUs;
        double? bestX = null;

        var snaps = proj.CollectSnapPointsUs();
        for (int i = 0; i < snaps.Count; i++)
        {
            double sx = EffectiveUsToCanvasX(snaps[i]);
            double d = Math.Abs(rawX - sx);
            if (d < bestDist)
            {
                bestDist = d;
                bestUs = snaps[i];
                bestX = sx;
            }
        }

        var cov = vm.GetEffectiveCoverMapping();
        if (cov.HasValue)
        {
            double cx = EffectiveUsToCanvasX(cov.Value.TimelineUs);
            double d = Math.Abs(rawX - cx);
            if (d < bestDist)
            {
                bestDist = d;
                bestUs = cov.Value.TimelineUs;
                bestX = cx;
            }
        }

        snapGuideX = bestX;
        return bestUs;
    }

    private double GetViewportX(PointerEventArgs e)
    {
        if (_viewportReference != null)
            return e.GetPosition(_viewportReference).X;
        return e.GetPosition(this).X - _viewportLeft;
    }

    private void CapturePointerSafe(IPointer pointer)
    {
        try
        {
            _capturedPointer = pointer;
            pointer.Capture(this);
        }
        catch { }
    }

    private void ReleaseCaptureSafe()
    {
        if (_capturedPointer != null)
        {
            try { _capturedPointer.Capture(null); } catch { }
            _capturedPointer = null;
        }
    }

    private Bitmap? TryGetExternalImageBitmap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (_externalImageThumbCache.TryGetValue(path, out var cached))
            return cached;
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            var bmp = Bitmap.DecodeToHeight(fs, (int)Math.Ceiling(FilmstripHeight * 2.0));
            _externalImageThumbCache[path] = bmp;
            return bmp;
        }
        catch
        {
            _externalImageThumbCache[path] = null;
            return null;
        }
    }

    private void ClearExternalImageCache()
    {
        foreach (var kv in _externalImageThumbCache)
            kv.Value?.Dispose();
        _externalImageThumbCache.Clear();
    }

    private static double SampleSpectrumPeak(IReadOnlyList<float> peaks, double u0, double u1)
    {
        int n = peaks.Count;
        if (n <= 0) return 0.0;
        if (n == 1) return Math.Clamp(peaks[0], 0.0f, 1.0f);

        double f0 = Math.Clamp(u0, 0.0, 1.0) * (n - 1);
        double f1 = Math.Clamp(u1, 0.0, 1.0) * (n - 1);
        int i0 = (int)Math.Floor(f0);
        int i1 = (int)Math.Floor(f1);
        if (i1 > i0)
        {
            float maxVal = 0f;
            int end = Math.Min(n - 1, i1);
            for (int i = Math.Max(0, i0); i <= end; i++)
                if (peaks[i] > maxVal) maxVal = peaks[i];
            return Math.Clamp(maxVal, 0.0f, 1.0f);
        }

        double fm = (f0 + f1) * 0.5;
        int lo = Math.Clamp((int)Math.Floor(fm), 0, n - 1);
        int hi = Math.Min(n - 1, lo + 1);
        double t = fm - lo;
        return Math.Clamp(peaks[lo] * (1.0 - t) + peaks[hi] * t, 0.0, 1.0);
    }

    private static Rect ComputeAspectFillSourceRect(Bitmap bmp, double destW, double destH)
    {
        double sw = bmp.PixelSize.Width;
        double sh = bmp.PixelSize.Height;
        if (sw <= 0 || sh <= 0 || destW <= 0 || destH <= 0)
            return new Rect(0, 0, sw, sh);

        double srcAspect = sw / sh;
        double dstAspect = destW / destH;
        if (srcAspect > dstAspect)
        {
            double cropW = sh * dstAspect;
            return new Rect((sw - cropW) * 0.5, 0, cropW, sh);
        }
        double cropH = sw / dstAspect;
        return new Rect(0, (sh - cropH) * 0.5, sw, cropH);
    }

    private FormattedText GetOrCreateRulerText(string text, bool isDark, IBrush brush)
    {
        var key = (text, isDark);
        if (!_rulerTextCache.TryGetValue(key, out var ft))
        {
            ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiTypeface, 10.0, brush);
            if (_rulerTextCache.Count > 256) _rulerTextCache.Clear();
            _rulerTextCache[key] = ft;
        }
        return ft;
    }

    private FormattedText GetOrCreateBadgeText(string text, bool isDark, IBrush brush)
    {
        var key = (text, isDark);
        if (!_badgeTextCache.TryGetValue(key, out var ft))
        {
            ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiSemiBoldTypeface, 9.5, brush);
            if (_badgeTextCache.Count > 256) _badgeTextCache.Clear();
            _badgeTextCache[key] = ft;
        }
        return ft;
    }

    private static StreamGeometry CreateUnitPlayheadCapGeometry()
    {
        var g = new StreamGeometry();
        using var c = g.Open();
        c.BeginFigure(new Point(-5.5, 1.0), true);
        c.LineTo(new Point(5.5, 1.0));
        c.LineTo(new Point(5.5, 7.0));
        c.LineTo(new Point(0.0, 12.5));
        c.LineTo(new Point(-5.5, 7.0));
        c.EndFigure(true);
        return g;
    }

    private static StreamGeometry CreateUnitFivePointStarGeometry()
    {
        var g = new StreamGeometry();
        using var c = g.Open();
        const double innerR = 0.44;
        for (int i = 0; i < 10; i++)
        {
            double angle = -Math.PI * 0.5 + i * Math.PI / 5.0;
            double r = (i & 1) == 0 ? 1.0 : innerR;
            var pt = new Point(Math.Cos(angle) * r, Math.Sin(angle) * r);
            if (i == 0) c.BeginFigure(pt, true);
            else c.LineTo(pt);
        }
        c.EndFigure(true);
        return g;
    }

    private static Palette CreatePalette(bool isDark)
    {
        if (isDark)
        {
            var accent = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            return new Palette(
                TrackBg: new SolidColorBrush(Color.FromRgb(22, 24, 29)),
                RulerBg: new SolidColorBrush(Color.FromRgb(28, 31, 38)),
                RulerBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)), 1.0),
                RulerMajorTickPen: new Pen(new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)), 1.0),
                RulerMinorTickPen: new Pen(new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)), 1.0),
                RulerTextBrush: new SolidColorBrush(Color.FromArgb(190, 226, 232, 240)),
                PlaceholderEven: new SolidColorBrush(Color.FromRgb(38, 42, 50)),
                PlaceholderOdd: new SolidColorBrush(Color.FromRgb(33, 37, 44)),
                ClipIdleBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)), 1.0),
                ClipHoverBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(145, 255, 255, 255)), 1.25),
                ClipSelectedBorderPen: new Pen(accent, 2.0),
                LinkedAudioBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(150, 56, 189, 248)), 1.25),
                ClipHandleBrush: new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                ClipHandleGripPen: new Pen(new SolidColorBrush(Color.FromRgb(30, 41, 59)), 1.0),
                StaticClipBadgeBg: new SolidColorBrush(Color.FromArgb(195, 15, 23, 42)),
                StaticClipBadgeFg: Brushes.White,
                ReorderGhostFill: new SolidColorBrush(Color.FromArgb(90, 56, 189, 248)),
                ReorderInsertPen: new Pen(accent, 2.5),
                CurrentPinFill: new SolidColorBrush(Color.FromRgb(245, 158, 11)),
                PinStrokePen: new Pen(new SolidColorBrush(Color.FromRgb(24, 24, 27)), 1.2),
                StarFill: Brushes.White,
                AudioTrackBg: new SolidColorBrush(Color.FromRgb(27, 35, 44)),
                AudioMutedBg: new SolidColorBrush(Color.FromRgb(34, 36, 42)),
                AudioGridLinePen: new Pen(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)), 1.0),
                AudioEmptyTextBrush: new SolidColorBrush(Color.FromArgb(140, 203, 213, 225)),
                WaveformActive: new SolidColorBrush(Color.FromRgb(45, 212, 191)),
                WaveformPeakCap: new SolidColorBrush(Color.FromRgb(153, 246, 228)),
                WaveformClipAccent: new SolidColorBrush(Color.FromRgb(251, 146, 60)),
                WaveformDimmed: new SolidColorBrush(Color.FromArgb(75, 148, 163, 184)),
                WaveformBaselinePen: new Pen(new SolidColorBrush(Color.FromArgb(55, 148, 163, 184)), 1.0),
                HoverGhostPen: new Pen(new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)), 1.0),
                SnapGuidePen: new Pen(new SolidColorBrush(Color.FromArgb(220, 250, 204, 21)), 1.25),
                PlayheadSpanTint: new SolidColorBrush(Color.FromArgb(46, 56, 189, 248)),
                PlayheadSpanBarBrush: new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                PlayheadFill: new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                PlayheadLinePen: new Pen(new SolidColorBrush(Color.FromRgb(248, 250, 252)), 1.5),
                PlayheadHaloPen: new Pen(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), 3.5),
                PlayheadCapStrokePen: new Pen(new SolidColorBrush(Color.FromRgb(15, 23, 42)), 1.0));
        }

        var lightAccent = new SolidColorBrush(Color.FromRgb(2, 132, 199));
        return new Palette(
            TrackBg: new SolidColorBrush(Color.FromRgb(243, 245, 248)),
            RulerBg: new SolidColorBrush(Color.FromRgb(249, 250, 252)),
            RulerBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(28, 15, 23, 42)), 1.0),
            RulerMajorTickPen: new Pen(new SolidColorBrush(Color.FromArgb(110, 15, 23, 42)), 1.0),
            RulerMinorTickPen: new Pen(new SolidColorBrush(Color.FromArgb(48, 15, 23, 42)), 1.0),
            RulerTextBrush: new SolidColorBrush(Color.FromRgb(71, 85, 105)),
            PlaceholderEven: new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            PlaceholderOdd: new SolidColorBrush(Color.FromRgb(217, 224, 233)),
            ClipIdleBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(48, 15, 23, 42)), 1.0),
            ClipHoverBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(130, 15, 23, 42)), 1.25),
            ClipSelectedBorderPen: new Pen(lightAccent, 2.0),
            LinkedAudioBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(145, 2, 132, 199)), 1.25),
            ClipHandleBrush: Brushes.White,
            ClipHandleGripPen: new Pen(new SolidColorBrush(Color.FromRgb(51, 65, 85)), 1.0),
            StaticClipBadgeBg: new SolidColorBrush(Color.FromArgb(195, 15, 23, 42)),
            StaticClipBadgeFg: Brushes.White,
            ReorderGhostFill: new SolidColorBrush(Color.FromArgb(75, 2, 132, 199)),
            ReorderInsertPen: new Pen(lightAccent, 2.5),
            CurrentPinFill: new SolidColorBrush(Color.FromRgb(217, 119, 6)),
            PinStrokePen: new Pen(Brushes.White, 1.2),
            StarFill: Brushes.White,
            AudioTrackBg: new SolidColorBrush(Color.FromRgb(233, 242, 247)),
            AudioMutedBg: new SolidColorBrush(Color.FromRgb(234, 237, 241)),
            AudioGridLinePen: new Pen(new SolidColorBrush(Color.FromArgb(24, 15, 23, 42)), 1.0),
            AudioEmptyTextBrush: new SolidColorBrush(Color.FromRgb(100, 116, 139)),
            WaveformActive: new SolidColorBrush(Color.FromRgb(13, 148, 136)),
            WaveformPeakCap: new SolidColorBrush(Color.FromRgb(45, 212, 191)),
            WaveformClipAccent: new SolidColorBrush(Color.FromRgb(234, 88, 12)),
            WaveformDimmed: new SolidColorBrush(Color.FromArgb(80, 100, 116, 139)),
            WaveformBaselinePen: new Pen(new SolidColorBrush(Color.FromArgb(55, 100, 116, 139)), 1.0),
            HoverGhostPen: new Pen(new SolidColorBrush(Color.FromArgb(70, 15, 23, 42)), 1.0),
            SnapGuidePen: new Pen(new SolidColorBrush(Color.FromRgb(217, 119, 6)), 1.25),
            PlayheadSpanTint: new SolidColorBrush(Color.FromArgb(42, 2, 132, 199)),
            PlayheadSpanBarBrush: new SolidColorBrush(Color.FromRgb(2, 132, 199)),
            PlayheadFill: new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            PlayheadLinePen: new Pen(new SolidColorBrush(Color.FromRgb(15, 23, 42)), 1.5),
            PlayheadHaloPen: new Pen(new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)), 3.5),
            PlayheadCapStrokePen: new Pen(Brushes.White, 1.0));
    }
}
