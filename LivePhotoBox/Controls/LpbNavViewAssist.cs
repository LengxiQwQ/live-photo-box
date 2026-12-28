using System;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;

namespace LivePhotoBox.Controls;

/// <summary>
/// Enhances FluentAvalonia's FANavigationView with GPU compositor animations:
/// 1) Fast, interruptible WinUI 3-style sliding + stretching selection indicator (180ms fast-out-slow-in).
/// 2) WinUI 3-style clockwise gear spin animation (460ms fast-out-slow-in) on the Settings icon.
/// </summary>
public static class LpbNavViewAssist
{
    private static readonly TimeSpan IndicatorMoveDuration = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan SettingsSpinDuration = TimeSpan.FromMilliseconds(460);
    // WinUI 3 Fluent fast-out, slow-in decelerate curve: snappy burst at start, silky settle at end.
    private static readonly Easing FluentDecelerateEasing = new SplineEasing(0.1, 0.9, 0.2, 1.0);
    private static readonly Easing SettingsSpinEasing = new SplineEasing(0.08, 0.92, 0.2, 1.0);

    public static readonly AttachedProperty<bool> EnableEnhancementsProperty =
        AvaloniaProperty.RegisterAttached<FANavigationView, bool>("EnableEnhancements", typeof(LpbNavViewAssist));

    private static readonly ConditionalWeakTable<FANavigationView, NavViewState> States = new();

    static LpbNavViewAssist()
    {
        EnableEnhancementsProperty.Changed.AddClassHandler<FANavigationView>(OnEnableEnhancementsChanged);
    }

    public static bool GetEnableEnhancements(FANavigationView nav) => nav.GetValue(EnableEnhancementsProperty);
    public static void SetEnableEnhancements(FANavigationView nav, bool value) => nav.SetValue(EnableEnhancementsProperty, value);

    private static void OnEnableEnhancementsChanged(FANavigationView nav, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.GetNewValue<bool>())
        {
            var state = States.GetOrCreateValue(nav);
            state.Attach(nav);
        }
        else if (States.TryGetValue(nav, out var state))
        {
            state.Detach();
            States.Remove(nav);
        }
    }

    private sealed class NavViewState
    {
        private FANavigationView? _nav;
        private Grid? _paneContentGrid;
        private ScrollViewer? _paneScrollViewer;
        private Canvas? _overlayCanvas;
        private Border? _indicatorPill;
        private IDisposable? _indicatorBgBinding;
        private Control? _lastSelectedContainer;
        private Control? _settingsItemWired;
        private double _currentX;
        private double _currentY;
        private long _indicatorAnimEndTickMs;
        private float _spinTargetRadians;
        private long _lastSpinTickMs;
        private bool _pointerInitiatedSettingsSpin;
        private bool _hasPositionedOnce;

        public void Attach(FANavigationView nav)
        {
            if (_nav == nav) return;
            Detach();

            _nav = nav;
            nav.TemplateApplied += OnTemplateApplied;
            nav.AttachedToVisualTree += OnAttached;
            nav.DetachedFromVisualTree += OnDetached;
            nav.SelectionChanged += OnSelectionChanged;
            nav.SizeChanged += OnNavSizeChanged;
            nav.PaneOpened += OnNavPaneStateChanged;
            nav.PaneClosed += OnNavPaneStateChanged;
            nav.DisplayModeChanged += OnNavDisplayModeChanged;

            TryInitializeOverlay();
            TryWireSettingsItem();
        }

        public void Detach()
        {
            if (_nav == null) return;

            _nav.TemplateApplied -= OnTemplateApplied;
            _nav.AttachedToVisualTree -= OnAttached;
            _nav.DetachedFromVisualTree -= OnDetached;
            _nav.SelectionChanged -= OnSelectionChanged;
            _nav.SizeChanged -= OnNavSizeChanged;
            _nav.PaneOpened -= OnNavPaneStateChanged;
            _nav.PaneClosed -= OnNavPaneStateChanged;
            _nav.DisplayModeChanged -= OnNavDisplayModeChanged;

            if (_settingsItemWired != null)
            {
                _settingsItemWired.RemoveHandler(InputElement.PointerPressedEvent, OnSettingsPointerPressed);
                _settingsItemWired.RemoveHandler(InputElement.PointerReleasedEvent, OnSettingsPointerEnded);
                _settingsItemWired.RemoveHandler(InputElement.PointerCaptureLostEvent, OnSettingsPointerCaptureLost);
                _settingsItemWired = null;
            }

            if (_paneScrollViewer != null)
            {
                _paneScrollViewer.ScrollChanged -= OnPaneScrollChanged;
                _paneScrollViewer = null;
            }

            _indicatorBgBinding?.Dispose();
            _indicatorBgBinding = null;

            if (_paneContentGrid != null)
            {
                _paneContentGrid.SizeChanged -= OnNavSizeChanged;
                if (_overlayCanvas != null)
                    _paneContentGrid.Children.Remove(_overlayCanvas);
            }

            _paneContentGrid = null;
            _overlayCanvas = null;
            _indicatorPill = null;
            _lastSelectedContainer = null;
            _pointerInitiatedSettingsSpin = false;
            _hasPositionedOnce = false;
            _indicatorAnimEndTickMs = 0;
            _nav = null;
        }

        private void OnTemplateApplied(object? sender, Avalonia.Controls.Primitives.TemplateAppliedEventArgs e)
        {
            TryInitializeOverlay(e.NameScope.Find<Grid>("PaneContentGrid"));
            TryWireSettingsItem();
            Dispatcher.UIThread.Post(() => SyncIndicator(animate: false), DispatcherPriority.Loaded);
        }

        private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            TryInitializeOverlay();
            TryWireSettingsItem();
            Dispatcher.UIThread.Post(() => SyncIndicator(animate: false), DispatcherPriority.Loaded);
        }

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            if (_paneScrollViewer != null)
            {
                _paneScrollViewer.ScrollChanged -= OnPaneScrollChanged;
                _paneScrollViewer = null;
            }
            _indicatorBgBinding?.Dispose();
            _indicatorBgBinding = null;
        }

        private void OnPaneScrollChanged(object? sender, ScrollChangedEventArgs e) => ScheduleSilentSync();

        private void OnSelectionChanged(object? sender, FANavigationViewSelectionChangedEventArgs e)
        {
            TryInitializeOverlay();
            TryWireSettingsItem();

            bool suppressDuplicateSpin = _pointerInitiatedSettingsSpin;
            _pointerInitiatedSettingsSpin = false;

            if (e.IsSettingsSelected && !suppressDuplicateSpin)
                TriggerSettingsGearSpin();

            // Defer by one render tick so newly visible/selected item bounds are finalized.
            Dispatcher.UIThread.Post(() => SyncIndicator(animate: _hasPositionedOnce), DispatcherPriority.Render);
        }

        private void OnNavSizeChanged(object? sender, SizeChangedEventArgs e) => ScheduleSilentSync();

        private void OnNavPaneStateChanged(FANavigationView sender, EventArgs args) => ScheduleSilentSync();

        private void OnNavDisplayModeChanged(object? sender, FANavigationViewDisplayModeChangedEventArgs args) => ScheduleSilentSync();

        private void ScheduleSilentSync()
        {
            if (_indicatorPill == null || _paneContentGrid == null)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (_indicatorPill == null || _paneContentGrid == null)
                    return;

                // Never hijack an active selection change: only reposition silently when the
                // same item moves due to window resize or pane expand/collapse.
                if (!_hasPositionedOnce)
                {
                    SyncIndicator(animate: false);
                    return;
                }

                var currentSelected = ResolveSelectedContainer();
                if (!ReferenceEquals(currentSelected, _lastSelectedContainer))
                    return;

                long remainingMs = _indicatorAnimEndTickMs - Environment.TickCount64;
                if (remainingMs > 0)
                {
                    DispatcherTimer.RunOnce(() =>
                    {
                        if (_indicatorPill != null && ReferenceEquals(ResolveSelectedContainer(), _lastSelectedContainer))
                            SyncIndicator(animate: false);
                    }, TimeSpan.FromMilliseconds(Math.Min(remainingMs + 16, 250)));
                    return;
                }

                SyncIndicator(animate: false);
            }, DispatcherPriority.Render);
        }

        private void TryInitializeOverlay(Grid? templatePaneGrid = null)
        {
            if (_nav == null)
                return;

            if (_overlayCanvas != null)
            {
                if (_indicatorPill != null && _indicatorBgBinding == null)
                    _indicatorBgBinding = _indicatorPill.Bind(Border.BackgroundProperty, _indicatorPill.GetResourceObservable("LpbAccentBrush"));
                if (_paneContentGrid != null && _paneScrollViewer == null)
                {
                    _paneScrollViewer = _paneContentGrid.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                    if (_paneScrollViewer != null)
                        _paneScrollViewer.ScrollChanged += OnPaneScrollChanged;
                }
                return;
            }

            var paneGrid = templatePaneGrid ?? _nav.GetVisualDescendants()
                .OfType<Grid>()
                .FirstOrDefault(g => g.Name == "PaneContentGrid");
            if (paneGrid == null)
                return;

            _paneContentGrid = paneGrid;
            _paneContentGrid.SizeChanged += OnNavSizeChanged;
            _paneScrollViewer = paneGrid.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            if (_paneScrollViewer != null)
                _paneScrollViewer.ScrollChanged += OnPaneScrollChanged;

            _indicatorPill = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                IsHitTestVisible = false,
                Opacity = 0
            };
            _indicatorBgBinding?.Dispose();
            _indicatorBgBinding = _indicatorPill.Bind(Border.BackgroundProperty, _indicatorPill.GetResourceObservable("LpbAccentBrush"));

            _overlayCanvas = new Canvas
            {
                IsHitTestVisible = false,
                ZIndex = 50,
                ClipToBounds = true
            };
            Grid.SetRowSpan(_overlayCanvas, 10);
            Grid.SetColumnSpan(_overlayCanvas, 10);
            _overlayCanvas.Children.Add(_indicatorPill);

            _paneContentGrid.Children.Add(_overlayCanvas);
        }

        private void TryWireSettingsItem()
        {
            if (_nav?.SettingsItem is not Control settingsItem || ReferenceEquals(_settingsItemWired, settingsItem))
                return;

            if (_settingsItemWired != null)
            {
                _settingsItemWired.RemoveHandler(InputElement.PointerPressedEvent, OnSettingsPointerPressed);
                _settingsItemWired.RemoveHandler(InputElement.PointerReleasedEvent, OnSettingsPointerEnded);
                _settingsItemWired.RemoveHandler(InputElement.PointerCaptureLostEvent, OnSettingsPointerCaptureLost);
            }

            _settingsItemWired = settingsItem;
            settingsItem.AddHandler(InputElement.PointerPressedEvent, OnSettingsPointerPressed, RoutingStrategies.Tunnel);
            settingsItem.AddHandler(InputElement.PointerReleasedEvent, OnSettingsPointerEnded, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
            settingsItem.AddHandler(InputElement.PointerCaptureLostEvent, OnSettingsPointerCaptureLost, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        }

        private void OnSettingsPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
            {
                bool alreadySelected = ReferenceEquals(_nav?.SelectedItem, _nav?.SettingsItem);
                TriggerSettingsGearSpin();
                if (!alreadySelected)
                    _pointerInitiatedSettingsSpin = true;
            }
        }

        private void OnSettingsPointerEnded(object? sender, PointerReleasedEventArgs e)
        {
            if (_pointerInitiatedSettingsSpin)
                Dispatcher.UIThread.Post(() => _pointerInitiatedSettingsSpin = false, DispatcherPriority.Background);
        }

        private void OnSettingsPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            if (_pointerInitiatedSettingsSpin)
                Dispatcher.UIThread.Post(() => _pointerInitiatedSettingsSpin = false, DispatcherPriority.Background);
        }

        private Control? ResolveSelectedContainer()
        {
            if (_nav == null) return null;
            if (_nav.SelectedItem is Control selectedCtrl)
                return selectedCtrl;
            return null;
        }

        private bool TryGetTargetRect(Control selectedContainer, out double x, out double y, out double width, out double height)
        {
            x = 0;
            y = 0;
            width = 3;
            height = 16;

            if (_paneContentGrid == null || !selectedContainer.IsEffectivelyVisible)
                return false;

            if (selectedContainer.Bounds.Height > 0)
            {
                Point? pos = selectedContainer.TranslatePoint(
                    new Point(4, (selectedContainer.Bounds.Height - 16) / 2.0),
                    _paneContentGrid);
                if (pos is { } p)
                {
                    x = p.X;
                    y = p.Y;
                    return true;
                }
            }

            return false;
        }

        private void SyncIndicator(bool animate)
        {
            if (_nav == null || _indicatorPill == null)
                return;

            var selected = ResolveSelectedContainer();
            if (selected == null || !TryGetTargetRect(selected, out double targetX, out double targetY, out double targetW, out double targetH))
            {
                _indicatorPill.Opacity = 0;
                return;
            }

            bool selectionChanged = !ReferenceEquals(_lastSelectedContainer, selected);
            _lastSelectedContainer = selected;

            _indicatorPill.Width = targetW;
            _indicatorPill.Height = targetH;
            _indicatorPill.Opacity = 1;

            double prevX = _currentX;
            double prevY = _currentY;
            _currentX = targetX;
            _currentY = targetY;

            Canvas.SetLeft(_indicatorPill, targetX);
            Canvas.SetTop(_indicatorPill, targetY);

            if (!animate || !LpbSystemMotion.IsAnimationEnabled || !_hasPositionedOnce || (!selectionChanged && Math.Abs(prevY - targetY) < 0.5 && Math.Abs(prevX - targetX) < 0.5))
            {
                _hasPositionedOnce = true;
                return;
            }

            double deltaY = Math.Abs(targetY - prevY);
            double deltaX = Math.Abs(targetX - prevX);
            if (deltaY < 0.5 && deltaX < 0.5)
                return;

            AnimateIndicatorOnCompositor(prevX, prevY, targetX, targetY, targetW, targetH);
        }

        private void AnimateIndicatorOnCompositor(
            double fromX, double fromY, double toX, double toY, double width, double height)
        {
            if (_indicatorPill == null)
                return;

            var compVisual = ElementComposition.GetElementVisual(_indicatorPill);
            if (compVisual == null)
                return;

            var compositor = compVisual.Compositor;
            bool inFlight = Environment.TickCount64 < _indicatorAnimEndTickMs;
            _indicatorAnimEndTickMs = Environment.TickCount64 + (long)IndicatorMoveDuration.TotalMilliseconds + 16;

            // 1) Smooth fast-out-slow-in travel on the GPU compositor thread.
            var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
            offsetAnim.Target = nameof(CompositionVisual.Offset);
            offsetAnim.Duration = IndicatorMoveDuration;
            if (inFlight)
                offsetAnim.InsertExpressionKeyFrame(0.0f, "this.StartingValue");
            else
                offsetAnim.InsertKeyFrame(0.0f, new Vector3((float)fromX, (float)fromY, 0.0f));
            offsetAnim.InsertKeyFrame(1.0f, new Vector3((float)toX, (float)toY, 0.0f), FluentDecelerateEasing);
            compVisual.StartAnimation(nameof(CompositionVisual.Offset), offsetAnim);

            // 2) Subtle WinUI 3-style vertical stretch mid-flight proportional to travel distance.
            double travel = Math.Abs(toY - fromY);
            if (travel >= 8.0)
            {
                float stretchY = (float)Math.Clamp(1.0 + travel / 140.0, 1.2, 1.85);
                compVisual.CenterPoint = new Vector3D(width * 0.5, height * 0.5, 0.0);

                var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
                scaleAnim.Target = nameof(CompositionVisual.Scale);
                scaleAnim.Duration = IndicatorMoveDuration;
                scaleAnim.InsertKeyFrame(0.0f, new Vector3(1.0f, 1.0f, 1.0f));
                scaleAnim.InsertKeyFrame(0.32f, new Vector3(1.0f, stretchY, 1.0f), FluentDecelerateEasing);
                scaleAnim.InsertKeyFrame(1.0f, new Vector3(1.0f, 1.0f, 1.0f), FluentDecelerateEasing);
                compVisual.StartAnimation(nameof(CompositionVisual.Scale), scaleAnim);
            }
        }

        private void TriggerSettingsGearSpin()
        {
            if (!LpbSystemMotion.IsAnimationEnabled)
                return;

            long now = Environment.TickCount64;
            if (now - _lastSpinTickMs < 180)
                return;
            _lastSpinTickMs = now;

            if (_nav?.SettingsItem is not Control settingsItem)
                return;

            Visual? icon = settingsItem.GetVisualDescendants()
                .FirstOrDefault(v => v is SymbolIcon or FAIconElement);
            if (icon == null)
                return;

            SpinIconOnCompositor(icon);
        }

        private void SpinIconOnCompositor(Visual icon)
        {
            var compVisual = ElementComposition.GetElementVisual(icon);
            if (compVisual == null)
                return;

            // Keep rotation centered on the icon glyph; Composition runs on the render thread
            // so switching to SettingsPage never drops frames during the spin.
            double w = icon.Bounds.Width > 0 ? icon.Bounds.Width : 16.0;
            double h = icon.Bounds.Height > 0 ? icon.Bounds.Height : 16.0;
            compVisual.CenterPoint = new Vector3D(w * 0.5, h * 0.5, 0.0);

            _spinTargetRadians += MathF.PI * 2.0f;

            var anim = compVisual.Compositor.CreateScalarKeyFrameAnimation();
            anim.Target = nameof(CompositionVisual.RotationAngle);
            anim.Duration = SettingsSpinDuration;
            anim.InsertExpressionKeyFrame(0.0f, "this.StartingValue");
            anim.InsertKeyFrame(1.0f, _spinTargetRadians, SettingsSpinEasing);
            compVisual.StartAnimation(nameof(CompositionVisual.RotationAngle), anim);
        }
    }
}
