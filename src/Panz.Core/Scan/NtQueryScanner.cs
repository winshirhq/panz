using System.Runtime.CompilerServices;
using Panz.Core.Scan.NtQuery;

namespace Panz.Core.Scan;

/// <summary>
/// <see cref="IFileSystemScanner"/> 的第一实现：靠 <c>NtQueryDirectoryFile</c> 逐目录枚举。
///
/// 为什么是它而不是 MFT（S4 结论，见 ADR-001 §采集层抽象）：
///   · MFT 要管理员才能读 <c>\\.\C:</c>，而 UAC 被拒的降级路径必须能扫
///   · MFT 只认 NTFS，ReFS / exFAT / 网络盘都得回退
///   · MFT 的 <c>$DATA.allocatedSize</c> 是否等于「占用空间」这一刀还没验
/// 所以 MFT 将来是**增量并存**，不是替换 —— 这个实现在可预见的未来都要留着。
///
/// 流式语义：枚举 → 分配 → 累加三个阶段都是批式内部完成，最后按树序 yield。
/// **不是「边扫边出结果」**，是「扫完一次性流式消费」。真要做边扫边出，得把后序累加改成
/// 增量更新或放弃父目录合计 —— 那是产品决策，不是实现细节。
/// </summary>
public sealed class NtQueryScanner : IFileSystemScanner, IScanDiagnostics
{
    /// <summary>落库的引擎名。MFT 实现是 <c>mft</c>，两者的数字不许直接相减。</summary>
    public string Engine => "ntquery";

    /// <summary>最近一次扫描的自证计数。诊断用，不参与结果。</summary>
    public ScanCounters? LastCounters { get; private set; }

    /// <summary>最近一次扫描的分段耗时。口径与 PS 版一致，可直接横比。</summary>
    public ScanTimings? LastTimings { get; private set; }

    /// <summary>枚举失败的目录路径（不含祖先链）。与 PS 版的 DeniedPaths 同口径。</summary>
    public IReadOnlyList<string> LastDeniedPaths { get; private set; } = [];

    /// <summary>逐目录枚举没有需要额外自证的量，恒为 null。</summary>
    public string? LastNote => null;

    public bool CanHandle(VolumeTarget volume, ScanMode mode)
    {
        if (string.IsNullOrWhiteSpace(volume.Root))
            return false;

        // 文件系统未知时也放行：探不到不等于不支持，让扫描自己报错比在这里猜更好。
        // 但 FAT32 / exFAT 的 FileId 语义与 NTFS 不同，硬链接判定会失效 —— 那时要靠上层标记。
        var fs = volume.FileSystem;
        if (string.IsNullOrEmpty(fs))
            return true;

        return fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase)
               || fs.Equals("ReFS", StringComparison.OrdinalIgnoreCase);
    }

    public async IAsyncEnumerable<DirRec> ScanAsync(
        ScanRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!CanHandle(request.Volume, request.Mode))
            throw new NotSupportedException($"volume {request.Volume} is not supported by {nameof(NtQueryScanner)}");

        ct.ThrowIfCancellationRequested();

        var session = new ScanSession(request);
        DirRec[] records;
        try
        {
            // 扫描是纯 CPU + 同步 IO，扔到线程池跑，别卡住调用方的 UI 线程。
            // 注意这会把工作在**另一条线程**上跑 —— 调用方若在 UI 线程，await 回来
            // 需要 SynchronizationContext，否则后续碰 UI 对象会炸。
            records = await Task.Run(() => session.Run(ct), ct).ConfigureAwait(false);
            LastCounters = session.Counters;
            LastTimings = session.Timings;
            LastDeniedPaths = session.DeniedPaths;
        }
        finally
        {
            session.Dispose();
        }

        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            yield return record;
        }
    }
}
