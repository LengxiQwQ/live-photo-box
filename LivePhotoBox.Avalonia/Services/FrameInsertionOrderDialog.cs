using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using FluentAvalonia.UI.Controls;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Services;

internal static class FrameInsertionOrderDialog
{
    public static async Task<string[]?> ShowAsync(string[] paths)
    {
        bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
        var order = (string[])paths.Clone();
        var list = new ListBox { Height = 200 };
        var up = new Button { Content = isZh ? "上移" : "Move up" };
        var down = new Button { Content = isZh ? "下移" : "Move down" };
        var reverse = new Button { Content = isZh ? "倒序" : "Reverse" };

        void Refresh(int selected)
        {
            list.ItemsSource = order.Select((path, index) => $"{index + 1}. {Path.GetFileName(path)}").ToArray();
            list.SelectedIndex = selected;
        }

        void Move(int delta)
        {
            int from = list.SelectedIndex;
            int to = from + delta;
            if (from < 0 || to < 0 || to >= order.Length) return;
            (order[from], order[to]) = (order[to], order[from]);
            Refresh(to);
        }

        list.SelectionChanged += (_, _) =>
        {
            up.IsEnabled = list.SelectedIndex > 0;
            down.IsEnabled = list.SelectedIndex >= 0 && list.SelectedIndex < order.Length - 1;
        };
        up.Click += (_, _) => Move(-1);
        down.Click += (_, _) => Move(1);
        reverse.Click += (_, _) =>
        {
            int selected = list.SelectedIndex;
            Array.Reverse(order);
            Refresh(selected < 0 ? 0 : order.Length - 1 - selected);
        };
        foreach (var button in new[] { up, down, reverse })
            button.Classes.Add("lpb-btn");
        Refresh(0);

        var dialog = new FAContentDialog
        {
            Title = isZh ? "调整插入顺序" : "Set insertion order",
            PrimaryButtonText = isZh ? "插入" : "Insert",
            CloseButtonText = ResourceService.GetString("Msg_Cancel"),
            DefaultButton = FAContentDialogButton.Primary,
            Content = new StackPanel
            {
                MinWidth = 320,
                Spacing = 8,
                Children =
                {
                    list,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { up, down, reverse } }
                }
            }
        };
        return await AvaloniaDialogService.Instance.ShowCustomAsync(dialog) == FAContentDialogResult.Primary ? order : null;
    }
}
