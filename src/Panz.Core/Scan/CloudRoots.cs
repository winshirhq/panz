namespace Panz.Core.Scan;

/// <summary>
/// 云同步根检测。对齐 PS 版 <c>collect.ps1</c> 的 <c>Get-CloudRootPaths</c>：
/// 枚举卷上的用户 profile，每个 profile 下挂 <c>OneDrive</c> / <c>CrossDevice</c>。
///
/// 为什么必须有：这些目录本身是重解析点（junction），<c>NtQuery</c> 枚举默认跳过，
/// 但它们里面是真实数据（云占位文件），跳过会让「逻辑大小」漏一截 ——
/// 全盘 Size 对账实测 OneDrive 60.4 GB + CrossDevice 23.6 GB 全被漏掉（2026-10-29）。
/// 传进 <see cref="ScanRequest.CloudRoots"/> 后，重解析点判断会放行这些根（跟进扫描），
/// 云占位文件由 <c>FaOffline / FaRecallOnDataAccess</c> 识别记 cloud。
/// </summary>
public static class CloudRoots
{
    /// <summary>系统 profile，不算真实用户（对齐 PS 的 <c>Win32_UserProfile.Special</c>）。</summary>
    private static readonly HashSet<string> SpecialProfiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Default", "Default User", "Public", "All Users",
    };

    // 属性位。**不能用 System.IO.FileAttributes**：那个枚举只有 Offline，
    // 没有 PINNED / RECALL_ON_DATA_ACCESS（本机编译报 CS0117 确认过）。
    private const uint AttrOffline = 0x1000;
    private const uint AttrRecallOnOpen = 0x40000;
    private const uint AttrPinned = 0x80000;
    private const uint AttrRecallOnDataAccess = 0x400000;

    /// <summary>
    /// 这个文件是不是云占位符 —— 本地只有元数据，内容还在云端。
    ///
    /// 判据：不是 PINNED，且带 OFFLINE / RECALL_ON_OPEN / RECALL_ON_DATA_ACCESS 之一。
    /// 这几个位的含义不能混：PINNED 是「用户要求常驻本地」，带它的文件内容确实在盘上，
    /// 读它不会下载；其余三个都表示「内容不在本地，一碰就要向云端要」——
    /// RECALL_ON_OPEN 连打开都算碰，RECALL_ON_DATA_ACCESS 是读数据才算。
    ///
    /// 比 <c>MftScanner.IsCloudPlaceholder</c> 多认一个 RECALL_ON_OPEN：那边只用于统计
    /// 「云端占了多少」，口径不动；这里用于「决定要不要读」，多认一种更安全。
    ///
    /// 为什么除了路径还要按属性判：<see cref="Detect"/> 只认
    /// <c>&lt;profile&gt;\OneDrive</c> 和 <c>CrossDevice</c>，Dropbox Smart Sync、坚果云这类盘
    /// 不挂在那里，路径挡不住；属性是文件系统层给的，谁的占位符都带。
    /// </summary>
    public static bool IsPlaceholder(FileAttributes attributes)
        => IsPlaceholder(unchecked((uint)attributes));

    /// <summary>同上，接原生属性位（MFT / NtQuery / BY_HANDLE_FILE_INFORMATION 拿到的是 uint）。</summary>
    public static bool IsPlaceholder(uint attributes)
        => (attributes & AttrPinned) == 0
           && ((attributes & AttrOffline) != 0
               || (attributes & AttrRecallOnOpen) != 0
               || (attributes & AttrRecallOnDataAccess) != 0);

    /// <summary>枚举卷上的用户 profile，返回每个 profile 下的 OneDrive / CrossDevice 路径。</summary>
    public static IReadOnlyList<string> Detect(string volumeRoot)
    {
        var result = new List<string>();

        var usersDir = Path.Combine(volumeRoot.TrimEnd('\\'), "Users");
        if (!Directory.Exists(usersDir))
            return result;

        foreach (var dir in Directory.EnumerateDirectories(usersDir))
        {
            var name = Path.GetFileName(dir);
            if (SpecialProfiles.Contains(name))
                continue;

            result.Add(Path.Combine(dir, "OneDrive"));
            result.Add(Path.Combine(dir, "CrossDevice"));
        }

        return result;
    }
}
