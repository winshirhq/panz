using System.Net.Http;
using Panz.Core;

namespace Panz.Cli.License;

/// <summary>一次自动检查的结果（单测观察用）。</summary>
internal sealed record AutoCheckOutcome(
    bool Requested,
    bool SavedCheckAt,
    string? Hint,
    bool Cleared = false,
    string? ErrorCode = null);

/// <summary>
/// 自动检查：**规则库**有没有新版本（不是 panzcli 自更新）。
///
/// 口径（2026-12-19-license-short-code §2）：
///   · 触发：本地有有效许可且**未过期**（规则更新权益；到期判定 <c>today &gt; 到期日</c>），且距
///     <c>&lt;数据根&gt;\LICENSE</c> 的 <c>check.at</c> 满 24 小时。
///     未激活 / 已过期 / TTL 未到：不发请求、不打印、不写盘（过期不清本地许可：要保留它显示「已过期」、可 deactivate / 填新码）。
///   · 请求：带 <c>X-Panz-License: &lt;码&gt;</c> + <c>X-Panz-Device: &lt;deviceId&gt;</c> 请求静态站规则清单
///     <c>https://panz.winshir.com/rules/manifest.json</c>（与 <c>rules update</c> 同地址、同白名单）。
///     拿不到设备标识（`MachineGuid` 不可读）：不发请求、静默跳过、不误清本地许可。
///   · 判断：清单的 <c>version</c> 与本地已应用版本（<c>rules.appliedVersion</c>，由
///     <c>rules update</c> 成功时写入；没记录过为 null）不同即算有新版。
///   · 输出：普通文本模式下确有新版才在命令末尾往 stderr 打**一行**；失败 / 超时 / 坏清单一律静默，不改退出码。
///   · 清除：收到 <c>LICENSE_DEVICE_MISMATCH</c> / <c>LICENSE_NOT_ACTIVATED</c> / <c>LICENSE_DEACTIVATED</c> /
///     <c>LICENSE_INVALID</c> 时清本地许可（<see cref="LicenseInvalidator"/>）；<c>LICENSE_EXPIRED</c>（本地已过期也不发请求）/ 限速 / 服务端忙 / 网络不清。
///   · 失败也计 TTL（请求前先记 check.at），避免离线环境每条命令都等超时。
///
/// 跳过：无参数、<c>--version</c>/<c>-v</c>、<c>--help</c>/<c>-h</c>、第一条子命令
/// <c>activate</c>/<c>deactivate</c>/<c>refresh</c>/<c>rules</c>。**不再整体跳过 <c>--json</c>/<c>--out</c>**：
/// 仍受 TTL 与权益约束发一次带设备头的清单请求，但不打印任何提示（新版提示 / 清除提示都不打），
/// 只用于静默清掉失效许可。
/// </summary>
internal static class AutoCheck
{
    public const long TtlSeconds = 24 * 60 * 60;

    /// <summary>距上次检查满 24 小时（或从没检查过）才该再查。</summary>
    public static bool Due(long lastCheckedUnix, long nowUnix)
        => lastCheckedUnix <= 0 || nowUnix - lastCheckedUnix >= TtlSeconds;

    /// <summary>
    /// 清单版本与本地已应用版本不同才给提示行；相同返回 null。
    /// 本地没记录过（null）= 没应用过服务端下发的版本 → 有清单就提示一次。
    /// </summary>
    public static string? FormatHint(string? appliedVersion, string? manifestVersion)
    {
        if (string.IsNullOrWhiteSpace(manifestVersion)) return null;
        var remote = manifestVersion.Trim();
        if (string.Equals(appliedVersion?.Trim(), remote, StringComparison.Ordinal))
            return null;
        return $"提示：规则库有新版本 {remote}，说「更新规则库」或运行 panzcli rules update 更新。";
    }

    public static bool ShouldSkip(string[] args)
    {
        if (args.Length == 0) return true;
        foreach (var a in args)
        {
            if (a is "--version" or "-v" or "--help" or "-h")
                return true;
        }
        return args[0] is "activate" or "deactivate" or "refresh" or "rules";
    }

    /// <summary><c>--json</c> / <c>--out</c>：机器输出模式，自动检查照跑但一个提示都不打。</summary>
    public static bool HasMachineOutput(string[] args)
    {
        foreach (var a in args)
            if (a is "--json" or "--out")
                return true;
        return false;
    }

    /// <summary>可能时检查一次。绝不影响退出码，绝不抛异常。</summary>
    public static async Task MaybeAsync(string[] args)
    {
        try
        {
            if (ShouldSkip(args)) return;

            var cfg = CliConfig.Load();
            var today = LicenseCode.TodayBeijing();
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await RunAsync(args, cfg, today, now, FetchManifestAsync).ConfigureAwait(false);
        }
        catch
        {
            // 失败静默：自动检查不该让任何命令变慢/报错/改退出码
        }
    }

    /// <summary>
    /// 可注入版本（单测直接跑各分支）：<paramref name="fetchManifest"/> 按（激活码、设备标识）取清单原文；
    /// <paramref name="resolveDevice"/> 默认 <see cref="DeviceIdentity.Current"/>。
    /// 只由 <see cref="MaybeAsync"/> 在生产调用；<paramref name="cfg"/> 的 <c>check.at</c> 会在发起请求前落盘。
    /// </summary>
    public static async Task<AutoCheckOutcome> RunAsync(
        string[] args,
        CliConfig cfg,
        string today,
        long nowUnix,
        Func<string, string, CancellationToken, Task<(string? Json, ApiFailure? Error)>> fetchManifest,
        Func<(string? DeviceId, string? Error)>? resolveDevice = null)
    {
        if (ShouldSkip(args)) return new AutoCheckOutcome(false, false, null);
        if (!Due(cfg.CheckedAt, nowUnix)) return new AutoCheckOutcome(false, false, null);

        var rt = LicenseRuntime.Evaluate(cfg, today);
        if (!rt.RulesEntitled || rt.Parsed is null)
            return new AutoCheckOutcome(false, false, null);

        // 拿不到设备标识：不发请求、不记 TTL、不误清本地许可
        var (deviceId, _) = (resolveDevice ?? DeviceIdentity.Current)();
        if (string.IsNullOrWhiteSpace(deviceId))
            return new AutoCheckOutcome(false, false, null);

        var silent = HasMachineOutput(args);

        // 先记这次尝试：失败也计入 TTL，避免离线环境每条命令都卡超时
        cfg.CheckedAt = nowUnix;
        cfg.Save();
        var saved = true;

        string? manifestJson;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2.5));
            var (json, error) = await fetchManifest(rt.Parsed.Display, deviceId!, cts.Token).ConfigureAwait(false);
            if (error is not null)
            {
                if (LicenseInvalidator.ShouldClear(error.Code) && cfg.License is not null)
                {
                    // --json/--out 下（silent）只静默清；普通文本模式由 Clear 打一行提示
                    var (cleared, _) = LicenseInvalidator.Clear(cfg, error.Code, error.Message, silent);
                    return new AutoCheckOutcome(true, saved, null, cleared, error.Code);
                }
                return new AutoCheckOutcome(true, saved, null, ErrorCode: error.Code);
            }
            manifestJson = json;
        }
        catch
        {
            return new AutoCheckOutcome(true, saved, null, ErrorCode: "NETWORK");
        }

        if (manifestJson is null
            || RulePack.TryParseManifest(manifestJson, out var manifest) is not null
            || manifest is null
            || PanzApi.ValidateManifestFiles(manifest) is not null)
            return new AutoCheckOutcome(true, saved, null, ErrorCode: "BAD_MANIFEST");

        var hint = FormatHint(cfg.RulesAppliedVersion, manifest.Version);
        // --json / --out 下不打印任何提示（新版提示也不打），只做静默清除
        if (silent)
            return new AutoCheckOutcome(true, saved, null);
        if (hint is not null)
            Console.Error.WriteLine(hint);
        return new AutoCheckOutcome(true, saved, hint);
    }

    /// <summary>短的默认抓取：静态站规则清单（带激活码头 + 设备头）；失败返回 <see cref="ApiFailure"/>（不抛）。</summary>
    private static async Task<(string? Json, ApiFailure? Error)> FetchManifestAsync(
        string code, string deviceId, CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("panzcli");
        var api = new PanzApi(http);
        return await api.GetManifestAsync(code, deviceId, ct).ConfigureAwait(false);
    }
}
