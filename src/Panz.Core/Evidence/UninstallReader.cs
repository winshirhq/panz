using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Panz.Core.Evidence;

/// <summary>一条卸载项证据。<c>Component=true</c> 的只能用来查名字，不能建规则。</summary>
public sealed record UninstallItem(
    string DisplayName,
    string Publisher,
    bool Component,
    string DisplayVersion,
    string InstallLocation,
    string IconDir,
    long EstimatedSizeKb,
    string UninstallString,
    bool Locatable,
    string Hive,
    string View,
    string Key);

public sealed record UninstallResult(
    IReadOnlyList<UninstallItem> Items,
    int Scanned,
    int Denied,
    IReadOnlyList<(string Reason, int Count)> Dropped);

/// <summary>
/// 注册表卸载项采集。**移植 <c>Dw.Evidence.ps1</c> 的 <c>Get-DwUninstallEntries</c> 及其
/// <c>Resolve-DwInstallDir</c> / <c>Resolve-DwIconDir</c> / <c>Get-DwUninstallKind</c>。
/// 只读注册表，不写任何键。
/// </summary>
public static partial class UninstallReader
{
    // ---- 与 PS 版逐字一致的过滤正则（改之前先看 PS 里的实测依据）----

    /// <summary>运行库 / 编解码包 / 驱动包 / 语言包：存在，但建成 app 会违反「组件不拆」。</summary>
    private const string RuntimeNameRx =
        @"(redistributable|runtime|vcredist|visual c\+\+ \d{4}|\.net (framework|runtime|desktop runtime)|directx|webview2|windows sdk|driver package|shared component|language pack|语言包|本地体验包|运行库)";

    private const string UpdateNameRx =
        @"(^|\s)(update for|hotfix for|security update|累积更新|更新程序|service pack|update rollup)|KB\d{6,7}";

    private const string MsixComponentRx =
        @"(app installer|vclibs|ui\.xaml|windowsappruntime|microsoft\.windowsappruntime)";

    /// <summary>不指向真实安装目录的 DisplayIcon 位置（MSI 缓存与系统目录）。</summary>
    private const string BadIconDirRx =
        @"^[a-z]:\\(windows\\(installer|system32|syswow64)|programdata\\package cache)";

    private const string ContainerRootRx =
        @"^[a-z]:\\(program files( \(x86\))?|programdata|windows|users|windowsapps)$";

    private const string TailGuidRx = @"\\\{[0-9A-Fa-f\-]{36}\}$";
    private const string TailVersionRx = @"\\\d+(\.\d+)+\s*$";
    private const string TailNumberRx = @"\\\d{3,}$";

    public const int MaxItems = 5000;

    private static readonly Dictionary<string, int> DropCounts = new(StringComparer.Ordinal);

    /// <summary>
    /// 枚举 HKLM/HKCU × 64/32 位视图，外加 HKCU 的 WOW6432Node。
    ///
    /// **必须显式指定 RegistryView**：64 位进程默认只看 64 位视图，纯 32 位安装的程序
    /// 会整批漏掉（实测 WOW6432Node 下有独立条目）。
    /// </summary>
    public static UninstallResult Collect()
    {
        DropCounts.Clear();

        var items = new List<UninstallItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var scanned = 0;
        var denied = 0;

        const string subPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

        var targets = new List<(RegistryHive Hive, RegistryView View, string Path, string HiveName, string ViewName)>
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64, subPath, "LocalMachine", "Registry64"),
            (RegistryHive.LocalMachine, RegistryView.Registry32, subPath, "LocalMachine", "Registry32"),
            (RegistryHive.CurrentUser, RegistryView.Registry64, subPath, "CurrentUser", "Registry64"),
            (RegistryHive.CurrentUser, RegistryView.Registry32, subPath, "CurrentUser", "Registry32"),

            // HKCU 的 WOW6432Node 不是独立视图，得手拼路径（历史遗留，成本近零）
            (RegistryHive.CurrentUser, RegistryView.Registry64,
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", "CurrentUser", "Registry64"),
        };

        foreach (var t in targets)
        {
            if (scanned >= MaxItems)
                break;

            RegistryKey? baseKey = null;
            RegistryKey? root = null;
            try
            {
                baseKey = RegistryKey.OpenBaseKey(t.Hive, t.View);
                root = baseKey.OpenSubKey(t.Path);
                if (root is null)
                    continue;

                foreach (var keyName in root.GetSubKeyNames())
                {
                    if (scanned >= MaxItems)
                        break;
                    scanned++;

                    RegistryKey? sub = null;
                    try
                    {
                        sub = root.OpenSubKey(keyName);
                        if (sub is null)
                            continue;

                        var displayName = Str(sub, "DisplayName");
                        var parentKey = Str(sub, "ParentKeyName");
                        var releaseType = Str(sub, "ReleaseType");
                        var sysComp = Int(sub, "SystemComponent");
                        var winInst = Int(sub, "WindowsInstaller");

                        var kind = Kind(displayName, parentKey, releaseType, sysComp, winInst);
                        if (kind.StartsWith("drop:", StringComparison.Ordinal))
                        {
                            var reason = kind[5..];
                            DropCounts[reason] = DropCounts.TryGetValue(reason, out var c) ? c + 1 : 1;
                            continue;
                        }

                        var iconDir = ResolveIconDir(Str(sub, "DisplayIcon"));
                        var installLoc = ResolveInstallDir(Str(sub, "InstallLocation"));
                        if (installLoc.Length == 0)
                            installLoc = iconDir;

                        var dedupe = displayName.ToLowerInvariant() + "|" + installLoc.ToLowerInvariant();
                        if (!seen.Add(dedupe))
                            continue;

                        items.Add(new UninstallItem(
                            displayName.Trim(),
                            Str(sub, "Publisher").Trim(),
                            kind == "component",
                            Str(sub, "DisplayVersion").Trim(),
                            installLoc,
                            iconDir,
                            Long(sub, "EstimatedSize"),
                            Str(sub, "UninstallString").Trim(),
                            installLoc.Length > 0 || iconDir.Length > 0,
                            t.HiveName,
                            t.ViewName,
                            keyName));
                    }
                    catch
                    {
                        // 单个键取不到值不能中断整轮：权限 / 损坏项很常见
                        denied++;
                    }
                    finally
                    {
                        sub?.Dispose();
                    }
                }
            }
            catch
            {
                denied++;
            }
            finally
            {
                root?.Dispose();
                baseKey?.Dispose();
            }
        }

        var apps = items.Count(i => !i.Component);
        var components = items.Count - apps;
        return new UninstallResult(items, scanned, denied,
            DropCounts.Select(kv => (kv.Key, kv.Value)).OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList());
    }

    /// <summary>
    /// 判一条卸载项的处置：<c>app</c> / <c>component</c> / <c>drop:原因</c>。
    ///
    /// SystemComponent=1 的条目大多是驱动/组件，直接丢会让「NVIDIA 图形驱动程序」这类
    /// 整批消失；但它们又绝不能建成 app。所以保留证据、打 Component 标记，
    /// 由 derive 决定怎么用（只有 Component=false 的能建规则）。
    /// </summary>
    private static string Kind(string displayName, string parentKey, string releaseType,
        int systemComponent, int windowsInstaller)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            return "drop:no-displayname";

        if (Rx(ReleaseTypeRx(), releaseType))
            return "drop:release-type";

        if (Rx(UpdateNameRxCompiled(), displayName))
            return "drop:is-update";

        if (windowsInstaller == 1 && Rx(MsixComponentRxCompiled(), displayName))
            return "drop:msix-component";

        if (systemComponent == 1)
            return "component";

        if (!string.IsNullOrWhiteSpace(parentKey))
            return "component";

        if (Rx(RuntimeNameRxCompiled(), displayName))
            return "component";

        return "app";
    }

    /// <summary>
    /// 把 DisplayIcon 解析成「安装目录」。
    ///
    /// 卸载项写 InstallLocation 的只有一部分，DisplayIcon 往往指向
    /// <c>&lt;安装目录&gt;\app.exe</c> 或带 <c>,0</c> 索引的图标，是第二好的定位证据。
    /// **结果是证据不是结论**：<c>C:\Windows\Installer</c> 下的是 MSI 缓存，必须排除。
    /// </summary>
    public static string ResolveIconDir(string displayIcon)
    {
        if (string.IsNullOrWhiteSpace(displayIcon))
            return string.Empty;

        var v = displayIcon.Trim().Trim('"');
        v = Regex.Replace(v, @",\s*-?\d+\s*$", string.Empty);   // 去图标索引后缀：path,0 / path,-1
        v = v.Trim().Trim('"');
        v = ExpandRegPath(v);
        if (string.IsNullOrWhiteSpace(v))
            return string.Empty;

        try
        {
            if (File.Exists(v))
                v = Path.GetDirectoryName(v) ?? string.Empty;
        }
        catch
        {
            // 路径非法就按原样继续，后面还有形态校验
        }

        v = v.TrimEnd('\\');
        if (!Regex.IsMatch(v, @"^[A-Za-z]:\\"))                  // 只要「盘符:\...」形态
            return string.Empty;
        if (Rx(BadIconDirRxCompiled(), v))
            return string.Empty;
        if (Regex.IsMatch(v, TailGuidRx))
            return string.Empty;
        return v;
    }

    /// <summary>
    /// 把 InstallLocation 规整成「真正的安装目录」。实测三类脏值：
    /// <list type="bullet">
    /// <item>指向 exe（NZXT CAM 的 InstallLocation = <c>...\NZXT CAM.exe</c>）</item>
    /// <item>指向驱动安装器缓存（NVIDIA 的 <c>...\NVIDIA Corporation\Installer2\Display.Driver.{GUID}</c>）</item>
    /// <item>尾部挂一个版本号 / GUID 目录（<c>...\FlyPYInput\423.603</c>）</item>
    /// </list>
    /// 不规整的话，规则会写到 exe 上或者写进缓存目录，等于没写。
    /// **剥到最后不能剩下 Program Files 这类容器根**：那会把整片目录卷进一个应用。
    /// </summary>
    public static string ResolveInstallDir(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var v = value.Trim().Trim('"');
        v = ExpandRegPath(v);
        if (string.IsNullOrWhiteSpace(v))
            return string.Empty;

        try
        {
            if (File.Exists(v))
                v = Path.GetDirectoryName(v) ?? string.Empty;
        }
        catch
        {
            // 同上
        }

        v = v.TrimEnd('\\');
        if (!Regex.IsMatch(v, @"^[A-Za-z]:\\"))
            return string.Empty;
        if (Rx(BadIconDirRxCompiled(), v))
            return string.Empty;

        // 驱动安装器缓存：截到产品根（NVIDIA Corporation\Installer2\... → NVIDIA Corporation）
        var idx = v.IndexOf(@"\Installer2\", StringComparison.OrdinalIgnoreCase);
        if (idx > 0)
            v = v[..idx];

        // 尾部的 GUID / 纯版本号目录逐层剥掉
        for (var guard = 0; guard < 4; guard++)
        {
            if (Regex.IsMatch(v, TailGuidRx) || Regex.IsMatch(v, TailVersionRx) || Regex.IsMatch(v, TailNumberRx))
                v = (Path.GetDirectoryName(v) ?? string.Empty).TrimEnd('\\');
            else
                break;
        }

        if (Rx(ContainerRootRxCompiled(), v))
            return string.Empty;

        return v;
    }

    /// <summary>
    /// 展开环境变量。32 位视图下 <c>%ProgramFiles%</c> 会展开成 64 位路径，
    /// 所以先手工替换这几个带括号/容易错的。
    /// </summary>
    public static string ExpandRegPath(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var v = Regex.Replace(value, @"%ProgramFiles\(x86\)%",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), RegexOptions.IgnoreCase);
        v = Regex.Replace(v, @"%ProgramFiles%",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), RegexOptions.IgnoreCase);
        v = Regex.Replace(v, @"%CommonProgramFiles%",
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), RegexOptions.IgnoreCase);
        v = Regex.Replace(v, @"%SystemRoot%",
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), RegexOptions.IgnoreCase);
        v = Regex.Replace(v, @"%ProgramData%",
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), RegexOptions.IgnoreCase);
        v = Regex.Replace(v, @"%LOCALAPPDATA%",
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), RegexOptions.IgnoreCase);
        v = Regex.Replace(v, @"%APPDATA%",
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), RegexOptions.IgnoreCase);

        try
        {
            return Environment.ExpandEnvironmentVariables(v);
        }
        catch
        {
            return v;
        }
    }

    // ---- 正则缓存 ----

    private static bool Rx(Regex rx, string s) => rx.IsMatch(s);

    [GeneratedRegex(RuntimeNameRx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RuntimeNameRxCompiled();

    [GeneratedRegex(UpdateNameRx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UpdateNameRxCompiled();

    [GeneratedRegex(MsixComponentRx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MsixComponentRxCompiled();

    [GeneratedRegex(BadIconDirRx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BadIconDirRxCompiled();

    [GeneratedRegex(ContainerRootRx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContainerRootRxCompiled();

    [GeneratedRegex(@"^(update|hotfix|security update|servicepack|update rollup)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseTypeRx();

    // ---- 注册表值读取（类型不确定时一律转字符串，别让一条坏值中断整轮）----

    private static string Str(RegistryKey key, string name)
    {
        try
        {
            var value = key.GetValue(name);
            return value switch
            {
                null => string.Empty,
                string s => s,
                string[] arr => string.Join(' ', arr),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
            };
        }
        catch
        {
            return string.Empty;
        }
    }

    private static int Int(RegistryKey key, string name)
    {
        try
        {
            var value = key.GetValue(name);
            return value is null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    private static long Long(RegistryKey key, string name)
    {
        try
        {
            var value = key.GetValue(name);
            return value is null ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>把结果拼成 items 数组的 JSON 片段。</summary>
    public static string ToJson(IReadOnlyList<UninstallItem> items)
    {
        var sb = new StringBuilder(items.Count * 320);
        sb.Append('[');
        for (var i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (i > 0)
                sb.Append(',');
            sb.Append("\n    {\"DisplayName\": \"").Append(EvidenceFiles.Escape(it.DisplayName))
              .Append("\", \"Publisher\": \"").Append(EvidenceFiles.Escape(it.Publisher))
              .Append("\", \"Component\": ").Append(it.Component ? "true" : "false")
              .Append(", \"DisplayVersion\": \"").Append(EvidenceFiles.Escape(it.DisplayVersion))
              .Append("\", \"InstallLocation\": \"").Append(EvidenceFiles.Escape(it.InstallLocation))
              .Append("\", \"IconDir\": \"").Append(EvidenceFiles.Escape(it.IconDir))
              .Append("\", \"EstimatedSizeKB\": ").Append(it.EstimatedSizeKb)
              .Append(", \"UninstallString\": \"").Append(EvidenceFiles.Escape(it.UninstallString))
              .Append("\", \"Locatable\": ").Append(it.Locatable ? "true" : "false")
              .Append(", \"Hive\": \"").Append(EvidenceFiles.Escape(it.Hive))
              .Append("\", \"View\": \"").Append(EvidenceFiles.Escape(it.View))
              .Append("\", \"Key\": \"").Append(EvidenceFiles.Escape(it.Key))
              .Append("\"}");
        }

        return sb.Append("\n  ]").ToString();
    }

    /// <summary>stats 对象片段。</summary>
    public static string StatsJson(UninstallResult r)
    {
        var sb = new StringBuilder();
        sb.Append("{\"Scanned\": ").Append(r.Scanned)
          .Append(", \"Kept\": ").Append(r.Items.Count)
          .Append(", \"Apps\": ").Append(r.Items.Count(i => !i.Component))
          .Append(", \"Components\": ").Append(r.Items.Count(i => i.Component))
          .Append(", \"Denied\": ").Append(r.Denied)
          .Append(", \"Dropped\": {");

        for (var i = 0; i < r.Dropped.Count; i++)
        {
            if (i > 0)
                sb.Append(", ");
            sb.Append('"').Append(EvidenceFiles.Escape(r.Dropped[i].Reason)).Append("\": ").Append(r.Dropped[i].Count);
        }

        return sb.Append("}}").ToString();
    }
}
