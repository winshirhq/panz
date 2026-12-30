using System.Text.RegularExpressions;

namespace Panz.Cli.License;

/// <summary>规范化后的激活码（17 位：前缀 + 16 位 Crockford Base32）。</summary>
internal sealed record ParsedCode(string Canonical)
{
    /// <summary>展示形态（4 位一组加连字符），如 <c>P-7K3M-9Q2X-4TRD-8VWN</c>。</summary>
    public string Display => LicenseCode.Format(Canonical);
}

/// <summary>
/// 激活码规格（与服务端 <c>internal/license/license.go</c> 各自实现一次、用同一组测试向量对齐）：
/// <code>
/// 展示形态：&lt;前缀&gt;-&lt;4位&gt;-&lt;4位&gt;-&lt;4位&gt;-&lt;4位&gt;，例 P-7K3M-9Q2X-4TRD-8VWN
/// 前缀    ：P 手工付费 / R 服务端额度兑换
/// 随机部分：16 个 Crockford Base32 字符（0123456789ABCDEFGHJKMNPQRSTVWXYZ，无 I/L/O/U）
/// 规范化  ：去首尾空白 → 转大写 → 去掉所有 "-" 和空白 → ^[PR][0-9A-HJKMNP-TV-Z]{16}$
/// </code>
/// 码本身不携带签名与到期日：它们都在服务端签发的许可串（<see cref="LicenseVerifier"/>）里。
/// 本类只管码的格式规范化与展示格式化，不读环境变量、不写日志、错误信息不带码原文。
/// </summary>
internal static partial class LicenseCode
{
    public const string PrefixPaid = "P";
    public const string PrefixRedeem = "R";

    /// <summary>Crockford Base32 字母表（不含 I / L / O / U）。</summary>
    public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>随机部分长度（16 字符）。</summary>
    public const int RandomLength = 16;

    /// <summary>规范化后总长度：前缀 1 + 随机 16。</summary>
    public const int CanonicalLength = RandomLength + 1;

    [GeneratedRegex(@"^[PR][0-9A-HJKMNP-TV-Z]{16}$")]
    private static partial Regex CanonicalRe();

    /// <summary>
    /// 规范化：去首尾空白 → 转大写 → 去掉所有 <c>-</c> 和空白 → 必须匹配
    /// <c>^[PR][0-9A-HJKMNP-TV-Z]{16}$</c>。任何别的字符（含非 ASCII、易混字母 I/L/O/U）都判非法，返回 null。
    /// </summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;

        var sb = new System.Text.StringBuilder(CanonicalLength);
        foreach (var ch in raw)
        {
            if (ch == '-' || char.IsWhiteSpace(ch)) continue;
            if (ch > 127) return null;
            sb.Append(char.ToUpperInvariant(ch));
        }

        var canonical = sb.ToString();
        return CanonicalRe().IsMatch(canonical) ? canonical : null;
    }

    /// <summary>
    /// 把规范化 17 位码按 4 位一组展示：<c>P-7K3M-9Q2X-4TRD-8VWN</c>。
    /// 输入不是 17 位时原样返回（调用方应只传规范化结果）。
    /// </summary>
    public static string Format(string? canonical)
    {
        if (canonical is null) return string.Empty;
        if (canonical.Length != CanonicalLength) return canonical;
        return canonical[..1] + "-" + canonical[1..5] + "-" + canonical[5..9]
               + "-" + canonical[9..13] + "-" + canonical[13..17];
    }

    /// <summary>规范化并返回解析结果；格式非法返回 null（对外统一「激活码无效」）。</summary>
    public static ParsedCode? Parse(string? raw)
    {
        var canonical = Normalize(raw);
        return canonical is null ? null : new ParsedCode(canonical);
    }

    /// <summary>到期判定用北京时间（UTC+8）的今天，格式 YYYYMMDD，可直接与到期日比字符串。</summary>
    public static string TodayBeijing() => TodayBeijing(DateTimeOffset.UtcNow);

    public static string TodayBeijing(DateTimeOffset utcNow)
        => utcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd");

    /// <summary>YYYYMMDD → YYYY-MM-DD；长度不对原样返回（调用方已验过格式）。</summary>
    public static string IsoDate(string yyyymmdd)
        => yyyymmdd.Length == 8 ? $"{yyyymmdd[..4]}-{yyyymmdd[4..6]}-{yyyymmdd[6..]}" : yyyymmdd;

    /// <summary>到期日（YYYY-MM-DD，也接受 8 位 YYYYMMDD）→ YYYYMMDD；解析不了返回 null。</summary>
    public static string? CompactDate(string? iso)
    {
        if (iso is null) return null;
        var s = iso.Trim();
        if (s.Length == 8 && s.All(char.IsAsciiDigit)) return s;
        if (s.Length == 10 && s[4] == '-' && s[7] == '-'
            && s.Replace("-", string.Empty).All(char.IsAsciiDigit))
            return s.Replace("-", string.Empty);
        return null;
    }

    /// <summary>合法到期日（YYYYMMDD 且是真实日期）。</summary>
    public static bool ValidDate(string? s)
    {
        if (s is null || s.Length != 8 || !s.All(char.IsAsciiDigit)) return false;
        return DateOnly.TryParseExact(s, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                   System.Globalization.DateTimeStyles.None, out var d)
               && d.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) == s;
    }

    /// <summary>
    /// 到期判定（唯一口径，与 <c>license.go</c> / API.md §9 §10 一致）：
    /// <c>today &gt; expiresOn</c> 才算过期 —— 到期日当天仍有效，次日 0 点起过期（北京时间）。
    /// 激活、规则下载鉴权、查询档位用同一口径。
    /// </summary>
    public static bool Expired(string expiresOnCompact, string todayCompact)
        => string.CompareOrdinal(todayCompact, expiresOnCompact) > 0;
}
