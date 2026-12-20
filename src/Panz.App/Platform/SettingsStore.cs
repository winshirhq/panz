using System.Text.Json.Nodes;

namespace Panz.App.Platform;

/// <summary>
/// 客户端配置：主题档位 + 窗口位置记忆，一个文件装完。
///
/// 位置 <c>%LOCALAPPDATA%\Winshir\Panz\settings.json</c>：
/// <code>
/// { "theme": "dark",
///   "startPage": "overview",
///   "window": { "enabled": false, "x": 0, "y": 0, "w": 0, "h": 0, "max": false },
///   "snapshotLimit": 0,
///   "scanDerive": true, "scanMinSizeKB": 1,
///   "ai": { "mode": "custom", "trialKey": "" } }
/// </code>
///
/// <c>ai</c> 段（2026-12-20）：模型配置双档 —— <c>mode</c> 为 <c>custom</c> / <c>trial</c>（缺省 / 非法按 custom），
/// <c>trialKey</c> 是免费试用授权码（<c>pz_live_…</c>，只写不读回页面）。自定义档的三项仍存
/// <c>%USERPROFILE%\.panz\model.json</c>（<see cref="Panz.Core.Llm.ModelConfig"/>），不进这个文件。
/// 读侧由 <see cref="Panz.Core.Llm.AiConfig.ReadSettings"/> 共用，写侧只在这里（Save 全量重写时带上 ai 段）。
///
/// <c>snapshotLimit</c>：全库最多保留多少份历史快照，<b>0 = 不限</b>（默认）。
/// 一份全盘快照约 1 MB，扫一次加一份 —— 天天扫又不清的话一年就是几百 MB，
/// 所以给个能设的上限，但不替用户做决定。
///
/// 为什么由宿主记而不是页面：页面是 <c>NavigateToString</c> 加载的，每次导航都是新文档，
/// localStorage 不保留；窗口矩形也只有宿主知道。
///
/// 「记住窗口状态」默认关闭，关着时位置字段一律写 0 —— 关了就该真的不记。
/// 文件不存在时全用默认值（theme=auto、窗口记忆关），第一次改设置才会创建。
/// </summary>
internal static class SettingsStore
{
    private static bool _loaded;

    // 默认跟随系统。以前写死 dark —— 白天用浅色系统的用户一开就撞一脸黑，
    // 而「跟随系统」本来就是主题按钮三态里的默认档。
    private static string _theme = "auto";

    private static bool _windowEnabled;
    private static int _x;
    private static int _y;
    private static int _w;
    private static int _h;
    private static bool _maximized;

    /// <summary>
    /// 已经看过的引导 id。界面上的新功能引导（第一次进目录树、以后别的）都在这里登记一个 id，
    /// 看过就追加，没看过就下次启动接着弹。空表示一个都没看过。
    /// </summary>
    private static readonly List<string> _hintsSeen = [];

    private static int _snapshotLimit;

    private static int _scanMinSizeKB = DefaultScanMinSizeKB;

    // ---------- AI 模型配置双档（settings.json 的 ai 段） ----------
    // mode: custom / trial（缺省 / 非法按 custom）；trialKey: 免费试用授权码（只写不读回页面）。
    private static string _aiMode = Panz.Core.Llm.AiConfig.ModeCustom;
    private static string _aiTrialKey = string.Empty;

    /// <summary>
    /// 主界面哪些区块是折叠的（<c>data-sec</c> 那些键：trend / overview / summary / diff / explore）。
    /// 键不在白名单里的一律丢弃 —— 页面改过名之后残留的旧键不该一直躺在配置里。
    /// </summary>
    // 趋势和快照概述默认折叠：这两块最占首屏高度（趋势图一打开就铺满一屏，
    // 概述是几行快照摘要），不折叠的话「概览」和「占用明细」全被推到下面。
    private static readonly List<string> _collapsedSections = ["trend", "summary"];

    /// <summary>采集门槛默认值：1 KB。低于这个体积的目录不进结果、也不进目录树。</summary>
    public const int DefaultScanMinSizeKB = 1;

    public static string DirPath() => Panz.Core.AppPaths.Root;

    public static string FilePath() => Panz.Core.AppPaths.SettingsFile;

    // ---------------- 主题 ----------------

    public static string ThemeMode { get { Load(); return _theme; } }

    public static void SetThemeMode(string mode)
    {
        Load();
        if (mode is not ("dark" or "light" or "auto"))
            return;
        if (_theme == mode)
            return;
        _theme = mode;
        Save();
    }

    // ---------------- 启动页 ----------------

    /// <summary>
    /// 打开应用停在哪一页：<c>overview</c>（总览）或一个盘符（<c>C</c> / <c>D</c> …，
    /// 也就是「直接进那个卷的页面」）。选项里的盘符由页面按 `DW_VOLUMES` 动态列出来。
    ///
    /// 为什么住宿主而不是页面：页面每次导航都是新文档，自己存不住；更要紧的是它必须
    /// **导航前**就定下来（见 <c>Program.WithUiState</c>），导航后再切会先画一帧总览再跳过去。
    ///
    /// 存着的盘哪天不在了（拔了 / 盘符变了），页面拿 `__dwVolumes` 校验后会自动退回总览
    /// 并把这里改回 <c>overview</c> —— 宿主不做这个判断，它不知道「现在插着哪几个盘」的时机。
    /// </summary>
    private static string _startPage = "overview";

    public static string StartPage { get { Load(); return _startPage; } }

    public static void SetStartPage(string page)
    {
        Load();
        var normalized = NormalizeStartPage(page);
        if (normalized is null || _startPage == normalized)
            return;
        _startPage = normalized;
        Save();
    }

    /// <summary>合法值只有 <c>overview</c> 和单个盘符（大写）；其余返回 null。</summary>
    private static string? NormalizeStartPage(string? page)
    {
        if (string.IsNullOrWhiteSpace(page))
            return null;
        var p = page.Trim();
        if (p.Equals("overview", StringComparison.OrdinalIgnoreCase))
            return "overview";
        return p.Length == 1 && char.IsAsciiLetter(p[0])
            ? char.ToUpperInvariant(p[0]).ToString()
            : null;
    }

    // ---------------- 窗口 ----------------

    public static bool WindowEnabled { get { Load(); return _windowEnabled; } }

    public static bool WindowHasPlacement
    {
        get { Load(); return _windowEnabled && _w > 0 && _h > 0; }
    }

    public static int WindowX { get { Load(); return _x; } }
    public static int WindowY { get { Load(); return _y; } }
    public static int WindowWidth { get { Load(); return _w; } }
    public static int WindowHeight { get { Load(); return _h; } }
    public static bool WindowMaximized { get { Load(); return _maximized; } }

    /// <summary>
    /// 设置里拨开关。打开时由调用方紧接着调一次 <see cref="RememberWindow"/>，
    /// 把当前位置先存下来 —— 不然用户拨开开关、没再拖窗口就关掉程序，下次还是没得可恢复。
    /// </summary>
    public static void SetWindowEnabled(bool on)
    {
        Load();
        _windowEnabled = on;
        if (!on)
        {
            _x = _y = _w = _h = 0;
            _maximized = false;
        }
        Save();
    }

    /// <summary>
    /// 记下一次位置。<paramref name="x"/>/<paramref name="y"/> 必须是「还原后」的矩形
    /// （调用方用 <c>GetWindowPlacement().rcNormalPosition</c> 取，不要用 <c>GetWindowRect</c> ——
    /// 最大化时那是整屏，最小化时是 (-32000, -32000)）。
    /// </summary>
    public static void RememberWindow(int x, int y, int w, int h, bool maximized)
    {
        Load();
        if (!_windowEnabled)
            return;

        // 尺寸为 0 / 坐标是哨兵值：窗口还没成形或正处在最小化的中间态，别把垃圾写进去
        if (w <= 0 || h <= 0 || x <= -30000 || y <= -30000)
            return;

        if (x == _x && y == _y && w == _w && h == _h && maximized == _maximized)
            return;   // 没变就不写盘

        _x = x;
        _y = y;
        _w = w;
        _h = h;
        _maximized = maximized;
        Save();
    }

    /// <summary>
    /// 只翻转「上次是最大化」这个标志，**不动位置**。
    ///
    /// 窗口处于最大化时 `GetWindowPlacement().rcNormalPosition` 不可靠 —— 我们是用
    /// `SetWindowLongPtr` 直接置 WS_MAXIMIZE 样式的，系统会顺手把这个字段改写成它自己
    /// 算出来的默认值（实测把 1114,593 改成了 521,317）。所以最大化状态下关闭时，
    /// 位置保持上次记的那份，只更新标志。
    /// </summary>
    public static void RememberWindowMaximized(bool maximized)
    {
        Load();
        if (!_windowEnabled)
            return;
        if (_maximized == maximized)
            return;
        _maximized = maximized;
        Save();
    }

    // ---------------- 历史快照 ----------------

    /// <summary>全库最多保留多少份历史快照。<c>0</c> = 不限。</summary>
    public static int SnapshotLimit { get { Load(); return _snapshotLimit; } }

    public static void SetSnapshotLimit(int limit)
    {
        Load();
        if (limit < 0)
            limit = 0;
        if (_snapshotLimit == limit)
            return;
        _snapshotLimit = limit;
        Save();
    }

    // ---------------- 采集门槛 ----------------

    /// <summary>
    /// 小于这个体积（KB）的目录不进扫描结果、也不进目录树。
    ///
    /// 门槛越低，目录树越细，但库体积和扫描后的建库时间一起涨：
    /// 实测本机 1 MB 门槛 10011 个目录 / 一份快照 3.6 MB / 建库 1.7 s；
    /// 1 KB 门槛 82302 个目录 / 一份快照 32 MB / 建库 14 s。
    /// 上限 1 MB —— 再高就跟 PS 版的口径分家了。
    /// </summary>
    public static int ScanMinSizeKB { get { Load(); return _scanMinSizeKB; } }

    public static void SetScanMinSizeKB(int kb)
    {
        Load();
        kb = Math.Clamp(kb, 1, 1024);
        if (_scanMinSizeKB == kb)
            return;
        _scanMinSizeKB = kb;
        Save();
    }

    // ---------------- 扫描后整理归属 ----------------

    /// <summary>
    /// 扫描弹窗里「扫描后整理归属」上次勾没勾。<c>true</c> = 扫完推导 + 自动判定（默认）。
    ///
    /// 这一位只决定**弹窗打开时的初始态**，扫描本身仍按当次勾选走 —— 用户在弹窗里改了
    /// 就直接用改的。记住它是因为：常用「不勾」的人（盘上大目录多、每次推导几十秒）
    /// 原来每次都得先取消一次勾选，而那个勾选又在弹窗最下面，容易忽略。
    ///
    /// 不勾的后果不只是省时间：自动归类整段跳过，不会往规则表里写「安装区根」这类
    /// 固化规则 —— 所以这是个会影响结果的开关，值得记住，也值得在弹窗里说清（已说清）。
    /// </summary>
    private static bool _scanDerive = true;

    public static bool ScanDerive { get { Load(); return _scanDerive; } }

    public static void SetScanDerive(bool on)
    {
        Load();
        if (_scanDerive == on)
            return;
        _scanDerive = on;
        Save();
    }

    // ---------------- AI 双档（ai.mode / ai.trialKey） ----------------

    /// <summary>当前模型配置档：<c>custom</c>（自定义）或 <c>trial</c>（免费试用）。</summary>
    public static string AiMode { get { Load(); return _aiMode; } }

    /// <summary>免费试用授权码（明文只在宿主 / CLI 进程内流转，永不回传页面）。</summary>
    public static string AiTrialKey { get { Load(); return _aiTrialKey; } }

    public static bool HasAiTrialKey { get { Load(); return _aiTrialKey.Length > 0; } }

    /// <summary>切档。只认 <c>custom</c> / <c>trial</c>；非法值忽略（读侧另有非法回落 custom）。</summary>
    public static void SetAiMode(string? mode)
    {
        Load();
        var m = (mode ?? string.Empty).Trim();
        if (m is not (Panz.Core.Llm.AiConfig.ModeCustom or Panz.Core.Llm.AiConfig.ModeTrial))
            return;
        if (_aiMode == m)
            return;
        _aiMode = m;
        Save();
    }

    /// <summary>写免费试用授权码。空值 = 留空不改（沿用现有 Key 保护口径），不在这里清空已存授权码。</summary>
    public static void SetAiTrialKey(string? key)
    {
        Load();
        var k = (key ?? string.Empty).Trim();
        if (k.Length == 0 || _aiTrialKey == k)
            return;
        _aiTrialKey = k;
        Save();
    }

    // ---------------- 区块折叠 ----------------

    /// <summary>已知的区块键。页面 <c>section.sec[data-sec]</c> 的值就是这套。</summary>
    private static readonly string[] SectionKeys = ["trend", "overview", "summary", "diff", "explore"];

    public static IReadOnlyList<string> CollapsedSections { get { Load(); return _collapsedSections; } }

    /// <summary>
    /// 整份替换折叠状态。<paramref name="keys"/> 里不认识的键直接忽略。
    /// 内容没变就不写盘 —— 每次点开 / 收起都落一次盘没必要。
    /// </summary>
    public static void SetCollapsedSections(IEnumerable<string> keys)
    {
        Load();

        var next = new List<string>();
        foreach (var key in keys)
        {
            if (Array.IndexOf(SectionKeys, key) >= 0 && !next.Contains(key))
                next.Add(key);
        }

        if (next.Count == _collapsedSections.Count && next.TrueForAll(_collapsedSections.Contains))
            return;

        _collapsedSections.Clear();
        _collapsedSections.AddRange(next);
        Save();
    }

    /// <summary>
    /// 已经看过的引导 id 列表。见 <see cref="_hintsSeen"/>。
    /// 纯界面偏好，落 settings.json（不落 sqlite）。
    /// </summary>
    public static IReadOnlyList<string> HintsSeen { get { Load(); return _hintsSeen; } }

    /// <summary>记一个引导看过了。已经在列表里就不重复写盘。</summary>
    public static void AddHintSeen(string id)
    {
        Load();
        if (string.IsNullOrWhiteSpace(id) || _hintsSeen.Contains(id))
            return;
        _hintsSeen.Add(id);
        Save();
    }

    // ---------------- 读写 ----------------

    private static void Load()
    {
        if (_loaded)
            return;
        _loaded = true;

        try
        {
            var path = FilePath();

            // 文件不存在是**正常状态**（全新安装、或用户删了配置），不是错误：
            // 全用字段默认值（theme=auto、窗口记忆关），第一次改设置才会创建文件。
            // 别指望 ReadAllText 抛异常来兜这一支 —— 那样每次首启都会往日志里落一条
            // FileNotFoundException，看着像配置读坏了。
            if (!File.Exists(path))
                return;

            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root)
                return;

            if (root["theme"] is JsonValue tv && tv.TryGetValue<string>(out var theme)
                && theme is "dark" or "light" or "auto")
                _theme = theme;

            if (root["startPage"] is JsonValue sv && sv.TryGetValue<string>(out var startPage))
                _startPage = NormalizeStartPage(startPage) ?? "overview";

            // 看过的引导 id。新功能刚上线，没有历史字段要兼容。
            if (root["hintsSeen"] is JsonArray hints)
            {
                foreach (var item in hints)
                {
                    if (item is JsonValue hv && hv.TryGetValue<string>(out var id)
                        && !string.IsNullOrWhiteSpace(id) && !_hintsSeen.Contains(id))
                        _hintsSeen.Add(id);
                }
            }

            _snapshotLimit = Math.Max(0, Int(root, "snapshotLimit"));

            if (root["collapsedSections"] is JsonArray collapsed)
            {
                // 文件里写了就用文件的，哪怕是个空数组 —— 用户手动展开过，
                // 不能被上面那两个默认值顶回去。
                _collapsedSections.Clear();
                foreach (var item in collapsed)
                {
                    if (item is JsonValue cv && cv.TryGetValue<string>(out var key)
                        && Array.IndexOf(SectionKeys, key) >= 0
                        && !_collapsedSections.Contains(key))
                        _collapsedSections.Add(key);
                }
            }
            _scanMinSizeKB = Math.Clamp(Int(root, "scanMinSizeKB") is var kb && kb > 0 ? kb : DefaultScanMinSizeKB, 1, 1024);

            // 缺字段按「勾选」处理：老配置文件里没有这一位，默认行为就是推导。
            // 不能写成 Bool() 那套「读不到就当 false」—— 那会让老用户升级后静默变成
            // 「不整理归属」，待复核里一条建议都没有。
            if (root["scanDerive"] is JsonValue dv && dv.TryGetValue<bool>(out var derive))
                _scanDerive = derive;

            if (root["window"] is JsonObject win)
            {
                _windowEnabled = Bool(win, "enabled");
                _maximized = Bool(win, "max");
                _x = Int(win, "x");
                _y = Int(win, "y");
                _w = Int(win, "w");
                _h = Int(win, "h");
            }

            if (!_windowEnabled)
            {
                _x = _y = _w = _h = 0;
                _maximized = false;
            }

            // ai 段：缺省 / 非法 mode 一律回落 custom；trialKey 只读字符串。
            _aiMode = Panz.Core.Llm.AiConfig.ModeCustom;
            _aiTrialKey = string.Empty;
            if (root["ai"] is JsonObject ai)
            {
                if (ai["mode"] is JsonValue mv && mv.TryGetValue<string>(out var mode)
                    && mode == Panz.Core.Llm.AiConfig.ModeTrial)
                    _aiMode = Panz.Core.Llm.AiConfig.ModeTrial;
                if (ai["trialKey"] is JsonValue kv && kv.TryGetValue<string>(out var key))
                    _aiTrialKey = key.Trim();
            }
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("settings-load", ex);
        }
    }

    private static void Save()
    {
        // 手写 JSON。AOT 下 JsonNode.ToJsonString() 会抛「缺 JsonTypeInfo」，
        // 而这里是 setter 里同步调的 —— 抛出去就是「改了设置但下次启动没生效」，
        // 而且不仔细看日志根本发现不了。
        var text = "{\"theme\":" + JsonText.Quote(_theme)
            + ",\"startPage\":" + JsonText.Quote(_startPage)
            + ",\"window\":{\"enabled\":" + JsonText.Bool(_windowEnabled)
            + ",\"x\":" + JsonText.Int(_x)
            + ",\"y\":" + JsonText.Int(_y)
            + ",\"w\":" + JsonText.Int(_w)
            + ",\"h\":" + JsonText.Int(_h)
            + ",\"max\":" + JsonText.Bool(_maximized)
            + "}"
            + ",\"snapshotLimit\":" + JsonText.Int(_snapshotLimit)
            + ",\"scanMinSizeKB\":" + JsonText.Int(_scanMinSizeKB)
            + ",\"scanDerive\":" + JsonText.Bool(_scanDerive)
            + ",\"hintsSeen\":[";
        for (var i = 0; i < _hintsSeen.Count; i++)
        {
            if (i > 0) text += ",";
            text += JsonText.Quote(_hintsSeen[i]);
        }
        text += "]";
        text += ",\"collapsedSections\":[";
        for (var i = 0; i < _collapsedSections.Count; i++)
        {
            if (i > 0) text += ",";
            text += JsonText.Quote(_collapsedSections[i]);
        }
        text += "]";
        // ai 段必须在 Save 里一起写：这里是全量重写，漏掉就等于「改一次主题把授权码丢了」。
        text += ",\"ai\":{\"mode\":" + JsonText.Quote(_aiMode)
              + ",\"trialKey\":" + JsonText.Quote(_aiTrialKey) + "}}";

        try
        {
            var path = FilePath();
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);

            // 先写临时文件再换名：直接覆盖时若写到一半进程被杀，配置就成了半截 JSON，
            // 下次启动整份回默认（主题和窗口位置一起丢）。同目录 rename 是原子的。
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text + "\n");
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("settings-save", ex);
        }
    }

    private static int Int(JsonObject obj, string key)
        => obj[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;

    private static bool Bool(JsonObject obj, string key)
        => obj[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}
