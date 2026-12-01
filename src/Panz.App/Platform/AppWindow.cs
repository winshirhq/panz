using Panz.App.WebView;
using Panz.Core.Diagnostics;

namespace Panz.App.Platform;

/// <summary>
/// 主窗口。**创建、消息循环、SynchronizationContext 必须全在同一条 STA 线程上**，
/// 这是整个宿主的地基（踩过两次，见 ADR-001 坑 6）。
///
/// 用法（都在 UI 线程上）：
/// <code>
/// using var window = AppWindow.Create("panz", 1360, 800);   // 设计尺寸；实际按工作区比例放大
/// window.Show();
/// _ = RunAsync(window);        // 启动异步流程，别 await
/// window.RunMessageLoop();    // 阻塞到 WM_QUIT
/// </code>
///
/// 只支持单主窗口 —— 静态 <see cref="_current"/> 是刻意的简化。真要做多窗口
/// 得改用 <c>GWLP_USERDATA</c> 存实例指针，那时再说。
/// </summary>
internal sealed unsafe class AppWindow : IDisposable
{
    /// <summary>窗口类名。单实例检查靠它 FindWindow，改名等于放行第二个实例。</summary>
    public const string ClassName = "PanzMainWindow";

    // 必须保持强引用：GetFunctionPointerForDelegate 生成的 stub 不持有委托，
    // 委托被 GC 回收后窗口过程指针就悬空 —— 崩溃不报错、位置随机。
    private static readonly Win32Native.WndProcDelegate WndProcRef = WndProc;
    private static AppWindow? _current;

    /// <summary>上一次看到的「是否最大化」。WM_SIZE 在拖动缩放时高频触发，
    /// 只有它变了才记一次位置 —— 不然拖一次窗口能写几十遍盘。</summary>
    private static bool _lastZoomed;

    private bool _disposed;

    /// <summary>UI 线程心跳的定时器 id。</summary>
    private static readonly IntPtr HeartbeatTimerId = 1;

    /// <summary>上一次心跳的时间（TickCount64）。</summary>
    private static long _heartbeatAt;

    /// <summary>
    /// 阈值：心跳间隔超过这个值就记一条 stall。正常是 100 ms 上下，
    /// 页面切卷卡顿那类问题的关键证据就是「宿主主线程到底停没停」。
    /// </summary>
    private const int HeartbeatStallMs = 500;

    /// <summary>
    /// 窗口能被拖到的最小尺寸（CSS 像素，收到 WM_GETMINMAXINFO 时按 DPI 折成物理像素）。
    /// 820 是顶栏（盘符条 + 扫描 + 两个按钮）还能一行放下、卡片落到两列的下限。
    /// 560 是不把「小屏笔记本」逼死的底线：树面板的高度由
    /// `.tree-wrap{max-height:calc(100vh - 330px)}` 跟着窗口走，所以窗口再矮
    /// 也只是少显示几行，不会出现「滚到底面板还被切掉」——
    /// 早先想用 880 硬保完整显示，1366×768 那类机器会连底边都够不着。
    /// 屏幕工作区比这两个数还小时以工作区为准（见 WndProc 里的夹取）。
    /// </summary>
    private const int MinWidthCss = 820;
    private const int MinHeightCss = 560;


    public IntPtr Handle { get; }
    public UiSynchronizationContext Context { get; }

    /// <summary>客户区尺寸变化（单位像素）。WebView 要靠它跟着调整。</summary>
    public event Action<int, int>? ClientResized;

    private AppWindow(IntPtr handle)
    {
        Handle = handle;
        Context = new UiSynchronizationContext(handle);
    }

    public static AppWindow Create(string title, int clientWidth, int clientHeight)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("AppWindow must be created on an STA thread");

        var hInst = Win32Native.GetModuleHandleW(null);

        var wc = new Win32Native.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32Native.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(WndProcRef),
            hInstance = hInst,
            hCursor = Win32Native.LoadCursorW(IntPtr.Zero, (IntPtr)Win32Native.IDC_ARROW),
            // 任务栏 / Alt+Tab / 窗口左上角都用它。不设的话是系统默认的方块图标 ——
            // exe 自带图标（csproj ApplicationIcon）不影响窗口类，这两处是分开的。
            hIcon = LoadAppIcon(hInst, Win32Native.SM_CXICON),
            hIconSm = LoadAppIcon(hInst, Win32Native.SM_CXSMICON),
            // WebView 四周留了 6px 边框（缩放用），这一圈由窗口自己擦。
            // 默认的 COLOR_WINDOW 是白色，深色页面下会露一圈白边。
            //
            // 这里只是**兜底**：真正上色的是 WM_ERASEBKGND → FrameStrips，而 _bgBrush
            // 在建窗口之后、Show 之前就按主题建好了，所以这条刷子正常永远用不到。
            // 值取深色基色 —— 取浅色的话，深色主题下万一漏到就是一圈白边，反过来只是暗一点。
            hbrBackground = Win32Native.CreateSolidBrush(0x00211711),   // DarkBaseColor
            lpszClassName = ClassName,
        };

        if (Win32Native.RegisterClassExW(ref wc) == 0)
            throw new InvalidOperationException($"RegisterClassExW failed, err={Marshal.GetLastWin32Error()}");

        // 自绘标题栏：WM_NCCALCSIZE 里把客户区撑满整个窗口，所以窗口尺寸 = 客户区尺寸，
        // 不再需要 AdjustWindowRectEx 去补边框与标题栏。
        // 样式仍保留 WS_OVERLAPPEDWINDOW：WS_THICKFRAME 让 DWM 继续给阴影和圆角，
        // WS_MAXIMIZEBOX / WS_SYSMENU 让 Win+方向键、Aero Snap、系统菜单仍然可用。

        // 工作区（已排除任务栏）。PerMonitorV2 进程下这里和 CreateWindowExW 是同一套物理像素坐标。
        var work = new Win32Native.Rect();
        if (!Win32Native.SystemParametersInfoW(Win32Native.SPI_GETWORKAREA, 0, ref work, 0))
            work = new Win32Native.Rect { right = 1920, bottom = 1080 };

        var workW = Math.Max(1, work.right - work.left);
        var workH = Math.Max(1, work.bottom - work.top);

        // clientWidth / clientHeight 传的是「内容的 CSS 尺寸参考值」（1080p 下的设计值）。
        // 这里必须按 DPI 换成物理像素：页面里的 1360 是 CSS 像素，150% 缩放下
        // 1440 物理只有 960 CSS，页面反而被压窄 —— 2026-11-16 踩过这个。
        //
        // 宽度有上限：页面 `.wrap` 是 1360 CSS，两侧各留 40。再宽只是加留白
        // （用户原话「设太宽了也没啥用」）。高度没这个问题 —— 内容纵向长，
        // 多出来的高度直接变成可见行数，所以仍按工作区比例，只是比例取 0.72：
        // 启动窗口别一开就占掉大半个屏（2026-11-22 从 0.78 降下来）。1080p 下
        // 实际高度由 860 降到 800 CSS。
        const int PageMaxWidth = 1360;
        const int Gutter = 40;

        var dpiScale = Win32Native.GetDpiForSystem() / 96.0;
        if (dpiScale <= 0) { dpiScale = 1; }

        var w = (int)Math.Ceiling((Math.Min(clientWidth, PageMaxWidth) + Gutter * 2) * dpiScale);
        if (w > workW) { w = workW; }   // 工作区放不下就先贴着，下面的 90% 兜底再缩

        var h = Math.Max((int)Math.Ceiling(clientHeight * dpiScale), (int)(workH * 0.72));

        // 小屏兜底：超过工作区 90% 就等比缩，别让窗口一开就出界。
        if (w > workW * 0.9 || h > workH * 0.9)
        {
            var scale = Math.Min(workW * 0.9 / w, workH * 0.9 / h);
            w = (int)(w * scale);
            h = (int)(h * scale);
        }

        /* 再夹一次下限：上面那次等比压缩在小屏上可能把窗口压到比最小尺寸还小。
           WM_GETMINMAXINFO 只管用户拖动，程序自己 SetWindowPos 不受它约束。
           工作区实在放不下就以工作区为准。 */
        var bootMinW = (int)Math.Ceiling(MinWidthCss * dpiScale);
        var bootMinH = (int)Math.Ceiling(MinHeightCss * dpiScale);
        if (w < bootMinW && bootMinW <= workW) { w = bootMinW; }
        if (h < bootMinH && bootMinH <= workH) { h = bootMinH; }

        // 居中。工作区原点可能不是 (0,0)（任务栏在左/上时），所以要加偏移。
        var x = work.left + Math.Max(0, (workW - w) / 2);
        var y = work.top + Math.Max(0, (workH - h) / 2);

        // 设置里开了「记住窗口状态」就按上次的记录还原（位置 + 大小 + 是否最大化），
        // 否则保持居中。默认关闭，所以这条分支平时不生效。
        var restoreMaximized = false;

        // 上次「还原后」的那块矩形。SetWindowPlacement 的 rcNormalPosition 要用它 ——
        // 不能直接拿建窗坐标，因为恢复最大化时建窗坐标已经改成工作区了（见下面）。
        var restoreNormal = new Win32Native.Rect();

        if (SettingsStore.WindowEnabled && SettingsStore.WindowHasPlacement)
        {
            var saved = new Win32Native.Rect
            {
                left = SettingsStore.WindowX,
                top = SettingsStore.WindowY,
                right = SettingsStore.WindowX + SettingsStore.WindowWidth,
                bottom = SettingsStore.WindowY + SettingsStore.WindowHeight,
            };

            // 上次那块矩形还落在某块显示器上吗？拔掉外接屏之后坐标会悬空 ——
            // 照原样开窗就是「双击图标没反应」，实际开在看不见的地方。那种情况退回居中。
            var mon = Win32Native.MonitorFromRect(ref saved, Win32Native.MONITOR_DEFAULTTONULL);
            if (mon != IntPtr.Zero)
            {
                w = SettingsStore.WindowWidth;
                h = SettingsStore.WindowHeight;
                x = SettingsStore.WindowX;
                y = SettingsStore.WindowY;

                // 夹进那块显示器的工作区：分辨率变小了就缩，位置出界就推回来。
                // 用 Min/Max 而不是 Math.Clamp —— 小屏上 min 可能大于 max，Clamp 会抛。
                var mi = new Win32Native.MONITORINFO { cbSize = Marshal.SizeOf<Win32Native.MONITORINFO>() };
                if (Win32Native.GetMonitorInfoW(mon, ref mi))
                {
                    var mw = Math.Max(320, mi.rcWork.right - mi.rcWork.left);
                    var mh = Math.Max(240, mi.rcWork.bottom - mi.rcWork.top);
                    /* 下限用窗口的最小尺寸，不是 320×240：SetWindowPos 不套
                       WM_GETMINMAXINFO 那对下限，上次拖成一条缝、这次还原出来还是那条缝。
                       工作区比最小尺寸还小时（小屏 + 高缩放）以工作区为准。 */
                    var minW = (int)Math.Ceiling(MinWidthCss * dpiScale);
                    var minH = (int)Math.Ceiling(MinHeightCss * dpiScale);
                    w = Math.Max(Math.Min(minW, mw), Math.Min(w, mw));
                    h = Math.Max(Math.Min(minH, mh), Math.Min(h, mh));
                    x = Math.Min(Math.Max(x, mi.rcWork.left), mi.rcWork.right - w);
                    y = Math.Min(Math.Max(y, mi.rcWork.top), mi.rcWork.bottom - h);
                }

                restoreNormal = new Win32Native.Rect { left = x, top = y, right = x + w, bottom = y + h };
                restoreMaximized = SettingsStore.WindowMaximized;

                if (restoreMaximized && Win32Native.GetMonitorInfoW(mon, ref mi))
                {
                    // **直接按工作区建窗**，不要建成「还原尺寸」再让它最大化。
                    //
                    // 建成还原尺寸的话，窗口被显示出来那一帧就是还原尺寸 —— 用户看到的是
                    // 「屏幕中间闪一个半屏窗口，然后才变全屏」。窗口压根没有半屏这个状态，
                    // 就没什么可闪的。还原矩形仍然交给 SetWindowPlacement，还原时不丢。
                    x = mi.rcWork.left;
                    y = mi.rcWork.top;
                    w = mi.rcWork.right - mi.rcWork.left;
                    h = mi.rcWork.bottom - mi.rcWork.top;
                }
            }
        }

        var hwnd = Win32Native.CreateWindowExW(
            0, ClassName, title, Win32Native.WS_OVERLAPPEDWINDOW,
            x, y, w, h,
            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
            throw new InvalidOperationException($"CreateWindowExW failed, err={Marshal.GetLastWin32Error()}");

        var window = new AppWindow(hwnd);
        _current = window;

        // 起 UI 线程心跳（100 ms）。只做诊断用，不改变任何行为 ——
        // 卡顿类问题最要紧的一条信息是「宿主主线程到底停没停」，没有它就只能猜。
        _heartbeatAt = Environment.TickCount64;
        Win32Native.SetTimer(hwnd, HeartbeatTimerId, 100, IntPtr.Zero);

        // 建窗时那一次 WM_NCCALCSIZE 是系统在窗口还没完全成形时算的，客户区没撑满 ——
        // 结果就是系统标题栏还在，页面下面再画一条自绘标题栏，两层并存。
        // 这里强制重算一次非客户区，让我们的 WM_NCCALCSIZE 生效。
        // **只在这里做一次**：放进 SetDarkTitleBar 会连锁触发 WM_SIZE → WebView 重排，
        // 切主题时每切一次重排一次，曾把换肤拖成指数变慢。
        Win32Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
            Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOZORDER
            | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_FRAMECHANGED);

        // 客户区铺满之后圆角会被抹平，显式要 Win11 的圆角
        var corner = Win32Native.DWMWCP_ROUND;
        Win32Native.DwmSetWindowAttribute(hwnd, Win32Native.DWMWA_WINDOW_CORNER_PREFERENCE,
            ref corner, sizeof(int));

        // 「记住窗口状态」恢复到最大化时，**在这里把状态和还原矩形一次设好**，
        // 而不是等 Show 的时候再 SW_MAXIMIZE。
        //
        // 后者会让 Win11 播一段「从还原尺寸展开到全屏」的过渡动画；动画起手那一刻窗口
        // 还没画过任何一帧，DWM 没有内容可用，就先铺一层白 —— 那就是启动时闪的白。
        // 关掉过渡（DWMWA_TRANSITIONS_FORCEDISABLED）能消白，但最小化 / 还原也没动画了，
        // 手感很生硬。SetWindowPlacement 是更好的切法：窗口第一次显示时就已经是最大化状态，
        // 没有「从还原展开」这个起点，动画自然不播；而后续的最小化 / 还原动画原样保留。
        if (restoreMaximized)
        {
            var placement = new Win32Native.WINDOWPLACEMENT
            {
                length = Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>(),

                // **showCmd 用 SW_HIDE，不是 SW_SHOWMAXIMIZED**。
                //
                // SetWindowPlacement 的文档写得很含蓄：窗口不可见时它会「让窗口可见」。
                // 更糟的是它内部会先把窗口挪到 rcNormalPosition 再应用 showCmd ——
                // 用 SW_SHOWMAXIMIZED 时，用户就能看到「屏幕中间闪一个还原尺寸的窗口，
                // 然后才变成全屏」。那正是这条路径上最后剩的一闪。
                //
                // 用 SW_HIDE 它只把 rcNormalPosition 记下来，窗口保持隐藏；
                // 最大化状态改由下面那句 SetWindowLongPtr 直接置样式，不经过任何会显示
                // 窗口的 API。
                showCmd = Win32Native.SW_HIDE,

                // 用保存的「还原矩形」，不是建窗坐标 —— 恢复最大化时建窗坐标已经是工作区了，
                // 拿它当还原矩形等于把还原尺寸弄丢（下次还原就变成整屏）。
                rcNormalPosition = restoreNormal,
            };

            if (!Win32Native.SetWindowPlacement(hwnd, ref placement))
            {
                // 失败就退回「按还原尺寸显示」，不该静默 —— 表现是启动后没最大化
                Core.Diagnostics.ErrorLog.Note("lifecycle",
                    $"SetWindowPlacement failed err={Marshal.GetLastWin32Error()}");
            }
            else
            {
                // **SetWindowPlacement 会顺手把窗口挪到 rcNormalPosition**（哪怕 showCmd 是
                // SW_HIDE）。不拉回来，窗口就是「还原尺寸 + 最大化样式」——
                // 看着是个小窗口，日志里却写着 3840x2088。这里必须重新铺回工作区。
                Win32Native.SetWindowPos(hwnd, IntPtr.Zero,
                    x, y, w, h,
                    Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE);

                // 窗口已经是工作区大小，只差一个 WS_MAXIMIZE 样式 —— 系统靠它判断
                // 「这个窗口处于最大化」，标题栏双击 / 还原 / 任务栏右键菜单都读它。
                // 直接改样式不会显示窗口，也不会播过渡动画。
                var style = Win32Native.GetWindowLongPtrW(hwnd, Win32Native.GWL_STYLE).ToInt64();
                Win32Native.SetWindowLongPtrW(hwnd, Win32Native.GWL_STYLE,
                    (IntPtr)(style | Win32Native.WS_MAXIMIZE));
            }
        }

        // 窗口落在哪、按不按上次的记录还原 —— 只能靠日志看，代码里读不出来
        Core.Diagnostics.ErrorLog.Note("lifecycle",
            $"window {w}x{h} at {x},{y}"
            + (restoreMaximized ? " maximized" : string.Empty)
            + (SettingsStore.WindowEnabled ? " [remember]" : string.Empty));

        // 装上下文必须在这里 —— 早于任何 await，否则第一个续体就跑到线程池去了
        SynchronizationContext.SetSynchronizationContext(window.Context);
        return window;
    }

    /// <summary>
    /// 显示窗口。最大化状态已经在 <see cref="Create"/> 里用 SetWindowPlacement 设好了，
    /// 这里一律 SW_SHOW —— 再用 SW_MAXIMIZE 等于让系统「最大化一个还原状态的窗口」，
    /// 那段过渡动画又会回来。
    /// </summary>
    public void Show() => Win32Native.ShowWindow(Handle, Win32Native.SW_SHOW);

    /// <summary>
    /// 取应用图标。
    ///
    /// **AOT 下 LoadIcon(exe 资源) 返回 0** —— exe 里明明有 7 个尺寸的图标（资源管理器能看到），
    /// 但 LoadIconW(hInst, 1) 在 NativeAOT 产物上取不到，所以退到同目录的 app.ico 文件。
    /// 三条兜底：exe 资源 → 同目录文件 → 系统默认图标（至少不是空白）。
    /// </summary>
    private static IntPtr LoadAppIcon(IntPtr hInst, int metric)
    {
        var fromRes = Win32Native.LoadIconW(hInst, (IntPtr)1);
        if (fromRes != IntPtr.Zero)
            return fromRes;

        var iconPath = Path.Combine(AppContext.BaseDirectory, "app.ico");
        if (File.Exists(iconPath))
        {
            var cx = Win32Native.GetSystemMetrics(metric);
            var cy = Win32Native.GetSystemMetrics(metric == Win32Native.SM_CXICON
                ? Win32Native.SM_CYICON : Win32Native.SM_CYSMICON);
            var fromFile = Win32Native.LoadImageW(IntPtr.Zero, iconPath,
                Win32Native.IMAGE_ICON, cx, cy, Win32Native.LR_LOADFROMFILE);
            if (fromFile != IntPtr.Zero)
                return fromFile;
        }

        return Win32Native.LoadIconW(IntPtr.Zero, (IntPtr)Win32Native.IDI_APPLICATION);
    }

    public (int Width, int Height) ClientSize()
    {
        Win32Native.GetClientRect(Handle, out var rc);
        return (rc.right - rc.left, rc.bottom - rc.top);
    }

    /// <summary>窗口外部矩形（屏幕坐标，含标题栏与边框）。自检用它验证「居中」是真的居中。</summary>
    public (int X, int Y, int Width, int Height) Bounds()
    {
        Win32Native.GetWindowRect(Handle, out var rc);
        return (rc.left, rc.top, rc.right - rc.left, rc.bottom - rc.top);
    }

    /// <summary>
    /// 让系统标题栏跟随页面主题。
    ///
    /// 三层叠加，从精确到兜底：
    ///   ① Win11 的 DWMWA_CAPTION_COLOR / TEXT_COLOR —— 能精确取页面里那两个色值，
    ///      标题栏和内容区看起来是同一块；
    ///   ② DWMWA_USE_IMMERSIVE_DARK_MODE（Win10 1809 是 19，1909+ 是 20）—— 老系统靠它
    ///      至少把深/浅对上，具体色值交给系统；
    ///   ③ 最后强制重绘非客户区。不重绘的话，新颜色要等到下次激活窗口才生效，
    ///      表现就是「切了主题，标题栏还是白的」。
    ///
    /// 主题色写死在这里是刻意的：它们和 dashboard.html 里 :root 的 --bg / --tx 是同一对值，
    /// 两边一起改。为读这两个数去解析 HTML 不值得。
    /// </summary>
    public static void SetDarkTitleBar(bool dark)
    {
        var window = _current;
        if (window is null)
            return;

        var useDark = dark ? 1 : 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // 只设边框色。
        //
        // 原来这里调 5 次 DwmSetWindowAttribute（标题栏色 / 文字色 / 边框色 / 深色开关 ×2），
        // 标题栏已经由页面自绘，前四个**根本不可见**；但这 5 次调用会在 DWM 的合成队列里
        // 留下工作，下一次 WebView 提交帧要等它 —— 每切一次主题就多等一倍，
        // 实测间隔 0.7s → 1.3s → 2.9s → 9.3s → 35s，八次就卡死。
        // 现在只留边框色（Win11 那圈 1px），切 8 次稳定在 110 秒。
        //
        // COLORREF 是 0x00BBGGRR（不是 RGB），所以 2F/34/3D 要倒着拼。
        var border = dark ? 0x003D342F : 0x00ECE6E3;     // #2f343d / #e3e6ec
        Win32Native.DwmSetWindowAttribute(window.Handle, Win32Native.DWMWA_BORDER_COLOR, ref border, sizeof(int));


        // ③ 四周那圈缩放边框也要跟着换色，否则浅色主题下会留一圈深色边
        ApplyBackgroundBrush(dark);
        var swBrush = sw.ElapsedMilliseconds;

        // 只记异常慢的。正常是 2ms，超过 100ms 说明哪里不对了。
        if (sw.ElapsedMilliseconds > 100)
            ErrorLog.Note("timing", $"brush={swBrush}ms total={sw.ElapsedMilliseconds}ms");

        // ④ 不再调 SetWindowPos(SWP_FRAMECHANGED)。
        // 那一下会连锁触发 WM_NCCALCSIZE → WM_SIZE → host.Resize → WebView 重设 Bounds，
        // 而每次重排 WebView 都要重绘整页。连着切十几次主题，UI 线程就再也排不完，
        // 表现是 ExecuteScriptAsync 不再返回、界面像卡死。
        // 标题栏现在由页面画，DwmSetWindowAttribute 本身就会让系统边框重绘，不需要再来这一下。
    }

    /// <summary>标题栏高度。和 dashboard.html 里 .titlebar 的 height 是同一个数，改要一起改。</summary>
    private const int TitleBarHeight = 28;

    // 刷子要留着，换的时候删旧的，不然每切一次主题漏一批 GDI 对象
    private static IntPtr _bgBrush;

    /// <summary>
    /// 整窗 2D 渐变在窗口四边的实际色值，**从本机渲染结果逐像素采出来的**。
    ///
    /// 为什么不按公式算：页面那块是四层 radial-gradient 叠出来的，颜色是 alpha 混合的结果，
    /// 在 C# 里照着重算一遍既繁琐又必然对不齐（渐变引擎的插值细节不一样）。
    /// 直接采屏幕上真实的像素，误差只来自窗口尺寸变化时百分比渐变的轻微变形。
    ///
    /// **四边全部按段采，没有单色条**（2026-11-22）：右侧和底部原来各自一个平均色，
    /// 但页面右侧纵向从 #162231 一路走到 #111B27，跨度 15 个色阶 —— 单色填进去，
    /// 上半段比页面暗、下半段比页面亮，一条 6px 的竖线就浮出来了（用户报的「右侧深色竖线」）。
    ///
    /// 采法：逻辑视口 1440×1085（DPI 144 下 2160×1628 的物理窗口）。顶部取 y=6 的 32 段、
    /// 左 / 右取 x=6 / W-6 的 16 段、底部取 y=H-6 的 32 段，每点横跨 5px 取平均；
    /// 顶部要避开标题栏里的 logo 和菜单文字，用「和左右邻居差都超过 15 就判为污染」剔过。
    /// **段数必须和 FrameStrips 的分段一致**，否则整条色带会错位。
    /// **改 dashboard.html 的 --bg-2d（颜色 / 半径 / 位置）或 --bg-veil，八个数都要重采。**
    /// </summary>
    private static readonly uint[] DarkTopStops =
    {
        0x004F3A25u, 0x004E3924u, 0x004D3824u, 0x004B3723u,
        0x00493522u, 0x00473421u, 0x00453220u, 0x00433020u,
        0x00412F1Fu, 0x003F2D1Eu, 0x003D2C1Eu, 0x003B2B1Du,
        0x0039291Du, 0x0037281Du, 0x0035271Du, 0x0033251Du,
        0x0030241Du, 0x002E231Du, 0x002C221Du, 0x002A201Du,
        0x00281F1Du, 0x00261E1Du, 0x00251D1Eu, 0x00241D1Fu,
        0x00241D1Fu, 0x00241D20u, 0x00241E21u, 0x00241E22u,
        0x00241E22u, 0x00241E23u, 0x00241F23u, 0x00241F24u,
    };

    /// <summary>
    /// 左侧竖边的纵向 16 段。**第 0 段专管标题栏那一段（逻辑 4→32）**，1..15 段覆盖内容区 ——
    /// 因为设置面板的遮罩是 <c>inset:28px</c>，从标题栏下沿才开始压暗，那一段不能被混进去。
    /// </summary>
    private static readonly uint[] DarkLeftStops =
    {
        0x00583D22u, 0x00523A23u, 0x004C3723u, 0x00473322u,
        0x00433020u, 0x003F2E1Fu, 0x003A2B1Eu, 0x0036271Du,
        0x0031241Du, 0x002D221Du, 0x002A201Eu, 0x00261E1Eu,
        0x00241D1Fu, 0x00231D20u, 0x00231D21u, 0x00231D22u,
    };

    /// <summary>右侧竖边，分段同上。</summary>
    private static readonly uint[] DarkRightStops =
    {
        0x00251F23u, 0x00251F23u, 0x00241E22u, 0x00241E21u,
        0x00241D1Fu, 0x00241D1Eu, 0x00241D1Eu, 0x00241C1Du,
        0x00241C1Du, 0x00251D1Du, 0x00251D1Eu, 0x00251E20u,
        0x00251E21u, 0x00261F23u, 0x00251F24u, 0x00251F24u,
    };

    /// <summary>底部横边的横向 32 段：左端接左侧最后一段，右端接右侧最后一段。</summary>
    private static readonly uint[] DarkBottomStops =
    {
        0x00231D22u, 0x00231D22u, 0x00241D22u, 0x00251E22u,
        0x00261F23u, 0x00261F22u, 0x00261E21u, 0x00251E20u,
        0x00251D1Fu, 0x00251D1Fu, 0x00251D1Eu, 0x00251D1Eu,
        0x00251D1Du, 0x00251D1Du, 0x00251D1Du, 0x00251D1Du,
        0x00251D1Du, 0x00251D1Du, 0x00261D1Eu, 0x00251D1Du,
        0x00251D1Eu, 0x00251D1Eu, 0x00261E20u, 0x00261E21u,
        0x00261F22u, 0x00272023u, 0x00272023u, 0x00272024u,
        0x00251F23u, 0x00251F24u, 0x00251F24u, 0x00251F25u,
    };

    /// <summary>浅色主题的四边。形状和深色完全一样，只是从蓝紫渐变上采（左上蓝、右下紫）。</summary>
    private static readonly uint[] LightTopStops =
    {
        0x00EFD9C2u, 0x00EFDBC6u, 0x00EEDDC9u, 0x00EEDECCu,
        0x00EFDFCDu, 0x00EFE0CEu, 0x00EFE1D0u, 0x00F0E2D1u,
        0x00F0E3D2u, 0x00F0E4D3u, 0x00F0E4D5u, 0x00F1E5D6u,
        0x00F1E6D7u, 0x00F1E7D7u, 0x00F1E8D8u, 0x00F2E9D9u,
        0x00F2E9DAu, 0x00F2EADAu, 0x00F2EBDBu, 0x00F2ECDCu,
        0x00F2EDDCu, 0x00F2EEDDu, 0x00F2EEDDu, 0x00F2EFDEu,
        0x00F2F0DEu, 0x00F2F1DEu, 0x00F1F1DEu, 0x00F1F2DFu,
        0x00F1F3DFu, 0x00F1F3DFu, 0x00F1F4DFu, 0x00F1F4DFu,
    };

    private static readonly uint[] LightLeftStops =
    {
        0x00EEDECBu, 0x00EEDECBu, 0x00EFDFCDu, 0x00EFE1CFu,
        0x00F0E3D2u, 0x00F0E5D5u, 0x00F1E7D7u, 0x00F1E8D8u,
        0x00F1E9D9u, 0x00F1EBDAu, 0x00F1ECDBu, 0x00F0EDDBu,
        0x00F0EFDBu, 0x00EFF0DBu, 0x00EFF2DBu, 0x00EFF2DBu,
    };

    private static readonly uint[] LightRightStops =
    {
        0x00F1F6E1u, 0x00F1F6E1u, 0x00F2F6E2u, 0x00F2F6E4u,
        0x00F3F6E5u, 0x00F3F6E6u, 0x00F3F6E7u, 0x00F4F6E8u,
        0x00F4F6E9u, 0x00F4F6E9u, 0x00F4F6E9u, 0x00F4F6E9u,
        0x00F4F6E8u, 0x00F3F6E7u, 0x00F3F6E7u, 0x00F3F6E7u,
    };

    private static readonly uint[] LightBottomStops =
    {
        0x00EEF3DAu, 0x00EEF3DBu, 0x00EFF3DCu, 0x00EFF3DDu,
        0x00F0F4DEu, 0x00F0F4DFu, 0x00F1F5E0u, 0x00F1F5E1u,
        0x00F1F5E2u, 0x00F2F5E3u, 0x00F2F5E4u, 0x00F2F5E4u,
        0x00F2F5E5u, 0x00F3F6E5u, 0x00F3F6E6u, 0x00F3F6E7u,
        0x00F3F6E7u, 0x00F4F6E8u, 0x00F4F6E8u, 0x00F4F6E8u,
        0x00F4F7E8u, 0x00F4F7E8u, 0x00F4F7E9u, 0x00F4F7E9u,
        0x00F4F7E9u, 0x00F4F7E8u, 0x00F4F7E8u, 0x00F4F7E7u,
        0x00F3F6E6u, 0x00F3F6E6u, 0x00F3F6E5u, 0x00F3F6E5u,
    };

    /// <summary>启动瞬间（WebView 起来前约 400ms）露出来的整窗底色。深色是叠膜后的基色，浅色就是 --bg-base。</summary>
    private const uint DarkBaseColor = 0x00221812u;
    private const uint LightBaseColor = 0x00FAF3F4u;

    /// <summary>
    /// 窗口底色的公开出口。WebView2 的首帧底色（<c>InitializeAsync</c> 的 background）
    /// 也从这里取 —— 两处必须是同一个数，否则启动时会看到 WebView 那块和四周边框条差一道色。
    /// </summary>
    public static uint BaseColorFor(bool dark) => dark ? DarkBaseColor : LightBaseColor;

    /// <summary>
    /// 当前生效的四边刷子。深浅两套都是分段数组（32 / 16 / 16 / 32），
    /// 切主题时整批换掉，没有「单色兜底」那条路了 —— 浅色主题原来只填一条白标题栏，
    /// 标题栏一改成透明，那圈白边就露出来了。
    /// </summary>
    private static IntPtr[] _edgeTop = Array.Empty<IntPtr>();
    private static IntPtr[] _edgeLeft = Array.Empty<IntPtr>();
    private static IntPtr[] _edgeRight = Array.Empty<IntPtr>();
    private static IntPtr[] _edgeBottom = Array.Empty<IntPtr>();

    // 设置面板开着时，四边和底色一起按遮罩压暗。
    // 这里存的是**遮罩本色和 alpha**，不是混合后的结果 —— 四边是分段的，
    // 每段都要各算一次，一个单色盖不住（那正是 2026-11-22 那圈黑边的来源）。
    private static uint _scrimRgb;
    private static double _scrimAlpha;
    private static bool _darkTheme = true;
    private static bool _loggedBand;
    private static int _eraseCount;

    /// <summary>
    /// WebView 的承载窗口是否已经盖住了客户区。
    ///
    /// 置位之后 <see cref="FrameStrips"/> 不再铺整窗底色 —— 那 320 万像素填了也看不见，
    /// 而每次擦除都要付这个钱。由 <c>WebViewHost.InitializeAsync</c> 在 controller 起来时调
    /// <see cref="MarkWebViewCovered"/>。窗口首次显示之前必须保持 false，否则启动那
    /// 400 ms 里露出一块从未绘制过的白色。
    /// </summary>
    private static bool _webViewCovers;

    /// <summary>上一次铺整窗底时的客户区尺寸。跟着它判断「要不要补一次」。</summary>
    private static int _filledW = -1;
    private static int _filledH = -1;

    /// <summary>WebView 承载窗口已盖住客户区：之后只擦四周那几根窄边。</summary>
    public static void MarkWebViewCovered() => _webViewCovers = true;

    /// <summary>
    /// 鼠标 / 光标 / 非客户区命中测试的接收方。由 <c>Program</c> 在 WebView 初始化后注册。
    ///
    /// 为什么是回调而不是构造参数：<see cref="AppWindow"/> 是静态类、先于 WebView 存在，
    /// 而且窗口过程里需要的这三样全都得等 controller 起来才有 —— 只能在窗口建好之后挂上去。
    /// </summary>
    private static IHostInput? _input;

    public static void SetInputTarget(IHostInput? input) => _input = input;

    /// <summary>WM_MOUSELEAVE 是否已挂上（TrackMouseEvent 只生效一次，离开后要重挂）。</summary>
    private static bool _mouseTracking;

    /// <summary>最后一次鼠标位置。WM_MOUSELEAVE 的 lParam 无效，转发 LEAVE 时要用它。</summary>
    private static int _lastMouseX;
    private static int _lastMouseY;

    private static void ForwardMouse(HostMouseKind kind, IntPtr lParam, int wheelDelta)
    {
        var input = _input;
        if (input is null) return;

        var x = (short)(lParam.ToInt64() & 0xFFFF);
        var y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        input.HostMouse(kind, x, y, wheelDelta);
    }

    /// <summary>窗口每次被激活（WM_ACTIVATE 且非失活）后、激活流程走完时执行的回调。</summary>
    private static Action? _onActivated;

    /// <summary>
    /// 注册「窗口被激活」的回调。**每次激活都执行**，不是只做第一次。
    ///
    /// 典型用途是把输入焦点交给 WebView 内容。这一步必须等窗口已经是前台窗口、并且激活流程
    /// 已经走完：窗口还隐藏、或不是前台窗口时，<c>ICoreWebView2Controller::MoveFocus</c> 是空操作
    /// —— 2026-11-29 实测，探针里「窗口已显示」时调它，页面立刻拿到焦点；
    /// 而 Panz 原来在 <c>Show()</c> 之前调，那句等于没写（所以把它删掉，复现数据一分不变）。
    ///
    /// 为什么每次都要做、而且必须 Post 而不是同步调（2026-11-30 实测，裸 Win32 宿主 + 官方 SDK）：
    /// 若在 WM_ACTIVATE 里**同步**调 MoveFocus，激活流程还在中间态，Chromium 不认，无效；
    /// 投递到消息循环、等激活走完再调，页面才拿到文档焦点（同一宿主 同步 +5.0 / Post +0.1）。
    ///
    /// 2026-11-30 曾把这一条当成 ctfmon 的修法：切回时系统把 Win32 焦点直接交给 Chromium 的
    /// 子窗口，Chromium 走 WM_SETFOCUS 注册输入上下文，ctfmon 在那里记一笔不释放。后来证明
    /// 它只是把记账推迟到「点过页面后的第一次切回」，每会话仍 +4。
    /// **2026-12-01 换成 composition（visual hosting）之后 Chromium 不再有可见子窗口，这笔账
    /// 整个消失**（4 轮点击+失焦聚焦 5.08 → 5.11，连续开关不累积）。现在这一条只负责
    /// 「页面拿到文档焦点」，和 ctfmon 无关。细节见 .workbuddy/memory/MEMORY-ctfmon.md §12–§13。
    ///
    /// WM_ACTIVATE 用 WA_ACTIVE(1) / WA_CLICKACTIVE(2)；wParam 为 0 是失活，不触发。
    /// </summary>
    public static void OnActivated(Action callback) => _onActivated = callback;

    // 临时诊断：每次 WM_ERASEBKGND 的耗时与间隔（排查 erase 风暴用，定位完删掉）
    private static long _eraseCostUs;
    private static long _eraseGapSum;
    private static long _eraseLastTick;

    /// <summary>
    /// 换四周边框用的刷子。
    ///
    /// **不要用 <c>SetClassLongPtr(GCLP_HBRBACKGROUND)</c>**：那条路会替换窗口类的背景刷子，
    /// 既要处理「第一次返回的是系统共享刷子不能删」，又要处理「返回值和自己的字段是同一个句柄」，
    /// 稍不留神就重复 DeleteObject —— 句柄被回收再分配后，FillRect 拿到废刷子，画面直接不更新。
    /// 反正 WM_ERASEBKGND 是自己画的，类刷子只在启动那一瞬间兜底，这里只管自己这几个。
    /// </summary>
    private static void ApplyBackgroundBrush(bool dark)
    {
        _darkTheme = dark;
        RebuildFrameBrushes();
    }

    /// <summary>
    /// 按「当前主题 + 当前遮罩状态」重建整套边框刷子。切主题和开关设置面板都走这里。
    ///
    /// 遮罩打开时不是换一块单色，而是把每段色值按 alpha 混向遮罩色 ——
    /// 页面那边是「整窗渐变 + 一层遮罩」，四边必须跟着是「分段渐变 + 同一层遮罩」。
    /// </summary>
    private static void RebuildFrameBrushes()
    {
        var window = _current;
        if (window is null)
            return;

        var dark = _darkTheme;
        var a = _scrimAlpha;

        // 整窗底色 = 2D 渐变叠完膜之后的基色。启动时 WebView 还没起来那 400ms 露的就是它，
        // 所以不能直接用 CSS 里的 --bg-base（那是渐变**之前**的颜色）。
        var pageColor = Tint(dark ? DarkBaseColor : LightBaseColor, a);

        var pageBrush = Win32Native.CreateSolidBrush(pageColor);
        if (pageBrush == IntPtr.Zero)
            return;

        // 深浅两套形状一样，只是色表不同。浅色不再有「单色标题栏」那条特例。
        //
        // **顶部条和左右第 0 段不参与混合**：设置面板的遮罩是 inset:28px，从标题栏下沿
        // 才开始压暗，那两条正好落在标题栏里。混进去就会在窗口上沿和左右上角各露一条暗边。
        var top = MakeBrushes(dark ? DarkTopStops : LightTopStops);
        var left = MakeBrushes(TintFrom(dark ? DarkLeftStops : LightLeftStops, a, 1));
        var right = MakeBrushes(TintFrom(dark ? DarkRightStops : LightRightStops, a, 1));
        var bottom = MakeBrushes(Tint(dark ? DarkBottomStops : LightBottomStops, a));

        // 任何一批没建齐就整批回滚。留半套比干脆不画难看得多。
        if (top is null || left is null || right is null || bottom is null)
        {
            if (top is not null) ReleaseBrushes(top);
            if (left is not null) ReleaseBrushes(left);
            if (right is not null) ReleaseBrushes(right);
            if (bottom is not null) ReleaseBrushes(bottom);
            Win32Native.DeleteObject(pageBrush);
            return;
        }

        // 先把新刷子记下来，再删旧的。反过来的话，删掉的可能是刚刚生效的那一个。
        var oldPage = _bgBrush;
        var oldTop = _edgeTop;
        var oldLeft = _edgeLeft;
        var oldRight = _edgeRight;
        var oldBottom = _edgeBottom;
        _bgBrush = pageBrush;
        _edgeTop = top;
        _edgeLeft = left;
        _edgeRight = right;
        _edgeBottom = bottom;

        if (oldPage != IntPtr.Zero) Win32Native.DeleteObject(oldPage);
        ReleaseBrushes(oldTop);
        ReleaseBrushes(oldLeft);
        ReleaseBrushes(oldRight);
        ReleaseBrushes(oldBottom);


        // GDI 句柄数只在异常增长时才记（正常稳定在 14/22 左右）
        {
            var proc = Win32Native.GetCurrentProcess();
            var gdi = (int)Win32Native.GetGuiResources(proc, 0);
            if (gdi > 60)
                ErrorLog.Note("gdi", $"gdi objects = {gdi}");
        }

        // 立刻同步重绘，**不留待处理的无效区域**。
        //
        // 早先用的是 InvalidateRect：它只打标记，真正的 WM_PAINT 属于低优先级消息，
        // 会被 WebView 的消息一直压着排不上。于是区域越堆越大，切主题的间隔从 0.9s 一路
        // 涨到 34s（指数级），最后彻底卡住。RedrawWindow + RDW_UPDATENOW 是同步画完再返回。
        //
        // 不加 RDW_ALLCHILDREN：WebView 是子窗口，让它自己管自己的重绘，
        // 父窗口只负责擦四周那几根窄条（WM_ERASEBKGND 里也只画这些）。
        Win32Native.RedrawWindow(window.Handle, IntPtr.Zero, IntPtr.Zero,
            Win32Native.RDW_INVALIDATE | Win32Native.RDW_ERASE | Win32Native.RDW_UPDATENOW);
    }

    /// <summary>
    /// 把一个色值按遮罩 alpha 混向遮罩色（COLORREF 0x00BBGGRR）。a = 0 时原样返回。
    ///
    /// 页面那边的遮罩是 <c>background: rgba(...)</c> 叠在整窗渐变上，等价于
    /// <c>结果 = 底色 × (1 − a) + 遮罩色 × a</c>，这里照着算。数学上精确，
    /// 所以不需要为「面板打开」再采一遍图。**别改成在页面上量颜色** ——
    /// body 是透明的，量出来是 rgba(0,0,0,0)，2026-11-22 那圈黑边就是这么来的。
    /// </summary>
    private static uint Tint(uint color, double a)
    {
        if (a <= 0)
            return color;

        var k = 1 - a;
        var r = (uint)Math.Round((color & 0xFF) * k + (_scrimRgb & 0xFF) * a);
        var g = (uint)Math.Round(((color >> 8) & 0xFF) * k + ((_scrimRgb >> 8) & 0xFF) * a);
        var b = (uint)Math.Round(((color >> 16) & 0xFF) * k + ((_scrimRgb >> 16) & 0xFF) * a);
        return (b << 16) | (g << 8) | r;
    }

    private static uint[] Tint(uint[] colors, double a)
    {
        if (a <= 0)
            return colors;

        var result = new uint[colors.Length];
        for (var i = 0; i < colors.Length; i++)
            result[i] = Tint(colors[i], a);
        return result;
    }

    /// <summary>
    /// 只混 <paramref name="from"/> 及之后的段。左右竖边用它：第 0 段是标题栏那一段，
    /// 页面遮罩从标题栏下沿才开始，那一段不该被压暗。
    /// </summary>
    private static uint[] TintFrom(uint[] colors, double a, int from)
    {
        if (a <= 0)
            return colors;

        var result = (uint[])colors.Clone();
        for (var i = from; i < result.Length; i++)
            result[i] = Tint(result[i], a);
        return result;
    }

    /// <summary>建一批单色刷子。任何一个失败就整批删掉并返回 null。</summary>
    private static IntPtr[]? MakeBrushes(uint[] colors)
    {
        var result = new IntPtr[colors.Length];
        for (var i = 0; i < colors.Length; i++)
        {
            result[i] = Win32Native.CreateSolidBrush(colors[i]);
            if (result[i] == IntPtr.Zero)
            {
                ReleaseBrushes(result);
                return null;
            }
        }
        return result;
    }

    /// <summary>删掉一批刷子，空句柄跳过。传默认空数组时什么也不做。</summary>
    private static void ReleaseBrushes(IntPtr[] brushes)
    {
        foreach (var h in brushes)
        {
            if (h != IntPtr.Zero)
                Win32Native.DeleteObject(h);
        }
    }

    /// <summary>
    /// 窗口四周那圈边框，拆成不会盖住 WebView 的窄条。
    /// 顶部那条高度用标题栏的实际像素高度（CSS 值 × DPI），否则 150% 缩放下会矮一截。
    ///
    /// **2026-12-01 起 <see cref="WebViewHost.ClientBorder"/> 是 0，四边条带的宽度全为 0，
    /// 这里实际只产出「整窗底色」那一条。** 代码和色表保留着 —— 边缘渐变是原本的设计，
    /// 换个把握得住的方式可能还会回来；而在 <c>Bounds</c> 语义没搞清之前硬留那 6px，
    /// 换来的是右侧和底部一条擦不干净的黑缝。
    /// </summary>
    private static IEnumerable<(Win32Native.Rect Rect, IntPtr Brush)> FrameStrips(
        IntPtr hwnd, Win32Native.Rect rc)
    {
        var b = WebViewHost.ClientBorder;
        if (rc.right <= b * 2 || rc.bottom <= b * 2)
            yield break;

        // 一副刷子都没有就别画了（正常情况下底色 + 四边都齐）
        if (_bgBrush == IntPtr.Zero && _edgeTop.Length == 0)
            yield break;

        var dpi = Win32Native.GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var bandBottom = b + (int)Math.Ceiling(TitleBarHeight * scale);

        if (!_loggedBand)
        {
            _loggedBand = true;
            ErrorLog.Note("frame",
                $"dpi={dpi} scale={scale:F3} bandBottom={bandBottom} " +
                $"(border {b} + {TitleBarHeight}px@{scale:F2} = {(int)Math.Ceiling(TitleBarHeight * scale)})");
        }

        // 整窗先铺一遍底子。
        //
        // **不能只画四边那几根条**：中间那块平时被 WebView 盖着看不见，但 WebView 起来之前
        // （启动后约 400 毫秒）那块是「从未绘制」的 —— DWM 给它的是白色。最大化启动时
        // 就是整屏白闪一下。铺一层底色，那 400 毫秒里看到的就是基色。
        //
        // **WebView 盖住客户区之后就不再铺了**（2026-11-23）：这一块是 2160×1503 ≈ 320 万像素，
        // 而一次 WM_ERASEBKGND 里它以外只有 64 条窄边（约 4.7 万像素）。实测窗口在交互中
        // 每秒被擦 100+ 次（3840×2160 @165Hz 的机器上），每次都白填 98% 的面积 —— 宿主
        // UI 线程被吃到出现 500–1000 ms 的 stall，而画面一点变化都没有。
        //
        // 什么时候还看不见 WebView 的中间那块：建窗口 → controller 就绪之前。那一段用
        // AppWindow.MarkWebViewCovered() 之后就不需要了，由 WebViewHost 在 controller
        // 起来时置位。
        //
        // **尺寸变了要补一次**：最大化 / 还原 / 拖动缩放之后客户区变大，WebView 子窗口跟上来
        // 之前那一帧是新露出来的未绘制区域。判据是「跟上一次铺底的尺寸不同」，不是「每次都铺」——
        // 拖动缩放过程中尺寸一直在变，那就一直在铺，这是应该的。
        if (!_webViewCovers || rc.right != _filledW || rc.bottom != _filledH)
        {
            if (_bgBrush == IntPtr.Zero)
                yield break;

            yield return (new Win32Native.Rect
            {
                left = 0, top = 0, right = rc.right, bottom = rc.bottom,
            }, _bgBrush);

            _filledW = rc.right;
            _filledH = rc.bottom;
        }

        // 四边各按整窗 2D 渐变的走势铺。页面从 (6,6) 开始，所以顶上那 6px 和左右各 6px
        // 全归宿主 —— 对不齐就是一圈异色边。
        //
        // 四边都必须分段：右侧和底部原来各是一块单色，而页面右侧纵向跨 15 个色阶，
        // 单色填进去就成了一条看得见的竖线。段数和色表里的数组长度一一对应。

        // ① 顶部横条：横向 32 段
        var tn = _edgeTop.Length;
        for (var i = 0; i < tn; i++)
        {
            var x0 = (int)((long)rc.right * i / tn);
            var x1 = (int)((long)rc.right * (i + 1) / tn);
            if (x1 <= x0)
                continue;

            yield return (new Win32Native.Rect
            {
                left = x0, top = 0, right = x1, bottom = b,
            }, _edgeTop[i]);
        }

        // ② / ③ 左右两条竖边：**第 0 段单独覆盖标题栏那一段**，1..15 段覆盖内容区。
        // 分界放在 bandBottom 上不是随便挑的：设置面板的遮罩是 inset:28px，从标题栏下沿
        // 才开始压暗，混过去的段会横跨明暗两边，左上/右上就各出一块 6px 宽的黑斑。
        var ln = _edgeLeft.Length;
        var rn = _edgeRight.Length;

        if (ln > 0 && bandBottom > b && bandBottom < rc.bottom - b)
        {
            yield return (new Win32Native.Rect
            {
                left = 0, top = b, right = b, bottom = bandBottom,
            }, _edgeLeft[0]);

            if (rn > 0)
            {
                yield return (new Win32Native.Rect
                {
                    left = rc.right - b, top = b, right = rc.right, bottom = bandBottom,
                }, _edgeRight[0]);
            }

            var contentTop = bandBottom;
            var contentH = rc.bottom - b - contentTop;
            var lRest = ln - 1;
            var rRest = rn - 1;

            for (var i = 0; i < lRest; i++)
            {
                var y0 = contentTop + (int)((long)contentH * i / lRest);
                var y1 = contentTop + (int)((long)contentH * (i + 1) / lRest);
                if (y1 <= y0)
                    continue;

                yield return (new Win32Native.Rect
                {
                    left = 0, top = y0, right = b, bottom = y1,
                }, _edgeLeft[i + 1]);
            }

            for (var i = 0; i < rRest; i++)
            {
                var y0 = contentTop + (int)((long)contentH * i / rRest);
                var y1 = contentTop + (int)((long)contentH * (i + 1) / rRest);
                if (y1 <= y0)
                    continue;

                yield return (new Win32Native.Rect
                {
                    left = rc.right - b, top = y0, right = rc.right, bottom = y1,
                }, _edgeRight[i + 1]);
            }
        }
        else
        {
            // 窗口太矮、bandBottom 不成立：退化成整条均分，至少不会漏画。
            var innerH = rc.bottom - b * 2;

            for (var i = 0; i < ln; i++)
            {
                var y0 = b + (int)((long)innerH * i / ln);
                var y1 = b + (int)((long)innerH * (i + 1) / ln);
                if (y1 <= y0)
                    continue;

                yield return (new Win32Native.Rect
                {
                    left = 0, top = y0, right = b, bottom = y1,
                }, _edgeLeft[i]);
            }

            for (var i = 0; i < rn; i++)
            {
                var y0 = b + (int)((long)innerH * i / rn);
                var y1 = b + (int)((long)innerH * (i + 1) / rn);
                if (y1 <= y0)
                    continue;

                yield return (new Win32Native.Rect
                {
                    left = rc.right - b, top = y0, right = rc.right, bottom = y1,
                }, _edgeRight[i]);
            }
        }

        // ④ 底部横条：横向 32 段
        var bn = _edgeBottom.Length;
        for (var i = 0; i < bn; i++)
        {
            var x0 = (int)((long)rc.right * i / bn);
            var x1 = (int)((long)rc.right * (i + 1) / bn);
            if (x1 <= x0)
                continue;

            yield return (new Win32Native.Rect
            {
                left = x0, top = rc.bottom - b, right = x1, bottom = rc.bottom,
            }, _edgeBottom[i]);
        }
    }

    /// <summary>
    /// 读回「深色标题栏」开关：1 = 深色，0 = 浅色，负数 = 读不到。
    /// 自检用。没这个的话，「标题栏跟着主题变」只能靠人眼看，回归测试里等于没有断言。
    /// </summary>
    public static int ReadDarkTitleBar()
    {
        var window = _current;
        if (window is null)
            return -1;

        return Win32Native.DwmGetWindowAttribute(
            window.Handle, Win32Native.DWMWA_USE_IMMERSIVE_DARK_MODE, out var value, sizeof(int)) == 0
            ? value
            : -2;
    }

    /// <summary>阻塞式消息循环，直到收到 WM_QUIT。</summary>
    public void RunMessageLoop()
    {
        while (true)
        {
            var result = Win32Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0);
            if (result <= 0)
            {
                // 退出原因必须留痕：0 = 收到 WM_QUIT，-1 = GetMessage 本身出错。
                // 两者表现一样（进程安静消失），不记就永远分不清。
                Core.Diagnostics.ErrorLog.Note("lifecycle",
                    $"msg loop exit: GetMessage={result} msg=0x{msg.message:X4} w=0x{msg.wParam:X}");
                break;
            }

            Win32Native.TranslateMessage(ref msg);
            Win32Native.DispatchMessageW(ref msg);
        }
    }

    public void PostQuit() => Win32Native.PostQuitMessage(0);

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case UiSynchronizationContext.RunCallbackMessage:
                _current?.Context.Drain();
                return IntPtr.Zero;

            // ---- 鼠标：composition 之后全落在宿主窗口上，转发给 WebView ----
            //
            // 换成 visual hosting 后 WebView 不再有自己的子窗口（2026-12-01，为了根治
            // ctfmon 累积 —— MEMORY-ctfmon.md §12），原来由 Chromium 子窗口直接收的
            // 鼠标消息现在到不了页面，不转发就一个点击都没有。
            // lParam 是客户区坐标，正好是 SendMouseInput 要的坐标系，不用换算。
            case Win32Native.WM_MOUSEMOVE:
                // 每次进入客户区都要重挂一次：TrackMouseEvent 只生效一次，收到 LEAVE 后自动失效。
                // 不挂的话鼠标移出窗口页面收不到 mouseleave，hover 状态会一直粘着
                // （趋势图那条指示线最明显）。
                if (!_mouseTracking)
                {
                    var tme = new Win32Native.TrackMouseEventData
                    {
                        // 固定 24，不用 Marshal.SizeOf：结构是 cbSize(4) + dwFlags(4) +
                        // hwndTrack(8) + dwHoverTime(4)，x64 下对齐到 24。Panz 只发 win-x64。
                        // NativeAOT 下 SizeOf<T> 要运行时类型信息，这里不值得为它引入依赖。
                        cbSize = 24,
                        dwFlags = Win32Native.TME_LEAVE,
                        hwndTrack = hwnd,
                    };
                    _mouseTracking = Win32Native.TrackMouseEvent(ref tme);
                }
                _lastMouseX = (short)(lParam.ToInt64() & 0xFFFF);
                _lastMouseY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                ForwardMouse(HostMouseKind.Move, lParam, 0);
                break;

            case Win32Native.WM_MOUSELEAVE:
                _mouseTracking = false;
                // 这条消息的 lParam 无效，用最后一次已知坐标。
                _input?.HostMouse(HostMouseKind.Leave, _lastMouseX, _lastMouseY, 0);
                break;

            case Win32Native.WM_LBUTTONDOWN:
                ForwardMouse(HostMouseKind.LeftDown, lParam, 0);
                break;

            case Win32Native.WM_LBUTTONUP:
                ForwardMouse(HostMouseKind.LeftUp, lParam, 0);
                break;

            case Win32Native.WM_RBUTTONDOWN:
                ForwardMouse(HostMouseKind.RightDown, lParam, 0);
                break;

            case Win32Native.WM_RBUTTONUP:
                ForwardMouse(HostMouseKind.RightUp, lParam, 0);
                break;

            case Win32Native.WM_MOUSEWHEEL:
            {
                // 滚轮的 lParam 是**屏幕坐标**，其余鼠标消息是客户区坐标 —— 这里必须换算。
                var pt = new Win32Native.Point
                {
                    x = (short)(lParam.ToInt64() & 0xFFFF),
                    y = (short)((lParam.ToInt64() >> 16) & 0xFFFF),
                };
                Win32Native.ScreenToClient(hwnd, ref pt);
                var delta = (short)((long)wParam >> 16);
                _input?.HostMouse(HostMouseKind.Wheel, pt.x, pt.y, delta);
                break;
            }

            // 光标由页面决定。窗口型模式下 Chromium 的子窗口在 WM_SETCURSOR 里自己设，
            // visual hosting 下没人设了，鼠标停在链接上也不会变成手型。
            case Win32Native.WM_SETCURSOR:
                if (((long)lParam & 0xFFFF) == Win32Native.HTCLIENT && _input is { } input)
                {
                    var cursor = input.CurrentCursor();
                    if (cursor != IntPtr.Zero)
                    {
                        Win32Native.SetCursor(cursor);
                        return (IntPtr)1;   // 已处理，别再让系统设成箭头
                    }
                }
                break;

            // UI 线程心跳：100 ms 一次。主线程被堵住时这个回调会迟到，
            // 迟到多少就是被堵多久 —— 用它能一句话判定「卡在宿主还是卡在页面」。
            case Win32Native.WM_TIMER:
                if (wParam == HeartbeatTimerId)
                {
                    var now = Environment.TickCount64;
                    var gap = (int)(now - _heartbeatAt);
                    _heartbeatAt = now;
                    if (gap > HeartbeatStallMs)
                    {
                        var text = $"[stall] host-ui {gap} ms";
                        Core.Diagnostics.ErrorLog.Note("stall", $"host-ui {gap} ms");
                        Console.WriteLine(text);
                    }
                    return IntPtr.Zero;
                }
                break;

            // 最小尺寸。客户区等于整个窗口（自绘标题栏）之后，系统只保证「标题栏那么宽」
            // —— 大约 136×39，能拖成一条缝。这里按 CSS 像素给下限，再按 DPI 折物理像素：
            // 换 150% 缩放还要能拖到同样多的内容，不能拿物理像素当常量。
            case Win32Native.WM_ACTIVATE:
                // 每次被激活（用户点进来，或被 SetForegroundWindow 拉到前台）都把文档焦点
                // 重新交给 WebView。到这一刻窗口才算前台窗口，MoveFocus 才会被 Chromium 认。
                // 不在这条消息里同步调 WebView2：激活流程正在中间态，重入 COM 不安全，
                // 而且 Chromium 不认 —— 必须投递回消息循环，等这次激活走完再要焦点。
                // 每次激活都做而不是只做第一次：见 OnActivated 的注释（ctfmon 记账那条路）。
                // wParam 低位是 WA_ACTIVE / WA_CLICKACTIVE（0 = 失活），高位是「是否最小化」。
                // 不能拿整个 wParam 判非零：失活 + 最小化时高位为 1，会被当成激活。
                if (((long)wParam & 0xFFFF) != 0)
                {
                    // **不在这里同步 SetFocus(hwnd)。** 2026-12-01 实测：激活流程中间同步把
                    // Win32 焦点抢回宿主，再 Post MoveFocus 还回去，这一抢一还正是把
                    // Chromium 的 TSF 输入状态搞坏的组合 —— 表现是中文候选框跑到窗口左上角
                    // （wry #1924 同款症状，根因在 WebView2 侧，宿主侧只能绕）。
                    // 现在只 Post：等激活走完再 MoveFocus，激活过程中系统本来就会把焦点
                    // 交给 Chromium 的输入窗口。
                    _current?.Context.Post(_ => _onActivated?.Invoke(), null);
                }
                break;

            case Win32Native.WM_GETMINMAXINFO:
            {
                var mmi = (Win32Native.MINMAXINFO*)lParam;
                var dpiScale = Win32Native.GetDpiForWindow(hwnd) / 96.0;
                if (dpiScale <= 0) { dpiScale = 1; }
                var minW = (int)Math.Round(MinWidthCss * dpiScale);
                var minH = (int)Math.Round(MinHeightCss * dpiScale);

                /* 屏幕工作区比下限还小时（1366×768 的笔记本）以下限会把窗口顶出屏幕，
                   系统又不许拖小于 ptMinTrackSize —— 那样连底边都够不着。以工作区为准。 */
                var work = new Win32Native.Rect();
                if (Win32Native.SystemParametersInfoW(Win32Native.SPI_GETWORKAREA, 0, ref work, 0))
                {
                    minW = Math.Min(minW, Math.Max(1, work.right - work.left));
                    minH = Math.Min(minH, Math.Max(1, work.bottom - work.top));
                }

                mmi->ptMinTrackSize.x = minW;
                mmi->ptMinTrackSize.y = minH;
                return IntPtr.Zero;
            }

            // 自绘标题栏的核心：让客户区等于整个窗口矩形，系统标题栏那一行就不再占地方。
            //
            // 2026-11-29 拿 ctfmon 的 PID 判据复测过两种写法（直接返 0 / 先 DefWindowProc
            // 再把上边界拉回窗口顶）和退回标准窗口，三种都一样：该涨的涨、该崩的崩。
            // 「标准窗口不崩」是假象 —— 点到的是系统标题栏，根本没碰到 WebView。
            // 别再往窗口形态上找了。
            case Win32Native.WM_NCCALCSIZE:
                if (wParam != IntPtr.Zero)
                {
                    var p = (Win32Native.NCCALCSIZE_PARAMS*)lParam;

                    if (Win32Native.IsZoomed(hwnd))
                    {
                        // 最大化时系统把窗口往外扩了一圈边框，直接返 0 会让内容超出屏幕边缘。
                        // 换回显示器工作区，边就齐了。
                        var mon = Win32Native.MonitorFromWindow(hwnd, Win32Native.MONITOR_DEFAULTTONEAREST);
                        var mi = new Win32Native.MONITORINFO
                        {
                            cbSize = Marshal.SizeOf<Win32Native.MONITORINFO>(),
                        };
                        if (Win32Native.GetMonitorInfoW(mon, ref mi))
                            p->rgrc0 = mi.rcWork;
                    }

                    return IntPtr.Zero;
                }
                break;

            // 没有非客户区就没有可拖的边框，缩放区得自己声明。
            // 标题栏区域**不**在这里返回 HTCAPTION —— 那一行上面有菜单和窗口按钮，
            // 交回 CLIENT 才能让页面收到点击；拖动由页面 mousedown 发消息触发（见 BeginDrag）。
            case Win32Native.WM_NCHITTEST:
            {
                var x = (short)(lParam.ToInt64() & 0xFFFF);
                var y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                var pt = new Win32Native.Point { x = x, y = y };
                Win32Native.ScreenToClient(hwnd, ref pt);

                Win32Native.GetClientRect(hwnd, out var rc);
                var cw = rc.right - rc.left;
                var ch = rc.bottom - rc.top;
                const int g = Win32Native.ResizeBorder;

                var left = pt.x < g;
                var right = pt.x >= cw - g;
                var top = pt.y < g;
                var bottom = pt.y >= ch - g;

                // 最大化/全屏时贴边，不留缩放区（否则鼠标在屏幕边缘会变成缩放光标）。
                if (!Win32Native.IsZoomed(hwnd))
                {
                    if (top && left) return (IntPtr)Win32Native.HTTOPLEFT;
                    if (top && right) return (IntPtr)Win32Native.HTTOPRIGHT;
                    if (bottom && left) return (IntPtr)Win32Native.HTBOTTOMLEFT;
                    if (bottom && right) return (IntPtr)Win32Native.HTBOTTOMRIGHT;
                    if (left) return (IntPtr)Win32Native.HTLEFT;
                    if (right) return (IntPtr)Win32Native.HTRIGHT;
                    if (top) return (IntPtr)Win32Native.HTTOP;
                    if (bottom) return (IntPtr)Win32Native.HTBOTTOM;
                }

                // 标题栏那块交给 WebView 自己回答：页面里标了 app-region:drag 的元素
                // 会被 Chromium 报成 Caption，这里据此返回 HTCAPTION，拖动、双击最大化、
                // 右键系统菜单就都是系统原生行为。
                //
                // 窗口型 controller 时代这一条不用写 —— 鼠标落在 Chromium 子窗口上时
                // 父窗口根本收不到 NCHITTEST，是子窗口自己回答的。换成 composition
                // （visual hosting，2026-12-01）之后 HitTest 全归宿主，得主动问。
                if (_input is { } hitInput && pt.x >= 0 && pt.y >= 0 && pt.x < cw && pt.y < ch)
                {
                    // 坐标要减掉 ClientBorder：WebView 的内容原点在 (6,6)，不是客户区原点。
                    // 不减的话整条标题栏会往左上错 6px —— 按钮边缘刚好落进 drag 区，
                    // 表现是「标题栏上的按钮点不动」，很难往坐标系上想。
                    //
                    // 必须用 pt（ScreenToClient 之后），不是 x/y —— lParam 给的是**屏幕坐标**。
                    // 2026-12-01 接入 composition 时这里写成 x/y，于是每次都拿屏幕坐标去问
                    // Chromium，永远落在内容区，标题栏拖不动、双击不最大化，而边框缩放是正常的
                    // （那几行用的是 pt），看起来像「app-region 没生效」，查了很久。
                    var region = hitInput.NonClientRegion(
                        pt.x - WebViewHost.ClientBorder, pt.y - WebViewHost.ClientBorder);
                    // 拖动区判不出来时的唯一线索：默认关，鼠标每动一次都会问一遍。
                    // PANZ_HIT_TRACE=1 打开，看 client 是不是客户区坐标、region 是不是全 1。
                    if (Environment.GetEnvironmentVariable("PANZ_HIT_TRACE") == "1")
                        Core.Diagnostics.ErrorLog.Note("hit",
                            $"client=({pt.x},{pt.y}) -> region={region}");
                    if (region == 2 /*COREWEBVIEW2_NON_CLIENT_REGION_KIND_CAPTION*/)
                        return (IntPtr)Win32Native.HTCAPTION;
                }

                break;
            }

            // 四周那圈边框自己擦。默认整窗一种底色，但标题栏那一段必须用标题栏色 ——
            // 否则标题栏会被一圈更深的底面包住，看起来像嵌在相框里。
            case Win32Native.WM_ERASEBKGND:
            {
                var window = _current;
                if (window is null || _bgBrush == IntPtr.Zero)
                    break;

                var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                var nowTick = Environment.TickCount64;
                _eraseGapSum += (int)(nowTick - _eraseLastTick);
                _eraseLastTick = nowTick;

                _eraseCount++;
                var stripCount = 0;
                Win32Native.GetClientRect(hwnd, out var rc);
                foreach (var (rect, brush) in FrameStrips(hwnd, rc))
                {
                    var r = rect;   // 迭代变量不能直接 ref 传出
                    Win32Native.FillRect(wParam, ref r, brush);
                    stripCount++;
                }

                var us = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1_000_000
                         / System.Diagnostics.Stopwatch.Frequency;
                _eraseCostUs += us;

                if (_eraseCount == 1 || _eraseCount % 200 == 0)
                {
                    ErrorLog.Note("paint",
                        $"erase #{_eraseCount} strips={stripCount} "
                        + $"avgCost={(_eraseCostUs / 200.0 / 1000.0):F2}ms "
                        + $"avgGap={(_eraseGapSum / 200.0):F1}ms "
                        + $"rect={rc.right}x{rc.bottom}");
                    _eraseCostUs = 0;
                    _eraseGapSum = 0;
                }

                return (IntPtr)1;   // 已处理，别再让系统用类刷子擦一遍
            }

            case Win32Native.WM_SIZE:
            {
                // 最小化不是「客户区变小」，是「客户区没了」。系统这时候给的
                // GetClientRect 既不是 0 也不是原尺寸，而是窗口图标的大小 ——
                // 普通窗口实测 237×39，最大化窗口实测 0×0。
                //
                // 转发下去就等于告诉 WebView「窗口只有 231px 宽」：页面按
                // @media (max-width:560px) 整页重排成单列（卷卡片 4 列 → 1 列竖排、
                // 表格塌成一列）。还原时再从 231 重排回 954，这一次重排正好压在系统的
                // 还原动画上 —— 动画期间 DWM 合成的是还在重排中的画面，所以看到
                // 「卡片先竖排、还原完成后变横排」。别的页面不跳是因为它们在这个
                // 宽度下没有换列断点，重排看起来就是等比缩放。
                //
                // 跳过这一路之后，最小化期间 WebView 保持原尺寸，还原时尺寸没变
                // （WebViewHost.Resize 里 _lastW 短路），页面一次都不用重排。
                //
                // 顺带：IsZoomed 对「先最大化、再最小化」的窗口返回 false，同一时刻
                // 取它会误判成「用户取消了最大化」—— 页面标题栏图标切成「最大化」再
                // 切回来，CapturePlacement 还会把 maximized 记成 false。所以整段跳过。
                if ((uint)wParam.ToInt64() == Win32Native.SIZE_MINIMIZED)
                    return IntPtr.Zero;

                var window = _current;
                if (window is not null)
                {
                    var (w, h) = window.ClientSize();
                    window.ClientResized?.Invoke(w, h);
                    window.MaximizedChanged?.Invoke(Win32Native.IsZoomed(hwnd));
                }

                // visual hosting 下 WebView 没有可跟随的子窗口，位置/尺寸变化必须由宿主通报，
                // 否则它按旧坐标系摆 IME 候选框和页面内弹出的东西。
                // force：客户区尺寸真的变了，别等节流。
                _input?.ParentMoved(true);

                // 最大化 / 还原会改变「该记住哪块矩形」，得记一次。拖动缩放过程中的
                // WM_SIZE 不动它 —— 那一段由 WM_EXITSIZEMOVE 统一收尾。
                var zoomed = Win32Native.IsZoomed(hwnd);
                if (zoomed != _lastZoomed)
                {
                    _lastZoomed = zoomed;
                    CapturePlacement(hwnd);
                }
                return IntPtr.Zero;
            }

            // 拖动 / 缩放结束。窗口位置只在松手那一刻存一次，过程中不碰盘。
            case Win32Native.WM_EXITSIZEMOVE:
                CapturePlacement(hwnd);
                // 松手强制补一次：拖动期间那些 WM_MOVE 会被节流掉，而窗口停稳之后的
                // 那一次对齐才是用户输入时生效的。
                _input?.ParentMoved(true);
                break;

            // 窗口被移动。visual hosting 下没有子窗口跟过来，WebView 的坐标系要宿主通报 ——
            // 不通报的后果是 IME 候选框和页面内弹层按旧位置摆放（候选框跑到窗口左上角
            // 那类现象）。**移动也会把 Chromium 的输入窗口缩回 0×0**，所以这里不只是
            // 「通报位置」，还得重新对齐它的尺寸（WebViewHost.ParentMoved 里做，80ms 节流）。
            case Win32Native.WM_MOVE:
                _input?.ParentMoved(false);
                break;

            // 换显示器，DPI 变了。visual hosting 下 WebView 自己检测不到，缩放比要重设 ——
            // 不设就当 1.0 排版（2026-12-01 实测 composition 启动后读回的就是 1.000，
            // 而窗口是 120 DPI）。
            case Win32Native.WM_DPICHANGED:
                _input?.DpiChanged(hwnd);
                // 换显示器同样要重对齐输入窗口：缩放比一变，Chromium 内部会按新 DPI 重建
                // 一批东西，那个 0×0 的根窗口也在其中。紧跟其后的 WM_SIZE / WM_MOVE 通常
                // 会补上，但不指望 —— 这两条系统不保证一定发（同 DPI 换屏就不发 WM_DPICHANGED，
                // 发了也不一定带尺寸变化）。重复调用内部会读回真实尺寸跳过，没有代价。
                _input?.ParentMoved(true);
                break;

            case Win32Native.WM_CLOSE:
            {
                // 关窗口之前先把窗口藏掉。
                //
                // 不藏的话用户会看到两块黑矩形闪一下：宿主窗口本身从来不画客户区中间那块
                // （WM_ERASEBKGND 只填四周那 6px 边框条，中间一直由 WebView 的子窗口盖着），
                // 收尾时 controller.Close() 把 WebView2 那两个子窗口（承载窗口 + 渲染窗口）
                // 撤掉，露出来的就是从未绘制过的区域 —— 黑色。最大化时子窗口是整屏大小，
                // 两块错开就很显眼；小窗口时同样存在，只是被界面其他内容糊过去了。
                //
                // 隐藏窗口是同步生效的（SW_HIDE 直接改可见状态，不等重绘），所以后面的
                // WebView 拆除、进程退出全在看不见的情况下完成。顺手也免了「关闭动画期间
                // 窗口内容重新布局」那一串 WM_SIZE。
                // 藏之前把位置记下来 —— 窗口不可见之后 GetWindowPlacement 拿到的
                // showCmd 会变，保存出来的「上次是最小化」就错了。
                CapturePlacement(hwnd);

                // 关窗口就是退出进程。
                //
                // 2026-11-29 短暂改成过「只隐藏、5 分钟后才退」，想靠减少 WebView2 会话数来
                // 压 ctfmon 的累积。实测代价对不上：隐藏态占 143 MB 专用工作集（宿主 11 +
                // WebView2 131），官方 TrySuspendAsync 压不下去（142.2 → 148.0 MB），而
                // 「只留宿主进程、不保留状态」等于每次重建会话、照样涨。恢复「关了就走」。
                //
                // ctfmon 累积 2026-11-30 查清：是 Chromium 建 TSF context 的固定成本，每会话一次，
                // 点过页面再切回就触发。**2026-12-01 换 composition 之后已经消失**，这条不再成立；
                // 「关了就走」保持原样（隐藏驻留那笔账本来就是因为想压它）。
                Win32Native.ShowWindow(hwnd, Win32Native.SW_HIDE);
                Core.Diagnostics.ErrorLog.Note("lifecycle", "close: window hidden, quitting");

                Win32Native.PostQuitMessage(0);
                return IntPtr.Zero;
            }

        }

        return Win32Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    /// <summary>
    /// 把当前窗口位置记进 <see cref="SettingsStore"/>；设置没开时它自己会忽略。
    ///
    /// 两条分支，因为最大化状态下系统给的数据不可靠：
    ///
    /// - **最大化**：`GetWindowRect` 是整屏不能要；`rcNormalPosition` 也会被改写（我们是用
    ///   SetWindowLongPtr 直接置样式的，系统会顺手把它改成自己算的默认值，实测位置会漂移）。
    ///   所以位置保持上次记的那份，只翻转标志。只有**第一次**记录就赶上最大化时没得选，
    ///   才退回用 rcNormalPosition。
    /// - **非最大化**：`rcNormalPosition` 就是窗口矩形，直接存。
    /// </summary>
    private static void CapturePlacement(IntPtr hwnd)
    {
        if (!SettingsStore.WindowEnabled)
            return;

        var placement = new Win32Native.WINDOWPLACEMENT
        {
            length = Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>(),
        };

        if (Win32Native.IsZoomed(hwnd))
        {
            Core.Diagnostics.ErrorLog.Note("window-state", "capture: maximized");
            if (SettingsStore.WindowHasPlacement)
            {
                SettingsStore.RememberWindowMaximized(true);
                return;
            }

            // 没有历史位置：只能用系统给的还原矩形（可能是个默认值，但总比 0 强）
            if (Win32Native.GetWindowPlacement(hwnd, ref placement))
            {
                var r = placement.rcNormalPosition;
                if (r.right > r.left && r.bottom > r.top)
                {
                    SettingsStore.RememberWindow(
                        r.left, r.top, r.right - r.left, r.bottom - r.top, true);
                }
            }
            return;
        }

        if (!Win32Native.GetWindowPlacement(hwnd, ref placement))
            return;

        var rc = placement.rcNormalPosition;
        Core.Diagnostics.ErrorLog.Note("window-state",
            $"capture: normal {rc.left},{rc.top} {rc.right - rc.left}x{rc.bottom - rc.top}");
        SettingsStore.RememberWindow(
            rc.left, rc.top, rc.right - rc.left, rc.bottom - rc.top, false);
    }

    /// <summary>设置里刚把开关拨开：立刻把当前位置存下来，不用等用户再拖一次窗口。</summary>
    public static void RememberPlacementNow()
    {
        var window = _current;
        if (window is not null)
            CapturePlacement(window.Handle);
    }

    /// <summary>窗口最大化状态变化。页面靠它切换右上角那个「最大化 / 还原」图标。</summary>
    public event Action<bool>? MaximizedChanged;

    /// <summary>
    /// 设置面板遮罩：<paramref name="hex"/> 是遮罩**本色**（<c>#rrggbb</c>，空 = 面板关了），
    /// <paramref name="alpha"/> 是它的不透明度。
    ///
    /// 传本色 + alpha 而不是「混合好的单色」，是因为四边是分段的：每段底色不同，
    /// 各混一次才是页面上的样子。早先传单色的版本有两个毛病 ——
    /// 一来页面拿 body 的背景色去混，而 body 是透明的，算出来是近黑的 #060810；
    /// 二来就算算对，一个色也盖不住 32 / 16 段的渐变。
    /// </summary>
    public static void SetScrimColor(string? hex, double alpha)
    {
        var window = _current;
        if (window is null)
            return;

        var rgb = 0u;
        var a = 0.0;

        if (!string.IsNullOrEmpty(hex) && hex.Length == 7 && hex[0] == '#' && alpha > 0 && alpha <= 1)
        {
            try
            {
                var r = Convert.ToInt32(hex.Substring(1, 2), 16);
                var g = Convert.ToInt32(hex.Substring(3, 2), 16);
                var b = Convert.ToInt32(hex.Substring(5, 2), 16);
                rgb = (uint)(b << 16 | g << 8 | r);   // COLORREF 0x00BBGGRR
                a = alpha;
            }
            catch
            {
                rgb = 0;
                a = 0;
            }
        }

        if (_scrimRgb == rgb && Math.Abs(_scrimAlpha - a) < 0.001)
            return;

        _scrimRgb = rgb;
        _scrimAlpha = a;
        RebuildFrameBrushes();

        Win32Native.RedrawWindow(window.Handle, IntPtr.Zero, IntPtr.Zero,
            Win32Native.RDW_INVALIDATE | Win32Native.RDW_ERASE | Win32Native.RDW_UPDATENOW);
    }

    /// <summary>开始拖动窗口。页面在标题栏空白处按下鼠标时调这个。</summary>
    public static void BeginDrag()
    {
        var window = _current;
        if (window is null)
            return;

        // 交给系统的移动循环：贴靠布局、拖到屏幕边缘吸附都还是原生行为。
        Win32Native.ReleaseCapture();
        Win32Native.SendMessageW(window.Handle, Win32Native.WM_NCLBUTTONDOWN, (IntPtr)Win32Native.HTCAPTION, IntPtr.Zero);
    }

    public static void Minimize()
    {
        var window = _current;
        if (window is not null)
            Win32Native.ShowWindow(window.Handle, Win32Native.SW_MINIMIZE);
    }

    public static void ToggleMaximize()
    {
        var window = _current;
        if (window is null)
            return;

        Win32Native.ShowWindow(window.Handle,
            Win32Native.IsZoomed(window.Handle) ? Win32Native.SW_RESTORE : Win32Native.SW_MAXIMIZE);
    }

    public static void Close()
    {
        var window = _current;
        if (window is not null)
            Win32Native.PostMessageW(window.Handle, Win32Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    public static bool IsMaximized()
        => _current is not null && Win32Native.IsZoomed(_current.Handle);

    /// <summary>
    /// 窗口类上挂着的图标句柄。0 表示没挂上（任务栏会是系统默认的空白图标）。
    /// AOT 下 LoadIcon 的资源和普通编译不完全一样，所以留个读回来的口子给冒烟兜底。
    /// </summary>
    public static IntPtr ClassIcon()
    {
        var window = _current;
        return window is null ? IntPtr.Zero : Win32Native.GetClassLongPtrW(window.Handle, Win32Native.GCLP_HICON);
    }

    /// <summary>当前客户区尺寸。冒烟算边缘坐标用。</summary>
    public static (int Width, int Height) CurrentClientSize()
    {
        var window = _current;
        if (window is null)
            return (0, 0);
        return window.ClientSize();
    }

    /// <summary>
    /// 问**真实鼠标会落到哪个窗口**、它说这一点算什么。这才是完整链路：
    /// <c>WindowFromPoint</c> 找到光标下最深的窗口（WebView2 的子 HWND），再问它命中测试。
    /// 返回 2 = Chromium 认了这块的 <c>app-region:drag</c>，系统会当标题栏处理。
    ///
    /// 不能用「遍历所有子窗口，有一个返回 2 就算过」—— WebView2 底下不止一个 HWND，
    /// 某些不参与鼠标的窗口对任何点都返回 HTCAPTION，那样测出来是假绿（踩过一次）。
    /// </summary>
    public static int ProbeChildHitTest(int clientX, int clientY)
    {
        var window = _current;
        if (window is null)
            return -1;

        var pt = new Win32Native.Point { x = clientX, y = clientY };
        Win32Native.ClientToScreen(window.Handle, ref pt);

        var target = Win32Native.WindowFromPoint(pt);
        if (target == IntPtr.Zero)
            return -2;

        var lp = (IntPtr)((pt.y << 16) | (pt.x & 0xFFFF));
        return (int)Win32Native.SendMessageW(
            target, Win32Native.WM_NCHITTEST, IntPtr.Zero, lp);
    }

    /// <summary>
    /// 把窗口提到最前并激活。
    /// 冒烟的命中测试依赖「窗口确实在最上层」—— `WindowFromPoint` 返回的是屏幕最上层的窗口，
    /// 只要被任何窗口盖住，测出来的就是别人的结果（踩过：hitDrag 莫名从 2 变 1）。
    /// </summary>
    public static void BringToFront()
    {
        var window = _current;
        if (window is null)
            return;

        const int HWND_TOPMOST = -1;
        const int HWND_NOTOPMOST = -2;
        var flags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE;

        Win32Native.ShowWindow(window.Handle, Win32Native.SW_SHOW);
        // 置顶再取消置顶 = 提到 Z 序最前，但不常驻置顶
        Win32Native.SetWindowPos(window.Handle, (IntPtr)HWND_TOPMOST, 0, 0, 0, 0, flags);
        Win32Native.SetWindowPos(window.Handle, (IntPtr)HWND_NOTOPMOST, 0, 0, 0, 0, flags);
        Win32Native.SetForegroundWindow(window.Handle);
    }

    /// <summary>光标下那个窗口是谁。诊断用，判断命中测试到底打到了哪个 HWND。</summary>
    public static string DescribeWindowAt(int clientX, int clientY)
    {
        var window = _current;
        if (window is null)
            return "no-window";

        var pt = new Win32Native.Point { x = clientX, y = clientY };
        Win32Native.ClientToScreen(window.Handle, ref pt);

        var target = Win32Native.WindowFromPoint(pt);
        if (target == IntPtr.Zero)
            return "none";
        if (target == window.Handle)
            return "self(main)";

        var cls = new System.Text.StringBuilder(64);
        var n = Win32Native.GetClassNameW(target, cls, 64);
        return n > 0 ? $"{cls} (0x{target.ToInt64():X})" : $"0x{target.ToInt64():X}";
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        // **进程退出前把窗口真正销毁**（2026-11-23 加）。
        //
        // 以前这里只清 _current，窗口是跟着进程一起消失的：消息循环退出后 Main 返回，
        // 窗口从未经过 DestroyWindow。少了这一步，TSF 那边还挂着这个 HWND 的输入上下文，
        // 进程一没它就成了悬空引用。
        //
        // 现在的退出路径是「WM_CLOSE 隐藏窗口 + PostQuitMessage → Main 返回 → 这里
        // DestroyWindow」（见 WM_CLOSE 分支），仍然经过这一步。
        //
        // **注意：这不是 ctfmon 崩溃的根因。** 2026-11-24 起先后把根因判成「没调 MoveFocus」
        // 和「Dispose 顺序」，两次都被后续数据推翻；2026-11-30 查清：是 Chromium 建 TSF context
        // 的固定成本每会话一次（点过页面再切回触发），OnActivated 的 MoveFocus 只能推迟它。
        // 这一段仍然值得保留 —— 干净退出是应该的。
        //
        // 顺序上必须在这里做、不能放 WM_CLOSE：using 是逆序释放，host 先 Dispose
        // （WebView2 的 controller / 子窗口先拆掉），再到窗口。反过来会先销毁 WebView 的
        // 承载窗口，controller.Close() 就会撞上一个已经没有的宿主。
        try
        {
            if (Handle != IntPtr.Zero)
                Win32Native.DestroyWindow(Handle);
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("window-destroy", ex);
        }

        if (_current == this)
            _current = null;
    }
}
