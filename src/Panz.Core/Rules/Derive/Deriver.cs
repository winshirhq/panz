namespace Panz.Core.Rules.Derive;

/// <summary>一条推导候选。字段对齐 PS 版 <c>derived/candidates.json</c> 的 approved 条目。</summary>
public sealed record DeriveCandidate(
    string Path,
    string Pattern,
    string Sample,
    string Kind,
    string App,
    string Category,
    bool CatInferred,
    bool NameReview,
    int Confidence,
    string Rule,
    string Evidence,
    string Note,
    long Alloc);

/// <summary>一条被跳过的待补，以及为什么。</summary>
public sealed record DeriveSkip(string Path, string Reason);

public sealed class DeriveResult
{
    public required IReadOnlyList<DeriveCandidate> Candidates { get; init; }
    public required IReadOnlyList<DeriveSkip> Skipped { get; init; }

    /// <summary>被闸门拦下的候选（对应 PS 的 <c>rejected</c>）。</summary>
    public required IReadOnlyList<DeriveSkip> Blocked { get; init; }

    /// <summary>本轮消耗的 exe 扫描次数。缓存命中不计 —— 跨轮复用的效果就看它。</summary>
    public int BudgetUsed { get; init; }

    /// <summary>本轮预算上限（按条数算）。<see cref="BudgetUsed"/> 贴近它说明该轮吃紧了。</summary>
    public int BudgetLimit { get; init; }
}

/// <summary>
/// pending 的确定性推导。**移植 <c>tools/derive_rules.ps1</c> 的主循环**。
///
/// 按证据强度从强到弱（**顺序不能调换**，先命中的就是结论）：
///
///   P1（免 IO）→ 卸载项 → AppX →〔体积闸门〕→ P2（exe + 递归）→〔跨安装区同构〕→ 路径词 → 快捷方式 → 布局杂项
///
/// 体积闸门（<see cref="ExeProbeMaxGB"/>）只挡 exe 与快捷方式两层：超过 30 GB 的待复核目录
/// 不扫 exe、不预热子树，零 IO 的层照跑。见 <see cref="ExeProbeMaxBytes"/> 的理由。
///
/// 跨安装区同构（<see cref="RuleCrossArch"/>）夹在 P2 后面、而且只在 P2「判不出来」时才试：
/// 它去另一个安装区找结构一致的目录，**把那个目录的推导结论整条搬过来**（<see cref="DerivePeer"/>）。
/// 不能早跑 —— `PF\Tencent`（QQ / Weixin / QQMusic）在另一个安装区下也有一份结构完全一致的，
/// 早跑等于让一侧的结论去覆盖另一侧的容器判定。
///
/// 分层标识写进 <see cref="DeriveCandidate.Rule"/> 的格式是 <c>族/判据</c>
/// （如 <c>卸载项/精确</c>、<c>容器/多产品</c>），**不带序号** —— 序号会把「这一层是什么」
/// 和「它排第几」绑在一起，任何一层增删都要重编全部标识，而 note 已经持久化到库里改不掉。
///
/// 除 P1 外都依赖证据索引（<see cref="EvidenceIndex"/>）—— 没有索引时一条都不跑，
/// 全部落进 skipped 报「没有可用证据」。形态公理那类固定路径知识已搬进指纹库的 <c>entries</c>，
/// 在 <see cref="AppMap.Match"/> 阶段就给出归属，压根进不到这里
/// （见 <c>docs/SPEC-derive-layering.md</c> §4）。
///
/// ⚠️ 关键语义：卸载项 / exe / 快捷方式 / 容器 各自的「拦下原因」（厂商共用根 / exe 证据太弱 /
/// 容器门禁）**不是硬停** —— 它们只让当前这一层不产候选，后面的层照常跑。只有全部失手，
/// 才把最靠前的那条原因写进 skipped（没有原因就写「没有可用证据」）。
/// 例外是 AppX 的「无友好名判为组件」，那是唯一会硬停的。
/// </summary>
public static class Deriver
{
    /// <summary>
    /// 待复核目录超过这个体积就不做 exe 探测（2026-12-08 用户定）。
    ///
    /// <para>
    /// **为什么按体积而不是文件数**：体积是 pending 行上现成的字段（<see cref="PendingItem.Alloc"/>），
    /// 不用额外 IO；而「慢」跟体积高度相关 —— 目录越大，子目录越多，3 层预热要扫的目录也越多。
    /// 实测 F 盘 8 条待复核里 5 条超过 30 GB（Games 2203 GB / Download 212 GB / Courses 88 GB /
    /// Backup 73 GB / Photos 64 GB），一次扫描的 pending/derive 要 63 秒，几乎全花在这几条上；
    /// 同一份数据在磁盘缓存热的时候只要 1.6 秒 —— 慢的是 IO，不是判定。
    /// </para>
    ///
    /// <para>
    /// **放弃的只有 exe 层（P2）和快捷方式层的容器门禁**，零 IO 的层照跑：卸载项 / AppX / 指纹 /
    /// 数据目录 / 路径词 / 布局目录。所以大目录不是「不判」，而是「只用不读盘的证据判」。
    /// </para>
    ///
    /// <para>
    /// 这些目录本来就判不出能自动落盘的结论：F:\Games 的 wide 候选只有 76 分，
    /// 离 <see cref="Panz.Core.Store.AutoClassify.WideMinConfidence"/> 的 90 差 14 分，
    /// 扫一遍也照样留待复核。花 60 秒换一条不会落盘的候选，不划算。
    /// </para>
    /// </summary>
    public const int ExeProbeMaxGB = 30;

    /// <summary>
    /// <see cref="ExeProbeMaxGB"/> 的字节形式。判据统一用这个常量，别在调用处各写一份乘法。
    /// </summary>
    public const long ExeProbeMaxBytes = ExeProbeMaxGB * 1024L * 1024 * 1024;

    /// <summary>
    /// 非当前登录用户的目录整棵归到这个主体下。
    ///
    /// 起名带上「公共」是因为 `Public` 也算在这里（它不是「别人」，但同样不属于当前用户）。
    /// 不带「数据仓」三个字是刻意的：类别那一列已经写着「数据仓」，主体名再重复一遍读着别扭。
    ///
    /// <c>internal</c> 而不是 <c>private</c>：<see cref="Panz.Core.Store.AutoClassify"/> 的
    /// `SeedOtherUserHomes` 要把同一批目录**提前写成规则**，两处必须是同一个名字 —— 各写一份
    /// 字面量迟早会分叉（那一天的表现是同一个目录在规则视图和面板视图上叫两个名字）。
    /// </summary>
    internal const string OtherUserApp = "其他或公共用户数据";

    /// <summary>
    /// 其他用户目录的类别。**字面量**（没有从 <see cref="AppMapSeed.DefaultCategories"/> 取常量）——
    /// 和 <see cref="CategoryTable"/> 里那 10 个类别名同一个做法。类别改名时这里要一起改，
    /// `CategoryTable` 注释里「内置类别必须逐字对齐」那条同样适用。
    /// </summary>
    internal const string DataVaultCategory = "数据仓";

    /// <summary>不传证据索引：六层全部跳过，每条 pending 都报「没有可用证据」。只给离线工具用。</summary>
    public static DeriveResult Run(IReadOnlyList<PendingItem> pending, int minSizeMB = 1)
        => Run(pending, null, null, null, minSizeMB);

    /// <param name="cache">
    /// 跨轮共享的判定缓存。**同一会话必须传同一个实例** —— 否则每轮新开一份，
    /// 上一轮扫过的子目录（= 这一轮要判的目录）要重新扫、重新扣预算。
    /// 规则 / 证据变了要换新实例。见 <see cref="DeriveCache"/>。
    /// </param>
    public static DeriveResult Run(
        IReadOnlyList<PendingItem> pending,
        AppMap? map,
        ExistingAppMatcher? matcher,
        EvidenceIndex? evidence,
        int minSizeMB = 1,
        DeriveCache? cache = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? dirTree = null)
    {
        var categories = map?.Categories ?? [];
        var raw = new List<DeriveCandidate>();
        var skipped = new List<DeriveSkip>();
        // 预算**每轮新建**，缓存跨轮 —— 两者生命周期不同，别合并（见 DeriveCache 注释）。
        // 上限跟条数走：固定 200 在 AppData 那种数据目录扎堆的轮次里会不够，
        // 排在后面的条目会静默拿不到候选。见 ExeScanBudget.PerItem。
        var budget = ExeScanBudget.ForPending(pending.Count);

        var hasEvidence = evidence is not null && matcher is not null && map is not null;

        // 当前登录用户的目录名，**每轮算一次**。`LocalUserName` 要读 %USERPROFILE%，
        // 放在逐条循环里就是每个 pending 项一次系统调用。用它判「其他用户目录」。
        var localUser = Panz.Core.Rules.Fingerprint.PathCanon.LocalUserName();

        // 「这个目录是不是独立产品」的唯一判定入口，一次推导内共享缓存。
        // 容器判据和 exe 层判同一个子目录时只算一次 —— 尤其是 exe 层要扫盘，
        // 重复算就是白扫（Tencent\QQMusic 那类目录以前被判两次、结论还相反）。
        var probe = hasEvidence
            ? new ProductProbe(evidence!.LocExact, evidence.AppxByLoc, map!, budget, cache,
                locGroup: evidence.LocGroup)
            : null;

        // 预热这批目录的 exe 元数据：首次扫一个新卷时 pending 能到 51 条，
        // 串行扫 exe 实测吃掉 16.4 秒（2026-11-15 日志），并行 6 路压到 3 秒内。
        //
        // 深度 3 层，但**按目录分别缓存**（`ExeScanner.ScanPerDirectory`）：根目录那份只含
        // 本层 exe，子目录各存各的。2026-11-16 曾因为「三层汇总进根键」把 `D:\Portable`
        // 判成 Sysinternals autoruns，当时是把深度压到 1 压住症状，2026-11-19 才修根因。
        //
        // 消费者只有 P2 的 ③（`ProductProbe.MetadataCached`）。P1/P2 的 ② 传
        // `allowExe: false`，2026-11-19 起完全不看缓存 —— 别照旧注释以为预热能让 ② 认出产品。
        //
        // ⚠️ 只并行这一步。下面六层判定、候选产出顺序、闸门里的 seen 去重全部保持串行 ——
        // 候选顺序会影响闸门的先到先得，并行化那一层等于换结论，不做。
        if (probe is not null && pending.Count > 1)
        {
            var degree = Math.Min(Environment.ProcessorCount, 6);
            System.Threading.Tasks.Parallel.ForEach(
                pending,
                new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = degree },
                it =>
                {
                    // 超过体积闸门的不预热：P2 也不会扫它（见 <see cref="ExeProbeMaxBytes"/>）。
                    // 预热是这条路径上最大的一笔 IO —— 3 层、每条最多 256 个目录，
                    // 冷缓存下几百个目录就是几十秒。
                    if (it.Alloc > ExeProbeMaxBytes) return;

                    var p = it.Path.ToLowerInvariant().TrimEnd('\\');
                    if (p.Length > 0)
                        probe.Prefetch(p);
                });
        }

        foreach (var item in pending)
        {
            var path = item.Path.ToLowerInvariant().TrimEnd('\\');
            if (path.Length == 0)
                continue;

            if (item.Alloc / (1024.0 * 1024.0) < minSizeMB)
            {
                skipped.Add(new DeriveSkip(path, $"小于 MinMB（{item.Alloc / 1048576.0:F1} MB）"));
                continue;
            }

            var p1Blocked = string.Empty;
            var uninstallBlocked = string.Empty;
            var exeBlocked = string.Empty;
            var shortcutBlocked = string.Empty;
            var dataDirBlocked = string.Empty;

            // ---- 其他用户的主目录：整棵归一个主体，不往下判 ----
            // 放在最前面，连数据目录层都不跑。理由：别人的 `xwechat_files` 判成「微信」，
            // 只是把一个跟当前用户无关的体积记到他可能根本没装的软件头上。
            //
            // 为什么不用指纹规则：`PathCanon.For` 把 `users\<任何非保留名>` 一律换成 `<user>`，
            // 规则层区分不了当前用户和别的用户（2026-12-03 查证）。只能在代码里判。
            //
            // 为什么判 app 而不是 nonapp：nonapp 进「杂项」桶，读到的是「这堆是垃圾」；
            // 判主体「其他或公共用户数据」才说清「这是别人的东西，占着你的盘」。
            //
            // 包含 `Default` / `Public`：它们不是「别人」，但同样不属于当前用户，归这里
            // 比散在「系统组件」「未归类」里更能回答「这块是谁占的」。`All Users` /
            // `Default User` 是 junction，扫描器本来就不跟进（本机实测不在 dirs 里）。
            if (IsOtherUserHome(path, localUser, out var otherUser))
            {
                raw.Add(new DeriveCandidate(
                    Path: path,
                    Pattern: string.Empty,
                    Sample: string.Empty,
                    Kind: "app",
                    App: OtherUserApp,
                    Category: DataVaultCategory,
                    CatInferred: false,
                    NameReview: false,
                    Confidence: Confidence.OtherUserData,
                    Rule: "主体/其他用户目录",
                    Evidence: $"users\\{otherUser} 不是当前登录用户（{localUser}），整棵不细判",
                    Note: $"自动推导 · 其他用户：{otherUser} 不是当前登录用户，整棵归「{OtherUserApp}」。"
                        + "多用户机器上这些目录的子目录数量很大，逐个判会吃掉 exe 扫描预算、"
                        + "拖慢当前用户的归类，而结论对一个不属于他的目录也没有意义。",
                    Alloc: item.Alloc));
                continue;
            }

            // 直接子目录只枚举一次：P2 的容器自查、快捷方式层的门禁共用。
            // **优先查库里的目录树**（dirTree），没有才扫盘 —— 扫描 / 重算时树是全的，
            // 这一步就能零 IO；只有 derive 拿不到树时才退化成实时枚举。
            // 以前无条件 Directory.EnumerateDirectories，等于在自称「免 IO」的 P1 前面
            // 给每条候选插了一次磁盘枚举。
            var kids = KidsOf(path, dirTree);

            // ---- 数据目录层：聊天软件的纯数据目录（零 IO，排在最前）----
            // `xwechat_files` / `Tencent Files` 这类目录可以建在任意盘任意位置，路径指纹覆盖不到，
            // 而它们动辄几十万文件 —— 走 exe 探测要几十秒（实测 D 盘 23.7 秒全耗在这）。
            // 名字 + 子树形态一眼能认，命中即结束。
            if (RuleDataDir.TryResolve(path, item.Alloc, kids, out var dataDirReason) is { } dataDirHit)
            {
                raw.Add(dataDirHit);
                continue;
            }
            if (dataDirReason.Length > 0)
                dataDirBlocked = dataDirReason;

            // ---- 排除名单：这些名字不猜 ----
            // 有些目录名推导注定猜错：`My Games` / `Saved Games` 里一层一款游戏，靠子目录 exe
            // 猜只会把整棵归给恰好先命中的那款，还连带把其它游戏的存档也算进去。宁可留无主 ——
            // 无主在报表里是「未归类」，用户知道这里没判过；判错了却长得像「归到某款游戏」，
            // 用户会照着删。
            //
            // **必须排在 RuleDataDir 之后。** 那层认的是 `xwechat_files` / `Tencent Files`
            // 这类已知软件数据目录（名字 + 子树形态，零 IO）。反过来的话
            // `Downloads\xwechat_files` 会先被排除名单挡掉，微信几十 GB 变无主。
            if (IsExcluded(path))
            {
                skipped.Add(new DeriveSkip(
                    path, "路径在排除名单里（traits.excludePaths），不猜归属，留待复核"));
                continue;
            }

            // ---- P1：免 IO 阶段 ----
            //
            // 只做两件现有层没有的事：安装区根精确命中 → wide、子目录汇总。
            // 自身已经是产品的目录它不碰（命名交给卸载项层），子目录判不出产品它也不碰
            // （交给 P2 看 exe）。所以放在最前面不会抢走后面几层的活。
            if (hasEvidence)
            {
                var hit = P1Resolver.TryResolve(
                    path, item.Alloc, map!, probe!, dirTree, out var p1Reason, out var p1WideBlocked);
                if (hit is not null) { raw.Add(hit); continue; }

                if (p1WideBlocked)
                {
                    // P1 的子目录汇总**判成了 wide**，只是这一层不允许判容器（数据目录名 /
                    // 层数太深）。结论已经定了：再让 P2 递归重判一遍也是同一个 wide，
                    // 代价是把整棵子树的 exe 全扫一遍（2026-11-26 用户定）。
                    skipped.Add(new DeriveSkip(path, "P1：" + p1Reason));
                    continue;
                }

                if (p1Reason.Length > 0) p1Blocked = p1Reason;
            }

            // ---- 卸载项层 ----
            if (hasEvidence)
            {
                var hit = RuleUninstall.TryResolve(path, item.Alloc, evidence!, matcher!, map!, out var reason);
                if (hit is not null) { raw.Add(hit); continue; }
                if (reason.Length > 0) uninstallBlocked = reason;
            }

            // ---- AppX 层 ----
            if (hasEvidence)
            {
                var hit = RuleAppx.TryResolve(path, item.Alloc, evidence!, matcher!, map!, out var skipReason);
                if (hit is not null) { raw.Add(hit); continue; }
                if (skipReason.Length > 0)
                {
                    // 「无友好名判为组件」是唯一会硬停的：它明确不是应用，后面几级都不该再试
                    skipped.Add(new DeriveSkip(path, skipReason));
                    continue;
                }
            }

            // ---- 体积闸门：超过 30 GB 不做 exe 探测（见 <see cref="ExeProbeMaxBytes"/>）----
            // 位置在零 IO 层（数据目录 / P1 / 卸载项 / AppX）之后、P2 之前 ——
            // 到这里还没结论，再往下就是读盘的 exe 扫描和子树递归。
            // 只挡 exe 与快捷方式两层；后面的路径词 / 布局目录是纯字符串判断，照跑。
            var tooBigForExe = item.Alloc > ExeProbeMaxBytes;

            // ---- P2：exe 阶段（替代原 exe 层）----
            //
            // 只看**本层直接子 exe**，没有才递归子目录；同层多个产品族 → 直接待定，
            // 不再挑主导产品判应用（那种目录多半是安装缓存/共享目录，猜就是替用户瞎猜）。
            if (hasEvidence && !tooBigForExe)
            {
                var hit = P2Resolver.TryResolve(path, item.Alloc, map!, matcher!, probe!, dirTree,
                    out var p2Stop, out var p2MultiProduct, out var p2Reason);

                if (hit is not null) { raw.Add(hit); continue; }

                if (p2Stop)
                {
                    // P2 说「多产品 / 混装」时到此为止 —— 那是容器结论，不能再让谁去命名它。
                    // 但 P2 只是「本层和子目录都没有可用 exe 证据」时（multiProduct = false），
                    // 允许最后一条证据型兜底再试一次：安装位置记在另一个安装区、且两侧子目录
                    // 结构一致（PF\CCBComponents ↔ PF (x86)\CCBComponents\Detector）。
                    //
                    // 顺序很关键：这条兜底拿的是一条**子集**卸载项去命名整棵子树。
                    // PF\Tencent（QQ / Weixin / QQMusic）在 PF (x86) 下也有一份结构完全一致的，
                    // 早跑就会把整个 Tencent 判成 QQ。放 P2 之后就碰不到这种目录了。
                    if (!p2MultiProduct)
                    {
                        var arch = RuleCrossArch.TryResolve(
                            path, item.Alloc, evidence!, dirTree,
                            peer => DerivePeer(peer, item.Alloc, evidence!, matcher!, map!, probe!, dirTree),
                            out _);
                        if (arch is not null) { raw.Add(arch); continue; }
                    }

                    // 「定了待定」：不能再让兜底层把它猜成别的东西
                    skipped.Add(new DeriveSkip(path, "P2：" + p2Reason));
                    continue;
                }

                if (p2Reason.Length > 0) exeBlocked = p2Reason;
            }
            else if (tooBigForExe && hasEvidence)
            {
                // 写进 skipped 的原因。别用「没有可用证据」—— 那会让人以为判过了、只是证据弱，
                // 实际是这条根本没扫（下次想查「为什么 F:\Games 没有候选」时要能一眼看到）。
                // 带 hasEvidence 是因为没证据索引时本来就一层都不跑，那种情况的真实原因是
                // 「没有可用证据」，不该被体积原因盖掉。
                exeBlocked = $"目录 {item.Alloc / 1073741824.0:F1} GB，超过 {ExeProbeMaxGB} GB，"
                    + "不做 exe 探测（零 IO 的层已跑过）";
            }

            // ---- 路径词层：目录名 → 既有应用 ----
            // 只认**键完全相等**或**别名命中**，不做相似度：
            // 'c:\programdata\microsoft' 与 "Microsoft Store" 的相似度能到 0.9，一用相似度就把系统目录判成商店。
            if (hasEvidence)
            {
                var segments = path.Split('\\');
                var resolved = false;

                for (var i = segments.Length - 1; i >= 1; i--)
                {
                    var segmentKey = NameKey.Normalize(segments[i]);
                    if (segmentKey.Length == 0)
                        continue;

                    if (!matcher!.TryGetByKey(segmentKey, out var app)
                        && !matcher.TryGetAliasTarget(segmentKey, out app))
                        continue;

                    var (category, inferred) = CategoryResolver.Resolve(
                        categories, app, string.Empty, path, map?.CategoryOfApp(app));

                    raw.Add(new DeriveCandidate(
                        Path: path, Pattern: string.Empty, Sample: string.Empty,
                        Kind: "app", App: app, Category: category,
                        CatInferred: inferred, NameReview: false, Confidence: 72,
                        Rule: "路径词/同名应用",
                        Evidence: $"路径段「{segments[i]}」= 既有应用「{app}」",
                        Note: $"自动推导 · 路径词：路径段「{segments[i]}」与既有应用同名，归并到该应用。",
                        Alloc: item.Alloc));

                    resolved = true;
                    break;
                }

                if (resolved)
                    continue;
            }

            // ---- 快捷方式层 ----
            // 也要挡体积闸门：它的容器门禁会调 ContainerCheck.LooksContainer，
            // 子目录 ≤4 时那一步会真的扫 exe（见 ProductProbe.ExeProbeMaxKids）。
            if (hasEvidence && !tooBigForExe)
            {
                var hit = RuleShortcut.TryResolve(path, item.Alloc, kids, evidence!, matcher!, map!, probe!, out var reason);
                if (hit is not null) { raw.Add(hit); continue; }
                if (reason.Length > 0) shortcutBlocked = reason;
            }

            // ---- 布局目录：判不成产品就归杂项 ----
            // 版本号 / 架构名 / bin 类目录是产品内部的排布层（`Windows Kits\10\bin`、
            // `…\10.0.26100.0\x64`）。它们回答不了「这棵子树属于谁」——
            // 内容是一堆带不同产品名的工具，判容器会把上一层也一路带成容器。
            // 所以走到这里（前面所有层都没给出答案）就整棵封闭成杂项，不再问人。
            // 放在最后一层：能在别的层判出产品的（比如目录里就有主 exe），前面早就 continue 了。
            if (ContainerCheck.IsLayoutLeaf(LeafOf(path)))
            {
                raw.Add(new DeriveCandidate(
                    Path: path,
                    Pattern: string.Empty,
                    Sample: string.Empty,
                    Kind: "nonapp",
                    App: string.Empty,
                    Category: string.Empty,
                    CatInferred: false,
                    NameReview: false,
                    Confidence: 80,
                    Rule: "非应用/布局目录",
                    Evidence: "目录名是版本号 / 架构名 / bin 这类排布层，内容不成产品",
                    Note: "自动推导 · 非应用：版本号 / 架构名 / bin 这类布局目录，内容是工具堆，不成产品。",
                    Alloc: item.Alloc));
                continue;
            }

            // 全部失手：报最靠前的那条原因，没有就「没有可用证据」
            var why = uninstallBlocked.Length > 0 ? uninstallBlocked
                : exeBlocked.Length > 0 ? exeBlocked
                : shortcutBlocked.Length > 0 ? "快捷方式层已拦下：" + shortcutBlocked
                : p1Blocked.Length > 0 ? "P1：" + p1Blocked
                : dataDirBlocked.Length > 0 ? "数据目录层：" + dataDirBlocked
                : "没有可用证据";

            skipped.Add(new DeriveSkip(path, why));
        }

        // 包根的键统一改写成通配（见 <see cref="WithAppxPattern"/>）。放在闸门**之前**、并且
        // 在 map 为 null 的出口**之上**：闸门要判最终形状（作用域、会不会反向吞掉精确规则），
        // 而离线工具（不带 appmap）跑出来的候选集也得跟线上一个样子。
        for (var i = 0; i < raw.Count; i++)
            raw[i] = WithAppxPattern(raw[i]);

        // ---- 闸门：候选是"猜"的，落盘前必须过一遍合法性 ----
        if (map is null)
            return new DeriveResult { Candidates = raw, Skipped = skipped, Blocked = [], BudgetUsed = budget.Used, BudgetLimit = budget.Max };

        var approved = new List<DeriveCandidate>();
        var rejected = new List<DeriveSkip>();
        var seen = new List<string>();

        foreach (var candidate in raw)
        {
            var issues = CandidateGate.Check(candidate, map, seen);
            if (candidate.Path.Length > 0)
                seen.Add(candidate.Path);

            var errors = issues.Where(i => i.Severity == "error").ToArray();
            if (errors.Length == 0)
            {
                approved.Add(candidate);
                continue;
            }

            // 通配候选没有 Path，报样本目录 —— 否则拦下的日志里只有一串没头没尾的错误码
            rejected.Add(new DeriveSkip(candidate.Path.Length > 0 ? candidate.Path : candidate.Sample,
                string.Join("；", errors.Select(e => $"{e.Code}: {e.Message}"))));
        }

        // 一轮推导的收支：候选几条、放行几条、闸门拦下几条。排查「明明推出来了却没落盘」时
        // 先看这一行 —— 拦下的原因只有这里能看到（Blocked 不进 pending 的 note）。
        Panz.Core.Diagnostics.ErrorLog.Note("derive",
            $"pending {pending.Count} → 候选 {raw.Count} / 放行 {approved.Count} / 拦下 {rejected.Count}"
            + $" / 跳过 {skipped.Count} / 预算 {budget.Used}/{budget.Max}");
        foreach (var rej in rejected.Take(5))
            Panz.Core.Diagnostics.ErrorLog.Note("derive-reject", $"{rej.Path}：{rej.Reason}");
        foreach (var acc in approved.Take(12))
            Panz.Core.Diagnostics.ErrorLog.Note("derive-accept",
                // 通配候选没有 Path，打 Pattern —— 否则日志里全是空箭头，看不出落的是什么键
                $"{(acc.Path.Length > 0 ? acc.Path : acc.Pattern)} → {acc.Kind}/{acc.App}/{acc.Category}（{acc.Rule}）");

        return new DeriveResult { Candidates = approved, Skipped = skipped, Blocked = rejected, BudgetUsed = budget.Used, BudgetLimit = budget.Max };
    }

    /// <summary>
    /// 包根的规则键必须写成通配 —— **这跟「能不能解析出友好名」是两件事**。
    ///
    /// 2026-11-27 用户报：别的电脑上 7 条 <c>WindowsApps\Microsoft.WindowsAppRuntime.*</c>
    /// 被自动归档成精确路径。链路是：<see cref="Panz.Core.Evidence.AppxReader"/> 的
    /// <c>FrameworkRx</c> 把 <c>windowsappruntime</c> / <c>vclibs</c> / <c>ui.xaml</c> 这类框架包
    /// 排除在索引外 → AppX 层查不到 <c>AppxByPkg</c> → <c>displayName</c> 空 →
    /// <c>confidence = 0</c> → 整条候选退掉，**连上面刚拼好的 pattern 一起丢了**。
    /// 落到 exe 层，名字从 ProductName 来（「Windows App SDK」），键却是精确路径 ——
    /// 包里带着版本号，更新一次规则就失效，同一个包又落回待复核。
    ///
    /// 形态不参与判定：目录名带版本这件事与判成主体 / 容器 / 杂项无关。
    /// 只收 WindowsApps 根（跟闸门 <c>E_PATTERN_UNSCOPED</c> 同一口径）—— 别的盘上也有叫
    /// <c>WindowsApps</c> 的目录，给它们生成 pattern 会被闸门整条打回，还不如退回精确路径、
    /// 至少落得下一条规则。
    /// </summary>
    private static DeriveCandidate WithAppxPattern(DeriveCandidate c)
    {
        if (c.Pattern.Length > 0 || c.Path.Length == 0)
            return c;

        var pattern = Panz.Core.Rules.AppxKey.PatternOf(c.Path);
        if (pattern.Length == 0
            || !pattern.StartsWith(RuleAppx.AllowedPatternPrefixes[0], StringComparison.Ordinal))
            return c;

        // 形状对齐 AppX 层产出的候选：Path 空、样本目录在 Sample
        // （<see cref="Panz.Core.Store.PendingBuilder"/> 用 Sample 当键，cand_pattern 取 Pattern）。
        return c with { Path = string.Empty, Pattern = pattern, Sample = c.Path };
    }

    private static string LeafOf(string path)
    {
        var i = path.LastIndexOf('\\');
        return i < 0 ? path : path[(i + 1)..];
    }

    /// <summary>
    /// 这条路径是不是「别的用户」的主目录 —— <c>c:\users\&lt;name&gt;</c>，恰好两层，
    /// 且 name 不是当前登录用户。
    ///
    /// **不排除 `Default` / `Public`**：它们不是「别人」，但同样不属于当前用户，归到
    /// 「其他或公共用户数据」比散在「系统组件」「未归类」里更能回答「这块是谁占的」。
    /// `All Users` / `Default User` 是 junction，扫描器本来就不跟进（本机实测不在 dirs 里），
    /// 走不到这里。
    ///
    /// 为什么不复用 <see cref="PathCanon"/>：它把用户名抹成 `<user>`，正是为了让规则跨机器
    /// 复用；这里要的恰恰是「名字是不是我」。两个相反的诉求，复用不了。
    /// </summary>
    private static bool IsOtherUserHome(string path, string localUser, out string userName)
    {
        userName = string.Empty;

        // 拿不到当前用户名就不判 —— 否则会把当前用户自己的目录也归成「其他用户」。
        if (localUser.Length == 0)
            return false;

        // path 在循环开头统一处理过：小写、去尾反斜杠、带盘符（c:\users\alice）
        var i = path.IndexOf('\\');
        if (i < 0)
            return false;

        var tail = path[(i + 1)..];
        if (!tail.StartsWith("users\\", StringComparison.Ordinal))
            return false;

        var name = tail[6..];
        if (name.Length == 0 || name.Contains('\\'))
            return false;

        if (string.Equals(name, localUser, StringComparison.OrdinalIgnoreCase))
            return false;

        userName = name;
        return true;
    }

    /// <summary>
    /// 路径命中排除名单 —— 推导放弃判断，这个目录留在待复核里保持「未判」，等人自己定。
    ///
    /// 粒度是**整条路径**：`PathCanon` 规范化后**精确相等**，不是前缀。
    /// 所以 `users\&lt;user&gt;\documents` 只排除 Documents 本身，不碰
    /// `Program Files\X\documents` 这种同名的产品目录。
    ///
    /// 语义是**放弃判断**，不是「判定为杂项」：不产生任何候选，报表里落「未归类」，
    /// 目录本身仍进待复核（`PendingBuilder` 对 PendingScan 的清单无条件 `rows.Add`，
    /// 候选为 null 时四字段为空）。和 `nonapp` 的差别就在报表 —— nonapp 是
    /// 「我确定这是杂七杂八」进杂项桶，这里是「我不下判断」。
    ///
    /// **为什么需要这条**：`Documents` 底下随便躺一个 exe（绿色小工具、游戏启动器），
    /// exe 层就会把它当产品，把整个 Documents 判成那个东西 —— 连带微信几十 GB 一起归错。
    /// 排除之后它在待复核里等人判成容器，子目录才浮上来各自归位。
    ///
    /// ⚠️ 只放「这一层整体不该被猜」的路径，不要放单个产品目录 —— 那等于主动丢掉
    /// 一个本来能判对的归属。也**不要恢复名字级匹配**（曾经有过 `excludeLeafKeys`，
    /// 2026-12-03 当天删）：`My Games` 这种名字在 `Program Files\<厂商>\`、`D:\Games\`
    /// 下面都有，一次排除就是整棵丢归属。
    /// </summary>
    private static bool IsExcluded(string path)
    {
        var paths = Fingerprint.Fingerprints.SharedTraits.ExcludePaths;
        if (paths.Count == 0)
            return false;

        var canon = Panz.Core.Rules.Fingerprint.PathCanon.For(path);
        if (canon.Length == 0)
            return false;

        foreach (var candidate in paths)
            if (string.Equals(candidate, canon, StringComparison.Ordinal))
                return true;

        return false;
    }

    /// <summary>
    /// 对「另一个安装区里的同构目录」跑一遍前置层，把它的结论当本目录的结论用
    /// （<see cref="RuleCrossArch"/> 的唯一入口，2026-11-26）。
    ///
    /// **故意不调用 <see cref="RuleCrossArch"/> 本身**：两个安装区互相调用会成环。
    /// 也**不到快捷方式 / 布局杂项**：这条兜底要的是对侧有硬结论（数据目录 / 安装区根 /
    /// 卸载项 / AppX / exe），对侧只靠快捷方式名或「布局目录 → 杂项」判出来的东西搬过来，
    /// 只是把一条低分结论复制一份。
    ///
    /// 占用（alloc）用本目录的：这里只借对侧的归属，不借它的体积。
    /// </summary>
    private static DeriveCandidate? DerivePeer(
        string peerPath,
        long alloc,
        EvidenceIndex evidence,
        ExistingAppMatcher matcher,
        AppMap map,
        ProductProbe probe,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? tree)
    {
        var path = peerPath.ToLowerInvariant().TrimEnd('\\');
        if (path.Length == 0)
            return null;

        var kids = KidsOf(path, tree);

        if (RuleDataDir.TryResolve(path, alloc, kids, out _) is { } dataDir)
            return dataDir;

        if (P1Resolver.TryResolve(path, alloc, map, probe, tree, out _) is { } p1)
            return p1;

        if (RuleUninstall.TryResolve(path, alloc, evidence, matcher, map, out _) is { } uninstall)
            return uninstall;

        if (RuleAppx.TryResolve(path, alloc, evidence, matcher, map, out _) is { } appx)
            return appx;

        if (P2Resolver.TryResolve(path, alloc, map, matcher, probe, tree,
                out _, out _, out _) is { } p2)
            return p2;

        return null;
    }

    /// <summary>子目录：优先查目录树（零 IO），树里没有这一层才实时枚举。</summary>
    private static IReadOnlyList<string> KidsOf(
        string path,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? tree)
    {
        if (tree is not null && tree.TryGetValue(Panz.Core.Store.Store.TreeKey(path), out var kids))
            return kids;

        return EnumerateKids(path);
    }

    private static IReadOnlyList<string> EnumerateKids(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path).ToArray();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return [];
        }
    }
}
