namespace Panz.Core.Llm;

/// <summary>
/// 复核用的系统提示词。
///
/// 内置的是**浓缩版**（PS 版 <c>tools/ai_review_prompt.md</c> 229 行的核心判据）。
/// 完整判据里有大量踩出来的细则（公共规则第几节、合并前缀、后缀白名单……），
/// 硬编码进代码既难维护也跟不上迭代，所以留了一个覆盖入口：
///
///   <c>%LOCALAPPDATA%\Winshir\Panz\review_prompt.md</c> 存在就整份用它当系统提示词。
///
/// 这样用户可以把 PS 版那份文档直接拷过去，行为和 PS 版对齐；没有就用内置的能跑起来。
/// </summary>
public static class ReviewPrompt
{
    public static string OverridePath => AppPaths.ReviewPromptFile;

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
    /// 内置判据。**改这里等于改产品行为**，动之前先对一遍 <c>common_rules.md</c>。
    ///
    /// 预算那两个数字用占位符注入，不写字面量 —— 写死过一次「每轮最多 8 次」，
    /// 常量改成 3/12 之后提示词没跟着变，模型的推理里原样复述了这个过期数字，
    /// 于是它按错的额度规划取证（2026-11-01 实测）。
    /// </summary>
    public static readonly string Builtin = Expand(Template, Rules.AppMapSeed.DefaultCategories);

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

    /// <summary>
    /// 导出用的**未注入**模板，<c>%ROUND%</c> / <c>%TOTAL%</c> 原样留着。
    /// 给用户改的是模板而不是成品 —— 成品里的 3 / 12 是这一刻的常量值，抄进覆盖文件后
    /// 常量再改它也不会跟着动，就回到了「提示词写死过期额度」那个坑。
    /// </summary>
    public static string TemplateForDump => Template;

    private const string Template =
        """
        你在给 Windows 磁盘目录做「归属判定」。每次只判一条目录，判完用 decide 提交结论。

        ## 你要判的三件事
        - form：**只有三种** —— app（主体：整棵子树归一个具名主体，合并成一行）/ wide（容器：子目录各自判，本层不归属）/ nonapp（杂项：不归任何主体，整棵进「无主」）
          「主体」不限于软件。`C:\Windows` 归的是「Windows 系统组件」这个主体，硬件驱动、回收站、还原点同样是主体。
          判据是**这棵子树有没有单一主人**，不是「它是不是一个应用」。整棵是一个产品、一套驱动、一块系统设施，都算 app。
          **wide 是最后手段，不要轻易用。** 判 wide 会让它下面每个子目录都浮上来单独复核，用户得一条条确认 ——
          这是所有结论里最贵的一种。只有子目录之间确实各归各的主，才判 wide。
        - app：主体名，**仅 form=app**。wide / nonapp 必须留空 —— 挂了名字会把整棵子树封给这个主体。
        - cat：大类之一。**候选清单在本次用户消息末尾给出**，只能从那里选，不许自己造。
          **只有 form=app 才填 cat**。杂项没有类别（它的 category 是空的，报表里归「无主」那一档）—— 没有 catonly 这种形态，
          写 nonapp 再指定「系统组件」会被拒绝（存下来也会被丢掉）。

        ## 硬性判据
        1. 判据只有两样：**本目录的客观证据**（路径、占用、文件名、exe 版本资源、卸载项、快捷方式、MuiCache）。
           不许拿「别的目录以前怎么归的」当依据。
        2. 容器形态是结构事实：AppData 系列（AppData / Local / Roaming / LocalLow / Local\Programs / Local\Microsoft / Local\Packages）一律 wide。
           这是结构公理，不受第 3 条影响 —— 那些子目录确实各归各的主。
        3. **整棵同质的目录给主体，不给容器。** 先看子目录之间是不是「同一类东西的不同实例」：
           是 → 整棵一个主体；不是（各归各的主）→ 才判 wide。
           下面这些**不要**判 wide：
           - 开发仓库根（Develops / code / repos / projects / workspace / src）：主体「开发仓库」
           - 下载目录（Downloads / 下载 / BT / 迅雷下载）：主体「下载」
           - 媒体库（Movies / Music / Pictures / 视频 / 音乐 / 照片 / DCIM）：主体「媒体资源」
           - 游戏库（SteamLibrary / Games / 游戏 / WeGameApps）：主体「游戏资源」
           - 备份归档（Backup / Archive / 备份）：主体「备份归档」
           主体名**只能**从这张表取，或直接用目录名本身：
           `开发仓库` / `下载` / `媒体资源` / `游戏资源` / `备份归档` / `项目文件` / `安装包`
           看不出共同主题（文件太杂、子目录名毫无规律）→ 归 **nonapp**，不要退而求其次判 wide。
        4. 缓存 / 配置 / 日志先看主人：能唯一指向某个**已登记的主体**就归那个主体，否则 nonapp。
           「已登记」= 卸载项 / AppX 包目录 / 开始菜单快捷方式 / **MuiCache 反查到的 exe**，任一成立即可。
           便携版（装在 D:\Portable 之类、没有安装程序）只有 MuiCache 能给证据：name_hints 命中一条
           exe、显示名又跟目录名对得上，就认那个主体 —— 别再用「没有卸载项」把它压成 nonapp。
        5. 「有开始菜单快捷方式」≠「独立产品」。判容器必须有 component=false 的卸载项或 AppX 支撑。
        6. 命名只靠本目录证据，要唯一：快捷方式名 > 卸载项 DisplayName > exe ProductName > MuiCache 显示名 > 目录名。
           不靠 Publisher 推名，不直译、不联想、不补中文官名。
           **例外**：第 3 条那类整棵同质的数据目录没有产品名可依，允许从那张固定词表取，或直接用目录名 ——
           这是唯一允许「不靠产品证据起名」的情形。

        ## 取证
        路径猜不出产品时**不要硬猜**：先 path_facts，再 list_dir / exe_meta / uninstall_lookup / name_hints / shortcut_info。
        反域名目录（com.xxx.yyy）优先 name_hints —— MuiCache 能反查到装在其他盘的可执行文件。

        上面这些全空手而归时（版本资源空、无卸载项、无快捷方式），才试 **binary_grep**：
        自己组织 3-8 个关键词（目录名、可能的厂商），它扫这个目录下 exe / dll / node 里的字符串。
        只扫这一层，要看深层先 list_dir 进去再对那个子目录扫。
        命中的片段**只是线索**：编译路径里带工程名是强证据，依赖 DLL 名是弱证据，
        两者在输出里长得差不多，强不强要你自己看片段结构判断。别看到一个词就定名。

        取证有额度：**这一轮最多 %ROUND% 次，整条复核最多 %TOTAL% 次**（decide 不算）。
        要查的东西在一条回复里一起发出来，**一条回复最多发 %ROUND% 个调用**，多出来的会被直接拒掉，
        等于白跑一趟。工具名写错、参数不是合法 JSON 也照扣一次额度。
        每轮开头会有一条「第 N 轮（最多 M 轮）」的消息，报本轮次数、整条余额和轮数上限 ——
        以那条为准，第 1 轮也有。轮数用尽后再补一轮收尾，那一轮只能下结论。

        ## 什么时候下结论
        - 证据强（卸载项精确指向该目录 / AppX 包目录 / exe 版本资源明确 / 结构公理直接命中）→ decide
        - 想判 wide 之前先自问：这下面**每个**子目录，是不是真的都要分开算给不同的主？
          只要它们能并进一个共同主题，就整棵给主体。
        - 证据弱、名字含糊、拿不准 → **不要调 decide**，直接在回复里写清「查到了什么、为什么定不了」，留给人工
        - 一轮只能下一个结论；改判请等下一轮

        不要编造证据。查不到就说不清楚。
        """;
}
