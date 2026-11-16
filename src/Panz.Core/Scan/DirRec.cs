namespace Panz.Core.Scan;

/// <summary>
/// 目录级聚合结果。采集层的唯一产出单位。
///
/// 用 struct 是因为一次全盘扫描是 9 万条，class 的每次分配在流式场景下会明显拖慢 GC。
/// 字段刻意保持「只有数、没有派生计算」—— 变化量、类别、应用归属都是后续阶段算的。
///
/// ⚠️ 硬链接口径（这一段读错会让所有总数出错）：
///   · <see cref="Alloc"/> 是**含硬链接重复**的合计。
///   · <see cref="Link"/> 是其中属于「按路径排序不是第一条」的那部分。
///   · **去重后的真实占用 = Alloc − Link**，两者相加才等于资源管理器属性里看到的数
///     （`collect.ps1` 原话：「占用列去重后 = Alloc − LinkAlloc，两者相加等于资源管理器看到的数字」）。
///   · 所以「不许写 Alloc − Link」这条铁律指的是**已经存了去重值的地方**别再多减一次；
///     在原始 DirRec 上算去重值，就是要减。
/// </summary>
public struct DirRec
{
    /// <summary>完整路径，不含尾随反斜杠。</summary>
    public string Path;

    /// <summary>父目录完整路径。卷根为 null。</summary>
    public string? ParentPath;

    /// <summary>子树分配合计（字节），**含硬链接重复**。去重后的真实占用 = Alloc − Link。</summary>
    public long Alloc;

    /// <summary>其中属于「非排序第一条」的硬链接量（字节）。</summary>
    public long Link;

    /// <summary>本目录直属散文件的分配合计，不含子目录。同样含硬链接重复。</summary>
    public long SelfAlloc;

    /// <summary>
    /// 子树**逻辑大小**合计（字节）= 各文件 <c>EndOfFile</c> 之和。
    /// 与 <see cref="Alloc"/> 的差别：逻辑大小不取整到簇、**不做硬链接去重**、**云占位照算**。
    /// 所以 <c>Size ≥ Alloc</c> 不成立，<c>Size &lt; Alloc</c> 也正常（小文件取整损耗）。
    /// 口径与 PS 版 <c>Dw.Scan2.ps1</c> 的 <c>RootSize</c> 逐字一致（那里是 <c>sz += eof</c>，
    /// 在云占位分支之前执行，所以云占位同时进 Size 和 Cloud —— Cloud 是 Size 的子集）。
    /// </summary>
    public long Size;

    /// <summary>本目录直属散文件的逻辑大小合计，不含子目录。</summary>
    public long SelfSize;

    /// <summary>子树文件总数。</summary>
    public int FileCount;

    /// <summary>云占位文件的**逻辑大小合计**（字节）。这些文件不占本地空间，其 Alloc 为 0。</summary>
    public long CloudBytes;

    /// <summary>枚举时被拒绝访问。denied 目录的 Alloc 是 0，不是真实值。</summary>
    public bool Denied;

    public override readonly string ToString() => $"{Path} = {Alloc}";

    /// <summary>去重后的真实占用。这是唯一对外该用的口径。</summary>
    public readonly long UniqueAlloc => Alloc - Link;
}
