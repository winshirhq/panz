namespace Panz.Core.Scan.NtQuery;

/// <summary>
/// 采集层用到的 Win32 / NTAPI 原语。**只允许 <c>Scan/</c> 内部使用** ——
/// 上层（规则 / 存储 / UI）只认 <see cref="IFileSystemScanner"/>，不许出现这里的任何符号。
/// </summary>
internal static unsafe class NtNative
{
    public const uint FileListDirectory = 0x00000001;
    public const uint FileReadAttributes = 0x00000080;
    public const uint Synchronize = 0x00100000;
    public const uint FileFlagBackupSemantics = 0x02000000;
    public const uint ShareAll = 7;
    public const uint OpenExisting = 3;

    /// <summary><c>FileIdFullDirectoryInformation</c>。返回值里带 FileId，硬链接判定全靠它。</summary>
    public const int FileIdFullDirectoryInformation = 38;

    public const int FileStreamInfo = 7;

    /// <summary>FILE_STANDARD_INFO：AllocationSize / EndOfFile / NumberOfLinks / 目录标志。</summary>
    public const int FileStandardInfo = 1;

    /// <summary>枚举缓冲区 128 KB。PS 版实测这个尺寸够用，再大反而拖慢首次返回。</summary>
    public const int DirectoryBufferSize = 1 << 17;

    public const int StreamBufferSize = 8192;

    /// <summary>目录最多 128 个命名流，超过必是异常数据，防止死循环。</summary>
    public const int MaxStreamGuards = 128;

    // 文件属性位
    public const uint FaDirectory = 0x10;
    public const uint FaReparsePoint = 0x400;
    public const uint FaOffline = 0x1000;
    public const uint FaPinned = 0x80000;
    public const uint FaRecallOnDataAccess = 0x400000;

    // FileIdFullDirectoryInformation 的字段偏移。
    // ⚠️ FileId 在 72 不是 68 —— 68–71 是 8 字节对齐填充（MS-FSCC 2.4.24）。
    //    少算这个填充，FileId 读到垃圾值，表现为硬链接一条都判不出来（LinkBytes ≈ 0）。
    public const int OffsetNextEntry = 0;
    public const int OffsetEndOfFile = 40;
    public const int OffsetAllocationSize = 48;
    public const int OffsetFileAttributes = 56;
    public const int OffsetFileNameLength = 60;
    public const int OffsetFileId = 72;
    public const int OffsetFileName = 80;

    private const string LongPathPrefix = @"\\?\";

    public static IntPtr InvalidHandle => new(-1);

    /// <summary>
    /// 加 <c>\\?\</c> 前缀绕开 MAX_PATH。
    ///
    /// ⚠️ 必须先统一成正斜杠 —— <c>\\?\</c> 前缀的路径只认 <c>\</c>，
    /// 混进 <c>/</c>（命令行、配置文件、跨平台脚本都容易带进来）会让 CreateFileW 直接失败，
    /// 表现为「整个目录扫出 1 条记录、全部 denied」。已经是 UNC 的原样返回。
    /// </summary>
    public static string ToLongPath(string path)
    {
        var normalized = path.Replace('/', '\\');

        if (normalized.Length >= 2 && normalized[0] == '\\' && normalized[1] == '\\')
            return normalized;

        return LongPathPrefix + normalized;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IoStatusBlock
    {
        public IntPtr Status;
        public IntPtr Information;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetFileInformationByHandleEx(
        IntPtr file, int infoClass, IntPtr info, uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern uint GetCompressedFileSizeW(string fileName, out uint fileSizeHigh);

    [DllImport("ntdll.dll")]
    public static extern int NtQueryDirectoryFile(
        IntPtr fileHandle,
        IntPtr eventHandle,
        IntPtr apcRoutine,
        IntPtr apcContext,
        out IoStatusBlock ioStatusBlock,
        IntPtr fileInformation,
        uint length,
        int fileInformationClass,
        byte returnSingleEntry,
        IntPtr fileName,
        byte restartScan);

    /// <summary>
    /// 把一个值向上取整到簇的整数倍；小于一簇返回 0（常驻文件规则）。
    /// </summary>
    public static long RoundUp(long value, int cluster)
    {
        if (value < cluster) return 0;
        return (value + cluster - 1) / cluster * cluster;
    }

    /// <summary>
    /// 「打不开且非空」的兜底：资源管理器对这类文件按至少 1 簇计。
    /// 和 <see cref="RoundUp"/> 的区别是一次都不能返回 0。
    /// </summary>
    public static long CeilClusters(long value, int cluster)
    {
        if (value <= 0) return 0;
        return (value + cluster - 1) / cluster * cluster;
    }
}
