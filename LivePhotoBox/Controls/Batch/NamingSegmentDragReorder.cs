using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace LivePhotoBox.Controls.Batch;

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

        void ClearHighlight()
        {
            if (highlightedCard != null)
            {
                highlightedCard.ClearValue(Border.BorderBrushProperty);
                highlightedCard.ClearValue(Border.BorderThicknessProperty);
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

            if (cards.Count > 0)
            {
                bool matched = false;
                double firstTop = double.MaxValue;
                double lastBottom = double.MinValue;
                foreach (var (idx, card) in cards)
                {
                    Point? topLeft = card.TranslatePoint(new Point(0, 0), itemsControl);
                    if (topLeft is not { } tl)
                        continue;
                    double top = tl.Y;
                    double bottom = top + card.Bounds.Height;
                    if (top < firstTop) firstTop = top;
                    if (bottom > lastBottom) lastBottom = bottom;
                    if (pos.Y >= top - 4 && pos.Y <= bottom + 4)
                    {
                        targetIdx = idx;
                        targetCard = card;
                        insertAfter = pos.Y > top + card.Bounds.Height * 0.5;
                        matched = true;
                        break;
                    }
                }

                // Clamp drags above the first card or below the last card instead of cancelling.
                if (!matched)
                {
                    if (pos.Y < firstTop)
                    {
                        targetIdx = cards[0].Index;
                        targetCard = cards[0].Card;
                        insertAfter = false;
                    }
                    else if (pos.Y > lastBottom)
                    {
                        targetIdx = cards[^1].Index;
                        targetCard = cards[^1].Card;
                        insertAfter = true;
                    }
                }
            }

            // Compute exact destination index matching the top/bottom insertion indicator.
            int computedDst = dragSourceIndex;
            if (targetCard != null)
            {
                if (targetIdx == dragSourceIndex)
                    computedDst = dragSourceIndex;
                else if (insertAfter)
                    computedDst = dragSourceIndex < targetIdx ? targetIdx : targetIdx + 1;
                else
                    computedDst = dragSourceIndex < targetIdx ? targetIdx - 1 : targetIdx;
                computedDst = Math.Clamp(computedDst, 0, Math.Max(0, itemsControl.ItemCount - 1));
            }
            currentHoverIndex = computedDst;

            if (!ReferenceEquals(targetCard, highlightedCard))
                ClearHighlight();

            if (targetCard != null && !ReferenceEquals(targetCard, draggedCard) && computedDst != dragSourceIndex)
            {
                highlightedCard = targetCard;
                IBrush accent = LpbSystemAccent.ResolveAccentBrush(targetCard);
                targetCard.BorderBrush = accent;
                targetCard.BorderThickness = insertAfter
                    ? new Thickness(0, 0, 0, 2)
                    : new Thickness(0, 2, 0, 0);
            }
            else if (highlightedCard != null)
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
