using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Common;
using LivePhotoBox.Services;
using SymbolIcon = FluentIcons.Avalonia.Fluent.SymbolIcon;

namespace LivePhotoBox.Controls.Batch;

public readonly record struct BatchTutorialStep(
    Func<Control?> TargetResolver,
    string TitleKey,
    string ContentKey,
    OverlayPlacement Placement,
    double HighlightPadding = 6.0);

/// <summary>
/// In-window Fluent 3 Spotlight Tour Overlay for SplitPage / MergePage.
/// Replaces FATeachingTip popups with a single smoothly morphing spotlight cutout,
/// gliding directional callout card, interactive step dots, and full keyboard navigation.
/// </summary>
public sealed class BatchTutorialCoach
{
    private const double CardMinWidth = 350;
    private const double CardMaxWidth = 420;
    private const double OpenDurationMs = 220.0;
    private const double MorphDurationMs = 270.0;
    private const double CloseDurationMs = 145.0;
    private const double BeakCollapsedScale = 0.82;

    private readonly Control _hostPage;
    private readonly IReadOnlyList<BatchTutorialStep> _steps;
    private readonly string _nextKey;
    private readonly string _closeKey;
    private readonly string _doneKey;

    private TopLevel? _topLevel;
    private OverlayLayer? _overlayLayer;
    private Canvas? _rootCanvas;
    private SpotlightScrimControl? _scrim;
    private FluentCalloutSurface? _surface;
    private TextBlock? _stepBadgeText;
    private TextBlock? _titleText;
    private StackPanel? _paragraphsPanel;
    private ScrollViewer? _bodyScroll;
    private StackPanel? _dotsPanel;
    private Button? _prevButton;
    private TextBlock? _prevButtonText;
    private Button? _nextButton;
    private TextBlock? _nextButtonText;
    private SymbolIcon? _nextButtonIcon;

    private readonly ScaleTransform _cardScale = new(1, 1);
    private readonly TranslateTransform _cardTranslate = new(0, 0);
    private readonly List<Border> _dotPills = new();
    private readonly List<IDisposable> _dotPillBindings = new();

    private int _currentIndex = -1;
    private bool _isOpen;
    private bool _isClosing;
    private int _animGeneration;
    private int _stepRequestGeneration;

    private Rect _currentSpotlight;
    private double _currentCardLeft;
    private double _currentCardTop;
    private double _currentArrowOffset;
    private OverlayPlacement _currentSide = OverlayPlacement.Right;
    private bool _currentShowArrow = true;

    public BatchTutorialCoach(
        Control hostPage,
        IReadOnlyList<BatchTutorialStep> steps,
        string nextKey,
        string closeKey,
        string doneKey)
    {
        _hostPage = hostPage;
        _steps = steps;
        _nextKey = nextKey;
        _closeKey = closeKey;
        _doneKey = doneKey;

        _hostPage.DetachedFromVisualTree += (_, _) => Dismiss(immediate: true);
    }

    public bool IsOpen => _isOpen;

    public void Toggle()
    {
        if (_isOpen && !_isClosing)
            Dismiss();
        else
            ShowStep(0);
    }

    public void Dismiss() => Dismiss(immediate: false);

    public bool HandleEscapeKey()
    {
        if (!_isOpen)
            return false;
        Dismiss();
        return true;
    }

    public void ShowStep(int index)
    {
        if (index < 0 || index >= _steps.Count)
            return;

        // Close any active status inspector popover so overlays never stack
        BatchDiagnosticDialog.DismissActive();

        bool wasOpen = _isOpen && !_isClosing && _rootCanvas != null;
        if (!EnsureOverlayMounted())
            return;

        _isClosing = false;
        _currentIndex = index;
        int requestGen = ++_stepRequestGeneration;

        BatchTutorialStep step = _steps[index];
        Control? target = step.TargetResolver();
        target?.BringIntoView();

        ApplyStepContent(index, step);

        // Wait one layout pass after BringIntoView so scroll offsets & target bounds are exact
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isOpen || _isClosing || _stepRequestGeneration != requestGen || _overlayLayer == null)
                return;

            ComputeTargetGeometry(step, out Rect targetSpot, out OverlayPlacementResult cardPlace);

            if (!wasOpen)
            {
                _currentSpotlight = targetSpot;
                _currentCardLeft = cardPlace.Left;
                _currentCardTop = cardPlace.Top;
                _currentSide = cardPlace.ResolvedSide;
                _currentArrowOffset = cardPlace.ArrowCenterOffset;
                _currentShowArrow = cardPlace.ShowArrow;

                Canvas.SetLeft(_surface!, _currentCardLeft);
                Canvas.SetTop(_surface!, _currentCardTop);
                _surface!.UpdateArrow(_currentSide, _currentArrowOffset, _currentShowArrow);
                StartOpenAnimation(targetSpot);
            }
            else
            {
                StartMorphAnimation(targetSpot, cardPlace);
            }
        }, DispatcherPriority.Loaded);
    }

    private void Dismiss(bool immediate)
    {
        if (!_isOpen)
            return;

        _stepRequestGeneration++;

        if (immediate || _topLevel == null || _rootCanvas == null || !LpbSystemMotion.IsAnimationEnabled)
        {
            TearDownOverlay();
            return;
        }

        if (_isClosing)
            return;

        _isClosing = true;
        int gen = ++_animGeneration;
        if (_surface != null)
            _surface.RenderTransformOrigin = _surface.GetBeakTipOrigin();
        double startRootOpacity = _rootCanvas.Opacity;
        double startScale = _cardScale.ScaleX;
        var sw = Stopwatch.StartNew();

        void Step(TimeSpan _)
        {
            if (!_isOpen || !_isClosing || _animGeneration != gen || _rootCanvas == null)
                return;

            double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / CloseDurationMs, 0.0, 1.0);
            double eased = t * t;
            _rootCanvas.Opacity = startRootOpacity * (1.0 - eased);
            double scale = startScale + (BeakCollapsedScale - startScale) * eased;
            _cardScale.ScaleX = scale;
            _cardScale.ScaleY = scale;

            if (t < 1.0)
                _topLevel?.RequestAnimationFrame(Step);
            else
                TearDownOverlay();
        }

        _topLevel.RequestAnimationFrame(Step);
    }

    private bool EnsureOverlayMounted()
    {
        if (_isOpen && _rootCanvas != null && _overlayLayer != null)
            return true;

        TopLevel? topLevel = TopLevel.GetTopLevel(_hostPage);
        OverlayLayer? overlayLayer = topLevel != null ? OverlayLayer.GetOverlayLayer(topLevel) : null;
        if (topLevel == null || overlayLayer == null)
            return false;

        _topLevel = topLevel;
        _overlayLayer = overlayLayer;
        BuildOverlayVisualTree();

        _overlayLayer.Children.Add(_rootCanvas!);
        SyncScrimBounds();

        _topLevel.AddHandler(InputElement.KeyDownEvent, OnTopLevelKeyDown, RoutingStrategies.Tunnel);
        _topLevel.SizeChanged += OnTopLevelSizeChanged;
        _isOpen = true;
        return true;
    }

    private void BuildOverlayVisualTree()
    {
        _scrim = new SpotlightScrimControl();

        // ── Header ──
        _stepBadgeText = new TextBlock
        {
            Classes = { "lpb-caption" },
            VerticalAlignment = VerticalAlignment.Center
        };
        _stepBadgeText.Bind(TextBlock.ForegroundProperty, _stepBadgeText.GetResourceObservable("LpbAccentBrush"));

        var stepBadge = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _stepBadgeText
        };
        stepBadge.Bind(Border.BackgroundProperty, stepBadge.GetResourceObservable("LpbAccentSoftBrush"));

        var closeBtn = new Button
        {
            Classes = { "lpb-btn-ghost", "lpb-icon", "lpb-compact" },
            Content = new SymbolIcon { Symbol = Symbol.Dismiss, FontSize = 12 }
        };
        closeBtn.Click += (_, _) => Dismiss();
        ToolTip.SetTip(closeBtn, Resolve(_closeKey, "关闭"));

        var topBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8
        };
        topBar.Children.Add(stepBadge);
        Grid.SetColumn(closeBtn, 1);
        topBar.Children.Add(closeBtn);

        _titleText = new TextBlock
        {
            Classes = { "lpb-body" },
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };
        _titleText.Bind(TextBlock.ForegroundProperty, _titleText.GetResourceObservable("LpbTextBrush"));

        var headerPanel = new StackPanel
        {
            Margin = new Thickness(16, 13, 12, 10),
            Children = { topBar, _titleText }
        };

        // ── Body ──
        _paragraphsPanel = new StackPanel
        {
            Spacing = 7,
            Margin = new Thickness(16, 2, 16, 14)
        };
        _bodyScroll = new ScrollViewer
        {
            MaxHeight = 260,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _paragraphsPanel
        };

        // ── Footer (Step Dots + Prev / Next) ──
        _dotsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center
        };
        _dotPills.Clear();
        for (int i = 0; i < _steps.Count; i++)
        {
            int stepIdx = i;
            var pill = new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                VerticalAlignment = VerticalAlignment.Center
            };
            _dotPills.Add(pill);

            var dotBtn = new Button
            {
                Classes = { "lpb-cell-btn" },
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(2, 6),
                MinWidth = 0,
                MinHeight = 0,
                Content = pill
            };
            dotBtn.Click += (_, _) =>
            {
                if (_currentIndex != stepIdx)
                    ShowStep(stepIdx);
            };
            _dotsPanel.Children.Add(dotBtn);
        }

        _prevButtonText = new TextBlock
        {
            Text = Resolve("Batch_Tutorial_Prev", "上一步"),
            Classes = { "lpb-body-compact" },
            VerticalAlignment = VerticalAlignment.Center
        };
        _prevButton = new Button
        {
            Classes = { "lpb-btn" },
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    new SymbolIcon { Symbol = Symbol.ArrowLeft, FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    _prevButtonText
                }
            }
        };
        _prevButton.Click += (_, _) => GoPrevious();

        _nextButtonText = new TextBlock
        {
            Text = Resolve(_nextKey, "下一步"),
            Classes = { "lpb-body-compact" },
            VerticalAlignment = VerticalAlignment.Center
        };
        _nextButtonIcon = new SymbolIcon
        {
            Symbol = Symbol.ArrowRight,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        _nextButton = new Button
        {
            Classes = { "lpb-btn-accent" },
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children = { _nextButtonText, _nextButtonIcon }
            }
        };
        _nextButton.Click += (_, _) => GoNextOrFinish();

        var navButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _prevButton, _nextButton }
        };

        var footerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12
        };
        footerGrid.Children.Add(_dotsPanel);
        Grid.SetColumn(navButtons, 1);
        footerGrid.Children.Add(navButtons);

        var footerContainer = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(14, 10, 14, 10),
            Child = footerGrid
        };
        footerContainer.Bind(Border.BackgroundProperty, footerContainer.GetResourceObservable("LpbPopoverFooterBgBrush"));
        footerContainer.Bind(Border.BorderBrushProperty, footerContainer.GetResourceObservable("LpbDividerBrush"));

        var cardGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            MinWidth = CardMinWidth,
            MaxWidth = CardMaxWidth
        };
        cardGrid.Children.Add(headerPanel);
        Grid.SetRow(_bodyScroll, 1);
        cardGrid.Children.Add(_bodyScroll);
        Grid.SetRow(footerContainer, 2);
        cardGrid.Children.Add(footerContainer);

        _surface = new FluentCalloutSurface(cardGrid, cornerRadius: 12, useFooterFillOnBottom: true)
        {
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = new TransformGroup
            {
                Children = { _cardScale, _cardTranslate }
            }
        };

        _rootCanvas = new Canvas
        {
            Background = null,
            ClipToBounds = false,
            Opacity = 0,
            Children = { _scrim, _surface }
        };
        Canvas.SetLeft(_scrim, 0);
        Canvas.SetTop(_scrim, 0);
    }

    private void ApplyStepContent(int index, BatchTutorialStep step)
    {
        bool isLast = index == _steps.Count - 1;

        _stepBadgeText!.Text = ResourceService.Format("Batch_Tutorial_StepProgress", index + 1, _steps.Count);
        _titleText!.Text = Resolve(step.TitleKey, step.TitleKey);
        RenderFormattedBody(Resolve(step.ContentKey, string.Empty));
        _bodyScroll!.Offset = new Vector(0, 0);

        _prevButton!.IsVisible = index > 0;
        _prevButtonText!.Text = Resolve("Batch_Tutorial_Prev", "上一步");

        _nextButtonText!.Text = Resolve(isLast ? _doneKey : _nextKey, isLast ? "完成" : "下一步");
        _nextButtonIcon!.Symbol = isLast ? Symbol.Checkmark : Symbol.ArrowRight;

        // Update step indicator pills (dispose previous resource bindings first)
        foreach (var sub in _dotPillBindings)
            sub.Dispose();
        _dotPillBindings.Clear();
        for (int i = 0; i < _dotPills.Count; i++)
        {
            Border pill = _dotPills[i];
            bool active = i == index;
            pill.Width = active ? 20 : 6;
            _dotPillBindings.Add(pill.Bind(
                Border.BackgroundProperty,
                pill.GetResourceObservable(active ? "LpbAccentBrush" : "LpbControlBorderBrush")));
        }
    }

    private void ComputeTargetGeometry(
        BatchTutorialStep step,
        out Rect spotlightRect,
        out OverlayPlacementResult cardPlacement)
    {
        Size viewport = GetViewportSize();
        SyncScrimBounds();

        _surface!.Measure(new Size(CardMaxWidth, Math.Max(220, viewport.Height - 48)));
        Size cardSize = _surface.DesiredSize;
        if (cardSize.Width < CardMinWidth)
            cardSize = new Size(CardMinWidth, cardSize.Height);

        Control? target = step.TargetResolver();
        if (target != null && OverlayPositioner.TryGetBoundsInOverlay(target, _overlayLayer!, out Rect rawBounds))
        {
            double pad = step.HighlightPadding;
            double x = Math.Max(6, rawBounds.X - pad);
            double y = Math.Max(6, rawBounds.Y - pad);
            double right = Math.Min(viewport.Width - 6, rawBounds.Right + pad);
            double bottom = Math.Min(viewport.Height - 6, rawBounds.Bottom + pad);
            spotlightRect = new Rect(x, y, Math.Max(16, right - x), Math.Max(16, bottom - y));

            cardPlacement = OverlayPositioner.ComputePlacement(
                spotlightRect,
                cardSize,
                viewport,
                step.Placement,
                gap: 14,
                margin: 16);
        }
        else
        {
            // Fallback centered presentation if a target is collapsed/unavailable
            spotlightRect = new Rect(viewport.Width / 2.0, viewport.Height / 2.0, 0, 0);
            double cx = Math.Max(16, (viewport.Width - cardSize.Width) / 2.0);
            double cy = Math.Max(16, (viewport.Height - cardSize.Height) / 2.0);
            cardPlacement = new OverlayPlacementResult(cx, cy, OverlayPlacement.Bottom, cardSize.Width / 2.0, ShowArrow: false);
        }
    }

    private void StartOpenAnimation(Rect targetSpot)
    {
        int gen = ++_animGeneration;
        if (!LpbSystemMotion.IsAnimationEnabled)
        {
            _rootCanvas!.Opacity = 1;
            _cardScale.ScaleX = 1;
            _cardScale.ScaleY = 1;
            _cardTranslate.X = 0;
            _cardTranslate.Y = 0;
            _currentSpotlight = targetSpot;
            _scrim!.SetHighlightRect(targetSpot);
            return;
        }

        Rect startSpot = targetSpot.Width > 0 && targetSpot.Height > 0
            ? targetSpot.Inflate(16)
            : targetSpot;

        _surface!.RenderTransformOrigin = _surface.GetBeakTipOrigin();
        _rootCanvas!.Opacity = 0;
        _cardScale.ScaleX = BeakCollapsedScale;
        _cardScale.ScaleY = BeakCollapsedScale;
        _cardTranslate.X = 0;
        _cardTranslate.Y = 0;
        _scrim!.SetHighlightRect(startSpot);

        var sw = Stopwatch.StartNew();

        void Step(TimeSpan _)
        {
            if (!_isOpen || _isClosing || _animGeneration != gen || _rootCanvas == null || _scrim == null)
                return;

            double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / OpenDurationMs, 0.0, 1.0);
            double eased = 1.0 - Math.Pow(1.0 - t, 3.0);

            _rootCanvas.Opacity = Math.Min(1.0, t * 1.45);
            double scale = BeakCollapsedScale + (1.0 - BeakCollapsedScale) * eased;
            _cardScale.ScaleX = scale;
            _cardScale.ScaleY = scale;

            _currentSpotlight = LerpRect(startSpot, targetSpot, eased);
            _scrim.SetHighlightRect(_currentSpotlight);

            if (t < 1.0)
                _topLevel?.RequestAnimationFrame(Step);
            else
            {
                _rootCanvas.Opacity = 1;
                _cardScale.ScaleX = 1;
                _cardScale.ScaleY = 1;
                _currentSpotlight = targetSpot;
                _scrim.SetHighlightRect(targetSpot);
            }
        }

        _topLevel?.RequestAnimationFrame(Step);
    }

    private void StartMorphAnimation(Rect targetSpot, OverlayPlacementResult targetCard)
    {
        int gen = ++_animGeneration;

        if (!LpbSystemMotion.IsAnimationEnabled)
        {
            _currentSpotlight = targetSpot;
            _currentCardLeft = targetCard.Left;
            _currentCardTop = targetCard.Top;
            _currentArrowOffset = targetCard.ArrowCenterOffset;
            _currentSide = targetCard.ResolvedSide;
            _currentShowArrow = targetCard.ShowArrow;
            _cardScale.ScaleX = 1;
            _cardScale.ScaleY = 1;
            _cardTranslate.X = 0;
            _cardTranslate.Y = 0;
            _scrim!.SetHighlightRect(targetSpot);
            Canvas.SetLeft(_surface!, _currentCardLeft);
            Canvas.SetTop(_surface!, _currentCardTop);
            _surface!.UpdateArrow(_currentSide, _currentArrowOffset, _currentShowArrow);
            _paragraphsPanel!.Opacity = 1;
            _titleText!.Opacity = 1;
            return;
        }

        Rect fromSpot = _currentSpotlight;
        double fromLeft = _currentCardLeft;
        double fromTop = _currentCardTop;
        double fromArrow = _currentArrowOffset;
        bool sameSide = _currentSide == targetCard.ResolvedSide;

        _currentSide = targetCard.ResolvedSide;
        _currentShowArrow = targetCard.ShowArrow;
        _cardScale.ScaleX = 1;
        _cardScale.ScaleY = 1;
        _cardTranslate.X = 0;
        _cardTranslate.Y = 0;

        _paragraphsPanel!.Opacity = 0.15;
        _titleText!.Opacity = 0.25;

        var sw = Stopwatch.StartNew();

        void Step(TimeSpan _)
        {
            if (!_isOpen || _isClosing || _animGeneration != gen || _surface == null || _scrim == null)
                return;

            double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / MorphDurationMs, 0.0, 1.0);
            double eased = 1.0 - Math.Pow(1.0 - t, 4.0); // crisp quartic ease-out

            _currentSpotlight = LerpRect(fromSpot, targetSpot, eased);
            _scrim.SetHighlightRect(_currentSpotlight);

            _currentCardLeft = fromLeft + (targetCard.Left - fromLeft) * eased;
            _currentCardTop = fromTop + (targetCard.Top - fromTop) * eased;
            _currentArrowOffset = sameSide
                ? fromArrow + (targetCard.ArrowCenterOffset - fromArrow) * eased
                : targetCard.ArrowCenterOffset;

            Canvas.SetLeft(_surface, _currentCardLeft);
            Canvas.SetTop(_surface, _currentCardTop);
            _surface.UpdateArrow(_currentSide, _currentArrowOffset, _currentShowArrow);

            double textAlpha = Math.Min(1.0, t * 1.45);
            _paragraphsPanel.Opacity = 0.15 + 0.85 * textAlpha;
            _titleText.Opacity = 0.25 + 0.75 * textAlpha;

            if (t < 1.0)
                _topLevel?.RequestAnimationFrame(Step);
            else
            {
                _currentSpotlight = targetSpot;
                _currentCardLeft = targetCard.Left;
                _currentCardTop = targetCard.Top;
                _currentArrowOffset = targetCard.ArrowCenterOffset;
                _scrim.SetHighlightRect(targetSpot);
                Canvas.SetLeft(_surface, _currentCardLeft);
                Canvas.SetTop(_surface, _currentCardTop);
                _surface.UpdateArrow(_currentSide, _currentArrowOffset, _currentShowArrow);
                _paragraphsPanel.Opacity = 1;
                _titleText.Opacity = 1;
            }
        }

        _topLevel?.RequestAnimationFrame(Step);
    }

    private void GoPrevious()
    {
        if (_currentIndex > 0)
            ShowStep(_currentIndex - 1);
    }

    private void GoNextOrFinish()
    {
        if (_currentIndex + 1 < _steps.Count)
            ShowStep(_currentIndex + 1);
        else
            Dismiss();
    }

    private void OnTopLevelKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_isOpen || _isClosing)
            return;

        if (e.KeyModifiers != KeyModifiers.None)
            return;

        switch (e.Key)
        {
            case Key.Escape:
            case Key.F1:
                Dismiss();
                e.Handled = true;
                break;
            case Key.Right:
                GoNextOrFinish();
                e.Handled = true;
                break;
            case Key.Enter:
                // Let focused buttons (e.g. Prev / Close / Step dot) handle Enter naturally
                if (e.Source is not Button)
                {
                    GoNextOrFinish();
                    e.Handled = true;
                }
                break;
            case Key.Left:
                if (_currentIndex > 0)
                    GoPrevious();
                e.Handled = true;
                break;
        }
    }

    private void OnTopLevelSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!_isOpen || _isClosing || _currentIndex < 0 || _currentIndex >= _steps.Count)
            return;

        _animGeneration++;
        ComputeTargetGeometry(_steps[_currentIndex], out Rect spot, out OverlayPlacementResult cardPlace);
        _currentSpotlight = spot;
        _currentCardLeft = cardPlace.Left;
        _currentCardTop = cardPlace.Top;
        _currentSide = cardPlace.ResolvedSide;
        _currentArrowOffset = cardPlace.ArrowCenterOffset;
        _currentShowArrow = cardPlace.ShowArrow;

        _scrim?.SetHighlightRect(_currentSpotlight);
        if (_surface != null)
        {
            Canvas.SetLeft(_surface, _currentCardLeft);
            Canvas.SetTop(_surface, _currentCardTop);
            _surface.UpdateArrow(_currentSide, _currentArrowOffset, _currentShowArrow);
        }
    }

    private void SyncScrimBounds()
    {
        Size viewport = GetViewportSize();
        if (_rootCanvas != null)
        {
            Canvas.SetLeft(_rootCanvas, 0);
            Canvas.SetTop(_rootCanvas, 0);
            _rootCanvas.Width = viewport.Width;
            _rootCanvas.Height = viewport.Height;
        }
        if (_scrim != null)
        {
            _scrim.Width = viewport.Width;
            _scrim.Height = viewport.Height;
        }
    }

    private Size GetViewportSize()
    {
        if (_overlayLayer != null && _overlayLayer.Bounds.Width > 1 && _overlayLayer.Bounds.Height > 1)
            return _overlayLayer.Bounds.Size;
        if (_topLevel != null && _topLevel.ClientSize.Width > 1 && _topLevel.ClientSize.Height > 1)
            return _topLevel.ClientSize;
        return new Size(1024, 700);
    }

    private void TearDownOverlay()
    {
        _animGeneration++;
        _stepRequestGeneration++;
        _isOpen = false;
        _isClosing = false;
        _currentIndex = -1;

        if (_topLevel != null)
        {
            _topLevel.RemoveHandler(InputElement.KeyDownEvent, OnTopLevelKeyDown);
            _topLevel.SizeChanged -= OnTopLevelSizeChanged;
        }

        if (_overlayLayer != null && _rootCanvas != null)
            _overlayLayer.Children.Remove(_rootCanvas);

        _rootCanvas = null;
        _scrim = null;
        _surface = null;
        _overlayLayer = null;
        _topLevel = null;
        foreach (var sub in _dotPillBindings)
            sub.Dispose();
        _dotPillBindings.Clear();
        _dotPills.Clear();
    }

    private void RenderFormattedBody(string text)
    {
        _paragraphsPanel!.Children.Clear();
        foreach (string raw in text.Split('\n'))
        {
            string para = raw.Trim();
            if (para.Length == 0)
                continue;

            var tb = new SelectableTextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Classes = { "lpb-body-compact" }
            };
            tb.Bind(TextBlock.ForegroundProperty, tb.GetResourceObservable("LpbText2Brush"));
            AppendSemiBoldRuns(tb, para);
            _paragraphsPanel.Children.Add(tb);
        }
    }

    private static void AppendSemiBoldRuns(SelectableTextBlock tb, string para)
    {
        int idx = 0;
        while (idx < para.Length)
        {
            int start = para.IndexOf("**", idx, StringComparison.Ordinal);
            if (start < 0)
            {
                tb.Inlines?.Add(new Run { Text = para[idx..] });
                return;
            }

            if (start > idx)
                tb.Inlines?.Add(new Run { Text = para[idx..start] });

            int end = para.IndexOf("**", start + 2, StringComparison.Ordinal);
            if (end < 0)
            {
                tb.Inlines?.Add(new Run { Text = para[start..] });
                return;
            }

            var boldRun = new Run
            {
                Text = para[(start + 2)..end],
                FontWeight = FontWeight.SemiBold
            };
            boldRun.Bind(TextElement.ForegroundProperty, tb.GetResourceObservable("LpbTextBrush"));
            tb.Inlines?.Add(boldRun);
            idx = end + 2;
        }
    }

    private static Rect LerpRect(Rect a, Rect b, double t) => new(
        a.X + (b.X - a.X) * t,
        a.Y + (b.Y - a.Y) * t,
        Math.Max(0, a.Width + (b.Width - a.Width) * t),
        Math.Max(0, a.Height + (b.Height - a.Height) * t));

    private static string Resolve(string key, string fallback)
    {
        string val = ResourceService.GetString(key);
        return string.IsNullOrWhiteSpace(val) || val == key ? fallback : val;
    }

    /// <summary>
    /// Full-viewport dimmed scrim with a smooth rounded cutout and accent highlight ring around the active target.
    /// </summary>
    private sealed class SpotlightScrimControl : Control
    {
        private Rect _highlightRect;
        private IBrush? _scrimBrush;
        private IBrush? _accentBrush;
        private IBrush? _glowBrush;

        public SpotlightScrimControl()
        {
            IsHitTestVisible = true;
            ActualThemeVariantChanged += (_, _) =>
            {
                RefreshBrushes();
                InvalidateVisual();
            };
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            LpbSystemAccent.AccentChanged += OnSystemAccentChanged;
            RefreshBrushes();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            LpbSystemAccent.AccentChanged -= OnSystemAccentChanged;
            base.OnDetachedFromVisualTree(e);
        }

        private void OnSystemAccentChanged(object? sender, EventArgs e)
        {
            RefreshBrushes();
            InvalidateVisual();
        }

        public void SetHighlightRect(Rect rect)
        {
            _highlightRect = rect;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            if (Bounds.Width <= 0 || Bounds.Height <= 0)
                return;

            if (_scrimBrush == null)
                RefreshBrushes();

            IBrush scrim = _scrimBrush ?? new SolidColorBrush(Color.FromArgb(110, 15, 23, 42));
            var fullRect = new Rect(0, 0, Bounds.Width, Bounds.Height);

            if (_highlightRect.Width > 2 && _highlightRect.Height > 2)
            {
                var outerGeo = new RectangleGeometry(fullRect);
                var holeGeo = new RectangleGeometry(_highlightRect, 10, 10);
                var combined = new CombinedGeometry(GeometryCombineMode.Exclude, outerGeo, holeGeo);
                context.DrawGeometry(scrim, null, combined);

                if (_glowBrush != null)
                {
                    var glowPen = new Pen(_glowBrush, 6, lineJoin: PenLineJoin.Round);
                    context.DrawRectangle(null, glowPen, new RoundedRect(_highlightRect.Inflate(1), 11));
                }

                IBrush accent = _accentBrush ?? LpbSystemAccent.ResolveAccentBrush(this);
                var ringPen = new Pen(accent, 2, lineJoin: PenLineJoin.Round);
                context.DrawRectangle(null, ringPen, new RoundedRect(_highlightRect, 10));
            }
            else
            {
                context.DrawRectangle(scrim, null, fullRect);
            }
        }

        private void RefreshBrushes()
        {
            _scrimBrush = TryResolveBrush("LpbTourScrimBrush");
            _accentBrush = TryResolveBrush("LpbAccentBrush") ?? TryResolveBrush("AccentFillColorDefaultBrush");
            _glowBrush = TryResolveBrush("LpbTourGlowBrush");
        }

        private IBrush? TryResolveBrush(string key) =>
            this.TryFindResource(key, ActualThemeVariant, out object? res) && res is IBrush b ? b : null;
    }
}
