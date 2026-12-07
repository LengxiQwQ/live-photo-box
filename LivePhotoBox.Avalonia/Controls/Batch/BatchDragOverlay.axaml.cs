using Avalonia;
using Avalonia.Controls;
using FluentIcons.Common;

namespace LivePhotoBox.Avalonia.Controls.Batch;

public partial class BatchDragOverlay : UserControl
{
    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<BatchDragOverlay, string>(nameof(Text), string.Empty);

    public static readonly StyledProperty<Symbol> SymbolProperty =
        AvaloniaProperty.Register<BatchDragOverlay, Symbol>(nameof(Symbol), Symbol.FolderOpen);

    public static readonly StyledProperty<CornerRadius> OverlayCornerRadiusProperty =
        AvaloniaProperty.Register<BatchDragOverlay, CornerRadius>(nameof(OverlayCornerRadius), new CornerRadius(6));

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public Symbol Symbol
    {
        get => GetValue(SymbolProperty);
        set => SetValue(SymbolProperty, value);
    }

    public CornerRadius OverlayCornerRadius
    {
        get => GetValue(OverlayCornerRadiusProperty);
        set => SetValue(OverlayCornerRadiusProperty, value);
    }

    static BatchDragOverlay()
    {
        TextProperty.Changed.AddClassHandler<BatchDragOverlay>((c, e) =>
        {
            if (c.OverlayText != null)
                c.OverlayText.Text = e.GetNewValue<string>();
        });
        SymbolProperty.Changed.AddClassHandler<BatchDragOverlay>((c, e) =>
        {
            if (c.OverlayIcon != null)
                c.OverlayIcon.Symbol = e.GetNewValue<Symbol>();
        });
        OverlayCornerRadiusProperty.Changed.AddClassHandler<BatchDragOverlay>((c, e) =>
        {
            CornerRadius r = e.GetNewValue<CornerRadius>();
            if (c.BackdropBorder != null) c.BackdropBorder.CornerRadius = r;
            if (c.DashedBorder != null) c.DashedBorder.CornerRadius = r;
        });
    }

    public BatchDragOverlay()
    {
        InitializeComponent();
        OverlayText.Text = Text;
        OverlayIcon.Symbol = Symbol;
        BackdropBorder.CornerRadius = OverlayCornerRadius;
        DashedBorder.CornerRadius = OverlayCornerRadius;
    }
}
