using System.Collections.Concurrent;

namespace Panz.Core.Rules.Derive;

/// <summary>
/// 一次**推导会话**内共享的 exe 扫描结果。跨轮复用 —— 这不是可选的优化，是设计前提。
///
/// 为什么必须跨轮：容器判据在第 N 轮扫的是「待复核目录的**子目录**」，
/// 而那些子目录正是第 N+1 轮要判的目录本身。
///
/// <code>
/// 第 1 轮：判 C:\Program Files\Tencent 是不是容器
///         → 扫 Tencent\QQMusic 的 exe → 存下扫描结果
/// 第 2 轮：Tencent 判 wide，QQMusic 浮上来成为 pending
///         → 要它的 exe 元数据 → 命中缓存，**0 次扫描、0 预算**
/// </code>
///
/// ⚠️ 缓存**只跨轮、不跨会话**。规则表、证据索引、指纹库在会话内视为不变；
/// 任何一项变了就必须换一个新的 <see cref="DeriveCache"/>，否则拿到的是旧证据。
///
/// ⚠️ <see cref="ExeScanBudget"/> **不跟着跨轮** —— 它每轮新建。
/// 8 轮 × 200 次，不是 200 次分给 8 轮（见 <c>SPEC-firstscan-autoclassify.md</c> §9.5）。
/// 缓存命中不扣预算，所以跨轮复用之后，后续轮次的实际消耗只来自「新浮出来、没扫过的目录」。
/// </summary>
public sealed class DeriveCache
{
    /// <summary>
    /// 路径 → exe 扫描结果。**只有一个缓存，只存证据，不存判断。**
    ///
    /// 「这个目录是不是产品」「叫什么名字」都能从扫描结果当场算出来（几行字符串处理），
    /// 所以不单独存一份结论 —— 存结论等于把同一件事记两遍，还可能跟证据不一致。
    ///
    /// 存**扫过的全部目录**，不分产品与否：非产品目录下一轮要判「是不是容器」，
    /// 得看它子目录里的 exe，不缓存就得重扫。这才是跨轮复用真正省下的部分。
    ///
    /// 用 ConcurrentDictionary：Deriver 会先用几条线程并行预热这批目录的元数据
    /// （2026-11-15，51 条 pending 串行扫 exe 要 16 秒），并行写入必须线程安全。
    /// </summary>
    internal ConcurrentDictionary<string, ExeMetadata?> Exe { get; } = new(StringComparer.Ordinal);

    /// <summary>已扫过的目录数（含云同步跳过），排查「为什么不扫了」时看它。</summary>
    public int ScannedCount => Exe.Count;
}
