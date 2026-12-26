using System.Globalization;

namespace Panz.Core.Rules;

/// <summary>
/// 规则库内容版本 <c>pkg</c> 的比较：决定数据根 <c>rules\</c> 下的外部文件还能不能压住内置。
///
/// 背景：外部规则文件（<c>rules\fingerprints.json</c>，含 entries / aliases / appCategoryRules）整份替换内置。
/// 订阅到期后停更的旧规则会一直生效 —— 哪怕客户端升级带了更新的内置规则，也穿不过去。
/// 口径（2026-12-20）：外部 <c>pkg</c> **严格旧于**内置 → 忽略外部、回落内置（文件保留，日志记一行）；
/// 相同 / 外部更新 / 任一方读不出 → 仍用外部（保留手改规则文件临时覆盖的能力，手改不必改 <c>pkg</c>）。
///
/// <c>pkg</c> 口径是「每次内容变化就改（年月日）」（见 <c>docs/SPEC-path-fingerprint.md</c>）：
/// 两边都像日期（<c>yyyy-MM-dd</c> / <c>yyyy-M-d</c>）按日期比，否则按序数比。
/// 缺字段 / 空 / <c>unknown</c> 一律不判旧。
/// </summary>
public static class RulePkg
{
    /// <summary>外部 <c>pkg</c> 是否严格旧于内置 <c>pkg</c>（任一读不出 → <c>false</c>，不判旧）。</summary>
    public static bool IsOlder(string? external, string? builtin)
    {
        var e = Normalize(external);
        var b = Normalize(builtin);
        if (e is null || b is null) return false;

        if (TryParseDay(e, out var ed) && TryParseDay(b, out var bd))
            return ed < bd;

        return string.CompareOrdinal(e, b) < 0;
    }

    private static string? Normalize(string? raw)
    {
        var s = raw?.Trim();
        if (string.IsNullOrEmpty(s) || s.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            return null;
        return s;
    }

    private static bool TryParseDay(string s, out DateOnly day)
        => DateOnly.TryParseExact(s, ["yyyy-MM-dd", "yyyy-M-d"], CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
}
