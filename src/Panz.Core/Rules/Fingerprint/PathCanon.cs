using System.Text;

namespace Panz.Core.Rules.Fingerprint;

/// <summary>
/// 路径规范化：把一条绑死在这台机器上的规则压成机器无关的形式。
///
/// <code>
/// c:\program files\git                          -> program files\git
/// c:\users\me\appdata\local\telegram desktop -> users\&lt;user&gt;\appdata\local\telegram desktop
/// c:\programdata\package cache\{1ceac85d-...}   -> programdata\package cache\{*}
/// </code>
///
/// **规范的唯一目的是「让同一件东西在不同机器上得到同一个串」**，不是「让不同的东西看起来一样」。
/// 所以只抹掉三类真正会变得东西：盘符、用户名、GUID。
/// 其余一律原样保留 —— 包括 Program Files 与 Program Files (x86)（同一个软件可能两个都有，
/// 合并会丢掉一半）、版本号（抹了会吃掉产品名）。
///
/// ⚠️ **Windows 保留用户名不能抹。** 不保留的话 <c>c:\users\default</c> 会和
/// <c>c:\users\me</c> 一起变成 <c>users\&lt;user&gt;</c> —— 前者被后者的 wide 条目吃掉，
/// 整棵不再进待复核，也就轮不到推导把它归到「其他或公共用户数据」。
/// 实测：279 条规则不保留会撞 1 处，保留后零碰撞。
/// </summary>
public static class PathCanon
{
    /// <summary>
    /// 用户名占位符。
    ///
    /// **不能用 <c>*</c>** —— <see cref="PathGlob"/> 的 <c>*</c> 能跨反斜杠，于是
    /// <c>users\*</c> 会把 <c>users\alice\documents</c> 也吃掉，整棵用户目录全被判成 wide。
    /// 实测：用 <c>*</c> 时 9 972 个目录里有 3 178 个被判 wide（条目本身只有 29 条）。
    ///
    /// <c>&lt;user&gt;</c> 里的尖括号在 Windows 文件名里是非法字符，不可能出现在真实路径上，
    /// 所以替换之后是**纯精确比较**，只匹配该条目所在的那一层。
    /// </summary>
    public const string UserToken = "<user>";

    /// <summary>
    /// Windows 自带的用户目录名。这些不是「某个人的目录」，替换成占位符会跟真实用户撞。
    /// </summary>
    private static readonly HashSet<string> ReservedUserNames = new(StringComparer.Ordinal)
    {
        "default",
        "default user",
        "defaultuser0",
        "public",
        "all users",
    };

    /// <summary>规范化并返回盘符（大写单字符，没有盘符时为空串）。</summary>
    public static string For(string? path, out string volume)
    {
        volume = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        var s = path.Trim();

        if (s.Length >= 2 && s[1] == ':')
        {
            volume = char.ToUpperInvariant(s[0]).ToString();
            s = s[2..];
        }

        // **必须在分段前转小写**：后面拿首段比 "users" 用的是 Ordinal，
        // 大小写不一致会让「第二段是用户名」这条规则整个失效（自检探针抓到过）。
        s = s.ToLowerInvariant();

        var segments = s.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return string.Empty;

        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < segments.Length; i++)
        {
            if (sb.Length > 0)
                sb.Append('\\');

            var seg = segments[i];

            // users\<名> —— 只动第二段，且不碰保留名
            if (i == 1 && segments[0].Equals("users", StringComparison.Ordinal))
            {
                sb.Append(ReservedUserNames.Contains(seg) ? seg : UserToken);
                continue;
            }

            sb.Append(CanonSegment(seg));
        }

        // 大小写在这里统一收口。调用方不用先 ToLower。
        return sb.ToString().ToLowerInvariant();
    }

    /// <summary>
    /// 本机用户的**目录名**（`%USERPROFILE%` 的最后一段），用来展开 <see cref="UserToken"/>。
    /// 不用 <c>Environment.UserName</c>：登录名和用户目录名不一定一致（改过名 / 微软账号）。
    /// </summary>
    public static string LocalUserName()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var name = System.IO.Path.GetFileName(home);
        return string.IsNullOrEmpty(name) ? Environment.UserName : name;
    }

    public static string For(string? path) => For(path, out _);

    /// <summary>
    /// 段内的花括号 GUID → <c>{*}</c>。只认「至少有 8 位十六进制 / 短横线」的花括号内容，
    /// 别的花括号原样留着 —— <c>{</c> 在目录名里不是没有（安装器偶尔用它做占位）。
    /// </summary>
    private static string CanonSegment(string seg)
    {
        var open = seg.IndexOf('{');
        if (open < 0)
            return seg;

        var close = seg.IndexOf('}', open + 1);
        if (close < 0)
            return seg;

        var inner = seg.AsSpan(open + 1, close - open - 1);
        if (inner.Length < 8)
            return seg;

        foreach (var c in inner)
            if (!char.IsAsciiHexDigit(c) && c != '-')
                return seg;

        return string.Concat(seg.AsSpan(0, open), "{*}", seg.AsSpan(close + 1));
    }

    /// <summary>
    /// <paramref name="canonical"/> 是否等于 <paramref name="prefix"/>，或位于它下面。
    ///
    /// **边界必须判**：只看 <c>StartsWith</c> 的话 <c>program files</c> 会吃掉 <c>program filesx</c>。
    /// </summary>
    public static bool IsUnder(string canonical, string prefix)
    {
        if (prefix.Length == 0 || canonical.Length < prefix.Length)
            return false;

        if (!canonical.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        return canonical.Length == prefix.Length || canonical[prefix.Length] == '\\';
    }

    /// <summary>
    /// 首段 → 作用域。返回 null 表示这个首段不在白名单里（不该出现在出厂指纹库）。
    ///
    /// **这是代码里唯一的白名单出处**。`tools/gen_fingerprints.py` 里有一份同样的表，
    /// 那个脚本是一次性导出工具、跑完就不用了，不构成第二处维护点 —— 但**两处必须一起改**，
    /// 少改一边的后果是「脚本能生成、自检拒收」。
    ///
    /// 表只管首段，所以盘符根下的独立目录也算「首段」：`onedrivetemp`（OneDrive 建在 C:\ 下的
    /// 临时目录）2026-11-09 就漏在这 —— 它不在表里，规则有、指纹没有。
    /// </summary>
    /// <summary>
    /// 首段 → 作用域。<c>sys</c> 只认系统盘，<c>any</c> 每个盘都认。
    ///
    /// <c>system volume information</c> 归 <c>any</c>：每个盘都有自己的那一份，
    /// 且各自独立（C 盘那份是系统还原点，D 盘那份不是同一个对象）。
    ///
    /// <c>recovery</c>（2026-12-05 加）：Windows 恢复环境，只有系统盘那一个是真的 ——
    /// 里面的 <c>OEM</c> / <c>customizations</c> 是整机厂的出厂镜像，别的盘上不会有。
    /// </summary>
    public static string? ScopeOf(string head) => head switch
    {
        "windows" or "users" or "programdata" or "onedrivetemp" or "recovery" => "sys",
        "program files" or "program files (x86)" or "$recycle.bin"
            or "system volume information" => "any",
        _ => null,
    };

    /// <summary>
    /// 首段 —— 指纹库按它给通配条目分桶，避免每次匹配都扫全表。
    /// 空路径返回空串。
    /// </summary>
    public static string BucketOf(string canonical)
    {
        if (string.IsNullOrEmpty(canonical))
            return string.Empty;

        var slash = canonical.IndexOf('\\');
        return slash < 0 ? canonical : canonical[..slash];
    }
}
