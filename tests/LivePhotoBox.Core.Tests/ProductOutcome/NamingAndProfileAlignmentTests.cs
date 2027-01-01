using LivePhotoBox.Media.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.ProductOutcome;

public sealed class NamingAndProfileAlignmentTests
{
    [Theory]
    [InlineData(OutputMediaFormat.JpegMp4)]
    [InlineData(OutputMediaFormat.JpegMov)]
    [InlineData(OutputMediaFormat.HeicMp4)]
    [InlineData(OutputMediaFormat.HeicMov)]
    [InlineData(OutputMediaFormat.HeicMp4Hevc)]
    public void MotionPhotoFusion_IsUnsupportedAcrossAllOutputFormats(OutputMediaFormat format)
    {
        Assert.False(OutputProfile.IsSupported(TargetProtocol.MotionPhotoFusion, format));
    }

    [Fact]
    public void GetSupportedProfiles_DoesNotIncludeMotionPhotoFusion()
    {
        var profiles = OutputProfile.GetSupportedProfiles();
        Assert.DoesNotContain(profiles, static p => p.TargetProtocol == TargetProtocol.MotionPhotoFusion);
        Assert.False(ProtocolFormatMatrix.IsAvailable(0, ProtocolFormatMatrix.FormatJpgMp4));
        Assert.False(ProtocolFormatMatrix.IsAvailable(0, ProtocolFormatMatrix.FormatJpgMov));
    }

    [Fact]
    public void GoogleMotionPhotoV2_HeicMov_IsDisabledAndThrowsOnCreate()
    {
        Assert.False(OutputProfile.IsSupported(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.HeicMov));
        Assert.False(ProtocolFormatMatrix.IsAvailable(2, ProtocolFormatMatrix.FormatHeicMov));
        Assert.Throws<ArgumentException>(() =>
            OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.HeicMov));
        Assert.DoesNotContain(
            OutputProfile.GetSupportedProfiles(),
            static p => p.TargetProtocol == TargetProtocol.GoogleMotionPhotoV2 &&
                        p.Format == OutputMediaFormat.HeicMov);
    }

    [Fact]
    public void OutputProfile_RequireAacAudio_MatchesMp4ContainerTargets()
    {
        var profiles = OutputProfile.GetSupportedProfiles();
        Assert.NotEmpty(profiles);
        foreach (var profile in profiles)
        {
            Assert.Equal(
                profile.MediaRequirement.VideoContainer == VideoContainer.Mp4,
                profile.MediaRequirement.RequireAacAudio);
        }
    }

    [Theory]
    [InlineData(5, ProtocolFormatMatrix.FormatHeicMp4)]
    [InlineData(6, ProtocolFormatMatrix.FormatHeicMp4)]
    [InlineData(6, ProtocolFormatMatrix.FormatHeicMp4H265)]
    [InlineData(7, ProtocolFormatMatrix.FormatHeicMov)]
    public void CreateOutputFileName_UsesHeicForSupportedHeicProfilesEvenWithJpgSource(int protocolIndex, int formatIndex)
    {
        string result = LivePhotoMergeService.CreateOutputFileName(
            "photo",
            protocolIndex,
            sourceImagePath: @"C:\input\photo.jpg",
            outputFormatIndex: formatIndex);

        Assert.Equal("photo.heic", result);
    }

    [Theory]
    [InlineData(1, ProtocolFormatMatrix.FormatJpgMp4)]
    [InlineData(1, ProtocolFormatMatrix.FormatJpgMov)]
    [InlineData(2, ProtocolFormatMatrix.FormatJpgMp4)]
    [InlineData(2, ProtocolFormatMatrix.FormatJpgMov)]
    [InlineData(2, ProtocolFormatMatrix.FormatHeicMp4)]
    [InlineData(2, ProtocolFormatMatrix.FormatHeicMov)]
    [InlineData(2, ProtocolFormatMatrix.FormatHeicMp4H265)]
    [InlineData(3, ProtocolFormatMatrix.FormatJpgMp4)]
    [InlineData(4, ProtocolFormatMatrix.FormatJpgMp4)]
    [InlineData(5, ProtocolFormatMatrix.FormatJpgMp4)]
    [InlineData(5, ProtocolFormatMatrix.FormatHeicMov)]
    [InlineData(6, ProtocolFormatMatrix.FormatJpgMp4)]
    [InlineData(6, ProtocolFormatMatrix.FormatHeicMov)]
    [InlineData(7, ProtocolFormatMatrix.FormatJpgMov)]
    [InlineData(7, ProtocolFormatMatrix.FormatHeicMp4)]
    [InlineData(8, ProtocolFormatMatrix.FormatJpgMp4)]
    [InlineData(8, ProtocolFormatMatrix.FormatHeicMp4)]
    [InlineData(0, ProtocolFormatMatrix.FormatHeicMp4)]
    [InlineData(-1, ProtocolFormatMatrix.FormatHeicMov)]
    [InlineData(99, ProtocolFormatMatrix.FormatHeicMov)]
    [InlineData(2, -1)]
    [InlineData(2, 99)]
    public void CreateOutputFileName_UsesJpgForJpegOrUnsupportedCombos(int protocolIndex, int formatIndex)
    {
        string result = LivePhotoMergeService.CreateOutputFileName(
            "photo",
            protocolIndex,
            sourceImagePath: @"C:\input\photo.heic",
            outputFormatIndex: formatIndex);

        Assert.Equal("photo.jpg", result);
    }

    [Fact]
    public void CreateOutputFileName_CustomTemplateExifTokensReadRealSourceLastWriteTime()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "lpb-naming-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourcePath = Path.Combine(tempDir, "source.jpg");
            File.WriteAllBytes(sourcePath, []);
            var expectedTime = new DateTime(2020, 5, 17, 9, 8, 7, DateTimeKind.Local);
            File.SetLastWriteTime(sourcePath, expectedTime);

            string result = LivePhotoMergeService.CreateOutputFileName(
                "sample",
                5,
                sourceImagePath: sourcePath,
                outputFormatIndex: ProtocolFormatMatrix.FormatHeicMp4,
                namingRuleIndex: 2,
                customPattern: "{name}_{exif_date}_{exif_time}");

            Assert.Equal("sample_20200517_090807.heic", result);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
