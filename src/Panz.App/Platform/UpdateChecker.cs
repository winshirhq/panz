using System.Net.Http;
using System.Text.Json;

namespace Panz.App.Platform;

/// <summary>「关于 → 检查更新」。</summary>
/// <remarks>
/// <para>
/// 只做「查一下有没有新版」，不下载、不安装。原因见 2026-11-16 的决策：安装包还没签名，
/// 静默下载并运行一个未签名的 exe 是杀软和用户的正当警戒对象；等签名下来再谈自动安装。
/// </para>
/// <para>
/// 地址写死在代码里，不是配置项。用户改不了，也就不存在被改配置劫持成任意 URL 的问题；
/// 真要换域名，跟着发版走。
/// </para>
/// </remarks>
internal static class UpdateChecker
{
    /// <summary>版本清单。<b>官网还没上线，这个地址现在必然失败 —— 这是刻意的。</b></summary>
    /// <remarks>
    /// <para>
    /// 等 <c>latest.json</c> 放上去，客户端一行不用改、也不用重新发版：检查更新立刻可用。
    /// 在那之前用户点检查只会看到「连不上更新服务器」，不会看到任何假数据。
    /// </para>
    /// <para>
    /// Panz 站走独立子域名，不是 <c>winshir.com/panz/</c>（2026-11-23 定）：清单要 <c>no-cache</c>、
    /// 页面要长缓存，两套策略各自落在自己的域名下，不跟公司站共用一套按路径的缓存规则。
    /// </para>
    /// <para>
    /// <b>地址随 exe 发布即锁死</b> —— 老客户端里的地址改不了。真要换域名只能发新版，
    /// 并在旧地址上留一份等价清单兜底。
    /// </para>
    /// </remarks>
    private const string LatestUrl = "https://panz.winshir.com/latest.json";

    /// <summary>下载页。清单里没给 <c>url</c> 时用它兜底。</summary>
    public const string DownloadPage = "https://panz.winshir.com/";

    /// <summary>清单最多这么大。一个版本号 + 几行说明，64 KB 已经宽得离谱。</summary>
    private const int MaxBodyBytes = 64 * 1024;

    /// <summary>说明文字回给页面的上限 —— 它会进 DOM，不设限等于让远端决定界面长度。</summary>
    private const int MaxNotesChars = 400;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(6),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    /// <summary>本程序版本，形如 <c>0.1.0</c>。来自 csproj 的 <c>&lt;Version&gt;</c>。</summary>
    public static string CurrentVersion { get; } = ReadAssemblyVersion();

    /// <summary>上一次成功检查到的下载地址。前端只发「打开」指令，URL 不从页面来。</summary>
    public static string LastDownloadUrl { get; private set; } = DownloadPage;

    /// <summary>检查结果。<see cref="State"/> 是给前端判分支用的，别让页面去猜。</summary>
    /// <param name="State">ok / newer / offline / bad-manifest</param>
    internal readonly record struct Result(
        string State,
        string Current,
        string? Latest = null,
        string? Notes = null,
        string? Error = null)
    {
        internal bool HasUpdate => State == "newer";
    }

    /// <summary>
    /// 拉一次清单并比较版本。
    /// </summary>
    /// <remarks>
    /// 所有失败都收敛成 <c>offline</c> / <c>bad-manifest</c> 两种状态回给页面，不抛异常 ——
    /// 「检查更新」失败不该让程序有任何反应，只该在界面上说一句。
    /// </remarks>
    public static async Task<Result> CheckAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(LatestUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new Result("offline", CurrentVersion, Error: $"服务器返回 {(int)resp.StatusCode}");

            // 长度先挡一道，再读内容 —— 不信任远端给的 ContentLength。
            if (resp.Content.Headers.ContentLength > MaxBodyBytes)
                return new Result("bad-manifest", CurrentVersion, Error: "清单过大");

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length > MaxBodyBytes)
                return new Result("bad-manifest", CurrentVersion, Error: "清单过大");

            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;

            var latestText = root.TryGetProperty("version", out var vEl) ? vEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(latestText))
                return new Result("bad-manifest", CurrentVersion, Error: "清单里没有 version");

            var downloadUrl = root.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(downloadUrl) && IsTrustedUrl(downloadUrl))
                LastDownloadUrl = downloadUrl!;
            else
                LastDownloadUrl = DownloadPage;

            var notes = root.TryGetProperty("notes", out var nEl) ? nEl.GetString() : null;
            if (notes is { Length: > MaxNotesChars })
                notes = notes[..MaxNotesChars] + "…";

            // 版本号解析不出来就当作坏清单：既有可能是别人填错了，也有可能是这份清单太新，
            // 认不出来的东西一律不报告「有新版本」，免得把用户引到一个不明地址。
            if (!TryParseVersion(latestText, out var latest) || !TryParseVersion(CurrentVersion, out var current))
                return new Result("bad-manifest", CurrentVersion, Error: "版本号格式不对");

            return latest > current
                ? new Result("newer", CurrentVersion, latestText!.Trim(), notes)
                : new Result("ok", CurrentVersion, latestText!.Trim(), notes);
        }
        catch (OperationCanceledException)
        {
            return new Result("offline", CurrentVersion, Error: "超时");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            // 官网没上线时走的就是这条：DNS 或 404。不写日志 —— 用户主动点的检查，
            // 结果已经在界面上写着，再往日志里压一条只是噪音。
            return new Result("offline", CurrentVersion, Error: ex is JsonException ? "清单格式不对" : ex.Message);
        }
    }

    /// <summary>只允许 https，且必须落在自己的域名或 GitHub 上。</summary>
    /// <remarks>
    /// 清单是远端内容，理论上可以被改。即便被改，也不允许它把用户带到任意地址去 ——
    /// 白名单让「投毒一份 latest.json」最多只能指向这两个地方。
    /// </remarks>
    private static bool IsTrustedUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Equals("winshir.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".winshir.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>把 <c>0.1.0</c> / <c>0.10.2</c> 解析成可比较的版本。允许 1~3 段。</summary>
    private static bool TryParseVersion(string text, out Version version)
    {
        version = new Version(0, 0);
        var parts = text.Trim().Split('.');
        if (parts.Length is < 1 or > 3) return false;

        var nums = new int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out nums[i]) || nums[i] < 0) return false;
        }
        version = new Version(nums[0], nums[1], nums[2]);
        return true;
    }

    /// <summary>
    /// 从程序集元数据读版本，<c>0.1.0.0</c> 输出成 <c>0.1.0</c>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 不用 <c>AssemblyInformationalVersionAttribute</c>：AOT 裁枝之后自定义特性保不保留
    /// 要看链接器心情，而 <c>AssemblyName.Version</c> 是程序集身份的一部分，一定在。
    /// </para>
    /// <para>
    /// <c>Version.ToString()</c> 会原样吐四段（<c>0.1.0.0</c>），这里固定取前三段 ——
    /// 「修订号」在 SemVer 里是构建元数据，不进版本号。csproj 里写 <c>0.1.0</c>，
    /// 界面上就得是 <c>0.1.0</c>，不能多一个 <c>.0</c>。
    /// </para>
    /// </remarks>
    private static string ReadAssemblyVersion()
    {
        var v = typeof(UpdateChecker).Assembly.GetName().Version;
        return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }
}
