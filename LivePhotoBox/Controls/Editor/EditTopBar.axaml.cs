using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using LivePhotoBox.ViewModels.Editor;

namespace LivePhotoBox.Controls.Editor;

/// <summary>
/// 编辑器顶部 40px 透明命令栏：包含打开/快切样本、响应式草稿与诊断状态区、内联导出进度及全局动作菜单。
/// </summary>
public partial class EditTopBar : UserControl
{
    private const double ExportClusterReservedWidth = 268.0;
    private const double DiagnosticLabelMinWidth = 210.0;
    private const double DraftPillMinWidth = 180.0;
    private const double ProtocolPillMinWidth = 100.0;

    private EditViewModel? _vm;
    private EditOutputAndExportViewModel? _subscribedOutput;
    private bool _isAttached;
    private bool _layoutEventsHooked;

    public EditTopBar()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        DataContextChanged += OnDataContextChanged;
    }

    private EditViewModel? ViewModel => _vm ?? DataContext as EditViewModel;

    /// <summary>
    /// 打开顶栏“导出”下拉菜单（供编辑器快捷键路由 <c>Alt+E</c> 调用）。
    /// </summary>
    public void OpenExportMenu()
    {
        if (!IsEffectivelyVisible || !ExportMenuButton.IsEffectivelyVisible || !ExportMenuButton.IsEffectivelyEnabled)
            return;

        if (ExportMenuButton.Flyout is { } flyout && !flyout.IsOpen)
            flyout.ShowAt(ExportMenuButton);
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _isAttached = true;
        _vm = DataContext as EditViewModel;
        HookLayoutEvents();
        SyncOutputSubscription();
        UpdateHeaderLayout();
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        UnhookLayoutEvents();
        SyncOutputSubscription();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        _vm = DataContext as EditViewModel;
        SyncOutputSubscription();
        if (_isAttached)
            UpdateHeaderLayout();
    }

    private void HookLayoutEvents()
    {
        if (_layoutEventsHooked)
            return;

        HeaderStatusArea.SizeChanged += OnHeaderElementSizeChanged;
        HeaderDraftPillHost.SizeChanged += OnHeaderElementSizeChanged;
        DiagnosticBadgeButton.SizeChanged += OnHeaderElementSizeChanged;
        _layoutEventsHooked = true;
    }

    private void UnhookLayoutEvents()
    {
        if (!_layoutEventsHooked)
            return;

        HeaderStatusArea.SizeChanged -= OnHeaderElementSizeChanged;
        HeaderDraftPillHost.SizeChanged -= OnHeaderElementSizeChanged;
        DiagnosticBadgeButton.SizeChanged -= OnHeaderElementSizeChanged;
        _layoutEventsHooked = false;
    }

    private void SyncOutputSubscription()
    {
        EditOutputAndExportViewModel? target = _isAttached ? _vm?.Output : null;
        if (ReferenceEquals(_subscribedOutput, target))
            return;

        if (_subscribedOutput is not null)
            _subscribedOutput.PropertyChanged -= OnOutputPropertyChanged;

        _subscribedOutput = target;

        if (_subscribedOutput is not null)
            _subscribedOutput.PropertyChanged += OnOutputPropertyChanged;
    }

    private void OnHeaderElementSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateHeaderLayout();

    private void OnOutputPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(EditOutputAndExportViewModel.IsExporting))
            return;

        if (Dispatcher.UIThread.CheckAccess())
            UpdateHeaderLayout();
        else
            Dispatcher.UIThread.Post(UpdateHeaderLayout);
    }

    private void UpdateHeaderLayout()
    {
        if (!_isAttached)
            return;

        // Use the space left by the localized commands, including the optional sample menu.
        double width = HeaderStatusArea.Bounds.Width;
        if (width <= 0)
            return;

        bool isExporting = ViewModel?.Output.IsExporting == true;
        double available = width - (isExporting ? ExportClusterReservedWidth : 0.0);
        DiagnosticBadgeLabel.IsVisible = available >= DiagnosticLabelMinWidth;
        HeaderDraftPillHost.IsVisible = available >= DraftPillMinWidth;

        double draftWidth = HeaderDraftPillHost.IsVisible ? HeaderDraftPillHost.Bounds.Width : 0.0;
        double diagnosticWidth = DiagnosticBadgeButton.IsVisible ? DiagnosticBadgeButton.Bounds.Width : 0.0;
        double remaining = available - draftWidth - diagnosticWidth - 3.0 * HeaderStatusArea.ColumnSpacing;
        HeaderProtocolHost.IsVisible = remaining >= ProtocolPillMinWidth;
        HeaderProtocolHost.MaxWidth = Math.Max(0.0, remaining);
    }

    private async void OnQuickSampleSelected(object? sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (QuickSamplesList.SelectedItem is not PocSampleItem sample)
                return;

            QuickSamplesButton.Flyout?.Hide();
            QuickSamplesList.SelectedItem = null;

            if (ViewModel is { } vm)
                await vm.OpenFilesAsync([sample.SourcePath]);
        }
        catch (Exception ex)
        {
            LogService.Warn($"Open quick sample failed: {ex.Message}", source: LogSource.UI);
        }
    }

    private void OnDiagnosticDismissClicked(object? sender, RoutedEventArgs e) =>
        DiagnosticBadgeButton.Flyout?.Hide();
}
