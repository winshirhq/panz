namespace Panz.Core.Scan.NtQuery;

/// <summary>
/// 一次扫描的分段耗时。口径与 PowerShell 版的 <c>EnumMs</c> / <c>AllocMs</c> 对齐，
/// 这样两边可以直接横比（S4 性能门禁要用）。
/// </summary>
public sealed class ScanTimings
{
    /// <summary>枚举阶段（打开目录 + NtQueryDirectoryFile 逐条读）。</summary>
    public double EnumerateMs;

    /// <summary>分配阶段（逐文件算占用，快路径 + 句柄路径）。</summary>
    public double AllocateMs;

    /// <summary>硬链接归组与排序。</summary>
    public double LinkMs;

    /// <summary>逆序累加 + 结果构建（含 MinSizeBytes 过滤）。</summary>
    public double AccumulateMs;

    /// <summary>四个阶段合计。</summary>
    public double TotalMs;

    public int Dirs;
    public int Files;

    /// <summary>分配阶段的并发度。SSD = min(核数, 16)，机械盘 = min(核数, 4)。</summary>
    public int AllocThreads;

    /// <summary>介质判定：true = 机械盘（IncursSeekPenalty）。探测失败按 false 处理。</summary>
    public bool IsHdd;

    public override string ToString()
        => $"enum={EnumerateMs:F1} alloc={AllocateMs:F1} link={LinkMs:F1} acc={AccumulateMs:F1} total={TotalMs:F1} ms " +
           $"(dirs={Dirs} files={Files} threads={AllocThreads} media={(IsHdd ? "hdd" : "ssd")})";
}
