using System.Text.Json;

namespace Panz.Core.Llm;

/// <summary>
/// AI 双档配置（2026-12-20 确认）：
///   · <c>custom</c>（自定义）：沿用 <see cref="ModelConfig"/>（<c>%USERPROFILE%\.panz\model.json</c> 的
///     <c>baseUrl</c> / <c>model</c> / <c>apiKey</c> / <c>maxRounds</c>），请求走用户自己的 OpenAI 兼容服务，
///     带 <c>model</c>；
///   · <c>trial</c>（免费试用）：授权码存 <c>&lt;数据根&gt;\settings.json</c> 的 <c>ai.trialKey</c>，
///     接口地址写死为 <see cref="TrialEndpoint"/>（非 OpenAI 兼容路径），请求不带 <c>model</c>。
///
/// <c>settings.json</c> 的 <c>ai.mode</c> 缺省 / 非法一律按 <c>custom</c>；切档不动另一档的配置：
/// <c>model.json</c> 只归自定义档，<c>ai.mode</c> / <c>ai.trialKey</c> 只归免费试用档。
///
/// 桌面端（Panz.App）与 panzcli 共用这一份解析 —— 谁都不再自己读 settings.json 拼。
/// </summary>
public sealed class AiConfig
{
    public const string ModeCustom = "custom";
    public const string ModeTrial = "trial";

    /// <summary>免费试用档写死的接口地址（服务端「非 OpenAI 兼容」新路径，见 server/docs/CONTRACT.md §2）。</summary>
    public const string TrialEndpoint = "https://panzapi.winshir.com/ai/relay";

    public string Mode { get; set; } = ModeCustom;

    /// <summary>免费试用授权码（<c>pz_live_…</c>）。只写不读回页面；这里只在进程内用。</summary>
    public string TrialKey { get; set; } = string.Empty;

    public ModelConfig Custom { get; set; } = new();

    public bool IsTrial => string.Equals(Mode, ModeTrial, StringComparison.Ordinal);

    public bool HasTrialKey => TrialKey.Length > 0;

    /// <summary>复核轮数上限仍来自自定义档的 <c>model.json</c>（默认 6）；免费试用档沿用默认值。</summary>
    public int MaxRounds => Custom.MaxRounds;

    /// <summary>当前选中档是否配齐：自定义看三项齐不齐，免费试用看授权码非空。</summary>
    public bool IsReady => IsTrial ? TrialKey.Length > 0 : Custom.IsReady;

    public string Describe() => IsTrial
        ? (IsReady ? "免费试用（授权码已配置）" : "未配置（免费试用）")
        : Custom.Describe();

    /// <summary>
    /// 统一解析：<paramref name="modelPath"/> 只影响自定义档的 <c>model.json</c>（CLI 的 <c>--file</c>），
    /// <paramref name="settingsPath"/> 缺省跟随 <see cref="AppPaths.SettingsFile"/>（受 <c>--data-dir</c> 控制）。
    /// </summary>
    public static AiConfig Load(string? modelPath = null, string? settingsPath = null)
    {
        var (mode, trialKey) = ReadSettings(settingsPath);
        return new AiConfig
        {
            Mode = mode,
            TrialKey = trialKey,
            Custom = ModelConfig.Load(modelPath),
        };
    }

    /// <summary>
    /// 只读 <c>settings.json</c> 的 <c>ai</c> 段。文件缺失 / 坏 JSON / 无 <c>ai</c> / 非法 <c>mode</c>
    /// 一律回落 <c>custom</c> + 空授权码（不抛：没有配置是正常状态）。
    /// </summary>
    public static (string Mode, string TrialKey) ReadSettings(string? settingsPath = null)
    {
        settingsPath ??= AppPaths.SettingsFile;
        try
        {
            if (!File.Exists(settingsPath))
                return (ModeCustom, string.Empty);

            using var doc = JsonDocument.Parse(File.ReadAllBytes(settingsPath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("ai", out var ai)
                || ai.ValueKind != JsonValueKind.Object)
                return (ModeCustom, string.Empty);

            var mode = ai.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String
                       && string.Equals(m.GetString(), ModeTrial, StringComparison.Ordinal)
                ? ModeTrial
                : ModeCustom;
            var key = ai.TryGetProperty("trialKey", out var k) && k.ValueKind == JsonValueKind.String
                ? (k.GetString() ?? string.Empty).Trim()
                : string.Empty;
            return (mode, key);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return (ModeCustom, string.Empty);
        }
    }
}
