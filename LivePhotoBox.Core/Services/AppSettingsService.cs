using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using Windows.Storage;
using LivePhotoBox.Models;
using LogSource = LivePhotoBox.Models.LogSource;

namespace LivePhotoBox.Services
{
    /// <summary>
    /// 应用设置服务 — 持久化用户偏好的键值存储。
    ///
    /// 打包模式（MSIX）：使用 ApplicationData.LocalSettings（系统 API）。
    /// 非打包模式：回退到本地 JSON 文件存储，位于用户数据目录
    /// (%LOCALAPPDATA%\LivePhotoBox\appsettings.json)，保证可写。
    /// </summary>
    public static class AppSettingsService
    {
        /// <summary>
        /// 非打包模式下 JSON 文件的存放目录（用户数据目录，保证可写）。
        /// </summary>
        private static readonly string JsonDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LivePhotoBox");

        private static readonly string? _jsonFilePath;
        private static readonly Dictionary<string, object?> _jsonStore;
        private static readonly object _storeLock = new();
        private static readonly object _persistFileLock = new();
        private static readonly Timer _debounceTimer;
        private static bool _hasPendingJsonFlush;
        private static bool _preserveInvalidJson;
        private static readonly bool _jsonReadFailed;
        private static int _jsonWriteRetries;
        private const int DebounceFlushMs = 250;
        private const int RetryFlushMs = 1000;
        private const int MaxWriteRetries = 2;

        internal static bool IsJsonStoreReadOnly => _jsonReadFailed && LocalSettings == null;

        private static readonly Lazy<ApplicationDataContainer?> CachedLocalSettings = new(() =>
        {
            // 非打包模式统一走 JSON 文件，不用 LocalSettings。
            uint packageNameLength = 0;
            int packageStatus = GetCurrentPackageFullName(ref packageNameLength, IntPtr.Zero);
            bool isPackaged = packageStatus is 0 or 122;
            if (!isPackaged)
                return null;

            try
            {
                return ApplicationData.Current.LocalSettings;
            }
            catch
            {
                return null;
            }
        });

        static AppSettingsService()
        {
            _debounceTimer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();

            _jsonFilePath = Path.Combine(JsonDirectory, "appsettings.json");
            try
            {
                var json = File.ReadAllText(_jsonFilePath);
                _jsonStore = JsonSerializer.Deserialize<Dictionary<string, object?>>(json)
                             ?? throw new JsonException("Settings must contain a JSON object.");
                LogService.Debug($"AppSettings: loaded {_jsonStore.Count} entries from JSON file", LogSource.System);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                _jsonStore = new Dictionary<string, object?>();
            }
            catch (JsonException ex)
            {
                _jsonStore = new Dictionary<string, object?>();
                _preserveInvalidJson = true;
                LogService.Warn("AppSettings: invalid JSON; the original will be kept as appsettings.json.invalid.bak on the next save.",
                    details: ex.Message, source: LogSource.System);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _jsonStore = new Dictionary<string, object?>();
                _jsonReadFailed = true;
                LogService.Warn("AppSettings: could not read existing settings; this session will not overwrite them.", details: ex.Message, source: LogSource.System);
            }
        }

        /// <summary>
        /// 获取 LocalSettings。打包模式下可用；非打包模式返回 null。
        /// </summary>
        private static ApplicationDataContainer? LocalSettings => CachedLocalSettings.Value;

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);

        /// <summary>
        /// 读取指定键的值，若不存在或类型不匹配则返回 defaultValue。
        /// </summary>
        public static T GetValue<T>(string key, T defaultValue)
        {
            var settings = LocalSettings;
            if (settings != null)
            {
                return settings.Values.TryGetValue(key, out var rawValue) && rawValue is T typedValue
                    ? typedValue
                    : defaultValue;
            }

            // 非打包模式：从 JSON 文件读取（加锁保护并发访问）
            object? jsonValue;
            bool found;
            lock (_storeLock)
            {
                found = _jsonStore.TryGetValue(key, out jsonValue);
            }

            if (found)
            {
                // 情况 1：值已经是目标类型 T（来自 SetValue 直接写入，非 JSON 反序列化）
                if (jsonValue is T directValue)
                    return directValue;

                // 情况 2：值是 JsonElement（来自 JSON 文件反序列化），优先走零分配基本类型快路径并回写缓存
                if (jsonValue is JsonElement je)
                {
                    try
                    {
                        if (TryExtractPrimitive(je, out T parsedValue))
                        {
                            lock (_storeLock)
                            {
                                if (_jsonStore.TryGetValue(key, out var cur) && cur is JsonElement)
                                    _jsonStore[key] = parsedValue;
                            }
                            return parsedValue;
                        }

                        T deserialized = JsonSerializer.Deserialize<T>(je.GetRawText()) ?? defaultValue;
                        lock (_storeLock)
                        {
                            if (_jsonStore.TryGetValue(key, out var cur) && cur is JsonElement)
                                _jsonStore[key] = deserialized;
                        }
                        return deserialized;
                    }
                    catch (Exception ex)
                    {
                        LogService.Warn($"AppSettings: failed to deserialize key '{key}' as {typeof(T).Name}", details: ex.Message, source: LogSource.System);
                        return defaultValue;
                    }
                }
            }

            return defaultValue;
        }

        internal static int GetOptionIndex(string key, int maxIndex)
        {
            int index = GetValue(key, 0);
            return index >= 0 && index <= maxIndex ? index : 0;
        }

        /// <summary>
        /// 写入指定键的值。非打包模式采用合并防抖后台原子落盘，退出前通过 <see cref="Flush"/> 强制落盘。
        /// </summary>
        public static void SetValue<T>(string key, T value)
        {
            string logDisplay = FormatValueForLog(key, value);
            var settings = LocalSettings;
            if (settings != null)
            {
                settings.Values[key] = value;
                LogService.Debug($"AppSettings: {key} = {logDisplay}", LogSource.System);
                SettingChanged?.Invoke(key);
                return;
            }

            // 非打包模式：写入内存字典并调度合并防抖原子持久化
            lock (_storeLock)
            {
                _jsonStore[key] = value;
                _hasPendingJsonFlush = true;
                _jsonWriteRetries = 0;
            }

            LogService.Debug($"AppSettings: {key} = {logDisplay}", LogSource.System);
            ScheduleDebouncedPersist();
            SettingChanged?.Invoke(key);
        }

        /// <summary>
        /// 删除指定键的值。
        /// </summary>
        public static void RemoveValue(string key)
        {
            var settings = LocalSettings;
            if (settings != null)
            {
                settings.Values.Remove(key);
                LogService.Debug($"AppSettings: removed {key}", LogSource.System);
                SettingChanged?.Invoke(key);
                return;
            }

            // 非打包模式：从 JSON 文件移除
            bool removed;
            lock (_storeLock)
            {
                removed = _jsonStore.Remove(key);
                if (removed)
                {
                    _hasPendingJsonFlush = true;
                    _jsonWriteRetries = 0;
                }
            }

            if (removed)
            {
                LogService.Debug($"AppSettings: removed {key}", LogSource.System);
                ScheduleDebouncedPersist();
                SettingChanged?.Invoke(key);
            }
        }

        /// <summary>
        /// 合成页面是否支持双文件协议（Apple Live Photo、vivo 旧版双文件）的实验功能开关键名。
        /// </summary>
        public const string KeyEnableExperimentalMergeDualFile = "IsExperimentalMergeDualFileEnabled";

        /// <summary>
        /// 单项设置值变更后触发的事件。参数为变更的设置键名。
        /// </summary>
        public static event Action<string>? SettingChanged;

        /// <summary>
        /// 清空所有设置后触发的事件。各 ViewModel 订阅此事件以刷新 UI 状态。
        /// </summary>
        public static event Action? SettingsCleared;

        /// <summary>
        /// 清空所有设置。
        /// </summary>
        public static void ClearAll()
        {
            var settings = LocalSettings;
            if (settings != null)
            {
                settings.Values.Clear();
            }
            else
            {
                lock (_storeLock)
                {
                    _jsonStore.Clear();
                    _hasPendingJsonFlush = true;
                    _jsonWriteRetries = 0;
                }
                Flush();
            }

            LogService.Debug("AppSettings: all settings cleared", LogSource.System);
            SettingsCleared?.Invoke();
        }

        /// <summary>
        /// 立即将所有未落盘的非打包配置原子写入磁盘（供关窗退出、重启及测试调用）。
        /// </summary>
        public static void Flush() => TryFlush();

        internal static bool TryFlush()
        {
            if (LocalSettings != null || string.IsNullOrEmpty(_jsonFilePath))
                return true;

            // Serialize and write in the same order, without holding the store lock during I/O.
            lock (_persistFileLock)
            {
                string jsonSnapshot;
                lock (_storeLock)
                {
                    if (!_hasPendingJsonFlush)
                        return true;
                    if (_jsonReadFailed)
                        return false;

                    try
                    {
                        jsonSnapshot = JsonSerializer.Serialize(_jsonStore);
                        _hasPendingJsonFlush = false;
                    }
                    catch (Exception ex) when (ex is JsonException or NotSupportedException)
                    {
                        LogService.Warn("AppSettings: failed to serialize JSON store", details: ex.Message, source: LogSource.System);
                        return false;
                    }
                }

                if (WriteJsonAtomically(_jsonFilePath, jsonSnapshot))
                    return true;

                lock (_storeLock)
                {
                    _hasPendingJsonFlush = true;
                    if (_jsonWriteRetries < MaxWriteRetries)
                    {
                        _jsonWriteRetries++;
                        _debounceTimer.Change(RetryFlushMs, Timeout.Infinite);
                    }
                }
                return false;
            }
        }

        internal static void PruneAbandonedTemporaryWrites()
        {
            var directory = new DirectoryInfo(JsonDirectory);
            try
            {
                if (!directory.Exists || (directory.Attributes & System.IO.FileAttributes.ReparsePoint) != 0)
                    return;

                DateTime cutoff = DateTime.UtcNow.AddDays(-7);
                foreach (FileInfo file in directory.EnumerateFiles("appsettings.*.tmp"))
                {
                    if (file.LastWriteTimeUtc > cutoff)
                        continue;
                    string[] parts = file.Name.Split('.');
                    if (parts.Length != 4 || !int.TryParse(parts[1], out int pid) || pid <= 0 ||
                        !Guid.TryParseExact(parts[2], "N", out _))
                        continue;
                    try
                    {
                        using var owner = Process.GetProcessById(pid);
                    }
                    catch (ArgumentException)
                    {
                        try { file.Delete(); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogService.Debug($"Settings temp-file cleanup deferred: {ex.Message}", LogSource.System);
            }
        }

        internal static bool IsSensitiveKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return false;

            return key.Contains("Token", StringComparison.OrdinalIgnoreCase) ||
                   key.Contains("Secret", StringComparison.OrdinalIgnoreCase) ||
                   key.Contains("Password", StringComparison.OrdinalIgnoreCase) ||
                   key.Contains("Credential", StringComparison.OrdinalIgnoreCase);
        }

        internal static string FormatValueForLog<T>(string key, T value)
        {
            if (IsSensitiveKey(key))
                return value == null || string.IsNullOrEmpty(value.ToString()) ? "(empty)" : "***";

            return value?.ToString() ?? "(null)";
        }

        private static void ScheduleDebouncedPersist()
        {
            if (!_jsonReadFailed)
                _debounceTimer.Change(DebounceFlushMs, Timeout.Infinite);
        }

        private static bool TryExtractPrimitive<T>(JsonElement je, out T value)
        {
            Type t = typeof(T);
            if (t == typeof(string) && je.ValueKind == JsonValueKind.String)
            {
                value = (T)(object)(je.GetString() ?? string.Empty);
                return true;
            }
            if (t == typeof(bool) && (je.ValueKind == JsonValueKind.True || je.ValueKind == JsonValueKind.False))
            {
                value = (T)(object)je.GetBoolean();
                return true;
            }
            if (t == typeof(int) && je.ValueKind == JsonValueKind.Number && je.TryGetInt32(out int i))
            {
                value = (T)(object)i;
                return true;
            }
            if (t == typeof(long) && je.ValueKind == JsonValueKind.Number && je.TryGetInt64(out long l))
            {
                value = (T)(object)l;
                return true;
            }
            if (t == typeof(double) && je.ValueKind == JsonValueKind.Number && je.TryGetDouble(out double d))
            {
                value = (T)(object)d;
                return true;
            }
            value = default!;
            return false;
        }

        private static bool WriteJsonAtomically(string targetPath, string json)
        {
            string? tempPath = null;
            try
            {
                Directory.CreateDirectory(JsonDirectory);
                tempPath = Path.Combine(JsonDirectory, $"appsettings.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
                byte[] utf8 = new UTF8Encoding(false).GetBytes(json);
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096))
                {
                    fs.Write(utf8, 0, utf8.Length);
                    fs.Flush(flushToDisk: true);
                }

                if (_preserveInvalidJson && File.Exists(targetPath))
                {
                    File.Replace(tempPath, targetPath, targetPath + ".invalid.bak");
                    _preserveInvalidJson = false;
                }
                else
                {
                    _preserveInvalidJson = false;
                    File.Move(tempPath, targetPath, overwrite: true);
                }
                tempPath = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogService.Warn("AppSettings: failed to persist JSON file", details: ex.Message, source: LogSource.System);
                return false;
            }
            finally
            {
                if (tempPath != null)
                {
                    try { File.Delete(tempPath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
    }
}
