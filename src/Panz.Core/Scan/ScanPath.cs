namespace Panz.Core.Scan;

/// <summary>
/// 路径规范化。看起来琐碎，但 delta 的匹配是**字符串精确相等**（ADR-002 不变量 6 靠
/// <c>(root, mode, engine)</c> 三元组），任何形态差异都会让「可比快照」查不到，
/// 表现为 delta 永远 NULL —— 而 NULL 在 UI 上就是一个「—」，没人会当成 bug 报上来。
///
/// 所以入口统一一次，别指望每个调用方都记得。
/// </summary>
public static class ScanPath
{
    /// <summary>
    /// 统一卷根形态：正斜杠转反斜杠、去掉尾部斜杠、再补一个。
    /// <c>C:</c> / <c>C:/</c> / <c>C:\</c> / <c>c:\</c> 全部归一到 <c>C:\</c>。
    /// </summary>
    public static string NormalizeRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return root;

        var normalized = root.Replace('/', '\\').TrimEnd('\\');

        // 盘符统一大写：Windows 路径不区分大小写，但这里做的是字符串比较
        if (normalized.Length == 2 && normalized[1] == ':')
            normalized = char.ToUpperInvariant(normalized[0]) + ":";

        return normalized + "\\";
    }

    /// <summary>
    /// 目录路径规范化（不含卷根语义）：正斜杠转反斜杠、去尾部斜杠。
    /// 结果不带尾随反斜杠 —— 与 <c>DirRec.Path</c> 的约定一致（卷根除外）。
    /// </summary>
    public static string NormalizeDir(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        var normalized = path.Replace('/', '\\');

        // 只保留「盘符根」的单个尾斜杠
        if (normalized.Length > 3 && normalized.EndsWith('\\'))
            normalized = normalized.TrimEnd('\\');

        return normalized;
    }
}
