using System.Windows.Input;
using LivePhotoBox.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LivePhotoBox.Controls.Batch
{
    /// <summary>
    /// 批处理页面共享底部状态栏（供 MergePage / SplitPage / RepairPage 统一复用）。
    /// 使用等宽数字与 Tight 行盒避免处理过程中数值横向抖动及中文字体视觉下移。
    /// </summary>
    public sealed partial class BatchStatusFooter : UserControl
    {
        public BatchStatusFooter()
        {
            InitializeComponent();
        }

        public static readonly DependencyProperty FooterCornerRadiusProperty =
            DependencyProperty.Register(nameof(FooterCornerRadius), typeof(CornerRadius), typeof(BatchStatusFooter), new PropertyMetadata(new CornerRadius(4)));

        public CornerRadius FooterCornerRadius
        {
            get => (CornerRadius)GetValue(FooterCornerRadiusProperty);
            set => SetValue(FooterCornerRadiusProperty, value);
        }

        public static readonly DependencyProperty ProgressValueProperty =
            DependencyProperty.Register(nameof(ProgressValue), typeof(double), typeof(BatchStatusFooter), new PropertyMetadata(0d));

        public double ProgressValue
        {
            get => (double)GetValue(ProgressValueProperty);
            set => SetValue(ProgressValueProperty, value);
        }

        public static readonly DependencyProperty IsIndeterminateProperty =
            DependencyProperty.Register(nameof(IsIndeterminate), typeof(bool), typeof(BatchStatusFooter), new PropertyMetadata(false));

        public bool IsIndeterminate
        {
            get => (bool)GetValue(IsIndeterminateProperty);
            set => SetValue(IsIndeterminateProperty, value);
        }

        public static readonly DependencyProperty ProgressBarStateProperty =
            DependencyProperty.Register(nameof(ProgressBarState), typeof(ProgressBarState), typeof(BatchStatusFooter), new PropertyMetadata(ProgressBarState.Idle));

        public ProgressBarState ProgressBarState
        {
            get => (ProgressBarState)GetValue(ProgressBarStateProperty);
            set => SetValue(ProgressBarStateProperty, value);
        }

        public static readonly DependencyProperty StatusTextProperty =
            DependencyProperty.Register(nameof(StatusText), typeof(string), typeof(BatchStatusFooter), new PropertyMetadata(string.Empty));

        public string StatusText
        {
            get => (string)GetValue(StatusTextProperty);
            set => SetValue(StatusTextProperty, value);
        }

        public static readonly DependencyProperty TotalCountProperty =
            DependencyProperty.Register(nameof(TotalCount), typeof(int), typeof(BatchStatusFooter), new PropertyMetadata(0));

        public int TotalCount
        {
            get => (int)GetValue(TotalCountProperty);
            set => SetValue(TotalCountProperty, value);
        }

        public static readonly DependencyProperty TotalVisibleProperty =
            DependencyProperty.Register(nameof(TotalVisible), typeof(Visibility), typeof(BatchStatusFooter), new PropertyMetadata(Visibility.Collapsed));

        public Visibility TotalVisible
        {
            get => (Visibility)GetValue(TotalVisibleProperty);
            set => SetValue(TotalVisibleProperty, value);
        }

        public static readonly DependencyProperty SuccessCountProperty =
            DependencyProperty.Register(nameof(SuccessCount), typeof(int), typeof(BatchStatusFooter), new PropertyMetadata(0));

        public int SuccessCount
        {
            get => (int)GetValue(SuccessCountProperty);
            set => SetValue(SuccessCountProperty, value);
        }

        public static readonly DependencyProperty SuccessVisibleProperty =
            DependencyProperty.Register(nameof(SuccessVisible), typeof(Visibility), typeof(BatchStatusFooter), new PropertyMetadata(Visibility.Collapsed));

        public Visibility SuccessVisible
        {
            get => (Visibility)GetValue(SuccessVisibleProperty);
            set => SetValue(SuccessVisibleProperty, value);
        }

        public static readonly DependencyProperty WarningCountProperty =
            DependencyProperty.Register(nameof(WarningCount), typeof(int), typeof(BatchStatusFooter), new PropertyMetadata(0));

        public int WarningCount
        {
            get => (int)GetValue(WarningCountProperty);
            set => SetValue(WarningCountProperty, value);
        }

        public static readonly DependencyProperty WarningVisibleProperty =
            DependencyProperty.Register(nameof(WarningVisible), typeof(Visibility), typeof(BatchStatusFooter), new PropertyMetadata(Visibility.Collapsed));

        public Visibility WarningVisible
        {
            get => (Visibility)GetValue(WarningVisibleProperty);
            set => SetValue(WarningVisibleProperty, value);
        }

        public static readonly DependencyProperty FailedCountProperty =
            DependencyProperty.Register(nameof(FailedCount), typeof(int), typeof(BatchStatusFooter), new PropertyMetadata(0));

        public int FailedCount
        {
            get => (int)GetValue(FailedCountProperty);
            set => SetValue(FailedCountProperty, value);
        }

        public static readonly DependencyProperty FailedVisibleProperty =
            DependencyProperty.Register(nameof(FailedVisible), typeof(Visibility), typeof(BatchStatusFooter), new PropertyMetadata(Visibility.Collapsed));

        public Visibility FailedVisible
        {
            get => (Visibility)GetValue(FailedVisibleProperty);
            set => SetValue(FailedVisibleProperty, value);
        }

        public static readonly DependencyProperty PendingCountProperty =
            DependencyProperty.Register(nameof(PendingCount), typeof(int), typeof(BatchStatusFooter), new PropertyMetadata(0));

        public int PendingCount
        {
            get => (int)GetValue(PendingCountProperty);
            set => SetValue(PendingCountProperty, value);
        }

        public static readonly DependencyProperty UnprocessedVisibleProperty =
            DependencyProperty.Register(nameof(UnprocessedVisible), typeof(Visibility), typeof(BatchStatusFooter), new PropertyMetadata(Visibility.Collapsed));

        public Visibility UnprocessedVisible
        {
            get => (Visibility)GetValue(UnprocessedVisibleProperty);
            set => SetValue(UnprocessedVisibleProperty, value);
        }

        public static readonly DependencyProperty CancelledCountProperty =
            DependencyProperty.Register(nameof(CancelledCount), typeof(int), typeof(BatchStatusFooter), new PropertyMetadata(0));

        public int CancelledCount
        {
            get => (int)GetValue(CancelledCountProperty);
            set => SetValue(CancelledCountProperty, value);
        }

        public static readonly DependencyProperty CancelledVisibleProperty =
            DependencyProperty.Register(nameof(CancelledVisible), typeof(Visibility), typeof(BatchStatusFooter), new PropertyMetadata(Visibility.Collapsed));

        public Visibility CancelledVisible
        {
            get => (Visibility)GetValue(CancelledVisibleProperty);
            set => SetValue(CancelledVisibleProperty, value);
        }

        public static readonly DependencyProperty ProblematicItemsActionVisibleProperty =
            DependencyProperty.Register(nameof(ProblematicItemsActionVisible), typeof(Visibility), typeof(BatchStatusFooter), new PropertyMetadata(Visibility.Collapsed));

        public Visibility ProblematicItemsActionVisible
        {
            get => (Visibility)GetValue(ProblematicItemsActionVisibleProperty);
            set => SetValue(ProblematicItemsActionVisibleProperty, value);
        }

        public static readonly DependencyProperty ViewProblematicItemsCommandProperty =
            DependencyProperty.Register(nameof(ViewProblematicItemsCommand), typeof(ICommand), typeof(BatchStatusFooter), new PropertyMetadata(null));

        public ICommand? ViewProblematicItemsCommand
        {
            get => (ICommand?)GetValue(ViewProblematicItemsCommandProperty);
            set => SetValue(ViewProblematicItemsCommandProperty, value);
        }

        public static readonly DependencyProperty ElapsedTimeTextProperty =
            DependencyProperty.Register(nameof(ElapsedTimeText), typeof(string), typeof(BatchStatusFooter), new PropertyMetadata(string.Empty));

        public string ElapsedTimeText
        {
            get => (string)GetValue(ElapsedTimeTextProperty);
            set => SetValue(ElapsedTimeTextProperty, value);
        }
    }
}
