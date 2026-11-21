using Panz.Core.Scan;

namespace Panz.Core.Rules;

/// <summary>单个目录的归类结果。</summary>
public readonly record struct LabeledDir(
    string Path,
    string App,
    string Label,
    string Category,
    long UniqueAlloc,
    long OwnAlloc,
    // 形态：app_cat / wide / nonapp / none。
    // none = 没有任何规则命中，也没被 nonapp 祖先覆盖 —— 按主体视图里「未归类」桶收的就是这一类。
    string Form);

/// <summary>一次归类的全部产出：逐目录结果 + 两张按名字聚合的表。</summary>
public sealed class LabelResult
{
    public required IReadOnlyDictionary<string, LabeledDir> ByPath { get; init; }
    public required IReadOnlyList<string> AppNames { get; init; }
    public required IReadOnlyList<string> CatNames { get; init; }
    public required IReadOnlyDictionary<string, long> AppAlloc { get; init; }
    public required IReadOnlyDictionary<string, long> CatAlloc { get; init; }

    /// <summary>path → 写进记录的应用名（含盘符根那条、含已删路径的预置）。</summary>
    public required IReadOnlyDictionary<string, string> AppLabelOf { get; init; }

    /// <summary>path → 类别（含已删路径的预置）。</summary>
    public required IReadOnlyDictionary<string, string> CategoryOf { get; init; }

    /// <summary>待补归属清单：没有应用归属的子树，只报最上面那一层。按占用降序，最多 300 条。</summary>
    public required IReadOnlyList<PendingItem> Pending { get; init; }

    /// <summary>
    /// 解析任意路径的归属 —— 包括本次没扫到的已删目录。
    /// **含逐级祖先回退**（与 PS 的 <c>Resolve-OwnName</c> 一致）：命中第一个非空名字就返回。
    ///
    /// ⚠️ 盘符根不参与回退。它那条「卷根散文件」只算自身净占用；
    /// 一旦让它当祖先，任何找不到归属的已删目录都会挂到它名下 ——
    /// 实测把 C:\Code + Videos 释放的 8.4 GB 显示成「pagefile 少了 9 GB」。
    /// </summary>
    public (string Label, string Category) Resolve(string path)
        => (ResolveOwn(AppLabelOf, path), ResolveOwn(CategoryOf, path));

    private static string ResolveOwn(IReadOnlyDictionary<string, string> names, string path)
    {
        var cursor = path;
        var guard = 0;

        while (cursor.Length > 0 && guard++ < 512)
        {
            if (!Labeler.IsVolumeRootPath(cursor)
                && names.TryGetValue(cursor, out var name)
                && name.Length > 0)
                return name;

            cursor = Labeler.ParentPathOf(cursor);
        }

        return string.Empty;
    }
}

/// <summary>
/// 归属赋值。**逐行移植 <c>build.ps1:802–1209</c> 的主循环与 <c>1337–1356</c> 的收尾**。
///
/// 判定顺序（少一步结果就不同）：
///   1. 父目录已封闭 → 应用名与类别**双双继承**，不再查映射表
///   2. 映射表精确 → pattern → 都没有再看是不是 wide 容器
///   3. 有应用名就封闭子树；wide 容器不封闭（子目录各自再判）
///   4. 无应用归属 → 类别留空（报表里归「无主」），子分类按路径关键词取（取不到继承父的）
///   5. 盘符根例外：记一条「卷根散文件」，**只进 label 不进 appName**，否则整盘都会被继承
///
/// ⚠️ 三条容易写错的地方：
///   · 预置：nonapp / 精确 app 规则要**在循环前**钉进 categoryOf 与 appLabelOf，
///     否则已删目录（不在本次 dirs 里）回退到盘符根，释放量在面板上凭空消失
///   · 「自身净占用」= 去重占用 − 直接子目录去重占用之和，负数截 0
///   · 应用只在自己的根上累加（子目录的量已经在根的子树值里，重复加就虚高）
/// </summary>
public static class Labeler
{
    /// <summary>
    /// 盘符根那条假主体的名字。它代表的是「直接落在 <c>C:\</c> 下、不属于任何目录的文件」
    /// （pagefile.sys / hiberfil.sys / DumpStack.log.tmp 这些），所以叫「卷根散文件」。
    /// 只记自身净占用，**不进 appName** —— 进了整盘都会被继承成它的子树。
    /// </summary>
    private const string VolumeRootFiles = "卷根散文件";

    public static LabelResult Run(
        IReadOnlyList<DirRec> dirs,
        AppMap map,
        IReadOnlyList<DirRec>? previous = null)
    {
        ArgumentNullException.ThrowIfNull(dirs);
        ArgumentNullException.ThrowIfNull(map);

        // 与 PS 的 Sort-Object 一致：按路径长度升序，**稳定排序**（等长保持原序）。
        // 顺序即父子先后 —— 父一定比子短，所以倒着走时子已经算完。
        var ascending = Enumerable.Range(0, dirs.Count)
            .OrderBy(i => dirs[i].Path.Length)
            .Select(i => dirs[i])
            .ToArray();

        var parentOf = new Dictionary<string, string>(ascending.Length, StringComparer.Ordinal);
        var childrenAlloc = new Dictionary<string, long>(StringComparer.Ordinal);
        var childrenLink = new Dictionary<string, long>(StringComparer.Ordinal);
        var childrenFiles = new Dictionary<string, long>(StringComparer.Ordinal);
        var childrenCloud = new Dictionary<string, long>(StringComparer.Ordinal);

        var appNameOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var sealedOf = new Dictionary<string, bool>(StringComparer.Ordinal);
        var appLabelOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var categoryOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var formOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var appCatMap = new Dictionary<string, string>(StringComparer.Ordinal);

        var appAlloc = new Dictionary<string, long>(StringComparer.Ordinal);
        var catAlloc = new Dictionary<string, long>(StringComparer.Ordinal);
        var catAppAlloc = new Dictionary<string, long>(StringComparer.Ordinal);

        // ---- 预置（必须在主循环之前）----
        // 类别表按映射表声明的全集起底：本次没用到的类目也要留着键，
        // 「无主」整块没记录到时它正是已删目录的归属。
        foreach (var cat in map.Categories)
            catAlloc.TryAdd(cat, 0);

        SeedNonApp(map, categoryOf);
        SeedAppExact(map, categoryOf, appLabelOf);

        // 已删目录：上一份有、这一份没有，且命中映射表 pattern 的路径也要有归属。
        // 不补的话它们回退到盘符根被挡 → 归属为空 → 掉进「无主」，
        // 释放量记到错误的应用头上（2026-10-21 实测：WindowsApps 三个被替换的旧版本包）。
        var goneRuleNames = new Dictionary<string, string>(StringComparer.Ordinal);
        if (previous is { Count: > 0 })
            SeedGone(map, dirs, previous, appLabelOf, categoryOf, goneRuleNames);

        // ---- 第一遍：父路径 + 直接子目录聚合 ----
        foreach (var dir in ascending)
        {
            var path = dir.Path;
            var unique = dir.UniqueAlloc;
            var parent = ParentPathOf(path);
            parentOf[path] = parent;

            if (parent.Length == 0)
                continue;

            Add(childrenAlloc, parent, unique);
            if (dir.Link != 0) Add(childrenLink, parent, dir.Link);
            if (dir.FileCount != 0) Add(childrenFiles, parent, dir.FileCount);
            if (dir.CloudBytes != 0) Add(childrenCloud, parent, dir.CloudBytes);
        }

        // ---- 第二遍：主循环 ----
        var labeled = new Dictionary<string, LabeledDir>(ascending.Length, StringComparer.Ordinal);

        foreach (var dir in ascending)
        {
            var path = dir.Path;
            var alloc = dir.UniqueAlloc;
            var parent = parentOf[path];

            var parentApp = parent.Length > 0 && appNameOf.TryGetValue(parent, out var pa) ? pa : string.Empty;
            var parentSealed = parent.Length > 0 && sealedOf.TryGetValue(parent, out var ps) && ps;

            var appName = parentApp;
            var isAppRoot = false;
            var ruleCategory = string.Empty;

            if (!parentSealed && map.Loaded)
            {
                var rule = map.Match(path);
                if (rule is { } r)
                {
                    appName = r.App;
                    if (appName.Length > 0 && appName != parentApp)
                        isAppRoot = true;

                    if (appName.Length > 0 && r.Cat.Length > 0)
                    {
                        // 应用类别取该应用**第一条**带 cat 的规则（载入时已钉住），
                        // 不随遍历顺序变。直接写 r.Cat 会让同一应用的多条规则互相覆盖。
                        var pinned = map.CategoryOfApp(appName);
                        appCatMap[appName] = pinned ?? r.Cat;
                    }

                    if (appName.Length == 0 && r.Cat.Length > 0)
                        ruleCategory = r.Cat;
                }
                else if (map.IsContainer(path))
                {
                    // 容器本身不是主体，也不封闭子树
                    appName = string.Empty;
                }
            }

            sealedOf[path] = appName.Length > 0;
            appNameOf[path] = appName;

            // 盘符根的直接文件（pagefile.sys 等）：有去处但不让子目录继承。
            var recordApp = appName;
            var isVolumeRoot = IsVolumeRootPath(path);
            if (isVolumeRoot && appName.Length == 0)
            {
                recordApp = VolumeRootFiles;
                // 归「其他」，不是「系统组件」：这里装的是 pagefile / hiberfil / DumpStack 这类
                // 直接躺在盘根下的运行时文件，既不是 C:\Windows 那套组件，也不是能随手清的缓存。
                appCatMap.TryAdd(recordApp, AppMap.CategoryOther);
            }

            appLabelOf[path] = recordApp;

            var parentCategory = parent.Length > 0 && categoryOf.TryGetValue(parent, out var pc) ? pc : string.Empty;

            string category;

            if (parentSealed && parentCategory.Length > 0)
            {
                // 归类即封闭：被封的不只是应用名，类别也一样
                category = parentCategory;
            }
            else if (appName.Length > 0 && appCatMap.TryGetValue(appName, out var appCat))
            {
                category = appCat;
            }
            else if (ruleCategory.Length > 0)
            {
                // 映射表只给了类别：只作用于这一层，不往子目录继承
                category = ruleCategory;
            }
            else if (recordApp.Length > 0 && recordApp != appName
                     && appCatMap.TryGetValue(recordApp, out var rootCat))
            {
                // 盘符根：appName 是空的，recordApp 却是「卷根散文件」。
                // 类别必须跟着 recordApp 走（系统组件），不能因为 appName 为空就掉进「无主」——
                // 掉了的话按类别视图里「无主」大字会比三个形态行多出一块（卷根那 2.27 GB），
                // 而「卷根散文件」这个主体在类别视图里彻底看不见（2026-11-02 用户报的）。
                category = rootCat;
            }
            else if (appName.Length == 0)
            {
                // 无主目录（含 wide 容器那一层）：它的散文件必须有去处，否则 Σ类别 与整盘对不上
                // （实测差 3.6 GB 的那个录屏）。类别记空串 —— 表里没有「无主」这个分类了。
                category = AppMap.CategoryNone;
            }
            else
            {
                // 有应用名但映射表没配类别：按路径关键词猜一次
                category = CategoryTable.FromPath(path);
                if (category == AppMap.CategoryOther && parentCategory.Length > 0)
                    category = parentCategory;
                appCatMap.TryAdd(appName, category);
            }

            categoryOf[path] = category;

            // 形态：连规则都没命中的目录记 none —— 「按主体」视图里「未归类」桶收的就是这一类。
            // nonapp 向下传染（Temp 判杂项，它整棵子树都是杂项）；wide **不**传染，子目录本来就要各自判。
            string form;
            if (appName.Length > 0)
                form = "app_cat";
            else if (map.Loaded && map.IsContainer(path))
                form = "wide";
            else if (map.Loaded && map.IsNonAppDeclared(path))
                form = "nonapp";
            else if (parent.Length > 0 && formOf.TryGetValue(parent, out var pf) && pf == "nonapp")
                form = "nonapp";
            // 父目录已经是散目录 → 整棵封闭，子孙一律跟着算散目录（不再单独判）。
            // 「封闭」的意思是：子孙不会再被拎出来问一遍，它们只是父目录那条的明细。
            // 自身有规则命中的除外（上面几支先命中，用户/指纹说了算）。
            else if (parent.Length > 0 && formOf.TryGetValue(parent, out var pfs) && pfs == "scatter")
                form = "scatter";
            // 没有规则命中、且小于待复核门槛 → 零散目录。
            //
            // **只有父目录是 wide / scatter 时才算**。其余三种父形态都「已经封闭」：
            //   · app_cat / nonapp —— 子树有主了，子孙各有归属，不该再单独冒出来
            //     （app 靠 appName 继承、nonapp 靠上一支传染，本来就到不了这里；
            //       这一条兜的是卷根那种「形态是 app_cat、但应用名不外传」的假主体）
            //   · none —— 父自己还在待复核里，那行显示的就是整棵子树，
            //     子目录再算一遍等于同一块钱数两遍（1 KB 门槛下实测三万多条）
            //
            // 门槛跟待复核那条共用（1 MB），不跟采集门槛走 —— 两件事：
            // 一个决定「扫多细」，一个决定「多小就不必问人」。
            //
            // 比的是 Bulk（Size 与去重占用取大者），**不是裸 Size**：界面「零散目录」这一栏
            // 显示的是占用，按 Size 判会让 1.2 MB 的目录混进来，跟悬停写的「每个都不到 1 MB」
            // 自相矛盾（2026-11-21 用户报的）。用 Bulk 而不是裸 Alloc，是为了不漏掉云占位目录。
            else if (dir.Bulk < PendingScan.MinPendingBytes
                     && ParentAllowsScatter(parent, formOf))
                form = "scatter";
            else
                form = "none";

            formOf[path] = form;

            var ownAlloc = alloc - Get(childrenAlloc, path);
            if (ownAlloc < 0) ownAlloc = 0;

            if (category.Length > 0)
            {
                Add(catAlloc, category, ownAlloc);
                Add(catAppAlloc, category + "#" + recordApp, ownAlloc);
            }

            // 应用只在自己的根上累加：子目录的量已含在根的子树值里
            if (isAppRoot)
                Add(appAlloc, appName, alloc);

            // 卷根只记自身净占用：它的子树就是整张盘
            if (isVolumeRoot && recordApp == VolumeRootFiles)
                Add(appAlloc, VolumeRootFiles, ownAlloc);

            labeled[path] = new LabeledDir(path, appName, recordApp, category, alloc, ownAlloc, form);
        }

        // 占用归零的应用不进清单（PS 在算完嵌套扣除后做这一步；嵌套在当前封闭规则下恒空）
        var appNames = appAlloc.Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Select(kv => kv.Key)
            .ToList();

        // 整块删光的应用要留在清单里，占用记 0。
        // 不补：差异层给已删目录找归属时下标查不到，退回 -1 → 面板显示成「非应用目录」，
        // 还挂在它原来的类别下（2026-10-17：回收站清空后出现在「系统组件 → 未归入应用的目录」）。
        foreach (var name in CollectGoneApps(map, dirs, previous, goneRuleNames))
        {
            if (appAlloc.TryGetValue(name, out var alloc) && alloc > 0)
                continue;

            appAlloc[name] = 0;
            appNames.Add(name);
        }

        var catNames = catAlloc.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).ToArray();

        // 待补归属：放在最后，因为要看完整的归属表（含已删路径的预置）
        var pending = PendingScan.Run(
            ascending, parentOf, childrenAlloc, appLabelOf, categoryOf, map);

        return new LabelResult
        {
            ByPath = labeled,
            AppNames = appNames,
            CatNames = catNames,
            AppAlloc = appAlloc,
            CatAlloc = catAlloc,
            AppLabelOf = appLabelOf,
            CategoryOf = categoryOf,
            Pending = pending,
        };
    }

    /// <summary>
    /// 已删路径补归属：上一份有、这一份没有、且命中映射表（含 pattern）的路径。
    ///
    /// 只处理「上一份有、这一份没有」，所以绝不会影响任何现存目录的判定。
    /// 与 PS 一致：只补 <c>appLabelOf</c> 与 <c>categoryOf</c>，不碰 <c>appNameOf</c>。
    /// </summary>
    private static void SeedGone(
        AppMap map,
        IReadOnlyList<DirRec> dirs,
        IReadOnlyList<DirRec> previous,
        Dictionary<string, string> appLabelOf,
        Dictionary<string, string> categoryOf,
        Dictionary<string, string> goneRuleNames)
    {
        if (!map.Loaded)
            return;

        var currentKeys = new HashSet<string>(dirs.Count, StringComparer.Ordinal);
        foreach (var dir in dirs)
            currentKeys.Add(dir.Path.ToLowerInvariant());

        foreach (var prev in previous)
        {
            var path = prev.Path;
            if (currentKeys.Contains(path.ToLowerInvariant()))
                continue;
            if (appLabelOf.ContainsKey(path))
                continue;

            if (map.Match(path) is not { } rule || rule.App.Length == 0)
                continue;

            appLabelOf[path] = rule.App;

            // 类别优先取「该应用被钉住的那条」，其次才是这条规则自己写的
            var cat = map.CategoryOfApp(rule.App) ?? rule.Cat;
            if (cat.Length == 0)
                continue;

            categoryOf.TryAdd(path, cat);
            goneRuleNames[rule.App] = cat;
        }
    }

    /// <summary>
    /// 已删应用名单：映射表里「上一份还在、这一份整块没了」的精确规则 + pattern 命中的已删路径。
    /// 按名字排序后返回，避免哈希顺序影响「占用都是 0」时的并列排序。
    /// </summary>
    private static IEnumerable<string> CollectGoneApps(
        AppMap map,
        IReadOnlyList<DirRec> dirs,
        IReadOnlyList<DirRec>? previous,
        Dictionary<string, string> goneRuleNames)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in goneRuleNames.Keys)
            names.Add(name);

        if (previous is not { Count: > 0 })
            return names;

        var prevPaths = new HashSet<string>(previous.Count, StringComparer.Ordinal);
        foreach (var dir in previous)
            prevPaths.Add(dir.Path);

        var curPaths = new HashSet<string>(dirs.Count, StringComparer.Ordinal);
        foreach (var dir in dirs)
            curPaths.Add(dir.Path);

        // ⚠️ 这里用的是**精确字符串**比较（与 PS 逐字一致）。
        // 快照路径是 `C:\...`、映射表键是小写 `c:\...`，所以这一支实际上很少命中 ——
        // 真正的补回靠上面 goneRuleNames。照抄不改：改了会让历史快照清单多出应用。
        foreach (var (path, rule) in map.ExactAppRules)
            if (prevPaths.Contains(path) && !curPaths.Contains(path))
                names.Add(rule.App);

        return names;
    }

    /// <summary>
    /// nonapp 规则：类别钉空串（无主），**无论本次是否记录到该目录**。
    /// 现存目录在后面主循环里会用同样的值覆盖回去。
    /// </summary>
    private static void SeedNonApp(
        AppMap map,
        Dictionary<string, string> categoryOf)
    {
        if (!map.Loaded)
            return;

        // 只按**精确路径**规则预置（与 PS 一致：$mapNonApp.Keys 不含 pattern）。
        // 遍历的是映射表的键而不是本次扫到的目录 —— 已删目录也要有归属。
        foreach (var path in map.NonAppExactPaths)
            categoryOf.TryAdd(path, AppMap.CategoryNone);
    }

    /// <summary>精确 app 规则：只钉 appLabel 与类别，**不碰 appName**（现存目录的判定顺序不变）。</summary>
    private static void SeedAppExact(
        AppMap map,
        Dictionary<string, string> categoryOf,
        Dictionary<string, string> appLabelOf)
    {
        if (!map.Loaded)
            return;

        foreach (var (path, rule) in map.ExactAppRules)
        {
            if (!appLabelOf.ContainsKey(path))
                appLabelOf[path] = rule.App;
            if (!categoryOf.ContainsKey(path))
                categoryOf[path] = rule.Cat;
        }
    }

    /// <summary>与 PS 内联版一致的父路径推导：盘符根没有父，<c>C:\Windows</c> 的父是 <c>C:\</c>。</summary>
    internal static string ParentPathOf(string path)
    {
        if (path.Length <= 3)
            return string.Empty;

        var slash = path.LastIndexOf('\\');
        if (slash == 2) return path[..3];
        if (slash > 2) return path[..slash];
        return string.Empty;
    }

    internal static bool IsVolumeRootPath(string path)
        => path.Length == 2 ? path[1] == ':' : path.Length == 3 && path[1] == ':' && path[2] == '\\';

    /// <summary>
    /// 父目录的形态允不允许子目录成为「零散目录」。
    ///
    /// 只有 **wide（容器）** 和 **scatter（散目录自己）** 允许：
    ///   · wide —— 容器的语义就是「子目录各自判」，它自己只占自己的散文件
    ///   · scatter —— 散目录向下封闭，子孙只是它的明细
    /// 其余三种都算「已封闭」，子目录不再单独记散目录：
    ///   · app_cat / nonapp —— 子树有主
    ///   · none —— 父还在待复核里，整棵子树由父那一行代表
    ///
    /// **盘符根例外**：它的形态是 app_cat，但那个 app 是「卷根散文件」—— 只统计直接落在
    /// <c>C:\</c> 下的散文件，**不含任何子目录**。所以 <c>C:\tmp</c>、<c>C:\Recovery</c>
    /// 这种根下的小目录既没进「卷根散文件」，也没人认领，必须还能算散目录。
    /// </summary>
    private static bool ParentAllowsScatter(string parent, Dictionary<string, string> formOf)
    {
        if (parent.Length == 0 || IsVolumeRootPath(parent))
            return true;

        return formOf.TryGetValue(parent, out var pf) && (pf == "wide" || pf == "scatter");
    }

    private static void Add(Dictionary<string, long> map, string key, long value)
    {
        CollectionsMarshal.GetValueRefOrAddDefault(map, key, out _) += value;
    }

    private static long Get(Dictionary<string, long> map, string key)
        => map.TryGetValue(key, out var v) ? v : 0;
}
