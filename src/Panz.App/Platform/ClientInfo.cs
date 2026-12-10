using System.Text.Json;
using Panz.Core;
using Panz.Core.Diagnostics;

namespace Panz.App.Platform;

/// <summary>
/// 把「这个客户端在哪、什么版本」写进数据目录（<see cref="AppPaths.ClientInfoFile"/>），
/// 给外部工具读 —— CLI 判断客户端能不能用某个规则库、排查时确认到底是哪个 exe 在跑。
///
/// **为什么写路径而不只写版本号**：客户端只在启动时能写这个文件。用户升级了 exe 却还没启动过，
/// 文件里的版本号就是旧的，读的人会误判「客户端太旧」。写路径、让读的人去读那个 exe 的
/// 文件版本，才不受「最后一次写盘是什么时候」影响。版本号还留一份，只为路径失效时能说清
/// 「记录的是哪个版本」，不拿来当判据。
///
/// **为什么写数据目录而不是安装目录**：免安装版没有注册表项，数据目录是唯一稳定的落点；
/// 而且它跟着 <c>--data-dir</c> 走，换目录测试时不会读到正式目录那份。
///
/// 写失败**不阻塞启动**：这个文件只服务于外部工具，丢了不影响客户端自己。
/// </summary>
internal static class ClientInfo
{
    private const string Tag = "client-info";

    /// <summary>启动时调用一次。内容与现有文件一致就跳过，不反复改 mtime。</summary>
    public static void Write()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                ErrorLog.Note(Tag, "拿不到自身 exe 路径（ProcessPath 为空），跳过 client.json");
                return;
            }

            var version = UpdateChecker.CurrentVersion;
            if (IsCurrent(exe, version))
                return;

            var path = AppPaths.ClientInfoFile;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path,
                "{\"exe\":" + Quote(exe)
                + ",\"version\":" + Quote(version)
                + ",\"writtenAt\":" + Quote(DateTimeOffset.Now.ToString("O"))
                + "}\n");

            ErrorLog.Note(Tag, $"client.json 已更新：{exe} v{version}");
        }
        catch (Exception ex)
        {
            // 只读盘、权限不足、目录被占 —— 都不该挡住启动
            ErrorLog.Note(Tag, $"写 client.json 失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 已有文件就是当前这份就不重写。每次启动都改 mtime 会让「上次用客户端是什么时候」失真，
    /// 而路径和版本都没变时重写没有任何信息量。
    /// </summary>
    private static bool IsCurrent(string exe, string version)
    {
        var path = AppPaths.ClientInfoFile;
        if (!File.Exists(path))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;

            return root.TryGetProperty("exe", out var e) && e.ValueKind == JsonValueKind.String
                && string.Equals(e.GetString(), exe, StringComparison.OrdinalIgnoreCase)
                && root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String
                && string.Equals(v.GetString(), version, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            // 文件坏了直接重写，不报错：它不是凭据，谁都能改，也没有「坏了要用旧的」这种需求
            return false;
        }
    }

    /// <summary>够用的 JSON 字符串转义。路径里只可能出现反斜杠，顺手处理引号。</summary>
    private static string Quote(string s)
        => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
