using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Panz.Core;
using Panz.Cli.Util;

namespace Panz.Cli.License;

/// <summary>
/// CLI 本地配置（<c>&lt;数据根&gt;\LICENSE</c>）：许可 + 自动检查时间 + 已应用的规则库版本。
///
/// <code>
/// {"license":{"code":"P-7K3M-9Q2X-4TRD-8VWN","expiresAt":"2027-12-16","activatedAt":1765432100},
///  "check":{"at":1765432100},"rules":{"appliedVersion":"1"}}
/// </code>
///
/// <c>license</c> 是独立一段（二期 <c>subscription</c> 另起字段、不覆盖这里，放行条件两者 OR）。
/// 激活码是 16 位随机短码（服务端码表认码），本地不做密码学验签；<c>expiresAt</c> 取自
/// <c>activate</c> 响应的 <c>expiresOn</c> 写入。文件落盘为 AES-256-GCM 加密信封
/// （<see cref="CliConfigCrypto"/>，内嵌密钥 + 设备标识，防随手改、拷机失效；不是安全边界）：
/// 改文本会校验失败按未激活处理。真正的认码与到期以在线服务端为准
/// （规则接口带设备头校验；失效类错误码会清本地许可，见 <see cref="LicenseInvalidator"/>）。
/// <c>rules.appliedVersion</c> 是最近一次 <c>rules update</c> 成功时记下的清单 <c>version</c>
/// （没记录过为 null）；自动检查拿它和清单比较判断「规则库有没有新版」。
/// </summary>
internal sealed class CliConfig
{
    public sealed record LicenseSection(string Code, string ExpiresAt, long ActivatedAt);

    public LicenseSection? License { get; set; }
    public long CheckedAt { get; set; }

    /// <summary>已应用到的规则库清单 version；null = 没记录过。</summary>
    public string? RulesAppliedVersion { get; set; }

    public static string FilePath => Path.Combine(AppPaths.Root, "LICENSE");

    /// <summary>
    /// 读配置。文件不存在都当空配置（不是错误：全新环境就是没激活）。
    /// 文件内容是加密信封（<see cref="CliConfigCrypto"/>），先解密：校验失败（被改过 / 别的机器 / 不是密文）
    /// 按未激活处理并 stderr 提示。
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

        var decrypted = CliConfigCrypto.Decrypt(raw);
        if (!decrypted.Ok)
        {
            Console.Error.WriteLine($"读取 CLI 配置失败（按未激活处理）：{file}：{decrypted.Error}");
            return cfg;
        }

        try
        {
            using var doc = JsonDocument.Parse(decrypted.Plaintext ?? string.Empty);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return cfg;

            if (root.TryGetProperty("license", out var lic) && lic.ValueKind == JsonValueKind.Object)
            {
                var code = lic.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var exp = lic.TryGetProperty("expiresAt", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                var at = lic.TryGetProperty("activatedAt", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetInt64(out var atv) ? atv : 0;
                if (!string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(exp))
                    cfg.License = new LicenseSection(code!, exp!, at);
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

    /// <summary>写配置：同目录临时文件 + 换名（写一半失败不会留下半截 JSON）。返回错误说明或 null。</summary>
    public string? Save(string? path = null)
    {
        var file = path ?? FilePath;
        var sb = new StringBuilder();
        sb.Append('{');
        if (License is null)
        {
            sb.Append("\"license\":null");
        }
        else
        {
            sb.Append("\"license\":{\"code\":").Append(JsonOut.Quote(License.Code))
              .Append(",\"expiresAt\":").Append(JsonOut.Quote(License.ExpiresAt))
              .Append(",\"activatedAt\":").Append(JsonOut.Int(License.ActivatedAt))
              .Append('}');
        }
        sb.Append(",\"check\":{\"at\":").Append(JsonOut.Int(CheckedAt))
          .Append("},\"rules\":{\"appliedVersion\":").Append(JsonOut.Quote(RulesAppliedVersion))
          .Append("}}");
        // 落盘的永远是加密信封（AES-256-GCM，内嵌密钥 + 设备标识；防随手改，不是安全边界）
        return FileReplace.Write(file, Encoding.UTF8.GetBytes(CliConfigCrypto.Encrypt(sb.ToString())));
    }
}

/// <summary>
/// 本地许可的运行时判定：只看 <c>LICENSE</c> 里的格式化码与到期日（码无签名；认码、到期、设备绑定都以在线服务端为准）。
/// 本地规范化码、校验到期日格式；到期判定唯一口径 <c>today &gt; 到期日</c>（到期日当天仍有效，次日 0 点起过期；北京时间）。
/// 已过期 → 回到试用档（查询限幅）且停规则更新，见 <see cref="Expired"/> / <see cref="Trial"/> / <see cref="RulesEntitled"/>。
/// 本地文件是加密的（防随手改，见 <see cref="CliConfigCrypto"/>），但密钥在 exe 里、设备标识可读，
/// 能逆向的人仍可伪造离线档位；在线规则请求仍被服务端码表拒。
/// </summary>
internal sealed record LicenseRuntime
{
    public required bool Present { get; init; }        // 本地有 license 段
    public required bool Valid { get; init; }          // 激活码格式合法 + 到期日是合法日期
    public ParsedCode? Parsed { get; init; }
    public string? ExpiresAtIso { get; init; }         // YYYY-MM-DD（来自 activate 响应 expiresOn）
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
