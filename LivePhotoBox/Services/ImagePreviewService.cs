using LivePhotoBox.Models;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace LivePhotoBox.Services
{
    /*
     * ImagePreviewService.cs
     *
     * 统一图片预览服务。所有预览样式共用同一套优化加载逻辑：
     * LRU 内存缓存 + DecodePixelWidth 解码限制 + 相邻预加载 + 令牌取消防拥堵。
     */
    public sealed class ImagePreviewService
    {
        private readonly int _maxCacheSize;
        private readonly int _decodePixelWidth;
        private readonly int _preloadForward;
        private readonly int _preloadBackward;
        private readonly Dictionary<string, CachedEntry> _cache = new();
        private readonly LinkedList<string> _lruOrder = new();
        private readonly object _cacheLock = new();

        // 预加载取消令牌，用于随时掐断上一次未完成的预加载，防止后台拥堵
        private CancellationTokenSource? _preloadCts;

        private static int _heicConcurrencyCache;
        private static SemaphoreSlim _heicSemaphore = new(8, 8);

        private static SemaphoreSlim HeicSemaphore
        {
            get
            {
                int setting = AppSettingsService.GetValue("HeicConcurrency", 8);
                if (setting != Volatile.Read(ref _heicConcurrencyCache))
                {
                    var newSem = new SemaphoreSlim(setting, setting);
                    Interlocked.Exchange(ref _heicSemaphore, newSem);
                    Volatile.Write(ref _heicConcurrencyCache, setting);
                }
                return _heicSemaphore;
            }
        }

        private static readonly SemaphoreSlim _prioritySemaphore = new(1, 1);

        private record CachedEntry(ImageSource Image);

        public ImagePreviewService(int maxCacheSize = 20, int decodePixelWidth = 1920,
            int preloadForward = 6, int preloadBackward = 2)
        {
            _maxCacheSize = maxCacheSize;
            _decodePixelWidth = decodePixelWidth;
            _preloadForward = preloadForward;
            _preloadBackward = preloadBackward;
        }

        public Task<ImageSource?> LoadAsync(string filePath, CancellationToken token = default)
            => LoadInternalAsync(filePath, false, token);

        public Task<ImageSource?> LoadCurrentAsync(string filePath, CancellationToken token = default)
            => LoadInternalAsync(filePath, true, token);

        private async Task<ImageSource?> LoadInternalAsync(string filePath, bool usePriority, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return null;

            lock (_cacheLock)
            {
                if (_cache.TryGetValue(filePath, out var cached))
                {
                    if (_lruOrder.First?.Value != filePath)
                    {
                        _lruOrder.Remove(filePath);
                        _lruOrder.AddFirst(filePath);
                    }
                    return cached.Image;
                }
            }

            try
            {
                ImageSource? image;

                if (IsHeicFile(filePath))
                {
                    image = await LoadHeicPreviewAsync(filePath, usePriority, token);
                }
                else
                {
                    // 标准图片加载，加入对 token 的敏感响应
                    var file = await StorageFile.GetFileFromPathAsync(filePath).AsTask(token);
                    if (token.IsCancellationRequested) return null;

                    var bitmap = new BitmapImage();
                    if (_decodePixelWidth > 0)
                        bitmap.DecodePixelWidth = _decodePixelWidth;

                    using (var stream = await file.OpenReadAsync().AsTask(token))
                    {
                        if (token.IsCancellationRequested) return null;
                        await bitmap.SetSourceAsync(stream);
                    }
                    image = bitmap;
                }

                if (image == null || token.IsCancellationRequested) return null;

                lock (_cacheLock)
                {
                    _cache[filePath] = new CachedEntry(image);
                    _lruOrder.AddFirst(filePath);
                    while (_cache.Count > _maxCacheSize)
                    {
                        var last = _lruOrder.Last;
                        if (last == null) break;
                        _cache.Remove(last.Value);
                        _lruOrder.RemoveLast();
                    }
                }

                LogService.Debug($"ImagePreviewService loaded: {Path.GetFileName(filePath)} (cache={_cache.Count})", LogSource.UI);
                return image;
            }
            catch (OperationCanceledException)
            {
                // 任务被取消，静默返回
                return null;
            }
            catch (Exception ex)
            {
                LogService.Debug($"ImagePreviewService load failed: {ex.Message}", LogSource.UI);
                return null;
            }
        }

        private static bool IsHeicFile(string path) =>
            path.EndsWith(".heic", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".heif", StringComparison.OrdinalIgnoreCase);

        private async Task<ImageSource?> LoadHeicPreviewAsync(string filePath, bool usePriority, CancellationToken token)
        {
            var semaphore = usePriority ? _prioritySemaphore : HeicSemaphore;

            // 排队等信号量期间若用户已取消，WaitAsync(token) 会立即抛 OperationCanceledException 离开队列
            await semaphore.WaitAsync(token);
            try
            {
                string? tempJpegPath = null;
                try
                {
                    tempJpegPath = await Task.Run(async () =>
                    {
                        // 任务开始前检查一次
                        if (token.IsCancellationRequested) token.ThrowIfCancellationRequested();

                        var file = await StorageFile.GetFileFromPathAsync(filePath).AsTask(token);
                        using var inputStream = await file.OpenReadAsync().AsTask(token);
                        var decoder = await BitmapDecoder.CreateAsync(inputStream);

                        // 耗时操作前检查一次
                        if (token.IsCancellationRequested) token.ThrowIfCancellationRequested();

                        var transform = new BitmapTransform
                        {
                            InterpolationMode = BitmapInterpolationMode.Fant
                        };

                        if (_decodePixelWidth > 0 && decoder.PixelWidth > _decodePixelWidth)
                        {
                            double scale = (double)_decodePixelWidth / decoder.PixelWidth;
                            transform.ScaledWidth = (uint)_decodePixelWidth;
                            transform.ScaledHeight = (uint)Math.Max(1, decoder.PixelHeight * scale);
                        }

                        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                            BitmapPixelFormat.Bgra8,
                            BitmapAlphaMode.Premultiplied,
                            transform,
                            ExifOrientationMode.RespectExifOrientation,
                            ColorManagementMode.ColorManageToSRgb);

                        // 写入文件前检查一次
                        if (token.IsCancellationRequested) token.ThrowIfCancellationRequested();

                        string tempPath = Path.Combine(Path.GetTempPath(), $"lpb_prev_{Guid.NewGuid():N}.jpg");
                        using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write))
                        using (var ras = fileStream.AsRandomAccessStream())
                        {
                            var encoder = await BitmapEncoder.CreateAsync(
                                BitmapEncoder.JpegEncoderId, ras);
                            encoder.SetSoftwareBitmap(softwareBitmap);
                            await encoder.FlushAsync();
                        }

                        return tempPath;
                    }, token); // 传入 token 供后台 Task 调度器使用

                    if (token.IsCancellationRequested) return null;

                    var bitmap = new BitmapImage();
                    using (var fileStream = new FileStream(tempJpegPath, FileMode.Open, FileAccess.Read))
                    using (var ras = fileStream.AsRandomAccessStream())
                    {
                        await bitmap.SetSourceAsync(ras);
                    }

                    return bitmap;
                }
                finally
                {
                    if (tempJpegPath != null)
                    {
                        try { File.Delete(tempJpegPath); } catch { }
                    }
                }
            }
            finally
            {
                semaphore.Release();
            }
        }

        public void PreloadNeighbors(IReadOnlyList<string> allPaths, int centerIndex, int direction)
        {
            // 预加载前先掐断上一次未完成的预加载，快速滚动时及时为新图片让出算力
            var oldPreloadCts = _preloadCts;
            _preloadCts = new CancellationTokenSource();
            if (oldPreloadCts != null)
            {
                oldPreloadCts.Cancel();
                oldPreloadCts.Dispose();
            }
            var token = _preloadCts.Token;

            int forward = direction > 0 ? _preloadForward : _preloadBackward;
            int backward = direction > 0 ? _preloadBackward : _preloadForward;

            int start = Math.Max(0, centerIndex - backward);
            int end = Math.Min(allPaths.Count - 1, centerIndex + forward);

            for (int i = start; i <= end; i++)
            {
                if (i == centerIndex) continue;
                var path = allPaths[i];

                bool shouldLoad;
                lock (_cacheLock) { shouldLoad = !_cache.ContainsKey(path); }
                if (shouldLoad)
                    _ = LoadAsync(path, token); // 把预加载专属令牌传进去
            }
        }

        public void Clear()
        {
            var oldPreloadCts = _preloadCts;
            _preloadCts = null;
            if (oldPreloadCts != null)
            {
                oldPreloadCts.Cancel();
                oldPreloadCts.Dispose();
            }
            lock (_cacheLock)
            {
                _cache.Clear();
                _lruOrder.Clear();
            }
        }
    }
}