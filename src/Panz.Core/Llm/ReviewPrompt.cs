using System.Text;

namespace Panz.Core.Llm;

/// <summary>
/// 复核用的系统提示词。
///
/// **内置的是同目录 <c>Prompts/review_prompt.md</c>**，编译进程序集的 EmbeddedResource
/// （浓缩版，PS 版 <c>tools/ai_review_prompt.md</c> 229 行的核心判据）。
/// 只认内置这一份，不读数据目录里的覆盖文件。
///
/// 提示词里的额度是**占位符**（<c>%ROUND%</c> / <c>%TOTAL%</c>），运行时按常量替换 ——
/// .md 里留着占位符是对的，别把替换后的 3 / 12 抄回去。
/// </summary>
public static class ReviewPrompt
{
    /// <summary>程序集里的资源名，见 Panz.Core.csproj 里的 LogicalName。</summary>
    private const string ResourceName = "prompts/review_prompt.md";

    /// <param name="categories">
    /// 当前库的大类表。**内置模板已不使用它** —— 类别清单挪到了用户消息末尾
    /// （见 <see cref="ReviewRunner.UserPrompt"/>），目的是让系统提示词成为固定前缀，
    /// 命中上游的上下文缓存。DeepSeek 缓存命中与未命中差 50 倍，这是单条成本的最大单项。
    ///
    /// 保留参数只为兼容模板里可能还写着的 <c>%CATS%</c> / <c>%CATCOUNT%</c>：
    /// 传进来就照旧替换。传空则退回种子表。
    /// </param>
    public static string System(IReadOnlyList<string>? categories = null)
        => Expand(Template, categories is { Count: > 0 } ? categories : Rules.AppMapSeed.DefaultCategories);

    /// <summary>把额度占位符换成当前常量值。</summary>
    private static string Expand(string text, IReadOnlyList<string> categories) => text
        .Replace("%ROUND%", ReviewTools.MaxCallsPerRound.ToString(), StringComparison.Ordinal)
        .Replace("%TOTAL%", ReviewTools.MaxEvidenceCalls.ToString(), StringComparison.Ordinal)
        // 类别数量和名字由调用方传进来 —— 它随库里的 categories 表变，不跟种子表走。
        .Replace("%CATCOUNT%", categories.Count.ToString(), StringComparison.Ordinal)
        .Replace("%CATS%", string.Join(" / ", categories), StringComparison.Ordinal);

    /// <summary>
    /// 内置判据（已注入额度）。**它是产品行为**，改措辞去 <c>Prompts/review_prompt.md</c>，
    /// 动之前先对一遍 <c>common_rules.md</c>。
    /// </summary>
    public static string Builtin => Expand(Template, Rules.AppMapSeed.DefaultCategories);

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
    /// 收尾轮追加的一条用户消息。
    ///
    /// 什么时候会发：轮次跑满 / 整条取证额度用光，模型还没落 <c>decide</c>。
    /// 这一轮**只声明 decide 和 undecided 两个工具**（<see cref="ReviewToolSpecs.FinalRoundTools"/>），
    /// 所以这段话必须同时交代三件事：够了就下结论、不够就写明查过什么、别硬凑。
    ///
    /// 数字仍然从常量来 —— 额度改了就跟着变，别再出现「模型复述过期数字」那种事。
    /// </summary>
    /// <param name="rounds">这一轮之前已经跑了几轮（不是上限）。</param>
    /// <param name="usedCalls">已经消耗的取证次数。</param>
    public static string FinalRound(int rounds, int usedCalls)
        => $"""
            轮次和取证额度都已经用完（跑了 {rounds} 轮、用了 {usedCalls} 次取证），取证工具已全部关闭。

            这一轮只需要回答一个问题：**现有证据够不够下结论？**
            - 够 —— 现在就调 decide，别再纠结名字写法的细节。名字按优先级取最靠前的那条证据就够了。
            - 不够 —— 调 **undecided**，note 里必须写清两件事：
              ① 你已经查了什么（哪个工具、看到什么）；② 为什么这些还不足以定形态或定名。
              不写这两条，这条复核对下一个人就是白跑。

            别勉强填一个形态 —— 错结论比没有结论更贵。这一轮调取证工具会被直接拒绝。
            """;

    /// <summary>
    /// 每轮开头的额度播报（**每一轮都注入**，包括第 1 轮）。这是模型唯一能看到额度的地方。
    ///
    /// 为什么只能在这里说：一次请求就是一轮 —— 模型在一条回复里把调用一次性发出来，执行完这轮
    /// 就结束了。所以工具返回里的数字，模型要等到下一轮才读得到，那时本轮计数早已重置、
    /// 整条余额也变了；写进去只会是一份过期读数（2026-11-24 之前就这么干过，模型据此判定
    /// 「额度归零，别再要工具」）。现在返回体一个额度字段都不带，全部集中到这条播报。
    ///
    /// 轮数也在这里给：上限来自 <c>model.json</c> 的 <c>maxRounds</c>（默认 6），
    /// 系统提示词是固定前缀、不掺这种可配值。默认配置下 12 次额度 ÷ 每轮 3 次 = 4 轮，
    /// 轮数上限碰不到；但模型每轮只查一两次时轮数会先到顶 —— 它得知道自己还有几轮才能配速。
    ///
    /// 第 1 轮也发：不然开局它既不知道总轮数，也不知道自己是第 1 轮，推不出还剩几轮。
    /// 代价是首轮多一条用户消息（约 40 token）。它只管轮次与额度，不看系统提示词写了什么。
    /// </summary>
    /// <param name="round">当前轮次（从 1 开始）。</param>
    /// <param name="maxRounds">轮数上限（<c>ModelConfig.MaxRounds</c>）。</param>
    /// <param name="totalLeft">整条复核还剩几次取证（本轮开头的值）。</param>
    public static string RoundHeader(int round, int maxRounds, int totalLeft) => $"""
        第 {round} 轮（最多 {maxRounds} 轮）：本轮可用取证 {ReviewTools.MaxCallsPerRound} 次
        （一条回复里最多发 {ReviewTools.MaxCallsPerRound} 个调用），整条复核还剩 {totalLeft} 次。

        轮次或额度用尽后会再补一轮收尾，那一轮只能 decide / undecided。
        """;
}
