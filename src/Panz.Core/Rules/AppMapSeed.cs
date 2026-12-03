using System.Text;

namespace Panz.Core.Rules;

/// <summary>
/// appmap 的种子类别表。**规则已经落库（migration 005），这里只负责「内置大类」那一半** ——
/// 新卷从空表起步（预置共享类别 + 零条规则）。
///
/// 类别顺序即类别下标（最后一项「其他」），
/// 与 <c>data/vol_C/appmap.json</c> 的 <c>categories</c> 逐字一致，不能改动顺序。
///
/// 2026-11-02 之前是 18 类，「无主」占第 0 位；那个位置不是业务分类，摘掉了（见 <see cref="AppMap.CategoryNone"/>）。
///
/// 空 rules 不是 bug：首次扫描全部目录无归属 → pending 报顶层目录 → derive 用卷级公理
/// （<see cref="Derive.VolumeAxioms"/>）+ 证据逐条归类，用户确认后写回 appmap 才累积规则。
/// </summary>
public static class AppMapSeed
{
    /// <summary>共享类别表，顺序即类别下标。与 appmap.json 的 categories 逐字一致。
    /// **数量不写进注释**：加删类别只改这里，提示词与工具 enum 都从它注入（2026-11-03）。</summary>
    public static readonly string[] DefaultCategories =
    [
        "系统组件", "数据仓", "硬件驱动", "开发工具", "浏览器", "游戏",
        "社交与通讯", "办公与文档", "媒体与资讯", "系统工具与安全", "网络与远程",
        "云盘与同步", "虚拟化环境", "AI 工具", "其他",
    ];

    /// <summary>
    /// 类别表为空时写入内置大类（幂等）。**规则不预置** —— 新卷从空表起步，
    /// 首扫全部目录进 pending，由 derive 逐条归类，确认后才成为规则。
    /// </summary>
    public static void Initialize(Store.Store store) => store.EnsureAppMapCategories(DefaultCategories);

    /// <summary>
    /// 是不是内置大类。
    ///
    /// **内置类别禁止改名和删除**（2026-11-03 定）。原因是推导判据按**名字**输出类别：
    /// 关键词表（`社交与通讯`）、路径表（`硬件驱动`）、指纹库的路径公理（`系统组件`）——
    /// 名字一改，这些判据全部指空，`CategoryResolver` 静默回退「其他」，一个字警告都没有。
    ///
    /// **唯一的改名先例（2026-12-03）：「回收站」→「数据仓」**。改名动因是这个类别只有
    /// `$Recycle.Bin` 一个成员，而用户目录下的图库 / 视频 / 文档这类「自己堆的数据」在分类表里
    /// 一个桶都没有（`CategoryTable` 的路径表全是被软件名命中的）。改成上位词后这些目录有地方去。
    /// 同批改了四处，漏任何一处都会静默退化：
    ///   · 本文件的 <see cref="DefaultCategories"/>（`idx` 不变，历史快照靠 `dir_attr_dict` 的 name 显示）
    ///   · `Derive/rule-tables.json` 的 `appCategoryRules`（改 `N`，`K` 里的关键词保留）
    ///   · `fingerprints.json` 的 `c` 字段（`a` 仍是主体名「回收站」，**不要一起改**）
    ///   · `docs/impl/rules/windows-common.md` 卷根表
    /// 已分发之后再做同类改名要带 migration（`appmap_categories` / `dir_attr_dict` / `appmap_rules` /
    /// `pending_items` 四处存的是名字不是下标）。这次没有分发，只改了本地库。
    ///
    /// ⚠️ 「回收站」现在只是**主体名**（`$Recycle.Bin` 的主人），不再是类别名。两者同名过一版，
    /// 排查时看到「回收站」先确认问的是哪一个。
    ///
    /// 试过两个绕开改名的方案，都不成立：
    ///   · 按下标锚定：用户把两个类别名互换（A→临时→B→A），位置没动语义全错。
    ///   · 加不可变的 slot 列：slot 在回填那一刻就绑死在那一行上，跟 idx 恒等，行为一样。
    /// 只要允许改名，「这个词对应哪个类目」就没有唯一答案。所以直接禁掉。
    ///
    /// **唯一的删除先例（2026-11-09）：「缓存与临时」**。它从没被分配过 —— `appmap_rules` 0 条、
    /// `pending_items` 0 条、`dir_attr_dict`（真正用过的类别）里根本没有它。而且结构上用不上：
    /// 能命中它关键词的（`\temp\`、`\cache`、`\crashdumps\`）要么已经有主体，要么判成 nonapp，
    /// 而 nonapp 按定义不带类别。删类别必须**同时删掉它的判据**（`CategoryTable` 的路径规则、
    /// `rule-tables.json` 的关键词组），否则判据会指向一个不存在的类别、静默退化成「其他」。
    /// 判据是否还有人用，删之前先查这三处：规则表、待复核表、`dir_attr_dict` 的分类字典。
    /// </summary>
    public static bool IsBuiltinCategory(string name)
        => DefaultCategories.Contains(name, StringComparer.Ordinal);
}
