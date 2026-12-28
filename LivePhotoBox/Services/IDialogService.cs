using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using LivePhotoBox.Controls;
using LivePhotoBox.Services;

namespace LivePhotoBox.Services;

public interface IDialogService
{
    Task ShowInfoAsync(string title, string message, string? closeText = null);
    Task<bool> ShowConfirmAsync(string title, string message, string? primaryText = null, string? closeText = null);
    Task<FAContentDialogResult> ShowCustomAsync(FAContentDialog dialog);
}

public sealed class DialogService : IDialogService
{
    public static DialogService Instance { get; } = new();

    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private Window? _hostWindow;

    public bool IsDialogOpen => _dialogGate.CurrentCount == 0;

    public void AttachHostWindow(Window window) => _hostWindow = window;

    public async Task ShowInfoAsync(string title, string message, string? closeText = null)
    {
        if (_hostWindow == null)
            return;

        await _dialogGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await UiDispatcher.Instance.InvokeAsync(async () =>
            {
                if (_hostWindow == null)
                    return;

                var dialog = new FAContentDialog
                {
                    Title = title,
                    Content = new TextBlock
                    {
                        Text = message,
                        TextWrapping = TextWrapping.Wrap,
                        Classes = { "lpb-body" },
                        MaxWidth = 460
                    },
                    CloseButtonText = string.IsNullOrWhiteSpace(closeText)
                        ? ResourceService.GetString("Msg_GotIt")
                        : closeText,
                    DefaultButton = FAContentDialogButton.Close
                };

                LpbRenderAssist.SetGrayscaleText(dialog, true);
                LpbRenderAssist.SetAlignBaselines(dialog, true);
                await dialog.ShowAsync(_hostWindow);
            }).ConfigureAwait(false);
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    public async Task<bool> ShowConfirmAsync(string title, string message, string? primaryText = null, string? closeText = null)
    {
        if (_hostWindow == null)
            return false;

        await _dialogGate.WaitAsync().ConfigureAwait(false);
        try
        {
            FAContentDialogResult result = await UiDispatcher.Instance.InvokeAsync(async () =>
            {
                if (_hostWindow == null)
                    return FAContentDialogResult.None;

                var dialog = new FAContentDialog
                {
                    Title = title,
                    Content = new TextBlock
                    {
                        Text = message,
                        TextWrapping = TextWrapping.Wrap,
                        Classes = { "lpb-body" },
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

                LpbRenderAssist.SetGrayscaleText(dialog, true);
                LpbRenderAssist.SetAlignBaselines(dialog, true);
                return await dialog.ShowAsync(_hostWindow);
            }).ConfigureAwait(false);

            return result == FAContentDialogResult.Primary;
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    public async Task<FAContentDialogResult> ShowCustomAsync(FAContentDialog dialog)
    {
        if (_hostWindow == null)
            return FAContentDialogResult.None;

        await _dialogGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await UiDispatcher.Instance.InvokeAsync(async () =>
            {
                if (_hostWindow == null)
                    return FAContentDialogResult.None;

                LpbRenderAssist.SetGrayscaleText(dialog, true);
                LpbRenderAssist.SetAlignBaselines(dialog, true);
                return await dialog.ShowAsync(_hostWindow);
            }).ConfigureAwait(false);
        }
        finally
        {
            _dialogGate.Release();
        }
    }
}
