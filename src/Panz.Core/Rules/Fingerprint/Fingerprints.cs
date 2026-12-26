using Panz.Core.Rules;

namespace Panz.Core.Rules.Fingerprint;

/// <summary>
/// 进程内共享的指纹库实例。加载一次，全局复用 —— 它跟卷无关，也不随扫描变化。
///
/// 默认启用（<see cref="AppMap.Load(Store.Store, string)"/> 用的就是这里）。
/// 要跑「不含指纹」的对照，走 <see cref="AppMap.Load(Store.Store, string, FingerprintDb?)"/>
/// 并显式传 <c>null</c> —— 见 <c>panzcli reclassify --no-fingerprint</c>。
///
/// 2026-12-26 起 aliases（手输别名 → 规范应用名）与 appCategoryRules（应用名关键词 → 类别）
/// 也并入同一份 <c>fingerprints.json</c>。**<c>--no-fingerprint</c> 只关 <c>entries</c> 的路径匹配**：
/// <see cref="Aliases"/> / <see cref="AppCategoryGroups"/> / <see cref="AppNames.Normalize"/> 照常生效。
///
/// 取的是 <see cref="FingerprintDb.LoadDefault"/>：数据根下有 <c>rules\fingerprints.json</c>
/// 就用它，没有或写坏了用内置那份。**共享实例一旦建好就不再变** —— 换规则后要重开进程
/// 才生效，这是故意的：界面已经按旧规则算完了，中途换一份会让前后两张表对不上。
/// （<c>panzcli rules update</c> 写完文件后会调 <see cref="Invalidate"/> 让同进程的后续命令读到新表。）
///
/// 加载失败**不吞异常**：内置资源缺失或损坏时
/// <see cref="FingerprintDb.Load(string?, string?)"/> 会抛 <see cref="FingerprintLoadException"/>，
/// 而 Lazy 会把异常缓存下来，之后每次访问都抛同一个 —— 这是期望行为，不是 bug。
/// 空库比崩溃更难发现。（外部文件坏了不会走到这里，那一层已经回落。）
/// </summary>
public static class Fingerprints
{
    private static readonly object Gate = new();
    private static Lazy<FingerprintDb> _shared = CreateShared();
    private static Lazy<FingerprintTraits> _traits = CreateTraits();

    private static Lazy<FingerprintDb> CreateShared() => new(
        static () => FingerprintDb.LoadDefault(),
        isThreadSafe: true);

    private static Lazy<FingerprintTraits> CreateTraits() => new(
        static () => FingerprintDb.LoadTraitsDefault(),
        isThreadSafe: true);

    public static FingerprintDb Shared => _shared.Value;

    /// <summary>
    /// 丢掉共享实例与名称归一化缓存。只在同进程换了外部规则文件之后调用（<c>panzcli rules update</c>）。
    /// </summary>
    public static void Invalidate()
    {
        lock (Gate)
        {
            _shared = CreateShared();
            _traits = CreateTraits();
        }
        AppNames.Invalidate();
    }

    /// <summary>
    /// 只含 <c>traits</c> 的那一半，**不受 <c>--no-fingerprint</c> 影响**。
    ///
    /// `--no-fingerprint` 的语义是「不看出厂条目」，不是「连推导的算法参数也关掉」。
    /// 安装区 / 缓存名单是 <see cref="ContainerCheck"/> 的判据输入，跟条目匹配是两回事。
    /// </summary>
    public static FingerprintTraits SharedTraits => _traits.Value;

    /// <summary>别名表（见 <see cref="FingerprintDb.Aliases"/>）；不受 <c>--no-fingerprint</c> 影响。</summary>
    public static IReadOnlyDictionary<string, string> Aliases => Shared.Aliases;

    /// <summary>应用名关键词 → 类别（见 <see cref="FingerprintDb.AppCategoryGroups"/>）；不受 <c>--no-fingerprint</c> 影响。</summary>
    public static IReadOnlyList<(string Name, string[] Keys)> AppCategoryGroups => Shared.AppCategoryGroups;

    /// <summary>aliases / appCategoryRules 两段的数据警告。</summary>
    public static IReadOnlyList<string> RuleWarnings => Shared.RuleWarnings;
}
