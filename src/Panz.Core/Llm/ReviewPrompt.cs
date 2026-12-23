using System.Text;

namespace Panz.Core.Llm;

/// <summary>
/// 复核用的系统提示词。
///
/// **内置的是同目录 <c>Prompts/review_prompt.md</c>**，编译进程序集的 EmbeddedResource
/// （浓缩版，PS 版 <c>tools/ai_review_prompt.md</c> 229 行的核心判据）。
/// 只认内置这一份，不读数据目录里的覆盖文件。
///
/// 提示词里**没有任何占位符**：不写死额度数字、不掺类别清单，原样发给模型当固定前缀
/// （类别清单在用户消息末尾，额度数字由每轮开头的 <see cref="RoundHeader"/> 播报）。
/// </summary>
public static class ReviewPrompt
{
    /// <summary>程序集里的资源名，见 Panz.Core.csproj 里的 LogicalName。</summary>
    private const string ResourceName = "prompts/review_prompt.md";

    /// <summary>
    /// 内置复核提示词原文。**它是产品行为**，改措辞去 <c>Prompts/review_prompt.md</c>，
    /// 动之前先对一遍 <c>common_rules.md</c>。无占位符，不做替换。
    /// </summary>
    public static string System() => Template;

    /// <summary>同 <see cref="System"/>，保留这个别名给自检和测试用。</summary>
    public static string Builtin => Template;

    private static string? _template;

    private static string Template => _template ??= Load();

    /// <summary>
    /// 首次访问时从程序集里读一次。读不到返回空串（打包漏了资源），
    /// 那样 <see cref="System"/> 也是空串，由调用方报错，不会拿半截东西去喂模型。
    /// </summary>
    private static string Load()
    {
        try
        {
            using var stream = typeof(ReviewPrompt).Assembly
                .GetManifestResourceStream(ResourceName);
            if (stream is null) return string.Empty;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd();
            // 原样返回，不 Trim：输出要跟仓库里那份逐字节一致。
            return text.Trim().Length > 0 ? text : string.Empty;
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 每轮开头的额度播报（**每一轮都注入**，包括第 1 轮）。这是模型唯一能看到额度的地方。
    ///
    /// 为什么只能在这里说：一次请求就是一轮 —— 模型在一条回复里把调用一次性发出来，执行完这轮
    /// 就结束了。所以工具返回里的数字，模型要等到下一轮才读得到，那时本轮计数早已重置、
    /// 整条余额也变了；写进去只会是一份过期读数（2026-11-24 之前就这么干过，模型据此判定
    /// 「额度归零，别再要工具」）。现在返回体一个额度字段都不带，全部集中到这条播报。
    ///
    /// 普通轮只报数字（第几轮 / 最多几轮 / 本轮可取次数 / 整条剩余），数字的含义写在系统提示词里。
    /// 最后一轮（轮数到上限，或额度提前用完的那一轮）直接换成强硬短句：不可再取证，有结论直接
    /// decide，否则说明为什么定不了。那一轮由本地硬拒任何取证调用（见 <see cref="ReviewTools.BeginLastRound"/>）。
    ///
    /// 轮数也在这里给：生效上限来自 <see cref="AiConfig"/>（自定义档 = <c>model.json</c> 的
    /// <c>maxRounds</c> 默认 6、<c>maxCallsPerRound</c> 默认 3、<c>maxEvidenceCalls</c> 默认 12，
    /// 缺省 / 非法回落默认；免费试用档恒用默认 6 / 3 / 12，不读 <c>model.json</c>），
    /// 系统提示词是固定前缀、不掺这种可配值。第 1 轮也发：不然开局它既不知道总轮数，
    /// 也不知道自己是第 1 轮，推不出还剩几轮。
    /// </summary>
    /// <param name="round">当前轮次（从 1 开始）。</param>
    /// <param name="maxRounds">生效的轮数上限（<see cref="AiConfig.MaxRounds"/>）。</param>
    /// <param name="totalLeft">整条复核还剩几次取证（本轮开头的值，按生效总上限算）。</param>
    /// <param name="maxCallsPerRound">
    /// 生效的单轮取证上限（<see cref="AiConfig.MaxCallsPerRound"/>）；省略时用默认常量
    /// <see cref="ReviewTools.MaxCallsPerRound"/>（3，兼容 pro 自检的 3 参调用）。
    /// </param>
    public static string RoundHeader(int round, int maxRounds, int totalLeft,
        int maxCallsPerRound = ReviewTools.MaxCallsPerRound)
    {
        var inRound = Math.Min(maxCallsPerRound, totalLeft);
        if (round >= maxRounds || totalLeft <= 0)
        {
            var why = totalLeft <= 0
                ? (round >= maxRounds ? "已是最后一轮，取证额度已用完" : "取证额度已用完")
                : "已是最后一轮";
            return $"第 {round}/{maxRounds} 轮｜{why}，本轮不可调用任何取证工具｜整条剩余 {totalLeft} 次。"
                   + "有结论直接 decide，否则直接说明为什么定不了。";
        }

        return $"第 {round}/{maxRounds} 轮｜本轮取证 {inRound} 次｜整条剩余 {totalLeft} 次";
    }
}
