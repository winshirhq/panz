using System.Text;

namespace Panz.Core.Llm;

/// <summary>一次概述生成的结果。</summary>
public sealed record SummaryResult(
    bool Ok,
    string Error,
    string Markdown,
    int PromptTokens,
    int CompletionTokens);

/// <summary>
/// 「快照概述」的生成：一段材料进，一段 Markdown 出。没有工具、没有多轮、没有校验 ——
/// 它不属于复核（复核要判归属、要落库），所以单独一层，别塞进 <see cref="ReviewRunner"/>。
///
/// 走流式：几百字通常要十几秒，界面上逐字出来才算有反馈。
/// </summary>
public static class SummaryWriter
{
    /// <summary>
    /// 输出预算。300–600 个汉字 ≈ 900 token，但**推理模型的思考也吃这个额度** ——
    /// deepseek-flash 实测思考一两千 token，1600 时正文刚开头就被截断（2026-11-01，
    /// 界面上只剩「净涨 **359.1 MB**（」半句，然后报「模型返回了空内容」）。
    /// 给到 6000：思考 + 正文都装得下。
    ///
    /// 概述现在**显式关掉思考**（见 <see cref="RunAsync"/>），理论上 2000 就够；
    /// 额度留着不动 —— 认不出 <c>thinking</c> 字段的服务会降级重发不带它的请求，
    /// 那时思考照旧开着，预算得够。max_tokens 是上限不是预扣，给宽不花钱。
    /// </summary>
    private const int MaxTokens = 6000;

    public static async Task<SummaryResult> RunAsync(
        string digestJson,
        ModelConfig config,
        CancellationToken ct,
        Action<StreamDelta>? onDelta = null)
    {
        if (!config.IsReady)
            return new SummaryResult(false, "模型未配置（设置 → 模型配置）", string.Empty, 0, 0);

        // 提示词有两处：内置的（程序集里的 Prompts/summary_prompt.md）和本地覆盖的
        // （数据目录下那份）。System() 返回空串只可能是两处都没有 —— 正常情况下内置
        // 那份不会缺，所以这条报错实际指向的是「打包漏了资源」。
        var systemPrompt = SummaryPrompt.System();
        if (systemPrompt.Length == 0)
            return new SummaryResult(false,
                $"没有概述提示词：内置模板缺失，本地那份也不存在或是空的（{SummaryPrompt.OverridePath}）",
                string.Empty, 0, 0);

        var client = new LlmClient(config);
        var messages = new List<string>(2)
        {
            LlmClient.Message("system", systemPrompt),
            LlmClient.Message("user", UserPrompt(digestJson)),
        };

        // 关思考：写一段概述不需要推理，开着只会慢、还会把正文挤出额度
        // （见 MaxTokens 那段事故）。服务端认不出这个字段时 LlmClient 会降级重发。
        // 下面仍留 reason 分支兜底 —— 降级重发的那一趟、或用老服务时思考还会回来，
        // 那时只留一句状态，不把英文草稿贴上屏。
        var thinking = false;
        var reply = await client.ChatStreamAsync(messages, withTools: false, MaxTokens, delta =>
        {
            if (delta.Kind == "reason")
            {
                if (thinking) { return; }
                thinking = true;
                onDelta?.Invoke(new StreamDelta("note", "模型在思考…"));
                return;
            }
            onDelta?.Invoke(delta);
        }, ct, disableThinking: true).ConfigureAwait(false);

        if (!reply.Ok)
            return new SummaryResult(false, reply.Error, string.Empty, 0, 0);

        // 截断优先判：思考吃光额度时内容也是空的，报「空内容」等于没说
        if (reply.Truncated)
            return new SummaryResult(false,
                reply.Content.Length > 0
                    ? $"输出被截断（max_tokens={MaxTokens}，正文只出来一半）。再点一次；连续截断就换个非推理模型。"
                    : $"输出被截断（max_tokens={MaxTokens}），推理过程把额度吃光了。再点一次；连续这样就把模型换成非推理版。",
                string.Empty, reply.PromptTokens, reply.CompletionTokens);

        var md = reply.Content.Trim();
        if (md.Length == 0)
            return new SummaryResult(false, "模型返回了空内容", string.Empty,
                reply.PromptTokens, reply.CompletionTokens);

        return new SummaryResult(true, string.Empty, md, reply.PromptTokens, reply.CompletionTokens);
    }

    /// <summary>材料直接当 JSON 代码块贴进去 —— 模型对「```json」里的数字最不容易读错。</summary>
    public static string UserPrompt(string digestJson)
    {
        var sb = new StringBuilder(digestJson.Length + 200);
        sb.Append("这是一份磁盘快照的摘要材料（JSON，体量单位是字节，1024 进制）。按约定写一段概述。\n\n");
        sb.Append("```json\n").Append(digestJson).Append("\n```\n");
        return sb.ToString();
    }
}
