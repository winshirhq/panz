using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace Panz.S3;

/// <summary>
/// S3 探针：官方 WebView2 SDK + 裸 Win32 宿主，**不 AOT**。
///
/// 起点是 2026-11-29 的一个异常：官方 SDK 套在 WinForms 的 Form/控件上是每轮 +0.3~0.4
/// （14 轮复核，私有堆只 +0.1），而一切裸 Win32 宿主都是 +5 MB 私有堆。这个探针就是
/// 把「裸 Win32 宿主」这一侧的所有可变项逐个复刻上去，看哪一个能把增量压回零。
///
/// 已经跑过并**全部 +5.3** 的形态（每轮 kill ctfmon 归零）：
///   --frame custom|standard     客户区=整窗 / 系统标题栏+边框
///   --host plain|transparent    controller 挂顶层窗口 / 挂透明子窗口
///   --mimic top,child           复刻 WinForms 的 CS_DBLCLKS / WS_EX_CONTROLPARENT / WS_TABSTOP
///   --wf-loop                   Application.Run 的消息循环
///   --sett none|no-nc           CoreWebView2Settings 一条不设 / 只关 NC region
///   --focus-setfocus            WM_SETFOCUS 时调 MoveFocus（setfocus=4，确实触发）
///
/// 所以零增量不在窗口形态、样式位、消息循环、Settings、焦点时机里，而在 WinForms 的
/// WebView2 控件对象内部 —— 那一层没有公开 API 可以复刻。
///
/// 判据和之前一致：每轮由外部脚本 kill ctfmon 归零，只看工作集和私有内存的增量。
/// </summary>
internal static class Program
{
    private const string WndClass = "PanzS3Official";

    private static readonly ManualResetEventSlim Done = new(false);
    private static readonly Native.WndProcDelegate WndProcRef = WndProc;

    private static string? _error;
    private static string _pagePath = "";
    private static string _userData = "";
    private static string _logPath = "";
    private static int _rounds;
    private static int _myPid;
    private static bool _transparent;
    private static bool _visibleFirst;
    private static bool _standardFrame;
    private static bool _wfTop;
    private static bool _wfChild;
    private static bool _wfLoop;
    private static string _sett = "settle";
    private static bool _focusOnSetFocus;
    private static bool _testInput;
    // 0 关；1 WM_ACTIVATE 时 SetFocus(宿主)，随后宿主的 WM_SETFOCUS 里再 MoveFocus（WinForms 控件的真实时序）；
    // 2 WM_ACTIVATE 时 SetFocus(宿主) 并 Post 一个 MoveFocus；3 只 Post MoveFocus（不 SetFocus）
    private static int _focusCatch;
    // 0 plain Close; 1 JS blur activeElement + body.focus before Close; 2 NavigateToString(about:blank) before Close;
    // 3 blur the window (SetForegroundWindow(taskbar)) before Close; 4 IsVisible=false before Close;
    // 5 MoveFocus away is impossible, so: Post WM_NULL then Close after 2s idle
    private static int _closeVar;
    private static int _cycles = 1;
    private static int _activateCount;
    private static int _hostSetFocusCount;
    private static int _setFocusCount;
    private static CoreWebView2Controller? _controller;
    private static IntPtr _controllerHost;

    [STAThread]
    private static int Main(string[] args)
    {
        Native.SetProcessDPIAware();
        _myPid = Environment.ProcessId;

        var host = "plain";
        for (var i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--page": _pagePath = args[i + 1]; break;
                case "--userdata": _userData = args[i + 1]; break;
                case "--log": _logPath = args[i + 1]; break;
                case "--rounds": int.TryParse(args[i + 1], out _rounds); break;
                case "--host": host = args[i + 1]; break;
                case "--visible-first": _visibleFirst = true; break;
                case "--frame": _standardFrame = args[i + 1].Equals("standard", StringComparison.OrdinalIgnoreCase); break;
                case "--mimic":
                    foreach (var part in args[i + 1].Split(','))
                    {
                        if (part.Trim().Equals("top", StringComparison.OrdinalIgnoreCase)) _wfTop = true;
                        if (part.Trim().Equals("child", StringComparison.OrdinalIgnoreCase)) _wfChild = true;
                    }
                    break;
                case "--wf-loop": _wfLoop = true; break;
                case "--sett": _sett = args[i + 1]; break;
                case "--focus-setfocus": _focusOnSetFocus = true; break;
                case "--focus-catch": _focusCatch = 1; break;
                case "--focus-catchpost": _focusCatch = 2; break;
                case "--focus-mv": _focusCatch = 3; break;
                case "--close-var": int.TryParse(args[i + 1], out _closeVar); break;
                case "--cycles": int.TryParse(args[i + 1], out _cycles); break;
                case "--test-input": _testInput = true; break;
            }
        }

        _transparent = host.Equals("transparent", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrEmpty(_pagePath) || !File.Exists(_pagePath))
        {
            Console.WriteLine($"page not found: {_pagePath}");
            return 2;
        }
        if (string.IsNullOrEmpty(_userData))
            _userData = Path.Combine(Path.GetTempPath(), "panz-s3-udf");
        Directory.CreateDirectory(_userData);
        if (string.IsNullOrEmpty(_logPath))
            _logPath = Path.Combine(Path.GetTempPath(), "panz-s3.log");

        Console.WriteLine("== S3: official SDK, raw Win32 host, no AOT ==");
        Console.WriteLine($"page     = {_pagePath} ({new FileInfo(_pagePath).Length} B)");
        Console.WriteLine($"host     = {host}");
        Console.WriteLine($"frame    = {(_standardFrame ? "standard (系统标题栏+边框, 客户区 < 窗口)" : "custom (WM_NCCALCSIZE 返回 0, 客户区 = 整窗)")}");
        if (_wfTop || _wfChild)
            Console.WriteLine($"mimic    = top={_wfTop} child={_wfChild}  (WinForms 的 CS_DBLCLKS / WS_EX_CONTROLPARENT / WS_TABSTOP)");
        if (_wfLoop) Console.WriteLine("loop     = Application.Run (WinForms ThreadContext.RunMessageLoop)");
        Console.WriteLine($"settings = {_sett}");
        Console.WriteLine($"userdata = {_userData}");
        Console.WriteLine($"ctfmon before: {Ctfmon()}");

        try
        {
            var ver = CoreWebView2Environment.GetAvailableBrowserVersionString();
            Console.WriteLine($"browser  = {ver}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"RESULT: FAIL no webview2 runtime ({ex.GetType().Name})");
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
            // WinForms 注册的窗口类带 CS_DBLCLKS（探针实测 0x00000008），裸窗口默认 0。
            style = _wfTop ? Native.CS_DBLCLKS : 0,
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
            // WinForms Form 的扩展样式是 WS_EX_WINDOWEDGE | WS_EX_CONTROLPARENT | WS_EX_APPWINDOW。
            // 后者对无 owner 的顶层窗口无实际作用，只补 CONTROLPARENT。
            _wfTop ? Native.WS_EX_CONTROLPARENT : 0, WndClass, "panz S3 official",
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

        _controllerHost = hwnd;
        if (_transparent)
        {
            Native.GetClientRect(hwnd, out var crc);
            // 系统 STATIC 类当纯宿主：不绘图，消息全走 DefWindowProc。
            // --mimic child 时补上 WinForms 控件窗口的三个样式位：
            // style 实测 0x56010000 = WS_CHILD|WS_VISIBLE|WS_CLIPSIBLINGS|WS_CLIPCHILDREN|WS_TABSTOP。
            var childStyle = Native.WS_CHILD | Native.WS_VISIBLE;
            if (_wfChild) childStyle |= Native.WS_TABSTOP | Native.WS_CLIPSIBLINGS | Native.WS_CLIPCHILDREN;
            // --focus-setfocus 要用能拦 WM_SETFOCUS 的窗口过程，STATIC 类的系统过程拦不到，
            // 所以换成自己的窗口类 —— 这正是 WinForms 的 NativeWindow.Callback 在做的事。
            var childClass = _focusOnSetFocus ? WndClass : "STATIC";
            _controllerHost = Native.CreateWindowExW(
                Native.WS_EX_TRANSPARENT, childClass, "",
                childStyle,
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

        // 官方对照程序的顺序是「窗口已经显示、并且是前台窗口，才建 controller」。
        // Panz 反过来：先把 controller 建好、页面加载完才 Show。这一条是两者最后的结构差异。
        if (_visibleFirst)
        {
            Native.ShowWindow(hwnd, Native.SW_SHOW);
            Native.UpdateWindow(hwnd);
            Native.SetForegroundWindow(hwnd);
            Console.WriteLine("window shown before controller (visible-first)");
        }

        _ = RunAsync(hwnd);

        // WinForms 的消息循环（ThreadContext.RunMessageLoop）会对每条消息做预翻译，
        // 手写循环不会。窗口、样式、绑定全不变，只换泵 —— 唯一还没建模的结构差异。
        if (_wfLoop)
        {
            Application.Run(new ApplicationContext());
            return;
        }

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

            var env = await CoreWebView2Environment.CreateAsync(null, _userData, null);
            Console.WriteLine($"env ok, browser={env.BrowserVersionString}");

            var html = File.ReadAllText(_pagePath, Encoding.UTF8);

            for (var round = 0; round <= _rounds; round++)
            {
                var line = await OneRoundAsync(env, hwnd, html, round);
                Console.WriteLine(line);
                File.AppendAllText(_logPath, line + Environment.NewLine);
            }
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

    private static async Task<string> OneRoundAsync(
        CoreWebView2Environment env, IntPtr hwnd, string html, int round)
    {
        var before = CtfmonStat();

        var controller = await env.CreateCoreWebView2ControllerAsync(_controllerHost);
        _controller = controller;
        Native.GetClientRect(_controllerHost, out var rc);
        controller.Bounds = new Rectangle(0, 0, rc.right, rc.bottom);
        if (!_visibleFirst) controller.IsVisible = false;

        if (_transparent)
        {
            controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
        }

        var webView = controller.CoreWebView2;

        // 采样点①：controller 建好、还没加载页面。
        var afterCreate = CtfmonStat();
        Console.WriteLine($"  sample: afterCreate priv={afterCreate.Priv:N1}");

        // WinForms 控件不设任何 Settings —— S3 一直设着这三条，从没在 S3 上单独验过。
        // --sett none     全不设（和 WinForms 控件一致）
        // --sett no-nc    只关 IsNonClientRegionSupportEnabled
        // 默认 settle        保持三条全设（和之前的数据可比）
        if (_sett != "none")
        {
            if (_sett != "no-nc") webView.Settings.IsNonClientRegionSupportEnabled = true;
            webView.Settings.AreDefaultContextMenusEnabled = false;
            webView.Settings.AreBrowserAcceleratorKeysEnabled = false;
        }

        var navDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        webView.NavigationCompleted += (_, e) => navDone.TrySetResult(e.IsSuccess);

        webView.NavigateToString(html);
        var navOk = await navDone.Task.WaitAsync(TimeSpan.FromSeconds(60));

        if (!_visibleFirst) Native.ShowWindow(hwnd, Native.SW_SHOW);
        controller.IsVisible = true;
        if (!_transparent)
        {
            controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
        }

        await Task.Delay(2500);

        string dom;
        try
        {
            dom = await webView.ExecuteScriptAsync(
                "document.querySelectorAll('*').length + '|' + document.body.innerText.length");
        }
        catch (Exception ex) { dom = "<" + ex.GetType().Name + ">"; }

        // 采样点②：页面加载完、窗口在前台，用户还没点过。
        var afterLoad = CtfmonStat();
        Console.WriteLine($"  sample: afterLoad priv={afterLoad.Priv:N1}");

        // 失焦 → 聚焦，重复 _cycles 次。第 2 次起才是 Panz 真实用户的路径（点过页面再切回）。
        Native.SetForegroundWindow(hwnd);
        await Task.Delay(400);
        var focusOk = true; var blurOk = true;
        for (var cy = 0; cy < _cycles; cy++)
        {
            Native.ClickTaskbarBlank(0);
            await Task.Delay(700);
            blurOk = Native.ForegroundPid() != _myPid;
            Native.ClickBody(hwnd);
            await Task.Delay(700);
            focusOk = Native.ForegroundPid() == _myPid;
            await Task.Delay(1200);
        }

        // 输入对照：窗口型模式下同样的按键/IME 诊断，和 S4 composition 逐项比。
        if (_testInput)
        {
            var probe = await InputProbeAsync(webView);
            Console.WriteLine(probe);
        }

        var after = CtfmonStat();
        var crashed = before.Key != after.Key;

        // 关闭变体：context 已经建好之后，看哪种收尾能让 ctfmon 把它放掉。
        var cv = "plain";
        try
        {
            switch (_closeVar)
            {
                case 1:
                    await webView.ExecuteScriptAsync("(function(){var a=document.activeElement;if(a&&a.blur)a.blur();document.body.focus();return 'ok'})()");
                    cv = "jsblur"; break;
                case 2:
                    webView.NavigateToString("<html><body></body></html>");
                    await Task.Delay(1500);
                    cv = "blank"; break;
                case 3:
                    Native.ClickTaskbarBlank(0);
                    cv = "blurwin"; break;
                case 4:
                    controller.IsVisible = false;
                    cv = "invisible"; break;
                case 5:
                    await Task.Delay(2000);
                    cv = "idle2s"; break;
            }
        }
        catch (Exception ex) { cv = "<" + ex.GetType().Name + ">"; }
        await Task.Delay(800);

        controller.Close();
        _controller = null;
        Native.ShowWindow(hwnd, Native.SW_HIDE);
        await Task.Delay(1500);
        var afterClose = CtfmonStat();

        var tag = (_standardFrame ? "std" : "custom") + "/" + (_visibleFirst ? "visible-first" : "hidden-first");
        if (_wfTop || _wfChild) tag += "/mimic=" + (_wfTop ? "top" : "") + (_wfChild ? (_wfTop ? "+child" : "child") : "");
        if (_wfLoop) tag += "/wf-loop";
        if (_sett != "settle") tag += "/sett=" + _sett;
        if (_focusOnSetFocus) tag += "/focus-on-setfocus";
        if (_focusCatch != 0) tag += _focusCatch switch { 1 => "/catch+setfocus", 2 => "/catch+post", _ => "/post-mv" };
        if (_cycles != 1) tag += "/cycles=" + _cycles;
        tag += "/close=" + cv;
        return $"[{tag}] round {round}: blur={(blurOk ? "ok" : "FAIL")} focus={(focusOk ? "ok" : "FAIL")} " +
               $"nav={navOk} dom={dom}  setfocus={_setFocusCount} activate={_activateCount}  " +
               $"[create {afterCreate.Priv:N1} load {afterLoad.Priv:N1}]  " +
               $"ws {before.Ws:N1}->{after.Ws:N1}  priv {before.Priv:N1}->{after.Priv:N1}  afterClose={afterClose.Priv:N1}" +
               (crashed ? "  <== ctfmon CRASHED" : "");
    }

    /// <summary>键盘与 IME 诊断，代码与 S4 的 InputProbeAsync 逐行对应，只换宿主形态。</summary>
    private static async Task<string> InputProbeAsync(CoreWebView2 webView)
    {
        var sb = new StringBuilder();
        try
        {
            await webView.ExecuteScriptAsync(
                "(function(){var e=document.getElementById('inp');if(!e)return 'no-input';e.focus();e.value='';return 'focused';})()");
            await Task.Delay(600);

            var f = Native.GetFocus();
            var cls = new StringBuilder(256);
            if (f != IntPtr.Zero) Native.GetClassNameW(f, cls, cls.Capacity);
            Native.GetWindowRect(f, out var fr);
            Native.GetWindowThreadProcessId(f, out var fpid);
            sb.Append($"   input: focus=0x{f.ToInt64():X} cls={cls} " +
                      $"rect={fr.left},{fr.top},{fr.right - fr.left}x{fr.bottom - fr.top} pid={fpid}");

            // 只打双拼「你好」= nihc。不掺英文：混着打分不清哪一段进了 IME。
            var cleared = await webView.ExecuteScriptAsync(
                "(function(){var e=document.getElementById('inp');e.value='';e.focus();return e.value;})()");
            await Task.Delay(600);
            sb.Append($"\n   input: cleared={cleared}");
            sb.Append($"\n   ime: {ImeState(f)}");
            Native.TypeAscii("nihc");
            await Task.Delay(1200);
            var v2 = await webView.ExecuteScriptAsync("document.getElementById('inp').value");
            sb.Append($"\n   input: typed \"nihc\" -> value={v2}");
            sb.Append($"\n   ime: {ImeState(f)}");

            Native.KeyPress(0x20);
            await Task.Delay(1000);
            var v3 = await webView.ExecuteScriptAsync("document.getElementById('inp').value");
            sb.Append($"\n   input: after space -> value={v3}");
            sb.Append($"\n   ime: {ImeState(f)}");
        }
        catch (Exception ex) { sb.Append("\n   input probe threw: " + ex.Message); }
        return sb.ToString();
    }

    private static string ImeState(IntPtr hwnd)
    {
        var himc = Native.ImmGetContext(hwnd);
        if (himc == IntPtr.Zero) return "no ime context";
        try
        {
            var open = Native.ImmGetOpenStatus(himc);
            var buf = new StringBuilder(256);
            var n = Native.ImmGetCompositionStringW(himc, 0x0008, buf, 512);
            return $"himc ok open={open} comp=\"{(n > 0 ? buf.ToString() : "")}\" (len={n})";
        }
        finally { Native.ImmReleaseContext(hwnd, himc); }
    }

    // ---- ctfmon 采样（判据只认 PID）------------------------------
    private static (string Key, double Ws, double Priv) CtfmonStat()
    {
        Process[] ps;
        try { ps = Process.GetProcessesByName("ctfmon"); }
        catch { return ("none", 0, 0); }
        if (ps.Length == 0) return ("none", 0, 0);

        Array.Sort(ps, (a, b) => a.Id.CompareTo(b.Id));
        var key = string.Join(",", Array.ConvertAll(ps, p => p.Id));
        double ws = 0, priv = 0;
        foreach (var p in ps)
        {
            try
            {
                p.Refresh();
                ws += p.WorkingSet64 / 1048576.0;
                priv += p.PrivateMemorySize64 / 1048576.0;
            }
            catch { }
        }
        return (key, ws, priv);
    }

    private static string Ctfmon()
    {
        var (key, ws, _) = CtfmonStat();
        return key == "none" ? "none" : $"pid={key} ws={ws:N1}MB";
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            // 客户区 = 整窗，非客户区为零 —— Panz 的形态。
            // --frame standard 时整段跳过，退回系统默认（有标题栏 + 边框的客户区）。
            case Native.WM_NCCALCSIZE:
                if (!_standardFrame && wParam != IntPtr.Zero) return IntPtr.Zero;
                break;

            case UiSynchronizationContext.WM_RUN_CALLBACK:
                UiSynchronizationContext.Current?.Drain();
                return IntPtr.Zero;
            // WinForms 的 WebView2 控件在 OnGotFocus 里调 MoveFocus(_lastMoveFocusReason)，
            // 而 OnGotFocus 是 Control.WndProc 收到 WM_SETFOCUS 才触发的。
            // 之前复刻的「建完 controller 立刻 MoveFocus」是抢着调，时机不一样。
            case Native.WM_SETFOCUS:
                if (_focusOnSetFocus || _focusCatch == 1)
                {
                    _setFocusCount++;
                    try { _controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); }
                    catch (Exception ex) { Console.WriteLine("MoveFocus on WM_SETFOCUS threw: " + ex.Message); }
                }
                break;
            // 顶层被激活（含从任务栏点回来）。WinForms 控件实测零增量的那条路：
            // 在系统把焦点交给被点的 Chromium 子窗口之前，先由宿主接住 Win32 焦点，
            // 再用 MoveFocus 把文档焦点转交过去 —— Chromium 就不走 WM_SETFOCUS 那条路。
            case Native.WM_ACTIVATE:
                if (_focusCatch != 0 && wParam != IntPtr.Zero)
                {
                    _activateCount++;
                    try
                    {
                        if (_focusCatch == 1 || _focusCatch == 2)
                        {
                            var prev = Native.GetFocus();
                            var now = Native.SetFocus(hwnd);
                            Console.WriteLine($"focus-catch: WM_ACTIVATE SetFocus(top) prev=0x{prev:X} now=0x{now:X}");
                        }
                        if (_focusCatch == 2 || _focusCatch == 3)
                        {
                            SynchronizationContext.Current?.Post(_ =>
                            {
                                try { _controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); }
                                catch (Exception ex) { Console.WriteLine("MoveFocus posted threw: " + ex.Message); }
                            }, null);
                        }
                    }
                    catch (Exception ex) { Console.WriteLine("focus-catch threw: " + ex.Message); }
                }
                break;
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
    public const int WS_CLIPSIBLINGS = 0x04000000;
    public const int WS_CHILD = 0x40000000;
    public const int WS_VISIBLE = 0x10000000;
    public const int WS_TABSTOP = 0x00010000;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_CONTROLPARENT = 0x00010000;
    public const uint CS_DBLCLKS = 0x0008;
    public const int SW_SHOW = 5;
    public const int SW_RESTORE = 9;
    public const int SW_HIDE = 0;
    public const uint WM_DESTROY = 0x0002;
    public const uint WM_SETFOCUS = 0x0007;
    public const uint WM_ACTIVATE = 0x0006;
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
    [DllImport("user32.dll")] public static extern IntPtr SetFocus(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetFocus();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECTI r);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out RECTI r);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flag, int dx, int dy, uint data, IntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
    [DllImport("user32.dll")] public static extern uint MapVirtualKeyW(uint code, uint mapType);
    [DllImport("imm32.dll")] public static extern IntPtr ImmGetContext(IntPtr hwnd);
    [DllImport("imm32.dll")] public static extern bool ImmReleaseContext(IntPtr hwnd, IntPtr himc);
    [DllImport("imm32.dll")] public static extern bool ImmGetOpenStatus(IntPtr himc);
    [DllImport("imm32.dll", CharSet = CharSet.Unicode)]
    public static extern int ImmGetCompositionStringW(IntPtr himc, int index, StringBuilder buf, int len);

    /// <summary>发真实按键（走系统输入队列，和用户按键同一条路）。只支持 ASCII 小写。</summary>
    public static void TypeAscii(string s)
    {
        foreach (var ch in s)
        {
            var vk = (byte)char.ToUpperInvariant(ch);
            var scan = (byte)MapVirtualKeyW(vk, 0);
            keybd_event(vk, scan, 0, IntPtr.Zero);
            Thread.Sleep(40);
            keybd_event(vk, scan, 2, IntPtr.Zero);
            Thread.Sleep(80);
        }
    }

    public static void KeyPress(byte vk)
    {
        var scan = (byte)MapVirtualKeyW(vk, 0);
        keybd_event(vk, scan, 0, IntPtr.Zero);
        Thread.Sleep(40);
        keybd_event(vk, scan, 2, IntPtr.Zero);
    }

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

    /// <summary>点窗口正中间 —— 必定落在 WebView 子窗口里，就是触发增量的那个动作。</summary>
    public static bool ClickBody(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var r)) return false;
        ClickAt((r.left + r.right) / 2, (r.top + r.bottom) / 2);
        return true;
    }

    // 与 tools/repro-ctfmon.ps1 同一套：先找外壳自己的空白，再退到任务按钮容器；
    // 托盘按类名精确排除（"Shell_TrayWnd" 自己含 Tray）。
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
