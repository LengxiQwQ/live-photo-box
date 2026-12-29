using System;
using System.Collections.Immutable;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

[Trait("Category", "EditDraft")]
public sealed class EditDraftAndHistoryTests
{
    private static EditDocument CreateSampleHdrAppleDocument() =>
        EditDocument.FromLivePhoto(
            primaryPath: @"C:\Photos\IMG_4821.HEIC",
            motionPath: @"C:\Photos\IMG_4821.MOV",
            livePhotoType: LivePhotoType.DualFile,
            protocol: LivePhotoProtocolType.Apple,
            sourceProtocol: SourceProtocol.AppleLivePhoto,
            pairState: EditPairState.Complete,
            width: 4284,
            height: 5712,
            videoWidth: 1920,
            videoHeight: 1440,
            durationSeconds: 1.60,
            frameRate: 30.0,
            imageContainer: ImageContainer.Heic,
            videoContainer: VideoContainer.Mov,
            videoCodec: VideoCodec.Hevc,
            hasAudio: true,
            originalKeyPhoto: new EditKeyPhotoInfo
            {
                FrameIndex = 23,
                TimestampSeconds = 0.766,
                TimestampUs = 766_000,
                IsOriginal = true
            },
            metadata: new EditMetadataFacts
            {
                CameraModel = "Apple iPhone 16 Pro Max",
                PlaceName = "Hangzhou",
                DateTaken = new DateTime(2026, 11, 18, 16, 42, 0, DateTimeKind.Local)
            },
            hasGainMap: true,
            pairingIdentifier: "11111111-2222-3333-4444-555555555555",
            totalFrames: 48);

    [Fact]
    public void EditDocumentMapper_MapsGainMapPairingIdAndTotalFrames()
    {
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.OppoLivePhoto,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Container = ImageContainer.Jpeg,
                Width = 4096,
                Height = 3072
            },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Container = VideoContainer.Mp4,
                Codec = VideoCodec.H264,
                Width = 1920,
                Height = 1440,
                DurationSeconds = 1.80,
                Fps = 30.0,
                HasAudio = true
            },
            GainMap = new GainMapFacts { IsPresent = true },
            PairingIdentifier = "oppo-pair-001",
            Timing = new TimingFacts
            {
                CoverFrameIndex = 30,
                CoverTimestampUs = 1_000_000,
                PrimaryTimestampUs = 466_000,
                TotalFrames = 54
            }
        };

        var doc = EditDocumentMapper.FromInspectedFacts(
            @"C:\Photos\oppo.jpg",
            null,
            LivePhotoType.SingleFileJpeg,
            EditPairState.NotApplicable,
            facts);

        Assert.True(doc.HasGainMap);
        Assert.Equal("oppo-pair-001", doc.PairingIdentifier);
        Assert.Equal(54, doc.TotalFrames);
        Assert.Equal(1_800_000L, doc.DurationUs);
        Assert.NotNull(doc.OriginalKeyPhoto);
        Assert.True(doc.OriginalKeyPhoto.IsOriginal);
        Assert.Equal(466_000L, doc.OriginalKeyPhoto.TimestampUs);
        Assert.NotNull(doc.CurrentKeyPhoto);
        Assert.False(doc.CurrentKeyPhoto.IsOriginal);
        Assert.Equal(30, doc.CurrentKeyPhoto.FrameIndex);
        Assert.Equal(1_000_000L, doc.CurrentKeyPhoto.TimestampUs);
    }

    [Fact]
    public void EditDraftState_InitialState_IsCleanAndRemuxCopy()
    {
        var doc = CreateSampleHdrAppleDocument();
        var draft = EditDraftState.CreateInitial(doc);
        var eval = draft.Evaluate(doc);

        Assert.False(eval.IsDirty);
        Assert.False(eval.RequiresVideoReencode);
        Assert.False(eval.WillDegradeHdrCoverToSdr);
        Assert.Empty(eval.ChangeKinds);
    }

    [Fact]
    public void EditDraftState_CoverFrameChange_OnHdrPhoto_FlagsSdrNoticeWithoutVideoReencode()
    {
        var doc = CreateSampleHdrAppleDocument();
        var draft = EditDraftState.CreateInitial(doc).WithCoverFrame(31, 1_033_333);
        var eval = draft.Evaluate(doc);

        Assert.True(eval.IsDirty);
        Assert.True(eval.HasCoverChange);
        Assert.False(eval.RequiresVideoReencode);
        Assert.True(eval.WillDegradeHdrCoverToSdr);
        Assert.Equal([EditDraftChangeKind.CoverFrame], eval.ChangeKinds);

        // Selecting the exact same cover frame as the existing document should not report dirty.
        var sameCoverDraft = EditDraftState.CreateInitial(doc).WithCoverFrame(23, 766_000);
        Assert.False(sameCoverDraft.Evaluate(doc).IsDirty);
    }

    [Fact]
    public void EditDraftState_PureProtocolOrMetadataChange_DoesNotRequireVideoReencode()
    {
        var doc = CreateSampleHdrAppleDocument();
        var draft = EditDraftState.CreateInitial(doc)
            .WithTargetOutput(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.HeicMp4Hevc)
            .WithMetadataChanges(new DateTime(2026, 12, 1, 10, 0, 0), stripGps: true, stripCamera: true);

        var eval = draft.Evaluate(doc);

        Assert.True(eval.IsDirty);
        Assert.True(eval.HasProtocolOrFormatChange);
        Assert.True(eval.HasMetadataChange);
        Assert.False(eval.RequiresVideoReencode);
        Assert.False(eval.WillDegradeHdrCoverToSdr);
        Assert.Contains(EditDraftChangeKind.TargetProtocol, eval.ChangeKinds);
        Assert.Contains(EditDraftChangeKind.TargetFormat, eval.ChangeKinds);
        Assert.Contains(EditDraftChangeKind.CaptureDateTime, eval.ChangeKinds);
        Assert.Contains(EditDraftChangeKind.StripGps, eval.ChangeKinds);
        Assert.Contains(EditDraftChangeKind.StripCameraModel, eval.ChangeKinds);
    }

    [Fact]
    public void EditDraftState_TransformRotationNormalization_FourQuarterTurnsReturnsClean()
    {
        var doc = CreateSampleHdrAppleDocument();
        var draft = EditDraftState.CreateInitial(doc)
            .WithRotationDelta(90)
            .WithRotationDelta(90)
            .WithRotationDelta(90);

        Assert.Equal(270, draft.RotationDegrees);
        Assert.True(draft.Evaluate(doc).RequiresVideoReencode);

        var backToZero = draft.WithRotationDelta(90);
        Assert.Equal(0, backToZero.RotationDegrees);
        Assert.False(backToZero.Evaluate(doc).IsDirty);
        Assert.False(backToZero.Evaluate(doc).RequiresVideoReencode);

        Assert.Throws<ArgumentOutOfRangeException>(() => draft.WithRotationDelta(45));
    }

    [Fact]
    public void EditDraftState_TrimAudioOrFrameEdits_RequireVideoReencode()
    {
        var doc = CreateSampleHdrAppleDocument();

        var trimmedClip = TimelineVideoClip.CreateSource(200_000, 1_400_000, doc.DurationUs);
        var trimmedAudio = TimelineAudioClip.CreateSource(200_000, 1_400_000, doc.DurationUs, linkedVideoClipId: trimmedClip.ClipId);
        var trimmed = EditDraftState.CreateInitial(doc).WithTimelineClips([trimmedClip], [trimmedAudio]);
        var trimmedEval = trimmed.Evaluate(doc);
        Assert.True(trimmedEval.HasTrimChange);
        Assert.False(trimmedEval.HasFrameEdits);
        Assert.True(trimmedEval.RequiresVideoReencode);
        Assert.True(trimmed.HasModifiedTimelineClips(doc));
        Assert.Contains(EditDraftChangeKind.Trim, trimmedEval.ChangeKinds);
        Assert.DoesNotContain(EditDraftChangeKind.TimelineClips, trimmedEval.ChangeKinds);

        var audioMuted = EditDraftState.CreateInitial(doc).WithAudio(100, removeAudioTrack: true);
        Assert.True(audioMuted.Evaluate(doc).HasAudioChange);
        Assert.True(audioMuted.Evaluate(doc).RequiresVideoReencode);

        var part1 = TimelineVideoClip.CreateSource(0, 400_000, doc.DurationUs);
        var freeze = TimelineVideoClip.CreateFreezeFrame(10, 300_000);
        var replacedFrame = TimelineVideoClip.CreateSource(400_000, 433_333, doc.DurationUs) with
        {
            FrameImagePath = @"C:\Temp\frame12_ps.png"
        };
        var mutedClipAudio = TimelineAudioClip.CreateSource(0, 400_000, doc.DurationUs, linkedVideoClipId: part1.ClipId) with
        {
            IsMuted = true
        };

        var frameEdited = EditDraftState.CreateInitial(doc)
            .WithTimelineClips([part1, freeze, replacedFrame], [mutedClipAudio]);

        var eval = frameEdited.Evaluate(doc);
        Assert.True(eval.HasFrameEdits);
        Assert.True(eval.RequiresVideoReencode);
        Assert.Contains(EditDraftChangeKind.TimelineClips, eval.ChangeKinds);
    }

    [Fact]
    public void EditDraftState_ValueEquality_WorksAcrossImmutableCollections()
    {
        Guid vId1 = Guid.NewGuid();
        Guid vId2 = Guid.NewGuid();
        Guid occ1 = Guid.NewGuid();
        Guid occ2 = Guid.NewGuid();
        Guid aId1 = Guid.NewGuid();

        var clipA1 = TimelineVideoClip.CreateExternalImage(@"C:\A\frame.JPG", 300_000, clipId: vId1) with { OccurrenceId = occ1 };
        var clipA2 = TimelineVideoClip.CreateSource(0, 33_333, 1_000_000, clipId: vId2) with
        {
            OccurrenceId = occ2,
            FrameImagePath = @"C:\Edit\Frame9.png"
        };
        var audioA1 = TimelineAudioClip.CreateSource(0, 300_000, 1_000_000, clipId: aId1) with { AssetPath = @"C:\Audio\BGM.mp4" };

        var clipB1 = TimelineVideoClip.CreateExternalImage(@"c:\a\frame.jpg", 300_000, clipId: vId1) with { OccurrenceId = occ1 };
        var clipB2 = TimelineVideoClip.CreateSource(0, 33_333, 1_000_000, clipId: vId2) with
        {
            OccurrenceId = occ2,
            FrameImagePath = @"c:\edit\frame9.png"
        };
        var audioB1 = TimelineAudioClip.CreateSource(0, 300_000, 1_000_000, clipId: aId1) with { AssetPath = @"c:\audio\bgm.mp4" };

        var a = EditDraftState.CreateInitial()
            .WithTimelineClips(ImmutableList.Create(clipA1, clipA2), ImmutableList.Create(audioA1))
            .WithReplacedCover(@"C:\Edit\Cover.heic");

        var b = EditDraftState.CreateInitial()
            .WithTimelineClips(ImmutableList.Create(clipB1, clipB2), ImmutableList.Create(audioB1))
            .WithReplacedCover(@"c:\edit\cover.heic");

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact]
    public void EditHistoryStack_CommitUndoRedoAndBranchClear_WorksCorrectly()
    {
        var stack = new EditHistoryStack();
        int notifications = 0;
        stack.StateChanged += (_, _) => notifications++;

        var s1 = stack.Current.WithCoverFrame(10, 333_333);
        var s2 = s1.WithRotationDelta(90);

        Assert.True(stack.Commit(s1));
        Assert.True(stack.Commit(s2));
        Assert.True(stack.CanUndo);
        Assert.False(stack.CanRedo);
        Assert.Equal(2, stack.UndoCount);

        Assert.True(stack.Undo());
        Assert.Equal(s1, stack.Current);
        Assert.True(stack.CanRedo);
        Assert.Equal(1, stack.RedoCount);

        Assert.True(stack.Redo());
        Assert.Equal(s2, stack.Current);

        // Undo once then commit a new branch -> redo stack must clear.
        Assert.True(stack.Undo());
        var s3 = stack.Current.WithToggleFlipHorizontal();
        Assert.True(stack.Commit(s3));
        Assert.False(stack.CanRedo);
        Assert.Equal(0, stack.RedoCount);
        Assert.True(notifications >= 5);
    }

    [Fact]
    public void EditHistoryStack_DuplicateCommit_IsIgnored()
    {
        var stack = new EditHistoryStack();
        var s1 = stack.Current.WithCoverFrame(15, 500_000);
        Assert.True(stack.Commit(s1));

        var equivalent = EditDraftState.CreateInitial().WithCoverFrame(15, 500_000);
        Assert.False(stack.Commit(equivalent));
        Assert.Equal(1, stack.UndoCount);
    }

    [Fact]
    public void EditHistoryStack_RespectsMaxCapacity_EvictsOldest()
    {
        var stack = new EditHistoryStack(maxCapacity: 3);

        for (int i = 1; i <= 5; i++)
        {
            Assert.True(stack.Commit(stack.Current.WithCoverFrame(i, i * 33_333L)));
        }

        Assert.Equal(3, stack.UndoCount);
        Assert.Equal(5, stack.Current.SelectedCoverFrameIndex);

        Assert.True(stack.Undo()); // -> 4
        Assert.True(stack.Undo()); // -> 3
        Assert.True(stack.Undo()); // -> 2
        Assert.False(stack.Undo()); // 0 and 1 were evicted
        Assert.Equal(2, stack.Current.SelectedCoverFrameIndex);
    }

    [Fact]
    public void EditHistoryStack_ResetToBaseline_IsUndoable()
    {
        var stack = new EditHistoryStack();
        var edited = stack.Current.WithCoverFrame(20, 666_666).WithRotationDelta(90);
        stack.Commit(edited);

        Assert.True(stack.ResetToBaseline());
        Assert.Equal(stack.Baseline, stack.Current);
        Assert.True(stack.CanUndo);

        Assert.True(stack.Undo());
        Assert.Equal(edited, stack.Current);
    }
}
