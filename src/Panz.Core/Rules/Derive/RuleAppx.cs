using System.Text.RegularExpressions;

namespace Panz.Core.Rules.Derive;

/// <summary>
/// AppX 层：按 AppX 包归属应用。**移植 <c>derive_rules.ps1:633–716</c>**。
///
/// 三条路径：
///   · <c>WindowsApps\&lt;包名&gt;_&lt;版本&gt;_&lt;arch&gt;_&lt;res&gt;_&lt;pub&gt;</c> → 解析出包名，按 <c>appxByPkg</c> 查，生成 pattern
///   · <c>Packages\&lt;包名&gt;_&lt;pub&gt;</c>（不带版本）→ 剥掉 13 位哈希，按包名查，生成 pattern
///   · InstallLocation 精确命中 <c>appxByLoc</c> → 直接归属，不生成 pattern
///
/// ⚠️ 没有友好名的包（DisplayName 回退成包名）一律不建 app —— 那是 VCLibs / WidgetsPlatformRuntime
/// 这类组件，名字长成 <c>Microsoft.xxx.yyy</c>，建出来就是垃圾应用。
/// </summary>
internal static class RuleAppx
{
    // lint-exempt: AppX 安装根是位置常量（UWP 只装在这两个地方），entries 里没有也不该有对应条目
    private static readonly string WappsRoot = "c:\\program files\\windowsapps\\";
    private static readonly string PkgRoot = "c:\\users\\" + Environment.UserName.ToLowerInvariant() + "\\appdata\\local\\packages\\";   // lint-exempt: 同上

    /// <summary>AppX 层生成的 pattern 只允许落在 WindowsApps / Packages 下（闸门 E_PATTERN_UNSCOPED 判据）。</summary>
    public static IReadOnlyList<string> AllowedPatternPrefixes { get; } = [WappsRoot, PkgRoot];

    internal static DeriveCandidate? TryResolve(
        string path,
        long alloc,
        EvidenceIndex evidence,
        ExistingAppMatcher matcher,
        AppMap map,
        out string skipReason)
    {
        skipReason = string.Empty;

        AppxEntry? appxEntry = null;
        string pattern = string.Empty;
        var confidence = 0;
        var ruleName = string.Empty;

        if (path.StartsWith(WappsRoot, StringComparison.OrdinalIgnoreCase))
        {
            var leaf = path[WappsRoot.Length..];
            if (leaf.Length > 0 && leaf.IndexOf('\\') < 0)
            {
                var parsed = AppxKey.Parse(leaf);
                if (parsed.Ok)
                {
                    var pkgKey = parsed.Package.ToLowerInvariant();
                    if (evidence.AppxByPkg.TryGetValue(pkgKey, out var found))
                        appxEntry = found;
                    // 和规则页「自动转通配」用的是同一条口径（<see cref="AppxKey.PatternOf"/>），
                    // 只是这里已经确认在 WindowsApps 根下，直接用解析出来的包名拼更快。
                    pattern = WappsRoot + pkgKey + "_*";
                    confidence = 92;
                    ruleName = "AppX/文件夹名";
                }
            }
        }
        else if (path.StartsWith(PkgRoot, StringComparison.OrdinalIgnoreCase))
        {
            var leaf = path[PkgRoot.Length..];
            if (leaf.Length > 0 && leaf.IndexOf('\\') < 0)
            {
                // 目录名形如 Microsoft.Windows.Photos_8wekyb3d8bbwe（不带版本号）
                var pkgKey = Regex.Replace(leaf, "_[a-z0-9]{13}$", string.Empty, RegexOptions.IgnoreCase).ToLowerInvariant();
                if (evidence.AppxByPkg.TryGetValue(pkgKey, out var found))
                    appxEntry = found;
                pattern = PkgRoot + pkgKey + "*";
                confidence = Confidence.AppxPackage;
                ruleName = "AppX/包目录";
            }
        }
        else if (evidence.AppxByLoc.TryGetValue(path, out var byLoc))
        {
            appxEntry = byLoc;
            confidence = 94;
            ruleName = "AppX/安装目录";
        }

        if (confidence == 0)
            return null;

        var displayName = appxEntry?.DisplayName ?? string.Empty;

        // 没有友好名的包（DisplayName 回退成包名）→ 判为组件，不建 app
        if (appxEntry is not null && displayName == appxEntry.Name)
        {
            skipReason = $"AppX 无友好名（{displayName}），判为组件";
            return null;
        }

        var key = NameKey.Normalize(displayName);
        var match = matcher.Find(key);

        var appName = match.Name;
        var nameReview = false;
        var nameIsNew = false;

        if (appName.Length == 0)
        {
            if (displayName.Length > 0)
            {
                appName = displayName.Trim();

                // ⚠️ 这里只标记「新建主体」，**不设 nameReview** —— 和 <see cref="RuleUninstall"/>
                // 同一条口径（2026-11-29 对齐，那边 2026-11-04 就改了）。
                // 包清单里的 DisplayName 本身就是权威名字来源，第一次出现不需要人确认。
                // 混在一起过的后果实测过：首扫时规则表是空的，每个 UWP 都是新名字 →
                // name_review 全为 1 → `AutoClassify.IsEligible` 的 app 档要求 !NameReview →
                // 分数再高也一条都不自动归档（用户 2026-11-29 报的 10 条 conf 92）。
                nameIsNew = true;
            }
            else
            {
                confidence = 0;
            }
        }
        else if (match.Score < 0.85)
        {
            // 复用了既有应用名、但相似度只有 0.70~0.84 —— 这个才真要人看一眼（选错主体比新建更贵）
            nameReview = true;
        }

        if (appName.Length == 0)
            return null;

        var (category, inferred) = CategoryResolver.Resolve(
            map.Categories, displayName, string.Empty, path, map.CategoryOfApp(appName));

        return new DeriveCandidate(
            Path: pattern.Length > 0 ? string.Empty : path,
            Pattern: pattern,
            Sample: pattern.Length > 0 ? path : string.Empty,
            Kind: "app",
            App: appName,
            Category: category,
            CatInferred: inferred,
            NameReview: nameReview,
            Confidence: confidence,
            Rule: ruleName,
            Evidence: $"AppX {displayName} | {path}",
            Note: $"自动推导 · AppX：AppX 包「{displayName}」。" + (nameIsNew ? "（新建主体，名字取自包清单）" : string.Empty),
            Alloc: alloc);
    }
}
