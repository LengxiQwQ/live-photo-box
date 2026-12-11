namespace LivePhotoBox.Core.Tests.Support
{
    using System.Buffers.Binary;
    using System.Diagnostics;
    using System.Globalization;
    using System.Runtime.InteropServices;
    using System.Text.Json;
    using Xunit;

    // ==================== Merged from Support/AudioOutputAssertions.cs ====================

    // Independent, test-only inspection. Neither executable is a product dependency.
    internal static class AudioOutputAssertions
    {
        internal static async Task AssertPcmToAacAsync(string source, string output)
        {
            var before = await InspectAsync(source);
            var after = await InspectAsync(output);
            Assert.StartsWith("pcm_", before.Audio.GetProperty("codec_name").GetString());
            Assert.Equal("aac", after.Audio.GetProperty("codec_name").GetString());
            Assert.Equal(before.Audio.GetProperty("channels").GetInt32(), after.Audio.GetProperty("channels").GetInt32());
            Assert.Equal(before.Audio.GetProperty("sample_rate").GetString(), after.Audio.GetProperty("sample_rate").GetString());
            // Allow AAC frame padding, but reject a changed audio/video offset or tail.
            Assert.InRange(Math.Abs(Offset(before) - Offset(after)), 0, 0.05);
            Assert.InRange(Math.Abs(Tail(before) - Tail(after)), 0, 0.05);
            float[] a = await DecodeAsync(source);
            float[] b = await DecodeAsync(output);
            Assert.NotEmpty(a);
            Assert.NotEmpty(b);
            Assert.InRange(Math.Abs(a.Length - b.Length), 0, 400); // 50 ms at 8 kHz.
            int length = Math.Min(a.Length, b.Length);
            Assert.True(length >= 2400, "Audio fixture must provide three meaningful comparison windows.");
            // Compare on the actual timestamp-aligned timeline, without fitting away a delay.
            // Separate beginning/middle/tail checks also catch local drift and truncation.
            for (int part = 0; part < 3; part++)
            {
                int start = part * length / 3;
                int end = (part + 1) * length / 3;
                double aa = 0, bb = 0, ab = 0, ma = 0, mb = 0;
                for (int i = start; i < end; i++) { ma += a[i]; mb += b[i]; }
                ma /= end - start; mb /= end - start;
                for (int i = start; i < end; i++)
                {
                    double x = a[i] - ma, y = b[i] - mb;
                    aa += x * x; bb += y * y; ab += x * y;
                }
                Assert.True(aa / (end - start) > 1e-12, "The source fixture must contain non-silent audio in every comparison window.");
                Assert.True(bb / (end - start) > 1e-12, "Output audio unexpectedly became silent.");
                double correlation = ab / Math.Sqrt(aa * bb);
                Assert.True(double.IsFinite(correlation) && correlation >= 0.9,
                    $"Decoded audio content/timing differs in window {part}: correlation={correlation:F5}.");
            }
        }

        private static double Time(JsonElement stream, string name) =>
            double.Parse(stream.GetProperty(name).GetString()!, CultureInfo.InvariantCulture);
        private static double Offset((JsonElement Audio, JsonElement Video) media) =>
            Time(media.Audio, "start_time") - Time(media.Video, "start_time");
        private static double Tail((JsonElement Audio, JsonElement Video) media) =>
            Offset(media) + Time(media.Audio, "duration") - Time(media.Video, "duration");

        private static async Task<(JsonElement Audio, JsonElement Video)> InspectAsync(string path)
        {
            byte[] bytes = await RunAsync("ffprobe", "-v", "error", "-show_entries",
                "stream=codec_type,codec_name,channels,sample_rate,start_time,duration", "-of", "json", path);
            using var json = JsonDocument.Parse(bytes);
            var streams = json.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            return (Assert.Single(streams, s => s.GetProperty("codec_type").GetString() == "audio").Clone(),
                Assert.Single(streams, s => s.GetProperty("codec_type").GetString() == "video").Clone());
        }

        private static async Task<float[]> DecodeAsync(string path)
        {
            byte[] bytes = await RunAsync("ffmpeg", "-v", "error", "-xerror", "-copyts", "-i", path,
                "-map", "0:a:0", "-vn", "-af", "aresample=8000:async=1:first_pts=0",
                "-ac", "1", "-c:a", "pcm_f32le", "-f", "f32le", "pipe:1");
            Assert.Equal(0, bytes.Length % sizeof(float));
            var samples = new float[bytes.Length / sizeof(float)];
            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float), sizeof(float)));
                Assert.True(float.IsFinite(samples[i]), "Decoded audio contains a non-finite sample.");
            }
            return samples;
        }

        private static async Task<byte[]> RunAsync(string tool, params string[] arguments)
        {
            string? executable = (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(directory => Path.Combine(directory, tool + ".exe")).FirstOrDefault(File.Exists);
            Assert.False(string.IsNullOrEmpty(executable), $"{tool}.exe on PATH is required for independent audio regression validation.");
            var info = new ProcessStartInfo(executable!)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string argument in arguments) info.ArgumentList.Add(argument);
            using var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {tool}.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var output = new MemoryStream();
            Task stdout = process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
            Task<string> stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token));
            }
            catch
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                try { await Task.WhenAll(stdout, stderr); } catch { /* Preserve the original failure. */ }
                throw;
            }
            Assert.True(process.ExitCode == 0, $"{tool} rejected the media: {await stderr}");
            return output.ToArray();
        }
    }

    // ==================== Merged from Support/WindowsH264CapabilityOracle.cs ====================

    // Independent OS query: no LivePhotoBox probe/helper supplies the expected result.
    // COM vtable positions and GUIDs follow the installed Windows SDK mfobjects.h /
    // mftransform.h. This proves activation, not encoding/type negotiation.
    internal static unsafe class WindowsH264CapabilityOracle
    {
        internal enum DeploymentState { Available, ComponentMissing, EncoderAbsent, ProbeFailure }

        internal static DeploymentState Probe(Action<string> report)
        {
            try
            {
                foreach (string dll in new[] { "MFPlat.DLL", "MFReadWrite.dll" })
                    _ = File.GetAttributes(Path.Combine(Environment.SystemDirectory, dll));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                report($"Independent System32 component missing: {ex.Message}");
                return DeploymentState.ComponentMissing;
            }
            catch (Exception ex)
            {
                report($"Independent System32 query failed: {ex.Message}");
                return DeploymentState.ProbeFailure;
            }
            try
            {
                bool available = IsAvailableCore(report, out bool noCandidates);
                return available ? DeploymentState.Available : noCandidates ? DeploymentState.EncoderAbsent : DeploymentState.ProbeFailure;
            }
            catch (Exception ex)
            {
                report($"Independent MF probe failed: {ex.Message}");
                return DeploymentState.ProbeFailure;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MediaTypeFilter { public Guid Major; public Guid Subtype; }

        [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint model);
        [DllImport("ole32.dll")] private static extern void CoUninitialize();
        [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint flags);
        [DllImport("mfplat.dll")] private static extern int MFShutdown();
        [DllImport("mfplat.dll")] private static extern int MFTEnumEx(Guid category, uint flags,
            ref MediaTypeFilter input, ref MediaTypeFilter output, out nint activations, out uint count);

        internal static bool IsAvailable(Action<string> report) => Probe(report) == DeploymentState.Available;

        private static bool IsAvailableCore(Action<string> report, out bool noCandidates)
        {
            noCandidates = false;
            int com = CoInitializeEx(0, 0);
            report($"CoInitializeEx=0x{com:X8}");
            if (com < 0 && com != unchecked((int)0x80010106)) Marshal.ThrowExceptionForHR(com);
            bool started = false;
            nint list = 0;
            uint count = 0;
            try
            {
                int startup = MFStartup(0x20070, 0);
                report($"MFStartup=0x{startup:X8}");
                Marshal.ThrowExceptionForHR(startup);
                started = true;
                Guid video = new("73646976-0000-0010-8000-00aa00389b71");
                var input = new MediaTypeFilter { Major = video, Subtype = new("3231564e-0000-0010-8000-00aa00389b71") };
                var output = new MediaTypeFilter { Major = video, Subtype = new("34363248-0000-0010-8000-00aa00389b71") };
                int enumeration = MFTEnumEx(new("f79eac7d-e545-4387-bdee-d647d7bde42a"), 1,
                    ref input, ref output, out list, out count);
                report($"MFTEnumEx NV12/H264 SYNCMFT=0x{enumeration:X8}; count={count}");
                Marshal.ThrowExceptionForHR(enumeration);
                noCandidates = count == 0;
                if (count > 0 && list == 0) throw new InvalidOperationException("MFTEnumEx returned a null list.");
                for (int i = 0; i < count; i++)
                {
                    nint activation = Marshal.ReadIntPtr(list, checked(i * IntPtr.Size));
                    if (activation == 0) throw new InvalidOperationException("Null MFT activation.");
                    nint transform = 0, attributes = 0;
                    try
                    {
                        Guid iid = new("bf94c121-5b05-4e6f-8000-ba598961414d");
                        var activate = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)activation)[33];
                        int hr = activate(activation, &iid, &transform);
                        report($"candidate[{i}] ActivateObject=0x{hr:X8}");
                        if (hr < 0 || transform == 0) continue;
                        var getAttributes = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)transform)[8];
                        hr = getAttributes(transform, &attributes);
                        report($"candidate[{i}] GetAttributes=0x{hr:X8}");
                        if (hr < 0 || attributes == 0) continue;
                        Guid asyncKey = new("f81a699a-649a-497d-8c73-29f8fed6ad7a");
                        uint asynchronous = 0;
                        var getUInt32 = (delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)(*(nint**)attributes)[7];
                        hr = getUInt32(attributes, &asyncKey, &asynchronous);
                        report($"candidate[{i}] MF_TRANSFORM_ASYNC=0x{hr:X8}; value={asynchronous}");
                        if ((hr >= 0 && asynchronous == 0) || hr == unchecked((int)0xC00D36E6)) return true;
                    }
                    finally
                    {
                        if (attributes != 0) Marshal.Release(attributes);
                        if (transform != 0) Marshal.Release(transform);
                    }
                }
                return false;
            }
            finally
            {
                if (list != 0)
                {
                    for (int i = 0; i < count; i++)
                    {
                        nint activation = Marshal.ReadIntPtr(list, checked(i * IntPtr.Size));
                        if (activation != 0) Marshal.Release(activation);
                    }
                    Marshal.FreeCoTaskMem(list);
                }
                if (started) Marshal.ThrowExceptionForHR(MFShutdown());
                if (com >= 0) CoUninitialize();
            }
        }

        internal static void VerifySidecar()
        {
            nint module = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "LivePhotoBox.Video.Libav.dll"));
            try
            {
                nint query = NativeLibrary.GetExport(module, "lpb_video_sidecar_query_abi_v1");
                _ = NativeLibrary.GetExport(module, "lpb_video_sidecar_transcode_v1");
                byte* info = stackalloc byte[80];
                new Span<byte>(info, 80).Clear();
                *(uint*)info = 80;
                int result = ((delegate* unmanaged[Cdecl]<byte*, int>)query)(info);
                if (result != 0 || *(uint*)info != 80 || *(uint*)(info + 4) != 1 || *(uint*)(info + 8) != 6 ||
                    (*(uint*)(info + 12) & 0x15) != 0x15 || Marshal.PtrToStringUTF8((nint)(info + 48)) != "9.0.1")
                    throw new InvalidOperationException("Independent video sidecar ABI/version/capability check failed.");
            }
            finally { NativeLibrary.Free(module); }
        }
    }
}

namespace LivePhotoBox.Core.Tests
{
    using System.Buffers.Binary;
    using System.Text;

    // ==================== Merged from Support/AppleMakerNoteFixture.cs ====================

    /// <summary>
    /// Fixed-shape input builder for Native Apple MakerNote contract tests.
    /// It creates one APP1 Exif segment with one big-endian TIFF whose IFD0 points
    /// to one ExifIFD MakerNote tag. It deliberately does not parse or mutate
    /// MakerNotes; those behaviours remain the Native system under test.
    /// </summary>
    internal static class AppleMakerNoteFixture
    {
        // SOI (2) + APP1 marker/length (4) + Exif signature (6) + TIFF owner (44).
        internal const int FormalMakerNoteOffset = 56;

        internal static byte[] BuildJpegWithFormalExifMakerNote(byte[] makerNote)
        {
            ArgumentNullException.ThrowIfNull(makerNote);

            byte[] tiff = new byte[44 + makerNote.Length];
            tiff[0] = (byte)'M';
            tiff[1] = (byte)'M';
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(2, 2), 42);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(4, 4), 8);

            // IFD0: ExifIFD pointer (0x8769) to the one-entry ExifIFD at 26.
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(8, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(10, 2), 0x8769);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(12, 2), 4);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(14, 4), 1);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(18, 4), 26);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(22, 4), 0);

            // ExifIFD: one UNDEFINED MakerNote (0x927C) whose value starts at 44.
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(26, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(28, 2), 0x927C);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(30, 2), 7);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(32, 4), (uint)makerNote.Length);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(36, 4), 44);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(40, 4), 0);
            makerNote.CopyTo(tiff, 44);

            byte[] jpeg = new byte[FormalMakerNoteOffset + makerNote.Length + 2];
            jpeg[0] = 0xFF;
            jpeg[1] = 0xD8;
            jpeg[2] = 0xFF;
            jpeg[3] = 0xE1;
            BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(4, 2), checked((ushort)(tiff.Length + 8)));
            "Exif\0\0"u8.CopyTo(jpeg.AsSpan(6, 6));
            tiff.CopyTo(jpeg, 12);
            jpeg[^2] = 0xFF;
            jpeg[^1] = 0xD9;
            return jpeg;
        }
    }
}
