using System.Reflection;

namespace Panz.App.Platform;

/// <summary>
/// 原生库的解压与预加载。
///
/// 为什么需要这一层：NativeAOT 的 exe 只有托管代码，原生 dll 得自己带。
/// <c>IncludeNativeLibrariesForSelfExtract</c> 只管 MSBuild 的 <c>NativeLibrary</c> 项，
/// **管不到 NuGet 包的 native asset**（SPIKE-RESULTS §4 实测），所以 e_sqlite3.dll
/// 走的是和 WebView2Loader 一样的路：EmbeddedResource 嵌进 exe，启动时解到用户目录再加载。
///
/// 落盘位置：<c>%LOCALAPPDATA%\Winshir\Panz\native\</c>。不写在 exe 同目录 ——
/// 安装到 Program Files 时那里没有写权限。
///
/// 幂等：同一个进程里重复调用只会解压一次、加载一次。加载后的句柄**不释放**，
/// 模块必须常驻，否则 SQLitePCLRaw 的后续调用会拿到已卸载的句柄。
/// </summary>
internal static class NativeLibs
{
    private const string SqliteResource = "native/e_sqlite3.dll";
    private const string SqliteFileName = "e_sqlite3.dll";

    private static string? _sqlitePath;
    private static IntPtr _sqliteHandle;

    /// <summary>
    /// 解出并加载 e_sqlite3.dll，返回实际落盘路径。任何一步失败都抛 ——
    /// 这里失败意味着后面所有 SQLite 调用都会炸，早炸比晚炸好定位。
    /// </summary>
    public static string EnsureSqlite()
    {
        if (_sqlitePath is not null)
            return _sqlitePath;

        var dir = Panz.Core.AppPaths.Native;
        Directory.CreateDirectory(dir);

        var target = Path.Combine(dir, SqliteFileName);
        var asm = Assembly.GetExecutingAssembly();

        using var stream = asm.GetManifestResourceStream(SqliteResource)
            ?? throw new InvalidOperationException(
                $"embedded resource '{SqliteResource}' not found; available: " +
                string.Join(", ", asm.GetManifestResourceNames()));

        // 长度一致就复用，别每次启动重写 1.9 MB。版本变更由文件名以外的构建保证：
        // dll 内容变了长度几乎必变，长度没变而内容变了属于撞大运，不值得为它读哈希。
        if (!(File.Exists(target) && new FileInfo(target).Length == stream.Length))
        {
            var temp = target + ".tmp";
            using (var output = File.Create(temp))
                stream.CopyTo(output);
            File.Move(temp, target, overwrite: true);
        }

        // 预加载：SQLitePCLRaw 内部声明的是 DllImport("e_sqlite3")，按名字解析。
        // 进程里已有同名模块时 Windows 直接返回这份，不会再走 PATH 搜索。
        _sqliteHandle = NativeLibrary.Load(target);
        _sqlitePath = target;
        return target;
    }
}
