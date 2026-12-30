using System.IO;
using System.Linq;
using System.Reflection;
using System;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

// ==================== Merged from Editor/EditDocumentTests.cs ====================

[Trait("Category", "EditDocument")]
public sealed class EditDocumentTests
{
    [Fact]
    public void StillPhoto_CanBeExpressedCorrectly()
    {
        var doc = EditDocument.FromPhoto(
            primaryPath: @"C:\Photos\IMG_1234.JPG",
            width: 4032,
            height: 3024,
            container: ImageContainer.Jpeg,
            metadata: new EditMetadataFacts
            {
                CameraModel = "Sony A7M4",
                LensModel = "FE 24-70mm F2.8 GM II",
                ShootingParams = "1/160s f/2.8 ISO 100",
                PlaceName = "Shanghai",
                DateTaken = new DateTime(2025, 5, 20, 14, 30, 0, DateTimeKind.Utc)
            });

        Assert.Equal(@"C:\Photos\IMG_1234.JPG", doc.PrimaryPath);
        Assert.Null(doc.MotionPath);
        Assert.Null(doc.PairedVideoPath);
        Assert.Equal(EditMediaKind.Photo, doc.MediaKind);
        Assert.Equal(LivePhotoType.None, doc.LivePhotoType);
        Assert.False(doc.IsLivePhoto);
        Assert.Equal(LivePhotoProtocolType.Unknown, doc.Protocol);
        Assert.Equal(SourceProtocol.NonLive, doc.SourceProtocol);
        Assert.Equal(EditPairState.NotApplicable, doc.PairState);
        Assert.True(doc.IsPairComplete);
        Assert.Equal(4032u, doc.Width);
        Assert.Equal(3024u, doc.Height);
        Assert.Equal(ImageContainer.Jpeg, doc.ImageContainer);
        Assert.False(doc.HasEmbeddedMotionVideo);
        Assert.Equal(0, doc.MotionVideoByteOffset);
        Assert.Equal(0, doc.MotionVideoByteLength);
        Assert.Equal("Sony A7M4", doc.Metadata.CameraModel);
        Assert.Equal("Shanghai", doc.Metadata.PlaceName);
    }

    [Fact]
    public void StandaloneVideo_CanBeExpressedCorrectly()
    {
        var doc = EditDocument.FromVideo(
            primaryPath: @"C:\Videos\clip.mp4",
            width: 1920,
            height: 1080,
            durationSeconds: 12.5,
            frameRate: 60.0,
            container: VideoContainer.Mp4,
            codec: VideoCodec.H264,
            hasAudio: true);

        Assert.Equal(@"C:\Videos\clip.mp4", doc.PrimaryPath);
        Assert.Null(doc.MotionPath);
        Assert.Equal(EditMediaKind.Video, doc.MediaKind);
        Assert.Equal(LivePhotoType.None, doc.LivePhotoType);
        Assert.False(doc.IsLivePhoto);
        Assert.Equal(LivePhotoProtocolType.Unknown, doc.Protocol);
        Assert.Equal(SourceProtocol.NonLive, doc.SourceProtocol);
        Assert.Equal(EditPairState.NotApplicable, doc.PairState);
        Assert.True(doc.IsPairComplete);
        Assert.Equal(1920u, doc.Width);
        Assert.Equal(1080u, doc.Height);
        Assert.Equal(1920u, doc.VideoWidth);
        Assert.Equal(1080u, doc.VideoHeight);
        Assert.Equal(12.5, doc.DurationSeconds);
        Assert.Equal(60.0, doc.FrameRate);
        Assert.Equal(VideoContainer.Mp4, doc.VideoContainer);
        Assert.Equal(VideoCodec.H264, doc.VideoCodec);
        Assert.True(doc.HasAudio);
    }

    [Fact]
    public void DualFileLivePhoto_CanBeExpressedCorrectly()
    {
        var doc = EditDocument.FromLivePhoto(
            primaryPath: @"C:\LivePhotos\IMG_0001.HEIC",
            motionPath: @"C:\LivePhotos\IMG_0001.MOV",
            livePhotoType: LivePhotoType.DualFile,
            protocol: LivePhotoProtocolType.Apple,
            sourceProtocol: SourceProtocol.AppleLivePhoto,
            pairState: EditPairState.Complete,
            width: 4032,
            height: 3024,
            durationSeconds: 2.98,
            frameRate: 30.0,
            imageContainer: ImageContainer.Heic,
            videoContainer: VideoContainer.Mov,
            videoCodec: VideoCodec.Hevc,
            hasAudio: true,
            originalKeyPhoto: new EditKeyPhotoInfo
            {
                FrameIndex = 42,
                TimestampSeconds = 1.4,
                TimestampUs = 1400000,
                IsOriginal = true
            });

        Assert.Equal(@"C:\LivePhotos\IMG_0001.HEIC", doc.PrimaryPath);
        Assert.Equal(@"C:\LivePhotos\IMG_0001.MOV", doc.MotionPath);
        Assert.Equal(@"C:\LivePhotos\IMG_0001.MOV", doc.PairedVideoPath);
        Assert.Equal(EditMediaKind.LivePhoto, doc.MediaKind);
        Assert.Equal(LivePhotoType.DualFile, doc.LivePhotoType);
        Assert.True(doc.IsLivePhoto);
        Assert.Equal(LivePhotoProtocolType.Apple, doc.Protocol);
        Assert.Equal(SourceProtocol.AppleLivePhoto, doc.SourceProtocol);
        Assert.Equal(EditPairState.Complete, doc.PairState);
        Assert.True(doc.IsPairComplete);
        Assert.Equal(4032u, doc.Width);
        Assert.Equal(3024u, doc.Height);
        Assert.Equal(2.98, doc.DurationSeconds);
        Assert.Equal(30.0, doc.FrameRate);
        Assert.Equal(ImageContainer.Heic, doc.ImageContainer);
        Assert.Equal(VideoContainer.Mov, doc.VideoContainer);
        Assert.Equal(VideoCodec.Hevc, doc.VideoCodec);
        Assert.NotNull(doc.OriginalKeyPhoto);
        Assert.Equal(42, doc.OriginalKeyPhoto.FrameIndex);
        Assert.Equal(1400000, doc.OriginalKeyPhoto.TimestampUs);
        Assert.True(doc.OriginalKeyPhoto.IsOriginal);
        Assert.Equal(doc.OriginalKeyPhoto, doc.CurrentKeyPhoto);
    }

    [Fact]
    public void SingleFileMotionPhoto_CanExpressMotionRange()
    {
        var doc = EditDocument.FromLivePhoto(
            primaryPath: @"C:\LivePhotos\MVIMG_20250101.jpg",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileJpeg,
            protocol: LivePhotoProtocolType.GoogleV2,
            sourceProtocol: SourceProtocol.GoogleMotionPhotoV2,
            pairState: EditPairState.NotApplicable,
            width: 4000,
            height: 3000,
            durationSeconds: 1.5,
            frameRate: 30.0,
            motionVideoByteOffset: 2048500,
            motionVideoByteLength: 1048576,
            imageContainer: ImageContainer.Jpeg,
            videoContainer: VideoContainer.Mp4,
            videoCodec: VideoCodec.H264);

        Assert.Equal(EditMediaKind.LivePhoto, doc.MediaKind);
        Assert.Equal(LivePhotoType.SingleFileJpeg, doc.LivePhotoType);
        Assert.True(doc.IsLivePhoto);
        Assert.Null(doc.MotionPath);
        Assert.True(doc.HasEmbeddedMotionVideo);
        Assert.Equal(2048500, doc.MotionVideoByteOffset);
        Assert.Equal(1048576, doc.MotionVideoByteLength);
        Assert.Equal(1048576, doc.AppendedVideoLength);
        Assert.Equal(EditPairState.NotApplicable, doc.PairState);
        Assert.True(doc.IsPairComplete);
    }

    [Fact]
    public void DualFileLivePhoto_MissingVideo_ExpressesIncompleteState()
    {
        var doc = EditDocument.FromLivePhoto(
            primaryPath: @"C:\LivePhotos\IMG_0002.HEIC",
            motionPath: null,
            livePhotoType: LivePhotoType.DualFile,
            protocol: LivePhotoProtocolType.Apple,
            sourceProtocol: SourceProtocol.AppleLivePhoto,
            pairState: EditPairState.MissingVideo,
            width: 4032,
            height: 3024);

        Assert.Equal(EditMediaKind.LivePhoto, doc.MediaKind);
        Assert.Equal(LivePhotoType.DualFile, doc.LivePhotoType);
        Assert.True(doc.IsLivePhoto);
        Assert.Null(doc.MotionPath);
        Assert.Equal(EditPairState.MissingVideo, doc.PairState);
        Assert.False(doc.IsPairComplete);
    }

    [Fact]
    public void ProtocolAndMediaTypes_AreStronglyTyped()
    {
        // Assert all protocol and media types on EditDocument are strongly typed enums
        var propProtocol = typeof(EditDocument).GetProperty(nameof(EditDocument.Protocol))!;
        Assert.Equal(typeof(LivePhotoProtocolType), propProtocol.PropertyType);
        Assert.True(propProtocol.PropertyType.IsEnum);

        var propSourceProtocol = typeof(EditDocument).GetProperty(nameof(EditDocument.SourceProtocol))!;
        Assert.Equal(typeof(SourceProtocol), propSourceProtocol.PropertyType);
        Assert.True(propSourceProtocol.PropertyType.IsEnum);

        var propLivePhotoType = typeof(EditDocument).GetProperty(nameof(EditDocument.LivePhotoType))!;
        Assert.Equal(typeof(LivePhotoType), propLivePhotoType.PropertyType);
        Assert.True(propLivePhotoType.PropertyType.IsEnum);

        var propMediaKind = typeof(EditDocument).GetProperty(nameof(EditDocument.MediaKind))!;
        Assert.Equal(typeof(EditMediaKind), propMediaKind.PropertyType);
        Assert.True(propMediaKind.PropertyType.IsEnum);

        var propPairState = typeof(EditDocument).GetProperty(nameof(EditDocument.PairState))!;
        Assert.Equal(typeof(EditPairState), propPairState.PropertyType);
        Assert.True(propPairState.PropertyType.IsEnum);

        var propImgContainer = typeof(EditDocument).GetProperty(nameof(EditDocument.ImageContainer))!;
        Assert.Equal(typeof(ImageContainer), propImgContainer.PropertyType);
        Assert.True(propImgContainer.PropertyType.IsEnum);

        var propVidContainer = typeof(EditDocument).GetProperty(nameof(EditDocument.VideoContainer))!;
        Assert.Equal(typeof(VideoContainer), propVidContainer.PropertyType);
        Assert.True(propVidContainer.PropertyType.IsEnum);

        var propVidCodec = typeof(EditDocument).GetProperty(nameof(EditDocument.VideoCodec))!;
        Assert.Equal(typeof(VideoCodec), propVidCodec.PropertyType);
        Assert.True(propVidCodec.PropertyType.IsEnum);
    }

    [Fact]
    public void Document_HasNoWinUIPresentationDependencies()
    {
        // Verify EditDocument is compiled in LivePhotoBox.Core (a UI-free assembly)
        var asm = typeof(EditDocument).Assembly;
        Assert.Equal("LivePhotoBox.Core", asm.GetName().Name);

        // Verify no property on EditDocument references UI types
        foreach (var prop in typeof(EditDocument).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var typeName = prop.PropertyType.FullName ?? string.Empty;
            Assert.DoesNotContain("Microsoft.UI", typeName);
            Assert.DoesNotContain("Windows.UI", typeName);
            Assert.DoesNotContain("ImageSource", typeName);
            Assert.DoesNotContain("BitmapImage", typeName);
            Assert.DoesNotContain("FrameworkElement", typeName);
            Assert.DoesNotContain("Control", typeName);
        }
    }

    [Fact]
    public void ClearAndReplace_DoesNotLeakOldDocumentState()
    {
        // Session container / reference simulation
        EditDocument? currentDoc = null;
        EditSessionState sessionState = EditSessionState.Closed;

        // Step 1: Loading doc1
        sessionState = EditSessionState.Loading;
        var doc1 = EditDocument.FromLivePhoto(
            primaryPath: @"C:\Media\Doc1.jpg",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileJpeg,
            protocol: LivePhotoProtocolType.GoogleV2,
            sourceProtocol: SourceProtocol.GoogleMotionPhotoV2,
            width: 4000,
            height: 3000,
            originalKeyPhoto: new EditKeyPhotoInfo { FrameIndex = 15, TimestampSeconds = 0.5 });
        currentDoc = doc1;
        sessionState = EditSessionState.Ready;

        Assert.NotNull(currentDoc);
        Assert.Equal(EditSessionState.Ready, sessionState);
        Assert.Equal(@"C:\Media\Doc1.jpg", currentDoc.PrimaryPath);
        Assert.Equal(15, currentDoc.CurrentKeyPhoto?.FrameIndex);
        Assert.True(currentDoc.IsLivePhoto);

        // Step 2: Replace with doc2 (pure video, completely different facts)
        sessionState = EditSessionState.Loading;
        var doc2 = EditDocument.FromVideo(
            primaryPath: @"C:\Media\Doc2.mp4",
            width: 1920,
            height: 1080,
            durationSeconds: 10.0,
            frameRate: 30.0);
        currentDoc = doc2;
        sessionState = EditSessionState.Ready;

        Assert.NotNull(currentDoc);
        Assert.Equal(@"C:\Media\Doc2.mp4", currentDoc.PrimaryPath);
        Assert.False(currentDoc.IsLivePhoto);
        Assert.Equal(EditMediaKind.Video, currentDoc.MediaKind);
        Assert.Null(currentDoc.CurrentKeyPhoto);
        Assert.Null(currentDoc.OriginalKeyPhoto);
        Assert.Equal(LivePhotoProtocolType.Unknown, currentDoc.Protocol);

        // Step 3: Clear document
        currentDoc = null;
        sessionState = EditSessionState.Closed;

        Assert.Null(currentDoc);
        Assert.Equal(EditSessionState.Closed, sessionState);
    }

    [Fact]
    public void FromInspectedFacts_MapsSourceMediaFactsAccurately()
    {
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.AppleLivePhoto,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Container = ImageContainer.Jpeg,
                Width = 4032,
                Height = 3024,
                ByteOffset = 0,
                ByteLength = 3_000_000
            },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Container = VideoContainer.Mov,
                Codec = VideoCodec.H264,
                Width = 1920,
                Height = 1080,
                DurationSeconds = 3.0,
                Fps = 30.0,
                HasAudio = true,
                RotationDegrees = 90,
                ByteOffset = 0,
                ByteLength = 4_500_000,
                SourceIndex = 1
            },
            Timing = new TimingFacts
            {
                CoverFrameIndex = 45,
                CoverTimestampUs = 1_500_000,
                TotalFrames = 90
            }
        };

        var doc = EditDocumentMapper.FromInspectedFacts(
            primaryPath: @"C:\Test\IMG_100.JPG",
            motionPath: @"C:\Test\IMG_100.MOV",
            livePhotoType: LivePhotoType.DualFile,
            pairState: EditPairState.Complete,
            facts: facts);

        Assert.Equal(@"C:\Test\IMG_100.JPG", doc.PrimaryPath);
        Assert.Equal(@"C:\Test\IMG_100.MOV", doc.MotionPath);
        Assert.Equal(EditMediaKind.LivePhoto, doc.MediaKind);
        Assert.Equal(LivePhotoType.DualFile, doc.LivePhotoType);
        Assert.Equal(LivePhotoProtocolType.Apple, doc.Protocol);
        Assert.Equal(SourceProtocol.AppleLivePhoto, doc.SourceProtocol);
        Assert.Equal(4032u, doc.Width);
        Assert.Equal(3024u, doc.Height);
        Assert.Equal(3.0, doc.DurationSeconds);
        Assert.Equal(30.0, doc.FrameRate);
        Assert.Equal(ImageContainer.Jpeg, doc.ImageContainer);
        Assert.Equal(VideoContainer.Mov, doc.VideoContainer);
        Assert.Equal(VideoCodec.H264, doc.VideoCodec);
        Assert.True(doc.HasAudio);
        Assert.Equal(90, doc.RotationDegrees);
        Assert.NotNull(doc.OriginalKeyPhoto);
        Assert.Equal(45, doc.OriginalKeyPhoto.FrameIndex);
        Assert.Equal(1_500_000, doc.OriginalKeyPhoto.TimestampUs);
        Assert.Equal(1.5, doc.OriginalKeyPhoto.TimestampSeconds);
    }

    [Fact]
    public void RecordEvolutionWithExpression_IsImmutable()
    {
        var original = EditDocument.FromLivePhoto(
            primaryPath: @"C:\Photos\Test.jpg",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileJpeg,
            protocol: LivePhotoProtocolType.GoogleV2,
            originalKeyPhoto: new EditKeyPhotoInfo { FrameIndex = 10, TimestampSeconds = 0.33, IsOriginal = true });

        var newKeyPhoto = new EditKeyPhotoInfo { FrameIndex = 25, TimestampSeconds = 0.83, IsOriginal = false };
        var modified = original with { CurrentKeyPhoto = newKeyPhoto };

        // Original document remains completely unchanged
        Assert.Equal(10, original.CurrentKeyPhoto?.FrameIndex);
        Assert.True(original.CurrentKeyPhoto?.IsOriginal);

        // Modified document has the new key photo, but preserves all other facts
        Assert.Equal(25, modified.CurrentKeyPhoto?.FrameIndex);
        Assert.False(modified.CurrentKeyPhoto?.IsOriginal);
        Assert.Equal(10, modified.OriginalKeyPhoto?.FrameIndex);
        Assert.Equal(original.PrimaryPath, modified.PrimaryPath);
        Assert.Equal(original.Protocol, modified.Protocol);
    }

    [Fact]
    public void FromInspectedFacts_PreservesDistinctImageAndVideoDimensions()
    {
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.AppleLivePhoto,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Width = 4032,
                Height = 3024
            },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Width = 1920,
                Height = 1080,
                DurationSeconds = 3.0,
                Fps = 30.0
            }
        };

        var doc = EditDocumentMapper.FromInspectedFacts(
            primaryPath: @"C:\Test\IMG_100.JPG",
            motionPath: @"C:\Test\IMG_100.MOV",
            livePhotoType: LivePhotoType.DualFile,
            pairState: EditPairState.Complete,
            facts: facts);

        Assert.Equal(4032u, doc.Width);
        Assert.Equal(3024u, doc.Height);
        Assert.Equal(1920u, doc.VideoWidth);
        Assert.Equal(1080u, doc.VideoHeight);
    }

    [Fact]
    public void PairState_MissingVideo_ReportsIncomplete()
    {
        var doc = EditDocument.FromLivePhoto(
            primaryPath: @"C:\Test\IMG_100.HEIC",
            motionPath: null,
            livePhotoType: LivePhotoType.DualFile,
            protocol: LivePhotoProtocolType.Apple,
            pairState: EditPairState.MissingVideo);

        Assert.Equal(EditPairState.MissingVideo, doc.PairState);
        Assert.False(doc.IsPairComplete);
    }

    [Fact]
    public void FromVideo_InitializesWidthAndVideoWidthIdentically()
    {
        var doc = EditDocument.FromVideo(
            primaryPath: @"C:\Test\sample.mp4",
            width: 3840,
            height: 2160,
            durationSeconds: 15.0,
            frameRate: 60.0);

        Assert.Equal(3840u, doc.Width);
        Assert.Equal(2160u, doc.Height);
        Assert.Equal(3840u, doc.VideoWidth);
        Assert.Equal(2160u, doc.VideoHeight);
        Assert.Equal(EditMediaKind.Video, doc.MediaKind);
        Assert.False(doc.IsLivePhoto);
    }

    [Fact]
    public void FromInspectedFacts_StandaloneVideoWithoutPrimaryImage_SetsMediaKindVideo()
    {
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.NonLive,
            PrimaryImage = new ImageFacts { IsPresent = false },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Width = 1280,
                Height = 720,
                DurationSeconds = 5.0,
                Fps = 24.0,
                Codec = VideoCodec.H264
            }
        };

        var doc = EditDocumentMapper.FromInspectedFacts(
            primaryPath: @"C:\Test\standalone.mp4",
            motionPath: null,
            livePhotoType: LivePhotoType.None,
            pairState: EditPairState.NotApplicable,
            facts: facts);

        Assert.Equal(EditMediaKind.Video, doc.MediaKind);
        Assert.False(doc.IsLivePhoto);
        Assert.Equal(1280u, doc.Width);
        Assert.Equal(720u, doc.Height);
        Assert.Equal(1280u, doc.VideoWidth);
        Assert.Equal(720u, doc.VideoHeight);
        Assert.Equal(VideoCodec.H264, doc.VideoCodec);
    }

    [Fact]
    public void EditMetadataFacts_Defaults_AreEmpty()
    {
        var meta = new EditMetadataFacts();
        Assert.Equal(string.Empty, meta.CameraModel);
        Assert.Equal(string.Empty, meta.LensModel);
        Assert.Equal(string.Empty, meta.ShootingParams);
        Assert.Equal(string.Empty, meta.PlaceName);
        Assert.Null(meta.DateTaken);
    }
}

// ==================== Merged from Editor/EditDocumentMapperTests.cs ====================

[Trait("Category", "EditDocument")]
public sealed class EditDocumentMapperTests
{
    [Theory]
    [InlineData(false, 0L, null)]
    [InlineData(true, 0L, 0L)]
    [InlineData(true, 1_500_000L, 1_500_000L)]
    [InlineData(true, 900_000L, 900_000L)]
    public void OppoOnlyUsesARecordedOriginalCover(bool present, long originalTime, long? expected)
    {
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.OppoLivePhoto,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg },
            Timing = new TimingFacts
            {
                CoverFrameIndex = 45,
                CoverTimestampUs = 1_500_000,
                HasPrimaryTimestamp = present,
                PrimaryTimestampUs = originalTime
            }
        };
        var document = EditDocumentMapper.FromInspectedFacts("photo.jpg", null, LivePhotoType.SingleFileJpeg,
            EditPairState.NotApplicable, facts);

        Assert.Equal(expected, document.OriginalKeyPhoto?.TimestampUs);
        Assert.Equal(1_500_000L, document.CurrentKeyPhoto?.TimestampUs);
    }

    [Fact]
    public void VivoX300GalleryEdited_PreservesOriginalKeyPhotoAndZeroCurrentCover()
    {
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.VivoLivePhoto,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, Width = 4096, Height = 3072 },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Container = VideoContainer.Mp4,
                Codec = VideoCodec.Hevc,
                Width = 1920,
                Height = 1440,
                DurationSeconds = 3.0,
                Fps = 25.0
            },
            Timing = new TimingFacts
            {
                CoverFrameIndex = 0,
                CoverTimestampUs = 0,
                HasPrimaryTimestamp = true,
                PrimaryTimestampUs = 1_560_000,
                TotalFrames = 75
            }
        };

        var doc = EditDocumentMapper.FromInspectedFacts(
            "IMG_20261229_150104.jpg",
            null,
            LivePhotoType.SingleFileJpeg,
            EditPairState.NotApplicable,
            facts);

        Assert.NotNull(doc.OriginalKeyPhoto);
        Assert.True(doc.OriginalKeyPhoto!.IsOriginal);
        Assert.Equal(1_560_000L, doc.OriginalKeyPhoto.TimestampUs);
        Assert.Equal(1.56, doc.OriginalKeyPhoto.TimestampSeconds, precision: 6);
        Assert.Equal(-1, doc.OriginalKeyPhoto.FrameIndex);

        Assert.NotNull(doc.CurrentKeyPhoto);
        Assert.False(doc.CurrentKeyPhoto!.IsOriginal);
        Assert.Equal(0, doc.CurrentKeyPhoto.FrameIndex);
        Assert.Equal(0L, doc.CurrentKeyPhoto.TimestampUs);
        Assert.Equal(0.0, doc.CurrentKeyPhoto.TimestampSeconds, precision: 6);
    }

    [Theory]
    [InlineData(SourceProtocol.VivoLivePhoto, 74, 2_999_000L, 1_560_000L, false, -1)]
    [InlineData(SourceProtocol.VivoLivePhoto, 39, 1_560_000L, 1_560_000L, true, 39)]
    [InlineData(SourceProtocol.VivoLegacyDualFile, 0, 0L, 1_560_000L, false, -1)]
    public void VivoGalleryEdited_ModernAndLegacy_PreserveSeparateOriginalKeyPhoto(
        SourceProtocol protocol,
        int coverFrameIndex,
        long coverTimestampUs,
        long primaryTimestampUs,
        bool expectedCurrentIsOriginal,
        int expectedOriginalFrameIndex)
    {
        bool isDual = protocol == SourceProtocol.VivoLegacyDualFile;
        var facts = new SourceMediaFacts
        {
            Protocol = protocol,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, DurationSeconds = 3.0, Fps = 25.0 },
            Timing = new TimingFacts
            {
                CoverFrameIndex = coverFrameIndex,
                CoverTimestampUs = coverTimestampUs,
                HasPrimaryTimestamp = true,
                PrimaryTimestampUs = primaryTimestampUs,
                TotalFrames = 75
            }
        };

        var doc = EditDocumentMapper.FromInspectedFacts(
            "vivo_edited.jpg",
            isDual ? "vivo_edited.mp4" : null,
            isDual ? LivePhotoType.DualFile : LivePhotoType.SingleFileJpeg,
            isDual ? EditPairState.Complete : EditPairState.NotApplicable,
            facts);

        Assert.NotNull(doc.OriginalKeyPhoto);
        Assert.True(doc.OriginalKeyPhoto!.IsOriginal);
        Assert.Equal(primaryTimestampUs, doc.OriginalKeyPhoto.TimestampUs);
        Assert.Equal(expectedOriginalFrameIndex, doc.OriginalKeyPhoto.FrameIndex);

        Assert.NotNull(doc.CurrentKeyPhoto);
        Assert.Equal(expectedCurrentIsOriginal, doc.CurrentKeyPhoto!.IsOriginal);
        Assert.Equal(coverFrameIndex, doc.CurrentKeyPhoto.FrameIndex);
        Assert.Equal(coverTimestampUs, doc.CurrentKeyPhoto.TimestampUs);
    }

    [Theory]
    [InlineData(SourceProtocol.VivoLivePhoto, 41, 1_366_423L)]
    [InlineData(SourceProtocol.VivoLivePhoto, 0, 0L)]
    [InlineData(SourceProtocol.VivoLegacyDualFile, 39, 1_560_000L)]
    public void VivoUnedited_WithoutPrimaryTimestamp_SetsOriginalAndCurrentToCurrentCover(
        SourceProtocol protocol,
        int coverFrameIndex,
        long coverTimestampUs)
    {
        bool isDual = protocol == SourceProtocol.VivoLegacyDualFile;
        var facts = new SourceMediaFacts
        {
            Protocol = protocol,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, DurationSeconds = 3.0, Fps = 30.0 },
            Timing = new TimingFacts
            {
                CoverFrameIndex = coverFrameIndex,
                CoverTimestampUs = coverTimestampUs,
                HasPrimaryTimestamp = false,
                PrimaryTimestampUs = 0,
                TotalFrames = 75
            }
        };

        var doc = EditDocumentMapper.FromInspectedFacts(
            "vivo_unedited.jpg",
            isDual ? "vivo_unedited.mp4" : null,
            isDual ? LivePhotoType.DualFile : LivePhotoType.SingleFileJpeg,
            isDual ? EditPairState.Complete : EditPairState.NotApplicable,
            facts);

        Assert.NotNull(doc.CurrentKeyPhoto);
        Assert.NotNull(doc.OriginalKeyPhoto);
        Assert.Equal(doc.CurrentKeyPhoto, doc.OriginalKeyPhoto);
        Assert.True(doc.CurrentKeyPhoto!.IsOriginal);
        Assert.True(doc.OriginalKeyPhoto!.IsOriginal);
        Assert.Equal(coverFrameIndex, doc.CurrentKeyPhoto.FrameIndex);
        Assert.Equal(coverTimestampUs, doc.CurrentKeyPhoto.TimestampUs);
    }

    [Fact]
    public void EditViewModel_OriginalCoverVisibilityAndDetail_DifferentiateOppoEditedVivoAndUneditedVivo()
    {
        static void SetTimelineOriginalCoverFrameIndex(LivePhotoBox.ViewModels.EditViewModel viewModel, int frameIndex)
        {
            var field = typeof(LivePhotoBox.ViewModels.Editor.EditTimelineViewModel)
                .GetField("_cachedOriginalCoverFrameIndex", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            field!.SetValue(viewModel.Timeline, frameIndex);
        }

        var dispatcher = new InlineUiDispatcher();
        using var vm = new LivePhotoBox.ViewModels.EditViewModel(dispatcher);
        vm.SessionState = EditSessionState.Loading;

        // 1. Unedited vivo: CurrentKeyPhoto == OriginalKeyPhoto -> hide OriginalCoverDetail, IsOriginalCoverAvailable, and thumbnail button (even once OriginalCoverFrameIndex >= 0).
        vm.CurrentDocument = EditDocument.FromLivePhoto(
            primaryPath: @"C:\Photos\vivo_unedited.jpg",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileJpeg,
            protocol: LivePhotoProtocolType.Vivo,
            sourceProtocol: SourceProtocol.VivoLivePhoto,
            originalKeyPhoto: new EditKeyPhotoInfo { FrameIndex = 41, TimestampUs = 1_366_423L, TimestampSeconds = 1.366423, IsOriginal = true });
        SetTimelineOriginalCoverFrameIndex(vm, -1);
        Assert.Equal(string.Empty, vm.PhotoInfo.OriginalCoverDetail);
        Assert.False(vm.IsOriginalCoverAvailable);
        Assert.False(vm.ShowOriginalCoverThumbnailButton);
        SetTimelineOriginalCoverFrameIndex(vm, 41);
        Assert.Equal(41, vm.OriginalCoverFrameIndex);
        Assert.False(vm.IsOriginalCoverAvailable);
        Assert.False(vm.ShowOriginalCoverThumbnailButton);

        // 2. Gallery-edited vivo: CurrentKeyPhoto != OriginalKeyPhoto -> show OriginalCoverDetail, IsOriginalCoverAvailable = true when OriginalCoverFrameIndex >= 0, never show OPPO-only thumbnail button.
        vm.CurrentDocument = EditDocument.FromLivePhoto(
            primaryPath: @"C:\Photos\IMG_20261229_150104.jpg",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileJpeg,
            protocol: LivePhotoProtocolType.Vivo,
            sourceProtocol: SourceProtocol.VivoLivePhoto,
            originalKeyPhoto: new EditKeyPhotoInfo { FrameIndex = -1, TimestampUs = 1_560_000L, TimestampSeconds = 1.56, IsOriginal = true },
            currentKeyPhoto: new EditKeyPhotoInfo { FrameIndex = 0, TimestampUs = 0L, TimestampSeconds = 0.0, IsOriginal = false });
        SetTimelineOriginalCoverFrameIndex(vm, -1);
        Assert.False(string.IsNullOrEmpty(vm.PhotoInfo.OriginalCoverDetail));
        Assert.False(vm.IsOriginalCoverAvailable);
        Assert.False(vm.ShowOriginalCoverThumbnailButton);
        SetTimelineOriginalCoverFrameIndex(vm, 46);
        Assert.Equal(46, vm.OriginalCoverFrameIndex);
        Assert.True(vm.IsOriginalCoverAvailable);
        Assert.False(vm.ShowOriginalCoverThumbnailButton);

        // 3. OPPO: always populates OriginalCoverDetail when OriginalKeyPhoto is present; both IsOriginalCoverAvailable and ShowOriginalCoverThumbnailButton become true once OriginalCoverFrameIndex >= 0.
        vm.CurrentDocument = EditDocument.FromLivePhoto(
            primaryPath: @"C:\Photos\oppo.jpg",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileJpeg,
            protocol: LivePhotoProtocolType.OPPO,
            sourceProtocol: SourceProtocol.OppoLivePhoto,
            originalKeyPhoto: new EditKeyPhotoInfo { FrameIndex = 40, TimestampUs = 1_332_432L, TimestampSeconds = 1.332432, IsOriginal = true });
        SetTimelineOriginalCoverFrameIndex(vm, -1);
        Assert.False(string.IsNullOrEmpty(vm.PhotoInfo.OriginalCoverDetail));
        Assert.False(vm.IsOriginalCoverAvailable);
        Assert.False(vm.ShowOriginalCoverThumbnailButton);
        SetTimelineOriginalCoverFrameIndex(vm, 40);
        Assert.Equal(40, vm.OriginalCoverFrameIndex);
        Assert.True(vm.IsOriginalCoverAvailable);
        Assert.True(vm.ShowOriginalCoverThumbnailButton);
    }

    private sealed class InlineUiDispatcher : LivePhotoBox.Services.IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
        public System.Threading.Tasks.Task InvokeAsync(Action action) { action(); return System.Threading.Tasks.Task.CompletedTask; }
        public System.Threading.Tasks.Task<T> InvokeAsync<T>(Func<T> func) => System.Threading.Tasks.Task.FromResult(func());
    }

    [Theory]
    [InlineData(SourceProtocol.AppleLivePhoto, LivePhotoProtocolType.Apple)]
    [InlineData(SourceProtocol.GoogleMicroVideoV1, LivePhotoProtocolType.GoogleV1)]
    [InlineData(SourceProtocol.GoogleMotionPhotoV2, LivePhotoProtocolType.GoogleV2)]
    [InlineData(SourceProtocol.OppoLivePhoto, LivePhotoProtocolType.OPPO)]
    [InlineData(SourceProtocol.VivoLivePhoto, LivePhotoProtocolType.Vivo)]
    [InlineData(SourceProtocol.VivoLegacyDualFile, LivePhotoProtocolType.Vivo)]
    [InlineData(SourceProtocol.SamsungMotionPhotoJpeg, LivePhotoProtocolType.Samsung)]
    [InlineData(SourceProtocol.SamsungMotionPhotoHeic, LivePhotoProtocolType.Samsung)]
    [InlineData(SourceProtocol.HuaweiMovingPhoto, LivePhotoProtocolType.Huawei)]
    [InlineData(SourceProtocol.HonorMovingPhoto, LivePhotoProtocolType.Huawei)]
    [InlineData(SourceProtocol.NonLive, LivePhotoProtocolType.Unknown)]
    [InlineData(SourceProtocol.Unknown, LivePhotoProtocolType.Unknown)]
    public void MapSourceProtocol_MapsToExpectedUIProtocol(SourceProtocol source, LivePhotoProtocolType expected)
    {
        var mapped = EditDocumentMapper.MapSourceProtocol(source);
        Assert.Equal(expected, mapped);
    }

    [Fact]
    public void FromInspectedFacts_DualFileComplete_RetainsPassedPairState()
    {
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.AppleLivePhoto,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Width = 4032,
                Height = 3024,
                Container = ImageContainer.Heic
            },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Width = 1920,
                Height = 1080,
                DurationSeconds = 2.85,
                Fps = 30.0,
                Container = VideoContainer.Mov,
                Codec = VideoCodec.Hevc,
                HasAudio = true
            }
        };

        var doc = EditDocumentMapper.FromInspectedFacts(
            primaryPath: @"C:\Photos\IMG_0001.HEIC",
            motionPath: @"C:\Photos\IMG_0001.MOV",
            livePhotoType: LivePhotoType.DualFile,
            pairState: EditPairState.Complete,
            facts: facts);

        Assert.Equal(@"C:\Photos\IMG_0001.HEIC", doc.PrimaryPath);
        Assert.Equal(@"C:\Photos\IMG_0001.MOV", doc.MotionPath);
        Assert.Equal(LivePhotoType.DualFile, doc.LivePhotoType);
        Assert.Equal(EditPairState.Complete, doc.PairState);
        Assert.True(doc.IsPairComplete);
        Assert.True(doc.IsLivePhoto);
        Assert.Equal(LivePhotoProtocolType.Apple, doc.Protocol);
        Assert.Equal(4032u, doc.Width);
        Assert.Equal(3024u, doc.Height);
        Assert.Equal(1920u, doc.VideoWidth);
        Assert.Equal(1080u, doc.VideoHeight);
        Assert.Equal(2.85, doc.DurationSeconds);
        Assert.Equal(30.0, doc.FrameRate);
        Assert.Equal(ImageContainer.Heic, doc.ImageContainer);
        Assert.Equal(VideoContainer.Mov, doc.VideoContainer);
        Assert.Equal(VideoCodec.Hevc, doc.VideoCodec);
        Assert.True(doc.HasAudio);
    }

    [Fact]
    public void FromInspectedFacts_DualFileMissingVideo_RetainsPassedPairState()
    {
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.AppleLivePhoto,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Width = 4032,
                Height = 3024,
                Container = ImageContainer.Heic
            },
            MotionVideo = null
        };

        var doc = EditDocumentMapper.FromInspectedFacts(
            primaryPath: @"C:\Photos\IMG_0002.HEIC",
            motionPath: null,
            livePhotoType: LivePhotoType.DualFile,
            pairState: EditPairState.MissingVideo,
            facts: facts);

        Assert.Equal(LivePhotoType.DualFile, doc.LivePhotoType);
        Assert.Equal(EditPairState.MissingVideo, doc.PairState);
        Assert.False(doc.IsPairComplete);
        Assert.True(doc.IsLivePhoto);
        Assert.Null(doc.MotionPath);
    }

    [Fact]
    public void FromInspectedFacts_SingleFileLivePhoto_ExtractsEmbeddedVideoMetrics()
    {
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMotionPhotoV2,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Width = 4080,
                Height = 3072,
                Container = ImageContainer.Jpeg
            },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Width = 1920,
                Height = 1080,
                ByteOffset = 4_500_000,
                ByteLength = 3_200_000,
                DurationSeconds = 1.5,
                Fps = 30.0,
                Container = VideoContainer.Mp4,
                Codec = VideoCodec.H264,
                HasAudio = false
            }
        };

        var doc = EditDocumentMapper.FromInspectedFacts(
            primaryPath: @"C:\Photos\PXL_2025.jpg",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileJpeg,
            pairState: EditPairState.NotApplicable,
            facts: facts);

        Assert.Equal(LivePhotoType.SingleFileJpeg, doc.LivePhotoType);
        Assert.Equal(EditPairState.NotApplicable, doc.PairState);
        Assert.True(doc.IsPairComplete);
        Assert.True(doc.IsLivePhoto);
        Assert.True(doc.HasEmbeddedMotionVideo);
        Assert.Equal(4_500_000, doc.MotionVideoByteOffset);
        Assert.Equal(3_200_000, doc.MotionVideoByteLength);
        Assert.Equal(3_200_000, doc.AppendedVideoLength);
        Assert.Equal(LivePhotoProtocolType.GoogleV2, doc.Protocol);
        Assert.False(doc.HasAudio);
    }

    [Fact]
    public void FromInspectedFacts_StandaloneVideo_IdentifiedAsVideoMediaKind()
    {
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.NonLive,
            PrimaryImage = new ImageFacts { IsPresent = false },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Width = 3840,
                Height = 2160,
                DurationSeconds = 10.0,
                Fps = 60.0,
                Container = VideoContainer.Mp4,
                Codec = VideoCodec.Hevc,
                HasAudio = true
            }
        };

        var doc = EditDocumentMapper.FromInspectedFacts(
            primaryPath: @"C:\Videos\clip.mp4",
            motionPath: null,
            livePhotoType: LivePhotoType.None,
            pairState: EditPairState.NotApplicable,
            facts: facts);

        Assert.Equal(EditMediaKind.Video, doc.MediaKind);
        Assert.False(doc.IsLivePhoto);
        Assert.Equal(3840u, doc.Width);
        Assert.Equal(2160u, doc.Height);
        Assert.Equal(3840u, doc.VideoWidth);
        Assert.Equal(2160u, doc.VideoHeight);
        Assert.Equal(10.0, doc.DurationSeconds);
        Assert.Equal(60.0, doc.FrameRate);
        Assert.Equal(VideoCodec.Hevc, doc.VideoCodec);
    }

    [Fact]
    public void FromInspectedFacts_PurePhoto_IdentifiedAsPhotoMediaKind()
    {
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.NonLive,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Width = 6000,
                Height = 4000,
                Container = ImageContainer.Jpeg
            },
            MotionVideo = null
        };

        var doc = EditDocumentMapper.FromInspectedFacts(
            primaryPath: @"C:\Photos\DSC_0001.JPG",
            motionPath: null,
            livePhotoType: LivePhotoType.None,
            pairState: EditPairState.NotApplicable,
            facts: facts);

        Assert.Equal(EditMediaKind.Photo, doc.MediaKind);
        Assert.False(doc.IsLivePhoto);
        Assert.Equal(6000u, doc.Width);
        Assert.Equal(4000u, doc.Height);
        Assert.Equal(0u, doc.VideoWidth);
        Assert.Equal(0u, doc.VideoHeight);
        Assert.Equal(ImageContainer.Jpeg, doc.ImageContainer);
    }

    [Fact]
    public void EditDocument_HasNoDependencyOn_System_IO()
    {
        // 验证 EditDocument 及其所有公共属性与方法不使用 System.IO 类型
        var docType = typeof(EditDocument);

        foreach (var prop in docType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
        {
            Assert.False(
                prop.PropertyType.Namespace == "System.IO",
                $"EditDocument property {prop.Name} references System.IO type: {prop.PropertyType}");
        }

        foreach (var method in docType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            Assert.False(
                method.ReturnType.Namespace == "System.IO",
                $"EditDocument method {method.Name} returns System.IO type: {method.ReturnType}");

            foreach (var param in method.GetParameters())
            {
                Assert.False(
                    param.ParameterType.Namespace == "System.IO",
                    $"EditDocument method {method.Name} parameter {param.Name} uses System.IO type: {param.ParameterType}");
            }
        }
    }
}
