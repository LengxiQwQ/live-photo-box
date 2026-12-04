/*
 * EditInspectorEditTab.xaml.cs
 *
 * 检查器 Tab 0（剪辑）：素材管理、画面方向、片段裁剪反馈与导出音频。
 * 维护导出音量滑块与 ViewModel.DraftVolumePercent 的双向防回环同步。
 */

using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace LivePhotoBox.Controls.Editor;

public sealed partial class EditInspectorEditTab : UserControl
{
    private readonly PointerEventHandler _exportVolumeSliderPointerReleasedHandler;
    private string? _pendingCoverDropPath;
    private string? _pendingVideoDropPath;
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
            ? new Thickness(10, 8, 10, 12)
            : new Thickness(12, 10, 12, 14);
        RootContentPanel.Spacing = isCompact ? 10 : 14;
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
        _pendingCoverDropPath = null;
        _pendingVideoDropPath = null;
        SetSlotDropHighlight(CoverSlotContainer, false);
        SetSlotDropHighlight(VideoSlotContainer, false);
        CoverThumbHoverOverlay.Opacity = 0;
        VideoThumbHoverOverlay.Opacity = 0;
        if (_isSubscribed)
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ExportVolumeSlider.RemoveHandler(
                UIElement.PointerReleasedEvent,
                _exportVolumeSliderPointerReleasedHandler);
            _isSubscribed = false;
        }
    }

    private void OnCoverThumbPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (ReplaceCoverThumbButton.IsEnabled)
            CoverThumbHoverOverlay.Opacity = 1;
    }

    private void OnCoverThumbPointerExited(object sender, PointerRoutedEventArgs e)
    {
        CoverThumbHoverOverlay.Opacity = 0;
    }

    private void OnVideoThumbPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (ReplaceVideoThumbButton.IsEnabled)
            VideoThumbHoverOverlay.Opacity = 1;
    }

    private void OnVideoThumbPointerExited(object sender, PointerRoutedEventArgs e)
    {
        VideoThumbHoverOverlay.Opacity = 0;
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

    private async void CoverSlot_DragEnter(object sender, DragEventArgs e)
    {
        _pendingCoverDropPath = null;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            _pendingCoverDropPath = items
                .OfType<StorageFile>()
                .Select(f => f.Path)
                .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) &&
                                     EditOpenPipeline.IsSupportedImage(Path.GetExtension(p)));
        }
        catch
        {
            _pendingCoverDropPath = null;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void CoverSlot_DragOver(object sender, DragEventArgs e)
    {
        bool valid = !string.IsNullOrEmpty(_pendingCoverDropPath);
        e.AcceptedOperation = valid ? DataPackageOperation.Copy : DataPackageOperation.None;
        e.DragUIOverride.IsGlyphVisible = valid;
        e.DragUIOverride.IsCaptionVisible = false;
        SetSlotDropHighlight(CoverSlotContainer, valid);
        e.Handled = true;
    }

    private void CoverSlot_DragLeave(object sender, DragEventArgs e)
    {
        _pendingCoverDropPath = null;
        SetSlotDropHighlight(CoverSlotContainer, false);
        e.Handled = true;
    }

    private async void CoverSlot_Drop(object sender, DragEventArgs e)
    {
        SetSlotDropHighlight(CoverSlotContainer, false);
        _pendingCoverDropPath = null;

        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        e.Handled = true;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            string? imagePath = items
                .OfType<StorageFile>()
                .Select(f => f.Path)
                .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) &&
                                     EditOpenPipeline.IsSupportedImage(Path.GetExtension(p)));

            if (!string.IsNullOrWhiteSpace(imagePath))
            {
                await ViewModel.SetCoverPhotoFromSlotAsync(imagePath);
            }
        }
        catch (Exception ex)
        {
            LogService.FileOp($"CoverSlot Drop failed: {ex.GetType().Name}: {ex.Message}", Models.LogLevel.Warning, ex);
        }
    }

    private async void VideoSlot_DragEnter(object sender, DragEventArgs e)
    {
        _pendingVideoDropPath = null;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            _pendingVideoDropPath = items
                .OfType<StorageFile>()
                .Select(f => f.Path)
                .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) &&
                                     EditOpenPipeline.IsSupportedVideo(Path.GetExtension(p)));
        }
        catch
        {
            _pendingVideoDropPath = null;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void VideoSlot_DragOver(object sender, DragEventArgs e)
    {
        bool valid = !string.IsNullOrEmpty(_pendingVideoDropPath);
        e.AcceptedOperation = valid ? DataPackageOperation.Copy : DataPackageOperation.None;
        e.DragUIOverride.IsGlyphVisible = valid;
        e.DragUIOverride.IsCaptionVisible = false;
        SetSlotDropHighlight(VideoSlotContainer, valid);
        e.Handled = true;
    }

    private void VideoSlot_DragLeave(object sender, DragEventArgs e)
    {
        _pendingVideoDropPath = null;
        SetSlotDropHighlight(VideoSlotContainer, false);
        e.Handled = true;
    }

    private async void VideoSlot_Drop(object sender, DragEventArgs e)
    {
        SetSlotDropHighlight(VideoSlotContainer, false);
        _pendingVideoDropPath = null;

        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        e.Handled = true;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            string? videoPath = items
                .OfType<StorageFile>()
                .Select(f => f.Path)
                .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) &&
                                     EditOpenPipeline.IsSupportedVideo(Path.GetExtension(p)));

            if (!string.IsNullOrWhiteSpace(videoPath))
            {
                await ViewModel.SetMotionVideoFromSlotAsync(videoPath);
            }
        }
        catch (Exception ex)
        {
            LogService.FileOp($"VideoSlot Drop failed: {ex.GetType().Name}: {ex.Message}", Models.LogLevel.Warning, ex);
        }
    }

    private void SetSlotDropHighlight(Border container, bool active)
    {
        if (active)
        {
            if (Application.Current?.Resources.TryGetValue("AccentFillColorDefaultBrush", out var accentObj) == true &&
                accentObj is Brush accentBrush)
            {
                container.BorderBrush = accentBrush;
            }
            if (Application.Current?.Resources.TryGetValue("StudioAccentSoftBackgroundBrush", out var softObj) == true &&
                softObj is Brush softBrush)
            {
                container.Background = softBrush;
            }
        }
        else
        {
            container.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            container.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
    }
}
