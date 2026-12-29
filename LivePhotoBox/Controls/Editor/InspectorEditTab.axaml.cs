using System;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Controls.Editor;

/// <summary>
/// 检查器「编辑」标签页：封装封面/视频槽位高亮反馈与 100% 本地化的播放帧率浮层交互。
/// </summary>
public partial class InspectorEditTab : UserControl
{
    private EditViewModel? _vm;
    private bool _syncingRateFields;
    private double _pendingRate;
    private EditDraftState? _rateDraft;

    public InspectorEditTab()
    {
        InitializeComponent();
        PlaybackRateButton.SizeChanged += OnPlaybackRateSizeChanged;
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    public Border CoverSlotDropTarget => CoverSlotDropBorder;

    public Border VideoSlotDropTarget => VideoSlotDropBorder;

    public void SetCoverSlotDropHighlight(bool highlighted) =>
        SetSlotDropHighlight(CoverSlotDropBorder, highlighted);

    public void SetVideoSlotDropHighlight(bool highlighted) =>
        SetSlotDropHighlight(VideoSlotDropBorder, highlighted);

    public void CloseTransientEditors()
    {
        PlaybackRateButton.Flyout?.Hide();
        _rateDraft = null;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        RebindViewModel(DataContext as EditViewModel);
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        RebindViewModel(DataContext as EditViewModel);
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        CloseTransientEditors();
        RebindViewModel(null);
    }

    private void RebindViewModel(EditViewModel? next)
    {
        if (ReferenceEquals(_vm, next))
            return;

        if (_vm != null)
            _vm.PropertyChanged -= OnViewModelPropertyChanged;

        _vm = next;

        if (_vm != null)
            _vm.PropertyChanged += OnViewModelPropertyChanged;

        CloseTransientEditors();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_rateDraft == null)
            return;

        if (e.PropertyName is nameof(EditViewModel.CurrentDocument) ||
            (e.PropertyName == nameof(EditViewModel.HasEffectiveMotionVideo) && _vm is { HasEffectiveMotionVideo: false }) ||
            (e.PropertyName == nameof(EditViewModel.IsEditTabVisible) && _vm is { IsEditTabVisible: false }))
        {
            CloseTransientEditors();
        }
    }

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

    private void OnPlaybackRateSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        // Center the visible border on the button. The flyout shadow sits outside it.
        const double chrome = 2 * (12 + 1); // FlyoutPresenter padding and border
        if (PlaybackRateButton.Flyout is Flyout { Content: Control panel })
            panel.Width = Math.Max(196, e.NewSize.Width - chrome);
    }

    private void OnPlaybackRateOpened(object? sender, EventArgs e)
    {
        if (DataContext is not EditViewModel vm)
            return;

        vm.RequestStopPlayback();
        _rateDraft = vm.DraftStore.CurrentDraft;
        _syncingRateFields = true;
        PlaybackFpsBox.Text = vm.Timing.PlaybackRate.ToString("0.###", CultureInfo.CurrentCulture);
        PlaybackSecondsBox.Text = (vm.Timeline.EffectiveTimelineDurationUs / 1e6).ToString("0.###", CultureInfo.CurrentCulture);
        _syncingRateFields = false;
        UpdateRateImpact(0);
    }

    private void OnPlaybackRateClosed(object? sender, EventArgs e) => _rateDraft = null;

    private void OnRatePreset(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Content: string preset })
            return;

        PlaybackFpsBox.Text = preset;
        ReadRateInput(PlaybackFpsBox);
    }

    private void OnRateInput(object? sender, TextChangingEventArgs e)
    {
        if (!_syncingRateFields && _rateDraft != null && sender is TextBox field)
            ReadRateInput(field);
    }

    private void ReadRateInput(TextBox field)
    {
        if (DataContext is not EditViewModel vm)
            return;

        bool fromSeconds = field == PlaybackSecondsBox;
        int count = vm.Timing.PlaybackPictureCount;
        if (!double.TryParse(field.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double number) &&
            !double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
        {
            number = 0;
        }

        double rate = fromSeconds && number > 0 ? count / number : number;
        _syncingRateFields = true;
        TextBox other = fromSeconds ? PlaybackFpsBox : PlaybackSecondsBox;
        other.Text = rate is >= 0.1 and <= 1000 && number > 0
            ? (count / number).ToString("0.###", CultureInfo.CurrentCulture)
            : string.Empty;
        _syncingRateFields = false;
        UpdateRateImpact(rate, edited: true);
    }

    private void UpdateRateImpact(double rate, bool edited = false)
    {
        _pendingRate = rate;
        if (DataContext is not EditViewModel vm)
        {
            RateApply.IsEnabled = false;
            RateImpact.IsVisible = false;
            return;
        }

        RateApply.IsEnabled = rate is >= 0.1 and <= 1000 && !vm.Output.IsExportInProgress;
        if (!RateApply.IsEnabled)
        {
            RateImpact.IsVisible = edited;
            RateImpact.Text = ResourceService.GetString("EditPage_RateInvalidRange");
            return;
        }

        RateImpact.IsVisible = true;
        double before = vm.Timeline.EffectiveTimelineDurationUs / 1e6;
        double after = vm.Timing.PlaybackPictureCount / rate;
        string impact = ResourceService.Format("EditPage_RateImpactDurationFmt", before, after);
        if (vm.Timeline.HasEditableTimelineAudio && !vm.Timeline.DraftRemoveAudio)
            impact += Environment.NewLine + ResourceService.GetString("EditPage_RateImpactAudioNote");
        RateImpact.Text = impact;
    }

    private void OnRateCancel(object? sender, RoutedEventArgs e) => PlaybackRateButton.Flyout?.Hide();

    private void OnRateKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        OnRateApply(sender, e);
    }

    private void OnRateApply(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not EditViewModel vm)
            return;

        if (!RateApply.IsEnabled ||
            !ReferenceEquals(vm.DraftStore.CurrentDraft, _rateDraft) ||
            !vm.Timing.SetPlaybackRateCommand.CanExecute(_pendingRate))
        {
            return;
        }

        PlaybackRateButton.Flyout?.Hide();
        vm.Timing.SetPlaybackRateCommand.Execute(_pendingRate);
    }
}
