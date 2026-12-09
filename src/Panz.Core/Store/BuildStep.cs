using Panz.Core.Evidence;
using Panz.Core.Rules;
using Panz.Core.Rules.Derive;
using Panz.Core.Scan;

namespace Panz.Core.Store;

/// <summary>一次 build 的产出摘要。</summary>
public sealed class BuildResult
{
    public required long SnapshotId { get; init; }
    public required int DirCount { get; init; }
    public required int AppCount { get; init; }
    public required int PendingCount { get; init; }

    /// <summary>derive 产出的候选数（pending 非空且给了 evidence 时才有值）。</summary>
    public int DeriveCandidates { get; init; }

    /// <summary>
    /// 本次证据采集的来源摘要（「卸载项 220（collect）…」），没走采集则为 null。
    /// 只给日志用 —— 证据缺失不影响任何落库字段。
    /// </summary>
    public string? EvidenceNote { get; init; }
}

/// <summary>
/// build 步骤：把一次扫描结果（<see cref="DirRec"/> 列表）打标 + 派生 + 算 delta，写进存储层。
///
/// 这是「采集 → 归属 → 存储」的粘合层，串起已各自验证过的规则层（<see cref="Labeler"/>）与存储层（<see cref="Store"/>）。
/// 产出 <c>snapshots</c>（done）+ <c>dirs</c> + <c>dir_metrics</c>（含 self_alloc / child_alloc / delta）+ <c>dir_attribution</c>。
///
/// 口径（与 PS build.ps1 一致）：
///   · alloc = <see cref="DirRec.UniqueAlloc"/>（去重后占用 = Alloc − Link）
///   · self_alloc = Labeler 的 ownAlloc（子树去重占用 − 直接子目录去重占用之和）
///   · child_alloc = alloc − self_alloc（直接子目录去重占用之和）
///   · 恒等式 alloc == self_alloc + child_alloc 精确成立（不靠 clamp 兜底）
///   · delta = 本次 alloc − 上次 alloc（同路径）；<paramref name="previous"/> 为 null 时全 NULL
///
/// 不变量 6（同卷权限与 delta 可比性）落定处：<paramref name="mode"/> / <paramref name="engine"/>
/// 由调用方传入（engine 只记进快照，不参与可比性判断）。生产上调用方要先查
/// 「同 root/mode 的最近一次 done 快照」——**engine 不参与**，引擎升级不切断历史；
/// 权限口径不同就传 null（delta 全 NULL）。
/// </summary>
public static class BuildStep
{
    public static BuildResult Run(
        Store store,
        IReadOnlyList<DirRec> dirs,
        AppMap map,
        IReadOnlyList<DirRec>? previous = null,
        string mode = "elevated",
        string engine = "ntquery",
        int? concurrency = null,
        string? engineRev = null,
        EvidenceIndex? evidence = null,
        int scanSec = 0,
        string? evidenceDir = null,
        int minKB = 0,
        DateTimeOffset? startedAt = null,
        bool derive = true,
        Action<string>? onPhase = null)
    {
        // DirRec 列表（CLI 从 TSV 读）转成 path → 去重占用，交给字典重载。
        IReadOnlyDictionary<string, long>? previousAlloc = null;
        if (previous is { Count: > 0 })
        {
            var dict = new Dictionary<string, long>(previous.Count, StringComparer.Ordinal);
            foreach (var d in previous)
                dict[d.Path] = d.UniqueAlloc;
            previousAlloc = dict;
        }

        return Run(store, dirs, map, previousAlloc, mode, engine, concurrency, engineRev, evidence, scanSec,
            evidenceDir, minKB: minKB, startedAt: startedAt, derive: derive, onPhase: onPhase);
    }

    /// <summary>
    /// 核心重载。<paramref name="previousAlloc"/> 是「上一次快照 path → 去重占用」，App 从库里读
    /// （<see cref="Store.ReadPreviousAlloc"/>），CLI 从 TSV 转。为 null 时 delta 全 NULL。
    /// </summary>
    public static BuildResult Run(
        Store store,
        IReadOnlyList<DirRec> dirs,
        AppMap map,
        IReadOnlyDictionary<string, long>? previousAlloc,
        string mode = "elevated",
        string engine = "ntquery",
        int? concurrency = null,
        string? engineRev = null,
        EvidenceIndex? evidence = null,
        int scanSec = 0,
        string? evidenceDir = null,
        long vssUsed = -1,
        long vssMax = -1,
        int vssCount = -1,
        int minKB = 0,
        DateTimeOffset? startedAt = null,
        bool derive = true,
        Action<string>? onPhase = null)
    {
        ArgumentNullException.ThrowIfNull(dirs);
        ArgumentNullException.ThrowIfNull(map);

        // 分段计时：build 在 8 万目录的卷上 3 秒多，新库首次能到 30 秒 —— 用户体感是
        // 「扫完了还得等」。不分段就分不清是归属算得慢、SQLite 写得慢，还是 pending 推导在扫盘。
        var swBuild = System.Diagnostics.Stopwatch.StartNew();
        long tLabel = 0, tDirs = 0, tMetrics = 0, tAttr = 0;

        // gone（已删目录）逻辑只看 previous 的 Path 集合（SeedGone / CollectGoneApps 都只遍历 Path），
        // 从 previousAlloc 的 key 构造一份「只有 Path 的 DirRec 列表」喂给 Labeler，避免丢整块删光的应用。
        IReadOnlyList<DirRec>? previousDirs = null;
        if (previousAlloc is { Count: > 0 })
        {
            var list = new List<DirRec>(previousAlloc.Count);
            foreach (var path in previousAlloc.Keys)
                list.Add(new DirRec { Path = path });
            previousDirs = list;
        }

        var label = Labeler.Run(dirs, map, previousDirs);
        tLabel = swBuild.ElapsedMilliseconds;

        // 卷根 = 最短路径（扫描器 DFS 首个产出是卷根本身）
        var rootRec = dirs.Count == 0 ? default : dirs.OrderBy(d => d.Path.Length).First();
        var root = rootRec.Path;

        // totals：卷级摘要。total/avail/used/cluster 现在直接问 Windows 取 ——
        // 面板的趋势线、概览卡、hidden（= used − 目录树去重合计）全靠这几个数，
        // 不落库的话历史快照永远补不回来。
        var deniedCount = dirs.Count(d => d.SelfDenied);
        var (volTotal, volFree, volReserved, volStorageReserve) = VolumeInfo.GetSpace(root);
        var volUsed = volTotal > 0 ? volTotal - volFree : 0;
        var cluster = VolumeInfo.ClusterSize(root);
        var totalsJson = $"{{\"dirCount\":{dirs.Count},\"fileCount\":{rootRec.FileCount}," +
                         $"\"dirAlloc\":{rootRec.UniqueAlloc},\"cloudBytes\":{rootRec.CloudBytes},\"deniedCount\":{deniedCount}," +
                         // NTFS 元数据（$MFT / $LogFile / $Bitmap …）：逐目录枚举看不见它们
                         // （一直算在 hidden 里）。两个引擎都填，范围不同 —— MFT 是全集，
                         // NtQuery 只有目录索引块 + $MFT/$MFTMirr/$AttrDef/$UpCase（约占 85%）。
                         // 0 = 这份一点都没量到。
                         $"\"metaBytes\":{rootRec.MetaBytes}," +
                         $"\"size\":{rootRec.Size},\"total\":{volTotal},\"avail\":{volFree},\"used\":{volUsed}," +
                         $"\"cluster\":{cluster},\"scanSec\":{scanSec}," +
                         // 卷保留（NTFS 满盘保命预留 + Windows 保留存储）：不属于任何目录，
                         // 也不在 avail 里。走卷上根目录的句柄查，**普通权限也读得到**。
                         // 面板把它单独做成一张卡「预留存储」，再从 hidden 里减掉 ——
                         // 这样 used = 目录树 + 元数据 + 预留存储 + hidden 仍然闭合。
                         // 减的前提是卡上真有数字：读不到时不能当 0 减。
                         $"\"reserved\":{volReserved}," +
                         // 上面那个数里属于 Windows 保留存储（Reserved Storage）的部分。
                         // 系统盘占九成以上，数据盘是 0（只在装系统的卷启用）。
                         // -1 = 这份没拆出来（走了卷设备兜底），0 = 确实没有。
                         $"\"storageReserve\":{volStorageReserve}," +
                         // 卷影副本（VSS 差异区）：-1 = 本次没采到（非提权），0 = 确实没有。
                         // 目录树里那条 C:\System Volume Information 的占用是按这个数补的，
                         // 所以 hidden（used − 目录树合计）不会再把卷影算进去。
                         $"\"vssUsed\":{vssUsed},\"vssMax\":{vssMax},\"vssCount\":{vssCount}" +
                         // 这次采集的体积门槛（KB），界面设置 scanMinSizeKB 决定。
                         // 跟着快照存是因为它属于「这一份的口径」：概述里的「首见」、页面脚注
                         // 「过滤 X 以下」都要按当时的门槛说，事后再也查不回来。
                         // 0 / 缺字段 = 不知道（老快照、脚本导入的），别当 1 KB。
                         (minKB > 0 ? $",\"minKB\":{minKB}" : string.Empty) +
                         "}";

        // started_at = 调用方给的「扫描开始那一刻」。不传就是 UtcNow（CLI / 自测没有扫描阶段）。
        // 别改成在这里取时间：这一刻扫描早就结束了，会把 started_at 记成扫描结束时刻，
        // 而 duration_ms 量的正是它之前那段 —— 两个字段各说各的时间窗。
        var snapshotId = store.BeginSnapshot(root, mode, engine, concurrency, engineRev ?? string.Empty, totalsJson,
            startedAt);

        // delta 前置表：上一次快照 path → 去重占用
        var before = previousAlloc;

        // 按路径长度升序 = 父先于子，才能在建 dir 时拿到父 id。
        var ascending = dirs.OrderBy(d => d.Path.Length).ToArray();

        // 第一遍：算每个目录的 delta，并把直接子目录的 link/files/cloud/delta 累加到父（自身口径的前置）。
        var deltaOf = new Dictionary<string, long?>(ascending.Length, StringComparer.Ordinal);
        var childDirs = new Dictionary<string, int>(StringComparer.Ordinal);
        var childLink = new Dictionary<string, long>(StringComparer.Ordinal);
        var childFiles = new Dictionary<string, long>(StringComparer.Ordinal);
        var childCloud = new Dictionary<string, long>(StringComparer.Ordinal);
        var childDelta = new Dictionary<string, long>(StringComparer.Ordinal);

        foreach (var d in ascending)
        {
            long? delta = before is null ? null : d.UniqueAlloc - before.GetValueOrDefault(d.Path);
            deltaOf[d.Path] = delta;

            var parent = ParentPathOf(d.Path);
            if (parent.Length == 0)
                continue;

            childDirs[parent] = childDirs.GetValueOrDefault(parent) + 1;
            childLink[parent] = childLink.GetValueOrDefault(parent) + d.Link;
            childFiles[parent] = childFiles.GetValueOrDefault(parent) + d.FileCount;
            childCloud[parent] = childCloud.GetValueOrDefault(parent) + d.CloudBytes;
            if (delta is not null)
                childDelta[parent] = childDelta.GetValueOrDefault(parent) + delta.Value;
        }

        // 已删的**直接子目录**：total = −基线 alloc（整块消失），也要计入父的「子项变化之和」。
        //
        // 否则这笔释放量没有子项可挂，会落到父的「自身变化」上 —— 于是出现
        // 「自身占用 0 B、自身变化 −437.7 MB」这种读不通的行（2026-11-11 用户指出：
        // 已删目录本该是树里一行灰字，父 = 现存子 + 已删子 + 自身，不需要自身变化来补齐）。
        //
        // 口径必须与 DashboardExport.DeltaMaps.Build 逐字一致，否则「刚落库的数」和
        // 「换基线重算的数」在同一个基线上会对不上。
        if (before is not null)
        {
            var curPaths = new HashSet<string>(ascending.Length, StringComparer.Ordinal);
            foreach (var d in ascending) curPaths.Add(d.Path);

            foreach (var kv in before)
            {
                if (curPaths.Contains(kv.Key)) continue;
                var parent = ParentPathOf(kv.Key);
                if (parent.Length == 0 || !curPaths.Contains(parent)) continue;
                childDelta[parent] = childDelta.GetValueOrDefault(parent) - kv.Value;
            }
        }

        // 整批一个事务：1 KB 门槛下这里要处理 8 万个目录（dirs + attribution + metrics）。
        // 过去三条各自 autocommit，实测 dirs 表 9.3 s / attribution 3.5 s；
        // 包进一个事务并复用命令后同样数据约 1 s。异常时 Dispose 回滚，不会留半张表。
        using var batch = store.BeginBatch();

        var pathId = new Dictionary<string, long>(ascending.Length, StringComparer.Ordinal);
        // 归属先攒着，等这批目录全部落库后再统一写 —— WriteAttribution 要拿它跟 base 比差异，
        // 逐行写就只能每行都落一份（同一套规则下 96% 的行跟上一份一模一样）。
        var attrRows = new List<(long DirId, string? App, string Category, string Form)>(ascending.Length);
        var rows = new List<MetricRow>(ascending.Length);
        foreach (var d in ascending)
        {
            var path = d.Path;
            if (!label.ByPath.TryGetValue(path, out var ld))
                continue;

            var parentPath = ParentPathOf(path);
            long? parentId = parentPath.Length > 0 && pathId.TryGetValue(parentPath, out var pid) ? pid : null;
            var dirId = store.GetOrCreateDir(path, parentId, DepthOf(path));
            pathId[path] = dirId;

            var childSum = ld.UniqueAlloc - ld.OwnAlloc;
            var delta = deltaOf[path];

            // 自身口径 = 子树值 − 直接子目录之和（对齐 build.ps1:1380-1399）
            var ownLink = d.Link - childLink.GetValueOrDefault(path);
            var ownFiles = d.FileCount - (int)childFiles.GetValueOrDefault(path);
            var ownCloud = d.CloudBytes - childCloud.GetValueOrDefault(path);
            long? ownDelta = delta is null ? null : delta - childDelta.GetValueOrDefault(path);

            rows.Add(new MetricRow(
                snapshotId, dirId, ld.UniqueAlloc, d.Link, ld.OwnAlloc,
                d.FileCount, d.CloudBytes, delta,
                childDirs.GetValueOrDefault(path), childSum,
                d.Size, d.Denied ? 1 : 0,
                ownLink, ownFiles, ownCloud, ownDelta,
                // 最后一参是「自己读不到」（不传播）。Denied 在上面那位，是传播值。
                d.SelfDenied ? 1 : 0));

            // 归属：app_id = 记录用名（含「卷根散文件」），空 = 无应用
            var appId = label.AppLabelOf.GetValueOrDefault(path) ?? string.Empty;
            var category = label.CategoryOf.GetValueOrDefault(path) ?? string.Empty;
            // 形态由 Labeler 给（四态：app_cat / wide / nonapp / none），这里只补两个例外：
            // 盘符根那条「卷根散文件」有 app_id 但没有 appName，形态跟 app_id 走。
            var form = appId.Length > 0 ? "app_cat" : ld.Form;

            attrRows.Add((dirId, appId.Length > 0 ? appId : null, category, form));
        }

        tDirs = swBuild.ElapsedMilliseconds;
        store.InsertMetrics(rows);
        batch.Complete();   // 提交整批（之后的 derive 不在事务里，别把长事务拖到推导）
        tMetrics = swBuild.ElapsedMilliseconds;

        // 归属：能共享上一份的 base 就只写差异（规则没变时通常只有几百行）
        store.WriteAttribution(snapshotId, attrRows);
        tAttr = swBuild.ElapsedMilliseconds;

        // ---- derive：pending 非空且给了 evidence 时，跑一遍确定性推导，候选写回 pending 四字段 ----
        // 对齐 PS derive_rules.ps1 -ApplyPending：候选的 Kind/App/Cat/Note 写回 pending 的 Form/App/Cat/Note，
        // 供后续人工/AI 复核（确认后才 upsertRule 写 appmap）。只补候选命中的，没候选的留空。
        //
        // ⚠️ 落库不依赖 evidence。没有 evidence 时 derive 跑不了，但 pending 本身必须入账 ——
        // 否则「待复核」页永远是空的，而 summary 里那 7 条就像从没存在过。
        // PS 版同样是 build 必写 pending.json，derive 只负责补字段。
        var deriveCandidates = 0;
        string? evidenceNote = null;
        if (label.Pending.Count > 0)
        {
            // 进入推导段。只有勾了「扫描后整理归属」才会真的推导 —— 不勾时这一段只写清单，
            // 几百毫秒，没有「整理」可言，所以不报。调用方（Helper）据此写 .task.phase，
            // 页面把按钮从「保存快照…」切成「整理归属…」（2026-12-09）。
            if (derive) onPhase?.Invoke("derive");

            // derive = false：扫描弹窗里没勾「扫描后整理归属」。只写待复核清单，不推导 ——
            // 候选四列留空，之后可以走重建补（重建走同一个 PendingBuilder，会重跑推导）。
            // 证据也一并跳过：采了没有消费者，白花 200 多毫秒（大目录推导那几十秒本来就在这里省）。
            //
            // 证据采集的触发点必须在 labeling **之后** —— 只有拿到 pending 数量才知道要不要
            // 跳过 7 天缓存重采。PS 版是先落 pending.json、derive 再读它决定，同一条语义；
            // 挪到 BuildStep 之前就只能读缓存，「pending 非空就重采」等于没生效。
            if (derive && evidence is null && evidenceDir is not null)
            {
                try
                {
                    var refresh = EvidenceCollector.EnsureFresh(evidenceDir, forceRefresh: true);
                    evidence = EvidenceCollector.Load(evidenceDir);
                    evidenceNote = refresh.Describe();
                }
                catch
                {
                    // 证据采不到就让 derive 空转 —— pending 照样入账
                }
            }

            // 树只取本次快照：dirs 是只追加的字典表，已卸载目录行还在，全表 JOIN 会把
            // 它们当成现存子目录（PF (x86)\MSI 的 MSI Center 就是这么把「壳」判定挡掉的）。
            var (pendingRows, derived) = PendingBuilder.Build(
                label.Pending, map, derive ? evidence : null, dirTree: store.ReadDirTree(snapshotId));
            deriveCandidates = derived;
            store.UpsertPending(pendingRows);
        }

        var tPending = swBuild.ElapsedMilliseconds;

        // 指纹命中：对内存里这份完整目录列表算一遍，写进 fingerprint_hits 表。
        // 规则页的指纹库一栏之后直接读表（一次小查询，4 ms），不再每次读 8 万条路径现算（192 ms）。
        //
        // 放在这里而不是归因（Labeler）里顺手记：那里父目录判成主体后整棵子树就封闭、
        // 不再查指纹，深层条目会看父链有没有主体而时有时无 —— 跟「目录里有没有这个东西」
        // 不是同一个集合。重建（Reclassify）不走这一步：目录集合没变，命中也不会变。
        //
        // 失败只记日志：这张表服务的是规则页的展示，不该让整次扫描作废。
        try
        {
            var vol = root.Length >= 2 && root[1] == ':' ? root[..1].ToUpperInvariant() : "C";
            var lib = Panz.Core.Rules.Fingerprint.Fingerprints.Shared;
            var hitKeys = Panz.Core.Rules.Fingerprint.FingerprintHitScan.Scan(
                dirs.Select(static d => d.Path), vol, lib);

            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in lib.Entries) known.Add(e.Key);

            var (kept, written, pruned) =
                store.ReplaceFingerprintHits(vol, hitKeys, known, snapshotId, lib.Signature);

            Panz.Core.Diagnostics.ErrorLog.Note("fingerprint-hits",
                $"vol={vol} snap=#{snapshotId} 命中 {written} / 保留历史 {kept} / 清理孤儿 {pruned} / 库 {lib.Signature}");
        }
        catch (Exception ex)
        {
            Panz.Core.Diagnostics.ErrorLog.Report("fingerprint-hits", ex);
        }

        var tFp = swBuild.ElapsedMilliseconds;
        Panz.Core.Diagnostics.ErrorLog.Note("timing",
            $"build 总 {tFp} ms = 归属 {tLabel} + 写目录 {tDirs - tLabel} + 指标提交 {tMetrics - tDirs}"
            + $" + 归属写 {tAttr - tMetrics} + pending/derive {tPending - tAttr} + 指纹命中 {tFp - tPending}"
            + $"（{rows.Count} 行，pending {label.Pending.Count}）");

        // duration_ms 一直写死 0，和 totals 里的 scanSec 是两套口径：
        // 前者给「快照列表 / 历史」用，后者给面板与卷清单用。以前两边都没值，
        // 界面上「扫描耗时」永远 0 s。现在统一按调用方实测的扫描秒数写。
        store.FinishSnapshot(snapshotId, "done", scanSec * 1000);

        return new BuildResult
        {
            SnapshotId = snapshotId,
            DirCount = rows.Count,
            AppCount = label.AppNames.Count,
            PendingCount = label.Pending.Count,
            DeriveCandidates = deriveCandidates,
            EvidenceNote = evidenceNote,
        };
    }

    private static string ParentPathOf(string path)
    {
        if (path.Length <= 3)
            return string.Empty;

        var slash = path.LastIndexOf('\\');
        if (slash == 2)
            return path[..3];
        if (slash > 2)
            return path[..slash];
        return string.Empty;
    }

    private static int DepthOf(string path)
    {
        var depth = 0;
        for (var i = 3; i < path.Length; i++)
            if (path[i] == '\\')
                depth++;
        return depth;
    }
}
