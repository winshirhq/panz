namespace Panz.Core.Rules.Derive;

/// <summary>闸门问题。<c>Severity=error</c> 的候选不能落盘。</summary>
public sealed record GateIssue(string Code, string Severity, string Message);

/// <summary>
/// 候选规则闸门。**移植 <c>lib/Dw.Rules.ps1</c> 的 <c>Test-DwCandidateRule</c>**。
///
/// 为什么需要：推导出来的候选是"猜"的，落盘前必须过一遍合法性。
/// 现有 13 个错误码，这里覆盖到能落盘判定的全部（pattern 那几条留给 AppX 层）。
///
/// ⚠️ 顺序有意义：祖先封闭优先（一条规则写在已封闭的子树里，无论写得多对都不会生效）。
/// </summary>
public static class CandidateGate
{
    public static IReadOnlyList<GateIssue> Check(
        DeriveCandidate candidate,
        AppMap map,
        IReadOnlyList<string> batchPaths)
    {
        var issues = new List<GateIssue>();
        void Add(string code, string severity, string message) => issues.Add(new GateIssue(code, severity, message));

        // G8 祖先封闭（最高优先级）
        if (candidate.Path.Length > 0 && FindSealedAncestor(map, candidate.Path) is { } sealedAncestor)
            Add("E_ANCESTOR_SEALED", "error", $"祖先已被应用「{sealedAncestor.App}」封闭：{sealedAncestor.Path}");

        // G5/G6/G7 形态互斥：wide / nonapp / app 必须三选一
        var hasApp = candidate.App.Length > 0;
        var kinds = (candidate.Kind == "wide" ? 1 : 0) + (candidate.Kind == "nonapp" ? 1 : 0) + (hasApp ? 1 : 0);
        if (kinds != 1)
            Add("E_KIND_AMBIGUOUS", "error", "wide / nonapp / app 必须三选一");

        if (candidate.Kind == "nonapp" && (candidate.Category.Length > 0 || hasApp))
            Add("E_NONAPP_CAT", "error", "nonapp 不能带 cat/app");

        if (candidate.Kind == "wide" && (candidate.Category.Length > 0 || hasApp))
            Add("E_WIDE_CAT", "error", "wide 不能带 cat/app");

        // G1 类别合法 / G2 同一应用只能一个类别
        if (hasApp)
        {
            if (candidate.Category.Length == 0)
                Add("E_CAT_EMPTY", "error", "应用规则必须带 cat");
            else if (candidate.Category == AppMap.CategoryNone)
                Add("E_CAT_UNKNOWN", "error", "应用不能没有类别");
            else if (map.Categories.Count > 0 && !map.Categories.Contains(candidate.Category))
                Add("E_CAT_UNKNOWN", "error", $"类别不在 categories 里：{candidate.Category}");

            var pinned = map.CategoryOfApp(candidate.App);
            if (pinned is not null && pinned != candidate.Category)
                Add("E_CAT_CONFLICT", "error", $"应用「{candidate.App}」已属「{pinned}」，与「{candidate.Category}」冲突");
        }

        // G4 路径重复
        if (candidate.Path.Length > 0)
        {
            if (map.HasExactAppRule(candidate.Path))
                Add("E_DUP_PATH", "error", "精确路径已存在规则");
            if (map.HasExactContainer(candidate.Path))
                Add("E_DUP_PATH", "error", "精确路径已存在 wide 规则");
            if (map.HasExactNonApp(candidate.Path))
                Add("E_DUP_PATH", "error", "精确路径已存在 nonapp 规则");
            if (batchPaths.Contains(candidate.Path))
                Add("E_DUP_PATH", "error", "本批内已有相同路径");
        }

        // G9/G10 pattern 合法性与作用域
        if (candidate.Pattern.Length > 0)
        {
            var star = candidate.Pattern.IndexOf('*');
            if (star < 0)
            {
                Add("E_PATTERN_MISS", "error", "pattern 不含通配符，应写成 path");
            }
            else
            {
                var prefix = candidate.Pattern[..star];
                if (!RuleAppx.AllowedPatternPrefixes.Any(p => prefix.StartsWith(p, StringComparison.Ordinal)))
                    Add("E_PATTERN_UNSCOPED", "error", $"pattern 只允许在 WindowsApps / Packages 下生成：{prefix}");
            }

            // G11/G12 反向吞掉既有精确规则
            foreach (var (path, app, wide, nonApp) in map.ExactRules())
            {
                if (!PathGlob.IsMatch(path, candidate.Pattern))
                    continue;

                if (wide)
                    Add("E_PATTERN_SHADOW_WIDE", "error", $"会吞掉 wide 规则：{path}");
                else if (nonApp)
                    Add("E_PATTERN_SHADOW_NONAPP", "error", $"会吞掉 nonapp 规则：{path}");
                else if (app.Length > 0 && app != candidate.App)
                    Add("E_PATTERN_SHADOW_EXACT", "error", $"会吞掉既有应用「{app}」：{path}");
            }
        }

        return issues;
    }

    /// <summary>
    /// 沿祖先链找「已被 app 规则封闭」的祖先。
    /// build 里父目录一旦有 app 归属就跳过查表，所以写在封闭子树里的规则**永远不会生效**。
    /// </summary>
    private static (string Path, string App)? FindSealedAncestor(AppMap map, string path)
    {
        var cursor = path.ToLowerInvariant().TrimEnd('\\');

        for (var guard = 0; guard < 40; guard++)
        {
            var index = cursor.LastIndexOf('\\');
            if (index <= 2)
                break;

            cursor = cursor[..index];

            if (map.Match(cursor) is { } rule && rule.App.Length > 0)
                return (cursor, rule.App);
        }

        return null;
    }
}
