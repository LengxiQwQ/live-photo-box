using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using LivePhotoBox.Avalonia.Services;
using LivePhotoBox.Avalonia.ViewModels;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Views;

public partial class HomePage : UserControl
{
    private const int TutorialThumbnailDecodeHeight = 400;
    private static readonly ConcurrentDictionary<string, Bitmap> s_tutorialThumbnailCache = new(StringComparer.Ordinal);

    private CancellationTokenSource? _scrollAnimCts;
    private CancellationTokenSource? _thumbnailLoadCts;
    private readonly (Image Target, string AssetUri)[] _tutorialImages;

    public HomeViewModel ViewModel { get; }

    public HomePage()
    {
        ViewModel = new HomeViewModel();
        DataContext = ViewModel;
        InitializeComponent();

        _tutorialImages =
        [
            (TutorialImgCombo01, "avares://LivePhotoBox.Avalonia/Assets/Tutorials/combo-01.png"),
            (TutorialImgCombo02, "avares://LivePhotoBox.Avalonia/Assets/Tutorials/combo-02.png"),
            (TutorialImgCombo03, "avares://LivePhotoBox.Avalonia/Assets/Tutorials/combo-03.png"),
            (TutorialImgCombo04, "avares://LivePhotoBox.Avalonia/Assets/Tutorials/combo-04.png"),
            (TutorialImgSplit01, "avares://LivePhotoBox.Avalonia/Assets/Tutorials/split-01.png"),
            (TutorialImgSplit02, "avares://LivePhotoBox.Avalonia/Assets/Tutorials/split-02.png"),
            (TutorialImgSplit03, "avares://LivePhotoBox.Avalonia/Assets/Tutorials/split-03.png"),
            (TutorialImgRepair01, "avares://LivePhotoBox.Avalonia/Assets/Tutorials/repair-01.png"),
            (TutorialImgRepair02, "avares://LivePhotoBox.Avalonia/Assets/Tutorials/repair-02.png"),
            (TutorialImgRepair03, "avares://LivePhotoBox.Avalonia/Assets/Tutorials/repair-03.png"),
        ];
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _ = LoadTutorialThumbnailsAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelThumbnailLoad();
        base.OnDetachedFromVisualTree(e);
    }

    private async Task LoadTutorialThumbnailsAsync()
    {
        var pending = new List<(Image Target, string AssetUri)>();
        foreach (var entry in _tutorialImages)
        {
            if (entry.Target.Source != null)
                continue;

            if (s_tutorialThumbnailCache.TryGetValue(entry.AssetUri, out Bitmap? cached))
            {
                entry.Target.Source = cached;
                continue;
            }

            pending.Add(entry);
        }

        if (pending.Count == 0)
            return;

        CancelThumbnailLoad();
        var cts = new CancellationTokenSource();
        _thumbnailLoadCts = cts;
        CancellationToken ct = cts.Token;

        try
        {
            var decoded = await Task.Run(() =>
            {
                var results = new List<(Image Target, Bitmap Bitmap)>(pending.Count);
                foreach (var (target, uri) in pending)
                {
                    ct.ThrowIfCancellationRequested();
                    Bitmap bmp = GetOrDecodeThumbnail(uri);
                    results.Add((target, bmp));
                }
                return results;
            }, ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested)
                return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested)
                    return;

                foreach (var (target, bmp) in decoded)
                {
                    if (target.Source == null)
                        target.Source = bmp;
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Detached before thumbnail decoding completed.
        }
        catch
        {
            // Ignore non-fatal tutorial thumbnail decode failures.
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _thumbnailLoadCts, null, cts), cts))
                cts.Dispose();
        }
    }

    private static Bitmap GetOrDecodeThumbnail(string uri)
    {
        if (s_tutorialThumbnailCache.TryGetValue(uri, out Bitmap? existing))
            return existing;

        Bitmap created;
        using (Stream stream = AssetLoader.Open(new Uri(uri)))
        {
            created = Bitmap.DecodeToHeight(stream, TutorialThumbnailDecodeHeight);
        }

        if (s_tutorialThumbnailCache.TryAdd(uri, created))
            return created;

        created.Dispose();
        return s_tutorialThumbnailCache[uri];
    }

    private void CancelThumbnailLoad()
    {
        CancellationTokenSource? old = Interlocked.Exchange(ref _thumbnailLoadCts, null);
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }

    private async void OnScrollToTutorialsClicked(object? sender, RoutedEventArgs e)
    {
        if (CoreFeaturesHeader.TranslatePoint(new Point(0, 0), RootScrollViewer.Content as Visual ?? RootScrollViewer) is not { } pt)
            return;

        double targetY = Math.Max(0, pt.Y - 12);
        double startY = RootScrollViewer.Offset.Y;
        if (Math.Abs(targetY - startY) < 4)
            return;

        _scrollAnimCts?.Cancel();
        _scrollAnimCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scrollAnimCts = cts;

        const double durationMs = 240.0;
        var sw = Stopwatch.StartNew();
        try
        {
            while (sw.Elapsed.TotalMilliseconds < durationMs && !cts.IsCancellationRequested)
            {
                double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / durationMs, 0.0, 1.0);
                double eased = 1.0 - Math.Pow(1.0 - t, 3); // CubicEaseOut
                RootScrollViewer.Offset = new Vector(RootScrollViewer.Offset.X, startY + (targetY - startY) * eased);
                await Task.Delay(14, cts.Token);
            }

            if (!cts.IsCancellationRequested)
                RootScrollViewer.Offset = new Vector(RootScrollViewer.Offset.X, targetY);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer scroll click.
        }
    }

    private async void OnTutorialImageClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string assetUri })
            return;

        try
        {
            Stream stream = AssetLoader.Open(new Uri(assetUri));
            Bitmap bmp;
            using (stream)
            {
                bmp = new Bitmap(stream);
            }

            if (TopLevel.GetTopLevel(this) is MainWindow mainWin &&
                mainWin.FindControl<Controls.LightboxPreview>("GlobalLightbox") is { } lightbox)
            {
                string fileName = Path.GetFileName(new Uri(assetUri).AbsolutePath);
                lightbox.ShowBitmap(bmp, fileName, ownBitmap: true);
                return;
            }

            var previewBorder = new Border
            {
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                BorderThickness = new Thickness(1),
                MaxWidth = 860,
                MaxHeight = 560,
                Child = new Image
                {
                    Source = bmp,
                    Stretch = Stretch.Uniform
                }
            };
            if (this.TryFindResource("CardStrokeColorDefaultBrush", ActualThemeVariant, out object? strokeObj) && strokeObj is IBrush strokeBrush)
            {
                previewBorder.BorderBrush = strokeBrush;
            }
            var dialog = new FAContentDialog
            {
                Content = previewBorder,
                CloseButtonText = ResourceService.GetString("Msg_GotIt"),
                DefaultButton = FAContentDialogButton.Close
            };
            await AvaloniaDialogService.Instance.ShowCustomAsync(dialog);
            bmp.Dispose();
        }
        catch
        {
            // Ignore preview errors.
        }
    }
}
