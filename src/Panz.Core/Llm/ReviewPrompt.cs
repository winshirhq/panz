using System.Text;

namespace Panz.Core.Llm;

/// <summary>
/// 复核用的系统提示词。
///
/// **内置的是同目录 <c>Prompts/review_prompt.md</c>**，编译进程序集的 EmbeddedResource
/// （浓缩版，PS 版 <c>tools/ai_review_prompt.md</c> 229 行的核心判据）。
///
/// 优先级：数据目录的 <c>review_prompt.md</c> 存在且非空就整份用它 ——
/// 完整判据里有大量踩出来的细则（公共规则第几节、合并前缀、后缀白名单……），
/// 想对齐 PS 版就把那份文档直接拷过去；没有就用内置的能跑起来。
///
/// 提示词里的额度是**占位符**（<c>%ROUND%</c> / <c>%TOTAL%</c>），运行时按常量替换 ——
/// .md 里留着占位符是对的，别把替换后的 3 / 12 抄回去。
/// </summary>
public static class ReviewPrompt
{
    /// <summary>程序集里的资源名，见 Panz.Core.csproj 里的 LogicalName。</summary>
    private const string ResourceName = "prompts/review_prompt.md";

    public static string OverridePath => AppPaths.ReviewPromptFile;

    /// <summary>
    /// 内置模板是不是真的取到了（资源没打进来时为 false，<c>prompt dump</c> 据此不写空文件）。
    /// 和 <see cref="SummaryPrompt.HasBuiltin"/> 不同，这里没有「这个版本要不要内置」的开关，
    /// 所以直接按实际加载结果算，不是一个固定值。
    /// </summary>
    public static bool HasBuiltin => Template.Length > 0;

    /// <param name="categories">
    /// 当前库的大类表。**内置模板已不使用它** —— 类别清单挪到了用户消息末尾
    /// （见 <see cref="ReviewRunner.UserPrompt"/>），目的是让系统提示词成为固定前缀，
    /// 命中上游的上下文缓存。DeepSeek 缓存命中与未命中差 50 倍，这是单条成本的最大单项。
    ///
    /// 保留参数只为**用户覆盖文件**：老模板里可能还写着 <c>%CATS%</c> / <c>%CATCOUNT%</c>，
    /// 传进来就照旧替换。覆盖文件一旦含这两个占位符，前缀就随类别变，缓存自然失效 ——
    /// 那是用户自己选的模板，不替他改。传空则退回种子表。
    /// </param>
    public static string System(IReadOnlyList<string>? categories = null)
    {
        var text = Template;
        try
        {
            if (File.Exists(OverridePath))
            {
                var custom = File.ReadAllText(OverridePath);
                if (custom.Trim().Length > 0)
                    text = custom;
            }
        }
        catch (IOException)
        {
            // 读不到就用内置的，不影响复核
        }

        // **覆盖文件也要过这一道。** 用户从 `panzcli prompt dump review` 导出的那份里
        // 带着 %ROUND% / %TOTAL%，不替换的话模型看到的是字面占位符。同理反过来：
        // 谁要是把注入后的字面量（3 / 12）抄进覆盖文件，常量改了它也不会跟着变。
        return Expand(text, categories is { Count: > 0 } ? categories : Rules.AppMapSeed.DefaultCategories);
    }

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

    /// <summary>
    /// 导出用的**未注入**模板，<c>%ROUND%</c> / <c>%TOTAL%</c> 原样留着。
    /// 给用户改的是模板而不是成品 —— 成品里的 3 / 12 是这一刻的常量值，抄进覆盖文件后
    /// 常量再改它也不会跟着动，就回到了「提示词写死过期额度」那个坑
    /// （2026-11-01 实测：模型在推理里原样复述了过期数字，按错的额度规划取证）。
    /// </summary>
    public static string TemplateForDump => Template;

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
            // 原样返回，不 Trim：`prompt dump review` 导出的文件要和仓库里那份逐字节一致。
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
    /// 代价是首轮多一条用户消息（约 40 token）。覆盖文件（<see cref="OverridePath"/>）同样受用 ——
    /// 这条消息在模板之外，不看模板写了什么。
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
