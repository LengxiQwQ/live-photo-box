using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace LivePhotoBox.Controls.Settings
{
    /// <summary>
    /// 设置页调试工具区（展开/恢复默认、应用日志、GitHub API Token 管理及实验性调试开关）。
    /// </summary>
    public sealed partial class SettingsDebugSection : UserControl, INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>
        /// 用户确认并完成“恢复默认设置”后触发，供父页面执行滚动回顶等协同动作。
        /// </summary>
        public event EventHandler? SettingsRestored;

        private bool _isTestToolsVisible;
        private bool _isCrashAutoExpand;

        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register(
                nameof(ViewModel),
                typeof(SettingsViewModel),
                typeof(SettingsDebugSection),
                new PropertyMetadata(null, OnViewModelChanged));

        public SettingsViewModel? ViewModel
        {
            get => (SettingsViewModel?)GetValue(ViewModelProperty);
            set => SetValue(ViewModelProperty, value);
        }

        // 调试工具区域的可见性
        public Visibility TestToolsVisibility => IsTestToolsVisible ? Visibility.Visible : Visibility.Collapsed;

        // 崩溃通知横幅的可见性
        public Visibility CrashNoticeVisibility => IsTestToolsVisible && LogService.LastSessionCrashed
            ? Visibility.Visible : Visibility.Collapsed;

        // 崩溃通知文本
        public string CrashNoticeText => ResourceService.GetString("SettingsPage_CrashNotice_Text");

        // 调试工具开关按钮文本
        public string TestToolsToggleButtonText => ResourceService.GetString(IsTestToolsVisible
            ? "SettingsPage_TestHide_Button_Text"
            : "SettingsPage_TestShow_Button_Text");

        /// <summary>
        /// 调试工具区展开/折叠状态，绑定到 ToggleButton.IsChecked。
        /// ToggleButton 自带 Checked/Unchecked 视觉状态切换，自动变换颜色。
        /// </summary>
        public bool IsTestToolsVisible
        {
            get => _isTestToolsVisible;
            set
            {
                if (_isTestToolsVisible != value)
                {
                    _isTestToolsVisible = value;

                    // 崩溃自动展开不保存状态，只有用户手动点击才保存
                    if (!_isCrashAutoExpand)
                    {
                        AppSettingsService.SetValue(nameof(IsTestToolsVisible), value);
                    }

                    ViewModel?.RefreshCrashLogs();
                    NotifyPropertyChanged(nameof(TestToolsVisibility));
                    NotifyPropertyChanged(nameof(CrashNoticeVisibility));
                    NotifyPropertyChanged(nameof(IsTestToolsVisible));
                    NotifyPropertyChanged(nameof(TestToolsToggleButtonText));
                    Bindings?.Update();
                }
            }
        }

        public SettingsDebugSection()
        {
            InitializeComponent();

            // 从设置中恢复调试工具展开状态（默认关闭）
            _isTestToolsVisible = AppSettingsService.GetValue(nameof(IsTestToolsVisible), false);

            Loaded += (_, _) =>
            {
                // GitHub API Token 卡片：仅非打包模式显示（商店版不需要手动设置 Token）
                GitHubTokenCard.Visibility = App.IsPackaged ? Visibility.Collapsed : Visibility.Visible;

                // 刷新 GitHub API Token 状态显示
                GitHubTokenBox.PlaceholderText = ResourceService.GetString("SettingsPage_Debug_GitHubTokenBox_Placeholder");
                RefreshGitHubTokenStatus();

                // 如果上一次非正常退出，自动展开日志与调试工具区（不保存状态）
                if (LogService.LastSessionCrashed && !IsTestToolsVisible)
                {
                    _isCrashAutoExpand = true;
                    IsTestToolsVisible = true;
                    _isCrashAutoExpand = false;
                }
            };
        }

        private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SettingsDebugSection control)
            {
                control.Bindings?.Update();
                if (control.IsTestToolsVisible && e.NewValue is SettingsViewModel viewModel)
                {
                    viewModel.RefreshCrashLogs();
                }
            }
        }

        private void NotifyPropertyChanged([CallerMemberName] string propertyName = "")
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        // 重启应用按钮点击：弹出确认对话框，确认后启动新进程并关闭当前应用
        private async void RestartAppButton_Click(object sender, RoutedEventArgs e)
        {
            var xamlRoot = XamlRoot ?? App.MainWindow?.Content?.XamlRoot;
            if (xamlRoot == null) return;

            bool confirmed = await DialogService.ShowDualAsync(
                xamlRoot,
                ResourceService.GetString("SettingsPage_Restart_Confirm_Title"),
                ResourceService.GetString("SettingsPage_Restart_Confirm_Message"),
                primaryText: ResourceService.GetString("Msg_Confirm"),
                closeText: ResourceService.GetString("Msg_Cancel"));
            if (!confirmed) return;

            ApplicationShutdown.Request(() =>
            {
                if (Environment.ProcessPath is { } executable)
                {
                    Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true });
                }
            });
        }

        // 打开历史页面
        private void OpenHistoryPage_Click(object sender, RoutedEventArgs e)
        {
            if (App.MainWindow is MainWindow mainWin)
            {
                mainWin.SwitchToPageByTag("History");
            }
        }

        // 恢复默认设置按钮点击：弹出确认对话框，确认后执行恢复并通知父页面滚动到顶部
        private async void RestoreDefaultSettings_Click(object sender, RoutedEventArgs e)
        {
            var xamlRoot = XamlRoot ?? App.MainWindow?.Content?.XamlRoot;
            if (xamlRoot == null) return;

            bool confirmed = await DialogService.ShowDualAsync(
                xamlRoot,
                ResourceService.GetString("SettingsPage_Restore_Confirm_Title"),
                ResourceService.GetString("SettingsPage_Restore_Confirm_Message"),
                primaryText: ResourceService.GetString("Msg_Confirm"),
                closeText: ResourceService.GetString("Msg_Cancel"));
            if (confirmed)
            {
                ViewModel?.RestoreDefaultSettingsCommand.Execute(null);
                SettingsRestored?.Invoke(this, EventArgs.Empty);
            }
        }

        // ── GitHub API Token 管理 ────────────────────────────────────

        /// <summary>
        /// 清空 Token 输入框内容。
        /// </summary>
        private void ClearTokenBox_Click(object sender, RoutedEventArgs e)
        {
            GitHubTokenBox.Password = string.Empty;
        }

        /// <summary>
        /// 打开 GitHub Personal Access Token 生成页面（默认浏览器）。
        /// </summary>
        private async void OpenGitHubTokenGuide_Click(object sender, RoutedEventArgs e)
        {
            await FilePickerService.OpenUriAsync(
                new Uri("https://github.com/settings/tokens/new?description=LivePhotoBox&scopes="));
        }

        /// <summary>
        /// 保存用户输入的 GitHub API Token。
        /// 空的 Token 会被忽略，提示用户输入。
        /// </summary>
        private void SaveGitHubToken_Click(object sender, RoutedEventArgs e)
        {
            var token = GitHubTokenBox.Password?.Trim();
            if (string.IsNullOrWhiteSpace(token))
            {
                GitHubTokenStatus.Text = ResourceService.GetString("SettingsPage_Debug_GitHubTokenEmpty");
                return;
            }

            // 基本校验：GitHub PAT 以 ghp_ / github_pat_ / gho_ 开头
            if (!token.StartsWith("ghp_", StringComparison.Ordinal) &&
                !token.StartsWith("github_pat_", StringComparison.Ordinal) &&
                !token.StartsWith("gho_", StringComparison.Ordinal))
            {
                GitHubTokenStatus.Text = ResourceService.GetString("SettingsPage_Debug_GitHubTokenInvalidFormat");
                return;
            }

            UpdateService.SetApiToken(token);
            GitHubTokenBox.Password = string.Empty;
            RefreshGitHubTokenStatus();
            LogService.Info("Settings: GitHub API token saved by user.", LogSource.Settings);
        }

        /// <summary>
        /// 清除已保存的 GitHub API Token，恢复未认证模式（60次/小时限流）。
        /// </summary>
        private void ClearGitHubToken_Click(object sender, RoutedEventArgs e)
        {
            UpdateService.SetApiToken(null);
            RefreshGitHubTokenStatus();
            LogService.Info("Settings: GitHub API token cleared by user.", LogSource.Settings);
        }

        /// <summary>
        /// 刷新 GitHub API Token 的状态显示和按钮可见性。
        /// Token 已设置时显示前缀（如 "ghp_ab…"）和清除按钮；
        /// 未设置时显示 "未设置" 提示，隐藏清除按钮。
        /// </summary>
        private void RefreshGitHubTokenStatus()
        {
            if (UpdateService.HasApiToken)
            {
                GitHubTokenStatus.Text = string.Format(
                    ResourceService.GetString("SettingsPage_Debug_GitHubTokenSet"),
                    UpdateService.TokenDisplayText);
                ClearGitHubTokenBtn.Visibility = Visibility.Visible;
            }
            else
            {
                GitHubTokenStatus.Text = ResourceService.GetString("SettingsPage_Debug_GitHubTokenNotSet");
                ClearGitHubTokenBtn.Visibility = Visibility.Collapsed;
            }
        }
    }
}
