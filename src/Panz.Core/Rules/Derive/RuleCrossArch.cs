namespace Panz.Core.Rules.Derive;

/// <summary>
/// 跨安装区同构层：卸载项记的安装位置在**另一个安装区**（<c>Program Files</c> ↔
/// <c>Program Files (x86)</c>），两边子目录结构一致 → 认为是同一套程序。
///
/// <code>
/// 本目录  C:\Program Files\CCBComponents
/// 卸载项  C:\Program Files (x86)\CCBComponents\Detector
/// </code>
///
/// **这是最后一层兜底，只在前面的层都判不出来时才调用。** 原因是它拿一条「某产品」的
/// 卸载项去命名整棵子树，只有在那棵子树确实就是这个产品时才成立：
///
/// <code>
/// PF\Tencent         = QQ / Weixin / QQMusic      （厂商容器）
/// PF (x86)\Tencent   = QQ / Weixin / QQMusic      （结构完全一致）
/// </code>
///
/// 这种目录两侧结构也一致，早跑就会把整个 Tencent 判成 QQ。放到最后之后，P2 已经判成
/// 容器（混装区 / 多族）的目录根本走不到这里 —— 见 <c>Deriver</c> 里 P2 之后的那个分支。
///
/// 两道门缺一不可：
///   · **必须跨区**：同一区里 InstallLocation 经常就是这一层的子目录
///     （<c>PF (x86)\Samsung</c> 的卸载项指向 <c>PF (x86)\Samsung\Samsung Magician</c>），
///     拿父目录规范化后跟本目录比，比的是自己，子目录集合恒等。
///   · **结构校验**（子目录至少 80% 对得上）：Intel 的 PF 和 PF (x86) 装的是完全不同的
///     东西（64 位 SUR / WiFi / TelemetryAgent，32 位蓝牙 / 管理引擎）。
/// </summary>
internal static class RuleCrossArch
{
    internal const int Confidence = 88;

    internal static DeriveCandidate? TryResolve(
        string path,
        long alloc,
        EvidenceIndex evidence,
        ExistingAppMatcher matcher,
        AppMap map,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? tree,
        out string blockReason)
    {
        blockReason = string.Empty;

        if (tree is null)
        {
            blockReason = "没有目录树，做不了结构校验";
            return null;
        }

        var here = InstallArea.Canon(path);
        var mine = ChildNames(path, tree);
        if (mine.Count < 2)
        {
            blockReason = "子目录不足 2 个，做不了结构校验";
            return null;
        }


        foreach (var (loc, entry) in evidence.LocList)
        {
            if (!InstallArea.Crosses(loc, path))
                continue;       // 同一个安装区，不归这条判据管

            // 两种情况：卸载点就是这一层（只是名带 (x86)），或它是这一层下面的子目录
            string peer;
            if (InstallArea.Canon(loc) == here)
                peer = loc;
            else if (InstallArea.Canon(InstallArea.Parent(loc)) == here)
                peer = InstallArea.Parent(loc);
            else
                continue;

            var theirs = ChildNames(peer, tree);
            if (theirs.Count == 0)
                continue;

            var share = 0;
            foreach (var name in mine)
                if (theirs.Contains(name))
                    share++;

            if (share * 5 < mine.Count * 4)
                continue;

            var group = evidence.LocGroup.TryGetValue(loc, out var g) ? g : null;

            var hit = entry;
            if (group is { Count: > 1 })
            {
                // 跟 <see cref="RuleUninstall"/> 的跨区精确分支同口径：只认完全相等（score 100）。
                // 挑不出来就换下一条卸载项，别拿枚举顺序的第一条凑。
                var p = EvidenceIndex.SelectEntryForDir(loc, path, group);
                if (p is not { Score: >= 100 })
                    continue;

                hit = p.Value.Entry;
            }

            return Build(path, alloc, hit, loc, matcher, map);
        }

        blockReason = "另一个安装区没有结构一致的卸载项";
        return null;
    }

    private static DeriveCandidate Build(
        string path, long alloc, UninstallEntry hit, string loc,
        ExistingAppMatcher matcher, AppMap map)
    {
        var evidenceName = hit.DisplayName;
        var match = matcher.Find(NameKey.Normalize(evidenceName));

        var appName = match.Name;
        if (appName.Length == 0)
        {
            appName = EvidenceIndex.NameNoVersion(evidenceName).Trim().TrimEnd('-', '·', ' ', ',', '，', '、');
            if (appName.Length == 0)
                appName = evidenceName.Trim();
        }

        var (category, inferred) = CategoryResolver.Resolve(
            map.Categories, evidenceName, hit.Publisher, path, map.CategoryOfApp(appName));

        var note = $"自动推导 · 卸载项：「{evidenceName}」的安装位置是 {loc}，" +
                   "与本目录只差 Program Files / Program Files (x86)，子目录结构一致。" +
                   NameProvenance.Suffix(evidenceName, appName, match);

        return new DeriveCandidate(
            Path: path,
            Pattern: string.Empty,
            Sample: string.Empty,
            Kind: "app",
            App: appName,
            Category: category,
            CatInferred: inferred,
            // 依据是「另一边那棵子树结构一致」，本目录自己并没有名字证据，过一遍人眼
            NameReview: false,
            Confidence: Confidence,
            Rule: "卸载项/跨架构同构",
            Evidence: $"{evidenceName} | Publisher={hit.Publisher} | {hit.InstallLocation} | 本目录 {path}",
            Note: note,
            Alloc: alloc);
    }

    /// <summary>某个目录的直接子目录名（小写）。树里没有这一层就返回空集。</summary>
    private static HashSet<string> ChildNames(
        string path,
        IReadOnlyDictionary<string, IReadOnlyList<string>> tree)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!tree.TryGetValue(Panz.Core.Store.Store.TreeKey(path.Replace('/', '\\')), out var kids))
            return set;

        foreach (var kid in kids)
        {
            var i = kid.LastIndexOf('\\');
            var leaf = i < 0 ? kid : kid[(i + 1)..];
            if (leaf.Length > 0)
                set.Add(leaf.ToLowerInvariant());
        }

        return set;
    }
}
