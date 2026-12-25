using System.Runtime.InteropServices;

namespace Panz.Core.Store;

/// <summary>
/// e_sqlite3.dll 的定位与预加载。三个宿主（App / Helper / panzcli）共用同一套：
/// 安装目录里只放**一份**旁挂的 <c>e_sqlite3.dll</c>（与 exe 同目录），不再各自把
/// 1.9 MB 原生库嵌进 exe 再解压。
///
/// 查找顺序（2026-12-25 共用方案）：
///   1. <b>可执行文件同目录</b> <c>e_sqlite3.dll</c> —— 安装后就是 <c>{app}\e_sqlite3.dll</c>，
///      portable zip 解压出来也在 exe 旁边；
///   2. 旧方案留下的 <c>&lt;数据根&gt;\native\e_sqlite3.dll</c> —— 只读兼容，**不再往里解压**。
/// 两处都没有就抛：早炸比晚炸好定位（错误里写清两个路径）。
///
/// 幂等：同进程重复调用只定位 / 加载一次；加载后的句柄不释放（模块必须常驻）。
/// </summary>
public static class SqliteNative
{
    private const string FileName = "e_sqlite3.dll";

    private static string? _path;
    private static IntPtr _handle;

    /// <summary>定位并加载 e_sqlite3.dll，返回实际加载路径。找不到或加载失败都抛。</summary>
    public static string EnsureLoaded()
    {
        if (_path is not null)
            return _path;

        var exeDir = ExeDirectory();
        var beside = Path.Combine(exeDir, FileName);
        var fallback = Path.Combine(AppPaths.Native, FileName);

        var target = File.Exists(beside) ? beside
                   : File.Exists(fallback) ? fallback
                   : throw new InvalidOperationException(
                       $"找不到 {FileName}：既不在程序同目录（{beside}），也不在数据根的 native 目录（{fallback}）。" +
                       "安装包 / 便携包应随 exe 带一份；被删或被安全软件隔离时请重新安装。");

        // 预加载：SQLitePCLRaw 内部 DllImport("e_sqlite3")，按名字解析；
        // 进程里已有同名模块时 Windows 直接返回这份，不会再走 PATH 搜索。
        _handle = NativeLibrary.Load(target);
        _path = target;
        return target;
    }

    /// <summary>
    /// 可执行文件所在目录。AOT 单文件下 <see cref="AppContext.BaseDirectory"/> 就是 exe 目录；
    /// 优先用 <see cref="Environment.ProcessPath"/> 取它，拿不到再退回 BaseDirectory。
    /// </summary>
    private static string ExeDirectory()
    {
        var exe = Environment.ProcessPath;
        var dir = string.IsNullOrEmpty(exe) ? null : Path.GetDirectoryName(exe);
        return string.IsNullOrEmpty(dir) ? AppContext.BaseDirectory : dir;
    }
}
