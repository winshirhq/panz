using System.Globalization;
using System.Text;
using Panz.Core.Store;
using Panz.Cli.License;
using Panz.Cli.Util;

namespace Panz.Cli.Commands;

/// <summary>
/// 查询命令（服务端 / CLI 侧聚合，不依赖前端）：<c>overview</c> / <c>snapshots</c> / <c>growth</c> / <c>pending</c>。
///
/// 共同约定：
///   · 强制 limit：默认 <see cref="DefaultLimit"/>，上限 <see cref="MaxLimit"/>，传多大都夹住；
///   · <c>--json</c> 紧凑单行输出（脚本可解析）；
///   · 路径显示折叠家目录为 <c>~</c>（只影响显示）；
///   · 试用档（未激活 / 本地许可无效 / **已过期**）：overview / view 只许最新一份快照、
///     snapshots 只最新一份、growth 只 top 3、pending 只给总数；<c>why</c> 不受限（原有命令）。
///   · 到期判定唯一口径 <c>today &gt; 到期日</c>（到期日当天仍有效，次日 0 点起过期）：过期后高级能力全停、
///     降回试用档；不报错退出，首行提示区分「未激活」与「已过期」（<c>--json</c> 不打印提示）。
/// </summary>
internal static class QueryCommands
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 100;
    public const int TrialGrowthLimit = 3;

    // ---------------- overview ----------------

    /// <summary>
    /// 卷级概览（G1）：快照头 + 总容量 / 已用 / 可用 + 四卡 + 四段闭合。
    /// 不要求激活；试用档（未激活 / 已过期）只许最新一份 done 快照（显式旧 id → TRIAL_LIMIT exit 3）。
    /// 多卷库：默认/--snapshot 是「全库最新一份 done 快照」（可能只是某一卷）；指定哪一卷用 <c>--vol C</c>
    /// （取该卷最新 done）或先 <c>snapshots --json</c> 看 <c>volumes[]</c> 再传 <c>--snapshot</c>。
    /// </summary>
    public static int Overview(string[] args)
    {
        var json = Args.HasFlag(args, "--json");
        var rt = ReadLicense();
        var snapArg = Args.Option(args, "--snapshot");
        var volArg = Args.Option(args, "--vol");
        if (snapArg is not null && volArg is not null)
        {
            Console.Error.WriteLine("--snapshot 与 --vol 不能同用（--vol 取该卷最新 done 快照）。");
            return 2;
        }
        var vol = volArg?.Trim().TrimEnd(':', '\\').ToUpperInvariant();
        if (vol is not null && (vol.Length != 1 || !char.IsLetter(vol[0])))
        {
            Console.Error.WriteLine($"--vol 只接受盘符字母（例 C）：{volArg}");
            return 2;
        }

        using var store = OpenStore(args, out var exit);
        if (store is null) return exit;

        var done = store.ListDoneSnapshots();
        if (done.Count == 0)
        {
            Console.Error.WriteLine("库里没有 done 快照。");
            return 2;
        }
        var latest = done[^1].Id;

        long snapshotId;
        if (vol is not null)
        {
            var ofVol = store.LatestDoneSnapshotIdForVolume(vol);
            if (ofVol is null)
            {
                Console.Error.WriteLine($"卷 {vol}: 没有 done 快照。");
                return 2;
            }
            snapshotId = ofVol.Value;
        }
        else if (snapArg is not null)
        {
            if (!long.TryParse(snapArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out snapshotId) || snapshotId <= 0)
            {
                Console.Error.WriteLine($"--snapshot 不是有效的快照 id：{snapArg}");
                return 2;
            }
            if (store.FindDoneSnapshot(snapshotId) is null)
            {
                Console.Error.WriteLine($"快照 {snapshotId} 不存在或不是 done。");
                return 2;
            }
        }
        else
        {
            snapshotId = latest;
        }

        if (rt.Trial && snapshotId != latest)
            return DenyTrialSnapshot(rt, latest, json);

        var ov = DashboardExport.Overview(store, snapshotId);
        if (json)
        {
            Console.WriteLine(DashboardExport.OverviewJson(ov));
            return 0;
        }

        Console.WriteLine($"快照     #{ov.Id}  {ov.Root}  {ov.StartedAt}  mode {ov.Mode}  engine {ov.Engine}");
        Console.WriteLine($"总容量   {FmtBytes(ov.Total)}");
        Console.WriteLine($"已用     {FmtBytes(ov.Used)}");
        Console.WriteLine($"可用     {FmtBytes(ov.Avail)}");
        Console.WriteLine($"目录树   {FmtBytes(ov.Tree)}");
        Console.WriteLine($"预留存储 {DashBytes(ov.Reserved)}");
        Console.WriteLine($"隐藏     {DashBytes(ov.Hidden)}");
        Console.WriteLine($"NTFS 元数据 {DashBytes(ov.MetaBytes)}");
        Console.WriteLine($"闭合     used {FmtBytes(ov.Used)} = 目录树 {FmtBytes(ov.Tree)} + 预留 {DashBytes(ov.Reserved)}"
                          + $" + 隐藏 {DashBytes(ov.Hidden)} + 元数据 {DashBytes(ov.MetaBytes)}  {ClosureText(ov.ClosureOk)}");
        return 0;
    }

    // ---------------- snapshots ----------------

    public static int Snapshots(string[] args)
    {
        var json = Args.HasFlag(args, "--json");
        var limit = Args.IntOption(args, "--limit", DefaultLimit, 1, MaxLimit);
        var vol = Args.Option(args, "--vol")?.Trim().TrimEnd(':', '\\').ToUpperInvariant();
        var rt = ReadLicense();

        using var store = OpenStore(args, out var exit);
        if (store is null) return exit;

        var rows = new List<(long Id, string Root, string StartedAt, string Mode, string Engine, long Alloc, long? Delta)>();
        // 每卷最新一份 done 快照（不受 --limit 影响）：多卷库里要回答「D 盘怎么样」，
        // 先靠这个拿到每卷的 latestId，再 overview --snapshot <id>。
        var volumes = new List<(string Root, long LatestId, string StartedAt, string Mode, int Count)>();
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, root) in store.ListDoneSnapshotRoots())
            roots.Add(root);

        foreach (var root in roots.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))
        {
            if (vol is not null && !root.StartsWith(vol + ":", StringComparison.OrdinalIgnoreCase))
                continue;
            long latestId = 0;
            var latestAt = string.Empty;
            var latestMode = string.Empty;
            var count = 0;
            foreach (var row in store.ListSnapshotRows(root))
            {
                rows.Add((row.Id, root, row.StartedAt, row.Mode, row.Engine, row.DirAlloc, row.Delta));
                count++;
                if (row.Id > latestId)
                {
                    latestId = row.Id;
                    latestAt = row.StartedAt;
                    latestMode = row.Mode;
                }
            }
            if (count > 0)
                volumes.Add((root, latestId, latestAt, latestMode, count));
        }

        rows.Sort(static (a, b) => b.Id.CompareTo(a.Id));
        var total = rows.Count;
        var effectiveLimit = rt.Trial ? 1 : limit;
        var shown = rows.Take(effectiveLimit).ToList();
        var truncated = total > shown.Count;

        if (json)
        {
            var sb = new StringBuilder(256);
            sb.Append("{\"trial\":").Append(JsonOut.Bool(rt.Trial))
              .Append(",\"limit\":").Append(JsonOut.Int(effectiveLimit))
              .Append(",\"total\":").Append(JsonOut.Int(total))
              .Append(",\"truncated\":").Append(JsonOut.Bool(truncated))
              .Append(",\"volumes\":[");
            for (var i = 0; i < volumes.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var v = volumes[i];
                sb.Append("{\"root\":").Append(JsonOut.Quote(PathFold.Fold(v.Root)))
                  .Append(",\"latestId\":").Append(JsonOut.Int(v.LatestId))
                  .Append(",\"startedAt\":").Append(JsonOut.Quote(v.StartedAt))
                  .Append(",\"mode\":").Append(JsonOut.Quote(v.Mode))
                  .Append(",\"count\":").Append(JsonOut.Int(v.Count))
                  .Append('}');
            }
            sb.Append("],\"items\":[");
            for (var i = 0; i < shown.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var r = shown[i];
                sb.Append("{\"id\":").Append(JsonOut.Int(r.Id))
                  .Append(",\"root\":").Append(JsonOut.Quote(PathFold.Fold(r.Root)))
                  .Append(",\"startedAt\":").Append(JsonOut.Quote(r.StartedAt))
                  .Append(",\"mode\":").Append(JsonOut.Quote(r.Mode))
                  .Append(",\"engine\":").Append(JsonOut.Quote(r.Engine))
                  .Append(",\"alloc\":").Append(JsonOut.Int(r.Alloc))
                  .Append(",\"delta\":").Append(JsonOut.NullableInt(r.Delta))
                  .Append('}');
            }
            sb.Append("]}");
            Console.WriteLine(sb.ToString());
            return 0;
        }

        if (rt.Expired)
            Console.WriteLine($"激活码已过期（到期日 {rt.ExpiresAtIso}）：已回到试用档，snapshots 只显示最新一份（续期或重新激活后恢复完整）。");
        else if (rt.Trial)
            Console.WriteLine("试用档：未激活只显示最新一份快照（激活后显示全部）。");
        Console.WriteLine($"快照 {total} 份" + (truncated ? $"，受限显示 {shown.Count} 份" : string.Empty));
        foreach (var r in shown)
        {
            var delta = r.Delta is null ? "—" : FmtSignedBytes(r.Delta.Value);
            Console.WriteLine($"#{r.Id,-5} {r.Root,-8} {r.StartedAt}  {r.Mode,-8} {FmtBytes(r.Alloc),10}  delta {delta}");
        }
        return 0;
    }

    // ---------------- growth ----------------

    public static int Growth(string[] args)
    {
        var json = Args.HasFlag(args, "--json");
        var limit = Args.IntOption(args, "--limit", DefaultLimit, 1, MaxLimit);
        var snapArg = Args.Option(args, "--snapshot");
        var fromArg = Args.Option(args, "--from");
        var toArg = Args.Option(args, "--to");
        var daysArg = Args.Option(args, "--days");

        // 参数形状先校验（校验先于读库计算）；模式互斥：
        //   · --snapshot（相邻模式）不能与 --from/--to/--days 同用；
        //   · --from 与 --to 必须同时给（--days 模式下 --to 可缺省 = 最新 done，--from 不许给）；
        //   · --days 与 --from 互斥。
        if (snapArg is not null && (fromArg is not null || toArg is not null || daysArg is not null))
        {
            Console.Error.WriteLine("--snapshot 不能与 --from / --to / --days 同用。");
            return 2;
        }
        if (daysArg is not null)
        {
            if (fromArg is not null)
            {
                Console.Error.WriteLine("--days 与 --from 互斥（--days N [--to <id>] 自己找 N 天前的基线）。");
                return 2;
            }
        }
        else if ((fromArg is null) != (toArg is null))
        {
            Console.Error.WriteLine("--from 与 --to 必须同时给出。");
            return 2;
        }

        long snapshotId = 0;
        if (snapArg is not null)
        {
            if (!long.TryParse(snapArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out snapshotId) || snapshotId <= 0)
            {
                Console.Error.WriteLine($"--snapshot 不是有效的快照 id：{snapArg}");
                return 2;
            }
        }

        long fromId = 0, toId = 0;
        if (fromArg is not null)
        {
            if (!long.TryParse(fromArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out fromId) || fromId <= 0)
            {
                Console.Error.WriteLine($"--from 不是有效的快照 id：{fromArg}");
                return 2;
            }
        }
        if (toArg is not null)
        {
            if (!long.TryParse(toArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out toId) || toId <= 0)
            {
                Console.Error.WriteLine($"--to 不是有效的快照 id：{toArg}");
                return 2;
            }
        }

        var days = 0;
        if (daysArg is not null)
        {
            if (!int.TryParse(daysArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out days) || days <= 0)
            {
                Console.Error.WriteLine($"--days 必须是正整数：{daysArg}");
                return 2;
            }
        }

        var rt = ReadLicense();

        using var store = OpenStore(args, out var exit);
        if (store is null) return exit;

        var between = fromArg is not null || daysArg is not null;
        if (!between)
        {
            // ---- 相邻模式（原行为不变）----
            if (snapArg is not null)
            {
                if (store.FindDoneSnapshot(snapshotId) is null)
                {
                    Console.Error.WriteLine($"快照 {snapshotId} 不存在或不是 done。");
                    return 2;
                }
            }
            else
            {
                var done = store.ListDoneSnapshots();
                if (done.Count == 0)
                {
                    Console.Error.WriteLine("库里没有 done 快照。");
                    return 2;
                }
                snapshotId = done[^1].Id;
            }

            var previous = store.PreviousInChain(snapshotId);
            if (previous is null)
            {
                Console.Error.WriteLine($"快照 {snapshotId} 没有可比上一份（同权限链），算不出增长。");
                return 2;
            }

            var effectiveLimitAdj = rt.Trial ? Math.Min(TrialGrowthLimit, limit) : limit;
            // 多要一行判断是否有截断（截断标记是「还有更多没显示」的实话，不是猜）
            var rowsAdj = store.ReadTopGrowth(snapshotId, effectiveLimitAdj + 1);
            var truncatedAdj = rowsAdj.Count > effectiveLimitAdj;
            var shownAdj = rowsAdj.Take(effectiveLimitAdj).ToList();

            if (json)
            {
                var sb = new StringBuilder(256);
                sb.Append("{\"trial\":").Append(JsonOut.Bool(rt.Trial))
                  .Append(",\"snapshot\":").Append(JsonOut.Int(snapshotId))
                  .Append(",\"previous\":").Append(JsonOut.Int(previous.Value.Id))
                  .Append(",\"limit\":").Append(JsonOut.Int(effectiveLimitAdj))
                  .Append(",\"truncated\":").Append(JsonOut.Bool(truncatedAdj))
                  .Append(",\"items\":[");
                for (var i = 0; i < shownAdj.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    var r = shownAdj[i];
                    sb.Append("{\"path\":").Append(JsonOut.Quote(PathFold.Fold(r.Path)))
                      .Append(",\"delta\":").Append(JsonOut.Int(r.Delta))
                      .Append(",\"alloc\":").Append(JsonOut.Int(r.Alloc))
                      .Append(",\"files\":").Append(JsonOut.Int(r.Files))
                      .Append('}');
                }
                sb.Append("]}");
                Console.WriteLine(sb.ToString());
                return 0;
            }

            if (rt.Expired)
                Console.WriteLine($"激活码已过期（到期日 {rt.ExpiresAtIso}）：已回到试用档，growth 只显示 top {TrialGrowthLimit}（续期或重新激活后恢复完整）。");
            else if (rt.Trial)
                Console.WriteLine($"试用档：未激活增长只显示 top {TrialGrowthLimit}（激活后按 --limit 显示，上限 {MaxLimit}）。");
            Console.WriteLine($"快照 #{snapshotId} 相比 #{previous.Value.Id} 的增长" +
                              (truncatedAdj ? $"（共取前 {shownAdj.Count} 条，有截断）" : "（全部）"));
            if (shownAdj.Count == 0)
            {
                Console.WriteLine("没有增长的目录。");
                return 0;
            }
            foreach (var r in shownAdj)
                Console.WriteLine($"{FmtSignedBytes(r.Delta),12}  {FmtBytes(r.Alloc),10}  {PathFold.Fold(r.Path)}");
            return 0;
        }

        // ---- 任意两份快照（--from/--to 或 --days）----
        if (daysArg is not null)
        {
            if (toId == 0)
            {
                var doneAll = store.ListDoneSnapshots();
                if (doneAll.Count == 0)
                {
                    Console.Error.WriteLine("库里没有 done 快照。");
                    return 2;
                }
                toId = doneAll[^1].Id;
            }
            var toSnap = store.FindDoneSnapshot(toId);
            if (toSnap is null)
            {
                Console.Error.WriteLine($"快照 {toId} 不存在或不是 done。");
                return 2;
            }

            var resolved = ResolveDaysBaseline(store, toId, toSnap.Value.StartedAt, toSnap.Value.Root, toSnap.Value.Mode, days);
            if (resolved.FromId is null)
            {
                Console.Error.WriteLine(resolved.Error);
                return 2;
            }
            fromId = resolved.FromId.Value;
        }
        else
        {
            var fromSnap = store.FindDoneSnapshot(fromId);
            if (fromSnap is null)
            {
                Console.Error.WriteLine($"快照 {fromId} 不存在或不是 done。");
                return 2;
            }
            var toSnap = store.FindDoneSnapshot(toId);
            if (toSnap is null)
            {
                Console.Error.WriteLine($"快照 {toId} 不存在或不是 done。");
                return 2;
            }
            if (fromId == toId)
            {
                Console.Error.WriteLine($"from 与 to 是同一份快照（#{fromId}），无法比较。");
                return 2;
            }
            if (!string.Equals(fromSnap.Value.Root, toSnap.Value.Root, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(fromSnap.Value.Mode, toSnap.Value.Mode, StringComparison.Ordinal))
            {
                Console.Error.WriteLine("不可比：不同卷或不同权限口径（"
                                        + $"#{fromId} {fromSnap.Value.Root}/{fromSnap.Value.Mode}"
                                        + $" vs #{toId} {toSnap.Value.Root}/{toSnap.Value.Mode}）");
                return 2;
            }
        }

        if (fromId == toId)
        {
            Console.Error.WriteLine($"from 与 to 是同一份快照（#{fromId}），无法比较。");
            return 2;
        }

        var effectiveLimit = rt.Trial ? Math.Min(TrialGrowthLimit, limit) : limit;
        var rows = store.ReadGrowthBetween(fromId, toId, effectiveLimit + 1);
        var truncated = rows.Count > effectiveLimit;
        var shown = rows.Take(effectiveLimit).ToList();

        if (json)
        {
            var sb = new StringBuilder(256);
            sb.Append("{\"trial\":").Append(JsonOut.Bool(rt.Trial))
              .Append(",\"from\":").Append(JsonOut.Int(fromId))
              .Append(",\"to\":").Append(JsonOut.Int(toId))
              .Append(",\"days\":").Append(daysArg is null ? "null" : JsonOut.Int(days))
              .Append(",\"limit\":").Append(JsonOut.Int(effectiveLimit))
              .Append(",\"truncated\":").Append(JsonOut.Bool(truncated))
              .Append(",\"items\":[");
            for (var i = 0; i < shown.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var r = shown[i];
                sb.Append("{\"path\":").Append(JsonOut.Quote(PathFold.Fold(r.Path)))
                  .Append(",\"delta\":").Append(JsonOut.Int(r.Delta))
                  .Append(",\"alloc\":").Append(JsonOut.Int(r.Alloc))
                  .Append(",\"allocFrom\":").Append(JsonOut.Int(r.AllocFrom))
                  .Append(",\"files\":").Append(JsonOut.Int(r.Files))
                  .Append('}');
            }
            sb.Append("]}");
            Console.WriteLine(sb.ToString());
            return 0;
        }

        if (rt.Expired)
            Console.WriteLine($"激活码已过期（到期日 {rt.ExpiresAtIso}）：已回到试用档，growth 只显示 top {TrialGrowthLimit}（续期或重新激活后恢复完整）。");
        else if (rt.Trial)
            Console.WriteLine($"试用档：未激活增长只显示 top {TrialGrowthLimit}（激活后按 --limit 显示，上限 {MaxLimit}）。");
        var notes = new List<string>();
        if (daysArg is not null) notes.Add($"近 {days} 天基线");
        notes.Add(truncated ? $"共取前 {shown.Count} 条，有截断" : "全部");
        Console.WriteLine($"快照 #{toId} 相比 #{fromId} 的增长（{string.Join("；", notes)}）");
        if (shown.Count == 0)
        {
            Console.WriteLine("没有增长的目录。");
            return 0;
        }
        foreach (var r in shown)
            Console.WriteLine($"{FmtSignedBytes(r.Delta),12}  {FmtBytes(r.Alloc),10}  {PathFold.Fold(r.Path)}");
        return 0;
    }

    /// <summary>
    /// <c>--days N</c> 的基线解析：在 <paramref name="toId"/> 的同 root + mode 链（更早的 done 快照）里
    /// 找 <c>started_at &lt;= to.startedAt − N×24h</c> 的最近一份。
    /// 取不到时错误信息给出链里最早一份的时间 / id。
    /// </summary>
    private static (long? FromId, string? Error) ResolveDaysBaseline(
        Store store, long toId, string toStartedAt, string root, string mode, int days)
    {
        if (!DateTimeOffset.TryParse(toStartedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out var toAt))
            return (null, $"快照 #{toId} 的开始时间无法解析：{toStartedAt}");

        var cutoff = toAt.AddDays(-days);
        var chain = new List<(long Id, string StartedAt, DateTimeOffset At)>();
        foreach (var row in store.ListSnapshotRows(root))
        {
            if (row.Id >= toId) continue;
            if (!string.Equals(row.Mode, mode, StringComparison.Ordinal)) continue;
            if (!DateTimeOffset.TryParse(row.StartedAt, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out var at))
                continue;
            chain.Add((row.Id, row.StartedAt, at));
        }

        if (chain.Count == 0)
            return (null, $"在 #{toId} 同链之前没有更早的 done 快照，算不出 --days {days} 基线。");

        var earliest = chain.OrderBy(x => x.At).ThenBy(x => x.Id).First();
        var hit = chain.Where(x => x.At <= cutoff).OrderByDescending(x => x.At).ThenByDescending(x => x.Id).FirstOrDefault();
        if (hit.Id == 0)
            return (null, $"在 #{toId} 同链里找不到 {days} 天前（{cutoff:yyyy-MM-dd HH:mm} 之前）的可比快照；"
                          + $"链里最早 #{earliest.Id} {earliest.StartedAt}。");

        return (hit.Id, null);
    }

    // ---------------- pending ----------------

    public static int Pending(string[] args)
    {
        var json = Args.HasFlag(args, "--json");
        var limit = Args.IntOption(args, "--limit", DefaultLimit, 1, MaxLimit);
        var cat = Args.Option(args, "--cat");
        var app = Args.Option(args, "--app");
        var minSizeRaw = Args.Option(args, "--min-size");
        double minSizeMb = 0;
        if (minSizeRaw is not null &&
            (!double.TryParse(minSizeRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out minSizeMb) || minSizeMb < 0))
        {
            Console.Error.WriteLine($"--min-size 不是有效的大小（MB）：{minSizeRaw}");
            return 2;
        }
        var rt = ReadLicense();

        using var store = OpenStore(args, out var exit);
        if (store is null) return exit;

        var rows = store.ReadPendingAll();
        var total = rows.Count;
        // 合法类别清单（appmap_categories）：pending apply 的 form=app 要求 cat 必须在这里。
        // 跟着 pending --json 一起给，AI 填归属时不用猜类别名（猜错就是 BAD_CATEGORY）。
        var categories = store.ReadAppMapCategories();

        if (rt.Trial)
        {
            if (json)
                Console.WriteLine($"{{\"trial\":true,\"total\":{total},\"truncated\":{JsonOut.Bool(total > 0)}}}");
            else if (rt.Expired)
                Console.WriteLine($"激活码已过期（到期日 {rt.ExpiresAtIso}）：已回到试用档，pending 只给总数（续期或重新激活后恢复完整）。");
            else
                Console.WriteLine($"试用档：待复核共 {total} 条（未激活只给总数；激活后可按占用倒序列出 / 按类别、应用、体积筛 top {MaxLimit}）。");
            return 0;
        }

        // 默认与筛选合并成一条路：按占用 alloc 倒序、路径升序；--cat/--app 按 form/cat、app 列筛（不用 GuessCat 兜底）。
        var filtering = cat is not null || app is not null || minSizeRaw is not null;
        IEnumerable<PendingRow> filtered = rows;
        if (cat is not null)
            filtered = filtered.Where(r => string.Equals(r.Cat ?? string.Empty, cat, StringComparison.OrdinalIgnoreCase));
        if (app is not null)
            filtered = filtered.Where(r => r.App is not null && r.App.Contains(app, StringComparison.OrdinalIgnoreCase));
        if (minSizeRaw is not null)
        {
            var minBytes = (long)(minSizeMb * 1024 * 1024);
            filtered = filtered.Where(r => r.Alloc >= minBytes);
        }

        var matched = filtered
            .OrderByDescending(static r => r.Alloc)
            .ThenBy(static r => r.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var truncated = matched.Count > limit;
        var shown = matched.Take(limit).ToList();

        if (json)
        {
            var sb = new StringBuilder(256);
            sb.Append("{\"trial\":false,\"total\":").Append(JsonOut.Int(total))
              .Append(",\"matched\":").Append(JsonOut.Int(matched.Count))
              .Append(",\"limit\":").Append(JsonOut.Int(limit))
              .Append(",\"truncated\":").Append(JsonOut.Bool(truncated))
              .Append(",\"categories\":[");
            for (var i = 0; i < categories.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(JsonOut.Quote(categories[i]));
            }
            sb.Append("],\"items\":[");
            for (var i = 0; i < shown.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var r = shown[i];
                sb.Append("{\"path\":").Append(JsonOut.Quote(PathFold.Fold(r.Path)))
                  .Append(",\"alloc\":").Append(JsonOut.Int(r.Alloc))
                  .Append(",\"files\":").Append(JsonOut.Int(r.Files))
                  .Append(",\"form\":").Append(JsonOut.Quote(r.Form ?? string.Empty))
                  .Append(",\"app\":").Append(JsonOut.Quote(r.App ?? string.Empty))
                  .Append(",\"cat\":").Append(JsonOut.Quote(r.Cat ?? string.Empty))
                  .Append(",\"note\":").Append(JsonOut.Quote(r.Note ?? string.Empty))
                  .Append(",\"reason\":").Append(JsonOut.Quote(r.Reason ?? string.Empty))
                  .Append('}');
            }
            sb.Append("]}");
            Console.WriteLine(sb.ToString());
            return 0;
        }

        Console.WriteLine($"待复核 {total} 条，按占用倒序" + (filtering ? $"，筛出 {matched.Count} 条" : string.Empty)
                          + (truncated ? $"（前 {shown.Count} 条，有截断）" : "（全部）"));
        foreach (var r in shown)
            Console.WriteLine($"{FmtBytes(r.Alloc),10}  {Dash(r.Form)}  {Dash(r.App)}/{Dash(r.Cat)}  {PathFold.Fold(r.Path)}");
        return 0;
    }

    // ---------------- 共用 ----------------

    /// <summary>
    /// 试用档限最新快照的拒绝文案（view / overview / tree 共用）：
    /// 文本走 stderr；<c>--json</c> 走 stdout <c>{"error":"TRIAL_LIMIT","message":"…","latest":…}</c>；都 exit 3。
    /// </summary>
    public static int DenyTrialSnapshot(LicenseRuntime rt, long latestId, bool json)
    {
        var msg = rt.Expired
            ? $"激活码已过期（到期日 {rt.ExpiresAtIso}）：试用档只能看最新快照（#{latestId}）；激活后可看任意历史快照。"
            : $"试用档只能看最新快照（#{latestId}）；激活后可看任意历史快照。";
        if (json)
            Console.WriteLine($"{{\"error\":\"TRIAL_LIMIT\",\"message\":{JsonOut.Quote(msg)},\"latest\":{JsonOut.Int(latestId)}}}");
        else
            Console.Error.WriteLine(msg);
        return 3;
    }

    /// <summary>
    /// 快照不存在 / 非 done（view / tree 共用）：<c>--json</c> 走 stdout <c>SNAPSHOT_NOT_FOUND</c>，文本走 stderr；都 exit 2。
    /// </summary>
    public static int SnapshotNotFound(bool json, string message)
    {
        if (json)
            Console.WriteLine($"{{\"error\":\"SNAPSHOT_NOT_FOUND\",\"message\":{JsonOut.Quote(message)}}}");
        else
            Console.Error.WriteLine(message);
        return 2;
    }

    internal static LicenseRuntime ReadLicense()
    {
        var cfg = CliConfig.Load();
        return LicenseRuntime.Evaluate(cfg, LicenseCode.TodayBeijing());
    }

    internal static Store? OpenStore(string[] args, out int exit)
    {
        exit = 0;
        var db = Path.GetFullPath(Args.Option(args, "--db") ?? Panz.Core.AppPaths.Db);
        if (!File.Exists(db))
        {
            Console.Error.WriteLine($"没有库：{db}");
            Console.Error.WriteLine("先用客户端扫一次盘，或用 --db / --data-dir 指到别的库。");
            exit = 2;
            return null;
        }
        return Store.Open(db);
    }

    internal static string FmtBytes(long bytes)
    {
        const double gb = 1024d * 1024 * 1024;
        const double mb = 1024d * 1024;
        return Math.Abs(bytes) >= gb ? $"{bytes / gb:F2} GB" : $"{bytes / mb:F1} MB";
    }

    internal static string FmtSignedBytes(long bytes)
        => (bytes >= 0 ? "+" : "-") + FmtBytes(Math.Abs(bytes));

    private static string DashBytes(long bytes) => bytes < 0 ? "—" : FmtBytes(bytes);

    private static string Dash(string? value) => string.IsNullOrEmpty(value) ? "—" : value;

    private static string ClosureText(bool? ok) => ok is null ? "未知" : ok.Value ? "OK" : "DIFF";
}
