using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Panz.App.Platform;
using Panz.Core;
using Panz.App.WebView;
using Panz.Core.Diagnostics;
using Panz.Core.Rules;
using Panz.Core.Scan;
using Panz.Core.Store;

namespace Panz.App;

/// <summary>
/// 入口。只做装配，不放业务逻辑（ADR-001 §目录结构约束）。
///
/// 两种运行形态：
///   · 默认 —— 显示窗口，加载内嵌页面
///   · <c>--self-test</c> —— 初始化 → 导航 → 读回 document.title → 退出。
///     这是 S1b spike 的常驻回归用例：升级 SDK 或换 WebView2 绑定时跑它，
///     判定标准就是标题能读回 <c>PANZ_SELFTEST_OK</c>。
/// </summary>
internal static class Program
{
    private const string SelfTestTitle = "PANZ_SELFTEST_OK";

    /// <summary>
    /// 单实例锁。返回 false = 已经有一个在跑，调用方把它的窗口提到前台然后退出。
    ///
    /// 用命名互斥量而不是 FindWindow：进程刚起来、窗口还没创建的那几百毫秒里
    /// FindWindow 找不到东西，会放行第二个实例。互斥量在进程启动瞬间就生效。
    /// 句柄挂在静态字段上（不放），进程退出时由系统回收。
    /// </summary>
    private static bool ClaimSingleInstance()
    {
        _instanceMutex = Win32Native.CreateMutexW(
            IntPtr.Zero, false, @"Local\Panz.SingleInstance");
        var err = Marshal.GetLastWin32Error();
        T($"单实例检查：mutex=0x{_instanceMutex:X} lastError={err}");
        return err != Win32Native.ERROR_ALREADY_EXISTS;
    }

    /// <summary>把已经在跑的那个窗口调到前台。找不到就安静退出（别弹错误框）。</summary>
    private static void ActivateRunningInstance()
    {
        // 第一个实例可能还在建窗口，最多等 2 秒
        var hwnd = IntPtr.Zero;
        for (var i = 0; i < 20 && hwnd == IntPtr.Zero; i++)
        {
            hwnd = Win32Native.FindWindowW(AppWindow.ClassName, null);
            if (hwnd == IntPtr.Zero)
                Thread.Sleep(100);
        }

        if (hwnd == IntPtr.Zero)
        {
            T("已有实例，但没找到它的窗口");
            return;
        }

        if (Win32Native.IsIconic(hwnd))
            Win32Native.ShowWindow(hwnd, Win32Native.SW_RESTORE);

        // 第二个实例是用户刚启动的（前台进程），有资格把目标窗口拉到前台。
        // 记下返回值：false 说明被前台锁挡了，用户会看到「双击没反应」。
        var ok = Win32Native.SetForegroundWindow(hwnd);
        T($"已有实例，已激活它的窗口 hwnd={hwnd} foreground={ok}");
    }

    /// <summary>单实例互斥量句柄。放着不关 —— 进程退出时系统回收，手动关反而容易关早。</summary>
    private static IntPtr _instanceMutex;

    private static int _exitCode;
    private static string? _selfTestReport;
    private static bool _hitScan;

    /// <summary>
    /// 首帧是否已经画过（一次导航只有一次）。
    ///
    /// 首帧之后才推数据：早推（导航完成就推）会把首帧挤到注入后面，白等 120 ms。
    /// **第一帧之后的这次推送就是唯一的「首屏加载」** —— 2026-11-15 起不再有启动预热：
    /// 预热是为了把那 1.2 s 的构建藏到 WebView 启动后面，现在命中磁盘缓存只要几十毫秒，
    /// 藏的意义没了；而且预热写死 C 卷，用户停在 D 上时那份 C 是纯浪费。
    /// </summary>
    private static bool _firstPaintPending;

    /// <summary>
    /// 上一份首屏：缓存键 + 快照 id + JSON（约 1 MB）。
    ///
    /// 页面再来要数据时拿**键**比对（比比 id 稳：规则表、基线、快照表任何一样变了，键就不同），
    /// 一致就原样重推，连库都不用再开。只留一份 —— 能问「我现在显示的是哪一份」的
    /// 只可能是刚推过的这一份。
    /// </summary>
    private static (string Key, long Id, string Json)? _lastBoot;

    /// <summary>
    /// 一份首屏数据。<see cref="Part"/> 只在「现算」时有值（命中磁盘缓存时没有那棵树）——
    /// 宿主拿它塞进 <c>SnapPartCache</c>，页面展开目录 / 按主体再往下时才不用重跑 ViewBuilder。
    /// <see cref="Key"/> 是磁盘缓存的路径：页面再来要同一份时拿它比对，别再算一遍。
    /// </summary>
    private sealed record BootPayload(long Id, string Key, string? Json, Panz.Core.Store.SnapshotPart? Part);

    /// <summary>
    /// 启动耗时打点。从类型初始化开始计，误差几十毫秒级 —— 够判断瓶颈在哪一段，
    /// 不适合当精确基准。每次启动都写 <c>logs\app-*.log</c> 的 <c>timing</c> 行。
    /// </summary>
    private static readonly System.Diagnostics.Stopwatch Clock =
        System.Diagnostics.Stopwatch.StartNew();

    /// <summary>
    /// 上一条 <see cref="T"/> 的绝对时刻。用来算「这一步」花了多少 ——
    /// 注意是相邻两条之间的增量，不是某段自己的 Stopwatch。
    /// </summary>
    private static long _traceLastMs;

    /// <summary>
    /// 单步耗时到多少才值得落盘。200 ms 是个保守值：正常启动的每一步都是 0–3 ms，
    /// 真正慢的那步（WebView2 环境 400+、导航 1000+）一定过线。
    /// </summary>
    private const int TraceStageMs = 200;

    /// <summary>超过这个增量就当成「中间空闲」而不是「这一步慢」，不落盘。</summary>
    private const int TraceIdleMs = 120_000;

    /// <summary><c>--trace</c>：全量落盘。排查启动慢时用它，别去掉阈值改代码。</summary>
    private static bool _traceAll;

    /// <summary>
    /// 启动/扫描打点。
    ///
    /// **只把「这一步慢」的写进日志**（≥ <see cref="TraceStageMs"/>，或 <c>--trace</c> 全量）。
    /// 原因：一次启动 25 条、几乎全是 0–3 ms 的碎步，一天十几次启动就是几百行，而真正有用的
    /// 只有一条「哪一步花了多久」。控制台仍然全量输出 —— 从命令行跑的时候每一步都看得见，
    /// 只是不再往盘上堆。
    ///
    /// 落盘的那条带绝对时刻 + `本步 N ms`：绝对时刻让你一眼看出「到这一步为止总共多少」，
    /// 前面的小碎步即使没写进去也不影响判断。
    /// </summary>
    private static void T(string what)
    {
        var ms = Clock.ElapsedMilliseconds;
        var stage = ms - _traceLastMs;
        _traceLastMs = ms;

        Console.WriteLine($"[t] {ms,5} ms  {what}");

        if (_traceAll)
        {
            ErrorLog.Note("timing", $"{ms,5} ms  {what}");
            return;
        }

        // 空闲之后的第一条不算「这一步慢」，那种 10 分钟的增量会把日志带偏
        if (stage >= TraceStageMs && stage < TraceIdleMs)
            ErrorLog.Note("timing", $"{ms,5} ms  {what}  (本步 {stage} ms)");
    }

    /// <summary>
    /// 是否允许拉起提权 Helper。自动化（<c>--smoke</c>）一律关：UAC 对话框没人点，
    /// 会把无人值守的测试挂到超时，看起来像「扫描卡死」。
    /// </summary>
    private static bool _allowElevate = true;

    /// <summary>启动参数 <c>--no-fingerprint</c>：只看规则表 + 推导，不查出厂指纹库。</summary>
    private static bool _noFingerprint;

    [STAThread]
    private static int Main(string[] args)
    {
        // **真正的第一件事**：挡住 Git Bash 风格的路径。
        // `--db /c/Users/…` 会被解析成 C:\c\Users\…，`--data-dir /tmp/x` 会落在 C:\tmp\x，
        // 而 AppPaths.Use / Store.Open / ErrorLog 都会顺手把父目录建出来。
        // 必须在 Use 之前 —— 晚一步目录已经建好了，再报错也白报（2026-11-05 盘根丢过一个库）。
        var posix = PosixPathGuard.Find(args, Environment.GetEnvironmentVariable(AppPaths.EnvVar));
        if (posix is not null)
        {
            Console.Error.WriteLine(PosixPathGuard.Message(posix));
            return 2;
        }

        // 第二件事：定数据根。日志、原生库、设置、数据库、WebView2 缓存、概述
        // 全按它算，晚一步就会有东西写进正式目录。
        //
        // 测试用 --data-dir 或环境变量 PANZ_DATA_DIR 指到临时目录，正式数据一个字节都不碰。
        // 这条是踩过坑才补的：测试跑的是库副本，但 summaries 目录当时是写死的全局路径，
        // 于是「按测试库清孤儿概述」把正式库里刚生成的概述删了。
        var dataDirArg = OptionValue(args, "--data-dir");
        var smokeArg = OptionValue(args, "--smoke");

        // --smoke 也要满足这一条（AGENTS.md 第 2 条）：以前它只把**库**挪到 %TEMP%，日志 /
        // 证据 / 首屏缓存照旧写正式目录。缓存最要紧 —— 冒烟一轮写好几份新快照，
        // 「每种只留最近三份」的 GC 会把用户那几份挤掉，下次启动白重算一遍。
        /* --data-dir / --smoke 是「说了就得给值」的参数。写了却没值，最危险的是悄悄退到默认：
           用户以为数据落在临时目录，实际全写进正式库（AGENTS.md 第 2 条就是防这个）。
           宁可起不来，也不要写错地方。 */
        if (Array.Exists(args, static a => a == "--data-dir") && string.IsNullOrEmpty(dataDirArg))
        {
            Console.Error.WriteLine("--data-dir 后面缺少目录路径。");
            return 2;
        }
        if (Array.Exists(args, static a => a == "--smoke") && string.IsNullOrEmpty(smokeArg))
        {
            Console.Error.WriteLine("--smoke 后面缺少截图输出目录。");
            return 2;
        }

        // 截图目录同样不许相对路径：从仓库根跑 `--smoke out` 就是往源码目录里写几十张图
        // （2026-11-15 那次是值成了 `--data-dir`，同一类错，写错了落点都在仓库根）。
        if (!string.IsNullOrEmpty(smokeArg) && !Path.IsPathFullyQualified(smokeArg))
        {
            Console.Error.WriteLine($"--smoke 输出目录「{smokeArg}」不是绝对路径。写法：--smoke C:\\temp\\panz-shots");
            return 2;
        }

        if (string.IsNullOrEmpty(dataDirArg) && !string.IsNullOrEmpty(smokeArg))
            dataDirArg = Path.Combine(Path.GetTempPath(), "panz-smoke");

        // 值错了（开关名被当成路径、相对路径）宁可起不来：启动起来就是「数据写进了源码目录」。
        if (AppPaths.Use(dataDirArg) is { } dataDirError)
        {
            Console.Error.WriteLine(dataDirError);
            return 2;
        }

        // 升过 Format 之后旧版本目录不会再被读，但 Gc 只收当前目录 —— 不清就一直占着。
        // 每升一次版最多多留 34 MB（2026-11-17 实测 v1 留了 29 MB）。
        Panz.Core.Store.ViewCache.PruneOldVersions();

        // 排查开关：怀疑首屏跟真实数据对不上时先清一遍再看。缓存本来就是可丢的派生数据，
        // 删了只是下次启动多花一秒重算。
        if (args.Contains("--clear-cache", StringComparer.OrdinalIgnoreCase))
        {
            Panz.Core.Store.ViewCache.Clear();
            Console.WriteLine("[cache] 已清空派生视图缓存");
        }

        // 紧跟 T() 的落盘阈值走：不给 --trace 就只记慢的
        _traceAll = args.Contains("--trace", StringComparer.OrdinalIgnoreCase);

        // 日志保留 30 天，启动时扫一遍。放这么早是因为后面每一条 T() 都在写日志 ——
        // 先清掉过期的，再开始写。删不掉的文件（被占用）留着，下次启动再来。
        ErrorLog.Prune();

        // 记一份「本机客户端在哪、什么版本」。免安装版没有注册表项，外部工具（CLI / 脚本）
        // 只能靠这个文件找到 exe；安装版也一致走这条，省得两套判断。
        // 自动化（--smoke / --eval / --self-test）照写无害：同一个 exe，内容一样时不会重写。
        ClientInfo.Write();

        var selfTest = args.Contains("--self-test", StringComparer.OrdinalIgnoreCase);
        _hitScan = args.Contains("--hit-scan", StringComparer.OrdinalIgnoreCase);
        var dbPath = OptionValue(args, "--db");
        var smokeDir = smokeArg;
        var evalScript = OptionValue(args, "--eval");
        var scanRoot = OptionValue(args, "--scan-root");

        // 冒烟默认写自己的临时库：没传 --data-dir 时数据根就是 %TEMP%\panz-smoke，库落在
        // %TEMP%\panz-smoke\panz.db（跨轮复用，第二轮能验「已有数据」的路径）。
        // 传了 --data-dir 就用那个数据根下的库（AppPaths.Db），一套临时目录即全部隔离，
        // 不再往固定的 %TEMP%\panz-smoke 里写。显式传 --db 时仍以 --db 为准（排查问题偶尔需要）。
        if (smokeDir is not null && string.IsNullOrEmpty(dbPath))
            dbPath = DefaultDb();

        _allowElevate = smokeDir is null
            && !args.Contains("--no-elevate", StringComparer.OrdinalIgnoreCase);

        // 对照开关：不看指纹库，只靠规则表 + 推导。用来观察「没有出厂知识时推导能判多少」。
        // 不持久化到设置 —— 它是一次性的观察口径，不是用户偏好。
        // Helper 也要拿到：否则 App 按无指纹归属、Helper 按有指纹写库，结果会互相打架。
        _noFingerprint = args.Contains("--no-fingerprint", StringComparer.OrdinalIgnoreCase);

        // 单实例：第二个实例把已有窗口提到前台然后自己退出。
        // 自动化（--smoke / --self-test / --eval）不参与 —— 测试时机器上可能正开着客户端，
        // 被它挡住就永远跑不了回归（2026-11-02 实测：查界面文案时被自己的窗口挡了三次）。
        if (smokeDir is null && !selfTest && evalScript is null && !ClaimSingleInstance())
        {
            ActivateRunningInstance();
            return 0;
        }

        // 启动时重置 ctfmon（Platform/CtfmonReset.cs）2026-11-30 暂时撤下。
        // 根因与边界 2026-11-30 已查清（见 AppWindow.OnActivated 注释）：
        // 点过页面再切回的会话仍有一次固定成本，但「只杀 ctfmon」不是答案，这个类留作存档。
        //
        // 撤下的原因：那个做法是每次正常启动都 TerminateProcess 一次，没有任何门控。
        // 冷启动时 ctfmon 本来就在基线（私有堆 ~5 MB），根本没东西可归零；
        // 而连续开关时每轮都杀一遍，收益只有第一次。代价是输入法状态重置、
        // 正在组词的字断掉，对陌生用户还有「客户端在杀系统进程」的观感问题。
        //
        // 恢复办法：在上面单实例判定之后、WebViewHost 建 controller 之前，调
        //   CtfmonReset.TryReset("启动重置");
        // 原实现还在 CtfmonReset.cs。

        try
        {
            // Clock 从类型初始化算起，比进程启动晚一点点；这一段（EXE 加载 + AOT runtime 初始化）
            // 单独量一次，否则「启动慢」会全被算到宿主身上，其实是运行时先吃掉的。
            T("main 进入（进程启动→main = "
                + ((DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds)
                    .ToString("F0")
                + " ms，本行时间戳不含它）");

            WebViewHost.InitializeLoader();
            T("WebView2 loader 解压完成");

            // 两个「只看日志才知道」的口径，各留一行。
            //
            // 指纹关掉这件事 2026-11-04 排查花了一轮：页面看着完全正常，就是一堆目录判不出来，
            // 最后翻进程命令行才看到 --no-fingerprint。它是开发对照开关，不是用户偏好，
            // 但不该只存在于命令行里。
            if (_noFingerprint)
                ErrorLog.Note("rules", "启动参数 --no-fingerprint：出厂指纹条目不参与匹配（别名 / 类别关键词照常生效），只用规则表 + 推导");

            // 类别组名跟内置类别对不上的话，那一组关键词会静默退化成「其他」，
            // 再撞上「同一应用已固定类别」就整条候选被丢（OneDrive 就是这么丢的）。
            foreach (var warning in Panz.Core.Rules.Fingerprint.Fingerprints.RuleWarnings)
                ErrorLog.Note("rules", "WARN " + warning);

            // 原生库先于一切业务准备好。e_sqlite3.dll 不再内嵌：三宿主共用安装目录里
            // 一份旁挂 dll（exe 同目录），由 Core 的 SqliteNative 加载；缺这一步所有
            // SQLite 调用都会在第一次开连接时炸。
            SqliteNative.EnsureLoaded();
            var sqliteVersion = SqliteRuntime.Probe();
            Console.WriteLine($"sqlite = {sqliteVersion}");
            T("SQLite 原生库就绪");

            var runtime = WebViewHost.GetRuntimeVersion();
            if (runtime is null)
            {
                // 窗口还没建、界面画不出来，WinExe 又没有控制台 —— 不弹框的话
                // 用户看到的就是「双击没反应」。2026-11-16 分发前补的。
                // 自动化路径一律不弹：无人值守的 MessageBox 会把回归卡死。
                WriteSelfTest(selfTest, "FAIL: WebView2 Runtime not installed");
                ErrorLog.Note("startup", "WebView2 Runtime 未安装，退出（loader 就绪，缺的是运行时本体）");
                if (!selfTest && evalScript is null && smokeDir is null)
                    PromptWebView2Missing();
                return 2;
            }
            Console.WriteLine($"webview2 runtime = {runtime}");
            T("WebView2 Runtime 探测完成");

            // 版本够不够。Runtime 是 Evergreen 的、随 Edge 更新，所以用户机器上的版本
            // 分布很杂；低于门槛时 composition controller 那几个扩展接口拿不到，
            // 表现是标题栏拖不动窗口（而且会一路走到建 controller 才炸）。
            // 门槛的依据写在 WebViewHost.MinimumRuntime 上。
            switch (WebViewHost.CheckRuntime(runtime))
            {
                case WebViewHost.RuntimeCheck.Unparsed:
                    // 解析不了就放行。拦住一个其实能用的用户，代价是「完全打不开」；
                    // 放过去最坏是拖不动窗口。两边不对称，宁放不拦 —— 但必须留痕。
                    ErrorLog.Note("startup",
                        $"WebView2 Runtime 版本号无法解析（实际 {runtime} / 门槛 {WebViewHost.MinimumRuntime}），按通过处理");
                    break;

                case WebViewHost.RuntimeCheck.TooOld:
                    WriteSelfTest(selfTest, "FAIL: WebView2 Runtime too old");
                    ErrorLog.Note("startup",
                        $"WebView2 Runtime 版本过低（{runtime}，要求 {WebViewHost.MinimumRuntime} 或更高），退出");
                    if (!selfTest && evalScript is null && smokeDir is null)
                        PromptWebView2TooOld(runtime);
                    return 2;
            }

            // 环境创建不需要窗口句柄，先发出去，跟建窗口/Show 并行跑
            WebViewHost.Prewarm();

            // 首屏那份**不在这里算**（2026-11-15 去掉预热）：命中磁盘缓存是几十毫秒，
            // 藏到 WebView 启动后面已经没有意义，还会在用户停别的卷时白算一份 C。
            // 现在由第一帧之后的推送触发（见 HandleWebMessageAsync 的 painted 分支）。
            // 自检只验标题，不加载页面数据。
            _firstPaintPending = !selfTest;

            using var window = AppWindow.Create("Panz", 1360, 800);
            using var host = new WebViewHost();
            T("窗口创建完成");

            // 标题栏在页面上报真实档位之前（约 1 秒）就得先有个颜色。
            // 直接写死深色的话，浅色系统上会先闪一条黑边再变白 —— 默认档改成
            // auto 之后这条路径天天有人走，所以按设置算一次。
            AppWindow.SetDarkTitleBar(StartupDark());

            window.ClientResized += host.Resize;

            // 最大化状态变了要告诉页面，否则右上角那个按钮图标一直是「最大化」，
            // 点一下反而还原不了。发早了（WebView 还没起来）会抛，忽略即可。
            window.MaximizedChanged += maximized =>
            {
                try
                {
                    _ = host.ExecuteScriptAsync(
                        $"window.__dwWinState && window.__dwWinState({(maximized ? "true" : "false")})");
                }
                catch (Exception ex)
                {
                    ErrorLog.Report("window", ex);
                }
            };

            // 窗口**不在这里显示** —— 等 WebView 控制器就绪再 Show（见 RunAsync）。
            // 早 400ms 显示出来的是「什么都还没有」的客户区：小窗口时被忽略，
            // 最大化时就是整屏空白闪一下。

            // 测启动耗时用：到点自己关窗口，走的是正常退出路径（WebView2 会好好收尾）。
            // 拿 timeout / 任务管理器强杀来测，下一个实例会卡在环境创建上 —— 那种卡是测试伪影，
            // 别当成启动慢去优化。
            // 调试用：到点模拟「用户点了最大化」。自动化测窗口状态记忆（
            // 启动还原 → 最大化 → 关闭 → 下次该是最大化）需要这条，人肉点没法批量跑。
            var maximizeAfter = OptionValue(args, "--maximize-after");
            if (maximizeAfter is not null && int.TryParse(maximizeAfter, out var maxMs) && maxMs > 0)
            {
                var hwndMax = window.Handle;
                _ = Task.Delay(maxMs).ContinueWith(
                    _ => Win32Native.PostMessageW(hwndMax, Win32Native.WM_SYSCOMMAND,
                        (IntPtr)Win32Native.SC_MAXIMIZE, IntPtr.Zero),
                    TaskScheduler.Default);
            }

            var exitAfter = OptionValue(args, "--exit-after");
            if (exitAfter is not null && int.TryParse(exitAfter, out var closeMs) && closeMs > 0)
            {
                var hwnd = window.Handle;
                _ = Task.Delay(closeMs).ContinueWith(
                    _ => Win32Native.PostMessageW(hwnd, Win32Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero),
                    TaskScheduler.Default);
            }

            // 不 await：RunMessageLoop 必须立刻接管这条线程开始泵消息，
            // 而 WebView2 创建 controller 期间要靠这条消息泵才能推进。
            // 自检的判据保持只有标题一个锚点，别往里塞别的东西 —— 脚本按字面比对。
            // SQLite 的事上面 Probe() 已经验过，失败会在 catch 里变成 FAIL。
            _ = RunAsync(window, host, selfTest, dbPath, smokeDir, scanRoot, evalScript,
                OptionValue(args, "--exit-after") is not null);

            window.RunMessageLoop();
            return _exitCode;
        }
        catch (Exception ex)
        {
            ErrorLog.Report("main", ex);
            WriteSelfTest(selfTest, "FAIL: " + ex.Message);
            return 1;
        }
    }

    /// <summary>--eval 跑完不退（同时给了 --exit-after 时），留给脚本排的那些动作。</summary>
    private static bool _holdAfterEval;

    /// <summary>
    /// 启动这一刻该用深色还是浅色。窗口底色（WebView 首帧底色）和系统标题栏都靠它，
    /// 页面那边要等首帧跑完才能问，中间这段就是「按设置 + 系统偏好」先顶上。
    /// </summary>
    private static bool StartupDark() => SettingsStore.ThemeMode switch
    {
        "light" => false,
        "dark" => true,
        _ => SystemPrefersDark(),
    };

    private static async Task RunAsync(
        AppWindow window, WebViewHost host, bool selfTest,
        string? dbPath, string? smokeDir, string? scanRoot, string? evalScript, bool holdAfterEval)
    {
        _holdAfterEval = holdAfterEval;

        try
        {
            var (w, h) = window.ClientSize();
            await host.InitializeAsync(window.Handle, w, h, AppWindow.BaseColorFor(StartupDark()));
            Console.WriteLine($"webview init ok, client={w}x{h}");
            T("WebView2 环境 + controller 就绪");

            // 到这里 controller 已经建好、背景色也设完了，现在显示窗口才有意义。
            // 代价是「双击图标 → 窗口出现」晚了约 400ms，但那 400ms 里原本显示的是空白，
            // 最大化时就是整屏白 —— 晚出现比闪一下好。
            //
            // 2026-11-23 试过 ShowNoActivate + 延迟 600ms 抢前台（想错开 ctfmon 建输入上下文的
            // 瞬间），实测照样崩，已回滚。与启动时序无关 —— 当时就猜到「焦点交给 WebView」是关键，
            // 但位置错了两次（InitializeAsync 末尾、Show 之后立刻），2026-11-30 才对：
            // 焦点要在窗口**真正被激活之后**再要。InitializeAsync 末尾那次 MoveFocus
            // 发生在 Show 之前 —— 窗口隐藏时 Chromium 不建立文档焦点，等于空操作
            // （2026-11-29 实测：删掉那句，复现数据一分不变，就是因为它本来就没生效）。
            // 在 Show 之后立刻补一次也不行：那一刻激活还没发生，同样无效。
            // 挂到 WM_ACTIVATE 上、Post 出去、而且每次激活都做，才能压掉切回那一下。
            // （2026-12-01 换 composition 之后 ctfmon 已不涨，这一条现在只负责「页面拿到文档焦点」。）
            AppWindow.OnActivated(host.FocusContent);

            // composition（visual hosting）之后鼠标、光标、非客户区命中测试全归宿主，
            // 由 WebViewHost 接（2026-12-01）。
            AppWindow.SetInputTarget(host);

            window.Show();
            T("窗口已显示（WebView 已就绪，客户区不会空白）");

            // 窗口显示之后补一次「父窗口位置」通报。上面 InitializeAsync 建 controller 时
            // 窗口还在原位、还没 Show，visual hosting 拿到的位置是那一刻的；
            // Show 可能触发一次位置/尺寸变化，而那时 WM_MOVE 早于 SetInputTarget 就发出去了。
            host.ParentMoved(true);

            // 延迟自检：Chromium 那个输入窗口有没有被接管。承重的是它的窗口类名，
            // 而用户机器上的 WebView2 Runtime 是 Evergreen 的（版本因机器而异），
            // 所以这条判据必须落进日志，不能只靠「用户说候选框又错了」来发现。
            _ = WebViewHost.VerifyInputWindowAsync(window.Handle, WebViewHost.GetRuntimeVersion());

            if (selfTest)
            {
                // 居中这条得能验证，不能只看代码。四边留白应该两两相等（±1 像素取整误差）。
                var b = window.Bounds();
                var wa = new Win32Native.Rect();
                Win32Native.SystemParametersInfoW(Win32Native.SPI_GETWORKAREA, 0, ref wa, 0);
                Console.WriteLine($"window bounds = ({b.X},{b.Y}) {b.Width}x{b.Height}");
                Console.WriteLine($"work area     = ({wa.left},{wa.top}) {wa.right - wa.left}x{wa.bottom - wa.top}");
                Console.WriteLine(
                    $"margins       = L{b.X - wa.left} R{wa.right - (b.X + b.Width)} " +
                    $"T{b.Y - wa.top} B{wa.bottom - (b.Y + b.Height)}");

                // 标题栏跟随主题：设一遍再读回来。1 / 0 说明 DWM 真的收下了，
                // -1 / -2 说明这台机器不支持该属性（老系统），那时只能靠人眼看。
                AppWindow.SetDarkTitleBar(true);
                var darkFlag = AppWindow.ReadDarkTitleBar();
                AppWindow.SetDarkTitleBar(false);
                var lightFlag = AppWindow.ReadDarkTitleBar();
                AppWindow.SetDarkTitleBar(true);
                Console.WriteLine($"titlebar      = dark:{darkFlag} light:{lightFlag}");

                // 日志清理得能验证，不能只看代码。
                // ① 过期文件（2020-01-01）必须被删，今天的必须留着；
                // ② 单文件封顶：把上限临时调到 0，再写一条，文件不能再长大。
                var logDir = ErrorLog.Directory;
                var oldLog = Path.Combine(logDir, "app-20200101.log");
                var todayLog = Path.Combine(logDir, $"app-{DateTime.Now:yyyyMMdd}.log");
                System.IO.Directory.CreateDirectory(logDir);
                File.WriteAllText(oldLog, "过期日志，自检造的一次性文件");
                var pruned = ErrorLog.Prune();
                var oldGone = !File.Exists(oldLog);
                var todayKept = File.Exists(todayLog);
                Console.WriteLine($"log prune     = removed:{pruned} oldGone:{oldGone} todayKept:{todayKept}");

                var beforeCap = new FileInfo(todayLog).Exists ? new FileInfo(todayLog).Length : 0;
                var savedCap = ErrorLog.MaxBytesPerDay;
                ErrorLog.MaxBytesPerDay = 0;
                ErrorLog.Note("selftest", "这条不该被写进去");
                ErrorLog.MaxBytesPerDay = savedCap;
                var afterCap = new FileInfo(todayLog).Exists ? new FileInfo(todayLog).Length : 0;
                Console.WriteLine($"log cap       = before:{beforeCap} after:{afterCap} unchanged:{beforeCap == afterCap}");
            }

            // 消息桥必须在导航**之前**订阅：页面在自己的脚本里就会发第一条 painted
            // （首帧打点），订阅晚了那条消息直接丢，日志里就再也等不到「首帧绘制完成」。
            if (!selfTest)
            {
                host.WebMessageReceived += (_, json) => _ = HandleWebMessageAsync(host, json, dbPath);
            }

            var ok = await host.NavigateToStringAsync(
                selfTest ? SelfTestPage() : WithUiState(LoadEmbeddedPage("web/dashboard.html")),
                TimeSpan.FromSeconds(30));

            if (!ok)
            {
                // 受限环境（CI / agent 沙箱）里这是常态，不是产品 bug。不自动降级沙箱 ——
                // 关掉渲染进程沙箱是对安全边界的让步，不能由程序自己决定；
                // 把完整命令打出来，人 / agent 复制就能重跑。
                _exitCode = 1;
                PrintSandboxHint();
                WriteSelfTest(selfTest, "FAIL: navigation failed");
                return;
            }
            T("导航完成（HTML 已进去，JS 可执行）");

            // 首屏是静态总览，这里**不注入数据** —— 数据等页面发 action:'boot' 再来。
            if (!selfTest)
            {
                // 规则就位：保证 内置大类在库（幂等），库升到 005 也在这里发生。
                // 规则本身不预置 —— 新卷从空表起步，首扫全部目录进 pending 由 derive 补。
                try
                {
                    var dbFile = dbPath ?? DefaultDb();
                    EnsureDbExists(dbFile);
                    using var bootstrap = Store.Open(dbFile);
                    AppMapSeed.Initialize(bootstrap);
                }
                catch (Exception ex)
                {
                    ErrorLog.Report("appmap-bootstrap", ex);
                }

                await ApplyThemeAsync(host);
                await ApplyWindowStateAsync(host);
                T("主题下发完成（首屏不等数据）");
            }

            // 单点验证：跑一段 JS 就退。改一个小功能点时用它，别为了一个判据跑整套冒烟
            //   Panz.exe --eval "String(document.querySelectorAll('#rlRows tr').length)"
            // 等 1.6 s 是因为首屏数据要等页面第一帧的 painted 之后才注入（见 HandleWebMessageAsync）。
            if (evalScript is not null)
            {
                await Task.Delay(1600);
                // ExecuteScriptAsync 的返回标了可空（脚本可以返回 null）。这里统一成空串：
                // 控制台和日志两处都用它，空串比 "null" 更接近「什么都没返回」的事实。
                var evalResult = await host.ExecuteScriptAsync(evalScript) ?? "";
                Console.WriteLine($"[eval] {evalResult}");
                // 同时落日志：WinExe 没控制台时 stdout 是丢的，外部脚本拿不到。
                Core.Diagnostics.ErrorLog.Note("eval", evalResult);
                // 同时给了 --exit-after 就不自己退：让脚本里排的那些点击跑完，
                // 诊断信息（diag / stall）全进日志，靠 --exit-after 收窗。
                if (!_holdAfterEval)
                {
                    window.PostQuit();
                    return;
                }
                return;
            }

            // 冒烟：截图 → 真扫一遍 → 再截图 → 写报告。走完就退，不留窗口。
            if (smokeDir is not null)
            {
                await RunSmokeAsync(host, dbPath, smokeDir, scanRoot);
                return;
            }

            // 命中扫描（--hit-scan）：在客户区顶部逐点问 Chromium「这块算不算标题栏」，
            // 把返回 CAPTION 的点打出来。比从外面模拟鼠标可靠得多 —— 外部脚本的坐标
            // 要经过 DPI 虚拟化，错一点就落在内容区，看起来像「app-region 没生效」。
            if (_hitScan)
            {
                var (cw, chh) = AppWindow.CurrentClientSize();
                var hits = new List<string>();
                for (var sy = 0; sy < Math.Min(80, chh); sy += 4)
                {
                    for (var sx = 0; sx < cw; sx += 16)
                    {
                        if (host.NonClientRegion(sx, sy) == 2)
                            hits.Add($"{sx},{sy}");
                    }
                }
                Console.WriteLine($"[hit-scan] client={cw}x{chh} caption points = {hits.Count}");
                Console.WriteLine("[hit-scan] " + string.Join(" ", hits.Take(40)));
                _exitCode = hits.Count > 0 ? 0 : 1;
                window.PostQuit();
                return;
            }

            if (!selfTest)
                return;

            var title = (await host.ExecuteScriptAsync("document.title"))?.Trim('"');
            Console.WriteLine($"document.title = {title}");

            var passed = title == SelfTestTitle;
            _exitCode = passed ? 0 : 1;
            WriteSelfTest(selfTest, passed
                ? $"OK: title={title}"
                : $"FAIL: expected {SelfTestTitle}, got {title}");
        }
        catch (Exception ex)
        {
            ErrorLog.Report("startup", ex);
            _exitCode = 1;
            WriteSelfTest(selfTest, "FAIL: " + ex.Message);

            // Show 已经挪到 WebView 就绪之后了，这条失败路径上得补一次 ——
            // 否则窗口永远不出现，用户会以为程序压根没启动。
            window.Show();
        }
        finally
        {
            if (selfTest || smokeDir is not null)
                window.PostQuit();
        }
    }

    /// <summary>
    /// 全自动冒烟：注入视图 → 截图 → 跑一次真实扫描 + build → 再截图 → 写报告。
    ///
    /// 存在的理由：GUI 的正确性没法靠「编译通过」证明，人肉点又不可重复。
    /// 判据是 stats 里的 `ready` / `domRows` / `apps`，不是截图像素 —— 截图只是取证。
    /// </summary>
    /// <summary>
    /// 冒烟期间把用户的 settings.json 备份一份，结束时原样放回。
    ///
    /// 冒烟会拨「记住窗口状态」开关、做最大化/还原、最后还走一次正常关闭 ——
    /// 每一步都会写 settings.json。不还原的话，跑一次回归用户的主题/窗口位置就变了，
    /// 而且这种"被改掉"根本没人会注意到。
    /// </summary>
    private static string? BackupSettings()
    {
        try
        {
            var path = SettingsStore.FilePath();
            if (!File.Exists(path))
                return null;
            var bak = path + ".smokebak";
            File.Copy(path, bak, overwrite: true);
            return bak;
        }
        catch (Exception ex)
        {
            ErrorLog.Report("smoke-settings-backup", ex);
            return null;
        }
    }

    private static void RestoreSettings(string? backup)
    {
        if (backup is null)
            return;
        try
        {
            var path = backup.Substring(0, backup.Length - ".smokebak".Length);
            File.Copy(backup, path, overwrite: true);
            File.Delete(backup);
        }
        catch (Exception ex)
        {
            ErrorLog.Report("smoke-settings-restore", ex);
        }
    }


    /// <summary>
    /// 全自动冒烟：注入视图 → 截图 → 真扫一遍 → 点按钮再扫一遍 → 写报告。
    ///
    /// 存在的理由：GUI 的正确性没法靠「编译通过」证明，人肉点又不可重复。
    /// 判据是 stats 里的 `ready` / `domRows` / `apps`，不是截图像素 —— 截图只是取证。
    ///
    /// 这里只做编排和收尾，每个阶段一个 Smoke* 方法（见 SmokeCtx.RunAsync 的顺序）。
    /// 加判据 = 加一个方法 + 在 RunAsync 里插一行，别再往一个大方法里堆。
    /// </summary>
    private static async Task RunSmokeAsync(
        WebViewHost host, string? dbPath, string smokeDir, string? scanRoot)
    {
        var c = new SmokeCtx(host, dbPath ?? DefaultDb(), scanRoot ?? "C:" + (char)92, smokeDir);

        // 冒烟会拨「记住窗口状态」开关、做最大化/还原、最后还走一次正常关闭 ——
        // 每一步都会写 settings.json。不备份还原的话，跑一次回归就把用户的
        // 主题和窗口位置改掉了，而且这种改动没人会注意到。
        var settingsBackup = BackupSettings();

        try
        {
            await c.RunAsync();
        }
        catch (Exception ex)
        {
            ErrorLog.Report("smoke", ex);
            _exitCode = 1;
            c.Log("RESULT: FAIL");
            c.Log(ex.ToString());
        }
        finally
        {
            try
            {
                c.Flush();
                RestoreSettings(settingsBackup);
            }
            catch (Exception ex)
            {
                ErrorLog.Report("smoke-report", ex);
            }
        }
    }


    /// <summary>
    /// 冒烟的执行上下文：报告、分段计时、条件轮询。
    ///
    /// 判据分两种：**卡门**的走 <see cref="RequireAsync"/> / <see cref="RequireDbAsync"/> / <see cref="Fail"/>
    /// （不成立就改退出码，`RESULT: FAIL`），只管打印给人看的走 <see cref="Log"/>。
    /// 每段都记耗时，报告末尾给一张降序表 —— 改坏哪一段、慢在哪一段，一眼能看出来。
    /// </summary>
    private sealed class SmokeCtx
    {
        public readonly WebViewHost Host;
        public readonly string Db;
        public readonly string Root;
        public readonly string OutDir;

        /// <summary>跨段的基准值：规则条数 / 分类数由「规则页」段定，「暂存」「保存」段拿来比。</summary>
        public long RuleBase;
        public int CatBase;

        private readonly StringBuilder _report = new();
        private readonly List<(string Name, long Ms)> _phases = new();
        private readonly System.Diagnostics.Stopwatch _phase = new();
        private int _skips;
        private int _fails;

        public SmokeCtx(WebViewHost host, string db, string root, string outDir)
        {
            Host = host;
            Db = db;
            Root = root;
            OutDir = outDir;
        }

        public void Log(string line)
        {
            Console.WriteLine(line);
            _report.AppendLine(line);
        }

        /// <summary>
        /// 数据量不够、判据退化成恒真时调这个，别让它冒充「通过」。
        /// 冒烟库只有几条规则，「表头吸顶」「趋势同链」这类判据靠真实数据才成立。
        /// </summary>
        public void Skip(string what, string why)
        {
            _skips++;
            Log($"{what} = SKIP ({why})");
        }

        /// <summary>
        /// 判据不成立。与其它段的「打印出来给人看」不同，这一条**要改退出码**：
        /// 对账是发布门禁（`reconcile-gate.md` §5），红了就必须挡住交付，
        /// 不能靠人读 report.txt 才发现。SKIP 不进这里。
        /// </summary>
        public void Fail(string what, string why)
        {
            _fails++;
            Log($"{what} = FAIL  {why}");
        }

        public Task<string?> Js(string script) => Host.ExecuteScriptAsync(script);

        /// <summary>
        /// 轮询到条件成立。替代「先睡 900 ms 祈祷它画完」——
        /// 快的时候几十毫秒就走，条件不成立才吃满超时。
        /// 返回 false 表示超时：那是真失败，别当成功写进报告。
        /// </summary>
        public async Task<bool> WaitAsync(string js, Func<string?, bool> ok,
            int timeoutMs = 6000, int intervalMs = 60)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string? last = null;
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                last = await Host.ExecuteScriptAsync(js);
                if (ok(last))
                    return true;
                await Task.Delay(intervalMs);
            }

            // 超时要说清是哪条、最后看到什么值 —— 否则只能靠猜是「慢」还是「判据写错了」
            Log($"[wait]   超时 {timeoutMs} ms  {Clip(js)}  最后值={Clip(last)}");
            return false;
        }

        private static string Clip(string? s, int max = 80)
        {
            s ??= "<null>";
            s = s.Replace('\n', ' ').Replace('\r', ' ');
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }

        /// <summary>等某个 JS 表达式的返回值（去引号后）等于期望串。</summary>
        public Task<bool> WaitEqAsync(string js, string want, int timeoutMs = 6000)
            => WaitAsync(js, v => (v ?? string.Empty).Trim().Trim('"') == want, timeoutMs);

        /// <summary>等某个 JS 表达式的返回值包含某段文本（JS 返回的可能是带引号的 JSON）。</summary>
        public Task<bool> WaitHasAsync(string js, string needle, int timeoutMs = 6000)
            => WaitAsync(js, v => v is not null && v.Contains(needle), timeoutMs);

        /* ---- 会卡门的等待 ----
           超时只打一行 `[wait]` 的话，判据坏了照样 SMOKE_OK（2026-12-26 审计第 7 条）。
           关键阶段一律走下面这几个：等不到就 Fail（退出码 1），数据不足的走 Skip，不由这里代劳。 */
        public async Task<bool> RequireAsync(string what, string js, Func<string?, bool> ok,
            int timeoutMs = 6000, int intervalMs = 60)
        {
            if (await WaitAsync(js, ok, timeoutMs, intervalMs))
                return true;
            Fail(what, $"等待超时 {timeoutMs} ms，条件没成立");
            return false;
        }

        public Task<bool> RequireHasAsync(string what, string js, string needle, int timeoutMs = 6000)
            => RequireAsync(what, js, v => v is not null && v.Contains(needle), timeoutMs);

        public Task<bool> RequireEqAsync(string what, string js, string want, int timeoutMs = 6000)
            => RequireAsync(what, js, v => (v ?? string.Empty).Trim().Trim('"') == want, timeoutMs);

        /// <summary>等库里的状态成立；超时按判据不成立处理。</summary>
        public async Task<bool> RequireDbAsync(string what, Func<Store, bool> ok, int timeoutMs = 10000)
        {
            if (await WaitDbAsync(what, ok, timeoutMs))
                return true;
            Fail(what, $"等待落库超时 {timeoutMs} ms");
            return false;
        }

        /// <summary>
        /// 轮询到库里的状态满足条件。
        ///
        /// 页面点一下之后落库是宿主机异步做的（写规则 / 删快照都在消息处理里），
        /// 睡固定时长既慢又不可靠 —— 慢机器上睡不够，快机器上白等。
        /// 一切「点完查库」的判据都走这里。
        /// </summary>
        public async Task<bool> WaitDbAsync(string what, Func<Store, bool> ok, int timeoutMs = 10000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string note = "";
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    using var probe = Store.Open(Db);
                    if (ok(probe))
                        return true;
                    note = $"rules={probe.CountAppMapRules("C")} cats={probe.ReadAppMapCategories().Count}"
                        + $" pending={probe.CountPending()} snaps={probe.ListDoneSnapshotRoots().Count}";
                }
                catch (Exception ex)
                {
                    note = "ERR " + ex.Message;
                }
                await Task.Delay(100);
            }

            Log($"[waitdb] 超时 {timeoutMs} ms  {what}  最后值：{note}");
            return false;
        }

        private static string LogPath()
            => Path.Combine(AppPaths.Logs, $"app-{DateTime.Now:yyyyMMdd}.log");

        /// <summary>记下日志当前写到哪，后面只读这之后新增的。</summary>
        public long LogMark()
        {
            try
            {
                var p = LogPath();
                return File.Exists(p) ? new FileInfo(p).Length : 0L;
            }
            catch
            {
                return 0L;
            }
        }

        /// <summary>
        /// 读日志从 mark 之后的新增部分。
        ///
        /// 有些行为只在日志里留痕、界面上看不出来 —— 比如「跨卷互斥：第二条被拒」。
        /// 共享读打开，不挡 ErrorLog 继续写。
        /// </summary>
        public string LogTail(long mark)
        {
            try
            {
                var p = LogPath();
                if (!File.Exists(p))
                    return string.Empty;
                using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (mark > fs.Length)
                    mark = 0;
                fs.Seek(mark, SeekOrigin.Begin);
                using var sr = new StreamReader(fs);
                return sr.ReadToEnd();
            }
            catch
            {
                return string.Empty;
            }
        }

        public async Task Phase(string name, Func<SmokeCtx, Task> body)
        {
            _phase.Restart();
            try
            {
                await body(this);
            }
            finally
            {
                _phases.Add((name, _phase.ElapsedMilliseconds));
            }
        }

        public async Task RunAsync()
        {
            await Phase("首屏", SmokeFirstScreen);
            // 紧接首屏：页面已注入最新快照，四卡与三视图都有数据。
            // 放这里能在任何交互改动之前先验一遍渲染，后面的段再切视图也不会掩盖它。
            await Phase("对账", SmokeReconDom);
            await Phase("快照上限", SmokeSnapshotLimit);
            await Phase("总览底部", SmokeOverviewFooter);
            await Phase("一致性", SmokeConsistency);
            await Phase("返回滚动", SmokeBackScroll);
            await Phase("扫描弹框", SmokeScanDialog);
            // 宿主强制刷新（host.ReloadPage）后恢复 —— 不是用户 Ctrl+R：加速键按设计关着
            await Phase("宿主刷新", SmokeReload);
            await Phase("空态", SmokeEmptyVolume);
            await Phase("切卷视图", SmokeVolumeView);
            await Phase("快照面板", SmokeSnapshotPanel);
            await Phase("趋势口径", SmokeTrendScope);
            await Phase("样式", SmokeStyles);
            await Phase("全盘扫描", SmokeScan);
            await Phase("目录树", SmokeTree);
            await Phase("标题栏", SmokeTitlebar);
            await Phase("设置+浅色", SmokeTheme);
            await Phase("主题翻转", SmokeThemeFlip);
            await Phase("最大化", SmokeWindow);
            await Phase("高级弹层", SmokeAdvanced);
            await Phase("标题栏弹层互斥", SmokeMenuPanels);
            await Phase("扫描按钮链路", SmokeScanBridge);
            await Phase("复核确认", SmokeConfirm);
            await Phase("重算归属", SmokeReclassify);
            await Phase("规则页", SmokeRulesPage);
            await Phase("规则编辑", SmokeRuleEdit);
            await Phase("暂存", SmokeRuleStage);
            await Phase("保存删除", SmokeRuleSave);
            await Phase("分类", SmokeCategory);
            await Phase("待复核", SmokePending);
            await Phase("指纹库", SmokeFingerprint);
            await Phase("规则页盘符", SmokeRulesVolume);
            await Phase("切卷压力", SmokeSwitchStress);
            await Phase("返回导航", SmokeBackNav);

            _exitCode = _fails == 0 ? 0 : 1;
            Log(_fails == 0
                ? "RESULT: SMOKE_OK"
                : $"RESULT: FAIL ({_fails} 项判据不成立，见上方 FAIL 行)");
        }

        /// <summary>
        /// 落盘 report.txt。末段是分段耗时（按耗时降序），
        /// 这样「总时长变长」能立刻落到具体某一段，不用再猜。
        /// </summary>
        public void Flush()
        {
            var total = 0L;
            foreach (var p in _phases)
                total += p.Ms;

            _report.AppendLine();
            _report.AppendLine($"---- 分段耗时（合计 {total} ms，SKIP {_skips} 条）----");
            foreach (var p in System.Linq.Enumerable.OrderByDescending(_phases, x => x.Ms))
                _report.AppendLine($"{p.Ms,7} ms  {p.Name}");

            System.IO.Directory.CreateDirectory(OutDir);
            File.WriteAllText(Path.Combine(OutDir, "report.txt"), _report.ToString(),
                new UTF8Encoding(false));
        }
    }


    /// <summary>
    /// 首屏：裁快照 → 等 ready → 第一张截图
    /// </summary>
    private static async Task SmokeFirstScreen(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        var root = c.Root;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        Directory.CreateDirectory(smokeDir);
        Log($"db      = {db} (exists={File.Exists(db)})");
        Log($"root    = {root}");

        // 冒烟库跨轮复用，先收到上限。裁的是「更早的」，最新那份永远留着 ——
        // 首屏那几条判据要靠它。
        try
        {
            using var probe = Store.Open(db);
            var pruned = probe.PruneSnapshots(SmokeSnapshotCap);
            Log($"prune    = 删掉 {pruned} 份旧快照，剩 {probe.ListDoneSnapshotRoots().Count} 份"
                + $"（上限 {SmokeSnapshotCap}）");
        }
        catch (Exception ex)
        {
            Log($"prune FAILED: {ex.Message}");
        }

        // 冒烟库跨轮复用，上一轮中途失败会把这些「只在冒烟里存在」的东西留下。
        // 不清掉的话本轮基准值（规则条数 / 分类数）就带着上一轮的脏数据，
        // 「加一个 → 落库 → 删掉」那组判据永远对不上 —— 实测 catStage 出现过 16→16。
        try
        {
            using var clean = Store.Open(db);
            var bslash = (char)92;
            clean.DeleteAppMapRule("C", "c:" + bslash + "panzsmoke" + bslash + "testrule", false);
            clean.DeleteAppMapRule("C", "c:" + bslash + "panzsmoke" + bslash + "pendprobe", false);
            // 「规则编辑」段在空库上塞的两条示例规则（c:////_smoke////seed-1 / seed-2）。
            // 以前只塞不清，一轮轮攒下来每个临时库都拖着它们（2026-12-26 审计第 12 条）。
            clean.DeleteAppMapRule("C", "c:////_smoke////seed-1", false);
            clean.DeleteAppMapRule("C", "c:////_smoke////seed-2", false);
            clean.DeleteAppMapCategory("冒烟分类");
            // 「待复核」段自造的那条 pending：中途失败会留在库里（确认成功后宿主本来就删了）。
            clean.DeletePendingByPathInTransaction(null, "C:" + bslash + "PanzSmoke" + bslash + "PendProbe");
        }
        catch (Exception ex)
        {
            Log($"cleanup FAILED: {ex.Message}");
        }

        // 等首屏数据：**轮询到 ready 为止**，别拿固定等待当判据。
        // 缓存命中时 0.8 s 就画完；冷启动（刚扫完 / 清了缓存）要在首帧之后现建，实测 2.9 s。
        // 差别只来自「有没有缓存」，不是「坏没坏」—— 所以判据是「最终 ready」，
        // 等了多久写进报告备查。
        // 空库（首轮用法：--data-dir 指向全新目录）没有 latest，__dwStats().ready 永远 false：
        // 这时等的是 __dwBoot 的空态分支真的跑过（__dwBootSeen=true，页面露出空态，2026-12-26）。
        var wait = System.Diagnostics.Stopwatch.StartNew();
        bool emptyDb;
        using (var probe = Store.Open(db))
            emptyDb = probe.ListDoneSnapshotRoots().Count == 0;
        // 首屏没 ready 后面每一步都是在空壳上点，直接卡门（超时 8 s 比实测 2.9 s 宽三倍）
        var gotReady = emptyDb
            ? await c.RequireAsync("firstScreenEmptyBoot", "String(window.__dwBootSeen===true)",
                v => v?.Contains("true") == true, 8000, 100)
            : await c.RequireAsync("firstScreenReady", "__dwStats()",
                v => v?.Contains("\"ready\":true") == true, 8000, 100);
        await Task.Delay(300);      // 字体与布局要一帧
        var shot1 = Path.Combine(smokeDir, "01-initial.png");
        await host.CapturePreviewAsync(shot1);
        Log($"shot1   = {shot1} ({new FileInfo(shot1).Length} B)");
        Log($"stats1  = {await StatsAsync(host)}  (等首屏 {wait.ElapsedMilliseconds} ms"
            + $" {(emptyDb ? "空库首屏 __dwBootSeen" : "ready")}={gotReady})");
    }


    /// <summary>
    /// 导航失败时打一条能直接复制的解法。
    ///
    /// 受限环境（CI / agent 沙箱）里，Chromium 的渲染进程沙箱和宿主的作业对象冲突：
    /// 进程照常起来、`paint erase` 正常、`input window ok` 正常，**只有页面不渲染** ——
    /// 窗口一片深色、导航直接失败。很容易被误判成「启动慢」或「新 exe 卡死」（我误判过两次）。
    ///
    /// **不自动带 `--no-sandbox` 重跑**：关掉渲染进程沙箱是对安全边界的让步，不该由程序
    /// 自己决定（2026-12-14 用户定）。这里只把完整命令打出来，复制就能重跑。
    /// </summary>
    private static void PrintSandboxHint()
    {
        var exe = Environment.ProcessPath ?? "Panz.exe";
        var cmd = string.Join(' ', Environment.GetCommandLineArgs().Skip(1).Select(
            a => a.Length == 0 || a.Contains(' ') || a.Contains('\t') ? "\"" + a + "\"" : a));

        Console.WriteLine();
        Console.WriteLine("[sandbox] 导航失败：渲染进程没起来，页面不会渲染。");
        Console.WriteLine("[sandbox] 受限环境（CI / agent 沙箱）里这是常态。带上这个变量重跑：");
        Console.WriteLine();
        Console.WriteLine($"  WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=\"--no-sandbox\" \"{exe}\" {cmd}");
        Console.WriteLine();
        Console.WriteLine("[sandbox] 判据：带上之后 --self-test 应输出 OK: title=PANZ_SELFTEST_OK。");
        Console.WriteLine("[sandbox] 它只用于界面验证，不进发布脚本、不改默认启动。");
        Console.WriteLine();
        ErrorLog.Note("sandbox-hint", "navigation failed; printed --no-sandbox hint");
    }

    /// <summary>
    /// 对账门禁：三个视图第一层的 `data-bytes` 求和必须相等，四张卡之和必须等于「已用」。
    ///
    /// **只读 `data-bytes`，不读显示文本。** 行上显示的是 `toFixed(2) + ' GB'`，
    /// 最小刻度 10.7 MB；93 行累加实测差 8.5~14.3 MB，读文本的判据一上线就是假红。
    /// 来由与边界（MAX_ROWS / 老快照缺摘要）见 `.workbuddy/requirements/2026-12-14-reconcile-gate.md`。
    ///
    /// 这条判据会改退出码（`Fail`），不是「打印给人看」那一类：它是发布门禁。
    /// </summary>
    private static async Task SmokeReconDom(SmokeCtx c)
    {
        var host = c.Host;
        var js = """
            (function(){
              function topSum(){
                var rows=document.querySelectorAll('#exploreBox .tree-row'),n=0,sum=0,bad=0;
                for(var i=0;i<rows.length;i++){
                  if(rows[i].getAttribute('data-depth')!=='0')continue;
                  n++;
                  var v=rows[i].getAttribute('data-bytes');
                  if(v===null){bad++;continue;}
                  sum+=Number(v);
                }
                return {n:n,sum:sum,bad:bad};
              }
              var o={},keys=['apps','cats','tree'];
              for(var k=0;k<keys.length;k++){
                var btn=document.querySelector('#modeTabs button[data-mode="'+keys[k]+'"]');
                if(!btn){o[keys[k]]={n:-1,sum:-1,bad:-1};continue;}
                btn.click();
                o[keys[k]]=topSum();
              }
              var back=document.querySelector('#modeTabs button[data-mode="apps"]');
              if(back)back.click();
              var cards=document.querySelectorAll('#cards .card'),cn=0,cs=0;
              for(var i=0;i<cards.length;i++){
                var cv=cards[i].getAttribute('data-bytes');
                if(cv===null)continue;
                cn++;cs+=Number(cv);
              }
              var u=document.querySelector('#snapTxt u[data-bytes]');
              var used=u?Number(u.getAttribute('data-bytes')):-1;
              var a=o.apps,cc=o.cats,t=o.tree;
              var det='apps='+a.n+'/'+a.sum+' cats='+cc.n+'/'+cc.sum
                    +' tree='+t.n+'/'+t.sum+' cards='+cn+'/'+cs+' used='+used;
              if(a.n<=0||cc.n<=0||t.n!==1) return 'SKIP|第一层没渲染出来 '+det;
              if(a.n>800||cc.n>800) return 'SKIP|行数超渲染上限 '+det;
              if(a.bad||cc.bad||t.bad) return 'FAIL|有行缺 data-bytes '+det;
              if(a.sum!==cc.sum||a.sum!==t.sum) return 'FAIL|三视图求和不相等 '+det;
              if(cn!==4) return 'FAIL|四卡数量不对 '+det;
              if(used>0&&cs!==used) return 'FAIL|四卡之和≠已用 '+det;
              return 'OK|'+det;
            })()
            """;

        var raw = (await host.ExecuteScriptAsync(js) ?? string.Empty).Trim().Trim('"');
        // 退出视图切换后把滚动/模式恢复成默认，后面的段按「按主体」走
        if (raw.StartsWith("FAIL|", StringComparison.Ordinal))
            c.Fail("reconDom", raw[5..]);
        else if (raw.StartsWith("SKIP|", StringComparison.Ordinal))
            c.Skip("reconDom", raw[5..]);
        else if (raw.StartsWith("OK|", StringComparison.Ordinal))
            c.Log($"reconDom = OK  {raw[3..]}");
        else
            c.Fail("reconDom", $"返回值无法判读：{raw}");
    }

    /// <summary>
    /// 设置面板：历史快照上限三态（立即删 / 下次删 / 不限）
    /// </summary>
    private static async Task SmokeSnapshotLimit(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        // ---- 设置：历史快照上限（改小到会删时必须先问）----
        int snapBeforeCut;
        using (var probe = Store.Open(db))
            snapBeforeCut = probe.ListDoneSnapshotRoots().Count;

        await c.Js("document.getElementById('menuSettings').click()");
        await c.RequireHasAsync("snapLimitSettingsOpen",
            "String(!document.getElementById('settingsMask').hidden)", "true", 4000);
        Log($"snapOpen   = limit={await c.Js("document.getElementById('snapLimit').value")}"
            + $" desc=\"{await c.Js("document.getElementById('snapDesc').textContent")}\"");

        // 改小到会删才有确认框。空库首轮 / 只有 1 份时没有可改小的目标，整段跳过（不伪造「会删」）。
        if (snapBeforeCut < 2)
        {
            await c.Js("document.getElementById('setClose').click()");
            await c.RequireHasAsync("snapLimitSettingsClose",
                "String(!document.getElementById('settingsMask').hidden)", "false", 4000);
            c.Skip("snapLimit", $"库里只有 {snapBeforeCut} 份快照（空库首轮），没有「改小到会删」的目标，上限三段无从验");
            return;
        }
        // 目标档：库里有 ≥4 份时取 3（与历史行为一致），否则取 当前-1（保证确实会删）。
        var cutTo = Math.Min(3, snapBeforeCut - 1);
        var laterTo = Math.Max(1, cutTo - 1);

        await c.Js(
            "(function(){var i=document.getElementById('snapLimit');i.value='" + cutTo + "';"
            + "i.dispatchEvent(new Event('change'));return 'ok';})()");
        // 弹框是同步渲染的，等它出现就行 —— 原来睡 500 ms 是在赌
        await c.RequireHasAsync("limitAskOpen",
            "String(!document.getElementById('limitMask').hidden)", "true", 4000);
        Log($"limitAsk   = hidden={await c.Js("String(document.getElementById('limitMask').hidden)")}"
            + $" lead=\"{await c.Js("document.getElementById('limLead').textContent")}\""
            + $" sub=\"{await c.Js("document.getElementById('limSub').textContent")}\""
            + $"  (expect false / 上限改成 {cutTo} 份 / 会删掉 N 份)");

        var shotLimit = Path.Combine(smokeDir, "19-limit-confirm.png");
        await c.Host.CapturePreviewAsync(shotLimit);
        Log($"shot19  = {shotLimit} ({new FileInfo(shotLimit).Length} B)");

        // 立即删除：删快照是宿主做的，等库真的落到上限（原来死等 1.8 s）
        await c.Js("document.getElementById('limNow').click()");
        await c.RequireDbAsync("snapPruneTo3", p => p.ListDoneSnapshotRoots().Count <= cutTo, 20000);
        int snapAfterCut;
        using (var probe = Store.Open(db))
            snapAfterCut = probe.ListDoneSnapshotRoots().Count;
        Log($"snapCut    = db={snapBeforeCut}→{snapAfterCut}"
            + $"  (expect {cutTo}：上限改到 {cutTo} 就该剩 {cutTo})"
            + $"  desc=\"{await c.Js("document.getElementById('snapDesc').textContent")}\"");

        var shotSettings = Path.Combine(smokeDir, "18-snapshot-limit.png");
        await c.Host.CapturePreviewAsync(shotSettings);
        Log($"shot18  = {shotSettings} ({new FileInfo(shotSettings).Length} B)");

        // 下次扫描再删：设置存下来，但一份都不删
        await c.Js(
            "(function(){var i=document.getElementById('snapLimit');i.value='" + laterTo + "';"
            + "i.dispatchEvent(new Event('change'));return 'ok';})()");
        await c.RequireHasAsync("limitAsk2Open", "String(!document.getElementById('limitMask').hidden)", "true", 4000);
        await c.Js("document.getElementById('limLater').click()");
        await c.RequireHasAsync("snapLimitLaterDesc", "document.getElementById('snapDesc').textContent", "下次扫描", 6000);
        int snapDeferred;
        using (var probe = Store.Open(db))
            snapDeferred = probe.ListDoneSnapshotRoots().Count;
        Log($"snapLater  = db={snapAfterCut}→{snapDeferred}  (expect 不变)  desc=\"{await c.Js(
            "document.getElementById('snapDesc').textContent")}\"");
        if (snapDeferred != snapAfterCut)
            c.Fail("snapLater", $"「下次扫描再删」不该立刻删：{snapAfterCut}→{snapDeferred}");

        Log($"limitAsk2  = hidden={await c.Js("String(document.getElementById('limitMask').hidden)")}"
            + "  (expect true：点了「下次扫描再删」后确认框已关)");

        // 改回「不限」：不弹窗、不删
        await c.Js(
            "(function(){var i=document.getElementById('snapLimit');i.value='0';"
            + "i.dispatchEvent(new Event('change'));return 'ok';})()");
        await c.RequireHasAsync("snapLimitUnlimitedDesc", "document.getElementById('snapDesc').textContent", "不限", 6000);
        int snapReset;
        using (var probe = Store.Open(db))
            snapReset = probe.ListDoneSnapshotRoots().Count;
        Log($"snapReset  = db={snapDeferred}→{snapReset}  (expect 不变)  desc=\"{await c.Js(
            "document.getElementById('snapDesc').textContent")}\"");
        if (snapReset != snapDeferred)
            c.Fail("snapReset", $"改回不限不该删快照：{snapDeferred}→{snapReset}");
        await c.Js("document.getElementById('setClose').click()");
        await c.RequireHasAsync("snapLimitSettingsClose",
            "String(!document.getElementById('settingsMask').hidden)", "false", 4000);
    }


    /// <summary>
    /// 总览页底部：卷容量表 + 盘符介质色
    /// </summary>
    private static async Task SmokeOverviewFooter(SmokeCtx c)
    {
        var host = c.Host;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        // 总览页底部：各卷容量 / 介质 / 文件数 / 扫描耗时那张表
        // 滚动落在内容容器上（body 不再滚）
        await host.ExecuteScriptAsync(
            "document.getElementById('viewOverview').scrollTop = 99999");
        await Task.Delay(150);      // 一帧：滚动是同步的，等的是重绘
        var shotOv = Path.Combine(smokeDir, "01a-overview-bottom.png");
        await host.CapturePreviewAsync(shotOv);
        Log($"shot1a  = {shotOv} ({new FileInfo(shotOv).Length} B)");
        Log($"volumes = {await host.ExecuteScriptAsync(
            "(window.DW_VOLUMES||[]).map(function(v){return v.letter+':'+(v.label||'')+' files='+v.files;}).join(' | ')")}");
        // 盘符上的介质色：首屏那排是 PLACEHOLDER 兜的（没 bus，一律灰点），
        // 真数据下来后必须就地重刷圆点 —— 只在结构重建时刷的话它就一直是灰的。
        Log($"dotTier = {await host.ExecuteScriptAsync(
            "(function(){var ps=document.querySelectorAll('#volSwitch .vol-pill');"
            + "var out=[];for(var i=0;i<ps.length;i++){var d=ps[i].querySelector('.vp-dot');"
            + "if(d)out.push(ps[i].dataset.vol+'='+d.className.replace('vp-dot ',''));}"
            + "return out.join(' ');})()")}"
            + "  (expect 每格都不是 ext：C/D=nvme E=ssd F=hdd)");
    }


    /// <summary>
    /// 三条一致性判据：快照列表 / 同链基线区间（概述角标） / 目录树根行对卡片
    /// </summary>
    private static async Task SmokeConsistency(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        var root = c.Root;
        void Log(string line) => c.Log(line);

        // 快照列表必须等于「库里该卷全部 done 快照」。
        // 以前列表拿趋势点（series）当数据源，而 series 为了折线好看剔掉了没落
        // used/avail 的老快照 —— 8 份只列出 4 份，用户看到的就是「列表跟库里对不上」。
        //
        // 选择器带 [data-idx]：列表按权限分组后，每组前面多一行 tr.grp（组头），
        // 不带属性筛会把组头数进去，判据就永远比库里多 2。
        //
        // 库端按**卷**统计（C: 前缀），不是精确的 "C:\"：冒烟会扫 C:\Windows\Fonts 验消息桥，
        // 那份快照的 root 是子目录，精确匹配会漏掉它 —— 页面按卷显示，两边就对不上。
        int doneRows;
        using (var probe = Store.Open(db))
            doneRows = probe.ListDoneSnapshotRoots()
                .Count(r => r.Root.StartsWith("C:", StringComparison.OrdinalIgnoreCase));
        Log($"snapList   = rows={await host.ExecuteScriptAsync(
            "String(document.querySelectorAll('#snapMenu tbody tr[data-idx]').length)")}"
            + $" grp={await host.ExecuteScriptAsync(
                "String(document.querySelectorAll('#snapMenu tbody tr.grp').length)")}"
            + $" db={doneRows}"
            + "  (expect rows>=db：那个 bug 是**少列**；多出的行是「当前快照」占位，不算错)");
        await host.ExecuteScriptAsync("document.body.scrollTop = 0");
        await Task.Delay(100);

        // 趋势口径那条判据原来查 `#rangeFromList button` —— 区间下拉 2026 年已删，
        // 选择器永远命中 0 个，「越界=0」恒真（2026-12-26 审计第 4 条）。
        // 现在唯一按「同口径 + 更早」筛快照的地方是快照面板的对比下拉（#cmpMenu），
        // 那条判据挪到「快照面板」段去量（`SmokeSnapshotPanel` 里的 cmpList 检查），
        // 这里只把当前快照的口径打出来备查。
        Log($"trendScope = {await host.ExecuteScriptAsync(
            "(function(){var ss=window.DASH_DATA.snaps||[],m={};"
            + "for(var i=0;i<ss.length;i++){var k=ss[i].m||'(空)';m[k]=(m[k]||0)+1;}"
            + "var out=[];for(var k in m){out.push(k+'='+m[k]);}"
            + "return '快照口径分布 '+(out.join(' ')||'无')+'（筛快照的判据移到「快照面板」段的 cmpMenu 行）';})()")}");

        // 概述角标（#sumTag）显示的「起点 → 终点」必须是**同链**上一份 → 当前这份
        // （同 root/mode；engine 不参与，引擎升级不切断历史，2026-12-07）。
        // 原先查 #viewVolume .card 里「卷级变化」那张卡的时间区间 —— 那张卡 2026-11-17 已删
        // （dashboard.html renderCards 注释），脚本永远取不到卡、打印空串（2026-12-26 残留修复）。
        // 现在按 snaps（当前 = meta.latestId，上一条 = 同口径里更早且最近的一份）算期望区间，
        // 与 #sumTag 比；没有上一条（链头）时 #sumTag 只显示终点，同样能验。
        // 对不上说明概述/差异用的基线与「同链上一份」不一致 —— 跨口径时卷级变化与目录树变化
        // 会落在两个不同时间区间上，数字看着像账其实是错位。
        var diffChainScript = """
            (function(){
              var d=window.DASH_DATA||{},ss=d.snaps||[],meta=d.meta||{};
              if(!ss.length){return 'no-snap';}
              var latestId=Number(meta.latestId)||0,cur=null,i,j;
              for(i=0;i<ss.length;i++){if(Number(ss[i].i)===latestId){cur=ss[i];break;}}
              if(!cur){return 'no-snap';}
              var prev=null;
              for(j=0;j<ss.length;j++){var s=ss[j];
                if(Number(s.i)===Number(cur.i)||s.m!==cur.m||s.t>=cur.t){continue;}
                if(!prev||s.t>prev.t){prev=s;}}
              var p2=function(n){return n<10?'0'+n:''+n;};
              var fmt=function(iso){var t=new Date(iso);
                return t.getFullYear()+'-'+p2(t.getMonth()+1)+'-'+p2(t.getDate())
                       +' '+p2(t.getHours())+':'+p2(t.getMinutes());};
              var want=prev?(fmt(prev.t)+' → '+fmt(cur.t)):fmt(cur.t);
              var tag=document.getElementById('sumTag');
              var got=tag?String(tag.textContent||'').trim():'';
              return 'mode='+cur.m+' 链头='+(prev?'否':'是')+' 角标='+got+' 期望='+want
                +' '+(got===want?'一致':'**对不上**');
            })()
            """;
        var diffChain = await host.ExecuteScriptAsync(diffChainScript);
        if (diffChain is null)
            c.Fail("diffChain", "脚本无返回");
        else if (diffChain.Contains("no-snap"))
            c.Skip("diffChain", "当前卷没有可比对的快照");
        else if (diffChain.Contains("**对不上**"))
            c.Fail("diffChain", $"概述角标区间与同链上一份不一致：{diffChain.Trim('"')}");
        else
            Log($"diffChain  = {diffChain}  (expect 角标=同链区间)");

        // 「按目录」的 C:\ 根行必须等于「目录树合计」卡片 —— 两个数来自同一份数据
        // （卡片 = Σ 自身占用，行 = 根的 alloc）。对不上就是有人又做了一次 alloc − link：
        // 2026-10-31 实测卡片 102.11 GB、行 87.63 GB，差 14.48 GB 正好等于硬链接量。
        //
        // 原先直接取 #exploreBox 里第一条 .tree-row[data-path] 当 C:\ 根行、拿整张卡片的
        // textContent 读值 —— 2026-12-26 实测：默认按主体视图时第一条是 app:0（Windows 系统组件），
        // 卡片带「?」按钮导致 textContent 以 '?' 开头，两边都对不上。现在先切到「目录」视图
        // 找 data-path 恰为盘符根（C:\）的行，卡片主值取 .v 去掉 .dl / small 后的文字，
        // 再比数字文本与 data-bytes；验完切回原视图。
        var treeVsCardScript = """
            (function(){
              var prevTab=document.querySelector('#modeTabs .tab.on');
              var prevKey=prevTab?String(prevTab.getAttribute('data-mode')||''):'';
              var tab=document.querySelector('#modeTabs [data-mode="tree"]');
              if(!tab){return 'no-tab';}
              tab.click();
              var root=null,rs=document.querySelectorAll('#exploreBox .tree-row');
              for(var i=0;i<rs.length;i++){
                var dp=String(rs[i].getAttribute('data-path')||'');
                if(/^[A-Za-z]:\\$/.test(dp)){root=rs[i];break;}
              }
              var card=null,cs=document.querySelectorAll('#viewVolume .card');
              for(var j=0;j<cs.length;j++){
                var k=cs[j].querySelector('.k');
                if(k&&k.textContent==='目录树合计'){card=cs[j];break;}
              }
              var out='';
              if(!card){out='no-card';}
              else if(!root){out='no-root';}
              else {
                var v=card.querySelector('.v').cloneNode(true);
                var dl=v.querySelector('.dl'); if(dl){dl.remove();}
                var sm=v.querySelector('small'); if(sm){sm.remove();}
                var cv=v.textContent.trim();
                var rv=root.children[2].textContent.trim();
                var cb=card.getAttribute('data-bytes'),rb=root.getAttribute('data-bytes');
                out='卡片='+cv+' 根='+rv+' bytes='+cb+'/'+rb
                  +' '+(cv&&cv===rv&&cb&&cb===rb?'一致':'**对不上**');
              }
              if(prevKey){
                var back=document.querySelector('#modeTabs [data-mode="'+prevKey+'"]');
                if(back){back.click();}
              }
              return out;
            })()
            """;
        var treeVsCard = await host.ExecuteScriptAsync(treeVsCardScript);
        if (treeVsCard is null)
            c.Fail("treeVsCard", "脚本无返回");
        else if (treeVsCard.Contains("no-card"))
            c.Skip("treeVsCard", "当前没有「目录树合计」卡片（没有占用数据）");
        else if (treeVsCard.Contains("no-root") || treeVsCard.Contains("no-tab"))
            c.Skip("treeVsCard", "目录树根行/目录视图入口不可用");
        else if (treeVsCard.Contains("**对不上**"))
            c.Fail("treeVsCard", $"目录树根行与卡片不一致：{treeVsCard.Trim('"')}");
        else
            Log($"treeVsCard = {treeVsCard}  (expect 一致)");
    }


    /// <summary>
    /// 从规则页返回要停在原处
    /// </summary>
    private static async Task SmokeBackScroll(SmokeCtx c)
    {
        var host = c.Host;
        void Log(string line) => c.Log(line);

        // 从规则页返回要停在原处。__dwChrome 里原来无条件 resetScroll()，
        // 返回时先把 hidden 切回去再归零，人就永远回到顶部。
        // 容器 display:none 期间读 scrollTop 是 0（值本身还在），所以必须在切走之前抓。
        var backScrollScript = """
            (function(){
              document.querySelector('.vol-pill[data-vol="C"]').click();
              var sc=document.querySelector('#viewVolume .vol-scroll');
              if(!sc){return 'no-scroll';}
              var avail=sc.scrollHeight-sc.clientHeight;
              if(avail<60){return 'skip(不可滚 '+avail+'px)';}
              var want=Math.min(600,avail);
              sc.scrollTop=want;
              var before=sc.scrollTop;
              window.__dwRememberView(); window.__dwOpenRules(); window.__dwBackFromRules();
              var kept=sc.scrollTop;
              return 'before='+before+' after='+kept+' '+(kept===before?'保持':'**丢位置**');
            })()
            """;
        Log($"backScroll = {await host.ExecuteScriptAsync(backScrollScript)}  (expect 保持)");
    }


    /// <summary>
    /// 扫描按钮的二选一弹框（总览页不显示扫描按钮）
    /// </summary>
    /// <summary>
    /// 扫描按钮的显隐 / 文案 + 扫描确认弹框（管理员 / 普通二选一）
    ///
    /// 旧判据「总览页隐藏扫描按钮」在 2026-11-17 之后就不成立了（`syncScanBtn` 恒 `hidden=false`），
    /// 那条 `onOverview` 让报告每轮都恒打印「不对」（2026-12-26 审计第 2 条）。
    /// 现在的判据是真实行为：**两个视图都显示**、文案跟着盘符走、弹框默认档与选项数。
    /// </summary>
    private static async Task SmokeScanDialog(SmokeCtx c)
    {
        var host = c.Host;
        void Log(string line) => c.Log(line);

        // 总览页：按钮必须显示，且文案跟着选中的卷卡片变（卡片点一下 → syncScanBtn(盘符)）
        var overview = ParseJsJson(await host.ExecuteScriptAsync(
            "(function(){var ov=document.querySelector('.vol-pill[data-vol=\"\"]');"
            + "var btn=document.getElementById('scanBtn');"
            + "if(!ov||!btn){return JSON.stringify({dom:false});}"
            + "ov.click();"
            + "var r={dom:true,shown:!btn.hidden,text:String(btn.textContent||'').trim(),"
            + "  card:null,afterCard:null};"
            + "var card=document.querySelector('#ovGrid [data-vol=\"D\"]');"
            + "if(card){card.click(); r.card='D'; r.afterCard=String(btn.textContent||'').trim();}"
            + "return JSON.stringify(r);})()"));

        if (overview is null || overview["dom"]?.GetValue<bool>() != true)
        {
            c.Skip("scanDialog", "页面上找不到卷切换条或扫描按钮");
            return;
        }

        var ovShown = overview["shown"]?.GetValue<bool>() == true;
        var ovText = overview["text"]?.GetValue<string>() ?? "";
        Log($"scanBtnOv  = shown={ovShown} text=\"{ovText}\""
            + $" afterCardD=\"{overview["afterCard"]?.GetValue<string>() ?? "-"}\""
            + "  (expect 总览页也显示 / 文案=扫描 X 盘 / 点 D 卡片后=扫描 D 盘)");
        if (!ovShown)
            c.Fail("scanBtnOverview", "总览页的扫描按钮被藏了（syncScanBtn 现在恒 hidden=false）");
        if (!System.Text.RegularExpressions.Regex.IsMatch(ovText, "^扫描 [A-Z]:? 盘$"))
            c.Fail("scanBtnOverviewText", $"总览页按钮文案不是「扫描 X 盘」：{ovText}");
        if (overview["card"]?.GetValue<string>() == "D"
            && overview["afterCard"]?.GetValue<string>() != "扫描 D 盘")
            c.Fail("scanBtnFollowCard", $"点 D 卡片后按钮文案没跟着变：{overview["afterCard"]}");

        // 单卷页：显示 + 文案=当前盘，点它先弹框（不许直接开扫）
        await host.ExecuteScriptAsync(
            "document.querySelector('.vol-pill[data-vol=\"C\"]').click()");
        await c.RequireEqAsync("scanDialogOnVolume", "String(window.__dwView)", "volume", 6000);
        await c.RequireEqAsync("scanBtnVolumeText",
            "String(document.getElementById('scanBtn').textContent).trim()", "扫描 C 盘", 6000);
        Log($"scanBtnVol = hidden={await host.ExecuteScriptAsync(
            "String(document.getElementById('scanBtn').hidden)")}"
            + $" text=\"{await host.ExecuteScriptAsync("document.getElementById('scanBtn').textContent")}\""
            + "  (expect false / 扫描 C 盘)");

        await host.ExecuteScriptAsync("document.getElementById('scanBtn').click()");
        await c.RequireHasAsync("scanDialogOpen",
            "String(!document.getElementById('scanMask').hidden)", "true", 4000);
        var dlg = ParseJsJson(await host.ExecuteScriptAsync(
            "(function(){var opts=document.querySelectorAll('#scOpts .rb-opt');"
            + "var on=document.querySelector('#scOpts .rb-opt.is-on');"
            + "return JSON.stringify({title:String(document.getElementById('scTitle').textContent||'').trim(),"
            + "  opts:opts.length, on:on?on.getAttribute('data-sc'):'',"
            + "  derive:!!document.getElementById('scDerive')});})()"));
        var dlgTitle = dlg?["title"]?.GetValue<string>() ?? "";
        var dlgOpts = dlg?["opts"]?.GetValue<int>() ?? -1;
        var dlgOn = dlg?["on"]?.GetValue<string>() ?? "";
        Log($"scanDlg    = title=\"{dlgTitle}\" 选项={dlgOpts} 默认={dlgOn}"
            + "  (expect 扫描 C 盘 / 2 / elevated)");
        if (dlgTitle != "扫描 C 盘")
            c.Fail("scanDialogTitle", $"弹框标题不对：{dlgTitle}");
        if (dlgOpts != 2)
            c.Fail("scanDialogOpts", $"权限选项数不对：{dlgOpts}（expect 2）");
        if (dlgOn != "elevated")
            c.Fail("scanDialogDefault", $"弹框默认档不对：{dlgOn}（expect elevated）");
        if (dlg?["derive"]?.GetValue<bool>() != true)
            c.Fail("scanDialogDerive", "弹框缺 #scDerive 复选框");

        await host.ExecuteScriptAsync("document.getElementById('scCancel').click()");
        await c.RequireHasAsync("scanDialogCancel",
            "String(!document.getElementById('scanMask').hidden)", "false", 4000);
    }


    /// <summary>
    /// 宿主强制刷新（<c>host.ReloadPage()</c>）后必须把状态重推一遍。
    ///
    /// **不是用户按 Ctrl+R / F5**：`WebViewHost` 把 <c>AreBrowserAcceleratorKeysEnabled</c> 关着，
    /// 仓库里也没有加速键处理，用户按了不会重载。这条走的是宿主自己调 `_webView.Reload()`
    /// （外部脚本 / 冒烟才触达）—— 段名与注释以前写成「Ctrl+R」，名不副实（2026-12-26 审计第 6 条）。
    /// </summary>
    private static async Task SmokeReload(SmokeCtx c)
    {
        var host = c.Host;
        void Log(string line) => c.Log(line);

        // 启动页由 settings.json 决定（用户可以把启动页设成某个盘），所以期望视图要按
        // `window.__dwStartPage` 算，不能写死 overview（2026-12-26 审计第 11 条）。
        var startPage = (await host.ExecuteScriptAsync("String(window.__dwStartPage||'')"))
            ?.Trim('"') ?? "";
        var wantOverview = startPage.Length == 0
            || string.Equals(startPage, "overview", StringComparison.OrdinalIgnoreCase);
        Log($"startPage  = \"{startPage}\" → 刷新后期望视图 {(wantOverview ? "overview" : startPage)}"
            + "  (启动页来自 settings.json；冒烟结束会原样还回去)");

        // 刷新会把页面打回空壳（主题、窗口图标、卷清单全没了），宿主必须在页面
        // 第二次发 painted 时把这些重推一遍，否则就是一个「正在读取磁盘…」的假空态，
        // 用户得切一次盘才能恢复。
        var volsBeforeReload = await host.ExecuteScriptAsync("String((window.DW_VOLUMES||[]).length)");
        host.ReloadPage();

        // 等重推真的完成，不睡 2.8 s：卷清单 + 首屏行 + 视图三者都到位才算成功。
        var viewCond = wantOverview
            ? " && document.querySelectorAll('#ovRows tr').length>0 && window.__dwView==='overview'"
            : " && window.__dwView==='volume' && String(window.__dwVol||'').toUpperCase()==='"
              + startPage.Replace(":", "").ToUpperInvariant() + "'";
        var reloadOk = await c.RequireAsync("hostReloadRestore",
            "String((window.DW_VOLUMES||[]).length>0" + viewCond + ")",
            v => v?.Contains("true") == true, 12000, 100);
        Log($"hostReload  = vols {volsBeforeReload}→{await host.ExecuteScriptAsync(
            "String((window.DW_VOLUMES||[]).length)")}"
            + $" rows={await host.ExecuteScriptAsync(
                "String(document.querySelectorAll('#ovRows tr').length)")}"
            + $" view={await host.ExecuteScriptAsync("String(window.__dwView)")}"
            + $" theme={await host.ExecuteScriptAsync(
                "String(document.documentElement.getAttribute('data-theme-mode')||'-')")}"
            + $"  (expect 卷清单不变 / 视图按启动页 / 重推到位={reloadOk})");
    }


    /// <summary>
    /// 点一张没扫过的卷进单卷页：必须走空态，不能闪出别的卷的数据
    /// </summary>
    private static async Task SmokeEmptyVolume(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        // 旧脚本点的是总览页的卷卡片（`#ovGrid [data-vol]`），而卡片点击走
        // `selectTrendVolume` → `openVolume(letter, true)`，keepView=true **不切单卷页**，
        // `#volEmpty` 根本不会显 —— 那条等待每轮吃满 6 秒超时（2026-12-26 审计第 1 条）。
        // 真正的「进单卷页看空态」入口是卷切换条的 pill。挑哪一张卷：库里没有 done 快照的那张。
        var withSnaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var probe = Store.Open(db))
        {
            foreach (var r in probe.ListDoneSnapshotRoots())
            {
                if (r.Root.Length >= 1 && r.Root[1] == ':')
                    withSnaps.Add(r.Root[..1]);
            }
        }

        var letters = new List<string>();
        var rawLetters = (await host.ExecuteScriptAsync(
            "(window.DW_VOLUMES||[]).map(function(v){return v.letter;}).join(',')"))?.Trim('"') ?? "";
        foreach (var l in rawLetters.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var u = l.Trim().TrimEnd(':').ToUpperInvariant();
            if (u.Length > 0)
                letters.Add(u);
        }

        var emptyLetter = letters.FirstOrDefault(l => !withSnaps.Contains(l));
        Log($"emptyPick  = 有快照的卷=[{string.Join(",", withSnaps)}] 全部卷=[{string.Join(",", letters)}]"
            + $" 选中={(emptyLetter ?? "(无)")}");
        if (emptyLetter is null)
        {
            c.Skip("emptyVolume", "每个卷都有 done 快照，单卷空态无从验");
            return;
        }

        // 点卡片那条交互本身也是真行为（必须不切视图），顺手记一条；只记不判 —— 它不属于空态判据
        Log($"cardClick  = {await host.ExecuteScriptAsync(
            "(function(){var c=document.querySelector('#ovGrid [data-vol=\\\"D\\\"]');"
            + "if(!c)return 'no-card';c.click();"
            + "var b=document.getElementById('viewVolume'),vis=0;"
            + "for(var i=0;i<b.children.length;i++){if(b.children[i].offsetParent!==null)vis++;}"
            + "return 'is-blank='+b.classList.contains('is-blank')+' visibleKids='+vis"
            + "+' view='+String(window.__dwView);})()")}");

        if (await host.ExecuteScriptAsync(
            "document.querySelector('#volSwitch [data-vol=\"" + emptyLetter + "\"]') ? '1' : '0'")
            is not null)
        {
            await host.ExecuteScriptAsync(
                "(function(){var b=document.querySelector('#volSwitch [data-vol=\\\""
                + emptyLetter + "\\\"]');if(b)b.click();return 'ok';})()");
        }

        // 要同时成立：视图=volume、卷=该盘、空态块真的显出来
        var emptyOk = await c.RequireAsync("emptyVolume",
            "String(window.__dwView==='volume' && String(window.__dwVol||'').toUpperCase()==='"
            + emptyLetter + "' && !document.getElementById('volEmpty').hidden)",
            v => v?.Contains("true") == true, 6000);
        Log($"emptyView   = view={await host.ExecuteScriptAsync("String(window.__dwView)")}"
            + $" vol={await host.ExecuteScriptAsync("String(window.__dwVol)")}"
            + $" emptyHidden={await host.ExecuteScriptAsync("String(document.getElementById('volEmpty').hidden)")}"
            + $" is-blank={await host.ExecuteScriptAsync("String(document.getElementById('viewVolume').classList.contains('is-blank'))")}"
            + $"  (expect view=volume / vol={emptyLetter} / emptyHidden=false；到位={emptyOk})");
        Log($"emptyText   = {await host.ExecuteScriptAsync(
            "(document.getElementById('volEmpty').textContent||'').replace(/\\s+/g,' ').slice(0,50)")}");
        var shotEmpty = Path.Combine(smokeDir, "01c-empty.png");
        await host.CapturePreviewAsync(shotEmpty);
        Log($"shot1c  = {shotEmpty} ({new FileInfo(shotEmpty).Length} B)");
    }


    /// <summary>
    /// 点卷选择条切到单卷监控页
    /// </summary>
    private static async Task SmokeVolumeView(SmokeCtx c)
    {
        var host = c.Host;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        // 卷选择条：点「C:」切到单卷监控页。数据是首帧之后注入的，
        // 这里同时验证「注入已完成 + 点盘能切过去」（切过去还等了 0 ms 说明数据早就在手上了）。
        Log($"viewDefault = {await host.ExecuteScriptAsync("String(window.__dwView)")}");
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#volSwitch [data-vol=\\\"C\\\"]');"
            + "if(!b)return 'no-pill';b.click();return 'ok';})()");
        // 等真的切过去（视图 + 卷 + 按钮文案三件都对），不睡 900 ms
        await c.RequireEqAsync("volumeViewSwitch", "String(window.__dwVol||'').toUpperCase()", "C", 6000);
        await c.RequireHasAsync("volumeViewScanBtn",
            "document.getElementById('scanBtn').textContent", "扫描 C 盘", 6000);
        var shotVol = Path.Combine(smokeDir, "01b-volume.png");
        await host.CapturePreviewAsync(shotVol);
        Log($"shot1b  = {shotVol} ({new FileInfo(shotVol).Length} B)");
        Log($"viewAfterClick = {await host.ExecuteScriptAsync("String(window.__dwView)")}  "
            + $"scanBtn={await host.ExecuteScriptAsync("document.getElementById('scanBtn').textContent")}  "
            + $"stats={await StatsAsync(host)}");
    }


    /// <summary>
    /// 快照面板（审计 P1 的 C 组，四块原本零点击）：
    /// ① `#snapBtn` 开下拉 + 点历史快照行切过去（`#snapTxt` 跟着变）
    /// ② `#cmpBtn` 展开对比 + `#cmpPickBtn` / `#cmpMenu tr[data-list="cmp"]` 选基线
    /// ③ `[data-note-edit]` 备注：Enter 保存、Esc 取消、`#noteClear` 清空
    /// ④ `[data-sdel]` → `#snapDelCancel` 数量不变 → 再 `[data-sdel]` → `#snapDelOk` 数量 −1
    ///
    /// 数据不足（只有 1 份可用快照 / 没有更早的同口径快照）一律 Skip，不拿残缺数据当通过。
    /// 删除只删**最老的那一份**，当前最新的那份必须留着 —— 后面几段还要用它。
    /// </summary>
    private static async Task SmokeSnapshotPanel(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        void Log(string line) => c.Log(line);

        // 备注写库读库：按快照 id 找回它的那一行（root 从库里查，别写死）
        static bool NoteIs(Store p, long id, string want)
        {
            var root = p.RootOf(id);
            if (string.IsNullOrEmpty(root)) return false;
            foreach (var r in p.ListSnapshotRows(root))
                if (r.Id == id) return r.Note == want;
            return false;
        }

        int CountC(Store p) => p.ListDoneSnapshotRoots()
            .Count(r => r.Root.StartsWith("C:", StringComparison.OrdinalIgnoreCase));

        // 前置：C 盘单卷页（这一段所有控件都在这一页上）
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#volSwitch [data-vol=\\\"C\\\"]');"
            + "if(b)b.click();return 'ok';})()");
        await c.RequireEqAsync("snapPanelView", "String(window.__dwView)", "volume", 6000);
        await c.RequireEqAsync("snapPanelVol", "String(window.__dwVol||'').toUpperCase()", "C", 6000);

        // 空库首轮（--data-dir 指向全新目录）此时还没有任何快照：页面上没有可点的快照面板，
        // 等全盘扫描那一段建出第一份之后，后续轮次（或下一轮 --smoke）再验这一块。
        int snapDbBefore;
        using (var probe = Store.Open(db))
            snapDbBefore = probe.ListDoneSnapshotRoots().Count;
        if (snapDbBefore == 0)
        {
            c.Skip("snapPanel", "库里还没有快照（空库首轮），快照面板整段跳过");
            return;
        }

        var snapTxt0 = ((await host.ExecuteScriptAsync(
            "(document.getElementById('snapTxt')||{}).textContent||''")) ?? "").Trim('"');

        // ---------- ① 开下拉 ----------
        await host.ExecuteScriptAsync("document.getElementById('snapBtn').click()");
        await c.RequireHasAsync("snapMenuOpen",
            "String(!document.getElementById('snapMenu').hidden)", "true", 4000);
        Log($"snapOpen   = menu.hidden=false aria-expanded={await host.ExecuteScriptAsync(
            "String(document.getElementById('snapBtn').getAttribute('aria-expanded'))")}"
            + "  (expect false 的 hidden / true)");

        // 行：idx / 时间 / 能不能点（.off）/ 是不是当前（.sel）/ 快照 id（删除按钮上带 id）
        const string rowsJs =            "(function(){var out=[];"
            + "var trs=document.querySelectorAll('#snapMenu tbody tr[data-idx]');"
            + "for(var i=0;i<trs.length;i++){var t=trs[i].querySelector('.snap-time');"
            + "var d=trs[i].querySelector('[data-sdel]');"
            + "out.push({idx:Number(trs[i].getAttribute('data-idx')),"
            + "  time:t?String(t.textContent||'').trim():'',"
            + "  off:trs[i].classList.contains('off'),"
            + "  sel:trs[i].classList.contains('sel'),"
            + "  id:d?Number(d.getAttribute('data-sdel')):0});}"
            + "return JSON.stringify({rows:out});})()";

        var rowsNode = ParseJsJson(await host.ExecuteScriptAsync(rowsJs));
        var allRows = new List<(int Idx, string Time, bool Off, bool Sel, long Id)>();
        if (rowsNode?["rows"] is JsonArray arr)
        {
            foreach (var r in arr)
            {
                allRows.Add((
                    r?["idx"]?.GetValue<int>() ?? -1,
                    r?["time"]?.GetValue<string>() ?? "",
                    r?["off"]?.GetValue<bool>() == true,
                    r?["sel"]?.GetValue<bool>() == true,
                    r?["id"]?.GetValue<long>() ?? 0));
            }
        }

        var usable = allRows.Where(r => !r.Off && r.Idx >= 0 && r.Id > 0).ToList();
        Log($"snapRows   = 全部 {allRows.Count} 行 / 可点 {usable.Count} 份 / 当前={usable.FirstOrDefault(r => r.Sel).Time}"
            + $"  (当前快照按钮：\"{snapTxt0}\")");
        if (usable.Count == 0)
        {
            c.Skip("snapPanel", "该卷没有可点的快照行（下拉是空的），整段跳过");
            return;
        }

        // ---------- ② 点历史快照行切过去 ----------
        if (usable.Count >= 2)
        {
            var pick = usable[1];
            await host.ExecuteScriptAsync(
                "document.querySelector('#snapMenu tbody tr[data-idx=\"" + pick.Idx + "\"]').click()");
            await c.RequireHasAsync("snapSwitchClosed",
                "String(!document.getElementById('snapMenu').hidden)", "false", 4000);
            await c.RequireAsync("snapSwitchText",
                "String((document.querySelector('#snapTxt b')||{}).textContent||'')",
                v => v is not null && v.Contains(pick.Time), 8000);
            Log($"snapSwitch = 切到「{pick.Time}」→ snapTxt=\"{await host.ExecuteScriptAsync(
                "(document.getElementById('snapTxt')||{}).textContent||''")}\"");

            // 切回最新那一份，后面的判据按「最新」走
            await host.ExecuteScriptAsync("document.getElementById('snapBtn').click()");
            await c.RequireHasAsync("snapSwitchBackOpen",
                "String(!document.getElementById('snapMenu').hidden)", "true", 4000);
            await host.ExecuteScriptAsync(
                "document.querySelector('#snapMenu tbody tr[data-idx=\"" + usable[0].Idx + "\"]').click()");
            await c.RequireAsync("snapSwitchBack",
                "String((document.querySelector('#snapTxt b')||{}).textContent||'')",
                v => v is not null && v.Contains(usable[0].Time), 8000);
        }
        else
        {
            c.Skip("snapSwitch", $"该卷只有 {usable.Count} 份可用快照，切历史快照无从验");
        }

        // ---------- ③ 对比：展开 → 选基线 ----------
        var cmpDisabled = ((await host.ExecuteScriptAsync(
            "String(!!document.getElementById('cmpBtn').disabled)")) ?? "").Trim('"');
        if (cmpDisabled == "true")
        {
            c.Skip("snapCompare", "当前快照没有更早的同口径快照，「对比」按钮是灰的，无从展开");
        }
        else
        {
            await host.ExecuteScriptAsync("document.getElementById('cmpBtn').click()");
            await c.RequireHasAsync("cmpWrapOpen",
                "String(!document.getElementById('cmpWrap').hidden)", "true", 4000);
            await c.RequireEqAsync("cmpBtnLabel",
                "String(document.getElementById('cmpBtn').textContent).trim()", "收起", 2000);
            Log($"cmpOpen    = cmpWrap.hidden=false cmpBtn=\"{await host.ExecuteScriptAsync(
                "document.getElementById('cmpBtn').textContent")}\" title=\"{await host.ExecuteScriptAsync(
                "document.getElementById('cmpBtn').title")}\"");

            await host.ExecuteScriptAsync("document.getElementById('cmpPickBtn').click()");
            await c.RequireHasAsync("cmpMenuOpen",
                "String(!document.getElementById('cmpMenu').hidden)", "true", 4000);

            // 基线列表逐行核对：同口径 + 更早（库端权威值：FindDoneSnapshot 拿 mode / started_at）
            var cmpNode = ParseJsJson(await host.ExecuteScriptAsync(
                "(function(){var cur=document.querySelector('#snapMenu tbody tr.sel [data-sdel]');"
                + "var curId=cur?Number(cur.getAttribute('data-sdel')):0;"
                + "var rows=document.querySelectorAll('#cmpMenu tbody tr[data-list=\"cmp\"]');"
                + "var out=[];"
                + "for(var i=0;i<rows.length;i++){var t=rows[i].querySelector('.snap-time');"
                + "var idx=Number(rows[i].getAttribute('data-idx'));"
                + "var main=document.querySelector('#snapMenu tbody tr[data-idx=\"'+idx+'\"] [data-sdel]');"
                + "out.push({idx:idx,time:t?String(t.textContent||'').trim():'',"
                + "  id:main?Number(main.getAttribute('data-sdel')):0});}"
                + "return JSON.stringify({curId:curId, rows:out});})()"));
            var curId = cmpNode?["curId"]?.GetValue<long>() ?? 0;
            var cmpRows = new List<(int Idx, string Time, long Id)>();
            if (cmpNode?["rows"] is JsonArray carr)
            {
                foreach (var r in carr)
                    cmpRows.Add((r?["idx"]?.GetValue<int>() ?? -1,
                        r?["time"]?.GetValue<string>() ?? "",
                        r?["id"]?.GetValue<long>() ?? 0));
            }

            Log($"cmpList    = curId={curId} 行数={cmpRows.Count} 时间=["
                + string.Join(" ", cmpRows.Select(r => r.Time)) + "]");
            if (cmpRows.Count == 0)
            {
                c.Fail("cmpListEmpty", "对比下拉展开了却一行都没有");
            }
            else
            {
                using var probe = Store.Open(db);
                var curH = curId > 0 ? probe.FindDoneSnapshot(curId) : null;
                if (curH is null)
                {
                    c.Fail("cmpCur", $"找不到当前快照 id={curId} 的库记录");
                }
                else
                {
                    var bad = new List<string>();
                    foreach (var r in cmpRows)
                    {
                        var h = probe.FindDoneSnapshot(r.Id);
                        if (h is null) { bad.Add($"{r.Time}=无此快照"); continue; }
                        if (!string.Equals(h.Value.Mode, curH.Value.Mode, StringComparison.Ordinal))
                            bad.Add($"{r.Time}=口径{h.Value.Mode}≠{curH.Value.Mode}");
                        if (string.CompareOrdinal(h.Value.StartedAt, curH.Value.StartedAt) >= 0)
                            bad.Add($"{r.Time}=不比当前更早");
                    }

                    if (bad.Count > 0)
                        c.Fail("cmpList", "对比下拉列了不该比的快照：" + string.Join("；", bad));
                    else
                        c.Log($"cmpScope   = OK  口径={curH.Value.Mode}、{cmpRows.Count} 行全部同口径且更早"
                            + "  (审计第 4 条：这条原来查已删的 #rangeFromList，恒真)");
                }
            }

            // 选一份基线：有第 2 行就点第 2 行（换个基线才看得出 #cmpTxt 真的跟着变）
            var basePick = cmpRows.Count >= 2 ? cmpRows[1] : cmpRows[0];
            await host.ExecuteScriptAsync(
                "document.querySelector('#cmpMenu tbody tr[data-idx=\"" + basePick.Idx + "\"]').click()");
            await c.RequireHasAsync("cmpPicked",
                "String((document.getElementById('cmpTxt')||{}).textContent||'')", basePick.Time, 8000);
            await c.RequireHasAsync("cmpMenuClosedAfterPick",
                "String(!document.getElementById('cmpMenu').hidden)", "false", 4000);
            Log($"cmpPick    = 基线「{basePick.Time}」→ cmpTxt=\"{await host.ExecuteScriptAsync(
                "(document.getElementById('cmpTxt')||{}).textContent||''")}\"");

            // 收起对比框（不丢基线，只是藏第二行）
            await host.ExecuteScriptAsync("document.getElementById('cmpBtn').click()");
            await c.RequireHasAsync("cmpWrapClosed",
                "String(!document.getElementById('cmpWrap').hidden)", "false", 4000);
            await c.RequireEqAsync("cmpBtnLabelBack",
                "String(document.getElementById('cmpBtn').textContent).trim()", "对比", 2000);
        }

        // ---------- ④ 备注：Enter 保存 / Esc 取消 / 清空 ----------
        var noteRow = usable[0];
        var hasNoteBtn = ((await host.ExecuteScriptAsync(
            "String(!!document.querySelector('#snapMenu [data-note-edit=\"" + noteRow.Id + "\"]'))")) ?? "");
        if (!hasNoteBtn.Contains("true"))
        {
            c.Skip("snapNote", $"找不到快照 {noteRow.Id} 的备注入口（[data-note-edit]）");
        }
        else
        {
            const string noteText = "冒烟备注A";
            // 打开下拉（可能被上一步收起）→ 点备注入口
            await host.ExecuteScriptAsync(
                "(function(){if(document.getElementById('snapMenu').hidden)"
                + "document.getElementById('snapBtn').click();return 'ok';})()");
            await c.RequireHasAsync("noteMenuOpen",
                "String(!document.getElementById('snapMenu').hidden)", "true", 4000);
            await host.ExecuteScriptAsync(
                "document.querySelector('#snapMenu [data-note-edit=\"" + noteRow.Id + "\"]').click()");
            await c.RequireHasAsync("notePopOpen",
                "String(!document.getElementById('notePop').hidden)", "true", 4000);

            // Enter 保存
            await host.ExecuteScriptAsync(
                "(function(){var i=document.getElementById('noteInput');i.value=" + JsonText.Quote(noteText) + ";"
                + "i.dispatchEvent(new Event('input',{bubbles:true}));"
                + "i.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',bubbles:true}));return 'ok';})()");
            await c.RequireHasAsync("noteEnterClosed",
                "String(!document.getElementById('notePop').hidden)", "false", 4000);
            var noteSaved = await c.RequireDbAsync("noteEnterSaved",
                p => NoteIs(p, noteRow.Id, noteText), 8000);
            await c.RequireAsync("noteRowShowsNote",
                "(function(){var b=document.querySelector('#snapMenu [data-note-edit=\"" + noteRow.Id + "\"]');"
                + "if(!b)return String(false);var tr=b;while(tr&&tr.tagName!=='TR')tr=tr.parentNode;"
                + "var n=tr?tr.querySelector('.snap-note'):null;"
                + "return String(!!n&&String(n.textContent||'').indexOf(" + JsonText.Quote(noteText) + ")>=0);})()",
                v => v is not null && v.Contains("true"), 6000);
            Log($"noteEnter  = 写入「{noteText}」→ 落库={noteSaved}，列表行出现 .snap-note");

            // Esc 取消：输入框改了但不许写进去
            await host.ExecuteScriptAsync(
                "(function(){if(document.getElementById('snapMenu').hidden)"
                + "document.getElementById('snapBtn').click();return 'ok';})()");
            await c.RequireHasAsync("noteReOpenMenu",
                "String(!document.getElementById('snapMenu').hidden)", "true", 4000);
            await host.ExecuteScriptAsync(
                "document.querySelector('#snapMenu [data-note-edit=\"" + noteRow.Id + "\"]').click()");
            await c.RequireHasAsync("noteReOpenPop",
                "String(!document.getElementById('notePop').hidden)", "true", 4000);
            await c.RequireHasAsync("notePreFilled", "String(document.getElementById('noteInput').value)",
                noteText, 2000);
            var clearVisible = await host.ExecuteScriptAsync(
                "String(!document.getElementById('noteClear').hidden)");
            if (!(clearVisible ?? "").Contains("true"))
                c.Fail("noteClearVisible", "已有备注时「清除」按钮没显示出来");
            await host.ExecuteScriptAsync(
                "(function(){var i=document.getElementById('noteInput');i.value='冒烟不该写入';"
                + "i.dispatchEvent(new Event('input',{bubbles:true}));"
                + "i.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true}));return 'ok';})()");
            await c.RequireHasAsync("noteEscClosed",
                "String(!document.getElementById('notePop').hidden)", "false", 4000);
            await Task.Delay(200);      // Esc 只在页面侧关框，不发消息；给一点时间确认「确实没发」
            using (var probe = Store.Open(db))
            {
                if (!NoteIs(probe, noteRow.Id, noteText))
                    c.Fail("noteEscCancel", "按 Esc 取消后库里的备注被改了");
            }

            // 清空：点「清除」→ 库里的 note 变空串
            await host.ExecuteScriptAsync(
                "(function(){if(document.getElementById('snapMenu').hidden)"
                + "document.getElementById('snapBtn').click();return 'ok';})()");
            await c.RequireHasAsync("noteClearMenu",
                "String(!document.getElementById('snapMenu').hidden)", "true", 4000);
            await host.ExecuteScriptAsync(
                "document.querySelector('#snapMenu [data-note-edit=\"" + noteRow.Id + "\"]').click()");
            await c.RequireHasAsync("noteClearPop",
                "String(!document.getElementById('notePop').hidden)", "true", 4000);
            await host.ExecuteScriptAsync("document.getElementById('noteClear').click()");
            await c.RequireHasAsync("noteClearClosed",
                "String(!document.getElementById('notePop').hidden)", "false", 4000);
            var cleared = await c.RequireDbAsync("noteClearSaved",
                p => NoteIs(p, noteRow.Id, ""), 8000);
            await c.RequireAsync("noteRowNoteGone",
                "(function(){var b=document.querySelector('#snapMenu [data-note-edit=\"" + noteRow.Id + "\"]');"
                + "if(!b)return String(false);var tr=b;while(tr&&tr.tagName!=='TR')tr=tr.parentNode;"
                + "return String(!!tr&&!tr.querySelector('.snap-note'));})()",
                v => v is not null && v.Contains("true"), 6000);
            Log($"noteClear  = 清除备注 → 落库={cleared}，列表行不再有 .snap-note");
        }

        // ---------- ⑤ 删除快照：取消 → 确认 ----------
        // 重新取一遍行（备注保存后清单重画过）
        var rows2 = ParseJsJson(await host.ExecuteScriptAsync(rowsJs));
        var usable2 = new List<(int Idx, string Time, bool Off, bool Sel, long Id)>();
        if (rows2?["rows"] is JsonArray arr2)
        {
            foreach (var r in arr2)
            {
                usable2.Add((r?["idx"]?.GetValue<int>() ?? -1,
                    r?["time"]?.GetValue<string>() ?? "",
                    r?["off"]?.GetValue<bool>() == true,
                    r?["sel"]?.GetValue<bool>() == true,
                    r?["id"]?.GetValue<long>() ?? 0));
            }
        }

        var delCand = usable2.Where(r => !r.Off && r.Id > 0).ToList();
        if (delCand.Count < 2)
        {
            c.Skip("snapDelete", $"该卷只有 {delCand.Count} 份可用快照，删除不可逆，不删");
        }
        else
        {
            var victim = delCand[^1];      // 最老的那一份；最新的那份留着给后面几段用
            int before;
            using (var probe = Store.Open(db)) before = CountC(probe);

            await host.ExecuteScriptAsync(
                "(function(){if(document.getElementById('snapMenu').hidden)"
                + "document.getElementById('snapBtn').click();return 'ok';})()");
            await c.RequireHasAsync("delMenuOpen",
                "String(!document.getElementById('snapMenu').hidden)", "true", 4000);
            await host.ExecuteScriptAsync(
                "document.querySelector('#snapMenu [data-sdel=\"" + victim.Id + "\"]').click()");
            await c.RequireHasAsync("delMaskOpen",
                "String(!document.getElementById('snapDelMask').hidden)", "true", 4000);
            await c.RequireHasAsync("delMaskLead",
                "String(document.getElementById('snapDelLead').textContent)", victim.Time, 2000);
            Log($"delOpen    = lead=\"{await host.ExecuteScriptAsync(
                "document.getElementById('snapDelLead').textContent")}\"");

            // 先取消：库里一份都不能少
            await host.ExecuteScriptAsync("document.getElementById('snapDelCancel').click()");
            await c.RequireHasAsync("delMaskCancelClosed",
                "String(!document.getElementById('snapDelMask').hidden)", "false", 4000);
            int afterCancel;
            using (var probe = Store.Open(db)) afterCancel = CountC(probe);
            if (afterCancel != before)
                c.Fail("delCancelKeeps", $"点「取消」却删掉了快照：{before}→{afterCancel}");

            // 再删：确认 → 库里少一份、遮罩关掉
            await host.ExecuteScriptAsync(
                "(function(){if(document.getElementById('snapMenu').hidden)"
                + "document.getElementById('snapBtn').click();return 'ok';})()");
            await c.RequireHasAsync("delMenuOpen2",
                "String(!document.getElementById('snapMenu').hidden)", "true", 4000);
            await host.ExecuteScriptAsync(
                "document.querySelector('#snapMenu [data-sdel=\"" + victim.Id + "\"]').click()");
            await c.RequireHasAsync("delMaskOpen2",
                "String(!document.getElementById('snapDelMask').hidden)", "true", 4000);
            await host.ExecuteScriptAsync("document.getElementById('snapDelOk').click()");
            await c.RequireDbAsync("delSnapGone",
                p => CountC(p) == before - 1 && !p.ListDoneSnapshotRoots().Any(r => r.Id == victim.Id), 25000);
            await c.RequireHasAsync("delMaskClosedAfterOk",
                "String(!document.getElementById('snapDelMask').hidden)", "false", 4000);
            Log($"delDone    = 快照 {before}→{before - 1}（删掉「{victim.Time}」 id={victim.Id}）"
                + $" busy={await host.ExecuteScriptAsync("String(!document.getElementById('busyMask').hidden)")}");

            // 删完宿主会重新注入一遍数据：等页面回到可用状态，再回到 C 盘单卷页
            await c.RequireAsync("delReinjected",
                "String(window.__dwStats && (window.DW_VOLUMES||[]).length>0)",
                v => v is not null && v.Contains("true"), 15000);
            await host.ExecuteScriptAsync(
                "(function(){var b=document.querySelector('#volSwitch [data-vol=\\\"C\\\"]');"
                + "if(b)b.click();return 'ok';})()");
            await c.RequireEqAsync("delBackToVolume", "String(window.__dwVol||'').toUpperCase()", "C", 8000);
        }
    }


    /// <summary>
    /// 趋势口径分段（审计 B3–B4）：`#trendScope` 两档真实点击 + 键盘。
    ///
    /// ① `click()` 另一档 → `aria-checked` 跟着换、`#chart` 按新口径重画：另一档有同口径
    ///    全盘快照就断折线 / 标签，没有就断空态文案，且不留旧图（`.ln-u` 必须消失）；
    /// ② 点回原档，`aria-checked` 与图表回到初态；
    /// ③ 键盘 ArrowRight / ArrowLeft / ArrowDown / ArrowUp 从选中项冒泡到 `#trendScope`，
    ///    选中档与图表跟着走，最后回到原位。
    /// 整卷没数据（`.seg-item.off`）、找不到两档或初始就没有折线时 `Skip`，不硬凑。
    /// </summary>
    private static async Task SmokeTrendScope(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        void Log(string line) => c.Log(line);

        // #trendScope / #chart 都在总览页上；前置是 C 盘数据已加载（上一段结束时停在 C 盘单卷页）。
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#volSwitch [data-vol=\"\"]');"
            + "if(b)b.click();return 'ok';})()");
        if (!await c.RequireHasAsync("trendOverviewView", "String(window.__dwView)", "overview", 6000))
            return;
        if (!await c.RequireEqAsync("trendVolC", "String(window.__dwVol||'').toUpperCase()", "C", 6000))
            return;

        const string chartBrief =
            "(function(){var ch=document.getElementById('chart');if(!ch)return 'no-chart';"
            + "var m=ch.querySelector('.el-main');"
            + "var aria=[];var its=document.querySelectorAll('#trendScope .seg-item');"
            + "for(var i=0;i<its.length;i++){aria.push(its[i].getAttribute('data-scope')+':'+its[i].getAttribute('aria-checked'));}"
            + "return 'aria='+aria.join(',')+' lines='+ch.querySelectorAll('.ln-u').length"
            + " +' plot='+(ch.querySelectorAll('svg[role=img]').length>0)"
            + " +' empty='+(m?String(m.textContent||'').trim():'-')"
            + " +' tag='+String((document.getElementById('trendTag')||{}).textContent||'').trim();})()";

        var st = ParseJsJson(await host.ExecuteScriptAsync(
            "(function(){var box=document.getElementById('trendScope');var chart=document.getElementById('chart');"
            + "if(!box||!chart)return JSON.stringify({dom:false});"
            + "var items=box.querySelectorAll('.seg-item');var off=0,checked='';"
            + "for(var i=0;i<items.length;i++){"
            + "if(items[i].classList.contains('off'))off++;"
            + "if(items[i].getAttribute('aria-checked')==='true')checked=String(items[i].getAttribute('data-scope')||'');}"
            + "return JSON.stringify({dom:true,n:items.length,off:off,checked:checked,"
            + "  hasPlot:chart.querySelectorAll('.ln-u').length>0,"
            + "  wired:!!(window.__dwApi&&window.__dwApi.trendScopePick)});})()"));
        if (st?["dom"]?.GetValue<bool>() != true)
        {
            c.Skip("trendScope", "页面上找不到 #trendScope 或 #chart");
            return;
        }

        var n = st["n"]?.GetValue<int>() ?? 0;
        var off = st["off"]?.GetValue<int>() ?? 0;
        var cur = st["checked"]?.GetValue<string>() ?? "";
        var hasPlot = st["hasPlot"]?.GetValue<bool>() == true;
        var wired = st["wired"]?.GetValue<bool>() == true;
        Log($"trendScope = 档位 {n} 个 / 停用 {off} 个 / 当前=\"{cur}\" 有折线={hasPlot} 接线={wired}");
        if (n < 2 || cur.Length == 0 || off > 0 || !hasPlot)
        {
            c.Skip("trendScope", $"没有可切换的趋势数据（档位 {n}、停用 {off}、当前「{cur}」、有折线 {hasPlot}）");
            return;
        }
        if (!wired)
        {
            c.Fail("trendScopeWired", "口径两档都亮着，但 __dwApi.trendScopePick 没挂上（bindTrendScope 没跑到）");
            return;
        }

        var other = cur == "normal" ? "elevated" : "normal";
        var curTxt = cur == "normal" ? "普通权限" : "管理员权限";
        var otherTxt = other == "normal" ? "普通权限" : "管理员权限";

        // 另一档在库里有没有同口径的全盘快照 —— 决定该断数据点还是空态文案
        var otherHasData = false;
        using (var probe = Store.Open(db))
        {
            foreach (var r in probe.ListDoneSnapshotRoots())
            {
                if (!string.Equals(r.Root, c.Root, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(probe.FindDoneSnapshot(r.Id)?.Mode, other, StringComparison.Ordinal))
                {
                    otherHasData = true;
                    break;
                }
            }
        }
        Log($"trendScope2 = 当前「{cur}」→ 另一档「{other}」库里有全盘快照={otherHasData}");

        // 选中态 + 图表一起断：有数据断折线（.ln-u + svg[role=img] + 标签口径），
        // 没数据断空态文案，且旧折线 / 旧图必须没了（不是旧图残留）。
        async Task<bool> CheckScopeAsync(string what, string scope, bool expectData, int timeoutMs = 4000)
        {
            var okAria = await c.RequireAsync(what + "Aria",
                "(function(){var box=document.getElementById('trendScope');"
                + "var on=box.querySelector('.seg-item[data-scope=\"" + scope + "\"]');"
                + "var onCount=box.querySelectorAll('.seg-item[aria-checked=\"true\"]').length;"
                + "return String(!!on && on.getAttribute('aria-checked')==='true' && onCount===1);})()",
                v => v is not null && v.Contains("true"), timeoutMs);
            if (!okAria) return false;
            if (expectData)
            {
                var scopeTxt = scope == "normal" ? "普通权限" : "管理员权限";
                return await c.RequireAsync(what + "Chart",
                    "(function(){var ch=document.getElementById('chart');"
                    + "var tag=String((document.getElementById('trendTag')||{}).textContent||'');"
                    + "return String(!!ch && ch.querySelectorAll('.ln-u').length>0"
                    + " && ch.querySelectorAll('svg[role=img]').length>0"
                    + " && !ch.querySelector('.trend-empty')"
                    + " && tag.indexOf(\"" + scopeTxt + "\")>=0);})()",
                    v => v is not null && v.Contains("true"), timeoutMs);
            }
            var wantEmpty = scope == "normal"
                ? "这一卷没有普通权限下采集的快照。"
                : "这一卷没有管理员权限下采集的快照。";
            return await c.RequireAsync(what + "Empty",
                "(function(){var ch=document.getElementById('chart');"
                + "var m=ch?ch.querySelector('.el-main'):null;"
                + "var tag=String((document.getElementById('trendTag')||{}).textContent||'').trim();"
                + "return String(!!ch && !!ch.querySelector('.trend-empty') && !!m"
                + " && String(m.textContent||'').trim()===" + JsonText.Quote(wantEmpty)
                + " && ch.querySelectorAll('.ln-u').length===0"
                + " && ch.querySelectorAll('svg[role=img]').length===0"
                + " && tag==='—');})()",
                v => v is not null && v.Contains("true"), timeoutMs);
        }

        // ① 真实点击另一档
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#trendScope .seg-item[data-scope=\"" + other + "\"]');"
            + "if(b)b.click();return 'ok';})()");
        var otherOk = await CheckScopeAsync("trendScopeClickOther", other, otherHasData);
        Log($"trendScopeClick = 点「{otherTxt}」→ {await c.Js(chartBrief)}  ok={otherOk}");

        // ② 点回原档
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#trendScope .seg-item[data-scope=\"" + cur + "\"]');"
            + "if(b)b.click();return 'ok';})()");
        var backOk = await CheckScopeAsync("trendScopeClickBack", cur, true);
        Log($"trendScopeBack = 点回「{curTxt}」→ {await c.Js(chartBrief)}  ok={backOk}");

        // ③ 键盘：监听挂在 #trendScope 上，事件从「当前选中项」冒泡过去
        async Task<bool> KeyStepAsync(string what, string key, string wantScope, bool wantData)
        {
            await host.ExecuteScriptAsync(
                "(function(){var on=document.querySelector('#trendScope .seg-item[aria-checked=\"true\"]');"
                + "if(!on)return 'no-on';"
                + "on.dispatchEvent(new KeyboardEvent('keydown',{key:" + JsonText.Quote(key)
                + ",bubbles:true,cancelable:true}));return 'ok';})()");
            return await CheckScopeAsync(what, wantScope, wantData);
        }

        var kRight = await KeyStepAsync("trendScopeKeyRight", "ArrowRight", other, otherHasData);
        var kLeft = await KeyStepAsync("trendScopeKeyLeft", "ArrowLeft", cur, true);
        var kDown = await KeyStepAsync("trendScopeKeyDown", "ArrowDown", other, otherHasData);
        var kUp = await KeyStepAsync("trendScopeKeyUp", "ArrowUp", cur, true);
        Log($"trendKeys  = ArrowRight→{other}:{kRight} / ArrowLeft→{cur}:{kLeft}"
            + $" / ArrowDown→{other}:{kDown} / ArrowUp→{cur}:{kUp}"
            + $"  末态 {await c.Js(chartBrief)}");

        // 回 C 盘单卷页（后面「样式」段按单卷页量滚动结构）
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#volSwitch [data-vol=\\\"C\\\"]');"
            + "if(b)b.click();return 'ok';})()");
        await c.RequireHasAsync("trendBackVolume", "String(window.__dwView)", "volume", 6000);
    }


    /// <summary>
    /// 选择条底色 / 滚动条宽度 / 卷详情页滚动结构
    ///
    /// 这里原来还有两条量 `#rangeBtn` 的判据 —— 区间下拉 2026 年已删，`getComputedStyle(null)`
    /// 直接抛错被脚本异常吞掉，两条都失去意义（2026-12-26 审计第 3 条）。
    /// 现在改成量现存的**两条选择条**：当前快照（`#snapBtn`）与对比快照（`#cmpPickBtn`），
    /// 它们同属 `.snap-btn`，底色 / 边框必须一致（原判据的用意）。
    /// </summary>
    private static async Task SmokeStyles(SmokeCtx c)
    {
        var host = c.Host;
        void Log(string line) => c.Log(line);

        var selBar = await BarCompareAsync(host);
        if (selBar.StartsWith("FAIL|", StringComparison.Ordinal))
            c.Fail("selBarBg", selBar[5..]);
        else if (selBar.StartsWith("SKIP|", StringComparison.Ordinal))
            c.Skip("selBarBg", selBar[5..]);
        else
            c.Log($"selBarBg   = {selBar}  (expect OK|same=true；深色 rgb(39, 43, 51))");

        // 滚动条样式：三个视图必须同一个细条（6px）。取不到实际视图里的容器 ——
        // 藏着的那两个 offsetWidth 是 0 —— 所以插一个离屏探针，量「盒子宽 - 可视宽」，
        // 也就是滚动条真正占掉的横向像素。全局 ::-webkit-scrollbar 生效这里就会是 6。
        var barW = (await host.ExecuteScriptAsync(
            "(function(){var d=document.createElement('div');"
            + "d.style.cssText='position:fixed;left:-9999px;top:0;width:120px;height:60px;overflow:scroll';"
            + "d.innerHTML='<div style=\"width:600px;height:600px\"></div>';"
            + "document.body.appendChild(d);"
            + "var w=d.offsetWidth-d.clientWidth;"
            + "d.remove();"
            + "return String(w);})()"))?.Trim('"');
        Log($"scrollbar  = w={barW}  (expect 6：Chromium 默认是 15 左右)");
        if (barW != "6")
            c.Fail("scrollbarWidth", $"全局滚动条宽度不是 6px：w={barW}");

        // 盘详情页：快照列表钉住，只有它下面那块滚
        Log($"scrollVol  = {await host.ExecuteScriptAsync(
            "(function(){var s=document.querySelector('#viewVolume .vol-scroll');"
            + "var bar=document.querySelector('#viewVolume .snap-panel');"
            + "if(!s||!bar)return 'missing';"
            + "var t0=bar.getBoundingClientRect().top, b0=document.body.scrollTop;"
            + "s.scrollTop=400;"
            + "var r='paneOv='+getComputedStyle(s).overflowY"
            + "+' canScroll='+(s.scrollHeight>s.clientHeight)"
            + "+' scrolled='+s.scrollTop"
            + "+' barFixed='+(Math.abs(bar.getBoundingClientRect().top-t0)<0.5)"
            + "+' bodyScroll='+(document.body.scrollTop===b0);"
            + "s.scrollTop=0;return r;})()")}");
    }


    /// <summary>
    /// 全盘扫描：**走真实 UI 链路**（扫描按钮 → 权限弹框 → #scOk → 扫描中 → 完成框 → #doneGo）。
    ///
    /// 原来这一段在进程内直接调 `RunScanInProcessAsync`，绕开页面 ——
    /// 于是「点 #scOpts 选权限 → #scDerive → #scOk 组装 elevate/derive → 消息桥 → 完成框」
    /// 这条主链路从来没被点过（2026-12-26 审计 P1-5 / P1-6）。现在复用**这同一次**全盘扫描
    /// 改走 UI，不额外多扫一整盘，总耗时跟原来同一量级。
    ///
    /// 权限选「普通」：冒烟里 `_allowElevate=false`，本来就不会提权，选普通也不会弹 UAC。
    /// 「扫描后整理归属」按真实点击取消勾选（derive=false）：跳过自动归类（那会往库里写规则），
    /// 完成框还会把「这次没有整理归属」写出来，正好当判据。
    /// </summary>
    private static async Task SmokeScan(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        long snapCountBefore, snapIdBefore;
        using (var probe = Store.Open(db))
        {
            var roots = probe.ListDoneSnapshotRoots();
            snapCountBefore = roots.Count;
            snapIdBefore = roots.Count == 0 ? 0 : roots.Max(r => r.Id);
        }

        // 进扫描前必须在「C 盘单卷页」上：按钮文案 / 弹框扫描目标都取当前选中的盘
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#volSwitch [data-vol=\\\"C\\\"]');"
            + "if(b)b.click();return 'ok';})()");
        await c.RequireEqAsync("scanViewReady", "String(window.__dwView)", "volume", 6000);
        await c.RequireEqAsync("scanVolReady", "String(window.__dwVol||'').toUpperCase()", "C", 6000);
        var snapTxtBefore = (await host.ExecuteScriptAsync(
            "(document.getElementById('snapTxt')||{}).textContent||''"))?.Trim('"') ?? "";

        // ① 点扫描按钮 → 弹框
        await host.ExecuteScriptAsync("document.getElementById('scanBtn').click()");
        await c.RequireHasAsync("scanDialogOpen",
            "String(!document.getElementById('scanMask').hidden)", "true", 4000);

        // ② 选「普通权限」：选中态必须跟手切过去（不然 elevate 还是 true）
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#scOpts [data-sc=\"normal\"]');"
            + "if(b)b.click();return 'ok';})()");
        var picked = ParseJsJson(await host.ExecuteScriptAsync(
            "(function(){var n=document.querySelector('#scOpts .rb-opt[data-sc=\"normal\"]');"
            + "var e=document.querySelector('#scOpts .rb-opt[data-sc=\"elevated\"]');"
            + "return JSON.stringify({nOn:!!n&&n.classList.contains('is-on'),"
            + "  nChk:n?n.getAttribute('aria-checked'):'',"
            + "  eOn:!!e&&e.classList.contains('is-on'),"
            + "  eChk:e?e.getAttribute('aria-checked'):''});})()"));
        Log($"scOpts     = normal.is-on={picked?["nOn"]} aria={picked?["nChk"]}"
            + $" elevated.is-on={picked?["eOn"]} aria={picked?["eChk"]}"
            + "  (expect True/true/False/false)");
        if (picked?["nOn"]?.GetValue<bool>() != true || picked?["nChk"]?.GetValue<string>() != "true"
            || picked?["eOn"]?.GetValue<bool>() != false)
            c.Fail("scanOptNormal", "点「普通权限」后选中态没切过去");

        // ③ 「扫描后整理归属」：点一下必须翻转，再点回未勾选（derive=false）
        var deriveBefore = ((await host.ExecuteScriptAsync(
            "String(!!document.getElementById('scDerive').checked)")) ?? "").Trim('"');
        await host.ExecuteScriptAsync("document.getElementById('scDerive').click()");
        var deriveAfterClick = ((await host.ExecuteScriptAsync(
            "String(!!document.getElementById('scDerive').checked)")) ?? "").Trim('"');
        Log($"scDerive   = 初值 {deriveBefore} → 点击后 {deriveAfterClick}  (expect 翻转)"
            + "  → 再置回未勾选（derive=false：跳过自动归类写规则）");
        if (deriveBefore == deriveAfterClick)
            c.Fail("scanDeriveToggle", $"点 #scDerive 复选框状态没变：{deriveBefore}");
        if (deriveAfterClick == "true")
            await host.ExecuteScriptAsync("document.getElementById('scDerive').click()");
        await c.RequireAsync("scanDeriveUnchecked",
            "String(!!document.getElementById('scDerive').checked)",
            v => v?.Contains("false") == true, 2000);

        // ④ 点「开始扫描」：弹框关、按钮变「扫描中…」
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await host.ExecuteScriptAsync("document.getElementById('scOk').click()");
        await c.RequireHasAsync("scanMaskClosedAfterOk",
            "String(!document.getElementById('scanMask').hidden)", "false", 4000);
        await c.RequireHasAsync("scanStarted", "document.getElementById('scanBtn').textContent", "扫描中", 10000);

        // ⑤ 等完成框（扫描 + build + 回推新数据，全盘约 30 s）
        await c.RequireHasAsync("scanDoneDialog",
            "String(!document.getElementById('doneMask').hidden)", "true", 180000);
        sw.Stop();
        Log($"scan       = {sw.ElapsedMilliseconds} ms（UI 链路：点 #scOk → 完成框）");

        var done = ParseJsJson(await host.ExecuteScriptAsync(
            "(function(){return JSON.stringify({"
            + "lead:String((document.getElementById('doneLead')||{}).textContent||'').trim(),"
            + "sub:String((document.getElementById('doneSub')||{}).textContent||'').trim(),"
            + "btn:String(document.getElementById('scanBtn').textContent||'').trim(),"
            + "view:String(window.__dwView),vol:String(window.__dwVol||''),"
            + "snapTxt:String((document.getElementById('snapTxt')||{}).textContent||'')});})()"));
        var doneLead = done?["lead"]?.GetValue<string>() ?? "";
        var doneSub = done?["sub"]?.GetValue<string>() ?? "";
        Log($"doneDialog = lead=\"{doneLead}\"  sub=\"{doneSub}\"");
        if (doneLead != "C 盘扫描完成")
            c.Fail("scanDoneLead", $"完成框标题不对：{doneLead}");
        if (!doneSub.Contains("这次没有整理归属"))
            c.Fail("scanDoneDerive", $"取消勾选后完成框没写「这次没有整理归属」：{doneSub}");
        if (done?["view"]?.GetValue<string>() != "volume" || done?["vol"]?.GetValue<string>() != "C")
            c.Fail("scanDoneStayView", "扫描期间视图 / 卷被切走了");

        // 新快照必须真的落库（数量 +1、id 更大）
        var grew = await c.RequireDbAsync("scanNewSnapshot", p =>
        {
            var roots = p.ListDoneSnapshotRoots();
            return roots.Count > snapCountBefore && roots.Any(r => r.Id > snapIdBefore);
        }, 20000);
        long snapCountAfter = 0, snapMaxIdAfter = 0;
        using (var probe = Store.Open(db))
        {
            var roots = probe.ListDoneSnapshotRoots();
            snapCountAfter = roots.Count;
            snapMaxIdAfter = roots.Count == 0 ? 0 : roots.Max(r => r.Id);
        }
        Log($"scanSnap   = 库里快照 {snapCountBefore}→{snapCountAfter}"
            + $" 最新 id {snapIdBefore}→{snapMaxIdAfter}  落库={grew}");

        // ⑥ 点「查看最新快照」：跳最新 + 回顶
        await host.ExecuteScriptAsync("document.getElementById('doneGo').click()");
        await c.RequireHasAsync("doneGoClosed",
            "String(!document.getElementById('doneMask').hidden)", "false", 4000);
        await c.RequireAsync("doneGoLatest",
            "(function(){var t=document.getElementById('snapTxt');"
            + "var top=document.querySelector('#snapMenu tbody tr[data-idx] .snap-time');"
            + "return String(window.__dwView==='volume'"
            + " && String(window.__dwVol||'').toUpperCase()==='C'"
            + " && !!t && t.textContent.indexOf('最新')>=0"
            + " && !!top && t.textContent.indexOf(String(top.textContent).trim())>=0);})()",
            v => v?.Contains("true") == true, 20000, 100);
        await c.RequireAsync("doneGoTop",
            "String(document.querySelector('#viewVolume .vol-scroll').scrollTop===0)",
            v => v?.Contains("true") == true, 6000);
        var snapTxtAfter = (await host.ExecuteScriptAsync(
            "(document.getElementById('snapTxt')||{}).textContent||''"))?.Trim('"') ?? "";
        Log($"doneGo     = snapTxt \"{snapTxtBefore}\" → \"{snapTxtAfter}\""
            + "  (expect 含「最新」+ 与下拉首行时间一致 + scrollTop=0)");

        await Task.Delay(300);
        var shot2 = Path.Combine(smokeDir, "02-after-scan.png");
        await host.CapturePreviewAsync(shot2);
        Log($"shot2   = {shot2} ({new FileInfo(shot2).Length} B)");
        Log($"stats2  = {await StatsAsync(host)}");
    }


    /// <summary>
    /// 展开折叠区 + 目录树行 + 页面底部
    /// </summary>
    private static async Task SmokeTree(SmokeCtx c)
    {
        var host = c.Host;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        // 展开所有折叠区（趋势 / 概览 / 差异 / 明细默认是收起的），
        // 否则截图只能拍到标题栏，看不出内容对不对。
        await host.ExecuteScriptAsync(
            "(function(){var hs=document.querySelectorAll('section.sec.collapsed .sec-head');for(var i=0;i<hs.length;i++)hs[i].click();return hs.length;})()");
        await c.RequireAsync("treeSectionsExpanded",
            "String(document.querySelectorAll('section.sec.collapsed').length)",
            v => v is not null && v.Contains("\"0\""), 5000);

        // 明细区在首屏之下。滚过去，验证目录树真的渲染了行。
        await host.ExecuteScriptAsync(
            "(function(){var d=document.querySelector('.tree-row');if(!d)return 'no-rows';d.scrollIntoView({block:'center'});return 'ok';})()");
        await Task.Delay(250);
        var shot3 = Path.Combine(smokeDir, "03-detail.png");
        await host.CapturePreviewAsync(shot3);
        Log($"shot3   = {shot3} ({new FileInfo(shot3).Length} B)");
        Log($"stats3  = {await StatsAsync(host)}");

        // 点第一个可展开的展开符（.tw 带 leaf 的是叶子，点不动）
        var rowsBefore = await host.ExecuteScriptAsync(
            "String(document.querySelectorAll('.tree-row').length)");
        var clicked = (await host.ExecuteScriptAsync(
            "(function(){var t=document.querySelector('.tree-row .tw[data-toggle]:not(.leaf)');if(!t)return 'none';t.click();return (t.parentElement.textContent||'').slice(0,60);})()"))?.Trim('"');
        // 等子行真的插进来（打开是增量的，几十毫秒），别睡 700 ms
        var grew = await c.RequireAsync("treeExpand",
            "String(document.querySelectorAll('.tree-row').length)",
            v => v is not null && rowsBefore is not null && v != rowsBefore, 5000);
        var shot4 = Path.Combine(smokeDir, "04-expanded.png");
        await host.CapturePreviewAsync(shot4);
        Log($"shot4   = {shot4} ({new FileInfo(shot4).Length} B)");
        Log($"clicked = {clicked}  (行数 {rowsBefore}→"
            + $"{await host.ExecuteScriptAsync("String(document.querySelectorAll('.tree-row').length)")}"
            + $" grew={grew})");
        Log($"stats4  = {await StatsAsync(host)}");

        // 滚到页面底部：差异列表 + 页脚说明
        await host.ExecuteScriptAsync(
            "(function(){var b=document.body;b.scrollTop=b.scrollHeight;return b.scrollHeight;})()");
        await Task.Delay(250);
        var shot5 = Path.Combine(smokeDir, "05-bottom.png");
        await host.CapturePreviewAsync(shot5);
        Log($"shot5   = {shot5} ({new FileInfo(shot5).Length} B)");
        Log($"stats5  = {await StatsAsync(host)}");
    }


    /// <summary>
    /// 自绘标题栏命中测试（拖拽区 / 缩放边 / 任务栏图标）
    /// </summary>
    private static async Task SmokeTitlebar(SmokeCtx c)
    {
        var host = c.Host;
        void Log(string line) => c.Log(line);

        // 自绘标题栏：菜单项 → 设置面板 → 切浅色 → 最大化/还原。
        // 这些只动 DOM 和窗口状态，读 stats 看不出来，所以每一步都截图 + 打状态。
        await host.ExecuteScriptAsync("document.body.scrollTop=0");
        await Task.Delay(300);
        Log($"titlebar = {await host.ExecuteScriptAsync("document.querySelector('.titlebar') ? 'yes' : 'no'")}");
        // 命中测试必须打到 WebView2 的子窗口上 —— 真实鼠标就走那条路径。
        // 打到父窗口是假绿：父窗口过程根本收不到落在 WebView 上的命中测试。
        // 期望：标题栏拖拽区 = 2（HTCAPTION），菜单按钮区 = 0（不是标题栏）。
        var rectRaw = await host.ExecuteScriptAsync(
            "(function(){var d=document.getElementById('tbDrag').getBoundingClientRect();" +
            "var k=window.devicePixelRatio||1;" +
            "return JSON.stringify({x:Math.round(d.left*k),y:Math.round(d.top*k),w:Math.round(d.width*k),h:Math.round(d.height*k)});})()");
        try
        {
            // ExecuteScriptAsync 回的是 JSON 字符串字面量（里面还套着转义），要解两层
            var r = ParseJsJson(rectRaw)?.AsObject() ?? throw new InvalidOperationException("tbDrag 矩形解不出来");
            var rx = r["x"]!.GetValue<int>();
            var ry = r["y"]!.GetValue<int>();
            var rw = r["w"]!.GetValue<int>();
            var rh = r["h"]!.GetValue<int>();
            var mx = Math.Max(2, rx / 2);
            var my = ry + rh / 2;

            // 命中测试的前提是窗口在最上层，否则 WindowFromPoint 问到的是别人家的窗口
            AppWindow.BringToFront();
            await Task.Delay(300);
            Log($"winAtDrag = {AppWindow.DescribeWindowAt(rx + rw / 2, my)}");
            Log($"winAtMenu = {AppWindow.DescribeWindowAt(mx, my)}");

            // 命中码逐项断言（2026-12-26 审计第 9 条：以前只拼进一条日志，坏了要靠人读报告）。
            // 拖拽区必须 2 = HTCAPTION（页面靠 app-region:drag 报给 Chromium，宿主按它返回），
            // 菜单按钮区必须 1 = HTCLIENT（不然菜单点不动）。
            void Hit(string what, int got, int want, string note)
            {
                c.Log($"{what,-11}= {got}   (expect {want} = {note})");
                if (got != want)
                    c.Fail(what.Trim(), $"命中码 {got}，期望 {want}（{note}）");
            }

            Hit("hitDrag", AppWindow.ProbeChildHitTest(rx + rw / 2, my), 2, "HTCAPTION");
            Hit("hitMenu", AppWindow.ProbeChildHitTest(mx, my), 1, "HTCLIENT");

            // 左右上下那圈是父窗口的缩放区，10/11/12/15 分别是左右上下，
            // 13-17 是四角 —— 这几个数不对，说明 WebView 又把边框盖回去了。
            // 四边现在一样宽（6px），右侧探测点落在 cw-4 上仍然是父窗口那一圈；
            // 这个点也要是 HTRIGHT，才证明右边那条带子确实有 6px 宽。
            var (cw, chh) = (AppWindow.CurrentClientSize());
            // SetWindowPlacement 显示过窗口又藏回去，要确认最大化状态没被 SW_HIDE 弄丢
            Log($"classIcon = 0x{AppWindow.ClassIcon():X}   (0 = 没挂上，任务栏会是默认图标)");
            Log($"zoomed    = {AppWindow.IsMaximized()}   (settings.json 里 max=1 时应为 True)");
            if (AppWindow.ClassIcon() == 0)
                c.Fail("classIcon", "窗口图标没挂上（任务栏会是默认图标）");

            Hit("hitEdgeL", AppWindow.ProbeChildHitTest(3, chh / 2), 10, "HTLEFT");
            Hit("hitEdgeR", AppWindow.ProbeChildHitTest(cw - 4, chh / 2), 11, "HTRIGHT");
            Hit("hitCornerRT", AppWindow.ProbeChildHitTest(cw - 4, 3), 14, "HTTOPRIGHT");
            Hit("hitEdgeT", AppWindow.ProbeChildHitTest(cw / 2, 3), 12, "HTTOP");
            Hit("hitEdgeB", AppWindow.ProbeChildHitTest(cw / 2, chh - 4), 15, "HTBOTTOM");
            Hit("hitCorner", AppWindow.ProbeChildHitTest(3, chh - 4), 16, "HTBOTTOMLEFT");
        }
        catch (Exception ex)
        {
            c.Fail("hitTest", "标题栏命中测试抛异常：" + ex.Message);
        }
    }


    /// <summary>
    /// 设置面板：记住窗口状态开关 + 切浅色后的三处配色
    /// </summary>
    private static async Task SmokeTheme(SmokeCtx c)
    {
        var host = c.Host;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        await host.ExecuteScriptAsync("document.getElementById('menuSettings').click()");
        await c.RequireHasAsync("themeSettingsOpen",
            "String(!document.getElementById('settingsMask').hidden)", "true", 4000);
        var shotSet = Path.Combine(smokeDir, "07-settings.png");
        await host.CapturePreviewAsync(shotSet);
        Log($"shot7   = {shotSet} ({new FileInfo(shotSet).Length} B)");
        Log($"modalOpen = {await host.ExecuteScriptAsync("!document.getElementById('settingsMask').hidden")}");

        // 「记住窗口状态」开关：读到的初始值必须和宿主存的一致，点一下要翻转，再点回初值。
        // 判据不能写死 false —— 用户上次开着的话初始就是 true。
        // 它会真的读写 settings.json，开发期跑冒烟前最好拷一份。
        var winSaveInit = (await host.ExecuteScriptAsync(
            "document.getElementById('winSaveSw').getAttribute('aria-checked')"))?.Trim('"');
        await host.ExecuteScriptAsync("document.getElementById('winSaveSw').click()");
        await c.RequireAsync("winSaveFlip",
            "document.getElementById('winSaveSw').getAttribute('aria-checked')",
            v => v is not null && v.Trim('"') != winSaveInit, 3000);
        var winSaveFlip = (await host.ExecuteScriptAsync(
            "document.getElementById('winSaveSw').getAttribute('aria-checked')"))?.Trim('"');
        await host.ExecuteScriptAsync("document.getElementById('winSaveSw').click()");
        await c.RequireAsync("winSaveRestore",
            "document.getElementById('winSaveSw').getAttribute('aria-checked')",
            v => v is not null && v.Trim('"') == winSaveInit, 3000);
        var winSaveBack = (await host.ExecuteScriptAsync(
            "document.getElementById('winSaveSw').getAttribute('aria-checked')"))?.Trim('"');
        Log($"winSaveToggle  = {winSaveInit} → {winSaveFlip} → {winSaveBack}"
            + $"   (expect 翻转再翻回，初始值由 settings.json 决定)");

        Log($"themeBefore = {await host.ExecuteScriptAsync("document.documentElement.getAttribute('data-theme')")}");
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#themeSeg [data-mode=\\\"light\\\"]');if(!b)return 'no-btn';b.click();return 'ok';})()");
        await c.RequireHasAsync("themeLight",
            "String(document.documentElement.getAttribute('data-theme'))", "light", 8000);
        var shotLight = Path.Combine(smokeDir, "08-light.png");
        await host.CapturePreviewAsync(shotLight);
        Log($"shot8   = {shotLight} ({new FileInfo(shotLight).Length} B)");
        Log($"themeAfter = {await host.ExecuteScriptAsync("document.documentElement.getAttribute('data-theme')")}");

        // 浅色下两个判据：
        // ① 规则页铺的是卡片那档纯白，不是浅灰 —— 整屏表格配浅灰底会糊
        // ② 卷列表表头上下 padding 相等（原来是「上 0 / 下 9」，文字被顶到行顶）
        Log($"lightRules  = bg={await host.ExecuteScriptAsync(
            "getComputedStyle(document.getElementById('viewRules')).backgroundColor")}"
            + $" thPad={await host.ExecuteScriptAsync(
                "(function(){var t=document.querySelector('.ov-table th'),s=getComputedStyle(t);"
                + "return s.paddingTop+'/'+s.paddingBottom;})()")}"
            + "  (expect rgb(255, 255, 255) / 8px 8px)");

        // 浅色下的输入框：用户反馈「看着像禁用态」。截一张编辑弹窗（灰色底的输入框
        // 配几乎看不见的边框），量一下背景与边框，别只看判据。
        await host.ExecuteScriptAsync("document.getElementById('setClose').click()");
        await c.RequireHasAsync("themeSettingsClose",
            "String(!document.getElementById('settingsMask').hidden)", "false", 4000);
        await host.ExecuteScriptAsync("document.getElementById('menuRules').click()");
        await c.RequireHasAsync("themeRulesView", "String(window.__dwView)", "rules", 6000);
        // 编辑弹窗：**等它真的可见**（老判据只等 `#rfKey` 存在 —— 那是静态节点，恒真；
        // 实测有的轮次弹窗根本没打开却照样往下填值，2026-12-26 审计第 8 条）。
        // 点「新增规则」可能被 `openEditor` 的 saving 守卫吞掉，所以重试几次再等。
        var editorUp = false;
        for (var attempt = 0; attempt < 20 && !editorUp; attempt++)
        {
            await host.ExecuteScriptAsync("document.getElementById('rlAddRule').click()");
            editorUp = await c.WaitAsync(
                "String(!document.getElementById('ruleMask').hidden"
                + " && document.getElementById('rfKey').offsetParent!==null)",
                v => v?.Contains("true") == true, 500, 60);
        }

        if (!editorUp)
            c.Fail("themeRuleEditor", "点了「新增规则」但编辑弹窗没打开（或不可见）");
        var shotLightInput = Path.Combine(smokeDir, "09-light-input.png");
        await host.CapturePreviewAsync(shotLightInput);
        Log($"shot9b  = {shotLightInput} ({new FileInfo(shotLightInput).Length} B)");
        Log($"lightInput  = {await host.ExecuteScriptAsync(
            "(function(){var i=document.getElementById('rfKey'),s=getComputedStyle(i);"
            + "return 'bg='+s.backgroundColor+' border='+s.borderTopWidth+' '+s.borderTopColor;})()")}"
            + "  (expect bg=rgb(255, 255, 255) border≈1px rgb(198, 204, 215)；"
            + "150% 缩放下 Chromium 会把 1px 取整成 1 物理像素，读数是 0.667px)");
        // 浅色下两条选择条的底色也得一致（深色那边在 selBarBg 里量过）
        var lightBar = await BarCompareAsync(host);
        if (lightBar.StartsWith("FAIL|", StringComparison.Ordinal))
            c.Fail("lightSelBar", lightBar[5..]);
        else if (lightBar.StartsWith("SKIP|", StringComparison.Ordinal))
            c.Skip("lightSelBar", lightBar[5..]);
        else
            c.Log($"lightSelBar = {lightBar}  (expect OK|same=true，浅色都是 rgb(255, 255, 255))");

        // 取消必须真的把弹窗关掉（老脚本点完 #rfCancel 只睡 200 ms，从不断言 —— 审计 G 组「部分」）
        await host.ExecuteScriptAsync("document.getElementById('rfCancel').click()");
        await c.RequireHasAsync("ruleEditorCancel",
            "String(!document.getElementById('ruleMask').hidden)", "false", 4000);
        await host.ExecuteScriptAsync(
            "(function(){window.__dwBackFromRules&&window.__dwBackFromRules();return 'ok';})()");
        await c.RequireAsync("themeBackFromRules", "String(window.__dwView)",
            v => v is not null && !v.Contains("rules"), 6000);
        // 后面的步骤要继续在设置面板里点主题，重新打开
        await host.ExecuteScriptAsync("document.getElementById('menuSettings').click()");
        await c.RequireHasAsync("themeSettingsReopen",
            "String(!document.getElementById('settingsMask').hidden)", "true", 4000);

        // 切回深色并关面板，后面截图保持用户默认状态
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#themeSeg [data-mode=\\\"dark\\\"]');if(b)b.click();" +
            "var x=document.getElementById('setClose');if(x)x.click();return 'ok';})()");
        await c.RequireHasAsync("themeBackToDark",
            "String(document.documentElement.getAttribute('data-theme'))", "dark", 8000);
    }


    /// <summary>
    /// 主题来回切四次：耗时不许递增
    /// </summary>
    private static async Task SmokeThemeFlip(SmokeCtx c)
    {
        var host = c.Host;
        void Log(string line) => c.Log(line);

        // 主题切换走「整页重载」这条路：选完档位后页面请宿主重新导航 + 注入。
        // 回归点有三个 —— ①重载后主题确实是新的 ②数据还在 ③切 4 次不越来越慢。
        // 就地换肤那次实测 82 → 153 → 297 → 582 ms 逐次翻倍，所以才改成重载。
        // 判据：四次点击的耗时不能一次比一次大。曾经是 82 → 153 → 297 → 582 精确翻倍，
        // 根因是 renderModeTabs 全文档查 [data-mode]、每换一次肤就给外观按钮多绑一个监听。
        for (var i = 0; i < 4; i++)
        {
            var mode = i % 2 == 0 ? "light" : "dark";
            var swFlip = System.Diagnostics.Stopwatch.StartNew();
            await host.ExecuteScriptAsync(
                "(function(){var b=document.querySelector('#themeSeg [data-mode=\\\"" + mode + "\\\"]');" +
                "if(b)b.click();return 'ok';})()");
            // 量到页面**真的**切过去为止。以前量的是「发脚本到返回」，实测恒为 0 ms ——
            // 当年 82→153→297→582 的递增它一个都抓不到，那条判据等于没写。
            var switched = await c.RequireHasAsync("themeFlip" + i,
                "String(document.documentElement.getAttribute('data-theme'))", mode, 8000);
            swFlip.Stop();
            Log($"flip {i} -> {mode}  switched={switched}  {swFlip.ElapsedMilliseconds} ms"
                + "  (四次不许一次比一次大)");
        }
        Log($"statsFlip  = {await StatsAsync(host)}");
    }


    /// <summary>
    /// 最大化 / 还原，状态要回写到页面
    /// </summary>
    private static async Task SmokeWindow(SmokeCtx c)
    {
        var host = c.Host;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        // 最大化 / 还原：按钮走 postMessage → 宿主 ShowWindow，
        // 回来时宿主还要把状态写回页面（data-winmax 决定图标是方块还是叠框）。
        var winBefore = await StatsAsync(host);
        await host.ExecuteScriptAsync("document.getElementById('winMax').click()");
        await c.RequireHasAsync("winMaximize",
            "String(document.documentElement.getAttribute('data-winmax'))", "1", 6000);
        var shotMax = Path.Combine(smokeDir, "09-maximized.png");
        await host.CapturePreviewAsync(shotMax);
        Log($"shot9   = {shotMax} ({new FileInfo(shotMax).Length} B)");
        Log($"winmax  = {await host.ExecuteScriptAsync("document.documentElement.getAttribute('data-winmax')")}");
        Log($"statsMax= {await StatsAsync(host)}");
        await host.ExecuteScriptAsync("document.getElementById('winMax').click()");
        await c.RequireHasAsync("winRestore",
            "String(document.documentElement.getAttribute('data-winmax'))", "0", 6000);
        Log($"winmax2 = {await host.ExecuteScriptAsync("document.documentElement.getAttribute('data-winmax')")}");
        Log($"statsBack = {await StatsAsync(host)}  (before: {winBefore})");
    }


    /// <summary>
    /// 高级弹层（`#advancedMask`，审计 I 组整组零点击）。
    ///
    /// 只做**不联网、不真激活**的那几条：打开 / 关闭 / 遮罩外点、空激活码提交的本地提示、
    /// 未激活时点「规则库更新」的本地拒绝提示、`#advHelpBtn` 展开收起、「刷新有效期」按钮的显隐
    /// （本地许可存在才显示，未激活不显示；只读断言，**不点** —— 点了会联网调 `panzcli refresh`）。
    /// `#advGet` / `#advIntroUrl` / `#advRulesMsg` 里的跳转链接**不点** —— 点了会把用户的
    /// 系统浏览器拉起来。已激活时的取消确认只在真已激活的环境里验（否则 Skip）。
    /// </summary>
    private static async Task SmokeAdvanced(SmokeCtx c)
    {
        var host = c.Host;
        void Log(string line) => c.Log(line);

        await host.ExecuteScriptAsync("document.getElementById('menuAdvanced').click()");
        await c.RequireHasAsync("advMaskOpen",
            "String(!document.getElementById('advancedMask').hidden)", "true", 4000);
        // 打开只推本地状态（`panzcli status --json`，不联网）；状态到了按钮才可点
        await c.RequireAsync("advStateArrived",
            "String(!document.getElementById('advRulesUpgrade').disabled)",
            v => v?.Contains("true") == true, 10000, 120);

        var pill = ((await host.ExecuteScriptAsync(
            "String((document.getElementById('advLicPill')||{}).textContent||'').trim()")) ?? "").Trim('"');
        Log($"advOpen    = licPill=\"{pill}\"  (临时数据根里没有许可 → 期望「未激活」)");

        // 「刷新有效期」按钮：本地许可存在（已激活 / 已过期）才显示，未激活不显示。只读断言，不点。
        var refreshShown = ((await host.ExecuteScriptAsync(
            "String(!!document.getElementById('advRefresh') && !document.getElementById('advRefresh').hidden)")) ?? "").Trim('"');
        Log($"advRefresh = visible={refreshShown}  (licPill=\"{pill}\")");
        if (pill == "未激活" && refreshShown != "false")
            c.Fail("advRefreshHidden", "未激活时高级弹层的「刷新有效期」按钮不该显示");
        else if (pill != "未激活" && refreshShown != "true")
            c.Fail("advRefreshShown", $"本地许可状态「{pill}」时「刷新有效期」按钮应显示");

        var actDisabled = ((await host.ExecuteScriptAsync(
            "String(!!document.getElementById('advActivate').disabled)")) ?? "").Trim('"');
        if (pill == "未激活" && actDisabled == "true")
        {
            // 找不到随包 panzcli.exe 时激活按钮是灰的（点了也不会有反应），这一分支无从验
            c.Skip("advActivateEmpty", "本机没找到随包 panzcli.exe，激活按钮是灰的（要在发布目录里跑）");
            c.Skip("advRulesUpgradeReject", "本机没找到随包 panzcli.exe，规则库更新的未激活拒绝分支同样无从验");
            Log($"advDisabled= 激活按钮 disabled=true，licMsg=\"{await host.ExecuteScriptAsync(
                "String((document.getElementById('advLicMsg')||{}).textContent||'')")}\"");
        }
        else if (pill == "未激活")
        {
            // ① 空激活码提交：本地校验直接给提示，一个请求都不发
            await host.ExecuteScriptAsync("document.getElementById('advActivate').click()");
            await c.RequireAsync("advEmptyCodeMsg",
                "(function(){var m=document.getElementById('advLicMsg');"
                + "return String(!!m&&!m.hidden&&String(m.textContent||'').indexOf('请先填激活码')>=0);})()",
                v => v?.Contains("true") == true, 3000);
            Log($"advActivate= 空码提交 → \"{await host.ExecuteScriptAsync(
                "document.getElementById('advLicMsg').textContent")}\"");

            // ② 未激活点「规则库更新」：本地拒绝（先判 cli 在不在，再判激活态）
            await host.ExecuteScriptAsync("document.getElementById('advRulesUpgrade').click()");
            await c.RequireAsync("advRulesReject",
                "(function(){var m=document.getElementById('advRulesMsg');"
                + "return String(!!m&&!m.hidden&&String(m.textContent||'').length>0);})()",
                v => v?.Contains("true") == true, 3000);
            var rulesMsg = ((await host.ExecuteScriptAsync(
                "String(document.getElementById('advRulesMsg').textContent||'')")) ?? "").Trim('"');
            Log($"advRulesUp = \"{rulesMsg}\"");
            if (rulesMsg.Contains("未找到 panzcli.exe"))
                c.Skip("advRulesUpgradeReject", "本机没找到随包 panzcli.exe（不在发布目录？），未激活拒绝分支无从验");
            else if (!rulesMsg.Contains("请先激活高级功能"))
                c.Fail("advRulesRejectText", $"未激活时点规则库更新的提示不对：{rulesMsg}");
        }
        else
        {
            c.Skip("advActivateEmpty", $"本机许可状态是「{pill}」，空码提示分支不适用（冒烟不真的激活 / 取消激活）");
        }

        // ③ 取消激活确认框：只在真已激活时验「暂不取消」——**不点**确认，不发 deactivate
        if (pill.StartsWith("已激活", StringComparison.Ordinal))
        {
            await host.ExecuteScriptAsync("document.getElementById('advActivate').click()");
            await c.RequireHasAsync("advDeactMaskOpen",
                "String(!document.getElementById('advDeactMask').hidden)", "true", 3000);
            await host.ExecuteScriptAsync("document.getElementById('advDeactCancel').click()");
            await c.RequireHasAsync("advDeactCancelled",
                "String(!document.getElementById('advDeactMask').hidden)", "false", 3000);
            Log("advDeact   = 已激活 → 点取消激活弹确认 → 暂不取消（没发 deactivate）");
        }
        else
        {
            c.Skip("advDeactConfirm", $"许可状态「{pill}」没有可取消的激活，确认框无从验");
        }

        // ④ 「功能介绍」展开 / 收起
        await host.ExecuteScriptAsync("document.getElementById('advHelpBtn').click()");
        await c.RequireAsync("advHelpOpen",
            "(function(){return String(!document.getElementById('advHelpPanel').hidden"
            + "&& document.getElementById('advHelpBtn').getAttribute('aria-expanded')==='true');})()",
            v => v?.Contains("true") == true, 3000);
        await host.ExecuteScriptAsync("document.getElementById('advHelpBtn').click()");
        await c.RequireAsync("advHelpClose",
            "String(document.getElementById('advHelpPanel').hidden)", v => v?.Contains("true") == true, 3000);

        // ⑤ 外链只断言存在与文案，**不点**（点了会拉起系统浏览器）
        var links = ParseJsJson(await host.ExecuteScriptAsync(
            "(function(){var g=document.getElementById('advGet'),u=document.getElementById('advIntroUrl');"
            + "return JSON.stringify({get:g?String(g.textContent||'').trim():null,"
            + "  intro:u?String(u.textContent||'').trim():null});})()"));
        var getText = links?["get"]?.GetValue<string>();
        var introText = links?["intro"]?.GetValue<string>();
        Log($"advLinks   = advGet=\"{getText}\" advIntroUrl=\"{introText}\"  (只读，不点：外链会开系统浏览器)");
        if (string.IsNullOrEmpty(getText) || string.IsNullOrEmpty(introText))
            c.Fail("advLinks", "高级弹层里的外链入口文字取不到（控件没了？）");

        // ⑥ #advClose 关闭
        await host.ExecuteScriptAsync("document.getElementById('advClose').click()");
        await c.RequireHasAsync("advMaskClosed",
            "String(!document.getElementById('advancedMask').hidden)", "false", 4000);

        // ⑦ 再开一次 → 遮罩外点（监听的是 mousedown，只能派发 mousedown）
        await host.ExecuteScriptAsync("document.getElementById('menuAdvanced').click()");
        await c.RequireHasAsync("advMaskReopen",
            "String(!document.getElementById('advancedMask').hidden)", "true", 4000);
        await host.ExecuteScriptAsync(
            "document.getElementById('advancedMask').dispatchEvent("
            + "new MouseEvent('mousedown',{bubbles:true,cancelable:true}))");
        await c.RequireHasAsync("advMaskOutsideClose",
            "String(!document.getElementById('advancedMask').hidden)", "false", 4000);
    }


    /// <summary>
    /// 标题栏四个弹层互斥：依次点「设置 / 高级 / 帮助 / 关于」时，任一时刻只能有一个遮罩可见。
    /// 以前只有设置 ↔ 高级互相关，点「帮助」或「关于」会叠在已开的弹层上面。
    /// </summary>
    private static async Task SmokeMenuPanels(SmokeCtx c)
    {
        var host = c.Host;
        void Log(string line) => c.Log(line);

        var menus = new[]
        {
            ("menuSettings", "settingsMask"), ("menuAdvanced", "advancedMask"),
            ("menuHelp", "helpMask"), ("menuAbout", "aboutMask")
        };
        foreach (var (menu, mask) in menus)
        {
            await host.ExecuteScriptAsync($"document.getElementById('{menu}').click()");
            var visible = await c.RequireHasAsync("menuPanel_" + mask,
                "String(!document.getElementById('" + mask + "').hidden)", "true", 4000);
            foreach (var (_, other) in menus)
            {
                if (other == mask) continue;
                await c.RequireHasAsync("menuExclusive_" + mask + "_" + other,
                    "String(!document.getElementById('" + other + "').hidden)", "false", 4000);
            }
            Log($"menu {menu} -> {mask} visible={visible}（其余三个均关闭）");
        }
        // 最后停在「关于」上，关掉它，别把遮罩留给下一段
        await host.ExecuteScriptAsync("document.getElementById('aboutClose').click()");
        await c.RequireHasAsync("menuPanelsClosed",
            "String(!document.getElementById('aboutMask').hidden)", "false", 4000);
    }


    /// <summary>
    /// 扫描按钮 → 弹框 → 消息桥 → 小目录真扫 → 完成框「留在此页」
    ///
    /// 全盘扫描那一次已经在「全盘扫描」段走真实 UI 了（`#scOk` + `#doneGo`），
    /// 这里用小目录（C:\Windows\Fonts）验「postMessage 直连 + 跨卷互斥被拒」，
    /// 完成框这一轮先后点 `#doneStay` 与右上角 X `#doneClose`：**不跳转**、屏幕上的快照一像素不动。
    /// </summary>
    private static async Task SmokeScanBridge(SmokeCtx c)
    {
        var host = c.Host;
        void Log(string line) => c.Log(line);

        // 点「扫描」按钮 —— 这一段只验「按钮 → 弹框」。真正发扫描要再点一次「确定」。
        await host.ExecuteScriptAsync(
            "(function(){document.body.scrollTop=0;var b=document.getElementById('scanBtn');if(!b)return 'no-btn';b.click();return 'clicked';})()");
        var dlgUp = await c.RequireHasAsync("bridgeDlgUp",
            "String(!document.getElementById('scanMask').hidden)", "true", 4000);
        Log($"scanBtn    = \"{await host.ExecuteScriptAsync("document.getElementById('scanBtn').textContent")}\""
            + $"  dlg={dlgUp}  (expect 弹框出现、按钮文案此时还没变)");

        // 取消：不能因为点了按钮就把整盘扫一遍
        await host.ExecuteScriptAsync("document.getElementById('scCancel').click()");
        await c.RequireHasAsync("bridgeDlgCancel",
            "String(!document.getElementById('scanMask').hidden)", "false", 4000);

        // 后半条链（postMessage → 宿主扫描 → 完成回推）用小目录走一遍：
        // 全盘上面已经扫过了，这里只验链路通不通，不重复花十几秒。
        // 反斜杠用 (char)92 拼 —— 这个工具链会把字面量 "\\" 折成 "/"。
        var smallRoot = "C:" + (char)92 + "Windows" + (char)92 + "Fonts";
        var logMark = c.LogMark();
        await host.ExecuteScriptAsync(
            "window.chrome.webview.postMessage({action:'scan',root:"
            + JsonText.Quote(smallRoot) + ",elevate:false})");
        // 紧接着发第二条：第一条还在跑，这条必须被拒（跨卷互斥，原来单独占一段 2.5 s）
        await host.ExecuteScriptAsync(
            "window.chrome.webview.postMessage({action:'scan',root:"
            + JsonText.Quote(smallRoot) + ",elevate:false})");

        var started = await c.RequireHasAsync("bridgeScanStarted",
            "document.getElementById('scanBtn').textContent", "扫描中", 10000);
        var finished = await c.RequireAsync("bridgeScanFinished",
            "document.getElementById('scanBtn').textContent",
            v => v is not null && v.Contains("扫描") && !v.Contains("扫描中"), 90000, 200);

        // 扫完会弹「扫描完成」框（state:'done' 带 prompt）：点「留在此页」——
        // 视图和屏幕上的快照都不许动（新快照只进下拉，等用户自己点）。
        await c.RequireHasAsync("bridgeDoneDialog",
            "String(!document.getElementById('doneMask').hidden)", "true", 6000);

        // 判据的基准取在**弹框已经出来之后**：弹框弹出那一刻清单已经刷新过
        //（`syncSnapListAfterScan` 让新快照先出现在下拉里，这是设计行为）。
        // 这里量的是「点『留在此页』这个动作本身」不许换画面。
        // 注意：这一轮扫的是子目录（Fonts），清单换成子目录那一条，屏幕上那份快照
        // 本来就可能被重贴标签 —— 那是冒烟用子目录探针的副作用，不是这个按钮的行为。
        var beforeView = ((await host.ExecuteScriptAsync("String(window.__dwView)")) ?? "").Trim('"');
        var beforeSnapTxt = ((await host.ExecuteScriptAsync(
            "(document.getElementById('snapTxt')||{}).textContent||''")) ?? "").Trim('"');
        await host.ExecuteScriptAsync("document.getElementById('doneStay').click()");
        await c.RequireHasAsync("bridgeDoneStayClosed",
            "String(!document.getElementById('doneMask').hidden)", "false", 4000);
        var afterView = ((await host.ExecuteScriptAsync("String(window.__dwView)")) ?? "").Trim('"');
        var afterSnapTxt = ((await host.ExecuteScriptAsync(
            "(document.getElementById('snapTxt')||{}).textContent||''")) ?? "").Trim('"');
        if (afterView != beforeView || afterSnapTxt != beforeSnapTxt)
            c.Fail("doneStayKeepsScreen",
                $"点「留在此页」却切了画面：view {beforeView}→{afterView}，snapTxt「{beforeSnapTxt}」→「{afterSnapTxt}」");
        Log($"doneStay   = view {beforeView}→{afterView}，snapTxt 未变={afterSnapTxt == beforeSnapTxt}"
            + "  (expect 不跳转)");

        // 完成框右上角 X（#doneClose）：与「留在此页」调的是同一个 closeDoneDialog，
        // 但绑定是单独一条 —— 再扫一次小目录，弹出完成框后点 X，断言框关掉且画面不动。
        await host.ExecuteScriptAsync(
            "window.chrome.webview.postMessage({action:'scan',root:"
            + JsonText.Quote(smallRoot) + ",elevate:false})");
        await c.RequireHasAsync("bridgeXScanStarted",
            "document.getElementById('scanBtn').textContent", "扫描中", 10000);
        await c.RequireAsync("bridgeXScanFinished",
            "document.getElementById('scanBtn').textContent",
            v => v is not null && v.Contains("扫描") && !v.Contains("扫描中"), 90000, 200);
        await c.RequireHasAsync("bridgeXDoneDialog",
            "String(!document.getElementById('doneMask').hidden)", "true", 6000);
        var beforeXView = ((await host.ExecuteScriptAsync("String(window.__dwView)")) ?? "").Trim('"');
        var beforeXSnapTxt = ((await host.ExecuteScriptAsync(
            "(document.getElementById('snapTxt')||{}).textContent||''")) ?? "").Trim('"');
        await host.ExecuteScriptAsync("document.getElementById('doneClose').click()");
        await c.RequireHasAsync("bridgeDoneXClosed",
            "String(!document.getElementById('doneMask').hidden)", "false", 4000);
        var afterXView = ((await host.ExecuteScriptAsync("String(window.__dwView)")) ?? "").Trim('"');
        var afterXSnapTxt = ((await host.ExecuteScriptAsync(
            "(document.getElementById('snapTxt')||{}).textContent||''")) ?? "").Trim('"');
        if (afterXView != beforeXView || afterXSnapTxt != beforeXSnapTxt)
            c.Fail("doneXKeepsScreen",
                $"点完成框 X 却切了画面：view {beforeXView}→{afterXView}，snapTxt「{beforeXSnapTxt}」→「{afterXSnapTxt}」");
        Log($"doneClose  = view {beforeXView}→{afterXView}，snapTxt 未变={afterXSnapTxt == beforeXSnapTxt}"
            + "  (expect 框关掉 / 不跳转)");

        var rejected = c.LogTail(logMark).Contains("被拒");
        if (!rejected)
            c.Fail("scanBridgeReject", "第二条扫描请求没被拒（跨卷互斥失灵，日志里没有「被拒」）");
        Log($"scanBridge = dlg={dlgUp} started={started} finished={finished}"
            + $" rejected={rejected}  (expect 全 True：按钮→弹框→消息桥→扫描→完成→互斥)");
    }


    /// <summary>
    /// 复核确认：写规则 + 删 pending 必须同一事务
    /// </summary>
    private static async Task SmokeConfirm(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        void Log(string line) => c.Log(line);

        // 复核确认：必须「写规则 + 删 pending」同时见效（一个事务）。
        // 复核页还没有，这里直接发页面那条消息，走的是真实的 JS → C# → 事务 路径。
        long pendingBefore, pendingAfter, rulesBefore, rulesAfter;
        using (var probe = Store.Open(db))
        {
            pendingBefore = probe.CountPending();
            rulesBefore = probe.CountAppMapRules("C");
        }

        // 确认对象必须取自当前快照的 pending。写死一条路径的话，那条要是本来就不在
        // pending 里（比如这次扫的是 C:\Windows\Fonts），判据永远显示 0 变化，
        // 看着像事务坏了 —— 上一轮就是这么误判了一次。
        var pendingPath = string.Empty;
        using (var probe = Store.Open(db))
        {
            var rows = probe.ReadPendingAll();
            if (rows.Count > 0)
                pendingPath = rows[0].Path;
        }

        // 这条路径上原本可能就有一条规则 —— 必须在 upsert **之前**读，
        // 之后读到的就是我们刚写进去的那条，等于自己还原自己。
        var confirmKey = pendingPath.Length > 0
            ? pendingPath.Trim().ToLowerInvariant().TrimEnd('\\')
            : string.Empty;
        AppMapRuleRow? confirmPrior = null;
        if (confirmKey.Length > 0)
        {
            using var probe = Store.Open(db);
            var priorRows = probe.ReadAppMapRules("C")
                .Where(x => x.Key == confirmKey && !x.IsPattern).ToList();
            if (priorRows.Count > 0)
                confirmPrior = priorRows[0];
        }

        if (pendingPath.Length == 0)
        {
            c.Skip("confirm", "这份快照没有 pending，事务无从验");
        }
        else
        {
            await host.ExecuteScriptAsync(
                "window.chrome.webview.postMessage({action:'upsert',path:"
                + JsonText.Quote(pendingPath)
                + ",app:'性能日志',cat:'系统组件',form:'app'})");
            // 等事务真的落了库（pending 减一条），不睡 900 ms
            await c.RequireDbAsync("confirmTx", p => p.CountPending() < pendingBefore, 10000);
        }

        using (var probe = Store.Open(db))
        {
            pendingAfter = probe.CountPending();
            rulesAfter = probe.CountAppMapRules("C");
        }

        Log($"confirm    = pending {pendingBefore}→{pendingAfter}  rules {rulesBefore}→{rulesAfter}"
            + "  (期望 pending 减 1、rules 加 1)");

        // 验完把这条临时规则收掉。不收的话每跑一次冒烟就永久往库里写一条
        // 「某目录 → 性能日志」，跑得越多越脏；之前那条 c:\program files → 性能日志 就是这么来的。
        if (confirmKey.Length > 0)
        {
            try
            {
                using var probe = Store.Open(db);
                probe.DeleteAppMapRule("C", confirmKey, false);
                if (confirmPrior is not null)
                {
                    var r = confirmPrior.Value;
                    probe.UpsertAppMapRule("C", confirmKey, false, r.Form, r.App, r.Cat, r.Note);
                }

                Log($"confirmUndo = rules → {probe.CountAppMapRules("C")}  (expect 回到 {rulesBefore})");
            }
            catch (Exception ex)
            {
                Log($"confirmUndo FAILED: {ex.Message}");
            }
        }
    }


    /// <summary>
    /// 重算归属：幂等、改规则生效、撤销复原、不建新快照
    /// </summary>
    private static async Task SmokeReclassify(SmokeCtx c)
    {
        var db = c.Db;
        var root = c.Root;
        void Log(string line) => c.Log(line);

        // ---- 重算归属：改规则不该重扫，也不该多出一份快照 ----
        // 判据一：同一份快照 + 同一套规则连算两遍，归属指纹必须完全一致（幂等）。
        //         不能拿「扫描刚建出来的」那份当基准 —— 这一步之前 confirm 刚加过一条规则，
        //         那份快照是按旧规则 build 的，比出来必然是 False：那是执行顺序的问题，不是 bug。
        // 判据二：加一条规则 → 重算 → 那个目录真的换了应用；撤销 → 指纹回到基准值。
        // 判据三：重算前后 snapshots 数量不变（这是用户明确要求的：不多快照）。
        string rcFp1 = "", rcPath = "", rcApp = "", rcUndo = "";
        long rcSnap = 0, rcSnapAfter = 0;
        try
        {
            using var store = Store.Open(db);
            // 命令行传进来的 root 可能被规范成正斜杠（日志里能看到 C:/Windows/Fonts），
            // 而快照的 root 一律是反斜杠 —— 不换回来永远查不到。
            var rcRoot = root.Replace('/', '\\');
            if (!rcRoot.EndsWith('\\')) rcRoot += "\\";
            if (store.LatestDoneByRoot().TryGetValue(rcRoot, out var snap))
            {
                rcSnap = snap.Id;

                // 先算一遍，把结果当基准（这一步同时把「上一轮遗留的规则差异」抹平）
                Reclassify.Run(store, snap.Id, LoadMap(store, "C"), evidenceDir: "");
                rcFp1 = store.AttributionFingerprint(snap.Id);

                var rcWatch = System.Diagnostics.Stopwatch.StartNew();
                var rcResult = Reclassify.Run(store, snap.Id, LoadMap(store, "C"));
                rcWatch.Stop();

                var rcFp2 = store.AttributionFingerprint(snap.Id);
                Log($"reclassify = dirs={rcResult.DirCount} written={rcResult.Written}"
                    + $" identical={rcFp1 == rcFp2} @ {rcWatch.ElapsedMilliseconds} ms"
                    + "  (identical 必须是 True)");

                rcPath = store.FirstUnownedPath(snap.Id) ?? string.Empty;
                if (rcPath.Length > 3)          // 卷根不作试验对象，会整盘归成一个应用
                {
                    var rcKey = rcPath.ToLowerInvariant().TrimEnd('\\');

                    // 这条路径上可能本来就有一条规则（「无归属」只代表没有 appId，
                    // wide 容器也满足）。不先备份的话，upsert 会覆盖它、delete 会删掉它，
                    // 等于每跑一次冒烟就从库里吃掉一条容器规则 —— 之前就是这么丢的。
                    var priorRows = store.ReadAppMapRules("C")
                        .Where(x => x.Key == rcKey && !x.IsPattern).ToList();
                    AppMapRuleRow? prior = priorRows.Count > 0 ? priorRows[0] : null;

                    store.UpsertAppMapRule("C", rcKey, false, "app", "冒烟重算应用", "其他", null);
                    Reclassify.Run(store, snap.Id, LoadMap(store, "C"), evidenceDir: "");
                    rcApp = store.AttributionAppOf(snap.Id, rcPath) ?? string.Empty;

                    store.DeleteAppMapRule("C", rcKey, false);
                    if (prior is not null)
                    {
                        var r = prior.Value;
                        store.UpsertAppMapRule("C", rcKey, false, r.Form, r.App, r.Cat, r.Note);
                    }

                    Reclassify.Run(store, snap.Id, LoadMap(store, "C"), evidenceDir: "");
                    rcUndo = store.AttributionFingerprint(snap.Id) == rcFp1 ? "restored" : "DIFF";
                }

                rcSnapAfter = store.LatestDoneByRoot()[rcRoot].Id;
            }
        }
        catch (Exception ex)
        {
            Log($"reclassify FAILED: {ex.Message}");
        }

        Log($"reclassSet  = path={rcPath} app={rcApp}  (expect 冒烟重算应用)");
        Log($"reclassUndo = {rcUndo}  (expect restored)");
        Log($"rcSnapshot  = {rcSnap}→{rcSnapAfter}  (expect 不变：重算不建新快照)");

        // 真正的等价性证明：同一批目录行 + 同一套规则，「重算」和「从头 build」
        // 必须给出逐字节相同的归属。上面那次只在 Fonts（1 个目录）上验过，太薄。
        try
        {
            using var store = Store.Open(db);
            if (store.LatestDoneByRoot().TryGetValue("C:\\", out var big))
            {
                var mapC = LoadMap(store, "C");
                var dirsC = Reclassify.LoadDirRecs(store, big.Id);
                var headerC = store.SnapshotHeader(big.Id)!.Value;

                // 这份快照在上一步已经被重算过（撤销那一步就是最后一次 Run），
                // 归属就是「按当前规则重算」的结果 —— 不必再跑一遍（单次 2.2 s / 8 万目录）。
                // 只有试验对象不是这份快照时（扫的是子目录 root）才补跑。
                if (rcSnap != big.Id)
                    Reclassify.Run(store, big.Id, mapC, evidenceDir: "");
                var fpReclass = store.AttributionFingerprint(big.Id);

                var built = BuildStep.Run(store, dirsC, mapC,
                    (IReadOnlyDictionary<string, long>?)null, headerC.Mode, headerC.Engine);
                var fpBuild = store.AttributionFingerprint(built.SnapshotId);

                Log($"reclassBuild = dirs={dirsC.Count} 重算vsbuild={fpReclass == fpBuild}"
                    + $" reused={rcSnap == big.Id}  (必须是 True)");
            }
            else
            {
                c.Skip("reclassBuild", "库里没有 C:\\ 的快照");
            }
        }
        catch (Exception ex)
        {
            Log($"reclassBuild FAILED: {ex.Message}");
        }
    }


    /// <summary>
    /// 规则页骨架：盘符 / 返回按钮 / 页签 / 表头吸顶
    /// </summary>
    private static async Task SmokeRulesPage(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        // ---- 规则页：暂存 + 保存 ----
        // 全部走页面上的真实控件（点菜单 → 填输入框 → 点保存 → 选重建方式），
        // 不直接调宿主函数 —— 只有这样才能证明「按钮 → 消息桥 → 规则表」整条链是通的。
        //
        // 三段：
        //   ① 增 / 改 / 删三种状态都能在页面上显示，且**都不进库**
        //   ② 点保存 → 弹重建选择 → 选「先不重建」→ 才真正落库
        //   ③ 全部改动都还原，跑完库里的规则条数必须回到原值
        using (var probe = Store.Open(db))
        {
            c.RuleBase = probe.CountAppMapRules("C");
            c.CatBase = probe.ReadAppMapCategories().Count;
        }

        await host.ExecuteScriptAsync("document.getElementById('menuRules').click()");
        await c.RequireHasAsync("rulesViewOpen", "String(window.__dwView)", "rules", 6000);
        // rows/cats 不在这里量：默认落在「待复核」时，藏着的那两张表按脏标记延后渲染
        // 说明文案（`#rlTitle` / `#rlDesc`）以前读的是 `#rlScope` —— 那个 id 早就不存在了
        // （2026-12-26 审计第 5 条），现在读真节点并纳入比对。
        var rlTitle = ((await host.ExecuteScriptAsync(
            "String((document.getElementById('rlTitle')||{}).textContent||'').trim()")) ?? "").Trim('"');
        var rlDesc = ((await host.ExecuteScriptAsync(
            "String((document.getElementById('rlDesc')||{}).textContent||'').trim()")) ?? "").Trim('"');
        Log($"rulesView  = view={await host.ExecuteScriptAsync("String(window.__dwView)")}"
            + $" title=\"{rlTitle}\" desc=\"{rlDesc}\""
            // 规则页也要有那排盘符（没有「全部卷」），返回按钮只在这一页露出
            + $" pills={await host.ExecuteScriptAsync(
                "String(document.querySelectorAll('#volSwitch .vol-pill').length)")}"
            + $" allVol={await host.ExecuteScriptAsync(
                "String(document.querySelectorAll('#volSwitch [data-vol=\"\"]').length)")}"
            + $" back={await host.ExecuteScriptAsync(
                "String(!document.getElementById('rlBack').hidden)")}"
            + "  (expect 标题属于四栏之一 / 描述非空 / pills>0 / 0 / true)");
        if (rlTitle.Length == 0 || rlDesc.Length == 0)
            c.Fail("rulesPageMeta", $"规则页标题或栏说明是空的：title=\"{rlTitle}\" desc=\"{rlDesc}\"");
        var shotRules = Path.Combine(smokeDir, "10-rules.png");
        await host.CapturePreviewAsync(shotRules);
        Log($"shot10  = {shotRules} ({new FileInfo(shotRules).Length} B)");

        // 进规则页默认落在哪一栏：有待复核就该落在「待复核」。
        // 盘符上的红点也量一下（规则页才显示，首页那排不显示）。
        Log($"rulesDefault = tab={await host.ExecuteScriptAsync(
            "String((document.querySelector('#rlTabs .rl-tab.is-on')||{dataset:{}}).dataset.tab)")}"
            + $" pends={await host.ExecuteScriptAsync(
                "String(document.querySelectorAll('#rlPendRows tr').length)")}"
            + $" byVol={await host.ExecuteScriptAsync(
                "JSON.stringify(window.__dwPendByVol||null)")}"
            + $" badges={await host.ExecuteScriptAsync(
                "(function(){var out=[];var ps=document.querySelectorAll('#volSwitch .vol-pill');"
                + "for(var i=0;i<ps.length;i++){var b=ps[i].querySelector('.vp-badge');"
                + "out.push((ps[i].dataset.vol||'?')+'='+(b&&!b.hidden?b.textContent:'-'));}"
                + "return out.join(' ');})()")}"
            + "  (expect pending / >0 / C 盘有数字)");

        // 后面的滚动判据是量规则表的，先切回「规则」栏。
        // 隐藏的表按脏标记延后渲染，所以 rows/cats 只能在这之后量 —— 顺便验证补渲染。
        await host.ExecuteScriptAsync(
            "document.querySelector('#rlTabs [data-tab=\"rules\"]').click()");
        // 空库时表里本来就没行，别白等 —— 只有库里有规则才值得等渲染
        if (c.RuleBase > 0)
            await c.RequireAsync("rulesTabRows", "String(document.querySelectorAll('#rlRows tr').length)",
                v => v is not null && v.Trim('"') != "0", 6000);
        else
            await Task.Delay(200);
        // 「规则」栏切过去之后，标题 / 说明要跟着栏走（同一份 TAB_META 渲染）
        var rulesTabTitle = ((await host.ExecuteScriptAsync(
            "String((document.getElementById('rlTitle')||{}).textContent||'').trim()")) ?? "").Trim('"');
        if (rulesTabTitle != "规则")
            c.Fail("rulesTabTitle", $"切到「规则」栏后 #rlTitle 是「{rulesTabTitle}」");
        // 判据是「表里的行数 == 库里的条数」。原来写死 expect 273（那是某次全盘的数），
        // 冒烟库只有几条，这条永远不成立 —— 等于没判。
        Log($"tabRules   = rows={await host.ExecuteScriptAsync(
            "String(document.querySelectorAll('#rlRows tr').length)")}"
            + $" db={c.RuleBase}  (expect 相等)");
        await host.ExecuteScriptAsync(
            "document.querySelector('#rlTabs [data-tab=\"cats\"]').click()");
        await c.RequireAsync("catsTabRows", "String(document.querySelectorAll('#rlCats li').length)",
            v => v is not null && v.Trim('"') != "0", 6000);
        var catsTabTitle = ((await host.ExecuteScriptAsync(
            "String((document.getElementById('rlTitle')||{}).textContent||'').trim()")) ?? "").Trim('"');
        Log($"tabCats    = cats={await host.ExecuteScriptAsync(
            "String(document.querySelectorAll('#rlCats li').length)")}"
            + $" db={c.CatBase}  title=\"{catsTabTitle}\"  (expect 相等 / 分类)");
        if (catsTabTitle != "分类")
            c.Fail("catsTabTitle", $"切到「分类」栏后 #rlTitle 是「{catsTabTitle}」");
        await host.ExecuteScriptAsync(
            "document.querySelector('#rlTabs [data-tab=\"rules\"]').click()");
        await Task.Delay(200);

        // 只在表格区域滚：body 不滚、面板头不动、表头吸顶。
        // 判据全在滚动之后量 —— 滚之前量什么都「没动」。
        var scrollBox = await host.ExecuteScriptAsync(
            // 量的是 th 不是 thead：粘的是 th，thead 那个盒子照样跟着表格走
            "(function(){var pane=document.getElementById('rlRulesPane');"
            + "var head=document.querySelector('.rl-head');"
            + "var th=document.querySelector('.rl-table thead th');"
            + "var head0=head.getBoundingClientRect().top, th0=th.getBoundingClientRect().top;"
            + "pane.scrollTop=400;"
            + "return 'bodyOv='+getComputedStyle(document.body).overflowY"
            + "+' paneOv='+getComputedStyle(pane).overflowY"
            + "+' canScroll='+(pane.scrollHeight>pane.clientHeight)"
            + "+' scrolled='+pane.scrollTop"
            + "+' headFixed='+(Math.abs(head.getBoundingClientRect().top-head0)<0.5)"
            + "+' theadFixed='+(Math.abs(th.getBoundingClientRect().top-th0)<0.5)"
            + "+' bodyScroll='+document.body.scrollTop;})()");
        // 规则只有几条时表格滚不动，「表头吸顶」就等于没验到 —— 别让它冒充通过
        if (scrollBox is not null && scrollBox.Contains("canScroll=false"))
            c.Skip("scrollBox", "规则表太短滚不动，表头吸顶没被真正验到");
        else
            Log($"scrollBox  = {scrollBox}  (expect canScroll=true / headFixed=true / theadFixed=true)");
        var shotScrolled = Path.Combine(smokeDir, "15-rules-scrolled.png");
        await host.CapturePreviewAsync(shotScrolled);
        Log($"shot15  = {shotScrolled} ({new FileInfo(shotScrolled).Length} B)");
        await host.ExecuteScriptAsync("document.getElementById('rlRulesPane').scrollTop=0");
    }


    /// <summary>
    /// 规则页：种子数据 + 重建弹框 + 编辑弹窗（应用选择框 / 形态键盘）
    /// </summary>
    private static async Task SmokeRuleEdit(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        // 空库上「从列表里选应用」这条路走不到（0 个 app，下拉是空的）。
        // 塞两条只在这个临时库里存在的规则，让选择框那条判据每轮都能真跑。
        try
        {
            using (var probe = Store.Open(db))
            {
                if (probe.CountAppMapRules("C") == 0)
                {
                    probe.UpsertAppMapRule("C", "c:////_smoke////seed-1", false, "app", "微信", "社交与通讯", null);
                    probe.UpsertAppMapRule("C", "c:////_smoke////seed-2", false, "app", "画图", "媒体与资讯", null);
                    Log("seed       = 空库，塞了 2 条示例规则（只在临时库里）");
                }
            }
        }
        catch (Exception ex)
        {
            Log($"seed FAILED: {ex.Message}");
        }

        // 右上角那颗按钮在规则页是「重建 X 盘」：点它只问重建范围，不扫描、不写规则
        Log($"buildBtn   = \"{await host.ExecuteScriptAsync(
            "document.getElementById('scanBtn').textContent")}\"  (expect 重建 C 盘)");
        await host.ExecuteScriptAsync("document.getElementById('scanBtn').click()");
        await c.RequireHasAsync("buildDialogOpen",
            "String(!document.getElementById('rebuildMask').hidden)", "true", 4000);
        Log($"buildDlg   = hidden={await host.ExecuteScriptAsync(
            "String(document.getElementById('rebuildMask').hidden)")}"
            + $" mode={await host.ExecuteScriptAsync(
                "String(document.getElementById('rebuildMask').dataset.mode)")}"
            + $" opts={await host.ExecuteScriptAsync(
                "String([].filter.call(document.querySelectorAll('#rbOpts .rb-opt'),"
                + "function(x){return x.offsetParent!==null}).length)")}"
            + $" title={await host.ExecuteScriptAsync(
                "document.getElementById('rbTitle').textContent")}"
            + $" ok={await host.ExecuteScriptAsync(
                "document.getElementById('rbOk').textContent")}"
            + "  (expect false / build / 2 / \"重建 C 盘\" / 重建：重建没有「先不重建」那一项)");
        var shotBuild = Path.Combine(smokeDir, "17-build-dialog.png");
        await host.CapturePreviewAsync(shotBuild);
        Log($"shot17  = {shotBuild} ({new FileInfo(shotBuild).Length} B)");

        // 真跑一次「只重建最新一份」：不写规则，只重算归属
        long rulesBeforeBuild;
        using (var probe = Store.Open(db))
            rulesBeforeBuild = probe.CountAppMapRules("C");

        await host.ExecuteScriptAsync("document.getElementById('rbOk').click()");
        // 重建只重算归属、不写规则：等 toast 出来就算跑完了（原来睡 1.8 s）
        await c.RequireAsync("buildRunToast", "String((document.getElementById('appToast')||{}).textContent||'')",
            v => v is not null && v.Trim('"').Length > 0, 20000);
        long rulesAfterBuild;
        using (var probe = Store.Open(db))
            rulesAfterBuild = probe.CountAppMapRules("C");
        Log($"buildRun   = rules {rulesBeforeBuild}→{rulesAfterBuild}  (expect 不变)  "
            + $"toast={await host.ExecuteScriptAsync(
                "String((document.getElementById('appToast')||{}).textContent||'')")}");
        if (rulesAfterBuild != rulesBeforeBuild)
            c.Fail("buildRunRules", $"「重建」不该写规则：{rulesBeforeBuild}→{rulesAfterBuild}");

        // 弹框必须真的关掉再点「新增」—— 遮罩还在时点是点在遮罩上，编辑弹窗不会打开。
        await c.RequireHasAsync("buildDlgClosed",
            "String(!document.getElementById('rebuildMask').hidden)", "false", 15000);

        // ①-a 新增：路径故意用正斜杠，让宿主那边做归一化（/ → \、转小写、去尾反斜杠）
        //
        // 这里必须**重试点击**：openEditor 开头是 `if (saving) return`，
        // 上一步全盘重建还在收尾时点它会被直接丢掉 —— 弹窗永远不打开，
        // 后面填进去的值全落在隐藏表单上，保存按钮一直是 off（实测白吃 5 秒超时）。
        var editorOpen = false;
        var attempt = 0;
        for (; attempt < 60 && !editorOpen; attempt++)
        {
            await host.ExecuteScriptAsync("document.getElementById('rlAddRule').click()");
            // 这里不走 WaitHasAsync：重试期间的「没打开」是正常现象，
            // 走那条路径会往报告里刷一串 400 ms 超时噪声。
            editorOpen = (await host.ExecuteScriptAsync(
                "String(!document.getElementById('ruleMask').hidden &&"
                + " document.getElementById('rfKey').offsetParent!==null)"))?.Contains("true") == true;
            if (!editorOpen)
                await Task.Delay(200);
        }

        if (!editorOpen)
            c.Fail("ruleEditorOpen", "点了「新增规则」但编辑弹窗没打开 / 不可见（重建一直没收尾？）");
        else
            Log($"rfEdit     = 编辑弹窗已打开（可见），重试 {attempt} 次  (expect True)");

        await host.ExecuteScriptAsync(
            "(function(){document.getElementById('rfKey').value='C:/PanzSmoke/TestRule';"
            + "document.getElementById('rfApp').value='冒烟测试应用';return 'ok';})()");

        // 主体名选择框：列出已有主体（跨卷去重）、输入筛选、点选、添加新主体。
        // 以前这一整串只拼进一条日志（`(expect …)` 靠人读），坏了不卡门（2026-12-26 审计第 9 条）：
        // 现在每一步都是一个可判定的断言。
        var combo = ParseJsJson(await host.ExecuteScriptAsync(
            "(function(){var i=document.getElementById('rfApp');"
            + "i.focus(); i.value=''; i.dispatchEvent(new Event('input'));"
            + "var all=document.querySelectorAll('#rfAppList .rl-combo-item').length;"
            + "i.value='微'; i.dispatchEvent(new Event('input'));"
            + "var filtered=document.querySelectorAll('#rfAppList .rl-combo-item').length;"
            + "var first=document.querySelector('#rfAppList .rl-combo-item');"
            + "var firstTxt=first?String(first.textContent||'').trim():'-';"
            + "if(first){first.click();}"
            + "var picked=String(i.value||'');"
            + "var reOpen=!document.getElementById('rfAppList').hidden;"
            + "i.value='冒烟新应用'; document.getElementById('rfAppAdd').click();"
            + "var added=String(i.value||'');"
            + "i.value='冒烟新应用'; i.dispatchEvent(new Event('input'));"
            + "var hasNew=!!document.querySelector('#rfAppList .rl-combo-item[data-name=\"冒烟新应用\"]');"
            + "i.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true}));"
            + "var reOpenAfterEsc=!document.getElementById('rfAppList').hidden;"
            + "i.value='冒烟测试应用';"
            + "return JSON.stringify({all:all,filtered:filtered,first:firstTxt,picked:picked,"
            + "  reOpen:reOpen,added:added,hasNew:hasNew,reOpenAfterEsc:reOpenAfterEsc});})()"));
        var comboAll = combo?["all"]?.GetValue<int>() ?? -1;
        var comboFiltered = combo?["filtered"]?.GetValue<int>() ?? -1;
        var comboFirst = combo?["first"]?.GetValue<string>() ?? "";
        var comboPicked = combo?["picked"]?.GetValue<string>() ?? "";
        var comboReOpen = combo?["reOpen"]?.GetValue<bool>() == true;
        var comboAdded = combo?["added"]?.GetValue<string>() ?? "";
        var comboHasNew = combo?["hasNew"]?.GetValue<bool>() == true;
        var comboReOpenAfterEsc = combo?["reOpenAfterEsc"]?.GetValue<bool>() == true;
        Log($"appCombo   = all={comboAll} filtered={comboFiltered} first=\"{comboFirst}\" picked=\"{comboPicked}\""
            + $" reOpen={comboReOpen} added=\"{comboAdded}\" hasNew={comboHasNew}"
            + $" escClosed={!comboReOpenAfterEsc}");
        if (comboAll <= 0)
            c.Fail("rfAppListAll", $"主体下拉一个候选项都没有：all={comboAll}");
        if (comboFiltered < 1)
            c.Fail("rfAppListFilter", $"输入「微」之后下拉没有筛选项：filtered={comboFiltered}");
        if (comboPicked.Length == 0 || comboPicked != comboFirst)
            c.Fail("rfAppListPick", $"点选第一个候选项后输入框是「{comboPicked}」，候选项文案是「{comboFirst}」");
        if (comboReOpen)
            c.Fail("rfAppListPickClose", "点选候选项之后下拉没收起");
        if (comboAdded != "冒烟新应用")
            c.Fail("rfAppListAdd", $"点「添加」之后输入框是「{comboAdded}」");
        if (!comboHasNew)
            c.Fail("rfAppListHasNew", "添加的新主体没出现在下拉里");
        if (comboReOpenAfterEsc)
            c.Fail("rfAppListEsc", "按 Esc 之后主体下拉还开着");

        // 再来一次，这次把下拉展开截图。原值要还回去 —— 上面那步之后输入框里
        // 是「冒烟测试应用」，截图需要清空才能看到全量列表，清完不还就是后面保存报「必须填应用名」
        await host.ExecuteScriptAsync(
            "(function(){var i=document.getElementById('rfApp');"
            + "i.dataset.keep=i.value; i.focus();i.value='';"
            + "i.dispatchEvent(new Event('input'));return 'ok';})()");
        await c.RequireAsync("rfAppListOpenForShot",
            "String(document.querySelectorAll('#rfAppList .rl-combo-item').length)",
            v => v is not null && v.Trim('"') != "0", 5000);
        var shotCombo = Path.Combine(smokeDir, "16-app-combo.png");
        await host.CapturePreviewAsync(shotCombo);
        Log($"shot16  = {shotCombo} ({new FileInfo(shotCombo).Length} B)");
        await host.ExecuteScriptAsync(
            "(function(){var i=document.getElementById('rfApp');"
            + "i.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape'}));"
            + "i.value=i.dataset.keep||'';delete i.dataset.keep;return 'ok';})()");

        // 编辑弹窗的形态分段必须有选中态（aria-checked=true 的那格要变色）
        var formChecked = ParseJsJson(await host.ExecuteScriptAsync(
            "(function(){var on=document.querySelectorAll('#rfForm .seg-item[aria-checked=\"true\"]');"
            + "var one=document.querySelector('#rfForm .seg-item[aria-checked=\"true\"]');"
            + "return JSON.stringify({checked:on.length, form:one&&one.dataset?one.dataset.form:''});})()"));
        Log($"rfForm     = checked={formChecked?["checked"]} form=\"{formChecked?["form"]}\"  (expect 1 / app)");
        if (formChecked?["checked"]?.GetValue<int>() != 1)
            c.Fail("rfFormChecked", $"形态分段选中格数不对：{formChecked?["checked"]}");
        if (formChecked?["form"]?.GetValue<string>() != "app")
            c.Fail("rfFormDefault", $"形态分段默认不是 app：{formChecked?["form"]}");

        // 键盘：方向键在组内挪一格并立刻选中（role=radio 的 div 没有原生语义）
        await host.ExecuteScriptAsync(
            "(function(){document.getElementById('rfForm').dispatchEvent("
            + "new KeyboardEvent('keydown',{key:'ArrowRight'}));return 'ok';})()");
        await c.RequireHasAsync("rfFormArrowRight",
            "String((document.querySelector('#rfForm .seg-item[aria-checked=\"true\"]')||{dataset:{}}).dataset.form)",
            "wide", 3000);
        Log($"rfFormKey  = {await host.ExecuteScriptAsync(
            "String((document.querySelector('#rfForm .seg-item[aria-checked=\"true\"]')||{dataset:{}}).dataset.form)")}"
            + "  (expect wide：方向键右移一格)");

        await host.ExecuteScriptAsync(
            "(function(){document.getElementById('rfForm').dispatchEvent("
            + "new KeyboardEvent('keydown',{key:'ArrowLeft'}));return 'ok';})()");
        await c.RequireHasAsync("rfFormArrowLeft",
            "String((document.querySelector('#rfForm .seg-item[aria-checked=\"true\"]')||{dataset:{}}).dataset.form)",
            "app", 3000);
        Log($"rfFormKey2 = {await host.ExecuteScriptAsync(
            "String((document.querySelector('#rfForm .seg-item[aria-checked=\"true\"]')||{dataset:{}}).dataset.form)")}"
            + "  (expect app：左移回来)");

        // ---- G6 #rfErr 校验错误：空路径 / 空主体名 / 空分类都点 #rfSave ----
        // 三个分支都在同一个弹窗里挨个点：断言 #rfErr 显出来且文案对、弹窗不关、库里规则数不变。
        // 每次验完把输入还原；全段临走把 rfErr 藏回去、三个值复原（下一段「暂存」直接点 #rfSave 能提交）。
        long rulesBeforeErr;
        using (var probe = Store.Open(db))
            rulesBeforeErr = probe.CountAppMapRules("C");
        var rfVals = ParseJsJson(await host.ExecuteScriptAsync(
            "(function(){return JSON.stringify({key:document.getElementById('rfKey').value,"
            + "app:document.getElementById('rfApp').value,cat:document.getElementById('rfCat').value});})()"));
        var rfKeyOrig = rfVals?["key"]?.GetValue<string>() ?? "";
        var rfAppOrig = rfVals?["app"]?.GetValue<string>() ?? "";
        var rfCatOrig = rfVals?["cat"]?.GetValue<string>() ?? "";
        if (rfKeyOrig.Length == 0 || rfAppOrig.Length == 0 || rfCatOrig.Length == 0)
        {
            c.Fail("rfErrBase", $"进 G6 校验前编辑弹窗的值不齐：key=\"{rfKeyOrig}\" app=\"{rfAppOrig}\" cat=\"{rfCatOrig}\"");
        }
        else
        {
            async Task CheckRfErrAsync(string what, string setJs, string restoreJs, string wantText)
            {
                await host.ExecuteScriptAsync(
                    "(function(){" + setJs + ";document.getElementById('rfSave').click();return 'ok';})()");
                await c.RequireHasAsync(what, "(function(){var e=document.getElementById('rfErr');"
                    + "return String(!!e && !e.hidden && String(e.textContent||''));})()", wantText, 3000);
                var modalOpen = ((await host.ExecuteScriptAsync(
                    "String(!document.getElementById('ruleMask').hidden &&"
                    + " !!document.getElementById('rfKey').offsetParent)")) ?? "").Trim('"');
                if (modalOpen != "true")
                    c.Fail(what + "Modal", "校验失败后编辑弹窗被关掉了");
                long nowRules;
                using (var probe = Store.Open(db))
                    nowRules = probe.CountAppMapRules("C");
                if (nowRules != rulesBeforeErr)
                    c.Fail(what + "Db", $"校验失败不该写库：规则数 {rulesBeforeErr}→{nowRules}");
                await host.ExecuteScriptAsync("(function(){" + restoreJs + ";return 'ok';})()");
                Log($"{what} = rfErr 非空「{wantText}」/ 弹窗未关 / 库规则数不变({nowRules})");
            }

            await CheckRfErrAsync("rfErrKeyEmpty",
                "document.getElementById('rfKey').value=''",
                "document.getElementById('rfKey').value=" + JsonText.Quote(rfKeyOrig),
                "路径 / 模式不能为空");
            await CheckRfErrAsync("rfErrAppEmpty",
                "document.getElementById('rfApp').value=''",
                "document.getElementById('rfApp').value=" + JsonText.Quote(rfAppOrig),
                "主体形态必须填主体名");
            await CheckRfErrAsync("rfErrCatEmpty",
                "document.getElementById('rfCat').value=''",
                "document.getElementById('rfCat').value=" + JsonText.Quote(rfCatOrig),
                "先建一个分类再选");

            // ---- G16 #rfApp 失焦 change 带出分类 ----
            // 从库里挑一条「主体名 + 分类」都齐、且分类在当前分类表里的规则（取不到就 Skip）。
            string changeApp = "", changeCat = "";
            using (var probe = Store.Open(db))
            {
                var catsAlive = new HashSet<string>(probe.ReadAppMapCategories(), StringComparer.Ordinal);
                foreach (var r in probe.ReadAppMapRules("C"))
                {
                    if (!string.IsNullOrWhiteSpace(r.App) && !string.IsNullOrWhiteSpace(r.Cat)
                        && catsAlive.Contains(r.Cat!))
                    {
                        changeApp = r.App!;
                        changeCat = r.Cat!;
                        break;
                    }
                }
            }
            if (changeApp.Length == 0)
            {
                c.Skip("rfAppChange", "库里找不到「主体名 + 分类」都齐的规则，change 带出分类无从验");
            }
            else
            {
                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('rfCat').value='';"
                    + "var a=document.getElementById('rfApp');a.value=" + JsonText.Quote(changeApp) + ";"
                    + "a.dispatchEvent(new Event('change',{bubbles:true}));return 'ok';})()");
                await c.RequireEqAsync("rfAppChangeCat",
                    "String(document.getElementById('rfCat').value)", changeCat, 3000);
                Log($"rfAppChange= 主体「{changeApp}」派发 change → rfCat=\""
                    + await host.ExecuteScriptAsync("String(document.getElementById('rfCat').value)")
                    + $"\"  (expect {changeCat})");
                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('rfApp').value=" + JsonText.Quote(rfAppOrig) + ";"
                    + "document.getElementById('rfCat').value=" + JsonText.Quote(rfCatOrig) + ";return 'ok';})()");
            }

            // ---- G17–G20 #rfCat 自绘分类下拉：展开 / 点选 / 键盘 / Esc / 点外关闭 ----
            await c.RequireHasAsync("rfCatInitClosed",
                "String(document.getElementById('rfCatList').hidden)", "true", 3000);

            // ① mousedown 展开
            await host.ExecuteScriptAsync(
                "(function(){document.getElementById('rfCat').dispatchEvent("
                + "new MouseEvent('mousedown',{bubbles:true,cancelable:true}));return 'ok';})()");
            await c.RequireAsync("rfCatOpen",
                "(function(){var b=document.getElementById('rfCatList');var i=document.getElementById('rfCat');"
                + "return String(!!b && !b.hidden && b.querySelectorAll('.rl-combo-item').length>=1"
                + " && i.getAttribute('aria-expanded')==='true');})()",
                v => v is not null && v.Contains("true"), 3000);
            Log($"rfCatOpen  = 行数 {await c.Js("String(document.querySelectorAll('#rfCatList .rl-combo-item').length)")}"
                + $" aria-expanded={await c.Js("String(document.getElementById('rfCat').getAttribute('aria-expanded'))")}");

            // ② 点一行非当前值 → rfCat 跟手改、列表收起
            var pickName = ((await host.ExecuteScriptAsync(
                "(function(){var b=document.getElementById('rfCatList');var cur=document.getElementById('rfCat').value;"
                + "var rows=b.querySelectorAll('.rl-combo-item');"
                + "for(var i=0;i<rows.length;i++){var n=rows[i].getAttribute('data-name');if(n!==cur)return n;}"
                + "return '';})()")) ?? "").Trim('"');
            if (pickName.Length == 0)
            {
                c.Skip("rfCatPick", "分类下拉里找不到与当前值不同的一行（只有 1 个分类）");
            }
            else
            {
                await host.ExecuteScriptAsync(
                    "(function(){var b=document.getElementById('rfCatList');"
                    + "var rows=b.querySelectorAll('.rl-combo-item');"
                    + "for(var i=0;i<rows.length;i++){"
                    + "if(rows[i].getAttribute('data-name')===" + JsonText.Quote(pickName) + "){"
                    + "rows[i].dispatchEvent(new MouseEvent('mousedown',{bubbles:true,cancelable:true}));break;}}"
                    + "return 'ok';})()");
                await c.RequireEqAsync("rfCatPick",
                    "String(document.getElementById('rfCat').value)", pickName, 3000);
                await c.RequireHasAsync("rfCatPickClose",
                    "String(document.getElementById('rfCatList').hidden)", "true", 3000);
                Log($"rfCatPick  = 点「{pickName}」→ rfCat 跟手改、列表收起");

                // ③ 再展开：ArrowDown / ArrowUp 挪高亮 → Esc 只收下拉、不关整个弹窗
                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('rfCat').dispatchEvent("
                    + "new MouseEvent('mousedown',{bubbles:true,cancelable:true}));return 'ok';})()");
                await c.RequireHasAsync("rfCatReopen1",
                    "String(document.getElementById('rfCatList').hidden)", "false", 3000);
                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('rfCat').dispatchEvent("
                    + "new KeyboardEvent('keydown',{key:'ArrowDown',bubbles:true,cancelable:true}));return 'ok';})()");
                await c.RequireAsync("rfCatKeyDown",
                    "(function(){var a=document.querySelector('#rfCatList .rl-combo-item.is-active');"
                    + "return String(!!a && a.getAttribute('data-name')!==" + JsonText.Quote(pickName) + ");})()",
                    v => v is not null && v.Contains("true"), 3000);
                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('rfCat').dispatchEvent("
                    + "new KeyboardEvent('keydown',{key:'ArrowUp',bubbles:true,cancelable:true}));return 'ok';})()");
                await c.RequireEqAsync("rfCatKeyUp",
                    "(function(){var a=document.querySelector('#rfCatList .rl-combo-item.is-active');"
                    + "return a ? String(a.getAttribute('data-name')) : '';})()", pickName, 3000);
                Log($"rfCatKeys  = ArrowDown 高亮移走、ArrowUp 回到「{pickName}」");

                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('rfCat').dispatchEvent("
                    + "new KeyboardEvent('keydown',{key:'Escape',bubbles:true,cancelable:true}));return 'ok';})()");
                await c.RequireHasAsync("rfCatEscClose",
                    "String(document.getElementById('rfCatList').hidden)", "true", 3000);
                var escModal = ((await host.ExecuteScriptAsync(
                    "String(!document.getElementById('ruleMask').hidden)")) ?? "").Trim('"');
                if (escModal != "true")
                    c.Fail("rfCatEscMask", "分类下拉按 Esc 把整个规则编辑弹窗也关了（stopPropagation 没生效）");
                Log($"rfCatEsc   = 列表收起、弹窗仍开={escModal}");

                // ④ 再展开 → ArrowDown 挪高亮 → Enter 选中当前高亮并收起
                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('rfCat').dispatchEvent("
                    + "new MouseEvent('mousedown',{bubbles:true,cancelable:true}));return 'ok';})()");
                await c.RequireHasAsync("rfCatReopen2",
                    "String(document.getElementById('rfCatList').hidden)", "false", 3000);
                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('rfCat').dispatchEvent("
                    + "new KeyboardEvent('keydown',{key:'ArrowDown',bubbles:true,cancelable:true}));return 'ok';})()");
                var enterPick = ((await host.ExecuteScriptAsync(
                    "(function(){var a=document.querySelector('#rfCatList .rl-combo-item.is-active');"
                    + "return a ? String(a.getAttribute('data-name')) : '';})()")) ?? "").Trim('"');
                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('rfCat').dispatchEvent("
                    + "new KeyboardEvent('keydown',{key:'Enter',bubbles:true,cancelable:true}));return 'ok';})()");
                await c.RequireEqAsync("rfCatEnterPick",
                    "String(document.getElementById('rfCat').value)", enterPick, 3000);
                await c.RequireHasAsync("rfCatEnterClose",
                    "String(document.getElementById('rfCatList').hidden)", "true", 3000);
                Log($"rfCatEnter = 高亮「{enterPick}」按 Enter → rfCat.value 跟手改、列表收起");

                // 空格提交路径（跟 Enter 同段 handler，顺带覆盖）
                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('rfCat').dispatchEvent("
                    + "new MouseEvent('mousedown',{bubbles:true,cancelable:true}));return 'ok';})()");
                await c.RequireHasAsync("rfCatReopen3",
                    "String(document.getElementById('rfCatList').hidden)", "false", 3000);
                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('rfCat').dispatchEvent("
                    + "new KeyboardEvent('keydown',{key:'ArrowDown',bubbles:true,cancelable:true}));return 'ok';})()");
                var spacePick = ((await host.ExecuteScriptAsync(
                    "(function(){var a=document.querySelector('#rfCatList .rl-combo-item.is-active');"
                    + "return a ? String(a.getAttribute('data-name')) : '';})()")) ?? "").Trim('"');
                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('rfCat').dispatchEvent("
                    + "new KeyboardEvent('keydown',{key:' ',bubbles:true,cancelable:true}));return 'ok';})()");
                await c.RequireEqAsync("rfCatSpacePick",
                    "String(document.getElementById('rfCat').value)", spacePick, 3000);
                await c.RequireHasAsync("rfCatSpaceClose",
                    "String(document.getElementById('rfCatList').hidden)", "true", 3000);
                Log($"rfCatSpace = 高亮「{spacePick}」按空格 → rfCat.value 跟手改、列表收起");

                // ⑤ 展开后点别处（#ruleTitle）→ 列表收起、弹窗还在
                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('rfCat').dispatchEvent("
                    + "new MouseEvent('mousedown',{bubbles:true,cancelable:true}));return 'ok';})()");
                await c.RequireHasAsync("rfCatReopen4",
                    "String(document.getElementById('rfCatList').hidden)", "false", 3000);
                await host.ExecuteScriptAsync(
                    "(function(){document.getElementById('ruleTitle').dispatchEvent("
                    + "new MouseEvent('mousedown',{bubbles:true,cancelable:true}));return 'ok';})()");
                await c.RequireHasAsync("rfCatOutsideClose",
                    "String(document.getElementById('rfCatList').hidden)", "true", 3000);
                var outModal = ((await host.ExecuteScriptAsync(
                    "String(!document.getElementById('ruleMask').hidden)")) ?? "").Trim('"');
                if (outModal != "true")
                    c.Fail("rfCatOutsideMask", "点别处收起分类下拉时把编辑弹窗也关了");
                Log($"rfCatOutside = 点 #ruleTitle 收起下拉、弹窗仍开={outModal}");
            }

            // 收尾：三个值复原（进编辑器时那份）+ 把 G6 留下的 #rfErr 藏回去，
            // 让「暂存」段直接点 #rfSave 能正常提交。
            await host.ExecuteScriptAsync(
                "(function(){document.getElementById('rfKey').value=" + JsonText.Quote(rfKeyOrig) + ";"
                + "document.getElementById('rfApp').value=" + JsonText.Quote(rfAppOrig) + ";"
                + "document.getElementById('rfCat').value=" + JsonText.Quote(rfCatOrig) + ";"
                + "document.getElementById('rfErr').hidden=true;return 'ok';})()");
            Log($"rfRestore  = key=\"{rfKeyOrig}\" app=\"{rfAppOrig}\" cat=\"{rfCatOrig}\"（弹窗仍开）");
        }

        var shotEdit = Path.Combine(smokeDir, "12-rule-edit.png");
        await host.CapturePreviewAsync(shotEdit);
        Log($"shot12  = {shotEdit} ({new FileInfo(shotEdit).Length} B)");
    }


    /// <summary>
    /// 规则页：增 / 改 / 删都只暂存，不进库
    /// </summary>
    private static async Task SmokeRuleStage(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        await host.ExecuteScriptAsync("document.getElementById('rfSave').click()");
        // 暂存后「保存」按钮是唯一会变的 —— 等它亮起来（原来睡 400 ms）
        await c.RequireAsync("ruleSaveEnabled", "String(document.getElementById('rlSave').disabled)",
            v => v is not null && v.Contains("false"), 5000);

        long stagedAdd;
        using (var probe = Store.Open(db))
            stagedAdd = probe.CountAppMapRules("C");
        Log($"ruleStage  = rules {c.RuleBase}→{stagedAdd}  (expect 不变 = 只暂存不落库)  "
            + $"btn={await host.ExecuteScriptAsync(
                "String(document.getElementById('rlSave').disabled ? 'off' : 'on')")} "
            + $"label={await host.ExecuteScriptAsync(
                "document.getElementById('rlSave').textContent")}");

        // ①-b 改一条已有的（第 2 行：第 1 行是刚加的那条），只动备注
        await host.ExecuteScriptAsync(
            "(function(){var trs=document.querySelectorAll('#rlRows tr');"
            + "if(trs.length<2)return 'no-row';"
            + "trs[1].querySelector('[data-edit]').click();"
            + "var n=document.getElementById('rfNote');"
            + "n.value=(n.value||'')+' 冒烟';"
            + "document.getElementById('rfSave').click();return 'ok';})()");
        await c.RequireAsync("ruleEditStaged", "String(document.querySelectorAll('#rlRows tr.is-edit').length)",
            v => v is not null && v.Trim('"') != "0", 5000);

        // ①-c 删一条已有的（第 3 行）—— 标记成删除，还留在表里可以撤销
        await host.ExecuteScriptAsync(
            "(function(){var trs=document.querySelectorAll('#rlRows tr');"
            + "if(trs.length<3)return 'no-row';"
            + "trs[2].querySelector('[data-del]').click();return 'ok';})()");
        // 删除标记：表格第 3 行要能拿到删除按钮。拿不到（行数不够 / 结构变了）就是没验到，
        // 别让它冒充「del=0 通过」—— 旧脚本一直这样，报告里 del 恒为 0 没人发现。
        var rowCount = int.TryParse(((await host.ExecuteScriptAsync(
            "String(document.querySelectorAll('#rlRows tr').length)")) ?? "").Trim('"'), out var rc) ? rc : 0;
        var delMarked = await c.WaitAsync("String(document.querySelectorAll('#rlRows tr.is-del').length)",
            v => v is not null && v.Trim('"') != "0", 800);
        if (!delMarked && rowCount < 3)
            c.Skip("ruleDelMark", $"规则表只有 {rowCount} 行，第 3 行的删除态无从验");
        else if (!delMarked)
            c.Fail("ruleDelMark", $"规则表有 {rowCount} 行，点第 3 行的删除按钮后没进删除态");

        long stagedAll;
        using (var probe = Store.Open(db))
            stagedAll = probe.CountAppMapRules("C");
        Log($"ruleStaged = rules {c.RuleBase}→{stagedAll}  (expect 仍然不变)  "
            + $"new={await host.ExecuteScriptAsync("String(document.querySelectorAll('#rlRows tr.is-new').length)")}"
            + $" edit={await host.ExecuteScriptAsync("String(document.querySelectorAll('#rlRows tr.is-edit').length)")}"
            + $" del={await host.ExecuteScriptAsync("String(document.querySelectorAll('#rlRows tr.is-del').length)")}");

        var shotStaged = Path.Combine(smokeDir, "13-rules-staged.png");
        await host.CapturePreviewAsync(shotStaged);
        Log($"shot13  = {shotStaged} ({new FileInfo(shotStaged).Length} B)  (三种状态色)");

        // ①-d 全部撤销：改的和删的都点「撤销」，新增的直接删掉（新行删 = 取消，不留痕）
        await host.ExecuteScriptAsync(
            "(function(){var n=0,b;"
            + "while((b=document.querySelector('#rlRows [data-undo]'))){b.click();n++;}"
            + "var tr=document.querySelector('#rlRows tr.is-new');"
            + "if(tr){tr.querySelector('[data-del]').click();n++;}"
            + "return 'undone='+n;})()");
        await c.RequireEqAsync("ruleUndoAll",
            "String(document.querySelectorAll('#rlRows tr.is-new,#rlRows tr.is-edit,#rlRows tr.is-del').length)",
            "0", 5000);
        long ruleRevert;
        using (var probe = Store.Open(db))
            ruleRevert = probe.CountAppMapRules("C");
        Log($"ruleRevert = rules {c.RuleBase}→{ruleRevert}  (expect 不变)  "
            + $"btn={await host.ExecuteScriptAsync(
                "String(document.getElementById('rlSave').disabled ? 'off' : 'on')")}  "
            + $"flagged={await host.ExecuteScriptAsync(
                "String(document.querySelectorAll('#rlRows tr.is-new,#rlRows tr.is-edit,#rlRows tr.is-del').length)")}"
            + "  (expect btn=off flagged=0)");
    }


    /// <summary>
    /// 规则页：保存 → 重建选择 → 落库 → 删除还原
    /// </summary>
    private static async Task SmokeRuleSave(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        // ② 真正保存一次：新增 → 保存 → 弹重建选择
        await host.ExecuteScriptAsync(
            "(function(){document.getElementById('rlAddRule').click();"
            + "document.getElementById('rfKey').value='C:/PanzSmoke/TestRule';"
            + "document.getElementById('rfApp').value='冒烟测试应用';"
            + "document.getElementById('rfSave').click();"
            + "document.getElementById('rlSave').click();return 'ok';})()");
        await c.RequireHasAsync("saveDialogOpen",
            "String(!document.getElementById('rebuildMask').hidden)", "true", 5000);
        Log($"saveDialog = hidden={await host.ExecuteScriptAsync(
            "String(document.getElementById('rebuildMask').hidden)")}"
            + $" opts={await host.ExecuteScriptAsync(
                "String(document.querySelectorAll('#rbOpts .rb-opt').length)")}"
            + $" default={await host.ExecuteScriptAsync(
                "(document.querySelector('#rbOpts .rb-opt.is-on')||{dataset:{}}).dataset.rb")}"
            + "  (expect false / 3 / latest)");

        var shotDialog = Path.Combine(smokeDir, "14-rebuild-dialog.png");
        await host.CapturePreviewAsync(shotDialog);
        Log($"shot14  = {shotDialog} ({new FileInfo(shotDialog).Length} B)");

        // 走默认档「只重建最新一份」：顺带把「保存 → 写库 → 重算 → 回推」整条链验通。
        // 「重建全部历史」不在冒烟里跑 —— 它会把所有历史快照的归属按今天的规则重写一遍，
        // 那是真改历史，不该由回归代劳。
        await host.ExecuteScriptAsync(
            "(function(){document.getElementById('rbOk').click();return 'ok';})()");
        // 保存 → 写库 → 重算是宿主的活，等库里真的多一条（原来睡 2.2 s）
        await c.RequireDbAsync("ruleSaveLanded", p => p.CountAppMapRules("C") > c.RuleBase, 20000);

        long ruleAdded;
        using (var probe = Store.Open(db))
            ruleAdded = probe.CountAppMapRules("C");
        Log($"ruleAdd    = rules {c.RuleBase}→{ruleAdded}  (expect +1)  "
            + $"flagged={await host.ExecuteScriptAsync(
                "String(document.querySelectorAll('#rlRows tr.is-new').length)")}"
            + $" btn={await host.ExecuteScriptAsync(
                "String(document.getElementById('rlSave').disabled ? 'off' : 'on')")}"
            + $" row={await host.ExecuteScriptAsync(
                "(function(){var q=document.getElementById('rlFilter');q.value='panzsmoke';"
                + "q.dispatchEvent(new Event('input'));return (document.querySelector('#rlRows .rl-key')||{}).textContent||'';})()")}");
        Log($"saveRebuild = {await host.ExecuteScriptAsync(
            "(function(){var t=document.getElementById('appToast');"
            + "return (t.hidden?'(已消失)':t.textContent);})()")}");

        // 删除刚加的那条 → 保存 → 回到原状
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#rlRows [data-del]');if(!b)return 'no-btn';"
            + "b.click();document.getElementById('rlSave').click();"
            + "document.querySelector('#rbOpts [data-rb=\"none\"]').click();"
            + "document.getElementById('rbOk').click();return 'ok';})()");
        // 等它真的删回去。原来写死 1.2 s —— 慢机器上会导致 ruleDel 读到中间值。
        await c.RequireDbAsync("ruleDeleteLanded", p => p.CountAppMapRules("C") <= c.RuleBase, 20000);

        long ruleDeleted;
        using (var probe = Store.Open(db))
            ruleDeleted = probe.CountAppMapRules("C");
        Log($"ruleDel    = rules {ruleAdded}→{ruleDeleted}  (expect 回到 {c.RuleBase})");
        await host.ExecuteScriptAsync(
            "(function(){var q=document.getElementById('rlFilter');q.value='';"
            + "q.dispatchEvent(new Event('input'));return 'ok';})()");
    }


    /// <summary>
    /// 分类页：加一个 → 暂存 → 保存 → 删掉 → 保存
    /// </summary>
    private static async Task SmokeCategory(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        // ③ 分类：加一个 → 暂存不落库 → 保存才落库 → 删掉 → 保存才删
        await host.ExecuteScriptAsync(
            "document.querySelector('#rlTabs [data-tab=\"cats\"]').click()");
        await c.RequireAsync("catTabRows", "String(document.querySelectorAll('#rlCats li').length)",
            v => v is not null && v.Trim('"') != "0", 6000);

        await host.ExecuteScriptAsync(
            "(function(){document.getElementById('rlNewCat').value='冒烟分类';"
            + "document.getElementById('rlAddCat').click();return 'ok';})()");
        await c.RequireAsync("catAddStaged",
            "String(!!document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]'))",
            v => v is not null && v.Contains("true"), 5000);
        int catStaged;
        using (var probe = Store.Open(db))
            catStaged = probe.ReadAppMapCategories().Count;
        Log($"catStage   = 分类 {c.CatBase}→{catStaged}  (expect 不变)"
            + $" rowcls={await host.ExecuteScriptAsync(
                "String((document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]')||{}).className||'')")}");

        var shotCats = Path.Combine(smokeDir, "11-rules-cats.png");
        await host.CapturePreviewAsync(shotCats);
        Log($"shot11  = {shotCats} ({new FileInfo(shotCats).Length} B)");

        await host.ExecuteScriptAsync(
            "(function(){document.getElementById('rlSave').click();"
            + "document.querySelector('#rbOpts [data-rb=\"none\"]').click();"
            + "document.getElementById('rbOk').click();return 'ok';})()");
        await c.RequireDbAsync("catSaveLanded", p => p.ReadAppMapCategories().Count > c.CatBase, 10000);
        int catAdded;
        using (var probe = Store.Open(db))
            catAdded = probe.ReadAppMapCategories().Count(x => x == "冒烟分类");
        Log($"catAdd     = 冒烟分类 x{catAdded}  (expect 1)");

        // 等页面把那一行的 is-new 标记清掉再去删。库先写、页面后清状态，
        // 抢在中间点「删除」会被当成「取消新增」—— 行没了、库里还在（实测 catDel 一直 x1）。
        await c.RequireAsync("catNewFlagCleared",
            "String((document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]')||{className:''}).className)",
            v => v is not null && !v.Contains("is-new"), 6000);

        // ---- F27 分类行 [data-ren] 改名：行内输入框 Esc / 取消 / Enter / 确定 + 落库 ----
        // 拿刚保存进库的「冒烟分类」走完整条链路；顺带造一条引用它的规则，
        // 验 rewriteRuleCats（改名后暂存行的分类跟着改）和落库一致。收尾一起删回基准。
        long rulesBeforeRename;
        using (var probe = Store.Open(db))
            rulesBeforeRename = probe.CountAppMapRules("C");
        const string renRuleApp = "冒烟改名主体";
        var renRuleStaged = false;

        // ① 造一条分类为「冒烟分类」的规则（只暂存，不落库）
        await host.ExecuteScriptAsync(
            "document.querySelector('#rlTabs [data-tab=\"rules\"]').click()");
        await c.RequireHasAsync("renRuleTab",
            "String((document.querySelector('#rlTabs .rl-tab.is-on')||{dataset:{}}).dataset.tab)",
            "rules", 5000);
        var renEditorOpen = false;
        for (var i = 0; i < 20 && !renEditorOpen; i++)
        {
            await host.ExecuteScriptAsync("document.getElementById('rlAddRule').click()");
            renEditorOpen = ((await host.ExecuteScriptAsync(
                "String(!document.getElementById('ruleMask').hidden && !!document.getElementById('rfKey').offsetParent)"))
                ?? "").Contains("true");
            if (!renEditorOpen) await Task.Delay(150);
        }
        if (!renEditorOpen)
        {
            c.Skip("renRuleRewrite", "点「新增规则」编辑弹窗没打开，改名连带规则引用这一项跳过");
        }
        else
        {
            await host.ExecuteScriptAsync(
                "(function(){document.getElementById('rfKey').value='C:/PanzSmoke/RenRule';"
                + "document.getElementById('rfApp').value=" + JsonText.Quote(renRuleApp) + ";"
                + "document.getElementById('rfCat').dispatchEvent("
                + "new MouseEvent('mousedown',{bubbles:true,cancelable:true}));return 'ok';})()");
            await c.RequireHasAsync("renRuleCatOpen",
                "String(document.getElementById('rfCatList').hidden)", "false", 3000);
            await host.ExecuteScriptAsync(
                "(function(){var b=document.getElementById('rfCatList');var rows=b.querySelectorAll('.rl-combo-item');"
                + "for(var i=0;i<rows.length;i++){if(rows[i].getAttribute('data-name')==='冒烟分类'){"
                + "rows[i].dispatchEvent(new MouseEvent('mousedown',{bubbles:true,cancelable:true}));break;}}"
                + "return 'ok';})()");
            await c.RequireEqAsync("renRuleCatPicked",
                "String(document.getElementById('rfCat').value)", "冒烟分类", 3000);
            await host.ExecuteScriptAsync("document.getElementById('rfSave').click()");
            await c.RequireHasAsync("renRuleStaged",
                "(function(){var trs=document.querySelectorAll('#rlRows tr');"
                + "for(var i=0;i<trs.length;i++){var tds=trs[i].querySelectorAll('td');"
                + "if(tds.length>=4 && String(tds[2].textContent||'').trim()===" + JsonText.Quote(renRuleApp) + "){"
                + "if(!trs[i].classList.contains('is-new'))return 'no-new';"
                + "return String(tds[3].textContent||'').trim()==='冒烟分类' ? 'yes' : 'cat=X';}}"
                + "return 'no-row';})()",
                "yes", 5000);
            renRuleStaged = true;
            Log($"renRule    = 暂存一条分类为「冒烟分类」的规则（app={renRuleApp}）");
        }

        await host.ExecuteScriptAsync(
            "document.querySelector('#rlTabs [data-tab=\"cats\"]').click()");
        await c.RequireHasAsync("renCatTab",
            "String((document.querySelector('#rlTabs .rl-tab.is-on')||{dataset:{}}).dataset.tab)",
            "cats", 5000);
        await c.RequireAsync("renCatRow",
            "String(!!document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]'))",
            v => v is not null && v.Contains("true"), 3000);

        // ② 点 [data-ren] → 整行变 input + 确定 + 取消
        await host.ExecuteScriptAsync(
            "(function(){var li=document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]');"
            + "if(!li)return 'no-row';li.querySelector('[data-ren]').click();return 'ok';})()");
        await c.RequireAsync("catRenInline",
            "(function(){var li=document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]');"
            + "if(!li)return String(false);"
            + "return String(!!li.querySelector('input') && !!li.querySelector('[data-ok]')"
            + " && !!li.querySelector('[data-cancel]'));})()",
            v => v is not null && v.Contains("true"), 3000);

        // ③ 输入新名按 Esc → 行恢复、名字不变
        await host.ExecuteScriptAsync(
            "(function(){var li=document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]');"
            + "if(!li)return 'no-row';var inp=li.querySelector('input');if(!inp)return 'no-input';"
            + "inp.value='冒烟分类改1';"
            + "inp.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true}));return 'ok';})()");
        await c.RequireAsync("catRenEsc",
            "(function(){var li=document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]');"
            + "var bad=document.querySelector('#rlCats li[data-cat=\"冒烟分类改1\"]');"
            + "return String(!!li && !li.querySelector('input') && !bad);})()",
            v => v is not null && v.Contains("true"), 3000);
        Log("catRenEsc  = 输入新名按 Esc → 行恢复、名字仍是「冒烟分类」");

        // ④ 再点 [data-ren]，输入新名点 [data-cancel] → 名字不变
        await host.ExecuteScriptAsync(
            "(function(){var li=document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]');"
            + "if(!li)return 'no-row';li.querySelector('[data-ren]').click();"
            + "var li2=document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]');"
            + "var inp=li2?li2.querySelector('input'):null;if(!inp)return 'no-input';"
            + "inp.value='冒烟分类改2';var b=li2.querySelector('[data-cancel]');"
            + "if(!b)return 'no-cancel';b.click();return 'ok';})()");
        await c.RequireAsync("catRenCancel",
            "(function(){var li=document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]');"
            + "var bad=document.querySelector('#rlCats li[data-cat=\"冒烟分类改2\"]');"
            + "return String(!!li && !li.querySelector('input') && !bad);})()",
            v => v is not null && v.Contains("true"), 3000);
        Log("catRenCancel = 输入新名点「取消」→ 行恢复、名字仍是「冒烟分类」");

        // ⑤ 再点 [data-ren]，输入新名按 Enter（提交路径一）→ 行改名 + 带 is-edit
        await host.ExecuteScriptAsync(
            "(function(){var li=document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]');"
            + "if(!li)return 'no-row';li.querySelector('[data-ren]').click();"
            + "var li2=document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]');"
            + "var inp=li2?li2.querySelector('input'):null;if(!inp)return 'no-input';"
            + "inp.value='冒烟分类乙';"
            + "inp.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',bubbles:true}));return 'ok';})()");
        await c.RequireAsync("catRenEnter",
            "(function(){var li=document.querySelector('#rlCats li[data-cat=\"冒烟分类乙\"]');"
            + "var old=document.querySelector('#rlCats li[data-cat=\"冒烟分类\"]');"
            + "return String(!!li && !old && li.classList.contains('is-edit')"
            + " && !!li.querySelector('.rl-st.edit'));})()",
            v => v is not null && v.Contains("true"), 3000);
        Log("catRenEnter = Enter 提交 → data-cat=\"冒烟分类乙\"、带 is-edit（改名标记）");

        // ⑥ 再点 [data-ren]，输入新名点 [data-ok]（提交路径二）→ 行改名、仍带 is-edit
        await host.ExecuteScriptAsync(
            "(function(){var li=document.querySelector('#rlCats li[data-cat=\"冒烟分类乙\"]');"
            + "if(!li)return 'no-row';li.querySelector('[data-ren]').click();"
            + "var li2=document.querySelector('#rlCats li[data-cat=\"冒烟分类乙\"]');"
            + "var inp=li2?li2.querySelector('input'):null;if(!inp)return 'no-input';"
            + "inp.value='冒烟分类丙';var ok=li2.querySelector('[data-ok]');"
            + "if(!ok)return 'no-ok';ok.click();return 'ok';})()");
        await c.RequireAsync("catRenOk",
            "(function(){var li=document.querySelector('#rlCats li[data-cat=\"冒烟分类丙\"]');"
            + "var mid=document.querySelector('#rlCats li[data-cat=\"冒烟分类乙\"]');"
            + "return String(!!li && !mid && li.classList.contains('is-edit'));})()",
            v => v is not null && v.Contains("true"), 3000);
        Log("catRenOk   = 点「确定」→ data-cat=\"冒烟分类丙\"、仍是 is-edit");

        // ⑦ 连带改写：暂存规则行的分类要跟着变成新名（rewriteRuleCats）
        if (renRuleStaged)
        {
            await host.ExecuteScriptAsync(
                "document.querySelector('#rlTabs [data-tab=\"rules\"]').click()");
            await c.RequireHasAsync("renRuleTabBack",
                "String((document.querySelector('#rlTabs .rl-tab.is-on')||{dataset:{}}).dataset.tab)",
                "rules", 5000);
            await c.RequireAsync("catRenRewriteRule",
                "(function(){var trs=document.querySelectorAll('#rlRows tr');"
                + "for(var i=0;i<trs.length;i++){var tds=trs[i].querySelectorAll('td');"
                + "if(tds.length>=4 && String(tds[2].textContent||'').trim()===" + JsonText.Quote(renRuleApp) + "){"
                + "return String(String(tds[3].textContent||'').trim()==='冒烟分类丙');}}"
                + "return String(false);})()",
                v => v is not null && v.Contains("true"), 3000);
            Log("catRenRule = 暂存规则行的分类跟着改成「冒烟分类丙」（rewriteRuleCats）");
            await host.ExecuteScriptAsync(
                "document.querySelector('#rlTabs [data-tab=\"cats\"]').click()");
            await c.RequireHasAsync("catTabBackForSave",
                "String((document.querySelector('#rlTabs .rl-tab.is-on')||{dataset:{}}).dataset.tab)",
                "cats", 5000);
        }

        // ⑧ 保存 → 落库：分类表出现新名、旧名没了；规则引用也一并落库
        await host.ExecuteScriptAsync(
            "(function(){document.getElementById('rlSave').click();"
            + "document.querySelector('#rbOpts [data-rb=\"none\"]').click();"
            + "document.getElementById('rbOk').click();return 'ok';})()");
        await c.RequireDbAsync("catRenameSaved", p =>
        {
            var catsNow = p.ReadAppMapCategories();
            if (!catsNow.Contains("冒烟分类丙") || catsNow.Contains("冒烟分类")) return false;
            if (!renRuleStaged) return true;
            return p.CountAppMapRules("C") == rulesBeforeRename + 1
                && p.ReadAppMapRules("C").Any(r => r.App == renRuleApp && r.Cat == "冒烟分类丙");
        }, 15000);
        int catRenLeft, renRuleRows;
        using (var probe = Store.Open(db))
        {
            catRenLeft = probe.ReadAppMapCategories().Count(x => x == "冒烟分类丙");
            renRuleRows = probe.ReadAppMapRules("C").Count(r => r.App == renRuleApp && r.Cat == "冒烟分类丙");
        }
        Log($"catRename  = 保存落库：冒烟分类丙 x{catRenLeft}、旧名「冒烟分类」已消失、规则改写 {renRuleRows} 条");

        // 等页面把改名标记清掉再删（库先写、页面后清状态）
        await c.RequireAsync("catRenameFlagCleared",
            "(function(){var li=document.querySelector('#rlCats li[data-cat=\"冒烟分类丙\"]');"
            + "if(!li)return String(false);"
            + "return String(!li.classList.contains('is-new') && !li.classList.contains('is-edit')"
            + " && !li.classList.contains('is-del'));})()",
            v => v is not null && v.Contains("true"), 8000);

        // ⑨ 收尾：删掉引用规则（如造过）→ 删改名后的分类 → 保存 → 回到基准
        if (renRuleStaged)
        {
            await host.ExecuteScriptAsync(
                "document.querySelector('#rlTabs [data-tab=\"rules\"]').click()");
            await c.RequireHasAsync("renRuleTabCleanup",
                "String((document.querySelector('#rlTabs .rl-tab.is-on')||{dataset:{}}).dataset.tab)",
                "rules", 5000);
            await host.ExecuteScriptAsync(
                "(function(){var trs=document.querySelectorAll('#rlRows tr');"
                + "for(var i=0;i<trs.length;i++){var tds=trs[i].querySelectorAll('td');"
                + "if(tds.length>=3 && String(tds[2].textContent||'').trim()===" + JsonText.Quote(renRuleApp) + "){"
                + "var b=trs[i].querySelector('[data-del]');if(b){b.click();return 'ok';}}}"
                + "return 'no-row';})()");
            await c.RequireHasAsync("renRuleDelMarked",
                "(function(){var trs=document.querySelectorAll('#rlRows tr.is-del');"
                + "for(var i=0;i<trs.length;i++){var tds=trs[i].querySelectorAll('td');"
                + "if(tds.length>=3 && String(tds[2].textContent||'').trim()===" + JsonText.Quote(renRuleApp) + ")"
                + "return String(true);}return String(false);})()",
                "true", 3000);
            await host.ExecuteScriptAsync(
                "document.querySelector('#rlTabs [data-tab=\"cats\"]').click()");
            await c.RequireHasAsync("catTabCleanup",
                "String((document.querySelector('#rlTabs .rl-tab.is-on')||{dataset:{}}).dataset.tab)",
                "cats", 5000);
        }

        var catDelRet = await host.ExecuteScriptAsync(
            "(function(){var li=document.querySelector('#rlCats li[data-cat=\"冒烟分类丙\"]');"
            + "if(!li)return 'no-row';li.querySelector('[data-rm]').click();"
            + "document.getElementById('rlSave').click();"
            + "document.querySelector('#rbOpts [data-rb=\"none\"]').click();"
            + "document.getElementById('rbOk').click();return 'ok';})()");
        await c.RequireDbAsync("catDeleteLanded", p =>
            p.ReadAppMapCategories().Count <= c.CatBase
            && !p.ReadAppMapCategories().Contains("冒烟分类丙")
            && p.CountAppMapRules("C") == rulesBeforeRename
            && !p.ReadAppMapRules("C").Any(r => r.App == renRuleApp), 15000);
        int catLeft, rulesAfter;
        using (var probe = Store.Open(db))
        {
            catLeft = probe.ReadAppMapCategories().Count(x => x == "冒烟分类丙");
            rulesAfter = probe.CountAppMapRules("C");
        }
        Log($"catDel     = 冒烟分类丙 x{catLeft}  (expect 0)  click={catDelRet}"
            + $" rules={rulesAfter} (expect {rulesBeforeRename})"
            + $" total={await host.ExecuteScriptAsync(
                "String(document.querySelectorAll('#rlCats li').length)")}");
    }


    /// <summary>
    /// 待复核页签：确认 → 保存 → 落成规则
    /// </summary>
    private static async Task SmokePending(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        var smokeDir = c.OutDir;
        void Log(string line) => c.Log(line);

        // ---- 待复核页签：自造一条 pending → 确认 → 保存 → 落成一条规则 ----
        // 用自造数据而不是库里真实的待复核项：真数据每轮都不一样，判据没法稳定断言；
        // 而且「确认」会把某个真实目录写成规则，跑一次脏一次（跟之前 confirm 那个坑同源）。
        // 反斜杠用 (char)92 拼：这个工具链的 heredoc 会把 "\\" 折成 "/"，
        // 写 @"c://..." 字面量会被悄悄改成正斜杠，判据就永远对不上（踩过一次）。
        var pendProbe = "C:" + (char)92 + "PanzSmoke" + (char)92 + "PendProbe";
        var pendRuleKey = "c:" + (char)92 + "panzsmoke" + (char)92 + "pendprobe";
        var pendSeeded = false;
        try
        {
            using var seed = Store.Open(db);
            // 待复核按路径存（path 主键），不需要挑快照
            seed.UpsertPending(new[]
            {
                new PendingRow(pendProbe, 10L << 20, 10L << 20, 10L << 20, 3,
                    "其他", string.Empty, string.Empty, "冒烟：自造的一条待复核",
                    "app", "冒烟确认应用", "其他", null)
            });
            pendSeeded = true;
        }
        catch (Exception ex)
        {
            Log($"pendSeed FAILED: {ex.Message}");
        }

        int pendBefore, ruleBeforePend;
        using (var probe = Store.Open(db))
        {
            pendBefore = probe.CountPending();
            ruleBeforePend = probe.CountAppMapRules("C");
        }

        // 那条是宿主直接写库的，页面还不知道 —— 让它重新拉一次。
        // 顺序要紧：先切到「待复核」栏，那张表才开始渲染（藏着时按脏标记延后），
        // 反过来先等行数会永远等不到。
        await host.ExecuteScriptAsync(
            "window.chrome.webview.postMessage({action:'rules',op:'list',volume:'C'})");
        await host.ExecuteScriptAsync(
            "document.querySelector('#rlTabs [data-tab=\"pending\"]').click()");
        await c.RequireAsync("pendRowsRendered", "String(document.querySelectorAll('#rlPendRows tr').length)",
            v => v is not null && v.Trim('"') != "0", 8000);
        await c.RequireHasAsync("pendTabOn",
            "String((document.querySelector('#rlTabs .rl-tab.is-on')||{dataset:{}}).dataset.tab)",
            "pending", 5000);
        Log($"pendView   = seeded={pendSeeded} rows={await host.ExecuteScriptAsync(
            "String(document.querySelectorAll('#rlPendRows tr').length)")}"
            + $" tab={await host.ExecuteScriptAsync(
                "String((document.querySelector('#rlTabs .rl-tab.is-on')||{dataset:{}}).dataset.tab)")}"
            + $" badge={await host.ExecuteScriptAsync(
                "String((document.getElementById('tbPending')||{}).textContent||'(hidden)')")}"
            + "  (expect seeded=True / rows>=1 / pending / 数字)");

        // 「操作」列要装得下四颗按钮。132px 时代最后一个「删除」被 ellipsis
        // 吃掉，表里显示成「确认 编辑 AI …」—— 这不是样式问题，是那颗按钮点不到。
        var pendColScript = """
            (function(){
              var td=document.querySelector('#rlPendRows td.rl-act');
              if(!td){return 'no-row';}
              var b=td.querySelectorAll('button');
              if(!b.length){return 'no-btn';}
              var last=b[b.length-1].getBoundingClientRect();
              var box=td.getBoundingClientRect();
              return 'w='+Math.round(box.width)+' 右溢='+Math.round(last.right-box.right)
                +' '+(last.right<=box.right+0.5?'放得下':'**被截**');
            })()
            """;
        Log($"pendCol    = {await host.ExecuteScriptAsync(pendColScript)}  (expect 放得下)");

        var shotPend = Path.Combine(smokeDir, "20-pending.png");
        await host.CapturePreviewAsync(shotPend);
        Log($"shot20  = {shotPend} ({new FileInfo(shotPend).Length} B)");

        // 筛出那条 → 点「确认」→ 保存按钮应该变「保存 1」
        await host.ExecuteScriptAsync(
            "(function(){var q=document.getElementById('rlFilter');q.value='pendprobe';"
            + "q.dispatchEvent(new Event('input'));return 'ok';})()");
        // 库里存的路径保留原大小写（C:\PanzSmoke\PendProbe），比对不能按小写写死
        await c.RequireAsync("pendRowFiltered",
            "String((document.querySelector('#rlPendRows .rl-key')||{}).textContent||'')",
            v => v is not null && v.Contains("PendProbe", StringComparison.OrdinalIgnoreCase), 5000);
        Log($"pendHit    = {await host.ExecuteScriptAsync(
            "(function(){var r=document.querySelector('#rlPendRows .rl-key');"
            + "var b=document.querySelector('#rlPendRows [data-pok]');"
            + "return 'row='+((r&&r.textContent)||'none')+' hasBtn='+!!b;})()")}");

        // ---- 待复核行的 编辑 / 撤销 / 删除 / 取证（审计 P1-8：这四颗按钮零点击） ----
        // ① [data-pedit] → 编辑弹窗（标题「编辑规则」、预填主体名）→ 改备注保存 → 行变「已修改」
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#rlPendRows [data-pedit]');"
            + "if(b)b.click();return 'ok';})()");
        await c.RequireAsync("pendEditDialog",
            "String(!document.getElementById('ruleMask').hidden"
            + " && String(document.getElementById('ruleTitle').textContent).trim()==='编辑规则')",
            v => v?.Contains("true") == true, 4000);
        await c.RequireHasAsync("pendEditPrefill", "String(document.getElementById('rfApp').value)",
            "冒烟确认应用", 2000);
        await host.ExecuteScriptAsync(
            "(function(){var n=document.getElementById('rfNote');"
            + "n.value='冒烟：待复核行编辑';"
            + "document.getElementById('rfSave').click();return 'ok';})()");
        await c.RequireHasAsync("pendEditMarked",
            "String((document.querySelector('#rlPendRows tr')||{}).className||'')", "is-edit", 5000);
        Log($"pendEdit   = 点「编辑」→ 弹窗「编辑规则」预填主体 → 改备注保存 → cls=\"{await host.ExecuteScriptAsync(
            "(document.querySelector('#rlPendRows tr')||{}).className||''")}\"  (expect is-edit)");

        // ② [data-pundo] → 撤回这一行的改动（「已修改」消失，回到未处理，四颗按钮回来）
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#rlPendRows [data-pundo]');"
            + "if(b)b.click();return 'ok';})()");
        await c.RequireAsync("pendUndoAfterEdit",
            "(function(){var t=document.querySelector('#rlPendRows tr');"
            + "return String(!!t && !t.classList.contains('is-edit') && !!t.querySelector('[data-pdel]'));})()",
            v => v?.Contains("true") == true, 4000);
        Log($"pendUndo   = 点「撤销」→ 行回到未处理（is-edit 消失、删除按钮回来）");

        // ③ [data-pdel] → 标记删除 → 保存（选「先不重建」）→ 库里 pending 少一条、规则数不变
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#rlPendRows [data-pdel]');"
            + "if(b)b.click();return 'ok';})()");
        await c.RequireHasAsync("pendDelMarked",
            "String((document.querySelector('#rlPendRows tr')||{}).className||'')", "is-del", 4000);
        await host.ExecuteScriptAsync("document.getElementById('rlSave').click()");
        await c.RequireHasAsync("pendDelSaveDialog",
            "String(!document.getElementById('rebuildMask').hidden)", "true", 5000);
        await host.ExecuteScriptAsync(
            "(function(){document.querySelector('#rbOpts [data-rb=\"none\"]').click();"
            + "document.getElementById('rbOk').click();return 'ok';})()");
        await c.RequireDbAsync("pendDeleteLanded", p =>
            p.CountPending() == pendBefore - 1
            && p.ReadPendingAll().All(x => !string.Equals(x.Path, pendProbe, StringComparison.OrdinalIgnoreCase)),
            15000);
        int ruleAfterPendDel;
        using (var probe = Store.Open(db))
            ruleAfterPendDel = probe.CountAppMapRules("C");
        Log($"pendDel    = 标记删除 + 保存 → pending {pendBefore}→{pendBefore - 1}"
            + $" rules {ruleBeforePend}→{ruleAfterPendDel}  (expect pending 减 1 / rules 不变)");
        if (ruleAfterPendDel != ruleBeforePend)
            c.Fail("pendDeleteRules", $"删一条待复核不该动规则表：{ruleBeforePend}→{ruleAfterPendDel}");

        // 还原：把自造的那条待复核重新塞回库里，后面「确认 → 落规则」还要用它
        try
        {
            using var reseed = Store.Open(db);
            reseed.UpsertPending(new[]
            {
                new PendingRow(pendProbe, 10L << 20, 10L << 20, 10L << 20, 3,
                    "其他", string.Empty, string.Empty, "冒烟：自造的一条待复核",
                    "app", "冒烟确认应用", "其他", null)
            });
            await host.ExecuteScriptAsync(
                "window.chrome.webview.postMessage({action:'rules',op:'list',volume:'C'})");
            await c.RequireAsync("pendReseeded", "String(document.querySelectorAll('#rlPendRows tr').length)",
                v => v is not null && v.Trim('"') != "0", 8000);
            Log("pendReseed = 已把自造的待复核重新写回临时库并重拉列表");
        }
        catch (Exception ex)
        {
            Log($"pendReseed FAILED: {ex.Message}");
        }

        // ④ [data-pai] 取证：没配模型时只该弹一句提示，不许真去调模型
        var modelReady = ((await host.ExecuteScriptAsync("String(!!window.__dwModelReady)")) ?? "").Trim('"');
        if (modelReady == "true")
        {
            c.Skip("pendAi", "本机已配模型：不点「取证」（会真发模型请求）");
        }
        else
        {
            await host.ExecuteScriptAsync(
                "(function(){var b=document.querySelector('#rlPendRows [data-pai]');"
                + "if(b)b.click();return 'ok';})()");
            await c.RequireAsync("pendAiToast",
                "(function(){var t=document.getElementById('appToast');"
                + "return String(!!t&&!t.hidden&&String(t.textContent||'').indexOf('还没配模型')>=0);})()",
                v => v?.Contains("true") == true, 3000);
            var aiMaskHidden = ((await host.ExecuteScriptAsync(
                "String(!document.getElementById('aiMask')||document.getElementById('aiMask').hidden)")) ?? "")
                .Trim('"');
            if (aiMaskHidden != "true")
                c.Fail("pendAiDialog", "没配模型却打开了 AI 取证弹窗（应该只 toast 一句）");
            Log($"pendAi     = 未配模型点「取证」→ toast=\"{await host.ExecuteScriptAsync(
                "String((document.getElementById('appToast')||{}).textContent||'')")}\"  (没开 AI 弹窗)");
        }

        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#rlPendRows [data-pok]');"
            + "if(!b)return 'no-btn';b.click();return 'ok';})()");
        await c.RequireHasAsync("pendConfirmMarked",
            "String((document.querySelector('#rlPendRows tr')||{}).className||'')", "is-confirm", 5000);
        Log($"pendMark   = {await host.ExecuteScriptAsync(
            "(function(){var t=document.querySelector('#rlPendRows tr');"
            + "return 'cls='+(t?t.className:'-')+' save='+document.getElementById('rlSave').textContent;})()")}"
            + "  (expect is-confirm / 保存 1)");

        var shotPendMark = Path.Combine(smokeDir, "21-pend-confirm.png");
        await host.CapturePreviewAsync(shotPendMark);
        Log($"shot21  = {shotPendMark} ({new FileInfo(shotPendMark).Length} B)");

        // 保存（选「先不重建」：这一轮只验「确认 → 落规则 → 抹掉 pending」）
        await host.ExecuteScriptAsync("document.getElementById('rlSave').click()");
        await c.RequireHasAsync("pendConfirmSaveDialog",
            "String(!document.getElementById('rebuildMask').hidden)", "true", 5000);
        await host.ExecuteScriptAsync(
            "(function(){document.querySelector('#rbOpts [data-rb=\"none\"]').click();"
            + "document.getElementById('rbOk').click();return 'ok';})()");
        // 等「确认 → 落规则 → 抹 pending」真的落库（原来睡 2.5 s）
        await c.RequireDbAsync("pendConfirmLanded", p => p.CountPending() < pendBefore, 20000);

        int pendAfter, ruleAfterPend;
        bool hasPendRule;
        using (var probe = Store.Open(db))
        {
            pendAfter = probe.CountPending();
            ruleAfterPend = probe.CountAppMapRules("C");
            hasPendRule = probe.ReadAppMapRules("C")
                .Any(r => string.Equals(r.Key, pendRuleKey, StringComparison.OrdinalIgnoreCase));
        }
        Log($"pendingSave = pending {pendBefore}→{pendAfter}  rules {ruleBeforePend}→{ruleAfterPend}"
            + $" ruleExists={hasPendRule}  (expect pending 减 1 / rules 加 1 / True)");

        // 收尾：把那条规则删掉，别在临时库里留个「C:/PanzSmoke/PendProbe → 冒烟确认应用」
        try
        {
            using var clean = Store.Open(db);
            clean.DeleteAppMapRule("C", pendRuleKey, false);
        }
        catch (Exception ex)
        {
            Log($"pendClean FAILED: {ex.Message}");
        }
        await host.ExecuteScriptAsync(
            "(function(){var q=document.getElementById('rlFilter');q.value='';"
            + "q.dispatchEvent(new Event('input'));return 'ok';})()");
    }


    /// <summary>
    /// 指纹库栏（`[data-tab="fp"]`，审计 P1-9：整栏零点击）。
    ///
    /// ① 点页签切过去（`#rlFpPane` 显出来、页签 is-on）
    /// ② 有行就点首行 `[data-fpedit]`：走的是「提取到规则」锁路径入口 ——
    ///    标题必须是「提取到规则」、`#rfKey` 必须 disabled（路径来自指纹库不可改）；
    ///    然后 `#rfCancel` 取消，**不落库**。
    /// ③ 有已提取行（带 `[data-fpundo]`）就点一次撤销，看它退回「未提取」；
    ///    撤销会顺手把那条规则标成待删，随后点规则行的「撤销」还原，不留未保存改动。
    ///
    /// 这一栏的数据来自宿主现算的指纹命中（`rules op=fp`）；没扫过 / 没命中就是空的，
    /// 空的时候一律 Skip（不拿空列表冒充通过）。
    /// </summary>
    private static async Task SmokeFingerprint(SmokeCtx c)
    {
        var host = c.Host;
        var db = c.Db;
        void Log(string line) => c.Log(line);

        await host.ExecuteScriptAsync(
            "document.querySelector('#rlTabs [data-tab=\"fp\"]').click()");
        await c.RequireAsync("fpTabOn",
            "String((document.querySelector('#rlTabs .rl-tab.is-on')||{dataset:{}}).dataset.tab)",
            v => v?.Contains("fp") == true, 5000);
        await c.RequireAsync("fpPaneShown",
            "String(!document.getElementById('rlFpPane').hidden)",
            v => v?.Contains("true") == true, 4000);

        // 指纹命中是宿主现算后推回来的：等行出现（空了就看空态文案）
        var gotRows = await c.WaitAsync(
            "String(document.querySelectorAll('#rlFpRows tr').length)",
            v => int.TryParse(v?.Trim('"'), out var n) && n > 0, 8000, 100);
        if (!gotRows)
        {
            var emptyText = ((await host.ExecuteScriptAsync(
                "String((document.getElementById('rlFpEmpty')||{}).textContent||'')")) ?? "").Trim('"');
            c.Skip("fingerprint", $"指纹库这一栏没有命中行（{emptyText}）");
            await host.ExecuteScriptAsync(
                "document.querySelector('#rlTabs [data-tab=\"rules\"]').click()");
            return;
        }

        var fpCount = ((await host.ExecuteScriptAsync(
            "String(document.querySelectorAll('#rlFpRows tr').length)")) ?? "").Trim('"');
        Log($"fpRows     = #{fpCount} 行（指纹库命中）");

        // ② 「提取到规则」锁路径弹窗：标题 + #rfKey 禁用
        await host.ExecuteScriptAsync(
            "(function(){var b=document.querySelector('#rlFpRows [data-fpedit]');"
            + "if(b)b.click();return 'ok';})()");
        await c.RequireAsync("fpEditDialog",
            "(function(){return String(!document.getElementById('ruleMask').hidden"
            + " && String(document.getElementById('ruleTitle').textContent).trim()==='提取到规则');})()",
            v => v?.Contains("true") == true, 4000);
        var fpLock = ParseJsJson(await host.ExecuteScriptAsync(
            "(function(){var k=document.getElementById('rfKey');"
            + "return JSON.stringify({disabled:!!k.disabled, value:String(k.value||''),"
            + "  sub:!document.getElementById('ruleSub').hidden,"
            + "  hint:String(document.getElementById('rfKeyHint').textContent||'')});})()"));
        Log($"fpEdit     = 首行「提取到规则」→ 弹窗 title=提取到规则 key.disabled={fpLock?["disabled"]}"
            + $" sub={fpLock?["sub"]} key=\"{fpLock?["value"]}\"");
        if (fpLock?["disabled"]?.GetValue<bool>() != true)
            c.Fail("fpEditLockKey", "从指纹库进来的路径没被锁住（#rfKey 应该 disabled）");
        if (string.IsNullOrWhiteSpace(fpLock?["value"]?.GetValue<string>()))
            c.Fail("fpEditKeyValue", "提取到规则的弹窗里路径是空的");

        long rulesBeforeCancel;
        using (var probe = Store.Open(db)) rulesBeforeCancel = probe.CountAppMapRules("C");
        await host.ExecuteScriptAsync("document.getElementById('rfCancel').click()");
        await c.RequireHasAsync("fpEditCancel",
            "String(!document.getElementById('ruleMask').hidden)", "false", 4000);
        await host.ExecuteScriptAsync(
            "document.querySelector('#rlTabs [data-tab=\"fp\"]').click()");
        await c.RequireAsync("fpTabBack",
            "String((document.querySelector('#rlTabs .rl-tab.is-on')||{dataset:{}}).dataset.tab)",
            v => v?.Contains("fp") == true, 5000);
        long rulesAfterCancel;
        using (var probe = Store.Open(db)) rulesAfterCancel = probe.CountAppMapRules("C");
        if (rulesAfterCancel != rulesBeforeCancel)
            c.Fail("fpCancelNoWrite", $"只是打开弹窗又取消，规则却从 {rulesBeforeCancel} 变成 {rulesAfterCancel}");

        // ③ 已提取的行才有「撤销」：点一次看它退回未提取
        var undoCount = 0;
        if (int.TryParse(((await host.ExecuteScriptAsync(
            "String(document.querySelectorAll('#rlFpRows [data-fpundo]').length)")) ?? "").Trim('"'),
            out var uc)) undoCount = uc;
        if (undoCount == 0)
        {
            c.Skip("fpUndo", "这一栏没有已提取的指纹行（没有 [data-fpundo]），撤销无从验");
        }
        else
        {
            await host.ExecuteScriptAsync(
                "(function(){var b=document.querySelector('#rlFpRows [data-fpundo]');"
                + "if(b)b.click();return 'ok';})()");
            await c.RequireEqAsync("fpUndoBack",
                "String(document.querySelectorAll('#rlFpRows [data-fpundo]').length)",
                (undoCount - 1).ToString(), 4000);

            // 撤销把那条规则标成待删（页面上多了一处未保存改动）—— 点规则行的「撤销」还原
            var undoRow = await host.ExecuteScriptAsync(
                "String(!!document.querySelector('#rlRows [data-undo]'))");
            if ((undoRow ?? "").Contains("true"))
            {
                await host.ExecuteScriptAsync(
                    "(function(){var b=document.querySelector('#rlRows [data-undo]');"
                    + "if(b)b.click();return 'ok';})()");
            }

            await c.RequireHasAsync("fpUndoNoDirty",
                "String(!!document.getElementById('rlSave') && document.getElementById('rlSave').disabled)",
                "true", 4000);
            Log($"fpUndo     = 已提取 {undoCount} 行 → 点撤销后剩 {undoCount - 1} 行（退回未提取），"
                + "并已把连带标删的规则撤销回原样");
        }

        // 回到「规则」栏，后面几段按规则页走
        await host.ExecuteScriptAsync(
            "document.querySelector('#rlTabs [data-tab=\"rules\"]').click()");
        await c.RequireHasAsync("fpBackToRules",
            "String((document.querySelector('#rlTabs .rl-tab.is-on')||{dataset:{}}).dataset.tab)",
            "rules", 5000);
    }


    /// <summary>
    /// 规则页盘符高亮不跟主视图联动
    /// </summary>
    private static async Task SmokeRulesVolume(SmokeCtx c)
    {
        var host = c.Host;
        void Log(string line) => c.Log(line);

        // 规则页的盘符高亮必须来自它自己的 state.volume，不能跟着主视图的 __dwVol 走。
        // 做法：在规则页里把 __dwVol 改掉再看高亮 —— 不变才算解耦（纯 DOM 操作，不发请求）。
        var rulesVolScript = """
            (function(){
              var on=function(){var a=document.querySelectorAll('#volSwitch .vol-pill');
                for(var i=0;i<a.length;i++){if(a[i].classList.contains('is-on')){
                  return a[i].getAttribute('data-vol');}}
                return '(none)';};
              var before=on();
              var keep=window.__dwVol;
              window.__dwVol=(keep==='C'?'D':'C');
              window.__dwChrome();
              var after=on();
              window.__dwVol=keep;
              window.__dwChrome();
              return '规则页='+before+' 改主视图后='+after
                +' '+(before===after?'不联动':'**联动**');
            })()
            """;
        Log($"rulesVol   = {await host.ExecuteScriptAsync(rulesVolScript)}  (expect 不联动)");

        await host.ExecuteScriptAsync(
            "document.querySelector('#rlTabs [data-tab=\"rules\"]').click();document.body.scrollTop=0");
    }


    /// <summary>
    /// 切卷压力测试：不看计时看节点同一性
    /// </summary>
    private static async Task SmokeSwitchStress(SmokeCtx c)
    {
        var host = c.Host;
        void Log(string line) => c.Log(line);

        // ---- 复现用户报的「切卷卡顿」：宿主刷新之后在 C/D 之间来回切 ----
        // 用户给的路径：进规则页规则栏 → 刷新 → 再进规则页 → 切 C/D 会卡。
        // 判据看 window.__dwSwitch（页面侧从点击到渲染完的毫秒数）是否递增。
        // 注意顺序：用户是**先在规则页规则栏**再刷新 —— reload 前 tab 要停在 rules。
        // （这里的「刷新」是宿主 `host.ReloadPage()`，不是用户按 Ctrl+R：加速键按设计关着。）
        await host.ExecuteScriptAsync(
            "document.querySelector('#rlTabs [data-tab=\"rules\"]').click()");
        await Task.Delay(200);
        host.ReloadPage();
        await c.RequireAsync("stressVolumesBack", "String((window.DW_VOLUMES||[]).length)",
            v => v is not null && v.Trim('"') != "0", 12000);
        await host.ExecuteScriptAsync("document.getElementById('menuRules').click()");
        await c.RequireHasAsync("stressRulesView", "String(window.__dwView)", "rules", 8000);
        await host.ExecuteScriptAsync(
            "document.querySelector('#rlTabs [data-tab=\"rules\"]').click()");
        await c.RequireAsync("stressRulesRows", "String(document.querySelectorAll('#rlRows tr').length)",
            v => v is not null && v.Trim('"') != "0", 6000);
        await host.ExecuteScriptAsync("window.__dwSwitch=[]");

        // 判据：切卷**不许重建**盘符那排。先拿住 D 那个节点，来回切完再看是不是同一个对象。
        // 这是「切卷卡 2.6 s」的根因判据 —— 当初 `renderSwitch()` 无条件 innerHTML 重建，
        // 把刚被点中的按钮一起扔掉，之后下一条注入脚本要等 2.6 s 才跑得起来。
        // 用节点同一性判定，不依赖计时，不会 flaky。
        await host.ExecuteScriptAsync(
            "(function(){window.__pillD=document.querySelector('#volSwitch [data-vol=\"D\"]');"
            + "return 'ok';})()");

        // 三个来回就够看递增了 —— 当年 82 → 153 → 297 → 582 精确翻倍，两轮就露馅。
        // 原来跑 10 轮、每轮死等 1.8 s，光这一段就 18 秒，占整轮的五分之一。
        // 现在等页面自己 push 完耗时再点下一次：正常一次几十毫秒，等的是真信号不是固定时长。
        async Task<bool> WaitSwitch(int want) => await c.RequireAsync(
            "switchStress" + want,
            "String((window.__dwSwitch||[]).length)",
            v => int.TryParse(v?.Trim('"'), out var n) && n >= want, 5000, 40);

        for (var k = 0; k < 3; k++)
        {
            await host.ExecuteScriptAsync(
                "(function(){var b=document.querySelector('#volSwitch [data-vol=\"D\"]');"
                + "if(b)b.click();return 'ok';})()");
            await WaitSwitch(2 * k + 1);
            await host.ExecuteScriptAsync(
                "(function(){var b=document.querySelector('#volSwitch [data-vol=\"C\"]');"
                + "if(b)b.click();return 'ok';})()");
            await WaitSwitch(2 * k + 2);
        }

        Log($"switchMs   = {await host.ExecuteScriptAsync(
            "(window.__dwSwitch||[]).join(',')")}  (期望每次几十 ms，不递增)");
        Log($"switchDom  = {await host.ExecuteScriptAsync(
            "(function(){return 'pills='+document.querySelectorAll('#volSwitch .vol-pill').length"
            + "+' rows='+document.querySelectorAll('#rlRows tr').length"
            + "+' hand='+document.querySelectorAll('#volSwitch').length;})()")}");
        var pillKeep = ((await host.ExecuteScriptAsync(
            "String(!!window.__pillD && window.__pillD === "
            + "document.querySelector('#volSwitch [data-vol=\"D\"]'))")) ?? "").Trim('"');
        Log($"pillKeep   = {pillKeep}  (expect true：切卷只改 class，不重建按钮)");
        if (pillKeep != "true")
            c.Fail("pillKeep", "切卷把盘符按钮重建了（节点不是同一个对象）");
        Log($"switchMax  = {await host.ExecuteScriptAsync(
            "String(Math.max.apply(null,(window.__dwSwitch||[0])))")} ms  (expect < 100)");
    }


    /// <summary>
    /// 左上角返回：回「进来之前那一页」
    /// </summary>
    private static async Task SmokeBackNav(SmokeCtx c)
    {
        var host = c.Host;
        void Log(string line) => c.Log(line);

        // 左上角返回：回「进来之前那一页」—— 这里是从 C 盘监控页进来的，就该回 C 盘
        await host.ExecuteScriptAsync("document.getElementById('rlBack').click()");
        await c.RequireAsync("backNavLeavesRules", "String(window.__dwView)",
            v => v is not null && !v.Contains("rules"), 6000);
        Log($"menuBack   = view={await host.ExecuteScriptAsync("String(window.__dwView)")}"
            + $" vol={await host.ExecuteScriptAsync("String(window.__dwVol)")}"
            + $" rulesOn={await host.ExecuteScriptAsync(
                "String(document.getElementById('menuRules').classList.contains('is-on'))")}"
            + $" rulesHidden={await host.ExecuteScriptAsync(
                "String(document.getElementById('viewRules').hidden)")}"
            + $" back={await host.ExecuteScriptAsync(
                "String(!document.getElementById('rlBack').hidden)")}"
            + "  (expect volume / C / false / true / false)");

        // 从总览进规则页 → 返回要回总览。返回记的是「进来之前那一页」，不是每次都跳到同一个页
        await host.ExecuteScriptAsync(
            "(function(){document.querySelector('#volSwitch [data-vol=\"\"]').click();return 'ok';})()");
        await c.RequireHasAsync("backNavToOverview", "String(window.__dwView)", "overview", 6000);
        await host.ExecuteScriptAsync("document.getElementById('menuRules').click()");
        await c.RequireHasAsync("backNavToRules", "String(window.__dwView)", "rules", 6000);
        await host.ExecuteScriptAsync("document.getElementById('rlBack').click()");
        await c.RequireHasAsync("backNavBackToOverview", "String(window.__dwView)", "overview", 6000);
        Log($"menuBack2  = view={await host.ExecuteScriptAsync("String(window.__dwView)")}"
            + $" rulesHidden={await host.ExecuteScriptAsync(
                "String(document.getElementById('viewRules').hidden)")}"
            + "  (expect overview / true：总览进来的就回总览)");
    }


    private static async Task<string> StatsAsync(WebViewHost host)
        => (await host.ExecuteScriptAsync("__dwStats()")) ?? "<null>";

    /// <summary>
    /// `ExecuteScriptAsync` 的返回值是**带引号的 JSON 字面量**（里面还套着转义），
    /// 想读结构化结果就得解两层。解不出来返回 null（调用方按「取不到」处理）。
    /// </summary>
    private static JsonNode? ParseJsJson(string? raw)
    {
        try
        {
            var inner = JsonNode.Parse(raw ?? "\"\"")?.GetValue<string>() ?? string.Empty;
            return inner.Length == 0 ? null : JsonNode.Parse(inner);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 量两条「下拉选择条」的底色 / 边框是不是同一个值（当前快照 vs 对比快照）。
    /// 返回 `OK|…` / `FAIL|…` / `SKIP|…`，由调用方决定记日志还是卡门。
    ///
    /// 这两条以前是拿 `#rangeBtn`（区间下拉）比的 —— 那个控件 2026 年就删了，
    /// `getComputedStyle(null)` 抛错被吞，判据成了摆设（2026-12-26 审计第 3 条）。
    /// </summary>
    private static async Task<string> BarCompareAsync(WebViewHost host)
    {
        var raw = await host.ExecuteScriptAsync(
            "(function(){var a=document.getElementById('snapBtn'),b=document.getElementById('cmpPickBtn');"
            + "if(!a||!b)return 'SKIP|找不到 snapBtn 或 cmpPickBtn';"
            + "var sa=getComputedStyle(a),sb=getComputedStyle(b);"
            + "if(!sa.backgroundColor||sa.backgroundColor==='rgba(0, 0, 0, 0)')return 'SKIP|取不到底色';"
            + "if(!sb.backgroundColor||sb.backgroundColor==='rgba(0, 0, 0, 0)')return 'SKIP|cmpPickBtn 底色读不出来';"
            + "var same=sa.backgroundColor===sb.backgroundColor&&sa.borderTopColor===sb.borderTopColor;"
            + "return (same?'OK|':'FAIL|')+'snap='+sa.backgroundColor+' cmp='+sb.backgroundColor"
            + "+' border='+sa.borderTopColor+'/'+sb.borderTopColor;})()");
        return (raw ?? string.Empty).Trim().Trim('"');
    }

    private static string DefaultDb() => AppPaths.Db;

    /// <summary>冒烟库的快照上限。一轮回归会新增 2–3 份，留 30 份够验历史，也不至于撑爆。</summary>
    private const int SmokeSnapshotCap = 30;

    /// <summary>回归用例的判据页面 —— 标题是唯一断言的锚点，别改。</summary>
    private static string SelfTestPage() =>
        $"<!doctype html><meta charset=utf-8><title>{SelfTestTitle}</title>" +
        "<body style='background:#14161a;color:#e6e9ef;font:16px system-ui'>self-test</body>";

    /// <summary>
    /// 数据桥：把最新一份快照转成现役面板的结构，注入前端（<c>window.__dwBoot</c>）。
    /// 结构由 <see cref="DashboardExport"/> 产出，与 dashboard.html 完全同构 —— 那个页面的
    /// 渲染代码一行没动，所以出问题只可能在这条数据边界上。
    /// 没有库 / 读失败时注入 null（页面显示「没有可用的扫描数据」），主流程不中断。
    /// </summary>
    /// <summary>
    /// 首屏加载（第一帧画完之后调，一次导航一次）。
    ///
    /// 推哪个卷由设置里的「启动页」决定：选了某个盘就推那个盘（页面也是直接进那一页），
    /// 选总览则推 C（页面的 <c>__dwVol</c> 初值就是 C）。
    ///
    /// 跟「页面点盘来要数据」走的是同一条路（<see cref="InjectDashboardAsync"/>）：
    /// 先推卷清单，再按缓存键取数据。命中缓存时全程几十毫秒，所以不需要预热。
    /// </summary>
    private static async Task InjectFirstScreenAsync(WebViewHost host, string? dbPath)
    {
        try
        {
            await InjectPendingCountAsync(host, dbPath);

            // 启动页选了个盘就推那个盘 —— 不然页面已经切到 D 了，宿主还在推 C，
            // 表现就是「停在 D 的页面上一直显示正在加载」（2026-11-15 踩过）。
            var start = SettingsStore.StartPage;
            var vol = start.Length == 1 ? start : "C";
            await InjectDashboardAsync(host, dbPath, vol);
        }
        catch (Exception ex)
        {
            ErrorLog.Report("inject-boot", ex);
            await host.ExecuteScriptAsync("window.__dwBoot(null)");
            _ = ArmPaintProbeAsync(host);
        }
    }

    /// <summary>
    /// 首屏那份的缓存路径。**必须用打开着的库算**：它要把规则表指纹、基线、该卷快照表指纹
    /// 一起卷进去，见 <see cref="Panz.Core.Store.ViewCache"/>。
    /// </summary>
    private static string BootCacheKey(Store store, long snapshotId)
        => Panz.Core.Store.DashboardExport.BootCacheKey(store, snapshotId);

    /// <summary>
    /// 首屏那一份：**先看磁盘缓存**，没有再算（算完顺手写回去）。
    ///
    /// 同一台机器、同一份快照、同一套规则，算出来的 JSON 逐字节相同 ——
    /// 所以 0.8 s 的 ViewBuilder + diff 完全可以换成读一个 190 KB 的文件。
    /// （2026-11-24 把按 path 全表扫的那条 JOIN 改掉之后，现算从 3.4 s 降到 0.8 s。）
    ///
    /// **必须在线程池上跑**：调用它的两条路（启动预热、页面来要）原来都压在主线程，
    /// 日志里那条 `stall host-ui 2047 ms` 就是它。
    /// </summary>
    private static BootPayload BuildBootPayload(string dbPath, long snapshotId, string key, string tag = "")
    {
        try
        {
            if (snapshotId <= 0 || key.Length == 0)
                return new BootPayload(0, string.Empty, null, null);

            using var store = Store.Open(dbPath);
            var tJson = Clock.ElapsedMilliseconds;
            // 读缓存 / 现算 / 写回都在 Core 里（DashboardExport.BootJson），
            // 这里只负责计时与打点 —— key 和写盘逻辑只有一处。
            var json = DashboardExport.BootJson(store, snapshotId, out _, out var bootPart, out var fromCache);
            if (fromCache)
            {
                T($"  ├ BuildBoot 命中磁盘缓存 {json.Length:N0} chars{tag}");
                ErrorLog.Note("cache", $"boot hit #{snapshotId} {json.Length:N0} chars {Path.GetFileName(key)}");
            }
            else
            {
                T($"  ├ BuildBoot {json.Length:N0} chars @ {Clock.ElapsedMilliseconds - tJson} ms{tag}");
            }

            return new BootPayload(snapshotId, key, json, bootPart);
        }
        catch (Exception ex)
        {
            ErrorLog.Report("build-boot", ex);
            return new BootPayload(0, string.Empty, null, null);
        }
    }

    /// <summary>
    /// 卷清单：容量 / 卷标 / 型号 / 介质问 Windows（实测 4 个卷合计 0.5 ms，不需要管理员），
    /// 文件数 / 目录数 / 无权限 / 扫描耗时取该卷最新一份快照。首屏总览和顶部按钮都靠它。
    /// </summary>
    /// <summary>
    /// 标题栏「规则」右上角那个未读角标。数字是**全库**待复核条数 —— 角标在每一页都在，
    /// 只数当前卷会让人以为别的盘没事。
    /// </summary>
    private static async Task InjectPendingCountAsync(WebViewHost host, string? dbPath)
    {
        try
        {
            var db = dbPath ?? DefaultDb();
            var n = 0;
            var byVol = new StringBuilder();
            byVol.Append('{');

            if (File.Exists(db))
            {
                using var store = Store.Open(db);
                n = store.CountPending();

                // 每卷各多少：规则页那排盘符上的红点。口径跟列表一致（按「带 pending 的最新快照」）。
                var first = true;
                foreach (var kv in store.CountPendingByVolume())
                {
                    if (!first) byVol.Append(',');
                    first = false;
                    byVol.Append(JsonText.Quote(kv.Key)).Append(':').Append(JsonText.Int(kv.Value));
                }
            }

            byVol.Append('}');
            // 这条是「当前有多少待复核」的快照，不是耗时 —— 走 status 通道，不受阈值影响
            ErrorLog.Note("status", $"待复核 {n} 条 / 分布 {byVol}");
            await host.ExecuteScriptAsync(
                $"window.__dwPendingCount && window.__dwPendingCount({{total:{n},byVol:{byVol}}})");
        }
        catch (Exception ex)
        {
            ErrorLog.Report("pending-count", ex);
        }
    }

    private static async Task InjectVolumesAsync(WebViewHost host, string? dbPath)
    {
        var json = VolumeInventory.CollectJson(dbPath);
        await host.ExecuteScriptAsync($"window.__dwVolumes({json})");
    }

    /// <summary>
    /// 把最新一份快照转成面板结构注入前端。<paramref name="volume"/> 给定时**只取该卷的快照** ——
    /// 全库最新那份可能是别的盘的，点 D: 却显示 C 的数据就是这么来的。
    /// 该卷没有扫描记录时注入 null，页面走空态。
    /// </summary>
    /// <summary>
    /// 保存规则之后按用户选的方式重建归属。返回一句给用户看的回执，不需要重建时返回 null。
    ///
    /// <paramref name="mode"/>：
    ///   · <c>latest</c> —— 只重算该卷最新那份（几百毫秒，日常用）
    ///   · <c>all</c>    —— 该卷全部历史快照（本机 58 份约 40 秒，丢到线程池跑，界面不卡；
    ///                     每份约 0.7 s 是「读 8.4 万行 + 重新打标 + 写归属」，见 Reclassify）
    ///   · <c>none</c>   —— 不重建，等下次扫描自然生效
    ///
    /// 三档都不重扫、不新建快照：只把 <c>dir_attribution</c> 整份替换掉。
    /// 区别只是替换几份。历史快照的时间线不会被规则调整切碎。
    ///
    /// <c>Blocked</c> = 扫描（或另一次重建）还在跑，这次一步都没做 —— 调用方要用
    /// 它决定是回一句 error 还是把「已保存、未重建」并进成功回执（2026-11-19）。
    ///
    /// <paramref name="onProgress"/>：每算完一份快照回调一次 (已完成, 总数)。
    /// 在**线程池线程**上回调，调用方自己负责marshal 回 UI 线程（ExecuteScriptAsync 是 STA 的）。
    /// </summary>
    /// <summary>
    /// 把重建进度做成一个能从**线程池线程**安全调用的回调。
    ///
    /// 进度是在 <c>Task.Run</c> 的循环里产生的，而 <c>ExecuteScriptAsync</c> 必须在创建
    /// WebView2 的那条 STA 线程上调 —— 所以这里抓住当前（UI 线程的）同步上下文，
    /// 用 <c>Post</c> 投递回去。拿不到上下文就静默丢掉进度，重建本身不受影响。
    /// </summary>
    private static Action<int, int> RebuildProgressTo(WebViewHost host)
    {
        var ui = SynchronizationContext.Current;
        return (done, total) =>
        {
            if (ui is null) return;
            ui.Post(_ =>
            {
                try
                {
                    _ = host.ExecuteScriptAsync(
                        $"window.__dwRebuildProgress&&window.__dwRebuildProgress({done},{total})");
                }
                catch (Exception ex)
                {
                    ErrorLog.Note("rebuild-progress", ex.Message);
                }
            }, null);
        };
    }

    private static async Task<(string? Receipt, bool Blocked)> RebuildAttributionAsync(
        string? dbPath, string? volume, string mode, Action<int, int>? onProgress = null)
    {
        if (mode is not ("latest" or "all"))
            return (null, false);

        var vol = string.IsNullOrWhiteSpace(volume) ? "C" : volume!.Trim().TrimEnd(':', '\\').ToUpperInvariant();
        var touched = false;
        try
        {
            var db = dbPath ?? DefaultDb();
            if (!File.Exists(db))
                return (null, false);

            /* 扫描 / 重建互斥（2026-11-19）：两者都写 dir_attribution、抢同一把 SQLite 写锁，
               界面上又只有一颗 #scanBtn —— 重建会把「扫描中…」直接顶成「重建中…」。
               拿不到就退回去让用户等，不排队也不静默跳过。
               页面侧 openSave / openBuildDialog 也挡了一道，这里守的是跨进程那种情况：
               App 重开后不知道上一个 Helper 还在扫（页面按钮上是空的）。 */
            using var lease = TaskLease.TryAcquire(db, "rebuild", vol);
            if (lease is null)
            {
                var busy = TaskLease.BusyWith(db) ?? "另一个任务";
                ErrorLog.Note("rules", $"重建 {vol} 被拒：{busy}还没结束");
                return ($"{busy}还没结束，本次没有重建；等它跑完再点「重建 {vol} 盘」", true);
            }

            // 归属马上要重算，缓存里那几份 JSON 立刻过期（快照 id 不变、内容变了）。
            // 放在拿到租约之后：被扫描挡住时数据一个字都没动，清缓存只会让下次首屏白重建一遍。
            // 世代号一起 +1：已经把旧数据算到一半的在途请求，回来时会被丢掉、不写缓存。
            touched = true;
            BumpVolGeneration(vol);
            SnapCache.Clear();
            SnapPartCache.Clear();
            Panz.Core.Store.ViewCache.Clear();
            _lastBoot = null;

            // 先把要重算的 id 定下来（库只开一瞬间），真正重算在下一段，避免跨线程用同一个连接
            List<long> ids;
            using (var store = Store.Open(db))
            {
                if (mode == "latest")
                {
                    ids = store.LatestDoneByRoot().TryGetValue(vol + ":\\", out var hit)
                        ? [hit.Id]
                        : [];
                }
                else
                {
                    // 只重算这个盘符根（C:\）的快照。子目录扫描的快照（测试扫 C:\Windows\Fonts）
                    // 首字母也是 C，按首字母过滤会把它们一起重算 —— 那是另一个口径，别混进来。
                    ids = store.ListDoneSnapshotRoots()
                        .Where(s => string.Equals(s.Root.TrimEnd('\\'), vol + ":", StringComparison.OrdinalIgnoreCase))
                        .Select(s => s.Id)
                        .ToList();
                }
            }

            if (ids.Count == 0)
                return ("这个卷还没有快照，没什么可重算的", false);

            var sw = System.Diagnostics.Stopwatch.StartNew();

            // 全部历史可能是几秒的纯 CPU/IO，放线程池：否则消息循环停在那里，窗口会假死。
            // 每份快照自己一个只读事务，同一时间只有一条写连接，不会互相锁。
            //
            // 待复核清单只有在重算到「该卷最新那份」时才会被改（Reclassify 内部判的），
            // 所以 --all 跑完，变化量全部来自那一份，累加不会重复。
            var (dirs, apps, pendText) = await Task.Run(() =>
            {
                var dirTotal = 0;
                var appTotal = 0;
                var pendAdded = 0;
                var pendRemoved = 0;
                var pendTotal = 0;
                var pendCand = 0;
                var synced = false;
                using var store = Store.Open(db);
                var map = LoadMap(store, vol);
                var latestId = store.LatestDoneSnapshotIdForVolume(vol);
                var doneCount = 0;
                foreach (var id in ids)
                {
                    var r = Reclassify.Run(store, id, map);
                    dirTotal += r.DirCount;
                    appTotal = r.AppCount;

                    // 进度推给页面：58 份历史快照要几十秒，没有进度就只剩一个转圈的按钮。
                    // 同时它也是页面的心跳 —— 固定超时会把「还在跑」当成「宿主没有响应」。
                    doneCount++;
                    onProgress?.Invoke(doneCount, ids.Count);

                    /* 重建之后按**当前**指纹库重算命中表 —— 但只在「表非空且签名对不上」时做。
                       指纹库随程序升级换过，而这张表只有扫描和重建会写：
                       用户不重新扫描、只重建时，库里的新条目也要能进规则页。

                       表为空不补：那说明这个卷从没扫过（重建本身没有快照可算），
                       或者扫描时一条指纹都没命中 —— 两种都不该在这里现算（2026-11-20 用户定）。
                       签名一致也不补：同一份库、同一批目录，命中集合不会变。

                       只对最新那份做：表是按卷存的，历史快照重算不影响它的口径。
                       失败只记日志，重建本身已经完成，不该因为一张展示用的表报错。 */
                    if (id == latestId)
                    {
                        try
                        {
                            var lib = Panz.Core.Rules.Fingerprint.Fingerprints.Shared;
                            var rec = store.ReadFingerprintHits(vol);

                            if (rec.Keys.Count == 0 || rec.Signature == lib.Signature)
                            {
                                ErrorLog.Note("fingerprint-hits",
                                    $"rebuild vol={vol} snap=#{id} 跳过："
                                    + (rec.Keys.Count == 0 ? "表为空" : $"命中表已是这份库算的（{rec.Signature}）"));
                            }
                            else
                            {
                                var hitKeys = Panz.Core.Rules.Fingerprint.FingerprintHitScan.Scan(
                                    store.ReadSnapshotPaths(id), vol, lib);
                                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                foreach (var e in lib.Entries) known.Add(e.Key);

                                var (kept, written, pruned) =
                                    store.ReplaceFingerprintHits(vol, hitKeys, known, id, lib.Signature);
                                ErrorLog.Note("fingerprint-hits",
                                    $"rebuild vol={vol} snap=#{id} 命中 {written} / 保留历史 {kept} / 清理孤儿 {pruned} / 库 {lib.Signature}（原 {rec.Signature}）");
                            }
                        }
                        catch (Exception ex)
                        {
                            ErrorLog.Report("fingerprint-hits", ex);
                        }
                    }

                    if (r.PendingSkipReason.Length > 0)
                        continue;       // --all 里非最新那几份不同步，属正常

                    synced = true;
                    pendAdded += r.PendingAdded;
                    pendRemoved += r.PendingRemoved;
                    pendCand += r.PendingCandidates;
                    pendTotal = r.PendingCount;
                }

                var text = synced
                    ? $"待复核 +{pendAdded} / −{pendRemoved}，该卷现有 {pendTotal} 条（推导命中 {pendCand}）"
                    : string.Empty;

                return (dirTotal, appTotal, text);
            });

            sw.Stop();
            // 重建期间并发消息可能按半新半旧的库写完缓存、或已经在途 —— 完成时再作废一次世代、
            // 再清一遍，随后页面重取（或首屏注入）拿到的才一定是重建后的归属（2026-12-25）。
            BumpVolGeneration(vol);
            SnapCache.Clear();
            SnapPartCache.Clear();
            Panz.Core.Store.ViewCache.Clear();
            _lastBoot = null;
            T($"  └ 重建归属 {ids.Count} 份 / {dirs:N0} 目录 · {apps} 应用 @ {sw.ElapsedMilliseconds} ms"
                + (pendText.Length > 0 ? $" · {pendText}" : " · 待复核未同步"));

            var head = ids.Count == 1
                ? $"已重算最新 1 份快照（{dirs:N0} 个目录，{sw.ElapsedMilliseconds} ms）"
                : $"已重算 {ids.Count} 份历史快照（{dirs:N0} 个目录，{sw.ElapsedMilliseconds} ms）";

            return (pendText.Length > 0 ? $"{head}；{pendText}" : head, false);
        }
        catch (Exception ex)
        {
            ErrorLog.Report("reclassify", ex);
            if (touched)
            {
                BumpVolGeneration(vol);
                SnapCache.Clear();
                SnapPartCache.Clear();
                Panz.Core.Store.ViewCache.Clear();
                _lastBoot = null;
            }
            return ("重算失败：" + ex.Message, false);
        }
    }

    /// <summary>
    /// 重建归属完成后、重推首屏之前通知页面：清掉该卷页面侧的按快照/基线缓存并递增页面数据世代。
    /// 只用现有脚本注入通道（<c>window.__dwDataChanged</c>）；旧页面没有这个函数时静默跳过。
    /// </summary>
    private static async Task NotifyPageDataChangedAsync(WebViewHost host, string? vol)
    {
        var v = string.IsNullOrWhiteSpace(vol) ? "C" : vol!.Trim().TrimEnd(':', '\\').ToUpperInvariant();
        if (v.Length == 0) return;
        try
        {
            await host.ExecuteScriptAsync(
                $"window.__dwDataChanged && window.__dwDataChanged({JsonLiteral(v)})");
        }
        catch (Exception ex)
        {
            ErrorLog.Note("rebuild-notify", ex.Message);
        }
    }

    /// <param name="withVolumes">
    /// 顺带重推一次卷清单（卡片上的「可用 / 已用」是实时读 Windows 的）。
    /// **只有「打开」这一路要带**（首屏注入、页面 reload 恢复）；扫描完 / 保存规则 / 重建归属 /
    /// 切快照 / 裁快照这些时机用户没在看容量，顺手读一遍只会让卡片数字莫名跳一格（2026-11-24 用户定）。
    /// 页面自己的两个读数时机（切总览、点卡片）走 <c>action: volumes</c>，不经过这里。
    /// </param>
    private static async Task InjectDashboardAsync(
        WebViewHost host, string? dbPath, string? volume = null, bool withVolumes = true, long req = 0)
    {
        var tEnter = Clock.ElapsedMilliseconds;
        var path = dbPath ?? DefaultDb();
        // 页面发起的 action:'boot' 会带请求号，原样回传给 __dwBoot —— 页面据此丢弃
        // 过期 / 错盘 / 被更新请求取代的响应（宿主消息回调是并发的，先发后到会乱序）。
        // 宿主主动推（首屏、刷新恢复、扫描完成、重建归属）没有请求号，传 0（页面按推送规则处理）。
        var bootTail = req > 0 ? $", {req}" : string.Empty;
        try
        {
            if (withVolumes)
                await InjectVolumesAsync(host, dbPath);

            if (!File.Exists(path))
            {
                await host.ExecuteScriptAsync($"window.__dwBoot(null{bootTail})");
                _ = ArmPaintProbeAsync(host);
                return;
            }

            var tOpen = Clock.ElapsedMilliseconds;
            long? latest = null;
            var key = string.Empty;
            using (var store = Store.Open(path))
            {
                if (!string.IsNullOrEmpty(volume))
                {
                    var byRoot = store.LatestDoneByRoot();
                    if (byRoot.TryGetValue(volume + ":\\", out var hit))
                        latest = hit.Id;
                }
                else
                {
                    var snaps = store.ListDoneSnapshots();
                    if (snaps.Count > 0)
                        latest = snaps[^1].Id;
                }

                // 缓存键在这里算一次：拿它判断「手上那份还是不是这一份」，
                // 比记 id 稳 —— 规则表、基线、快照表任何一样变了，键就不同。
                if (latest is not null)
                    key = BootCacheKey(store, latest.Value);
            }

            T($"  ├ SQLite 打开 + 定位快照（{(volume ?? "任意")}）@ {Clock.ElapsedMilliseconds - tOpen} ms");
            if (latest is null)
            {
                // 这个卷还没扫过 —— 页面显示空态，不是「加载失败」
                await host.ExecuteScriptAsync($"window.__dwBoot(null{bootTail})");
                _ = ArmPaintProbeAsync(host);
                return;
            }

            // 同一份数据再来要一次（页面刷新后点回同一个卷、扫描后又点回来）：直接推，不再开库。
            if (_lastBoot is { } done && done.Key == key)
            {
                T($"  ├ 复用刚推过的那份（#{done.Id}，不重算）");
                await host.ExecuteScriptAsync($"window.__dwBoot({done.Json}{bootTail})");
                _ = ArmPaintProbeAsync(host);
                return;
            }

            // 定位耗时单独一行：这段和 helper 写库落在同一个时间窗里，容易互相拖，
            // 光看累计的 timing 行分不清「等锁」和「自己在算」。绝对值从入口算起。
            ErrorLog.Note("timing",
                $"dashboard 定位 {Clock.ElapsedMilliseconds - tEnter} ms（卷 {volume ?? "任意"}）");

            // 缓存 / 现算都丢到线程池：0.8 s 的 ViewBuilder + diff 压在主线程上就是窗口卡一下。
            // （这是 2026-11-24 优化之后的数；之前 3.4 s，卡得更明显。）
            var tBoot = Clock.ElapsedMilliseconds;
            var payload = await Task.Run(() => BuildBootPayload(path, latest.Value, key));
            if (payload.Part is not null)
                RememberPart(payload.Part);
            if (payload.Json is not null)
                _lastBoot = (payload.Key, payload.Id, payload.Json);
            ErrorLog.Note("timing",
                $"dashboard 首屏构建 {Clock.ElapsedMilliseconds - tBoot} ms（{payload.Json?.Length ?? 0} chars）");

            var tCall = Clock.ElapsedMilliseconds;
            await host.ExecuteScriptAsync($"window.__dwBoot({payload.Json ?? "null"}{bootTail})");
            T($"  └ ExecuteScript(__dwBoot) @ {Clock.ElapsedMilliseconds - tCall} ms");
            ErrorLog.Note("timing",
                $"dashboard 注入全程 {Clock.ElapsedMilliseconds - tEnter} ms");
            _ = ArmPaintProbeAsync(host);
        }
        catch (Exception ex)
        {
            ErrorLog.Report("inject-dashboard", ex);
            await host.ExecuteScriptAsync($"window.__dwBoot(null{bootTail})");
            _ = ArmPaintProbeAsync(host);
        }
        finally
        {
            /* 数据推完之后把「有任务在跑」补回去：首屏、切卷、扫描后重载都走这个方法，
               放 finally 是因为上面三条 return（没有库 / 没有快照 / 命中缓存）一样需要它。
               必须排在 __dwBoot 之后 —— 页面 renderHead 会把副标题改写成快照时间。 */
            try { await PushBusyStateAsync(host, path); }
            catch (Exception ex) { ErrorLog.Report("busy-restore", ex); }
        }
    }

    /// <summary>
    /// 双 rAF 之后回一条 painted：那一刻浏览器已经把这一帧真的画出来了。
    /// 「启动到界面完全显示」的终点是它，不是 <c>__dwBoot</c> 返回的那一瞬间 ——
    /// 后者只说明脚本执行完，重排重绘还在后面。
    /// </summary>
    private static Task<string?> ArmPaintProbeAsync(WebViewHost host) =>
        host.ExecuteScriptAsync(
            "requestAnimationFrame(function(){requestAnimationFrame(function(){"
            + "try{window.chrome.webview.postMessage({action:'painted',stage:'data'});}catch(e){}"
            + "});});");

    /// <summary>
    /// 跑一条 AI 复核，把结果推给页面。
    ///
    /// **不改库**：结论只回填页面草稿（标成「已修改」），用户点保存才走原来那条 ApplyBatch。
    /// 模型给的是建议，静默入库就等于把「不保证质量」的结论当成事实。
    /// 审计照写 <c>review_calls</c> —— 它是「这一轮模型到底看了什么」的唯一记录。
    /// </summary>
    /// <summary>
    /// 给「规则页点 AI 取证」补一条最小待复核项：路径取归一化后的值，体量取最近一份快照里的客观数据。
    ///
    /// 为什么需要：<see cref="RunAiReviewAsync"/> 原来只认 pending_items 里的行，
    /// 而规则页上那些路径基本都已经判过了、pending 里早就没有它们 —— 直接返回「待复核里没有这条」，
    /// 按钮等于白给。取证工具只需要路径和（提示词里要用的）体量，不需要「仍在待复核」这个状态。
    /// </summary>
    /// <summary>
    /// 给「点 AI 取证」造一条最小待复核项：路径取归一化后的值，体量取快照里的客观数据。
    ///
    /// **不再先查 pending_items**（2026-11-06 用户要求）：取证的输入只是「一个路径」，
    /// 待复核栏和规则页两颗按钮做的是同一件事。待复核行本来就可能已经判过 / 刚被删掉 / 低于门槛，
    /// 先查列表只会平白挡掉一批合法的取证请求；查不到快照才是真没东西可查。
    ///
    /// 顺带把找到的快照 id 一起吐出去 —— 调用方要用它建 <see cref="Panz.Core.Llm.ReviewTools"/>，
    /// 让「查数据」和「取证工具读数据」落在同一份快照上。
    /// </summary>
    private static (Panz.Core.Store.PendingRow Row, long SnapshotId)? SyntheticPending(
        Panz.Core.Store.Store store, string path)
    {
        if (path.Length < 3 || path[1] != ':')
        {
            Panz.Core.Diagnostics.ErrorLog.Note("ai-evidence", $"跳过 {path}：不是带盘符的绝对路径");
            return null;
        }

        // 快照的 root 存的是原样大小写（C:\），规则键是归一化后的小写（c:\），
        // 以前这里是直接拼了去比，一条都匹配不上 —— 规则页点 AI 取证就报「查不到这个路径」。
        // ListDoneSnapshots 现在按 NOCASE 比，这里再兜一次大写，两处都不靠对方。
        var root = char.ToUpperInvariant(path[0]) + ":\\";
        var snaps = store.ListDoneSnapshots(root);
        if (snaps.Count == 0)
        {
            Panz.Core.Diagnostics.ErrorLog.Note("ai-evidence", $"跳过 {path}：{root} 没有任何 done 快照");
            return null;
        }

        // 从最新往回找：最新那份可能是一次低权限扫描（看不到这个目录），
        // 往前翻一份能取到数据的就够了 —— 取证要的是「体量」，不是「最新」。
        for (var i = snaps.Count - 1; i >= 0; i--)
        {
            if (store.ReadDirFacts(snaps[i].Id, path) is not { } fact)
                continue;

            Panz.Core.Diagnostics.ErrorLog.Note("ai-evidence",
                $"{path} ← 快照 #{snaps[i].Id}：{fact.Alloc:N0} B / {fact.FileCount} 个文件");
            return (new Panz.Core.Store.PendingRow(
                Path: path,
                Alloc: fact.Alloc,
                RawAlloc: fact.Alloc,
                OwnAlloc: fact.SelfAlloc,
                Files: fact.FileCount,
                GuessCat: string.Empty,
                SubCat: string.Empty,
                WideParent: string.Empty,
                Reason: "手动取证"), snaps[i].Id);
        }

        Panz.Core.Diagnostics.ErrorLog.Note("ai-evidence",
            $"跳过 {path}：{snaps.Count} 份快照里都没有这个路径");
        return null;
    }

    private static async Task RunAiReviewAsync(WebViewHost host, string? dbPath, string path)
    {
        // 双档统一解析：custom 走 model.json（带 model），trial 走 settings.json 的 ai.trialKey + /ai/relay（不带 model）。
        var ai = Panz.Core.Llm.AiConfig.Load();
        var target = path;

        try
        {
            if (path.Length == 0)
            {
                await PushAiResultAsync(host, "{\"ok\":false,\"error\":\"取证失败，路径为空。\"}");
                return;
            }

            using var store = Store.Open(dbPath ?? DefaultDb());
            // 页面发来的是归一化后的 key，但这里再归一化一次 —— 命令/脚本直接打
            // {action:'review'} 时可能是原始大小写或正斜杠
            var wanted = Panz.Core.Llm.PathGuard.Normalize(path) ?? path;

            // 规则键里的 <user> 是**跨机器占位符**（PathCanon.UserToken），快照里存的是真实用户名。
            // 不展开的话，规则页点 AI 取证必然报「查不到这个路径」（2026-11-09 用户报的）：
            // 待复核那边落库的是真实路径，只有规则页会把规范化键直接发过来。
            if (wanted.Contains(Panz.Core.Rules.Fingerprint.PathCanon.UserToken, StringComparison.OrdinalIgnoreCase))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var user = System.IO.Path.GetFileName(home);
                if (user.Length > 0)
                    wanted = wanted.Replace(Panz.Core.Rules.Fingerprint.PathCanon.UserToken, user,
                                            StringComparison.OrdinalIgnoreCase);
            }

            // **不看待复核列表**（2026-11-06 用户要求）：取证吃的是一个路径，
            // 待复核栏和规则页两颗按钮做的事完全一样。原来先查 pending_items、
            // 查不到才补快照数据，结果是「已经判过的路径」取不了证 —— 偏偏那些才最需要。
            var evidence = SyntheticPending(store, wanted);
            if (evidence is not { } got)
            {
                await PushAiResultAsync(host,
                    "{\"ok\":false,\"path\":" + JsonLiteral(path)
                    + ",\"error\":\"取证失败，最近一份快照里查不到这个路径。\"}");
                return;
            }

            var item = got.Row;
            // 用「找到数据的那一份快照」，不是「最新那一份」—— 取证工具读的数据
            // 必须和候选行上的体量是同一份，否则模型看到的数和行上写的数对不上。
            var snapshotId = got.SnapshotId;

            var tools = new Panz.Core.Llm.ReviewTools(store, snapshotId, item.Path);
            var watch = System.Diagnostics.Stopwatch.StartNew();

            // 过程事件推给页面的流式窗口。两个约束叠在一起，所以只能这么写：
            //
            // ① 必须串行 —— RunAsync 的增量回调来自网络读线程，fire-and-forget 会乱序；
            // ② 必须在 **UI 线程** 上调 —— ExecuteScriptAsync 只能在 WebView 的创建线程上
            //    执行，丢到线程池会抛「Unexpected HRESULT from a COM component」，
            //    每条增量静默丢失（2026-11-01 实测：日志里全是这条，页面一片空白）。
            //
            // 所以消费循环就在这里（本方法起手还在 UI 线程）启动，靠 WaitToReadAsync/await
            // 把「等待」让给消息循环，逐条推完再取下一条。
            var queue = System.Threading.Channels.Channel.CreateUnbounded<string>(
                new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true });

            var pushed = 0;
            var pushErrors = 0;

            async Task PumpAsync()
            {
                while (await queue.Reader.WaitToReadAsync().ConfigureAwait(true))
                {
                    while (queue.Reader.TryRead(out var js))
                    {
                        try
                        {
                            await host.ExecuteScriptAsync($"window.__dwAiStream({js})").ConfigureAwait(true);
                            pushed++;
                        }
                        catch (Exception ex)
                        {
                            pushErrors++;
                            ErrorLog.Note("ai-stream", ex.Message);
                        }
                    }
                }
            }

            var pump = PumpAsync();

            var outcome = await Panz.Core.Llm.ReviewRunner.RunAsync(
                tools, item, ai, CancellationToken.None,
                line => ErrorLog.Note("ai-review", $"{item.Path} {line}"),
                ev => queue.Writer.TryWrite(AiEventJson(ev)));
            watch.Stop();

            queue.Writer.TryComplete();
            await pump;
            // 这条同时是诊断：事件数为 0 说明模型没吐任何东西（或 streaming 没生效），
            // 有错误数说明推送通道本身坏了（比如不在 UI 线程上调 ExecuteScript）。
            ErrorLog.Note("ai-stream", $"{item.Path} pushed={pushed} errors={pushErrors}");

            if (tools.Audit.Count > 0)
            {
                var session = DateTimeOffset.Now.ToString("yyyyMMdd_HHmmss") + "_"
                              + Guid.NewGuid().ToString("N")[..6];
                store.AppendReviewCalls(session, tools.Audit.Select(r =>
                    (r.Seq, r.Tool, r.Args, r.Ok, r.Bytes, r.Ms, r.Note)));
                ErrorLog.Note("ai-review", $"{item.Path} audit={tools.Audit.Count} session={session}");
            }

            ErrorLog.Note("ai-review",
                $"{item.Path} {(outcome.Ok ? "ok" : "fail")} rounds={outcome.Rounds} "
                + $"tokens={outcome.PromptTokens}+{outcome.CompletionTokens} {watch.ElapsedMilliseconds}ms");

            if (!outcome.Ok)
            {
                // 回灌一律用**请求时的原始 path**，不是 item.Path：页面上按这个键找行
                // （规则行的 key 是规范化形式，含 <user>），换成展开后的真实路径就匹配不上，
                // 那一行的「取证中…」会永远不复位（2026-11-09 用户报的）。
                await PushAiResultAsync(host,
                    "{\"ok\":false,\"path\":" + JsonLiteral(path)
                    + ",\"error\":" + JsonLiteral(outcome.Error) + "}");
                return;
            }

            var payload = new System.Text.StringBuilder(512);
            payload.Append("{\"ok\":true,\"path\":").Append(JsonLiteral(path))
                   // 免费试用档没有模型名（请求不带 model）：回传时标成档位，别露出空串。
                   .Append(",\"model\":").Append(JsonLiteral(ai.IsTrial ? "免费试用" : ai.Custom.Model))
                   .Append(",\"text\":").Append(JsonLiteral(Clip(outcome.FinalText, 400)));

            if (outcome.HasDecision)
            {
                using var doc = System.Text.Json.JsonDocument.Parse(outcome.DecisionJson);
                var r = doc.RootElement;
                payload.Append(",\"form\":").Append(JsonLiteral(Str(r, "form")))
                       .Append(",\"app\":").Append(JsonLiteral(Str(r, "app")))
                       .Append(",\"cat\":").Append(JsonLiteral(Str(r, "cat")))
                       .Append(",\"note\":").Append(JsonLiteral(Str(r, "note")));
            }
            else if (outcome.UndecidedNote.Length > 0)
            {
                // 没结论，但模型正文里写了「查了什么、为什么定不了」（UndecidedNote）。这段话要带到页面上：
                // 只弹一句「模型没下结论」，用户下次点开同一条还是什么都不知道。
                payload.Append(",\"undecided\":true,\"note\":")
                       .Append(JsonLiteral(Clip(outcome.UndecidedNote, 600)));
            }

            payload.Append('}');
            await PushAiResultAsync(host, payload.ToString());
        }
        catch (Exception ex)
        {
            ErrorLog.Report("ai-review", ex);
            // 前缀写在这里，页面不再自己拼 —— 否则「取证失败」会被套成「复核失败：取证失败：…」
            await PushAiResultAsync(host,
                "{\"ok\":false,\"path\":" + JsonLiteral(target)
                + ",\"error\":" + JsonLiteral("取证失败：" + ex.Message) + "}");
        }
    }

    /// <summary>
    /// 在资源管理器里打开某个路径。返回 (是否打开, 错误文案)。
    ///
    /// 规则和待复核里的路径是「当时扫到过的目录」，可能早被删了 —— 直接 explorer 一个
    /// 不存在的路径会弹系统错误框，所以这里自己往上找第一个还存在的祖先。
    /// 只认 <c>X:\</c> 形态：UNC 和相对路径一律拒，不把一个字符串变成「打开任意位置」。
    ///
    /// **安全边界：这里只打开目录，永远不执行文件。**
    /// 两条守卫保证了这一点 —— 只认 <c>X:\</c> 形态，且逐级上溯到第一个存在的目录。
    /// 传进来的哪怕是 <c>C:\Windows\System32\cmd.exe</c>，也会变成打开 System32 文件夹。
    /// 如果将来要让它「打开选中的文件」，必须另做校验（路径在快照树内 + 不是可执行文件），
    /// 否则这个函数就成了「任意路径交给 ShellExecute」的入口。
    /// </summary>
    private static (bool Ok, string Error) RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (false, "路径为空");

        var full = path.Trim().TrimEnd('\\');
        if (full.Length < 2 || full[1] != ':' || !char.IsLetter(full[0]))
            return (false, "不是本机绝对路径，打不开");

        // 卷根 C:\ 被 TrimEnd 之后成了 C:，这在 Windows 上是「盘符相对路径」，
        // explorer 会打开 C 盘的当前目录而不是根 —— 补回去。
        if (full.Length == 2) full += "\\";

        var probe = full;
        while (!Directory.Exists(probe))
        {
            if (probe.Length <= 3) return (false, $"这个盘现在不可访问：{full[..2]}");
            var cut = probe.LastIndexOf('\\');
            if (cut <= 2) { probe = full[..3]; break; }
            probe = probe[..cut];
        }

        if (!Directory.Exists(probe))
            return (false, $"这个盘现在不可访问：{full[..2]}");

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "explorer.exe", "\"" + probe + "\"")
            {
                UseShellExecute = true,
            });
            return (true, string.Empty);
        }
        catch (Exception ex)
        {
            ErrorLog.Note("reveal", $"{probe} {ex.Message}");
            return (false, "打开失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 读已生成的概述推给页面。没有就推 null，页面显示空态 + 生成按钮。
    ///
    /// 文件按「**当前快照 id _ 对比快照 id**」命名（<c>summaries\C\1234_1201.json</c>）。
    /// 以前按分钟级 stamp，同一分钟两份共用一个文件；后来按单个 id，又变成「同一份快照
    /// 换个对比基线重新生成就覆盖掉前一篇」。现在一对 (当前, 基线) 一个文件，互不覆盖。
    /// 老库里那批 <c>&lt;stamp&gt;.json</c> / <c>&lt;id&gt;.json</c> 不做兼容 —— 换名之后读不到，
    /// 当孤儿清掉即可（见 <see cref="Panz.Core.Store.SummaryStore.PruneOrphans"/>）。
    /// </summary>
    private static Task PushSummaryAsync(WebViewHost host, string volume, long id, long compareId)
    {
        var name = Panz.Core.Store.SummaryStore.NameOf(id, compareId);
        var json = Panz.Core.Store.SummaryStore.Load(volume, name);
        /* 只记「真读到了」。以前连「没有这份概述」也记，切一次卷一条，一天 600 多行
           （2026-11-17 清日志）。概述不显示时先看路径，见 SummaryStore.DirOf。 */
        if (json is not null)
        {
            ErrorLog.Note("summary", $"get {volume} #{name} hit=yes");
        }
        return host.ExecuteScriptAsync($"window.__dwSummary({id}, {compareId}, {json ?? "null"})");
    }

    /// <summary>正在生成的概述：key = "卷|快照id|对比id"。见 <see cref="RunSummaryAsync"/>。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> SummaryRuns
        = new(StringComparer.Ordinal);

    /// <summary>
    /// 生成一份快照概述：材料 → 模型 → 存盘 → 推页面。
    ///
    /// 同一 (卷, 快照 id) 只允许跑一份。页面那边已经用单例 busy + 幂等绑定挡了一层，
    /// 这里是最后一道 —— 2026-11-02 踩过：页面重复绑监听器，一次点击发来三条 generate，
    /// 三次都真调了模型，同一份 json 被覆盖三次（用户看到正文连着变了三次）。
    /// 光靠页面挡不住，宿主必须自己认「这份在跑」。
    ///
    /// 键用 (id, 对比 id) 不用 stamp：同一分钟两份是两份不同的快照，各自可以有各自的概述；
    /// 同一份快照换基线重写，是另一篇文章，也不算重复请求。
    /// </summary>
    private static async Task RunSummaryAsync(WebViewHost host, string? dbPath, string volume, long id, long compareId)
    {
        var key = volume.TrimEnd(':').ToUpperInvariant() + "|" + id + "|" + Math.Max(0, compareId);
        if (!SummaryRuns.TryAdd(key, 0))
        {
            ErrorLog.Note("summary", $"{volume} #{id}_{compareId} 已在生成中，丢弃重复请求");
            await host.ExecuteScriptAsync(
                $"window.__dwSumStream({SummaryEventJson(volume, id, compareId, "error", "这份快照已经在生成了，等它跑完")})");
            return;
        }

        try
        {
            await RunSummaryCoreAsync(host, dbPath, volume, id, compareId);
        }
        finally
        {
            SummaryRuns.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// <see cref="RunSummaryAsync"/> 的实现部分。
    ///
    /// 概述流走独立的 <c>window.__dwSumStream({src:"summary", vol, id, cmp, k, t})</c> ——
    /// 和 AI 取证流（<c>__dwAiStream</c>）分开：两条流各自只动自己的界面状态，
    /// 概述的 done / error 不会误关取证弹窗或误放取证的 busy，反之亦然。
    /// 推送仍是「单消费者 + UI 线程」（见 <see cref="RunAiReviewAsync"/> 的注释）。
    /// </summary>
    private static async Task RunSummaryCoreAsync(WebViewHost host, string? dbPath, string volume, long id, long compareId)
    {
        var db = dbPath ?? DefaultDb();
        // 事件归属键用发起时的 (卷, 快照 id, 对比 id)：页面切走 / 换基线后只认自己那条流。
        var evVol = volume.Trim().TrimEnd(':').ToUpperInvariant();
        var evCmp = Math.Max(0, compareId);

        // 失败也要落日志。以前只推页面，日志里一个字都没有 —— 用户报「找不到快照」时
        // 手里只有一句界面文案，查不出是哪一份快照、错在哪个卷。
        async Task FailAsync(string message)
        {
            ErrorLog.Note("summary", $"fail {volume} #{id}_{compareId}: {message}");
            await host.ExecuteScriptAsync(
                $"window.__dwSumStream({SummaryEventJson(evVol, id, evCmp, "error", message)})");
        }

        try
        {
            using var store = Store.Open(db);

            var root = volume.TrimEnd(':') + ":" + (char)92;
            var rows = store.ListDoneSnapshots(root);
            // 按 id 找，不按 stamp —— 同一分钟两份 stamp 相同，FirstOrDefault 会取到错的那一份。
            var match = rows.FirstOrDefault(r => r.Id == id);
            if (match.Id == 0)
            {
                // 把该卷现有的 stamp 一起报出来：最常见的原因是卷和 id 不同源
                // （页面拿的是另一个卷的快照）。有这份清单一眼就能看出来。
                var have = string.Join(", ", rows.Take(5).Select(r => DashboardExport.StampOf(r.StartedAt)));
                await FailAsync(rows.Count == 0
                    ? $"找不到这份快照（{volume} 盘还没有扫描数据）"
                    : $"找不到这份快照（{volume} #{id}）。{volume} 盘现有 {rows.Count} 份：{have}"
                      + (rows.Count > 5 ? " …" : ""));
                return;
            }

            var ai = Panz.Core.Llm.AiConfig.Load();
            if (!ai.IsReady)
            {
                await FailAsync("模型未配置：设置 → 模型配置（自定义填接口地址 / 模型 / API Key，或免费试用填授权码）");
                return;
            }

            var digest = Panz.Core.Store.SummaryDigest.Build(store, match.Id, compareId, out var usedBaseline);

            var queue = System.Threading.Channels.Channel.CreateUnbounded<string>(
                new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true });
            var pushed = 0;
            var pushErrors = 0;

            async Task PumpAsync()
            {
                while (await queue.Reader.WaitToReadAsync().ConfigureAwait(true))
                {
                    while (queue.Reader.TryRead(out var js))
                    {
                        try
                        {
                            await host.ExecuteScriptAsync($"window.__dwSumStream({js})").ConfigureAwait(true);
                            pushed++;
                        }
                        catch (Exception ex)
                        {
                            pushErrors++;
                            ErrorLog.Note("summary-stream", ex.Message);
                        }
                    }
                }
            }

            var pump = PumpAsync();
            var watch = System.Diagnostics.Stopwatch.StartNew();

            var result = await Panz.Core.Llm.SummaryWriter.RunAsync(digest, ai, CancellationToken.None,
                d => queue.Writer.TryWrite(SummaryEventJson(evVol, id, evCmp, d.Kind, d.Text)));

            queue.Writer.TryComplete();
            await pump;
            watch.Stop();

            ErrorLog.Note("summary",
                $"{volume} #{id}_{usedBaseline} {(result.Ok ? "ok" : "fail")} {result.Markdown.Length} 字 "
                + $"tokens={result.PromptTokens}+{result.CompletionTokens} {watch.ElapsedMilliseconds}ms "
                + $"events={pushed}/{pushErrors}");

            if (!result.Ok)
            {
                await FailAsync(result.Error);
                return;
            }

            // 区间取材料里那两个（与 diff.fromT/toT 同源）。用 StartedAt 拼会跟页面
            // 对基线的字符串比较对不上，概述天天挂在「基线不一致」的警告上。
            var interval = Panz.Core.Store.SummaryDigest.IntervalOf(digest);
            var payload = Panz.Core.Store.SummaryStore.Payload(
                result.Markdown, ai.IsTrial ? "免费试用" : ai.Custom.Model, DateTimeOffset.Now, interval.FromT, interval.ToT);
            Panz.Core.Store.SummaryStore.Save(volume,
                Panz.Core.Store.SummaryStore.NameOf(id, usedBaseline), payload);

            // 先刷新概述块，再收尾：顺序反了会看到「完成」但正文还是空的。
            await host.ExecuteScriptAsync($"window.__dwSummary({id}, {usedBaseline}, {payload})");
            await host.ExecuteScriptAsync(
                $"window.__dwSumStream({SummaryEventJson(evVol, id, evCmp, "done", "")})");
        }
        catch (Exception ex)
        {
            ErrorLog.Report("summary", ex);
            await FailAsync(ex.Message);
        }
    }

    private static Task PushAiResultAsync(WebViewHost host, string json)
        => host.ExecuteScriptAsync($"window.__dwAiResult({json})");

    /// <summary>复核过程事件转成页面认的形状：{k,t,d}（只走 AI 取证流 __dwAiStream）。</summary>
    private static string AiEventJson(Panz.Core.Llm.ReviewEvent e)
        => "{\"k\":" + JsonLiteral(e.Kind)
           + ",\"t\":" + JsonLiteral(e.Text)
           + ",\"d\":" + JsonLiteral(e.Detail) + "}";

    /// <summary>
    /// 概述流事件（走独立的 <c>window.__dwSumStream</c>）：带上发起时的
    /// <c>(vol, id, cmp)</c> 归属键，页面切走 / 换基线后只认自己那条流，且与 AI 取证流互不串。
    /// </summary>
    private static string SummaryEventJson(string volume, long id, long compareId, string kind, string text)
        => "{\"src\":\"summary\",\"vol\":" + JsonLiteral((volume ?? string.Empty).Trim().TrimEnd(':').ToUpperInvariant())
           + ",\"id\":" + id
           + ",\"cmp\":" + Math.Max(0, compareId)
           + ",\"k\":" + JsonLiteral(kind)
           + ",\"t\":" + JsonLiteral(text) + "}";

    private static string Str(System.Text.Json.JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    private static string Clip(string value, int max)
        => value.Length <= max ? value : value[..max] + "…";

    /// <summary>切历史快照：按 id 找到快照，只推 <c>{id, cmp, stamp, latest, diff}</c>（页面自己的缓存里没有才要）。</summary>
    /// <summary>
    /// 按**快照 id** 取一份历史快照推给页面。
    ///
    /// 以前按 stamp 找：`ListDoneSnapshots()` 全库遍历，命中第一条就返回。
    /// stamp 是分钟级标签，同一分钟扫过两次（同卷或跨卷）就有两份同名的，
    /// 于是永远只拿得到第一份 —— 下拉里点第二行，显示的是第一行的数据。
    ///
    /// <paramref name="compareId"/> 是「跟谁比」：0 = 同链上一份（跟以前一样），
    /// 大于 0 = 页面上「对比」选的那份更早的快照。同一份快照配不同基线算出来的 diff 完全不同，
    /// 所以页面按 (id, cmp) 成对缓存，回灌时要把 cmp 一起带回去 —— 少了它就没法判断
    /// 「这条回灌是给现在屏幕上这套数字的吗」。
    /// </summary>
    /// <summary>
    /// 切快照的 JSON 缓存（2026-11-09）。
    ///
    /// 一份实测 0.3 MB（C 盘 #72 = 294,233 字符；没归类的卷只有 3 KB），构建要 0.6–1.1 s ——
    /// ViewBuilder 读全表（8.9 万行）+ 基线再读一份全表 + 算 diff，全在宿主 UI 线程上，
    /// 期间窗口是卡住的（日志里的 stall host-ui 2–3 s）。
    /// 而用户来回切的就是相邻那两三份，第二遍完全没必要重算。
    ///
    /// 留 3 份（约 1 MB）。**重建归属后必须清** —— 同一份快照的 id 不变、内容变了。
    /// </summary>
    private static readonly List<(long Id, long Cmp, string Json)> SnapCache = new(4);
    private const int SnapCacheSize = 3;

    /// <summary>
    /// 最近看过的两份快照的「主体」（不含 diff）。换「对比」基线时用它只重算尾部
    /// （apps / cats / diff），主体原样复用 —— 实测 1.3 s → 0.2 s（2026-11-09）。
    /// **重建归属后必须清**（id 不变、内容变了）。
    ///
    /// 为什么是两份：用户最常见的动作是「切到上一份看看，再切回来」，这一圈两份都在，
    /// 不重建；再往前一格按需重建（实测 C 盘 550–700 ms）。
    ///
    /// 一份实测 **34 MB**（C 盘 89,008 节点）：树占 96%，latest 字符串只有 0.15 MB。
    /// 两份 68 MB。2026-11-19 从 3 降到 2 —— 三份是 102 MB，多买到的只是「回退两格」
    /// 那一次不重建，代价是常驻里实打实的 34 MB。
    /// </summary>
    private static readonly List<Panz.Core.Store.SnapshotPart> SnapPartCache = new(2);
    private const int SnapPartCacheSize = 2;

    private static Panz.Core.Store.SnapshotPart? CachedPart(long id)
    {
        foreach (var p in SnapPartCache)
            if (p.SnapshotId == id) return p;
        return null;
    }

    /* 每卷数据世代：重建归属这类「快照 id 不变、内容变了」的操作前后各 +1。
       快照 / dirs 请求开始时记下当时的世代，结果回来时若已变就整份作废 ——
       既不推给页面也不写 SnapCache / ViewCache（否则重建前算的旧归属会在清完缓存后写回去）。
       按卷分开：重建 C 盘时不能把别的盘正在取的快照/目录行一起丢掉。 */
    private static readonly int[] VolGenerations = new int[26];

    private static string VolGenKey(string? vol)
    {
        var v = (vol ?? string.Empty).Trim().TrimEnd(':', '\\').ToUpperInvariant();
        return v.Length == 1 && v[0] >= 'A' && v[0] <= 'Z' ? v : string.Empty;
    }

    private static int ReadVolGeneration(string? vol)
    {
        var k = VolGenKey(vol);
        return k.Length == 0 ? 0 : Volatile.Read(ref VolGenerations[k[0] - 'A']);
    }

    private static void BumpVolGeneration(string? vol)
    {
        var k = VolGenKey(vol);
        if (k.Length > 0) Interlocked.Increment(ref VolGenerations[k[0] - 'A']);
    }

    private static void RememberPart(Panz.Core.Store.SnapshotPart part)
    {
        SnapPartCache.RemoveAll(x => x.SnapshotId == part.SnapshotId);
        SnapPartCache.Add(part);
        while (SnapPartCache.Count > SnapPartCacheSize)
            SnapPartCache.RemoveAt(0);
    }

    /// <summary>
    /// 内存打点：**GC 活对象**与**进程占的页**分开记（2026-11-20）。
    ///
    /// 两个数差得远说明「已经回收、但没还给系统」（堆段保留 + LOH 碎片），
    /// 这时候该做的是收堆（<see cref="ScheduleHeapTrim"/>），不是去找泄漏；
    /// 两个数一起涨才说明真有东西被引用着。
    /// 没有这一行，切几次快照看到 500 MB 只能靠猜是哪一类。
    /// </summary>
    private static void MemMark(string tag)
    {
        try
        {
            // 只读，不触发回收 —— 这个函数会出现在切快照的路径上，强制 GC 实测卡 1.9 s。
            var live = GC.GetTotalMemory(forceFullCollection: false) >> 20;

            using var p = System.Diagnostics.Process.GetCurrentProcess();
            p.Refresh();
            ErrorLog.Note("mem",
                $"{tag} live={live} MB priv={p.PrivateMemorySize64 >> 20} MB "
                + $"ws={p.WorkingSet64 >> 20} MB parts={SnapPartCache.Count}");
        }
        catch
        {
            // 打点失败不影响任何流程
        }
    }

    /// <summary>
    /// 空闲收堆（2026-11-20）。
    ///
    /// 实测（C 盘 8.9 万节点、连续切 8 份快照）：强制回收之后 GC 里真正活着的只有
    /// **71 MB**（两份 <c>SnapshotPart</c> 的树），而进程私有字节停在 **320–560 MB**。
    /// 差出来那 250 MB 以上全是「已经回收、但没还给系统」的空页 —— NativeAOT 的 GC
    /// 回收后不缩段，切得越多堆顶越高，停下来之后一个字节都不回落。
    ///
    /// 所以最后一次切换之后静置 2.5 s 再收一次：
    ///   1. <see cref="GC.Collect(int, GCCollectionMode, bool, bool)"/> 非阻塞后台回收
    ///      （**不能 blocking**：在 320 MB 的堆上做完整回收实测卡住 UI 1.9 s）；
    ///   2. 把空页换出工作集。
    ///
    /// 连续点快照时这个任务会被反复重置（Interlocked 守卫），只有停下来的那一轮才真正跑。
    /// </summary>
    private static int _trimScheduled;

    private static void ScheduleHeapTrim()
    {
        if (Interlocked.Exchange(ref _trimScheduled, 1) == 1)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500);   // 用户还在连点：等这一轮点完

                GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: false);
                await Task.Delay(400);    // 后台 GC 跑完再换页，否则换出去的还是垃圾

                using var p = System.Diagnostics.Process.GetCurrentProcess();
                Platform.Win32Native.SetProcessWorkingSetSize(p.Handle, -1, -1);

                MemMark("after-trim");
            }
            catch
            {
                // 收堆失败只是内存不降，不影响任何功能
            }
            finally
            {
                Interlocked.Exchange(ref _trimScheduled, 0);
            }
        });
    }

    /// <param name="haveId">
    /// 页面**当前已经显示**的快照 id（0 = 还没加载 / 不知道）。
    ///
    /// 等于 <paramref name="id"/> 时只重推依赖基线的那一段（apps / cats / diff），
    /// 不再序列化也不再传输那 0.3 MB 主体 —— 用户改「对比」下拉时走的就是这条路。
    /// 不能拿宿主自己的记忆代替：页面刷新过、切过卷、或者上次推失败，两边就会不一致。
    /// </param>
    private static async Task SendSnapshotAsync(WebViewHost host, string? dbPath, long id, long compareId,
        long haveId = 0, long echoGen = 0, string? vol = null)
    {
        var genVol = VolGenKey(vol);
        var gen = ReadVolGeneration(genVol);
        bool Stale() => genVol.Length > 0 && ReadVolGeneration(genVol) != gen;
        var echo = echoGen > 0 ? echoGen.ToString() : "0";
        var volJson = genVol.Length > 0 ? JsonLiteral(genVol) : "null";
        try
        {
            if (id <= 0)
            {
                await host.ExecuteScriptAsync($"window.__dwSnap(0, 0, null, {echo}, {volJson})");
                return;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();

            // 页面上就是这一份 → 只换尾部。这条要比下面的整份缓存优先：
            // 整份缓存命中也要传 0.3 MB、让页面重新 parse 一遍（实测 ~300 ms），而这里几毫秒。
            if (haveId == id && CachedPart(id) is { } held)
            {
                if (Stale()) return;
                using var diffStore = Store.Open(dbPath ?? DefaultDb());
                var tail = DashboardExport.BuildTail(diffStore, held, compareId);
                if (Stale()) return;
                var patch = "{\"cmp\":" + tail.BaselineId + "," + tail.Json + "}";
                await host.ExecuteScriptAsync(
                    $"window.__dwSnapDiff({id}, {compareId}, {patch}, {echo}, {volJson})");
                if (Stale()) return;   // 重建已开始：不把旧结果写回 SnapCache

                // 顺手把整份拼好放进缓存：用户切到别的快照再切回来时（那时页面上的 have 变了，
                // 走不到这条短路），能省掉一次 800 ms 的重建 —— 只多一次 0.3 MB 的字符串拼接。
                var full = held.Head + ",\"cmp\":" + tail.BaselineId + held.Latest + "," + tail.Json + "}";
                SnapCache.RemoveAll(x => x.Id == id && x.Cmp == compareId);
                SnapCache.Add((id, compareId, full));
                while (SnapCache.Count > SnapCacheSize)
                    SnapCache.RemoveAt(0);

                ErrorLog.Note("snap-timing",
                    $"#{id}/{compareId} diff-only total={sw.ElapsedMilliseconds} ms chars={patch.Length}");
                // 换基线也要收堆（2026-11-20）：这条分支只重算 diff，但 BuildTail 一样要
                // 读一遍基线 alloc map + 建四个 8.8 万项的字典（实测 100 MB 上下），
                // 不挂着收堆就会一直停在那个峰值上 —— 以前只有重建快照那条路才收。
                MemMark($"#{id} after-diff");
                ScheduleHeapTrim();
                return;
            }

            // 同一份快照 + 同一基线，切回来直接推。这一步在打开库之前 —— 命中时连库都不用开。
            foreach (var hit in SnapCache)
            {
                if (hit.Id != id || hit.Cmp != compareId)
                    continue;
                if (Stale()) return;
                await host.ExecuteScriptAsync($"window.__dwSnap({id}, {compareId}, {hit.Json}, {echo}, {volJson})");
                ErrorLog.Note("snap-timing",
                    $"#{id}/{compareId} cache-hit push={sw.ElapsedMilliseconds} ms chars={hit.Json.Length}");
                return;
            }

            // 内存里那棵树在手就先用它（只重算 diff，跳过 500 ms 的 ViewBuilder）。
            // 必须在主线程上取 —— SnapPartCache 是 UI 线程独占的 List，别在线程池里碰。
            var warm = CachedPart(id);

            // 剩下的全丢线程池：开库、查存在、查磁盘缓存、建树、算 diff，一路都是几百毫秒，
            // 压在主线程上就是「切个快照卡 1–3 秒」。
            var (exists, json, built, fromCache, stale) = await Task.Run(() =>
            {
                // 重建归属开始 / 完成都会 +1 世代；进来先看一眼，已经变了就别算、别写缓存。
                if (Stale())
                    return (false, (string?)null, (Panz.Core.Store.SnapshotPart?)null, false, true);

                using var store = Store.Open(dbPath ?? DefaultDb());

                // 先确认这份存在且已 done：运行中的快照没有完整数据，切过去会是一片空。
                if (!store.ListDoneSnapshots().Any(s => s.Id == id))
                    return (false, (string?)null, (Panz.Core.Store.SnapshotPart?)null, false, false);

                var key = Panz.Core.Store.ViewCache.Key(
                    store, Panz.Core.Store.ViewCache.Kind.Snap, id, compareId);
                if (Panz.Core.Store.ViewCache.TryRead(key) is { } cached)
                {
                    if (Stale())
                        return (false, (string?)null, (Panz.Core.Store.SnapshotPart?)null, false, true);
                    Panz.Core.Store.ViewCache.Hits++;
                    return (true, cached, (Panz.Core.Store.SnapshotPart?)null, true, false);
                }

                Panz.Core.Store.ViewCache.Misses++;
                var part = warm ?? DashboardExport.BuildPart(store, id);
                var text = DashboardExport.BuildSnapshot(store, part, compareId);
                if (Stale())
                    return (false, (string?)null, (Panz.Core.Store.SnapshotPart?)null, false, true);
                Panz.Core.Store.ViewCache.Write(key, text);
                return (true, text, warm is null ? part : null, false, false);
            });

            if (stale || Stale()) return;   // 重建前 / 重建中算的旧数据：不推、不缓存

            if (!exists || json is null)
            {
                await host.ExecuteScriptAsync($"window.__dwSnap({id}, {compareId}, null, {echo}, {volJson})");
                return;
            }

            if (built is not null)
                RememberPart(built);

            await host.ExecuteScriptAsync($"window.__dwSnap({id}, {compareId}, {json}, {echo}, {volJson})");
            if (Stale()) return;   // 推的过程中重建开始（缓存刚被清）：别再写回 SnapCache
            ErrorLog.Note("snap-timing",
                $"#{id}/{compareId} {(fromCache ? "disk-cache" : warm is null ? "build" : "warm-tree")} "
                + $"push={sw.ElapsedMilliseconds} ms chars={json.Length}");
            MemMark($"#{id} after-snap");
            ScheduleHeapTrim();

            SnapCache.RemoveAll(x => x.Id == id && x.Cmp == compareId);
            SnapCache.Add((id, compareId, json));
            while (SnapCache.Count > SnapCacheSize)
                SnapCache.RemoveAt(0);

        }
        catch (Exception ex)
        {
            ErrorLog.Report("send-snapshot", ex);
        }
    }

    /// <summary>
    /// 「按主体 / 按类别」要的全量目录行。目录树改成按需之后，只有这两个视图还要整份 ——
    /// 它们得按归属一次性分组求和，没法一层层问。进视图时调一次，页面自己缓存。
    ///
    /// 14 MB 的那一份也上磁盘缓存（2026-11-15）：以前每次进这两个视图都要重跑 ViewBuilder
    /// 再序列化一遍（实测 546 ms），而它跟首屏一样只依赖「快照 + 规则表」。
    /// </summary>
    private static async Task SendDirsAsync(WebViewHost host, string? dbPath, long id, string? vol = null)
    {
        if (id <= 0)
        {
            return;
        }

        var genVol = VolGenKey(vol);
        var gen = ReadVolGeneration(genVol);
        bool Stale() => genVol.Length > 0 && ReadVolGeneration(genVol) != gen;

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // 内存里那棵树在主线程上取（SnapPartCache 不是线程安全的）
            var part = CachedPart(id);
            long memRead = 0, memBuilt = 0;   // 只在 Task 内部写、await 之后读
            var (dirs, built, fromCache, stale) = await Task.Run(() =>
            {
                if (Stale())
                    return ((string?)null, (Panz.Core.Store.SnapshotPart?)null, false, true);

                using var store = Store.Open(dbPath ?? DefaultDb());
                var key = Panz.Core.Store.ViewCache.Key(
                    store, Panz.Core.Store.ViewCache.Kind.Dirs, id, compareId: 0);

                // 磁盘缓存优先于「内存里那棵树」：14 MB 的序列化（546 ms）比读文件（几十毫秒）贵得多。
                // 缓存里存的是**整条消息**（含 __k / id / payload 外层），读出来直接发 ——
                // 以前存的是 "dirs":[…] 片段，发之前要用 + 重新包一次，那一下就复制 15 MB（2026-11-20）。
                if (Panz.Core.Store.ViewCache.TryRead(key) is { } cached)
                {
                    if (Stale())
                        return ((string?)null, (Panz.Core.Store.SnapshotPart?)null, false, true);
                    Panz.Core.Store.ViewCache.Hits++;
                    memRead = ErrorLog.MemMb();
                    memBuilt = memRead;   // 没有序列化这一步，报同一个数，别留 0 让人以为没量到
                    return (cached, (Panz.Core.Store.SnapshotPart?)null, true, false);
                }

                var view = part ?? DashboardExport.BuildPart(store, id);
                memRead = ErrorLog.MemMb();
                var text = DashboardExport.BuildDirsMessage(view.View, id);
                memBuilt = ErrorLog.MemMb();
                if (Stale())
                    return ((string?)null, (Panz.Core.Store.SnapshotPart?)null, false, true);
                Panz.Core.Store.ViewCache.Write(key, text);
                return (text, part is null ? view : null, false, false);
            });

            if (stale || Stale() || dirs is null) return;   // 重建前 / 重建中算的旧目录行：不推、不缓存

            if (built is not null)
                RememberPart(built);

            // 走 WebView2 原生消息通道：15 MB 一次传完，实测 718 ms → 396 ms
            //（ExecuteScript 要把数据拼成 JS 源码再让引擎解析，多出来的就是那 322 ms）。
            // 仍然包一层 try/catch 退回脚本注入 —— 万一某版运行时对消息大小有限制，
            // 退回去只是慢一点，不会白屏。退回时把整条消息交给页面自己拆（__dwDirsMsg），
            // 理由同上：别在主线程上再复制一遍 15 MB。
            try
            {
                host.PostJson(dirs);
            }
            catch (Exception ex)
            {
                ErrorLog.Note("dirs-post", $"PostJson 失败（{ex.GetType().Name}: {ex.Message}），退回 ExecuteScript");
                await host.ExecuteScriptAsync($"window.__dwDirsMsg({dirs})");
            }
            ErrorLog.Note("snap-dirs",
                $"#{id} chars={dirs.Length} ms={sw.ElapsedMilliseconds} {(fromCache ? "disk-cache" : "build")} "
                + $"mem={memRead}→{memBuilt}→{ErrorLog.MemMb()} MB");
            MemMark($"#{id} after-dirs");
            ScheduleHeapTrim();
        }
        catch (Exception ex)
        {
            ErrorLog.Report("send-dirs", ex);
        }
    }

    /// <summary>
    /// 导航之后把档位下发给页面。必须在注入数据之前跑：__dwBoot 之前页面是空的，
    /// 这时候换肤用户看不见，等数据到了才是新主题 —— 不会闪。
    ///
    /// 档位（dark / light / auto）住 <see cref="SettingsStore"/>：页面每次导航都是新文档，
    /// localStorage 不保留，不发这一下页面就回默认色。
    /// </summary>
    /// <summary>
    /// 页面被**宿主强制重新加载**（`WebViewHost.ReloadPage()` → `_webView.Reload()`）之后，
    /// 把它回到「可用」状态。
    ///
    /// 注意：这条路**不是**用户的 Ctrl+R / F5 —— `WebViewHost` 把
    /// `AreBrowserAcceleratorKeysEnabled` 关着，也没有加速键处理，用户按键不会重载
    /// （2026-12-26 审计第 6 条）。实际只有宿主自己调 `ReloadPage()`（冒烟 / 排查脚本）才走到这里。
    ///
    /// 刷新后 <c>_pendingBoot</c> 已经是 null（那份 JSON 在启动时就用掉了），所以上面那条
    /// 首帧分支什么都不推 —— 页面就停在空壳上。这里把机器级的那几样补回去：主题、窗口状态
    /// （最大化图标）、卷清单。详情数据不用推 —— 刷新后页面落在总览，点盘会自己发 boot。
    ///
    /// 三样都是幂等的：扫描后的 ReloadDashboardAsync 已经推过一遍也不冲突。
    /// </summary>
    private static async Task RestoreAfterUserReloadAsync(WebViewHost host, string? dbPath)
    {
        var tAll = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var tTheme = System.Diagnostics.Stopwatch.StartNew();
            await ApplyThemeAsync(host);
            T($"  ├ reload 恢复：主题 {tTheme.ElapsedMilliseconds} ms");

            var tWin = System.Diagnostics.Stopwatch.StartNew();
            await ApplyWindowStateAsync(host);
            T($"  ├ reload 恢复：窗口状态 {tWin.ElapsedMilliseconds} ms");

            var tVol = System.Diagnostics.Stopwatch.StartNew();
            await InjectVolumesAsync(host, dbPath);
            T($"  ├ reload 恢复：卷清单 {tVol.ElapsedMilliseconds} ms");

            // 折叠状态：页面重新加载后 __dwSectionsInit 是导航时的旧注入值，
            // 不补一次的话刷新回会把上次展开 / 折叠的区块按旧值摆回去（切盘同源问题的刷新版）。
            await ApplySectionsAsync(host);

            var tPend = System.Diagnostics.Stopwatch.StartNew();
            await InjectPendingCountAsync(host, dbPath);
            T($"  ├ reload 恢复：待复核角标 {tPend.ElapsedMilliseconds} ms");

            // 刷新回来的页面是新文档，手上一条数据都没有（旧写法是「点盘时再要」，
            // 于是刷新后停在 C 盘的空白页上，得点一下才回来）。手上那份原样推回去就行 ——
            // 它跟刚显示过的是同一份（扫描 / 重建之后 `_lastBoot` 会被换掉）。
            if (_lastBoot is { } boot)
            {
                var tData = System.Diagnostics.Stopwatch.StartNew();
                await host.ExecuteScriptAsync($"window.__dwBoot({boot.Json})");
                T($"  └ reload 恢复：首屏数据 {tData.ElapsedMilliseconds} ms（#{boot.Id}，用内存里那份）");
                _ = ArmPaintProbeAsync(host);
                return;
            }

            T($"  └ reload 恢复：合计 {tAll.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            ErrorLog.Report("user-reload", ex);
        }
    }

    private static async Task ApplyThemeAsync(WebViewHost host)
    {
        try
        {
            await host.ExecuteScriptAsync(
                $"window.__dwTheme && window.__dwTheme.setMode('{SettingsStore.ThemeMode}')");
            var dark = (await host.ExecuteScriptAsync(
                "document.documentElement.getAttribute('data-theme')"))?.Trim('"') != "light";
            AppWindow.SetDarkTitleBar(dark);
        }
        catch (Exception ex)
        {
            ErrorLog.Report("theme-apply", ex);
        }
    }

    /// <summary>
    /// 把「记住窗口状态」的开关状态下发给页面。跟主题同理：页面每次导航都是新文档，
    /// 不主动说一声，设置面板里的开关每次打开都是「关」。
    /// </summary>
    private static async Task ApplyWindowStateAsync(WebViewHost host)
    {
        try
        {
            await host.ExecuteScriptAsync(
                $"window.__dwWinSave && window.__dwWinSave({(SettingsStore.WindowEnabled ? "true" : "false")})");

            // 最大化状态也得补发一次。
            //
            // `MaximizedChanged` 是 Show 那一刻（WM_SIZE）触发的，那时页面还没加载，
            // 那次 ExecuteScript 抛异常被 catch 了 —— 结果标题栏的 □ 图标一直显示成「最大化」，
            // 可窗口其实已经是最大化，用户点一下反而变小。启动恢复最大化时必踩。
            await host.ExecuteScriptAsync(
                $"window.__dwWinState && window.__dwWinState({(AppWindow.IsMaximized() ? "true" : "false")})");
        }
        catch (Exception ex)
        {
            ErrorLog.Report("winstate-apply", ex);
        }
    }

    /// <summary>
    /// 扫描完成后刷新界面：**原地注入新数据**，不再重新导航整页。
    ///
    /// 以前重导航的理由是「页面里几处事件绑定是一次性的，二次进 <c>__dwMain</c> 会重复挂监听」。
    /// 2026-11-02 那些绑定全部改成幂等（<c>__dwBindOnce</c>）之后，这条前提不成立了。
    /// 重导航的代价是实打实的：闪一下、按卷缓存全清、切回别的卷又得重新要一遍 1.5 MB，
    /// 而且页面实例是新的，<c>__dwVol</c> 回到默认的 C —— 注入的却是刚扫的那个卷。
    ///
    /// <paramref name="holdScreen"/> = 先只把数据放进页面缓存，不渲染。扫描走这条路：
    /// 「要不要跳到新快照」得由用户在「扫描完成」框里决定，替他跳过去是替他做决定。
    /// </summary>
    private static async Task ReloadDashboardAsync(WebViewHost host, string? dbPath, bool holdScreen = false)
    {
        try
        {
            if (holdScreen)
                await host.ExecuteScriptAsync("window.__dwScanHold = 1");

            // 不传 vol：取「全库最新」，扫描刚写进去的就是它。页面的 __dwBoot 会让卷号跟着数据走。
            // 用户在别的卷上看东西时，__dwBoot 只更新缓存、不抢屏幕（见 dashboard.html）。
            await InjectDashboardAsync(host, dbPath, null, withVolumes: false);
            await InjectPendingCountAsync(host, dbPath);
        }
        catch (Exception ex)
        {
            ErrorLog.Report("scan-refresh", ex);
        }
    }

    private static string JsonLiteral(string s) => "\"" + JsonEscape(s) + "\"";

    /// <summary>
    /// JS → C# 消息处理。两种 action：
    ///   · <c>{"action":"upsert", path, form, app, cat}</c> —— 确认候选写回 appmap，回复 <c>__panzUpsertResult</c>
    ///   · <c>{"action":"scan", root}</c> —— 触发一次扫描 + build，进度经 <c>__dwScanState</c> 推给前端
    /// </summary>
    private static async Task HandleWebMessageAsync(WebViewHost host, string json, string? dbPath)
    {
        try
        {
            var msg = JsonNode.Parse(json) as JsonObject;
            var action = msg?["action"]?.GetValue<string>();

            // 打点专用，别往日志里刷一整行
            if (action == "painted")
            {
                if (msg?["stage"]?.GetValue<string>() == "data")
                {
                    T("详情数据绘制完成");
                    return;
                }

                var parsed = msg?["parsed"]?.GetValue<int>() ?? 0;
                T($"首帧绘制完成 ← 启动耗时算到这里；HTML 解析 + 脚本执行 {parsed} ms");

                // 首帧已经画出来了，这时候再塞数据不会挡住第一次绘制。
                // 早于这里推（导航完成就推）首帧会推迟 100 ms 左右；晚于这里推就是纯懒加载，
                // 用户点盘的时候还得等 —— 所以卡在这个点上。
                //
                // **这是唯一的首屏加载入口**（2026-11-15 去掉启动预热）：命中磁盘缓存时
                // 从「首帧画完」到「详情画完」只有几十毫秒，预热没有意义。
                if (_firstPaintPending)
                {
                    _firstPaintPending = false;
                    T("首帧已过，开始注入首屏数据");
                    _ = InjectFirstScreenAsync(host, dbPath);
                }
                else
                {
                    // 首帧又来了一次 —— 说明页面是被重新加载的（宿主 `ReloadPage()`：
                    // 冒烟 / 排查脚本；用户按 Ctrl+R / F5 不会走到这里，加速键关着）。
                    // WebView2 刷新会把页面打回干净的空壳：
                    // 主题回到默认深色、窗口按钮图标回到「最大化」、卷清单没了，
                    // 结果就是「正在读取磁盘…」的假空态，切一次盘才恢复。
                    //
                    // 这里的重推全是幂等的，就算某条流程（比如扫描后的 ReloadDashboardAsync）
                    // 已经推过，多推一次也只是 0.5 ms。
                    T("页面被重新加载，重推主题 / 窗口状态 / 卷清单");
                    _ = RestoreAfterUserReloadAsync(host, dbPath);
                }

                return;
            }

            Console.WriteLine($"[msg] {action} <- {json}");
            if (action == "boot")
            {
                // 点某个盘要它自己的数据。必须带上卷 —— 不能拿「全库最新那份」凑数，
                // 那不是这个盘的数据。该卷没扫过就返回 null，页面走空态。
                var vol = msg?["vol"]?.GetValue<string>();
                // 页面为每次 boot 分配的单调请求号；原样带回 __dwBoot，页面据此丢弃过期/错盘响应。
                // 老页面 / 宿主内部调用不带 req → 0，按无请求号的宿主推送处理。
                var bootReq = 0L;
                if (msg?["req"] is JsonValue rv && rv.TryGetValue<long>(out var reqVal) && reqVal > 0)
                    bootReq = reqVal;
                /* 这里原来打的 T() 是「距上一条打点过了多久」，用户点一下隔了 2 秒，
                   就被记成「本步 2000 ms」—— 明明这次只花了 14 ms（2026-11-17 清日志时发现的）。
                   改成量这一段自己花了多久，只记真慢的。 */
                var tBoot = Clock.ElapsedMilliseconds;
                // 页面要的是这个卷的数据，不是容量 —— 卡片数字由页面自己的两个时机（切总览 / 点卡片）负责
                await InjectDashboardAsync(host, dbPath, vol, withVolumes: false, req: bootReq);
                var dtBoot = Clock.ElapsedMilliseconds - tBoot;
                if (dtBoot >= 200)
                {
                    ErrorLog.Note("timing", $"页面要数据（{vol ?? "当前卷"}）{dtBoot} ms");
                }
            }
            else if (action == "volumes")
            {
                // 页面要一次卷清单：只有两个时机 —— 打开 / 切回总览页、点了某块盘的卡片。
                // 容量 / 可用是实时问 Windows 读的，这两条路上都该是当前值。
                // 只重推卷清单，不动数据、不动视图（几个盘合计 0.5 ms）。
                var tVol = Clock.ElapsedMilliseconds;
                await InjectVolumesAsync(host, dbPath);
                var dtVol = Clock.ElapsedMilliseconds - tVol;
                if (dtVol >= 200)
                {
                    ErrorLog.Note("timing", $"页面要卷清单 {dtVol} ms");
                }
            }
            else if (action == "diag")
            {
                // 页面自己的慢操作上报。切卷超过 300 ms 会把现场发过来 —— 用户那边
                // 没有 DevTools，这条是唯一能看的东西。
                ErrorLog.Note("diag", json);
                Console.WriteLine($"[diag] {json}");
            }
            else if (action == "upsert")
            {
                await UpsertAsync(host, msg!, dbPath);
            }
            else if (action == "rules")
            {
                // 规则页：list 只读，apply 是「把页面上攒的一批改动一次提交」。
                // 页面上增删改都只在内存里打标记，点保存才发 apply —— 半个批次的改动
                // 落库比一条都没落更糟，所以宿主这边也整批一个事务。
                var op = msg?["op"]?.GetValue<string>() ?? "list";
                var vol = msg?["volume"]?.GetValue<string>();
                string payload;
                if (op == "list")
                {
                    T($"  规则页 list {vol}：收到请求");
                    var tList = System.Diagnostics.Stopwatch.StartNew();
                    payload = RulesAdmin.BuildJson(dbPath, vol);
                    tList.Stop();
                    T($"  └ 规则页 list {vol}：BuildJson {tList.ElapsedMilliseconds} ms / {payload.Length} 字符");
                }
                else if (op == "fp")
                {
                    // 「指纹命中」一栏：现算，不落库（见 RulesAdmin.BuildFingerprintJson 注释）。
                    var tFp = System.Diagnostics.Stopwatch.StartNew();
                    payload = RulesAdmin.BuildFingerprintLibJson(dbPath, vol);
                    tFp.Stop();
                    T($"  └ 规则页 指纹库 {vol}：{tFp.ElapsedMilliseconds} ms / {payload.Length} 字符");
                }
                else if (op == "apply")
                {
                    var rebuild = msg?["rebuild"]?.GetValue<string>() ?? "none";
                    var (ok, text) = RulesAdmin.ApplyBatch(dbPath, msg!);
                    ErrorLog.Note("rules", $"apply vol={vol} rebuild={rebuild} ok={ok} {text}");

                    if (ok)
                    {
                        // 改完规则按用户选的档重建归属 —— 不重扫、不新建快照。
                        // none 档就什么都不做，等下次扫描自然生效。
                        // 被扫描挡住时不重推详情（归属没变），但规则已经落库，回执里要说清。
                        var (receipt, blocked) = await RebuildAttributionAsync(dbPath, vol, rebuild, RebuildProgressTo(host));
                        if (receipt is not null)
                        {
                            text += "；" + receipt;
                            if (!blocked)
                            {
                                // 页面侧也有一份按 (卷|快照|基线) 存的历史快照缓存：先清、递增世代，
                                // 再推新首屏；否则 __dwBoot 的 keptSnap 会拿旧缓存，历史快照停在旧归属。
                                await NotifyPageDataChangedAsync(host, vol);
                                await InjectDashboardAsync(host, dbPath, vol, withVolumes: false);
                            }
                        }

                        // 确认/丢弃会改 pending 数量，标题栏角标和盘符红点跟着变
                        await InjectPendingCountAsync(host, dbPath);
                    }

                    payload = ok
                        ? RulesAdmin.BuildJson(dbPath, vol, msg: text)
                        : RulesAdmin.BuildJson(dbPath, vol, error: text);
                }
                else if (op == "rebuild")
                {
                    // 只重建归属，不写规则 —— 规则页右上角那颗「重建 X 盘」。
                    // 跟保存后的重建走同一个函数，差别只是这里一定有回执（用户点了就期待有结果）。
                    var mode = msg?["rebuild"]?.GetValue<string>() ?? "latest";
                    var autoArchive = msg?["autoArchive"]?.GetValue<bool>() ?? false;
                    var (receipt, blocked) = await RebuildAttributionAsync(dbPath, vol, mode, RebuildProgressTo(host));
                    ErrorLog.Note("rules", $"rebuild vol={vol} mode={mode} blocked={blocked} autoArchive={autoArchive} {receipt}");

                    // 勾了「重建后自动归档」：归属已经按当前规则重算完，再让自动归档把
                    // 够格的候选落成规则。重建不新增快照，所以这里跟扫描后的那一遍同源
                    // （同一条最新快照 + 同一套规则），只是不走扫描状态机（quiet）。
                    var autoText = string.Empty;
                    if (autoArchive && !blocked)
                    {
                        // 自动归档没有进度回调，先给一次心跳 —— 页面的看门狗 110 s 没进度
                        // 就判「宿主没有响应」，大卷首跑归档可能接近这个量级。
                        try
                        {
                            await host.ExecuteScriptAsync(
                                "window.__dwRebuildProgress&&window.__dwRebuildProgress(0,0)");
                        }
                        catch (Exception ex) { ErrorLog.Note("rebuild-ping", ex.Message); }

                        // scanRoot 只用来定位「哪块盘的最新快照」，页面传上来的是盘符字母。
                        var autoRoot = (vol ?? "C").TrimEnd(':', '\\') + ":\\";
                        var auto = await RunAutoClassifyAsync(host, dbPath, autoRoot, quiet: true);
                        if (auto is not null)
                        {
                            autoText = $"；自动判定 {auto.Written} 条"
                                       + (auto.Inferred > 0 ? $"（其中 {auto.Inferred} 条类别是推断的）" : string.Empty)
                                       + $"，待复核剩 {auto.PendingAfter} 条";
                        }
                        else
                        {
                            autoText = "；自动判定没跑起来（没有快照或出错，详见日志）";
                        }
                    }

                    if (receipt is not null && !blocked)
                    {
                        await NotifyPageDataChangedAsync(host, vol);
                        await InjectDashboardAsync(host, dbPath, vol, withVolumes: false);   // 归属变了，页面那份详情已过期
                    }

                    await InjectPendingCountAsync(host, dbPath);
                    // 被挡时用 error：这一步什么都没做，走绿色的「已成功」提示会误导。
                    payload = blocked
                        ? RulesAdmin.BuildJson(dbPath, vol, error: receipt)
                        : RulesAdmin.BuildJson(dbPath, vol,
                            msg: (receipt ?? "这个卷还没有快照，没什么可重建的") + autoText);
                }
                else
                {
                    payload = RulesAdmin.BuildJson(dbPath, vol, error: $"不认识的操作：{op}");
                }

                // 量「推给页面」这一步：页面侧 waitMs 把宿主处理 + 消息往返算在一起，
                // 这里单独把 ExecuteScript 本身花的时间分出来。
                var tPush = System.Diagnostics.Stopwatch.StartNew();
                await host.ExecuteScriptAsync(op == "fp"
                    ? $"window.__dwRulesFp({payload})"
                    : $"window.__dwRules({payload})");
                tPush.Stop();
                if (tPush.ElapsedMilliseconds > 100)
                    T($"  └ 规则页 list {vol}：推给页面 {tPush.ElapsedMilliseconds} ms");
            }
            else if (action == "scan")
            {
                var root = msg?["root"]?.GetValue<string>();
                // 页面上已经问过「管理员 / 普通」了。没带这个字段的调用（脚本、冒烟）
                // 按提权走，跟改造前一致。
                var elevate = msg?["elevate"]?.GetValue<bool>() ?? true;
                // 「扫描后整理归属」勾没勾。没带这个字段的调用按勾选走 —— 老页面 / 脚本
                // 拿到的是改造前的行为（扫完就推导）。
                var deriveRaw = msg?["derive"]?.GetValue<bool>();
                var derive = deriveRaw ?? true;
                // 只在字段真带了的时候记进 settings.json：脚本 / 冒烟调 scan 不带它，
                // 按 true 走，若也写回去就会把用户手动取消的勾选又改回勾选。
                if (deriveRaw is bool dv)
                    SettingsStore.SetScanDerive(dv);
                await RunScanAsync(host, dbPath, root, elevate, derive);
            }
            else if (action == "snapshot")
            {
                // 顶部下拉切历史快照：页面只带了 id，宿主按 id 找库里那一份。
                // cmp = 对比基线（0 = 同链上一份，>0 = 页面上选的那份更早的快照）。
                await SendSnapshotAsync(host, dbPath,
                    msg?["id"]?.GetValue<long>() ?? 0,
                    msg?["cmp"]?.GetValue<long>() ?? 0,
                    msg?["have"]?.GetValue<long>() ?? 0,
                    msg?["gen"]?.GetValue<long>() ?? 0,
                    msg?["vol"]?.GetValue<string>());
            }
            else if (action == "warm")
            {
                // 页面报告「刚显示了哪份快照」。**这是判断「要不要补首屏缓存」的唯一地方** ——
                // 启动那条路（__dwBoot）不走上报，因为它必然写缓存，没有判断的必要。
                // 丢线程池：页面此刻已经渲染完，别让 600 ms 卡住它的下一条消息。
                var warmId = msg?["id"]?.GetValue<long>() ?? 0;
                if (warmId > 0)
                {
                    var warmDb = dbPath ?? DefaultDb();
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            using var warmStore = Store.Open(warmDb);
                            var root = warmStore.RootOf(warmId);
                            if (root.Length == 0)
                                return;
                            var newest = warmStore.ListDoneSnapshots(root).MaxBy(s => s.Id);
                            var isLatest = newest.Id == warmId;
                            ErrorLog.Note("warm",
                                $"#{warmId} 卷{root} 最新={newest.Id} → {(isLatest ? "补建" : "历史，跳过")}");
                            if (isLatest)
                                Panz.Core.Store.DashboardExport.WarmBootCache(warmStore, warmId);
                        }
                        catch (Exception ex)
                        {
                            ErrorLog.Report("warm-cache", ex);
                        }
                    });
                }
            }
            else if (action == "dirs")
            {
                // 「按主体 / 按类别」要按归属分组求和，拿不到就分不了组 —— 进这两个视图时单独要一次。
                await SendDirsAsync(host, dbPath,
                    msg?["id"]?.GetValue<long>() ?? 0,
                    msg?["vol"]?.GetValue<string>());
            }
            else if (action == "scrim")
            {
                // 设置面板开关时上报：四边要跟着遮罩一起压暗，否则浅色下露一圈白边。
                // 传的是遮罩**本色 + alpha**，不是混合好的单色 —— 四边是分段的，每段各混一次。
                var scrim = msg?["color"]?.GetValue<string>();
                var scrimAlpha = msg?["alpha"]?.GetValue<double>() ?? 0;
                AppWindow.SetScrimColor(scrim, scrimAlpha);
                ErrorLog.Note("scrim",
                    string.IsNullOrEmpty(scrim) || scrimAlpha <= 0
                        ? "off"
                        : $"{scrim} a={scrimAlpha:F2}");
            }
            else if (action == "theme")
            {
                // 系统标题栏跟着页面主题走。页面在首次绘制后、以及每次改档位时各发一次。
                // 诊断开关：整个宿主侧主题处理（DWM + 边框刷子 + 重绘）全部跳过
                var mode = msg?["mode"]?.GetValue<string>();
                if (mode is "dark" or "light" or "auto")
                    SettingsStore.SetThemeMode(mode);

                AppWindow.SetDarkTitleBar(msg?["dark"]?.GetValue<bool>() ?? true);

                // 不再重载。页面侧的真问题（renderModeTabs 全文档重绑监听）修掉之后，
                // 就地换肤点 20 次恒定几十毫秒 —— 重载那套是治标，代价是丢滚动与展开状态。
                // 这里只把档位落盘，重启后 ApplyThemeAsync 会把它再下发给页面。
                if (mode is "auto")
                {
                    // 跟随系统：档位没变，但系统配色可能变了，让页面按新值重算一次
                    await ApplyThemeAsync(host);
                }
            }
            else if (action == "sections")
            {
                // 主界面区块的折叠状态。页面每次点开 / 收起都整份报一次（只有 5 个键），
                // 这里落盘到 settings.json，下次启动由 WithUiState 预注入回页面。
                // 不落 sqlite：它不参与任何计算，而 panz.db 的 schema 单向升级 —— 为一段
                // 界面偏好加表会让旧客户端直接拒绝打开新库，代价远大于收益。
                var keys = new List<string>();
                if (msg?["collapsed"] is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        if (item is JsonValue v && v.TryGetValue<string>(out var key))
                            keys.Add(key);
                    }
                }
                SettingsStore.SetCollapsedSections(keys);
            }
            else if (action == "dbg")
            {
                // 页面侧的调试通道：把一行状态写进日志，用来定位「点了没反应」这类
                // 只在运行时才看得见的问题（console 抓不到，DOM 又读不出来）。
                ErrorLog.Note("page-dbg", msg?["m"]?.GetValue<string>() ?? string.Empty);
            }
            else if (action == "hint")
            {
                // 引导看过了：把 id 追加进 settings.json 的 hintsSeen，下次启动不再弹。
                SettingsStore.AddHintSeen(msg?["id"]?.GetValue<string>() ?? string.Empty);
            }
            else if (action == "snapshots")
            {
                // 设置里的「历史快照上限」。op=count 只回报当前份数（打开设置面板时问一次），
                // op=save 存设置并按上限立刻裁一次 —— 用户改完就想看到效果，不必等下次扫描。
                var op = msg?["op"]?.GetValue<string>() ?? "count";
                // 只有页面明确说「现在就删」才裁。默认不删 —— 少删一次可以补，多删一次补不回来。
                var wantPrune = msg?["prune"]?.GetValue<bool>() ?? false;

                if (op == "delete")
                {
                    /* 下拉里点某一份的删除图标。删完必须重新注入页面：被删的可能正是当前
                       选中的那份，也可能是对比基线，页面那边的 snapId / cmpId 都指着它。

                       **不做 VACUUM**：删掉的页进 free list，下次扫描写入时复用。
                       596 MB 的库为一份快照（7–10 MB）重写一遍不划算 —— 要立刻还给磁盘
                       得单独跑 Store.Vacuum()（Store.DeleteSnapshots 的注释里有这笔账）。 */
                    var id = msg?["id"]?.GetValue<long>() ?? 0;
                    var vol = msg?["vol"]?.GetValue<string>();
                    var removed = 0;
                    var err = string.Empty;

                    try
                    {
                        var path = dbPath ?? DefaultDb();

                        // 扫描 / 重建在跑时不许删：它们正在往同一个库写，被删的那份
                        // 还可能是它们要读的 delta 基线。
                        var busy = TaskLease.BusyWith(path);
                        if (busy is not null)
                        {
                            err = $"{busy}还没结束，等它跑完再删";
                        }
                        else if (id <= 0)
                        {
                            err = "没有指定要删的快照";
                        }
                        else if (!File.Exists(path))
                        {
                            err = "数据库不存在";
                        }
                        else
                        {
                            /* 删除是同步 SQLite 写：一份快照 1.5–2 秒（dir_metrics 11 万行 +
                               dir_attr + hardlinks），实测 `stall host-ui 1828 ms`。
                               放线程池：留在消息处理线程上会冻住 WebView 的合成器，
                               busyMask 那个转圈动画也会停 —— 用户看到的是静止的圈，以为卡死了。 */
                            removed = await Task.Run(() =>
                            {
                                using var store = Store.Open(path);
                                var n = store.DeleteSnapshots([id]);
                                if (n > 0)
                                {
                                    // 概述是文件、按快照 id 命名，库那边删了这里要跟着清。
                                    PruneSummaryOrphans(store);
                                }
                                return n;
                            });

                            if (removed > 0)
                            {
                                SnapCache.Clear();
                                SnapPartCache.Clear();
                                /* 整份清，不按卷挑。键里已经带了快照 id 和该卷的快照指纹，
                                   理论上删 C 的一份只该让 C 的缓存失效；但缓存是一个平铺目录
                                   （文件名 = 前缀 + id + 键哈希），没有按卷的索引，要挑出
                                   「属于 C 的」得把每个文件头读一遍解析。
                                   代价是别的卷下次进首屏重算一次（本机 0.6–1 s）。删快照不是
                                   高频操作，这个账划得来；反过来说，留着不清会把「上一份基线」
                                   这类跟着删变化的东西一直挂在缓存里。 */
                                Panz.Core.Store.ViewCache.Clear();
                                _lastBoot = null;
                                ErrorLog.Note("lifecycle", $"snapshot-delete id={id} vol={vol}");
                            }
                            else
                            {
                                err = "这份快照已经不在了";
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLog.Report("snapshot-delete", ex);
                        err = ex.Message;
                    }

                    // 先回执再注入：页面收到 ok 会关确认框，然后才让新数据上屏。
                    // 反过来会让弹窗压着刚刷出来的页面，用户以为没删掉。
                    await host.ExecuteScriptAsync(
                        $"window.__dwSnapDeleteResult({{\"ok\":{(removed > 0 ? "true" : "false")},"
                        + $"\"id\":{id},\"error\":\"{JsonEscape(err)}\"}})");

                    if (removed > 0)
                        await InjectDashboardAsync(host, dbPath, vol, withVolumes: false);
                    return;
                }

                if (op == "save")
                {
                    var limit = msg?["limit"]?.GetValue<int>() ?? 0;
                    SettingsStore.SetSnapshotLimit(limit);
                    ErrorLog.Note("lifecycle", $"snapshot-limit {limit} prune={wantPrune}");
                }

                var total = 0;
                var pruned = 0;
                var snapDirs = 0;
                var snapBytes = 0;
                try
                {
                    var path = dbPath ?? DefaultDb();
                    if (File.Exists(path))
                    {
                        using var store = Store.Open(path);
                        var limit = SettingsStore.SnapshotLimit;
                        if (wantPrune && limit > 0)
                        {
                            pruned = store.PruneSnapshots(limit);
                            if (pruned > 0)
                                PruneSummaryOrphans(store);
                        }
                        total = store.ListDoneSnapshotRoots().Count;

                        // 「一份约多大」按最近一份全盘快照的目录数算，不写死 MB。
                        // 首份和增量分开估：首份要全插 dirs + 全量写归属，差不多是增量的两倍。
                        if (store.LatestVolumeSnapshot() is { } latest)
                        {
                            snapDirs = latest.DirCount;
                            snapBytes = snapDirs * (latest.SnapCount > 1 ? Store.BytesPerDir : Store.FirstBytesPerDir);
                        }

                        if (pruned > 0)
                        {
                            // 裁掉的可能是当前显示的那份之外的历史 —— 只影响历史下拉和趋势，
                            // 不动正在看的数据，所以不重新注入。
                            T($"  └ 历史快照裁剪：删 {pruned} 份，剩 {total} 份（上限 {limit}）");
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLog.Report("snapshot-prune", ex);
                }

                // 裁掉的可能有页面历史下拉正指着的那份 —— 有删就重新注入一次
                if (pruned > 0)
                    await InjectDashboardAsync(host, dbPath, msg?["vol"]?.GetValue<string>(), withVolumes: false);

                await host.ExecuteScriptAsync(
                    $"window.__dwSnapInfo({{\"limit\":{SettingsStore.SnapshotLimit},"
                    + $"\"total\":{total},\"pruned\":{pruned},"
                    + $"\"dirs\":{snapDirs},\"bytes\":{snapBytes}}})");
            }
            else if (action == "snap-note")
            {
                // 快照备注（迁移 024）：只写 snapshots.note（<=30 字，空串 = 删除备注）；
                // 落库后把该卷的快照清单推回页面，列表 / 对比栏 / 下拉一起刷新。
                await HandleSnapNoteAsync(host, dbPath, msg!);
            }
            else if (action == "scanlimit")
            {
                // 设置里的「采集门槛」。存 KB —— 门槛要能表达 1 KB 这种量级，
                // 用 MB 最小只能到 1 MB，等于没法调低。
                var op = msg?["op"]?.GetValue<string>() ?? "get";

                if (op == "save")
                {
                    var kb = msg?["kb"]?.GetValue<int>() ?? SettingsStore.DefaultScanMinSizeKB;
                    SettingsStore.SetScanMinSizeKB(kb);
                    ErrorLog.Note("lifecycle", $"scan-min-size {SettingsStore.ScanMinSizeKB} KB");
                }

                await host.ExecuteScriptAsync(
                    $"window.__dwScanLimit({{\"kb\":{SettingsStore.ScanMinSizeKB}}});");
            }
            else if (action == "model")
            {
                // 模型配置双档（2026-12-20）：
                //   · custom：%USERPROFILE%\.panz\model.json（baseUrl / model / apiKey），请求带 model；
                //   · trial ：<数据根>\settings.json 的 ai.mode + ai.trialKey，接口地址写死 /ai/relay、不带 model。
                // 页面永远拿不到密钥 / 授权码明文，只拿到 hasKey / hasTrialKey；局部保存（只切档 / 只写授权码）不能清掉另一档。
                var op = msg?["op"]?.GetValue<string>() ?? "get";

                if (op == "save")
                {
                    if (msg?["mode"] is JsonValue mv && mv.TryGetValue<string>(out var modeIn))
                        SettingsStore.SetAiMode(modeIn);

                    if (msg?["trialKey"] is JsonValue tv && tv.TryGetValue<string>(out var trialIn)
                        && !string.IsNullOrWhiteSpace(trialIn))
                        SettingsStore.SetAiTrialKey(trialIn);   // 空值 = 留空不改

                    var hasBase = msg?.ContainsKey("baseUrl") == true;
                    var hasModel = msg?.ContainsKey("model") == true;
                    var hasKey = msg?.ContainsKey("apiKey") == true;
                    if (hasBase || hasModel || hasKey)
                    {
                        var cfg = Panz.Core.Llm.ModelConfig.Load();
                        if (hasBase && msg!["baseUrl"] is JsonValue bv && bv.TryGetValue<string>(out var baseUrl))
                            cfg.BaseUrl = baseUrl.Trim();
                        if (hasModel && msg!["model"] is JsonValue mo && mo.TryGetValue<string>(out var modelName))
                            cfg.Model = modelName.Trim();
                        if (hasKey && msg!["apiKey"] is JsonValue kv && kv.TryGetValue<string>(out var apiKey)
                            && apiKey.Length > 0)
                            cfg.ApiKey = apiKey;   // 空值 = 留空不改（Save 内部也有一层保护）
                        cfg.Save();
                        T($"  └ 模型配置已保存：mode={SettingsStore.AiMode} {cfg.Describe()}");
                    }
                }
                else if (op == "test")
                {
                    // 测试连接只服务自定义档：免费试用档没有测试连接（服务端也没有探活短路）。
                    if (Panz.Core.Llm.AiConfig.ReadSettings().Mode == Panz.Core.Llm.AiConfig.ModeTrial)
                    {
                        await host.ExecuteScriptAsync(
                            "window.__dwModelTest({\"ok\":false,\"message\":"
                            + JsonLiteral("当前是免费试用档：无需测试连接，填好授权码保存即可。") + "})");
                        return;
                    }

                    var custom = Panz.Core.Llm.ModelConfig.Load();
                    var client = new Panz.Core.Llm.LlmClient(new Panz.Core.Llm.AiConfig
                    {
                        Mode = Panz.Core.Llm.AiConfig.ModeCustom,
                        Custom = custom,
                    });
                    var (ok, message) = await client.PingAsync(CancellationToken.None);
                    ErrorLog.Note("model", $"test {(ok ? "ok" : "fail")}: {message}");
                    await host.ExecuteScriptAsync(
                        $"window.__dwModelTest({{\"ok\":{(ok ? "true" : "false")},"
                        + $"\"message\":{JsonLiteral(message)}}})");
                    return;
                }

                var customCfg = Panz.Core.Llm.ModelConfig.Load();
                // 读侧统一走 Core 的 AiConfig.ReadSettings（与 panzcli 同一份解析）；写侧只在 SettingsStore。
                var (modeNow, trialKeyNow) = Panz.Core.Llm.AiConfig.ReadSettings();
                var hasTrialKey = trialKeyNow.Length > 0;
                var ready = modeNow == Panz.Core.Llm.AiConfig.ModeTrial
                    ? hasTrialKey
                    : customCfg.IsReady;
                // 取证预算按档生效值下发：自定义档取 model.json 三字段（非法回落默认），
                // 免费试用档恒 3 / 12（忽略 model.json）。页面不展示预算配置，budget 仅按生效值保留。
                var budgetCfg = new Panz.Core.Llm.AiConfig
                {
                    Mode = modeNow,
                    TrialKey = trialKeyNow,
                    Custom = customCfg,
                };
                await host.ExecuteScriptAsync(
                    $"window.__dwModel({{\"mode\":{JsonLiteral(modeNow)},"
                    + $"\"baseUrl\":{JsonLiteral(customCfg.BaseUrl)},"
                    + $"\"model\":{JsonLiteral(customCfg.Model)},"
                    + $"\"hasKey\":{(customCfg.HasApiKey ? "true" : "false")},"
                    + $"\"hasTrialKey\":{(hasTrialKey ? "true" : "false")},"
                    + $"\"ready\":{(ready ? "true" : "false")},"
                    + $"\"budget\":{{\"round\":{budgetCfg.MaxCallsPerRound},"
                    + $"\"total\":{budgetCfg.MaxEvidenceCalls}}}}})");
            }
            else if (action == "summary")
            {
                // 快照概述：get 读已生成的那份，generate 现场调模型写一份。
                // 生成走后台 —— 几百字通常十几秒，占着消息循环整个窗口会没反应。
                // 快照标识是 id（不是分钟级 stamp：同一分钟两份会撞）。
                var id = msg?["id"]?.GetValue<long>() ?? 0;
                var volume = msg?["volume"]?.GetValue<string>() ?? "C";
                // 对比基线：页面把「现在这套数字是跟谁比的」一起发上来。
                // 0 = 同链上一份（跟以前一样），>0 = 用户在「对比」里选的那份。
                // 概述按 (当前, 基线) 成对存 —— 同一份配不同基线写出来的正文是两篇文章。
                var cmp = msg?["cmp"]?.GetValue<long>() ?? 0;
                if (id <= 0)
                {
                    await host.ExecuteScriptAsync("window.__dwSummary(0, 0, null)");
                    return;
                }
                if ((msg?["op"]?.GetValue<string>() ?? "get") == "generate")
                    _ = RunSummaryAsync(host, dbPath, volume, id, cmp);
                else
                    await PushSummaryAsync(host, volume, id, cmp);
            }
            else if (action == "review")
            {
                // 单条 AI 复核。**不在这里 await 完** —— 一轮可能十几秒，占着消息循环
                // 会让标题栏按钮都没反应。丢到后台，结果回来再推页面。
                var target = msg?["path"]?.GetValue<string>() ?? string.Empty;
                _ = RunAiReviewAsync(host, dbPath, target);
            }
            else if (action == "reveal")
            {
                // 点规则 / 待复核行上的路径 → 在资源管理器里打开。
                // 目录可能早被删了（规则是历史遗留），所以按「最近的存在的上级」回退，
                // 只在连盘符都不对时才报错。
                var target = msg?["path"]?.GetValue<string>() ?? string.Empty;
                var (ok, error) = RevealInExplorer(target);
                if (!ok)
                    await host.ExecuteScriptAsync($"window.__dwReveal({{\"ok\":false,\"error\":{JsonLiteral(error)}}})");
            }
            else if (action == "startpage")
            {
                // 设置里的「启动页」。存下来就完事 —— 下次导航前由 WithUiState 注入，
                // 当前这页不跳（这是「下次打开」的偏好，不是立即跳转）。
                var page = msg?["page"]?.GetValue<string>() ?? "overview";
                SettingsStore.SetStartPage(page);
                ErrorLog.Note("settings", $"startPage = {SettingsStore.StartPage}");
            }
            else if (action == "winsave")
            {
                // 设置里的「记住窗口状态」。打开时立刻把当前位置存一次 ——
                // 否则用户拨开开关、没再拖窗口就关掉程序，下次还是没东西可恢复。
                var on = msg?["enabled"]?.GetValue<bool>() ?? false;
                SettingsStore.SetWindowEnabled(on);
                if (on)
                    AppWindow.RememberPlacementNow();
                ErrorLog.Note("lifecycle", $"window-state {(on ? "on" : "off")}");
            }
            else if (action == "update-check")
            {
                // 「关于 → 检查更新」。只查、不下载 —— 见 UpdateChecker 的类型注释：
                // 安装包还没签名，静默下载并运行一个未签名的 exe 不该做。
                // 结果回给页面自己显示，宿主不弹窗：用户就在那个框前面看着。
                var result = await UpdateChecker.CheckAsync(CancellationToken.None);
                var payload = new JsonObject
                {
                    ["state"] = result.State,
                    ["current"] = result.Current,
                    ["latest"] = result.Latest,
                    ["notes"] = result.Notes,
                    ["error"] = result.Error,
                };
                await host.ExecuteScriptAsync(
                    $"window.__dwUpdate && window.__dwUpdate({payload.ToJsonString()})");
                // error 一定要记。界面上「连不上」是给用户看的笼统话，而排查时
                // 「到底是主源不通、GitHub 不通、还是代理没读到」全靠这一行。
                ErrorLog.Note("update", $"check: {result.State} (current {result.Current}"
                    + (result.Latest is null ? "" : $", latest {result.Latest}")
                    + (result.Error is null ? "" : $", error: {result.Error}") + ")");
            }
            else if (action == "update-open")
            {
                // 打开下载页。**URL 不从页面来** —— 页面只发这条指令，地址取上一次检查
                // 校验过的那个（UpdateChecker 里做过白名单）。让页面传任意 URL 进
                // ShellExecuteW 等于把「打开网页」变成「执行任意程序」的入口。
                Win32Native.ShellExecuteW(IntPtr.Zero, "open", UpdateChecker.LastDownloadUrl,
                    null, null, Win32Native.SW_SHOWNORMAL);
            }
            else if (action == "advanced")
            {
                // 标题栏「高级」页：组件安装/更新（手动检查）、激活 / 取消激活、规则库升级、官网页（系统浏览器）。
                // 调 panzcli 子进程（状态 / 激活 / 规则库升级）都在 AdvancedComponents 里；结果由它推 window.__dwAdvanced。
                await AdvancedComponents.HandleAsync(host, msg!);
            }
            else if (action == "window")
            {
                // 自绘标题栏：最小化 / 最大化 / 关闭从这里走（没有系统标题栏按钮，这些全归页面）。
                //
                // **没有 "drag"**：标题栏拖动不是页面发消息触发的 —— `.tb-drag` 标了
                // `app-region: drag`，Chromium 把它报成 Caption，宿主在 WM_NCHITTEST 里
                // 据此返回 HTCAPTION，拖动 / 双击最大化 / 右键系统菜单都是系统原生行为。
                // 原来那条 `case "drag"` 与 `AppWindow.BeginDrag` 没有页面发过（dashboard.html
                // 里没有 `cmd:'drag'`），是死分支，2026-12-26 删掉。
                switch (msg?["cmd"]?.GetValue<string>())
                {
                    case "min": AppWindow.Minimize(); break;
                    case "max": AppWindow.ToggleMaximize(); break;
                    case "close": AppWindow.Close(); break;
                }
            }
            else
            {
                Console.WriteLine($"[msg] unknown action, ignored");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[msg] FAILED: {ex.Message}");
            ErrorLog.Report("web-message", ex);
            await host.ExecuteScriptAsync(
                "window.__panzUpsertResult({\"ok\":false,\"error\":\"" + JsonEscape(ex.Message) + "\"})");
        }
    }

    /// <summary>快照备注字数上限（需求 2026-12-22：页面 maxlength=30 拦一道，宿主截断兜底）。</summary>
    private const int SnapshotNoteMaxLength = 30;

    /// <summary>空白折叠成单个空格并 trim；超过 30 字截断兜底（页面端已 maxlength=30）。</summary>
    private static string NormalizeSnapshotNote(string? raw)
    {
        var text = raw ?? string.Empty;
        var sb = new StringBuilder(text.Length);
        var lastSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                if (sb.Length > 0 && !lastSpace) { sb.Append(' '); lastSpace = true; }
                continue;
            }
            sb.Append(ch);
            lastSpace = false;
        }
        var note = sb.ToString().Trim();
        if (note.Length > SnapshotNoteMaxLength)
            note = note[..SnapshotNoteMaxLength];
        return note;
    }

    /// <summary>
    /// 页面保存 / 清除快照备注：<c>{action:"snap-note", id, note, vol}</c>。
    /// 只更新 <c>snapshots.note</c>（一个字段一行 UPDATE，不碰其它列、不另建表），
    /// 完成后：① 回执 <c>window.__dwSnapNoteResult</c> 让页面弹「备注已保存 / 备注已删除」；
    /// ② 把该卷最新的快照清单推回 <c>window.__dwSnapListRefresh</c>（不重算快照数据），
    /// 列表行 / 对比栏 / 对比下拉都按同一份 <c>note</c> 刷新。切卷后迟到的回推不盖当前卷。
    /// </summary>
    private static async Task HandleSnapNoteAsync(WebViewHost host, string? dbPath, JsonObject msg)
    {
        var id = msg["id"]?.GetValue<long>() ?? 0;
        var note = NormalizeSnapshotNote(msg["note"]?.GetValue<string>());
        var pageVol = (msg["vol"]?.GetValue<string>() ?? string.Empty).Trim().ToUpperInvariant();
        var path = dbPath ?? DefaultDb();

        var ok = false;
        var error = string.Empty;
        var snapsJson = string.Empty;
        var volOfSnap = string.Empty;

        try
        {
            if (id <= 0)
            {
                error = "没有指定快照";
            }
            else if (!File.Exists(path))
            {
                error = "数据库不存在";
            }
            else
            {
                var result = await Task.Run(() =>
                {
                    try
                    {
                        using var store = Store.Open(path);
                        if (store.UpdateSnapshotNote(id, note) <= 0)
                            return (Ok: false, Error: "找不到这份快照", Snaps: string.Empty, Vol: string.Empty);

                        var root = store.RootOf(id);
                        var vol = root.Length >= 2 && root[1] == ':'
                            ? root[..1].ToUpperInvariant()
                            : string.Empty;
                        var list = root.Length > 0 ? DashboardExport.BuildSnapListJson(store, root) : string.Empty;
                        return (Ok: true, Error: string.Empty, Snaps: list, Vol: vol);
                    }
                    catch (Exception ex)
                    {
                        ErrorLog.Report("snap-note", ex);
                        return (Ok: false, Error: ex.Message, Snaps: string.Empty, Vol: string.Empty);
                    }
                });
                ok = result.Ok;
                error = result.Error;
                snapsJson = result.Snaps;
                volOfSnap = result.Vol;
            }
        }
        catch (Exception ex)
        {
            ErrorLog.Report("snap-note", ex);
            error = ex.Message;
        }

        try
        {
            // 先把「存没存上」告诉页面（成功：提示由页面按 note 是否为空决定「已保存 / 已删除」）
            await host.ExecuteScriptAsync(
                $"window.__dwSnapNoteResult && window.__dwSnapNoteResult({{\"ok\":{(ok ? "true" : "false")},"
                + $"\"id\":{id},\"note\":\"{JsonEscape(note)}\",\"error\":\"{JsonEscape(error)}\"}})");

            // 再推刷新后的清单：只认页面正在看的那一卷（空 vol = 无条件）
            if (ok && snapsJson.Length > 0
                && (pageVol.Length == 0 || volOfSnap.Length == 0 || volOfSnap == pageVol))
            {
                await host.ExecuteScriptAsync(
                    $"window.__dwSnapListRefresh && window.__dwSnapListRefresh([{snapsJson}], 0, true)");
            }
        }
        catch (Exception ex)
        {
            ErrorLog.Report("snap-note-push", ex);
        }

        if (ok)
            ErrorLog.Note("lifecycle", $"snapshot-note id={id} vol={volOfSnap} len={note.Length}");
    }

    private static async Task UpsertAsync(WebViewHost host, JsonObject msg, string? dbPath)
    {
        var path = msg["path"]?.GetValue<string>() ?? string.Empty;
        var form = msg["form"]?.GetValue<string>() ?? "app";
        var app = msg["app"]?.GetValue<string>();
        var cat = msg["cat"]?.GetValue<string>();

        var ok = false;
        var removed = 0;
        string? error = null;

        try
        {
            // 规则已落库（migration 005）：按 path 的盘符写进该卷那一套。
            // 确认是「写规则 + 删 pending」一个事务 —— 见 AppMapAdmin.ConfirmPending。
            var db = dbPath ?? DefaultDb();
            EnsureDbExists(db);
            using var store = Store.Open(db);

            // pending 是按快照存的，复核针对的就是当前显示的那份
            var latest = store.ReadLatestSnapshot();
            var (_, n) = AppMapAdmin.ConfirmPending(
                store, VolumeOfPath(path), latest.Id, path, app, cat,
                wide: form == "wide",
                nonApp: form == "nonapp",
                note: "复核确认");

            ok = true;
            removed = n;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        // 手写 JSON：AOT 下 JsonNode.ToJsonString() 会抛「缺 JsonTypeInfo」，
        // 而且抛在写库之后 —— 表现成「界面没反应，库其实已经改了」。
        var payload = "{\"path\":" + JsonText.Quote(path)
            + ",\"app\":" + JsonText.Quote(app ?? string.Empty)
            + ",\"ok\":" + JsonText.Bool(ok)
            + ",\"pendingRemoved\":" + JsonText.Int(removed)
            + (error is null ? string.Empty : ",\"error\":" + JsonText.Quote(error))
            + "}";

        await host.ExecuteScriptAsync($"window.__panzUpsertResult({payload})");
    }

    /// <summary>路径属于哪个卷（"C:\..." → "C"）。认不出来就按 C 处理。</summary>
    private static string VolumeOfPath(string path)
        => path.Length > 1 && path[1] == ':' ? path[..1].ToUpperInvariant() : "C";

    /// <summary>
    /// 正在扫描的卷根，null = 空闲。跨卷也要互斥：两个扫描同时跑会抢同一个 SQLite 写锁，
    /// 提权路径还会连弹两次 UAC。UI 上按钮 disabled 挡不住 —— 切个卷按钮就又亮了。
    /// </summary>
    private static string? _scanInFlight;

    /// <summary>
    /// 一次完整扫描 + build。优先走提权 Helper（ADR-003：点扫描弹一次 UAC），
    /// Helper 不可用 / UAC 被拒时降级到本进程普通权限扫描（mode=normal）。
    /// </summary>
    /// <param name="derive">
    /// 扫描完成后要不要推导归属（扫描弹窗的「扫描后整理归属」）。false = 只写待复核清单，
    /// 候选四列留空。两条路径（提权 Helper / 进程内降级）都要遵守 —— 只关一条，
    /// 用户在 UAC 上点了「否」之后会拿到一份「还是推导过」的数据。
    /// </param>
    private static async Task RunScanAsync(WebViewHost host, string? dbPath, string? root,
        bool elevate = true, bool derive = true)
    {
        var db = dbPath ?? AppPaths.Db;
        var scanRoot = string.IsNullOrWhiteSpace(root) ? "C:\\" : root;

        // 跨卷互斥：同一时刻只允许一个扫描。两个一起跑会抢同一个 SQLite 写锁，
        // 提权路径还会连弹两次 UAC。用 Interlocked 比较交换而不是 bool ——
        // 「判断 + 占位」一步完成，不用再套锁。
        var running = Interlocked.CompareExchange(ref _scanInFlight, scanRoot, null);
        if (running is not null)
        {
            ErrorLog.Note("scan", $"被拒：{scanRoot} 请求时 {running} 还在跑");
            await host.ExecuteScriptAsync(
                "window.__dwScanState({\"state\":\"busy\",\"root\":\"" + JsonEscape(running) + "\"})");
            return;
        }

        try
        {
            /* 跨进程（2026-11-19）：上一个 Helper 或一次重建还在跑时不要再起一个。
               App 被关掉时 _scanInFlight 就没了，重开的 App 不知道 Helper 仍在扫，
               两个一起写库会落出两份数据一样的快照（F 盘 id 70 / 71 实测）。
               放在弹 UAC 之前 —— 白让用户点一次「是」再被拒是最差的做法。
               Helper 内部还会再拿一次锁（退出码 7），这里只是为了省那一次 UAC。 */
            var busyInfo = TaskLease.Busy(db);
            if (busyInfo is { } busy)
            {
                var who = TaskLease.BusyWith(db) ?? "另一个任务";
                ErrorLog.Note("scan", $"被拒：{scanRoot} 请求时{who}还没结束");
                await host.ExecuteScriptAsync(
                    $"window.__dwScanState({{\"state\":\"blocked\",\"reason\":\"{JsonEscape(who + "还没结束，等它跑完再扫")}\"}})");
                // 被拒之后别撒手：后台等那把锁放开，扫完自己把结果推上来（见方法注释）
                StartBusyWatch(host, db, scanRoot, busy);
                return;
            }

            await RunScanCoreAsync(host, db, scanRoot, elevate, derive);
        }
        finally
        {
            _scanInFlight = null;
        }
    }

    /// <summary>
    /// 页面刚打开（或切了卷）时，把「有任务正在跑」这个事实推回去。
    ///
    /// 不推的话：扫描中关掉应用再进来，右上角写的是「扫描 X 盘」，点下去只得到一句副标题
    /// 提示 —— 用户看到的就是「什么都没发生」（2026-11-19 用户报的）。这里按 owner 里的
    /// 开始时间把「已 X 分」也算上，并顺手挂好「扫完自动刷新」。
    ///
    /// 调用点必须在 <see cref="InjectDashboardAsync"/> **之后**：那里 renderHead 会改写副标题，
    /// 先推就被冲掉了。
    /// </summary>
    private static async Task PushBusyStateAsync(WebViewHost host, string? dbPath)
    {
        var db = dbPath ?? DefaultDb();
        if (TaskLease.Busy(db) is not { } info) { return; }

        if (info.Kind == "scan")
        {
            // 枚举阶段 / build 阶段跟扫描过程中那两档保持一致 —— 重进一次不能让状态往回退。
            var building = false;
            try
            {
                using var store = Store.Open(db);
                building = store.ReadLatestSnapshot().Status == "running";
            }
            catch (Exception ex) { ErrorLog.Report("busy-restore", ex); }

            var js = building
                ? "window.__dwScanState({\"state\":\"building\"})"
                : $"window.__dwScanState({{\"state\":\"scanning\",\"root\":{JsonLiteral(info.Target)},"
                  + $"\"elapsed\":{ElapsedSince(info.StartedAt)}}})";
            try { await host.ExecuteScriptAsync(js); }
            catch (Exception ex) { ErrorLog.Report("busy-restore", ex); }

            // 扫完得能自己冒出来 —— 不然按钮永远停在「扫描中…」，用户还是得再关一次应用。
            StartBusyWatch(host, db, info.Target, info);
            return;
        }

        // 重建：正常看不到（那个进程就是本 App，关了锁就没了）。真撞上说明有另一个实例在跑，
        // 把现状说清楚，别让按钮看起来能点。Kind="?" 是 owner 读不到（旧版本留下的锁 / 外部占用）。
        var reason = info.Kind == "rebuild"
            ? "正在重建 " + info.Target + " 盘，等它跑完再操作"
            : "另一个任务正在进行，等它跑完再操作";
        try
        {
            await host.ExecuteScriptAsync(
                $"window.__dwScanState({{\"state\":\"blocked\",\"reason\":{JsonLiteral(reason)}}})");
        }
        catch (Exception ex) { ErrorLog.Report("busy-restore", ex); }
    }

    /// <summary>同一时刻只挂一条「扫完自动刷新」。boot 会随切卷反复触发，不去重就叠一堆。</summary>
    private static int _busyWatch;

    private static void StartBusyWatch(WebViewHost host, string db, string scanRoot, TaskLease.OwnerInfo busy)
    {
        if (Interlocked.CompareExchange(ref _busyWatch, 1, 0) != 0) { return; }
        _ = WaitForBusyThenRefreshAsync(host, db, scanRoot, busy);
    }

    /// <summary>owner 里的开始时间（<c>yyyy-MM-dd HH:mm:ss</c>）→ 已经过去多少秒。解析不出来给 0。</summary>
    private static long ElapsedSince(string startedAt)
    {
        /* TryParseExact + InvariantCulture：owner 是 Helper 用固定格式写的，按区域设置猜
           在某些语言下会解析失败 —— 那样「已扫多久」会静默变成 0 秒而不是报错。 */
        if (DateTime.TryParseExact(startedAt, "yyyy-MM-dd HH:mm:ss",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var started))
        {
            var sec = (DateTime.Now - started).TotalSeconds;
            return sec > 0 ? (long)sec : 0;
        }
        return 0;
    }

    /// <summary>
    /// 扫描被另一个任务挡住之后的收尾：等它把这把锁放开。
    ///
    /// 为什么要有：用户关掉应用时 Helper 还在扫，重开后再点扫描必然撞上自己上一个进程 ——
    /// 如果只回一句「等它跑完」，用户还是要再关再开一次才看得到结果（2026-11-19 用户报的
    /// 就是这个过程）。这里在后台等，扫完照常走 <see cref="NotifyScanDoneAsync"/>
    /// （自动归类 + 刷新 + 弹「扫描完成」），用户不用做第二次操作。
    ///
    /// 只在「确实等到了新的一份 done 快照」时才弹：挡住我们的那一轮扫的是别的卷、
    /// 或者它最后失败了，都不能冒充「你这卷扫完了」。
    /// </summary>
    private static async Task WaitForBusyThenRefreshAsync(
        WebViewHost host, string db, string scanRoot, TaskLease.OwnerInfo busy)
    {
        try
        {
            long beforeId = LatestDoneIdOf(db, scanRoot);

            // 上限跟 PollHelperDoneAsync 的兜底对齐（2 小时），2 秒探测一次 —— 代价是两次开文件。
            for (var i = 0; i < 3600; i++)
            {
                await Task.Delay(2000);
                if (TaskLease.Busy(db) is null) { break; }
            }

            // 等待期间用户自己又点了扫描 → 由那一条负责收尾，这里什么都不做
            if (_scanInFlight is not null) { return; }

            // 挡住的不是「本卷的一次扫描」（是别的卷、或一次重建）→ 只把页面刷新一遍，
            // 别弹「扫描完成」—— 那会让人以为刚点的那一下其实生效了。
            if (busy.Kind != "scan" || !string.Equals(busy.Target, scanRoot, StringComparison.OrdinalIgnoreCase))
            {
                try { await ReloadDashboardAsync(host, db, holdScreen: true); }
                catch (Exception ex) { ErrorLog.Report("scan-wait", ex); }
                return;
            }

            if (LatestDoneIdOf(db, scanRoot) <= beforeId) { return; }   // 那一轮没产出，别谎报完成

            try { await NotifyScanDoneAsync(host, db, scanRoot, unreadable: 0); }
            catch (Exception ex) { ErrorLog.Report("scan-wait", ex); }
        }
        finally
        {
            // 放开闸门：下次再撞上另一个任务（或切卷时 boot 又看到锁被占）还能重新挂一条。
            _busyWatch = 0;
        }
    }

    /// <summary>某个卷根最新一份 done 快照的 id；没有就 0。</summary>
    private static long LatestDoneIdOf(string db, string root)
    {
        try
        {
            using var store = Store.Open(db);
            return store.LatestDoneByRoot().TryGetValue(root, out var hit) ? hit.Id : 0;
        }
        catch (Exception ex)
        {
            ErrorLog.Report("scan-wait", ex);
            return 0;
        }
    }

    /// <summary>
    /// 扫完一份之后按设置裁历史。<c>SnapshotLimit = 0</c>（默认）什么都不做 ——
    /// 不替用户删数据。裁剪只删更早的，刚扫出来那份永远是最后被删的。
    /// 这里不 VACUUM：删掉的行会变成空闲页被下一次快照复用，立刻 VACUUM 反而每次扫描都
    /// 要重写整个库。
    /// </summary>
    private static void PruneToSetting(string db)
    {
        var limit = SettingsStore.SnapshotLimit;
        if (limit <= 0)
            return;

        try
        {
            using var store = Store.Open(db);
            var pruned = store.PruneSnapshots(limit);
            if (pruned > 0)
            {
                T($"  └ 历史快照超上限：删掉 {pruned} 份（上限 {limit}）");
                PruneSummaryOrphans(store);
            }
        }
        catch (Exception ex)
        {
            ErrorLog.Report("snapshot-prune", ex);
        }
    }

    /// <summary>
    /// 裁完快照顺手清孤儿概述。
    ///
    /// 概述存**文件**、不进库（它不被查询，而且为一段不参与计算的文本加表会顶坏 schema
    /// 的单向升级）。代价是生命周期得自己管：快照删了、<c>summaries\C\&lt;id&gt;.json</c>
    /// 还在，就是孤儿。不清有两个后果 —— 目录里越积越多；下次谁按快照列表清一次，
    /// 会把这些「不该在」的文件当垃圾删掉。
    ///
    /// 存活集合只放 **id**。判孤儿看文件名两段（`12_9.json` = 快照 12 / 基线 9），
    /// 两个都得还在 —— 基线被裁掉之后这份文件在界面上选不出来了
    /// （下拉里没有 9，默认基线也换成更早的一份），留着就是死文件。
    /// 第二段是 <c>0</c> 的（首份快照、没有基线）不看它，0 不是快照。
    /// 老命名（分钟级 <c>&lt;stamp&gt;.json</c>、只带一个 id 的 <c>&lt;id&gt;.json</c>）
    /// 换口径后一律算孤儿，直接清掉 —— 一份概述本来也不值得为它留兼容分支。
    /// </summary>
    private static void PruneSummaryOrphans(Store store)
    {
        try
        {
            foreach (var vol in Panz.Core.Store.SummaryStore.Volumes())
            {
                var live = new HashSet<string>(StringComparer.Ordinal);
                foreach (var row in store.ListDoneSnapshots(vol + ":" + (char)92))
                    live.Add(row.Id.ToString());
                Panz.Core.Store.SummaryStore.PruneOrphans(vol, live);
            }
        }
        catch (Exception ex) { ErrorLog.Report("summary-prune", ex); }
    }

    private static async Task RunScanCoreAsync(WebViewHost host, string db, string scanRoot, bool elevate,
        bool derive = true)
    {
        // 规则已落库（migration 005）：内置大类在库里就够了，规则本身由复核/推导累积。
        EnsureDbExists(db);
        using (var bootstrap = Store.Open(db))
            AppMapSeed.Initialize(bootstrap);

        /* 「已扫多久」的唯一基准。
           页面从这一刻开始从 0 计；Helper 把它写进 .task.owner，App 重开时照它恢复；
           轮询里的 30 秒校准也用它。以前三处各自起算：页面从发 scanning 算、轮询从
           Helper 启动算、owner 从拿锁算 —— 中间隔着一次 UAC，重开后数字就会少几秒
           （2026-11-19 用户报的）。 */
        var scanStartedAt = DateTime.Now;

        /* 推导阶段标记：Helper 的 build 进推导段时往里写 "derive"，轮询读到就把按钮从
           「保存快照…」切成「整理归属…」（2026-12-09）。

           **每次扫描开始无条件删旧 + 建空**：上一次扫描留下的 derive 对这一次不成立 ——
           这次可能没勾「扫描后整理归属」，Helper 根本不会写，不删就会错误显示「整理归属…」。
           文件由中 IL 主程序创建，Helper 只打开已存在文件写入（ADR-003 §2.1）。 */
        var phaseFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(db)) ?? ".", ".task.phase");
        try
        {
            File.Delete(phaseFile);
            File.WriteAllText(phaseFile, string.Empty, new System.Text.UTF8Encoding(false));
        }
        catch { /* 只是界面信号，建不了不影响扫描 */ }

        await host.ExecuteScriptAsync(
            $"window.__dwScanState({{\"state\":\"scanning\",\"root\":\"{JsonEscape(scanRoot)}\"}})");

        try
        {
            // 优先提权 Helper（ADR-003 §1：ShellExecuteEx runas）。
            // 数据文件由中 IL 主程序先创建，helper 只打开已存在文件写入（§2.1 完整性标签规则）。
            var helperPath = Path.Combine(
                Path.GetDirectoryName(Environment.ProcessPath) ?? string.Empty,
                "Panz.Helper.exe");
            ErrorLog.Note("scan", $"helper={helperPath} exists={File.Exists(helperPath)} allowElevate={_allowElevate}");
            // elevate=false 是用户在弹框里明确选的「普通权限」：不许再偷偷弹 UAC。
            // 结果会是 mode=normal，跟管理员的快照落在不同的变化链上 —— 这是用户的知情选择。
            if (elevate && _allowElevate && File.Exists(helperPath))
            {
                EnsureDbExists(db);

                // 每个参数单独转义。不能直接 $"--scan \"{scanRoot}\"" —— root 是 "C:\" 时，
                // 尾部反斜杠会把右引号转义掉，CommandLineToArgvW 于是把后面整串并进同一个参数，
                // Helper 拿不到 --db，打 usage 退 2，界面却一直「扫描中」（2026-10-30 实测）。
                var arguments =
                    $"--scan {QuoteArg(scanRoot)} --db {QuoteArg(db)}"
                    + $" --min-kb {SettingsStore.ScanMinSizeKB}"
                    // 写进 owner 的起始时刻。不带的话 Helper 只能按「自己拿到锁的那一秒」算，
                    // 比用户点扫描晚一个 UAC 的时间
                    + $" --started-at {QuoteArg(scanStartedAt.ToString("yyyy-MM-dd HH:mm:ss"))}";

                // 归属口径必须跟主程序一致，否则 helper 按有指纹写库、界面按无指纹显示
                if (_noFingerprint)
                    arguments += " --no-fingerprint";

                // 只写待复核、不推导。省的是 build 里的 pending/derive（大目录几十秒）。
                if (!derive)
                    arguments += " --no-derive";

                ErrorLog.Note("scan", $"helper args: {arguments}");

                // UAC 等待 + 进程创建：ShellExecuteEx 是阻塞调用，用户在弹窗上停留多久都算在这里。
                // 「点按钮到看见新数字」的账里这一段经常被忽略，其实它可能比 build 还长。
                var tLaunch = Clock.ElapsedMilliseconds;
                var launch = HelperLauncher.Launch(helperPath, arguments, out var helperProcess);
                ErrorLog.Note("scan",
                    $"helper launch = {launch}，UAC + 进程创建 {Clock.ElapsedMilliseconds - tLaunch} ms");

                if (launch == HelperLauncher.LaunchResult.Success)
                {
                    bool ok;
                    var tPoll = Clock.ElapsedMilliseconds;
                    try
                    {
                        ok = await PollHelperDoneAsync(host, db, scanRoot, helperProcess, scanStartedAt);
                    }
                    finally
                    {
                        HelperLauncher.Release(helperProcess);
                    }
                    ErrorLog.Note("scan",
                        $"helper 进程结束（含轮询延迟），自 launch 起 {Clock.ElapsedMilliseconds - tPoll} ms");

                    // 先裁剪再刷界面：页面要展示的快照列表必须是裁过之后的，
                    // 否则「扫描完成」框后面紧跟的 boot 会带出一份刚被删的历史。
                    PruneToSetting(db);
                    if (ok)
                        await NotifyScanDoneAsync(host, db, scanRoot, unreadable: 0, derive: derive);
                    return;
                }
                if (launch == HelperLauncher.LaunchResult.Cancelled)
                {
                    // 用户在 UAC 上点了「否」。**这里不降级**：他刚刚明确拒绝了提权，
                    // 再偷偷用普通权限扫一遍，拿到的是一份「少看到 N 个目录」的数据，
                    // 而界面不会告诉他是这个原因 —— 等于把一次拒绝变成了半份数据。
                    ErrorLog.Note("scan", "UAC 被取消，本次扫描放弃（不降级到普通权限）");
                    await host.ExecuteScriptAsync(
                        "window.__dwScanState({\"state\":\"cancelled\"})");
                    return;
                }
                ErrorLog.Note("scan", $"helper launch = {launch}, falling back to in-process");
                // 只有 Failed（Helper 缺失 / 启动失败这类）才降级；Cancelled 已经在上面 return 了。
            }

            var unreadable = await RunScanInProcessAsync(host, db, scanRoot, derive);
            PruneToSetting(db);
            await NotifyScanDoneAsync(host, db, scanRoot, unreadable, derive: derive);
        }
        catch (Exception ex)
        {
            ErrorLog.Report("scan", ex);
            await host.ExecuteScriptAsync(
                $"window.__dwScanState({{\"state\":\"error\",\"error\":\"{JsonEscape(ex.Message)}\"}})");
        }
        finally
        {
            // 成功 / 失败 / 取消都删：留着只会在下次扫描前被删掉，不如现在清干净。
            try { File.Delete(phaseFile); } catch { }
        }
    }

    /// <summary>
    /// 扫完的收尾：新数据只进页面缓存（不上屏），再推一条带提问标记的 done。
    /// 用户在「扫描完成」框里点「查看最新快照」才会真正切过去 —— 见 dashboard.html 的 jumpToLatest。
    ///
    /// 两条扫描路径（提权 Helper / 进程内降级）都走这里，收尾逻辑只有一个版本。
    /// </summary>
    private static async Task NotifyScanDoneAsync(WebViewHost host, string db, string scanRoot, int unreadable,
        bool derive = true)
    {
        // 自动归类必须在 ReloadDashboardAsync **之前**：重载会把归属和待复核直接推到页面上，
        // 先归类再重载，用户看到的就是归类后的结果，不用自己再刷一次。
        //
        // derive = false 时整段跳过：没推导就没有候选，跑了也是 no-candidate；更关键的是
        // 它还会写「安装区根」这类固化规则 —— 用户刚说过不要自动整理，那就一条都别写。
        var auto = derive ? await RunAutoClassifyAsync(host, db, scanRoot) : null;

        // 归类结束到这里是一个独立的阶段：重算面板 + 构建首屏（实测 1.8 秒，全量 dirs 另算）。
        // 以前这一段没有状态，界面上的「整理归属…」会一直挂到 done —— 归类 0 ms 一轮时，
        // 用户看到的就是「整理完了才显示整理归属」（2026-11-15 用户报）。
        await host.ExecuteScriptAsync("window.__dwScanState({\"state\":\"reload\"})");

        await ReloadDashboardAsync(host, db, holdScreen: true);
        ErrorLog.Note("scan", "dashboard refreshed into page cache (hold)");

        var (vol, stamp, dirs) = ReadLatestScanSummary(db, scanRoot);

        var sb = new StringBuilder("{\"state\":\"done\",\"prompt\":true");
        sb.Append(",\"vol\":").Append(JsonLiteral(vol));
        // 没勾「扫描后整理归属」：页面要据此说清「待复核里为什么一条建议都没有」。
        if (!derive) sb.Append(",\"derive\":false");
        if (stamp.Length > 0) sb.Append(",\"stamp\":").Append(JsonLiteral(stamp));
        if (dirs > 0) sb.Append(",\"dirs\":").Append(dirs);
        if (unreadable > 0) sb.Append(",\"unreadable\":").Append(unreadable);

        // 自动归类的交代（FR-5）：N = 落盘数，M = 其中推断的，K = 剩下的待复核。
        // 三个数都从 Result 拿，别在页面那边再数一遍 —— 数岔了用户会以为漏了。
        if (auto is not null)
        {
            sb.Append(",\"auto\":{")
              .Append("\"written\":").Append(auto.Written)
              .Append(",\"inferred\":").Append(auto.Inferred)
              .Append(",\"pending\":").Append(auto.PendingAfter)
              .Append(",\"rounds\":").Append(auto.Rounds)
              .Append(",\"ms\":").Append(auto.ElapsedMs)
              .Append(",\"stop\":").Append(JsonLiteral(auto.StopReason))
              .Append('}');
        }
        sb.Append('}');

        await host.ExecuteScriptAsync($"window.__dwScanState({sb})");
    }

    /// <summary>
    /// 扫描落库之后的自动归类。两条扫描路径（提权 Helper / 进程内降级）都走这里。
    ///
    /// 不开新进程：扫描完成时 Helper 已经退出，App 自己写库（跟 UpsertAsync 同权限）。
    /// 失败只记日志、不影响「扫描完成」这条消息 —— 归类是加分项，扫到了数据才是主结果。
    /// </summary>
    /// <param name="quiet">
    /// 不往页面发 <c>__dwScanState(autoclassify)</c>。重建弹窗里勾了「重建后自动归档」时用 ——
    /// 那时页面在规则页，不在扫描状态机上，发过去只会让扫描按钮闪一下「整理归属」。
    /// </param>
    private static async Task<Panz.Core.Store.AutoClassify.Result?> RunAutoClassifyAsync(
        WebViewHost host, string? dbPath, string scanRoot, bool quiet = false)
    {
        // **必须在这里落默认库**（2026-11-26 修）：正常启动时 `dbPath` 是 null（只有 `--db` 才有值），
        // 直接传下去 `Store.Open(null)` 会开一份 SQLite 临时空库 —— 建完表什么都查不到，
        // 表现成「没有盘符根快照」直接跳过，实际库是好的。本文件其他地方都是
        // `dbPath ?? DefaultDb()`，这里当初漏了。
        var db = dbPath ?? DefaultDb();
        var vol = scanRoot.Length > 0 ? char.ToUpperInvariant(scanRoot[0]).ToString() : "C";

        long snapId;
        try
        {
            using var probe = Store.Open(db);
            var latest = probe.LatestDoneSnapshotIdForVolume(vol);
            if (latest is null || latest.Value <= 0)
            {
                // 扫的是子目录（比如测试扫 C://Windows//Fonts）时拿不到盘符根快照 ——
                // 那种快照本来就不完整，不该拿它做自动归类。记一行，不然只能靠猜。
                // db 也打出来：库路径不对时同样落到这里，不打就只能看到「没有快照」。
                ErrorLog.Note("autoclassify", $"skip vol={vol}：没有盘符根快照（root={scanRoot} db={db}）");
                return null;
            }
            snapId = latest.Value;
        }
        catch (Exception ex)
        {
            ErrorLog.Report("autoclassify-probe", ex);
            return null;
        }

        // 先给一句反馈。首次扫描时逐层剥可能要几秒，不在界面上说一声就成了「卡住」。
        // **每次扫描都会走这一段**（不是只在首扫）：日常增量通常 pending 就有几条、
        // 一轮都没有够格的候选，几十毫秒就返回。
        //
        // Helper 路径在 build 阶段发的是「保存快照…」，跟这里不一样，所以必须发 ——
        // 2026-11-15 曾因为两段文字都是「整理归属…」而跳过（界面上看不出区别），
        // 2026-12-09 拆词后那个前提没了，再跳过用户就永远看不到「整理归属」这一段。
        if (!quiet)
        {
            await host.ExecuteScriptAsync(
                $"window.__dwScanState({{\"state\":\"autoclassify\",\"vol\":{JsonLiteral(vol)}}})");
        }

        try
        {
            return await Task.Run(() =>
            {
                using var store = Store.Open(db);
                return Panz.Core.Store.AutoClassify.Run(
                    store, vol, snapId,
                    // 证据目录跟扫描同一个：exe 层要用卸载项 / AppX / 快捷方式
                    evidenceDir: Panz.Core.Evidence.EvidenceFiles.DefaultDirectory,
                    // 跨轮共享：上一轮扫过的子目录这一轮不重扫，剥层收益全靠它
                    cache: new Panz.Core.Rules.Derive.DeriveCache());
            });
        }
        catch (Exception ex)
        {
            ErrorLog.Report("autoclassify", ex);
            return null;
        }
    }

    /// <summary>
    /// 刚扫出来那份快照的 (卷字母, stamp, 目录数)。目录数取 totals_json 里的 dirCount ——
    /// 跟面板「目录」列同源，不另算一个口径出来。
    /// </summary>
    private static (string Vol, string Stamp, long Dirs) ReadLatestScanSummary(string db, string scanRoot)
    {
        var vol = scanRoot.Length > 0 ? char.ToUpperInvariant(scanRoot[0]).ToString() : "C";
        try
        {
            using var store = Store.Open(db);
            var done = store.ListDoneSnapshots(scanRoot);
            if (done.Count == 0)
                return (vol, string.Empty, 0);

            var last = done[^1];
            var dirs = 0L;
            try
            {
                var node = JsonNode.Parse(last.Totals ?? "{}");
                dirs = node?["dirCount"]?.GetValue<long>() ?? 0;
            }
            catch { /* totals 坏了不影响界面：少显示一个数字而已 */ }

            return (vol, DashboardExport.StampOf(last.StartedAt), dirs);
        }
        catch (Exception ex)
        {
            ErrorLog.Report("scan-summary", ex);
            return (vol, string.Empty, 0);
        }
    }

    /// <summary>确保 db 文件存在（空库也建），这样提权 Helper 只打开不新建（ADR-003 §2.1）。</summary>
    private static void EnsureDbExists(string db)
    {
        if (File.Exists(db))
            return;
        using var store = Store.Open(db);
        // 只创建 schema，不写任何快照。
    }

    /// <summary>
    /// Helper 提权扫描期间，watermark 轮询 snapshots.status（running → done）。
    /// 同时盯着 Helper 进程本身：它退出却没写出 done 快照，必须立刻报错。
    ///
    /// **不按「等了多少秒」判超时**：唯一可靠的判据是进程还在不在
    /// （<see cref="HelperLauncher.HasExited"/>，零超时 WaitForSingleObject）。
    /// 旧实现写的是 600 次 × 400 ms —— 实际预算只有 238 秒，而注释写着「10 分钟余量」。
    /// 当时 F 盘（机械盘，14.5 万目录 / 142 万文件）走 NtQuery 逐目录枚举，实测 4 分 45 秒到 6 分 51 秒，
    /// 于是界面上报「扫描失败：扫描超时」，Helper 却还在跑；它跑完写出快照时
    /// App 已经不再等、也没人收尾，用户只能重开应用才看到（2026-11-19 用户报的）。
    ///
    /// 两小时只是一个「Helper 真卡死」的兜底，正常路径永远由进程退出结束。
    /// 注意数字变了、结论没变：提权 + NTFS 现在走 MFT，同一块 F 盘只要 11–13 s（2026-12-09 实测），
    /// 但普通权限 / ReFS / 网络盘仍然走 NtQuery、仍是分钟级 —— 判据必须继续按进程在不在，不能回到按秒数。
    ///
    /// 成功时**只返回 true**，界面刷新和「扫描完成」提示由 <see cref="RunScanCoreAsync"/>
    /// 统一做 —— 两条路径（提权 / 进程内）收尾必须一样，各写一遍迟早走味。
    /// </summary>
    private static async Task<bool> PollHelperDoneAsync(
        WebViewHost host, string db, string scanRoot, IntPtr helperProcess, DateTime startedAt)
    {
        long beforeId;
        using (var store = Store.Open(db))
            beforeId = store.ReadLatestSnapshot().Id;

        var buildNotified = false;
        var deriveNotified = false;
        var phaseFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(db)) ?? ".", ".task.phase");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var nextElapsedAt = 30_000L;         // 每 30 秒把「已扫多久」推一次
        var hardLimit = TimeSpan.FromHours(2);

        for (var i = 0; ; i++)
        {
            // 前几秒用短间隔：Helper 若参数错 / 权限不足会立刻退出，不必等 1 秒。
            // 稳态用 400 ms 而不是 1 s：扫描动辄十几秒，平均每次白等 500 ms，
            // 而开库查一次 status 是微秒级（实测 helper 完成 12.29 → App 发现 12.78，差的就是它）。
            await Task.Delay(i < 8 ? 200 : 400);

            (long id, string status) latest;
            using (var store = Store.Open(db))
                latest = store.ReadLatestSnapshot();

            if (latest.id > beforeId && latest.status == "done")
                return true;

            // Helper 建快照（status=running）的那一刻就是「枚举分配结束、开始算归属」——
            // 扫描阶段不建快照，所以这条判断正好对应 BuildStep。不切状态的话，
            // build 那几十秒全挂在「扫描中…」下面（D 盘实测 24.3 秒，用户会以为还在扫）。
            if (!buildNotified && latest.id > beforeId && latest.status == "running")
            {
                buildNotified = true;
                await host.ExecuteScriptAsync("window.__dwScanState({\"state\":\"building\"})");
            }

            /* build 内部进入推导段：Helper 把 "derive" 写进 .task.phase，这里轮询到就切状态。
               只认 "derive" —— 不勾「扫描后整理归属」时 Helper 根本不写这个文件，页面停在
               「保存快照…」直到完成，正是要的语义（2026-12-09）。

               读失败不重试兜底：文件由 App 在扫描开始前建好，Helper 只写内容；读不到说明
               写还没发生或正好被截断，下一轮 400 ms 后再读即可。 */
            if (!deriveNotified && buildNotified)
            {
                try
                {
                    // FileShare.ReadWrite 不是默认的 Read：Helper 那边正开着写句柄，
                    // 这里独占读会把它下一次写挡掉（那一瞬间状态就丢了）。
                    string phase;
                    using (var fs = new FileStream(phaseFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var sr = new StreamReader(fs))
                        phase = sr.ReadToEnd().Trim();

                    if (phase == "derive")
                    {
                        deriveNotified = true;
                        await host.ExecuteScriptAsync("window.__dwScanState({\"state\":\"derive\"})");
                    }
                }
                catch { /* 还没写 / 被占用，下一轮再读 */ }
            }

            if (latest.id > beforeId && (latest.status is "failed" or "cancelled"))
            {
                await host.ExecuteScriptAsync(
                    $"window.__dwScanState({{\"state\":\"error\",\"error\":\"扫描 {latest.status}\"}})");
                return false;
            }

            // 到这里只有两种可能：还没建快照，或快照停在 running。
            // 进程一旦退出就不会再有进展 —— 立刻报错，别让界面干转。
            // 2026-10-30：参数被转义吃掉，Helper 打 usage 退 2，界面「扫描中」空转到底。
            if (HelperLauncher.HasExited(helperProcess))
            {
                // 7 = Helper 自己撞上了另一个任务（扫描 / 重建）没开扫 —— 那不是异常，
                // 报「异常退出」会让用户去找一个不存在的 bug。
                if (HelperLauncher.ExitCode(helperProcess) == 7)
                {
                    var busy = TaskLease.BusyWith(db) ?? "另一个任务";
                    var busyMsg = $"本次扫描没有执行：{busy}还没结束，等它跑完再扫";
                    ErrorLog.Note("scan", busyMsg);
                    await host.ExecuteScriptAsync(
                        $"window.__dwScanState({{\"state\":\"blocked\",\"reason\":\"{JsonEscape(busyMsg)}\"}})");
                    return false;
                }

                // 8 = Helper 知道这次没扫成（MFT 读不了卷），不是崩溃 —— 直说原因，
                // 别报「异常退出」让用户去翻一个不存在的 bug。（6 是 db 不存在，别混。）
                if (HelperLauncher.ExitCode(helperProcess) == 8)
                {
                    var why6 = ErrorLog.Tail(3);
                    var msg6 = why6.Length > 0
                        ? $"这次没扫成：{why6}"
                        : $"这次没扫成：MFT 读不了这个卷（日志：{ErrorLog.Directory}）";
                    ErrorLog.Report("scan", msg6);
                    await host.ExecuteScriptAsync(
                        $"window.__dwScanState({{\"state\":\"error\",\"error\":\"{JsonEscape(msg6)}\"}})");
                    return false;
                }

                var why = ErrorLog.Tail(3);
                var msg = latest.id > beforeId
                    ? $"扫描进程中断（快照停在 {latest.status}）"
                    : why.Length > 0
                        ? $"提权扫描进程异常退出：{why}"
                        : $"提权扫描进程异常退出，未产出结果（日志：{ErrorLog.Directory}）";
                ErrorLog.Report("scan", msg);
                await host.ExecuteScriptAsync(
                    $"window.__dwScanState({{\"state\":\"error\",\"error\":\"{JsonEscape(msg)}\"}})");
                return false;
            }

            /* 枚举阶段不写库、宿主拿不到任何进度，四到七分钟的「扫描中…」跟卡死没区别。
               每 30 秒把已用秒数推给页面，副标题跟着长（页面自己格式化）。
               build 阶段（status=running）不发 —— 那时按钮已经换成「整理归属…」。 */
            if (!buildNotified && watch.ElapsedMilliseconds >= nextElapsedAt)
            {
                nextElapsedAt += 30_000;
                /* 校准值必须从**点扫描那一刻**算。用 watch（轮询自己的表）会让数字往回跳：
                   watch 起步于 Helper 启动之后，比页面那个 0 晚一个 UAC 的时间。 */
                var spent = (long)Math.Max(0, (DateTime.Now - startedAt).TotalSeconds);
                /* 这一步是纯装饰（副标题里的「已扫多久」），失败绝不能中断等待 ——
                   页面正好在重载时 ExecuteScriptAsync 会抛，抛出去就落到
                   RunScanCoreAsync 的 catch 里，一次 6 分钟的扫描被一行文案搞成失败。 */
                try
                {
                    await host.ExecuteScriptAsync(
                        $"window.__dwScanState({{\"state\":\"scanning\",\"root\":\"{JsonEscape(scanRoot)}\","
                        + $"\"elapsed\":{spent}}})");
                }
                catch (Exception ex) { ErrorLog.Note("scan", $"进度推送失败（忽略）：{ex.Message}"); }
            }

            if (watch.Elapsed > hardLimit)
            {
                // 唯一能走到这儿的场景是 Helper 活着但再也不产出。不当作普通失败 —
                // 它可能仍在写，只是慢到离谱；文案要说清"进程还在"，别让人以为是权限问题。
                var stuck = $"扫描已超过 2 小时仍未完成（{scanRoot}），进程还在运行";
                ErrorLog.Report("scan", stuck);
                await host.ExecuteScriptAsync(
                    $"window.__dwScanState({{\"state\":\"error\",\"error\":\"{JsonEscape(stuck)}\"}})");
                return false;
            }
        }
    }

    /// <summary>降级路径：本进程普通权限扫描 + build（mode=normal）。返回「打不开句柄的文件数」。</summary>
    private static async Task<int> RunScanInProcessAsync(WebViewHost host, string db, string scanRoot,
        bool derive = true)
    {
        // 1) 扫描：NtQueryScanner 内部已经 Task.Run 跑阻塞枚举，这里整段再包一层 Task.Run，
        //    避免 await foreach 的续体落到 UI 线程（WebView2 STA 亲和）。
        Panz.Core.Scan.NtQuery.ScanCounters? counters = null;
        Panz.Core.Scan.NtQuery.ScanTimings? scanTimings = null;
        // 只计时扫描本身。同 Helper 的 scanWatch：不传的话 totals.scanSec 恒为 0，
        // 界面上「上次扫描耗时」永远显示 <1 秒。
        // 同一时刻也当快照的 started_at —— build 在扫描之后才跑，用那里的时间会晚一个扫描时长。
        var scanStartedAt = DateTimeOffset.UtcNow;
        var scanWatch = System.Diagnostics.Stopwatch.StartNew();
        var dirs = await Task.Run(async () =>
        {
            var scanner = new NtQueryScanner();
            var request = new ScanRequest
            {
                Volume = new VolumeTarget { Root = scanRoot },
                Mode = ScanMode.Normal,
                MinSizeBytes = SettingsStore.ScanMinSizeKB * 1024L,
                CloudRoots = CloudRoots.Detect(scanRoot),
            };
            if (!scanner.CanHandle(request.Volume, request.Mode))
                throw new NotSupportedException($"无法扫描 {scanRoot}");

            var list = new List<DirRec>();
            await foreach (var rec in scanner.ScanAsync(request))
                list.Add(rec);
            counters = scanner.LastCounters;
            scanTimings = scanner.LastTimings;
            return list;
        });
        scanWatch.Stop();
        if (scanTimings is not null)
            ErrorLog.Note("timing", "scan " + scanTimings);

        // 2) build：归属 + 派生 + delta + 写库。同步大量 SQLite 写，扔后台。
        var summary = await Task.Run(() =>
        {
            using var store = Store.Open(db);
            var mapLoaded = LoadMap(store, VolumeOfPath(scanRoot));

            // 不变量 6：只拿「同 root/mode」的最近 done 快照算 delta。engine 不参与 ——
            // 引擎升级（ntquery → mft）不切断历史；权限不同才算跨口径，delta 全 NULL。
            IReadOnlyDictionary<string, long>? previousAlloc = null;
            var comparable = store.FindLatestComparable(scanRoot, "normal");
            if (comparable is not null)
                previousAlloc = store.ReadPreviousAlloc(comparable.Value);

            // evidenceDir：给 BuildStep 一个「证据采集入口」。它在 labeling 之后才决定要不要
            // 重采（pending 非空 ⇒ 跳过 7 天缓存），跟 PS derive_rules.ps1 同一语义。
            return BuildStep.Run(store, dirs, mapLoaded, previousAlloc, mode: "normal", engine: "ntquery",
                evidenceDir: Panz.Core.Evidence.EvidenceFiles.DefaultDirectory,
                scanSec: (int)Math.Round(scanWatch.Elapsed.TotalSeconds),
                minKB: SettingsStore.ScanMinSizeKB, startedAt: scanStartedAt, derive: derive);
        });

        // 3) 界面刷新不在这里做：屏幕要不要切到新快照由用户在「扫描完成」框里定，
        //    统一收口在 RunScanCoreAsync。这里只把「打不开句柄的文件数」带出去。
        // 不可读文件**不是** deniedCount 的一部分：denied 记的是「目录整个打不开」，
        // 而这里是「目录能列、单个文件打不开句柄」，占用只能退到 GetCompressedFileSize
        // 按簇估算。分开记，否则「N 个目录读不到」那个数会被悄悄放大或缩小。
        var unreadable = counters?.UnreadableFiles ?? 0;
        ErrorLog.Note("scan", $"in-process scanned {dirs.Count} dirs, build done: {summary.DirCount} dirs / {summary.AppCount} apps / {summary.PendingCount} pending"
            + $" | unreadable-files={unreadable}"
            + $" non-acl-open-failures={counters?.NonAclOpenFailures ?? 0}");
        if (summary.EvidenceNote is not null)
            ErrorLog.Note("scan", $"evidence {summary.EvidenceNote}");
        return unreadable;
    }

    private static string JsonEscape(string s)
        => (s ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");

    /// <summary>
    /// 按 CommandLineToArgvW 的规则给单个参数加引号（与它互逆）。
    /// 关键点：**尾部反斜杠要翻倍**，否则会把闭合引号转义成字面引号。
    /// <c>"C:\"</c> 就是这么把后面整条参数链吞掉的 —— Helper 收不到 --db 直接 usage 退出。
    /// 参数里的双引号转义成 <c>\"</c>，其前的反斜杠同样翻倍。
    /// </summary>
    private static string QuoteArg(string s)
    {
        var sb = new StringBuilder("\"");
        var backslashes = 0;

        foreach (var c in s)
        {
            if (c == '\\')
            {
                backslashes++;
                sb.Append(c);
                continue;
            }

            if (c == '"')
            {
                sb.Append('\\', backslashes + 1).Append('"');
                backslashes = 0;
                continue;
            }

            backslashes = 0;
            sb.Append(c);
        }

        // 结尾的反斜杠若不翻倍，就要去转义收尾的那个引号了。
        if (backslashes > 0)
            sb.Append('\\', backslashes);

        return sb.Append('"').ToString();
    }

    private static string? OptionValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] != name) continue;
            var value = args[i + 1];
            // 下一个 token 又是一个开关 → 这个参数根本没给值。
            // 以前直接返回它，于是 `--smoke --data-dir D://tmp` 把 "--data-dir" 当成了冒烟
            // 输出目录，在仓库根建出一个叫 --data-dir 的文件夹、写了 26 张截图（2026-11-15）。
            if (value.StartsWith("--", StringComparison.Ordinal)) return null;
            return value;
        }
        return null;
    }

    /// <summary>
    /// 载入规则表。<c>--no-fingerprint</c> 时显式传 null 关掉指纹层，
    /// 用来观察「没有出厂知识时推导能判多少」。
    /// </summary>
    private static AppMap LoadMap(Store store, string volume)
        => AppMap.Load(store, volume,
            _noFingerprint ? null : Panz.Core.Rules.Fingerprint.Fingerprints.Shared);

    /// <summary>
    /// 把页面里 <c>"__DW_SECTIONS__"</c> 这串占位替换成折叠状态，再交给 WebView。
    ///
    /// 为什么必须**导航前**替换、不能导航后再 ExecuteScript：区块的绑定发生在页面自己的
    /// 脚本里（首屏第一帧之前），等导航完成再下发就已经晚了 —— 用户会看到区块先按 HTML
    /// 里的默认态画出来，再跳成他上次的折叠状态。
    /// </summary>
    /// <summary>折叠状态数组的 JSON（settings.json 里记的那份；导航注入与宿主重载恢复共用）。</summary>
    private static string BuildSectionsJson()
    {
        var sb = new System.Text.StringBuilder("[");
        var keys = SettingsStore.CollapsedSections;
        for (var i = 0; i < keys.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(JsonText.Quote(keys[i]));
        }
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>
    /// 把宿主记着的折叠状态下发给已加载的页面。只在页面被宿主强制重载（`ReloadPage()`）后
    /// 恢复时用：那次新文档里的 <c>__dwSectionsInit</c> 不是最新值；正常切盘 / 注入走
    /// 页面自己的 <c>reportCollapsedSections()</c> 同步，不经过这里。
    /// </summary>
    private static async Task ApplySectionsAsync(WebViewHost host)
    {
        try
        {
            await host.ExecuteScriptAsync("window.__dwSectionsInit = " + BuildSectionsJson());
        }
        catch (Exception ex)
        {
            ErrorLog.Report("sections-apply", ex);
        }
    }

    private static string WithUiState(string html)
    {
        // 启动页（总览 / 卷列表）：同一个占位套路，也得在导航前替换 ——
        // 导航后再切会先把总览画出来、数据到了再跳进卷页。
        return html.Replace("\"__DW_SECTIONS__\"", BuildSectionsJson())
                   .Replace("\"__DW_START_PAGE__\"", JsonText.Quote(SettingsStore.StartPage))
                   // 主题档位：页面是 NavigateToString 加载的，localStorage 里读不到上次的选择，
                   // 不注入的话首帧只能退回系统偏好 —— 系统深色 + 应用内选浅色就是「启动闪一下」。
                   .Replace("\"__DW_THEME_MODE__\"", JsonText.Quote(SettingsStore.ThemeMode))
                   // 已看过的引导 id（JSON 数组）。导航前注入，首帧就知道该不该弹。
                   .Replace("\"__DW_HINTS_SEEN__\"", BuildHintsJson())
                   // 扫描弹窗里「扫描后整理归属」上次的勾选态（裸 true/false，页面直接赋给
                   // checkbox）。导航前替换：弹窗第一次打开时就得是上次的态，后补会让用户
                   // 看到勾选闪一下再跳。
                   .Replace("\"__DW_SCAN_DERIVE__\"", JsonText.Bool(SettingsStore.ScanDerive))
                   // 「关于」里的版本号。页面拿不到程序集版本，只能宿主喂。
                   .Replace("\"__DW_APP_VERSION__\"", JsonText.Quote(UpdateChecker.CurrentVersion));
    }

    /// <summary>已看过的引导 id → JSON 数组字面量，供页面里的引导表过滤。</summary>
    private static string BuildHintsJson()
    {
        var sb = new System.Text.StringBuilder("[");
        var seen = SettingsStore.HintsSeen;
        for (var i = 0; i < seen.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(JsonText.Quote(seen[i]));
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static string LoadEmbeddedPage(string resourceName)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException(
                $"embedded resource '{resourceName}' not found; available: " +
                string.Join(", ", asm.GetManifestResourceNames()));

        // WebView2 的 NavigateToString 按 UTF-8 解析；这里显式声明避免 BOM 干扰
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
        return reader.ReadToEnd();
    }

    /// <summary>
    /// WinExe 没有控制台，self-test 的结论必须落到文件里，否则自动化跑完什么都看不到。
    /// </summary>
    /// <summary>
    /// WebView2 Runtime 缺失时的唯一可见反馈。
    ///
    /// 这条路上窗口还没建、界面画不出来，<c>Panz.exe</c> 是 WinExe 没有控制台，
    /// 日志一般也没人主动去翻。改之前这条分支只是 <c>return 2</c> 静默退出 ——
    /// 用户会以为程序坏了，或者被杀软拦了。
    ///
    /// 「是」直接把用户送到微软的下载页：WebView2 的 Evergreen 安装器要选 x64，
    /// 页面上的说明比我们转述可靠，所以给页面而不是直链。
    /// </summary>
    private static void PromptWebView2Missing()
    {
        const string url = "https://developer.microsoft.com/microsoft-edge/webview2/";

        var answer = Win32Native.MessageBoxW(
            IntPtr.Zero,
            "Panz 用 WebView2 显示界面，这台机器上没有检测到它。\r\n\r\n"
            + "点「是」打开微软的下载页，下 Evergreen Standalone Installer（x64），装完重新打开 Panz。\r\n\r\n"
            + "点「否」退出。",
            "Panz 缺少 WebView2 Runtime",
            Win32Native.MB_YESNO | Win32Native.MB_ICONERROR | Win32Native.MB_SETFOREGROUND);

        if (answer == Win32Native.IDYES)
            Win32Native.ShellExecuteW(IntPtr.Zero, "open", url, null, null, Win32Native.SW_SHOWNORMAL);
    }

    /// <summary>
    /// Runtime 版本太旧。和「没装」不同：装了就能跑大部分界面，但 composition 的
    /// 非客户区命中测试（标题栏拖动）拿不到，窗口会拖不动 —— 与其让用户以为是 bug，
    /// 不如在这里说清楚要升级。
    /// </summary>
    private static void PromptWebView2TooOld(string actual)
    {
        const string url = "https://developer.microsoft.com/microsoft-edge/webview2/";

        var answer = Win32Native.MessageBoxW(
            IntPtr.Zero,
            "Panz 需要较新版本的 WebView2 Runtime，这台机器上的是 " + actual + "，"
            + "至少要 " + WebViewHost.MinimumRuntime + "。\r\n\r\n"
            + "它随 Edge 自动更新，通常保持联网几天就会升上去；也可以点「是」打开下载页，"
            + "选 Evergreen Standalone Installer（x64）手动装一次。\r\n\r\n"
            + "点「否」退出。",
            "Panz 需要更新 WebView2 Runtime",
            Win32Native.MB_YESNO | Win32Native.MB_ICONWARNING | Win32Native.MB_SETFOREGROUND);

        if (answer == Win32Native.IDYES)
            Win32Native.ShellExecuteW(IntPtr.Zero, "open", url, null, null, Win32Native.SW_SHOWNORMAL);
    }

    /// <summary>
    /// 系统的「应用主题」（不是任务栏那个）。
    ///
    /// 只服务于启动瞬间：页面要到加载完成后才上报真实档位，在那之前标题栏得先有个颜色。
    /// 读不到就按深色 —— 深色是界面本来的设计观感，猜错也就是一条边的颜色。
    /// </summary>
    private static bool SystemPrefersDark()
    {
        var bs = (char)92;
        var path = "Software" + bs + "Microsoft" + bs + "Windows" + bs
                 + "CurrentVersion" + bs + "Themes" + bs + "Personalize";
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path);
            // AppsUseLightTheme：0 = 深色，1 = 浅色。键不存在（从没手动切过主题）时按深色。
            return key?.GetValue("AppsUseLightTheme") is not int v || v == 0;
        }
        catch
        {
            return true;
        }
    }

    private static void WriteSelfTest(bool selfTest, string message)
    {
        if (!selfTest)
            return;

        _selfTestReport = message;
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "panz-selftest.txt");
            File.WriteAllText(path, message, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            ErrorLog.Report("selftest-write", ex);
        }
    }
}
