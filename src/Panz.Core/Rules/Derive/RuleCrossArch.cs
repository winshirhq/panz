namespace Panz.Core.Rules.Derive;

/// <summary>
/// 跨安装区同构层：本目录在**另一个安装区**（<c>Program Files</c> ↔
/// <c>Program Files (x86)</c>）里有一个子目录结构一致的目录。本层什么都判不出来时，
/// **直接取那个目录的推导结论** —— 种类、名字、类别、分数全部照抄。
///
/// <code>
/// 本目录  C:\Program Files\CCBComponents
/// 对侧    C:\Program Files (x86)\CCBComponents      ← 拿它完整跑一遍前置层
/// 线索    卸载项登记在 ..\CCBComponents\Detector     ← 只用来定位对侧目录
/// </code>
///
/// **这是最后一层兜底**，只在 P1 / 卸载项 / AppX / P2 全都判不出来时调用。
///
/// 为什么不是「拿那条卸载项命名整棵子树」（2026-11-26 改）：一条**子集**卸载项命名
/// 一整棵树，只在树确实就是那个产品时才成立。`PF\Tencent` 与 `PF (x86)\Tencent` 结构
/// 完全一致，那种写法会把整个 Tencent 判成 QQ。改成取对侧结论之后，对侧判成容器这边
/// 也判成容器，不会再出现「整棵封给一个子集产品」；对侧判不出来时本目录也不硬凑。
///
/// 两道门缺一不可：
///   · **必须跨区**：同一区里 InstallLocation 经常就是这一层的子目录
///     （<c>PF (x86)\Samsung</c> 的卸载项指向 <c>PF (x86)\Samsung\Samsung Magician</c>），
///     拿父目录规范化后跟本目录比，比的是自己，子目录集合恒等。
///     **跨盘也算**（<see cref="InstallArea.CanonNoVolume"/> 去掉盘符后比），
///     但两趟走：先认同盘，找不到才放开跨盘。跨盘暂不做额外收紧（2026-11-26 用户定）。
///   · **结构校验**（子目录至少 80% 对得上）：Intel 的 PF 和 PF (x86) 装的是完全不同的
///     东西（64 位 SUR / WiFi / TelemetryAgent，32 位蓝牙 / 管理引擎）。
///
/// CCB 那个例子（实测唯一命中）：PF 侧四个直系子目录（HB / Plugins / Detector /
/// WATCHDATA）在 x86 侧十个里全包含 → 4/4 过门；对侧 `PF (x86)\CCBComponents` 被
/// P2 的 ③ 判成「中国建设银行E路护航网银安全组件」（根上 <c>Uninstall.exe</c> 的
/// ProductName），本目录就取这条结论和它的分数。
/// </summary>
internal static class RuleCrossArch
{
    internal static DeriveCandidate? TryResolve(
        string path,
        long alloc,
        EvidenceIndex evidence,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? tree,
        Func<string, DeriveCandidate?> peerDerive,
        out string blockReason)
    {
        blockReason = string.Empty;

        if (tree is null)
        {
            blockReason = "没有目录树，做不了结构校验";
            return null;
        }

        var here = InstallArea.CanonNoVolume(path);

        // 卷根比出来是空串，跨盘时会和另一块盘的卷根「相等」—— 直接挡掉。
        if (here.Length == 0)
        {
            blockReason = "路径是卷根，做不了跨区比较";
            return null;
        }

        var mine = ChildNames(path, tree);
        if (mine.Count < 2)
        {
            blockReason = "子目录不足 2 个，做不了结构校验";
            return null;
        }

        // 同一个对侧目录可能挂着多条卸载项（枚举顺序不同），推一次就够。
        var tried = new HashSet<string>(StringComparer.Ordinal);

        // 两趟：先找**同盘**的镜像，找不到才放开跨盘（2026-11-26 用户定）。
        // 扩到跨盘之后，「同盘真镜像」和「另一块盘上的同名目录」可能同时满足，
        // 谁先被枚举到不该决定结论。跨盘暂不做额外收紧。
        for (var sameVolumeOnly = true; ; sameVolumeOnly = false)
        {
            foreach (var (loc, _) in evidence.LocList)
            {
                if (!InstallArea.Crosses(loc, path))
                    continue;       // 同一个安装区，不归这条判据管

                if (sameVolumeOnly && !InstallArea.SameVolume(loc, path))
                    continue;       // 第一趟只认同盘

                // 两种情况：卸载点就是这一层（只是名带 (x86)），或它是这一层下面的子目录
                string peer;
                if (InstallArea.CanonNoVolume(loc) == here)
                    peer = loc;
                else if (InstallArea.CanonNoVolume(InstallArea.Parent(loc)) == here)
                    peer = InstallArea.Parent(loc);
                else
                    continue;

                if (!tried.Add(peer))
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

                // 结论**不从这里命名**：拿对侧那棵目录完整跑一遍前置层，它判成什么就是什么。
                // 对侧判不出来（null）时不硬凑 —— 一条子集卸载项命名整棵树正是这条判据的老毛病。
                var peerHit = peerDerive(peer);
                if (peerHit is null)
                    continue;

                return Build(path, alloc, peer, peerHit);
            }

            if (!sameVolumeOnly)
                break;
        }

        blockReason = "另一个安装区没有结构一致、且能独立判出结论的目录";
        return null;
    }

    /// <summary>
    /// 把对侧的结论搬过来。**种类 / 名字 / 类别 / 分数全部照抄**，只换路径与依据：
    /// 本目录本层什么都判不出来，唯一的信息就是「另一个安装区里的同构目录是谁」。
    ///
    /// 标识统一写 <c>跨区同构/对侧结论</c>，不沿用对侧判据 —— 否则本目录会显示
    /// 「exe/直接子exe」，而它根本没有直接子 exe，排查时会被当成 bug（2026-11-25 踩过）。
    /// 对侧具体靠什么判的写进依据栏。
    /// </summary>
    private static DeriveCandidate Build(string path, long alloc, string peer, DeriveCandidate r)
    {
        var what = r.Kind switch
        {
            "app" => $"判为「{r.App}」",
            "wide" => "判为容器",
            "nonapp" => "判为非应用",
            _ => $"判为「{r.Kind}」",
        };

        return new DeriveCandidate(
            Path: path,
            Pattern: string.Empty,
            Sample: string.Empty,
            Kind: r.Kind,
            App: r.App,
            Category: r.Category,
            CatInferred: r.CatInferred,
            NameReview: r.NameReview,
            Confidence: r.Confidence,
            Rule: "跨区同构/对侧结论",
            Evidence: $"对侧目录 {peer} → {r.Rule}（{r.Confidence} 分）",
            Note: $"自动推导 · 跨安装区同构：另一个安装区里的 {peer} {what}（{r.Rule}，{r.Confidence} 分），"
                + "本目录子目录结构与之一致，取同一结论。",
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
