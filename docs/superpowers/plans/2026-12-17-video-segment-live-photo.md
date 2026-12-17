# Video Segment to Apple Live Photo Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let the user pick one or more segments from a single long video and generate one independent Apple Live Photo (JPG + MOV) per segment through a new GUI page, reusing the existing Apple protocol writer/validator.

**Architecture:** Core adds pure segment rules/timecode/naming helpers plus `VideoSegmentLivePhotoService`, which sequentially trims each segment with `TryEditVideoAsync`, extracts its cover JPEG from the source with `TryExtractVideoFrameAsync`, and packages it through `LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync` using the existing Apple profile and `BestEffort` policy. GUI adds a standalone `SegmentPage`/`SegmentViewModel` (registered with `BatchWorkCoordinator` via `BatchWorkViewModelBase`) with source/output pickers, segment rows, cover preview, thumbnail strip, progress/cancel and localized strings.

**Tech Stack:** .NET 10 (`net10.0-windows10.0.19041.0`, x64), Avalonia 12.2.1, CommunityToolkit.Mvvm 8.4.2, FluentAvaloniaUI 3.1.0, FluentIcons, xUnit 2.9.2, existing native media DLL (FFmpeg/libav + native target writer).

**Spec:** `docs/superpowers/specs/2026-12-17-video-segment-live-photo-design.md`

## Global Constraints

- Target protocol is Apple only: `TargetProtocol.AppleLivePhoto` (native target id 7), `OutputMediaFormat.JpegMov`. Reuse existing native writer via merge runner; add no protocol-writing code.
- Merge options must use `PreservationPolicy.BestEffort` (Strict rejects non-all-intra prepared motion input). Do not change existing Apple writer/validator behavior.
- Segment duration is 1–5 seconds inclusive (`1_000_000..5_000_000` µs); default 3 s (`3_000_000` µs); at least 1 segment; overlap allowed; cover in `[StartUs, EndUs)`; all segments validated before any output is written.
- Output layout: `<outputRoot>\<sourceBase>_片段<NN>\<folderName>.jpg` + `<folderName>.MOV`; conflicts append `_2`, `_3`, ...; never overwrite existing outputs or modify the source video.
- Processing is sequential; first segment failure stops the run and preserves already committed segments; cancellation throws `OperationCanceledException` and preserves already committed segments; a failed segment leaves no published folder.
- GUI strings live in both `LivePhotoBox/Assets/Strings/en-US.json` and `zh-Hans.json` (UTF-8); use `{loc:Loc Key}` in XAML and `ResourceService.GetString/Format` in code. No CLI changes.
- Time inputs accept `SS[.fff]`, `MM:SS[.fff]`, `HH:MM:SS[.fff]` or plain seconds; display `MM:SS.fff` (or `HH:MM:SS.fff` when ≥ 1 hour).
- Tests use xUnit and synthetic fixtures from `TestSampleResolver.ResolveSyntheticFixture` (no new binary fixtures required). Build GUI with `pwsh scripts\verify.ps1 -Scope Build -Configuration Debug`; run targeted Core tests with `dotnet test tests\LivePhotoBox.Core.Tests\LivePhotoBox.Core.Tests.csproj -c Debug -p:Platform=x64 --filter "FullyQualifiedName~VideoSegment" --nologo`.

## Review Focus

1. Source shorter than 1 s, exactly 1 s / 5 s boundaries, or segment ending exactly at source duration (including cover near the final frame) — must validate deterministically (boundaries inclusive, under-1 s impossible) and a tail segment must still produce a valid Apple pair.
2. Garbage or boundary time text (`""`, `"-1"`, `"1:99"`, `"1:2:3:4"`, `"12.345678"`) and cover exactly at `EndUs` — parse/validation must reject with localized errors, never throw unhandled or start processing.
3. Non-ASCII/space source filenames and rerunning into the same output folder — folder/file names must be valid and conflicts must become `_2` without touching existing files.
4. Source disappearing/becoming unreadable mid-run, or a later segment failing in native trim/extract/merge — run must stop immediately, report failed segment index/message, keep earlier committed pairs, and leave no folder for the failed segment.
5. User cancel mid-run or window close during processing — cancellation must keep committed segments, leave no partial publish, and UI must return to a usable state; source video hash must remain unchanged in all success tests.

---

### Task 1: Segment model, rules, default creation, timecode

**Files:**
- Create: `LivePhotoBox.Core/Media/Models/VideoSegmentSpec.cs`
- Create: `LivePhotoBox.Core/Media/Models/VideoSegmentTimecode.cs`
- Test: `tests/LivePhotoBox.Core.Tests/Segments/VideoSegmentRulesTests.cs`
- Test: `tests/LivePhotoBox.Core.Tests/Segments/VideoSegmentTimecodeTests.cs`

**Interfaces:**
- Consumes: none (pure models/helpers in namespace `LivePhotoBox.Media.Models`).
- Produces:
  - `public sealed record VideoSegmentSpec(long StartUs, long EndUs, long CoverUs);`
  - `public enum VideoSegmentIssueCode { NoSegments, NegativeStart, EndNotAfterStart, DurationTooShort, DurationTooLong, BeyondSourceDuration, CoverOutsideSegment }`
  - `public sealed record VideoSegmentIssue(int SegmentIndex, VideoSegmentIssueCode Code);`
  - `public static class VideoSegmentRules` with constants `MinDurationUs = 1_000_000`, `MaxDurationUs = 5_000_000`, `DefaultDurationUs = 3_000_000`, `IReadOnlyList<VideoSegmentIssue> Validate(IReadOnlyList<VideoSegmentSpec> segments, long sourceDurationUs)`, `VideoSegmentSpec? CreateDefault(long sourceDurationUs, long startUs)`.
  - `public static class VideoSegmentTimecode` with `bool TryParseUs(string? text, out long microseconds)`, `long ParseUs(string text)`, `string Format(long microseconds)`.

- [ ] **Step 1: Write failing rules tests**

In `VideoSegmentRulesTests.cs`:

```csharp
using LivePhotoBox.Media.Models;
using Xunit;

namespace LivePhotoBox.Core.Tests.Segments;

public sealed class VideoSegmentRulesTests
{
    [Fact]
    public void Validate_AcceptsBoundariesAndOverlap()
    {
        var segments = new[]
        {
            new VideoSegmentSpec(0, 1_000_000, 0),
            new VideoSegmentSpec(1_000_000, 6_000_000, 5_999_999),
            new VideoSegmentSpec(5_000_000, 8_000_000, 6_500_000)
        };
        Assert.Empty(VideoSegmentRules.Validate(segments, 8_000_000));
    }

    [Fact]
    public void Validate_RejectsEmptySelection()
    {
        var issue = Assert.Single(VideoSegmentRules.Validate([], 8_000_000));
        Assert.Equal(-1, issue.SegmentIndex);
        Assert.Equal(VideoSegmentIssueCode.NoSegments, issue.Code);
    }

    [Theory]
    [InlineData(-1, 2_000_000, 1_000_000, VideoSegmentIssueCode.NegativeStart)]
    [InlineData(2_000_000, 2_000_000, 2_000_000, VideoSegmentIssueCode.EndNotAfterStart)]
    [InlineData(0, 999_999, 500_000, VideoSegmentIssueCode.DurationTooShort)]
    [InlineData(0, 5_000_001, 1_000_000, VideoSegmentIssueCode.DurationTooLong)]
    [InlineData(7_000_000, 8_000_001, 7_500_000, VideoSegmentIssueCode.BeyondSourceDuration)]
    [InlineData(1_000_000, 4_000_000, 4_000_000, VideoSegmentIssueCode.CoverOutsideSegment)]
    [InlineData(1_000_000, 4_000_000, 999_999, VideoSegmentIssueCode.CoverOutsideSegment)]
    public void Validate_ReportsExpectedIssue(long start, long end, long cover, VideoSegmentIssueCode code)
    {
        var issue = Assert.Single(VideoSegmentRules.Validate(
            [new VideoSegmentSpec(start, end, cover)], 8_000_000));
        Assert.Equal(0, issue.SegmentIndex);
        Assert.Equal(code, issue.Code);
    }

    [Theory]
    [InlineData(8_000_000, 0, 0, 3_000_000, 1_500_000)]
    [InlineData(8_000_000, 3_000_000, 3_000_000, 6_000_000, 4_500_000)]
    [InlineData(8_000_000, 7_000_000, 5_000_000, 8_000_000, 6_500_000)]
    [InlineData(1_600_000, 0, 0, 1_600_000, 800_000)]
    public void CreateDefault_ClampsToDuration(long source, long requestedStart, long start, long end, long cover)
    {
        Assert.Equal(new VideoSegmentSpec(start, end, cover),
            VideoSegmentRules.CreateDefault(source, requestedStart));
    }

    [Fact]
    public void CreateDefault_ReturnsNullWhenShorterThanOneSecond()
    {
        Assert.Null(VideoSegmentRules.CreateDefault(999_999, 0));
    }
}
```

Note: the first `CoverOutsideSegment` row uses cover `4_000_000` (at `EndUs`, rejected because interval is half-open); the second uses cover one microsecond before `StartUs`.

- [ ] **Step 2: Write failing timecode tests**

In `VideoSegmentTimecodeTests.cs`:

```csharp
using LivePhotoBox.Media.Models;
using Xunit;

namespace LivePhotoBox.Core.Tests.Segments;

public sealed class VideoSegmentTimecodeTests
{
    [Theory]
    [InlineData("00:00.000", 0L)]
    [InlineData("00:01.500", 1_500_000L)]
    [InlineData("1.5", 1_500_000L)]
    [InlineData("90", 90_000_000L)]
    [InlineData("01:02:03.250", 3_723_250_000L)]
    [InlineData(" 00:03.500 ", 3_500_000L)]
    [InlineData("12.345678", 12_345_678L)]
    public void TryParseUs_AcceptsSupportedFormats(string text, long expected)
    {
        Assert.True(VideoSegmentTimecode.TryParseUs(text, out long us));
        Assert.Equal(expected, us);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1:99")]
    [InlineData("1:60:00")]
    [InlineData("1:2:3:4")]
    [InlineData("1:2.")]
    [InlineData("1..5")]
    [InlineData("12.3456789")]
    public void TryParseUs_RejectsInvalidInput(string? text)
    {
        Assert.False(VideoSegmentTimecode.TryParseUs(text, out _));
    }

    [Fact]
    public void Format_UsesMinutesOrHours()
    {
        Assert.Equal("00:00.000", VideoSegmentTimecode.Format(0));
        Assert.Equal("00:01.500", VideoSegmentTimecode.Format(1_500_000));
        Assert.Equal("01:02:03.250", VideoSegmentTimecode.Format(3_723_250_000));
        Assert.Equal("90:00.000", VideoSegmentTimecode.Format(5_400_000_000));
    }

    [Fact]
    public void ParseUs_ThrowsFormatExceptionForGarbage()
    {
        Assert.Throws<FormatException>(() => VideoSegmentTimecode.ParseUs("not-a-time"));
    }
}
```

- [ ] **Step 3: Run tests to verify they fail**

Run: `dotnet test tests\LivePhotoBox.Core.Tests\LivePhotoBox.Core.Tests.csproj -c Debug -p:Platform=x64 --filter "FullyQualifiedName~VideoSegmentRulesTests|FullyQualifiedName~VideoSegmentTimecodeTests" --nologo`
Expected: FAIL to compile (types `VideoSegmentSpec`, `VideoSegmentRules`, `VideoSegmentTimecode` missing).

- [ ] **Step 4: Implement `VideoSegmentSpec.cs`**

```csharp
namespace LivePhotoBox.Media.Models;

public sealed record VideoSegmentSpec(long StartUs, long EndUs, long CoverUs);

public enum VideoSegmentIssueCode
{
    NoSegments,
    NegativeStart,
    EndNotAfterStart,
    DurationTooShort,
    DurationTooLong,
    BeyondSourceDuration,
    CoverOutsideSegment
}

public sealed record VideoSegmentIssue(int SegmentIndex, VideoSegmentIssueCode Code);

public static class VideoSegmentRules
{
    public const long MinDurationUs = 1_000_000;
    public const long MaxDurationUs = 5_000_000;
    public const long DefaultDurationUs = 3_000_000;

    public static IReadOnlyList<VideoSegmentIssue> Validate(
        IReadOnlyList<VideoSegmentSpec> segments, long sourceDurationUs)
    {
        if (segments is null || segments.Count == 0)
            return [new VideoSegmentIssue(-1, VideoSegmentIssueCode.NoSegments)];

        var issues = new List<VideoSegmentIssue>();
        for (int i = 0; i < segments.Count; i++)
        {
            var s = segments[i];
            var code = ValidateOne(s, sourceDurationUs);
            if (code is { } c) issues.Add(new VideoSegmentIssue(i, c));
        }
        return issues;
    }

    private static VideoSegmentIssueCode? ValidateOne(VideoSegmentSpec s, long sourceDurationUs)
    {
        if (s.StartUs < 0) return VideoSegmentIssueCode.NegativeStart;
        if (s.EndUs <= s.StartUs) return VideoSegmentIssueCode.EndNotAfterStart;
        long duration = s.EndUs - s.StartUs;
        if (duration < MinDurationUs) return VideoSegmentIssueCode.DurationTooShort;
        if (duration > MaxDurationUs) return VideoSegmentIssueCode.DurationTooLong;
        if (s.EndUs > sourceDurationUs) return VideoSegmentIssueCode.BeyondSourceDuration;
        if (s.CoverUs < s.StartUs || s.CoverUs >= s.EndUs) return VideoSegmentIssueCode.CoverOutsideSegment;
        return null;
    }

    public static VideoSegmentSpec? CreateDefault(long sourceDurationUs, long startUs)
    {
        if (sourceDurationUs < MinDurationUs) return null;
        long maxStart = Math.Max(0, sourceDurationUs - DefaultDurationUs);
        long start = Math.Clamp(startUs, 0, maxStart);
        long end = Math.Min(sourceDurationUs, start + DefaultDurationUs);
        if (end - start < MinDurationUs)
            start = Math.Max(0, end - MinDurationUs);
        return new VideoSegmentSpec(start, end, start + (end - start) / 2);
    }
}
```

Validation reports at most one issue per segment in the order above; all segments are still checked. `CreateDefault` returns a spec whose duration is between 1 s and 3 s and whose cover is the midpoint.

- [ ] **Step 5: Implement `VideoSegmentTimecode.cs`**

```csharp
namespace LivePhotoBox.Media.Models;

public static class VideoSegmentTimecode
{
    public static bool TryParseUs(string? text, out long microseconds) { /* rules below */ }
    public static long ParseUs(string text) { /* TryParseUs else throw FormatException */ }
    public static string Format(long microseconds) { /* rules below */ }
}
```

Parsing rules: trim; split on `:` into 1–3 parts; all parts except the last must be non-empty ASCII digits; last part must match `digits` optionally followed by `.` and 1–6 digits; parse using `decimal` with `CultureInfo.InvariantCulture`; reject negative or overflow. Constraints: with 2 parts seconds `< 60`; with 3 parts minutes `< 60` and seconds `< 60`; with 1 part seconds unbounded. Convert total seconds to microseconds with `decimal.Round(total * 1_000_000m, 0, MidpointRounding.AwayFromZero)` and ensure it fits in `long`. `Format` throws `ArgumentOutOfRangeException` for negative values; round to nearest millisecond (`(us + 500) / 1000`), render `H:MM:SS.fff` if hours > 0 else `MM:SS.fff` (minutes not wrapped at 60 when there are no hours); milliseconds always 3 digits.

- [ ] **Step 6: Run tests to verify they pass**

Run: `dotnet test tests\LivePhotoBox.Core.Tests\LivePhotoBox.Core.Tests.csproj -c Debug -p:Platform=x64 --filter "FullyQualifiedName~VideoSegmentRulesTests|FullyQualifiedName~VideoSegmentTimecodeTests" --nologo`
Expected: PASS (all tests in both classes).

- [ ] **Step 7: Commit**

```powershell
git add LivePhotoBox.Core/Media/Models/VideoSegmentSpec.cs LivePhotoBox.Core/Media/Models/VideoSegmentTimecode.cs tests/LivePhotoBox.Core.Tests/Segments/VideoSegmentRulesTests.cs tests/LivePhotoBox.Core.Tests/Segments/VideoSegmentTimecodeTests.cs
git commit -m "feat(segments): add video segment rules and timecode helpers"
```

---

### Task 2: Segment output naming and conflict allocation

**Files:**
- Create: `LivePhotoBox.Core/Services/VideoSegmentOutputNaming.cs`
- Test: `tests/LivePhotoBox.Core.Tests/Segments/VideoSegmentOutputNamingTests.cs`

**Interfaces:**
- Consumes: `VideoSegmentSpec` (Task 1) only in tests.
- Produces (namespace `LivePhotoBox.Services`):
  - `public static class VideoSegmentOutputNaming`
  - `string FormatSegmentBaseName(string sourceVideoPath, int segmentIndex)` → `"{sourceBase}_片段{(segmentIndex + 1):D2}"`
  - `string AllocateSegmentDirectory(string outputDirectory, string segmentBaseName)`
  - `(string ImagePath, string VideoPath) BuildSegmentFilePaths(string segmentDirectory)`

- [ ] **Step 1: Write failing naming tests**

In `VideoSegmentOutputNamingTests.cs`:

```csharp
using System;
using System.IO;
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
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests\LivePhotoBox.Core.Tests\LivePhotoBox.Core.Tests.csproj -c Debug -p:Platform=x64 --filter "FullyQualifiedName~VideoSegmentOutputNamingTests" --nologo`
Expected: FAIL to compile (`VideoSegmentOutputNaming` missing).

- [ ] **Step 3: Implement `VideoSegmentOutputNaming.cs`**

- `FormatSegmentBaseName`: validate non-blank path, non-negative index; use `Path.GetFileNameWithoutExtension`; if empty throw `ArgumentException`; return `$"{baseName}_片段{segmentIndex + 1:D2}"`.
- `AllocateSegmentDirectory`: `Path.GetFullPath(outputDirectory)`; loop `suffix = 1..998`, name = base when 1 else `$"{baseName}_{suffix}"`; return first `Path.Combine(root, name)` where neither `Directory.Exists` nor `File.Exists`; fallback `$"{baseName}_{Guid.NewGuid():N}"`.
- `BuildSegmentFilePaths`: `string folder = Path.GetFullPath(segmentDirectory); string name = Path.GetFileName(folder);` return `(Path.Combine(folder, name + ".jpg"), Path.Combine(folder, name + ".MOV"))`.

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test tests\LivePhotoBox.Core.Tests\LivePhotoBox.Core.Tests.csproj -c Debug -p:Platform=x64 --filter "FullyQualifiedName~VideoSegmentOutputNamingTests" --nologo`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add LivePhotoBox.Core/Services/VideoSegmentOutputNaming.cs tests/LivePhotoBox.Core.Tests/Segments/VideoSegmentOutputNamingTests.cs
git commit -m "feat(segments): add segment output naming helpers"
```

---

### Task 3: Core service single-segment Apple Live Photo pipeline

**Files:**
- Create: `LivePhotoBox.Core/Services/VideoSegmentLivePhotoService.cs`
- Test: `tests/LivePhotoBox.Core.Tests/Segments/VideoSegmentLivePhotoServiceTests.cs`

**Interfaces:**
- Consumes: `VideoSegmentSpec`/`VideoSegmentRules` (Task 1), `VideoSegmentOutputNaming` (Task 2), `NativeMediaService.TryProbeVideoAsync`/`TryEditVideoAsync`/`TryExtractVideoFrameAsync`, `HardwareService.ShouldPreferHardwareAcceleration`, `LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync`, `OutputProfile.Create`, `StructuredMergeOptions`, `MediaWorkspace.TryCreate`.
- Produces (namespace `LivePhotoBox.Services`):
  - `public sealed record VideoSegmentLivePhotoRequest { required string SourceVideoPath; required string OutputDirectory; required IReadOnlyList<VideoSegmentSpec> Segments; }`
  - `public sealed record CommittedVideoSegmentLivePhoto(int SegmentIndex, string SegmentDirectory, string ImagePath, string VideoPath, long KeyPhotoTimestampUs);`
  - `public sealed record VideoSegmentLivePhotoResult(bool IsSuccess, IReadOnlyList<CommittedVideoSegmentLivePhoto> CompletedSegments, int FailedSegmentIndex, string? ErrorMessage);`
  - `public static async Task<VideoSegmentLivePhotoResult> GenerateAsync(VideoSegmentLivePhotoRequest request, CancellationToken token = default);` (Task 4 adds an optional `IProgress<VideoSegmentProgress>? progress = null` parameter before `token`).

- [ ] **Step 1: Write failing service tests**

In `VideoSegmentLivePhotoServiceTests.cs`, include this helper (uses the existing synthetic fixture and native image-sequence encoder):

```csharp
private static async Task<string> CreateLongSourceVideoAsync(string directory, int frames = 80, int frameDurationMs = 100)
{
    Directory.CreateDirectory(directory);
    string image = TestSampleResolver.ResolveSyntheticFixture("neutral.jpg");
    string video = Path.Combine(directory, "long_source.mp4");
    var items = Enumerable.Range(0, frames)
        .Select(_ => new NativeMediaService.ImageSequenceFrameItem(image, frameDurationMs * 1000L))
        .ToList();
    var attempt = await NativeMediaService.TryEncodeImageSequenceAsync(
        video,
        new NativeMediaService.EncodeImageSequenceOptions(VideoContainer.Mp4, VideoCodec.H264, Crf: 28, PreferHardware: false),
        items, CancellationToken.None);
    Assert.True(attempt.Succeeded, attempt.Diagnostic);
    return video;
}

private static string Sha256(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}
```

Tests:

```csharp
[Fact]
public async Task GenerateAsync_SingleSegment_ProducesValidApplePair()
{
    using var ws = new TestFixtureWorkspace();
    string source = await CreateLongSourceVideoAsync(ws.RootDirectory);
    string sourceHash = Sha256(source);
    string output = Path.Combine(ws.RootDirectory, "out");

    var result = await VideoSegmentLivePhotoService.GenerateAsync(new VideoSegmentLivePhotoRequest
    {
        SourceVideoPath = source,
        OutputDirectory = output,
        Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000)]
    });

    Assert.True(result.IsSuccess);
    Assert.Equal(-1, result.FailedSegmentIndex);
    var segment = Assert.Single(result.CompletedSegments);
    Assert.Equal(0, segment.SegmentIndex);
    Assert.Equal(Path.Combine(output, "long_source_片段01"), segment.SegmentDirectory);
    Assert.Equal(Path.Combine(segment.SegmentDirectory, "long_source_片段01.jpg"), segment.ImagePath);
    Assert.Equal(Path.Combine(segment.SegmentDirectory, "long_source_片段01.MOV"), segment.VideoPath);
    Assert.True(File.Exists(segment.ImagePath));
    Assert.True(File.Exists(segment.VideoPath));
    Assert.InRange(segment.KeyPhotoTimestampUs, 900_000L, 1_100_000L);
    Assert.Equal(2, Directory.GetFiles(segment.SegmentDirectory).Length);

    var facts = await new SourceInspector().InspectAsync(segment.ImagePath, segment.VideoPath, CancellationToken.None);
    Assert.Equal(SourceProtocol.AppleLivePhoto, facts.Protocol);
    Assert.True(facts.PrimaryImage.IsPresent);
    Assert.True(facts.PrimaryImage.Width > 0);
    Assert.True(facts.MotionVideo is { IsPresent: true, ByteLength: > 0 });
    Assert.InRange(facts.MotionVideo!.DurationSeconds, 1.5, 2.6);
    Assert.InRange(facts.Timing.CoverTimestampUs, 900_000L, 1_100_000L);
    Assert.False(string.IsNullOrEmpty(facts.PairingIdentifier));
    Assert.Equal(sourceHash, Sha256(source));
}

[Fact]
public async Task GenerateAsync_RejectsMissingSourceAndInvalidRequestsBeforeWriting()
{
    using var ws = new TestFixtureWorkspace();
    string output = Path.Combine(ws.RootDirectory, "out");

    await Assert.ThrowsAsync<FileNotFoundException>(() => VideoSegmentLivePhotoService.GenerateAsync(
        new VideoSegmentLivePhotoRequest { SourceVideoPath = Path.Combine(ws.RootDirectory, "missing.mp4"),
            OutputDirectory = output, Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000)] }));

    string source = await CreateLongSourceVideoAsync(ws.RootDirectory);
    await Assert.ThrowsAsync<ArgumentException>(() => VideoSegmentLivePhotoService.GenerateAsync(
        new VideoSegmentLivePhotoRequest { SourceVideoPath = source, OutputDirectory = " ",
            Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000)] }));

    var ex = await Assert.ThrowsAsync<ArgumentException>(() => VideoSegmentLivePhotoService.GenerateAsync(
        new VideoSegmentLivePhotoRequest
        {
            SourceVideoPath = source,
            OutputDirectory = output,
            Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000), new VideoSegmentSpec(0, 2_000_000, 2_000_000)]
        }));
    Assert.Contains("CoverOutsideSegment", ex.Message);
    Assert.False(Directory.Exists(output));
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests\LivePhotoBox.Core.Tests\LivePhotoBox.Core.Tests.csproj -c Debug -p:Platform=x64 --filter "FullyQualifiedName~VideoSegmentLivePhotoServiceTests" --nologo`
Expected: FAIL to compile (`VideoSegmentLivePhotoService`, request/result types missing).

- [ ] **Step 3: Implement `VideoSegmentLivePhotoService.cs`**

Validation before processing:
- `ArgumentNullException.ThrowIfNull(request)`.
- `token.ThrowIfCancellationRequested()`.
- Source path required and `File.Exists` else `FileNotFoundException`.
- Output directory required non-blank else `ArgumentException`.
- Probe with `await NativeMediaService.TryProbeVideoAsync(fullSource, token)`. If not succeeded or `Facts` null/width 0/height 0, throw `InvalidDataException(attempt.Diagnostic ?? "Cannot probe source video.")` (if token cancelled, throw `OperationCanceledException`). Compute `sourceDurationUs = (long)Math.Round(facts.DurationSeconds * 1_000_000d, MidpointRounding.AwayFromZero)`.
- `var issues = VideoSegmentRules.Validate(request.Segments, sourceDurationUs);` if non-empty throw `ArgumentException("Invalid video segment selection: " + string.Join(", ", issues.Select(i => $"{i.SegmentIndex}:{i.Code}")))`.

Per-segment processing (sequential loop over `request.Segments`, index `i`):
1. `var workspaceAttempt = MediaWorkspace.TryCreate(token); if (workspaceAttempt.Failure is { } failure) throw new InvalidOperationException(failure.Message, failure); using var workspace = workspaceAttempt.Workspace!;` (Task 4 converts segment failures to result failure).
2. `string trimmed = Path.Combine(workspace.RootDirectory, "segment_trimmed.mov");`
   `var edit = await NativeMediaService.TryEditVideoAsync(fullSource, trimmed, new NativeMediaService.EditVideoOptions { TargetContainer = VideoContainer.Mov, TargetCodec = VideoCodec.Unknown, TrimStartUs = segment.StartUs, TrimEndUs = segment.EndUs, PreferHardware = HardwareService.ShouldPreferHardwareAcceleration() }, token);`
   If `!edit.Succeeded`: `token.ThrowIfCancellationRequested(); throw edit.Failure ?? new InvalidOperationException(edit.Diagnostic ?? "Native video trim failed.");`
3. `string cover = Path.Combine(workspace.RootDirectory, "segment_cover.jpg");`
   `var extract = await NativeMediaService.TryExtractVideoFrameAsync(fullSource, cover, ImageContainer.Jpeg, segment.CoverUs, targetFrameIndex: -1, metadataSourceImagePath: null, maxDimension: 0, quality: 95, token: token);`
   If `!extract.Succeeded`: same failure pattern ("Native cover frame extraction failed.").
4. `long segmentDurationUs = segment.EndUs - segment.StartUs; long relativeKeyUs = Math.Clamp(extract.Info!.SelectedPtsUs - segment.StartUs, 0L, Math.Max(0L, segmentDurationUs - 1L));`
5. Names: `string baseName = VideoSegmentOutputNaming.FormatSegmentBaseName(fullSource, i); string segmentDir = VideoSegmentOutputNaming.AllocateSegmentDirectory(fullOutput, baseName); var (expectedImage, expectedVideo) = VideoSegmentOutputNaming.BuildSegmentFilePaths(segmentDir);`
6. Merge:
```csharp
var profile = OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov);
var options = new LivePhotoMergeRunOptions
{
    OutputDirectory = segmentDir,
    OutputFilePath = expectedImage,
    OutputProfile = profile,
    StructuredOptions = new StructuredMergeOptions { PreservationPolicy = PreservationPolicy.BestEffort },
    OverwriteExisting = false,
    KeyPhotoTimestampUs = relativeKeyUs
};
var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
    cover, trimmed, Path.GetFileNameWithoutExtension(expectedImage), taskIndex: 0, options, token);
if (token.IsCancellationRequested || outcome.Status == ProductOperationStatus.Cancelled)
    throw new OperationCanceledException(token);
if (!outcome.HasUsableOutputs)
    throw new InvalidOperationException(string.IsNullOrWhiteSpace(outcome.Details) ? "Apple Live Photo merge failed." : outcome.Details);
```
7. Resolve committed paths: image role `TargetLivePhoto` or `PrimaryImage` else `expectedImage`; video role `MotionVideo` else `expectedVideo`; if either `!File.Exists` throw `InvalidOperationException`; add `CommittedVideoSegmentLivePhoto(i, segmentDir, image, video, relativeKeyUs)` to completed list.
8. After loop return `new VideoSegmentLivePhotoResult(true, completed, -1, null)`.

In Task 3, let exceptions from a segment propagate (no catch). Ensure workspace is disposed before returning/continuing (`using`).

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test tests\LivePhotoBox.Core.Tests\LivePhotoBox.Core.Tests.csproj -c Debug -p:Platform=x64 --filter "FullyQualifiedName~VideoSegmentLivePhotoServiceTests" --nologo`
Expected: PASS. If the Apple writer rejects the relative cover timestamp because trimmed-frame PTS do not line up with `SelectedPtsUs - StartUs`, inspect the trimmed output timing and adjust only the relative-key computation so the still-image-time falls inside an observed frame (document the mapping used in a comment); the protocol writer itself must not change.

- [ ] **Step 5: Commit**

```powershell
git add LivePhotoBox.Core/Services/VideoSegmentLivePhotoService.cs tests/LivePhotoBox.Core.Tests/Segments/VideoSegmentLivePhotoServiceTests.cs
git commit -m "feat(segments): generate Apple Live Photo pairs for a video segment"
```

---

### Task 4: Multi-segment runs, progress, stop-on-failure, cancellation, conflicts

**Files:**
- Modify: `LivePhotoBox.Core/Services/VideoSegmentLivePhotoService.cs`
- Modify: `tests/LivePhotoBox.Core.Tests/Segments/VideoSegmentLivePhotoServiceTests.cs`

**Interfaces:**
- Consumes: Task 1–3 types.
- Produces (additions in namespace `LivePhotoBox.Services`):
  - `public enum VideoSegmentProgressKind { SegmentStarted, SegmentCompleted, SegmentFailed }`
  - `public sealed record VideoSegmentProgress(int SegmentIndex, VideoSegmentProgressKind Kind, CommittedVideoSegmentLivePhoto? Result, string? ErrorMessage);`
  - Changed signature: `public static async Task<VideoSegmentLivePhotoResult> GenerateAsync(VideoSegmentLivePhotoRequest request, IProgress<VideoSegmentProgress>? progress = null, CancellationToken token = default)`.
  - Progress reported synchronously on the calling context (call `progress?.Report(...)` directly, not through `Progress<T>`), in order: `SegmentStarted(i)` → `SegmentCompleted(i, result)` or `SegmentFailed(i, errorMessage)`.

- [ ] **Step 1: write failing multi-segment tests**

Append to `VideoSegmentLivePhotoServiceTests.cs` (add a helper `private sealed class SyncProgress<T>(Action<T> callback) : IProgress<T> { public void Report(T value) => callback(value); }`):

```csharp
[Fact]
public async Task GenerateAsync_MultipleSegments_ProducesIndependentPairsWithRelativeCovers()
{
    using var ws = new TestFixtureWorkspace();
    string source = await CreateLongSourceVideoAsync(ws.RootDirectory);
    string output = Path.Combine(ws.RootDirectory, "out");

    var result = await VideoSegmentLivePhotoService.GenerateAsync(new VideoSegmentLivePhotoRequest
    {
        SourceVideoPath = source,
        OutputDirectory = output,
        Segments =
        [
            new VideoSegmentSpec(0, 2_000_000, 500_000),
            new VideoSegmentSpec(5_000_000, 8_000_000, 6_500_000)
        ]
    });

    Assert.True(result.IsSuccess);
    Assert.Equal(2, result.CompletedSegments.Count);
    Assert.Equal("long_source_片段01", Path.GetFileName(result.CompletedSegments[0].SegmentDirectory));
    Assert.Equal("long_source_片段02", Path.GetFileName(result.CompletedSegments[1].SegmentDirectory));
    Assert.InRange(result.CompletedSegments[0].KeyPhotoTimestampUs, 400_000L, 600_000L);
    Assert.InRange(result.CompletedSegments[1].KeyPhotoTimestampUs, 1_400_000L, 1_600_000L);

    var facts0 = await new SourceInspector().InspectAsync(result.CompletedSegments[0].ImagePath, result.CompletedSegments[0].VideoPath, CancellationToken.None);
    var facts1 = await new SourceInspector().InspectAsync(result.CompletedSegments[1].ImagePath, result.CompletedSegments[1].VideoPath, CancellationToken.None);
    Assert.Equal(SourceProtocol.AppleLivePhoto, facts0.Protocol);
    Assert.Equal(SourceProtocol.AppleLivePhoto, facts1.Protocol);
    Assert.NotEqual(facts0.PairingIdentifier, facts1.PairingIdentifier);
    Assert.InRange(facts0.MotionVideo!.DurationSeconds, 1.5, 2.6);
    Assert.InRange(facts1.MotionVideo!.DurationSeconds, 2.4, 3.6);
    Assert.InRange(facts0.Timing.CoverTimestampUs, 400_000L, 600_000L);
    Assert.InRange(facts1.Timing.CoverTimestampUs, 1_400_000L, 1_600_000L);
}

[Fact]
public async Task GenerateAsync_ExistingSegmentFolder_AllocatesSuffixAndKeepsExistingData()
{
    using var ws = new TestFixtureWorkspace();
    string source = await CreateLongSourceVideoAsync(ws.RootDirectory);
    string output = Path.Combine(ws.RootDirectory, "out");
    string existing = Path.Combine(output, "long_source_片段01");
    Directory.CreateDirectory(existing);
    string sentinel = Path.Combine(existing, "keep.txt");
    await File.WriteAllTextAsync(sentinel, "old");

    var result = await VideoSegmentLivePhotoService.GenerateAsync(new VideoSegmentLivePhotoRequest
    {
        SourceVideoPath = source, OutputDirectory = output,
        Segments = [new VideoSegmentSpec(0, 1_000_000, 500_000)]
    });

    Assert.True(result.IsSuccess);
    var segment = Assert.Single(result.CompletedSegments);
    Assert.Equal("long_source_片段01_2", Path.GetFileName(segment.SegmentDirectory));
    Assert.Equal(Path.Combine(segment.SegmentDirectory, "long_source_片段01_2.jpg"), segment.ImagePath);
    Assert.Equal(Path.Combine(segment.SegmentDirectory, "long_source_片段01_2.MOV"), segment.VideoPath);
    Assert.Equal("old", await File.ReadAllTextAsync(sentinel));
}

[Fact]
public async Task GenerateAsync_FailureStopsImmediatelyAndPreservesCompletedSegments()
{
    using var ws = new TestFixtureWorkspace();
    string source = await CreateLongSourceVideoAsync(ws.RootDirectory);
    string output = Path.Combine(ws.RootDirectory, "out");
    var events = new List<VideoSegmentProgress>();
    var progress = new SyncProgress<VideoSegmentProgress>(p =>
    {
        events.Add(p);
        if (p.Kind == VideoSegmentProgressKind.SegmentCompleted && p.SegmentIndex == 0)
            File.Delete(source);
    });

    var result = await VideoSegmentLivePhotoService.GenerateAsync(new VideoSegmentLivePhotoRequest
    {
        SourceVideoPath = source, OutputDirectory = output,
        Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000), new VideoSegmentSpec(3_000_000, 5_000_000, 4_000_000)]
    }, progress);

    Assert.False(result.IsSuccess);
    Assert.Equal(1, result.FailedSegmentIndex);
    Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    var completed = Assert.Single(result.CompletedSegments);
    Assert.Equal(0, completed.SegmentIndex);
    Assert.True(File.Exists(completed.ImagePath));
    Assert.True(File.Exists(completed.VideoPath));
    Assert.Empty(Directory.GetDirectories(output, "*_片段02*"));
    Assert.Equal(
        new[] { VideoSegmentProgressKind.SegmentStarted, VideoSegmentProgressKind.SegmentCompleted,
                VideoSegmentProgressKind.SegmentStarted, VideoSegmentProgressKind.SegmentFailed },
        events.Select(e => e.Kind).ToArray());
}

[Fact]
public async Task GenerateAsync_CancellationAfterFirstSegment_ThrowsAndKeepsCompletedSegment()
{
    using var ws = new TestFixtureWorkspace();
    string source = await CreateLongSourceVideoAsync(ws.RootDirectory);
    string output = Path.Combine(ws.RootDirectory, "out");
    using var cts = new CancellationTokenSource();
    var progress = new SyncProgress<VideoSegmentProgress>(p =>
    {
        if (p.Kind == VideoSegmentProgressKind.SegmentCompleted && p.SegmentIndex == 0)
            cts.Cancel();
    });

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VideoSegmentLivePhotoService.GenerateAsync(
        new VideoSegmentLivePhotoRequest
        {
            SourceVideoPath = source, OutputDirectory = output,
            Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000), new VideoSegmentSpec(3_000_000, 5_000_000, 4_000_000)]
        }, progress, cts.Token));

    Assert.Equal(new[] { "long_source_片段01" },
        Directory.GetDirectories(output).Select(p => Path.GetFileName(p)!).ToArray());
    Assert.Equal(2, Directory.GetFiles(Path.Combine(output, "long_source_片段01")).Length);
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests\LivePhotoBox.Core.Tests\LivePhotoBox.Core.Tests.csproj -c Debug -p:Platform=x64 --filter "FullyQualifiedName~VideoSegmentLivePhotoServiceTests" --nologo`
Expected: FAIL — tests using `progress` do not compile, and failure/cancellation tests throw instead of returning/preserving in Task 3 code.

- [ ] **Step 3: Implement progress, per-segment failure capture, cancellation**

- Add the progress enum/record and new `GenerateAsync` signature (`progress` optional before `token`).
- Inside the loop before each segment: `token.ThrowIfCancellationRequested(); progress?.Report(new VideoSegmentProgress(i, VideoSegmentProgressKind.SegmentStarted, null, null));`
- Wrap the body of each segment (workspace creation through committed path resolution) in:
```csharp
try { /* segment pipeline; on success add completed & report SegmentCompleted(i, committed, null) */ }
catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
catch (Exception ex)
{
    if (token.IsCancellationRequested) throw new OperationCanceledException(token);
    string message = ex.Message;
    progress?.Report(new VideoSegmentProgress(i, VideoSegmentProgressKind.SegmentFailed, null, message));
    return new VideoSegmentLivePhotoResult(false, completed, i, message);
}
```
- When a native attempt fails, check `token.ThrowIfCancellationRequested()` first (so user cancellation surfaces as `OperationCanceledException`), otherwise throw with diagnostic/failure message to be caught as segment failure.
- Do not create the segment output folder before the merge call (merge pipeline creates it at publication); on failure no partial folder should remain.
- Add `token.ThrowIfCancellationRequested()` after the merge publishes; if cancellation arrived during the last segment, either treat as cancelled and keep published files or stop before reporting completed — ensure cancellation test passes (cancel is observed before starting segment 2).
- Task 3 single-segment tests must still pass unchanged.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test tests\LivePhotoBox.Core.Tests\LivePhotoBox.Core.Tests.csproj -c Debug -p:Platform=x64 --filter "FullyQualifiedName~VideoSegment" --nologo`
Expected: PASS for all segment tests (Task 1–4).

- [ ] **Step 5: Commit**

```powershell
git add LivePhotoBox.Core/Services/VideoSegmentLivePhotoService.cs tests/LivePhotoBox.Core.Tests/Segments/VideoSegmentLivePhotoServiceTests.cs
git commit -m "feat(segments): handle multi-segment runs, failures, cancellation and progress"
```

---

### Task 5: GUI view model, item models, and localized strings

**Files:**
- Create: `LivePhotoBox/ViewModels/SegmentItemViewModel.cs`
- Create: `LivePhotoBox/ViewModels/SegmentViewModel.cs`
- Modify: `LivePhotoBox/Assets/Strings/en-US.json`
- Modify: `LivePhotoBox/Assets/Strings/zh-Hans.json`

**Interfaces:**
- Consumes: `VideoSegmentSpec`, `VideoSegmentRules`, `VideoSegmentTimecode`, `VideoSegmentLivePhotoService`, `VideoSegmentLivePhotoRequest`, `VideoSegmentLivePhotoResult`, `CommittedVideoSegmentLivePhoto`, `VideoSegmentProgress`, `VideoSegmentProgressKind` (Tasks 1–4); `BatchWorkViewModelBase`; `NativeMediaService.TryProbeVideoAsync` (internal, visible to `LivePhotoBox`); `NativeMediaFrameExtractor` (`LivePhotoBox.Media.NativeVideoFrameExtractor`); `MediaImageDecoder` not needed; `LocalizationService`, `ResourceService`, `FilePickerService`, `IDialogService`, `INotificationService`, `IUiDispatcher`, `CallbackProgress<T>` (Core `LivePhotoBox.Services`).
- Produces:
  - `public enum SegmentItemState { Pending, Processing, Completed, Failed }`
  - `public sealed partial class SegmentItemViewModel : ObservableObject` with `int DisplayIndex`, `string IndexText`, `string StartText`, `string EndText`, `string CoverText`, `string ErrorMessage`, `bool HasError`, `SegmentItemState State`, `string StatusText`, `string? OutputDirectory`, `event Action<SegmentItemViewModel>? Changed`, `void RefreshLocalizedState()`, `void SetState(SegmentItemState state, string? outputDirectory = null)`, `void SetError(string? message)`.
  - `public sealed record SegmentThumbnailItem(long PtsUs, WriteableBitmap Bitmap) { public string TimeLabel => VideoSegmentTimecode.Format(PtsUs); }`
  - `public sealed partial class SegmentViewModel : BatchWorkViewModelBase` with public properties `ObservableCollection<SegmentItemViewModel> Segments`, `ObservableCollection<SegmentThumbnailItem> TimelineThumbnails`, `SourceVideoPath`, `OutputDirectory`, `SourceDurationUs`, `VideoInfoText`, `IsVideoLoaded`, `IsProbingVideo`, `SelectedSegment`, `CoverPreview` (`Bitmap?`), `HasCoverPreview`, `HasNoCoverPreview`, `HasTimelineThumbnails`, `HasNoTimelineThumbnails`, `HasValidationErrors`, `ValidationSummary`, `CanEditInputs`, overrides `ActionBtnText`, `IsProcessingAllowed`; public methods `Task SetSourceVideoAsync(string path)`, `Task CommitSourcePathAsync()`, `void AddSegment()`, `void RemoveSegment(SegmentItemViewModel item)`, `void SetSelectedCover(long ptsUs)`, `void Validate()`, `Task ToggleProcessingAsync()`, `Task OpenOutputFolderAsync()`, `void CancelPreviewLoads()`, `void RefreshLocalization()`.
  - JSON keys (exact, with suffix): `Nav_Segment.Content`, `SegmentPage_Title.Text`, `SegmentPage_Subtitle.Text`, `SegmentPage_SourceVideoLabel.Text`, `SegmentPage_BrowseBtn.Content`, `SegmentPage_OutputDirLabel.Text`, `SegmentPage_SegmentsLabel.Text`, `SegmentPage_AddSegmentBtn.Content`, `SegmentPage_RemoveSegmentBtn.Content`, `SegmentPage_StartLabel.Text`, `SegmentPage_EndLabel.Text`, `SegmentPage_CoverLabel.Text`, `SegmentPage_TimeHint.Text`, `SegmentPage_PreviewTitle.Text`, `SegmentPage_PreviewPlaceholder.Text`, `SegmentPage_ThumbnailsTitle.Text`, `SegmentPage_TimelineEmpty.Text`, `SegmentPage_ActionBtn.Text`, `SegmentPage_OpenOutputBtn.Content`, `SegmentPage_Status_Ready.Text`, `SegmentPage_Status_Probing.Text`, `SegmentPage_Status_Running.Text`, `SegmentPage_Status_Cancelling.Text`, `SegmentPage_Status_Done.Text`, `SegmentPage_Status_Failed.Text`, `SegmentPage_Status_Cancelled.Text`, `SegmentPage_Status_FailedGeneric.Text`, `SegmentPage_VideoInfo.Text`, `SegmentPage_Msg_NoOutputFolderTitle.Text`, `SegmentPage_Msg_NoOutputFolder.Text`, `SegmentPage_Msg_ProbeFailedTitle.Text`, `SegmentPage_Msg_ProbeFailedFormat.Text`, `SegmentPage_Msg_FailedTitle.Text`, `SegmentPage_Msg_FailedFormat.Text`, `SegmentPage_Validation_NoSegments.Text`, `SegmentPage_Validation_VideoTooShort.Text`, `SegmentPage_Validation_InvalidTime.Text`, `SegmentPage_Validation_NegativeStart.Text`, `SegmentPage_Validation_EndNotAfterStart.Text`, `SegmentPage_Validation_DurationTooShort.Text`, `SegmentPage_Validation_DurationTooLong.Text`, `SegmentPage_Validation_BeyondSourceDuration.Text`, `SegmentPage_Validation_CoverOutsideSegment.Text`, `SegmentPage_ItemState_Pending.Text`, `SegmentPage_ItemState_Processing.Text`, `SegmentPage_ItemState_Completed.Text`, `SegmentPage_ItemState_Failed.Text`.

- [ ] **Step 1: Add localization strings**

Add every key above to both JSON files (keep alphabetical placement and UTF-8 encoding). Example copy:
- EN: `Nav_Segment.Content`: "Video to Live Photo"; `SegmentPage_Title.Text`: "Video to Live Photo"; `SegmentPage_Subtitle.Text`: "Pick segments from one long video and generate Apple Live Photos (JPG + MOV)."; `SegmentPage_ActionBtn.Text`: "Generate Live Photos"; `SegmentPage_Status_Running.Text`: "Generating segment {0} of {1}..."; `SegmentPage_Status_Done.Text`: "Generated {0} Live Photo(s)."; `SegmentPage_Status_Failed.Text`: "Segment {0} failed: {1}"; `SegmentPage_VideoInfo.Text`: "{0} · {1} × {2} · {3:0.##} fps"; `SegmentPage_Msg_FailedFormat.Text`: "Segment {0} failed: {1}"; `SegmentPage_Msg_ProbeFailedFormat.Text`: "Failed to open the selected video: {0}"; `SegmentPage_Status_FailedGeneric.Text`: "Generation failed: {0}".
- ZH: `Nav_Segment.Content`: "视频转实况照片"; `SegmentPage_Title.Text`: "视频转实况照片"; `SegmentPage_Subtitle.Text`: "从单个长视频中选取片段，批量生成 Apple 实况照片（JPG + MOV）。"; `SegmentPage_ActionBtn.Text`: "生成实况照片"; `SegmentPage_Status_Running.Text`: "正在生成第 {0}/{1} 个片段..."; `SegmentPage_Status_Done.Text`: "已生成 {0} 张实况照片。"; `SegmentPage_Status_Failed.Text`: "第 {0} 个片段失败：{1}"; other keys mirror the English meanings listed in Interfaces/Review Focus (labels 源视频/输出文件夹/片段/添加片段/移除/开始/结束/封面/封面预览/缩略图/打开输出文件夹/待生成/处理中/已完成/失败; validation texts per issue).

- [ ] **Step 2: Implement `SegmentItemViewModel.cs`**

- `SegmentItemViewModel` constructor takes `VideoSegmentSpec? initial = null`. `StartText`/`EndText`/`CoverText` default to `VideoSegmentTimecode.Format(...)` values when initial provided, else empty strings. Setters raise `PropertyChanged`, invoke `Changed?.Invoke(this)` only when value actually changes.
- `SetError` sets `ErrorMessage` and notifies `HasError`; `SetState` updates `State`, `OutputDirectory` and `StatusText = ResourceService.GetString($"SegmentPage_ItemState_{state}.Text")`; `RefreshLocalizedState()` re-evaluates `StatusText` from `State`.
- `SegmentThumbnailItem` record with convenience `TimeLabel`.

- [ ] **Step 3: Implement `SegmentViewModel.cs`**

Constructor mirrors `SplitViewModel` DI parameters and calls base; initializes status `SetStatus("SegmentPage_Status_Ready.Text")`, subscribes `LocalizationService.Instance.LanguageChanged += OnLanguageChanged`.

State and commands:
- `SelectedSegment` change → call `RefreshCoverPreviewAsync()`; `OnSegmentChanged(item)` → `Validate()`; if `item == SelectedSegment` refresh cover preview when its cover parses. `OnOutputDirectoryChanged` raises `IsProcessingAllowed` (and `ActionBtnText` if needed); `HasCoverPreview`/`HasTimelineThumbnails` setters or partial change hooks raise `HasNoCoverPreview`/`HasNoTimelineThumbnails`.
- `Validate()`:
  - If `!IsVideoLoaded` or `SourceDurationUs <= 0`: clear item errors; set `HasValidationErrors = Segments.Count == 0`, summary `SegmentPage_Validation_NoSegments.Text` when empty; return.
  - Parse each row with `VideoSegmentTimecode.TryParseUs`; record parse failures per row (`SegmentPage_Validation_InvalidTime.Text`). If all parsed, run `VideoSegmentRules.Validate(specs, SourceDurationUs)` and map each `VideoSegmentIssueCode` to `SegmentPage_Validation_<Code>.Text` (for `NoSegments` use global summary). Set each row error via `SetError`; rows with no issue get null.
  - Global `ValidationSummary` = first row error, else if `SourceDurationUs < VideoSegmentRules.MinDurationUs` use `SegmentPage_Validation_VideoTooShort.Text`, else if no errors and `Segments.Count == 0` use `SegmentPage_Validation_NoSegments.Text`, else empty. `HasValidationErrors = !string.IsNullOrEmpty(ValidationSummary) || any row error`. Notify `IsProcessingAllowed`.
- `SetSourceVideoAsync(path)`:
  - Ignore empty path or processing; cancel pending previews; clear thumbnail/cover bitmaps and collections; clear rows; reset `IsVideoLoaded=false`; set `IsProbingVideo=true`, status probing.
  - `fullPath = Path.GetFullPath(path)`; if `!File.Exists(fullPath)` → show probe-failed dialog with diagnostic `File not found`; reset status ready; return.
  - `var attempt = await NativeMediaService.TryProbeVideoAsync(fullPath, token)`; if failed or facts invalid (width/height 0 or duration ≤ 0): show `DialogService.ShowInfoAsync(ResourceService.GetString("SegmentPage_Msg_ProbeFailedTitle.Text"), ResourceService.Format("SegmentPage_Msg_ProbeFailedFormat.Text", attempt.Diagnostic ?? fullPath), ResourceService.GetString("Msg_GotIt"))`, reset status ready, return.
  - Set `SourceVideoPath = fullPath`, `SourceDurationUs = round(facts.DurationSeconds * 1e6)`, `IsVideoLoaded = true`, `VideoInfoText = ResourceService.Format("SegmentPage_VideoInfo.Text", VideoSegmentTimecode.Format(SourceDurationUs), facts.Width, facts.Height, facts.Fps)`; if `OutputDirectory` blank set to `Path.Combine(Path.GetDirectoryName(fullPath)!, "LivePhotoSegments")`.
  - Add default segment via `VideoSegmentRules.CreateDefault(SourceDurationUs, 0)` if not null; select first; `Validate()`; start `LoadThumbnailsAsync(fullPath, SourceDurationUs, version)` (fire-and-forget safe with try/catch; tokens cancelled on new source/detach) and `RefreshCoverPreviewAsync()`. `finally IsProbingVideo=false`, notify `CanEditInputs`/`IsProcessingAllowed`.
- `CommitSourcePathAsync()`: if not processing/probing, await `SetSourceVideoAsync(SourceVideoPath)` when path non-empty (used by path TextBox LostFocus).
- `AddSegment()`: requires `IsVideoLoaded`; preferred start = last segment `EndUs` if any else 0; call `VideoSegmentRules.CreateDefault(SourceDurationUs, preferredStart)`; if null return; add row with `DisplayIndex = Segments.Count + 1`, subscribe `Changed`, select it, `Validate()`.
- `RemoveSegment(item)`: guard processing; unsubscribe, remove, renumber remaining (set `DisplayIndex = index + 1`), validate, refresh selection/preview (select nearest/first or null).
- `SetSelectedCover(ptsUs)`: if `SelectedSegment` null select first row if any; set `SelectedSegment.CoverText = VideoSegmentTimecode.Format(ptsUs)` (setter triggers validate/preview).
- Thumbnail load: `await Task.Run(() => NativeVideoFrameExtractor.ExtractFrameBatchBgra32(path, 0, durationUs, 160, 12, ct), ct)`; on UI thread if version current replace `TimelineThumbnails` with sorted items (`PtsUs`, bitmap), dispose old bitmaps, `HasTimelineThumbnails = count > 0`.
- Cover preview load: capture `(videoPath, coverUs, version, cts)`; `await Task.Run(() => NativeVideoFrameExtractor.TryExtractFrameBgra32(videoPath, coverUs, -1, 720, exactSeek: true, ct), ct)`; on UI thread if version current dispose old `CoverPreview` and set new bitmap; `HasCoverPreview = CoverPreview != null`; null result clears preview.
- `ToggleProcessingAsync()`:
  - If `IsProcessing`: `CancelProcessing(); SetStatus("SegmentPage_Status_Cancelling.Text"); return;`
  - Return if `!IsVideoLoaded` or `IsProbingVideo`; `Validate()`; if `HasValidationErrors` return.
  - If `string.IsNullOrWhiteSpace(OutputDirectory)`: `await DialogService.ShowInfoAsync(ResourceService.GetString("SegmentPage_Msg_NoOutputFolderTitle.Text"), ResourceService.GetString("SegmentPage_Msg_NoOutputFolder.Text"), ResourceService.GetString("Msg_GotIt")); return;`
  - If `BatchWorkCoordinator.Instance.IsAnyOtherWorkbenchProcessing(this)`: `await ShowOtherPageProcessingDialogAsync(); return;`
  - Snapshot specs (skip unless all rows parse; `Validate` guarantees), `_cancelledByUser = false; InitializeRunState();` reset per-row states to Pending/output null, clear item errors; `_runCompleted` list; `Progress=0; ProgressText=$"0/{specs.Count}"`; stopwatch restart; `SetStatus("SegmentPage_Status_Running.Text", 1, specs.Count)`.
  - `var progress = new CallbackProgress<VideoSegmentProgress>(p => UiDispatcher.Post(() => ApplyProgress(p, specs.Count)));` (or custom `IProgress<VideoSegmentProgress>` posting directly) and `await VideoSegmentLivePhotoService.GenerateAsync(request, progress, GetProcessingToken())`.
  - `ApplyProgress(p)`: `SegmentStarted` → row state Processing, status running with `p.SegmentIndex + 1`; `SegmentCompleted` → row state Completed + `OutputDirectory = p.Result!.SegmentDirectory`, add result to `_runCompleted` if not duplicate, set `Progress = 100.0 * _runCompleted.Count / total`, `ProgressText = $"{_runCompleted.Count}/{total}"`; `SegmentFailed` → row state Failed + `SetError(p.ErrorMessage)`.
  - On result: if `IsSuccess`: `Progress=100`, `ProgressText=$"{count}/{count}"`, `SetStatus("SegmentPage_Status_Done.Text", result.CompletedSegments.Count)`, mark rows completed using result list, `NotificationService.ShowBatchCompleted("LivePhotoBox", result.CompletedSegments.Count, 0, _runStopwatch.Elapsed.TotalSeconds, OutputDirectory)`. Else: mark failed row state Failed/error, ensure completed rows marked, `SetStatus("SegmentPage_Status_Failed.Text", result.FailedSegmentIndex + 1, result.ErrorMessage ?? string.Empty)`, `NotificationService.ShowBatchCompleted("LivePhotoBox", result.CompletedSegments.Count, 1, elapsed, OutputDirectory)`, `await DialogService.ShowInfoAsync(ResourceService.GetString("SegmentPage_Msg_FailedTitle.Text"), ResourceService.Format("SegmentPage_Msg_FailedFormat.Text", result.FailedSegmentIndex + 1, result.ErrorMessage ?? string.Empty), ResourceService.GetString("Msg_GotIt"))`.
  - `catch (OperationCanceledException)`: SetStatus("SegmentPage_Status_Cancelled.Text"); mark row in Processing/Pending back to Pending (completed rows keep Completed); show notification with completed count? optional; do not abort without finalize.
  - `catch (Exception ex)`: SetStatus("SegmentPage_Status_FailedGeneric.Text", ex.Message); `NotificationService.ShowBatchCompleted("LivePhotoBox", _runCompleted.Count, 1, elapsed, OutputDirectory)`; show info dialog with failure format using `0`? Use generic message dialog title `SegmentPage_Msg_FailedTitle.Text` and `ResourceService.Format("SegmentPage_Status_FailedGeneric.Text", ex.Message)`.
  - `finally`: `_runStopwatch.Stop(); FinalizeRunState(); OnPropertyChanged(nameof(IsProcessingAllowed)); OnPropertyChanged(nameof(CanEditInputs)); OnPropertyChanged(nameof(ActionBtnText));`.
- `ActionBtnText` override: processing → `(_cancelledByUser ? ResourceService.GetString("Btn_Stopping") : ResourceService.GetString("Btn_Stop"))`; else `ResourceService.GetString("SegmentPage_ActionBtn.Text")`.
- `IsProcessingAllowed` override as described; `CanEditInputs => !IsProcessing && !IsProbingVideo && !BatchWorkCoordinator.Instance.IsClosing`.
- Override `OnPropertyChanged` to notify `CanEditInputs`/`IsProcessingAllowed` when `IsProcessing`/`IsProbingVideo`/`HasValidationErrors`/`OutputDirectory` changes as needed.
- Implement base abstract hooks as no-ops except `ProcessingStatusKey => "SegmentPage_Status_Running.Text"`; `OnClearState()` clears previews/thumbnails/segments and resets validation; `ResetScanResults()` no-op.
- `OpenOutputFolderAsync()`: if `Directory.Exists(OutputDirectory)` call `FilePickerService.OpenFolderInExplorer(OutputDirectory)`; return completed task.
- `CancelPreviewLoads()`: cancel preview/thumbnail CTS and bump versions (do not clear existing bitmaps).
- `RefreshLocalization()`/`OnLanguageChanged`: post to UI, refresh status via current state? simplest: call `RefreshLocalizedState()` on rows, `OnPropertyChanged(nameof(ActionBtnText))`, `Validate()` so validation summary re-renders in new language.

- [ ] **Step 4: Build GUI to verify compilation**

Run: `dotnet build LivePhotoBox\LivePhotoBox.csproj -c Debug -p:Platform=x64 --nologo`
Expected: build succeeds with 0 errors.

- [ ] **Step 5: Commit**

```powershell
git add LivePhotoBox/ViewModels/SegmentItemViewModel.cs LivePhotoBox/ViewModels/SegmentViewModel.cs LivePhotoBox/Assets/Strings/en-US.json LivePhotoBox/Assets/Strings/zh-Hans.json
git commit -m "feat(segments): add segment generation view model and localized strings"
```

---

### Task 6: Segment page, sidebar navigation, and smoke verification

**Files:**
- Create: `LivePhotoBox/Views/SegmentPage.axaml`
- Create: `LivePhotoBox/Views/SegmentPage.axaml.cs`
- Modify: `LivePhotoBox/Views/MainWindow.axaml`
- Modify: `LivePhotoBox/Views/MainWindow.axaml.cs`
- Modify: `LivePhotoBox/Controls/LpbIcons.cs`

**Interfaces:**
- Consumes: `SegmentViewModel`, `SegmentItemViewModel`, `SegmentThumbnailItem` (Task 5); `IFilePickerService`; `ResourceService`; `FilePickerFileType`.
- Produces: sidebar tag `"Segment"` opening `SegmentPage`; page `ViewModel` property of type `SegmentViewModel`; `LpbIcons.Segment = Symbol.Video`.

- [ ] **Step 1: Add navigation item and icon**

- In `LpbIcons.cs`: `public const Symbol Segment = Symbol.Video;`
- In `MainWindow.axaml`, after `NavSplitItem`: add `FANavigationViewItem` `x:Name="NavSegmentItem"` `Tag="Segment"` `Content="{loc:Loc Nav_Segment.Content}"` with `SymbolIconSource Symbol="{x:Static ctrl:LpbIcons.Segment}" FontSize="16"`.
- In `MainWindow.axaml.cs`: add `private SegmentPage? _segmentPage;`; switch case `"Segment" => GetOrCreateSegmentPage(),` in `ShowPageForTag`; add getter:
```csharp
private SegmentPage GetOrCreateSegmentPage()
{
    if (_segmentPage == null)
        _segmentPage = new SegmentPage();
    return _segmentPage;
}
```
No extra event hookup unless the page raises events (it does not).

- [ ] **Step 2: Create `SegmentPage.axaml.cs`**

- Constructor: `InitializeComponent(); ViewModel = new SegmentViewModel(); DataContext = ViewModel; DetachedFromVisualTree += (_, _) => ViewModel.CancelPreviewLoads();`
- `public SegmentViewModel ViewModel { get; }` (or field like SplitPage).
- Handlers (wired in XAML):
  - `OnBrowseSourceClicked`: `PickFileAsync(ResourceService.GetString("SegmentPage_SourceVideoLabel.Text"), [new FilePickerFileType("Video") { Patterns = ["*.mp4", "*.mov", "*.m4v"] }])`; if non-empty `await ViewModel.SetSourceVideoAsync(path)`.
  - `OnSourcePathLostFocus`: `await ViewModel.CommitSourcePathAsync()`.
  - `OnBrowseOutputClicked`: `PickFolderAsync(ResourceService.GetString("SegmentPage_OutputDirLabel.Text"))`; if non-empty set `ViewModel.OutputDirectory = folder; ViewModel.Validate();`.
  - `OnAddSegmentClicked`: `ViewModel.AddSegment()`.
  - `OnRemoveSegmentClicked`: `if ((sender as Control)?.DataContext is SegmentItemViewModel item) ViewModel.RemoveSegment(item);`
  - `OnThumbnailClicked`: same DataContext cast to `SegmentThumbnailItem`, call `ViewModel.SetSelectedCover(item.PtsUs)`.
  - `OnActionClicked`: `await ViewModel.ToggleProcessingAsync()`.
  - `OnOpenOutputClicked`: `await ViewModel.OpenOutputFolderAsync()`.

- [ ] **Step 3: Create `SegmentPage.axaml`**

`x:DataType="vm:SegmentViewModel"`, namespaces for `loc`, `ic`, `vm`, `controls`. Layout:
- `Grid RowDefinitions="Auto,*,Auto"` with margin 12,8,12,10 and RowSpacing 8.
- Row 0: header `Border Classes="lpb-card"` with `SymbolIcon Symbol="{x:Static controls:LpbIcons.Segment}"`, title `SegmentPage_Title.Text` (`lpb-workspace-title`), subtitle `SegmentPage_Subtitle.Text` (`lpb-workspace-subtitle`).
- Row 1: `Grid ColumnDefinitions="380,*" ColumnSpacing="12"`:
  - Left `ScrollViewer` containing `StackPanel Spacing="10"`:
    - Source video label + Grid with TextBox (`Text="{Binding SourceVideoPath, Mode=TwoWay}"`, `LostFocus="OnSourcePathLostFocus"`, `IsEnabled="{Binding CanEditInputs}"`) + Browse button (`Click="OnBrowseSourceClicked"`, `IsEnabled="{Binding CanEditInputs}"`, Content `SegmentPage_BrowseBtn.Content`). Video info TextBlock bound `VideoInfoText`.
    - Output folder label + Grid with TextBox (`Text="{Binding OutputDirectory, Mode=TwoWay}"`, `IsEnabled="{Binding CanEditInputs}"`, PlaceholderText `SegmentPage_OutputDirLabel.Text`) + Browse button (`OnBrowseOutputClicked`). Open output button (`OnOpenOutputClicked`, Content `SegmentPage_OpenOutputBtn.Content`, enabled when `!string.IsNullOrWhiteSpace(OutputDirectory)`? use `IsEnabled="{Binding CanEditInputs}"` and code checks).
    - Segments header Grid: label `SegmentPage_SegmentsLabel.Text` + Add button (`OnAddSegmentClicked`, Content `SegmentPage_AddSegmentBtn.Content`, `IsEnabled="{Binding CanEditInputs}"`). Time hint TextBlock `SegmentPage_TimeHint.Text` (`lpb-muted`).
    - `ListBox ItemsSource="{Binding Segments}" SelectedItem="{Binding SelectedSegment, Mode=TwoWay}" IsEnabled="{Binding CanEditInputs}"` with `DataTemplate x:DataType="vm:SegmentItemViewModel"`:
      - card `Border Classes="lpb-card" Padding="8"` with Grid rows: header row (index `IndexText`, status `StatusText`, Remove button `OnRemoveSegmentClicked` Content `SegmentPage_RemoveSegmentBtn.Content`), three TextBox row for Start/End/Cover (`Text="{Binding StartText, Mode=TwoWay}"`, etc.) with labels, error TextBlock `Text="{Binding ErrorMessage}"` `IsVisible="{Binding HasError}"` Foreground `{DynamicResource LpbDangerBrush}`, output path TextBlock `Text="{Binding OutputDirectory}"` visible when non-empty? Optional.
    - Validation summary TextBlock `Text="{Binding ValidationSummary}"` `IsVisible="{Binding HasValidationErrors}"` Foreground `{DynamicResource LpbDangerBrush}` TextWrapping Wrap.
  - Right `Grid RowDefinitions="Auto,Auto,*"` in a `Border Classes="lpb-card" Padding="12"`:
    - Label `SegmentPage_PreviewTitle.Text`.
    - `Image Source="{Binding CoverPreview}" MaxHeight="320" Stretch="Uniform" IsVisible="{Binding HasCoverPreview}"` + placeholder TextBlock `SegmentPage_PreviewPlaceholder.Text` bound `IsVisible="{Binding HasNoCoverPreview}"`.
    - `SegmentPage_ThumbnailsTitle.Text`; `ScrollViewer HorizontalScrollBarVisibility="Auto"` with `ItemsControl ItemsSource="{Binding TimelineThumbnails}"` and horizontal `StackPanel Orientation="Horizontal" Spacing="6"`; item template (`DataTemplate x:DataType="vm:SegmentThumbnailItem"`): `Button Click="OnThumbnailClicked" Padding="0" Background="Transparent" BorderThickness="0"` containing StackPanel with `Image Source="{Binding Bitmap}" Height="64" Stretch="UniformToFill"` and `TextBlock Text="{Binding TimeLabel}"`. Empty placeholder TextBlock `SegmentPage_TimelineEmpty.Text` visible when `HasNoTimelineThumbnails`.
- Row 2 footer `Border Classes="lpb-card" Padding="12,8"`: Grid columns left status text `Text="{Binding Status}"`, middle `ProgressBar Minimum="0" Maximum="100" Value="{Binding Progress}"` + `TextBlock Text="{Binding ProgressText}"`, right primary Button Classes binding (`lpb-btn-accent` when not processing, `lpb-btn-danger` when processing) `Click="OnActionClicked"` `IsEnabled="{Binding IsProcessingAllowed}"` Content `{Binding ActionBtnText}`. (For button classes use style like SplitPage: base `lpb-btn` plus trigger `Classes.lpb-btn-danger="{Binding IsProcessing}"` and `Classes.lpb-btn-accent="{Binding IsNotProcessing}"`; copy SplitPage's pattern.)
- Ensure no missing localized keys; compiled bindings require `x:DataType` on page and item DataTemplate (`vm:SegmentThumbnailItem` for the thumbnail template).

- [ ] **Step 4: Build full solution**

Run: `pwsh scripts\verify.ps1 -Scope Build -Configuration Debug`
Expected: solution builds with 0 errors (native, Core, GUI, CLI, tests).

- [ ] **Step 5: Run targeted Core tests**

Run: `dotnet test tests\LivePhotoBox.Core.Tests\LivePhotoBox.Core.Tests.csproj -c Debug -p:Platform=x64 --filter "FullyQualifiedName~VideoSegment" --nologo`
Expected: PASS.

- [ ] **Step 6: Manual GUI smoke test**

Make sure no installed instance of Live Photo Box is running (single-instance app). Launch the debug build (`LivePhotoBox\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\LivePhotoBox.exe` or launch from `dotnet run --project LivePhotoBox\LivePhotoBox.csproj -c Debug`). Verify:
1. Sidebar shows "视频转实况照片" / "Video to Live Photo"; clicking opens the page.
2. Pick a long video (≥ 6 s): probe info shows duration/resolution/fps; default segment appears (`00:00.000`–`00:03.000`, cover `00:01.500`); thumbnails load; cover preview shows the selected segment's frame.
3. Edit segment times (valid), add/remove segments, click a thumbnail to set cover; preview updates. Enter invalid values (e.g., duration `0.5`, cover outside segment): localized red validation appears and action button disables; fix values to re-enable.
4. Pick output folder; click Generate: status/progress update; button switches to Stop; on completion each folder `{源视频名}_片段01\...jpg/.MOV` exists and contains no leftover temp files. Open output folder works. Re-run into same output produces `_2` folders.
5. Run with ≥ 2 segments and cancel mid-run: completed segment files remain, status shows cancelled, UI returns to editable/idle after cancellation completes.
6. Mid-run failure behavior is covered deterministically by the Task 4 Core test (source removed after segment 1 completes → failed index reported, completed pair preserved, no folder for failed segment); in the GUI, `SegmentPage_Status_Failed.Text` / the failure dialog path is wired to the same result fields.
7. Switch language in Settings between Chinese and English: navigation/title/labels refresh; VM-generated statuses/errors render in the new language.
8. While processing, close the window: app asks for confirmation and stops/drains work if confirmed.

- [ ] **Step 7: Commit**

```powershell
git add LivePhotoBox/Views/SegmentPage.axaml LivePhotoBox/Views/SegmentPage.axaml.cs LivePhotoBox/Views/MainWindow.axaml LivePhotoBox/Views/MainWindow.axaml.cs LivePhotoBox/Controls/LpbIcons.cs
git commit -m "feat(segments): add Video to Live Photo page and sidebar entry"
```
