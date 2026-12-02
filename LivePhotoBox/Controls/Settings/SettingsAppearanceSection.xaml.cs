using LivePhotoBox.Helpers;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LivePhotoBox.Controls.Settings
{
    /// <summary>
    /// 设置页外观与个性化分区（语言、主题、背景材质、透明度、窗口布局与主页背景预设）。
    /// </summary>
    public sealed partial class SettingsAppearanceSection : UserControl
    {
        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register(
                nameof(ViewModel),
                typeof(SettingsViewModel),
                typeof(SettingsAppearanceSection),
                new PropertyMetadata(null, OnViewModelChanged));

        public SettingsViewModel? ViewModel
        {
            get => (SettingsViewModel?)GetValue(ViewModelProperty);
            set => SetValue(ViewModelProperty, value);
        }

        public SettingsAppearanceSection()
        {
            InitializeComponent();

            Loaded += (_, _) =>
            {
                // 后台预加载 Banner，不阻塞页面打开（fire-and-forget）
                if (ViewModel != null)
                {
                    _ = ViewModel.EnsureBannersPreloadedAsync();
                }
            };
        }

        private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SettingsAppearanceSection control)
            {
                control.Bindings?.Update();
                if (control.IsLoaded && e.NewValue is SettingsViewModel viewModel)
                {
                    _ = viewModel.EnsureBannersPreloadedAsync();
                }
            }
        }

        // 外观与个性化下的三个 ComboBox 共用：自动按最宽选项定宽，并同组对齐
        private void AppearanceComboBox_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not ComboBox comboBox) return;

            ComboBoxHelper.AutoFitWidth(comboBox);

            // 外观与个性化下的三个 ComboBox（语言/主题/背景）对齐到最宽那个
            if (comboBox == LanguageComboBox || comboBox == ThemeComboBox || comboBox == BackdropComboBox)
            {
                ComboBoxHelper.AlignWidths(LanguageComboBox, ThemeComboBox, BackdropComboBox);
            }
        }

        // 上一个横幅预设
        private void PrevBanner_Click(object sender, RoutedEventArgs e) => ViewModel?.PrevBanner();

        // 下一个横幅预设
        private void NextBanner_Click(object sender, RoutedEventArgs e) => ViewModel?.NextBanner();
    }
}
