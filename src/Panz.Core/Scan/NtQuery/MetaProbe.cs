using System.Runtime.InteropServices;

namespace Panz.Core.Scan.NtQuery;

/// <summary>
/// 普通权限下能按名字查到的 NTFS 元数据大小。
///
/// 卷句柄拿不到（<c>\\.\X:</c> 的 GENERIC_READ 直接 ACCESS_DENIED；0 访问句柄上
/// FSCTL_GET_NTFS_VOLUME_DATA / GET_VOLUME_BITMAP / QUERY_USN_JOURNAL /
/// GET_NTFS_FILE_RECORD 全部返回 ERROR_INVALID_FUNCTION），但 NTFS 对根目录下的一级
/// 元数据名放开了 <c>GetFileAttributesEx</c>：不开文件句柄，只查属性就能读到 nFileSize。
///
/// 实测（2026-12-07，普通用户 LISIR\39211）：<c>$MFT</c> 825,753,600 / <c>$MFTMirr</c> 4,096 /
/// <c>$AttrDef</c> 2,560 / <c>$UpCase</c> 131,072 可读；<c>$LogFile</c> / <c>$Bitmap</c> /
/// <c>$Boot</c> / <c>$BadClus</c> / <c>$Volume</c> 报 ACCESS_DENIED，<c>$Secure</c> 与
/// <c>$Extend</c> 子树报「找不到文件」（NTFS 对元数据名的路径伪装）。
///
/// 口径：给的是**逻辑大小**，MFT 引擎给的是分配量（簇对齐）。本机 C 盘两者差 1,536 B
/// （<c>$AttrDef</c> 2,560 → 4,096），对 1 GB 量级的卡可忽略。跨引擎逐字节对账不靠这个数，
/// 靠 <c>panzcli mft --audit</c>。
/// </summary>
internal static class MetaProbe
{
    // 记录 0..11 里普通权限读得到的四个。$LogFile / $Bitmap / $Boot 读不到，故意不推算 ——
    // 卡片上只放量出来的数（2026-12-07 用户定）。
    private static readonly string[] Names = ["$MFT", "$MFTMirr", "$AttrDef", "$UpCase"];

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetFileAttributesExW")]
    private static extern bool GetFileAttributesEx(string name, int level, out Win32FileAttributeData data);

    // Pack=4 不能省：FILETIME 在 C 里是两个 DWORD（对齐 4），用 long 表示会按 8 对齐，
    // 中间插 4 字节 padding，FileSizeHigh/Low 的偏移就全错了（36 → 40）。
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Win32FileAttributeData
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint FileSizeHigh;
        public uint FileSizeLow;
    }

    /// <summary>
    /// 卷根目录自身的索引块 + 四个元数据文件的逻辑大小。单个失败就跳过，全失败返回 0。
    ///
    /// 根目录单列：枚举只能看到子目录的条目，根自己没人给它报 AllocationSize，
    /// 但它的 <c>$INDEX_ALLOCATION</c> 一样占着盘（本机 C 盘 8,192 B）。
    /// </summary>
    public static long Probe(string root)
    {
        // Root 可能带尾斜杠，也可能只是 "C:"；"C:" + "$MFT" 会变成驱动器相对路径。
        var dir = root.Replace('/', '\\').TrimEnd('\\') + "\\";

        var total = TrySize(dir);

        foreach (var name in Names)
            total += TrySize(dir + name);

        return total;
    }

    private static long TrySize(string path)
    {
        // 元数据文件按名字查询会因 ACL / 第三方文件系统过滤驱动失败，读不到就记 0，
        // 不能让一次查询把整次扫描带走。
        return GetFileAttributesEx(path, 0, out var data)
            ? ((long)data.FileSizeHigh << 32) | data.FileSizeLow
            : 0;
    }
}
