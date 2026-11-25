using System.Text.Json;

namespace Panz.Core.Rules.Derive;

public sealed record UninstallEntry(string DisplayName, string Publisher, string InstallLocation, bool Component);

public sealed record AppxEntry(string Name, string DisplayName, string InstallLocation);

public sealed record ShortcutEntry(string Name, string AltName, string Target, string Scope);

/// <summary>
/// 三层只读证据的索引。**移植 <c>derive_rules.ps1:265–405</c>**。
/// 数据来自 <c>data/evidence/{uninstall,appx,shortcuts}.json</c>（机器级，不随卷走）。
///
/// 两个口径要记住：
///   · 只有 <c>Component=false</c> 的卸载项能用来**建规则**；组件条目只用来查名字
///   · 同一个 InstallLocation 常常挂多条卸载项（NVIDIA / Intel 这类厂商根），
///     只取第一条等于按枚举顺序命名 —— 实测把 <c>NVIDIA Corporation\NVIDIA App</c> 命名成「NVIDIA 图形驱动程序」
/// </summary>
public sealed class EvidenceIndex
{
    private readonly Dictionary<string, UninstallEntry> _locExact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<UninstallEntry>> _locGroup = new(StringComparer.Ordinal);
    private readonly List<(string Loc, UninstallEntry Entry)> _locList = [];
    private readonly Dictionary<string, AppxEntry> _appxByLoc = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AppxEntry> _appxByPkg = new(StringComparer.Ordinal);
    private readonly List<ShortcutEntry> _shortcuts = [];

    private EvidenceIndex()
    {
    }

    public IReadOnlyDictionary<string, UninstallEntry> LocExact => _locExact;
    public IReadOnlyDictionary<string, List<UninstallEntry>> LocGroup => _locGroup;
    public IReadOnlyList<(string Loc, UninstallEntry Entry)> LocList => _locList;
    public IReadOnlyDictionary<string, AppxEntry> AppxByLoc => _appxByLoc;
    public IReadOnlyDictionary<string, AppxEntry> AppxByPkg => _appxByPkg;
    public IReadOnlyList<ShortcutEntry> Shortcuts => _shortcuts;

    public static EvidenceIndex Load(string evidenceDir)
    {
        var index = new EvidenceIndex();

        foreach (var entry in ReadItems(Path.Combine(evidenceDir, "uninstall.json"), "DisplayName", "Publisher", "InstallLocation", "Component"))
        {
            var location = Norm(Get(entry, "InstallLocation"));
            if (location.Length == 0)
                continue;

            var item = new UninstallEntry(
                Get(entry, "DisplayName"),
                Get(entry, "Publisher"),
                Get(entry, "InstallLocation"),
                GetBool(entry, "Component"));

            // 组件条目只用来查名字，不能建 app
            if (item.Component)
                continue;

            index._locExact.TryAdd(location, item);

            if (!index._locGroup.TryGetValue(location, out var list))
            {
                list = [];
                index._locGroup[location] = list;
            }

            list.Add(item);
            index._locList.Add((location, item));
        }

        foreach (var entry in ReadItems(Path.Combine(evidenceDir, "appx.json"), "Name", "DisplayName", "InstallLocation"))
        {
            var item = new AppxEntry(Get(entry, "Name"), Get(entry, "DisplayName"), Get(entry, "InstallLocation"));

            var location = Norm(item.InstallLocation);
            if (location.Length > 0)
                index._appxByLoc.TryAdd(location, item);

            var pkg = item.Name.ToLowerInvariant();
            if (pkg.Length > 0)
                index._appxByPkg.TryAdd(pkg, item);
        }

        foreach (var entry in ReadItems(Path.Combine(evidenceDir, "shortcuts.json"), "Name", "AltName", "Target", "Scope"))
            index._shortcuts.Add(new ShortcutEntry(
                Get(entry, "Name"), Get(entry, "AltName"), Get(entry, "Target"), Get(entry, "Scope")));

        return index;
    }

    /// <summary>P 是否在 parent 之下（含相等）。</summary>
    public static bool IsUnder(string child, string parent)
    {
        if (child.Length == 0 || parent.Length == 0)
            return false;

        if (child.Equals(parent, StringComparison.OrdinalIgnoreCase))
            return true;

        return child.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 剥掉名字尾部的版本号（<c>NVIDIA App 11.0.9.565</c> → <c>NVIDIA App</c>）。
    ///
    /// 数字剥完还要再清一次尾词（2026-11-24 补）：Inno 系安装器把 DisplayName 写成
    /// 「&lt;产品&gt; version 6.7.3」，只剥数字会剩一个孤立的 <c>version</c> ——
    /// 实测 <c>Inno Setup version 6.7.3</c> 被命名成「Inno Setup version」。
    /// 只剥**整词**，不碰 Verification 这类同前缀词。
    /// </summary>
    public static string NameNoVersion(string name)
    {
        if (string.IsNullOrEmpty(name))
            return string.Empty;

        var noNum = System.Text.RegularExpressions.Regex
            .Replace(name, @"\s+v?\d+(\.\d+)+$", string.Empty)
            .Trim();

        var noWord = System.Text.RegularExpressions.Regex
            .Replace(noNum, @"\s*\b(version|ver)\b\s*$", string.Empty,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Trim()
            // 剥完可能留下悬挂的分隔符：「Foo, version 1.0」→「Foo,」
            .TrimEnd(' ', '-', '_', ':', '：', ',', '，', '、', '·', '(', '（');

        if (noWord.Length > 0)
            return noWord;

        return noNum.Length > 0 ? noNum : name;
    }

    /// <summary>
    /// 在「同一 InstallLocation 下的多条卸载项」里挑出与目录名真正对得上的那条。
    /// 相等 100 分、互相包含（各 ≥4 字符）80 分，都不中返回 null。
    ///
    /// ⚠️ 只比名字，**不看 Publisher**：同厂商不同产品的 Publisher 必然相同，拿它判会全军覆没。
    ///
    /// **静态**（2026-11-25）：<see cref="ProductProbe"/> 也要用同一条口径，而它只持有字典、
    /// 不持有 <see cref="EvidenceIndex"/> 实例。这个方法本来就不读任何实例状态，没有理由做成实例方法。
    /// </summary>
    public static (UninstallEntry Entry, int Score)? SelectEntryForDir(
        string loc, string path, IReadOnlyList<UninstallEntry> entries)
    {
        if (path.Length == 0 || entries.Count == 0)
            return null;

        var hints = new List<string>();

        // 线索词 1：相对 loc 的第一段（`PF\Tencent\QQMusic` 相对 `PF\Tencent` 是 `QQMusic`）。
        //
        // **必须确认 path 真的在 loc 下面**（2026-11-25 修）：跨安装区那几处调用传进来的
        // loc 前缀完全不同（`appdata\local\X` vs `program files\X`），只比长度会从 path 中间
        // 截出一个垃圾片段当真线索。实测 `path[loc.Length..]` 曾算出 "roaming"。
        if (loc.Length > 0 && path.Length > loc.Length && IsUnder(path, loc))
        {
            var rel = path[loc.Length..].TrimStart('\\');
            var segment = rel.Split('\\')[0];
            if (segment.Length > 0)
                hints.Add(segment);
        }

        var leaf = path.Split('\\')[^1];
        if (leaf.Length > 0 && (hints.Count == 0 || hints[0] != leaf))
            hints.Add(leaf);

        if (hints.Count == 0)
            return null;

        UninstallEntry? best = null;
        var bestScore = 0;

        foreach (var entry in entries)
        {
            var nameKey = NameKey.Normalize(NameNoVersion(entry.DisplayName));
            if (nameKey.Length == 0)
                continue;

            foreach (var hint in hints)
            {
                var hintKey = NameKey.Normalize(hint);
                if (hintKey.Length == 0)
                    continue;

                var score = 0;
                if (nameKey == hintKey)
                    score = 100;
                else if (nameKey.Length >= 4 && hintKey.Length >= 4
                         && (nameKey.Contains(hintKey, StringComparison.Ordinal)
                             || hintKey.Contains(nameKey, StringComparison.Ordinal)))
                    score = 80;

                if (score > bestScore)
                {
                    bestScore = score;
                    best = entry;
                }
            }
        }

        return best is null ? null : (best, bestScore);
    }

    /// <summary>
    /// 取某目录**子树内**的开始菜单快捷方式，按 Target 深度升序。
    /// 给卸载项层的名字交叉校验与快捷方式层命名共用 —— 两处必须是同一套口径。
    ///
    /// ⚠️ 前缀必须带尾部反斜杠，否则 <c>...\Git</c> 会把 <c>...\GitHub Desktop</c> 也算进来。
    /// </summary>
    public IReadOnlyList<ShortcutEntry> LnkForDir(string dir, int maxDirDepth = 1)
    {
        var result = new List<(ShortcutEntry Entry, int DirDepth, int Depth)>();

        if (dir.Length == 0)
            return [];

        var prefix = dir + "\\";
        foreach (var shortcut in _shortcuts)
        {
            var target = shortcut.Target.ToLowerInvariant();
            if (target.Length == 0 || !target.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            var rel = target[prefix.Length..];
            // 最后一段是 exe 文件名，前面的才是目录层
            var dirDepth = Math.Max(0, rel.Split('\\').Length - 1);
            if (dirDepth > maxDirDepth)
                continue;

            result.Add((shortcut, dirDepth, rel.Length));
        }

        return result
            .OrderBy(x => x.DirDepth)
            .ThenBy(x => x.Depth)
            .ThenBy(x => x.Entry.Name, StringComparer.Ordinal)
            .Select(x => x.Entry)
            .ToArray();
    }

    private static IEnumerable<JsonElement> ReadItems(string path, params string[] _)
    {
        if (!File.Exists(path))
            return [];

        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));

        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return [];

        // JsonDocument 释放后元素不可用，先复制出来
        return items.EnumerateArray().Select(e => e.Clone()).ToArray();
    }

    private static string Get(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>读布尔字段。⚠️ <c>Component</c> 在 JSON 里是布尔值，不是字符串 —— 用 Get 会拿到空串、把组件当应用。</summary>
    private static bool GetBool(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string Norm(string value)
        => string.IsNullOrEmpty(value) ? string.Empty : value.ToLowerInvariant().TrimEnd('\\');
}
