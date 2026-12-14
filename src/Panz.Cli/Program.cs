using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Panz.Core;
using Panz.Core.Rules;
using Panz.Core.Rules.Derive;
using Panz.Core.Rules.Fingerprint;
using Panz.Core.Scan;
using Panz.Core.Store;

namespace Panz.Cli;

/// <summary>
/// 开发期命令行工具：迁移 / 对账 / 基准。
/// 也是 A-B 对账里「参考实现」的入口 —— 它不依赖 UI，可以直接被脚本驱动跑回归。
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        // 控制台默认走 GBK，映射结果里全是中文类别名，不设这个就是对账时看乱码。
        // 管道/重定向场景同样生效；失败（比如没有控制台）不影响功能。
        try
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        }
        catch
        {
            // 无控制台宿主，忽略
        }

        // 先把 Git Bash 路径挡掉，再动任何目录（AppPaths.Use / Store.Open 都会创建目录）。
        // 2026-11-05 实测：`--db /c/Users/…/dw-order/panz.db` 被解析成 C:\c\Users\…，
        // 盘根下白多一棵目录，第二天才被发现。
        var posix = PosixPathGuard.Find(args, Environment.GetEnvironmentVariable(AppPaths.EnvVar));
        if (posix is not null)
        {
            Console.Error.WriteLine(PosixPathGuard.Message(posix));
            return 2;
        }

        // 数据根必须在任何 Store / ErrorLog / SummaryStore 之前定下来。
        // 不给就用默认的 %LOCALAPPDATA%\Winshir\Panz；测试请自己指到临时目录。
        // 值不合法（开关名 / 相对路径）不许忽略：那等于拿一个不知道在哪的目录继续跑。
        // 「写了 --data-dir 却没给值」也必须停：静默退到正式库比报错危险得多（同 App）。
        var dataDirOpt = OptionValue(args, "--data-dir");
        if (Array.Exists(args, static a => a == "--data-dir") && string.IsNullOrEmpty(dataDirOpt))
        {
            Console.Error.WriteLine("--data-dir 后面缺少目录路径。");
            return 2;
        }

        if (AppPaths.Use(dataDirOpt) is { } dataDirError)
        {
            Console.Error.WriteLine(dataDirError);
            return 2;
        }

        // 提权跑的时候进程在另一个控制台窗口里，输出读不到 —— 用 --out 落到文件。
        var outPath = ExtractOutPath(args);
        if (outPath is not null)
        {
            var dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var writer = new StreamWriter(outPath, append: false, new System.Text.UTF8Encoding(false))
            {
                AutoFlush = true,
            };
            Console.SetOut(writer);
        }

        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        return args[0] switch
        {
            "--version" or "-v" => PrintVersion(),
            "scan" => await ScanAsync(args),
            "mft" => await MftCommand.RunAsync(args),
            "why" => WhyCommand.Run(args),
            "map" => Map(args),
            "label" => Label(args),
            "derive" => Derive(args),
            "fingerprint" => FingerprintCommand(args),
            "exescan" => ExeScanCommand(args),
            "namekey" => NameKeyDump(args),
            "store" => StoreCommand(args),
            "migrate" => Migrate(args),
            "export-ndjson" => ExportNdjson(args),
            "import-ndjson" => ImportNdjson(args),
            "build" => Build(args),
            "view" => View(args),
            "verify" => Verify(args),
            "reclassify" => ReclassifyCmd(args),
            "autoclassify" => AutoClassifyCmd(args),
            "delta-backfill" => DeltaBackfillCmd(args),
            "dash" => DashCmd(args),
            "totals-backfill" => TotalsBackfillCmd(args),
            "evidence" => Evidence(args),
            "vss" => VolumeShadowCommand(args),
            "review" => ReviewCommand(args),
            "summary" => SummaryCommand(args),
            "prompt" => PromptCommand(args),
            "model" => ModelCommand(args),
            _ => Unknown(args[0]),
        };
    }

    /// <summary>
    /// 采一次证据（卸载项 / AppX / 快捷方式）并打印摘要。
    /// 用途：跟 PS 版 <c>data\evidence\*.json</c> 对账 —— 同一台机器两份产物应该等价。
    /// </summary>
    private static int Evidence(string[] args)
    {
        var dir = Panz.Core.Evidence.EvidenceFiles.DefaultDirectory;
        var force = false;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dir":
                    if (i + 1 < args.Length) dir = Path.GetFullPath(args[++i]);
                    break;
                case "--refresh":
                    force = true;
                    break;
                case "--ttl-days":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out var d))
                        Console.WriteLine($"ttl = {d} 天");
                    break;
            }
        }

        Console.WriteLine($"dir     = {dir}");
        var sw = Stopwatch.StartNew();
        var r = Panz.Core.Evidence.EvidenceCollector.EnsureFresh(dir, force);
        sw.Stop();
        Console.WriteLine($"result  = {r.Describe()}");
        Console.WriteLine($"total   = {sw.ElapsedMilliseconds} ms");

        // 索引口径：这三个数字才是 derive 真正吃进去的东西。跟 PS 产物对账时直接比它们，
        // 不用逐条比 JSON。
        var index = Panz.Core.Evidence.EvidenceCollector.Load(dir);
        Console.WriteLine(index is null
            ? "index   = (加载失败)"
            : $"index   = install-locations {index.LocExact.Count} / appx {index.AppxByPkg.Count} / shortcuts {index.Shortcuts.Count}");

        foreach (var name in new[]
                 {
                     Panz.Core.Evidence.EvidenceFiles.UninstallName,
                     Panz.Core.Evidence.EvidenceFiles.AppxName,
                     Panz.Core.Evidence.EvidenceFiles.ShortcutsName,
                 })
        {
            var path = Path.Combine(dir, name);
            Console.WriteLine(File.Exists(path)
                ? $"  {name,-16} {new FileInfo(path).Length,10:N0} B"
                : $"  {name,-16} (缺失)");
        }

        return 0;
    }

    private static string? ExtractOutPath(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == "--out")
                return Path.GetFullPath(args[i + 1]);

        return null;
    }

    private static int PrintVersion()
    {
        var asm = typeof(Program).Assembly;
        Console.WriteLine("panzcli " + (asm.GetName().Version?.ToString() ?? "0.0.0"));

        // 只打 1.0.0.0 等于什么都没说 —— 2026-11-03 用户拿 11-01 的 publish 测
        // 21:43 才加的参数，报「dump review 导的还是 summary」，两边都对但说的是两个 exe。
        // 信息版本带 git 提交号（.NET 8+ 默认拼 +<sha>），再带上 exe 路径和文件时间，
        // 「手上这个是哪一版」一眼可查，不用去比 md5。
        var info = asm.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (!string.IsNullOrEmpty(info))
            Console.WriteLine("  " + info);

        var exe = Environment.ProcessPath;
        if (exe is not null && File.Exists(exe))
            Console.WriteLine($"  exe: {exe}  ({File.GetLastWriteTime(exe):yyyy-MM-dd HH:mm})");

        return 0;
    }

    /// <summary>
    /// 指纹库只读工具。**第 1 步不接入归属**，靠这三个子命令验证格式与匹配：
    ///   · <c>dump</c>   统计（条目数 / 通配桶分布 / traits）
    ///   · <c>lookup</c> 单条查询，打印规范化结果与命中的条目
    ///   · <c>check</c>  自检：规范化幂等、首段白名单、作用域一致、桶大小、冒烟查询
    ///
    /// 判据见 <c>docs/SPEC-path-fingerprint.md</c> §11。
    /// </summary>
    private static int FingerprintCommand(string[] args)
    {
        var sub = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : "dump";
        var file = OptionValue(args, "--file");

        FingerprintDb db;
        try
        {
            // 不传 --file 时走生产口径：数据根下的 rules\fingerprints.json 优先，坏了解析回落内置。
            db = string.IsNullOrWhiteSpace(file) ? FingerprintDb.LoadDefault() : FingerprintDb.Load(file);
        }
        catch (FingerprintLoadException ex)
        {
            Console.Error.WriteLine("指纹库加载失败：" + ex.Message);
            return 1;
        }

        Console.WriteLine($"source  = {db.Source}");
        Console.WriteLine($"pkg     = {db.Pkg}");
        Console.WriteLine($"entryV  = {db.EntryVersion}（程序支持 {FingerprintDb.SupportedEntryVersion}）");
        Console.WriteLine($"drive   = {Environment.GetEnvironmentVariable("SystemDrive") ?? "C:"}");
        Console.WriteLine($"entries = {db.Entries.Count}（精确 {db.ExactCount} / 通配 {db.WildcardCount}）");
        Console.WriteLine($"dataDirs= {db.DataDirs.Count}");

        foreach (var warning in db.DataDirWarnings)
            Console.WriteLine($"warning = {warning}");

        return sub switch
        {
            "dump" => FingerprintDump(db),
            "lookup" => FingerprintLookup(db, args),
            "check" => FingerprintCheck(db),
            "coverage" => FingerprintCoverage(db, OptionValue(args, "--db") ?? DefaultDb(),
                (OptionValue(args, "--vol") ?? "C").TrimEnd(':', (char)92).ToUpperInvariant()),
            _ => FingerprintUsage(),
        };
    }

    /// <summary>
    /// 覆盖率：指纹库能认领多少现有规则、多少个快照目录。
    ///
    /// ⚠️ 在本机跑出来的数字**必然很高**，因为出厂基线就是从这台机器的规则提炼的。
    /// 它只用来验证「提炼完整性」（规则应该 100% 命中），不能当「新用户覆盖率」。
    /// 后者要用留出法测，见 docs/PLAN-rule-layer.md §4.1。
    /// </summary>
    private static int FingerprintCoverage(FingerprintDb db, string dbPath, string volume)
    {
        if (!File.Exists(dbPath))
        {
            Console.Error.WriteLine($"库不存在：{dbPath}");
            return 1;
        }

        using var store = Store.Open(dbPath);

        var rules = store.ReadAppMapRules(volume);
        var ruleMisses = new List<string>();
        foreach (var rule in rules)
            if (!db.TryMatch(rule.Key, out _))
                ruleMisses.Add(rule.Key);

        Console.WriteLine();
        Console.WriteLine($"{volume} 卷规则 {rules.Count} 条：指纹命中 {rules.Count - ruleMisses.Count}，未命中 {ruleMisses.Count}");
        foreach (var miss in ruleMisses.Take(20))
            Console.WriteLine("  ✗ " + miss);

        var snapshotId = store.LatestDoneSnapshotIdForVolume(volume);
        if (snapshotId is null)
        {
            Console.WriteLine("（该卷没有 done 快照，跳过目录级统计）");
            return 0;
        }

        var dirs = store.ReadSnapshotDirs(snapshotId.Value);
        var byForm = new Dictionary<string, int>(StringComparer.Ordinal);
        var dirHits = 0;

        foreach (var dir in dirs)
        {
            if (!db.TryMatch(dir.Path, out var entry))
                continue;

            dirHits++;
            byForm[entry.Form] = byForm.GetValueOrDefault(entry.Form) + 1;
        }

        Console.WriteLine();
        Console.WriteLine($"快照目录 {dirs.Count} 个：指纹命中 {dirHits}（{dirHits * 100.0 / dirs.Count:F1}%）");
        foreach (var (form, count) in byForm.OrderByDescending(static p => p.Value))
            Console.WriteLine($"  {count,6}  {form}");

        return 0;
    }

    /// <summary>
    /// 打印某个目录的 exe 扫描结果 —— **用引擎自己的 <see cref="ExeScanner.Scan"/>**，
    /// 不是另写一套读版本信息。排查「为什么这里判成 / 没判成某个应用」时，
    /// 要看的正是引擎实际拿到的证据，而不是磁盘上有什么。
    /// </summary>
    private static int ExeScanCommand(string[] args)
    {
        var path = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : string.Empty;
        if (path.Length == 0)
        {
            Console.Error.WriteLine("usage: panzcli exescan <path> [--max-depth N] [--max-exe N]");
            return 2;
        }

        var depth = 3;
        var maxExe = 300;
        for (var i = 1; i < args.Length - 1; i++)
        {
            if (args[i] == "--max-depth" && int.TryParse(args[i + 1], out var d) && d > 0)
                depth = d;
            else if (args[i] == "--max-exe" && int.TryParse(args[i + 1], out var x) && x > 0)
                maxExe = x;
        }

        Console.WriteLine($"path = {path}");
        Console.WriteLine($"maxDepth = {depth}   maxEntries = 不限制   maxExe = {maxExe}");

        var meta = ExeScanner.Scan(path, depth, maxExe: maxExe);

        if (meta.Skipped == -1)
        {
            Console.WriteLine("结果 = 云同步目录，直接跳过（没扫）");
            return 0;
        }

        Console.WriteLine($"ExeSeen = {meta.ExeSeen}   ExeRead = {meta.ExeRead}   NamedGroups = {meta.NamedGroups}");
        Console.WriteLine($"Truncated = {meta.Truncated}（条目不限制；maxExe {maxExe}）");
        Console.WriteLine();
        Console.WriteLine($"主导 Company   = {meta.DominantCompany}");
        Console.WriteLine($"主导 Product   = {meta.DominantProduct}");
        Console.WriteLine($"主导 Description = {meta.DominantDescription}");
        Console.WriteLine();
        Console.WriteLine("分组（按文件数降序，主导产品取第一个有名字的组）：");
        Console.WriteLine($"  {"Files",5}  {"Bytes",12}  {"Company",-32}  {"Product",-28}  Description");

        foreach (var g in meta.Groups)
            Console.WriteLine($"  {g.Files,5}  {g.Bytes,12}  {Trim(g.Company, 32),-32}  {Trim(g.Product, 28),-28}  {g.Description}");

        // 判决链：把 P2 exe 阶段的判断过程逐条打出来，省得再回去读代码。
        // **两条判据都调 ExeScanner 的公开方法**，不在这里抄一遍 —— 抄过一次（还留着
        // 「非 Microsoft」那句），判据改了之后回放出来的结论是错的。
        var leaf = NameKey.Normalize(path.Split('\\')[^1]);
        var productKey = NameKey.Normalize(meta.DominantProduct);
        var overlap = ExeScanner.NameOverlap(leaf, productKey);

        Console.WriteLine();
        Console.WriteLine("exe 层判决（P2 的判据，逐条）：");
        Console.WriteLine($"  目录名归一化 = '{leaf}'");
        Console.WriteLine($"  产品名归一化 = '{productKey}'");
        Console.WriteLine($"  名字重叠 overlap = {overlap}");
        Console.WriteLine($"  强证据（ExeRead>=2 且 Company 非空，或名称重叠）= " +
                          $"{ExeScanner.IsStrongEvidence(meta, overlap)}"
                          + (meta.ExeRead < 2 ? $"   ← 只有 {meta.ExeRead} 个 exe 读出版本资源" : ""));

        return 0;
    }

    private static string Trim(string s, int max)
        => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static int FingerprintUsage()
    {
        Console.Error.WriteLine("usage: panzcli fingerprint <dump|lookup <path>|check|coverage> [--file <fingerprints.json>]");
        return 1;
    }

    private static int FingerprintDump(FingerprintDb db)
    {
        Console.WriteLine();
        Console.WriteLine("通配桶（每桶上限 " + FingerprintDb.MaxWildcardsPerBucket + "）：");
        foreach (var (bucket, count) in db.BucketSizes.OrderByDescending(static p => p.Value))
            Console.WriteLine($"  {count,4}  {bucket}");

        var t = db.Traits;
        Console.WriteLine();
        Console.WriteLine($"traits  = 安装区 {t.InstallAreas.Count} / 缓存名 {t.CacheLeafKeys.Count}" +
                          $" / 系统前缀 {t.SystemPrefixes.Count}");

        Console.WriteLine();
        Console.WriteLine("按形态：");
        foreach (var g in db.Entries.GroupBy(static e => e.Form).OrderByDescending(static g => g.Count()))
            Console.WriteLine($"  {g.Count(),4}  {g.Key}");

        return 0;
    }

    private static int FingerprintLookup(FingerprintDb db, string[] args)
    {
        var start = Array.FindIndex(args, static a => a == "lookup") + 1;
        var parts = new List<string>();
        for (var i = start; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
                break;
            parts.Add(args[i]);
        }

        if (parts.Count == 0)
            return FingerprintUsage();

        var path = string.Join(' ', parts);
        var canonical = PathCanon.For(path, out var volume);
        Console.WriteLine();
        Console.WriteLine($"canon   = {canonical}");
        Console.WriteLine($"volume  = {(volume.Length == 0 ? "(无盘符)" : volume)}");

        if (!db.TryMatch(path, out var entry))
        {
            Console.WriteLine("命中    = 未命中");
            return 0;
        }

        var app = entry.Form == "app" ? $"{entry.App} [{entry.Category}]" : $"（{entry.Form}）";
        Console.WriteLine($"命中    = {app}  conf {entry.Score}");
        Console.WriteLine($"依据    = {entry.Note}");
        return 0;
    }

    private static int FingerprintCheck(FingerprintDb db)
    {
        var errors = 0;
        void Fail(string message)
        {
            Console.Error.WriteLine("  ✗ " + message);
            errors++;
        }

        Console.WriteLine();
        Console.WriteLine("自检：");

        // 1) 规范化幂等 —— 条目键再规范化一次必须不变
        foreach (var e in db.Entries)
        {
            var again = PathCanon.For(e.Key);
            if (!string.Equals(again, e.Key, StringComparison.Ordinal))
                Fail($"不幂等：{e.Key} → {again}");
        }

        // 2) 首段白名单 + 3) 作用域与首段一致
        foreach (var e in db.Entries)
        {
            var head = PathCanon.BucketOf(e.Key);
            var scope = PathCanon.ScopeOf(head);
            if (scope is null)
                Fail($"首段不在白名单：{e.Key}");
            else if (scope != e.Volume)
                Fail($"作用域不符：{e.Key} 首段应 {scope}，实际 {e.Volume}");
        }

        // 4) 桶大小
        foreach (var (bucket, count) in db.BucketSizes)
            if (count > FingerprintDb.MaxWildcardsPerBucket)
                Fail($"桶「{bucket}」有 {count} 条，超上限 {FingerprintDb.MaxWildcardsPerBucket}");

        // 5) 冒烟查询。路径里的反斜杠用 char 拼，见 AGENTS.md 第 3 条
        const char bs = (char)92;
        var probes = new (string Path, bool ShouldHit, string Why)[]
        {
            ("C:" + bs + "Windows", true, "公理：系统根"),
            ("C:" + bs + "Windows" + bs + "System32", false,
                "windows 已判主体、整棵封闭，子目录靠父级继承；2026-11-09 删掉了多余的 windows\\* 通配"),
            ("C:" + bs + "Users" + bs + "me" + bs + "AppData" + bs + "Local", true, "公理：AppData"),
            ("C:" + bs + "Users" + bs + "Default", false,
                "保留用户名不并进 users\\*；2026-12-03 删了 users\\default 条目，Default 改为归推导的「其他或公共用户数据」"),
            ("C:" + bs + "Users" + bs + "Public" + bs + "Desktop", false,
                "保留用户名不并进 users\\*：公用桌面不是当前用户的桌面（抹成 <user> 就会命中 users\\<user>\\desktop）"),
            ("C:" + bs + "Program Files" + bs + "Git", true, "标准安装位"),
            ("D:" + bs + "Program Files" + bs + "Git", true, "any：装到非系统盘也要命中"),
            ("E:" + bs + "Windows", false, "sys：非系统盘同名目录不命中"),
            ("D:" + bs + "MyStuff", false, "首段不在白名单"),
            ("C:" + bs + "ProgramData" + bs + "Intel Package Cache {1ceac85d-2f4b-4c39-9a2d-0736f0a4f0c1}",
                true, "GUID 规范化成 {*}，走精确键"),
            ("C:" + bs + "ProgramData" + bs + "Intel Package Cache {1ceac85d-2f4b-4c39-9a2d-0736f0a4f0c1}" + bs + "x}",
                false, "{*} 不许跨段（PathGlob 的 * 能跨反斜杠，所以这条不能进通配桶）"),
        };

        foreach (var (path, shouldHit, why) in probes)
        {
            var hit = db.TryMatch(path, out var entry);
            if (hit != shouldHit)
            {
                Fail($"{path} 期望{(shouldHit ? "命中" : "不命中")}，实际{(hit ? "命中 " + entry.Key : "未命中")}（{why}）");
                continue;
            }

            Console.WriteLine($"  ✓ {path} → {(hit ? entry.Key + " ⇒ " + (entry.Form == "app" ? entry.App : entry.Form) : "不命中")}");
        }

        Console.WriteLine();
        if (errors == 0)
        {
            Console.WriteLine("自检通过");
            return 0;
        }

        Console.Error.WriteLine($"自检失败：{errors} 处");
        return 1;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"unknown command: {command}");
        PrintUsage();
        return 1;
    }

    /// <summary>
    /// 对一个目录跑一次采集，把结果打个摘要出来。
    /// 用途是验证口径，不是产出快照 —— 不落库、不打标、不比差异。
    /// </summary>
    private static async Task<int> ScanAsync(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: panzcli scan <path> [--min-mb N | --min-kb N] [--top N] [--dump <tsv>]");
            return 1;
        }

        var root = Path.GetFullPath(args[1]);
        long minBytes = 0;
        var top = 10;
        var dumpPath = string.Empty;

        for (var i = 2; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--min-mb":
                    if (long.TryParse(args[++i], out var mb))
                        minBytes = mb * 1024 * 1024;
                    break;
                case "--min-kb":
                    if (long.TryParse(args[++i], out var kb))
                        minBytes = kb * 1024;
                    break;
                case "--top":
                    int.TryParse(args[++i], out top);
                    break;
                case "--dump":
                    dumpPath = args[++i];
                    break;
                case "--out":
                    i++; // Main 已经处理过，这里只是跳过它的值
                    break;
            }
        }

        var request = new ScanRequest
        {
            Volume = new VolumeTarget { Root = root },
            Mode = ScanMode.Normal,
            MinSizeBytes = minBytes,
            CloudRoots = CloudRoots.Detect(root),
        };

        var scanner = new NtQueryScanner();
        if (!scanner.CanHandle(request.Volume, request.Mode))
        {
            Console.Error.WriteLine($"scanner cannot handle {root}");
            return 2;
        }

        Console.WriteLine($"root      = {root}");
        Console.WriteLine($"cluster   = {VolumeInfo.ClusterSize(root)}");

        var (totalBytes, freeBytes, reservedBytes, storageReserveBytes) = VolumeInfo.GetSpace(root);
        if (totalBytes > 0)
        {
            const double gb = 1024d * 1024 * 1024;
            Console.WriteLine($"volume    = total {totalBytes / gb:F1} GB, free {freeBytes / gb:F1} GB, used {(totalBytes - freeBytes) / gb:F1} GB, reserved {reservedBytes / gb:F2} GB (storage reserve {storageReserveBytes / gb:F2} GB)");
        }

        Console.WriteLine($"min-size  = {minBytes} B" + (minBytes >= 1024 * 1024 ? $"（{minBytes / 1024 / 1024} MB）" : minBytes > 0 ? $"（{minBytes / 1024} KB）" : "（不限）"));
        Console.WriteLine();

        var sw = Stopwatch.StartNew();
        var count = 0;
        var denied = 0;
        var rootRec = default(DirRec);
        var biggest = new List<DirRec>(top + 1);
        List<DirRec>? allDirs = dumpPath.Length > 0 ? new List<DirRec>(1 << 14) : null;

        await foreach (var dir in scanner.ScanAsync(request))
        {
            if (count == 0)
                rootRec = dir;

            count++;
            if (dir.Denied)
                denied++;

            allDirs?.Add(dir);

            if (dir.SelfAlloc > 0)
            {
                biggest.Add(dir);
                if (biggest.Count > top * 4)
                {
                    biggest.Sort(static (a, b) => b.SelfAlloc.CompareTo(a.SelfAlloc));
                    biggest.RemoveRange(top, biggest.Count - top);
                }
            }
        }

        if (allDirs is not null)
        {
            // 列序必须跟 `build --dirs`（ReadDirs）和 tools\cmp_snapshots.js 一致：
            //   path  size  alloc(含硬链接)  files  cloud  denied  link
            // 以前这里只写 5 列（size / 去重 alloc / cloud / denied），build 一读 0 行 ——
            // 两条命令本来是配套的离线管线，格式却各写各的。
            using var dump = new StreamWriter(dumpPath, append: false, new System.Text.UTF8Encoding(false));
            foreach (var d in allDirs)
                dump.Write($"{d.Path}\t{d.Size}\t{d.Alloc}\t{d.FileCount}\t{d.CloudBytes}\t{(d.Denied ? 1 : 0)}\t{d.Link}\n");
        }

        sw.Stop();

        Console.WriteLine($"dirs      = {count}   (denied-marks {denied}, denied-paths {scanner.LastDeniedPaths.Count})");
        Console.WriteLine($"elapsed   = {sw.ElapsedMilliseconds} ms  (wall, includes consumption)");
        Console.WriteLine($"timings   = {scanner.LastTimings}");
        Console.WriteLine($"alloc     = {rootRec.Alloc} B  ({rootRec.Alloc / 1048576.0:F1} MB)  [incl. hardlink dup]");
        Console.WriteLine($"link      = {rootRec.Link} B  ({rootRec.Link / 1048576.0:F1} MB)");
        Console.WriteLine($"unique    = {rootRec.UniqueAlloc} B  ({rootRec.UniqueAlloc / 1048576.0:F1} MB)  [Alloc - Link]");
        Console.WriteLine($"size      = {rootRec.Size} B  ({rootRec.Size / 1048576.0:F1} MB)  [logical, no dedup, cloud included]");
        Console.WriteLine($"self      = {rootRec.SelfAlloc} B  ({rootRec.SelfAlloc / 1048576.0:F1} MB)");
        Console.WriteLine($"meta      = {rootRec.MetaBytes} B  ({rootRec.MetaBytes / 1048576.0:F1} MB)  [NTFS metadata, 普通权限只有索引块 + $MFT 那几项]");
        Console.WriteLine($"files     = {rootRec.FileCount}");
        Console.WriteLine($"counters  = {scanner.LastCounters}");
        Console.WriteLine();

        biggest.Sort(static (a, b) => b.SelfAlloc.CompareTo(a.SelfAlloc));
        Console.WriteLine($"--- top {Math.Min(top, biggest.Count)} by own alloc ---");
        foreach (var dir in biggest.Take(top))
        {
            var mb = dir.SelfAlloc / 1048576.0;
            Console.WriteLine($"{mb,10:F1} MB  {dir.FileCount,7} f  {dir.Path}");
        }

        return 0;
    }

    private static void PrintUsage()
    {
        // 这份清单**必须跟 Main 的 switch 对齐**。以前漏过整条命令，也漏过 --append /
        // coverage 这类子命令 —— 光看 --help 会以为没有。加命令时顺手改这里。
        Console.WriteLine("""
            panzcli - panz developer cli

            判读
              why <path>... [--db <panz.db>] [--exe] [--kids N]
                                          一个目录为什么被判成这样：占用 / 归属 / 待复核理由 /
                                          命中的规则 / 指纹。--exe 另扫本层 exe 版本资源，
                                          --kids 列几个子目录（默认 5）

            采集与对账
              scan <path> [--min-mb N | --min-kb N] [--top N] [--dump <tsv>]
                                          采集一次并打印摘要（不落库）
              evidence [--dir <dir>] [--refresh] [--ttl-days N]
                                          采集卸载项 / AppX / 快捷方式并打印摘要
              vss [--root <盘符>] [--trace] [--selftest]
                                          读卷影副本占用（直连 WMI，要提权；--trace 打 WMI 取值过程）
              map <appmap.json> <path>... [--from-file <列表>] [--tsv]
                                          查归属映射（规则层，不跑推导）
              label <appmap.json> --dirs <tsv> [--previous <tsv>] [--out <file>]
                                          跑归属赋值，逐目录输出（规则层对账）
              build --dirs <tsv> --appmap <json> --db <out.db> [--append]
                    [--previous <tsv> | --previous-db <db>] [--evidence <dir>] [--no-fingerprint]
                                          归属打标 + 差异 + 序列化（--append 往现有库再加一份快照）

            库
              migrate --from <snapshots.ndjson> --db <out.db>     从 ndjson 建库
              export-ndjson --db <panz.db> [--snapshot <id>]      导出成 ndjson
              import-ndjson --from <file> --db <panz.db> [--create]
                                                                  从 ndjson 导入
              view --db <panz.db> [--snapshot <id>] [--json]      三视图聚合 + 对账恒等式
              verify --db <panz.db> [--snapshot <id> | --all]    对账复算（卷级四段 / 主体 / 类别），
                                                                  DIFF 时退出码 1，数据不全 SKIP 不判失败
                                                                  --json 出前端那份（不给 --snapshot 是 1）
              store self-test | dump | dump-attribution | dump-pending | prune
                    --db <panz.db>                                库自检 / 看内容（都要 --db）
                    prune 还要 --keep <n> [--vacuum]               裁到最新 N 份
              reclassify --db <panz.db> [--vol C] [--all | --stamp <id>] [--force] [--no-fingerprint]
                                          重建归属 + 待复核（只读现有快照，不重扫）
              delta-backfill --db <panz.db> [--vol C]
                                          补齐导入快照的 delta / own_delta（列表「较上次」那列）
              dash --db <panz.db> --snapshot <id> [--dirs]
                                          看页面实际会收到什么（top 段 / 一层子目录 / 全量 dirs）
              totals-backfill --db <panz.db> [--vol C]
                                          把 totals_json.dirAlloc 补进老快照（隐藏占用靠它算）

            推导
              derive --pending <pending.json> [--appmap <json>] [--evidence <dir>]
                     [--tree-from <db>] [--prewarm <json>]
                                          跑规则推导，打印候选（不落库）
              exescan <path> [--max-depth N] [--max-exe N]
                                          扫目录子树的 exe 版本资源（排查用，只读）
              namekey --from-file <names.txt>        目录名归一化（别名 / 关键词查表）
              fingerprint dump | lookup <path> | check | coverage
                                          指纹库：统计 / 查一条路径 / 自检 / 覆盖率
                                          不传 --file 时优先读数据根 rules\fingerprints.json（坏了回落内置），
                                          传 --file 才按显式路径加载（坏了报错）

            AI
              review spec | prompt                   工具定义 / 系统提示词
              review call --pending <path> (--calls <json> | --calls-file <file>) [--persist] [--db <panz.db>]
                                          回放一次取证（--persist 把审计落库）
              review selftest | llm --pending <path> [--db <panz.db>] [--file <model.json>]
                                          工具层自检 / 端到端直连模型
              summary digest [--vol C] | gen [--vol C]   快照概述：打印材料 / 调模型生成
              prompt dump [summary|review|all] [--force] 把内置提示词导到数据目录（已有文件不覆盖）
              model show | set | test [--file <model.json>]
                    [--base-url <url>] [--model <name>] [--api-key <key>]
                                          模型配置（~/.panz/model.json）

              --out <file>       把输出写到文件（提权后另一个控制台读不到 stdout）
              --data-dir <dir>   覆盖数据根（同环境变量 PANZ_DATA_DIR）
              --version          打印版本（含 git 提交号与 exe 路径）
              --help             打印本页

            数据目录默认 %LOCALAPPDATA%\Winshir\Panz。测试用 --data-dir 或 PANZ_DATA_DIR 指到临时目录 ——
            日志、概述、证据、WebView2 缓存都跟着走，正式数据一个字节都不碰。
            """);
    }

    /// <summary>
    /// 查映射表。用途是与 PS 版做逐条对账 —— 输入路径、输出形态 / 应用 / 类别 / 子分类，
    /// 两边跑同一批路径比对，就能确认移植没走样。
    /// </summary>
    private static int Map(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: panzcli map <appmap.json> <path>... [--from-file <file>]");
            return 1;
        }

        var mapPath = Path.GetFullPath(args[1]);
        var map = AppMap.Load(mapPath);

        Console.WriteLine($"map        = {mapPath}");
        Console.WriteLine($"loaded     = {map.Loaded}   sha = {Truncate(map.Sha256, 12)}");
        Console.WriteLine($"categories = {map.Categories.Count}");
        Console.WriteLine($"rules      = exact {map.ExactCount} / pattern {map.PatternCount} / " +
                          $"wide {map.ContainerCount} / nonapp {map.NonAppCount}");

        foreach (var warning in map.Warnings.Take(20))
            Console.WriteLine($"warn       = {warning}");

        var inputs = ReadInputs(args);
        var tsv = args.Contains("--tsv", StringComparer.Ordinal);

        if (inputs.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine("(没有输入路径；用位置参数或 --from-file 给一批)");
            return 0;
        }

        if (!tsv)
        {
            Console.WriteLine();
            Console.WriteLine($"{"form",-10}{"app",-30}{"cat",-14}{"sub",-8}path");
        }

        foreach (var path in inputs)
            PrintMapping(map, path, tsv);

        return 0;
    }

    private static void PrintMapping(AppMap map, string path, bool tsv)
    {
        var rule = map.Match(path);
        string form;
        string app;
        string cat = "";

        if (rule is { } r && r.App.Length > 0 && r.Cat.Length > 0)
        {
            form = "app+cat";
            app = r.App;
            cat = r.Cat;
        }
        else if (rule is { } r2 && r2.App.Length > 0)
        {
            form = "app";
            app = r2.App;
        }
        else if (map.IsContainer(path))
        {
            form = "wide";
            app = "";
        }
        else if (map.IsNonAppDeclared(path))
        {
            form = "nonapp";
            app = "";
        }
        else
        {
            form = "none";
            app = "";
        }

        if (cat.Length == 0 && (form == "nonapp" || form == "none" || form == "wide"))
            cat = CategoryTable.FromPath(path);

        // TSV 给对账脚本用：不截断、不补空格。人看的表格截断是为了对齐，
        // 但对账时截断会让「不同的应用名」看起来一样（Intel Driver & Support Assis… ×2）。
        if (tsv)
            Console.WriteLine($"{form}\t{app}\t{cat}\t{path}");
        else
            Console.WriteLine($"{form,-10}{Truncate(app, 28),-30}{Truncate(cat, 12),-14}{path}");
    }

    private static List<string> ReadInputs(string[] args)
    {
        var list = new List<string>();

        for (var i = 2; i < args.Length; i++)
        {
            if (args[i] == "--from-file")
            {
                if (i + 1 >= args.Length)
                    break;

                foreach (var line in File.ReadLines(args[++i]))
                {
                    var trimmed = line.Trim();
                    if (trimmed.Length > 0)
                        list.Add(trimmed);
                }

                continue;
            }

            // --out 的值是文件名，不是输入路径。漏了这一步它会被当成一条待查路径。
            if (args[i] == "--out")
            {
                i++;
                continue;
            }

            if (args[i].StartsWith("--", StringComparison.Ordinal))
                continue;

            list.Add(args[i]);
        }

        return list;
    }

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max];

    /// <summary>
    /// 跑一遍归属赋值，输出逐目录结果。输入是一份 dirs 表（从快照导出），
    /// 目的是与 PS 版的构建产物逐条对账 —— 这是规则层的硬门禁。
    ///
    /// 输入列（TSV）：path, size, alloc(含硬链接), files, cloud, denied, link
    /// </summary>
    private static int Label(string[] args)
    {
        var mapPath = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : null;
        var dirsPath = OptionValue(args, "--dirs");
        var prevPath = OptionValue(args, "--previous");

        if (mapPath is null || dirsPath is null)
        {
            Console.Error.WriteLine("usage: panzcli label <appmap.json> --dirs <dirs.tsv> [--previous <prev.tsv>] [--out <file>]");
            return 1;
        }

        var map = AppMap.Load(Path.GetFullPath(mapPath));
        var dirs = ReadDirs(dirsPath);
        var previous = prevPath is null ? null : ReadDirs(prevPath);

        Console.WriteLine($"map    = {Path.GetFullPath(mapPath)}  (loaded={map.Loaded}, rules exact {map.ExactCount}/pattern {map.PatternCount})");
        Console.WriteLine($"dirs   = {dirs.Count}" + (previous is null ? "" : $"   previous = {previous.Count}"));

        foreach (var warning in map.Warnings.Take(20))
            Console.WriteLine($"warn   = {warning}");

        var sw = Stopwatch.StartNew();
        var result = Labeler.Run(dirs, map, previous);
        sw.Stop();

        Console.WriteLine($"apps   = {result.AppNames.Count}   cats = {result.CatNames.Count}   " +
                          $"pending = {result.Pending.Count}   ({sw.ElapsedMilliseconds} ms)");
        Console.WriteLine();
        Console.WriteLine("path\tapp\tcat\tlabel");

        foreach (var dir in dirs)
        {
            if (!result.ByPath.TryGetValue(dir.Path, out var row))
                continue;

            Console.WriteLine($"{row.Path}\t{row.App}\t{row.Category}\t{row.Label}");
        }

        // 已删路径单独一段：它们不在本次 dirs 里，靠预置才有归属。
        // 差异层（谁释放了多少）拿的就是这份结果。
        if (previous is not null)
        {
            var current = new HashSet<string>(dirs.Select(d => d.Path), StringComparer.Ordinal);

            Console.WriteLine();
            Console.WriteLine("# gone");

            foreach (var prev in previous)
            {
                if (current.Contains(prev.Path))
                    continue;

                var (label, category) = result.Resolve(prev.Path);
                Console.WriteLine($"{prev.Path}\t{label}\t{category}");
            }
        }

        // 待补归属：没有应用归属的子树，只报最上面那一层
        Console.WriteLine();
        Console.WriteLine("# pending");

        foreach (var item in result.Pending)
            Console.WriteLine($"{item.Path}\t{item.Alloc}\t{item.OwnAlloc}\t{item.Files}\t{item.GuessCat}\t{item.SubCat}\t{item.WideParent}");

        // 聚合表放最后，给对账脚本用：应用 / 类别 / 子分类的字节数。
        // 应用只在自己的根上累加子树值，类别与子分类累加「自身净占用」—— 口径不同，别看串。
        Console.WriteLine();
        Console.WriteLine("# totals");

        foreach (var name in result.AppNames)
            Console.WriteLine($"app\t{name}\t{result.AppAlloc[name]}");

        foreach (var name in result.CatNames)
            Console.WriteLine($"cat\t{name}\t{result.CatAlloc[name]}");

        return 0;
    }

    private static string? OptionValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] != name) continue;
            var value = args[i + 1];
            // 下一个 token 又是一个开关 → 这个参数根本没给值。
            // 与 App 的 OptionValue 保持同一口径：这里曾经没有这道判断，于是
            // `--data-dir --data-dir\verify-prompt` 把 "--data-dir\verify-prompt" 整个当成路径，
            // 在仓库根建出 `--data-dir\verify-prompt` 一棵目录（2026-11-21）。
            if (value.StartsWith("--", StringComparison.Ordinal)) return null;
            return value;
        }
        return null;
    }

    // ---------------- AI 复核取证工具 ----------------

    /// <summary>
    /// 提示词维护。<c>prompt dump [summary|review]</c> 把**内置**的那份落到数据目录，
    /// 方便在它基础上改；改完保存在同一位置，程序下次就整份读它。
    ///
    /// summary 的内置模板是 <c>Prompts/summary_prompt.md</c>（编译进程序集），
    /// 这条命令把它落到数据目录，之后程序优先读落下去的那份。
    /// </summary>
    private static int PromptCommand(string[] args)
    {
        var sub = args.Length > 1 ? args[1] : string.Empty;
        return sub switch
        {
            "dump" => PromptDump(args),
            _ => Unknown("prompt " + sub),
        };
    }

    /// <summary>
    /// 导出内置提示词。
    ///
    /// 为什么要按名字分：项目里有**两份**提示词，用途完全不同 ——
    /// <c>summary</c> 写快照概述，<c>review</c> 是 AI 复核的取证判据。
    /// 以前这条命令名就叫 <c>prompt dump</c> 而实际只导 summary，名字对不上内容。
    /// </summary>
    private static int PromptDump(string[] args)
    {
        var force = Array.Exists(args, a => string.Equals(a, "--force", StringComparison.OrdinalIgnoreCase));

        // 位置参数只认第 3 个（`prompt dump` 之后紧跟的那个）。
        // `--data-dir &lt;path&gt;` 的路径值在 Main 里就取走了，到不了这里；再挡一次以 `--`
        // 开头的，免得把别的选项当成名字。
        var which = args.Length > 2 && !args[2].StartsWith("--", StringComparison.Ordinal)
            ? args[2].ToLowerInvariant()
            : "all";

        var jobs = new List<(string Name, string Target, string Text, string Hint)>();
        var skipped = false;

        if (which is "all" or "summary")
        {
            // 没有内置模板就不写文件（HasBuiltin 现在是 true，这条分支只作为开关翻回来时的兜底）：
            // 写出去的只会是一段说明，而写进去等于把用户改过的那份顶掉。
            if (Panz.Core.Llm.SummaryPrompt.HasBuiltin)
            {
                jobs.Add(("summary", Panz.Core.Llm.SummaryPrompt.OverridePath,
                    Panz.Core.Llm.SummaryPrompt.Builtin, "下一次生成概述就读它"));
            }
            else
            {
                Console.Error.WriteLine("[summary] 没有内置概述提示词，没有可导出的模板。");
                Console.Error.WriteLine($"          直接编辑这一份：{Panz.Core.Llm.SummaryPrompt.OverridePath}");
                skipped = true;
            }
        }
        if (which is "all" or "review")
        {
            // **导模板，不导成品，也不导 System()。**
            // Builtin 是注入后的（预算已经替换成 3 / 12），抄进覆盖文件后常量再改就不同步了；
            // System() 在文件已存在时返回的就是用户自己那份，导回去等于自己抄自己。
            // TemplateForDump 是原文，%ROUND% / %TOTAL% 留着 —— ReviewPrompt.System()
            // 读覆盖文件时也会做同样的替换，所以文件里保留占位符是对的。
            if (Panz.Core.Llm.ReviewPrompt.HasBuiltin)
            {
                jobs.Add(("review", Panz.Core.Llm.ReviewPrompt.OverridePath,
                    Panz.Core.Llm.ReviewPrompt.TemplateForDump,
                    "下一次 AI 复核就读它（%ROUND% / %TOTAL% 运行时替换成当前额度，留着别删）"));
            }
            else
            {
                // 资源没打进程序集才走这里。写出去的是一个空文件，读回来还得回落到内置，
                // 等于把用户可能改过的那份白白顶掉 —— 所以不写，只报。
                Console.Error.WriteLine("[review] 内置复核提示词没打进资源，没有可导出的模板。");
                skipped = true;
            }
        }

        if (jobs.Count == 0)
        {
            // 两份都没有可导出的模板（不算「不认识的名字」）：上面已经说了各自的情况。
            if (skipped) return 1;

            Console.Error.WriteLine($"不认识的提示词：{which}");
            Console.Error.WriteLine("可选 summary / review，省略则两份都导。");
            return 2;
        }

        foreach (var job in jobs)
        {
            // 已经有文件就不动 —— 那份很可能是用户改过的。覆盖等于扔掉别人写的东西，
            // 必须显式 --force。
            if (File.Exists(job.Target) && !force)
            {
                Console.Error.WriteLine($"[{job.Name}] 已存在，没有覆盖：{job.Target}");
                Console.Error.WriteLine("        确认要用内置那份替换掉它，加 --force。");
                skipped = true;
                continue;
            }

            var dir = Path.GetDirectoryName(job.Target);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            // .md 一律无 BOM + LF（项目约定）；内置那份是 C# 原始字符串，行尾跟着源文件走，
            // 在 Windows 上检出可能是 CRLF，这里统一掉。
            var text = job.Text.Replace("\r\n", "\n").Replace('\r', '\n');
            File.WriteAllText(job.Target, text, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            Console.WriteLine($"[{job.Name}] 写入 {job.Target}");
            Console.WriteLine($"        {text.Length} 字符 / {System.Text.Encoding.UTF8.GetByteCount(text)} 字节，无 BOM、LF 行尾");
            Console.WriteLine($"        {job.Hint}；把文件删掉就回到内置的那份。");
        }

        return skipped ? 1 : 0;
    }

    /// <summary>
    /// 快照概述：<c>summary digest</c> 只打材料（不联网），<c>summary gen</c> 调模型生成并落盘。
    /// 拆成两个子命令是为了能分开排查 —— 概述写得不对，先看材料对不对。
    /// </summary>
    private static int SummaryCommand(string[] args)
    {
        var sub = args.Length > 1 ? args[1] : string.Empty;
        return sub switch
        {
            "digest" => SummaryDigestCommand(args),
            "gen" => SummaryGenCommand(args),
            _ => Unknown("summary " + sub),
        };
    }

    private static int SummaryDigestCommand(string[] args)
    {
        var db = OptionValue(args, "--db") ?? DefaultDb();
        var vol = (OptionValue(args, "--vol") ?? "C").TrimEnd(':', (char)92).ToUpperInvariant();

        using var store = Store.Open(db);
        var (id, startedAt, error) = FindSnapshot(store, vol, OptionValue(args, "--stamp"));
        if (id == 0)
        {
            Console.Error.WriteLine(error);
            return 3;
        }

        Console.Error.WriteLine($"快照 #{id} {startedAt}（{vol} 盘）");
        var digest = Panz.Core.Store.SummaryDigest.Build(store, id, CompareIdArg(args), out var baseline);
        Console.Error.WriteLine($"对比基线：{(baseline > 0 ? "#" + baseline : "无（首份快照）")}");
        Console.WriteLine(digest);
        return 0;
    }

    /// <summary>
    /// <c>--cmp &lt;快照id&gt;</c>：指定对比基线。不给就按同链上一份。
    /// 面板上「对比」选的那份走同一个入口 —— 用它可以把「同一份快照、不同基线」的材料
    /// 并排拉出来对账（比如验证重算的 delta 跟库里存的一致）。
    /// </summary>
    private static long CompareIdArg(string[] args)
    {
        var raw = OptionValue(args, "--cmp");
        return long.TryParse(raw, out var v) && v > 0 ? v : 0;
    }

    private static int SummaryGenCommand(string[] args)
    {
        var db = OptionValue(args, "--db") ?? DefaultDb();
        var vol = (OptionValue(args, "--vol") ?? "C").TrimEnd(':', (char)92).ToUpperInvariant();
        var file = OptionValue(args, "--file");
        var modelFile = file ?? Panz.Core.Llm.ModelConfig.DefaultPath;

        using var store = Store.Open(db);
        var (id, startedAt, error) = FindSnapshot(store, vol, OptionValue(args, "--stamp"));
        if (id == 0)
        {
            Console.Error.WriteLine(error);
            return 3;
        }

        var cfg = Panz.Core.Llm.ModelConfig.Load(file);
        if (!cfg.IsReady)
        {
            Console.Error.WriteLine($"模型未配置：{modelFile}");
            return 3;
        }

        // 只 build 一次：它内部会把整份快照导出再解析，连调两次就是白烧两遍
        var digest = Panz.Core.Store.SummaryDigest.Build(store, id, CompareIdArg(args), out var baseline);
        Console.Error.WriteLine($"快照 #{id} {startedAt}：材料 {digest.Length} 字符，"
                                + $"基线 {(baseline > 0 ? "#" + baseline : "无")}，模型 {cfg.Model}");
        var result = Panz.Core.Llm.SummaryWriter.RunAsync(digest, cfg, CancellationToken.None)
            .GetAwaiter().GetResult();

        if (!result.Ok)
        {
            Console.Error.WriteLine("生成失败：" + result.Error);
            return 4;
        }

        // 概述文件按「当前快照 id _ 对比快照 id」命名（新口径），基线由 digest 自己解析出来。
        var interval = Panz.Core.Store.SummaryDigest.IntervalOf(digest);
        var payload = Panz.Core.Store.SummaryStore.Payload(
            result.Markdown, cfg.Model, DateTimeOffset.Now, interval.FromT, interval.ToT);
        var name = Panz.Core.Store.SummaryStore.NameOf(id, baseline);
        Panz.Core.Store.SummaryStore.Save(vol, name, payload);

        Console.WriteLine(result.Markdown);
        Console.Error.WriteLine();
        Console.Error.WriteLine($"已写入 {Panz.Core.Store.SummaryStore.PathOf(vol, name)}"
                                + $"（{result.Markdown.Length} 字，token {result.PromptTokens}+{result.CompletionTokens}）");
        return 0;
    }

    /// <summary>
    /// 按卷 + stamp 找 done 快照；参数是纯数字时按**快照 id** 找（界面里的历史快照就是这个标识）；
    /// 都不给就取最新一份。
    ///
    /// stamp 是分钟级标签，同一分钟扫两次会重名 —— 所以按 stamp 找时取**最后一份**。
    /// 以前取第一份，点下拉里第二行拿到的是第一行的数据。
    /// </summary>
    private static (long Id, string StartedAt, string Error) FindSnapshot(Store store, string vol, string? stamp)
    {
        var root = vol + ":" + (char)92;
        var rows = store.ListDoneSnapshots(root);
        if (rows.Count == 0)
            return (0, string.Empty, $"{vol} 盘还没有扫描数据");

        if (string.IsNullOrWhiteSpace(stamp))
        {
            var last = rows[^1];
            return (last.Id, last.StartedAt, string.Empty);
        }

        if (long.TryParse(stamp, out var byId))
        {
            var hit = rows.FirstOrDefault(r => r.Id == byId);
            return hit.Id > 0
                ? (hit.Id, hit.StartedAt, string.Empty)
                : (0, string.Empty, $"找不到快照 #{byId}（{vol} 盘共 {rows.Count} 份）");
        }

        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (Panz.Core.Store.DashboardExport.StampOf(rows[i].StartedAt) != stamp) continue;
            return (rows[i].Id, rows[i].StartedAt, string.Empty);
        }

        return (0, string.Empty, $"找不到快照 {stamp}（{vol} 盘共 {rows.Count} 份，用 --stamp 指定）");
    }

    private static int ReviewCommand(string[] args)
    {
        var sub = args.Length > 1 ? args[1] : string.Empty;
        return sub switch
        {
            "spec" => ReviewSpec(args),
            "prompt" => ReviewPromptDump(args),
            "call" => ReviewCall(args),
            "selftest" => ReviewSelfTest(args),
            "llm" => ReviewLlm(args),
            _ => Unknown("review " + sub),
        };
    }

    /// <summary>
    /// 模型配置。<c>model.json</c> 在 <c>%USERPROFILE%\.panz\</c>，**key 不回显**
    /// （<c>model show</c> 只打前 6 位 + 长度，够确认是哪一把）。
    /// </summary>
    private static int ModelCommand(string[] args)
    {
        var sub = args.Length > 1 ? args[1] : string.Empty;
        var path = OptionValue(args, "--file");

        switch (sub)
        {
            case "show":
            {
                var cfg = Panz.Core.Llm.ModelConfig.Load(path);
                Console.WriteLine($"file    = {path ?? Panz.Core.Llm.ModelConfig.DefaultPath}");
                Console.WriteLine($"baseUrl = {(cfg.BaseUrl.Length > 0 ? cfg.BaseUrl : "(空)")}");
                Console.WriteLine($"model   = {(cfg.Model.Length > 0 ? cfg.Model : "(空)")}");
                Console.WriteLine($"apiKey  = {Mask(cfg.ApiKey)}");
                Console.WriteLine($"ready   = {(cfg.IsReady ? "是" : "否")}");
                return 0;
            }

            case "set":
            {
                var cfg = Panz.Core.Llm.ModelConfig.Load(path);
                if (OptionValue(args, "--base-url") is { } baseUrl) cfg.BaseUrl = baseUrl;
                if (OptionValue(args, "--model") is { } model) cfg.Model = model;
                if (OptionValue(args, "--api-key") is { } key) cfg.ApiKey = key;
                cfg.Save(path);
                Console.WriteLine($"已写入 {path ?? Panz.Core.Llm.ModelConfig.DefaultPath}（{cfg.Describe()}）");
                return 0;
            }

            case "test":
            {
                var cfg = Panz.Core.Llm.ModelConfig.Load(path);
                if (!cfg.IsReady)
                {
                    Console.Error.WriteLine("未配置完整：先 model set --base-url/--model/--api-key");
                    return 2;
                }

                var client = new Panz.Core.Llm.LlmClient(cfg);
                var ping = client.PingAsync(CancellationToken.None).GetAwaiter().GetResult();
                Console.WriteLine((ping.Ok ? "连通：" : "失败：") + ping.Message);
                return ping.Ok ? 0 : 4;
            }

            default:
                Console.Error.WriteLine("usage: panzcli model show|set|test [--file <model.json>]"
                                        + " [--base-url <url>] [--model <name>] [--api-key <key>]");
                return 1;
        }
    }

    private static string Mask(string key)
        => key.Length == 0 ? "(未配置)" : key[..Math.Min(6, key.Length)] + "…（" + key.Length + " 字符）";

    /// <summary>
    /// 端到端跑一条：模型 → 工具 → 结论。没配模型直接说清楚。
    /// </summary>
    private static int ReviewLlm(string[] args)
    {
        var pendingPath = OptionValue(args, "--pending");
        if (pendingPath is null)
        {
            Console.Error.WriteLine("usage: panzcli review llm --pending <path> [--db <panz.db>]");
            return 1;
        }

        var cfg = Panz.Core.Llm.ModelConfig.Load(OptionValue(args, "--file"));
        if (!cfg.IsReady)
        {
            Console.Error.WriteLine("模型未配置。先跑：panzcli model set --base-url ... --model ... --api-key ...");
            return 2;
        }

        var db = OptionValue(args, "--db") ?? DefaultDb();
        using var store = Store.Open(db);

        // 命令行传进来的路径可能被 shell 改写过（实测 MSYS 会把 C:// 折成 C://），
        // 先归一化再比 —— 归一化本身也负责把 / 转回 \。
        var wanted = Panz.Core.Llm.PathGuard.Normalize(pendingPath) ?? pendingPath;
        var item = store.ReadPendingAll()
            .FirstOrDefault(r => string.Equals(r.Path, wanted, StringComparison.OrdinalIgnoreCase));
        // FirstOrDefault 在 record struct 上给的是 default，Path 是 null 不是空串 ——
        // 直接 .Length 会 NRE（实测踩了一次）
        if (string.IsNullOrEmpty(item.Path))
        {
            Console.Error.WriteLine($"待复核里没有这条：{pendingPath}");
            return 3;
        }

        var root = item.Path[..2] + (char)92;
        var snaps = store.ListDoneSnapshots(root);
        var snapshotId = snaps.Count > 0 ? snaps[^1].Id : 0;

        var tools = new Panz.Core.Llm.ReviewTools(store, snapshotId, item.Path);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var outcome = Panz.Core.Llm.ReviewRunner
            .RunAsync(tools, item, cfg, CancellationToken.None, line => Console.WriteLine("  " + line))
            .GetAwaiter().GetResult();
        watch.Stop();

        Console.WriteLine();
        Console.WriteLine($"耗时 {watch.ElapsedMilliseconds} ms，{outcome.Rounds} 轮，"
                          + $"token {outcome.PromptTokens}+{outcome.CompletionTokens}");
        if (!outcome.Ok)
        {
            Console.Error.WriteLine("失败：" + outcome.Error);
            return 4;
        }

        Console.WriteLine(outcome.HasDecision ? "结论 " + outcome.DecisionJson : "结论 —（模型没下结论）");
        if (outcome.FinalText.Length > 0)
            Console.WriteLine("模型说：" + outcome.FinalText);
        return outcome.HasDecision ? 0 : 5;
    }

    /// <summary>
    /// 打印系统提示词（有 %LOCALAPPDATA%\Winshir\Panz\review_prompt.md 时打那一份）。
    /// 预算数字仍是从常量注入的，这里能看到注入后的结果 —— 排查「模型说 8 次」这类不一致时，
    /// 第一步就是看它收到的原文。
    ///
    /// **类别清单不在这份里**：它挂在用户消息末尾（系统提示词要当固定前缀命中上游缓存），
    /// 所以下面单独打一遍，别让人以为类别丢了。
    ///
    /// <c>--db</c> 指定读哪个库的类别表，不传就用正式库。
    /// </summary>
    private static int ReviewPromptDump(string[] args)
    {
        var (cats, source) = CategoriesForReview(args);
        var text = Panz.Core.Llm.ReviewPrompt.System(cats);
        var overridePath = Panz.Core.Llm.ReviewPrompt.OverridePath;
        Console.WriteLine(File.Exists(overridePath)
            ? $"（来自覆盖文件 {overridePath}，{text.Length} 字）"
            : $"（内置，{text.Length} 字）");
        Console.WriteLine($"（大类 {cats.Count} 个，来自{source}；清单在用户消息末尾，不在本提示词里）");
        Console.WriteLine();
        Console.WriteLine(text);
        Console.WriteLine();
        Console.WriteLine("—— 用户消息末尾附带的类别清单 ——");
        Console.WriteLine(string.Join(" / ", cats));
        return 0;
    }

    private static int ReviewSpec(string[] args)
    {
        var (cats, source) = CategoriesForReview(args);
        // 来源写 stderr：stdout 只留 JSON，`review spec | jq` 才不会被这行污染。
        Console.Error.WriteLine($"（大类 {cats.Count} 个，来自{source}）");
        Console.WriteLine(Panz.Core.Llm.ReviewToolSpecs.ToOpenAiToolsJson(cats));
        return 0;
    }

    /// <summary>
    /// <c>review spec</c> / <c>review prompt</c> 该用哪张类别表。
    ///
    /// **必须读库**，不能读 <c>AppMapSeed.DefaultCategories</c>：那只是首次建库的种子，
    /// 用户在分类页增删改名之后，种子表和真实表就对不上了。
    /// 库不在 / 读失败才退回种子，并把原因带出去 —— 让人知道这份输出不代表真实请求。
    /// </summary>
    private static (IReadOnlyList<string> Cats, string Source) CategoriesForReview(string[] args)
    {
        var db = OptionValue(args, "--db") ?? DefaultDb();
        try
        {
            if (!File.Exists(db))
                return (Panz.Core.Rules.AppMapSeed.DefaultCategories, $"种子表（库不存在：{db}）");

            using var store = Panz.Core.Store.Store.Open(db);
            var cats = store.ReadAppMapCategories();
            return cats.Count > 0
                ? (cats, $"库 {db}")
                : (Panz.Core.Rules.AppMapSeed.DefaultCategories, $"种子表（{db} 的类别表是空的）");
        }
        catch (Exception ex)
        {
            return (Panz.Core.Rules.AppMapSeed.DefaultCategories, $"种子表（读 {db} 失败：{ex.Message}）");
        }
    }

    /// <summary>
    /// 跑一场取证会话。
    ///   panzcli review call --pending "c:\x" --calls '[{"tool":"path_facts","args":{"path":"c:\x"}}]'
    /// <c>--persist</c> 时把审计写进 <c>review_calls</c>（需要 <c>--db</c>，默认正式库）。
    /// </summary>
    private static int ReviewCall(string[] args)
    {
        var pending = OptionValue(args, "--pending");
        var callsJson = OptionValue(args, "--calls");
        var callsFile = OptionValue(args, "--calls-file");
        if (callsJson is null && callsFile is not null && File.Exists(callsFile))
            callsJson = File.ReadAllText(callsFile);

        if (pending is null || callsJson is null)
        {
            Console.Error.WriteLine(
                "usage: panzcli review call --pending <path> (--calls '<json array>' | --calls-file <file>)"
                + " [--db <panz.db>] [--persist]");
            return 1;
        }

        var db = OptionValue(args, "--db") ?? DefaultDb();
        using var store = Store.Open(db);

        var root = pending[..2] + (char)92;
        var snaps = store.ListDoneSnapshots(root);
        if (snaps.Count == 0)
        {
            Console.Error.WriteLine($"该卷还没有快照：{root}");
            return 2;
        }

        var snapshotId = snaps[^1].Id;
        var tools = new Panz.Core.Llm.ReviewTools(store, snapshotId, pending);

        using var doc = System.Text.Json.JsonDocument.Parse(callsJson);
        if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            Console.Error.WriteLine("--calls 必须是 JSON 数组");
            return 1;
        }

        foreach (var call in doc.RootElement.EnumerateArray())
        {
            var tool = call.TryGetProperty("tool", out var t) ? t.GetString() ?? "" : "";
            var argText = call.TryGetProperty("args", out var a) ? a.GetRawText() : "{}";
            var reply = tools.Call(tool, argText);
            Console.WriteLine($"[{reply.Ok switch { true => "ok", false => "err" }}] {tool} {reply.Bytes} B {reply.Ms} ms");
            Console.WriteLine("  " + reply.Json);
        }

        Console.WriteLine();
        Console.WriteLine($"取证次数 {tools.EvidenceCalls}/{Panz.Core.Llm.ReviewTools.MaxEvidenceCalls}，审计 {tools.Audit.Count} 条");
        if (tools.DecisionJson is { } decision)
            Console.WriteLine("结论 " + decision);
        else
            Console.WriteLine("结论 —（本轮没有调 decide）");

        if (args.Contains("--persist", StringComparer.OrdinalIgnoreCase))
        {
            var session = DateTimeOffset.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N")[..6];
            store.AppendReviewCalls(session, tools.Audit.Select(r =>
                (r.Seq, r.Tool, r.Args, r.Ok, r.Bytes, r.Ms, r.Note)));
            Console.WriteLine($"审计已落库 session={session}");
        }

        return tools.DecisionJson is null ? 3 : 0;
    }

    /// <summary>
    /// 工具层自检。**在真实库上跑，用最上面那条待复核做样本** —— 空目录里测不出东西。
    /// 覆盖：正常取证 / 越界拒绝 / 未知工具 / 预算耗尽 / 结论校验。
    /// </summary>
    private static int ReviewSelfTest(string[] args)
    {
        var db = OptionValue(args, "--db") ?? DefaultDb();
        using var store = Store.Open(db);

        var failures = 0;
        void Check(string name, bool ok, string detail)
        {
            Console.WriteLine($"  {(ok ? "OK  " : "FAIL")} {name} — {detail}");
            if (!ok) failures++;
        }

        // 不依赖待复核数据的检查放最前：空库也能跑得到，别让它随「还没扫过盘」一起被跳过。
        var sys = Panz.Core.Llm.ReviewPrompt.Builtin;

        // 系统提示词要能当**固定前缀**用：不许掺类别清单。类别随用户增删分类而变，
        // 掺进 system 会让上游的上下文缓存整段失效（DeepSeek 命中与未命中差 50 倍）。
        // 类别挂在用户消息末尾 —— 见 ReviewRunner.UserPrompt。
        Check("系统提示词不含类别占位符",
            !sys.Contains("%CATS%", StringComparison.Ordinal)
            && !sys.Contains("%CATCOUNT%", StringComparison.Ordinal),
            "类别清单应在用户消息里");

        // 提示词里的预算数字必须跟常量一致。曾经写死「每轮最多 8 次」：常量改成 3/12
        // 之后提示词没跟着变，模型在推理里原样复述了那个过期数字，按错的额度规划取证（2026-11-01 实测）。
        Check("提示词预算与常量一致",
            sys.Contains("最多 " + Panz.Core.Llm.ReviewTools.MaxCallsPerRound + " 次", StringComparison.Ordinal)
            && sys.Contains("最多 " + Panz.Core.Llm.ReviewTools.MaxEvidenceCalls + " 次", StringComparison.Ordinal)
            && !sys.Contains("%ROUND%", StringComparison.Ordinal)
            && !sys.Contains("%TOTAL%", StringComparison.Ordinal),
            $"round={Panz.Core.Llm.ReviewTools.MaxCallsPerRound} total={Panz.Core.Llm.ReviewTools.MaxEvidenceCalls}");

        // 每轮的额度播报：一次请求就是一轮，模型发出调用后本轮就结束了，
        // 工具返回里的余额只能是上一轮的残留值 —— 所以轮次 / 上限 / 余额必须在发请求前说一遍
        // （2026-11-24 实测模型拿残留值判定「额度归零」）。
        var header = Panz.Core.Llm.ReviewPrompt.RoundHeader(2, 6, 9);
        Check("轮次播报带常量",
            header.Contains("第 2 轮", StringComparison.Ordinal)
            && header.Contains("最多 6 轮", StringComparison.Ordinal)
            && header.Contains("可用取证 " + Panz.Core.Llm.ReviewTools.MaxCallsPerRound + " 次", StringComparison.Ordinal)
            && header.Contains("还剩 9 次", StringComparison.Ordinal)
            && sys.Contains("以那条为准", StringComparison.Ordinal),
            header.Replace('\n', ' ').Trim());

        var pending = store.ReadPendingAll();
        if (pending.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine("待复核为空，后续用例跳过（先扫一次盘）");
            return failures == 0 ? 0 : 1;
        }

        var sample = pending[0];
        var root = sample.Path[..2] + (char)92;
        var snaps = store.ListDoneSnapshots(root);
        var snapshotId = snaps.Count > 0 ? snaps[^1].Id : 0;

        Console.WriteLine($"样本 = {sample.Path}（{sample.Alloc / 1048576} MB）snapshot={snapshotId}");
        Console.WriteLine();

        var tools = new Panz.Core.Llm.ReviewTools(store, snapshotId, sample.Path);

        // **每一步前面都 BeginRound**：单轮只有 3 次，一路连着测下去会先撞上「本轮用完」，
        // 后面的越界 / 相对路径断言虽然还是 !Ok，但原因不对 —— 那种假绿只有断言里
        // 带上关键字才看得出来。

        // ① 待复核路径本身：必须允许
        tools.BeginRound();
        var facts = tools.Call("path_facts", "{\"path\":" + Q(sample.Path) + "}");
        Check("path_facts 自身路径", facts.Ok, facts.Json);

        // ①-1 返回体**不许**带额度字段。一次请求就是一轮，返回体只会在下一轮读到，
        //      写进去的余额必然过期 —— 额度只在每轮开头的播报里说（2026-11-24 定）。
        Check("返回体不带额度字段", !(facts.Json ?? "").Contains("_left", StringComparison.Ordinal), facts.Json ?? "");

        // ② 父目录：允许（判 wide 要看同级兄弟）
        tools.BeginRound();
        var parent = tools.Guard.Parent;
        var listParent = tools.Call("list_dir", "{\"path\":" + Q(parent) + ",\"limit\":5}");
        Check("list_dir 父目录", listParent.Ok, $"{listParent.Bytes} B");

        // ③ 越界：C:\Windows 不在范围内
        tools.BeginRound();
        var escape = tools.Call("list_dir", "{\"path\":\"c:\\\\windows\"}");
        Check("越界被拒", !escape.Ok && (escape.Error ?? "").Contains("超出取证范围"), escape.Error ?? "");

        // ④ 相对路径 / 含 .. 也要拒
        tools.BeginRound();
        var rel = tools.Call("list_dir", "{\"path\":\"..\\\\..\\\\etc\"}");
        Check("相对路径被拒", !rel.Ok && (rel.Error ?? "").Contains("不是绝对路径"), rel.Error ?? "");

        // ⑤ 未知工具
        tools.BeginRound();
        var unknown = tools.Call("format_disk", "{}");
        Check("未知工具被拒", !unknown.Ok && (unknown.Error ?? "").Contains("未知工具"), unknown.Error ?? "");

        // ⑥ 单轮上限：一轮里第 4 次必须被拒，且原因得是「这一轮」而不是总预算
        tools.BeginRound();
        var r1 = tools.Call("path_facts", "{\"path\":" + Q(sample.Path) + "}");
        var r2 = tools.Call("path_facts", "{\"path\":" + Q(sample.Path) + "}");
        var r3 = tools.Call("path_facts", "{\"path\":" + Q(sample.Path) + "}");
        var r4 = tools.Call("path_facts", "{\"path\":" + Q(sample.Path) + "}");
        Check("单轮 3 次后拒绝",
            r1.Ok && r2.Ok && r3.Ok && !r4.Ok && (r4.Error ?? "").Contains("这一轮"),
            $"{r1.Ok}/{r2.Ok}/{r3.Ok}/{r4.Ok}，{r4.Error}");

        // ⑦ 总上限：换轮继续花，直到 12 次用光
        var guard = 0;
        while (tools.RemainingCalls > 0 && guard++ < 40)
        {
            if (tools.RemainingInRound == 0) tools.BeginRound();
            tools.Call("path_facts", "{\"path\":" + Q(sample.Path) + "}");
        }
        var over = tools.Call("path_facts", "{\"path\":" + Q(sample.Path) + "}");
        Check("总预算耗尽后拒绝",
            !over.Ok && tools.EvidenceCalls == Panz.Core.Llm.ReviewTools.MaxEvidenceCalls
            && (over.Error ?? "").Contains("整条复核"),
            $"已用 {tools.EvidenceCalls} 次，{over.Error}");

        // ⑧ 收尾轮：轮次 / 额度用完之后补问的那一轮。
        //    它只给两个出口 —— decide（有结论）和 undecided（说清为什么没有）。
        var early = tools.Call("undecided", "{\"note\":\"还没查完就说定不了，应被拒\"}");
        Check("普通轮 undecided 被拒",
            !early.Ok && (early.Error ?? "").Contains("收尾轮"), early.Error ?? "");

        tools.BeginFinalRound();

        // 收尾轮不许再取证：请求体那边已经不发这六个工具，这里防的是模型凭记忆硬调
        var noMore = tools.Call("path_facts", "{\"path\":" + Q(sample.Path) + "}");
        Check("收尾轮取证被拒",
            !noMore.Ok && (noMore.Error ?? "").Contains("收尾轮"), noMore.Error ?? "");

        // 「定不了」必须写清查了什么 —— 只说一句「证据不足」等于没留东西
        var thin = tools.Call("undecided", "{\"note\":\"短\"}");
        Check("undecided 缺说明被拒", !thin.Ok, thin.Error ?? "");

        var giveUp = tools.Call("undecided",
            "{\"note\":\"查过 path_facts / list_dir / exe_meta：没有可读 exe、无卸载项，形态定不了\"}");
        Check("undecided 被接受",
            giveUp.Ok && (tools.UndecidedNote ?? "").Length > 8,
            $"{giveUp.Json} note={(tools.UndecidedNote ?? "").Length} 字");

        // ⑨ 结论：先验一个非法的（cat 不存在的类），再验一个合法的
        var bad = tools.Call("decide", "{\"form\":\"app\",\"app\":\"X\",\"cat\":\"不存在的类\",\"note\":\"随便写的\"}");
        Check("非法 cat 被拒", !bad.Ok, bad.Error ?? "");

        var noApp = tools.Call("decide", "{\"form\":\"app\",\"note\":\"缺应用名\"}");
        Check("form=app 缺 app 被拒", !noApp.Ok, noApp.Error ?? "");

        var wideWithApp = tools.Call("decide", "{\"form\":\"wide\",\"app\":\"X\",\"note\":\"wide 不该挂名字\"}");
        Check("wide 挂 app 被拒", !wideWithApp.Ok, wideWithApp.Error ?? "");

        // catonly 是 PS 版的遗留，客户端规则表没有它 —— 必须当面拒掉，
        // 否则它会进草稿，保存时以「形态不认识」把整批改动一起打回。
        var catOnly = tools.Call("decide",
            "{\"form\":\"catonly\",\"cat\":\"系统组件\",\"note\":\"杂项但想指定类别\"}");
        Check("catonly 被拒", !catOnly.Ok, catOnly.Error ?? "");

        // 杂项不能带类别：AppMap 会把 cat 丢掉并降级成「无主」，不如当场说清
        var nonAppCat = tools.Call("decide",
            "{\"form\":\"nonapp\",\"cat\":\"系统组件\",\"note\":\"杂项却指定了类别\"}");
        Check("nonapp 带类别被拒", !nonAppCat.Ok, nonAppCat.Error ?? "");

        var good = tools.Call("decide",
            "{\"form\":\"wide\",\"note\":\"自检写入，仅验证校验逻辑\"}");
        Check("合法结论通过", good.Ok, good.Json);

        var again = tools.Call("decide",
            "{\"form\":\"nonapp\",\"note\":\"第二次结论应被拒\"}");
        Check("一轮只允许一个结论", !again.Ok, again.Error ?? "");

        Console.WriteLine();
        Console.WriteLine($"审计 {tools.Audit.Count} 条，全部 ok=0 的调用都带原因：");
        foreach (var row in tools.Audit.Where(r => !r.Ok))
            Console.WriteLine($"  #{row.Seq} {row.Tool} → {row.Note}");

        Console.WriteLine(failures == 0 ? "review selftest: 全部通过" : $"review selftest: {failures} 项失败");
        return failures == 0 ? 0 : 1;
    }

    private static string Q(string value) => "\"" + Panz.Core.Evidence.EvidenceFiles.Escape(value) + "\"";

    /// <summary>正式库位置。<c>--db</c> 没给时用它。</summary>
    private static string DefaultDb() => AppPaths.Db;

    /// <summary>
    /// 单测卷影取值（<c>Win32_ShadowStorage</c>）。**必须提权跑**，否则只会得到「未知」——
    /// 那本身也是一条判据：fail-closed 才是对的，不能把「没权限」当成「没有卷影」。
    /// </summary>
    private static int VolumeShadowCommand(string[] args)
    {
        if (args.Contains("--selftest", StringComparer.OrdinalIgnoreCase))
            return VolumeShadowSelfTest();

        var root = OptionValue(args, "--root") ?? "C:" + (char)92;
        if (!root.EndsWith((char)92)) root += (char)92;

        var trace = args.Contains("--trace", StringComparer.OrdinalIgnoreCase) ? new List<string>() : null;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var info = Panz.Core.Scan.VolumeShadow.Measure(root, trace);
        watch.Stop();

        if (trace is not null)
        {
            foreach (var line in trace) Console.WriteLine("  " + line);
        }

        if (!info.IsKnown)
        {
            Console.WriteLine($"vss {root} = 未知（未提权 / VSS 不可用）"
                              + $"  备份点 {(info.Count >= 0 ? info.Count + " 个" : "未知")}"
                              + $"  {watch.ElapsedMilliseconds} ms");
            return 2;
        }

        Console.WriteLine($"vss {root} = {info.Used:N0} B ({info.Used / 1048576.0:F1} MB)"
                          + $" 上限 {info.Max:N0} B  备份点 {info.Count} 个  {watch.ElapsedMilliseconds} ms");
        return 0;
    }

    /// <summary>
    /// 注入逻辑的自检（不需要提权、不碰 WMI）。三种情形各验一遍：
    /// 树里没有 SVI / 树里有 SVI / 采不到（-1）。
    /// </summary>
    private static int VolumeShadowSelfTest()
    {
        var root = "C:" + (char)92;
        var failures = 0;

        void Check(string name, bool ok, string detail)
        {
            Console.WriteLine($"  {(ok ? "OK  " : "FAIL")} {name} — {detail}");
            if (!ok) failures++;
        }

        // ① 树里没有 SVI：补一条，卷根同步加上
        var dirs = new List<Panz.Core.Scan.DirRec>
        {
            new() { Path = root, Alloc = 100, Size = 100 },
            new() { Path = root + "Windows", Alloc = 100, Size = 100 },
        };
        var added = Panz.Core.Scan.VolumeShadow.Inject(dirs, root, 1000);
        var svi = dirs.Find(d => d.Path.EndsWith("System Volume Information", StringComparison.OrdinalIgnoreCase));
        Check("补一条 SVI", added == 1 && svi.Path.Length > 0 && svi.Alloc == 1000, $"added={added} svi.Alloc={svi.Alloc}");
        Check("卷根加上卷影", dirs[0].Alloc == 1100, $"root.Alloc={dirs[0].Alloc}（期望 1100）");

        // ② 树里已有 SVI（管理员能列出目录，但里面只有几 MB 元数据）：覆盖 + 差额补给卷根
        var dirs2 = new List<Panz.Core.Scan.DirRec>
        {
            new() { Path = root, Alloc = 105, Size = 105 },
            new() { Path = root + "Windows", Alloc = 100, Size = 100 },
            new() { Path = root + "System Volume Information", Alloc = 5, Size = 5, Denied = true },
        };
        var overwritten = Panz.Core.Scan.VolumeShadow.Inject(dirs2, root, 1000);
        var svi2 = dirs2.Find(d => d.Path.EndsWith("System Volume Information", StringComparison.OrdinalIgnoreCase));
        Check("覆盖已有 SVI", overwritten == 1 && svi2.Alloc == 1000, $"Alloc={svi2.Alloc}");
        Check("差额补给卷根", dirs2[0].Alloc == 1100, $"root.Alloc={dirs2[0].Alloc}（期望 1100）");
        Check("覆盖时清掉 Denied", !svi2.Denied && !svi2.SelfDenied,
            $"Denied={svi2.Denied} SelfDenied={svi2.SelfDenied}（占用已由 VSS 覆盖，再标无权限会让「N 个读不到的目录」虚高）");

        // ③ 采不到（-1）：一条都不许改。**这棵树里必须带上 SVI** ——
        //    普通权限拿不到 VSS，这个目录的大小是真的未知，得继续算进「隐藏的目录」，
        //    所以 Denied / SelfDenied 一个都不许清（2026-11-18 用户指出的边界）。
        var dirs3 = new List<Panz.Core.Scan.DirRec>
        {
            new() { Path = root, Alloc = 100, Size = 100 },
            new()
            {
                Path = root + "System Volume Information", Alloc = 0, Size = 0,
                Denied = true, SelfDenied = true,
            },
        };
        var untouched = Panz.Core.Scan.VolumeShadow.Inject(dirs3, root, -1);
        var svi3 = dirs3.Find(d => d.Path.EndsWith("System Volume Information", StringComparison.OrdinalIgnoreCase));
        Check("采不到不注入，SVI 仍算无权限",
            untouched == 0 && dirs3.Count == 2 && dirs3[0].Alloc == 100 && svi3.Denied && svi3.SelfDenied,
            $"count={dirs3.Count} root.Alloc={dirs3[0].Alloc} Denied={svi3.Denied} SelfDenied={svi3.SelfDenied}");

        // ⑤ SVI 清了 Denied 之后，父链上因它传染的标记要一起撤
        {
            var d5 = new List<Panz.Core.Scan.DirRec>
            {
                new() { Path = root, Alloc = 100, Size = 100, Denied = true },
                new() { Path = root + "Windows", Alloc = 50, Size = 50, ParentPath = root },
                new()
                {
                    Path = root + "System Volume Information", Alloc = 0, Size = 0,
                    Denied = true, SelfDenied = true, ParentPath = root,
                },
            };
            Panz.Core.Scan.VolumeShadow.Inject(d5, root, 1000);
            var svi5 = d5.Find(d => d.Path.EndsWith("System Volume Information", StringComparison.OrdinalIgnoreCase));
            // 现在正常流程里扫描端根本不会给它标 denied（ScanRequest.SviCoveredByVss），
            // 这里的清理只是给没提前告知的调用方兜底 —— **只清它自己，不动祖先**。
            Check("SVI 的标记只清自己，不碰祖先",
                !svi5.Denied && d5[0].Denied,
                $"svi.Denied={svi5.Denied} root.Denied={d5[0].Denied}（祖先不归它管）");

            // 同一层还有别的禁区时，根的标记必须保留
            var d6 = new List<Panz.Core.Scan.DirRec>
            {
                new() { Path = root, Alloc = 100, Size = 100, Denied = true },
                new()
                {
                    Path = root + "System Volume Information", Alloc = 0, Size = 0,
                    Denied = true, SelfDenied = true, ParentPath = root,
                },
                new()
                {
                    Path = root + "Locked", Alloc = 0, Size = 0,
                    Denied = true, SelfDenied = true, ParentPath = root,
                },
            };
            Panz.Core.Scan.VolumeShadow.Inject(d6, root, 1000);
            Check("别处还有禁区时祖先保留标记", d6[0].Denied,
                $"root.Denied={d6[0].Denied}（Locked 还在）");
        }

        // ④ WMI 引用属性的转义：反斜杠在 WQL 对象路径里是翻倍的，按原样比对永远匹配不到
        var bs = ((char)92).ToString();
        var guid = "{dfde6931-9d1f-4854-88b6-e621138c1757}";
        var realPath = bs + bs + "?" + bs + "Volume" + guid + bs;
        var escaped = realPath.Replace(bs, bs + bs);
        var rawRef = "Win32_Volume.DeviceID=\"" + escaped + "\"";
        Check("转义后的引用也能匹配", Panz.Core.Scan.VolumeShadow.MatchesVolume(rawRef, realPath), rawRef);
        Check("别的卷不误命中",
            !Panz.Core.Scan.VolumeShadow.MatchesVolume(rawRef.Replace(guid, "{00000000-0000-0000-0000-000000000000}"), realPath),
            "换一个 GUID 应返回 false");

        Console.WriteLine(failures == 0 ? "vss selftest: 全部通过" : $"vss selftest: {failures} 项失败");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// 跑一遍 pending 的确定性推导。输出与 PS 版 <c>derived/candidates.json</c> 同口径，
    /// 按 Rule 分组与基线比对 —— 每移植一层就能验一层。
    /// </summary>
    private static int Derive(string[] args)
    {
        var pendingPath = OptionValue(args, "--pending");
        if (pendingPath is null)
        {
            Console.Error.WriteLine("usage: panzcli derive --pending <pending.json>");
            return 1;
        }

        var pending = PendingDocument.Load(Path.GetFullPath(pendingPath));
        Console.WriteLine($"pending = {pending.Count}  ({Path.GetFullPath(pendingPath)})");
        Console.WriteLine($"tables  = aliases {RuleTables.AliasCount} / category groups {RuleTables.GroupCount}"
                          + $"  [来源 {RuleTables.Source} / 版本 {RuleTables.Pkg}]");

        // 类别组名跟内置类别对不上时，这一组关键词全部退化成「其他」——
        // 打出来，别让人靠猜为什么某个应用判不出类别。
        foreach (var warning in RuleTables.Warnings)
            Console.WriteLine($"warning = {warning}");

        // 数据目录画像的警告在指纹库那边（它已经挪过去了）：类别写错 / 正则写错 / 整段缺失
        foreach (var warning in Fingerprints.Shared.DataDirWarnings)
            Console.WriteLine($"warning = {warning}");

        var appMapPath = OptionValue(args, "--appmap");
        var evidenceDir = OptionValue(args, "--evidence");

        // P1（免 IO 阶段）判子目录要用整棵目录树。线上是扫描写进 dirs 表的，
        // 离线跑这里从指定库读同一份 —— 不给就只跑原有六层，P1 不参与。
        // 无参 = 每个卷根最新完成快照的并集，已卸载目录不进树（dirs 表只追加，全表 JOIN 会带上）。
        var treeDb = OptionValue(args, "--tree-from");
        Dictionary<string, IReadOnlyList<string>>? dirTree = null;
        if (treeDb is not null)
        {
            using var store = Panz.Core.Store.Store.Open(Path.GetFullPath(treeDb));
            dirTree = store.ReadDirTree();
            Console.WriteLine($"dirTree = {dirTree.Count} 个父目录");
        }

        var map = appMapPath is null ? null : AppMap.Load(Path.GetFullPath(appMapPath));
        var matcher = map is null ? null : new ExistingAppMatcher(map.DeclaredAppNames);
        var evidence = evidenceDir is null ? null : EvidenceIndex.Load(Path.GetFullPath(evidenceDir));

        if (map is not null)
            Console.WriteLine($"appmap  = {map.DeclaredAppNames.Count} apps, matcher keys {matcher!.IndexedKeys}");
        if (evidence is not null)
            Console.WriteLine($"evidence= install-locations {evidence.LocExact.Count} / appx {evidence.AppxByPkg.Count} / shortcuts {evidence.Shortcuts.Count}");

        // 跨轮复用的对照实验：--prewarm 先拿另一份 pending 跑一轮，共享同一个缓存，
        // 然后跑主列表。第二轮的预算消耗应显著低于单独跑（上一轮扫过的子目录已缓存）。
        var cache = new DeriveCache();
        var prewarmPath = OptionValue(args, "--prewarm");
        if (prewarmPath is not null)
        {
            var warm = PendingDocument.Load(Path.GetFullPath(prewarmPath));
            var w = Deriver.Run(warm, map, matcher, evidence, cache: cache);
            Console.WriteLine($"prewarm = {warm.Count} 条  预算 {w.BudgetUsed}  缓存 {cache.ScannedCount}");
        }

        var result = Deriver.Run(pending, map, matcher, evidence, cache: cache, dirTree: dirTree);

        Console.WriteLine($"budget  = 本轮 {result.BudgetUsed} / 上限 {result.BudgetLimit} 次扫描  累计缓存 {cache.ScannedCount}");
        Console.WriteLine($"candidates = {result.Candidates.Count}   blocked = {result.Blocked.Count}   skipped = {result.Skipped.Count}");
        Console.WriteLine();
        Console.WriteLine("path\tkind\tapp\tcat\tconf\trule\teval");

        foreach (var c in result.Candidates.OrderBy(c => c.Path, StringComparer.Ordinal))
            Console.WriteLine($"{c.Path}\t{c.Kind}\t{c.App}\t{c.Category}\t{c.Confidence}\t{c.Rule}\t{c.Note}");

        if (result.Blocked.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("# blocked");
            foreach (var b in result.Blocked.OrderBy(b => b.Path, StringComparer.Ordinal))
                Console.WriteLine($"{b.Path}\t{b.Reason}");
        }

        Console.WriteLine();
        Console.WriteLine("# skipped");

        foreach (var s in result.Skipped.GroupBy(s => s.Reason).OrderByDescending(g => g.Count()))
            Console.WriteLine($"{s.Count()}\t{s.Key}");

        return 0;
    }

    /// <summary>
    /// 名字归一化回归：一行输入一个产品名，输出归一化后的键。
    /// 与 PS 侧 <c>ConvertTo-DwNameKey</c> 的结果逐行比对 —— 键一变，别名表的匹配全变。
    /// </summary>
    private static int NameKeyDump(string[] args)
    {
        var from = OptionValue(args, "--from-file");
        if (from is null)
        {
            Console.Error.WriteLine("usage: panzcli namekey --from-file <names.txt>");
            return 1;
        }

        foreach (var line in File.ReadLines(from))
            Console.WriteLine(NameKey.Normalize(line));

        return 0;
    }

    /// <summary>
    /// 存储层回归。子命令：
    ///   store self-test —— 内存库跑一遍完整读写闭环（建快照 → 写目录+指标 → 结束 → 增量读回 → 校验），
    ///                     顺带验「alloc == self_alloc + child_alloc」恒等式（不变量 5 的自检）。
    /// </summary>
    private static int StoreCommand(string[] args)
    {
        var sub = args.Length > 1 ? args[1] : string.Empty;
        return sub switch
        {
            "self-test" => StoreSelfTest(),
            "dump" => StoreDump(args),
            "dump-attribution" => StoreDumpAttribution(args),
            "dump-pending" => StoreDumpPending(args),
            "prune" => StorePrune(args),
            _ => Unknown("store " + sub),
        };
    }

    /// <summary>
    /// 裁到只剩最新 N 份 done 快照。给「清理一批脏历史」这种一次性维护用 ——
    /// 界面上只有设置里的上限会自动裁，而按 ID 定点清掉某几份得走这里。
    /// </summary>
    private static int StorePrune(string[] args)
    {
        var dbPath = OptionValue(args, "--db");
        var keepText = OptionValue(args, "--keep");
        if (dbPath is null || keepText is null || !int.TryParse(keepText, out var keep) || keep < 1)
        {
            Console.Error.WriteLine("usage: panzcli store prune --db <panz.db> --keep <n>");
            return 1;
        }

        using var store = Store.Open(Path.GetFullPath(dbPath));
        var before = store.ListDoneSnapshots().Count;
        var removed = store.PruneSnapshots(keep);
        var after = store.ListDoneSnapshots().Count;
        Console.WriteLine($"prune: {before} → {after}（删掉 {removed} 份，保留最新 {keep} 份）");

        // 概述在文件里，跟着快照一起清 —— 卷符从已有目录枚举，别写死。
        // 存活集合只放 id：文件名两段都得还在（`12_9.json` = 快照 12 / 基线 9），
        // 基线没了这份就看不成，算孤儿；第二段 `0`（没有基线）不算。
        // 老命名（stamp / 单个 id）取不出两段，一律算孤儿清掉。
        var orphans = 0;
        foreach (var vol in Panz.Core.Store.SummaryStore.Volumes())
        {
            var live = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in store.ListDoneSnapshots(vol + ":" + (char)92))
                live.Add(row.Id.ToString());
            orphans += Panz.Core.Store.SummaryStore.PruneOrphans(vol, live);
        }
        if (orphans > 0)
            Console.WriteLine($"孤儿概述：删掉 {orphans} 个");

        // 删行只进 free list，不 VACUUM 文件大小不会变 —— 别以为没删掉
        if (args.Contains("--vacuum", StringComparer.OrdinalIgnoreCase))
        {
            store.Vacuum();
            Console.WriteLine("vacuum: 已回收空闲页");
        }

        return 0;
    }

    /// <summary>
    /// 把库里的 pending_items 导出成 TSV，验证 derive 候选写回。
    /// </summary>
    private static int StoreDumpPending(string[] args)
    {
        var dbPath = OptionValue(args, "--db");
        if (dbPath is null)
        {
            Console.Error.WriteLine("usage: panzcli store dump-pending --db <panz.db> [--out <file>]");
            return 1;
        }

        using var store = Store.Open(Path.GetFullPath(dbPath));
        store.DumpPending(Console.Out);
        return 0;
    }

    /// <summary>
    /// 把库里的 dir_attribution 联表 dirs 导出成 TSV，验证归属写库。
    /// </summary>
    private static int StoreDumpAttribution(string[] args)
    {
        var dbPath = OptionValue(args, "--db");
        if (dbPath is null)
        {
            Console.Error.WriteLine("usage: panzcli store dump-attribution --db <panz.db> [--out <file>]");
            return 1;
        }

        using var store = Store.Open(Path.GetFullPath(dbPath));
        store.DumpAttribution(Console.Out);
        return 0;
    }

    private static int StoreSelfTest()
    {
        var failures = 0;

        void Check(bool condition, string label)
        {
            Console.WriteLine($"{(condition ? "OK  " : "FAIL")}  {label}");
            if (!condition) failures++;
        }

        using var store = Store.OpenInMemory();

        // 迁移已跑：schema_version 里最后一条的版本 == user_version。
        // 别写死版本号 —— 之前写的是 4，005/006/007 加完没人回来改，自测就一直红着。
        // 也别拿「行数」比：001~020 合并成一份 schema.sql 之后，空库只留一条基线记录，
        // 行数恒为 1 而版本号是 20（2026-11-09 合并时踩到）。
        using (var cmd = store.Connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA user_version";
            var uv = (long)cmd.ExecuteScalar()!;

            cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_version";
            var applied = (long)cmd.ExecuteScalar()!;

            Check(uv >= 4, $"迁移已应用（user_version = {uv}）");
            Check(applied == uv, $"schema_version 最后一条与应用版本一致（{applied} = {uv}）");
        }

        // 一棵三目录树：根 → 两个子目录
        var rootId = store.GetOrCreateDir(@"c:\", null, 0);
        var aId = store.GetOrCreateDir(@"c:\a", rootId, 1);
        var bId = store.GetOrCreateDir(@"c:\b", rootId, 1);

        // GetOrCreateDir 幂等：同路径返回同 id
        Check(store.GetOrCreateDir(@"c:\a", rootId, 1) == aId, "GetOrCreateDir 幂等");

        var snapshot = store.BeginSnapshot(@"c:\", "elevated", "ntquery", 16, "rev-1", """{"total":100}""");

        // 根：alloc 30 = self 10 + child 20（10 + 10）
        store.InsertMetrics(
        [
            new MetricRow(snapshot, rootId, 30, 0, 10, 3, 0, null, 2, 20),
            new MetricRow(snapshot, aId, 10, 0, 10, 1, 0, null, 0, 0),
            new MetricRow(snapshot, bId, 10, 0, 10, 1, 0, null, 0, 0),
        ]);

        store.InsertAttribution(snapshot, rootId, "Windows 系统组件", "系统组件", "app_cat", "rule");
        store.InsertAttribution(snapshot, aId, null, "无主", "nonapp", "rule");

        store.FinishSnapshot(snapshot, "done", 1200);

        Check(store.CountMetrics(snapshot) == 3, "dir_metrics 写入 3 行");

        // 增量读：watermark 语义
        var page1 = store.ReadMetrics(snapshot, afterRowId: 0, limit: 2);
        Check(page1.Count == 2, "watermark 读第一页 2 行");
        var page2 = store.ReadMetrics(snapshot, page1[^1].RowId, limit: 10);
        Check(page2.Count == 1, "watermark 读第二页 1 行（增量）");

        // 恒等式 alloc == self_alloc + child_alloc（根行）
        var rootRow = store.ReadMetrics(snapshot, 0, 100).First(r => r.Row.DirId == rootId).Row;
        Check(rootRow.Alloc == rootRow.SelfAlloc + (rootRow.ChildAlloc ?? 0), "恒等式 alloc == self_alloc + child_alloc");

        // FinishSnapshot 单向迁移：再推进一次应抛
        try
        {
            store.FinishSnapshot(snapshot, "failed", 0);
            Check(false, "running → 终态只能迁移一次（第二次应抛）");
        }
        catch (InvalidOperationException)
        {
            Check(true, "running → 终态只能迁移一次（第二次应抛）");
        }

        Console.WriteLine();
        Console.WriteLine(failures == 0 ? "RESULT: STORE_SELFTEST_OK" : $"RESULT: FAIL ({failures} 项)");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// 把库里的 dir_metrics 联表 dirs 导出成 TSV，供 cmp_snapshots.js 做「独立重推导」对账。
    /// </summary>
    private static int StoreDump(string[] args)
    {
        var dbPath = OptionValue(args, "--db");
        if (dbPath is null)
        {
            Console.Error.WriteLine("usage: panzcli store dump --db <panz.db> [--out <file>]");
            return 1;
        }

        using var store = Store.Open(Path.GetFullPath(dbPath));
        // --out 由 Main 的 ExtractOutPath 统一重定向（Console.Out 已指向目标文件），这里别再自己开一次文件。
        store.DumpMetrics(Console.Out);
        return 0;
    }

    /// <summary>
    /// 把 snapshots.ndjson 灌进新库（不变量 4：对原文件只读）。
    /// </summary>
    private static int Migrate(string[] args)
    {
        var from = OptionValue(args, "--from");
        var dbPath = OptionValue(args, "--db");
        if (from is null || dbPath is null)
        {
            Console.Error.WriteLine("usage: panzcli migrate --from <snapshots.ndjson> --db <out.db>");
            return 1;
        }

        var ndjsonPath = Path.GetFullPath(from);
        var outDb = Path.GetFullPath(dbPath);

        // 只读原文件：算一次大小 + mtime + 哈希，迁移后再算一次，证明没被动过。
        var beforeLen = new FileInfo(ndjsonPath).Length;
        var beforeMtime = File.GetLastWriteTimeUtc(ndjsonPath);
        var beforeHash = Sha256File(ndjsonPath);

        if (File.Exists(outDb))
        {
            Console.Error.WriteLine($"目标库已存在，拒绝覆盖：{outDb}（不变量 4 兜底：失败删新库重来，原 ndjson 从没被动过）");
            return 2;
        }

        using var store = Store.Open(outDb);
        var migrator = new NdjsonMigrator();
        var count = migrator.Migrate(store, ndjsonPath);

        var afterLen = new FileInfo(ndjsonPath).Length;
        var afterMtime = File.GetLastWriteTimeUtc(ndjsonPath);
        var afterHash = Sha256File(ndjsonPath);

        Console.WriteLine($"snapshots   = {count}");
        Console.WriteLine($"db          = {outDb}");
        Console.WriteLine($"ndjson 只读 = 大小 {beforeLen}=={afterLen} ({beforeLen == afterLen})  " +
                          $"mtime ({beforeMtime == afterMtime})  sha256 ({beforeHash == afterHash})");

        return 0;
    }

    /// <summary>
    /// 字节可逆导出（不变量 3）：把快照的原 ndjson 行原样吐出。
    /// </summary>
    private static int ExportNdjson(string[] args)
    {
        var dbPath = OptionValue(args, "--db");
        if (dbPath is null)
        {
            Console.Error.WriteLine("usage: panzcli export-ndjson --db <panz.db> [--snapshot <id>]");
            return 1;
        }

        using var store = Store.Open(Path.GetFullPath(dbPath));
        var snapshotId = OptionValue(args, "--snapshot");

        foreach (var (id, _, _, rawJson) in store.ListSnapshots())
        {
            if (snapshotId is not null && id.ToString() != snapshotId)
                continue;

            if (rawJson is null)
            {
                Console.Error.WriteLine($"snapshot {id} 没有 raw_json（非迁移写入），跳过");
                continue;
            }

            // 原文是 LF 行尾。不能用 WriteLine —— 它在 Windows 上补 CRLF，字节就对不上了。
            Console.Write(rawJson + "\n");
        }

        return 0;
    }

    /// <summary>
    /// 把导出的 ndjson 行灌回库（闭环）。每行一条完整快照记录。
    /// </summary>
    private static int ImportNdjson(string[] args)
    {
        var from = OptionValue(args, "--from");
        var dbPath = OptionValue(args, "--db");
        if (from is null || dbPath is null)
        {
            Console.Error.WriteLine("usage: panzcli import-ndjson --from <export.ndjson> --db <panz.db> [--create]");
            return 1;
        }

        var create = args.Contains("--create", StringComparer.Ordinal);
        var outDb = Path.GetFullPath(dbPath);
        if (!create && !File.Exists(outDb))
        {
            Console.Error.WriteLine($"目标库不存在（加 --create 新建）：{outDb}");
            return 2;
        }

        using var store = Store.Open(outDb);
        var migrator = new NdjsonMigrator();
        var count = 0;

        foreach (var line in File.ReadLines(from))
        {
            if (line.Length == 0)
                continue;
            migrator.ImportLine(store, line);
            count++;
        }

        Console.WriteLine($"imported = {count}  ->  {outDb}");
        return 0;
    }

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        var hash = System.Security.Cryptography.SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// build：把一份 dirs 表打标 + 派生 + 算 delta + 写库。
    /// 这是「采集 → 归属 → 存储」的粘合层，也是前端三视图的前置。
    /// </summary>
    private static int Build(string[] args)
    {
        var dirsPath = OptionValue(args, "--dirs");
        var mapPath = OptionValue(args, "--appmap");
        var dbPath = OptionValue(args, "--db");
        if (dirsPath is null || mapPath is null || dbPath is null)
        {
            Console.Error.WriteLine("usage: panzcli build --dirs <dirs.tsv> --appmap <appmap.json> --db <out.db> [--previous <prev.tsv> | --previous-db <db>] [--evidence <dir>] [--no-fingerprint]");
            return 1;
        }

        var outDb = Path.GetFullPath(dbPath);

        // --append：往现有库再加一份快照（A/B 要「同一台机器两次扫描」的形态时用）。
        // 默认仍然拒绝覆盖 —— 那条守卫防的是「手滑把正式库当输出路径」。
        var append = args.Contains("--append", StringComparer.OrdinalIgnoreCase);
        if (File.Exists(outDb) && !append)
        {
            Console.Error.WriteLine($"目标库已存在，拒绝覆盖：{outDb}（要追加一份快照用 --append）");
            return 2;
        }

        // 生产口径默认带指纹 —— App / Helper 扫描走的就是这个。给 A/B 留一条 --no-fingerprint。
        var noFingerprint = args.Contains("--no-fingerprint", StringComparer.OrdinalIgnoreCase);
        var map = AppMap.Load(Path.GetFullPath(mapPath),
            noFingerprint ? null : Panz.Core.Rules.Fingerprint.Fingerprints.Shared);
        Console.WriteLine($"fingerprints = {(noFingerprint ? "关（对照）" : "开")}");
        var dirs = ReadDirs(dirsPath);
        var previousPath = OptionValue(args, "--previous");
        var previousDb = OptionValue(args, "--previous-db");

        IReadOnlyList<DirRec>? previous = null;
        IReadOnlyDictionary<string, long>? previousAlloc = null;
        if (previousPath is not null)
        {
            previous = ReadDirs(previousPath);
        }
        else if (previousDb is not null)
        {
            // 从库读 previous（App 内扫描的同款路径）：latest 快照的 path → 去重占用
            using var prevStore = Store.Open(Path.GetFullPath(previousDb));
            var snapshots = prevStore.ListSnapshots();
            if (snapshots.Count > 0)
                previousAlloc = prevStore.ReadPreviousAlloc(snapshots[^1].Id);
        }

        var evidencePath = OptionValue(args, "--evidence");
        var evidence = evidencePath is null ? null : EvidenceIndex.Load(Path.GetFullPath(evidencePath));

        Console.WriteLine($"map      = {Path.GetFullPath(mapPath)}  (loaded={map.Loaded}, exact {map.ExactCount}/pattern {map.PatternCount})");
        Console.WriteLine($"dirs     = {dirs.Count}"
            + (previous is null ? "" : $"   previous = {previous.Count}")
            + (previousAlloc is null ? "" : $"   previous-db = {previousAlloc.Count}"));

        using var store = Store.Open(outDb);
        var sw = Stopwatch.StartNew();
        var result = previousAlloc is null
            ? BuildStep.Run(store, dirs, map, previous, evidence: evidence)
            : BuildStep.Run(store, dirs, map, previousAlloc, evidence: evidence);
        sw.Stop();

        Console.WriteLine($"snapshot = {result.SnapshotId}   dirs {result.DirCount}   apps {result.AppCount}   pending {result.PendingCount}   derive-candidates {result.DeriveCandidates}");
        Console.WriteLine($"db       = {outDb}   ({sw.ElapsedMilliseconds} ms)");
        return 0;
    }

    /// <summary>
    /// 原地重算一份快照的归属（改完规则不用重扫）。等价于面板规则页那个「重建归属」。
    ///
    /// 只替换 <c>dir_attribution</c>，不新建快照、不动 <c>dirs</c> / <c>dir_metrics</c>。
    /// ⚠️ 库是单写者：Helper 正在扫描 / 面板开着的时候别跑，等它闲下来。
    /// </summary>
    /// <summary>
    /// 首扫自动归类：把够格的推导候选直接落成规则，重算，再判，直到收敛。
    ///
    /// 给两件事用：**验收**（轮次 / 耗时 / 幂等）和**跑完一次扫描后手动补一次**
    /// （界面上那条循环是扫描的一部分，扫完才跑，这里可以单独重跑）。
    /// </summary>
    private static int AutoClassifyCmd(string[] args)
    {
        var dbPath = OptionValue(args, "--db");
        if (dbPath is null || !File.Exists(dbPath))
        {
            Console.Error.WriteLine(
                "usage: panzcli autoclassify --db <panz.db> [--vol C] [--snap <id>] [--dry-run] [--no-refresh] [--users-root <dir>]");
            Console.Error.WriteLine("  默认对最新一份快照跑；--dry-run 只算不写。");
            Console.Error.WriteLine("  --users-root 只给排查 / 自测用：指定 users 根，验「其他用户固化」不必真建账户。");
            return 1;
        }

        var vol = (OptionValue(args, "--vol") ?? "C").TrimEnd(':', (char)92).ToUpperInvariant();
        var dryRun = Array.Exists(args, static a => a == "--dry-run");

        using var store = Store.Open(dbPath);

        long snapId;
        var stampArg = OptionValue(args, "--snap");
        if (stampArg is not null && long.TryParse(stampArg, out var explicitId))
        {
            snapId = explicitId;
        }
        else
        {
            var (id, startedAt, error) = FindSnapshot(store, vol, null);
            if (id == 0)
            {
                Console.Error.WriteLine(error);
                return 2;
            }
            Console.Error.WriteLine($"快照 #{id} {startedAt}");
            snapId = id;
        }

        // 先让待复核反映**当前**规则表：自动归类读的就是 pending_items，而它是上次扫描 /
        // 重建的产物。刚删过规则的话，库里那批待复核还是旧的，循环会空转（一轮都没有候选）。
        // 扫描流程不需要这一步（pending 刚由 build 产出），所以只在 CLI 里做。
        if (!Array.Exists(args, static a => a == "--no-refresh"))
        {
            var map = Panz.Core.Rules.AppMap.Load(store, vol);
            var rr = Panz.Core.Store.Reclassify.Run(store, snapId, map);
            Console.Error.WriteLine(
                $"重算：归属 {rr.Written} 行 / 待复核 {rr.PendingCount} 条（新增 {rr.PendingAdded}，移除 {rr.PendingRemoved}）");
        }

        var before = Panz.Core.Store.AutoClassify.PendingOf(store, vol).Count;
        Console.Error.WriteLine($"{vol} 盘待复核 {before} 条" + (dryRun ? "（dry-run，不写库）" : ""));

        var r = Panz.Core.Store.AutoClassify.Run(
            store, vol, snapId, dryRun: dryRun,
            // 只给排查 / 自测用：造几个假用户目录就能验「其他用户固化」这条路径，不必真建 Windows 账户
            usersRoot: OptionValue(args, "--users-root"),
            onRound: (round, written, pending, ms) =>
                Console.WriteLine($"round {round} | written {written} | pending {pending} | elapsed {ms}ms"));

        Console.WriteLine($"written={r.Written} inferred={r.Inferred} pending={r.PendingAfter} " +
                          $"deferred={r.Deferred} " +
                          $"rounds={r.Rounds} elapsed={r.ElapsedMs}ms stop={r.StopReason}");
        return 0;
    }

    private static int ReclassifyCmd(string[] args)
    {
        var dbPath = OptionValue(args, "--db");
        if (dbPath is null || !File.Exists(dbPath))
        {
            Console.Error.WriteLine("usage: panzcli reclassify --db <panz.db> [--vol C] [--all | --stamp <stamp>] [--force]");
            Console.Error.WriteLine("  默认重算最新一份快照；--all 重算该盘全部历史快照。");
            return 1;
        }

        var vol = (OptionValue(args, "--vol") ?? "C").TrimEnd(':', (char)92).ToUpperInvariant();

        using var store = Store.Open(dbPath);

        // 默认只重算最新一份；--all 把这一盘所有历史快照都重算一遍。
        // 规则改动本来就没写进历史快照（只换归属），所以逐份重算不会破坏时间线。
        var targets = new List<(long Id, string StartedAt)>();
        if (args.Contains("--all"))
        {
            foreach (var row in store.ListDoneSnapshots(vol + ":" + (char)92))
                targets.Add((row.Id, row.StartedAt));
            if (targets.Count == 0)
            {
                Console.Error.WriteLine($"{vol} 盘还没有扫描数据");
                return 2;
            }
        }
        else
        {
            var (id, startedAt, error) = FindSnapshot(store, vol, OptionValue(args, "--stamp"));
            if (id == 0)
            {
                Console.Error.WriteLine(error);
                return 2;
            }
            targets.Add((id, startedAt));
        }

        // 对照开关：--no-fingerprint 时只吃规则表，用来跑「接入指纹前」的基线。
        // A-B 对账就靠这两个模式各跑一次再逐行比 dir_attribution。
        var noFingerprint = Array.Exists(args, static a => a == "--no-fingerprint");
        var map = noFingerprint
            ? Panz.Core.Rules.AppMap.Load(store, vol, null)
            : Panz.Core.Rules.AppMap.Load(store, vol);

        // 规则表空 = 重算会把整盘都标成「未归类」。这在技术上没错（没规则就是没人判过），
        // 但十有八九是库还没建规则，不是想要的结果 —— 让人明确确认一次。
        if (map.ExactCount + map.PatternCount == 0 && !args.Contains("--force"))
        {
            Console.Error.WriteLine($"库里 {vol} 盘一条规则都没有。重算会把所有目录标成「未归类」。");
            Console.Error.WriteLine("确实要这么干就加 --force。");
            return 3;
        }

        foreach (var (id, startedAt) in targets)
        {
            var r = Panz.Core.Store.Reclassify.Run(store, id, map);

            // 顺手把形态分布打出来：这一次重建到底分了多少「未归类」，比看总占用直观得多。
            var forms = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var row in store.ReadSnapshotDirs(id))
            {
                var key = row.Form.Length > 0 ? row.Form : "(空)";
                forms[key] = forms.GetValueOrDefault(key) + 1;
            }

            Console.WriteLine($"快照   = {id}  ({Panz.Core.Store.DashboardExport.StampOf(startedAt)})");
            Console.WriteLine($"目录   = {r.DirCount}   主体 = {r.AppCount}   写入 = {r.Written}");
            Console.WriteLine("形态   = " + string.Join(" / ", forms.OrderByDescending(kv => kv.Value)
                .Select(kv => $"{kv.Key} {kv.Value}")));
            // 待复核清单是规则的产物：判 wide 之后子目录要浮上来，改回 app 要沉下去。
            // 以前这里只换归属，清单要等下次扫描才更新，用户以为规则没生效。
            Console.WriteLine(r.PendingSkipReason.Length > 0
                ? $"待复核 = 未同步（{r.PendingSkipReason}）"
                : $"待复核 = 新增 {r.PendingAdded} / 移除 {r.PendingRemoved} / 沿用 {r.PendingKept}   现有 {r.PendingCount} 条   推导命中 {r.PendingCandidates}");
        }

        return 0;
    }

    /// <summary>
    /// 补齐导入快照的 delta / own_delta。
    ///
    /// 导入路径（<c>migrate</c> / <c>import-ndjson</c>）只带占用，没有差值，
    /// 于是快照列表的「较上次」整列是「—」。这里按同链上一份重算一遍，
    /// 只碰「整份都没有差值」的快照。
    /// </summary>
    private static int DeltaBackfillCmd(string[] args)
    {
        var dbPath = OptionValue(args, "--db");
        if (dbPath is null || !File.Exists(dbPath))
        {
            Console.Error.WriteLine("usage: panzcli delta-backfill --db <panz.db> [--vol C]");
            return 1;
        }

        var vol = (OptionValue(args, "--vol") ?? "C").TrimEnd(':', (char)92).ToUpperInvariant();
        using var store = Store.Open(Path.GetFullPath(dbPath));

        var filled = store.BackfillDeltas(vol + ":" + (char)92);
        Console.WriteLine($"补齐 {filled} 份快照的 delta（root = {vol}:{System.IO.Path.DirectorySeparatorChar}）");

        // 把每个 root 的差值打出来：列表那列就是这个数，核对照着看最直接
        foreach (var (_, startedAt, mode, _, delta, _, _) in store.ListSnapshotRows(vol + ":" + (char)92))
        {
            var text = delta is null ? "—（链首 / 无可比对象）" : (delta.Value >= 0 ? "+" : "") + delta.Value.ToString("N0");
            Console.WriteLine($"  {DashboardExport.StampOf(startedAt)}  {mode,-9} {text}");
        }

        return 0;
    }

    /// <summary>
    /// 把 <c>totals_json.dirAlloc</c> 补进老快照（脚本版 ndjson 里没有这个字段）。
    /// 页面已经有回落，这条是修数据本身：摘要里缺字段，以后谁直接读 totals 都会再踩一次。
    /// </summary>
    private static int TotalsBackfillCmd(string[] args)
    {
        var dbPath = OptionValue(args, "--db");
        if (dbPath is null || !File.Exists(dbPath))
        {
            Console.Error.WriteLine("usage: panzcli totals-backfill --db <panz.db> [--vol C]");
            return 1;
        }

        var vol = (OptionValue(args, "--vol") ?? "C").TrimEnd(':', (char)92).ToUpperInvariant();
        using var store = Store.Open(Path.GetFullPath(dbPath));

        var filled = store.BackfillTotals(vol + ":" + (char)92);
        Console.WriteLine($"补齐 {filled} 份快照的 totals.dirAlloc");

        foreach (var row in store.ListSnapshotRows(vol + ":" + (char)92))
        {
            var has = row.Totals is not null && row.Totals.Contains("\"dirAlloc\":", StringComparison.Ordinal);
            Console.WriteLine($"  #{row.Id}  {DashboardExport.StampOf(row.StartedAt)}  " +
                              $"dirAlloc = {row.DirAlloc:N0}  ({(has ? "已写入 totals" : "仍缺")})");
        }

        return 0;
    }

    /// <summary>
    /// 页面数据体检：打印 <c>BuildPart</c> 产出的头/主体长度，或者某个路径的 <c>kids</c>、
    /// 全量 <c>dirs</c>。目录树改成按需加载之后，这一层最容易出的错是「页面拿到的和以为的不一样」，
    /// 有这条命令就不用开 DevTools 猜。
    /// </summary>
    private static int DashCmd(string[] args)
    {
        var dbPath = OptionValue(args, "--db");
        var snapText = OptionValue(args, "--snapshot");
        if (dbPath is null || !File.Exists(dbPath) || !long.TryParse(snapText, out var snapId))
        {
            Console.Error.WriteLine("usage: panzcli dash --db <panz.db> --snapshot <id> [--dirs]");
            return 1;
        }

        using var store = Store.Open(Path.GetFullPath(dbPath));
        var part = Panz.Core.Store.DashboardExport.BuildPart(store, snapId);

        if (args.Contains("--dirs", StringComparer.Ordinal))
        {
            var dirs = Panz.Core.Store.DashboardExport.BuildDirsJson(part.View);
            Console.WriteLine($"dirs  {dirs.Length:N0} chars");
            return 0;
        }

        Console.WriteLine($"snapshot  = {snapId}");
        Console.WriteLine($"head      = {part.Head.Length:N0} chars");
        Console.WriteLine($"latest    = {part.Latest.Length:N0} chars   （top 段）");
        Console.WriteLine($"tree      = {part.View.Tree.Count:N0} 行（宿主内存里）");
        Console.WriteLine(part.Latest.Length > 600 ? part.Latest[..600] + " …" : part.Latest);
        return 0;
    }

    /// <summary>
    /// 三视图聚合（按主体 / 按类别），输出六字段 + 对账恒等式。
    /// 这是前端三视图的数据层，先独立验证聚合口径对不对。
    /// </summary>
    private static int View(string[] args)
    {
        var dbPath = OptionValue(args, "--db");
        if (dbPath is null)
        {
            Console.Error.WriteLine("usage: panzcli view --db <panz.db> [--snapshot <id>]");
            return 1;
        }

        using var store = Store.Open(Path.GetFullPath(dbPath));
        var snapshotId = long.TryParse(OptionValue(args, "--snapshot"), out var id) ? id : 1;
        var view = ViewBuilder.Build(store, snapshotId);

        // --json：输出给前端的那份 JSON（ViewBuilder.ToJson），供独立解析验证
        if (args.Contains("--json", StringComparer.Ordinal))
        {
            Console.Write(ViewBuilder.ToJson(view));
            return 0;
        }

        const double gb = 1024d * 1024 * 1024;
        Console.WriteLine($"root        = {view.Root}");
        Console.WriteLine($"总占用      = {view.TotalAlloc / gb:F2} GB");
        Console.WriteLine($"应用 {view.Apps.Count} / 类别 {view.Cats.Count}");
        Console.WriteLine();

        // 对账恒等式：Σ 所有目录 ownAlloc == 总去重占用；按主体（含三个固定桶）== 按类别
        var bucketAlloc = view.Unclassified.Alloc + view.Containers.Alloc + view.Misc.Alloc + view.Scatter.Alloc;
        var bucketSelf = view.Unclassified.SelfAlloc + view.Containers.SelfAlloc + view.Misc.SelfAlloc + view.Scatter.SelfAlloc;
        var appAllocSum = view.Apps.Sum(a => a.Alloc) + bucketAlloc;
        var appSelfSum = view.Apps.Sum(a => a.SelfAlloc) + bucketSelf;
        // cats 里只有有类别的目录；没类别的那部分（三个桶）要补回来才等于整盘。
        var catSelfSum = view.Cats.Sum(c => c.SelfAlloc) + bucketSelf;
        Console.WriteLine("# 恒等式");
        var e2 = appAllocSum == view.TotalAlloc;
        var e3 = appSelfSum == catSelfSum;
        var e4 = catSelfSum == view.TotalAlloc;
        Console.WriteLine($"  Σ apps.alloc(+四桶) = {appAllocSum / gb:F2} GB  vs 总占用 {view.TotalAlloc / gb:F2} GB  ({(e2 ? "OK" : "DIFF")})");
        Console.WriteLine($"  Σ apps.self_alloc = {appSelfSum / gb:F2} GB  vs Σ cats.self_alloc(+无主 {bucketSelf / gb:F2} GB) {catSelfSum / gb:F2} GB  ({(e3 ? "OK" : "DIFF")})");
        Console.WriteLine($"  Σ cats.self_alloc(+无主) = {catSelfSum / gb:F2} GB  vs 总占用 {view.TotalAlloc / gb:F2} GB  ({(e4 ? "OK" : "DIFF")})");
        // 退出码要跟着恒等式走：冒烟和脚本靠它判，打印 DIFF 却返回 0 等于没有判据
        // （对账门禁 §6 要求「补退出码」就是这么来的）。
        var identityOk = e2 && e3 && e4;
        Console.WriteLine($"  四桶：未归类 {view.Unclassified.Alloc / gb:F2} GB / 容器 {view.Containers.Alloc / gb:F2} GB / 杂项 {view.Misc.Alloc / gb:F2} GB / 零散 {view.Scatter.Alloc / gb:F2} GB");
        Console.WriteLine();

        Console.WriteLine("--- 按主体（Top 15 by 占用）---");
        foreach (var a in view.Apps.Take(15))
            Console.WriteLine($"{a.Alloc / gb,8:F2} GB  {a.App,-28} [{a.Cat}]  self {a.SelfAlloc / 1048576.0:F1} MB  files {a.OwnFiles}");

        Console.WriteLine();
        Console.WriteLine("--- 按类别 ---");
        foreach (var c in view.Cats)
            Console.WriteLine($"{c.SelfAlloc / gb,8:F2} GB  {c.Cat,-16}  files {c.OwnFiles}  cloud {c.OwnCloud / gb:F2} GB");

        return identityOk ? 0 : 1;
    }

    /// <summary>
    /// 对账复算（门禁的**定位工具**，不是门禁本身）。
    ///
    /// 冒烟的 `reconDom` 红了，靠它分辨是数据错还是渲染错。它自己验不了渲染：
    /// 页面漏画一行，这里照样全 OK —— 所以别拿它的通过当交付依据。
    /// 三条等式与 `.workbuddy/requirements/2026-12-14-reconcile-gate.md` §3 一一对应。
    /// </summary>
    private static int Verify(string[] args)
    {
        var dbPath = OptionValue(args, "--db");
        if (dbPath is null)
        {
            Console.Error.WriteLine("usage: panzcli verify --db <panz.db> [--snapshot <id> | --all]");
            return 1;
        }

        using var store = Store.Open(Path.GetFullPath(dbPath));

        var ids = new List<long>();
        if (args.Any(static a => a == "--all"))
        {
            foreach (var s in store.ListDoneSnapshots())
                ids.Add(s.Id);
        }
        else if (long.TryParse(OptionValue(args, "--snapshot"), out var one))
        {
            ids.Add(one);
        }
        else
        {
            var all = store.ListDoneSnapshots();
            if (all.Count == 0)
            {
                Console.Error.WriteLine("库里没有 done 快照");
                return 1;
            }
            ids.Add(all[^1].Id);
        }

        var ok = 0;
        var fail = 0;
        var skip = 0;
        foreach (var id in ids)
        {
            var r = VerifyOne(store, id, ids.Count > 1);
            if (r == 0) ok++;
            else if (r == 1) fail++;
            else skip++;
        }

        Console.WriteLine($"verify: checked={ids.Count} ok={ok} fail={fail} skip={skip}");
        return fail == 0 ? 0 : 1;
    }

    /// <summary>0 = OK / 1 = DIFF / 2 = SKIP（数据不全：不冒充通过，也不冒充失败）。</summary>
    private static int VerifyOne(Store store, long snapshotId, bool tagged)
    {
        var tag = tagged ? $"snap {snapshotId}  " : "";
        var totals = store.ReadTotalsJson(snapshotId);
        if (totals is null)
        {
            Console.WriteLine($"{tag}SKIP  没有 totals_json");
            return 2;
        }

        var view = ViewBuilder.Build(store, snapshotId);
        var used = JsonLong(totals, "used", -1);
        var dirAllocRaw = JsonLong(totals, "dirAlloc", -1);
        var dirAlloc = dirAllocRaw > 0 ? dirAllocRaw : view.TotalAlloc;
        var meta = JsonLong(totals, "metaBytes", -1);
        var reserved = JsonLong(totals, "reserved", -1);
        if (used <= 0 || dirAlloc <= 0)
        {
            Console.WriteLine($"{tag}SKIP  used={used} dirAlloc={dirAlloc}");
            return 2;
        }

        // hidden 走唯一出口（DashboardExport.Hidden），不在这里另写一份算式 ——
        // 另写就等于把口径分叉第二次（元数据被算两遍那次就是这么来的）。
        var hidden = DashboardExport.Hidden(totals, used, dirAlloc);
        var sum = dirAlloc + (meta > 0 ? meta : 0) + (reserved > 0 ? reserved : 0) + hidden;

        // E1 拆成两条才有检错能力，缺一条就是恒真：
        //   ① totals 里的 dirAlloc == 根行 alloc。两条独立路径（扫描时累加 vs 落库的根行），
        //      实测改掉 dirAlloc 1 MiB，这条立刻不等。
        //   ② used − dirAlloc − meta − reserved ≥ 0。Hidden() 把负数 clamp 成 0，
        //      只比等式永远成立；负的原始差才说明四段加起来超过了已用（口径重复算）。
        var rawHidden = used - dirAlloc - (meta > 0 ? meta : 0) - (reserved > 0 ? reserved : 0);
        var e1Tree = dirAllocRaw > 0 ? dirAllocRaw == view.TotalAlloc : true;   // 老快照没这个字段就跳过这半条
        var e1NonNeg = rawHidden >= 0;
        var e1Sum = sum == used;

        var bucketAlloc = view.Unclassified.Alloc + view.Containers.Alloc + view.Misc.Alloc + view.Scatter.Alloc;
        var bucketSelf = view.Unclassified.SelfAlloc + view.Containers.SelfAlloc
                       + view.Misc.SelfAlloc + view.Scatter.SelfAlloc;
        var appAllocSum = view.Apps.Sum(a => a.Alloc) + bucketAlloc;
        var appSelfSum = view.Apps.Sum(a => a.SelfAlloc) + bucketSelf;
        var catSelfSum = view.Cats.Sum(c => c.SelfAlloc) + bucketSelf;

        var e1 = e1Tree && e1NonNeg && e1Sum;
        var e2 = appAllocSum == view.TotalAlloc;
        var e3 = appSelfSum == catSelfSum && catSelfSum == view.TotalAlloc;

        Console.WriteLine($"{tag}E1 卷级四段 = {(e1 ? "OK  " : "DIFF")}  used={used} dirAlloc={dirAlloc} "
            + $"meta={meta} reserved={reserved} hidden={hidden} sum={sum} diff={sum - used} "
            + $"根行={view.TotalAlloc} rawHidden={rawHidden}");
        Console.WriteLine($"{tag}E2 主体合计 = {(e2 ? "OK  " : "DIFF")}  Σapp={appAllocSum} "
            + $"总占用={view.TotalAlloc} diff={appAllocSum - view.TotalAlloc} apps={view.Apps.Count}");
        Console.WriteLine($"{tag}E3 类别合计 = {(e3 ? "OK  " : "DIFF")}  Σapp.self={appSelfSum} "
            + $"Σcat.self={catSelfSum} 总占用={view.TotalAlloc} cats={view.Cats.Count}");

        return e1 && e2 && e3 ? 0 : 1;
    }

    private static long JsonLong(string json, string key, long missing)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.Number)
                return el.GetInt64();
        }
        catch
        {
            // 坏 totals 当缺字段处理，走 SKIP，不在这里崩
        }
        return missing;
    }

    /// <summary>
    /// upsert 一条 appmap 规则（pending 候选确认后写回）。
    /// </summary>
            private static List<DirRec> ReadDirs(string path)
    {
        var list = new List<DirRec>(1 << 14);

        foreach (var line in File.ReadLines(path))
        {
            if (line.Length == 0)
                continue;

            var cols = line.Split('\t');
            if (cols.Length < 7)
                continue;

            list.Add(new DirRec
            {
                Path = cols[0],
                Size = long.TryParse(cols[1], out var size) ? size : 0,
                Alloc = long.TryParse(cols[2], out var alloc) ? alloc : 0,
                FileCount = int.TryParse(cols[3], out var files) ? files : 0,
                CloudBytes = long.TryParse(cols[4].TrimEnd('\r'), out var cloud) ? cloud : 0,
                Denied = cols[5].TrimEnd('\r') == "1",
                Link = long.TryParse(cols[6].TrimEnd('\r'), out var link) ? link : 0,
            });
        }

        return list;
    }
}
