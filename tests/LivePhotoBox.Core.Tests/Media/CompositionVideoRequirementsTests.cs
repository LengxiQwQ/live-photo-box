using System.Security.Cryptography;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

public sealed class CompositionVideoRequirementsTests
{
    [Theory]
    [InlineData(VideoCodec.H264, false)]
    [InlineData(VideoCodec.Hevc, true)]
    public async Task ExplicitCompanionMeetsTargetCodecWithOnePreparation(VideoCodec codec, bool allIntra)
    {
        using var inputs = new TestFixtureWorkspace();
        using var workspace = new MediaWorkspace();
        string image = inputs.AllocateFilePath("input", ".jpg");
        string video = inputs.AllocateFilePath("input", ".mp4");
        await File.WriteAllBytesAsync(image, P9TargetTestInputs.Image);
        await File.WriteAllBytesAsync(video, P9TargetTestInputs.Video);
        string beforeImage = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(image)));
        string beforeVideo = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(video)));
        var requirement = new MediaFormatRequirement
        {
            ImageContainer = ImageContainer.Jpeg,
            VideoContainer = allIntra ? VideoContainer.Mov : VideoContainer.Mp4,
            VideoCodec = codec,
            RequireAllIntra = allIntra
        };
        var bundle = await new NeutralMediaService().CreateCompositionBundleAsync(
            image, video, workspace, requirement, PreservationPolicy.BestEffort, default);
        var facts = await NativeMediaService.ProbeVideoAsync(bundle.MotionVideo!.Path);
        Assert.Equal(codec, facts.Codec);
        Assert.Equal(requirement.VideoContainer, facts.Container);
        Assert.Single(bundle.PreparationExecution!.Videos);
        Assert.Equal(beforeImage, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(image))));
        Assert.Equal(beforeVideo, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(video))));
    }
}
