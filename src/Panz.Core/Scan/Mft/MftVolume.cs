using System.ComponentModel;

namespace Panz.Core.Scan.Mft;

/// <summary>
/// 一个已打开的 NTFS 卷，外加 $MFT 的物理布局。只负责「把 $MFT 当成一条逻辑流按偏移读」，
/// 不认识记录内容 —— 解析在 <see cref="MftRecordParser"/>。
///
/// 为什么自己解 runlist 而不按记录号一条条 IOCTL：
///   机械盘上后者是 100 万次随机 seek（实测同类工具 >5 分钟），顺序读整块 $MFT 才是秒级。
///   代价是得自己处理碎片 —— 这台机器的 F 盘 $MFT 就散在多个 run 里。
/// </summary>
internal sealed class MftVolume : IDisposable
{
    /// <summary>逻辑连续的一段：从 VCN <paramref name="Vcn"/> 起 <paramref name="Clusters"/> 个簇，
    /// 落在物理 LCN <paramref name="Lcn"/>。</summary>
    public readonly record struct Run(long Vcn, long Lcn, long Clusters);

    private IntPtr _handle = MftNative.InvalidHandle;
    private Run[] _runs = [];

    public int BytesPerCluster { get; private init; }
    public int BytesPerRecord { get; private init; }
    public long MftValidDataLength { get; private init; }
    public long RecordCount { get; private init; }

    /// <summary>物理碎片数。诊断用：碎片多说明这个卷的 $MFT 已经不连续了。</summary>
    public int FragmentCount => _runs.Length;

    private MftVolume() { }

    public static unsafe MftVolume? TryOpen(string root, out string error)
    {
        error = string.Empty;

        var device = MftNative.DevicePathOf(root);
        if (device is null)
        {
            error = $"不是本机盘符：{root}";
            return null;
        }

        var handle = MftNative.CreateFileW(
            device, MftNative.GenericRead, MftNative.FileShareReadWrite,
            IntPtr.Zero, MftNative.OpenExisting, MftNative.FileFlagSequentialScan, IntPtr.Zero);

        if (handle == MftNative.InvalidHandle)
        {
            var err = Marshal.GetLastWin32Error();
            error = err == 5
                ? "需要管理员权限才能打开卷（UAC 被拒或进程未提权）"
                : $"打开 {device} 失败：{new Win32Exception(err).Message}";
            return null;
        }

        var data = default(MftNative.NtfsVolumeDataBuffer);
        uint returned;
        if (!MftNative.DeviceIoControl(handle, MftNative.FsctlGetNtfsVolumeData,
                IntPtr.Zero, 0, &data, (uint)sizeof(MftNative.NtfsVolumeDataBuffer), out returned, IntPtr.Zero))
        {
            error = $"FSCTL_GET_NTFS_VOLUME_DATA 失败：{new Win32Exception(Marshal.GetLastWin32Error()).Message}";
            MftNative.CloseHandle(handle);
            return null;
        }

        if (data.BytesPerCluster == 0 || data.BytesPerFileRecordSegment == 0)
        {
            error = "卷参数异常（簇或记录大小为 0）";
            MftNative.CloseHandle(handle);
            return null;
        }

        var volume = new MftVolume
        {
            _handle = handle,
            BytesPerCluster = (int)data.BytesPerCluster,
            BytesPerRecord = (int)data.BytesPerFileRecordSegment,
            MftValidDataLength = data.MftValidDataLength,
            RecordCount = data.MftValidDataLength / data.BytesPerFileRecordSegment,
        };

        // 记录 0 一定在 MftStartLcn，靠它拿 $MFT 自己的 runlist。
        var record0 = new byte[volume.BytesPerRecord];
        if (!volume.ReadPhysical(data.MftStartLcn * (long)volume.BytesPerCluster, record0, 0, record0.Length))
        {
            error = "读 $MFT 记录 0 失败";
            volume.Dispose();
            return null;
        }

        var runs = MftRecordParser.ReadDataRunList(record0, volume.BytesPerRecord, out var runError);
        if (runs.Length == 0)
        {
            error = $"解析 $MFT runlist 失败：{runError}";
            volume.Dispose();
            return null;
        }

        volume._runs = runs;

        // runlist 覆盖的总簇数要够 MftValidDataLength，否则说明没读全（拓展记录/多属性段）。
        var covered = 0L;
        foreach (var r in runs)
            covered += r.Clusters;
        if (covered * volume.BytesPerCluster < volume.MftValidDataLength)
        {
            error = $"runlist 只覆盖 {covered * volume.BytesPerCluster} B，小于 MftValidDataLength {volume.MftValidDataLength} B";
            volume.Dispose();
            return null;
        }

        return volume;
    }

    /// <summary>按逻辑偏移读 $MFT 的内容。跨 run 自动拆。</summary>
    public void ReadLogical(long logicalOffset, byte[] dest, int destOffset, int count)
    {
        if (logicalOffset < 0 || count < 0)
            throw new ArgumentOutOfRangeException(nameof(count));

        var remaining = count;
        var offset = logicalOffset;

        while (remaining > 0)
        {
            var run = FindRun(offset, out var runStart);
            var runEnd = runStart + run.Clusters * BytesPerCluster;
            var available = (int)Math.Min(remaining, runEnd - offset);

            var diskOffset = run.Lcn * BytesPerCluster + (offset - runStart);
            if (!ReadPhysical(diskOffset, dest, destOffset, available))
                throw new IOException($"读卷失败：逻辑偏移 {offset}（物理 {diskOffset}），错误 {Marshal.GetLastWin32Error()}");

            offset += available;
            destOffset += available;
            remaining -= available;
        }
    }

    private Run FindRun(long logicalOffset, out long runStart)
    {
        // run 按 VCN 升序，二分找第一个覆盖该偏移的。
        var lo = 0;
        var hi = _runs.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >> 1;
            var r = _runs[mid];
            var start = r.Vcn * BytesPerCluster;
            var end = start + r.Clusters * BytesPerCluster;

            if (logicalOffset < start) hi = mid - 1;
            else if (logicalOffset >= end) lo = mid + 1;
            else { runStart = start; return r; }
        }

        throw new IOException($"逻辑偏移 {logicalOffset} 不在任何 run 里（$MFT 布局与 MftValidDataLength 不一致）");
    }

    /// <summary>
    /// 按物理簇号读一段（不是 $MFT 的逻辑偏移）。给「非驻留的 $ATTRIBUTE_LIST」用 ——
    /// 那个流不在命名空间里，只能按 runlist 拿到的 LCN 直接读。
    /// </summary>
    public bool TryReadClusters(long lcn, int bytes, byte[] dest, int destOffset)
    {
        if (lcn < 0 || bytes <= 0 || destOffset < 0 || destOffset + bytes > dest.Length)
            return false;

        return ReadPhysical(lcn * BytesPerCluster, dest, destOffset, bytes);
    }

    private unsafe bool ReadPhysical(long diskOffset, byte[] dest, int destOffset, int count)
    {
        if (!MftNative.SetFilePointerEx(_handle, diskOffset, out _, MftNative.FileBegin))
            return false;

        fixed (byte* p = &dest[destOffset])
        {
            var read = 0u;
            if (!MftNative.ReadFile(_handle, p, (uint)count, out read, IntPtr.Zero))
                return false;

            // 卷末尾允许短读，按 0 补 —— 卷在扫描期间缩小的概率极低，但别让调用方拿到脏数据。
            if (read < count)
                new Span<byte>(p + read, count - (int)read).Clear();

            return true;
        }
    }

    public void Dispose()
    {
        if (_handle != MftNative.InvalidHandle)
        {
            MftNative.CloseHandle(_handle);
            _handle = MftNative.InvalidHandle;
        }
    }
}
