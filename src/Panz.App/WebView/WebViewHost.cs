using System.Reflection;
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
internal sealed class WebViewHost : IDisposable
{
    private IComObject<ICoreWebView2Environment>? _env;
    private IComObject<ICoreWebView2Controller>? _controller;
    private IComObject<ICoreWebView2>? _webView;
    private CoreWebView2Events? _events;

    // 订阅句柄要留着，Dispose 时才能精确退订（WebView2Aot 的委托签名带 EventArgs）
    private EventHandler<ICoreWebView2NavigationCompletedEventArgs>? _navHandler;
    private EventHandler<ICoreWebView2WebMessageReceivedEventArgs>? _msgHandler;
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
        // 想让 Chromium 走 IMM32、不接 TSF。实测 12 轮崩 4 次，与基线（3/12）无差别 ——
        // 要么这个 feature 名不对，要么 Chromium 忽略。已回滚，别重复试。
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

        _env = _prewarm is null ? await CreateEnvironmentAsync() : await _prewarm;
        _prewarm = null;

        _controller = await _env.CreateCoreWebView2ControllerAsync(parentWindow)
            ?? throw new InvalidOperationException("CreateCoreWebView2ControllerAsync returned null");

        // 创建出来默认就是可见的（WebView2 这个属性默认 true），而它这一刻还是白底。
        // 先关掉，等 Bounds 和背景色都设好了再打开 —— 否则窗口已经显示时，白的那一帧就出去了。
        // 关到打开之间是同步代码，没有消息泵，中间不会有别的帧插进来。
        _controller.IsVisible = false;

        // 四边各留 ClientBorder 给父窗口：鼠标落在这一圈时的命中测试由宿主回答，
        // 那四个方向才拖得动。四边等宽 —— 曾经为了主滚动条贴边把右侧收窄到 3px，
        // 现在滚动条都挪进内容容器里了，没有贴边的需求，边框必须对称。
        _controller.Bounds = new RECT(
            ClientBorder, ClientBorder,
            Math.Max(ClientBorder, width - ClientBorder),
            Math.Max(ClientBorder, height - ClientBorder));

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

        _webView = _controller.CoreWebView2
            ?? throw new InvalidOperationException("controller.CoreWebView2 is null");

        // 开发期开 DevTools，发布前关掉（Settings 改动走这里统一管）
        var settings = _webView.Settings;
        if (settings is not null)
        {
            settings.AreDevToolsEnabled = true;
            settings.AreDefaultContextMenusEnabled = false;

            // 浏览器加速键全关。Ctrl+R / F5 会重载页面 —— 当前快照、展开的行、
            // 滚动位置、还没保存的编辑全没了，而且重载后要重新拉一遍首屏数据。
            // 桌面应用不该带这套快捷键。
            // 代价：F12 也一起失效，临时要看 DevTools 就把这一行注释掉。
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
        }

        _events = new CoreWebView2Events(_webView);
        _navHandler = (_, e) => OnNavigationCompleted(e.IsSuccess);
        _events.NavigationCompleted += _navHandler;
        _msgHandler = (_, e) => OnWebMessageReceived(e);
        _events.WebMessageReceived += _msgHandler;

        // 把输入焦点交给 WebView。**这一句是 ctfmon 崩溃的修法，不要删。**
        //
        // 不调它，Chromium 不会建立自己的 TSF 文档管理器；窗口销毁时 TSF 那边留下一个
        // 没有主人认领的输入上下文，ctfmon.exe 下去回收就 fail-fast
        // （c0000602 / CoreUIComponents.dll+0xb04b5）。用户看到的是：反复开关本程序几次后，
        // 开始菜单和任务栏右键要卡好几秒。
        //
        // 2026-11-24 的对照数据（同一份 dashboard.html、同样按住 80ms 的点击、同样 600ms 后关闭）：
        //   自绘窗口（非客户区为零）+ 手写消息泵 + 不调用     崩 6/24 ~ 9/48
        //   同上 + controller 建好后调用这一句               崩 0/24、0/48
        //   官方 SDK + WinForms（它的控件在 OnGotFocus 里本来就调 MoveFocus）  0/48
        // 缺这一步才会 18-25% 命中；窗口是否有非客户区是另一个必要条件（标准窗口不崩）。
        //
        // **这一步只管「点一下窗口、然后关闭」那条路径，不覆盖「点输入框」。**
        //
        // 2026-11-24 深夜复测（分离检测：点击后先查一次崩溃、关闭后再查一次）：
        //   真实点击窗口 + 关闭（从不碰输入框）      本句修好后 0/60
        //   真实点击窗口 + 输入框获得焦点            仍然 7~8/24，且**全部崩在聚焦那一刻**
        //                                            关闭阶段 0/48 —— 关闭完全不参与
        // 所以「点输入框」是另一条独立路径，症状相同（ctfmon fail-fast）但触发点不同，
        // 这一句治不了它。别因为这里写了"修法"就以为输入框那条已经兜住了。
        try
        {
            _controller.MoveFocus(COREWEBVIEW2_MOVE_FOCUS_REASON.COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC);
        }
        catch (Exception ex)
        {
            // 拿不到焦点不该让窗口起不来，但要留痕 —— 这一句失效等于崩溃复发
            Core.Diagnostics.ErrorLog.Report("webview-focus", ex);
        }

        // 承载窗口从这里开始盖住整个客户区（IsVisible 上面已置 true），宿主不必再在
        // WM_ERASEBKGND 里铺整窗底色 —— 那一块 320 万像素，而交互中每秒会被擦 100+ 次。
        // 见 AppWindow.FrameStrips 的注释。
        Platform.AppWindow.MarkWebViewCovered();
    }

    /// <summary>
    /// 把焦点交给 WebView 内容。**必须等窗口可见、并且已经是前台窗口之后再调**。
    ///
    /// 为什么单列一个方法：窗口隐藏时 <c>MoveFocus</c> 是空操作 —— 2026-11-29 实测，
    /// 探针在「窗口已显示」时调它，页面立刻拿到焦点（后续失去焦点会正常发 blur）；
    /// 不调的话页面加载完是无焦点状态，用户第一次点中窗口时 Chromium 走的是异常路径：
    /// 同一毫秒发两次 focus、一次 blur 都没有。
    ///
    /// 后果不在页面，在 ctfmon：那条路径每走一次，ctfmon 私有堆多出约 2.6 MB
    /// （模块表无变化，是它自己分配的，不是加载 DLL）。攒到阈值就 fail-fast。
    ///
    /// Panz 原来只在 <see cref="InitializeAsync"/> 末尾调过一次，那时窗口还没 Show，
    /// 等于没调 —— 这也解释了「把那句删掉，复现数据一分不变」。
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

    /// <summary>
    /// 四边统一给父窗口留出的缩放边框宽度（像素）。
    ///
    /// 曾经右侧单独收窄成 3px（<c>ClientBorderRight</c>），为的是让页面主滚动条尽量贴窗口右缘。
    /// 2026-10-31 把滚动收进了内容容器（<c>.view-shell</c>），滚动条不再碰窗口边缘，
    /// 这个不对称的副作用就成了纯负担 —— 右边那圈只有 3px，肉眼能看出跟其余三边不一样。已并回 6。
    /// </summary>
    public const int ClientBorder = 6;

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
        if (w == _lastW && h == _lastH)
            return;

        _lastW = w;
        _lastH = h;
        _controller.Bounds = new RECT(ClientBorder, ClientBorder, w, h);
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
    /// 重新加载当前页面 —— 等同于用户按 Ctrl+R。
    /// 只给冒烟用：验证「刷新后宿主要把机器级数据重推一遍」这条路径。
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

    private void OnNavigationCompleted(bool success) => NavigationCompleted?.Invoke(this, success);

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

        // 顺序不能换：先关 controller，再放 webView，最后放 environment
        //
        // 【2026-11-23 起排查，2026-11-24 已修 —— 修法不在这段，在 InitializeAsync 的 MoveFocus】
        // 关闭时 ctfmon.exe 会偶发 fail-fast（CoreUIComponents.dll / c0000602），
        // 崩掉的几秒里整个桌面收不到输入。12 轮一组的 A/B 确认过表面特征：
        //   无点击   + 关闭   12 轮崩 0 次
        //   点标题栏 + 关闭   12 轮崩 4 次
        //   点正文   + 关闭   12 轮崩 3 次
        // 根因是 controller 建好后没调 MoveFocus，Chromium 不建立自己的 TSF 文档管理器，
        // 销毁时留下无人认领的输入上下文。补上之后 0/48，与本段无关。
        //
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

        try
        {
            _controller?.Object.Close();
            closeMs = Ms(tClose0);
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("webview-close", ex);
        }

        var tView0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _webView?.Dispose();
        _webView = null;
        _controller?.Dispose();
        _controller = null;
        viewMs = Ms(tView0);

        var tEnv0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _env?.Dispose();
        _env = null;
        envMs = Ms(tEnv0);

        Core.Diagnostics.ErrorLog.Note("webview-close",
            $"controller.Close={closeMs}ms view={viewMs}ms env={envMs}ms");
    }
}
