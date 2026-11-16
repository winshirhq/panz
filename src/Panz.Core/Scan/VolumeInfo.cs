using System.Runtime.InteropServices;
using System.Text;

namespace Panz.Core.Scan;

/// <summary>
/// 卷级信息。只用 Win32 的通用接口，不碰 NTFS 内部结构。
/// </summary>
public static class VolumeInfo
{
    /// <summary>读不到时的兜底簇大小。NTFS 默认 4 KB，错了也不会崩，只会让取整偏一点。</summary>
    public const int DefaultClusterSize = 4096;

    /// <summary>
    /// 簇大小。**扫描口径的关键参数** —— 所有分配值都要按它取整，
    /// 与资源管理器「占用空间」逐字节一致靠的就是这个。
    /// </summary>
    public static int ClusterSize(string root)
    {
        if (GetDiskFreeSpaceW(root, out var sectorsPerCluster, out var bytesPerSector, out _, out _)
            && sectorsPerCluster > 0 && bytesPerSector > 0)
        {
            var size = (long)sectorsPerCluster * bytesPerSector;
            if (size is > 0 and <= int.MaxValue)
                return (int)size;
        }

        return DefaultClusterSize;
    }

    /// <summary>
    /// 卷容量、可用空间、以及「既不算文件、也不算可用」的保留区（字节）。
    /// 返回三元组，第三个 <b>-1 表示没读到</b>（普通权限），<b>0 表示确实没有</b>。
    ///
    /// <para>
    /// <b>Reserved</b> 是 Windows 的「保留存储」（Reserved Storage，装完更新会自动划走
    /// 5–7 GB 给后续更新）加上 NTFS 的卷保留簇：它们被从「可用空间」里扣掉，
    /// 但不对应任何目录或文件，所以天然落在 <c>hidden = used − 目录树合计</c> 里。
    /// 实测 2026-11-14：C 盘保留 5.54 GiB，hidden 从常年的 1.9 GB 跳到 7.67 GB，
    /// 一度被当成「WinSxS 硬链接算错了」（不是，WinSxS 用 PowerShell 独立数过，误差 1.2%）。
    /// </para>
    ///
    /// <para>
    /// 面板把它单独做成一张卡（「系统更新预留存储」），再从 hidden 里减掉 ——
    /// 这样 <c>used = 目录树 + 预留存储 + hidden</c> 仍然闭合，账能对上。
    /// 减的**前提是这张卡真的显示了数字**：读不到（-1）时不能当 0 减，否则账又歪了。
    /// </para>
    /// </summary>
    public static (long TotalBytes, long FreeBytes, long ReservedBytes) GetSpace(string root)
    {
        if (GetDiskFreeSpaceExW(root, out _, out var total, out var free))
        {
            // 优先问 NTFS 要精确值：保留簇是卷级元数据，只有 FSCTL_GET_NTFS_VOLUME_DATA 报。
            // 实测（2026-11-14）GetDiskFreeSpace 的 numberOfFreeClusters **也被扣掉了保留**，
            // 拿它减 totalFree 永远是 0 —— 那条路只能给非 NTFS 卷兜底。
            var reserved = NtfsReserved(root);

            if (reserved < 0
                && GetDiskFreeSpaceW(root, out var spc, out var bps, out var freeClusters, out _)
                && spc > 0 && bps > 0)
            {
                var byClusters = (long)freeClusters * spc * bps;
                var diff = byClusters - (long)free;
                if (diff > 0) reserved = diff;
            }

            return ((long)total, (long)free, reserved);
        }

        return (0, 0, -1);
    }

    /// <summary>
    /// NTFS 卷保留簇（字节）：Windows 的「保留存储」+ 文件系统自己留的簇。
    /// <b>-1 = 没读到</b>（普通权限开不了卷设备），<b>0 = 确实没有</b>，两者不能混。
    ///
    /// <para>
    /// 读 <c>FSCTL_GET_NTFS_VOLUME_DATA</c> 的 <c>TotalReserved</c> × 簇大小 —— 和
    /// <c>fsutil fsinfo ntfsinfo</c> 打的「总保留群集」是同一个数。
    /// </para>
    ///
    /// <para>
    /// 打开 <c>\\.\C:</c> 要管理员。打不开就返回 -1 而不是 0：面板上这张卡显示「—」，
    /// 表示「这份快照没采到」，而不是「这台机器真的没预留」。
    /// </para>
    /// </summary>
    public static long NtfsReserved(string root)
    {
        if (root.Length < 2 || root[1] != ':')
            return -1;

        // 卷设备必须带 GENERIC_READ 才打得开 —— 用 0（只查属性）会被拒，
        // FSCTL 直接失败、reserved 永远 0（2026-11-14 踩过）。
        var handle = CreateFileW("\\\\.\\" + root[..2], GenericRead, ShareReadWrite,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            return -1;

        try
        {
            // NTFS_VOLUME_DATA_BUFFER 布局（全部 8 字节字段，按偏移取）：
            //   0 VolumeSerialNumber / 8 NumberSectors / 16 TotalClusters / 24 FreeClusters
            //   32 TotalReserved / 40 BytesPerSector / 44 BytesPerCluster / ...
            var buf = new byte[96];
            if (!DeviceIoControl(handle, FsctlGetNtfsVolumeData, null, 0, buf, buf.Length, out var got, IntPtr.Zero)
                || got < 96)
                return 0;   // 打得开但不是 NTFS（FAT32/exFAT）—— 这类卷没有「保留簇」这个概念

            var totalReserved = BitConverter.ToInt64(buf, 32);
            var bytesPerCluster = (long)BitConverter.ToUInt32(buf, 44);
            if (bytesPerCluster <= 0 || totalReserved < 0)
                return 0;

            return totalReserved * bytesPerCluster;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetDiskFreeSpaceW(
        string rootPathName,
        out uint sectorsPerCluster,
        out uint bytesPerSector,
        out uint numberOfFreeClusters,
        out uint totalNumberOfClusters);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetDiskFreeSpaceExW(
        string directoryName,
        out ulong freeBytesAvailableToCaller,
        out ulong totalNumberOfBytes,
        out ulong totalNumberOfFreeBytes);

    // ---------------- 物理盘属性（型号 / 总线 / 机械还是固态） ----------------
    //
    // 全走 IOCTL，不碰 WMI：实测同一台机器 4 个卷合计 **0.5 ms**（首调 15 ms 是 DLL + JIT）。
    // 对照 `Get-PhysicalDisk` 首调 **3680 ms** —— 那条路绝对不能用在启动路径上。
    // 也不需要管理员权限，普通权限就能读。

    private const uint ShareReadWrite = 3;
    private const uint OpenExisting = 3;
    private const uint GenericRead = 0x80000000;
    /// <summary>FSCTL_GET_NTFS_VOLUME_DATA —— 读 TotalReserved（卷保留簇）。要管理员。</summary>
    private const uint FsctlGetNtfsVolumeData = 0x00090064;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlVolumeGetDiskExtents = 0x00560000;

    private static readonly string[] BusNames =
    {
        "Unknown", "SCSI", "ATAPI", "ATA", "1394", "SSA", "Fibre", "USB", "RAID", "iSCSI", "SAS",
        "SATA", "SD", "MMC", "Virtual", "FileBackedVirtual", "StorageSpaces", "NVMe", "SCM", "UFS",
    };

    /// <summary>
    /// 磁盘型号 / 总线 / 是不是机械盘。读不到时返回空串和 false，调用方按「未知」处理。
    /// </summary>
    public static (string Model, string Bus, bool IsHdd) Describe(string root)
    {
        if (root.Length < 2 || root[1] != ':')
            return (string.Empty, string.Empty, false);

        var disk = DiskNumberOf("\\\\.\\" + root[..2]);
        if (disk < 0)
            return (string.Empty, string.Empty, false);

        var handle = CreateFileW("\\\\.\\PhysicalDrive" + disk, 0, ShareReadWrite,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            return (string.Empty, string.Empty, false);

        try
        {
            var outBuf = new byte[1024];
            if (!DeviceIoControl(handle, IoctlStorageQueryProperty, new byte[12], 12,
                    outBuf, outBuf.Length, out _, IntPtr.Zero))
                return (string.Empty, string.Empty, false);

            // STORAGE_DEVICE_DESCRIPTOR 布局：VendorIdOffset@12 ProductIdOffset@16 BusType@28
            var vendor = ReadAscii(outBuf, BitConverter.ToInt32(outBuf, 12));
            var product = ReadAscii(outBuf, BitConverter.ToInt32(outBuf, 16));
            var busType = BitConverter.ToInt32(outBuf, 28);
            var bus = busType >= 0 && busType < BusNames.Length ? BusNames[busType] : "Bus" + busType;

            // 介质类型：IncursSeekPenalty = 有寻道开销 = 机械盘。
            // 比 WMI 的 MediaType 少一次跨进程调用，也不用 Storage 模块。
            var seekQuery = new byte[12];
            BitConverter.GetBytes(7).CopyTo(seekQuery, 0);   // StorageDeviceSeekPenaltyProperty
            var seekOut = new byte[256];
            var isHdd = DeviceIoControl(handle, IoctlStorageQueryProperty, seekQuery, 12,
                            seekOut, seekOut.Length, out _, IntPtr.Zero)
                        && seekOut[8] != 0;

            var model = (vendor + " " + product).Trim();
            return (model, bus, isHdd);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>逻辑卷落在哪块物理盘上。</summary>
    private static int DiskNumberOf(string volumePath)
    {
        var handle = CreateFileW(volumePath, 0, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            return -1;

        try
        {
            var outBuf = new byte[1024];
            if (!DeviceIoControl(handle, IoctlVolumeGetDiskExtents, null, 0,
                    outBuf, outBuf.Length, out _, IntPtr.Zero))
                return -1;

            // 坑：Extents[] 不紧接在 NumberOfDiskExtents 后面。DISK_EXTENT 含 LARGE_INTEGER，
            // 要 8 字节对齐 ⇒ 数组从 offset 8 开始，DiskNumber 在 8 不是 4。
            // 读 4 会拿到 padding 0：不报错，但「所有卷都在 Disk0」—— 型号全变成同一块盘。
            if (BitConverter.ToInt32(outBuf, 0) < 1)
                return -1;

            return BitConverter.ToInt32(outBuf, 8);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static string ReadAscii(byte[] buf, int offset)
    {
        if (offset <= 0 || offset >= buf.Length)
            return string.Empty;

        var end = offset;
        while (end < buf.Length && buf[end] != 0)
            end++;

        return Encoding.ASCII.GetString(buf, offset, end - offset).Trim();
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr device, uint ioctl, byte[]? inBuffer, int inSize,
        byte[] outBuffer, int outSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
