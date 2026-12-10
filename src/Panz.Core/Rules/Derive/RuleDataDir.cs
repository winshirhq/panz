using System.Text.RegularExpressions;
using Panz.Core.Rules.Fingerprint;

namespace Panz.Core.Rules.Derive;

/// <summary>
/// 数据目录层：靠「目录名 + 子树形态」认出聊天软件的纯数据目录。
///
/// 为什么需要单独一层：`D:\xwechat_files`（27.9 万文件 / 49.5 GB）、`D:\Tencent Files`
/// 这类目录可以建在任意盘、任意父目录下，路径指纹覆盖不到（指纹是按路径前缀匹配的）。
/// 而它们走 exe 探测要扫几十万文件 —— 实测 D 盘一次扫描 30 秒里有 23.7 秒花在这上面。
///
/// 判据只有两条，都来自已经在内存里的数据，**零 IO**：
///   1. 目录名（归一化后）在 <see cref="FingerprintDb.DataDirs"/> 里（数据根 <c>rules\</c> 可覆盖）
///   2. 子目录名至少命中该表里给它列的一个正则（`wxid_*` / 纯数字 QQ 号 / …）
///
/// 两条都过才判 app，整棵归该应用。**没过的原样放行**，交给后面几层 —— 这一点很关键：
/// 有人把目录命名成 `Tencent Files` 但里面装的不是 QQ，那就不该判成 QQ。
///
/// 放在最前面（P1 之前）：它比任何证据层都便宜，命中即结束，也就顺手绕开了那条
/// 几十秒的 exe 扫描。
/// </summary>
internal static class RuleDataDir
{
    /// <summary>判据名，写进候选的 Rule 字段。格式是「族/判据」。</summary>
    public const string RuleName = "数据目录/子树特征";

    /// <summary>
    /// 命中返回候选；不命中返回 null。<paramref name="reason"/> 只在
    /// 「名字像、子树不像」时给出原因，用于最终 skip 说明。
    /// </summary>
    public static DeriveCandidate? TryResolve(
        string path,
        long alloc,
        IReadOnlyList<string> kids,
        out string reason)
    {
        reason = string.Empty;

        var leaf = LeafOf(path);
        if (leaf.Length == 0)
            return null;

        if (!Fingerprints.Shared.DataDirs.TryGetValue(NameKey.Normalize(leaf), out var profile))
            return null;

        // 名字进了表才记这一条：定位「为什么没判出来」时，先看子目录到底拿到了什么。
        // 只记名字命中的那几个，噪声可控（一台机器上这类目录个位数）。
        if (kids.Count == 0 || profile.Kids.Count > 0)
        {
            var sample = new List<string>(Math.Min(kids.Count, 6));
            for (var i = 0; i < kids.Count && sample.Count < 6; i++)
            {
                var name = LeafOf(kids[i]);
                if (name.Length > 0)
                    sample.Add(name);
            }

            Panz.Core.Diagnostics.ErrorLog.Note("derive-datadir",
                $"{path} 名字命中「{profile.App}」（{profile.Kids.Count} 个正则），"
                + $"子目录 {kids.Count} 个：{string.Join(" | ", sample)}");
        }

        var hitKid = string.Empty;
        if (profile.Kids.Count > 0)
        {
            foreach (var kid in kids)
            {
                var kidName = LeafOf(kid);
                if (kidName.Length == 0)
                    continue;

                foreach (var pattern in profile.Kids)
                {
                    bool hit;
                    try
                    {
                        hit = pattern.IsMatch(kidName);
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        // 规则库可以被外部文件替换，回溯爆炸的正则不能拖住整次扫描。
                        // 超时按「这条不命中」处理：一条超时两秒，几百个目录就是分钟级。
                        Panz.Core.Diagnostics.ErrorLog.Note("derive-datadir",
                            $"子目录正则匹配超时，已跳过：{pattern}");
                        continue;
                    }

                    if (hit)
                    {
                        hitKid = kidName;
                        break;
                    }
                }

                if (hitKid.Length > 0)
                    break;
            }

            if (hitKid.Length == 0)
            {
                reason = $"目录名像「{profile.App}」的数据目录，但 {kids.Count} 个子目录里没有一个符合其特征";
                return null;
            }
        }

        var evidence = hitKid.Length > 0
            ? $"目录名「{leaf}」+ 子目录「{hitKid}」，符合{profile.App}的数据目录形态"
            : $"目录名「{leaf}」是{profile.App}的固定数据目录名";

        return new DeriveCandidate(
            Path: path,
            Pattern: string.Empty,
            Sample: string.Empty,
            Kind: "app",
            App: profile.App,
            Category: profile.Category,
            CatInferred: false,
            NameReview: false,
            Confidence: Confidence.DataDir,
            Rule: RuleName,
            Evidence: evidence,
            Note: $"自动推导 · 数据目录：{evidence}。这类目录可以建在任意盘任意位置，路径指纹覆盖不到，"
                + "按目录名 + 子树形态认定，整棵归该应用。",
            Alloc: alloc);
    }

    /// <summary>路径最后一段（容忍尾部反斜杠）。</summary>
    private static string LeafOf(string path)
    {
        var trimmed = path.TrimEnd('\\');
        var cut = trimmed.LastIndexOf('\\');
        return cut < 0 ? trimmed : trimmed[(cut + 1)..];
    }
}
