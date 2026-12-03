using System;
using System.CommandLine;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using LivePhotoBox.Cli.Commands;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using Xunit;

namespace LivePhotoBox.Cli.Tests;

[Collection("cli-log")]
public sealed class ConvertNeutralAlignmentTests
{
    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData(".jpg", ImageContainer.Jpeg)]
    [InlineData(".heic", ImageContainer.Heic)]
    public async Task Convert_LivePhotoImage_CleansLiveBindingsViaNeutralPipeline(
        string outputExtension,
        ImageContainer expectedContainer)
    {
        string source = ResolveCachedSample("oppo.jpg");
        string sourceHashBefore = await ComputeSha256Async(source);
        SourceMediaFacts sourceFacts = await NativeMediaService.InspectMediaAsync(source);
        Assert.NotEqual(SourceProtocol.NonLive, sourceFacts.Protocol);

        string dir = CliTestHost.CreateTempDir("lpb-convert-neutral-");
        try
        {
            string output = Path.Combine(dir, "cleaned" + outputExtension);
            var root = new RootCommand { ConvertCommand.Create() };
            CliResult result = await CliTestHost.RunAsync(root, "convert", source, "--output", output);

            Assert.True(result.ExitCode == 0, $"Convert failed: {result.StdOut}\n{result.StdErr}");
            Assert.True(File.Exists(output));

            SourceMediaFacts outputFacts = await NativeMediaService.InspectMediaAsync(output);
            Assert.Equal(SourceProtocol.NonLive, outputFacts.Protocol);
            Assert.Null(outputFacts.MotionVideo);
            Assert.Equal(0, outputFacts.ProtocolTailLength);
            Assert.Null(outputFacts.PairingIdentifier);
            Assert.Equal(expectedContainer, outputFacts.PrimaryImage.Container);
            Assert.Equal(sourceHashBefore, await ComputeSha256Async(source));
            Assert.DoesNotContain(Directory.EnumerateFiles(dir), path =>
                Path.GetFileName(path).StartsWith("img-conv-", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(path).StartsWith("img-hdr-conv-", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    private static string ResolveCachedSample(string fileName)
    {
        string? configuredSamples = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_TEST_SAMPLES_DIR");
        string candidate = Path.Combine(
            string.IsNullOrWhiteSpace(configuredSamples)
                ? Path.Combine(FindRepositoryRoot(), "tests", "fixtures", "realsamples")
                : configuredSamples,
            fileName);
        if (!File.Exists(candidate))
            throw new FileNotFoundException($"Frozen cached RealSample '{fileName}' was not found.", candidate);
        return candidate;
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LivePhotoBox.CLI", "LivePhotoBox.CLI.csproj")))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate the Live Photo Box repository root.");
    }

    private static async Task<string> ComputeSha256Async(string path)
    {
        await using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }
}
