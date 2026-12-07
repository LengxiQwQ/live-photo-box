using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace LivePhotoBox.Avalonia.Controls.Batch;

/// <summary>
/// Enables smooth pointer drag-to-reorder on an ItemsControl of naming segment cards,
/// initiated from the drag grip control while keeping button interactions clean.
/// </summary>
public static class NamingSegmentDragReorder
{
    public static void Attach(ItemsControl itemsControl, Func<bool> canReorder, Action<int, int> onReorder)
    {
        int dragSourceIndex = -1;
        int currentHoverIndex = -1;
        bool isDragging = false;
        Point pressStart = default;
        Border? draggedCard = null;
        Border? highlightedCard = null;
        IBrush? highlightedOrigBorder = null;
        Thickness highlightedOrigThickness = default;

        void ClearHighlight()
        {
            if (highlightedCard != null)
            {
                highlightedCard.BorderBrush = highlightedOrigBorder;
                highlightedCard.BorderThickness = highlightedOrigThickness;
                highlightedCard = null;
            }
        }

        void ResetDrag()
        {
            ClearHighlight();
            if (draggedCard != null)
            {
                draggedCard.Opacity = 1.0;
                draggedCard = null;
            }
            dragSourceIndex = -1;
            currentHoverIndex = -1;
            isDragging = false;
        }

        List<(int Index, Border Card)> CollectCards()
        {
            var result = new List<(int, Border)>();
            int count = itemsControl.ItemCount;
            for (int i = 0; i < count; i++)
            {
                if (itemsControl.ContainerFromIndex(i) is { } container)
                {
                    Border? card = container as Border ?? container.FindDescendantOfType<Border>();
                    if (card != null && card.Bounds.Height > 0)
                        result.Add((i, card));
                }
            }
            return result;
        }

        itemsControl.AddHandler(InputElement.PointerPressedEvent, (sender, e) =>
        {
            if (!canReorder() || !e.GetCurrentPoint(itemsControl).Properties.IsLeftButtonPressed)
                return;

            if (e.Source is not Visual sourceVisual)
                return;

            // Only start drag when pointer originates inside the named drag grip
            Visual? grip = FindAncestorNamed(sourceVisual, "DragGrip", itemsControl);
            if (grip == null)
                return;

            List<(int Index, Border Card)> cards = CollectCards();
            foreach (var (idx, card) in cards)
            {
                if (ReferenceEquals(sourceVisual, card) || card.IsVisualAncestorOf(sourceVisual))
                {
                    dragSourceIndex = idx;
                    draggedCard = card;
                    pressStart = e.GetPosition(itemsControl);
                    isDragging = false;
                    e.Pointer.Capture(itemsControl);
                    e.Handled = true;
                    break;
                }
            }
        }, handledEventsToo: false);

        itemsControl.AddHandler(InputElement.PointerMovedEvent, (sender, e) =>
        {
            if (dragSourceIndex < 0 || draggedCard == null)
                return;

            Point pos = e.GetPosition(itemsControl);
            if (!isDragging)
            {
                Vector delta = pos - pressStart;
                if (Math.Abs(delta.Y) < 4 && Math.Abs(delta.X) < 4)
                    return;
                isDragging = true;
                draggedCard.Opacity = 0.52;
            }

            List<(int Index, Border Card)> cards = CollectCards();
            int targetIdx = dragSourceIndex;
            Border? targetCard = null;
            bool insertAfter = false;

            foreach (var (idx, card) in cards)
            {
                Point? topLeft = card.TranslatePoint(new Point(0, 0), itemsControl);
                if (topLeft is not { } tl)
                    continue;
                double top = tl.Y;
                double bottom = top + card.Bounds.Height;
                if (pos.Y >= top - 4 && pos.Y <= bottom + 4)
                {
                    targetIdx = idx;
                    targetCard = card;
                    insertAfter = pos.Y > top + card.Bounds.Height * 0.5;
                    break;
                }
            }

            currentHoverIndex = targetIdx;

            if (!ReferenceEquals(targetCard, highlightedCard))
                ClearHighlight();

            if (targetCard != null && !ReferenceEquals(targetCard, draggedCard))
            {
                if (highlightedCard == null)
                {
                    highlightedOrigBorder = targetCard.BorderBrush;
                    highlightedOrigThickness = targetCard.BorderThickness;
                    highlightedCard = targetCard;
                }
                IBrush? accent = Application.Current?.TryGetResource("LpbAccentBrush", null, out object? res) == true
                    ? res as IBrush
                    : Brushes.DodgerBlue;
                targetCard.BorderBrush = accent;
                targetCard.BorderThickness = insertAfter
                    ? new Thickness(1, 1, 1, 2.5)
                    : new Thickness(1, 2.5, 1, 1);
            }
            else if (highlightedCard != null && ReferenceEquals(targetCard, draggedCard))
            {
                ClearHighlight();
            }

            e.Handled = true;
        }, handledEventsToo: true);

        itemsControl.AddHandler(InputElement.PointerReleasedEvent, (sender, e) =>
        {
            if (dragSourceIndex < 0)
                return;

            int src = dragSourceIndex;
            int dst = currentHoverIndex;
            bool committed = isDragging && dst >= 0 && dst != src;
            e.Pointer.Capture(null);
            ResetDrag();
            if (committed)
                onReorder(src, dst);
            e.Handled = true;
        }, handledEventsToo: true);

        itemsControl.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => ResetDrag(), handledEventsToo: true);
    }

    private static Visual? FindAncestorNamed(Visual start, string name, Visual stopAt)
    {
        Visual? current = start;
        while (current != null && !ReferenceEquals(current, stopAt))
        {
            if (current is Control c && string.Equals(c.Name, name, StringComparison.Ordinal))
                return c;
            current = current.GetVisualParent();
        }
        return null;
    }
}
