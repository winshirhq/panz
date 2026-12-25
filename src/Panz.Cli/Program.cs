using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Panz.Core;
using Panz.Core.Rules;
using Panz.Core.Rules.Derive;
using Panz.Core.Rules.Fingerprint;
using Panz.Core.Scan;
using Panz.Core.Store;
using Panz.Cli.Commands;
using Panz.Cli.License;
using Panz.Cli.Util;

namespace Panz.Cli;

/// <summary>
/// 开发期命令行工具：迁移 / 对账 / 基准。
/// 也是 A-B 对账里「参考实现」的入口 —— 它不依赖 UI，可以直接被脚本驱动跑回归。
/// </summary>
internal static class Program
{
    // internal（不是 private）只为测试能直接调用走完整 main 路径（gate 在 SqliteNative / --out 之前）。
    internal static async Task<int> Main(string[] args)
    {
        // 控制台默认走 GBK，映射结果里全是中文类别名，不设这个就是对账时看乱码。
        // 管道/重定向场景同样生效；失败（比如没有控制台）不影响功能。
        try
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            // 管道读 stdin（pending apply --from -）也按 UTF-8 解码，避免中文 app/cat/note 按默认代码页变乱码
            Console.InputEncoding = new System.Text.UTF8Encoding(false);
        }
        catch
        {
            // 无控制台宿主，忽略
        }

        // 先把 Git Bash 路径挡掉，再动任何目录（AppPaths.Use / Store.Open 都会创建目录）。
        // 2026-11-05 实测：`--db /c/<user>/…` 这种 Git Bash 风格的路径被解析成 `C:\c\<user>\…`，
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

        // 许可 gate（G7）：需有效激活的命令在 SqliteNative.EnsureLoaded 加载 dll、--out 建文件、
        // Store.Open 建库之前统一拦截 —— 未激活 / 已过期只打 stderr + exit 3，不产生任何文件。
        var gateExit = LicenseGate.Check(args);
        if (gateExit != 0) return gateExit;

        // prompt view 只读内置提示词：不写文件、不改数据根、不联网 ——
        // 放在加载 SQLite 原生库之前，免得白跑一次 dll 定位 / 加载；
        // 真要读库（--db 指向存在的库）时由 CategoriesForReview 按需加载 SQLite。
        if (args.Length > 0 && args[0] == "prompt")
            return PromptCommand(args);

        // e_sqlite3.dll（不再内嵌，2026-12-25 共用方案）：由 SqliteNative 优先取可执行文件同目录那份
        // （安装后在 {app}\e_sqlite3.dll），找不到才回退 <数据根>\native\；NativeLibrary.Load 预加载
        // （SQLitePCLRaw 按名字找它）。必须在任何 Store.Open（快照 / growth / pending / why / reclassify 等）之前；
        // 两处都找不到或加载失败 → 打原因、返回非 0，不吞。
        try
        {
            SqliteNative.EnsureLoaded();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("加载 SQLite 原生库失败（e_sqlite3.dll）：" + ex.Message);
            return 1;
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

        var exitCode = args[0] switch
        {
            "--version" or "-v" => PrintVersion(),
            "why" => WhyCommand.Run(args),
            "derive" => Derive(args),
            "fingerprint" => FingerprintCommand(args),
            "store" => StoreCommand(args),
            "migrate" => Migrate(args),
            "export-ndjson" => ExportNdjson(args),
            "import-ndjson" => ImportNdjson(args),
            "view" => View(args),
            "verify" => Verify(args),
            "reclassify" => ReclassifyCmd(args),
            "review" => ReviewCommand(args),
            "prompt" => PromptCommand(args),
            "model" => ModelCommand(args),
            // Pro 新增：激活登记 / 状态 / 规则库 / 查询（CLI 侧聚合）
            "activate" => await ActivateCommands.ActivateAsync(args),
            "deactivate" => await ActivateCommands.DeactivateAsync(args),
            "status" => ActivateCommands.Status(args),
            "rules" => await RulesCommands.RunAsync(args),
            "overview" => QueryCommands.Overview(args),
            "snapshots" => QueryCommands.Snapshots(args),
            "growth" => QueryCommands.Growth(args),
            "tree" => TreeCommand.Run(args),
            "pending" => args.Length > 1 && args[1] == "apply"
                ? PendingApplyCommand.Run(args)
                : QueryCommands.Pending(args),
            _ => Unknown(args[0]),
        };

        // 自动检查（规则库新版：TTL 24h、带设备头、--json/--out 静默只清失效许可、失败静默）不参与退出码
        await AutoCheck.MaybeAsync(args);
        return exitCode;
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


    internal static void PrintUsage()
    {
        // 这份清单**必须跟 Main 的 switch 对齐**。以前漏过整条命令，也漏过 --append /
        // coverage 这类子命令 —— 光看 --help 会以为没有。加命令时顺手改这里。
        Console.WriteLine("""
            panzcli - Panz 磁盘分析 CLI（读客户端扫出的快照；不扫描、不删磁盘文件）

            判读
              why <path>... [--db <panz.db>] [--json] [--exe] [--kids N]
                                          一个目录为什么被判成这样：占用 / 归属 / 待复核理由 /
                                          命中的规则 / 指纹。--json 输出单行 JSON；--exe 另扫本层 exe 版本资源，
                                          --kids 列几个子目录（默认 5，只影响文本输出）；
                                          路径开头的 ~ 按当前用户主目录展开

            库
              migrate --from <snapshots.ndjson> --db <out.db>     从 ndjson 建库（需有效激活）
              export-ndjson --db <panz.db> [--snapshot <id>]      导出成 ndjson（需有效激活）
              import-ndjson --from <file> --db <panz.db> [--create]
                                                                  从 ndjson 导入（需有效激活）
              store dump | dump-attribution | dump-pending --db <panz.db>
                                                                  看库内容（需有效激活）
              view [--db <panz.db>] [--snapshot <id>] [--json]    三视图聚合 + 对账恒等式
                                                                  （缺省最新 done 快照；试用档只许最新一份；
                                                                   --json 的 tree 只给卷根直接子目录（不限条数），
                                                                   更深一层层用 tree）
              verify --db <panz.db> [--snapshot <id> | --all]    对账复算（卷级四段 / 主体 / 类别），
                                                                  DIFF 时退出码 1，数据不全 SKIP 不判失败
                                                                  --json 出前端那份（不给 --snapshot 是最新）
              store self-test | prune --db <panz.db> [--keep <n>] [--vacuum]
                                                                  库自检 / 裁到最新 N 份（不 gate）
              reclassify [--db <panz.db>] [--vol C] [--all | --stamp <id>] [--force] [--no-fingerprint]
                                          重建归属 + 待复核（只读现有快照，不重扫；--db 缺省数据根库）
              export-ndjson / import-ndjson / migrate / store dump* 需有效激活（未激活 / 已过期 exit 3，不建库不建文件）

            推导
              derive --pending <pending.json> [--appmap <json>] [--evidence <dir>]
                     [--tree-from <db>] [--prewarm <json>]
                                          跑规则推导，打印候选（不落库）
              fingerprint dump | lookup <path> | check | coverage
                                          指纹库：统计 / 查一条路径 / 自检 / 覆盖率
                                          不传 --file 时优先读数据根 rules\fingerprints.json（坏了回落内置），
                                          传 --file 才按显式路径加载（坏了报错）

            AI
              review spec                            工具定义（JSON）
              review call --pending <path> (--calls <json> | --calls-file <file>) [--persist] [--db <panz.db>]
                                          回放一次取证（--persist 把审计落库）
              review selftest | llm --pending <path> [--db <panz.db>] [--file <model.json>]
                                          工具层自检 / 端到端直连模型
                                          （按 <数据根>\settings.json 的 ai.mode 分流：custom 用 model.json，
                                           trial 用 ai.trialKey 打 /ai/relay 不带 model；--file 只影响 custom）
              prompt view [summary|review|all]       查看内置提示词（只打 stdout，不写文件、不联网；
                                                      缺省 / all 打两份：summary 概述、review 内置
                                                      系统提示词 + 类别清单；--db / --data-dir 同其它库命令）
              model show | set | test [--file <model.json>]
                    [--base-url <url>] [--model <name>] [--api-key <key>]
                                          自定义档模型配置（~/.panz/model.json）；model show 首行带当前 mode
                                          （来自 <数据根>\settings.json 的 ai.mode；trial 时 model test 只提示，不发请求）

            激活与规则库（Pro）
              activate <激活码>             本地规范化校验（P/R 16 位短码）→ 服务端查码表登记 → 成功才写本地许可
              deactivate                    在服务端释放本机登记（只认当前激活设备，过期也可取消），成功后清除本地许可
              status [--json]               激活状态 / 试用档（过期即试用档）/ 规则库来源与版本（不联网）
              rules status [--json]         规则库来源（builtin / external）、v、文件
              rules update [--panz-exe <Panz.exe>] [--json]
                                            按有效激活更新规则库：需有效且未过期（到期日当天仍有效）+ 客户端版本满足 minClient；
                                            清单/包请求带 X-Panz-License + X-Panz-Device；失效类错误码清本地许可；
                                            成功后只提示自行运行 panzcli reclassify --all
                                            （--panz-exe 显式指定客户端；否则按 client.json → 注册表 → 默认路径）

            查询（Pro，离线）
              overview [--json] [--snapshot <id> | --vol C] [--db <panz.db>]
                                            卷级概览：快照头 + 总容量 / 已用 / 可用 + 四卡 + 四段闭合
                                            （试用档只许最新一份快照；多卷库用 --vol C 取该卷最新）
              snapshots [--json] [--limit N] [--vol C] [--db <panz.db>]
                                            快照列表与根 delta（试用档只最新一份）；
                                            --json 的 volumes[] 给每卷最新快照 id（不受 --limit 影响）
              tree --snapshot <id> [--json] [--limit N] [--db <panz.db>] [<path>...]
                                            按快照逐层看目录：--snapshot 必填；无路径 = 卷根的直接子目录（顶层）；
                                            有路径 = 每个路径在该快照里的直接子目录（一层，不递归；~ 可展开）；
                                            --limit 默认 20 不设上限；截断时给 total/totalChildren 与 shown/truncated
                                            （试用档只许全库最新一份 done 快照，同 view）
              growth [--json] [--limit N] [--snapshot <id> | --from <id> --to <id> | --days <N> [--to <id>]] [--db <panz.db>]
                                            增长 top N（只列正增长）：默认同链相邻；--from/--to 任意两份可比快照
                                            （同卷同权限）；--days N 以 N 天前最近一份为基线（试用档只 top 3）
              pending [--json] [--limit N] [--cat <类别>] [--app <应用>] [--min-size <MB>] [--db <panz.db>]
                                            待复核：默认按占用倒序 top N；--cat/--app/--min-size 过滤（试用档只总数）；
                                            --json 带 categories[]（合法类别名，pending apply 的 cat 必须在这里）
              pending apply --from <file|-> [--save-rule] [--dry-run] [--json] [--db <panz.db>]
                                            待复核写回：默认只写 pending_items 的 form/app/cat/note（行仍在待复核）；
                                            --save-rule 写 manual 规则并移出待复核；--dry-run 只校验不写
                                            （需有效激活；未激活 / 已过期 exit 3）
              查询命令（试用档含已过期：overview / view / tree 只许全库最新一份 done 快照、snapshots 只最新一份、
              growth 只 top 3、pending 只总数；why 全量）。limit 强制：默认 20 / 上限 100（只对 snapshots / growth / pending；tree --limit 不设上限）；
              输出路径折叠家目录为 ~（~ 可原样传给 why / pending apply / tree，按当前用户主目录展开）。

              --out <file>       把输出写到文件（提权后另一个控制台读不到 stdout）
              --data-dir <dir>   覆盖数据根（同环境变量 PANZ_DATA_DIR；必须绝对路径）
              --version          打印版本（含 git 提交号与 exe 路径）
              --help             打印本页

            退出码：0 成功；1 用法错 / 未知命令 / 对账 DIFF；2 参数或数据错误（含「没有库」）；
            3 许可受限（未激活 / 已过期 / 试用档限最新）或 reclassify 空规则表需 --force。
            数据目录默认 %LOCALAPPDATA%\Winshir\Panz；数据来自客户端最近一次扫描（快照），不是实时磁盘，
            CLI 不扫描。<数据根>\panz.db 可以混有多块盘；默认「最新快照」= 全库 id 最大的一份。
            测试用 --data-dir 或 PANZ_DATA_DIR 指到临时目录 —— 日志、概述、证据、WebView2 缓存都跟着走，
            正式数据一个字节都不碰。
            """);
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
    /// 跳过全局带值选项（<c>--data-dir</c> / <c>--out</c>）与其它 <c>--</c> 开头的开关，
    /// 取位置参数（args[0] 是命令本身）。
    /// </summary>
    private static List<string> Positionals(string[] args)
    {
        var list = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            var a = args[i];
            if (a is "--data-dir" or "--out")
            {
                i++;
                continue;
            }
            if (a.StartsWith("--", StringComparison.Ordinal)) continue;
            list.Add(a);
        }
        return list;
    }

    /// <summary>
    /// 查看内置提示词。<c>prompt view [summary|review|all]</c> 只打到 stdout，
    /// 不写文件、不改数据根、不联网。
    ///
    /// summary 是 <c>Prompts/summary_prompt.md</c> 的原文；
    /// review 是内置系统提示词原文（无占位符、不做替换），再附上类别清单
    /// （<c>--db</c> 指定读哪个库的大类表，不传用正式库；读不到退回种子表并说明来源）。
    /// </summary>
    private static int PromptCommand(string[] args)
    {
        var pos = Positionals(args);
        var sub = pos.Count > 0 ? pos[0] : string.Empty;
        if (sub is "" or "-h" or "--help")
        {
            Console.Error.WriteLine("usage: panzcli prompt view [summary|review|all]");
            return 1;
        }
        return sub switch
        {
            "view" => PromptView(args),
            _ => Unknown("prompt " + sub),
        };
    }

    /// <summary>
    /// 打印内置提示词。缺省 / <c>all</c> 先 summary 再 review（中间空一行）；
    /// 不认识的提示词名给可选项并 exit 2。
    /// </summary>
    private static int PromptView(string[] args)
    {
        // 位置参数只认 `prompt view` 之后紧跟的那个；全局带值选项（--data-dir / --out）跳过。
        var pos = Positionals(args);
        var which = pos.Count > 1 ? pos[1].ToLowerInvariant() : "all";

        if (which is "-h" or "--help")
        {
            Console.Error.WriteLine("usage: panzcli prompt view [summary|review|all]");
            return 1;
        }

        if (which is not ("all" or "summary" or "review"))
        {
            Console.Error.WriteLine($"不认识的提示词：{which}");
            Console.Error.WriteLine("可选 summary / review，省略或 all 打印两份。");
            return 2;
        }

        var failed = false;

        if (which is "all" or "summary")
        {
            var summary = Panz.Core.Llm.SummaryPrompt.Builtin;
            if (summary.Length > 0)
            {
                Console.Write(summary);
                if (which == "all") Console.WriteLine();
            }
            else
            {
                Console.Error.WriteLine("[summary] 内置概述提示词资源缺失（打包漏了资源）。");
                failed = true;
            }
        }

        if (which is "all" or "review")
        {
            var (cats, source) = CategoriesForReview(args);
            var review = Panz.Core.Llm.ReviewPrompt.System();
            if (review.Length == 0)
            {
                Console.Error.WriteLine("[review] 内置复核提示词资源缺失（打包漏了资源）。");
                return 1;
            }

            Console.Write(review);
            Console.WriteLine();
            Console.WriteLine($"（大类 {cats.Count} 个，来自{source}；清单在用户消息末尾，不在本提示词里）");
            Console.WriteLine("—— 用户消息末尾附带的类别清单 ——");
            Console.WriteLine(string.Join(" / ", cats));
        }

        return failed ? 1 : 0;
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
        var pos = Positionals(args);
        var sub = pos.Count > 0 ? pos[0] : string.Empty;
        if (sub is "" or "-h" or "--help")
        {
            Console.Error.WriteLine("usage: panzcli review spec | call | selftest | llm");
            return 1;
        }
        return sub switch
        {
            "spec" => ReviewSpec(args),
            "call" => ReviewCall(args),
            "selftest" => ReviewSelfTest(args),
            "llm" => ReviewLlm(args),
            _ => Unknown("review " + sub),
        };
    }

    /// <summary>
    /// 自定义档模型配置。<c>model.json</c> 在 <c>%USERPROFILE%\.panz\</c>，**key 不回显**
    /// （<c>model show</c> 只打前 6 位 + 长度，够确认是哪一把）。
    ///
    /// 2026-12-20 起 AI 配置双档：这里只操作 / 测试自定义档的 <c>model.json</c>；
    /// 当前档位看 <c>&lt;数据根&gt;\settings.json</c> 的 <c>ai.mode</c>（<c>model show</c> 打出来）；
    /// 免费试用档（<c>trial</c>）的授权码在 <c>ai.trialKey</c>、地址写死 <c>/ai/relay</c>，没有测试连接。
    /// </summary>
    internal static int ModelCommand(string[] args)
    {
        var sub = args.Length > 1 ? args[1] : string.Empty;
        var path = OptionValue(args, "--file");

        switch (sub)
        {
            case "show":
            {
                var ai = Panz.Core.Llm.AiConfig.Load(path);
                var cfg = ai.Custom;
                Console.WriteLine($"file    = {path ?? Panz.Core.Llm.ModelConfig.DefaultPath}");
                Console.WriteLine($"mode    = {ai.Mode}");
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
                // model test 只测自定义档：trial 模式下不发请求（免费试用也没有测试连接 / 探活短路）。
                var ai = Panz.Core.Llm.AiConfig.Load(path);
                if (ai.IsTrial)
                {
                    Console.WriteLine("当前是免费试用档（settings.json 的 ai.mode=trial）：无需测试连接，"
                                      + "授权码填在 ai.trialKey 即可；model test 只测自定义档 model.json。");
                    return 0;
                }

                var cfg = ai.Custom;
                if (!cfg.IsReady)
                {
                    Console.Error.WriteLine("未配置完整：先 model set --base-url/--model/--api-key");
                    return 2;
                }

                var client = new Panz.Core.Llm.LlmClient(new Panz.Core.Llm.AiConfig
                {
                    Mode = Panz.Core.Llm.AiConfig.ModeCustom,
                    Custom = cfg,
                });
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

        // 双档统一解析：custom 用 --file / 默认 model.json（带 model）；trial 用 settings.json 的 ai.trialKey + /ai/relay（不带 model）。
        var ai = Panz.Core.Llm.AiConfig.Load(OptionValue(args, "--file"));
        if (!ai.IsReady)
        {
            Console.Error.WriteLine(ai.IsTrial
                ? "模型未配置：当前是免费试用档（settings.json 的 ai.mode=trial），缺授权码 ai.trialKey；"
                  + "到客户端 设置 → 模型配置 → 免费试用 填写。"
                : "模型未配置。先跑：panzcli model set --base-url ... --model ... --api-key ...（自定义档 model.json），"
                  + "或在客户端 设置 → 模型配置 选择免费试用。");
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
            .RunAsync(tools, item, ai, CancellationToken.None, line => Console.WriteLine("  " + line))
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

    private static int ReviewSpec(string[] args)
    {
        // 类别来源只作为 stderr 信息行；stdout 的工具 JSON 固定 8 个、不依赖任何库类别表。
        var (cats, source) = CategoriesForReview(args);
        Console.Error.WriteLine($"（大类 {cats.Count} 个，来自{source}）");
        Console.WriteLine(Panz.Core.Llm.ReviewToolSpecs.ToOpenAiToolsJson());
        return 0;
    }

    /// <summary>
    /// <c>review spec</c> 该用哪张类别表。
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

            // prompt view 走的是 SqliteNative 之前的早退路径，这里按需加载；
            // 已经加载过时是幂等的。
            Panz.Core.Store.SqliteNative.EnsureLoaded();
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
        Check("系统提示词无占位符、无收尾轮",
            !sys.Contains("%CATS%", StringComparison.Ordinal)
            && !sys.Contains("%CATCOUNT%", StringComparison.Ordinal)
            && !sys.Contains("%ROUND%", StringComparison.Ordinal)
            && !sys.Contains("%TOTAL%", StringComparison.Ordinal)
            && !sys.Contains("收尾轮", StringComparison.Ordinal),
            "提示词不再注入任何占位符，类别清单在用户消息里");

        // 提示词只说明数字的含义，不写死额度数字（额度只由每轮轮次消息播报）。
        Check("提示词只说明数字含义、不写死额度",
            sys.Contains("本轮取证次数", StringComparison.Ordinal)
            && sys.Contains("最后一轮", StringComparison.Ordinal)
            && sys.Contains("以每轮开头那条消息为准", StringComparison.Ordinal)
            && !sys.Contains("这一轮最多", StringComparison.Ordinal),
            $"内置 {sys.Length} 字");

        // decide.cat 去 enum：工具 JSON 固定 8 个、与库类别表无关（所有用户逐字节一致）。
        var toolsJson = Panz.Core.Llm.ReviewToolSpecs.ToOpenAiToolsJson();
        Check("decide.cat 不带 enum",
            toolsJson.Contains("\"cat\":{\"type\":\"string\"", StringComparison.Ordinal)
            && !toolsJson.Contains("\"cat\":{\"type\":\"string\",\"enum\"", StringComparison.Ordinal)
            && !toolsJson.Contains("%CAT_ENUM%", StringComparison.Ordinal),
            "cat 为普通 string，候选清单只在用户消息末尾");
        Check("工具集固定 8 个、不含 undecided",
            Panz.Core.Llm.ReviewToolSpecs.All.Count == 8
            && !toolsJson.Contains("\"undecided\"", StringComparison.Ordinal),
            $"tools={Panz.Core.Llm.ReviewToolSpecs.All.Count} JSON {toolsJson.Length} 字节");

        // 每轮的额度播报：一次请求就是一轮，模型发出调用后本轮就结束了，
        // 工具返回里的余额只能是上一轮的残留值 —— 所以轮次 / 上限 / 余额必须在发请求前说一遍
        // （2026-11-24 实测模型拿残留值判定「额度归零」）。
        // 普通轮只报数字（第几轮 / 最多几轮 / 本轮取证 min(每轮上限, 整条剩余) / 整条剩余）。
        var header = Panz.Core.Llm.ReviewPrompt.RoundHeader(2, 6, 9);
        Check("普通轮轮次播报只报数字",
            header.Contains("第 2/6 轮", StringComparison.Ordinal)
            && header.Contains("本轮取证 " + Panz.Core.Llm.ReviewTools.MaxCallsPerRound + " 次", StringComparison.Ordinal)
            && header.Contains("整条剩余 9 次", StringComparison.Ordinal)
            && !header.Contains("收尾轮", StringComparison.Ordinal),
            header);
        var capped = Panz.Core.Llm.ReviewPrompt.RoundHeader(1, 6, 2);
        Check("本轮次数 = min(每轮上限, 整条剩余)",
            capped.Contains("本轮取证 2 次", StringComparison.Ordinal)
            && capped.Contains("整条剩余 2 次", StringComparison.Ordinal), capped);

        // 最后一轮（轮数到上限 / 额度提前用完）：当轮即最后一轮，不可再取证。
        var lastHeader = Panz.Core.Llm.ReviewPrompt.RoundHeader(6, 6, 9);
        Check("最后一轮轮次播报强硬短句",
            lastHeader.Contains("第 6/6 轮", StringComparison.Ordinal)
            && lastHeader.Contains("已是最后一轮", StringComparison.Ordinal)
            && lastHeader.Contains("不可调用任何取证工具", StringComparison.Ordinal)
            && lastHeader.Contains("decide", StringComparison.Ordinal),
            lastHeader);
        var quotaHeader = Panz.Core.Llm.ReviewPrompt.RoundHeader(5, 6, 0);
        Check("额度提前用完当轮即最后一轮",
            quotaHeader.Contains("第 5/6 轮", StringComparison.Ordinal)
            && quotaHeader.Contains("取证额度已用完", StringComparison.Ordinal)
            && quotaHeader.Contains("不可调用任何取证工具", StringComparison.Ordinal),
            quotaHeader);

        // decide 的类别校验跟运行时 `_categories` 走，不再只看种子表：
        // 临时内存库把类别表换掉，新类别接受、种子表里的旧类别被拒。
        using (var probe = Panz.Core.Store.Store.OpenInMemory())
        {
            probe.EnsureAppMapCategories(["测试类", "另一个类"]);
            var probeTools = new Panz.Core.Llm.ReviewTools(probe, 0, @"C:\PanzSelfTest\Pending");
            probeTools.BeginRound();
            var rejected = probeTools.Call("decide",
                "{\"form\":\"app\",\"app\":\"PanzSelfTestApp\",\"cat\":\"系统组件\",\"note\":\"种子表类别应被拒\"}");
            Check("decide 拒绝种子表已删类别",
                !rejected.Ok
                && (rejected.Error ?? "").Contains("系统组件", StringComparison.Ordinal)
                && (rejected.Error ?? "").Contains("测试类", StringComparison.Ordinal),
                rejected.Error ?? "");

            probeTools.BeginRound();
            var accepted = probeTools.Call("decide",
                "{\"form\":\"app\",\"app\":\"PanzSelfTestApp\",\"cat\":\"测试类\",\"note\":\"自检验证运行时类别表\"}");
            Check("decide 接受运行时类别表的新类别", accepted.Ok, accepted.Error ?? accepted.Json);
        }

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

        // ⑤-1 undecided 已删除：老工具名不再可用
        tools.BeginRound();
        var gone = tools.Call("undecided", "{\"note\":\"已删除的工具应报未知工具\"}");
        Check("undecided 已移除", !gone.Ok && (gone.Error ?? "").Contains("未知工具"), gone.Error ?? "");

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

        // ⑧ 最后一轮：没有额外收尾请求；该轮本地硬拒任何取证调用（请求体 tools 不变，这是第二道）。
        tools.BeginLastRound();
        var noMore = tools.Call("path_facts", "{\"path\":" + Q(sample.Path) + "}");
        Check("最后一轮取证被拒",
            !noMore.Ok && (noMore.Error ?? "").Contains("最后一轮"), noMore.Error ?? "");
        tools.BeginRound(); // 下面只验 decide 校验，复位不影响已耗额度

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
    /// 存储层回归。子命令：
    ///   store self-test —— 内存库跑一遍完整读写闭环（建快照 → 写目录+指标 → 结束 → 增量读回 → 校验），
    ///                     顺带验「alloc == self_alloc + child_alloc」恒等式（不变量 5 的自检）。
    /// </summary>
    private static int StoreCommand(string[] args)
    {
        var sub = args.Length > 1 ? args[1] : string.Empty;
        if (sub is "" or "-h" or "--help")
        {
            Console.Error.WriteLine("usage: panzcli store self-test | dump | dump-attribution | dump-pending | prune [--db <panz.db>]");
            return 1;
        }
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



    internal static int ReclassifyCmd(string[] args)
    {
        // --db 可选：缺省 AppPaths.Db（受 --data-dir 控制）。rules update / pending apply 打印的提示
        // 「panzcli reclassify --vol X --all」不带 --db，这条命令必须能直接跑起来。
        var dbPath = Path.GetFullPath(OptionValue(args, "--db") ?? AppPaths.Db);
        if (!File.Exists(dbPath))
        {
            Console.Error.WriteLine($"没有库：{dbPath}");
            Console.Error.WriteLine("先用客户端扫一次盘，或用 --db / --data-dir 指到别的库。");
            return 2;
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
    /// 三视图聚合（按主体 / 按类别），输出六字段 + 对账恒等式。
    /// 这是前端三视图的数据层，先独立验证聚合口径对不对。
    /// </summary>
    internal static int View(string[] args)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);

        // --db 可选：缺省 AppPaths.Db（受 --data-dir 控制）；库不存在不建库，报错 exit 2。
        var dbPath = Path.GetFullPath(OptionValue(args, "--db") ?? AppPaths.Db);
        if (!File.Exists(dbPath))
        {
            Console.Error.WriteLine($"没有库：{dbPath}");
            Console.Error.WriteLine("先用客户端扫一次盘，或用 --db / --data-dir 指到别的库。");
            return 2;
        }

        var rt = LicenseRuntime.Evaluate(CliConfig.Load(), LicenseCode.TodayBeijing());

        using var store = Store.Open(dbPath);
        var done = store.ListDoneSnapshots();
        if (done.Count == 0)
        {
            Console.Error.WriteLine("库里没有 done 快照。");
            return 2;
        }
        var latest = done[^1].Id;

        // --snapshot 缺省 = 最新一份 done 快照（不再是 1）；显式不存在 / 非 done → SNAPSHOT_NOT_FOUND exit 2。
        long snapshotId;
        var snapArg = OptionValue(args, "--snapshot");
        if (snapArg is not null)
        {
            if (!long.TryParse(snapArg, out snapshotId) || snapshotId <= 0)
                return QueryCommands.SnapshotNotFound(json, $"--snapshot 不是有效的快照 id：{snapArg}");
            if (store.FindDoneSnapshot(snapshotId) is null)
                return QueryCommands.SnapshotNotFound(json, $"快照 {snapshotId} 不存在或不是 done。");
        }
        else
        {
            snapshotId = latest;
        }

        // 试用档（未激活 / 已过期）只许最新一份快照；显式旧 id → TRIAL_LIMIT exit 3。
        if (rt.Trial && snapshotId != latest)
            return QueryCommands.DenyTrialSnapshot(rt, latest, json);

        var view = ViewBuilder.Build(store, snapshotId);

        // --json：输出给前端的那份 JSON（ViewBuilder.ToJson），供独立解析验证；
        // tree[] 只给卷根的直接子目录（更深一层层用 panzcli tree --snapshot <id> <path>），不再是整棵目录树。
        if (json)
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
