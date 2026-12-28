using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using LivePhotoBox.Models;

namespace LivePhotoBox.Controls.Batch;

public partial class BatchStatusFooter : UserControl
{
    public static readonly StyledProperty<double> ProgressValueProperty =
        AvaloniaProperty.Register<BatchStatusFooter, double>(nameof(ProgressValue));

    public static readonly StyledProperty<bool> IsIndeterminateProperty =
        AvaloniaProperty.Register<BatchStatusFooter, bool>(nameof(IsIndeterminate));

    public static readonly StyledProperty<ProgressBarState> ProgressBarStateProperty =
        AvaloniaProperty.Register<BatchStatusFooter, ProgressBarState>(nameof(ProgressBarState), ProgressBarState.Idle);

    public static readonly StyledProperty<string> StatusTextProperty =
        AvaloniaProperty.Register<BatchStatusFooter, string>(nameof(StatusText), string.Empty);

    public static readonly StyledProperty<string> ElapsedTimeTextProperty =
        AvaloniaProperty.Register<BatchStatusFooter, string>(nameof(ElapsedTimeText), string.Empty);

    public static readonly StyledProperty<int> TotalCountProperty =
        AvaloniaProperty.Register<BatchStatusFooter, int>(nameof(TotalCount));

    public static readonly StyledProperty<bool> ShowTotalProperty =
        AvaloniaProperty.Register<BatchStatusFooter, bool>(nameof(ShowTotal));

    public static readonly StyledProperty<int> SuccessCountProperty =
        AvaloniaProperty.Register<BatchStatusFooter, int>(nameof(SuccessCount));

    public static readonly StyledProperty<bool> ShowSuccessProperty =
        AvaloniaProperty.Register<BatchStatusFooter, bool>(nameof(ShowSuccess));

    public static readonly StyledProperty<int> FailedCountProperty =
        AvaloniaProperty.Register<BatchStatusFooter, int>(nameof(FailedCount));

    public static readonly StyledProperty<bool> ShowFailedProperty =
        AvaloniaProperty.Register<BatchStatusFooter, bool>(nameof(ShowFailed));

    public static readonly StyledProperty<int> PendingCountProperty =
        AvaloniaProperty.Register<BatchStatusFooter, int>(nameof(PendingCount));

    public static readonly StyledProperty<bool> ShowUnprocessedProperty =
        AvaloniaProperty.Register<BatchStatusFooter, bool>(nameof(ShowUnprocessed));

    public static readonly StyledProperty<int> CancelledCountProperty =
        AvaloniaProperty.Register<BatchStatusFooter, int>(nameof(CancelledCount));

    public static readonly StyledProperty<bool> ShowCancelledProperty =
        AvaloniaProperty.Register<BatchStatusFooter, bool>(nameof(ShowCancelled));

    public static readonly StyledProperty<bool> ShowProblematicItemsActionProperty =
        AvaloniaProperty.Register<BatchStatusFooter, bool>(nameof(ShowProblematicItemsAction));

    public static readonly StyledProperty<ICommand?> ViewProblematicItemsCommandProperty =
        AvaloniaProperty.Register<BatchStatusFooter, ICommand?>(nameof(ViewProblematicItemsCommand));

    public double ProgressValue { get => GetValue(ProgressValueProperty); set => SetValue(ProgressValueProperty, value); }
    public bool IsIndeterminate { get => GetValue(IsIndeterminateProperty); set => SetValue(IsIndeterminateProperty, value); }
    public ProgressBarState ProgressBarState { get => GetValue(ProgressBarStateProperty); set => SetValue(ProgressBarStateProperty, value); }
    public string StatusText { get => GetValue(StatusTextProperty); set => SetValue(StatusTextProperty, value); }
    public string ElapsedTimeText { get => GetValue(ElapsedTimeTextProperty); set => SetValue(ElapsedTimeTextProperty, value); }
    public int TotalCount { get => GetValue(TotalCountProperty); set => SetValue(TotalCountProperty, value); }
    public bool ShowTotal { get => GetValue(ShowTotalProperty); set => SetValue(ShowTotalProperty, value); }
    public int SuccessCount { get => GetValue(SuccessCountProperty); set => SetValue(SuccessCountProperty, value); }
    public bool ShowSuccess { get => GetValue(ShowSuccessProperty); set => SetValue(ShowSuccessProperty, value); }
    public int FailedCount { get => GetValue(FailedCountProperty); set => SetValue(FailedCountProperty, value); }
    public bool ShowFailed { get => GetValue(ShowFailedProperty); set => SetValue(ShowFailedProperty, value); }
    public int PendingCount { get => GetValue(PendingCountProperty); set => SetValue(PendingCountProperty, value); }
    public bool ShowUnprocessed { get => GetValue(ShowUnprocessedProperty); set => SetValue(ShowUnprocessedProperty, value); }
    public int CancelledCount { get => GetValue(CancelledCountProperty); set => SetValue(CancelledCountProperty, value); }
    public bool ShowCancelled { get => GetValue(ShowCancelledProperty); set => SetValue(ShowCancelledProperty, value); }
    public bool ShowProblematicItemsAction { get => GetValue(ShowProblematicItemsActionProperty); set => SetValue(ShowProblematicItemsActionProperty, value); }
    public ICommand? ViewProblematicItemsCommand { get => GetValue(ViewProblematicItemsCommandProperty); set => SetValue(ViewProblematicItemsCommandProperty, value); }

    static BatchStatusFooter()
    {
        ProgressValueProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.FooterProgressBar != null) c.FooterProgressBar.Value = e.GetNewValue<double>();
        });
        IsIndeterminateProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.FooterProgressBar != null) c.FooterProgressBar.IsIndeterminate = e.GetNewValue<bool>();
        });
        ProgressBarStateProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.FooterProgressBar != null) c.FooterProgressBar.Foreground = BatchVisualSemantics.ProgressBrush(e.GetNewValue<ProgressBarState>());
        });
        StatusTextProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.StatusTextBlock != null) c.StatusTextBlock.Text = e.GetNewValue<string>() ?? string.Empty;
        });
        ElapsedTimeTextProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.ElapsedTextBlock != null) c.ElapsedTextBlock.Text = e.GetNewValue<string>() ?? string.Empty;
        });
        TotalCountProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.TotalCountText != null) c.TotalCountText.Text = e.GetNewValue<int>().ToString();
        });
        ShowTotalProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.TotalPanel != null) c.TotalPanel.IsVisible = e.GetNewValue<bool>();
        });
        SuccessCountProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.SuccessCountText != null) c.SuccessCountText.Text = e.GetNewValue<int>().ToString();
        });
        ShowSuccessProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.SuccessPanel != null) c.SuccessPanel.IsVisible = e.GetNewValue<bool>();
        });
        FailedCountProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.FailedCountText != null) c.FailedCountText.Text = e.GetNewValue<int>().ToString();
        });
        ShowFailedProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.FailedPanel != null) c.FailedPanel.IsVisible = e.GetNewValue<bool>();
        });
        PendingCountProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.PendingCountText != null) c.PendingCountText.Text = e.GetNewValue<int>().ToString();
        });
        ShowUnprocessedProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.UnprocessedPanel != null) c.UnprocessedPanel.IsVisible = e.GetNewValue<bool>();
        });
        CancelledCountProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.CancelledCountText != null) c.CancelledCountText.Text = e.GetNewValue<int>().ToString();
        });
        ShowCancelledProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.CancelledPanel != null) c.CancelledPanel.IsVisible = e.GetNewValue<bool>();
        });
        ShowProblematicItemsActionProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.ViewIssuesButton != null) c.ViewIssuesButton.IsVisible = e.GetNewValue<bool>();
        });
        ViewProblematicItemsCommandProperty.Changed.AddClassHandler<BatchStatusFooter>((c, e) =>
        {
            if (c.ViewIssuesButton != null) c.ViewIssuesButton.Command = e.GetNewValue<ICommand?>();
        });
    }

    public BatchStatusFooter()
    {
        InitializeComponent();
        SyncVisuals();
    }

    private void SyncVisuals()
    {
        if (FooterProgressBar == null) return;

        FooterProgressBar.Value = ProgressValue;
        FooterProgressBar.IsIndeterminate = IsIndeterminate;
        FooterProgressBar.Foreground = BatchVisualSemantics.ProgressBrush(ProgressBarState);

        StatusTextBlock.Text = StatusText;
        ElapsedTextBlock.Text = ElapsedTimeText;

        TotalPanel.IsVisible = ShowTotal;
        TotalCountText.Text = TotalCount.ToString();

        SuccessPanel.IsVisible = ShowSuccess;
        SuccessCountText.Text = SuccessCount.ToString();

        FailedPanel.IsVisible = ShowFailed;
        FailedCountText.Text = FailedCount.ToString();

        UnprocessedPanel.IsVisible = ShowUnprocessed;
        PendingCountText.Text = PendingCount.ToString();

        CancelledPanel.IsVisible = ShowCancelled;
        CancelledCountText.Text = CancelledCount.ToString();

        ViewIssuesButton.IsVisible = ShowProblematicItemsAction;
        ViewIssuesButton.Command = ViewProblematicItemsCommand;
    }
}
