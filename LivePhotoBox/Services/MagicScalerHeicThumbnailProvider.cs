using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Workspace;
using PhotoSauce.MagicScaler;
using PhotoSauce.NativeCodecs.Libheif;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Services
{
    /// <summary>
    /// 基于 PhotoSauce MagicScaler + Libheif 的 HEIC 缩略图解码器。
    /// 直接通过 MagicScaler WIC 管线解码缩放到目标尺寸并编码为 JPEG；
    /// 若遇复合容器或直解异常，经 SourceInspector + SourceExtractor 提取受验证主图后再解码。
    /// </summary>
    public sealed class MagicScalerHeicThumbnailProvider : IThumbnailProvider
    {
        static MagicScalerHeicThumbnailProvider()
        {
            CodecManager.Configure(codecs => codecs.UseLibheif());
        }

        public string Name => "MagicScaler (PhotoSauce)";

        public async Task<(byte[] data, int width, int height)> LoadHeicThumbnailAsync(
            string imagePath, uint targetSize)
        {
            var data = await Task.Run(async () =>
            {
                try
                {
                    return ProcessToJpegBytes(imagePath, targetSize);
                }
                catch (Exception)
                {
                    return await LoadInspectedPrimaryThumbnailAsync(imagePath, targetSize).ConfigureAwait(false)
                        ?? Array.Empty<byte>();
                }
            }).ConfigureAwait(false);

            return (data, (int)targetSize, (int)targetSize);
        }

        public static async Task<byte[]?> LoadInspectedPrimaryThumbnailAsync(
            string imagePath, uint targetSize, CancellationToken token = default)
        {
            // Decode a transaction-owned primary image extracted under
            // Inspector authority. Never guess/truncate a HEIF box range.
            using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, null, token).ConfigureAwait(false);
            using var workspace = new MediaWorkspace();
            var extracted = await new SourceExtractor().ExtractAsync(
                inspected.ExtractionPlan, imagePath, null, workspace, token).ConfigureAwait(false);
            using var cleanupPlan = extracted.CleanupPlan;
            return await Task.Run(() => ProcessToJpegBytes(extracted.PrimaryImage.Path, targetSize), token).ConfigureAwait(false);
        }

        private static byte[] ProcessToJpegBytes(string imagePath, uint targetSize)
        {
            var settings = new ProcessImageSettings
            {
                Width = (int)targetSize,
                Height = (int)targetSize,
                ResizeMode = CropScaleMode.Max,
                EncoderOptions = JpegEncoderOptions.Default,
            };

            using var outputStream = new MemoryStream();
            MagicImageProcessor.ProcessImage(imagePath, outputStream, settings);
            return outputStream.ToArray();
        }
    }
}
