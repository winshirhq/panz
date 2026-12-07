namespace Panz.Core.Scan.Mft;

/// <summary>
/// MFT 采集层用到的 Win32 原语。**只允许 <c>Scan/Mft/</c> 内部使用** ——
/// 上层仍然只认 <see cref="IFileSystemScanner"/>。
/// </summary>
internal static unsafe class MftNative
{
    public const uint GenericRead = 0x80000000;
    public const uint FileShareReadWrite = 0x00000003;
    public const uint OpenExisting = 3;
    public const uint FileBegin = 0;

    /// <summary>
    /// 提示 OS「这条流是顺序读的」，让预读更激进。$MFT 就是一次从头到尾的顺序读，
    /// 定长 1 KB 记录、不会回头 —— 机械盘上能少几次磁头换道。
    /// </summary>
    public const uint FileFlagSequentialScan = 0x08000000;

    /// <summary>CTL_CODE(FILE_DEVICE_FILE_SYSTEM=9, 25, METHOD_BUFFERED=0, FILE_ANY_ACCESS=0)。</summary>
    public const uint FsctlGetNtfsVolumeData = 0x00090064;

    public static IntPtr InvalidHandle => new(-1);

    /// <summary>
    /// <c>NTFS_VOLUME_DATA_BUFFER</c>。字段顺序照 winioctl.h，一个字都不能挪 ——
    /// 少一个 padding 就会把 <c>MftStartLcn</c> 读成别的字段，表现是「打开卷成功但读出垃圾记录」。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NtfsVolumeDataBuffer
    {
        public long VolumeSerialNumber;
        public long NumberSectors;
        public long TotalClusters;
        public long FreeClusters;
        public long TotalReserved;
        public uint BytesPerSector;
        public uint BytesPerCluster;
        public uint BytesPerFileRecordSegment;
        public uint ClustersPerFileRecordSegment;
        public long MftValidDataLength;
        public long MftStartLcn;
        public long Mft2StartLcn;
        public long MftZoneStart;
        public long MftZoneEnd;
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
    public static extern bool DeviceIoControl(
        IntPtr device,
        uint controlCode,
        IntPtr inBuffer,
        uint inBufferSize,
        void* outBuffer,
        uint outBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetFilePointerEx(
        IntPtr file,
        long distanceToMove,
        out long newFilePointer,
        uint moveMethod);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadFile(
        IntPtr file,
        byte* buffer,
        uint bytesToRead,
        out uint bytesRead,
        IntPtr overlapped);

    /// <summary>把盘符根（<c>F:\</c> 或 <c>f:/</c>）转成卷设备名 <c>\\.\F:</c>。</summary>
    public static string? DevicePathOf(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return null;

        var r = root.Replace('/', '\\').TrimEnd('\\');
        if (r.Length < 2 || r[1] != ':')
            return null;

        var letter = char.ToUpperInvariant(r[0]);
        if (letter is < 'A' or > 'Z')
            return null;

        return $@"\\.\{letter}:";
    }
}
