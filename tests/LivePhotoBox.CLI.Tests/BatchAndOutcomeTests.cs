using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Serialization;
using System.Text.Json;
using System.Threading.Tasks;
using LivePhotoBox.Cli.Commands;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Cli.Tests;

// ==================== Merged from CliBatchExpectedResultTests.cs ====================

[Collection("cli-log")]
public sealed class CliBatchExpectedResultTests
{
    [Fact]
    public async Task MergePrecancelled_Returns130WithoutFirstChanceException()
    {
        string root = CliTestHost.CreateTempDir("lpb-merge-precancel-result-");
        try
        {
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            var method = typeof(MergeCommand).GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
            object?[] arguments = [null, null, new DirectoryInfo(root), "motionphoto", new DirectoryInfo(Path.Combine(root, "output")), null,
                "keep", false, 1, true, true, false, false, false, false, false,
                "name", "none", false, null, new StructuredMergeOptions(), false, cancellation.Token];
            var exceptions = new ConcurrentQueue<Exception>();
            EventHandler<FirstChanceExceptionEventArgs> handler = (_, e) => exceptions.Enqueue(e.Exception);
            using var stdout = new StringWriter(); TextWriter originalOut = Console.Out;
            int code;
            try
            {
                Console.SetOut(stdout);
                AppDomain.CurrentDomain.FirstChanceException += handler;
                try { code = await (Task<int>)method.Invoke(null, arguments)!; }
                finally { AppDomain.CurrentDomain.FirstChanceException -= handler; }
            }
            finally { Console.SetOut(originalOut); }
            Assert.Equal(130, code); Assert.Empty(exceptions);
            using var json = JsonDocument.Parse(stdout.ToString());
            Assert.Equal("cancelled", json.RootElement.GetProperty("status").GetString());
            Assert.False(Directory.Exists(Path.Combine(root, "output")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task RepairRecursive_ReportsDeniedDirectoryAndProcessesIndependentFile()
    {
        string root = CliTestHost.CreateTempDir("lpb-repair-acl-");
        string deniedPath = Path.Combine(root, "denied");
        Directory.CreateDirectory(deniedPath);
        File.WriteAllBytes(Path.Combine(deniedPath, "hidden.jpg"), [1, 2, 3]);
        string independent = Path.Combine(root, "independent.jpg");
        File.WriteAllBytes(independent, [1, 2, 3, 4, 5]);
        var directory = new DirectoryInfo(deniedPath);
        string original = directory.GetAccessControl(AccessControlSections.Access)
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        try
        {
            var restricted = directory.GetAccessControl(AccessControlSections.Access);
            restricted.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
                FileSystemRights.ListDirectory, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
            directory.SetAccessControl(restricted);
            Assert.NotNull(ScanFileSystem.Enumerate(deniedPath, CancellationToken.None).Failure);

            var result = await CliTestHost.RunAsync(RepairCommand.Create(), "--dir", root, "--recursive", "--dry-run", "--json");
            Assert.Equal(1, result.ExitCode);
            using var json = JsonDocument.Parse(result.StdOut);
            Assert.Contains(json.RootElement.GetProperty("scanErrors").EnumerateArray(),
                error => string.Equals(error.GetProperty("path").GetString(), deniedPath, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(error.GetProperty("error").GetString()));
            Assert.Contains(json.RootElement.GetProperty("results").EnumerateArray(),
                item => string.Equals(item.GetProperty("file").GetString(), independent, StringComparison.OrdinalIgnoreCase));
            Assert.True(File.Exists(independent));
        }
        finally
        {
            var restored = new DirectorySecurity();
            restored.SetSecurityDescriptorSddlForm(original, AccessControlSections.Access);
            directory.SetAccessControl(restored);
            Assert.Equal(original, directory.GetAccessControl(AccessControlSections.Access)
                .GetSecurityDescriptorSddlForm(AccessControlSections.Access));
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RepairPrecancelled_Returns130AndSummaryWithoutFirstChanceException()
    {
        string root = CliTestHost.CreateTempDir("lpb-repair-precancel-");
        try
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            var method = typeof(RepairCommand).GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
            object?[] arguments = [null, new DirectoryInfo(root), null,
                false, false, false, false, false, false, false,
                1, true, true, false, false, false, false, false, cancellation.Token];
            using var stdout = new StringWriter();
            TextWriter originalOut = Console.Out;
            var exceptions = new ConcurrentQueue<Exception>();
            EventHandler<FirstChanceExceptionEventArgs> handler = (_, e) => exceptions.Enqueue(e.Exception);
            int code;
            try
            {
                Console.SetOut(stdout);
                AppDomain.CurrentDomain.FirstChanceException += handler;
                try { code = await (Task<int>)method.Invoke(null, arguments)!; }
                finally { AppDomain.CurrentDomain.FirstChanceException -= handler; }
            }
            finally { Console.SetOut(originalOut); }

            Assert.Equal(130, code);
            Assert.Empty(exceptions);
            using var json = JsonDocument.Parse(stdout.ToString());
            Assert.True(json.RootElement.GetProperty("cancelled").GetBoolean());
            Assert.Empty(json.RootElement.GetProperty("results").EnumerateArray());
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}

// ==================== Merged from P8ProductOutcomeTests.cs ====================

[Collection("cli-log")]
public sealed class P8ProductOutcomeTests
{
    [Fact]
    public void MergeProjection_UsesCommittedCollisionSuffixAndKeepsHistoryWarningNonfatal()
    {
        var outcome = Outcome(ProductOperationKind.Merge, ProductOperationStatus.Success) with
        {
            RequestedDestination = "C:/output/photo.jpg",
            CommittedOutputs = [new() { Role = "TargetLivePhoto", Path = "C:/output/photo_2.jpg" }],
            HistoryWarning = "Operation history could not be saved."
        };
        using var json = Serialize(MergeCommand.ProjectSingleOutcome("photo.jpg", "video.mp4", outcome));
        Assert.Equal("C:/output/photo_2.jpg", json.RootElement.GetProperty("output").GetString());
        Assert.Equal("merged", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("Unknown", json.RootElement.GetProperty("outcome").GetProperty("FinalTargetPreservation").GetString());
        Assert.Equal(outcome.HistoryWarning, json.RootElement.GetProperty("historyWarning").GetString());
        Assert.Equal(0, outcome.ExitCode);
    }

    [Theory]
    [InlineData("Unsupported", 1)]
    [InlineData("Failed", 1)]
    [InlineData("Cancelled", 130)]
    public void TerminalFailureProjection_DoesNotInventOutput(string statusName, int exitCode)
    {
        var status = Enum.Parse<ProductOperationStatus>(statusName);
        var outcome = Outcome(ProductOperationKind.Merge, status) with { RequestedDestination = "C:/foreign/photo.jpg" };
        using var merge = Serialize(MergeCommand.ProjectSingleOutcome("photo.jpg", "video.mp4", outcome));
        using var split = Serialize(SplitCommand.ProjectSingleOutcome("live.jpg", outcome));
        Assert.Equal("", merge.RootElement.GetProperty("output").GetString());
        Assert.Equal("", split.RootElement.GetProperty("imageOutput").GetString());
        Assert.Equal("", split.RootElement.GetProperty("videoOutput").GetString());
        Assert.Empty(merge.RootElement.GetProperty("outcome").GetProperty("CommittedOutputs").EnumerateArray());
        Assert.Equal(status.ToString().ToLowerInvariant(), merge.RootElement.GetProperty("status").GetString());
        Assert.Equal(exitCode, outcome.ExitCode);
    }

    [Fact]
    public void SplitProjection_UsesActualArtifactRoles()
    {
        var outcome = Outcome(ProductOperationKind.Split, ProductOperationStatus.Success) with
        {
            CommittedOutputs = [new() { Role = "MotionVideo", Path = "C:/output/live_3.mp4" },
                new() { Role = "PrimaryImage", Path = "C:/output/live_3.jpg" }]
        };
        using var json = Serialize(SplitCommand.ProjectSingleOutcome("live.jpg", outcome));
        Assert.Equal("C:/output/live_3.jpg", json.RootElement.GetProperty("imageOutput").GetString());
        Assert.Equal("C:/output/live_3.mp4", json.RootElement.GetProperty("videoOutput").GetString());
    }

    [Fact]
    public void FailureProjection_RetainsSelectedUnknownFallbackWithoutClaimingActualEncoder()
    {
        var outcome = Outcome(ProductOperationKind.Split, ProductOperationStatus.Failed) with
        {
            PreparationExecution = new() { Videos = [new()
            {
                InputContainer = VideoContainer.Mp4, InputCodec = VideoCodec.H264,
                RequestedContainer = VideoContainer.Mp4, RequestedCodec = VideoCodec.H264,
                OutputContainer = VideoContainer.Unknown, OutputCodec = VideoCodec.Unknown,
                Backend = VideoBackend.MinimalLibav, SelectedEncoder = "minimal-libav/selected-encoder-unknown",
                HardwareFallbackOccurred = true, HardwareFallbackReason = "MFComponentMissing: selected attempt failed; no retry."
            }] }
        };
        using var json = Serialize(SplitCommand.ProjectSingleOutcome("live.jpg", outcome));
        Assert.Equal("", json.RootElement.GetProperty("imageOutput").GetString());
        Assert.Equal("failed", json.RootElement.GetProperty("status").GetString());
        var execution = json.RootElement.GetProperty("outcome").GetProperty("PreparationExecution").GetProperty("Videos")[0];
        Assert.Equal("minimal-libav/selected-encoder-unknown", execution.GetProperty("SelectedEncoder").GetString());
        Assert.True(execution.GetProperty("HardwareFallbackOccurred").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllVariantsDryRunJson_IsSingleStructuredDocumentWithNoFabricatedExecution(bool merge)
    {
        string root = CliTestHost.CreateTempDir("lpb-p8-outcome-json-");
        try
        {
            string image = CliTestHost.CreateDummyFile(root, "photo.jpg");
            string video = CliTestHost.CreateDummyFile(root, "video.mp4");
            var args = new List<string> { image };
            if (merge) args.Add(video);
            args.AddRange(["--all-variants", "--dry-run", "--json", "--output", Path.Combine(root, "output")]);
            var result = await CliTestHost.RunAsync(merge ? MergeCommand.Create() : SplitCommand.Create(), args.ToArray());
            Assert.Equal(0, result.ExitCode);
            using var json = JsonDocument.Parse(result.StdOut);
            Assert.Equal("all-variants", json.RootElement.GetProperty("mode").GetString());
            var rows = json.RootElement.GetProperty("files").EnumerateArray().ToArray();
            Assert.NotEmpty(rows);
            foreach (var row in rows)
                Assert.Equal(JsonValueKind.Null, row.GetProperty("Outcome").ValueKind);
            if (merge)
            {
                Assert.Equal(19, rows.Length);
                Assert.Equal(19, rows.Select(row => row.GetProperty("Name").GetString()).Distinct().Count());
                Assert.DoesNotContain(rows, row => string.Equals(row.GetProperty("Name").GetString(), "MotionPhoto_HEIC+MOV", StringComparison.Ordinal));
                Assert.Equal(2, rows.Count(row => row.GetProperty("TargetVersion").GetString() == "mpv2"));
                Assert.Equal(2, rows.Count(row => row.GetProperty("TargetVersion").GetString() == "mpv3"));
                Assert.Equal(3, rows.Count(row => row.GetProperty("TargetVersion").GetString() == "v6"));
                Assert.Equal(3, rows.Count(row => row.GetProperty("TargetVersion").GetString() == "honor-v2"));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static ProductOperationOutcome Outcome(ProductOperationKind kind, ProductOperationStatus status) => new()
    {
        OperationId = Guid.NewGuid(), Operation = kind, Status = status,
        StartedUtc = DateTimeOffset.UtcNow, CompletedUtc = DateTimeOffset.UtcNow,
        Diagnostic = new() { Stage = ProductOperationStage.Publication, Message = "Synthetic projection fixture" }
    };

    private static JsonDocument Serialize(object value) => JsonDocument.Parse(JsonSerializer.Serialize(value,
        new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } }));
}

// ==================== Merged from FolderDetectionTests.cs ====================

/// <summary>目录自动识别：位置参数不带扩展名 = 批量模式；带扩展名 = 单文件模式。</summary>
[Collection("cli-log")]
public sealed class FolderDetectionTests
{
    [Fact]
    public async Task Split_ExistingFolderWithoutDash_EntersBatchMode()
    {
        string dir = CliTestHost.CreateTempDir("lpb_test_split_");
        try
        {
            var r = await CliTestHost.RunAsync(SplitCommand.Create(), dir, "--dry-run", "--json");
            Assert.Equal(0, r.ExitCode);
            Assert.Contains("\"mode\": \"batch\"", r.StdOut);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Merge_ExistingFolderWithoutDash_EntersBatchMode()
    {
        string dir = CliTestHost.CreateTempDir("lpb_test_merge_");
        try
        {
            var r = await CliTestHost.RunAsync(MergeCommand.Create(), dir, "-p", "motionphoto", "--dry-run", "--json");
            Assert.Equal(0, r.ExitCode);
            Assert.Contains("\"mode\": \"batch\"", r.StdOut);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Repair_ExistingFolderWithoutDash_ReportsEmptyBatch()
    {
        string dir = CliTestHost.CreateTempDir("lpb_test_repair_");
        try
        {
            var r = await CliTestHost.RunAsync(RepairCommand.Create(), dir, "--dry-run", "--json");
            Assert.Equal(0, r.ExitCode);
            Assert.Contains("\"results\":[]", r.StdOut);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task FolderNameWithDot_StillDetectedAsFolder()
    {
        string root = CliTestHost.CreateTempDir("lpb_test_dot_");
        string dir = Path.Combine(root, "My.Photos");
        Directory.CreateDirectory(dir);
        try
        {
            var r = await CliTestHost.RunAsync(SplitCommand.Create(), dir, "--dry-run", "--json");
            Assert.Equal(0, r.ExitCode);
            Assert.Contains("\"mode\": \"batch\"", r.StdOut);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task FileWithImageExtension_StaysSingleFile()
    {
        string dir = CliTestHost.CreateTempDir("lpb_test_file_");
        string photo = CliTestHost.CreateDummyFile(dir, "photo.jpg");
        try
        {
            var r = await CliTestHost.RunAsync(SplitCommand.Create(), photo, "--dry-run", "--json");
            Assert.Equal(0, r.ExitCode);
            Assert.Contains("\"mode\": \"single\"", r.StdOut);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task NonexistentFolder_ReportsDirectoryNotFound()
    {
        string dir = CliTestHost.CreateTempDir("lpb_test_missing_");
        try
        {
            var r = await CliTestHost.RunAsync(SplitCommand.Create(), Path.Combine(dir, "no_such"), "--dry-run");
            Assert.Equal(1, r.ExitCode);
            Assert.Contains("Directory not found", r.StdErr);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task FileWithoutExtension_TreatedAsFolderWithHint()
    {
        string dir = CliTestHost.CreateTempDir("lpb_test_noext_");
        string file = CliTestHost.CreateDummyFile(dir, "IMG_1234");
        try
        {
            var r = await CliTestHost.RunAsync(SplitCommand.Create(), file, "--dry-run");
            Assert.Equal(1, r.ExitCode);
            Assert.Contains("this is a file without a file extension", r.StdErr);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
