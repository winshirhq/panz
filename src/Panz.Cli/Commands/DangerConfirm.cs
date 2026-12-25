namespace Panz.Cli.Commands;

/// <summary>
/// 危险命令确认门（需求 2026-12-25-cli-danger-confirm）：
/// 危险区四个命令（<see cref="HelpRegistry.DangerousKeys"/>：migrate / import-ndjson /
/// store prune / reclassify）正常调用时必须带<b>恰好等于</b> <c>-y</c> 的 token，
/// 否则不做任何事：只往 stderr 打一行该命令的 <see cref="HelpRegistry.HelpEntry.ConfirmLine"/> 并返回 1。
///
/// 位置：<c>Program.Main</c> 里 <see cref="License.LicenseGate"/> 之后、
/// <c>prompt</c> 早退与 <c>SqliteNative.EnsureLoaded</c> / <c>--out</c> / 分发之前 ——
/// 未激活 / 已过期时 migrate / import-ndjson 仍先走许可 gate exit 3；被挡下时
/// 不建库、不动库、不写 --out、不加载 e_sqlite3.dll、不建数据根文件、不触发 AutoCheck 联网。
///
/// 判定清单以 <see cref="HelpRegistry.DangerousKeys"/> 为准（不另写一份）；<c>-y</c> 可放
/// 命令后任意位置，<c>--yes</c> / <c>-Y</c> 不算。带 <c>-y</c> 时行为与未加门前完全一致
/// （四个命令的现有参数解析都忽略不认识的 <c>-y</c>）。
/// </summary>
internal static class DangerConfirm
{
    /// <summary>
    /// 命中危险命令时返回该命令的确认文案（来自 <c>HelpRegistry</c> 的 <c>ConfirmLine</c>），
    /// 其它命令 / 参数返回 null。
    /// </summary>
    internal static string? WarningFor(string[] args)
    {
        var key = DangerousKeyOf(args);
        return key is null ? null : HelpRegistry.Get(key).ConfirmLine;
    }

    /// <summary>args 里存在恰好等于 <c>-y</c> 的 token（<c>StringComparer.Ordinal</c>）才算确认。</summary>
    internal static bool Confirmed(string[] args)
        => args.Contains("-y", StringComparer.Ordinal);

    /// <summary>
    /// 危险命令且未带 <c>-y</c>：stderr 打一行确认文案并返回 1（调用方直接 return，不执行命令）；
    /// 其余情况返回 0。
    /// </summary>
    internal static int Check(string[] args)
    {
        if (Confirmed(args)) return 0;
        var warning = WarningFor(args);
        if (warning is null) return 0;
        Console.Error.WriteLine(warning);
        return 1;
    }

    /// <summary>按 <see cref="HelpRegistry.DangerousKeys"/> 判定 args 对应哪个危险键（含 <c>store prune</c> 两个 token）。</summary>
    private static string? DangerousKeyOf(string[] args)
    {
        if (args.Length == 0) return null;

        var first = args[0];
        if (HelpRegistry.DangerousKeys.Contains(first, StringComparer.Ordinal))
            return first;

        if (args.Length > 1)
        {
            var two = first + " " + args[1];
            if (HelpRegistry.DangerousKeys.Contains(two, StringComparer.Ordinal))
                return two;
        }

        return null;
    }
}
