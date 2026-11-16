namespace Panz.Core;

/// <summary>
/// 挡掉 Git Bash 风格的路径。
///
/// 为什么要有：<c>/c/Users/…</c> 在 .NET 里不是「C 盘下的 Users」，而是「**当前盘的根** + c/Users/…」——
/// <c>Path.GetFullPath("/c/Users/x")</c> 得到 <c>c:\c\Users\x</c>。程序不会报错，
/// <c>Store.Open</c> 还会顺手把父目录建出来，于是盘根下多出一棵 <c>C:\c\…</c>。
/// 2026-11-05 就这么丢了一个测试库在那里（19:46 建的，第二天才被发现）。
///
/// 只认**整个参数**就是这种形状的情况；不往 JSON 字符串里钻 —— 那是数据，不是路径。
/// 参数值里带空格的名字（比如 <c>/c/Program Files/x</c>）也认，因为 Playwright 那种引号拆分
/// 不在我们的用法里，命令行给的都是整串。
/// </summary>
public static class PosixPathGuard
{
    /// <summary>返回第一个可疑参数（含 <paramref name="extra"/> 里的环境变量值），没有则 null。</summary>
    public static string? Find(string[] args, params string?[] extra)
    {
        foreach (var arg in args)
            if (arg is not null && LooksLikePosix(arg))
                return arg;

        foreach (var value in extra)
            if (!string.IsNullOrWhiteSpace(value) && LooksLikePosix(value))
                return value;

        return null;
    }

    /// <summary>
    /// <c>/c</c>、<c>/c/Users/x</c>、<c>/tmp/x</c> 都算。判据是「以斜杠开头、后面还有点东西」——
    /// panzcli / Panz 没有 <c>/x</c> 这种选项写法，斜杠开头的参数只可能是路径。
    /// </summary>
    public static bool LooksLikePosix(string value)
        => value.Length > 1 && value[0] == '/' && value[1] != '/';

    /// <summary>给用户看的解释。CLI 和 App 共用这一句，别两处各写一个版本。</summary>
    public static string Message(string arg)
        => $"「{arg}」看着是 Git Bash / POSIX 路径。Windows 会把它解析成「当前盘根 + {arg.TrimStart('/')}」，"
           + "父目录会被默默建到盘根下面（/c/Users/… → C:\\c\\Users\\…，/tmp/x → C:\\tmp\\x）。"
           + "请写成 C:\\Users\\… 这种 Windows 路径。";
}
