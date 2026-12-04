using FluentIcons.Common;
using Symbol = FluentIcons.Common.Symbol;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.ComponentModel;

namespace LivePhotoBox.Controls.Editor;

public sealed partial class EditTopBar : UserControl
{
    private bool _isSubscribed;
    private bool _isInspectorOpen = true;

    public EditViewModel ViewModel => AppViewModel.Instance.Edit;

    public event Action? OpenFilesRequested;
    public event Action? CloseFileRequested;
    public event Action? ToggleInspectorRequested;

    public EditTopBar()
    {
        InitializeComponent();
        ApplyLocalizedLabels();

        ExportFlyout.Opening += (_, _) => Bindings.Update();
        DiagnosticFlyout.Opening += (_, _) => Bindings.Update();

        Loaded += EditTopBar_Loaded;
        Unloaded += EditTopBar_Unloaded;

        UpdateDiagnosticBadgeVisual();
        UpdateSaveButtonVisual();
        SetInspectorOpenVisual(_isInspectorOpen);
    }

    public void SetInspectorOpenVisual(bool isOpen)
    {
        _isInspectorOpen = isOpen;
        ToggleInspectorIcon.Symbol = Symbol.PanelRight;
        ToggleInspectorIcon.IconVariant = isOpen ? IconVariant.Filled : IconVariant.Regular;

        if (isOpen)
        {
            if (ResolveThemeBrush("StudioAccentSoftBackgroundBrush") is Brush softBg)
                ToggleInspectorButton.Background = softBg;
            if (ResolveThemeBrush("AccentTextFillColorPrimaryBrush") is Brush accentFg)
                ToggleInspectorButton.Foreground = accentFg;
        }
        else
        {
            ToggleInspectorButton.ClearValue(BackgroundProperty);
            ToggleInspectorButton.ClearValue(ForegroundProperty);
        }
    }

    public void ShowExportMenu()
    {
        if (ExportButton.IsEnabled)
        {
            ExportFlyout.ShowAt(ExportButton);
        }
    }

    private void EditTopBar_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_isSubscribed)
        {
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            ActualThemeChanged += OnActualThemeChanged;
            _isSubscribed = true;
        }

        UpdateDiagnosticBadgeVisual();
        UpdateSaveButtonVisual();
        SetInspectorOpenVisual(_isInspectorOpen);
    }

    private void EditTopBar_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_isSubscribed)
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ActualThemeChanged -= OnActualThemeChanged;
            _isSubscribed = false;
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdateDiagnosticBadgeVisual();
        UpdateSaveButtonVisual();
        SetInspectorOpenVisual(_isInspectorOpen);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) ||
            string.Equals(e.PropertyName, nameof(EditViewModel.HasDiagnosticNotice), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(EditViewModel.IsDiagnosticWarning), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(EditViewModel.IsDiagnosticSuccess), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(EditViewModel.IsDiagnosticError), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(EditViewModel.HasDocument), StringComparison.Ordinal))
        {
            UpdateDiagnosticBadgeVisual();
        }

        if (string.IsNullOrEmpty(e.PropertyName) ||
            string.Equals(e.PropertyName, nameof(EditViewModel.IsDraftDirty), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(EditViewModel.CanSaveCopy), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(EditViewModel.IsComposingLivePhoto), StringComparison.Ordinal))
        {
            UpdateSaveButtonVisual();
        }
    }

    private void UpdateSaveButtonVisual()
    {
        bool emphasize = (ViewModel.IsDraftDirty || ViewModel.IsComposingLivePhoto) && ViewModel.CanSaveCopy;
        string styleKey = emphasize ? "AccentButtonStyle" : "StudioSoftButtonStyle";
        if (ResolveStyle(styleKey) is Style targetStyle && !ReferenceEquals(SaveCopyButton.Style, targetStyle))
        {
            SaveCopyButton.Style = targetStyle;
        }

        string saveLabel = ViewModel.IsComposingLivePhoto
            ? ResourceService.GetString("EditPage_CreateLivePhotoLabel")
            : ResourceService.GetString("EditPage_Save.Label");
        if (string.IsNullOrWhiteSpace(saveLabel) || string.Equals(saveLabel, "EditPage_CreateLivePhotoLabel", StringComparison.Ordinal))
            saveLabel = ViewModel.IsComposingLivePhoto ? "制作并保存" : "保存副本";
        SaveCopyButtonLabel.Text = saveLabel;
        AutomationProperties.SetName(SaveCopyButton, saveLabel);

        SaveCopyButton.Height = 28;
        SaveCopyButton.MinHeight = 24;
        SaveCopyButton.Padding = new Thickness(12, 0, 12, 0);
        SaveCopyButton.CornerRadius = new CornerRadius(5);
    }

    private static Style? ResolveStyle(string key)
    {
        if (Application.Current?.Resources is not { } appResources)
            return null;

        if (appResources.TryGetValue(key, out object? val) && val is Style directStyle)
            return directStyle;

        foreach (ResourceDictionary dict in appResources.MergedDictionaries)
        {
            if (dict.TryGetValue(key, out object? dictVal) && dictVal is Style dictStyle)
                return dictStyle;
        }

        return null;
    }

    private void ApplyLocalizedLabels()
    {
        string undoLabel = ResourceService.GetString("EditPage_Undo.Label");
        ToolTipService.SetToolTip(UndoButton, $"{undoLabel} (Ctrl+Z)");
        AutomationProperties.SetName(UndoButton, undoLabel);

        string redoLabel = ResourceService.GetString("EditPage_Redo.Label");
        ToolTipService.SetToolTip(RedoButton, $"{redoLabel} (Ctrl+Y)");
        AutomationProperties.SetName(RedoButton, redoLabel);

        string exportLabel = ResourceService.GetString("EditPage_Export.Label");
        ExportButtonLabel.Text = exportLabel.TrimEnd('…', '.');
        ToolTipService.SetToolTip(ExportButton, ResourceService.GetString("EditPage_Export.ToolTipService.ToolTip"));
        AutomationProperties.SetName(ExportButton, exportLabel);

        string saveLabel = ResourceService.GetString("EditPage_Save.Label");
        SaveCopyButtonLabel.Text = saveLabel;
        ToolTipService.SetToolTip(SaveCopyButton, ResourceService.GetString("EditPage_Save.ToolTipService.ToolTip"));
        AutomationProperties.SetName(SaveCopyButton, saveLabel);

        string closeLabel = ResourceService.GetString("EditPage_CloseFile.Label");
        CloseFileButtonLabel.Text = string.IsNullOrWhiteSpace(closeLabel) ? "关闭文件" : closeLabel;
        ToolTipService.SetToolTip(CloseFileButton, $"{CloseFileButtonLabel.Text} (Ctrl+W)");
        AutomationProperties.SetName(CloseFileButton, CloseFileButtonLabel.Text);

        string toggleInspectorLabel = ResourceService.GetString("EditPage_ToggleInspector.Label");
        ToolTipService.SetToolTip(ToggleInspectorButton, ResourceService.GetString("EditPage_ToggleInspector.ToolTipService.ToolTip"));
        AutomationProperties.SetName(ToggleInspectorButton, toggleInspectorLabel);

        DiagnosticRepairLabel.Text = ResourceService.GetString("EditPage_DiagnosticRepairBtn.Content");

        string openOutputLabel = ResourceService.GetString("EditPage_OpenOutputFolderButton");
        ToolTipService.SetToolTip(OpenExportOutputFolderButton, openOutputLabel);
        AutomationProperties.SetName(OpenExportOutputFolderButton, openOutputLabel);
    }

    private void UpdateDiagnosticBadgeVisual()
    {
        if (!ViewModel.HasDiagnosticNotice)
            return;

        string bgKey;
        string borderKey;
        string fgKey;
        Symbol iconSymbol;

        if (ViewModel.IsDiagnosticSuccess)
        {
            bgKey = "StudioSuccessBadgeBackgroundBrush";
            borderKey = "StudioSuccessBadgeBorderBrush";
            fgKey = "StudioSuccessBadgeForegroundBrush";
            iconSymbol = Symbol.CheckmarkCircle;
        }
        else if (ViewModel.IsDiagnosticError)
        {
            bgKey = "StudioErrorBadgeBackgroundBrush";
            borderKey = "StudioErrorBadgeBorderBrush";
            fgKey = "StudioErrorBadgeForegroundBrush";
            iconSymbol = Symbol.ErrorCircle;
        }
        else
        {
            bgKey = "StudioAmberBadgeBackgroundBrush";
            borderKey = "StudioAmberBadgeBorderBrush";
            fgKey = "StudioAmberBadgeForegroundBrush";
            iconSymbol = Symbol.Warning;
        }

        if (ResolveThemeBrush(bgKey) is Brush bg)
        {
            DiagnosticBadgeButton.Background = bg;
            DiagnosticBadgeButton.Resources["ButtonBackgroundPointerOver"] = bg;
            DiagnosticBadgeButton.Resources["ButtonBackgroundPressed"] = bg;
        }
        if (ResolveThemeBrush(borderKey) is Brush border)
        {
            DiagnosticBadgeButton.BorderBrush = border;
            DiagnosticBadgeButton.Resources["ButtonBorderBrushPointerOver"] = border;
            DiagnosticBadgeButton.Resources["ButtonBorderBrushPressed"] = border;
        }
        if (ResolveThemeBrush(fgKey) is Brush fg)
        {
            DiagnosticBadgeButton.Foreground = fg;
            DiagnosticBadgeButton.Resources["ButtonForegroundPointerOver"] = fg;
            DiagnosticBadgeButton.Resources["ButtonForegroundPressed"] = fg;
        }

        DiagnosticBadgeIcon.Symbol = iconSymbol;
    }

    private Brush? ResolveThemeBrush(string key)
    {
        if (Application.Current?.Resources is not { } appResources)
            return null;

        string themeKey = ActualTheme == ElementTheme.Dark ? "Dark" : "Light";

        foreach (var dict in appResources.MergedDictionaries)
        {
            if (dict.ThemeDictionaries.TryGetValue(themeKey, out var themeObj)
                && themeObj is ResourceDictionary themeDict
                && themeDict.TryGetValue(key, out var val)
                && val is Brush brush)
            {
                return brush;
            }
        }

        if (appResources.ThemeDictionaries.TryGetValue(themeKey, out var appThemeObj)
            && appThemeObj is ResourceDictionary appThemeDict
            && appThemeDict.TryGetValue(key, out var appVal)
            && appVal is Brush appBrush)
        {
            return appBrush;
        }

        if (appResources.TryGetValue(key, out var directVal) && directVal is Brush directBrush)
        {
            return directBrush;
        }

        return null;
    }

    private void OpenFilesButton_Click(object sender, RoutedEventArgs e)
    {
        OpenFilesRequested?.Invoke();
    }

    private void CloseFileButton_Click(object sender, RoutedEventArgs e)
    {
        CloseFileRequested?.Invoke();
    }

    private void ToggleInspectorButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleInspectorRequested?.Invoke();
    }

    private void DiagnosticDismissButton_Click(object sender, RoutedEventArgs e)
    {
        DiagnosticFlyout.Hide();
    }
}
