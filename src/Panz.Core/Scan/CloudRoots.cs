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
