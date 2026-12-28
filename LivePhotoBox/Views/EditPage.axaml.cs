using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LivePhotoBox.Controls;
using LivePhotoBox.Controls.Editor;
using LivePhotoBox.Media;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using LivePhotoBox.Models;

namespace LivePhotoBox.Views;

public partial class EditPage : UserControl
{
    public EditViewModel ViewModel { get; }

    private D3D11VideoControl? _videoSurface;
    private NativeD3D11VideoPlayer? _player;
    private bool _videoSurfaceChecked;
    private bool _videoSurfaceSupported;
    private string? _loadedPlayerVideoPath;
    private readonly SemaphoreSlim _playerOpenGate = new(1, 1);
    private string? _lastDisplayedStaticPreviewPath;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _playStartCts;
    private CancellationTokenSource? _warmupCts;
    private long _lastScrubTick;
    private long _lastScrubTargetUs;
    private bool _isSkippingDeletedSegment;
    private TimelineHoverLoupeInfo? _activeHoverLoupe;
    private TimelineFrameCacheService.FilmstripBitmapLease? _hoverLoupeLease;
    private global::Avalonia.Media.Imaging.Bitmap? _ownedFallbackBitmap;
    private int _loupeExternalGen;
    private readonly global::Avalonia.Media.TranslateTransform _hoverLoupeTranslate = new(12.0, 0.0);
    private readonly DualModeSplitterPersistence _splitterPersistence;
    private readonly TextBox[] _captureTimeSegments;
    private bool _syncingRateFields;
    private double _pendingRate;
    private EditDraftState? _rateDraft;

    public EditPage()
    {
        ViewModel = new EditViewModel
        {
            IsInspectorOpen = WindowLayoutMemoryService.ReadSaved(WindowLayoutMemoryService.EditInspectorOpenKey, true)
        };
        DataContext = ViewModel;
        InitializeComponent();
        PlaybackRateButton.SizeChanged += OnPlaybackRateSizeChanged;
        _captureTimeSegments = [CaptureYearBox, CaptureMonthBox, CaptureDayBox,
            CaptureHourBox, CaptureMinuteBox, CaptureSecondBox];
        foreach (TextBox segment in _captureTimeSegments)
        {
            segment.AddHandler(InputElement.TextInputEvent, OnCaptureDigitsInput, RoutingStrategies.Tunnel);
            segment.TextChanged += OnCaptureSegmentChanged;
        }
        HoverLoupeCard.RenderTransform = _hoverLoupeTranslate;

        _splitterPersistence = new DualModeSplitterPersistence(
            grid: WorkspaceContentGrid,
            splitter: InspectorSplitter,
            targetColumnIndex: 2,
            windowRatioKey: WindowLayoutMemoryService.EditRatioWindowKey,
            fullscreenRatioKey: WindowLayoutMemoryService.EditRatioFullscreenKey,
            legacyPixelKey: null,
            defaultWindowRatio: 0.295,
            defaultFullscreenRatio: 0.235,
            minPanelWidth: 260,
            maxWindowPanelWidth: 460,
            maxFullscreenPanelWidth: 840,
            minOppositeStarWidth: 340,
            isPanelVisible: () => ViewModel.IsInspectorOpen);

        if (!ViewModel.IsInspectorOpen && WorkspaceContentGrid.ColumnDefinitions.Count >= 3)
        {
            WorkspaceContentGrid.ColumnDefinitions[2].MinWidth = 0;
            WorkspaceContentGrid.ColumnDefinitions[2].Width = new GridLength(0);
        }

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.CanvasPreviewRequested += OnCanvasPreviewRequested;
        ViewModel.VideoPlaybackSourceInvalidated += OnVideoPlaybackSourceInvalidated;
        ViewModel.StopPlaybackRequested += PauseIfPlaying;
        ViewModel.CompositeProxyReady += OnCompositeProxyReady;

        StagePhotoViewer.ScaleChanged += scale =>
            UiDispatcher.Instance.Post(() =>
            {
                if (!IsVideoMonitorActive)
                    ViewModel.CanvasZoomScale = scale;
            });

        TimelineControl.UserSeekStarted += PauseIfPlaying;
        TimelineControl.HoverLoupeChanged += OnTimelineHoverLoupeChanged;
        ViewModel.FrameCache.FilmstripUpdated += OnFilmstripUpdatedForLoupe;

        foreach (var area in new[] { CoverSlotDropBorder, VideoSlotDropBorder, StageCardBorder })
        {
            area.AddHandler(DragDrop.DragOverEvent, HandleEditorDrag);
            area.AddHandler(DragDrop.DropEvent, HandleEditorDrag);
            area.AddHandler(DragDrop.DragLeaveEvent, (_, _) => ClearDropHint());
        }

        UpdateStageTransportIcons();
        UpdateStageChromeLayout();

        // 在 Button 消费输入前处理长按。空格仍用于播放，聚焦对比按钮后可按住 Enter。
        CompareOriginalButton.AddHandler(PointerPressedEvent, OnComparePressed, RoutingStrategies.Tunnel);
        CompareOriginalButton.AddHandler(PointerReleasedEvent, OnCompareReleased, RoutingStrategies.Tunnel);
        CompareOriginalButton.PointerCaptureLost += (_, _) => ViewModel.EndCompareOriginalCover();
        CompareOriginalButton.AddHandler(KeyDownEvent, OnCompareKey, RoutingStrategies.Tunnel);
        CompareOriginalButton.AddHandler(KeyUpEvent, OnCompareKey, RoutingStrategies.Tunnel);
        CompareOriginalButton.LostFocus += (_, _) => ViewModel.EndCompareOriginalCover();
        StageMediaViewport.SizeChanged += (_, _) => ApplyImageCanvas();
        StageTransportBar.SizeChanged += (_, _) => UpdateStageReadoutLayout();
        HeaderStatusArea.SizeChanged += (_, _) => UpdateHeaderLayout();
        HeaderDraftPillHost.SizeChanged += (_, _) => UpdateHeaderLayout();
        DiagnosticBadgeButton.SizeChanged += (_, _) => UpdateHeaderLayout();
        AttachedToVisualTree += OnEditPageAttached;
        DetachedFromVisualTree += OnEditPageDetached;
    }

    private bool IsVideoMonitorActive => VideoHostContainer.IsVisible && _videoSurface != null;

    private void OnEditPageAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (ViewModel.HasDocument && !ViewModel.IsTimelinePlaying)
        {
            UiDispatcher.Instance.Post(() =>
            {
                SchedulePlayerWarmupIfReady();
                ViewModel.RefreshCurrentCanvasPreview();
            });
        }
    }

    private void UpdateHeaderLayout()
    {
        // Use the space left by the localized commands, including the optional sample menu.
        double width = HeaderStatusArea.Bounds.Width;
        if (width <= 0) return;
        double available = width - (ViewModel.IsExporting ? 208 : 0);
        DiagnosticBadgeLabel.IsVisible = available >= 210;
        HeaderDraftPillHost.IsVisible = available >= 180;
        double remaining = available - HeaderDraftPillHost.Bounds.Width
            - DiagnosticBadgeButton.Bounds.Width - 3 * HeaderStatusArea.ColumnSpacing;
        HeaderProtocolHost.IsVisible = remaining >= 100;
        HeaderProtocolHost.MaxWidth = Math.Max(0, remaining);
    }

    private void OnPlaybackRateSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        // Center the visible border on the button. The flyout shadow sits outside it.
        const double chrome = 2 * (12 + 1); // FlyoutPresenter padding and border
        if (PlaybackRateButton.Flyout is Flyout { Content: Control panel })
            panel.Width = Math.Max(196, e.NewSize.Width - chrome);
    }

    private void OnPlaybackRateOpened(object? sender, EventArgs e)
    {
        PauseIfPlaying();
        _rateDraft = ViewModel.CurrentDraft;
        _syncingRateFields = true;
        PlaybackFpsBox.Text = ViewModel.PlaybackRate.ToString("0.###");
        PlaybackSecondsBox.Text = (ViewModel.EffectiveTimelineDurationUs / 1e6).ToString("0.###");
        _syncingRateFields = false;
        UpdateRateImpact(0);
    }

    private void OnPlaybackRateClosed(object? sender, EventArgs e) => _rateDraft = null;

    private void OnRatePreset(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Content: string preset }) return;
        PlaybackFpsBox.Text = preset;
        ReadRateInput(PlaybackFpsBox);
    }

    private void OnRateInput(object? sender, TextChangingEventArgs e)
    {
        if (!_syncingRateFields && _rateDraft != null && sender is TextBox field) ReadRateInput(field);
    }

    private void ReadRateInput(TextBox field)
    {
        bool fromSeconds = field == PlaybackSecondsBox;
        int count = ViewModel.PlaybackPictureCount;
        if (!double.TryParse(field.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double number) &&
            !double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            number = 0;
        double rate = fromSeconds && number > 0 ? count / number : number;
        _syncingRateFields = true;
        var other = fromSeconds ? PlaybackFpsBox : PlaybackSecondsBox;
        other.Text = rate is >= 0.1 and <= 1000 ? (count / number).ToString("0.###") : "";
        _syncingRateFields = false;
        UpdateRateImpact(rate, edited: true);
    }

    private void UpdateRateImpact(double rate, bool edited = false)
    {
        bool zh = LocalizationService.Instance.IsChineseUi;
        _pendingRate = rate;
        RateApply.IsEnabled = rate is >= 0.1 and <= 1000 && !ViewModel.IsExportInProgress;
        if (!RateApply.IsEnabled)
        {
            RateImpact.IsVisible = edited;
            RateImpact.Text = zh ? "请输入 0.1 至 1000 FPS 之间的帧率。" : "Enter a frame rate from 0.1 to 1000 FPS.";
            return;
        }
        RateImpact.IsVisible = true;
        double before = ViewModel.EffectiveTimelineDurationUs / 1e6;
        double after = ViewModel.PlaybackPictureCount / rate;
        string impact = zh ? $"时长  {before:0.###} 秒 → {after:0.###} 秒"
                           : $"Duration  {before:0.###} s → {after:0.###} s";
        if (ViewModel.HasEditableTimelineAudio && !ViewModel.DraftRemoveAudio)
        {
            impact += zh ? "\n音频保持原速，超出部分将裁剪，不足部分以静音补齐。" : "\nAudio keeps its speed and is trimmed or padded with silence to fit.";
        }
        RateImpact.Text = impact;
    }

    private void OnRateCancel(object? sender, RoutedEventArgs e) => PlaybackRateButton.Flyout?.Hide();

    private void OnRateKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OnRateApply(sender, e);
    }

    private void OnRateApply(object? sender, RoutedEventArgs e)
    {
        if (!RateApply.IsEnabled || !ReferenceEquals(ViewModel.CurrentDraft, _rateDraft) ||
            !ViewModel.SetPlaybackRateCommand.CanExecute(_pendingRate)) return;
        PlaybackRateButton.Flyout?.Hide();
        ViewModel.SetPlaybackRateCommand.Execute(_pendingRate);
    }

    private void OnEditPageDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        PauseIfPlaying();
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        CancelWarmup();
        TeardownPlayerAndSurface();
        DisposeOwnedFallbackBitmap();
        _activeHoverLoupe = null;
        ClearHoverLoupeImage();
        DisposeLoupeExternalCache();
        _lastDisplayedStaticPreviewPath = null;
    }

    private void DisposeOwnedFallbackBitmap()
    {
        if (_ownedFallbackBitmap != null)
        {
            StagePhotoViewer.SetExternalBitmap(null);
            _ownedFallbackBitmap.Dispose();
            _ownedFallbackBitmap = null;
        }
    }

    private void DisposeLoupeExternalCache()
    {
        _loupeExternalGen++;
        foreach (var kv in _loupeExternalCache)
            kv.Value?.Dispose();
        _loupeExternalCache.Clear();
    }

    private DispatcherTimer? _staticClipPlaybackTimer;
    private bool _allPictures;
    private long _staticClipPlaybackStartTicks;
    private long _staticClipPlaybackStartEffectiveUs;
    private int _activePlayingClipIndex = -1;
    private bool _isAdvancingClipSegment;
    private bool _isPlayingCompositeProxy;

    public void PauseIfPlaying()
    {
        _playStartCts?.Cancel();
        StopStaticClipPlaybackTimer();
        _isAdvancingClipSegment = false;
        _isPlayingCompositeProxy = false;
        if (_player is { State: VideoPlaybackState.Playing })
            _player.Pause();

        if (ViewModel.IsTimelinePlaying)
        {
            long effUs = ViewModel.PlayheadEffectiveUs;
            ViewModel.IsTimelinePlaying = false;
            TimelineControl.ClearPlaybackVisual();
            ViewModel.SeekEffectiveTimelineUs(effUs, emitPreview: false, snapToFrameBoundary: true, snapToNearestFrameStart: true);
        }
    }

    private void StopStaticClipPlaybackTimer()
    {
        if (_staticClipPlaybackTimer != null)
        {
            _staticClipPlaybackTimer.Stop();
            _staticClipPlaybackTimer = null;
        }
    }

    public void CleanupResources()
    {
        PauseIfPlaying();
        ViewModel.FrameCache.FilmstripUpdated -= OnFilmstripUpdatedForLoupe;
        _activeHoverLoupe = null;
        ClearHoverLoupeImage();
        DisposeLoupeExternalCache();
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        _playStartCts?.Cancel();
        _playStartCts?.Dispose();
        _playStartCts = null;
        CancelWarmup();
        TeardownPlayerAndSurface();
        DisposeOwnedFallbackBitmap();
        StagePhotoViewer.ClearImage();
        _lastDisplayedStaticPreviewPath = null;
        ViewModel.Cleanup();
    }

    public Task<bool> OpenExternalFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0)
            return Task.FromResult(false);
        return ViewModel.OpenFilesAsync(paths);
    }

    public Task<bool> OpenExternalFileAsync(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath))
            return Task.FromResult(false);
        return ViewModel.OpenFilesAsync([localPath]);
    }

    private void OnEditCaptureTime(object? sender, RoutedEventArgs e)
    {
        if (CaptureTimeEditor.IsVisible)
        {
            CloseCaptureTimeEditor(restoreFocus: true);
            return;
        }

        FillCaptureSegments(ViewModel.EffectiveCaptureDisplayTime);
        CaptureTimeEditor.IsVisible = true;
        FocusCaptureSegment(CaptureYearBox);
    }

    private void FillCaptureSegments(DateTime? value)
    {
        string[] formats = ["yyyy", "MM", "dd", "HH", "mm", "ss"];
        for (int i = 0; i < _captureTimeSegments.Length; i++)
            _captureTimeSegments[i].Text = value?.ToString(formats[i], CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private void OnCaptureDigitsInput(object? sender, TextInputEventArgs e)
    {
        if (e.Text?.Any(c => !char.IsAsciiDigit(c)) == true)
            e.Handled = true;
    }

    private void OnCaptureSegmentChanged(object? sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox { IsFocused: true } box || !CaptureTimeEditor.IsVisible)
            return;

        if (!string.IsNullOrEmpty(box.Text) && box.Text.Any(c => !char.IsAsciiDigit(c)))
        {
            string digitsOnly = new string(box.Text.Where(char.IsAsciiDigit).ToArray());
            if (digitsOnly.Length > box.MaxLength)
                digitsOnly = digitsOnly[..box.MaxLength];
            box.Text = digitsOnly;
            box.CaretIndex = digitsOnly.Length;
            return;
        }

        CaptureTimeError.IsVisible = false;
        int index = Array.IndexOf(_captureTimeSegments, box);
        if (index < _captureTimeSegments.Length - 1 &&
            box.Text is { } text && text.Length == box.MaxLength &&
            box.CaretIndex == text.Length && text.All(char.IsAsciiDigit))
        {
            FocusCaptureSegment(_captureTimeSegments[index + 1]);
        }
    }

    private static void FocusCaptureSegment(TextBox box)
    {
        box.Focus();
        box.SelectAll();
    }

    private void OnCaptureTimeNow(object? sender, RoutedEventArgs e)
    {
        FillCaptureSegments(DateTime.Now);
        CaptureTimeError.IsVisible = false;
    }

    private void OnCloseCaptureTimeEditor(object? sender, RoutedEventArgs e) =>
        CloseCaptureTimeEditor(restoreFocus: true);

    private void CloseCaptureTimeEditor(bool restoreFocus)
    {
        CaptureTimeEditor.IsVisible = false;
        CaptureTimeError.IsVisible = false;
        if (restoreFocus)
            EditCaptureTimeButton.Focus();
    }

    private void OnCaptureEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            CloseCaptureTimeEditor(restoreFocus: true);
        else if (e.Key == Key.Enter && e.Source is TextBox)
            ApplyCaptureTime();
        else
            return;

        e.Handled = true;
    }

    private void OnApplyCaptureTime(object? sender, RoutedEventArgs e) => ApplyCaptureTime();

    private void ApplyCaptureTime()
    {
        if (!ViewModel.HasEffectiveCoverPhoto)
            return;

        Span<int> values = stackalloc int[6];
        for (int i = 0; i < _captureTimeSegments.Length; i++)
        {
            string? text = _captureTimeSegments[i].Text;
            if (string.IsNullOrEmpty(text) || (i == 0 && text.Length != 4) ||
                !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out values[i]))
            {
                ShowCaptureError(i, ResourceService.GetString(i == 0
                    ? "EditPage_InfoYearDigits"
                    : "EditPage_InfoRequiredDigits"));
                return;
            }
        }

        Span<int> minimum = [1, 1, 1, 0, 0, 0];
        Span<int> maximum = [9999, 12, 31, 23, 59, 59];
        for (int i = 0; i < values.Length; i++)
        {
            if (i == 2)
                maximum[i] = DateTime.DaysInMonth(values[0], values[1]);
            if (values[i] < minimum[i] || values[i] > maximum[i])
            {
                ShowCaptureError(i, ResourceService.Format("EditPage_InfoTimeRange", minimum[i], maximum[i]));
                return;
            }
        }

        var captureTime = new DateTime(values[0], values[1], values[2], values[3], values[4], values[5]);
        if (!ViewModel.TryCommitCaptureDateTimeDraft(captureTime))
        {
            ShowCaptureError(3, ResourceService.GetString("EditPage_InfoTimeZoneRange"));
            return;
        }
        CloseCaptureTimeEditor(restoreFocus: true);
    }

    private void ShowCaptureError(int index, string message)
    {
        CaptureTimeError.Text = message;
        CaptureTimeError.IsVisible = true;
        FocusCaptureSegment(_captureTimeSegments[index]);
    }

    private void OnPhotoInfoEditClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: EditPhotoInfoRow row } button ||
            button.Parent is not Grid { Parent: StackPanel field }) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!row.IsEditing) return;
            if (field.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(x => x.IsEffectivelyVisible) is { } input)
                FocusCaptureSegment(input);
            else
                field.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault(x => x.IsEffectivelyVisible)?.Focus();
        });
    }

    private void OnPhotoInfoEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not StackPanel { DataContext: EditPhotoInfoRow row }) return;
        if (e.Key == Key.Escape)
            row.Cancel();
        else if (e.Key == Key.Enter && e.Source is TextBox { AcceptsReturn: false })
            row.Apply();
        else
            return;
        e.Handled = true;
    }

    /// <summary>供 MainWindow 路由编辑页专属键盘快捷键。</summary>
    public void HandleWindowKeyDown(KeyEventArgs e)
    {
        if (e.Handled)
            return;

        // Prevent bare Alt key down from entering Win32 / Avalonia AccessKey system menu mode,
        // which otherwise eats the first mouse wheel / drag event until clicking the timeline!
        if (e.Key is Key.LeftAlt or Key.RightAlt)
        {
            e.Handled = true;
            return;
        }

        IInputElement? focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (focused is TextBox or NumericUpDown or CalendarDatePicker ||
            focused is ComboBox { IsDropDownOpen: true })
        {
            return;
        }

        // Only yield plain Left/Right arrow keys to Slider when pointer is NOT hovering over the Timeline
        if (focused is Slider &&
            !TimelineControl.IsPointerOver &&
            e.KeyModifiers == KeyModifiers.None &&
            e.Key is Key.Left or Key.Right or Key.Home or Key.End)
        {
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.O)
        {
            _ = ViewModel.PickAndOpenFilesAsync();
            e.Handled = true;
            return;
        }

        if (!ViewModel.HasDocument)
            return;

        if (e.KeyModifiers == KeyModifiers.Control)
        {
            switch (e.Key)
            {
                case Key.Z:
                    if (ViewModel.CanUndo) { ViewModel.Undo(); e.Handled = true; }
                    return;
                case Key.Y:
                    if (ViewModel.CanRedo) { ViewModel.Redo(); e.Handled = true; }
                    return;
                case Key.B:
                    if (ViewModel.CanSplitAtPlayhead) { ViewModel.SplitAtPlayhead(); e.Handled = true; }
                    return;
                case Key.S:
                    if (ViewModel.CanSaveCopy) { _ = ViewModel.SaveAsync(); e.Handled = true; }
                    return;
                case Key.E:
                    if ((ViewModel.IsFrameGridMode || !ViewModel.HasEffectiveMotionVideo) && ViewModel.CanExportCurrentFrame) { _ = ViewModel.ExportCurrentFrameAsync(); e.Handled = true; }
                    return;
                case Key.A:
                    if (ViewModel.IsFrameGridMode)
                    {
                        ViewModel.SelectAllFrameSlices();
                        e.Handled = true;
                    }
                    return;
                case Key.OemPlus:
                case Key.Add:
                    if (!ViewModel.IsFrameGridMode)
                    {
                        TimelineControl.AdjustZoom(0.5);
                        e.Handled = true;
                    }
                    return;
                case Key.OemMinus:
                case Key.Subtract:
                    if (!ViewModel.IsFrameGridMode)
                    {
                        TimelineControl.AdjustZoom(-0.5);
                        e.Handled = true;
                    }
                    return;
                case Key.D0:
                case Key.NumPad0:
                    if (!ViewModel.IsFrameGridMode)
                    {
                        TimelineControl.FitTimelineToViewport();
                        e.Handled = true;
                    }
                    return;
            }
            return;
        }

        if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            switch (e.Key)
            {
                case Key.S:
                    if (ViewModel.CanSaveCopy) { _ = ViewModel.SaveAsAsync(); e.Handled = true; }
                    return;
                case Key.Z:
                    if (ViewModel.CanRedo) { ViewModel.Redo(); e.Handled = true; }
                    return;
                case Key.E:
                    if (ViewModel.IsFrameGridMode && ViewModel.CanExportMultiFrame) { _ = ViewModel.ExportAllFramesAsync(); e.Handled = true; }
                    return;
            }
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Shift)
        {
            switch (e.Key)
            {
                case Key.M:
                    if (!ViewModel.IsFrameGridMode && ViewModel.HasSelectedAudioClip && ViewModel.CanToggleMuteSelectedAudioClip)
                    {
                        ViewModel.ToggleMuteSelectedAudioClip();
                        e.Handled = true;
                    }
                    return;
                case Key.Left:
                    if (ViewModel.IsFrameGridMode)
                    {
                        PauseIfPlaying();
                        ViewModel.StepOrExtendFrameGridSlice(-1, extendRange: true);
                        e.Handled = true;
                    }
                    return;
                case Key.Right:
                    if (ViewModel.IsFrameGridMode)
                    {
                        PauseIfPlaying();
                        ViewModel.StepOrExtendFrameGridSlice(1, extendRange: true);
                        e.Handled = true;
                    }
                    return;
                case Key.O:
                    if (ViewModel.HasOriginalPhotoFrame)
                    {
                        PauseIfPlaying();
                        ViewModel.GoToOriginalPhotoCommand.Execute(null);
                        e.Handled = true;
                    }
                    return;
            }
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Alt)
        {
            switch (e.Key)
            {
                case Key.Left:
                    PauseIfPlaying();
                    ViewModel.StepEffectiveFrame(-1);
                    e.Handled = true;
                    return;
                case Key.Right:
                    PauseIfPlaying();
                    ViewModel.StepEffectiveFrame(1);
                    e.Handled = true;
                    return;
            }
            return;
        }

        if (e.KeyModifiers != KeyModifiers.None)
            return;

        switch (e.Key)
        {
            case Key.Space:
                if (ViewModel.CanPlayLivePhoto)
                {
                    OnTimelinePlayPauseRequested();
                    e.Handled = true;
                }
                break;
            case Key.Left:
                PauseIfPlaying();
                if (ViewModel.IsFrameGridMode)
                    ViewModel.StepOrExtendFrameGridSlice(-1, extendRange: false);
                else
                    ViewModel.StepEffectiveFrame(-1);
                e.Handled = true;
                break;
            case Key.Right:
                PauseIfPlaying();
                if (ViewModel.IsFrameGridMode)
                    ViewModel.StepOrExtendFrameGridSlice(1, extendRange: false);
                else
                    ViewModel.StepEffectiveFrame(1);
                e.Handled = true;
                break;
            case Key.Home:
                PauseIfPlaying();
                if (ViewModel.IsFrameGridMode)
                {
                    ViewModel.SelectFrameSlice(0);
                    if (ViewModel.TimelineFrames.Count > 0)
                        TimelineControl.ScrollFrameIntoView(ViewModel.TimelineFrames[0]);
                }
                else
                {
                    ViewModel.MarkPlayheadMovedByUser();
                    ViewModel.SeekEffectiveTimelineUs(0L, emitPreview: true);
                }
                e.Handled = true;
                break;
            case Key.End:
                PauseIfPlaying();
                if (ViewModel.IsFrameGridMode)
                {
                    int lastIdx = Math.Max(0, ViewModel.TimelineFrames.Count - 1);
                    ViewModel.SelectFrameSlice(int.MaxValue);
                    if (lastIdx < ViewModel.TimelineFrames.Count)
                        TimelineControl.ScrollFrameIntoView(ViewModel.TimelineFrames[lastIdx]);
                }
                else
                {
                    ViewModel.MarkPlayheadMovedByUser();
                    ViewModel.SeekEffectiveTimelineUs(ViewModel.EffectiveTimelineDurationUs, emitPreview: true);
                }
                e.Handled = true;
                break;
            case Key.S:
                if (ViewModel.CanSplitAtPlayhead)
                {
                    ViewModel.SplitAtPlayhead();
                    e.Handled = true;
                }
                break;
            case Key.OemOpenBrackets:
            case Key.I:
                if (ViewModel.CanTrimClipStartToPlayhead)
                {
                    PauseIfPlaying();
                    ViewModel.TrimClipStartToPlayhead();
                    e.Handled = true;
                }
                break;
            case Key.OemCloseBrackets:
            case Key.O:
                if (ViewModel.CanTrimClipEndToPlayhead)
                {
                    PauseIfPlaying();
                    ViewModel.TrimClipEndToPlayhead();
                    e.Handled = true;
                }
                break;
            case Key.K:
                if (ViewModel.CanMarkSelectedFrameAsCover)
                {
                    PauseIfPlaying();
                    ViewModel.ChooseCoverFrame();
                    e.Handled = true;
                }
                break;
            case Key.M:
                if (ViewModel.CanPlayLivePhoto && ViewModel.HasEditableTimelineAudio)
                {
                    ViewModel.IsMuted = !ViewModel.IsMuted;
                    e.Handled = true;
                }
                break;
            case Key.F11:
                ViewModel.ToggleCanvasMaximizeCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Delete:
            case Key.Back:
                if (ViewModel.IsFrameGridMode)
                {
                    if (ViewModel.CanDeleteSelectedFrameSlices)
                    {
                        ViewModel.DeleteSelectedFrameSlices();
                        e.Handled = true;
                    }
                }
                else if (ViewModel.CanDeleteSelectedClip)
                {
                    ViewModel.DeleteSelectedClip();
                    e.Handled = true;
                }
                break;
            case Key.Escape:
                if (ViewModel.IsTimelinePlaying)
                {
                    PauseIfPlaying();
                    e.Handled = true;
                }
                else if (ViewModel.IsFrameGridMode && ViewModel.HasMultiFrameSliceSelection)
                {
                    ViewModel.ClearFrameSliceSelection();
                    e.Handled = true;
                }
                else if (ViewModel.HasAnySelectedClip)
                {
                    ViewModel.ClearClipSelection();
                    e.Handled = true;
                }
                else if (ViewModel.HasAnyExplicitTimelineSelection)
                {
                    ViewModel.ClearExplicitFrameSelection();
                    e.Handled = true;
                }
                else if (ViewModel.IsCanvasMaximized)
                {
                    ViewModel.ToggleCanvasMaximizeCommand.Execute(null);
                    e.Handled = true;
                }
                break;
            case Key.OemBackslash:
            case Key.OemPipe:
                TimelineControl.FitTimelineToViewport();
                e.Handled = true;
                break;
            case Key.D0:
            case Key.NumPad0:
                if (TimelineControl.IsPointerOver)
                    TimelineControl.FitTimelineToViewport();
                else
                    ResetActiveStageZoom();
                e.Handled = true;
                break;
            case Key.OemPlus:
            case Key.Add:
                if (TimelineControl.IsPointerOver)
                    TimelineControl.AdjustZoom(0.5);
                else
                    ZoomInActiveStage();
                e.Handled = true;
                break;
            case Key.OemMinus:
            case Key.Subtract:
                if (TimelineControl.IsPointerOver)
                    TimelineControl.AdjustZoom(-0.5);
                else
                    ZoomOutActiveStage();
                e.Handled = true;
                break;
        }
    }

    public void HandleWindowKeyUp(KeyEventArgs e)
    {
        if (e.Key is Key.LeftAlt or Key.RightAlt)
            e.Handled = true;
    }

    // ══════════════════════════════════════════════════════════════
    //  统一舞台监视器调度（D3D11VideoControl 负责全视频帧，PhotoViewer 仅负责真静态原图）
    // ══════════════════════════════════════════════════════════════

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditViewModel.IsExporting)) UpdateHeaderLayout();
        if (e.PropertyName is nameof(EditViewModel.SelectedCanvasFitModeIndex) or nameof(EditViewModel.CanSortFrameSequence))
            ApplyImageCanvas();
        if (CaptureTimeEditor.IsVisible &&
            (e.PropertyName == nameof(EditViewModel.CurrentDocument) ||
             (e.PropertyName == nameof(EditViewModel.HasEffectiveCoverPhoto) && !ViewModel.HasEffectiveCoverPhoto)))
        {
            CloseCaptureTimeEditor(restoreFocus: false);
        }

        if (e.PropertyName == nameof(EditViewModel.IsInspectorOpen) &&
            WorkspaceContentGrid.ColumnDefinitions.Count >= 3)
        {
            if (ViewModel.IsInspectorOpen)
            {
                WorkspaceContentGrid.ColumnDefinitions[2].MinWidth = 260;
                _splitterPersistence.ApplySavedRatioForCurrentMode();
            }
            else
            {
                WorkspaceContentGrid.ColumnDefinitions[2].MinWidth = 0;
                WorkspaceContentGrid.ColumnDefinitions[2].Width = new GridLength(0);
            }

            if (!ViewModel.IsCanvasMaximized && SettingsViewModel.Instance.IsRememberWindowLayout)
            {
                AppSettingsService.SetValue(WindowLayoutMemoryService.EditInspectorOpenKey, ViewModel.IsInspectorOpen);
            }
        }
        else if (e.PropertyName is nameof(EditViewModel.EffectiveTrimStartUs) or nameof(EditViewModel.EffectiveTrimEndUs) or
                 nameof(EditViewModel.DraftVolumePercent) or nameof(EditViewModel.DraftRemoveAudio) or
                 nameof(EditViewModel.HasMutedAudioRanges) or nameof(EditViewModel.CurrentDraft))
        {
            SyncPlayerLoopAndAudio();
        }
        else if (e.PropertyName is nameof(EditViewModel.IsTimelinePlaying) or nameof(EditViewModel.IsMuted) or
                 nameof(EditViewModel.IsLoopPlaybackEnabled))
        {
            if (e.PropertyName == nameof(EditViewModel.IsMuted)) SyncPlayerLoopAndAudio();
            UpdateStageTransportIcons();
        }
        else if (e.PropertyName is nameof(EditViewModel.HasTimelineFrames) or nameof(EditViewModel.HasLiveDurationAdvisory) or
                 nameof(EditViewModel.ShowPreviewSwitcher))
        {
            UpdateStageReadoutLayout();
        }
        else if (e.PropertyName is nameof(EditViewModel.CanPlayLivePhoto) or nameof(EditViewModel.IsCanvasMaximized))
        {
            UpdateStageChromeLayout();
            UpdateStageTransportIcons();
        }
    }

    private void UpdateStageReadoutLayout()
    {
        // 拖宽检查器时，预览区可以缩到 340px。优先保留当前时间、播放和预览切换。
        double width = StageTransportBar.Bounds.Width;
        StageTimeSeparator.IsVisible = StageTotalTimecode.IsVisible = width >= (ViewModel.HasLiveDurationAdvisory ? 625 : 545);
        StageFrameReadout.IsVisible = width >= 500 && ViewModel.HasTimelineFrames && !ViewModel.ShowPreviewSwitcher;
        StageCoverLabel.IsVisible = StageFrameLabel.IsVisible = width >= 580;
        StageFrameNumber.IsVisible = width is >= 420 and < 580;
    }

    private void UpdateStageChromeLayout()
    {
        bool isMax = ViewModel.IsCanvasMaximized;

        EditPageRootGrid.Margin = isMax
            ? new Thickness(0)
            : new Thickness(8, 2, 8, 8);
        EditPageRootGrid.RowSpacing = isMax ? 0 : 6;

        StageCardBorder.BorderThickness = isMax ? new Thickness(0) : new Thickness(1);
        StageCardBorder.CornerRadius = isMax ? new CornerRadius(0) : new CornerRadius(8);

        StageMaximizeIcon.Symbol = isMax
            ? FluentIcons.Common.Symbol.FullScreenMinimize
            : FluentIcons.Common.Symbol.FullScreenMaximize;

        StageTransformHost.Margin = new Thickness(0);
        ComparingOriginalBanner.Margin = new Thickness(0, 0, 0, 12);
        HoverLoupeCard.Margin = new Thickness(0, 0, 0, 8);
    }

    private void UpdateStageTransportIcons()
    {
        StageMuteIcon.Symbol = ViewModel.IsMuted
            ? FluentIcons.Common.Symbol.SpeakerMute
            : FluentIcons.Common.Symbol.Speaker2;
        StagePlayPauseIcon.Symbol = ViewModel.IsTimelinePlaying
            ? FluentIcons.Common.Symbol.Pause
            : FluentIcons.Common.Symbol.Play;
        StageLoopIcon.Symbol = ViewModel.IsLoopPlaybackEnabled
            ? FluentIcons.Common.Symbol.ArrowRepeatAll
            : FluentIcons.Common.Symbol.ArrowRepeatAllOff;
    }

    private void SwitchToPhotoViewerSurface(bool resetTransform)
    {
        if (VideoHostContainer.IsVisible)
        {
            if (resetTransform)
            {
                StagePhotoViewer.ResetToFit();
                _videoSurface?.ResetToFit();
            }
            else if (_videoSurface != null)
            {
                var (scale, px, py) = _videoSurface.GetZoomPanState();
                StagePhotoViewer.ApplyZoomPanState(scale, px, py);
            }
        }
        StagePhotoViewer.IsVisible = true;
        VideoHostContainer.IsVisible = false;
        ViewModel.CanvasZoomScale = StagePhotoViewer.CurrentScale;
    }

    private void SwitchToVideoMonitorSurface(bool resetTransform)
    {
        if (_videoSurface == null)
            return;

        if (!VideoHostContainer.IsVisible)
        {
            if (resetTransform)
            {
                _videoSurface.ResetToFit();
                StagePhotoViewer.ResetToFit();
            }
            else if (StagePhotoViewer.HasImage)
            {
                var (scale, px, py) = StagePhotoViewer.GetZoomPanState();
                _videoSurface.ApplyZoomPanState(scale, px, py);
            }
        }

        VideoHostContainer.IsVisible = true;
        StagePhotoViewer.IsVisible = false;
        ViewModel.CanvasZoomScale = _videoSurface.CurrentScale;
    }

    private void OnCanvasPreviewRequested(CanvasPreviewRequest request)
    {
        // A timing change can request the same picture while it is still decoding.
        // Cancelling it first leaves the previous picture visible under the new frame number.
        if (request.Kind == CanvasPreviewKind.StaticImagePath && !request.ResetTransform &&
            _previewCts is { IsCancellationRequested: false } && !VideoHostContainer.IsVisible &&
            !string.IsNullOrWhiteSpace(request.ImagePath) &&
            string.Equals(_lastDisplayedStaticPreviewPath, request.ImagePath, StringComparison.OrdinalIgnoreCase))
            return;

        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        CancellationToken ct = _previewCts.Token;

        switch (request.Kind)
        {
            case CanvasPreviewKind.None:
                _lastDisplayedStaticPreviewPath = null;
                StagePhotoViewer.ClearImage();
                VideoHostContainer.IsVisible = false;
                StagePhotoViewer.IsVisible = true;
                ViewModel.IsPreviewLoading = false;
                break;

            case CanvasPreviewKind.StaticImagePath when !string.IsNullOrWhiteSpace(request.ImagePath):
                _lastDisplayedStaticPreviewPath = request.ImagePath;
                ApplyImageCanvas();
                _ = LoadStaticPreviewAsync(request.ImagePath, request.ResetTransform, ct);
                break;

            case CanvasPreviewKind.VideoFrameIndex when request.FrameIndex >= 0:
                _lastDisplayedStaticPreviewPath = null;
                PresentVideoFrameOnMonitor(request.FrameIndex, request.ResetTransform, ct);
                break;

            case CanvasPreviewKind.OppoOriginalPhoto when !string.IsNullOrWhiteSpace(request.ImagePath):
                _lastDisplayedStaticPreviewPath = null;
                _ = LoadOppoOriginalPreviewAsync(request.ImagePath, ct);
                break;

            case CanvasPreviewKind.ExternalVideoFrame when !string.IsNullOrWhiteSpace(request.ImagePath):
                _lastDisplayedStaticPreviewPath = null;
                PresentExternalVideoFrameOnMonitor(request.ImagePath, request.TimestampUs, request.ResetTransform, ct);
                break;
        }
    }

    private void PresentExternalVideoFrameOnMonitor(string externalVideoPath, long sourcePtsUs, bool resetTransform, CancellationToken ct)
    {
        bool useProxyForScrub = ViewModel.TryGetCachedCompositeProxyPath(out string? cachedProxyPath);
        string desiredPath = useProxyForScrub && !string.IsNullOrWhiteSpace(cachedProxyPath)
            ? cachedProxyPath
            : externalVideoPath;
        long scrubUs = useProxyForScrub ? Math.Max(0L, ViewModel.PlayheadEffectiveUs) : Math.Max(0L, sourcePtsUs);

        if (_player != null &&
            _videoSurfaceSupported &&
            string.Equals(_loadedPlayerVideoPath, desiredPath, StringComparison.OrdinalIgnoreCase))
        {
            SwitchToVideoMonitorSurface(resetTransform);
            _player.ScrubTo(TimeSpan.FromTicks(scrubUs * 10L), preferFastKeyframe: false);
            return;
        }

        _ = OpenAndScrubVideoMonitorAsync(-1, scrubUs, desiredPath, fastKeyframeHint: false, resetTransform, ct);
    }

    private string? _canvasReference;
    private double _imageAspect;

    private void ApplyImageCanvas()
    {
        bool sequence = ViewModel.CanSortFrameSequence && _lastDisplayedStaticPreviewPath != null;
        string? reference = sequence ? ViewModel.EffectiveVideoClips[0].DisplayImagePath : null;
        if (reference != _canvasReference)
        {
            _canvasReference = reference;
            _imageAspect = 0;
            if (reference != null) _ = ProbeCanvasAsync(reference);
        }
        var size = StageMediaViewport.Bounds.Size;
        bool active = _imageAspect > 0 && size.Width > 0 && size.Height > 0;
        StagePhotoViewer.Width = active ? Math.Min(size.Width, size.Height * _imageAspect) : double.NaN;
        StagePhotoViewer.Height = active ? Math.Min(size.Height, size.Width / _imageAspect) : double.NaN;
        StagePhotoViewer.Background = active ? Brushes.Black : Brushes.Transparent;
        StagePhotoViewer.SetCanvasCrop(active && ViewModel.SelectedCanvasFitModeIndex == 1);
    }

    private async Task ProbeCanvasAsync(string path)
    {
        var (width, height) = await Task.Run(() => MediaImageDecoder.TryProbeImageDimensions(path));
        if (path != _canvasReference || width == 0 || height == 0) return;
        _imageAspect = (double)width / height;
        ApplyImageCanvas();
    }

    private async Task LoadStaticPreviewAsync(string imagePath, bool resetTransform, CancellationToken ct)
    {
        try
        {
            bool ok = await StagePhotoViewer.LoadImageAsync(imagePath, ThumbnailBuckets.PreviewLarge, resetTransform, ct);
            if (ct.IsCancellationRequested) return;
            if (!ok) _lastDisplayedStaticPreviewPath = null;
            else if (!ViewModel.IsTimelinePlaying) SwitchToPhotoViewerSurface(resetTransform);
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested) _lastDisplayedStaticPreviewPath = null;
        }
    }

    private void PresentVideoFrameOnMonitor(int frameIndex, bool resetTransform, CancellationToken ct)
    {
        if (frameIndex < 0 || frameIndex >= ViewModel.TimelineFrames.Count)
            return;

        long targetPtsUs = Math.Max(0L, ViewModel.TimelineFrames[frameIndex].TimestampUs);
        long nowTick = Stopwatch.GetTimestamp();
        double dtMs = _lastScrubTick > 0
            ? (nowTick - _lastScrubTick) * 1000.0 / Stopwatch.Frequency
            : 1000.0;
        long jumpUs = Math.Abs(targetPtsUs - _lastScrubTargetUs);
        _lastScrubTick = nowTick;
        _lastScrubTargetUs = targetPtsUs;

        // Only engage two-stage keyframe fast-pass when yanking across >0.9s per mouse tick in long videos
        bool fastKeyframeHint = ViewModel.TotalDurationUs > 5_000_000L && dtMs < 35.0 && jumpUs > 900_000L;

        // 若当前剪辑态已有就绪的预览代理，直接用代理按有效时间轴 Scrub（零切文件重开，彻底消除播放后拖动卡顿与竞态！）
        string? cachedProxyPath = null;
        bool useProxyForScrub = !ViewModel.ShowingCover && ViewModel.TryGetCachedCompositeProxyPath(out cachedProxyPath);
        string? desiredPath = useProxyForScrub ? cachedProxyPath : ViewModel.ActivePlayableVideoPath;
        long scrubUs = useProxyForScrub ? Math.Max(0L, ViewModel.PlayheadEffectiveUs) : targetPtsUs;

        if (_player != null &&
            _videoSurfaceSupported &&
            !string.IsNullOrWhiteSpace(desiredPath) &&
            string.Equals(_loadedPlayerVideoPath, desiredPath, StringComparison.OrdinalIgnoreCase))
        {
            SwitchToVideoMonitorSurface(resetTransform);
            _player.ScrubTo(TimeSpan.FromTicks(scrubUs * 10L), fastKeyframeHint);
            return;
        }

        _ = OpenAndScrubVideoMonitorAsync(frameIndex, scrubUs, desiredPath, fastKeyframeHint, resetTransform, ct);
    }

    private async Task OpenAndScrubVideoMonitorAsync(
        int frameIndex,
        long targetScrubUs,
        string? preferredVideoPath,
        bool fastKeyframeHint,
        bool resetTransform,
        CancellationToken ct)
    {
        try
        {
            string? videoPath = !string.IsNullOrWhiteSpace(preferredVideoPath) && File.Exists(preferredVideoPath)
                ? preferredVideoPath
                : (ViewModel.ActivePlayableVideoPath ?? await ViewModel.GetPlayableMotionVideoAsync(ct: ct));
            if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
                return;

            bool ready = await EnsurePlayerOpenedForVideoAsync(videoPath, ct);
            if (ct.IsCancellationRequested || ViewModel.IsTimelinePlaying)
                return;

            if (ready && _player != null && _videoSurfaceSupported)
            {
                SwitchToVideoMonitorSurface(resetTransform);
                long latestUs = ViewModel.TryGetCachedCompositeProxyPath(out string? p) &&
                                string.Equals(p, videoPath, StringComparison.OrdinalIgnoreCase)
                    ? Math.Max(0L, ViewModel.PlayheadEffectiveUs)
                    : (ViewModel.PlayheadTimelineFrame?.TimestampUs ?? targetScrubUs);
                _player.ScrubTo(TimeSpan.FromTicks(Math.Max(0L, latestUs) * 10L), fastKeyframeHint);
                return;
            }

            // Headless / offscreen fallback (e.g. RenderTargetBitmap --ui-audit where compositor GPU interop is absent)
            ExtractedBgraFrame? fallback = await Task.Run(() =>
                NativeVideoFrameExtractor.TryExtractFrameBgra32(
                    videoPath,
                    targetScrubUs,
                    frameIndex == 0 ? 0 : -1,
                    maxDimension: 1280,
                    exactSeek: true,
                    ct: ct),
                CancellationToken.None);

            if (fallback == null)
                return;

            if (ct.IsCancellationRequested)
            {
                fallback.Bitmap.Dispose();
                return;
            }

            var previousFallback = _ownedFallbackBitmap;
            _ownedFallbackBitmap = fallback.Bitmap;
            StagePhotoViewer.SetBitmapLease(null, resetTransform: false);
            StagePhotoViewer.SetExternalBitmap(fallback.Bitmap, resetTransform);
            previousFallback?.Dispose();
            StagePhotoViewer.IsVisible = true;
            VideoHostContainer.IsVisible = false;
        }
        catch (OperationCanceledException) { }
    }

    private async Task LoadOppoOriginalPreviewAsync(string primaryPath, CancellationToken ct)
    {
        try
        {
            var orig = await EditTimingService.TryReadOriginalPhotoBytesAsync(primaryPath, ct);
            if (ct.IsCancellationRequested || orig.Bytes is not { Length: > 0 })
                return;
            using var prepared = await ExportSourcePreparation.PrepareOriginalBytesAsync(orig.Bytes, ct);
            if (ct.IsCancellationRequested)
                return;
            bool ok = await StagePhotoViewer.LoadImageAsync(prepared.Path, ThumbnailBuckets.PreviewLarge, resetTransform: false, ct);
            if (!ct.IsCancellationRequested && ok && !ViewModel.IsTimelinePlaying)
            {
                SwitchToPhotoViewerSurface(resetTransform: false);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    // ══════════════════════════════════════════════════════════════
    //  纯 Direct3D 11 零拷贝按需播放与后台预热（永不自动播放）
    // ══════════════════════════════════════════════════════════════

    private void OnVideoPlaybackSourceInvalidated()
    {
        PauseIfPlaying();
        _loadedPlayerVideoPath = null;
        SchedulePlayerWarmupIfReady();
    }

    private void CancelWarmup()
    {
        _warmupCts?.Cancel();
        _warmupCts?.Dispose();
        _warmupCts = null;
    }

    private void SchedulePlayerWarmupIfReady()
    {
        CancelWarmup();
        if (VisualRoot == null)
            return;

        string? videoPath = ViewModel.ActivePlayableVideoPath;
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return;

        _warmupCts = new CancellationTokenSource();
        CancellationToken ct = _warmupCts.Token;
        _ = WarmupPlayerAsync(videoPath, ct);
    }

    private async Task WarmupPlayerAsync(string videoPath, CancellationToken ct)
    {
        try
        {
            bool opened = await EnsurePlayerOpenedForVideoAsync(videoPath, ct);
            if (!opened || ct.IsCancellationRequested || _player == null)
                return;

            SyncPlayerLoopAndAudio();

            // If user opened a standalone video file (or already moved Playhead to a video frame), show GPU monitor immediately
            if (!ViewModel.IsTimelinePlaying &&
                ViewModel.PlayheadTimelineFrame is { } phFrame &&
                ViewModel.IsFrameRenderedViaVideoMonitor(phFrame))
            {
                SwitchToVideoMonitorSurface(resetTransform: false);
                _player.ScrubTo(TimeSpan.FromTicks(Math.Max(0L, phFrame.TimestampUs) * 10L), preferFastKeyframe: false);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task<bool> EnsurePlayerOpenedForVideoAsync(string videoPath, CancellationToken ct)
    {
        await _playerOpenGate.WaitAsync(ct);
        try
        {
            await EnsureVideoSurfaceAsync(ct);
            if (ct.IsCancellationRequested || _player == null || !_videoSurfaceSupported)
                return false;
            if (string.Equals(_loadedPlayerVideoPath, videoPath, StringComparison.OrdinalIgnoreCase))
                return true;

            var player = _player;
            bool opened = await player.OpenAsync(videoPath, autoPlay: false, ct);
            if (opened && ReferenceEquals(_player, player))
            {
                _loadedPlayerVideoPath = videoPath;
                SyncPlayerLoopAndAudio();
                return true;
            }
            return false;
        }
        finally
        {
            _playerOpenGate.Release();
        }
    }

    private async void OnCompositeProxyReady(string proxyPath)
    {
        ViewModel.InvalidateCachedCompositeProxyLookup();
        if (ViewModel.IsTimelinePlaying || string.IsNullOrWhiteSpace(proxyPath) || !File.Exists(proxyPath))
            return;
        if (string.Equals(_loadedPlayerVideoPath, proxyPath, StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            // 后台代理刚生成完毕且当前空闲时，静默预热播放器，保证用户点空格/播放按钮 0ms 秒响应
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            bool opened = await EnsurePlayerOpenedForVideoAsync(proxyPath, cts.Token);
            if (opened && _player != null && !ViewModel.IsTimelinePlaying &&
                ViewModel.TryGetCachedCompositeProxyPath(out string? currentProxy) &&
                string.Equals(currentProxy, proxyPath, StringComparison.OrdinalIgnoreCase))
            {
                long effUs = Math.Max(0L, ViewModel.PlayheadEffectiveUs);
                _player.ScrubTo(TimeSpan.FromTicks(effUs * 10L), preferFastKeyframe: false);
            }
        }
        catch (Exception ex)
        {
            LogService.Debug($"Composite proxy pre-warm skipped: {ex.Message}", LogSource.UI);
        }
    }

    private async void OnTimelinePlayPauseRequested()
    {
        if (!ViewModel.CanPlayLivePhoto)
            return;

        if (ViewModel.IsTimelinePlaying)
        {
            PauseIfPlaying();
            return;
        }

        _previewCts?.Cancel();
        _playStartCts?.Cancel();
        _playStartCts?.Dispose();
        _playStartCts = new CancellationTokenSource();
        CancellationToken ct = _playStartCts.Token;

        try
        {
            var proj = ViewModel.CurrentTimelineProjection;
            long effectiveTotalUs = Math.Max(0L, proj.EffectiveVideoDurationUs);
            if (proj.VideoClips.Count == 0 || effectiveTotalUs <= 0L)
                return;

            bool allStaticClips = proj.VideoClips.All(vc => vc.Clip.IsStatic || vc.Clip.FrameImagePath is not null);
            bool isCompositeProxy = false;
            if (!allStaticClips || proj.AudioClips.Any(a => !a.Clip.IsSilenceSpacer))
            {
                var (videoPath, proxyFlag) = await ViewModel.GetEffectivePlayableVideoForPreviewAsync(ct);
                if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
                    return;

                bool opened = await EnsurePlayerOpenedForVideoAsync(videoPath, ct);
                if (!opened || ct.IsCancellationRequested || _player == null)
                    return;
                isCompositeProxy = proxyFlag;
            }

            HoverLoupeCard.IsVisible = false;

            long startEffUs = ViewModel.PlayheadEffectiveUs;
            // 仅当播放头确实停在“最后 1 帧”上（后面已无新帧可播）时从头重播；停在倒数第 2 帧及之前均精准播放剩余尾帧
            var slices = proj.ComputeEffectiveFrameSlices(
                ViewModel.GetCachedTimelineFrameStartUs(),
                ViewModel.TotalDurationUs,
                ViewModel.EffectiveTimelineFps);
            long lastFrameStartUs = slices.Count > 0
                ? slices[^1].TimelineStartUs
                : Math.Max(0L, effectiveTotalUs - 35_000L);
            bool wrappedToStart = false;
            if (!ViewModel.HasUserMovedPlayheadSinceOpen)
            {
                startEffUs = 0L;
                wrappedToStart = ViewModel.PlayheadEffectiveUs > 2_000L;
                ViewModel.MarkPlayheadMovedByUser();
            }
            // 留出 2ms 容器时间基舍入容差：停在最后 1 帧上时从头重播；倒数第 2 帧及之前（>=16ms 余量）精准播完剩余尾帧
            else if (startEffUs >= Math.Max(0L, lastFrameStartUs - 2_000L))
            {
                startEffUs = 0L;
                wrappedToStart = true;
            }

            if (isCompositeProxy && _player != null)
            {
                // 路线 1 后台智能预览代理：单文件 60fps D3D11 硬解顺序直出，零切缝 Seek、零卡顿、音画与成品 100% 一致
                _isPlayingCompositeProxy = true;
                _player.IsLooping = ViewModel.IsLoopPlaybackEnabled;
                _player.SetLoopRange(null, null);
                _player.IsMuted = ViewModel.IsMuted || ViewModel.DraftRemoveAudio;
                _player.Volume = Math.Clamp(ViewModel.DraftVolumePercent / 100.0, 0.0, 2.0);

                // 允许时间基舍入，但不能从前一帧或后一帧起播。
                long curPlayerUs = Math.Max(0L, _player.Position.Ticks / 10L);
                bool needSeek = wrappedToStart ||
                                _player.State == VideoPlaybackState.Ended ||
                                Math.Abs(curPlayerUs - startEffUs) > 1_000L;
                if (needSeek)
                {
                    await _player.SeekAsync(TimeSpan.FromTicks(Math.Max(0L, startEffUs) * 10L), exact: true, ct);
                    if (ct.IsCancellationRequested)
                        return;
                }

                SwitchToVideoMonitorSurface(resetTransform: false);
                ViewModel.IsTimelinePlaying = true;
                _player.Play();
                return;
            }

            _isPlayingCompositeProxy = false;
            SyncPlayerLoopAndAudio();
            ViewModel.IsTimelinePlaying = true;
            await StartPlaybackAtEffectiveUsAsync(startEffUs, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogService.Warn($"EditPage D3D11 playback start failed: {ex.Message}", source: LivePhotoBox.Models.LogSource.UI);
            StopStaticClipPlaybackTimer();
            VideoHostContainer.IsVisible = false;
            StagePhotoViewer.IsVisible = true;
            ViewModel.IsTimelinePlaying = false;
        }
    }

    private async Task StartPlaybackAtEffectiveUsAsync(long effectiveUs, CancellationToken ct)
    {
        var proj = ViewModel.CurrentTimelineProjection;
        if (proj.VideoClips.Count == 0)
            return;

        StopStaticClipPlaybackTimer();
        long clampedEffUs = Math.Clamp(effectiveUs, 0L, Math.Max(0L, proj.EffectiveVideoDurationUs));

        int clipIndex = proj.VideoClips.Count - 1;
        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            if (clampedEffUs < proj.VideoClips[i].TimelineEndUs || i == proj.VideoClips.Count - 1)
            {
                clipIndex = i;
                break;
            }
        }

        _activePlayingClipIndex = clipIndex;
        var pc = proj.VideoClips[clipIndex];
        long localOffsetUs = Math.Clamp(clampedEffUs - pc.TimelineStartUs, 0L, pc.DurationUs);

        UpdateRealtimeAudioForEffectiveUs(clampedEffUs);
        ViewModel.UpdateEffectivePlaybackPosition(clampedEffUs);
        TimelineControl.SyncPlaybackVisual(TimeSpan.FromTicks(clampedEffUs * 10L));

        if (pc.Clip.IsStatic || pc.Clip.FrameImagePath is not null)
        {
            if (_player?.State == VideoPlaybackState.Playing)
                _player.Pause();
            VideoHostContainer.IsVisible = false;
            StagePhotoViewer.IsVisible = true;
            ViewModel.SeekEffectiveTimelineUs(clampedEffUs, emitPreview: true);

            _allPictures = proj.VideoClips.All(p => p.Clip.IsStatic || p.Clip.FrameImagePath != null);
            _staticClipPlaybackStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            _staticClipPlaybackStartEffectiveUs = clampedEffUs;
            _staticClipPlaybackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _staticClipPlaybackTimer.Tick += OnStaticClipPlaybackTick;
            _staticClipPlaybackTimer.Start();
            return;
        }

        if (_player == null)
            return;

        long srcPosUs = Math.Clamp(pc.Clip.SourceStartUs + localOffsetUs, pc.Clip.SourceStartUs, Math.Max(pc.Clip.SourceStartUs, pc.Clip.SourceEndUs - 1L));
        // 单段且未修改时直接交由底层循环；多段或裁边时由虚拟时间轴调度器接管无缝切段
        _player.IsLooping = proj.VideoClips.Count == 1 && ViewModel.IsLoopPlaybackEnabled &&
                            pc.Clip.SourceStartUs == 0L && Math.Abs(pc.Clip.SourceEndUs - pc.Clip.SourceDurationUs) <= 2_000L;
        _player.SetLoopRange(null, null);

        long curPlayerUs = Math.Max(0L, _player.Position.Ticks / 10L);
        bool needSeek = _player.State == VideoPlaybackState.Ended ||
                        Math.Abs(curPlayerUs - srcPosUs) > (ViewModel.IsFrameGridMode ? 1_000L : 45_000L);
        if (needSeek)
        {
            await _player.SeekAsync(TimeSpan.FromTicks(Math.Max(0L, srcPosUs) * 10L), exact: true, ct);
            if (ct.IsCancellationRequested || !ViewModel.IsTimelinePlaying)
                return;
        }

        SwitchToVideoMonitorSurface(resetTransform: false);
        _player.Play();
    }

    private void OnStaticClipPlaybackTick(object? sender, EventArgs e)
    {
        if (!ViewModel.IsTimelinePlaying)
        {
            StopStaticClipPlaybackTimer();
            return;
        }

        var proj = ViewModel.CurrentTimelineProjection;
        if (_activePlayingClipIndex < 0 || _activePlayingClipIndex >= proj.VideoClips.Count)
        {
            PauseIfPlaying();
            return;
        }

        var pc = proj.VideoClips[_activePlayingClipIndex];
        double elapsedSec = (System.Diagnostics.Stopwatch.GetTimestamp() - _staticClipPlaybackStartTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
        long nextEffUs = _staticClipPlaybackStartEffectiveUs + (long)Math.Round(elapsedSec * 1_000_000.0);

        // Keep a single clock across pictures. Restarting at every boundary accumulates
        // up to one dispatcher interval per picture, especially at 24 and 60 fps.
        if (_allPictures && proj.EffectiveVideoDurationUs > 0)
        {
            if (nextEffUs >= proj.EffectiveVideoDurationUs)
            {
                if (!ViewModel.IsLoopPlaybackEnabled)
                {
                    StopStaticClipPlaybackTimer();
                    FinishPlaybackAtLastFrame();
                    return;
                }
                nextEffUs %= proj.EffectiveVideoDurationUs;
            }
            if ((nextEffUs < pc.TimelineStartUs || nextEffUs >= pc.TimelineEndUs) &&
                proj.MapTimelineToSource(nextEffUs, ViewModel.GetCachedTimelineFrameStartUs(), ViewModel.TotalDurationUs) is { } frame)
            {
                _activePlayingClipIndex = frame.ClipIndex;
                UpdateRealtimeAudioForEffectiveUs(nextEffUs);
                ViewModel.SeekEffectiveTimelineUs(nextEffUs, emitPreview: true);
            }
        }
        else if (nextEffUs >= pc.TimelineEndUs)
        {
            StopStaticClipPlaybackTimer();
            _ = AdvanceToNextClipOrFinishAsync(_activePlayingClipIndex + 1);
            return;
        }

        ViewModel.UpdateEffectivePlaybackPosition(nextEffUs);
        TimelineControl.SyncPlaybackVisual(TimeSpan.FromTicks(nextEffUs * 10L));
    }

    private async Task AdvanceToNextClipOrFinishAsync(int nextClipIndex)
    {
        if (_isAdvancingClipSegment || !ViewModel.IsTimelinePlaying)
            return;

        _isAdvancingClipSegment = true;
        try
        {
            var proj = ViewModel.CurrentTimelineProjection;
            if (nextClipIndex < proj.VideoClips.Count)
            {
                await StartPlaybackAtEffectiveUsAsync(proj.VideoClips[nextClipIndex].TimelineStartUs, _playStartCts?.Token ?? CancellationToken.None);
            }
            else if (ViewModel.IsLoopPlaybackEnabled && proj.VideoClips.Count > 0)
            {
                await StartPlaybackAtEffectiveUsAsync(0L, _playStartCts?.Token ?? CancellationToken.None);
            }
            else
            {
                // 播放自然结束（非循环）：指针精准吸附到最后一帧，不滞留在前几帧
                FinishPlaybackAtLastFrame();
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isAdvancingClipSegment = false;
        }
    }

    private void FinishPlaybackAtLastFrame()
    {
        bool wasProxy = _isPlayingCompositeProxy;
        _playStartCts?.Cancel();
        StopStaticClipPlaybackTimer();
        _isAdvancingClipSegment = false;
        _isPlayingCompositeProxy = false;
        if (_player is { State: VideoPlaybackState.Playing })
            _player.Pause();

        // 因为 C++ 已等完尾帧显示时长且 C# 已零节流 1:1 上报每一帧，此时读取最新帧 PTS 并按最近帧起点对齐（消除 1/90000 舍入差 1us 误退回上一帧）
        long finalUs = Math.Max(0L, ViewModel.PlayheadEffectiveUs);
        if (wasProxy && _player != null)
        {
            long playerPosUs = Math.Max(0L, _player.Position.Ticks / 10L);
            if (playerPosUs > finalUs)
                finalUs = playerPosUs;
        }
        ViewModel.IsTimelinePlaying = false;
        TimelineControl.ClearPlaybackVisual();
        ViewModel.SeekEffectiveTimelineUs(finalUs, emitPreview: false, snapToFrameBoundary: true, snapToNearestFrameStart: true);
    }

    private void SyncPlayerLoopAndAudio()
    {
        if (_player == null) return;
        UpdateRealtimeAudioForEffectiveUs(ViewModel.PlayheadEffectiveUs);
    }

    private void UpdateRealtimeAudioForEffectiveUs(long effectiveUs)
    {
        if (_player == null) return;
        bool isProxyLoaded = _isPlayingCompositeProxy ||
                             (ViewModel.TryGetCachedCompositeProxyPath(out string? cachedProxy) &&
                              !string.IsNullOrWhiteSpace(cachedProxy) &&
                              string.Equals(_loadedPlayerVideoPath, cachedProxy, StringComparison.OrdinalIgnoreCase));
        if (isProxyLoaded)
        {
            bool shouldMuteProxy = ViewModel.IsMuted || ViewModel.DraftRemoveAudio;
            if (_player.IsMuted != shouldMuteProxy)
                _player.IsMuted = shouldMuteProxy;
            _player.Volume = Math.Clamp(ViewModel.DraftVolumePercent / 100.0, 0.0, 2.0);
            return;
        }

        var audioClip = ViewModel.CurrentTimelineProjection.FindAudioClipAt(effectiveUs);
        bool clipMuted = audioClip is null || audioClip.Value.Clip.IsMuted || audioClip.Value.Clip.IsSilenceSpacer;
        bool shouldMute = ViewModel.IsMuted || ViewModel.DraftRemoveAudio || (ViewModel.HasAudioTrack && clipMuted);
        if (_player.IsMuted != shouldMute)
            _player.IsMuted = shouldMute;

        double clipVol = audioClip.HasValue ? (audioClip.Value.Clip.VolumePercent / 100.0) : 1.0;
        _player.Volume = Math.Clamp((ViewModel.DraftVolumePercent / 100.0) * clipVol, 0.0, 2.0);
    }

    private void UpdateRealtimeMutedAudioSpanState(long positionUs) =>
        UpdateRealtimeAudioForEffectiveUs(positionUs);

    private async Task EnsureVideoSurfaceAsync(CancellationToken ct = default)
    {
        if (_videoSurfaceChecked && (_player != null || !_videoSurfaceSupported))
            return;

        if (VisualRoot == null)
            return;

        TeardownPlayerAndSurface();

        var surface = new D3D11VideoControl
        {
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Stretch
        };
        surface.ScaleChanged += scale =>
            UiDispatcher.Instance.Post(() =>
            {
                if (IsVideoMonitorActive)
                    ViewModel.CanvasZoomScale = scale;
            });
        _videoSurface = surface;
        VideoHostContainer.Child = surface;

        D3D11SurfaceCapabilities caps = await surface.SurfaceReadyTask.WaitAsync(ct);
        if (!ReferenceEquals(_videoSurface, surface) || ct.IsCancellationRequested)
            return;

        _videoSurfaceChecked = true;
        _videoSurfaceSupported = caps.IsSupported;
        if (!caps.IsSupported)
            return;

        _player = new NativeD3D11VideoPlayer(
            adapterLuid: caps.AdapterLuid,
            headless: false,
            preferNtHandle: caps.PreferNtHandle,
            preferKeyedMutex: caps.PreferKeyedMutex);
        _player.PositionChanged += OnPlayerPositionChanged;
        _player.StateChanged += OnPlayerStateChanged;
        surface.Player = _player;
    }

    private void TeardownPlayerAndSurface()
    {
        _loadedPlayerVideoPath = null;
        _videoSurfaceChecked = false;
        _videoSurfaceSupported = false;

        if (_videoSurface != null)
        {
            _videoSurface.Player = null;
            _videoSurface = null;
        }
        VideoHostContainer.Child = null;
        VideoHostContainer.IsVisible = false;
        StagePhotoViewer.IsVisible = true;

        if (_player != null)
        {
            _player.PositionChanged -= OnPlayerPositionChanged;
            _player.StateChanged -= OnPlayerStateChanged;
            _player.Dispose();
            _player = null;
        }
    }

    private void OnPlayerPositionChanged(object? sender, TimeSpan pos)
    {
        UiDispatcher.Instance.Post(() =>
        {
            if (!ViewModel.IsTimelinePlaying || _isAdvancingClipSegment) return;

            if (_isPlayingCompositeProxy)
            {
                long proxyUs = Math.Max(0L, pos.Ticks / 10L);
                ViewModel.UpdateEffectivePlaybackPosition(proxyUs);
                TimelineControl.SyncPlaybackVisual(pos);
                return;
            }

            var proj = ViewModel.CurrentTimelineProjection;
            if (_activePlayingClipIndex < 0 || _activePlayingClipIndex >= proj.VideoClips.Count)
                return;

            var pc = proj.VideoClips[_activePlayingClipIndex];
            if (pc.Clip.IsStatic || pc.Clip.FrameImagePath is not null)
                return;

            long srcPosUs = Math.Max(0L, pos.Ticks / 10L);
            // 仅在后面还有下一段（或非单段原长）时提前切换下一段；最后一段自然播完到尾帧触发 Ended，避免提前截断
            bool hasNextClip = _activePlayingClipIndex < proj.VideoClips.Count - 1;
            bool isTrimmedEnd = pc.Clip.SourceEndUs < pc.Clip.SourceDurationUs - 25_000L;
            if ((hasNextClip || isTrimmedEnd) && srcPosUs >= pc.Clip.SourceEndUs - 16_000L)
            {
                _ = AdvanceToNextClipOrFinishAsync(_activePlayingClipIndex + 1);
                return;
            }

            long localOffsetUs = Math.Clamp(srcPosUs - pc.Clip.SourceStartUs, 0L, pc.DurationUs);
            long effUs = pc.TimelineStartUs + localOffsetUs;

            UpdateRealtimeAudioForEffectiveUs(effUs);
            ViewModel.UpdateEffectivePlaybackPosition(effUs);
            TimelineControl.SyncPlaybackVisual(TimeSpan.FromTicks(effUs * 10L));
        });
    }

    private async Task SkipDeletedPlaybackSegmentAsync(long skipTargetUs, long effectiveEndUs)
    {
        if (_player == null || _isSkippingDeletedSegment)
            return;

        _isSkippingDeletedSegment = true;
        try
        {
            if (effectiveEndUs > 0 && skipTargetUs >= effectiveEndUs - 15_000L)
            {
                if (ViewModel.IsLoopPlaybackEnabled)
                {
                    long loopStartUs = ViewModel.HasTrimDraft ? ViewModel.EffectiveTrimStartUs : 0L;
                    if (TimelineInteractionStateMachine.TryResolveDeletedPlaybackSkipUs(
                            loopStartUs,
                            ViewModel.GetCachedTimelineFrameStartUs(),
                            ViewModel.TotalDurationUs,
                            effectiveEndUs,
                            ViewModel.CurrentDraft.DeletedFrameIndices,
                            out long firstValidUs))
                    {
                        loopStartUs = firstValidUs;
                    }
                    TimeSpan loopPos = TimeSpan.FromTicks(Math.Max(0L, loopStartUs) * 10L);
                    await _player.SeekAsync(loopPos, exact: true);
                    ViewModel.UpdatePlaybackClock(loopPos, _player.Duration);
                    TimelineControl.SyncPlaybackVisual(loopPos);
                }
                else
                {
                    PauseIfPlaying();
                }
                return;
            }

            TimeSpan nextPos = TimeSpan.FromTicks(Math.Max(0L, skipTargetUs) * 10L);
            await _player.SeekAsync(nextPos, exact: true);
            if (ViewModel.IsTimelinePlaying && _player != null)
            {
                ViewModel.UpdatePlaybackClock(nextPos, _player.Duration);
                TimelineControl.SyncPlaybackVisual(nextPos);
            }
        }
        catch { }
        finally
        {
            _isSkippingDeletedSegment = false;
        }
    }

    private void OnTimelineHoverLoupeChanged(TimelineHoverLoupeInfo? info)
    {
        _activeHoverLoupe = info;
        RefreshHoverLoupeVisual();
    }

    private void OnFilmstripUpdatedForLoupe()
    {
        if (_activeHoverLoupe.HasValue)
            UiDispatcher.Instance.Post(RefreshHoverLoupeVisual);
    }

    private readonly Dictionary<string, global::Avalonia.Media.Imaging.Bitmap?> _loupeExternalCache = new(StringComparer.OrdinalIgnoreCase);

    private void ClearHoverLoupeImage()
    {
        HoverLoupeCard.IsVisible = false;
        HoverLoupeImage.Source = null;
        _hoverLoupeLease?.Dispose();
        _hoverLoupeLease = null;
    }

    private void RefreshHoverLoupeVisual()
    {
        if (_activeHoverLoupe is not { } info || ViewModel.IsTimelinePlaying || !ViewModel.HasTimelineFrames)
        {
            ClearHoverLoupeImage();
            return;
        }

        global::Avalonia.Media.Imaging.Bitmap? overrideBmp = null;
        if (!string.IsNullOrWhiteSpace(info.OverrideImagePath))
        {
            string key = info.OverrideImagePath;
            if (!_loupeExternalCache.TryGetValue(key, out overrideBmp))
            {
                _loupeExternalCache[key] = null;
                int expectedGen = _loupeExternalGen;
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
                                if (expectedGen != _loupeExternalGen)
                                {
                                    decoded.Bitmap.Dispose();
                                    return;
                                }
                                if (_loupeExternalCache.Count > 32)
                                {
                                    // Detach live Image.Source BEFORE disposing cached bitmaps to prevent RenderThread UAF.
                                    if (HoverLoupeImage.Source is global::Avalonia.Media.Imaging.Bitmap currentSrc &&
                                        _loupeExternalCache.Values.Any(v => ReferenceEquals(v, currentSrc)))
                                    {
                                        HoverLoupeImage.Source = null;
                                    }
                                    foreach (var kv in _loupeExternalCache) kv.Value?.Dispose();
                                    _loupeExternalCache.Clear();
                                }
                                if (_loupeExternalCache.TryGetValue(capturedPath, out var prev))
                                {
                                    if (ReferenceEquals(HoverLoupeImage.Source, prev))
                                        HoverLoupeImage.Source = null;
                                    prev?.Dispose();
                                }
                                _loupeExternalCache[capturedPath] = decoded.Bitmap;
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
            var lease = ViewModel.FrameCache.TryAcquireFilmstripBitmapOrNearest(info.FrameIndex, out bool isExactHit, maxFallbackDistance: 6);
            if (lease == null)
            {
                ViewModel.FrameCache.RequestFilmstripIndices([info.FrameIndex]);
                ClearHoverLoupeImage();
                return;
            }

            if (!isExactHit)
                ViewModel.FrameCache.RequestFilmstripIndices([info.FrameIndex]);

            var previous = _hoverLoupeLease;
            _hoverLoupeLease = lease;
            HoverLoupeImage.Source = lease.Bitmap;
            previous?.Dispose();
        }
        HoverLoupeCaptionText.Text = info.Caption;
        if (!string.IsNullOrWhiteSpace(info.BadgeText))
        {
            HoverLoupeBadgeText.Text = info.BadgeText;
            HoverLoupeBadgeBorder.Background = info.IsDeletedBadge
                ? global::Avalonia.Media.Brushes.Firebrick
                : global::Avalonia.Media.SolidColorBrush.Parse("#CC1A1A1A");
            HoverLoupeBadgeBorder.IsVisible = true;
        }
        else
        {
            HoverLoupeBadgeBorder.IsVisible = false;
        }

        double stageW = StageCardBorder.Bounds.Width > 160.0 ? StageCardBorder.Bounds.Width : 480.0;
        _hoverLoupeTranslate.X = Math.Clamp(info.ViewportX - 68.0, 10.0, Math.Max(10.0, stageW - 146.0));
        HoverLoupeCard.IsVisible = true;
    }

    private void OnPlayerStateChanged(object? sender, VideoPlaybackState state)
    {
        UiDispatcher.Instance.Post(() =>
        {
            if (state == VideoPlaybackState.Ended && ViewModel.IsTimelinePlaying && !_isAdvancingClipSegment)
            {
                if (_isPlayingCompositeProxy)
                    FinishPlaybackAtLastFrame();
                else
                    _ = AdvanceToNextClipOrFinishAsync(_activePlayingClipIndex + 1);
            }
        });
    }

    private void OnStagePrevFrameClicked(object? sender, RoutedEventArgs e)
    {
        PauseIfPlaying();
        ViewModel.StepEffectiveFrame(-1);
    }

    private void OnStageNextFrameClicked(object? sender, RoutedEventArgs e)
    {
        PauseIfPlaying();
        ViewModel.StepEffectiveFrame(1);
    }

    private void OnStagePlayPauseClicked(object? sender, RoutedEventArgs e) => OnTimelinePlayPauseRequested();

    private void OnStageLoopToggled(object? sender, RoutedEventArgs e)
    {
        SyncPlayerLoopAndAudio();
        UpdateStageTransportIcons();
    }

    // ══════════════════════════════════════════════════════════════
    //  UI 事件（快捷样本 / 对比原图 / 画布缩放 / 音量滑块）
    // ══════════════════════════════════════════════════════════════

    private void ZoomOutActiveStage()
    {
        if (IsVideoMonitorActive) _videoSurface!.ZoomOut();
        else StagePhotoViewer.ZoomOut();
    }

    private void ResetActiveStageZoom()
    {
        if (IsVideoMonitorActive) _videoSurface!.ResetToFit();
        else StagePhotoViewer.ResetToFit();
    }

    private void ZoomInActiveStage()
    {
        if (IsVideoMonitorActive) _videoSurface!.ZoomIn();
        else StagePhotoViewer.ZoomIn();
    }

    private async void OnQuickSampleSelected(object? sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (QuickSamplesList.SelectedItem is not PocSampleItem sample)
                return;
            QuickSamplesButton.Flyout?.Hide();
            QuickSamplesList.SelectedItem = null;
            await ViewModel.OpenFilesAsync([sample.SourcePath]);
        }
        catch (Exception ex)
        {
            LogService.Warn($"Open quick sample failed: {ex.Message}", source: LogSource.UI);
        }
    }

    private async void OnLoadFirstSampleClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (ViewModel.QuickSamples.Count > 0)
                await ViewModel.OpenFilesAsync([ViewModel.QuickSamples[0].SourcePath]);
        }
        catch (Exception ex)
        {
            LogService.Warn($"Load first sample failed: {ex.Message}", source: LogSource.UI);
        }
    }

    private void OnDiagnosticDismissClicked(object? sender, RoutedEventArgs e) =>
        DiagnosticBadgeButton.Flyout?.Hide();

    private void OnComparePressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(CompareOriginalButton).Properties.IsLeftButtonPressed)
            BeginCompare();
    }

    private void OnCompareReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Left)
            ViewModel.EndCompareOriginalCover();
    }

    private void OnCompareKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (e.RoutedEvent == KeyDownEvent) BeginCompare();
        else ViewModel.EndCompareOriginalCover();
        e.Handled = true;
    }

    private void BeginCompare()
    {
        if (ViewModel.IsComparingOriginalCover) return;
        PauseIfPlaying();
        ViewModel.BeginCompareOriginalCover();
    }

    private void OnCanvasZoomOutClicked(object? sender, RoutedEventArgs e) => ZoomOutActiveStage();
    private void OnCanvasZoomResetClicked(object? sender, RoutedEventArgs e) => ResetActiveStageZoom();
    private void OnCanvasZoomInClicked(object? sender, RoutedEventArgs e) => ZoomInActiveStage();

    private void SetSlotDropHighlight(Border slotBorder, bool highlighted)
    {
        if (highlighted)
        {
            slotBorder.BorderBrush = LpbSystemAccent.ResolveAccentBrush(this);
            slotBorder.Background = this.TryFindResource("LpbAccentSoftBrush", ActualThemeVariant, out var bg) && bg is IBrush soft
                ? soft
                : Brushes.Transparent;
        }
        else
        {
            slotBorder.BorderBrush = Brushes.Transparent;
            slotBorder.Background = Brushes.Transparent;
        }
    }

    private void ClearDropHint()
    {
        DropHint.IsVisible = false;
        SetSlotDropHighlight(CoverSlotDropBorder, false);
        SetSlotDropHighlight(VideoSlotDropBorder, false);
    }

    private enum DropOperation { None, Open, Cover, Motion, Insert }

    private void HandleEditorDrag(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles()?.Select(i => i.TryGetLocalPath()).OfType<string>().ToArray();
        if (files is not { Length: > 0 }) return;
        bool zh = LocalizationService.Instance.IsChineseUi;
        bool images = files.All(f => EditViewModel.IsSupportedImageExtension(Path.GetExtension(f)));
        bool video = files.Length == 1 && EditViewModel.IsSupportedVideoExtension(Path.GetExtension(files[0]));
        bool cover = images && files.Length == 1;
        bool motion = video || (images && files.Length > 1);
        bool insert = ViewModel.HasEffectiveMotionVideo && (video || images);
        var op = DropOperation.None;
        if (sender == StageCardBorder)
        {
            if (!ViewModel.HasDocument || (!motion && !cover)) op = DropOperation.Open;
            else
            {
                double fraction = e.GetPosition(StageCardBorder).Y / Math.Max(1, StageCardBorder.Bounds.Height);
                op = fraction > 0.78 ? DropOperation.Open : insert && fraction > 0.5
                    ? DropOperation.Insert : cover ? DropOperation.Cover : DropOperation.Motion;
            }
        }
        else if (sender == CoverSlotDropBorder && cover) op = DropOperation.Cover;
        else if (sender == VideoSlotDropBorder && motion) op = DropOperation.Motion;
        if (ViewModel.IsExportInProgress || ViewModel.IsOpeningMedia) op = DropOperation.None;
        e.Handled = true;
        e.DragEffects = op == DropOperation.None ? DragDropEffects.None : DragDropEffects.Copy;
        if (e.RoutedEvent == DragDrop.DropEvent)
        {
            ClearDropHint();
            if (op == DropOperation.None) return;
            PauseIfPlaying();
            switch (op)
            {
                case DropOperation.Open: _ = ViewModel.OpenFilesAsync(files); break;
                case DropOperation.Cover: _ = ViewModel.SetCoverPhotoFromSlotAsync(files[0]); break;
                case DropOperation.Motion:
                    if (video) _ = ViewModel.SetMotionVideoFromSlotAsync(files[0]);
                    else _ = ViewModel.ApplyImageMotionAsync(files);
                    break;
                case DropOperation.Insert:
                    if (video) _ = ViewModel.InsertVideoAtAsync(files[0], ViewModel.PlayheadEffectiveUs);
                    else ViewModel.InsertImagesAtTime(files, ViewModel.PlayheadEffectiveUs);
                    break;
            }
            return;
        }
        SetSlotDropHighlight(CoverSlotDropBorder, op == DropOperation.Cover);
        SetSlotDropHighlight(VideoSlotDropBorder, op == DropOperation.Motion);
        DropHintText.Text = op switch
        {
            DropOperation.Cover => zh ? "只换封面" : "Set cover only",
            DropOperation.Motion => zh ? "替换整段动态，保留封面" : "Replace motion, keep cover",
            DropOperation.Insert => zh ? "在播放头插入" : "Insert at playhead",
            DropOperation.Open when !ViewModel.HasDocument && images && files.Length > 1 =>
                zh ? $"用 {files.Length} 张图片制作" : $"Create from {files.Length} images",
            DropOperation.Open => zh ? "打开作品" : "Open media",
            _ => zh ? "此处无法放入这些素材" : "Cannot drop these files here"
        };
        if (sender == StageCardBorder && ViewModel.HasDocument && (motion || cover))
            DropHintText.Text += insert
                ? (zh ? "\n上方替换 · 中下方插入 · 底部另开" : "\nTop: replace · Lower middle: insert · Bottom: open")
                : (zh ? "\n底部另开作品" : "\nDrop at bottom to open separately");
        DropHint.IsVisible = true;
    }
}
