using System.Diagnostics;
using Microsoft.Win32;
using Panz.Core;

namespace Panz.Cli.License;

/// <summary>版本闸读到的客户端：exe 路径、FileVersion、来自哪一级。</summary>
internal sealed record ClientExeInfo(string ExePath, string Version, string Source);

/// <summary>
/// 客户端版本闸：对 <c>Panz.exe</c> 的 FileVersion，用来跟规则清单的 <c>minClient</c> 比。
///
/// 读取链四级（顺序固定，<c>--panz-exe</c> 显式给了就只认它）：
///   1. <c>--panz-exe &lt;path&gt;</c>
///   2. 数据根 <c>client.json</c>（客户端启动时写的 <c>{"exe","version"}</c>）
///   3. 注册表卸载项 <c>InstallLocation</c>
///   4. 默认安装路径 <c>%LOCALAPPDATA%\Programs\Winshir\Panz\Panz.exe</c>
/// 四级都读不到，或文件在但 FileVersion 读不出来 → 报错，**不猜版本**。
/// </summary>
internal static class ClientVersionGate
{
    public const string UninstallKey =
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{DF32155F-A264-4A28-8705-2EB278BC6B30}_is1";

    public const string DefaultInstallDirName = "Panz";
    public const string DefaultExeName = "Panz.exe";

    public static string DefaultExePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Winshir", DefaultInstallDirName, DefaultExeName);

    /// <summary>生产读取：注册表与文件版本走系统 API。</summary>
    public static (ClientExeInfo? Info, string? Error) Resolve(string? explicitExe)
        => Resolve(explicitExe, AppPaths.Root, ReadInstallLocationFromRegistry, TryReadFileVersion, DefaultExePath);

    /// <summary>
    /// 可注入版本的读取链（单测用）。
    /// <paramref name="registryLookup"/> 返回 InstallLocation（null/空 = 没有登记）。
    /// </summary>
    public static (ClientExeInfo? Info, string? Error) Resolve(
        string? explicitExe,
        string dataRoot,
        Func<string?> registryLookup,
        Func<string, string?> readFileVersion,
        string defaultExePath)
    {
        var attempts = new List<string>();

        // 1) 显式指定：给了就只认它，读不到直接报错，不往下溜
        if (!string.IsNullOrWhiteSpace(explicitExe))
        {
            var path = SafeFullPath(explicitExe);
            if (path is null) return (null, $"--panz-exe 路径不合法：{explicitExe}");
            var v = readFileVersion(path);
            if (v is null)
                return (null, $"读取客户端版本失败：--panz-exe 指向的 exe 不存在或读不到 FileVersion（{path}）");
            return (new ClientExeInfo(path, v, "--panz-exe"), null);
        }

        // 2) 数据根 client.json
        var clientJson = Path.Combine(dataRoot, "client.json");
        if (File.Exists(clientJson))
        {
            var exe = ReadClientJsonExe(clientJson);
            if (!string.IsNullOrWhiteSpace(exe))
            {
                var path = SafeFullPath(exe);
                if (path is not null && readFileVersion(path) is { } v)
                    return (new ClientExeInfo(path, v, "client.json"), null);
                attempts.Add($"client.json → {exe} 读不到版本");
            }
            else
            {
                attempts.Add("client.json 里没有 exe");
            }
        }
        else
        {
            attempts.Add("没有 client.json");
        }

        // 3) 注册表 InstallLocation
        try
        {
            var dir = registryLookup();
            if (!string.IsNullOrWhiteSpace(dir))
            {
                var path = SafeFullPath(Path.Combine(dir!, DefaultExeName));
                if (path is not null && readFileVersion(path) is { } v)
                    return (new ClientExeInfo(path, v, "registry"), null);
                attempts.Add($"注册表 InstallLocation → {dir} 下读不到 {DefaultExeName}");
            }
            else
            {
                attempts.Add("注册表没有 InstallLocation");
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            attempts.Add("读注册表失败：" + ex.Message);
        }

        // 4) 默认路径
        {
            var path = SafeFullPath(defaultExePath);
            if (path is not null && readFileVersion(path) is { } v)
                return (new ClientExeInfo(path, v, "default"), null);
            attempts.Add($"默认路径读不到版本（{defaultExePath}）");
        }

        return (null, "读取客户端版本失败（不猜）：" + string.Join("；", attempts));
    }

    private static string? SafeFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>client.json 只取 exe 字段；读不到 / 坏了返回 null。</summary>
    private static string? ReadClientJsonExe(string path)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("exe", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.String
                ? e.GetString()
                : null;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ReadInstallLocationFromRegistry()
    {
        using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
        return key?.GetValue("InstallLocation") as string;
    }

    /// <summary>读 FileVersion，规范化成有内容的版本号字符串；读不到返回 null。</summary>
    public static string? TryReadFileVersion(string exePath)
    {
        try
        {
            if (!File.Exists(exePath)) return null;
            var info = FileVersionInfo.GetVersionInfo(exePath);
            var text = info.FileVersion?.Trim();
            if (string.IsNullOrEmpty(text)) return null;
            return TryParseVersion(text, out _) ? text : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>版本号解析：<c>0.1.0</c> / <c>0.1.0.0</c> / <c>0.1.0 (abc)</c> 取前面的数字段。</summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        // FileVersion 可能带 " (xxx)" 后缀，取第一段空白前的内容
        var space = s.IndexOfAny([' ', '\t', '(']);
        if (space > 0) s = s[..space];
        if (s.Length > 1 && (s[0] is 'v' or 'V') && char.IsDigit(s[1])) s = s[1..];

        var parts = s.Split('.');
        if (parts.Length is < 1 or > 4) return false;
        var nums = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 0)
                return false;
            nums[i] = n;
        }
        version = new Version(nums[0], nums[1], nums[2], nums[3]);
        return true;
    }

    /// <summary>客户端版本是否满足 minClient（<c>client &gt;= minClient</c>）。解析不了按不满足处理。</summary>
    public static bool IsBelow(string clientVersion, string minClient, out string? error)
    {
        error = null;
        if (!TryParseVersion(clientVersion, out var c))
        {
            error = $"客户端版本号格式不对：{clientVersion}";
            return false;
        }
        if (!TryParseVersion(minClient, out var m))
        {
            error = $"规则清单的 minClient 格式不对：{minClient}";
            return false;
        }
        return c < m;
    }
}
