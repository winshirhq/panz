using System.Globalization;
using System.Text;
using Panz.Core.Scan;

namespace Panz.Core.Store;

/// <summary>
/// 把库里的快照转换成现役面板 <c>dashboard.html</c> 期望的数据结构。
///
/// 为什么要这一层：那个页面（3588 行，跑了一年多）读的是 <c>window.DASH_DATA</c>
/// 加每份快照的 <c>window.SNAP_DATA[stamp]</c>，字段是老 build.ps1 定的：
///   · <c>latest.dirs</c> 是 14 项位置数组，不是对象
///   · <c>apps/cats/subs</c> 是 <c>{n,b,d}</c>
///   · <c>diff</c> 里 grown/shrunk/all/gone 四种形状
/// 改页面去适配新结构等于重写它的全部渲染代码；反过来在这里做一层薄转换，
/// 页面一行不动，出问题也只在数据边界。
///
/// 口径（与 ViewBuilder 同源，不另算一遍）：
///   · <c>apps[].b</c> = 应用根目录子树去重占用之和 → <see cref="AppView.Alloc"/>
///   · <c>cats[].b</c> = 该类所有目录 ownAlloc 之和 → <see cref="CatView.SelfAlloc"/>
///     （所以 Σ cats.b == 目录树合计，与老面板逐字节一致）
///   · <c>dirs[2]</c> 是**去重后**占用（老的 115.72 GB 是含重复，101.25 GB 才是这一列）
///
/// 已知降级（老面板有、这里还没有的）：
///   · <c>vssUsed / vssMax / vssCount</c> 一律 -1 / -1 / 0 —— 没采卷影
///   · <c>subs</c> 空数组、所有 <c>subCatIdx</c> = -1 —— 规则层还没做「非应用子分类」
///   · <c>checksumOk</c> 恒 true、<c>mapSha</c> 空、<c>orderError</c> 恒 false
///   页面本身对这几项都有兜底（`latest.subs || []`、负值当「—」），不会崩。
/// </summary>
/// <summary>
/// 一份快照里跟对比基线无关的那部分（见 <see cref="DashboardExport.BuildPart"/>）。
/// <see cref="Head"/> 是 <c>{"id":1,"stamp":"…"</c>，<see cref="Latest"/> 从 <c>,"latest":{…}</c>
/// 到 <c>…"ownerRows":{…}}</c>。拼起来时中间插入 <c>,"cmp":N</c>，后面再接 tail。
///
/// 为什么切成两段：换「对比」基线时这两段一个字节都不变，只有 diff 要重算。
/// 宿主按快照 id 缓存它，换基线就能跳过 0.6 MB 的重新序列化与重新传输
/// （树对象原样复用，省下的其实是 0.55–0.7 s 的重新建树）。
/// </summary>
public sealed class SnapshotPart
{
    public required long SnapshotId { get; init; }
    public required string Head { get; init; }
    public required string Latest { get; init; }
    public required SnapshotView View { get; init; }
    public required string Totals { get; init; }
    public required long Used { get; init; }

    /// <summary>
    /// 每个「组」展开后能看到几行 —— 键跟页面那套 ownerKey 一致（<c>a:12</c> / <c>c:3</c> / <c>f:2</c>）。
    ///
    /// 页面行尾那个「N 处」以前读 <c>children.length</c>：只有展开过、或者全量 dirs 建过整棵树的行才有，
    /// 摘要模式下整列空着（用户 2026-11-10 报的「切快照后要点一行才显示一行」）。
    /// 它跟对比基线无关，所以在 BuildPart 里算一次跟着缓存走。
    /// </summary>
    public required IReadOnlyDictionary<string, int> TopCounts { get; init; }
}

/// <summary>
/// 卷级概览（<c>panzcli overview</c> 的单一出口）：一份快照的容量 / 四卡 / 四段闭合。
///
/// 字段口径全复用 <see cref="DashboardExport.BuildPart"/> + <see cref="DashboardExport.Hidden"/> + <c>Num</c>：
///   · <c>Volume.Used</c> / <c>Total</c> / <c>Avail</c> / <c>Reserved</c> / <c>StorageReserve</c> /
///     <c>MetaBytes</c> / <c>ScanSec</c> 来自快照 <c>totals_json</c>（-1 = 没采到）；
///   · <c>Volume.Tree</c> = 目录树去重合计（<see cref="SnapshotView.TotalAlloc"/>），<c>LinkTotal</c> = 硬链接合计；
///   · <c>Hidden</c> = <see cref="DashboardExport.Hidden"/>（used − 目录树 − 预留(>0) − 元数据(>0)）；
///   · <c>ClosureOk</c>：hidden / reserved / metaBytes 都已知（&gt;= 0）时按
///     <c>used == tree + reserved(&gt;0 才计) + hidden + metaBytes(&gt;0 才计)</c> 给 true/false；任一未知为 null。
///   · <c>Avail</c> 是卷可用空间，已扣预留 —— 调用方不要再减。
/// </summary>
public sealed record SnapshotOverview(
    long Id, string Root, string StartedAt, string Stamp, string Mode, string Engine,
    long Total, long Used, long Avail, long Reserved, long StorageReserve, long MetaBytes,
    long Hidden, long Tree, long LinkTotal, long Files, long Dirs, long ScanSec, long Cluster,
    bool? ClosureOk);

public static class DashboardExport
{
    /// <summary>卷级概览：口径同 <see cref="BuildPart"/> / <see cref="Hidden"/>，不另算一遍。</summary>
    public static SnapshotOverview Overview(Store store, long snapshotId)
    {
        var part = BuildPart(store, snapshotId);
        var view = part.View;
        var totals = part.Totals;
        var used = part.Used;
        var total = Num(totals, "total");
        var avail = Num(totals, "avail");
        var reserved = Num(totals, "reserved", -1);
        var storageReserve = Num(totals, "storageReserve", -1);
        var metaBytes = Num(totals, "metaBytes", -1);
        var tree = view.TotalAlloc;
        var hidden = Hidden(totals, used, tree);

        bool? closureOk = hidden >= 0 && reserved >= 0 && metaBytes >= 0
            ? used == tree + (reserved > 0 ? reserved : 0) + hidden + (metaBytes > 0 ? metaBytes : 0)
            : null;

        var root = store.RootOf(snapshotId);
        if (root.Length == 0)
            root = view.Root;
        var startedAt = store.StartedAtOf(snapshotId) ?? string.Empty;
        var row = store.ListSnapshotRows(root).FirstOrDefault(r => r.Id == snapshotId);
        var mode = row is { Mode.Length: > 0 } ? row.Mode : "normal";
        var engine = row?.Engine ?? string.Empty;

        return new SnapshotOverview(
            Id: snapshotId,
            Root: root,
            StartedAt: startedAt,
            Stamp: StampOf(startedAt),
            Mode: mode,
            Engine: engine,
            Total: total,
            Used: used,
            Avail: avail,
            Reserved: reserved,
            StorageReserve: storageReserve,
            MetaBytes: metaBytes,
            Hidden: hidden,
            Tree: tree,
            LinkTotal: view.TotalLink,
            Files: view.TotalFiles,
            Dirs: view.Tree.Count,
            ScanSec: Num(totals, "scanSec"),
            Cluster: ClusterOf(store, snapshotId),
            ClosureOk: closureOk);
    }

    /// <summary>
    /// 概览的紧凑单行 JSON（字段顺序固定）：
    /// <c>{"snapshot":{...},"volume":{...},"cards":{...},"closureOk":true|false|null}</c>。
    /// </summary>
    public static string OverviewJson(SnapshotOverview o)
    {
        var sb = new StringBuilder(512);
        sb.Append("{\"snapshot\":{\"id\":").Append(o.Id)
          .Append(",\"root\":").Append(J(o.Root))
          .Append(",\"startedAt\":").Append(J(o.StartedAt))
          .Append(",\"stamp\":").Append(J(o.Stamp))
          .Append(",\"mode\":").Append(J(o.Mode))
          .Append(",\"engine\":").Append(J(o.Engine))
          .Append("},\"volume\":{\"total\":").Append(o.Total)
          .Append(",\"used\":").Append(o.Used)
          .Append(",\"avail\":").Append(o.Avail)
          .Append(",\"reserved\":").Append(o.Reserved)
          .Append(",\"storageReserve\":").Append(o.StorageReserve)
          .Append(",\"metaBytes\":").Append(o.MetaBytes)
          .Append(",\"hidden\":").Append(o.Hidden)
          .Append(",\"tree\":").Append(o.Tree)
          .Append(",\"linkTotal\":").Append(o.LinkTotal)
          .Append(",\"files\":").Append(o.Files)
          .Append(",\"dirs\":").Append(o.Dirs)
          .Append(",\"scanSec\":").Append(o.ScanSec)
          .Append(",\"cluster\":").Append(o.Cluster)
          .Append("},\"cards\":{\"tree\":").Append(o.Tree)
          .Append(",\"reserved\":").Append(o.Reserved)
          .Append(",\"hidden\":").Append(o.Hidden)
          .Append(",\"meta\":").Append(o.MetaBytes)
          .Append("},\"closureOk\":")
          .Append(o.ClosureOk is null ? "null" : o.ClosureOk.Value ? "true" : "false")
          .Append('}');
        return sb.ToString();
    }

    /// <summary>
    /// 首屏缓存的 key。**只在这里算** —— 宿主两处都要用它（启动短路、切快照补建），
    /// 各算一份意味着「一处算错就白写、而且只有另一条路才读得到」。
    /// </summary>
    public static string BootCacheKey(Store store, long snapshotId)
    {
        var root = store.RootOf(snapshotId);
        if (root.Length == 0)
            root = "C:" + System.IO.Path.DirectorySeparatorChar;
        return ViewCache.Key(store, ViewCache.Kind.Boot, snapshotId, 0, store.SnapshotShellKey(root));
    }

    /// <summary>
    /// 取首屏 JSON：先看磁盘缓存，没有再算并写回。
    ///
    /// <para>
    /// 启动路径（要 JSON 去渲染）和切快照的补建（只要落盘）用的是同一份逻辑，
    /// 区别只是前者拿走结果、后者丢掉 —— 缓存 key、写盘时机、日志都只有一处。
    /// </para>
    /// <para>
    /// <paramref name="part"/> 只在现算时非 null：调用方拿去塞内存缓存（省下次建树）。
    /// </para>
    /// </summary>
    public static string BootJson(Store store, long snapshotId,
        out string key, out SnapshotPart? part, out bool fromCache)
    {
        part = null;
        fromCache = false;
        key = BootCacheKey(store, snapshotId);

        if (ViewCache.TryRead(key) is { } cached)
        {
            ViewCache.Hits++;
            fromCache = true;
            return cached;
        }

        ViewCache.Misses++;
        var json = BuildBoot(store, snapshotId, out part);
        ViewCache.Write(key, json);
        Core.Diagnostics.ErrorLog.Note("cache",
            $"boot write #{snapshotId} {json.Length:N0} chars {System.IO.Path.GetFileName(key)}");
        return json;
    }

    /// <summary>
    /// 只补缓存，不要结果（切到该盘最新一份时用）。已经存在就什么都不做。
    /// </summary>
    public static void WarmBootCache(Store store, long snapshotId)
    {
        if (snapshotId <= 0)
            return;
        _ = BootJson(store, snapshotId, out _, out _, out _);
    }

    /// <summary>引导数据：<c>{ meta, series, snap }</c>，宿主一次注入，页面立刻可渲染。</summary>
    public static string BuildBoot(Store store, long snapshotId) => BuildBoot(store, snapshotId, out _);

    /// <summary>
    /// 同 <see cref="BuildBoot(Store, long)"/>，但把已经算好的 <see cref="SnapshotPart"/> 交出去。
    /// 宿主拿它塞进缓存：切走再切回来时不用把 ViewBuilder 重跑一遍（8.3 万行 600 ms）。
    /// </summary>
    public static string BuildBoot(Store store, long snapshotId, out SnapshotPart part)
    {
        var sb = new StringBuilder(1 << 20);
        // 先拿 root，再按 root 取 done 快照：多卷之后趋势线只认自己那个盘，
        // 不然 C 的折线里会混进 D 的点。
        // 只查 root 这一列（RootOf），不要 ListSnapshots —— 后者连 raw_json 一起读（几十 MB）。
        var root = store.RootOf(snapshotId);
        if (root.Length == 0)
            root = "C:\\";
        var all = store.ListDoneSnapshots(root);
        var current = all.FirstOrDefault(s => s.Id == snapshotId);
        var volume = VolumeOf(root);

        sb.Append("{\"dash\":{\"meta\":{");
        sb.Append("\"generatedAt\":").Append(J(NowIso()));
        sb.Append(",\"volume\":").Append(J(volume));
        sb.Append(",\"keepDays\":90");
        sb.Append(",\"clusterSize\":").Append(ClusterOf(store, snapshotId));
        sb.Append(",\"tickCount\":0");
        sb.Append(",\"fullCount\":").Append(all.Count);
        sb.Append(",\"dataUrl\":\"\"");
        sb.Append(",\"latestStamp\":").Append(J(StampOf(current.StartedAt)));
        // 快照的**标识**是 id，不是 stamp。stamp 是分钟级标签，同一分钟扫两次（跨卷也算）
        // 会撞成同一个字符串 —— 拿它当键，点下拉里第二份会取到第一份的数据。
        // stamp 留着只用于显示和与脚本版对账。
        sb.Append(",\"latestId\":").Append(snapshotId);
        sb.Append(",\"mapSha\":\"\"");
        sb.Append(",\"snapshots\":[");
        for (var i = 0; i < all.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(J(StampOf(all[i].StartedAt)));
        }
        sb.Append("],\"dataStamps\":[");
        for (var i = 0; i < all.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(J(StampOf(all[i].StartedAt)));
        }
        sb.Append("],\"dataIds\":[");
        for (var i = 0; i < all.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(all[i].Id);
        }
        sb.Append("]},\"series\":[");

        // 趋势点要带权限口径。页面按「当前选中快照的口径」过滤区间 —— 一份 normal
        // 夹在两份 elevated 之间，折线上的「区间内已用」就是两个口径相减的假数。
        // ListDoneSnapshots 不带 mode，从快照行摘要里取（snaps 那一段也用这份，不查两遍）。
        var rowDigests = store.ListSnapshotRows(root).OrderBy(r => r.Id).ToList();
        var modeById = new Dictionary<long, string>();
        foreach (var row in rowDigests)
        {
            modeById[row.Id] = row.Mode.Length > 0 ? row.Mode : "normal";
        }

        // 趋势点：只有落了 used/avail 的快照才能画。
        // 改造前的老快照没有这两个数，硬塞 0 会把折线拽到底，宁可少一个点。
        var first = true;
        foreach (var s in all)
        {
            var used = s.Totals is null ? 0 : Num(s.Totals, "used");
            var avail = s.Totals is null ? 0 : Num(s.Totals, "avail");

            // 最新一份缺 used/avail（改造前采的）时用实时卷容量补一个点，
            // 否则趋势图一个点都没有、快照下拉也是空的。历史份不补。
            if ((used <= 0 || avail <= 0) && s.Id == snapshotId)
            {
                var (vt, vf, _, _) = VolumeInfo.GetSpace(root);
                if (vt > 0)
                {
                    if (used <= 0) used = vt - vf;
                    if (avail <= 0) avail = vf;
                }
            }

            if (used <= 0 || avail <= 0) continue;

            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"t\":").Append(J(IsoOf(s.StartedAt)));
            sb.Append(",\"a\":").Append(avail);
            sb.Append(",\"u\":").Append(used);
            // 趋势图只画已用 / 可用 / 预留。隐藏那条 2026-12-07 删了（用户要求）：
            // 它是「卷已用 − 目录树合计 − 预留 − 元数据」的余数，混着读不到的目录和
            // 没量到的元数据，一条线看不出是哪种在动。要看得去「隐藏的目录 / 大小」卡。
            // 预留存储（NTFS 满盘保命预留 + Windows 保留存储）：-1 = 这份没采到，0 = 确实没有。
            // 它是 0.x~几 GB，左轴是几百 GB，所以单独画在右轴上。
            sb.Append(",\"r\":").Append(s.Totals is null ? -1 : Num(s.Totals, "reserved", -1));
            sb.Append(",\"k\":\"full\"");
            sb.Append(",\"m\":").Append(J(modeById.TryGetValue(s.Id, out var mode) ? mode : "normal"));
            sb.Append('}');
        }

        // ---- snaps：快照列表（和 series 分开）----
        //
        // series 只管趋势：画不了点（没落 used/avail）的快照必须剔掉，否则折线被拽到底。
        // 列表要显示**全部**快照 —— 之前两者共用同一个数组，结果 8 份快照只列出 4 份，
        // 用户看到的就是「列表跟库里对不上」。
        //
        // 变化量直接用库里存的 delta（同 root/mode 才比过；engine 不参与，不变量 6）。
        // 页面原来拿相邻两行的 used 相减：一份 normal 一份 elevated 也照样减，
        // 而 elevated 比 normal 多看见 300 个目录 —— 那个差值是假的。
        sb.Append("],\"snaps\":[").Append(BuildSnapListJson(store, root, rowDigests));
        part = BuildPart(store, snapshotId, fillVolume: true);
        sb.Append("]},\"snap\":").Append(BuildSnapshot(store, part, 0)).Append('}');
        return sb.ToString();
    }

    /// <summary>
    /// 快照清单的 JSON 数组内容（不含外面的 <c>[]</c>）：该卷全部 done 快照，
    /// 字段与 <see cref="BuildBoot"/> 的 <c>snaps</c> 段一一对应（含备注 <c>note</c>）。
    /// 首屏 boot 与「保存备注后只刷新清单」共用这一份，不两写。
    /// </summary>
    public static string BuildSnapListJson(Store store, string root)
        => BuildSnapListJson(store, root, null);

    private static string BuildSnapListJson(
        Store store, string root, IReadOnlyList<Store.SnapshotRowDigest>? rowDigests)
    {
        var rows = rowDigests ?? store.ListSnapshotRows(root).OrderBy(r => r.Id).ToList();
        var sb = new StringBuilder(1024);
        // 每组（权限口径）的上一份：stamp 用来显示「对比 2026-11-02 23:42」，
        // id 用来在页面里定位那一行 —— 两份同 stamp 时只有 id 能区分。
        var lastByMode = new Dictionary<string, (long Id, string Stamp)>(StringComparer.Ordinal);
        // 卷级变化：本份 used − 同口径上一份 used。列表「较上次」和第一行「较 <时间>」
        // 都用它 —— 用户要看的是「盘上多了/少了多少」，不是目录树合计的差。
        var lastUsedByMode = new Dictionary<string, long>(StringComparer.Ordinal);

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (i > 0)
                sb.Append(',');

            var mode = row.Mode.Length > 0 ? row.Mode : "normal";
            var rowUsed = Num(row.Totals, "used");
            var rowAvail = Num(row.Totals, "avail");

            sb.Append("{\"t\":").Append(J(IsoOf(row.StartedAt)));
            sb.Append(",\"i\":").Append(row.Id);
            sb.Append(",\"s\":").Append(J(StampOf(row.StartedAt)));
            sb.Append(",\"m\":").Append(J(mode));
            // 扫描引擎：列表要显示「MFT / 枚举」—— 用户看不出快照为什么快 20 倍，
            // 也看不出两份数字为什么不一致，engine 是唯一线索。空（老快照）= 不知道。
            sb.Append(",\"e\":").Append(J(row.Engine));
            // 扫描墙钟耗时（秒）。duration_ms 与它同源（都是 scanSec × 1000），
            // 老快照没落这个字段 → 0，页面画「—」，不能画成 0 秒。
            sb.Append(",\"sec\":").Append(Num(row.Totals ?? "{}", "scanSec"));
            sb.Append(",\"d\":").Append(Num(row.Totals ?? "{}", "dirCount"));
            // 无权限目录数：**管理员也读不全**（实测 elevated=45、normal=194），
            // 组头要如实写，不能再说「全部目录可见」。
            sb.Append(",\"dn\":").Append(Num(row.Totals ?? "{}", "deniedCount"));
            sb.Append(",\"c\":").Append(row.DirAlloc);
            sb.Append(",\"u\":").Append(rowUsed);
            sb.Append(",\"v\":").Append(rowAvail);
            // 快照备注（迁移 024 的 snapshots.note）：空串 = 没有备注。
            // 顶部「当前快照」栏不显示；列表第二行 / 对比栏 / 对比下拉只读展示。
            sb.Append(",\"note\":").Append(J(row.Note));

            if (row.Delta is { } delta)
                sb.Append(",\"g\":").Append(delta);
            else
                sb.Append(",\"g\":null");

            // du = 卷级已用之差。两侧都得有 used 才算（老快照没落 used，缺一边就 null）
            if (rowUsed > 0 && lastUsedByMode.TryGetValue(mode, out var prevUsed) && prevUsed > 0)
                sb.Append(",\"du\":").Append(rowUsed - prevUsed);
            else
                sb.Append(",\"du\":null");

            // 对比对象：同权限模式的上一份。列表要给「vs 哪一份」的提示，
            // 否则 +5.70 GB 摆在一堆 -233 MB 中间会被当成算错。
            if (lastByMode.TryGetValue(mode, out var prev))
            {
                sb.Append(",\"ps\":").Append(J(prev.Stamp));
                sb.Append(",\"pi\":").Append(prev.Id);
            }
            else
            {
                sb.Append(",\"ps\":\"\",\"pi\":0");
            }
            sb.Append('}');

            lastByMode[mode] = (row.Id, StampOf(row.StartedAt));
            if (rowUsed > 0) lastUsedByMode[mode] = rowUsed;
        }

        return sb.ToString();
    }

    /// <summary>
    /// 单份快照：<c>{ stamp, latest, diff }</c>。切换快照时宿主单独推这一段。
    /// </summary>
    /// <param name="fillVolume">
    /// 老快照（改造前采集的）totals 里没有 used/avail —— 那时还没写这两个字段。
    /// 为 true 时用「此刻」的卷容量补上，只对最新一份有意义：不给的话概览卡全是 0.00 GB、
    /// 「最新全量快照」列表也因为是空 series 而显示「还没有全量快照」，看起来像没数据。
    /// 历史快照切过去仍按原样（0 → 页面画成「—」），不拿今天的数据冒充昨天。
    /// </param>
    /// <param name="compareId">
    /// 对比基线：**0 = 同链上一份**（root + mode 相同的那份，缺省行为，跟以前一样）；
    /// **大于 0 = 指定任意一份更早的快照**（面板上「对比」选的那份）。engine 不参与 ——
    /// 引擎升级后的两份照样能比，只有权限口径不同才是「不能相减」。
    ///
    /// 不论哪一种，delta 都是**现场按基线重算**的（见 <see cref="DeltaMaps"/>），
    /// 不读库里存的 dir_metrics.delta —— 那条值只对着「扫这一份时的上一份」算过。
    /// 产出的 JSON 里带 <c>cmp</c> = 实际用的基线 id（0 = 没有基线），页面据此命名概述文件。
    /// </param>
    public static string BuildSnapshot(Store store, long snapshotId, bool fillVolume = false, long compareId = 0)
        => BuildSnapshot(store, BuildPart(store, snapshotId, fillVolume), compareId);

    /// <summary>同 <see cref="BuildSnapshot(Store, long, bool, long)"/>，但主体由调用方给（可缓存复用）。</summary>
    public static string BuildSnapshot(Store store, SnapshotPart part, long compareId)
    {
        var diff = BuildTail(store, part, compareId);
        return part.Head
               + ",\"cmp\":" + diff.BaselineId
               + part.Latest
               + ","
               + diff.Json
               + "}";
    }

    /// <summary>
    /// 一份快照里**跟对比基线无关**的那部分：头部（id / stamp）、latest 段（top / ownerRows /
    /// 卷级汇总）与整棵树。
    ///
    /// dirs 不在里面 —— 它由 <see cref="BuildDirsJson"/> 单独序列化（15 MB），从不进 part。
    /// apps / cats / catApps / diff 也不在，它们依赖基线，属于 <see cref="BuildTail"/>。
    ///
    /// 拆出来是为了复用：同一份快照换「对比」基线时，这整段（latest 0.15 MB + 34 MB 的树对象图）
    /// 一个字节都不会变，只有 tail 要重算。宿主按快照 id 缓存这个对象 ——
    /// 实测 1.5 s → 0.3 s（2026-11-09）。
    /// </summary>
    public static SnapshotPart BuildPart(Store store, long snapshotId, bool fillVolume = false)
    {
        var __sw = System.Diagnostics.Stopwatch.StartNew();
        var __a0 = Core.Diagnostics.ErrorLog.AllocMb();
        var view = ViewBuilder.Build(store, snapshotId);
        var __tView = __sw.ElapsedMilliseconds;
        var __aView = Core.Diagnostics.ErrorLog.AllocMb();
        var totals = store.ReadTotalsJson(snapshotId) ?? "{}";
        // 单列查一次就够。**别用 ListSnapshots().FirstOrDefault()** —— 那张表带着 raw_json，
        // 几十份合计三十几 MB，为了一个时间字符串全读进来（2026-11-20 实测：66 MB/次）。
        var startedAt = store.StartedAtOf(snapshotId) ?? string.Empty;

        // 卷级三个数：优先用快照里落的，缺了才用实时值兜底。
        var total = Num(totals, "total");
        var avail = Num(totals, "avail");
        var used = Num(totals, "used");
        if (fillVolume && (used <= 0 || total <= 0))
        {
            var (vt, vf, _, _) = VolumeInfo.GetSpace(view.Root);
            if (vt > 0)
            {
                if (total <= 0) total = vt;
                if (avail <= 0) avail = vf;
                if (used <= 0) used = vt - vf;
            }
        }

        // 应用 / 类别名 → 下标。老面板全靠下标寻址，名字只用来显示。
        var appIdx = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < view.Apps.Count; i++) appIdx[view.Apps[i].App] = i;
        var catIdx = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < view.Cats.Count; i++) catIdx[view.Cats[i].Cat] = i;

        var head = new StringBuilder(96);
        head.Append("{\"id\":").Append(snapshotId);
        head.Append(",\"stamp\":").Append(J(StampOf(startedAt)));

        // body 从 "latest" 起 —— 这一段跟基线无关（dirs / apps / cats / catApps 都不含差异），
        // 换基线时能整段复用。cmp 单独在拼装时插进 head 和 body 之间。
        //
        // latest 段实测 0.2 MB 以下：C 盘 89,008 节点 → 75,434 字符；没归类的卷更小（F 盘
        // 111,031 节点只有 1,841 字符，ownerRows 是空的）。差距全在 ownerRows 的行数上。
        //
        // 容量给 1<<16（64 K 字符 = 128 KB），写完最多扩容一到两次。
        // 原来写的是 1 << 24 —— 那是 ownerRows 还全量发（一份 13.4 MB）的年代定的，
        // 现在实际只用 75 K，**每次切快照都白分配 32 MB 并直接进 LOH**，
        // 是「切一份快照分配 258 MB」里的第二大项（2026-11-20 用 AllocatedBytes 量出来的）。
        // 别拿这个容量估输出大小。（BuildDirsMessage 那个 1 << 24 是真的要写 15 MB，别混。）
        var sb = new StringBuilder(1 << 16);
        sb.Append(",\"latest\":{");
        sb.Append("\"t\":").Append(J(IsoOf(startedAt)));
        sb.Append(",\"total\":").Append(total);
        sb.Append(",\"avail\":").Append(avail);
        sb.Append(",\"used\":").Append(used);
        sb.Append(",\"fileCount\":").Append(view.TotalFiles);
        sb.Append(",\"cloudBytes\":").Append(Num(totals, "cloudBytes"));
        // NTFS 元数据（$MFT / $LogFile / $Bitmap …）：MFT 引擎是全集，NtQuery 只有能按名字
        // 读到的那部分（索引块 + $MFT 等，C 盘约 85%）。0 / -1 = 这份没量到。
        // 面板用它出「NTFS 元数据」卡，并从 hidden 里减掉 —— 否则同一块空间两张卡各说一遍。
        sb.Append(",\"metaBytes\":").Append(Num(totals, "metaBytes", -1));
        sb.Append(",\"deniedCount\":").Append(Num(totals, "deniedCount"));
        // 卷影副本：-1 = 这次没采到（非提权），面板据此画「—」而不是 0。
        sb.Append(",\"vssUsed\":").Append(Num(totals, "vssUsed", -1));
        sb.Append(",\"vssMax\":").Append(Num(totals, "vssMax", -1));
        sb.Append(",\"vssCount\":").Append(Num(totals, "vssCount", -1));
        // 预留存储（NTFS 满盘保命预留 + Windows 保留存储）：-1 = 这份快照没采到，0 = 确实没有。
        // 页面据此出「预留存储」卡，并从 hidden 里减掉 —— 读不到时不减，不能把「不知道」当 0。
        sb.Append(",\"reserved\":").Append(Num(totals, "reserved", -1));
        // 上面那个数里属于 Windows 保留存储的部分：系统盘占九成以上，数据盘是 0。
        // -1 = 没拆出来（老快照没有这个字段，走了卷设备兜底），页面只显示总数不显示拆分。
        sb.Append(",\"storageReserve\":").Append(Num(totals, "storageReserve", -1));
        sb.Append(",\"dirCount\":").Append(view.Tree.Count);
        // 卷根的去重占用 = 「目录树合计」那张卡的值（也是 hidden 公式里的被减数）。
        // 以前页面从 dirs 里找根行拿它，目录树改成按需之后首帧没有 dirs，所以直接给。
        sb.Append(",\"rootAlloc\":").Append(view.TotalAlloc);
        // 隐藏 = used − 目录树 − 预留存储 − NTFS 元数据。**成品直接给，别让前端再拼一遍。**
        // 这条口径已经改过两次，而前端手里是同样四样原料、自己写了一遍公式：
        // 后端加 metaBytes 那次它没跟，结果是「元数据 2.13 GB」和「隐藏 2.18 GB」
        // 把同一块空间各说了一遍（2026-12-07 截图）。发成品就不会再分叉。
        // 没基线（单快照 / 基线还没扫）时前端也只能靠这个数。
        sb.Append(",\"hidden\":").Append(Hidden(totals, used, view.TotalAlloc));
        // 硬链接合计：概览「目录树合计」卡片要显示「按路径 X，其中硬链接 Y」。
        // 这两个数以前是页面遍历全量 dirs 加出来的，按需加载后首屏没有 dirs，卡片会整张消失。
        sb.Append(",\"linkTotal\":").Append(view.TotalLink);
        sb.Append(",\"scanSec\":").Append(Num(totals, "scanSec"));
        sb.Append(",\"cluster\":").Append(ClusterOf(store, snapshotId));
        sb.Append(",\"checksumOk\":true,\"orderError\":false,\"mapSha\":\"\"");

        // 「无主」不再是分类表里的一行（2026-11-02 摘掉），前端按「类别下标 < 0」自己合成那一档，
        // 所以这里也不再有 nonAppCat 字段。

        // ---- top：只发根 + 一级子目录 ----
        //
        // 2026-11-10 起目录树改成「点开才要这一层」：13.5 MB 的 dirs 一次推给页面，
        // 光字符串传输 + JSON.parse + 建 8.3 万个节点就要 1 s 上下，而用户第一屏只看得到
        // C:// 下面那十几个目录。这里只发两层，其余由 <c>kids</c> 动作按路径要。
        //
        // 行格式仍是 15 项（不能动，前端到处按 length 判断），第 16 项是 hasKids ——
        // 没有它，页面分不出「叶子」和「还没加载」，箭头画不对。
        var rootPath = view.Root;
        var parents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in view.Tree)
        {
            if (n.ParentPath.Length > 0)
                parents.Add(n.ParentPath);
        }

        sb.Append(",\"top\":[");
        var firstTop = true;
        foreach (var n in view.Tree)
        {
            var depth = n.ParentPath.Length == 0 ? 0 : (string.Equals(n.ParentPath, rootPath, StringComparison.Ordinal) ? 1 : 2);
            if (depth > 1)
                continue;

            if (!firstTop) sb.Append(',');
            firstTop = false;
            AppendDirRow(sb, n, appIdx, catIdx, parents.Contains(n.Path));
        }
        sb.Append(']');
        var __aTop = Core.Diagnostics.ErrorLog.AllocMb();

        // ---- ownerRows：按主体每组的顶层目录行 ----
        //
        // 「按主体」第二层以前是点开时向宿主要（owners 动作）。数据量不大（每组就几行到几十行），
        // 但每次都要一次往返；part 缓存没命中时还要重建整棵树（400~700 ms），
        // 用户看到的就是「切快照再切回来，点开还在转圈」（2026-11-10 报的）。
        // 这里跟 top 一起发下去，第二层就完全本地化；第三层（目录里往下）仍走 kids 按路径要。
        //
        // 体量：只发「父不在同一组」的行，实测本机 1100 行上下 / 100 KB 左右。
        var ownerTops = BuildOwnerTops(view, appIdx);
        var __aTops = Core.Diagnostics.ErrorLog.AllocMb();
        sb.Append(",\"ownerRows\":{");
        var firstGroup = true;
        foreach (var kv in ownerTops)
        {
            if (!firstGroup) sb.Append(',');
            firstGroup = false;
            JsonWrite.AppendQuoted(sb, kv.Key);
            sb.Append(":[");
            for (var i = 0; i < kv.Value.Count; i++)
            {
                if (i > 0) sb.Append(',');
                AppendDirRow(sb, kv.Value[i], appIdx, catIdx, parents.Contains(kv.Value[i].Path));
            }
            sb.Append(']');
        }
        sb.Append('}');

        // latest 到此结束（dirs 是它最后一项）。**这一段与对比基线无关**：
        // apps / cats 里的 "d"（自身变化）是拿基线算出来的，所以它们不进缓存段。
        sb.Append('}');
        var __tBody = __sw.ElapsedMilliseconds;
        Core.Diagnostics.ErrorLog.Note("snap-build",
            $"#{snapshotId} view={__tView} body={__tBody - __tView} ms  chars={head.Length + sb.Length} "
            + $"alloc={__aView - __a0}(view)+{__aTop - __aView}(top)+{__aTops - __aTop}(owners)"
            + $"+{Core.Diagnostics.ErrorLog.AllocMb() - __aTops}(rows) MB");

        return new SnapshotPart
        {
            SnapshotId = snapshotId,
            Head = head.ToString(),
            Latest = sb.ToString(),
            View = view,
            Totals = totals,
            Used = used,
            TopCounts = ownerTops.ToDictionary(kv => kv.Key, kv => kv.Value.Count, StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// 每组「展开后能看到几行」—— 页面行尾那个「N 处」。
    ///
    /// 口径跟页面的 topLevelPaths 一致：**父不在同一组**才算顶层。组只有两种分法，
    /// 各算一套（同一条目录同时属于「主体组」和「类别组」，两套都要）：
    ///   · 主体组：appIdx ≥ 0 → <c>a:idx</c>，否则按形态 <c>f:form</c>
    ///   · 类别组：catIdx ≥ 0 → <c>c:idx</c>，否则按形态 <c>f:form</c>
    /// 只看父不看更远的祖先：同组的目录是连成片的一棵子树，父不同组就不可能祖父同组
    /// （父若属于这一组，它一定在树里 —— 归属就是从树算出来的）。
    /// 父不在树里（没采到的小目录）也按顶层算，跟页面一致。
    /// </summary>
    /// <summary>
    /// 每个「主体组」展开后能看到哪些行 —— 只取每组的顶层（父不在同一组）。
    ///
    /// 两个用途共用同一套口径（不能各算一套，否则「N 处」和展开后的行数会对不上）：
    ///   · <c>ownerRows</c>：随快照发下去，页面点开主体行直接本地建，不用再往返宿主；
    ///   · <see cref="SnapshotPart.TopCounts"/>：行尾「N 处」的数字。
    ///
    /// 组 = <c>a:应用下标</c>（有归属）/ <c>f:形态下标</c>（没归属的按形态分桶）。
    /// 类别维度不发（页面已经能用 <c>catApps</c> 交叉表本地建）。
    /// </summary>
    private static Dictionary<string, List<DirNode>> BuildOwnerTops(
        SnapshotView view,
        IReadOnlyDictionary<string, int> appIdx)
    {
        // 组名先按「下标 → 字符串」预生成一次。
        // 以前是每个节点现拼 `"a:" + ai`：8.8 万个节点、内容只有一百来种，等于
        // 白造 8.8 万个一模一样的短字符串（连同它们的对象头，几 MB 的纯垃圾）。
        var appKeys = new string[appIdx.Count];
        for (var i = 0; i < appKeys.Length; i++)
            appKeys[i] = "a:" + i;

        // FormIdx 只会回 0–4（app_cat / wide / nonapp / none / scatter），写死五个就够
        string[] formKeys = ["f:0", "f:1", "f:2", "f:3", "f:4"];

        var group = new Dictionary<string, string>(view.Tree.Count, StringComparer.Ordinal);

        foreach (var n in view.Tree)
        {
            // 跟页面一样：0 字节的行不出行（容器除外，容器行无条件显示）。
            // 页面那条判据里还有「本次有变化」一项，宿主这里没有 diff，少数 0 字节但
            // 子树有变化的行会少算 —— 差个位数，换来的是这个数不随展开状态跳变。
            if (n.Alloc <= 0 && FormIdx(n.Form) != 1) continue;

            // 盘符根（C://）不算任何主体的「一处」：页面在 pickGroupNodes 里明确跳过它
            // （trimTail(path).Length <= 3），留下它整棵树都会挂在它下面。
            // 「卷根散文件」这个主体名下就只有 C:// 一行，不跳的话 tc = 1，页面据此画出
            // 一个永远展不开的「+」（2026-11-10 用户报的）。
            if (n.ParentPath.Length == 0) continue;

            // appIdx 的下标是连续的（BuildPart 里按 view.Apps 的顺序填 0..N-1），
            // 所以这里直接按下标取预生成的组名。
            var ai = n.AppId.Length > 0 && appIdx.TryGetValue(n.AppId, out var a) ? a : -1;
            group[n.Path] = ai >= 0 ? appKeys[ai] : formKeys[FormIdx(n.Form)];
        }

        var tops = new Dictionary<string, List<DirNode>>(StringComparer.Ordinal);

        foreach (var n in view.Tree)
        {
            if (!group.TryGetValue(n.Path, out var own)) continue;

            // 父也在这一组 → 它会作为子行挂上去，不必单独发（发过去也只是被建森林收敛掉）。
            //
            // 容器是例外，必须照发：页面上容器行的占用是「自身 + 子容器」逐层累加的
            // （containerRow → nearestContainers 走的是这棵树的孩子），只发最外层那一个，
            // 嵌套在里面的子容器就不在树里了，容器行的数字会凭空变小。
            // 容器本来就没几个（实测整个 C 盘 32 个），全发不心疼。
            if (n.ParentPath.Length > 0 &&
                group.TryGetValue(n.ParentPath, out var parentGroup) &&
                parentGroup == own &&
                FormIdx(n.Form) != 1) continue;

            if (!tops.TryGetValue(own, out var list))
            {
                list = [];
                tops[own] = list;
            }
            list.Add(n);
        }

        return tops;
    }

    /// <summary>
    /// 一行目录（15 项位置数组），**不带结尾的 <c>]</c>** —— 调用方要再补 hasKids 之类的字段。
    ///
    /// 15 项的顺序不能动：前端到处按 <c>entry.length &gt; N</c> 判断老快照，
    /// 少一项就会让「形态」退回默认值（已删目录曾经整批显示成「杂项」，就是这么来的）。
    /// </summary>
    /// <summary>
    /// 写一行「按主体」摘要。**字段清单只在这里定义** —— 前端读的是
    /// <c>n / b / d / sa / ol / of / oc / rc / tc / den</c>，加字段时
    /// 这行注释和 <see cref="AppendCatRow"/> 一起看一眼就够了。
    /// <para>
    /// <paramref name="delta"/> 为 null 表示「没有基线」，用快照自带的值；
    /// 传了就用基线算出来的（<c>d</c> 字段依赖对比对象，所以不进缓存段）。
    /// </para>
    /// </summary>
    private static void AppendAppRow(StringBuilder sb, AppView a, long? delta, int topCount)
    {
        sb.Append("{\"n\":").Append(J(a.App))
          .Append(",\"b\":").Append(a.Alloc)          // 占用（子树去重口径）
          .Append(",\"d\":").Append(delta ?? a.OwnDelta)  // 自身变化
          .Append(",\"sa\":").Append(a.SelfAlloc)     // 自身占用
          .Append(",\"ol\":").Append(a.OwnLink)       // 硬链接
          .Append(",\"of\":").Append(a.OwnFiles)      // 文件数
          .Append(",\"oc\":").Append(a.OwnCloud)      // 云占位
          .Append(",\"rc\":").Append(a.DirCount)      // 目录数（判能不能展开）
          .Append(",\"tc\":").Append(topCount)        // 展开后几行（「N 处」）
          .Append(",\"den\":").Append(a.HasDenied ? 1 : 0)  // 这一组有无读不到的目录
          .Append('}');
    }

    /// <summary>
    /// 写一行「按类别」摘要。比 apps 少 <c>sa</c>（b 本身就是自身口径）和
    /// <c>tc</c>（第二层是交叉表，页面自己数）。
    /// </summary>
    private static void AppendCatRow(StringBuilder sb, CatView c, long? delta)
    {
        sb.Append("{\"n\":").Append(J(c.Cat))
          .Append(",\"b\":").Append(c.SelfAlloc)      // 自身占用（类别的 b 就是这个口径）
          .Append(",\"d\":").Append(delta ?? c.OwnDelta)
          .Append(",\"of\":").Append(c.OwnFiles)
          .Append(",\"oc\":").Append(c.OwnCloud)
          .Append(",\"ol\":").Append(c.OwnLink)
          .Append(",\"rc\":").Append(c.DirCount)
          .Append(",\"den\":").Append(c.HasDenied ? 1 : 0)
          .Append('}');
    }

    /// <summary>
    /// 写一个形态桶行（未归类 / 容器 / 杂项 / 零散目录）。
    /// <paramref name="form"/> 是**页面那套**下标（1/2/3/4），不是库里 form_ref 的值。
    /// <para>
    /// 桶行的「占用」是自身口径（Σ 无归属目录的 ownAlloc），不是子树口径 ——
    /// 所以 b 和 sa 恒等。
    /// </para>
    /// </summary>
    private static void AppendBucketRow(StringBuilder sb, int form, string formKey, AppView bv,
        DeltaMaps? deltas, int topCount)
    {
        // d 跟 apps 走同一套：有基线就用按基线重算的形态聚合（含已删目录），
        // 没有基线才退回库里存的那个值。**不能一律用 bv.OwnDelta** —— 它是对着
        // 「扫这份时的同链上一份」算的，换基线（或基线带删除）之后跟页面上展开的子行
        // 不在同一个区间：杂项折叠显示 +25.2 MB、点开是 −2.19 GB（2026-12-08 用户报的）。
        var delta = deltas is null ? bv.OwnDelta : deltas.FormOwn.GetValueOrDefault(formKey);
        sb.Append("{\"f\":").Append(form)
          .Append(",\"b\":").Append(bv.SelfAlloc)
          .Append(",\"d\":").Append(delta)
          .Append(",\"sa\":").Append(bv.SelfAlloc)
          .Append(",\"ol\":").Append(bv.OwnLink)
          .Append(",\"of\":").Append(bv.OwnFiles)
          .Append(",\"oc\":").Append(bv.OwnCloud)
          .Append(",\"rc\":").Append(bv.DirCount)
          .Append(",\"tc\":").Append(topCount)
          // den：这一桶里有没有读不到的目录。跟 apps / cats 一样，
          // 少了它桶行永远不标黄（2026-11-18 加字段时漏了这第七处）。
          .Append(",\"den\":").Append(bv.HasDenied ? 1 : 0)
          .Append('}');
    }

    /// <summary>
    /// 写一行目录（15 个基础字段 + hasKids + selfDenied + <c>]</c>）。
    ///
    /// <para>
    /// <b>行格式只能在这里改。</b> 2026-11-18 加 selfDenied 时，代码里有六处
    /// 各自拼行尾（top / kids ×2 / ownerRows / 分组 / 全量 dirs），改了四处漏了两处，
    /// 表现出来是「首屏对、一展开就不对」「按主体对、按类别不对」——
    /// 都是静默降级，不报错。现在把 hasKids 一起收进来，调用点没有机会漏。
    /// </para>
    /// </summary>
    private static void AppendDirRow(
        StringBuilder sb, DirNode n,
        IReadOnlyDictionary<string, int> appIdx, IReadOnlyDictionary<string, int> catIdx,
        bool hasKids)
    {
        // 直接写进大串，不先拼一个临时 StringBuilder —— 8.2 万条路径，每条省两次分配。
        sb.Append('[');
        JsonWrite.AppendQuoted(sb, n.Path);
        sb.Append(',');
        sb.Append(n.Size).Append(',');
        // [2] = 去重后占用。**不能再减 n.Link**：dir_metrics.alloc 存的就是去重值
        // （BuildStep：alloc = DirRec.UniqueAlloc = Alloc − Link），这里再减一次就是扣两遍 —
        // 2026-10-31 实测 C:\ 行显示 87.63 GB，而「目录树合计」卡片是 102.11 GB，
        // 差的正好是硬链接 14.48 GB；连带「占用 + 硬链接 = 资源管理器占用」这个 tooltip 也成了假话。
        sb.Append(n.Alloc).Append(',');
        sb.Append(n.FileCount).Append(',');
        sb.Append(n.CloudCount).Append(',');
        sb.Append(n.Denied ? 1 : 0).Append(',');
        sb.Append(n.AppId.Length > 0 && appIdx.TryGetValue(n.AppId, out var ai) ? ai : -1).Append(',');
        sb.Append(catIdx.TryGetValue(n.CategoryId, out var ci) ? ci : -1).Append(',');
        sb.Append(n.SelfAlloc).Append(',');
        sb.Append(-1).Append(',');                          // subCatIdx：子分类还没做
        sb.Append(n.Link).Append(',');
        sb.Append(n.OwnLink).Append(',');
        sb.Append(n.OwnFiles).Append(',');
        sb.Append(n.OwnCloud).Append(',');
        // [14] 形态：0 = app_cat / 1 = wide / 2 = nonapp / 3 = none。
        // 「按主体」视图靠它把没归属的目录分成 容器 / 杂项 / 未归类 三行；
        // 老面板只取到 [13]，多一项不影响。
        sb.Append(FormIdx(n.Form));
        // [15] hasKids：[16] selfDenied。**收在这里，调用点不许自己拼**（见方法注释）。
        sb.Append(',').Append(hasKids ? 1 : 0);
        sb.Append(',').Append(n.SelfDenied ? 1 : 0);
        sb.Append(']');
    }

    /// <summary>
    /// 全量目录行（<c>"dirs":[...]</c>，不带外层花括号）。**磁盘缓存与 CLI 走这个**。
    ///
    /// 目录树视图已经改成按需（<c>kids</c>），这一份留给「按主体 / 按类别」——
    /// 那两个视图要一次性按归属分组求和，没法一层层要。
    ///
    /// 行格式 17 项（15 项 + hasKids + selfDenied），与 top / kids / ownerRows 三条路径
    /// 完全一致 —— 前端 fillNode 按 <c>entry[15]</c> / <c>entry[16]</c> 读，
    /// 少一项不会报错，只会让无权限标记静默落错档（2026-11-18 踩过）。
    /// </summary>
    public static string BuildDirsJson(SnapshotView view)
    {
        var sb = new StringBuilder(1 << 24);
        AppendDirsBody(sb, view);
        return sb.ToString();
    }

    /// <summary>
    /// 整条 <c>dirs</c> 消息：<c>{"__k":"dirs","id":N,"payload":{"dirs":[...]}}</c>。
    ///
    /// 宿主直接把它交给 <c>PostWebMessageAsJson</c>，**不再做字符串拼接** ——
    /// 15 MB 的串外面再包一层就是一次 30 MB 的复制（UTF-16 字符），
    /// 实测目录树展开那一下的峰值里有三分之一花在这个复制上（2026-11-20）。
    /// 缓存按快照 id 分文件，同一条消息只服务同一个 id，所以整条存进缓存也成立。
    /// </summary>
    public static string BuildDirsMessage(SnapshotView view, long snapshotId)
    {
        var sb = new StringBuilder((1 << 24) + 64);
        sb.Append("{\"__k\":\"dirs\",\"id\":").Append(snapshotId).Append(",\"payload\":{");
        AppendDirsBody(sb, view);
        sb.Append("}}");
        return sb.ToString();
    }

    /// <summary>上面两个入口共用的行循环。**行格式只在这里定义一次。**</summary>
    private static void AppendDirsBody(StringBuilder sb, SnapshotView view)
    {
        var appIdx = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < view.Apps.Count; i++) appIdx[view.Apps[i].App] = i;
        var catIdx = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < view.Cats.Count; i++) catIdx[view.Cats[i].Cat] = i;

        sb.Append("\"dirs\":[");
        // 「按主体 / 按类别」拿这份建树，一样要 hasKids 与 selfDenied —— 行格式跟
        // top / kids / ownerRows 四条路径必须完全一致。这里以前只发 15 项，
        // 前端 fillNode 读 entry[16] 拿到 undefined，无权限标记就全落在「子目录」档
        // （2026-11-18 第 5 次踩：前面四处都补了，唯独漏了这份全量）。
        var parents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in view.Tree)
        {
            if (n.ParentPath.Length > 0)
                parents.Add(n.ParentPath);
        }

        for (var i = 0; i < view.Tree.Count; i++)
        {
            var n = view.Tree[i];
            if (i > 0) sb.Append(',');
            AppendDirRow(sb, n, appIdx, catIdx, parents.Contains(n.Path));
        }
        sb.Append(']');
    }


    /// <summary>父路径（与 Store 侧的路径口径一致：<c>C:\</c> 没有父）。</summary>
    /// <summary>
    /// 「按主体」按需展开：某个主体 / 形态桶覆盖的目录行，**只回这一组的顶层**。
    ///
    /// <paramref name="ownerKey"/> 用页面那套键：<c>a:12</c> = apps[12]，<c>f:3</c> = 形态 3 的桶。
    ///
    /// 直接过滤内存里的 <see cref="SnapshotView.Tree"/>，不查库 —— 树本来就在 part 缓存里，
    /// 8.3 万行过滤一次只要几毫秒；按 dir_attr 查要多两次 join，还得自己补「父是否同组」
    /// （那一列在库里是缺的：4.2 万个「Windows 系统组件」目录里有 2.8 万个的父没有归属行）。
    ///
    /// **只发顶层行**：页面拿这批行建森林，真正挂到行上的就是顶层那几个 —— 把整组都发过去，
    /// 「Windows 系统组件」是 4.6 万行 / 7.6 MB / 406 ms，而顶层只有一个 C:\Windows。
    /// 更深的层级页面展开时走 <c>kids</c>（按路径要），跟目录树是同一条路。
    ///
    /// 行格式与 top 一致（15 项 + hasKids），页面走同一套建树。
    /// </summary>
    public static string BuildOwnerKidsJson(SnapshotPart part, string ownerKey)
    {
        var view = part.View;
        var appIdx = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < view.Apps.Count; i++) appIdx[view.Apps[i].App] = i;
        var catIdx = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < view.Cats.Count; i++) catIdx[view.Cats[i].Cat] = i;

        var appName = string.Empty;
        var catName = string.Empty;     // 只有 p: 键要用：同名的应用可能落在别的类别里
        var form = -1;
        if (ownerKey.StartsWith("a:", StringComparison.Ordinal))
        {
            if (int.TryParse(ownerKey.AsSpan(2), out var ai) && ai >= 0 && ai < view.Apps.Count)
                appName = view.Apps[ai].App;
        }
        else if (ownerKey.StartsWith("f:", StringComparison.Ordinal))
        {
            int.TryParse(ownerKey.AsSpan(2), out form);
        }
        else if (ownerKey.StartsWith("p:", StringComparison.Ordinal))
        {
            // p:类别下标:应用下标 —— 「类别 × 应用」那一行，第三层才是目录。
            // 页面点它时走的就是这里，跟 a: / f: 同一套收敛与行格式。
            var parts = ownerKey.Split(':');
            if (parts.Length == 3 &&
                int.TryParse(parts[1], out var ci) && ci >= 0 && ci < view.Cats.Count &&
                int.TryParse(parts[2], out var pi) && pi >= 0 && pi < view.Apps.Count)
            {
                appName = view.Apps[pi].App;
                catName = view.Cats[ci].Cat;
            }
        }

        bool InGroup(DirNode n) => appName.Length > 0
            ? (string.Equals(n.AppId, appName, StringComparison.OrdinalIgnoreCase) &&
               (catName.Length == 0 || string.Equals(n.CategoryId, catName, StringComparison.Ordinal)))
            : (n.AppId.Length == 0 && FormIdx(n.Form) == form);

        // 这一组的全部路径 —— 用来判「父也在组里」，那样它就是别人的子孙，不用发
        var group = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in view.Tree)
            if (InGroup(n)) group.Add(n.Path);

        // 谁还有下一层：一次遍历建集合
        var parents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in view.Tree)
            if (n.ParentPath.Length > 0) parents.Add(n.ParentPath);

        var sb = new StringBuilder(1 << 16);
        sb.Append("{\"owner\":");
        JsonWrite.AppendQuoted(sb, ownerKey);
        sb.Append(",\"rows\":[");

        var first = true;
        foreach (var n in view.Tree)
        {
            if (!group.Contains(n.Path)) continue;
            // 父也在这一组 → 它会作为子行挂上去，不必单独发（发过去也只是被建森林收敛掉）。
            //
            // 容器是例外，必须照发：页面上容器行的占用是「自身 + 子容器」逐层累加的
            // （containerRow → nearestContainers 走的是这棵树的孩子），只发最外层那一个，
            // 嵌套在里面的子容器就不在树里了，容器行的数字会凭空变小。
            // 容器本来就没几个（实测整个 C 盘 32 个），全发不心疼。
            if (n.ParentPath.Length > 0 && group.Contains(n.ParentPath) && FormIdx(n.Form) != 1) continue;

            if (!first) sb.Append(',');
            first = false;
            AppendDirRow(sb, n, appIdx, catIdx, parents.Contains(n.Path));
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private static string ParentPathOfStore(string path)
    {
        if (path.Length <= 3) return string.Empty;
        var slash = path.LastIndexOf('\\');
        if (slash == 2) return path[..3];
        if (slash > 2) return path[..slash];
        return string.Empty;
    }

    /// <summary>
    /// 依赖基线的那一半：<c>"apps":[…],"cats":[…],"catApps":[…],"diff":{…}</c>
    /// （不带外层花括号，前导逗号也不带 —— 由拼装方决定放在哪）。
    ///
    /// 同一份快照换「对比」基线时，只有这一段会变。宿主因此可以只把这一段推给页面
    /// （<c>__dwSnapDiff</c>），省掉 0.6 MB 的重新序列化 + 重新传输 ——
    /// 实测换基线 1.3 s → 0.2 s（2026-11-09）。
    ///
    /// 返回的 <see cref="DiffPart.BaselineId"/> 是**实际用的基线 id**
    /// （页面拿它给概述文件命名，也用它判断「屏幕上这套数是跟谁比的」）。
    ///
    /// delta 一律按基线现算，**不读 dir_metrics.delta** —— 那条值只在「扫这一份的时候」
    /// 对着当时的同链上一份算过；历史快照被裁掉中间某一份之后，链就换了，
    /// 它跟现在的 fromT 落在两个不同区间上，「两者差」那张卡减的就是两个时段。
    /// 现算还有两个附带好处：默认基线和「对比」选的基线走同一段代码（同一份数据
    /// 不会因为「开没开对比」而变），并且少一次 ReadPreviousAlloc 查询。
    /// </summary>
    public static DiffPart BuildTail(Store store, SnapshotPart part, long compareId)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var view = part.View;
        var a0 = Core.Diagnostics.ErrorLog.AllocMb();

        // 显式指定时按任意更早的那份算，否则退回同链上一份（缺省行为）。
        // 基线目录行只读一次：「新增 / 已删」和 delta 的重算都要它。
        var baseline = ResolveBaseline(store, part.SnapshotId, compareId, view.Root);
        // 只要 path → alloc：算差异不需要归属、文件数、云占位这些（见 ReadSnapshotAllocMap 的注释）
        var baseMap = baseline is null ? null : store.ReadSnapshotAllocMap(baseline.Value.Id);
        var tBase = sw.ElapsedMilliseconds;
        var aBase = Core.Diagnostics.ErrorLog.AllocMb();

        var deltas = baseMap is null ? null : DeltaMaps.Build(view.Tree, baseMap);
        var aDelta = Core.Diagnostics.ErrorLog.AllocMb();

        // 已删目录：收一次（含基线归属），三个用途共用 —— diff.gone 的行、apps 的 d、
        // 以及「只在基线里出现的主体」补行。
        var (gone, appsOut) = CollectGone(store, view, baseline, baseMap);
        ApplyGoneOwn(deltas, gone);
        var tDelta = sw.ElapsedMilliseconds;

        // apps / cats 的 "d"（自身变化之和）是拿基线算的，所以跟 diff 一起重建 ——
        // 只有一百来行，重建成本可以忽略。真正省掉的是整棵树的重新构建（0.55–0.7 s）；
        // dirs（15 MB）走单独通道，本来就不在这条路上。
        var sb = new StringBuilder(1 << 15);
        AppendAppsCats(sb, view, appsOut, deltas, part.TopCounts);
        var tApps = sw.ElapsedMilliseconds;

        var diff = BuildDiff(store, view, appsOut, gone, part.SnapshotId, part.Totals, part.Used,
            baseline, baseMap, deltas);
        sb.Append(",\"diff\":").Append(diff);
        Core.Diagnostics.ErrorLog.Note("snap-build",
            $"#{part.SnapshotId}/{compareId} base={tBase} delta={tDelta - tBase} apps={tApps - tDelta} "
            + $"diff={sw.ElapsedMilliseconds - tApps} ms chars={diff.Length} "
            + $"alloc={a0}→{aBase}→{aDelta}→{Core.Diagnostics.ErrorLog.AllocMb()} MB");

        return new DiffPart(sb.ToString(), baseline?.Id ?? 0);
    }

    /// <summary>已删目录（父仍在树里）+ 它在**基线**那份的归属。</summary>
    private sealed record GoneEntry(string Path, long Alloc, string App, string Cat, string Form);

    /// <summary>
    /// 收「基线有、这一份没有」的**顶层**目录，并补出「扩展后的 apps 列表」。
    ///
    /// 三件事共用这一份结果（以前各算一遍，口径容易分叉）：
    ///   · <c>diff.gone</c> 的行（带基线归属，页面按它挂回上次的主体）；
    ///   · apps 的 <c>d</c>（把 −alloc 补进对应主体，见 <see cref="ApplyGoneOwn"/>）；
    ///   · apps 列表本身 —— 只在基线里出现、这一份已经一个目录都不剩的主体，也要补一行
    ///     （alloc=0），否则它的已删目录挂不上去，会掉进「无主」
    ///     （2026-11-11 用户：Cat 那类只在基线里有的主体，在主体视图里找不到）。
    ///
    /// 只收「父还在当前树」的：父也删了的话整块由更上层那条代表，子孙的 alloc 已含在它里面。
    /// </summary>
    private static (List<GoneEntry> Gone, List<AppView> Apps) CollectGone(
        Store store, SnapshotView view, Baseline? baseline, IReadOnlyDictionary<string, long>? baseMap)
    {
        var gone = new List<GoneEntry>();
        var apps = new List<AppView>(view.Apps);
        if (baseline is null || baseMap is null)
            return (gone, apps);

        var curPaths = new HashSet<string>(view.Tree.Count, StringComparer.Ordinal);
        foreach (var n in view.Tree)
            curPaths.Add(n.Path);

        var found = new List<(string Path, long Alloc)>();
        foreach (var kv in baseMap)
        {
            if (curPaths.Contains(kv.Key)) continue;

            var parent = ParentPathOfStore(kv.Key);
            if (parent.Length == 0 || !curPaths.Contains(parent)) continue;

            found.Add((kv.Key, kv.Value));
        }
        if (found.Count == 0)
            return (gone, apps);

        found.Sort(static (a, b) =>
        {
            var bySize = b.Alloc.CompareTo(a.Alloc);
            return bySize != 0 ? bySize : string.CompareOrdinal(a.Path, b.Path);
        });

        var attr = store.ReadAttributionByPaths(baseline.Value.Id, found.Select(g => g.Path).ToList());

        var existing = new HashSet<string>(apps.Select(a => a.App), StringComparer.Ordinal);
        var lostApp = new Dictionary<string, (string Cat, long Alloc)>(StringComparer.Ordinal);

        foreach (var (path, alloc) in found)
        {
            attr.TryGetValue(path, out var pa);
            var app = pa.App ?? string.Empty;
            var cat = pa.Cat ?? string.Empty;
            gone.Add(new GoneEntry(path, alloc, app, cat, pa.Form ?? string.Empty));

            if (app.Length == 0 || existing.Contains(app)) continue;
            var prev = lostApp.TryGetValue(app, out var v) ? v : (string.Empty, 0L);
            lostApp[app] = (prev.Item1.Length > 0 ? prev.Item1 : cat, prev.Item2 - alloc);
        }

        foreach (var kv in lostApp)
        {
            apps.Add(new AppView
            {
                App = kv.Key,
                Cat = kv.Value.Cat,
                Alloc = 0,
                SelfAlloc = 0,
                OwnLink = 0,
                OwnFiles = 0,
                OwnCloud = 0,
                OwnDelta = kv.Value.Alloc,
                Roots = Array.Empty<AppRoot>(),
                DirCount = 0,
            });
        }

        return (gone, apps);
    }

    /// <summary>
    /// 把已删目录的释放量（−基线 alloc）按**基线归属**补进 AppOwn / CatOwn / FormOwn。
    ///
    /// <see cref="DeltaMaps.Build"/> 只遍历当前树的目录，已删的那些不在里面，
    /// 于是「删除」这一半永远不进聚合值：主体行显示 +10.2 MB（新增 9.1 + 子目录 1.0），
    /// 而展开后子行合计是 +1.0 MB（新增 9.1 − 删除 9.1 + 1.0）。
    ///
    /// 桶行同理：只补存留目录的话，杂项折叠显示 +25.2 MB、展开却是 −2.19 GB。
    /// </summary>
    private static void ApplyGoneOwn(DeltaMaps? deltas, List<GoneEntry> gone)
    {
        if (deltas is null) return;

        foreach (var g in gone)
        {
            if (g.App.Length > 0)
                deltas.AppOwn[g.App] = deltas.AppOwn.GetValueOrDefault(g.App) - g.Alloc;
            if (g.Cat.Length > 0)
                deltas.CatOwn[g.Cat] = deltas.CatOwn.GetValueOrDefault(g.Cat) - g.Alloc;
            // 无归属的已删目录才进形态桶。有归属的那份已经算进 AppOwn，这里不重复。
            if (g.App.Length == 0 && g.Form.Length > 0)
                deltas.FormOwn[g.Form] = deltas.FormOwn.GetValueOrDefault(g.Form) - g.Alloc;
        }
    }

    /// <summary>
    /// apps / cats / catApps / buckets 四段。d（自身变化）跟 diff 一样依赖基线所以要重算，
    /// 其余列原样搬自 <see cref="SnapshotPart"/>/<see cref="SnapshotView"/>。
    /// </summary>
    private static void AppendAppsCats(
        StringBuilder sb, SnapshotView view, IReadOnlyList<AppView> apps, DeltaMaps? deltas,
        IReadOnlyDictionary<string, int> topCounts)
    {
        var catIdx = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < view.Cats.Count; i++) catIdx[view.Cats[i].Cat] = i;

        int TopCount(string key)
        {
            return topCounts.TryGetValue(key, out var v) ? v : 0;
        }

        // 这一段整体拼在 latest 后面，前导逗号由 BuildSnapshot / BuildTail 补。
        // ---- apps ----
        // d = 自身口径变化之和。指定基线时用重算的值 —— 库里的 own_delta 是拿同链上一份算的，
        // 换基线之后那份数跟当前这套 diff 不在同一个区间上。
        sb.Append("\"apps\":[");
        for (var i = 0; i < apps.Count; i++)
        {
            var a = apps[i];
            if (i > 0) sb.Append(',');
            AppendAppRow(sb, a,
                deltas is null ? null : deltas.AppOwn.GetValueOrDefault(a.App),
                TopCount("a:" + i));
        }
        sb.Append(']');

        // ---- cats ----
        sb.Append(",\"cats\":[");
        for (var i = 0; i < view.Cats.Count; i++)
        {
            var c = view.Cats[i];
            if (i > 0) sb.Append(',');
            AppendCatRow(sb, c,
                deltas is null ? null : deltas.CatOwn.GetValueOrDefault(c.Cat));
        }
        sb.Append(']');

        // ---- catApps：[catIdx, appIdx, bytes] ----
        sb.Append(",\"catApps\":[");
        {
            var seen = new HashSet<(int Cat, int App)>();
            var rows = new List<(int Cat, int App, long Bytes, bool Denied)>();
            for (var i = 0; i < view.Apps.Count; i++)
            {
                var a = view.Apps[i];
                if (!catIdx.TryGetValue(a.Cat, out var ci)) continue;
                if (!seen.Add((ci, i))) continue;
                // 第 4 项：这一格子有没有读不到的目录。类别视图第二层是「类别 × 应用」，
                // 不带这个的话，父级（类别行）标了、子级（这一层）不标 —— 颜色断档
                // （2026-11-18 用户报的）。app 只属于一个类别，所以直接沿用它的标记。
                rows.Add((ci, i, a.Alloc, a.HasDenied));
            }
            rows.Sort(static (x, y) => y.Bytes.CompareTo(x.Bytes));
            for (var i = 0; i < rows.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('[').Append(rows[i].Cat).Append(',').Append(rows[i].App)
                  .Append(',').Append(rows[i].Bytes)
                  .Append(',').Append(rows[i].Denied ? 1 : 0).Append(']');
            }
        }
        sb.Append(']');

        // ---- buckets：四个形态桶（未归类 / 容器 / 杂项 / 零散目录）----
        // 和 apps 同理：这几行也要在「没有 dirs」时就能画出来。f 是**页面那套**形态下标
        // （0 主体 / 1 容器 / 2 杂项 / 3 未归类 / 4 零散），不是库里 form_ref 的值 ——
        // 库里是 1 app_cat / 2 none / 3 wide / 4 nonapp / 5 scatter，两套别混。
        sb.Append(",\"buckets\":[");
        // formKey 是库里那套形态字符串（none / wide / nonapp / scatter），Form 是页面下标。
        // 两套编号别混：库里 1 app_cat / 2 none / 3 wide / 4 nonapp / 5 scatter，
        // 页面是 0 主体 / 1 容器 / 2 杂项 / 3 未归类 / 4 零散。
        var bucketRows = new (int Form, string FormKey, AppView View)[]
        {
            (3, "none", view.Unclassified), (1, "wide", view.Containers),
            (2, "nonapp", view.Misc), (4, "scatter", view.Scatter),
        };
        for (var i = 0; i < bucketRows.Length; i++)
        {
            if (i > 0) sb.Append(',');
            var (form, formKey, bv) = bucketRows[i];
            AppendBucketRow(sb, form, formKey, bv, deltas, TopCount("f:" + form));
        }
        sb.Append(']');
    }


    /// <summary>同上，但行来自 <see cref="SnapshotDirRow"/>（查库那条路）。</summary>
    /// <summary>同 <see cref="AppendDirRow"/>，行来自查库。行格式只在这两个方法里定义。</summary>
    private static void AppendDirRowFromRow(StringBuilder sb, SnapshotDirRow row, bool hasKids)
    {
        sb.Append('[');
        JsonWrite.AppendQuoted(sb, row.Path);
        sb.Append(',').Append(row.Size);
        sb.Append(',').Append(row.Alloc);
        sb.Append(',').Append(row.FileCount);
        sb.Append(',').Append(row.CloudCount);
        sb.Append(',').Append(row.Denied ? 1 : 0);
        // 归属下标位先占 -1：页面会用 rowApps / rowCats 里的名字覆盖这两格
        sb.Append(',').Append(-1);
        sb.Append(',').Append(-1);
        sb.Append(',').Append(row.SelfAlloc);
        sb.Append(',').Append(-1);          // subCatIdx
        sb.Append(',').Append(row.Link);
        sb.Append(',').Append(row.OwnLink);
        sb.Append(',').Append(row.OwnFiles);
        sb.Append(',').Append(row.OwnCloud);
        sb.Append(',').Append(FormIdx(row.Form));
        sb.Append(',').Append(hasKids ? 1 : 0);
        sb.Append(',').Append(row.SelfDenied ? 1 : 0);
        sb.Append(']');
    }

    /// <summary>差异段：JSON 正文，以及它实际用的基线 id（0 = 没有基线）。</summary>
    public readonly record struct DiffPart(string Json, long BaselineId);

    /// <summary>对比基线的一份：只要 id / 开始时间 / 卷级 totals，diff 全用它。</summary>
    private readonly record struct Baseline(long Id, string StartedAt, string? Totals);

    /// <summary>
    /// 定基线。<paramref name="compareId"/> 为 0 时退回同链上一份（不变量 6）；
    /// 显式指定时只认「同一卷 + 更早 + done」—— id 自增，id 小就是时间早。
    /// 认不出来的返回 null（页面显示「需要两次全量快照」，不拿别的东西顶替）。
    /// </summary>
    /// <summary>
    /// 这份快照在给定「对比」下**实际会用**的基线 id（0 = 没有基线）。
    ///
    /// 磁盘缓存的键要它：<paramref name="compareId"/> = 0 时基线是「同链上一份」，
    /// 而剪掉旧快照之后那个 id 会换人 —— diff 跟着变，只按 (id, 0) 缓存就会把旧基线算出来的数顶上来。
    /// 跟 <see cref="BuildTail"/> 走同一个 <see cref="ResolveBaseline"/>，两处不许各写一份。
    /// </summary>
    public static long BaselineIdOf(Store store, long snapshotId, long compareId)
    {
        // 只要 root，别用 ListSnapshots —— 那张表带 raw_json（合计几十 MB）
        var root = store.RootOf(snapshotId);
        return root.Length == 0 ? 0 : ResolveBaseline(store, snapshotId, compareId, root)?.Id ?? 0;
    }

    private static Baseline? ResolveBaseline(Store store, long snapshotId, long compareId, string root)
    {
        if (compareId > 0 && compareId != snapshotId)
        {
            if (store.FindDoneSnapshot(compareId) is not { } b) return null;
            if (b.Id >= snapshotId) return null;
            if (!string.Equals(b.Root, root, StringComparison.OrdinalIgnoreCase)) return null;
            return new Baseline(b.Id, b.StartedAt, b.Totals);
        }

        var prev = store.PreviousInChain(snapshotId);
        return prev is null ? null : new Baseline(prev.Value.Id, prev.Value.StartedAt, prev.Value.Totals);
    }

    /// <summary>
    /// 按**任意基线**重算出来的 delta。
    ///
    /// 口径必须与 <see cref="BuildStep"/> 逐字一致，否则「换基线之后的数」和「默认基线那份数」
    /// 在同一个基线上也对不上：
    ///   · <c>Total[path]</c> = 本次 alloc − 基线 alloc（基线里没有这条 = 按 0，即「新增」）
    ///   · <c>Own[path]</c>   = Total[path] − Σ **当前存在的**直接子目录 Total
    ///
    /// 第二条**不能**写成「本次 self_alloc − 基线 self_alloc」。两者只在子目录集合完全相同时相等：
    /// 基线里有一个子目录这次被删了，它的占用就落到父目录的「自身变化」里（这是现有口径，
    /// 已删目录另有一份 gone 清单），而 self_alloc 之差把这段算进了父目录自己的文件。
    /// 实测差过 3.1 GB（WorkBuddy 目录两天里删掉的构建产物），所以只能照抄 BuildStep 的算法。
    ///
    /// 应用 / 类别只累加**自身口径**，跟 <see cref="ViewBuilder"/> 的 AddOwn 一致。
    /// </summary>
    private sealed record DeltaMaps(
        Dictionary<string, long> Own,
        Dictionary<string, long> Total,
        Dictionary<string, long> AppOwn,
        Dictionary<string, long> CatOwn,
        // 按形态（none / wide / nonapp / scatter）聚合的自身变化。**只收没有归属的目录** ——
        // 有归属的 form 恒为 app_cat，那一路走 AppOwn。四个无主桶行读的就是这一份，
        // 不用库里存的 OwnDelta（那是拿同链上一份算的，换基线之后跟展开的子行不在同一区间）。
        Dictionary<string, long> FormOwn)
    {
        public static DeltaMaps Build(IReadOnlyList<DirNode> tree, IReadOnlyDictionary<string, long> prevAlloc)
        {

            // 第一遍：每个目录的子树变化，顺手累加到父目录（父一定先于子出现在 tree 里，
            // 但累加是按父路径记字典，跟遍历先后无关）。
            var total = new Dictionary<string, long>(tree.Count, StringComparer.Ordinal);
            var childTotal = new Dictionary<string, long>(StringComparer.Ordinal);
            var curPaths = new HashSet<string>(tree.Count, StringComparer.Ordinal);
            foreach (var n in tree)
            {
                var delta = n.Alloc - prevAlloc.GetValueOrDefault(n.Path);
                total[n.Path] = delta;
                curPaths.Add(n.Path);
                if (n.ParentPath.Length > 0)
                    childTotal[n.ParentPath] = childTotal.GetValueOrDefault(n.ParentPath) + delta;
            }

            // 已删的**直接子目录**也要计入父的「子项变化之和」：它的 total = −基线 alloc（整块消失）。
            //
            // 不这么做的话，这笔释放量没有子项可挂，只能落到父的「自身变化」上 ——
            // 于是出现「自身占用 0 B、自身变化 −437.7 MB」这种读不通的行
            // （2026-11-11 用户指出：已删目录本该是树里一行灰字，父 = 现存子 + 已删子 + 自身，
            //  根本不需要「自身变化」来补齐）。
            foreach (var kv in prevAlloc)
            {
                if (curPaths.Contains(kv.Key)) continue;
                var parent = ParentPathOfStore(kv.Key);
                if (parent.Length == 0 || !curPaths.Contains(parent)) continue;
                childTotal[parent] = childTotal.GetValueOrDefault(parent) - kv.Value;
            }

            // 第二遍：自身变化 = 子树变化 − 直接子目录变化之和；顺便按应用 / 类别 / 形态聚合。
            var own = new Dictionary<string, long>(tree.Count, StringComparer.Ordinal);
            var appOwn = new Dictionary<string, long>(StringComparer.Ordinal);
            var catOwn = new Dictionary<string, long>(StringComparer.Ordinal);
            var formOwn = new Dictionary<string, long>(StringComparer.Ordinal);

            foreach (var n in tree)
            {
                var ownDelta = total[n.Path] - childTotal.GetValueOrDefault(n.Path);
                own[n.Path] = ownDelta;

                if (n.AppId.Length > 0)
                    appOwn[n.AppId] = appOwn.GetValueOrDefault(n.AppId) + ownDelta;
                else if (n.Form.Length > 0)
                    formOwn[n.Form] = formOwn.GetValueOrDefault(n.Form) + ownDelta;
                if (n.CategoryId.Length > 0)
                    catOwn[n.CategoryId] = catOwn.GetValueOrDefault(n.CategoryId) + ownDelta;
            }

            return new DeltaMaps(own, total, appOwn, catOwn, formOwn);
        }
    }

    /// <summary>
    /// 差异段。grown / shrunk 只取「自身变化」（own_delta）——
    /// 用总变化会让 C:\、C:\Windows 这类祖先刷屏，那不是「到底谁涨了」。
    ///
    /// <paramref name="baseline"/> 是**已经在 <see cref="ResolveBaseline"/> 里定好**的那一份：
    /// 缺省时是同链上一份（root + mode 相同；engine 不参与），面板上选了「对比」时是任意一份更早的快照。
    /// 跨口径的基线不在这里挡 —— 挡在 UI 上（页面上写明「跨权限口径，数字不可直接相减」），
    /// 因为「我就想看 3 天前普通扫描那份」是个合法请求，替用户拒绝比给个警告更烦。
    /// </summary>
    private static string BuildDiff(Store store, SnapshotView view,
        IReadOnlyList<AppView> apps, List<GoneEntry> gone, long snapshotId, string totals,
        long curUsed, Baseline? baseline, IReadOnlyDictionary<string, long>? baseMap, DeltaMaps? deltas)
    {
        var hasPrev = baseline is not null;
        var prevTotals = baseline?.Totals;
        var prevUsed = prevTotals is null ? 0 : Num(prevTotals, "used");
        // 单列查一次就够 —— 别用 ListSnapshots().FirstOrDefault()（那张表连 raw_json 一起读，几十 MB）。
        var curStartedAt = store.StartedAtOf(snapshotId) ?? string.Empty;

        // 路径集合用 Ordinal：两边的 path 都出自 dirs 表的同一批行（同一个路径只有一行），
        // 不存在「只差大小写」的配对，OrdinalIgnoreCase 只是白花钱（大小写不敏感哈希要逐字符折大小写）。
        var curPaths = new HashSet<string>(view.Tree.Count, StringComparer.Ordinal);
        foreach (var n in view.Tree) curPaths.Add(n.Path);

        // 基线的路径 → 去重占用。只建一次 —— 放进循环里就是每目录一条 SQL，九千多条会卡到没反应。
        var prevMap = baseMap ?? new Dictionary<string, long>(0, StringComparer.Ordinal);

        // 指定基线时用重算过的 delta，缺省时用库里存的那份（就是同链上一份算出来的）。
        long OwnOf(DirNode n) => deltas is null ? n.OwnDelta : deltas.Own.GetValueOrDefault(n.Path);
        long TotalOf(DirNode n) => deltas is null ? n.Delta : deltas.Total.GetValueOrDefault(n.Path);

        // 只有「有基线」才有意义；否则空列表，页面显示「无数据」
        //
        // 这里只产一份 `touched`（最上层新增目录 + 非新增但有变化的目录），不再另出 grown / shrunk 两个前 N 列表：
        // 页面「变化 Top」已改成按主体，只剩 AI 概述要目录级前 15，那点量从 touched 排一下
        // 就够了（见 SummaryDigest.AppendDirs）。两个截断列表纯属重复载荷（2026-11-13）。
        var touched = new List<(string Path, long Own, long Total, int Child, bool IsNew)>();

        if (hasPrev)
        {
            foreach (var n in view.Tree)
            {
                var own = OwnOf(n);
                var total = TotalOf(n);
                // 新增目录：基线那份的路径集里没有它
                var isNew = prevMap.Count > 0 && !prevMap.ContainsKey(n.Path);
                if (isNew)
                {
                    // 只发**最上层**新增目录：父路径已在基线里（或自己就是卷根）才算。
                    // 祖先已是新增的子孙一律不进 nodes —— 它们整棵子树都是这次才出现的，
                    // 页面按「最近的 flags===1 祖先」继承（徽章 + 变化量按当前占用推算），
                    // 逐条发出去纯属重复载荷（本机 137/136：7104 条新增里 6483 条在新增祖先之下）。
                    // 父路径用 ParentPathOfStore 取、整串比 prevMap，不拿字符串前缀判父子
                    // （C:\X 与 C:\Xtra 前缀相同，并不是父子）。
                    var parent = ParentPathOfStore(n.Path);
                    if (parent.Length > 0 && !prevMap.ContainsKey(parent)) continue;
                    // 最上层新增即使 own/total 都是 0 也保留：只含常驻 MFT 的小文件（LevelDB 的
                    // LOCK / MANIFEST 之类）分配就是 0 B，但页面「新增」徽章只认 nodes 里
                    // 第 4 位为 1 的记录（deltaMap[path].flags === 1），跳过就永远看不到这个标签。
                }
                else if (own == 0 && total == 0)
                {
                    continue;   // 非新增、自身与子树都没变 → 没有「变化」可讲
                }

                touched.Add((n.Path, own, total, n.ChildDirs, isNew));
            }
        }

        var sb = new StringBuilder(1 << 18);
        sb.Append('{');
        sb.Append("\"fromT\":").Append(J(hasPrev ? IsoOf(baseline!.Value.StartedAt) : string.Empty));
        sb.Append(",\"toT\":").Append(J(IsoOf(curStartedAt)));
        // 没有上一份（链头 / 第一份快照）时必须是 **null**，不能写 0。
        // 0 的语义是「跟上一份一样，没变化」，链头压根没有上一份 —— 页面拿到 0 会渲染成
        // 「卷级变化 0 B / 目录树变化 0 B / 两者差 0 B」，看着像对过账，其实什么都没比。
        // 页面侧 `hasDelta = !!diff && usedDelta !== null` 就是按 null 判的，占位卡写着
        // 「第一份快照没有对比基线」。
        if (hasPrev && prevUsed > 0)
            sb.Append(",\"usedDelta\":").Append(curUsed - prevUsed);
        else
            sb.Append(",\"usedDelta\":null");
        // 同理：没有上一份时这两个「prev」也必须是 null。写 0 会被下游当成「上一份是 0」——
        // 概述里就出现了「hidden 从 0 变成 1.81 GB，但 prev 这一侧本来就是 0」这种自相矛盾的句子，
        // 因为模型看到的确实是 0 → 1.81 GB。前端 `typeof x === 'number'` 的判断也跟着失效。
        if (hasPrev && prevTotals is not null)
            sb.Append(",\"hiddenPrev\":").Append(Hidden(prevTotals, prevUsed, store.RootDirAlloc(baseline!.Value.Id)));
        else
            sb.Append(",\"hiddenPrev\":null");
        sb.Append(",\"hiddenCur\":").Append(Hidden(totals, curUsed, store.RootDirAlloc(snapshotId)));
        // 预留存储的上一份：卡片上要显示它的变化（跟目录树合计同一套写法）。
        // 任一份没采到（-1）就给 null —— 拿 -1 做减法会得出一个离谱的数。
        var reservedPrev = (hasPrev && prevTotals is not null) ? Num(prevTotals, "reserved", -1) : -1;
        if (reservedPrev >= 0)
            sb.Append(",\"reservedPrev\":").Append(reservedPrev);
        else
            sb.Append(",\"reservedPrev\":null");
        if (hasPrev && prevTotals is not null)
            sb.Append(",\"deniedPrev\":").Append(Num(prevTotals, "deniedCount"));
        else
            sb.Append(",\"deniedPrev\":null");
        // NTFS 元数据的上一份：卡片上要显示它的变化（跟预留存储同一套写法）。
        // 只在一侧 > 0 时才发 —— 0 在这里有两种含义：「这份没量到」（MFT 之前的快照写的就是 0）
        // 和「量出来是 0」。把前者当 0 相减，会得到一个正好等于当前值的假增长
        // （普通权限首次量到 1.11 GB 就变成「+1.11 GB」），那比不显示更糟。
        // -1 同理：拿它做减法会得到离谱的负数。
        var metaPrev = (hasPrev && prevTotals is not null) ? Num(prevTotals, "metaBytes", -1) : -1;
        if (metaPrev > 0)
            sb.Append(",\"metaPrev\":").Append(metaPrev);
        else
            sb.Append(",\"metaPrev\":null");
        sb.Append(",\"deniedCur\":").Append(Num(totals, "deniedCount"));
        // 卷影副本变化：两边都采到才谈「变化」。任一边是 -1（那次非提权）就原样带出去，
        // 让前端自己措辞 —— 拿 -1 做减法会得到一个离谱的负数。
        var vssPrev = hasPrev ? Num(prevTotals, "vssUsed", -1) : -1;
        var vssCur = Num(totals, "vssUsed", -1);
        sb.Append(",\"vssPrev\":").Append(vssPrev);
        sb.Append(",\"vssCur\":").Append(vssCur);
        sb.Append(",\"vssMax\":").Append(Num(totals, "vssMax", -1));
        sb.Append(",\"vssCount\":").Append(Num(totals, "vssCount", -1));
        // 采集门槛跟着快照存（BuildStep 从设置取），这里只负责搬出来。
        // **没有就不发**：老快照 / 脚本导入的 totals 里没这个字段，页面会自动退成「阈值」，
        // 比编一个值强。以前这里写死 1，用户把门槛调到 1 MB 时脚注还写着「过滤 1 KB 以下」。
        var minKB = Num(totals, "minKB");
        if (minKB > 0)
            sb.Append(",\"minKB\":").Append(minKB);

        /* 目录树合计的变化 = Σ 所有目录的「自身变化」= 根目录 alloc 之差。
           必须由后端给：页面原来拿 diff.all 求和，而 all 只留了 |变化| 最大的 250 条 ——
           剩下八万多条小变化（多数是负的）全被丢掉，加起来能差一倍以上
           （实测 4 vs 1：真值 5.76 GB，截断求和 10.42 GB）。没有基线时给 null。 */
        if (deltas is not null)
            sb.Append(",\"treeDelta\":").Append(deltas.Total.GetValueOrDefault(view.Root));
        else
            sb.Append(",\"treeDelta\":null");

        // nodes：**最上层**有变化的目录：[path, 自身变化, 含子树, 是否新增]。
        //   · 非新增且有变化（own != 0 || total != 0）的目录照旧全发；
        //   · 新增目录只发最上层那一个（第 4 位 1，含 0 占用的；其子孙被裁掉，页面按最近的新增祖先继承）。
        //
        // 以前还另发一个 `all`（按 |own| 排序后的前 250 条）给「变化明细」列表用，
        // 结果被反复拿去做聚合 —— 截断求和少一半、明细的 C://// 行跟概览对不上。
        // 列表改按主体之后 all 彻底没人用了（摘要的 topNew 也改读 nodes），一并删掉：
        // 只留这一份完整列表，谁要前 N 谁自己排（2026-11-13）。
        // 体量：本机快照 137/136 裁掉新增子树内部的子孙后 1991 条（裁剪前 8474 条）、diff 约 33 万字符
        // （裁剪前 132 万）—— 这份数据本来就随快照走，不算新增成本。
        sb.Append(",\"nodes\":[");
        for (var i = 0; i < touched.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var t = touched[i];
            sb.Append('[').Append(J(t.Path)).Append(',').Append(t.Own).Append(',').Append(t.Total)
              .Append(',').Append(t.IsNew ? 1 : 0).Append(']');
        }
        sb.Append(']');

        // gone：基线那份有、这一次没有 —— 只含「父还在当前树」的顶层目录，
        // 归属取基线那份（见 CollectGone）。这里不再自己扫一遍 baseMap：
        // 三处各算一遍正是「页面有行、聚合没算」的来源。
        sb.Append(",\"gone\":[");
        {
            var appIdx = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < apps.Count; i++) appIdx[apps[i].App] = i;
            var catIdx = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < view.Cats.Count; i++) catIdx[view.Cats[i].Cat] = i;

            // 格式：[path, alloc, size, files, gone?, new?, subCatIdx, appIdx, catIdx, formIdx]
            for (var i = 0; i < gone.Count; i++)
            {
                var g = gone[i];
                if (i > 0) sb.Append(',');
                sb.Append('[').Append(J(g.Path)).Append(',').Append(g.Alloc).Append(',').Append(g.Alloc)
                  .Append(",0,1,0,-1,")
                  .Append(g.App.Length > 0 && appIdx.TryGetValue(g.App, out var x) ? x : -1).Append(',')
                  .Append(g.Cat.Length > 0 && catIdx.TryGetValue(g.Cat, out var y) ? y : -1).Append(',')
                  .Append(FormIdx(g.Form)).Append(']');
            }
        }
        sb.Append(']');

        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>
    /// hidden = 卷已用 − 目录树去重合计 − 预留存储（Windows 的 Reserved Storage /
    /// NTFS 卷保留簇）− NTFS 元数据。四块加起来正好等于卷已用：
    /// <c>used = 目录树 + NTFS 元数据 + 预留存储 + hidden</c>。
    ///
    /// <para>
    /// 预留和元数据各自单独做成一张卡摆在旁边（「预留存储」「NTFS 元数据」），
    /// 所以从这里减掉不会让账对不上；**不减的话同一块空间会被两张卡各说一遍**
    /// （2026-12-07：「元数据 2.13 GB / 隐藏 2.18 GB」那次）。
    /// <b>但只有真读到数字时才减</b> —— 没采到的时候 <c>reserved</c> / <c>metaBytes</c>
    /// 是 -1（不知道），拿 -1 或 0 去减会把「不知道」当成「没有」，账反而歪。
    /// 老快照也没有这两个字段。
    /// </para>
    ///
    /// <para>
    /// 两条引擎填的 <c>metaBytes</c> 范围不同（MFT 是全集，普通权限只量到约 85%），
    /// 所以同一个卷换个权限扫，这一格和「NTFS 元数据」卡都会变 ——
    /// 那不是「隐藏的东西变多了」，是量到的范围变宽了。
    /// </para>
    ///
    /// 优先读 totals 里的 dirAlloc（扫描时写进去的），**没有就用目录树卷根那一行的去重占用**（<paramref name="treeAlloc"/>）。
    /// 导入的 ndjson 是脚本版格式，顶层只有 dirCount/fileCount，没有 dirAlloc ——
    /// 2026-11-09 之前这里直接当 0，于是 hidden = used，趋势图上那条线紧贴「已用」，
    /// 只有真正扫出来的那份突然掉到底，看着像数据坏了。
    ///
    /// 两个数都拿不到（没有目录树）→ 返回 <c>-1</c>，页面画成空点而不是 0：
    /// 「不知道」和「隐藏占用是 0」是两件事。
    /// </summary>
    /// <para><b>公开的原因</b>：`panzcli verify` 要用同一个出口算 E1（卷级四段闭合）。
    /// 判据在 CLI 里另写一份算式就等于把 hidden 的口径分叉第二次（分叉过一次，
    /// 元数据被算了两遍），所以这里是唯一实现，CLI 直接调。</para>
    public static long Hidden(string? totals, long used, long treeAlloc)
    {
        if (used <= 0) return -1;

        var dirAlloc = Num(totals, "dirAlloc");
        if (dirAlloc <= 0) dirAlloc = treeAlloc;
        if (dirAlloc <= 0) return -1;

        // -1 / 缺字段 = 没采到，不减
        var reserved = Num(totals, "reserved", -1);
        // NTFS 元数据同理：单独一张卡，这里减掉才不重复（2026-12-07 用户要求）。
        // 老快照没有这个字段 → -1 → 不减，hidden 仍然是原来的含义。
        var meta = Num(totals, "metaBytes", -1);

        var v = used - dirAlloc - (reserved > 0 ? reserved : 0) - (meta > 0 ? meta : 0);
        return v > 0 ? v : 0;
    }

    private static long ClusterOf(Store store, long snapshotId)
    {
        var totals = store.ReadTotalsJson(snapshotId);
        var c = totals is null ? 0 : Num(totals, "cluster");
        return c > 0 ? c : 4096;
    }

    private static string VolumeOf(string root)
    {
        // "C:\" → "C:"
        if (root.Length >= 2 && root[1] == ':') return root[..2].ToUpperInvariant();
        return root;
    }

    private static string NowIso() => Iso(DateTimeOffset.Now);

    private static string IsoOf(string startedAt)
    {
        if (DateTimeOffset.TryParse(startedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            return Iso(dto.ToLocalTime());
        return startedAt;
    }

    private static string Iso(DateTimeOffset t) =>
        t.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) +
        t.ToString("zzz", CultureInfo.InvariantCulture);

    /// <summary>快照戳 <c>yyyy-MM-dd_HHmm</c>（本地时间）—— 与老面板 <c>stampOf()</c> 同一算法。</summary>
    public static string StampOf(string startedAt)
    {
        if (DateTimeOffset.TryParse(startedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            return dto.ToLocalTime().ToString("yyyy-MM-dd_HHmm", CultureInfo.InvariantCulture);
        return startedAt;
    }

    /// <summary>从 totals_json 里抠一个整数。手写而不用 JsonNode：AOT 下少一处反射警告。</summary>
    private static long Num(string? json, string key) => Num(json, key, 0);
    /// <summary>
    /// 形态 → 面板下标。0 = app_cat / 1 = wide（容器）/ 2 = nonapp（杂项）/ 3 = none（未归类）。
    /// 认不出的值按「未归类」处理 —— 没有形态就等于还没判，比默认成杂项更接近事实。
    /// </summary>
    private static int FormIdx(string? form) => form switch
    {
        "app_cat" => 0,
        "wide" => 1,
        "nonapp" => 2,
        "scatter" => 4,
        _ => 3,
    };

    /// <summary>
    /// 取整数字段。键不存在时返回 <paramref name="missing"/> —— 卷影那三个字段要用 -1，
    /// 和 0（确实没有）区分开：老快照没有这个键，返回 0 就成了「没有卷影」，是编数据。
    /// </summary>
    private static long Num(string? json, string key, long missing)
    {
        if (string.IsNullOrEmpty(json)) return missing;
        var needle = "\"" + key + "\":";
        var i = json.IndexOf(needle, StringComparison.Ordinal);
        if (i < 0) return missing;
        i += needle.Length;
        var start = i;
        while (i < json.Length && (char.IsDigit(json[i]) || json[i] == '-' || json[i] == '.')) i++;
        if (i <= start) return missing;
        return long.TryParse(json.AsSpan(start, i - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? v : missing;
    }

    private static string J(string? s)
    {
        var sb = new StringBuilder((s?.Length ?? 0) + 8);
        sb.Append('"');
        foreach (var ch in s ?? string.Empty)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}
