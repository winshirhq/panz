namespace Panz.Core.Rules.Fingerprint;

/// <summary>
/// 「本卷哪些出厂指纹落到了目录上」。
///
/// <para>
/// build 时算一次，结果存进 <c>fingerprint_hits</c> 表（只存键，不存内容）；
/// 规则页的指纹库一栏直接读那张表，不再每次打开都读 8 万条目录路径现算
/// （实测那条路 192 ms，而两次扫描之间结果几乎不变）。
/// </para>
///
/// <para>
/// 判据是「这个路径在不在」，所以只要目录路径，不需要占用 / 归属里的任何一个数字。
/// 精确条目查哈希表；通配条目取 <c>*</c> / <c>?</c> 之前的字面前缀，在排好序的路径表里
/// 二分定位，只扫落在前缀下的那几条 —— 63 条 AppX 通配的前缀精确到包名，候选通常 0~2 条。
/// 拿 8 万个目录逐条 <see cref="FingerprintDb.TryMatch"/> 是几百万次调用，这一页会变成几秒。
/// </para>
///
/// <para>
/// **为什么不放在归因（<c>Labeler</c>）里顺手记**：那里父目录一旦判成主体，整棵子树就封闭、
/// 不再查指纹。从那一刻记录，深层条目（<c>users\&lt;user&gt;\appdata\local\packages\…</c> 有 87 条）
/// 会看父链有没有主体而时有时无 —— 跟「目录里有没有这个东西」不是同一个集合。
/// </para>
/// </summary>
public static class FingerprintHitScan
{
    /// <param name="paths">本卷的目录路径（大小写不限）。空集合 = 一条都不命中。</param>
    /// <param name="volume">盘符字母，<c>C</c> / <c>D</c>。不带反斜杠。</param>
    /// <param name="lib">不传就用出厂库（<see cref="Fingerprints.Shared"/>），测试可注入。</param>
    /// <returns>命中的条目**原始键**（保留 <c>&lt;user&gt;</c> 占位，跟库里的写法一致）。</returns>
    public static HashSet<string> Scan(IEnumerable<string> paths, string volume, FingerprintDb? lib = null)
    {
        lib ??= Fingerprints.Shared;

        var vol = volume.TrimEnd(':', '\\').ToUpperInvariant();
        if (vol.Length == 0) vol = "C";

        var hits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (lib.Entries.Count == 0) return hits;

        // 小写 + 排序：二分靠有序，SQL 的 ORDER BY 靠不住（见 Store.ReadSnapshotPaths 注释）。
        var list = new List<string>(paths is ICollection<string> c ? c.Count : 4096);
        foreach (var p in paths)
        {
            if (string.IsNullOrEmpty(p)) continue;
            list.Add(p.ToLowerInvariant());
        }
        if (list.Count == 0) return hits;
        list.Sort(StringComparer.Ordinal);

        var set = new HashSet<string>(list, StringComparer.Ordinal);
        var drive = vol.ToLowerInvariant() + ":" + (char)92;

        // 条目键里的 <user> 是跨机器占位，必须展开成本机用户名才能跟真实路径比。
        var userName = PathCanon.LocalUserName().ToLowerInvariant();

        foreach (var entry in lib.Entries)
        {
            if (!FingerprintDb.VolumeApplies(entry.Volume, vol, lib.SystemDrive))
                continue;

            var rel = entry.Key.Replace(PathCanon.UserToken, userName, StringComparison.OrdinalIgnoreCase);
            if (Hits(rel, drive, set, list))
                hits.Add(entry.Key);
        }

        return hits;
    }

    private static bool Hits(string rel, string drive, HashSet<string> set, List<string> sorted)
    {
        if (rel.Length == 0) return false;

        var full = drive + rel;

        // `{*}` 是 PathCanon 的 GUID 占位，**不是通配符**（见 FingerprintDb.HasWildcard）：
        // 归一化会让输入路径和条目键两边都变成字面 `{*}`，走精确字典。
        // 但这里比的是**原始目录路径**（真实 GUID），精确比对永远不中 —— 换成 `*` 当通配处理，
        // 代价是会顺带吃掉同前缀的兄弟段。库里只有一条这种（intel package cache）。
        var probe = full.Replace("{*}", "*", StringComparison.Ordinal);

        var cut = probe.IndexOf('*');
        var q = probe.IndexOf('?');
        if (q >= 0 && (cut < 0 || q < cut)) cut = q;

        if (cut < 0)
            return set.Contains(full);

        var prefix = cut == 0 ? drive : probe[..cut];

        int lo = 0, hi = sorted.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (string.CompareOrdinal(sorted[mid], prefix) < 0) lo = mid + 1;
            else hi = mid;
        }

        for (var i = lo; i < sorted.Count; i++)
        {
            var p = sorted[i];
            if (!p.StartsWith(prefix, StringComparison.Ordinal)) break;
            if (PathGlob.IsMatch(p, probe)) return true;
        }

        return false;
    }
}
