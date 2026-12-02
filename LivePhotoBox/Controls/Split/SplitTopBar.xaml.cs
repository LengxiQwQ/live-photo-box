using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Linq;

namespace LivePhotoBox.Controls.Split
{
    /// <summary>
    /// 拆分页顶部操作栏：承载标题、帮助教程触发、添加文件及主次批处理操作按钮。
    /// </summary>
    public sealed partial class SplitTopBar : UserControl
    {
        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register(
                nameof(ViewModel),
                typeof(SplitViewModel),
                typeof(SplitTopBar),
                new PropertyMetadata(null, OnViewModelChanged));

        public SplitViewModel? ViewModel
        {
            get => (SplitViewModel?)GetValue(ViewModelProperty);
            set => SetValue(ViewModelProperty, value);
        }

        /// <summary>点击顶部帮助按钮时触发，由父页面负责打开/关闭引导教程。</summary>
        public event RoutedEventHandler? HelpRequested;

        public SplitTopBar()
        {
            InitializeComponent();
        }

        private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SplitTopBar control)
                control.Bindings.Update();
        }

        /// <summary>解析供引导教程 TeachingTip 锚定的顶栏控件。</summary>
        public FrameworkElement? ResolveTutorialTarget(string name) => name switch
        {
            nameof(StartSplitButton) => StartSplitButton,
            _ => null,
        };

        /// <summary>供键盘快捷键（Ctrl+O）复用“添加文件”弹窗逻辑。</summary>
        public void TriggerAddFiles() => AddFiles_Click(AddFilesButton, new RoutedEventArgs());

        private void HelpBtn_Click(object sender, RoutedEventArgs e)
        {
            HelpRequested?.Invoke(this, e);
        }

        // "添加文件"：多选图片文件 → 追加到队列
        // 自动设置输出目录为第一个文件所在目录下的子文件夹（与拖拽行为一致）
        private async void AddFiles_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || ViewModel is not { } vm || App.MainWindow is not { } mainWindow) return;
            btn.IsEnabled = false;
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(mainWindow);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                picker.FileTypeFilter.Add(".heic");
                picker.FileTypeFilter.Add(".heif");
                picker.FileTypeFilter.Add(".mov");
                picker.FileTypeFilter.Add(".mp4");
                var files = await picker.PickMultipleFilesAsync();
                if (files.Count > 0)
                {
                    var paths = files.Select(f => f.Path).ToList();
                    var wasEmpty = vm.Tasks.Count == 0;
                    await vm.AddFilesToQueueAsync(paths);

                    // 队列从空变为有内容时，自动设置输出目录为第一个文件所在目录下的子文件夹
                    if (wasEmpty && vm.Tasks.Count > 0)
                    {
                        var firstFileDir = Path.GetDirectoryName(paths[0]);
                        if (!string.IsNullOrEmpty(firstFileDir))
                        {
                            vm.OutputDirectory = Path.Combine(
                                firstFileDir,
                                ResourceService.GetString("OutputDir_SplitPhotos"));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.Split($"AddFiles failed: {ex.Message}", LogLevel.Error, ex);
                vm.ReportImportFailure(ex);
            }
            finally { btn.IsEnabled = true; }
        }
    }
}
