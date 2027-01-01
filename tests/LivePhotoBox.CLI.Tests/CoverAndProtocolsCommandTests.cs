using System.Buffers.Binary;
using System.CommandLine;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using LivePhotoBox.Cli.Commands;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using Xunit;

namespace LivePhotoBox.Cli.Tests;

// ==================== Merged from CoverCommandTests.cs ====================

[Collection("cli-log")]
public sealed class CoverCommandTests
{
    [Fact]
    public async Task KeyphotoAlias_ResolvesToCoverCommand()
    {
        RootCommand root = new() { CoverCommand.Create() };

        CliResult result = await CliTestHost.RunAsync(root, "keyphoto", "--help");

        Assert.Equal(0, result.ExitCode);
        string help = result.StdOut + result.StdErr;
        Assert.Contains("Change the cover frame", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cover <files>", help, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(-1L, 0, 0, -1)]
    [InlineData(-1L, 0, 75, -1)]
    [InlineData(0L, 0, 0, -1)]
    [InlineData(1_332_432L, 0, 0, -1)]
    [InlineData(0L, -1, 75, -1)]
    [InlineData(0L, 0, 75, 0)]
    [InlineData(1_366_423L, 41, 75, 41)]
    public void ResolveReportedCoverFrameIndex_RequiresResolvedTimestampAndTotalFrames(
        long coverTimestampUs,
        int coverFrameIndex,
        int totalFrames,
        int expected)
    {
        var timing = new TimingFacts
        {
            CoverTimestampUs = coverTimestampUs,
            CoverFrameIndex = coverFrameIndex,
            TotalFrames = totalFrames
        };

        Assert.Equal(expected, CoverCommand.ResolveReportedCoverFrameIndex(timing));
    }

    [Fact]
    public async Task CoverInspect_UnresolvedCoverTimestampMinusOne_ReportsUnspecifiedInTextAndJson()
    {
        string dir = CliTestHost.CreateTempDir("lpb_test_cover_unresolved_");
        try
        {
            string fixtureMp4 = FindSyntheticFixture("bframes-silent-cfr.mp4");
            byte[] mp4Bytes = await File.ReadAllBytesAsync(fixtureMp4);
            string photoPath = Path.Combine(dir, "v2_unresolved.jpg");
            await File.WriteAllBytesAsync(photoPath, BuildMinimalGoogleV2Jpeg(mp4Bytes, coverTimestampUs: -1));

            CliResult jsonResult = await CliTestHost.RunAsync(CoverCommand.Create(), photoPath, "--json");
            Assert.Equal(0, jsonResult.ExitCode);
            using (JsonDocument doc = JsonDocument.Parse(jsonResult.StdOut))
            {
                Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal(-1L, doc.RootElement.GetProperty("coverTimestampUs").GetInt64());
                Assert.Equal(-1, doc.RootElement.GetProperty("coverFrameIndex").GetInt32());
            }

            CliResult textResult = await CliTestHost.RunAsync(CoverCommand.Create(), photoPath);
            Assert.Equal(0, textResult.ExitCode);
            Assert.Contains("unspecified", textResult.StdOut, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("1 (0-based: 0)", textResult.StdOut, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string FindSyntheticFixture(string filename)
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, "tests", "fixtures", "synthetic", filename);
            if (File.Exists(candidate))
                return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new FileNotFoundException($"Synthetic fixture '{filename}' not found above '{AppContext.BaseDirectory}'.");
    }

    private static byte[] BuildMinimalGoogleV2Jpeg(byte[] mp4Bytes, long coverTimestampUs)
    {
        byte[] minimalJpeg =
        [
            0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01,
            0x00, 0x01, 0x00, 0x00, 0xFF, 0xDB, 0x00, 0x43, 0x00, 0x08, 0x06, 0x06, 0x07, 0x06, 0x05, 0x08,
            0x07, 0x07, 0x07, 0x09, 0x09, 0x08, 0x0A, 0x0C, 0x14, 0x0D, 0x0C, 0x0B, 0x0B, 0x0C, 0x19, 0x12,
            0x13, 0x0F, 0x14, 0x1D, 0x1A, 0x1F, 0x1E, 0x1D, 0x1A, 0x1C, 0x1C, 0x20, 0x24, 0x2E, 0x27, 0x20,
            0x22, 0x2C, 0x23, 0x1C, 0x1C, 0x28, 0x37, 0x29, 0x2C, 0x30, 0x31, 0x34, 0x34, 0x34, 0x1F, 0x27,
            0x39, 0x3D, 0x38, 0x32, 0x3C, 0x2E, 0x33, 0x34, 0x32, 0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x01,
            0x00, 0x01, 0x01, 0x01, 0x11, 0x00, 0xFF, 0xC4, 0x00, 0x1F, 0x00, 0x00, 0x01, 0x05, 0x01, 0x01,
            0x01, 0x01, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x02, 0x03, 0x04,
            0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F,
            0x00, 0x7F, 0xFF, 0xD9
        ];

        string xmp =
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">" +
            "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            "<rdf:Description rdf:about=\"\" " +
            "xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" " +
            "xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" " +
            "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" " +
            $"GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" GCamera:MotionPhotoPresentationTimestampUs=\"{coverTimestampUs}\">" +
            "<Container:Directory><rdf:Seq>" +
            "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>" +
            $"<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"MotionPhoto\" Item:Mime=\"video/mp4\" Item:Length=\"{mp4Bytes.Length}\" Item:Padding=\"0\"/></rdf:li>" +
            "</rdf:Seq></Container:Directory>" +
            "</rdf:Description></rdf:RDF></x:xmpmeta>";

        byte[] payload = Encoding.UTF8.GetBytes("http://ns.adobe.com/xap/1.0/\0" + xmp);
        ushort segLen = checked((ushort)(payload.Length + 2));
        byte[] app1 = new byte[4 + payload.Length];
        app1[0] = 0xFF;
        app1[1] = 0xE1;
        BinaryPrimitives.WriteUInt16BigEndian(app1.AsSpan(2, 2), segLen);
        payload.CopyTo(app1, 4);

        return [.. minimalJpeg[..2], .. app1, .. minimalJpeg[2..], .. mp4Bytes];
    }
}

// ==================== Merged from ProtocolsCommandTests.cs ====================

[Collection("cli-log")]
public sealed class ProtocolsCommandTests
{
    [Fact]
    public async Task RebuiltTable_ExplainsCurrentNativeCoverage()
    {
        var root = new RootCommand { ProtocolsCommand.Create() };

        CliResult result = await CliTestHost.RunAsync(
            root, "protocols");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Engine: Rebuilt (Native)", result.StdOut);
        Assert.Contains("Implemented target catalog", result.StdOut);
    }

    [Fact]
    public async Task RebuiltJson_ReportsPartialProtocolCoverage()
    {
        var root = new RootCommand { ProtocolsCommand.Create() };

        CliResult result = await CliTestHost.RunAsync(
            root, "protocols", "--json");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("\"backendMode\": \"rebuilt\"", result.StdOut);
        Assert.Contains("\"protocolCommands\": \"rebuilt\"", result.StdOut);

        using JsonDocument doc = JsonDocument.Parse(result.StdOut);
        JsonElement gv2 = doc.RootElement.GetProperty("protocols")
            .EnumerateArray()
            .Single(p => p.GetProperty("index").GetInt32() == 2);
        string[] gv2Formats = gv2.GetProperty("formats")
            .EnumerateArray()
            .Select(f => f.GetString() ?? string.Empty)
            .ToArray();
        Assert.Contains("JPEG + MP4", gv2Formats);
        Assert.Contains("JPEG + MOV", gv2Formats);
        Assert.DoesNotContain("HEIC + MOV", gv2Formats);
    }
}

// ==================== Merged from KeyTimestampTests.cs ====================

/// <summary>--key-timestamp：split（Apple 转换覆盖封面位置）与 merge 共用同一解析/校验逻辑。</summary>
[Collection("cli-log")]
public sealed class KeyTimestampTests
{
    [Fact]
    public async Task Split_KeyTimestampApple_IsAcceptedByTargetPlanning()
    {
        string dir = CliTestHost.CreateTempDir("lpb_test_kt_ok_");
        string photo = CliTestHost.CreateDummyFile(dir, "photo.jpg");
        try
        {
            var r = await CliTestHost.RunAsync(
                SplitCommand.Create(), photo, "-p", "apple", "--key-timestamp", "2.500", "--dry-run", "--json");
            Assert.Equal(0, r.ExitCode);
            Assert.Contains("would-split", r.StdOut);
            Assert.DoesNotContain("intentionally disabled", r.StdErr);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Split_KeyTimestampInvalid_Rejected()
    {
        string dir = CliTestHost.CreateTempDir("lpb_test_kt_bad_");
        string photo = CliTestHost.CreateDummyFile(dir, "photo.jpg");
        try
        {
            var r = await CliTestHost.RunAsync(SplitCommand.Create(), photo, "--key-timestamp", "abc", "--dry-run");
            Assert.Equal(1, r.ExitCode);
            Assert.Contains("Invalid --key-timestamp", r.StdErr);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Split_KeyTimestampBatch_Rejected()
    {
        string dir = CliTestHost.CreateTempDir("lpb_test_kt_batch_");
        try
        {
            var r = await CliTestHost.RunAsync(
                SplitCommand.Create(), "-d", dir, "--key-timestamp", "2.500", "--dry-run");
            Assert.Equal(1, r.ExitCode);
            Assert.Contains("only works with a single live photo file", r.StdErr);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Split_KeyTimestampProtocolFree_Rejected()
    {
        string dir = CliTestHost.CreateTempDir("lpb_test_kt_proto_");
        string photo = CliTestHost.CreateDummyFile(dir, "photo.jpg");
        try
        {
            var r = await CliTestHost.RunAsync(
                SplitCommand.Create(), photo, "-p", "none", "--key-timestamp", "2.500", "--dry-run");
            Assert.Equal(1, r.ExitCode);
            Assert.Contains("--key-timestamp requires an Apple or vivo live target", r.StdErr);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Split_KeyTimestampAllVariants_Rejected()
    {
        string dir = CliTestHost.CreateTempDir("lpb_test_kt_variants_");
        string photo = CliTestHost.CreateDummyFile(dir, "photo.jpg");
        try
        {
            var r = await CliTestHost.RunAsync(
                SplitCommand.Create(), photo, "--all-variants", "--key-timestamp", "2.500", "--dry-run");
            Assert.Equal(1, r.ExitCode);
            Assert.Contains("not supported with --all-variants", r.StdErr);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Merge_KeyTimestamp_DryRunStillWorks()
    {
        string dir = CliTestHost.CreateTempDir("lpb_test_kt_merge_");
        string photo = CliTestHost.CreateDummyFile(dir, "pair.jpg");
        string video = CliTestHost.CreateDummyFile(dir, "pair.mp4");
        try
        {
            var r = await CliTestHost.RunAsync(
                MergeCommand.Create(), photo, video, "-p", "huawei", "--key-timestamp", "2.500", "--dry-run", "--json");
            Assert.Equal(0, r.ExitCode);
            Assert.Contains("\"status\": \"would-merge\"", r.StdOut);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
