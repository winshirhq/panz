namespace Panz.Core.Rules.Fingerprint;

/// <summary>
/// 进程内共享的指纹库实例。加载一次，全局复用 —— 它跟卷无关，也不随扫描变化。
///
/// 默认启用（<see cref="AppMap.Load(Store.Store, string)"/> 用的就是这里）。
/// 要跑「不含指纹」的对照，走 <see cref="AppMap.Load(Store.Store, string, FingerprintDb?)"/>
/// 并显式传 <c>null</c> —— 见 <c>panzcli reclassify --no-fingerprint</c>。
///
/// 加载失败**不吞异常**：<see cref="FingerprintDb.Load(string?, string?)"/> 会抛
/// <see cref="FingerprintLoadException"/>，而 Lazy 会把异常缓存下来，
/// 之后每次访问都抛同一个 —— 这是期望行为，不是 bug。空库比崩溃更难发现。
/// </summary>
public static class Fingerprints
{
    private static readonly Lazy<FingerprintDb> Lazy = new(
        static () => FingerprintDb.Load(),
        isThreadSafe: true);

    public static FingerprintDb Shared => Lazy.Value;

    /// <summary>
    /// 只含 <c>traits</c> 的那一半，**不受 <c>--no-fingerprint</c> 影响**。
    ///
    /// `--no-fingerprint` 的语义是「不看 283 条出厂条目」，不是「连推导的算法参数也关掉」。
    /// 安装区 / 缓存名单是 <see cref="ContainerCheck"/> 的判据输入，跟条目匹配是两回事。
    /// </summary>
    private static readonly Lazy<FingerprintTraits> TraitsLazy = new(
        static () => FingerprintDb.LoadTraits(),
        isThreadSafe: true);

    public static FingerprintTraits SharedTraits => TraitsLazy.Value;
}
