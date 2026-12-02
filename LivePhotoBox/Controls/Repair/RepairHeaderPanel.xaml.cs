/*
 * RepairHeaderPanel.xaml.cs
 *
 * 实况照片修复页顶部面板的代码后置。
 * 封装目录配置 Expander、扫描统计栏、输出模式切换、筛选下拉菜单与主操作按钮。
 */

using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Linq;

namespace LivePhotoBox.Controls.Repair
{
    public sealed partial class RepairHeaderPanel : UserControl
    {
        private bool _filterDropDownWidthLocked;

        private static readonly string[] _filterTypeKeys =
        [
            "RepairPage_FilterAll",
            "RepairPage_FilterPairs",
            "RepairPage_FilterStandaloneImg",
            "RepairPage_FilterStandaloneVid"
        ];

        private static readonly string[] _filterStatusKeys =
        [
            "RepairPage_FilterStatusAll",
            "RepairPage_FilterStatusRepair",
            "RepairPage_FilterStatusPerfect"
        ];

        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register(
                nameof(ViewModel),
                typeof(RepairViewModel),
                typeof(RepairHeaderPanel),
                new PropertyMetadata(null, OnViewModelChanged));

        public RepairViewModel? ViewModel
        {
            get => (RepairViewModel?)GetValue(ViewModelProperty);
            set => SetValue(ViewModelProperty, value);
        }

        public event EventHandler? SettingsRequested;

        public RepairHeaderPanel()
        {
            InitializeComponent();
        }

        private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is RepairHeaderPanel control)
            {
                control.Bindings?.Update();
            }
        }

        /// <summary>打开筛选下拉菜单（供页面级快捷键 Ctrl+F 调用）</summary>
        public bool OpenFilterMenu()
        {
            if (FilterDropDown.Visibility != Visibility.Visible || !FilterDropDown.IsEnabled)
                return false;

            FilterDropDown.Focus(FocusState.Programmatic);
            FilterDropDown.Flyout?.ShowAt(FilterDropDown);
            return true;
        }

        // 筛选下拉框加载完成后，根据最长选项文字自动适配宽度
        private void FilterDropDown_Loaded(object sender, RoutedEventArgs e)
        {
            if (_filterDropDownWidthLocked) return;
            if (sender is not DropDownButton btn) return;

            string[] types =
            [
                ResourceService.GetString("RepairPage_FilterAll"),
                ResourceService.GetString("RepairPage_FilterPairs"),
                ResourceService.GetString("RepairPage_FilterStandaloneImg"),
                ResourceService.GetString("RepairPage_FilterStandaloneVid")
            ];
            string[] statuses =
            [
                ResourceService.GetString("RepairPage_FilterStatusAll"),
                ResourceService.GetString("RepairPage_FilterStatusRepair"),
                ResourceService.GetString("RepairPage_FilterStatusPerfect")
            ];
            double fontSize = btn.FontSize > 0 ? btn.FontSize : 14.0;

            double maxWidth = 0;
            var tb = new TextBlock { FontSize = fontSize, FontFamily = btn.FontFamily, TextWrapping = TextWrapping.NoWrap };

            foreach (var type in types)
            {
                foreach (var status in statuses)
                {
                    tb.Text = $"{type}  •  {status}";
                    tb.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                    maxWidth = Math.Max(maxWidth, tb.DesiredSize.Width);
                }
            }

            if (maxWidth > 0)
            {
                btn.Width = maxWidth + 58;
                _filterDropDownWidthLocked = true;
            }
        }

        // 创建选中状态的图标（对勾圆点）
        private static FontIcon CreateCheckedIcon() => new() { Glyph = "\uE915", FontSize = 6 };

        // 筛选菜单打开时动态设置菜单项的本地化文字、宽度和选中状态图标
        private void FilterFlyout_Opening(object sender, object args)
        {
            if (sender is not MenuFlyout flyout || ViewModel is not { } vm) return;

            FilterMenuSeparator.Margin = new Thickness(16, 0, 16, 0);

            string[] headerKeys = ["RepairPage_FilterHeaderType", "RepairPage_FilterHeaderStatus"];
            double maxTextWidth = 0;
            var tb = new TextBlock { FontSize = 14, TextWrapping = TextWrapping.NoWrap };

            foreach (var key in headerKeys.Concat(_filterTypeKeys).Concat(_filterStatusKeys))
            {
                tb.Text = ResourceService.GetString(key);
                tb.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                maxTextWidth = Math.Max(maxTextWidth, tb.DesiredSize.Width);
            }

            double itemMinWidth = maxTextWidth + 76;

            if (flyout.Items[0] is MenuFlyoutItem typeHeader)
            {
                typeHeader.Text = ResourceService.GetString("RepairPage_FilterHeaderType");
                typeHeader.MinWidth = itemMinWidth;
            }

            for (int i = 0; i < 4; i++)
                SetupMenuItem(flyout.Items[1 + i], _filterTypeKeys[i], i == vm.FilterMode, itemMinWidth);

            if (flyout.Items[6] is MenuFlyoutItem statusHeader)
            {
                statusHeader.Text = ResourceService.GetString("RepairPage_FilterHeaderStatus");
                statusHeader.MinWidth = itemMinWidth;
            }

            for (int i = 0; i < 4; i++)
            {
                if (7 + i < flyout.Items.Count)
                {
                    if (i < 3)
                    {
                        SetupMenuItem(flyout.Items[7 + i], _filterStatusKeys[i], i == vm.RepairStatusFilter, itemMinWidth);
                    }
                    else if (flyout.Items[7 + i] is MenuFlyoutItem mi)
                    {
                        mi.MinWidth = itemMinWidth;
                        mi.Icon = (i == vm.RepairStatusFilter) ? CreateCheckedIcon() : null;
                    }
                }
            }
        }

        // 设置菜单项的本地化文字、最小宽度和选中图标
        private static void SetupMenuItem(MenuFlyoutItemBase item, string resourceKey, bool isSelected, double minWidth)
        {
            if (item is not MenuFlyoutItem menuItem) return;
            menuItem.Text = ResourceService.GetString(resourceKey);
            menuItem.MinWidth = minWidth;
            menuItem.Icon = isSelected ? CreateCheckedIcon() : null;
        }

        private void GoToRepairSettings_Click(object sender, RoutedEventArgs e)
        {
            SettingsRequested?.Invoke(this, EventArgs.Empty);
        }
    }
}
