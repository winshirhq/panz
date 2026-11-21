namespace Panz.Core;

/// <summary>
/// 所有**可写数据**的落点，唯一入口。
///
/// 代码里不许再出现 <c>Path.Combine(LocalApplicationData, "Panz", ...)</c> ——
/// 散着拼路径会导致「换目录时只换了一半」，而且踩过一次很难发现的坑：
///
/// 测试跑的是 <c>--db %TEMP%\xxx.db</c> 这种库副本，但 <c>summaries</c> 目录是全局写死的，
/// 于是「按测试库的快照列表清孤儿概述」把**正式库里生成的概述**当成孤儿删掉了。
/// 库和它旁边的数据必须同生共死。
///
/// 覆盖方式（优先级从高到低）：
///   · <see cref="Use"/> —— 命令行 <c>--data-dir</c>
///   · 环境变量 <see cref="EnvVar"/>
///   · 默认 <c>%LOCALAPPDATA%\Winshir\Panz</c>
/// </summary>
public static class AppPaths
{
    /// <summary>环境变量名。测试脚本用它可以完全不碰正式目录，不必每次传参。</summary>
    public const string EnvVar = "PANZ_DATA_DIR";

    private static string LocalAppData =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>
    /// 正式的默认位置。**两层：发布者 \ 产品**，不是 <c>%LOCALAPPDATA%\Panz</c>。
    ///
    /// 为什么加这一层：单层目录名跟别的软件撞上时没有任何隔离手段 —— Windows 不管
    /// 目录归属，后装的那个直接往里写，两边的配置互相覆盖、卸载一个可能删掉整个目录
    /// （指纹库里 <c>utforpc</c> 就是这类单层名，靠「名字够怪」在赌）。换成
    /// <c>Winshir\Panz</c> 之后，这个名字不可能被别人用到。
    ///
    /// <see cref="Root"/> 被覆盖后仍然返回它 —— 安装包的卸载器要拿这个路径问用户
    /// 「要不要连数据一起删」。
    /// </summary>
    public static string DefaultRoot => Path.Combine(LocalAppData, "Winshir", "Panz");

    /// <summary>改两层之前的位置。只给 <see cref="MigrateLegacyRoot"/> 用。</summary>
    private static string LegacyRoot => Path.Combine(LocalAppData, "Panz");

    private static string? _root;

    /// <summary>
    /// 数据根目录。第一次读的时候定下来：显式设置 &gt; 环境变量 &gt; 默认。
    /// </summary>
    public static string Root
    {
        get
        {
            if (_root is not null) return _root;

            var env = Environment.GetEnvironmentVariable(EnvVar);
            _root = string.IsNullOrWhiteSpace(env)
                ? MigrateLegacyRoot()
                : Path.GetFullPath(env);
            return _root;
        }
    }

    /// <summary>
    /// 把 <c>%LOCALAPPDATA%\Panz</c> 搬到 <c>%LOCALAPPDATA%\Winshir\Panz</c>，只搬一次。
    ///
    /// 触发条件：新路径不存在、旧路径存在。新路径已在就什么都不做 —— 所以重复启动、
    /// 新旧版本交替装都不会重复搬。
    ///
    /// 同卷 <see cref="Directory.Move"/> 是原子重命名，不会「搬了一半」。跨卷理论上会复制，
    /// 但这两个路径都在 <c>%LOCALAPPDATA%</c> 下，同一卷。
    ///
    /// 搬不动（文件被另一个进程锁着）就用旧目录继续跑：路径不干净是小问题，数据丢了
    /// 才是大问题。这时还不能写日志 —— Root 本身正在解析中。
    /// </summary>
    private static string MigrateLegacyRoot()
    {
        var target = DefaultRoot;
        if (Directory.Exists(target) || !Directory.Exists(LegacyRoot))
            return target;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(LegacyRoot, target);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LegacyRoot;
        }
    }

    /// <summary>
    /// 显式指定数据根。传 null / 空串回默认。
    ///
    /// **必须在任何 <c>Root</c> 读取之前调用**（也就是 Main 的最开头）。
    /// 已经算过的值不会跟着变 —— 那会让「先写日志后换目录」这种顺序安静地写错地方。
    /// </summary>
    public static void Use(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            _root = null;
            return;
        }

        var full = Path.GetFullPath(dir);
        if (_root is not null && !string.Equals(_root, full, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"数据目录已经用过（{_root}），不能在运行中改成 {full}。--data-dir 必须在启动最前面设置。");

        _root = full;
    }

    public static string Db => Path.Combine(Root, "panz.db");

    public static string Logs => Path.Combine(Root, "logs");

    /// <summary>机器级证据缓存（卸载项 / AppX / 快捷方式）。</summary>
    public static string Evidence => Path.Combine(Root, "evidence");

    /// <summary>快照概述。跟着库走 —— 库删了概述就没主了。</summary>
    public static string Summaries => Path.Combine(Root, "summaries");

    /// <summary>解压出来的 e_sqlite3.dll 等。</summary>
    public static string Native => Path.Combine(Root, "native");

    /// <summary>
    /// 派生视图的磁盘缓存（首屏 JSON / 全量目录行）。**不是用户数据** ——
    /// 删了下次重算，所以不进库、不跟着库升级走，清掉也安全。
    /// 它必须跟着 <see cref="Root"/>：测试用 <c>--data-dir</c> 时缓存也换地方，
    /// 否则测试读到的会是正式目录里那份。
    /// </summary>
    public static string Cache => Path.Combine(Root, "cache");

    /// <summary>WebView2 的用户数据（缓存 / cookie）。**必须跟实例一一对应**，共用会抢锁。</summary>
    public static string WebView2 => Path.Combine(Root, "WebView2");

    public static string SettingsFile => Path.Combine(Root, "settings.json");

    /// <summary>复核提示词覆盖文件（整份替换内置的）。</summary>
    public static string ReviewPromptFile => Path.Combine(Root, "review_prompt.md");

    /// <summary>概述写作约定覆盖文件。</summary>
    public static string SummaryPromptFile => Path.Combine(Root, "summary_prompt.md");
}
