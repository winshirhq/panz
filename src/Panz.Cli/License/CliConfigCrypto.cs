using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Panz.Cli.License;

/// <summary>
/// <c>&lt;数据根&gt;\LICENSE</c> 的本地加密（防随手改，**不是安全边界**）。
///
/// 形态：AES-256-GCM 加密后的单行 JSON 信封
/// <c>{"v":1,"nonce":"&lt;base64 12B&gt;","data":"&lt;base64 ciphertext||tag&gt;"}</c>；
/// 密钥 = SHA256("panz-cli-config-v1|" + 内置密钥 + "|" + 设备标识)，设备标识取自
/// <see cref="DeviceIdentity.Current"/>（MachineGuid 的加盐哈希；读不到时退化为常量 "no-device"，
/// 不因为没有 MachineGuid 把 CLI 弄坏）。随机 nonce 每次保存重生成，AAD 固定。
///
/// 能挡住什么：打开 <c>LICENSE</c> 改到期日 / 码 / <c>appliedVersion</c>、拷到别台机器直接用
/// （密钥跟设备 ID 走，解密失败按未激活处理）。
/// 挡不住什么：密钥和算法都在 exe 里，能逆 exe 的人可以提取内置密钥并伪造/重加密；
/// 真正的认码、到期与设备绑定仍以在线服务端为准（<c>rules update</c> / 激活接口 / 小程序）。
/// </summary>
internal static class CliConfigCrypto
{
    private const int Version = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const string AadText = "panz-cli-config-v1";
    private static readonly byte[] Aad = Encoding.UTF8.GetBytes(AadText);

    // 应用内嵌密钥（固定常量；随 CLI exe 分发，防随手改用途，不是安全边界）。
    private const string EmbeddedSecret = "panz-cli-local-v1|9f2c7d41b8a6e305c4d19f7a2b6e8c03";

    /// <summary>设备标识读取（测试可覆盖；返回 null = 没有设备标识，走 no-device 退化密钥）。</summary>
    internal static Func<string?>? DeviceIdOverride;

    internal static string? CurrentDeviceId()
    {
        if (DeviceIdOverride is not null)
            return DeviceIdOverride();
        return DeviceIdentity.Current().DeviceId;
    }

    private static byte[] DeriveKey(string? deviceId)
    {
        var input = $"panz-cli-config-v1|{EmbeddedSecret}|{deviceId ?? "no-device"}";
        return SHA256.HashData(Encoding.UTF8.GetBytes(input));
    }

    /// <summary>明文 JSON → 加密信封（单行 JSON + \n）。</summary>
    public static string Encrypt(string plaintext)
    {
        var deviceId = CurrentDeviceId();
        var key = DeriveKey(deviceId);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(key, TagSize))
            aes.Encrypt(nonce, plain, cipher, tag, Aad);

        var blob = new byte[cipher.Length + tag.Length];
        Buffer.BlockCopy(cipher, 0, blob, 0, cipher.Length);
        Buffer.BlockCopy(tag, 0, blob, cipher.Length, tag.Length);

        return $"{{\"v\":{Version},\"nonce\":\"{Convert.ToBase64String(nonce)}\",\"data\":\"{Convert.ToBase64String(blob)}\"}}\n";
    }

    /// <summary>
    /// 读密文文本：加密信封 → 尝试用当前设备 / 静默退化密钥解；不是信封或解不开 → <c>Ok=false</c> + 说明。
    /// 不接受旧的明文 JSON（2026-12-20 起未对外发过码，没做过迁移）。
    /// </summary>
    public static (bool Ok, string? Plaintext, string? Error) Decrypt(string text)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            return (false, null, "不是有效 JSON：" + ex.Message);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, null, "根不是 JSON 对象");

            var root = doc.RootElement;
            if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number
                || !vEl.TryGetInt32(out var v))
                return (false, null, "不是有效的加密配置（缺少 v / nonce / data）");

            if (v != Version)
                return (false, null, $"不认识的加密版本 {v}");

            if (!root.TryGetProperty("nonce", out var nonceEl) || nonceEl.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.String)
                return (false, null, "加密信封缺少 nonce / data");

            byte[] nonce, blob;
            try
            {
                nonce = Convert.FromBase64String(nonceEl.GetString() ?? string.Empty);
                blob = Convert.FromBase64String(dataEl.GetString() ?? string.Empty);
            }
            catch (FormatException)
            {
                return (false, null, "加密信封 base64 损坏");
            }
            if (nonce.Length != NonceSize || blob.Length < TagSize)
                return (false, null, "加密信封长度不对");

            var cipher = new byte[blob.Length - TagSize];
            var tag = new byte[TagSize];
            Buffer.BlockCopy(blob, 0, cipher, 0, cipher.Length);
            Buffer.BlockCopy(blob, cipher.Length, tag, 0, TagSize);

            // 候选密钥：当前设备标识（有的话）→ no-device 退化键
            // （文件在本机设备标识读不到时写成 no-device，之后能读到了也还得解得开）
            var deviceId = CurrentDeviceId();
            var candidates = new List<byte[]>(2) { DeriveKey(deviceId) };
            if (deviceId is not null)
                candidates.Add(DeriveKey(null));

            foreach (var key in candidates)
            {
                var plain = new byte[cipher.Length];
                try
                {
                    using var aes = new AesGcm(key, TagSize);
                    aes.Decrypt(nonce, cipher, tag, plain, Aad);
                    return (true, Encoding.UTF8.GetString(plain), null);
                }
                catch (CryptographicException)
                {
                    // 换下一个候选键
                }
            }

            return (false, null, "校验失败（文件被改过或不属于本机）");
        }
    }
}
