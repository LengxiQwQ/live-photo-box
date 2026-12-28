using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using Windows.Devices.Display.Core;
using Windows.Devices.Enumeration;
using LogSource = LivePhotoBox.Models.LogSource;

namespace LivePhotoBox.Services
{
    // 硬件检测服务 - 检测系统中的 CPU、GPU 等硬件信息
    public static class HardwareService
    {
        // 硬件类型
        public enum HardwareType
        {
            Cpu,
            Gpu,
            Automatic
        }

        // 硬件加速器信息
        public class HardwareInfo
        {
            public string Name { get; set; } = string.Empty;
            public string Description { get; set; } = string.Empty;
            public HardwareType Type { get; set; }
            public bool IsHardwareEncodingSupported { get; set; }
            public string? FfmpegEncoder { get; set; }
            public string? DeviceInstanceId { get; init; }
            public ulong AdapterLuid { get; init; }
            public uint VendorId { get; init; }
            public string? DriverVersion { get; set; }
        }

        private static List<HardwareInfo>? _cachedHardwareList;
        private static List<HardwareInfo>? _cachedDetectedGpus;
        private static readonly object _hwLock = new();
        private static HashSet<string>? _cachedEncoders;
        private static readonly object _encLock = new();
        private const string VideoHardwareKey = "VideoTranscodeHardware";
        public const string CpuVideoHardware = "cpu";

        // 异步获取所有可用的硬件加速器（不阻塞 UI 线程）
        public static Task<List<HardwareInfo>> GetAvailableHardwareAsync()
        {
            return Task.Run(() => GetAvailableHardware());
        }

        // 获取所有可用的硬件加速器（线程安全，带缓存）。
        // 首次调用执行 Windows 设备枚举与编码器探测，后续调用直接返回缓存。
        // 使用双检锁确保多个并发调用者不会重复执行检测。
        public static List<HardwareInfo> GetAvailableHardware()
        {
            var cached = Volatile.Read(ref _cachedHardwareList);
            if (cached != null)
                return cached;

            lock (_hwLock)
            {
                if (_cachedHardwareList != null)
                    return _cachedHardwareList;

                var hardware = new List<HardwareInfo>
                {
                    DetectCpu() ?? new HardwareInfo { Name = "CPU", Type = HardwareType.Cpu }
                };

                var allPhysicalGpus = GetOrDetectPhysicalGpusLocked();
                var gpus = allPhysicalGpus
                    .Where(g => GetGpuPerformanceScore(g.VendorId) > 0 && g.IsHardwareEncodingSupported)
                    .OrderByDescending(g => GetGpuPerformanceScore(g.VendorId))
                    .ToList();
                hardware.AddRange(gpus);

                // 单行紧凑汇总 — 包含 CPU 名称/核心数、GPU 名称/编码器
                var cpuName = hardware.FirstOrDefault(h => h.Type == HardwareType.Cpu)?.Name ?? "Unknown";
                var gpuParts = hardware.Where(h => h.Type == HardwareType.Gpu).Select(g =>
                {
                    var enc = g.IsHardwareEncodingSupported && !string.IsNullOrEmpty(g.FfmpegEncoder)
                        ? $" ({g.FfmpegEncoder})" : "";
                    return $"{g.Name}{enc}";
                });
                var gpuSection = gpuParts.Any() ? $"; GPU(s): {string.Join(", ", gpuParts)}" : "";
                LogService.Info($"Hardware: {cpuName} ({Environment.ProcessorCount} cores){gpuSection}", LogSource.System);

                _cachedHardwareList = hardware;
                return hardware;
            }
        }

        private static volatile bool _driverVersionsPopulated;

        private static List<HardwareInfo> GetOrDetectPhysicalGpusLocked()
        {
            if (_cachedDetectedGpus == null)
            {
                _cachedDetectedGpus = DetectGpus(includeAllPhysical: true)
                    .OrderByDescending(g => GetDetectedGpuPriority(g.VendorId))
                    .ToList();
                _driverVersionsPopulated = false;
            }
            return _cachedDetectedGpus;
        }

        internal static List<HardwareInfo> GetDetectedGpus()
        {
            var cached = Volatile.Read(ref _cachedDetectedGpus);
            if (cached != null && _driverVersionsPopulated)
                return cached;

            lock (_hwLock)
            {
                var detected = GetOrDetectPhysicalGpusLocked();
                if (!_driverVersionsPopulated)
                {
                    PopulatePrimaryGpuDriverVersion(detected);
                    _driverVersionsPopulated = true;
                }
                return detected;
            }
        }

        private static int GetGpuPerformanceScore(uint vendorId) => vendorId switch
        {
            0x10de => 300,
            0x1002 => 200,
            0x8086 => 100,
            _ => 0
        };

        private static int GetDetectedGpuPriority(uint vendorId) => vendorId switch
        {
            0x10de => 400,
            0x1002 => 300,
            0x8086 => 200,
            0x5143 or 0x4d4f => 150,
            _ => 100
        };

        private static bool IsMicrosoftBasicAdapter(uint vendorId, string? name)
        {
            if (vendorId == 0x1414) return true;
            if (!string.IsNullOrWhiteSpace(name) &&
                (name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase)))
                return true;
            return vendorId == 0 && string.IsNullOrWhiteSpace(name);
        }

        // 检测 CPU 信息
        private static HardwareInfo? DetectCpu()
        {
            try
            {
                string cpuName = GetCpuName();
                if (string.IsNullOrEmpty(cpuName))
                {
                    cpuName = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "Unknown CPU";
                }

                // 获取逻辑处理器数量
                int processorCount = Environment.ProcessorCount;

                return new HardwareInfo
                {
                    Name = cpuName,
                    Description = $"{processorCount} {ResourceService.GetString("SettingsPage_Transcode_Hardware_Threads.Text")}",
                    Type = HardwareType.Cpu,
                    IsHardwareEncodingSupported = false,
                    FfmpegEncoder = null
                };
            }
            catch (Exception ex)
            {
                LogService.Warn($"DetectCpu error: {ex.Message}", source: LogSource.System);
                return null;
            }
        }

        // Keep the persistent PnP identity separate from the current Windows adapter LUID.
        private static List<HardwareInfo> DetectGpus(bool includeAllPhysical = false)
        {
            var gpus = new List<HardwareInfo>();
            const string instanceIdKey = "System.Devices.DeviceInstanceId";

            try
            {
                uint compiledEncoders = 0;
                try
                {
                    compiledEncoders = NativeRuntime.ProbeVideoHardwareEncoders().CompiledFlags;
                }
                catch (Exception ex)
                {
                    if (!includeAllPhysical) throw;
                    LogService.Debug($"Native encoder probe unavailable during GPU inventory: {ex.Message}", LogSource.System);
                }

                using var manager = DisplayManager.Create(DisplayManagerOptions.None);
                foreach (DisplayAdapter adapter in manager.GetCurrentAdapters())
                {
                    if (!includeAllPhysical && GetGpuPerformanceScore(adapter.PciVendorId) == 0)
                        continue;
                    if (includeAllPhysical && adapter.PciVendorId == 0x1414)
                        continue;

                    try
                    {
                        string path = adapter.DeviceInterfacePath;
                        if (string.IsNullOrEmpty(path))
                            continue;

                        var device = DeviceInformation.CreateFromIdAsync(
                            path, [instanceIdKey], DeviceInformationKind.DeviceInterface).AsTask().GetAwaiter().GetResult();
                        if (!device.Properties.TryGetValue(instanceIdKey, out object? value) || value is not string instanceId)
                            continue;

                        var parent = DeviceInformation.CreateFromIdAsync(
                            instanceId, [], DeviceInformationKind.Device).AsTask().GetAwaiter().GetResult();
                        if (includeAllPhysical && IsMicrosoftBasicAdapter(adapter.PciVendorId, parent.Name))
                            continue;

                        string? encoder = GetCandidateEncoder(adapter.PciVendorId, compiledEncoders);
                        var id = adapter.Id;
                        gpus.Add(new HardwareInfo
                        {
                            Name = parent.Name,
                            Description = parent.Name,
                            Type = HardwareType.Gpu,
                            IsHardwareEncodingSupported = encoder != null,
                            FfmpegEncoder = encoder,
                            VendorId = adapter.PciVendorId,
                            DeviceInstanceId = instanceId,
                            AdapterLuid = ((ulong)unchecked((uint)id.HighPart) << 32) | id.LowPart
                        });
                    }
                    catch (Exception ex)
                    {
                        LogService.Debug($"Could not identify display adapter: {ex.Message}", LogSource.System);
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.Warn($"Windows display adapter enumeration failed: {ex.Message}", source: LogSource.System);
            }

            return gpus;
        }

        public static HashSet<string> GetAvailableEncoders()
        {
            var cached = Volatile.Read(ref _cachedEncoders);
            if (cached != null)
                return new HashSet<string>(cached, StringComparer.OrdinalIgnoreCase);

            lock (_encLock)
            {
                if (_cachedEncoders == null)
                {
                    var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        var caps = NativeRuntime.ProbeVideoHardwareEncoders();
                        if (caps.HasH264Nvenc) found.Add("h264_nvenc");
                        if (caps.HasHevcNvenc) found.Add("hevc_nvenc");
                        if (caps.HasH264Mf) found.Add("h264_mf");
                        if (caps.HasHevcMf) found.Add("hevc_mf");
                    }
                    catch (Exception ex)
                    {
                        LogService.Warn($"Native hardware encoder probe error: {ex.Message}", source: LogSource.System);
                    }
                    _cachedEncoders = found;
                }
                return new HashSet<string>(_cachedEncoders, StringComparer.OrdinalIgnoreCase);
            }
        }

        // 是否在产品转码流程中优先使用 GPU 硬件编码（支持环境变量覆盖与设置页 CPU 强制选择）。
        public static bool ShouldPreferHardwareAcceleration()
        {
            string? preference = GetVideoHardwarePreference();
            if (preference == CpuVideoHardware)
                return false;

            string? envMode = Environment.GetEnvironmentVariable("LPB_VIDEO_HARDWARE_MODE");
            if (!string.IsNullOrWhiteSpace(envMode))
            {
                string trimmed = envMode.Trim();
                if (trimmed.Equals("software", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("cpu", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("off", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("0", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                if (trimmed.Equals("hardware", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("gpu", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("on", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return true;
        }

        public static string? GetVideoHardwarePreference()
        {
            string? saved = AppSettingsService.GetValue<string?>(VideoHardwareKey, null);
            if (saved != null)
                return saved.Length == 0 ? null : saved;

            // The legacy GPU entry was written even for automatic recommendations.
            // Only the legacy software slot can be restored without guessing a device.
            int oldIndex = AppSettingsService.GetValue("SplitHardwareIndex", -1);
            string oldEncoder = AppSettingsService.GetValue("SplitHardwareEncoder", string.Empty);
            return oldIndex >= 0 && string.IsNullOrWhiteSpace(oldEncoder) ? CpuVideoHardware : null;
        }

        public static void SaveVideoHardwarePreference(HardwareInfo hardware)
        {
            string? device = hardware.Type switch
            {
                HardwareType.Cpu => CpuVideoHardware,
                HardwareType.Automatic => string.Empty,
                _ => hardware.DeviceInstanceId
            };
            if (device != null)
                AppSettingsService.SetValue(VideoHardwareKey, device);
        }

        internal static HardwareInfo[] GetVideoEncoderAdapters(string? preference)
        {
            return GetAvailableHardware()
                .Where(adapter => adapter.Type == HardwareType.Gpu && adapter.AdapterLuid != 0
                    && (preference == null || string.Equals(
                        adapter.DeviceInstanceId, preference, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
        }

        // The actual codec and driver are validated for this adapter when it is opened.
        private static string? GetCandidateEncoder(uint vendorId, uint compiled)
        {
            if (vendorId == 0x10de)
            {
                if ((compiled & NativeVideoHardwareCapabilities.HevcNvencBit) != 0) return "hevc_nvenc";
                if ((compiled & NativeVideoHardwareCapabilities.H264NvencBit) != 0) return "h264_nvenc";
            }

            if ((compiled & NativeVideoHardwareCapabilities.HevcMfBit) != 0) return "hevc_mf";
            if ((compiled & NativeVideoHardwareCapabilities.H264MfBit) != 0) return "h264_mf";
            return null;
        }

        private static void PopulatePrimaryGpuDriverVersion(List<HardwareInfo> gpus)
        {
            if (gpus.Count == 0) return;
            try
            {
                var controllers = new List<(string Name, string PnpId, string DriverVersion)>();
                using var searcher = new ManagementObjectSearcher("SELECT Name, PNPDeviceID, DriverVersion FROM Win32_VideoController");
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        string driver = obj["DriverVersion"]?.ToString()?.Trim() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(driver)) continue;
                        string name = obj["Name"]?.ToString()?.Trim() ?? string.Empty;
                        string pnp = obj["PNPDeviceID"]?.ToString()?.Trim() ?? string.Empty;
                        if (IsMicrosoftBasicAdapter(0, name)) continue;
                        controllers.Add((name, pnp, driver));
                    }
                }
                if (controllers.Count == 0) return;

                foreach (var gpu in gpus)
                {
                    string? matched = null;
                    if (!string.IsNullOrWhiteSpace(gpu.DeviceInstanceId))
                    {
                        matched = controllers
                            .FirstOrDefault(c => string.Equals(c.PnpId, gpu.DeviceInstanceId, StringComparison.OrdinalIgnoreCase))
                            .DriverVersion;
                    }
                    if (string.IsNullOrWhiteSpace(matched) && !string.IsNullOrWhiteSpace(gpu.Name))
                    {
                        matched = controllers
                            .FirstOrDefault(c => string.Equals(c.Name, gpu.Name, StringComparison.OrdinalIgnoreCase) ||
                                c.Name.Contains(gpu.Name, StringComparison.OrdinalIgnoreCase) ||
                                gpu.Name.Contains(c.Name, StringComparison.OrdinalIgnoreCase))
                            .DriverVersion;
                    }
                    if (!string.IsNullOrWhiteSpace(matched))
                        gpu.DriverVersion = matched.Length <= 32 ? matched : matched[..32];
                }

                if (string.IsNullOrWhiteSpace(gpus[0].DriverVersion))
                {
                    string fallback = controllers[0].DriverVersion;
                    gpus[0].DriverVersion = fallback.Length <= 32 ? fallback : fallback[..32];
                }
            }
            catch (Exception ex)
            {
                LogService.Debug($"WMI GPU driver version query skipped: {ex.Message}", LogSource.System);
            }
        }

        // 获取 CPU 名称
        private static string GetCpuName()
        {
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        return obj["Name"]?.ToString() ?? string.Empty;
                    }
                }
            }
            catch { }

            return string.Empty;
        }

        // 从已有的硬件列表中获取推荐的默认硬件设置
        public static HardwareInfo? GetRecommendedHardwareFromList(List<HardwareInfo> hardware)
        {
            // 优先选择支持硬件编码的 GPU
            var gpu = hardware.FirstOrDefault(h => h.Type == HardwareType.Gpu && h.IsHardwareEncodingSupported);
            if (gpu != null)
            {
                return gpu;
            }

            // 当前实际为 CPU 软件编码，在无硬件加速管线时优先选择 CPU
            var cpu = hardware.FirstOrDefault(h => h.Type == HardwareType.Cpu);
            if (cpu != null)
            {
                return cpu;
            }

            // 其次选择 GPU 显示适配器
            gpu = hardware.FirstOrDefault(h => h.Type == HardwareType.Gpu);
            if (gpu != null)
            {
                return gpu;
            }

            return hardware.FirstOrDefault();
        }

        // 获取推荐的默认硬件设置
        public static HardwareInfo? GetRecommendedHardware()
        {
            var hardware = GetAvailableHardware();
            return GetRecommendedHardwareFromList(hardware);
        }

        // 获取系统逻辑处理器数量
        public static int GetProcessorCount()
        {
            return Environment.ProcessorCount;
        }

        // 检查是否支持特定的内置硬件编码器（通过 Native sidecar 探测）。
        public static bool IsEncoderSupported(string encoder)
        {
            return !string.IsNullOrWhiteSpace(encoder) && GetAvailableEncoders().Contains(encoder);
        }

        // 清除硬件检测结果和编码器缓存，强制重新检测。
        // 加锁防止并发清除时与正在进行的检测产生竞态。
        public static void ClearHardwareCache()
        {
            lock (_hwLock)
            {
                ClearEncoderCache();
                _cachedHardwareList = null;
                _cachedDetectedGpus = null;
                _driverVersionsPopulated = false;
            }
        }

        // 清除编码器缓存，强制重新检测（下次获取硬件信息时会重新检测）
        public static void ClearEncoderCache()
        {
            lock (_encLock)
            {
                _cachedEncoders = null;
            }
        }
    }
}
