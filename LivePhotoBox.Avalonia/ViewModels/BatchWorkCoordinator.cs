using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.ViewModels;

/// <summary>
/// Tracks active batch workbenches (Split / Merge / Repair) so only one page runs batch processing
/// at a time and all active scans/workers can be stopped cleanly on application exit.
/// </summary>
public sealed class BatchWorkCoordinator
{
    public static BatchWorkCoordinator Instance { get; } = new();

    private readonly HashSet<BatchWorkViewModelBase> _workbenches = [];
    private readonly object _gate = new();

    internal WorkLifetime Work { get; } = new();
    public bool IsClosing => Work.IsStopping;

    public void Register(BatchWorkViewModelBase workbench)
    {
        lock (_gate)
        {
            _workbenches.Add(workbench);
        }
    }

    public bool IsAnyOtherWorkbenchProcessing(BatchWorkViewModelBase caller)
    {
        lock (_gate)
        {
            return _workbenches.Any(vm => !ReferenceEquals(vm, caller) && vm.IsProcessing);
        }
    }

    public bool IsAnyWorkbenchBusy
    {
        get
        {
            lock (_gate)
            {
                return _workbenches.Any(vm => vm.IsProcessing || vm.IsScanning);
            }
        }
    }

    public void RequestStopAll()
    {
        BatchWorkViewModelBase[] snapshot;
        lock (_gate)
        {
            snapshot = _workbenches.ToArray();
        }

        _ = Work.StopAsync();
        foreach (BatchWorkViewModelBase vm in snapshot)
            vm.RequestStop();
    }

    /// <summary>
    /// Stops accepting new batch operations, requests cancellation on every registered workbench,
    /// and awaits until all active work leases have committed or rolled back.
    /// </summary>
    public async Task StopAndDrainAsync()
    {
        BatchWorkViewModelBase[] snapshot;
        lock (_gate)
        {
            snapshot = _workbenches.ToArray();
        }

        Task stopTask = Work.StopAsync();
        foreach (BatchWorkViewModelBase vm in snapshot)
            vm.RequestStop();

        await stopTask.ConfigureAwait(false);
        await Work.WaitForIdleAsync().ConfigureAwait(false);
    }
}
