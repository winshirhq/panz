using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Panz.Core;
using Panz.Core.Evidence;
using Panz.Core.Rules;
using Panz.Core.Rules.Derive;
using Panz.Core.Rules.Fingerprint;

namespace Panz.DeriveCases;

/// <summary>
/// 推导层回归测试。**在真实机器上跑**：真实规则表（从 panz.db 只读）、真实证据索引、
/// 真实目录枚举、真实 exe 版本资源扫描。不做任何桩替换 —— 桩能测的只有算法骨架，
/// 而规则层的坑几乎全在「真实数据长什么样」上。
///
/// 夹具写本机绝对路径，所以 <c>cases.local.json</c> **不进版本库**。换台机器：
///   ① 抄一份 <c>cases.example.json</c> 改名 <c>cases.local.json</c>
///   ② 只填 path，跑 <c>--emit out.json</c> 让程序把当前结果导出来
///   ③ 人工改掉导出的期望值里「明显是错的」那几行 —— 那几行就是待修的规则
///
/// 断言只比结构字段（kind / app / cat / conf / rule），**不比 Note**：
/// Note 是给人看的文案，改标点就红一片，那种红是噪声。
///
/// ⚠️ 夹具里别放盘根（<c>c:\</c>）和 <c>C:\Windows</c>：Deriver 会并行扫这些目录的 exe，
/// 一条就能把整轮拖到几十秒。挑「有代表性的子目录」，一条一个判据。
/// </summary>
internal static class Program
{
    private const long DefaultAlloc = 100L * 1024 * 1024;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (args.Contains("--help") || args.Contains("-h"))
        {
            Usage();
            return 0;
        }

        // ---- 隔离：默认行为，--no-temp 才直接读生产库 ----
        // 必须先定数据目录，再碰任何 AppPaths（Root 第一次读就定死）。
        // 不隔离时库是只读打开的，但 Deriver 内部的 ErrorLog.Note 会往 AppPaths.Logs 写
        // derive/derive-accept —— 那是生产数据目录里的文件。
        var isolated = !args.Contains("--no-temp");
        var dataDirOpt = Opt(args, "--data-dir");
        if (isolated)
        {
            var dir = dataDirOpt is { Length: > 0 }
                ? dataDirOpt
                : Path.Combine(Path.GetTempPath(), "panz-derive-test");

            // 先校验再建目录。反过来的话，值写错（开关名 / 相对路径）时垃圾目录已经落到仓库根了，
            // 报错也追不回来 —— 2026-11-21 就是这么在 client 下建出 `--data-dir\verify-prompt` 的。
            if (AppPaths.Use(dir) is { } dataDirError)
            {
                Console.Error.WriteLine(dataDirError);
                return 2;
            }

            Directory.CreateDirectory(dir);

            // 源库在 AppPaths.Use 之后算仍然安全：DefaultRoot 是纯函数，不受覆盖影响
            var sourceDb = Opt(args, "--db") ?? Path.Combine(AppPaths.DefaultRoot, "panz.db");
            if (!File.Exists(sourceDb))
            {
                Console.Error.WriteLine($"源库不存在：{sourceDb}");
                return 2;
            }

            var copy = Path.Combine(dir, "panz.db");
            CopyDatabase(sourceDb, copy);

            // 临时库的规则全清：测的是推导算法本身，不是"用户已经教过它什么"。
            // 目录树必须留着 —— 清了它 P1/P2 的递归判据全失效（内部 KidsOf 不回退枚举）。
            var purged = PurgeRules(copy);

            Console.WriteLine($"隔离   数据目录 {dir}（库从 {sourceDb} 复制一份，日志/证据都落这里）");
            Console.WriteLine($"       appmap_rules 已清空（本次删 {purged} 条；副本复用时会显示 0）；目录树与类别表保留");
        }
        else
        {
            Console.WriteLine("不隔离：直接读生产库（只读），derive 日志会写进生产 logs");
            if (dataDirOpt is not null)
                Console.WriteLine("--no-temp 与 --data-dir 同时给，按 --no-temp 走（--data-dir 已忽略）");
        }

        var dbPath = isolated
            ? AppPaths.Db          // 隔离：--db 已经被当成源库复制过了
            : Opt(args, "--db") ?? AppPaths.Db;
        var evidenceDir = Opt(args, "--evidence") ?? AppPaths.Evidence;
        var casesPath = Opt(args, "--cases") ?? FindDefaultCases();
        var emitPath = Opt(args, "--emit");
        var noCollect = args.Contains("--no-collect");
        var printMode = Opt(args, "--print") ?? "all";

        // 指纹条目默认禁用：那批出厂知识（c:\windows、c:\program files 这类路径的归属），
        // 会让「推导没判出来」和「指纹直接给了答案」混在一起。要跑带指纹的对照就加 --fingerprint。
        // 注意禁用的只是条目匹配；traits（安装区 / 缓存名单）走 Fingerprints.SharedTraits，
        // 那是算法参数，不受影响 —— 跟 --no-fingerprint 的语义一致。
        var useFingerprint = args.Contains("--fingerprint");

        if (casesPath.Length == 0 || !File.Exists(casesPath))
        {
            Console.Error.WriteLine($"夹具不存在：{casesPath}");
            Console.Error.WriteLine("换台机器时先抄一份 cases.example.json 改名 cases.local.json，");
            Console.Error.WriteLine("只填 path，跑 --emit 生成期望值骨架。");
            return 2;
        }

        // ---- 规则表 + 目录树：真实库，只读打开，绝不跑迁移 ----
        AppMap map;
        List<RuleEntry> rules;
        Dictionary<string, IReadOnlyList<string>> tree;
        try
        {
            (map, rules, tree) = LoadContext(dbPath, useFingerprint);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"读规则表失败（{dbPath}）：{ex.Message}");
            Console.Error.WriteLine("桌面上跑过扫描吗？没有库就先切 --db 指向一份副本。");
            return 2;
        }

        // ---- 证据：机器级一份，每次重采（夹具测当前机器；--no-collect 才吃缓存）----
        var evidenceNote = noCollect ? "未刷新（--no-collect）" : RefreshEvidence(evidenceDir);
        var evidence = EvidenceIndex.Load(evidenceDir);

        // ---- 夹具 ----
        List<Case> cases;
        try
        {
            cases = LoadCases(casesPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"夹具解析失败：{ex.Message}");
            return 2;
        }

        if (cases.Count == 0)
        {
            Console.Error.WriteLine("夹具里一条用例都没有。");
            return 2;
        }

        var dup = cases.GroupBy(c => Norm(c.Path)).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null)
        {
            Console.Error.WriteLine($"夹具里有重复路径：{dup.First().Path}");
            Console.Error.WriteLine("同一条路径跑两次，第二次会被闸门判 E_DUP_PATH，测的就不是规则了。");
            return 2;
        }

        Console.WriteLine($"夹具   {casesPath}（{cases.Count} 条，按文件顺序执行）");
        Console.WriteLine($"规则   {dbPath}");
        Console.WriteLine($"       {map.Categories.Count} 个类别 / {rules.Count} 条规则 / {map.DeclaredAppNames.Count} 个既有应用"
                          + $"（指纹条目{(useFingerprint ? "启用" : "禁用")}，"
                          + $"算法参数 traits {map.Traits.InstallAreas.Count} 个安装区）");
        Console.WriteLine($"证据   {evidenceDir}");
        Console.WriteLine($"       卸载项 {evidence.LocExact.Count} / AppX {evidence.AppxByPkg.Count} / 快捷方式 {evidence.Shortcuts.Count}；{evidenceNote}");
        Console.WriteLine($"目录树 库里 dirs 表 {tree.Count} 个父目录（P1/P2 递归就靠它，生产同一份）");
        Console.WriteLine();

        // 夹具路径撞上既有规则时先说一声：那种情况下测到的是闸门，不是规则层。
        var collisions = FindCollisions(cases, rules);
        if (collisions.Count > 0)
        {
            Console.WriteLine($"夹具预警 {collisions.Count} 条（不阻断，只说明这条测的是闸门）：");
            foreach (var c in collisions)
                Console.WriteLine("  " + c);
            Console.WriteLine();
        }

        // ---- 跑推导：一次跑完整批，闸门的批内去重才是真实行为 ----
        var pending = cases
            .Select(c => new PendingItem(Norm(c.Path), c.Alloc, c.Alloc, c.Alloc, 0, "", "", "", "derive-cases"))
            .ToList();

        var matcher = new ExistingAppMatcher(map.DeclaredAppNames);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = Deriver.Run(pending, map, matcher, evidence, dirTree: tree);
        sw.Stop();

        // Path 空的候选（AppX pattern）用 Sample 当键 —— 与 PendingBuilder 同一条规则
        var byPath = new Dictionary<string, DeriveCandidate>(StringComparer.Ordinal);
        foreach (var c in result.Candidates)
        {
            var key = Norm(c.Path.Length > 0 ? c.Path : c.Sample);
            if (key.Length > 0)
                byPath.TryAdd(key, c);
        }

        var blockedByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var b in result.Blocked)
            blockedByPath.TryAdd(Norm(b.Path), b.Reason);

        var skippedByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var s in result.Skipped)
            skippedByPath.TryAdd(Norm(s.Path), s.Reason);

        // ---- 导出模式：把当前实际结果写成夹具骨架 ----
        if (emitPath is not null)
        {
            Emit(emitPath, ReadNote(casesPath), cases, byPath, blockedByPath, skippedByPath);
            Console.WriteLine($"已导出 {cases.Count} 条到 {emitPath}");
            Console.WriteLine("导出的期望值 = 当前行为，不是正确行为。人工过一遍，错的那几行才是要找的 bug。");
            return 0;
        }

        // ---- 比对 ----
        var pass = 0;
        var failures = new List<string>();

        for (var i = 0; i < cases.Count; i++)
        {
            var c = cases[i];
            var key = Norm(c.Path);
            byPath.TryGetValue(key, out var cand);
            blockedByPath.TryGetValue(key, out var blockReason);
            skippedByPath.TryGetValue(key, out var skipReason);

            var (ok, diffs) = Check(c.Expect, cand, blockReason, skipReason);
            if (ok) pass++;
            else failures.Add($"{c.Path}\n      {string.Join("\n      ", diffs)}");

            var show = printMode == "none" || (printMode == "fail" && ok);
            if (show) continue;

            var mark = ok ? "PASS" : "FAIL";
            Console.WriteLine($"[{i + 1}/{cases.Count}] {mark}  {c.Path}");
            if (c.Why is { Length: > 0 })
                Console.WriteLine($"      why {c.Why}");

            if (cand is not null)
            {
                Console.WriteLine($"      → {cand.Kind}"
                                  + (cand.App.Length > 0 ? $"「{cand.App}」" : "")
                                  + (cand.Category.Length > 0 ? $"/{cand.Category}" : "")
                                  + $" conf {cand.Confidence}  {cand.Rule}"
                                  + (cand.CatInferred ? "  [类别推断]" : "")
                                  + (cand.NameReview ? "  [名称待核]" : "")
                                  + (cand.Pattern.Length > 0 ? $"  pattern {cand.Pattern}" : ""));
            }
            else if (blockReason is not null)
            {
                Console.WriteLine($"      → 闸门拦下：{blockReason}");
            }
            else if (skipReason is not null)
            {
                Console.WriteLine($"      → 跳过：{skipReason}");
            }
            else
            {
                Console.WriteLine("      → 没有任何结果（这条路径既不在候选、也没被拦或跳过，检查夹具路径拼写）");
            }

            if (!ok)
                Console.WriteLine($"      期望不符：{string.Join("；", diffs)}");
        }

        Console.WriteLine();
        Console.WriteLine($"==== {cases.Count} 条：通过 {pass} / 失败 {cases.Count - pass}"
                          + $"（推导 {sw.ElapsedMilliseconds} ms，预算 {result.BudgetUsed}/{result.BudgetLimit}）====");

        if (failures.Count > 0)
        {
            Console.WriteLine();
            foreach (var f in failures)
                Console.WriteLine("  " + f);
            return 1;
        }

        return 0;
    }

    // ---------------------------------------------------------------- 断言

    private static (bool Ok, List<string> Diffs) Check(
        Expect e,
        DeriveCandidate? cand,
        string? blockReason,
        string? skipReason)
    {
        var diffs = new List<string>();

        if (e.Skipped == true)
        {
            if (cand is not null) diffs.Add($"期望跳过，实际出了候选（{cand.Kind} {cand.App}）");
            else if (blockReason is not null) diffs.Add($"期望跳过，实际被闸门拦下：{blockReason}");
            else if (skipReason is null) diffs.Add("期望跳过，实际没有任何结果");
            return (diffs.Count == 0, diffs);
        }

        if (e.Blocked is { Length: > 0 })
        {
            if (cand is not null) diffs.Add($"期望被 {e.Blocked} 拦下，实际出了候选（{cand.Kind} {cand.App}）");
            else if (blockReason is null) diffs.Add($"期望被 {e.Blocked} 拦下，实际没有被拦（{skipReason ?? "无结果"}）");
            else if (!blockReason.Contains(e.Blocked, StringComparison.Ordinal))
                diffs.Add($"期望被 {e.Blocked} 拦下，实际是：{blockReason}");
            return (diffs.Count == 0, diffs);
        }

        if (cand is null)
        {
            diffs.Add(blockReason is not null
                ? $"期望有候选，实际被闸门拦下：{blockReason}"
                : $"期望有候选，实际被跳过：{skipReason ?? "（无结果）"}");
            return (false, diffs);
        }

        if (e.Kind is { Length: > 0 } && cand.Kind != e.Kind)
            diffs.Add($"kind 期望 {e.Kind} 实际 {cand.Kind}");

        if (e.App is not null && cand.App != e.App)
            diffs.Add($"app 期望「{e.App}」实际「{cand.App}」");

        if (e.Cat is not null && cand.Category != e.Cat)
            diffs.Add($"cat 期望「{e.Cat}」实际「{cand.Category}」");

        if (e.Conf is { } conf && cand.Confidence != conf)
            diffs.Add($"conf 期望 {conf} 实际 {cand.Confidence}");

        if (e.ConfMin is { } confMin && cand.Confidence < confMin)
            diffs.Add($"conf 期望 ≥{confMin} 实际 {cand.Confidence}");

        if (e.Rule is { Length: > 0 } && cand.Rule != e.Rule)
            diffs.Add($"rule 期望「{e.Rule}」实际「{cand.Rule}」");

        if (e.Pattern is { Length: > 0 } && cand.Pattern != e.Pattern)
            diffs.Add($"pattern 期望「{e.Pattern}」实际「{cand.Pattern}」");

        if (e.Inferred is { } inf && cand.CatInferred != inf)
            diffs.Add($"catInferred 期望 {inf} 实际 {cand.CatInferred}");

        if (e.NameReview is { } nr && cand.NameReview != nr)
            diffs.Add($"nameReview 期望 {nr} 实际 {cand.NameReview}");

        return (diffs.Count == 0, diffs);
    }

    // ---------------------------------------------------------------- 导出

    private static void Emit(
        string outPath,
        string? note,
        List<Case> cases,
        IReadOnlyDictionary<string, DeriveCandidate> byPath,
        IReadOnlyDictionary<string, string> blocked,
        IReadOnlyDictionary<string, string> skipped)
    {
        using var fs = File.Create(outPath);
        // 不转义非 ASCII：夹具是给人改的，中文写成 \u5FAE\u4FE1 没法看
        using var w = new Utf8JsonWriter(fs, new JsonWriterOptions
        {
            Indented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

        w.WriteStartObject();
        w.WriteString("note", note ?? "本机推导回归夹具。路径是本机绝对路径，不进版本库。");
        w.WriteStartArray("cases");

        foreach (var c in cases)
        {
            var key = Norm(c.Path);
            w.WriteStartObject();
            w.WriteString("path", c.Path);
            w.WriteNumber("alloc", c.Alloc);
            if (c.Why is { Length: > 0 })
                w.WriteString("why", c.Why);

            byPath.TryGetValue(key, out var cand);
            blocked.TryGetValue(key, out var blockReason);
            skipped.TryGetValue(key, out var skipReason);

            w.WriteStartObject("expect");
            if (cand is not null)
            {
                w.WriteString("kind", cand.Kind);
                if (cand.App.Length > 0) w.WriteString("app", cand.App);
                if (cand.Category.Length > 0) w.WriteString("cat", cand.Category);
                w.WriteNumber("conf", cand.Confidence);
                w.WriteString("rule", cand.Rule);
                if (cand.CatInferred) w.WriteBoolean("inferred", true);
                if (cand.NameReview) w.WriteBoolean("nameReview", true);
                if (cand.Pattern.Length > 0) w.WriteString("pattern", cand.Pattern);
            }
            else if (blockReason is not null)
            {
                // 拦下原因形如 "E_CAT_UNKNOWN: 类别不在 categories 里：其他"，只取前面的码
                var code = blockReason.Split(':')[0].Trim();
                w.WriteString("blocked", code);
            }
            else if (skipReason is not null)
            {
                w.WriteBoolean("skipped", true);
            }
            else
            {
                w.WriteBoolean("skipped", true);
            }

            w.WriteEndObject();
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    // ---------------------------------------------------------------- 载入

    private static (AppMap Map, List<RuleEntry> Rules, Dictionary<string, IReadOnlyList<string>> Tree) LoadContext(
        string dbPath,
        bool useFingerprint)
    {
        if (!File.Exists(dbPath))
            throw new FileNotFoundException($"库不存在：{dbPath}");

        Panz.Core.Store.SqliteRuntime.EnsureInitialized();

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString();

        var categories = new List<string>();
        var rules = new List<RuleEntry>();
        var treeAcc = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        using (var conn = new SqliteConnection(connectionString))
        {
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT name FROM appmap_categories ORDER BY idx";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    categories.Add(reader.GetString(0));
            }

            using (var cmd = conn.CreateCommand())
            {
                // 不按卷过滤：夹具可能同时点名 C 盘和 D 盘。精确路径的 key 带盘符，跨卷不会撞。
                cmd.CommandText =
                    "SELECT key, is_pattern, form, app, cat, note FROM appmap_rules " +
                    "ORDER BY key COLLATE NOCASE, seq";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    rules.Add(new RuleEntry(
                        reader.GetString(0),
                        reader.GetInt32(1) != 0,
                        reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4),
                        reader.IsDBNull(5) ? null : reader.GetString(5)));
                }
            }

            // 目录树：与 Store.ReadDirTree 同一条 SQL（每卷根最新完成快照的并集）。
            // **必须给**：P1Resolver / P2Resolver 内部的 KidsOf 在 tree 为 null 时直接返回空，
            // 不回退实时枚举（只有 Deriver 自己那层回退）。不给树 = 所有递归判据失效，
            // 大目录会被误判成「本层没证据」，测出来的是一个生产里不存在的简化版推导。
            //
            // **别改回全表 JOIN**：dirs 只追加，卸载掉的目录行还在，会把已消失的兄弟目录
            // 算成现存（PF (x86)\MSI 的 MSI Center 就因此把「唯一子目录 → 壳」挡掉）。
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT p.path, c.path
                      FROM dir_metrics cm
                      JOIN dirs c ON c.id = cm.dir_id
                      JOIN dirs p ON p.id = c.parent_id
                     WHERE cm.snapshot_id IN (
                           SELECT MAX(id) FROM snapshots
                            WHERE status = 'done'
                              AND length(root) = 3
                              AND substr(root, 2, 1) = ':'
                            GROUP BY upper(substr(root, 1, 1)))
                    """;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var parent = Panz.Core.Store.Store.TreeKey(reader.GetString(0));
                    if (!treeAcc.TryGetValue(parent, out var kids))
                        treeAcc[parent] = kids = [];
                    kids.Add(reader.GetString(1));
                }
            }
        }

        var tree = new Dictionary<string, IReadOnlyList<string>>(treeAcc.Count, StringComparer.Ordinal);
        foreach (var (k, v) in treeAcc)
            tree[k] = v;

        // AppMap 没有公开的「从内存构造」入口，只有 Load(jsonPath)。拼一份最小 appmap 写到临时文件，
        // 再按生产口径载入（带指纹库）—— 比给规则表加一个测试专用构造函数干净。
        var tmpPath = Path.Combine(Path.GetTempPath(), "panz-derive-cases-appmap.json");
        using (var fs = File.Create(tmpPath))
        using (var w = new Utf8JsonWriter(fs))
        {
            w.WriteStartObject();

            w.WriteStartArray("categories");
            foreach (var c in categories)
                w.WriteStringValue(c);
            w.WriteEndArray();

            w.WriteStartArray("rules");
            foreach (var r in rules)
            {
                w.WriteStartObject();
                if (r.IsPattern) w.WriteString("pattern", r.Key);
                else w.WriteString("path", r.Key);
                if (!string.IsNullOrEmpty(r.App)) w.WriteString("app", r.App);
                if (!string.IsNullOrEmpty(r.Cat)) w.WriteString("cat", r.Cat);
                if (!string.IsNullOrEmpty(r.Note)) w.WriteString("note", r.Note);
                if (r.Form == "wide") w.WriteBoolean("wide", true);
                if (r.Form == "nonapp") w.WriteBoolean("nonapp", true);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteEndObject();
        }

        var map = AppMap.Load(tmpPath, useFingerprint ? Fingerprints.Shared : null);
        return (map, rules, tree);
    }

    /// <summary>
    /// 把库复制到隔离目录。目标比源新就跳过 —— 同一份夹具反复跑时省掉 343 MB 的重复写入，
    /// 源库真更新过（mtime 变了）才重拷。
    /// </summary>
    /// <summary>
    /// 清空临时库的规则，返回清掉的条数。
    ///
    /// 临时库的意义是「只留真实数据，不留人工结论」：规则是用户教过它的东西，
    /// 留着就分不清某个候选是推导出来的还是规则已经写好的。类别表保留 ——
    /// 它是候选合法性的判据（`E_CAT_UNKNOWN`），清掉整批候选都会被闸门拦下。
    /// 目录树也保留，理由见 <see cref="LoadContext"/> 里那段。
    /// </summary>
    private static int PurgeRules(string dbPath)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false,
        }.ToString());
        conn.Open();

        using var cmd = conn.CreateCommand();

        cmd.CommandText = "SELECT COUNT(*) FROM appmap_rules";
        var raw = cmd.ExecuteScalar();
        var count = raw is null or DBNull ? 0 : Convert.ToInt32(raw);

        cmd.CommandText = "DELETE FROM appmap_rules";
        cmd.ExecuteNonQuery();

        return count;
    }

    private static void CopyDatabase(string source, string target)
    {
        if (File.Exists(target)
            && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(source))
            return;

        File.Copy(source, target, overwrite: true);

        // WAL 里可能还有没 checkpoint 的最新提交，只拷主文件会读到旧状态
        foreach (var suffix in new[] { "-wal", "-shm" })
            if (File.Exists(source + suffix))
                File.Copy(source + suffix, target + suffix, overwrite: true);
    }

    private static string RefreshEvidence(string dir)
    {
        try
        {
            // 夹具每次重采：7 天 TTL 缓存会在「刚装/刚卸应用」后给出过期的卸载项与 AppX
            // （真实扫描 pending 非空时也是 forceRefresh: true；夹具测的就是当前机器。）
            var refresh = EvidenceCollector.EnsureFresh(dir, forceRefresh: true);
            return refresh.Describe();
        }
        catch (Exception ex)
        {
            return "采集失败（" + ex.Message + "），按现有文件跑";
        }
    }

    private static List<Case> LoadCases(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = doc.RootElement;

        if (!root.TryGetProperty("cases", out var array) || array.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("缺少 cases 数组");

        var list = new List<Case>();
        foreach (var item in array.EnumerateArray())
        {
            // 正斜杠归一化：手写夹具时很容易写成 d:/games，evidence 与规则表都是反斜杠，
            // 不换就一条都匹配不上（AGENTS.md §3 记过同一个坑）。
            var p = Str(item, "path").Replace('/', '\\');
            if (p.Length == 0)
                continue;

            var alloc = Long(item, "alloc") ?? DefaultAlloc;
            var expect = new Expect();

            if (item.TryGetProperty("expect", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                expect.Kind = StrOrNull(e, "kind");
                expect.App = StrOrNull(e, "app");
                expect.Cat = StrOrNull(e, "cat");
                expect.Rule = StrOrNull(e, "rule");
                expect.Pattern = StrOrNull(e, "pattern");
                expect.Blocked = StrOrNull(e, "blocked");
                expect.Conf = Int(e, "conf");
                expect.ConfMin = Int(e, "confMin");
                expect.Inferred = BoolOrNull(e, "inferred");
                expect.NameReview = BoolOrNull(e, "nameReview");
                expect.Skipped = BoolOrNull(e, "skipped");
            }

            list.Add(new Case(p, alloc, Str(item, "why"), expect));
        }

        return list;
    }

    /// <summary>
    /// 夹具路径撞上既有规则的地方。**只看用户规则，不看指纹库** —— 指纹里有几百条出厂条目，
    /// 混进来就成了刷屏噪音；而「用户自己刚加的那条规则」才是夹具作者真正会忽略的干扰源。
    ///
    /// 只提示不阻断：有人就是要测闸门，那时 expect 写 <c>blocked</c> 才是对的。
    /// </summary>
    private static List<string> FindCollisions(List<Case> cases, List<RuleEntry> rules)
    {
        var list = new List<string>();

        bool Hit(RuleEntry r, string path)
            => r.IsPattern
                ? PathGlob.IsMatch(path, Norm(r.Key))
                : string.Equals(path, Norm(r.Key), StringComparison.Ordinal);

        foreach (var c in cases)
        {
            var key = Norm(c.Path);

            var self = rules.FirstOrDefault(r => Hit(r, key));
            if (self is not null)
            {
                var what = self.App is { Length: > 0 } app
                    ? $"「{app}」"
                    : self.Form == "wide" ? "（wide）" : "（nonapp）";

                list.Add($"{c.Path}\n          "
                         + (self.IsPattern
                             ? $"已有 pattern 规则{what}。闸门只查精确规则，推导结论照常产出；但生产里这条路径不会进 pending——测它没有意义"
                             : $"已有精确规则{what}。推导出的候选会被 E_DUP_PATH 拦下，结果里只能看到闸门"));
                continue;
            }

            var cursor = key;
            for (var guard = 0; guard < 40; guard++)
            {
                var slash = cursor.LastIndexOf('\\');
                if (slash <= 2)
                    break;

                cursor = cursor[..slash];

                // wide 祖先不封闭（App 为空），子目录照常判 —— 那正是 wide 的语义
                var ancestor = rules.FirstOrDefault(r => Hit(r, cursor) && r.App is { Length: > 0 });
                if (ancestor is null)
                    continue;

                list.Add($"{c.Path}\n          祖先 {cursor} 已有应用规则「{ancestor.App}」，"
                         + "候选会被 E_ANCESTOR_SEALED 拦下");
                break;
            }
        }

        return list;
    }

    private static string FindDefaultCases()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.CurrentDirectory, "tools", "Panz.DeriveCases", "cases.local.json"),
            Path.Combine(AppContext.BaseDirectory, "cases.local.json"),
            Path.Combine(Environment.CurrentDirectory, "cases.local.json"),
        };

        foreach (var c in candidates)
            if (File.Exists(c))
                return c;

        return candidates[0];
    }

    private static string Norm(string path)
        => path.Trim().Replace('/', '\\').ToLowerInvariant().TrimEnd('\\');

    private static string? ReadNote(string casesPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(casesPath));
            var note = StrOrNull(doc.RootElement, "note");
            return string.IsNullOrWhiteSpace(note) ? null : note;
        }
        catch
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- 参数与 JSON 小工具

    private static string? Opt(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (!args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            var value = args[i + 1];
            // 下一个是开关 → 这个参数没给值。三处参数解析（App / Cli / 这里）必须同一口径，
            // 否则「值里混进开关名」只在其中一处不会报错，而垃圾目录照样建出来。
            if (value.StartsWith("--", StringComparison.Ordinal)) return null;
            return value;
        }

        return null;
    }

    private static string Str(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    private static string? StrOrNull(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static long? Long(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? n
            : null;

    private static int? Int(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n
            : null;

    private static bool? BoolOrNull(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean()
            : null;

    private static void Usage()
    {
        Console.WriteLine("""
            推导层回归测试（真实目录树、真实证据、真实 exe 扫描；规则与指纹默认不参与）

              dotnet run --project tools/Panz.DeriveCases [选项]

              --cases <file>     夹具路径，默认 tools/Panz.DeriveCases/cases.local.json
              --db <file>        默认 %LOCALAPPDATA%\Winshir\Panz\panz.db。隔离模式下表示「复制哪份库」
              --no-temp          不隔离：直接读生产库（只读）、用生产证据与日志目录。
                                 不加就是隔离跑，库复制到 %TEMP%\panz-derive-test 并清空 appmap_rules
              --data-dir <dir>   隔离目录换位置（默认 %TEMP%\panz-derive-test）
              --fingerprint      启用出厂指纹条目。默认禁用 —— 那批条目会让「推导判出来」
                                 和「指纹直接给答案」混在一起
              --evidence <dir>   证据目录，默认隔离目录下的 evidence（生产库那份不碰）
              --no-collect       不重采证据，只用现有三个 json（默认每次重采：卸载项 / AppX / 快捷方式）
              --print all|fail|none   打印粒度，默认 all
              --emit <file>      把当前实际结果导成夹具骨架（不给则正常比对）
              --help

            夹具格式见 cases.example.json。期望值只写你关心的字段，没写的不断言。
            退出码：0 全过 / 1 有失败 / 2 夹具或环境有问题。
            """);
    }

    private sealed record Case(string Path, long Alloc, string? Why, Expect Expect);

    /// <summary>规则表的一行。夹具预警要用它区分「用户规则」与「指纹库」——前者才是夹具自己撞上的。</summary>
    private sealed record RuleEntry(string Key, bool IsPattern, string Form, string? App, string? Cat, string? Note);

    private sealed class Expect
    {
        public string? Kind { get; set; }
        public string? App { get; set; }
        public string? Cat { get; set; }
        public string? Rule { get; set; }
        public string? Pattern { get; set; }
        public string? Blocked { get; set; }
        public int? Conf { get; set; }
        public int? ConfMin { get; set; }
        public bool? Inferred { get; set; }
        public bool? NameReview { get; set; }
        public bool? Skipped { get; set; }
    }
}
