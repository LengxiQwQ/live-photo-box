using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LivePhotoBox.Controls.Batch
{
    /// <summary>
    /// 批处理页面共享拖拽视觉反馈覆盖层（供 MergePage / SplitPage / RepairPage 复用）。
    /// </summary>
    public sealed partial class BatchDragOverlay : UserControl
    {
        public BatchDragOverlay()
        {
            InitializeComponent();
        }

        public static readonly DependencyProperty TextProperty =
            DependencyProperty.Register(nameof(Text), typeof(string), typeof(BatchDragOverlay), new PropertyMetadata(string.Empty));

        public string Text
        {
            get => (string)GetValue(TextProperty);
            set => SetValue(TextProperty, value);
        }

        public static readonly DependencyProperty GlyphProperty =
            DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(BatchDragOverlay), new PropertyMetadata("\uE838"));

        public string Glyph
        {
            get => (string)GetValue(GlyphProperty);
            set => SetValue(GlyphProperty, value);
        }

        public static readonly DependencyProperty OverlayCornerRadiusProperty =
            DependencyProperty.Register(nameof(OverlayCornerRadius), typeof(CornerRadius), typeof(BatchDragOverlay), new PropertyMetadata(new CornerRadius(10)));

        public CornerRadius OverlayCornerRadius
        {
            get => (CornerRadius)GetValue(OverlayCornerRadiusProperty);
            set => SetValue(OverlayCornerRadiusProperty, value);
        }

        public static readonly DependencyProperty OverlayRadiusProperty =
            DependencyProperty.Register(nameof(OverlayRadius), typeof(double), typeof(BatchDragOverlay), new PropertyMetadata(10d));

        public double OverlayRadius
        {
            get => (double)GetValue(OverlayRadiusProperty);
            set => SetValue(OverlayRadiusProperty, value);
        }
    }
}
