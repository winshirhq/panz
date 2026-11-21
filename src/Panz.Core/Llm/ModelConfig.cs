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

    /// <summary>单轮复核最多几轮工具往返。给大一点没用 —— 好模型 2~3 轮就下结论了。</summary>
    public int MaxRounds { get; set; } = 6;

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
            if (root.TryGetProperty("maxRounds", out var r) && r.ValueKind == JsonValueKind.Number
                && r.TryGetInt32(out var rounds) && rounds is > 0 and <= 20)
            {
                cfg.MaxRounds = rounds;
            }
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
            .Append(",\n  \"apiKey\": \"").Append(EvidenceFiles.Escape(ApiKey)).Append('"')
            .Append(",\n  \"maxRounds\": ").Append(MaxRounds)
            .Append("\n}\n")
            .ToString();

        // 先写临时文件再替换：写到一半崩掉不会留下半截 JSON（那会被当成「没配」）
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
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
}
