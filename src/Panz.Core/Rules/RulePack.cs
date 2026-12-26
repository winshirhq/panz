using System.Security.Cryptography;

namespace Panz.Core;

/// <summary>
/// 文件落盘的唯一写法：同目录临时文件 → 换名覆盖。
///
/// 为什么不在各调用点各写一遍 <c>File.WriteAllBytes</c>：
///   · 直接覆盖写到一半失败，原文件就成了半截 JSON / 半截 exe；
///   · 同目录换名是原子的（Windows 上 <c>MoveFileEx</c> 同卷替换），失败时删临时文件，
///     现有文件一个字节都不动。
///
/// 可选 <paramref name="expectedSha256"/>：先校验再写，不一致直接返回错误、不落盘。
/// 这里只做通用文件操作，**不做授权判断**（授权在闭源 CLI / 客户端外层）。
/// </summary>
public static class FileReplace
{
    /// <summary>
    /// 把 <paramref name="bytes"/> 原子写到 <paramref name="targetPath"/>。
    /// 返回 <c>null</c> 表示成功，否则是给用户看的错误消息。不抛异常。
    /// </summary>
    public static string? Write(string targetPath, byte[] bytes, string? expectedSha256 = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return "目标路径为空。";

        if (expectedSha256 is not null)
        {
            var actual = RulePack.Sha256Hex(bytes);
            if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                return $"sha256 不匹配：期望 {expectedSha256}，实际 {actual}，未写入。";
        }

        var tmp = targetPath + ".tmp-" + Environment.ProcessId;
        try
        {
            var dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, targetPath, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理失败不盖住真实错误 */ }
            return $"写入失败（{targetPath}）：{ex.Message}";
        }
    }
}

/// <summary>规则清单里的一份文件（口径见 <c>server/docs/API.md</c> §10）。</summary>
public sealed record RulePackFile(string Name, string Sha256, string Url);

/// <summary>规则库清单。字段口径：version / pkg / v / minClient / files[]。</summary>
public sealed record RulePackManifest(
    string Version,
    string Pkg,
    int V,
    string MinClient,
    IReadOnlyList<RulePackFile> Files);

/// <summary>
/// 规则包装载能力：清单解析、下载、sha256 校验、原子替换
/// <c>&lt;数据根&gt;\rules\fingerprints.json</c>（条目 + aliases + appCategoryRules 同一份；2026-12-26 起原 <c>rule-tables.json</c> 已并入）。
///
/// **授权判断不在这里**：本类不读激活码、不含任何密钥、不持设备标识。一期由闭源
/// <c>panzcli rules update</c> 在外层做「本地规范化 → 服务端清单 / 到期 / 激活登记 / 设备校验」
/// 判断后再调用这里；二期由客户端外层做同一件事。规则包不加密（见 ADR/需求 §3）。
/// </summary>
public static class RulePack
{
    /// <summary>单个规则文件的下载上限。规则表 / 指纹库实际只有几百 KB ~ 几 MB。</summary>
    public const int MaxFileBytes = 32 * 1024 * 1024;

    /// <summary>允许写进 <c>rules\</c> 的文件名白名单。清单里冒出来的其它名字一律拒绝 ——
    /// 不能让它把文件写到 rules 目录以外，也不该随手增删客户端不认识的文件。</summary>
    public static readonly IReadOnlyList<string> InstallableNames = ["fingerprints.json"];

    /// <summary>小写十六进制 sha256。</summary>
    public static string Sha256Hex(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// 解析清单 JSON。成功返回 <c>null</c> 并给出 <paramref name="manifest"/>；
    /// 失败返回错误说明（不抛异常 —— 远端写坏的清单一律当数据问题报出来）。
    /// </summary>
    public static string? TryParseManifest(string json, out RulePackManifest? manifest)
    {
        manifest = null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
                return "清单不是 JSON 对象";

            string? version = Str(root, "version");
            string? pkg = Str(root, "pkg");
            string? minClient = Str(root, "minClient");
            if (string.IsNullOrWhiteSpace(version)) return "清单缺 version";
            if (string.IsNullOrWhiteSpace(pkg)) return "清单缺 pkg";
            if (string.IsNullOrWhiteSpace(minClient)) return "清单缺 minClient";

            if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != System.Text.Json.JsonValueKind.Number
                || !vEl.TryGetInt32(out var v) || v < 0)
                return "清单 v 不是非负整数";

            if (!root.TryGetProperty("files", out var filesEl) || filesEl.ValueKind != System.Text.Json.JsonValueKind.Array)
                return "清单缺 files 数组";

            var files = new List<RulePackFile>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in filesEl.EnumerateArray())
            {
                var name = Str(item, "name");
                var sha = Str(item, "sha256");
                var url = Str(item, "url");
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(sha) || string.IsNullOrWhiteSpace(url))
                    return "清单 files[] 条目缺 name / sha256 / url";
                if (sha.Length != 64 || !IsLowerHex(sha))
                    return $"清单 files[{name}] 的 sha256 不是 64 位小写十六进制";
                if (!seen.Add(name))
                    return $"清单 files[] 重复的文件名：{name}";
                files.Add(new RulePackFile(name, sha, url));
            }

            if (files.Count == 0)
                return "清单 files 为空";

            manifest = new RulePackManifest(version, pkg, v, minClient, files);
            return null;
        }
        catch (System.Text.Json.JsonException ex)
        {
            return "清单不是合法 JSON：" + ex.Message;
        }
    }

    private static string? Str(System.Text.Json.JsonElement obj, string key)
        => obj.ValueKind == System.Text.Json.JsonValueKind.Object
           && obj.TryGetProperty(key, out var el) && el.ValueKind == System.Text.Json.JsonValueKind.String
            ? el.GetString()
            : null;

    private static bool IsLowerHex(string s)
    {
        foreach (var c in s)
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return false;
        return true;
    }

    /// <summary>
    /// 下载一个文件到内存（超过 <see cref="MaxFileBytes"/> 直接拒绝）。
    /// 返回 <c>(bytes, null)</c> 或 <c>(null, 错误说明)</c> —— 不抛。
    /// </summary>
    public static async Task<(byte[]? Bytes, string? Error)> DownloadAsync(
        HttpClient http, string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return (null, $"规则包地址不是 http(s)：{url}");

        try
        {
            using var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (null, $"下载规则包失败：HTTP {(int)resp.StatusCode}");

            if (resp.Content.Headers.ContentLength is > MaxFileBytes)
                return (null, "规则包超过大小上限（" + MaxFileBytes + " 字节）");

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length > MaxFileBytes)
                return (null, "规则包超过大小上限（" + MaxFileBytes + " 字节）");
            return (bytes, null);
        }
        catch (OperationCanceledException)
        {
            return (null, "下载规则包超时");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return (null, "下载规则包失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 校验 sha256 并原子写入 <paramref name="rulesDir"/>（通常是 <c>AppPaths.RulesDir</c>）。
    ///
    /// 步骤：全部条目先过白名单与哈希（任何一条不对，一个文件都不动）→ 写临时文件 →
    /// 旧的先挪成 <c>.bak</c> → 临时文件换名到位 → 成功才删备份；中途失败按备份还原。
    /// 返回 <c>null</c> 表示成功，否则是错误说明。
    /// </summary>
    public static string? Install(string rulesDir, IReadOnlyList<(RulePackFile File, byte[] Bytes)> items)
    {
        if (items.Count == 0)
            return "没有要安装的规则文件。";

        // 1) 先校验：名字白名单 + 哈希 + 要有内容
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, bytes) in items)
        {
            if (!InstallableNames.Contains(file.Name, StringComparer.OrdinalIgnoreCase))
                return $"规则包文件名不在白名单里：{file.Name}";
            if (!seen.Add(file.Name))
                return $"规则包重复文件：{file.Name}";
            if (bytes.Length == 0)
                return $"规则包文件为空：{file.Name}";
            var actual = Sha256Hex(bytes);
            if (!string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
                return $"规则包 sha256 校验失败：{file.Name}（期望 {file.Sha256}，实际 {actual}）";
        }

        // 2) 写临时文件（都在目标目录里，换名才是同卷原子操作）
        var staged = new List<(string Temp, string Target, string Bak)>();
        try
        {
            Directory.CreateDirectory(rulesDir);
            foreach (var (file, bytes) in items)
            {
                var target = Path.Combine(rulesDir, file.Name);
                var temp = target + ".new-" + Environment.ProcessId;
                File.WriteAllBytes(temp, bytes);
                staged.Add((temp, target, target + ".bak-" + Environment.ProcessId));
            }

            // 3) 旧的挪成备份（单独兜错：第 2 个被占用时第 1 个已经挪走了，
            //    不把备份移回原位的话它就从 rules\ 消失、只剩一个 .bak-<pid>）
            var backedUp = new List<(string Target, string Bak)>();
            try
            {
                foreach (var (_, target, bak) in staged)
                {
                    if (File.Exists(target))
                    {
                        File.Move(target, bak, overwrite: true);
                        backedUp.Add((target, bak));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                foreach (var (target, bak) in backedUp)
                {
                    try
                    {
                        if (File.Exists(bak)) File.Move(bak, target, overwrite: true);
                    }
                    catch { /* 尽力而为 */ }
                }
                return $"备份规则文件失败：{ex.Message}";
            }

            // 4) 新文件到位
            var moved = new List<string>();
            try
            {
                foreach (var (temp, target, _) in staged)
                {
                    File.Move(temp, target, overwrite: true);
                    moved.Add(target);
                }
            }
            catch (Exception ex)
            {
                // 还原已经换上去的
                foreach (var target in moved)
                {
                    try { File.Delete(target); } catch { /* 尽力而为 */ }
                }
                foreach (var (_, target, bak) in staged)
                {
                    try
                    {
                        if (File.Exists(bak)) File.Move(bak, target, overwrite: true);
                    }
                    catch { /* 尽力而为 */ }
                }
                return $"写入规则文件失败：{ex.Message}";
            }

            foreach (var (_, _, bak) in staged)
            {
                try { if (File.Exists(bak)) File.Delete(bak); } catch { /* 删不掉只是留一个 .bak */ }
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var (temp, _, _) in staged)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 忽略 */ }
            }
            return $"写入规则文件失败：{ex.Message}";
        }
        finally
        {
            foreach (var (temp, _, _) in staged)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 忽略 */ }
            }
        }
    }
}
