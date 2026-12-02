using System.Text;
using Panz.Core.Store;

namespace Panz.Core.Llm;

/// <summary>一轮复核的结果。</summary>
public sealed record ReviewOutcome(
    bool Ok,
    string Error,
    string Path,
    string DecisionJson,
    string FinalText,
    int Rounds,
    int PromptTokens,
    int CompletionTokens)
{
    public bool HasDecision => DecisionJson.Length > 0;

    /// <summary>
    /// 收尾轮里模型写下的「为什么定不了」（查了什么、缺什么）。没有就是空串。
    ///
    /// 不进 <see cref="DecisionJson"/>：它不是结论，不能当形态用；但它是这一轮唯一的产出，
    /// 要回填到备注里、也要落进审计。
    /// </summary>
    public string UndecidedNote { get; init; } = string.Empty;

    public static ReviewOutcome Fail(string path, string error)
        => new(false, error, path, string.Empty, string.Empty, 0, 0, 0);
}

/// <summary>
/// 复核过程中推给界面的一条事件。<see cref="Kind"/>：
/// <c>round</c> 新一轮 / <c>text</c> 正文增量 / <c>reason</c> 推理增量 /
/// <c>tool</c> 要调某个工具 / <c>toolresult</c> 工具结果 / <c>error</c> / <c>done</c>。
/// 只给结构，JSON 由宿主拼 —— 界面怎么显示（流式窗口 / 日志 / 静默）不该影响这一层。
/// </summary>
public sealed record ReviewEvent(string Kind, string Text, string Detail = "");

/// <summary>
/// 带工具的复核循环：发消息 → 模型要工具 → 本地执行 → 回灌 → 直到 decide 或轮数用完。
///
/// 为什么循环在这里而不是在 LlmClient：传输层只该管一次请求。「什么时候停」
/// （下了结论 / 轮数用完 / 模型不再要工具）是复核策略，将来换成多轮复核或换模型都只改这里。
/// </summary>
public static class ReviewRunner
{
    /// <summary>
    /// 一次结论生成的上限 token。工具调用的 arguments 是 JSON，给少了会被截断成半截；
    /// 推理模型的思考也占这个额度，所以按「思考 1~2k + 一个 decide 的 JSON」留余量。
    /// </summary>
    private const int MaxTokens = 3000;

    public static async Task<ReviewOutcome> RunAsync(
        ReviewTools tools,
        PendingRow item,
        ModelConfig config,
        CancellationToken ct,
        Action<string>? log = null,
        Action<ReviewEvent>? onEvent = null)
    {
        if (!config.IsReady)
            return ReviewOutcome.Fail(item.Path, "模型未配置（设置 → 模型配置）");

        // 空系统提示词 = 内置资源没打进来，且数据目录下也没有覆盖文件。没有判据的取证只会乱下结论，
        // 直接报错比发一次空提示词便宜。
        var system = ReviewPrompt.System(tools.Categories);
        if (system.Length == 0)
            return ReviewOutcome.Fail(item.Path,
                "没有复核提示词：内置资源缺失，数据目录下也没有 review_prompt.md");

        var client = new LlmClient(config);
        var messages = new List<string>(8)
        {
            LlmClient.Message("system", system),
            LlmClient.Message("user", UserPrompt(item, tools.PendingPath, tools.Categories)),
        };

        var promptTokens = 0;
        var completionTokens = 0;
        var roundsUsed = 0;

        for (var round = 1; round <= config.MaxRounds; round++)
        {
            // 取证额度已经用光：剩下的轮次只会有「额度已用完」的拒绝，白烧 token。
            // 直接去收尾轮 —— 那边至少能换回一句「定不了」或一个结论。
            if (tools.RemainingCalls == 0)
                break;

            roundsUsed = round;
            onEvent?.Invoke(new ReviewEvent("round", round.ToString()));
            // 重置「本轮已用」。漏了这句，单轮 3 次的上限就变成整条上限，
            // 第 4 次调用起全被「这一轮用完」拒掉。
            tools.BeginRound();

            // 每轮开头都把「第几轮 / 最多几轮 / 本轮和整条还剩多少」说一遍，第 1 轮也发。
            // 一次请求就是一轮，工具返回里任何数字都要等下一轮才读得到，那时已经过期 ——
            // 所以返回体干脆不带额度，全部在这一步、发请求之前说。见 ReviewPrompt.RoundHeader。
            messages.Add(LlmClient.Message("user",
                ReviewPrompt.RoundHeader(round, config.MaxRounds, tools.RemainingCalls)));

            // 流式：正文一段一段往界面上贴。用 ChatStreamAsync 而不是 ChatAsync，
            // 非流式那一轮在界面上是「十几秒没有任何反应」，用户没法判断是不是卡住了。
            var reply = await client.ChatStreamAsync(messages, withTools: true, MaxTokens,
                delta => onEvent?.Invoke(new ReviewEvent(delta.Kind, delta.Text)), ct,
                categories: tools.Categories)
                .ConfigureAwait(false);

            if (!reply.Ok)
            {
                onEvent?.Invoke(new ReviewEvent("error", reply.Error));
                return ReviewOutcome.Fail(item.Path, $"第 {round} 轮：{reply.Error}");
            }

            promptTokens += reply.PromptTokens;
            completionTokens += reply.CompletionTokens;

            // 助手消息必须原样回灌：带 tool_calls 的那条少一个字段，下一轮就会被服务端拒
            messages.Add(reply.MessageJson);

            if (!reply.HasToolCalls)
            {
                // 模型没要工具也没下结论 —— 通常是「证据不足，交人工」。把它的话带出去。
                log?.Invoke($"第 {round} 轮：模型未调用工具，结束（{reply.Content.Length} 字）");
                // t 放模型写的判断依据（note），d 放形态摘要 —— 两样分开，
                // 界面上结论一行、依据一段，混在一起读不成句
                onEvent?.Invoke(new ReviewEvent("done",
                    tools.DecisionJson is null ? string.Empty : NoteOf(tools.DecisionJson),
                    tools.DecisionJson is null ? "模型没有下结论" : Describe(tools.DecisionJson)));
                return new ReviewOutcome(true, string.Empty, tools.PendingPath,
                    tools.DecisionJson ?? string.Empty, reply.Content, round, promptTokens, completionTokens);
            }

            foreach (var call in reply.ToolCalls)
            {
                var result = tools.Call(call.Name, call.Arguments);
                log?.Invoke($"第 {round} 轮：{call.Name} → {(result.Ok ? "ok" : "err")} {result.Bytes} B");
                onEvent?.Invoke(new ReviewEvent("toolresult", call.Name,
                    (result.Ok ? "ok" : "失败") + "　" + Human(result.Bytes)));
                messages.Add(ToolMessage(call.Id, result.Json));
            }

            // 已经落了结论就不再问第二轮：再问一次只会让模型改动自己刚说的话
            if (tools.DecisionJson is not null)
            {
                onEvent?.Invoke(new ReviewEvent("done",
                    NoteOf(tools.DecisionJson), Describe(tools.DecisionJson)));
                return new ReviewOutcome(true, string.Empty, tools.PendingPath,
                    tools.DecisionJson, reply.Content, round, promptTokens, completionTokens);
            }
        }

        // ---- 收尾轮 ----
        //
        // 为什么还要多问一次：轮次跑满 / 额度用光时模型往往还差一步 —— 就差一次 decide。
        // 直接判「没结论」，用户拿到的是一句「轮数用完」，等于这一轮白花。
        // 再问一次，只给 decide 和 undecided 两个出口，逼它在两者之间选：
        // 要么落结论，要么说清「查了什么、为什么还不行」。
        var finalIndex = roundsUsed + 1;
        tools.BeginFinalRound();
        onEvent?.Invoke(new ReviewEvent("final", finalIndex.ToString()));
        messages.Add(LlmClient.Message("user", ReviewPrompt.FinalRound(roundsUsed, tools.EvidenceCalls)));

        var last = await client.ChatStreamAsync(messages, withTools: true, MaxTokens,
            delta => onEvent?.Invoke(new ReviewEvent(delta.Kind, delta.Text)), ct,
            categories: tools.Categories, onlyTools: ReviewToolSpecs.FinalRoundTools)
            .ConfigureAwait(false);

        if (!last.Ok)
        {
            onEvent?.Invoke(new ReviewEvent("error", last.Error));
            return ReviewOutcome.Fail(item.Path, $"收尾轮：{last.Error}");
        }

        promptTokens += last.PromptTokens;
        completionTokens += last.CompletionTokens;
        messages.Add(last.MessageJson);

        foreach (var call in last.ToolCalls)
        {
            var result = tools.Call(call.Name, call.Arguments);
            log?.Invoke($"收尾轮：{call.Name} → {(result.Ok ? "ok" : "err")} {result.Bytes} B");
            onEvent?.Invoke(new ReviewEvent("toolresult", call.Name,
                (result.Ok ? "ok" : "失败") + "　" + Human(result.Bytes)));
            messages.Add(ToolMessage(call.Id, result.Json));
        }

        if (tools.DecisionJson is not null)
        {
            onEvent?.Invoke(new ReviewEvent("done",
                NoteOf(tools.DecisionJson), Describe(tools.DecisionJson)));
            return new ReviewOutcome(true, string.Empty, tools.PendingPath,
                tools.DecisionJson, last.Content, finalIndex, promptTokens, completionTokens);
        }

        // 没下结论。模型说的那句「为什么」要原样带出去 —— 界面上是备注，审计里是证据。
        var why = tools.RemainingCalls == 0
            ? "取证额度用完"
            : $"轮次用完（{config.MaxRounds} 轮）";
        var undecided = tools.UndecidedNote ?? last.Content.Trim();

        onEvent?.Invoke(new ReviewEvent("done", undecided, why + "，模型没有下结论"));
        return new ReviewOutcome(true, string.Empty, tools.PendingPath,
            string.Empty, undecided, finalIndex, promptTokens, completionTokens)
        {
            UndecidedNote = undecided,
        };
    }

    /// <summary>decide 里的 note：模型写的判断依据。给流式窗口的「依据」段用。</summary>
    private static string NoteOf(string decisionJson)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(decisionJson);
            return doc.RootElement.TryGetProperty("note", out var v)
                   && v.ValueKind == System.Text.Json.JsonValueKind.String
                ? v.GetString() ?? string.Empty
                : string.Empty;
        }
        catch (System.Text.Json.JsonException)
        {
            return string.Empty;
        }
    }

    /// <summary>把 decide 的 JSON 压成一句人能读的话，给流式窗口的收尾行用。</summary>
    private static string Describe(string decisionJson)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(decisionJson);
            var r = doc.RootElement;
            static string S(System.Text.Json.JsonElement e, string name)
                => e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
                    ? v.GetString() ?? string.Empty : string.Empty;

            var form = S(r, "form");
            var app = S(r, "app");
            var cat = S(r, "cat");

            return form switch
            {
                "app" => "主体「" + app + "」· " + cat,
                "wide" => "容器（子目录各自判）",
                "nonapp" => "杂项（无主）",
                _ => form,
            };
        }
        catch (System.Text.Json.JsonException)
        {
            return string.Empty;
        }
    }

    private static string Human(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        string[] units = ["KB", "MB"];
        double value = bytes;
        var unit = -1;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString(value >= 100 ? "F1" : "F0") + " " + units[unit];
    }

    /// <summary>
    /// 告诉模型「判哪条」。客观数据给全，derive 的建议标注成「建议，不是证据」——
    /// 否则模型会把上一层的结论当事实照抄。
    ///
    /// <paramref name="categories"/> 放这里而不是系统提示词：系统提示词要当固定前缀用，
    /// 一旦掺进随库变化的类别表，上游的上下文缓存就整段失效（缓存命中价差 50 倍）。
    /// 用户消息本来就逐条不同，类别挂在这儿不额外损失什么。
    /// </summary>
    public static string UserPrompt(PendingRow item, string path, IReadOnlyList<string>? categories = null)
    {
        static string Mb(long bytes) => (bytes / 1048576.0).ToString("F1");

        var sb = new StringBuilder(768);
        sb.Append("待判目录：").Append(path).Append('\n');
        sb.Append("占用：").Append(Mb(item.Alloc)).Append(" MB（按路径口径，含硬链接）")
          .Append("；自身：").Append(Mb(item.OwnAlloc)).Append(" MB")
          .Append("；文件：").Append(item.Files.ToString()).Append('\n');

        if (item.Reason.Length > 0)
            sb.Append("进入待复核的原因：").Append(item.Reason).Append('\n');

        if (item.GuessCat.Length > 0)
            sb.Append("父目录继承的类别：").Append(item.GuessCat).Append('\n');

        if (item.WideParent.Length > 0)
            sb.Append("所属容器（wide）：").Append(item.WideParent).Append('\n');

        // derive 的预填：明说是建议，避免被当成证据
        var suggestion = new List<string>(3);
        if (!string.IsNullOrEmpty(item.Form)) suggestion.Add("form=" + item.Form);
        if (!string.IsNullOrEmpty(item.App)) suggestion.Add("app=" + item.App);
        if (!string.IsNullOrEmpty(item.Cat)) suggestion.Add("cat=" + item.Cat);
        if (!string.IsNullOrEmpty(item.Note)) suggestion.Add("note=" + item.Note);

        if (suggestion.Count > 0)
        {
            sb.Append("\n上一步（确定性推导）的建议，**只是建议不是证据**，可以推翻：\n  ")
              .Append(string.Join("；", suggestion)).Append('\n');
        }

        // 类别清单挂在用户消息里，不挂系统提示词 —— 系统提示词要当固定前缀用（见方法注释）。
        // 数量也一起给：模型拿到「共 N 个」就不会以为自己看到了全部而漏选。
        if (categories is { Count: > 0 })
        {
            sb.Append("\n可选的 cat（共 ").Append(categories.Count)
              .Append(" 个，只能从这里选，不许自己造）：\n  ")
              .Append(string.Join(" / ", categories)).Append('\n');
        }

        sb.Append("\n结论拿不准就不要调 decide，把查到的东西写清楚留给人工。");
        return sb.ToString();
    }

    private static string ToolMessage(string callId, string content)
        => "{\"role\":\"tool\",\"tool_call_id\":" + LlmClient.Quote(callId)
           + ",\"content\":" + LlmClient.Quote(content) + "}";
}
