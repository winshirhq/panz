using Panz.Core.Rules.Fingerprint;

namespace Panz.Core.Rules.Derive;

/// <summary>
/// 容器判据。**移植 <c>lib/Dw.Rules.ps1</c> 的
/// <c>Test-DwInstallCacheLeaf</c> / <c>Test-DwContainerRoot</c> / <c>Get-DwKidProducts</c> / <c>Test-DwLooksContainer</c>**。
///
/// 为什么需要：exe 版本资源只能证明「这个目录里有谁的 exe」，**不能证明「这个目录属于谁」**。
/// <c>ProgramData\Package Cache</c> 里躺着几十个厂商的 msi，
/// <c>InstallShield Installation Information</c> 里是各家的卸载程序 ——
/// 照 exe 证据建规则，会把安装缓存判成某个应用，并把整棵子树封死。
///
/// **两份名单已搬到指纹库的 `traits` 段**（2026-11-04，`SPEC-derive-layering.md` §3）：
/// <c>cacheLeafKeys</c> 与 <c>installAreas</c>。原先硬编码在这里的路径常量全部删除 ——
/// 一条判据只有一个出处。名单为空时（没启用指纹库）本类退化成「什么都不认」，不会崩。
///
/// 第三份 `containerRoots` 也删了，但理由不同（不是搬走，是**它在新架构下永远用不上**）：
/// 那 5 条路径在指纹库里也是 wide 条目，命中后不进 pending，根本走不到这里。
///
/// ⚠️ **判 wide 要严，不要当成「保守的兜底」**（2026-11-26 用户定）。wide 不会写错数字，
/// 但会把整棵子树摊到待复核 —— 而自动归档只覆盖其中靠卸载项 / AppX 强证据的一小部分，
/// 剩下的要人一条条点。判错一条 wide 可能带回几十条待复核，代价落在人工上，比判错 app 还重。
/// 所以这里的每一道反向守卫（数据目录名 / 日期目录 / 层数范围 / 布局目录）都是**必须留着**的，
/// 不是可有可无的保险。完整口径见 `SPEC-firstscan-autoclassify.md` §FR-1 的 wide 警告。
/// </summary>
public static class ContainerCheck
{
    /// <summary>目录名像不像安装缓存。<b>只在安装区内生效</b> —— 用户盘上的 Download / Temp 是真内容目录，
    /// 不该被这条挡掉。</summary>
    public static bool IsInstallCacheLeaf(string path, FingerprintTraits traits)
    {
        if (path.Length == 0 || traits.CacheLeafKeys.Count == 0)
            return false;

        if (!IsInstallArea(path, traits))
            return false;

        var leaf = path.Split('\\')[^1];
        if (leaf.Length == 0)
            return false;

        var key = NameKey.Normalize(leaf);
        if (key.Length == 0)
            return false;

        foreach (var candidate in traits.CacheLeafKeys)
            if (string.Equals(candidate, key, StringComparison.Ordinal))
                return true;

        return false;
    }

    /// <summary>
    /// 是否落在安装区（Program Files / ProgramData / WindowsApps / Packages）。
    ///
    /// ⚠️ **前缀匹配**，不是精确等于 —— 判的是「这个路径**位于**某个安装区内」，
    /// 所以 <c>C:\ProgramData\Package Cache</c> 也命中 <c>programdata</c>。
    /// 用精确匹配会让 exe 层的缓存判断整个失效（`SPEC-path-fingerprint.md` §2.1）。
    /// </summary>
    public static bool IsInstallArea(string path, FingerprintTraits traits)
    {
        if (path.Length == 0 || traits.InstallAreas.Count == 0)
            return false;

        var canonical = PathCanon.For(path);
        if (canonical.Length == 0)
            return false;

        foreach (var area in traits.InstallAreas)
            if (PathCanon.IsUnder(canonical, area))
                return true;

        return false;
    }

    /// <summary>
    /// 直接子目录里，哪些是独立产品。
    ///
    /// 判定统一走 <see cref="ProductProbe"/>（卸载项 → 指纹 → exe 三级），
    /// 不再自己查表 —— 原先这里只看卸载项和 AppX，看不见 exe 证据，
    /// 于是「卸载项没登记但确实是产品」的子目录（<c>Tencent\QQMusic</c>）被判成非产品。
    ///
    /// <paramref name="allowExe"/> 由调用方按子目录数量决定，见 <see cref="ProductProbe.ExeProbeMaxKids"/>。
    /// </summary>
    public static IReadOnlyList<ProductHit> KidProducts(
        IReadOnlyList<string> kids,
        ProductProbe probe,
        bool allowExe)
    {
        var hits = new List<ProductHit>(kids.Count);

        foreach (var kid in kids)
            if (probe.Probe(kid, allowExe) is { } hit)
                hits.Add(hit);

        return hits;
    }

    /// <summary>
    /// 这层该不该当作容器拆开。
    ///
    /// 共同前提：**自身不是独立产品**。自己就是应用的话，不管子目录是什么都不拆
    /// （<c>C:\Program Files\NVIDIA Corporation</c> 的 InstallLocation 指向它自己）。
    ///
    /// 判据按「子目录各自的产品」算，**不同产品族 ≥2 就拆**：
    ///
    ///   · **唯一子目录，且它是产品** → 壳，拆。典型 <c>DAUM\PotPlayer</c>、
    ///     <c>Tencent\QQMusic</c>（x86 那层：Tencent → QQMusic）。
    ///     必须真的是这层只有一个子目录（2026-11-26 收紧）：有兄弟目录就不判，
    ///     哪怕兄弟全都判不出 —— <c>PF\CCBComponents</c> 四个子目录只认得出 Detector，
    ///     那种交给跨区同构层（取对侧同名目录的结论，不拿一条卸载项封整棵）。
    ///     判 app 的话用户看到「PotPlayer ← C:\Program Files\DAUM」。
    ///
    ///     ⚠️ **这是三条 wide 出口里人工代价最低的一条**（2026-11-26 用户纠正）：判 wide 之后
    ///     只有这一条子目录浮出待复核，而它「能被判成独立产品」本身就说明有证据 —— P1 判壳时
    ///     <c>allowExe:false</c>，子目录的产品只能来自卸载项 / AppX / 指纹，落到顶层候选是
    ///     92~96 分，直接自动归档，人工为 0。别把它当收紧对象；要收紧的是「子目录是容器」
    ///     那条链式传染和「多个产品族」那条的未判定项。
    ///     但有两类例外，父目录其实是应用自己的安装根：子目录名是版本号 / 架构名
    ///     （<see cref="IsLayoutDirName"/>），或父目录名是产品名的主体词
    ///     （<see cref="ParentNameInProduct"/>）。
    ///   · **多个子目录、产品分属不同族** → 混装区，拆。典型 <c>Samsung</c>
    ///     （<c>RAPID</c> 是 Samsung RAPID Mode、<c>Samsung Magician</c> 是另一个产品）。
    ///   · **多个子目录但产品同族** → 同一应用的多个部件，**不拆**。
    ///     典型 <c>Microsoft Visual Studio</c>：<c>2022</c> / <c>installer</c> / <c>shared</c>
    ///     三个子目录的产品名互相包含（Visual Studio / Microsoft Visual Studio Installer /
    ///     Visual Studio Setup），拆开会让 3.6 GB 本体丢掉归属。
    ///
    /// ⚠️ **必须按子目录归族，不能把整棵扫一遍数产品。** 整棵扫会把子目录里的杂项也算进来：
    /// <c>WSL</c> 里混着一个 <c>Microsoft® Remote Desktop</c> 的 exe、
    /// <c>Windows Defender ATP</c> 里混着系统组件的 Product 名 —— 整棵数会误判成两个产品。
    /// </summary>
    public static bool LooksContainer(string path, IReadOnlyList<string> kids, ProductProbe probe)
    {
        if (path.Length == 0 || kids.Count == 0)
            return false;

        // 自身是产品就不拆。不看 exe：这一步只想知道「本目录是不是别人家的安装根」。
        if (probe.IsProduct(path, allowExe: false))
            return false;

        var allowExe = kids.Count <= ProductProbe.ExeProbeMaxKids;

        var verdicts = new List<KidVerdict>(kids.Count);
        foreach (var kid in kids)
            verdicts.Add(probe.Probe(kid, allowExe) is { } hit
                ? new KidVerdict(kid, "app", hit.Name, Confidence.OfSource(hit.Source))
                : new KidVerdict(kid, "none", string.Empty, 0));

        // 判据全在 DecideFromKids 里 —— 这里只回答「拆不拆」。
        var decision = DecideFromKids(path, verdicts, singleProductIsShell: true,
            kid => HasExeNamedAfter(path, probe.MetadataOf(kid)), traits: probe.Traits,
            kidNames: kid => KidNamesOf(probe, kid));

        return decision.Form == KidsForm.Wide;
    }

    /// <summary>
    /// 子树里有没有与这个目录同名的 exe（去扩展名、归一化后相等）。
    ///
    /// <c>C://Program Files (x86)\Tencent\QQMusic</c> 里有 <c>QQMusic.exe</c> —— 目录名和入口
    /// exe 同名，说明这就是应用本体的安装根，不是装别人家产品的壳。
    /// <c>DAUM</c> 里只有 <c>PotPlayer64.exe</c> 没有 <c>DAUM.exe</c>，所以 DAUM 仍然是壳。
    ///
    /// **只认相等，不认前缀**：<c>Corsair</c> 里有 <c>CorsairDeviceControlService.exe</c>，
    /// 按前缀会把它判成本体（应用名变成「Corsair Device Control Service」，不对）。
    /// </summary>
    internal static bool HasExeNamedAfter(string dirPath, ExeMetadata? meta)
    {
        if (meta is null || meta.ExeNames.Count == 0)
            return false;

        var leaf = NameKey.Normalize(LeafOf(dirPath));
        if (leaf.Length == 0)
            return false;

        foreach (var name in meta.ExeNames)
            if (NameKey.Normalize(name).Equals(leaf, StringComparison.Ordinal))
                return true;

        return false;
    }

    private static string LeafOf(string path)
    {
        var i = path.LastIndexOf('\\');
        return i < 0 ? path : path[(i + 1)..];
    }

    /// <summary>
    /// 唯一子目录是独立产品时，父目录到底是「壳」还是「应用自己的安装根」。
    ///
    /// 三条判据任一成立就认为父目录是本体：
    ///   1. 子目录名是版本号 / 架构名 —— 见 <see cref="IsLayoutDirName"/>
    ///   2. 父目录名是这个产品名的主体词 —— 见 <see cref="ParentNameInProduct"/>
    ///   3. 子树里有与父目录同名的 exe —— 见 <see cref="HasExeNamedAfter"/>（调用方另判）
    ///   4. 子目录里 exe 的产品名 / 文件名与父目录名对得上 —— 见 <see cref="IsParentTheProduct"/>
    ///      （判壳前单独一道，2026-11-26 加）
    ///
    /// 第 2 条是 2026-11-05 补的：<c>Program Files (x86)\Realtek\Audio</c> 里唯一的子目录
    /// <c>Drivers</c> 挂着卸载项「Realtek Audio Driver」，按「唯一子目录是产品 → 壳」会把
    /// Audio 判成容器，再往上传一层，Realtek 也成了容器 —— 用户看到的是「Audio 为什么是容器」。
    /// 实际上 Audio 就是那个产品的目录，只是安装位置记到了子目录。
    /// </summary>
    /// <summary>连续命中不超过它 = 「基本无关」。1~2 是巧合（`pending` ↔ `youkuclient` 只有 1）。</summary>
    private const int ParentIsBodyUnrelatedRun = 2;

    /// <summary>父目录名与名字连续命中达到它 = 共享品牌词（<c>youku</c> 正好 5）。</summary>
    private const int ParentIsBodyBrandRun = 5;

    /// <summary>父目录名与名字的整名相似度达到它 = 「对得上」（整名约等的形态，`Foo Suite` ↔ `Foo`）。</summary>
    private const double ParentIsBodyParentMinSim = 0.80;

    /// <summary>
    /// 通用词缀：不携带身份信息的词，比较之前先丢掉。
    /// </summary>
    private static readonly HashSet<string> NameNoiseTokens = new(StringComparer.Ordinal)
    {
        "setup", "set", "start", "install", "installer", "inst", "uninstall", "unins",
        "update", "updater", "upgrade", "launcher", "bootstrapper", "bootstrap",
        "helper", "web",
    };

    /// <summary>
    /// 归一化之后再剥掉版本号与通用词缀，剩下的才是「身份键」。
    ///
    /// <code>
    /// youku-app-updater            → youku-app
    /// youkuclient_setup_9.5.3.1001 → youkuclient
    /// pending                      → pending
    /// setup / installer            → （空串：整个名字都是词缀，没有身份信息）
    /// </code>
    ///
    /// 不剥这一步，「共享品牌词」永远判不出来：`youku-app-updater` 与
    /// `youkuclient_setup_9.5.3.1001` 的整名相似度只有 0.23，品牌词之外的部分
    /// （updater / setup / 版本号）全是噪声。
    /// </summary>
    private static string KeyOf(string raw)
    {
        var key = NameKey.Normalize(raw);
        if (key.Length == 0)
            return string.Empty;

        var parts = key.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (NameNoiseTokens.Contains(part))
                continue;
            if (part.All(char.IsAsciiDigit))     // 版本号被切成 9 / 5 / 3 / 1001
                continue;
            kept.Add(part);
        }

        // 全被剥光（`setup` / `installer` 这种纯词缀目录名）→ 返回空串，表示「这个名字
        // 不携带任何身份信息」。调用方必须处理空值，不能拿它当身份名去比。
        return kept.Count == 0 ? string.Empty : string.Join('-', kept);
    }

    /// <summary>
    /// 两个键的**最长公共连续子串**（不是子序列）：长度 + 在两侧的起点。
    ///
    /// 这里不用 <see cref="NameKey.Similarity"/>，因为它会把「共享品牌词」稀释掉：
    /// `youku-app` 与 `youkuclient` 只有 0.31，而连续命中 `youku` 是 5 个字符 ——
    /// 后者才是「同一个品牌」该有的证据形态。
    /// </summary>
    private static (int Length, int StartParent, int StartName) LongestRun(string parent, string name)
    {
        var best = 0;
        var bestParent = 0;
        var bestName = 0;

        var prev = new int[name.Length + 1];
        for (var i = 1; i <= parent.Length; i++)
        {
            var cur = new int[name.Length + 1];
            for (var j = 1; j <= name.Length; j++)
            {
                if (parent[i - 1] != name[j - 1])
                    continue;

                cur[j] = prev[j - 1] + 1;
                if (cur[j] <= best)
                    continue;

                best = cur[j];
                bestParent = i - cur[j];
                bestName = j - cur[j];
            }
            prev = cur;
        }

        return (best, bestParent, bestName);
    }

    /// <summary>
    /// 父目录才是产品本体。三步，全部用**连续命中字符数**判，比之前先剥通用词缀（见 <see cref="KeyOf"/>）。
    ///
    /// <code>
    /// 子目录 pending       vs exe 名 youkuclient → 连续命中 1  → 无关
    /// 父目录 youku-app     vs exe 名 youkuclient → 连续命中 5  → 同一品牌
    /// 父目录 youku-app     vs 子目录 pending     → 连续命中 1  → 父子也无关
    /// </code>
    ///
    /// 三条同时成立，才能说「子目录只是中间布局目录，它跟父目录、跟 exe 都没关系，
    /// 而父目录名对得上这个 exe」—— 这时候父目录才是本体，判它而不是判壳。
    ///
    /// **剥完为空的名字按「不携带身份信息」处理**（2026-11-26 用户定，见 <see cref="KeyOf"/>）：
    ///   · exe 名 / 产品名为空 → 这个名字没法比，跳过，看下一个；
    ///   · 父目录名为空 → 整条判据退出（父目录自己就没有身份，无从判它是本体）；
    ///   · 子目录名为空 → 跳过 ① 和 ③，只比「父目录 ↔ exe 名」，够了就判 app。
    ///     典型是子目录叫 <c>setup</c> —— 它就是个布局名，不存在「子目录才是本体」的可能。
    ///
    /// 比的是<b>一组名字</b>而不是单个产品名：产品名 + 本层 exe 文件名。只看产品名会漏掉
    /// 更新器一类目录 —— <c>youkuclient_setup_9.5.3.1001.exe</c> 的 ProductName 是中文
    /// 「优酷」，跟 <c>youku-app-updater</c> 一个字都对不上，文件名才留着品牌词。
    ///
    /// 跨书写系统不比 —— 中文产品名配拉丁目录名，连续命中本来就没意义（同
    /// <see cref="DifferentScript"/> 的口径），拿它当证据会把本地化命名的产品判错。
    /// </summary>
    private static bool IsParentTheProduct(
        string parentLeaf, string kidLeaf, IReadOnlyList<string> names, out string matched, out string basis)
    {
        matched = basis = string.Empty;

        var parent = KeyOf(parentLeaf);
        if (parent.Length == 0 || names.Count == 0)
            return false;

        var kid = KeyOf(kidLeaf);

        // 父子本身就得是「生人」：子目录名要是跟父目录名连续命中一长段，
        // 这层是「Foo\FooData」那种自解释结构，说不清它是布局目录还是兄弟产品。
        // 子目录名剥完为空（`setup` / `installer`）就没有这句可问，跳过。
        if (kid.Length > 0 && LongestRun(parent, kid).Length > ParentIsBodyUnrelatedRun)
            return false;

        foreach (var raw in names)
        {
            var name = KeyOf(raw);
            if (name.Length == 0)
                continue;       // exe 名 / 产品名剥完为空，没法比

            if (DifferentScript(parent, name))
                continue;

            if (kid.Length > 0)
            {
                if (DifferentScript(kid, name))
                    continue;

                // ① 子目录名与这个名字基本无关 —— 有关就说明子目录才是本体，这层是壳
                if (LongestRun(kid, name).Length > ParentIsBodyUnrelatedRun)
                    continue;
            }

            // ② 父目录名与这个名字共享品牌词（连续命中 ≥5），或整名高度相似
            var hit = LongestRun(parent, name);

            // 父目录名整段出现在名字里 = 厂商根（`youku` ⊂ `youkuclient`），不是某一款
            // 产品的安装根。`PF\NVIDIA Corporation`（归一化后就是 `nvidia`）、`PF\Adobe`
            // 都落在这一条 —— 否则 `youku` 这种纯品牌目录也会被自己下面的 exe 认成本体。
            if (hit.StartParent == 0 && hit.Length == parent.Length)
                continue;

            var shareBrand = hit.Length >= ParentIsBodyBrandRun
                             && !(hit.StartName == 0 && hit.Length == name.Length);
            var parentSim = NameKey.Similarity(parent, name);
            if (!shareBrand && parentSim < ParentIsBodyParentMinSim)
                continue;

            matched = raw;
            basis = shareBrand
                ? $"父目录名与「{raw}」连续命中「{parent.Substring(hit.StartParent, hit.Length)}」"
                : $"父目录名与「{raw}」相似度 {parentSim:0.00}";
            return true;
        }

        return false;
    }

    /// <summary>
    /// 子目录里能证明「这里面装的是谁」的名字：产品名（没有就取公司名）+ 本层 exe 文件名。
    /// 给 <see cref="DecideFromKids"/> 的 <c>kidNames</c> 用；只有 P2 / 容器判据这类读过
    /// exe 的地方才提供，P1 不读盘，传 null。
    ///
    /// **产品名和 exe 名都要**（2026-11-26 用户定）：更新器目录里那一个 exe 的 ProductName
    /// 常是中文商品名（<c>youkuclient_setup_*.exe</c> →「优酷」），跟父目录名一个字都对不上；
    /// 文件名 <c>youkuclient_…</c> 反而留着品牌词，是唯一能把父子串起来的证据。
    /// </summary>
    internal static IReadOnlyList<string> KidNamesOf(ProductProbe probe, string kidPath)
    {
        var meta = probe.MetadataCached(kidPath);

        var product = meta.DominantProduct.Length > 0 ? meta.DominantProduct : meta.DominantCompany;
        if (product.Length == 0 && meta.ExeNames.Count == 0)
            return [];

        var list = new List<string>(meta.ExeNames.Count + 1);
        if (product.Length > 0)
            list.Add(product);
        foreach (var name in meta.ExeNames)
            if (name.Length > 0)
                list.Add(name);
        return list;
    }

    private static bool LooksLikeProductRoot(string parentPath, string productName, string kidPath)
        => IsLayoutDirName(LeafOf(parentPath), LeafOf(kidPath))
           || ParentNameInProduct(LeafOf(parentPath), productName);

    /// <summary>
    /// 父目录名是不是产品名的**主体词** —— 去掉厂商那一个词之后再比。
    ///
    /// 依据：厂商名基本都放最前面（<c>Realtek Audio Driver</c>、<c>Tencent QQ</c>、
    /// <c>Microsoft Visual Studio</c>）。整串包含不能直接用来判本体：<c>Tencent</c> ⊂
    /// 「Tencent QQ」成立，照这个判就把厂商容器 <c>Tencent</c> 并成应用了。
    /// 去掉第一个词之后再看，两个方向就分开了：
    ///
    ///   · <c>Audio</c> vs 「Realtek Audio Driver」→ 剩「audio driver」→ 含 audio → 本体
    ///   · <c>Tencent</c> vs 「Tencent QQ」        → 剩「qq」         → 不含 → 仍是厂商壳
    ///   · <c>Corsair</c> vs 「Corsair iCUE」      → 剩「icue」       → 不含 → 仍是厂商壳
    ///
    /// 名字完全相等也算本体（产品名只有一个词时走这条）。
    /// </summary>
    private static bool ParentNameInProduct(string parentLeaf, string productName)
    {
        var p = NameKey.Normalize(parentLeaf);
        if (p.Length == 0)
            return false;

        var n = NameKey.Normalize(productName);
        if (n.Length == 0)
            return false;

        if (string.Equals(p, n, StringComparison.Ordinal))
            return true;

        var tokens = n.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2)
            return false;

        var rest = " " + string.Join(' ', tokens[1..]) + " ";
        return rest.Contains(" " + p + " ", StringComparison.Ordinal);
    }

    /// <summary>
    /// 目录名是不是「布局名」：版本号 / 架构名 / <c>bin</c> <c>lib</c> 这类排布层。
    ///
    /// 这类目录**不参与容器判定**（2026-11-05 定）：它们是产品内部的排布层，
    /// 内容常是十几个产品族的工具堆（<c>Windows Kits\10\bin\10.0.26100.0\x64</c>
    /// 里 74 个 exe 分属 17 个产品名）。判容器会把上一层、再上一层一路带成容器，
    /// 用户看到的是「bin 为什么是容器」——这层本来就不该回答「你属于谁」。
    ///
    /// 用法：判不出产品时归杂项（<c>Deriver</c> 末尾的兜底），不是在这里直接判形态。
    /// </summary>
    internal static bool IsLayoutLeaf(string leaf)
    {
        var raw = (leaf ?? string.Empty).Trim().ToLowerInvariant();
        if (raw.Length == 0)
            return false;

        if (ArchDirNames.Contains(raw))
            return true;

        if (BinDirNames.Contains(raw))
            return true;

        var key = NameKey.Normalize(raw);
        return key.Length > 0 && IsPureVersion(key);
    }

    /// <summary>
    /// 纯版本号：<c>1.2.3</c> / <c>v2.0.1</c> / <c>Ver2276.17.51.43</c> / <c>22.22.2-6</c>。
    /// 要求至少两段数字 —— 单段 <c>10</c> 也算（Windows Kits 就是 <c>…\10\bin</c>）。
    /// </summary>
    private static bool IsPureVersion(string key)
    {
        var s = key;
        foreach (var prefix in VersionPrefixes)
        {
            if (s.StartsWith(prefix, StringComparison.Ordinal))
            {
                s = s[prefix.Length..];
                break;
            }
        }

        if (s.Length == 0)
            return false;

        var digits = 0;
        var dots = 0;
        foreach (var ch in s)
        {
            if (char.IsDigit(ch)) { digits++; continue; }
            if (ch == '.') { dots++; continue; }
            if (ch == '-') { continue; }   // 22.22.2-6
            return false;
        }

        return digits > 0 && (dots > 0 || s.Length <= 4);
    }

    /// <summary>
    /// 排布层目录名。<b>只放「产品内部结构」的通用名</b>，不放 <c>tools</c> / <c>data</c>
    /// 这类可能是真内容的目录 —— 归错杂项会把整个主体藏起来。
    ///
    /// <c>runtimes</c>（2026-11-05 补）：.NET / Steam / Windows Kits 到处都有这一层，
    /// 里面按架构再分一层。就算它是"真正的运行时目录"，也不该拿来判容器 ——
    /// 判了它，父目录（<c>Windows Kits\10\Testing</c>）就跟着变成容器。
    /// </summary>
    private static readonly HashSet<string> BinDirNames = new(StringComparer.Ordinal)
    {
        "bin", "lib", "libs", "include", "obj", "build", "dist", "runtimes", "updater",
    };

    /* ---------- 子目录 → 本目录形态：唯一的一张判定表 ----------
       「子目录里有容器 → 父是容器」「多个产品族 → 混装区」「唯一子目录是产品 → 壳 / 或本体」
       这三条以前在 P1Resolver.Judge、P2Resolver.Judge、ShouldSplit 里各写了一遍，
       改判据要改三处，漏一处就会出现「同一个目录，P1 说壳、P2 说本体」。
       现在只有这一份：调用方只负责把自己的子目录判成 KidVerdict（各层的差别只有
       「能不能读盘」），剩下的汇总规则统一走 DecideFromKids。 */

    /// <summary>子目录的判定结果。给 <see cref="DecideFromKids"/> 用。</summary>
    /// <param name="Path">子目录完整路径（文案要叶子名，报错要全路径）。</param>
    /// <param name="Kind">app / wide / nonapp / 空（判不出来）。</param>
    /// <param name="Name">app 时的应用名。</param>
    internal readonly record struct KidVerdict(string Path, string Kind, string Name, int Confidence);

    internal enum KidsForm { None, Wide, App }

    /// <param name="Rule">判据标识，写进候选的 rule 字段。</param>
    /// <param name="Note">判据说明。</param>
    /// <param name="Evidence">给证据栏的一句话（可以为空）。</param>
    /// <param name="Confidence">这个结论值多少分。判 wide 时由子目录的达标情况决定（见 <see cref="WideScore"/>）。</param>
    /// <param name="Blocker">
    /// 汇总结果本来是 wide、但被 <see cref="WideBlocker"/> 拦下时，这里写拦下的原因。
    /// 调用方拿它区分「真没证据」和「有证据但这一层不允许判容器」—— 两者都返回
    /// <see cref="KidsForm.None"/>，只差这一句。空 = 不是这种情况。
    /// </param>
    internal readonly record struct KidsDecision(
        KidsForm Form, string Name, string Rule, string Note, string Evidence, int Confidence,
        string Blocker = "");

    /// <summary>
    /// 判 wide（容器）的唯一出口。**数据目录 / 日期目录不判容器**（2026-11-06 定）。
    ///
    /// 这两道守卫和下面的层数守卫一样，都是在挡「假容器」——判错一条 wide 会把整棵子树
    /// 摊到待复核（自动归档只覆盖其中一小部分），代价是一串人工确认，不是一句「用户看得见
    /// 就等于安全」。见类注释的 wide 警告。
    ///
    /// `D:\xwechat_files`、`D:\Tencent Files` 这类名字里带 data / files / msg / cache 的层，
    /// 子目录是不同年份或不同账号的数据，不是「各自独立的产品」。判成容器会让面板说
    /// 「这是个装了很多东西的壳」，实际它就是某个应用的数据根。
    ///
    /// 日期目录同理（<see cref="IsDateDirName"/>）：子目录是同一个东西的不同时间点。
    ///
    /// 例外：`Program Files` / `ProgramData` 名字里也带 files / data，但它们走的是
    /// 「安装区根」那条（P1 第一步直接判 wide），根本不进这里；其余系统路径有指纹兜底。
    /// </summary>
    private static KidsDecision Wide(
        string path, FingerprintTraits traits, string rule, string note, string evidence, int confidence)
    {
        var blocker = WideBlocker(path, traits);
        if (blocker.Length > 0)
            return new KidsDecision(KidsForm.None, string.Empty, string.Empty, string.Empty, string.Empty, 0, blocker);

        return new KidsDecision(KidsForm.Wide, string.Empty, rule, note, evidence, confidence);
    }

    /// <summary>
    /// 这一层为什么不能判容器 —— 能判时返回空串。两道门都在这：
    ///
    ///   1. 目录名像数据目录 / 日期目录（见 <see cref="IsDataDirName"/>）；
    ///   2. 层数太深（见 <see cref="WithinWideScope"/>）：安装区只到直接子目录，
    ///      安装区外只到盘根下三层。
    ///
    /// 单独拆出来是给调用方报原因用的：<see cref="KidsDecision.Blocker"/> 和 P2 的
    /// blockReason 都拿它，否则「超层数被拦」会被说成「没有可用证据」（2026-11-26 修）。
    /// </summary>
    internal static string WideBlocker(string path, FingerprintTraits traits)
    {
        var leaf = LeafOf(path);
        if (IsDataDirName(leaf) || IsDateDirName(leaf))
            return "目录名像数据目录 / 日期目录，不判容器";

        // 层数守卫（2026-11-06 用户定）：容器只在前几层有意义，再深就不是「装了很多东西的壳」了。
        if (!WithinWideScope(path, traits))
            return "超出判容器的层数范围（安装区只到直接子目录、安装区外只到盘根三层）";

        return string.Empty;
    }

    /// <summary>
    /// 容器该得多少分 —— **唯一判据是「判完之后浮出来的子目录自己能不能落盘」**
    /// （2026-11-26 用户定，不看出口名字）。
    ///
    /// 三档：
    ///   ① 全部子目录达到 <see cref="Confidence.AutoArchive"/> → 92。它们自己会走掉，人工为 0。
    ///   ② ≥3 个子目录、只有 1 个不达标、且那个不是容器 → 90。代价恰好 1 条人工。
    ///   ③ 其余 → 90 以下：不达标的是容器给 76（会继续往下摊，放大最厉害），
    ///      其它给 85（比例说不清，留待复核）。
    ///
    /// 「容器子目录」单独压到最低：它不达标意味着它自己也判不出，往下还有一层要摊。
    /// </summary>
    private static int WideScore(IReadOnlyList<KidVerdict> kids)
    {
        List<KidVerdict>? below = null;
        foreach (var kid in kids)
        {
            if (kid.Confidence >= Confidence.AutoArchive)
                continue;
            (below ??= []).Add(kid);
        }

        if (below is null)
            return Confidence.ContainerAllCovered;

        if (kids.Count >= 3 && below.Count == 1 && below[0].Kind != "wide")
            return Confidence.ContainerOneGap;

        foreach (var kid in below)
            if (kid.Kind == "wide")
                return Confidence.ContainerChained;

        return Confidence.ContainerGap;
    }

    /// <summary>
    /// app 结论的分数：**跟着支撑它的那个子目录走**（2026-11-26 用户定）。
    ///
    /// 以前「子目录同族」「版本号目录 → 安装根」一律给 85，理由是「产品识别链路的误差会
    /// 传上来」。但那个误差已经体现在子目录自己的分里了 —— 它靠卸载项精确认出来是 96，
    /// 靠 exe 认出来是 85。父级再无条件降一档，等于把 96 的证据白扔掉：
    /// `…\Tencent\QQMusic` 的安装位置就记在子目录上，却因为「落在版本号目录下面」被判 85。
    /// </summary>
    private static int ScoreOfPath(IReadOnlyList<KidVerdict> kids, string path)
    {
        foreach (var kid in kids)
            if (string.Equals(kid.Path, path, StringComparison.OrdinalIgnoreCase))
                return kid.Confidence;
        return Confidence.Exe;
    }

    /// <summary>名字 → 那个子目录的分。同名多个时取最强的一条。</summary>
    private static int ScoreOfProduct(IReadOnlyList<KidVerdict> kids, string name)
    {
        var best = 0;
        foreach (var kid in kids)
            if (kid.Kind == "app" && string.Equals(kid.Name, name, StringComparison.Ordinal))
                best = Math.Max(best, kid.Confidence);
        return best > 0 ? best : Confidence.Exe;
    }

    /// <summary>参与汇总的子目录里**最弱**的那一条 —— 整棵归给它，木桶看短板。</summary>
    private static int MinScoreOf(
        IReadOnlyList<KidVerdict> kids, IReadOnlyList<(string Name, string Path)> products)
    {
        var min = int.MaxValue;
        foreach (var (_, path) in products)
            min = Math.Min(min, ScoreOfPath(kids, path));
        return min == int.MaxValue ? Confidence.Exe : min;
    }

    /// <summary>
    /// 这一层**允许**被判成容器的范围。
    ///
    ///   · 安装区内 —— 只有安装区根的**直接子目录**：<c>Program Files\Tencent</c> 可以，
    ///     <c>Program Files\Tencent\WeChat\data</c> 不行。
    ///   · 安装区外 —— 相对盘根最多四段（<c>users\&lt;user&gt;\appdata\local</c> 正好四段）。
    ///     再深的目录，子目录「分属不同产品」这件事已经没什么信息量了：
    ///     那一层往下基本都是同一个应用自己的组件 / 版本 / 缓存。
    ///
    /// **只管推导，不管指纹。** 指纹里的 wide 是出厂知识明确写死的
    /// （<c>appdata\local\programs</c> 在第 5 段，但它就是容器），
    /// 走的是 <see cref="AppMap.IsContainer"/>，根本不进这里。
    ///
    /// 安装区名单在指纹库 traits.installAreas，2026-11-06 补了 appdata 下的
    /// local / local\programs / locallow / roaming 四条 —— 它们自己是「用户级安装 / 数据根」，
    /// 不加进来的话，它们下面那层（第 5 段）会被四段门槛挡掉，只能靠指纹兜。
    /// </summary>
    internal static bool WithinWideScope(string path, FingerprintTraits traits)
    {
        if (path.Length == 0)
            return false;

        var canonical = PathCanon.For(path);
        if (canonical.Length == 0)
            return false;

        // 最长的安装区优先：program files\windowsapps 比 program files 更具体
        string? area = null;
        foreach (var candidate in traits.InstallAreas)
            if (PathCanon.IsUnder(canonical, candidate) && (area is null || candidate.Length > area.Length))
                area = candidate;

        if (area is not null)
        {
            // 安装区根本身当然可以（正常由 P1 的安装区根判据先接走，这里兜一道）
            if (canonical.Length == area.Length)
                return true;

            var rest = canonical[(area.Length + 1)..];
            return rest.IndexOf('\\') < 0;      // 只剩一段 = 直接子目录
        }

        var depth = 1;
        foreach (var ch in canonical)
            if (ch == '\\') depth++;
        return depth <= 4;
    }

    /// <summary>
    /// 目录名是不是「日期 / 时间戳」：<c>2026-10-19</c>、<c>2026-10-19-20-37-35</c>、
    /// <c>20261019</c>、<c>2026.10.19</c>、<c>20261019_203735</c>。
    ///
    /// 这类层是按时间切的桶 —— 每天一份备份、每次会话一个工作区。子目录是同一批东西的
    /// 不同时间点，不是「各自独立的产品」。判容器会让上一级跟着变成「装了很多东西的壳」：
    /// <c>C:\Users\me\WorkBuddy</c> 就是拿子目录「2026-10-19-20-37-35」判出来的容器。
    ///
    /// **只挡 wide，不挡 app**：日期目录里确实只有一个产品、名字也对得上时，该归还得归。
    /// 这点和「布局目录」不同 —— 布局目录连主体都不成立（见 <see cref="IsLayoutLeaf"/>）。
    /// </summary>
    internal static bool IsDateDirName(string leaf)
    {
        var raw = (leaf ?? string.Empty).Trim().ToLowerInvariant();
        if (raw.Length < 6)
            return false;

        // 无分隔符的紧凑写法：202610、20261019、20261019203735
        if (IsDigits(raw))
            return Compact(raw);

        var parts = raw.Split(['-', '_', '.', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return false;

        // 只认「数字 + 分隔符」。带字母 / 中文的一律不算（2026-10-19 - 副本 这种也不认，
        // 那种目录本来就该人工确认）。
        foreach (var part in parts)
            if (!IsDigits(part))
                return false;

        // 常规写法：每段都不超过 4 位，逐段按范围校验（2026-1-5 这种不补零的也认）
        if (parts.Length <= 6 && parts.All(p => p.Length <= 4))
        {
            return IsYear(parts[0])
                   && NumberIn(parts[1], 1, 12)
                   && (parts.Length < 3 || NumberIn(parts[2], 1, 31))
                   && (parts.Length < 4 || NumberIn(parts[3], 0, 23))
                   && (parts.Length < 5 || NumberIn(parts[4], 0, 59))
                   && (parts.Length < 6 || NumberIn(parts[5], 0, 59));
        }

        // 有长段（20261019_203735）：拼起来按定宽切
        return Compact(string.Concat(parts));
    }

    /// <summary>紧凑写法按定宽切：6 位年月、8 位年月日、12 位到分、14 位到秒。</summary>
    private static bool Compact(string s) => s.Length switch
    {
        6 => IsYear(s[..4]) && NumberIn(s.Substring(4, 2), 1, 12),
        8 => IsYear(s[..4]) && NumberIn(s.Substring(4, 2), 1, 12) && NumberIn(s.Substring(6, 2), 1, 31),
        12 => IsYear(s[..4]) && NumberIn(s.Substring(4, 2), 1, 12)
              && NumberIn(s.Substring(6, 2), 1, 31) && NumberIn(s.Substring(8, 2), 0, 23),
        14 => IsYear(s[..4]) && NumberIn(s.Substring(4, 2), 1, 12)
              && NumberIn(s.Substring(6, 2), 1, 31) && NumberIn(s.Substring(8, 2), 0, 23)
              && NumberIn(s.Substring(10, 2), 0, 59) && NumberIn(s.Substring(12, 2), 0, 59),
        _ => false,
    };

    private static bool IsDigits(string value)
    {
        if (value.Length == 0)
            return false;
        foreach (var ch in value)
            if (!char.IsAsciiDigit(ch))
                return false;
        return true;
    }

    /// <summary>年份必须像个年份。<c>1.2.3</c>、<c>22.22.2-6</c> 这类版本号就是在这里被挡掉的。</summary>
    private static bool IsYear(string value)
        => value.Length == 4 && int.TryParse(value, out var y) && y is >= 1990 and <= 2100;

    private static bool NumberIn(string value, int min, int max)
        => value.Length is > 0 and <= 2 && int.TryParse(value, out var v) && v >= min && v <= max;

    /// <summary>
    /// 「明显的数据目录词」。按下划线 / 连字符 / 点也切开再比：
    /// <c>xwechat_files</c> 归一化后仍是一整个词，不切的话 <c>files</c> 匹配不到。
    ///
    /// 只放用户数据 / 缓存的词，不放 <c>db</c> / <c>images</c> 这类容易撞上正常应用名的。
    /// </summary>
    private static readonly HashSet<string> DataDirWords = new(StringComparer.Ordinal)
    {
        "data", "files", "file", "msg", "msgs", "message", "messages",
        "cache", "caches", "logs", "log", "storage",
        "downloads", "download", "backup", "backups", "temp", "tmp",
        "records", "record", "sessions",
    };

    private static bool IsDataDirName(string leaf)
    {
        var key = NameKey.Normalize(leaf);
        if (key.Length == 0)
            return false;

        foreach (var word in key.Split([' ', '_', '-', '.'], StringSplitOptions.RemoveEmptyEntries))
            if (DataDirWords.Contains(word))
                return true;

        return false;
    }

    /// <summary>
    /// 两个名字是不是「一边中文（含日文假名、韩文）一边全是拉丁」。
    ///
    /// 这种名字对不上时，字符相似度没有参考价值 —— <c>QQMusic</c> 与「QQ音乐」只有
    /// <c>qq</c> 两个字母能碰上，<c>Weixin</c> 与「微信」一个字符都碰不上，
    /// 但它们都是同一个产品。跨书写系统时不用相似度否决判壳。
    /// </summary>
    private static bool DifferentScript(string a, string b) => HasCjkOrKana(a) != HasCjkOrKana(b);

    private static bool HasCjkOrKana(string s)
    {
        foreach (var ch in s)
        {
            if (ch is >= '\u3040' and <= '\u30FF'      // 平假名 / 片假名
                or >= '\u3400' and <= '\u4DBF'          // CJK 扩展 A
                or >= '\u4E00' and <= '\u9FFF'          // CJK 基本区
                or >= '\uAC00' and <= '\uD7AF'          // 谚文
                or >= '\uF900' and <= '\uFAFF')         // CJK 兼容
                return true;
        }

        return false;
    }

    /// <summary>
    /// 一堆子目录 → 本目录该是容器还是主体。
    /// </summary>
    /// <param name="singleProductIsShell">
    /// 唯一子目录是产品时，本目录是不是「壳」。
    /// P1 传 false —— 它不读盘，看不出本体在不在这一层
    /// （<c>Program Files\Microsoft OneDrive</c> 的 exe 就躺在根目录里），交给 P2。
    /// P2 传 true。
    /// </param>
    /// <param name="hasSameNameExe">子树里有没有与这个目录同名的 exe（只对单产品分支调用）。</param>
    internal static KidsDecision DecideFromKids(
        string path,
        IReadOnlyList<KidVerdict> kids,
        bool singleProductIsShell,
        Func<string, bool> hasSameNameExe,
        FingerprintTraits traits,
        Func<string, IReadOnlyList<string>>? kidNames = null)
    {
        if (kids.Count == 0)
            return default;

        // 布局目录（版本号 / 架构名 / bin 类）走另一套汇总：不判容器，但要看子树。
        // 见 DecideLayoutKids。
        if (IsLayoutLeaf(LeafOf(path)))
            return DecideLayoutKids(path, kids);

        var products = new List<(string Name, string Path)>(kids.Count);
        var wideKid = (string?)null;

        foreach (var kid in kids)
        {
            if (kid.Kind == "wide" && wideKid is null)
                wideKid = LeafOf(kid.Path);

            if (kid.Kind != "app" || kid.Name.Length == 0)
                continue;

            // 布局名子目录不算「独立产品」—— 它是这一层的内部排布，
            // 当成产品会让父目录变成「壳」（实测 Windows Kits\10\Testing 里只有 Runtimes）。
            //
            // 布局名子目录的结论：**跟本层目录名对得上才采用**（2026-11-05 定）。
            //
            // 布局目录不成立主体（`…\QUEENCREEK\x64` 里的 4 个 exe 汇出「Intel Firmware
            // Crashlog Extractor」，那是 QUEENCREEK 的组件，不能让 x64 反过来占住整棵）。
            // 它的结论先汇总到这一层，只有名字对得上本层目录的那条才算数：
            //   `…\Corsair Device Control Service\bin` → 名字就是本层名 → 采用 ✓
            //   `…\QUEENCREEK\x64`                     → 对不上 → 不采用，本层待定 ✓
            //   `…\Windows Kits\10\bin`               → 10 是布局名，对不上 → 待定 ✓
            //
            // 关键是这些结论**只走 products**，不参与「子目录是容器」「唯一子目录是独立产品
            // → 壳」两条 —— 所以布局目录永远不可能把父级顶成 wide。
            if (IsLayoutLeaf(LeafOf(kid.Path)))
            {
                if (kid.Kind == "app" && kid.Name.Length > 0
                    && ParentNameInProduct(LeafOf(path), kid.Name))
                    products.Add((kid.Name, kid.Path));
                continue;
            }

            products.Add((kid.Name, kid.Path));
        }

        // 分数只看「子目录自己能不能落盘」，跟走哪个出口无关（见 WideScore）。
        // 注意这里**不能早退**：要遍历完所有子目录才知道有几个不达标。
        var score = WideScore(kids);

        if (wideKid is not null)
            return Wide(path, traits, "子目录是容器",
                $"子目录「{wideKid}」是容器", "子目录是容器", score);

        if (products.Count == 0)
            return default;

        if (ProductFamilyCount(products.Select(p => p.Name).ToList()) >= 2)
            return Wide(path, traits, "子目录分属不同产品族",
                $"{products.Count} 个子目录分属不同产品族（{string.Join('、', products.Select(p => p.Name))}）",
                "子目录分属不同产品族", score);

        if (products.Count == 1)
        {
            if (!singleProductIsShell)
                return default;

            // 依据是**那个产品子目录**，不是 kids[0]：目录里常还挂着 Codecs / setup 之类
            // 认不成产品的兄弟目录，拿第一个判「壳」会把依据和版本号例外一起判错。
            var (only, kidPath) = products[0];
            if (LooksLikeProductRoot(path, only, kidPath) || hasSameNameExe(kidPath))
                // 分数跟着那个子目录走：这个结论完全建立在「子目录是独立产品」上，
                // 它是靠卸载项精确认出来的就该是 96，不该因为「落在版本号目录下面」
                // 这个排布特征被拉回 85（`…\Tencent\QQMusic` 的实测）。
                return new KidsDecision(KidsForm.App, only,
                    "子目录/安装根",
                    "版本号、架构目录，或父目录名就是产品名的主体词 —— 这层是安装根",
                    "子目录是独立产品，但父目录就是它的安装根",
                    ScoreOfPath(kids, kidPath));

            // 2026-11-26：子目录名跟它装的产品对不上、但产品名（或 exe 文件名）跟**父目录**
            // 对得上 → 父目录才是本体，判主体而不是壳。
            //
            // 典型：`PF\Foo Suite\xyz\`（xyz 里装的都是 Foo）。判壳等于断言「Foo 的本体
            // 就在 xyz 里」，但那层只是一个存放目录；产品名跟父目录对得上，说明父目录
            // 才是 Foo 的安装根。判 app 比判 wide 便宜得多 —— 壳会把子树摊到待复核。
            //
            // 两道都要过：子目录名与那个名字**基本无关**（<0.5），父目录名与它**高度相似**
            // （≥0.8）或**共享品牌词开头**（`youku-app-updater` ↔ `youkuclient_setup_*`）。
            // 只过一道就可能是「父名带品牌词」的厂商根，那种情况下面 857 行的名字守卫
            // 会把它留成待复核，不能封给单个产品。
            var names = kidNames?.Invoke(kidPath);
            if (names is { Count: > 0 }
                && IsParentTheProduct(LeafOf(path), LeafOf(kidPath), names,
                    out var matchedName, out var matchBasis))
            {
                return new KidsDecision(KidsForm.App, only,
                    "子目录/父目录是本体",
                    $"子目录「{LeafOf(kidPath)}」里装的是「{matchedName}」，{matchBasis}"
                    + $"（父目录「{LeafOf(path)}」）",
                    "子目录名与产品无关，父目录才是本体",
                    ScoreOfPath(kids, kidPath));
            }

            // 子目录名跟它判出来的产品名对不上 → 证据不够，**不判壳**（2026-11-06 定）。
            // 判壳等于断言「本体就在下面那个目录里」，前提是那个目录确实属于这个产品。
            // 名字完全不沾边时前提不成立：
            //   DAUM\PotPlayer   PotPlayer vs PotPlayer  → 1.0  → 壳
            //   Foo\Bar          Bar vs Prd              → 0    → 判不出来，留待复核
            //
            // **但跨书写系统时不比**（2026-11-06 补）：一边中文一边拉丁，字符相似度本来就没意义 ——
            //   Tencent\QQMusic   QQMusic vs「QQ音乐」 → 0.22（只碰巧对上「qq」两个字母）
            //   Tencent\Weixin    Weixin  vs「微信」   → 0
            // 这种名字对不上是翻译，不是「不相干」，拿它当否决理由会把所有本地化命名的产品
            // 卡在待复核里。
            var leafKey = NameKey.Normalize(LeafOf(kidPath));
            var onlyKey = NameKey.Normalize(only);
            if (!DifferentScript(leafKey, onlyKey) && NameKey.Similarity(leafKey, onlyKey) < 0.70)
                return default;

            // 严格口径（2026-11-26 用户定）：**这层真的只有一个子目录**才判壳。
            // 有兄弟目录就不判 —— 哪怕兄弟全都判不出（`PF\CCBComponents` 四个子目录里
            // 只有 Detector 认得出）。那种目录更像混装根，交给后面的跨区同构层：
            // 它拿「另一个安装区里同名目录」的推导结论，不会把这层封给某个子集产品，
            // 也不会把兄弟目录当成「不存在」。
            if (kids.Count > 1)
                return default;

            return Wide(path, traits, "唯一子目录是独立产品",
                $"子目录「{LeafOf(kidPath)}」是独立产品，这层是壳", "唯一子目录是独立产品", score);
        }

        // 多个子目录、同一个产品族 → 整棵归这个应用。
        // 名字取最短的：名字互相包含时短的才是根名（"Visual Studio" 而不是
        // "Microsoft Visual Studio Installer"）。
        var shortest = products[0].Name;
        foreach (var (name, _) in products)
            if (name.Length < shortest.Length)
                shortest = name;

        return new KidsDecision(KidsForm.App, shortest, "子目录/同族汇总",
            $"该目录是应用「{shortest}」的安装区，{products.Count} 个子目录同属一族", "子目录同族",
            MinScoreOf(kids, products));
    }

    /// <summary>
    /// 布局目录（版本号 / 架构名 / <c>bin</c> 类）的汇总规则。
    ///
    /// 这层不能判容器（判了会把父级一路带成容器），但也不能一眼不看 ——
    /// <c>Program Files\Foo\bin</c> 里就是 Foo 的全部文件，exe 藏在 <c>bin\win64</c> 下，
    /// 不看就只能整棵归杂项，面板上再也看不到这个产品。
    ///
    /// 两条口径（2026-11-05 定）：
    ///   1. **子树只有一个产品族** → 这层就是它的安装根，判 app。
    ///   2. **多族** → 只有当其中一族对得上「上级目录名」（向上跳过连续的布局名）时，
    ///      才认为这层是它的安装根。对不上就判不出来，交兜底归杂项。
    ///
    /// 第 2 条是防瞎认的：<c>Windows Kits\10\bin</c> 里 74 个 exe 分属十几个产品名，
    /// 没有一族叫「Windows Kits」，所以仍然不出结论（这条只能靠指纹）。
    /// </summary>
    private static KidsDecision DecideLayoutKids(string path, IReadOnlyList<KidVerdict> kids)
    {
        var names = new List<string>(kids.Count);
        foreach (var kid in kids)
            if (kid.Kind == "app" && kid.Name.Length > 0)
                names.Add(kid.Name);

        if (names.Count == 0)
            return default;

        if (ProductFamilyCount(names) == 1)
        {
            var only = ShortestOf(names);
            return new KidsDecision(KidsForm.App, only, "布局目录/单族",
                $"布局目录，子树内容同属「{only}」", "布局目录，子树里只有一个产品族",
                ScoreOfProduct(kids, only));
        }

        var anchor = AncestorWord(path);
        var pick = PickByAncestor(anchor, names);
        if (pick.Length == 0)
            return default;

        return new KidsDecision(KidsForm.App, pick, "布局目录/对得上上级",
            $"布局目录，子树里「{pick}」对得上上级目录「{anchor}」",
            "布局目录，产品名对得上上级目录", ScoreOfProduct(kids, pick));
    }

    /// <summary>
    /// 多族里挑一个「对得上上级目录名」的。没有就返回空串。
    ///
    /// 两处用：<see cref="DecideLayoutKids"/>（子树汇总）和 <c>P2Resolver</c> 的本层 exe
    /// 多族分支 —— 后者更常见：<c>Corsair Device Control Service\bin</c> 里 3 个 exe 分属
    /// 「Corsair Device Control Service」和「Crash Data Uploader」两族，同属一个产品，
    /// 只是组件各有各的 ProductName。按「多族就待定」会卡在 exe 层，永远走不到子树汇总。
    /// </summary>
    internal static string PickByAncestor(string anchor, IReadOnlyList<string> names)
    {
        if (anchor.Length == 0)
            return string.Empty;

        foreach (var name in names)
            if (name.Length > 0 && ParentNameInProduct(anchor, name))
                return name;

        return string.Empty;
    }

    /// <summary>
    /// 向上跳过连续的布局名，取第一个能当名字的目录名 —— 用它来判断布局目录
    /// 里的产品是不是「这家的」。
    ///
    /// <c>…\Foo\bin\win64</c> → <c>Foo</c>（跳过 win64、bin）；
    /// <c>…\Windows Kits\10\bin</c> → <c>Windows Kits</c>（跳过 bin、10）。
    /// </summary>
    internal static string AncestorWord(string path)
    {
        var parent = ParentOf(path);

        for (var guard = 0; guard < 64; guard++)
        {
            var leaf = LeafOf(parent);
            if (leaf.Length == 0 || leaf.EndsWith(':'))
                return string.Empty;   // 到盘符根

            if (!IsLayoutLeaf(leaf))
                return leaf;

            parent = ParentOf(parent);
        }

        return string.Empty;
    }

    private static string ParentOf(string path)
    {
        var i = path.LastIndexOf('\\');
        return i <= 0 ? string.Empty : path[..i];
    }

    private static string ShortestOf(IReadOnlyList<string> names)
    {
        var best = names[0];
        foreach (var name in names)
            if (name.Length < best.Length)
                best = name;
        return best;
    }

    /// <summary>
    /// 子目录名是不是「版本号」—— 是的话父目录不是壳，而是应用自己的安装根。
    ///
    /// <c>C:\Program Files (x86)\Tencent\QQMusic</c> 下只有 <c>QQMusic2276.17.51.43</c>，
    /// exe 全在那一层，扫出来父子完全相同（Product=QQ音乐）。按「唯一子目录是产品 → 壳」
    /// 会把它判成容器，用户看到「QQMusic ← 容器 / 未归入任何应用」。
    ///
    /// 三条判据（任一成立即认为这层是「同一个东西的另一种排布」，不是独立产品）：
    ///   1. **父名 + 数字开头**：<c>QQMusic2276.17.51.43</c>、<c>vim92</c>、<c>d3d11</c>
    ///   2. **本身就是版本号**，可带 <c>ver</c> / <c>v</c> / <c>build</c> 之类前缀且至少两段数字：
    ///      <c>Ver2276.17.51.43</c>、<c>1.2.3</c>、<c>v2.0.1</c>、<c>22.22.2-6</c>
    ///
    ///      <c>Ver2276.17.51.43</c>、<c>1.2.3</c>、<c>v2.0.1</c>、<c>22.22.2-6</c>
    ///   3. **架构目录**：<c>x64</c> / <c>x86</c> / <c>Win32</c> / <c>arm64</c> 之类
    ///
    /// 第 2 条是补第 1 条的漏：子目录要是不带应用名（<c>Ver2276.17.51.43</c>），
    /// 光靠「父名 + 版本」就漏了。反过来 <c>PotPlayer</c> / <c>Corsair Device Control Service</c>
    /// 不是版本号，仍然按壳判 wide。
    ///
    /// 第 3 条单独看**原始目录名**：<c>NameKey.Normalize</c> 会把 <c>x64</c>/<c>x86</c> 当平台词
    /// 整段剥掉，归一化后是空串，走不到前两条。实测 `Intel\SUR\QUEENCREEK` 只有
    /// <c>x64</c> 和 <c>Updater</c> 两个子目录 —— 不认架构名就会判成「壳」，
    /// 再往上一层套一层，成了三层容器。
    /// </summary>
    private static bool IsLayoutDirName(string parentLeaf, string childLeaf)
    {
        // 架构名先看原文，归一化会把它们剥没
        var raw = childLeaf.Trim().ToLowerInvariant();
        if (ArchDirNames.Contains(raw))
            return true;

        var p = NameKey.Normalize(parentLeaf);
        var k = NameKey.Normalize(childLeaf);
        if (k.Length == 0)
            return false;

        // 判据 1：父名 + 数字开头
        if (p.Length > 0 && k.Length > p.Length
            && k.StartsWith(p, StringComparison.Ordinal)
            && char.IsDigit(k[p.Length]))
            return true;

        // 判据 2：整体是版本号。先剥可选前缀，再要求「数字.数字」至少一组，其余只能是数字/点/分隔符
        var s = k;
        foreach (var prefix in VersionPrefixes)
        {
            if (s.Length > prefix.Length
                && s.StartsWith(prefix, StringComparison.Ordinal)
                && char.IsDigit(s[prefix.Length]))
            {
                s = s[prefix.Length..];
                break;
            }
        }

        var seenDot = false;
        var digitRun = false;

        foreach (var ch in s)
        {
            if (char.IsDigit(ch))
            {
                digitRun = true;
                continue;
            }

            if (ch is '.' or '-' or '_')
            {
                if (ch == '.')
                {
                    if (!digitRun) return false;
                    seenDot = true;
                }

                digitRun = false;
                continue;
            }

            return false;
        }

        return seenDot && digitRun;
    }

    /// <summary>架构目录名。判 shell 时和版本号同等对待：父目录是安装根，不是壳。</summary>
    private static readonly HashSet<string> ArchDirNames = new(StringComparer.Ordinal)
    {
        "x64", "x86", "x32", "win32", "win64", "amd64", "arm64", "ia32", "i386", "ia64", "x86_64", "x86-64",
    };

    private static readonly string[] VersionPrefixes =
        ["version", "ver", "build", "rel", "bin", "app", "v"];

    /// <summary>
    /// 把一批产品名归族，互相包含的算一族，返回族数。
    ///
    /// 为什么必须归族：同一个产品在不同 exe 里写法不同 ——
    /// <c>Visual Studio</c> / <c>Microsoft® Visual Studio®</c> / <c>Visual Studio Setup</c>
    /// 归一化后互相包含，本质是一个产品。不合并就会把它们当成三个，把 VS 本体判成容器。
    /// </summary>
    private static int ProductFamilyCount(IReadOnlyList<string> productNames)
    {
        var merged = new List<string>();

        foreach (var name in productNames)
        {
            var key = NameKey.Normalize(name);
            if (key.Length == 0)
                continue;

            var index = merged.FindIndex(m =>
                m.Contains(key, StringComparison.Ordinal) ||
                key.Contains(m, StringComparison.Ordinal));

            if (index < 0)
                merged.Add(key);
        }

        return merged.Count;
    }

}
