using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using LivePhotoBox.Models;

namespace LivePhotoBox.Services.Editor;

public sealed class AvaloniaEditorDialogService : IEditorDialogService
{
    public static AvaloniaEditorDialogService Instance { get; } = new();

    private readonly IDialogService _dialogService;
    private readonly IFilePickerService _filePickerService;

    public AvaloniaEditorDialogService(
        IDialogService? dialogService = null,
        IFilePickerService? filePickerService = null)
    {
        _dialogService = dialogService ?? DialogService.Instance;
        _filePickerService = filePickerService ?? FilePickerService.Instance;
    }

    public Task<EditorGifExportOptions?> ShowExportGifDialogAsync(
        bool isImageSequence,
        int frameCount,
        long durationUs,
        CancellationToken ct = default,
        bool? supportsPreserveFrameDurations = null)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult<EditorGifExportOptions?>(null);

        int safeFrameCount = Math.Max(0, frameCount);
        long safeDurationUs = Math.Max(0L, durationUs);
        bool canPreserve = supportsPreserveFrameDurations ?? isImageSequence;

        return UiDispatcher.Instance.InvokeAsync<EditorGifExportOptions?>(async () =>
        {
            if (ct.IsCancellationRequested)
                return null;

            var resCombo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                SelectedIndex = 1,
                Items =
                {
                    new ComboBoxItem { Content = ResourceService.GetString("EditPage_GifDialog_ResOriginal"), Tag = 0u },
                    new ComboBoxItem { Content = ResourceService.GetString("EditPage_GifDialog_Res720p"), Tag = 720u },
                    new ComboBoxItem { Content = ResourceService.GetString("EditPage_GifDialog_Res480p"), Tag = 480u }
                }
            };

            var timingCombo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            if (canPreserve)
            {
                timingCombo.Items.Add(new ComboBoxItem
                {
                    Content = ResourceService.GetString("EditPage_GifDialog_TimingPreserve"),
                    Tag = 0
                });
            }
            timingCombo.Items.Add(new ComboBoxItem { Content = ResourceService.GetString("EditPage_GifDialog_Fps10"), Tag = 10 });
            timingCombo.Items.Add(new ComboBoxItem { Content = ResourceService.GetString("EditPage_GifDialog_Fps12"), Tag = 12 });
            timingCombo.Items.Add(new ComboBoxItem { Content = ResourceService.GetString("EditPage_GifDialog_Fps15"), Tag = 15 });
            timingCombo.Items.Add(new ComboBoxItem { Content = ResourceService.GetString("EditPage_GifDialog_Fps20"), Tag = 20 });

            var durationInfo = new TextBlock
            {
                IsVisible = isImageSequence,
                Classes = { "lpb-caption" }
            };

            void UpdateDurationInfo()
            {
                if (!isImageSequence)
                    return;

                int fps = (timingCombo.SelectedItem as ComboBoxItem)?.Tag is int rate ? rate : 0;
                double seconds = fps > 0 ? (double)safeFrameCount / fps : safeDurationUs / 1_000_000d;
                durationInfo.Text = ResourceService.Format("EditPage_GifDialog_LoopSummaryFmt", safeFrameCount, seconds);
            }

            timingCombo.SelectionChanged += (_, _) => UpdateDurationInfo();
            timingCombo.SelectedIndex = canPreserve
                ? (isImageSequence ? 0 : 2)
                : 1;
            UpdateDurationInfo();

            var loopCombo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                SelectedIndex = 0,
                Items =
                {
                    new ComboBoxItem { Content = ResourceService.GetString("EditPage_GifDialog_LoopInfinite"), Tag = true },
                    new ComboBoxItem { Content = ResourceService.GetString("EditPage_GifDialog_LoopOnce"), Tag = false }
                }
            };

            var ditherCheck = new CheckBox
            {
                Content = ResourceService.GetString("EditPage_GifDialog_DitherCheck"),
                IsChecked = true
            };

            var panel = new StackPanel
            {
                Spacing = 10,
                Width = 380,
                Children =
                {
                    new TextBlock
                    {
                        Text = ResourceService.GetString("EditPage_GifDialog_SoundTimingNote"),
                        Classes = { "lpb-body-compact" },
                        TextWrapping = TextWrapping.Wrap
                    },
                    new TextBlock
                    {
                        Text = ResourceService.GetString("EditPage_GifDialog_ResolutionLabel"),
                        Classes = { "lpb-body-compact" }
                    },
                    resCombo,
                    new TextBlock
                    {
                        Text = ResourceService.GetString(canPreserve
                            ? "EditPage_GifDialog_TimingLabel"
                            : "EditPage_GifDialog_SampleFpsLabel"),
                        Classes = { "lpb-body-compact" }
                    },
                    timingCombo,
                    durationInfo,
                    new TextBlock
                    {
                        Text = ResourceService.GetString("EditPage_GifDialog_LoopingLabel"),
                        Classes = { "lpb-caption" }
                    },
                    loopCombo,
                    ditherCheck
                }
            };

            var dialog = new FAContentDialog
            {
                Title = ResourceService.GetString("EditPage_GifDialog_Title"),
                Content = panel,
                PrimaryButtonText = ResourceService.GetString("EditPage_ExportDialog_ExportBtn"),
                CloseButtonText = ResourceService.GetString("Msg_Cancel"),
                DefaultButton = FAContentDialogButton.Primary
            };

            FAContentDialogResult result = await ShowDialogWithCancellationAsync(dialog, ct);
            if (result != FAContentDialogResult.Primary || ct.IsCancellationRequested)
                return null;

            uint maxDim = (resCombo.SelectedItem as ComboBoxItem)?.Tag is uint d ? d : 720u;
            int timingTag = (timingCombo.SelectedItem as ComboBoxItem)?.Tag is int t ? t : 12;
            bool preserveDurations = timingTag == 0;
            int targetFps = timingTag > 0 ? timingTag : 12;
            bool loopForever = (loopCombo.SelectedItem as ComboBoxItem)?.Tag is bool lf ? lf : true;
            bool dither = ditherCheck.IsChecked ?? true;
            return new EditorGifExportOptions(maxDim, preserveDurations, targetFps, loopForever, dither);
        });
    }

    public Task<EditorBatchFrameExportRequest?> ShowExportAllFramesDialogAsync(
        string defaultFolderName,
        string defaultParentDir,
        int totalFrames,
        int activeFrames = 0,
        int selectedFrames = 0,
        bool hasEdits = false,
        bool hasSelection = false,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult<EditorBatchFrameExportRequest?>(null);

        string safeDefaultParent = string.IsNullOrWhiteSpace(defaultParentDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
            : defaultParentDir;
        string safeDefaultFolder = string.IsNullOrWhiteSpace(defaultFolderName)
            ? "frames"
            : defaultFolderName;
        int safeTotalFrames = Math.Max(0, totalFrames);
        int safeActiveFrames = Math.Max(0, activeFrames);
        int safeSelectedFrames = Math.Max(0, selectedFrames);
        bool includeSelectedOption = safeSelectedFrames >= 2 || (hasSelection && safeSelectedFrames > 0);

        return UiDispatcher.Instance.InvokeAsync<EditorBatchFrameExportRequest?>(async () =>
        {
            if (ct.IsCancellationRequested)
                return null;

            var pathBox = new TextBox
            {
                Text = safeDefaultParent,
                PlaceholderText = safeDefaultParent
            };

            string browseTip = ResourceService.GetString("EditPage_ExportDialog_BrowseTip");
            var browseBtn = new Button
            {
                Content = "...",
                Width = 34,
                Height = 30,
                Classes = { "lpb-btn" }
            };
            ToolTip.SetTip(browseBtn, browseTip);
            AutomationProperties.SetName(browseBtn, ResourceService.GetString("EditPage_ExportDialog_BrowseBtn"));
            browseBtn.Click += async (_, _) =>
            {
                try
                {
                    string? picked = await _filePickerService.PickFolderAsync(browseTip);
                    if (!string.IsNullOrWhiteSpace(picked))
                        pathBox.Text = picked;
                }
                catch (Exception ex)
                {
                    LogService.Warn($"Browse export folder failed: {ex.Message}", source: LogSource.UI);
                }
            };

            var pathRow = new Grid
            {
                ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"),
                ColumnSpacing = 6
            };
            Grid.SetColumn(pathBox, 0);
            Grid.SetColumn(browseBtn, 1);
            pathRow.Children.Add(pathBox);
            pathRow.Children.Add(browseBtn);

            var folderNameBox = new TextBox
            {
                Text = safeDefaultFolder,
                PlaceholderText = safeDefaultFolder
            };

            var scopeCombo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            if (includeSelectedOption)
            {
                scopeCombo.Items.Add(new ComboBoxItem
                {
                    Content = ResourceService.Format("EditPage_ExportDialog_ScopeSelectedFmt", safeSelectedFrames),
                    Tag = EditorBatchFrameExportScope.SelectedFrames
                });
            }
            scopeCombo.Items.Add(new ComboBoxItem
            {
                Content = hasEdits && safeActiveFrames > 0
                    ? ResourceService.Format("EditPage_ExportDialog_ScopeActiveCountFmt", safeActiveFrames)
                    : ResourceService.GetString("EditPage_ExportDialog_ScopeActive"),
                Tag = EditorBatchFrameExportScope.ActiveEditedFrames
            });
            scopeCombo.Items.Add(new ComboBoxItem
            {
                Content = ResourceService.Format("EditPage_ExportDialog_ScopeAllRawFmt", safeTotalFrames),
                Tag = EditorBatchFrameExportScope.AllRawFrames
            });
            scopeCombo.SelectedIndex = 0;

            var formatCombo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                SelectedIndex = 0,
                Items =
                {
                    new ComboBoxItem { Content = "JPEG (.jpg)", Tag = ".jpg" },
                    new ComboBoxItem { Content = "HEIC (.heic)", Tag = ".heic" }
                }
            };

            var panel = new StackPanel
            {
                Spacing = 10,
                Width = 400,
                Children =
                {
                    new TextBlock
                    {
                        Text = ResourceService.GetString("EditPage_ExportDialog_BatchDescription"),
                        Classes = { "lpb-body-compact" },
                        TextWrapping = TextWrapping.Wrap
                    },
                    new TextBlock
                    {
                        Text = ResourceService.GetString("EditPage_ExportDialog_FolderPathLabel"),
                        Classes = { "lpb-body-compact" }
                    },
                    pathRow,
                    new TextBlock
                    {
                        Text = ResourceService.GetString("EditPage_ExportDialog_FolderNameLabel"),
                        Classes = { "lpb-body-compact" }
                    },
                    folderNameBox,
                    new TextBlock
                    {
                        Text = ResourceService.GetString("EditPage_ExportDialog_ScopeLabel"),
                        Classes = { "lpb-body-compact" }
                    },
                    scopeCombo,
                    new TextBlock
                    {
                        Text = ResourceService.GetString("EditPage_ExportDialog_FormatLabel"),
                        Classes = { "lpb-body-compact" }
                    },
                    formatCombo
                }
            };

            var dialog = new FAContentDialog
            {
                Title = ResourceService.GetString("EditPage_ExportDialog_Title"),
                Content = panel,
                PrimaryButtonText = ResourceService.GetString("EditPage_ExportDialog_ExportBtn"),
                CloseButtonText = ResourceService.GetString("Msg_Cancel"),
                DefaultButton = FAContentDialogButton.Primary
            };

            FAContentDialogResult result = await ShowDialogWithCancellationAsync(dialog, ct);
            if (result != FAContentDialogResult.Primary || ct.IsCancellationRequested)
                return null;

            string parent = (pathBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(parent) || !Path.IsPathRooted(parent))
                parent = safeDefaultParent;

            string folder = (folderNameBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(folder))
                folder = safeDefaultFolder;

            string ext = (formatCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? ".jpg";
            EditorBatchFrameExportScope chosenScope =
                (scopeCombo.SelectedItem as ComboBoxItem)?.Tag is EditorBatchFrameExportScope scope
                    ? scope
                    : EditorBatchFrameExportScope.ActiveEditedFrames;

            return new EditorBatchFrameExportRequest(parent, folder, ext, chosenScope, IncludeMetadata: true);
        });
    }

    public Task<IReadOnlyList<string>?> ShowFrameInsertionOrderDialogAsync(
        IReadOnlyList<string> paths,
        CancellationToken ct = default)
    {
        if (paths == null || paths.Count == 0 || ct.IsCancellationRequested)
            return Task.FromResult<IReadOnlyList<string>?>(null);

        string[] order = paths.ToArray();

        return UiDispatcher.Instance.InvokeAsync<IReadOnlyList<string>?>(async () =>
        {
            if (ct.IsCancellationRequested)
                return null;

            var list = new ListBox { Height = 200 };
            var up = new Button
            {
                Content = ResourceService.GetString("EditPage_FrameOrderDialog_MoveUp"),
                Classes = { "lpb-btn" }
            };
            var down = new Button
            {
                Content = ResourceService.GetString("EditPage_FrameOrderDialog_MoveDown"),
                Classes = { "lpb-btn" }
            };
            var reverse = new Button
            {
                Content = ResourceService.GetString("EditPage_FrameOrderDialog_Reverse"),
                Classes = { "lpb-btn" }
            };

            void UpdateButtons(int selected)
            {
                up.IsEnabled = selected > 0;
                down.IsEnabled = selected >= 0 && selected < order.Length - 1;
                reverse.IsEnabled = order.Length > 1;
            }

            void Refresh(int selected)
            {
                list.ItemsSource = order
                    .Select((path, index) => $"{index + 1}. {Path.GetFileName(path)}")
                    .ToArray();
                int clamped = order.Length > 0 ? Math.Clamp(selected, 0, order.Length - 1) : -1;
                list.SelectedIndex = clamped;
                UpdateButtons(clamped);
            }

            void Move(int delta)
            {
                int from = list.SelectedIndex;
                int to = from + delta;
                if (from < 0 || to < 0 || to >= order.Length)
                    return;
                (order[from], order[to]) = (order[to], order[from]);
                Refresh(to);
            }

            list.SelectionChanged += (_, _) => UpdateButtons(list.SelectedIndex);
            up.Click += (_, _) => Move(-1);
            down.Click += (_, _) => Move(1);
            reverse.Click += (_, _) =>
            {
                int selected = list.SelectedIndex;
                Array.Reverse(order);
                Refresh(selected < 0 ? 0 : order.Length - 1 - selected);
            };
            Refresh(0);

            var dialog = new FAContentDialog
            {
                Title = ResourceService.GetString("EditPage_FrameOrderDialog_Title"),
                PrimaryButtonText = ResourceService.GetString("EditPage_FrameOrderDialog_InsertBtn"),
                CloseButtonText = ResourceService.GetString("Msg_Cancel"),
                DefaultButton = FAContentDialogButton.Primary,
                Content = new StackPanel
                {
                    MinWidth = 320,
                    Spacing = 8,
                    Children =
                    {
                        list,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 6,
                            Children = { up, down, reverse }
                        }
                    }
                }
            };

            FAContentDialogResult result = await ShowDialogWithCancellationAsync(dialog, ct);
            if (result != FAContentDialogResult.Primary || ct.IsCancellationRequested)
                return null;

            return order;
        });
    }

    public Task<int?> ShowCandidatePickerDialogAsync(
        IReadOnlyList<EditorCandidateOption> candidates,
        CancellationToken ct = default)
    {
        if (candidates == null || candidates.Count == 0 || ct.IsCancellationRequested)
            return Task.FromResult<int?>(null);

        EditorCandidateOption[] items = candidates.ToArray();

        return UiDispatcher.Instance.InvokeAsync<int?>(async () =>
        {
            if (ct.IsCancellationRequested)
                return null;

            var combo = new ComboBox
            {
                ItemsSource = items
                    .Select(c => string.IsNullOrWhiteSpace(c.Detail)
                        ? c.DisplayName
                        : $"{c.DisplayName} — {c.Detail}")
                    .ToArray(),
                SelectedIndex = 0,
                MinWidth = 280,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };

            var dialog = new FAContentDialog
            {
                Title = ResourceService.GetString("EditPage_CandidateDialog_Title"),
                Content = combo,
                PrimaryButtonText = ResourceService.GetString("EditPage_CandidateDialog_OpenBtn"),
                CloseButtonText = ResourceService.GetString("Msg_Cancel"),
                DefaultButton = FAContentDialogButton.Primary
            };

            FAContentDialogResult result = await ShowDialogWithCancellationAsync(dialog, ct);
            if (result != FAContentDialogResult.Primary || ct.IsCancellationRequested)
                return null;

            int selected = combo.SelectedIndex;
            return selected >= 0 && selected < items.Length ? items[selected].Index : (int?)null;
        });
    }

    public Task<bool> ConfirmDiscardUnsavedDraftAsync(
        int pendingChangeCount,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult(false);

        return UiDispatcher.Instance.InvokeAsync<bool>(async () =>
        {
            if (ct.IsCancellationRequested)
                return false;

            string message = pendingChangeCount > 0
                ? ResourceService.Format("EditPage_DiscardDraftDialog_MessageCountFmt", pendingChangeCount)
                : ResourceService.GetString("EditPage_DiscardDraftDialog_Message");

            var dialog = new FAContentDialog
            {
                Title = ResourceService.GetString("EditPage_DiscardDraftDialog_Title"),
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    Classes = { "lpb-body" },
                    MaxWidth = 460
                },
                PrimaryButtonText = ResourceService.GetString("EditPage_UnsavedDraftDiscardBtn"),
                CloseButtonText = ResourceService.GetString("Msg_Cancel"),
                DefaultButton = FAContentDialogButton.Primary
            };

            FAContentDialogResult result = await ShowDialogWithCancellationAsync(dialog, ct);
            return !ct.IsCancellationRequested && result == FAContentDialogResult.Primary;
        });
    }

    public Task<bool> ConfirmResetTimelineAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult(false);

        return UiDispatcher.Instance.InvokeAsync<bool>(async () =>
        {
            if (ct.IsCancellationRequested)
                return false;

            var dialog = new FAContentDialog
            {
                Title = ResourceService.GetString("EditPage_ResetTimelineDialog_Title"),
                Content = new TextBlock
                {
                    Text = ResourceService.GetString("EditPage_ResetTimelineDialog_Message"),
                    TextWrapping = TextWrapping.Wrap,
                    Classes = { "lpb-body" },
                    MaxWidth = 460
                },
                PrimaryButtonText = ResourceService.GetString("Msg_Confirm"),
                CloseButtonText = ResourceService.GetString("Msg_Cancel"),
                DefaultButton = FAContentDialogButton.Primary
            };

            FAContentDialogResult result = await ShowDialogWithCancellationAsync(dialog, ct);
            return !ct.IsCancellationRequested && result == FAContentDialogResult.Primary;
        });
    }

    public Task<long?> ShowInsertDurationDialogAsync(
        long defaultDurationUs,
        long minDurationUs,
        long maxDurationUs,
        string? title = null,
        string? description = null,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult<long?>(null);

        long safeMinUs = Math.Max(10_000L, minDurationUs);
        long safeMaxUs = Math.Max(safeMinUs, maxDurationUs);
        long safeDefaultUs = Math.Clamp(defaultDurationUs, safeMinUs, safeMaxUs);

        decimal minSec = Math.Max(0.01m, Math.Round((decimal)safeMinUs / 1_000_000m, 2));
        decimal maxSec = Math.Max(minSec, Math.Round((decimal)safeMaxUs / 1_000_000m, 2));
        decimal defaultSec = Math.Clamp(Math.Round((decimal)safeDefaultUs / 1_000_000m, 2), minSec, maxSec);

        return UiDispatcher.Instance.InvokeAsync<long?>(async () =>
        {
            if (ct.IsCancellationRequested)
                return null;

            var durationInput = new NumericUpDown
            {
                Minimum = minSec,
                Maximum = maxSec,
                Increment = 0.10m,
                FormatString = "0.00",
                Value = defaultSec,
                Width = 140
            };

            var unitText = new TextBlock
            {
                Text = ResourceService.Format("EditPage_InsertDurationDialog_RangeFmt", minSec, maxSec),
                VerticalAlignment = VerticalAlignment.Center,
                Classes = { "lpb-body-compact" }
            };

            var inputRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { durationInput, unitText }
            };

            var presetsRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6
            };
            foreach (decimal preset in new[] { 0.20m, 0.50m, 1.00m, 2.00m })
            {
                if (preset < minSec || preset > maxSec)
                    continue;

                var btn = new Button
                {
                    Content = string.Create(CultureInfo.InvariantCulture, $"{preset:0.0}s"),
                    Height = 26,
                    MinHeight = 26,
                    Padding = new Thickness(10, 0),
                    Classes = { "lpb-btn" }
                };
                decimal captured = preset;
                btn.Click += (_, _) => durationInput.Value = captured;
                presetsRow.Children.Add(btn);
            }

            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(description)
                    ? ResourceService.GetString("EditPage_InsertDurationDialog_Description")
                    : description,
                TextWrapping = TextWrapping.Wrap,
                Classes = { "lpb-body-compact" }
            });
            body.Children.Add(inputRow);
            if (presetsRow.Children.Count > 0)
                body.Children.Add(presetsRow);

            var dialog = new FAContentDialog
            {
                Title = string.IsNullOrWhiteSpace(title)
                    ? ResourceService.GetString("EditPage_InsertDurationDialog_Title")
                    : title,
                Content = body,
                PrimaryButtonText = ResourceService.GetString("EditPage_InsertDurationDialog_ConfirmBtn"),
                CloseButtonText = ResourceService.GetString("Msg_Cancel"),
                DefaultButton = FAContentDialogButton.Primary
            };

            FAContentDialogResult result = await ShowDialogWithCancellationAsync(dialog, ct);
            if (result != FAContentDialogResult.Primary || ct.IsCancellationRequested)
                return null;

            decimal chosen = Math.Clamp(durationInput.Value ?? defaultSec, minSec, maxSec);
            long chosenUs = (long)Math.Round(chosen * 1_000_000m);
            return Math.Clamp(chosenUs, safeMinUs, safeMaxUs);
        });
    }

    private async Task<FAContentDialogResult> ShowDialogWithCancellationAsync(
        FAContentDialog dialog,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return FAContentDialogResult.None;

        void TryHide()
        {
            try { dialog.Hide(); }
            catch
            {
                // Dialog may not be open yet or may already be closed.
            }
        }

        if (ct.CanBeCanceled)
        {
            dialog.Opened += (_, _) =>
            {
                if (ct.IsCancellationRequested)
                    TryHide();
            };
        }

        using CancellationTokenRegistration reg = ct.CanBeCanceled
            ? ct.Register(() => UiDispatcher.Instance.Post(TryHide))
            : default;

        FAContentDialogResult result = await _dialogService.ShowCustomAsync(dialog);
        return ct.IsCancellationRequested ? FAContentDialogResult.None : result;
    }
}
