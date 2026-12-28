using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;

namespace LivePhotoBox.Services;

/// <summary>Only official tag builds can report to production, regardless of how they are distributed.</summary>
internal static class InsightsUploadPolicy
{
    private static readonly Lazy<string?> Channel = new(DetectProductionChannel);
    internal static string? ProductionChannel => Channel.Value;

    private static string? DetectProductionChannel()
    {
#if DEBUG
        return null;
#else
        if (Debugger.IsAttached || HasLocalTestOverrides())
            return null;

        // This metadata is on Core, which is shared by all GUI and CLI release payloads.
        var assembly = typeof(InsightsUploadPolicy).Assembly;
        string? tag = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(static item => item.Key == "InsightsReleaseTag")?.Value;
        return GetReleaseChannel(tag, assembly.GetName().Version, ReleaseChannel.BetaTag);
#endif
    }

    private static bool HasLocalTestOverrides() =>
        Environment.GetEnvironmentVariable("LPB_INSIGHTS_DIRECTORY") != null ||
        Environment.GetEnvironmentVariable("LPB_INSIGHTS_ENDPOINT") != null ||
        Environment.GetEnvironmentVariable("LPB_INSIGHTS_LOOPBACK_PORT") != null ||
        Environment.GetEnvironmentVariable("LPB_INSIGHTS_ALLOW_DEV") != null;

    internal static string? GetReleaseChannel(string? tag, Version? builtVersion, string? betaTag)
    {
        if (tag == null || !tag.StartsWith('v') ||
            !ReleaseChannel.TryParse(tag, out var version, out int beta) ||
            builtVersion == null || version == new Version(0, 0, 0) ||
            version.Major != builtVersion.Major || version.Minor != builtVersion.Minor || version.Build != builtVersion.Build ||
            (beta == 0 ? betaTag != null : !string.Equals(tag, betaTag, StringComparison.Ordinal)))
            return null;
        return beta == 0 ? "Stable" : "Beta";
    }
}
