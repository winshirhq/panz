using Panz.Cli.Util;

namespace Panz.Cli.License;

/// <summary>
/// 激活登记相关命令：<c>activate &lt;码&gt;</c> / <c>deactivate</c> / <c>refresh [--json]</c> / <c>status [--json]</c>。
///
/// 激活口径（需求 2026-12-19-license-short-code §2 / 2026-12-31-license-signing §6 / API.md §9）：
///   ① 本地只做非空 / 规范化（格式）检查（码是 16 位随机短码，服务端查码表）；
///   ② 带规范化展示码 + 设备标识请求服务端登记；
///   ③ 服务端 200 **只回 ECDSA P-256 签名的许可串**（<c>PZL1…</c>），客户端按契约顺序
///      <see cref="LicenseVerifier.VerifyResponse"/> 校验：解析 → 按 kid 取公钥验签 → payload 字段齐全且
///      <c>expiresOn</c> 合法 → <c>deviceId</c> 等于本机 → <c>code</c> 规范化后等于本次请求的码；
///      全过才把许可串原文写进本地许可（<c>LICENSE</c> 的 v:2 明文 <c>license</c> 字段）；
///      「已被使用」/ 无效 / 过期 / 网络失败 / 超时 / 许可串验签不过（本地 <c>BAD_RESPONSE</c>）都报错且**不改本地**；
///   ④ 本地写失败仍提示「服务端已登记成功，但本地许可写入失败」并返回非 0。
///
/// <c>refresh</c>（需求 2026-12-27-license-expiry-refresh §3.3）流程核心在 <see cref="RefreshCore"/>：
/// 服务端重新签发的许可串验签通过后原样写回本地许可，让续期后的码在本地生效。
/// </summary>
internal static class ActivateCommands
{
    public static async Task<int> ActivateAsync(string[] args)
    {
        var raw = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal)
            ? args[1]
            : Args.Option(args, "--code");
        if (string.IsNullOrWhiteSpace(raw))
        {
            Console.Error.WriteLine("usage: panzcli activate <激活码>");
            return 2;
        }

        using var http = PanzApi.CreateDefault();
        var api = new PanzApi(http);
        var outcome = await ActivateCore.RunAsync(raw, DeviceIdentity.Current, api, CancellationToken.None);
        if (!outcome.Ok)
        {
            Console.Error.WriteLine(outcome.Message);
            return 1;
        }

        Console.WriteLine(outcome.Message);
        return 0;
    }

    /// <summary><c>activate</c> 成功文案（到期语义：到期日当天仍有效，次日 0 点起过期 → 查询回试用档 + 规则更新停止）。</summary>
    internal static string FormatActivateSuccess(string expiresOnIso, long activatedAt)
    {
        var when = activatedAt > 0
            ? DateTimeOffset.FromUnixTimeSeconds(activatedAt).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm")
            : "-";
        return $"激活成功：到期日 {expiresOnIso}，登记时间 {when}（北京时间）。有效期内完整档位与规则更新可用；过期后高级功能停止（查询回到试用档、规则更新停止）。";
    }

    public static async Task<int> DeactivateAsync(string[] args)
    {
        var cfg = CliConfig.Load();
        if (cfg.License is null)
        {
            Console.Error.WriteLine("本地没有已激活的许可，无需取消激活。");
            return 1;
        }

        var parsed = LicenseCode.Parse(cfg.License.Code);
        if (parsed is null)
        {
            Console.Error.WriteLine("本地许可里的激活码格式无效，未发送取消请求。");
            return 1;
        }

        var (deviceId, deviceError) = DeviceIdentity.Current();
        if (deviceId is null)
        {
            Console.Error.WriteLine(deviceError!);
            return 1;
        }

        using var http = PanzApi.CreateDefault();
        var api = new PanzApi(http);
        // 取消只认码（服务端只认当前激活设备），不查到期（过期码也能释放设备）
        var failure = await api.DeactivateAsync(parsed.Display, deviceId, CancellationToken.None);
        if (failure is not null)
        {
            // 失败不动本地许可：服务端还占着这个码，本地清掉只会让状态对不上
            Console.Error.WriteLine(FormatFailure("取消激活失败", failure));
            return 1;
        }

        cfg.License = null;
        if (cfg.Save() is { } saveError)
        {
            Console.Error.WriteLine("服务端已释放登记，但本地许可清除失败：" + saveError);
            return 1;
        }

        Console.WriteLine("已取消激活：服务端登记已释放，本地许可已清除。");
        return 0;
    }

    /// <summary>
    /// <c>refresh [--json]</c>（需求 2026-12-27-license-expiry-refresh §3.3）：读本地许可拿码 + 设备 → 调服务端
    /// <c>POST /license/refresh</c> → 200 只回重新签发的许可串：验签通过才把 payload 的 <c>expiresOn</c> /
    /// <c>activatedAt</c> 写回本地 <c>LICENSE</c>（许可串原文落盘）。
    /// 文本输出 <c>到期日 YYYY-MM-DD</c>（过期追加「（已过期）」）；<c>--json</c> 输出与 <c>status --json</c> 的
    /// <c>license</c> 同构的单行 JSON（同一个拼法 <see cref="AppendLicenseJson"/>）。任何失败都只打 stderr 一行、
    /// exit 1、不输出 JSON（<c>--json</c> 的失效类错误只静默清本地许可，见 <see cref="LicenseInvalidator"/>）。
    /// </summary>
    public static async Task<int> RefreshAsync(string[] args)
    {
        var json = Args.HasFlag(args, "--json");
        // --json / --out 下不打印清除提示（只静默清本地许可）；失败原因仍打 stderr 一行
        var silent = json || Args.HasFlag(args, "--out");
        var cfg = CliConfig.Load();
        var today = LicenseCode.TodayBeijing();

        using var http = PanzApi.CreateDefault();
        var api = new PanzApi(http);
        var result = await RefreshCore.RunAsync(
            cfg, today, DeviceIdentity.Current, api, CancellationToken.None, silent);

        if (!result.Ok)
        {
            Console.Error.WriteLine(result.Message ?? "刷新失败。");
            return 1;
        }

        Console.WriteLine(json ? FormatRefreshJson(result) : FormatRefreshText(result));
        return 0;
    }

    /// <summary><c>refresh</c> 文本成功输出：<c>到期日 YYYY-MM-DD</c>，已过期追加「（已过期）」。</summary>
    internal static string FormatRefreshText(RefreshResult result)
        => "到期日 " + result.ExpiresAtIso + (result.Expired ? "（已过期）" : string.Empty);

    /// <summary><c>refresh --json</c> 成功输出：与 <c>status --json</c> 的 <c>license</c> 对象同构（共用 <see cref="AppendLicenseJson"/>）。</summary>
    internal static string FormatRefreshJson(RefreshResult result)
    {
        var sb = new System.Text.StringBuilder(128);
        AppendLicenseJson(sb, result.Code!, result.ExpiresAtIso!, result.ActivatedAt, result.Expired);
        return sb.ToString();
    }

    /// <summary>
    /// <c>status --json</c> 的 <c>license</c> 对象与 <c>refresh --json</c> 的成功输出**同一个拼法**
    /// （字段、顺序一致：code / expiresAt / activatedAt / expired）。
    /// </summary>
    internal static void AppendLicenseJson(System.Text.StringBuilder sb, string code, string expiresAtIso, long activatedAt, bool expired)
    {
        sb.Append("{\"code\":").Append(JsonOut.Quote(code))
          .Append(",\"expiresAt\":").Append(JsonOut.Quote(expiresAtIso))
          .Append(",\"activatedAt\":").Append(JsonOut.Int(activatedAt))
          .Append(",\"expired\":").Append(JsonOut.Bool(expired))
          .Append('}');
    }

    /// <summary><c>status [--json]</c>：本地许可 + 规则表现况（不联网）。</summary>
    public static int Status(string[] args)
    {
        var json = Args.HasFlag(args, "--json");
        var today = LicenseCode.TodayBeijing();
        var cfg = CliConfig.Load();
        var rt = LicenseRuntime.Evaluate(cfg, today);
        var rules = RulesState.Read();

        if (json)
        {
            var sb = new System.Text.StringBuilder(256);
            sb.Append("{\"version\":").Append(JsonOut.Quote(CliInfo.Version));
            if (rt.Valid && rt.Parsed is not null)
            {
                sb.Append(",\"license\":");
                AppendLicenseJson(sb, rt.Parsed.Display, rt.ExpiresAtIso!, rt.ActivatedAt, rt.Expired);
            }
            else
            {
                sb.Append(",\"license\":null");
            }
            sb.Append(",\"trial\":").Append(JsonOut.Bool(rt.Trial));
            sb.Append(",\"rules\":{\"source\":").Append(JsonOut.Quote(rules.Source))
              .Append(",\"v\":").Append(JsonOut.Int(rules.V))
              .Append(",\"pkg\":").Append(JsonOut.Quote(rules.Pkg))
              .Append("}}");
            Console.WriteLine(sb.ToString());
            return 0;
        }

        Console.WriteLine($"panzcli      = {CliInfo.Version}");
        if (rt.Valid && rt.Parsed is not null)
        {
            if (rt.Expired)
            {
                Console.WriteLine($"激活状态     = 已过期（{rt.Parsed.Display}，到期日 {rt.ExpiresAtIso}）");
                Console.WriteLine("规则更新     = 已停止");
                Console.WriteLine("查询档位     = 试用档（快照只最新一份、增长 top 3、待复核只给总数；why 全量）");
            }
            else
            {
                Console.WriteLine($"激活状态     = 已激活（{rt.Parsed.Display}，到期日 {rt.ExpiresAtIso}）");
                Console.WriteLine("规则更新     = 可用");
                Console.WriteLine("查询档位     = 完整（非试用档）");
            }
        }
        else if (rt.Present)
        {
            Console.WriteLine("激活状态     = 本地许可无效（激活码格式或到期日不合法），按未激活处理");
            Console.WriteLine("查询档位     = 试用档（快照只最新一份、增长 top 3、待复核只给总数；why 全量）");
        }
        else
        {
            Console.WriteLine("激活状态     = 未激活");
            Console.WriteLine("查询档位     = 试用档（快照只最新一份、增长 top 3、待复核只给总数；why 全量）");
        }
        Console.WriteLine($"规则库       = source={rules.Source}  v={rules.V}  pkg={rules.Pkg}");
        return 0;
    }

    internal static string FormatFailure(string prefix, ApiFailure failure)
        => $"{prefix}：{failure.Message}（{failure.Code}）";
}

/// <summary>
/// <c>refresh</c> 的结果。<see cref="Message"/> 是可直接上屏的**完整一行**（失败时写 stderr）；
/// <see cref="ExpiresAtIso"/> / <see cref="ActivatedAt"/> / <see cref="Expired"/> 只在成功时有效。
/// </summary>
internal sealed record RefreshResult(
    bool Ok,
    string? ExpiresAtIso = null,
    long ActivatedAt = 0,
    bool Expired = false,
    string? Code = null,
    string? Message = null,
    bool Cleared = false);

/// <summary>
/// <c>refresh</c> 的流程核心（可注入设备标识读取与 API，单测直接跑各分支）。
///
/// 口径（需求 2026-12-27-license-expiry-refresh §3.3 / 2026-12-31-license-signing §6；接口 <c>POST /license/refresh</c> 见 API.md §9）：
///   · 本地许可存在（已激活或已过期都行 —— 过期后正是要刷新的时候）且格式合法才发请求；
///     本地无许可 / 许可无效 → 不发请求、exit 1（同 <c>activate</c> 的失败口径），本地文件不动。
///   · 带本地许可的规范化展示码 + 设备标识调 <c>POST /license/refresh</c>；服务端 200 只回重新签发的许可串
///     （过期码也 200，只读不改库）。
///   · 许可串按契约顺序校验（<see cref="LicenseVerifier.VerifyResponse"/>）：解析 → 按 kid 取公钥验签 →
///     payload 字段齐全且 <c>expiresOn</c> 合法 <c>YYYY-MM-DD</c> → <c>deviceId</c> 等于本次请求的设备标识 →
///     <c>code</c> 规范化后等于本地许可的码。任一不过报本地 <c>BAD_RESPONSE</c>、**旧 LICENSE 一个字节都不动**。
///   · 通过后把许可串原文与 payload 的 <c>expiresOn</c> / <c>activatedAt</c> / 规范化展示码写回本地 <c>LICENSE</c>；
///     是否过期按本地今天判（<c>today &gt; expiresOn</c>，服务端返回的到期日也可能是已过期的）。
///   · 失效类错误码（<c>LICENSE_INVALID</c> / <c>DEVICE_MISMATCH</c> / <c>DEACTIVATED</c> / <c>NOT_ACTIVATED</c>）
///     按 <see cref="LicenseInvalidator"/> 既有口径清本地并提示（<paramref name="silent"/> 时只静默清）；
///     网络 / 限速 / 5xx / 坏响应**不改本地**。
/// </summary>
internal static class RefreshCore
{
    public static async Task<RefreshResult> RunAsync(
        CliConfig cfg,
        string today,
        Func<(string? DeviceId, string? Error)> resolveDevice,
        PanzApi api,
        CancellationToken ct,
        bool silent = false)
    {
        var rt = LicenseRuntime.Evaluate(cfg, today);
        if (!rt.Present)
            return Fail("LICENSE_INVALID",
                "尚未激活（本地没有许可）：refresh 需要本地已有激活许可，先运行 panzcli activate <激活码>。");
        if (!rt.Valid || rt.Parsed is null)
            return Fail("LICENSE_INVALID",
                "本地许可无效（激活码格式或到期日不合法）：未发送刷新请求，本地许可未改动。");

        // 设备标识是刷新请求的必需参数：拿不到就不发请求（不误清本地许可）
        var (deviceId, deviceError) = resolveDevice();
        if (string.IsNullOrWhiteSpace(deviceId))
            return Fail("DEVICE_ID",
                $"拿不到设备标识（{deviceError ?? "MachineGuid 不可读"}）：未发送刷新请求，本地许可未改动。");

        var code = rt.Parsed.Display;
        var (result, failure) = await api.RefreshAsync(code, deviceId!, ct).ConfigureAwait(false);
        if (failure is not null)
            return FailClearing(cfg, failure, silent);

        // 200 只回许可串：验签 + 绑定本机 deviceId + code 等于本地许可的码。任一不过报本地 BAD_RESPONSE，
        // 旧 LICENSE 一个字节都不动（旧到期日 / 旧登记时间原样留着）。
        var (payload, verifyFailure) = LicenseVerifier.VerifyResponse("刷新", result!.License, deviceId, code);
        if (verifyFailure is not null)
            return Fail("BAD_RESPONSE", verifyFailure.Message + "：本地许可未改动。");

        // expiresOn 已由许可串校验保证是合法 YYYY-MM-DD（不是真实日期 / 不是 ISO 格式都在验签那一关被拒）
        var expiresCompact = LicenseCode.CompactDate(payload!.ExpiresOn)!;
        var storedCode = LicenseCode.Normalize(payload.Code) is { } canonical ? LicenseCode.Format(canonical) : code;

        cfg.License = CliConfig.LicenseSection.FromPayload(result.License, payload);
        if (cfg.Save() is { } saveError)
            return Fail("SAVE_FAILED", $"服务端已返回最新到期日，但本地许可写入失败：{saveError}");

        return new RefreshResult(
            true,
            ExpiresAtIso: payload.ExpiresOn,
            ActivatedAt: payload.ActivatedAt,
            Expired: LicenseCode.Expired(expiresCompact, today),
            Code: storedCode);
    }

    /// <summary>接口失败：失效类错误码清本地许可并（非 silent 时）提示；其余错误原样失败、本地不动。</summary>
    private static RefreshResult FailClearing(CliConfig cfg, ApiFailure failure, bool silent)
    {
        var (cleared, saveError) = LicenseInvalidator.Clear(cfg, failure.Code, failure.Message, silent);
        var message = ActivateCommands.FormatFailure("刷新失败", failure);
        if (cleared)
            message += "；本地许可已清除，请重新激活";
        else if (LicenseInvalidator.ShouldClear(failure.Code) && saveError is not null)
            message += "（本地许可清除写盘失败：" + saveError + "）";
        return new RefreshResult(false, Code: failure.Code, Message: message, Cleared: cleared);
    }

    private static RefreshResult Fail(string code, string message)
        => new(false, Code: code, Message: message);
}

/// <summary><c>activate</c> 的结果：<see cref="Message"/> 是完整一行（成功写 stdout，失败写 stderr）。</summary>
internal sealed record ActivateOutcome(bool Ok, string Message, string? Code = null);

/// <summary>
/// <c>activate</c> 的流程核心（可注入设备标识读取与 API，单测直接跑各分支）。
///
/// 口径（需求 2026-12-19-license-short-code §2 / 2026-12-31-license-signing §6；接口 <c>POST /license/activate</c> 见 API.md §9）：
///   · 本地只做规范化 / 格式检查（小写、缺横杠、带空白都接受）；格式非法不发请求。
///   · 带规范化展示码 + 设备标识调服务端登记；服务端拒绝 / 网络失败原样报原因，本地许可不动。
///   · 200 只回许可串：按契约顺序校验（<see cref="LicenseVerifier.VerifyResponse"/>）—— 解析 → 按 kid 取公钥验签 →
///     payload 字段齐全且 <c>expiresOn</c> 合法 → <c>deviceId</c> 等于本机（读不到设备标识即不通过）→
///     <c>code</c> 规范化后等于本次请求的码；任一不过报本地 <c>BAD_RESPONSE</c>、**不改本地许可**。
///   · 全过才把许可串原文写进本地 <c>LICENSE</c>（v:2 明文 <c>license</c>）；
///     写盘失败说清「服务端已登记成功，但本地许可写入失败」并返回失败。
/// </summary>
internal static class ActivateCore
{
    public static async Task<ActivateOutcome> RunAsync(
        string rawCode,
        Func<(string? DeviceId, string? Error)> resolveDevice,
        PanzApi api,
        CancellationToken ct)
    {
        // 本地只做规范化/格式检查：小写、缺横杠、带空白都接受；格式非法不发请求
        var parsed = LicenseCode.Parse(rawCode);
        if (parsed is null)
            return new ActivateOutcome(false,
                "激活码格式无效（应为 P 或 R 开头、16 位字母数字短码，例 P-7K3M-9Q2X-4TRD-8VWN）。", "LICENSE_FORMAT");

        var (deviceId, deviceError) = resolveDevice();
        if (deviceId is null)
            return new ActivateOutcome(false, deviceError!, "DEVICE_ID");

        var (result, failure) = await api.ActivateAsync(parsed.Display, deviceId, ct).ConfigureAwait(false);
        if (failure is not null)
            // 服务端拒绝 / 网络失败：原样报原因，本地许可不动
            return new ActivateOutcome(false, ActivateCommands.FormatFailure("激活失败", failure), failure.Code);

        // 200 只回许可串：验签 + 绑定本机 deviceId + code 等于本次请求的码，全过才算成功（API.md §9 校验顺序）。
        // 任一不过报本地 BAD_RESPONSE（沿用现有失败呈现），本地许可一个字节都不动。
        var (payload, verifyFailure) = LicenseVerifier.VerifyResponse("激活", result!.License, deviceId, parsed.Display);
        if (verifyFailure is not null)
            return new ActivateOutcome(false, ActivateCommands.FormatFailure("激活失败", verifyFailure), verifyFailure.Code);

        // 许可串原文落盘（不重新序列化 payload）；字段取自验签通过的 payload
        var cfg = CliConfig.Load();
        cfg.License = CliConfig.LicenseSection.FromPayload(result.License, payload!);
        if (cfg.Save() is { } saveError)
            // 服务端已登记 —— 说清两步结果，别让用户以为没激活
            return new ActivateOutcome(false, "服务端已登记成功，但本地许可写入失败：" + saveError, "SAVE_FAILED");

        return new ActivateOutcome(true, ActivateCommands.FormatActivateSuccess(payload!.ExpiresOn, payload.ActivatedAt));
    }
}
