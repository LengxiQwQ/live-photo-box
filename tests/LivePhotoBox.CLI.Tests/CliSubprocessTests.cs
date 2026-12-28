using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace LivePhotoBox.Cli.Tests;

[Trait("Category", "Subprocess")]
public sealed class CliSubprocessTests
{
    [Theory]
    [InlineData("cover")]
    public async Task Cover_InvalidOrNonLiveInput_FailsBeforeCreatingOutput(string operation)
    {
        _ = operation;
        string directory = CreateTempDirectory("lpb_cli_rebuilt_process_");
        try
        {
            string imagePath = Path.Combine(directory, "pair.jpg");
            string outputDirectory = Path.Combine(directory, "output");
            await File.WriteAllBytesAsync(imagePath, [0xFF, 0xD8, 0xFF, 0xD9]);

            CliResult result = await RunCliAsync(
                directory,
                settingsPath: Path.Combine(directory, "missing-settings.json"),
                "cover", imagePath, "--at", "0.1", "--output", outputDirectory, "--json");

            Assert.NotEqual(0, result.ExitCode);
            using JsonDocument json = JsonDocument.Parse(result.StdOut);
            Assert.Equal("failed", json.RootElement.GetProperty("status").GetString());
            Assert.False(Directory.Exists(outputDirectory));
            Assert.DoesNotContain("unknown bug", result.StdErr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Cover_OppoSample_InspectDryRunAndExecuteSucceed()
    {
        string directory = CreateTempDirectory("lpb_cli_cover_oppo_");
        string sourcePath = ResolveSample("oppo.jpg");
        string dryRunOut = Path.Combine(directory, "dry-run-out");
        string execOut = Path.Combine(directory, "exec-out");
        string settingsPath = Path.Combine(directory, "rebuilt-settings.json");

        try
        {
            CliResult inspect = await RunCliAsync(
                directory, settingsPath,
                "cover", sourcePath, "--json");
            Assert.True(inspect.ExitCode == 0, $"inspect stdout: {inspect.StdOut}\ninspect stderr: {inspect.StdErr}");
            using (JsonDocument inspectJson = JsonDocument.Parse(inspect.StdOut))
            {
                Assert.Equal("ok", inspectJson.RootElement.GetProperty("status").GetString());
                Assert.Equal("inspect", inspectJson.RootElement.GetProperty("mode").GetString());
                Assert.True(inspectJson.RootElement.GetProperty("totalFrames").GetInt32() > 0);
            }

            CliResult dryRun = await RunCliAsync(
                directory, settingsPath,
                "cover", sourcePath, "--at", "0.5", "--output", dryRunOut, "--dry-run", "--json");
            Assert.True(dryRun.ExitCode == 0, $"dry-run stdout: {dryRun.StdOut}\ndry-run stderr: {dryRun.StdErr}");
            using (JsonDocument dryJson = JsonDocument.Parse(dryRun.StdOut))
            {
                Assert.Equal("dry_run", dryJson.RootElement.GetProperty("status").GetString());
            }
            Assert.False(Directory.Exists(dryRunOut));

            CliResult exec = await RunCliAsync(
                directory, settingsPath,
                "cover", sourcePath, "--at", "0.5", "--output", execOut, "--json");
            Assert.True(exec.ExitCode == 0, $"exec stdout: {exec.StdOut}\nexec stderr: {exec.StdErr}");
            using JsonDocument execJson = JsonDocument.Parse(exec.StdOut);
            Assert.Equal("ok", execJson.RootElement.GetProperty("status").GetString());
            string outputImagePath = execJson.RootElement.GetProperty("outputImagePath").GetString()!;
            long actualTimestampUs = execJson.RootElement.GetProperty("actualTimestampUs").GetInt64();
            Assert.True(File.Exists(outputImagePath));
            Assert.True(actualTimestampUs > 0);

            CliResult reinspect = await RunCliAsync(
                directory, settingsPath,
                "cover", outputImagePath, "--json");
            Assert.Equal(0, reinspect.ExitCode);
            using JsonDocument reinspectJson = JsonDocument.Parse(reinspect.StdOut);
            Assert.Equal(actualTimestampUs, reinspectJson.RootElement.GetProperty("coverTimestampUs").GetInt64());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task RebuiltSplitExportsOnlyCleanNeutralMediaShapes()
    {
        string directory = CreateTempDirectory("lpb_cli_rebuilt_conversion_");
        string sourcePath = ResolveSample("oppo.jpg");
        string outputDirectory = Path.Combine(directory, "split");
        string settingsPath = Path.Combine(directory, "rebuilt-settings.json");
        string sourceHash = await ComputeSha256Async(sourcePath);

        try
        {
            CliResult split = await RunCliAsync(
                directory, settingsPath,
                "split", sourcePath,
                "--protocol", "none", "--all-variants",
                "--output", outputDirectory, "--overwrite", "--yes", "--json");

            Assert.True(split.ExitCode == 0, $"split stdout: {split.StdOut}\nsplit stderr: {split.StdErr}");
            DirectoryInfo variantsDirectory = Assert.Single(new DirectoryInfo(outputDirectory).GetDirectories("*_All_Variants"));
            FileInfo[] splitFiles = variantsDirectory.GetFiles();
            Assert.Equal(8, splitFiles.Length);
            Assert.All(splitFiles, file => Assert.True(
                file.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                || file.Extension.Equals(".heic", StringComparison.OrdinalIgnoreCase)
                || file.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                || file.Extension.Equals(".mov", StringComparison.OrdinalIgnoreCase)));
            Assert.DoesNotContain(splitFiles, file => file.Name.Contains("apple", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(splitFiles, file => file.Name.Contains("vivo", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(sourceHash, await ComputeSha256Async(sourcePath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_GainMapHeicToJpeg_CleansAppleBindingAndConvertsViaNeutralPipeline()
    {
        string directory = CreateTempDirectory("lpb_cli_gainmap_heic_");
        string sourcePath = ResolveSample("苹果双文件.HEIC");
        string outputPath = Path.Combine(directory, "converted-gainmap.jpg");
        string settingsPath = Path.Combine(directory, "rebuilt-settings.json");
        string sourceHash = await ComputeSha256Async(sourcePath);

        try
        {
            CliResult result = await RunCliAsync(
                directory, settingsPath,
                "convert", sourcePath, "--output", outputPath);

            Assert.True(result.ExitCode == 0, $"stdout: {result.StdOut}\nstderr: {result.StdErr}");
            Assert.True(File.Exists(outputPath));
            Assert.Equal(sourceHash, await ComputeSha256Async(sourcePath));

            var facts = await new LivePhotoBox.Media.Inspection.SourceInspector()
                .InspectAsync(outputPath, null, CancellationToken.None);
            Assert.Equal(LivePhotoBox.Media.Models.SourceProtocol.NonLive, facts.Protocol);
            Assert.Null(facts.PairingIdentifier);
            Assert.Equal(LivePhotoBox.Media.Models.ImageContainer.Jpeg, facts.PrimaryImage.Container);
            Assert.True(facts.GainMap is { IsPresent: true }, "Expected ISO GainMap to be preserved when converting HDR HEIC to JPEG.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task LegacySettingsAreInertAndIgnoredInCliProcess()
    {
        string directory = CreateTempDirectory("lpb_cli_legacy_inert_");
        try
        {
            string settingsPath = Path.Combine(directory, "legacy-settings.json");
            await File.WriteAllTextAsync(settingsPath,
                "{\"schemaVersion\":3,\"revision\":1,\"mode\":\"legacy\"}");

            // Verify protocols reports Rebuilt Native engine even when legacy settings are provided
            CliResult protocolsResult = await RunCliAsync(
                directory,
                settingsPath,
                "protocols", "--json");

            Assert.Equal(0, protocolsResult.ExitCode);
            Assert.Contains("\"backendMode\": \"rebuilt\"", protocolsResult.StdOut);
            Assert.DoesNotContain("\"backendMode\": \"legacy\"", protocolsResult.StdOut, StringComparison.OrdinalIgnoreCase);

            // Verify cover rejects non-live input cleanly under Rebuilt runtime (never routes to legacy)
            string dummyPath = Path.Combine(directory, "dummy.jpg");
            await File.WriteAllBytesAsync(dummyPath, [0xFF, 0xD8, 0xFF, 0xD9]);
            CliResult coverResult = await RunCliAsync(
                directory,
                settingsPath,
                "cover", dummyPath, "--json");

            Assert.NotEqual(0, coverResult.ExitCode);
            Assert.Contains("invalid_input", coverResult.StdOut + coverResult.StdErr,
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }


    private static async Task<CliResult> RunCliAsync(
        string workingDirectory,
        string settingsPath,
        params string[] arguments)
    {
        string repositoryRoot = FindRepositoryRoot();
        string cliTarget = FindCliExecutable(repositoryRoot);
        bool isDll = cliTarget.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

        var startInfo = new ProcessStartInfo
        {
            FileName = isDll ? "dotnet" : cliTarget,
            WorkingDirectory = repositoryRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        if (isDll)
            startInfo.ArgumentList.Add(cliTarget);

        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);

        startInfo.Environment["LIVEPHOTOBOX_BACKEND_SETTINGS_PATH"] = settingsPath;
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Unable to start the CLI subprocess.");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        Task exitTask = process.WaitForExitAsync();
        Task completed = await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(180)));
        if (completed != exitTask)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("CLI subprocess did not exit within 180 seconds.");
        }

        await exitTask;
        return new CliResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string FindCliExecutable(string repositoryRoot)
    {
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        string[] candidateDirs =
        [
            Path.Combine(repositoryRoot, "LivePhotoBox.CLI", "bin", configuration, "net10.0-windows10.0.19041.0"),
            Path.Combine(repositoryRoot, "LivePhotoBox.CLI", "bin", "x64", configuration, "net10.0-windows10.0.19041.0"),
        ];

        var candidates = new List<string>();
        foreach (string dir in candidateDirs)
        {
            string exe = Path.Combine(dir, "livephotobox-boot.exe");
            if (File.Exists(exe)) candidates.Add(exe);
            string dll = Path.Combine(dir, "livephotobox-boot.dll");
            if (File.Exists(dll)) candidates.Add(dll);
        }

        if (candidates.Count > 0)
            return candidates.OrderByDescending(File.GetLastWriteTimeUtc).First();

        throw new FileNotFoundException("Could not locate compiled CLI executable or DLL.");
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

    private static string ResolveSample(string filename)
    {
        string? envDir = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_TEST_SAMPLES_DIR");
        if (!string.IsNullOrEmpty(envDir) && Directory.Exists(envDir))
        {
            string candidate = Path.Combine(envDir, filename);
            if (File.Exists(candidate)) return candidate;
        }

        string root = FindRepositoryRoot();
        string p1 = Path.Combine(root, "designs", "各个机型测试", filename);
        if (File.Exists(p1)) return p1;
        string p2 = Path.Combine(root, "tests", "fixtures", "realsamples", filename);
        if (File.Exists(p2)) return p2;
        string p3 = Path.Combine(root, "samples", filename);
        if (File.Exists(p3)) return p3;

        throw new FileNotFoundException($"Real sample fixture '{filename}' not found.", filename);
    }

    private static string CreateTempDirectory(string prefix)
    {
        string directory = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static async Task<string> ComputeSha256Async(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream));
    }

    private sealed record CliResult(int ExitCode, string StdOut, string StdErr);
}
