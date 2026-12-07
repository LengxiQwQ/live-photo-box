using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using LivePhotoBox.Avalonia.Controls;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Services;

public interface IDialogService
{
    Task ShowInfoAsync(string title, string message, string? closeText = null);
    Task<bool> ShowConfirmAsync(string title, string message, string? primaryText = null, string? closeText = null);
    Task<FAContentDialogResult> ShowCustomAsync(FAContentDialog dialog);
}

public sealed class AvaloniaDialogService : IDialogService
{
    public static AvaloniaDialogService Instance { get; } = new();

    private Window? _hostWindow;

    public void AttachHostWindow(Window window) => _hostWindow = window;

    public async Task ShowInfoAsync(string title, string message, string? closeText = null)
    {
        var dialog = new FAContentDialog
        {
            Title = title,
            Content = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                LineHeight = 20,
                MaxWidth = 460
            },
            CloseButtonText = string.IsNullOrWhiteSpace(closeText)
                ? ResourceService.GetString("Msg_GotIt")
                : closeText,
            DefaultButton = FAContentDialogButton.Close
        };

        await ShowCustomAsync(dialog);
    }

    public async Task<bool> ShowConfirmAsync(string title, string message, string? primaryText = null, string? closeText = null)
    {
        var dialog = new FAContentDialog
        {
            Title = title,
            Content = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                LineHeight = 20,
                MaxWidth = 460
            },
            PrimaryButtonText = string.IsNullOrWhiteSpace(primaryText)
                ? ResourceService.GetString("Msg_Confirm")
                : primaryText,
            CloseButtonText = string.IsNullOrWhiteSpace(closeText)
                ? ResourceService.GetString("Msg_Cancel")
                : closeText,
            DefaultButton = FAContentDialogButton.Primary
        };

        FAContentDialogResult result = await ShowCustomAsync(dialog);
        return result == FAContentDialogResult.Primary;
    }

    public async Task<FAContentDialogResult> ShowCustomAsync(FAContentDialog dialog)
    {
        if (_hostWindow == null)
            return FAContentDialogResult.None;

        LpbRenderAssist.SetClearTypeSurface(dialog, true);
        LpbRenderAssist.SetAlignBaselines(dialog, true);

        return await AvaloniaUiDispatcher.Instance.InvokeAsync(async () =>
            await dialog.ShowAsync(_hostWindow)).Unwrap();
    }
}
