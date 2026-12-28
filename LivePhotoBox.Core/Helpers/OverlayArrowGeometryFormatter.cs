using System;

namespace LivePhotoBox.Helpers;

public enum OverlayArrowSide
{
    Left = 1,
    Right = 2,
    Top = 3,
    Bottom = 4
}

/// <summary>
/// Culture-invariant SVG path formatter for callout surface arrows.
/// Always emits invariant decimal points so Geometry.Parse succeeds under
/// comma-decimal system locales such as ru-RU or de-DE.
/// </summary>
public static class OverlayArrowGeometryFormatter
{
    public static (string FillPath, string StrokePath) Format(
        OverlayArrowSide side,
        double beakDepth,
        double beakBase)
    {
        double half = beakBase / 2.0;
        return side switch
        {
            OverlayArrowSide.Right => (
                FormattableString.Invariant($"M {beakDepth + 1},0 L 0,{half} L {beakDepth + 1},{beakBase} Z"),
                FormattableString.Invariant($"M {beakDepth + 0.5},0.5 L 0.5,{half} L {beakDepth + 0.5},{beakBase - 0.5}")
            ),
            OverlayArrowSide.Left => (
                FormattableString.Invariant($"M 0,0 L {beakDepth + 1},{half} L 0,{beakBase} Z"),
                FormattableString.Invariant($"M 0.5,0.5 L {beakDepth + 0.5},{half} L 0.5,{beakBase - 0.5}")
            ),
            OverlayArrowSide.Bottom => (
                FormattableString.Invariant($"M 0,{beakDepth + 1} L {half},0 L {beakBase},{beakDepth + 1} Z"),
                FormattableString.Invariant($"M 0.5,{beakDepth + 0.5} L {half},0.5 L {beakBase - 0.5},{beakDepth + 0.5}")
            ),
            OverlayArrowSide.Top => (
                FormattableString.Invariant($"M 0,0 L {half},{beakDepth + 1} L {beakBase},0 Z"),
                FormattableString.Invariant($"M 0.5,0.5 L {half},{beakDepth + 0.5} L {beakBase - 0.5},0.5")
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(side), side, "Unsupported callout arrow side.")
        };
    }
}
