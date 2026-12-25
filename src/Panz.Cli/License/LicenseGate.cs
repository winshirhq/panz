namespace Panz.Cli.License;

/// <summary>
/// 许可 gate（G7）：需要**有效激活**（<c>Present &amp;&amp; Valid &amp;&amp; !Expired</c>）的命令，
/// 在 <c>Program.Main</c> 里 <c>AppPaths.Use</c> 之后、<c>SqliteNative.EnsureLoaded</c> / <c>--out</c>
/// 建文件 / <c>Store.Open</c> 之前统一拦截 —— 未激活 / 已过期只打一行 stderr、exit 3，
/// **不产生任何输出文件 / 库文件**。
///
/// 需要 gate 的命令：<c>export-ndjson</c>、<c>import-ndjson</c>、<c>store dump</c>、
/// <c>store dump-attribution</c>、<c>store dump-pending</c>、<c>migrate</c>、<c>pending apply</c>。
/// 不 gate：<c>store --help</c> / 无子命令 / <c>store prune</c> / <c>store self-test</c>，
/// 以及任何带 <c>--help</c> / <c>-h</c> 的 usage 调用。
/// 其它命令的原有许可行为不动（view / overview 的新试用限在各自命令里）。
/// </summary>
internal static class LicenseGate
{
    /// <summary>需要 gate 时返回命令标签（如 <c>store dump</c> / <c>pending apply</c>），否则 null。</summary>
    public static string? GatedCommand(string[] args)
    {
        if (args.Length == 0) return null;

        if (args[0] == "pending")
            return args.Length > 1 && args[1] == "apply" ? "pending apply" : null;

        if (args[0] == "store")
        {
            if (args.Length < 2) return null;
            return args[1] is "dump" or "dump-attribution" or "dump-pending" ? "store " + args[1] : null;
        }

        return args[0] switch
        {
            "export-ndjson" or "import-ndjson" or "migrate" => args[0],
            _ => null,
        };
    }

    private static bool IsHelpInvocation(string[] args)
    {
        for (var i = 1; i < args.Length; i++)
            if (args[i] is "-h" or "--help")
                return true;
        return false;
    }

    /// <summary>放行返回 0；拒绝时把原因写到 stderr 并返回 3。</summary>
    public static int Check(string[] args)
    {
        var cmd = GatedCommand(args);
        if (cmd is null || IsHelpInvocation(args))
            return 0;

        var rt = LicenseRuntime.Evaluate(CliConfig.Load(), LicenseCode.TodayBeijing());
        if (IsValidActivation(rt)) return 0;

        Console.Error.WriteLine(DenyMessage(cmd, rt));
        return 3;
    }

    public static bool IsValidActivation(LicenseRuntime rt)
        => rt.Present && rt.Valid && !rt.Expired;

    /// <summary>未激活：<c>&lt;命令&gt; 需要已激活的 Pro 激活码：先运行 panzcli activate &lt;激活码&gt;</c>；已过期给到期日。</summary>
    public static string DenyMessage(string cmd, LicenseRuntime rt)
        => rt.Expired
            ? $"激活码已过期（到期日 {rt.ExpiresAtIso}）：{cmd} 需要有效激活码，续期或重新激活后再试。"
            : $"{cmd} 需要已激活的 Pro 激活码：先运行 panzcli activate <激活码>";
}
