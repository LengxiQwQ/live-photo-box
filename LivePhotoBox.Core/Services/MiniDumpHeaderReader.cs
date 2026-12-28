using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LivePhotoBox.Services;

/// <summary>
/// Pure managed reader for Windows MiniDump (MDMP) headers.
/// Reads ONLY the binary header, ExceptionStream (6), and ModuleListStream (4)
/// to extract exception code and faulting module+RVA. Never reads heap/stack memory.
/// </summary>
internal static class MiniDumpHeaderReader
{
    private const uint MiniDumpSignature = 0x504D444Du; // 'MDMP'
    private const uint ModuleListStreamType = 4u;
    private const uint ExceptionStreamType = 6u;
    private const int DirectoryEntrySize = 12;
    private const int MinExceptionStreamSize = 32;
    private const int ModuleEntrySize = 108; // #pragma pack(4) MINIDUMP_MODULE
    private const uint MaxStreams = 256u;
    private const uint MaxModules = 4096u;
    private const uint MaxStringBytes = 4096u;

    private static readonly Regex UnsafeModuleChars = new(@"[^A-Za-z0-9._\-]", RegexOptions.Compiled);

    internal sealed record MiniDumpCrashInfo(
        string ExceptionCodeHex,
        string? ModuleName,
        string? ModuleRvaHex);

    internal static MiniDumpCrashInfo? TryRead(string dumpPath)
    {
        if (string.IsNullOrWhiteSpace(dumpPath)) return null;
        try
        {
            using var fs = new FileStream(dumpPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return TryRead(fs);
        }
        catch
        {
            return null;
        }
    }

    internal static MiniDumpCrashInfo? TryRead(Stream stream)
    {
        if (stream == null || !stream.CanRead || !stream.CanSeek) return null;
        try
        {
            long length = stream.Length;
            if (length < 32) return null;

            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            stream.Position = 0;

            uint signature = reader.ReadUInt32();
            if (signature != MiniDumpSignature) return null;

            _ = reader.ReadUInt32(); // Version
            uint numberOfStreams = reader.ReadUInt32();
            uint streamDirectoryRva = reader.ReadUInt32();

            if (numberOfStreams == 0 || numberOfStreams > MaxStreams) return null;
            long dirEnd = (long)streamDirectoryRva + (long)numberOfStreams * DirectoryEntrySize;
            if (dirEnd > length) return null;

            uint exceptionRva = 0;
            uint exceptionSize = 0;
            uint moduleListRva = 0;
            uint moduleListSize = 0;

            stream.Position = streamDirectoryRva;
            for (uint i = 0; i < numberOfStreams; i++)
            {
                uint streamType = reader.ReadUInt32();
                uint dataSize = reader.ReadUInt32();
                uint rva = reader.ReadUInt32();

                if (streamType == ExceptionStreamType && exceptionRva == 0)
                {
                    exceptionSize = dataSize;
                    exceptionRva = rva;
                }
                else if (streamType == ModuleListStreamType && moduleListRva == 0)
                {
                    moduleListSize = dataSize;
                    moduleListRva = rva;
                }
            }

            if (exceptionRva == 0 || exceptionSize < MinExceptionStreamSize ||
                (long)exceptionRva + MinExceptionStreamSize > length)
            {
                return null;
            }

            // MINIDUMP_EXCEPTION_STREAM:
            // +0: ThreadId (4), +4: __alignment (4),
            // +8: ExceptionCode (4), +12: ExceptionFlags (4),
            // +16: ExceptionRecord (8), +24: ExceptionAddress (8)
            stream.Position = exceptionRva + 8L;
            uint exceptionCode = reader.ReadUInt32();
            _ = reader.ReadUInt32(); // ExceptionFlags
            _ = reader.ReadUInt64(); // ExceptionRecord
            ulong exceptionAddress = reader.ReadUInt64();

            string exceptionCodeHex = $"0x{exceptionCode:x8}";
            string? moduleName = null;
            string? moduleRvaHex = null;

            if (moduleListRva != 0 && moduleListSize >= 4 && (long)moduleListRva + 4 <= length)
            {
                stream.Position = moduleListRva;
                uint numberOfModules = reader.ReadUInt32();
                if (numberOfModules > 0 && numberOfModules <= MaxModules)
                {
                    long modulesEnd = (long)moduleListRva + 4L + (long)numberOfModules * ModuleEntrySize;
                    if (modulesEnd <= length)
                    {
                        for (uint m = 0; m < numberOfModules; m++)
                        {
                            long entryOffset = (long)moduleListRva + 4L + (long)m * ModuleEntrySize;
                            stream.Position = entryOffset;

                            ulong baseOfImage = reader.ReadUInt64();
                            uint sizeOfImage = reader.ReadUInt32();
                            _ = reader.ReadUInt32(); // CheckSum
                            _ = reader.ReadUInt32(); // TimeDateStamp
                            uint moduleNameRva = reader.ReadUInt32();

                            if (sizeOfImage == 0) continue;
                            ulong endOfImage;
                            try { endOfImage = checked(baseOfImage + sizeOfImage); }
                            catch (OverflowException) { continue; }

                            if (exceptionAddress >= baseOfImage && exceptionAddress < endOfImage)
                            {
                                ulong rel = exceptionAddress - baseOfImage;
                                moduleRvaHex = $"0x{rel:x}";
                                moduleName = TryReadModuleBaseName(stream, reader, moduleNameRva, length);
                                break;
                            }
                        }
                    }
                }
            }

            return new MiniDumpCrashInfo(exceptionCodeHex, moduleName, moduleRvaHex);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadModuleBaseName(Stream stream, BinaryReader reader, uint nameRva, long streamLength)
    {
        if (nameRva == 0 || (long)nameRva + 4 > streamLength) return null;
        stream.Position = nameRva;
        uint byteLen = reader.ReadUInt32();
        if (byteLen == 0 || byteLen > MaxStringBytes || (byteLen & 1u) != 0) return null;
        if ((long)nameRva + 4 + byteLen > streamLength) return null;

        byte[] bytes = reader.ReadBytes((int)byteLen);
        if (bytes.Length != byteLen) return null;

        string fullPath = Encoding.Unicode.GetString(bytes).TrimEnd('\0');
        if (string.IsNullOrWhiteSpace(fullPath)) return null;

        int sep = fullPath.LastIndexOfAny(['\\', '/']);
        string baseName = sep >= 0 ? fullPath[(sep + 1)..] : fullPath;
        baseName = UnsafeModuleChars.Replace(baseName.Trim(), string.Empty);
        if (baseName.Length == 0) return null;
        return baseName.Length <= 64 ? baseName : baseName[..64];
    }
}
