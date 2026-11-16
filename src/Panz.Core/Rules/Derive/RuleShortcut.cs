namespace Panz.Core.Rules.Derive;

/// <summary>
/// 快捷方式层：开始菜单快捷方式反查。**移植 <c>derive_rules.ps1:842–958</c>**。
///
/// 快捷方式直接给出「哪个 exe 装在哪个目录」，是卸载项缺失 / 指向上一层 / 绿色版软件时
/// 唯一不依赖安装器自觉的证据。
///
/// 名字取开始菜单显示名。多条命中时优先「与目录名同名」的那条（conf 90）；否则取词级公共前缀
/// （Git Bash / Git CMD / Git GUI 都在 <c>Program Files\Git</c> 下 → 取 Git，conf 84），
/// 单条不剥词。
///
/// ⚠️ 容器门禁：快捷方式只能证明「这个目录里有它在跑」，不能证明「这个目录属于它」。
/// 零规则空跑实测 <c>C:\Program Files</c> 下 7 条快捷方式分属 7 个一级子目录，取最浅一条会把
/// 安装区根容器命名成「WSL」。
/// </summary>
internal static class RuleShortcut
{
    private static readonly HashSet<string> StopPrefix = new(StringComparer.Ordinal)
    {
        "the", "new", "program", "app", "apps",
    };

    internal static DeriveCandidate? TryResolve(
        string path,
        long alloc,
        IReadOnlyList<string> kids,
        EvidenceIndex evidence,
        ExistingAppMatcher matcher,
        AppMap map,
        ProductProbe probe,
        out string blockReason)
    {
        blockReason = string.Empty;

        var sorted = evidence.LnkForDir(path);

        if (sorted.Count == 0)
            return null;

        // 容器门禁：命中目标若分居 ≥2 个一级子目录，说明这些快捷方式各属于不同的孩子
        var topDirs = new HashSet<string>(StringComparer.Ordinal);
        var prefix = path + "\\";
        foreach (var shortcut in sorted)
        {
            var target = shortcut.Target;
            if (!target.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            var rel = target[prefix.Length..];
            var index = rel.IndexOf('\\');
            if (index > 0)
                topDirs.Add(rel[..index].ToLowerInvariant());
        }

        if (ContainerCheck.LooksContainer(path, kids, probe))
        {
            blockReason = "快捷方式所在的目录是容器（结构性容器根，或直接子目录 ≥2 个独立产品）";
            return null;
        }

        if (topDirs.Count >= 2)
        {
            blockReason = $"{sorted.Count} 条快捷方式分居 {topDirs.Count} 个一级子目录，各属于不同应用";
            return null;
        }

        var leafKey = NameKey.Normalize(path.Split('\\')[^1]);

        // 目录里的快捷方式去重后只剩一个名字时，那是「单条」，不是「多条」。
        // 实测：Program Files (x86) 下 2 条快捷方式都叫 Steam（用户级 + 全局级各一份），
        // 按原始条数判多条会走进公共前缀分支。
        var uniqNames = sorted.Select(s => s.Name).Distinct(StringComparer.Ordinal).ToArray();

        string picked = string.Empty;
        var pickRule = string.Empty;
        var confidence = 82;

        // ① 与目录名同名的那条最可信
        foreach (var shortcut in sorted)
        {
            if (leafKey.Length > 0 && NameKey.Normalize(shortcut.Name) == leafKey)
            {
                picked = shortcut.Name;
                pickRule = "快捷方式/与目录同名";
                confidence = 90;
                break;
            }
        }

        // ② 多条但都不同名 → 词级公共前缀。只有 ≥2 个**不同名字**时做，且前缀 ≥3 字符、不是通用词
        if (picked.Length == 0 && uniqNames.Length >= 2)
        {
            var firstWords = sorted[0].Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var common = string.Empty;

            for (var wordCount = 1; wordCount <= firstWords.Length; wordCount++)
            {
                var candidate = string.Join(' ', firstWords[..wordCount]);
                var allHit = true;

                foreach (var shortcut in sorted)
                {
                    if (shortcut.Name != candidate
                        && !shortcut.Name.StartsWith(candidate + " ", StringComparison.OrdinalIgnoreCase))
                    {
                        allHit = false;
                        break;
                    }
                }

                if (allHit)
                    common = candidate;
                else
                    break;
            }

            if (common.Length >= 3 && !StopPrefix.Contains(common.ToLowerInvariant()))
            {
                picked = common;
                pickRule = "快捷方式/公共前缀";
                confidence = 84;
            }
        }

        // ③ 都失手 → 取 Target 最浅的一条（= 最靠近安装根的主程序）
        if (picked.Length == 0)
        {
            picked = sorted[0].Name;
            pickRule = "快捷方式/主入口";
        }

        var key = NameKey.Normalize(picked);
        var match = matcher.Find(key);

        var appName = match.Name;
        var nameReview = true;
        if (appName.Length > 0 && match.Score >= 0.85)
            nameReview = false;
        if (appName.Length == 0)
            appName = picked.Trim();

        var (category, inferred) = CategoryResolver.Resolve(
            map.Categories, picked, string.Empty, path, map.CategoryOfApp(appName));

        return new DeriveCandidate(
            Path: path,
            Pattern: string.Empty,
            Sample: string.Empty,
            Kind: "app",
            App: appName,
            Category: category,
            CatInferred: inferred,
            NameReview: nameReview,
            Confidence: confidence,
            Rule: pickRule,
            Evidence: $"开始菜单快捷方式 {sorted.Count} 条：{string.Join('、', uniqNames)}；最浅 Target={sorted[0].Target}",
            Note: $"自动推导 · 快捷方式：该目录下有开始菜单快捷方式指向其内部 exe（{string.Join('、', uniqNames)}），据此命名。"
                  + NameProvenance.Suffix(picked, appName, match),
            Alloc: alloc);
    }
}
