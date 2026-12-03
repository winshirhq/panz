namespace Panz.App.Platform;

/// <summary>
/// 只用得到的那几个 Win32 入口。刻意不引 CsWin32 / 不生成一大堆用不上的签名 ——
/// AOT 下每多一个 P/Invoke stub 都是白占体积。
/// </summary>
internal static class Win32Native
{
    public const int WS_OVERLAPPEDWINDOW = 0x00CF0000;
    public const int WS_MAXIMIZE = 0x01000000;
    public const int GWL_STYLE = -16;
    public const int GCLP_HICON = -14;
    public const int SW_HIDE = 0;
    public const int SW_SHOW = 5;
    public const int SW_MINIMIZE = 6;
    public const int SW_MAXIMIZE = 3;
    public const int SW_SHOWMAXIMIZED = 3;   // WINDOWPLACEMENT.showCmd 用的名字，同值
    public const int SW_RESTORE = 9;
    public const int COLOR_WINDOW = 5;
    public const int IDC_ARROW = 32512;
    public const uint WM_DESTROY = 0x0002;
    public const uint WM_SIZE = 0x0005;
    public const uint WM_ACTIVATE = 0x0006;
    /// <summary>窗口被移动（lParam 是新的左上角屏幕坐标）。visual hosting 下要转发给 WebView。</summary>
    public const uint WM_MOVE = 0x0003;
    /// <summary>窗口换到另一块显示器、DPI 变了。WebView 的缩放比要跟着重设。</summary>
    public const uint WM_DPICHANGED = 0x02E0;
    public const uint WM_CLOSE = 0x0010;
    public const uint WM_SYSCOMMAND = 0x0112;
    public const int SC_MAXIMIZE = 0xF030;

    // ---------------- 单实例 ----------------
    // SW_RESTORE / ShowWindow / SetForegroundWindow 上面已经有了，别再声明一遍
    public const int ERROR_ALREADY_EXISTS = 183;

    /// <summary>命名互斥量：进程刚起、窗口还没建好的那几百毫秒也能挡住第二个实例。</summary>
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateMutexW(IntPtr attributes, bool initialOwner, string name);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowW(string? className, string? windowName);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hwnd);

    public const uint WM_ERASEBKGND = 0x0014;
    /// <summary>
    /// 系统问「这个窗口最小 / 最大能多大」。自绘窗口不处理它时系统给的最小值只有
    /// 标题栏那么大（约 136×39），能拖成一条缝 —— 见 AppWindow 里的处理。
    /// </summary>
    public const uint WM_GETMINMAXINFO = 0x0024;
    public const uint WM_NCCALCSIZE = 0x0083;
    public const uint WM_NCHITTEST = 0x0084;
    public const uint WM_NCLBUTTONDOWN = 0x00A1;
    public const uint WM_NCRBUTTONUP = 0x00A5;

    // 鼠标：composition（visual hosting）之后 WebView 没有自己的子窗口，
    // 这些消息全落在宿主窗口上，必须由宿主转发给 WebView（见 WebViewHost.HostMouse）。
    public const uint WM_MOUSEMOVE = 0x0200;
    public const uint WM_LBUTTONDOWN = 0x0201;
    public const uint WM_LBUTTONUP = 0x0202;
    public const uint WM_RBUTTONDOWN = 0x0204;
    public const uint WM_RBUTTONUP = 0x0205;
    public const uint WM_MBUTTONDOWN = 0x0207;
    public const uint WM_MBUTTONUP = 0x0208;
    public const uint WM_MOUSEWHEEL = 0x020A;
    public const uint WM_MOUSELEAVE = 0x02A3;
    public const uint WM_SETCURSOR = 0x0020;

    // 指针（触摸 / 笔）：**触摸不走鼠标消息**。不处理这几条的话，系统把触点提升成
    // 一条合成的 WM_LBUTTONDOWN，手指一动提升就取消（系统判定成滑动手势），
    // 表现是「点得动、拖不动」（2026-12-03 用户反馈）。
    public const uint WM_POINTERUPDATE = 0x0245;
    public const uint WM_POINTERDOWN = 0x0246;
    public const uint WM_POINTERUP = 0x0247;
    public const uint WM_POINTERENTER = 0x0249;
    public const uint WM_POINTERLEAVE = 0x024A;
    public const uint WM_POINTERCAPTURECHANGED = 0x024C;

    public const int PT_MOUSE = 1;
    public const int PT_TOUCH = 2;
    public const int PT_PEN = 3;

    // 鼠标消息 wParam 低字里的键状态位。**和 COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS 的位值不同**
    // （那边是 1/2/4/8/16/32/64 另一套顺序），两边必须显式换算，不能强转。
    public const int MK_LBUTTON = 0x0001;
    public const int MK_RBUTTON = 0x0002;
    public const int MK_SHIFT = 0x0004;
    public const int MK_CONTROL = 0x0008;
    public const int MK_MBUTTON = 0x0010;

    /// <summary>TrackMouseEvent 的 dwFlags：离开窗口时发 WM_MOUSELEAVE。</summary>
    public const uint TME_LEAVE = 0x00000002;

    // WM_NCHITTEST 的返回值。只有窗口边缘需要（客户区无边框后要自己声明缩放区）。
    public const int HTCLIENT = 1;
    public const int HTCAPTION = 2;
    public const int HTLEFT = 10;
    public const int HTRIGHT = 11;
    public const int HTTOP = 12;
    public const int HTTOPLEFT = 13;
    public const int HTTOPRIGHT = 14;
    public const int HTBOTTOM = 15;
    public const int HTBOTTOMLEFT = 16;
    public const int HTBOTTOMRIGHT = 17;

    public const uint MONITOR_DEFAULTTONEAREST = 2;

    /// <summary>矩形不落在任何显示器上时返回 NULL —— 用它判断「上次存的窗口位置还在不在屏幕上」。</summary>
    public const uint MONITOR_DEFAULTTONULL = 0;

    /// <summary>拖动 / 缩放结束。保存窗口位置就靠它，不用在 WM_MOVE / WM_SIZE 里高频写盘。</summary>
    public const uint WM_EXITSIZEMOVE = 0x0232;
    public const uint SIZE_RESTORED = 0;
    public const uint SIZE_MINIMIZED = 1;
    public const uint SIZE_MAXIMIZED = 2;

    /// <summary>拖动时可以抓的边框宽度（像素）。太窄会点不中，太宽会吃掉页面边缘的点击。</summary>
    public const int ResizeBorder = 6;

    /// <summary>SystemParametersInfo 动作：取主显示器工作区（已排除任务栏）。</summary>
    public const uint SPI_GETWORKAREA = 0x0030;

    // DwmSetWindowAttribute 的属性号。19 / 20 是「深色标题栏」开关（Win10 1809 用 19，
    // 1909+ 用 20，两个都写一次最省事）；35 / 36 是 Win11 才有的自定义标题栏底色与文字色。
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    /// <summary>Win11：窗口圆角偏好（DWMWCP_ROUND = 2）。客户区撑满后仍要圆角，靠它。</summary>
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWCP_ROUND = 2;

    /// <summary>Win11：窗口边框颜色。设成 <see cref="DWMWA_COLOR_NONE"/> 就去掉 DWM 画的那圈边。</summary>
    public const int DWMWA_BORDER_COLOR = 34;

    /// <summary>DWMWA_COLOR_NONE —— 告诉 DWM 别画这个部件。</summary>
    public const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);

    public const int DWMWA_CAPTION_COLOR = 35;
    public const int DWMWA_TEXT_COLOR = 36;

    // SetWindowPos 标志
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;

    public delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>子类化别人的窗口时把消息转回原窗口过程。**不能直接调 DefWindowProc**，会丢掉原行为。</summary>
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr CallWindowProcW(IntPtr prevWndProc, IntPtr hwnd, uint msg,
        IntPtr wParam, IntPtr lParam);

    /// <summary><c>GWL_WNDPROC</c> 的 x64 等价物 —— 别用 <c>GWL_WNDPROC</c>(-4) 配 GetWindowLongW，句柄会被截断。</summary>
    public const int GWLP_WNDPROC = -4;
    public const int GWL_EXSTYLE = -20;

    /// <summary>「这个点不归我」。命中测试返回它，消息继续往上给父窗口。</summary>
    public const int HTTRANSPARENT = -1;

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
    public struct Rect
    {
        public int left, top, right, bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Point
    {
        public int x, y;
    }

    /// <summary>WM_NCCALCSIZE 的入参（wParam == TRUE 时）。只需要 rgrc[0] 里那个矩形。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NCCALCSIZE_PARAMS
    {
        public Rect rgrc0;
        public Rect rgrc1;
        public Rect rgrc2;
        public IntPtr lppos;
    }

    /// <summary>
    /// <c>WM_GETMINMAXINFO</c> 的出参。只填 <c>ptMinTrackSize</c>，其余原样留给系统。
    /// 顺序不能动 —— 这是 Win32 的结构，五个 POINT 挨着排。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MINMAXINFO
    {
        public Point ptReserved;
        public Point ptMaxSize;
        public Point ptMaxPosition;
        public Point ptMinTrackSize;
        public Point ptMaxTrackSize;
    }

    /// <summary>
    /// <c>GetWindowPlacement</c> 的入参。**<c>rcNormalPosition</c> 是关键**：
    /// 窗口最大化或最小化时，它仍然是「还原后」的那个矩形 —— 直接读 <c>GetWindowRect</c>
    /// 拿到的是整屏，最小化时还是 (-32000, -32000)。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public Point ptMinPosition;
        public Point ptMaxPosition;
        public Rect rcNormalPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public uint dwFlags;
    }

    /// <summary>
    /// <c>POINTER_INFO</c>（winuser.h）。字段顺序和类型必须逐字对上 ——
    /// 这个结构是 <c>GetPointerInfo</c> 直接写进我们内存的，错一个字段后面全是垃圾。
    /// HANDLE / HWND 用 IntPtr（x64 下 8 字节），别用 int。
    /// </summary>
    public struct POINTER_INFO
    {
        public int pointerType;
        public uint pointerId;
        public uint frameId;
        public int pointerFlags;
        public IntPtr sourceDevice;
        public IntPtr hwndTarget;
        public Point ptPixelLocation;
        public Point ptHimetricLocation;
        public Point ptPixelLocationRaw;
        public Point ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetPointerInfo(uint pointerId, out POINTER_INFO pointerInfo);

    /// <summary>返回 FALSE 表示这个 id 已经不新鲜了（触点已抬起），调用方直接跳过。</summary>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetPointerType(uint pointerId, out int pointerType);

    /// <summary>
    /// 取指针设备的 <c>POINTER_DEVICE_RECT</c>（himetric 空间）和 <c>POINTER_DISPLAY_RECT</c>
    /// （屏幕像素空间）。两者是 himetric ↔ 像素 的唯一换算依据 ——
    /// WebView2 的 <c>ICoreWebView2PointerInfo</c> 要求 himetric 也是 WebView 坐标，
    /// 不给这两个矩形就只能瞎猜。
    /// </summary>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetPointerDeviceRects(IntPtr device, out Rect pointerDeviceRect, out Rect displayRect);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GetModuleHandleW([MarshalAs(UnmanagedType.LPWStr)] string? name);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

    /// <summary>从 exe 资源里取图标。<paramref name="name"/> 是资源 ID（csproj 的
    /// ApplicationIcon 编出来就是 1）。**NativeAOT 下实测取不到**，见 AppWindow.LoadAppIcon。</summary>
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr LoadIconW(IntPtr instance, IntPtr name);

    /// <summary>从 .ico 文件加载图标。AOT 下这是唯一能拿到自定义图标的路径。</summary>
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr LoadImageW(IntPtr instance, string name, uint type, int cx, int cy, uint load);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    public const uint IMAGE_ICON = 1;
    public const uint LR_LOADFROMFILE = 0x00000010;
    public const int IDI_APPLICATION = 32512;
    public const int SM_CXICON = 11;
    public const int SM_CYICON = 12;
    public const int SM_CXSMICON = 49;
    public const int SM_CYSMICON = 50;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateWindowExW(
        int exStyle,
        [MarshalAs(UnmanagedType.LPWStr)] string className,
        [MarshalAs(UnmanagedType.LPWStr)] string windowName,
        int style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool AdjustWindowRectEx(ref Rect rect, int style, bool menu, int exStyle);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SystemParametersInfoW(uint action, uint param, ref Rect data, uint winIni);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [DllImport("user32.dll")]
    public static extern bool UpdateWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool PeekMessageW(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);

    public const uint PM_REMOVE = 0x0001;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr DispatchMessageW(ref MSG msg);

    public const uint WM_TIMER = 0x0113;

    [DllImport("user32.dll")]
    public static extern bool PostQuitMessage(int code);

    // UI 线程心跳用：WM_TIMER 走 GetMessage 正常派发，主线程被堵住时它就会迟到，
    // 迟到多少 = 主线程被堵多久。比任何「猜哪里慢」都可靠。
    [DllImport("user32.dll")]
    public static extern IntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool GetClientRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    /// <summary>返回 HRESULT。旧系统不认的属性返回 E_INVALIDARG，忽略即可。</summary>
    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>读回窗口属性。自检用它证明标题栏真的被改过，而不是「调了 API 应该生效」。</summary>
    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    public static extern bool IsZoomed(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT placement);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT placement);

    /// <summary>读写窗口样式。x64 下必须用 …LongPtrW，别用 GetWindowLongW（会截断）。</summary>
    [DllImport("user32.dll", SetLastError = true, EntryPoint = "GetWindowLongPtrW")]
    public static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "SetWindowLongPtrW")]
    public static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "GetClassLongPtrW")]
    public static extern IntPtr GetClassLongPtrW(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromRect(ref Rect rect, uint flags);

    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();

    /// <summary>
    /// 把鼠标捕获到宿主窗口。**拖滚动条这类「按下后移动」必须捕获** ——
    /// composition 下没有 Chromium 子窗口兜着，不捕获的话鼠标一出窗口就收不到
    /// MOVE / UP，拖动中途断掉、松手事件丢在窗口外（官方 SendMouseInput 文档点名了这条）。
    /// </summary>
    [DllImport("user32.dll")]
    public static extern IntPtr SetCapture(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetCapture();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll")]
    public static extern bool ScreenToClient(IntPtr hwnd, ref Point point);

    /// <summary>
    /// 光标位置（屏幕物理像素）。心跳兜底用它判断鼠标是不是已经离开客户区 ——
    /// TME_LEAVE 的追踪会被系统悄悄取消，不能只信 WM_MOUSELEAVE。
    /// </summary>
    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    public static extern bool ClientToScreen(IntPtr hwnd, ref Point point);

    [DllImport("user32.dll")]
    public static extern bool EnumChildWindows(IntPtr parent, EnumChildProc callback, IntPtr lParam);

    /// <summary>句柄是否仍指向一个存在的窗口。窗口可能在我们拿到句柄之后被销毁。</summary>
    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassNameW(IntPtr hwnd, System.Text.StringBuilder name, int max);

    [DllImport("user32.dll")]
    public static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    public static extern IntPtr SetCursor(IntPtr cursor);

    /// <summary>让系统在鼠标离开窗口时补一条 WM_MOUSELEAVE。**每次进入都要重挂**（只生效一次）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TrackMouseEventData
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [DllImport("user32.dll")]
    public static extern bool TrackMouseEvent(ref TrackMouseEventData data);

    [DllImport("user32.dll")]
    public static extern void mouse_event(uint flags, int dx, int dy, uint data, IntPtr extra);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetFocus();

    public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    public const uint MOUSEEVENTF_RIGHTUP = 0x0010;

    [DllImport("user32.dll")]
    public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);

    /// <summary>窗口类背景刷子。WebView 四周留出的那圈边框就靠它上色。</summary>
    public const int GCLP_HBRBACKGROUND = -10;

    [DllImport("user32.dll")]
    public static extern IntPtr SetClassLongPtrW(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    public static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);

    [DllImport("user32.dll")]
    public static extern bool InvalidateRect(IntPtr hwnd, ref Rect rect, bool erase);

    /// <summary>color 是 COLORREF（0x00BBGGRR），不是 RGB。</summary>
    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr obj);

    [DllImport("user32.dll")]
    public static extern int FillRect(IntPtr hdc, ref Rect rect, IntPtr brush);

    /// <summary>Win10 1607+。拿不到时返回 0，调用方按 96 兜底。</summary>
    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hwnd);

    /// <summary>
    /// 主显示器的 DPI（96 = 100%）。窗口还没建的时候要靠它算初始尺寸 ——
    /// 页面里的 px 是 CSS 像素，而 <see cref="CreateWindowExW"/> 收的是物理像素。
    /// </summary>
    [DllImport("user32.dll")]
    public static extern uint GetDpiForSystem();

    // RedrawWindow 标志
    public const uint RDW_INVALIDATE = 0x0001;
    public const uint RDW_ERASE = 0x0004;
    public const uint RDW_UPDATENOW = 0x0100;

    [DllImport("user32.dll")]
    public static extern bool RedrawWindow(IntPtr hwnd, IntPtr rect, IntPtr region, uint flags);

    /// <summary>0 = GDI 对象，1 = USER 对象。用来查句柄泄漏。</summary>
    [DllImport("user32.dll")]
    public static extern uint GetGuiResources(IntPtr process, uint flags);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr LoadCursorW(IntPtr instance, IntPtr cursorName);

    // ---------------- 启动期的致命提示 ----------------
    // WebView2 Runtime 缺失时窗口还没建、界面画不出来，Panz.exe 又是 WinExe 没有控制台。
    // MessageBox 是这条路上唯一能让用户看见的反馈，别的都是黑箱。
    public const int SW_SHOWNORMAL = 1;
    public const uint MB_YESNO = 0x00000004;
    public const uint MB_ICONERROR = 0x00000010;
    /// <summary>黄色三角感叹号。给「能跑但缺功能」这类提示用，比如 Runtime 版本偏低。</summary>
    public const uint MB_ICONWARNING = 0x00000030;
    public const uint MB_SETFOREGROUND = 0x00010000;
    public const int IDYES = 6;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int MessageBoxW(IntPtr hwnd, string text, string caption, uint type);

    /// <summary>打开 URL 或外部程序。<paramref name="operation"/> 传 <c>"open"</c>。</summary>
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr ShellExecuteW(
        IntPtr hwnd, string? operation, string file, string? parameters, string? directory, int showCmd);

    // ---------------- 内存 ----------------

    /// <summary>
    /// 把进程工作集里的页交还给系统。<c>(-1, -1)</c> = 全进程。
    ///
    /// 只在 GC 已经回收过之后调 —— 那时工作集里剩下的多是没人再读的空页，
    /// 换出去是纯赚；下次要用的部分按需缺页调回来，代价几十毫秒。
    /// **不能当日常定时任务做**：还在用的页被换出去，下一次操作全变成硬缺页。
    /// </summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimum, IntPtr maximum);
}
