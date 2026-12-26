namespace Panz.Core.Rules;

/// <summary>
/// 类别判定表。**逐条移植 <c>lib/Dw.Categories.ps1</c> 的 ① 节**，
/// 关键字、顺序、大小写处理都不许改：这张表是 PS 版现行行为基线，
/// 动一个字所有历史快照的类别都会变（那边原话）。
///
/// 例外（用户 2026-12-26 定，PowerShell / 终端口径统一到「系统工具与安全」）：
/// `\powershell` / `\windowspowershell` 从「系统组件」挪到「系统工具与安全」，其余键与顺序保持 PS 基线不变。
///
/// 只搬了 ① 路径关键词 → 类别。「非应用目录 → 子分类」（音乐 / 视频 / 代码仓库…）
/// 那套 2026-11-02 整个删掉了 —— 那些目录现在可以建成正式主体（比如一个「数据仓」），
/// 再按关键词替用户猜「这像音乐」既不准也没必要。
///
/// ⚠️ 返回的名字**可能不在 appmap 的 categories 数组里**。这条已经踩过两次：
/// 「用户数据」那条规则一直指向一个不存在的类别（2026-11-09 删掉），「缓存与临时」整个类别
/// 从没被分配过（同一天删掉）。PS 侧的处理是：拿名字去 categories 查下标，查不到就是 -1。
/// 这里原样返回名字，下标解析留给上层 —— 不要在这一层"顺手兜底成「其他」"，那会改变历史快照的类别。
///
/// 但**内置类别必须逐字对齐**：类别名从「云同步占位」改成「云盘与同步」时这里漏改，
/// `\onedrive\` 就恒返回一个不存在的类别，上层一路退化成「其他」。
/// `src/Panz.Core/Rules/fingerprints.json` 的 `appCategoryRules` 由 `FingerprintDb` 加载时做同样的校验。
/// </summary>
public static class CategoryTable
{
    public const string Other = AppMap.CategoryOther;

    /// <summary>
    /// ① 路径里含哪个关键词 → 类别。顺序即优先级，第一个命中即返回。
    ///
    /// ⚠️ 子串匹配，短词必须带目录边界：`\qq\` 而不是 `\qq`，否则 `\qqmusic` / `\qqlive`
    /// 会先命中「社交与通讯」（2026-11-03 实测，QQ音乐和腾讯视频都被判成社交）。
    /// </summary>
    private static readonly (string Name, string[] Keys)[] PathRules =
    [
        ("云盘与同步", ["\\onedrive\\", "\\crossdevice\\"]),
        ("硬件驱动", ["\\driverstore\\", "\\filerepository", "inf_amd64_", "inf_x86_", "\\nvidia", "\\nv_disp", "\\nv_", "\\realtek", "\\rt640x64", "\\ibt", "\\netw", "\\netrtw", "\\netwe", "\\netwl", "\\netwn", "\\amd\\", "\\intel"]),
        ("社交与通讯", ["\\qq\\", "\\qqnt", "\\wechat", "\\weixin", "\\xwechat", "\\dingtalk", "\\telegram", "\\discord", "\\slack", "\\feishu", "\\lark"]),
        ("办公与文档", ["\\office", "\\wps", "\\notion", "\\obsidian", "\\typora", "\\libreoffice", "\\foxit", "\\adobe acrobat"]),
        ("媒体与资讯", ["\\netease", "\\cloudmusic", "\\qqmusic", "\\qqlive", "\\kugou", "\\vlc", "\\potplayer", "\\spotify", "\\obs-studio", "\\ffmpeg", "\\photoshop", "\\adobe", "\\sunshine", "media player", "photo viewer", "\\weather", "\\news", "feedly", "flipboard", "\\资讯", "\\行情"]),
        ("游戏", ["\\steam", "\\epic games", "\\riot", "\\battlenet", "\\ubisoft", "\\gameviewer", "\\gbfr", "wandering_sword"]),
        ("浏览器与商店", ["\\chrome", "\\edge", "\\firefox", "chromium", "\\quark", "\\qqbrowser", "\\360se", "\\360chrome", "\\sogouexplorer"]),
        ("开发工具", ["\\microsoft visual studio", "\\visualstudio", "\\node_modules", "\\npm", "\\.m2", "\\.gradle", "\\go\\pkg", "\\cargo\\", "\\python", "\\jdk", "\\git", "\\jetbrains", "\\docker", "\\wsl", "\\dotnet", "\\neovim", "\\nvim"]),
        ("系统工具与安全", ["\\defender", "\\antivirus", "\\powershell", "\\windowspowershell", "\\powertoys", "\\cpuid", "\\hwinfo", "process lasso", "\\sysinternals", "\\usoshared", "\\usoprivate", "pc manager", "windows master"]),
        ("系统组件", ["\\winsxs", "\\system32", "\\syswow64", "\\assembly", "\\servicing", "\\connecteddevicesplatform", "windows"]),
    ];

    /// <summary>按路径关键词猜类别（不等同于 <c>Get-CategoryName</c> 之外的任何加工）。</summary>
    public static string FromPath(string path)
        => Match(PathRules, path) ?? Other;

    private static string? Match((string Name, string[] Keys)[] table, string path)
    {
        if (string.IsNullOrEmpty(path))
            return null;

        var lower = path.ToLowerInvariant();

        foreach (var (name, keys) in table)
            foreach (var key in keys)
                if (lower.Contains(key, StringComparison.Ordinal))
                    return name;

        return null;
    }
}
