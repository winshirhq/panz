using System.Text;
using System.Text.Json;
using Panz.Core.Evidence;

namespace Panz.Core.Llm;

/// <summary>
/// 模型配置。<c>%USERPROFILE%\.panz\model.json</c>。
///
/// 为什么放家目录而不是 <c>%LOCALAPPDATA%\Winshir\Panz\</c>：这是用户的明确要求 ——
/// 家目录下这一份是「跟人走」的，换机器拷过去就能用；<c>settings.json</c> 那套是「跟这台机器走」。
/// 代价是它不在 App 的清理范围内，卸载不会删（连同 key 一起留着，这是有意的：
/// 卸载程序不该偷偷删用户的密钥文件）。
///
/// key 只写不读回来：页面拿到的永远是 <see cref="HasApiKey"/>，绝不把明文回传给页面 ——
/// 页面里跑的是 HTML/JS，一次 <c>console.log</c> 或崩溃快照就可能把它带出去。
/// </summary>
public sealed class ModelConfig
{
    /// <summary>接口地址。OpenAI 兼容的 <c>/chat/completions</c> 都认。</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>模型名，例如 <c>deepseek-chat</c> / <c>gpt-4o-mini</c>。</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>API Key。空串表示没配。</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// 复核取证预算（隐藏手改入口，2026-12-23）：只在自定义档生效 ——
    /// 免费试用档（<c>ai.mode=trial</c>）恒用默认 6 / 3 / 12，忽略本文件里的同名字段。
    ///
    /// 三个字段都可省略，且**不写进默认生成的 model.json**（<see cref="Save"/> 只写
    /// baseUrl / model / apiKey）；设置界面也不显示。用户手写到本文件的字段继续生效，
    /// 保存其它配置时原样回写、不丢。
    /// 缺失 / 非数字 / 超界一律回落该字段默认值（不因坏字段让配置不可用）：
    ///   · <c>maxRounds</c>        复核最多几轮，默认 6，合法 1–20（含）
    ///   · <c>maxCallsPerRound</c> 单轮最多取证调用次数，默认 3，合法 1–10（含）
    ///   · <c>maxEvidenceCalls</c> 整条复核累计最多取证调用次数，默认 12，合法 1–60（含）
    /// </summary>
    public const int DefaultMaxRounds = 6;
    public const int DefaultMaxCallsPerRound = 3;
    public const int DefaultMaxEvidenceCalls = 12;
    public const int MaxRoundsLimit = 20;
    public const int MaxCallsPerRoundLimit = 10;
    public const int MaxEvidenceCallsLimit = 60;

    /// <summary>复核最多几轮（默认 6，1–20）。自定义档可手改 <c>model.json</c>；试用档不读它。</summary>
    public int MaxRounds { get; set; } = DefaultMaxRounds;

    /// <summary>单轮最多取证调用次数（默认 3，1–10）。自定义档可手改 <c>model.json</c>；试用档不读它。</summary>
    public int MaxCallsPerRound { get; set; } = DefaultMaxCallsPerRound;

    /// <summary>整条复核累计最多取证调用次数（默认 12，1–60）。自定义档可手改；试用档不读它。</summary>
    public int MaxEvidenceCalls { get; set; } = DefaultMaxEvidenceCalls;

    public bool HasApiKey => ApiKey.Length > 0;

    public bool IsReady => BaseUrl.Length > 0 && Model.Length > 0 && ApiKey.Length > 0;

    /// <summary>给页面看的摘要，**不含 key**。</summary>
    public string Describe() => IsReady
        ? $"{Model} @ {BaseUrl}"
        : "未配置";

    public static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".panz");

    public static string DefaultPath => Path.Combine(DirectoryPath, "model.json");

    /// <summary>
    /// 读配置。文件不存在 / 坏掉都返回空配置（不抛）—— 没配模型不是错误，
    /// 只是复核按钮点不了。
    /// </summary>
    public static ModelConfig Load(string? path = null)
    {
        path ??= DefaultPath;
        var cfg = new ModelConfig();

        if (!File.Exists(path))
            return cfg;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            cfg.BaseUrl = Str(root, "baseUrl");
            cfg.Model = Str(root, "model");
            cfg.ApiKey = Str(root, "apiKey");
            // 三个预算字段相互独立；缺失 / 非数字 / 超界都回落各自默认值（见类注释）
            cfg.MaxRounds = IntInRange(root, "maxRounds", 1, MaxRoundsLimit, DefaultMaxRounds);
            cfg.MaxCallsPerRound = IntInRange(root, "maxCallsPerRound", 1, MaxCallsPerRoundLimit, DefaultMaxCallsPerRound);
            cfg.MaxEvidenceCalls = IntInRange(root, "maxEvidenceCalls", 1, MaxEvidenceCallsLimit, DefaultMaxEvidenceCalls);
        }
        catch (JsonException)
        {
            // 坏文件当没配。**不要**在这里自动覆盖 —— 用户可能正拿编辑器改到一半。
        }

        return cfg;
    }

    /// <summary>
    /// 存盘。**key 为空时保留原值**：页面永远拿不到明文，用户只是想改模型名时
    /// 输入框是空的，这时候把 key 清掉就等于「改个模型名把密钥删了」。
    /// 只写 baseUrl / model / apiKey 三项；文件里已有的手写预算字段（<c>maxRounds</c> /
    /// <c>maxCallsPerRound</c> / <c>maxEvidenceCalls</c>）原样保留，不主动写出新字段。
    /// </summary>
    public void Save(string? path = null, bool keepExistingKeyWhenEmpty = true)
    {
        path ??= DefaultPath;

        if (keepExistingKeyWhenEmpty && ApiKey.Length == 0)
        {
            var old = Load(path);
            if (old.ApiKey.Length > 0)
                ApiKey = old.ApiKey;
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = new StringBuilder(256)
            .Append("{\n  \"baseUrl\": \"").Append(EvidenceFiles.Escape(BaseUrl)).Append('"')
            .Append(",\n  \"model\": \"").Append(EvidenceFiles.Escape(Model)).Append('"')
            .Append(",\n  \"apiKey\": \"").Append(EvidenceFiles.Escape(ApiKey)).Append('"');
        // 默认生成的 model.json 只写 baseUrl / model / apiKey —— 三个预算字段是隐藏手改入口，
        // 不主动写出；但用户已在文件里手写的同名字段原样回写，保存其它项不丢（见方法注释）。
        AppendExistingBudgetFields(json, path);
        json.Append("\n}\n");

        // 先写临时文件再替换：写到一半崩掉不会留下半截 JSON（那会被当成「没配」）
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json.ToString(), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// 去掉尾部斜杠、补上 <c>/v1</c> 的常规写法差异：用户填 <c>https://api.x.com</c>
    /// 和 <c>https://api.x.com/v1</c> 都应该能用。**只在没有路径段时补 <c>/v1</c>** ——
    /// 有的服务地址本身就是 <c>.../v1/chat/completions</c> 的父级，硬补会变两层。
    /// </summary>
    public string ChatCompletionsUrl()
    {
        var b = BaseUrl.Trim().TrimEnd('/');
        if (b.Length == 0) return string.Empty;

        // 已经带了版本段或路径（含 /v1、/openai、/api 等）就按原样拼
        var afterHost = b.IndexOf("://", StringComparison.Ordinal) is var i && i >= 0
            ? b[(i + 3)..]
            : b;
        var slash = afterHost.IndexOf('/');
        var hasPath = slash >= 0;

        return (hasPath ? b : b + "/v1") + "/chat/completions";
    }

    private static string Str(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>读一个整数配置；缺失 / 非数字 / 非整数 / 超界一律返回 <paramref name="fallback"/>。</summary>
    private static int IntInRange(JsonElement root, string name, int min, int max, int fallback)
    {
        if (!root.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number)
            return fallback;
        if (!v.TryGetInt32(out var n) || n < min || n > max)
            return fallback;
        return n;
    }

    private static readonly string[] BudgetFieldNames = ["maxRounds", "maxCallsPerRound", "maxEvidenceCalls"];

    /// <summary>
    /// 已有 model.json 里手写的预算字段（<c>maxRounds</c> / <c>maxCallsPerRound</c> /
    /// <c>maxEvidenceCalls</c>）原样追加回写 —— 保留用户手写的值（即使不在合法范围也原样留着，
    /// 下一次 Load 会按默认值回落，但不能悄悄把人家写的字段删掉）。
    /// 新文件 / 坏 JSON 时一个都不写：默认生成的文件只有三项。
    /// </summary>
    private static void AppendExistingBudgetFields(StringBuilder json, string path)
    {
        if (!File.Exists(path))
            return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;
            foreach (var name in BudgetFieldNames)
            {
                if (root.TryGetProperty(name, out var v))
                    json.Append(",\n  \"").Append(name).Append("\": ").Append(v.GetRawText());
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // 旧文件读不了：保存只写三项，不冒险覆盖预算字段
        }
    }
}
