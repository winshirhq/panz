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
    /// NTFS 元数据的占用（$MFT / $LogFile / $Bitmap / $Boot / $Secure … 加 $Extend 整棵子树、
    /// 以及所有目录的 $INDEX_ALLOCATION 索引块），**只设在卷根那一条上**。
    ///
    /// 为什么不进目录树：目录枚举根本看不到这些文件（它们不在根目录索引里），
    /// 不单独报就一直落在「隐藏」里。两个引擎都填，但拿到的范围不同：
    ///   · MFT（提权）：全集，逐条记录量出来的分配量；
    ///   · NtQuery（普通权限）：能按名字查到的那部分 —— 目录索引块 + $MFT / $MFTMirr /
    ///     $AttrDef / $UpCase + 根目录索引块，见 <c>MetaProbe</c>。$LogFile / $Bitmap /
    ///     $Boot / $Secure / $Extend 子树读不到，留在 hidden 里。
    /// 所以同一个卷两个 mode 的这张卡数字不同是正常的。delta 只接同 mode 的链
    /// （(root, mode) 二元组，engine 不参与），所以不会跨权限相减；
    /// 反过来，引擎升级（ntquery → mft）那一次的跳变就来自这里，属于预期。
    /// 0 = 这次一点都没量到（非 NTFS，或连属性查询都被拦）。
    /// </summary>
    public long MetaBytes;

    /// <summary>
    /// 子树**逻辑大小**合计（字节）= 各文件 <c>EndOfFile</c> 之和。
    /// 与 <see cref="Alloc"/> 的差别：逻辑大小不取整到簇、**不做硬链接去重**、**云占位照算**。
    /// 所以 <c>Size ≥ Alloc</c> 不成立，<c>Size &lt; Alloc</c> 也正常（小文件取整损耗）。
    /// 口径与 PS 版 <c>Dw.Scan2.ps1</c> 的 <c>RootSize</c> 逐字一致（那里是 <c>sz += eof</c>，
    /// 在云占位分支之前执行，所以云占位同时进 Size 和 Cloud —— Cloud 是 Size 的子集）。
    /// </summary>
    public long Size;

    /// <summary>
    /// 判「这个目录大不大」用的量：逻辑大小与去重占用取**大者**。
    ///
    /// 两个都必须看：
    ///   · 只看去重占用 → 云占位目录（Size 12 GB、Alloc 近 0）会被当成小目录；
    ///   · 只看逻辑大小 → 小文件堆（Size 900 KB、簇对齐后 Alloc 1.2 MB）会被当成小目录，
    ///     于是「零散目录」里冒出 1.2 MB 的行，跟界面上写的「每个都不到 1 MB」直接矛盾。
    ///
    /// 用它的判据只有两处，都在「要不要问人」这一侧：<c>Labeler</c> 的零散判定、
    /// <c>PendingScan</c> 的待复核门槛，两者必须共用同一个量，否则会出现
    /// 「判成未归类、但不在待复核列表里」的孤儿。**采集门槛（扫多细）不走这里** ——
    /// 那边按 Size 判是有意的：云占位也要采到。
    /// </summary>
    public readonly long Bulk => Math.Max(Size, Alloc - Link);

    /// <summary>本目录直属散文件的逻辑大小合计，不含子目录。</summary>
    public long SelfSize;

    /// <summary>子树文件总数。</summary>
    public int FileCount;

    /// <summary>云占位文件的**逻辑大小合计**（字节）。这些文件不占本地空间，其 Alloc 为 0。</summary>
    public long CloudBytes;

    /// <summary>
    /// 这棵子树里有没有被拒绝访问的目录（<b>会向上传播</b>）。
    /// 用途：目录树里给这一行加「部分无权限」徽标 —— 上级也得知道自己下面有禁区。
    /// <b>不要拿它计数</b>：8 万个目录里数它，会把 22 个上级目录也算成「读不到」，
    /// 面板上的「N 个」就虚高（2026-11-18 实测 C 盘 45 里只有 23 是真的）。计数用 <see cref="SelfDenied"/>。
    /// </summary>
    public bool Denied;

    /// <summary>
    /// <b>本目录自己</b>枚举失败（不传播）。只有它才是「读不到的目录」，
    /// <c>totals_json.deniedCount</c> 数的是这个。
    /// 与 <c>ScanSession.DeniedPaths</c>（PS 版同名口径）是同一批路径，两处要一起改。
    /// </summary>
    public bool SelfDenied;

    public override readonly string ToString() => $"{Path} = {Alloc}";

    /// <summary>去重后的真实占用。这是唯一对外该用的口径。</summary>
    public readonly long UniqueAlloc => Alloc - Link;
}
