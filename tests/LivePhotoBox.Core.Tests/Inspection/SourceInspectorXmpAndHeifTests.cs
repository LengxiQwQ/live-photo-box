namespace LivePhotoBox.Core.Tests.Media
{
    using System.Buffers.Binary;
    using System.Security.Cryptography;
    using System.Text;
    using LivePhotoBox.Core.Tests.Protocols;
    using LivePhotoBox.Core.Tests.Support;
    using LivePhotoBox.Interop;
    using LivePhotoBox.Media.Inspection;
    using LivePhotoBox.Media.Models;
    using Xunit;

    // ==================== Merged from Media/SourceInspectorHeifStatusTests.cs ====================

    public sealed class SourceInspectorHeifStatusTests
    {
        private const string GainMap = "urn:com:apple:photo:2020:aux:hdrgainmap";

        [Theory]
        [InlineData("duplicate-iloc", SourceInspectionFailureCategory.Ambiguous)]
        [InlineData("unknown-iloc", SourceInspectionFailureCategory.Malformed)]
        [InlineData("duplicate-infe", SourceInspectionFailureCategory.Ambiguous)]
        [InlineData("unknown-ipma", SourceInspectionFailureCategory.Malformed)]
        [InlineData("duplicate-ipma", SourceInspectionFailureCategory.Ambiguous)]
        [InlineData("data-reference", SourceInspectionFailureCategory.Unsupported)]
        [InlineData("field-width", SourceInspectionFailureCategory.Unsupported)]
        [InlineData("truncated-iloc", SourceInspectionFailureCategory.Malformed)]
        [InlineData("cycle", SourceInspectionFailureCategory.Ambiguous)]
        [InlineData("missing-tile", SourceInspectionFailureCategory.Malformed)]
        [InlineData("unsupported-derived", SourceInspectionFailureCategory.Unsupported)]
        [InlineData("relationship-capacity", SourceInspectionFailureCategory.Unsupported)]
        [InlineData("item-capacity", SourceInspectionFailureCategory.Unsupported)]
        [InlineData("deep-chain", SourceInspectionFailureCategory.Unsupported)]
        public async Task Inspect_HeifGraphFailure_IsTypedAndCannotIssuePlan(
            string variant, SourceInspectionFailureCategory expected)
        {
            using var workspace = new TestFixtureWorkspace();
            string input = workspace.AllocateFilePath(variant, ".heic");
            byte[] bytes = Build(variant);
            await File.WriteAllBytesAsync(input, bytes);
            byte[] before = SHA256.HashData(bytes);
            var inspector = new SourceInspector();

            SourceInspectionException error = await Assert.ThrowsAsync<SourceInspectionException>(
                () => inspector.InspectAsync(input));
            Assert.Equal(expected, error.Category);
            Assert.Equal(SourceInspectionStage.Container, error.Stage);
            // These generic HEIFs claim no vendor capability; do not invent an owner.
            Assert.Equal(0UL, error.Capability);
            SourceInspectionException planError = await Assert.ThrowsAsync<SourceInspectionException>(
                () => inspector.InspectWithPlanAsync(input));
            Assert.Equal(expected, planError.Category);
            Assert.Equal(SourceInspectionStage.Container, planError.Stage);
            Assert.Equal(before, SHA256.HashData(await File.ReadAllBytesAsync(input)));
            Assert.Single(Directory.GetFiles(workspace.RootDirectory));
        }

        [Fact]
        public unsafe void Inspect_ReusedNativeContext_DoesNotRetainFailureOrPartialGraph()
        {
            using var workspace = new TestFixtureWorkspace();
            using NativeContext context = NativeContext.Create();
            foreach (var (variant, expected) in new[]
            {
                ("valid", NativeInspectionFailureCategory.None),
                ("item-capacity", NativeInspectionFailureCategory.Unsupported),
                ("valid", NativeInspectionFailureCategory.None),
                ("cycle", NativeInspectionFailureCategory.Ambiguous),
                ("unknown-iloc", NativeInspectionFailureCategory.Malformed),
                ("valid", NativeInspectionFailureCategory.None)
            })
            {
                string input = workspace.AllocateFilePath(variant, ".heic");
                File.WriteAllBytes(input, Build(variant));
                var facts = new NativeSourceMediaFacts { StructSize = (uint)sizeof(NativeSourceMediaFacts) };
                NativeResult result = NativeMethods.InspectMedia(context.Handle, input, null, ref facts);
                var status = new NativeInspectionStatus { StructSize = (uint)sizeof(NativeInspectionStatus) };
                Assert.Equal(NativeResult.Ok, NativeMethods.GetLastInspectionStatus(context.Handle, ref status));
                Assert.Equal(expected, status.Category);
                if (expected == NativeInspectionFailureCategory.None)
                {
                    Assert.Equal(NativeResult.Ok, result);
                    Assert.Equal(1u, facts.AuxiliaryCount);
                }
                else
                {
                    Assert.Equal(NativeResult.InvalidArgument, result);
                    Assert.Equal(NativeInspectionStage.Container, status.Stage);
                    Assert.Equal(0u, facts.AuxiliaryCount);
                }
            }
        }

        private static byte[] Build(string variant)
        {
            if (variant == "item-capacity")
            {
                var items = new List<W3SyntheticItem> { new(1, "hvc1", 0, 4) };
                var references = new List<W3SyntheticReference>();
                for (ushort id = 2; id <= 10; id++)
                {
                    items.Add(new(id, "hvc1", (uint)(id - 1) * 4, 4, "urn:test:aux:" + id));
                    references.Add(new("auxl", id, [1]));
                }
                return W3HeifSyntheticBuilder.Build(items, references);
            }
            if (variant == "deep-chain")
            {
                var items = new List<W3SyntheticItem> { new(1, "hvc1", 0, 4) };
                var references = new List<W3SyntheticReference> { new("auxl", 2, [1]) };
                for (ushort id = 2; id <= 80; id++)
                {
                    items.Add(new(id, id == 80 ? "hvc1" : "grid", (uint)(id - 1) * 4, 4,
                        id == 2 ? GainMap : null));
                    if (id < 80) references.Add(new("dimg", id, [(ushort)(id + 1)]));
                }
                return W3HeifSyntheticBuilder.Build(items, references);
            }
            var refs = new List<W3SyntheticReference> { new("auxl", 2, [1]) };
            if (variant == "cycle") { refs.Add(new("dimg", 2, [3])); refs.Add(new("dimg", 3, [2])); }
            if (variant == "missing-tile") refs.Add(new("dimg", 2, [99]));
            if (variant == "unsupported-derived") refs.Add(new("dimg", 2, [3]));
            byte[] bytes = W3HeifSyntheticBuilder.Build(
            [
                new(1, "hvc1", 0, 4),
                new(2, variant == "unsupported-derived" ? "zzzz" : "grid", 4, 4,
                    variant == "relationship-capacity" ? new string('a', 120) : GainMap),
                new(3, "grid", 8, 4)
            ], refs);
            int iloc = FindBox(bytes, "meta", "iloc");
            int ipma = FindBox(bytes, "meta", "iprp", "ipma");
            switch (variant)
            {
                case "duplicate-iloc": BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(iloc + 30), 1); break;
                case "unknown-iloc": BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(iloc + 16), 99); break;
                case "data-reference": BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(iloc + 18), 1); break;
                case "field-width": bytes[iloc + 12] = 0x34; break;
                case "unknown-ipma": BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(ipma + 16), 99); break;
                case "duplicate-ipma":
                    // Two associations to the same property, while retaining enclosing box sizes.
                    bytes[ipma + 18] = 2;
                    bytes = InsertInMeta(bytes, ipma + 20, [1], ipma,
                        FindBox(bytes, "meta", "iprp"));
                    break;
                case "duplicate-infe":
                    int iinf = FindBox(bytes, "meta", "iinf");
                    int secondInfe = iinf + 14 + checked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(iinf + 14)));
                    BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(secondInfe + 12), 1);
                    break;
                case "truncated-iloc":
                    // Increase declared entries without enlarging the iloc; the next mdat is not table data.
                    BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(iloc + 14), ushort.MaxValue);
                    break;
            }
            return bytes;
        }

        private static byte[] InsertInMeta(byte[] bytes, int position, byte[] addition, params int[] ancestors)
        {
            byte[] result = [.. bytes[..position], .. addition, .. bytes[position..]];
            foreach (int parent in ancestors.Append(FindBox(bytes, "meta")))
                BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(parent),
                    checked(BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(parent)) + (uint)addition.Length));
            int iloc = FindBox(result, "meta", "iloc");
            int count = BinaryPrimitives.ReadUInt16BigEndian(result.AsSpan(iloc + 14));
            for (int index = 0; index < count; index++)
            {
                int offset = iloc + 22 + index * 14;
                BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(offset),
                    checked(BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(offset)) + (uint)addition.Length));
            }
            return result;
        }

        private static int FindBox(byte[] bytes, params string[] hierarchy)
        {
            int start = 0, end = bytes.Length;
            foreach (string type in hierarchy)
            {
                int current = start;
                while (current < end && !bytes.AsSpan(current + 4, 4).SequenceEqual(System.Text.Encoding.ASCII.GetBytes(type)))
                    current += checked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(current)));
                Assert.True(current < end, $"Missing synthetic {type} box.");
                end = current + checked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(current)));
                start = current + (type == "meta" ? 12 : 8);
            }
            return start - (hierarchy[^1] == "meta" ? 12 : 8);
        }
    }

    // ==================== Merged from Media/SourceInspectorXmpScopeTests.cs ====================

    public sealed class SourceInspectorXmpScopeTests
    {
        private const string Camera = "http://ns.google.com/photos/1.0/camera/";
        private const string Container = "http://ns.google.com/photos/1.0/container/";
        private const string Item = "http://ns.google.com/photos/1.0/container/item/";

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Inspect_LocalContainerPrefixRebinding_UsesTheInnerScope(bool wrongInnerUri)
        {
            using var workspace = new TestFixtureWorkspace();
            string input = workspace.AllocateFilePath("prefix-scope", ".jpg");
            byte[] video = SyntheticProtocolFixtures.CreateMinimalMp4();
            string inner = wrongInnerUri ? "urn:unrelated:container" : Container;
            // The same prefix is declared at two lexical scopes. The inner URI is authoritative.
            string xml = Packet($"xmlns:g=\"{Camera}\" xmlns:dir=\"urn:outer:container\" xmlns:i=\"{Item}\" g:MotionPhoto=\"1\" g:MotionPhotoVersion=\"1\"",
                $"<dir:Directory xmlns:dir=\"{inner}\"><rdf:Seq>" +
                "<rdf:li rdf:parseType=\"Resource\"><dir:Item i:Semantic=\"Primary\" i:Mime=\"image/jpeg\" i:Length=\"0\"/></rdf:li>" +
                $"<rdf:li rdf:parseType=\"Resource\"><dir:Item i:Semantic=\"MotionPhoto\" i:Mime=\"video/mp4\" i:Length=\"{video.Length}\"/></rdf:li>" +
                "</rdf:Seq></dir:Directory>");
            byte[] bytes = [.. SyntheticProtocolFixtures.CreateJpegWithXmp(xml), .. video];
            await File.WriteAllBytesAsync(input, bytes);
            var inspector = new SourceInspector();
            if (wrongInnerUri)
            {
                var error = await Assert.ThrowsAsync<SourceInspectionException>(() => inspector.InspectAsync(input));
                Assert.Equal(SourceInspectionFailureCategory.Malformed, error.Category);
                Assert.Equal(SourceInspectionStage.Protocol, error.Stage);
            }
            else
            {
                var facts = await inspector.InspectAsync(input);
                Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, facts.Protocol);
                Assert.Equal(video.Length, facts.MotionVideo!.ByteLength);
            }
            Assert.Equal(SHA256.HashData(bytes), SHA256.HashData(await File.ReadAllBytesAsync(input)));
        }

        [Theory]
        [InlineData("unrelated-first", SourceInspectionFailureCategory.Malformed, SourceInspectionStage.Protocol)]
        [InlineData("unrelated-last", SourceInspectionFailureCategory.Malformed, SourceInspectionStage.Protocol)]
        [InlineData("duplicate-related", SourceInspectionFailureCategory.Ambiguous, SourceInspectionStage.Metadata)]
        [InlineData("conflicting-related", SourceInspectionFailureCategory.Ambiguous, SourceInspectionStage.Metadata)]
        [InlineData("version-only", SourceInspectionFailureCategory.Malformed, SourceInspectionStage.Protocol)]
        [InlineData("timestamp-only", SourceInspectionFailureCategory.Malformed, SourceInspectionStage.Protocol)]
        [InlineData("v1-version-only", SourceInspectionFailureCategory.Malformed, SourceInspectionStage.Protocol)]
        [InlineData("v1-timestamp-only", SourceInspectionFailureCategory.Malformed, SourceInspectionStage.Protocol)]
        public async Task Inspect_MultipleHeifXmpItems_NeverHideRelevantDeclarations(
            string variant, SourceInspectionFailureCategory category, SourceInspectionStage stage)
        {
            string unrelated = Packet("xmlns:u=\"urn:unrelated\" u:Title=\"ordinary metadata\"", "");
            string related = Packet($"xmlns:g=\"{Camera}\" g:MotionPhoto=\"1\" g:MotionPhotoVersion=\"1\"", "");
            string other = variant == "conflicting-related"
                ? Packet($"xmlns:g=\"{Camera}\" g:MotionPhoto=\"0\" g:MotionPhotoVersion=\"1\"", "")
                : related;
            string[] packets = variant switch
            {
                "unrelated-first" => [unrelated, related],
                "unrelated-last" => [related, unrelated],
                "version-only" => [unrelated, Packet($"xmlns:g=\"{Camera}\" g:MotionPhotoVersion=\"1\"", "")],
                "timestamp-only" => [unrelated, Packet($"xmlns:g=\"{Camera}\" g:MotionPhotoPresentationTimestampUs=\"0\"", "")],
                "v1-version-only" => [unrelated, Packet($"xmlns:g=\"{Camera}\" g:MicroVideoVersion=\"1\"", "")],
                "v1-timestamp-only" => [unrelated, Packet($"xmlns:g=\"{Camera}\" g:MicroVideoPresentationTimestampUs=\"0\"", "")],
                _ => [related, other]
            };
            byte[] bytes = BuildHeif(packets);
            using var workspace = new TestFixtureWorkspace();
            string input = workspace.AllocateFilePath(variant, ".heic");
            await File.WriteAllBytesAsync(input, bytes);
            var inspector = new SourceInspector();
            var error = await Assert.ThrowsAsync<SourceInspectionException>(() => inspector.InspectAsync(input));
            Assert.Equal(category, error.Category);
            Assert.Equal(stage, error.Stage);
            var planError = await Assert.ThrowsAsync<SourceInspectionException>(() => inspector.InspectWithPlanAsync(input));
            Assert.Equal(category, planError.Category);
            Assert.Equal(stage, planError.Stage);
            Assert.Equal(SHA256.HashData(bytes), SHA256.HashData(await File.ReadAllBytesAsync(input)));
            Assert.Single(Directory.GetFiles(workspace.RootDirectory));
        }

        [Fact]
        public async Task Inspect_MultipleUnrelatedHeifXmpItems_PreservesNonLiveClassification()
        {
            byte[] bytes = BuildHeif(
            [
                Packet("xmlns:u=\"urn:unrelated\" u:Title=\"ordinary\"", ""),
                Packet("xmlns:g=\"urn:unrelated:camera\" g:MotionPhoto=\"1\"", "")
            ]);
            using var workspace = new TestFixtureWorkspace();
            string input = workspace.AllocateFilePath("unrelated-rdf-items", ".heic");
            await File.WriteAllBytesAsync(input, bytes);
            var facts = await new SourceInspector().InspectAsync(input);
            Assert.Equal(SourceProtocol.NonLive, facts.Protocol);
            Assert.Equal(ImageContainer.Heic, facts.PrimaryImage.Container);
            Assert.Null(facts.MotionVideo);
            Assert.Equal(SHA256.HashData(bytes), SHA256.HashData(await File.ReadAllBytesAsync(input)));
        }

        private static string Packet(string attributes, string body) =>
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            $"<rdf:Description rdf:about=\"\" {attributes}>{body}</rdf:Description></rdf:RDF></x:xmpmeta>";

        [Theory]
        [InlineData("http://ns.oplus.com/photos/1.0/camera/", "VideoLength", "99")]
        [InlineData("http://ns.oplus.com/photos/1.0/camera/", "MotionPhotoPrimaryPresentationTimestampUs", "0")]
        [InlineData("http://ns.oplus.com/photos/1.0/camera/", "MotionPhotoEnable", "True")]
        [InlineData("http://ns.vivo.com/photos/1.0/camera/", "VMotionPhotoVersion", "1")]
        [InlineData("http://ns.vivo.com/photos/1.0/camera/", "VMotionPhotoFlags", "0")]
        [InlineData("http://ns.vivo.com/photos/1.0/camera/", "VMotionPhotoSource", "1")]
        [InlineData("http://ns.vivo.com/photos/1.0/camera/", "VMediaKitVersion", "1.0")]
        public async Task Inspect_VendorOnlyHeifPacket_IsRelevantInEitherItemOrder(string uri, string local, string value)
        {
            string unrelated = Packet("xmlns:u=\"urn:ordinary\" u:Title=\"retained\"", "");
            string partial = Packet($"xmlns:p=\"{uri}\" p:{local}=\"{value}\"", "");
            using var workspace = new TestFixtureWorkspace();
            foreach (string[] packets in new[] { new[] { unrelated, partial }, new[] { partial, unrelated } })
            {
                string input = workspace.AllocateFilePath("vendor-packet", ".heic");
                await File.WriteAllBytesAsync(input, BuildHeif(packets));
                var error = await Assert.ThrowsAsync<SourceInspectionException>(() => new SourceInspector().InspectAsync(input));
                Assert.Equal(SourceInspectionFailureCategory.Malformed, error.Category);
                Assert.Equal(SourceInspectionStage.Protocol, error.Stage);
            }
        }

        [Fact]
        public async Task Inspect_HeifMotionItemWithoutCameraDeclaration_IsNotNonLive()
        {
            string partial = Packet($"xmlns:dir=\"{Container}\" xmlns:i=\"{Item}\"",
                "<dir:Directory><rdf:Seq><rdf:li><dir:Item i:Semantic=\"MotionPhoto\" i:Mime=\"video/mp4\" i:Length=\"4\"/></rdf:li></rdf:Seq></dir:Directory>");
            using var workspace = new TestFixtureWorkspace();
            string input = workspace.AllocateFilePath("motion-item-only", ".heic");
            await File.WriteAllBytesAsync(input, BuildHeif([partial]));
            var error = await Assert.ThrowsAsync<SourceInspectionException>(() => new SourceInspector().InspectAsync(input));
            Assert.Equal(SourceInspectionFailureCategory.Malformed, error.Category);
            Assert.Equal(SourceInspectionStage.Protocol, error.Stage);
        }

        [Theory]
        [InlineData("MicroVideoVersion")]
        [InlineData("MicroVideoPresentationTimestampUs")]
        [InlineData("VMotionPhotoSource")]
        [InlineData("VMediaKitVersion")]
        [InlineData("OLivePhotoVersion")]
        public async Task Inspect_MalformedXmpWithPartialLiveProperty_IsNotNonLive(string local)
        {
            using var workspace = new TestFixtureWorkspace();
            string input = workspace.AllocateFilePath("malformed-partial", ".jpg");
            string xml = Packet($"xmlns:g=\"{Camera}\" g:{local}=\"1\"", "<unclosed>");
            await File.WriteAllBytesAsync(input, SyntheticProtocolFixtures.CreateJpegWithXmp(xml));
            var error = await Assert.ThrowsAsync<SourceInspectionException>(() => new SourceInspector().InspectAsync(input));
            Assert.Equal(SourceInspectionFailureCategory.Ambiguous, error.Category);
            Assert.Equal(SourceInspectionStage.Metadata, error.Stage);
        }

        [Fact]
        public async Task Inspect_ExtendedXmpHugeDeclaredSize_RejectsBeforeDeclaredSizeAllocation()
        {
            using var workspace = new TestFixtureWorkspace();
            string input = workspace.AllocateFilePath("extended-xmp-capacity", ".jpg");
            SyntheticProtocolFixtures.CreateGoogleV2JpegExtendedXmpShadow(input);
            byte[] bytes = await File.ReadAllBytesAsync(input);
            byte[] header = Encoding.ASCII.GetBytes("http://ns.adobe.com/xmp/extension/\0");
            bool changed = false;
            for (int position = 2; position + 4 <= bytes.Length;)
            {
                Assert.Equal(0xff, bytes[position]);
                byte marker = bytes[position + 1];
                if (marker is 0xda or 0xd9) break;
                int length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(position + 2));
                if (marker == 0xe1 && bytes.AsSpan(position + 4, Math.Min(header.Length, length - 2)).SequenceEqual(header))
                {
                    BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(position + 4 + header.Length + 32), uint.MaxValue);
                    changed = true;
                    break;
                }
                position += 2 + length;
            }
            Assert.True(changed);
            await File.WriteAllBytesAsync(input, bytes);
            var error = await Assert.ThrowsAsync<SourceInspectionException>(() => new SourceInspector().InspectAsync(input));
            Assert.Equal(SourceInspectionFailureCategory.Malformed, error.Category);
            Assert.Equal(SourceInspectionStage.Metadata, error.Stage);
            Assert.Equal(SHA256.HashData(bytes), SHA256.HashData(await File.ReadAllBytesAsync(input)));
        }

        // Two formally owned mime items, each with its own iloc extent and cdsc edge.
        // This fixture has no image codec claim; P1 validates the HEIF item structure.
        private static byte[] BuildHeif(string[] packets)
        {
            byte[][] payloads = [[0x11, 0x22, 0x33, 0x44], .. packets.Select(Encoding.UTF8.GetBytes)];
            byte[] ftyp = Box("ftyp", [.. Encoding.ASCII.GetBytes("heic"), .. U32(0), .. Encoding.ASCII.GetBytes("mif1")]);
            byte[] Meta(uint payloadStart)
            {
                var infe = new List<byte[]>();
                var loc = new List<byte> { 0, 0, 0, 0, 0x44, 0 };
                loc.AddRange(U16((ushort)payloads.Length));
                var refs = new List<byte[]>();
                uint offset = payloadStart;
                for (ushort index = 0; index < payloads.Length; index++)
                {
                    ushort id = (ushort)(index + 1);
                    byte[] type = Encoding.ASCII.GetBytes(index == 0 ? "hvc1" : "mime");
                    byte[] mime = index == 0 ? [] : [.. Encoding.ASCII.GetBytes("application/rdf+xml"), 0];
                    infe.Add(Box("infe", [2, 0, 0, 0, .. U16(id), 0, 0, .. type, 0, .. mime]));
                    loc.AddRange([.. U16(id), 0, 0, 0, 1, .. U32(offset), .. U32((uint)payloads[index].Length)]);
                    offset += (uint)payloads[index].Length;
                    if (index > 0) refs.Add(Box("cdsc", [.. U16(id), 0, 1, 0, 1]));
                }
                return Box("meta", [0, 0, 0, 0,
                    .. Box("pitm", [0, 0, 0, 0, 0, 1]),
                    .. Box("iinf", [0, 0, 0, 0, .. U16((ushort)infe.Count), .. infe.SelectMany(x => x)]),
                    .. Box("iloc", [.. loc]),
                    .. Box("iref", [0, 0, 0, 0, .. refs.SelectMany(x => x)])]);
            }
            byte[] meta = Meta(0);
            meta = Meta(checked((uint)(ftyp.Length + meta.Length + 8)));
            return [.. ftyp, .. meta, .. Box("mdat", [.. payloads.SelectMany(x => x)])];
        }

        private static byte[] Box(string type, byte[] body) =>
            [.. U32(checked((uint)(8 + body.Length))), .. Encoding.ASCII.GetBytes(type), .. body];
        private static byte[] U16(ushort value) => [(byte)(value >> 8), (byte)value];
        private static byte[] U32(uint value)
        {
            byte[] bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            return bytes;
        }
    }

    // ==================== Merged from Media/SourceInspectorXmpTimingTests.cs ====================

    public sealed class SourceInspectorXmpTimingTests
    {
        private const string Camera = "http://ns.google.com/photos/1.0/camera/";
        private const string Oppo = "http://ns.oplus.com/photos/1.0/camera/";
        private const string Vivo = "http://ns.vivo.com/photos/1.0/camera/";
        private static string Field(string protocol) => protocol switch
        {
            "v1" => "g:MicroVideoPresentationTimestampUs",
            "oppo-primary" => "o:MotionPhotoPrimaryPresentationTimestampUs",
            _ => "g:MotionPhotoPresentationTimestampUs"
        };

        public static IEnumerable<object[]> InvalidTimingCases()
        {
            foreach (string protocol in new[] { "v1", "v2", "vivo", "oppo", "oppo-primary" })
                foreach (string variant in new[] { "decimal", "overflow", "empty", "duplicate-equal", "duplicate-conflict" })
                    yield return [protocol, variant];
        }

        [Theory]
        [MemberData(nameof(InvalidTimingCases))]
        public async Task Inspect_InvalidOptionalTiming_FailsClosed(string protocol, string variant)
        {
            string value = variant switch { "decimal" => "1.5", "overflow" => "9223372036854775808", "empty" => "", _ => "1" };
            string field = Field(protocol);
            string duplicate = variant.StartsWith("duplicate", StringComparison.Ordinal)
                ? $"<{field}>{(variant == "duplicate-conflict" ? "2" : "1")}</{field}>" : "";
            await RejectAsync(Build(protocol, $"{field}=\"{value}\"", duplicate),
                variant.StartsWith("duplicate", StringComparison.Ordinal) ? SourceInspectionFailureCategory.Ambiguous : SourceInspectionFailureCategory.Malformed,
                variant.StartsWith("duplicate", StringComparison.Ordinal) ? SourceInspectionStage.Metadata : SourceInspectionStage.Protocol);
        }

        [Theory]
        [InlineData("v1", false)]
        [InlineData("v1", true)]
        [InlineData("v2", false)]
        [InlineData("v2", true)]
        [InlineData("vivo", false)]
        [InlineData("vivo", true)]
        [InlineData("oppo", false)]
        [InlineData("oppo", true)]
        [InlineData("oppo-primary", false)]
        [InlineData("oppo-primary", true)]
        public async Task Inspect_TimingInAnotherDescription_CannotJoinProtocolOwner(string protocol, bool element)
        {
            string field = Field(protocol);
            string owner = element ? $"<rdf:Description><{field}>1</{field}></rdf:Description>"
                : $"<rdf:Description {field}=\"1\"/>";
            await RejectAsync(Build(protocol, "", "", owner),
                SourceInspectionFailureCategory.Ambiguous, SourceInspectionStage.Metadata);
        }

        [Theory]
        [InlineData("v1")]
        [InlineData("v2")]
        [InlineData("vivo")]
        [InlineData("oppo")]
        [InlineData("oppo-primary")]
        public async Task Inspect_ValidOptionalTiming_IsObserved(string protocol)
        {
            using var workspace = new TestFixtureWorkspace();
            string input = workspace.AllocateFilePath("valid-time", ".jpg");
            await File.WriteAllBytesAsync(input, Build(protocol, $"{Field(protocol)}=\"123\"", ""));
            var facts = await new SourceInspector().InspectAsync(input);
            Assert.Equal(123, facts.Timing.CoverTimestampUs);
            if (protocol == "oppo-primary") Assert.Equal(123, facts.Timing.PrimaryTimestampUs);
        }

        [Fact]
        public async Task Inspect_ValidV2_IgnoresSameOwnerV1CompatibilityTiming()
        {
            using var workspace = new TestFixtureWorkspace();
            string input = workspace.AllocateFilePath("v2-ignores-v1", ".jpg");
            await File.WriteAllBytesAsync(input, Build("v2", "g:MotionPhotoPresentationTimestampUs=\"123\" g:MicroVideoPresentationTimestampUs=\"not-a-number\"", ""));
            var facts = await new SourceInspector().InspectAsync(input);
            Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, facts.Protocol);
            Assert.Equal(123, facts.Timing.CoverTimestampUs);
        }

        private static async Task RejectAsync(byte[] bytes, SourceInspectionFailureCategory category, SourceInspectionStage stage)
        {
            using var workspace = new TestFixtureWorkspace();
            string input = workspace.AllocateFilePath("invalid-time", ".jpg");
            await File.WriteAllBytesAsync(input, bytes);
            var inspector = new SourceInspector();
            var error = await Assert.ThrowsAsync<SourceInspectionException>(() => inspector.InspectAsync(input));
            Assert.Equal(category, error.Category);
            Assert.Equal(stage, error.Stage);
            var planError = await Assert.ThrowsAsync<SourceInspectionException>(() => inspector.InspectWithPlanAsync(input));
            Assert.Equal(category, planError.Category);
            Assert.Equal(stage, planError.Stage);
            Assert.Equal(SHA256.HashData(bytes), SHA256.HashData(await File.ReadAllBytesAsync(input)));
            Assert.Single(Directory.GetFiles(workspace.RootDirectory));
        }

        private static byte[] Build(string protocol, string timing, string body, string otherOwner = "")
        {
            byte[] video = SyntheticProtocolFixtures.CreateMinimalMp4();
            string attributes = protocol == "v1"
                ? $"g:MicroVideo=\"1\" g:MicroVideoVersion=\"1\" g:MicroVideoOffset=\"{video.Length}\""
                : "g:MotionPhoto=\"1\" g:MotionPhotoVersion=\"1\"";
            if (protocol.StartsWith("oppo", StringComparison.Ordinal))
                attributes += $" o:MotionPhotoOwner=\"oplus\" o:OLivePhotoVersion=\"2\" o:VideoLength=\"{video.Length}\"";
            if (protocol == "vivo") attributes += " v:VMotionPhotoVersion=\"1\"";
            string directory = protocol == "v1" ? "" :
                "<dir:Directory><rdf:Seq>" +
                "<rdf:li><dir:Item i:Semantic=\"Primary\" i:Mime=\"image/jpeg\" i:Length=\"0\"/></rdf:li>" +
                $"<rdf:li><dir:Item i:Semantic=\"MotionPhoto\" i:Mime=\"video/mp4\" i:Length=\"{video.Length}\"/></rdf:li>" +
                "</rdf:Seq></dir:Directory>";
            if (protocol == "vivo")
                directory = directory.Replace(" i:Length=\"0\"", "", StringComparison.Ordinal)
                    .Replace($"i:Length=\"{video.Length}\"", $"i:Length=\"{video.Length}\" i:Padding=\"0\"", StringComparison.Ordinal);
            string xml = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">" +
                $"<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\" xmlns:g=\"{Camera}\" xmlns:o=\"{Oppo}\" xmlns:v=\"{Vivo}\" " +
                "xmlns:dir=\"http://ns.google.com/photos/1.0/container/\" xmlns:i=\"http://ns.google.com/photos/1.0/container/item/\">" +
                $"<rdf:Description {attributes} {timing}>{directory}{body}</rdf:Description>{otherOwner}</rdf:RDF></x:xmpmeta>";
            return [.. SyntheticProtocolFixtures.CreateJpegWithXmp(xml), .. video];
        }
    }
}

namespace LivePhotoBox.Core.Tests
{
    using System.Buffers.Binary;
    using System.Text;
    using System;
    using LivePhotoBox.Interop;
    using LivePhotoBox.Services.Protocols;
    using Xunit;

    // ==================== Merged from AppleMakerNoteReaderTests.cs ====================

    public sealed class AppleMakerNoteReaderTests
    {
        [Fact]
        public void ReadContentIdentifier_FromFormallyOwnedJpegMakerNote_ReturnsCid()
        {
            const string expected = "11111111-2222-3333-4444-555566667777";
            string temp = CreateTempFile();
            try
            {
                File.WriteAllBytes(temp, BuildOwnedJpeg(AppleMakerNoteWriter.BuildMakerNote(expected)));

                bool ok = AppleMakerNoteWriter.TryReadContentIdentifierFromImage(
                    temp, out string? cid, out string? error);

                Assert.True(ok, $"expected read success, error={error}");
                Assert.Equal(expected, cid);
            }
            finally
            {
                TryDelete(temp);
            }
        }

        [Fact]
        public void ReadContentIdentifier_RejectsUnownedMakerNoteBytes()
        {
            string temp = CreateTempFile();
            try
            {
                File.WriteAllBytes(temp, AppleMakerNoteWriter.BuildMakerNote(
                    "11111111-2222-3333-4444-555566667777"));

                Assert.False(AppleMakerNoteWriter.TryReadContentIdentifierFromImage(
                    temp, out _, out _));
            }
            finally
            {
                TryDelete(temp);
            }
        }

        [Fact]
        public void ReadContentIdentifier_RejectsMakerNoteOwnedOnlyByIfd0()
        {
            string temp = CreateTempFile();
            try
            {
                File.WriteAllBytes(temp, BuildIfd0OnlyJpeg(AppleMakerNoteWriter.BuildMakerNote(
                    "11111111-2222-3333-4444-555566667777")));

                Assert.False(AppleMakerNoteWriter.TryReadContentIdentifierFromImage(
                    temp, out _, out _));
            }
            finally
            {
                TryDelete(temp);
            }
        }

        [Fact]
        public void InjectMakerNote_RejectsMakerNoteOwnedOnlyByIfd0()
        {
            string temp = CreateTempFile();
            try
            {
                File.WriteAllBytes(temp, BuildIfd0OnlyJpeg(AppleMakerNoteWriter.BuildMakerNote(
                    "11111111-2222-3333-4444-555566667777")));

                Assert.False(LegacyAppleMakerNoteWriter.TryInjectIntoJpeg(
                    temp, AppleMakerNoteWriter.BuildMakerNote(
                        "AAAAAAAA-BBBB-CCCC-DDDD-EEEEFFFF0000"), out _));
            }
            finally
            {
                TryDelete(temp);
            }
        }

        [Fact]
        public void ReadContentIdentifier_RejectsDuplicateExifOwners()
        {
            string temp = CreateTempFile();
            try
            {
                byte[] first = AppleMakerNoteWriter.BuildMakerNote(
                    "11111111-2222-3333-4444-555566667777");
                byte[] second = AppleMakerNoteWriter.BuildMakerNote(
                    "AAAAAAAA-BBBB-CCCC-DDDD-EEEEFFFF0000");
                File.WriteAllBytes(temp, BuildOwnedJpeg(first, second));

                Assert.False(AppleMakerNoteWriter.TryReadContentIdentifierFromImage(
                    temp, out _, out _));
            }
            finally
            {
                TryDelete(temp);
            }
        }

        [Fact]
        public void StripThenRewrite_UsesTheSingleFormalExifOwner()
        {
            const string replacement = "AAAAAAAA-BBBB-CCCC-DDDD-EEEEFFFF0000";
            string temp = CreateTempFile();
            try
            {
                File.WriteAllBytes(temp, BuildOwnedJpeg(AppleMakerNoteWriter.BuildMakerNote(
                    "99999999-8888-7777-6666-555544443333")));
                Assert.True(LegacyAppleMakerNoteWriter.TryStripAppleLivePhotoEntries(
                    temp, out string? stripError), stripError);
                Assert.False(AppleMakerNoteWriter.TryReadContentIdentifierFromImage(
                    temp, out _, out _));

                Assert.True(LegacyAppleMakerNoteWriter.TryWriteContentIdentifier(
                    temp, replacement, out string? writeError), writeError);
                Assert.True(AppleMakerNoteWriter.TryReadContentIdentifierFromImage(
                    temp, out string? cid, out string? readError), readError);
                Assert.Equal(replacement, cid);
            }
            finally
            {
                TryDelete(temp);
            }
        }

        private static string CreateTempFile()
        {
            string dir = Path.Combine(Path.GetTempPath(), "lpb_mn_tests");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, $"{Guid.NewGuid():N}.jpg");
        }

        private static byte[] BuildOwnedJpeg(params byte[][] makerNotes)
        {
            if (makerNotes.Length == 1)
            {
                return AppleMakerNoteFixture.BuildJpegWithFormalExifMakerNote(makerNotes[0]);
            }

            var jpeg = new List<byte> { 0xFF, 0xD8 };
            foreach (byte[] makerNote in makerNotes)
            {
                byte[] tiff = new byte[44 + makerNote.Length];
                tiff[0] = (byte)'M';
                tiff[1] = (byte)'M';
                BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(2, 2), 42);
                BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(4, 4), 8);
                BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(8, 2), 1);
                BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(10, 2), 0x8769);
                BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(12, 2), 4);
                BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(14, 4), 1);
                BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(18, 4), 26);
                BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(22, 4), 0);
                BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(26, 2), 1);
                BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(28, 2), 0x927C);
                BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(30, 2), 7);
                BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(32, 4), (uint)makerNote.Length);
                BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(36, 4), 44);
                BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(40, 4), 0);
                makerNote.CopyTo(tiff, 44);

                jpeg.Add(0xFF);
                jpeg.Add(0xE1);
                int segmentLength = tiff.Length + 8;
                jpeg.Add((byte)(segmentLength >> 8));
                jpeg.Add((byte)segmentLength);
                jpeg.AddRange(Encoding.ASCII.GetBytes("Exif\0\0"));
                jpeg.AddRange(tiff);
            }
            jpeg.Add(0xFF);
            jpeg.Add(0xD9);
            return jpeg.ToArray();
        }

        private static byte[] BuildIfd0OnlyJpeg(byte[] makerNote)
        {
            byte[] tiff = new byte[26 + makerNote.Length];
            tiff[0] = (byte)'M';
            tiff[1] = (byte)'M';
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(2, 2), 42);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(4, 4), 8);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(8, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(10, 2), 0x927C);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(12, 2), 7);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(14, 4), (uint)makerNote.Length);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(18, 4), 26);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(22, 4), 0);
            makerNote.CopyTo(tiff, 26);

            var jpeg = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE1 };
            int segmentLength = tiff.Length + 8;
            jpeg.Add((byte)(segmentLength >> 8));
            jpeg.Add((byte)segmentLength);
            jpeg.AddRange(Encoding.ASCII.GetBytes("Exif\0\0"));
            jpeg.AddRange(tiff);
            jpeg.Add(0xFF);
            jpeg.Add(0xD9);
            return jpeg.ToArray();
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // Test cleanup failure must not hide assertion failures.
            }
        }
    }

    // ==================== Merged from HeifBoxParserDifferentialTests.cs ====================

    [Trait("Category", "NativeDifferential")]
    public sealed class HeifBoxParserDifferentialTests
    {
        private static byte[] CreateValidItemFile(string itemType, string? mimeType = null, bool includeExtraUnownedExif = false)
        {
            byte[] primaryMime = "image/heic\0"u8.ToArray();
            byte[] primaryInfePayload = new byte[2 + 2 + 4 + 1 + primaryMime.Length];
            BinaryPrimitives.WriteUInt16BigEndian(primaryInfePayload.AsSpan(0), 1);
            "mime"u8.CopyTo(primaryInfePayload.AsSpan(4));
            primaryMime.CopyTo(primaryInfePayload, 9);
            byte[] primaryInfe = BuildFullBox("infe", 2, 0, primaryInfePayload);

            byte[] itemTypeBytes = System.Text.Encoding.ASCII.GetBytes(itemType);
            byte[] mimeBytes = mimeType == null ? Array.Empty<byte>() : System.Text.Encoding.ASCII.GetBytes(mimeType + "\0");
            byte[] infePayload = new byte[2 + 2 + 4 + 1 + mimeBytes.Length];
            BinaryPrimitives.WriteUInt16BigEndian(infePayload.AsSpan(0), 42);
            itemTypeBytes.CopyTo(infePayload.AsSpan(4));
            mimeBytes.CopyTo(infePayload, 9);
            byte[] infe = BuildFullBox("infe", 2, 0, infePayload);
            byte[] extraInfe = Array.Empty<byte>();
            if (includeExtraUnownedExif)
            {
                byte[] extraPayload = new byte[2 + 2 + 4 + 1];
                BinaryPrimitives.WriteUInt16BigEndian(extraPayload.AsSpan(0), 43);
                "Exif"u8.CopyTo(extraPayload.AsSpan(4));
                extraInfe = BuildFullBox("infe", 2, 0, extraPayload);
            }
            byte[] iinfPayload = new byte[2 + primaryInfe.Length + infe.Length + extraInfe.Length];
            BinaryPrimitives.WriteUInt16BigEndian(iinfPayload.AsSpan(0), (ushort)(includeExtraUnownedExif ? 3 : 2));
            primaryInfe.CopyTo(iinfPayload, 2);
            infe.CopyTo(iinfPayload, 2 + primaryInfe.Length);
            if (includeExtraUnownedExif)
                extraInfe.CopyTo(iinfPayload, 2 + primaryInfe.Length + infe.Length);
            byte[] iinf = BuildFullBox("iinf", 0, 0, iinfPayload);

            byte[] ilocPayload = new byte[includeExtraUnownedExif ? 46 : 32];
            ilocPayload[0] = 0x44;
            BinaryPrimitives.WriteUInt16BigEndian(ilocPayload.AsSpan(2), (ushort)(includeExtraUnownedExif ? 3 : 2));
            BinaryPrimitives.WriteUInt16BigEndian(ilocPayload.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt16BigEndian(ilocPayload.AsSpan(8), 1);
            BinaryPrimitives.WriteUInt32BigEndian(ilocPayload.AsSpan(10), 0);
            BinaryPrimitives.WriteUInt32BigEndian(ilocPayload.AsSpan(14), 1);
            BinaryPrimitives.WriteUInt16BigEndian(ilocPayload.AsSpan(18), 42);
            BinaryPrimitives.WriteUInt16BigEndian(ilocPayload.AsSpan(22), 1);
            BinaryPrimitives.WriteUInt32BigEndian(ilocPayload.AsSpan(24), 100);
            BinaryPrimitives.WriteUInt32BigEndian(ilocPayload.AsSpan(28), 200);
            if (includeExtraUnownedExif)
            {
                BinaryPrimitives.WriteUInt16BigEndian(ilocPayload.AsSpan(32), 43);
                BinaryPrimitives.WriteUInt16BigEndian(ilocPayload.AsSpan(36), 1);
                BinaryPrimitives.WriteUInt32BigEndian(ilocPayload.AsSpan(38), 300);
                BinaryPrimitives.WriteUInt32BigEndian(ilocPayload.AsSpan(42), 100);
            }
            byte[] iloc = BuildFullBox("iloc", 0, 0, ilocPayload);
            byte[] pitm = BuildFullBox("pitm", 0, 0, [0, 1]);
            byte[] cdsc = BuildBox("cdsc", [0, 42, 0, 1, 0, 1]);
            byte[] iref = BuildFullBox("iref", 0, 0, cdsc);
            return [.. BuildBox("ftyp", new byte[16]), .. BuildFullBox("meta", 0, 0, [.. pitm, .. iinf, .. iloc, .. iref]), .. new byte[500]];
        }

        private static byte[] CreateValidExifFile()
        {
            return CreateValidItemFile("Exif");
        }

        private static byte[] BuildBox(string type, byte[] payload)
        {
            byte[] box = new byte[8 + payload.Length];
            BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
            box[4] = (byte)type[0];
            box[5] = (byte)type[1];
            box[6] = (byte)type[2];
            box[7] = (byte)type[3];
            payload.CopyTo(box, 8);
            return box;
        }

        private static byte[] BuildFullBox(string type, byte version, uint flags, byte[] payload)
        {
            byte[] fullPayload = new byte[4 + payload.Length];
            fullPayload[0] = version;
            fullPayload[1] = (byte)(flags >> 16);
            fullPayload[2] = (byte)(flags >> 8);
            fullPayload[3] = (byte)flags;
            payload.CopyTo(fullPayload, 4);
            return BuildBox(type, fullPayload);
        }

        [Fact]
        public void LocateExifItem_IsIdenticalToLegacyParser()
        {
            byte[] file = CreateValidExifFile();

            // Test Legacy C# parser
            bool legacySuccess = HeifBoxParser.TryLocateExifItem(file, out long legacyOffset, out long legacyLength, out string? legacyError);

            // Test Native C++ parser
            bool nativeSuccess = NativeHeifBoxParser.TryLocateExifItem(file, out long nativeOffset, out long nativeLength, out string? nativeError);

            Assert.True(legacySuccess, $"Legacy parser failed: {legacyError}");
            Assert.True(nativeSuccess, $"Native parser failed: {nativeError}");

            Assert.Equal(100L, legacyOffset);
            Assert.Equal(200L, legacyLength);

            Assert.Equal(legacyOffset, nativeOffset);
            Assert.Equal(legacyLength, nativeLength);
        }

        [Fact]
        public void LocateXmpItem_LocatesRdfMimeItem()
        {
            const ushort itemId = 43;
            byte[] contentType = "application/rdf+xml\0"u8.ToArray();
            byte[] infePayload = new byte[9 + contentType.Length];
            BinaryPrimitives.WriteUInt16BigEndian(infePayload.AsSpan(0), itemId);
            // item_protection_index remains zero at bytes 2..3.
            "mime"u8.CopyTo(infePayload.AsSpan(4));
            // Canonical infe v2 layout: empty item_name, then content_type.
            contentType.CopyTo(infePayload, 9);
            byte[] infe = BuildFullBox("infe", 2, 0, infePayload);

            byte[] iinfPayload = new byte[2 + infe.Length];
            BinaryPrimitives.WriteUInt16BigEndian(iinfPayload.AsSpan(0), 1);
            infe.CopyTo(iinfPayload, 2);
            byte[] iinf = BuildFullBox("iinf", 0, 0, iinfPayload);

            byte[] ilocPayload = new byte[18];
            ilocPayload[0] = (4 << 4) | 4; // offset_size=4, length_size=4
            BinaryPrimitives.WriteUInt16BigEndian(ilocPayload.AsSpan(2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(ilocPayload.AsSpan(4), itemId);
            BinaryPrimitives.WriteUInt16BigEndian(ilocPayload.AsSpan(8), 1); // extent_count
            BinaryPrimitives.WriteUInt32BigEndian(ilocPayload.AsSpan(10), 100);
            BinaryPrimitives.WriteUInt32BigEndian(ilocPayload.AsSpan(14), 200);
            byte[] iloc = BuildFullBox("iloc", 0, 0, ilocPayload);

            byte[] file = [.. BuildBox("ftyp", new byte[16]), .. BuildFullBox("meta", 0, 0, [.. iinf, .. iloc]), .. new byte[500]];

            Assert.True(NativeHeifBoxParser.TryLocateXmpItem(
                file, out long offset, out long length, out string? error), error);
            Assert.Equal(100L, offset);
            Assert.Equal(200L, length);
        }

        [Fact]
        [Trait("P7", "R1-C")]
        public void LocateExifItem_RejectsUnsupportedOrOutOfRangeIloc()
        {
            byte[] file = CreateValidExifFile();
            int iloc = file.AsSpan().IndexOf("iloc"u8) - 4;
            Assert.True(iloc >= 8);

            // iloc offset_size=3 is not a layout this implementation can safely
            // interpret. It must not guess a field width.
            file[iloc + 12] = 0x34;
            Assert.False(NativeHeifBoxParser.TryLocateExifItem(file, out _, out _, out _));

            file = CreateValidExifFile();
            iloc = file.AsSpan().IndexOf("iloc"u8) - 4;
            // extent_count is at box + 20 for this version-0, 4/4-byte fixture.
            BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(iloc + 20), 2);
            Assert.False(NativeHeifBoxParser.TryLocateExifItem(file, out _, out _, out _));

            file = CreateValidExifFile();
            iloc = file.AsSpan().IndexOf("iloc"u8) - 4;
            BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(iloc + 22), uint.MaxValue);
            Assert.False(NativeHeifBoxParser.TryLocateExifItem(file, out _, out _, out _));
        }

        [Fact]
        public void LocateItems_ValidGraphDistinguishesConfirmedAbsence()
        {
            byte[] noExif = CreateValidItemFile("mime", "image/jpeg");
            Assert.False(NativeHeifBoxParser.TryLocateExifItem(noExif, out _, out _, out string? exifError));
            Assert.Contains("Confirmed absent", exifError, StringComparison.Ordinal);

            byte[] noXmp = CreateValidExifFile();
            Assert.False(NativeHeifBoxParser.TryLocateXmpItem(noXmp, out _, out _, out string? xmpError));
            Assert.Contains("Confirmed absent", xmpError, StringComparison.Ordinal);
        }

        [Fact]
        [Trait("P7", "R1-C")]
        public void LocateItems_MalformedAuthoritativeGraphNeverReportsAbsence()
        {
            byte[] malformedIinf = CreateValidExifFile();
            int iinf = malformedIinf.AsSpan().IndexOf("iinf"u8) - 4;
            // The valid fixture contains two iinf entries (primary + Exif); use
            // a genuinely inconsistent count so the mutation cannot be a no-op.
            BinaryPrimitives.WriteUInt16BigEndian(malformedIinf.AsSpan(iinf + 12), 3);
            Assert.False(NativeHeifBoxParser.TryLocateExifItem(malformedIinf, out _, out _, out string? iinfError));
            Assert.DoesNotContain("Confirmed absent", iinfError, StringComparison.Ordinal);

            byte[] malformedIloc = CreateValidExifFile();
            int iloc = malformedIloc.AsSpan().IndexOf("iloc"u8) - 4;
            malformedIloc[iloc + 8] = 3;
            Assert.False(NativeHeifBoxParser.TryLocateExifItem(malformedIloc, out _, out _, out string? ilocError));
            Assert.DoesNotContain("Confirmed absent", ilocError, StringComparison.Ordinal);

            byte[] duplicateMeta = CreateValidExifFile();
            int meta = duplicateMeta.AsSpan().IndexOf("meta"u8) - 4;
            uint metaSize = BinaryPrimitives.ReadUInt32BigEndian(duplicateMeta.AsSpan(meta, 4));
            byte[] duplicated = [.. duplicateMeta[..meta], .. duplicateMeta.AsSpan(meta, (int)metaSize).ToArray(), .. duplicateMeta.AsSpan(meta, (int)metaSize).ToArray(), .. duplicateMeta[(int)(meta + metaSize)..]];
            Assert.False(NativeHeifBoxParser.TryLocateExifItem(duplicated, out _, out _, out string? duplicateError));
            Assert.DoesNotContain("Confirmed absent", duplicateError, StringComparison.Ordinal);

            byte[] truncatedChild = CreateValidExifFile();
            int infe = truncatedChild.AsSpan().IndexOf("infe"u8) - 4;
            uint infeSize = BinaryPrimitives.ReadUInt32BigEndian(truncatedChild.AsSpan(infe, 4));
            BinaryPrimitives.WriteUInt32BigEndian(truncatedChild.AsSpan(infe, 4), infeSize + 1);
            Assert.False(NativeHeifBoxParser.TryLocateExifItem(truncatedChild, out _, out _, out string? truncatedError));
            Assert.DoesNotContain("Confirmed absent", truncatedError, StringComparison.Ordinal);
        }

        [Fact]
        public void LocateExifItem_RejectsDuplicatePrimaryCdscRelation()
        {
            byte[] source = CreateValidExifFile();
            int iref = source.AsSpan().IndexOf("iref"u8) - 4;
            int meta = source.AsSpan().IndexOf("meta"u8) - 4;
            Assert.True(iref >= 8 && meta >= 8);
            int irefSize = checked((int)BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(iref, 4)));
            int metaSize = checked((int)BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(meta, 4)));
            const int cdscSize = 14;
            byte[] duplicate = new byte[source.Length + cdscSize];
            int insertion = iref + irefSize;
            Buffer.BlockCopy(source, 0, duplicate, 0, insertion);
            Buffer.BlockCopy(source, iref + 12, duplicate, insertion, cdscSize);
            Buffer.BlockCopy(source, insertion, duplicate, insertion + cdscSize, source.Length - insertion);
            BinaryPrimitives.WriteUInt32BigEndian(duplicate.AsSpan(iref, 4), checked((uint)(irefSize + cdscSize)));
            BinaryPrimitives.WriteUInt32BigEndian(duplicate.AsSpan(meta, 4), checked((uint)(metaSize + cdscSize)));

            Assert.False(NativeHeifBoxParser.TryLocateExifItem(duplicate, out _, out _, out string? error));
            Assert.DoesNotContain("Confirmed absent", error, StringComparison.Ordinal);
        }

        [Fact]
        public void LocateExifItem_RejectsExtraUnownedExifItem()
        {
            byte[] file = CreateValidItemFile("Exif", includeExtraUnownedExif: true);

            Assert.False(NativeHeifBoxParser.TryLocateExifItem(file, out _, out _, out string? error));
            Assert.DoesNotContain("Confirmed absent", error, StringComparison.Ordinal);
            Assert.Contains("multiple Exif", error, StringComparison.OrdinalIgnoreCase);
        }
    }
}
