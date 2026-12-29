using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using FluentIcons.Common;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using LivePhotoBox.ViewModels.Editor;

namespace LivePhotoBox.Controls.Editor;

/// <summary>
/// 舞台拖放覆盖层解析出的明确落点动作。
/// </summary>
public enum StageDropAction
{
    None,
    Open,
    ReplaceCover,
    ReplaceMotion,
    InsertAtPlayhead
}

/// <summary>
/// 编辑页暗房双层预览舞台控件：
/// 承载旋转/镜像舞台、正立加载指示器、右上角 HUD、原图对比（含旋转缩放复位恢复）、
/// 比例映射悬停放大镜、40px 播控栏以及显式可视化拖放目标卡片。
/// </summary>
public partial class EditStageCanvas : UserControl
{
    private const int MaxLoupeFallbackCacheEntries = 8;

    private readonly StagePlaybackCoordinator _playbackCoordinator;
    private readonly TranslateTransform _hoverLoupeTranslate = new(12.0, 0.0);
    private readonly Dictionary<string, Bitmap?> _loupeFallbackCache = new(StringComparer.OrdinalIgnoreCase);

    private EditViewModel? _viewModel;
    private bool _isAttachedActive;
    private bool _isDisposed;

    // 画面适配与图片序列画布探测
    private string? _canvasReference;
    private double _imageAspect;

    // 旋转/翻转状态下的对比原图缩放平移快照
    private (double Scale, double PanX, double PanY)? _compareSavedZoomPan;

    // 悬停缩略图放大镜状态与外部共享缩略图查询委托
    private Func<string, Bitmap?>? _externalThumbLookup;
    private TimelineHoverLoupeInfo? _activeHoverLoupe;
    private double _activeHoverTimelineWidth;
    private TimelineFrameCacheService.FilmstripBitmapLease? _hoverLoupeLease;
    private int _loupeFallbackGen;

    public EditStageCanvas()
    {
        InitializeComponent();

        HoverLoupeCard.RenderTransform = _hoverLoupeTranslate;

        _playbackCoordinator = new StagePlaybackCoordinator(
            photoViewer: StagePhotoViewer,
            videoHostContainer: VideoHostContainer,
            isVisualAttached: () => VisualRoot != null,
            onBeforePlaybackStart: HideHoverLoupeForPlayback,
            onStaticPreviewPreparing: ApplyImageCanvas);
        _playbackCoordinator.PlaybackVisualSyncRequested += OnCoordinatorPlaybackVisualSyncRequested;

        // 在 Button 消费输入前捕获长按：左键按住或聚焦后按住 Enter 对比原图
        CompareOriginalButton.AddHandler(PointerPressedEvent, OnComparePressed, RoutingStrategies.Tunnel);
        CompareOriginalButton.AddHandler(PointerReleasedEvent, OnCompareReleased, RoutingStrategies.Tunnel);
        CompareOriginalButton.PointerCaptureLost += (_, _) => EndCompareOriginal();
        CompareOriginalButton.AddHandler(KeyDownEvent, OnCompareKey, RoutingStrategies.Tunnel);
        CompareOriginalButton.AddHandler(KeyUpEvent, OnCompareKey, RoutingStrategies.Tunnel);
        CompareOriginalButton.LostFocus += (_, _) => EndCompareOriginal();

        StageTransformHost.SizeChanged += (_, _) => ApplyImageCanvas();
        StageTransportBar.SizeChanged += (_, _) => UpdateStageReadoutLayout();
    }

    public EditViewModel? ViewModel => _viewModel;
    public StagePlaybackCoordinator PlaybackCoordinator => _playbackCoordinator;
    public Control StageDropTarget => StageCardBorder;
    public bool IsVideoMonitorActive => _playbackCoordinator.IsVideoMonitorActive;

    /// <summary>
    /// 转发自 <see cref="StagePlaybackCoordinator"/> 的播放头实时同步信号；
    /// 传入 <see cref="TimeSpan"/> 更新播放视觉，传入 <c>null</c> 清除临时播放视觉。
    /// </summary>
    public event Action<TimeSpan?>? PlaybackVisualSyncRequested;

    /// <summary>
    /// 用户完成舞台拖放并命中某个可视化目标卡片后触发（供 Wave 5 <c>EditorDropCoordinator</c> 统一调度）。
    /// </summary>
    public event Action<StageDropAction, IReadOnlyList<string>>? StageDropCommitted;

    // ══════════════════════════════════════════════════════════════
    //  ViewModel 绑定与页面生命周期 API
    // ══════════════════════════════════════════════════════════════

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is EditViewModel vm && !ReferenceEquals(_viewModel, vm))
            AttachViewModel(vm);
    }

    public void AttachViewModel(EditViewModel? vm)
    {
        if (ReferenceEquals(_viewModel, vm))
            return;

        if (_viewModel != null)
        {
            EndCompareOriginal();
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Cover.PropertyChanged -= OnCoverPropertyChanged;
            _viewModel.Timeline.PropertyChanged -= OnTimelinePropertyChanged;
            _viewModel.Timing.PropertyChanged -= OnTimingPropertyChanged;
            _viewModel.Timeline.FrameCache.FilmstripUpdated -= OnFilmstripUpdatedForLoupe;
        }

        _viewModel = vm;
        if (!ReferenceEquals(DataContext, vm))
            DataContext = vm;

        _canvasReference = null;
        _imageAspect = 0;
        _compareSavedZoomPan = null;
        ClearStageDropOverlay();
        ClearHoverLoupeState(disposeFallbackCache: true);

        _playbackCoordinator.AttachViewModel(vm);

        if (_viewModel != null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.Cover.PropertyChanged += OnCoverPropertyChanged;
            _viewModel.Timeline.PropertyChanged += OnTimelinePropertyChanged;
            _viewModel.Timing.PropertyChanged += OnTimingPropertyChanged;
            _viewModel.Timeline.FrameCache.FilmstripUpdated += OnFilmstripUpdatedForLoupe;
        }

        UpdateStageTransportIcons();
        UpdateStageChromeLayout();
        UpdateStageReadoutLayout();
        ApplyImageCanvas();
    }

    public void OnPageAttached()
    {
        if (_isDisposed || _isAttachedActive)
            return;

        _isAttachedActive = true;
        UpdateStageTransportIcons();
        UpdateStageChromeLayout();
        UpdateStageReadoutLayout();
        ApplyImageCanvas();
        _playbackCoordinator.OnAttachedToVisualTree();
    }

    public void OnPageDetached()
    {
        if (!_isAttachedActive && !StageDropZoneOverlay.IsVisible && !_activeHoverLoupe.HasValue)
            return;

        _isAttachedActive = false;
        EndCompareOriginal();
        ClearStageDropOverlay();
        ClearHoverLoupeState(disposeFallbackCache: true);
        _playbackCoordinator.OnDetachedFromVisualTree();
    }

    public void CleanupResources()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        _isAttachedActive = false;

        EndCompareOriginal();
        ClearStageDropOverlay();
        ClearHoverLoupeState(disposeFallbackCache: true);
        _externalThumbLookup = null;

        if (_viewModel != null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Cover.PropertyChanged -= OnCoverPropertyChanged;
            _viewModel.Timeline.PropertyChanged -= OnTimelinePropertyChanged;
            _viewModel.Timing.PropertyChanged -= OnTimingPropertyChanged;
            _viewModel.Timeline.FrameCache.FilmstripUpdated -= OnFilmstripUpdatedForLoupe;
            _viewModel = null;
        }

        _playbackCoordinator.PlaybackVisualSyncRequested -= OnCoordinatorPlaybackVisualSyncRequested;
        _playbackCoordinator.CleanupResources();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_isAttachedActive)
            OnPageAttached();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_isAttachedActive)
            OnPageDetached();
        base.OnDetachedFromVisualTree(e);
    }

    // ══════════════════════════════════════════════════════════════
    //  播放 / 缩放 / 对比原图公共 API（供 Wave 5 EditShortcutRouter 调用）
    // ══════════════════════════════════════════════════════════════

    public void TogglePlayPause() => _playbackCoordinator.TogglePlayPause();
    public void PauseIfPlaying() => _playbackCoordinator.PauseIfPlaying();
    public void ZoomIn() => _playbackCoordinator.ZoomIn();
    public void ZoomOut() => _playbackCoordinator.ZoomOut();
    public void ResetZoom() => _playbackCoordinator.ResetZoom();

    public void BeginCompareOriginal()
    {
        var vm = _viewModel;
        if (vm == null || !vm.Cover.CanCompareOriginalCover || vm.Cover.IsComparingOriginalCover)
            return;

        PauseIfPlaying();

        // 若当前画布处于旋转或水平镜像态，先快照缩放/平移并让原图以干净 Fit 呈现，防止坐标轴翻转导致跳角
        bool hasTransform = Math.Abs(vm.CanvasRotationAngle) > 0.01 || vm.CanvasScaleX < 0.0;
        if (hasTransform)
        {
            _compareSavedZoomPan = _playbackCoordinator.CaptureZoomPanState();
            _playbackCoordinator.ArmCompareOriginalCleanFit();
        }
        else
        {
            _compareSavedZoomPan = null;
            _playbackCoordinator.ClearCompareTransformOverrides();
        }

        vm.Cover.BeginCompareOriginalCover();
        if (hasTransform)
            StagePhotoViewer.ResetToFit();
    }

    public void EndCompareOriginal()
    {
        var saved = _compareSavedZoomPan;
        _compareSavedZoomPan = null;

        var vm = _viewModel;
        if (vm == null || !vm.Cover.IsComparingOriginalCover)
        {
            _playbackCoordinator.ClearCompareTransformOverrides();
            return;
        }

        if (saved is { } zp && zp.Scale > 1.005)
            _playbackCoordinator.ArmPostPreviewZoomPanRestore(zp.Scale, zp.PanX, zp.PanY);
        else
            _playbackCoordinator.ClearCompareTransformOverrides();

        vm.Cover.EndCompareOriginalCover();
    }

    // ══════════════════════════════════════════════════════════════
    //  悬停放大镜与共享外部缩略图查询
    // ══════════════════════════════════════════════════════════════

    /// <summary>
    /// 注入共享外部缩略图查询（例如 Wave 5 接入 <c>TimelineThumbnailStore</c>），避免重复解码缓存。
    /// </summary>
    public void AttachExternalThumbLookup(Func<string, Bitmap?>? lookup)
    {
        _externalThumbLookup = lookup;
        if (_activeHoverLoupe.HasValue)
            RefreshHoverLoupeVisual();
    }

    /// <summary>
    /// 更新时间轴悬停缩略图放大镜；当 <paramref name="timelineViewportWidth"/> 大于 0 时，
    /// 按比例映射到舞台宽度内，确保悬停时间轴右侧区域时放大镜与舞台位置自然对齐。
    /// </summary>
    public void UpdateHoverLoupe(TimelineHoverLoupeInfo? info, double timelineViewportWidth = 0)
    {
        _activeHoverLoupe = info;
        _activeHoverTimelineWidth = timelineViewportWidth;
        RefreshHoverLoupeVisual();
    }

    private void HideHoverLoupeForPlayback()
    {
        _activeHoverLoupe = null;
        ClearHoverLoupeImage();
    }

    private void OnFilmstripUpdatedForLoupe()
    {
        if (_activeHoverLoupe.HasValue)
            UiDispatcher.Instance.Post(RefreshHoverLoupeVisual);
    }

    private void ClearHoverLoupeImage()
    {
        HoverLoupeCard.IsVisible = false;
        HoverLoupeImage.Source = null;
        _hoverLoupeLease?.Dispose();
        _hoverLoupeLease = null;
    }

    private void ClearHoverLoupeState(bool disposeFallbackCache)
    {
        _activeHoverLoupe = null;
        _activeHoverTimelineWidth = 0;
        ClearHoverLoupeImage();
        if (disposeFallbackCache)
            DisposeLoupeFallbackCache();
    }

    private void DisposeLoupeFallbackCache()
    {
        _loupeFallbackGen++;
        if (HoverLoupeImage.Source is Bitmap currentSrc &&
            _loupeFallbackCache.Values.Any(v => ReferenceEquals(v, currentSrc)))
        {
            HoverLoupeImage.Source = null;
        }
        foreach (var kv in _loupeFallbackCache)
            kv.Value?.Dispose();
        _loupeFallbackCache.Clear();
    }

    private void RefreshHoverLoupeVisual()
    {
        var vm = _viewModel;
        if (_isDisposed || vm == null || _activeHoverLoupe is not { } info ||
            vm.Timeline.IsTimelinePlaying || !vm.Timeline.HasTimelineFrames)
        {
            ClearHoverLoupeImage();
            return;
        }

        Bitmap? overrideBmp = null;
        if (!string.IsNullOrWhiteSpace(info.OverrideImagePath))
        {
            string key = info.OverrideImagePath;
            overrideBmp = _externalThumbLookup?.Invoke(key);
            if (overrideBmp == null && !_loupeFallbackCache.TryGetValue(key, out overrideBmp))
            {
                _loupeFallbackCache[key] = null;
                int expectedGen = _loupeFallbackGen;
                string capturedPath = key;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var decoded = await MediaImageDecoder.DecodeAsync(capturedPath, 180, default).ConfigureAwait(false);
                        if (decoded != null)
                        {
                            UiDispatcher.Instance.Post(() =>
                            {
                                if (_isDisposed || expectedGen != _loupeFallbackGen)
                                {
                                    decoded.Bitmap.Dispose();
                                    return;
                                }
                                if (_loupeFallbackCache.Count >= MaxLoupeFallbackCacheEntries)
                                {
                                    if (HoverLoupeImage.Source is Bitmap currentSrc &&
                                        _loupeFallbackCache.Values.Any(v => ReferenceEquals(v, currentSrc)))
                                    {
                                        HoverLoupeImage.Source = null;
                                    }
                                    foreach (var kv in _loupeFallbackCache)
                                        kv.Value?.Dispose();
                                    _loupeFallbackCache.Clear();
                                }
                                if (_loupeFallbackCache.TryGetValue(capturedPath, out var prev))
                                {
                                    if (ReferenceEquals(HoverLoupeImage.Source, prev))
                                        HoverLoupeImage.Source = null;
                                    prev?.Dispose();
                                }
                                _loupeFallbackCache[capturedPath] = decoded.Bitmap;
                                if (_activeHoverLoupe.HasValue)
                                    RefreshHoverLoupeVisual();
                            });
                        }
                    }
                    catch { }
                });
            }
        }

        if (overrideBmp != null)
        {
            var previous = _hoverLoupeLease;
            _hoverLoupeLease = null;
            HoverLoupeImage.Source = overrideBmp;
            previous?.Dispose();
        }
        else
        {
            var lease = vm.Timeline.FrameCache.TryAcquireFilmstripBitmapOrNearest(
                info.FrameIndex,
                out bool isExactHit,
                maxFallbackDistance: 6);
            if (lease == null)
            {
                vm.Timeline.FrameCache.RequestFilmstripIndices([info.FrameIndex]);
                ClearHoverLoupeImage();
                return;
            }

            if (!isExactHit)
                vm.Timeline.FrameCache.RequestFilmstripIndices([info.FrameIndex]);

            var previous = _hoverLoupeLease;
            _hoverLoupeLease = lease;
            HoverLoupeImage.Source = lease.Bitmap;
            previous?.Dispose();
        }

        HoverLoupeCaptionText.Text = info.Caption;
        if (!string.IsNullOrWhiteSpace(info.BadgeText))
        {
            HoverLoupeBadgeText.Text = info.BadgeText;
            HoverLoupeBadgeBorder.IsVisible = true;
        }
        else
        {
            HoverLoupeBadgeBorder.IsVisible = false;
        }

        double stageW = StageCardBorder.Bounds.Width > 160.0 ? StageCardBorder.Bounds.Width : 480.0;
        double anchorX = _activeHoverTimelineWidth > 1.0
            ? Math.Clamp(info.ViewportX / _activeHoverTimelineWidth, 0.0, 1.0) * stageW
            : info.ViewportX;
        _hoverLoupeTranslate.X = Math.Clamp(anchorX - 68.0, 10.0, Math.Max(10.0, stageW - 146.0));
        HoverLoupeCard.IsVisible = true;
    }

    // ══════════════════════════════════════════════════════════════
    //  可视化舞台拖放目标卡片（由 Wave 5 EditorDropCoordinator 调度）
    // ══════════════════════════════════════════════════════════════

    public StageDropAction BeginStageDrag(IReadOnlyList<string> paths, Point stagePos) =>
        EvaluateAndRenderStageDrag(paths, stagePos);

    public StageDropAction UpdateStageDrag(IReadOnlyList<string> paths, Point stagePos) =>
        EvaluateAndRenderStageDrag(paths, stagePos);

    public (StageDropAction Action, bool Handled) CompleteStageDrag(IReadOnlyList<string> paths, Point stagePos)
    {
        StageDropAction action = EvaluateAndRenderStageDrag(paths, stagePos);
        ClearStageDropOverlay();

        if (action == StageDropAction.None || paths == null || paths.Count == 0)
            return (StageDropAction.None, false);

        PauseIfPlaying();
        StageDropCommitted?.Invoke(action, paths);
        return (action, true);
    }

    public void ClearStageDropOverlay()
    {
        StageDropZoneOverlay.IsVisible = false;
        DropZoneCardsPanel.IsVisible = false;
        DropZoneStatusPill.IsVisible = false;
        DropCardCover.IsVisible = false;
        DropCardMotion.IsVisible = false;
        DropCardInsert.IsVisible = false;
        DropCardOpen.IsVisible = false;
        UpdateDropCardHighlight(StageDropAction.None);
    }

    private StageDropAction EvaluateAndRenderStageDrag(IReadOnlyList<string>? paths, Point stagePos)
    {
        var vm = _viewModel;
        bool isBusy = vm == null || vm.Output.IsExportInProgress || vm.IsOpeningMedia;
        if (isBusy)
        {
            ShowDropStatusPill(ResourceService.GetString("EditPage_DropZone_Busy"));
            return StageDropAction.None;
        }

        if (paths == null || paths.Count == 0 || !paths.All(IsSupportedDropPath))
        {
            ShowDropStatusPill(ResourceService.GetString("EditPage_DropZone_Unsupported"));
            return StageDropAction.None;
        }

        bool allImages = paths.All(f => EditViewModel.IsSupportedImageExtension(Path.GetExtension(f)));
        bool singleVideo = paths.Count == 1 && EditViewModel.IsSupportedVideoExtension(Path.GetExtension(paths[0]));
        bool canCover = allImages && paths.Count == 1;
        bool canMotion = singleVideo || (allImages && paths.Count > 1);
        bool canInsert = vm!.HasEffectiveMotionVideo && (singleVideo || allImages);

        DropZoneStatusPill.IsVisible = false;
        DropZoneCardsPanel.IsVisible = true;
        StageDropZoneOverlay.IsVisible = true;

        var visibleCards = new List<(StageDropAction Action, Border Card)>(4);

        if (!vm.HasDocument)
        {
            DropCardCover.IsVisible = false;
            DropCardMotion.IsVisible = false;
            DropCardInsert.IsVisible = false;

            if (allImages && paths.Count > 1)
            {
                DropCardOpenIcon.Symbol = Symbol.ImageMultiple;
                DropCardOpenTitle.Text = ResourceService.Format("EditPage_DropZone_CreateFromImagesFmt", paths.Count);
            }
            else
            {
                DropCardOpenIcon.Symbol = Symbol.FolderOpen;
                DropCardOpenTitle.Text = ResourceService.GetString("EditPage_DropZone_OpenTitle");
            }
            DropCardOpenSubtitle.Text = ResourceService.GetString("EditPage_DropZone_OpenSubtitle");
            DropCardOpen.IsVisible = true;
            visibleCards.Add((StageDropAction.Open, DropCardOpen));
        }
        else
        {
            DropCardCover.IsVisible = canCover;
            if (canCover)
                visibleCards.Add((StageDropAction.ReplaceCover, DropCardCover));

            DropCardMotion.IsVisible = canMotion;
            if (canMotion)
                visibleCards.Add((StageDropAction.ReplaceMotion, DropCardMotion));

            DropCardInsert.IsVisible = canInsert;
            if (canInsert)
                visibleCards.Add((StageDropAction.InsertAtPlayhead, DropCardInsert));

            DropCardOpenIcon.Symbol = Symbol.FolderOpen;
            DropCardOpenTitle.Text = ResourceService.GetString("EditPage_DropZone_OpenTitle");
            DropCardOpenSubtitle.Text = ResourceService.GetString("EditPage_DropZone_OpenSubtitle");
            DropCardOpen.IsVisible = true;
            visibleCards.Add((StageDropAction.Open, DropCardOpen));
        }

        StageDropAction activeAction = ResolveHoveredDropAction(visibleCards, stagePos);
        UpdateDropCardHighlight(activeAction);
        return activeAction;
    }

    private void ShowDropStatusPill(string message)
    {
        DropZoneCardsPanel.IsVisible = false;
        DropCardCover.IsVisible = false;
        DropCardMotion.IsVisible = false;
        DropCardInsert.IsVisible = false;
        DropCardOpen.IsVisible = false;
        UpdateDropCardHighlight(StageDropAction.None);

        DropZoneStatusText.Text = message;
        DropZoneStatusPill.IsVisible = true;
        StageDropZoneOverlay.IsVisible = true;
    }

    private StageDropAction ResolveHoveredDropAction(
        List<(StageDropAction Action, Border Card)> visibleCards,
        Point stagePos)
    {
        if (visibleCards.Count == 0)
            return StageDropAction.None;
        if (visibleCards.Count == 1)
            return visibleCards[0].Action;

        bool anyLaidOut = false;
        StageDropAction nearestAction = visibleCards[0].Action;
        double nearestDistance = double.PositiveInfinity;

        foreach (var (action, card) in visibleCards)
        {
            if (card.Bounds.Width <= 0.5 || card.Bounds.Height <= 0.5)
                continue;
            Point? origin = card.TranslatePoint(default, StageCardBorder);
            if (!origin.HasValue)
                continue;

            anyLaidOut = true;
            var rect = new Rect(origin.Value, card.Bounds.Size);
            if (rect.Contains(stagePos))
                return action;

            double centerY = rect.Y + rect.Height * 0.5;
            double distY = Math.Abs(stagePos.Y - centerY);
            if (distY < nearestDistance)
            {
                nearestDistance = distY;
                nearestAction = action;
            }
        }

        if (anyLaidOut)
            return nearestAction;

        // 首帧尚未完成卡片测量布局时，按可见卡片数量均匀分桶，后续 DragOver 立即命中真实卡片边界
        double height = Math.Max(1.0, StageCardBorder.Bounds.Height);
        int bucket = Math.Clamp((int)(Math.Clamp(stagePos.Y / height, 0.0, 0.9999) * visibleCards.Count), 0, visibleCards.Count - 1);
        return visibleCards[bucket].Action;
    }

    private void UpdateDropCardHighlight(StageDropAction activeAction)
    {
        DropCardCover.Classes.Set("drop-active", activeAction == StageDropAction.ReplaceCover);
        DropCardMotion.Classes.Set("drop-active", activeAction == StageDropAction.ReplaceMotion);
        DropCardInsert.Classes.Set("drop-active", activeAction == StageDropAction.InsertAtPlayhead);
        DropCardOpen.Classes.Set("drop-active", activeAction == StageDropAction.Open);
    }

    private static bool IsSupportedDropPath(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        (Directory.Exists(path) || EditViewModel.IsSupportedMediaExtension(Path.GetExtension(path)));

    // ══════════════════════════════════════════════════════════════
    //  混编时间轴画布适配（支持纯图片组 + 混编静帧 + 90°/270° 旋转）
    // ══════════════════════════════════════════════════════════════

    private void ApplyImageCanvas()
    {
        var vm = _viewModel;
        if (vm == null)
            return;

        bool showingStaticTimelineFrame =
            vm.Timing.ShowCanvasFitModeOption &&
            !vm.Cover.ShowingCover &&
            !vm.Cover.IsComparingOriginalCover &&
            !string.IsNullOrWhiteSpace(_playbackCoordinator.LastDisplayedStaticPreviewPath);

        double targetAspect = 0.0;
        if (showingStaticTimelineFrame)
        {
            var clips = vm.Timeline.EffectiveVideoClips;
            bool isPureImageSequence =
                clips.Count > 0 &&
                clips.All(c => c.Kind == TimelineClipKind.ExternalImage);

            if (isPureImageSequence)
            {
                string? reference = clips[0].DisplayImagePath;
                if (!string.Equals(reference, _canvasReference, StringComparison.OrdinalIgnoreCase))
                {
                    _canvasReference = reference;
                    _imageAspect = 0.0;
                    if (!string.IsNullOrWhiteSpace(reference))
                        _ = ProbeCanvasAsync(reference);
                }
                targetAspect = _imageAspect;
            }
            else
            {
                _canvasReference = null;
                _imageAspect = 0.0;
                targetAspect = vm.Timeline.EffectiveVideoAspectRatio;
            }
        }
        else
        {
            _canvasReference = null;
            _imageAspect = 0.0;
        }

        // 基于旋转外层 StageTransformHost 的稳定视口尺寸计算，并在 90°/270° 时对调可用宽高，避免布局振荡
        Size hostSize = StageTransformHost.Bounds.Size;
        if (hostSize.Width <= 0 || hostSize.Height <= 0)
            hostSize = StageMediaViewport.Bounds.Size;

        int normAngle = ((int)Math.Round(vm.CanvasRotationAngle) % 360 + 360) % 360;
        bool quarterTurn = normAngle is 90 or 270;
        double availW = quarterTurn ? hostSize.Height : hostSize.Width;
        double availH = quarterTurn ? hostSize.Width : hostSize.Height;

        bool active = showingStaticTimelineFrame && targetAspect > 0.0 && availW > 0.0 && availH > 0.0;
        StagePhotoViewer.Width = active ? Math.Min(availW, availH * targetAspect) : double.NaN;
        StagePhotoViewer.Height = active ? Math.Min(availH, availW / targetAspect) : double.NaN;
        StagePhotoViewer.Background = active ? Brushes.Black : Brushes.Transparent;
        StagePhotoViewer.SetCanvasCrop(active && vm.Timing.SelectedCanvasFitModeIndex == 1);
    }

    private async Task ProbeCanvasAsync(string path)
    {
        var (width, height) = await Task.Run(() => MediaImageDecoder.TryProbeImageDimensions(path));
        if (_isDisposed || !string.Equals(path, _canvasReference, StringComparison.OrdinalIgnoreCase) || width == 0 || height == 0)
            return;
        _imageAspect = (double)width / height;
        ApplyImageCanvas();
    }

    // ══════════════════════════════════════════════════════════════
    //  ViewModel 属性联动与播控栏/舞台外观同步
    // ══════════════════════════════════════════════════════════════

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var vm = _viewModel;
        if (vm == null)
            return;

        if (e.PropertyName is nameof(EditViewModel.CanvasRotationAngle) or
            nameof(EditViewModel.CurrentDocument) or
            nameof(EditViewModel.CurrentDraft) or
            nameof(EditViewModel.VideoResolutionAndCodecDetail))
        {
            if (e.PropertyName == nameof(EditViewModel.CurrentDocument))
            {
                _compareSavedZoomPan = null;
                ClearStageDropOverlay();
                ClearHoverLoupeState(disposeFallbackCache: true);
            }
            ApplyImageCanvas();
        }

        if (e.PropertyName == nameof(EditViewModel.IsMuted))
            UpdateStageTransportIcons();

        if (e.PropertyName == nameof(EditViewModel.HasEffectiveLivePhoto))
            UpdateStageReadoutLayout();

        if (e.PropertyName is nameof(EditViewModel.CanPlayLivePhoto) or
            nameof(EditViewModel.IsCanvasMaximized))
        {
            UpdateStageChromeLayout();
            UpdateStageTransportIcons();
        }
    }

    private void OnCoverPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EditCoverViewModel.ShowingCover) or
            nameof(EditCoverViewModel.IsComparingOriginalCover))
        {
            ApplyImageCanvas();
        }
    }

    private void OnTimelinePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EditTimelineViewModel.IsTimelinePlaying) or
            nameof(EditTimelineViewModel.IsLoopPlaybackEnabled))
        {
            UpdateStageTransportIcons();
        }

        if (e.PropertyName is nameof(EditTimelineViewModel.HasTimelineFrames) or
            nameof(EditTimelineViewModel.HasLiveDurationAdvisory))
        {
            UpdateStageReadoutLayout();
        }
    }

    private void OnTimingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EditTimingViewModel.SelectedCanvasFitModeIndex) or
            nameof(EditTimingViewModel.ShowCanvasFitModeOption) or
            nameof(EditTimingViewModel.CanSortFrameSequence))
        {
            ApplyImageCanvas();
        }
    }

    private void UpdateStageReadoutLayout()
    {
        var vm = _viewModel;
        double width = StageTransportBar.Bounds.Width;
        bool hasAdvisory = vm?.Timeline.HasLiveDurationAdvisory == true;
        bool hasFrames = vm?.Timeline.HasTimelineFrames == true;
        bool hasSwitcherSlot = hasFrames && vm?.HasEffectiveLivePhoto == true;

        StageTimeSeparator.IsVisible = StageTotalTimecode.IsVisible = width >= (hasAdvisory ? 625 : 545);
        StageFrameReadout.IsVisible = width >= 500 && hasFrames && !hasSwitcherSlot;
        StageCoverLabel.IsVisible = StageFrameLabel.IsVisible = width >= 580;
        StageFrameNumber.IsVisible = width is >= 420 and < 580;
    }

    private void UpdateStageChromeLayout()
    {
        bool isMax = _viewModel?.IsCanvasMaximized == true;

        StageCardBorder.BorderThickness = isMax ? new Thickness(0) : new Thickness(1);
        StageCardBorder.CornerRadius = isMax ? new CornerRadius(0) : new CornerRadius(8);

        StageMaximizeIcon.Symbol = isMax
            ? Symbol.FullScreenMinimize
            : Symbol.FullScreenMaximize;

        StageTransformHost.Margin = new Thickness(0);
        ComparingOriginalBanner.Margin = new Thickness(0, 0, 0, 12);
        HoverLoupeCard.Margin = new Thickness(0, 0, 0, 8);
    }

    private void UpdateStageTransportIcons()
    {
        var vm = _viewModel;
        StageMuteIcon.Symbol = vm?.IsMuted == true
            ? Symbol.SpeakerMute
            : Symbol.Speaker2;
        StagePlayPauseIcon.Symbol = vm?.Timeline.IsTimelinePlaying == true
            ? Symbol.Pause
            : Symbol.Play;
        StageLoopIcon.Symbol = vm?.Timeline.IsLoopPlaybackEnabled != false
            ? Symbol.ArrowRepeatAll
            : Symbol.ArrowRepeatAllOff;
    }

    private void OnCoordinatorPlaybackVisualSyncRequested(TimeSpan? position) =>
        PlaybackVisualSyncRequested?.Invoke(position);

    // ══════════════════════════════════════════════════════════════
    //  按钮与对比原图交互处理器
    // ══════════════════════════════════════════════════════════════

    private void OnComparePressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(CompareOriginalButton).Properties.IsLeftButtonPressed)
            BeginCompareOriginal();
    }

    private void OnCompareReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Left)
            EndCompareOriginal();
    }

    private void OnCompareKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        if (e.RoutedEvent == KeyDownEvent)
            BeginCompareOriginal();
        else
            EndCompareOriginal();
        e.Handled = true;
    }

    private void OnCanvasZoomOutClicked(object? sender, RoutedEventArgs e) => ZoomOut();
    private void OnCanvasZoomInClicked(object? sender, RoutedEventArgs e) => ZoomIn();
    private void OnCanvasZoomResetClicked(object? sender, RoutedEventArgs e) => ResetZoom();

    private void OnStagePrevFrameClicked(object? sender, RoutedEventArgs e)
    {
        PauseIfPlaying();
        _viewModel?.Timeline.StepEffectiveFrame(-1);
    }

    private void OnStageNextFrameClicked(object? sender, RoutedEventArgs e)
    {
        PauseIfPlaying();
        _viewModel?.Timeline.StepEffectiveFrame(1);
    }

    private void OnStagePlayPauseClicked(object? sender, RoutedEventArgs e) => TogglePlayPause();

    private void OnStageLoopToggled(object? sender, RoutedEventArgs e)
    {
        _playbackCoordinator.SyncPlayerLoopAndAudio();
        UpdateStageTransportIcons();
    }

    private async void OnLoadFirstSampleClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            var vm = _viewModel;
            if (vm != null && vm.QuickSamples.Count > 0)
                await vm.OpenFilesAsync([vm.QuickSamples[0].SourcePath]);
        }
        catch (Exception ex)
        {
            LogService.Warn($"Load first sample failed: {ex.Message}", source: LogSource.UI);
        }
    }
}
