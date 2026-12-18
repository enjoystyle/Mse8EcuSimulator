using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Mse8EcuSimulator.Helpers;

/// <summary>
/// 專用單執行緒 [STAThread] COM 工作排程器：
/// 所有 INCA COM 物件建立、查詢與釋放皆固定在同一條背景 STA 執行緒執行，
/// 徹底消除 MTA↔STA 代理封送開銷，同時完全不阻塞 WPF UI 主執行緒。
/// </summary>
public sealed class StaThreadDispatcher : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private volatile bool _disposed;

    public StaThreadDispatcher(string threadName = "IncaComStaWorker")
    {
        _thread = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = threadName
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public bool IsOnStaThread => Thread.CurrentThread == _thread;
    public int StaThreadId => _thread.ManagedThreadId;

    private void RunLoop()
    {
        ComMessageFilter.Register();
        foreach (Action work in _queue.GetConsumingEnumerable())
        {
            try { work(); } catch { }
        }
    }

    public Task<T> RunAsync<T>(Func<T> func)
    {
        if (_disposed)
            return Task.FromException<T>(new ObjectDisposedException(nameof(StaThreadDispatcher)));

        if (IsOnStaThread)
        {
            try { return Task.FromResult(func()); }
            catch (Exception ex) { return Task.FromException<T>(ex); }
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    public T Invoke<T>(Func<T> func)
    {
        if (IsOnStaThread)
            return func();
        return RunAsync(func).GetAwaiter().GetResult();
    }

    public void Invoke(Action action)
    {
        if (IsOnStaThread)
        {
            action();
            return;
        }
        RunAsync(() => { action(); return true; }).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.CompleteAdding();
    }
}
