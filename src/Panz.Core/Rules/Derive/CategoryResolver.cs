using System.Text.RegularExpressions;

namespace Panz.Core.Rules.Derive;

/// <summary>
/// 给新应用定类别。**移植 <c>Get-DwCategoryFromApp</c> + <c>Resolve-DwCategory</c>**。
///
/// 顺序：名称/发行商关键词（③表）→ 路径关键词（①②表）→ 「其他」。
/// 「其他」是兜底，不代表判准了，必须带 <c>Inferred</c> 标记，报告里单列。
///
/// ⚠️ 永远不能返回空类别 —— 空类别是杂项（appIdx = -1）的专属，应用必须有一类。
/// </summary>
public static partial class CategoryResolver
{
    [GeneratedRegex(@"[^\p{L}\p{Nd}\.\+\#\-]+")]
    private static partial Regex NoiseRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"[\u4e00-\u9fff\u3040-\u30ff\uac00-\ud7af]")]
    private static partial Regex CjkRegex();

    /// <summary>按「应用名 / 产品名 / 描述 / 发行商」判类别，判不出来返回空串。</summary>
    public static string FromApp(string name, string product = "", string description = "", string publisher = "")
    {
        var parts = new[] { name, product, description, publisher }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToArray();

        if (parts.Length == 0)
            return string.Empty;

        var raw = string.Join(' ', parts).ToLowerInvariant();
        // 保留字母（含中文）、数字与产品名里有语义的 . + # -，其余压成空格
        raw = NoiseRegex().Replace(raw, " ");
        var hay = " " + WhitespaceRegex().Replace(raw, " ").Trim() + " ";

        foreach (var (category, keys) in Fingerprint.Fingerprints.AppCategoryGroups)
        {
            foreach (var key in keys)
            {
                // 中日韩：子串匹配（中文没有词边界，"夸克浏览器" 里取不到 " 夸克 "）
                if (CjkRegex().IsMatch(key))
                {
                    if (hay.Contains(key, StringComparison.Ordinal))
                        return category;
                }
                else if (hay.Contains(" " + key + " ", StringComparison.Ordinal))
                {
                    // ASCII：整词匹配，'git' 不会命中 'digital'
                    return category;
                }
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// 最终类别 + 是否属于推断。先按名字判，判不出来退到路径关键词，仍为空才归「其他」。
    /// </summary>
    /// <param name="pinned">
    /// 该应用**已经**被规则固定住的类别（调用方从 <see cref="AppMap.CategoryOfApp"/> 取，没有就传 null）。
    ///
    /// 有它就跟着它走，不再按名字猜。理由：「同一应用只能有一个类别」在
    /// <see cref="CandidateGate"/> 里是**硬错误**（<c>E_CAT_CONFLICT</c>），猜出来的跟已固定的
    /// 不一致时整条候选会被丢弃 —— 2026-11-04 <c>C:\Program Files\Microsoft OneDrive</c>
    /// 就是这么变成「待定」的：用户已经把 OneDrive 固定成「云盘与同步」，exe 层猜出「其他」，
    /// 候选直接没了。用户的选择本来就该压过程序的猜测。
    /// </param>
    public static (string Category, bool Inferred) Resolve(
        IReadOnlyList<string> declaredCategories,
        string name,
        string publisher,
        string path,
        string? pinned = null)
    {
        // 已固定的类别优先。类别表里已经没有这个名字（用户删过）时才退回猜。
        if (!string.IsNullOrEmpty(pinned)
            && (declaredCategories.Count == 0 || declaredCategories.Contains(pinned)))
            return (pinned, false);

        var category = FromApp(name, publisher: publisher);
        var inferred = false;

        if (category.Length == 0)
        {
            category = CategoryTable.FromPath(path);
            if (category == CategoryTable.Other)
                inferred = true;
        }

        // 空串 = 没有类别（报表里的「无主」），不能拿来当应用的类别 —— 换成「其他」并标记为推断。
        if (category.Length == 0)
        {
            category = CategoryTable.Other;
            inferred = true;
        }

        if (declaredCategories.Count > 0 && !declaredCategories.Contains(category))
        {
            category = CategoryTable.Other;
            inferred = true;
        }

        return (category, inferred);
    }
}
