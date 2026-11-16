using System.Text.Json;

namespace Panz.Core.Store;

/// <summary>
/// ndjson → SQLite 迁移器。落地 ADR-002 不变量 3 / 4：
///   · <see cref="Migrate"/> 对原文件**只读**，不删、不改、不 rename、不碰 mtime；
///   · 每条记录同时落两份 —— 结构化（dirs + dir_metrics，供查询/对账）与原文（snapshots.raw_json，供字节可逆导出）。
///
/// 目录行口径（原始 7 元素，与 PS build.ps1 一致）：
///   [0]path [1]size(逻辑大小) [2]alloc(含硬链接) [3]files(子树) [4]cloud(子树) [5]denied [6]link
///
/// 派生（对齐 build.ps1:1360-1362）：
///   dedupAlloc = alloc − link
///   childAlloc = Σ 直接子目录 dedupAlloc
///   selfAlloc  = dedupAlloc − childAlloc（clamp ≥0）
///   恒等式    alloc == self_alloc + child_alloc（去重口径精确可加）
/// </summary>
public sealed class NdjsonMigrator
{
    private readonly Dictionary<string, long> _pathId = new(StringComparer.Ordinal);

    /// <summary>逐行灌入。返回导入的快照数。</summary>
    public int Migrate(Store store, string ndjsonPath)
    {
        var count = 0;
        using var reader = new StreamReader(ndjsonPath, System.Text.Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0)
                continue;

            ImportLine(store, line);
            count++;
        }

        return count;
    }

    /// <summary>导入单条 ndjson 记录（原文，不含行尾换行）。返回快照 id。</summary>
    public long ImportLine(Store store, string rawLine)
    {
        using var doc = JsonDocument.Parse(rawLine);
        var root = doc.RootElement;

        var startedAt = GetString(root, "t");
        var dirsElement = root.GetProperty("dirs");
        var rootPath = dirsElement.GetArrayLength() > 0 && dirsElement[0].GetArrayLength() > 0
            ? dirsElement[0][0].GetString() ?? string.Empty
            : string.Empty;

        // 脚本版的 totals 里没有 dirAlloc（只有桌面版扫描会写）。趋势图的「隐藏占用」靠它算：
        // used − 目录树去重合计；缺了就被当成 0，hidden 直接等于 used —— 2026-11-09 那张图上
        // 28 个导入点全都贴着「已用」线跑，只有真扫出来的那份在底下，就是这么来的。
        // 卷根那条的 dedupAlloc 就是 dirAlloc，式子跟下面建树用的一致（alloc − link）。
        var rootDedup = dirsElement.GetArrayLength() > 0
            ? GetInt64(dirsElement[0], 2) - GetInt64(dirsElement[0], 6)
            : 0;

        // totals_json = 顶层对象去掉 "dirs"（原文截取，保字节保序）。原行里 "dirs" 恒为最后一个键。
        var totalsJson = BuildTotals(rawLine, rootDedup);

        var snapshotId = store.InsertMigratedSnapshot(startedAt, rootPath, totalsJson, rawLine);

        // ---- 第一遍：建目录树 + 累加直接子目录的 dedupAlloc ----
        var childAlloc = new Dictionary<long, long>();   // dir_id -> Σ 直接子目录 dedupAlloc
        var childDirs = new Dictionary<long, int>();     // dir_id -> 直接子目录数
        var dedupOf = new Dictionary<long, long>();      // dir_id -> dedupAlloc
        var order = new List<(long DirId, MetricRow Row)>(dirsElement.GetArrayLength());

        foreach (var dir in dirsElement.EnumerateArray())
        {
            var path = dir[0].GetString() ?? string.Empty;
            if (path.Length == 0)
                continue;

            var size = GetInt64(dir, 1);
            var allocRaw = GetInt64(dir, 2);
            var files = GetInt32(dir, 3);
            var cloud = GetInt64(dir, 4);
            var denied = GetInt32(dir, 5);
            var link = GetInt64(dir, 6);

            var parentPath = ParentPathOf(path);
            var depth = DepthOf(path, parentPath);

            var dirId = GetOrCreateDir(store, path, parentPath, depth);
            var dedup = allocRaw - link;

            dedupOf[dirId] = dedup;
            order.Add((dirId, new MetricRow(
                snapshotId, dirId, dedup, link, 0, files, cloud, null, 0, 0, size, denied)));

            if (parentPath is not null && _pathId.TryGetValue(parentPath, out var parentId))
            {
                childAlloc[parentId] = childAlloc.GetValueOrDefault(parentId) + dedup;
                childDirs[parentId] = childDirs.GetValueOrDefault(parentId) + 1;
            }
        }

        // ---- 第二遍：补 self_alloc / child_alloc / child_dirs，一次事务写入 ----
        var rows = new List<MetricRow>(order.Count);
        foreach (var (dirId, row) in order)
        {
            var childSum = childAlloc.GetValueOrDefault(dirId);
            var self = row.Alloc - childSum;
            if (self < 0)
                self = 0;

            rows.Add(new MetricRow(
                snapshotId, dirId, row.Alloc, row.Link, self, row.FileCount, row.CloudCount,
                null, childDirs.GetValueOrDefault(dirId), childSum, row.Size, row.Denied));
        }

        store.InsertMetrics(rows);
        return snapshotId;
    }

    private long GetOrCreateDir(Store store, string path, string? parentPath, int depth)
    {
        if (_pathId.TryGetValue(path, out var existing))
            return existing;

        long? parentId = null;
        if (parentPath is not null && _pathId.TryGetValue(parentPath, out var pid))
            parentId = pid;

        var id = store.GetOrCreateDir(path, parentId, depth);
        _pathId[path] = id;
        return id;
    }

    /// <summary>父目录路径。卷根（"C:\"）没有父。</summary>
    private static string? ParentPathOf(string path)
    {
        if (path.Length <= 3)
            return null;

        var slash = path.LastIndexOf('\\');
        if (slash == 2)
            return path[..3];
        if (slash > 2)
            return path[..slash];
        return null;
    }

    /// <summary>目录深度：卷根为 0。</summary>
    private static int DepthOf(string path, string? parentPath)
    {
        if (parentPath is null)
            return 0;

        var depth = 0;
        for (var i = 3; i < path.Length; i++)
            if (path[i] == '\\')
                depth++;

        return depth;
    }

    /// <summary>
    /// 顶层对象去掉 "dirs"，原样截取，保字节保序；顺手补一个 <c>dirAlloc</c>。
    ///
    /// 为什么要补：这是脚本版格式，顶层没有 dirAlloc，而桌面版拿它算「隐藏占用」。
    /// 已经有这个字段的（桌面版导出的 ndjson 回来重导）就不重复加 —— 重复键会让
    /// <c>json_extract</c> 取到先出现的那个，值不一定是我们算的这个。
    /// </summary>
    private static string BuildTotals(string rawLine, long dirAlloc)
    {
        var idx = rawLine.IndexOf("\"dirs\":", StringComparison.Ordinal);
        if (idx < 0)
            return rawLine;

        var prefix = rawLine[..idx].TrimEnd(',');
        var hasAlloc = rawLine.AsSpan(0, idx).Contains("\"dirAlloc\":", StringComparison.Ordinal);
        return hasAlloc
            ? prefix + "}"
            : prefix + ",\"dirAlloc\":" + dirAlloc.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}";
    }

    private static string GetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    private static long GetInt64(JsonElement arr, int index)
        => index < arr.GetArrayLength() && arr[index].ValueKind == JsonValueKind.Number
            ? arr[index].GetInt64()
            : 0;

    private static int GetInt32(JsonElement arr, int index)
        => index < arr.GetArrayLength() && arr[index].ValueKind == JsonValueKind.Number
            ? arr[index].GetInt32()
            : 0;
}
