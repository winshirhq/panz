using System.Text;
using System.Text.Json;

namespace Panz.Core.Evidence;

/// <summary>
/// 证据文件的位置、版本与缓存判定。**移植 <c>diskwatch/lib/Dw.Evidence.ps1</c> 的
/// <c>Get-DwEvidenceDir</c> / <c>Read-DwEvidenceCache</c> / <c>Write-DwEvidenceCache</c>。</summary>
/// <remarks>
/// 证据是**机器级**的，不是卷级：卸载表 / AppX / 开始菜单描述的是「这台机器装了什么」，
/// 装在 D 盘的程序照样在这台机器的卸载表里。所以目录固定一份，绝不按卷各存一套 ——
/// 两份内容一旦不一致，同一个应用会拿到两个显示名，推出来的规则跟着分叉
/// （2026-10-23 扫 D 盘时实测过：vol_D\evidence 三个文件与 evidence 逐字节都不同）。
/// </remarks>
public static class EvidenceFiles
{
    /// <summary>字段形状变了就 +1，旧缓存自动失效。与 PS 版对齐（v2 起含 shortcuts）。</summary>
    public const int Version = 2;

    /// <summary>缓存有效期（天）。过期重采，避免拿几周前的卸载项去判今天的目录。</summary>
    public const int TtlDays = 7;

    public const string UninstallName = "uninstall.json";
    public const string AppxName = "appx.json";
    public const string ShortcutsName = "shortcuts.json";

    /// <summary>
    /// 桌面端固定放在 <c>%LOCALAPPDATA%\Winshir\Panz\evidence\</c>。PS 版是
    /// <c>data\evidence\</c>（<c>DataDir</c> 的上一级），两边都遵循「机器级只有一份」。
    /// </summary>
    public static string DefaultDirectory => AppPaths.Evidence;

    public static string UninstallPath(string dir) => Path.Combine(dir, UninstallName);
    public static string AppxPath(string dir) => Path.Combine(dir, AppxName);
    public static string ShortcutsPath(string dir) => Path.Combine(dir, ShortcutsName);

    /// <summary>
    /// 缓存还能不能用。三个条件缺一不可：版本一致、机器一致、用户一致；再加有效期。
    ///
    /// 为什么校验机器和用户名：证据是**本机本用户**的视角（HKCU 卸载项、当前用户的
    /// AppX 包、当前用户的开始菜单）。把别的机器的 evidence 拷过来会凭空多出一堆
    /// 本机不存在的应用名。
    /// </summary>
    public static bool IsFresh(string path, out string why, int ttlDays = TtlDays)
    {
        why = string.Empty;

        if (!File.Exists(path))
        {
            why = "missing";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;

            if (!root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number
                || v.GetInt32() != Version)
            {
                why = "version";
                return false;
            }

            if (!root.TryGetProperty("machine", out var m) || m.ValueKind != JsonValueKind.String
                || !string.Equals(m.GetString(), Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            {
                why = "machine";
                return false;
            }

            if (!root.TryGetProperty("user", out var u) || u.ValueKind != JsonValueKind.String
                || !string.Equals(u.GetString(), Environment.UserName, StringComparison.OrdinalIgnoreCase))
            {
                why = "user";
                return false;
            }

            if (!root.TryGetProperty("generatedAt", out var g) || g.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(g.GetString(), out var at))
            {
                why = "generatedAt";
                return false;
            }

            if ((DateTimeOffset.Now - at).TotalDays > ttlDays)
            {
                why = "expired";
                return false;
            }

            return true;
        }
        catch
        {
            why = "unreadable";
            return false;
        }
    }

    /// <summary>写一份证据文件：UTF-8 **无 BOM**、缩进两个空格（跟 PS 版 <c>ConvertTo-Json</c> 一个观感）。</summary>
    public static void Write(string path, string json)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // 先写临时文件再替换：中途崩掉不会留下半截 JSON，下次读缓存直接判定 unreadable 重采。
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// 写一份证据文件的壳：<c>v / generatedAt / machine / user / elapsedMs / stats / items</c>。
    /// <paramref name="statsJson"/> 和 <paramref name="itemsJson"/> 已经是拼好的 JSON 片段。
    /// </summary>
    public static string Compose(long elapsedMs, string statsJson, string itemsJson)
        => new StringBuilder(64 * 1024)
            .Append("{\n  \"v\": ").Append(Version)
            .Append(",\n  \"generatedAt\": \"").Append(DateTimeOffset.Now.ToString("o")).Append('"')
            .Append(",\n  \"machine\": \"").Append(Escape(Environment.MachineName)).Append('"')
            .Append(",\n  \"user\": \"").Append(Escape(Environment.UserName)).Append('"')
            .Append(",\n  \"elapsedMs\": ").Append(elapsedMs)
            .Append(",\n  \"stats\": ").Append(statsJson)
            .Append(",\n  \"items\": ").Append(itemsJson)
            .Append("\n}\n")
            .ToString();

    /// <summary>JSON 字符串转义。只处理必然会出现的那些（引号、反斜杠、控制字符）。</summary>
    public static string Escape(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var need = false;
        foreach (var ch in value)
        {
            if (ch is '"' or '\\' || ch < 0x20)
            {
                need = true;
                break;
            }
        }

        if (!need)
            return value;

        var sb = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20)
                        sb.Append("\\u").Append(((int)ch).ToString("x4"));
                    else
                        sb.Append(ch);
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>把 <c>名字=值</c> 拼成 JSON 对象，值全部当字符串处理（统计字段都是计数，这里不用）。</summary>
    public static string Kv(params (string Key, string Value)[] pairs)
    {
        var sb = new StringBuilder();
        sb.Append('{');
        for (var i = 0; i < pairs.Length; i++)
        {
            if (i > 0)
                sb.Append(", ");
            sb.Append('"').Append(Escape(pairs[i].Key)).Append("\": \"").Append(Escape(pairs[i].Value)).Append('"');
        }

        return sb.Append('}').ToString();
    }
}
