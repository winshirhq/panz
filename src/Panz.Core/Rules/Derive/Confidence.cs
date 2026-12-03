namespace Panz.Core.Rules.Derive;

/// <summary>
/// 推导层用到的置信度常量。**单一出处**：门槛和分数都从这里读，别在调用点写字面量。
///
/// <para>
/// 门槛（<c>AutoClassify</c> 的三档）与这里的分数是同一把尺子 —— 分数 ≥
/// <see cref="AutoArchive"/> 才可能自动落盘，否则留在待复核。改门槛时改这里一处，
/// 三个形态的常量都跟着变。
/// </para>
///
/// <para>
/// 分数的含义不是「判得有多准」，而是**「判错之后要赔多少」**（2026-11-26 用户定）。
/// 判错 app = 整棵子树归错，数字静默出错；判错 wide = 子目录摊到待复核，代价是人工；
/// 判错 nonapp = 整块被藏起来。所以同一档证据在不同形态下可能有不同含义，
/// 但门槛只有一个。
/// </para>
/// </summary>
internal static class Confidence
{
    /// <summary>
    /// 自动归档门槛。三形态同值（2026-11-26 户定，旧值 wide 80 / app 88 / nonapp 90）。
    /// <c>AutoClassify</c> 的三个公开常量都指向它。
    /// </summary>
    internal const int AutoArchive = 90;

    /* ---------- 证据档位：子目录判定与顶层候选共用 ---------- */

    /// <summary>指纹命中。出厂前人工确认过的知识，视为事实（用户 2026-11-26 定）。</summary>
    internal const int Fingerprint = 100;

    /// <summary>卸载项精确命中（<c>InstallLocation</c> 就是这个目录）。</summary>
    internal const int Uninstall = 96;

    /// <summary>
    /// 卸载项祖先命中（<c>卸载项/祖先</c>）：目录在某个 <c>InstallLocation</c> 之下，
    /// 且名字对得上。比精确低一档 —— 产品装在父级下的哪个子目录是猜的。
    /// </summary>
    internal const int UninstallAncestor = 90;

    /// <summary>AppX 安装位置命中。</summary>
    internal const int Appx = 94;

    /// <summary>
    /// AppX 包目录（<c>AppX/包目录</c>）：<c>Packages\&lt;包名&gt;_&lt;发布者哈希&gt;</c>。
    /// 目录名已经唯一确定包，只差「这层是包根」这一步。
    /// </summary>
    internal const int AppxPackage = 90;

    /// <summary>跨安装区同相对位置（<c>卸载项/跨区精确</c> / <c>卸载项/跨区</c>）。</summary>
    internal const int CrossArea = 92;

    /// <summary>安装区根：结构公理，这些目录不可能是某个应用。</summary>
    internal const int InstallAreaRoot = 92;

    /// <summary>
    /// 其他用户的主目录（<c>主体/其他用户目录</c>）：<c>c:\users\&lt;name&gt;</c>，name 既不是
    /// 当前登录用户也不是 Windows 自带目录。判据是结构 + 用户名，不是猜，所以不低；
    /// 但结论是「整棵不细判」，判错也只是把一块体积记到一个笼统主体上，不会算出假数字。
    /// </summary>
    internal const int OtherUserData = 92;

    /// <summary>
    /// 数据目录形态（<c>数据目录/子树特征</c>）：两条独立证据同时成立 ——
    /// 目录名在表里，且子目录命名符合该应用的形态（<c>wxid_*</c> / 纯数字 QQ 号）。
    /// 名字像但子树不像的一律不判，所以它比单靠 exe 硬得多。
    /// </summary>
    internal const int DataDir = 92;

    /// <summary>安装缓存目录（<c>非应用/安装缓存</c>）。</summary>
    internal const int InstallCache = 90;

    /// <summary>只靠 exe 版本资源（<c>exe/*</c>）。</summary>
    internal const int Exe = 85;

    /// <summary>
    /// 只靠 exe，但目录**在安装区内**（<c>exe/*</c>）。
    ///
    /// exe 证据本身不看路径，但安装区内是产品的正常位置，区外更可能是用户自建目录
    /// 或便携软件。差 5 分表达这个差别（2026-11-26 用户定）。
    /// </summary>
    internal const int ExeInInstallArea = 90;

    /// <summary>
    /// 本层直接子 exe 判出主体，**且**本层直接子目录下挂着唯一一条卸载项、两边名字对得上
    /// （<c>exe/子目录卸载项</c>）。
    ///
    /// 典型：<c>PF (x86)\CCBComponents</c> 根上摆着 <c>Uninstall.exe</c>，卸载项登记在
    /// <c>…\CCBComponents\Detector</c>。exe 的 ProductName 与卸载项名是两条独立证据，
    /// 同时指向同一个产品，所以比单靠 exe 硬一档。**只认唯一一条**：多条说明这个目录是
    /// 厂商共用根，「哪条代表本层」没有答案。
    /// </summary>
    internal const int ExeKidUninstall = 92;

    /* ---------- 容器汇总：按「子目录能不能全部自动归档」分档 ----------
       判 wide 的代价 = 判完之后浮出来、要人点的条数。所以分数只看一件事：
       子目录自己达不达标。达标 = 落盘后它自己会消失，不占人工。

       2026-11-26 用户定：
         ① 子目录全部达标                    → 92
         ② ≥3 个子目录，只有 1 个不达标且它不是容器 → 90
         ③ 其余                              → 90 以下
       「不达标的是容器」单列最低档：容器会继续往下摊，浮出条数随深度放大。 */

    /// <summary>子目录全部达 <see cref="AutoArchive"/>：判 wide 后一条都不会浮出来。</summary>
    internal const int ContainerAllCovered = 92;

    /// <summary>≥3 个子目录里只有 1 个不达标，且那个不是容器 —— 代价是 1 条人工。</summary>
    internal const int ContainerOneGap = 90;

    /// <summary>其它不达标情形（非容器）：比例说不清，留待复核。</summary>
    internal const int ContainerGap = 85;

    /// <summary>不达标的子目录本身是容器 —— 会逐层放大，最贵。</summary>
    internal const int ContainerChained = 76;

    /// <summary>把 <see cref="ProductHit.Source"/> 映射成证据分。</summary>
    internal static int OfSource(string source) => source switch
    {
        ProductHit.FromFingerprint => Fingerprint,
        ProductHit.FromUninstall => Uninstall,
        ProductHit.FromAppx => Appx,
        ProductHit.FromExe => Exe,
        _ => 0,
    };
}
