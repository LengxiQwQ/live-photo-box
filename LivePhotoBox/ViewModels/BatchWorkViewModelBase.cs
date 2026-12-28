using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using FluentIcons.Common;
using LivePhotoBox.Services;
using LivePhotoBox.Collections;
using LivePhotoBox.Models;

namespace LivePhotoBox.ViewModels;

/// <summary>
/// Zero-WinUI abstract base ViewModel for batch workbenches (Split / Merge / Repair).
/// Encapsulates ScanRequestQueue, throttled progress mailbox, pause/resume/cancel lifecycle,
/// shutdown work leases, and semantic state properties without any WinUI framework dependencies.
/// </summary>
public abstract partial class BatchWorkViewModelBase : ObservableObject
{
    private const string CrashLogLanguageTag = "en-US";
    private const long ScanClickDebounceMs = 200;

    protected readonly IUiDispatcher UiDispatcher;
    protected readonly IDialogService DialogService;
    protected readonly INotificationService NotificationService;
    protected readonly IFilePickerService FilePickerService;

    private readonly DispatcherTimer _scanElapsedTimer;
    private readonly DispatcherTimer _scanProgressTimer;

    protected readonly Stopwatch ScanStopwatch = new();
    protected readonly ManualResetEventSlim PauseEvent = new(true);

    private readonly ScanRequestQueue _scanRequests = new();
    private LatestValueProgress<WorkProgressSnapshot>? _scanProgressMailbox;

    private int _scanSessionVersion;
    private int _scanTotal;
    private int _scanProcessed;
    private ScanWorkStage _scanStage = ScanWorkStage.Enumerating;
    private bool _scanPresentationPending;

    private bool _pauseRequested;
    private bool _resumeRequested;
    protected bool _isPausing;
    protected bool _cancelledByUser;
    protected bool _scanCancelledByUser;
    protected bool _isCleaningUp;
    protected int _activeWorkerCount;
    private long _lastScanClickTimestamp;

    protected CancellationTokenSource? _scanCancellationTokenSource;
    private CancellationTokenSource? _cancellationTokenSource;
    private WorkLifetime.Lease? _scanLease;
    private WorkLifetime.Lease? _runLease;

    protected BatchWorkViewModelBase(
        IUiDispatcher? uiDispatcher = null,
        IDialogService? dialogService = null,
        INotificationService? notificationService = null,
        IFilePickerService? filePickerService = null)
    {
        UiDispatcher = uiDispatcher ?? Services.UiDispatcher.Instance;
        DialogService = dialogService ?? Services.DialogService.Instance;
        NotificationService = notificationService ?? Services.NotificationService.Instance;
        FilePickerService = filePickerService ?? Services.FilePickerService.Instance;

        _scanElapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _scanElapsedTimer.Tick += (_, _) => OnPropertyChanged("ElapsedTimeText");

        _scanProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _scanProgressTimer.Tick += (_, _) =>
        {
            if (IsScanning && !_isCleaningUp)
                FlushPendingScanProgress();
        };

        BatchWorkCoordinator.Instance.Register(this);
    }

    public event EventHandler<string>? RequestNavigateToTag;
    public event EventHandler? StatusChanged;
    public event Func<CancellationToken, Task>? ScanPresentationRequested;
    public event EventHandler? ScanSessionStarting;
    public event EventHandler? ScanResultsFinalizing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProcessingAllowed))]
    [NotifyPropertyChangedFor(nameof(ActionBtnText))]
    [NotifyPropertyChangedFor(nameof(IsNotProcessing))]
    [NotifyPropertyChangedFor(nameof(CanEditInputConfiguration))]
    [NotifyPropertyChangedFor(nameof(CanChangeInputDirectory))]
    [NotifyPropertyChangedFor(nameof(CanEditOutputConfiguration))]
    [NotifyPropertyChangedFor(nameof(SecondaryBtnText))]
    [NotifyPropertyChangedFor(nameof(SecondaryBtnSymbol))]
    private bool _isProcessing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProcessingAllowed))]
    [NotifyPropertyChangedFor(nameof(IsNotScanning))]
    [NotifyPropertyChangedFor(nameof(CanEditInputConfiguration))]
    [NotifyPropertyChangedFor(nameof(CanEditOutputConfiguration))]
    [NotifyPropertyChangedFor(nameof(IsScanIndeterminate))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyQueuePlaceholder))]
    private bool _isScanning;

    public bool ShowEmptyQueuePlaceholder => IsQueueEmpty && !IsScanning;

    partial void OnIsScanningChanged(bool value)
    {
        if (value)
            ProgressBarState = ProgressBarState.Scanning;
        OnScanStateChanged(value);
        NotifyStatusChanged();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SecondaryBtnText))]
    [NotifyPropertyChangedFor(nameof(SecondaryBtnSymbol))]
    private bool _isPaused;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _progressText = "0/0";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyQueuePlaceholder))]
    private bool _isQueueEmpty = true;

    private ProgressBarState _progressBarState = ProgressBarState.Idle;
    public ProgressBarState ProgressBarState
    {
        get => _progressBarState;
        protected set => SetProperty(ref _progressBarState, value);
    }

    private string _actionBtnText = string.Empty;
    public virtual string ActionBtnText
    {
        get => _actionBtnText;
        protected set => SetProperty(ref _actionBtnText, value);
    }

    public bool IsNotProcessing => !IsProcessing;
    public bool IsNotScanning => !IsScanning;
    public bool WasStoppedByUser => _cancelledByUser;

    public bool CanEditInputConfiguration => !BatchWorkCoordinator.Instance.IsClosing && !IsProcessing && !IsScanning;
    public bool CanChangeInputDirectory => !BatchWorkCoordinator.Instance.IsClosing && !IsProcessing;
    public virtual bool CanEditOutputConfiguration => !BatchWorkCoordinator.Instance.IsClosing && !IsProcessing && !IsScanning;
    public virtual bool IsProcessingAllowed => true;

    public bool IsScanIndeterminate =>
        IsScanning && (_scanTotal <= 0 || _scanPresentationPending || _scanStage == ScanWorkStage.PreparingResults);

    private string _status = string.Empty;
    private string _statusForLog = string.Empty;
    public string Status => _status;
    protected string StatusForLog => _statusForLog;

    public string SecondaryBtnText => !IsProcessing
        ? ResourceService.GetString("Btn_ClearList")
        : (_isPausing ? ResourceService.GetString("Btn_Pausing")
            : (IsPaused ? ResourceService.GetString("Btn_Resume") : ResourceService.GetString("Btn_Pause")));

    public Symbol SecondaryBtnSymbol => !IsProcessing
        ? Symbol.Delete
        : (_isPausing || !IsPaused ? Symbol.Pause : Symbol.Play);

    protected string ScanProgressStatusText
    {
        get
        {
            if (_scanPresentationPending)
                return ResourceService.GetString("ScanStage_PresentingResults");
            string stage = ResourceService.GetString("ScanStage_" + _scanStage);
            if (_scanStage == ScanWorkStage.PreparingResults)
                return stage;
            return _scanTotal > 0
                ? ResourceService.Format("ScanStage_WithProgress", stage, (int)(100.0 * _scanProcessed / _scanTotal))
                : stage;
        }
    }

    protected abstract string ProcessingStatusKey { get; }
    protected virtual string ProcessingStatusText => ResourceService.Format(ProcessingStatusKey);

    protected void UpdateIsQueueEmpty(int totalVisibleCount) => IsQueueEmpty = totalVisibleCount == 0;

    protected bool TryGuardScanClick()
    {
        long now = Environment.TickCount64;
        if (now - _lastScanClickTimestamp < ScanClickDebounceMs) return false;
        _lastScanClickTimestamp = now;
        return true;
    }

    protected void SetStatus(string resourceKey, params object[] args)
    {
        _status = ResourceService.Format(resourceKey, args);
        _statusForLog = ResourceService.FormatForLanguage(CrashLogLanguageTag, resourceKey, args);
        NotifyStatusChanged();
    }

    protected void SetDirectStatus(string text)
    {
        _status = text;
        _statusForLog = text;
        NotifyStatusChanged();
    }

    protected void NotifyStatusChanged()
    {
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(SecondaryBtnText));
        OnPropertyChanged(nameof(SecondaryBtnSymbol));
        OnPropertyChanged(nameof(ActionBtnText));
        OnPropertyChanged(nameof(IsProcessingAllowed));
        OnPropertyChanged(nameof(CanEditInputConfiguration));
        OnPropertyChanged(nameof(CanChangeInputDirectory));
        OnPropertyChanged(nameof(CanEditOutputConfiguration));
        OnPropertyChanged("ElapsedTimeText");
        OnPropertyChanged("FooterStatusText");
        OnPropertyChanged(nameof(IsScanIndeterminate));
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    // ── Scan Lifecycle ────────────────────────────────────────────

    protected void BeginScanPresentation()
    {
        FlushPendingScanProgress();
        _scanPresentationPending = true;
        ScanResultsFinalizing?.Invoke(this, EventArgs.Empty);
        NotifyStatusChanged();
    }

    protected Task AwaitScanPresentationAsync(Func<Task> submitLists, CancellationToken token) =>
        ScanCompletionSequence.WaitAsync(submitLists, async presentationToken =>
        {
            if (ScanPresentationRequested is not { } presenters) return;
            foreach (Func<CancellationToken, Task> present in presenters.GetInvocationList())
                await present(presentationToken).ConfigureAwait(true);
        }, token);

    private protected async Task RunScanRequestAsync(bool replace, Func<ScanRequestQueue.Request, Task> execute, bool clearExisting = true)
    {
        if (BatchWorkCoordinator.Instance.IsClosing || _isCleaningUp || IsProcessing) return;
        Task queued = _scanRequests.RunAsync(replace, () =>
        {
            _scanSessionVersion++;
            _scanProgressMailbox = null;
            _scanProgressTimer.Stop();
            _scanElapsedTimer.Stop();
            _scanPresentationPending = false;
            _scanCancelledByUser = false;
            if (clearExisting)
                ResetScanResults();
        }, execute);

        long generation = _scanRequests.Generation;
        IsScanning = _scanRequests.IsBusy;
        try
        {
            await queued.ConfigureAwait(true);
        }
        finally
        {
            if (generation == _scanRequests.Generation && !_scanRequests.IsBusy)
            {
                if (_scanRequests.IsCancelled && _scanCancelledByUser)
                    ClearCancelledScanResults();
                IsScanning = false;
                NotifyStatusChanged();
            }
        }
    }

    protected void BeginScanSession()
    {
        _scanLease = BatchWorkCoordinator.Instance.Work.TryBegin(GetType().Name + ".scan");
        _scanSessionVersion++;
        _scanCancelledByUser = false;
        _scanProcessed = 0;
        _scanTotal = 0;
        _scanStage = ScanWorkStage.Enumerating;
        _scanPresentationPending = false;
        _scanProgressMailbox = null;
        _scanProgressTimer.Start();
        ScanStopwatch.Restart();
        _scanElapsedTimer.Start();
        ScanSessionStarting?.Invoke(this, EventArgs.Empty);
        OnBeginScanSession();
    }

    protected IProgress<WorkProgressSnapshot> CreateScanProgressReporter()
    {
        var mailbox = new LatestValueProgress<WorkProgressSnapshot>();
        _scanProgressMailbox = mailbox;
        return mailbox;
    }

    protected void ApplyScanProgress(WorkProgressSnapshot snapshot)
    {
        _scanTotal = snapshot.Total;
        _scanProcessed = snapshot.Completed;
        _scanStage = snapshot.Stage;
        OnApplyScanProgress(snapshot);
        NotifyStatusChanged();
    }

    protected void FlushPendingScanProgress()
    {
        if (_scanProgressMailbox?.TryTake(out var snapshot) == true)
            ApplyScanProgress(snapshot);
    }

    protected void CompleteScanSnapshot()
    {
        _scanPresentationPending = false;
        _scanProcessed = _scanTotal;
        OnCompleteScanSnapshot();
        NotifyStatusChanged();
    }

    protected Task ApplyScanResultAsync(Action apply, CancellationToken token, Func<bool>? isCurrent = null)
    {
        int generation = _scanSessionVersion;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Commit()
        {
            if (generation != _scanSessionVersion || isCurrent?.Invoke() == false)
            {
                completion.TrySetCanceled();
                return;
            }
            if (token.IsCancellationRequested)
            {
                completion.TrySetCanceled(token);
                return;
            }
            if (_isCleaningUp)
            {
                completion.TrySetResult();
                return;
            }
            try
            {
                apply();
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }

        if (UiDispatcher.CheckAccess())
            Commit();
        else
            UiDispatcher.Post(Commit);

        return completion.Task;
    }

    protected CancellationToken GetScanningToken(CancellationToken requestToken = default)
    {
        _scanCancellationTokenSource?.Dispose();
        _scanCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(BatchWorkCoordinator.Instance.Work.Token, requestToken);
        return _scanCancellationTokenSource.Token;
    }

    protected void CancelScanning()
    {
        _scanRequests.Cancel();
        _scanCancelledByUser = true;
        _cancelledByUser = true;
        _scanCancellationTokenSource?.Cancel();
        ClearCancelledScanResults();
        OnPropertyChanged(nameof(IsProcessingAllowed));
    }

    protected void ClearCancelledScanResults()
    {
        _scanProgressMailbox = null;
        _scanProgressTimer.Stop();
        _scanPresentationPending = false;
        _scanTotal = 0;
        _scanProcessed = 0;
        ResetScanResults();
        _scanCancelledByUser = true;
        Progress = 0;
        ProgressText = "0/0";
        ProgressBarState = ProgressBarState.Cancelled;
        SetStatus("Status_ScanCancelled");
    }

    protected virtual void OnScanningEnded()
    {
        _scanLease?.Dispose();
        _scanLease = null;
        _scanSessionVersion++;
        ScanStopwatch.Stop();
        _scanElapsedTimer.Stop();
        _scanProgressTimer.Stop();
        _scanProgressMailbox = null;
    }

    // ── Run Lifecycle ─────────────────────────────────────────────

    protected void InitializeRunState()
    {
        _runLease = BatchWorkCoordinator.Instance.Work.TryBegin(GetType().Name + ".convert");
        IsProcessing = true;
        IsPaused = false;
        _isPausing = false;
        try { PauseEvent.Set(); } catch (ObjectDisposedException) { }
        OnInitializeRunState();
        ProgressBarState = ProgressBarState.Processing;
    }

    protected void FinalizeRunState()
    {
        _runLease?.Dispose();
        _runLease = null;
        if (_isCleaningUp || BatchWorkCoordinator.Instance.IsClosing) return;

        IsProcessing = false;
        IsPaused = false;
        _pauseRequested = false;
        _resumeRequested = false;
        _isPausing = false;

        OnFinalizeRunState();

        if (_cancelledByUser)
        {
            ProgressBarState = ProgressBarState.Cancelled;
            _cancelledByUser = false;
        }
        else
        {
            ProgressBarState = Progress >= 100 ? ProgressBarState.Success : ProgressBarState.Idle;
        }

        try { PauseEvent.Set(); } catch (ObjectDisposedException) { }
        _cancellationTokenSource?.Dispose();
        _cancellationTokenSource = null;
        NotifyStatusChanged();
    }

    protected CancellationToken GetProcessingToken()
    {
        _cancellationTokenSource?.Dispose();
        _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(BatchWorkCoordinator.Instance.Work.Token);
        return _cancellationTokenSource.Token;
    }

    protected void CancelProcessing()
    {
        _cancelledByUser = true;
        _isPausing = false;
        _cancellationTokenSource?.Cancel();
        try { PauseEvent.Set(); } catch (ObjectDisposedException) { }
    }

    protected void TogglePause()
    {
        if (IsPaused)
        {
            _pauseRequested = false;
            _resumeRequested = true;
            _isPausing = false;
            try { PauseEvent.Set(); } catch (ObjectDisposedException) { }
            SetDirectStatus(ProcessingStatusText);
            ProgressBarState = ProgressBarState.Processing;
            NotifyStatusChanged();
        }
        else if (_isPausing)
        {
            _pauseRequested = false;
            _isPausing = false;
            try { PauseEvent.Set(); } catch (ObjectDisposedException) { }
            SetDirectStatus(ProcessingStatusText);
            ProgressBarState = ProgressBarState.Processing;
            NotifyStatusChanged();
        }
        else
        {
            _pauseRequested = true;
            _resumeRequested = false;
            _isPausing = true;
            try { PauseEvent.Reset(); } catch (ObjectDisposedException) { }
            SetStatus("Status_Pausing");
            ProgressBarState = ProgressBarState.Pausing;
            NotifyStatusChanged();
        }
    }

    protected void CheckAndApplyPendingState()
    {
        if (_pauseRequested && !IsPaused)
        {
            if (Volatile.Read(ref _activeWorkerCount) <= 0)
            {
                IsPaused = true;
                _isPausing = false;
                ProgressBarState = ProgressBarState.Paused;
                SetStatus("Status_Paused");
                _pauseRequested = false;
            }
        }
        else if (_resumeRequested && IsPaused)
        {
            IsPaused = false;
            _isPausing = false;
            ProgressBarState = ProgressBarState.Processing;
            SetDirectStatus(ProcessingStatusText);
            _resumeRequested = false;
        }
    }

    protected void ClearState()
    {
        _scanRequests.Invalidate();
        _scanProgressTimer.Stop();
        _scanElapsedTimer.Stop();
        _scanProgressMailbox = null;
        _scanPresentationPending = false;
        IsProcessing = false;
        IsPaused = false;
        IsScanning = false;
        _isPausing = false;
        ScanStopwatch.Reset();
        ProgressBarState = ProgressBarState.Idle;
        Progress = 0;
        ProgressText = "0/0";
        _scanTotal = 0;
        _scanProcessed = 0;
        OnClearState();
        NotifyStatusChanged();
    }

    public void RequestStop()
    {
        _isCleaningUp = true;
        _scanRequests.Invalidate();
        _cancelledByUser = true;
        _scanSessionVersion++;
        _scanCancellationTokenSource?.Cancel();
        _cancellationTokenSource?.Cancel();
        try { PauseEvent.Set(); } catch (ObjectDisposedException) { }
    }

    // ── Shared Dialog Helpers (Zero WinAppSDK, uses IDialogService) ──

    protected async Task ShowEmptyQueueDialogAsync(string targetFeature)
    {
        bool goToTutorial = await DialogService.ShowConfirmAsync(
            ResourceService.GetString("Msg_EmptyQueueTitle"),
            ResourceService.GetString("Msg_EmptyQueue"),
            primaryText: ResourceService.GetString("Msg_GoToTutorial"),
            closeText: ResourceService.GetString("Msg_GotIt"));
        if (goToTutorial)
            RequestNavigateToTag?.Invoke(this, "Home");
    }

    protected Task ShowNoInputDirectoryDialogAsync(string targetFeature) =>
        DialogService.ShowInfoAsync(
            ResourceService.GetString($"{targetFeature}Page_Msg_NoInputDirectoryTitle"),
            ResourceService.GetString($"{targetFeature}Page_Msg_NoInputDirectory"),
            ResourceService.GetString("Msg_GotIt"));

    protected Task ShowNoOutputDirectoryDialogAsync(string targetFeature) =>
        DialogService.ShowInfoAsync(
            ResourceService.GetString($"{targetFeature}Page_Msg_NoOutputDirectoryTitle"),
            ResourceService.GetString($"{targetFeature}Page_Msg_NoOutputDirectory"),
            ResourceService.GetString("Msg_GotIt"));

    protected Task ShowInvalidInputDirectoryDialogAsync() =>
        DialogService.ShowInfoAsync(
            ResourceService.GetString("Msg_InvalidInputDirectoryTitle"),
            ResourceService.GetString("Msg_InvalidInputDirectory"),
            ResourceService.GetString("Msg_GotIt"));

    protected Task ShowOtherPageProcessingDialogAsync() =>
        DialogService.ShowInfoAsync(
            ResourceService.GetString("Msg_OtherPageProcessingTitle"),
            ResourceService.GetString("Msg_OtherPageProcessing"),
            ResourceService.GetString("Msg_GotIt"));

    // ── Subclass Hooks ────────────────────────────────────────────

    protected virtual void OnScanStateChanged(bool isScanning) { }
    protected abstract void OnBeginScanSession();
    protected abstract void OnApplyScanProgress(WorkProgressSnapshot snapshot);
    protected abstract void OnCompleteScanSnapshot();
    protected abstract void OnInitializeRunState();
    protected abstract void OnFinalizeRunState();
    protected abstract void OnClearState();
    protected abstract void ResetScanResults();
}
