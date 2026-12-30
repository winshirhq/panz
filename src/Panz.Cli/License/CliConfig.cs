using System.Text;
using System.Text.Json;
using Panz.Core;
using Panz.Cli.Util;

namespace Panz.Cli.License;

/// <summary>
/// CLI 本地配置（<c>&lt;数据根&gt;\LICENSE</c>）：服务端签名的许可串 + 自动检查时间 + 已应用的规则库版本。
///
/// <code>
/// {"v":2,"license":"PZL1.&lt;payload_b64url&gt;.&lt;sig_b64url&gt;","check":{"at":1765432100},"rules":{"appliedVersion":"1"}}
/// </code>
///
/// 明文 JSON（2026-12-31 起，不再 AES 信封；旧信封 <c>{"v":1,"nonce":…,"data":…}</c> 读不出来按未激活，不迁移、不回写）。
/// <c>license</c> 是服务端 ECDSA P-256 签发的许可串（<see cref="LicenseVerifier"/>，<c>API.md</c> §9），
/// <c>null</c> / 缺省 = 未激活（<c>deactivate</c> 成功后清成 <c>null</c>）。
/// <c>check.at</c> 与 <c>rules.appliedVersion</c> 是不参与签名的本地状态段、明文保留：
/// <c>rules.appliedVersion</c> 是最近一次 <c>rules update</c> 成功时记下的清单 <c>version</c>
/// （没记录过为 null）；自动检查拿它和清单比较判断「规则库有没有新版」。
///
/// **每次读都验签**（<see cref="Load"/>），不缓存信任：<c>v</c> 不是 2、没有 <c>license</c>、验签不过、
/// payload 不合法、<c>deviceId</c> 不是本机 → 一律按未激活处理（<c>License = null</c> + stderr 一行提示）。
/// 到期与档位判定看验签通过的 payload 字段，见 <see cref="LicenseRuntime"/>。
/// </summary>
internal sealed class CliConfig
{
    /// <summary>当前 LICENSE 格式版本（明文 JSON 的 <c>v</c>）。</summary>
    public const int Version = 2;

    /// <summary>
    /// 验签通过的许可：<see cref="Raw"/> 是落盘的许可串原文（<c>PZL1…</c>，原样写回、不重新序列化），
    /// <see cref="Code"/> / <see cref="ExpiresAt"/> / <see cref="ActivatedAt"/> 取自验签通过的 payload
    /// （<c>Code</c> 是规范化展示码，<c>ExpiresAt</c> 是 <c>YYYY-MM-DD</c>）。
    /// </summary>
    public sealed record LicenseSection(string Raw, string Code, string ExpiresAt, long ActivatedAt)
    {
        /// <summary>由验签通过的 payload 组装（只在 <see cref="LicenseVerifier"/> 通过后调用）。</summary>
        public static LicenseSection FromPayload(string raw, LicensePayload payload)
        {
            var canonical = LicenseCode.Normalize(payload.Code);
            var code = canonical is not null ? LicenseCode.Format(canonical) : payload.Code;
            return new LicenseSection(raw, code, payload.ExpiresOn, payload.ActivatedAt);
        }
    }

    public LicenseSection? License { get; set; }
    public long CheckedAt { get; set; }

    /// <summary>已应用到的规则库清单 version；null = 没记录过。</summary>
    public string? RulesAppliedVersion { get; set; }

    public static string FilePath => Path.Combine(AppPaths.Root, "LICENSE");

    /// <summary>
    /// 读配置。文件不存在都当空配置（不是错误：全新环境就是没激活）。
    /// 文件是明文 JSON <c>v:2</c>：<c>v</c> 不是 2（含旧 AES 信封 <c>v:1</c>）→ 按未激活；
    /// <c>license</c> 是字符串时**每次读都验签**（<see cref="LicenseVerifier.Verify"/>，含本机 <c>deviceId</c> 绑定），
    /// 不过按未激活处理并 stderr 提示。<c>check</c> / <c>rules</c> 是明文段、不参与签名，license 无效也照读。
    /// </summary>
    public static CliConfig Load(string? path = null)
    {
        var file = path ?? FilePath;
        var cfg = new CliConfig();

        string raw;
        try
        {
            if (!File.Exists(file)) return cfg;
            raw = File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"读取 CLI 配置失败（按未激活处理）：{file}：{ex.Message}");
            return cfg;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                Console.Error.WriteLine($"读取 CLI 配置失败（按未激活处理）：{file}：根不是 JSON 对象");
                return cfg;
            }

            // 只认 v:2 明文格式：旧 AES 信封（v:1）与其它版本一律按未激活（旧文件不迁移）
            if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number
                || !vEl.TryGetInt32(out var v) || v != Version)
            {
                Console.Error.WriteLine($"读取 CLI 配置失败（按未激活处理）：{file}：不是 v:{Version} 的许可配置（旧加密信封不认）");
                return cfg;
            }

            // license：null / 缺省 = 未激活（不提示）；字符串 → 验签 + 绑定本机 deviceId
            if (root.TryGetProperty("license", out var licEl))
            {
                if (licEl.ValueKind == JsonValueKind.String)
                {
                    var license = licEl.GetString() ?? string.Empty;
                    var check = LicenseVerifier.Verify(license, LicenseVerifier.CurrentDeviceId());
                    if (check.Ok && check.Payload is not null && license.Length > 0)
                        cfg.License = LicenseSection.FromPayload(license, check.Payload);
                    else
                        Console.Error.WriteLine($"读取 CLI 配置失败（按未激活处理）：{file}：许可串无效（{check.Reason}）");
                }
                else if (licEl.ValueKind != JsonValueKind.Null)
                {
                    Console.Error.WriteLine($"读取 CLI 配置失败（按未激活处理）：{file}：许可串无效（license 不是字符串）");
                }
            }

            if (root.TryGetProperty("check", out var chk) && chk.ValueKind == JsonValueKind.Object
                && chk.TryGetProperty("at", out var atEl) && atEl.ValueKind == JsonValueKind.Number
                && atEl.TryGetInt64(out var atVal))
                cfg.CheckedAt = atVal;

            if (root.TryGetProperty("rules", out var rulesSec) && rulesSec.ValueKind == JsonValueKind.Object
                && rulesSec.TryGetProperty("appliedVersion", out var av) && av.ValueKind == JsonValueKind.String)
            {
                var applied = av.GetString();
                cfg.RulesAppliedVersion = string.IsNullOrWhiteSpace(applied) ? null : applied!.Trim();
            }
        }
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"读取 CLI 配置失败（按未激活处理）：{file}：{ex.Message}");
            return cfg;
        }
        return cfg;
    }

    /// <summary>
    /// 写配置（明文 <c>v:2</c> 单行 JSON）：<c>license</c> 写许可串原文（验签过的 <see cref="LicenseSection.Raw"/>），
    /// 没有许可写 <c>null</c>；<c>check</c> / <c>rules</c> 明文照写。同目录临时文件 + 换名（写一半失败不会留下半截 JSON）。
    /// 返回错误说明或 null。
    /// </summary>
    public string? Save(string? path = null)
    {
        var file = path ?? FilePath;
        var sb = new StringBuilder();
        sb.Append("{\"v\":").Append(Version)
          .Append(",\"license\":").Append(License is null ? "null" : JsonOut.Quote(License.Raw))
          .Append(",\"check\":{\"at\":").Append(JsonOut.Int(CheckedAt))
          .Append("},\"rules\":{\"appliedVersion\":").Append(JsonOut.Quote(RulesAppliedVersion))
          .Append("}}");
        return FileReplace.Write(file, Encoding.UTF8.GetBytes(sb.ToString()));
    }
}

/// <summary>
/// 本地许可的运行时判定：看 <c>LICENSE</c> 里验签通过的 payload 字段（格式化码、到期日、登记时间；
/// 验签在 <see cref="CliConfig.Load"/> 每次读时做，<see cref="LicenseVerifier"/>）。
/// 本地再规范化码、校验到期日格式；到期判定唯一口径 <c>today &gt; 到期日</c>（到期日当天仍有效，次日 0 点起过期；北京时间）。
/// 已过期 → 回到试用档（查询限幅）且停规则更新，见 <see cref="Expired"/> / <see cref="Trial"/> / <see cref="RulesEntitled"/>。
/// 许可串由服务端 ECDSA P-256 私钥签发：手改到期日 / 改码 → 验签失败按未激活；
/// 认码、到期、设备绑定最终仍以在线服务端为准（规则请求带设备头，失效类错误码清本地许可，见 <see cref="LicenseInvalidator"/>）。
/// </summary>
internal sealed record LicenseRuntime
{
    public required bool Present { get; init; }        // 本地有 license 段
    public required bool Valid { get; init; }          // 激活码格式合法 + 到期日是合法日期
    public ParsedCode? Parsed { get; init; }
    public string? ExpiresAtIso { get; init; }         // YYYY-MM-DD（来自验签通过的 payload.expiresOn）
    public long ActivatedAt { get; init; }
    public required string Today { get; init; }

    private string? ExpiresOnCompact => LicenseCode.CompactDate(ExpiresAtIso);

    /// <summary>已过期：合法许可且 <c>today &gt; 到期日</c>（到期日当天仍是 false）。</summary>
    public bool Expired => Valid && ExpiresOnCompact is { } e && LicenseCode.Expired(e, Today);

    /// <summary>查询档位：未激活 / 本地许可无效 / 已过期都回到试用档（只最新 1 份 / growth top 3 / pending 只总数）。</summary>
    public bool Trial => !(Present && Valid) || Expired;

    /// <summary>规则更新权益：有效许可且未过期（过期后连本地都不发请求）。</summary>
    public bool RulesEntitled => Present && Valid && !Expired;

    public static LicenseRuntime Evaluate(CliConfig cfg, string today)
    {
        var lic = cfg.License;
        if (lic is null)
            return new LicenseRuntime { Present = false, Valid = false, Today = today };

        var parsed = LicenseCode.Parse(lic.Code);
        var compact = LicenseCode.CompactDate(lic.ExpiresAt);
        var valid = parsed is not null && LicenseCode.ValidDate(compact);
        return new LicenseRuntime
        {
            Present = true,
            Valid = valid,
            Parsed = valid ? parsed : null,
            ExpiresAtIso = valid ? LicenseCode.IsoDate(compact!) : null,
            ActivatedAt = lic.ActivatedAt,
            Today = today,
        };
    }
}
