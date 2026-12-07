using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace LivePhotoBox.Avalonia.Controls.Batch;

/// <summary>
/// Wires a floating scroll-to-top button to a virtualized ListBox's internal ScrollViewer.
/// </summary>
public static class QueueScrollToTopHelper
{
    public static void Attach(ListBox listBox, Button scrollToTopButton, double thresholdPx = 180)
    {
        ScrollViewer? hookedScroll = null;

        void UpdateVisibility()
        {
            if (hookedScroll == null || listBox.ItemCount == 0)
            {
                scrollToTopButton.IsVisible = false;
                return;
            }
            scrollToTopButton.IsVisible = hookedScroll.Offset.Y > thresholdPx;
        }

        void EnsureHooked()
        {
            ScrollViewer? sv = listBox.FindDescendantOfType<ScrollViewer>();
            if (ReferenceEquals(sv, hookedScroll))
            {
                UpdateVisibility();
                return;
            }

            if (hookedScroll != null)
                hookedScroll.ScrollChanged -= OnScrollChanged;

            hookedScroll = sv;
            if (hookedScroll != null)
                hookedScroll.ScrollChanged += OnScrollChanged;

            UpdateVisibility();
        }

        void OnScrollChanged(object? sender, ScrollChangedEventArgs e) => UpdateVisibility();

        listBox.TemplateApplied += (_, _) => EnsureHooked();
        listBox.Loaded += (_, _) => EnsureHooked();
        listBox.LayoutUpdated += (_, _) =>
        {
            if (hookedScroll == null)
                EnsureHooked();
            else if (listBox.ItemCount == 0 && scrollToTopButton.IsVisible)
                scrollToTopButton.IsVisible = false;
        };

        scrollToTopButton.Click += (_, _) =>
        {
            EnsureHooked();
            if (hookedScroll != null)
                hookedScroll.Offset = new Vector(hookedScroll.Offset.X, 0);
            else if (listBox.ItemCount > 0)
                listBox.ScrollIntoView(0);
        };
    }
}
