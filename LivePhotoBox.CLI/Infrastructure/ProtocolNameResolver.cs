/*
 * ProtocolNameResolver.cs
 *
 * 协议名称 ↔ 索引映射，供 CLI 命令解析用户输入的协议/格式名。
 *
 *   - ProtocolMap：协议别名（v1/motionphoto/oppo/vivo/...）→ 协议索引
 *   - FormatMap：格式名（jpg+mp4/...）→ 输出格式索引，与 Core 的 ProtocolFormatMatrix 对齐
 */

using System;
using System.Collections.Generic;

namespace LivePhotoBox.Cli.Infrastructure
{
    internal static class ProtocolNameResolver
    {
        private static readonly Dictionary<string, int> ProtocolMap = new(StringComparer.OrdinalIgnoreCase)
        {
            // Fusion 隐藏：CLI 不再暴露 fusion 协议名。
            // ["fusion"]   = 0, ["f"] = 0,
            ["v1"]       = 1, ["microvideo"] = 1, ["micro video"] = 1, ["micro"] = 1,
            ["v2"]       = 2, ["motionphoto"] = 2, ["motion photo"] = 2, ["motion"] = 2, ["mp"] = 2,
            ["oppo"]     = 3, ["olive"] = 3, ["o"] = 3,
            ["vivo"]     = 4, ["v"] = 4,
            ["samsung"]  = 5, ["ss"] = 5, ["sam"] = 5,
            ["huawei"]   = 6, ["hw"] = 6, ["h"] = 6,
            ["apple"] = 7, ["vivo-legacy"] = 8,
        };

        private static readonly Dictionary<string, int> FormatMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["jpg+mp4"]  = Services.ProtocolFormatMatrix.FormatJpgMp4,
            ["jpeg+mp4"] = Services.ProtocolFormatMatrix.FormatJpgMp4,
            ["jpg+mov"]  = Services.ProtocolFormatMatrix.FormatJpgMov,
            ["jpeg+mov"] = Services.ProtocolFormatMatrix.FormatJpgMov,
            ["heic+mp4"] = Services.ProtocolFormatMatrix.FormatHeicMp4,
            ["heic+mov"] = Services.ProtocolFormatMatrix.FormatHeicMov,
            ["heic+mp4-h265"] = Services.ProtocolFormatMatrix.FormatHeicMp4H265,
        };

        public static bool TryResolveProtocol(string name, out int index) =>
            ProtocolMap.TryGetValue(name.Trim(), out index);

        public static bool TryResolveFormat(string name, out int index) =>
            FormatMap.TryGetValue(name.Trim().Replace(" ", ""), out index);

        public static IReadOnlyList<string> GetTargetVersions(int protocol) => protocol switch
        {
            5 => ["mpv2", "mpv3"],
            6 => ["v6", "honor-v2"],
            _ => ["default"]
        };

        public static string GetDefaultTargetVersion(int protocol) => protocol switch
        {
            5 => "mpv3",
            6 => "v6",
            _ => "default"
        };

        public static string GetProtocolDisplayName(int index) => index switch
        {
            0 => "Fusion (universal Android)",
            1 => "Google Micro Video (V1) (Windows / Xiaomi / Pixel)",
            2 => "Google Motion Photo (V2) (Windows / Xiaomi / Pixel)",
            3 => "OPPO O-Live Photo (Windows / Xiaomi / OPPO)",
            4 => "vivo Live Photo (Windows / vivo x300+)",
            5 => "Samsung Motion Photo (Windows / Samsung)",
            6 => "HUAWEI Moving Photo (HUAWEI / Honor)",
            7 => "Apple Live Photo (dual file)",
            8 => "vivo legacy Live Photo (dual file)",
            _ => $"Unknown ({index})"
        };

        // 用户可见的协议显示名（正确大小写、带空格）
        public static string[] ProtocolDisplayNames { get; } =
            ["Fusion", "Google Micro Video (V1)", "Google Motion Photo (V2)",
             "OPPO O-Live Photo", "vivo Live Photo", "Samsung Motion Photo",
             "HUAWEI Moving Photo", "Apple Live Photo", "vivo legacy Live Photo"];

        // 协议标识符：用于 --all-variants 文件名与 JSON name 字段，保持无空格
        public static string[] ProtocolNames { get; } =
            ["Fusion", "MicroVideo", "MotionPhoto",
             "OPPO_OLive", "vivo_LivePhoto", "Samsung_MotionPhoto",
             "HUAWEI_MovingPhoto", "Apple_LivePhoto", "vivo_LegacyLivePhoto"];
    }
}
