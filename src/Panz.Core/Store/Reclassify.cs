using Panz.Core.Evidence;
using Panz.Core.Rules;
using Panz.Core.Rules.Derive;
using Panz.Core.Scan;

namespace Panz.Core.Store;

/// <summary>重算归属的产出摘要。</summary>
public sealed class ReclassifyResult
{
    public required long SnapshotId { get; init; }
    public required int DirCount { get; init; }
    public required int AppCount { get; init; }
    public required int Written { get; init; }

    /// <summary>
    /// 待复核清单的变化：新增 / 移除 / 沿用旧行（含 derive 候选）。三个都为 0 表示这次没同步
    /// （不是该卷最新快照，或规则表空被守卫拦下）。
    /// </summary>
    public int PendingAdded { get; init; }
    public int PendingRemoved { get; init; }
    public int PendingKept { get; init; }

    /// <summary>这次重算之后该卷还剩多少条待复核。</summary>
    public int PendingCount { get; init; }

    /// <summary>本次推导命中的候选数（跟扫描的 <c>BuildResult.DeriveCandidates</c> 同一口径）。</summary>
    public int PendingCandidates { get; init; }

    /// <summary>没同步待复核时的原因，给日志和回执用。</summary>
    public string PendingSkipReason { get; init; } = string.Empty;
}

/// <summary>
/// 原地重算一份快照的归属：改完规则不用重新扫盘。
///
/// 为什么不重扫 —— 规则只影响「哪个目录归哪个应用」这一步（<see cref="Labeler"/>）。
/// 目录树、alloc、link、file_count 是采集结果，跟规则无关，已经在 <c>dir_metrics</c> 里躺着。
/// 重扫一遍要十几秒加一次 UAC，重算只要几百毫秒，还没有权限弹窗。
///
/// 也不新建快照：<c>dirs</c> / <c>dir_metrics</c> 一个字都不用改，只整份替换
/// <c>dir_attribution</c>。所以历史快照的时间线不会被规则调整切碎。
///
/// ⚠️ 口径：库里 <c>dir_metrics.alloc</c> 存的是**去重后**的值（写库时传的是
/// <see cref="DirRec.UniqueAlloc"/>）。复原 DirRec 时必须 <c>Alloc = alloc + link</c>，
/// 否则 UniqueAlloc 会变成 alloc − link，每个目录都凭空少一块，聚合数字全错。
/// </summary>
public static class Reclassify
{
    /// <summary>
    /// 从库里把某个快照的目录行复原成 <see cref="DirRec"/> 列表。
    ///
    /// ⚠️ 库里 <c>dir_metrics.alloc</c> 存的是**去重后**的值（写库时传的是
    /// <see cref="DirRec.UniqueAlloc"/>），所以复原时 <c>Alloc = alloc + link</c>。
    /// 直接拿 alloc 当 Alloc，UniqueAlloc 会变成 alloc − link，每个目录凭空少一块。
    /// </summary>
    public static IReadOnlyList<DirRec> LoadDirRecs(Store store, long snapshotId)
    {
        // ReadSnapshotDirs 默认 ORDER BY d.path —— 按路径字典序（父路径是子路径的前缀，必排在子之前）。
        // **不是按路径长度**；Labeler.Run 自己会按 Path.Length 稳定排序（Labeler.cs:98-103），这里不依赖这个顺序。
        var rows = store.ReadSnapshotDirs(snapshotId);
        var dirs = new List<DirRec>(rows.Count);
        foreach (var r in rows)
        {
            dirs.Add(new DirRec
            {
                Path = r.Path,
                Alloc = r.Alloc + r.Link,
                Link = r.Link,
                Size = r.Size,
                FileCount = r.FileCount,
                CloudBytes = r.CloudCount,
                Denied = r.Denied,
            });
        }

        return dirs;
    }

    /// <summary>
    /// 重算一份快照的归属 + 待复核清单。
    ///
    /// <paramref name="evidenceDir"/>：重建要跑推导，得给证据目录。
    /// <c>null</c> = 用 <see cref="EvidenceFiles.DefaultDirectory"/>（生产）；
    /// <c>""</c>（空串）= 不跑推导、只产清单（测试用，避免碰真实证据目录）。
    /// </summary>
    /// <param name="cache">
    /// 跨轮推导缓存。重建循环（推导 → 落规则 → 再重建）必须每轮传同一个实例，
    /// 否则每轮都从零扫一遍子目录。单次调用传 <c>null</c>。
    /// </param>
    public static ReclassifyResult Run(
        Store store, long snapshotId, AppMap map,
        string? evidenceDir = null, bool syncPending = true,
        DeriveCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(map);

        var header = store.SnapshotHeader(snapshotId)
            ?? throw new InvalidOperationException($"快照 {snapshotId} 不存在");

        // 精简读：只要 dir_id + DirRec，不带归属引用 —— 重建只算新归属，旧归属一个字都不看。
        // 走 ReadSnapshotDirs 会多查 84k 行的 base+overlay 引用和 8 个视图列（~280 ms，2026-11-24）。
        var rows = store.ReadSnapshotDirRecs(snapshotId);
        var dirs = new List<DirRec>(rows.Count);
        foreach (var row in rows)
            dirs.Add(row.Rec);

        // 只要路径，别走 ReadSnapshotDirs —— 那会把指标列和归属字典一起读出来（83k 行 ~480 ms）。
        // 用**原始大小写**的路径：CollectGoneApps 跟规则键做精确比较，转小写会多命中（见 Store 注释）。
        var prevId = store.FindPreviousDoneSnapshot(header.Root, snapshotId);
        IReadOnlyList<DirRec>? previous = null;
        if (prevId is not null)
        {
            var prevPaths = store.ReadSnapshotRawPaths(prevId.Value);
            var list = new List<DirRec>(prevPaths.Length);
            foreach (var p in prevPaths)
                list.Add(new DirRec { Path = p });
            previous = list;
        }

        var label = Labeler.Run(dirs, map, previous);

        var attribution = new List<(long DirId, string? App, string Category, string Form)>(rows.Count);
        foreach (var row in rows)
        {
            var path = row.Rec.Path;
            if (!label.ByPath.TryGetValue(path, out var ld))
                continue;

            var appId = label.AppLabelOf.GetValueOrDefault(path) ?? string.Empty;
            var category = label.CategoryOf.GetValueOrDefault(path) ?? string.Empty;
            // 形态必须走 Labeler 算好的四态（app_cat / wide / nonapp / none）。
            // 这里曾经自己判一遍（appId 空就 nonapp），于是重建出来的「未归类」全被写成 nonapp，
            // 面板上三桶只剩杂项一行 —— 2026-11-02 实测踩到。
            var form = appId.Length > 0 ? "app_cat" : ld.Form;

            attribution.Add((row.DirId, appId.Length > 0 ? appId : null, category, form));
        }

        var written = store.ReplaceAttribution(snapshotId, attribution);

        // ---- 待复核清单跟着规则一起重算 ----
        // pending 不是「扫描时的副产品」，它是规则的产物：PendingScan 判的就是「没有应用归属的
        // 子树，只报最上面那一层」。把 C:\Users 判成容器（wide）之后，它不再封闭、也不再有归属，
        // 于是子目录必须浮到待复核里。以前这里只换归属、不碰 pending_items，用户点完重建
        // 看到的还是空列表，只能重扫一遍才有 —— 2026-11-02 报的。
        //
        // 推导（derive）也必须跟着跑，走的是跟扫描同一个 <see cref="PendingBuilder"/>：
        // 「重建 = 扫描的归属部分」这句话要成立，pending 的下游就不能少一段。
        //
        // 两道守卫（曾经还有一道「规则表空 → 不同步」，2026-11-03 删了，理由见下）：
        //   · 历史快照 → 只有该卷最新那份说了算；--all 重算历史时旧快照的清单早就过期了
        //   · 快照 root 不是盘符路径 → 没法按卷切分，宁可不动
        //
        // 「规则表空」不是不更新的理由：删光规则后重建，PendingScan 报的是 C:\ 顶层那十几个
        // 目录（Users / Windows / Program Files…），远够不到 300 条上限，而且这正是「从头判」该有的
        // 结果。用户删掉最后一条规则、期望这条路径回到待复核，被这道守卫拦住 —— 2026-11-03 报的。
        // CLI 那边对空规则表仍有 --force 确认，手动运维的谨慎留在 CLI，不塞进 UI 的每个按钮里。
        var pendAdded = 0;
        var pendRemoved = 0;
        var pendKept = 0;
        var pendTotal = 0;
        var pendCandidates = 0;
        var pendSkip = string.Empty;

        if (!syncPending)
        {
            pendSkip = "调用方要求不同步";
        }
        else if (header.Root.Length < 2 || header.Root[1] != ':')
        {
            pendSkip = "快照 root 不是盘符路径";
        }
        else
        {
            var vol = header.Root[..1];
            var latest = store.LatestDoneSnapshotIdForVolume(vol);

            if (latest != snapshotId)
            {
                pendSkip = "只同步该卷最新一份快照";
            }
            else
            {
                var evidence = ResolveEvidence(evidenceDir);
                // 同上：树的目录集合必须跟这份快照一致，不能混进已卸载的历史行
                var tree = store.ReadDirTree(snapshotId);
                var (pendingRows, candidates) = PendingBuilder.Build(label.Pending, map, evidence, cache, tree);
                pendCandidates = candidates;

                // 重建会**整份替换**该卷的 pending。这里如果带候选的条数是 0，
                // 界面上就是「扫描时明明推出了候选，点了重建全没了」—— 2026-11-15 排查过一次。
                var withForm = 0;
                foreach (var row in pendingRows)
                    if (row.Form is { Length: > 0 })
                        withForm++;

                Panz.Core.Diagnostics.ErrorLog.Note("reclassify-pending",
                    $"vol={vol} pending {pendingRows.Count} 条，其中带候选 {withForm} 条；"
                    + $"evidence={(evidence is null ? "无" : "有")}，候选集 {candidates}");

                var r = store.ReplacePendingForVolume(vol, pendingRows);
                pendAdded = r.Added;
                pendRemoved = r.Removed;
                pendKept = r.Kept;
                pendTotal = store.CountPendingByVolume().GetValueOrDefault(vol, 0);
            }
        }

        return new ReclassifyResult
        {
            SnapshotId = snapshotId,
            DirCount = rows.Count,
            AppCount = label.AppNames.Count,
            Written = written,
            PendingAdded = pendAdded,
            PendingRemoved = pendRemoved,
            PendingKept = pendKept,
            PendingCount = pendTotal,
            PendingCandidates = pendCandidates,
            PendingSkipReason = pendSkip,
        };
    }

    /// <summary>
    /// 重建要用的证据索引：**只读，不采集**。
    ///
    /// 证据由扫描负责采（<see cref="BuildStep"/> 在 pending 非空时强制重采），重建只是消费它。
    /// 这里再采一遍没意义 —— 重建紧跟扫描，间隔是秒级；而采集要读注册表 + 枚举 AppX，
    /// 判一层重建一次就是几百毫秒的纯浪费。
    ///
    /// 目录不存在时 <see cref="EvidenceIndex.Load"/> 返回空索引，推导只跑不依赖磁盘的那几层，
    /// 跟「没有证据索引」的语义一致。
    ///
    /// <paramref name="dir"/> 空串 = 完全跳过推导（测试用，避免碰真实证据目录）。
    /// </summary>
    private static EvidenceIndex? ResolveEvidence(string? dir)
    {
        if (dir is { Length: 0 })
            return null;

        try
        {
            var target = string.IsNullOrWhiteSpace(dir) ? EvidenceFiles.DefaultDirectory : dir;
            return EvidenceIndex.Load(target);
        }
        catch
        {
            // 证据文件损坏就让候选空转 —— 清单照常更新
            return null;
        }
    }
}
