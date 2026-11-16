using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Panz.Core.Evidence;

public sealed record ShortcutItem(
    string Name,
    string AltName,
    string Target,
    string WorkDir,
    string LnkPath,
    string Scope);

public sealed record ShortcutResult(
    IReadOnlyList<ShortcutItem> Items,
    int Scanned,
    int NoTarget,
    int Noise,
    int System,
    int Bad);

/// <summary>
/// 开始菜单 / 任务栏的 .lnk 采集。**移植 <c>Dw.Evidence.ps1</c> 的
/// <c>Get-DwShortcuts</c> / <c>ConvertFrom-DwLnk</c> / <c>Get-DwLnkDisplayName</c>。
///
/// 这是命名铁律里**优先级最高**的一档证据：用户嘴里叫的就是开始菜单里那个名字。
/// </summary>
public static partial class ShortcutReader
{
    /// <summary>名字里不该被当成应用名的形态：卸载 / 设置 / 更新 / 帮助 / 文档入口。</summary>
    private const string NoiseHeadRx =
        @"^(uninstall|uninst|卸载|remove|modify|repair|修复|更新|升级|设置|配置|help|帮助|readme|read me|release notes|documentation|sample|samples?)";

    private const string NoiseTailRx =
        @"(\s(settings?|preferences?|config|help|docs?|documentation|tools?))$";

    private const uint HasIdList = 0x1;
    private const uint HasLinkInfo = 0x2;
    private const uint HasName = 0x4;
    private const uint HasRelativePath = 0x8;
    private const uint HasWorkingDir = 0x10;
    private const uint IsUnicodeFlag = 0x80;

    public static ShortcutResult Collect(bool includeTaskbar = true)
    {
        // 桌面快捷方式也算命名来源：用户平时认的就是桌面/开始菜单上那个名字。
        // 只用来取名，不用来归属（归属仍然看 Target）。
        var roots = new List<(string Path, string Scope)>
        {
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"), "machine"),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "desktop-machine"),
            (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "desktop-user"),
        };

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData))
        {
            roots.Add((Path.Combine(appData, @"Microsoft\Windows\Start Menu\Programs"), "user"));
            if (includeTaskbar)
            {
                roots.Add((Path.Combine(appData,
                    @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"), "taskbar"));
            }
        }

        var items = new List<ShortcutItem>();
        int scanned = 0, noTarget = 0, noise = 0, system = 0, bad = 0;

        foreach (var root in roots)
        {
            if (!Directory.Exists(root.Path))
                continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root.Path, "*.lnk", SearchOption.AllDirectories);
            }
            catch
            {
                continue;
            }

            // EnumerateFiles 是惰性的：遍历中途遇到无权限目录会抛，必须自己 try
            using var enumerator = files.GetEnumerator();
            while (true)
            {
                string file;
                try
                {
                    if (!enumerator.MoveNext())
                        break;
                    file = enumerator.Current;
                }
                catch
                {
                    break;
                }

                scanned++;

                var parsed = ParseLnk(file);
                if (parsed.Error.Length > 0)
                {
                    bad++;
                    continue;
                }

                var target = parsed.Target.Trim();
                if (target.Length == 0)
                {
                    noTarget++;
                    continue;
                }

                if (!Regex.IsMatch(target, @"\.(exe|bat|cmd|com)$", RegexOptions.IgnoreCase))
                {
                    noTarget++;
                    continue;
                }

                // Target 落在 C:\Windows 下的一律丢弃：cmd / powershell / msiexec 这些是系统工具的
                // 跳板，保留会把「Windows 系统组件」拆成十几个假应用
                if (Regex.IsMatch(target, @"^[a-z]:\\windows(\\|$)", RegexOptions.IgnoreCase))
                {
                    system++;
                    continue;
                }

                var name = DisplayNameOf(Path.GetFileName(file));
                if (name.Length == 0)
                {
                    noTarget++;
                    continue;
                }

                if (NoiseHead().IsMatch(name) || NoiseTail().IsMatch(name))
                {
                    noise++;
                    continue;
                }

                var alt = Regex.Replace(parsed.Name.Trim(), @"\s+", " ");
                if (string.Equals(alt, name, StringComparison.Ordinal))
                    alt = string.Empty;

                items.Add(new ShortcutItem(name, alt, target, parsed.WorkDir.Trim(), file, root.Scope));
            }
        }

        return new ShortcutResult(items, scanned, noTarget, noise, system, bad);
    }

    /// <summary>
    /// 快捷方式名的规范化。**必须用文件名**，不能用 lnk 内部的 NAME_STRING：
    /// 实测两者经常不是一回事 —— OneDrive 的 NAME_STRING 是一句描述
    /// 「无论身在何处，都能通过任何设备随时获取重要文件。」，Process Lasso 是
    /// 「启动 Process Lasso 图形用户界面」。用户嘴里叫的是文件名。
    /// 只剥两种安装器套话：<c>Shortcut to XXX</c>、<c>XXX - 快捷方式 / Shortcut</c>。
    /// </summary>
    public static string DisplayNameOf(string fileName)
    {
        var n = Path.GetFileNameWithoutExtension(fileName);
        n = Regex.Replace(n, @"^shortcut to\s+", string.Empty, RegexOptions.IgnoreCase);
        n = Regex.Replace(n, @"\s*[-—]\s*(快捷方式|shortcut)$", string.Empty, RegexOptions.IgnoreCase);
        n = Regex.Replace(n, @"\s+", " ");
        return n.Trim();
    }

    public readonly record struct LnkParse(string Target, string WorkDir, string Name, string Error);

    /// <summary>解析单个 .lnk，取 Target / WorkDir / NAME_STRING。失败返回空 Target，本方法不抛。</summary>
    public static LnkParse ParseLnk(string path)
    {
        byte[] b;
        try
        {
            b = File.ReadAllBytes(path);
        }
        catch
        {
            return new LnkParse(string.Empty, string.Empty, string.Empty, "read");
        }

        if (b.Length < 76)
            return new LnkParse(string.Empty, string.Empty, string.Empty, "short");
        if (BitConverter.ToUInt32(b, 0) != 0x4C)
            return new LnkParse(string.Empty, string.Empty, string.Empty, "header");

        var flags = BitConverter.ToUInt32(b, 20);
        var p = 76;
        var target = string.Empty;

        if ((flags & HasIdList) != 0)
        {
            if (p + 2 > b.Length)
                return new LnkParse(string.Empty, string.Empty, string.Empty, "idl");
            p += 2 + BitConverter.ToUInt16(b, p);
        }

        if ((flags & HasLinkInfo) != 0)
        {
            if (p + 28 > b.Length)
                return new LnkParse(string.Empty, string.Empty, string.Empty, "linkinfo");

            var liSize = (int)BitConverter.ToUInt32(b, p);
            var liFlags = BitConverter.ToUInt32(b, p + 8);

            // VolumeIDAndLocalBasePath：本地路径是 ANSI（CP_ACP），一条 null 结尾
            if ((liFlags & 0x1) != 0)
            {
                var lbp = p + (int)BitConverter.ToUInt32(b, p + 16);
                if (lbp > 0 && lbp < b.Length)
                {
                    var end = lbp;
                    while (end < b.Length && b[end] != 0)
                        end++;
                    if (end > lbp)
                        target = Ansi(b, lbp, end - lbp);
                }
            }

            if (liSize > 0 && p + liSize <= b.Length)
                p += liSize;
        }

        // IsUnicode 为 0 时 StringData 是 ANSI。Win7 之后实际不会出现，
        // 但解析器要能容忍，否则一个旧 lnk 会把后面所有字符串读成乱码。
        var unicode = (flags & IsUnicodeFlag) != 0;

        var name = string.Empty;
        var workDir = string.Empty;

        if ((flags & HasName) != 0)
        {
            var r = ReadString(b, p, unicode);
            name = r.Text;
            p = r.Next;
        }

        if ((flags & HasRelativePath) != 0)
        {
            var r = ReadString(b, p, unicode);
            p = r.Next;
        }

        if ((flags & HasWorkingDir) != 0)
        {
            var r = ReadString(b, p, unicode);
            workDir = r.Text;
        }

        return new LnkParse(target, workDir, name, string.Empty);
    }

    private static (string Text, int Next) ReadString(byte[] b, int offset, bool unicode)
    {
        if (offset + 2 > b.Length)
            return (string.Empty, offset);

        var n = (int)BitConverter.ToUInt16(b, offset);
        var o = offset + 2;
        if (n <= 0)
            return (string.Empty, o);

        var len = unicode ? n * 2 : n;
        if (o + len > b.Length)
            return (string.Empty, o);

        var text = unicode
            ? Encoding.Unicode.GetString(b, o, len)
            : Ansi(b, o, len);

        return (text, o + len);
    }

    /// <summary>
    /// 按系统 ANSI 代码页解码（中文机器是 936）。**不能用 <c>Encoding.Default</c>** ——
    /// .NET Core 里它是 UTF-8，中文路径会全成乱码；用 MultiByteToWideChar(CP_ACP)
    /// 也不依赖 CodePagesEncodingProvider（AOT 下少一个包）。
    /// </summary>
    private static string Ansi(byte[] buffer, int offset, int count)
    {
        if (count <= 0)
            return string.Empty;

        const uint cpAcp = 0;
        var slice = new byte[count];
        Array.Copy(buffer, offset, slice, 0, count);

        var chars = new char[count + 1];
        var written = MultiByteToWideChar(cpAcp, 0, slice, count, chars, chars.Length);
        return written > 0 ? new string(chars, 0, written) : string.Empty;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MultiByteToWideChar(
        uint codePage, uint dwFlags, byte[] lpMultiByteStr, int cbMultiByte,
        char[] lpWideCharStr, int cchWideChar);

    [GeneratedRegex(NoiseHeadRx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoiseHead();

    [GeneratedRegex(NoiseTailRx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoiseTail();

    public static string ToJson(IReadOnlyList<ShortcutItem> items)
    {
        var sb = new StringBuilder(items.Count * 256);
        sb.Append('[');
        for (var i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (i > 0)
                sb.Append(',');
            sb.Append("\n    {\"Name\": \"").Append(EvidenceFiles.Escape(it.Name))
              .Append("\", \"AltName\": \"").Append(EvidenceFiles.Escape(it.AltName))
              .Append("\", \"Target\": \"").Append(EvidenceFiles.Escape(it.Target))
              .Append("\", \"WorkDir\": \"").Append(EvidenceFiles.Escape(it.WorkDir))
              .Append("\", \"LnkPath\": \"").Append(EvidenceFiles.Escape(it.LnkPath))
              .Append("\", \"Scope\": \"").Append(EvidenceFiles.Escape(it.Scope))
              .Append("\"}");
        }

        return sb.Append("\n  ]").ToString();
    }

    public static string StatsJson(ShortcutResult r, bool includeTaskbar)
        => $"{{\"Scanned\": {r.Scanned}, \"Kept\": {r.Items.Count}, \"NoTarget\": {r.NoTarget}, "
           + $"\"Noise\": {r.Noise}, \"System\": {r.System}, \"Bad\": {r.Bad}, "
           + $"\"Scope\": \"{(includeTaskbar ? "startmenu+taskbar" : "startmenu")}\", "
           + $"\"IncludeTaskbar\": {(includeTaskbar ? "true" : "false")}}}";
}
