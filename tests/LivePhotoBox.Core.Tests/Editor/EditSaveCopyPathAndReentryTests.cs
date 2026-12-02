using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

public sealed class EditSaveCopyPathAndReentryTests
{
    [Fact]
    public void FindAvailableFilePath_DoesNotCreatePlaceholderFile_AndAvoidsCollisionsIncludingCompanion()
    {
        using var ws = new TestFixtureWorkspace();
        string dir = ws.RootDirectory;

        string first = PathHelper.FindAvailableFilePath(dir, "sample_edited.jpg", companionExtension: ".mov");
        Assert.Equal(Path.Combine(dir, "sample_edited.jpg"), first);
        Assert.False(File.Exists(first));

        // Simulate an existing image copy, and an existing companion video for suffix (2)
        File.WriteAllBytes(first, [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dir, "sample_edited (2).mov"), [4, 5, 6]);

        string next = PathHelper.FindAvailableFilePath(dir, "sample_edited.jpg", companionExtension: ".mov");
        Assert.Equal(Path.Combine(dir, "sample_edited (3).jpg"), next);
        Assert.False(File.Exists(next));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_WithFindAvailableFilePath_TwiceConsecutively_ProducesDistinctCopies()
    {
        using var ws = new TestFixtureWorkspace();
        string sourceSample = TestSampleResolver.ResolveSample("oppo.jpg");
        string localSource = Path.Combine(ws.RootDirectory, "photo.jpg");
        File.Copy(sourceSample, localSource, overwrite: true);

        var facts = await new SourceInspector().InspectAsync(localSource, null, CancellationToken.None);
        var doc = EditDocumentMapper.FromInspectedFacts(
            localSource,
            null,
            LivePhotoType.SingleFileJpeg,
            EditPairState.NotApplicable,
            facts);

        var draft = EditDraftState.CreateInitial(doc).WithRotationDelta(90);

        string out1 = PathHelper.FindAvailableFilePath(ws.RootDirectory, "photo_edited.jpg");
        Assert.False(File.Exists(out1));

        var res1 = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = out1,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(res1.OutputImagePath));
        Assert.Equal(out1, res1.OutputImagePath);

        string out2 = PathHelper.FindAvailableFilePath(ws.RootDirectory, "photo_edited.jpg");
        Assert.NotEqual(out1, out2);
        Assert.Equal(Path.Combine(ws.RootDirectory, "photo_edited (2).jpg"), out2);
        Assert.False(File.Exists(out2));

        var res2 = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = out2,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(res2.OutputImagePath));
        Assert.Equal(out2, res2.OutputImagePath);
        Assert.True(File.Exists(localSource));
    }
}
