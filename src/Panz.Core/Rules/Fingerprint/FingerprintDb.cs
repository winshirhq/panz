using System.Text.Json;
using System.Text.RegularExpressions;
using Panz.Core.Rules.Derive;

namespace Panz.Core.Rules.Fingerprint;

/// <summary>一条指纹：规范化路径 → 归属结论。</summary>
public sealed record FingerprintEntry(
    string Key,
    string Volume,     // sys | any
    string Form,       // app | wide | nonapp
    string App,
    string Category,
    string Note,
    int Score);

/// <summary>
/// 路径 → 性质（不是归属）。给 derive 的算法层查：哪些目录名像安装缓存、
/// 哪些路径在安装区 / 系统区里。
///
/// 两项已删：
///   · <c>msProductMarks</c> —— 改成「精确条目覆盖 + <c>programdata\microsoft\*</c> 兜底」
///   · <c>containerRoots</c> —— 那 5 条路径在 <c>entries</c> 里也是 wide，命中后不进 pending，
///     `LooksContainer` 永远问不到它们（实测零规则 + 指纹时 pending 只剩 1 条，5 条一次没出现）
/// 理由见 <c>docs/SPEC-derive-layering.md</c> §3 与 <c>PLAN-rule-layer.md</c> §0.2。
/// </summary>
public sealed record FingerprintTraits(
    IReadOnlyList<string> InstallAreas,
    IReadOnlyList<string> CacheLeafKeys,
    IReadOnlyList<string> SystemPrefixes,
    IReadOnlyList<string> ExcludePaths)
{
    public static readonly FingerprintTraits Empty = new([], [], [], []);
}

public sealed class FingerprintLoadException(string message) : Exception(message);

/// <summary>
/// 指纹库：跨机器的「路径 → 归属」知识。
///
/// 匹配分两路：
///   · 精确键字典 —— O(1)。**含用户名占位符 <c>&lt;user&gt;</c> 的条目也走这一路**（它不是通配），
///     **含 GUID 占位符 <c>{*}</c> 的同样走这一路** —— 见 <see cref="HasWildcard"/>
///   · 通配条目 —— **按首段分桶**，只在命中桶内线性扫。只剩真正跨段的模式（AppX 包名、
///     <c>windows\*</c>、<c>programdata\microsoft\*</c>）
///
/// 为什么必须分桶：通配是线性扫的。虽然改用 <c>&lt;user&gt;</c> 之后大多数条目变成精确的，
/// 但 AppX 那 61 条和几条兜底仍然是通配，服务端下发还会继续加。
///
/// **加载失败直接抛异常，不静默用空库。** 空库等于 <c>c:\windows</c> 都判不出来，
/// 比崩溃更难发现。跟规则知识同一条纪律（2026-12-26 起别名 / 类别关键词也在这一份文件里）。
/// </summary>
public sealed class FingerprintDb
{
    /// <summary>嵌入资源名（见 Panz.Core.csproj 的 EmbeddedResource LogicalName）。</summary>
    public const string ResourceName = "rules/fingerprints.json";

    /// <summary>
    /// 条目**键的格式版本** —— 程序这边能读的上限。只有 <see cref="PathCanon.For"/> / <see cref="BucketOf"/> /
    /// <see cref="HasWildcard"/> 的判定变了才升 —— 那会让库里的每个键指向另一条路径，
    /// 旧库在新程序上会整条整条匹配不上。
    ///
    /// 加条目、删条目、改分类、加段落（如 <c>dataDirs</c>）都**不升**：
    /// 那是内容变了，<see cref="Signature"/> 能看出来，键还是原来那个键。
    ///
    /// 升这个数字是一次**破坏性发布**：还没升级的客户端会拒用新库。所以它应该很少发生，
    /// 且升之前先想清楚「老库还能不能读」（当前策略：能读，见 <see cref="Parse"/> 的校验）。
    ///
    /// 名字里 Supported 是重点：它讲的是**程序支持到哪个版本**，不是「库当前这条的版本」
    /// （那是 <see cref="EntryVersion"/>）。以前叫 CurrentEntryVersion，读起来像后者。
    /// </summary>
    public const int SupportedEntryVersion = 1;

    /// <summary>单个桶的通配条目上限。超了加载报错，不截断 —— 截断会让行为随文件顺序变。</summary>
    public const int MaxWildcardsPerBucket = 400;

    /// <summary>
    /// 条目生效的最低置信度。低于它的**不参与匹配**，那些目录会走推导、判不出来就进待复核。
    ///
    /// 为什么要有这条：指纹命中是**直接归属**，不进 pending，也就绕过了自动归档那三档阈值。
    /// 出厂基线里 <c>windows\*</c> 和 <c>programdata\microsoft\*</c> 是 85 分 ——
    /// 「需要人看一眼」的分数，却当事实用了。前者实际冗余（<c>c://windows</c> 本身是 92 分的 app，
    /// 整个子树直接归属，走不到那条），后者在新机器上会把 <c>ProgramData\Microsoft\&lt;未知目录&gt;</c>
    /// 静默判成「Windows 系统组件」。
    ///
    /// 取 88 跟自动归档的 app 档同一个数：**同一条「85 分要人看一眼」的语义**，别两处各定一套。
    /// 见 <c>docs/SPEC-firstscan-autoclassify.md</c> §9.7 方案 A。
    /// </summary>
    public const int MinEffectiveScore = 88;

    private readonly Dictionary<string, FingerprintEntry> _exact;
    private readonly Dictionary<string, List<FingerprintEntry>> _wildcardByBucket;
    private readonly IReadOnlyList<FingerprintEntry> _all;
    private readonly string _systemDrive;
    private readonly Dictionary<string, DataDirProfile> _dataDirs;
    private readonly IReadOnlyList<string> _dataDirWarnings;
    private readonly IReadOnlyDictionary<string, string> _aliases;
    private readonly IReadOnlyList<(string Name, string[] Keys)> _appCategoryGroups;
    private readonly IReadOnlyList<string> _ruleWarnings;
    private readonly IReadOnlyList<string> _appNames;

    private FingerprintDb(
        Dictionary<string, FingerprintEntry> exact,
        Dictionary<string, List<FingerprintEntry>> wildcardByBucket,
        IReadOnlyList<FingerprintEntry> all,
        FingerprintTraits traits,
        Dictionary<string, DataDirProfile> dataDirs,
        IReadOnlyList<string> dataDirWarnings,
        IReadOnlyDictionary<string, string> aliases,
        IReadOnlyList<(string Name, string[] Keys)> appCategoryGroups,
        IReadOnlyList<string> ruleWarnings,
        string systemDrive,
        string source,
        string pkg,
        int entryVersion)
    {
        _exact = exact;
        _wildcardByBucket = wildcardByBucket;
        _all = all;
        _dataDirs = dataDirs;
        _dataDirWarnings = dataDirWarnings;
        _aliases = aliases;
        _appCategoryGroups = appCategoryGroups;
        _ruleWarnings = ruleWarnings;
        _appNames = all.Select(static e => e.App).Where(static a => a.Length > 0)
            .Distinct(StringComparer.Ordinal).OrderBy(static a => a, StringComparer.Ordinal).ToArray();
        Traits = traits;
        _systemDrive = systemDrive;
        Source = source;
        Pkg = pkg;
        EntryVersion = entryVersion;
        Signature = ComputeSignature(all);
    }

    public FingerprintTraits Traits { get; }

    /// <summary>
    /// 这份库的内容指纹：条目数 + 所有键的 FNV-1a。
    ///
    /// <para>
    /// 用途只有一个：<c>fingerprint_hits</c> 表存的是「照着哪一版库算出来的命中」。
    /// 程序升级换了指纹库（加/删/改名），签名对不上，那边就回退到实时算 ——
    /// 否则新库里的条目要等到下次扫描才出现在规则页（2026-11-20 用户提的场景）。
    /// </para>
    /// <para>
    /// 不是 json 里的 <c>v</c>：那个字段是手写的，加一条不一定会改；键的哈希骗不了人。
    /// </para>
    /// </summary>
    public string Signature { get; }

    /// <summary>算签名。顺序取 json 原序（<c>_all</c> 不做重排），同一份文件每次结果一样。</summary>
    private static string ComputeSignature(IReadOnlyList<FingerprintEntry> all)
    {
        var hash = 2166136261u;
        foreach (var e in all)
        {
            foreach (var ch in e.Key)
            {
                hash ^= ch;
                hash *= 16777619u;
            }
            hash ^= (byte)'\n';
            hash *= 16777619u;
        }
        return all.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + hash.ToString("x8");
    }

    /// <summary>
    /// 条目的 <c>vol</c> 是不是对这个卷生效（<c>any</c> 恒真，<c>sys</c> 只认系统盘）。
    /// 归户口径和规则页共用这一份 —— 别各写一段。
    /// </summary>
    public static bool VolumeApplies(string entryVolume, string volume, string systemDrive)
        => entryVolume.Equals("any", StringComparison.Ordinal)
           || (entryVolume.Equals("sys", StringComparison.Ordinal)
               && systemDrive.Length > 0
               && volume.Equals(systemDrive, StringComparison.OrdinalIgnoreCase));

    /// <summary>全部条目（dump / 自检用，不参与匹配）。</summary>
    public IReadOnlyList<FingerprintEntry> Entries => _all;

    /// <summary>
    /// 数据目录画像：归一化目录名 → 应用 / 类别 / 子目录正则。
    /// 匹配输入是「末段目录名 + 直接子目录名」，不是整条路径 —— 见 <see cref="DataDirProfile"/>。
    /// </summary>
    public IReadOnlyDictionary<string, DataDirProfile> DataDirs => _dataDirs;

    /// <summary>数据目录段加载时的问题（类别不在内置表里 / 正则写错）。跟 <see cref="Entries"/> 的警告分开放。</summary>
    public IReadOnlyList<string> DataDirWarnings => _dataDirWarnings;

    /// <summary>
    /// 别名表：别名写法 → 规范应用名（必须是 <see cref="AppNames"/> 里的名字）。
    /// 2026-12-26 从 rule-tables.json 并入指纹库；<c>--no-fingerprint</c> 只关 <see cref="Entries"/> 的匹配，
    /// 这张表（和 <see cref="AppCategoryGroups"/>）照常生效。
    /// </summary>
    public IReadOnlyDictionary<string, string> Aliases => _aliases;

    /// <summary>应用名关键词 → 类别。顺序即优先级；组名必须在内置类别里（对不上的进 <see cref="RuleWarnings"/>）。</summary>
    public IReadOnlyList<(string Name, string[] Keys)> AppCategoryGroups => _appCategoryGroups;

    /// <summary>aliases / appCategoryRules 两段的数据问题（目前只有类别组名不在内置类别里）。</summary>
    public IReadOnlyList<string> RuleWarnings => _ruleWarnings;

    /// <summary>库里出现过的全部主体名（去空去重，按字典序）。名称归一化用它做规范名候选。</summary>
    public IReadOnlyList<string> AppNames => _appNames;

    /// <summary>这份库从哪来的（日志 / CLI 用）：<c>embedded</c> 或文件路径。</summary>
    public string Source { get; }

    /// <summary>内容版本（JSON 的 <c>pkg</c> 字段）。没写就是 <c>unknown</c>。</summary>
    public string Pkg { get; }

    /// <summary>这份库声明的条目键格式版本（JSON 的 <c>v</c>）。缺声明为 0。</summary>
    public int EntryVersion { get; }

    /// <summary>系统盘符（单个大写字母）。<c>vol=sys</c> 的条目只在这个盘生效。</summary>
    public string SystemDrive => _systemDrive;

    public int ExactCount => _exact.Count;

    public int WildcardCount => _wildcardByBucket.Values.Sum(static list => list.Count);

    public IReadOnlyDictionary<string, int> BucketSizes
        => _wildcardByBucket.ToDictionary(static p => p.Key, static p => p.Value.Count, StringComparer.Ordinal);

    /// <summary>
    /// 生产加载：优先外部覆盖文件，其次嵌入基线。
    /// <paramref name="overridePath"/> 为 null 时只看嵌入资源（测试用空串可跳过外部文件）。
    /// </summary>
    public static FingerprintDb Load(string? overridePath = null, string? systemDrive = null)
    {
        var drive = NormalizeDrive(systemDrive);
        var source = ResolveSource(overridePath);
        return Parse(ReadText(overridePath), source, drive);
    }

    /// <summary>
    /// 生产加载：先看数据根下的 <see cref="AppPaths.FingerprintsFile"/>，**解析失败回落内置**；
    /// 外部 <c>pkg</c> 严格旧于内置 → 忽略外部、回落内置（文件保留，日志记一行，见 <see cref="RulePkg"/>）。
    ///
    /// 和 <see cref="Load"/> 只差一条：外部文件坏了不抛。这个文件是给运维手工替换的，
    /// 一份写坏的库不该让客户端起不来；但日志要留一条，否则「换了没生效」根本查不出来。
    /// 显式传路径（<c>--file</c>）仍走 <see cref="Load"/> —— 那是点名要的，坏了就该报。
    /// </summary>
    public static FingerprintDb LoadDefault(string? systemDrive = null)
    {
        var path = AppPaths.FingerprintsFile;
        if (File.Exists(path))
        {
            try
            {
                var externalText = File.ReadAllText(path);
                var embeddedText = ReadText(null);
                var externalPkg = PeekPkg(externalText);
                var builtinPkg = PeekPkg(embeddedText);
                if (RulePkg.IsOlder(externalPkg, builtinPkg))
                {
                    Core.Diagnostics.ErrorLog.Note("fingerprint",
                        $"外部指纹库 pkg {externalPkg} 旧于内置 {builtinPkg}，已忽略（用内置，文件保留）：{path}");
                    return Parse(embeddedText, "embedded", systemDrive);
                }
                return Parse(externalText, path, systemDrive);
            }
            catch (Exception ex) when (ex is FingerprintLoadException or JsonException or IOException or UnauthorizedAccessException)
            {
                Core.Diagnostics.ErrorLog.Note("fingerprint",
                    $"外部指纹库不可用，回落内置（{path}）：{ex.Message}");
            }
        }

        return Load(null, systemDrive);
    }

    /// <summary>
    /// 只读 <c>traits</c> 段，**不建条目索引**。
    ///
    /// 用途：<c>--no-fingerprint</c> 关掉的是「出厂条目」的匹配，
    /// 不该连「哪些目录算安装区、哪些名字算缓存」一起关 ——
    /// 那是推导自己的算法参数（<see cref="ContainerCheck"/> 用），不是出厂知识。
    /// 两者放在同一个文件里只是省一个文件，语义上是两回事。
    /// </summary>
    public static FingerprintTraits LoadTraits(string? overridePath = null)
    {
        using var doc = JsonDocument.Parse(ReadText(overridePath));
        return ReadTraits(doc.RootElement);
    }

    /// <summary>
    /// 生产加载：外部文件优先（外部 <c>pkg</c> 旧于内置则忽略，口径同 <see cref="LoadDefault"/>），
    /// 解析失败回落内置。
    /// </summary>
    public static FingerprintTraits LoadTraitsDefault()
    {
        var path = AppPaths.FingerprintsFile;
        if (File.Exists(path))
        {
            try
            {
                var externalText = File.ReadAllText(path);
                var builtinText = ReadText(null);
                var externalPkg = PeekPkg(externalText);
                var builtinPkg = PeekPkg(builtinText);
                if (RulePkg.IsOlder(externalPkg, builtinPkg))
                {
                    Core.Diagnostics.ErrorLog.Note("fingerprint",
                        $"外部指纹库 pkg {externalPkg} 旧于内置 {builtinPkg}，已忽略（用内置，文件保留）：{path}");
                }
                else
                {
                    using var doc = JsonDocument.Parse(externalText);
                    return ReadTraits(doc.RootElement);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                Core.Diagnostics.ErrorLog.Note("fingerprint",
                    $"外部指纹库的 traits 段不可用，回落内置（{path}）：{ex.Message}");
            }
        }

        return LoadTraits();
    }

    /// <summary>只取 <c>pkg</c>（不全量建索引）：比较外部与内置谁新用，见 <see cref="RulePkg"/>。</summary>
    private static string PeekPkg(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ReadPkg(doc.RootElement);
    }

    private static string ReadPkg(JsonElement root)
        => root.TryGetProperty("pkg", out var pkgElement) && pkgElement.ValueKind == JsonValueKind.String
            ? pkgElement.GetString() ?? "unknown"
            : "unknown";

    /// <summary>外部覆盖文件优先，否则读嵌入资源。两条路的口径必须一致。</summary>
    private static string ReadText(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            return File.ReadAllText(overridePath);

        var asm = typeof(FingerprintDb).Assembly;
        using var stream = asm.GetManifestResourceStream(ResourceName)
            ?? throw new FingerprintLoadException(
                $"嵌入资源 '{ResourceName}' 不存在；已有：{string.Join(", ", asm.GetManifestResourceNames())}");

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string ResolveSource(string? overridePath)
        => !string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath)
            ? overridePath
            : "embedded";

    /// <summary>从 JSON 文本构建。<paramref name="source"/> 只用于诊断输出。</summary>
    public static FingerprintDb Parse(string json, string source, string? systemDrive = null)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new FingerprintLoadException($"指纹库不是合法 JSON（{source}）：{ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;

            var pkg = ReadPkg(root);

            // 条目键格式版本：**太新的拒用，太旧的照读**。
            //
            // 太新 = 程序不认识那套键规则。读进去的后果是「一条都命不中」或者撞键，
            // 比直接拒用更难查，所以拒。
            // 太旧不拒，因为键对不上只是少命中 —— 那条路径会退到后面的证据层和推导层，
            // 不会把 A 应用的数据判给 B。反过来「一律拒用」的代价是：库的格式一旦落后于程序，
            // 用户就彻底没有规则可用，而它本来还能用。
            var entryVersion = root.TryGetProperty("v", out var vElement) && vElement.ValueKind == JsonValueKind.Number
                && vElement.TryGetInt32(out var declared) ? declared : 0;

            if (entryVersion > SupportedEntryVersion)
                throw new FingerprintLoadException(
                    $"指纹库条目版本 {entryVersion} 高于程序支持的 {SupportedEntryVersion}（{source}）："
                    + "这份库用的键规则本程序不认识，需要更新客户端");

            if (entryVersion == 0)
                Core.Diagnostics.ErrorLog.Note("fingerprint",
                    $"指纹库没有声明条目版本 v，按程序支持的 {SupportedEntryVersion} 读取（{source}）");
            else if (entryVersion < SupportedEntryVersion)
                Core.Diagnostics.ErrorLog.Note("fingerprint",
                    $"指纹库条目版本 {entryVersion} 低于程序支持的 {SupportedEntryVersion}（{source}）："
                    + "键规则可能不一致，部分条目会匹配不上（不报错，只是少命中）");

            if (!root.TryGetProperty("entries", out var entriesElement) || entriesElement.ValueKind != JsonValueKind.Array)
                throw new FingerprintLoadException($"指纹库缺少 entries 数组（{source}）");

            var exact = new Dictionary<string, FingerprintEntry>(StringComparer.Ordinal);
            var wildcard = new Dictionary<string, List<FingerprintEntry>>(StringComparer.Ordinal);
            var all = new List<FingerprintEntry>();
            var index = 0;

            var belowThreshold = 0;

            foreach (var item in entriesElement.EnumerateArray())
            {
                index++;
                var entry = ReadEntry(item, index, source);
                // 留在 _all 里是为了 dump / 统计能看到「库里有什么」，
                // 但不进索引 —— 低分条目不参与匹配。
                all.Add(entry);

                if (entry.Score < MinEffectiveScore)
                {
                    belowThreshold++;
                    continue;
                }

                if (entry.Form != "app" && (entry.App.Length > 0 || entry.Category.Length > 0))
                    throw new FingerprintLoadException(
                        $"第 {index} 条（{entry.Key}）形态是 {entry.Form}，不该带主体名或类别（{source}）");

                var isWildcard = HasWildcard(entry.Key);
                if (!isWildcard)
                {
                    if (!exact.TryAdd(entry.Key, entry))
                        throw new FingerprintLoadException($"指纹键重复：{entry.Key}（{source}）");
                    continue;
                }

                var bucket = PathCanon.BucketOf(entry.Key);
                if (!wildcard.TryGetValue(bucket, out var list))
                    wildcard[bucket] = list = [];

                list.Add(entry);
            }

            if (exact.Count + wildcard.Count == 0)
                throw new FingerprintLoadException($"指纹库是空的（{source}）—— 空库会让所有路径都判不出来");

            if (belowThreshold > 0)
                Core.Diagnostics.ErrorLog.Note("fingerprint",
                    $"跳过 {belowThreshold} 条低于 {MinEffectiveScore} 分的指纹（{source}）：它们不参与匹配");

            foreach (var (bucket, list) in wildcard)
            {
                if (list.Count > MaxWildcardsPerBucket)
                    throw new FingerprintLoadException(
                        $"桶「{bucket}」有 {list.Count} 条通配条目，超过上限 {MaxWildcardsPerBucket}（{source}）");

                // 长的先试：users\*\appdata\local\programs 要排在 users\* 前面，
                // 否则粗那条会把细的吃掉，细分条目永远不命中。
                list.Sort(static (a, b) => b.Key.Length.CompareTo(a.Key.Length));
            }

            var dataDirs = ReadDataDirs(root, out var dataDirWarnings);

            Core.Diagnostics.ErrorLog.Note("fingerprint",
                $"数据目录 {dataDirs.Count} 条（{source}）"
                + (dataDirWarnings.Count > 0 ? $" | 警告 {dataDirWarnings.Count}：{string.Join("；", dataDirWarnings)}" : string.Empty));

            var traits = ReadTraits(root);
            var aliases = ReadAliases(root, out var aliasWarnings);
            var groups = ReadAppCategoryGroups(root, out var groupWarnings);
            var ruleWarnings = new List<string>(aliasWarnings);
            ruleWarnings.AddRange(groupWarnings);
            if (ruleWarnings.Count > 0)
                Core.Diagnostics.ErrorLog.Note("fingerprint",
                    $"规则知识警告 {ruleWarnings.Count}：{string.Join("；", ruleWarnings)}（{source}）");
            return new FingerprintDb(exact, wildcard, all, traits, dataDirs, dataDirWarnings,
                aliases, groups, ruleWarnings, NormalizeDrive(systemDrive), source, pkg, entryVersion);
        }
    }

    /// <summary>
    /// 单条子目录正则的长度上限。这个段可能来自外部规则文件，
    /// 长度不设限等于把正则引擎的输入长度交给写文件的人。
    /// </summary>
    public const int MaxKidPatternLength = 200;

    /// <summary>
    /// 子目录正则的匹配超时。规则库可以由外部文件替换，一条回溯爆炸的正则
    /// （<c>(a+)+$</c> 这种）能让扫描卡死几十秒且没有任何报错 —— 超时按「这条不命中」处理。
    /// </summary>
    public static readonly TimeSpan KidRegexTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 读 <c>dataDirs</c> 段：归一化目录名 → 应用 / 类别 / 子目录正则。
    ///
    /// **缺失不算错误**（外部替换的库可能只有路径条目），但要进警告 ——
    /// 这一段没了，聊天软件目录会掉进 exe 探测，一次全盘扫描多几十秒，而且不会报任何错。
    /// 静默退化比缺失更难发现，所以这里宁可吵。
    /// </summary>
    private static Dictionary<string, DataDirProfile> ReadDataDirs(JsonElement root, out IReadOnlyList<string> warnings)
    {
        var list = new List<string>();
        warnings = list;

        var dataDirs = new Dictionary<string, DataDirProfile>(StringComparer.Ordinal);

        if (!root.TryGetProperty("dataDirs", out var element) || element.ValueKind != JsonValueKind.Array)
        {
            list.Add("指纹库没有 dataDirs 段：聊天软件的数据目录不会按「名字 + 子树特征」识别，"
                   + "会退到 exe 探测（大目录一次扫描多几十秒）");
            return dataDirs;
        }

        foreach (var item in element.EnumerateArray())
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

                    if (text.Length > MaxKidPatternLength)
                    {
                        list.Add($"数据目录「{rawName}」的子目录正则超长（{text.Length} > {MaxKidPatternLength}），已跳过");
                        continue;
                    }

                    try
                    {
                        kids.Add(new Regex(text, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, KidRegexTimeout));
                    }
                    catch (ArgumentException)
                    {
                        // 正则写错只该让这一条失效，不能让整张表挂掉
                        list.Add($"数据目录「{rawName}」的子目录正则「{text}」解析失败，这条规则只看名字");
                    }
                }
            }

            if (!AppMapSeed.IsBuiltinCategory(category))
                list.Add($"数据目录「{rawName}」的类别「{category}」不在内置类别里，会落到「{AppMap.CategoryOther}」");

            // 同名多条时后者覆盖前者：JSON 是有序的，写的人靠顺序表达优先级
            dataDirs[name] = new DataDirProfile(app, category, kids);
        }

        return dataDirs;
    }

    /// <summary>
    /// 键里有没有**真正的**通配符。
    ///
    /// <c>{*}</c> 不是通配符，是 <see cref="PathCanon"/> 的 GUID 占位产物 —— 输入路径和条目键
    /// 过同一套规范化，两边都变成字面 <c>{*}</c>，精确字典就能命中。
    ///
    /// **放进通配桶反而有害**：<see cref="PathGlob"/> 的 <c>*</c> 能跨反斜杠，
    /// 于是 <c>programdata\intel package cache {*}</c> 会顺带吃掉
    /// <c>…\{guid}\x}</c>（某条更深路径恰好以 <c>}</c> 收尾时）—— 那正是
    /// <c>PLAN-rule-layer.md</c> §0.4 记的「理论上能跨段」。走精确键这条路，风险直接归零，
    /// 而且比桶内线性扫快。
    /// </summary>
    private static bool HasWildcard(string key)
    {
        var rest = key.Contains("{*}", StringComparison.Ordinal)
            ? key.Replace("{*}", string.Empty, StringComparison.Ordinal)
            : key;

        return rest.Contains('*') || rest.Contains('?');
    }

    /// <summary>
    /// 查一条路径。命中返回 true。
    ///
    /// 顺序：精确键 → 桶内通配（长模式优先）。
    /// 两条路都要过 <c>vol</c> 判定：<c>sys</c> 只在该路径盘符 == 系统盘时有效。
    /// </summary>
    public bool TryMatch(string? path, out FingerprintEntry entry)
    {
        entry = default!;

        var canonical = PathCanon.For(path, out var volume);
        if (canonical.Length == 0)
            return false;

        if (_exact.TryGetValue(canonical, out var hit) && VolumeOk(hit, volume))
        {
            entry = hit;
            return true;
        }

        if (!_wildcardByBucket.TryGetValue(PathCanon.BucketOf(canonical), out var list))
            return false;

        foreach (var candidate in list)
        {
            if (!VolumeOk(candidate, volume))
                continue;

            if (PathGlob.IsMatch(canonical, candidate.Key))
            {
                entry = candidate;
                return true;
            }
        }

        return false;
    }

    private bool VolumeOk(FingerprintEntry entry, string volume)
    {
        if (entry.Volume.Equals("any", StringComparison.Ordinal))
            return true;

        // 没有盘符的路径（相对路径 / 测试数据）按系统盘处理 —— 指纹只匹配绝对路径，
        // 走到这里还不带盘符说明调用方给的东西不对，但没必要为此抛异常。
        return volume.Length == 0 || _systemDrive.Length == 0
            || volume.Equals(_systemDrive, StringComparison.Ordinal);
    }

    /// <summary>
    /// 读 <c>aliases</c> 段：别名写法 → 规范应用名。缺失不算错（外部旧库可能没有这段）。
    /// 只丢空键 / 非字符串值；目标是哪个应用由使用方与本库的 <see cref="Entries"/> 对照。
    /// </summary>
    private static Dictionary<string, string> ReadAliases(JsonElement root, out IReadOnlyList<string> warnings)
    {
        var list = new List<string>();
        warnings = list;
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!root.TryGetProperty("aliases", out var element) || element.ValueKind != JsonValueKind.Object)
        {
            list.Add("指纹库没有 aliases 段：手输的大小写 / 空格变体不会被纠正到规范应用名");
            return aliases;
        }
        foreach (var prop in element.EnumerateObject())
        {
            var key = prop.Name.Trim();
            if (key.Length == 0 || prop.Value.ValueKind != JsonValueKind.String)
                continue;
            var target = prop.Value.GetString();
            if (string.IsNullOrWhiteSpace(target))
                continue;
            aliases[key] = target.Trim();
        }
        return aliases;
    }

    /// <summary>
    /// 读 <c>appCategoryRules</c> 段：组名（必须是内置类别）+ 关键词表，数组顺序即优先级。
    /// 组名对不上内置类别时整组关键词都会退化成「其他」，记警告不抛（与旧 RuleTables 同口径）。
    /// </summary>
    private static List<(string Name, string[] Keys)> ReadAppCategoryGroups(
        JsonElement root, out IReadOnlyList<string> warnings)
    {
        var list = new List<string>();
        warnings = list;
        var groups = new List<(string Name, string[] Keys)>();
        if (!root.TryGetProperty("appCategoryRules", out var element) || element.ValueKind != JsonValueKind.Array)
        {
            list.Add("指纹库没有 appCategoryRules 段：新应用按名字判不出类别，只能靠路径词或落到其他");
            return groups;
        }
        foreach (var group in element.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object)
                continue;
            var name = group.TryGetProperty("N", out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString() ?? string.Empty : string.Empty;
            if (name.Length == 0)
                continue;
            var keys = new List<string>();
            if (group.TryGetProperty("K", out var k) && k.ValueKind == JsonValueKind.Array)
                foreach (var key in k.EnumerateArray())
                    if (key.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(key.GetString()))
                        keys.Add(key.GetString()!);
            if (!AppMapSeed.IsBuiltinCategory(name))
                list.Add($"类别组「{name}」不在内置类别里 —— 这 {keys.Count} 个关键词会全部退化成" +
                         $"「{AppMap.CategoryOther}」（fingerprints.json 的 appCategoryRules.N 要跟类别表逐字一致）");
            groups.Add((name, keys.ToArray()));
        }
        return groups;
    }

    private static FingerprintEntry ReadEntry(JsonElement item, int index, string source)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new FingerprintLoadException($"第 {index} 条不是对象（{source}）");

        var key = Str(item, "k");
        if (key.Length == 0)
            throw new FingerprintLoadException($"第 {index} 条缺少 k（{source}）");

        if (key != key.ToLowerInvariant() || key.EndsWith('\\'))
            throw new FingerprintLoadException(
                $"第 {index} 条（{key}）没有规范化：必须小写、无尾随反斜杠（{source}）");

        if (key.Length >= 2 && key[1] == ':')
            throw new FingerprintLoadException($"第 {index} 条（{key}）带了盘符，指纹键不该有盘符（{source}）");

        var volume = Str(item, "vol");
        if (volume is not ("sys" or "any"))
            throw new FingerprintLoadException($"第 {index} 条（{key}）的 vol 只能是 sys/any，实际「{volume}」（{source}）");

        var form = Str(item, "f");
        if (form is not ("app" or "wide" or "nonapp"))
            throw new FingerprintLoadException($"第 {index} 条（{key}）的 f 只能是 app/wide/nonapp，实际「{form}」（{source}）");

        var app = Str(item, "a");
        var cat = Str(item, "c");

        if (form == "app" && (app.Length == 0 || cat.Length == 0))
            throw new FingerprintLoadException($"第 {index} 条（{key}）是 app，必须带主体名 a 和类别 c（{source}）");

        var score = 0;
        if (item.TryGetProperty("s", out var scoreElement) && scoreElement.ValueKind == JsonValueKind.Number)
            score = scoreElement.GetInt32();

        return new FingerprintEntry(key, volume, form, app, cat, Str(item, "n"), score);
    }

    private static FingerprintTraits ReadTraits(JsonElement root)
    {
        if (!root.TryGetProperty("traits", out var traits) || traits.ValueKind != JsonValueKind.Object)
            return FingerprintTraits.Empty;

        return new FingerprintTraits(
            StrList(traits, "installAreas"),
            StrList(traits, "cacheLeafKeys"),
            StrList(traits, "systemPrefixes"),
            StrList(traits, "excludePaths"));
    }

    private static List<string> StrList(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<string>();
        foreach (var item in element.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String)
                list.Add(item.GetString() ?? string.Empty);

        return list;
    }

    private static string Str(JsonElement parent, string name)
        => parent.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString() ?? string.Empty
            : string.Empty;

    private static string NormalizeDrive(string? systemDrive)
    {
        var raw = systemDrive ?? Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
        if (raw.Length == 0)
            return string.Empty;

        var letter = char.ToUpperInvariant(raw[0]);
        return char.IsAsciiLetter(letter) ? letter.ToString() : string.Empty;
    }
}
