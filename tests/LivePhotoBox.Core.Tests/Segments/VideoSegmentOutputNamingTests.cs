using System;
using System.IO;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Segments;

public sealed class VideoSegmentOutputNamingTests
{
    [Fact]
    public void FormatSegmentBaseName_UsesTwoDigitIndexAndPreservesUnicodeName()
    {
        Assert.Equal("测试 视频_片段01", VideoSegmentOutputNaming.FormatSegmentBaseName(@"D:\videos\测试 视频.mp4", 0));
        Assert.Equal("clip_片段10", VideoSegmentOutputNaming.FormatSegmentBaseName(@"C:\videos\clip.mov", 9));
    }

    [Fact]
    public void AllocateSegmentDirectory_AvoidsExistingDirectoryAndFile()
    {
        string root = Path.Combine(Path.GetTempPath(), "lpb_seg_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Assert.Equal(Path.Combine(root, "clip_片段01"),
                VideoSegmentOutputNaming.AllocateSegmentDirectory(root, "clip_片段01"));

            Directory.CreateDirectory(Path.Combine(root, "clip_片段01"));
            Assert.Equal(Path.Combine(root, "clip_片段01_2"),
                VideoSegmentOutputNaming.AllocateSegmentDirectory(root, "clip_片段01"));

            File.WriteAllText(Path.Combine(root, "clip_片段01_2"), "blocker");
            Assert.Equal(Path.Combine(root, "clip_片段01_3"),
                VideoSegmentOutputNaming.AllocateSegmentDirectory(root, "clip_片段01"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void BuildSegmentFilePaths_UsesFolderNameForBothFiles()
    {
        string dir = Path.Combine("C:\\out", "clip_片段01_2");
        var (image, video) = VideoSegmentOutputNaming.BuildSegmentFilePaths(dir);
        Assert.Equal(Path.Combine(dir, "clip_片段01_2.jpg"), image);
        Assert.Equal(Path.Combine(dir, "clip_片段01_2.MOV"), video);
    }

    [Theory]
    [InlineData(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov, ".jpg", ".MOV")]
    [InlineData(TargetProtocol.AppleLivePhoto, OutputMediaFormat.HeicMov, ".heic", ".MOV")]
    [InlineData(TargetProtocol.GoogleMicroVideoV1, OutputMediaFormat.JpegMp4, ".jpg", null)]
    [InlineData(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4, ".jpg", null)]
    [InlineData(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.HeicMov, ".heic", null)]
    [InlineData(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4, ".jpg", null)]
    [InlineData(TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4, ".jpg", null)]
    [InlineData(TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4, ".jpg", ".MP4")]
    [InlineData(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.JpegMp4, ".jpg", null)]
    [InlineData(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4, ".jpg", null)]
    [InlineData(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.HeicMp4, ".heic", null)]
    [InlineData(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.HeicMp4Hevc, ".heic", null)]
    public void BuildSegmentFilePaths_UsesProfileExtensionsAndDualFileShape(
        TargetProtocol target,
        OutputMediaFormat format,
        string expectedImageExtension,
        string? expectedVideoExtension)
    {
        string dir = Path.Combine("C:\\out", "clip_片段01_2");
        var profile = OutputProfile.Create(target, format);

        var (image, video) = VideoSegmentOutputNaming.BuildSegmentFilePaths(dir, profile);

        Assert.Equal(Path.Combine(dir, "clip_片段01_2" + expectedImageExtension), image);
        if (expectedVideoExtension is null)
            Assert.Null(video);
        else
            Assert.Equal(Path.Combine(dir, "clip_片段01_2" + expectedVideoExtension), video);
    }

    [Fact]
    public void BuildSegmentFilePaths_RejectsNullProfile()
    {
        Assert.Throws<ArgumentNullException>(() =>
            VideoSegmentOutputNaming.BuildSegmentFilePaths(Path.Combine("C:\\out", "clip_片段01"), null!));
    }

    [Fact]
    public void FormatSegmentBaseName_RejectsBlankPathNegativeIndexAndEmptyName()
    {
        Assert.Throws<ArgumentException>(() => VideoSegmentOutputNaming.FormatSegmentBaseName("  ", 0));
        Assert.Throws<ArgumentException>(() => VideoSegmentOutputNaming.FormatSegmentBaseName(@"C:\videos\clip.mp4", -1));
        Assert.Throws<ArgumentException>(() => VideoSegmentOutputNaming.FormatSegmentBaseName(@"C:\videos\.mp4", 0));
    }

    [Fact]
    public void AllocateSegmentDirectory_RejectsBlankArguments()
    {
        Assert.Throws<ArgumentNullException>(() => VideoSegmentOutputNaming.AllocateSegmentDirectory(null!, "clip_片段01"));
        Assert.Throws<ArgumentException>(() => VideoSegmentOutputNaming.AllocateSegmentDirectory("  ", "clip_片段01"));
        Assert.Throws<ArgumentNullException>(() => VideoSegmentOutputNaming.AllocateSegmentDirectory("C:\\out", null!));
        Assert.Throws<ArgumentException>(() => VideoSegmentOutputNaming.AllocateSegmentDirectory("C:\\out", "  "));
    }

    [Fact]
    public void AllocateSegmentDirectory_DoesNotCreateDirectory()
    {
        string root = Path.Combine(Path.GetTempPath(), "lpb_seg_" + Guid.NewGuid().ToString("N"));
        string candidate = VideoSegmentOutputNaming.AllocateSegmentDirectory(root, "clip_片段01");
        Assert.Equal(Path.Combine(root, "clip_片段01"), candidate);
        Assert.False(Directory.Exists(candidate));
    }
}
