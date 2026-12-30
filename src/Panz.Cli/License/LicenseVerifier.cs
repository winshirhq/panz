using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Panz.Cli.License;

/// <summary>验签通过的许可串 payload（<c>server/docs/API.md</c> §9「许可串格式」）。</summary>
internal sealed record LicensePayload(
    string Kid, string Code, string DeviceId, string ExpiresOn, long ActivatedAt, long Iat);

/// <summary>许可串校验结果：<c>Ok=false</c> 时 <see cref="Reason"/> 是一句可直接接进错误消息的原因。</summary>
internal sealed record LicenseCheck(bool Ok, LicensePayload? Payload = null, string? Reason = null);

/// <summary>
/// 许可串（<c>PZL1.&lt;payload_b64url&gt;.&lt;sig_b64url&gt;</c>）的解析与验签（<c>server/docs/API.md</c> §9）。
///
/// 算法：ECDSA P-256 + SHA-256，签名 P1363 固定 64 字节（<c>r</c> 32 字节 ‖ <c>s</c> 32 字节，大端）；
/// 验签对象是 base64url **解码后的 payload 原始字节**（不重新序列化 JSON）。
/// 公钥按 payload 里的 <c>kid</c> 从内嵌的 <c>kid → SPKI PEM</c> 表里取，表里没有的 kid 一律拒。
/// 校验顺序（API.md §9，全部通过才算有效）：解析许可串 → 按 kid 取公钥验签 → payload 字段齐全且
/// <c>expiresOn</c> 是合法 <c>YYYY-MM-DD</c> → <c>deviceId</c> 等于本机设备标识（读不到即不通过）→
/// （activate / refresh）<c>code</c> 规范化后等于本次请求的码。
/// </summary>
internal static class LicenseVerifier
{
    public const string Prefix = "PZL1";
    public const int SignatureBytes = 64;
    private const int MaxPayloadBytes = 4096;

    // 生产公钥表：kid → SPKI PEM。初始只有生产那一把 k1（2026-12-31 用户提供，与 server/README.md 同一把）。
    // 轮换密钥：新客户端多带一把新公钥；服务端换新私钥 + 新 kid（PANZ_LICENSE_KID，缺省 k1）即可。
    // 这是验签公钥、不是秘密：私钥只在服务端，不进仓库 / 不进文档 / 不进客户端。
    private const string ProductionK1Pem =
        "-----BEGIN PUBLIC KEY-----\n" +
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAESMoCsaQHsEthSOplbwg/IpcirPXM\n" +
        "Ia0INRalfbEK9+/UTSOjxucpZMoObyuz1Yzs+3ZJGs8lRvggyqZ1ay/kTQ==\n" +
        "-----END PUBLIC KEY-----\n";

    private static readonly IReadOnlyDictionary<string, string> ProductionKeyTable =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["k1"] = ProductionK1Pem,
        };

    /// <summary>
    /// 测试注入：整张 <c>kid → SPKI PEM</c> 公钥表，**替换**（不是并入）生产表 ——
    /// 单测全程用自己的测试公钥表，生产公钥不进单测的验签路径。生产为 null。
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? KeyTableOverride;

    /// <summary>测试注入：本机设备标识来源（默认 <see cref="DeviceIdentity.Current"/>；返回 null = 读不到）。</summary>
    internal static Func<string?>? DeviceIdOverride;

    private static IReadOnlyDictionary<string, string> KeyTable => KeyTableOverride ?? ProductionKeyTable;

    /// <summary>本机设备标识；读不到返回 null（设备绑定校验即不通过）。</summary>
    internal static string? CurrentDeviceId()
    {
        if (DeviceIdOverride is not null) return DeviceIdOverride();
        return DeviceIdentity.Current().DeviceId;
    }

    /// <summary>
    /// 校验一个许可串：解析 → 按 kid 取公钥验签 → payload 字段与 <c>expiresOn</c> → <c>deviceId</c> 绑定本机 →
    /// （给了 <paramref name="requestCode"/> 时）<c>code</c> 规范化后等于请求的码。
    /// </summary>
    public static LicenseCheck Verify(string? license, string? localDeviceId, string? requestCode = null)
    {
        if (!TrySplit(license, out var payloadPart, out var sigPart))
            return new LicenseCheck(false, Reason: "不是 PZL1.<payload>.<sig> 许可串");

        if (!TryBase64UrlDecode(payloadPart, out var payloadBytes)
            || payloadBytes.Length == 0 || payloadBytes.Length > MaxPayloadBytes)
            return new LicenseCheck(false, Reason: "payload 不是合法 base64url");
        if (!TryBase64UrlDecode(sigPart, out var sig) || sig.Length != SignatureBytes)
            return new LicenseCheck(false, Reason: "签名不是 64 字节的 base64url");

        // kid 只用来选公钥。这一步还没验签，payload 按不可信输入处理：只查表，回显 kid 有长度上限。
        var kid = ReadKid(payloadBytes);
        if (kid is null)
            return new LicenseCheck(false, Reason: "payload 不是合法 JSON 或缺 kid");
        if (!KeyTable.TryGetValue(kid, out var pem))
            return new LicenseCheck(false, Reason: kid.Length <= 16 ? $"公钥表里没有 kid {kid}" : "公钥表里没有该 kid");

        if (!VerifySignature(payloadBytes, sig, pem))
            return new LicenseCheck(false, Reason: "验签失败");

        // 验签过了才信 payload 内容：字段齐全 + expiresOn 合法 YYYY-MM-DD
        var payload = ReadPayload(payloadBytes, out var fieldError);
        if (payload is null) return new LicenseCheck(false, Reason: fieldError);

        if (string.IsNullOrEmpty(localDeviceId))
            return new LicenseCheck(false, Reason: "读不到本机设备标识");
        if (!string.Equals(payload.DeviceId, localDeviceId, StringComparison.Ordinal))
            return new LicenseCheck(false, Reason: "deviceId 与本机不符");

        if (requestCode is not null)
        {
            var want = LicenseCode.Normalize(requestCode);
            var got = LicenseCode.Normalize(payload.Code);
            if (want is null || got is null || !string.Equals(want, got, StringComparison.Ordinal))
                return new LicenseCheck(false, Reason: "code 与请求的激活码不符");
        }

        return new LicenseCheck(true, payload);
    }

    /// <summary>
    /// activate / refresh 的 200 许可串校验：任一不过报本地 <c>BAD_RESPONSE</c>（沿用现有错误呈现，
    /// 不新增服务端错误码）；<paramref name="action"/> 是「激活」/「刷新」，只用于消息措辞。
    /// </summary>
    public static (LicensePayload? Payload, ApiFailure? Error) VerifyResponse(
        string action, string? license, string? localDeviceId, string? requestCode)
    {
        var check = Verify(license, localDeviceId, requestCode);
        if (check.Ok && check.Payload is not null) return (check.Payload, null);
        return (null, new ApiFailure("BAD_RESPONSE", $"服务端{action}响应的许可串无效（{check.Reason}）", 200));
    }

    // ---------------- 内部 ----------------

    /// <summary>三段式 <c>PZL1.&lt;payload&gt;.&lt;sig&gt;</c>：前缀必须是 PZL1，两段都非空。</summary>
    private static bool TrySplit(string? license, out string payloadPart, out string sigPart)
    {
        payloadPart = string.Empty;
        sigPart = string.Empty;
        if (string.IsNullOrEmpty(license)) return false;
        var parts = license.Split('.');
        if (parts.Length != 3) return false;
        if (!string.Equals(parts[0], Prefix, StringComparison.Ordinal)) return false;
        if (parts[1].Length == 0 || parts[2].Length == 0) return false;
        payloadPart = parts[1];
        sigPart = parts[2];
        return true;
    }

    /// <summary>base64url 无填充（字母表 <c>-</c> <c>_</c>，不带 <c>=</c>）；含其它字符一律拒。</summary>
    private static bool TryBase64UrlDecode(string s, out byte[] bytes)
    {
        bytes = [];
        if (s.Length == 0) return false;
        var sb = new StringBuilder(s.Length + 3);
        foreach (var c in s)
        {
            if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9')) sb.Append(c);
            else if (c == '-') sb.Append('+');
            else if (c == '_') sb.Append('/');
            else return false;
        }
        switch (s.Length % 4)
        {
            case 0: break;
            case 2: sb.Append("=="); break;
            case 3: sb.Append('='); break;
            default: return false;   // 长度 % 4 == 1 不可能是合法 base64url
        }
        try
        {
            bytes = Convert.FromBase64String(sb.ToString());
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>还没验签时只读 <c>kid</c> 用来选公钥。</summary>
    private static string? ReadKid(byte[] payloadBytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadBytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("kid", out var kidEl) || kidEl.ValueKind != JsonValueKind.String) return null;
            var kid = kidEl.GetString();
            return string.IsNullOrEmpty(kid) ? null : kid;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>验签通过后读全部 payload 字段：六个字段必须齐全且类型对，<c>expiresOn</c> 必须是合法 <c>YYYY-MM-DD</c>。</summary>
    private static LicensePayload? ReadPayload(byte[] payloadBytes, out string? error)
    {
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(payloadBytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "payload 不是 JSON 对象";
                return null;
            }

            var kid = ReadText(root, "kid");
            if (string.IsNullOrEmpty(kid)) { error = "payload 缺字段 kid"; return null; }
            var code = ReadText(root, "code");
            if (string.IsNullOrEmpty(code)) { error = "payload 缺字段 code"; return null; }
            var deviceId = ReadText(root, "deviceId");
            if (string.IsNullOrEmpty(deviceId)) { error = "payload 缺字段 deviceId"; return null; }
            var expiresOn = ReadText(root, "expiresOn");
            if (string.IsNullOrEmpty(expiresOn)) { error = "payload 缺字段 expiresOn"; return null; }
            if (!TryReadInt64(root, "activatedAt", out var activatedAt)) { error = "payload 缺字段 activatedAt"; return null; }
            if (!TryReadInt64(root, "iat", out var iat)) { error = "payload 缺字段 iat"; return null; }
            if (!IsIsoDate(expiresOn))
            {
                error = $"payload 的 expiresOn 不是合法 YYYY-MM-DD（{expiresOn}）";
                return null;
            }
            return new LicensePayload(kid, code, deviceId, expiresOn, activatedAt, iat);
        }
        catch (JsonException)
        {
            error = "payload 不是合法 JSON";
            return null;
        }
    }

    private static string? ReadText(JsonElement root, string name)
        => root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool TryReadInt64(JsonElement root, string name, out long value)
    {
        value = 0;
        return root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value);
    }

    /// <summary>严格 <c>YYYY-MM-DD</c> 且是真实日期（8 位 YYYYMMDD / 带空白的都不算）。</summary>
    private static bool IsIsoDate(string s)
    {
        if (s.Length != 10 || s[4] != '-' || s[7] != '-') return false;
        return LicenseCode.ValidDate(s.Replace("-", string.Empty));
    }

    /// <summary>ECDSA P-256 + SHA-256，P1363 固定 64 字节签名（.NET 默认格式，这里显式写出）。公钥是 SPKI PEM。</summary>
    private static bool VerifySignature(byte[] payloadBytes, byte[] signature, string publicKeyPem)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(publicKeyPem);
            return ecdsa.VerifyData(payloadBytes, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return false;
        }
    }
}
