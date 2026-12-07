using Panz.Core.Scan.NtQuery;

namespace Panz.Core.Scan;

/// <summary>
/// 权限级别。对应快照里的 <c>mode</c> 字段。
/// 注意：这个不是「全量 / 抽样」—— 那个叫 <c>scope</c>，两个词不能混（见 ADR-002）。
/// </summary>
public enum ScanMode
{
    /// <summary>普通权限。拒访目录记 denied，占用会偏小。</summary>
    Normal = 0,

    /// <summary>管理员权限。只有它能读 C:\System Volume Information 这类。</summary>
    Elevated = 1,
}

/// <summary>
/// 扫描目标卷。只描述「要扫什么」，不含任何句柄或路径拼接逻辑 ——
/// 具体怎么打开卷是采集实现的事，上层不许知道 <c>\\.\C:</c> 这种东西。
/// </summary>
public sealed record VolumeTarget
{
    /// <summary>卷根，形如 <c>C:\</c>。带尾随反斜杠。</summary>
    public required string Root { get; init; }

    /// <summary>文件系统名，如 NTFS / ReFS / FAT32。未知时 null。</summary>
    public string? FileSystem { get; init; }

    public override string ToString() => Root;
}

/// <summary>
/// 一次扫描请求。
/// </summary>
public sealed record ScanRequest
{
    public required VolumeTarget Volume { get; init; }

    public ScanMode Mode { get; init; } = ScanMode.Normal;

    /// <summary>
    /// 小于这个体积（**字节**）的目录不进扫描结果。
    /// 对应 PS 版的 <c>-MinMB 1</c> 硬门槛 —— 这是口径的一部分，不是性能优化。
    ///
    /// **待复核是另一条门槛**：<see cref="Panz.Core.Rules.PendingScan.MinPendingBytes"/>
    /// 固定 1 MB，跟这里无关。这里调到 1 KB，多出来的小目录会进目录树（多半落在
    /// 「零散目录」或父目录那一行里），但**不会进待复核**。
    ///
    /// 用字节而不是 MB：门槛要能表达 1 KB 这种量级（整数 MB 最小只能到 1 MB）。
    /// **实际值由界面设置决定**（`settings.json` 的 `scanMinSizeKB`，1 KB–1 MB，默认 1 KB），
    /// App 扫描时把它传给 Helper 的 <c>--min-kb</c>；<see cref="DefaultMinSizeBytes"/>
    /// 只是没传参时的兜底。
    /// </summary>
    public long MinSizeBytes { get; init; } = DefaultMinSizeBytes;

    /// <summary>没收到 <c>--min-kb</c> 时的兜底门槛（1 MB）。实际值看界面设置 scanMinSizeKB。</summary>
    public const long DefaultMinSizeBytes = 1024 * 1024;

    /// <summary>
    /// 云同步根的路径前缀（OneDrive / CrossDevice 等）。这些目录本身是重解析点，
    /// 默认会被跳过，但它们是真实数据（云占位文件），必须跟进去 —— 否则逻辑大小漏一截。
    /// 用 <see cref="CloudRoots.Detect"/> 生成（对齐 PS 的 <c>Get-CloudRootPaths</c>）。
    /// </summary>
    public IReadOnlyList<string>? CloudRoots { get; init; }

    /// <summary>
    /// 这次扫描之前已经拿到卷影副本（VSS）的报告值 —— 也就是说
    /// <c>System Volume Information</c> 的占用是**已知的**，不是「读不到」。
    ///
    /// <para>
    /// 采集方在标 denied 的那一刻就据此跳过这个目录，而不是先标上再回头清：
    /// 后者要回滚它传播上去的所有祖先，漏一处就留下「父级说下面有禁区、
    /// 展开却一个都没有」的孤儿标记（2026-11-18 反复踩）。
    /// 判据是「VSS 采到了」（值 &gt;= 0），不是「进程是不是管理员」——
    /// 管理员也可能因为 WMI 故障拿不到值，那时该老实标 denied。
    /// </para>
    /// </summary>
    public bool SviCoveredByVss { get; init; }
}

/// <summary>
/// 采集层抽象。UI / 规则 / 存储三层**只允许依赖这个接口**，
/// 代码里不得出现 <c>NtQueryDirectoryFile</c> 或任何 P/Invoke 细节。
///
/// 三个设计约束（见 ADR-001 §采集层抽象），一个都不能改：
///   1. 必须流式。返回 <c>DirRec[]</c> 会直接杀死「边扫边出」的产品要求。
///   2. 必须有 <c>CanHandle</c>。MFT 实现上线后是**并存**不是替换 —— 它只认 NTFS、
///      只认管理员，降级路径与其它文件系统都得回退到 NtQuery 实现。
///   3. 产出必须是目录级，不是文件级。累加放在实现内部，规则层挂在流上就不用改。
/// </summary>
public interface IFileSystemScanner
{
    /// <summary>该实现能否处理这个卷（文件系统是否支持、当前权限够不够）。</summary>
    bool CanHandle(VolumeTarget volume, ScanMode mode);

    /// <summary>流式产出目录级聚合结果。调用方可以边收边显示。</summary>
    IAsyncEnumerable<DirRec> ScanAsync(ScanRequest request, CancellationToken ct);
}

/// <summary>
/// 采集实现的自证信息。给 Helper 打日志用（分段耗时 / 自证计数 / denied 路径），
/// **UI、规则、存储三层不许依赖它**。
///
/// 之所以单独成接口而不是塞进 <see cref="IFileSystemScanner"/>：这些字段是「这个实现
/// 怎么做到的」的细节，两个实现的口径不同（MFT 没有 denied 流程，NtQuery 没有 runlist）。
/// 上层要的只有 {@link DirRec}。
/// </summary>
public interface IScanDiagnostics
{
    /// <summary>
    /// 落库到 <c>snapshots.engine</c> 的值。**换采集实现必须换这个名字** ——
    /// 它要如实记下这一份是哪个实现扫的（跨引擎对比时，用户靠它解释跳变）。
    /// 但**可比性判据里没有它**：delta 只看 (root, mode)，引擎升级不切断历史（2026-12-07）。
    /// </summary>
    string Engine { get; }

    /// <summary>最近一次扫描的分段耗时。</summary>
    ScanTimings? LastTimings { get; }

    ScanCounters? LastCounters { get; }

    /// <summary>枚举失败的目录（不含祖先链）。MFT 实现恒为空 —— 它不需要逐目录开句柄。</summary>
    IReadOnlyList<string> LastDeniedPaths { get; }

    /// <summary>
    /// 一行诊断摘要（记录数 / 坏记录 / $ATTRIBUTE_LIST 跟随数 / 碎片数）。
    /// 只在日志里有价值，没有就给 null。
    /// </summary>
    string? LastNote { get; }
}
