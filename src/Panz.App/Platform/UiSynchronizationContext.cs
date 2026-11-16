using System.Collections.Concurrent;
using Panz.Core.Diagnostics;

namespace Panz.App.Platform;

/// <summary>
/// 把 await 续体投递回 UI 线程的消息循环。AOT 下没有 WinForms / Dispatcher 可用，
/// 这就是最小实现（约 40 行，别再去找现成的）。
///
/// 两条前提，任缺一条都会表现为「消息发出去但收不到」：
///   1. <b>窗口和消息循环必须在同一条线程</b>。消息队列按线程划分，
///      在 A 线程建窗口、B 线程跑 GetMessage，发往该 hwnd 的 PostMessage 永远进不了 B 的循环。
///   2. 窗口过程必须在 <see cref="RunCallbackMessage"/> 上调用 <see cref="Drain"/>。
///
/// 不装它的后果不是「慢一点」，是直接报错：await 续体落到线程池，
/// 调 WebView2 的普通 COM 方法会抛 <c>COMException 0x802A000C</c>（STA 亲和）。
/// </summary>
internal sealed class UiSynchronizationContext : SynchronizationContext
{
    /// <summary>自定义消息统一用 WM_APP 区间，WM_USER 段属于窗口类作者。</summary>
    public const uint RunCallbackMessage = 0x8000 + 1;

    private readonly IntPtr _hwnd;
    private readonly int _uiThreadId = Environment.CurrentManagedThreadId;
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

    public UiSynchronizationContext(IntPtr hwnd) => _hwnd = hwnd;

    public bool IsUiThread => Environment.CurrentManagedThreadId == _uiThreadId;

    public override void Post(SendOrPostCallback d, object? state)
    {
        _queue.Enqueue((d, state));
        Win32Native.PostMessageW(_hwnd, RunCallbackMessage, IntPtr.Zero, IntPtr.Zero);
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        // 跨线程 Send 要等，而等待会阻塞唯一能泵消息的线程 —— 必然死锁。
        // 目前没有调用点需要它；真需要时按「投递 + 等事件，但等待期间继续泵消息」实现。
        if (!IsUiThread)
            throw new NotSupportedException("cross-thread Send is not supported; use Post instead");

        d(state);
    }

    /// <summary>由窗口过程在收到 <see cref="RunCallbackMessage"/> 时调用。</summary>
    public void Drain()
    {
        while (_queue.TryDequeue(out var item))
        {
            try
            {
                item.Callback(item.State);
            }
            catch (Exception ex)
            {
                // 这里抛出会打断整个消息循环。回调的异常是调用方自己的问题，
                // 记下来但不能让宿主陪葬。
                ErrorLog.Report("ui-callback", ex);
            }
        }
    }
}
