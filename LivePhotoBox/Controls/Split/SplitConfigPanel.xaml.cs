using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;

namespace LivePhotoBox.Controls.Split
{
    /// <summary>
    /// 拆分页左侧配置面板：管理目录选择、匹配协议、输出协议与格式、自定义命名模板、完成后操作及文件夹拖拽替换。
    /// </summary>
    public sealed partial class SplitConfigPanel : UserControl
    {
        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register(
                nameof(ViewModel),
                typeof(SplitViewModel),
                typeof(SplitConfigPanel),
                new PropertyMetadata(null, OnViewModelChanged));

        public SplitViewModel? ViewModel
        {
            get => (SplitViewModel?)GetValue(ViewModelProperty);
            set => SetValue(ViewModelProperty, value);
        }

        private bool _dragEventsHooked;
        private bool _isLeftDropFolder;

        // 预设模板映射（Tag 标识 → 模板字符串）。拆分页不使用 {protocol} 后缀。
        private static readonly Dictionary<string, string> PresetTemplates = new()
        {
            ["Default"]   = "{name}",
            ["LivePhoto"] = "LivePhoto{date}{counter:D3}",
            ["Timestamp"] = "{date}_{time}_{counter:D3}",
            ["Full"]      = "{name}_{date}_{time}",
        };

        public SplitConfigPanel()
        {
            InitializeComponent();

            // 初始化 ToggleSwitch 状态（彻底移除开/关占位）
            OverwriteToggle.OnContent = null;
            OverwriteToggle.OffContent = null;

            Loaded += SplitConfigPanel_Loaded;
            Unloaded += SplitConfigPanel_Unloaded;
        }

        private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SplitConfigPanel control)
                control.Bindings.Update();
        }

        /// <summary>解析供引导教程 TeachingTip 锚定的左侧配置区控件。</summary>
        public FrameworkElement? ResolveTutorialTarget(string name) => name switch
        {
            nameof(InputOutputSection) => InputOutputSection,
            nameof(MatchProtocolComboBox) => MatchProtocolComboBox,
            nameof(ProtocolComboBox) => ProtocolComboBox,
            nameof(OutputFormatComboBox) => OutputFormatComboBox,
            nameof(CustomNamingSection) => CustomNamingSection,
            _ => null,
        };

        /// <summary>供键盘快捷键（Ctrl+Shift+O）复用浏览输入目录逻辑。</summary>
        public void TriggerBrowseInput() => BrowseInput_Click(BrowseInputButton, new RoutedEventArgs());

        /// <summary>供键盘快捷键（Alt+O）复用浏览输出目录逻辑。</summary>
        public void TriggerBrowseOutput() => BrowseOutput_Click(BrowseOutputButton, new RoutedEventArgs());

        private void SplitConfigPanel_Loaded(object sender, RoutedEventArgs e)
        {
            LeftPanelScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Visible;

            // 英文模式下"清除"和"默认"按钮只显示图标，隐藏文字
            var textVisibility = LanguageService.IsChineseUi() ? Visibility.Visible : Visibility.Collapsed;
            NamingClearBtnText.Visibility = textVisibility;
            NamingResetBtnText.Visibility = textVisibility;

            AttachDragEvents();
        }

        private void SplitConfigPanel_Unloaded(object sender, RoutedEventArgs e)
        {
            DetachDragEvents();
        }

        // ── 下拉框品牌说明副标题 ──────────────────────────────────

        // 输出协议下拉框加载完成后注入品牌说明副标题。
        private void ProtocolComboBox_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not ComboBox comboBox) return;

            // 防止 NavigationCacheMode="Required" 导致页面缓存后 Loaded 事件重复触发
            comboBox.Loaded -= ProtocolComboBox_Loaded;

            string[] hintKeys = ["SplitPage_Protocol_None_Hint", "SplitPage_Protocol_Apple_Hint", "SplitPage_Protocol_Vivo_Hint"];
            double fontSize = comboBox.FontSize > 0 && !double.IsNaN(comboBox.FontSize)
                ? comboBox.FontSize : 14.0;

            if (double.IsNaN(comboBox.Height))
            {
                comboBox.Height = 32;
            }

            AttachComboBoxHints(comboBox, hintKeys, fontSize);
        }

        // 匹配方式下拉框加载完成后注入品牌说明副标题（首项"所有单文件"，其余复用协议项提示）。
        private void MatchProtocolComboBox_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not ComboBox comboBox) return;
            comboBox.Loaded -= MatchProtocolComboBox_Loaded;

            string[] hintKeys =
            [
                "SplitPage_Match_All_Hint",
                "SplitPage_Match_Fusion_Hint",
                "SplitPage_Match_V1_Hint",
                "SplitPage_Match_V2_Hint",
                "SplitPage_Match_Oppo_Hint",
                "SplitPage_Match_Vivo_Hint",
                "SplitPage_Match_Samsung_Hint",
                "SplitPage_Match_Huawei_Hint",
            ];

            double fontSize = comboBox.FontSize > 0 && !double.IsNaN(comboBox.FontSize)
                ? comboBox.FontSize : 14.0;

            AttachComboBoxHints(comboBox, hintKeys, fontSize);
        }

        private static void AttachComboBoxHints(ComboBox comboBox, string[] hintKeys, double fontSize)
        {
            for (int i = 0; i < comboBox.Items.Count && i < hintKeys.Length; i++)
            {
                if (comboBox.Items[i] is ComboBoxItem item)
                {
                    string name = (item.Content as string) ?? "";
                    var nameBlock = new TextBlock
                    {
                        Text = name,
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

        // ── 目录选择与开关交互 ──────────────────────────────────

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
                LogService.Split($"BrowseInput failed: {ex.Message}", LogLevel.Error, ex);
                vm.ReportImportFailure(ex);
            }
            finally { btn.IsEnabled = true; }
        }

        // 浏览输出目录按钮点击：选择文件夹并更新 ViewModel，同时自动填充原始文件移动目录默认值。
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
                    vm.AutoFillOriginalDirectory();
                }
            }
            catch (Exception ex)
            {
                LogService.Split($"BrowseOutput failed: {ex.Message}", LogLevel.Error, ex);
            }
            finally { btn.IsEnabled = true; }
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
            catch (Exception ex)
            {
                LogService.Split($"BrowseOriginalDir failed: {ex.Message}", LogLevel.Error, ex);
            }
            finally { btn.IsEnabled = true; }
        }

        // 开关切换时更新右侧状态文字（已通过 x:Bind 绑定到 ViewModel，此处仅作兜底）。
        private void Toggle_Toggled(object sender, RoutedEventArgs e)
        {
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

        // ── 自定义命名模板事件 ──────────────────────────────────

        // 添加命名片段：根据 Tag 创建对应类型的 NamingSegment 并加入列表。
        private async void NamingAddSegment_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel is not { } vm || !vm.CanEditSelectedMode) return;
            if (sender is not MenuFlyoutItem { Tag: string tag }) return;

            NamingSegmentType type = tag switch
            {
                "OriginalName" => NamingSegmentType.OriginalName,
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

            if (type == NamingSegmentType.Literal && string.IsNullOrEmpty(format))
                return;

            vm.NamingSegments.Add(new NamingSegment(type, format));
            vm.SyncSegmentsToTemplate();

            LeftPanelScrollViewer.ChangeView(null, LeftPanelScrollViewer.ScrollableHeight, null);
        }

        // 弹出文字输入对话框（用于 Literal 类型的 segment），底部附带 token 参考。
        private async Task<string> PromptForLiteralAsync()
        {
            var textBox = new TextBox
            {
                PlaceholderText = ResourceService.GetString("SplitPage_NamingTemplate_AddLiteral_Placeholder"),
                FontSize = 14,
                MinHeight = 32,
            };

            var tokenHelp = new TextBlock
            {
                Text = ResourceService.GetString("SplitPage_NamingTemplate_HelpText"),
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            };

            var panel = new StackPanel { Children = { textBox, tokenHelp } };

            var dialog = new ContentDialog
            {
                Title = ResourceService.GetString("SplitPage_NamingTemplate_AddLiteral_Title"),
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

        // 拖拽排序完成后同步模板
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

        // ── 左侧面板拖拽（仅接受文件夹 → 替换源目录） ──

        private void AttachDragEvents()
        {
            if (_dragEventsHooked) return;
            LeftConfigPanel.DragEnter += LeftPanel_DragEnter;
            LeftConfigPanel.DragOver += LeftPanel_DragOver;
            LeftConfigPanel.DragLeave += LeftPanel_DragLeave;
            LeftConfigPanel.Drop += LeftPanel_Drop;
            _dragEventsHooked = true;
        }

        private void DetachDragEvents()
        {
            if (!_dragEventsHooked) return;
            LeftConfigPanel.DragEnter -= LeftPanel_DragEnter;
            LeftConfigPanel.DragOver -= LeftPanel_DragOver;
            LeftConfigPanel.DragLeave -= LeftPanel_DragLeave;
            LeftConfigPanel.Drop -= LeftPanel_Drop;
            _dragEventsHooked = false;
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
                LeftDragOverlay.Text = ResourceService.GetString("SplitPage_DropFolderToReplace");
            }

            e.Handled = true;
        }

        private void LeftPanel_DragLeave(object sender, DragEventArgs e)
        {
            LeftDragOverlay.Visibility = Visibility.Collapsed;
            _isLeftDropFolder = false;
            Bindings.Update();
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
                        ResourceService.GetString("OutputDir_SplitPhotos"));
                }
            }
            catch (Exception ex) when (LivePhotoScanSupport.CanReportOperationFailure(ex))
            {
                vm.ReportImportFailure(ex);
            }
        }
    }
}
