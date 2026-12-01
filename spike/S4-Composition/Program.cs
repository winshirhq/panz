using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Web.WebView2.Core;

namespace Panz.S4;

/// <summary>
/// S4 探针：CompositionController（visual hosting）最小验证。**不 AOT**（官方 SDK 在 AOT 下起不来）。
///
/// 唯一要回答的问题：WebView 不占自己的 HWND 之后，ctfmon 还会不会每会话 +4 MB。
///
/// 为什么值得试（2026-11-30 定案的事实）：窗口型 controller 下，每会话恰好一次 +4 MB，
/// 条件 =「页面被真实鼠标点击过」+「之后一次失焦→恢复」。判定为 Chromium 为这个 WebView
/// 建 TSF document context 的固定成本，ctfmon 建了不释放，宿主侧没有任何 API 能让它放手。
///
/// composition 模式下 WebView 不再有 Chromium 自己的子窗口，鼠标由宿主经
/// ICoreWebView2CompositionController::SendMouseInput 注入 —— 若那条 WM_SETFOCUS 路径
/// 是必要条件，这里的增量应当消失。若照样 +4，就跟 HWND 无关，这条路封死。
///
/// 判据和 S3 一致：每轮外部 kill ctfmon 归零，只看私有提交增量，每会话做 N 次
/// 失焦→聚焦并逐次采样（用户给的两条崩溃路径都是每会话多次）。
///
/// 开关：
///   --cycles N      每会话做几次失焦→聚焦（默认 3）
///   --rounds N      进程内重复建 controller 的轮数（默认 0，即只做一轮）
///   --mv none|post|sync   激活时怎么把文档焦点交给 WebView（默认 post，等价 S3 的 catchpost）
///   --no-catch      WM_ACTIVATE 里不 SetFocus(宿主)
/// </summary>
internal static class Program
{
    private const string WndClass = "PanzS4Composition";

    private static readonly ManualResetEventSlim Done = new(false);
    private static readonly Native.WndProcDelegate WndProcRef = WndProc;

    private static string? _error;
    private static string _pagePath = "";
    private static string _userData = "";
    private static string _logPath = "";
    private static int _cycles = 3;
    private static int _rounds;
    private static string _mv = "post";
    private static bool _catch = true;
    private static bool _testInput;
    private static int _myPid;

    private static IntPtr _hwnd;
    private static CoreWebView2CompositionController? _cc;
    private static int _activateCount;
    private static int _setFocusCount;
    private static int _mouseMsgs;

    [STAThread]
    private static int Main(string[] args)
    {
        Native.SetProcessDPIAware();
        _myPid = Environment.ProcessId;

        foreach (var a in args)
        {
            if (a == "--no-catch") _catch = false;
            if (a == "--test-input") _testInput = true;
        }

        for (var i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--page": _pagePath = args[i + 1]; break;
                case "--userdata": _userData = args[i + 1]; break;
                case "--log": _logPath = args[i + 1]; break;
                case "--cycles": int.TryParse(args[i + 1], out _cycles); break;
                case "--rounds": int.TryParse(args[i + 1], out _rounds); break;
                case "--mv": _mv = args[i + 1]; break;
            }
        }

        if (_pagePath.Length == 0 || _userData.Length == 0)
        {
            Console.WriteLine("usage: PanzS4Composition --page <html> --userdata <dir> [--log <file>] " +
                              "[--cycles N] [--rounds N] [--mv none|post|sync] [--no-catch]");
            return 2;
        }

        var uiThread = new Thread(UiThreadMain) { IsBackground = false };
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

        // 普通顶层窗口。composition 模式下页面画在我们自己的 visual 上，
        // 窗口本身不需要任何特殊样式 —— 这正是要验的形态差异。
        _hwnd = Native.CreateWindowExW(
            0, WndClass, "panz S4 composition",
            Native.WS_OVERLAPPEDWINDOW | Native.WS_CLIPCHILDREN,
            120, 120, 1100, 760,
            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            _error = $"CreateWindowExW failed, err={Marshal.GetLastWin32Error()}";
            Done.Set();
            return;
        }

        var ctx = new UiSynchronizationContext(_hwnd);
        SynchronizationContext.SetSynchronizationContext(ctx);

        Native.ShowWindow(_hwnd, Native.SW_SHOW);
        Native.UpdateWindow(_hwnd);
        Native.SetForegroundWindow(_hwnd);

        _ = RunAsync(_hwnd);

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
                if (_logPath.Length > 0) File.AppendAllText(_logPath, line + Environment.NewLine);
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

        // ---- DirectComposition：device → target(挂 hwnd) → visual(作为 RootVisualTarget) ----
        using var dcomp = DComp.CreateDevice();
        using var target = dcomp.CreateTarget(hwnd);
        using var visual = dcomp.CreateVisual();
        target.SetRoot(visual.Ptr);
        dcomp.Commit();

        var cc = await env.CreateCoreWebView2CompositionControllerAsync(hwnd);
        _cc = cc;

        Native.GetClientRect(hwnd, out var rc);
        cc.Bounds = new Rectangle(0, 0, rc.right, rc.bottom);
        // RootVisualTarget 是 object，SDK 内部按 IUnknown 传给原生接口。
        var visualObject = Marshal.GetObjectForIUnknown(visual.Ptr);
        cc.RootVisualTarget = visualObject;
        dcomp.Commit();

        cc.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
        cc.IsVisible = true;

        // 采样点①：controller 建好、visual 挂上，还没加载页面。
        var afterCreate = CtfmonStat();
        Console.WriteLine($"  sample: afterCreate priv={afterCreate.Priv:N1}");

        var webView = cc.CoreWebView2;
        webView.Settings.AreDefaultContextMenusEnabled = false;
        webView.Settings.AreBrowserAcceleratorKeysEnabled = false;

        var navDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        webView.NavigationCompleted += (_, e) => navDone.TrySetResult(e.IsSuccess);
        webView.NavigateToString(html);
        var navOk = await navDone.Task.WaitAsync(TimeSpan.FromSeconds(60));

        Native.SetForegroundWindow(hwnd);
        await Task.Delay(2200);

        // 采样点②：页面加载完、窗口在前台，用户还没点过。
        var afterLoad = CtfmonStat();
        Console.WriteLine($"  sample: afterLoad priv={afterLoad.Priv:N1}");

        var tree = DumpChildren(hwnd);
        Console.WriteLine($"window tree:\n{tree}");
        if (_logPath.Length > 0)
            File.AppendAllText(_logPath, $"window tree:{Environment.NewLine}{tree}{Environment.NewLine}");

        string dom;
        try
        {
            dom = await webView.ExecuteScriptAsync(
                "document.querySelectorAll('*').length + '|' + document.body.innerText.length");
        }
        catch (Exception ex) { dom = "<" + ex.GetType().Name + ">"; }

        Console.WriteLine($"nav={navOk} dom={dom} bounds={rc.right}x{rc.bottom}");

        var tag = $"[comp/{_mv}{(_catch ? "" : "/nocatch")}]";
        var sb = new StringBuilder();
        sb.Append($"{tag} round {round}: nav={navOk} dom={dom}  boot={before.Priv:N1}");

        for (var c = 1; c <= _cycles; c++)
        {
            Native.ClickTaskbarBlank(0);
            await Task.Delay(800);
            var blurOk = Native.ForegroundPid() != _myPid;

            var hit = Native.ClickBody(hwnd);
            await Task.Delay(800);
            var focusOk = Native.ForegroundPid() == _myPid;
            var winFocus = DescribeFocus(hwnd);

            await Task.Delay(700);
            var mid = CtfmonStat();
            sb.Append($"\n   c{c}: blur={blurOk}/{hit} focus={focusOk} wf={winFocus} priv={mid.Priv:N1}");
        }

        var after = CtfmonStat();
        var crashed = before.Key != after.Key;

        // 输入验证：composition 模式下 WebView 没有能收键盘的可见窗口，键盘到底能不能用
        // 是这条路能不能落地的前提，比 ctfmon 数据还关键。
        if (_testInput)
        {
            var typed = await InputProbeAsync(webView);
            Console.WriteLine(typed);
            if (_logPath.Length > 0) File.AppendAllText(_logPath, typed + Environment.NewLine);
        }

        string clicks;
        try { clicks = await webView.ExecuteScriptAsync("String(window.__clicks ? window.__clicks() : 'n/a')"); }
        catch { clicks = "?"; }

        var line = sb.ToString() +
                   $"\n   total: priv {before.Priv:N1} -> {after.Priv:N1} (+{after.Priv - before.Priv:N1})" +
                   $"  [create {afterCreate.Priv:N1} load {afterLoad.Priv:N1}]" +
                   $"  ws {before.Ws:N1} -> {after.Ws:N1}  act={_activateCount} setfocus={_setFocusCount}" +
                   $" mouseMsgs={_mouseMsgs} clicks={clicks}" +
                   (crashed ? "  <== ctfmon CRASHED" : "");

        // 拆掉这一轮，给下一轮干净起点。
        try { cc.RootVisualTarget = null; } catch { }
        _cc = null;
        try { cc.Close(); } catch { }

        return line;
    }

    /// <summary>
    /// 键盘通路验证。composition 模式下 WebView 只有一个 0x0 的 Chrome_WidgetWin_0，
    /// 如果键盘进不去，这条路对 Panz 就不可用（搜索框、规则编辑框都要打字）。
    /// </summary>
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

            Native.KeyPress(0x20); // 空格：选第一个候选
            await Task.Delay(1000);
            var v3 = await webView.ExecuteScriptAsync("document.getElementById('inp').value");
            sb.Append($"\n   input: after space -> value={v3}");
            sb.Append($"\n   ime: {ImeState(f)}");
        }
        catch (Exception ex)
        {
            sb.Append("\n   input probe threw: " + ex.Message);
        }
        return sb.ToString();
    }

    /// <summary>读焦点窗口的 IME 上下文与组合串 —— 判断中文输入到底有没有接管。</summary>
    private static string ImeState(IntPtr hwnd)
    {
        var himc = Native.ImmGetContext(hwnd);
        if (himc == IntPtr.Zero) return "no ime context";
        try
        {
            var open = Native.ImmGetOpenStatus(himc);
            var sb = new StringBuilder(256);
            var n = Native.ImmGetCompositionStringW(himc, 0x0008 /*GCS_COMPSTR*/, sb, 512);
            var comp = n > 0 ? sb.ToString() : "";
            return $"himc ok open={open} comp=\"{comp}\" (len={n})";
        }
        finally { Native.ImmReleaseContext(hwnd, himc); }
    }

    private static string DescribeFocus(IntPtr self)    {
        var f = Native.GetFocus();
        if (f == IntPtr.Zero) return "0";
        if (f == self) return "self";
        var sb = new StringBuilder(256);
        Native.GetClassNameW(f, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string DumpChildren(IntPtr parent)
    {
        var sb = new StringBuilder();
        sb.Append("  top = 0x").Append(parent.ToInt64().ToString("X"));
        Native.EnumChildWindows(parent, (child, _) =>
        {
            var cls = new StringBuilder(256);
            Native.GetClassNameW(child, cls, cls.Capacity);
            Native.GetWindowRect(child, out var r);
            sb.Append('\n').Append("  child = 0x").Append(child.ToInt64().ToString("X"))
              .Append(" cls=").Append(cls)
              .Append(" rect=").Append($"{r.left},{r.top},{r.right - r.left}x{r.bottom - r.top}")
              .Append(" visible=").Append(Native.IsWindowVisible(child));
            return true;
        }, IntPtr.Zero);
        return sb.ToString();
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case UiSynchronizationContext.WM_RUN_CALLBACK:
                // async 续体（Task.Delay / await）全靠这条消息回到 UI 线程，漏了会卡死。
                if (SynchronizationContext.Current is UiSynchronizationContext uic) uic.Drain();
                break;
            case Native.WM_MOUSEMOVE:
                ForwardMouse(CoreWebView2MouseEventKind.Move, CoreWebView2MouseEventVirtualKeys.None, lParam);
                break;
            case Native.WM_LBUTTONDOWN:
                Native.SetFocus(hwnd);
                ForwardMouse(CoreWebView2MouseEventKind.LeftButtonDown, CoreWebView2MouseEventVirtualKeys.LeftButton, lParam);
                break;
            case Native.WM_LBUTTONUP:
                ForwardMouse(CoreWebView2MouseEventKind.LeftButtonUp, CoreWebView2MouseEventVirtualKeys.None, lParam);
                break;
            case Native.WM_RBUTTONDOWN:
                ForwardMouse(CoreWebView2MouseEventKind.RightButtonDown, CoreWebView2MouseEventVirtualKeys.RightButton, lParam);
                break;
            case Native.WM_RBUTTONUP:
                ForwardMouse(CoreWebView2MouseEventKind.RightButtonUp, CoreWebView2MouseEventVirtualKeys.None, lParam);
                break;
            case Native.WM_SETFOCUS:
                _setFocusCount++;
                break;
            case Native.WM_ACTIVATE:
                // 低位是 WA_ACTIVE/WA_CLICKACTIVE，0 为失活；高位是最小化标志。
                if (((long)wParam & 0xFFFF) != 0)
                {
                    _activateCount++;
                    if (_catch) Native.SetFocus(hwnd);
                    if (_mv == "sync")
                    {
                        try { _cc?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); } catch { }
                    }
                    else if (_mv == "post")
                    {
                        SynchronizationContext.Current?.Post(_ =>
                        {
                            try { _cc?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); } catch { }
                        }, null);
                    }
                }
                break;
            case Native.WM_DESTROY:
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void ForwardMouse(CoreWebView2MouseEventKind kind, CoreWebView2MouseEventVirtualKeys vk, IntPtr lParam)
    {
        var cc = _cc;
        if (cc is null) return;

        var x = (short)((long)lParam & 0xFFFF);
        var y = (short)(((long)lParam >> 16) & 0xFFFF);
        _mouseMsgs++;
        try { cc.SendMouseInput(kind, vk, 0, new Point(x, y)); }
        catch (Exception ex) { Console.WriteLine($"SendMouseInput({kind}) threw: {ex.Message}"); }
    }

    private sealed record CtfmonSample(string Key, double Ws, double Priv);

    private static CtfmonSample CtfmonStat()
    {
        var procs = Process.GetProcessesByName("ctfmon");
        if (procs.Length == 0) return new CtfmonSample("none", 0, 0);
        var p = procs[0];
        try
        {
            p.Refresh();
            return new CtfmonSample(p.Id.ToString(), p.WorkingSet64 / 1048576.0, p.PrivateMemorySize64 / 1048576.0);
        }
        catch { return new CtfmonSample("err", 0, 0); }
    }
}

internal sealed class UiSynchronizationContext : SynchronizationContext
{
    public const uint WM_RUN_CALLBACK = 0x8000 + 1;

    private readonly IntPtr _hwnd;
    private readonly int _uiThreadId = Environment.CurrentManagedThreadId;
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

    public UiSynchronizationContext(IntPtr hwnd) => _hwnd = hwnd;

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

// ---------------------------------------------------------------------------
// DirectComposition / D3D11
// ---------------------------------------------------------------------------

[ComImport, Guid("C37EA93A-E7AA-450D-B16F-9746CB0407F3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDCompositionDevice
{
    [PreserveSig] int Commit();
    [PreserveSig] int WaitForCommitCompletion();
    [PreserveSig] int GetFrameStatistics(IntPtr statistics);
    // 用 IntPtr 收，不用 out 接口 —— out 接口会立刻 QI，失败时报错信息看不出是哪一步。
    [PreserveSig] int CreateTargetForHwnd(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool topmost, out IntPtr target);
    [PreserveSig] int CreateVisual(out IntPtr visual);
}

internal sealed class DCompTarget : IDisposable
{
    private readonly IntPtr _p;

    public DCompTarget(IntPtr p) => _p = p;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetRootFn(IntPtr self, IntPtr visual);

    /// <summary>IDCompositionTarget::SetRoot —— IUnknown 三个方法之后的第一条，vtable 索引 3。</summary>
    public void SetRoot(IntPtr visual)
    {
        var fn = Marshal.GetDelegateForFunctionPointer<SetRootFn>(Vtable(_p, 3));
        var hr = fn(_p, visual);
        if (hr != 0) throw new InvalidOperationException($"IDCompositionTarget::SetRoot failed, hr=0x{hr:X}");
    }

    internal static IntPtr Vtable(IntPtr p, int index)
        => Marshal.ReadIntPtr(Marshal.ReadIntPtr(p), index * IntPtr.Size);

    public void Dispose()
    {
        if (_p != IntPtr.Zero) Marshal.Release(_p);
    }
}

/// <summary>只是 RootVisualTarget 的载体，本探针不调它的任何方法。</summary>
internal sealed class DCompVisual : IDisposable
{
    public DCompVisual(IntPtr p) => Ptr = p;

    public IntPtr Ptr { get; private set; }

    public void Dispose()
    {
        if (Ptr != IntPtr.Zero) { Marshal.Release(Ptr); Ptr = IntPtr.Zero; }
    }
}

internal sealed class DComp : IDisposable
{
    private static readonly Guid IID_IDCompositionDevice = new("C37EA93A-E7AA-450D-B16F-9746CB0407F3");
    private static readonly Guid IID_IDCompositionVisual = new("4D93059D-097B-4651-9A60-F0F25116E2F3");
    private static readonly Guid IID_IDXGIDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");

    private readonly IDCompositionDevice _device;
    private readonly IntPtr _d3d;

    private DComp(IDCompositionDevice device, IntPtr d3d)
    {
        _device = device;
        _d3d = d3d;
    }

    public static DComp CreateDevice()
    {
        // 先建 D3D11 设备：DCompositionCreateDevice2 没有 rendering device 时建不出 surface，
        // WebView2 的渲染树挂不上。
        var d3d = IntPtr.Zero;
        foreach (var driver in new[] { 1 /*HARDWARE*/, 5 /*WARP*/ })
        {
            var hr = Native.D3D11CreateDevice(IntPtr.Zero, driver, IntPtr.Zero, 0,
                IntPtr.Zero, 0, 7, out d3d, out _, out _);
            if (hr >= 0 && d3d != IntPtr.Zero) break;
            d3d = IntPtr.Zero;
        }
        if (d3d == IntPtr.Zero)
            throw new InvalidOperationException("D3D11CreateDevice failed (hardware + WARP)");

        var hrQi = Marshal.QueryInterface(d3d, in IID_IDXGIDevice, out var dxgi);
        if (hrQi != 0 || dxgi == IntPtr.Zero)
            throw new InvalidOperationException($"QueryInterface(IDXGIDevice) failed, hr=0x{hrQi:X}");

        var hrDev = Native.DCompositionCreateDevice2(dxgi, in IID_IDCompositionDevice, out var pDev);
        Marshal.Release(dxgi);
        if (hrDev != 0 || pDev == IntPtr.Zero)
            throw new InvalidOperationException($"DCompositionCreateDevice2 failed, hr=0x{hrDev:X}");

        var device = (IDCompositionDevice)Marshal.GetObjectForIUnknown(pDev);
        Marshal.Release(pDev);
        return new DComp(device, d3d);
    }

    public DCompTarget CreateTarget(IntPtr hwnd)
    {
        var hr = _device.CreateTargetForHwnd(hwnd, true, out var pTarget);
        if (hr != 0) throw new InvalidOperationException($"CreateTargetForHwnd failed, hr=0x{hr:X}");
        Console.WriteLine($"  dcomp: target ptr=0x{pTarget.ToInt64():X}");
        return new DCompTarget(pTarget);
    }

    public DCompVisual CreateVisual()
    {
        var hr = _device.CreateVisual(out var pVisual);
        if (hr != 0) throw new InvalidOperationException($"CreateVisual failed, hr=0x{hr:X}");
        var hrQi = Marshal.QueryInterface(pVisual, in IID_IDCompositionVisual, out var pItf);
        Console.WriteLine($"  dcomp: visual ptr=0x{pVisual.ToInt64():X} qi=0x{hrQi:X}");
        if (hrQi != 0)
        {
            Marshal.Release(pVisual);
            throw new InvalidOperationException($"CreateVisual 返回的对象不支持 IDCompositionVisual, hr=0x{hrQi:X}");
        }
        Marshal.Release(pVisual);
        return new DCompVisual(pItf);
    }

    public void Commit()
    {
        var hr = _device.Commit();
        if (hr != 0) throw new InvalidOperationException($"Commit failed, hr=0x{hr:X}");
    }

    public void Dispose()
    {
        if (Marshal.IsComObject(_device)) Marshal.ReleaseComObject(_device);
        if (_d3d != IntPtr.Zero) Marshal.Release(_d3d);
    }
}

internal static class Native
{
    public const int WS_OVERLAPPEDWINDOW = 0x00CF0000;
    public const int WS_CLIPCHILDREN = 0x02000000;
    public const int SW_SHOW = 5;
    public const int COLOR_WINDOW = 5;
    public const int IDC_ARROW = 32512;

    public const uint WM_DESTROY = 0x0002;
    public const uint WM_ACTIVATE = 0x0006;
    public const uint WM_SETFOCUS = 0x0007;
    public const uint WM_MOUSEMOVE = 0x0200;
    public const uint WM_LBUTTONDOWN = 0x0201;
    public const uint WM_LBUTTONUP = 0x0202;
    public const uint WM_RBUTTONDOWN = 0x0204;
    public const uint WM_RBUTTONUP = 0x0205;

    public delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    public delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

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
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);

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

    [DllImport("user32.dll")]
    public static extern bool EnumChildWindows(IntPtr parent, EnumChildProc proc, IntPtr lParam);

    [DllImport("d3d11.dll")]
    public static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software,
        uint flags, IntPtr pFeatureLevels, uint featureLevels, uint sdkVersion,
        out IntPtr device, out int featureLevel, out IntPtr context);

    [DllImport("dcomp.dll")]
    public static extern int DCompositionCreateDevice2(IntPtr renderingDevice, in Guid iid, out IntPtr device);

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
            keybd_event(vk, scan, 2 /*KEYEVENTF_KEYUP*/, IntPtr.Zero);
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

    /// <summary>点窗口正中间 —— composition 模式下这一下会进宿主 WndProc，再由宿主转发给 WebView。</summary>
    public static bool ClickBody(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var r)) return false;
        ClickAt((r.left + r.right) / 2, (r.top + r.bottom) / 2);
        return true;
    }

    // 与 repro-ctfmon.ps1 同一套：先找外壳自己的空白，再退到任务按钮容器；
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
