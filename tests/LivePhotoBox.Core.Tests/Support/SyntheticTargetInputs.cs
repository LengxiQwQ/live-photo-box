using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Protocols.Cleaning;

namespace LivePhotoBox.Core.Tests.Media;

internal static class P9TargetTestInputs
{
    private static readonly Lazy<string> s_materializedRoot = new(MaterializeSyntheticInputs, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static string Root
    {
        get
        {
            string? configured = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R2_INPUTS");
            if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
                return Path.GetFullPath(configured);
            return s_materializedRoot.Value;
        }
    }

    internal static byte[] Image => File.ReadAllBytes(Path.Combine(Root, "neutral.jpg"));
    internal static byte[] Video => File.ReadAllBytes(Path.Combine(Root, "neutral.mp4"));
    // Independently constructed from protocol facts, not the production serializer.
    internal static byte[] V2(long? cover = 0) => File.ReadAllBytes(Path.Combine(Root,
        cover is null ? "v2-unknown.jpg" : cover == 599999 ? "v2-known-near-end.jpg" : "v2-known-zero.jpg"));

    internal static byte[] AddXmp(byte[] image, string xml)
    {
        byte[] payload = Encoding.UTF8.GetBytes("http://ns.adobe.com/xap/1.0/\0" + xml);
        if (payload.Length > 65533 || image.Length < 4 || image[0] != 255 || image[1] != 216) throw new InvalidDataException();
        int length = payload.Length + 2;
        return new byte[] { 255, 216, 255, 225, (byte)(length >> 8), (byte)length }
            .Concat(payload).Concat(image.AsSpan(2).ToArray()).ToArray();
    }

    internal static NeutralMediaBundle Bundle(string directory, long? cover = 0, byte[]? image = null, bool mov = false, bool audio = false)
    {
        string imagePath = Path.Combine(directory, "neutral.jpg"), videoPath = Path.Combine(directory, "neutral.mp4");
        File.WriteAllBytes(imagePath, image ?? Image); File.WriteAllBytes(videoPath,
            mov || audio ? File.ReadAllBytes(Path.Combine(Root, mov ? "neutral.mov" : "neutral-audio.mp4")) : Video);
        MediaArtifact primary = Artifact(imagePath, MediaArtifactKind.PrimaryImage), motion = Artifact(videoPath, MediaArtifactKind.MotionVideo);
        if (mov) motion = motion with { VideoContainer = VideoContainer.Mov };
        return new NeutralMediaBundle
        {
            PrimaryImage = primary, MotionVideo = motion,
            SourceProvenance = new SourceMediaFacts { Protocol = SourceProtocol.NonLive, PrimaryImage = new ImageFacts() },
            RemovedProtocolFacts = [],
            Manifest = new[] { primary, motion }.Select(a => new NeutralArtifactManifest
                { Role = a.Kind.ToString(), Path = a.Path, Sha256 = a.Sha256!, ByteLength = a.ByteLength }).ToArray(),
            Semantics = new NeutralMediaSemantics
            {
                PrimaryImage = new NeutralArtifactSemantics { Role = NeutralArtifactRole.PrimaryImage },
                MotionVideo = new NeutralArtifactSemantics { Role = NeutralArtifactRole.MotionVideo },
                Timing = new NeutralTimingSemantics { CoverTimestampUs = cover, EvidenceState = NeutralEvidenceState.Verified }
            }
        };
    }

    private static MediaArtifact Artifact(string path, MediaArtifactKind kind) => new()
    {
        Path = path, Kind = kind, ByteLength = new FileInfo(path).Length,
        Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), FileIdentity = WindowsFileIdentity.Capture(path),
        ImageContainer = kind == MediaArtifactKind.PrimaryImage ? ImageContainer.Jpeg : ImageContainer.Unknown,
        VideoContainer = kind == MediaArtifactKind.MotionVideo ? VideoContainer.Mp4 : VideoContainer.Unknown,
        VideoCodec = kind == MediaArtifactKind.MotionVideo ? VideoCodec.H264 : VideoCodec.Unknown
    };

    private static string MaterializeSyntheticInputs()
    {
        string root = Path.Combine(Path.GetTempPath(), "LivePhotoBox", "synthetic-p9-inputs", "v3");
        Directory.CreateDirectory(root);

        byte[] neutralJpeg = CreateNeutralJpeg();
        byte[] neutralMp4 = StripTrailingMoovUdta(File.ReadAllBytes(TestSampleResolver.ResolveSyntheticFixture("bframes-silent-cfr.mp4")));
        byte[] neutralMov = File.ReadAllBytes(TestSampleResolver.ResolveSyntheticFixture("neutral-silent.mov"));
        byte[] neutralAudioMp4 = File.ReadAllBytes(TestSampleResolver.ResolveSyntheticFixture("neutral-audio.mp4"));
        byte[] audioWithEmptyUdta = AppendEmptyMoovUdta(neutralAudioMp4);

        byte[] v2Zero = BuildMotionPhotoV2(neutralJpeg, neutralMp4, "video/mp4", 0);
        byte[] v2NearEnd = BuildMotionPhotoV2(neutralJpeg, neutralMp4, "video/mp4", 599999);
        byte[] v2Unknown = BuildMotionPhotoV2(neutralJpeg, neutralMp4, "video/mp4", -1);
        byte[] v2StaleV1 = BuildMotionPhotoV2(neutralJpeg, neutralMp4, "video/mp4", 0,
            extraCameraAttrs: " GCamera:MicroVideo=\"1\" GCamera:MicroVideoVersion=\"1\" GCamera:MicroVideoOffset=\"12345\"");
        byte[] v2Mov = BuildMotionPhotoV2(neutralJpeg, neutralMov, "video/quicktime", 0);
        byte[] v2Audio = BuildMotionPhotoV2(neutralJpeg, neutralAudioMp4, "video/mp4", 0);
        byte[] v2AudioEmptyUdta = BuildMotionPhotoV2(neutralJpeg, audioWithEmptyUdta, "video/mp4", 0);

        byte[] badLength = BuildMotionPhotoV2(neutralJpeg, neutralMp4, "video/mp4", 0, declaredLength: neutralMp4.Length - 1);
        byte[] badNamespace = BuildMotionPhotoV2(neutralJpeg, neutralMp4, "video/mp4", 0, cameraNamespace: "http://example.invalid/camera/");
        byte[] badCover = BuildMotionPhotoV2(neutralJpeg, neutralMp4, "video/mp4", 99_999_999);
        byte[] badTrailing = [.. v2Zero, 0x00];
        string validXml = BuildMotionPhotoV2Xml(neutralMp4.Length, "video/mp4", 0);
        byte[] badDuplicatePacket = [.. AddXmp(AddXmp(neutralJpeg, validXml), validXml), .. neutralMp4];
        byte[] badPostScanPacket = [.. InsertXmpBeforeEoi(AddXmp(neutralJpeg, validXml), validXml), .. neutralMp4];

        WriteAtomicIfNeeded(Path.Combine(root, "neutral.jpg"), neutralJpeg);
        WriteAtomicIfNeeded(Path.Combine(root, "neutral.mp4"), neutralMp4);
        WriteAtomicIfNeeded(Path.Combine(root, "neutral.mov"), neutralMov);
        WriteAtomicIfNeeded(Path.Combine(root, "neutral-audio.mp4"), neutralAudioMp4);
        WriteAtomicIfNeeded(Path.Combine(root, "v2-known-zero.jpg"), v2Zero);
        WriteAtomicIfNeeded(Path.Combine(root, "v2-known-near-end.jpg"), v2NearEnd);
        WriteAtomicIfNeeded(Path.Combine(root, "v2-unknown.jpg"), v2Unknown);
        WriteAtomicIfNeeded(Path.Combine(root, "v2-stale-v1.jpg"), v2StaleV1);
        WriteAtomicIfNeeded(Path.Combine(root, "v2-independent-mov.jpg"), v2Mov);
        WriteAtomicIfNeeded(Path.Combine(root, "v2-independent-audio.jpg"), v2Audio);
        WriteAtomicIfNeeded(Path.Combine(root, "v2-audio-with-empty-udta.jpg"), v2AudioEmptyUdta);
        WriteAtomicIfNeeded(Path.Combine(root, "bad-length.jpg"), badLength);
        WriteAtomicIfNeeded(Path.Combine(root, "bad-namespace.jpg"), badNamespace);
        WriteAtomicIfNeeded(Path.Combine(root, "bad-cover.jpg"), badCover);
        WriteAtomicIfNeeded(Path.Combine(root, "bad-trailing.jpg"), badTrailing);
        WriteAtomicIfNeeded(Path.Combine(root, "bad-duplicate-packet.jpg"), badDuplicatePacket);
        WriteAtomicIfNeeded(Path.Combine(root, "bad-postscan-packet.jpg"), badPostScanPacket);
        return root;
    }

    private static byte[] CreateNeutralJpeg()
    {
        // Keep the synthetic neutral JPEG free of EXIF APP1 segments so tests that prepend their
        // own EXIF orientation segment (e.g. MediaGeneralityTests, HuaweiRepairTests) do not
        // end up with duplicate EXIF APP1 segments rejected by observe_jpeg.
        using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 128, 96);
        image.Strip();
        image.Format = ImageMagick.MagickFormat.Jpeg;
        return image.ToByteArray();
    }

    private static string BuildMotionPhotoV2Xml(
        long videoLength,
        string videoMime,
        long coverTimestampUs,
        string cameraNamespace = "http://ns.google.com/photos/1.0/camera/",
        string extraCameraAttrs = "") =>
        $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">" +
        $"<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
        $"<rdf:Description rdf:about=\"\" xmlns:GCamera=\"{cameraNamespace}\" " +
        $"xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" " +
        $"xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" " +
        $"GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" " +
        $"GCamera:MotionPhotoPresentationTimestampUs=\"{coverTimestampUs}\"{extraCameraAttrs}>" +
        $"<Container:Directory><rdf:Seq>" +
        $"<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>" +
        $"<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"MotionPhoto\" Item:Mime=\"{videoMime}\" Item:Length=\"{videoLength}\"/></rdf:li>" +
        $"</rdf:Seq></Container:Directory>" +
        $"</rdf:Description></rdf:RDF></x:xmpmeta>";

    private static byte[] BuildMotionPhotoV2(
        byte[] jpeg,
        byte[] video,
        string videoMime,
        long coverTimestampUs,
        long? declaredLength = null,
        string cameraNamespace = "http://ns.google.com/photos/1.0/camera/",
        string extraCameraAttrs = "")
    {
        string xml = BuildMotionPhotoV2Xml(declaredLength ?? video.Length, videoMime, coverTimestampUs, cameraNamespace, extraCameraAttrs);
        return [.. AddXmp(jpeg, xml), .. video];
    }

    private static byte[] InsertXmpBeforeEoi(byte[] jpeg, string xml)
    {
        if (jpeg.Length < 4 || jpeg[^2] != 0xFF || jpeg[^1] != 0xD9) throw new InvalidDataException("Expected JPEG ending with EOI.");
        byte[] payload = Encoding.UTF8.GetBytes("http://ns.adobe.com/xap/1.0/\0" + xml);
        int length = payload.Length + 2;
        byte[] segment = [0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. payload];
        return [.. jpeg.AsSpan(0, jpeg.Length - 2), .. segment, 0xFF, 0xD9];
    }

    private static byte[] StripTrailingMoovUdta(byte[] mp4)
    {
        int pos = 0;
        int moovStart = -1, moovSize = 0;
        while (pos + 8 <= mp4.Length)
        {
            uint sz = BinaryPrimitives.ReadUInt32BigEndian(mp4.AsSpan(pos, 4));
            if (sz < 8 || pos + sz > mp4.Length) throw new InvalidDataException("Invalid top-level MP4 box.");
            if (mp4.AsSpan(pos + 4, 4).SequenceEqual("moov"u8))
            {
                moovStart = pos;
                moovSize = (int)sz;
            }
            pos += (int)sz;
        }
        if (moovStart < 0 || moovStart + moovSize != mp4.Length) return mp4;

        using var kept = new MemoryStream();
        int cpos = moovStart + 8;
        int mend = moovStart + moovSize;
        while (cpos + 8 <= mend)
        {
            uint csz = BinaryPrimitives.ReadUInt32BigEndian(mp4.AsSpan(cpos, 4));
            if (csz < 8 || cpos + csz > mend) throw new InvalidDataException("Invalid moov child box.");
            if (!mp4.AsSpan(cpos + 4, 4).SequenceEqual("udta"u8))
                kept.Write(mp4, cpos, (int)csz);
            cpos += (int)csz;
        }
        byte[] body = kept.ToArray();
        byte[] result = new byte[moovStart + 8 + body.Length];
        Buffer.BlockCopy(mp4, 0, result, 0, moovStart);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(moovStart, 4), (uint)(8 + body.Length));
        "moov"u8.CopyTo(result.AsSpan(moovStart + 4, 4));
        Buffer.BlockCopy(body, 0, result, moovStart + 8, body.Length);
        return result;
    }

    private static byte[] AppendEmptyMoovUdta(byte[] mp4)
    {
        int pos = 0;
        int moovStart = -1, moovSize = 0;
        while (pos + 8 <= mp4.Length)
        {
            uint sz = BinaryPrimitives.ReadUInt32BigEndian(mp4.AsSpan(pos, 4));
            if (sz < 8 || pos + sz > mp4.Length) throw new InvalidDataException("Invalid top-level MP4 box.");
            if (mp4.AsSpan(pos + 4, 4).SequenceEqual("moov"u8))
            {
                moovStart = pos;
                moovSize = (int)sz;
            }
            pos += (int)sz;
        }
        if (moovStart < 0 || moovStart + moovSize != mp4.Length)
            throw new InvalidDataException("Expected trailing moov box when appending empty udta.");

        byte[] emptyUdta = [0, 0, 0, 8, (byte)'u', (byte)'d', (byte)'t', (byte)'a'];
        byte[] result = new byte[mp4.Length + emptyUdta.Length];
        Buffer.BlockCopy(mp4, 0, result, 0, mp4.Length);
        Buffer.BlockCopy(emptyUdta, 0, result, mp4.Length, emptyUdta.Length);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(moovStart, 4), (uint)(moovSize + emptyUdta.Length));
        return result;
    }

    private static void WriteAtomicIfNeeded(string destination, byte[] content)
    {
        if (File.Exists(destination))
        {
            try
            {
                byte[] existing = File.ReadAllBytes(destination);
                if (existing.AsSpan().SequenceEqual(content)) return;
            }
            catch (IOException)
            {
                return;
            }
        }

        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, content);
        try
        {
            File.Move(temp, destination, overwrite: true);
        }
        catch (IOException)
        {
            try { File.Delete(temp); } catch { }
        }
    }

    internal sealed class Folder : IDisposable
    {
        internal string Path { get; }
        internal Folder(string name)
        {
            string safe = string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
            if (safe.Length > 48) safe = safe[..48];
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "LivePhotoBox", "P9-R2", $"{safe}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }
        public void Dispose()
        {
            if (!Directory.Exists(Path)) return;
            if ((File.GetAttributes(Path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Unexpected fixture directory shape.");
            DeleteChildrenWithoutFollowingReparsePoints(Path);
            Directory.Delete(Path);
        }

        private static void DeleteChildrenWithoutFollowingReparsePoints(string directory)
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                FileAttributes attrs = File.GetAttributes(entry);
                bool isDir = (attrs & FileAttributes.Directory) != 0;
                bool isReparse = (attrs & FileAttributes.ReparsePoint) != 0;
                if (isReparse)
                {
                    if (isDir) Directory.Delete(entry, recursive: false);
                    else File.Delete(entry);
                }
                else if (isDir)
                {
                    DeleteChildrenWithoutFollowingReparsePoints(entry);
                    Directory.Delete(entry, recursive: false);
                }
                else
                {
                    File.Delete(entry);
                }
            }
        }
    }
}
