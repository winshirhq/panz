using System.Text.Json;
using System.Text.Json.Nodes;

namespace Panz.Core.Rules;

/// <summary>
/// appmap 的「写」能力。规则层其余部分是只读等价移植（<see cref="AppMap"/>），
/// 这里补上 pending 复核闭环需要的 upsert —— 候选确认后写回 appmap.json，下一轮 build 生效。
///
/// 语义对齐 PS <c>lib\Dw.Rules.ps1</c> 的 <c>New-DwAppMapTextFull</c>（upsertRule 分支）：
///   · 按 <c>path</c> 精确匹配（小写 + 去尾反斜杠），找到就就地覆盖，没找到就追加
///   · 不追求 PS 的「字节保真」（未动规则保留原文）—— 这里整表重新序列化（缩进 + note 字段保留），
///     appmap 是机器管理的数据、不在 git 里，格式重排可接受
/// </summary>
public static class AppMapAdmin
{
    /// <summary>
    /// 复核确认：写规则 + 把这条从 pending 里删掉，**一个事务**。
    ///
    /// 分开做的话，中途失败会留下「规则生效了但待复核还挂着」或者反过来 ——
    /// 前者让人重复确认，后者更糟：以为是待办，其实规则早就写进去了。
    ///
    /// <paramref name="snapshotId"/> 现在没用了（待复核改成按路径存，不再跟快照走）。
    /// 保留这个参数是为了不改老调用方的签名，传 0 即可。
    /// </summary>
    public static (bool RuleWritten, int PendingRemoved) ConfirmPending(
        Store.Store store,
        string volume,
        long snapshotId,
        string path,
        string? app,
        string? cat,
        bool wide,
        bool nonApp,
        string note)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("path 不能为空", nameof(path));

        var key = path.Trim().ToLowerInvariant().TrimEnd('\\');
        var form = wide ? "wide" : nonApp ? "nonapp" : "app";

        using var transaction = store.Connection.BeginTransaction();

        store.UpsertAppMapRuleInTransaction(
            transaction, volume.ToUpperInvariant(), key, false, form, app, cat, note);

        var removed = store.DeletePendingByPathInTransaction(transaction, path);

        transaction.Commit();
        return (true, removed);
    }

    /// <summary>
    /// 往库里 upsert 一条规则（migration 005 之后规则住在这）。三形态：wide / nonapp / app。
    /// 归一化必须与 <see cref="AppMap"/> 一致（小写 + 去尾反斜杠）——
    /// 两边归一化不同步的话，同一条规则会存成两行，判定按谁先命中谁说了算。
    /// </summary>
    public static void UpsertRule(
        Store.Store store,
        string volume,
        string path,
        string? app,
        string? cat,
        bool wide,
        bool nonApp,
        string note)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("path 不能为空", nameof(path));

        var key = path.Trim().ToLowerInvariant().TrimEnd('\\');
        var form = wide ? "wide" : nonApp ? "nonapp" : "app";
        store.UpsertAppMapRule(volume.ToUpperInvariant(), key, false, form, app, cat, note);
    }
}
