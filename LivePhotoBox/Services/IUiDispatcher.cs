using System;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace LivePhotoBox.Services;

public interface IUiDispatcher
{
    bool CheckAccess();
    void Post(Action action);
    Task InvokeAsync(Action action);
    Task<T> InvokeAsync<T>(Func<T> func);
}

public sealed class UiDispatcher : IUiDispatcher
{
    public static UiDispatcher Instance { get; } = new();

    public bool CheckAccess() => Dispatcher.UIThread.CheckAccess();

    public void Post(Action action) => Dispatcher.UIThread.Post(action);

    public Task InvokeAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    public Task<T> InvokeAsync<T>(Func<T> func)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return Task.FromResult(func());

        return Dispatcher.UIThread.InvokeAsync(func).GetTask();
    }

    public Task InvokeAsync(Func<Task> func)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return func();

        return Dispatcher.UIThread.InvokeAsync(func);
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> func)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return func();

        return Dispatcher.UIThread.InvokeAsync(func);
    }
}
