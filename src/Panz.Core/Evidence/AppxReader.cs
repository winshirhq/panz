using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Panz.Core.Evidence;

public sealed record AppxItem(
    string Name,
    string FamilyName,
    string FullName,
    string DisplayName,
    string InstallLocation,
    bool IsSystem);

public sealed record AppxResult(IReadOnlyList<AppxItem> Items, int Frameworks, string Scope);

/// <summary>
/// AppX 包采集。
///
/// **和 PS 版不是同一条数据源**：PS 用 <c>Get-AppxPackage -AllUsers</c> + <c>Get-StartApps</c>
/// （Cmdlet / WinRT），桌面端在 AOT 下不引 WinRT，改读注册表仓库键
/// <c>HKCU\Software\Classes\Local Settings\...\AppModel\Repository\Packages</c>，
/// 显示名用 <c>SHLoadIndirectString</c> 把 <c>@{pkg?ms-resource://...}</c> 解析成本地化名字。
///
/// 两个已知差异（不是 bug，是数据源差异）：
/// <list type="bullet">
/// <item><c>Scope</c> 恒为 <c>current-user</c> —— 注册表仓库是每用户的，
///       <c>-AllUsers</c> 那份要有权限才拿得到，而采集证据不值得为此提权</item>
/// <item>显示名解析不出来的（少数包资源缺失）退回包名，PS 那边是退回 <c>Get-StartApps</c> 的名字</item>
/// </list>
/// </summary>
public static partial class AppxReader
{
    private const string RepositoryKey =
        @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    /// <summary>框架包：装了但它不是应用，建 app 会多出一堆 .NET Native / XAML 条目。</summary>
    private const string FrameworkRx = @"(vclibs|ui\.xaml|windowsappruntime|microsoft\.net\.native|netnative)";

    /// <summary>包全名：<c>Name_Version_Arch_ResourceId_PublisherId</c>。Name 段可能自带下划线，
    /// 所以用「版本号」做锚点，不按下划线切分（跟 PS 版同一个正则）。</summary>
    private const string FullNameRx =
        @"^(?<pkg>.+)_(?<ver>\d+(?:\.\d+){1,3})_(?<arch>[A-Za-z0-9]+)_(?<res>[^_]*)_(?<pub>[A-Za-z0-9]{13})$";

    public static AppxResult Collect()
    {
        // FamilyName → 选中的那条。同一个包会以多个 PackageFullName 存在（x64 / x86 / neutral
        // 拆分包），不去重就是同一应用出现两三次：文件大一倍，derive 那边 AppxByPkg 的
        // TryAdd 谁先谁后还取决于注册表枚举顺序（不确定）。
        var byFamily = new Dictionary<string, AppxItem>(StringComparer.OrdinalIgnoreCase);
        var frameworks = 0;

        RegistryKey? root = null;
        try
        {
            root = Registry.CurrentUser.OpenSubKey(RepositoryKey);
            if (root is null)
                return new AppxResult([], 0, "current-user");

            foreach (var fullName in root.GetSubKeyNames())
            {
                var m = FullNameRxCompiled().Match(fullName);
                if (!m.Success)
                    continue;

                var pkg = m.Groups["pkg"].Value;
                var pub = m.Groups["pub"].Value;

                if (FrameworkRxCompiled().IsMatch(pkg))
                {
                    frameworks++;
                    continue;
                }

                RegistryKey? sub = null;
                try
                {
                    sub = root.OpenSubKey(fullName);
                    if (sub is null)
                        continue;

                    var loc = (sub.GetValue("PackageRootFolder") as string ?? string.Empty).TrimEnd('\\');
                    var display = ResolveDisplayName(sub.GetValue("DisplayName") as string, pkg);

                    var item = new AppxItem(
                        pkg,
                        pkg + "_" + pub,                       // PackageFamilyName = Name_PublisherId
                        fullName,
                        display,
                        loc,
                        Regex.IsMatch(loc, @"^[a-z]:\\windows\\", RegexOptions.IgnoreCase));

                    // 同名多架构：取 InstallLocation 更长的那个（带架构后缀的真实目录），
                    // 平手再按 FullName 序 —— 保证同一台机器每次跑结果一致
                    if (!byFamily.TryGetValue(item.FamilyName, out var existing)
                        || item.InstallLocation.Length > existing.InstallLocation.Length
                        || (item.InstallLocation.Length == existing.InstallLocation.Length
                            && string.CompareOrdinal(item.FullName, existing.FullName) < 0))
                    {
                        byFamily[item.FamilyName] = item;
                    }
                }
                catch
                {
                    // 单个包取不到值不能中断整轮
                }
                finally
                {
                    sub?.Dispose();
                }
            }
        }
        catch
        {
            // 注册表仓库不可读（极少见）就交空表：证据缺失不能拖垮扫描
        }
        finally
        {
            root?.Dispose();
        }

        var items = byFamily.Values
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.FullName, StringComparer.Ordinal)
            .ToList();

        return new AppxResult(items, frameworks, "current-user");
    }

    /// <summary>
    /// 把注册表里的 <c>@{包名?ms-resource://...}</c> 解析成本地化显示名
    /// （「计算器」「照片」这类）。解析不出来退回包名 —— 包名里带产品名，够 derive 用。
    /// </summary>
    private static string ResolveDisplayName(string? raw, string pkg)
    {
        var value = (raw ?? string.Empty).Trim();
        if (value.Length == 0)
            return pkg;

        if (value.StartsWith("@{", StringComparison.Ordinal))
            value = LoadIndirectString(value) ?? string.Empty;

        if (value.Length == 0
            || value.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("@{", StringComparison.Ordinal))
        {
            return pkg;
        }

        return value.Trim();
    }

    private static string? LoadIndirectString(string source)
    {
        try
        {
            var buffer = new StringBuilder(512);
            var hr = SHLoadIndirectString(source, buffer, buffer.Capacity, IntPtr.Zero);
            return hr == 0 ? buffer.ToString() : null;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(
        string pszSource, StringBuilder pszOutBuf, int cchOutBuf, IntPtr ppvReserved);

    [GeneratedRegex(FullNameRx, RegexOptions.CultureInvariant)]
    private static partial Regex FullNameRxCompiled();

    [GeneratedRegex(FrameworkRx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FrameworkRxCompiled();

    public static string ToJson(IReadOnlyList<AppxItem> items)
    {
        var sb = new StringBuilder(items.Count * 256);
        sb.Append('[');
        for (var i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (i > 0)
                sb.Append(',');
            sb.Append("\n    {\"Name\": \"").Append(EvidenceFiles.Escape(it.Name))
              .Append("\", \"FamilyName\": \"").Append(EvidenceFiles.Escape(it.FamilyName))
              .Append("\", \"FullName\": \"").Append(EvidenceFiles.Escape(it.FullName))
              .Append("\", \"DisplayName\": \"").Append(EvidenceFiles.Escape(it.DisplayName))
              .Append("\", \"InstallLocation\": \"").Append(EvidenceFiles.Escape(it.InstallLocation))
              .Append("\", \"IsSystem\": ").Append(it.IsSystem ? "true" : "false")
              .Append('}');
        }

        return sb.Append("\n  ]").ToString();
    }

    public static string StatsJson(AppxResult r)
        => $"{{\"Scope\": \"{r.Scope}\", \"Kept\": {r.Items.Count}, \"Frameworks\": {r.Frameworks}}}";
}
