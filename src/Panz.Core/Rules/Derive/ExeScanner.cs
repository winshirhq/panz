using System.Diagnostics;
using Panz.Core.Scan;

namespace Panz.Core.Rules.Derive;

/// <summary>一个（公司, 产品）分组的统计。</summary>
public sealed record ExeGroup(string Company, string Product, string Description, string Version, int Files, long Bytes);

/// <summary>目录的 exe 版本资源汇总。<c>Skipped = -1</c> 表示云同步目录，根本没扫。</summary>
public sealed class ExeMetadata
{
    public int ExeSeen { get; set; }
    public int ExeRead { get; set; }
    public int Skipped { get; set; }

    /// <summary>
    /// 因为文件本身是云占位符而没读版本资源的 exe 个数。
    ///
    /// 单独计数，不并进 <see cref="ExeRead"/>：这两个「没读到」的原因完全不同 ——
    /// 读失败是权限或损坏，而这里是我们**主动不读**，因为一读就会把文件从云端拉下来。
    /// </summary>
    public int CloudSkipped { get; set; }
    public bool Truncated { get; set; }
    public IReadOnlyList<ExeGroup> Groups { get; set; } = [];
    public string DominantCompany { get; set; } = string.Empty;
    public string DominantProduct { get; set; } = string.Empty;
    public string DominantDescription { get; set; } = string.Empty;
    public int NamedGroups { get; set; }

    /// <summary>
    /// 子树里出现过的 exe 文件名（去扩展名，最多 64 个）。
    ///
    /// 用途：判断「这个目录自己就是应用本体，还是个壳」—— 目录名和某个 exe 同名，
    /// 基本可以断定它是本体（<c>QQMusic</c> 里有 <c>QQMusic.exe</c>）。
    /// 只看名字，不读文件内容，所以扫描时顺手记下，不额外花时间。
    /// </summary>
    public IReadOnlyList<string> ExeNames { get; set; } = [];
}

/// <summary>
/// 扫目录子树里的 exe，读版本资源。**移植 <c>lib/Dw.Evidence.ps1</c> 的 <c>Get-DwExeMetadata</c>**。
///
/// 这是规则层唯一"真的去盘上看文件内容"的证据（卸载项层看注册表快照、AppX 层看包清单）。
/// 三条边界都是踩出来的：
///   · 云同步目录直接不扫（<c>Skipped = -1</c>）—— 那会把整个 OneDrive 拉下来
///   · 主导产品要**先排除「无公司无产品名」的组**：PotPlayer 下 4 个无名 stub 会比 3 个真 exe 还多
///   · 第二层起才跳过 bin / lib 这类目录：顶层就叫 bin 的目录本身就是产品
/// </summary>
public static class ExeScanner
{
    private static readonly HashSet<string> SkipDirNames = new(StringComparer.Ordinal)
    {
        "lib", "libs", "obj", "build", "dist", "plugins", "plugin", "extensions", "extension",
        "cache", "caches", "temp", "tmp", "logs", "log", "resources", "locales", "locale",
        "redist", "runtime", "node_modules", "crashpad", "crashreports", "sdk", "include", "share",
        "docs", "help", "samples", "templates", "themes", "skins", "backup", "backups",
    };

    /// <param name="maxEntries">
    /// 条目上限。**推导侧不传 = 不限制**（2026-11-04 定）：
    /// 实测整棵 `C://Windows`（3 层内）枚举只要 1 s 量级，而截断会让结论变成「前 N 条里碰到的组」，
    /// 同一个目录换个枚举顺序就换个答案 —— 拿确定性换几百毫秒不值。
    /// 仍然保留参数，因为 <see cref="Panz.Core.Llm.ReviewTools"/> 那种"给模型看几行就够"的场景要自己封顶。
    /// </param>
    public static ExeMetadata Scan(string path, int maxDepth = 3, int maxEntries = int.MaxValue, int maxExe = 300)
        => ScanCore(path, maxDepth, maxEntries, maxExe,
            CloudRoots.Detect(Path.GetPathRoot(path) ?? ("C:" + (char)92)));

    /// <summary>
    /// 一次遍历 maxDepth 层，**按目录分别**返回本层 exe 元数据（键 = 目录完整路径）。
    ///
    /// 为什么要有它：<see cref="Scan"/> 传 <c>maxDepth: 3</c> 时，三层的 exe 会汇总成**根目录那一份**
    /// 元数据 —— `D:\Portable\Autoruns\autoruns.exe` 会被算成 `D:\Portable` 自己的 exe，
    /// 于是四个便携软件的容器被判成「主体 Sysinternals autoruns」。
    /// 预热要的恰恰相反：一次遍历覆盖多层，但每层各自持有本层的 exe。
    ///
    /// 与「对每个目录调一次 <see cref="Scan"/>(dir, 1)」的区别只在于
    /// <see cref="CloudRoots.Detect"/> 只算一次 —— 它对每个目录都算一遍等于反复枚举 `<盘>\Users`。
    /// </summary>
    public static Dictionary<string, ExeMetadata> ScanPerDirectory(string path, int maxDepth = 3, int maxDirs = 256)
    {
        var result = new Dictionary<string, ExeMetadata>(StringComparer.OrdinalIgnoreCase);
        var cloudRoots = CloudRoots.Detect(Path.GetPathRoot(path) ?? ("C:" + (char)92));

        result[path] = ScanCore(path, 1, int.MaxValue, DefaultMaxExe, cloudRoots);

        if (maxDepth <= 1 || result[path].Skipped == -1)
            return result;

        var frontier = new List<string> { path };
        for (var depth = 1; depth < maxDepth; depth++)
        {
            var next = new List<string>();

            foreach (var dir in frontier)
            {
                foreach (var sub in SafeSubdirs(dir))
                {
                    // 云同步根每一层都要挡：进去就是向云端请求数据
                    if (IsCloudPath(sub, cloudRoots))
                        continue;

                    // 目录数上限：`D:\Develop` 这种全是代码目录的树，三层可能就是几千个目录，
                    // 每条 pending 都这么展开会把预热变成全盘遍历。扫到多少算多少。
                    if (result.Count >= maxDirs)
                        return result;

                    result[sub] = ScanCore(sub, 1, int.MaxValue, DefaultMaxExe, cloudRoots);
                    next.Add(sub);
                }
            }

            if (next.Count == 0)
                break;

            frontier = next;
        }

        return result;
    }

    private const int DefaultMaxExe = 300;

    /// <summary>直接子目录；读不了返回空（junction / 权限）。</summary>
    private static string[] SafeSubdirs(string dir)
    {
        try
        {
            return Directory.EnumerateDirectories(dir).ToArray();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return [];
        }
    }

    /// <summary>
    /// <see cref="Scan"/> 的内核，云同步根由调用方算好传进来（见 <see cref="ScanPerDirectory"/>）。
    /// </summary>
    private static ExeMetadata ScanCore(
        string path, int maxDepth, int maxEntries, int maxExe, IReadOnlyList<string> cloudRoots)
    {
        var result = new ExeMetadata();

        // ⚠️ 末尾必须能匹配（不带尾部反斜杠的路径也要命中）
        if (IsCloudPath(path, cloudRoots))
        {
            result.Skipped = -1;
            return result;
        }

        var groups = new Dictionary<string, ExeGroup>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = 0;
        var stack = new Stack<(DirectoryInfo Dir, int Depth)>();
        stack.Push((new DirectoryInfo(path), 0));

        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();

            // **用 EnumerateFileSystemInfos 而不是 EnumerateFileSystemEntries。**
            // 枚举时文件属性已经在手上（FindFirstFile 一起返回的），判「是不是目录」不用再发
            // 系统调用。字符串版把属性丢了，只能对每个条目补一次 Directory.Exists ——
            // 实测 C:\Windows\System32（5018 条）：枚举本身 5 ms，逐个补 Exists 要 287 ms。
            // 而且纯文件也要补那一次（先判类型才能决定要不要读版本资源），是真白花。
            //
            // **显式拿 enumerator 是因为惰性枚举的异常不在「拿到集合」那一刻抛**，
            // 而在 `FileSystemEnumerator` 的构造函数里（它一构造就去开目录句柄）——
            // 原来那个 `try { entries = Directory.Enumerate...; }` 罩的是「拿到集合」，
            // 异常会从 foreach 里逃出去，直接炸掉整轮推导。
            // 实测：`c:\users\<user>\「开始」菜单`（junction）读不了，Derive 一路抛到顶层，
            // `reclassify` 直接以 UnauthorizedAccessException 退出。
            // 这里用 TryWalk 把构造和取值都兜住，正文不用多缩进一层。
            using var walker = TryWalk(dir);
            if (walker is null)
                continue;

            while (true)
            {
                bool more;
                try
                {
                    more = walker.MoveNext();
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    break;   // 这个目录读不下去了，已经拿到多少算多少
                }

                if (!more)
                    break;

                var item = walker.Current;
                var entry = item.FullName;

                visited++;
                if (visited > maxEntries)
                {
                    result.Truncated = true;
                    break;
                }

                if ((item.Attributes & FileAttributes.Directory) != 0)
                {
                    if (depth + 1 >= maxDepth)
                        continue;

                    // 云同步根**每一层都要挡**，不能只在入口挡一次。
                    // 扫 c:\users\<user> 这种大目录时 OneDrive 是它的子目录，一路走进去，
                    // 下面 FileVersionInfo 一读版本资源就等于向云端请求数据。
                    // 2026-11-02：用户扫 C 盘，把 OneDrive\游戏 下的 4 个 exe 全拉下来了。
                    if (IsCloudPath(entry, cloudRoots))
                        continue;

                    var leaf = item.Name.ToLowerInvariant();
                    // 第一层不跳 bin/lib，第二层起才跳
                    if (depth >= 1 && SkipDirNames.Contains(leaf))
                        continue;
                    if (item is DirectoryInfo sub)
                        stack.Push((sub, depth + 1));
                    continue;
                }

                if (!entry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    continue;

                result.ExeSeen++;

                // **文件级**的云占位判断。目录级的 IsCloudPath 只认 OneDrive / CrossDevice
                // 这几条路径，Dropbox Smart Sync、坚果云之类挂在别处的云盘整条路径都不命中，
                // 但它们的占位符同样带 OFFLINE / RECALL_ON_DATA_ACCESS —— 读版本资源就是
                // 请求数据，整个 exe 会被拉下来。属性挡和路径挡是两层，缺一层就漏。
                if (CloudRoots.IsPlaceholder(item.Attributes))
                {
                    result.CloudSkipped++;
                    continue;
                }

                if (result.ExeRead >= maxExe)
                {
                    result.Truncated = true;
                    continue;
                }

                FileVersionInfo info;
                try
                {
                    info = FileVersionInfo.GetVersionInfo(entry);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
                {
                    continue;
                }

                result.ExeRead++;

                // 只记文件名，不额外读盘 —— 判「目录名是不是应用本体」时要用
                if (names.Count < 64)
                    names.Add(Path.GetFileNameWithoutExtension(entry));

                var company = (info.CompanyName ?? string.Empty).Trim();
                var product = (info.ProductName ?? string.Empty).Trim();
                var description = (info.FileDescription ?? string.Empty).Trim();
                var version = info.FileVersion ?? string.Empty;

                var key = company.ToLowerInvariant() + "|" + product.ToLowerInvariant();
                if (!groups.TryGetValue(key, out var group))
                {
                    group = new ExeGroup(company, product, description, version, 0, 0);
                    groups[key] = group;
                }

                long length = 0;
                try
                {
                    length = new FileInfo(entry).Length;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // 拿不到大小就当 0，不影响分组
                }

                group = group with { Files = group.Files + 1, Bytes = group.Bytes + length };
                if (group.Description.Length == 0 && description.Length > 0)
                    group = group with { Description = description };
                groups[key] = group;
            }

            if (result.Truncated)
                break;
        }

        // 主导产品 = 有公司/产品名的组里文件数最多的那组。
        // 必须先排除「无公司无产品名」的组 —— 那是安装器 / 自解压 stub，按纯文件数排会选错。
        var sorted = groups.Values
            .OrderByDescending(g => g.Company.Length > 0 || g.Product.Length > 0)
            .ThenByDescending(g => g.Files)
            .ThenByDescending(g => g.Bytes)
            .ToArray();

        result.Groups = sorted;
        result.ExeNames = names.ToArray();
        result.NamedGroups = sorted.Count(g => g.Company.Length > 0 || g.Product.Length > 0);

        var top = sorted.FirstOrDefault(g => g.Company.Length > 0 || g.Product.Length > 0);
        if (top is not null)
        {
            result.DominantCompany = top.Company;
            result.DominantProduct = top.Product;
            result.DominantDescription = top.Description;
        }

        return result;
    }

    /// <summary>
    /// 打开目录枚举器；读不了返回 <c>null</c>。
    ///
    /// 单独抽出来是因为异常抛在 **<see cref="FileSystemEnumerator{T}"/> 的构造函数**里
    /// （它一构造就去开目录句柄），不是第一次 <c>MoveNext</c>。所以只把 try 罩在
    /// 「拿到 IEnumerable」这一句上是空的，异常会从 foreach 里逃出去。
    ///
    /// 典型触发：<c>C:\Users\&lt;用户&gt;\「开始」菜单</c> 这种 junction，普通权限直接 AccessDenied。
    /// 2026-11-04 实测：`reclassify` 整个进程以 UnauthorizedAccessException 退出。
    /// </summary>
    private static IEnumerator<FileSystemInfo>? TryWalk(DirectoryInfo dir)
    {
        try
        {
            return dir.EnumerateFileSystemInfos().GetEnumerator();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// 目录名与产品名有没有重叠（互相包含）。
    ///
    /// 与 <see cref="IsStrongEvidence"/> 一起放在这里，是为了**只有一个出处**：
    /// `panzcli exescan` 的判决回放也调它们。2026-11-04 就因为 CLI 里抄了一份旧判据
    /// （还带着「非 Microsoft」那句），放开闸门之后回放出来的结论是错的。
    /// </summary>
    public static bool NameOverlap(string leafKey, string productKey)
        => leafKey.Length > 0 && productKey.Length > 0
           && (productKey.Contains(leafKey, StringComparison.Ordinal)
               || leafKey.Contains(productKey, StringComparison.Ordinal));

    /// <summary>
    /// exe 证据够不够强（P2 的判据）。
    ///
    /// **`ExeRead ≥ 2` 里的 ExeRead 是「版本资源读成功了的 exe 个数」**，不是枚举到的个数
    /// （那是 <see cref="ExeMetadata.ExeSeen"/>）：打不开句柄 / 无权限 / 没有版本资源的 exe
    /// 在 <see cref="Scan"/> 里 `continue` 掉了，不进计数。
    ///
    /// 为什么要 ≥ 2：单个 exe 可能只是躺在别人目录里的杂项 —— 实测
    /// `InstallShield Installation Information` 里扫出一个 Realtek 的 setup.exe，
    /// 一条 exe 就足以把整个目录判成 Realtek 驱动。成堆出现才说明这目录是它的安装根。
    ///
    /// 公司名非空那条：读不出 Company 的 exe（自制程序、绿色软件）不足以支撑归属。
    /// （曾经还有「公司不是 Microsoft」，2026-11-04 删掉，理由见 <see cref="P2Resolver"/>。）
    /// </summary>
    public static bool IsStrongEvidence(ExeMetadata meta, bool nameOverlap)
        => (meta.ExeRead >= 2 && meta.DominantCompany.Length > 0) || nameOverlap;

    /// <summary>
    /// 这个目录是不是（或位于）云同步根之下。
    ///
    /// 两层判据：先用 <see cref="CloudRoots.Detect"/> 算出来的路径前缀（准，覆盖
    /// <c>&lt;profile&gt;\OneDrive</c>），再用路径段名兜底（<c>OneDrive - 公司</c> 这种
    /// 用户改过名的、或者挂在别的盘上的）。
    ///
    /// 为什么要连子目录一起挡：云占位文件带 <c>RECALL_ON_DATA_ACCESS</c>，
    /// 读它的版本资源就是请求数据，OneDrive 会把整个文件拉下来。
    /// </summary>
    private static bool IsCloudPath(string path, IReadOnlyList<string> cloudRoots)
    {
        // 先统一分隔符。正斜杠进来的路径（脚本、AI 工具给的路径）不归一化就会整条
        // 路径被当成一段，云目录判不出来 —— 代价是直接读云占位文件，把文件拉下来。
        // 2026-11-02 实测：一条 `C:/Users/x/OneDrive` 让三个 exe 全下了。
        var normalized = path.Replace('/', '\\');

        foreach (var root in cloudRoots)
        {
            var r = root.Replace('/', '\\').TrimEnd('\\');
            if (r.Length == 0) { continue; }
            if (normalized.StartsWith(r, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        foreach (var segment in normalized.Split('\\'))
        {
            if (segment.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase))
                return true;
            if (segment.Equals("CrossDevice", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

}
