namespace Panz.Core.Rules.Derive;

/// <summary>
/// 卸载项层：按卸载项的安装目录归属应用。**移植 <c>derive_rules.ps1:467–631</c>**。
///
/// 三条分支，置信度不同：
///   · InstallLocation 与目录**精确相等** → 96
///   · 目录在某个 InstallLocation **之下**、且名字对得上 → 88
///   · 名字对不上但目录里有开始菜单快捷方式 → 76，且**用快捷方式名**命名
///   · 记在**另一个安装区**、但折叠 (x86) 后路径完全相等 → 92（用的是精确路径，不看子树）
///
/// 另有「记在另一个安装区、但安装位置落在本目录的子目录里」的一条 —— 那条靠子树结构猜，
/// 2026-11-06 起落在 <see cref="RuleCrossArch"/>、跑到 P2 之后：早跑会把厂商容器
/// （`PF\Tencent`）整棵判成其中一个产品。
///
/// 为什么最后一条存在：`PF (x86)\Intel` 全目录只有一条卸载项「英特尔(R) 无线 Bluetooth(R)」，
/// 于是 `...\Intel\Driver and Support Assistant`（21 MB，有独立快捷方式）会被写成蓝牙。
/// </summary>
internal static class RuleUninstall
{
    internal static DeriveCandidate? TryResolve(
        string path,
        long alloc,
        EvidenceIndex evidence,
        ExistingAppMatcher matcher,
        AppMap map,
        out string blockReason)
    {
        blockReason = string.Empty;

        UninstallEntry? hitEntry = null;
        var hitConf = 0;
        var hitRule = string.Empty;
        var note = string.Empty;
        var nameOverride = string.Empty;

        // 证据基准路径：默认就是待判目录本身。**跨区命中时改成 loc**（2026-11-25）——
        // 那种情况下当前目录只是个壳或数据目录（`AppData\Local\X`、`ProgramData\X`），
        // 快捷方式和路径关键词都在卸载项记的那个真安装区里，拿当前目录去找等于白找。
        var evidencePath = path;

        if (evidence.LocExact.TryGetValue(path, out var exact))
        {
            var group = evidence.LocGroup.TryGetValue(path, out var g) ? g : null;

            if (group is null || group.Count <= 1)
            {
                hitEntry = group is { Count: 1 } ? group[0] : exact;
                hitConf = 96;
                hitRule = "卸载项/精确";
            }
            else
            {
                // path == loc，线索词只有目录名本身。这里**只认完全相等**（score 100）：
                // 目录名剥掉公司后缀后就是品牌词（「NVIDIA Corporation」→「nvidia」），
                // 而 4 条产品名全都以它开头 → 80 分的「互相包含」对每一条都成立，
                // 挑出来的永远是枚举顺序的第一条（实测把整棵 NVIDIA 判成「图形驱动程序」）。
                var pick = EvidenceIndex.SelectEntryForDir(path, path, group);
                if (pick is { Score: >= 100 } p)
                {
                    hitEntry = p.Entry;
                    hitConf = 96;
                    hitRule = "卸载项/精确";
                    note = $"该安装路径下有 {group.Count} 个产品，按目录名取了「{p.Entry.DisplayName}」。";
                }
                else
                {
                    blockReason = $"同一安装路径挂了 {group.Count} 个产品，没有一个与目录名完全相同，该目录是厂商共用根";
                }
            }
        }
        else
        {
            // 祖先命中：取最长的那个 InstallLocation
            (string Loc, UninstallEntry Entry)? best = null;
            foreach (var candidate in evidence.LocList)
            {
                if (!EvidenceIndex.IsUnder(path, candidate.Loc))
                    continue;
                if (best is null || candidate.Loc.Length > best.Value.Loc.Length)
                    best = candidate;
            }

            if (best is { } found)
            {
                var group = evidence.LocGroup.TryGetValue(found.Loc, out var g) ? g : new List<UninstallEntry>();

                if (group.Count <= 1)
                {
                    // 祖先命中 ≠ 精确命中：这条卸载项可能装在它的**兄弟**目录里，不能直接拿来命名。
                    // 所以单条也要过一遍名字校验。
                    var only = group.Count == 1 ? group[0] : found.Entry;
                    var one = EvidenceIndex.SelectEntryForDir(found.Loc, path, [only]);

                    if (one is not null)
                    {
                        hitEntry = only;
                        hitConf = Confidence.UninstallAncestor;
                        hitRule = "卸载项/祖先";
                    }
                    else
                    {
                        var candidateLnk = evidence.LnkForDir(path).Select(s => s.Name).Distinct().ToArray();
                        if (candidateLnk.Length > 0)
                        {
                            hitEntry = only;
                            hitConf = 76;
                            hitRule = "卸载项/祖先+快捷方式名";
                            nameOverride = candidateLnk[0];
                        }
                        else
                        {
                            blockReason = $"上级安装路径 {found.Loc} 只有卸载项「{only.DisplayName}」，" +
                                          "与本目录名对不上，目录内也没有快捷方式";
                        }
                    }
                }
                else
                {
                    var pick = EvidenceIndex.SelectEntryForDir(found.Loc, path, group);
                    if (pick is { } p)
                    {
                        hitEntry = p.Entry;
                        hitConf = Confidence.UninstallAncestor;
                        hitRule = "卸载项/祖先";
                        note = $"安装路径 {found.Loc} 下有 {group.Count} 个产品，按目录名取了「{p.Entry.DisplayName}」。";
                    }
                    else
                    {
                        blockReason = $"上级安装路径 {found.Loc} 挂了 {group.Count} 个产品，" +
                                      "没有一个与目录名对得上，该路径是厂商共用根";
                    }
                }
            }
        }

        // ---- 跨安装区、**精确同路径**（2026-11-26 扩到全部安装区 + 跨盘） ----
        // 注册表把安装位置记到了另一个安装区，但抹掉安装区前缀之后相对位置一模一样：
        //   本目录  C:\Program Files\Foo
        //   卸载项  C:\Program Files (x86)\Foo
        // 更常见的是数据目录：
        //   本目录  C:\Users\me\AppData\Local\Foo
        //   卸载项  D:\Program Files\Foo
        // 不做子树特征校验，放在这一层（P2 之前）。
        //
        // 判据从「Canon 相等 + 只差 (x86)」换成「AreaOf 的相对位置相等 + 不是同一位置」：
        //   · 全安装区：指纹库 traits.installAreas 那九项，AppData / ProgramData 都算
        //   · 跨盘：AreaOf 单独返回卷，但**不参与比较** —— 程序装 D 盘、AppData 在 C 盘是常态
        //   · 同卷同区同相对位置排除：那种情况 LocExact 早就命中，走不到这里
        //
        // ⚠️ RuleCrossArch **没有跟着松**，它还是只认 PF ↔ PF(x86)。两条判据的「跨区」
        // 语义从此不一致，这是有意的：那一层拿一条卸载项命名整棵子树，80% 子目录同名的
        // 约束兜不住 AppData ↔ Program Files 这种跨角色匹配。
        //
        // 这里**不判断「记的那个路径在另一个区里存不存在」**（2026-11-06 定）：
        // 加了那条会变成「一边认、一边不认」——
        //   PF\Intel        不认（因为 PF (x86)\Intel 存在）→ 判不出来
        //   PF (x86)\Intel  认（精确命中）                → 蓝牙
        // 同一个厂商根在两个安装区里得出两种答案。宁可两边错得一样，也不要一边对一边错。
        // 实测这类「精确命中但其实是厂商根」的例子：`PF (x86)\Intel` 的卸载项
        // 「英特尔(R) 无线 Bluetooth(R)」把 InstallLocation 登记成了厂商根，
        // 而那条路径下有 Bluetooth / Driver and Support Assistant / Management Engine 三个产品。
        if (hitEntry is null
            && InstallArea.AreaOf(path, map.Traits.InstallAreas) is { } here
            && here.Rel.Length > 0)
        {
            foreach (var (loc, entry) in evidence.LocList)
            {
                if (InstallArea.AreaOf(loc, map.Traits.InstallAreas) is not { } peer
                    || peer.Rel.Length == 0)
                    continue;
                if (!string.Equals(peer.Rel, here.Rel, StringComparison.Ordinal))
                    continue;
                if (InstallArea.SamePlace(here, peer))
                    continue;       // 就是本目录自己，LocExact 已经管了

                var group = evidence.LocGroup.TryGetValue(loc, out var g) ? g : null;

                // 守卫跟精确分支同口径：只认与目录名**完全相同**的那条（score 100）。
                // 80 分的「互相包含」在厂商根上恒成立（`NVIDIA Corporation` 归一化成 nvidia，
                // 每条产品名都以它开头），等于拿第一条当结论（2026-11-25 收）。
                if (group is { Count: > 1 })
                {
                    var p = EvidenceIndex.SelectEntryForDir(loc, path, group);
                    if (p is not { Score: >= 100 })
                    {
                        blockReason = $"另一个安装区 {loc} 挂了 {group.Count} 个产品，" +
                                      "没有一个与目录名完全相同，该路径是厂商共用根";
                        continue;
                    }

                    hitEntry = p.Value.Entry;
                }
                else
                {
                    hitEntry = entry;
                }

                hitConf = 92;
                hitRule = "卸载项/跨区精确";
                evidencePath = loc;
                note = $"卸载项「{entry.DisplayName}」记的安装位置是 {loc}，" +
                       "与本目录在不同安装区（含不同盘）里处于同一相对位置。";
                break;
            }
        }

        if (hitEntry is null)
            return null;

        var displayName = hitEntry.DisplayName;

        // ---- 命名优先级：快捷方式 > 卸载项 DisplayName ----
        // 用户在系统里看到的是开始菜单/任务栏那个名字，卸载项的名字经常是厂家的长串
        // （Sunshine 的 DisplayName 是「Foundation Sunshine Game Streaming Server v2026.…」，
        // 而快捷方式就叫「Sunshine」）。只换名字不换条目 —— Publisher / InstallLocation
        // 仍是那条卸载项的，用于分类。
        var shortcutName = PickShortcutName(evidence, evidencePath);
        var effectiveName = nameOverride.Length > 0 ? nameOverride
                          : shortcutName.Length > 0 ? shortcutName
                          : displayName;

        var key = NameKey.Normalize(effectiveName);
        var match = matcher.Find(key);

        // 品牌兜底只该用来合并同一产品的不同写法。卸载项层是从同路径多个产品里按目录名挑出来的，
        // 这条卸载项的名字就是权威 —— 不能再被并进同厂商的另一个应用。
        if (match.Via == "brand" && note.Length > 0)
            match = new AppMatch(string.Empty, match.Score, "none");

        var appName = match.Name;
        var nameReview = false;
        var nameIsNew = false;

        if (appName.Length == 0)
        {
            appName = EvidenceIndex.NameNoVersion(effectiveName).Trim().TrimEnd('-', '·', ' ', ',', '，', '、');
            if (appName.Length == 0)
                appName = effectiveName.Trim();

            // ⚠️ 这里只标记「新建主体」，**不设 nameReview**。
            // 两者混在一起过：新用户首扫时规则表是空的，每个候选都是新名字，
            // 于是全部 nameReview=true —— 而自动归档的 app 档要求 !NameReview，
            // 等于 app 形态一条都不会自动落盘（2026-11-04 实测 4/4 全被挡住）。
            // 卸载项的 DisplayName 本身就是权威名字来源，第一次出现不需要人确认。
            nameIsNew = true;
        }
        else if (match.Score < 0.85)
        {
            // 复用了既有应用名，但相似度只有 0.70~0.84 —— 这个才是真要人看一眼的
            nameReview = true;
        }

        // 名字交叉校验：目录里的快捷方式名与卸载项名互不包含 → 标记需复核，但不改名
        var lnkNames = evidence.LnkForDir(evidencePath).Select(s => s.Name).Distinct().ToArray();
        var lnkFirst = lnkNames.Length > 0 ? lnkNames[0] : string.Empty;
        if (lnkFirst.Length > 0)
        {
            var lnkKey = NameKey.Normalize(lnkFirst);
            var appKey = NameKey.Normalize(appName);
            if (lnkKey.Length > 0 && appKey.Length > 0
                && !lnkKey.Contains(appKey, StringComparison.Ordinal)
                && !appKey.Contains(lnkKey, StringComparison.Ordinal))
                nameReview = true;
        }

        var (category, inferred) = CategoryResolver.Resolve(
            map.Categories, effectiveName, hitEntry.Publisher, evidencePath, map.CategoryOfApp(appName));

        // 文案会被报告和面板直接显示。2026-11-04 起不再要求与 PS 版逐字一致 ——
        // 分层标识已从 R1 改成「卸载项/精确」，PS 版停在旧口径不再演进。
        // 对齐要求从「逐字」降为「信息等价」：判据、产品名、安装路径、复核提示都必须还在。
        var noteText = nameOverride.Length > 0
            ? $"自动推导 · 卸载项：按本目录快捷方式「{nameOverride}」命名 —— 上级安装路径 " +
              $"{hitEntry.InstallLocation} 的卸载项「{displayName}」与本目录名对不上。"
            : shortcutName.Length > 0
            ? $"自动推导 · 卸载项：「{displayName}」的安装目录，名字取自开始菜单快捷方式「{shortcutName}」。"
            : "自动推导 · 卸载项：「" + displayName + "」的安装目录" +
              (hitRule.Contains("祖先", StringComparison.Ordinal) ? "的祖先" : string.Empty) + "。" +
              (lnkFirst.Length > 0 && nameReview
                  ? $"（快捷方式名为「{lnkFirst}」，与卸载项名不一致，需复核）"
                  : nameIsNew ? "（新建主体，名字取自卸载项）" : string.Empty) +
              note;

        // 上面引的是证据上的名字，最终 App 可能已被别名表改写 —— 不一致时补一句
        noteText += NameProvenance.Suffix(effectiveName, appName, match);

        var evidenceText = $"{displayName} | Publisher={hitEntry.Publisher} | {hitEntry.InstallLocation}" +
                           (lnkFirst.Length > 0 ? " | 快捷方式=" + string.Join('/', lnkNames) : string.Empty);

        return new DeriveCandidate(
            Path: path,
            Pattern: string.Empty,
            Sample: string.Empty,
            Kind: "app",
            App: appName,
            Category: category,
            CatInferred: inferred,
            NameReview: nameReview,
            Confidence: hitConf,
            Rule: hitRule,
            Evidence: evidenceText,
            Note: noteText,
            Alloc: alloc);
    }

    /// <summary>
    /// 取这个目录对应的快捷方式名（开始菜单 / 任务栏）。取不到返回空串。
    ///
    /// **只认与目录名对得上的那条**，不做「取最短」之类的兜底：
    /// <c>Program Files\Git</c> 下有「Git Bash」/「Git CMD」/「Git GUI」三条，名字都对不上目录，
    /// 按「最短」会挑出「Git CMD」—— 应用名就变成 Git CMD 了（2026-11-04 实测踩到）。
    /// 对不上就退回卸载项的 DisplayName，那至少是厂家自己的产品名。
    ///
    /// 一个应用目录里可能有多条快捷方式（<c>Sunshine</c> 下有「Sunshine」和「Sunshine GUI」），
    /// 名字与目录相同的那个才是主入口。
    /// </summary>
    private static string PickShortcutName(EvidenceIndex evidence, string path)
    {
        var lnks = evidence.LnkForDir(path);
        if (lnks.Count == 0)
            return string.Empty;

        var leaf = NameKey.Normalize(LeafOf(path));
        if (leaf.Length == 0)
            return string.Empty;

        foreach (var s in lnks)
            if (NameKey.Normalize(s.Name).Equals(leaf, StringComparison.Ordinal))
                return s.Name;

        // AltName 是快捷方式里登记的短别名（PotPlayer 64 bit → PotPlayer），
        // 它才是用户平时叫的名字。
        foreach (var s in lnks)
            if (s.AltName.Length > 0 && NameKey.Normalize(s.AltName).Equals(leaf, StringComparison.Ordinal))
                return s.AltName;

        return string.Empty;
    }

    private static string LeafOf(string path)
    {
        var i = path.LastIndexOf('\\');
        return i < 0 ? path : path[(i + 1)..];
    }
}
