using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using DirectN;
using WebView2;
using WebView2.Utilities;

namespace Panz.S2;

/// <summary>
/// ctfmon 泄漏归因探针：泄漏到底绑在 WebView2 的哪一层。
///
/// ============================ 结论：这个探针证明不了 ============================
/// 跑了 5 版（加 MoveFocus / 自绘窗口 WM_NCCALCSIZE 返回 0 / IsNonClientRegionSupportEnabled /
/// 「先加载后显示」），ctfmon 每一版都一分不涨，包括第 0 轮。
/// 但这不是「与 controller 无关」的证据 —— 是场景根本没触发：
///
///     dom="433|8"      433 个元素、innerText 8 个字符
///     panzWs=58MB      Panz 本体同页面是 190MB
///
/// dashboard.html 里那些 __dw* 占位符靠宿主替换后才成立，裸 NavigateToString 过去
/// JS 直接挂，页面是个空壳。要复刻真实场景，得把宿主的注入逻辑整套搬过来 ——
/// 成本高于直接改主程序，所以这个 spike 停在这里。
///
/// 归因结论改用另外两条证据（都在真实 Panz 上跑的）：
///   · tools/repro-ctfmon.ps1：每个新进程第一轮涨 4~6MB，涨在「点标题栏」那一刻
///   · 同进程反复失焦/聚焦 6 次：只在第一次点中窗口时涨，之后 4 次一分不动
/// → 泄漏是**进程级、一次性**的，跟 controller 建没建、页面重不重导航无关。
///
/// 留下的价值：下次想复刻这个场景，先确认页面真渲染了（dom 统计），
/// 再确认窗口是非客户区为零的形态（标准窗口不触发）。
/// =============================================================================
///
/// 背景（2026-11-29 实测）：Panz 每起一个新进程、页面加载完、被鼠标点中激活一次，
/// ctfmon 就多吃 4~6 MB 页面文本快照；同一个进程内再怎么失焦/聚焦都不再涨。
/// 所以「每会话一次」的会话到底是什么粒度，决定了修法：
///   · 绑在 controller 上  → 关闭时重建 controller 等于没修，只能整进程驻留（143 MB，已否）
///   · 绑在进程/环境上    → 可以「进程驻留 + 每次重建 controller」，只留宿主和环境
///
/// 做法：一个进程、一个 Environment，反复
///   建 controller → 塞 web/dashboard.html 全文 → 失焦 → 点标题栏聚焦 → 采样 → 销毁 controller
/// 第 0 轮用掉「新进程第一次激活」那份增量，第 1 轮起才是关键观察点。
///
/// 为什么必须真点：SetForegroundWindow 激活不让 ctfmon 涨，只有鼠标点击产生的激活会。
/// 所以这里自己 mouse_event，窗口必须是真的被点中的状态。
/// </summary>
internal static class Program
{
    private const string WndClass = "PanzS2Cycle";

    private static readonly ManualResetEventSlim Done = new(false);
    private static readonly Native.WndProcDelegate WndProcRef = WndProc;

    private static string? _error;
    private static string _pagePath = "";
    private static string _userData = "";
    private static string _logPath = "";
    private static int _rounds = 5;
    private static int _myPid;

    /// <summary>
    /// --minimal：把所有「Panz 才有的配置」全关掉，逼到和官方 SDK 对照程序一样的朴素形态。
    /// 用来二分：如果这个形态不涨，就一项项加回来，加到哪一项开始涨，那一项就是触发点。
    /// 关掉的东西：自绘窗口（WM_NCCALCSIZE）、三个 Settings、MoveFocus、先加载后显示。
    /// </summary>
    private static bool _minimal;
    private static bool _scale;

    /// <summary>
    /// --transparent-host：controller 不挂在主窗口上，改为挂在一个 WS_EX_TRANSPARENT 的子窗口上，
    /// 并且在建完 controller 之后立刻 MoveFocus。
    ///
    /// 依据（2026-11-29 官方 SDK 对照，每轮 kill ctfmon 归零）：WinForms 控件那条路
    /// 6/6 轮零增量，裸 API 同期 5/6 轮 +5.3。两者唯一的窗口样式差异就是控件的
    /// CreateParams 里 `ExStyle |= 32`（WS_EX_TRANSPARENT）。单独加透明不够，
    /// 单独 MoveFocus 也不够，两条同时上才 9/9 零增量。
    /// </summary>
    private static bool _transparentHost;

    /// <summary>controller 实际挂靠的窗口。默认是主窗口，--transparent-host 时是那个透明子窗口。</summary>
    private static IntPtr _controllerHost;

    private static readonly List<string> Report = new();

    [STAThread]
    private static int Main(string[] args)
    {
        Native.SetProcessDPIAware();
        _myPid = Environment.ProcessId;

        for (var i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--page": _pagePath = args[i + 1]; break;
                case "--userdata": _userData = args[i + 1]; break;
                case "--log": _logPath = args[i + 1]; break;
                case "--rounds": int.TryParse(args[i + 1], out _rounds); break;
                case "--minimal": _minimal = true; break;
                case "--scale": _scale = true; break;
                case "--transparent-host": _transparentHost = true; break;
            }
        }

        if (string.IsNullOrEmpty(_pagePath) || !File.Exists(_pagePath))
        {
            Console.WriteLine($"page not found: {_pagePath}");
            return 2;
        }

        _userData ??= "";
        if (string.IsNullOrEmpty(_userData))
            _userData = Path.Combine(Path.GetTempPath(), "panz-s2-cycle-udf");
        Directory.CreateDirectory(_userData);

        if (string.IsNullOrEmpty(_logPath))
            _logPath = Path.Combine(Path.GetTempPath(), "panz-s2-cycle.log");

        Console.WriteLine("== S2: ctfmon leak attribution ==");
        Console.WriteLine($"page      = {_pagePath} ({new FileInfo(_pagePath).Length} B)");
        Console.WriteLine($"userdata  = {_userData}");
        Console.WriteLine($"rounds    = {_rounds}  (round 0 consumes the new-process baseline)");
        Console.WriteLine($"log       = {_logPath}");
        Console.WriteLine($"ctfmon before: {Ctfmon()}");

        WebView2Utilities.Initialize(Assembly.GetEntryAssembly());
        var runtime = WebView2Utilities.GetAvailableCoreWebView2BrowserVersionString();
        if (runtime is null)
        {
            Console.WriteLine("RESULT: FAIL no webview2 runtime");
            return 1;
        }

        var uiThread = new Thread(UiThreadMain) { IsBackground = true };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();

        if (!Done.Wait(TimeSpan.FromMinutes(10)))
        {
            Console.WriteLine("RESULT: FAIL timeout");
            return 1;
        }

        if (_error is not null)
        {
            Console.WriteLine(_error);
            return 1;
        }
        return 0;
    }

    private static void UiThreadMain()
    {
        var hInst = Native.GetModuleHandleW(null);

        var wc = new Native.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(WndProcRef),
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
            0, WndClass, "panz S2 controller cycle",
            // WS_CLIPCHILDREN：WinForms 的 Form 默认就有这一位，裸 CreateWindowEx 没有。
            // WebView2 是子窗口，父窗口不带这一位时子窗口的重绘/命中测试路径不一样。
            // 这是和官方对照程序之间最后一个还没排除的结构差异。
            Native.WS_OVERLAPPEDWINDOW | Native.WS_CLIPCHILDREN,
            120, 120, 1100, 760,
            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
        {
            _error = $"CreateWindowExW failed, err={Marshal.GetLastWin32Error()}";
            Done.Set();
            return;
        }

        var ctx = new UiSynchronizationContext(hwnd);
        SynchronizationContext.SetSynchronizationContext(ctx);

        // controller 挂哪个窗口。默认主窗口；--transparent-host 时换成一个透明子窗口，
        // 这是 WinForms 控件那条零增量路径的结构（控件自己带 WS_EX_TRANSPARENT）。
        _controllerHost = hwnd;
        if (_transparentHost)
        {
            Native.GetClientRect(hwnd, out var crc);
            // 用系统 STATIC 类当纯宿主：它不绘图，消息全走 DefWindowProc。
            // 自己注册窗口类会和主窗口的 WndProc 抢 WM_DESTROY。
            _controllerHost = Native.CreateWindowExW(
                Native.WS_EX_TRANSPARENT, "STATIC", "",
                Native.WS_CHILD | Native.WS_VISIBLE,
                0, 0, crc.right, crc.bottom,
                hwnd, IntPtr.Zero, hInst, IntPtr.Zero);
            if (_controllerHost == IntPtr.Zero)
            {
                _error = $"透明子窗口创建失败, err={Marshal.GetLastWin32Error()}";
                Done.Set();
                return;
            }
            Console.WriteLine($"transparent host = 0x{_controllerHost:X} size={crc.right}x{crc.bottom}");
        }

        // 窗口不在这里显示。Panz 是「controller 就绪、页面加载完才 Show」，
        // 早显示出来的是空白客户区，TSF 那一下就错过了激活时机。
        // 这里跟着走同一顺序：每轮 OneRoundAsync 导航完再 Show。
        // --minimal 时退回「先显示」，和官方对照程序一致。
        if (_minimal)
        {
            Native.ShowWindow(hwnd, Native.SW_SHOW);
            Native.UpdateWindow(hwnd);
        }

        _ = RunAsync(hwnd);

        while (true)
        {
            var r = Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0);
            if (r <= 0) break;
            Native.TranslateMessage(ref msg);
            Native.DispatchMessageW(ref msg);
        }
    }

    private static async Task RunAsync(IntPtr hwnd)
    {
        try
        {
            await Task.Delay(600);

            using var env = await WebView2.Functions.CreateCoreWebView2EnvironmentWithOptionsAsync(
                null, _userData, null)
                ?? throw new InvalidOperationException("CreateEnvironment returned null");

            Console.WriteLine($"env ok, browser={env.BrowserVersionString}");

            var html = File.ReadAllText(_pagePath, Encoding.UTF8);
            var baseSnap = CtfmonKey();

            // 第 0 轮：新进程的第一次 controller + 第一次鼠标激活。
            // 这份增量是「新进程」带来的，不是 controller —— 用它当分界线。
            for (var round = 0; round <= _rounds; round++)
            {
                var keyBefore = CtfmonKey();
                var wsBefore = Ctfmon();

                var (blurOk, focusOk, panzWs) = await OneRoundAsync(env, hwnd, html);

                var keyAfter = CtfmonKey();
                var wsAfter = Ctfmon();
                var crashed = keyBefore != keyAfter;

                var line = $"round {round}: blur={(blurOk ? "ok" : "FAIL")} focus={(focusOk ? "ok" : "FAIL")} " +
                           $"panzWs={panzWs}MB  before[{wsBefore}]  after[{wsAfter}]" +
                           (crashed ? "  <== ctfmon CRASHED" : "");
                Console.WriteLine(line);
                Report.Add(line);
                File.AppendAllText(_logPath, line + Environment.NewLine);

                if (crashed)
                {
                    Console.WriteLine("ctfmon crashed - aborting so the rest of the numbers stay meaningful");
                    break;
                }
            }

            // 总结：第 0 轮之后的增量全部来自「新 controller」。
            Console.WriteLine();
            Console.WriteLine("--- attribution ---");
            var verdict = "round 0 = new process + new controller (baseline)";
            Console.WriteLine(verdict);
            Console.WriteLine("rounds 1..N = same process, same env, brand-new controller each time");
            Console.WriteLine("if rounds 1..N keep growing  -> leak is per-controller (residency plan is dead)");
            Console.WriteLine("if rounds 1..N stay flat     -> leak is per-process  (residency + rebuild works)");
            File.AppendAllText(_logPath, Environment.NewLine + string.Join(Environment.NewLine, Report) + Environment.NewLine);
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

    private static async Task<(bool BlurOk, bool FocusOk, long PanzWs)> OneRoundAsync(
        IComObject<ICoreWebView2Environment> env, IntPtr hwnd, string html)
    {
        using var controller = await env.CreateCoreWebView2ControllerAsync(_controllerHost)
            ?? throw new InvalidOperationException("CreateController returned null");

        Native.GetClientRect(_controllerHost, out var rc);
        // 和 Panz 一样铺满：客户区覆盖整窗（WM_NCCALCSIZE 返回 0），WebView 从 (0,0) 起。
        // 留 ClientBorder 的那版是标准窗口形态 —— 而标准窗口根本不触发这条路径。
        controller.Bounds = new RECT(0, 0, rc.right, rc.bottom);
        // Panz 是「先 IsVisible=false 挡住白帧，导航完再置 true」。
        // 作者的示例和官方 WinForms 控件都不做这个切换（controller 建出来就可见）。
        // --minimal 时跟着不做，把这一步也变成对照变量。
        if (!_minimal) controller.IsVisible = false;

        // --transparent-host 的另一半：controller 建好就立刻要焦点。
        // 官方 WinForms 控件在 OnGotFocus 里做的就是这句。单独透明不够（3.7）、
        // 单独 MoveFocus 也不够（2.8），两条一起才 9/9 零增量。
        if (_transparentHost)
        {
            controller.MoveFocus(COREWEBVIEW2_MOVE_FOCUS_REASON.COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC);
        }

        // ★ 关键差异点：官方 SDK 的 CoreWebView2Controller 会自动按窗口 DPI 维护
        // RasterizationScale（ShouldDetectMonitorScaleChanges 默认 true）。裸接口包装没有这层，
        // 不设的话 Chromium 按 1.0 去渲染一个 150% 缩放的窗口 —— 页面视口、文本度量、
        // 光标插入点的坐标全是错的。--scale 打开这一步做对照。
        if (_scale)
        {
            var dpi = (int)Native.GetDpiForWindow(hwnd);
            var sc = dpi / 96.0;
            if (controller.As<ICoreWebView2Controller3>() is { } c3)
            {
                c3.Object.ShouldDetectMonitorScaleChanges = true;
                c3.Object.RasterizationScale = sc;
                Console.WriteLine($"    rasterizationScale = {sc:F2} (dpi={dpi})");
            }
            else
            {
                Console.WriteLine("    ICoreWebView2Controller3 unavailable");
            }
        }

        using var webView = controller.CoreWebView2
            ?? throw new InvalidOperationException("controller.CoreWebView2 is null");

        // 自绘标题栏的另一半：让 app-region:drag 的元素被 Chromium 当成非客户区，
        // 点它就是系统标题栏行为。Panz 开着这一条，探针必须一致。
        // --minimal 时全关，和官方控件默认值对齐。
        if (!_minimal && webView.Settings is { } st)
        {
            st.IsNonClientRegionSupportEnabled = true;
            st.AreDefaultContextMenusEnabled = false;
            st.AreBrowserAcceleratorKeysEnabled = false;
        }

        var navDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var events = new CoreWebView2Events(webView);
        events.NavigationCompleted += (_, e) => navDone.TrySetResult(e.IsSuccess);

        webView.NavigateToString(html);
        var navOk = await navDone.Task.WaitAsync(TimeSpan.FromSeconds(60));

        // 页面加载完才显示，和 Panz 的 Show 时机一致。--minimal 时窗口早就显示过了。
        if (!_minimal) Native.ShowWindow(hwnd, Native.SW_SHOW);
        controller.IsVisible = true;

        // 和 WebViewHost.InitializeAsync 对齐：controller 备好后要把焦点交给 WebView，
        // Chromium 才会建立自己的 TSF 文档管理器。
        // --minimal 时不调，和官方控件之外的最小用法对齐。
        if (!_minimal)
        {
            controller.MoveFocus(COREWEBVIEW2_MOVE_FOCUS_REASON.COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC);
        }

        // 等页面真正画完：泄漏量跟「已渲染的文本量」走，没画完就关量出来偏小。
        await Task.Delay(2500);

        // 这条只是体检：探针一直量不到增量，先确认页面到底渲染出了多少东西。
        // Panz 本体的宿主进程在 190 MB，探针只有 58 MB，差一个量级 ——
        // 如果真的只有几百个元素，那 0 增量的解释就是「场景根本没触发」，不是「与 controller 无关」。
        try
        {
            var raw = await webView.ExecuteScriptAsync(
                "document.querySelectorAll('*').length + '|' + document.body.innerText.length");
            Console.WriteLine($"    nav={navOk}  dom={raw}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    nav={navOk}  dom=<{ex.Message}>");
        }

        // 失焦 → 聚焦，全走真实鼠标
        Native.SetForegroundWindow(hwnd);
        await Task.Delay(400);
        Native.ClickTaskbarBlank(0);
        await Task.Delay(700);
        var blurOk = Native.ForegroundPid() != _myPid;

        if (!blurOk)
        {
            Native.ShowWindow(hwnd, Native.SW_RESTORE);
            Native.SetForegroundWindow(hwnd);
            await Task.Delay(400);
        }

        Native.ClickBody(hwnd);
        await Task.Delay(700);
        var focusOk = Native.ForegroundPid() == _myPid;

        await Task.Delay(1200);
        var ws = 0L;
        try
        {
            using var me = Process.GetCurrentProcess();
            me.Refresh();
            ws = me.WorkingSet64 / (1024 * 1024);
        }
        catch { }

        // 下一轮要重新「加载完再显示」，所以这轮结束先把窗口收起来。
        Native.ShowWindow(hwnd, Native.SW_HIDE);

        return (blurOk, focusOk, ws);
    }

    // ---- ctfmon 采样（判据只认 PID）------------------------------

    private static Process[] CtfmonProcs()
    {
        try { return Process.GetProcessesByName("ctfmon"); }
        catch { return []; }
    }

    private static string CtfmonKey()
    {
        var ps = CtfmonProcs();
        if (ps.Length == 0) return "none";
        Array.Sort(ps, (a, b) => a.Id.CompareTo(b.Id));
        return string.Join(",", Array.ConvertAll(ps, p => p.Id));
    }

    private static string Ctfmon()
    {
        var ps = CtfmonProcs();
        if (ps.Length == 0) return "none";
        Array.Sort(ps, (a, b) => a.Id.CompareTo(b.Id));
        var parts = new List<string>();
        foreach (var p in ps)
        {
            long ws = 0;
            try { p.Refresh(); ws = p.WorkingSet64 / (1024 * 1024); } catch { }
            parts.Add($"pid={p.Id} ws={ws}MB");
        }
        return string.Join(" | ", parts);
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            // 客户区 = 整窗，非客户区为零。这一条是触发 ctfmon 那条路径的必要条件，
            // 标准窗口形态测不出泄漏（见 WebViewHost 里 11-24 那段注释）。
            // --minimal 时走默认，保留系统标题栏和边框。
            case Native.WM_NCCALCSIZE:
                if (_minimal) break;
                if (wParam != IntPtr.Zero) return IntPtr.Zero;
                break;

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

internal sealed class UiSynchronizationContext : SynchronizationContext
{
    public const uint WM_RUN_CALLBACK = 0x8000 + 1;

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
        if (Environment.CurrentManagedThreadId != _uiThreadId)
            throw new NotSupportedException("cross-thread Send is not supported");
        d(state);
    }

    public void Drain()
    {
        while (_queue.TryDequeue(out var item))
        {
            try { item.Callback(item.State); }
            catch (Exception ex) { Console.WriteLine($"callback threw: {ex}"); }
        }
    }
}

internal static class Native
{
    public const int WS_OVERLAPPEDWINDOW = 0x00CF0000;
    public const int WS_CLIPCHILDREN = 0x02000000;
    public const int WS_CHILD = 0x40000000;
    public const int WS_VISIBLE = 0x10000000;
    /// <summary>WS_EX_TRANSPARENT。WinForms 控件的 CreateParams 里就是 ExStyle |= 32。</summary>
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int SW_SHOW = 5;
    public const int SW_RESTORE = 9;
    public const int SW_HIDE = 0;
    public const uint WM_DESTROY = 0x0002;
    public const uint WM_NCCALCSIZE = 0x0083;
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
    public struct RECTI { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINTI { public int x, y; }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GetModuleHandleW([MarshalAs(UnmanagedType.LPWStr)] string? name);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateWindowExW(
        int exStyle, [MarshalAs(UnmanagedType.LPWStr)] string className,
        [MarshalAs(UnmanagedType.LPWStr)] string windowName, int style,
        int x, int y, int w, int h,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] public static extern bool UpdateWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECTI r);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out RECTI r);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flag, int dx, int dy, uint data, IntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll")] public static extern bool PostQuitMessage(int code);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr LoadCursorW(IntPtr instance, IntPtr cursorName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowW(string? cls, string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassNameW(IntPtr hwnd, StringBuilder sb, int max);

    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINTI p);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    public static int ForegroundPid()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        return (int)pid;
    }

    private static void ClickAt(int x, int y)
    {
        SetCursorPos(x, y);
        Thread.Sleep(120);
        mouse_event(0x0002, 0, 0, 0, IntPtr.Zero);
        Thread.Sleep(60);
        mouse_event(0x0004, 0, 0, 0, IntPtr.Zero);
    }

    public static bool ClickOwnTitleBar(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var r)) return false;
        ClickAt((r.left + r.right) / 2, r.top + 18);
        return true;
    }

    /// <summary>点窗口正中间 —— 这一下必定落在 WebView 子窗口里，是触发 ctfmon 增量的那个动作。</summary>
    public static bool ClickBody(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var r)) return false;
        ClickAt((r.left + r.right) / 2, (r.top + r.bottom) / 2);
        return true;
    }

    // 与 tools/repro-ctfmon.ps1 同一套逻辑：先找外壳自己的空白（Shell_TrayWnd），
    // 再退到任务按钮容器。托盘按类名精确排除 —— "Shell_TrayWnd" 自己含 Tray。
    public static string ClickTaskbarBlank(int skip)
    {
        var tb = FindWindowW("Shell_TrayWnd", null);
        if (tb == IntPtr.Zero) return "";
        if (!GetWindowRect(tb, out var r)) return "";

        var y = r.top + (r.bottom - r.top) / 2;
        var seen = 0;

        for (var pass = 0; pass < 2; pass++)
        {
            for (var x = r.right - 380; x > r.left + 160; x -= 6)
            {
                var pt = new POINTI { x = x, y = y };
                var w = WindowFromPoint(pt);
                if (w == IntPtr.Zero) continue;
                if (GetAncestor(w, 2) != tb) continue;

                var sb = new StringBuilder(256);
                GetClassNameW(w, sb, sb.Capacity);
                var cls = sb.ToString();

                if (cls.Equals("TrayNotifyWnd", StringComparison.OrdinalIgnoreCase)) continue;
                if (cls.Contains("MSTaskList", StringComparison.OrdinalIgnoreCase)) continue;
                if (cls.Contains("Button", StringComparison.OrdinalIgnoreCase)) continue;
                if (pass == 0 && !cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase)) continue;

                if (seen++ < skip) continue;
                ClickAt(x, y);
                return $"{x},{y},{cls}";
            }
        }
        return "";
    }
}
