using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Panz.Core;
using Panz.Core.Rules;

namespace Panz.Cli.License;

/// <summary>接口失败：<see cref="Code"/> 取服务端错误码或本地 <c>NETWORK</c>；<see cref="Message"/> 可直接上屏。</summary>
internal sealed record ApiFailure(string Code, string Message, int HttpStatus);

/// <summary>
/// <c>POST /license/activate</c> 与 <c>POST /license/refresh</c> 的 200 响应：**只含 <c>license</c> 一个字段**
/// （<c>PZL1.&lt;payload_b64url&gt;.&lt;sig_b64url&gt;</c> 许可串，API.md §9「许可串格式」）。
/// 本类只管 HTTP 与响应形状（缺 <c>license</c> 报 <c>BAD_RESPONSE</c>）；验签与设备 / 码绑定由上层
/// <see cref="LicenseVerifier.VerifyResponse"/> 做。旧版明文响应字段不再解析、不做兼容。
/// </summary>
internal sealed record LicenseResponse(string License);

/// <summary>
/// 服务端接口：激活登记 / 取消激活 / 刷新有效期（<c>https://panzapi.winshir.com</c>，<c>server/docs/API.md</c> §9）
/// 与规则库下载（清单和规则包是 <c>https://panz.winshir.com</c> 静态站文件，API.md §10 的
/// <c>GET /rules/authorize/*</c> 由线上 Caddy <c>forward_auth</c> 回调，CLI 不直接调）。
///
/// 地址写死；**日志不落激活码原文**（本类不写日志，错误消息也不带码）。
/// 规则请求的凭据是请求头 <c>X-Panz-License</c>，不走会话令牌；只允许把它发去
/// <c>https://panz.winshir.com/</c>（清单与包 URL 同一白名单，其它主机在发请求前就拒）。
/// </summary>
internal sealed class PanzApi
{
    public const string DefaultBaseUrl = "https://panzapi.winshir.com";
    public const string LicenseHeader = "X-Panz-License";

    /// <summary>规则下载鉴权的设备头（值为 CLI 的 deviceId；与激活登记的设备哈希比对，API.md §10）。</summary>
    public const string DeviceHeader = "X-Panz-Device";

    /// <summary>静态站根（公开文件 SKILL.md / install-prompt.txt 与需鉴权的 /rules/*）。</summary>
    public const string StaticBaseUrl = "https://panz.winshir.com";

    /// <summary>规则清单地址（Caddy forward_auth 回调 API 鉴权，请求带 <see cref="LicenseHeader"/>）。</summary>
    public const string ManifestUrl = StaticBaseUrl + "/rules/manifest.json";

    private readonly HttpClient _http;
    private readonly string _base;

    public PanzApi(HttpClient http, string baseUrl = DefaultBaseUrl)
    {
        _http = http;
        _base = baseUrl.TrimEnd('/');
    }

    /// <summary>
    /// 规则清单 / 规则包只接受 <c>https://panz.winshir.com/</c> 前缀的绝对地址
    /// （不带显式端口、不带 userinfo；其它主机 / 相对地址 / http 一律拒）。
    /// 用于清单 <c>files[].url</c> 与 <see cref="GetPackByUrlAsync"/> 的前置检查。
    /// </summary>
    public static bool IsAllowedStaticUrl(string? url)
    {
        const string prefix = StaticBaseUrl + "/";
        if (string.IsNullOrEmpty(url)) return false;
        if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttps
               && uri.Host.Equals("panz.winshir.com", StringComparison.OrdinalIgnoreCase)
               && uri.IsDefaultPort
               && string.IsNullOrEmpty(uri.UserInfo);
    }

    /// <summary>清单里所有 <c>files[].url</c> 都是静态站地址；有一个不是就返回错误说明（按 BAD_MANIFEST）。</summary>
    public static string? ValidateManifestFiles(RulePackManifest manifest)
    {
        foreach (var file in manifest.Files)
        {
            if (!IsAllowedStaticUrl(file.Url))
                return $"清单 files[{file.Name}].url 不是 {StaticBaseUrl}/ 下的绝对地址：{file.Url}";
        }
        return null;
    }

    /// <summary>默认客户端：短超时（连不上不该让用户干等），不自动跳转（避免 POST 被降级成 GET）。</summary>
    public static HttpClient CreateDefault()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("panzcli");
        return http;
    }

    public async Task<(LicenseResponse? Ok, ApiFailure? Error)> ActivateAsync(
        string code, string deviceId, CancellationToken ct)
    {
        var (json, failure) = await PostJsonAsync("/license/activate", CodeDeviceBody(code, deviceId), ct).ConfigureAwait(false);
        return failure is not null ? (null, failure) : ParseLicenseResponse(json!, "激活");
    }

    /// <summary>
    /// 刷新有效期（<c>POST /license/refresh</c>，需求 2026-12-27-license-expiry-refresh §3.2）：入参与响应形状
    /// 同激活（200 只回重新签发的许可串）；过期码服务端也回 200，只读不改库（不续期）。错误码沿用激活那套（<c>API.md</c> §9）。
    /// </summary>
    public async Task<(LicenseResponse? Ok, ApiFailure? Error)> RefreshAsync(
        string code, string deviceId, CancellationToken ct)
    {
        var (json, failure) = await PostJsonAsync("/license/refresh", CodeDeviceBody(code, deviceId), ct).ConfigureAwait(false);
        return failure is not null ? (null, failure) : ParseLicenseResponse(json!, "刷新");
    }

    private static string CodeDeviceBody(string code, string deviceId)
        => "{\"code\":" + Util.JsonOut.Quote(code) + ",\"deviceId\":" + Util.JsonOut.Quote(deviceId) + "}";

    /// <summary>
    /// 解析激活 / 刷新共用的 200 响应：**只认 <c>license</c> 字段**（非空字符串，原样返回，不在这里验签）。
    /// 缺 <c>license</c> / 不是字符串 / 空串 / 根不是对象 → <c>BAD_RESPONSE</c>；
    /// 旧版明文响应（<c>code</c> / <c>expiresOn</c> / <c>activatedAt</c>）没有 <c>license</c>，就是坏响应，不做兼容。
    /// </summary>
    private static (LicenseResponse? Ok, ApiFailure? Error) ParseLicenseResponse(string json, string action)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("license", out var licEl) && licEl.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(licEl.GetString()))
                return (new LicenseResponse(licEl.GetString()!), null);
            return (null, new ApiFailure("BAD_RESPONSE", $"服务端{action}响应缺 license 许可串", 200));
        }
        catch (JsonException ex)
        {
            return (null, new ApiFailure("BAD_RESPONSE", $"服务端{action}响应不是合法 JSON：" + ex.Message, 200));
        }
    }

    public async Task<ApiFailure?> DeactivateAsync(string code, string deviceId, CancellationToken ct)
    {
        var body = "{\"code\":" + Util.JsonOut.Quote(code) + ",\"deviceId\":" + Util.JsonOut.Quote(deviceId) + "}";
        var (json, failure) = await PostJsonAsync("/license/deactivate", body, ct).ConfigureAwait(false);
        if (failure is not null) return failure;

        try
        {
            using var doc = JsonDocument.Parse(json!);
            var released = doc.RootElement.TryGetProperty("released", out var r) && r.ValueKind == JsonValueKind.True;
            return released ? null : new ApiFailure("BAD_RESPONSE", "服务端取消响应未确认释放", 200);
        }
        catch (JsonException ex)
        {
            return new ApiFailure("BAD_RESPONSE", "服务端取消响应不是合法 JSON：" + ex.Message, 200);
        }
    }

    /// <summary>
    /// 规则清单原样文本（解析交给 <see cref="RulePack.TryParseManifest"/>）。
    /// 地址固定 <see cref="ManifestUrl"/>（<c>https://panz.winshir.com/rules/manifest.json</c>），
    /// 带激活码头与设备头（<see cref="DeviceHeader"/>）。设备标识为空时不发请求。
    /// </summary>
    public async Task<(string? Json, ApiFailure? Error)> GetManifestAsync(string code, string deviceId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return (null, DeviceMissing());

        try
        {
            using var req = RulesRequest(new Uri(ManifestUrl), code, deviceId);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (null, ParseFailure(text, (int)resp.StatusCode));
            return (text, null);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            return (null, NetworkFailure(ex));
        }
    }

    /// <summary>
    /// 规则包原始字节；sha256 由上层按清单校验。地址取清单 <c>files[].url</c>，
    /// **白名单之外在发出任何请求之前拒绝**（绝不把激活码头带去别的域）。
    /// 同请求带设备头 <see cref="DeviceHeader"/>；设备标识为空时不发请求。
    /// </summary>
    public async Task<(byte[]? Bytes, ApiFailure? Error)> GetPackByUrlAsync(
        string code, string deviceId, string url, CancellationToken ct)
    {
        if (!IsAllowedStaticUrl(url))
            return (null, new ApiFailure("BAD_MANIFEST",
                $"规则包地址不是 {StaticBaseUrl}/ 下的绝对地址，已拒绝（未发送请求）：{url}", 0));
        if (string.IsNullOrWhiteSpace(deviceId))
            return (null, DeviceMissing());

        try
        {
            using var req = RulesRequest(new Uri(url), code, deviceId);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return (null, ParseFailure(text, (int)resp.StatusCode));
            }
            if (resp.Content.Headers.ContentLength is > RulePack.MaxFileBytes)
                return (null, new ApiFailure("BAD_RESPONSE", "规则包超过大小上限", (int)resp.StatusCode));
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length > RulePack.MaxFileBytes)
                return (null, new ApiFailure("BAD_RESPONSE", "规则包超过大小上限", (int)resp.StatusCode));
            return (bytes, null);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            return (null, NetworkFailure(ex));
        }
    }

    // ---------------- 内部 ----------------

    private async Task<(string? Json, ApiFailure? Error)> PostJsonAsync(string path, string body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, _base + path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        try
        {
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (null, ParseFailure(text, (int)resp.StatusCode));
            return (text, null);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            return (null, NetworkFailure(ex));
        }
    }

    private static HttpRequestMessage RulesRequest(Uri uri, string code, string deviceId)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation(LicenseHeader, code);
        req.Headers.TryAddWithoutValidation(DeviceHeader, deviceId);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        return req;
    }

    private static ApiFailure DeviceMissing()
        => new("DEVICE_ID", "拿不到设备标识（MachineGuid 不可读），未发送规则请求。", 0);

    private static ApiFailure ParseFailure(string body, int status)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var code = err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var msg = err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                if (!string.IsNullOrWhiteSpace(code) || !string.IsNullOrWhiteSpace(msg))
                    return new ApiFailure(code ?? ("HTTP_" + status), msg ?? ("服务端返回 HTTP " + status), status);
            }
        }
        catch (JsonException)
        {
            // 不是标准错误体，按 HTTP 状态报
        }
        return new ApiFailure("HTTP_" + status, $"服务端返回 HTTP {status}", status);
    }

    private static ApiFailure NetworkFailure(Exception ex) => ex switch
    {
        OperationCanceledException => new ApiFailure("NETWORK", "连接服务端超时", 0),
        _ => new ApiFailure("NETWORK", "连不上服务端：" + ex.Message, 0),
    };
}
