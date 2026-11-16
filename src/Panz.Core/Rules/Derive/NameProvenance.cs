namespace Panz.Core.Rules.Derive;

/// <summary>
/// 「名字为什么变了」的补白。
///
/// 判据文案里引用的都是**证据上的名字** —— 开始菜单快捷方式名、exe 产品名、
/// 卸载项 DisplayName；而最终写进候选的 <c>App</c> 会被别名表改写，或并入已有的同名主体。
/// 两者不一致时，用户看到的就是「备注说名字取自 Sunshine，主体名却是
/// Sunshine 串流服务器（LizardByte）」，像是文案写错了（2026-11-05 报的）。
///
/// 只在真的不一致时补一句，一致就不占字数 —— 判据文案本来就该短。
/// </summary>
internal static class NameProvenance
{
    public static string Suffix(string evidenceName, string appName, in AppMatch match)
    {
        if (string.IsNullOrWhiteSpace(evidenceName) || string.IsNullOrWhiteSpace(appName))
            return string.Empty;

        var evidence = evidenceName.Trim();
        var final = appName.Trim();
        if (string.Equals(evidence, final, StringComparison.Ordinal))
            return string.Empty;

        return match.Via switch
        {
            // 别名表是人工维护的精确知识，改名的理由就在那里
            "alias" or "alias-new" => $"名字「{evidence}」按别名表归到「{final}」。",
            // 跟既有主体同名 / 相似 / 品牌兜底：不是改名，是并过去
            "key" or "similar" or "brand" => $"与既有主体「{final}」对上，归并过去。",
            // 其余情况（理论上到不了）也说清楚最终用了哪个
            _ => $"最终名字取「{final}」。",
        };
    }
}
