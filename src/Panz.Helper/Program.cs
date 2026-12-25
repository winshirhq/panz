using Panz.Core.Diagnostics;
using Panz.Core.Rules;
using Panz.Core.Scan;
using Panz.Core.Scan.Mft;
using Panz.Core.Store;

namespace Panz.Helper;

/// <summary>
/// 提权子进程。**SQLite 的唯一写者**，由主程序用 <c>ShellExecuteEx(runas)</c> 拉起，用完即退。
///
/// 命令行协议（ADR-003：数据面走 SQLite 单写者 + watermark 增量读，不走命名管道）：
///   <c>Panz.Helper.exe --scan &lt;root&gt; --db &lt;dbpath&gt; [--min-kb N] [--no-fingerprint]
///                     [--started-at "yyyy-MM-dd HH:mm:ss"] [--no-derive]</c>
///
/// <c>--started-at</c> = 主程序点下扫描的时刻，写进 <c>.task.owner</c> 给「已扫多久」用。
/// 不传就按自己拿到锁的时间算 —— 那已经晚了一个 UAC，App 重开后数字会少几秒。
///
/// <c>--no-derive</c> = 只写待复核、不推导（扫描弹窗里「扫描后整理归属」没勾）。
///
/// 流程：查提权 → 查 cancel.flag → 扫描（提权 + NTFS 走 MFT，其余走 NtQuery；卷打不开直接报错，
/// 不回退）→ build 写库（唯一写者，纯 INSERT）→ 退出。主程序靠 watermark 轮询
/// <c>snapshots.status</c>（running → done）拿进度。
///
/// 数据文件（db / cancel.flag）由中 IL 主程序创建，helper 只打开已存在文件写入、**绝不新建**
/// （ADR-003 §2.1 完整性标签规则）。cancel.flag 是主程序取消扫描的带外信号。
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        // 分段计时（2026-11-15）：用户报「界面说 22 秒，实际等了三十多秒」，
        // 光有扫描那一段不够 —— 进程启动、开库、载规则、卷影 WMI、build 各要多少得量出来。
        // 各阶段只记毫秒耗时，最后一行汇总，方便和主程序的 timing 行对着看。
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long tNative = 0, tOpen = 0, tScan = 0, tVss = 0;

        var root = Option(args, "--scan");
        var dbPath = Option(args, "--db");

        // 与主程序一致：主程序带了这个开关，归属就必须按「无指纹」算，
        // 否则 App 显示一套、helper 写进去另一套。
        var noFingerprint = args.Contains("--no-fingerprint", StringComparer.OrdinalIgnoreCase);

        // 扫描弹窗里「扫描后整理归属」没勾时主程序带这个：只写待复核清单，不推导。
        // 省的是 derive 那一段（大目录几十秒），归属计算和写库照旧。
        var noDerive = args.Contains("--no-derive", StringComparer.OrdinalIgnoreCase);

        // 采集门槛由主程序下发（设置项）。没给就按 1 MB —— 老版本主程序不会传这个参数。
        var minKb = 1024;
        var minKbArg = Option(args, "--min-kb");
        if (minKbArg is not null && int.TryParse(minKbArg, out var parsedKb) && parsedKb > 0)
            minKb = parsedKb;

        if (root is null || dbPath is null)
        {
            // 把实际拿到的原始命令行和拆解结果一起写下来。
            // 光写 "usage: ..." 只能知道「参数不对」，不知道「怎么不对」——
            // 上一次排查就卡在这里（2026-10-30，界面卡「扫描中」，日志只有一行 usage）。
            ErrorLog.Note("helper.args", $"raw={Environment.CommandLine}");
            ErrorLog.Note("helper.args",
                $"parsed=[{string.Join(" | ", args)}] scan={root ?? "<null>"} db={dbPath ?? "<null>"}");
            ErrorLog.Report("helper", new ArgumentException("usage: Panz.Helper.exe --scan <root> --db <db>"));
            return 2;
        }

        if (!IsElevated())
        {
            // manifest 写了 requireAdministrator，正常情况下到不了这里；
            // 但用户若以普通权限启动，必须自己识别出来而不是硬跑。
            ErrorLog.Report("helper", new InvalidOperationException("not elevated"));
            return 3;
        }

        // e_sqlite3.dll 定位 + 预加载（Store 开库前必须就位，否则第一次开连接炸；与 App / panzcli 共用同目录那份）。
        SqliteNative.EnsureLoaded();
        tNative = sw.ElapsedMilliseconds;

        // ADR-003 §2.1 完整性标签规则：数据文件由中 IL 主程序创建，helper 只打开已存在文件写入、绝不新建。
        if (!File.Exists(dbPath))
        {
            ErrorLog.Report("helper", new InvalidOperationException($"db not found (must be created by main app): {dbPath}"));
            return 6;
        }

        var cancelFlag = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dbPath)) ?? ".", "cancel.flag");
        if (File.Exists(cancelFlag))
        {
            Console.WriteLine("cancelled before start");
            return 4;
        }

        /* build 进入推导段时写这个文件，主程序轮询到就把按钮从「保存快照…」切成「整理归属…」。
           不写的话，勾了整理归属的用户看到的是推导那十几秒挂在「保存快照…」下面，
           而真正落规则那 0–2 ms 才闪一下「整理归属…」（2026-12-09）。

           FileMode.Open 不是 Create：数据文件由中 IL 主程序创建，Helper 只打开已存在文件写入、
           绝不新建（ADR-003 §2.1）。主程序每次扫描开始都会删旧 + 建空，所以读到的永远是本次的。 */
        var phaseFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dbPath)) ?? ".", ".task.phase");
        Action<string> onPhase = phase =>
        {
            try
            {
                using var fs = new FileStream(phaseFile, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                fs.SetLength(0);
                var bytes = System.Text.Encoding.UTF8.GetBytes(phase);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush();
            }
            catch { /* 只是界面信号，写不了不影响扫描 */ }
        };

        // 扫描 / 重建互斥（2026-11-19）：App 被关掉后 _scanInFlight 就没了，上一个 Helper
        // 还可能在这一边扫；重开应用又点一次扫描，两个 Helper 各写一份一样的快照。
        // 出口码 7 = 撞车，专门让主程序把「撞车」和「真崩了」分开。
        //
        // started-at 是主程序**点下扫描的那一刻**：Helper 自己拿到锁时已经晚了一个 UAC，
        // 拿那一刻当起点，App 重开后「已扫多久」就会少几秒（2026-11-19 用户报的）。
        DateTime? startedAt = null;
        var startedArg = Option(args, "--started-at");
        if (startedArg is not null && DateTime.TryParseExact(startedArg, "yyyy-MM-dd HH:mm:ss",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var parsedStart))
            startedAt = parsedStart;

        using var lease = TaskLease.TryAcquire(Path.GetFullPath(dbPath), "scan", root, startedAt);
        if (lease is null)
        {
            ErrorLog.Note("helper",
                $"另一个任务正在进行（{TaskLease.BusyWith(Path.GetFullPath(dbPath))}），本次不扫 {root}");
            return 7;
        }

        try
        {
            // 规则已落库（migration 005）：只补 18 个大类（幂等），规则由复核/推导累积。
            using var store = Store.Open(Path.GetFullPath(dbPath));
            AppMapSeed.Initialize(store);

            var map = AppMap.Load(store, VolumeOfPath(root),
                noFingerprint ? null : Panz.Core.Rules.Fingerprint.Fingerprints.Shared);
            tOpen = sw.ElapsedMilliseconds;

            // 扫描（提权）。引擎按卷能力选：**提权 + NTFS 走 MFT，其余走 NtQuery**。
            // 这里不再有「试一下不行就回退」—— 2026-12-07 用户定：MftScanner 打不开卷就报错，
            // 静默换引擎会让用户面对一次慢 20 倍的扫描，事后还没有任何地方能看出换过。
            var volumeRoot = root.EndsWith('\\') ? root : root + "\\";
            var mft = new MftScanner();
            var request = new ScanRequest
            {
                Volume = new VolumeTarget
                {
                    Root = volumeRoot,
                    // 文件系统名必须传：MFT 只认 NTFS，ReFS / exFAT 直接路由到 NtQuery，
                    // 少这一次判断就是每个非 NTFS 卷都先白试一遍 MFT。
                    FileSystem = VolumeInfo.FileSystem(volumeRoot),
                },
                Mode = ScanMode.Elevated,
                MinSizeBytes = minKb * 1024L,
                CloudRoots = CloudRoots.Detect(volumeRoot),
            };

            IFileSystemScanner scanner = mft.CanHandle(request.Volume, request.Mode)
                ? mft
                : new NtQueryScanner();

            if (!scanner.CanHandle(request.Volume, request.Mode))
            {
                ErrorLog.Report("helper", new NotSupportedException($"cannot scan {root}"));
                return 5;
            }

            // **先采卷影副本，再扫描**。顺序反过来的话，扫描时不知道 SVI 的占用有来源，
            // 会先给它标上 denied 并传播到整条祖先链，之后只能靠回滚去擦 —— 漏一处就是
            // 「父级说下面有禁区、展开却一个都没有」（2026-11-18 反复踩）。
            // 提前到这里，采集端在标记的那一刻就能直接跳过。
            var shadow = VolumeShadow.Measure(root);
            request = request with { SviCoveredByVss = shadow.Used >= 0 };

            var dirs = new List<DirRec>();
            // 快照的 started_at 取这一刻（枚举开始），不是 build 那一刻 —— build 在扫描结束后才跑，
            // 拿它取时间会让「快照时间」晚一整个扫描时长（2026-12-04 实测：90 s 的扫描，标签晚 91 s）。
            // --started-at 是**点下按钮**的时刻，那是给进度条算「已扫多久」的，含 UAC 等待，
            // 不适合当「数据是哪一刻的」。
            var scanStartedAt = DateTimeOffset.UtcNow;
            var tScanStart = sw.ElapsedMilliseconds;
            foreach (var rec in CollectSync(scanner, request))
                dirs.Add(rec);
            tScan = sw.ElapsedMilliseconds - tScanStart;
            // 扫描内部四段（枚举 / 分配 / 硬链接 / 累加）。之前这个对象只在内存里，
            // 从没进过日志 —— 想知道 19 秒里枚举和句柄分配各占多少，只能靠这行。
            if (scanner is IScanDiagnostics diag)
            {
                if (diag.LastTimings is { } st)
                    ErrorLog.Note("helper-timing", "scan " + st);
                if (diag.LastNote is { Length: > 0 } note)
                    ErrorLog.Note("helper", "scan-note " + note);
            }

            if (File.Exists(cancelFlag))
            {
                Console.WriteLine("cancelled after scan");
                return 4;
            }

            // 卷影副本（VSS 差异区）：目录扫描永远看不到那几个 GB，必须单独问 WMI 再补一条
            // C:\System Volume Information 记录，并把差额加回卷根 —— 否则它会一直留在
            // hidden（used − 目录树合计）里冒充「无权限目录 + NTFS 元数据」。
            // 只有提权进程读得到；采不到返回 -1，Inject 直接跳过（宁可没有，不编 0）。
            // engine 必须是**实际用上的**那个（路由可能选了 NtQuery）。写死任何一个都会让
            // delta 跨口径相减（数字会突然「涨」几个 GB）。MftScanner 不再回退，跑不出来就抛。
            var engine = (scanner as IScanDiagnostics)?.Engine ?? "ntquery";

            // 卷影只能选一种来源：MFT 直读 SVI 时那些 {GUID} 差异区文件已经在树上，
            // 再按 WMI 差异区补一条就是同一份字节算两遍。走 NtQuery 时才需要问 WMI
            // 再补一行（那里 SVI 的 ACL 进不去）。
            var injected = engine == "mft" ? 0 : VolumeShadow.Inject(dirs, root, shadow.Used);
            tVss = sw.ElapsedMilliseconds - tOpen - tScan;

            // build 写库（唯一写者）。不变量 6：只拿同 root/mode 的最近 done 快照算 delta。
            // engine 不参与 —— 引擎升级不切断历史（2026-12-07）。看上一份的是谁无所谓，
            // 是 ntquery 还是 mft 都能比；但权限口径不同仍然不能比。
            // store 在上面的规则载入处就打开了，这里复用同一个连接。
            IReadOnlyDictionary<string, long>? previousAlloc = null;
            var comparable = store.FindLatestComparable(root, "elevated");
            if (comparable is not null)
                previousAlloc = store.ReadPreviousAlloc(comparable.Value);

            // 证据采集入口同上：pending 非空才强制重采，否则吃 7 天缓存。
            // Helper 是提权进程，但同一用户 profile —— evidence 落在同一个
            // %LOCALAPPDATA%\Winshir\Panz\evidence\，App 和 Helper 共用一份。
            var summary = BuildStep.Run(store, dirs, map, previousAlloc, mode: "elevated", engine: engine,
                evidenceDir: Panz.Core.Evidence.EvidenceFiles.DefaultDirectory,
                scanSec: (int)Math.Round(tScan / 1000.0),
                vssUsed: shadow.Used, vssMax: shadow.Max, vssCount: shadow.Count,
                minKB: minKb, startedAt: scanStartedAt, derive: !noDerive, onPhase: onPhase);

            // 汇总一行：主程序那边也有 timing 行，两边加起来就是「点按钮到看见新数字」的全账。
            // 进程启动（AOT 加载到 Main）在这一行之外 —— 拿主程序的「helper launch 返回 → 完成」减去这里即可。
            ErrorLog.Note("helper-timing",
                $"总 {sw.ElapsedMilliseconds} ms = 原生库 {tNative} + 开库载规则 {tOpen - tNative}"
                + $" + 扫描 {tScan} + 卷影 {tVss} + build写库 {sw.ElapsedMilliseconds - tOpen - tScan - tVss}");
            // derive 候选数是「证据链路是否真的通了」的唯一直接指标：
            // 没有 evidence 时恒为 0，接上以后应该 > 0。
            Console.WriteLine($"done: dirs {summary.DirCount}, apps {summary.AppCount}, "
                              + $"pending {summary.PendingCount}, derive {summary.DeriveCandidates}");
            Console.WriteLine(shadow.IsKnown
                ? $"vss: used {shadow.Used:N0} B, max {shadow.Max:N0} B, 备份点 {shadow.Count}, 注入 {injected} 条"
                : "vss: 未知（WMI 拿不到，未注入）");
            // 首屏缓存不在这里建。扫完之后主程序一定会重新加载最新一份快照，
            // 那条路（BuildBootPayload）miss 就现建 + 落盘 —— 逻辑只有那一处。
            // 在 Helper 里再建一遍是多一个写者、多一处可能算错 key 的地方（2026-11-18 挪走）。
            if (summary.EvidenceNote is not null)
                ErrorLog.Note("helper", $"evidence {summary.EvidenceNote}");
            ErrorLog.Note("helper",
                $"build dirs={summary.DirCount} apps={summary.AppCount} "
                + $"pending={summary.PendingCount} derive={summary.DeriveCandidates}");
            return 0;
        }
        catch (MftUnavailableException ex)
        {
            // 卷读不了：明确告诉上一层「不是扫出来的数少，是这次没扫成」，别让它当成空结果。
            ErrorLog.Report("helper", ex);
            // 8 = 卷读不了（不是崩溃、不是撞车）。6 已被「db 不存在」占用。
            Console.Error.WriteLine($"MFT 无法读取 {root}：{ex.Message}");
            return 8;
        }
        catch (Exception ex)
        {
            ErrorLog.Report("helper", ex);
            return 1;
        }
    }

    /// <summary>把 IAsyncEnumerable 同步收集成列表（helper 是控制台 WinExe，无异步上下文）。</summary>
    private static IEnumerable<DirRec> CollectSync(IFileSystemScanner scanner, ScanRequest request)
    {
        // ScanAsync 内部 Task.Run 跑阻塞枚举，然后 foreach yield。用 GetAwaiter 同步消费
        // 是安全的：扫描主体在后台线程池，这里只是等它跑完。
        var enumerator = scanner.ScanAsync(request, CancellationToken.None).GetAsyncEnumerator();
        try
        {
            while (true)
            {
                if (!enumerator.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                    yield break;
                yield return enumerator.Current;
            }
        }
        finally
        {
            enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>扫描根属于哪个卷（"C:\" / "C:/foo" → "C"）。认不出来按 C 处理。</summary>
    private static string VolumeOfPath(string path)
        => path.Length > 1 && path[1] == ':' ? path[..1].ToUpperInvariant() : "C";

    private static bool IsElevated()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    private static string? Option(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == name)
                return args[i + 1];
        return null;
    }
}
