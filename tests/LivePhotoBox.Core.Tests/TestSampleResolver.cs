using System.IO;
using System.Text.Json;
using System;

namespace LivePhotoBox.Core.Tests;

// ==================== Merged from TestSampleResolver.cs ====================

public static class TestSampleResolver
{
    public static string ResolveSample(string filename)
    {
        // 1. Environment variable override
        string? envDir = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_TEST_SAMPLES_DIR");
        if (!string.IsNullOrEmpty(envDir) && Directory.Exists(envDir))
        {
            string candidate = Path.Combine(envDir, filename);
            if (File.Exists(candidate)) return candidate;
        }

        // 2. Directory hierarchy walk
        string dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            // Reproducible fixture location (clean checkout / CI)
            string candidate = Path.Combine(dir, "tests", "fixtures", "realsamples", filename);
            if (File.Exists(candidate)) return candidate;

            // samples folder
            string candidate3 = Path.Combine(dir, "samples", filename);
            if (File.Exists(candidate3)) return candidate3;

            string? parent = Directory.GetParent(dir)?.FullName;
            if (parent == null || parent == dir) break;
            dir = parent;
        }

        throw new FileNotFoundException(
            $"Real sample fixture '{filename}' not found. Searched tests/fixtures/realsamples and LIVEPHOTOBOX_TEST_SAMPLES_DIR.",
            filename);
    }

    public static string ResolveSyntheticFixture(string filename)
    {
        string dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            string fixtureCandidate = Path.Combine(dir, "tests", "fixtures", "synthetic", filename);
            if (File.Exists(fixtureCandidate)) return fixtureCandidate;

            string outputCandidate = Path.Combine(dir, "synthetic", filename);
            if (File.Exists(outputCandidate)) return outputCandidate;

            string? parent = Directory.GetParent(dir)?.FullName;
            if (parent == null || parent == dir) break;
            dir = parent;
        }

        throw new FileNotFoundException(
            $"Synthetic fixture '{filename}' not found. Searched tests/fixtures/synthetic and test output.",
            filename);
    }
}

// ==================== Merged from RealSampleCorpusManifest.cs ====================

public static class RealSampleCorpusManifest
{
    private static readonly Lazy<CorpusManifest> Loaded = new(Load);

    public static IReadOnlyList<R5HeicExpectation> R5HeicExpectations => Loaded.Value.R5HeicExpectations;

    public static CorpusSample GetRequiredSample(string filename) =>
        Loaded.Value.Samples.Single(sample => sample.Required &&
            string.Equals(sample.Filename, filename, StringComparison.Ordinal));

    public static R5HeicExpectation GetR5HeicExpectation(string filename) =>
        R5HeicExpectations.Single(sample =>
            string.Equals(sample.Filename, filename, StringComparison.Ordinal));

    private static CorpusManifest Load()
    {
        string? directory = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(directory))
        {
            string candidate = Path.Combine(directory, "tests", "fixtures", "realsamples-manifest.json");
            if (File.Exists(candidate))
            {
                CorpusManifest? manifest = JsonSerializer.Deserialize<CorpusManifest>(
                    File.ReadAllText(candidate),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                return manifest ?? throw new InvalidDataException("RealSample corpus manifest is empty.");
            }

            string? parent = Directory.GetParent(directory)?.FullName;
            if (parent == null || parent == directory) break;
            directory = parent;
        }

        throw new FileNotFoundException(
            "Canonical RealSample corpus manifest was not found.",
            "tests/fixtures/realsamples-manifest.json");
    }
}

public sealed class CorpusManifest
{
    public List<CorpusSample> Samples { get; init; } = [];
    public List<R5HeicExpectation> R5HeicExpectations { get; init; } = [];
}

public sealed class CorpusSample
{
    public string Filename { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public long ByteSize { get; init; }
    public bool Required { get; init; }
}

public sealed class R5HeicExpectation
{
    public string Filename { get; init; } = string.Empty;
    public uint[] VisualDimensions { get; init; } = [];
    public uint PrimaryBitDepth { get; init; }
    public R5AuxiliaryExpectation? Auxiliary { get; init; }
}

public sealed class R5AuxiliaryExpectation
{
    public uint ItemId { get; init; }
    public uint[] VisualDimensions { get; init; } = [];
    public uint BitDepth { get; init; }
}
