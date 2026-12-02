using LivePhotoBox.Helpers;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LivePhotoBox.Controls.Settings
{
    /// <summary>
    /// 设置页核心工作流分区（通用、视频转码、实况照片编辑、实况照片合成、实况照片显示修复）。
    /// </summary>
    public sealed partial class SettingsWorkflowSection : UserControl
    {
        private bool _hardwareAutoFitHooked;

        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register(
                nameof(ViewModel),
                typeof(SettingsViewModel),
                typeof(SettingsWorkflowSection),
                new PropertyMetadata(null, OnViewModelChanged));

        public SettingsViewModel? ViewModel
        {
            get => (SettingsViewModel?)GetValue(ViewModelProperty);
            set => SetValue(ViewModelProperty, value);
        }

        // 供 SettingsPage 导航定位锚点使用
        public UIElement MergeSectionAnchor => MergeSettingsHeader;

        public UIElement RepairSectionAnchor => RepairSettingsHeader;

        public SettingsWorkflowSection()
        {
            InitializeComponent();
        }

        private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SettingsWorkflowSection control)
            {
                control.Bindings?.Update();
                if (control.IsLoaded)
                {
                    control.EnsureHardwareComboAutoFit();
                }
            }
        }

        // 硬件 ComboBox 异步加载完成后再测量
        private void HardwareComboBox_Loaded(object sender, RoutedEventArgs e)
        {
            EnsureHardwareComboAutoFit();
        }

        private void EnsureHardwareComboAutoFit()
        {
            if (_hardwareAutoFitHooked || ViewModel == null) return;
            _hardwareAutoFitHooked = true;
            ComboBoxHelper.AutoFitWidthAsync(HardwareComboBox, ViewModel.AvailableHardware);
        }
    }
}
