using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using LivePhotoBox.Avalonia.Models;
using LivePhotoBox.Models;

namespace LivePhotoBox.Avalonia.Controls.Batch;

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
        ProgressValueProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        IsIndeterminateProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        ProgressBarStateProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        StatusTextProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        ElapsedTimeTextProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        TotalCountProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        ShowTotalProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        SuccessCountProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        ShowSuccessProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        FailedCountProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        ShowFailedProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        PendingCountProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        ShowUnprocessedProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        CancelledCountProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        ShowCancelledProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        ShowProblematicItemsActionProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
        ViewProblematicItemsCommandProperty.Changed.AddClassHandler<BatchStatusFooter>((c, _) => c.SyncVisuals());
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
