using System;
using System.Collections.Immutable;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests;

public sealed class EnterpriseHardeningTests
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, nint lpSecurityAttributes);

    [Fact]
    public void SourceFileOverwriteGuard_BlocksAllSourceAndDraftInputPaths_IncludingHardLinks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lpb-guard-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string primary = Path.Combine(dir, "primary.jpg");
            string motion = Path.Combine(dir, "motion.mov");
            string replacedCover = Path.Combine(dir, "replaced_cover.jpg");
            string replacedVideo = Path.Combine(dir, "replaced_video.mp4");
            string extFrame = Path.Combine(dir, "ext_frame.jpg");
            string insertedImg = Path.Combine(dir, "inserted.jpg");
            string heldImg = Path.Combine(dir, "held.jpg");
            string extAudio = Path.Combine(dir, "bgm.mp4");
            string hardLinkToReplacedCover = Path.Combine(dir, "hardlink_cover.jpg");
            string safeOutput = Path.Combine(dir, "exported_copy.jpg");

            File.WriteAllText(primary, "primary");
            File.WriteAllText(motion, "motion");
            File.WriteAllText(replacedCover, "replaced-cover");
            File.WriteAllText(replacedVideo, "replaced-video");
            File.WriteAllText(extFrame, "ext-frame");
            File.WriteAllText(insertedImg, "inserted-img");
            File.WriteAllText(heldImg, "held-img");
            File.WriteAllText(extAudio, "ext-audio");

            var doc = new EditDocument
            {
                PrimaryPath = primary,
                MotionPath = motion,
                MediaKind = EditMediaKind.LivePhoto
            };

            var frameOverrideClip = TimelineVideoClip.CreateSource(0, 33_333L, 1_000_000L) with
            {
                FrameImagePath = extFrame,
                HeldImagePath = heldImg
            };
            var insertedImgClip = TimelineVideoClip.CreateExternalImage(insertedImg, 300_000L);
            var extAudioClip = TimelineAudioClip.CreateSource(0, 300_000L, 1_000_000L) with
            {
                AssetPath = extAudio
            };

            var draft = new EditDraftState
            {
                ReplacedCoverPath = replacedCover,
                ReplacedVideoPath = replacedVideo,
                VideoClips = ImmutableList.Create(frameOverrideClip, insertedImgClip),
                AudioClips = ImmutableList.Create(extAudioClip)
            };

            Assert.Throws<InvalidOperationException>(() => SourceFileOverwriteGuard.EnsureNotSourceOverwrite(primary, doc, draft));
            Assert.Throws<InvalidOperationException>(() => SourceFileOverwriteGuard.EnsureNotSourceOverwrite(motion, doc, draft));
            Assert.Throws<InvalidOperationException>(() => SourceFileOverwriteGuard.EnsureNotSourceOverwrite(replacedCover, doc, draft));
            Assert.Throws<InvalidOperationException>(() => SourceFileOverwriteGuard.EnsureNotSourceOverwrite(replacedVideo, doc, draft));
            Assert.Throws<InvalidOperationException>(() => SourceFileOverwriteGuard.EnsureNotSourceOverwrite(extFrame, doc, draft));
            Assert.Throws<InvalidOperationException>(() => SourceFileOverwriteGuard.EnsureNotSourceOverwrite(insertedImg, doc, draft));
            Assert.Throws<InvalidOperationException>(() => SourceFileOverwriteGuard.EnsureNotSourceOverwrite(heldImg, doc, draft));
            Assert.Throws<InvalidOperationException>(() => SourceFileOverwriteGuard.EnsureNotSourceOverwrite(extAudio, doc, draft));

            if (OperatingSystem.IsWindows() && CreateHardLinkW(hardLinkToReplacedCover, replacedCover, nint.Zero))
            {
                Assert.True(SourceFileOverwriteGuard.IsSameFile(hardLinkToReplacedCover, replacedCover));
                Assert.Throws<InvalidOperationException>(() =>
                    SourceFileOverwriteGuard.EnsureNotSourceOverwrite(hardLinkToReplacedCover, doc, draft));
            }

            // Independent target must be allowed
            SourceFileOverwriteGuard.EnsureNotSourceOverwrite(safeOutput, doc, draft);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WindowsCredentialStore_RoundTripsAndDeletesIsolatedTarget()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string target = $"LivePhotoBox:TestSecret:{Guid.NewGuid():N}";
        const string secret = "ghp_SyntheticTestToken_0123456789";

        try
        {
            Assert.True(WindowsCredentialStore.TryWriteSecret(target, secret));
            Assert.True(WindowsCredentialStore.TryReadSecret(target, out string? loaded));
            Assert.Equal(secret, loaded);

            Assert.True(WindowsCredentialStore.TryDeleteSecret(target));
            Assert.False(WindowsCredentialStore.TryReadSecret(target, out _));
        }
        finally
        {
            WindowsCredentialStore.TryDeleteSecret(target);
        }
    }

    [Fact]
    public void AppSettingsService_RedactsSensitiveKeys_AndSupportsConcurrentWritesAndFlush()
    {
        Assert.True(AppSettingsService.IsSensitiveKey("GitHubApiToken"));
        Assert.True(AppSettingsService.IsSensitiveKey("UserSecretKey"));
        Assert.True(AppSettingsService.IsSensitiveKey("ProxyPassword"));
        Assert.False(AppSettingsService.IsSensitiveKey("WindowOpacity"));

        Assert.Equal("***", AppSettingsService.FormatValueForLog("GitHubApiToken", "ghp_real_secret"));
        Assert.Equal("(empty)", AppSettingsService.FormatValueForLog("GitHubApiToken", string.Empty));
        Assert.Equal("0.85", AppSettingsService.FormatValueForLog("WindowOpacity", 0.85));

        string keyPrefix = "UnitTestConcurrent_" + Guid.NewGuid().ToString("N") + "_";
        try
        {
            Parallel.For(0, 32, i =>
            {
                string key = keyPrefix + (i % 8);
                AppSettingsService.SetValue(key, i);
                _ = AppSettingsService.GetValue(key, -1);
            });

            AppSettingsService.Flush();
            for (int k = 0; k < 8; k++)
            {
                int val = AppSettingsService.GetValue(keyPrefix + k, -1);
                Assert.InRange(val, 0, 31);
            }
        }
        finally
        {
            for (int k = 0; k < 8; k++)
                AppSettingsService.RemoveValue(keyPrefix + k);
            AppSettingsService.Flush();
        }
    }
}
