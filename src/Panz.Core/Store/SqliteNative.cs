using System.Reflection;

namespace Panz.Core.Store;

/// <summary>
/// e_sqlite3.dll 的解压与预加载。App 与 Helper **两个宿主**都要走这里（Helper 是存储唯一写者），
/// 所以放在 Core 而不是 App（<c>SqliteRuntime</c> 只管 provider 初始化，见其注释）。
///
/// 嵌入资源挂在「入口程序集」上（App / Helper 各自的 csproj 里配
/// <c>&lt;EmbeddedResource Include="$(SqliteNativeSource)" LogicalName="native/e_sqlite3.dll" /&gt;</c>），
/// 所以这里用 <c>Assembly.GetEntryAssembly()</c> 而不是 GetExecutingAssembly（那是 Core 自己）。
///
/// 落盘位置 <c>%LOCALAPPDATA%\Winshir\Panz\native\</c>（安装到 Program Files 时 exe 目录无写权限）。
/// 幂等：同进程重复调用只解压一次、加载一次；加载后的句柄不释放（模块必须常驻）。
/// </summary>
public static class SqliteNative
{
    private const string Resource = "native/e_sqlite3.dll";
    private const string FileName = "e_sqlite3.dll";

    private static string? _path;
    private static IntPtr _handle;

    /// <summary>解出并加载 e_sqlite3.dll，返回落盘路径。失败即抛 —— 早炸比晚炸好定位。</summary>
    public static string EnsureLoaded()
    {
        if (_path is not null)
            return _path;

        var dir = AppPaths.Native;
        Directory.CreateDirectory(dir);

        var target = Path.Combine(dir, FileName);
        var asm = Assembly.GetEntryAssembly()
            ?? throw new InvalidOperationException("no entry assembly");

        using var stream = asm.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException(
                $"embedded resource '{Resource}' not found; available: " +
                string.Join(", ", asm.GetManifestResourceNames()));

        // 长度一致就复用，别每次启动重写 1.9 MB。
        if (!(File.Exists(target) && new FileInfo(target).Length == stream.Length))
        {
            var temp = target + ".tmp";
            using (var output = File.Create(temp))
                stream.CopyTo(output);
            File.Move(temp, target, overwrite: true);
        }

        // 预加载：SQLitePCLRaw 内部 DllImport("e_sqlite3")，按名字解析；
        // 进程里已有同名模块时 Windows 直接返回这份，不会再走 PATH 搜索。
        _handle = NativeLibrary.Load(target);
        _path = target;
        return target;
    }
}
