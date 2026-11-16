using Panz.Core.Rules;
using Panz.Core.Rules.Derive;

namespace Panz.Core.Store;

/// <summary>
/// 把 <see cref="PendingScan"/> 的产出 + derive 候选，组装成 <c>pending_items</c> 的行。
///
/// **扫描（<see cref="BuildStep"/>）和重建（<see cref="Reclassify"/>）必须走这一段**。
/// 2026-11-02 之前重建压根没跑推导：同一批目录，扫描出来的待复核有候选应用/类别，
/// 重建出来的四列全空。两条链路两种结果，用户看到的就是「重建好像只做了一半」。
///
/// 推导本身是纯内存匹配（规则表 + 别名表 + 证据索引），唯一的 I/O 在证据加载和 exe 层的子目录扫描，
/// 所以重建跑它的代价跟扫描跑它一样 —— 没有理由不做。
/// </summary>
internal static class PendingBuilder
{
    /// <summary>
    /// <paramref name="evidence"/> 为 null 时只产清单、不产候选（四字段全空）——
    /// 与「没有证据索引就只能跑不依赖磁盘那几层」的语义一致，不是降级特例。
    /// </summary>
    /// <returns>待复核行 + 命中的候选数（日志/回执用）。</returns>
    /// <param name="cache">
    /// 跨轮推导缓存。首扫自动归类那种「推导 → 落规则 → 重建 → 再推导」的循环里，
    /// **必须每轮传同一个实例**，否则上一轮扫过的子目录会在这一轮重扫一遍。
    /// 单次构建（扫描 / 单次重建）传 <c>null</c> 即可。
    /// </param>
    public static (List<PendingRow> Rows, int Candidates) Build(
        IReadOnlyList<PendingItem> pending,
        AppMap map,
        EvidenceIndex? evidence,
        DeriveCache? cache = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? dirTree = null)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(map);

        Dictionary<string, DeriveCandidate>? candidateByPath = null;
        var candidates = 0;

        if (evidence is not null && pending.Count > 0)
        {
            var matcher = new ExistingAppMatcher(map.DeclaredAppNames);
            var derive = Deriver.Run(pending, map, matcher, evidence, cache: cache, dirTree: dirTree);
            candidates = derive.Candidates.Count;

            candidateByPath = new Dictionary<string, DeriveCandidate>(StringComparer.Ordinal);
            foreach (var c in derive.Candidates)
            {
                // AppX 层是 pattern 规则：Path 空、只有 Sample（样本目录），用 Sample 当匹配键（对齐 PS）
                var key = (c.Path.Length > 0 ? c.Path : c.Sample).ToLowerInvariant().TrimEnd('\\');
                if (key.Length == 0 || candidateByPath.ContainsKey(key))
                    continue;

                candidateByPath[key] = c;
            }
        }

        var rows = new List<PendingRow>(pending.Count);
        foreach (var p in pending)
        {
            DeriveCandidate? c = null;
            if (candidateByPath is not null)
            {
                var k = p.Path.ToLowerInvariant().TrimEnd('\\');
                candidateByPath.TryGetValue(k, out c);

                // 有候选却没匹配上 = 键的形状不一致（大小写 / 尾斜杠 / 正斜杠）。
                // 这种情况下一轮自动归类会「eliglble 0」，而界面上只看到候选明明推出来了。
                if (c is null && candidateByPath.Count > 0)
                    Panz.Core.Diagnostics.ErrorLog.Note("pending-nomatch",
                        $"{p.Path} 没匹配上候选（{candidateByPath.Count} 个键，前几个："
                        + $"{string.Join(" | ", candidateByPath.Keys.Take(4))}）");
            }

            rows.Add(new PendingRow(
                p.Path, p.Alloc, p.RawAlloc, p.OwnAlloc, p.Files,
                p.GuessCat, p.SubCat, p.WideParent, p.Reason,
                c?.Kind, c?.App, c?.Category,
                c is null ? null : $"{c.Note} [conf {c.Confidence} · {c.Rule}]",
                // 结构化存一份：自动归类按阈值判，不能去解析上面那行给人看的文案
                c?.Confidence ?? 0,
                c?.Pattern ?? string.Empty,
                c?.CatInferred ?? false,
                c?.NameReview ?? false));
        }

        return (rows, candidates);
    }
}
