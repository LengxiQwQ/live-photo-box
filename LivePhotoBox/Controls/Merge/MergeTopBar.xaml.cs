/*
 * MergeTopBar.xaml.cs
 *
 * 实况照片合成页顶部操作栏。
 * 承载页面标题、引导教程入口、快捷设置、添加文件、次要操作（清空/暂停）与开始合成主按钮。
 */

using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;

namespace LivePhotoBox.Controls.Merge
{
    public sealed partial class MergeTopBar : UserControl
    {
        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register(
                nameof(ViewModel),
                typeof(MergeViewModel),
                typeof(MergeTopBar),
                new PropertyMetadata(null, OnViewModelChanged));

        public MergeViewModel? ViewModel
        {
            get => (MergeViewModel?)GetValue(ViewModelProperty);
            set => SetValue(ViewModelProperty, value);
        }

        public event Action? HelpRequested;
        public event Action? SettingsRequested;
        public event EventHandler<Button>? AddFilesRequested;

        public FrameworkElement StartMergeTarget => StartMergeButton;
        public Button AddFilesActionButton => AddFilesButton;

        public MergeTopBar()
        {
            InitializeComponent();
        }

        private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MergeTopBar control)
            {
                control.Bindings?.Update();
            }
        }

        private void HelpBtn_Click(object sender, RoutedEventArgs e)
        {
            HelpRequested?.Invoke();
        }

        private void SettingsBtn_Click(object sender, RoutedEventArgs e)
        {
            SettingsRequested?.Invoke();
        }

        private void AddFiles_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn)
            {
                AddFilesRequested?.Invoke(this, btn);
            }
        }
    }
}
