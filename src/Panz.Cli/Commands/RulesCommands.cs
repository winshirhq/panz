using Panz.Core;
using Panz.Core.Rules;
using Panz.Core.Rules.Derive;
using Panz.Cli.License;
using Panz.Cli.Util;

namespace Panz.Cli.Commands;

internal sealed record RulesUpdateResult(
    bool Ok,
    string? Message,
    string? Code = null,
    RulePackManifest? Manifest = null,
    IReadOnlyList<string>? Installed = null,
    bool Cleared = false)
{
    public static RulesUpdateResult Fail(string code, string message) => new(false, message, code);
}

/// <summary>
/// <c>rules update</c> 的流程核心（可注入客户端版本 / 设备标识读取与 API，单测直接跑各分支）。
///
/// 口径（需求 2026-12-19-license-expiry-hard-block §2 / API.md §10）：
///   本地规范化 + 查本地权益（许可有效且未过期；到期判定唯一口径 <c>today &gt; 到期日</c>，到期日当天仍有效）→
///   读客户端版本 → 取设备标识 →
///   带 <c>X-Panz-License</c> + <c>X-Panz-Device</c> 请求静态站规则清单 →
///   服务端查码表/到期/激活登记/设备一致 → 比对 minClient → 校验 files[].url 白名单 →
///   下载包（同两个请求头）、sha256 校验、原子写 <c>&lt;数据根&gt;\rules\</c> →
///   只提示用户自行运行 <c>panzcli reclassify --all</c>（不自动跑）。
/// 失败 / 过期 / 服务端不可用时**一个文件都不写**（过期后再本地就拒，不发请求）。
/// 收到 <c>LICENSE_DEVICE_MISMATCH</c> / <c>LICENSE_NOT_ACTIVATED</c> / <c>LICENSE_DEACTIVATED</c> /
/// <c>LICENSE_INVALID</c> 时清本地许可（<see cref="LicenseInvalidator"/>）；到期 / 限速 / 服务端忙 / 网络不清。
/// </summary>
internal static class RulesUpdateCore
{
    public const string Reminder = "请运行 panzcli reclassify --all";

    public static async Task<RulesUpdateResult> RunAsync(
        CliConfig cfg,
        string today,
        string rulesDir,
        Func<(string? Version, string? Error)> resolveClientVersion,
        Func<(string? DeviceId, string? Error)> resolveDevice,
        PanzApi api,
        CancellationToken ct,
        bool silent = false)
    {
        var rt = LicenseRuntime.Evaluate(cfg, today);
        if (!rt.Present || !rt.Valid || rt.Parsed is null)
            return RulesUpdateResult.Fail("LICENSE_INVALID",
                "尚未激活（本地没有有效许可）：rules update 需要有效激活，先运行 panzcli activate <激活码>。");
        if (rt.Expired)
            return RulesUpdateResult.Fail("LICENSE_EXPIRED",
                $"激活码已过期（到期日 {rt.ExpiresAtIso}）：已回到试用档，续期或重新激活后再运行 rules update。");

        var (clientVersion, clientError) = resolveClientVersion();
        if (clientError is not null)
            return RulesUpdateResult.Fail("CLIENT_VERSION", clientError);
        if (!ClientVersionGate.TryParseVersion(clientVersion, out _))
            return RulesUpdateResult.Fail("CLIENT_VERSION", $"客户端版本号读不出来：{clientVersion}");

        // 设备标识是规则请求的必需头：拿不到就不发请求（不误清本地许可）
        var (deviceId, deviceError) = resolveDevice();
        if (string.IsNullOrWhiteSpace(deviceId))
            return RulesUpdateResult.Fail("DEVICE_ID",
                $"拿不到设备标识（{deviceError ?? "MachineGuid 不可读"}）：未发送规则请求，本地许可未改动。");

        var code = rt.Parsed.Display;
        var (manifestJson, manifestFailure) = await api.GetManifestAsync(code, deviceId!, ct).ConfigureAwait(false);
        if (manifestFailure is not null)
            return FailClearing(cfg, manifestFailure, "获取规则清单失败", silent);

        if (RulePack.TryParseManifest(manifestJson!, out var parsedManifest) is { } parseError)
            return RulesUpdateResult.Fail("BAD_MANIFEST", "规则清单无效：" + parseError);
        var manifest = parsedManifest!;

        if (!ClientVersionGate.TryParseVersion(manifest.MinClient, out _))
            return RulesUpdateResult.Fail("BAD_MANIFEST", $"规则清单的 minClient 格式不对：{manifest.MinClient}");

        // files[].url 必须在静态站白名单内 —— 在下载任何包之前拦下（不把激活码头发去别的主机）
        if (PanzApi.ValidateManifestFiles(manifest) is { } urlError)
            return RulesUpdateResult.Fail("BAD_MANIFEST", urlError);

        if (ClientVersionGate.IsBelow(clientVersion!, manifest.MinClient, out _))
            return RulesUpdateResult.Fail("CLIENT_TOO_OLD",
                $"客户端版本 {clientVersion} 低于规则库要求的 {manifest.MinClient}（minClient），未更新规则；先升级客户端。");

        var downloads = new List<(RulePackFile File, byte[] Bytes)>();
        foreach (var file in manifest.Files)
        {
            if (!RulePack.InstallableNames.Contains(file.Name, StringComparer.OrdinalIgnoreCase))
                return RulesUpdateResult.Fail("BAD_MANIFEST", $"清单包含不认识的规则文件：{file.Name}");

            var (bytes, packFailure) = await api.GetPackByUrlAsync(code, deviceId!, file.Url, ct).ConfigureAwait(false);
            if (packFailure is not null)
                return FailClearing(cfg, packFailure, $"下载规则包 {file.Name} 失败", silent);
            downloads.Add((file, bytes!));
        }

        if (RulePack.Install(rulesDir, downloads) is { } installError)
            return RulesUpdateResult.Fail("INSTALL_FAILED", installError);

        Panz.Core.Rules.Fingerprint.Fingerprints.Invalidate();

        // 记住已应用到哪一版清单：自动检查靠它和 /rules/manifest.json 的 version 比「有没有新版」
        cfg.RulesAppliedVersion = manifest.Version;

        return new RulesUpdateResult(
            true,
            $"规则库已更新：pkg={manifest.Pkg} v={manifest.V}，写入 {downloads.Count} 个文件到 {rulesDir}。",
            Manifest: manifest,
            Installed: downloads.Select(static d => d.File.Name).ToList());
    }

    /// <summary>接口失败：失效类错误码清本地许可并（非 silent 时）打一行提示；其余错误原样失败。</summary>
    private static RulesUpdateResult FailClearing(CliConfig cfg, ApiFailure failure, string prefix, bool silent)
    {
        var (cleared, saveError) = LicenseInvalidator.Clear(cfg, failure.Code, failure.Message, silent);
        var message = $"{prefix}：{failure.Message}";
        if (cleared)
            message += "（本地许可已清除，请重新激活）";
        else if (LicenseInvalidator.ShouldClear(failure.Code) && saveError is not null)
            message += "（本地许可清除写盘失败：" + saveError + "）";
        return new RulesUpdateResult(false, message, failure.Code, Cleared: cleared);
    }
}

internal static class RulesCommands
{
    public static async Task<int> RunAsync(string[] args)
    {
        var sub = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : string.Empty;
        switch (sub)
        {
            case "status":
                return Status(args);
            case "update":
                return await UpdateAsync(args).ConfigureAwait(false);
            default:
                Console.Error.WriteLine("usage: panzcli rules status [--json]");
                Console.Error.WriteLine("       panzcli rules update [--panz-exe <Panz.exe>] [--json]");
                return 2;
        }
    }

    private static int Status(string[] args)
    {
        var json = Args.HasFlag(args, "--json");
        var (state, dir, files) = RulesStatus.Read();

        if (json)
        {
            var sb = new System.Text.StringBuilder(256);
            sb.Append("{\"source\":").Append(JsonOut.Quote(state.Source))
              .Append(",\"v\":").Append(JsonOut.Int(state.V))
              .Append(",\"pkg\":").Append(JsonOut.Quote(state.Pkg))
              .Append(",\"dir\":").Append(JsonOut.Quote(dir))
              .Append(",\"files\":[");
            for (var i = 0; i < files.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"name\":").Append(JsonOut.Quote(files[i].Name))
                  .Append(",\"exists\":").Append(JsonOut.Bool(files[i].Exists))
                  .Append(",\"bytes\":").Append(JsonOut.Int(files[i].Bytes))
                  .Append('}');
            }
            sb.Append("]}");
            Console.WriteLine(sb.ToString());
            return 0;
        }

        Console.WriteLine($"source = {state.Source}");
        Console.WriteLine($"v      = {state.V}");
        Console.WriteLine($"pkg    = {state.Pkg}");
        Console.WriteLine($"dir    = {dir}");
        foreach (var f in files)
            Console.WriteLine(f.Exists ? $"  {f.Name,-20} {f.Bytes,10:N0} B" : $"  {f.Name,-20} (不存在)");
        return 0;
    }

    private static async Task<int> UpdateAsync(string[] args)
    {
        var json = Args.HasFlag(args, "--json");
        // --json / --out 下不打印清除提示（只静默清本地许可）；--json 本身的单行 JSON 照旧
        var silent = json || Args.HasFlag(args, "--out");
        var explicitExe = Args.Option(args, "--panz-exe");
        var cfg = CliConfig.Load();
        var today = LicenseCode.TodayBeijing();

        using var http = PanzApi.CreateDefault();
        var api = new PanzApi(http);

        var result = await RulesUpdateCore.RunAsync(
            cfg, today, AppPaths.RulesDir,
            () =>
            {
                var (info, error) = ClientVersionGate.Resolve(explicitExe);
                return (info?.Version, error);
            },
            DeviceIdentity.Current,
            api, CancellationToken.None, silent).ConfigureAwait(false);

        // 只有成功才落盘 appliedVersion（失败时 cfg 的许可变动已由 LicenseInvalidator 自己 Save）
        if (result.Ok && cfg.Save() is { } saveError)
            Console.Error.WriteLine("规则库已更新，但记录应用版本失败：" + saveError);

        if (json)
        {
            var sb = new System.Text.StringBuilder(256);
            if (result.Ok)
            {
                sb.Append("{\"ok\":true,\"pkg\":").Append(JsonOut.Quote(result.Manifest!.Pkg))
                  .Append(",\"v\":").Append(JsonOut.Int(result.Manifest.V))
                  .Append(",\"installed\":[");
                for (var i = 0; i < result.Installed!.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(JsonOut.Quote(result.Installed[i]));
                }
                sb.Append("],\"reminder\":").Append(JsonOut.Quote(RulesUpdateCore.Reminder)).Append('}');
            }
            else
            {
                sb.Append("{\"ok\":false,\"code\":").Append(JsonOut.Quote(result.Code ?? "ERROR"))
                  .Append(",\"error\":").Append(JsonOut.Quote(result.Message ?? "规则更新失败")).Append('}');
            }
            Console.WriteLine(sb.ToString());
            return result.Ok ? 0 : 1;
        }

        if (result.Ok)
        {
            Console.WriteLine(result.Message);
            foreach (var name in result.Installed!)
                Console.WriteLine($"  {name}");
            Console.WriteLine(RulesUpdateCore.Reminder);
            return 0;
        }

        Console.Error.WriteLine("rules update 失败：" + result.Message);
        return 1;
    }
}
