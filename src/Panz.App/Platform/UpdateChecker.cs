using System.Net;
using System.Net.Http;
using System.Text;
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
/// 真要换源，跟着发版走。
/// </para>
/// </remarks>
internal static class UpdateChecker
{
    /// <summary>主源：自己的域名。官网没备案时必然失败，失败后回退 <see cref="FallbackUrl"/>。</summary>
    /// <remarks>
    /// <para>
    /// 备案下来之后往这个地址放一份 <c>latest.json</c>（<c>{"version":"0.2.0","url":"...","notes":"..."}</c>），
    /// <b>客户端一行代码都不用改、也不用重新发版</b>，下一次检查就自动走自己的域名。
    /// 这是双源唯一的目的：把「什么时候切换」交给部署，不交给发版。
    /// </para>
    /// <para>
    /// 清单要 <c>no-cache</c>，页面要长缓存 —— 所以 Panz 站走独立子域名，不跟公司站共用
    /// 一套按路径的缓存规则（2026-11-23 定）。
    /// </para>
    /// </remarks>
    private const string PrimaryUrl = "https://panz.winshir.com/latest.json";

    /// <summary>备源：GitHub 发布页的「最新」跳转。</summary>
    /// <remarks>
    /// <para>
    /// 不用 <c>api.github.com/repos/.../releases/latest</c>。那个接口未认证限速
    /// <b>60 次/小时/IP</b>，共用出口 IP 的几个人一起点就打满了 —— 2026-12-06 实测
    /// <c>rate_limit</c> 返回 <c>remaining: 0</c>，检查更新稳定报「查询太频繁」。
    /// 反正只要一个版本号，取 JSON 是杀鸡用牛刀。
    /// </para>
    /// <para>
    /// 换成这个 HTML 地址：它对最新版本发一个 <c>302</c>，<c>Location</c> 就是
    /// <c>/releases/tag/v0.2.0</c>。不消耗 API 配额，语义和接口的 releases/latest 一样
    /// （跳过 draft 和 prerelease），也就没有「打 tag 之后还要同步一份清单」的维护动作。
    /// </para>
    /// <para>
    /// 已知代价：依赖 GitHub 的 URL 形状。这个形状十年没变过，而且真变了只是这一行要改，
    /// 不会把用户引到错误的地方 —— 解析不出来就报 <c>bad-manifest</c>，不报「已是最新」。
    /// </para>
    /// </remarks>
    private const string FallbackUrl = "https://github.com/winshirhq/panz/releases/latest";

    /// <summary>下载页。两个源都给不出可用地址时用它兜底，让用户自己在发布页选。</summary>
    public const string DownloadPage = "https://github.com/winshirhq/panz/releases/latest";

    /// <summary>响应最多这么大。</summary>
    /// <remarks>
    /// 只有自建清单会走这里，正常就几十字节。256 KB 是给「以后清单里塞点别的」
    /// 留的余量，不是给 GitHub 的 JSON 留的 —— 那条路已经不吃响应体了。
    /// </remarks>
    private const int MaxBodyBytes = 256 * 1024;

    /// <summary>说明文字回给页面的上限。</summary>
    /// <remarks>
    /// 它会进 <c>setHint</c> 那一行提示，不设限等于让远端决定界面长度。自建清单里的
    /// <c>notes</c> 本来就该是短句，120 字是给「以后想多写一点」留的余量。
    /// GitHub 的 <c>body</c> 不当 notes 用，见 <see cref="TryFallbackAsync"/>。
    /// </remarks>
    private const int MaxNotesChars = 120;

    /// <summary>
    /// 主源的连接超时要短。
    /// </summary>
    /// <remarks>
    /// 未备案的域名不是「快速拒绝」，而是**连接一直挂着**（实测直连无响应，不是 RST）。
    /// 用默认那套 6 秒连接 + 10 秒总超时，用户每次点检查都要先干等 10 秒才回退到 GitHub。
    /// 主源只有一个小 JSON，2 秒连接不上就说明这条链路不通，足够判断。
    /// </remarks>
    private static readonly HttpClient PrimaryHttp = CreateHttp(2, 4, github: false);

    /// <summary>备源用宽松一些的超时：GitHub 的响应本身比自建清单大。</summary>
    private static readonly HttpClient FallbackHttp = CreateHttp(6, 10, github: true);

    /// <summary>
    /// 本次进程内已经确认主源不通，别再等。
    /// </summary>
    /// <remarks>
    /// 不持久化是刻意的：用户点「检查更新」的频率很低，重启一次程序重新试主源的成本可以忽略，
    /// 而把运行状态写进 <c>settings.json</c> 会把「界面偏好」和「网络健康」两种东西混在一起。
    /// 副作用是官网刚上线后，已经开着的窗口要重启一次才会走主源 —— 下次检查就恢复了。
    /// </remarks>
    private static bool _primaryUnavailable;

    /// <summary>主源上一次失败的原因，拼进备源失败的 error 里供排查。</summary>
    /// <remarks>
    /// 界面上两个源失败都显示同一句「连不上」，用户看到的是结论，排查需要的是原因。
    /// 这十几个字只进日志，不进界面 —— 前端 <c>offline</c> 分支用的是固定文案。
    /// </remarks>
    private static string? _primaryError;

    private static HttpClient CreateHttp(int connectSeconds, int totalSeconds, bool github)
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(connectSeconds),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            // 备源要自己读 302 的 Location，不能让 handler 把跳转吃掉 ——
            // 跟到 /releases/tag/v0.2.0 只会白下一整页 HTML。
            AllowAutoRedirect = !github,
        })
        {
            Timeout = TimeSpan.FromSeconds(totalSeconds),
        };

        if (github)
        {
            // GitHub 会 403 掉没有 UA 的请求，缺了它会把「被拒绝」当成「离线」报给用户。
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Panz-UpdateCheck");
        }

        return client;
    }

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
    /// 先问自己的域名，不通再问 GitHub。
    /// </summary>
    /// <remarks>
    /// 所有失败都收敛成 <c>offline</c> / <c>bad-manifest</c> 两种状态回给页面，不抛异常 ——
    /// 「检查更新」失败不该让程序有任何反应，只该在界面上说一句。
    /// </remarks>
    public static async Task<Result> CheckAsync(CancellationToken ct)
    {
        if (!_primaryUnavailable)
        {
            var fromPrimary = await TryPrimaryAsync(ct).ConfigureAwait(false);
            if (fromPrimary is { } hit)
                return hit;

            // 走不到这里说明主源这条链路整体不可用（连不上 / 404 / 清单坏了）。
            // 三种情况都该回退：清单写坏了更不能拿它当「没有新版本」。
            _primaryUnavailable = true;
        }

        return await TryFallbackAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 主源。返回 <c>null</c> 表示「这个源没用，去问下一个」，而不是「没有新版本」。
    /// </summary>
    private static async Task<Result?> TryPrimaryAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await PrimaryHttp.GetAsync(PrimaryUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _primaryError = $"HTTP {(int)resp.StatusCode}";
                return null;
            }

            var bytes = await ReadBodyAsync(resp, ct).ConfigureAwait(false);
            if (bytes is null)
            {
                _primaryError = "响应过大";
                return null;
            }

            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;

            var latestText = root.TryGetProperty("version", out var vEl) ? vEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(latestText))
            {
                _primaryError = "清单里没有 version";
                return null;
            }

            var parsed = Compare(latestText, out var state);
            if (parsed is null)
            {
                _primaryError = "版本号格式不对";
                return null;
            }

            var downloadUrl = root.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(downloadUrl) && IsTrustedUrl(downloadUrl))
                LastDownloadUrl = downloadUrl!;
            else
                LastDownloadUrl = DownloadPage;

            var notes = root.TryGetProperty("notes", out var nEl) ? nEl.GetString() : null;
            notes = CleanNotes(notes);

            return new Result(state!, CurrentVersion, parsed, ClipNotes(notes));
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException or IOException)
        {
            // 超时、DNS 挂了、返回了一页 HTML 而不是 JSON —— 全都在这一条里回退。
            _primaryError = ex is JsonException
                ? "清单格式不对"
                : $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    /// <summary>备源。这里的失败要如实回给用户，因为没有下一个源了。</summary>
    private static async Task<Result> TryFallbackAsync(CancellationToken ct)
    {
        try
        {
            // 只要响应头，那一页 HTML 一个字都不读。
            using var resp = await FallbackHttp
                .GetAsync(FallbackUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (!IsRedirect(resp.StatusCode))
            {
                // 404 是还没发过版；403 现在只剩「被 GitHub 当成爬虫」这一种可能，
                // 不是限速了 —— 配额那条路已经不走。
                var why = (int)resp.StatusCode switch
                {
                    404 => "还没有发布过版本",
                    403 => "被 GitHub 拒绝",
                    _ => $"服务器返回 {(int)resp.StatusCode}",
                };
                return new Result("offline", CurrentVersion, Error: Detail(why));
            }

            var page = ResolveReleasePage(resp);
            if (page is null)
                return new Result("bad-manifest", CurrentVersion, Error: Detail("跳转地址不是发布页"));

            var tag = page.Segments[^1].Trim('/');
            if (tag.Length == 0)
                return new Result("bad-manifest", CurrentVersion, Error: Detail("跳转地址里没有 tag"));

            var parsed = Compare(StripTagPrefix(tag), out var state);
            if (parsed is null)
                return new Result("bad-manifest", CurrentVersion, Error: Detail("版本号格式不对"));

            // 发布页就是「打开下载页」该去的地方：两个产物和 SHA256SUMS 都在上面。
            LastDownloadUrl = page.ToString();

            // 不传 notes。GitHub 上的说明是整段发布说明（两个产物的区别、安装路径、
            // 未签名提示），没有一句是「这次改了什么」，塞进「关于」弹窗那一行只会
            // 把界面撑成四行。想看内容点「打开下载页」就能看到全文 —— 那才是它该在的地方。
            return new Result(state!, CurrentVersion, parsed);
        }
        catch (OperationCanceledException)
        {
            return new Result("offline", CurrentVersion, Error: Detail("超时"));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            // DNS 污染、连接被重置都会走到这里。
            return new Result("offline", CurrentVersion,
                Error: Detail(ex is JsonException ? "响应格式不对" : $"{ex.GetType().Name}: {ex.Message}"));
        }
    }

    /// <summary>301 / 302 / 303 / 307 / 308 都算跳转。</summary>
    private static bool IsRedirect(HttpStatusCode code) => (int)code is 301 or 302 or 303 or 307 or 308;

    /// <summary>
    /// 把 302 的 <c>Location</c> 解析成发布页地址，并校验它确实落在本项目的发布页上。
    /// </summary>
    /// <remarks>
    /// 这个地址来自响应头，可能被中间人改。域名必须是 github.com，路径必须是
    /// <c>/winshirhq/panz/releases/tag/&lt;tag&gt;</c>。不满足就丢弃 —— 宁可报
    /// 「解析不出来」，也不能把用户带到别处去。
    /// </remarks>
    private static Uri? ResolveReleasePage(HttpResponseMessage resp)
    {
        var location = resp.Headers.Location;
        if (location is null)
            return null;

        var target = location.IsAbsoluteUri ? location : new Uri(new Uri(FallbackUrl), location);

        return target.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
               target.AbsolutePath.StartsWith("/winshirhq/panz/releases/tag/", StringComparison.OrdinalIgnoreCase)
            ? target
            : null;
    }

    /// <summary>
    /// 把两个源的失败原因拼起来。
    /// </summary>
    /// <remarks>
    /// 只进日志、不进界面。分开记是因为「主源不通」和「备源不通」是两种完全不同的问题：
    /// 前者在备案完成前是预期内的，后者说明 GitHub 也走不通，得看代理或网络。
    /// 写成一句笼统的「连不上」等于每次都要重新猜一遍。
    /// </remarks>
    private static string Detail(string fallbackReason) =>
        _primaryError is null ? fallbackReason : $"主源 {_primaryError}；备源 {fallbackReason}";

    /// <summary>读响应体，超过上限返回 <c>null</c>。</summary>
    /// <remarks>
    /// 先看 ContentLength 再读内容 —— 不信任远端给的声明长度，读完还要再量一次。
    /// </remarks>
    private static async Task<byte[]?> ReadBodyAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength > MaxBodyBytes)
            return null;

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return bytes.Length > MaxBodyBytes ? null : bytes;
    }

    /// <summary>
    /// 比较版本，成功时返回清单里的版本号文本并给出状态；解析不出来返回 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// 版本号解析不出来就当作坏数据：既有可能是 tag 手滑，也有可能是格式太新。
    /// 认不出来的东西一律不报告「有新版本」，免得把用户引到一个不明地址。
    /// 两个源的这段判断必须一致，所以抽在这里。
    /// </remarks>
    private static string? Compare(string latestText, out string? state)
    {
        state = null;
        if (!TryParseVersion(latestText, out var latest) || !TryParseVersion(CurrentVersion, out var current))
            return null;

        state = latest > current ? "newer" : "ok";
        return latestText.Trim();
    }

    /// <summary>去掉 tag 的 <c>v</c> 前缀。<c>v0.1.0</c> → <c>0.1.0</c>。</summary>
    private static string StripTagPrefix(string tag)
    {
        var t = tag.Trim();
        return t.Length > 1 && (t[0] is 'v' or 'V') && char.IsDigit(t[1]) ? t[1..] : t;
    }

    /// <summary>把说明压成一行纯文本并截断，空白结果归成 <c>null</c>。</summary>
    private static string? ClipNotes(string? notes) =>
        notes is { Length: > MaxNotesChars } ? notes[..MaxNotesChars] + "…" : notes;

    /// <summary>
    /// 把说明压成一行纯文本并截断，空白结果归成 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// 只有自建清单的 <c>notes</c> 走这里。清单是人手写的，偶尔会带换行或 markdown，
    /// 压一遍保证它不会把提示行撑开。
    /// </remarks>
    private static string? CleanNotes(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        var sb = new StringBuilder(body.Length);
        var pendingSpace = false;
        foreach (var ch in body)
        {
            if (ch is '\r' or '\n' or '#' or '*' or '`' or '>' or '|' || char.IsWhiteSpace(ch))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(ch);
        }

        var text = sb.ToString().Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>只允许 https，且必须落在自己的域名或 GitHub 上。</summary>
    /// <remarks>
    /// 下载地址来自远端响应，理论上可以被改。即便被改，也不允许它把用户带到任意地址去 ——
    /// 白名单让最坏情况止于自己的域名和 GitHub。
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
    /// 「修订号」在 SemVer 里是构建元数据，不进版本号。本地手工构建的
    /// <c>0.0.0-latest</c> 也读成 <c>0.0.0</c>，于是检查更新会正确提示有新版本。
    /// </para>
    /// </remarks>
    private static string ReadAssemblyVersion()
    {
        var v = typeof(UpdateChecker).Assembly.GetName().Version;
        return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }
}
