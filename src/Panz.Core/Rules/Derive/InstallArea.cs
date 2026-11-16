namespace Panz.Core.Rules.Derive;

/// <summary>
/// 安装区（<c>Program Files</c> / <c>Program Files (x86)</c>）的路径比较工具。
///
/// 卸载项里记的安装位置常常跟实际目录差一个 <c>(x86)</c>：32 位程序装进
/// <c>Program Files (x86)</c>、但注册表里写的是 <c>Program Files</c>（或者反过来），
/// 需要一张能抹平这一层的规范化，同时又不能把两个安装区混成一个 ——
/// 所以除了 <see cref="Canon"/>，还要有 <see cref="IsX86"/> 来判断「这两条路径是不是同一个区」。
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

    /// <summary>这条路径落在 <c>Program Files (x86)</c> 这个 32 位安装区里吗。</summary>
    internal static bool IsX86(string path)
    {
        var p = path.Replace('/', '\\').ToLowerInvariant().TrimEnd('\\');
        return p.Contains(@"\program files (x86)\", StringComparison.Ordinal)
            || p.EndsWith(@"\program files (x86)", StringComparison.Ordinal);
    }

    /// <summary>两条路径是不是**不同**的安装区（一条 PF、一条 PF (x86)）。</summary>
    internal static bool Crosses(string a, string b) => IsX86(a) != IsX86(b);
}
