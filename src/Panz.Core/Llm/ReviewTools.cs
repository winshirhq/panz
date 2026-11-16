using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Panz.Core.Evidence;
using Panz.Core.Rules;
using Panz.Core.Rules.Derive;

namespace Panz.Core.Llm;

/// <summary>一条工具调用的审计记录。落库见 <c>review_calls</c>。</summary>
public sealed record ToolAudit(int Seq, string Tool, string Args, bool Ok, int Bytes, int Ms, string Note);

/// <summary>一次工具调用的返回。<see cref="Json"/> 一定是合法 JSON（超限会包成 truncated）。</summary>
public sealed record ToolReply(bool Ok, string Json, int Bytes, int Ms, string? Error);

/// <summary>
/// AI 复核的取证工具层。**只读 + 白名单 + 预算 + 审计**，四件事缺一个就不能交给远程模型。
///
/// 为什么要有这一层：PS 版是「我自己开终端 ls / 读版本资源 / 查注册表」，因为执行者是坐在
/// 这台机器上的 agent。桌面客户端要把判断交给模型，就不能给它一个 shell —— 只能给它
/// <see cref="ReviewToolSpecs.All"/> 里那七个动作，每个动作都自带范围限制。
///
/// 硬约束（改任何一条都要重新想清楚）：
///   · 路径必须过 <see cref="PathGuard"/>：待复核目录本身 / 子树 / 父目录一层
///   · 全程只读：不写文件、不改注册表、不跟随 reparse point、不读文件内容
///   · 预算：单轮 ≤ <see cref="MaxCallsPerRound"/> 次、整条复核 ≤ <see cref="MaxEvidenceCalls"/> 次，
///     单次返回 ≤ <see cref="MaxReplyBytes"/>；余额随每次返回带给模型（<c>_left</c>）
///   · 审计：每次调用（含被拒的）都进 <see cref="Audit"/>，由调用方落 <c>review_calls</c>
/// </summary>
public sealed class ReviewTools
{
    /// <summary>
    /// 单轮取证次数上限。一轮里连查 3 处还没方向，说明该换个工具或者直接交人工，
    /// 不是继续把这一轮花在瞎翻目录上。
    /// </summary>
    public const int MaxCallsPerRound = 3;

    /// <summary>
    /// 整条复核的取证总上限（跨轮累计）。4 轮 × 3 次 —— 默认 6 轮里通常用不满。
    /// 两个上限都要留着：只有总上限时，模型会在一轮里连撞（实测连撞两次同样的墙）；
    /// 只有单轮上限时，轮数一多就没人管总量。
    /// </summary>
    public const int MaxEvidenceCalls = 12;

    /// <summary>单次返回字节上限。超了就截断并告诉模型「用更窄的范围」。</summary>
    public const int MaxReplyBytes = 4096;

    /// <summary>超过这个耗时要记一笔（不中断，但审计里要看得出来）。</summary>
    public const int SlowCallMs = 3000;

    private static readonly string[] Tlds = ["com", "org", "net", "io", "cn", "app", "top", "me", "dev", "co"];

    /// <summary>
    /// 平台词：出现在反域名末尾但不是产品名（<c>top.catroute.cat.windows</c> 的 windows）。
    /// 拿它们去搜 MuiCache 会把半屏系统 exe 都捞回来。
    /// </summary>
    private static readonly HashSet<string> PlatformWords = new(StringComparer.Ordinal)
    {
        "windows", "winui", "win32", "win64", "desktop",
    };

    private readonly Store.Store _store;
    private readonly long _snapshotId;
    private readonly PathGuard _guard;
    private readonly string _evidenceDir;

    private readonly IReadOnlyList<string> _categories;
    private readonly List<ToolAudit> _audit = [];
    private EvidenceIndex? _evidence;
    private List<UninstallRow>? _uninstall;
    private int _evidenceCalls;
    private int _roundCalls;
    private bool _finalRound;
    private string? _decision;
    private string? _undecidedNote;

    public ReviewTools(Store.Store store, long snapshotId, string pendingPath, string? evidenceDir = null)
    {
        _store = store;
        _snapshotId = snapshotId;
        _guard = new PathGuard(pendingPath);
        _evidenceDir = evidenceDir ?? EvidenceFiles.DefaultDirectory;

        // 类别是运行时数据 —— 用户在分类页增删，存的是库里的 categories 表。
        // 提示词的类别清单和 decide.cat 的 enum 都得跟这张表走，不能跟种子表走。
        var cats = store.ReadAppMapCategories();
        _categories = cats.Count > 0 ? cats : AppMapSeed.DefaultCategories;
    }

    /// <summary>当前库的大类表。提示词和工具声明都从这里取，别各读各的。</summary>
    public IReadOnlyList<string> Categories => _categories;

    public PathGuard Guard => _guard;
    public string PendingPath => _guard.Target;

    /// <summary>本次会话的全部调用记录（含被拒 / 超预算）。</summary>
    public IReadOnlyList<ToolAudit> Audit => _audit;

    /// <summary>已消耗的取证次数（<c>decide</c> 不计）。</summary>
    public int EvidenceCalls => _evidenceCalls;

    /// <summary>整条复核还剩几次取证。</summary>
    public int RemainingCalls => Math.Max(0, MaxEvidenceCalls - _evidenceCalls);

    /// <summary>本轮还剩几次取证。</summary>
    public int RemainingInRound => Math.Max(0, MaxCallsPerRound - _roundCalls);

    /// <summary>
    /// 进入新一轮，重置「本轮已用」。
    /// **每次请求模型之前必须调**：不调的话单轮上限就退化成整条上限，
    /// 第 4 次调用起全部被「这一轮用完」拒掉（自检里就是这么发现断言变成假绿的）。
    /// </summary>
    public void BeginRound() => _roundCalls = 0;

    /// <summary>
    /// 进入收尾轮：只接受 <c>decide</c>，取证一律拒。
    ///
    /// 请求体那边也已经只发 decide 了（<see cref="ReviewToolSpecs.DecideOnly"/>），这里是第二道：
    /// 模型有时会凭记忆去调一个这次没声明的工具，真放过去就等于「额度用完了还能查」。
    /// </summary>
    public void BeginFinalRound()
    {
        _roundCalls = 0;
        _finalRound = true;
    }

    /// <summary><c>decide</c> 落的结论（合法 JSON），没下结论时为 null。</summary>
    public string? DecisionJson => _decision;

    /// <summary>
    /// 收尾轮里模型写的「为什么定不了」（<c>undecided.note</c>），没写就是 null。
    ///
    /// 这段话不参与判形态，只给人和审计看：它记着模型查过什么、卡在哪。
    /// </summary>
    public string? UndecidedNote => _undecidedNote;

    /// <summary>
    /// 执行一次工具调用。**任何异常都不往外抛** —— 抛出去模型就断了，只会瞎猜。
    /// </summary>
    public ToolReply Call(string name, string? argsJson)
    {
        var seq = _audit.Count + 1;
        var args = string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson;
        var watch = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(name))
            return Record(seq, name ?? string.Empty, args, false, "工具名为空", watch);

        var isDecide = string.Equals(name, ReviewToolSpecs.Decide, StringComparison.Ordinal);
        var isUndecided = string.Equals(name, ReviewToolSpecs.Undecided, StringComparison.Ordinal);
        if (!isDecide && !isUndecided)
        {
            // 收尾轮：轮次 / 总额度都花完了，这一步只许给结论
            if (_finalRound)
            {
                return Record(seq, name, args, false,
                    "收尾轮只接受 decide / undecided —— 轮次和取证额度都已用完，不能再查了。"
                    + "证据够就调 decide；不够就调 undecided，把查过什么写进 note。", watch);
            }

            // 总预算先判：耗尽就是耗尽，不能让模型以为「下一轮还有」
            if (_evidenceCalls >= MaxEvidenceCalls)
            {
                return Record(seq, name, args, false,
                    $"整条复核的取证额度已用完（共 {MaxEvidenceCalls} 次）。用现有证据下结论，或交给人工。",
                    watch);
            }

            // 单轮上限：逼它一轮内先收敛，别把一整轮都花在同一个方向上
            if (_roundCalls >= MaxCallsPerRound)
            {
                return Record(seq, name, args, false,
                    $"这一轮的 {MaxCallsPerRound} 次取证已用完（整条还剩 {RemainingCalls} 次）。"
                    + "用已有证据下结论；确实还缺关键信息，就先把这一轮答完，下一轮再查。", watch);
            }

            _evidenceCalls++;
            _roundCalls++;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(args);
        }
        catch (JsonException)
        {
            return Record(seq, name, args, false, "参数不是合法 JSON", watch);
        }

        using (doc)
        {
            var root = doc.RootElement;
            try
            {
                var reply = name switch
                {
                    ReviewToolSpecs.PathFacts => PathFacts(root),
                    ReviewToolSpecs.ListDir => ListDir(root),
                    ReviewToolSpecs.ExeMeta => ExeMetaTool(root),
                    ReviewToolSpecs.UninstallLookup => UninstallLookup(root),
                    ReviewToolSpecs.NameHints => NameHints(root),
                    ReviewToolSpecs.ShortcutInfo => ShortcutInfoTool(root),
                    ReviewToolSpecs.Decide => Decide(root),
                    ReviewToolSpecs.Undecided => UndecidedTool(root),
                    _ => Fail($"未知工具 {name}。可用：{string.Join(" / ", ReviewToolSpecs.All.Select(s => s.Name))}"),
                };

                return Record(seq, name, args, reply.Ok, reply.Note, watch, reply.Json);
            }
            catch (Exception ex)
            {
                // 磁盘/注册表/解析都可能抛。吞掉，转成模型能看懂的错。
                return Record(seq, name, args, false, $"{ex.GetType().Name}: {ex.Message}", watch);
            }
        }
    }

    // ---------------- 工具实现 ----------------

    /// <summary>① 目录客观数据。先看它，能省掉一次 list_dir。</summary>
    private (bool Ok, string Json, string Note) PathFacts(JsonElement args)
    {
        if (!TryPath(args, out var path, out var why))
            return FailOut(why);

        var fact = _store.ReadDirFacts(_snapshotId, path);
        var sb = new StringBuilder(256);
        sb.Append("{\"path\":").Append(Q(path));

        if (fact is null)
        {
            sb.Append(",\"inSnapshot\":false")
              .Append(",\"note\":\"当前快照里没有这条路径（可能已删除，或低于 1 MB 门槛没进快照）\"}");
            return (true, sb.ToString(), "快照里无此路径");
        }

        var f = fact.Value;
        sb.Append(",\"inSnapshot\":true")
          .Append(",\"alloc\":").Append(Q(HumanSize(f.Alloc)))
          .Append(",\"allocBytes\":").Append(f.Alloc)
          .Append(",\"own\":").Append(Q(HumanSize(f.SelfAlloc)))
          .Append(",\"link\":").Append(Q(HumanSize(f.Link)))
          .Append(",\"files\":").Append(f.FileCount)
          .Append(",\"cloud\":").Append(Q(HumanSize(f.CloudCount)))
          .Append(",\"denied\":").Append(f.Denied ? "true" : "false")
          .Append(",\"children\":").Append(f.ChildDirs)
          .Append(",\"delta\":").Append(f.Delta is { } d ? Q((d >= 0 ? "+" : "-") + HumanSize(Math.Abs(d))) : "null")
          .Append(",\"app\":").Append(Q(f.App))
          .Append(",\"cat\":").Append(Q(f.Category))
          .Append('}');

        return (true, sb.ToString(), $"alloc={HumanSize(f.Alloc)} children={f.ChildDirs}");
    }

    /// <summary>② 列一层目录 / 文件。不读内容，不跟 reparse。</summary>
    private (bool Ok, string Json, string Note) ListDir(JsonElement args)
    {
        if (!TryPath(args, out var path, out var why))
            return FailOut(why);

        var limit = OptInt(args, "limit", 40, 1, 80);

        // 归一化路径是小写的，文件系统不区分大小写，直接用即可（卷根要补尾斜杠）
        var info = new DirectoryInfo(FsPath(path));
        if (!info.Exists)
            return Fail($"目录不存在或不可访问：{path}");

        var rows = new List<(string Name, string Type, long Size)>();
        var denied = false;
        var total = 0;

        try
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = 0,          // 隐藏 / 系统文件也要（System Volume Information 就在里面）
            };

            foreach (var entry in info.EnumerateFileSystemInfos("*", options))
            {
                total++;
                var type = TypeOf(entry);
                var size = entry is FileInfo fi && !fi.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    ? fi.Length
                    : 0;
                rows.Add((entry.Name, type, size));
            }
        }
        catch (UnauthorizedAccessException)
        {
            denied = true;
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException)
        {
            denied = true;
        }

        // dir 在最前（判 wide 先看子目录），然后 exe，再按体积降序
        var ordered = rows
            .OrderBy(r => r.Type switch { "dir" => 0, "link" => 1, "exe" => 2, _ => 3 })
            .ThenByDescending(r => r.Size)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sb = new StringBuilder(1024);
        sb.Append("{\"path\":").Append(Q(path))
          .Append(",\"total\":").Append(total)
          .Append(",\"denied\":").Append(denied ? "true" : "false")
          .Append(",\"truncated\":").Append(ordered.Count > limit ? "true" : "false")
          .Append(",\"entries\":[");

        var shown = Math.Min(limit, ordered.Count);
        for (var i = 0; i < shown; i++)
        {
            if (i > 0) sb.Append(',');
            var r = ordered[i];
            sb.Append("{\"n\":").Append(Q(r.Name))
              .Append(",\"t\":").Append(Q(r.Type));
            if (r.Size > 0)
                sb.Append(",\"s\":").Append(Q(HumanSize(r.Size)));
            sb.Append('}');
        }

        sb.Append("]}");
        return (true, sb.ToString(), $"{total} 项，列出 {shown}");
    }

    /// <summary>③ 子树 exe 版本资源。</summary>
    private (bool Ok, string Json, string Note) ExeMetaTool(JsonElement args)
    {
        if (!TryPath(args, out var path, out var why))
            return FailOut(why);

        if (!Directory.Exists(FsPath(path)))
            return Fail($"目录不存在或不可访问：{path}");

        // 工具调用带 3 秒量级的心智预期，参数比扫描时更保守
        var meta = ExeScanner.Scan(FsPath(path), maxDepth: 2, maxEntries: 120, maxExe: 40);

        if (meta.Skipped == -1)
            return (true, "{\"path\":" + Q(path) + ",\"skipped\":true,\"note\":\"云同步目录不扫（会触发下载）\"}", "云同步，跳过");

        var sb = new StringBuilder(512);
        sb.Append("{\"path\":").Append(Q(path))
          .Append(",\"exeSeen\":").Append(meta.ExeSeen)
          .Append(",\"exeRead\":").Append(meta.ExeRead)
          .Append(",\"truncated\":").Append(meta.Truncated ? "true" : "false")
          .Append(",\"dominant\":{\"company\":").Append(Q(meta.DominantCompany))
          .Append(",\"product\":").Append(Q(meta.DominantProduct))
          .Append(",\"desc\":").Append(Q(meta.DominantDescription)).Append('}')
          .Append(",\"groups\":[");

        var n = Math.Min(6, meta.Groups.Count);
        for (var i = 0; i < n; i++)
        {
            if (i > 0) sb.Append(',');
            var g = meta.Groups[i];
            sb.Append("{\"company\":").Append(Q(g.Company))
              .Append(",\"product\":").Append(Q(g.Product))
              .Append(",\"desc\":").Append(Q(g.Description))
              .Append(",\"ver\":").Append(Q(g.Version))
              .Append(",\"files\":").Append(g.Files)
              .Append('}');
        }

        sb.Append("]}");
        return (true, sb.ToString(), $"exe {meta.ExeSeen}/{meta.ExeRead}，dominant={meta.DominantProduct}");
    }

    /// <summary>④ 卸载项按关键词搜。**只有 component=false 能当「独立应用」的依据。**</summary>
    private (bool Ok, string Json, string Note) UninstallLookup(JsonElement args)
    {
        var keyword = OptString(args, "keyword").Trim();
        if (keyword.Length < 2)
            return Fail("keyword 至少 2 个字符");

        var rows = LoadUninstall();
        var hits = new List<UninstallRow>(8);

        foreach (var row in rows)
        {
            if (row.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || row.Location.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || row.Publisher.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                hits.Add(row);
                if (hits.Count >= 8) break;
            }
        }

        var sb = new StringBuilder(512);
        sb.Append("{\"keyword\":").Append(Q(keyword))
          .Append(",\"total\":").Append(rows.Count)
          .Append(",\"hits\":[");

        for (var i = 0; i < hits.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var h = hits[i];
            sb.Append("{\"name\":").Append(Q(h.Name))
              .Append(",\"publisher\":").Append(Q(h.Publisher))
              .Append(",\"loc\":").Append(Q(h.Location))
              .Append(",\"component\":").Append(h.Component ? "true" : "false")
              .Append('}');
        }

        sb.Append("]}");
        return (true, sb.ToString(), $"{hits.Count} 命中 / 共 {rows.Count} 条");
    }

    /// <summary>⑤ 显示名反查：AppUserModelId + MuiCache。专治反域名目录。</summary>
    private (bool Ok, string Json, string Note) NameHints(JsonElement args)
    {
        if (!TryPath(args, out var path, out var why))
            return FailOut(why);

        var leaf = LeafOf(path);
        var aumid = ReadAumid(leaf);

        // 关键词只对「反域名」或「单个词」的目录名有意义。
        // "Program Files"、"Common Files" 这种通用名一搜满屏都是噪音（实测 973 B 里 90% 无关），
        // 所以这种情况下不收关键词命中，只收 exe 真的落在这个子树里的那些。
        var keywords = ProductKeywords(leaf);
        var searchable = keywords.Count > 0 && (leaf.Contains('.') || !leaf.Contains(' '));

        var mui = new List<(string Exe, string Name)>();
        // 没命中时也把「试过哪个词」报给模型：空列表 + 空 keyword 会被读成「这个工具什么都没干」
        var keyword = searchable ? keywords[0] : string.Empty;

        if (searchable)
        {
            // 长的先试，命中了就停 —— 命中越多说明这个词越像产品名。
            // 第二个候选是兜底，必须整词命中：否则 "shell" 这种会把 shell32.dll 全捞回来。
            foreach (var candidate in keywords)
            {
                var strict = !string.Equals(candidate, keywords[0], StringComparison.OrdinalIgnoreCase);
                var hits = SearchMuiCache(candidate, path, 8, strict);
                if (hits.Count == 0) continue;

                mui = hits;
                keyword = candidate;
                break;
            }
        }
        else
        {
            // 搜不了关键词，但「exe 就在这棵子树里」这条还是要收
            mui = SearchMuiCache(string.Empty, path, 8);
        }

        var sb = new StringBuilder(512);
        sb.Append("{\"path\":").Append(Q(path))
          .Append(",\"leaf\":").Append(Q(leaf))
          .Append(",\"aumid\":").Append(Q(aumid))
          .Append(",\"keyword\":").Append(Q(keyword))
          .Append(",\"muicache\":[");

        for (var i = 0; i < mui.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"exe\":").Append(Q(mui[i].Exe))
              .Append(",\"name\":").Append(Q(mui[i].Name)).Append('}');
        }

        sb.Append("]}");
        return (true, sb.ToString(), aumid.Length > 0 ? $"AUMID={aumid}" : $"MuiCache {mui.Count} 条");
    }

    /// <summary>⑥ 开始菜单 / 任务栏快捷方式里 target 落在该子树下的条目。</summary>
    private (bool Ok, string Json, string Note) ShortcutInfoTool(JsonElement args)
    {
        if (!TryPath(args, out var path, out var why))
            return FailOut(why);

        var index = LoadEvidence();
        var prefix = path + "\\";
        var hits = new List<ShortcutEntry>(6);

        foreach (var sc in index.Shortcuts)
        {
            var target = PathGuard.Normalize(sc.Target);
            if (target is null) continue;
            if (!string.Equals(target, path, StringComparison.Ordinal)
                && !target.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            hits.Add(sc);
            if (hits.Count >= 6) break;
        }

        var sb = new StringBuilder(384);
        sb.Append("{\"path\":").Append(Q(path))
          .Append(",\"total\":").Append(index.Shortcuts.Count)
          .Append(",\"hits\":[");

        for (var i = 0; i < hits.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"name\":").Append(Q(hits[i].Name))
              .Append(",\"alt\":").Append(Q(hits[i].AltName))
              .Append(",\"target\":").Append(Q(hits[i].Target))
              .Append(",\"scope\":").Append(Q(hits[i].Scope))
              .Append('}');
        }

        sb.Append("]}");
        return (true, sb.ToString(), $"{hits.Count} 条快捷方式");
    }

    /// <summary>⑦ 落结论。**校验比工具本身重要** —— 模型最容易在这里编。</summary>
    private (bool Ok, string Json, string Note) Decide(JsonElement args)
    {
        if (_decision is not null)
            return Fail("本轮已经下过结论了。改判请重开一轮 —— 一次只允许一个结论，否则审计说不清哪条生效。");

        var form = OptString(args, "form").Trim().ToLowerInvariant();
        var app = OptString(args, "app").Trim();
        var cat = OptString(args, "cat").Trim();
        var note = OptString(args, "note").Trim();

        // **只有三个形态**。PS 版还有一个 catonly（杂项但指定类别），那是当年的遗留：
        // PS 的 build 自己就写着「会把 catonly 当 nonapp 处理」，而客户端的规则表根本没有它 ——
        // 存进去会被 RulesAdmin 以「形态不认识」打回整批，读出来也会被 AppMap 降级成 nonapp
        // 并且**丢掉 cat**（杂项规则禁止带类别）。所以这里不给模型这个选项。
        if (form == "catonly")
        {
            return Fail("没有 catonly 这个形态。杂项没有类别（报表里归「无主」那一档）；要指定别的类别必须有主体名（form=app）。"
                        + "如果它确实不归任何主体，请用 form=nonapp 且 cat 留空。");
        }

        if (form is not ("app" or "wide" or "nonapp"))
            return Fail("form 只能是 app / wide / nonapp");

        if (note.Length < 4)
            return Fail("note 必填，写清依据（哪条证据支撑了这个结论）");

        if (form == "app")
        {
            if (app.Length == 0) return Fail("form=app 时 app 必填");
            if (cat.Length == 0) return Fail("form=app 时 cat 必填");
        }
        else
        {
            // wide / nonapp：子目录各自判，挂主体名会让父节点把整棵封死
            if (app.Length > 0) return Fail($"form={form} 时 app 必须留空（挂名字会把整棵子树封给这个主体）");

            // 杂项不能带类别：它的 category 就是空串（报表里归「无主」那一档）。
            // 与其静默丢掉，不如让模型当场知道自己在做一件存不下去的事。
            if (form == "nonapp" && cat.Length > 0)
            {
                return Fail($"form=nonapp 的规则不能带类别（收到「{cat}」）。杂项没有类别；"
                            + "如果你认为它属于「" + cat + "」，那就得给出主体名走 form=app。");
            }
        }

        if (cat.Length > 0 && !AppMapSeed.DefaultCategories.Contains(cat, StringComparer.Ordinal))
        {
            return Fail($"cat「{cat}」不在 {AppMapSeed.DefaultCategories.Length} 类里。可选：{string.Join(" / ", AppMapSeed.DefaultCategories)}");
        }

        var sb = new StringBuilder(320);
        sb.Append("{\"ok\":true,\"path\":").Append(Q(PendingPath))
          .Append(",\"form\":").Append(Q(form))
          .Append(",\"app\":").Append(Q(app))
          .Append(",\"cat\":").Append(Q(cat))
          .Append(",\"note\":").Append(Q(note))
          .Append('}');

        _decision = sb.ToString();
        return (true, _decision, $"form={form} app={app} cat={cat}");
    }

    /// <summary>
    /// 收尾轮的「定不了」。不判形态，只收一段说明。
    ///
    /// 要求写清两件事（查了什么 / 为什么还不够）不是为了好看：下一个人打开这条待复核，
    /// 唯一能继承的就是这段话。只写「证据不足」等于什么都没留下。
    /// </summary>
    private (bool Ok, string Json, string Note) UndecidedTool(JsonElement args)
    {
        // 只在收尾轮开：还有额度的时候说「定不了」是偷懒，先把能查的查完
        if (!_finalRound)
            return Fail("undecided 只在收尾轮可用。现在还有取证额度，先把手上的证据查完。");

        if (_decision is not null)
            return Fail("这一轮已经下过结论了，不能再改口说定不了。");

        var note = OptString(args, "note").Trim();
        if (note.Length < 8)
            return Fail("note 必填：写清 ①查了哪些工具、各自看到什么 ②为什么这些证据还不够。");

        _undecidedNote = note;
        return (true, "{\"ok\":true,\"accepted\":true}", "已记录「定不了」及原因");
    }

    // ---------------- 支撑 ----------------

    /// <summary>
    /// 把「本轮还剩几次、整条还剩几次」塞进返回体的最前面。
    /// 必须是合法 JSON：模型要能把整条解析回去，不能靠后缀注释。
    /// </summary>
    private string WithBudget(string json)
    {
        if (json.Length < 2 || json[0] != '{' || json[^1] != '}')
            return json;

        var head = "\"_left\":{\"round\":" + RemainingInRound + ",\"total\":" + RemainingCalls + "}";
        var body = json[1..^1];
        return body.Length == 0 ? "{" + head + "}" : "{" + head + "," + body + "}";
    }

    private (bool Ok, string Json, string Note) Fail(string why) => (false, ErrorJson(why), why);

    private static (bool, string, string) FailOut(string why) => (false, ErrorJson(why), why);

    private static string ErrorJson(string why)
        => "{\"ok\":false,\"error\":" + Q(why) + "}";

    private bool TryPath(JsonElement args, out string path, out string why)
    {
        path = string.Empty;
        why = string.Empty;

        var raw = OptString(args, "path");
        if (!_guard.Allows(raw, out var normalized, out var reason))
        {
            why = reason;
            return false;
        }

        path = normalized;
        return true;
    }

    private ToolReply Record(int seq, string tool, string args, bool ok, string note, Stopwatch watch, string? json = null)
    {
        watch.Stop();
        var ms = (int)watch.ElapsedMilliseconds;

        if (!ok && json is null)
            json = ErrorJson(note);

        // 余额写进返回体。不告诉模型还剩多少，它会一路撞到墙上（2026-11-01 实测：
        // 同一轮连撞两次，两次都是同一句「预算用完」）。
        // decide 不带 —— 它不是取证，带上去只会让模型以为下结论也要花额度。
        json ??= "{}";
        var isDecide = string.Equals(tool, ReviewToolSpecs.Decide, StringComparison.Ordinal);
        if (!isDecide)
            json = WithBudget(json);

        json = Clamp(json, out var bytes);

        // 截断会把整个对象换成 {truncated,note,preview}，余额得补回去
        if (!isDecide && json.StartsWith("{\"truncated\":", StringComparison.Ordinal))
        {
            json = WithBudget(json);
            bytes = Encoding.UTF8.GetByteCount(json);
        }

        if (ms > SlowCallMs)
            note += $"（慢调用 {ms} ms）";

        _audit.Add(new ToolAudit(seq, tool, args, ok, bytes, ms, note));
        return new ToolReply(ok, json, bytes, ms, ok ? null : note);
    }

    /// <summary>
    /// 返回体封顶。超了不硬砍 JSON（那会让模型收到半截对象），改成一个带 preview 的合法对象。
    /// </summary>
    private static string Clamp(string json, out int bytes)
    {
        bytes = Encoding.UTF8.GetByteCount(json);
        if (bytes <= MaxReplyBytes)
            return json;

        var head = json.Length > 1200 ? json[..1200] : json;
        var wrapped = "{\"truncated\":true,\"note\":\"结果超过 " + MaxReplyBytes
                      + " 字节，已截断。用更窄的 path 或更小的 limit 重试\",\"preview\":" + Q(head) + "}";
        bytes = Encoding.UTF8.GetByteCount(wrapped);
        return wrapped;
    }

    private EvidenceIndex LoadEvidence() => _evidence ??= EvidenceIndex.Load(_evidenceDir);

    private List<UninstallRow> LoadUninstall()
    {
        if (_uninstall is not null) return _uninstall;

        var list = new List<UninstallRow>(512);
        var file = EvidenceFiles.UninstallPath(_evidenceDir);
        if (File.Exists(file))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
                if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in items.EnumerateArray())
                    {
                        list.Add(new UninstallRow(
                            Str(e, "DisplayName"),
                            Str(e, "Publisher"),
                            Str(e, "InstallLocation"),
                            e.TryGetProperty("Component", out var c)
                            && c.ValueKind is JsonValueKind.True or JsonValueKind.False
                            && c.GetBoolean()));
                    }
                }
            }
            catch (JsonException)
            {
                // 文件坏了当没有：证据缺失只影响命中率，不该让整轮复核失败
            }
        }

        _uninstall = list;
        return list;
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static string LeafOf(string path)
    {
        var cut = path.LastIndexOf('\\');
        return cut >= 0 ? path[(cut + 1)..] : path;
    }

    /// <summary>
    /// 从目录名里挑能搜 MuiCache 的产品关键词，**按优先级排好、逐个试**。
    ///
    /// 为什么不是一个：反域名里最长的那个不一定是产品名。
    /// <c>top.catroute.cat.windows</c> 最长的是厂商 <c>catroute</c>，产品其实是 <c>cat</c> ——
    /// 只搜 catroute 会 0 命中，而 MuiCache 里明明有
    /// <c>D:\Portable\cat-windows-amd64\cat-windows.exe</c>（FriendlyAppName = Cat，
    /// ApplicationCompany = catroute），词一换就中（2026-11-06 实测）。
    ///
    /// 顺序：**最长的一个先试**（<c>com.steamtoolbox.shell</c> → steamtoolbox 一次命中），
    /// 没命中再退到**末尾那个**（反域名里产品名通常紧贴 TLD/平台词）。
    /// 平台词（windows / winui / win32）和 TLD 直接丢掉 —— 拿 "windows" 去搜会把半屏系统 exe 捞回来。
    /// </summary>
    private static IReadOnlyList<string> ProductKeywords(string leaf)
    {
        var kept = new List<string>(4);

        foreach (var part in leaf.Split(['.', '-', '_', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Length < 3) continue;
            if (Tlds.Contains(part, StringComparer.OrdinalIgnoreCase)) continue;
            if (PlatformWords.Contains(part, StringComparer.OrdinalIgnoreCase)) continue;
            if (!kept.Contains(part, StringComparer.OrdinalIgnoreCase)) kept.Add(part);
        }

        if (kept.Count == 0)
            return kept;

        var order = new List<string>(2);

        // ① 最长的：厂商名常常最长（top.catroute.cat.windows → catroute）
        var longest = kept[0];
        foreach (var word in kept)
            if (word.Length > longest.Length) longest = word;
        order.Add(longest);

        // ② 末尾的：产品名常贴着 TLD（同上例 → cat）。和①重复就不再加
        var last = kept[^1];
        if (!string.Equals(last, longest, StringComparison.OrdinalIgnoreCase))
            order.Add(last);

        return order;
    }

    private static string ReadAumid(string leaf)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"SOFTWARE\Classes\AppUserModelId\{leaf}");
            return key?.GetValue("DisplayName") as string ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 搜 MuiCache：值名是 exe 全路径（形如 <c>C:\x\a.exe.FriendlyAppName</c>），数据是显示名。
    /// 先收「exe 就在待复核子树里」的（最硬），再补按关键词命中的（可能是装在别的盘的便携版）。
    /// </summary>
    private List<(string Exe, string Name)> SearchMuiCache(
        string keyword, string under, int max, bool strictKeyword = false)
    {
        var result = new List<(string, string)>(max);
        var prefix = under + "\\";

        foreach (var root in new[] { @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache",
                                     @"Software\Classes\Wow6432Node\Local Settings\Software\Microsoft\Windows\Shell\MuiCache" })
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(root);
                if (key is null) continue;

                var names = key.GetValueNames();
                var scanned = 0;

                var needle = Squash(keyword);

                foreach (var valueName in names)
                {
                    if (++scanned > 4000) break;

                    var exe = valueName;
                    foreach (var suffix in new[] { ".FriendlyAppName", ".ApplicationCompany" })
                    {
                        if (exe.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        {
                            exe = exe[..^suffix.Length];
                            break;
                        }
                    }

                    if (exe.Length == 0) continue;

                    var inScope = exe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                    // 关键词比对要忽略 - _ 空格：目录名是 com.steamtoolbox.shell，
                    // 实际 exe 叫 steam-toolbox.exe，直接 Contains 匹配不上（实测漏掉了 D://Portable 那份）。
                    var byKeyword = MatchesKeyword(exe, needle, strictKeyword);
                    if (!inScope && !byKeyword) continue;

                    var display = key.GetValue(valueName) as string ?? string.Empty;
                    if (display.Length == 0) continue;

                    if (!result.Any(r => string.Equals(r.Item1, exe, StringComparison.OrdinalIgnoreCase)))
                        result.Add((exe, display));

                    if (result.Count >= max) return result;
                }
            }
            catch
            {
                // 单个键读不到不影响另一个视图
            }
        }

        return result;
    }

    /// <summary>比对用的归一化：小写 + 去掉连字符 / 下划线 / 空格。</summary>
    private static string Squash(string value)
        => value.ToLowerInvariant().Replace("-", string.Empty).Replace("_", string.Empty).Replace(" ", string.Empty);

    /// <summary>
    /// 关键词是否命中这个 exe。
    ///
    /// 首选词允许「包含」（<c>com.steamtoolbox.shell</c> vs <c>steam-toolbox.exe</c> 靠的就是它）；
    /// **兜底词 / 4 个字母以内的词必须整词** —— 否则 <c>cat</c> 会把 communication / dedicated
    /// 这类路径全捞回来，<c>shell</c> 会把 shell32.dll 捞回来。兜底本来就该宁少不多。
    /// </summary>
    private static bool MatchesKeyword(string exe, string needle, bool strict)
    {
        if (needle.Length == 0 || !Squash(exe).Contains(needle, StringComparison.Ordinal))
            return false;

        if (!strict && needle.Length > 4)
            return true;

        var cut = exe.LastIndexOf('\\');
        var file = cut >= 0 ? exe[(cut + 1)..] : exe;
        foreach (var part in file.Split(['-', '_', '.', ' '], StringSplitOptions.RemoveEmptyEntries))
            if (string.Equals(Squash(part), needle, StringComparison.Ordinal))
                return true;

        return false;
    }

    private static string TypeOf(FileSystemInfo entry)
    {
        if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) return "link";
        if (entry is DirectoryInfo) return "dir";

        var ext = entry.Extension.ToLowerInvariant();
        return ext switch
        {
            ".exe" => "exe",
            ".dll" => "dll",
            ".lnk" => "lnk",
            ".msi" => "msi",
            _ => "file",
        };
    }

    private static string HumanSize(long bytes)
    {
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";

        string[] units = ["KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        var unit = -1;
        // unit 从 -1 起：第一次除以 1024 之后单位才是 KB。从 0 起会让 34.7 GB 显示成 34.74 TB。
        while (value >= 1024 && unit + 1 < units.Length)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString(value >= 100 ? "F1" : "F2", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    /// <summary>
    /// 给文件系统用的路径。归一化后的卷根是 <c>c:</c> —— 那是**盘符相对路径**
    /// （指 C 盘的当前目录），必须补成 <c>c:\</c> 才是根。
    /// </summary>
    private static string FsPath(string normalized)
        => normalized.Length == 2 && normalized[1] == ':' ? normalized + "\\" : normalized;

    private static string Q(string? value) => "\"" + EvidenceFiles.Escape(value ?? string.Empty) + "\"";

    private static string OptString(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
           && args.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    private static int OptInt(JsonElement args, string name, int fallback, int min, int max)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v))
            return fallback;

        var raw = v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetInt32(out var n) ? n : fallback,
            JsonValueKind.String => int.TryParse(v.GetString(), out var n) ? n : fallback,
            _ => fallback,
        };

        return Math.Clamp(raw, min, max);
    }

    private readonly record struct UninstallRow(string Name, string Publisher, string Location, bool Component);
}
