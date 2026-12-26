namespace Panz.Core.Rules.Derive;

/// <summary>名字匹配结果。<see cref="Via"/> 说明走的是哪条路，出问题时要靠它定位。</summary>
public readonly record struct AppMatch(string Name, double Score, string Via);

/// <summary>
/// 在既有应用清单里找最匹配的那个。**移植 <c>Find-DwExistingAppName</c>**。
///
/// 顺序：别名表（0.98）→ 键完全相等（1.00）→ 相似度（≥0.70）→ 品牌词兜底（0.75）→ 没匹配。
/// 阈值语义：≥0.85 直接复用；0.70~0.84 复用但标 nameNeedsReview；&lt;0.70 新建。
/// </summary>
public sealed class ExistingAppMatcher
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "windows", "microsoft", "common", "program", "shared", "system", "desktop", "user", "local", "appdata",
    };

    private readonly HashSet<string> _apps;
    private readonly Dictionary<string, string> _byKey = new(StringComparer.Ordinal);

    public ExistingAppMatcher(IEnumerable<string> appNames)
    {
        _apps = new HashSet<string>(appNames, StringComparer.Ordinal);

        foreach (var app in _apps)
        {
            var key = NameKey.Normalize(app);
            if (key.Length > 0)
                _byKey.TryAdd(key, app);
        }
    }

    public int IndexedKeys => _byKey.Count;

    /// <summary>键完全相等（路径词层只认这一条，**不走相似度**）。</summary>
    public bool TryGetByKey(string key, out string appName)
    {
        if (_byKey.TryGetValue(key, out var name))
        {
            appName = name;
            return true;
        }

        appName = string.Empty;
        return false;
    }

    /// <summary>别名命中且目标确实存在。</summary>
    public bool TryGetAliasTarget(string key, out string appName)
    {
        if (Fingerprint.Fingerprints.Aliases.TryGetValue(key, out var target) && _apps.Contains(target))
        {
            appName = target;
            return true;
        }

        appName = string.Empty;
        return false;
    }

    public AppMatch Find(string key)
    {
        if (key.Length == 0)
            return new AppMatch(string.Empty, 0.0, "none");

        if (Fingerprint.Fingerprints.Aliases.TryGetValue(key, out var aliasTarget) && _apps.Contains(aliasTarget))
            return new AppMatch(aliasTarget, 0.98, "alias");

        if (_byKey.TryGetValue(key, out var exact))
            return new AppMatch(exact, 1.0, "key");

        // 别名命中但目标还不存在 → **仍然用别名给的规范名**，只是标 alias-new。
        //
        // 原来的做法是「目标不在既有清单里就整条丢掉」，落到产品原名。实测后果：
        // `Program Files\Windows Photo Viewer` 报「Microsoft® Windows® Operating System」，
        // 别名表里明明写着 `windows operating system → Windows 系统组件`。
        // 规则表只有 8 个应用时（新机器 / 无指纹对照），133 条别名基本全废。
        //
        // 放在 key 之后、相似度之前：能归并到既有应用就归并（用户可能自己改过名字），
        // 归并不了才用列表里的规范名。别名是人工维护的精确知识，比相似度可信。
        if (Fingerprint.Fingerprints.Aliases.TryGetValue(key, out var newName))
            return new AppMatch(newName, 0.90, "alias-new");

        var bestName = string.Empty;
        var bestScore = 0.0;

        // 遍历**已归一化**的索引，别每次重新跑正则
        foreach (var pair in _byKey)
        {
            var score = NameKey.Similarity(key, pair.Key);
            if (score > bestScore)
            {
                bestScore = score;
                bestName = pair.Value;
            }
        }

        if (bestScore >= 0.70)
            return new AppMatch(bestName, Math.Round(bestScore, 3), "similar");

        // 品牌词兜底：首词相同且够长、不是通用词 → 同一产品线。
        // 实测需要：「NVIDIA 图形驱动程序 617.42」与既有「NVIDIA 驱动与 App」相似度只有 0.4，
        // 不兜底就会把同一家驱动拆成两个应用。
        // ⚠️ 通用词必须挡住：'windows' 开头能匹配到「Windows 系统组件」，会把安全中心 / Terminal 全吞进去。
        var firstKey = key.Split(' ')[0];
        if (firstKey.Length >= 5 && !StopWords.Contains(firstKey))
        {
            foreach (var pair in _byKey)
            {
                var otherFirst = pair.Key.Split(' ')[0];
                if (otherFirst == firstKey && NameKey.TailOverlap(key, pair.Key, firstKey))
                    return new AppMatch(pair.Value, 0.75, "brand");
            }
        }

        return new AppMatch(string.Empty, Math.Round(bestScore, 3), "none");
    }
}
