using Panz.Core.Rules.Fingerprint;

namespace Panz.Core.Rules.Derive;

/// <summary>
/// 安装区的路径比较工具。两套口径并存，用途不同：
///
/// · <see cref="Canon"/> / <see cref="IsX86"/> / <see cref="Crosses"/> —— **旧口径**，
///   只认 <c>Program Files</c> ↔ <c>Program Files (x86)</c>，且盘符必须相同（Canon 保留盘符）。
///   只剩 <see cref="RuleCrossArch"/> 在用。
/// · <see cref="AreaOf"/> / <see cref="SameRelative"/> —— **新口径**（2026-11-26），
///   按指纹库 <c>traits.installAreas</c> 判定落在哪个安装区，抹掉安装区前缀后比相对位置，
///   **不区分盘符**。给 <see cref="RuleUninstall"/> 的跨区精确分支用。
///
/// 为什么不合并：新口径会认 AppData ↔ Program Files 这类跨角色匹配，对
/// <see cref="RuleCrossArch"/>（拿一条卸载项命名整棵子树）太松 —— 那一层继续只认 x86 差异。
/// </summary>
internal static class InstallArea
{
    /// <summary>
    /// 规范化：分隔符统一成反斜杠 + 小写 + 把 <c>Program Files (x86)</c> 折成 <c>Program Files</c>。
    ///
    /// 必须先把 <c>/</c> 换回来：扫描写库的路径可能是正斜杠，而证据里的
    /// <c>InstallLocation</c> 是注册表原样的反斜杠，不统一两边永远比不相等。
    /// </summary>
    internal static string Canon(string path)
        => path.Replace('/', '\\').ToLowerInvariant()
               .Replace(@"\program files (x86)\", @"\program files\", StringComparison.Ordinal)
               .TrimEnd('\\');

    /// <summary>父目录。到盘符根就返回空串。</summary>
    internal static string Parent(string path)
    {
        var p = path.Replace('/', '\\');
        var i = p.LastIndexOf('\\');
        return i <= 2 ? string.Empty : p[..i];
    }

    /// <summary>
    /// <see cref="Canon"/> 之后再去掉盘符。<b>跨盘比较同一个相对位置</b>用它
    /// （<see cref="RuleCrossArch"/>：程序装 D 盘、组件登记在 C 盘的 PF (x86) 是常态）。
    ///
    /// 只去盘符，不折 (x86) —— 那一层仍由 <see cref="Canon"/> 负责，所以「PF ↔ PF (x86)」
    /// 的口径不变。UNC（<c>\\server\share\…</c>）没有盘符，原样返回，不会误配。
    /// </summary>
    internal static string CanonNoVolume(string path)
    {
        var canonical = Canon(path);
        return canonical.Length >= 2 && canonical[1] == ':' ? canonical[2..] : canonical;
    }

    /// <summary>
    /// 两条路径在同一个卷上。UNC 视为不同卷 —— 共享目录不参与「同盘优先」。
    /// </summary>
    internal static bool SameVolume(string a, string b)
    {
        var x = Canon(a);
        var y = Canon(b);
        return x.Length >= 2 && y.Length >= 2
            && x[1] == ':' && y[1] == ':'
            && x[0] == y[0];
    }

    /// <summary>这条路径落在 <c>Program Files (x86)</c> 这个 32 位安装区里吗。</summary>
    internal static bool IsX86(string path)
    {
        var p = path.Replace('/', '\\').ToLowerInvariant().TrimEnd('\\');
        return p.Contains(@"\program files (x86)\", StringComparison.Ordinal)
            || p.EndsWith(@"\program files (x86)", StringComparison.Ordinal);
    }

    /// <summary>
    /// 两条路径是不是**不同**的安装区（一条 PF、一条 PF (x86)）。
    ///
    /// ⚠️ 旧口径：只看 <c>(x86)</c> 标记，与盘符无关。扩到全部安装区的替代品是
    /// <see cref="AreaOf"/>；这里保留是因为 <see cref="RuleCrossArch"/> 需要继续从严。
    /// </summary>
    internal static bool Crosses(string a, string b) => IsX86(a) != IsX86(b);

    /// <summary>
    /// 路径落在哪个安装区的哪个相对位置。<see cref="Rel"/> 是抹掉安装区前缀之后的部分
    /// （规范化后的小写反斜杠形式），安装区根自己为空串。
    ///
    /// <see cref="Volume"/> 单独返回而不拼回字符串：比较时**故意不区分盘符** ——
    /// 程序可以装在 D 盘，<c>AppData</c> 却永远在用户所在那块盘上，
    /// 要求同盘等于把这类场景全部漏掉。
    /// </summary>
    internal readonly record struct AreaRef(string Volume, string Area, string Rel);

    /// <summary>
    /// 定位路径所属的安装区。不在任何安装区内返回 null。
    ///
    /// 走 <see cref="PathCanon.For"/> 而不是 <see cref="Canon"/>：<c>installAreas</c> 里写的是
    /// <c>users\&lt;user&gt;\appdata\local</c>，真实路径是 <c>users\&lt;user&gt;\…</c>，
    /// 只有 PathCanon 会把用户名折成占位符。少了这一步，AppData 那五个区永远匹配不上。
    ///
    /// **最长前缀优先**：<c>appdata\local\packages</c> 比 <c>appdata\local</c> 更具体，
    /// 不取最长会把 <c>Local\Packages\X</c> 剥成 <c>packages\x</c>。
    /// </summary>
    internal static AreaRef? AreaOf(string path, IReadOnlyList<string> areas)
    {
        if (path.Length == 0 || areas.Count == 0)
            return null;

        // 必须先换回反斜杠：扫描写库的路径可能是正斜杠，而 PathCanon.For 只按 '\' 分段 ——
        // 不换的话整条路径会变成一个段，前缀匹配直接失效（Canon 里同一处也有这个 Replace）。
        var canonical = PathCanon.For(path.Replace('/', '\\'), out var volume);
        if (canonical.Length == 0)
            return null;

        string? hit = null;
        foreach (var area in areas)
        {
            if (area.Length == 0)
                continue;
            if (hit is not null && area.Length <= hit.Length)
                continue;
            if (PathCanon.IsUnder(canonical, area))
                hit = area;
        }

        if (hit is null)
            return null;

        var rel = canonical.Length == hit.Length ? string.Empty : canonical[(hit.Length + 1)..];
        return new AreaRef(volume, hit, rel);
    }

    /// <summary>
    /// 两条路径在各自安装区里的相对位置是否完全相同（跨区、跨盘都算）。
    ///
    /// <code>
    /// D:\Program Files\Foo                    ┐ 都是 foo
    /// C:\Users\me\AppData\Local\Foo           ┘ → true
    /// </code>
    ///
    /// 安装区根本身不算（rel 为空）：那是容器，不是某个产品。
    /// 「是不是同一个安装区」由调用方用 <see cref="SamePlace"/> 排除 ——
    /// 同卷同区的相等路径在 <c>LocExact</c> 阶段就命中了，不该走跨区分支。
    /// </summary>
    internal static bool SameRelative(string a, string b, IReadOnlyList<string> areas)
        => AreaOf(a, areas) is { } x && AreaOf(b, areas) is { } y
           && x.Rel.Length > 0
           && string.Equals(x.Rel, y.Rel, StringComparison.Ordinal);

    /// <summary>同一个卷、同一个安装区、同一个相对位置 —— 即同一条路径。</summary>
    internal static bool SamePlace(AreaRef a, AreaRef b)
        => string.Equals(a.Volume, b.Volume, StringComparison.Ordinal)
           && string.Equals(a.Area, b.Area, StringComparison.Ordinal)
           && string.Equals(a.Rel, b.Rel, StringComparison.Ordinal);
}
