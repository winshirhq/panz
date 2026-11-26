using Panz.Core.Rules.Fingerprint;

namespace Panz.Core.Rules.Derive;

/// <summary>
/// P1：免 IO 阶段（2026-11-05）。
///
/// 与 exe 阶段（P2）分开的理由：这一阶段只用「卸载项 / AppX / 指纹 / 路径结构」，
/// 全是 O(1) 字典查询和目录枚举，**不读任何 exe 的版本资源**。P2 才是碰盘的那半。
///
/// 本类只负责两件现有层没有的事：
///   ① 规范化路径**精确等于** `traits.installAreas` 的某个根 → wide。
///      这几条以前靠 `containerRoots` 硬编码，2026-11-04 删掉后无指纹模式就没人管了
///      （`C:\ProgramData` 会被 exe 证据带偏成一个假应用）。installAreas 本来就是同一份数据，
///      只是从前只用来判「这里会不会有安装缓存目录」。
///   ④ 子目录汇总：递归看直接子目录各自判成什么，按「有容器 → wide / 唯一产品 → 壳 /
///      同族 → app / 不同族 → wide」下结论。
///
/// **不下结论的两种情况**（交回给既有的卸载项层 / AppX 层 / P2）：
///   · 自身就是产品 —— 命名（快捷方式名、卸载项 DisplayName、复核标记）在
///     <see cref="RuleUninstall"/> 里有一套，这里再算一遍只会算出个更差的名字。
///   · 子目录一个产品都判不出 —— 那不是「容器」，是「还没证据」，得等 P2 看 exe。
///
/// ⚠️ 递归**不设深度上限**（2026-11-05 定）。终止条件靠两条早退：
/// 子目录里出现容器、或出现第二个不同产品族。两者都意味着父目录必然 wide，
/// 不用再往下看。
/// </summary>
internal static class P1Resolver
{
    /// <summary>安装区根的置信度。这是结构事实（traits 里写死的数据）。</summary>
    private const int InstallAreaRootConfidence = Confidence.InstallAreaRoot;

    /// <summary>安装缓存（nonapp）的置信度。跟兜底层那条保持一致。</summary>
    private const int InstallCacheConfidence = Confidence.InstallCache;

    /// <summary>子目录汇总得出结论的置信度。具体值由 <see cref="ContainerCheck.DecideFromKids"/> 给。</summary>
    private const int AggregatedConfidence = Confidence.Exe;

    internal static DeriveCandidate? TryResolve(
        string path,
        long alloc,
        AppMap map,
        ProductProbe probe,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? tree,
        out string blockReason)
        => TryResolve(path, alloc, map, probe, tree, out blockReason, out _);

    /// <param name="wideBlocked">
    /// P1 的子目录汇总**判成了 wide**，但被 <see cref="ContainerCheck.WideBlocker"/> 拦下
    /// （数据目录名 / 层数太深）。这不是「没证据」—— 结论已经出来了，只是这一层不允许判容器。
    /// 调用方应当就此收手：P2 递归重判一遍也是同一个结果，还要多扫一整棵子树。
    /// </param>
    internal static DeriveCandidate? TryResolve(
        string path,
        long alloc,
        AppMap map,
        ProductProbe probe,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? tree,
        out string blockReason,
        out bool wideBlocked)
    {
        blockReason = string.Empty;
        wideBlocked = false;

        if (IsInstallAreaRoot(path, map.Traits))
        {
            return new DeriveCandidate(
                Path: path,
                Pattern: string.Empty,
                Sample: string.Empty,
                Kind: "wide",
                App: string.Empty,
                Category: string.Empty,
                CatInferred: false,
                NameReview: false,
                Confidence: InstallAreaRootConfidence,
                Rule: "路径/安装区根",
                Evidence: "规范化路径精确等于 traits.installAreas 的某一项",
                Note: "自动推导 · 容器：安装区根目录，子目录各自判。",
                Alloc: alloc);
        }

        // 安装缓存 → nonapp（整棵封闭）。
        //
        // 这条原来住在容器层兜底里（RuleFallback，2026-11-06 已删除），排在 P2 后面 —— 于是 P2 一旦给了结论
        // （比如"子目录分属不同产品族 → wide"），nonapp 就轮不到了。实测：
        // `Program Files (x86)\InstallShield Installation Information` 开单 exe 门槛后
        // 从 nonapp 90 掉成 wide 85，几十个 GUID 子目录全部浮出来问人。
        //
        // 判据只用「目录名 + 安装区」，零 IO，本来就该在免 IO 阶段。
        if (ContainerCheck.IsInstallCacheLeaf(path, map.Traits))
        {
            return new DeriveCandidate(
                Path: path,
                Pattern: string.Empty,
                Sample: string.Empty,
                Kind: "nonapp",
                App: string.Empty,
                Category: string.Empty,
                CatInferred: false,
                NameReview: false,
                Confidence: InstallCacheConfidence,
                Rule: "非应用/安装缓存",
                Evidence: "目录名命中安装缓存名单，且位于安装区内",
                Note: "自动推导 · 非应用：安装缓存目录（MSI 缓存 / 卸载程序 / 安装包存放），不是应用本体。",
                Alloc: alloc);
        }

        // 自身是产品 → 不在这里下结论。命名质量（快捷方式 > 卸载项 > 目录名）
        // 由既有层负责，这里插一脚只会把名字变差。
        if (probe.Probe(path, allowExe: false) is not null)
        {
            blockReason = "自身是产品，命名交给既有层";
            return null;
        }

        var agg = Judge(path, map, probe, tree);

        if (agg.Form.Length == 0)
        {
            if (agg.Blocked.Length > 0)
            {
                // 判出了 wide 却被拦：结论已定，交给调用方收手，别再让后面几层重判一遍。
                blockReason = agg.Blocked;
                wideBlocked = true;
                return null;
            }

            blockReason = "P1 没结论：子目录里没判出产品";
            return null;
        }

        if (agg.Form == "wide")
        {
            return new DeriveCandidate(
                Path: path,
                Pattern: string.Empty,
                Sample: string.Empty,
                Kind: "wide",
                App: string.Empty,
                Category: string.Empty,
                CatInferred: false,
                NameReview: false,
                Confidence: agg.Confidence,
                Rule: "容器/P1汇总",
                Evidence: agg.Evidence,
                Note: "自动推导 · 容器：" + agg.Note + "，子目录各自判。",
                Alloc: alloc);
        }

        // 布局目录不成立主体：结论交给上级非布局目录，走到这里说明上级没接，
        // 由 Deriver 末尾兜底判杂项（和 P2 同一条口径）。
        if (ContainerCheck.IsLayoutLeaf(LeafOf(path)))
        {
            blockReason = "布局目录不成立主体，归属交给上级目录";
            return null;
        }

        // agg.Form == "app"：多个子目录同族，或唯一子目录是版本号目录（应用自己的安装根）
        var (category, inferred) = CategoryResolver.Resolve(
            map.Categories, agg.Name, string.Empty, path, map.CategoryOfApp(agg.Name));

        return new DeriveCandidate(
            Path: path,
            Pattern: string.Empty,
            Sample: string.Empty,
            Kind: "app",
            App: agg.Name,
            Category: category,
            CatInferred: inferred,
            NameReview: false,
            Confidence: agg.Confidence,
            // 判的是 app，别跟着上面的容器那支一起标「容器/P1汇总」（2026-11-25 修）。
            // 标识由 DecideFromKids 的出口给（同族 / 布局目录…），别在这里再兜一层。
            Rule: agg.Rule,
            Evidence: agg.Evidence,
            Note: "自动推导 · " + agg.Note,
            Alloc: alloc);
    }

    /// <summary>
    /// 递归判一棵子树。返回 <c>Form</c> 为空 = 判不出来（既不是容器也不是应用）。
    /// </summary>
    private static Judgment Judge(
        string path,
        AppMap map,
        ProductProbe probe,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? tree)
    {
        if (IsInstallAreaRoot(path, map.Traits))
            return new Judgment("wide", string.Empty, string.Empty, "安装区根目录", Confidence.InstallAreaRoot);

        if (ContainerCheck.IsInstallCacheLeaf(path, map.Traits))
            return new Judgment("nonapp", string.Empty, "安装缓存目录", "安装缓存目录", Confidence.InstallCache);

        // 不读盘的两档：卸载项 / AppX / 指纹（ProductProbe 的 L1 + L2）
        if (probe.Probe(path, allowExe: false) is { } hit)
            return new Judgment("app", hit.Name, hit.Source, string.Empty, Confidence.OfSource(hit.Source));

        var kids = KidsOf(path, tree);
        if (kids.Count == 0)
            return Judgment.None;

        // 判据统一在 ContainerCheck.DecideFromKids：P1 只负责把子目录判成 KidVerdict。
        // singleProductIsShell = false —— P1 不读盘，看不出本体在不在这一层
        // （`Program Files\Microsoft OneDrive` 的 exe 就躺在根目录里），交给 P2。
        var verdicts = new List<ContainerCheck.KidVerdict>(kids.Count);
        foreach (var kid in kids)
        {
            var r = Judge(kid, map, probe, tree);
            verdicts.Add(new ContainerCheck.KidVerdict(kid, r.Form, r.Name, r.Confidence));
        }

        var decision = ContainerCheck.DecideFromKids(path, verdicts,
            singleProductIsShell: false, hasSameNameExe: _ => false, traits: map.Traits);

        return decision.Form switch
        {
            ContainerCheck.KidsForm.Wide => new Judgment("wide", string.Empty, decision.Evidence, decision.Note,
                decision.Confidence),
            ContainerCheck.KidsForm.App => new Judgment("app", decision.Name, decision.Evidence, decision.Note,
                decision.Confidence, decision.Rule),
            // 汇总结果本来是 wide，但被 WideBlocker（数据目录名 / 层数）拦下 —— 把原因带出去，
            // 调用方据此「定了待定」，不再往 P2 递归（见 P1Resolver.TryResolve 的 wideBlocked）。
            _ => decision.Blocker?.Length > 0
                ? Judgment.None with { Blocked = decision.Blocker }
                : Judgment.None,
        };
    }

    /// <summary>
    /// 规范化路径是否**精确等于**安装区根。
    ///
    /// 必须精确：`traits.installAreas` 在缓存判据里是前缀匹配用的（`C:\Program Files\Git`
    /// 也算「在安装区内」），照搬成前缀会让 Program Files 下所有应用目录都变容器。
    /// </summary>
    private static bool IsInstallAreaRoot(string path, FingerprintTraits traits)
    {
        if (path.Length == 0 || traits.InstallAreas.Count == 0)
            return false;

        var canonical = PathCanon.For(path);
        if (canonical.Length == 0)
            return false;

        foreach (var area in traits.InstallAreas)
            if (string.Equals(canonical, area, StringComparison.Ordinal))
                return true;

        return false;
    }

    /// <summary>
    /// 直接子目录，**从扫描结果里查，不再枚举文件系统**（2026-11-05）。
    ///
    /// 扫描阶段已经把整棵目录树写进 `dirs` 表，再枚举一遍磁盘是重复劳动：
    /// `C://Users//<user>` 一棵树枚举要 2.2 s，查表是毫秒级。而且查表天然避开权限问题
    /// （junction / 拒绝访问的目录在表里就是普通一行），不需要 try/catch 兜。
    ///
    /// <paramref name="tree"/> 为 null（`panzcli derive` 离线模式）时返回空 ——
    /// 那条路径下 P1 不参与，跟「这个目录没有子目录」在结果上一样，都会被当成「判不出」。
    /// </summary>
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

    /// <param name="Rule">
    /// 对外标识。只有递归汇总出的 app 会用到（同族 / 布局目录…），wide 与 nonapp 由
    /// <see cref="TryResolve"/> 按固定字符串给。
    /// </param>
    private readonly record struct Judgment(
        string Form, string Name, string Source, string Note, int Confidence, string Rule = "",
        string Blocked = "")
    {
        public static readonly Judgment None =
            new(string.Empty, string.Empty, string.Empty, string.Empty, 0);

        /// <summary>给候选人用的依据文案。容器和 app 两个形态共用。</summary>
        public string Evidence => Source.Length > 0 ? Source : Note;
    }
}
