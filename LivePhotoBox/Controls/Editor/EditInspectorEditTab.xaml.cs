/*
 * EditInspectorEditTab.xaml.cs
 *
 * 检查器 Tab 0（剪辑）：素材管理、画面方向、片段裁剪反馈与导出音频。
 * 维护导出音量滑块与 ViewModel.DraftVolumePercent 的双向防回环同步。
 */

using System;
using System.ComponentModel;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace LivePhotoBox.Controls.Editor;

public sealed partial class EditInspectorEditTab : UserControl
{
    private readonly PointerEventHandler _exportVolumeSliderPointerReleasedHandler;
    private bool _isLoaded;
    private bool _isSubscribed;
    private bool _isSyncingExportVolumeSlider;
    private bool _hasPendingVolumeCommit;

    public EditViewModel ViewModel => AppViewModel.Instance.Edit;

    public EditInspectorEditTab()
    {
        _exportVolumeSliderPointerReleasedHandler = OnExportVolumeSliderPointerReleased;
        _isSyncingExportVolumeSlider = true;
        InitializeComponent();
        _isSyncingExportVolumeSlider = false;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public void SetCompactLayout(bool isCompact)
    {
        if (RootContentPanel is null)
            return;

        RootContentPanel.Padding = isCompact
            ? new Thickness(10, 10, 18, 14)
            : new Thickness(14, 12, 22, 16);
        RootContentPanel.Spacing = isCompact ? 12 : 16;
    }

    public void SyncExportVolumeSlider()
    {
        if (ExportVolumeSlider is null)
            return;

        int target = Math.Clamp(ViewModel.DraftVolumePercent, 0, 200);
        if ((int)Math.Round(ExportVolumeSlider.Value, MidpointRounding.AwayFromZero) == target)
            return;

        _isSyncingExportVolumeSlider = true;
        try
        {
            _hasPendingVolumeCommit = false;
            ExportVolumeSlider.Value = target;
        }
        finally
        {
            _isSyncingExportVolumeSlider = false;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        if (!_isSubscribed)
        {
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            ExportVolumeSlider.AddHandler(
                UIElement.PointerReleasedEvent,
                _exportVolumeSliderPointerReleasedHandler,
                handledEventsToo: true);
            _isSubscribed = true;
        }

        SyncExportVolumeSlider();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _hasPendingVolumeCommit = false;
        if (_isSubscribed)
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ExportVolumeSlider.RemoveHandler(
                UIElement.PointerReleasedEvent,
                _exportVolumeSliderPointerReleasedHandler);
            _isSubscribed = false;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(EditViewModel.DraftVolumePercent) or null or ""))
            return;

        if (DispatcherQueue is { HasThreadAccess: false } dispatcher)
            dispatcher.TryEnqueue(SyncExportVolumeSlider);
        else
            SyncExportVolumeSlider();
    }

    private void OnExportVolumeSliderValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_isLoaded || _isSyncingExportVolumeSlider)
            return;

        _hasPendingVolumeCommit = true;
        ViewModel.PreviewExportVolumePercent((int)Math.Round(e.NewValue, MidpointRounding.AwayFromZero));
    }

    private void OnExportVolumeSliderPointerReleased(object sender, PointerRoutedEventArgs e)
        => CommitPendingExportVolume();

    private void OnExportVolumeSliderPointerCaptureLost(object sender, PointerRoutedEventArgs e)
        => CommitPendingExportVolume();

    private void OnExportVolumeSliderKeyUp(object sender, KeyRoutedEventArgs e)
        => CommitPendingExportVolume();

    private void OnExportVolumeSliderLostFocus(object sender, RoutedEventArgs e)
        => CommitPendingExportVolume();

    private void CommitPendingExportVolume()
    {
        if (!_hasPendingVolumeCommit || !_isLoaded || _isSyncingExportVolumeSlider)
            return;

        _hasPendingVolumeCommit = false;
        ViewModel.CommitExportVolumePercent((int)Math.Round(ExportVolumeSlider.Value, MidpointRounding.AwayFromZero));
    }
}
