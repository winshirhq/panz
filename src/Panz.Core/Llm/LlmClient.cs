using System.Net;
using System.Text;
using System.Text.Json;
using Panz.Core.Evidence;

namespace Panz.Core.Llm;

/// <summary>
/// 流式响应里的一个增量。<c>Kind</c>：
/// <c>text</c> 正文 / <c>reason</c> 推理内容（有的模型才吐）/ <c>tool</c> 开始调某个工具。
/// </summary>
public readonly record struct StreamDelta(string Kind, string Text);

/// <summary>一个待执行的工具调用（模型给的）。</summary>
public sealed record ToolCall(string Id, string Name, string Arguments);

/// <summary>
/// 一次对话的结果。<see cref="Ok"/> 为 false 时只有 <see cref="Error"/> 有意义。
/// <see cref="MessageJson"/> 是响应里那个 <c>message</c> 对象原文 —— 带 tool_calls 的
/// 助手消息必须**原样回灌**给下一轮，自己重新拼会漏字段（有的服务对字段顺序和 null 很挑）。
/// </summary>
public sealed record ChatReply(
    bool Ok,
    string Error,
    string MessageJson,
    string Content,
    IReadOnlyList<ToolCall> ToolCalls,
    int PromptTokens,
    int CompletionTokens,
    string FinishReason = "")
{
    public bool HasToolCalls => ToolCalls.Count > 0;

    /// <summary>
    /// 服务端说的「为什么停」。<c>length</c> = 撞到 max_tokens 被截断 —— 推理模型把
    /// 思考也计入 completion tokens，思考一长，正文刚开头就断了。
    /// 不判这个字段，上层只能看到「内容为空 / 内容很短」，误判成模型抽风。
    /// </summary>
    public bool Truncated => string.Equals(FinishReason, "length", StringComparison.OrdinalIgnoreCase);

    public static ChatReply Fail(string error) => new(false, error, "{}", string.Empty, [], 0, 0);
}

/// <summary>
/// 对话客户端。按 <see cref="AiConfig"/> 的当前档分流：
///   · 自定义档：<c>POST {baseUrl}/v1/chat/completions</c>，请求体带 <c>model</c>（用户自己的 OpenAI 兼容服务）；
///   · 免费试用档：<c>POST https://panzapi.winshir.com/ai/relay</c>（<see cref="AiConfig.TrialEndpoint"/>），
///     请求体**不带 <c>model</c>**，<c>Authorization: Bearer &lt;授权码&gt;</c>。
///
/// 只做一件事：发消息 + 声明工具，把回复拆成「文本」和「要调用的工具」。循环在外面
/// （<see cref="ReviewRunner"/>），因为「什么时候停」属于复核策略，不属于传输层。
///
/// AOT 约束：不用 <c>JsonSerializer.Serialize&lt;T&gt;</c>（需要 source-gen 上下文），
/// 请求体手拼、响应用 <see cref="JsonDocument"/> 读。这也顺带保证了发出去的字节形状可控。
/// </summary>
public sealed class LlmClient
{
    private const string NotConfiguredError =
        "模型未配置：设置 → 模型配置（自定义填接口地址 / 模型 / API Key，或免费试用填授权码）";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        // 复核是低频操作，连接池开小一点，避免占着不放
        MaxConnectionsPerServer = 2,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(90),
    };

    private readonly AiConfig _config;
    private readonly HttpClient _http;

    public LlmClient(AiConfig config) : this(config, null)
    {
    }

    /// <summary>测试可注入独立 <see cref="HttpClient"/>（缺省走进程内共享连接池）。</summary>
    public LlmClient(AiConfig config, HttpClient? http)
    {
        _config = config;
        _http = http ?? Http;
    }

    private string RequestUrl() => _config.IsTrial
        ? AiConfig.TrialEndpoint
        : _config.Custom.ChatCompletionsUrl();

    private string ApiKey => _config.IsTrial ? _config.TrialKey : _config.Custom.ApiKey;

    /// <summary>
    /// 发一轮对话。<paramref name="messages"/> 是**已经序列化好的消息对象**数组
    /// （<c>["{...}","{...}"]</c>），这样工具结果和助手原文都能原样追加。
    /// </summary>
    public async Task<ChatReply> ChatAsync(
        IReadOnlyList<string> messages,
        bool withTools,
        int maxTokens,
        CancellationToken ct)
    {
        if (!_config.IsReady)
            return ChatReply.Fail(NotConfiguredError);

        var url = RequestUrl();
        if (url.Length == 0)
            return ChatReply.Fail("接口地址为空");

        var body = BuildBody(messages, withTools, maxTokens, stream: false, includeUsage: false);

        using var request = MakeRequest(url, body);

        HttpResponseMessage response;
        string text;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ChatReply.Fail("请求超时（90 秒）。模型或网络太慢，换个小模型或稍后再试。");
        }
        catch (HttpRequestException ex)
        {
            return ChatReply.Fail($"连不上 {url}：{ex.Message}");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                return ChatReply.Fail(DescribeHttpFailure(response.StatusCode, text));

            return Parse(text);
        }
    }

    /// <summary>
    /// 流式发一轮。每收到一段增量回调一次，返回的 <see cref="ChatReply"/> 跟非流式同构 ——
    /// 上层（<see cref="ReviewRunner"/>）不需要为流式写第二套循环。
    ///
    /// 助手消息对象在流式下只能自己拼：非流式那条是服务端给的原文，流式下每块都是增量。
    /// 拼的是 OpenAI 标准形状，回灌下一轮够用。
    /// </summary>
    public async Task<ChatReply> ChatStreamAsync(
        IReadOnlyList<string> messages,
        bool withTools,
        int maxTokens,
        Action<StreamDelta>? onDelta,
        CancellationToken ct,
        bool disableThinking = false)
    {
        if (!_config.IsReady)
            return ChatReply.Fail(NotConfiguredError);

        var url = RequestUrl();
        if (url.Length == 0)
            return ChatReply.Fail("接口地址为空");

        // 降级重试，最多三趟，每趟只丢一个可选字段：先丢 stream_options，再丢 thinking。
        //   · 丢 stream_options 要看报错原文 —— 别的 400 也长这样，不能把「模型名不存在」
        //     当成字段问题重试。
        //   · 丢 thinking 不看原文 —— 不认自定义字段的服务说法各异（unknown field /
        //     Unrecognized request argument / extra inputs are not permitted），逐个枚举
        //     不如直接降级；400 没有生成正文，重发不花钱。
        // 只有 400 才降级；5xx / 429 直接报，别拿重试掩盖。
        var includeUsage = true;
        var thinkingOff = disableThinking;
        var maxAttempts = disableThinking ? 3 : 2;
        var lastError = "请求被拒";

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var body = BuildBody(messages, withTools, maxTokens, stream: true, includeUsage, thinkingOff);

            HttpResponseMessage response;
            try
            {
                using var request = MakeRequest(url, body);
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return ChatReply.Fail("请求超时（90 秒）。模型或网络太慢，换个小模型或稍后再试。");
            }
            catch (HttpRequestException ex)
            {
                return ChatReply.Fail($"连不上 {url}：{ex.Message}");
            }

            if (response.IsSuccessStatusCode)
            {
                using (response)
                    return await ReadStreamAsync(response, onDelta, ct).ConfigureAwait(false);
            }

            var status = response.StatusCode;
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            response.Dispose();

            if (status != HttpStatusCode.BadRequest)
                return ChatReply.Fail(DescribeHttpFailure(status, text));

            lastError = DescribeHttpFailure(status, text);

            if (includeUsage
                && (text.Contains("stream_options", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("include_usage", StringComparison.OrdinalIgnoreCase)))
            {
                includeUsage = false;
                continue;
            }

            if (thinkingOff)
            {
                thinkingOff = false;
                continue;
            }

            return ChatReply.Fail(lastError);
        }

        return ChatReply.Fail(lastError);
    }

    private string BuildBody(
        IReadOnlyList<string> messages, bool withTools, int maxTokens, bool stream, bool includeUsage,
        bool thinkingOff = false)
    {
        var body = new StringBuilder(8192);
        body.Append('{');
        // 免费试用档走 /ai/relay：请求体**不带 model**（服务端固定上游模型）。自定义档保持原样带 model。
        if (!_config.IsTrial)
            body.Append("\"model\":").Append(Quote(_config.Custom.Model)).Append(',');
        body.Append("\"messages\":[").Append(string.Join(",", messages)).Append(']');

        if (withTools)
            body.Append(",\"tools\":").Append(ReviewToolSpecs.ToOpenAiToolsJson())
                .Append(",\"tool_choice\":\"auto\"");

        // 关思考要显式发：deepseek 从 V4 起两个模型（flash / v4-pro）都能思考，默认开，
        // 不再靠模型名区分推理能力。`thinking` 优先于 `reasoning_effort`，所以只发这一个。
        // 非 deepseek 的 OpenAI 兼容服务多半不认这个字段 → 上面有一趟不带它的重试。
        if (thinkingOff)
            body.Append(",\"thinking\":{\"type\":\"disabled\"}");

        // temperature 0：只压低随机性，**不保证可复现**。MoE 路由、模型版本漂移、厂商实现
        // 差异、以及 BYOK 下用户各配各的模型，都会让同一条证据得出不同结论 —— 这是生成式
        // 模型的固有性质，不是参数能解决的。审计靠 review_calls 记「这一轮模型到底看了什么」，
        // 不靠「两次跑出同一答案」。官方通道的意义在于指纹库命中后判定由规则给出（确定性），
        // 而不是靠这个字段。另：deepseek-flash 的 thinking 模式下本字段无效 ——
        // 概述那条请求发了 thinking:disabled，所以那边 temperature 0 是生效的；
        // 复核不关思考，temperature 在思考模式下就是摆设。
        body.Append(",\"temperature\":0");
        if (maxTokens > 0)
            body.Append(",\"max_tokens\":").Append(maxTokens);

        if (stream)
        {
            body.Append(",\"stream\":true");
            if (includeUsage)
                // 只在最后一块里讨用量。不是所有 OpenAI 兼容实现都认这个字段，
                // 认不出的直接 400 —— 所以上面有一次不带它的重试。
                body.Append(",\"stream_options\":{\"include_usage\":true}");
        }

        body.Append('}');
        return body.ToString();
    }

    private HttpRequestMessage MakeRequest(string url, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + ApiKey);
        return request;
    }

    private static async Task<ChatReply> ReadStreamAsync(
        HttpResponseMessage response, Action<StreamDelta>? onDelta, CancellationToken ct)
    {
        var content = new StringBuilder(1024);
        var slots = new List<StreamingCall>(2);
        var promptTokens = 0;
        var completionTokens = 0;
        var finishReason = string.Empty;

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (true)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0) continue;

                // SSE 里只有 data: 行有内容，event: / id: / retry: 与心跳注释一律跳过
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var payload = line[5..].Trim();
                if (payload.Length == 0) continue;
                if (payload == "[DONE]") break;

                finishReason = Accumulate(payload, content, slots, onDelta,
                    ref promptTokens, ref completionTokens) ?? finishReason;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ChatReply.Fail("读取流式响应超时（90 秒）");
        }
        catch (IOException ex)
        {
            return ChatReply.Fail("读取流式响应失败：" + ex.Message);
        }

        // 只认有名字的槽位：有的服务会先发一个空 tool_calls 块占 index
        var items = new List<StreamingCall>(slots.Count);
        foreach (var slot in slots)
            if (slot.Name.Length > 0) items.Add(slot);

        var calls = new List<ToolCall>(items.Count);
        for (var i = 0; i < items.Count; i++)
            calls.Add(new ToolCall(
                items[i].Id.Length > 0 ? items[i].Id : "call_" + i,
                items[i].Name,
                items[i].Arguments.ToString()));

        return new ChatReply(true, string.Empty,
            BuildAssistantMessage(content.ToString(), items),
            content.ToString(), calls, promptTokens, completionTokens, finishReason);
    }

    /// <summary>解析一块 SSE。返回这块钱里带的 <c>finish_reason</c>（没有就 null）。</summary>
    private static string? Accumulate(
        string payload, StringBuilder content, List<StreamingCall> slots,
        Action<StreamDelta>? onDelta, ref int promptTokens, ref int completionTokens)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return null;   // 半截块 / keep-alive：丢掉比让整轮失败强
        }

        using (doc)
        {
            var root = doc.RootElement;

            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("prompt_tokens", out var p) && p.ValueKind == JsonValueKind.Number
                    && p.TryGetInt32(out var pv)) promptTokens = pv;
                if (usage.TryGetProperty("completion_tokens", out var c) && c.ValueKind == JsonValueKind.Number
                    && c.TryGetInt32(out var cv)) completionTokens = cv;
            }

            if (!root.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
                return null;

            // finish_reason 跟 delta 同层，通常在最后一块
            var finish = choices[0].TryGetProperty("finish_reason", out var fr)
                         && fr.ValueKind == JsonValueKind.String
                ? fr.GetString() ?? string.Empty
                : string.Empty;

            if (!choices[0].TryGetProperty("delta", out var delta)) return finish;

            // 推理模型（o1 / deepseek-r1 一类）先吐 reasoning_content，正文之后才来
            if (delta.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
            {
                var think = rc.GetString() ?? string.Empty;
                if (think.Length > 0) onDelta?.Invoke(new StreamDelta("reason", think));
            }

            if (delta.TryGetProperty("content", out var cc) && cc.ValueKind == JsonValueKind.String)
            {
                var text = cc.GetString() ?? string.Empty;
                if (text.Length > 0)
                {
                    content.Append(text);
                    onDelta?.Invoke(new StreamDelta("text", text));
                }
            }

            if (!delta.TryGetProperty("tool_calls", out var toolCalls)
                || toolCalls.ValueKind != JsonValueKind.Array)
                return finish;

            foreach (var call in toolCalls.EnumerateArray())
            {
                var index = call.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number
                    && ix.TryGetInt32(out var iv) ? iv : 0;
                while (slots.Count <= index) slots.Add(new StreamingCall());
                var slot = slots[index];

                if (call.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                {
                    var value = id.GetString() ?? string.Empty;
                    if (value.Length > 0) slot.Id = value;
                }

                if (!call.TryGetProperty("function", out var fn)) continue;

                if (fn.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String)
                {
                    var name = nm.GetString() ?? string.Empty;
                    if (name.Length > 0 && slot.Name.Length == 0)
                    {
                        slot.Name = name;
                        onDelta?.Invoke(new StreamDelta("tool", name));
                    }
                }

                if (fn.TryGetProperty("arguments", out var ar) && ar.ValueKind == JsonValueKind.String)
                    slot.Arguments.Append(ar.GetString());
            }

            return finish;
        }
    }

    private static string BuildAssistantMessage(string content, List<StreamingCall> items)
    {
        var sb = new StringBuilder(256);
        sb.Append("{\"role\":\"assistant\",\"content\":").Append(Quote(content));

        if (items.Count > 0)
        {
            sb.Append(",\"tool_calls\":[");
            for (var i = 0; i < items.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var id = items[i].Id.Length > 0 ? items[i].Id : "call_" + i;
                sb.Append("{\"id\":").Append(Quote(id))
                  .Append(",\"type\":\"function\",\"function\":{\"name\":").Append(Quote(items[i].Name))
                  .Append(",\"arguments\":").Append(Quote(items[i].Arguments.ToString())).Append("}}");
            }
            sb.Append(']');
        }

        return sb.Append('}').ToString();
    }

    /// <summary>流式下一块一块拼出来的工具调用（可变，所以是 class）。</summary>
    private sealed class StreamingCall
    {
        public string Id = string.Empty;
        public string Name = string.Empty;
        public readonly StringBuilder Arguments = new();
    }

    /// <summary>
    /// 冒烟用的最小请求：一条 user 消息，不要工具。只服务**自定义档**（验「地址 + key + 模型名」三件套）；
    /// 免费试用档没有测试连接（服务端也没有探活短路），直接返回提示、不发请求。
    /// </summary>
    public async Task<(bool Ok, string Message)> PingAsync(CancellationToken ct)
    {
        if (_config.IsTrial)
            return (false, "免费试用档没有测试连接：填好授权码保存即可");

        var reply = await ChatAsync([Message("user", "ping")], withTools: false, maxTokens: 8, ct)
            .ConfigureAwait(false);

        if (!reply.Ok)
            return (false, reply.Error);

        var text = reply.Content.Replace('\n', ' ').Trim();
        return (true, text.Length > 0 ? text : "（模型回了空内容，但连接是通的）");
    }

    private static ChatReply Parse(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;

            if (!root.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                return ChatReply.Fail("响应里没有 choices：" + Clip(text));
            }

            var choice = choices[0];
            if (!choice.TryGetProperty("message", out var message))
                return ChatReply.Fail("响应里没有 message：" + Clip(text));

            var content = message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString() ?? string.Empty
                : string.Empty;

            var calls = new List<ToolCall>(2);
            if (message.TryGetProperty("tool_calls", out var toolCalls)
                && toolCalls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in toolCalls.EnumerateArray())
                {
                    var id = call.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String
                        ? i.GetString() ?? string.Empty
                        : string.Empty;
                    if (!call.TryGetProperty("function", out var fn)) continue;
                    var name = fn.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                        ? n.GetString() ?? string.Empty
                        : string.Empty;
                    var args = fn.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String
                        ? a.GetString() ?? "{}"
                        : "{}";
                    if (name.Length > 0)
                        calls.Add(new ToolCall(id, name, args));
                }
            }

            var prompt = 0;
            var completion = 0;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("prompt_tokens", out var pt) && pt.ValueKind == JsonValueKind.Number)
                    prompt = pt.TryGetInt32(out var p) ? p : 0;
                if (usage.TryGetProperty("completion_tokens", out var ctk) && ctk.ValueKind == JsonValueKind.Number)
                    completion = ctk.TryGetInt32(out var q) ? q : 0;
            }

            var finishReason = choice.TryGetProperty("finish_reason", out var fr)
                               && fr.ValueKind == JsonValueKind.String
                ? fr.GetString() ?? string.Empty
                : string.Empty;

            return new ChatReply(true, string.Empty, message.GetRawText(), content, calls,
                prompt, completion, finishReason);
        }
        catch (JsonException)
        {
            return ChatReply.Fail("响应不是合法 JSON：" + Clip(text));
        }
    }

    private string DescribeHttpFailure(HttpStatusCode status, string text)
    {
        var hint = (int)status switch
        {
            401 => _config.IsTrial ? "授权码无效或已过期" : "密钥无效或已过期",
            403 => "密钥没有该模型的权限",
            404 => "地址不对（多半是少填或多填了 /v1），或者模型名不存在",
            429 => "限流 / 余额不足",
            >= 500 => "服务端错误，稍后再试",
            _ => "请求被拒",
        };

        return $"HTTP {(int)status} {hint}。{Clip(text)}";
    }

    private static string Clip(string text)
    {
        var t = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return t.Length <= 300 ? t : t[..300] + "…";
    }

    /// <summary>拼一条消息对象。</summary>
    public static string Message(string role, string content)
        => "{\"role\":" + Quote(role) + ",\"content\":" + Quote(content) + "}";

    public static string Quote(string? value) => "\"" + EvidenceFiles.Escape(value ?? string.Empty) + "\"";
}
