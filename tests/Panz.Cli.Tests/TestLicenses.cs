using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Panz.Cli.License;
using Panz.Cli.Util;

namespace Panz.Cli.Tests;

/// <summary>
/// 单测用的许可串素材。**全是测试专用密钥，不进生产、不进生产公钥表**：
///   · API.md §9「测试向量」的测试公钥 + payload 原文 + 许可串原文（原文照抄文档，Go 签的 .NET 要能验）；
///   · 进程内现生成的一对 P-256 测试密钥：用来签各种到期日 / 设备 / 码的许可串，喂给其它分支的用例。
/// 生产公钥不进单测的验签路径：用例全程把 <see cref="LicenseVerifier.KeyTableOverride"/> 设成测试公钥表。
/// </summary>
internal static class TestLicenses
{
    // ---------------- API.md §9「测试向量」（原文照抄） ----------------

    public const string VectorKid = "k1";
    public const string VectorCode = "P-7K3M-9Q2X-4TRD-8VWN";
    public const string VectorDevice = "test-device-0001";
    public const string VectorExpiresOn = "2027-01-10";
    public const long VectorActivatedAt = 1765432100;
    public const long VectorIat = 1766000000;

    /// <summary>许可串中间那段 base64url 解码后的字节（无结尾换行）。</summary>
    public const string VectorPayloadJson =
        "{\"kid\":\"k1\",\"code\":\"P-7K3M-9Q2X-4TRD-8VWN\",\"deviceId\":\"test-device-0001\",\"expiresOn\":\"2027-01-10\",\"activatedAt\":1765432100,\"iat\":1766000000}";

    /// <summary>API.md §9 的测试公钥（SPKI PEM，不是生产公钥）。</summary>
    public const string VectorPublicKeyPem =
        "-----BEGIN PUBLIC KEY-----\n" +
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEXPrrmHaDOhaTMfCM9oUij2qcGwFC\n" +
        "W3qTWMVieqH9/UZi2hE1wWl77Ex4nsC3due1waHDo3zfZ/UgLCbq+jHQ6Q==\n" +
        "-----END PUBLIC KEY-----\n";

    /// <summary>API.md §9 的测试许可串原文（测试私钥签的 ECDSA P-256 P1363 64 字节）。</summary>
    public const string VectorLicense =
        "PZL1.eyJraWQiOiJrMSIsImNvZGUiOiJQLTdLM00tOVEyWC00VFJELThWV04iLCJkZXZpY2VJZCI6InRlc3QtZGV2aWNlLTAwMDEiLCJleHBpcmVzT24iOiIyMDI3LTAxLTEwIiwiYWN0aXZhdGVkQXQiOjE3NjU0MzIxMDAsImlhdCI6MTc2NjAwMDAwMH0.l-MlMD8sDiKPcubmzgIhf5dmGMYtDDig8fh6EZaXeR7kUlJvI9JgrAI45m_1JsCsm46h842XgwMI5k7_HVW9ew";

    /// <summary>API.md §9 测试公钥表（只有测试向量那一把；单独一张表，不混进生产表）。</summary>
    public static readonly IReadOnlyDictionary<string, string> VectorKeys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["k1"] = VectorPublicKeyPem,
    };

    // ---------------- 进程内测试密钥（现生成，只活在这次测试进程里） ----------------

    public const long DefaultIat = 1766000000;

    private static readonly ECDsa TestKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>进程内测试私钥导出的 SPKI PEM（公钥）。</summary>
    public static readonly string TestPublicKeyPem = TestKey.ExportSubjectPublicKeyInfoPem();

    /// <summary>进程内测试公钥表（默认注入 <see cref="LicenseVerifier.KeyTableOverride"/>）：kid k1 = 现生成的测试公钥。</summary>
    public static readonly IReadOnlyDictionary<string, string> TestKeys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["k1"] = TestPublicKeyPem,
    };

    // ---------------- 工具 ----------------

    public static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] DecodeBase64Url(string s)
    {
        var padded = s.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch
        {
            0 => string.Empty,
            2 => "==",
            3 => "=",
            _ => throw new FormatException("不是合法 base64url"),
        };
        return Convert.FromBase64String(padded);
    }

    /// <summary>按 API.md §9 的序列化规则拼 payload 原文：字段顺序 kid,code,deviceId,expiresOn,activatedAt,iat；紧凑 JSON、无结尾换行。</summary>
    public static string PayloadJson(string kid, string code, string deviceId, string expiresOn, long activatedAt, long iat = DefaultIat)
        => "{\"kid\":" + JsonOut.Quote(kid)
           + ",\"code\":" + JsonOut.Quote(code)
           + ",\"deviceId\":" + JsonOut.Quote(deviceId)
           + ",\"expiresOn\":" + JsonOut.Quote(expiresOn)
           + ",\"activatedAt\":" + activatedAt.ToString(CultureInfo.InvariantCulture)
           + ",\"iat\":" + iat.ToString(CultureInfo.InvariantCulture) + "}";

    /// <summary>用进程内测试私钥签一段 payload 原文（ECDSA P-256 + SHA-256，P1363 64 字节，base64url 无填充）。</summary>
    public static string SignRawPayload(string payloadJson)
    {
        var payloadBytes = Encoding.UTF8.GetBytes(payloadJson);
        var sig = TestKey.SignData(payloadBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return "PZL1." + Base64Url(payloadBytes) + "." + Base64Url(sig);
    }

    /// <summary>签一个许可串（payload 按 API.md §9 的字段顺序拼）。</summary>
    public static string Sign(string code, string deviceId, string expiresOn, long activatedAt, long iat = DefaultIat, string kid = "k1")
        => SignRawPayload(PayloadJson(kid, code, deviceId, expiresOn, activatedAt, iat));

    /// <summary>签一个许可串并组装成 <see cref="CliConfig.LicenseSection"/>（<c>Raw</c> 是签名串，字段取自 payload）。</summary>
    public static CliConfig.LicenseSection Section(string code, string expiresOn, long activatedAt, string deviceId, long iat = DefaultIat)
        => new(Sign(code, deviceId, expiresOn, activatedAt, iat), code, expiresOn, activatedAt);

    /// <summary>把许可串 payload 原文里的 <paramref name="oldText"/> 换成 <paramref name="newText"/>，签名字节不动 → 验签必失败。</summary>
    public static string ReplaceInPayload(string license, string oldText, string newText)
    {
        var parts = license.Split('.');
        var payload = Encoding.UTF8.GetString(DecodeBase64Url(parts[1]));
        var changed = payload.Replace(oldText, newText, StringComparison.Ordinal);
        return parts[0] + "." + Base64Url(Encoding.UTF8.GetBytes(changed)) + "." + parts[2];
    }

    /// <summary>改签名 base64url 里的第一个字符（不动 payload）→ 验签必失败。</summary>
    public static string FlipSigChar(string license)
    {
        var parts = license.Split('.');
        var sig = parts[2].ToCharArray();
        sig[0] = sig[0] == 'A' ? 'B' : 'A';
        return parts[0] + "." + parts[1] + "." + new string(sig);
    }
}
