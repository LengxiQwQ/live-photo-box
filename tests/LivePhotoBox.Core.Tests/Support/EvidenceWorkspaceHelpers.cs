using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;

namespace LivePhotoBox.Core.Tests.Support;

// ==================== Merged from Support/W2EvidenceWorkspace.cs ====================

/// <summary>
/// Deterministic W2-only workspace. Its fixed path makes evidence and
/// repeated local runs inspectable; Dispose intentionally keeps the evidence
/// directory for the audit handoff.
/// </summary>
internal sealed class W2EvidenceWorkspace : IMediaWorkspace
{
    private readonly Dictionary<string, int> _allocatedNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal W2EvidenceWorkspace(string caseName)
    {
        string safeCase = Sanitize(caseName);
        RootDirectory = Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-workspaces", "w2", $"{safeCase}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(RootDirectory);
    }

    public string RootDirectory { get; }

    public string AllocateFilePath(string prefix, string extension)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string cleanPrefix = Sanitize(prefix);
        string cleanExtension = extension.StartsWith('.') ? extension : "." + extension;
        int ordinal = _allocatedNames.TryGetValue(cleanPrefix + cleanExtension, out int current)
            ? current + 1
            : 1;
        _allocatedNames[cleanPrefix + cleanExtension] = ordinal;
        string name = ordinal == 1
            ? cleanPrefix + cleanExtension
            : $"{cleanPrefix}-{ordinal}{cleanExtension}";
        return Path.Combine(RootDirectory, name);
    }

    public async Task<string> ComputeFileSha256Async(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("File not found for SHA-256 computation.", filePath);
        }

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    public async Task AssertSourceUnmodifiedAsync(
        string sourcePath,
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        string actual = await ComputeFileSha256Async(sourcePath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"W2 source changed: '{sourcePath}' expected {expectedSha256}, actual {actual}.");
        }
    }

    public void Dispose()
    {
        _disposed = true;
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private static string Sanitize(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "case";
        Span<char> buffer = stackalloc char[Math.Min(value.Length, 64)];
        int length = 0;
        foreach (char c in value)
        {
            if (length == buffer.Length) break;
            buffer[length++] = char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_';
        }
        return length == 0 ? "case" : new string(buffer[..length]);
    }
}

internal static class W2EvidencePaths
{
    private static string? _repositoryRoot;

    internal static string RepositoryRoot => _repositoryRoot ??= FindRepositoryRoot();

    internal static string CacheRoot
    {
        get
        {
            string? envDir = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_TEST_SAMPLES_DIR");
            if (!string.IsNullOrWhiteSpace(envDir) && Directory.Exists(envDir))
                return Path.GetFullPath(envDir);
            return Path.Combine(RepositoryRoot, "tests", "fixtures", "realsamples");
        }
    }

    private static string FindRepositoryRoot()
    {
        string? directory = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(directory))
        {
            if (File.Exists(Path.Combine(directory, "Live Photo Box.sln")) ||
                File.Exists(Path.Combine(directory, "CMakeLists.txt")))
            {
                return directory;
            }
            directory = Directory.GetParent(directory)?.FullName;
        }

        throw new DirectoryNotFoundException("Unable to locate the Live Photo Box repository root.");
    }
}

// ==================== Merged from Support/W2EvidenceWriter.cs ====================

internal static class W2EvidenceWriter
{
    private sealed record OutputEvidence(string RelativePath, string Sha256, bool IsDeclaredArtifact);

    internal static async Task WriteAsync(
        W2EvidenceWorkspace workspace,
        W2SampleSnapshot sample,
        SourceMediaFacts facts,
        ExtractedMediaBundle bundle,
        string sourceBeforeSha256,
        string sourceAfterSha256,
        object independentEvidence,
        CancellationToken cancellationToken = default)
    {
        string originalAfterSha256 = await W2SampleEvidence
            .ComputeSha256Async(sample.OriginalPath, cancellationToken)
            .ConfigureAwait(false);
        var document = new
        {
            schema = "p2-w2-evidence-v1",
            sample = sample.FileName,
            originalPath = sample.OriginalPath,
            cachePath = sample.CachePath,
            originalBeforeSha256 = sample.OriginalSha256,
            originalAfterSha256,
            originalUnchanged = string.Equals(sample.OriginalSha256, originalAfterSha256, StringComparison.OrdinalIgnoreCase),
            cacheBeforeSha256 = sourceBeforeSha256,
            cacheAfterSha256 = sourceAfterSha256,
            cacheUnchanged = string.Equals(sourceBeforeSha256, sourceAfterSha256, StringComparison.OrdinalIgnoreCase),
            inspectorPrimarySha256 = facts.PrimarySha256,
            inspectorSecondarySha256 = facts.SecondarySha256,
            inspectorAuxiliary = facts.AuxiliaryItems.Select((item, index) => new
            {
                index,
                item.IsPresent,
                item.StableIdentity,
                item.Semantic,
                item.OwnerIdentity,
                item.Relationship,
                item.SourceIndex,
                item.ByteOffset,
                item.ByteLength,
                item.Sha256,
                item.Container,
                item.Codec,
                item.Representation,
                item.Ownership
            }),
            inspectorCarriers = facts.PreservationCarriers.Select(carrier => new
            {
                carrier.StableIdentity,
                carrier.Semantic,
                carrier.OwnerIdentity,
                carrier.Relationship,
                carrier.SourceIndex,
                carrier.SourceOffset,
                carrier.SourceLength,
                carrier.SourceSha256,
                carrier.Kind,
                carrier.ArtifactRole
            }),
            outputs = DescribeOutputs(workspace.RootDirectory, bundle),
            descriptors = bundle.AuxiliaryMedia.Select(descriptor => new
            {
                descriptor.ArtifactRole,
                descriptor.StableIdentity,
                descriptor.Semantic,
                descriptor.OwnerIdentity,
                descriptor.Relationship,
                descriptor.SourceIndex,
                descriptor.SourceOffset,
                descriptor.SourceLength,
                descriptor.SourceSha256,
                descriptor.ImageContainer,
                descriptor.Codec,
                descriptor.Representation,
                descriptor.Ownership,
                materializedPath = descriptor.MaterializedArtifact?.Path,
                materializedSha256 = descriptor.MaterializedArtifact?.Sha256
            }),
            carriers = bundle.PreservationCarriers.Select(carrier => new
            {
                carrier.StableIdentity,
                carrier.Semantic,
                carrier.OwnerIdentity,
                carrier.Relationship,
                carrier.SourceIndex,
                carrier.SourceOffset,
                carrier.SourceLength,
                carrier.SourceSha256,
                carrier.Kind
            }),
            independentEvidence
        };

        string path = Path.Combine(workspace.RootDirectory, "evidence.json");
        await File.WriteAllTextAsync(
            path,
            JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true }),
            cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<OutputEvidence> DescribeOutputs(string root, ExtractedMediaBundle bundle)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Add(bundle.PrimaryImage.Path);
        Add(bundle.MotionVideo?.Path);
        Add(bundle.GainMap?.Path);
        foreach (AuxiliaryMediaDescriptor descriptor in bundle.AuxiliaryMedia)
        {
            Add(descriptor.MaterializedArtifact?.Path);
        }

        void Add(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path)) paths.Add(path);
        }

        return Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(path => new OutputEvidence(
                    Path.GetRelativePath(root, path),
                    W2SampleEvidence.ComputeSha256Async(path).GetAwaiter().GetResult(),
                    paths.Contains(path)))
                .OrderBy(item => item.RelativePath, StringComparer.Ordinal)
                .ToArray()
            : Array.Empty<OutputEvidence>();
    }
}

// ==================== Merged from Support/W2IndependentMediaEvidence.cs ====================

internal sealed record SamsungSefEntryEvidence(
    ushort Marker,
    string Name,
    long PayloadOffset,
    long PayloadLength);

internal sealed record SamsungSefEvidence(
    long SeffHeaderOffset,
    long IndexTrailerLength,
    IReadOnlyList<SamsungSefEntryEvidence> PreservedEntries);

internal sealed record HeifAuxiliaryEvidence(
    long AuxiliaryPropertyOffset,
    long AuxiliaryPropertyLength,
    string Relationship,
    bool HasAuxlReference,
    bool HasPrimaryItemBox,
    bool HasItemInfoBox);

/// <summary>
/// Test-side evidence readers. These deliberately do not call Native or the
/// product Inspector; they only parse the bounded structures needed to check
/// W2 handoff identities and source-range hashes.
/// </summary>
internal static class W2IndependentMediaEvidence
{
    internal static async Task<string> ComputeSliceSha256Async(
        string path,
        long offset,
        long length,
        CancellationToken cancellationToken = default)
    {
        if (offset < 0 || length <= 0)
            throw new ArgumentOutOfRangeException(nameof(offset));

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            64 * 1024,
            useAsync: true);
        if (offset > stream.Length || length > stream.Length - offset)
            throw new InvalidDataException("Slice is outside the source file.");

        stream.Position = offset;
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long remaining = length;
        while (remaining > 0)
        {
            int read = await stream.ReadAsync(
                buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)),
                cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("Source slice ended before its declared length.");
            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static void AssertJpegRange(byte[] source, long offset, long length)
    {
        if (offset < 0 || length < 4 || offset + length > source.LongLength)
            throw new InvalidDataException("Independent JPEG range is outside the source.");

        int start = checked((int)offset);
        int end = checked((int)(offset + length));
        if (source[start] != 0xFF || source[start + 1] != 0xD8 ||
            source[end - 2] != 0xFF || source[end - 1] != 0xD9)
        {
            throw new InvalidDataException("Independent JPEG range does not have SOI/EOI markers.");
        }
    }

    internal static bool TryParseSamsungSef(
        byte[] source,
        long trailerOffset,
        out SamsungSefEvidence evidence)
    {
        evidence = null!;
        if (trailerOffset < 0 || trailerOffset > source.LongLength ||
            source.LongLength - trailerOffset < 16)
        {
            return false;
        }

        int start = checked((int)trailerOffset);
        int footer = source.Length - 8;
        if (!FourCc(source, footer + 4, "SEFT")) return false;

        uint totalSize = ReadLe32(source, footer);
        if (totalSize < 12 || totalSize > footer - start) return false;
        int sefh = footer - checked((int)totalSize);
        if (sefh < start || sefh + 12 > footer || !FourCc(source, sefh, "SEFH")) return false;

        uint count = ReadLe32(source, sefh + 8);
        long tableEnd = (long)sefh + 12 + (long)count * 12;
        if (tableEnd != footer) return false;

        var entries = new List<SamsungSefEntryEvidence>();
        var ownedRanges = new List<(int Start, int End)>();
        for (uint i = 0; i < count; i++)
        {
            int directoryEntry = checked(sefh + 12 + (int)i * 12);
            ushort prefix = ReadLe16(source, directoryEntry);
            ushort marker = ReadLe16(source, directoryEntry + 2);
            uint backOffset = ReadLe32(source, directoryEntry + 4);
            uint payloadSize = ReadLe32(source, directoryEntry + 8);
            if (payloadSize < 8 || backOffset > (uint)(sefh - start) || payloadSize > backOffset)
                return false;

            int payload = sefh - checked((int)backOffset);
            int payloadEnd = checked(payload + (int)payloadSize);
            if (payload < start || payloadEnd > sefh ||
                ReadLe16(source, payload) != prefix ||
                ReadLe16(source, payload + 2) != marker)
            {
                return false;
            }

            foreach ((int priorStart, int priorEnd) in ownedRanges)
            {
                if (payload < priorEnd && priorStart < payloadEnd) return false;
            }
            ownedRanges.Add((payload, payloadEnd));

            uint nameSize = ReadLe32(source, payload + 4);
            if (nameSize > payloadSize - 8) return false;
            string name = Encoding.UTF8.GetString(source, payload + 8, checked((int)nameSize));
            // BUG-04: 0x0A33 (MotionPhoto_AutoPlay) is a live motion-photo SEF entry stripped by cleaner,
            // not an ordinary preserved Samsung SEF metadata carrier.
            if (marker is 0x0A30 or 0x0A31 or 0x0A33) continue;
            entries.Add(new SamsungSefEntryEvidence(marker, name, payload, payloadSize));
        }

        evidence = new SamsungSefEvidence(
            sefh,
            source.LongLength - sefh,
            entries);
        return true;
    }

    internal static bool TryFindSamsungHdrGainMapAuxiliary(
        byte[] source,
        out HeifAuxiliaryEvidence evidence)
    {
        evidence = null!;
        List<IsoBox> topLevel = ParseBoxes(source, 0, source.Length);
        IsoBox? meta = topLevel.Find(box => box.Type == "meta");
        if (meta is null) return false;

        var nested = new List<IsoBox>();
        CollectKnownChildren(source, meta.Value, nested);
        IsoBox? auxC = nested.Find(box =>
            box.Type == "auxC" &&
            ReadAuxiliaryType(source, box, out string? type) &&
            string.Equals(type, "urn:com:samsung:photo:2024:aux:hdrgainmap", StringComparison.Ordinal));
        if (auxC is null) return false;

        IsoBox? iref = nested.Find(box => box.Type == "iref");
        bool hasAuxl = iref is not null && ContainsChildType(source, iref.Value, "auxl");
        bool hasPitm = nested.Exists(box => box.Type == "pitm");
        bool hasIinf = nested.Exists(box => box.Type == "iinf");
        if (!hasAuxl || !hasPitm || !hasIinf ||
            !ReadAuxiliaryType(source, auxC.Value, out string? relationship))
        {
            return false;
        }

        evidence = new HeifAuxiliaryEvidence(
            auxC.Value.Offset,
            auxC.Value.Size,
            relationship!,
            hasAuxl,
            hasPitm,
            hasIinf);
        return true;
    }

    private readonly record struct IsoBox(string Type, int Offset, int Size, int HeaderSize, int PayloadOffset, int End);

    private static List<IsoBox> ParseBoxes(byte[] data, int start, int end)
    {
        var result = new List<IsoBox>();
        int cursor = start;
        while (cursor + 8 <= end)
        {
            uint smallSize = ReadBe32(data, cursor);
            string type = Encoding.ASCII.GetString(data, cursor + 4, 4);
            long size = smallSize;
            int header = 8;
            if (smallSize == 1)
            {
                if (cursor + 16 > end) break;
                size = checked((long)ReadBe64(data, cursor + 8));
                header = 16;
            }
            else if (smallSize == 0)
            {
                size = end - cursor;
            }

            if (size < header || size > end - cursor || size > int.MaxValue) break;
            int boxSize = (int)size;
            result.Add(new IsoBox(type, cursor, boxSize, header, cursor + header, cursor + boxSize));
            cursor += boxSize;
        }
        return result;
    }

    private static void CollectKnownChildren(byte[] data, IsoBox parent, List<IsoBox> result)
    {
        int childStart = parent.PayloadOffset;
        if (parent.Type is "meta" or "iref" or "iinf") childStart += 4;
        foreach (IsoBox child in ParseBoxes(data, childStart, parent.End))
        {
            result.Add(child);
            if (child.Type is "iprp" or "ipco" or "meta" or "iref" or "iinf")
            {
                CollectKnownChildren(data, child, result);
            }
        }
    }

    private static bool ContainsChildType(byte[] data, IsoBox parent, string type)
    {
        int childStart = parent.PayloadOffset + 4;
        return ParseBoxes(data, childStart, parent.End).Exists(box => box.Type == type);
    }

    private static bool ReadAuxiliaryType(byte[] data, IsoBox box, out string? value)
    {
        value = null;
        int start = box.PayloadOffset + 4;
        if (start > box.End) return false;
        int end = Array.IndexOf(data, (byte)0, start, box.End - start);
        if (end < 0) end = box.End;
        if (end == start) return false;
        value = Encoding.UTF8.GetString(data, start, end - start);
        return true;
    }

    private static bool FourCc(byte[] data, int offset, string value) =>
        offset >= 0 && offset + 4 <= data.Length &&
        data[offset] == value[0] && data[offset + 1] == value[1] &&
        data[offset + 2] == value[2] && data[offset + 3] == value[3];

    private static ushort ReadLe16(byte[] data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadLe32(byte[] data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) |
               (data[offset + 2] << 16) | (data[offset + 3] << 24));

    private static uint ReadBe32(byte[] data, int offset) =>
        (uint)((data[offset] << 24) | (data[offset + 1] << 16) |
               (data[offset + 2] << 8) | data[offset + 3]);

    private static ulong ReadBe64(byte[] data, int offset) =>
        ((ulong)ReadBe32(data, offset) << 32) | ReadBe32(data, offset + 4);
}

// ==================== Merged from Support/W2SampleEvidence.cs ====================

internal sealed record W2SampleSnapshot(
    string FileName,
    string OriginalPath,
    string CachePath,
    string OriginalSha256,
    string CacheSha256);

internal static class W2SampleEvidence
{
    internal static async Task<W2SampleSnapshot> CacheAsync(
        string fileName,
        CancellationToken cancellationToken = default)
    {
        string originalPath = TestSampleResolver.ResolveSample(fileName);
        string originalSha = await ComputeSha256Async(originalPath, cancellationToken).ConfigureAwait(false);
        return new W2SampleSnapshot(fileName, originalPath, originalPath, originalSha, originalSha);
    }

    internal static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            64 * 1024,
            useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }
}

// ==================== Merged from Support/W3SampleEvidence.cs ====================

internal sealed record W3SampleSnapshot(
    string FileName,
    string OriginalPath,
    string CachePath,
    string OriginalSha256,
    string CacheSha256);

internal static class W3SampleEvidence
{
    internal static async Task<W3SampleSnapshot> CacheAsync(
        string fileName,
        CancellationToken cancellationToken = default)
    {
        string originalPath = TestSampleResolver.ResolveSample(fileName);
        string originalSha = await ComputeSha256Async(originalPath, cancellationToken).ConfigureAwait(false);
        return new W3SampleSnapshot(fileName, originalPath, originalPath, originalSha, originalSha);
    }

    internal static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }
}

internal sealed class W3EvidenceWorkspace : IMediaWorkspace
{
    private readonly Dictionary<string, int> _allocatedNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal W3EvidenceWorkspace(string caseName)
    {
        RootDirectory = Path.Combine(W3EvidencePaths.WorkspaceRoot, caseName);
        if (Directory.Exists(RootDirectory))
        {
            Directory.Delete(RootDirectory, recursive: true);
        }
        Directory.CreateDirectory(RootDirectory);
    }

    public string RootDirectory { get; }

    public string AllocateFilePath(string prefix, string extension)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string cleanPrefix = string.IsNullOrWhiteSpace(prefix) ? "artifact" : prefix;
        string cleanExtension = extension.StartsWith('.') ? extension : "." + extension;
        string key = cleanPrefix + cleanExtension;
        int ordinal = _allocatedNames.TryGetValue(key, out int current) ? current + 1 : 1;
        _allocatedNames[key] = ordinal;
        string fileName = ordinal == 1 ? key : $"{cleanPrefix}-{ordinal}{cleanExtension}";
        return Path.Combine(RootDirectory, fileName);
    }

    public async Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return await W3SampleEvidence.ComputeSha256Async(filePath, cancellationToken).ConfigureAwait(false);
    }

    public async Task AssertSourceUnmodifiedAsync(
        string sourcePath,
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        string actual = await ComputeFileSha256Async(sourcePath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"W3 source changed: '{sourcePath}'.");
    }

    public void Dispose()
    {
        _disposed = true;
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

internal static class W3EvidencePaths
{
    internal static string RepositoryRoot => W2EvidencePaths.RepositoryRoot;
    internal static string CacheRoot => W2EvidencePaths.CacheRoot;
    internal static string WorkspaceRoot => Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-workspaces", "w3");
}

// ==================== Merged from Support/W4EvidenceWorkspace.cs ====================

/// <summary>
/// Fixed, inspectable filesystem root for W4 adversarial tests.  It is
/// deliberately kept after Dispose so the test evidence can be audited.
/// </summary>
internal sealed class W4EvidenceWorkspace : IMediaWorkspace
{
    private readonly Dictionary<string, int> _allocatedNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal W4EvidenceWorkspace(string caseName)
    {
        string safeCase = Sanitize(caseName);
        RootDirectory = Path.Combine(
            Path.GetTempPath(),
            "LivePhotoBox",
            "test-workspaces",
            "w4",
            $"{safeCase}-{Guid.NewGuid():N}");
        string? isolatedRoot = Environment.GetEnvironmentVariable("LPB_R2_LEGACY_WORKSPACE");
        if (!string.IsNullOrWhiteSpace(isolatedRoot))
        {
            RootDirectory = Path.Combine(isolatedRoot, safeCase);
            if (Directory.Exists(RootDirectory)) throw new IOException("Isolated R2 case workspace already exists: " + RootDirectory);
        }
        if (Directory.Exists(RootDirectory))
        {
            RemoveExistingRootSafely(RootDirectory);
        }
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(Path.Combine(RootDirectory, "inputs"));
    }

    internal Action<string, string>? OnAllocated { get; set; }

    internal IReadOnlyDictionary<string, string> AllocatedPaths => _allocatedPaths;

    private readonly Dictionary<string, string> _allocatedPaths = new(StringComparer.OrdinalIgnoreCase);

    public string RootDirectory { get; }

    public string AllocateFilePath(string prefix, string extension)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string cleanPrefix = Sanitize(prefix);
        string cleanExtension = extension.StartsWith('.') ? extension : "." + extension;
        string key = cleanPrefix + cleanExtension;
        int ordinal = _allocatedNames.TryGetValue(key, out int current) ? current + 1 : 1;
        _allocatedNames[key] = ordinal;
        string name = ordinal == 1 ? key : $"{cleanPrefix}-{ordinal}{cleanExtension}";
        string path = Path.Combine(RootDirectory, name);
        _allocatedPaths[cleanPrefix] = path;
        OnAllocated?.Invoke(cleanPrefix, path);
        return path;
    }

    public async Task<string> ComputeFileSha256Async(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("File not found for SHA-256 computation.", filePath);
        }

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    public async Task AssertSourceUnmodifiedAsync(
        string sourcePath,
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        string actual = await ComputeFileSha256Async(sourcePath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"W4 source changed: '{sourcePath}' expected {expectedSha256}, actual {actual}.");
        }
    }

    public void Dispose() => _disposed = true;

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private static string Sanitize(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "case";
        Span<char> buffer = stackalloc char[Math.Min(value.Length, 64)];
        int length = 0;
        foreach (char c in value)
        {
            if (length == buffer.Length) break;
            buffer[length++] = char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_';
        }
        return length == 0 ? "case" : new string(buffer[..length]);
    }

    private static void RemoveExistingRootSafely(string root)
    {
        // Directory.Delete(root, true) follows a junction/reparse entry on
        // some Windows builds.  Remove only the immediate reparse entry
        // itself, then delete the validated W4 case directory.
        foreach (string child in Directory.GetFileSystemEntries(root))
        {
            FileAttributes attributes = File.GetAttributes(child);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Directory.Delete(child, recursive: false);
                }
                else
                {
                    File.Delete(child);
                }
            }
        }
        Directory.Delete(root, recursive: true);
    }
}

internal static class W4EvidencePaths
{
    private static string? _repositoryRoot;

    internal static string RepositoryRoot => _repositoryRoot ??= FindRepositoryRoot();

    private static string FindRepositoryRoot()
    {
        string? directory = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(directory))
        {
            if (File.Exists(Path.Combine(directory, "Live Photo Box.sln")) ||
                File.Exists(Path.Combine(directory, "CMakeLists.txt")))
            {
                return directory;
            }
            directory = Directory.GetParent(directory)?.FullName;
        }

        throw new DirectoryNotFoundException("Unable to locate the Live Photo Box repository root for W4 evidence.");
    }
}
