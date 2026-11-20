using System.Text.RegularExpressions;

namespace Panz.Core.Rules;

/// <summary>AppX 目录名的解析结果：<c>&lt;包名&gt;_&lt;版本&gt;_&lt;架构&gt;_&lt;资源&gt;_&lt;发布者哈希&gt;</c>。</summary>
public readonly record struct AppxFolderName(bool Ok, string Package, string Version, string Arch, string Publisher);

/// <summary>
/// AppX 包目录 → 通配规则键。**唯一出处**：推导层（<see cref="Derive.RuleAppx"/>）和规则页
/// （<c>RulesAdmin</c>）共用这一份正则，别各写一遍 —— 包名格式一变，两份实现不会一起改。
///
/// <para>
/// 为什么需要它：<c>WindowsApps\Microsoft.DirectXRuntime_9.29.1977.0_x64__8wekyb3d8bbwe</c>
/// 里的版本、架构、发布者哈希都会随包更新而变。按精确路径定规则，包一更新那条规则就成了死规则，
/// 同一个应用重新落回「待复核」。推导层的 AppX 规则本来产的就是
/// <c>windowsapps\&lt;包名&gt;_*</c>（<see cref="Derive.RuleAppx"/>），只有人工确认那条路会写成精确路径。
/// </para>
///
/// <para>
/// <b>只认 WindowsApps 下的包根</b>，即 <c>\windowsapps\</c> 的下一层，且目录名符合包名格式。
/// <c>AppData\Local\Packages\&lt;包名&gt;_&lt;发布者&gt;</c> 不带版本号，不需要转换，这里不碰。
/// </para>
/// </summary>
public static partial class AppxKey
{
    /// <summary>
    /// 包名段用 <c>.+</c> 贪婪匹配：包名本身带点（<c>Microsoft.Windows.Photos</c>），
    /// 靠「版本段是纯数字加点」把分界黏在正确的位置。
    /// </summary>
    [GeneratedRegex(@"^(?<pkg>.+)_(?<ver>\d+(?:\.\d+){1,3})_(?<arch>[A-Za-z0-9]+)_(?<res>[^_]*)_(?<pub>[A-Za-z0-9]{13})$")]
    private static partial Regex FolderNameRegex();

    private const string Segment = @"\windowsapps\";

    /// <summary>解析单个目录名。不是包目录形态时 <c>Ok=false</c>，其余字段为空串。</summary>
    public static AppxFolderName Parse(string folderName)
    {
        var match = FolderNameRegex().Match(folderName ?? string.Empty);
        if (!match.Success)
            return new AppxFolderName(false, string.Empty, string.Empty, string.Empty, string.Empty);

        return new AppxFolderName(
            true,
            match.Groups["pkg"].Value,
            match.Groups["ver"].Value,
            match.Groups["arch"].Value,
            match.Groups["pub"].Value);
    }

    /// <summary>
    /// 路径是 AppX 包根时，返回它该用的通配规则键（<c>&lt;原前缀&gt;\windowsapps\&lt;包名&gt;_*</c>）；
    /// 否则返回空串。
    ///
    /// <para>
    /// 前缀保留原始大小写 —— 这个返回值会直接填进规则编辑框给人看，改写成小写会显得像另一条路径
    /// （落库时 <c>RulesAdmin.NormalizeKey</c> 才统一小写）。包名段转小写，和推导层产出的键对齐。
    /// </para>
    ///
    /// <para>
    /// 用 <c>LastIndexOf</c> 而不是前缀比较：WindowsApps 不一定在 <c>C:\Program Files</c> 下，
    /// 盘符和上级目录不参与判定，也就不用维护一份「安装区」常量。
    /// </para>
    /// </summary>
    public static string PatternOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        var p = path.Trim().Replace('/', '\\').TrimEnd('\\');

        var i = p.LastIndexOf(Segment, StringComparison.OrdinalIgnoreCase);
        if (i <= 0)
            return string.Empty;

        var leaf = p[(i + Segment.Length)..];
        if (leaf.Length == 0 || leaf.IndexOf('\\') >= 0)
            return string.Empty;      // 包根下面还有一级，说明这不是包目录本身

        var parsed = Parse(leaf);
        if (!parsed.Ok)
            return string.Empty;

        return p[..(i + Segment.Length)] + parsed.Package.ToLowerInvariant() + "_*";
    }
}
