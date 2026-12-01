using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Protocols.Cleaning;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/P9StructuredTargetWriterTests.cs ====================

public sealed class P9StructuredTargetWriterTests
{
    private static OutputProfile Profile => OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeStagingIsRetiredBeforePublicationValidation(bool rejectValidation)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(NativeStagingIsRetiredBeforePublicationValidation) + rejectValidation);
        var bundle = P9TargetTestInputs.Bundle(folder.Path);
        string staging = Path.Combine(folder.Path, "native-stage");
        Directory.CreateDirectory(staging);
        string final = Path.Combine(folder.Path, "target.jpg");
        bool observed = false;
        using var hook = new P9TargetPublicationTests.ReaderHook((_, _) =>
        {
            observed = true;
            Assert.False(File.Exists(final));
            Assert.Empty(Directory.GetFiles(staging));
            if (rejectValidation) throw new InvalidDataException("Rejected before publication");
        });
        var operation = StructuredTargetWriterService.WriteAsync(bundle, Profile, final, staging, false, CancellationToken.None);
        if (rejectValidation) await Assert.ThrowsAsync<InvalidDataException>(() => operation);
        else await operation;
        Assert.True(observed);
        Assert.Equal(!rejectValidation, File.Exists(final));
        Assert.Empty(Directory.GetFiles(staging));
        Directory.Delete(staging);
    }

    [Theory]
    [InlineData(0L, false)] [InlineData(599999L, false)] [InlineData(null, false)] [InlineData(0L, true)]
    public async Task NativeWriterFreshValidatorAndGuardedPublicationCompleteRealLoop(long? cover, bool ordinaryXmp)
    {
        string caseName = nameof(NativeWriterFreshValidatorAndGuardedPublicationCompleteRealLoop) + (cover?.ToString() ?? "unknown") + ordinaryXmp;
        using var folder = new P9TargetTestInputs.Folder(caseName);
        const string ordinary = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:t=\"urn:independent:ordinary\" t:Keep=\"preserve-exactly\"/></rdf:RDF></x:xmpmeta>";
        var bundle = P9TargetTestInputs.Bundle(folder.Path, cover,
            ordinaryXmp ? P9TargetTestInputs.AddXmp(P9TargetTestInputs.Image, ordinary) : null);
        string imageHash = bundle.PrimaryImage.Sha256!, videoHash = bundle.MotionVideo!.Sha256!;
        string final = Path.Combine(folder.Path, "target.jpg");
        bool reopened = false;
        using var hook = new P9TargetPublicationTests.ReaderHook((stage, reader) =>
        { Assert.False(File.Exists(final)); Assert.True(reader.Length > bundle.PrimaryImage.ByteLength); reopened = true; });
        var receipt = await StructuredTargetWriterService.WriteAsync(bundle, Profile, final, folder.Path, false, CancellationToken.None);
        Assert.True(reopened); Assert.Equal(receipt.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(final))));
        Assert.Equal(imageHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(bundle.PrimaryImage.Path))));
        Assert.Equal(videoHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(bundle.MotionVideo.Path))));
        using var output = File.OpenRead(final); var expected = new TargetValidationExpectations(2, 0, 2, cover);
        var report = NativeTargetValidator.Observe(output, expected, CancellationToken.None); NativeTargetValidator.RequirePass(report, expected);
        byte[] bytes = File.ReadAllBytes(final);
        Assert.Equal(P9TargetTestInputs.Video, bytes.AsSpan(checked((int)report.Observed.VideoOffset)).ToArray());
        if (ordinaryXmp) Assert.Contains("t:Keep=\"preserve-exactly\"", Encoding.UTF8.GetString(bytes));
        Assert.Equal(3, Directory.GetFiles(folder.Path).Length);
        string? evidence = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R2_OUTPUTS");
        if (!string.IsNullOrWhiteSpace(evidence))
        { Directory.CreateDirectory(evidence); File.Copy(final, Path.Combine(evidence, caseName + ".jpg"), true); }
    }

    [Fact]
    public async Task NativeMovWriterAndIndependentFreshValidationPublishExactCopiedMov()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(NativeMovWriterAndIndependentFreshValidationPublishExactCopiedMov));
        var bundle = P9TargetTestInputs.Bundle(folder.Path, mov: true);
        string final = Path.Combine(folder.Path, "target.jpg");
        await StructuredTargetWriterService.WriteAsync(bundle,
            OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMov), final, folder.Path, false, CancellationToken.None);
        using var reader = File.OpenRead(final); var expected = new TargetValidationExpectations(2, 1, 2, 0);
        var observed = NativeTargetValidator.Observe(reader, expected, CancellationToken.None); NativeTargetValidator.RequirePass(observed, expected);
        Assert.Equal(File.ReadAllBytes(bundle.MotionVideo!.Path), File.ReadAllBytes(final).AsSpan(checked((int)observed.Observed.VideoOffset)).ToArray());
        Assert.Equal(3, Directory.GetFiles(folder.Path).Length);
        string? evidence = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R2_OUTPUTS");
        if (!string.IsNullOrWhiteSpace(evidence)) { Directory.CreateDirectory(evidence); File.Copy(final, Path.Combine(evidence, "NativeMovWriter.jpg"), true); }
    }

    [Fact]
    public async Task NativeAudioWriterPublishesBothUnchangedVideoAndAudioPayload()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(NativeAudioWriterPublishesBothUnchangedVideoAndAudioPayload));
        var bundle = P9TargetTestInputs.Bundle(folder.Path, audio: true); string final = Path.Combine(folder.Path, "target.jpg");
        await StructuredTargetWriterService.WriteAsync(bundle, Profile, final, folder.Path, false, CancellationToken.None);
        using var reader = File.OpenRead(final); var expected = new TargetValidationExpectations(2, 0, 2, 0);
        var report = NativeTargetValidator.Observe(reader, expected, CancellationToken.None); NativeTargetValidator.RequirePass(report, expected);
        Assert.Equal(File.ReadAllBytes(bundle.MotionVideo!.Path), File.ReadAllBytes(final).AsSpan(checked((int)report.Observed.VideoOffset)).ToArray());
        string? evidence = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R2_OUTPUTS");
        if (!string.IsNullOrWhiteSpace(evidence)) { Directory.CreateDirectory(evidence); File.Copy(final, Path.Combine(evidence, "NativeAudioWriter.jpg"), true); }
    }

    [Fact]
    public async Task StalePreparedHashCannotProduceOutputOrAlterInputs()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(StalePreparedHashCannotProduceOutputOrAlterInputs));
        var bundle = P9TargetTestInputs.Bundle(folder.Path);
        File.AppendAllText(bundle.PrimaryImage.Path, "changed"); byte[] changed = File.ReadAllBytes(bundle.PrimaryImage.Path);
        string final = Path.Combine(folder.Path, "target.jpg");
        await Assert.ThrowsAsync<IOException>(() => StructuredTargetWriterService.WriteAsync(bundle, Profile, final, folder.Path, false, CancellationToken.None));
        Assert.False(File.Exists(final)); Assert.Equal(changed, File.ReadAllBytes(bundle.PrimaryImage.Path)); Assert.Equal(2, Directory.GetFiles(folder.Path).Length);
    }

    [Fact]
    public async Task ExplicitAuxiliaryCannotBeSilentlyDiscardedByExperimentalPath()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(ExplicitAuxiliaryCannotBeSilentlyDiscardedByExperimentalPath));
        var bundle = P9TargetTestInputs.Bundle(folder.Path); bundle = bundle with { GainMap = bundle.PrimaryImage };
        await Assert.ThrowsAsync<NotSupportedException>(() => StructuredTargetWriterService.WriteAsync(bundle, Profile,
            Path.Combine(folder.Path, "target.jpg"), folder.Path, false, CancellationToken.None, preservationPolicy: PreservationPolicy.Strict)); Assert.Equal(2, Directory.GetFiles(folder.Path).Length);
    }

    [Fact]
    public async Task PartialKnownOrientationCannotDisappearWhenOtherChannelIsUnknown()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(PartialKnownOrientationCannotDisappearWhenOtherChannelIsUnknown));
        var bundle = P9TargetTestInputs.Bundle(folder.Path);
        bundle = bundle with { Semantics = bundle.Semantics with { Orientation = new NeutralOrientationSemantics
        { PrimaryImage = new NeutralOrientationTransform { ClockwiseRotationDegrees = 90, RotationEvidence = NeutralEvidenceState.Verified } } } };
        string finalPath = Path.Combine(folder.Path, "target.jpg");
        StructuredTargetWriteReceipt receipt = await StructuredTargetWriterService.WriteAsync(bundle, Profile,
            finalPath, folder.Path, false, CancellationToken.None);
        try
        {
            Assert.True(receipt.IsIsolatedCandidate, "Orientation mismatch must be rejected from normal publication and quarantined.");
            Assert.IsType<TargetValidationException>(receipt.ValidationFailure);
            Assert.False(File.Exists(finalPath));
            Assert.Equal(2, Directory.GetFiles(folder.Path).Length);
        }
        finally
        {
            if (!string.IsNullOrEmpty(receipt.IsolationDirectory) && Directory.Exists(receipt.IsolationDirectory))
                Directory.Delete(receipt.IsolationDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData(2)] [InlineData(6)] [InlineData(5)]
    public async Task RealDirectoryAclDenialBlocksNativeStageWithoutPublicationAndRestoresAcl(int target)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(RealDirectoryAclDenialBlocksNativeStageWithoutPublicationAndRestoresAcl) + target);
        var bundle = P9TargetTestInputs.Bundle(folder.Path, audio: target == 6);
        var selectedProfile = target == 6 ? OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4) :
            target == 5 ? OutputProfile.Create(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.JpegMp4) : Profile;
        string denied = Path.Combine(folder.Path, "denied-stage"); Directory.CreateDirectory(denied);
        var directory = new DirectoryInfo(denied);
        DirectorySecurity original = directory.GetAccessControl(AccessControlSections.Access);
        string before = original.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        int probeError = 0; string? stageFailure = null;
        try
        {
            DirectorySecurity restricted = directory.GetAccessControl(AccessControlSections.Access);
            restricted.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
                FileSystemRights.CreateFiles, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
            directory.SetAccessControl(restricted);
            var deniedProbe = Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllBytes(Path.Combine(denied, "probe.bin"), [1]));
            probeError = deniedProbe.HResult;
            string final = Path.Combine(folder.Path, "target.jpg");
            var failure = await Assert.ThrowsAsync<IOException>(() => StructuredTargetWriterService.WriteAsync(bundle, selectedProfile,
                final, denied, false, CancellationToken.None));
            stageFailure = failure.Message;
            Assert.False(File.Exists(final)); Assert.Empty(Directory.GetFiles(denied));
            Assert.Equal(bundle.PrimaryImage.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(bundle.PrimaryImage.Path))));
            Assert.Equal(bundle.MotionVideo!.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(bundle.MotionVideo.Path))));
        }
        finally
        {
            // Persist an explicitly marked descriptor. Reusing an unmodified
            // DirectorySecurity snapshot does not mark its Access section dirty.
            var restored = new DirectorySecurity();
            restored.SetSecurityDescriptorSddlForm(before, AccessControlSections.Access);
            directory.SetAccessControl(restored);
            string after = directory.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            Assert.Equal(before, after);
            string? evidence = Environment.GetEnvironmentVariable(target == 6 ? "LIVEPHOTOBOX_P9_R4_OUTPUTS" : target == 5 ? "LIVEPHOTOBOX_P9_R5_OUTPUTS" : "LIVEPHOTOBOX_P9_R2_OUTPUTS");
            if (!string.IsNullOrWhiteSpace(evidence))
            {
                Directory.CreateDirectory(evidence);
                File.WriteAllText(Path.Combine(evidence, "real-acl-denial.json"), System.Text.Json.JsonSerializer.Serialize(new
                { classification = "Real Windows DACL CreateFiles denial; not injected", probeHResult = probeError, stageFailure,
                    exactAclRestored = before == after, beforeSddl = before, afterSddl = after }));
            }
            Directory.Delete(denied);
        }
        Assert.Equal(2, Directory.GetFiles(folder.Path).Length);
    }

    [Fact]
    public async Task TargetCannotOverwritePreparedInput()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(TargetCannotOverwritePreparedInput));
        var bundle = P9TargetTestInputs.Bundle(folder.Path);
        await Assert.ThrowsAsync<IOException>(() => StructuredTargetWriterService.WriteAsync(bundle, Profile,
            bundle.PrimaryImage.Path, folder.Path, true, CancellationToken.None));
        Assert.Equal(bundle.PrimaryImage.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(bundle.PrimaryImage.Path))));
    }
}

// ==================== Merged from Media/P9TargetPublicationTests.cs ====================

public sealed class P9TargetPublicationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductCommitCancellationOrLateCollisionReturnsWithoutThrowAndKeepsForeignBytes(bool cancel)
    {
        using var folder=new P9TargetTestInputs.Folder(nameof(ProductCommitCancellationOrLateCollisionReturnsWithoutThrowAndKeepsForeignBytes)+cancel);
        string final=Path.Combine(folder.Path,"target.jpg");
        byte[] foreign={81,82,83},payload=P9TargetTestInputs.V2();
        using var cancellation=new CancellationTokenSource();
        var prior=WindowsSplitOutputPublisher.TestHook.Value;
        WindowsSplitOutputPublisher.TestHook.Value=(trace,_)=>
        {
            if(trace.Boundary==SplitPublicationBoundary.BeforeMissingTargetPublication)
            {
                if(cancel)cancellation.Cancel();else File.WriteAllBytes(final,foreign);
            }
            return Task.CompletedTask;
        };
        var events=new System.Collections.Concurrent.ConcurrentQueue<string>();
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> observer=(_,e)=>events.Enqueue(e.Exception.ToString());
        AppDomain.CurrentDomain.FirstChanceException+=observer;
        WindowsSplitOutputPublisher.PublicationAttempt attempt;
        try {attempt=await WindowsSplitOutputPublisher.TryPublishTargetAsync(final,false,
            (stream,token)=>Task.FromResult(TransactionStreamWriteAttempt.Write(stream,payload,token)),Expected,cancellation.Token);}
        finally {AppDomain.CurrentDomain.FirstChanceException-=observer;WindowsSplitOutputPublisher.TestHook.Value=prior;}
        Assert.Empty(events);
        Assert.NotNull(attempt.Failure);
        if(cancel){Assert.IsAssignableFrom<OperationCanceledException>(attempt.Failure);Assert.False(File.Exists(final));Assert.Empty(Directory.GetFiles(folder.Path));}
        else {Assert.IsType<IOException>(attempt.Failure);Assert.Equal(foreign,File.ReadAllBytes(final));Assert.Single(Directory.GetFiles(folder.Path));}
    }

    [Fact]
    public async Task ResultTransportKeepsEverySegmentAtItsDeclaredByteOffset()
    {
        using var folder=new P9TargetTestInputs.Folder(nameof(ResultTransportKeepsEverySegmentAtItsDeclaredByteOffset));
        byte[] source=P9TargetTestInputs.V2();
        byte[] comment=Enumerable.Repeat((byte)'x',65537).ToArray();
        comment[0]=0xff;comment[1]=0xfe;comment[2]=0xff;comment[3]=0xff;
        byte[] payload=source[..2].Concat(comment).Concat(comment).Concat(comment).Concat(source[2..]).ToArray();
        string final=Path.Combine(folder.Path,"target.jpg");
        var result=await WindowsSplitOutputPublisher.TryPublishTargetAsync(final,false,(stream,token)=>
        {
            for(int offset=0;offset<payload.Length;offset+=128*1024)
            {
                int count=Math.Min(128*1024,payload.Length-offset);
                if(TransactionStreamWriteAttempt.Write(stream,payload.AsSpan(offset,count),token,offset) is { } error)
                    return Task.FromResult<Exception?>(error);
            }
            return Task.FromResult<Exception?>(null);
        },Expected,default);
        Assert.Null(result.Failure);
        Assert.NotNull(result.Receipt);
        Assert.Equal(payload,File.ReadAllBytes(final));
        Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductValidationRefusalAndCancellationReturnWithoutFirstChanceOrPublication(bool cancel)
    {
        using var folder=new P9TargetTestInputs.Folder(nameof(ProductValidationRefusalAndCancellationReturnWithoutFirstChanceOrPublication)+cancel);
        string final=Path.Combine(folder.Path,"target.jpg");
        byte[] payload=cancel?P9TargetTestInputs.V2():new byte[]{99,98,97};
        using var cancellation=new CancellationTokenSource();
        var prior=NativeTargetValidator.ReadCallbackForTests.Value;
        var events=new System.Collections.Concurrent.ConcurrentQueue<string>();
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> observer=(_,e)=>events.Enqueue(e.Exception.ToString());
        if(cancel)NativeTargetValidator.ReadCallbackForTests.Value=()=>cancellation.Cancel();
        AppDomain.CurrentDomain.FirstChanceException+=observer;
        WindowsSplitOutputPublisher.PublicationAttempt result;
        try
        {
            result=await WindowsSplitOutputPublisher.TryPublishTargetAsync(final,false,
                (stream,token)=>Task.FromResult(TransactionStreamWriteAttempt.Write(stream,payload,token)),Expected,cancellation.Token);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException-=observer;
            NativeTargetValidator.ReadCallbackForTests.Value=prior;
        }
        Assert.Empty(events);
        Assert.Null(result.Receipt);
        if(cancel)Assert.IsAssignableFrom<OperationCanceledException>(result.Failure);
        else Assert.IsType<TargetValidationException>(result.Failure);
        Assert.False(File.Exists(final));
        Assert.Empty(Directory.GetFiles(folder.Path));
    }

    private static TargetValidationExpectations Expected => new(2, 0, 2, 0);
    private static async Task WriteValid(Stream stream, CancellationToken token) => await stream.WriteAsync(P9TargetTestInputs.V2(), token);

    [Fact]
    public async Task ValidationReopensFlushedReadOnlyStageBeforePublishingAndExpiresItsViews()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(ValidationReopensFlushedReadOnlyStageBeforePublishingAndExpiresItsViews));
        string final = Path.Combine(folder.Path, "target.jpg");
        byte[] payload = P9TargetTestInputs.V2(); Stream? writer = null; FileStream? view = null;
        WindowsSplitOutputPublisher.TargetPublicationStage? retained = null;
        using var hook = new ReaderHook((stage, reader) =>
        {
            Assert.False(File.Exists(final)); Assert.Throws<ObjectDisposedException>(() => writer!.WriteByte(1));
            retained = stage; view = reader; Assert.False(reader.CanWrite);
            using var bytes = new MemoryStream(); reader.CopyTo(bytes); Assert.Equal(payload, bytes.ToArray());
            Assert.Equal(payload.Length, stage.ByteLength); Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)), stage.Sha256);
        });
        var receipt = await WindowsSplitOutputPublisher.PublishTargetAsync(final, false,
            async (stream, token) => { writer = stream; await stream.WriteAsync(payload, token); }, Expected, CancellationToken.None);
        Assert.NotNull(retained); Assert.Equal(payload, await File.ReadAllBytesAsync(final)); Assert.Equal(payload.Length, receipt.ByteLength);
        Assert.Throws<ObjectDisposedException>(() => retained.OpenRead()); Assert.False(view!.CanRead); Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task RejectedValidationDoesNotPublishOrAlterExistingTarget(bool existing)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(RejectedValidationDoesNotPublishOrAlterExistingTarget) + existing);
        string final = Path.Combine(folder.Path, "target.jpg"); byte[] original = [11, 22, 33, 44];
        if (existing) await File.WriteAllBytesAsync(final, original);
        await Assert.ThrowsAsync<TargetValidationException>(() => WindowsSplitOutputPublisher.PublishTargetAsync(final, existing,
            async (stream, token) => await stream.WriteAsync(new byte[] { 99, 98, 97 }, token), Expected, CancellationToken.None));
        if (existing) Assert.Equal(original, await File.ReadAllBytesAsync(final)); else Assert.False(File.Exists(final));
        Assert.Equal(existing ? 1 : 0, Directory.GetFiles(folder.Path).Length);
    }

    [Fact]
    public async Task GuardBlocksActualForeignWriteDeleteAndRenameWhileFreshReaderIsOpen()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(GuardBlocksActualForeignWriteDeleteAndRenameWhileFreshReaderIsOpen));
        using var hook = new ReaderHook((stage, reader) =>
        {
            Assert.Throws<IOException>(() => File.WriteAllBytes(stage.Path, [99]));
            Assert.Throws<IOException>(() => File.Delete(stage.Path));
            Assert.Throws<IOException>(() => File.Move(stage.Path, stage.Path + ".foreign"));
            Assert.Equal(P9TargetTestInputs.V2().Length, reader.Length);
        });
        string final = Path.Combine(folder.Path, "target.jpg");
        await WindowsSplitOutputPublisher.PublishTargetAsync(final, false, WriteValid, Expected, CancellationToken.None);
        Assert.Equal(P9TargetTestInputs.V2(), await File.ReadAllBytesAsync(final)); Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Fact]
    public async Task CancellationDuringValidationClosesAllReadersAndRemovesOnlyOwnedStage()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(CancellationDuringValidationClosesAllReadersAndRemovesOnlyOwnedStage));
        string final = Path.Combine(folder.Path, "target.jpg"), sentinel = Path.Combine(folder.Path, "foreign.bin");
        await File.WriteAllBytesAsync(sentinel, [1, 2, 3]); using var cancellation = new CancellationTokenSource(); FileStream? view = null;
        using var hook = new ReaderHook((stage, reader) => { view = reader; cancellation.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WindowsSplitOutputPublisher.PublishTargetAsync(final, false, WriteValid, Expected, cancellation.Token));
        Assert.False(view!.CanRead); Assert.False(File.Exists(final)); Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(sentinel)); Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Fact]
    public async Task LateForeignArrivalCannotBeReplacedAfterValidation()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(LateForeignArrivalCannotBeReplacedAfterValidation));
        string final = Path.Combine(folder.Path, "target.jpg"); byte[] foreign = [81, 82, 83];
        using var hook = new ReaderHook((stage, reader) => File.WriteAllBytes(final, foreign));
        await Assert.ThrowsAsync<IOException>(() => WindowsSplitOutputPublisher.PublishTargetAsync(final, false, WriteValid, Expected, CancellationToken.None));
        Assert.Equal(foreign, File.ReadAllBytes(final)); Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Fact]
    public async Task ValidatedOverwriteKeepsRegisteredObjectAndCommitsExactNewBytes()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(ValidatedOverwriteKeepsRegisteredObjectAndCommitsExactNewBytes));
        string final = Path.Combine(folder.Path, "target.jpg"); byte[] original = [41, 42, 43];
        var first = await WindowsSplitOutputPublisher.PublishSingleAsync(final, false,
            async (stream, token) => await stream.WriteAsync(original, token), null, CancellationToken.None);
        bool observed = false; using var hook = new ReaderHook((stage, reader) => { Assert.Equal(original, File.ReadAllBytes(final)); observed = true; });
        var second = await WindowsSplitOutputPublisher.PublishTargetAsync(final, true, WriteValid, Expected, CancellationToken.None);
        Assert.True(observed); Assert.Equal(first.FileIdentity.VolumeSerialNumber, second.FileIdentity.VolumeSerialNumber);
        Assert.Equal(first.FileIdentity.FileIndex, second.FileIdentity.FileIndex); Assert.Equal(P9TargetTestInputs.V2(), File.ReadAllBytes(final)); Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Fact]
    public void MissingValidationExpectationsRejectBeforeOutputCreation()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(MissingValidationExpectationsRejectBeforeOutputCreation));
        Assert.Throws<ArgumentNullException>(() => { _ = WindowsSplitOutputPublisher.PublishTargetAsync(Path.Combine(folder.Path, "target.jpg"), false, WriteValid, null!, CancellationToken.None); });
        Assert.Empty(Directory.GetFiles(folder.Path));
    }

    [Fact]
    public async Task ClosedFreshReaderCannotBypassValidationOrPublish()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(ClosedFreshReaderCannotBypassValidationOrPublish));
        using var hook = new ReaderHook((stage, reader) => reader.Dispose()); string final = Path.Combine(folder.Path, "target.jpg");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => WindowsSplitOutputPublisher.PublishTargetAsync(final, false, WriteValid, Expected, CancellationToken.None));
        Assert.False(File.Exists(final)); Assert.Empty(Directory.GetFiles(folder.Path));
    }

    internal sealed class ReaderHook : IDisposable
    {
        private readonly Action<WindowsSplitOutputPublisher.TargetPublicationStage, FileStream>? _previous;
        internal ReaderHook(Action<WindowsSplitOutputPublisher.TargetPublicationStage, FileStream> hook)
        { _previous = NativeTargetValidator.ReaderOpenedForTests.Value; NativeTargetValidator.ReaderOpenedForTests.Value = hook; }
        public void Dispose() => NativeTargetValidator.ReaderOpenedForTests.Value = _previous;
    }
}

// ==================== Merged from Media/P9TargetValidatorTests.cs ====================

public sealed class P9TargetValidatorAbiTests
{
    [Fact]
    public void ReaderRequestAndResultMatchPairedNativeLayouts()
    {
        Assert.Equal(48, Marshal.SizeOf<NativeTargetReaderV1>());
        Assert.Equal(24, Marshal.OffsetOf<NativeTargetReaderV1>(nameof(NativeTargetReaderV1.ReadAt)).ToInt32());
        Assert.Equal(64, Marshal.SizeOf<NativeTargetValidationRequestV1>());
        Assert.Equal(32, Marshal.OffsetOf<NativeTargetValidationRequestV1>(nameof(NativeTargetValidationRequestV1.CoverTimestampUs)).ToInt32());
        Assert.Equal(56, Marshal.OffsetOf<NativeTargetValidationRequestV1>(nameof(NativeTargetValidationRequestV1.Reserved)).ToInt32());
        Assert.Equal(176, Marshal.SizeOf<NativeTargetValidationResultV1>());
        Assert.Equal(48, Marshal.OffsetOf<NativeTargetValidationResultV1>(nameof(NativeTargetValidationResultV1.ObservedByteLength)).ToInt32());
        Assert.Equal(136, Marshal.OffsetOf<NativeTargetValidationResultV1>(nameof(NativeTargetValidationResultV1.FailureByteOffset)).ToInt32());
        Assert.Equal(144, Marshal.OffsetOf<NativeTargetValidationResultV1>(nameof(NativeTargetValidationResultV1.ObservedSha256)).ToInt32());
    }

    [Fact]
    public unsafe void MissingReaderCannotReturnAConformancePass()
    {
        using var context = NativeContext.Create(); using var operation = context.AcquireOperationLease();
        var request = new NativeTargetValidationRequestV1 { StructSize = 64, Version = 1, TargetProfile = 2,
            TargetVersion = 1, MediaFormat = 0, MemberCount = 1, ExpectedVideoCodec = 2 };
        var result = new NativeTargetValidationResultV1 { StructSize = 176, Version = 1, StructuralStatus = 1, GenericMediaStatus = 1 };
        Assert.NotEqual(NativeResult.Ok, NativeMethods.TargetValidate(operation.Handle, &request, null, &result));
        Assert.NotEqual(1u, result.StructuralStatus); Assert.NotEqual(1u, result.GenericMediaStatus);
    }
}

public sealed class P9TargetValidatorTests
{
    [Theory]
    [InlineData("v2-known-zero.jpg", 0L)]
    [InlineData("v2-known-near-end.jpg", 599999L)]
    [InlineData("v2-unknown.jpg", null)]
    [InlineData("v2-stale-v1.jpg", 0L)]
    [InlineData("v2-independent-mov.jpg", 0L)]
    [InlineData("v2-independent-audio.jpg", 0L)]
    public void IndependentArtifactsProduceFreshFactsWithoutWriterReceipts(string name, long? cover)
    {
        using var stream = File.OpenRead(Path.Combine(P9TargetTestInputs.Root, name));
        uint format = name.Contains("mov", StringComparison.Ordinal) ? 1u : 0;
        var expected = new TargetValidationExpectations(2, format, 2, cover);
        var report = NativeTargetValidator.Observe(stream, expected, CancellationToken.None);
        NativeTargetValidator.RequirePass(report, expected);
        Assert.Equal((ulong)stream.Length, report.Observed.ObservedByteLength);
        string input = format == 1 ? "neutral.mov" : name.Contains("audio", StringComparison.Ordinal) ? "neutral-audio.mp4" : "neutral.mp4";
        Assert.Equal((ulong)new FileInfo(Path.Combine(P9TargetTestInputs.Root, input)).Length, report.Observed.VideoLength);
        Assert.Equal((ulong)stream.Length, report.Observed.VideoOffset + report.Observed.VideoLength);
        Assert.True(report.Observed.ImageWidth > 0); Assert.True(report.Observed.VideoWidth > 0);
        Assert.Equal(0u, report.Observed.PreservationStatus); Assert.Equal(0u, report.Observed.DeviceStatus);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(stream.Name))), report.Sha256);
    }

    [Theory]
    [InlineData("bad-length.jpg")] [InlineData("bad-namespace.jpg")]
    [InlineData("bad-cover.jpg")] [InlineData("bad-trailing.jpg")]
    [InlineData("bad-duplicate-packet.jpg")] [InlineData("bad-postscan-packet.jpg")]
    public async Task IndependentlyMutatedArtifactCannotPublishThroughLowerService(string name)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(IndependentlyMutatedArtifactCannotPublishThroughLowerService) + name);
        byte[] bytes = File.ReadAllBytes(Path.Combine(P9TargetTestInputs.Root, name)), sentinel = [41, 42, 43];
        string final = Path.Combine(folder.Path, "existing.jpg"); File.WriteAllBytes(final, sentinel);
        using var stream = File.OpenRead(Path.Combine(P9TargetTestInputs.Root, name));
        var expected = new TargetValidationExpectations(2, 0, 2, 0);
        var report = NativeTargetValidator.Observe(stream, expected, CancellationToken.None);
        Assert.False(report.CanPublish);
        await Assert.ThrowsAsync<TargetValidationException>(() => WindowsSplitOutputPublisher.PublishTargetAsync(final, true,
            async (output, token) => await output.WriteAsync(bytes, token), expected, CancellationToken.None));
        Assert.Equal(sentinel, File.ReadAllBytes(final)); Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Theory]
    [InlineData(1u, 0u, 2u, 0L)] [InlineData(2u, 1u, 2u, 0L)]
    [InlineData(2u, 0u, 3u, 0L)] [InlineData(2u, 0u, 2u, 100000L)]
    public async Task CorrectBytesCannotSatisfyWrongTargetFormatCodecOrTiming(uint target, uint format, uint codec, long cover)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(CorrectBytesCannotSatisfyWrongTargetFormatCodecOrTiming) + target + format + codec + cover);
        string final = Path.Combine(folder.Path, "target.jpg");
        await Assert.ThrowsAsync<TargetValidationException>(() => WindowsSplitOutputPublisher.PublishTargetAsync(final, false,
            async (output, token) => await output.WriteAsync(P9TargetTestInputs.V2(), token), new(target, format, codec, cover), CancellationToken.None));
        Assert.False(File.Exists(final)); Assert.Empty(Directory.GetFiles(folder.Path));
    }

    [Fact]
    public void OrdinaryEmptyUdtaIsPreservedAndValidatedWithoutMetadataDiscard()
    {
        string path = Path.Combine(P9TargetTestInputs.Root, "v2-audio-with-empty-udta.jpg");
        byte[] before = File.ReadAllBytes(path);
        using var reader = File.OpenRead(path);
        var report = NativeTargetValidator.Observe(reader, new(2, 0, 2, 0), CancellationToken.None);
        Assert.Equal(NativeResult.Ok, report.InvocationResult);
        Assert.True(report.CanPublish, $"ordinary metadata rejected: category={report.Observed.FailureCategory}, stage={report.Observed.FailureStage}, rule={report.Observed.RuleId}, offset={report.Observed.FailureByteOffset}");
        Assert.Equal(1u, report.Observed.StructuralStatus); Assert.Equal(0u, report.Observed.FailureCategory);
        Assert.True(report.CanPublish); Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task ManagedReadCallbackExceptionIsContainedAndCannotPublish()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(ManagedReadCallbackExceptionIsContainedAndCannotPublish));
        string final = Path.Combine(folder.Path, "target.jpg"); byte[] original = [31, 32]; File.WriteAllBytes(final, original);
        var previous = NativeTargetValidator.ReadCallbackForTests.Value;
        try
        {
            NativeTargetValidator.ReadCallbackForTests.Value = () => throw new InvalidOperationException("Injected callback exception; state-machine evidence only.");
            var failure = await Assert.ThrowsAsync<IOException>(() => WindowsSplitOutputPublisher.PublishTargetAsync(final, true,
                async (output, token) => await output.WriteAsync(P9TargetTestInputs.V2(), token), new(2, 0, 2, 0), CancellationToken.None));
            Assert.IsType<InvalidOperationException>(failure.InnerException);
            Assert.Equal(original, File.ReadAllBytes(final)); Assert.Single(Directory.GetFiles(folder.Path));
        }
        finally { NativeTargetValidator.ReadCallbackForTests.Value = previous; }
    }

    [Fact]
    public async Task KnownPreparedDimensionCannotBeIgnoredByMandatoryGate()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(KnownPreparedDimensionCannotBeIgnoredByMandatoryGate));
        string final = Path.Combine(folder.Path, "target.jpg");
        var expected = new TargetValidationExpectations(2, 0, 2, 0) { ImageWidth = uint.MaxValue };
        await Assert.ThrowsAsync<TargetValidationException>(() => WindowsSplitOutputPublisher.PublishTargetAsync(final, false,
            async (output, token) => await output.WriteAsync(P9TargetTestInputs.V2(), token), expected, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(folder.Path));
    }
}
