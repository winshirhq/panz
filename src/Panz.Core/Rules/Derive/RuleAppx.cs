using System.Text.RegularExpressions;

namespace Panz.Core.Rules.Derive;

/// <summary>AppX 目录名的解析结果。</summary>
public readonly record struct AppxFolderName(bool Ok, string Package, string Version, string Arch, string Publisher);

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
internal static partial class RuleAppx
{
    [GeneratedRegex(@"^(?<pkg>.+)_(?<ver>\d+(?:\.\d+){1,3})_(?<arch>[A-Za-z0-9]+)_(?<res>[^_]*)_(?<pub>[A-Za-z0-9]{13})$")]
    private static partial Regex FolderNameRegex();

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
                var parsed = ParseFolderName(leaf);
                if (parsed.Ok)
                {
                    var pkgKey = parsed.Package.ToLowerInvariant();
                    if (evidence.AppxByPkg.TryGetValue(pkgKey, out var found))
                        appxEntry = found;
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
                confidence = 88;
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

        if (appName.Length == 0)
        {
            if (displayName.Length > 0)
            {
                appName = displayName.Trim();
                nameReview = true;
            }
            else
            {
                confidence = 0;
            }
        }
        else if (match.Score < 0.85)
        {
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
            Note: $"自动推导 · AppX：AppX 包「{displayName}」。",
            Alloc: alloc);
    }

    internal static AppxFolderName ParseFolderName(string name)
    {
        var match = FolderNameRegex().Match(name);
        if (!match.Success)
            return new AppxFolderName(false, string.Empty, string.Empty, string.Empty, string.Empty);

        return new AppxFolderName(
            true,
            match.Groups["pkg"].Value,
            match.Groups["ver"].Value,
            match.Groups["arch"].Value,
            match.Groups["pub"].Value);
    }
}
