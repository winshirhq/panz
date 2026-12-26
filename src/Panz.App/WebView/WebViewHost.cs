using System.Reflection;
using System.Runtime.InteropServices;
using DirectN;
using WebView2;
using WebView2.Utilities;

namespace Panz.App.WebView;

/// <summary>
/// WebView2 宿主。**整个工程里唯一允许 <c>using WebView2</c> 的文件**（ADR-001 的硬规矩）。
///
/// 理由：官方 <c>Microsoft.Web.WebView2</c> 包在 NativeAOT 下不可用，我们退到第三方的
/// <c>WebView2Aot</c>（MIT，单人维护）。这是本工程最大的单点风险，所以把它关在一层后面 ——
/// 将来要换绑定时，改动范围就是这个文件。
///
/// 对外不暴露任何 <c>IComObject&lt;T&gt;</c> / <c>RECT</c> / <c>ICoreWebView2*</c>，
/// 业务代码只看到 <c>Task</c> 和 <c>int</c>。
///
/// 线程要求：所有方法都必须在创建 controller 的那条 UI 线程上调用。
/// 在别的线程调会抛 <c>COMException 0x802A000C</c>（STA 亲和），所以调用方要么在 UI 线程，
/// 要么 await 回来 —— 前提是装了 <see cref="Platform.UiSynchronizationContext"/>。
/// </summary>
internal sealed class WebViewHost : IDisposable, Platform.IHostInput
{
    private IComObject<ICoreWebView2Environment>? _env;
    private IComObject<ICoreWebView2Controller>? _controller;
    private IComObject<ICoreWebView2CompositionController>? _composition;
    private IComObject<ICoreWebView2>? _webView;
    private CoreWebView2Events? _events;

    // composition 的渲染载体。visual 交给 controller 当 RootVisualTarget，
    // 页面就画在这上面 —— WebView 自己没有子窗口，这是 ctfmon 不再累积的原因。
    private Platform.DirectComposition? _dcomp;
    private IntPtr _rootVisual;

    /// <summary>宿主窗口。截子窗口、报父窗口位置都要它，InitializeAsync 里存一次。</summary>
    private IntPtr _parentWindow;

    // 订阅句柄要留着，Dispose 时才能精确退订（WebView2Aot 的委托签名带 EventArgs）
    private EventHandler<ICoreWebView2NavigationCompletedEventArgs>? _navHandler;
    private EventHandler<ICoreWebView2WebMessageReceivedEventArgs>? _msgHandler;

    // 光标变化是 WebView2 主动推的（CursorChanged），不是查询。宿主必须在这条回调里
    // SetCursor —— visual hosting 下 Chromium 没有窗口，没人替它设；只靠 WM_SETCURSOR
    // 的话「光标自己变」的情况（中键自动滚动、拖动中变成移动光标）要等下一次鼠标移动才生效。
    private CoreWebView2CompositionControllerEvents? _ccEvents;

    private bool _disposed;

    /// <summary>导航结束（成功 / 失败）。在 UI 线程上触发。</summary>
    public event EventHandler<bool>? NavigationCompleted;

    /// <summary>
    /// 收到前端 <c>window.chrome.webview.postMessage(json)</c> 发来的消息。在 UI 线程上触发。
    /// 业务层拿到的是 JSON 字符串，自己去解析、按 action 路由。
    /// </summary>
    public event EventHandler<string>? WebMessageReceived;

    /// <summary>
    /// 把 <c>WebView2Loader.dll</c>（已作为 EmbeddedResource 嵌进 exe）解出来并绑定。
    /// 必须在任何 WebView2 调用之前执行，且与版本查询一样是静态的。
    /// </summary>
    public static void InitializeLoader() => WebView2Utilities.Initialize(Assembly.GetEntryAssembly());

    /// <summary>已安装的 WebView2 运行时版本；没装返回 null。</summary>
    public static string? GetRuntimeVersion()
        => WebView2Utilities.GetAvailableCoreWebView2BrowserVersionString();

    /// <summary>
    /// 本程序要求的最低 WebView2 Runtime 版本。
    ///
    /// <para><b>怎么来的（2026-12-01 查官方 release notes 定的，不是估的）：</b>
    /// 最紧的一条依赖是 <c>ICoreWebView2CompositionController4.GetNonClientRegionAtPoint</c> ——
    /// 标题栏 <c>-webkit-app-region: drag</c> 的命中测试靠它，缺了窗口就拖不动。
    /// 该接口引入于 SDK 1.0.2420.47，对应 release notes 原文：
    /// 「Release SDK 1.0.2420.47, for Runtime 123 …… requires WebView2 Runtime version
    /// 123.0.2420.47 or higher」。</para>
    ///
    /// <para>编号映射：SDK 是 <c>1.0.&lt;build&gt;.&lt;patch&gt;</c>，Runtime 是
    /// <c>&lt;Edge大版本&gt;.0.&lt;build&gt;.&lt;patch&gt;</c>，后两段相同（另两例印证：
    /// 1.0.3800.47 ↔ Runtime 145.0.3800.47、1.0.3967.48 ↔ Runtime 148）。
    /// 所以比的是 Edge 大版本 + build + patch，中间那个 0 不参与。</para>
    ///
    /// <para>其余接口门槛都低于它：<c>ICoreWebView2CompositionController</c>、
    /// <c>ICoreWebView2Controller2</c>、<c>ICoreWebView2Controller3</c> 全是 SDK 1.0.774.44
    /// （Runtime 92 那一代）。</para>
    /// </summary>
    public const string MinimumRuntime = "123.0.2420.47";

    /// <summary>Runtime 版本校验的结果。</summary>
    public enum RuntimeCheck
    {
        /// <summary>版本够用。</summary>
        Supported,

        /// <summary>版本低于 <see cref="MinimumRuntime"/>，拒绝启动。</summary>
        TooOld,

        /// <summary>
        /// 版本号解析不了（要么实际版本格式变了，要么门槛字符串自己写坏了）。
        /// **按通过处理**，但调用方要留一条日志 —— 拦住一个其实能用的用户，
        /// 代价是「完全打不开」；放过去最坏是拖不动窗口。两边不对称，宁放不拦。
        /// </summary>
        Unparsed,
    }

    /// <summary>
    /// 读到的 Runtime 版本够不够用。判据见 <see cref="MinimumRuntime"/>。
    /// </summary>
    public static RuntimeCheck CheckRuntime(string? version)
    {
        if (!TryParseRuntime(version, out var actual))
            return RuntimeCheck.Unparsed;

        // 门槛本身写坏了也走 Unparsed：不能因为常量打错字就把所有用户挡在门外，
        // 但也必须留痕，否则「门槛失效」这件事永远不会被发现。
        if (!TryParseRuntime(MinimumRuntime, out var minimum))
            return RuntimeCheck.Unparsed;

        if (actual.Major != minimum.Major) return actual.Major > minimum.Major ? RuntimeCheck.Supported : RuntimeCheck.TooOld;
        if (actual.Build != minimum.Build) return actual.Build > minimum.Build ? RuntimeCheck.Supported : RuntimeCheck.TooOld;
        return actual.Patch >= minimum.Patch ? RuntimeCheck.Supported : RuntimeCheck.TooOld;
    }

    /// <summary>
    /// 拆 Runtime 版本号。<c>158.0.4370.45</c> → (158, 4370, 45)：第二段恒为 0，
    /// 真正的 build 在第三段。少于 4 段或任何一段不是数字 → 解析失败。
    /// </summary>
    private static bool TryParseRuntime(string? version, out (int Major, int Build, int Patch) result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(version)) return false;

        var parts = version.Split('.');
        if (parts.Length < 4) return false;
        if (!int.TryParse(parts[0], out var major)) return false;
        if (!int.TryParse(parts[2], out var build)) return false;
        if (!int.TryParse(parts[3], out var patch)) return false;

        result = (major, build, patch);
        return true;
    }


    /// <summary>
    /// 预热 WebView2 环境。**这一步不需要窗口句柄**（真正要句柄的是后面的
    /// <c>CreateControllerAsync</c>），所以可以先发出去，让它跟建窗口、Show 并行跑。
    /// 实测环境创建占整个启动的 45%–50%，重叠掉那段能省 30–40 ms。
    /// </summary>
    public static void Prewarm() => _prewarm ??= CreateEnvironmentAsync();

    private static Task<IComObject<ICoreWebView2Environment>>? _prewarm;

    /// <summary>
    /// WebView2 的用户数据目录。**必须自己指定，不能用默认值**。
    ///
    /// 默认行为是 <c>&lt;exe&gt;.WebView2</c>（就在 exe 旁边）—— 装到 <c>Program Files</c> 下
    /// 没有写权限，环境创建直接失败，程序连窗口都出不来。放在 LocalAppData 才是标准做法。
    /// </summary>
    private static string UserDataFolder()
    {
        // 跟着数据目录走：两个实例（正式 / 测试）共用一个 WebView2 用户数据目录会抢锁，
        // 表现是第二个窗口起不来或者缓存互窜。
        var path = Panz.Core.AppPaths.WebView2;
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task<IComObject<ICoreWebView2Environment>> CreateEnvironmentAsync()
    {
        // 2026-11-23 排查 ctfmon 崩溃时试过在这里传
        //   AdditionalBrowserArguments = "--disable-features=TSFImeSupport"
        // 想让 Chromium 走 IMM32、不接 TSF。12 轮崩 4 次，与基线（3/12）无差别 ——
        // 要么这个 feature 名不对，要么 Chromium 忽略。已回滚，别重复试。
        // （那 12 轮是事件日志判的，不可信；11-29 用 ctfmon 的 PID 重测同类开关
        //  --disable-renderer-accessibility，增量一模一样。结论方向没变。）
        return await WebView2.Functions.CreateCoreWebView2EnvironmentWithOptionsAsync(
                   null, UserDataFolder(), null)
               ?? throw new InvalidOperationException("CreateCoreWebView2EnvironmentWithOptionsAsync returned null");
    }

    /// <summary>
    /// 建好 controller 并把它显示出来。
    /// </summary>
    /// <param name="background">
    /// 首帧之前那块底的颜色，用窗口底色（<c>AppWindow.DarkBaseColor</c> / <c>LightBaseColor</c>）。
    /// **必须按当前主题传**：这里曾经硬编码深色 #15171C，浅色模式下启动就是先黑一块再变白，
    /// 也就是用户看到的「启动闪一下」。给个透明值也不行 —— 传统 controller 不支持 alpha。
    /// </param>
    public async Task InitializeAsync(IntPtr parentWindow, int width, int height, uint background)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _parentWindow = parentWindow;

        _env = _prewarm is null ? await CreateEnvironmentAsync() : await _prewarm;
        _prewarm = null;

        // ---- composition（visual hosting）----
        //
        // 2026-12-01 换的：窗口型 controller 下，Chromium 那个真实尺寸的子窗口每会话被激活时
        // 让 ctfmon 私有堆多 4~7 MB 且不释放，三四个会话就 fail-fast；换成 composition 之后
        // 只剩一个 0x0 的输入窗口，连续 8 轮零累积。
        // AOT 可行性见 spike/S5-AotComposition。
        //
        // 代价都已补偿：鼠标要自己转发（HostMouse）、光标要自己设（CurrentCursor）、
        // 页面里的 app-region:drag 不再由 Chromium 命中测试（改由 NonClientRegion 问它）。
        _dcomp = Platform.DirectComposition.Create(parentWindow);
        _rootVisual = _dcomp.CreateRootVisual();

        _composition = await _env.CreateCoreWebView2CompositionControllerAsync(new HWND(parentWindow))
            ?? throw new InvalidOperationException("CreateCoreWebView2CompositionControllerAsync returned null");

        _controller = _composition.As<ICoreWebView2Controller>()
            ?? throw new InvalidOperationException("composition controller 不是 ICoreWebView2Controller");
        // 创建出来默认就是可见的（WebView2 这个属性默认 true），而它这一刻还是白底。
        // 先关掉，等 Bounds 和背景色都设好了再打开 —— 否则窗口已经显示时，白的那一帧就出去了。
        // 关到打开之间是同步代码，没有消息泵，中间不会有别的帧插进来。
        _controller.IsVisible = false;

        // ★ composition 下 WebView2 不会自己跟上窗口 DPI。
        //
        // 官方控件（WinForms / WPF 那层）会在窗口 DPI 变化时维护 RasterizationScale，
        // 裸接 ICoreWebView2Controller 没有这层。窗口型 controller 时 Chromium 有真实子窗口，
        // 系统按 DPI 把它摆好，缩放比跟着对；换成 visual hosting 之后它只剩一个 0x0 的输入窗口，
        // 检测不到 DPI，**RasterizationScale 停在 1.0**。
        //
        // 2026-12-01 实测读回值：rasterScale=1.000 dpi=120 —— 也就是说 Chromium 按 1 CSS px
        // = 1 物理 px 去排版和算坐标，而实际是 1.25。页面视口、文本度量、**光标插入点坐标**
        // 全部按错的比例算 —— IME 候选框锚点错位就是这条链上的一个表现。
        //
        // 必须在设 Bounds 之前定下来：Bounds 给的是物理像素，Chromium 拿它除以
        // rasterScale 才是 CSS 视口。顺序反了会先按错误比例布局一次再重排。
        SetRasterizationScale(parentWindow);

        // 见 Resize 里那段注释：right/bottom 传客户区尺寸。
        _controller.Bounds = new RECT(ClientBorder, ClientBorder, width, height);

        // 把 visual 交给 WebView。少了这一步 controller 起来但什么都不画。
        // 从原始指针包一层 DirectN 的 IUnknown —— AOT 下不能用 Marshal.GetObjectForIUnknown。
        // FromPointer 的返回标了可空（它接受 0 指针）。_rootVisual 由 CreateRootVisual 产出、
        // 失败会抛，正常情况下不会是 0；真拿到 null 就在这里报清楚，别让它变成一个 NRE。
        var rootVisual = DirectN.Extensions.Com.ComObject.FromPointer<IUnknown>(_rootVisual);
        if (rootVisual is null)
            throw new InvalidOperationException($"根 visual 指针为空（0x{_rootVisual:X}）");
        _composition.Object.RootVisualTarget = rootVisual.Object;
        _dcomp.Commit();

        // WebView2 的默认背景是**纯白**。
        //
        // 窗口是「按还原尺寸建好、Show 的时候直接 SW_MAXIMIZE」，controller 盖住客户区
        // 到页面首帧之间还有一两百毫秒 —— 那一段露出来的就是这块色。窗口小的时候看不出来，
        // 最大化启动（开了「记住窗口状态」且上次是最大化）就是整屏闪一下，很刺眼。
        //
        // 用窗口底色（跟 WM_ERASEBKGND 画的、dashboard.html 的 --bg-base 是同一个族），
        // **按主题传进来**。曾经写死深色 #15171C，浅色模式下就是从深色跳到浅色。
        //
        // **必须排在 IsVisible 之前**：先显示再改颜色，那一帧照样是错的。
        if (_controller.As<ICoreWebView2Controller2>() is { } controller2)
        {
            controller2.Object.DefaultBackgroundColor = new COREWEBVIEW2_COLOR
            {
                A = 255,
                R = (byte)(background & 0xFF),
                G = (byte)((background >> 8) & 0xFF),
                B = (byte)((background >> 16) & 0xFF),
            };
        }
        else
        {
            // 拿不到 Controller2 就没法设背景色，启动那一下会白闪 —— 记一笔，别让它无声退化
            Core.Diagnostics.ErrorLog.Note("webview", "ICoreWebView2Controller2 unavailable, 启动可能白闪");
        }

        _controller.IsVisible = true;

        // 光标订阅。**必须在这里（controller 起来之后、页面加载之前）就挂上** ——
        // 这是宿主设光标的唯一正确时机，见字段注释。
        _ccEvents = new CoreWebView2CompositionControllerEvents(_composition);
        _ccEvents.CursorChanged += (_, _) => ApplyPageCursor();

        _webView = _controller.CoreWebView2
            ?? throw new InvalidOperationException("controller.CoreWebView2 is null");

        // 仅调试构建开 DevTools，发布关（Settings 改动走这里统一管）
        var settings = _webView.Settings;
        if (settings is not null)
        {
#if DEBUG
            settings.AreDevToolsEnabled = true;
#else
            settings.AreDevToolsEnabled = false;
#endif
            settings.AreDefaultContextMenusEnabled = false;

            // 浏览器加速键全关。Ctrl+R / F5 会重载页面 —— 当前快照、展开的行、
            // 滚动位置、还没保存的编辑全没了，而且重载后要重新拉一遍首屏数据。
            // 桌面应用不该带这套快捷键。
            // 代价：F12 也一起失效。调试构建要看 DevTools 用 CoreWebView2.OpenDevToolsWindow()
            // （或临时把上面那行改成 true）；发布构建压根不给开。
            settings.AreBrowserAcceleratorKeysEnabled = false;

            // 自绘标题栏的关键一条。开了之后，页面里标了 app-region: drag 的元素
            // 会被 Chromium 当成非客户区，命中测试直接返回 HTCAPTION ——
            // 拖动、双击最大化/还原、右键系统菜单三样全是系统原生行为。
            //
            // 试过在父窗口 WM_NCHITTEST 里自己算坐标，不行：WebView2 是子窗口，
            // 鼠标落在它上面时命中测试走的是子窗口，父窗口的窗口过程根本收不到。
            //
            // 2026-11-23 排查 ctfmon.exe 崩溃（CoreUIComponents.dll / c0000602）时
            // 把它临时关过一版验证，结果照样崩 —— 不是它。已经改回来了。
            //
            // 2026-11-29 用 ctfmon 的 PID 判据复测，确认这条不是触发条件：
            // 关掉之后照样每轮 +6 MB、照样崩。真正相关的是「点击落在 WebView 上」。
            settings.IsNonClientRegionSupportEnabled = true;
            // 读回一次，只在失败时记：这个属性退化成空操作的话，页面 app-region 会被静默
            // 忽略，表现就是「标题栏拖不动」，从别处一点线索都看不出来。
            if (!settings.IsNonClientRegionSupportEnabled)
                Core.Diagnostics.ErrorLog.Note("webview", "IsNonClientRegionSupportEnabled 设置无效，标题栏将无法拖动");
        }

        _events = new CoreWebView2Events(_webView);
        _navHandler = (_, e) => OnNavigationCompleted(e.IsSuccess, e.WebErrorStatus);
        _events.NavigationCompleted += _navHandler;
        _msgHandler = (_, e) => OnWebMessageReceived(e);
        _events.WebMessageReceived += _msgHandler;

        // 这里不调 MoveFocus。InitializeAsync 跑在 AppWindow.Show() 之前，窗口还隐藏着，
        // MoveFocus 是空操作（2026-11-29 实测）——11-24 那批「删掉这句、复现数据一分不变」
        // 的对照不是「它没用」，而是「它从来没执行过」。
        //
        // 焦点改由 AppWindow.OnActivated 在**每次** WM_ACTIVATE 之后 Post 调 FocusContent。
        // 2026-11-30 曾把这一步当成 ctfmon 的修法，后来证明只是把记账推迟；
        // 2026-12-01 换 composition 之后那笔账整个消失，现在它只负责「页面拿到文档焦点」。

        // 承载窗口从这里开始盖住整个客户区（IsVisible 上面已置 true），宿主不必再在
        // WM_ERASEBKGND 里铺整窗底色 —— 那一块 320 万像素，而交互中每秒会被擦 100+ 次。
        // 见 AppWindow.FrameStrips 的注释。
        Platform.AppWindow.MarkWebViewCovered();

        // 三个只在这条路上才会问的值，一次打全：visual hosting 下 WebView 没有子窗口，
        // 它的坐标系、缩放比全靠这几个属性，IME 候选框落点也依赖它们。
        // 真出「候选框跑到左上角」时先看这行 —— rasterScale 不等于窗口 DPI 就是它。
        try
        {
            var raster = _controller.As<ICoreWebView2Controller3>()?.Object.RasterizationScale;
            var bounds = _controller.Bounds;
            Core.Diagnostics.ErrorLog.Note("webview",
                $"composition ready bounds={bounds.left},{bounds.top},{bounds.right},{bounds.bottom} "
                + $"rasterScale={raster?.ToString("F3") ?? "n/a"} dpi={Platform.Win32Native.GetDpiForWindow(parentWindow)}");
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("webview-diag", ex);
        }

        // 撑大 Chromium 的输入窗口（见 AttachInputWindow 上面那段）。**必须放在最后** ——
        // 排在设 Bounds 之后调，那一次会被后续的 IsVisible / CoreWebView2 / Settings 盖掉，
        // 起不到作用。
        //
        // 只需要这一次。之后 URL 导航会把窗口重新缩回 0×0（实测），但**候选框不再错位** ——
        // 起作用的是「初始化时它曾经有过真实尺寸」，Chromium 据此把根窗口的坐标空间算对，
        // 后面缩回去不影响已经建立的状态。所以别在导航回调里补，那是纯冗余。
        AttachInputWindow(parentWindow, width, height);
    }

    /// <summary>
    /// 把文档焦点交给 WebView 内容。**必须等窗口可见、并且已经是前台窗口之后再调**，
    /// 而且**每次窗口被激活都要调**，不是只调第一次。
    ///
    /// 窗口隐藏时 <c>MoveFocus</c> 是空操作 —— 2026-11-29 实测，探针在「窗口已显示」时调它，
    /// 页面立刻拿到焦点（后续失去焦点会正常发 blur）。所以它挂在 WM_ACTIVATE 上、并 Post 到
    /// 消息循环等激活流程走完再调（同步调 Chromium 不认）。
    ///
    /// 它解决的是「页面加载完没有文档焦点」：不调的话用户第一次点窗口，Chromium 走的是异常
    /// 聚焦路径（同一毫秒两次 focus、一次 blur 都没有）。
    ///
    /// **ctfmon 那条账已经不用它管了。** 2026-11-30 曾把「每次激活都 MoveFocus」当成 ctfmon 的
    /// 修法，后来证明只是把记账推迟到「点过页面后的第一次切回」（每会话仍 +4）。
    /// 2026-12-01 换成 composition（visual hosting）之后 Chromium 不再有可见子窗口，
    /// 那笔账整个消失（4 轮点击+失焦聚焦实测 5.08 → 5.11，连续开关不累积）。
    /// </summary>
    public void FocusContent()
    {
        if (_controller is null) return;
        try
        {
            _controller.MoveFocus(
                COREWEBVIEW2_MOVE_FOCUS_REASON.COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC);
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("webview-focus", ex);
        }
    }

    // ------------------------------------------------------------------
    // composition 的三件事：鼠标转发、光标、非客户区命中测试。
    // 窗口型 controller 下这三样都是 Chromium 的子窗口自己干的，换成 visual hosting 后
    // 落到宿主身上（2026-12-01）。
    // ------------------------------------------------------------------

    /// <summary>
    /// 把宿主收到的鼠标事件转给 WebView。**不转发就一个点击都收不到。**
    /// 坐标按客户区物理像素给（和 <c>Bounds</c> 同一坐标系）。
    /// </summary>
    public void HostMouse(
        Platform.HostMouseKind kind, int x, int y, Platform.HostMouseModifiers modifiers, int wheelDelta)
    {
        var cc = _composition;
        if (cc is null || _disposed) return;

        if (kind == Platform.HostMouseKind.Leave)
        {
            LeaveWebView(cc);
            return;
        }

        var evt = kind switch
        {
            Platform.HostMouseKind.Move =>
                COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_MOVE,
            Platform.HostMouseKind.LeftDown =>
                COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_LEFT_BUTTON_DOWN,
            Platform.HostMouseKind.LeftUp =>
                COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_LEFT_BUTTON_UP,
            Platform.HostMouseKind.RightDown =>
                COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_RIGHT_BUTTON_DOWN,
            Platform.HostMouseKind.RightUp =>
                COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_RIGHT_BUTTON_UP,
            Platform.HostMouseKind.MiddleDown =>
                COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_MIDDLE_BUTTON_DOWN,
            Platform.HostMouseKind.MiddleUp =>
                COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_MIDDLE_BUTTON_UP,
            Platform.HostMouseKind.Wheel =>
                COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_WHEEL,
            _ => COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_LEAVE,
        };

        try
        {
            cc.Object.SendMouseInput(evt, ToVirtualKeys(modifiers), unchecked((uint)wheelDelta),
                new POINT(x, y));
        }
        catch (Exception ex)
        {
            // 高频路径，别每次报 —— 只记第一次，避免日志被冲爆。
            if (Interlocked.Exchange(ref _mouseErrorLogged, 1) == 0)
                Core.Diagnostics.ErrorLog.Report("webview-mouse", ex);
        }
    }

    /// <summary>
    /// 转发触摸 / 笔。坐标是客户区物理像素。
    ///
    /// **必须走这条，不能用鼠标那条糊**：触摸只有进 Chromium 的指针通道，滚动、惯性、
    /// 双指缩放才是它自己的行为。用 <c>SendMouseInput</c> 冒充的话，手指滑动只会被当成
    /// 「按住左键拖动」，页面根本不会滚。
    ///
    /// <c>ICoreWebView2PointerInfo</c> 只能靠 <c>Environment.CreateCoreWebView2PointerInfo()</c>
    /// 造一个空壳，字段自己填（库里那个 `...FromPointerId` 扩展要实验接口，正式运行时没有）。
    /// 数据源是 <c>GetPointerInfo</c> 的 <c>POINTER_INFO</c>，**原样搬**，不做二次推导 ——
    /// flags 里那些位（INRANGE / INCONTACT / DOWN / UP / PRIMARY）Chromium 全要用。
    /// </summary>
    public void HostPointer(Platform.HostPointerKind kind, uint pointerId, int x, int y)
    {
        var cc = _composition;
        var env = _env;
        if (cc is null || env is null || _disposed) return;

        try
        {
            var info = env.CreateCoreWebView2PointerInfo();
            if (info is null) return;
            var pi = info.Object;

            var ok = Platform.Win32Native.GetPointerInfo(pointerId, out var raw);
            if (PointerTrace)
                Core.Diagnostics.ErrorLog.Note("pointer",
                    $"{kind} id={pointerId} ok={ok} type={raw.pointerType} flags=0x{raw.pointerFlags:X} "
                    + $"screen={raw.ptPixelLocation.x},{raw.ptPixelLocation.y} -> client={x},{y}");

            pi.PointerId = pointerId;
            // pointerType 拿不到时按触摸算：这条路径只会被触摸 / 笔走到（PT_MOUSE 在 AppWindow 就放掉了）
            pi.PointerKind = ok && raw.pointerType != 0
                ? unchecked((uint)raw.pointerType)
                : (uint)Platform.Win32Native.PT_TOUCH;
            pi.FrameId = raw.frameId;
            pi.PointerFlags = ok && raw.pointerFlags != 0
                ? unchecked((uint)raw.pointerFlags)
                : unchecked((uint)FallbackFlags(kind));

            // ★ 所有位置字段都是**相对 WebView 的物理坐标**（官方原文：any of the point or
            // rect locations are expected to be in WebView physical coordinates）。
            // **`*Raw` 不是「屏幕坐标」**，只是「未对齐的原始采样」—— 之前把 Raw 填成屏幕值，
            // 触摸点击就整体偏了「窗口在屏幕上的位置」，而滑动只算增量所以看着是好的。
            var client = new POINT(x, y);
            pi.PixelLocation = client;
            pi.PixelLocationRaw = client;

            // himetric 同理要平移到 WebView 原点：先拿设备的 himetric / 屏幕像素两个矩形，
            // 把客户区原点（屏幕像素）换成 himetric，再整体减掉。
            var himetric = new POINT(raw.ptHimetricLocation.x, raw.ptHimetricLocation.y);
            var himetricRaw = new POINT(raw.ptHimetricLocationRaw.x, raw.ptHimetricLocationRaw.y);
            if (ok && Platform.Win32Native.GetPointerDeviceRects(
                    raw.sourceDevice, out var devRect, out var dispRect))
            {
                pi.PointerDeviceRect = new RECT(devRect.left, devRect.top, devRect.right, devRect.bottom);
                pi.DisplayRect = new RECT(dispRect.left, dispRect.top, dispRect.right, dispRect.bottom);

                var origin = new Platform.Win32Native.Point { x = 0, y = 0 };
                if (Platform.Win32Native.ClientToScreen(_parentWindow, ref origin))
                {
                    var ox = PixelToHimetric(origin.x,
                        devRect.left, dispRect.left, devRect.right - devRect.left, dispRect.right - dispRect.left);
                    var oy = PixelToHimetric(origin.y,
                        devRect.top, dispRect.top, devRect.bottom - devRect.top, dispRect.bottom - dispRect.top);
                    himetric = new POINT(himetric.x - ox, himetric.y - oy);
                    himetricRaw = new POINT(himetricRaw.x - ox, himetricRaw.y - oy);
                }
            }

            pi.HimetricLocation = himetric;
            pi.HimetricLocationRaw = himetricRaw;
            pi.Time = raw.dwTime;
            // 历史采样点这套结构没有对应字段，报 0 比报一个假的计数安全
            pi.HistoryCount = 0;
            pi.InputData = raw.InputData;
            pi.KeyStates = raw.dwKeyStates;

            var evt = kind switch
            {
                Platform.HostPointerKind.Down =>
                    COREWEBVIEW2_POINTER_EVENT_KIND.COREWEBVIEW2_POINTER_EVENT_KIND_DOWN,
                Platform.HostPointerKind.Up =>
                    COREWEBVIEW2_POINTER_EVENT_KIND.COREWEBVIEW2_POINTER_EVENT_KIND_UP,
                Platform.HostPointerKind.Enter =>
                    COREWEBVIEW2_POINTER_EVENT_KIND.COREWEBVIEW2_POINTER_EVENT_KIND_ENTER,
                Platform.HostPointerKind.Leave =>
                    COREWEBVIEW2_POINTER_EVENT_KIND.COREWEBVIEW2_POINTER_EVENT_KIND_LEAVE,
                _ => COREWEBVIEW2_POINTER_EVENT_KIND.COREWEBVIEW2_POINTER_EVENT_KIND_UPDATE,
            };

            cc.Object.SendPointerInput(evt, pi);
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _pointerErrorLogged, 1) == 0)
                Core.Diagnostics.ErrorLog.Report("webview-pointer", ex);
        }
    }

    private int _pointerErrorLogged;

    /// <summary><c>PANZ_MOUSE_TRACE=1</c> 时把每次指针事件写进运行日志。</summary>
    private static readonly bool PointerTrace =
        Environment.GetEnvironmentVariable("PANZ_MOUSE_TRACE") == "1";

    /// <summary><c>GetPointerInfo</c> 拿不到时（触点刚抬起、id 已失效）的兜底 flags。</summary>
    private static int FallbackFlags(Platform.HostPointerKind kind) => kind switch
    {
        Platform.HostPointerKind.Down => 0x2 | 0x4 | 0x10000,   // INRANGE | INCONTACT | DOWN
        Platform.HostPointerKind.Update => 0x2 | 0x4 | 0x20000, // INRANGE | INCONTACT | UPDATE
        Platform.HostPointerKind.Up => 0x4 | 0x40000,            // INCONTACT | UP
        Platform.HostPointerKind.Enter => 0x2,                   // INRANGE
        _ => 0,
    };

    /// <summary>
    /// 屏幕像素 → himetric（0.01 mm）。按 Windows 的定义，两个矩形把同一块物理区域的
    /// 两种度量都给出了：<c>himetric = devOrigin + (pixel − dispOrigin) × devSpan / dispSpan</c>。
    /// 分母为零时给 0 —— 宁可 himetric 不准，也不要除零把进程打崩。
    /// </summary>
    private static int PixelToHimetric(int pixel, int devOrigin, int dispOrigin, int devSpan, int dispSpan)
    {
        if (devSpan <= 0 || dispSpan <= 0) return 0;
        return devOrigin + (int)((long)(pixel - dispOrigin) * devSpan / dispSpan);
    }

    /// <summary>
    /// 宿主侧的键状态 → WebView2 的 <c>virtualKeys</c>。
    /// **这两套位值不一样**（MK_LBUTTON 是 0x1 但 MK_MBUTTON 是 0x10，而 WebView2 那边
    /// 中间键是 0x4、Shift 是 0x20），所以必须逐位映射，不能强转过去。
    ///
    /// 这个参数的用处只有一个：告诉 Chromium「事件发生时哪些键还按着」。鼠标移动时
    /// 不带它，Chromium 眼里就是「一个松着手的移动」—— 拖动（滚动条拇指、文本拖选、
    /// 页面内拖拽排序）全部停在按下那一刻（2026-12-03 的「滚动条拖不动」）。
    /// </summary>
    private static COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS ToVirtualKeys(Platform.HostMouseModifiers m)
    {
        var vk = COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS.COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_NONE;
        if ((m & Platform.HostMouseModifiers.Left) != 0)
            vk |= COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS.COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_LEFT_BUTTON;
        if ((m & Platform.HostMouseModifiers.Right) != 0)
            vk |= COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS.COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_RIGHT_BUTTON;
        if ((m & Platform.HostMouseModifiers.Middle) != 0)
            vk |= COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS.COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_MIDDLE_BUTTON;
        if ((m & Platform.HostMouseModifiers.Shift) != 0)
            vk |= COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS.COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_SHIFT;
        if ((m & Platform.HostMouseModifiers.Control) != 0)
            vk |= COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS.COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_CONTROL;
        return vk;
    }

    private int _mouseErrorLogged;

    /// <summary><c>PANZ_MOUSE_TRACE=1</c> 时把每次「离开」写进运行日志（查 hover 残留用）。</summary>
    private static readonly bool MouseTrace =
        Environment.GetEnvironmentVariable("PANZ_MOUSE_TRACE") == "1";

    /// <summary>
    /// 告诉 WebView 鼠标已经离开。
    ///
    /// **只发一个 LEAVE 事件不够**（2026-12-01 实测：宿主确实转发了，hover 和 tooltip 照样粘着）。
    /// visual hosting 下 Chromium 看不见真实光标，一个协议层 LEAVE 不会让它重算命中测试，
    /// 它内部的 hover 还停在最后一次 MOVE 的坐标上。所以先把指针挪到视口外发一次 MOVE
    /// —— 视口外的坐标一定会被它算成 mouseleave —— 再补一次 LEAVE 当兜底。
    /// </summary>
    private void LeaveWebView(IComObject<ICoreWebView2CompositionController> cc)
    {
        var w = 0;
        var h = 0;
        try
        {
            var bounds = _controller?.Bounds;
            if (bounds is not null)
            {
                w = bounds.Value.right;
                h = bounds.Value.bottom;
            }
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("webview-mouse", ex);
        }

        // 视口右下角再往外一点。负坐标大概也行，但右下更保险：Chromium 对「超出 content size」
        // 的坐标照样算离开，不用去猜它怎么处理负数。
        var outside = new POINT(w + 8, h + 8);
        try
        {
            cc.Object.SendMouseInput(
                COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_MOVE,
                COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS.COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_NONE,
                0, outside);
            cc.Object.SendMouseInput(
                COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_LEAVE,
                COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS.COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_NONE,
                0, outside);

            if (MouseTrace)
                Core.Diagnostics.ErrorLog.Note("mouse", $"leave out={outside.x},{outside.y}");
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _mouseErrorLogged, 1) == 0)
                Core.Diagnostics.ErrorLog.Report("webview-mouse", ex);
        }
    }

    /// <summary>
    /// 页面当前要的光标，返回可直接 <c>SetCursor</c> 的句柄。
    ///
    /// 两条路，**必须都用**：
    /// ① <c>SystemCursorId</c> —— 整数 ID，配 <c>LoadCursorW(nullptr, IDC_*)</c>，拿到的
    ///    是系统共享句柄，跨进程一定有效。绝大多数情况（箭头 / 手型 / I 形 / 竖向缩放）走这条。
    /// ② <c>Cursor</c>（HCURSOR）—— **Chromium 自绘的光标在这里没有系统 ID**，`SystemCursorId`
    ///    给的是 0。中键自动滚动的「四向箭头」就是这种（`kMiddlePanning` 系列，Chromium 从
    ///    自己的资源加载，不是 IDC_SIZEALL）。只走 ① 的话它永远设不上，光标一直是箭头
    ///    （2026-12-03 实测：自动滚动已经生效，就是图标不变）。
    ///
    /// ② 的句柄是另一个进程 LoadCursor 出来的。系统预定义光标是 User32 的共享对象，句柄跨进程
    /// 通用；Chromium 自绘的那几种是不是也通用没有官方保证 —— 但这是官方示例的做法
    /// （`cursor = sender->get_Cursor()` 之后直接 `SetCursor(cursor)`），先按它来。
    /// </summary>
    public IntPtr CurrentCursor()
    {
        var cc = _composition;
        if (cc is null || _disposed) return IntPtr.Zero;
        try
        {
            var id = cc.Object.SystemCursorId;
            if (id != 0)
                return Platform.Win32Native.LoadCursorW(IntPtr.Zero, (IntPtr)id);

            var handle = cc.Object.Cursor;
            var raw = handle.Value;
            if (raw != IntPtr.Zero && CursorTrace)
                Core.Diagnostics.ErrorLog.Note("cursor", $"custom hcursor=0x{raw.ToInt64():X}");
            return raw;
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _mouseErrorLogged, 1) == 0)
                Core.Diagnostics.ErrorLog.Report("webview-cursor", ex);
            return IntPtr.Zero;
        }
    }

    /// <summary><c>PANZ_MOUSE_TRACE=1</c>：记下每次「自定义光标」的句柄，查自动滚动图标用。</summary>
    private static readonly bool CursorTrace =
        Environment.GetEnvironmentVariable("PANZ_MOUSE_TRACE") == "1";

    /// <summary>
    /// 把页面当前要的光标设到屏幕上。由 <c>CursorChanged</c> 回调驱动。
    ///
    /// 为什么不能只靠 <c>WM_SETCURSOR</c>：那条消息只在鼠标移动、点击、窗口尺寸变化时来。
    /// 中键自动滚动、拖动过程中变成移动光标这类「光标由页面自己改、鼠标没动」的情况，
    /// 就一直是上一次的形状（2026-12-03 报的「按住中键图标不变」）。
    /// </summary>
    private void ApplyPageCursor()
    {
        if (_disposed) return;
        try
        {
            var cursor = CurrentCursor();
            // 只想知道「事件到底来没来、给的句柄是什么」时开这个（自动滚动光标排查用）。
            if (CursorTrace)
                Core.Diagnostics.ErrorLog.Note("cursor", $"changed -> 0x{cursor.ToInt64():X}");
            if (cursor != IntPtr.Zero)
                Platform.Win32Native.SetCursor(cursor);
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _mouseErrorLogged, 1) == 0)
                Core.Diagnostics.ErrorLog.Report("webview-cursor", ex);
        }
    }

    /// <summary>
    /// 该点属于 WebView 的哪个非客户区（0 = 都不算，1 = 客户区，2 = 标题栏）。
    /// 页面里 <c>app-region:drag</c> 标出来的区域由它回答 ——
    /// 窗口型模式下这是 Chromium 子窗口替宿主做的命中测试，visual hosting 下得宿主自己问。
    ///
    /// <paramref name="x"/>/<paramref name="y"/> 是**相对 WebView 内容原点**的物理像素，
    /// 调用方要先把屏幕坐标转成客户区坐标、再减 <see cref="ClientBorder"/>。
    /// 猜错坐标系的表现和「app-region 没生效」一模一样：恒返回客户区，标题栏拖不动。
    /// </summary>
    public int NonClientRegion(int x, int y)
    {
        var cc = _composition;
        if (cc is null || _disposed) return -1;
        try
        {
            var cc4 = cc.As<ICoreWebView2CompositionController4>();
            if (cc4 is null) return -1;
            var region = COREWEBVIEW2_NON_CLIENT_REGION_KIND.COREWEBVIEW2_NON_CLIENT_REGION_KIND_NOWHERE;
            var hr = cc4.Object.GetNonClientRegionAtPoint(new POINT(x, y), ref region);
            return hr < 0 ? -1 : (int)region;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// 告诉 WebView「父窗口挪了 / 变了尺寸」。
    ///
    /// visual hosting 下它的坐标缓存只能靠这条消息更新 —— 窗口型 controller 有真实子窗口，
    /// 系统会跟着父窗口摆它，所以以前从来不需要这一句。换成 composition 之后它就是
    /// IME 候选框、页面内下拉、上下文菜单落点的唯一依据（WebView2Feedback #5398 的
    /// 现象就是漏了这条：popup 全按旧坐标系摆）。
    ///
    /// 每个 WM_MOVE / WM_SIZE 都调，代价是一次属性写入。**不要只在初始化时调一次**：
    /// 拖动窗口后不通报，候选框会跟着旧位置走。
    /// </summary>
    public void ParentMoved(bool force)
    {
        if (_disposed) return;
        var c2 = _controller?.As<ICoreWebView2Controller2>();
        if (c2 is null) return;
        try
        {
            c2.Object.NotifyParentWindowPositionChanged();
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _parentMovedErr, 1) == 0)
                Core.Diagnostics.ErrorLog.Report("webview-move", ex);
        }

        // 移动窗口同样会把输入窗口缩回 0×0（2026-12-01 实测：只改位置不改尺寸，
        // 一连三条 SetWindowPos 之后读回就是 0×0，候选框随即贴回左上角）。
        // 拖动时 WM_MOVE 每帧一条，所以节流；松手那一下传 force。
        ReapplyInputBounds(force);
    }

    private int _parentMovedErr;
    private long _lastBoundsTick;

    /// <summary>宿主窗口的直接子窗口里，按类名找那个输入窗口。找不到返回 <see cref="IntPtr.Zero"/>。</summary>
    private static IntPtr FindInputWindow(IntPtr parentWindow)
    {
        if (parentWindow == IntPtr.Zero) return IntPtr.Zero;

        var found = IntPtr.Zero;
        Platform.Win32Native.EnumChildWindows(parentWindow, (child, _) =>
        {
            var sb = new System.Text.StringBuilder(64);
            Platform.Win32Native.GetClassNameW(child, sb, 64);
            if (sb.ToString() != InputWindowClass) return true;
            found = child;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// 启动后延迟自检：Chromium 的输入窗口有没有被接管成功。
    ///
    /// <para><b>为什么需要它。</b>候选框贴左上角那个修法，承重的是 Chromium 的一个内部窗口
    /// （类名 <c>Chrome_WidgetWin_0</c>）—— 不是公开 API。用户机器上的 WebView2 Runtime 是
    /// Evergreen 的、随 Edge 自动更新，**同一个 exe 在不同机器上跑的是不同的 Chromium 版本**。
    /// 一旦哪天它改了类名或窗口结构，<see cref="FindInputWindow"/> 就找不到，子类化和撑大
    /// 全部静默跳过，表现只剩「中文候选框贴在客户区左上角」，没有任何报错 ——
    /// 从用户那句「候选框又在左上角」根本分不出是这次改坏了还是 runtime 变了。</para>
    ///
    /// <para>所以这里把判据写进日志：找不到时连 runtime 版本和**实际枚举到的子窗口**一起打出来，
    /// 拿到一份日志就能判断是该改类名、还是该怀疑别的环节。</para>
    /// </summary>
    public static async Task VerifyInputWindowAsync(IntPtr parentWindow, string? runtimeVersion)
    {
        // 4 秒：那个窗口要等导航完成才稳定，查太早会因为「还没建出来」误报。
        await Task.Delay(4000).ConfigureAwait(false);

        try
        {
            if (_inputWindow != IntPtr.Zero && Platform.Win32Native.IsWindow(_inputWindow))
            {
                Platform.Win32Native.GetWindowRect(_inputWindow, out var rc);
                Core.Diagnostics.ErrorLog.Note("webview",
                    $"input window ok hwnd=0x{_inputWindow.ToInt64():X} " +
                    $"size={rc.right - rc.left}x{rc.bottom - rc.top} runtime={runtimeVersion}");
                return;
            }

            // 找不到：把当时的样子全记下来。这份日志是唯一的线索。
            var kids = new System.Text.StringBuilder();
            if (parentWindow != IntPtr.Zero)
            {
                Platform.Win32Native.EnumChildWindows(parentWindow, (child, _) =>
                {
                    var cls = new System.Text.StringBuilder(64);
                    Platform.Win32Native.GetClassNameW(child, cls, 64);
                    Platform.Win32Native.GetWindowRect(child, out var r);
                    if (kids.Length > 0) kids.Append(' ');
                    kids.Append(cls).Append('(').Append(r.right - r.left)
                        .Append('x').Append(r.bottom - r.top).Append(')');
                    return true;
                }, IntPtr.Zero);
            }

            Core.Diagnostics.ErrorLog.Note("webview",
                "WARN 没找到 Chromium 输入窗口，中文候选框会贴在客户区左上角" +
                "（文字仍能输入，只是看不到候选框在哪）。" +
                $"runtime={runtimeVersion} 期望类名={InputWindowClass} " +
                $"实际子窗口=[{(kids.Length == 0 ? "无" : kids.ToString())}]");
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("webview-verify", ex);
        }
    }

    /// <summary>按当前 Bounds 再对齐一次 Chromium 的输入窗口（内部读回真实尺寸比较，幂等）。</summary>
    private void ReapplyInputBounds(bool force)
    {
        var bounds = _controller?.Bounds;
        if (bounds is null) return;

        var now = Environment.TickCount64;
        if (!force && now - _lastBoundsTick < 80) return;
        _lastBoundsTick = now;

        AttachInputWindow(_parentWindow, bounds.Value.right, bounds.Value.bottom);
    }

    /// <summary>
    /// 按窗口当前 DPI 设 Chromium 的缩放比。**composition 下不设就是 1.0**，
    /// 而 1.0 只在 96 DPI 上碰巧是对的。
    ///
    /// <c>ShouldDetectMonitorScaleChanges</c> 一起打开：visual hosting 下它自己检测不到，
    /// 但窗口换显示器（WM_DPICHANGED）之后由宿主再调一次本方法，两条路都不指望它自动生效。
    /// </summary>
    private void SetRasterizationScale(IntPtr parentWindow)
    {
        var c3 = _controller?.As<ICoreWebView2Controller3>();
        if (c3 is null) return;
        try
        {
            var dpi = (uint)Platform.Win32Native.GetDpiForWindow(parentWindow);
            if (dpi == 0) dpi = 96;
            c3.Object.ShouldDetectMonitorScaleChanges = true;
            c3.Object.RasterizationScale = dpi / 96.0;
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("webview-dpi", ex);
        }
    }

    /// <summary>窗口换了显示器（DPI 变了）。宿主在 WM_DPICHANGED 里调。</summary>
    public void DpiChanged(IntPtr parentWindow) => SetRasterizationScale(parentWindow);

    // ------------------------------------------------------------------
    // Chromium 在宿主进程里的输入窗口（Chrome_WidgetWin_0）是 0×0。
    //
    // visual hosting 下它不画东西、也不该有尺寸，实测就是 0×0、位于客户区原点。
    // 但 Chromium 给 TSF 报光标矩形时要经过一层「渲染坐标 → 根窗口坐标」的变换，
    // 根窗口就是它 —— 0×0 的根窗口会把任何矩形裁成空，于是候选框永远贴在客户区
    // 左上角（判据：候选框跟着窗口走、落在客户区十几像素处，说明窗口偏移是对的，
    // 错的是光标本身）。
    //
    // 为什么不能只改尺寸、不管命中测试：它一旦有了尺寸就会盖住整个客户区。
    //
    // 这个尺寸**不是一劳永逸的** —— Chromium 会主动把它缩回 0×0，凡是让它缩回去的
    // 路径都得补一次，否则候选框立刻贴回左上角。2026-12-01 逐条实测出来的五个时机：
    //   初始化末尾、每次 Resize（排在设 Bounds 之后）、导航完成、
    //   WM_MOVE（只改位置不改尺寸也会缩回）、WM_DPICHANGED
    // 所以 AttachInputWindow 每次都要 GetWindowRect 读回真实尺寸再来比，
    // 不能拿「上次设过多少」做短路（最小化还原时客户区尺寸不变，短路会挡掉唯一一次修复）。
    //
    // 做法是撑大到客户区大小 + 子类化后让 WM_NCHITTEST 直接返回 HTTRANSPARENT：
    // 不让它「透明」的话鼠标全被它吃掉，宿主收不到 WM_MOUSEMOVE/LBUTTONDOWN，
    // 页面就彻底不能交互了。
    //
    // 这几个字段是 static 的：WebView 单实例，而且窗口过程必须是 static（AOT 下
    // 实例方法委托转函数指针要多一层 thunk）。Dispose 里会把原窗口过程还回去 ——
    // 晚于那一步就会调到已经清空的字段上。
    // ------------------------------------------------------------------

    private static IntPtr _inputWindow;
    private static IntPtr _inputOldProc;
    private static Platform.Win32Native.WndProcDelegate? _inputWndProcRef;

    /// <summary>子类化之后的窗口过程：只改命中测试，其余原样转回 Chromium。</summary>
    private static IntPtr InputWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == Platform.Win32Native.WM_NCHITTEST)
            return (IntPtr)Platform.Win32Native.HTTRANSPARENT;
        return Platform.Win32Native.CallWindowProcW(_inputOldProc, hwnd, msg, wParam, lParam);
    }

    /// <summary>Chromium 在 visual hosting 下的输入窗口类名。**内部结构，不是公开契约。**</summary>
    private const string InputWindowClass = "Chrome_WidgetWin_0";

    private void AttachInputWindow(IntPtr parentWindow, int width, int height)
    {
        if (_inputWindow == IntPtr.Zero)
        {
            var found = FindInputWindow(parentWindow);

            if (found == IntPtr.Zero)
            {
                // 还没建出来。Resize 会再进来，不必报错。
                return;
            }

            _inputWndProcRef = InputWindowProc;
            _inputOldProc = Platform.Win32Native.SetWindowLongPtrW(
                found, Platform.Win32Native.GWLP_WNDPROC,
                Marshal.GetFunctionPointerForDelegate(_inputWndProcRef));
            _inputWindow = found;
            Core.Diagnostics.ErrorLog.Note("webview",
                $"input window subclassed hwnd=0x{found.ToInt64():X} oldproc=0x{_inputOldProc.ToInt64():X}");
        }

        // 读回真实尺寸再决定要不要设。**不能用「上次设过多少」做短路** —— Chromium 会在
        // 导航、最小化/还原之后把它缩回 0×0，缓存值看着一样、窗口其实已经废了，
        // 短路就把唯一一次修复机会挡掉了（2026-12-01 用户实测：最小化还原后候选框又跑回左上角）。
        Platform.Win32Native.GetWindowRect(_inputWindow, out var rc);
        if (rc.right - rc.left == width && rc.bottom - rc.top == height) return;
        Platform.Win32Native.SetWindowPos(_inputWindow, IntPtr.Zero, 0, 0, width, height,
            Platform.Win32Native.SWP_NOMOVE | Platform.Win32Native.SWP_NOZORDER
            | Platform.Win32Native.SWP_NOACTIVATE);
    }

    /// <summary>
    /// WebView 内容相对客户区四边留出的宽度。**现在是 0：页面铺满整个客户区。**
    ///
    /// 曾经是 6，让宿主在四周画一圈跟页面渐变衔接的窄边。换成 composition（visual hosting，
    /// 2026-12-01 为根治 ctfmon）之后这 6px 画不干净：WebView2 摆 visual 的方式和
    /// <c>Bounds</c> 的字面语义对不上，实际会比预期多留出一圈，那圈既没被页面画、也没被宿主
    /// 画到，就是用户看到的「右侧和底部一条黑缝」。查了一轮才定位到是这里，索性不要了 ——
    /// 页面本来就自带内边距（卡片从 20px 起），铺满之后看不出差别。
    ///
    /// **这个值和四边缩放无关**：命中测试用的是 <see cref="Win32Native.ResizeBorder"/>（6px），
    /// 两者已经解耦，所以 ClientBorder = 0 之后四边照样能拖。
    /// </summary>
    public const int ClientBorder = 0;

    // 上次设过的 WebView 尺寸。尺寸没变就别再设一遍：
    // 每次都设 Bounds 会让 WebView 重排并重绘整页，切主题这类高频操作里能直接把 UI 线程压死。
    private int _lastW = -1;
    private int _lastH = -1;

    /// <summary>
    /// 客户区尺寸的下限。低于它就是「窗口还没成形 / 正被最小化」，不是真实尺寸。
    ///
    /// 最小化窗口的 <c>GetClientRect</c> 给的是图标大小（普通窗口实测 237×39，最大化窗口
    /// 实测 0×0），扣掉两边 ClientBorder 之后 WebView 会被按到 6px 宽 —— 页面立刻按
    /// <c>@media (max-width:560px)</c> 重排成单列。主判断在 <see cref="AppWindow"/> 的
    /// WM_SIZE 分支（那里直接跳过 SIZE_MINIMIZED），这里只是最后一道保险：
    /// 以后不管谁再漏一条路径，都不能把 Bounds 设成 6px。
    /// </summary>
    private const int MinClientSpan = 64;

    public void Resize(int width, int height)
    {
        if (_disposed || _controller is null)
            return;

        if (width < MinClientSpan || height < MinClientSpan)
            return;

        var w = Math.Max(ClientBorder, width - ClientBorder);
        var h = Math.Max(ClientBorder, height - ClientBorder);

        if (w != _lastW || h != _lastH)
        {
            _lastW = w;
            _lastH = h;
            // right/bottom 传窗口客户区尺寸（不是 w - ClientBorder）。2026-12-01 把两处改成
            // w - ClientBorder，结果右侧/底部的空隙宽了一倍 —— WebView2 在这里不是按
            // (left, top, right, bottom) 的字面语义摆 visual 的，只能按实测值来。
            _controller.Bounds = new RECT(ClientBorder, ClientBorder, w, h);
        }

        // **必须排在设 Bounds 之后。** 设 Bounds 的过程会把 Chromium 的输入窗口重新缩回 0×0，
        // 排在它前面那次等于白设。2026-12-01 自测三种路径：
        //   最小化→还原   w 没变、不走 Bounds → 撑大成功（读回 1440×886）
        //   最大化        w 变了、走 Bounds    → 撑大被覆盖（读回 0×0）
        // 而这一条正是用户报的「最小化还原后候选框又跑回左上角」的反面 —— 两个方向都得管，
        // 所以调用放在 Bounds 之后、且不受尺寸短路管辖（每次都读回真实尺寸比较）。
        AttachInputWindow(_parentWindow, w, h);
    }

    /// <summary>直接塞 HTML 字符串。离线可用的关键 —— 不依赖任何外部资源。</summary>
    public Task<bool> NavigateToStringAsync(string html, TimeSpan timeout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return WaitForNavigationAsync(
            () => (_webView ?? throw new InvalidOperationException("not initialized")).NavigateToString(html),
            timeout);
    }

    /// <summary>
    /// 重新加载当前页面（<c>_webView.Reload()</c>）。
    /// 只给冒烟用：验证「刷新后宿主要把机器级数据重推一遍」这条路径。
    ///
    /// **不是用户按 Ctrl+R / F5 的入口**：`AreBrowserAcceleratorKeysEnabled` 关着，
    /// 仓库里也没有加速键处理，用户按键不会重载（2026-12-26 审计第 6 条）。
    /// </summary>
    public void ReloadPage()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _webView?.Reload();
    }

    /// <summary>导航到 URL 并等它结束。失败不抛，返回 false 让调用方决定怎么提示。</summary>
    public Task<bool> NavigateAsync(string url, TimeSpan timeout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return WaitForNavigationAsync(
            () => (_webView ?? throw new InvalidOperationException("not initialized")).Navigate(url),
            timeout);
    }

    private async Task<bool> WaitForNavigationAsync(Action startNavigation, TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? sender, bool success) => tcs.TrySetResult(success);

        // 先订阅再导航：WebView2 对 data:/about: 这类可能在 Navigate 返回前就完成
        NavigationCompleted += Handler;
        try
        {
            startNavigation();
            return await tcs.Task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            // 事件没来和事件来了但返回 false 是两种病：前者是渲染进程根本没起来
            // （典型：Chromium 自带沙箱和宿主的作业对象冲突，只在 CI / agent 沙箱里出现），
            // 后者是页面真的加载失败。日志里必须分得开，否则「界面空白」永远只有一个说法。
            Core.Diagnostics.ErrorLog.Note("webview",
                $"导航 {timeout.TotalSeconds:F0} s 未完成，NavigationCompleted 没触发"
                + "（渲染进程没起来？受限环境可加 WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--no-sandbox，见 AGENTS.md）");
            return false;
        }
        finally
        {
            NavigationCompleted -= Handler;
        }
    }

    /// <summary>
    /// 执行 JS 并取回结果。返回的是 JSON 字面量（字符串带引号），需要自己去壳。
    /// </summary>
    public Task<string?> ExecuteScriptAsync(string script)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return (_webView ?? throw new InvalidOperationException("not initialized")).ExecuteScriptAsync(script);
    }

    /// <summary>
    /// 往页面发一条 JSON（页面侧 <c>chrome.webview</c> 的 message 事件收到的是**已解析的对象**）。
    ///
    /// 比 <see cref="ExecuteScriptAsync"/> 少两步：不用把数据拼成 JS 源码、不让 JS 引擎解析源码。
    ///
    /// 实测（2026-11-18）：15 MB 的 dirs 一次传完，宿主侧 718 ms → 396 ms，省下 322 ms。
    /// 网上说的「postMessage 有 1 MB 上限」在这条路上不成立 —— 那是 <c>PostWebMessageAsString</c>
    /// 的旧限制，AsJson 走的是另一条序列化路径。
    /// </summary>
    public void PostJson(string json)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var view = _webView ?? throw new InvalidOperationException("not initialized");
        view.Object.PostWebMessageAsJson(json);
    }

    /// <summary>
    /// 截当前页面存成 PNG。用 WebView2 自己的 CapturePreview —— WebView 是 DComp 渲染，
    /// 拿 PrintWindow 去截基本是白板，这条路才是官方的。
    ///
    /// 只截页面内容，不含窗口边框与标题栏。用于自动化冒烟测试与问题取证。
    /// </summary>
    public async Task CapturePreviewAsync(string filePath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var view = _webView ?? throw new InvalidOperationException("not initialized");

        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var stream = File.Create(filePath);
        await view.CapturePreviewAsync(
            COREWEBVIEW2_CAPTURE_PREVIEW_IMAGE_FORMAT.COREWEBVIEW2_CAPTURE_PREVIEW_IMAGE_FORMAT_PNG,
            stream);
    }

    private void OnNavigationCompleted(bool success, COREWEBVIEW2_WEB_ERROR_STATUS status)
    {
        // 失败时 WebView2 只给一个 bool，具体原因在这一格：连接中止、DNS 失败，
        // 还是渲染进程压根没起来。不记的话，「窗口一片深色 + 日志里没有导航完成」
        // 只能靠猜 —— 2026-12-05 在受限环境里卡过一次，Chromium 渲染进程起不来，
        // NavigationCompleted 永不触发，日志一个字的线索都没有。
        if (!success)
            Core.Diagnostics.ErrorLog.Note("webview", $"导航失败：{status}");

        // 导航会把输入窗口缩回 0×0（InitializeAsync 末尾撑大那一次被它盖掉）。这里补一次，
        // 让启动后的状态和「最小化还原 / 最大化」那几条路径一致 —— 不然就得指望
        // 「初始化时曾经撑大过」留下的副作用，那是隐式的，换台机器不一定成立。
        // AttachInputWindow 内部读回真实尺寸比较，尺寸对就不动手，重复调用没有代价。
        var bounds = _controller?.Bounds;
        if (bounds is not null)
            AttachInputWindow(_parentWindow, bounds.Value.right, bounds.Value.bottom);

        NavigationCompleted?.Invoke(this, success);
    }

    private void OnWebMessageReceived(ICoreWebView2WebMessageReceivedEventArgs e)
    {
        var json = e.WebMessageAsJson;
        if (string.IsNullOrEmpty(json))
            return;
        WebMessageReceived?.Invoke(this, json);
    }

    /// <summary>
    /// 在 UI 线程上手动跑一小段消息循环。
    /// </summary>
    /// <remarks>
    /// 真正退出的那一次，主消息循环已经退出（`WM_CLOSE` 里 PostQuitMessage），
    /// 但「导航到空白页」的完成通知还得靠消息泵送进来。这里自己转几百毫秒，
    /// 让卸载真正落地，再去拆 controller。
    ///
    /// 只在 <see cref="Dispose"/> 里用，调用点本来就在 UI 线程。
    /// </remarks>
    private static void PumpMessages(int milliseconds)
    {
        var until = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < until)
        {
            while (Platform.Win32Native.PeekMessageW(
                       out var msg, IntPtr.Zero, 0, 0, Platform.Win32Native.PM_REMOVE))
            {
                Platform.Win32Native.TranslateMessage(ref msg);
                Platform.Win32Native.DispatchMessageW(ref msg);
            }
            Thread.Sleep(8);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (_events is not null)
        {
            if (_navHandler is not null)
                _events.NavigationCompleted -= _navHandler;
            if (_msgHandler is not null)
                _events.WebMessageReceived -= _msgHandler;
            _events.Dispose();
            _events = null;
            _navHandler = null;
            _msgHandler = null;
        }

        // 光标事件的订阅句柄，和上面的 _events 同一套管理
        _ccEvents?.Dispose();
        _ccEvents = null;

        // 顺序不能换：先关 controller，再放 webView，最后放 environment
        //
        // 【2026-11-23 起排查；11-24 判成「加 MoveFocus 就修好了」；11-29 证伪后又判成
        //  「按 controller 计费、宿主侧无解」；11-30 定案；12-01 随 composition 消失】
        // 关闭时 ctfmon.exe 会偶发 fail-fast（CoreUIComponents.dll / c0000602），
        // 崩掉的几秒里整个桌面收不到输入。12 轮一组的 A/B 确认过表面特征：
        //   无点击   + 关闭   12 轮崩 0 次
        //   点标题栏 + 关闭   12 轮崩 4 次
        //   点正文   + 关闭   12 轮崩 3 次
        // 11-24 把它判成「没调 MoveFocus」，那批数据是拿 Application 事件日志判的，
        // 而 WER 对重复崩溃节流（每 3 次记 1 条）——不可信。11-29 用 ctfmon 的 PID
        // 做判据重测，确认**跟本段无关**。11-30 的「每次激活 MoveFocus」只是把记账推迟，
        // 12-01 换 composition（visual hosting）之后 Chromium 不再有可见子窗口，这笔账消失。
        // 本段（Dispose 顺序）从来无关，这个结论不变。
        // 这一段仍然别加等待或者调顺序 —— 下面这些都试过，统计上都无效（每组 12 轮、基线 3/12）：
        //   延迟激活 600ms / 页面关闭按钮延迟 200ms / 关闭宽限期 400ms /
        //   整段拆解跳过（让进程退出兜底）/ 补 DestroyWindow /
        //   关 IsNonClientRegionSupportEnabled / --disable-features=TSFImeSupport
        //
        // 三步各自计时。关闭收尾到底慢不慢，看这条日志，别靠猜。
        var tClose0 = System.Diagnostics.Stopwatch.GetTimestamp();
        long Ms(long from) => (System.Diagnostics.Stopwatch.GetTimestamp() - from) * 1000
                              / System.Diagnostics.Stopwatch.Frequency;

        long closeMs = -1, viewMs = -1, envMs = -1;

        // 拆之前先把页面整体卸载。
        //
        // 这条是针对「点过输入框再关闭」做的防御。**注意：在 Panz 上实测这条路径并不成立。**
        // 2026-11-24 的分离检测（点击 → 查一次 → 关闭 → 再查一次）跑了 48 轮，
        // 关闭阶段崩 0 次；真正崩的是「输入框获得焦点那一刻」（7~8/24），那一段在
        // 别处，关闭路径上做什么都够不着它。
        //
        // 下面的 3/24 → 0/48 是在官方 SDK 的手写泵探针上测到的，那个探针的崩点确实在关闭。
        // 保留这段的理由：它是无害的（多 200ms，此时窗口已隐藏），而探针观察到的现象
        // 说明"带焦点的 DOM 直接拆"在某些宿主下会出事。哪天 Panz 上出现关闭崩溃，
        // 先从这里查。
        //
        // **顺序：先导航、再 Close。** 反过来写 `NavigateToString` 必然抛
        // 0x8007139F（ERROR_INVALID_STATE）—— controller 已经关了，页面收不了新 HTML。
        // 2026-11-24 首版就是写反的，异常被 catch 吞掉，等于这一整段从来没生效过。
        try
        {
            _webView?.NavigateToString("<html><body></body></html>");
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("webview-unload", ex);
        }
        PumpMessages(200);

        // 分段日志：这条路径上曾经有过一条未处理的 NullReferenceException（栈顶就是本方法），
        // 定位花了三轮 —— 因为 AOT 的栈只有 IL 偏移、没有行号，只能靠分段夹逼。
        // 留着它，下次这条路径再出问题就不用重来一遍。
        Core.Diagnostics.ErrorLog.Note("dispose", "step1 unload done");

        // 把输入窗口的窗口过程还回去。窗口随 controller 一起销毁，晚于这一步就会调到
        // 我们已经置空的静态字段上（CallWindowProcW(0) 直接崩）。
        if (_inputWindow != IntPtr.Zero && _inputOldProc != IntPtr.Zero)
        {
            Platform.Win32Native.SetWindowLongPtrW(
                _inputWindow, Platform.Win32Native.GWLP_WNDPROC, _inputOldProc);
            _inputWindow = IntPtr.Zero;
            _inputOldProc = IntPtr.Zero;
        }
        Core.Diagnostics.ErrorLog.Note("dispose", "step2 input window restored");

        try
        {
            // 先断开 visual 再关 controller：controller 关掉之后这个属性就设不了了，
            // 而留着它会让 WebView 的渲染树挂在一个即将释放的 visual 上。
            _composition?.Object.RootVisualTarget = null;
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("webview-unroot", ex);
        }
        Core.Diagnostics.ErrorLog.Note("dispose", "step3 visual unrooted");

        try
        {
            _controller?.Object.Close();
            closeMs = Ms(tClose0);
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("webview-close", ex);
        }
        Core.Diagnostics.ErrorLog.Note("dispose", "step4 controller closed");

        var tView0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _webView?.Dispose();
        _webView = null;
        Core.Diagnostics.ErrorLog.Note("dispose", "step5 webview released");
        _controller?.Dispose();
        _controller = null;
        _composition?.Dispose();
        _composition = null;
        viewMs = Ms(tView0);
        Core.Diagnostics.ErrorLog.Note("dispose", "step6 controller/composition released");

        // composition 的 device 和 visual 最后放。visual 在 Close 之后才安全释放；
        // device 一放，target 也跟着失效。
        //
        // **这里不 Release `_rootVisual`。** 它只是给 WebView 用的指针，所有权在
        // put_RootVisualTarget 那一刻已经转移，由 WebView 在 controller 销毁时释放。
        // 宿主再 Release 一次就是野指针 —— 实测访问违例，NativeAOT 报成
        // NullReferenceException、栈顶正是本方法。反过来「提前 Release」会直接让页面
        // 空白（详细数据见 DirectComposition.CreateRootVisual 的注释）。
        _rootVisual = IntPtr.Zero;
        Core.Diagnostics.ErrorLog.Note("dispose", "step7 visual released");
        _dcomp?.Dispose();
        _dcomp = null;
        Core.Diagnostics.ErrorLog.Note("dispose", "step8 dcomp released");

        var tEnv0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _env?.Dispose();
        _env = null;
        envMs = Ms(tEnv0);
        Core.Diagnostics.ErrorLog.Note("dispose", "step9 env released");

        Core.Diagnostics.ErrorLog.Note("webview-close",
            $"controller.Close={closeMs}ms view={viewMs}ms env={envMs}ms");
    }
}

