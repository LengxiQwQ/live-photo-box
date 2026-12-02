using LivePhotoBox.Models;
using LivePhotoBox.Helpers;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;

namespace LivePhotoBox.Controls.Settings
{
    /// <summary>
    /// 设置页系统与示例分区（通知与声音、示例内容管理）。
    /// </summary>
    public sealed partial class SettingsSystemSection : UserControl
    {
        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register(
                nameof(ViewModel),
                typeof(SettingsViewModel),
                typeof(SettingsSystemSection),
                new PropertyMetadata(null, OnViewModelChanged));

        public SettingsViewModel? ViewModel
        {
            get => (SettingsViewModel?)GetValue(ViewModelProperty);
            set => SetValue(ViewModelProperty, value);
        }

        // 供 SettingsPage 导航定位锚点使用
        public UIElement SampleContentSectionAnchor => SampleContentRoot;

        public SettingsSystemSection()
        {
            InitializeComponent();
        }

        private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SettingsSystemSection control)
            {
                control.Bindings?.Update();
            }
        }

        // 通知下拉框：自动按最宽选项定宽
        private void NotificationComboBox_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is ComboBox comboBox)
            {
                ComboBoxHelper.AutoFitWidth(comboBox);
            }
        }

        // ════════════════════════════════════════════════════════════
        //  示例内容
        // ════════════════════════════════════════════════════════════

        /// <summary>
        /// "下载示例照片"按钮 — 当前为预留占位，后续版本实现在线下载功能。
        /// </summary>
        private async void DownloadSamplePhotos_Click(object sender, RoutedEventArgs e)
        {
            var xamlRoot = XamlRoot ?? App.MainWindow?.Content?.XamlRoot;
            if (xamlRoot == null) return;

            await DialogService.ShowDualAsync(
                xamlRoot,
                ResourceService.GetString("SettingsPage_SampleContent_ComingSoon_Title"),
                ResourceService.GetString("SettingsPage_SampleContent_ComingSoon_Message"),
                primaryText: ResourceService.GetString("Msg_Confirm"),
                closeText: string.Empty);
        }

        /// <summary>
        /// "清空本地示例"按钮 — 删除临时目录中的示例照片文件。
        /// </summary>
        private async void ClearLocalSamples_Click(object sender, RoutedEventArgs e)
        {
            var xamlRoot = XamlRoot ?? App.MainWindow?.Content?.XamlRoot;
            if (xamlRoot == null) return;

            try
            {
                string tempDemoRoot = Path.Combine(
                    Path.GetTempPath(), "LivePhotoBox_Demo");

                if (!Directory.Exists(tempDemoRoot))
                {
                    await DialogService.ShowDualAsync(
                        xamlRoot,
                        ResourceService.GetString("SettingsPage_SampleContent_Clear_NotFound_Title"),
                        ResourceService.GetString("SettingsPage_SampleContent_Clear_NotFound_Message"),
                        primaryText: ResourceService.GetString("Msg_Confirm"),
                        closeText: string.Empty);
                    return;
                }

                bool confirmed = await DialogService.ShowDualAsync(
                    xamlRoot,
                    ResourceService.GetString("SettingsPage_SampleContent_Clear_Confirm_Title"),
                    ResourceService.GetString("SettingsPage_SampleContent_Clear_Confirm_Message"),
                    primaryText: ResourceService.GetString("Msg_Confirm"),
                    closeText: ResourceService.GetString("Msg_Cancel"));

                if (confirmed)
                {
                    Directory.Delete(tempDemoRoot, true);
                    LogService.Info("Local sample files cleared.", LogSource.Settings);
                }
            }
            catch (Exception ex)
            {
                LogService.Warn($"Failed to clear local samples: {ex.Message}", source: LogSource.Settings);
            }
        }
    }
}
