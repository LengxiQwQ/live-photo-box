using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/P4SourceLeaseRegressionTests.cs ====================

public sealed class P4SourceLeaseRegressionTests
{
    [Theory]
    [InlineData("copy")]
    [InlineData("transcode")]
    [InlineData("auxiliary")]
    [Trait("Category", "RealSamples")]
    public async Task ConcurrentWriter_RejectsAtSourceReadBoundary(string operation)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = PrepareSource(workspace.RootDirectory, operation);
        byte[] before = File.ReadAllBytes(source);
        using (var writer = new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            await AssertReadRejected(operation, source, workspace.RootDirectory);
        Assert.Equal(before, File.ReadAllBytes(source));
        Assert.Single(Directory.GetFiles(workspace.RootDirectory));
    }

    [Theory]
    [InlineData("copy")]
    [InlineData("heic-copy")]
    [InlineData("image")]
    [InlineData("primary")]
    [InlineData("auxiliary")]
    [InlineData("probe")]
    [InlineData("remux")]
    [InlineData("transcode")]
    [Trait("Category", "RealSamples")]
    public async Task JunctionAncestor_RejectsAtSourceReadBoundary(string operation)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = PrepareSource(workspace.RootDirectory, operation);
        string before = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        string junction = Path.Combine(workspace.RootDirectory, "redirect");
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junction}\" \"{workspace.RootDirectory}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        })!;
        string creation = await process.StandardOutput.ReadToEndAsync() + await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, creation);
        try
        {
            Assert.True((File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0);
            await AssertReadRejected(operation, Path.Combine(junction, Path.GetFileName(source)), workspace.RootDirectory);
        }
        finally { Directory.Delete(junction); }

        Assert.Equal(before, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))));
        Assert.Single(Directory.GetFiles(workspace.RootDirectory));
    }

    private static string PrepareSource(string directory, string operation)
    {
        string name = operation switch
        {
            "primary" or "auxiliary" or "heic-copy" => "苹果双文件.HEIC",
            "probe" or "remux" or "transcode" => "苹果双文件.MOV",
            _ => "oppo.jpg"
        };
        string path = Path.Combine(directory, name);
        File.Copy(TestSampleResolver.ResolveSample(name), path);
        return path;
    }

    private static async Task AssertReadRejected(string operation, string source, string directory)
    {
        if (operation == "auxiliary")
        {
            using var context = NativeContext.Create();
            var info = new NativeHeicAuxiliaryInfo { StructSize = (uint)Marshal.SizeOf<NativeHeicAuxiliaryInfo>() };
            // A nonzero selector gets past ABI argument validation. The error
            // proves source-open rejection before graph/item interpretation.
            NativeResult result = NativeMethods.DecodeHeicAuxiliaryImage(context.Handle, source, 1, ref info);
            Assert.NotEqual(NativeResult.Ok, result);
            Assert.Contains("HEIC input is unavailable", context.GetLastError(), StringComparison.Ordinal);
            return;
        }

        Func<Task> action = operation switch
        {
            "copy" => () => NativeMediaService.ConvertImageAsync(source, Path.Combine(directory, "out.jpg"), ImageContainer.Jpeg, 85),
            "heic-copy" => () => NativeMediaService.ConvertImageAsync(source, Path.Combine(directory, "out.heic"), ImageContainer.Heic, 85),
            "image" => () => NativeMediaService.ConvertImageAsync(source, Path.Combine(directory, "out.heic"), ImageContainer.Heic, 85),
            "primary" => () => NativeMediaService.DecodeHeicPrimaryAsync(source),
            "probe" => () => NativeMediaService.ProbeVideoAsync(source),
            "remux" => () => NativeMediaService.RemuxVideoAsync(source, Path.Combine(directory, "out.mov"), VideoContainer.Mov),
            "transcode" => () => NativeMediaService.TranscodeVideoAsync(source, Path.Combine(directory, "out.mp4"), VideoContainer.Mp4, VideoCodec.H264, 23),
            _ => throw new ArgumentException(operation)
        };
        Exception error = await Assert.ThrowsAnyAsync<Exception>(action);
        string expected = operation switch
        {
            "copy" or "heic-copy" or "image" => "Cannot read the input image header",
            "primary" => "HEIC input is unavailable",
            "probe" => "Cannot open video file for probing",
            "remux" => "Cannot open input video file for remux",
            "transcode" => "video source could not be pinned read-only",
            _ => throw new ArgumentException(operation)
        };
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }
}

// ==================== Merged from Media/P5TransformSourceLeaseTests.cs ====================

public sealed unsafe class P5TransformSourceLeaseTests
{
    private sealed class Mutation(string path)
    {
        public string Path = path;
        public int Calls;
        public int SuccessfulWrites;
    }

    // A valid fixed 8x8 grayscale JPEG. Transpose is a perfect DCT transform
    // even for a partial MCU. The byte mutation is a real shared-file write,
    // performed from the existing cancellation callback after observation read.
    private const string Jpeg = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQERMUFRUVDA8XGBYUGBIUFRT/wAALCAAIAAgBAREA/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/9oACAEBAAA/AOf/AOSX/wDFpvhN/wAjr/x6694ms/8AmCdntbZx/wAvfUPIP+PflV/f5Nv/AP/Z";

    [Fact]
    public void Transform_PinsSourceAcrossObservationAndRead()
    {
        using var workspace = new TestFixtureWorkspace();
        string source = System.IO.Path.Combine(workspace.RootDirectory, "source.jpg");
        string output = System.IO.Path.Combine(workspace.RootDirectory, "transpose.jpg");
        byte[] original = Convert.FromBase64String(Jpeg);
        File.WriteAllBytes(source, original);
        var state = new Mutation(source);
        GCHandle stateHandle = GCHandle.Alloc(state);
        nint context = 0;
        try
        {
            var options = new NativeContextOptions { StructSize = (uint)sizeof(NativeContextOptions),
                AbiVersion = NativeRuntime.SupportedAbiVersion,
                CancelCallback = (nint)(delegate* unmanaged[Cdecl]<nint, int>)&AttemptMutation,
                UserData = GCHandle.ToIntPtr(stateHandle) };
            Assert.Equal(NativeResult.Ok, NativeMethods.CreateContext((nint)(&options), out context));
            Assert.Equal(NativeResult.Ok, NativeMethods.TransformJpegLosslessly(context, source, output, 5));
            Assert.True(state.Calls >= 2, "The real Native observation/read boundary was not reached.");
            Assert.Equal(0, state.SuccessfulWrites);
            Assert.Equal(original, File.ReadAllBytes(source));
        }
        finally
        {
            if (context != 0) NativeMethods.DestroyContext(context);
            stateHandle.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int AttemptMutation(nint userData)
    {
        try
        {
            var state = (Mutation)GCHandle.FromIntPtr(userData).Target!;
            if (++state.Calls < 2) return 0;
            using var writer = new FileStream(state.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            // Rewrite the same byte: the assertion is exclusive source ownership,
            // independent of whether a raced replacement happens to look valid.
            writer.WriteByte(0xff);
            state.SuccessfulWrites++;
        }
        catch { /* A read lease must reject this real write attempt. */ }
        return 0;
    }
}

// ==================== Merged from Media/P4PublicationRegressionTests.cs ====================

public sealed class P4PublicationRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Publication_ChangedContentOnSameObject_RejectsAndCleansOwnedStage(bool changeLength)
    {
        using var workspace = new TestFixtureWorkspace();
        string staged = Path.Combine(workspace.RootDirectory, "vid-conv-rewrite.mp4");
        string final = Path.Combine(workspace.RootDirectory, "final.mp4");
        MediaArtifact artifact = CreateArtifact(staged);
        File.WriteAllBytes(staged, changeLength ? [9, 8, 7] : [9, 8, 7, 6]);
        Assert.Equal(artifact.FileIdentity, WindowsFileIdentity.Capture(staged));

        Assert.Throws<IOException>(() => VideoTranscodeService.PublishConverterArtifactNoReplace(artifact, final));

        Assert.False(File.Exists(final));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory));
    }

    [Fact]
    public void Publication_ReplacedStage_LeavesForeignObjectUntouched()
    {
        using var workspace = new TestFixtureWorkspace();
        string staged = Path.Combine(workspace.RootDirectory, "vid-conv-replaced.mp4");
        string retained = Path.Combine(workspace.RootDirectory, "retained.mp4");
        string final = Path.Combine(workspace.RootDirectory, "final.mp4");
        MediaArtifact artifact = CreateArtifact(staged);
        File.Move(staged, retained);
        File.WriteAllBytes(staged, [9, 8, 7, 6]);

        Assert.ThrowsAny<Exception>(() => VideoTranscodeService.PublishConverterArtifactNoReplace(artifact, final));

        Assert.Equal(new byte[] { 9, 8, 7, 6 }, File.ReadAllBytes(staged));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(retained));
        Assert.False(File.Exists(final));
    }

    [Fact]
    public void Publication_PinsCallerDirectoryAgainstRename_AndReleasesLease()
    {
        using var workspace = new TestFixtureWorkspace();
        string parent = Path.Combine(workspace.RootDirectory, "parent");
        string moved = Path.Combine(workspace.RootDirectory, "moved");
        Directory.CreateDirectory(parent);
        string staged = Path.Combine(parent, "vid-conv-directory.mp4");
        string final = Path.Combine(parent, "final.mp4");
        MediaArtifact artifact = CreateArtifact(staged);
        bool reached = false;
        Action? previous = VideoTranscodeService.PublicationLeaseTestHook.Value;
        try
        {
            VideoTranscodeService.PublicationLeaseTestHook.Value = () =>
            {
                reached = true;
                Assert.Throws<IOException>(() => Directory.Move(parent, moved));
            };
            VideoTranscodeService.PublishConverterArtifactNoReplace(artifact, final);
        }
        finally
        {
            VideoTranscodeService.PublicationLeaseTestHook.Value = previous;
        }

        Assert.True(reached);
        Assert.Equal(artifact.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(final))));
        Directory.Move(parent, moved);
        File.Delete(Path.Combine(moved, "final.mp4"));
        Directory.Delete(moved);
    }

    [Fact]
    public void Registration_TargetConflict_DoesNotLoseEitherOwnershipReceipt()
    {
        using var workspace = new MediaWorkspace();
        string staged = workspace.AllocateFilePath("vid-conv", ".mp4");
        string final = workspace.AllocateFilePath("existing", ".mp4");
        MediaArtifact first = CreateArtifact(staged);
        MediaArtifact second = CreateArtifact(final);
        Assert.True(workspace.RegisterCreatedFile(staged, first.FileIdentity!, first.ByteLength, first.Sha256, "test"));
        Assert.True(workspace.RegisterCreatedFile(final, second.FileIdentity!, second.ByteLength, second.Sha256, "test"));

        Assert.Throws<IOException>(() => workspace.RegisterPublishedFile(
            new PublishedOwnedFile(final, first.FileIdentity!, first.ByteLength, first.Sha256!), true));

        Assert.True(workspace.HasRegisteredFile(staged, first.FileIdentity!));
        Assert.True(workspace.HasRegisteredFile(final, second.FileIdentity!));
    }

    private static MediaArtifact CreateArtifact(string path)
    {
        byte[] bytes = [1, 2, 3, 4];
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        output.Write(bytes);
        output.Flush(true);
        return new MediaArtifact
        {
            Path = path,
            Kind = MediaArtifactKind.MotionVideo,
            ByteLength = bytes.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
            FileIdentity = WindowsFileIdentity.Capture(output.SafeFileHandle)
        };
    }
}

// ==================== Merged from Media/ProductSourceActionGuardTests.cs ====================

public sealed class ProductSourceActionGuardTests
{
    [Theory]
    [InlineData("move")]
    [InlineData("occupied")]
    [InlineData("changed")]
    public async Task ArchivePostProcessingReturnsExpectedResultsWithoutThrowing(string scenario)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, "source.jpg");
        string output = Path.Combine(workspace.RootDirectory, "output.jpg");
        string archive = Path.Combine(workspace.RootDirectory, "archive");
        File.WriteAllText(source, "original source"); File.WriteAllText(output, "committed output");
        Directory.CreateDirectory(archive);
        string destination = Path.Combine(archive, "source.jpg");
        ProductCommittedArtifact[] artifacts = [new() { Role = "TargetLivePhoto", Path = output }];
        var guard = ProductSourceActionGuard.Capture([source], artifacts);
        var outcome = new ProductOperationOutcome { Status = ProductOperationStatus.Success,
            CompletionKind = ProductCompletionKind.TargetCompleted, Inputs = [source], CommittedOutputs = artifacts, SourceActionGuard = guard };
        if (scenario == "occupied") File.WriteAllText(destination, "foreign archive member");
        if (scenario == "changed") File.WriteAllText(source, "changed source");
        var events = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        ProductSourcePostProcessing processing;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try { processing = await ProductSourcePostProcessor.ProcessAsync(outcome, [source], true, archive, default); }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.Empty(events);
        Assert.Equal("move", processing.Action);
        Assert.Equal(scenario == "move" ? "completed" : "failed", processing.Status);
        if (scenario == "move")
        {
            Assert.False(File.Exists(source));
            Assert.Equal("original source", File.ReadAllText(destination));
        }
        else
        {
            Assert.Equal(scenario == "changed" ? "changed source" : "original source", File.ReadAllText(source));
            if (scenario == "occupied") Assert.Equal("foreign archive member", File.ReadAllText(destination));
            else Assert.False(File.Exists(destination));
        }
        Assert.Equal("committed output", File.ReadAllText(output));
    }

    [Fact]
    public void QueuedReadFailureStillPinsOriginalAgainstReplacement()
    {
        using var workspace = new TestFixtureWorkspace();
        string input = Path.Combine(workspace.RootDirectory, "source");
        string replacement = Path.Combine(workspace.RootDirectory, "replacement");
        File.WriteAllText(input, "original"); File.WriteAllText(replacement, "foreign");
        using var exclusive = File.Open(input, FileMode.Open, FileAccess.Read, FileShare.None);
        using var protection = new SourceInputProtection([input]);
        exclusive.Dispose();
        // The metadata pin must still prevent replacement after the original
        // reason for the read failure has disappeared.
        Assert.Throws<UnauthorizedAccessException>(() => File.Move(replacement, input, overwrite: true));
        File.WriteAllText(Path.Combine(workspace.RootDirectory, "independent"), "safe independent output");
        Assert.Equal("original", File.ReadAllText(input));
        Assert.Equal("foreign", File.ReadAllText(replacement));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacedSourceOrOutputCannotAuthorizePostProcessing(bool replaceOutput)
    {
        using var workspace = new TestFixtureWorkspace();
        string input = Path.Combine(workspace.RootDirectory, "source.jpg");
        string output = Path.Combine(workspace.RootDirectory, "output.jpg");
        File.WriteAllText(input, "original source"); File.WriteAllText(output, "committed output");
        ProductCommittedArtifact[] artifacts = [new() { Role = "TargetLivePhoto", Path = output }];
        var guard = ProductSourceActionGuard.Capture([input], artifacts);
        var outcome = new ProductOperationOutcome { Status = ProductOperationStatus.Success,
            Inputs = [input], CommittedOutputs = artifacts, SourceActionGuard = guard };
        guard.Validate(outcome, [input]);
        string target = replaceOutput ? output : input;
        string replacement = Path.Combine(workspace.RootDirectory, "replacement");
        File.Copy(target, replacement); // Same bytes, different Windows file object.
        File.Move(replacement, target, overwrite: true);
        Assert.Throws<IOException>(() => guard.Validate(outcome, [input]));
        Assert.True(File.Exists(input)); Assert.True(File.Exists(output));
    }

    [Fact]
    public void YellowAndHistoricalReceiptsNeverAuthorizeSourceActions()
    {
        using var workspace = new TestFixtureWorkspace();
        string input = Path.Combine(workspace.RootDirectory, "source");
        string output = Path.Combine(workspace.RootDirectory, "output");
        File.WriteAllText(input, "source"); File.WriteAllText(output, "output");
        ProductCommittedArtifact[] artifacts = [new() { Role = "TargetLivePhoto", Path = output }];
        var guard = ProductSourceActionGuard.Capture([input], artifacts);
        var outcome = new ProductOperationOutcome { Status = ProductOperationStatus.Success,
            Inputs = [input], CommittedOutputs = artifacts, SourceActionGuard = guard };
        Assert.Throws<IOException>(() => guard.Validate(outcome with { Status = ProductOperationStatus.Warning }, [input]));
        Assert.Throws<IOException>(() => guard.Validate(outcome with { SourceActionGuard = null }, [input]));
        File.WriteAllText(output, "changed output");
        Assert.Throws<IOException>(() => guard.Validate(outcome, [input]));
        Assert.True(File.Exists(input));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CaptureRefusesOutputThatChangedBeforeGuardCreation(bool hashMismatch)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = workspace.AllocateFilePath("source", ".jpg");
        string output = workspace.AllocateFilePath("output", ".mp4");
        byte[] original = [1, 2, 3, 4], changed = [4, 3, 2, 1];
        File.WriteAllBytes(source, original); File.WriteAllBytes(output, changed);
        ProductCommittedArtifact[] artifacts = [new() { Role = "MotionVideo", Path = output,
            ByteLength = hashMismatch ? changed.Length : changed.Length + 1,
            Sha256 = hashMismatch ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original)) : null }];
        var capture = ProductSourceActionGuard.TryCapture([source], artifacts);
        Assert.Null(capture.Guard); Assert.IsType<IOException>(capture.Failure);
        Assert.Equal(original, File.ReadAllBytes(source));
    }

}

// ==================== Merged from Media/PlatformFilesystemTests.cs ====================

public sealed class PlatformFilesystemTests
{
    private static string Sample => TestSampleResolver.ResolveSample("oppo.jpg");

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ImageCopy_ExistingDestination_PreservesForeignFileAndCleansOwnedTemp()
    {
        using var workspace = new TestFixtureWorkspace();
        string destination = Path.Combine(workspace.RootDirectory, "目标-冲突.jpg");
        byte[] sentinel = [0x46, 0x4F, 0x52, 0x45, 0x49, 0x47, 0x4E];
        await File.WriteAllBytesAsync(destination, sentinel);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            NativeMediaService.ConvertImageAsync(Sample, destination, ImageContainer.Jpeg, 90));

        Assert.Equal(sentinel, await File.ReadAllBytesAsync(destination));
        Assert.Empty(Directory.EnumerateFiles(workspace.RootDirectory, "lpb-image-copy-*.tmp"));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ImageCopy_RealExclusiveShareLock_FailsBeforePublish()
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, "源-锁定.jpg");
        string destination = Path.Combine(workspace.RootDirectory, "输出-锁定.jpg");
        File.Copy(Sample, source);
        byte[] before = await File.ReadAllBytesAsync(source);

        using (var sourceLock = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<Exception>(() =>
                NativeMediaService.ConvertImageAsync(source, destination, ImageContainer.Jpeg, 90));
        }

        Assert.Equal(before, await File.ReadAllBytesAsync(source));
        Assert.False(File.Exists(destination));
        Assert.Empty(Directory.EnumerateFiles(workspace.RootDirectory, "lpb-image-copy-*.tmp"));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ImageCopy_UnicodePaths_PublishesExactCopyWithoutChangingSource()
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, "源-相片.jpg");
        string destination = Path.Combine(workspace.RootDirectory, "结果-相片.jpg");
        File.Copy(Sample, source);
        byte[] before = await File.ReadAllBytesAsync(source);

        bool reencoded = await NativeMediaService.ConvertImageAsync(
            source, destination, ImageContainer.Jpeg, 90);

        Assert.False(reencoded);
        Assert.Equal(before, await File.ReadAllBytesAsync(source));
        Assert.Equal(before, await File.ReadAllBytesAsync(destination));
        Assert.Empty(Directory.EnumerateFiles(workspace.RootDirectory, "lpb-image-copy-*.tmp"));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ImageCopy_SourceDestinationAlias_IsRejectedWithoutMutation()
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, "源-同名.jpg");
        File.Copy(Sample, source);
        byte[] before = await File.ReadAllBytesAsync(source);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            NativeMediaService.ConvertImageAsync(source, source, ImageContainer.Jpeg, 90));

        Assert.Equal(before, await File.ReadAllBytesAsync(source));
        Assert.Single(Directory.EnumerateFiles(workspace.RootDirectory));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task NativeBackends_ConcurrentWriterWithReadShare_FailsClosed()
    {
        using var workspace = new TestFixtureWorkspace();
        string jpegSource = Path.Combine(workspace.RootDirectory, "writer-shared.jpg");
        string heicSource = Path.Combine(workspace.RootDirectory, "writer-shared.heic");
        string videoSource = Path.Combine(workspace.RootDirectory, "writer-shared.mov");
        string outJpeg = Path.Combine(workspace.RootDirectory, "out.jpg");
        string outHeic = Path.Combine(workspace.RootDirectory, "out.heic");

        File.Copy(Sample, jpegSource);
        File.Copy(TestSampleResolver.ResolveSample("苹果双文件.HEIC"), heicSource);
        File.Copy(TestSampleResolver.ResolveSample("苹果双文件.MOV"), videoSource);

        using (var writerJpeg = new FileStream(jpegSource, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        using (var writerHeic = new FileStream(heicSource, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        using (var writerVideo = new FileStream(videoSource, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => NativeMediaService.DecodeHeicPrimaryAsync(heicSource));
            await Assert.ThrowsAnyAsync<Exception>(() => NativeMediaService.ProbeVideoAsync(videoSource));
            await Assert.ThrowsAnyAsync<Exception>(() =>
                NativeMediaService.RemuxVideoAsync(videoSource, Path.Combine(workspace.RootDirectory, "remux.mov"), VideoContainer.Mov));
            await Assert.ThrowsAnyAsync<Exception>(() =>
                NativeMediaService.ConvertImageAsync(jpegSource, outHeic, ImageContainer.Heic, 85));
            await Assert.ThrowsAnyAsync<Exception>(() =>
                NativeMediaService.TransformJpegLosslesslyAsync(jpegSource, outJpeg, (int)ImageTransformKind.Rotate90));
        }

        Assert.False(File.Exists(outJpeg));
        Assert.False(File.Exists(outHeic));
    }
}
