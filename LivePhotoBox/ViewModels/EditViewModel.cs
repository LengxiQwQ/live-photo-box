/*
 * EditViewModel.cs
 *
 * 单张实况照片精修工作台（Live Photo Studio）ViewModel。
 * 专注单文件与双文件配对实况照片的深度精修：预览、时间轴挑帧、非破坏性草稿、
 * 裁剪/旋转/音频/外部协同编辑/帧级重建与安全保存副本（绝不覆写原图）。
 *
 * 队列/目录扫描已彻底剥离，由统一 EditOpenPipeline 驱动单文档状态机。
 */

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Helpers;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Video;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI;

namespace LivePhotoBox.ViewModels
{
    public partial class EditViewModel : ViewModelBase, IEditExportProgressNotifier
    {
        private static readonly HashSet<string> RebuiltSupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".heic", ".heif", ".jpg", ".jpeg"
        };

        private static readonly HashSet<string> SupportedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mov", ".mp4"
        };

        private static bool IsSupportedImageExtension(string extension) =>
            RebuiltSupportedImageExtensions.Contains(extension);

        public static bool IsSupportedMediaExtension(string extension) =>
            RebuiltSupportedImageExtensions.Contains(extension) || SupportedVideoExtensions.Contains(extension);

        // ══════════════════════════════════════════════════════════════
        //  构造函数 & 生命周期
        // ══════════════════════════════════════════════════════════════

        public EditViewModel()
        {
            _isMuted = AppSettingsService.GetValue("IsLivePhotoMuted", false);
            ProgressPrefixText = ResourceService.GetString("EditPage_ExportProgressPrefixLabel");

            _openPipeline = new EditOpenPipeline();
            _openPipeline.DocumentChanged += doc =>
            {
                var dispatcher = App.MainWindow?.DispatcherQueue;
                if (dispatcher != null && !dispatcher.HasThreadAccess)
                    dispatcher.TryEnqueue(() => CurrentDocument = doc);
                else
                    CurrentDocument = doc;
            };
            _openPipeline.SessionStateChanged += state =>
            {
                var dispatcher = App.MainWindow?.DispatcherQueue;
                if (dispatcher != null && !dispatcher.HasThreadAccess)
                    dispatcher.TryEnqueue(() => SessionState = state);
                else
                    SessionState = state;
            };

            TimelineFrames.CollectionChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(HasOriginalPhotoFrame));
                OnPropertyChanged(nameof(CanNavigatePreviousFrame));
                OnPropertyChanged(nameof(CanNavigateNextFrame));
                OnPropertyChanged(nameof(HasSelectedTimelineFrame));
                OnPropertyChanged(nameof(CanMarkSelectedFrameAsCover));
                NotifyTimelineVisualChanged();
            };

            InitializeDraftSupport();
        }

        public override string? PageStatusTag => null;

        /// <summary>页面卸载或退出时清理资源与后台任务</summary>
        public void Cleanup()
        {
            InvalidateCurrentOpenSession();
            _timelineCts?.Cancel();
            _timelineCts?.Dispose();
            _timelineCts = null;
            _exportService.CancelCurrentExport();
            _exportService.Dispose();
            _completionCts?.Cancel();
            _completionCts?.Dispose();
            CleanupPlayableTempVideo();
            _previewService.Dispose();
            CleanupExternalEditSessions();
            IsPreviewLoading = false;
            CurrentDocument = null;
            SessionState = EditSessionState.Closed;
        }

        // ══════════════════════════════════════════════════════════════
        //  当前文档领域模型（单文档控制面）
        // ══════════════════════════════════════════════════════════════

        [ObservableProperty]
        private EditDocument? _currentDocument;

        /// <summary>当前是否有有效编辑文档打开</summary>
        public bool HasDocument => CurrentDocument != null;

        /// <summary>当前编辑会话生命周期状态</summary>
        [ObservableProperty]
        private EditSessionState _sessionState = EditSessionState.Closed;

        /// <summary>是否正在解析拖入/选择的文件</summary>
        [ObservableProperty]
        private bool _isOpeningMedia;

        /// <summary>原始封面是否在当前文档中可用（仅 OPPO 实况照片协议展示历史基准）</summary>
        public bool IsOriginalCoverAvailable =>
            CurrentDocument?.SourceProtocol == SourceProtocol.OppoLivePhoto;

        partial void OnCurrentDocumentChanged(EditDocument? value)
        {
            _timelineCts?.Cancel();
            _timelineCts?.Dispose();
            _timelineCts = null;

            if (value != null && ((value.IsLivePhoto && !IsSelectedPairIncomplete) || value.MediaKind == EditMediaKind.Video))
            {
                _timelineCts = new CancellationTokenSource();
                _ = LoadTimelineAsync(value, _timelineCts.Token);
            }
            else
            {
                TimelineFrames.Clear();
                HasTimelineFrames = false;
                TimelineState = TimelineState.NotLoaded;
                IsTimelineLoading = false;
                SelectedTimelineFrame = null;
            }

            if (value?.Metadata.DateTaken is DateTime dt)
            {
                EditCaptureDate = new DateTimeOffset(dt);
                EditCaptureTime = dt.TimeOfDay;
            }
            else if (!string.IsNullOrEmpty(value?.PrimaryPath) && File.Exists(value.PrimaryPath))
            {
                try
                {
                    var creationTime = File.GetCreationTime(value.PrimaryPath);
                    EditCaptureDate = new DateTimeOffset(creationTime);
                    EditCaptureTime = creationTime.TimeOfDay;
                }
                catch
                {
                    EditCaptureDate = DateTimeOffset.Now;
                    EditCaptureTime = DateTime.Now.TimeOfDay;
                }
            }
            else
            {
                EditCaptureDate = DateTimeOffset.Now;
                EditCaptureTime = DateTime.Now.TimeOfDay;
            }

            OnPropertyChanged(nameof(HasDocument));
            OnPropertyChanged(nameof(IsOriginalCoverAvailable));
            OnPropertyChanged(nameof(IsSelectedFileVideo));
            OnPropertyChanged(nameof(IsSelectedLivePhoto));
            OnPropertyChanged(nameof(IsSelectedPairIncomplete));
            OnPropertyChanged(nameof(HasExplicitCoverImage));
            OnPropertyChanged(nameof(IsUsingVideoFrameAsCover));
            OnPropertyChanged(nameof(HasEffectiveCoverPhoto));
            OnPropertyChanged(nameof(HasEffectiveMotionVideo));
            OnPropertyChanged(nameof(HasEffectiveLivePhoto));
            OnPropertyChanged(nameof(IsComposingLivePhoto));
            OnPropertyChanged(nameof(CanUseVideoFrameAsCover));
            OnPropertyChanged(nameof(IsExportMenuEnabled));
            OnPropertyChanged(nameof(IsPhotoRowVisible));
            OnPropertyChanged(nameof(IsVideoRowVisible));
            OnPropertyChanged(nameof(CanPlayLivePhoto));
            OnPropertyChanged(nameof(CanExportCurrentFrame));
            OnPropertyChanged(nameof(CanExportMultiFrame));
            OnPropertyChanged(nameof(ProtocolIconBrush));
            OnPropertyChanged(nameof(PhotoFileName));
            OnPropertyChanged(nameof(FullPhotoFileName));
            OnPropertyChanged(nameof(ShortProtocolBadgeText));
            OnPropertyChanged(nameof(PhotoInfoLine));
            OnPropertyChanged(nameof(VideoInfoLine));
            OnPropertyChanged(nameof(ProtocolLine));
            OnPropertyChanged(nameof(TimelineInfo));
            OnPropertyChanged(nameof(FpsDisplayText));
            OnPropertyChanged(nameof(FormattedCurrentTimecode));
            OnPropertyChanged(nameof(FormattedTotalDuration));
            OnPropertyChanged(nameof(ExifCamera));
            OnPropertyChanged(nameof(ExifCameraDateSuffix));
            OnPropertyChanged(nameof(ExifLensParams));
            OnPropertyChanged(nameof(ExifShootingParams));
            OnPropertyChanged(nameof(ExifPlaceName));
            OnPropertyChanged(nameof(EditCaptureDateTimeSummaryText));
            OnPropertyChanged(nameof(EditCaptureCalendarDate));
            OnPropertyChanged(nameof(EditCaptureHour));
            OnPropertyChanged(nameof(EditCaptureMinute));
            OnPropertyChanged(nameof(EditCaptureSecond));
            OnPropertyChanged(nameof(HasCaptureDateTimeDraft));
            OnPropertyChanged(nameof(ProtocolMorphologyBadgeText));
            OnPropertyChanged(nameof(TotalFileSizeDisplay));
            OnPropertyChanged(nameof(PhotoResolutionDetail));
            OnPropertyChanged(nameof(PhotoFormatAndSizeDetail));
            OnPropertyChanged(nameof(PhotoDynamicRangeDetail));
            OnPropertyChanged(nameof(VideoResolutionAndCodecDetail));
            OnPropertyChanged(nameof(VideoTimingAndRateDetail));
            OnPropertyChanged(nameof(VideoSizeAndBitrateDetail));
            OnPropertyChanged(nameof(VideoOrientationAndAudioDetail));
            OnPropertyChanged(nameof(HasAudioTrack));
            OnPropertyChanged(nameof(HasNoAudioNotice));
            OnPropertyChanged(nameof(ContainerStructureDetail));
            OnPropertyChanged(nameof(HasContainerTechnicalDetails));
            OnPropertyChanged(nameof(ExifCaptureDateDisplay));
            OnPropertyChanged(nameof(HasExifInfo));
            OnPropertyChanged(nameof(SourceDirectoryDisplay));

            SyncDraftForDocument(value);
            StartDocumentDiagnostic(value);
            NotifyTimelineVisualChanged();
        }

        partial void OnSessionStateChanged(EditSessionState value)
        {
            OnPropertyChanged(nameof(PhotoInfoLine));
            OnPropertyChanged(nameof(VideoInfoLine));
            OnPropertyChanged(nameof(ProtocolLine));
            OnPropertyChanged(nameof(ShortProtocolBadgeText));
            OnPropertyChanged(nameof(ProtocolMorphologyBadgeText));
            OnPropertyChanged(nameof(TotalFileSizeDisplay));
            OnPropertyChanged(nameof(PhotoResolutionDetail));
            OnPropertyChanged(nameof(PhotoFormatAndSizeDetail));
            OnPropertyChanged(nameof(PhotoDynamicRangeDetail));
            OnPropertyChanged(nameof(VideoResolutionAndCodecDetail));
            OnPropertyChanged(nameof(VideoTimingAndRateDetail));
            OnPropertyChanged(nameof(VideoSizeAndBitrateDetail));
            OnPropertyChanged(nameof(VideoOrientationAndAudioDetail));
            OnPropertyChanged(nameof(HasAudioTrack));
            OnPropertyChanged(nameof(HasNoAudioNotice));
            OnPropertyChanged(nameof(ContainerStructureDetail));
            OnPropertyChanged(nameof(HasContainerTechnicalDetails));
            OnPropertyChanged(nameof(ExifCaptureDateDisplay));
            OnPropertyChanged(nameof(HasExifInfo));
            OnPropertyChanged(nameof(SourceDirectoryDisplay));
            OnPropertyChanged(nameof(TimelineInfo));
            OnPropertyChanged(nameof(FpsDisplayText));
            OnPropertyChanged(nameof(FormattedCurrentTimecode));
            OnPropertyChanged(nameof(FormattedTotalDuration));
            OnPropertyChanged(nameof(ExifCamera));
            OnPropertyChanged(nameof(ExifCameraDateSuffix));
            OnPropertyChanged(nameof(ExifLensParams));
            OnPropertyChanged(nameof(ExifShootingParams));
            OnPropertyChanged(nameof(ExifPlaceName));
            RefreshAllDraftBindings();
        }

        // ══════════════════════════════════════════════════════════════
        //  文件信息派生属性（从 CurrentDocument 实时派生）
        // ══════════════════════════════════════════════════════════════

        public string PhotoFileName
        {
            get
            {
                if (CurrentDocument == null || string.IsNullOrEmpty(CurrentDocument.PrimaryPath))
                    return string.Empty;
                string fileName = Path.GetFileName(CurrentDocument.PrimaryPath);
                bool isDual = CurrentDocument.LivePhotoType == LivePhotoType.DualFile;
                string? vidExt = !string.IsNullOrEmpty(CurrentDocument.MotionPath)
                    ? Path.GetExtension(CurrentDocument.MotionPath)
                    : null;
                return DisplayFileNameFormatter.FormatDisplayFileName(fileName, isDual, vidExt);
            }
        }

        public string FullPhotoFileName
        {
            get
            {
                if (CurrentDocument == null || string.IsNullOrEmpty(CurrentDocument.PrimaryPath))
                    return string.Empty;
                string fileName = Path.GetFileName(CurrentDocument.PrimaryPath);
                bool isDual = CurrentDocument.LivePhotoType == LivePhotoType.DualFile;
                string? vidExt = !string.IsNullOrEmpty(CurrentDocument.MotionPath)
                    ? Path.GetExtension(CurrentDocument.MotionPath)
                    : null;
                return DisplayFileNameFormatter.FormatFullDisplayFileName(fileName, isDual, vidExt);
            }
        }

        /// <summary>顶栏精简协议形态标签（如 "Apple · 双文件" / "OPPO · 单文件"）</summary>
        public string ShortProtocolBadgeText
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                    return string.Empty;

                if (IsComposingLivePhoto)
                    return GetLocalizedOrFallback("EditPage_ComposingLiveBadge", "实况合成中");

                if (IsSelectedFileVideo)
                    return Path.GetExtension(CurrentDocument.PrimaryPath).TrimStart('.').ToUpperInvariant();

                if (!IsSelectedLivePhoto)
                    return Path.GetExtension(CurrentDocument.PrimaryPath).TrimStart('.').ToUpperInvariant();

                string vendor = CurrentDocument.SourceProtocol switch
                {
                    SourceProtocol.AppleLivePhoto => "Apple Live Photo",
                    SourceProtocol.OppoLivePhoto => "OPPO Live Photo",
                    SourceProtocol.VivoLivePhoto or SourceProtocol.VivoLegacyDualFile => "vivo Live Photo",
                    SourceProtocol.SamsungMotionPhotoJpeg or SourceProtocol.SamsungMotionPhotoHeic => "Samsung Motion Photo",
                    SourceProtocol.HuaweiMovingPhoto => "HUAWEI Moving Photo",
                    SourceProtocol.HonorMovingPhoto => "HONOR Moving Photo",
                    SourceProtocol.GoogleMicroVideoV1 => "Micro Video (V1)",
                    SourceProtocol.GoogleMotionPhotoV2 => "Motion Photo (V2)",
                    _ => "Live Photo"
                };

                string form = CurrentDocument.LivePhotoType == LivePhotoType.DualFile
                    ? ResourceService.GetString("EditPage_BadgeDualFile")
                    : ResourceService.GetString("EditPage_BadgeSingleFile");
                if (string.IsNullOrEmpty(form))
                    form = CurrentDocument.LivePhotoType == LivePhotoType.DualFile ? "双文件" : "单文件";

                return $"{vendor} · {form}";
            }
        }

        /// <summary>信息面板：封装形态标签（单文件 / 双文件 / 静态照片 / 独立视频）</summary>
        public string ProtocolMorphologyBadgeText
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                    return string.Empty;
                if (IsComposingLivePhoto)
                    return GetLocalizedOrFallback("EditPage_MorphologyComposed", "双轨合成");
                if (IsSelectedFileVideo)
                    return GetLocalizedOrFallback("EditPage_MorphologyVideo", "独立视频");
                if (!IsSelectedLivePhoto)
                    return GetLocalizedOrFallback("EditPage_MorphologyPhoto", "静态照片");
                return CurrentDocument.LivePhotoType == LivePhotoType.DualFile
                    ? GetLocalizedOrFallback("EditPage_BadgeDualFile", "双文件")
                    : GetLocalizedOrFallback("EditPage_BadgeSingleFile", "单文件");
            }
        }

        /// <summary>信息面板：文件总大小（双文件合并计算）</summary>
        public string TotalFileSizeDisplay
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                    return string.Empty;

                long totalBytes = 0;
                try
                {
                    if (File.Exists(CurrentDocument.PrimaryPath))
                        totalBytes += new FileInfo(CurrentDocument.PrimaryPath).Length;
                    if (!string.IsNullOrEmpty(CurrentDocument.MotionPath) && File.Exists(CurrentDocument.MotionPath))
                        totalBytes += new FileInfo(CurrentDocument.MotionPath).Length;
                    if (!string.IsNullOrEmpty(CurrentDraft.ReplacedCoverPath) && File.Exists(CurrentDraft.ReplacedCoverPath))
                        totalBytes += new FileInfo(CurrentDraft.ReplacedCoverPath).Length;
                    if (!string.IsNullOrEmpty(CurrentDraft.ReplacedVideoPath) && File.Exists(CurrentDraft.ReplacedVideoPath))
                        totalBytes += new FileInfo(CurrentDraft.ReplacedVideoPath).Length;
                }
                catch { }

                return totalBytes > 0 ? FileSizeFormatter.Format(totalBytes) : string.Empty;
            }
        }

        /// <summary>信息面板：静图分辨率、像素数与画幅比（如 "4032 × 3024 · 12.2 MP · 4:3"）</summary>
        public string PhotoResolutionDetail
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready || !HasEffectiveCoverPhoto)
                    return string.Empty;
                if (IsSelectedFileVideo && !HasExplicitCoverImage)
                    return GetLocalizedOrFallback("EditPage_VideoFrameCoverSpec", "来自视频抽帧");
                if (IsSelectedFileVideo || CurrentDocument.Width == 0 || CurrentDocument.Height == 0)
                    return "—";

                double mp = (CurrentDocument.Width * (double)CurrentDocument.Height) / 1_000_000.0;
                string ratio = FormatAspectRatio(CurrentDocument.Width, CurrentDocument.Height);
                return $"{CurrentDocument.Width} × {CurrentDocument.Height} · {mp:F1} MP · {ratio}";
            }
        }

        /// <summary>信息面板：静图格式与体积（如 "HEIC · 3.42 MB"）</summary>
        public string PhotoFormatAndSizeDetail
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready || !HasEffectiveCoverPhoto)
                    return string.Empty;

                if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) && File.Exists(CurrentDraft.ReplacedCoverPath))
                {
                    string repExt = Path.GetExtension(CurrentDraft.ReplacedCoverPath).TrimStart('.').ToUpperInvariant();
                    string repSize = "—";
                    try { repSize = FileSizeFormatter.Format(new FileInfo(CurrentDraft.ReplacedCoverPath).Length); } catch { }
                    return $"{repExt} · {repSize}";
                }

                if (IsSelectedFileVideo)
                    return GetLocalizedOrFallback("EditPage_VideoFrameCoverHint", "保存副本时从当前视频帧生成");

                string ext = Path.GetExtension(CurrentDocument.PrimaryPath).TrimStart('.').ToUpperInvariant();
                string size = GetPhotoSizeDisplay(CurrentDocument);
                return $"{ext} · {size}";
            }
        }

        /// <summary>信息面板：静图动态范围（如 "HDR GainMap" / "SDR"）</summary>
        public string PhotoDynamicRangeDetail
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready || !HasEffectiveCoverPhoto)
                    return string.Empty;

                if (IsSelectedFileVideo || !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath))
                    return "SDR";

                return CurrentDocument.HasGainMap
                    ? GetLocalizedOrFallback("EditPage_BadgeHdrGainMap", "HDR GainMap")
                    : "SDR";
            }
        }

        /// <summary>信息面板：动态视频分辨率、编码与容器（如 "1920 × 1440 · H.265 · MP4"）</summary>
        public string VideoResolutionAndCodecDetail
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready || !IsVideoRowVisible)
                    return string.Empty;

                var parts = new List<string>();
                uint vw = _replacedVideoFacts?.Width > 0
                    ? _replacedVideoFacts.Width
                    : (CurrentDocument.VideoWidth > 0 ? CurrentDocument.VideoWidth : (IsSelectedFileVideo ? CurrentDocument.Width : 0));
                uint vh = _replacedVideoFacts?.Height > 0
                    ? _replacedVideoFacts.Height
                    : (CurrentDocument.VideoHeight > 0 ? CurrentDocument.VideoHeight : (IsSelectedFileVideo ? CurrentDocument.Height : 0));
                if (vw > 0 && vh > 0)
                    parts.Add($"{vw} × {vh}");

                var codec = _replacedVideoFacts != null ? _replacedVideoFacts.Codec : CurrentDocument.VideoCodec;
                if (codec != VideoCodec.Unknown)
                {
                    parts.Add(codec switch
                    {
                        VideoCodec.H264 => "H.264",
                        VideoCodec.Hevc => "H.265",
                        _ => codec.ToString()
                    });
                }

                var container = _replacedVideoFacts != null ? _replacedVideoFacts.Container : CurrentDocument.VideoContainer;
                if (container != VideoContainer.Unknown)
                    parts.Add(container.ToString().ToUpperInvariant());

                return parts.Count > 0 ? string.Join(" · ", parts) : "—";
            }
        }

        /// <summary>信息面板：动态视频时长、帧率与总帧数（如 "1.60s · 30 fps · 48 帧"）</summary>
        public string VideoTimingAndRateDetail
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready || !IsVideoRowVisible)
                    return string.Empty;

                var parts = new List<string>();
                double dur = _replacedVideoFacts is { DurationSeconds: > 0 } rf ? rf.DurationSeconds : CurrentDocument.DurationSeconds;
                double fps = _replacedVideoFacts is { Fps: > 0 } rfFps ? rfFps.Fps : CurrentDocument.FrameRate;
                if (dur > 0)
                    parts.Add($"{dur:F2}s");
                if (fps > 0)
                    parts.Add($"{fps:0.##} fps");
                int frameCount = TimelineFrames.Count > 0 ? TimelineFrames.Count : CurrentDocument.TotalFrames;
                if (frameCount > 0)
                {
                    string framesFmt = GetLocalizedOrFallback("EditPage_FramesCountFmt", "{0} 帧");
                    parts.Add(string.Format(framesFmt, frameCount));
                }

                return parts.Count > 0 ? string.Join(" · ", parts) : "—";
            }
        }

        /// <summary>信息面板：动态视频体积与平均码率（如 "2.18 MB · 10.9 Mbps"）</summary>
        public string VideoSizeAndBitrateDetail
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready || !IsVideoRowVisible)
                    return string.Empty;

                long videoBytes = ResolveMotionVideoByteLength(CurrentDocument);
                if (videoBytes <= 0)
                    return "—";

                string sizeText = FileSizeFormatter.Format(videoBytes);
                double dur = _replacedVideoFacts is { DurationSeconds: > 0 } rf ? rf.DurationSeconds : CurrentDocument.DurationSeconds;
                if (dur > 0.05)
                {
                    double mbps = (videoBytes * 8.0) / dur / 1_000_000.0;
                    return $"{sizeText} · {mbps:F1} Mbps";
                }
                return sizeText;
            }
        }

        /// <summary>信息面板：音轨状态与视频方向（如 "含音轨 · 0°"）</summary>
        public string VideoOrientationAndAudioDetail
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready || !IsVideoRowVisible)
                    return string.Empty;

                string audio = HasAudioTrack
                    ? GetLocalizedOrFallback("EditPage_BadgeHasAudio", "含音轨")
                    : GetLocalizedOrFallback("EditPage_BadgeNoAudio", "无音轨");
                int rot = _replacedVideoFacts != null ? _replacedVideoFacts.RotationDegrees : CurrentDocument.RotationDegrees;
                return $"{audio} · {rot}°";
            }
        }

        public bool HasAudioTrack =>
            !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath)
                ? (_replacedVideoFacts?.HasAudio == true)
                : (CurrentDocument?.HasAudio == true);

        public bool HasNoAudioNotice => HasDocument && IsVideoRowVisible && !HasAudioTrack;

        /// <summary>信息面板：底层封装结构明细（单文件偏移 / 双文件配对状态，折叠显示）</summary>
        public string ContainerStructureDetail
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                    return string.Empty;

                if (CurrentDocument.HasEmbeddedMotionVideo && CurrentDocument.MotionVideoByteOffset > 0)
                {
                    string fmt = GetLocalizedOrFallback("EditPage_ContainerOffsetFmt", "视频偏移 0x{0:X}");
                    return string.Format(fmt, CurrentDocument.MotionVideoByteOffset);
                }
                if (CurrentDocument.LivePhotoType == LivePhotoType.DualFile)
                {
                    return CurrentDocument.IsPairComplete
                        ? GetLocalizedOrFallback("EditPage_ContainerDualComplete", "双文件配对完整")
                        : GetLocalizedOrFallback("EditPage_ContainerDualMissing", "缺失配对视频");
                }
                return string.Empty;
            }
        }

        public bool HasContainerTechnicalDetails =>
            !string.IsNullOrEmpty(ContainerStructureDetail) || !string.IsNullOrEmpty(PairingSpecLine);

        /// <summary>信息面板：所在目录路径（供复制或查看）</summary>
        public string SourceDirectoryDisplay =>
            CurrentDocument != null && SessionState == EditSessionState.Ready && !string.IsNullOrEmpty(CurrentDocument.PrimaryPath)
                ? (Path.GetDirectoryName(CurrentDocument.PrimaryPath) ?? string.Empty)
                : string.Empty;

        /// <summary>信息面板：格式化拍摄时间（含秒；未记录时留空不占 EXIF 行）</summary>
        public string ExifCaptureDateDisplay
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                    return string.Empty;
                DateTime? effectiveDate = CurrentDraft.CaptureDateTimeOverride ?? CurrentDocument.Metadata.DateTaken;
                return effectiveDate.HasValue
                    ? effectiveDate.Value.ToString("yyyy/MM/dd HH:mm:ss")
                    : string.Empty;
            }
        }

        public bool HasExifInfo =>
            CurrentDocument != null && SessionState == EditSessionState.Ready && (
                !string.IsNullOrEmpty(ExifCamera) ||
                !string.IsNullOrEmpty(ExifLensParams) ||
                !string.IsNullOrEmpty(ExifShootingParams) ||
                !string.IsNullOrEmpty(ExifCaptureDateDisplay) ||
                !string.IsNullOrEmpty(ExifPlaceName));

        private long ResolveMotionVideoByteLength(EditDocument doc)
        {
            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath) && File.Exists(CurrentDraft.ReplacedVideoPath))
            {
                try { return new FileInfo(CurrentDraft.ReplacedVideoPath).Length; } catch { }
            }

            if (doc.MotionVideoByteLength > 0)
                return doc.MotionVideoByteLength;

            string? videoPath = doc.MotionPath ?? (IsSelectedFileVideo ? doc.PrimaryPath : null);
            if (!string.IsNullOrEmpty(videoPath) && File.Exists(videoPath))
            {
                try { return new FileInfo(videoPath).Length; } catch { }
            }
            return 0L;
        }

        private static string FormatAspectRatio(uint width, uint height)
        {
            if (width == 0 || height == 0) return string.Empty;
            uint a = width, b = height;
            while (b != 0)
            {
                uint t = a % b;
                a = b;
                b = t;
            }
            uint rw = width / a;
            uint rh = height / a;
            if (rw <= 21 && rh <= 21)
                return $"{rw}:{rh}";

            double ratio = width / (double)height;
            return ratio >= 1.0 ? $"{ratio:F2}:1" : $"1:{(1.0 / ratio):F2}";
        }

        public string PhotoInfoLine
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready || IsSelectedFileVideo)
                    return string.Empty;

                string resolution = (CurrentDocument.Width > 0 && CurrentDocument.Height > 0)
                    ? $"{CurrentDocument.Width} × {CurrentDocument.Height}"
                    : string.Empty;

                string extension = Path.GetExtension(CurrentDocument.PrimaryPath).TrimStart('.').ToUpperInvariant();
                string sizeDisplay = GetPhotoSizeDisplay(CurrentDocument);

                return string.IsNullOrEmpty(resolution)
                    ? $"{sizeDisplay} · {extension}"
                    : $"{resolution} · {sizeDisplay} · {extension}";
            }
        }

        public string VideoInfoLine
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready || !IsVideoRowVisible)
                    return string.Empty;

                var parts = new List<string>();
                uint vWidth = _replacedVideoFacts?.Width > 0
                    ? _replacedVideoFacts.Width
                    : (CurrentDocument.VideoWidth > 0 ? CurrentDocument.VideoWidth : (IsSelectedFileVideo ? CurrentDocument.Width : 0));
                uint vHeight = _replacedVideoFacts?.Height > 0
                    ? _replacedVideoFacts.Height
                    : (CurrentDocument.VideoHeight > 0 ? CurrentDocument.VideoHeight : (IsSelectedFileVideo ? CurrentDocument.Height : 0));
                if (vWidth > 0 && vHeight > 0)
                    parts.Add($"{vWidth} × {vHeight}");

                long videoBytes = ResolveMotionVideoByteLength(CurrentDocument);
                if (videoBytes > 0)
                    parts.Add(FileSizeFormatter.Format(videoBytes));

                var vCodec = _replacedVideoFacts != null ? _replacedVideoFacts.Codec : CurrentDocument.VideoCodec;
                if (vCodec != VideoCodec.Unknown)
                {
                    parts.Add(vCodec switch
                    {
                        VideoCodec.H264 => "H.264",
                        VideoCodec.Hevc => "H.265",
                        _ => vCodec.ToString()
                    });
                }

                double vDur = _replacedVideoFacts is { DurationSeconds: > 0 } rf ? rf.DurationSeconds : CurrentDocument.DurationSeconds;
                if (vDur > 0)
                    parts.Add($"{vDur:F2}s");

                return string.Join(" · ", parts);
            }
        }

        public string ProtocolLine =>
            CurrentDocument != null && SessionState == EditSessionState.Ready
                ? (IsComposingLivePhoto
                    ? GetLocalizedOrFallback("EditPage_ProtocolComposedLine", "待合成实况照片（可自由选择输出协议）")
                    : (IsSelectedFileVideo
                        ? GetLocalizedOrFallback("EditPage_ProtocolStandaloneVideo", "独立视频（补充封面或选帧可制作实况）")
                        : GetRebuiltProtocolName(CurrentDocument.SourceProtocol)))
                : string.Empty;

        public string ExifCamera
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready || CurrentDraft.StripCameraModel)
                    return string.Empty;
                return CurrentDocument.Metadata.CameraModel ?? string.Empty;
            }
        }

        public string ExifCameraDateSuffix
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                    return string.Empty;
                DateTime? effectiveDate = CurrentDraft.CaptureDateTimeOverride ?? CurrentDocument.Metadata.DateTaken;
                return effectiveDate.HasValue
                    ? $" — {effectiveDate.Value:yyyy/MM/dd HH:mm}"
                    : string.Empty;
            }
        }

        public string ExifLensParams =>
            CurrentDocument != null && SessionState == EditSessionState.Ready
                ? CurrentDocument.Metadata.LensModel
                : string.Empty;

        public string ExifShootingParams =>
            CurrentDocument != null && SessionState == EditSessionState.Ready
                ? CurrentDocument.Metadata.ShootingParams
                : string.Empty;

        public string ExifPlaceName =>
            CurrentDocument != null && SessionState == EditSessionState.Ready && !CurrentDraft.StripGpsLocation
                ? CurrentDocument.Metadata.PlaceName
                : string.Empty;

        public string TimelineInfo
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                    return string.Empty;

                double dur = _replacedVideoFacts is { DurationSeconds: > 0 } rf
                    ? rf.DurationSeconds
                    : CurrentDocument.DurationSeconds;
                return dur > 0 ? $"{dur:F2}s" : string.Empty;
            }
        }

        public string FpsDisplayText
        {
            get
            {
                if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                    return string.Empty;

                double fps = _replacedVideoFacts is { Fps: > 0 } rf
                    ? rf.Fps
                    : CurrentDocument.FrameRate;
                return fps > 0 ? ResourceService.Format("EditPage_TimelineFps", fps.ToString("F2")) : string.Empty;
            }
        }

        /// <summary>等宽时间码：当前位置（如 00:01.08）</summary>
        public string FormattedCurrentTimecode
        {
            get
            {
                double sec = IsTimelinePlaying
                    ? PlaybackCurrentSeconds
                    : (SelectedTimelineFrame?.Timestamp.TotalSeconds ?? 0.0);
                return FormatTabularSeconds(sec);
            }
        }

        /// <summary>等宽时间码：总时长（如 00:01.60）</summary>
        public string FormattedTotalDuration
        {
            get
            {
                double totalSec = TotalDurationUs > 0
                    ? TotalDurationUs / 1_000_000.0
                    : (CurrentDocument?.DurationSeconds ?? 0.0);
                return FormatTabularSeconds(totalSec);
            }
        }

        public static string FormatTabularSeconds(double totalSeconds)
        {
            if (!double.IsFinite(totalSeconds) || totalSeconds < 0)
                totalSeconds = 0;
            int mins = (int)(totalSeconds / 60.0);
            double secs = totalSeconds - (mins * 60.0);
            return $"{mins:D2}:{secs:00.00}";
        }

        [ObservableProperty] private string _currentFramePositionText = string.Empty;
        [ObservableProperty] private string _timelinePositionDetailedText = string.Empty;

        // ══════════════════════════════════════════════════════════════
        //  右侧无框检查器 3 选项卡（0 = 剪辑，1 = 信息，2 = 输出）
        // ══════════════════════════════════════════════════════════════

        [ObservableProperty]
        private int _selectedInspectorTabIndex;

        public bool IsInspectorEditTabVisible => SelectedInspectorTabIndex == 0;
        public bool IsInspectorInfoTabVisible => SelectedInspectorTabIndex == 1;
        public bool IsInspectorOutputTabVisible => SelectedInspectorTabIndex == 2;

        partial void OnSelectedInspectorTabIndexChanged(int value)
        {
            OnPropertyChanged(nameof(IsInspectorEditTabVisible));
            OnPropertyChanged(nameof(IsInspectorInfoTabVisible));
            OnPropertyChanged(nameof(IsInspectorOutputTabVisible));
        }

        [ObservableProperty]
        private DateTimeOffset _editCaptureDate = DateTimeOffset.Now;

        [ObservableProperty]
        private TimeSpan _editCaptureTime = TimeSpan.Zero;

        partial void OnEditCaptureDateChanged(DateTimeOffset value)
        {
            OnPropertyChanged(nameof(EditCaptureDateTimeSummaryText));
            OnPropertyChanged(nameof(EditCaptureCalendarDate));
            if (!_isSyncingDraftSelectors && CurrentDocument != null)
            {
                CommitCaptureDateTimeDraft(value.Date + EditCaptureTime);
            }
        }

        partial void OnEditCaptureTimeChanged(TimeSpan value)
        {
            OnPropertyChanged(nameof(EditCaptureDateTimeSummaryText));
            OnPropertyChanged(nameof(EditCaptureHour));
            OnPropertyChanged(nameof(EditCaptureMinute));
            OnPropertyChanged(nameof(EditCaptureSecond));
            if (!_isSyncingDraftSelectors && CurrentDocument != null)
            {
                CommitCaptureDateTimeDraft(EditCaptureDate.Date + value);
            }
        }

        /// <summary>供现代桌面端 CalendarDatePicker 绑定的可空日期属性</summary>
        public DateTimeOffset? EditCaptureCalendarDate
        {
            get => EditCaptureDate;
            set
            {
                if (value is DateTimeOffset dto && dto.Date != EditCaptureDate.Date)
                {
                    EditCaptureDate = new DateTimeOffset(dto.Date, EditCaptureDate.Offset);
                }
            }
        }

        public double EditCaptureHour
        {
            get => EditCaptureTime.Hours;
            set
            {
                if (!double.IsFinite(value)) return;
                int h = Math.Clamp((int)Math.Round(value), 0, 23);
                if (h != EditCaptureTime.Hours)
                    EditCaptureTime = new TimeSpan(h, EditCaptureTime.Minutes, EditCaptureTime.Seconds);
            }
        }

        public double EditCaptureMinute
        {
            get => EditCaptureTime.Minutes;
            set
            {
                if (!double.IsFinite(value)) return;
                int m = Math.Clamp((int)Math.Round(value), 0, 59);
                if (m != EditCaptureTime.Minutes)
                    EditCaptureTime = new TimeSpan(EditCaptureTime.Hours, m, EditCaptureTime.Seconds);
            }
        }

        public double EditCaptureSecond
        {
            get => EditCaptureTime.Seconds;
            set
            {
                if (!double.IsFinite(value)) return;
                int s = Math.Clamp((int)Math.Round(value), 0, 59);
                if (s != EditCaptureTime.Seconds)
                    EditCaptureTime = new TimeSpan(EditCaptureTime.Hours, EditCaptureTime.Minutes, s);
            }
        }

        public bool HasCaptureDateTimeDraft => CurrentDraft.CaptureDateTimeOverride.HasValue;

        private static DateTime TruncateToSeconds(DateTime dt) =>
            new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, dt.Second, dt.Kind);

        private void CommitCaptureDateTimeDraft(DateTime candidate)
        {
            if (CurrentDocument == null) return;

            DateTime normalized = TruncateToSeconds(candidate);
            DateTime? overrideValue = normalized;
            if (CurrentDocument.Metadata.DateTaken is DateTime sourceDt &&
                TruncateToSeconds(sourceDt) == normalized)
            {
                overrideValue = null;
            }

            if (overrideValue == CurrentDraft.CaptureDateTimeOverride)
                return;

            _historyStack.Commit(CurrentDraft.WithMetadataChanges(
                overrideValue,
                CurrentDraft.StripGpsLocation,
                CurrentDraft.StripCameraModel));
        }

        [RelayCommand]
        private void SetCaptureDateTimeNow()
        {
            if (CurrentDocument == null) return;
            CommitCaptureDateTimeDraft(DateTime.Now);
        }

        [RelayCommand]
        private void ResetCaptureDateTime()
        {
            if (CurrentDocument == null || !CurrentDraft.CaptureDateTimeOverride.HasValue) return;
            _historyStack.Commit(CurrentDraft.WithMetadataChanges(
                null,
                CurrentDraft.StripGpsLocation,
                CurrentDraft.StripCameraModel));
        }

        /// <summary>紧凑单行日期时间按钮摘要（如 "2026/11/28 17:42:08" 或 "未记录"）</summary>
        public string EditCaptureDateTimeSummaryText
        {
            get
            {
                DateTime? effective = CurrentDraft.CaptureDateTimeOverride ?? CurrentDocument?.Metadata.DateTaken;
                return effective.HasValue
                    ? effective.Value.ToString("yyyy/MM/dd HH:mm:ss")
                    : GetLocalizedOrFallback("EditPage_DateTimeNotRecorded", "未记录");
            }
        }

        [ObservableProperty]
        private bool _stripGpsLocation;

        partial void OnStripGpsLocationChanged(bool value)
        {
            if (_isSyncingDraftSelectors || CurrentDocument == null) return;
            if (value == CurrentDraft.StripGpsLocation) return;

            _historyStack.Commit(CurrentDraft.WithMetadataChanges(
                CurrentDraft.CaptureDateTimeOverride,
                value,
                CurrentDraft.StripCameraModel));
        }

        [ObservableProperty]
        private bool _stripCameraModel;

        partial void OnStripCameraModelChanged(bool value)
        {
            if (_isSyncingDraftSelectors || CurrentDocument == null) return;
            if (value == CurrentDraft.StripCameraModel) return;

            _historyStack.Commit(CurrentDraft.WithMetadataChanges(
                CurrentDraft.CaptureDateTimeOverride,
                CurrentDraft.StripGpsLocation,
                value));
        }

        // ══════════════════════════════════════════════════════════════
        //  时间轴帧数据与视觉刷新事件（供 Win2D 控件订阅）
        // ══════════════════════════════════════════════════════════════

        public ObservableCollection<TimelineFrame> TimelineFrames { get; } = new();

        [ObservableProperty]
        private TimelineState _timelineState = TimelineState.NotLoaded;

        private ITimelineProvider _timelineProvider = new NativeTimelineProvider();

        public ITimelineProvider TimelineProvider
        {
            get => _timelineProvider;
            set
            {
                if (!ReferenceEquals(_timelineProvider, value))
                {
                    if (_timelineProvider is IDisposable oldDisposable)
                        oldDisposable.Dispose();
                    _timelineProvider = value ?? new NativeTimelineProvider();
                    OnPropertyChanged();
                }
            }
        }

        [ObservableProperty] private bool _hasTimelineFrames;
        [ObservableProperty] private bool _isTimelineLoading;

        public double TimelineLoadingOpacity => IsTimelineLoading ? 1.0 : 0.0;

        partial void OnIsTimelineLoadingChanged(bool value) =>
            OnPropertyChanged(nameof(TimelineLoadingOpacity));

        partial void OnHasTimelineFramesChanged(bool value)
        {
            OnPropertyChanged(nameof(CanExportMultiFrame));
            NotifyTimelineVisualChanged();
        }

        private CancellationTokenSource? _timelineCts;

        [ObservableProperty]
        private bool _isTimelineAutoScrolling;

        /// <summary>通知 Win2D 时间轴重绘（帧列表、选区、裁剪、波形、封面标记、音轨状态变化时触发）</summary>
        public event Action? TimelineVisualStateChanged;

        internal void NotifyTimelineVisualChanged() => TimelineVisualStateChanged?.Invoke();

        // ══════════════════════════════════════════════════════════════
        //  保存/导出进度状态与 IEditExportProgressNotifier
        // ══════════════════════════════════════════════════════════════

        private CancellationTokenSource? _completionCts;

        [ObservableProperty] private bool _isShowingSaveComplete;
        [ObservableProperty] private bool _isExporting;
        [ObservableProperty] private string _exportProgressText = string.Empty;
        [ObservableProperty] private string _progressPrefixText = string.Empty;
        [ObservableProperty] private double _exportProgressPercent;

        public bool IsExportInProgress => IsSpinnerVisible;
        public bool IsNotExporting => !IsExportInProgress;

        [ObservableProperty] private string? _lastExportOutputDir;
        [ObservableProperty] private string? _lastExportError;
        [ObservableProperty] private bool _isShowingSaveError;
        [ObservableProperty] private bool _isShowingSaveWarning;

        partial void OnIsShowingSaveWarningChanged(bool value)
        {
            OnPropertyChanged(nameof(IsCompletionWithError));
            OnPropertyChanged(nameof(IsCompletionWithOutputDir));
            NotifyExportRunningStateChanged();
        }

        public bool IsCompletionWithOutputDir =>
            (IsShowingSaveComplete || IsShowingSaveError || IsShowingSaveWarning) && !string.IsNullOrEmpty(LastExportOutputDir);

        partial void OnIsShowingSaveErrorChanged(bool value)
        {
            OnPropertyChanged(nameof(IsCompletionWithError));
            OnPropertyChanged(nameof(IsCompletionWithOutputDir));
            NotifyExportRunningStateChanged();
        }

        public bool IsCompletionWithError =>
            (IsShowingSaveError || IsShowingSaveWarning) && !string.IsNullOrEmpty(LastExportError);

        public bool IsSpinnerVisible => IsExporting && !IsShowingSaveComplete && !IsShowingSaveError && !IsShowingSaveWarning;

        partial void OnIsShowingSaveCompleteChanged(bool value)
        {
            OnPropertyChanged(nameof(IsCompletionWithOutputDir));
            NotifyExportRunningStateChanged();
        }

        partial void OnIsExportingChanged(bool value) => NotifyExportRunningStateChanged();

        private void NotifyExportRunningStateChanged()
        {
            OnPropertyChanged(nameof(IsSpinnerVisible));
            OnPropertyChanged(nameof(IsExportInProgress));
            OnPropertyChanged(nameof(IsNotExporting));
            OnPropertyChanged(nameof(CanUndo));
            OnPropertyChanged(nameof(CanRedo));
            OnPropertyChanged(nameof(CanSaveCopy));
        }

        partial void OnLastExportOutputDirChanged(string? value) =>
            OnPropertyChanged(nameof(IsCompletionWithOutputDir));

        partial void OnLastExportErrorChanged(string? value) =>
            OnPropertyChanged(nameof(IsCompletionWithError));

        private void BeginExportProgress(string progressText, string? progressPrefix = null)
        {
            _completionCts?.Cancel();
            _completionCts?.Dispose();
            _completionCts = null;
            IsShowingSaveComplete = false;
            IsShowingSaveError = false;
            IsShowingSaveWarning = false;
            LastExportOutputDir = null;
            LastExportError = null;
            ExportProgressPercent = 0.0;
            ProgressPrefixText = progressPrefix ?? string.Empty;
            ExportProgressText = progressText;
            IsExporting = true;
        }

        private void CompleteExportProgress(string completionText, string? outputDir)
        {
            IsShowingSaveComplete = true;
            IsShowingSaveError = false;
            IsShowingSaveWarning = false;
            ExportProgressText = completionText;
            ProgressPrefixText = string.Empty;
            LastExportOutputDir = outputDir;
        }

        private void FailExportProgress(string failureText, string errorMessage, string? outputDir = null)
        {
            LogService.FileOp($"Export failed: {failureText} — {errorMessage}", LogLevel.Error);
            IsShowingSaveError = true;
            IsShowingSaveWarning = false;
            IsShowingSaveComplete = false;
            IsExporting = true;
            ExportProgressText = failureText;
            ProgressPrefixText = string.Empty;
            LastExportError = errorMessage;
            LastExportOutputDir = outputDir;
        }

        private void ShowExportGuardError(string errorText)
        {
            LogService.FileOp($"Export guard: {errorText}", LogLevel.Warning);
            IsShowingSaveError = true;
            IsShowingSaveWarning = false;
            IsShowingSaveComplete = false;
            IsExporting = true;
            ExportProgressText = errorText;
            ProgressPrefixText = string.Empty;
            LastExportError = null;
            LastExportOutputDir = null;
        }

        private void FinalizeExportProgress()
        {
            if (!IsShowingSaveComplete && !IsShowingSaveError && !IsShowingSaveWarning)
            {
                IsExporting = false;
                ExportProgressText = string.Empty;
                ProgressPrefixText = ResourceService.GetString("EditPage_ExportProgressPrefixLabel");
            }
            ExportProgressPercent = 0.0;
        }

        [RelayCommand]
        private void OpenExportOutputFolder()
        {
            if (!string.IsNullOrEmpty(LastExportOutputDir))
                FilePickerService.OpenFolderInExplorer(LastExportOutputDir);
        }

        [RelayCommand]
        private void LocateCurrentFileInExplorer()
        {
            var path = SelectedFilePath ?? CurrentDocument?.PrimaryPath;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try { FilePickerService.RevealInExplorer(path); }
                catch (Exception ex) { LogService.FileOp($"LocateCurrentFileInExplorer failed: {ex.Message}", LogLevel.Warning, ex); }
            }
        }

        #region IEditExportProgressNotifier

        void IEditExportProgressNotifier.NotifyBegin(string progressText, string? progressPrefix)
            => BeginExportProgress(progressText, progressPrefix);

        void IEditExportProgressNotifier.NotifyProgress(int completed, int total)
        {
            var dispatcher = App.MainWindow?.DispatcherQueue;
            if (dispatcher != null && !dispatcher.HasThreadAccess)
                dispatcher.TryEnqueue(() => UpdateProgress(completed, total));
            else
                UpdateProgress(completed, total);
        }

        private void UpdateProgress(int completed, int total)
        {
            if (!IsShowingSaveComplete)
            {
                ExportProgressText = $"{completed}/{total}";
                ExportProgressPercent = total > 0 ? (double)completed / total * 100.0 : 0.0;
            }
        }

        void IEditExportProgressNotifier.NotifyComplete(string completionText, string? outputDir)
            => CompleteExportProgress(completionText, outputDir);

        void IEditExportProgressNotifier.NotifyFailure(string failureText, string errorMessage, string? outputDir)
            => FailExportProgress(failureText, errorMessage, outputDir);

        void IEditExportProgressNotifier.NotifyWarning(string message, string? outputDir)
        {
            IsShowingSaveComplete = false;
            IsShowingSaveError = false;
            IsShowingSaveWarning = true;
            IsExporting = true;
            ExportProgressText = ResourceService.GetString("EditPage_ExportCleanupWarning");
            ProgressPrefixText = string.Empty;
            LastExportError = message;
            LastExportOutputDir = outputDir;
        }

        void IEditExportProgressNotifier.NotifyGuardError(string errorText)
            => ShowExportGuardError(errorText);

        void IEditExportProgressNotifier.NotifyFinalize()
            => FinalizeExportProgress();

        #endregion

        // ══════════════════════════════════════════════════════════════
        //  服务依赖与预览/帧选择状态
        // ══════════════════════════════════════════════════════════════

        private readonly EditPreviewService _previewService = new();
        private readonly EditExportService _exportService = new();
        private readonly EditOpenPipeline _openPipeline;
        private string? _playableTempVideoPath;

        [ObservableProperty] private bool _isPreviewLoading;
        [ObservableProperty] private TimelineFrame? _selectedTimelineFrame;

        public bool IsSetKeyPhotoEnabled => SelectedTimelineFrame != null && !SelectedTimelineFrame.IsStillPhoto;
        public bool IsGoToKeyPhotoEnabled => SelectedTimelineFrame != null && !SelectedTimelineFrame.IsStillPhoto;
        public bool IsGoToOriginalPhotoEnabled => SelectedTimelineFrame != null && !SelectedTimelineFrame.IsOriginalPhoto;
        public bool IsSelectedPairIncomplete => CurrentDocument?.PairState == EditPairState.MissingVideo;

        public Brush ProtocolIconBrush
        {
            get
            {
                if (HasEffectiveLivePhoto && !IsSelectedPairIncomplete)
                {
                    if (ResolveThemeBrush("AccentFillColorDefaultBrush") is Brush accentBrush)
                        return accentBrush;
                }
                else if (IsSelectedPairIncomplete)
                {
                    if (ResolveThemeBrush("StudioAmberDotBrush") is Brush amberBrush)
                        return amberBrush;
                    if (ResolveThemeBrush("SystemFillColorCautionBrush") is Brush cautionBrush)
                        return cautionBrush;
                }
                else if (ResolveThemeBrush("TextFillColorSecondaryBrush") is Brush neutralBrush)
                {
                    return neutralBrush;
                }

                return new SolidColorBrush(Color.FromArgb(255, 110, 118, 129));
            }
        }

        private static Brush? ResolveThemeBrush(string key)
        {
            if (Application.Current?.Resources is not { } appResources)
                return null;

            string themeKey = App.MainWindow?.Content is FrameworkElement fe && fe.ActualTheme == ElementTheme.Dark
                ? "Dark"
                : "Light";

            foreach (ResourceDictionary dict in appResources.MergedDictionaries)
            {
                if (dict.ThemeDictionaries.TryGetValue(themeKey, out object? themeObj) &&
                    themeObj is ResourceDictionary themeDict &&
                    themeDict.TryGetValue(key, out object? val) &&
                    val is Brush brush)
                {
                    return brush;
                }
            }

            if (appResources.TryGetValue(key, out object? directVal) && directVal is Brush directBrush)
                return directBrush;

            return null;
        }

        public bool CanPlayLivePhoto => HasEffectiveMotionVideo;
        public bool CanExportCurrentFrame => HasDocument && (HasEffectiveLivePhoto || HasTimelineFrames);
        public bool CanExportMultiFrame => HasEffectiveMotionVideo && HasTimelineFrames;

        public event Action<TimelineFrame>? RequestScrollToFrame;
        public event Action? PreviewClearRequested;

        private bool _isProgrammaticTimelineSelection;

        public bool HasSelectedTimelineFrame => SelectedTimelineFrame != null;

        public bool CanNavigatePreviousFrame
        {
            get
            {
                if (SelectedTimelineFrame == null || TimelineFrames.Count <= 1) return false;
                return TimelineFrames.IndexOf(SelectedTimelineFrame) > 0;
            }
        }

        public bool CanNavigateNextFrame
        {
            get
            {
                if (SelectedTimelineFrame == null || TimelineFrames.Count <= 1) return false;
                int idx = TimelineFrames.IndexOf(SelectedTimelineFrame);
                return idx >= 0 && idx < TimelineFrames.Count - 1;
            }
        }

        public void NavigatePreviousFrame()
        {
            if (!CanNavigatePreviousFrame || SelectedTimelineFrame == null) return;
            int idx = TimelineFrames.IndexOf(SelectedTimelineFrame);
            if (idx > 0)
                SelectTimelineFrameProgrammatically(TimelineFrames[idx - 1]);
        }

        public void NavigateNextFrame()
        {
            if (!CanNavigateNextFrame || SelectedTimelineFrame == null) return;
            int idx = TimelineFrames.IndexOf(SelectedTimelineFrame);
            if (idx >= 0 && idx < TimelineFrames.Count - 1)
                SelectTimelineFrameProgrammatically(TimelineFrames[idx + 1]);
        }

        public void SelectTimelineFrameByIndex(int index, bool interactive = true)
        {
            if (index < 0 || index >= TimelineFrames.Count) return;
            var target = TimelineFrames[index];
            if (interactive)
                SelectTimelineFrameInteractively(target);
            else
                SelectTimelineFrameProgrammatically(target);
        }

        partial void OnSelectedTimelineFrameChanged(TimelineFrame? value)
        {
            OnPropertyChanged(nameof(IsSetKeyPhotoEnabled));
            OnPropertyChanged(nameof(IsGoToKeyPhotoEnabled));
            OnPropertyChanged(nameof(IsGoToOriginalPhotoEnabled));
            OnPropertyChanged(nameof(CanNavigatePreviousFrame));
            OnPropertyChanged(nameof(CanNavigateNextFrame));
            OnPropertyChanged(nameof(HasSelectedTimelineFrame));
            OnPropertyChanged(nameof(CanMarkSelectedFrameAsCover));
            OnPropertyChanged(nameof(FormattedCurrentTimecode));
            RefreshTimelineAndCanvasBindings();

            if (value != null)
            {
                int totalFrameCount = TimelineFrames.Count(f => f.FrameIndex >= 0);

                if (value.IsOriginalPhoto)
                {
                    CurrentFramePositionText = ResourceService.Format("EditPage_TimelineFrameOriginalPhoto", totalFrameCount);
                    TimelinePositionDetailedText = string.IsNullOrEmpty(TimelineInfo)
                        ? CurrentFramePositionText
                        : $"{CurrentFramePositionText} · {TimelineInfo}";
                }
                else if (value.IsStillPhoto)
                {
                    CurrentFramePositionText = ResourceService.Format("EditPage_TimelineFrameKeyPhoto", totalFrameCount);
                    TimelinePositionDetailedText = string.IsNullOrEmpty(TimelineInfo)
                        ? CurrentFramePositionText
                        : $"{CurrentFramePositionText} · {TimelineInfo}";
                }
                else
                {
                    var videoFrames = TimelineFrames.Where(f => f.FrameIndex >= 0).ToList();
                    int idx = videoFrames.IndexOf(value);
                    if (idx >= 0)
                    {
                        CurrentFramePositionText = ResourceService.Format("EditPage_TimelineFramePosition", idx + 1, totalFrameCount);
                        double curSec = value.Timestamp.TotalSeconds;
                        string timePart = string.IsNullOrEmpty(TimelineInfo)
                            ? $"{curSec:F2}s"
                            : $"{curSec:F2}s / {TimelineInfo}";
                        TimelinePositionDetailedText = $"{CurrentFramePositionText} · {timePart}";
                    }
                    else
                    {
                        CurrentFramePositionText = string.Empty;
                        TimelinePositionDetailedText = string.Empty;
                    }
                }
            }
            else
            {
                CurrentFramePositionText = string.Empty;
                TimelinePositionDetailedText = string.Empty;
            }

            if (value == null)
            {
                NotifyTimelineVisualChanged();
                return;
            }

            foreach (var f in TimelineFrames)
                f.IsSelected = ReferenceEquals(f, value);

            if (_isProgrammaticTimelineSelection)
            {
                _isProgrammaticTimelineSelection = false;
                RequestScrollToFrame?.Invoke(value);
                if (!_isTimelineAutoScrolling)
                    _ = UpdatePreviewForTimelineFrameAsync(value);
            }
            else if (!_isTimelineAutoScrolling)
            {
                _ = UpdatePreviewForTimelineFrameAsync(value);
            }

            NotifyTimelineVisualChanged();
        }

        public TimelineFrame? CurrentKeyFrame
        {
            get => SelectedTimelineFrame;
            set => SelectedTimelineFrame = value;
        }

        public void SelectTimelineFrameProgrammatically(TimelineFrame frame)
        {
            if (SelectedTimelineFrame == frame)
            {
                OnPropertyChanged(nameof(IsSetKeyPhotoEnabled));
                foreach (var f in TimelineFrames)
                    f.IsSelected = ReferenceEquals(f, frame);
                RequestScrollToFrame?.Invoke(frame);
                NotifyTimelineVisualChanged();
                return;
            }

            _isProgrammaticTimelineSelection = true;
            SelectedTimelineFrame = frame;
        }

        public void SelectTimelineFrameInteractively(TimelineFrame frame)
        {
            _isProgrammaticTimelineSelection = false;
            SelectedTimelineFrame = frame;
        }

        [ObservableProperty]
        private ImageSource? _previewImageSource;

        private void SetPreviewSafe(ImageSource? source)
        {
            try { PreviewImageSource = source; }
            catch (Exception ex)
            {
                LogService.FileOp($"EditPage SetPreviewSafe failed: {ex.GetType().Name}: {ex.Message}", LogLevel.Warning);
            }
        }

        [ObservableProperty]
        private string? _selectedFilePath;

        partial void OnSelectedFilePathChanged(string? value) =>
            OnPropertyChanged(nameof(HasSelectedFile));

        public bool HasSelectedFile => !string.IsNullOrEmpty(SelectedFilePath);
        public bool IsSelectedFileVideo => CurrentDocument?.MediaKind == EditMediaKind.Video;
        public bool IsSelectedLivePhoto => CurrentDocument?.IsLivePhoto == true;
        public bool HasExplicitCoverImage =>
            HasDocument && (!IsSelectedFileVideo || (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) && File.Exists(CurrentDraft.ReplacedCoverPath)));
        public bool IsUsingVideoFrameAsCover =>
            HasDocument && IsSelectedFileVideo &&
            string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) &&
            (CurrentDraft.SelectedCoverFrameIndex.HasValue || CurrentDraft.SelectedCoverTimestampUs.HasValue);
        public bool HasEffectiveCoverPhoto => HasExplicitCoverImage || IsUsingVideoFrameAsCover;
        public bool HasEffectiveMotionVideo =>
            HasDocument &&
            (IsSelectedFileVideo ||
             (IsSelectedLivePhoto && !IsSelectedPairIncomplete) ||
             (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath) && File.Exists(CurrentDraft.ReplacedVideoPath)));
        public bool HasEffectiveLivePhoto => HasEffectiveCoverPhoto && HasEffectiveMotionVideo;
        public bool IsComposingLivePhoto => HasEffectiveLivePhoto && !IsSelectedLivePhoto;
        public bool CanUseVideoFrameAsCover => HasDocument && IsSelectedFileVideo && HasTimelineFrames && SelectedTimelineFrame != null;
        public bool IsExportMenuEnabled => HasDocument && (HasEffectiveLivePhoto || HasTimelineFrames);
        public bool IsPhotoRowVisible => HasEffectiveCoverPhoto;
        public bool IsVideoRowVisible => HasEffectiveMotionVideo;

        private bool _isMuted;
        public bool IsMuted
        {
            get => _isMuted;
            set
            {
                if (SetProperty(ref _isMuted, value))
                {
                    OnPropertyChanged(nameof(IsMuted));
                    AppSettingsService.SetValue("IsLivePhotoMuted", value);
                }
            }
        }

        private ImageSource? _selectedFileThumbnail;
        public ImageSource? SelectedFileThumbnail
        {
            get => _selectedFileThumbnail;
            set
            {
                if (SetProperty(ref _selectedFileThumbnail, value))
                {
                    OnPropertyChanged(nameof(SelectedFileThumbnailPlaceholderVisibility));
                    OnPropertyChanged(nameof(CurrentCoverThumbnail));
                    OnPropertyChanged(nameof(CurrentCoverThumbnailPlaceholderVisibility));
                    OnPropertyChanged(nameof(OriginalCoverThumbnail));
                    OnPropertyChanged(nameof(OriginalCoverThumbnailPlaceholderVisibility));
                    OnPropertyChanged(nameof(CurrentVideoThumbnail));
                    OnPropertyChanged(nameof(CurrentVideoThumbnailPlaceholderVisibility));
                }
            }
        }

        public Visibility SelectedFileThumbnailPlaceholderVisibility =>
            _selectedFileThumbnail == null ? Visibility.Visible : Visibility.Collapsed;

        // ══════════════════════════════════════════════════════════════
        //  保存副本 / 另存为 / 导出命令
        // ══════════════════════════════════════════════════════════════

        [RelayCommand]
        private async Task Save()
        {
            var doc = CurrentDocument;
            if (doc == null || !CanSaveCopy)
            {
                LogService.FileOp("Save copy skipped: no valid editable document or draft", LogLevel.Warning);
                return;
            }

            if (string.IsNullOrEmpty(doc.PrimaryPath) || !File.Exists(doc.PrimaryPath))
            {
                LogService.FileOp("Save copy skipped: source file not found", LogLevel.Warning);
                return;
            }

            string sourceDir = Path.GetDirectoryName(doc.PrimaryPath)!;
            string stem = Path.GetFileNameWithoutExtension(doc.PrimaryPath);

            OutputProfile targetProfile = EditSavePipeline.ResolveEffectiveOutputProfile(doc, CurrentDraft);

            string ext = EditSavePipeline.GetRecommendedOutputExtension(targetProfile);
            string suffix = IsComposingLivePhoto
                ? "_live"
                : (DraftEvaluation.HasCoverChange ? "_cover" : "_edited");
            string? companionVideoExt = targetProfile.TargetProtocol is TargetProtocol.AppleLivePhoto or TargetProtocol.VivoLegacyDualFile
                ? (targetProfile.MediaRequirement.VideoContainer == VideoContainer.Mov ? ".mov" : ".mp4")
                : null;
            string outputPath = PathHelper.FindAvailableFilePath(
                sourceDir,
                $"{stem}{suffix}{ext}",
                companionExtension: companionVideoExt);

            BeginExportProgress(ResourceService.GetString("EditPage_SaveCopyInProgress"));

            try
            {
                var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
                {
                    Document = doc,
                    Draft = CurrentDraft,
                    OutputImagePath = outputPath,
                    OverwriteExisting = false
                }, CancellationToken.None);

                NotifyShellFileCreated(result.OutputImagePath);
                if (!string.IsNullOrEmpty(result.OutputVideoPath))
                    NotifyShellFileCreated(result.OutputVideoPath);

                LogService.FileOp($"Save copy completed: '{doc.PrimaryPath}' -> '{result.OutputImagePath}'", LogLevel.Info);

                CompleteExportProgress(
                    ResourceService.GetString("EditPage_SaveCopyComplete"),
                    Path.GetDirectoryName(result.OutputImagePath));
            }
            catch (Exception ex)
            {
                LogService.FileOp($"Save copy FAILED: {ex.GetType().Name}: {ex.Message}", LogLevel.Error, ex);
                FailExportProgress(ResourceService.GetString("EditPage_SaveCopyFailed"), ex.Message, sourceDir);
            }
            finally
            {
                FinalizeExportProgress();
            }
        }

        [RelayCommand]
        private async Task SaveAs()
        {
            var doc = CurrentDocument;
            var photoPath = SelectedFilePath;
            if (string.IsNullOrEmpty(photoPath) || !File.Exists(photoPath))
            {
                LogService.FileOp("SaveAs: no file selected or file not found", LogLevel.Warning);
                return;
            }

            if (doc != null && CanSaveCopy && (IsDraftDirty || IsComposingLivePhoto))
            {
                OutputProfile targetProfile = EditSavePipeline.ResolveEffectiveOutputProfile(doc, CurrentDraft);
                string ext = EditSavePipeline.GetRecommendedOutputExtension(targetProfile);
                string stem = Path.GetFileNameWithoutExtension(doc.PrimaryPath);
                string suffix = IsComposingLivePhoto ? "_live" : (DraftEvaluation.HasCoverChange ? "_cover" : "_edited");
                string? targetPath = await FilePickerService.PickSaveCopyTargetPathAsync(ext, $"{stem}{suffix}");
                if (string.IsNullOrWhiteSpace(targetPath))
                    return;

                BeginExportProgress(ResourceService.GetString("EditPage_SaveAsInProgress"));
                try
                {
                    var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
                    {
                        Document = doc,
                        Draft = CurrentDraft,
                        OutputImagePath = targetPath,
                        OverwriteExisting = true
                    }, CancellationToken.None);

                    NotifyShellFileCreated(result.OutputImagePath);
                    if (!string.IsNullOrEmpty(result.OutputVideoPath))
                        NotifyShellFileCreated(result.OutputVideoPath);

                    CompleteExportProgress(
                        ResourceService.GetString("EditPage_SaveAsComplete"),
                        Path.GetDirectoryName(result.OutputImagePath));
                }
                catch (Exception ex)
                {
                    LogService.FileOp($"SaveAs FAILED: {ex.GetType().Name}: {ex.Message}", LogLevel.Error, ex);
                    FailExportProgress(ResourceService.GetString("EditPage_SaveAsFailed"), ex.Message, Path.GetDirectoryName(targetPath));
                }
                finally
                {
                    FinalizeExportProgress();
                }
                return;
            }

            var savedPath = await FilePickerService.SaveFileAsAsync(photoPath);
            if (savedPath == null) return;

            BeginExportProgress(ResourceService.GetString("EditPage_SaveAsInProgress"));

            try
            {
                var pairedVideoPath = CurrentDocument != null &&
                    string.Equals(CurrentDocument.PrimaryPath, photoPath, StringComparison.OrdinalIgnoreCase)
                    ? CurrentDocument.PairedVideoPath
                    : null;
                if (!string.IsNullOrEmpty(pairedVideoPath) && File.Exists(pairedVideoPath))
                {
                    var destDir = Path.GetDirectoryName(savedPath)!;
                    var videoFileName = Path.GetFileNameWithoutExtension(savedPath) + Path.GetExtension(pairedVideoPath);
                    var destVideoPath = PathHelper.GetUniqueFilePath(destDir, videoFileName);
                    File.Copy(pairedVideoPath, destVideoPath, overwrite: true);
                    NotifyShellFileCreated(destVideoPath);
                }

                CompleteExportProgress(ResourceService.GetString("EditPage_SaveAsComplete"), Path.GetDirectoryName(savedPath));
            }
            catch (Exception ex)
            {
                LogService.FileOp($"SaveAs FAILED: {ex.GetType().Name}: {ex.Message}", LogLevel.Error, ex);
                FailExportProgress(ResourceService.GetString("EditPage_SaveAsFailed"), ex.Message, Path.GetDirectoryName(savedPath));
            }
            finally
            {
                FinalizeExportProgress();
            }
        }

        [RelayCommand]
        private async Task ExportCurrentFrame()
        {
            try
            {
                string? effectivePrimaryImage = !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) &&
                                                File.Exists(CurrentDraft.ReplacedCoverPath)
                    ? CurrentDraft.ReplacedCoverPath
                    : (IsSelectedFileVideo && SelectedTimelineFrame != null && !string.IsNullOrEmpty(SelectedTimelineFrame.FullFramePath)
                        ? SelectedTimelineFrame.FullFramePath
                        : (CurrentDocument?.PrimaryPath ?? SelectedFilePath));

                await _exportService.ExportCurrentFrameAsync(
                    SelectedTimelineFrame,
                    HasEffectiveLivePhoto || HasTimelineFrames,
                    IsSelectedFileVideo && !HasExplicitCoverImage,
                    effectivePrimaryImage,
                    this);
            }
            catch (Exception ex)
            {
                LogService.Error("Current frame export failed before completion.", ex, LogSource.UI);
                FailExportProgress(ResourceService.GetString("EditPage_ExportCurrentFrameFailed"), ex.Message);
                FinalizeExportProgress();
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern void SHChangeNotify(int wEventId, int uFlags, string dwItem1, IntPtr dwItem2);

        private const int SHCNE_CREATE = 0x2;
        private const int SHCNF_PATHW = 0x0005;
        private const int SHCNF_FLUSH = 0x1000;

        private static void NotifyShellFileCreated(string filePath)
        {
            try { SHChangeNotify(SHCNE_CREATE, SHCNF_PATHW | SHCNF_FLUSH, filePath, IntPtr.Zero); }
            catch { }
        }

        [RelayCommand]
        private async Task ExportAllFrames()
        {
            if (IsExportInProgress) return;
            await _exportService.ExportAllFramesAsync(
                TimelineFrames.ToList(),
                CurrentDocument?.PrimaryPath ?? SelectedFilePath,
                this);
        }

        [RelayCommand]
        private async Task ExportVideo()
        {
            if (IsExportInProgress || CurrentDocument == null) return;

            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath) &&
                File.Exists(CurrentDraft.ReplacedVideoPath))
            {
                await _exportService.ExportVideoAsync(
                    isLivePhoto: true,
                    CurrentDocument.PrimaryPath,
                    LivePhotoType.None,
                    CurrentDraft.ReplacedVideoPath,
                    this);
                return;
            }

            if (IsSelectedFileVideo)
            {
                await _exportService.ExportVideoAsync(
                    isLivePhoto: true,
                    CurrentDocument.PrimaryPath,
                    LivePhotoType.None,
                    CurrentDocument.PrimaryPath,
                    this);
                return;
            }

            bool isLivePhoto = CurrentDocument.IsLivePhoto &&
                (CurrentDocument.Protocol != LivePhotoProtocolType.Unknown || CurrentDocument.LivePhotoType != LivePhotoType.None);

            await _exportService.ExportVideoAsync(
                isLivePhoto,
                CurrentDocument.PrimaryPath,
                CurrentDocument.LivePhotoType,
                CurrentDocument.PairedVideoPath,
                this);
        }

        [RelayCommand]
        private Task ExportGif()
        {
            if (IsExportInProgress) return Task.CompletedTask;
            return _exportService.ExportGifAsync(this);
        }

        [RelayCommand]
        private void GoToKeyPhoto()
        {
            var coverFrame = TimelineFrames.FirstOrDefault(f => f.IsStillPhoto);
            if (coverFrame != null)
                SelectTimelineFrameProgrammatically(coverFrame);
        }

        [RelayCommand]
        private void GoToOriginalPhoto()
        {
            var origFrame = TimelineFrames.FirstOrDefault(f => f.IsOriginalPhoto)
                ?? TimelineFrames.FirstOrDefault(f => f.IsSourceStillFrame);
            if (origFrame != null)
                SelectTimelineFrameProgrammatically(origFrame);
        }

        public bool HasOriginalPhotoFrame =>
            TimelineFrames.Any(f => f.IsOriginalPhoto || f.IsSourceStillFrame);

        // ══════════════════════════════════════════════════════════════
        //  单文件 / 双文件配对打开与关闭管线（无队列）
        // ══════════════════════════════════════════════════════════════

        private void InvalidateCurrentOpenSession() => _openPipeline.Close();

        public void CloseMedia()
        {
            InvalidateCurrentOpenSession();
            ClearFileInfo();
        }

        /// <summary>
        /// 统一打开单个或成对媒体文件（支持拖入或选择器同时选中 JPG+MOV 自动配对）。
        /// 不再维护目录队列或文件列表。
        /// </summary>
        public async Task<bool> OpenFilesAsync(IReadOnlyList<string> filePaths, CancellationToken cancellationToken = default)
        {
            if (filePaths == null || filePaths.Count == 0)
                return false;

            IsOpeningMedia = true;
            try
            {
                var candidates = await _openPipeline.DiscoverCandidatesAsync(filePaths, cancellationToken).ConfigureAwait(false);
                if (candidates.Count == 0)
                    return false;

                var first = candidates[0];
                var request = new EditOpenRequest(first.PrimaryPath, first.MotionPath);

                async Task<bool> RunOpenOnUiAsync()
                {
                    SuggestedCompanionPath = null;
                    bool ok = await OpenMediaAsync(request, cancellationToken);
                    if (ok)
                    {
                        if (!string.IsNullOrWhiteSpace(first.ComposedVideoPath) && File.Exists(first.ComposedVideoPath))
                        {
                            _historyStack.Commit(CurrentDraft.WithReplacedVideo(first.ComposedVideoPath, externallyEdited: false));
                            _ = LoadAudioWaveformForCurrentDocumentAsync();
                        }
                        else if (!string.IsNullOrWhiteSpace(first.SuggestedCompanionPath) && File.Exists(first.SuggestedCompanionPath))
                        {
                            SuggestedCompanionPath = first.SuggestedCompanionPath;
                        }
                    }
                    return ok;
                }

                var dispatcher = App.MainWindow?.DispatcherQueue;
                if (dispatcher != null && !dispatcher.HasThreadAccess)
                {
                    var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    bool queued = dispatcher.TryEnqueue(async () =>
                    {
                        try
                        {
                            bool ok = await RunOpenOnUiAsync();
                            tcs.TrySetResult(ok);
                        }
                        catch (Exception ex)
                        {
                            tcs.TrySetException(ex);
                        }
                    });
                    if (!queued) return false;
                    return await tcs.Task.ConfigureAwait(false);
                }

                return await RunOpenOnUiAsync();
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            finally
            {
                var dispatcher = App.MainWindow?.DispatcherQueue;
                if (dispatcher != null && !dispatcher.HasThreadAccess)
                    dispatcher.TryEnqueue(() => IsOpeningMedia = false);
                else
                    IsOpeningMedia = false;
            }
        }

        public Task<bool> OpenMediaAsync(string filePath, CancellationToken externalToken = default) =>
            OpenMediaAsync(new EditOpenRequest(filePath), externalToken);

        public async Task<bool> OpenMediaAsync(EditOpenRequest request, CancellationToken externalToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);

            _previewService.CancelCurrent();
            CleanupPlayableTempVideo();

            SelectedFilePath = request.PrimaryPath;
            SelectedFileThumbnail = null;

            string ext = Path.GetExtension(request.PrimaryPath);
            bool isVideo = SupportedVideoExtensions.Contains(ext);

            if (isVideo)
            {
                SetPreviewSafe(null);
                IsPreviewLoading = false;
                PreviewClearRequested?.Invoke();
            }
            else if (IsSupportedImageExtension(ext))
            {
                _ = LoadPreviewAsync(request.PrimaryPath, updateDocumentThumbnail: true);
            }

            return await _openPipeline.OpenMediaAsync(request, externalToken).ConfigureAwait(false);
        }

        public async Task<string?> GetPlayableMotionVideoAsync(CancellationToken cancellationToken = default)
        {
            var doc = CurrentDocument;
            if (doc == null) return null;

            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath) &&
                File.Exists(CurrentDraft.ReplacedVideoPath))
            {
                return CurrentDraft.ReplacedVideoPath;
            }

            if (doc.MediaKind == EditMediaKind.Video)
                return File.Exists(doc.PrimaryPath) ? doc.PrimaryPath : null;

            if (doc.LivePhotoType == LivePhotoType.DualFile)
                return (!string.IsNullOrEmpty(doc.PairedVideoPath) && File.Exists(doc.PairedVideoPath))
                    ? doc.PairedVideoPath
                    : null;

            if (!string.IsNullOrEmpty(_playableTempVideoPath) && File.Exists(_playableTempVideoPath))
                return _playableTempVideoPath;

            if (doc.HasEmbeddedMotionVideo || doc.LivePhotoType is LivePhotoType.SingleFileJpeg or LivePhotoType.SingleFileHeic)
            {
                try
                {
                    var tempPath = await LivePhotoVideoExtractor.ExtractVideoAutoAsync(
                        doc.PrimaryPath,
                        doc.MotionVideoByteLength,
                        cancellationToken).ConfigureAwait(false);

                    if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
                    {
                        _playableTempVideoPath = tempPath;
                        return tempPath;
                    }
                }
                catch (Exception ex)
                {
                    LogService.FileOp($"GetPlayableMotionVideoAsync extract failed: {ex.Message}", LogLevel.Warning);
                }
            }

            return null;
        }

        public void CleanupPlayableTempVideo()
        {
            var path = _playableTempVideoPath;
            _playableTempVideoPath = null;
            if (!string.IsNullOrEmpty(path))
            {
                _ = Task.Run(() =>
                {
                    try { if (File.Exists(path)) File.Delete(path); }
                    catch (Exception ex) { LogService.FileOp($"CleanupPlayableTempVideo failed: {ex.Message}", Models.LogLevel.Warning); }
                });
            }
        }

        private void ClearFileInfo()
        {
            InvalidateCurrentOpenSession();

            _timelineCts?.Cancel();
            _timelineCts?.Dispose();
            _timelineCts = null;

            SelectedFilePath = null;
            CurrentFramePositionText = string.Empty;
            TimelinePositionDetailedText = string.Empty;
            SelectedFileThumbnail = null;

            _previewService.Clear();
            SetPreviewSafe(null);
            IsPreviewLoading = false;
            PreviewClearRequested?.Invoke();

            TimelineFrames.Clear();
            HasTimelineFrames = false;
            IsTimelineLoading = false;
            TimelineState = TimelineState.NotLoaded;
            SelectedTimelineFrame = null;
            CleanupPlayableTempVideo();
            ResetPlaybackAndCompareStateOnClose();

            CurrentDocument = null;
            SessionState = EditSessionState.Closed;

            StripGpsLocation = false;
            StripCameraModel = false;
            EditCaptureDate = DateTimeOffset.Now;
            EditCaptureTime = DateTime.Now.TimeOfDay;
            SuggestedCompanionPath = null;
            ResetDraftOnClose();
            NotifyTimelineVisualChanged();
        }

        private static string GetPhotoSizeDisplay(EditDocument? doc)
        {
            if (doc == null || string.IsNullOrEmpty(doc.PrimaryPath) || !File.Exists(doc.PrimaryPath))
                return "—";

            if (doc.HasEmbeddedMotionVideo && doc.MotionVideoByteLength > 0)
            {
                try
                {
                    var totalBytes = new FileInfo(doc.PrimaryPath).Length;
                    var photoBytes = totalBytes - doc.MotionVideoByteLength;
                    if (photoBytes > 0)
                        return FileSizeFormatter.Format(photoBytes);
                }
                catch { }
            }

            try { return FileSizeFormatter.Format(new FileInfo(doc.PrimaryPath).Length); }
            catch { return "—"; }
        }

        // ══════════════════════════════════════════════════════════════
        //  时间轴帧加载与管理（委托 ITimelineProvider）
        // ══════════════════════════════════════════════════════════════

        public async Task LoadTimelineAsync(EditDocument doc, CancellationToken token = default)
        {
            ArgumentNullException.ThrowIfNull(doc);

            var dispatcher = App.MainWindow?.DispatcherQueue;

            void SetLoadingState()
            {
                TimelineState = TimelineState.Loading;
                IsTimelineLoading = true;
                TimelineFrames.Clear();
                HasTimelineFrames = false;
                SelectedTimelineFrame = null;
            }

            if (dispatcher != null && !dispatcher.HasThreadAccess)
                dispatcher.TryEnqueue(SetLoadingState);
            else
                SetLoadingState();

            try
            {
                var frames = await _timelineProvider.LoadTimelineFramesAsync(doc, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;

                if (dispatcher != null && !dispatcher.HasThreadAccess)
                    dispatcher.TryEnqueue(() => ApplyTimelineFrames(frames));
                else
                    ApplyTimelineFrames(frames);
            }
            catch (OperationCanceledException)
            {
                void ApplyCanceled()
                {
                    TimelineState = TimelineState.NotLoaded;
                    IsTimelineLoading = false;
                }
                if (dispatcher != null && !dispatcher.HasThreadAccess)
                    dispatcher.TryEnqueue(ApplyCanceled);
                else
                    ApplyCanceled();
            }
            catch (Exception ex)
            {
                LogService.FileOp($"Failed to load timeline frames: {ex.Message}", LogLevel.Warning);
                void ApplyFailed()
                {
                    TimelineState = TimelineState.Failed;
                    IsTimelineLoading = false;
                    TimelineFrames.Clear();
                    HasTimelineFrames = false;
                }
                if (dispatcher != null && !dispatcher.HasThreadAccess)
                    dispatcher.TryEnqueue(ApplyFailed);
                else
                    ApplyFailed();
            }
        }

        public void ApplyTimelineFrames(IReadOnlyList<TimelineFrame> frames)
        {
            var dispatcher = App.MainWindow?.DispatcherQueue;
            if (dispatcher != null && !dispatcher.HasThreadAccess)
                dispatcher.TryEnqueue(() => ApplyTimelineFramesCore(frames));
            else
                ApplyTimelineFramesCore(frames);
        }

        private void ApplyTimelineFramesCore(IReadOnlyList<TimelineFrame> frames)
        {
            TimelineFrames.Clear();
            if (frames != null && frames.Count > 0)
            {
                foreach (var f in frames)
                {
                    if (f.Thumbnail == null && !string.IsNullOrEmpty(f.FullFramePath) && File.Exists(f.FullFramePath))
                    {
                        try
                        {
                            f.Thumbnail = new BitmapImage(new Uri(f.FullFramePath)) { DecodePixelWidth = 160 };
                        }
                        catch (Exception ex)
                        {
                            LogService.Debug($"Failed to load timeline frame thumbnail '{Path.GetFileName(f.FullFramePath)}': {ex.Message}", LogSource.UI);
                        }
                    }
                    TimelineFrames.Add(f);
                }
                HasTimelineFrames = true;
                TimelineState = TimelineState.Ready;
                IsTimelineLoading = false;

                SyncTimelineCoverMarkersFromDraft();
                var cover = frames.FirstOrDefault(f => f.IsStillPhoto) ?? frames[0];
                SelectTimelineFrameProgrammatically(cover);
                RefreshTimelineAndCanvasBindings();
                _ = LoadAudioWaveformForCurrentDocumentAsync();
            }
            else
            {
                HasTimelineFrames = false;
                TimelineState = TimelineState.NotLoaded;
                IsTimelineLoading = false;
                SelectedTimelineFrame = null;
                ResetAudioWaveform();
                RefreshAllDraftBindings();
                RefreshTimelineAndCanvasBindings();
            }

            NotifyTimelineVisualChanged();
        }

        // ══════════════════════════════════════════════════════════════
        //  大图预览加载（委托 EditPreviewService）
        // ══════════════════════════════════════════════════════════════

        private async Task LoadPreviewAsync(string imagePath, bool updateDocumentThumbnail = false)
        {
            IsPreviewLoading = true;
            try
            {
                var result = await _previewService.LoadImagePreviewAsync(imagePath).ConfigureAwait(false);
                if (result.Success && result.ImageSource != null)
                {
                    var dispatcher = App.MainWindow?.DispatcherQueue;
                    void ApplyImage()
                    {
                        if (string.Equals(_previewService.LatestRequestPath, imagePath, StringComparison.OrdinalIgnoreCase))
                        {
                            SetPreviewSafe(result.ImageSource);
                            if (updateDocumentThumbnail && SelectedFileThumbnail == null)
                                SelectedFileThumbnail = result.ImageSource;
                        }
                    }

                    if (dispatcher != null && !dispatcher.HasThreadAccess)
                        dispatcher.TryEnqueue(ApplyImage);
                    else
                        ApplyImage();
                }
            }
            catch (Exception ex)
            {
                LogService.Debug($"LoadPreviewAsync error for '{Path.GetFileName(imagePath)}': {ex.Message}", LogSource.UI);
            }
            finally
            {
                if (string.Equals(_previewService.LatestRequestPath, imagePath, StringComparison.OrdinalIgnoreCase))
                {
                    var dispatcher = App.MainWindow?.DispatcherQueue;
                    if (dispatcher != null && !dispatcher.HasThreadAccess)
                    {
                        _ = dispatcher.TryEnqueue(() => IsPreviewLoading = false);
                    }
                    else
                    {
                        IsPreviewLoading = false;
                    }
                }
            }
        }

        private async Task UpdatePreviewForTimelineFrameAsync(TimelineFrame frame)
        {
            try { await UpdatePreviewForTimelineFrameCoreAsync(frame); }
            catch (Exception ex)
            {
                LogService.Error("Timeline frame inspection failed; preview was blocked.", ex, LogSource.UI);
                if (!ReferenceEquals(SelectedTimelineFrame, frame)) return;
                SetPreviewSafe(null);
                IsPreviewLoading = false;
                if (App.MainWindow?.Content?.XamlRoot is { } root)
                {
                    try
                    {
                        await DialogService.ShowSingleAsync(root,
                            ResourceService.GetString("Preview_InspectionFailed"), ex.Message,
                            ResourceService.GetString("Msg_GotIt"));
                    }
                    catch (Exception notificationError)
                    {
                        LogService.Error("Timeline preview failure notification could not be displayed.", notificationError, LogSource.UI);
                    }
                }
            }
        }

        private async Task UpdatePreviewForTimelineFrameCoreAsync(TimelineFrame frame)
        {
            string? imagePath = null;

            if (CurrentDraft.ExternallyEditedFrames.TryGetValue(frame.FrameIndex, out var externalFramePath) &&
                !string.IsNullOrWhiteSpace(externalFramePath) &&
                File.Exists(externalFramePath))
            {
                imagePath = externalFramePath;
            }
            else if (frame.IsStillPhoto &&
                !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) &&
                File.Exists(CurrentDraft.ReplacedCoverPath))
            {
                imagePath = CurrentDraft.ReplacedCoverPath;
            }
            else if (!IsSelectedFileVideo && frame.IsSourceStillFrame && !DraftEvaluation.HasCoverChange)
            {
                imagePath = CurrentDocument?.PrimaryPath ?? SelectedFilePath;
            }
            else if (frame.IsOriginalPhoto)
            {
                if (!string.IsNullOrEmpty(frame.FullFramePath) && File.Exists(frame.FullFramePath))
                    imagePath = frame.FullFramePath;
                else
                {
                    var primaryPath = CurrentDocument?.PrimaryPath ?? SelectedFilePath;
                    if (string.IsNullOrEmpty(primaryPath) || !File.Exists(primaryPath))
                        throw new FileNotFoundException("Original photo source was not found.", primaryPath);
                    var original = await EditTimingService.TryReadOriginalPhotoBytesAsync(primaryPath, CancellationToken.None);
                    if (original.Warnings.Count > 0)
                        ((IEditExportProgressNotifier)this).NotifyWarning(string.Join(Environment.NewLine, original.Warnings), null);
                    if (original.Failure != null) throw original.Failure;
                    byte[]? origBytes = original.Bytes;
                    if (origBytes == null || origBytes.Length == 0)
                        throw new InvalidDataException("The requested Original image is absent from the inspected source.");
                    using var prepared = await ExportSourcePreparation.PrepareOriginalBytesAsync(origBytes, CancellationToken.None);
                    await LoadPreviewAsync(prepared.Path);
                    return;
                }
            }
            else if (!string.IsNullOrEmpty(frame.FullFramePath) && File.Exists(frame.FullFramePath))
            {
                imagePath = frame.FullFramePath;
            }

            if (string.IsNullOrEmpty(imagePath)) return;
            await LoadPreviewAsync(imagePath);
        }

        private static string GetRebuiltProtocolName(SourceProtocol protocol) => protocol switch
        {
            SourceProtocol.GoogleMicroVideoV1 => ResourceService.GetString("EditPage_Protocol_GoogleV1"),
            SourceProtocol.GoogleMotionPhotoV2 => ResourceService.GetString("EditPage_Protocol_GoogleV2"),
            SourceProtocol.OppoLivePhoto => ResourceService.GetString("EditPage_Protocol_OPPO"),
            SourceProtocol.VivoLivePhoto or SourceProtocol.VivoLegacyDualFile => ResourceService.GetString("EditPage_Protocol_Vivo"),
            SourceProtocol.SamsungMotionPhotoJpeg or SourceProtocol.SamsungMotionPhotoHeic => ResourceService.GetString("EditPage_Protocol_Samsung"),
            SourceProtocol.HuaweiMovingPhoto or SourceProtocol.HonorMovingPhoto => ResourceService.GetString("EditPage_Protocol_Huawei"),
            SourceProtocol.AppleLivePhoto => ResourceService.GetString("EditPage_Protocol_Apple"),
            _ => ResourceService.GetString("EditPage_Protocol_NonLive")
        };
    }
}
