/*
 * SettingsPage.xaml.cs
 *
 * 设置页面（现代版）的代码后置。
 * 负责装配 4 个领域分区 UserControl（外观与个性化、核心工作流、系统与示例、调试工具区），
 * 处理来自其他页面的深链导航滚动高亮，以及转发共享的自动更新对话框入口。
 *
 * 对应 ViewModel：SettingsViewModel
 */

using LivePhotoBox.Controls.Settings;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.UI;

namespace LivePhotoBox.Views
{
    public sealed partial class SettingsPage : Page
    {
        // 关联的 SettingsViewModel
        public SettingsViewModel ViewModel => AppViewModel.Instance.Settings;

        public SettingsPage()
        {
            InitializeComponent();
        }

        // 接收来自其他页面的导航参数，自动滚动到指定设置区域。
        // 分类标题使用顶部对齐，具体卡片使用居中对齐。
        // 滚动完成后会有短暂高亮闪烁，提示用户目标位置。
        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            if (e.Parameter is not string target)
                return;

            UIElement? scrollTarget = null;
            Border? highlightBorder = null;

            switch (target)
            {
                case "Merge":
                    scrollTarget = WorkflowSection.MergeSectionAnchor;
                    break;
                case "Repair":
                    scrollTarget = WorkflowSection.RepairSectionAnchor;
                    break;
                case "SampleContent":
                    scrollTarget = SystemSection.SampleContentSectionAnchor;
                    break;
                default:
                    return;
            }

            // 等待布局完成，然后滚动到目标位置
            _ = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
            {
                try
                {
                    // 强制布局更新，确保 TransformToVisual 结果准确
                    ContentPanel.UpdateLayout();
                    await Task.Delay(30);

                    GeneralTransform transform = scrollTarget.TransformToVisual(ContentPanel);
                    double targetY = Math.Max(0, transform.TransformPoint(new Point(0, 0)).Y);
                    PageScrollViewer.ChangeView(null, targetY, null, true);
                }
                catch { /* 页面已销毁时静默忽略 */ }
            });

            _ = HighlightTargetAsync(highlightBorder);
        }

        // 滚动到位后短暂高亮目标区域。
        // highlightBorder 为 null 时仅滚动不闪烁（适用于分类标题跳转）。
        private static async Task HighlightTargetAsync(Border? highlightBorder)
        {
            if (highlightBorder == null) return;

            try
            {
                await Task.Delay(550);

                var accentColor = (Color)Application.Current.Resources["SystemAccentColor"];
                var highlightFrom = Color.FromArgb(35, accentColor.R, accentColor.G, accentColor.B);

                highlightBorder.Background = new SolidColorBrush(highlightFrom);

                await Task.Delay(400);

                var storyboard = new Storyboard();
                var animation = new ColorAnimation
                {
                    From = highlightFrom,
                    To = Colors.Transparent,
                    Duration = new Duration(TimeSpan.FromMilliseconds(800)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(animation, highlightBorder);
                Storyboard.SetTargetProperty(animation, "(Border.Background).(SolidColorBrush.Color)");
                storyboard.Children.Add(animation);
                storyboard.Begin();
            }
            catch (Exception ex)
            {
                LogService.Debug($"HighlightTarget animation failed: {ex.Message}", LogSource.UI);
            }
        }

        // 恢复默认设置后滚动回顶部
        private void DebugSection_SettingsRestored(object? sender, EventArgs e)
        {
            PageScrollViewer.ChangeView(null, 0, null, true);
        }

        // ── 自动更新共享入口（供 App.xaml.cs 与 AboutPage.xaml.cs 复用） ──

        internal static Task PerformUpdateCheckAndShowDialogAsync(XamlRoot xamlRoot) =>
            SettingsUpdateDialogCoordinator.PerformUpdateCheckAndShowDialogAsync(xamlRoot);

        internal static Task HandleUpdateCheckResultAsync(
            XamlRoot xamlRoot,
            GitHubReleaseResponse? release,
            bool isManualCheck = false) =>
            SettingsUpdateDialogCoordinator.HandleUpdateCheckResultAsync(xamlRoot, release, isManualCheck);
    }
}
