using LivePhotoBox.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.ApplicationModel.Resources;
using System;
using System.Threading.Tasks;

namespace LivePhotoBox.Services
{
    /*
     * LanguageService.cs
     *
     * 多语言服务。管理界面语言的索引映射、语言覆盖切换及切换后的重启提示。
     * 支持系统跟随模式（自动检测 Windows 显示语言）和 2 种手动指定语言（简中/英语），
     * 切换后通过 PrimaryLanguageOverride 持久化，并提示用户重启生效。
     */
    public static class LanguageService
    {
        // 通过语言索引判断有效语言是否发生变化。
        // 先将索引转换为语言标签再比较，可正确处理"跟随系统"模式。
        // previousIndex: 之前选择的索引
        // currentIndex: 当前选择的索引
        // 返回: 有效语言发生变化返回 true
        public static bool HasEffectiveLanguageChanged(int previousIndex, int currentIndex)
        {
            return HasEffectiveLanguageChanged(GetEffectiveLanguage(previousIndex), GetEffectiveLanguage(currentIndex));
        }

        // 直接比较两个语言标签是否不同（忽略大小写）。
        // previousLanguageTag: 之前的语言标签
        // currentLanguageTag: 当前的语言标签
        // 返回: 两个标签不同返回 true
        public static bool HasEffectiveLanguageChanged(string previousLanguageTag, string currentLanguageTag)
        {
            return !string.Equals(previousLanguageTag, currentLanguageTag, StringComparison.OrdinalIgnoreCase);
        }

        // 将语言索引转换为 BCP-47 语言标签。
        // 索引 0 表示"跟随系统"，会遍历系统首选语言列表匹配支持的语种；
        // 索引 1-2 映射到固定语言（en-US, zh-Hans）。
        // 系统语言匹配优先级：简中 > 英语。
        // index: 语言索引（0=跟随系统，1-2=固定语言）
        // 返回: BCP-47 语言标签
        public static string GetEffectiveLanguage(int index)
        {
            // 0 = 跟随系统 (System Default)：检测当前系统 UI 语言，匹配支持语种。
            if (index == 0)
            {
                string systemLang;

                // 打包模式：走 WinRT GlobalizationPreferences（优先级列表，更精准）
                // 非打包：走 .NET CultureInfo.CurrentUICulture（无 WinRT 依赖）
                if (App.IsPackaged)
                {
                    try
                    {
                        var systemLangs = Windows.System.UserProfile.GlobalizationPreferences.Languages;
                        systemLang = systemLangs.Count > 0 ? systemLangs[0] : "en-US";
                    }
                    catch
                    {
                        systemLang = "en-US";
                    }
                }
                else
                {
                    systemLang = System.Globalization.CultureInfo.CurrentUICulture.Name;
                }

                var lowerLang = systemLang.ToLowerInvariant();
                if (lowerLang.StartsWith("zh")) return "zh-Hans";
                if (lowerLang.StartsWith("en")) return "en-US";
                return "en-US";
            }

            return index switch
            {
                1 => "en-US",
                2 => "zh-Hans",
                _ => "en-US",
            };
        }

        // 判断当前生效界面语言是否为简体中文。
        // 必须基于持久化的 LanguageIndex + GetEffectiveLanguage 计算，
        // 不能用 .NET 的 CultureInfo.CurrentUICulture（它跟系统语言走，应用内切换语言时会误判）。
        public static bool IsChineseUi()
        {
            int languageIndex = AppSettingsService.GetValue("LanguageIndex", 0);
            return GetEffectiveLanguage(languageIndex).StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        }

        // 获取当前生效的语言标签。
        // 优先返回 PrimaryLanguageOverride（用户手动设置），
        // 未设置时回退到系统首选语言的第一个条目，最后兜底为 en-US。
        // 返回: 当前语言 BCP-47 标签
        // 通过语言索引设置语言覆盖。内部转换为标签后调用 <see cref="ApplyLanguageOverride(string)"/>。
        // languageIndex: 语言索引
        public static void ApplyLanguageOverride(int languageIndex)
        {
            ApplyLanguageOverride(GetEffectiveLanguage(languageIndex));
        }

        // 设置语言覆盖。
        // WinAppSDK 1.6+ 的 Microsoft.Windows.Globalization.ApplicationLanguages
        // 在打包和非打包模式下均可工作（不同于旧版 Windows.Globalization 命名空间，
        // 后者在非打包下抛 InvalidOperationException）。
        //
        // 已知限制：
        //   - 不跨会话持久化（microsoft/WindowsAppSDK#6118），每次启动需重新设置。
        //     已通过 AppSettingsService 持久化 LanguageIndex 并在启动时调用本方法兜底。
        //   - 设置为 "" 会抛异常（microsoft/WindowsAppSDK#5335），因此"跟随系统"模式
        //     通过设置成解析后的系统语言来实现，而非清空覆盖。
        // languageTag: BCP-47 语言标签
        public static void ApplyLanguageOverride(string languageTag)
        {
            try
            {
                Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = languageTag;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[LivePhotoBox] Failed to set PrimaryLanguageOverride to '{languageTag}': {ex.Message}");
            }
        }

        // 显示语言切换确认对话框，询问用户是否立即重启应用以使语言切换完全生效。
        // 对话框文本使用目标语言显示（通过 ResourceManager 指定语言 qualifier 加载对应资源）。
        // 用户选择"重启"时标记干净关闭并调用 AppInstance.Restart 重启。
        // targetLang: 目标语言标签，用于加载对应语言的对话框文本
        public static async Task ShowRestartPromptAsync(string targetLang)
        {
            var dispatcher = App.MainWindow?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
            if (dispatcher is null)
            {
                return;
            }

            var completionSource = new TaskCompletionSource();

            if (!dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    if (App.MainWindow?.Content?.XamlRoot == null)
                    {
                        completionSource.TrySetResult();
                        return;
                    }

                    var resourceManager = new ResourceManager();
                    var resourceContext = resourceManager.CreateResourceContext();
                    resourceContext.QualifierValues["Language"] = targetLang;

                    var title = resourceManager.MainResourceMap.GetValue("Resources/RestartDialog_Title", resourceContext).ValueAsString;
                    var content = resourceManager.MainResourceMap.GetValue("Resources/RestartDialog_Content", resourceContext).ValueAsString;
                    var restartText = resourceManager.MainResourceMap.GetValue("Resources/RestartDialog_PrimaryButton", resourceContext).ValueAsString;
                    var closeText = resourceManager.MainResourceMap.GetValue("Resources/RestartDialog_CloseButton", resourceContext).ValueAsString;

                    bool restart = await DialogService.ShowDualAsync(
                        App.MainWindow.Content.XamlRoot,
                        title,
                        content,
                        primaryText: restartText,
                        closeText: closeText);
                    if (restart)
                    {
                        LogService.Info("Application restart requested after language change.", LogSource.Settings);
                        ApplicationShutdown.Request(() => Microsoft.Windows.AppLifecycle.AppInstance.Restart(""));
                    }
                }
                finally
                {
                    completionSource.TrySetResult();
                }
            }))
            {
                completionSource.TrySetResult();
            }

            await completionSource.Task;
        }
    }
}
