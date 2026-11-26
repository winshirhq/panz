namespace Panz.Core.Rules.Derive;

/// <summary>一次产品判定的结果。<see cref="Source"/> 用来区分证据来源，出问题时要靠它定位。</summary>
public readonly record struct ProductHit(string Name, string Source)
{
    public const string FromUninstall = "卸载项";
    public const string FromAppx = "AppX";
    public const string FromFingerprint = "指纹";
    public const string FromExe = "exe";

    /// <summary>
    /// 跨安装区同相对位置（<see cref="ProductProbe.CrossAreaProduct"/>）。
    /// 单独一个来源，不要并进 <see cref="FromUninstall"/> —— 两者置信度差 4 分，
    /// 混在一起以后看不出「这条是靠同盘精确还是靠跨区推的」。
    /// </summary>
    public const string FromUninstallCross = "卸载项/跨区";
}

/// <summary>
/// 「这个路径是不是一个独立产品」的**唯一判定入口**。
///
/// 为什么要有它：容器判据原先只看卸载项表和 AppX 表（`ContainerCheck.IsProduct`），
/// 而 exe 层另有一套自己的判断。同一个事实两处判、两种答案 ——
/// <c>C:\Program Files (x86)\Tencent\qqmusic</c> 在卸载项表里查不到（容器判据认为「不是产品」），
/// 但 exe 版本资源明确写着 <c>Product=QQ音乐</c>（exe 层认为「是产品」）。
/// 结果父目录判不成 wide，整层被 exe 层抢去命名成「QQ音乐」。
///
/// 现在三层合一，从免费到昂贵：
///   L1 卸载项 / AppX 字典 —— O(1)，覆盖已安装软件
///   L2 指纹库条目        —— O(1)，覆盖出厂知识
///   L3 exe 版本资源      —— 要扫子树，**只在子目录数量少时启用**
///
/// ⚠️ L3 必须限流，理由见 <see cref="ExeProbeMaxKids"/>。
///
/// 结果按路径缓存在 <see cref="DeriveCache"/> 里，**由调用方持有、跨轮复用**。
/// 单轮内复用几乎不发生（exe 层扫的是目录自己，容器判据扫的是它的子目录，两批路径不重合），
/// 真正的收益在下一轮：这一轮扫过的子目录，正是下一轮要判的目录本身。
/// </summary>
public sealed class ProductProbe
{
    /// <summary>
    /// 子目录数超过这个值就不做 exe 探测。
    ///
    /// 成本模型是「对**每个子目录**扫一次 exe」。本机 58 条待复核里子目录 ≤3 的占 65%，
    /// 全扫约 243 次、超 <see cref="ExeScanBudget"/> 上限 120 两倍，所以必须有个界。
    ///
    /// 定在 4：覆盖本机所有「需要按子目录判产品族」的目录 ——
    /// <c>Samsung</c>(2) / <c>Microsoft Visual Studio</c>(3) / <c>WSL</c>(3)，
    /// 同时避开子目录多、但靠卸载项就够的 <c>Program Files</c>(28) / <c>WindowsApps</c>(72)。
    ///
    /// 同族保护（多个子目录产品同族则不拆）能挡住 VS / WSL 这类「一个应用的多个部件」，
    /// 所以不必靠收紧这个数字来防误拆 —— 收紧到 1 会让 Samsung 判不出 wide（用户报的）。
    /// </summary>
    public const int ExeProbeMaxKids = 4;

    /// <summary>
    /// 规则层 traits（安装区 / 缓存名 / 系统前缀）。容器范围判定要用 ——
    /// <see cref="ContainerCheck.WithinWideScope"/> 靠它算「这一层允不允许判容器」。
    /// </summary>
    public Panz.Core.Rules.Fingerprint.FingerprintTraits Traits => _map.Traits;

    private readonly IReadOnlyDictionary<string, UninstallEntry> _locExact;
    private readonly IReadOnlyDictionary<string, AppxEntry> _appxByLoc;
    private readonly AppMap _map;
    private readonly ExeScanBudget _budget;

    /// <summary>
    /// 同一 InstallLocation 下的**全部**卸载项。判「这条路径是不是被一个产品独占」要用：
    /// 一条路径挂了多个产品时，<see cref="_locExact"/> 里那条只是枚举顺序的第一条。
    /// </summary>
    private readonly IReadOnlyDictionary<string, List<UninstallEntry>>? _locGroup;

    /// <summary>
    /// 相对位置 → 登记在该位置的全部卸载项。<see cref="CrossAreaProduct"/> 用。
    ///
    /// 键是抹掉安装区前缀的规范化相对路径（<see cref="InstallArea.AreaRef.Rel"/>），
    /// 值是「落在别的安装区、但相对位置相同」的 loc 与条目。构造时建一次，之后 O(1)。
    /// </summary>
    private readonly Dictionary<string, List<(string Loc, InstallArea.AreaRef Peer, List<UninstallEntry> Group)>>? _byRel;

    /// <summary>
    /// 父目录 → 登记在它**直接子目录**下的全部卸载项。<see cref="SingleKidUninstallName"/> 用。
    ///
    /// 用途：本层 exe 判出主体之后，看这个目录里有没有「产品装在下一层」的卸载项佐证。
    /// 键是规范化后的小写反斜杠路径，跟 <see cref="Normalize"/> 同口径。
    /// </summary>
    private readonly Dictionary<string, List<UninstallEntry>>? _byParent;

    /// <summary>
    /// 路径 → exe 扫描结果。命中时不消耗 <see cref="ExeScanBudget"/>。
    ///
    /// 这是唯一的缓存：只存证据，不存「是不是产品」这种判断 ——
    /// 判断能从证据当场算出来（<see cref="Probe"/> 里几行），存两份必然有一天不一致。
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ExeMetadata?> _exeCache;

    public ProductProbe(
        IReadOnlyDictionary<string, UninstallEntry> locExact,
        IReadOnlyDictionary<string, AppxEntry> appxByLoc,
        AppMap map,
        ExeScanBudget budget,
        DeriveCache? cache = null,
        IReadOnlyDictionary<string, List<UninstallEntry>>? locGroup = null)
    {
        _locExact = locExact;
        _appxByLoc = appxByLoc;
        _map = map;
        _budget = budget;
        _locGroup = locGroup;
        _byRel = BuildRelIndex(locGroup, map.Traits.InstallAreas);
        _byParent = BuildParentIndex(locGroup);
        _exeCache = cache?.Exe
            ?? new System.Collections.Concurrent.ConcurrentDictionary<string, ExeMetadata?>(StringComparer.Ordinal);
    }

    private static Dictionary<string, List<(string Loc, InstallArea.AreaRef Peer, List<UninstallEntry> Group)>>?
        BuildRelIndex(IReadOnlyDictionary<string, List<UninstallEntry>>? locGroup, IReadOnlyList<string> areas)
    {
        if (locGroup is null || locGroup.Count == 0 || areas.Count == 0)
            return null;

        var index = new Dictionary<string, List<(string, InstallArea.AreaRef, List<UninstallEntry>)>>(
            StringComparer.Ordinal);

        foreach (var (loc, group) in locGroup)
        {
            // loc 是证据里原样登记的位置（EvidenceIndex 已统一成小写反斜杠）。
            // 落在安装区外、或者就是安装区根本身的，不参与 —— 后者不是某个产品的位置。
            if (InstallArea.AreaOf(loc, areas) is not { Rel.Length: > 0 } peer)
                continue;

            if (!index.TryGetValue(peer.Rel, out var list))
                index[peer.Rel] = list = [];

            list.Add((loc, peer, group));
        }

        return index;
    }

    /// <summary>
    /// 建「父目录 → 直接子目录上的卸载项」索引。loc 已经是规范化的小写反斜杠，
    /// <see cref="InstallArea.Parent"/> 直接取父即可（盘符根返回空串，跳过）。
    /// </summary>
    private static Dictionary<string, List<UninstallEntry>>? BuildParentIndex(
        IReadOnlyDictionary<string, List<UninstallEntry>>? locGroup)
    {
        if (locGroup is null || locGroup.Count == 0)
            return null;

        var index = new Dictionary<string, List<UninstallEntry>>(StringComparer.Ordinal);

        foreach (var (loc, group) in locGroup)
        {
            if (InstallArea.Parent(loc) is not { Length: > 0 } parent)
                continue;

            if (!index.TryGetValue(parent, out var list))
                index[parent] = list = [];

            list.AddRange(group);
        }

        return index;
    }

    /// <summary>
    /// 跨安装区的产品判定：本路径在**另一个安装区**（含另一块盘）里有同一相对位置的卸载项。
    ///
    /// 这是 <see cref="RuleUninstall"/> 跨区精确分支的「探测版」：只回名字，不给置信度，
    /// 专门给「子目录算不算独立产品」用（<c>ContainerCheck.DecideFromKids</c> 的输入）。
    ///
    /// **故意不进 <see cref="Probe"/>**：Probe 被 P1（零 IO）、容器判据、P2 的零 IO 分支共用，
    /// 加进去 P1 会用 85 分先认走这类目录，顶掉 <see cref="RuleUninstall"/> 那条 92 分的
    /// 跨区精确 —— 命名流程（快捷方式优先、别名匹配）、nameReview、依据栏全丢。
    /// 这里只做加法：P2 的 Judge 在 ② 之后单列一格（②.5），排在扫 exe 之前。
    /// </summary>
    public ProductHit? CrossAreaProduct(string path)
    {
        if (_byRel is null || path.Length == 0)
            return null;

        if (InstallArea.AreaOf(path, _map.Traits.InstallAreas) is not { Rel.Length: > 0 } here)
            return null;

        if (!_byRel.TryGetValue(here.Rel, out var peers))
            return null;

        foreach (var (loc, peer, group) in peers)
        {
            // 同卷同区同相对位置 = 这个目录自己，`_locExact` 那条早就管了
            if (InstallArea.SamePlace(here, peer))
                continue;

            var entry = group[0];
            if (group.Count > 1)
            {
                // 跟 RuleUninstall 跨区分支同口径：多产品共用的路径只认名字完全相等（100）。
                // 80 分的包含关系在厂商根上恒成立（NVIDIA Corporation → nvidia），等于没判。
                var pick = EvidenceIndex.SelectEntryForDir(loc, path, group);
                if (pick is not { Score: >= 100 })
                    continue;
                entry = pick.Value.Entry;
            }

            var name = EvidenceIndex.NameNoVersion(entry.DisplayName)
                .Trim().TrimEnd('-', '·', ' ', ',', '，', '、');
            if (name.Length == 0)
                name = entry.DisplayName.Trim();
            if (name.Length == 0)
                continue;

            return new ProductHit(name, ProductHit.FromUninstallCross);
        }

        return null;
    }

    /// <summary>
    /// 本目录**直接子目录**下挂着的唯一一条卸载项名。0 条或多条都返回 <c>null</c>。
    ///
    /// 只认唯一一条是刻意的：厂商根（<c>PF\Tencent</c>、<c>PF\NVIDIA Corporation</c>）下面
    /// 常常多条卸载项指向不同子目录，那种情况下「哪一条代表本层」没有答案，交给别的层。
    ///
    /// 消费者只有 P2 的 ③：本层 exe 判出主体后，拿它对个名字，对得上就是两条独立证据。
    /// </summary>
    public string? SingleKidUninstallName(string path)
    {
        if (_byParent is null)
            return null;

        if (!_byParent.TryGetValue(Normalize(path), out var list) || list.Count != 1)
            return null;

        return list[0].DisplayName;
    }

    /// <summary>这个路径是不是独立产品。不确定时返回 <c>null</c>。</summary>
    /// <param name="allowExe">
    /// 允不允许看 exe 证据。**传 false 就是完全不看，连缓存都不看** —— 只剩卸载项 / AppX / 指纹。
    ///
    /// 2026-11-19 收窄。原来的语义是「false = 不产生新 I/O，但缓存里有就照用」，注释还写着
    /// 「读缓存不是 I/O」。问题在于这让「本层有没有 exe 证据」取决于跑过几轮、批量还是单条：
    /// 预热扫过 pending 自己的 exe 之后，P2 的 ② 会直接拿到 exe 结论并 return，
    /// ③ 的多族守卫根本跑不到 —— `F:\Download` 本层 13 个 exe 分属 12 个产品族，
    /// 被判成「《尼尔：机械生命》天邈汉化补丁」而不是待定。
    ///
    /// 现在 exe 证据只由 P2 的 ③ 消费，走 <see cref="MetadataCached"/>（缓存优先、不扣预算）。
    /// </param>
    public ProductHit? Probe(string path, bool allowExe)
    {
        var key = Normalize(path);
        if (key.Length == 0)
            return null;

        // L1 卸载项 / L2 指纹：三次字典查，不值得缓存
        if (Cheap(key, path) is { } cheap)
            return cheap;

        // 不看 exe 就是不看，缓存里躺着也不看
        if (!allowExe)
            return null;

        if (MetadataOf(key, path, allowScan: true) is not { Skipped: not -1 } meta)
            return null;

        var name = meta.DominantProduct.Length > 0 ? meta.DominantProduct : meta.DominantCompany;
        return name.Length > 0 ? new ProductHit(name, ProductHit.FromExe) : null;
    }

    public bool IsProduct(string path, bool allowExe) => Probe(path, allowExe) is not null;

    /// <summary>
    /// 取 exe 元数据：有缓存就用，没有就扫一次并写回。**不扣预算。**
    ///
    /// 给 P2 的 ③ 用。它是「每层扫一次本层」，调用次数跟**层数**走而不是跟子目录数走 ——
    /// 接进 <see cref="ExeScanBudget"/> 会让预算在头几十个目录就耗尽（实测 47 条夹具
    /// 吃到 8 万多次调用，真正扫到的只有前 200 次，之后全部静默判不出）。
    ///
    /// 预算本来只管 <see cref="Probe"/> 那种「对每个子目录试探一次」的限额探测
    /// （见 <see cref="ExeProbeMaxKids"/>）。扫描本身每层只发生一次，不会退化成全盘遍历。
    /// </summary>
    public ExeMetadata MetadataCached(string path)
    {
        var key = Normalize(path);

        if (key.Length > 0 && _exeCache.TryGetValue(key, out var cached) && cached is not null)
            return cached;

        var meta = ExeScanner.Scan(path, maxDepth: 1);
        if (key.Length > 0)
            _exeCache[key] = meta;

        return meta;
    }

    /// <summary>已扫过的目录数（含云同步跳过）。排查「为什么这里不扫了」时看它。</summary>
    public int ScannedCount => _exeCache.Count;


    /// <summary>
    /// 取目录的 exe 元数据。**命中缓存不扣预算**；预算用完返回 <c>null</c> 且不缓存
    /// （否则下一轮允许扫了也会拿到这个假 null）。
    ///
    /// exe 层（<see cref="P2Resolver"/>）也走这里 —— 它要的不是「是不是产品」，
    /// 而是 ExeRead / Company / Product 这些原始字段来算置信度和写依据。
    /// </summary>
    public ExeMetadata? MetadataOf(string path)
    {
        var key = Normalize(path);
        return key.Length == 0 ? null : MetadataOf(key, path, allowScan: true);
    }

    /// <param name="allowScan">false = 只读已有结果，不产生新扫描。</param>
    private ExeMetadata? MetadataOf(string key, string path, bool allowScan)
    {
        if (_exeCache.TryGetValue(key, out var cached))
            return cached;

        if (!allowScan || !_budget.TryTake())
            return null;

        // **只看本层直接 exe**（maxDepth: 1），跟 P2Resolver ③ 的口径一致。
        // 用默认的 3 层递归会把子目录各产品的 exe 全算成「本目录的产品」：
        // `D://Portable` 根下没有 exe，却因为子树里有 autoruns.exe 被判成
        // 「主体 Sysinternals autoruns」—— 而它明明是四个便携软件的容器
        // （2026-11-16 用户截图报的）。
        var meta = ExeScanner.Scan(path, maxDepth: 1);
        _exeCache[key] = meta;
        return meta;
    }

    private static string Normalize(string path) => path.Trim().ToLowerInvariant().TrimEnd('\\');

    /// <summary>
    /// 预热：缓存里没有就把这个目录的 exe 元数据扫出来存进去。**不扣预算。**
    ///
    /// 用途：<see cref="Deriver"/> 在串行判定之前，先用几条线程把这批待复核目录本身扫一遍
    /// （每条 pending 至少会被 P2 扫自己一次）。exe 扫描是纯读、结果幂等，
    /// 提前扫只是把同一批 IO 并行化 —— 六层判定、候选顺序、闸门去重一行没动。
    ///
    /// 为什么不扣预算：预热集合就是 pending 路径本身，条数有界、不递归、不看子目录，
    /// 不会退化成全盘遍历。
    ///
    /// ⚠️ 这份结果的**唯一消费者是 P2 的 ③**（<see cref="MetadataCached"/>）。
    /// <see cref="Probe"/> 传 <c>allowExe: false</c> 时完全不看缓存（2026-11-19 收窄），
    /// 别再指望「预热过 ⇒ P1/P2 的 ② 能认出产品」。
    /// </summary>
    public void Prefetch(string path, int maxDepth = 3)
    {
        var key = Normalize(path);
        if (key.Length == 0 || _exeCache.ContainsKey(key))
            return;

        // 一次遍历 maxDepth 层，但**每个目录各存各的本层 exe**（ScanPerDirectory）。
        //
        // 这里踩过一个坑：早先用 Scan(path, maxDepth: 3) 把三层结果汇总进根目录这一个键，
        // 于是 `D:\Portable` 的元数据里混着 `D:\Portable\Autoruns\autoruns.exe`，
        // 被判成「主体 Sysinternals autoruns」—— 而它明明是四个便携软件的容器。
        // 当时把深度改成 1 压住了症状，但根因是「三层汇总到根键」这件事本身。
        //
        // 现在根目录只含本层 exe（通常 0 个），子目录、孙目录各含各自的本层 exe。
        // 下一轮它们作为 pending 浮上来时，P2 的 ③ 直接命中，不用再扫。
        foreach (var (dir, meta) in ExeScanner.ScanPerDirectory(path, maxDepth))
        {
            var k = Normalize(dir);
            if (k.Length > 0)
                _exeCache.TryAdd(k, meta);
        }
    }

    /// <summary>L1 + L2：不碰磁盘的两层。</summary>
    private ProductHit? Cheap(string key, string path)
    {
        if (_locExact.TryGetValue(key, out var uninstall) && !uninstall.Component)
        {
            // 守卫（2026-11-25）：同一个 InstallLocation 挂了多个产品时，`_locExact` 里那条
            // 只是枚举顺序的第一条 —— `PF\NVIDIA Corporation` 底下四条卸载项都登记在这一层，
            // 拿第一条命名会把整棵子树归给其中一个。跟 <see cref="RuleUninstall"/> 的精确分支
            // 同一条口径：**只认与目录名完全相等的**（score 100）。
            //
            // 不收 80 分的「互相包含」：目录名剥掉公司后缀后就是品牌词（NVIDIA Corporation → nvidia），
            // 而每个产品名都以品牌词开头 —— 包含关系对每一条都成立，等于没判。
            //
            // **只挡这一种**。单条卸载项登记到厂商根（`PF (x86)\Intel` 只有一条蓝牙）
            // 挡不住 —— 那要看路径下有没有多个独立产品，是另一层判据，不在这里做。
            if (_locGroup is not null
                && _locGroup.TryGetValue(key, out var group)
                && group.Count > 1)
            {
                var pick = EvidenceIndex.SelectEntryForDir(key, key, group);
                return pick is { Score: >= 100 }
                    ? new ProductHit(pick.Value.Entry.DisplayName, ProductHit.FromUninstall)
                    : null;
            }

            return new ProductHit(uninstall.DisplayName, ProductHit.FromUninstall);
        }

        if (_appxByLoc.TryGetValue(key, out var appx))
            return new ProductHit(appx.DisplayName, ProductHit.FromAppx);

        // 指纹库判成 app 且带名字 —— 等价于「这是产品」。
        // 不用 map.Match 的宽/窄语义判断，只看它认不认得出一个应用名。
        if (_map.Match(path) is { App.Length: > 0 } rule)
            return new ProductHit(rule.App, ProductHit.FromFingerprint);

        return null;
    }
}
