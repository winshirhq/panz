using System.Text;

namespace Panz.Core.Store;

/// <summary>一次快照的三视图聚合（按主体 / 按类别）。</summary>
public sealed class SnapshotView
{
    public required string Root { get; init; }

    /// <summary>总去重占用 = C:\ 的 alloc = Σ 所有目录 ownAlloc。</summary>
    public required long TotalAlloc { get; init; }
    public required long TotalFiles { get; init; }

    /// <summary>
    /// 硬链接合计（Σ ownLink）。概览那张「目录树合计」卡片要显示「按路径 X，其中硬链接 Y」——
    /// 以前这两个数是页面遍历全量 dirs 累加出来的，目录树改成按需之后首屏没有 dirs，整张卡片就消失了
    /// （2026-11-10 用户报「这里怎么少个卡片」）。合计由这里给，跟 dirs 在不在无关。
    /// </summary>
    public required long TotalLink { get; init; }
    public required IReadOnlyList<AppView> Apps { get; init; }

    /// <summary>
    /// 三个固定桶（app_id 为空的目录按形态分家）。三者之和 == 老版本那个「非应用目录」桶，
    /// 所以 <c>Σ apps.alloc + 三桶.alloc == TotalAlloc</c> 这条恒等式照旧成立。
    /// 三个都用自身口径（ownAlloc）—— 用子树口径会和已归到应用里的子目录重复计。
    /// </summary>
    /// <remarks>未归类：没有任何规则命中（形态 none）。</remarks>
    public required AppView Unclassified { get; init; }

    /// <remarks>容器：形态 wide，自身不归属，子目录各自判。</remarks>
    public required AppView Containers { get; init; }

    /// <remarks>杂项：形态 nonapp，不归任何主体，整棵封闭。</remarks>
    public required AppView Misc { get; init; }

    /// <remarks>
    /// 零散目录：没有规则命中、且小于待复核门槛（1 MB）的目录。
    /// 采集门槛调到 1 KB 之后这类目录有几万个，全塞进「未归类」会把真正需要人判的那几条淹掉。
    /// 按类别视图里它算「无主」的一部分（没有类别，自然落进残差）。
    /// </remarks>
    public required AppView Scatter { get; init; }
    public required IReadOnlyList<CatView> Cats { get; init; }

    /// <summary>目录树（全量，前端按需展开；parent 用路径，卷根为空）。</summary>
    public required IReadOnlyList<DirNode> Tree { get; init; }
}

/// <summary>目录树的一个节点（六字段 + 归属）。</summary>
public sealed record DirNode(
    string Path,
    string ParentPath,
    long Alloc,
    long Link,
    long SelfAlloc,
    int FileCount,
    long CloudCount,
    long Delta,
    int ChildDirs,
    string AppId,
    string CategoryId,
    // 面板兼容层（14 项老布局）要的字段；三视图自身不用。全放末尾，不动既有构造点。
    long Size = 0,
    bool Denied = false,
    long OwnLink = 0,
    int OwnFiles = 0,
    long OwnCloud = 0,
    long OwnDelta = 0,
    // 形态（app_cat / wide / nonapp / none）。「按主体」视图靠它把没归属的目录分成三个桶：
    // 容器（wide）/ 杂项（nonapp）/ 未归类（none）。放末尾，不动既有构造点。
    string Form = "",
    // 自己枚举失败（不传播）。Denied 是传播值 —— 两者用途不同：
    // Denied 标「占用」列（父级也偏小），SelfDenied 标「自身占用」列（父级自己的文件读得到）。
    bool SelfDenied = false);

/// <summary>按主体的一行（六字段）。</summary>
public sealed class AppView
{
    public required string App { get; init; }
    public required string Cat { get; init; }

    /// <summary>占用 = 应用根目录的子树去重占用之和（对齐 PS appAlloc：应用只在自己的根累加）。</summary>
    public required long Alloc { get; init; }

    /// <summary>自身占用 = 应用覆盖目录的 ownAlloc 之和。</summary>
    public required long SelfAlloc { get; init; }
    public required long OwnLink { get; init; }
    public required long OwnFiles { get; init; }
    public required long OwnCloud { get; init; }
    public required long OwnDelta { get; init; }

    /// <summary>
    /// 该应用的顶层目录 —— 「父目录归属不同」的那些。前端点开应用行展开的就是这些。
    /// 归类即封闭，所以根以下不会再冒出别的应用，这一层足够回答「它到底占了哪几个位置」。
    /// </summary>
    public required IReadOnlyList<AppRoot> Roots { get; init; }

    /// <summary>
    /// 这一组覆盖的目录行数。只用来告诉页面「这一行能不能展开」（0 = 叶子，不画箭头）——
    /// 按需展开时页面还没有目录行，光看 children 分不出「没有」和「还没拉」。
    /// </summary>
    public long DirCount { get; init; }

    /// <summary>这一组里有读不到的目录（子树口径）。页面给「占用」列标黄用。</summary>
    public bool HasDenied { get; init; }
}

/// <summary>应用的顶层目录。只带前端展开时要显示的三列，不复制整棵子树。</summary>
public sealed record AppRoot(string Path, long Alloc, int Files);

/// <summary>按类别的一行（自身口径六字段）。</summary>
public sealed class CatView
{
    public required string Cat { get; init; }
    public required long SelfAlloc { get; init; }
    public required long OwnLink { get; init; }
    public required long OwnFiles { get; init; }
    public required long OwnCloud { get; init; }
    public required long OwnDelta { get; init; }

    /// <summary>该类别覆盖的目录行数，只给页面判「能不能展开」（跟 AppView.DirCount 同理）。</summary>
    public long DirCount { get; init; }

    public bool HasDenied { get; init; }
}

/// <summary>
/// 三视图聚合。读一份快照的 <c>dir_metrics</c> + <c>dir_attribution</c>，
/// 按应用 / 按类别分组求和（自身口径），产出 <see cref="SnapshotView"/>。
///
/// 口径（对齐 PS build.ps1）：
///   · 应用「占用」= 应用根目录子树去重占用之和；盘符根（「卷根散文件」）特例 = 自身净占用
///   · 应用/类别的其余字段 = 覆盖目录的 own_*（自身口径）之和 —— 自身口径不重不漏，全盘合计恒等于根
///   · 恒等式：Σ apps.alloc == TotalAlloc；Σ apps.self_alloc == Σ cats.self_alloc == TotalSelfAlloc
/// </summary>
public static class ViewBuilder
{
    public static SnapshotView Build(Store store, long snapshotId)
    {
        // orderById：只要父先于子，不需要字典序。8.3 万行按 path 排序比按 dir_id 多花 95 ms
        // （2026-11-10 实测），而这里全程按 parent_id 索引回填，跟路径顺序无关。
        // 两段分开计时：读库（含 attr 解析）和建树。600 ms 到底是查得慢还是算得慢，
        // 不看这个就只能猜（2026-11-18 优化前加的）。
        var __sw = System.Diagnostics.Stopwatch.StartNew();
        var __mem0 = Core.Diagnostics.ErrorLog.MemMb();
        var __a0 = Core.Diagnostics.ErrorLog.AllocMb();
        var rows = store.ReadSnapshotDirs(snapshotId, orderById: true);
        var __tRead = __sw.ElapsedMilliseconds;
        var __memRead = Core.Diagnostics.ErrorLog.MemMb();
        var __aRead = Core.Diagnostics.ErrorLog.AllocMb();

        var apps = new Dictionary<string, AppAcc>(StringComparer.Ordinal);
        var cats = new Dictionary<string, CatAcc>(StringComparer.Ordinal);
        var unclassified = new AppAcc { Cat = NonAppDisplay };
        var containers = new AppAcc { Cat = NonAppDisplay };
        var misc = new AppAcc { Cat = NonAppDisplay };
        var scatter = new AppAcc { Cat = NonAppDisplay };

        // 每个目录有几个直接子目录。按 parent_id 数一遍就够 ——
        // 原来是「树建完再拿 ParentPath 反查 pathIndex 逐条回填」，回填那一步要给
        // 四万多个有子目录的节点各做一次 record with（整条记录重新分配 + 再拷一遍字符串引用）。
        var childCount = new Dictionary<long, int>(rows.Count);
        foreach (var r in rows)
        {
            if (r.ParentId is { } parentId)
                childCount[parentId] = childCount.GetValueOrDefault(parentId) + 1;
        }

        var dirIndex = new Dictionary<long, int>(rows.Count);   // dir_id -> tree 下标
        var tree = new List<DirNode>(rows.Count);
        var rootsByApp = new Dictionary<string, List<AppRoot>>(StringComparer.OrdinalIgnoreCase);

        long totalAlloc = 0;
        long totalFiles = 0;
        long totalLink = 0;
        string root = string.Empty;

        foreach (var r in rows)
        {
            // rows 按 dir_id 排序（父一定是先建出来的，见 ReadSnapshotDirs 的 orderById 注释），父一定排在子前面 ——
            // 所以父的节点已经在 tree 里，父路径直接取它，不用再维护一张 dirId -> path 的反查表。
            var parentIdx = r.ParentId is { } pid && dirIndex.TryGetValue(pid, out var pi) ? pi : -1;
            var parentPath = parentIdx >= 0 ? tree[parentIdx].Path : string.Empty;

            if (r.ParentId is null)
            {
                root = r.Path;
                totalAlloc = r.Alloc;
                totalFiles = r.FileCount;
            }

            totalLink += r.OwnLink;

            // 类别聚合：只收**有类别**的目录。空串 = 没有类别（「无主」那一档），不进 cats ——
            // 前端按「类别下标 < 0」自己合成那一行，CLI 那边用三个桶的 SelfAlloc 补齐。
            // 聚合行（主体 / 类别 / 形态桶）的「无权限」标记。
            // 一律用传播后的 Denied —— 这一组的总数确实缺了禁区那部分。
            // **只有卷根那条例外**：「卷根散文件」这个主体的目录就是 C:// 本身，
            // 而 C:// 的 Denied 来自整盘所有子目录（Windows / System Volume Information…），
            // 传上来会让它永远标黄；可它的几 GB 是根目录下的散文件，那些字节读得清清楚楚。
            // 所以卷根那条只看它自己读不读得到（2026-11-18 用户指出）。
            var aggDenied = parentIdx < 0 ? r.SelfDenied : r.Denied;

            if (r.CategoryId.Length > 0)
            {
                if (!cats.TryGetValue(r.CategoryId, out var cat))
                    cats[r.CategoryId] = cat = new CatAcc();
                cat.Add(r.SelfAlloc, r.OwnLink, r.OwnFiles, r.OwnCloud, r.OwnDelta, aggDenied);
            }

            var appId = r.AppId ?? string.Empty;

            if (appId.Length == 0)
            {
                // 无应用归属：按形态分进三个桶，占用用自身口径（没有子树根的概念）。
                // 老库只有 wide / nonapp 两态（那时「未归类」也写成 nonapp），所以旧快照会全落进杂项桶 ——
                // 想看准确分布得重算归属（Reclassify）。
                var bucket = r.Form switch
                {
                    "wide" => containers,
                    "nonapp" => misc,
                    "scatter" => scatter,
                    _ => unclassified,
                };
                bucket.AddOwn(r.SelfAlloc, r.OwnLink, r.OwnFiles, r.OwnCloud, r.OwnDelta, aggDenied);
                bucket.AddAlloc(r.SelfAlloc);
            }
            else
            {
                if (!apps.TryGetValue(appId, out var app))
                    apps[appId] = app = new AppAcc();
                app.Cat ??= r.CategoryId;
                app.AddOwn(r.SelfAlloc, r.OwnLink, r.OwnFiles, r.OwnCloud, r.OwnDelta, aggDenied);
            }

            // 应用根 = 父目录不属于同一应用（或没有父）。
            // 盘符根（「卷根散文件」）特例：占用 = 自身净占用。
            var parentApp = parentIdx >= 0 ? tree[parentIdx].AppId : string.Empty;
            if (appId.Length > 0 && !string.Equals(parentApp, appId, StringComparison.OrdinalIgnoreCase))
            {
                if (apps.TryGetValue(appId, out var acc))
                    acc.AddAlloc(parentIdx < 0 ? r.SelfAlloc : r.Alloc);

                if (!rootsByApp.TryGetValue(appId, out var list))
                    rootsByApp[appId] = list = [];
                list.Add(new AppRoot(r.Path, r.Alloc, r.FileCount));
            }

            dirIndex[r.DirId] = tree.Count;
            tree.Add(new DirNode(
                r.Path,
                parentPath,
                r.Alloc,
                r.Link,
                r.SelfAlloc,
                r.FileCount,
                r.CloudCount,
                r.Delta ?? 0,
                childCount.GetValueOrDefault(r.DirId),
                appId,
                r.CategoryId,
                r.Size,
                r.Denied,
                r.OwnLink,
                r.OwnFiles,
                r.OwnCloud,
                r.OwnDelta ?? 0,
                r.Form,
                r.SelfDenied));
        }

        Core.Diagnostics.ErrorLog.Note("view-timing",
            $"#{snapshotId} rows={rows.Count} read={__tRead} build={__sw.ElapsedMilliseconds - __tRead} ms "
            + $"mem={__mem0}→{__memRead}→{Core.Diagnostics.ErrorLog.MemMb()} MB "
            + $"alloc={__a0}→{__aRead}→{Core.Diagnostics.ErrorLog.AllocMb()} MB");

        return new SnapshotView
        {
            Root = root,
            TotalAlloc = totalAlloc,
            TotalFiles = totalFiles,
            TotalLink = totalLink,
            Apps = apps.OrderByDescending(a => a.Value.Alloc)
                .Select(kv => new AppView
                {
                    App = kv.Key,
                    Cat = kv.Value.Cat ?? string.Empty,
                    Alloc = kv.Value.Alloc,
                    SelfAlloc = kv.Value.SelfAlloc,
                    OwnLink = kv.Value.OwnLink,
                    OwnFiles = kv.Value.OwnFiles,
                    OwnCloud = kv.Value.OwnCloud,
                    OwnDelta = kv.Value.OwnDelta,
                    // 按占用降序：用户点开应用是想看「大头在哪」，
                    // 按路径字典序会把 C://Windows（26 GB）排在一堆几十 MB 的目录后面
                    Roots = rootsByApp.TryGetValue(kv.Key, out var rl)
                        ? rl.OrderByDescending(r => r.Alloc).ToList()
                        : [],
                    DirCount = kv.Value.Dirs,
                    HasDenied = kv.Value.HasDenied,
                }).ToList(),
            Unclassified = Bucket("未归类", unclassified),
            Containers = Bucket("容器", containers),
            Misc = Bucket("杂项", misc),
            Scatter = Bucket("零散目录", scatter),
            Cats = cats.OrderByDescending(c => c.Value.SelfAlloc)
                .Select(kv => new CatView
                {
                    Cat = kv.Key,
                    SelfAlloc = kv.Value.SelfAlloc,
                    OwnLink = kv.Value.OwnLink,
                    OwnFiles = kv.Value.OwnFiles,
                    OwnCloud = kv.Value.OwnCloud,
                    OwnDelta = kv.Value.OwnDelta,
                    DirCount = kv.Value.Dirs,
                    HasDenied = kv.Value.HasDenied,
                }).ToList(),
            Tree = tree,
        };
    }

    /// <summary>
    /// 三个桶的类别**显示名**。数据上它们没有类别（<see cref="Panz.Core.Rules.AppMap.CategoryNone"/>），
    /// 这个名字只在 CLI 打印时用，不参与任何判断。
    /// </summary>
    private const string NonAppDisplay = "无主";

    /// <summary>三个固定桶共用：自身口径，不挂 Roots。</summary>
    private static AppView Bucket(string name, AppAcc acc) => new()
    {
        App = name,
        Cat = acc.Cat ?? NonAppDisplay,
        Alloc = acc.Alloc,
        SelfAlloc = acc.SelfAlloc,
        OwnLink = acc.OwnLink,
        OwnFiles = acc.OwnFiles,
        OwnCloud = acc.OwnCloud,
        OwnDelta = acc.OwnDelta,
        // 不给 Roots：桶行用的是自身口径（Σ 无归属目录的 ownAlloc）。一旦展开成子树
        // （alloc 是含子树的口径），父行 2.79 GB 子项 34.5 GB，用户会直接判定这是 bug。
        Roots = [],
        DirCount = acc.Dirs,
    };

    /// <summary>
    /// 把视图序列化成 JSON（panzcli <c>view --json</c> / 面板数据层用）。
    /// 手动拼（不用 System.Text.Json 反射序列化）：App 是 NativeAOT，反射序列化会被裁掉；
    /// 手拼也对齐了 Store/ totalsJson 的既有做法。非 ASCII（中文路径）原样输出，不转义。
    ///
    /// <c>tree</c> 只输出卷根的直接子目录（depth=1，不含卷根自身）：alloc 倒序、同 alloc 按 path 升序、
    /// **不限条数**。更深层目录用 panzcli <c>tree</c> 按路径一层层展开（不再整棵目录树塞进这里）。
    /// </summary>
    public static string ToJson(SnapshotView view)
    {
        var sb = new StringBuilder(1 << 16);
        sb.Append("{\"root\":").Append(J(view.Root));
        sb.Append(",\"totalAlloc\":").Append(view.TotalAlloc);
        sb.Append(",\"totalFiles\":").Append(view.TotalFiles);

        sb.Append(",\"apps\":[");
        for (var i = 0; i < view.Apps.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var a = view.Apps[i];
            sb.Append("{\"app\":").Append(J(a.App));
            sb.Append(",\"cat\":").Append(J(a.Cat));
            sb.Append(",\"alloc\":").Append(a.Alloc);
            sb.Append(",\"selfAlloc\":").Append(a.SelfAlloc);
            sb.Append(",\"ownLink\":").Append(a.OwnLink);
            sb.Append(",\"ownFiles\":").Append(a.OwnFiles);
            sb.Append(",\"ownCloud\":").Append(a.OwnCloud);
            sb.Append(",\"ownDelta\":").Append(a.OwnDelta);
            AppendRoots(sb, a.Roots);
            sb.Append('}');
        }
        sb.Append(']');

        sb.Append(",\"buckets\":[");
        AppendBucket(sb, view.Unclassified, 0);
        AppendBucket(sb, view.Containers, 1);
        AppendBucket(sb, view.Misc, 2);
        AppendBucket(sb, view.Scatter, 3);
        sb.Append(']');

        sb.Append(",\"cats\":[");
        for (var i = 0; i < view.Cats.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var c = view.Cats[i];
            sb.Append("{\"cat\":").Append(J(c.Cat));
            sb.Append(",\"selfAlloc\":").Append(c.SelfAlloc);
            sb.Append(",\"ownLink\":").Append(c.OwnLink);
            sb.Append(",\"ownFiles\":").Append(c.OwnFiles);
            sb.Append(",\"ownCloud\":").Append(c.OwnCloud);
            sb.Append(",\"ownDelta\":").Append(c.OwnDelta);
            sb.Append('}');
        }
        sb.Append(']');

        sb.Append(",\"tree\":[");
        var top = TopLevelDirs(view);
        for (var i = 0; i < top.Count; i++)
        {
            if (i > 0) sb.Append(',');
            AppendTreeRow(sb, top[i]);
        }
        sb.Append(']');
        sb.Append('}');

        return sb.ToString();
    }

    /// <summary>
    /// 卷根的直接子目录（depth=1，不含卷根自身）：<c>alloc</c> 倒序、同 alloc 按 <c>path</c> 升序、不限条数。
    /// <c>view --json</c> 的 <c>tree[]</c> 与 panzcli <c>tree</c> 的顶层默认输出共用这一口径。
    /// </summary>
    public static IReadOnlyList<DirNode> TopLevelDirs(SnapshotView view)
    {
        var list = new List<DirNode>();
        foreach (var node in view.Tree)
        {
            if (string.Equals(node.ParentPath, view.Root, StringComparison.OrdinalIgnoreCase))
                list.Add(node);
        }
        list.Sort(static (a, b) =>
        {
            var c = b.Alloc.CompareTo(a.Alloc);
            return c != 0 ? c : string.CompareOrdinal(a.Path, b.Path);
        });
        return list;
    }

    /// <summary>
    /// 一条目录树行的 JSON（<c>view --json</c> 的 <c>tree[]</c> 与 panzcli <c>tree</c> 的 <c>items</c>/<c>children</c>
    /// 共用同一形状）：<c>path/parent/alloc/link/selfAlloc/files/cloud/delta/childDirs/app/cat/denied/selfDenied</c>；
    /// 路径按当前用户主目录折叠成 <c>~</c>（同其它 CLI 输出）。
    /// </summary>
    public static void AppendTreeRow(StringBuilder sb, DirNode n)
    {
        sb.Append("{\"path\":").Append(J(FoldHome(n.Path)));
        sb.Append(",\"parent\":").Append(J(FoldHome(n.ParentPath)));
        sb.Append(",\"alloc\":").Append(n.Alloc);
        sb.Append(",\"link\":").Append(n.Link);
        sb.Append(",\"selfAlloc\":").Append(n.SelfAlloc);
        sb.Append(",\"files\":").Append(n.FileCount);
        sb.Append(",\"cloud\":").Append(n.CloudCount);
        sb.Append(",\"delta\":").Append(n.Delta);
        sb.Append(",\"childDirs\":").Append(n.ChildDirs);
        sb.Append(",\"app\":").Append(J(n.AppId));
        sb.Append(",\"cat\":").Append(J(n.CategoryId));
        sb.Append(",\"denied\":").Append(n.Denied ? "true" : "false");
        sb.Append(",\"selfDenied\":").Append(n.SelfDenied ? "true" : "false");
        sb.Append('}');
    }

    /// <summary>单条目录树行的 JSON 字符串（同 <see cref="AppendTreeRow"/>）。</summary>
    public static string TreeRowJson(DirNode n)
    {
        var sb = new StringBuilder(256);
        AppendTreeRow(sb, n);
        return sb.ToString();
    }

    /// <summary>家目录前缀折叠成 <c>~</c>（口径同 CLI 的路径显示折叠；只影响显示）。</summary>
    private static string FoldHome(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home)) return path;
        var h = home.TrimEnd('\\', '/');
        if (path.Length < h.Length) return path;
        if (!path.StartsWith(h, StringComparison.OrdinalIgnoreCase)) return path;
        if (path.Length == h.Length) return "~";
        var next = path[h.Length];
        return next is '\\' or '/' ? "~" + path[h.Length..] : path;
    }

    /// <summary>JSON 字符串转义（只转义必需字符，非 ASCII 原样）。返回带引号的字面量。</summary>
    /// <summary>应用的顶层目录。前端点开应用行时展开的就是这一段。</summary>
    /// <summary>
    /// 三个固定桶的 JSON。<c>kind</c>：0 = 未归类（none）/ 1 = 容器（wide）/ 2 = 杂项（nonapp）。
    /// 前端按下标认桶，名字只用来显示。
    /// </summary>
    private static void AppendBucket(StringBuilder sb, AppView b, int kind)
    {
        if (kind > 0) sb.Append(',');
        sb.Append('{');
        sb.Append("\"kind\":").Append(kind);
        sb.Append(",\"app\":").Append(J(b.App));
        sb.Append(",\"cat\":").Append(J(b.Cat));
        sb.Append(",\"alloc\":").Append(b.Alloc);
        sb.Append(",\"selfAlloc\":").Append(b.SelfAlloc);
        sb.Append(",\"ownFiles\":").Append(b.OwnFiles);
        sb.Append(",\"ownDelta\":").Append(b.OwnDelta);
        sb.Append('}');
    }

    private static void AppendRoots(StringBuilder sb, IReadOnlyList<AppRoot> roots)
    {
        sb.Append(",\"roots\":[");
        for (var i = 0; i < roots.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var r = roots[i];
            sb.Append("{\"path\":").Append(J(r.Path));
            sb.Append(",\"alloc\":").Append(r.Alloc);
            sb.Append(",\"files\":").Append(r.Files);
            sb.Append('}');
        }
        sb.Append(']');
    }

    private static string J(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private sealed class AppAcc
    {
        public long Alloc;
        public long SelfAlloc;
        public long OwnLink;
        public long OwnFiles;
        public long OwnCloud;
        public long OwnDelta;
        public long Dirs;          // 覆盖的目录行数（只给页面判「能不能展开」）
        public string? Cat;
        /// <summary>这一组里有没有读不到的目录（子树口径的 Denied）。页面据此给占用标黄。</summary>
        public bool HasDenied;

        public void AddAlloc(long v) => Alloc += v;

        public void AddOwn(long self, long link, long files, long cloud, long? delta, bool denied)
        {
            SelfAlloc += self;
            OwnLink += link;
            OwnFiles += files;
            OwnCloud += cloud;
            OwnDelta += delta ?? 0;
            Dirs++;
            if (denied) HasDenied = true;
        }
    }

    private sealed class CatAcc
    {
        public long SelfAlloc;
        public long OwnLink;
        public long OwnFiles;
        public long OwnCloud;
        public long OwnDelta;
        public long Dirs;
        public bool HasDenied;

        public void Add(long self, long link, long files, long cloud, long? delta, bool denied)
        {
            Dirs++;
            SelfAlloc += self;
            OwnLink += link;
            OwnFiles += files;
            OwnCloud += cloud;
            OwnDelta += delta ?? 0;
            if (denied) HasDenied = true;
        }
    }
}
