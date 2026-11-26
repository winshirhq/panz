namespace Panz.Core.Rules.Derive;

/// <summary>
/// P2：exe 阶段（2026-11-05）。只处理 P1 判不出的目录。
///
/// 与老的 exe 层（`RuleExe`，2026-11-06 删除）有三处不同：
///   ① **只看本层直接子 exe**（`ExeScanner.Scan(maxDepth: 1)`），不再整棵子树扫。
///      没有才递归子目录 —— 子树里的 exe 由子树自己负责，混在父层算会把别人的产品拽上来。
///   ② **多个不同产品族的 exe 堆在同一层 → 待定**，不再挑主导产品判应用。
///      这种目录通常是安装缓存 / 共享目录，挑文件数最多的那个等于替用户瞎猜。
///   ③ 递归深度：安装区内不设限；安装区外**相对待复核目录**最多四层（2026-11-19）。
///      同层早退仍靠「有容器 → wide」「出现第二族 → wide」，深度上限只兜纯目录树。
///
/// **单个 exe 也算证据**（2026-11-05 放开原来的 `ExeRead ≥ 2` 门槛）。原来那道门槛是为了防
/// `InstallShield Installation Information` 里躺着的一个 Realtek setup.exe，现在有两个更准的守卫：
///   · 安装缓存目录在 P1 就被判成 nonapp（按目录名 + 安装区，零 IO），轮不到 P2
///   · 同层出现第二个产品族就是待定，不会挑一个 setup.exe 拍板
/// </summary>
internal static class P2Resolver
{
    private const int ExeConfidence = Confidence.Exe;
    private const int AggregateConfidence = Confidence.Exe;

    /// <summary>本层 exe + 本层直接子目录唯一卸载项，两边名字吻合时的判据标识。</summary>
    private const string RuleKidUninstall = "exe/子目录卸载项";

    /// <summary>
    /// 安装区外的递归深度上限，**相对待复核目录**算（0 = 目录自己，4 = 往下第四层）。
    ///
    /// 安装区内不设限：`Program Files\Tencent\QQNT\...` 这种深层依然可能是某个产品的位置。
    /// 安装区外（`D:\Develop`、`F:\Games` 这类用户自建目录）只往下钻四层 ——
    /// 再深基本是同一个应用自己的组件 / 版本 / 缓存，继续钻只是在纯目录树上白跑。
    ///
    /// ⚠️ 跟 <see cref="ContainerCheck.WithinWideScope"/> 的「盘根 4 段」不是一回事：
    /// 那条管的是「这一层允不允许判容器」，这条管的是「递归到哪停」。两个都会生效。
    /// </summary>
    private const int NonInstallAreaMaxDepth = 4;

    /// <param name="stop">
    /// true = 「定了，就是待定」：调用方**不能**再往下试别的层（否则多族目录又会被后面的层猜成应用）。
    /// false = 没结论，交给兜底层（非应用 / 容器）。
    /// </param>
    internal static DeriveCandidate? TryResolve(
        string path,
        long alloc,
        AppMap map,
        ExistingAppMatcher matcher,
        ProductProbe probe,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? tree,
        out bool stop,
        out bool multiProduct,
        out string blockReason)
    {
        stop = false;
        multiProduct = false;
        blockReason = string.Empty;

        // 起点在安装区内 → 不限深度；否则只钻四层
        var maxDepth = ContainerCheck.IsInstallArea(path, map.Traits)
            ? int.MaxValue
            : NonInstallAreaMaxDepth;

        var j = Judge(path, map, matcher, probe, tree, 0, maxDepth);

        switch (j.Kind)
        {
            case "pending":
                // 这一层自己就有多个产品族 —— 结论是「这是个容器 / 混装区」，
                // 不是「没证据」。调用方据此决定还要不要让它落到跨安装区兜底：
                // 拿一条子集卸载项去命名一棵装着 QQ / Weixin / QQMusic 的树，
                // 就会得出「Tencent 是 QQ」。
                stop = true;
                multiProduct = true;
                blockReason = j.Note;
                return null;

            case "wide":
                return new DeriveCandidate(
                    Path: path,
                    Pattern: string.Empty,
                    Sample: string.Empty,
                    Kind: "wide",
                    App: string.Empty,
                    Category: string.Empty,
                    CatInferred: false,
                    NameReview: false,
                    Confidence: j.Confidence,
                    Rule: "容器/P2汇总",
                    Evidence: j.Evidence,
                    Note: "自动推导 · 容器：" + j.Note + "，子目录各自判。",
                    Alloc: alloc);

            case "app":
                // 布局目录不成立主体：它的归属要交给上级的非布局目录（见 DecideFromKids）。
                // 走到这里说明上级没接（上级也是布局名链，或已经封闭），整棵交末尾兜底判杂项。
                if (ContainerCheck.IsLayoutLeaf(LeafOf(path)))
                {
                    blockReason = "布局目录不成立主体，归属交给上级目录";
                    return null;
                }

                var (category, inferred) = CategoryResolver.Resolve(
                    map.Categories, j.Name, string.Empty, path, map.CategoryOfApp(j.Name));

                return new DeriveCandidate(
                    Path: path,
                    Pattern: string.Empty,
                    Sample: string.Empty,
                    Kind: "app",
                    App: j.Name,
                    Category: category,
                    CatInferred: inferred,
                    NameReview: false,
                    Confidence: j.Confidence,
                    // 层标识由 <see cref="Judge"/> 的各个出口自己报（<see cref="Judgment.Rule"/>）。
                    // 以前这里拿 <see cref="Judgment.Note"/> 的前缀三选一，零 IO 证据和子目录汇总
                    // 两种来源全被兜底成「exe/直接子exe」—— 2026-11-25 用户按「这层没有直接 exe」
                    // 抓出来的。字面量会写进 pending_items.note，历史行改不掉。
                    Rule: j.Rule,
                    Evidence: j.Evidence,
                    Note: "自动推导 · " + j.Note,
                    Alloc: alloc);

            default:
                // 两种「没结论」分开报：汇总本来是 wide、被 WideBlocker 拦下（数据目录名 /
                // 层数太深）时证据是有的，说「没有可用 exe 证据」会把排查带偏（2026-11-26 修）。
                blockReason = j.Blocked.Length > 0
                    ? j.Blocked
                    : "本层和子目录都没有可用 exe 证据";

                // 非布局目录到此为止，别让容器层兜底再用 probe 猜一次 —— 那会得出
                // 同一个目录两种结论：SUR 说「QUEENCREEK 是独立产品」（兜底 probe 看到的），
                // QUEENCREEK 自己却判不出来（P2 完整递归的结论）。
                // P2 是唯一扫过 exe 又递归过子目录的一层，它的「没证据」就是没证据。
                //
                // 布局目录例外：不 stop，留给 Deriver 末尾那条「布局目录 → 杂项」。
                stop = !ContainerCheck.IsLayoutLeaf(LeafOf(path));
                return null;
        }
    }

    private static Judgment Judge(
        string path,
        AppMap map,
        ExistingAppMatcher matcher,
        ProductProbe probe,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? tree,
        int depth,
        int maxDepth)
    {
        // ① 安装区根：和 P1 同一条判据。递归下来的子目录也可能命中。
        if (IsInstallAreaRoot(path, map))
            return new Judgment("wide", string.Empty, "安装区根目录", "安装区根目录", string.Empty,
                Confidence.InstallAreaRoot);

        // ①.5 安装缓存 → nonapp。**必须和 P1 的 Judge 保持一致**：同一条目录，
        // 自己当待复核项时判 nonapp（P1 的 TryResolve 先命中），被父目录递归看到时却
        // 走了另一条路 —— 实测 `Intel\SUR\QUEENCREEK\Updater` 在上层被说成「是容器」，
        // 自己那一行却是「安装缓存」。一个目录两套结论，用户没法信。
        if (ContainerCheck.IsInstallCacheLeaf(path, map.Traits))
            return new Judgment("nonapp", string.Empty, "安装缓存目录", "安装缓存目录", "非应用/安装缓存",
                Confidence.InstallCache);

        // ② 零 IO 的产品证据（卸载项 / AppX / 指纹）。走到这里说明卸载项层已经试过了，
        //    剩下的基本是指纹命中 —— 名字直接用，不再追求快捷方式那套。
        //
        //    标识按**证据来源**给（2026-11-25）：这里并不是「exe 层」判出来的，以前兜底成
        //    `exe/直接子exe`，用户看到「这层没有直接 exe」才发现。
        if (probe.Probe(path, allowExe: false) is { } hit)
            return new Judgment("app", hit.Name, hit.Source,
                $"「{hit.Name}」（{hit.Source}）", RuleOfSource(hit.Source), Confidence.OfSource(hit.Source));

        // ②.5 跨安装区同相对位置（零 IO，比 exe 便宜，必须排在 ③ 之前）。
        //
        //      纯数据目录（`…\Local\Winshir\Panz` 这种）自己没有卸载项、没有 exe，
        //      靠「另一个安装区里有同相对位置的卸载项」认出来。
        //
        //      顺序是关键：放到 ④ 之后（原来的写法）会先把整棵子树递归扫一遍 ——
        //      实测 `Local\Winshir` 的 WebView2 子树有 50+ 层，每层扫一次 exe，
        //      全空之后才轮到这条判据。一条这样的目录能把整轮推导拖慢十几倍。
        //
        //      对顶层候选基本不触发：能满足这条的，前面 `RuleUninstall` 的跨区精确
        //      早就用 92 分接走了（两者守卫相同）。这里主要服务递归下来的子目录。
        if (probe.CrossAreaProduct(path) is { } cross)
            return new Judgment("app", cross.Name, "卸载项/跨区",
                $"「{cross.Name}」的卸载项登记在另一个安装区的同一相对位置", "卸载项/跨区",
                Confidence.CrossArea);

        // ③ 本层直接子 exe
        //    走 MetadataCached：预热 / 上一轮扫过的直接命中缓存，没扫过才读盘。
        //    **不扣 ExeScanBudget** —— 这一步每层一次，扣预算会让递归很快把额度吃光。
        var meta = probe.MetadataCached(path);
        var families = Families(meta);

        // 本层直接子目录挂着**唯一一条**卸载项时，它是对「本层 exe 结论」的独立佐证：
        // 产品装在下一层（卸载项指向那里），本层根上摆着它的 exe。
        // 典型：PF (x86)\CCBComponents 根上有 Uninstall.exe，卸载项登记在 ..\Detector。
        // 多条不算 —— 厂商根下面每条指向不同子目录，「哪条代表本层」没有答案。
        var kidUninstall = probe.SingleKidUninstallName(path);

        // exe 证据本身不看路径，但**在安装区内**是产品的正常位置，区外更可能是用户自建目录
        // 或便携软件 —— 差 5 分表达这个差别（2026-11-26 用户定）。
        var exeScore = ContainerCheck.IsInstallArea(path, map.Traits)
            ? Confidence.ExeInInstallArea
            : Confidence.Exe;

        if (families.Count >= 2)
        {
            // 本层有跟目录同名的 exe → 那就是主程序，多族只是它自己的组件。
            // `…\Program Files\WSL` 里 10 个 exe 分两族（Windows Subsystem for Linux 8 个 +
            // Microsoft® Remote Desktop 1 个，后者是 WSLg 跑图形程序用的），按「多族就待定」
            // 会判不出来；但根上就摆着 wsl.exe，谁是这个目录的主人不用猜。
            //
            // 只认相等不认前缀（HasExeNamedAfter 的既有口径）：`Corsair` 里有
            // `CorsairDeviceControlService.exe`，按前缀会把厂商目录判成本体。
            if (ContainerCheck.HasExeNamedAfter(path, meta))
            {
                var own = LeafOf(path).Trim();
                var ownMatch = matcher.Find(NameKey.Normalize(own));
                var ownName = ownMatch.Name.Length > 0 ? ownMatch.Name : own;

                var confirmed = KidUninstallAgrees(kidUninstall, ownName);

                return new Judgment("app", ownName, "同名主程序",
                    $"同名主程序，本层 {families.Count} 个产品族，但目录里有同名 exe「{own}.exe」"
                    + NameProvenance.Suffix(own, ownName, ownMatch),
                    confirmed ? RuleKidUninstall : "exe/同名主程序",
                    confirmed ? Confidence.ExeKidUninstall : exeScore);
            }

            // 布局目录例外：同一个产品的组件常各带各的 ProductName ——
            // `Corsair Device Control Service\bin` 里 3 个 exe 分属「Corsair Device Control
            // Service」和「Crash Data Uploader」两族（后者是崩溃上传组件），按「多族就待定」
            // 会卡在 exe 层，永远走不到子树汇总。名字对得上上一级目录的那一族才是本体。
            // 非布局目录不做这件事 —— 那里多族就是真的混装。
            if (ContainerCheck.IsLayoutLeaf(LeafOf(path)))
            {
                var anchor = ContainerCheck.AncestorWord(path);
                var pick = ContainerCheck.PickByAncestor(anchor, families);

                if (pick.Length > 0)
                {
                    var pickMatch = matcher.Find(NameKey.Normalize(pick));
                    var pickName = pickMatch.Name.Length > 0 ? pickMatch.Name : pick.Trim();

                    // 这个标识只在**递归汇总**时有用（作为子目录的结论交给父级）。
                    // 顶层调用走不到这里就产出候选：`TryResolve` 的 app 分支先查
                    // <see cref="ContainerCheck.IsLayoutLeaf"/>，布局目录会被直接 block。
                    return new Judgment("app", pickName, "布局目录对得上上级",
                        $"布局目录，本层 {families.Count} 个产品族，其中「{pick}」对得上上级目录「{anchor}」"
                        + NameProvenance.Suffix(pick, pickName, pickMatch), "exe/布局目录", exeScore);
                }
            }

            return new Judgment("pending", string.Empty, "同层多个产品族",
                $"本层 {meta.ExeRead} 个 exe 分属 {families.Count} 个产品族（{string.Join('、', families)}）",
                string.Empty, 0);
        }

        if (families.Count == 1 && meta.ExeRead >= 1)
        {
            var product = families[0];
            var match = matcher.Find(NameKey.Normalize(product));
            var name = match.Name.Length > 0 ? match.Name : product.Trim();

            // 本层 exe 的结论 + 子目录唯一卸载项的名字，两条独立证据指向同一个产品。
            var confirmed = KidUninstallAgrees(kidUninstall, product, name);

            return new Judgment("app", name, $"{meta.ExeRead} 个 exe，同一产品族",
                $"本层 {meta.ExeRead} 个 exe 同属「{product}」" + NameProvenance.Suffix(product, name, match),
                confirmed ? RuleKidUninstall : "exe/直接子exe",
                confirmed ? Confidence.ExeKidUninstall : exeScore);
        }

        // ④ 本层没有可用的 exe → 递归子目录
        // 布局目录也走这条：不判容器，但要下钻看子树里有没有单一产品（DecideFromKids 分支）。
        var kids = KidsOf(path, tree);
        if (kids.Count == 0)
            return Judgment.None;

        // 判据统一在 ContainerCheck.DecideFromKids：这里只负责把子目录判成 KidVerdict。
        var verdicts = new List<ContainerCheck.KidVerdict>(kids.Count);
        foreach (var kid in kids)
        {
            // 到深度上限就不再下钻：子目录照旧占一个 verdict 位，结论是「判不出」
            if (depth >= maxDepth)
            {
                verdicts.Add(new ContainerCheck.KidVerdict(kid, string.Empty, string.Empty, 0));
                continue;
            }

            var r = Judge(kid, map, matcher, probe, tree, depth + 1, maxDepth);
            verdicts.Add(new ContainerCheck.KidVerdict(kid, r.Kind, r.Name, r.Confidence));
        }

        // 唯一子目录是产品时，P2 能看本层 exe，可以判「壳 / 本体」；
        // 同名 exe 那条例外也用得上（`QQMusic\…\QQMusic.exe`）。
        var decision = ContainerCheck.DecideFromKids(path, verdicts,
            singleProductIsShell: true,
            kid => ContainerCheck.HasExeNamedAfter(path, probe.MetadataOf(kid)),
            traits: map.Traits,
            kidNames: kid => ContainerCheck.KidNamesOf(probe, kid));

        // ④ 子目录汇总。这里**不是**「本层直接子 exe」—— 本层一个 exe 都没有才会走到这，
        //    标识必须单列（2026-11-25 修）。wide 的标识由 TryResolve 统一给「容器/P2汇总」，
        //    所以宽分支这里留空。
        return decision.Form switch
        {
            ContainerCheck.KidsForm.Wide => new Judgment(
                "wide", string.Empty, decision.Rule, decision.Note, string.Empty, decision.Confidence),
            ContainerCheck.KidsForm.App => new Judgment(
                "app", decision.Name, decision.Rule, decision.Note, decision.Rule, decision.Confidence),
            _ => decision.Blocker?.Length > 0
                ? Judgment.None with { Blocked = decision.Blocker }
                : Judgment.None,
        };
    }

    /// <summary>
    /// 本层直接子目录那条卸载项，跟 exe 判出的主体是不是同一个产品。
    ///
    /// 比归一化后的名字（剥版本、大小写、括号、版本档位词都归到 <see cref="NameKey"/>）：
    /// 相等或短名被长名完整包含（相似度 ≥ 0.9）才算同一个。**不看 Publisher** ——
    /// 同厂商不同产品的 Publisher 必然相同，拿它判等于没判（与
    /// <see cref="EvidenceIndex.SelectEntryForDir"/> 同口径）。
    ///
    /// 传多个候选名是因为 exe 那一侧既有版本资源里的 ProductName（<c>product</c>），
    /// 也有归并到规则表后的应用名（<c>name</c>），任一命中即可。
    /// </summary>
    private static bool KidUninstallAgrees(string? uninstallName, params string[] names)
    {
        if (string.IsNullOrWhiteSpace(uninstallName))
            return false;

        var key = NameKey.Normalize(EvidenceIndex.NameNoVersion(uninstallName));
        if (key.Length == 0)
            return false;

        foreach (var name in names)
        {
            var other = NameKey.Normalize(name);
            if (other.Length == 0)
                continue;

            if (NameKey.Similarity(key, other) >= 0.90)
                return true;
        }

        return false;
    }

    /// <summary>
    /// 零 IO 证据命中的标识。三族名跟 <see cref="ProductHit"/> 的来源常量对齐，
    /// 判据统一叫「目录精确」—— 这里判的是「这个目录本身就是安装位置」，
    /// 比卸载项层的「祖先命中」强，跟它的「精确命中」同档。
    /// </summary>
    private static string RuleOfSource(string source) => source switch
    {
        ProductHit.FromUninstall => "卸载项/目录精确",
        ProductHit.FromAppx => "AppX/目录精确",
        ProductHit.FromFingerprint => "指纹/路径命中",
        _ => "证据/目录命中",
    };

    /// <summary>
    /// 本层直接子 exe 的产品族（按 <see cref="NameKey"/> + 名字包含合并同族）。
    /// </summary>
    private static List<string> Families(ExeMetadata meta)
    {
        var names = new List<string>(meta.Groups.Count);
        foreach (var g in meta.Groups)
        {
            var name = g.Product.Length > 0 ? g.Product : g.Company;
            if (name.Length > 0)
                names.Add(name);
        }

        if (names.Count <= 1)
            return names;

        // 同族合并：只保留「族代表」—— 一个名字被别的名字包含时，只留短的那个。
        var families = new List<string>();
        foreach (var name in names)
        {
            var key = NameKey.Normalize(name);
            var merged = false;

            for (var i = 0; i < families.Count; i++)
            {
                var other = NameKey.Normalize(families[i]);
                if (other.Contains(key, StringComparison.Ordinal) || key.Contains(other, StringComparison.Ordinal))
                {
                    if (key.Length < other.Length)
                        families[i] = name;
                    merged = true;
                    break;
                }
            }

            if (!merged)
                families.Add(name);
        }

        return families;
    }

    private static bool IsInstallAreaRoot(string path, AppMap map)
    {
        var traits = map.Traits;
        if (path.Length == 0 || traits.InstallAreas.Count == 0)
            return false;

        var canonical = Fingerprint.PathCanon.For(path);
        if (canonical.Length == 0)
            return false;

        foreach (var area in traits.InstallAreas)
            if (string.Equals(canonical, area, StringComparison.Ordinal))
                return true;

        return false;
    }

    private static IReadOnlyList<string> KidsOf(
        string path,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? tree)
    {
        if (tree is null || path.Length == 0)
            return [];

        return tree.TryGetValue(Panz.Core.Store.Store.TreeKey(path), out var kids) ? kids : [];
    }

    private static string LeafOf(string path)
    {
        var i = path.LastIndexOf('\\');
        return i < 0 ? path : path[(i + 1)..];
    }

    /// <summary>
    /// 一层的判定结果。
    ///
    /// <see cref="Rule"/> 是候选的「族/判据」标识，**由每个出口自己报**。以前是调用方拿
    /// <see cref="Note"/> 的字符串前缀去猜，只有「布局目录」「同名主程序」被区分，其余全兜底成
    /// `exe/直接子exe` —— 零 IO 证据和子目录汇总两种来源都被标成「直接子 exe」，
    /// 2026-11-25 用户按「这层没有直接 exe」抓到。宽分支的标识仍由 <see cref="TryResolve"/>
    /// 统一给「容器/P2汇总」，这里留空。
    /// </summary>
    private readonly record struct Judgment(
        string Kind, string Name, string Evidence, string Note, string Rule, int Confidence,
        string Blocked = "")
    {
        public static readonly Judgment None =
            new(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, 0);
    }
}
