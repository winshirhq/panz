using Panz.Core.Scan;

namespace Panz.Core.Rules;

/// <summary>一条待补归属。字段对齐 PS 版 <c>pending.json</c> 的 items（继承四字段见下方说明）。</summary>
public sealed record PendingItem(
    string Path,
    long Alloc,
    long RawAlloc,
    long OwnAlloc,
    int Files,
    string GuessCat,
    string SubCat,
    string WideParent,
    string Reason);

/// <summary>
/// 待补归属扫描。**逐行移植 <c>build.ps1:1512–1622</c>**。
///
/// 规则只有一句：**把「没有应用归属」的子树，只报最上面那一层**。
/// 下面这些判定全都是为了让这句话在边界上不漏不重：
///
///   · 已有归属（appLabelOf 非空）→ 跳过
///   · wide 容器 → **不报，但也不挡子孙**（wide 的语义就是「子目录各自判」）
///   · nonapp → 不报，**并且挡住子孙**
///   · 被祖先挡掉 → 不报；**但自己也要记成「封闭」**，否则子孙会绕过祖先冒出来
///
/// ⚠️ 最后那条踩过：曾经把「被祖先挡住」的节点记成「占位不封闭」，
/// 于是 <c>Package Cache\{GUID}\Installers</c> 一次吐出 47 条，把真正要看的淹了。
///
/// ⚠️ 曾经还有一道「nonapp 但子树里有 exe 就不认」的守卫，2026-11-02 按用户决定**删除**：
/// 存安装包的目录（<c>Installer</c> / <c>Package Cache</c> / 各种下载缓存）里必然一堆 exe，
/// 但它就是杂项 —— 拿 exe 存在与否去推翻用户的判断，方向就是错的。
/// </summary>
internal static class PendingScan
{
    public const int MaxItems = 300;

    /// <summary>
    /// 小到这个体积以下的目录**不进待复核**，只在目录树里显示。
    ///
    /// 采集门槛（设置项）可以调到 1 KB，那样会多出七万多个小目录；全塞进待复核就是
    /// 8 万多条人工要看的清单，没有意义。用一个固定的 1 MB 把它们挡在外面 ——
    /// 用户真想给某个小目录归类，在树里点它手动加规则即可。
    ///
    /// **不看采集门槛**：这是「值不值得问人」的判据，跟「扫多细」是两件事。
    /// </summary>
    public const long MinPendingBytes = 1024 * 1024;

    internal static List<PendingItem> Run(
        IReadOnlyList<DirRec> ascending,
        IReadOnlyDictionary<string, string> parentOf,
        IReadOnlyDictionary<string, long> childrenAlloc,
        IReadOnlyDictionary<string, string> appLabelOf,
        IReadOnlyDictionary<string, string> categoryOf,
        AppMap map)
    {
        var list = new List<PendingItem>();
        var reported = new Dictionary<string, bool>(StringComparer.Ordinal);

        foreach (var dir in ascending)
        {
            var path = dir.Path;

            // 盘符根不报：它的归属是「卷根散文件」，不是「待补」
            if (Labeler.IsVolumeRootPath(path))
                continue;

            if (appLabelOf.TryGetValue(path, out var owned) && owned.Length > 0)
                continue;

            // 太小：不进待复核，但**记成封闭** —— 子孙只会更小，没必要再判一遍。
            // denied 的留着（Size 恒为 0，但正是用户想知道的「哪里读不到」）。
            //
            // 门槛用 Bulk（Size 与去重占用取大者），跟 <c>Labeler</c> 的零散判定共用同一个量。
            // 两边不一致会出现「判成未归类、但不在待复核列表里」的孤儿 —— 用户永远处理不到它。
            if (dir.Bulk < MinPendingBytes && !dir.Denied)
            {
                reported[path] = true;
                continue;
            }

            var parent = parentOf.TryGetValue(path, out var p) ? p : string.Empty;

            if (map.IsContainer(path))
            {
                // 占位（false = 不封闭）：子孙照常判
                reported[path] = false;
                continue;
            }

            if (map.IsNonAppDeclared(path))
            {
                // 已经有明确结论，不报；但挡住子孙
                reported[path] = true;
                continue;
            }

            var hidden = parent.Length > 0
                         && reported.TryGetValue(parent, out var parentClosed)
                         && parentClosed;

            // 不管是被挡还是报出去，这一层都算封闭 —— 子孙不用再单独问
            reported[path] = true;

            if (hidden)
                continue;

            var rawAlloc = dir.Alloc;
            var alloc = rawAlloc - dir.Link;
            var ownAlloc = alloc - (childrenAlloc.TryGetValue(path, out var child) ? child : 0);
            if (ownAlloc < 0) ownAlloc = 0;

            list.Add(new PendingItem(
                Path: path,
                Alloc: alloc,
                RawAlloc: rawAlloc,
                OwnAlloc: ownAlloc,
                Files: dir.FileCount,
                GuessCat: categoryOf.TryGetValue(path, out var cat) ? cat : string.Empty,
                // SubCat 已废弃（2026-11-02 删掉非应用子分类那套）。表里那列是 NOT NULL，
                // 所以字段留着、恒空 —— 不用再按路径关键词猜「这像音乐还是代码」。
                SubCat: string.Empty,
                WideParent: parent.Length > 0 && map.IsContainer(parent) ? parent : string.Empty,
                // 2026-11-26 从「应用」改成「主体」：待复核里除 app 还有容器 / 杂项，
                // 说「未归入任何应用」跟那两形态自相矛盾。WhyCommand 那边有同名常量要一起改。
                Reason: "未归入任何主体"));
        }

        list.Sort(static (a, b) => b.Alloc.CompareTo(a.Alloc));
        return list.Count > MaxItems ? list.GetRange(0, MaxItems) : list;
    }
}
