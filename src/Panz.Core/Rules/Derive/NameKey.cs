using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Panz.Core.Rules.Derive;

/// <summary>
/// 名字归一化与相似度。**逐行移植 <c>lib/Dw.Rules.ps1</c> 的
/// <c>ConvertTo-DwNameKey</c> / <c>Get-DwNameSimilarity</c> / <c>Test-DwNameTailOverlap</c>**。
///
/// 为什么值得单独一层：别名表的键就是这个函数的输出，键一变全部历史规则的匹配结果都变。
/// 归一化规则看着杂，但每一条都对应过真实事故（注释里保留原因）。
/// </summary>
public static partial class NameKey
{
    [GeneratedRegex(@"[\u00ae\u2122\u00a9]")]
    private static partial Regex TrademarkRegex();

    [GeneratedRegex(@"\s*[\(\[\{【][^\)\]\}】]*[\)\]\}】]\s*$")]
    private static partial Regex TrailingBracketRegex();

    [GeneratedRegex(@"(?i)\b(for windows|desktop app|(?:64|32)[-\s]?bit|x64|x86|电脑版|官方版|客户端)\b")]
    private static partial Regex PlatformWordRegex();

    [GeneratedRegex(@"(?i)\b(ltsc|professional|pro plus|pro|plus|premium|standard|ultimate|enterprise|edition|preview|beta|insider)\b")]
    private static partial Regex EditionWordRegex();

    [GeneratedRegex(@"(?i)\s+(v|version)?\s*\d+(\.\d+)*\s*$")]
    private static partial Regex TrailingVersionRegex();

    [GeneratedRegex(@"(?i),?\s*\b(inc|incorporated|ltd|limited|llc|corp|corporation|co|gmbh)\.?\s*$")]
    private static partial Regex CompanySuffixRegex();

    [GeneratedRegex(@"(?i)^(microsoft|ms)\s+")]
    private static partial Regex MicrosoftPrefixRegex();

    [GeneratedRegex(@"[^\p{L}\p{Nd}\.\+\#\-_]+")]
    private static partial Regex NoiseRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    private static readonly char[] TrimChars = [' ', '-', '_', '.', '#', '+'];

    /// <summary>把产品名折成「可比对的键」。别名表、既有应用索引、相似度全用它。</summary>
    public static string Normalize(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        var s = name.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        s = TrademarkRegex().Replace(s, " ");

        // 特例：Store 的名字里带 "Microsoft"，剥前缀后会变成空壳，单独挡掉
        if (s.Trim() == "microsoft store")
            return "microsoft store";

        // 尾部括号最多剥 3 层：(x64) / (Preview) / 【官方版】
        for (var i = 0; i < 3; i++)
        {
            var stripped = TrailingBracketRegex().Replace(s, " ");
            if (stripped == s)
                break;
            s = stripped;
        }

        s = PlatformWordRegex().Replace(s, " ");
        // 版本档位词：不剥掉的话 "Office LTSC 2024" 会折成 "office ltsc"，与既有 "Microsoft Office"
        // 的键 "office" 只有 0.55 相似度，会被当成新应用新建一条近义应用。
        s = EditionWordRegex().Replace(s, " ");
        // 尾部版本号：允许 "24.08" 也允许裸 "2024"（必须有空格分隔，否则 "7-zip" 会被剥成 "zip"）
        s = TrailingVersionRegex().Replace(s, " ");
        s = CompanySuffixRegex().Replace(s, " ");
        // ⚠️ 只剥 microsoft / ms，**不剥 windows**：剥了会让 "Windows Media Player" 的键变成
        //    "media player"，正好撞上别名表里指向另一个应用的条目，静默归错。
        s = MicrosoftPrefixRegex().Replace(s, " ");

        // 保留 - 与 _：'7-zip' 里的横线是产品名的一部分，换成空格后与别名表的键对不上
        s = NoiseRegex().Replace(s, " ");
        s = WhitespaceRegex().Replace(s, " ").Trim();
        // 去完噪声词会留下悬挂的分隔符（"PotPlayer-64 bit" → "potplayer-"）
        return s.Trim(TrimChars);
    }

    /// <summary>
    /// 两个键的相似度（0~1）。不用编辑距离：长短名（"NVIDIA 驱动与 App" vs "NVIDIA"）
    /// 用编辑距离反而不如「包含」判得准，而且那是 O(n×m) × 数万次。
    /// </summary>
    public static double Similarity(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return 0.0;

        if (a == b)
            return 1.0;

        var shortKey = a;
        var longKey = b;
        if (a.Length > b.Length)
        {
            shortKey = b;
            longKey = a;
        }

        // 短名被长名完整包含且本身够长（≥4）→ 同一个产品。
        // 实测需要：「NVIDIA 驱动与 App」与卸载项「NVIDIA」比值只有 0.46，按 0.6 卡会判成两个；
        // 4 字符下限挡的是 "pro"/"app" 这类碎片。
        if (shortKey.Length >= 4 && longKey.Contains(shortKey, StringComparison.Ordinal)
            && shortKey.Length * 1.0 / longKey.Length >= 0.4)
            return 0.90;

        var best = 0.0;

        var ta = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var tb = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (ta.Length > 0 && tb.Length > 0)
        {
            var inter = ta.Count(tb.Contains);
            var dice = 2.0 * inter / (ta.Length + tb.Length);
            if (dice > best) best = dice;
        }

        // 2-gram Dice（只在短串上跑，长名字会退化成随机相似）
        if (a.Length <= 40 && b.Length <= 40 && a.Length >= 2 && b.Length >= 2)
        {
            var ga = Bigrams(a);
            var gb = Bigrams(b);
            var inter2 = ga.Count(gb.Contains);
            var dice2 = 2.0 * inter2 / (ga.Count + gb.Count);
            if (dice2 > best) best = dice2;
        }

        return Math.Round(best, 3);
    }

    /// <summary>
    /// 品牌词兜底的附加判据：去掉品牌词后，两边还要有共同片段。
    /// 品牌词相同只说明同一厂商 —— <c>NVIDIA PhysX</c> 与 <c>NVIDIA 图形驱动程序</c> 是两个产品。
    ///
    /// ⚠️ 按**词**比不按字符比：`Intel(R) Management Engine Components` 与
    /// `Intel Driver &amp; Support Assistant` 会因为 `an`/`nt`/`er` 这类二元组相交而被并成一个。
    /// </summary>
    public static bool TailOverlap(string a, string b, string brand)
    {
        var sa = Tokens(a, brand);
        var sb = Tokens(b, brand);

        // 任一侧剥完品牌词什么都不剩 → 不合并：没有证据说明是同一产品，宁可新建
        if (sa.Count == 0 || sb.Count == 0)
            return false;

        return sa.Overlaps(sb);
    }

    private static HashSet<string> Tokens(string value, string brand)
    {
        var text = value.ToLowerInvariant();
        if (!string.IsNullOrEmpty(brand))
            text = text.Replace(brand.ToLowerInvariant(), " ", StringComparison.Ordinal);

        var set = new HashSet<string>(StringComparer.Ordinal);

        // ASCII 词：长度 ≥3，避开 of / and 这类碎片
        foreach (Match m in AsciiTokenRegex().Matches(text))
            set.Add("w:" + m.Value);

        // 中文二元组：先按连续中文切块再取二元，避免跨标点拼接
        foreach (Match m in CjkTokenRegex().Matches(text))
        {
            var block = m.Value;
            for (var i = 0; i < block.Length - 1; i++)
                set.Add("#" + block.Substring(i, 2));
        }

        return set;
    }

    private static HashSet<string> Bigrams(string value)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < value.Length - 1; i++)
            set.Add(value.Substring(i, 2));
        return set;
    }

    [GeneratedRegex(@"[a-z0-9]{3,}")]
    private static partial Regex AsciiTokenRegex();

    [GeneratedRegex(@"[\u4e00-\u9fff]{2,}")]
    private static partial Regex CjkTokenRegex();
}
