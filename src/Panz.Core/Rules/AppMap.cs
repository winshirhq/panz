using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Panz.Core.Rules;

/// <summary>
/// 一条映射规则。三种形态（与 appmap.json 一一对应）：
///   · <c>app + cat</c>  —— 主体：整棵子树归一个具名主体（归类即封闭）。
///     主体不限于应用 —— <c>C:\Windows</c> 归「Windows 系统组件」，驱动、回收站、还原点同样是主体；
///     判据是「这棵子树有没有单一主人」，不是「它是不是一个软件」。
///   · <c>wide</c>       —— 容器：本身不是主体，子目录各自再判
///   · <c>nonapp</c>     —— 杂项：不归任何主体，类别留空，报表里归「无主」（仍然统计占用）
/// </summary>
public readonly record struct AppMapRule(string App, string Cat, bool Wide, bool NonApp, string Note);

/// <summary>
/// 库里 <c>appmap_rules</c> 一行的投影（migration 005）。<c>Key</c> 已归一化，
/// <c>Form</c> = app | wide | nonapp。
/// </summary>
public readonly record struct AppMapRuleRow(
    string Key, bool IsPattern, string Form, string? App, string? Cat, string? Note,
    // 'manual' = 人写的 / 改过的；'auto' = 首扫自动归类落的。
    // 只给规则表的绿标签 / 来源筛选和撤销用，**不参与任何判定** —— 判据只看 form / app / cat。
    string Source = "manual");

/// <summary>
/// 应用 / 类别映射表。**逐条移植 <c>build.ps1</c> 270–365 行的载入语义**，
/// 包括那几条"写错了也不静默降级"的兜底：
///
///   · <c>nonapp</c> 带 <c>cat</c> → 忽略 cat（类别留空），记警告
///   · 只写 cat 不写 app 的精确规则（盘符根除外）→ 按 nonapp 处理，记警告
///   · 同一应用多条规则写了不同 cat → 记警告，**以载入顺序第一条为准**（key 字母序，与遍历无关）
///   · <c>skip</c> / <c>appRoot</c> 是 wide 的旧名，按 wide 处理，记警告
///
/// ⚠️ 这些不是洁癖：它们直接决定 <c>appIdx</c> / <c>catIdx</c> 的取值，
/// 少一条就会让同一份快照在两个实现下算出不同的类别聚合。
///
/// 路径键归一化 = 小写 + 去尾随反斜杠（与 PS 的 <c>ToLowerInvariant().TrimEnd('\')</c> 一致）。
/// **不做斜杠替换** —— PS 这里也没做，多做了会在含 <c>/</c> 的怪路径上分叉。
/// </summary>
public sealed class AppMap
{
    /// <summary>
    /// **没有类别**（空串）—— 注意它不是一个分类名。
    ///
    /// 2026-11-02 之前「无主」占着 18 类的第 0 位，但它不是业务分类（不像「浏览器」「游戏」那种），
    /// 而是一个「这些目录谁也不属于」的兜底位。结果分类下拉框里能选到一个伪分类，
    /// 而「按主体」视图里同义的「未归类」却是算出来的、表里没有 —— 两个视图对同一个概念两种表示。
    ///
    /// 现在：主体目录一定有类别；无主目录（app_id 为空）的 category_id 就是空串，
    /// 报表里由前端合成一个「无主」大类，判据是「类别下标 &lt; 0」。分类表只剩 17 个真类别。
    /// </summary>
    public const string CategoryNone = "";
    public const string CategoryOther = "其他";

    private readonly Dictionary<string, AppMapRule> _exact = new(StringComparer.Ordinal);
    private readonly List<KeyValuePair<string, AppMapRule>> _patterns = [];
    private readonly HashSet<string> _containers = new(StringComparer.Ordinal);
    private readonly List<string> _containerPatterns = [];
    private readonly HashSet<string> _nonAppExact = new(StringComparer.Ordinal);
    private readonly List<string> _nonAppPatterns = [];
    private readonly Dictionary<string, string> _catOfApp = new(StringComparer.Ordinal);
    private readonly HashSet<string> _appNames = new(StringComparer.Ordinal);
    private readonly List<string> _warnings = [];

    /// <summary>跨机器的「路径 → 归属」知识。null = 不启用（离线对账 / A-B 对照）。</summary>
    private readonly Fingerprint.FingerprintDb? _fingerprints;

    private AppMap()
        : this(null)
    {
    }

    private AppMap(Fingerprint.FingerprintDb? fingerprints)
    {
        _fingerprints = fingerprints;
    }

    /// <summary>
    /// appmap 声明的类别清单，**顺序即类别下标**。
    /// 「无主」不是这张表里的一行 —— 它由「应用与类别都为空」合成，别在这里找。
    /// </summary>
    public IReadOnlyList<string> Categories { get; private set; } = [];

    /// <summary>映射表内容指纹。跨快照比它，就能识别"应用/类别变化里掺了规则变更"这种假增长。</summary>
    public string Sha256 { get; private set; } = "none";

    /// <summary>载入期发现的问题。不抛异常 —— 与 PS 一致：表坏了也要能扫，只是提示。</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    public bool Loaded { get; private set; }

    /// <summary>映射表里出现过的全部应用名（含只写了 app 没写 cat 的）。推导时的「既有应用清单」就是它。</summary>
    public IReadOnlyCollection<string> DeclaredAppNames => _appNames;

    public int ExactCount => _exact.Count;
    public int PatternCount => _patterns.Count;
    public int ContainerCount => _containers.Count + _containerPatterns.Count;
    public int NonAppCount => _nonAppExact.Count + _nonAppPatterns.Count;

    /// <summary>
    /// 从 JSON 文件载入。**只给离线工具用（panzcli 的 map / label 对账）** ——
    /// 运行时（App / Helper / 扫描）一律走 <see cref="Load(Store.Store, string)"/>，
    /// 规则住在库里，没有任何启动路径会读 JSON。
    ///
    /// <paramref name="fingerprints"/> 默认 null = 不带指纹（对账要的是规则表本身）。
    /// 只有 <c>panzcli build</c> 会传 <see cref="Fingerprint.Fingerprints.Shared"/> ——
    /// 它模拟的是生产口径，不带指纹就和 App 里扫出来的不是一回事。
    /// </summary>
    public static AppMap Load(string jsonPath, Fingerprint.FingerprintDb? fingerprints = null)
    {
        var map = new AppMap(fingerprints);

        if (!File.Exists(jsonPath))
        {
            map._warnings.Add($"appmap not found: {jsonPath}");
            return map;
        }

        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(jsonPath);
            map.Sha256 = Convert.ToHexStringLower(SHA256.HashData(raw));
        }
        catch (Exception ex)
        {
            map._warnings.Add($"appmap read failed: {ex.Message}");
            return map;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            map.Parse(doc.RootElement);
            map.Loaded = true;
        }
        catch (Exception ex)
        {
            map._warnings.Add($"appmap parse failed: {ex.Message}");
        }

        return map;
    }

    /// <summary>
    /// 从库载入某卷的规则（migration 005 之后 appmap 就住在这里）。
    /// **扫描路径只该走这一条**；<see cref="Load(string)"/> 留给离线工具读导出的 JSON。
    ///
    /// 默认启用指纹库（<see cref="Fingerprint.Fingerprints.Shared"/>）—— 生产路径都走这个重载。
    /// </summary>
    public static AppMap Load(Store.Store store, string volume)
        => Load(store, volume, Fingerprint.Fingerprints.Shared);

    /// <summary>
    /// 显式指定指纹库。<paramref name="fingerprints"/> 传 <c>null</c> = 只用规则表，
    /// 用来跑「不含指纹」的对照（<c>panzcli reclassify --no-fingerprint</c>）。
    /// </summary>
    public static AppMap Load(Store.Store store, string volume, Fingerprint.FingerprintDb? fingerprints)
    {
        var map = new AppMap(fingerprints);

        try
        {
            map.Categories = store.ReadAppMapCategories().ToList();
            var rows = store.ReadAppMapRules(volume);

            var fingerprint = new StringBuilder(rows.Count * 40);
            foreach (var row in rows)
            {
                map.AddRule(
                    row.IsPattern ? string.Empty : row.Key,
                    row.IsPattern ? row.Key : string.Empty,
                    row.App ?? string.Empty,
                    row.Cat ?? string.Empty,
                    row.Note ?? string.Empty,
                    row.Form == "wide",
                    row.Form == "nonapp");

                fingerprint.Append(row.Key).Append('|').Append(row.Form).Append('|')
                    .Append(row.App).Append('|').Append(row.Cat).Append('\n');
            }

            // 规则指纹：跨快照比它，能识别「应用/类别变化里掺了规则变更」这种假增长
            map.Sha256 = Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint.ToString())));
            map.Loaded = true;
        }
        catch (Exception ex)
        {
            map._warnings.Add($"appmap load failed: {ex.Message}");
        }

        return map;
    }

    /// <summary>
    /// 一条规则进内存索引。JSON 和库两条路都收口到这里 —— 判定语义只能有一份，
    /// 两边各写一遍迟早分叉。exact / pattern 传进来时已归一化。
    /// </summary>
    private void AddRule(
        string exact, string pattern, string app, string cat, string note, bool wide, bool nonApp)
    {
        if (wide)
        {
            if (exact.Length > 0) _containers.Add(exact);
            if (pattern.Length > 0) _containerPatterns.Add(pattern);
            return;
        }

        if (nonApp)
        {
            if (cat.Length > 0)
                _warnings.Add($"nonapp 规则不能带 cat（{exact}{pattern}）—— 已忽略该 cat；杂项不带类别，报表里归「无主」");

            if (exact.Length > 0) _nonAppExact.Add(exact);
            if (pattern.Length > 0) _nonAppPatterns.Add(pattern);
            return;
        }

        // 只写 cat 不写 app 的精确规则：不是应用却绑了类别，属于违反不变式。
        // 盘符根除外 —— 那里要给 pagefile.sys 这类卷级文件兜一个「系统组件」。
        if (app.Length == 0 && cat.Length > 0 && exact.Length > 0 && !IsVolumeRoot(exact))
        {
            _warnings.Add($"只写 cat 不写 app 的规则已按 nonapp 处理（{exact}）—— 杂项不能带类别，该 cat 已忽略");
            _nonAppExact.Add(exact);
            return;
        }

        var item = new AppMapRule(app, cat, false, false, note);

        if (app.Length > 0)
            _appNames.Add(app);

        // 同一应用只能有一个类别，钉在**载入顺序第一条带 cat 的规则**上（key 字母序，
        // 不是遍历顺序、也不是入库顺序），后面的不同 cat 一律不用 —— 结果稳定，但仍然是数据问题：
        // 同主体落在两个类别下，规则页与面板会对不上，所以要提示。
        if (app.Length > 0 && cat.Length > 0)
        {
            if (_catOfApp.TryGetValue(app, out var existing) && existing != cat)
                _warnings.Add($"应用「{app}」的多条规则写了不同类别（{existing} / {cat}），" +
                              $"按路径排序取第一条「{existing}」，其余忽略 —— 请统一");
            else
                _catOfApp[app] = cat;
        }

        if (exact.Length > 0)
            _exact[exact] = item;
        else
            _patterns.Add(new KeyValuePair<string, AppMapRule>(pattern, item));
    }

    private void Parse(JsonElement root)
    {
        if (root.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>(cats.GetArrayLength());
            foreach (var c in cats.EnumerateArray())
                list.Add(c.GetString() ?? string.Empty);
            Categories = list;
        }

        if (!root.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
            return;

        var legacyNames = 0;

        foreach (var rule in rules.EnumerateArray())
        {
            if (rule.ValueKind != JsonValueKind.Object)
                continue;

            var exact = Norm(Str(rule, "path"));
            var pattern = Norm(Str(rule, "pattern"));
            if (exact.Length == 0 && pattern.Length == 0)
                continue;

            var app = Str(rule, "app");
            var cat = Str(rule, "cat");
            var note = Str(rule, "note");

            var isWide = Bool(rule, "wide");
            if (!isWide && (Bool(rule, "appRoot") || Bool(rule, "skip")))
            {
                isWide = true;
                legacyNames++;
            }

            AddRule(exact, pattern, app, cat, note, isWide, Bool(rule, "nonapp"));
        }

        if (legacyNames > 0)
            _warnings.Add($"appmap 里还有 {legacyNames} 条用旧标记（skip / appRoot）的规则，已按 wide 处理；建议改名为 wide");
    }

    /// <summary>
    /// 查映射表：精确路径 → pattern 通配 → **指纹库** → 未命中返回 null。
    ///
    /// 第三层是跨机器的知识（<c>docs/SPEC-path-fingerprint.md</c>）。放在规则的后面，
    /// 是因为用户在规则页做的决定优先级最高 —— 指纹可以被一条精确规则压住。
    /// </summary>
    public AppMapRule? Match(string path)
    {
        if (!Loaded || string.IsNullOrEmpty(path))
            return null;

        var key = Norm(path);

        if (_exact.TryGetValue(key, out var rule))
            return rule;

        foreach (var pair in _patterns)
            if (PathGlob.IsMatch(key, pair.Key))
                return pair.Value;

        // 容器规则只进了 _containers，不在 _exact 里（见 AddRule）。**必须在这里截住**，
        // 否则会继续落到指纹层：指纹库里那条「从规则提炼」的同名旧条目说它是主体，
        // 于是用户把主体改成容器、重建之后归属还是原样、子目录也浮不出来
        // （2026-11-06 实测：program files (x86)\msi，规则 wide、指纹 app=MSI Center）。
        if (IsRuleContainer(key))
            return new AppMapRule(string.Empty, string.Empty, Wide: true, NonApp: false, "容器规则");

        if (FingerprintOf(path) is not { } fp)
            return null;

        return fp.Form switch
        {
            "wide" => new AppMapRule(string.Empty, string.Empty, Wide: true, NonApp: false, fp.Note),
            "nonapp" => new AppMapRule(string.Empty, string.Empty, Wide: false, NonApp: true, fp.Note),
            _ => new AppMapRule(fp.App, fp.Category, Wide: false, NonApp: false, fp.Note),
        };
    }

    /// <summary>
    /// 只有**用户规则**说这层是容器（精确或通配）。不含指纹层的 wide 条目 ——
    /// 那条要留给 <see cref="Match"/> 走到指纹分支自己返回，两者 note 来源不同。
    /// </summary>
    private bool IsRuleContainer(string key)
    {
        if (_containers.Contains(key))
            return true;

        foreach (var pattern in _containerPatterns)
            if (PathGlob.IsMatch(key, pattern))
                return true;

        return false;
    }

    /// <summary>指纹层。返回 null 表示未启用或未命中。</summary>
    private Fingerprint.FingerprintEntry? FingerprintOf(string path)
        => _fingerprints is null ? null
            : _fingerprints.TryMatch(path, out var entry) ? entry : null;

    /// <summary>
    /// 路径性质表（容器根 / 安装区 / 缓存名 / 微软产品词）。没启用指纹时是空表 ——
    /// derive 的算法层据此退化回「没有结构性知识」的状态，不会崩。
    /// </summary>
    public Fingerprint.FingerprintTraits Traits
        => _fingerprints?.Traits ?? Fingerprint.Fingerprints.SharedTraits;

    /// <summary>是否为容器（本身不是主体，子目录各自再判）。</summary>
    public bool IsContainer(string path)
    {
        if (!Loaded || string.IsNullOrEmpty(path))
            return false;

        if (IsRuleContainer(Norm(path)))
            return true;

        // 指纹层的 wide 条目。必须接在这里 —— Labeler 的 form 判定走的是本方法，
        // 不是 Match 的返回值（Match 只给归属，形态另判）。
        return FingerprintOf(path)?.Form == "wide";
    }

    /// <summary>
    /// 是否显式声明了「不是应用」。
    /// ⚠️ 这里**不含 exe 守卫**：守卫要看子树里有没有可执行文件，是扫描结果的函数，
    /// 由上层（nonapp 守卫）在拿到目录内容后再判。把这个判断塞进来会让规则层依赖采集层。
    /// </summary>
    public bool IsNonAppDeclared(string path)
    {
        if (!Loaded || string.IsNullOrEmpty(path))
            return false;

        var key = Norm(path);
        if (_nonAppExact.Contains(key))
            return true;

        foreach (var pattern in _nonAppPatterns)
            if (PathGlob.IsMatch(key, pattern))
                return true;

        return FingerprintOf(path)?.Form == "nonapp";
    }

    /// <summary>该应用被钉住的类别；没登记返回 null。</summary>
    public string? CategoryOfApp(string app)
        => _catOfApp.TryGetValue(app, out var cat) ? cat : null;

    /// <summary>
    /// 精确路径且「应用 + 类别」都有的规则。赋值前要先把它钉进归属表 ——
    /// 这样本次没扫到（被删 / 掉到 1MB 阈值以下）的目录也还有归属。
    /// </summary>
    public IEnumerable<KeyValuePair<string, AppMapRule>> ExactAppRules
    {
        get
        {
            foreach (var pair in _exact)
                if (pair.Value.App.Length > 0 && pair.Value.Cat.Length > 0)
                    yield return pair;
        }
    }

    /// <summary>精确声明「不是应用」的路径。同样要先钉进归属表。</summary>
    public IEnumerable<string> NonAppExactPaths => _nonAppExact;

    /// <summary>是否有精确的 app+cat 规则落在该路径（闸门的「路径重复」判据）。</summary>
    public bool HasExactAppRule(string path)
        => Loaded && !string.IsNullOrEmpty(path) && _exact.ContainsKey(Norm(path));

    /// <summary>是否有精确的 wide 规则（不比 pattern）。</summary>
    public bool HasExactContainer(string path)
        => Loaded && !string.IsNullOrEmpty(path) && _containers.Contains(Norm(path));

    /// <summary>是否有精确的 nonapp 规则（不比 pattern）。</summary>
    public bool HasExactNonApp(string path)
        => Loaded && !string.IsNullOrEmpty(path) && _nonAppExact.Contains(Norm(path));

    /// <summary>
    /// 全部精确规则（app / wide / nonapp），给 pattern 反向吞并检查（E_PATTERN_SHADOW_*）用。
    /// 只含精确路径，不含 pattern —— 与 PS 的 <c>$Raw.Items</c> 里 <c>if (-not $it.Path)</c> 同口径。
    /// </summary>
    public IEnumerable<(string Path, string App, bool Wide, bool NonApp)> ExactRules()
    {
        foreach (var (path, rule) in _exact)
            yield return (path, rule.App, false, false);
        foreach (var path in _containers)
            yield return (path, string.Empty, true, false);
        foreach (var path in _nonAppExact)
            yield return (path, string.Empty, false, true);
    }

    private static bool IsVolumeRoot(string key) => key.Length == 2 && key[1] == ':';

    private static string Norm(string value)
        => string.IsNullOrEmpty(value) ? string.Empty : value.ToLowerInvariant().TrimEnd('\\');

    private static string Str(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    private static bool Bool(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
