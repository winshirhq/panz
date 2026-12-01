namespace Panz.Core.Llm;

/// <summary>
/// 「快照概述」的写作约定。**开发阶段不内置**：只用用户本地那一份
/// <c>%LOCALAPPDATA%\Winshir\Panz\summary_prompt.md</c>。读不到就不生成，
/// 不会拿 <see cref="Builtin"/> 那段说明去喂模型。
///
/// 为什么先不内置：措辞一天改好几版，内置一份等于每改一句都要改代码、重编、再比对，
/// 而且改完发现方向不对还得整段回滚。等准备分发（陌生人装完就能用）时，把本地那份
/// 原文粘回 <see cref="Builtin"/>、把 <see cref="HasBuiltin"/> 改成 true，那一步才叫内置。
///
/// 和复核提示词的区别：这里没有工具、没有多轮，只有一段材料 + 一次输出。
/// </summary>
public static class SummaryPrompt
{
    public static string OverridePath => AppPaths.SummaryPromptFile;

    /// <summary>
    /// 有没有可内置的模板。<c>prompt dump summary</c> 据此决定写不写文件 ——
    /// 内置为空时写出去的只会是 <see cref="Builtin"/> 那段说明，那不是能用的提示词。
    ///
    /// **刻意不是 <c>const</c>**：常量的另一条分支会在编译期被判成不可达（CS0162），
    /// 而这个开关每个版本都要能翻回 true —— 一条编译警告挂在「将来要用的分支」上，
    /// 只会逼人加 <c>#pragma</c> 把它关掉。
    /// </summary>
    public static readonly bool HasBuiltin = false;

    /// <summary>
    /// 返回本地那份；没有（或读失败、或文件是空的）返回空串。
    ///
    /// **空串要由调用方报错**，不能静默回落：以前这里回落到内置模板，现在没有模板了，
    /// 回落就等于把一段「开发阶段」的说明当系统提示词发给模型，写出一篇讲自己的废文。
    /// </summary>
    public static string System()
    {
        try
        {
            if (File.Exists(OverridePath))
            {
                var text = File.ReadAllText(OverridePath);
                if (text.Trim().Length > 0)
                    return text;
            }
        }
        catch (IOException)
        {
            // 读不到当没有，由调用方报错，不在这里编一份凑合
        }

        return string.Empty;
    }

    /// <summary>
    /// 占位说明，**不是提示词**。留一段话而不是留空，是为了后来接手的人在原地就能看到
    /// 「为什么没有」和「怎么补回来」，不必去翻提交历史。
    /// </summary>
    public const string Builtin =
        """
        这份「内置提示词」在当前开发阶段是空的。

        快照概述的提示词以用户本地那份为准：数据目录下的 summary_prompt.md
        （%LOCALAPPDATA%\Winshir\Panz\summary_prompt.md）。开发期间措辞会频繁改，
        内置一份等于每改一句都要动代码、重编、再对一遍，收益为零，所以先不内置。

        准备分发时（要求陌生人装完就能直接用），把本地那份的原文整段粘回来替换这段说明，
        同时把 SummaryPrompt.HasBuiltin 改成 true —— 那一版起，没有本地文件的用户
        也会拿到一份能用的默认提示词。

        本地那份不存在时不会调用模型：SummaryWriter 直接报「没有概述提示词」，
        不会拿这段说明去生成。
        """;
}
