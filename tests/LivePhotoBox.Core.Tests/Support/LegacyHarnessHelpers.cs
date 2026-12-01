namespace LivePhotoBox.Services.Protocols
{
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.IO;
    using System.Security.Cryptography;
    using System.Text;
    using System.Threading.Tasks;
    using System.Threading;
    using System;
    using LivePhotoBox.Interop;
    using LivePhotoBox.Media.Inspection;
    using LivePhotoBox.Media.Models;
    using LivePhotoBox.Models;

    // ==================== Merged from Support/LegacyAppleMakerNoteWriter.cs ====================

    /*
     * AppleMakerNoteWriter.cs
     *
     * 二进制重建最小 Apple MakerNote 并注入图片 EXIF（exiftool 无法凭空创建该结构，
     * 只会对已存在的 MakerNote 写字段）。
     *
     *   - 按真样本字节格式自建最小 Apple MakerNote，仅含 ContentIdentifier（0x0011），
     *     与最小样本 IMG_6675.JPG 逐字节对齐（70 字节）
     *   - 注入（JPEG）：把 MakerNote 条目（tag 0x927C，位于 ExifIFD）的 count/offset
     *     指向追加在 APP1 Exif 段末尾的新块并增长 APP1 段长；旧 MakerNote 成为孤儿字节，无害
     */
    internal static class LegacyAppleMakerNoteWriter
    {
        // 构造最小 Apple MakerNote 块（返回 70 字节，与最小样本 IMG_6675.JPG 一致）。
        public static byte[] BuildMakerNote(string contentId)
        {
            byte[] cidBytes = Encoding.ASCII.GetBytes(contentId + "\0"); // 37 bytes（UUID 36 + \0）

            // 头 10 + 版本 2 + "MM" 2 + 条目数 2 + 1 条 12 + next-IFD 4 = 32
            const int dataOffset = 10 + 2 + 2 + 2 + 12 + 4;
            int total = dataOffset + cidBytes.Length;      // 32 + 37 = 69
            int pad = (total % 2 == 0) ? 0 : 1;            // 对齐到偶数 = 70

            var ms = new MemoryStream(total + pad);
            ms.Write(Encoding.ASCII.GetBytes("Apple iOS\0"));
            ms.WriteByte(0x00);
            ms.WriteByte(0x01);
            ms.Write(Encoding.ASCII.GetBytes("MM"));

            WriteU16Be(ms, 1);                                                       // entry count = 1
            WriteEntry(ms, 0x0011, 2, (uint)cidBytes.Length, (uint)dataOffset);      // ContentIdentifier
            WriteU32Be(ms, 0);                                                      // next IFD = 0

            ms.Write(cidBytes);
            if (pad > 0) ms.WriteByte(0);

            return ms.ToArray();
        }

        // 构造含 HDRHeadroom(0x21) 与 HDRGain(0x30) 的 Apple MakerNote；
        // 传入 contentId 时额外携带 ContentIdentifier(0x0011)（顺序与真样本一致：0x0011 < 0x0021 < 0x0030）。
        // HDR 条目均为 SRATIONAL（type 10，8 字节 = 分子 int32 + 分母 int32）。
        // 无 CID 布局与最小样本一致：头 10 + 版本 2 + "MM" 2 + 条目数 2 + 2×12 + next-IFD 4 = 44，
        // 数据区自偏移 44 开始，每条 8 字节，总长 60。
        // 带 CID 布局：头 10 + 版本 2 + "MM" 2 + 条目数 2 + 3×12 + next-IFD 4 = 56，
        // 数据区自偏移 56 开始：CID（37 字节，按偶数对齐）→ HDRHeadroom 8 → HDRGain 8，总长 110。
        internal static byte[] BuildHdrMakerNote(
            HdrSignedRational hdrHeadroom, HdrSignedRational hdrGain, string? contentId = null)
        {
            if (!string.IsNullOrEmpty(contentId))
            {
                byte[] cidBytes = Encoding.ASCII.GetBytes(contentId + "\0"); // 37 bytes（UUID 36 + \0）
                const int entryCount = 3;
                const int ifdBytes = 2 + entryCount * 12 + 4; // count + 3×12 + next-IFD = 42
                const int dataStart = 10 + 2 + 2 + ifdBytes;  // 56
                int cidOffset = dataStart;
                int headroomOffset = (cidOffset + cidBytes.Length + 1) & ~1; // 偶数对齐
                int gainOffset = headroomOffset + 8;
                int totalWithCid = gainOffset + 8; // 110

                var msWithCid = new MemoryStream(totalWithCid);
                msWithCid.Write(Encoding.ASCII.GetBytes("Apple iOS\0"));
                msWithCid.WriteByte(0x00);
                msWithCid.WriteByte(0x01);
                msWithCid.Write(Encoding.ASCII.GetBytes("MM"));

                WriteU16Be(msWithCid, entryCount);
                WriteEntry(msWithCid, 0x0011, 2, (uint)cidBytes.Length, (uint)cidOffset);  // ContentIdentifier
                WriteEntry(msWithCid, 0x0021, 10, 1, (uint)headroomOffset);                // HDRHeadroom
                WriteEntry(msWithCid, 0x0030, 10, 1, (uint)gainOffset);                    // HDRGain
                WriteU32Be(msWithCid, 0);                                                  // next IFD = 0

                while (msWithCid.Position < cidOffset)
                {
                    msWithCid.WriteByte(0);
                }
                msWithCid.Write(cidBytes);
                while (msWithCid.Position < headroomOffset)
                {
                    msWithCid.WriteByte(0);
                }
                WriteU32Be(msWithCid, (uint)hdrHeadroom.Numerator);
                WriteU32Be(msWithCid, (uint)hdrHeadroom.Denominator);
                WriteU32Be(msWithCid, (uint)hdrGain.Numerator);
                WriteU32Be(msWithCid, (uint)hdrGain.Denominator);
                return msWithCid.ToArray();
            }

            const int headroomDataOffset = 10 + 2 + 2 + 2 + 2 * 12 + 4; // 44
            const int gainDataOffset = headroomDataOffset + 8;           // 52
            const int total = gainDataOffset + 8;                        // 60

            var ms = new MemoryStream(total);
            ms.Write(Encoding.ASCII.GetBytes("Apple iOS\0"));
            ms.WriteByte(0x00);
            ms.WriteByte(0x01);
            ms.Write(Encoding.ASCII.GetBytes("MM"));

            WriteU16Be(ms, 2);                                                         // entry count = 2
            WriteEntry(ms, 0x0021, 10, 1, (uint)headroomDataOffset);                  // HDRHeadroom
            WriteEntry(ms, 0x0030, 10, 1, (uint)gainDataOffset);                      // HDRGain
            WriteU32Be(ms, 0);                                                        // next IFD = 0

            WriteU32Be(ms, (uint)hdrHeadroom.Numerator);
            WriteU32Be(ms, (uint)hdrHeadroom.Denominator);
            WriteU32Be(ms, (uint)hdrGain.Numerator);
            WriteU32Be(ms, (uint)hdrGain.Denominator);

            return ms.ToArray();
        }

        /// <summary>
        /// 从图片（JPEG 或 HEIC）的 Apple MakerNote 中读取 ContentIdentifier（tag 0x0011，ASCII）。
        /// 供 HDR 转换在替换 MakerNote 前保留配对 UUID，避免 HDR 条目覆盖 CID。
        /// </summary>
        public static bool TryReadContentIdentifierFromImage(string imagePath, out string? contentId, out string? error)
        {
            contentId = null;
            error = null;
            try
            {
                var facts = NativeMediaService.InspectMediaAsync(imagePath)
                    .GetAwaiter().GetResult();
                if (!facts.PrimaryImage.IsPresent ||
                    facts.PrimaryImage.Container is not ImageContainer.Jpeg and not ImageContainer.Heic)
                {
                    error = "Native SourceInspector did not confirm a JPEG or HEIF image owner for ContentIdentifier.";
                    return false;
                }

                string? candidate = facts.PairingIdentifier;
                if (string.IsNullOrWhiteSpace(candidate) || !Guid.TryParseExact(candidate, "D", out _))
                {
                    error = "Native SourceInspector did not confirm a formally owned Apple ContentIdentifier.";
                    return false;
                }

                contentId = candidate;
                return true;
            }
            catch (SourceInspectionException ex)
            {
                error = $"Native SourceInspector rejected the image: {ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        // 将 MakerNote 块注入 JPEG 的 APP1 Exif 段。
        // 已有 0x927C 条目 → 重指向追加在段尾的新块；有 EXIF 但无条目 → 增长 ExifIFD
        // 新增条目（修正后续偏移）；无 EXIF → 新建最小 APP1 Exif。
        // 仅完全无法处理的结构返回 false。
        public static bool TryInjectIntoJpeg(string jpegPath, byte[] makerNote, out string? error)
        {
            error = null;
            try
            {
                byte[] data = File.ReadAllBytes(jpegPath);
                byte[]? grown = InjectIntoJpegBytes(data, makerNote, out error);
                if (grown == null)
                    return false;
                File.WriteAllBytes(jpegPath, grown);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 从图片文件（JPEG 或 HEIC）中字节级剥离 Apple 实况照片 MakerNote 条目：
        /// 0x0011 ContentIdentifier、0x0017 LivePhotoVideoIndex、0x0025（同类型 8 字节条目）、
        /// 0x002b PhotoIdentifier 及其数据区，保留非实况相机元数据。
        /// 保持 MakerNote 总长度不变（条目区前移、空位填 0x00、被删条目数据区清零），
        /// 因此不改变文件任何偏移——EXIF/ISOBMFF 结构完全不受影响。
        /// JPEG 与 HEIC 统一处理：直接定位 "Apple iOS\0" 签名块（MN 长度不变 → 无需解析容器）。
        /// 成功返回 true（无论是否找到目标条目）；失败返回 false 并给出 error。
        /// </summary>
        public static bool TryStripAppleLivePhotoEntries(string imagePath, out string? error)
        {
            error = null;
            try
            {
                byte[] data = File.ReadAllBytes(imagePath);
                int mnStart = FindAppleMakerNote(data);
                if (mnStart < 0)
                {
                    // 无 Apple MakerNote —— 无需剥离
                    return true;
                }

                // StripAppleLiveEntriesFromMakerNote 就地修改 data 并返回同一引用
                // （保持 MN 长度不变，不产生新数组），所以这里必须无条件写回。
                StripAppleLiveEntriesFromMakerNote(data, mnStart);
                File.WriteAllBytes(imagePath, data);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 向图片（JPEG 或 HEIC）写入 Apple ContentIdentifier（P2-6，HEIC 源苹果拆分配对）。
        /// 若文件内已存在 Apple MakerNote（拆分链路中的 HEIC/JPEG 单文件保留了源苹果的
        /// 58 条目相机 MN，CID 值被清空但条目仍在），就地将其重建为 70 字节最小 MakerNote
        /// （仅 0x0011 ContentIdentifier，与 BuildMakerNote 产物一致）。
        /// MakerNote 起点不变、文件总长不变 → 不破坏 EXIF/ISOBMFF 任何偏移，无需容器手术。
        /// 旧 MN 的剩余字节不再被引用，作为无害垃圾保留。
        /// 未找到 Apple MakerNote 时返回 false（调用方可用 TryInjectIntoJpeg 兜底 JPEG）。
        /// </summary>
        public static bool TryWriteContentIdentifier(string imagePath, string contentId, out string? error)
        {
            error = null;
            try
            {
                byte[] data = File.ReadAllBytes(imagePath);
                int mnStart = FindAppleMakerNote(data);
                if (mnStart < 0)
                {
                    error = "No existing Apple MakerNote found; cannot write ContentIdentifier in place.";
                    return false;
                }

                byte[] minimal = BuildMakerNote(contentId);
                if (mnStart + minimal.Length > data.Length)
                {
                    error = "Apple MakerNote region too small to rebuild.";
                    return false;
                }

                Array.Copy(minimal, 0, data, mnStart, minimal.Length);
                File.WriteAllBytes(imagePath, data);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        // 在 HEIC/HEIF 容器的 Exif item 中原位写入 Apple ContentIdentifier。
        // 不重编码像素：直接按 iloc 定位 Exif item，只重建其内部 TIFF 的 MakerNote，
        // 且要求新 TIFF 长度 ≤ 原 extent 长度，文件总长度与所有盒子偏移保持不变。
        // 因此 10-bit 子图、增益图（hdrgainmap）、辅助图、厂商私有数据全部原样保留。
        // 失败（未知结构 / 容量不足等）返回 false，交由上层回退 HDR 重编码。
        public static bool TryInjectAppleMakerNoteIntoHeic(string heicPath, string contentId, out string? error)
        {
            return TryInjectMakerNoteIntoHeic(heicPath, BuildMakerNote(contentId), out error);
        }

        // 将任意已构造的 Apple MakerNote 块原位注入 HEIC 的 Exif item。
        // 不重编码像素：按 iloc 定位 Exif item，重建其内部 TIFF 的 MakerNote，
        // 要求新 TIFF 长度 <= 原 extent 长度，文件总长度与所有盒子偏移保持不变。
        public static bool TryInjectMakerNoteIntoHeic(string heicPath, byte[] makerNote, out string? error)
        {
            error = null;
            try
            {
                if (!HeifBoxParser.TryLocateExifItem(heicPath, out long exifOffset, out long exifLength, out string? locateError))
                {
                    error = $"Exif item locate failed: {locateError}";
                    return false;
                }

                byte[] data = File.ReadAllBytes(heicPath);
                int itemStart = checked((int)exifOffset);
                int itemLen = checked((int)exifLength);
                if (itemStart + itemLen > data.Length)
                {
                    error = "Exif extent out of range.";
                    return false;
                }

                // Exif item payload: [32bit exif_tiff_header_offset]["Exif\0\0"][TIFF]
                if (itemLen < 10)
                {
                    error = "Exif item too short.";
                    return false;
                }

                int tiffHeaderOffset = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(itemStart, 4));
                int tiffStart = itemStart + 4 + tiffHeaderOffset;
                if (tiffStart + 8 > itemStart + itemLen)
                {
                    error = "Exif TIFF offset out of range.";
                    return false;
                }

                bool bigEndian = data[tiffStart] == (byte)'M' && data[tiffStart + 1] == (byte)'M';
                bool littleEndian = data[tiffStart] == (byte)'I' && data[tiffStart + 1] == (byte)'I';
                if (!bigEndian && !littleEndian)
                {
                    error = "Exif TIFF byte order unknown.";
                    return false;
                }

                int tiffLen = (itemStart + itemLen) - tiffStart;
                byte[] tiff = new byte[tiffLen];
                Array.Copy(data, tiffStart, tiff, 0, tiffLen);

                byte[]? newTiff = InjectMakerNoteIntoTiff(tiff, makerNote, out string? tiffError);
                if (newTiff == null)
                {
                    error = $"TIFF MakerNote injection failed: {tiffError}";
                    return false;
                }
                if (newTiff.Length > tiffLen)
                {
                    // 容量不足：把完整 Exif item payload（[offset=6]["Exif\0\0"][TIFF]）
                    // 追加到 mdat 末尾并重指 Exif item 的 iloc。追加的必须是完整 payload
                    // （含 4 字节 offset 头），否则后续解析器会把 TIFF 头当 offset 读错。
                    // 保留源 EXIF 全部数据（含缩略图 / UserComment / 厂商私有字段），
                    // 不移动其它 item 的数据。mdat 必须是最后一个顶层 box。
                    byte[] fullPayload = new byte[4 + 6 + newTiff.Length];
                    BinaryPrimitives.WriteInt32BigEndian(fullPayload.AsSpan(0, 4), 6);
                    "Exif\0\0"u8.CopyTo(fullPayload.AsSpan(4, 6));
                    newTiff.CopyTo(fullPayload.AsSpan(10));
                    if (TryRelocateExifToMdatEnd(
                        data, itemStart, itemLen, fullPayload, out byte[] relocated, out string? relocateError))
                    {
                        File.WriteAllBytes(heicPath, relocated);
                        return true;
                    }

                    error = $"New TIFF ({newTiff.Length} bytes) exceeds Exif item capacity ({tiffLen} bytes)"
                        + $" and relocation failed: {relocateError}";
                    return false;
                }

                // 原位写回，尾部零填充；文件长度与所有盒子偏移不变。
                Array.Copy(newTiff, 0, data, tiffStart, newTiff.Length);
                for (int i = tiffStart + newTiff.Length; i < itemStart + itemLen; i++)
                {
                    data[i] = 0;
                }

                File.WriteAllBytes(heicPath, data);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        // 在整文件中定位 Apple MakerNote：签名 "Apple iOS\0" + 0x00 0x01 + "MM"。
        private static int FindAppleMakerNote(byte[] data)
        {
            return FindAppleMakerNote(data, 0);
        }

        private static int FindAppleMakerNote(byte[] data, int start)
        {
            byte[] sig = "Apple iOS\0"u8.ToArray();
            for (int i = start; i + sig.Length + 4 <= data.Length; i++)
            {
                if (data[i] == (byte)'A' && data[i + 1] == (byte)'p')
                {
                    bool match = true;
                    for (int j = 0; j < sig.Length; j++)
                    {
                        if (data[i + j] != sig[j]) { match = false; break; }
                    }
                    if (match && data[i + sig.Length] == 0x00 && data[i + sig.Length + 1] == 0x01
                        && data[i + sig.Length + 2] == (byte)'M' && data[i + sig.Length + 3] == (byte)'M')
                    {
                        return i;
                    }
                    i += sig.Length - 1; // 跳过已检查前缀，加速扫描
                }
            }
            return -1;
        }

        // 在独立 TIFF 字节数组上：清除所有 0x927C MakerNote，再插入唯一一条 Apple MakerNote。
        private static byte[]? InjectMakerNoteIntoTiff(byte[] tiff, byte[] makerNote, out string? error)
        {
            error = null;
            if (tiff.Length < 8)
            {
                error = "TIFF too short.";
                return null;
            }

            bool bigEndian = tiff[0] == (byte)'M' && tiff[1] == (byte)'M';
            bool littleEndian = tiff[0] == (byte)'I' && tiff[1] == (byte)'I';
            if (!bigEndian && !littleEndian)
            {
                error = "TIFF byte order unknown.";
                return null;
            }

            int ifd0 = Read32(tiff, 4, bigEndian);
            if (ifd0 <= 0 || ifd0 + 2 > tiff.Length)
            {
                error = "IFD0 offset invalid.";
                return null;
            }

            byte[]? cleaned = RemoveMakerNotesFromTiff(tiff, ifd0, bigEndian, out error);
            if (cleaned == null)
            {
                return null;
            }

            // 删除条目后重新读取 ExifIFD 指针（偏移可能因前移而变化）。
            int exifPtr = -1;
            int exifPtrValuePos = FindEntryValue(cleaned, 0, ifd0, 0x8769, bigEndian);
            if (exifPtrValuePos >= 0)
            {
                exifPtr = Read32(cleaned, exifPtrValuePos, bigEndian);
            }

            return InsertMakerNoteEntryIntoTiff(cleaned, ifd0, exifPtr, makerNote, bigEndian, out error);
        }

        // 在独立 TIFF 上删除所有 0x927C MakerNote 条目，并回收其 out-of-line 数据区。
        // 华为等机型的厂商 MakerNote 常达数百字节，仅删条目不够，原位注入 HEIC 时
        // 必须连同数据区一起回收，才能让新 Apple MakerNote 在 Exif item 内放下。
        private static byte[]? RemoveMakerNotesFromTiff(byte[] tiff, int ifd0, bool bigEndian, out string? error)
        {
            error = null;
            var entryStarts = new System.Collections.Generic.List<int>();
            var dataRanges = new System.Collections.Generic.List<(int Start, int Length)>();
            var countPositions = new System.Collections.Generic.List<int>();
            var fixups = new System.Collections.Generic.List<(int Pos, int Value)>();
            var visited = new System.Collections.Generic.HashSet<int>();

            CollectMakerNoteCleanup(
                tiff, 0, ifd0, bigEndian,
                entryStarts, countPositions, fixups, visited, dataRanges);

            if (entryStarts.Count == 0)
            {
                return tiff; // 无 0x927C，原样返回
            }

            // 条目（各 12 字节）+ 数据区（变长）合并为删除区间。
            var intervals = new System.Collections.Generic.List<(int Start, int Length)>();
            foreach (int s in entryStarts)
            {
                intervals.Add((s, 12));
            }
            foreach (var range in dataRanges)
            {
                if (range.Length > 0) intervals.Add(range);
            }

            intervals.Sort((a, b) => a.Start.CompareTo(b.Start));
            var merged = new System.Collections.Generic.List<(int Start, int Length)>();
            foreach (var (s, l) in intervals)
            {
                if (merged.Count == 0 || s > merged[^1].Start + merged[^1].Length)
                {
                    merged.Add((s, l));
                }
                else
                {
                    var last = merged[^1];
                    merged[^1] = (last.Start, Math.Max(last.Length, (s + l) - last.Start));
                }
            }

            int totalRemoved = 0;
            foreach (var m in merged) totalRemoved += m.Length;
            byte[] cleaned = new byte[tiff.Length - totalRemoved];
            int src = 0, dst = 0;
            foreach (var (s, l) in merged)
            {
                int len = s - src;
                if (len > 0) { Array.Copy(tiff, src, cleaned, dst, len); dst += len; }
                src = s + l;
            }
            if (src < tiff.Length)
            {
                Array.Copy(tiff, src, cleaned, dst, tiff.Length - src);
            }

            int MapAbs(int absPos)
            {
                int shift = 0;
                foreach (var (s, l) in merged)
                {
                    if (s < absPos) shift += l; else break;
                }
                return absPos - shift;
            }

            // 修正指向删除点之后的所有偏移（out-of-line 数据 / next-IFD / 嵌套 IFD 指针）。
            foreach (var (pos, val) in fixups)
            {
                int newVal = val;
                foreach (var (s, l) in merged)
                {
                    if (s < val) newVal -= l; else break;
                }
                Write32(cleaned, MapAbs(pos), newVal, bigEndian);
            }

            // 各受影响 IFD 的条目数 -1。
            foreach (int cp in countPositions)
            {
                int p = MapAbs(cp);
                int cnt = Read16(cleaned, p, bigEndian);
                if (cnt > 0)
                {
                    WriteU16(cleaned, p, cnt - 1, bigEndian);
                }
            }

            return cleaned;
        }

        // TIFF-only 版的 InsertMakerNoteEntry（无 JPEG APP1 外壳）。
        private static byte[]? InsertMakerNoteEntryIntoTiff(
            byte[] tiff, int ifd0, int exifPtr, byte[] makerNote, bool bigEndian, out string? error)
        {
            error = null;
            int targetIfd = exifPtr > 0 ? exifPtr : ifd0; // 优先 ExifIFD，缺省用 IFD0
            int p = targetIfd;
            if (p + 2 > tiff.Length)
            {
                error = "IFD out of range.";
                return null;
            }
            int entryCount = Read16(tiff, p, bigEndian);
            if (entryCount <= 0 || entryCount > 256)
            {
                error = "Invalid IFD entry count.";
                return null;
            }

            int insertAtRel = targetIfd + 2 + entryCount * 12; // 原 next-IFD 位置
            int tiffLen = tiff.Length;
            if (insertAtRel <= 0 || insertAtRel >= tiffLen)
            {
                error = "MakerNote insertion point out of range.";
                return null;
            }
            int insertAt = insertAtRel; // tiff 基址为 0

            int pad = (tiffLen % 2 == 0) ? 0 : 1;
            int mnOffset = tiffLen + 12 + pad; // 相对 TIFF 起点的偏移

            // 1. 收集指向插入点之后的所有 TIFF 偏移（条目数据偏移 + next-IFD + 嵌套 IFD 指针）。
            var fixups = new System.Collections.Generic.List<(int Pos, int Value)>();
            var visited = new System.Collections.Generic.HashSet<int>();
            CollectIfdFixups(tiff, 0, ifd0, insertAtRel, bigEndian, fixups, visited);
            if (targetIfd != ifd0)
            {
                CollectIfdFixups(tiff, 0, targetIfd, insertAtRel, bigEndian, fixups, visited);
            }

            // 2. 构造新条目：tag 0x927C / type 7(UNDEFINED) / count / offset。
            byte[] entry = new byte[12];
            WriteU16(entry, 0, 0x927C, bigEndian);
            WriteU16(entry, 2, 7, bigEndian);
            Write32(entry, 4, makerNote.Length, bigEndian);
            Write32(entry, 8, mnOffset, bigEndian);

            // 3. 增长数组：插入 12 字节条目，TIFF 尾部追加 pad + MakerNote。
            byte[] grown = new byte[tiff.Length + 12 + pad + makerNote.Length];
            Array.Copy(tiff, 0, grown, 0, insertAt);
            Array.Copy(entry, 0, grown, insertAt, 12);
            Array.Copy(tiff, insertAt, grown, insertAt + 12, tiff.Length - insertAt);
            int mnInsertAt = tiffLen + 12; // 原 TIFF 末尾
            if (pad > 0) grown[mnInsertAt] = 0;
            Array.Copy(makerNote, 0, grown, mnInsertAt + pad, makerNote.Length);

            // 4. 修正插入点之后的偏移 +12。
            foreach (var (fixPos, fixVal) in fixups)
            {
                int newPos = fixPos < insertAt ? fixPos : fixPos + 12;
                Write32(grown, newPos, fixVal + 12, bigEndian);
            }

            // 5. 目标 IFD 条目数 +1。
            WriteU16(grown, targetIfd, entryCount + 1, bigEndian);

            return grown;
        }

        // 剥离 0x0011/0x0017/0x0025 条目：数据区清零 + 条目区压缩（保持 MN 总长不变）。
        // 无目标条目时返回原数组引用（不写盘）。
        private static byte[] StripAppleLiveEntriesFromMakerNote(byte[] data, int mnStart)
        {
            if (mnStart + 16 > data.Length) return data;
            int entryCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(mnStart + 14));
            if (entryCount == 0 || entryCount > 64) return data; // 防异常结构

            int entriesStart = mnStart + 16;
            int entriesLen = entryCount * 12;
            if (entriesStart + entriesLen + 4 > data.Length) return data;

            var keep = new System.Collections.Generic.List<int>(); // 保留条目下标
            for (int i = 0; i < entryCount; i++)
            {
                int e = entriesStart + i * 12;
                ushort tag = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(e));
                bool isLiveEntry = tag is 0x0011 or 0x0017 or 0x0025 or 0x002b;
                if (!isLiveEntry)
                {
                    keep.Add(i);
                    continue;
                }

                // 清零被删条目的数据区（仅当数据区不在条目区内）。
                ushort type = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(e + 2));
                uint count = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(e + 4));
                uint offset = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(e + 8));
                int dataLen = TypeToDataLength(type, count);
                // 条目里的 offset 相对 MakerNote 块起点（非文件起点）——必须加 mnStart。
                // 且数据区必须位于条目区+next-IFD 之后，防止误清内联值/条目区。
                long absData = (long)mnStart + offset;
                if (dataLen > 0
                    && offset >= (uint)(entriesStart - mnStart + entriesLen + 4)
                    && absData + dataLen <= data.Length)
                {
                    Array.Clear(data, (int)absData, dataLen);
                }
            }

            if (keep.Count == entryCount) return data; // 没有目标条目

            // 压缩条目区：剩余条目前移，空位填 0。
            for (int k = 0; k < keep.Count; k++)
            {
                int src = entriesStart + keep[k] * 12;
                int dst = entriesStart + k * 12;
                if (src != dst)
                {
                    Array.Copy(data, src, data, dst, 12);
                }
            }
            int newCount = keep.Count;
            int newEntriesLen = newCount * 12;
            int tail = entriesStart + entriesLen;
            for (int i = entriesStart + newEntriesLen; i < tail; i++)
            {
                data[i] = 0;
            }
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(mnStart + 14), (ushort)newCount);
            return data;
        }

        // EXIF type → 数据区字节数（type 2 ASCII 含 \0；16 = int64）。内联值（≤4 字节）返回 0。
        private static int TypeToDataLength(ushort type, uint count)
        {
            int unit = type switch
            {
                1 or 2 or 7 => 1,
                3 or 8 => 2,
                4 or 9 => 4,
                5 or 10 => 8,
                6 or 11 => 4,
                12 => 8,
                13 or 14 => 4,
                16 => 8,
                _ => 0
            };
            if (unit == 0) return 0;
            long len = (long)unit * count;
            return len > 4 ? (int)len : 0; // ≤4 字节时值内联在 value 字段，无独立数据区
        }

        // 在内存字节上完成注入（测试友好）。成功返回新字节数组，失败返回 null。
        internal static byte[]? InjectIntoJpegBytes(byte[] data, byte[] makerNote, out string? error)
        {
            error = null;
            int pos = 2; // after SOI
            bool foundExif = false;
            while (pos + 4 <= data.Length)
            {
                if (data[pos] != 0xFF)
                {
                    break; // 损坏或已进入熵编码，交给下方“无 Exif”分支决定
                }
                byte marker = data[pos + 1];
                if (marker == 0xD8) { pos += 2; continue; }
                if (marker >= 0xD0 && marker <= 0xD9) { pos += 2; continue; }
                if (marker == 0xDA || marker == 0xD9) break; // SOS / EOI：段扫描结束
                if (pos + 4 > data.Length) break;

                int segLen = (data[pos + 2] << 8) | data[pos + 3];
                if (segLen < 2 || pos + 2 + segLen > data.Length)
                {
                    break;
                }

                bool isExif = marker == 0xE1 && pos + 10 <= data.Length
                    && data[pos + 4] == (byte)'E' && data[pos + 5] == (byte)'x'
                    && data[pos + 6] == (byte)'i' && data[pos + 7] == (byte)'f'
                    && data[pos + 8] == 0 && data[pos + 9] == 0;

                if (isExif)
                {
                    foundExif = true;
                    int tiff = pos + 10;
                    if (tiff + 8 > data.Length)
                    {
                        error = "Truncated EXIF TIFF header";
                        return null;
                    }
                    bool bigEndian = data[tiff] == (byte)'M' && data[tiff + 1] == (byte)'M';
                    if (!bigEndian && !(data[tiff] == (byte)'I' && data[tiff + 1] == (byte)'I'))
                    {
                        error = "Unrecognized EXIF byte order";
                        return null;
                    }

                    int ifd0 = Read32(data, tiff + 4, bigEndian); // IFD0 偏移是 4 字节
                    // 在 IFD0 与 ExifIFD 里找 MakerNote 条目（tag 0x927C）。
                    int exifPtrValuePos = FindEntryValue(data, tiff, ifd0, 0x8769, bigEndian);
                    int exifPtr = exifPtrValuePos >= 0 ? Read32(data, exifPtrValuePos, bigEndian) : -1;
                    int makerNoteValuePos = FindEntryValue(data, tiff, ifd0, 0x927C, bigEndian);
                    if (makerNoteValuePos < 0 && exifPtr >= 0)
                    {
                        makerNoteValuePos = FindEntryValue(data, tiff, exifPtr, 0x927C, bigEndian);
                    }

                    if (makerNoteValuePos < 0)
                    {
                        // EXIF 存在但没有 0x927C 条目（原生小米/OPPO 等相机 JPEG）：
                        // 增长 ExifIFD（缺失时用 IFD0）新增一条，并把 MakerNote 块追加到
                        // APP1 Exif 段尾，修正所有指向插入点之后的 TIFF 偏移。
                        return InsertMakerNoteEntry(
                            data, tiff, segLen, ifd0, exifPtr, makerNote, bigEndian,
                            pos, out error);
                    }

                    // 已有 0x927C 条目（华为/荣耀原生相机 JPEG 常带 1~多个 MakerNote 条目）。
                    // iOS 只接受 ExifIFD 中「唯一一条」Apple MakerNote；重复条目会导致导入失败。
                    // 因此：删除所有 0x927C 条目，再按「无条目」路径在 ExifIFD 新增唯一一条。
                    byte[]? cleaned = RemoveAllMakerNoteEntries(
                        data, tiff, ifd0, bigEndian, out int removedCount, out error);
                    if (cleaned == null || removedCount == 0)
                    {
                        if (cleaned == null) return null;
                        return InsertMakerNoteEntry(
                            cleaned, tiff, segLen, ifd0, exifPtr, makerNote, bigEndian,
                            pos, out error);
                    }

                    int cleanedSegLen = segLen - 12 * removedCount;
                    int cleanedExifPtr = exifPtr;
                    int cleanedExifPos = FindEntryValue(cleaned, tiff, ifd0, 0x8769, bigEndian);
                    if (cleanedExifPos >= 0)
                    {
                        cleanedExifPtr = Read32(cleaned, cleanedExifPos, bigEndian);
                    }

                    return InsertMakerNoteEntry(
                        cleaned, tiff, cleanedSegLen, ifd0, cleanedExifPtr, makerNote,
                        bigEndian, pos, out error);
                }

                pos += 2 + segLen;
            }

            // 源 JPEG 没有 Exif（或结构不含可定位的 APP1）：新建最小 APP1 Exif，
            // 内含 IFD0 → tag 0x927C(MakerNote) → 70 字节 MakerNote 块。
            if (!foundExif)
            {
                byte[] app1 = BuildFreshExifApp1(makerNote);
                byte[] grown = new byte[data.Length + app1.Length];
                Array.Copy(data, 0, grown, 0, 2);                 // SOI
                Array.Copy(app1, 0, grown, 2, app1.Length);
                Array.Copy(data, 2, grown, 2 + app1.Length, data.Length - 2);
                return grown;
            }

            error = "EXIF APP1 found but MakerNote entry not found";
            return null;
        }

        // 删除所有 0x927C MakerNote 条目，返回新的字节数组；removedCount 为删除条数。
        // 删除会使后续字节前移 12 字节/条，因此同步修正各 IFD 的 next-IFD 指针与
        // out-of-line 数据偏移。未找到目标条目时返回原数组引用。
        private static byte[]? RemoveAllMakerNoteEntries(
            byte[] data, int tiff, int ifd0, bool bigEndian,
            out int removedCount, out string? error)
        {
            removedCount = 0;
            error = null;
            var removalStarts = new System.Collections.Generic.List<int>();
            var countPositions = new System.Collections.Generic.List<int>();
            var fixups = new System.Collections.Generic.List<(int Pos, int Value)>();
            var visited = new System.Collections.Generic.HashSet<int>();

            CollectMakerNoteCleanup(
                data, tiff, ifd0, bigEndian,
                removalStarts, countPositions, fixups, visited);

            if (removalStarts.Count == 0)
            {
                return data;
            }

            removalStarts.Sort();
            int[] removalRel = new int[removalStarts.Count];
            for (int i = 0; i < removalStarts.Count; i++)
            {
                removalRel[i] = removalStarts[i] - tiff;
            }

            // 重建去掉 12 字节条目区间的数组。
            byte[] cleaned = new byte[data.Length - 12 * removalStarts.Count];
            int src = 0, dst = 0;
            foreach (int r in removalStarts)
            {
                int len = r - src;
                if (len > 0)
                {
                    Array.Copy(data, src, cleaned, dst, len);
                    dst += len;
                }
                src = r + 12;
            }
            if (src < data.Length)
            {
                Array.Copy(data, src, cleaned, dst, data.Length - src);
            }

            // 绝对位置 → 删除后的新位置。
            int MapAbs(int absPos)
            {
                int shift = 0;
                foreach (int r in removalStarts)
                {
                    if (r < absPos) shift += 12;
                    else break;
                }
                return absPos - shift;
            }

            // 修正 out-of-line 偏移与 IFD 指针：指向删除点之后的值 -12/条。
            foreach (var (pos, val) in fixups)
            {
                int newVal = val;
                foreach (int r in removalRel)
                {
                    if (r < val) newVal -= 12;
                    else break;
                }
                Write32(cleaned, MapAbs(pos), newVal, bigEndian);
            }

            // 删除条目所在 IFD 的条目数 -1。
            foreach (int cp in countPositions)
            {
                int p = MapAbs(cp);
                int cnt = Read16(cleaned, p, bigEndian);
                if (cnt > 0)
                {
                    WriteU16(cleaned, p, cnt - 1, bigEndian);
                }
            }

            removedCount = removalStarts.Count;
            return cleaned;
        }

        // 递归收集 0x927C 条目位置、其 IFD count 位置，以及所有需要修正的
        // out-of-line 数据偏移 / next-IFD / ExifIFD/GPS/Interop/SubIFD 指针。
        private static void CollectMakerNoteCleanup(
            byte[] data, int tiff, int ifdRel, bool bigEndian,
            System.Collections.Generic.List<int> removalStarts,
            System.Collections.Generic.List<int> countPositions,
            System.Collections.Generic.List<(int Pos, int Value)> fixups,
            System.Collections.Generic.HashSet<int> visited,
            System.Collections.Generic.List<(int Start, int Length)>? dataRanges = null)
        {
            if (ifdRel <= 0 || !visited.Add(ifdRel)) return;
            int p = tiff + ifdRel;
            if (p + 2 > data.Length) return;
            int count = Read16(data, p, bigEndian);
            if (count <= 0 || count > 512) return;

            int nextIfdPos = p + 2 + count * 12;
            if (nextIfdPos + 4 <= data.Length)
            {
                int nextVal = Read32(data, nextIfdPos, bigEndian);
                fixups.Add((nextIfdPos, nextVal));
                if (nextVal > 0)
                {
                    CollectMakerNoteCleanup(
                        data, tiff, nextVal, bigEndian,
                        removalStarts, countPositions, fixups, visited, dataRanges);
                }
            }

            for (int i = 0; i < count; i++)
            {
                int e = p + 2 + i * 12;
                if (e + 12 > data.Length) break;
                ushort tag = Read16(data, e, bigEndian);
                ushort type = Read16(data, e + 2, bigEndian);
                int cnt = Read32(data, e + 4, bigEndian);
                int valuePos = e + 8;
                int off = Read32(data, valuePos, bigEndian);

                if (tag == 0x927C)
                {
                    removalStarts.Add(e);
                    countPositions.Add(p);
                    if (dataRanges != null)
                    {
                        int mnDataLen = cnt < 0 ? 0 : TypeToDataLength(type, (uint)cnt);
                        if (mnDataLen > 4 && off >= 0 && (long)tiff + off + mnDataLen <= data.Length)
                        {
                            dataRanges.Add((tiff + off, mnDataLen));
                        }
                    }
                    continue; // 该条目的 value 不参与偏移修正（条目本身被删除）
                }

                if (tag is 0x8769 or 0x8825 or 0xA005 or 0x014A)
                {
                    fixups.Add((valuePos, off));
                    if (off > 0 && (tag != 0x014A || cnt == 1))
                    {
                        CollectMakerNoteCleanup(
                            data, tiff, off, bigEndian,
                            removalStarts, countPositions, fixups, visited, dataRanges);
                    }
                    continue;
                }

                int dataLen = cnt < 0 ? 0 : TypeToDataLength(type, (uint)cnt);
                if (dataLen > 4)
                {
                    fixups.Add((valuePos, off));
                }
            }
        }

        // 在已有 EXIF 中新增 0x927C MakerNote 条目（增长目标 IFD + 修正偏移 + 段尾追加数据）。
        // 返回新字节数组；失败返回 null 并设置 error。
        private static byte[]? InsertMakerNoteEntry(
            byte[] data, int tiff, int segLen, int ifd0, int exifPtr, byte[] makerNote,
            bool bigEndian, int segmentStart, out string? error)
        {
            error = null;
            int targetIfd = exifPtr > 0 ? exifPtr : ifd0; // 优先 ExifIFD（标准位置），缺失用 IFD0
            int p = tiff + targetIfd;
            if (p + 2 > data.Length)
            {
                error = "IFD out of range";
                return null;
            }
            int entryCount = Read16(data, p, bigEndian);
            if (entryCount <= 0 || entryCount > 256)
            {
                error = "Invalid IFD entry count";
                return null;
            }

            int insertAtRel = targetIfd + 2 + entryCount * 12; // 目标 IFD 的 next-IFD 字段位置
            int tiffLen = segLen - 8;                          // 当前 TIFF 长度
            if (insertAtRel <= 0 || insertAtRel >= tiffLen)
            {
                error = "MakerNote insertion point out of range";
                return null;
            }
            int insertAt = tiff + insertAtRel;                 // 绝对文件偏移
            int pad = (tiffLen % 2 == 0) ? 0 : 1;
            int mnOffset = tiffLen + 12 + pad;                 // 追加后的 MakerNote 偏移（相对 TIFF）

            // 1. 收集所有指向插入点之后的 TIFF 偏移（条目数据偏移 + next-IFD + 嵌套 IFD 指针）。
            var fixups = new System.Collections.Generic.List<(int Pos, int Value)>();
            var visited = new System.Collections.Generic.HashSet<int>();
            CollectIfdFixups(data, tiff, ifd0, insertAtRel, bigEndian, fixups, visited);
            if (targetIfd != ifd0)
            {
                CollectIfdFixups(data, tiff, targetIfd, insertAtRel, bigEndian, fixups, visited);
            }

            // 2. 构造新条目（12 字节）：tag 0x927C / type 7(UNDEFINED) / count / offset。
            byte[] entry = new byte[12];
            WriteU16(entry, 0, 0x927C, bigEndian);
            WriteU16(entry, 2, 7, bigEndian);
            Write32(entry, 4, makerNote.Length, bigEndian);
            Write32(entry, 8, mnOffset, bigEndian);

            // 3. 插入 12 字节条目（在 APP1 内部），随后在 APP1 段尾真正“插入”pad + MakerNote
            //    （尾部整体后移，不能覆盖后续 APP2/XMP 等段）。
            int app1End = segmentStart + 2 + segLen; // 原 APP1 段尾（绝对偏移）
            int mnInsertAt = app1End + 12;           // 段尾后移 12 后的插入点
            byte[] grown = new byte[data.Length + 12 + pad + makerNote.Length];
            Array.Copy(data, 0, grown, 0, insertAt);
            Array.Copy(entry, 0, grown, insertAt, 12);
            Array.Copy(data, insertAt, grown, insertAt + 12, app1End - insertAt);
            if (pad > 0) grown[mnInsertAt] = 0;
            Array.Copy(makerNote, 0, grown, mnInsertAt + pad, makerNote.Length);
            Array.Copy(data, app1End, grown, mnInsertAt + pad + makerNote.Length, data.Length - app1End);

            // 4. 修正偏移：插入点之后的值 +12。
            foreach (var (fixPos, fixVal) in fixups)
            {
                int newPos = fixPos < insertAt ? fixPos : fixPos + 12;
                Write32(grown, newPos, fixVal + 12, bigEndian);
            }

            // 5. 目标 IFD 条目数 +1（新条目已插入到原 next-IFD 位置）。
            WriteU16(grown, tiff + targetIfd, entryCount + 1, bigEndian);

            // 6. 更新 APP1 段长。
            Write16(grown, segmentStart + 2, segLen + 12 + pad + makerNote.Length);
            return grown;
        }

        // 递归收集 IFD 内指向插入点之后的所有偏移（条目 out-of-line 数据偏移、
        // next-IFD 指针、ExifIFD/GPS/Interop/单值 SubIFD 指针），用于插入后统一 +12。
        private static void CollectIfdFixups(
            byte[] data, int tiff, int ifdRel, int insertAtRel, bool bigEndian,
            System.Collections.Generic.List<(int Pos, int Value)> fixups,
            System.Collections.Generic.HashSet<int> visited)
        {
            if (ifdRel <= 0 || !visited.Add(ifdRel)) return;
            int p = tiff + ifdRel;
            if (p + 2 > data.Length) return;
            int count = Read16(data, p, bigEndian);
            if (count <= 0 || count > 512) return;

            int nextIfdPos = p + 2 + count * 12;
            if (nextIfdPos + 4 <= data.Length)
            {
                int nextVal = Read32(data, nextIfdPos, bigEndian);
                if (nextVal >= insertAtRel) fixups.Add((nextIfdPos, nextVal));
                if (nextVal > 0) CollectIfdFixups(data, tiff, nextVal, insertAtRel, bigEndian, fixups, visited);
            }

            for (int i = 0; i < count; i++)
            {
                int e = p + 2 + i * 12;
                if (e + 12 > data.Length) break;
                ushort tag = Read16(data, e, bigEndian);
                ushort type = Read16(data, e + 2, bigEndian);
                int cnt = Read32(data, e + 4, bigEndian);
                int valuePos = e + 8;
                int off = Read32(data, valuePos, bigEndian);

                // 指向其他 IFD 的指针：ExifIFD / GPS / Interop / 单值 SubIFD。
                // 即使值内联（type=LONG, count=1）它也是偏移，必须修正并递归。
                if (tag is 0x8769 or 0x8825 or 0xA005 or 0x014A)
                {
                    if (off >= insertAtRel) fixups.Add((valuePos, off));
                    if (off > 0 && (tag != 0x014A || cnt == 1))
                    {
                        CollectIfdFixups(data, tiff, off, insertAtRel, bigEndian, fixups, visited);
                    }
                    continue;
                }

                int dataLen = cnt < 0 ? 0 : TypeToDataLength(type, (uint)cnt);
                if (dataLen <= 4) continue; // 普通内联值，无偏移
                if (off >= insertAtRel)
                {
                    fixups.Add((valuePos, off));
                }
            }
        }

        /// <summary>构造最小 APP1 Exif 段（含 FFE1 标记）：Exif\0\0 + TIFF(IFD0 → 0x927C → MakerNote)。</summary>
        private static byte[] BuildFreshExifApp1(byte[] makerNote)
        {
            const int tiffHeaderLen = 8;
            const int ifd0Len = 2 + 12 + 4;          // count + 1 entry + next-IFD
            int makerOffset = tiffHeaderLen + ifd0Len; // 26
            int tiffLen = makerOffset + makerNote.Length;
            int pad = tiffLen % 2;
            byte[] tiff = new byte[tiffLen + pad];
            tiff[0] = (byte)'M';
            tiff[1] = (byte)'M';
            Write16(tiff, 2, 0x002A);
            Write32(tiff, 4, 8, true);                // IFD0 偏移
            Write16(tiff, 8, 1);                      // entry count
            Write16(tiff, 10, 0x927C);                // MakerNote tag
            Write16(tiff, 12, 7);                     // type UNDEFINED
            Write32(tiff, 14, makerNote.Length, true);
            Write32(tiff, 18, makerOffset, true);
            Write32(tiff, 22, 0, true);               // next IFD
            Array.Copy(makerNote, 0, tiff, makerOffset, makerNote.Length);

            byte[] payload = new byte[6 + tiff.Length];
            payload[0] = (byte)'E'; payload[1] = (byte)'x'; payload[2] = (byte)'i';
            payload[3] = (byte)'f'; payload[4] = 0; payload[5] = 0;
            Array.Copy(tiff, 0, payload, 6, tiff.Length);

            byte[] seg = new byte[4 + payload.Length]; // FFE1 + 段长(2) + payload
            seg[0] = 0xFF;
            seg[1] = 0xE1;
            Write16(seg, 2, 2 + payload.Length);
            Array.Copy(payload, 0, seg, 4, payload.Length);
            return seg;
        }

        // 在 IFD 里找指定 tag 条目，返回其 value 字段的绝对文件偏移；找不到返回 -1。
        private static int FindEntryValue(byte[] data, int tiff, int ifdRel, ushort tag, bool bigEndian)
        {
            int p = tiff + ifdRel;
            if (p + 2 > data.Length) return -1;
            int count = Read16(data, p, bigEndian);
            for (int i = 0; i < count; i++)
            {
                int e = p + 2 + i * 12;
                if (e + 12 > data.Length) return -1;
                ushort t = Read16(data, e, bigEndian);
                if (t == tag) return e + 8; // value 字段位置
            }
            return -1;
        }

        private static void WriteEntry(Stream ms, ushort tag, ushort type, uint count, uint value)
        {
            WriteU16Be(ms, tag);
            WriteU16Be(ms, type);
            WriteU32Be(ms, count);
            WriteU32Be(ms, value);
        }

        private static void WriteU16Be(Stream ms, int v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)v);
            ms.Write(b);
        }

        private static void WriteU32Be(Stream ms, uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
            ms.Write(b);
        }

        private static ushort Read16(byte[] d, int off, bool bigEndian)
            => bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(off))
                         : BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(off));

        private static int Read32(byte[] d, int off, bool bigEndian)
            => bigEndian ? BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(off))
                         : BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(off));

        private static void Write16(byte[] d, int off, int v)
            => BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(off), (ushort)v); // 段长字段恒为大端

        private static void Write32(byte[] d, int off, int v, bool bigEndian)
        {
            if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(off), (uint)v);
            else BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(off), (uint)v);
        }

        private static void WriteU16(byte[] d, int off, int v, bool bigEndian)
        {
            if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(off), (ushort)v);
            else BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(off), (ushort)v);
        }

        // ── Exif item 扩容（mdat 末尾追加 + 重指 iloc）──────────────────────

        // 新 TIFF 超过原 Exif item 容量时，把新 TIFF 追加到 mdat 末尾（mdat 必须是
        // 最后一个顶层 box），再把 Exif item 的 iloc base_offset/extent length 指向
        // 追加的数据。其余 item 的数据与偏移完全不动；追加发生在 mdat 内部，
        // 顶层 box 链保持合法。旧 Exif 数据留在 mdat 内成为无害孤儿字节。
        private static bool TryRelocateExifToMdatEnd(
            byte[] data,
            long exifOffset,
            long exifLength,
            byte[] newTiff,
            out byte[] patched,
            out string? error)
        {
            patched = Array.Empty<byte>();
            error = null;
            try
            {
                // 1) 找 mdat 并确认它是最后一个顶层 box。
                int p = 0;
                int mdatStart = -1;
                long mdatSize = 0;
                int mdatHeader = 8;
                while (p + 8 <= data.Length)
                {
                    long size = HeifBoxParser.Read32(data, p);
                    string type = HeifBoxParser.ReadFourCc(data, p + 4);
                    int header = 8;
                    if (size == 1)
                    {
                        if (p + 16 > data.Length)
                        {
                            error = "Top-level 64-bit box header truncated.";
                            return false;
                        }
                        size = (long)HeifBoxParser.Read64(data, p + 8);
                        header = 16;
                    }
                    else if (size == 0)
                    {
                        size = data.Length - p;
                    }

                    if (size < header || p + size > data.Length)
                    {
                        error = "Top-level box malformed.";
                        return false;
                    }

                    if (type == "mdat")
                    {
                        mdatStart = p;
                        mdatSize = size;
                        mdatHeader = header;
                        if (p + size != data.Length)
                        {
                            error = "mdat is not the last top-level box; cannot relocate Exif item.";
                            return false;
                        }
                        break;
                    }
                    p += (int)size;
                }
                if (mdatStart < 0)
                {
                    error = "No mdat box found.";
                    return false;
                }

                // 2) 定位 meta -> iloc 里 Exif item 的 base_offset / extent length 字段。
                if (!HeifBoxParser.TryFindBox(
                    data, 0, data.Length, "meta", out int metaStart, out int metaLen, out int metaBodyStart))
                {
                    error = "No meta box found.";
                    return false;
                }

                int ilocBody = -1, ilocLen = 0;
                HeifBoxParser.TryWalkBoxes(
                    data, metaBodyStart + 4, metaStart + metaLen,
                    (type, body, len) =>
                    {
                        if (type == "iloc")
                        {
                            ilocBody = body;
                            ilocLen = len;
                        }
                    });
                if (ilocBody < 0)
                {
                    error = "No iloc box found.";
                    return false;
                }

                if (!TryFindExifIlocFields(
                    data, ilocBody, ilocLen, exifOffset, exifLength,
                    out int baseFieldPos, out int lengthFieldPos,
                    out int baseSize, out int lengthSize, out error))
                {
                    return false;
                }

                if (baseSize < 4)
                {
                    error = $"iloc base_offset size ({baseSize}) too small for relocated Exif item.";
                    return false;
                }
                if (lengthSize < 4)
                {
                    error = $"iloc extent length size ({lengthSize}) too small for new Exif item.";
                    return false;
                }

                // 3) 组装：原数据 + 新 TIFF 追加在 mdat 末尾。
                long newBase = mdatStart + mdatSize; // 原 mdat 末尾 = 追加位置
                patched = new byte[data.Length + newTiff.Length];
                Array.Copy(data, 0, patched, 0, data.Length);
                Array.Copy(newTiff, 0, patched, data.Length, newTiff.Length);

                // 4) 更新 mdat 长度字段（32-bit 或 64-bit）。
                if (mdatHeader == 8)
                {
                    long oldSize = HeifBoxParser.Read32(patched, mdatStart);
                    if (oldSize == 0)
                    {
                        // 原 size=0（延伸到 EOF）：改为显式 32-bit 长度。
                        long explicitSize = data.Length - mdatStart + newTiff.Length;
                        if (explicitSize > uint.MaxValue)
                        {
                            error = "mdat too large for 32-bit size field.";
                            return false;
                        }
                        WriteU32(patched, mdatStart, (uint)explicitSize);
                    }
                    else if (oldSize == 1)
                    {
                        error = "Unexpected 32-bit mdat size field.";
                        return false;
                    }
                    else
                    {
                        WriteU32(patched, mdatStart, (uint)(oldSize + newTiff.Length));
                    }
                }
                else
                {
                    long oldSize = (long)HeifBoxParser.Read64(patched, mdatStart + 8);
                    WriteU64(patched, mdatStart + 8, (ulong)(oldSize + newTiff.Length));
                }

                // 5) 重指 Exif item。
                WriteUInt(patched, baseFieldPos, newBase, baseSize);
                WriteUInt(patched, lengthFieldPos, newTiff.Length, lengthSize);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        // 把 HEIC 的 Exif item 规范化为标准布局：
        //   [32-bit exif_tiff_header_offset=6]["Exif\0\0"][TIFF]
        // heif-enc（libheif 定制版）对大端（MM）源 TIFF 会写成
        //   [32-bit offset=0][TIFF]（缺 "Exif\0\0" 前缀），部分解析器（iOS ImageIO
        // 等）按规范找不到前缀会放弃解析 EXIF，导致 MakerNote/ContentIdentifier
        // 无法读取、实况照片无法配对。此函数把非标准布局统一转为标准布局。
        // 已在标准布局时原样返回 true；需要改写时复用 mdat 末尾追加方案
        // （TryRelocateExifToMdatEnd），不移动其它 item 数据。
        public static bool TryNormalizeExifItem(string heicPath, out string? error)
        {
            error = null;
            try
            {
                if (!HeifBoxParser.TryLocateExifItem(heicPath, out long exifOffset, out long exifLength, out string? locateError))
                {
                    error = $"Exif item locate failed: {locateError}";
                    return false;
                }

                byte[] data = File.ReadAllBytes(heicPath);
                int itemStart = checked((int)exifOffset);
                int itemLen = checked((int)exifLength);
                if (itemStart + itemLen > data.Length)
                {
                    error = "Exif extent out of range.";
                    return false;
                }
                if (itemLen < 10)
                {
                    error = "Exif item too short.";
                    return false;
                }

                // 已带 "Exif\0\0" 前缀（标准）→ 无需处理。
                if (itemLen >= 10 && data.AsSpan(itemStart + 4, 6).SequenceEqual("Exif\0\0"u8))
                {
                    return true;
                }

                // 定位 TIFF 魔数（MM\0* / II*\0）。兼容三种 payload：
                //   [offset][TIFF]（heif-enc 原始输出）
                //   [offset]["Exif\0\0"][TIFF]（标准布局）
                //   [TIFF]（历史重定位产物——裸 TIFF，无 offset 头）
                // 一律从魔数起取 TIFF，重建标准布局，避免把 TIFF 头剥坏。
                int tiffStart = -1;
                for (int i = 0; i + 4 <= itemLen; i++)
                {
                    if (data[itemStart + i] == (byte)'M' && data[itemStart + i + 1] == (byte)'M'
                        && data[itemStart + i + 2] == 0 && data[itemStart + i + 3] == 0x2A)
                    {
                        tiffStart = i;
                        break;
                    }
                    if (data[itemStart + i] == (byte)'I' && data[itemStart + i + 1] == (byte)'I'
                        && data[itemStart + i + 2] == 0x2A && data[itemStart + i + 3] == 0)
                    {
                        tiffStart = i;
                        break;
                    }
                }
                if (tiffStart < 0)
                {
                    error = "Exif item contains no TIFF header.";
                    return false;
                }

                byte[] payload = data.AsSpan(itemStart + tiffStart, itemLen - tiffStart).ToArray();
                byte[] normalized = new byte[4 + 6 + payload.Length];
                BinaryPrimitives.WriteInt32BigEndian(normalized.AsSpan(0, 4), 6);
                "Exif\0\0"u8.CopyTo(normalized.AsSpan(4, 6));
                payload.CopyTo(normalized.AsSpan(10));

                if (!TryRelocateExifToMdatEnd(
                    data, itemStart, itemLen, normalized, out byte[] patched, out string? relocateError))
                {
                    error = $"Exif normalization failed: {relocateError}";
                    return false;
                }

                File.WriteAllBytes(heicPath, patched);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        // 在 iloc 里找绝对偏移与长度匹配 Exif item 的条目，返回其 base_offset
        // 字段与 extent length 字段的字节位置（供重写）。
        private static bool TryFindExifIlocFields(
            byte[] data,
            int body,
            int len,
            long wantOffset,
            long wantLength,
            out int baseFieldPos,
            out int lengthFieldPos,
            out int baseSize,
            out int lengthSize,
            out string? error)
        {
            baseFieldPos = -1;
            lengthFieldPos = -1;
            baseSize = 0;
            lengthSize = 0;
            error = null;

            int end = body + len;
            if (body + 6 > end)
            {
                error = "iloc too short.";
                return false;
            }

            int version = data[body] & 0xFF;
            int p = body + 4;
            int b0 = data[p] & 0xFF;
            int b1 = data[p + 1] & 0xFF;
            p += 2;
            int offsetSize = (b0 >> 4) & 0x0F;
            int lengthSizeX = b0 & 0x0F;
            int baseOffsetSize = (b1 >> 4) & 0x0F;
            int indexSize = b1 & 0x0F;

            int count;
            if (version < 2)
            {
                if (p + 2 > end)
                {
                    error = "iloc truncated.";
                    return false;
                }
                count = HeifBoxParser.Read16(data, p);
                p += 2;
            }
            else
            {
                if (p + 4 > end)
                {
                    error = "iloc truncated.";
                    return false;
                }
                count = checked((int)HeifBoxParser.Read32(data, p));
                p += 4;
            }

            for (int i = 0; i < count; i++)
            {
                if (version < 2)
                {
                    if (p + 2 > end)
                    {
                        error = "iloc item truncated.";
                        return false;
                    }
                    p += 2;
                }
                else
                {
                    if (p + 4 > end)
                    {
                        error = "iloc item truncated.";
                        return false;
                    }
                    p += 4;
                }

                if (version == 1 || version == 2)
                {
                    if (p + 2 > end)
                    {
                        error = "iloc item truncated.";
                        return false;
                    }
                    p += 2; // construction_method
                }

                if (p + 2 > end)
                {
                    error = "iloc item truncated.";
                    return false;
                }
                p += 2; // data_reference_index

                int baseField = p;
                long baseOffset = baseOffsetSize > 0 ? HeifBoxParser.ReadUInt(data, p, baseOffsetSize) : 0;
                p += baseOffsetSize;

                if (p + 2 > end)
                {
                    error = "iloc item truncated.";
                    return false;
                }
                int extentCount = HeifBoxParser.Read16(data, p);
                p += 2;

                for (int e = 0; e < extentCount; e++)
                {
                    if ((version == 1 || version == 2) && indexSize > 0)
                    {
                        if (p + indexSize > end)
                        {
                            error = "iloc extent truncated.";
                            return false;
                        }
                        p += indexSize;
                    }

                    long extentOffset = offsetSize > 0 ? HeifBoxParser.ReadUInt(data, p, offsetSize) : 0;
                    p += offsetSize;

                    int lengthField = p;
                    long extentLength = lengthSizeX > 0 ? HeifBoxParser.ReadUInt(data, p, lengthSizeX) : 0;
                    p += lengthSizeX;

                    if (e == 0 && baseOffset + extentOffset == wantOffset && extentLength == wantLength)
                    {
                        baseFieldPos = baseField;
                        lengthFieldPos = lengthField;
                        baseSize = baseOffsetSize;
                        lengthSize = lengthSizeX;
                        return true;
                    }
                }
            }

            error = "Exif item not found in iloc.";
            return false;
        }

        private static void WriteU64(byte[] d, int off, ulong v)
            => BinaryPrimitives.WriteUInt64BigEndian(d.AsSpan(off), v);

        private static void WriteU32(byte[] d, int off, uint v)
            => BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(off), v);

        private static void WriteUInt(byte[] d, int off, long v, int size)
        {
            for (int i = size - 1; i >= 0; i--)
            {
                d[off + i] = (byte)(v & 0xFF);
                v >>= 8;
            }
        }
    }

    // ==================== Merged from Support/LegacyMp4MdtaKeyStripper.cs ====================

    /*
     * Mp4MdtaKeyStripper.cs
     *
     * 按 key 名/值成对剔除 MP4/MOV moov>udta>meta 的 keys/ilst 中厂商实况照片 mdta 键，
     * 避免无协议拆分（keep 原样抽视频）产物仍带厂商实况数据。
     *
     *   - 不动视频编码与其它元数据
     *   - 成对删除 keys/ilst 命中条目，重算各级 box 大小，必要时修正 stco/co64 绝对偏移
     */
    internal static class LegacyMp4MdtaKeyStripper
    {
        /// <summary>
        /// 剔除 HUAWEI 实况照片私有键：key 名以 com.openharmony 开头，
        /// 或值包含 openharmony（覆盖 ©too=openharmony6 补丁产物）。
        /// </summary>
        public static bool TryStripHuaweiKeys(string path, out string? error)
            => TryStripMdtaKeys(path, static (name, value) =>
                name.StartsWith("com.openharmony", StringComparison.OrdinalIgnoreCase)
                || value.Contains("openharmony", StringComparison.OrdinalIgnoreCase), out error);

        /// <summary>
        /// 删除顶层 uuid box（user type 匹配，如 vivo ≤X200 的 vivoMediaExtInfo）。
        /// 无命中返回 true 且不写盘；命中时重写文件并修正 stco/co64 绝对偏移。
        /// </summary>
        public static bool TryStripUuidBox(string path, string userType, out string? error)
        {
            error = null;
            byte[] data;
            try { data = File.ReadAllBytes(path); }
            catch (Exception ex) { error = ex.Message; return false; }

            try
            {
                byte[]? result = StripUuidBoxes(data, userType);
                if (result == null) return true;
                string tmpPath = path + ".lpb_uuid_strip.tmp";
                File.WriteAllBytes(tmpPath, result);
                File.Move(tmpPath, path, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 删除 moov 中 stsd 含指定键片段的 meta 元数据轨（供拆分端清华为
        /// com.openharmony.timed_metadata.movingphoto 等单文件协议轨）。
        /// 无命中返回 true 且不写盘。
        /// </summary>
        public static bool TryStripTracks(string path, string[] stsdKeyFragments, out string? error)
        {
            error = null;
            byte[] data;
            try { data = File.ReadAllBytes(path); }
            catch (Exception ex) { error = ex.Message; return false; }

            try
            {
                byte[]? result = StripTracksWithKeys(data, stsdKeyFragments);
                if (result == null) return true;
                string tmpPath = path + ".lpb_track_strip.tmp";
                File.WriteAllBytes(tmpPath, result);
                File.Move(tmpPath, path, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 删除 moov 中 Apple Live Photo 的时序元数据轨（ContentDescribes /
        /// 封面轨：meta handler + stsd 含 live-photo-info 或 still-image-time）。
        /// </summary>
        public static bool TryStripMebxTracks(string path, out string? error)
            => TryStripTracks(path,
                ["com.apple.quicktime.live-photo-info", "com.apple.quicktime.still-image-time"],
                out error);

        /// <summary>
        /// 从文件剔除满足 <paramref name="shouldRemove"/> 的 mdta 键（成对删除 keys/ilst 条目）。
        /// 无命中时返回 true 且不写盘；命中时原地重写文件。失败返回 false 并给出 error。
        /// </summary>
        public static bool TryStripMdtaKeys(string path, Func<string, string, bool> shouldRemove, out string? error)
        {
            error = null;
            byte[] data;
            try { data = File.ReadAllBytes(path); }
            catch (Exception ex) { error = ex.Message; return false; }

            try
            {
                byte[]? stripped = Strip(data, shouldRemove);
                if (stripped == null)
                    return true; // 无命中，无需改动

                string tmpPath = path + ".lpb_mdta_strip.tmp";
                File.WriteAllBytes(tmpPath, stripped);
                File.Move(tmpPath, path, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        // 返回清理后的新字节数组；无命中返回 null。
        private static byte[]? Strip(byte[] data, Func<string, string, bool> shouldRemove)
        {
            int moov = FindTopLevelBox(data, 0, data.Length, "moov");
            if (moov < 0) return null;
            int moovSize = ReadBE32(data, moov);
            int moovEnd = moov + moovSize;

            // meta 的位置：ffmpeg 产物在 moov/udta/meta，iPhone 原厂在 moov/meta（直挂）。
            // meta 的子 box 起始：ffmpeg 产物带 version/flags（+12），iPhone 原厂不带（+8）。
            bool metaUnderUdta = false;
            int meta = -1, metaEnd = -1, metaChildrenStart = -1;
            int udta = FindChildBox(data, moov + 8, moovEnd, "udta");
            if (udta >= 0)
            {
                int udtaEnd = udta + ReadBE32(data, udta);
                meta = FindChildBox(data, udta + 8, udtaEnd, "meta");
            }
            if (meta < 0)
            {
                meta = FindChildBox(data, moov + 8, moovEnd, "meta");
            }
            else
            {
                metaUnderUdta = true;
            }
            if (meta < 0) return null;
            metaEnd = meta + ReadBE32(data, meta);
            metaChildrenStart = GetMetaChildrenStart(data, meta, metaEnd);

            int keys = FindChildBox(data, metaChildrenStart, metaEnd, "keys");
            int ilst = FindChildBox(data, metaChildrenStart, metaEnd, "ilst");
            if (keys < 0 || ilst < 0) return null;
            int keysEnd = keys + ReadBE32(data, keys);
            int ilstEnd = ilst + ReadBE32(data, ilst);

            // 1. 解析 keys 条目（key 名）
            var keyEntries = new List<BoxEntry>();
            int keyCount = ReadBE32(data, keys + 12);
            int p = keys + 16;
            for (int i = 0; i < keyCount && p + 8 <= keysEnd; i++)
            {
                int entrySize = ReadBE32(data, p);
                if (entrySize < 8 || p + entrySize > keysEnd) break;
                keyEntries.Add(new BoxEntry(p, entrySize, ReadKeyName(data, p, entrySize)));
                p += entrySize;
            }

            // 2. 解析 ilst 条目（index + data 值）
            var ilstItems = new List<IlstItem>();
            int ip = ilst + 8;
            while (ip + 8 <= ilstEnd)
            {
                int itemSize = ReadBE32(data, ip);
                if (itemSize < 12 || ip + itemSize > ilstEnd) break;
                int index = ReadBE32(data, ip + 4);
                string value = ReadIlstValue(data, ip + 8, ip + itemSize);
                ilstItems.Add(new IlstItem(ip, itemSize, index, value));
                ip += itemSize;
            }

            // 3. 配对判定：优先按 index 对齐，index 异常时退化为按顺序对齐
            var removeKey = new bool[keyEntries.Count];
            bool any = false;
            for (int i = 0; i < keyEntries.Count; i++)
            {
                int itemPos = -1;
                if (i < ilstItems.Count)
                {
                    int idx = ilstItems[i].Index;
                    itemPos = (idx >= 1 && idx <= ilstItems.Count && ilstItems[idx - 1].Index == idx) ? idx - 1 : i;
                }
                string value = itemPos >= 0 ? ilstItems[itemPos].Value : "";
                if (shouldRemove(keyEntries[i].Name, value))
                {
                    removeKey[i] = true;
                    any = true;
                }
            }
            if (!any) return null;

            // 4. 重建 keys
            byte[] newKeys = RebuildKeys(data, keyEntries, removeKey);

            // 5. 重建 ilst（index 重新按 1..N 编号）
            byte[] newIlst = RebuildIlst(data, ilstItems, keyEntries, removeKey);

            // 6. 重建 meta / udta / moov（保留其余子 box 原字节）
            byte[] newMeta = RebuildContainer(data, meta, metaEnd, metaChildrenStart, newKeys, keys, newIlst, ilst);
            byte[] newMoov;
            if (metaUnderUdta)
            {
                int udtaEnd = udta + ReadBE32(data, udta);
                byte[] newUdta = RebuildContainer(data, udta, udtaEnd, udta + 8, newMeta, meta, null, -1);
                newMoov = RebuildContainer(data, moov, moovEnd, moov + 8, newUdta, udta, null, -1);
            }
            else
            {
                newMoov = RebuildContainer(data, moov, moovEnd, moov + 8, newMeta, meta, null, -1);
            }

            // 7. 组装新文件
            int removedBytes = moovSize - newMoov.Length;
            byte[] result = new byte[data.Length - removedBytes];
            Array.Copy(data, 0, result, 0, moov);
            Array.Copy(newMoov, 0, result, moov, newMoov.Length);
            Array.Copy(data, moovEnd, result, moov + newMoov.Length, data.Length - moovEnd);

            // 8. 若删除后仍有指向 moov 之后数据的绝对偏移（moov 后置布局），
            //    stco/co64 需要同步减去被删除的字节数。
            if (removedBytes > 0)
                AdjustChunkOffsets(result, moov, moov, removedBytes);

            return result;
        }

        private static byte[]? StripUuidBoxes(byte[] data, string userType)
        {
            var targets = new List<(int Start, int Size)>();
            int pos = 0;
            while (pos + 8 <= data.Length)
            {
                int size = ReadBE32(data, pos);
                if (size < 8 || pos + size > data.Length) break;
                if (IsType(data, pos, "uuid") && size >= 24 && MatchesUserType(data, pos, userType))
                    targets.Add((pos, size));
                pos += size;
            }
            if (targets.Count == 0) return null;

            int removed = 0;
            using var ms = new MemoryStream(data.Length - targets[0].Size);
            int src = 0;
            int earliestStart = int.MaxValue;
            foreach (var t in targets)
            {
                ms.Write(data, src, t.Start - src);
                src = t.Start + t.Size;
                removed += t.Size;
                if (t.Start < earliestStart) earliestStart = t.Start;
            }
            ms.Write(data, src, data.Length - src);
            byte[] result = ms.ToArray();

            int moov = FindTopLevelBox(result, 0, result.Length, "moov");
            if (moov >= 0 && removed > 0)
                AdjustChunkOffsets(result, moov, earliestStart, removed);
            return result;
        }

        private static bool MatchesUserType(byte[] data, int boxStart, string userType)
        {
            for (int i = 0; i < userType.Length && i < 16; i++)
            {
                if (data[boxStart + 8 + i] != (byte)userType[i])
                    return false;
            }
            return true;
        }

        private static byte[]? StripTracksWithKeys(byte[] data, string[] stsdKeyFragments)
        {
            int moov = FindTopLevelBox(data, 0, data.Length, "moov");
            if (moov < 0) return null;
            int moovSize = ReadBE32(data, moov);
            int moovEnd = moov + moovSize;

            var remove = new HashSet<int>();
            int pos = moov + 8;
            while (pos + 8 <= moovEnd)
            {
                int size = ReadBE32(data, pos);
                if (size < 8 || pos + size > moovEnd) break;
                if (IsType(data, pos, "trak") && TrackContainsKeyFragment(data, pos, pos + size, stsdKeyFragments))
                    remove.Add(pos);
                pos += size;
            }
            if (remove.Count == 0) return null;

            using var ms = new MemoryStream(moovSize);
            ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(0); // size 占位
            ms.Write(data, moov + 4, 4);                                       // type
            int p = moov + 8;
            while (p + 8 <= moovEnd)
            {
                int size = ReadBE32(data, p);
                if (size < 8 || p + size > moovEnd) break;
                if (!remove.Contains(p))
                    ms.Write(data, p, size);
                p += size;
            }
            byte[] newMoov = ms.ToArray();
            WriteBE32(newMoov, 0, newMoov.Length);

            int removedBytes = moovSize - newMoov.Length;
            byte[] result = new byte[data.Length - removedBytes];
            Array.Copy(data, 0, result, 0, moov);
            Array.Copy(newMoov, 0, result, moov, newMoov.Length);
            Array.Copy(data, moovEnd, result, moov + newMoov.Length, data.Length - moovEnd);
            if (removedBytes > 0)
                AdjustChunkOffsets(result, moov, moov, removedBytes);
            return result;
        }

        // 判断 trak 是否为 meta 元数据轨，且 stsd 文本含任一指定键片段。
        private static bool TrackContainsKeyFragment(byte[] data, int trakStart, int trakEnd, string[] fragments)
        {
            int mdia = FindChildBox(data, trakStart + 8, trakEnd, "mdia");
            if (mdia < 0) return false;
            int mdiaEnd = mdia + ReadBE32(data, mdia);
            int hdlr = FindChildBox(data, mdia + 8, mdiaEnd, "hdlr");
            if (hdlr < 0 || hdlr + 20 > mdiaEnd) return false;
            // hdlr: size+type(8) + version/flags(4) + pre_defined(4) + handler_type(4)
            bool metaHandler = data[hdlr + 16] == (byte)'m' && data[hdlr + 17] == (byte)'e'
                && data[hdlr + 18] == (byte)'t' && data[hdlr + 19] == (byte)'a';
            if (!metaHandler) return false;

            string text = Encoding.ASCII.GetString(data, trakStart, trakEnd - trakStart);
            foreach (string fragment in fragments)
            {
                if (text.Contains(fragment, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        // ── 解析辅助 ──────────────────────────────────────────────────

        // meta 可能是 FullBox（子 box 从 +12 开始，ffmpeg 产物）或普通容器（+8，iPhone 原厂）。
        // 以 meta+8 处是否为合法子 box（size 合理 + 类型可打印）判断。
        private static int GetMetaChildrenStart(byte[] data, int metaStart, int metaEnd)
        {
            if (metaStart + 16 <= metaEnd)
            {
                int probeSize = ReadBE32(data, metaStart + 8);
                if (probeSize >= 8 && metaStart + 8 + probeSize <= metaEnd && IsPrintableType(data, metaStart + 12))
                    return metaStart + 8;
            }
            return metaStart + 12;
        }

        private static bool IsPrintableType(byte[] data, int off)
        {
            for (int i = 0; i < 4; i++)
            {
                byte c = data[off + i];
                if (c < 0x20 || c > 0x7E) return false;
            }
            return true;
        }

        // ffmpeg 风格：name 直接跟在 "mdta" 后（长度 = entrySize - 8）。
        // Apple 风格：entrySize 内为 [namespace 4][keySize 2][key]，检测到则按此解析。
        private static string ReadKeyName(byte[] data, int entryStart, int entrySize)
        {
            int nameLen = entrySize - 8;
            if (nameLen >= 6 && entrySize >= 14 + 2)
            {
                int appleLen = ReadBE16(data, entryStart + 12);
                if (appleLen > 0 && entryStart + 14 + appleLen == entryStart + entrySize)
                    return Encoding.UTF8.GetString(data, entryStart + 14, appleLen);
            }
            return nameLen > 0
                ? Encoding.UTF8.GetString(data, entryStart + 8, nameLen)
                : "";
        }

        private static string ReadIlstValue(byte[] data, int start, int end)
        {
            int cp = start;
            while (cp + 8 <= end)
            {
                int childSize = ReadBE32(data, cp);
                if (childSize < 8 || cp + childSize > end) break;
                if (IsType(data, cp, "data") && childSize >= 16)
                {
                    int valueLen = childSize - 16;
                    return valueLen > 0
                        ? Encoding.UTF8.GetString(data, cp + 16, valueLen)
                        : "";
                }
                cp += childSize;
            }
            return "";
        }

        private static byte[] RebuildKeys(byte[] data, List<BoxEntry> entries, bool[] remove)
        {
            int kept = 0;
            for (int i = 0; i < entries.Count; i++)
                if (!remove[i]) kept++;

            byte[] result = new byte[16 + TotalKeptBytes(entries, remove)];
            WriteBE32(result, 0, result.Length);
            WriteType(result, 4, "keys");
            WriteBE32(result, 8, 0); // version/flags
            WriteBE32(result, 12, kept);
            int pos = 16;
            for (int i = 0; i < entries.Count; i++)
            {
                if (remove[i]) continue;
                Array.Copy(data, entries[i].Start, result, pos, entries[i].Size);
                pos += entries[i].Size;
            }
            return result;
        }

        private static byte[] RebuildIlst(byte[] data, List<IlstItem> items, List<BoxEntry> keys, bool[] removeKey)
        {
            // 与 keys 按顺序对齐：keys[i] ↔ items[i]
            byte[] result = new byte[8 + TotalIlstKeptBytes(data, items, keys, removeKey)];
            WriteBE32(result, 0, result.Length);
            WriteType(result, 4, "ilst");
            int pos = 8;
            int newIndex = 1;
            for (int i = 0; i < items.Count; i++)
            {
                bool remove = i < keys.Count && removeKey[i];
                if (remove) continue;
                Array.Copy(data, items[i].Start, result, pos, items[i].Size);
                WriteBE32(result, pos + 4, newIndex); // 重新编号
                pos += items[i].Size;
                newIndex++;
            }
            return result;
        }

        // 重建容器 box（moov/udta/meta）：保留原顺序的全部子 box，仅替换指定两个。
        private static byte[] RebuildContainer(
            byte[] data, int boxStart, int boxEnd, int childrenStart,
            byte[]? replaceA, int replaceAPos, byte[]? replaceB, int replaceBPos)
        {
            using var ms = new MemoryStream(boxEnd - boxStart + 64);
            ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(0); // size 占位
            ms.Write(data, boxStart + 4, 4);                                   // type

            // 子 box 从 +12 开始说明是 FullBox（带 version/flags），补上这 4 字节；
            // iPhone 原厂 meta 无 version/flags（子 box 从 +8 开始），不补。
            if (childrenStart == boxStart + 12)
                ms.Write(data, boxStart + 8, 4);

            int pos = childrenStart;
            while (pos + 8 <= boxEnd)
            {
                int childSize = ReadBE32(data, pos);
                if (childSize < 8 || pos + childSize > boxEnd) break;
                if (pos == replaceAPos && replaceA != null)
                    ms.Write(replaceA, 0, replaceA.Length);
                else if (pos == replaceBPos && replaceB != null)
                    ms.Write(replaceB, 0, replaceB.Length);
                else
                    ms.Write(data, pos, childSize);
                pos += childSize;
            }

            byte[] result = ms.ToArray();
            WriteBE32(result, 0, result.Length);
            return result;
        }

        // 修正 stco/co64：删除位置（threshold）之后的绝对偏移统一减 removedBytes。
        private static void AdjustChunkOffsets(byte[] data, int moovStart, int threshold, int removedBytes)
        {
            int moovSize = ReadBE32(data, moovStart);
            int moovEnd = moovStart + moovSize;
            int pos = moovStart + 8;
            while (pos + 8 <= moovEnd)
            {
                int size = ReadBE32(data, pos);
                if (size < 8 || pos + size > moovEnd) break;
                if (IsType(data, pos, "trak"))
                    AdjustTrakChunkOffsets(data, pos, pos + size, threshold, removedBytes);
                pos += size;
            }
        }

        private static void AdjustTrakChunkOffsets(byte[] data, int trakStart, int trakEnd, int threshold, int removedBytes)
        {
            int mdia = FindChildBox(data, trakStart + 8, trakEnd, "mdia");
            if (mdia < 0) return;
            int mdiaEnd = mdia + ReadBE32(data, mdia);
            int minf = FindChildBox(data, mdia + 8, mdiaEnd, "minf");
            if (minf < 0) return;
            int minfEnd = minf + ReadBE32(data, minf);
            int stbl = FindChildBox(data, minf + 8, minfEnd, "stbl");
            if (stbl < 0) return;
            int stblEnd = stbl + ReadBE32(data, stbl);

            int stco = FindChildBox(data, stbl + 8, stblEnd, "stco");
            if (stco >= 0)
            {
                int count = ReadBE32(data, stco + 12);
                for (int i = 0; i < count; i++)
                {
                    int field = stco + 16 + i * 4;
                    if (field + 4 > stblEnd) break;
                    long off = ReadBE32(data, field);
                    if (off > threshold) WriteBE32(data, field, (int)(off - removedBytes));
                }
            }

            int co64 = FindChildBox(data, stbl + 8, stblEnd, "co64");
            if (co64 >= 0)
            {
                int count = ReadBE32(data, co64 + 12);
                for (int i = 0; i < count; i++)
                {
                    int field = co64 + 16 + i * 8;
                    if (field + 8 > stblEnd) break;
                    long off = ReadBE64(data, field);
                    if (off > threshold) WriteBE64(data, field, off - removedBytes);
                }
            }
        }

        private static int TotalKeptBytes(List<BoxEntry> entries, bool[] remove)
        {
            int total = 0;
            for (int i = 0; i < entries.Count; i++)
                if (!remove[i]) total += entries[i].Size;
            return total;
        }

        private static int TotalIlstKeptBytes(byte[] data, List<IlstItem> items, List<BoxEntry> keys, bool[] removeKey)
        {
            int total = 0;
            for (int i = 0; i < items.Count; i++)
            {
                if (i < keys.Count && removeKey[i]) continue;
                total += items[i].Size;
            }
            return total;
        }

        private static int FindTopLevelBox(byte[] data, int start, int end, string type)
        {
            int pos = start;
            while (pos + 8 <= end)
            {
                int size = ReadBE32(data, pos);
                if (size < 8 || pos + size > end) break;
                if (IsType(data, pos, type)) return pos;
                pos += size;
            }
            return -1;
        }

        private static int FindChildBox(byte[] data, int start, int end, string type)
        {
            int pos = start;
            while (pos + 8 <= end)
            {
                int size = ReadBE32(data, pos);
                if (size < 8 || pos + size > end) break;
                if (IsType(data, pos, type)) return pos;
                pos += size;
            }
            return -1;
        }

        private static bool IsType(byte[] data, int off, string type)
            => data[off + 4] == type[0] && data[off + 5] == type[1]
            && data[off + 6] == type[2] && data[off + 7] == type[3];

        private static void WriteType(byte[] data, int off, string type)
        {
            data[off] = (byte)type[0];
            data[off + 1] = (byte)type[1];
            data[off + 2] = (byte)type[2];
            data[off + 3] = (byte)type[3];
        }

        private static int ReadBE32(byte[] d, int off)
            => BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(off));

        private static int ReadBE16(byte[] d, int off)
            => BinaryPrimitives.ReadInt16BigEndian(d.AsSpan(off));

        private static long ReadBE64(byte[] d, int off)
            => BinaryPrimitives.ReadInt64BigEndian(d.AsSpan(off));

        private static void WriteBE32(byte[] d, int off, int v)
            => BinaryPrimitives.WriteInt32BigEndian(d.AsSpan(off), v);

        private static void WriteBE64(byte[] d, int off, long v)
            => BinaryPrimitives.WriteInt64BigEndian(d.AsSpan(off), v);

        private readonly record struct BoxEntry(int Start, int Size, string Name);

        private readonly record struct IlstItem(int Start, int Size, int Index, string Value);
    }

    // ==================== Merged from Support/LegacyVivoDualFileMetadataWriter.cs ====================

    /*
     * VivoDualFileMetadataWriter.cs
     *
     * vivo 旧格式双文件（≤X200 系列）配对元数据写入器。
     *
     *   - JPEG 尾部追加 vivo{JSON} 私有尾标
     *   - MP4 尾部追加 vivoMediaExtInfo uuid box
     *   - 两端共享同一个 com.android.camera.livephoto ID
     *   - 字节结构依据真机样本（designs/各个机型测试/双文件/）逆向得出
     */
    internal static class LegacyVivoDualFileMetadataWriter
    {
        /// <summary>JPEG 私有尾标 JSON（vivo{...} 整体）。</summary>
        private const string ImageJsonTemplate =
            "vivo{{\"com.vivo.gallery.livephoto.source\":4," +
            "\"com.vivo.gallery.livePhoto.rotationOffset\":0," +
            "\"com.vivo.gallery.livePhoto.rotationCheck\":3," +
            "\"com.android.camera.livephoto\":\"{0}\"," +
            "\"version\":2200}}";

        /// <summary>MP4 uuid box 内 JSON（vivo{...} 整体）。</summary>
        private const string VideoJsonTemplate =
            "vivo{{\"com.android.camera.livephoto\":\"{0}\"," +
            "\"version\":2016," +
            "\"com.vivo.gallery.livePhoto.newCoverTime\":0}}";

        /// <summary>uuid box 的用户类型（16 字节，ISOBMFF usertype 字段）。</summary>
        private static readonly byte[] UserTypeBytes =
            Encoding.ASCII.GetBytes("vivoMediaExtInfo");

        /// <summary>cameralbum! 之后的固定签名，来自真实样本。</summary>
        private static readonly byte[] TailSignature =
            [0x1B, 0x2A, 0x39, 0x48, 0x57, 0x66, 0x75, 0x84, 0x93, 0xA2, 0xB3];

        /// <summary>
        /// 给拆分输出的一对 JPG + MP4 写入 vivo 双文件配对标记。
        /// 生成新的 28 位小写十六进制配对 ID，写满图片尾标与视频 uuid box。
        /// </summary>
        /// <param name="imagePath">输出 JPEG 文件路径。</param>
        /// <param name="videoPath">输出 MP4 文件路径。</param>
        /// <param name="token">取消令牌。</param>
        public static async Task WritePairMetadataAsync(
            string imagePath,
            string videoPath,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            // 14 字节随机数 → 28 个十六进制字符，与真实样本 ID 长度一致。
            string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(14))
                .ToLowerInvariant();

            await AppendJpegTailAsync(imagePath, id, token);
            await AppendVideoUuidBoxAsync(videoPath, id, token);

            LogService.Split(
                $"vivo dual-file metadata written: ID={id}, image={Path.GetFileName(imagePath)}, video={Path.GetFileName(videoPath)}",
                LogLevel.Debug);
        }

        /// <summary>在 JPEG 文件末尾追加 vivo{JSON} 尾标。</summary>
        private static async Task AppendJpegTailAsync(
            string imagePath,
            string id,
            CancellationToken token)
        {
            byte[] json = Encoding.UTF8.GetBytes(
                string.Format(ImageJsonTemplate, id));
            byte[] tail = BuildTail(json);

            await using var fs = new FileStream(
                imagePath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await fs.WriteAsync(tail, token);
        }

        /// <summary>在 MP4 文件末尾追加 vivoMediaExtInfo uuid box。</summary>
        private static async Task AppendVideoUuidBoxAsync(
            string videoPath,
            string id,
            CancellationToken token)
        {
            // 防止输出视频本身残留旧 vivo 双文件 box（如 keep 原样输出路径）。
            if (!LegacyMp4MdtaKeyStripper.TryStripUuidBox(
                    videoPath, "vivoMediaExtInfo", out string? stripError))
            {
                LogService.Split(
                    $"vivo[video] existing vivoMediaExtInfo strip failed (non-fatal): {stripError}",
                    LogLevel.Warning);
            }

            byte[] json = Encoding.UTF8.GetBytes(
                string.Format(VideoJsonTemplate, id));
            byte[] payload = BuildTail(json);

            int boxSize = 8 + UserTypeBytes.Length + payload.Length;
            byte[] box = new byte[boxSize];
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)boxSize);
            box[4] = (byte)'u';
            box[5] = (byte)'u';
            box[6] = (byte)'i';
            box[7] = (byte)'d';
            UserTypeBytes.CopyTo(box, 8);
            payload.CopyTo(box, 8 + UserTypeBytes.Length);

            await using var fs = new FileStream(
                videoPath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await fs.WriteAsync(box, token);
        }

        /// <summary>
        /// 按真实样本结构构建 JSON 之后的尾巴：
        /// [4 字节长度 = JSON 去掉 "vivo" 后的字节数]
        /// cameralbum!
        /// [4 字节长度 = 19 + ID 字节数]
        /// ID
        /// FF FF FF FF
        /// [11 字节固定签名]
        /// </summary>
        private static byte[] BuildTail(byte[] json)
        {
            int idLen = GetLivePhotoIdLength(json);
            int len1 = json.Length - 4; // 去掉 "vivo" 前缀
            int len2 = 19 + idLen;      // cameralbum!(11) + 长度字段(4) + ID + FFFFFFFF(4)

            using var ms = new MemoryStream(
                json.Length + 4 + 11 + 4 + idLen + 4 + TailSignature.Length);
            ms.Write(json);

            Span<byte> lenBuf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)len1);
            ms.Write(lenBuf);
            ms.Write("cameralbum!"u8);
            BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)len2);
            ms.Write(lenBuf);

            // ID 在 JSON 内，需从 JSON 中按原样提取，避免手工拼接与编码不一致。
            int idStart = IndexOfLivePhotoId(json);
            if (idStart < 0)
            {
                throw new InvalidDataException(
                    "vivo JSON does not contain com.android.camera.livephoto ID.");
            }
            ms.Write(json, idStart, idLen);

            ReadOnlySpan<byte> terminator = [0xFF, 0xFF, 0xFF, 0xFF];
            ms.Write(terminator);
            ms.Write(TailSignature);
            return ms.ToArray();
        }

        /// <summary>计算 JSON 内配对 ID 的字节长度。</summary>
        private static int GetLivePhotoIdLength(byte[] json)
        {
            int start = IndexOfLivePhotoId(json);
            if (start < 0) return 0;
            int end = start;
            while (end < json.Length && json[end] != (byte)'"') end++;
            return end - start;
        }

        /// <summary>定位 JSON 中配对 ID 值第一个字符的位置。</summary>
        private static int IndexOfLivePhotoId(byte[] json)
        {
            const string key = "\"com.android.camera.livephoto\":\"";
            byte[] keyBytes = Encoding.UTF8.GetBytes(key);

            for (int i = 0; i <= json.Length - keyBytes.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < keyBytes.Length; j++)
                {
                    if (json[i + j] != keyBytes[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                {
                    return i + keyBytes.Length;
                }
            }
            return -1;
        }
    }
}

namespace LivePhotoBox.Interop
{
    using System.Buffers.Binary;
    using System.Runtime.InteropServices;
    using System.Text;
    using System;
    using LivePhotoBox.Models;
    using LivePhotoBox.Services;

    // ==================== Merged from Support/LegacyRawNativeMethods.cs ====================

    // Raw positive algorithm fixtures must never bind the production library.
    internal static class LegacyRawNativeMethods
    {
        internal static NativeResult CreateContext(nint options, out nint context)
            => TestHarnessNativeMethods.CreateContext(options, out context);
        internal static void DestroyContext(nint context) => TestHarnessNativeMethods.DestroyContext(context);
        internal static NativeResult GetLastError(nint context, nint buffer, nuint size, out nuint required)
            => TestHarnessNativeMethods.GetLastError(context, buffer, size, out required);

        [DllImport(TestHarnessNativeMethods.LibraryName, EntryPoint = "lpb_vivo_rewrite_image_metadata", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe NativeResult RewriteVivoImageMetadata(nint context, byte* input, nuint inputSize,
            byte* json, nuint jsonSize, int replace, byte* output, nuint outputSize, out nuint required);

        [DllImport(TestHarnessNativeMethods.LibraryName, EntryPoint = "lpb_vivo_rewrite_video_metadata", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe NativeResult RewriteVivoVideoMetadata(nint context, byte* input, nuint inputSize,
            byte* json, nuint jsonSize, byte* output, nuint outputSize, out nuint required);
    }

    // ==================== Merged from Support/NativeAppleMakerNoteWriter.cs ====================

    /// <summary>
    /// TEST-ONLY contract helper bound to the harness Native build
    /// (LivePhotoBox.Native.TestHarness.dll).  Lives in the test assembly so
    /// production code has no surface that can reach raw Apple MakerNote
    /// destructive primitives; the production DLL gates these behind an active
    /// cleanup-plan authority.
    /// </summary>
    internal static class NativeAppleMakerNoteWriter
    {
        /// <summary>Builds the minimal Apple MakerNote payload used by the rebuilt split writer.</summary>
        public static byte[] BuildContentIdentifierMakerNote(string contentId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
            byte[] cid = Encoding.ASCII.GetBytes(contentId + "\0");
            const int dataOffset = 32;
            byte[] makerNote = new byte[dataOffset + cid.Length + 1];
            Encoding.ASCII.GetBytes("Apple iOS\0").CopyTo(makerNote, 0);
            makerNote[10] = 0;
            makerNote[11] = 1;
            makerNote[12] = (byte)'M';
            makerNote[13] = (byte)'M';
            BinaryPrimitives.WriteUInt16BigEndian(makerNote.AsSpan(14, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(makerNote.AsSpan(16, 2), 0x0011);
            BinaryPrimitives.WriteUInt16BigEndian(makerNote.AsSpan(18, 2), 2);
            BinaryPrimitives.WriteUInt32BigEndian(makerNote.AsSpan(20, 4), (uint)cid.Length);
            BinaryPrimitives.WriteUInt32BigEndian(makerNote.AsSpan(24, 4), dataOffset);
            BinaryPrimitives.WriteUInt32BigEndian(makerNote.AsSpan(28, 4), 0);
            cid.CopyTo(makerNote, dataOffset);
            return makerNote;
        }

        [DllImport(TestHarnessNativeMethods.LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_apple_strip_live_photo_entries")]
        private static extern NativeResult LpbAppleStripLivePhotoEntries(
            nint context,
            ref byte data,
            nuint dataSize);

        [DllImport(TestHarnessNativeMethods.LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_apple_write_content_identifier", CharSet = CharSet.Ansi)]
        private static extern NativeResult LpbAppleWriteContentIdentifier(
            nint context,
            ref byte data,
            nuint dataSize,
            string contentId);

        [DllImport(TestHarnessNativeMethods.LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_apple_strip_live_photo_entries_selective")]
        private static extern NativeResult LpbAppleStripLivePhotoEntriesSelective(
            nint context,
            ref byte data,
            nuint dataSize,
            ushort[] authorizedTags,
            nuint authorizedCount,
            ushort[]? outStrippedTags,
            nuint maxStrippedTags,
            out nuint outStrippedCount);

        public static bool TryStripLivePhotoEntries(byte[] imageBytes, out string? error)
        {
            error = null;
            nint context = nint.Zero;
            try
            {
                if (TestHarnessNativeMethods.CreateContext(nint.Zero, out context) != NativeResult.Ok) return false;

                NativeResult res = LpbAppleStripLivePhotoEntries(
                    context,
                    ref MemoryMarshal.GetArrayDataReference(imageBytes),
                    (nuint)imageBytes.Length);

                if (res != NativeResult.Ok)
                {
                    error = ReadLastError(context) ?? $"Native error {res}";
                    return false;
                }
                return true;
            }
            finally
            {
                if (context != nint.Zero) { TestHarnessNativeMethods.DestroyContext(context); }
            }
        }

        public static bool TryStripLivePhotoEntriesSelective(byte[] imageBytes, ushort[] authorizedTags, out string? error)
        {
            error = null;
            nint context = nint.Zero;
            try
            {
                if (TestHarnessNativeMethods.CreateContext(nint.Zero, out context) != NativeResult.Ok) return false;

                NativeResult res = LpbAppleStripLivePhotoEntriesSelective(
                    context,
                    ref MemoryMarshal.GetArrayDataReference(imageBytes),
                    (nuint)imageBytes.Length,
                    authorizedTags,
                    (nuint)authorizedTags.Length,
                    null,
                    0,
                    out _);

                if (res != NativeResult.Ok)
                {
                    error = ReadLastError(context) ?? $"Native error {res}";
                    return false;
                }
                return true;
            }
            finally
            {
                if (context != nint.Zero) { TestHarnessNativeMethods.DestroyContext(context); }
            }
        }

        public static bool TryWriteContentIdentifier(byte[] imageBytes, string contentId, out string? error)
        {
            error = null;
            nint context = nint.Zero;
            try
            {
                if (TestHarnessNativeMethods.CreateContext(nint.Zero, out context) != NativeResult.Ok) return false;

                NativeResult res = LpbAppleWriteContentIdentifier(
                    context,
                    ref MemoryMarshal.GetArrayDataReference(imageBytes),
                    (nuint)imageBytes.Length,
                    contentId);

                if (res != NativeResult.Ok)
                {
                    error = ReadLastError(context) ?? $"Native error {res}";
                    return false;
                }
                return true;
            }
            finally
            {
                if (context != nint.Zero) { TestHarnessNativeMethods.DestroyContext(context); }
            }
        }

        [DllImport(TestHarnessNativeMethods.LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_apple_inject_makernote_jpeg")]
        private static extern unsafe NativeResult lpb_apple_inject_makernote_jpeg(
            nint context, byte* input, nuint inputSize, byte* makernote, nuint makernoteSize, byte* output, nuint outputSize, out nuint outWritten);

        [DllImport(TestHarnessNativeMethods.LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_apple_inject_makernote_heic")]
        private static extern unsafe NativeResult lpb_apple_inject_makernote_heic(
            nint context, byte* input, nuint inputSize, byte* makernote, nuint makernoteSize, byte* output, nuint outputSize, out nuint outWritten);

        public static unsafe bool TryInjectMakerNoteIntoJpeg(byte[] imageBytes, byte[] makerNote, out byte[]? output, out string? error)
        {
            output = null;
            error = null;
            nint context = nint.Zero;
            try
            {
                if (TestHarnessNativeMethods.CreateContext(nint.Zero, out context) != NativeResult.Ok) return false;

                int expectedSize = imageBytes.Length + makerNote.Length + 1024;
                byte[] outBuf = new byte[expectedSize];
                NativeResult res;
                nuint written;

                fixed (byte* pIn = imageBytes)
                fixed (byte* pMn = makerNote)
                fixed (byte* pOut = outBuf)
                {
                    res = lpb_apple_inject_makernote_jpeg(
                        context, pIn, (nuint)imageBytes.Length, 
                        pMn, (nuint)makerNote.Length, 
                        pOut, (nuint)outBuf.Length, out written);
                }

                if (res == NativeResult.BufferTooSmall)
                {
                    outBuf = new byte[(int)written];
                    fixed (byte* pIn = imageBytes)
                    fixed (byte* pMn = makerNote)
                    fixed (byte* pOut = outBuf)
                    {
                        res = lpb_apple_inject_makernote_jpeg(
                            context, pIn, (nuint)imageBytes.Length, 
                            pMn, (nuint)makerNote.Length, 
                            pOut, (nuint)outBuf.Length, out written);
                    }
                }

                if (res == NativeResult.Ok)
                {
                    output = new byte[(int)written];
                    Array.Copy(outBuf, output, (int)written);
                    return true;
                }
                error = ReadLastError(context) ?? $"Native error {res}";
                return false;
            }
            finally
            {
                if (context != nint.Zero) { TestHarnessNativeMethods.DestroyContext(context); }
            }
        }

        public static unsafe bool TryInjectMakerNoteIntoHeic(byte[] imageBytes, byte[] makerNote, out byte[]? output, out string? error)
        {
            output = null;
            error = null;
            nint context = nint.Zero;
            try
            {
                if (TestHarnessNativeMethods.CreateContext(nint.Zero, out context) != NativeResult.Ok) return false;

                int expectedSize = imageBytes.Length + makerNote.Length + 1024;
                byte[] outBuf = new byte[expectedSize];
                NativeResult res;
                nuint written;

                fixed (byte* pIn = imageBytes)
                fixed (byte* pMn = makerNote)
                fixed (byte* pOut = outBuf)
                {
                    res = lpb_apple_inject_makernote_heic(
                        context, pIn, (nuint)imageBytes.Length, 
                        pMn, (nuint)makerNote.Length, 
                        pOut, (nuint)outBuf.Length, out written);
                }

                if (res == NativeResult.BufferTooSmall)
                {
                    outBuf = new byte[(int)written];
                    fixed (byte* pIn = imageBytes)
                    fixed (byte* pMn = makerNote)
                    fixed (byte* pOut = outBuf)
                    {
                        res = lpb_apple_inject_makernote_heic(
                            context, pIn, (nuint)imageBytes.Length, 
                            pMn, (nuint)makerNote.Length, 
                            pOut, (nuint)outBuf.Length, out written);
                    }
                }

                if (res == NativeResult.Ok)
                {
                    output = new byte[(int)written];
                    Array.Copy(outBuf, output, (int)written);
                    return true;
                }
                error = ReadLastError(context) ?? $"Native error {res}";
                return false;
            }
            finally
            {
                if (context != nint.Zero) { TestHarnessNativeMethods.DestroyContext(context); }
            }
        }

        private static string? ReadLastError(nint context)
        {
            NativeResult sizeResult = TestHarnessNativeMethods.GetLastError(
                context, nint.Zero, 0, out nuint requiredSize);
            if (sizeResult != NativeResult.BufferTooSmall || requiredSize <= 1)
                return null;

            nint buffer = Marshal.AllocHGlobal(checked((nint)requiredSize));
            try
            {
                return TestHarnessNativeMethods.GetLastError(context, buffer, requiredSize, out _) == NativeResult.Ok
                    ? Marshal.PtrToStringUTF8(buffer)
                    : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    // ==================== Merged from Support/NativeJpegEditor.cs ====================

    /// <summary>
    /// Native implementation of JPEG metadata editor (APP1 XMP, etc.)
    /// </summary>
    /// <summary>
    /// TEST-ONLY contract helper bound to the harness Native build
    /// (LivePhotoBox.Native.TestHarness.dll).  No production code path calls it;
    /// the production DLL gates in-place JPEG XMP injection behind an active
    /// cleanup-plan authority, so raw XMP writes cannot bypass the Cleaner.
    /// </summary>
    internal static class NativeJpegEditor
    {
        [DllImport(TestHarnessNativeMethods.LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_jpeg_inject_xmp", ExactSpelling = true)]
        private static extern unsafe NativeResult lpb_jpeg_inject_xmp(
            nint context, byte* input, nuint inputSize, byte* xmpXml, nuint xmpXmlSize, byte* output, nuint outputSize, out nuint outWritten);

        /// <summary>
        /// Injects or replaces the APP1 XMP segment in the given JPEG image bytes.
        /// Preserves all other segments and trailing data.
        /// </summary>
        public static unsafe bool TryInjectXmp(byte[] imageBytes, byte[]? xmpXmlBytes, out byte[]? output, out string? error)
        {
            output = null;
            error = null;
            nint context = nint.Zero;

            try
            {
                if (TestHarnessNativeMethods.CreateContext(nint.Zero, out context) != NativeResult.Ok) return false;

                // Probe for size (or allocate slightly larger)
                int expectedSize = imageBytes.Length + (xmpXmlBytes?.Length ?? 0) + 128;
                byte[] outBuf = new byte[expectedSize];
                NativeResult result;
                nuint written;

                fixed (byte* pIn = imageBytes)
                fixed (byte* pXmp = xmpXmlBytes)
                fixed (byte* pOut = outBuf)
                {
                    result = lpb_jpeg_inject_xmp(
                        context, pIn, (nuint)imageBytes.Length, 
                        pXmp, (nuint)(xmpXmlBytes?.Length ?? 0), 
                        pOut, (nuint)outBuf.Length, out written);
                }

                if (result == NativeResult.BufferTooSmall)
                {
                    outBuf = new byte[(int)written];
                    fixed (byte* pIn = imageBytes)
                    fixed (byte* pXmp = xmpXmlBytes)
                    fixed (byte* pOut = outBuf)
                    {
                        result = lpb_jpeg_inject_xmp(
                            context, pIn, (nuint)imageBytes.Length, 
                            pXmp, (nuint)(xmpXmlBytes?.Length ?? 0), 
                            pOut, (nuint)outBuf.Length, out written);
                    }
                }

                if (result == NativeResult.Ok)
                {
                    if (written == 0) return true;
                    output = new byte[(int)written];
                    Array.Copy(outBuf, output, (int)written);
                    return true;
                }
                error = ReadLastError(context) ?? $"Native call failed: {result}";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (context != nint.Zero) { try { TestHarnessNativeMethods.DestroyContext(context); } catch { } }
            }
        }

        private static string? ReadLastError(nint context)
        {
            NativeResult sizeResult = TestHarnessNativeMethods.GetLastError(
                context, nint.Zero, 0, out nuint requiredSize);
            if (sizeResult != NativeResult.BufferTooSmall || requiredSize <= 1)
                return null;

            nint buffer = Marshal.AllocHGlobal(checked((nint)requiredSize));
            try
            {
                return TestHarnessNativeMethods.GetLastError(context, buffer, requiredSize, out _) == NativeResult.Ok
                    ? Marshal.PtrToStringUTF8(buffer)
                    : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    // ==================== Merged from Support/NativeMp4MdtaKeyStripper.cs ====================

    /// <summary>
    /// Native implementation of Mp4MdtaKeyStripper logic.
    /// </summary>
    internal static class NativeMp4MdtaKeyStripper
    {
        [DllImport(TestHarnessNativeMethods.LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_mp4_strip_uuid_box", ExactSpelling = true)]
        private static extern unsafe NativeResult lpb_mp4_strip_uuid_box(
            nint context, byte* input, nuint inputSize, byte* userType16, byte* output, nuint outputSize, out nuint outWritten);

        [DllImport(TestHarnessNativeMethods.LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_mp4_strip_stsd_tracks", ExactSpelling = true)]
        private static extern unsafe NativeResult lpb_mp4_strip_stsd_tracks(
            nint context, byte* input, nuint inputSize, nint* keyFragments, nuint fragmentCount, byte* output, nuint outputSize, out nuint outWritten);

        [DllImport(TestHarnessNativeMethods.LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_mp4_strip_mdta_keys", ExactSpelling = true)]
        private static extern unsafe NativeResult lpb_mp4_strip_mdta_keys(
            nint context, byte* input, nuint inputSize,
            nint* nameStarts, nuint nameStartsCount,
            nint* nameContains, nuint nameContainsCount,
            nint* valueContains, nuint valueContainsCount,
            byte* output, nuint outputSize, out nuint outWritten);

        public static unsafe bool TryStripUuidBox(byte[] input, string userType, out byte[]? output, out string? error)
        {
            output = null;
            error = null;
            if (userType.Length > 16) userType = userType.Substring(0, 16);
            byte[] userTypeBytes = new byte[16];
            Encoding.ASCII.GetBytes(userType).CopyTo(userTypeBytes, 0);

            nint context = nint.Zero;
            try
            {
                if (TestHarnessNativeMethods.CreateContext(nint.Zero, out context) != NativeResult.Ok) return false;

                byte[] outBuf = new byte[input.Length];
                NativeResult result;
                nuint written;
                fixed (byte* pIn = input)
                fixed (byte* pUser = userTypeBytes)
                fixed (byte* pOut = outBuf)
                {
                    result = lpb_mp4_strip_uuid_box(context, pIn, (nuint)input.Length, pUser, pOut, (nuint)outBuf.Length, out written);
                }

                if (result == NativeResult.Ok)
                {
                    if (written == 0) return true; // No changes
                    output = new byte[(int)written];
                    Array.Copy(outBuf, output, (int)written);
                    return true;
                }
                error = ReadLastError(context) ?? $"Native call failed: {result}";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (context != nint.Zero) { try { TestHarnessNativeMethods.DestroyContext(context); } catch { } }
            }
        }

        public static unsafe bool TryStripTracks(byte[] input, string[] stsdKeyFragments, out byte[]? output, out string? error)
        {
            output = null;
            error = null;
            nint context = nint.Zero;
            nint[] ptrs = new nint[stsdKeyFragments.Length];
            try
            {
                if (TestHarnessNativeMethods.CreateContext(nint.Zero, out context) != NativeResult.Ok) return false;

                for (int i = 0; i < stsdKeyFragments.Length; i++)
                    ptrs[i] = Marshal.StringToCoTaskMemAnsi(stsdKeyFragments[i]);

                byte[] outBuf = new byte[input.Length];
                NativeResult result;
                nuint written;
                fixed (byte* pIn = input)
                fixed (nint* pFrags = ptrs)
                fixed (byte* pOut = outBuf)
                {
                    result = lpb_mp4_strip_stsd_tracks(context, pIn, (nuint)input.Length, pFrags, (nuint)ptrs.Length, pOut, (nuint)outBuf.Length, out written);
                }

                if (result == NativeResult.Ok)
                {
                    if (written == 0) return true;
                    output = new byte[(int)written];
                    Array.Copy(outBuf, output, (int)written);
                    return true;
                }
                error = ReadLastError(context) ?? $"Native call failed: {result}";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                foreach (var ptr in ptrs) if (ptr != nint.Zero) Marshal.FreeCoTaskMem(ptr);
                if (context != nint.Zero) { try { TestHarnessNativeMethods.DestroyContext(context); } catch { } }
            }
        }

        public static unsafe bool TryStripMdtaKeys(byte[] input, string[] nameStarts, string[] nameContains, string[] valueContains, out byte[]? output, out string? error)
        {
            output = null;
            error = null;
            nint context = nint.Zero;

            nint[] ptrsNameStarts = new nint[nameStarts.Length];
            nint[] ptrsNameContains = new nint[nameContains.Length];
            nint[] ptrsValueContains = new nint[valueContains.Length];

            try
            {
                if (TestHarnessNativeMethods.CreateContext(nint.Zero, out context) != NativeResult.Ok) return false;

                for (int i = 0; i < nameStarts.Length; i++) ptrsNameStarts[i] = Marshal.StringToCoTaskMemAnsi(nameStarts[i]);
                for (int i = 0; i < nameContains.Length; i++) ptrsNameContains[i] = Marshal.StringToCoTaskMemAnsi(nameContains[i]);
                for (int i = 0; i < valueContains.Length; i++) ptrsValueContains[i] = Marshal.StringToCoTaskMemAnsi(valueContains[i]);

                byte[] outBuf = new byte[input.Length];
                NativeResult result;
                nuint written;
                fixed (byte* pIn = input)
                fixed (nint* pNS = ptrsNameStarts)
                fixed (nint* pNC = ptrsNameContains)
                fixed (nint* pVC = ptrsValueContains)
                fixed (byte* pOut = outBuf)
                {
                    result = lpb_mp4_strip_mdta_keys(context, pIn, (nuint)input.Length,
                        pNS, (nuint)nameStarts.Length,
                        pNC, (nuint)nameContains.Length,
                        pVC, (nuint)valueContains.Length,
                        pOut, (nuint)outBuf.Length, out written);
                }

                if (result == NativeResult.Ok)
                {
                    if (written == 0) return true;
                    output = new byte[(int)written];
                    Array.Copy(outBuf, output, (int)written);
                    return true;
                }
                error = ReadLastError(context) ?? $"Native call failed: {result}";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                foreach (var ptr in ptrsNameStarts) if (ptr != nint.Zero) Marshal.FreeCoTaskMem(ptr);
                foreach (var ptr in ptrsNameContains) if (ptr != nint.Zero) Marshal.FreeCoTaskMem(ptr);
                foreach (var ptr in ptrsValueContains) if (ptr != nint.Zero) Marshal.FreeCoTaskMem(ptr);
                if (context != nint.Zero) { try { TestHarnessNativeMethods.DestroyContext(context); } catch { } }
            }
        }

        private static string? ReadLastError(nint context)
        {
            NativeResult sizeResult = TestHarnessNativeMethods.GetLastError(
                context, nint.Zero, 0, out nuint requiredSize);
            if (sizeResult != NativeResult.BufferTooSmall || requiredSize <= 1)
                return null;

            nint buffer = Marshal.AllocHGlobal(checked((nint)requiredSize));
            try
            {
                return TestHarnessNativeMethods.GetLastError(context, buffer, requiredSize, out _) == NativeResult.Ok
                    ? Marshal.PtrToStringUTF8(buffer)
                    : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    // ==================== Merged from Support/NativeSamsungSef.cs ====================

    /// <summary>
    /// Native implementation of Samsung SEF trailer parsing.
    /// </summary>
    /// <summary>
    /// TEST-ONLY contract helper bound to the harness Native build
    /// (LivePhotoBox.Native.TestHarness.dll).  No production code path calls it;
    /// the production DLL gates SEF trailer construction behind an active
    /// cleanup-plan authority, so raw SEF writes cannot bypass the Cleaner.
    /// </summary>
    internal static class NativeSamsungSef
    {
        [DllImport(TestHarnessNativeMethods.LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_samsung_sef_parse", ExactSpelling = true)]
        private static extern unsafe NativeResult lpb_samsung_sef_parse(
            nint context, byte* input, nuint inputSize, out ulong outVideoOffset, out ulong outVideoSize);

        /// <summary>
        /// Parses the SEF trailer from the given bytes to locate the MotionPhoto_Data offset and size.
        /// The input bytes can be the entire file or just the end portion of the file (e.g., last 4096 bytes).
        /// If providing a partial buffer, the returned offset will be relative to the provided buffer.
        /// </summary>
        public static unsafe bool TryParse(byte[] tailBuffer, out long videoOffset, out long videoSize, out string? error)
        {
            videoOffset = 0;
            videoSize = 0;
            error = null;
            nint context = nint.Zero;

            try
            {
                if (TestHarnessNativeMethods.CreateContext(nint.Zero, out context) != NativeResult.Ok) return false;

                NativeResult result;
                ulong outOffset, outSize;

                fixed (byte* pIn = tailBuffer)
                {
                    result = lpb_samsung_sef_parse(
                        context, pIn, (nuint)tailBuffer.Length, out outOffset, out outSize);
                }

                if (result == NativeResult.Ok)
                {
                    videoOffset = (long)outOffset;
                    videoSize = (long)outSize;
                    return true;
                }

                error = ReadLastError(context) ?? $"Native call failed: {result}";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (context != nint.Zero) { try { TestHarnessNativeMethods.DestroyContext(context); } catch { } }
            }
        }

        [DllImport(TestHarnessNativeMethods.LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_samsung_sef_build_trailer", ExactSpelling = true)]
        private static extern unsafe NativeResult lpb_samsung_sef_build_trailer(
            nint context, byte* videoData, nuint videoSize, int isHeic, ulong imageSize, byte* output, nuint outputSize, out nuint outWritten);

        public static unsafe byte[]? BuildTrailer(byte[] videoData, string imageType, long imageSize = 0)
        {
            nint context = nint.Zero;
            try
            {
                if (TestHarnessNativeMethods.CreateContext(nint.Zero, out context) != NativeResult.Ok) return null;

                int isHeic = string.Equals(imageType, "heic", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

                // Calculate a safe buffer size based on the structure sizes (tag sizes + SEF section size)
                // C# trailer is 12 bytes payload for HEIC, plus 44 bytes tag overhead + 44 bytes SEF section overhead.
                // For HEIC there's also the mpvd/sefd box headers (~16 bytes).
                // Just allocate video length + 256 bytes to be safe for metadata overhead.
                nuint allocSize = (nuint)(videoData.Length + 256);
                byte[] output = new byte[allocSize];

                NativeResult result;
                nuint written;

                fixed (byte* pVideo = videoData)
                fixed (byte* pOutput = output)
                {
                    result = lpb_samsung_sef_build_trailer(
                        context, pVideo, (nuint)videoData.Length, isHeic, (ulong)imageSize, pOutput, allocSize, out written);
                }

                if (result == NativeResult.Ok)
                {
                    byte[] finalBuffer = new byte[written];
                    Array.Copy(output, finalBuffer, (int)written);
                    return finalBuffer;
                }

                return null;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                if (context != nint.Zero) { try { TestHarnessNativeMethods.DestroyContext(context); } catch { } }
            }
        }

        private static string? ReadLastError(nint context)
        {
            NativeResult sizeResult = TestHarnessNativeMethods.GetLastError(
                context, nint.Zero, 0, out nuint requiredSize);
            if (sizeResult != NativeResult.BufferTooSmall || requiredSize <= 1)
                return null;

            nint buffer = Marshal.AllocHGlobal(checked((nint)requiredSize));
            try
            {
                return TestHarnessNativeMethods.GetLastError(context, buffer, requiredSize, out _) == NativeResult.Ok
                    ? Marshal.PtrToStringUTF8(buffer)
                    : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    // ==================== Merged from Support/TestVivoLegacyMetadata.cs ====================

    /// <summary>Managed ownership wrapper for the Native vivo legacy byte writer.</summary>
    internal static class TestVivoLegacyMetadata
    {
        internal static bool TryRewriteImage(
            byte[] input,
            byte[] vivoJson,
            bool replaceExisting,
            out byte[] output,
            out string? error) =>
            TryRewrite(input, vivoJson, replaceExisting, video: false, out output, out error);

        internal static bool TryRewriteVideo(
            byte[] input,
            byte[] vivoJson,
            out byte[] output,
            out string? error) =>
            TryRewrite(input, vivoJson, replaceExisting: false, video: true, out output, out error);

        private static unsafe bool TryRewrite(
            byte[] input,
            byte[] vivoJson,
            bool replaceExisting,
            bool video,
            out byte[] output,
            out string? error)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(vivoJson);
            output = [];
            error = null;
            nint context = nint.Zero;

            try
            {
                NativeResult createResult = LegacyRawNativeMethods.CreateContext(nint.Zero, out context);
                if (createResult != NativeResult.Ok || context == nint.Zero)
                {
                    error = $"Native context creation failed: {createResult}.";
                    return false;
                }

                fixed (byte* inputPtr = input)
                fixed (byte* jsonPtr = vivoJson)
                {
                    // The rewritten payload can never exceed input + two JSON copies +
                    // 64 bytes of vivo tail/uuid framing. Allocate once so large videos
                    // are parsed and copied by Native only once.
                    output = new byte[checked(input.Length + vivoJson.Length * 2 + 64)];
                    NativeResult writeResult;
                    nuint writtenSize;
                    fixed (byte* outputPtr = output)
                    {
                        writeResult = Invoke(
                            video, context, inputPtr, (nuint)input.Length,
                            jsonPtr, (nuint)vivoJson.Length, replaceExisting,
                            outputPtr, (nuint)output.Length, out writtenSize);
                    }
                    if (writeResult != NativeResult.Ok || writtenSize > (nuint)output.Length)
                    {
                        error = ReadLastError(context) ?? $"Native write failed: {writeResult}.";
                        output = [];
                        return false;
                    }

                    if (writtenSize != (nuint)output.Length)
                        Array.Resize(ref output, checked((int)writtenSize));
                }

                return true;
            }
            catch (Exception ex) when (
                ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                error = ex.Message;
                output = [];
                return false;
            }
            finally
            {
                if (context != nint.Zero)
                {
                    try { LegacyRawNativeMethods.DestroyContext(context); }
                    catch (Exception ex) when (
                        ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
                    {
                        // The operation result has already been captured.
                    }
                }
            }
        }

        private static unsafe NativeResult Invoke(
            bool video,
            nint context,
            byte* input,
            nuint inputSize,
            byte* vivoJson,
            nuint vivoJsonSize,
            bool replaceExisting,
            byte* output,
            nuint outputSize,
            out nuint requiredSize) =>
            video
                ? LegacyRawNativeMethods.RewriteVivoVideoMetadata(
                    context, input, inputSize, vivoJson, vivoJsonSize,
                    output, outputSize, out requiredSize)
                : LegacyRawNativeMethods.RewriteVivoImageMetadata(
                    context, input, inputSize, vivoJson, vivoJsonSize,
                    replaceExisting ? 1 : 0, output, outputSize, out requiredSize);

        private static string? ReadLastError(nint context)
        {
            NativeResult sizeResult = LegacyRawNativeMethods.GetLastError(
                context, nint.Zero, 0, out nuint requiredSize);
            if (sizeResult != NativeResult.BufferTooSmall || requiredSize <= 1)
                return null;

            nint buffer = Marshal.AllocHGlobal(checked((nint)requiredSize));
            try
            {
                return LegacyRawNativeMethods.GetLastError(context, buffer, requiredSize, out _) == NativeResult.Ok
                    ? Marshal.PtrToStringUTF8(buffer)
                    : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }
}
