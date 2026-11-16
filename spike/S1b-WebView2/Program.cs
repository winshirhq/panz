using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using DirectN;
using WebView2;
using WebView2.Utilities;

namespace Panz.S1b;

/// <summary>
/// S1b 阶段二：纯 Win32 宿主 + WebView2Aot 真实渲染。
/// 验证目标（缺一条 AOT 路线就不成立）：
///   1) RegisterClassExW / CreateWindowExW 在 AOT 下可用
///   2) WebView2Aot 的 Functions.CreateCoreWebView2EnvironmentWithOptionsAsync 能初始化
///   3) CreateCoreWebView2ControllerAsync 接受裸 HWND
///   4) 页面真能渲染，且 JS 桥往返可用
///
/// 三个硬约束，全是实测撞出来的：
///   · STA —— WebView2 必须在 STA 线程建 controller。
///   · **窗口必须和消息循环在同一线程。** 窗口消息投递到「创建它的线程」的队列；
///     在 A 线程建窗口、B 线程跑 GetMessage，则 PostMessage 到那个 hwnd 的消息
///     永远进不了 B 的循环 —— 而 WebView2 的 controller 创建要靠这条链路。
///   · 必须装 SynchronizationContext。await 续体默认落线程池，而在非 UI 线程调
///     WebView2 的普通 COM 方法（ExecuteScriptAsync 等）会抛 COMException 0x802A000C。
///     创建类方法（CreateXxxAsync）例外 —— 它们内部同步完成，紧跟其后的代码仍在 UI 线程。
/// </summary>
internal static class Program
{
    private const string WndClass = "PanzS1bHost";

    private static readonly ManualResetEventSlim Done = new(false);
    private static string? _title;
    private static string? _error;

    // 必须保持强引用：GetFunctionPointerForDelegate 生成的 stub 不持有委托，
    // 委托被 GC 回收后窗口过程指针就悬空。
    private static readonly Native.WndProcDelegate WndProcRef = WndProc;

    [STAThread]
    private static int Main()
    {
        Console.WriteLine("== S1b stage2: Win32 + WebView2Aot ==");

        // loader 以 EmbeddedResource 嵌进 exe，这一句负责把它解出来并绑定
        WebView2Utilities.Initialize(Assembly.GetEntryAssembly());
        var runtimeVer = WebView2Utilities.GetAvailableCoreWebView2BrowserVersionString();
        Console.WriteLine($"WebView2 runtime = {runtimeVer ?? "<not installed>"}");
        if (runtimeVer is null)
        {
            Console.WriteLine("RESULT: FAIL no webview2 runtime");
            return 1;
        }

        var uiThread = new Thread(UiThreadMain)
        {
            IsBackground = true,
        };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();

        if (!Done.Wait(TimeSpan.FromSeconds(60)))
        {
            Console.WriteLine("RESULT: FAIL timeout");
            return 1;
        }

        if (_error is not null)
        {
            Console.WriteLine("RESULT: FAIL webview");
            Console.WriteLine(_error);
            return 1;
        }

        Console.WriteLine($"document.title = [{_title}]");
        Console.WriteLine("RESULT: RENDER_OK");
        return 0;
    }

    /// <summary>
    /// 窗口、消息循环、WebView2 全部在这一条 STA 线程上，顺序不能换。
    /// </summary>
    private static void UiThreadMain()
    {
        var hInst = Native.GetModuleHandleW(null);

        var wc = new Native.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate<Native.WndProcDelegate>(WndProcRef),
            hInstance = hInst,
            hCursor = Native.LoadCursorW(IntPtr.Zero, (IntPtr)Native.IDC_ARROW),
            hbrBackground = (IntPtr)(Native.COLOR_WINDOW + 1),
            lpszClassName = WndClass,
        };

        if (Native.RegisterClassExW(ref wc) == 0)
        {
            _error = $"RegisterClassExW failed, err={Marshal.GetLastWin32Error()}";
            Done.Set();
            return;
        }

        var hwnd = Native.CreateWindowExW(
            0, WndClass, "panz S1b spike",
            Native.WS_OVERLAPPEDWINDOW,
            200, 200, 900, 600,
            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
        {
            _error = $"CreateWindowExW failed, err={Marshal.GetLastWin32Error()}";
            Done.Set();
            return;
        }

        Console.WriteLine($"hwnd ok (tid={Environment.CurrentManagedThreadId})");

        // 装上下文：await 续体必须回到这条线程，否则碰 WebView2 的普通 COM 方法就炸
        var ctx = new UiSynchronizationContext(hwnd);
        SynchronizationContext.SetSynchronizationContext(ctx);

        Native.ShowWindow(hwnd, Native.SW_SHOW);
        Native.UpdateWindow(hwnd);

        _ = RunAsync(hwnd);

        Console.WriteLine("ui thread: pumping messages");
        while (true)
        {
            var r = Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0);
            if (r <= 0)
            {
                Console.WriteLine($"  [loop] GetMessage returned {r}");
                break;
            }
            Native.TranslateMessage(ref msg);
            Native.DispatchMessageW(ref msg);
        }
    }

    private static async Task RunAsync(IntPtr hwnd)
    {
        try
        {
            using var env = await WebView2.Functions.CreateCoreWebView2EnvironmentWithOptionsAsync(
                null, WebView2Utilities.GetDefaultUserDataFolder(), null);
            if (env is null)
                throw new InvalidOperationException("CreateCoreWebView2EnvironmentWithOptionsAsync returned null");
            Console.WriteLine($"env ok, browser = {env.BrowserVersionString} (tid={Environment.CurrentManagedThreadId})");

            using var controller = await env.CreateCoreWebView2ControllerAsync(hwnd);
            if (controller is null)
                throw new InvalidOperationException("CreateCoreWebView2ControllerAsync returned null");

            Native.GetClientRect(hwnd, out var rc);
            controller.Bounds = new RECT(0, 0, rc.right, rc.bottom);
            controller.IsVisible = true;
            Console.WriteLine($"controller ok (tid={Environment.CurrentManagedThreadId})");

            using var webView = controller.CoreWebView2
                ?? throw new InvalidOperationException("controller.CoreWebView2 is null");

            var navDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var events = new CoreWebView2Events(webView);
            events.NavigationCompleted += (_, e) =>
            {
                Console.WriteLine($"  [event] NavigationCompleted success={e.IsSuccess} navId={e.NavigationId} tid={Environment.CurrentManagedThreadId}");
                navDone.TrySetResult(e.IsSuccess);
            };

            webView.NavigateToString(
                "<!doctype html><meta charset=utf-8><title>S1B_OK</title>" +
                "<body style='background:#111;color:#eee;font:16px system-ui;padding:24px'>" +
                "<h1>panz</h1><p>WebView2 renders under NativeAOT with a raw Win32 HWND.</p></body>");

            var ok = await navDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Console.WriteLine($"navigation completed, success={ok} (tid={Environment.CurrentManagedThreadId})");
            if (!ok)
                throw new InvalidOperationException("navigation failed");

            // ExecuteScriptAsync 比 DocumentTitle 更强：证明 JS 引擎和脚本桥都在工作，
            // 且这次调用发生在 await 之后 —— 也就是在同步上下文把续体送回来的那条线程上。
            var raw = await webView.ExecuteScriptAsync("document.title");
            _title = raw?.Trim('"');
            Console.WriteLine($"script roundtrip ok (tid={Environment.CurrentManagedThreadId})");
        }
        catch (Exception ex)
        {
            _error = ex.ToString();
        }
        finally
        {
            Done.Set();
            Native.PostQuitMessage(0);
        }
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case UiSynchronizationContext.WM_RUN_CALLBACK:
                UiSynchronizationContext.Current?.Drain();
                return IntPtr.Zero;

            case Native.WM_DESTROY:
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }
}

/// <summary>
/// 把 await 续体投递回 UI 线程的消息循环。
/// NativeAOT 下没有 WinForms/Dispatcher 可用，这个就是最小实现。
/// 前提：窗口和消息循环在同一线程，否则 PostMessage 的消息没人处理。
/// </summary>
internal sealed class UiSynchronizationContext : SynchronizationContext
{
    public const uint WM_RUN_CALLBACK = 0x8000 + 1; // WM_APP + 1

    public static UiSynchronizationContext? Current { get; private set; }

    private readonly IntPtr _hwnd;
    private readonly int _uiThreadId = Environment.CurrentManagedThreadId;
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

    public UiSynchronizationContext(IntPtr hwnd)
    {
        _hwnd = hwnd;
        Current = this;
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        _queue.Enqueue((d, state));
        Native.PostMessageW(_hwnd, WM_RUN_CALLBACK, IntPtr.Zero, IntPtr.Zero);
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        // 跨线程 Send 需要等待，而等待会阻塞唯一能泵消息的线程 —— 必然死锁。
        if (Environment.CurrentManagedThreadId != _uiThreadId)
            throw new NotSupportedException("cross-thread Send is not supported");
        d(state);
    }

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
                Console.WriteLine($"callback threw: {ex}");
            }
        }
    }
}

internal static class Native
{
    public const int WS_OVERLAPPEDWINDOW = 0x00CF0000;
    public const int SW_SHOW = 5;
    public const uint WM_DESTROY = 0x0002;
    public const int COLOR_WINDOW = 5;
    public const int IDC_ARROW = 32512;

    public delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WinRECT
    {
        public int left, top, right, bottom;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GetModuleHandleW([MarshalAs(UnmanagedType.LPWStr)] string? name);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateWindowExW(
        int exStyle,
        [MarshalAs(UnmanagedType.LPWStr)] string className,
        [MarshalAs(UnmanagedType.LPWStr)] string windowName,
        int style,
        int x, int y, int w, int h,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [DllImport("user32.dll")]
    public static extern bool UpdateWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll")]
    public static extern bool PostQuitMessage(int code);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool GetClientRect(IntPtr hwnd, out WinRECT rc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr LoadCursorW(IntPtr instance, IntPtr cursorName);
}
