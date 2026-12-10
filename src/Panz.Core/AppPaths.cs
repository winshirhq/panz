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
    /// 正式的默认位置。**两层：发布者 \ 产品**。
    ///
    /// 为什么加这一层：发布者（Winshir）和产品（Panz）是两回事，将来出第二个产品时它应该
    /// 和 Panz 并排，而不是各占 <c>%LOCALAPPDATA%</c> 下面一个名字。
    ///
    /// **没有迁移逻辑**：从 <c>%LOCALAPPDATA%\Panz</c> 换过来时还没有用户，数据是手动搬的。
    /// 以后真要加，注意两条 —— 新路径已存在时不能覆盖、旧目录被别的进程锁住时不能搬一半
    /// 就撒手（那时还不能写日志，因为 Root 正在解析中）。
    ///
    /// <see cref="Root"/> 被覆盖后仍然返回它 —— 安装包的卸载器要拿这个路径问用户
    /// 「要不要连数据一起删」。
    /// </summary>
    public static string DefaultRoot => Path.Combine(LocalAppData, "Winshir", "Panz");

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
            if (string.IsNullOrWhiteSpace(env))
            {
                _root = DefaultRoot;
                return _root;
            }

            // 环境变量和命令行参数走同一套校验：PANZ_DATA_DIR 写错一样会建出垃圾目录。
            if (Check(env, out var full) is { } err) throw new ArgumentException(err);
            _root = full;
            return _root;
        }
    }

    /// <summary>
    /// 校验一个候选数据根，合法时输出规范化后的绝对路径。
    ///
    /// 两条都是**踩出来的**，不是洁癖：
    /// ① 以 <c>-</c> 开头的值一定是被误当成路径的开关名（2026-11-21 值成了
    ///    <c>--data-dir\verify-prompt</c>，仓库根下真建出这一棵目录，一个空库躺了六天，
    ///    <c>.gitignore</c> 还替它挡着，谁都没看见）。
    /// ② 相对路径按当前工作目录解析 —— 从仓库根跑就是「数据写进源码目录」，
    ///    跟 AGENTS.md 第 2 条「测试一律用临时目录」正好相反。示例里的 <c>%TEMP%</c>
    ///    在 Git Bash 里根本不展开，照抄就是这个结果。
    /// </summary>
    private static string? Check(string dir, out string full)
    {
        full = string.Empty;
        var value = dir.Trim();

        if (value.Length == 0) return "数据目录是空字符串。";

        if (value[0] == '-')
            return $"数据目录「{value}」以 '-' 开头，这是个命令行开关，不是路径。"
                 + "多半是把 --data-dir 自己也拼进了值里。写法：--data-dir C:\\temp\\panz-test";

        if (!Path.IsPathFullyQualified(value))
            return $"数据目录「{value}」不是绝对路径。相对路径会落在当前目录（通常就是仓库根），"
                 + "数据会跟着源码跑。写法：--data-dir C:\\temp\\panz-test"
                 + "（Git Bash 里 %TEMP% 不会展开，用 $TEMP 或直接写 C:/temp/...）。";

        try
        {
            full = Path.GetFullPath(value);
        }
        catch (Exception ex)
        {
            return $"数据目录「{value}」解析失败：{ex.Message}";
        }

        return null;
    }

    /// <summary>
    /// 显式指定数据根。传 null / 空串回落到环境变量，再回落到默认。
    ///
    /// **必须在任何 <c>Root</c> 读取之前调用**（也就是 Main 的最开头）。
    /// 已经算过的值不会跟着变 —— 那会让「先写日志后换目录」这种顺序安静地写错地方。
    /// </summary>
    /// <returns>错误消息；<c>null</c> 表示已设置。调用方必须打到 stderr 并退出（退出码 2），
    /// 不许忽略 —— 忽略等于拿一个不知道在哪里的目录继续跑。</returns>
    public static string? Use(string? dir)
    {
        var value = string.IsNullOrWhiteSpace(dir) ? Environment.GetEnvironmentVariable(EnvVar) : dir;

        if (string.IsNullOrWhiteSpace(value))
        {
            _root = null;
            return null;
        }

        if (Check(value, out var full) is { } err) return err;

        if (_root is not null && !string.Equals(_root, full, StringComparison.OrdinalIgnoreCase))
            return $"数据目录已经用过（{_root}），不能在运行中改成 {full}。--data-dir 必须在启动最前面设置。";

        _root = full;
        return null;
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

    /// <summary>
    /// 外部规则目录。放 <c>rule-tables.json</c> / <c>fingerprints.json</c>，
    /// 存在即优先于程序集里的内置版本。
    ///
    /// 为什么放在数据根而不是安装目录：安装目录归安装包管，升级会覆盖、卸载会删除。
    /// 规则是**数据**，它的生命周期跟库走 —— 换 <c>--data-dir</c> 时它也跟着换，
    /// 测试才不会读到正式目录那份。
    ///
    /// 目录可以不存在（绝大多数用户不存在），读的时候按文件判断。
    /// </summary>
    public static string RulesDir => Path.Combine(Root, "rules");

    /// <summary>外部类别关键词表 / 别名表。缺失或解析失败时回落内置资源。</summary>
    public static string RuleTablesFile => Path.Combine(RulesDir, "rule-tables.json");

    /// <summary>外部指纹库。缺失或解析失败时回落内置资源。</summary>
    public static string FingerprintsFile => Path.Combine(RulesDir, "fingerprints.json");

    /// <summary>复核提示词覆盖文件（整份替换内置的）。</summary>
    public static string ReviewPromptFile => Path.Combine(Root, "review_prompt.md");

    /// <summary>
    /// 本机客户端的「我在哪、什么版本」。由客户端启动时写，给外部工具（CLI / 脚本）读。
    ///
    /// 放在数据根而不是安装目录：它必须跟着 <see cref="Root"/> 走。外部工具用
    /// <c>--data-dir</c> 指向哪份数据，就该读那份数据对应的客户端 —— 换目录测试时尤其关键。
    ///
    /// 免安装版没有注册表项，这是唯一能告诉外部工具「exe 在哪」的渠道。
    /// </summary>
    public static string ClientInfoFile => Path.Combine(Root, "client.json");

    /// <summary>概述写作约定覆盖文件。</summary>
    public static string SummaryPromptFile => Path.Combine(Root, "summary_prompt.md");
}
