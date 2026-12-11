using System;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

namespace LivePhotoBox.Services;

internal static class ReleaseChannel
{
    private static readonly Regex TagFormat = new(
        @"\Av?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-beta\.([1-9][0-9]*))?\z",
        RegexOptions.CultureInvariant);
    internal static string? BetaTag { get; } = typeof(ReleaseChannel).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "BetaTag")?.Value;
    internal static bool IsBeta => BetaTag != null;

    internal static bool TryParse(string? value, out Version version, out int beta)
    {
        version = new Version(0, 0, 0);
        beta = 0;
        var match = TagFormat.Match(value ?? "");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out int major) ||
            !int.TryParse(match.Groups[2].Value, out int minor) || !int.TryParse(match.Groups[3].Value, out int patch) ||
            match.Groups[4].Success && !int.TryParse(match.Groups[4].Value, out beta))
            return false;
        version = new Version(major, minor, patch);
        return true;
    }

    internal static bool TryCompare(string current, string candidate, out int comparison)
    {
        comparison = 0;
        if (!TryParse(current, out var currentBase, out int currentBeta) ||
            !TryParse(candidate, out var candidateBase, out int candidateBeta))
            return false;
        comparison = currentBase.CompareTo(candidateBase);
        if (comparison == 0)
            comparison = currentBeta == candidateBeta ? 0 : currentBeta == 0 ? 1 : candidateBeta == 0 ? -1 :
                currentBeta.CompareTo(candidateBeta);
        return true;
    }

    internal static T? SelectLatest<T>(System.Collections.Generic.IEnumerable<T> releases,
        Func<T, string> tag, Func<T, bool> prerelease, Func<T, bool> draft, bool includeBeta) where T : class
    {
        return releases.Where(release => !draft(release) && tag(release).StartsWith('v') &&
                TryParse(tag(release), out _, out int beta) && prerelease(release) == (beta != 0) &&
                (includeBeta || beta == 0))
            .Aggregate((T?)null, (best, release) => best == null ||
                TryCompare(tag(best), tag(release), out int order) && order < 0 ? release : best);
    }
}
