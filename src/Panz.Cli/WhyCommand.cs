using System.Text;
using Panz.Core;
using Panz.Core.Rules;
using Panz.Core.Rules.Derive;
using Panz.Core.Rules.Fingerprint;
using Panz.Core.Store;
using Panz.Cli.Util;

namespace Panz.Cli;

/// <summary>
/// why：一个目录为什么被判成这样。
///
/// 以前要看结论只能 <c>store dump-pending</c> / <c>store dump-attribution</c> 全量导出来 grep，
/// 而且导出来的是「结果」，看不到是规则判的还是推导判的、命中的是哪一条。
/// 这条命令把一次判读需要的五样东西摆在一起：
///
///   · 客观数据 —— 最新快照里的占用 / 自身 / 文件数 / 变化（口径跟面板一致：去重后的 alloc）
///   · 最终归属 —— form / app / category
///   · 待复核 —— 在不在清单里，在的话把 reason（判据 + 置信度 + 层标识）原样打出来
///   · 规则 —— 命中的精确规则 / 通配规则（规则优先于推导，也优先于指纹）
///   · 指纹 —— 命中的是哪条出厂条目、给了什么结论
///
/// **不重跑推导。** 推导要看证据层（卸载项 / AppX / 快捷方式）+ 整棵目录树 + exe 版本资源，
/// 现场重跑一遍等于把一次扫描的开销搬进一条查询命令，而且结论未必跟库里那份一致
/// （证据快照会过期）。所以这里只读库里已经落盘的东西：有结论就解释结论，
/// 进 pending 就把当时记下的理由打出来 —— 那行 reason 本来就是推导写的。
///
/// <c>--exe</c> 是唯一会碰盘的动作：扫本层 exe 版本资源，回答「exe 到底拿到没有」。
/// 默认不开 —— 只读库的命令不该顺手 IO 一棵不知道多大的目录。
/// </summary>
internal static class WhyCommand
{
    private const int DefaultKids = 5;

    public static int Run(string[] args)
    {
        var paths = new List<string>();
        string? dbArg = null;
        var withExe = false;
        var withJson = false;
        var kids = DefaultKids;

        for (var i = 1; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--db")
            {
                if (i + 1 < args.Length) dbArg = args[++i];
                continue;
            }
            if (a == "--exe")
            {
                withExe = true;
                continue;
            }
            if (a == "--json")
            {
                withJson = true;
                continue;
            }
            if (a == "--kids")
            {
                if (i + 1 < args.Length && int.TryParse(args[i + 1], out var n))
                {
                    kids = Math.Max(0, n);
                    i++;
                }
                continue;
            }
            // Main 已经消费过（数据根）或已经接管（控制台重定向），这里只跳过它们的值
            if (a is "--data-dir" or "--out")
            {
                i++;
                continue;
            }
            if (a.StartsWith("--", StringComparison.Ordinal))
                continue;
            paths.Add(a);
        }

        if (paths.Count == 0)
        {
            Console.Error.WriteLine("usage: panzcli why <path>... [--db <panz.db>] [--json] [--exe] [--kids N]");
            Console.Error.WriteLine("  一个目录为什么被判成这样：占用 / 归属 / 待复核理由 / 命中的规则 / 指纹");
            Console.Error.WriteLine("  --json   单行 JSON（字段：path / volume / valid / snapshot / dir / pending / rules / fingerprint；--exe 时多 exe）");
            Console.Error.WriteLine("  --exe    额外扫本层 exe 版本资源（会碰盘，回答「exe 拿到没有」）");
            Console.Error.WriteLine("  --kids N 列几个子目录（默认 5，0 = 不列；只影响文本输出）");
            return 1;
        }

        var db = Path.GetFullPath(dbArg ?? AppPaths.Db);

        // Store.Open 会**建库 + 跑迁移**。查一条目录不该顺手造出一个空库，
        // 所以先判存在 —— 路径打错时最怕看到的是「查不到」，而不是「这里本来就没库」。
        if (!File.Exists(db))
        {
            Console.Error.WriteLine($"没有库：{db}");
            Console.Error.WriteLine("先用客户端扫一次盘，或用 --db / --data-dir 指到别的库。");
            return 2;
        }

        using var store = Store.Open(db);
        var facts = new VolumeFacts(store);

        if (withJson)
        {
            var sb = new StringBuilder(1 << 10);
            sb.Append("{\"items\":[");
            for (var i = 0; i < paths.Count; i++)
            {
                if (i > 0) sb.Append(',');
                AppendJsonItem(sb, facts, paths[i], withExe);
            }
            sb.Append("]}");
            Console.WriteLine(sb.ToString());
            return 0;
        }

        for (var i = 0; i < paths.Count; i++)
        {
            if (i > 0) Console.WriteLine();
            Print(facts, paths[i], withExe, kids);
        }

        return 0;
    }

    // ---------------- --json（G3：单行紧凑，字段固定） ----------------

    /// <summary>
    /// 一个路径的 JSON 条目：
    /// <c>{"path","volume","valid","snapshot","dir","pending","rules","fingerprint"[,"exe"]}</c>。
    /// 非法路径（含盘符冒号后缺反斜杠的 <c>C:Users</c>）只有 <c>path/volume/valid/error</c>；没有库不在这里处理（调用方先报 stderr exit 2）。
    /// </summary>
    private static void AppendJsonItem(StringBuilder sb, VolumeFacts facts, string raw, bool withExe)
    {
        var path = CleanPath(raw);
        var formatError = PathFormatError(path);
        if (formatError is not null)
        {
            sb.Append("{\"path\":").Append(JsonOut.Quote(path))
              .Append(",\"volume\":").Append(JsonOut.Quote(string.Empty))
              .Append(",\"valid\":false")
              .Append(",\"error\":").Append(JsonOut.Quote(formatError))
              .Append('}');
            return;
        }

        var vol = char.ToUpperInvariant(path[0]).ToString();
        var bundle = facts.Of(vol);

        sb.Append("{\"path\":").Append(JsonOut.Quote(path))
          .Append(",\"volume\":").Append(JsonOut.Quote(vol))
          .Append(",\"valid\":true");

        // snapshot
        if (bundle is null || bundle.SnapshotId is null)
            sb.Append(",\"snapshot\":null");
        else
            sb.Append(",\"snapshot\":{\"id\":").Append(JsonOut.Int(bundle.SnapshotId.Value))
              .Append(",\"startedAt\":").Append(JsonOut.Quote(bundle.StartedAt)).Append('}');

        // dir
        var dir = FindDir(bundle, path);
        sb.Append(",\"dir\":{");
        if (dir is { } d)
        {
            sb.Append("\"found\":true")
              .Append(",\"alloc\":").Append(JsonOut.Int(d.Alloc))
              .Append(",\"selfAlloc\":").Append(JsonOut.Int(d.SelfAlloc))
              .Append(",\"files\":").Append(JsonOut.Int(d.FileCount))
              .Append(",\"delta\":").Append(JsonOut.NullableInt(d.Delta))
              .Append(",\"denied\":").Append(JsonOut.Bool(d.Denied))
              .Append(",\"selfDenied\":").Append(JsonOut.Bool(d.SelfDenied))
              .Append(",\"form\":").Append(JsonOut.Quote(d.Form))
              .Append(",\"app\":").Append(StrOrNull(d.AppId))
              .Append(",\"category\":").Append(JsonOut.Quote(d.CategoryId));
        }
        else
        {
            sb.Append("\"found\":false,\"alloc\":0,\"selfAlloc\":0,\"files\":0,\"delta\":null")
              .Append(",\"denied\":false,\"selfDenied\":false,\"form\":\"\",\"app\":null,\"category\":\"\"");
        }
        sb.Append('}');

        // pending（pending_items 自己的结论/建议列，不是生效归属）
        var pending = bundle?.Pending.FirstOrDefault(
            p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase));
        sb.Append(",\"pending\":{");
        if (pending is { Path: { Length: > 0 } } row)
        {
            sb.Append("\"present\":true")
              .Append(",\"form\":").Append(StrOrNull(row.Form))
              .Append(",\"app\":").Append(StrOrNull(row.App))
              .Append(",\"category\":").Append(StrOrNull(row.Cat))
              .Append(",\"note\":").Append(JsonOut.Quote(row.Note ?? string.Empty))
              .Append(",\"reason\":").Append(JsonOut.Quote(row.Reason ?? string.Empty));
        }
        else
        {
            sb.Append("\"present\":false,\"form\":null,\"app\":null,\"category\":null,\"note\":\"\",\"reason\":\"\"");
        }
        sb.Append('}');

        // rules：精确 / 通配
        var key = Store.NormalizePendingKey(path);
        var exact = new List<AppMapRuleRow>();
        var patterns = new List<AppMapRuleRow>();
        foreach (var rule in bundle?.Rules ?? [])
        {
            if (!rule.IsPattern)
            {
                if (Store.NormalizePendingKey(rule.Key) == key) exact.Add(rule);
                continue;
            }
            try
            {
                if (PathGlob.IsMatch(key, Store.NormalizePendingKey(rule.Key))) patterns.Add(rule);
            }
            catch (ArgumentException)
            {
                // 非法模式：规则页保存时会被拒，这里当作不命中
            }
        }
        sb.Append(",\"rules\":{\"exact\":[");
        AppendJsonRules(sb, exact);
        sb.Append("],\"pattern\":[");
        AppendJsonRules(sb, patterns);
        sb.Append("]}");

        // fingerprint
        sb.Append(",\"fingerprint\":{");
        try
        {
            var fdb = Fingerprints.Shared;
            if (fdb.TryMatch(path, out var entry))
            {
                sb.Append("\"hit\":true,\"key\":").Append(JsonOut.Quote(entry.Key))
                  .Append(",\"form\":").Append(StrOrNull(entry.Form))
                  .Append(",\"app\":").Append(StrOrNull(entry.App))
                  .Append(",\"category\":").Append(StrOrNull(entry.Category))
                  .Append(",\"score\":").Append(JsonOut.Int(entry.Score))
                  .Append(",\"note\":").Append(StrOrNull(entry.Note))
                  .Append(",\"source\":").Append(JsonOut.Quote(fdb.Source))
                  .Append(",\"entries\":").Append(JsonOut.Int(fdb.Entries.Count));
            }
            else
            {
                sb.Append("\"hit\":false,\"key\":null,\"form\":null,\"app\":null,\"category\":null,\"score\":0,\"note\":null")
                  .Append(",\"source\":").Append(JsonOut.Quote(fdb.Source))
                  .Append(",\"entries\":").Append(JsonOut.Int(fdb.Entries.Count));
            }
        }
        catch (Exception ex)
        {
            // 加载失败是刻意抛的（空库比崩溃更难发现），JSON 里给 error，别把整条命令弄崩
            sb.Append("\"hit\":false,\"key\":null,\"form\":null,\"app\":null,\"category\":null,\"score\":0,\"note\":null")
              .Append(",\"source\":\"\",\"entries\":0,\"error\":").Append(JsonOut.Quote(ex.Message));
        }
        sb.Append('}');

        // exe（只有 --exe 才碰盘）
        if (withExe)
        {
            sb.Append(",\"exe\":{");
            if (!Directory.Exists(path))
            {
                sb.Append("\"scanned\":false,\"seen\":0,\"read\":0,\"truncated\":false,\"dominantProduct\":null")
                  .Append(",\"groups\":[],\"error\":").Append(JsonOut.Quote("目录不存在，没法扫"));
            }
            else
            {
                try
                {
                    var meta = ExeScanner.Scan(path, maxDepth: 1);
                    if (meta.Skipped == -1)
                    {
                        sb.Append("\"scanned\":false,\"seen\":0,\"read\":0,\"truncated\":false,\"dominantProduct\":null")
                          .Append(",\"groups\":[],\"error\":")
                          .Append(JsonOut.Quote("云同步目录，按口径不扫（会把文件拉下来）"));
                    }
                    else
                    {
                        sb.Append("\"scanned\":true,\"seen\":").Append(JsonOut.Int(meta.ExeSeen))
                          .Append(",\"read\":").Append(JsonOut.Int(meta.ExeRead))
                          .Append(",\"truncated\":").Append(JsonOut.Bool(meta.Truncated))
                          .Append(",\"dominantProduct\":").Append(StrOrNull(meta.DominantProduct))
                          .Append(",\"groups\":[");
                        for (var i = 0; i < meta.Groups.Count; i++)
                        {
                            if (i > 0) sb.Append(',');
                            var g = meta.Groups[i];
                            var name = string.IsNullOrEmpty(g.Product) ? g.Company : g.Product;
                            sb.Append("{\"name\":").Append(JsonOut.Quote(name))
                              .Append(",\"company\":").Append(JsonOut.Quote(g.Company))
                              .Append(",\"product\":").Append(JsonOut.Quote(g.Product))
                              .Append(",\"version\":").Append(JsonOut.Quote(g.Version))
                              .Append(",\"files\":").Append(JsonOut.Int(g.Files))
                              .Append(",\"bytes\":").Append(JsonOut.Int(g.Bytes))
                              .Append('}');
                        }
                        sb.Append("],\"error\":null");
                    }
                }
                catch (Exception ex)
                {
                    sb.Append("\"scanned\":false,\"seen\":0,\"read\":0,\"truncated\":false,\"dominantProduct\":null")
                      .Append(",\"groups\":[],\"error\":").Append(JsonOut.Quote(ex.Message));
                }
            }
            sb.Append('}');
        }

        sb.Append('}');
    }

    private static void AppendJsonRules(StringBuilder sb, List<AppMapRuleRow> rules)
    {
        for (var i = 0; i < rules.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var rule = rules[i];
            sb.Append("{\"key\":").Append(JsonOut.Quote(rule.Key))
              .Append(",\"form\":").Append(JsonOut.Quote(rule.Form))
              .Append(",\"app\":").Append(StrOrNull(rule.App))
              .Append(",\"category\":").Append(StrOrNull(rule.Cat))
              .Append(",\"note\":").Append(StrOrNull(rule.Note))
              .Append(",\"source\":").Append(JsonOut.Quote(rule.Source))
              .Append('}');
        }
    }

    private static string StrOrNull(string? value)
        => string.IsNullOrEmpty(value) ? "null" : JsonOut.Quote(value);

    private static void Print(VolumeFacts facts, string raw, bool withExe, int kids)
    {
        var path = CleanPath(raw);
        Console.WriteLine($"路径     {path}");

        var formatError = PathFormatError(path);
        if (formatError is not null)
        {
            Console.WriteLine($"         ⚠ {formatError}");
            return;
        }

        var vol = char.ToUpperInvariant(path[0]).ToString();
        var bundle = facts.Of(vol);
        Console.WriteLine($"卷       {vol}");

        if (bundle is null || bundle.SnapshotId is null)
        {
            Console.WriteLine("快照     无 —— 这个卷还没有完成的快照（先扫一次盘）");
        }
        else
        {
            Console.WriteLine($"快照     #{bundle.SnapshotId}  {FormatStamp(bundle.StartedAt)}");
        }

        var dir = FindDir(bundle, path);
        PrintDir(dir, bundle, kids);
        PrintPending(bundle, path);
        PrintRules(bundle, path);
        PrintFingerprint(path);
        if (withExe) PrintExe(path);
    }

    private static void PrintDir(SnapshotDirRow? found, VolumeFacts.Bundle? bundle, int kids)
    {
        if (found is not { } dir)
        {
            // 三种正常原因，说不清就会让人以为命令坏了
            Console.WriteLine("目录     不在最新快照里（低于采集门槛 / 已删除 / 路径写错）");
            return;
        }

        var denied = dir.Denied ? "   枚举被拒（子树不完整）" : string.Empty;
        Console.WriteLine($"目录     占用 {Size(dir.Alloc)}   自身 {Size(dir.SelfAlloc)}"
                          + $"   {dir.FileCount:N0} 个文件{denied}");

        if (dir.Delta is { } delta && delta != 0)
            Console.WriteLine($"变化     {Signed(delta)}（跟同口径的上一份比）");

        // 待复核行**还没有归属**（判完才会落 dir_attribution），这时显示「未归类」
        // 容易被当成「判成未归类了」。pending 自己会带推导建议，看下一行。
        var assigned = !string.IsNullOrEmpty(dir.AppId) || !string.IsNullOrEmpty(dir.CategoryId);
        var formText = assigned || !string.IsNullOrEmpty(dir.Form) && dir.Form != "none"
            ? FormName(dir.Form)
            : "未落库";
        Console.WriteLine($"归属     {formText}"
                          + $"   app={Dash(dir.AppId)}   category={Dash(dir.CategoryId)}");

        if (kids <= 0 || bundle is null) return;

        var children = bundle.Dirs
            .Where(d => d.ParentId == dir.DirId)
            .OrderByDescending(d => d.Alloc)
            .Take(kids + 1)
            .ToList();
        if (children.Count == 0) return;

        // 多取一条只为判断「还有更多」，不把整排在终端打成一堵墙
        var more = children.Count > kids;
        if (more) children.RemoveAt(children.Count - 1);

        var text = string.Join("  /  ", children.Select(d => $"{LeafOf(d.Path)} {Size(d.Alloc)}"));
        Console.WriteLine($"子目录   {text}{(more ? "  …" : string.Empty)}");
    }

    private static string LeafOf(string path)
    {
        var trimmed = path.TrimEnd((char)92);
        var cut = trimmed.LastIndexOf((char)92);
        return cut >= 0 && cut + 1 < trimmed.Length ? trimmed[(cut + 1)..] : trimmed;
    }

    private static void PrintPending(VolumeFacts.Bundle? bundle, string path)
    {
        // 待复核按路径存（migration 006 起不挂 snapshot_id），所以跟快照无关 ——
        // 目录已经不在快照里了，它的 pending 行也可能还在（等用户删）。
        var pending = bundle?.Pending.FirstOrDefault(
            p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase));

        // record struct 的 default 里 Path 是 null，不能用「找不到」的空值语义去判别的东西
        if (pending is not { Path: { Length: > 0 } } row)
        {
            Console.WriteLine("待复核   否 —— 不在清单里（要么已经有结论，要么没到待复核门槛）");
            return;
        }

        Console.WriteLine($"待复核   是   form={FormName(row.Form)}"
                          + $"   app={Dash(row.App)}   cat={Dash(row.Cat)}");

        // note 才是推导写的判据（含置信度和层标识）；reason 那一列是 PendingScan 填的
        // 固定串「未归入任何主体」，只有当它被换成别的内容时才值得打出来。
        // 旧库里的行还存着改名前的「未归入任何应用」，一样按缺省处理，别当成「换了原因」。
        if (!string.IsNullOrWhiteSpace(row.Note))
            Console.WriteLine($"判据     {row.Note}");
        if (!string.IsNullOrWhiteSpace(row.Reason)
            && row.Reason != "未归入任何主体"
            && row.Reason != "未归入任何应用")
            Console.WriteLine($"入列原因 {row.Reason}");
    }

    private static void PrintRules(VolumeFacts.Bundle? bundle, string path)
    {
        var key = Store.NormalizePendingKey(path);
        var exact = new List<AppMapRuleRow>();
        var patterns = new List<AppMapRuleRow>();

        foreach (var rule in bundle?.Rules ?? [])
        {
            if (!rule.IsPattern)
            {
                if (Store.NormalizePendingKey(rule.Key) == key) exact.Add(rule);
                continue;
            }

            // 规则是用户手写的，写坏了不该让整条命令崩 —— 这条跳过就行
            try
            {
                if (PathGlob.IsMatch(key, Store.NormalizePendingKey(rule.Key))) patterns.Add(rule);
            }
            catch (ArgumentException)
            {
                // 非法模式：规则页保存时会被拒，这里当作不命中
            }
        }

        if (exact.Count == 0 && patterns.Count == 0)
        {
            Console.WriteLine("规则     无 —— 精确 / 通配都没命中（结论只能来自推导或指纹）");
            return;
        }

        foreach (var rule in exact) Console.WriteLine($"规则     精确 {rule.Key} → {Describe(rule)}");
        foreach (var rule in patterns) Console.WriteLine($"规则     通配 {rule.Key} → {Describe(rule)}");
    }

    private static void PrintFingerprint(string path)
    {
        FingerprintDb db;
        try
        {
            db = Fingerprints.Shared;
        }
        catch (Exception ex)
        {
            // 加载失败是刻意抛的（空库比崩溃更难发现），这里只报告，别把 why 一起弄崩
            Console.WriteLine($"指纹     库加载失败：{ex.Message}");
            return;
        }

        if (db.TryMatch(path, out var entry))
        {
            Console.WriteLine($"指纹     命中 {entry.Key}   form={FormName(entry.Form)}"
                              + $"   app={Dash(entry.App)}   cat={Dash(entry.Category)}   score={entry.Score}");
            if (!string.IsNullOrWhiteSpace(entry.Note))
                Console.WriteLine($"         {entry.Note}");
            return;
        }

        Console.WriteLine($"指纹     未命中（库 {db.Entries.Count} 条 · {db.Source}）");
    }

    /// <summary>
    /// 本层 exe 的版本资源。这回答的是「推不出来是不是因为 exe 没读到」——
    /// <c>ExeRead</c> 比 <c>ExeSeen</c> 小，就是有 exe 读不到版本资源（占用中 / 无签名资源 / 权限）。
    /// </summary>
    private static void PrintExe(string path)
    {
        if (!Directory.Exists(path))
        {
            Console.WriteLine("exe      目录不存在，没法扫");
            return;
        }

        ExeMetadata meta;
        try
        {
            meta = ExeScanner.Scan(path, maxDepth: 1);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"exe      扫描失败：{ex.Message}");
            return;
        }

        if (meta.Skipped == -1)
        {
            Console.WriteLine("exe      云同步目录，按口径不扫（会把文件拉下来）");
            return;
        }

        Console.WriteLine($"exe      本层 {meta.ExeSeen} 个 exe，读到 {meta.ExeRead} 个版本资源"
                          + (meta.Truncated ? "（已截断）" : string.Empty));

        foreach (var group in meta.Groups.OrderByDescending(g => g.Files).Take(5))
        {
            var name = string.IsNullOrEmpty(group.Product) ? group.Company : group.Product;
            Console.WriteLine($"         {Dash(name)}  {group.Files} 个  {Size(group.Bytes)}"
                              + (string.IsNullOrEmpty(group.Version) ? string.Empty : $"  v{group.Version}"));
        }

        if (!string.IsNullOrWhiteSpace(meta.DominantProduct))
            Console.WriteLine($"         主导产品「{meta.DominantProduct}」（同族判据看它）");
    }

    /* ---------- 读库 ---------- */

    /// <summary>
    /// 按卷缓存一份「最新快照 + 待复核 + 规则」。
    ///
    /// 整份 <c>ReadSnapshotDirs</c> 一次读进来（8 万行量级、几百毫秒），
    /// 而不是给单条路径加一个专用查询 —— 理由有两个：
    ///   · 归属的 form 不在 <c>ReadDirFacts</c> 里，补它就要动那条给 AI 取证用的记录类型；
    ///   · 子目录清单本来就要按 parent 反查，单条查询还得再开一条 SQL。
    /// 一条命令查一个目录，这点开销看不出来；查一串同卷目录只读一次。
    /// </summary>
    private sealed class VolumeFacts
    {
        private readonly Store _store;
        private readonly Dictionary<string, Bundle?> _cache = new(StringComparer.Ordinal);

        public VolumeFacts(Store store) => _store = store;

        public Bundle? Of(string vol)
        {
            if (_cache.TryGetValue(vol, out var hit)) return hit;
            var loaded = Load(vol);
            _cache[vol] = loaded;
            return loaded;
        }

        private Bundle? Load(string vol)
        {
            var snapId = _store.LatestDoneSnapshotIdForVolume(vol);
            var rules = _store.ReadAppMapRules(vol);
            var pending = _store.ReadPendingAll();

            if (snapId is null)
                return new Bundle(null, string.Empty, [], pending, rules);

            // 卷根带尾斜杠：ListDoneSnapshots 只按 root 前缀匹配
            var startedAt = _store.ListDoneSnapshots(vol + ":" + (char)92)
                .FirstOrDefault(s => s.Id == snapId.Value).StartedAt ?? string.Empty;

            return new Bundle(snapId, startedAt, _store.ReadSnapshotDirs(snapId.Value), pending, rules);
        }

        public sealed record Bundle(
            long? SnapshotId,
            string StartedAt,
            IReadOnlyList<SnapshotDirRow> Dirs,
            IReadOnlyList<PendingRow> Pending,
            IReadOnlyList<AppMapRuleRow> Rules);
    }

    /* ---------- 小工具 ---------- */

    private static SnapshotDirRow? FindDir(VolumeFacts.Bundle? bundle, string path)
    {
        if (bundle is null) return null;
        foreach (var dir in bundle.Dirs)
            if (string.Equals(dir.Path, path, StringComparison.OrdinalIgnoreCase))
                return dir;
        return null;
    }

    /// <summary>
    /// 归一化显示用路径：正斜杠折反斜杠、盘符大写、去尾反斜杠（卷根保留 <c>C:\</c>）。
    /// **不改大小写** —— 显示要跟资源管理器里看到的一致，比对时才另行折成小写。
    /// <c>pending apply</c> 的路径规范化走同一条（「路径规范化同 why」）。
    /// <para>
    /// 开头的 <c>~</c>（查询输出把家目录折叠成 <c>~</c>）按当前用户主目录展开 ——
    /// 查询结果里的路径要能直接喂回 <c>why</c> / <c>pending apply</c>，不展开就往返断了。
    /// </para>
    /// </summary>
    internal static string CleanPath(string raw)
    {
        var s = (raw ?? string.Empty).Trim().Trim('"', '\'');
        if (s.Length == 0) return s;

        s = s.Replace('/', (char)92);
        while (s.Contains(new string((char)92, 2), StringComparison.Ordinal))
            s = s.Replace(new string((char)92, 2), new string((char)92, 1), StringComparison.Ordinal);

        if (s == "~" || s.StartsWith("~" + (char)92, StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd((char)92);
            if (home.Length > 0)
                s = home + s[1..];
        }

        if (s.Length >= 2 && s[1] == ':')
            s = char.ToUpperInvariant(s[0]) + s[1..];

        while (s.Length > 3 && s.EndsWith((char)92)) s = s[..^1];
        return s;
    }

    /// <summary>
    /// 路径格式校验（输入是 <see cref="CleanPath"/> 之后的路径；<c>tree</c> / <c>why</c> / <c>pending apply</c> 共用）：
    ///   · 合法 <c>X:\…</c>（卷根 <c>C:\</c> 也算）→ null；
    ///   · 盘符冒号后缺反斜杠（<c>C:Users</c> / <c>C:</c> / <c>C:Users\Foo</c> —— 常见于 bash 把 <c>\U</c> 吃掉）→
    ///     新提示（应为 <c>C:\Users</c> + bash 单引号 / 正斜杠写法）；
    ///   · 其它（空串 / 无盘符 / UNC / 相对路径）→「只认盘符路径…」旧提示。
    ///
    /// **只报错、不自动猜补**：<c>C:foo</c> 是合法的 Windows 驱动器相对路径，不能当绝对路径继续跑。
    /// </summary>
    internal static string? PathFormatError(string cleanedPath)
    {
        var p = cleanedPath ?? string.Empty;
        if (p.Length >= 3 && char.IsLetter(p[0]) && p[1] == ':' && p[2] == '\\')
            return null;

        if (p.Length >= 2 && p[1] == ':')
        {
            var fixedPath = p[..2] + "\\" + p[2..];
            var slash = fixedPath.Replace('\\', '/');
            return $"路径缺少分隔符：{p}（应为 {fixedPath}；bash 里请加单引号 '{fixedPath}' 或用正斜杠 {slash}）";
        }

        return "只认盘符路径（C:\\…），UNC / 相对路径查不了";
    }

    private static string FormName(string? form) => form switch
    {
        "app" => "主体",
        "wide" => "容器",
        "nonapp" => "杂项",
        "scatter" => "零散目录",
        "none" => "未归类",
        null or "" => "未判定",
        _ => form,
    };

    private static string Describe(AppMapRuleRow rule)
    {
        var form = FormName(rule.Form);
        var who = string.IsNullOrEmpty(rule.App) ? string.Empty : $"「{rule.App}」";
        var cat = string.IsNullOrEmpty(rule.Cat) ? string.Empty : $" / {rule.Cat}";
        var note = string.IsNullOrWhiteSpace(rule.Note) ? string.Empty : $"（{rule.Note}）";
        return form + who + cat + note;
    }

    private static string Dash(string? value) => string.IsNullOrEmpty(value) ? "—" : value;

    /// <summary>
    /// 快照时间：库里存的是 ISO 8601 带时区（UTC），直接打出来是
    /// <c>2026-11-05T07:49:03.6829318+00:00</c>，跟面板上的本地时间对不上。
    /// </summary>
    private static string FormatStamp(string iso)
    {
        if (string.IsNullOrEmpty(iso)) return "（时间未知）";
        return DateTimeOffset.TryParse(iso, out var when)
            ? when.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : iso;
    }

    private static string Size(long bytes)
    {
        const double kb = 1024d, mb = kb * 1024, gb = mb * 1024;
        var n = Math.Abs((double)bytes);
        var text = n switch
        {
            >= gb => (bytes / gb).ToString("F2") + " GB",
            >= mb => (bytes / mb).ToString("F1") + " MB",
            >= kb => (bytes / kb).ToString("F0") + " KB",
            _ => bytes.ToString("N0") + " B",
        };
        return text;
    }

    private static string Signed(long bytes) => (bytes > 0 ? "+" : string.Empty) + Size(bytes);
}
