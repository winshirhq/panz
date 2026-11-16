namespace Panz.Core.Rules.Derive;

/// <summary>exe 扫描预算：一轮推导最多扫多少个目录，防止在几百个待补上把磁盘拖死。</summary>
public sealed class ExeScanBudget(int max = 200)
{
    /// <summary>下限。少于这个数的轮次按它算 —— 小轮次不该被条数卡住。</summary>
    public const int Floor = 200;

    /// <summary>
    /// 每条待复核预留的扫描次数。
    ///
    /// 单条固有成本 = 自己 1 次 + 子目录探测 0~4 次（<see cref="ProductProbe.ExeProbeMaxKids"/>）。
    /// 实测均值：全局 1.4；最贵的形态是 <c>AppData\Local</c> 那种数据目录（都不在卸载项表里，
    /// 每条都得扫），32 条花了 70 次 = **2.2 次/条**。取 3 留约 35% 余量。
    ///
    /// 固定 200 的问题：90 条数据目录就该扫 200 次，开发机上 <c>AppData\Local</c>
    /// 上百个子目录很常见 —— 后面的条目会静默拿不到候选。所以上限要跟条数走。
    /// </summary>
    public const int PerItem = 3;

    private int _used;

    /// <summary>按本轮条数决定上限。仍是有界函数，不破坏「防止一次推导变成全盘遍历」这条纪律。</summary>
    public static ExeScanBudget ForPending(int count)
        => new(Math.Max(Floor, count * PerItem));

    public bool TryTake() => ++_used <= max;

    public int Used => _used;

    public int Max => max;
}
