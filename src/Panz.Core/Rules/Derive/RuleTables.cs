using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Panz.Core.Rules.Derive;

/// <summary>
/// 别名表（目录名 → 既有应用）与类别关键词表的只读视图。
///
/// **客户端独立维护**（2026-11-03 起）。以前是从 PS 版 <c>lib\Dw.Categories.ps1</c> 机读导出，
/// 现在那边冻结成对账基准，这边自行演进 —— 改词表只改 <c>rule-tables.json</c>，
/// 不要再从 PS 版重新导，否则改动会被覆盖回去。
///
/// 两份来源，**外部优先**：
///   · <see cref="AppPaths.RuleTablesFile"/>（数据根下的 <c>rules\rule-tables.json</c>）
///   · 嵌入资源 <c>rules/rule-tables.json</c>（随程序集发布的内置版本）
/// 外部那份是给「不改程序也能换词表」用的：机器上多了一批应用、临时要跳过某个误判，
/// 改文件比重新发版快。外部文件解析失败**回落内置**（记一条警告），不抛 ——
/// 规则是用户可以动的文件，一份写坏的表不该让客户端起不来。
/// 内置资源缺失或损坏仍然抛异常：那是发布事故，静默用空表会让所有应用判不出类别。
/// </summary>
public static class RuleTables
{
    private const string ResourceName = "rules/rule-tables.json";

    private static volatile Data? _cached;
    private static readonly object Gate = new();

    private static Data Value
    {
        get
        {
            var cached = _cached;
            if (cached is not null) return cached;

            lock (Gate)
                // 加载失败不赋缓存：下次访问会重试。外部文件坏了在 Load 里已经回落，走不到这里；
                // 能走到这里的失败是内置资源缺失，每次抛同一个 —— 跟原来 Lazy 缓存异常的区别只在这里。
                return _cached ??= Load();
        }
    }

    /// <summary>
    /// 丢掉已加载的表，下次访问重新读盘。
    ///
    /// **只在换了规则表的进程里需要**（<c>panzcli rules</c> 更新完要立刻显示新版本）。
    /// 客户端是长驻进程，没有地方调它 —— 换规则后要重开才对界面生效。
    /// </summary>
    public static void Invalidate() => _cached = null;

    /// <summary>这份表从哪来的：<c>embedded</c> 或文件路径。诊断用。</summary>
    public static string Source => Value.Source;

    /// <summary>表的内容版本（JSON 的 <c>pkg</c> 字段）。没写就是 <c>unknown</c>。</summary>
    public static string Pkg => Value.Pkg;


    /// <summary>别名键 → appmap 里已存在的应用名。键是 <see cref="NameKey.Normalize"/> 的输出。</summary>
    public static IReadOnlyDictionary<string, string> Aliases => Value.Aliases;

    /// <summary>
    /// 数据目录画像：归一化后的目录名 → (应用, 类别, 子目录名正则)。
    ///
    /// 为什么单独一张表：聊天软件的数据目录（`xwechat_files` / `Tencent Files`）可以建在
    /// 任意盘、任意父目录下，路径指纹覆盖不到；而它们动辄几十 G、几十万文件，
    /// 靠 exe 探测去判要扫几十秒。名字 + 子树形态是唯一低成本的判据。
    /// </summary>
    public static IReadOnlyDictionary<string, DataDirProfile> DataDirs => Value.DataDirs;

    /// <summary>应用名关键词 → 类别。顺序即优先级。</summary>
    public static IReadOnlyList<(string Name, string[] Keys)> AppCategoryGroups => Value.Groups;

    public static int AliasCount => Value.Aliases.Count;

    public static int GroupCount => Value.Groups.Count;

    /// <summary>
    /// 加载时发现的数据问题。目前只有一条判据：**类别组名必须是内置类别之一**。
    ///
    /// **不抛异常**——这张表被扫描 / 重建 / 首扫全用上，一个名字拼错不该让整个扫描失败。
    /// 但也不能静默：组名对不上时，该组所有关键词都会退化成「其他」，而且只有在
    /// `CandidateGate` 撞上「这个应用已被规则固定在别的类别」时才会暴露出来
    /// （`E_CAT_CONFLICT` 直接把整条候选丢掉）。2026-11-04 OneDrive 就是这么判不出来的：
    /// 组名还叫「云同步占位」，类别表里早改成「云盘与同步」。
    ///
    /// 出路：启动时写日志、`panzcli derive` 打出来。
    /// </summary>
    public static IReadOnlyList<string> Warnings => Value.Warnings;

    private static Data Load()
    {
        // 外部优先。解析失败回落内置：这个文件是给运维手工改的，
        // 一份写坏的 JSON 不该让客户端起不来，但也不能静默 —— 记一条警告。
        var path = AppPaths.RuleTablesFile;
        if (File.Exists(path))
        {
            try
            {
                return Parse(File.ReadAllText(path), path);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                Panz.Core.Diagnostics.ErrorLog.Note("rule-tables",
                    $"外部规则表不可用，回落内置（{path}）：{ex.Message}");
            }
        }

        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"embedded resource '{ResourceName}' not found; available: " +
                string.Join(", ", asm.GetManifestResourceNames()));

        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd(), "embedded");
    }

    /// <summary>
    /// 从 JSON 文本构建。<paramref name="source"/> 只用于诊断输出。
    /// **不吞解析异常** —— 落不落回内置由 <see cref="Load"/> 决定，这里只负责如实报错。
    /// </summary>
    private static Data Parse(string json, string source)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var pkg = root.TryGetProperty("pkg", out var pkgElement) && pkgElement.ValueKind == JsonValueKind.String
            ? pkgElement.GetString() ?? "unknown"
            : "unknown";

        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("aliases", out var aliasElement) && aliasElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in aliasElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                    continue;

                var target = property.Value.GetString();
                if (!string.IsNullOrEmpty(target))
                    aliases[property.Name] = target;
            }
        }

        var groups = new List<(string Name, string[] Keys)>();
        var warnings = new List<string>();

        var dataDirs = new Dictionary<string, DataDirProfile>(StringComparer.Ordinal);
        if (root.TryGetProperty("dataDirs", out var dataDirElement) && dataDirElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in dataDirElement.EnumerateArray())
            {
                var rawName = item.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var app = item.TryGetProperty("app", out var a) ? a.GetString() ?? string.Empty : string.Empty;
                var category = item.TryGetProperty("category", out var c) ? c.GetString() ?? string.Empty : string.Empty;

                var name = NameKey.Normalize(rawName);
                if (name.Length == 0 || app.Length == 0)
                    continue;

                var kids = new List<Regex>();
                if (item.TryGetProperty("kids", out var kidElement) && kidElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var pattern in kidElement.EnumerateArray())
                    {
                        if (pattern.ValueKind != JsonValueKind.String)
                            continue;

                        var text = pattern.GetString();
                        if (string.IsNullOrEmpty(text))
                            continue;

                        try
                        {
                            kids.Add(new Regex(text, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
                        }
                        catch (ArgumentException)
                        {
                            // 正则写错只该让这一条失效，不能让整张表挂掉
                            warnings.Add($"数据目录「{rawName}」的子目录正则「{text}」解析失败，这条规则只看名字");
                        }
                    }
                }

                if (!AppMapSeed.IsBuiltinCategory(category))
                    warnings.Add($"数据目录「{rawName}」的类别「{category}」不在内置类别里，会落到「{AppMap.CategoryOther}」");

                // 同名多条时后者覆盖前者：JSON 是有序的，写的人靠顺序表达优先级
                dataDirs[name] = new DataDirProfile(app, category, kids);
            }
        }

        if (root.TryGetProperty("appCategoryRules", out var groupElement) && groupElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groupElement.EnumerateArray())
            {
                var name = group.TryGetProperty("N", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var keys = new List<string>();

                if (group.TryGetProperty("K", out var k) && k.ValueKind == JsonValueKind.Array)
                    foreach (var key in k.EnumerateArray())
                        if (key.ValueKind == JsonValueKind.String)
                            keys.Add(key.GetString() ?? string.Empty);

                if (name.Length == 0)
                    continue;

                // 组名必须是内置类别之一：对不上的组，关键词全部落不到任何类别上，
                // 最终被 CategoryResolver 兜成「其他」。见 Warnings 的注释。
                if (!AppMapSeed.IsBuiltinCategory(name))
                    warnings.Add($"类别组「{name}」不在内置类别里 —— 这 {keys.Count} 个关键词会全部退化成" +
                                 $"「{AppMap.CategoryOther}」（rule-tables.json 的 N 字段要跟类别表逐字一致）");

                groups.Add((name, keys.ToArray()));
            }
        }

        // 三张表的规模各写一条：排查「为什么 xx 判不出来」时第一眼就该看到表有没有加载上。
        // 来源和版本一起写 —— 换了外部规则表后发现「行为没变」，先看这行就知道读的是哪一份。
        // 曾经有一版 dataDirs 段解析写在 groups 之后但忘了 return，表恒空，且没有任何迹象。
        Panz.Core.Diagnostics.ErrorLog.Note("rule-tables",
            $"别名 {aliases.Count} / 类别组 {groups.Count} / 数据目录 {dataDirs.Count}"
            + $" | 来源 {source} | 版本 {pkg}"
            + (warnings.Count > 0 ? $" | 警告 {warnings.Count}：{string.Join("；", warnings)}" : string.Empty));

        return new Data(aliases, groups, dataDirs, warnings, source, pkg);
    }
    private sealed record Data(
        Dictionary<string, string> Aliases,
        List<(string Name, string[] Keys)> Groups,
        Dictionary<string, DataDirProfile> DataDirs,
        List<string> Warnings,
        string Source,
        string Pkg);
}

/// <summary>
/// 一条数据目录画像。<see cref="Kids"/> 为空 = 名字本身够专有，不用看子目录。
/// </summary>
public sealed record DataDirProfile(string App, string Category, IReadOnlyList<Regex> Kids);
