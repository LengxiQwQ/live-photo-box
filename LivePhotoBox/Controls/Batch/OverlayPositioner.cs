using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.VisualTree;
using LivePhotoBox.Helpers;

namespace LivePhotoBox.Controls.Batch;

public enum OverlayPlacement
{
    Auto,
    Left,
    Right,
    Top,
    Bottom
}

public readonly record struct OverlayPlacementResult(
    double Left,
    double Top,
    OverlayPlacement ResolvedSide,
    double ArrowCenterOffset,
    bool ShowArrow);

/// <summary>
/// Shared coordinate transformation, viewport edge-avoidance positioning, and Fluent 3 callout chrome
/// for in-window OverlayLayer popovers and spotlight tour cards.
/// </summary>
internal static class OverlayPositioner
{
    public const double DefaultGap = 13.0;
    public const double DefaultViewportMargin = 14.0;
    public const double MinArrowEdgePadding = 22.0;

    public static bool TryGetBoundsInOverlay(
        Visual? target,
        Visual overlayRoot,
        out Rect bounds,
        bool clipToScrollAncestors = true)
    {
        bounds = default;
        if (target == null || !target.IsVisible)
            return false;

        Size size = target.Bounds.Size;
        if (size.Width <= 0.5 || size.Height <= 0.5)
            return false;

        Matrix? matrix = target.TransformToVisual(overlayRoot);
        if (matrix is null)
            return false;

        Rect rect = new Rect(size).TransformToAABB(matrix.Value);

        if (clipToScrollAncestors)
        {
            Visual? current = target.GetVisualParent();
            while (current != null && !ReferenceEquals(current, overlayRoot))
            {
                if (current is ScrollContentPresenter or ScrollViewer)
                {
                    Matrix? clipMatrix = current.TransformToVisual(overlayRoot);
                    if (clipMatrix is not null && current.Bounds.Width > 0 && current.Bounds.Height > 0)
                    {
                        Rect clipRect = new Rect(current.Bounds.Size).TransformToAABB(clipMatrix.Value);
                        Rect intersected = rect.Intersect(clipRect);
                        if (intersected.Width <= 4 || intersected.Height <= 4)
                            return false;
                        rect = intersected;
                    }
                }
                current = current.GetVisualParent();
            }
        }

        if (rect.Width <= 0.5 || rect.Height <= 0.5)
            return false;

        bounds = rect;
        return true;
    }

    public static OverlayPlacementResult ComputePlacement(
        Rect targetBounds,
        Size cardSize,
        Size viewportSize,
        OverlayPlacement preferred,
        double gap = DefaultGap,
        double margin = DefaultViewportMargin)
    {
        double cardW = Math.Max(1, cardSize.Width);
        double cardH = Math.Max(1, cardSize.Height);
        double viewW = Math.Max(cardW + margin * 2, viewportSize.Width);
        double viewH = Math.Max(cardH + margin * 2, viewportSize.Height);

        OverlayPlacement[] order = preferred switch
        {
            OverlayPlacement.Left => [OverlayPlacement.Left, OverlayPlacement.Top, OverlayPlacement.Bottom, OverlayPlacement.Right],
            OverlayPlacement.Right => [OverlayPlacement.Right, OverlayPlacement.Bottom, OverlayPlacement.Top, OverlayPlacement.Left],
            OverlayPlacement.Top => [OverlayPlacement.Top, OverlayPlacement.Bottom, OverlayPlacement.Left, OverlayPlacement.Right],
            OverlayPlacement.Bottom => [OverlayPlacement.Bottom, OverlayPlacement.Top, OverlayPlacement.Right, OverlayPlacement.Left],
            _ => [OverlayPlacement.Right, OverlayPlacement.Left, OverlayPlacement.Bottom, OverlayPlacement.Top]
        };

        OverlayPlacement chosen = order[0];
        bool foundFit = false;

        foreach (OverlayPlacement side in order)
        {
            if (FitsOnSide(side, targetBounds, cardW, cardH, viewW, viewH, gap, margin))
            {
                chosen = side;
                foundFit = true;
                break;
            }
        }

        if (!foundFit)
        {
            // Pick whichever candidate has the most available space along its primary axis
            double bestSpace = double.NegativeInfinity;
            foreach (OverlayPlacement side in order)
            {
                double space = AvailableSpace(side, targetBounds, viewW, viewH, gap, margin);
                if (space > bestSpace)
                {
                    bestSpace = space;
                    chosen = side;
                }
            }
        }

        double left;
        double top;
        switch (chosen)
        {
            case OverlayPlacement.Left:
                left = targetBounds.Left - gap - cardW;
                top = targetBounds.Center.Y - cardH / 2.0;
                break;
            case OverlayPlacement.Right:
                left = targetBounds.Right + gap;
                top = targetBounds.Center.Y - cardH / 2.0;
                break;
            case OverlayPlacement.Top:
                left = targetBounds.Center.X - cardW / 2.0;
                top = targetBounds.Top - gap - cardH;
                break;
            case OverlayPlacement.Bottom:
            default:
                left = targetBounds.Center.X - cardW / 2.0;
                top = targetBounds.Bottom + gap;
                break;
        }

        left = Math.Clamp(left, margin, Math.Max(margin, viewW - margin - cardW));
        top = Math.Clamp(top, margin, Math.Max(margin, viewH - margin - cardH));

        double arrowOffset;
        bool showArrow;
        if (chosen is OverlayPlacement.Left or OverlayPlacement.Right)
        {
            double minOff = Math.Min(MinArrowEdgePadding, cardH / 2.0);
            double maxOff = Math.Max(minOff, cardH - MinArrowEdgePadding);
            arrowOffset = Math.Clamp(targetBounds.Center.Y - top, minOff, maxOff);
            // Hide arrow only if clamping forced the card to significantly overlap the target horizontally
            showArrow = chosen == OverlayPlacement.Left
                ? left + cardW <= targetBounds.Left + 6
                : left >= targetBounds.Right - 6;
        }
        else
        {
            double minOff = Math.Min(MinArrowEdgePadding, cardW / 2.0);
            double maxOff = Math.Max(minOff, cardW - MinArrowEdgePadding);
            arrowOffset = Math.Clamp(targetBounds.Center.X - left, minOff, maxOff);
            showArrow = chosen == OverlayPlacement.Top
                ? top + cardH <= targetBounds.Top + 6
                : top >= targetBounds.Bottom - 6;
        }

        return new OverlayPlacementResult(left, top, chosen, arrowOffset, showArrow);
    }

    private static bool FitsOnSide(
        OverlayPlacement side,
        Rect target,
        double cardW,
        double cardH,
        double viewW,
        double viewH,
        double gap,
        double margin) => side switch
        {
            OverlayPlacement.Left => target.Left - gap - cardW >= margin,
            OverlayPlacement.Right => target.Right + gap + cardW <= viewW - margin,
            OverlayPlacement.Top => target.Top - gap - cardH >= margin,
            OverlayPlacement.Bottom => target.Bottom + gap + cardH <= viewH - margin,
            _ => false
        };

    private static double AvailableSpace(
        OverlayPlacement side,
        Rect target,
        double viewW,
        double viewH,
        double gap,
        double margin) => side switch
        {
            OverlayPlacement.Left => target.Left - gap - margin,
            OverlayPlacement.Right => viewW - margin - target.Right - gap,
            OverlayPlacement.Top => target.Top - gap - margin,
            OverlayPlacement.Bottom => viewH - margin - target.Bottom - gap,
            _ => 0
        };
}

/// <summary>
/// Elevated Fluent 3 card container with a seamless directional pointer beak.
/// Coordinates of this control match the card body itself (beak extends outside via ClipToBounds=false).
/// </summary>
internal sealed class FluentCalloutSurface : Panel
{
    private const double BeakBase = 16.0;
    private const double BeakDepth = 8.0;

    private readonly Border _cardBorder;
    private readonly Border _clipHost;
    private readonly Canvas _arrowLayer;
    private readonly Path _arrowFill;
    private readonly Path _arrowStroke;
    private readonly bool _useFooterFillOnBottom;

    private IDisposable? _arrowFillBinding;
    private string? _arrowFillKey;
    private OverlayPlacement _lastSide = OverlayPlacement.Right;
    private double _lastArrowOffset = 28.0;
    private bool _showArrow = true;

    public Border CardBorder => _cardBorder;

    public FluentCalloutSurface(Control content, double cornerRadius = 10, bool useFooterFillOnBottom = true)
    {
        _useFooterFillOnBottom = useFooterFillOnBottom;
        ClipToBounds = false;

        _clipHost = new Border
        {
            CornerRadius = new CornerRadius(Math.Max(0, cornerRadius - 1)),
            ClipToBounds = true,
            Child = content
        };

        _cardBorder = new Border
        {
            CornerRadius = new CornerRadius(cornerRadius),
            BorderThickness = new Thickness(1),
            ClipToBounds = false,
            BoxShadow = BoxShadows.Parse("0 12 32 0 #34000000, 0 2 8 0 #1C000000"),
            Child = _clipHost
        };
        _cardBorder.Bind(Border.BackgroundProperty, _cardBorder.GetResourceObservable("LpbPopoverBgBrush"));
        _cardBorder.Bind(Border.BorderBrushProperty, _cardBorder.GetResourceObservable("LpbPopoverBorderBrush"));

        _arrowFill = new Path
        {
            IsHitTestVisible = false,
            StrokeThickness = 0
        };
        SetArrowFillResource("LpbPopoverBgBrush");

        _arrowStroke = new Path
        {
            IsHitTestVisible = false,
            StrokeThickness = 1,
            StrokeJoin = PenLineJoin.Round,
            StrokeLineCap = PenLineCap.Round
        };
        _arrowStroke.Bind(Shape.StrokeProperty, _arrowStroke.GetResourceObservable("LpbPopoverBorderBrush"));

        _arrowLayer = new Canvas
        {
            IsHitTestVisible = false,
            ClipToBounds = false,
            Children = { _arrowFill, _arrowStroke }
        };

        Children.Add(_cardBorder);
        Children.Add(_arrowLayer);

        SizeChanged += (_, _) => UpdateArrowGeometry();
        DetachedFromVisualTree += (_, _) =>
        {
            _arrowFillBinding?.Dispose();
            _arrowFillBinding = null;
            _arrowFillKey = null;
        };
    }

    private void SetArrowFillResource(string resourceKey)
    {
        if (string.Equals(_arrowFillKey, resourceKey, StringComparison.Ordinal))
            return;
        _arrowFillBinding?.Dispose();
        _arrowFillKey = resourceKey;
        _arrowFillBinding = _arrowFill.Bind(Shape.FillProperty, _arrowFill.GetResourceObservable(resourceKey));
    }

    public void UpdateArrow(OverlayPlacement cardSideRelativeToTarget, double arrowCenterOffset, bool showArrow)
    {
        _lastSide = cardSideRelativeToTarget;
        _lastArrowOffset = arrowCenterOffset;
        _showArrow = showArrow;
        UpdateArrowGeometry();
    }

    /// <summary>
    /// Returns the exact local coordinate of the directional pointer tip so open/close scale animations
    /// bloom outward from and collapse straight back into the beak tip.
    /// </summary>
    public RelativePoint GetBeakTipOrigin()
    {
        double w = Bounds.Width > 0 ? Bounds.Width : DesiredSize.Width;
        double h = Bounds.Height > 0 ? Bounds.Height : DesiredSize.Height;

        if (!_showArrow || w <= 4 || h <= 4)
            return RelativePoint.Center;

        double minY = Math.Min(OverlayPositioner.MinArrowEdgePadding, h / 2.0);
        double maxY = Math.Max(minY, h - OverlayPositioner.MinArrowEdgePadding);
        double cy = Math.Clamp(_lastArrowOffset, minY, maxY);

        double minX = Math.Min(OverlayPositioner.MinArrowEdgePadding, w / 2.0);
        double maxX = Math.Max(minX, w - OverlayPositioner.MinArrowEdgePadding);
        double cx = Math.Clamp(_lastArrowOffset, minX, maxX);

        return _lastSide switch
        {
            OverlayPlacement.Right => new RelativePoint(-BeakDepth, cy, RelativeUnit.Absolute),
            OverlayPlacement.Left => new RelativePoint(w + BeakDepth, cy, RelativeUnit.Absolute),
            OverlayPlacement.Bottom => new RelativePoint(cx, -BeakDepth, RelativeUnit.Absolute),
            OverlayPlacement.Top => new RelativePoint(cx, h + BeakDepth, RelativeUnit.Absolute),
            _ => RelativePoint.Center
        };
    }

    private void UpdateArrowGeometry()
    {
        double w = Bounds.Width > 0 ? Bounds.Width : DesiredSize.Width;
        double h = Bounds.Height > 0 ? Bounds.Height : DesiredSize.Height;

        if (!_showArrow || w <= 4 || h <= 4)
        {
            _arrowLayer.IsVisible = false;
            RenderTransformOrigin = RelativePoint.Center;
            return;
        }

        _arrowLayer.IsVisible = true;
        RenderTransformOrigin = GetBeakTipOrigin();

        // Match footer background when the beak sits on the bottom edge of a card that has a tinted footer
        string fillKey = _useFooterFillOnBottom && _lastSide == OverlayPlacement.Top
            ? "LpbPopoverFooterBgBrush"
            : "LpbPopoverBgBrush";
        SetArrowFillResource(fillKey);

        double half = BeakBase / 2.0;

        switch (_lastSide)
        {
            case OverlayPlacement.Right:
                // Card is to the right of target -> beak on left edge pointing left
                {
                    double cy = Math.Clamp(_lastArrowOffset, OverlayPositioner.MinArrowEdgePadding, Math.Max(OverlayPositioner.MinArrowEdgePadding, h - OverlayPositioner.MinArrowEdgePadding));
                    var (fillPath, strokePath) = OverlayArrowGeometryFormatter.Format(OverlayArrowSide.Right, BeakDepth, BeakBase);
                    _arrowFill.Data = Geometry.Parse(fillPath);
                    _arrowStroke.Data = Geometry.Parse(strokePath);
                    Canvas.SetLeft(_arrowFill, -BeakDepth);
                    Canvas.SetTop(_arrowFill, cy - half);
                    Canvas.SetLeft(_arrowStroke, -BeakDepth);
                    Canvas.SetTop(_arrowStroke, cy - half);
                    break;
                }
            case OverlayPlacement.Left:
                // Card is to the left of target -> beak on right edge pointing right
                {
                    double cy = Math.Clamp(_lastArrowOffset, OverlayPositioner.MinArrowEdgePadding, Math.Max(OverlayPositioner.MinArrowEdgePadding, h - OverlayPositioner.MinArrowEdgePadding));
                    var (fillPath, strokePath) = OverlayArrowGeometryFormatter.Format(OverlayArrowSide.Left, BeakDepth, BeakBase);
                    _arrowFill.Data = Geometry.Parse(fillPath);
                    _arrowStroke.Data = Geometry.Parse(strokePath);
                    Canvas.SetLeft(_arrowFill, w - 1);
                    Canvas.SetTop(_arrowFill, cy - half);
                    Canvas.SetLeft(_arrowStroke, w - 1);
                    Canvas.SetTop(_arrowStroke, cy - half);
                    break;
                }
            case OverlayPlacement.Bottom:
                // Card is below target -> beak on top edge pointing up
                {
                    double cx = Math.Clamp(_lastArrowOffset, OverlayPositioner.MinArrowEdgePadding, Math.Max(OverlayPositioner.MinArrowEdgePadding, w - OverlayPositioner.MinArrowEdgePadding));
                    var (fillPath, strokePath) = OverlayArrowGeometryFormatter.Format(OverlayArrowSide.Bottom, BeakDepth, BeakBase);
                    _arrowFill.Data = Geometry.Parse(fillPath);
                    _arrowStroke.Data = Geometry.Parse(strokePath);
                    Canvas.SetLeft(_arrowFill, cx - half);
                    Canvas.SetTop(_arrowFill, -BeakDepth);
                    Canvas.SetLeft(_arrowStroke, cx - half);
                    Canvas.SetTop(_arrowStroke, -BeakDepth);
                    break;
                }
            case OverlayPlacement.Top:
                // Card is above target -> beak on bottom edge pointing down
                {
                    double cx = Math.Clamp(_lastArrowOffset, OverlayPositioner.MinArrowEdgePadding, Math.Max(OverlayPositioner.MinArrowEdgePadding, w - OverlayPositioner.MinArrowEdgePadding));
                    var (fillPath, strokePath) = OverlayArrowGeometryFormatter.Format(OverlayArrowSide.Top, BeakDepth, BeakBase);
                    _arrowFill.Data = Geometry.Parse(fillPath);
                    _arrowStroke.Data = Geometry.Parse(strokePath);
                    Canvas.SetLeft(_arrowFill, cx - half);
                    Canvas.SetTop(_arrowFill, h - 1);
                    Canvas.SetLeft(_arrowStroke, cx - half);
                    Canvas.SetTop(_arrowStroke, h - 1);
                    break;
                }
        }
    }
}
