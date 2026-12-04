using System.Windows;
using System.Windows.Threading;

namespace LanTransfer.App.ViewModels;

/// <summary>
/// 把引擎线程的高频推送合并到界面线程处理：只保留最近一次推送的值，界面线程队列中同一时刻最多有一次待处理调用。
/// 界面线程处理不过来时，中间的旧快照直接丢弃，不会在 Dispatcher 队列中无限堆积。
/// </summary>
internal sealed class CoalescingDispatcher<T>(Action<T> apply, DispatcherPriority priority)
    where T : class
{
    private T? _latest;
    private int _pending;

    /// <summary>可在任意线程调用。</summary>
    public void Post(T value)
    {
        Volatile.Write(ref _latest, value);
        if (Interlocked.Exchange(ref _pending, 1) == 0)
        {
            Application.Current?.Dispatcher.BeginInvoke(priority, Run);
        }
    }

    private void Run()
    {
        // 先清除排队标记再取值：此后到达的推送会重新排队，不会丢失最后一次
        Volatile.Write(ref _pending, 0);
        if (Interlocked.Exchange(ref _latest, null) is { } value)
        {
            apply(value);
        }
    }
}
