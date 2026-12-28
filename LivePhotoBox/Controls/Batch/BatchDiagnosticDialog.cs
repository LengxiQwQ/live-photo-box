using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;
using LivePhotoBox.Services;
using LivePhotoBox.Models;
using SymbolIcon = FluentIcons.Avalonia.Fluent.SymbolIcon;

namespace LivePhotoBox.Controls.Batch;

public sealed record BatchInspectorRequest(
    Control Anchor,
    string Title,
    string DetailText,
    string? Subject = null,
    string? StatusLabel = null,
    ProcessStatus? Status = null,
    string? RelatedPath = null,
    OverlayPlacement PreferredPlacement = OverlayPlacement.Left);

/// <summary>
/// Fluent 3 in-window anchored inspector popover and fallback dialog for inspecting task outcomes,
/// failure diagnostics, or scan findings with directional beak, semantic status chrome, and smooth motion.
/// </summary>
public static class BatchDiagnosticDialog
{
    private static AnchoredInspectorSession? _activeSession;

    public static void DismissActive()
    {
        _activeSession?.Dismiss(immediate: true);
        _activeSession = null;
    }

    public static void ShowAnchored(
        Control? anchor,
        string title,
        string detailText,
        string? relatedPath = null)
    {
        if (string.IsNullOrWhiteSpace(detailText))
            return;

        if (anchor == null)
        {
            _ = ShowAsync(title, detailText, relatedPath);
            return;
        }

        ShowAnchored(new BatchInspectorRequest(
            Anchor: anchor,
            Title: title,
            DetailText: detailText,
            RelatedPath: relatedPath));
    }

    public static void ShowAnchored(BatchInspectorRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.DetailText))
            return;

        TopLevel? topLevel = TopLevel.GetTopLevel(request.Anchor);
        OverlayLayer? overlayLayer = topLevel != null ? OverlayLayer.GetOverlayLayer(topLevel) : null;

        if (topLevel == null || overlayLayer == null)
        {
            _ = ShowAsync(request.Title, request.DetailText, request.RelatedPath);
            return;
        }

        // Toggle off if clicking the same active anchor while open
        if (_activeSession != null &&
            _activeSession.IsAlive &&
            !_activeSession.IsClosing &&
            ReferenceEquals(_activeSession.Anchor, request.Anchor))
        {
            _activeSession.Dismiss(immediate: false);
            return;
        }

        // Smoothly glide existing popover in the same TopLevel to the new anchor
        if (_activeSession != null &&
            _activeSession.IsAlive &&
            ReferenceEquals(_activeSession.TopLevel, topLevel))
        {
            _activeSession.Retarget(request);
            return;
        }

        _activeSession?.Dismiss(immediate: true);
        _activeSession = new AnchoredInspectorSession(topLevel, overlayLayer, request, () => _activeSession = null);
        _activeSession.Open();
    }

    public static async Task ShowAsync(string title, string detailText, string? relatedPath = null)
    {
        if (string.IsNullOrWhiteSpace(detailText)) return;

        var scroll = new ScrollViewer
        {
            MaxHeight = 360,
            MinWidth = 420,
            MaxWidth = 560,
            Content = new SelectableTextBlock
            {
                Text = detailText,
                TextWrapping = TextWrapping.Wrap,
                Classes = { "lpb-body-compact" }
            }
        };

        bool canReveal = !string.IsNullOrWhiteSpace(relatedPath) &&
                         (File.Exists(relatedPath) || Directory.Exists(relatedPath));

        var dialog = new FAContentDialog
        {
            Title = string.IsNullOrWhiteSpace(title)
                ? ResourceService.GetString("ProductOutcome_ResultTitle")
                : title,
            Content = scroll,
            PrimaryButtonText = canReveal ? ResourceService.GetString("SplitPage_Menu_ShowInFolder.Text") : string.Empty,
            CloseButtonText = ResourceService.GetString("Msg_GotIt"),
            DefaultButton = FAContentDialogButton.Close
        };

        FAContentDialogResult result = await DialogService.Instance.ShowCustomAsync(dialog);
        if (result == FAContentDialogResult.Primary && canReveal && relatedPath != null)
            RevealPath(relatedPath);
    }

    private static void RevealPath(string path)
    {
        if (File.Exists(path))
            FilePickerService.Instance.RevealFileInExplorer(path);
        else if (Directory.Exists(path))
            FilePickerService.Instance.OpenFolderInExplorer(path);
    }

    private static string Resolve(string key, string fallback)
    {
        string value = ResourceService.GetString(key);
        return string.IsNullOrWhiteSpace(value) || value == key ? fallback : value;
    }

    private sealed class AnchoredInspectorSession
    {
        private const double CardMinWidth = 300;
        private const double CardMaxWidth = 420;
        private const double OpenDurationMs = 190.0;
        private const double CloseDurationMs = 135.0;
        private const double GlideDurationMs = 195.0;
        private const double BeakCollapsedScale = 0.80;

        private readonly OverlayLayer _overlayLayer;
        private readonly Action _onDisposed;
        private readonly Canvas _hostCanvas;
        private readonly FluentCalloutSurface _surface;
        private readonly Grid _rootLayout;
        private readonly Border _headerIconBadge;
        private readonly SymbolIcon _headerIcon;
        private readonly TextBlock _titleText;
        private readonly Border _statusPill;
        private readonly TextBlock _statusPillText;
        private readonly TextBlock _subjectText;
        private readonly StackPanel _bodyContent;
        private readonly ScrollViewer _bodyScroll;
        private readonly Button _copyBtn;
        private readonly SymbolIcon _copyBtnIcon;
        private readonly TextBlock _copyBtnText;
        private readonly Button _revealBtn;

        private readonly ScaleTransform _scaleTransform = new(1, 1);
        private readonly TranslateTransform _translateTransform = new(0, 0);

        private BatchInspectorRequest _request;
        private ScrollViewer? _anchorScroll;
        private EventHandler<ScrollChangedEventArgs>? _scrollHandler;
        private EventHandler<VisualTreeAttachmentEventArgs>? _anchorDetachedHandler;

        private bool _isAlive = true;
        private bool _isClosing;
        private int _copyVersion;
        private int _animGeneration;

        private double _currentLeft;
        private double _currentTop;
        private double _currentArrowOffset;
        private OverlayPlacement _currentSide = OverlayPlacement.Left;
        private bool _currentShowArrow = true;

        public TopLevel TopLevel { get; }
        public Control Anchor => _request.Anchor;
        public bool IsAlive => _isAlive;
        public bool IsClosing => _isClosing;

        public AnchoredInspectorSession(
            TopLevel topLevel,
            OverlayLayer overlayLayer,
            BatchInspectorRequest request,
            Action onDisposed)
        {
            TopLevel = topLevel;
            _overlayLayer = overlayLayer;
            _request = request;
            _onDisposed = onDisposed;

            // ── Header ──
            _headerIcon = new SymbolIcon
            {
                Symbol = Symbol.Info,
                FontSize = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _headerIconBadge = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = _headerIcon
            };

            _titleText = new TextBlock
            {
                Classes = { "lpb-card-title" },
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            _titleText.Bind(TextBlock.ForegroundProperty, _titleText.GetResourceObservable("LpbTextBrush"));

            _statusPillText = new TextBlock
            {
                Classes = { "lpb-caption" },
                VerticalAlignment = VerticalAlignment.Center
            };
            _statusPill = new Border
            {
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = _statusPillText
            };

            var titleRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                Children = { _titleText, _statusPill }
            };

            _subjectText = new TextBlock
            {
                Classes = { "lpb-body-compact" },
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 270
            };
            _subjectText.Bind(TextBlock.ForegroundProperty, _subjectText.GetResourceObservable("LpbText2Brush"));

            var titleStack = new StackPanel
            {
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { titleRow, _subjectText }
            };

            var closeBtn = new Button
            {
                Classes = { "lpb-btn-ghost", "lpb-icon", "lpb-compact" },
                VerticalAlignment = VerticalAlignment.Top,
                Content = new SymbolIcon { Symbol = Symbol.Dismiss, FontSize = 12 }
            };
            closeBtn.Click += (_, _) => Dismiss(immediate: false);

            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 10,
                Margin = new Thickness(14, 12, 10, 10)
            };
            headerGrid.Children.Add(_headerIconBadge);
            Grid.SetColumn(titleStack, 1);
            headerGrid.Children.Add(titleStack);
            Grid.SetColumn(closeBtn, 2);
            headerGrid.Children.Add(closeBtn);

            var headerDivider = new Border { Classes = { "lpb-divider" } };

            // ── Structured Body ──
            _bodyContent = new StackPanel
            {
                Spacing = 8,
                Margin = new Thickness(14, 10, 14, 12)
            };
            _bodyScroll = new ScrollViewer
            {
                MaxHeight = 250,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = _bodyContent
            };

            // ── Tinted Footer ──
            _copyBtnIcon = new SymbolIcon { Symbol = Symbol.Copy, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            _copyBtnText = new TextBlock
            {
                Text = Resolve("Batch_Diag_Copy.Content", "复制详情"),
                Classes = { "lpb-body-compact" },
                VerticalAlignment = VerticalAlignment.Center
            };
            _copyBtn = new Button
            {
                Classes = { "lpb-btn", "lpb-compact" },
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children = { _copyBtnIcon, _copyBtnText }
                }
            };
            _copyBtn.Click += OnCopyClicked;

            _revealBtn = new Button
            {
                Classes = { "lpb-btn-accent", "lpb-compact" },
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new SymbolIcon { Symbol = Symbol.FolderOpen, FontSize = 13, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock
                        {
                            Text = ResourceService.GetString("SplitPage_Menu_ShowInFolder.Text"),
                            Classes = { "lpb-body-compact" },
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };
            _revealBtn.Click += OnRevealClicked;

            var footerButtons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right,
                Children = { _copyBtn, _revealBtn }
            };

            var footerContainer = new Border
            {
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(12, 9, 12, 9),
                Child = footerButtons
            };
            footerContainer.Bind(Border.BackgroundProperty, footerContainer.GetResourceObservable("LpbPopoverFooterBgBrush"));
            footerContainer.Bind(Border.BorderBrushProperty, footerContainer.GetResourceObservable("LpbDividerBrush"));

            // ── Card Content Root ──
            _rootLayout = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
                MinWidth = CardMinWidth,
                MaxWidth = CardMaxWidth
            };
            _rootLayout.Children.Add(headerGrid);
            Grid.SetRow(headerDivider, 1);
            _rootLayout.Children.Add(headerDivider);
            Grid.SetRow(_bodyScroll, 2);
            _rootLayout.Children.Add(_bodyScroll);
            Grid.SetRow(footerContainer, 3);
            _rootLayout.Children.Add(footerContainer);

            _surface = new FluentCalloutSurface(_rootLayout, cornerRadius: 10, useFooterFillOnBottom: true)
            {
                RenderTransformOrigin = RelativePoint.Center,
                RenderTransform = new TransformGroup
                {
                    Children = { _scaleTransform, _translateTransform }
                },
                Opacity = 0
            };
            LpbRenderAssist.SetGrayscaleText(_surface, true);
            LpbRenderAssist.SetAlignBaselines(_surface, true);

            _hostCanvas = new Canvas
            {
                Background = null,
                ClipToBounds = false,
                Children = { _surface }
            };
        }

        public void Open()
        {
            ApplyRequestContent(_request);
            HookAnchorEvents(_request.Anchor);
            HookTopLevelEvents();

            _surface.Opacity = 0;
            _overlayLayer.Children.Add(_hostCanvas);
            SyncHostCanvasBounds();

            OverlayPlacementResult initialPlacement = MeasureAndPlace(_request.Anchor, _request.PreferredPlacement);
            ApplyPlacementImmediate(initialPlacement);

            // Start the beak-anchored scale animation once first template layout pass settles
            // so card Bounds & beak-tip RenderTransformOrigin are 100% exact from frame 0
            Dispatcher.UIThread.Post(() =>
            {
                if (!_isAlive || _isClosing) return;
                SyncHostCanvasBounds();
                OverlayPlacementResult refined = MeasureAndPlace(_request.Anchor, _request.PreferredPlacement);
                ApplyPlacementImmediate(refined);
                StartOpenAnimation();
            }, DispatcherPriority.Loaded);
        }

        private void SyncHostCanvasBounds()
        {
            Size viewport = _overlayLayer.Bounds.Size;
            if (viewport.Width <= 1 || viewport.Height <= 1)
                viewport = TopLevel.ClientSize;
            Canvas.SetLeft(_hostCanvas, 0);
            Canvas.SetTop(_hostCanvas, 0);
            _hostCanvas.Width = viewport.Width;
            _hostCanvas.Height = viewport.Height;
        }

        private void ApplyPlacementImmediate(OverlayPlacementResult placement)
        {
            _currentLeft = placement.Left;
            _currentTop = placement.Top;
            _currentSide = placement.ResolvedSide;
            _currentArrowOffset = placement.ArrowCenterOffset;
            _currentShowArrow = placement.ShowArrow;

            Canvas.SetLeft(_surface, _currentLeft);
            Canvas.SetTop(_surface, _currentTop);
            _surface.UpdateArrow(_currentSide, _currentArrowOffset, _currentShowArrow);
        }

        public void Retarget(BatchInspectorRequest nextRequest)
        {
            if (!_isAlive) return;

            _isClosing = false;
            UnhookAnchorEvents();
            _request = nextRequest;
            HookAnchorEvents(_request.Anchor);

            ApplyRequestContent(_request);

            OverlayPlacementResult targetPlacement = MeasureAndPlace(_request.Anchor, _request.PreferredPlacement);
            StartGlideAnimation(targetPlacement);
        }

        public void Dismiss(bool immediate)
        {
            if (!_isAlive) return;
            if (_isClosing && !immediate) return;

            if (immediate)
            {
                TearDown();
                return;
            }

            if (!LpbSystemMotion.IsAnimationEnabled)
            {
                TearDown();
                return;
            }

            _isClosing = true;
            int gen = ++_animGeneration;
            _surface.RenderTransformOrigin = _surface.GetBeakTipOrigin();
            double startOpacity = _surface.Opacity;
            double startScale = _scaleTransform.ScaleX;
            var sw = Stopwatch.StartNew();

            void Step(TimeSpan _)
            {
                if (!_isAlive || !_isClosing || _animGeneration != gen) return;

                double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / CloseDurationMs, 0.0, 1.0);
                double eased = t * t; // ease-in quadratic toward beak tip
                _surface.Opacity = startOpacity * (1.0 - eased);
                double scale = startScale + (BeakCollapsedScale - startScale) * eased;
                _scaleTransform.ScaleX = scale;
                _scaleTransform.ScaleY = scale;

                if (t < 1.0)
                    TopLevel.RequestAnimationFrame(Step);
                else
                    TearDown();
            }

            TopLevel.RequestAnimationFrame(Step);
        }

        private void StartOpenAnimation()
        {
            int gen = ++_animGeneration;
            if (!LpbSystemMotion.IsAnimationEnabled)
            {
                _surface.Opacity = 1;
                _scaleTransform.ScaleX = 1;
                _scaleTransform.ScaleY = 1;
                _translateTransform.X = 0;
                _translateTransform.Y = 0;
                return;
            }
            _surface.RenderTransformOrigin = _surface.GetBeakTipOrigin();

            _surface.Opacity = 0;
            _scaleTransform.ScaleX = BeakCollapsedScale;
            _scaleTransform.ScaleY = BeakCollapsedScale;
            _translateTransform.X = 0;
            _translateTransform.Y = 0;

            var sw = Stopwatch.StartNew();

            void Step(TimeSpan _)
            {
                if (!_isAlive || _isClosing || _animGeneration != gen) return;

                double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / OpenDurationMs, 0.0, 1.0);
                double eased = 1.0 - Math.Pow(1.0 - t, 3.0); // ease-out cubic blooming from beak tip

                _surface.Opacity = Math.Min(1.0, t * 1.5);
                double scale = BeakCollapsedScale + (1.0 - BeakCollapsedScale) * eased;
                _scaleTransform.ScaleX = scale;
                _scaleTransform.ScaleY = scale;

                if (t < 1.0)
                    TopLevel.RequestAnimationFrame(Step);
                else
                {
                    _surface.Opacity = 1;
                    _scaleTransform.ScaleX = 1;
                    _scaleTransform.ScaleY = 1;
                }
            }

            TopLevel.RequestAnimationFrame(Step);
        }

        private void StartGlideAnimation(OverlayPlacementResult target)
        {
            int gen = ++_animGeneration;
            if (!LpbSystemMotion.IsAnimationEnabled)
            {
                _currentLeft = target.Left;
                _currentTop = target.Top;
                _currentArrowOffset = target.ArrowCenterOffset;
                _currentSide = target.ResolvedSide;
                _currentShowArrow = target.ShowArrow;
                Canvas.SetLeft(_surface, _currentLeft);
                Canvas.SetTop(_surface, _currentTop);
                _surface.UpdateArrow(_currentSide, _currentArrowOffset, _currentShowArrow);
                _surface.Opacity = 1;
                _scaleTransform.ScaleX = 1;
                _scaleTransform.ScaleY = 1;
                _translateTransform.X = 0;
                _translateTransform.Y = 0;
                _bodyContent.Opacity = 1;
                return;
            }
            double fromLeft = _currentLeft;
            double fromTop = _currentTop;
            double fromArrow = _currentArrowOffset;
            double fromOpacity = _surface.Opacity;
            double fromScale = _scaleTransform.ScaleX;

            bool sameSide = _currentSide == target.ResolvedSide;
            _currentSide = target.ResolvedSide;
            _currentShowArrow = target.ShowArrow;

            _bodyContent.Opacity = 0.25;
            var sw = Stopwatch.StartNew();

            void Step(TimeSpan _)
            {
                if (!_isAlive || _isClosing || _animGeneration != gen) return;

                double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / GlideDurationMs, 0.0, 1.0);
                double eased = 1.0 - Math.Pow(1.0 - t, 3.0);

                _currentLeft = fromLeft + (target.Left - fromLeft) * eased;
                _currentTop = fromTop + (target.Top - fromTop) * eased;
                _currentArrowOffset = sameSide
                    ? fromArrow + (target.ArrowCenterOffset - fromArrow) * eased
                    : target.ArrowCenterOffset;

                Canvas.SetLeft(_surface, _currentLeft);
                Canvas.SetTop(_surface, _currentTop);
                _surface.UpdateArrow(_currentSide, _currentArrowOffset, _currentShowArrow);

                _surface.Opacity = fromOpacity + (1.0 - fromOpacity) * eased;
                double scale = fromScale + (1.0 - fromScale) * eased;
                _scaleTransform.ScaleX = scale;
                _scaleTransform.ScaleY = scale;
                _translateTransform.X = 0;
                _translateTransform.Y = 0;
                _bodyContent.Opacity = 0.25 + 0.75 * eased;

                if (t < 1.0)
                    TopLevel.RequestAnimationFrame(Step);
                else
                {
                    _currentLeft = target.Left;
                    _currentTop = target.Top;
                    _currentArrowOffset = target.ArrowCenterOffset;
                    Canvas.SetLeft(_surface, _currentLeft);
                    Canvas.SetTop(_surface, _currentTop);
                    _surface.UpdateArrow(_currentSide, _currentArrowOffset, _currentShowArrow);
                    _surface.Opacity = 1;
                    _scaleTransform.ScaleX = 1;
                    _scaleTransform.ScaleY = 1;
                    _bodyContent.Opacity = 1;
                }
            }

            TopLevel.RequestAnimationFrame(Step);
        }

        private OverlayPlacementResult MeasureAndPlace(Control anchor, OverlayPlacement preferred)
        {
            Size viewport = _overlayLayer.Bounds.Size;
            if (viewport.Width <= 1 || viewport.Height <= 1)
                viewport = TopLevel.ClientSize;

            _surface.Measure(new Size(CardMaxWidth, Math.Max(200, viewport.Height - 40)));
            Size cardSize = _surface.DesiredSize;
            if (cardSize.Width < CardMinWidth)
                cardSize = new Size(CardMinWidth, cardSize.Height);

            if (!OverlayPositioner.TryGetBoundsInOverlay(anchor, _overlayLayer, out Rect targetBounds))
            {
                double cx = Math.Max(16, (viewport.Width - cardSize.Width) / 2.0);
                double cy = Math.Max(16, (viewport.Height - cardSize.Height) / 2.0);
                return new OverlayPlacementResult(cx, cy, OverlayPlacement.Left, cardSize.Height / 2.0, ShowArrow: false);
            }

            return OverlayPositioner.ComputePlacement(
                targetBounds,
                cardSize,
                viewport,
                preferred,
                gap: OverlayPositioner.DefaultGap,
                margin: OverlayPositioner.DefaultViewportMargin);
        }

        private void ApplyRequestContent(BatchInspectorRequest request)
        {
            string resolvedTitle = string.IsNullOrWhiteSpace(request.Title)
                ? ResourceService.GetString("ProductOutcome_ResultTitle")
                : request.Title;
            _titleText.Text = resolvedTitle;

            // Semantic badge styling
            var (symbol, bgKey, borderKey, fgKey) = ResolveSemantics(request.Status);
            _headerIcon.Symbol = symbol;
            _headerIcon.Bind(SymbolIcon.ForegroundProperty, _headerIcon.GetResourceObservable(fgKey));
            _headerIconBadge.Bind(Border.BackgroundProperty, _headerIconBadge.GetResourceObservable(bgKey));
            _headerIconBadge.Bind(Border.BorderBrushProperty, _headerIconBadge.GetResourceObservable(borderKey));

            if (!string.IsNullOrWhiteSpace(request.StatusLabel))
            {
                _statusPillText.Text = request.StatusLabel;
                _statusPillText.Bind(TextBlock.ForegroundProperty, _statusPillText.GetResourceObservable(fgKey));
                _statusPill.Bind(Border.BackgroundProperty, _statusPill.GetResourceObservable(bgKey));
                _statusPill.Bind(Border.BorderBrushProperty, _statusPill.GetResourceObservable(borderKey));
                _statusPill.IsVisible = true;
            }
            else
            {
                _statusPill.IsVisible = false;
            }

            if (!string.IsNullOrWhiteSpace(request.Subject))
            {
                _subjectText.Text = request.Subject;
                _subjectText.IsVisible = true;
            }
            else
            {
                _subjectText.IsVisible = false;
            }

            // Reset copy button label
            _copyVersion++;
            _copyBtnIcon.Symbol = Symbol.Copy;
            _copyBtnIcon.ClearValue(SymbolIcon.ForegroundProperty);
            _copyBtnText.Text = Resolve("Batch_Diag_Copy.Content", "复制详情");

            // Reveal button visibility
            bool canReveal = !string.IsNullOrWhiteSpace(request.RelatedPath) &&
                             (File.Exists(request.RelatedPath) || Directory.Exists(request.RelatedPath));
            _revealBtn.IsVisible = canReveal;

            // Build structured detail body
            BuildStructuredBody(request);
            _bodyScroll.Offset = new Vector(0, 0);
        }

        private void BuildStructuredBody(BatchInspectorRequest request)
        {
            _bodyContent.Children.Clear();

            string[] rawLines = request.DetailText
                .Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .ToArray();

            bool skippedSubject = false;
            bool skippedStatus = false;

            foreach (string line in rawLines)
            {
                // Avoid repeating subject or status label if already prominently shown in header
                if (!skippedSubject && !string.IsNullOrWhiteSpace(request.Subject) &&
                    string.Equals(line, request.Subject.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    skippedSubject = true;
                    continue;
                }
                if (!skippedStatus && !string.IsNullOrWhiteSpace(request.StatusLabel) &&
                    string.Equals(line, request.StatusLabel.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    skippedStatus = true;
                    continue;
                }

                if (LooksLikeFilePath(line))
                {
                    _bodyContent.Children.Add(CreatePathChip(label: null, path: line));
                    continue;
                }

                if (TrySplitKeyValue(line, out string key, out string value))
                {
                    if (LooksLikeFilePath(value))
                        _bodyContent.Children.Add(CreatePathChip(key, value));
                    else
                        _bodyContent.Children.Add(CreateKeyValueRow(key, value));
                    continue;
                }

                var tb = new SelectableTextBlock
                {
                    Text = line,
                    TextWrapping = TextWrapping.Wrap,
                    Classes = { "lpb-body-compact" }
                };
                tb.Bind(TextBlock.ForegroundProperty, tb.GetResourceObservable("LpbTextBrush"));
                _bodyContent.Children.Add(tb);
            }

            if (_bodyContent.Children.Count == 0)
            {
                var fallback = new SelectableTextBlock
                {
                    Text = request.DetailText,
                    TextWrapping = TextWrapping.Wrap,
                    Classes = { "lpb-body-compact" }
                };
                fallback.Bind(TextBlock.ForegroundProperty, fallback.GetResourceObservable("LpbTextBrush"));
                _bodyContent.Children.Add(fallback);
            }
        }

        private static Control CreateKeyValueRow(string label, string value)
        {
            var labelText = new TextBlock
            {
                Text = label,
                Classes = { "lpb-caption" },
                Margin = new Thickness(0, 1, 0, 0)
            };
            labelText.Bind(TextBlock.ForegroundProperty, labelText.GetResourceObservable("LpbText3Brush"));

            var valueText = new SelectableTextBlock
            {
                Text = value,
                TextWrapping = TextWrapping.Wrap,
                Classes = { "lpb-body-compact" }
            };
            valueText.Bind(TextBlock.ForegroundProperty, valueText.GetResourceObservable("LpbTextBrush"));

            var stack = new StackPanel
            {
                Spacing = 2,
                Children = { labelText, valueText }
            };
            return stack;
        }

        private static Control CreatePathChip(string? label, string path)
        {
            var innerStack = new StackPanel { Spacing = 3 };

            if (!string.IsNullOrWhiteSpace(label))
            {
                var lbl = new TextBlock
                {
                    Text = label,
                    Classes = { "lpb-caption" }
                };
                lbl.Bind(TextBlock.ForegroundProperty, lbl.GetResourceObservable("LpbText3Brush"));
                innerStack.Children.Add(lbl);
            }

            var pathIcon = new SymbolIcon
            {
                Symbol = Directory.Exists(path) ? Symbol.Folder : Symbol.Document,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0)
            };
            pathIcon.Bind(SymbolIcon.ForegroundProperty, pathIcon.GetResourceObservable("LpbText3Brush"));

            var pathText = new SelectableTextBlock
            {
                Text = path,
                TextWrapping = TextWrapping.Wrap,
                Classes = { "lpb-body-compact" }
            };
            pathText.Bind(TextBlock.ForegroundProperty, pathText.GetResourceObservable("LpbText2Brush"));

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 6
            };
            row.Children.Add(pathIcon);
            Grid.SetColumn(pathText, 1);
            row.Children.Add(pathText);
            innerStack.Children.Add(row);

            var box = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(9, 6),
                Child = innerStack
            };
            box.Bind(Border.BackgroundProperty, box.GetResourceObservable("LpbSurfaceSubtleBrush"));
            box.Bind(Border.BorderBrushProperty, box.GetResourceObservable("LpbBorderBrush"));
            return box;
        }

        private static bool LooksLikeFilePath(string text)
        {
            if (text.Length < 4) return false;
            // Windows drive path (e.g. C:\... or D:/...) or UNC path \\server\...
            if (char.IsLetter(text[0]) && text[1] == ':' && (text[2] == '\\' || text[2] == '/'))
                return true;
            if (text.StartsWith(@"\\", StringComparison.Ordinal))
                return true;
            return false;
        }

        private static bool TrySplitKeyValue(string line, out string key, out string value)
        {
            key = string.Empty;
            value = string.Empty;

            int colonIdx = line.IndexOf('：');
            if (colonIdx < 0)
                colonIdx = line.IndexOf(':');

            if (colonIdx <= 0 || colonIdx > 22 || colonIdx >= line.Length - 1)
                return false;

            // Don't mistake a drive letter (C:\) or URL scheme (http://) for a key-value pair
            if (colonIdx == 1 && char.IsLetter(line[0]))
                return false;
            if (colonIdx + 2 < line.Length && line[colonIdx + 1] == '/' && line[colonIdx + 2] == '/')
                return false;

            string k = line[..colonIdx].Trim();
            string v = line[(colonIdx + 1)..].Trim();
            if (k.Length == 0 || v.Length == 0)
                return false;

            key = k;
            value = v;
            return true;
        }

        private static (Symbol Symbol, string BgKey, string BorderKey, string FgKey) ResolveSemantics(ProcessStatus? status) => status switch
        {
            ProcessStatus.Success => (Symbol.CheckmarkCircle, "LpbOkBgBrush", "LpbOkBorderBrush", "LpbOkTextBrush"),
            ProcessStatus.Failed => (LpbIcons.Failed, "LpbErrBgBrush", "LpbErrBorderBrush", "LpbErrTextBrush"),
            ProcessStatus.Warning => (Symbol.Warning, "LpbWarnBgBrush", "LpbWarnBorderBrush", "LpbWarnTextBrush"),
            ProcessStatus.Pending => (Symbol.Clock, "LpbWarnBgBrush", "LpbWarnBorderBrush", "LpbWarnTextBrush"),
            ProcessStatus.Processing => (Symbol.ArrowSync, "LpbInfoBgBrush", "LpbInfoBorderBrush", "LpbInfoTextBrush"),
            ProcessStatus.Cancelled => (Symbol.Prohibited, "LpbSurfaceSubtleBrush", "LpbBorderBrush", "LpbText2Brush"),
            _ => (Symbol.Info, "LpbInfoBgBrush", "LpbInfoBorderBrush", "LpbInfoTextBrush")
        };

        private async void OnCopyClicked(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (TopLevel.Clipboard == null) return;
                int version = ++_copyVersion;
                await TopLevel.Clipboard.SetTextAsync(_request.DetailText);

                _copyBtnIcon.Symbol = Symbol.Checkmark;
                _copyBtnIcon.Bind(SymbolIcon.ForegroundProperty, _copyBtnIcon.GetResourceObservable("LpbOkTextBrush"));
                _copyBtnText.Text = Resolve("Batch_Diag_Copied", "已复制");

                await Task.Delay(1400);
                if (_isAlive && _copyVersion == version)
                {
                    _copyBtnIcon.Symbol = Symbol.Copy;
                    _copyBtnIcon.ClearValue(SymbolIcon.ForegroundProperty);
                    _copyBtnText.Text = Resolve("Batch_Diag_Copy.Content", "复制详情");
                }
            }
            catch (Exception ex)
            {
                LogService.Warn($"Copy diagnostic detail failed: {ex.Message}", source: LogSource.UI);
            }
        }

        private void OnRevealClicked(object? sender, RoutedEventArgs e)
        {
            string? path = _request.RelatedPath;
            Dismiss(immediate: false);
            if (!string.IsNullOrWhiteSpace(path))
                RevealPath(path);
        }

        private void HookAnchorEvents(Control anchor)
        {
            _anchorScroll = anchor.FindAncestorOfType<ScrollViewer>();
            if (_anchorScroll != null)
            {
                _scrollHandler = (_, _) => Dismiss(immediate: true);
                _anchorScroll.ScrollChanged += _scrollHandler;
            }

            _anchorDetachedHandler = (_, _) => Dismiss(immediate: true);
            anchor.DetachedFromVisualTree += _anchorDetachedHandler;
        }

        private void UnhookAnchorEvents()
        {
            if (_anchorScroll != null && _scrollHandler != null)
                _anchorScroll.ScrollChanged -= _scrollHandler;
            _anchorScroll = null;
            _scrollHandler = null;

            if (_anchorDetachedHandler != null)
                _request.Anchor.DetachedFromVisualTree -= _anchorDetachedHandler;
            _anchorDetachedHandler = null;
        }

        private void HookTopLevelEvents()
        {
            TopLevel.AddHandler(InputElement.PointerPressedEvent, OnTopLevelPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            TopLevel.AddHandler(InputElement.KeyDownEvent, OnTopLevelKeyDown, RoutingStrategies.Tunnel);
            TopLevel.SizeChanged += OnTopLevelSizeChanged;
        }

        private void UnhookTopLevelEvents()
        {
            TopLevel.RemoveHandler(InputElement.PointerPressedEvent, OnTopLevelPointerPressed);
            TopLevel.RemoveHandler(InputElement.KeyDownEvent, OnTopLevelKeyDown);
            TopLevel.SizeChanged -= OnTopLevelSizeChanged;
        }

        private void OnTopLevelPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (!_isAlive) return;

            if (e.Source is Visual src)
            {
                // Click inside popover card -> keep open
                if (IsDescendantOrSelf(src, _surface))
                    return;

                // Click on current anchor -> let anchor's Click handler perform toggle cleanly
                if (IsDescendantOrSelf(src, _request.Anchor))
                    return;
            }

            Dismiss(immediate: false);
        }

        private void OnTopLevelKeyDown(object? sender, KeyEventArgs e)
        {
            if (!_isAlive) return;
            if (e.Key == Key.Escape)
            {
                Dismiss(immediate: false);
                e.Handled = true;
            }
        }

        private void OnTopLevelSizeChanged(object? sender, SizeChangedEventArgs e)
        {
            if (!_isAlive || _isClosing) return;
            SyncHostCanvasBounds();
            OverlayPlacementResult placement = MeasureAndPlace(_request.Anchor, _request.PreferredPlacement);
            ApplyPlacementImmediate(placement);
        }

        private static bool IsDescendantOrSelf(Visual candidate, Visual ancestor)
        {
            Visual? current = candidate;
            while (current != null)
            {
                if (ReferenceEquals(current, ancestor))
                    return true;
                current = current.GetVisualParent();
            }
            return false;
        }

        private void TearDown()
        {
            if (!_isAlive) return;
            _isAlive = false;
            _isClosing = false;
            _animGeneration++;

            UnhookAnchorEvents();
            UnhookTopLevelEvents();
            _overlayLayer.Children.Remove(_hostCanvas);
            _onDisposed();
        }
    }
}
