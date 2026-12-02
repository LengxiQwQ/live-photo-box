/*
 * MergeConfigPanel.xaml.cs
 *
 * 实况照片合成页左侧配置与实时预览面板。
 * 承载输入输出目录浏览、拖拽替换源目录、配对方式、协议版本、输出格式、自定义命名模板及完成后动作。
 */

using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;

namespace LivePhotoBox.Controls.Merge
{
    public sealed partial class MergeConfigPanel : UserControl
    {
        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register(
                nameof(ViewModel),
                typeof(MergeViewModel),
                typeof(MergeConfigPanel),
                new PropertyMetadata(null, OnViewModelChanged));

        public MergeViewModel? ViewModel
        {
            get => (MergeViewModel?)GetValue(ViewModelProperty);
            set => SetValue(ViewModelProperty, value);
        }

        // 预设模板映射（Tag 标识 → 模板字符串）。
        private static readonly Dictionary<string, string> PresetTemplates = new()
        {
            ["Default"]   = "{name}_{protocol}",
            ["LivePhoto"] = "LivePhoto{date}{counter:D3}",
            ["Timestamp"] = "{date}_{time}_{counter:D3}",
            ["Full"]      = "{name}_{date}_{time}_{protocol}",
        };

        private bool _dragEventsAttached;
        private bool _isLeftDropFolder;

        // 供引导教程锚定的子控件公开引用
        public FrameworkElement InputOutputTarget => InputOutputSection;
        public FrameworkElement PairingMethodTarget => PairingMethodComboBox;
        public FrameworkElement ProtocolTarget => ProtocolComboBox;
        public FrameworkElement OutputFormatTarget => OutputFormatComboBox;
        public FrameworkElement CustomNamingTarget => CustomNamingSection;

        public MergeConfigPanel()
        {
            InitializeComponent();

            // 初始化 ToggleSwitch 状态（彻底移除开/关占位）
            OverwriteToggle.OnContent = null;
            OverwriteToggle.OffContent = null;

            Loaded += MergeConfigPanel_Loaded;
            Unloaded += MergeConfigPanel_Unloaded;
        }

        private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MergeConfigPanel control)
            {
                control.Bindings?.Update();
            }
        }

        public void TriggerBrowseInput()
        {
            BrowseInput_Click(BrowseInputButton, new RoutedEventArgs());
        }

        public void TriggerBrowseOutput()
        {
            BrowseOutput_Click(BrowseOutputButton, new RoutedEventArgs());
        }

        private void MergeConfigPanel_Loaded(object sender, RoutedEventArgs e)
        {
            AttachDragEvents();

            // 左侧面板滚动条常驻（参照 EditPage ForceScrollBarsAlwaysThick）
            LeftPanelScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Visible;

            // 英文模式下"清除"和"默认"按钮只显示图标，隐藏文字（英文文本太长显示不下）
            if (!LanguageService.IsChineseUi())
            {
                NamingClearBtnText.Visibility = Visibility.Collapsed;
                NamingResetBtnText.Visibility = Visibility.Collapsed;
            }
            else
            {
                NamingClearBtnText.Visibility = Visibility.Visible;
                NamingResetBtnText.Visibility = Visibility.Visible;
            }
        }

        private void MergeConfigPanel_Unloaded(object sender, RoutedEventArgs e)
        {
            DetachDragEvents();
        }

        // 输出格式下拉框加载完成后注入品牌说明副标题，并按最长协议名称固定宽度。
        // 收起时只显示名称（单行），展开时显示名称 + 灰色品牌说明（双行，在 Popup 中不影响面板高度）。
        private void ProtocolComboBox_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not ComboBox comboBox) return;

            // 防止 NavigationCacheMode="Required" 导致页面缓存后 Loaded 事件重复触发，
            // 再次执行会导致 item.Content 已从 string 变为 StackPanel，读取为空字符串而破坏显示。
            comboBox.Loaded -= ProtocolComboBox_Loaded;

            string[] names = new string[comboBox.Items.Count];
            string[] hintKeys =
            [
                "MergePage_Protocol_Fusion_Hint",
                "MergePage_Protocol_V1_Hint",
                "MergePage_Protocol_V2_Hint",
                "MergePage_Protocol_Oppo_Hint",
                "MergePage_Protocol_Vivo_Hint",
                "MergePage_Protocol_Samsung_Hint",
                "MergePage_Protocol_Huawei_Hint",
                "MergePage_Protocol_Apple_Hint",
                "MergePage_Protocol_VivoLegacy_Hint"
            ];

            double maxNameWidth = 0;
            double fontSize = comboBox.FontSize > 0 && !double.IsNaN(comboBox.FontSize)
                ? comboBox.FontSize : 14.0;

            // 1. 强行锁定 ComboBox 外部框整体高度为标准 32px，防止任何由于内部元素变化引发的上下“抽搐”
            if (double.IsNaN(comboBox.Height))
            {
                comboBox.Height = 32;
            }

            // 2. 初始化：为每一项永久绑定一个固定结构的 StackPanel 容器
            for (int i = 0; i < comboBox.Items.Count && i < hintKeys.Length; i++)
            {
                if (comboBox.Items[i] is ComboBoxItem item)
                {
                    names[i] = (item.Content as string) ?? "";

                    // 测量最长文本宽度以固定控件总宽
                    var measureBlock = new TextBlock { Text = names[i], FontSize = fontSize, TextWrapping = TextWrapping.NoWrap };
                    measureBlock.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                    maxNameWidth = Math.Max(maxNameWidth, measureBlock.DesiredSize.Width);

                    // 主标题：不设 Foreground，自动从 ComboBoxItem 继承主题感知颜色
                    var nameBlock = new TextBlock
                    {
                        Text = names[i],
                        FontSize = fontSize,
                        FontWeight = FontWeights.Normal
                    };

                    // 副标题：不设 Foreground，通过 Opacity 淡化
                    string hint = ResourceService.GetString(hintKeys[i]);
                    var hintBlock = new TextBlock
                    {
                        Text = hint,
                        FontSize = 11,
                        Opacity = 0.65,
                        Margin = new Thickness(0, 1, 0, 0),
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 200,
                        Visibility = Visibility.Collapsed
                    };

                    var panel = new StackPanel
                    {
                        Spacing = 2,
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Children = { nameBlock, hintBlock }
                    };

                    item.Content = panel;

                    // 利用元组将内部控件的引用存进 Tag，方便事件中直接提取并秒刷属性
                    item.Tag = (nameBlock, hintBlock);
                }
            }

            // 3. 展开时：一键将所有项切为“展开态”（主标题加粗 + 显示副标题）
            comboBox.DropDownOpened += (_, _) =>
            {
                foreach (var obj in comboBox.Items)
                {
                    if (obj is ComboBoxItem item && item.Tag is (TextBlock nameBlock, TextBlock hintBlock))
                    {
                        nameBlock.FontWeight = FontWeights.SemiBold;
                        hintBlock.Visibility = Visibility.Visible;
                    }
                }
            };

            // 统一的重置状态方法：将所有项切回“收起态”（主标题恢复常规细体 + 隐藏副标题）
            void ResetToCollapsedState()
            {
                foreach (var obj in comboBox.Items)
                {
                    if (obj is ComboBoxItem item && item.Tag is (TextBlock nameBlock, TextBlock hintBlock))
                    {
                        nameBlock.FontWeight = FontWeights.Normal;
                        hintBlock.Visibility = Visibility.Collapsed;
                    }
                }
            }

            // 4. 收起时（无论是正常选中收起，还是点击旁边空白处直接返回）：强制恢复常规细体
            comboBox.DropDownClosed += (_, _) => ResetToCollapsedState();

            // 5. 选择项改变时也同步重置，双重保险
            comboBox.SelectionChanged += (_, _) => ResetToCollapsedState();
        }

        // 配对方式下拉框：与拆分页协议版本一致的双栏样式（主标题 + 适配机型副标题）。
        private void PairingMethodComboBox_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not ComboBox comboBox) return;

            // 防止 NavigationCacheMode="Required" 导致页面缓存后 Loaded 事件重复触发
            comboBox.Loaded -= PairingMethodComboBox_Loaded;

            string[] names = new string[comboBox.Items.Count];
            string[] hintKeys =
            [
                "MergePage_Pairing_Filename_Hint",
                "MergePage_Pairing_Apple_Hint",
                "MergePage_Pairing_Vivo_Hint",
            ];

            double fontSize = comboBox.FontSize > 0 && !double.IsNaN(comboBox.FontSize)
                ? comboBox.FontSize : 14.0;

            if (double.IsNaN(comboBox.Height))
            {
                comboBox.Height = 32;
            }

            for (int i = 0; i < comboBox.Items.Count && i < hintKeys.Length; i++)
            {
                if (comboBox.Items[i] is ComboBoxItem item)
                {
                    names[i] = (item.Content as string) ?? "";

                    var nameBlock = new TextBlock
                    {
                        Text = names[i],
                        FontSize = fontSize,
                        FontWeight = FontWeights.Normal
                    };

                    string hint = ResourceService.GetString(hintKeys[i]);
                    var hintBlock = new TextBlock
                    {
                        Text = hint,
                        FontSize = 11,
                        Opacity = 0.65,
                        Margin = new Thickness(0, 1, 0, 0),
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 200,
                        Visibility = Visibility.Collapsed
                    };

                    var panel = new StackPanel
                    {
                        Spacing = 2,
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Children = { nameBlock, hintBlock }
                    };

                    item.Content = panel;
                    item.Tag = (nameBlock, hintBlock);
                }
            }

            comboBox.DropDownOpened += (_, _) =>
            {
                foreach (var obj in comboBox.Items)
                {
                    if (obj is ComboBoxItem item && item.Tag is (TextBlock nameBlock, TextBlock hintBlock))
                    {
                        nameBlock.FontWeight = FontWeights.SemiBold;
                        hintBlock.Visibility = Visibility.Visible;
                    }
                }
            };

            void ResetToCollapsedState()
            {
                foreach (var obj in comboBox.Items)
                {
                    if (obj is ComboBoxItem item && item.Tag is (TextBlock nameBlock, TextBlock hintBlock))
                    {
                        nameBlock.FontWeight = FontWeights.Normal;
                        hintBlock.Visibility = Visibility.Collapsed;
                    }
                }
            }

            comboBox.DropDownClosed += (_, _) => ResetToCollapsedState();
            comboBox.SelectionChanged += (_, _) => ResetToCollapsedState();
        }

        private void OutputFormatComboBox_DropDownOpened(object? sender, object e)
        {
            if (ViewModel is not { } vm) return;
            foreach (var item in vm.AvailableOutputFormats)
                item.IsExpanded = true;
        }

        private void OutputFormatComboBox_DropDownClosed(object? sender, object e)
        {
            if (ViewModel is not { } vm) return;
            foreach (var item in vm.AvailableOutputFormats)
                item.IsExpanded = false;
        }

        // ── 目录选择 ──────────────────────────────────

        // 浏览输入目录：选文件夹 → 设置 InputDirectory → 自动触发替换扫描
        private async void BrowseInput_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || ViewModel is not { } vm) return;
            btn.IsEnabled = false;
            try
            {
                var folder = await FilePickerService.PickFolderAsync();
                if (folder != null) vm.InputDirectory = folder.Path;
            }
            catch (Exception ex)
            {
                LogService.Merge($"BrowseInput failed: {ex.Message}", LogLevel.Error, ex);
                vm.ReportImportFailure(ex);
            }
            finally { btn.IsEnabled = vm.CanChangeInputDirectory; }
        }

        // 浏览输出目录按钮点击：选择文件夹并更新 ViewModel。
        // 同时自动填充原始文件移动目录默认值：在输出目录下创建语言适配的子文件夹。
        private async void BrowseOutput_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || ViewModel is not { } vm) return;
            btn.IsEnabled = false;
            try
            {
                var folder = await FilePickerService.PickFolderAsync();
                if (folder != null)
                {
                    vm.OutputDirectory = folder.Path;

                    // 同步填充原始文件移动目录默认值（仅系统自动填充时生效，不覆盖用户手动填写的值）
                    vm.AutoFillOriginalDirectory();
                }
            }
            catch (Exception ex)
            {
                LogService.Merge($"BrowseOutput failed: {ex.Message}", LogLevel.Error, ex);
            }
            finally { btn.IsEnabled = vm.CanEditOutputConfiguration; }
        }

        // 浏览原始文件存放目录
        private async void BrowseOriginalDir_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || ViewModel is not { } vm) return;
            btn.IsEnabled = false;
            try
            {
                var folder = await FilePickerService.PickFolderAsync();
                if (folder != null)
                {
                    vm.MarkOriginalDirectoryUserSet();
                    vm.OriginalDirectory = folder.Path;
                }
            }
            finally { btn.IsEnabled = vm.CanEditSelectedMode; }
        }

        // 开关切换时更新右侧状态文字（已通过 x:Bind 绑定到 ViewModel，此处仅作兜底）。
        private void Toggle_Toggled(object sender, RoutedEventArgs e)
        {
            // OverwriteStatus.Text 已通过 x:Bind 绑定到 ViewModel.OverwriteStatusText，
            // TwoWay 绑定会自动同步 ToggleSwitch.IsOn ↔ ViewModel.OverwriteExisting。
        }

        // 点击开关行（标签 + 状态文字）切换开关
        private void ToggleRow_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (sender is Panel panel)
            {
                foreach (var child in panel.Children)
                {
                    if (child is ToggleSwitch toggle)
                    {
                        toggle.IsOn = !toggle.IsOn;
                        e.Handled = true;
                        return;
                    }
                }
            }
        }

        // ════════════════════════════════════════════════════════════
        //  左侧面板拖拽（仅接受文件夹 → 替换源目录）
        // ════════════════════════════════════════════════════════════

        private void AttachDragEvents()
        {
            if (_dragEventsAttached) return;
            LeftConfigPanelBorder.DragEnter += LeftPanel_DragEnter;
            LeftConfigPanelBorder.DragOver += LeftPanel_DragOver;
            LeftConfigPanelBorder.DragLeave += LeftPanel_DragLeave;
            LeftConfigPanelBorder.Drop += LeftPanel_Drop;
            _dragEventsAttached = true;
        }

        private void DetachDragEvents()
        {
            if (!_dragEventsAttached) return;
            LeftConfigPanelBorder.DragEnter -= LeftPanel_DragEnter;
            LeftConfigPanelBorder.DragOver -= LeftPanel_DragOver;
            LeftConfigPanelBorder.DragLeave -= LeftPanel_DragLeave;
            LeftConfigPanelBorder.Drop -= LeftPanel_Drop;
            _dragEventsAttached = false;
        }

        private async void LeftPanel_DragEnter(object sender, DragEventArgs e)
        {
            _isLeftDropFolder = false;
            if (e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                var deferral = e.GetDeferral();
                try
                {
                    var items = await e.DataView.GetStorageItemsAsync();
                    _isLeftDropFolder = items.Count > 0
                        && items.All(i => i is StorageFolder);
                }
                catch { _isLeftDropFolder = false; }
                finally { deferral.Complete(); }
            }
        }

        private void LeftPanel_DragOver(object sender, DragEventArgs e)
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;

            if (_isLeftDropFolder)
            {
                e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
                e.DragUIOverride.IsGlyphVisible = true;
                e.DragUIOverride.IsCaptionVisible = false;
                LeftDragOverlay.Visibility = Visibility.Visible;
                LeftDragOverlay.Text = ResourceService.GetString("MergePage_DropFolderToReplace");
            }

            e.Handled = true;
        }

        private void LeftPanel_DragLeave(object sender, DragEventArgs e)
        {
            LeftDragOverlay.Visibility = Visibility.Collapsed;
            _isLeftDropFolder = false;
            Bindings?.Update();
            e.Handled = true;
        }

        private async void LeftPanel_Drop(object sender, DragEventArgs e)
        {
            if (ViewModel is not { } vm) return;
            try
            {
                LeftDragOverlay.Visibility = Visibility.Collapsed;

                if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
                    return;

                var items = await e.DataView.GetStorageItemsAsync();
                var folder = items.OfType<StorageFolder>().FirstOrDefault();
                if (folder != null && !string.IsNullOrEmpty(folder.Path) && Directory.Exists(folder.Path))
                {
                    vm.InputDirectory = folder.Path;
                    vm.OutputDirectory = Path.Combine(
                        folder.Path,
                        ResourceService.GetString("OutputDir_LivePhotos"));
                }
            }
            catch (Exception ex) when (LivePhotoScanSupport.CanReportOperationFailure(ex))
            {
                vm.ReportImportFailure(ex);
            }
        }

        // ── 自定义命名模板事件 ──────────────────────────────────

        // 添加命名片段：根据 Tag 创建对应类型的 NamingSegment 并加入列表。
        private async void NamingAddSegment_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel is not { } vm || !vm.CanEditSelectedMode) return;
            if (sender is not MenuFlyoutItem { Tag: string tag }) return;

            NamingSegmentType type = tag switch
            {
                "OriginalName" => NamingSegmentType.OriginalName,
                "Protocol" => NamingSegmentType.Protocol,
                "Date" => NamingSegmentType.Date,
                "Time" => NamingSegmentType.Time,
                "ExifDate" => NamingSegmentType.ExifDate,
                "ExifTime" => NamingSegmentType.ExifTime,
                "Counter" => NamingSegmentType.Counter,
                "Literal" => NamingSegmentType.Literal,
                _ => NamingSegmentType.OriginalName,
            };

            string format = type switch
            {
                NamingSegmentType.Date => "yyyyMMdd",
                NamingSegmentType.Time => "HHmmss",
                NamingSegmentType.ExifDate => "yyyyMMdd",
                NamingSegmentType.ExifTime => "HHmmss",
                NamingSegmentType.Counter => "D3",
                NamingSegmentType.Literal => await PromptForLiteralAsync(),
                _ => "",
            };

            // Literal 输入取消则跳过
            if (type == NamingSegmentType.Literal && string.IsNullOrEmpty(format))
                return;

            vm.NamingSegments.Add(new NamingSegment(type, format));
            vm.SyncSegmentsToTemplate();

            // 自动滚动左侧面板到底部
            LeftPanelScrollViewer.ChangeView(null, LeftPanelScrollViewer.ScrollableHeight, null);
        }

        // 弹出文字输入对话框（用于 Literal 类型的 segment），底部附带 token 参考。
        private async Task<string> PromptForLiteralAsync()
        {
            var textBox = new TextBox
            {
                PlaceholderText = ResourceService.GetString("MergePage_NamingTemplate_AddLiteral_Placeholder"),
                FontSize = 14,
                MinHeight = 32,
            };

            var tokenHelp = new TextBlock
            {
                Text = ResourceService.GetString("MergePage_NamingTemplate_HelpText"),
                FontSize = 11,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            };

            var panel = new StackPanel { Children = { textBox, tokenHelp } };

            var dialog = new ContentDialog
            {
                Title = ResourceService.GetString("MergePage_NamingTemplate_AddLiteral_Title"),
                Content = panel,
                PrimaryButtonText = ResourceService.GetString("Msg_Confirm"),
                CloseButtonText = ResourceService.GetString("Msg_Cancel"),
                XamlRoot = XamlRoot,
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                return textBox.Text?.Trim() ?? "";

            return "";
        }

        // 拖拽排序完成后同步模板（CanReorderItems 不会自动调用 SyncSegmentsToTemplate）。
        private void NamingSegmentList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
        {
            ViewModel?.SyncSegmentsToTemplate();
        }

        // 删除命名片段。
        private void NamingSegmentDelete_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel is not { } vm || !vm.CanEditSelectedMode) return;
            if (sender is not Button { Tag: NamingSegment segment }) return;
            vm.NamingSegments.Remove(segment);
            vm.SyncSegmentsToTemplate();
        }

        // 一键填充预设模板。
        private void NamingPreset_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel is not { } vm || !vm.CanEditSelectedMode) return;
            if (sender is not MenuFlyoutItem { Tag: string key }) return;
            if (!PresetTemplates.TryGetValue(key, out var template)) return;
            vm.CustomNamingPattern = template;
            vm.LoadSegmentsFromTemplate();
        }

        // 清空所有命名片段。
        private void NamingClear_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel is not { } vm || !vm.CanEditSelectedMode) return;
            vm.NamingSegments.Clear();
            vm.SyncSegmentsToTemplate();
        }

        // 重置为默认模板。
        private void NamingReset_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel is not { } vm || !vm.CanEditSelectedMode) return;
            vm.CustomNamingPattern = "{name}";
            vm.LoadSegmentsFromTemplate();
        }
    }
}
