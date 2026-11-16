namespace Panz.Core.Scan.NtQuery;

/// <summary>扫描过程中的自证计数器。给「口径是否可信」提供证据，不参与业务结果。</summary>
public sealed class ScanCounters
{
    /// <summary>句柄打不开的文件数（走了 GetCompressedFileSize 兜底）。</summary>
    public int UnreadableFiles;

    /// <summary>句柄打开了但默认流分配报 0 —— 可疑，通常说明判断逻辑有洞。</summary>
    public int ZeroAllocFiles;

    /// <summary>走了句柄口径的文件数。现在恒等于文件总数（快路径已砍）。</summary>
    public int HandlePathFiles;

    /// <summary>
    /// 已废弃：2026-11-15 砍掉目录枚举快路径后恒为 0。
    /// 保留字段是为了在扫描输出里自证「一个文件都没走快路径」。
    /// </summary>
    public int FastPathFiles;

    /// <summary>
    /// 目录打开失败但不是 ACL 原因（路径不存在、被别的东西占用等）。
    /// 这些也进 denied 列表，但值得单独看 —— 数量异常说明有系统性问题。
    /// </summary>
    public int NonAclOpenFailures;

    public override string ToString()
        => $"fast={FastPathFiles} handle={HandlePathFiles} unreadable={UnreadableFiles} " +
           $"zeroAlloc={ZeroAllocFiles} nonAcl={NonAclOpenFailures}";
}

/// <summary>
/// 单个文件的「占用」怎么算。这是全项目口径最敏感的一段代码，
/// 改任何一行都要跟资源管理器属性窗口对账。
///
/// **只有一条路径**：开句柄读 <c>FILE_STREAM_INFO</c>，默认流 + 每个命名流
/// 各自取整到簇后求和。与资源管理器「属性 → 占用空间」逐字节一致，
/// 也与 PS 版生产采集（<c>Dw.Scan2.ps1</c> 传 <c>fastAlloc=false</c>）一致。
///
/// ⚠️ 2026-11-15 砍掉了目录枚举快路径（原先「AllocationSize &gt; 0 就取整返回」那条）。
///    目录枚举只给**主数据流**的 AllocationSize，命名流（ADS）的簇完全看不到，
///    所以快路径恒少算，而且没有可靠的分档判据：
///    - 常驻 MFT 的小文件：主数据不占簇，命名流塞不进记录时单独占 1 簇。
///    - 普通文件：ADS 同样可能非常驻（实测这 5 簇里有 3 簇挂在本就有分配的文件上）。
///    实测 <c>Steam\config\stplug-in</c>：86 个 lua 带 <c>:Zone.Identifier</c>，
///    其中 5 个各占 1 簇，快路径让整个目录少 20,480 B（452 KB vs 472 KB，4.2%）。
///    试过「只补不足一簇的文件」，只找回 2 簇，剩下 3 簇补不上 —— 所以只能全开句柄。
///
///    代价（实测 Steam 目录 13,078 文件）：分配阶段 0.3 ms → 787 ms（串行）。
///    由 <see cref="ScanSession.ResolveAllocations"/> 的并行分配摊回来，那里有线程数说明。
/// </summary>
internal static unsafe class FileAllocator
{
    // 每线程 8 KB 的流信息缓冲。用 ThreadStatic 而不手动释放：最多 32 个线程 = 256 KB，
    // 进程退出回收。换成池化会让调用点多一层 try/finally，不值得。
    [ThreadStatic]
    private static IntPtr _streamBuffer;

    public static long Resolve(string path, long length, int cluster, ScanCounters counters)
    {
        Interlocked.Increment(ref counters.HandlePathFiles);

        // length < 簇 ⇒ 大概率常驻 MFT，默认流分配天然是 0，不算「可疑」。
        return StreamAlloc(path, length, cluster, counters, expectResident: length < cluster);
    }

    /// <summary>
    /// 句柄口径：默认流 + 每个命名流各自取整到簇后求和。与资源管理器逐字节一致。
    /// </summary>
    /// <param name="expectResident">
    /// true = 调用方已判定这是常驻文件（<c>length &lt; 簇</c>），
    /// 默认流分配为 0 是**预期**结果，不计入 <see cref="ScanCounters.ZeroAllocFiles"/>。
    /// </param>
    private static long StreamAlloc(string path, long length, int cluster, ScanCounters counters, bool expectResident)
    {
        var longPath = NtNative.ToLongPath(path);

        var handle = NtNative.CreateFileW(
            longPath, NtNative.FileReadAttributes, NtNative.ShareAll,
            IntPtr.Zero, NtNative.OpenExisting, 0, IntPtr.Zero);

        if (handle == NtNative.InvalidHandle)
        {
            // 打不开：退到 GetCompressedFileSize，再不行按「至少 1 簇」估。
            Interlocked.Increment(ref counters.UnreadableFiles);
            var low = NtNative.GetCompressedFileSizeW(longPath, out var high);
            if (low == 0xFFFFFFFFu && high == 0)
                return NtNative.CeilClusters(length, cluster);

            return NtNative.CeilClusters(((long)high << 32) | low, cluster);
        }

        try
        {
            if (_streamBuffer == IntPtr.Zero)
                _streamBuffer = Marshal.AllocHGlobal(NtNative.StreamBufferSize);

            if (!NtNative.GetFileInformationByHandleEx(
                    handle, NtNative.FileStreamInfo, _streamBuffer, NtNative.StreamBufferSize))
                return 0;

            long total = 0;
            long mainAlloc = 0;
            var offset = 0;
            var guards = 0;

            while (guards++ < NtNative.MaxStreamGuards)
            {
                var entry = (byte*)_streamBuffer + offset;
                var next = *(int*)entry;
                var nameLength = *(int*)(entry + 4);
                var streamAlloc = *(long*)(entry + 16);

                var isDefault = nameLength <= 0;
                if (!isDefault)
                {
                    var name = new ReadOnlySpan<char>(entry + 24, nameLength / 2);
                    // 默认流在 NTFS 上叫 "::$DATA"
                    isDefault = name.StartsWith("::$DATA", StringComparison.Ordinal);
                }

                if (isDefault)
                    mainAlloc = NtNative.RoundUp(streamAlloc, cluster);
                else
                    total += NtNative.RoundUp(streamAlloc, cluster);

                if (next == 0)
                    break;
                offset += next;
            }

            if (mainAlloc == 0 && !expectResident)
                Interlocked.Increment(ref counters.ZeroAllocFiles);

            return total + mainAlloc;
        }
        finally
        {
            NtNative.CloseHandle(handle);
        }
    }
}
