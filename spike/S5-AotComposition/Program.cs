using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using DirectN;
// 两个 ComObject 同名：Marshalling 的和 DirectN 的。这里要的是 DirectN 那个。
using ComObject = DirectN.Extensions.Com.ComObject;
using WebView2;
using WebView2.Utilities;

namespace Panz.S5;

/// <summary>
/// S5 探针：NativeAOT + WebView2Aot + 自写 DirectComposition，验证 composition controller 能不能在 AOT 下跑起来。
///
/// 背景：S4（JIT）已经证明 composition 下 ctfmon 零增长，但 S4 用 ComImport + Marshal.GetObjectForIUnknown，
/// 这两样 AOT 都不支持。Panz 是 AOT 单文件，所以这一步是硬风险。见 MEMORY-ctfmon.md §12。
///
/// 只验三件事：建 controller（WebView2Aot）、建 visual（GeneratedComInterface）、页面真的画出来（截图）。
/// 鼠标/键盘/IME 在 S4 已经验过，和 AOT 无关，这里不做。
/// </summary>
internal static class Program
{
    private const string WndClass = "PanzS5AotComp";

    private static readonly ManualResetEventSlim Done = new(false);
    private static readonly Native.WndProcDelegate WndProcRef = WndProc;

    private static string? _error;
    private static string _pagePath = "";
    private static string _userData = "";
    private static string _shotPath = "";
    private static IntPtr _hwnd;

    [STAThread]
    private static int Main(string[] args)
    {
        Native.SetProcessDPIAware();

        for (var i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--page": _pagePath = args[i + 1]; break;
                case "--userdata": _userData = args[i + 1]; break;
                case "--shot": _shotPath = args[i + 1]; break;
            }
        }

        Console.WriteLine($"AOT = {IsAot()}");
        Console.WriteLine($"pid = {Environment.ProcessId}");

        if (_pagePath.Length == 0 || _userData.Length == 0)
        {
            Console.WriteLine("usage: PanzS5AotComp --page <html> --userdata <dir> [--shot <bmp>]");
            return 2;
        }

        var ui = new Thread(UiThreadMain) { IsBackground = false };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();

        if (!Done.Wait(TimeSpan.FromMinutes(5)))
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

    /// <summary>AOT 下 Assembly.Location 为空。</summary>
    private static bool IsAot() => string.IsNullOrEmpty(typeof(Program).Assembly.Location);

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

        _hwnd = Native.CreateWindowExW(0, WndClass, "panz S5 AOT composition",
            Native.WS_OVERLAPPEDWINDOW | Native.WS_CLIPCHILDREN,
            120, 120, 1100, 760, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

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
            var before = CtfmonStat();

            // ---- 1. DirectComposition（AOT 下用 GeneratedComInterface）----
            var dcomp = DComp.Create();
            Console.WriteLine("dcomp: device ok");

            var target = dcomp.CreateTarget(hwnd);
            Console.WriteLine("dcomp: target ok");

            var visual = dcomp.CreateVisual();
            Console.WriteLine($"dcomp: visual ok = 0x{visual:X}");

            dcomp.SetRoot(target, visual);
            dcomp.Commit();
            Console.WriteLine("dcomp: committed");

            // ---- 2. composition controller（WebView2Aot）----
            var env = await WebView2.Functions.CreateCoreWebView2EnvironmentWithOptionsAsync(
                null, _userData, null);
            if (env is null) throw new InvalidOperationException("CreateCoreWebView2EnvironmentWithOptionsAsync returned null");
            Console.WriteLine($"env ok = {env.Object.BrowserVersionString}");

            var cc = await env.CreateCoreWebView2CompositionControllerAsync(new HWND(hwnd));
            if (cc is null) throw new InvalidOperationException("CreateCoreWebView2CompositionControllerAsync returned null");
            Console.WriteLine($"controller ok = 0x{cc.Object.GetType().Name}");

            // Bounds / CoreWebView2 定义在 ICoreWebView2Controller 上，composition controller 从它继承。
            var ctrl = cc.As<ICoreWebView2Controller>()?.Object
                ?? throw new InvalidOperationException("composition controller 不是 ICoreWebView2Controller");
            Native.GetClientRect(hwnd, out var rc);
            ctrl.Bounds = new RECT(0, 0, rc.right, rc.bottom);

            // 把 visual 交给 WebView2。RootVisualTarget 是 IUnknown，
            // 从原始指针包一层 DirectN 的对象 —— AOT 下不能走 Marshal.GetObjectForIUnknown。
            var rootVisual = ComObject.FromPointer<IUnknown>(visual);
            cc.Object.RootVisualTarget = rootVisual.Object;
            dcomp.Commit();
            Console.WriteLine("controller: RootVisualTarget set");

            var core = ctrl.CoreWebView2;
            if (core is null) throw new InvalidOperationException("CoreWebView2 null");
            core.Object.Settings.AreDefaultContextMenusEnabled = false;

            // 不订阅事件、不跑 ExecuteScript：这两样在 WebView2Aot 里都是异步回调式的，
            // 和本探针要验的东西无关。等页面画出来，用截图判断就行。
            var html = await File.ReadAllTextAsync(_pagePath, Encoding.UTF8);
            core.Object.NavigateToString(html);
            Native.SetForegroundWindow(hwnd);
            await Task.Delay(6000);

            DumpChildren(hwnd);

            // ---- 3. 截图：证明 visual 真的画上了 ----
            if (_shotPath.Length > 0)
            {
                Native.CaptureWindow(hwnd, _shotPath);
                Console.WriteLine($"shot = {_shotPath}");
            }

            var after = CtfmonStat();
            Console.WriteLine($"ctfmon: priv {before.Priv:N1} -> {after.Priv:N1} " +
                              $"pid {before.Key} -> {after.Key}");

            Console.WriteLine("RESULT: OK");
        }
        catch (Exception ex)
        {
            _error = ex.ToString();
            Console.WriteLine("RESULT: FAIL");
        }
        finally
        {
            Done.Set();
            Native.PostQuitMessage(0);
        }
    }

    private static string DumpChildren(IntPtr parent)
    {
        var sb = new StringBuilder();
        Native.EnumChildWindows(parent, (child, _) =>
        {
            var cls = new StringBuilder(256);
            Native.GetClassNameW(child, cls, cls.Capacity);
            Native.GetWindowRect(child, out var r);
            sb.Append($"  child = 0x{child.ToInt64():X} cls={cls} " +
                      $"rect={r.left},{r.top},{r.right - r.left}x{r.bottom - r.top}\n");
            return true;
        }, IntPtr.Zero);
        Console.Write(sb.ToString());
        return sb.ToString();
    }


    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case UiSynchronizationContext.WM_RUN_CALLBACK:
                if (SynchronizationContext.Current is UiSynchronizationContext uic) uic.Drain();
                break;
            case Native.WM_DESTROY:
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private sealed record CtfmonSample(string Key, double Priv);

    private static CtfmonSample CtfmonStat()
    {
        var ps = Process.GetProcessesByName("ctfmon");
        if (ps.Length == 0) return new CtfmonSample("none", 0);
        try
        {
            ps[0].Refresh();
            return new CtfmonSample(ps[0].Id.ToString(), ps[0].PrivateMemorySize64 / 1048576.0);
        }
        catch { return new CtfmonSample("err", 0); }
    }
}

// ---------------------------------------------------------------------------
// DirectComposition：AOT 下只能用 GeneratedComInterface（ComImport 不可用）。
// 方法只用 nint，避免任何需要封送的参数类型 —— 这一层要的是"能跑"，不是"好用"。
// ---------------------------------------------------------------------------

// ---------------------------------------------------------------------------
// DirectComposition：AOT 下只能用 GeneratedComInterface（ComImport 在 AOT 下不可用）。
// 接口方法顺序 = vtable 顺序，前三个槽由 IUnknown 占掉：
//   3 Commit / 4 WaitForCommitCompletion / 5 GetFrameStatistics /
//   6 CreateTargetForHwnd / 7 CreateVisual
// 手写函数指针数错一位会静默调成 WaitForCommitCompletion（S_OK 但不写 out 参数），
// 所以这里交给生成器算。
// ---------------------------------------------------------------------------

[GeneratedComInterface]
[Guid("C37EA93A-E7AA-450D-B16F-9746CB0407F3")]
internal partial interface IDCompositionDevice
{
    [PreserveSig] int Commit();
    [PreserveSig] int WaitForCommitCompletion();
    [PreserveSig] int GetFrameStatistics(IntPtr statistics);
    [PreserveSig] int CreateTargetForHwnd(IntPtr hwnd, int topmost, out IntPtr target);
    [PreserveSig] int CreateVisual(out IntPtr visual);
}

[GeneratedComInterface]
[Guid("EACDD04C-117E-4E17-88F4-D1B12B0E3D89")]
internal partial interface IDCompositionTarget
{
    [PreserveSig] int SetRoot(IntPtr visual);
}

internal static class DComp
{
    private static readonly Guid IID_IDCompositionDevice = new("C37EA93A-E7AA-450D-B16F-9746CB0407F3");
    private static readonly Guid IID_IDXGIDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");

    public static unsafe Device Create()
    {
        var d3d = IntPtr.Zero;
        foreach (var driver in new[] { 1 /*HARDWARE*/, 5 /*WARP*/ })
        {
            var hr = Native.D3D11CreateDevice(IntPtr.Zero, driver, IntPtr.Zero, 0,
                IntPtr.Zero, 0, 7, out d3d, out _, out _);
            if (hr >= 0 && d3d != IntPtr.Zero) break;
            d3d = IntPtr.Zero;
        }
        if (d3d == IntPtr.Zero) throw new InvalidOperationException("D3D11CreateDevice failed");

        var hrQi = Marshal.QueryInterface(d3d, in IID_IDXGIDevice, out var dxgi);
        if (hrQi != 0) throw new InvalidOperationException($"QI(IDXGIDevice) hr=0x{hrQi:X}");

        var hrDev = Native.DCompositionCreateDevice2(dxgi, in IID_IDCompositionDevice, out var pDev);
        Marshal.Release(dxgi);
        if (hrDev != 0) throw new InvalidOperationException($"DCompositionCreateDevice2 hr=0x{hrDev:X}");

        var dev = ComInterfaceMarshaller<IDCompositionDevice>.ConvertToManaged((void*)pDev)
            ?? throw new InvalidOperationException("ConvertToManaged(IDCompositionDevice) returned null");
        Marshal.Release(pDev);
        return new Device(dev, d3d);
    }

    public sealed class Device : IDisposable
    {
        private readonly IDCompositionDevice _dev;
        private IntPtr _d3d;

        public Device(IDCompositionDevice dev, IntPtr d3d)
        {
            _dev = dev;
            _d3d = d3d;
        }

        public unsafe IDCompositionTarget CreateTarget(IntPtr hwnd)
        {
            var hr = _dev.CreateTargetForHwnd(hwnd, 1 /*topmost*/, out var p);
            if (hr != 0) throw new InvalidOperationException($"CreateTargetForHwnd hr=0x{hr:X}");
            var t = ComInterfaceMarshaller<IDCompositionTarget>.ConvertToManaged((void*)p)
                ?? throw new InvalidOperationException("ConvertToManaged(IDCompositionTarget) returned null");
            Marshal.Release(p);
            return t;
        }

        /// <summary>不转 managed：这个指针直接交给 RootVisualTarget。</summary>
        public IntPtr CreateVisual()
        {
            var hr = _dev.CreateVisual(out var p);
            if (hr != 0) throw new InvalidOperationException($"CreateVisual hr=0x{hr:X}");
            return p;
        }

        public void SetRoot(IDCompositionTarget target, IntPtr visual)
        {
            var hr = target.SetRoot(visual);
            if (hr != 0) throw new InvalidOperationException($"SetRoot hr=0x{hr:X}");
        }

        public void Commit()
        {
            var hr = _dev.Commit();
            if (hr != 0) throw new InvalidOperationException($"Commit hr=0x{hr:X}");
        }

        public void Dispose()
        {
            if (_d3d != IntPtr.Zero) { Marshal.Release(_d3d); _d3d = IntPtr.Zero; }
        }
    }
}

internal sealed class UiSynchronizationContext : SynchronizationContext
{
    public const uint WM_RUN_CALLBACK = 0x8000 + 1;

    private readonly IntPtr _hwnd;
    private readonly int _uiThreadId = Environment.CurrentManagedThreadId;
    private readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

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

internal static class Native
{
    public const int WS_OVERLAPPEDWINDOW = 0x00CF0000;
    public const int WS_CLIPCHILDREN = 0x02000000;
    public const int SW_SHOW = 5;
    public const int COLOR_WINDOW = 5;
    public const int IDC_ARROW = 32512;
    public const uint WM_DESTROY = 0x0002;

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

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GetModuleHandleW([MarshalAs(UnmanagedType.LPWStr)] string? name);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateWindowExW(int exStyle, [MarshalAs(UnmanagedType.LPWStr)] string className,
        [MarshalAs(UnmanagedType.LPWStr)] string windowName, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] public static extern bool UpdateWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out RECTI r);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECTI r);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] public static extern bool PostQuitMessage(int code);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr LoadCursorW(IntPtr instance, IntPtr cursorName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassNameW(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumChildProc proc, IntPtr lParam);

    [DllImport("d3d11.dll")]
    public static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software,
        uint flags, IntPtr pFeatureLevels, uint featureLevels, uint sdkVersion,
        out IntPtr device, out int featureLevel, out IntPtr context);

    [DllImport("dcomp.dll")]
    public static extern int DCompositionCreateDevice2(IntPtr renderingDevice, in Guid iid, out IntPtr device);

    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);

    /// <summary>窗口截图存 BMP，用来看页面到底画没画出来。</summary>
    public static void CaptureWindow(IntPtr hwnd, string path)
    {
        if (!GetWindowRect(hwnd, out var r)) return;
        var w = r.right - r.left;
        var h = r.bottom - r.top;
        if (w <= 0 || h <= 0) return;

        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bmp = CreateCompatibleBitmap(screen, w, h);
        var old = SelectObject(mem, bmp);
        try
        {
            PrintWindow(hwnd, mem, 2 /*PW_RENDERFULLCONTENT*/);
            SaveBmp(path, bmp, w, h);
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(bmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private static void SaveBmp(string path, IntPtr hBitmap, int w, int h)
    {
        var stride = w * 4;
        var pixels = new byte[stride * h];
        var bi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1,
                biBitCount = 32, biCompression = 0, biSizeImage = stride * h,
            },
        };
        var hdc = CreateCompatibleDC(IntPtr.Zero);
        var got = GetDIBits(hdc, hBitmap, 0, (uint)h, pixels, ref bi, 0);
        DeleteDC(hdc);
        if (got == 0) return;

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        var fileSize = 54 + pixels.Length;
        bw.Write((byte)'B'); bw.Write((byte)'M');
        bw.Write(fileSize); bw.Write(0); bw.Write(54);
        bw.Write(40); bw.Write(w); bw.Write(-h);
        bw.Write((short)1); bw.Write((short)32);
        bw.Write(0); bw.Write(pixels.Length); bw.Write(2835); bw.Write(2835);
        bw.Write(0); bw.Write(0);
        bw.Write(pixels);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter;
        public int biClrUsed, biClrImportant;
    }

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines,
        byte[] bits, ref BITMAPINFO bi, uint usage);
}
