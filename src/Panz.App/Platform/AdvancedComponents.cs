using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Panz.Core;
using Panz.Core.Diagnostics;
using Panz.App.WebView;

namespace Panz.App.Platform;

/// <summary>
/// 设置里的「高级组件」区块（`panzcli.exe`）：检测 / 下载更新 / 激活 / 取消激活 / 到期日。
///
/// 边界（需求 2026-12-16-pro-cli §2）：
///   · 安装位置 <c>&lt;数据根&gt;\cli\panzcli.exe</c>，**不写 PATH、不提权**（本进程 asInvoker，
///     下载写数据根也是用户目录，不需要 UAC）；
///   · 更新流程：读公开 <c>https://panz.winshir.com/pro.json</c> → 下载 <c>url</c>（只允许
///     <c>https://panz.winshir.com/</c> 或 <c>https://download.winshir.com/</c>）→ sha256 校验 → 原子替换；
///     校验不过、下载失败、写失败都**不动现有文件**（走 <see cref="FileReplace.Write"/>）；
///   · 激活 / 取消激活 / 状态都调 <c>panzcli</c> 子进程（联网在 CLI 里做，失败原因原样给页面），
///     传输参数用 <c>--data-dir &lt;本客户端的数据根&gt;</c>，保证两边读写同一份 <c>cli.json</c> / 规则库；
///     激活码原样交给 CLI：规范化、认码、到期、设备绑定都在 CLI / 服务端做（短码无本地签名）；
///   · 到期口径：<c>today &gt; 到期日</c>（北京时间）才算过期，到期日当天仍有效；过期后
///     <c>status --json</c> 的 <c>license.expired=true</c> 且 <c>trial=true</c>（查询回试用档、规则更新停止），
///     界面显示「已过期」；判定与限幅全在 CLI；
///   · 这里**不复制** CLI 的激活码规范化 / 授权逻辑，不持有任何密钥，也不持有设备标识。
///
/// ⚠️ 这一类里的 await **不要**加 <c>ConfigureAwait(false)</c>：续体一旦掉到线程池，
/// 随后的 <c>host.ExecuteScriptAsync</c> 会抛 <c>COMException 0x802A000C</c>
/// （窗口消息循环靠 <c>UiSynchronizationContext</c> 回 UI 线程，实测踩过）。
/// </summary>
internal static class AdvancedComponents
{
    private const string Tag = "advanced";

    /// <summary>CLI 更新清单（公开官网静态站 <c>https://panz.winshir.com</c>；2026-12-19 迁到静态站，不在 CDN）。</summary>
    private const string ProJsonUrl = "https://panz.winshir.com/pro.json";

    /// <summary>pro.json 的 <c>url</c> 与 exe 下载允许的两个主机：静态站 <c>panz.winshir.com</c>、
    /// OSS+CDN <c>download.winshir.com</c>（需求 2026-12-19-download-cdn；不做子域通配）。</summary>
    private const string StaticHost = "panz.winshir.com";
    private const string DownloadHost = "download.winshir.com";

    /// <summary>单个可执行文件的下载上限。</summary>
    private const int MaxDownloadBytes = 128 * 1024 * 1024;

    private const int MaxCodeLength = 128;
    private const int CliTimeoutSeconds = 25;

    public static string CliPath => Path.Combine(AppPaths.Root, "cli", "panzcli.exe");

    private sealed class State
    {
        public bool Installed;
        public string? Version;
        public string? Latest;
        public string? MinClient;
        public bool UpdateAvailable;
        public bool ClientTooOld;
        public string ClientVersion = UpdateChecker.CurrentVersion;
        public string? LicenseExpiresAt;
        /// <summary>已过期（到期判定唯一口径 <c>today &gt; 到期日</c>，北京时间；到期日当天仍有效，次日 0 点起过期）。
        /// 过期后查询回试用档、规则更新停止；本地许可仍保留（仍可取消激活 / 填新码重新激活）。</summary>
        public bool LicenseExpired;
        /// <summary><c>panzcli status --json</c> 的 trial：未激活 / 本地许可无效 / 已过期都为 true。
        /// </summary>
        public bool Trial = true;
        public string RulesSource = "builtin";
        public int RulesV = 1;
        public string? Message;
        public string MessageKind = "";
    }

    private sealed record ProInfo(string Version, string Url, string Sha256, string MinClient);

    // ---------------- 页面入口 ----------------

    public static async Task HandleAsync(WebViewHost host, JsonObject msg)
    {
        var op = msg["op"]?.GetValue<string>() ?? "state";
        switch (op)
        {
            case "state":
                await HandleStateAsync(host);
                break;
            case "update":
                await HandleUpdateAsync(host);
                break;
            case "activate":
                await HandleActivateAsync(host, msg["code"]?.GetValue<string>());
                break;
            case "deactivate":
                await HandleDeactivateAsync(host);
                break;
            default:
                ErrorLog.Note(Tag, $"未知 op：{op}");
                break;
        }
    }

    private static async Task HandleStateAsync(WebViewHost host)
    {
        try
        {
            // 先把本地状态推给页面（不依赖网络）；再读 pro.json 补充「有没有新版」
            var local = await BuildLocalStateAsync(null, "");
            await PushAsync(host, local);

            var (pro, proError) = await FetchProAsync();
            if (pro is not null)
            {
                ApplyPro(local, pro);
                await PushAsync(host, local);
            }
            else
            {
                ErrorLog.Note(Tag, "pro.json 读取失败（设置页不报错）：" + proError);
            }
        }
        catch (Exception ex)
        {
            ErrorLog.Report(Tag + "-state", ex);
        }
    }

    private static async Task HandleUpdateAsync(WebViewHost host)
    {
        State s;
        try
        {
            s = await BuildLocalStateAsync(null, "");
            var (pro, proError) = await FetchProAsync();
            if (pro is null)
            {
                s.Message = "读不到更新清单（pro.json）：" + proError;
                s.MessageKind = "err";
                await PushAsync(host, s);
                return;
            }

            ApplyPro(s, pro);
            if (s.Installed && !s.UpdateAvailable)
            {
                s.Message = "已是最新版本（" + (s.Version ?? "?") + "）。";
                s.MessageKind = "ok";
                await PushAsync(host, s);
                return;
            }

            var bytes = await DownloadBytesAsync(pro.Url);
            if (bytes.Error is not null)
            {
                s.Message = bytes.Error;
                s.MessageKind = "err";
                await PushAsync(host, s);
                return;
            }

            var data = bytes.Bytes!;
            if (data.Length < 2 || data[0] != (byte)'M' || data[1] != (byte)'Z')
            {
                s.Message = "下载内容不是 Windows 可执行文件（缺 MZ 头），未写入。";
                s.MessageKind = "err";
                await PushAsync(host, s);
                return;
            }

            // FileReplace 自带 sha256 校验 + 同目录临时文件换名；失败现有 exe 不动
            var writeError = FileReplace.Write(CliPath, data, pro.Sha256);
            if (writeError is not null)
            {
                s.Message = "写入 panzcli.exe 失败：" + writeError;
                s.MessageKind = "err";
                ErrorLog.Note(Tag, "update write failed: " + writeError);
                await PushAsync(host, s);
                return;
            }

            ErrorLog.Note(Tag, $"panzcli 已更新/安装：{CliPath} v{pro.Version}");
            var refreshed = await BuildLocalStateAsync("已安装 panzcli " + pro.Version + "。", "ok")
                ;
            ApplyPro(refreshed, pro);
            await PushAsync(host, refreshed);
        }
        catch (Exception ex)
        {
            ErrorLog.Report(Tag + "-update", ex);
        }
    }

    private static async Task HandleActivateAsync(WebViewHost host, string? rawCode)
    {
        State s;
        try
        {
            s = await BuildLocalStateAsync(null, "");
            if (!s.Installed)
            {
                s.Message = "还没安装高级组件，先点下载。";
                s.MessageKind = "err";
                await PushAsync(host, s);
                return;
            }

            var code = (rawCode ?? string.Empty).Trim();
            if (code.Length == 0 || code.Length > MaxCodeLength
                || code.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                s.Message = "请填写有效的激活码（不能为空、不能含空白字符）。";
                s.MessageKind = "err";
                await PushAsync(host, s);
                return;
            }

            var (exit, stdout, stderr) = await RunCliAsync(["activate", code]);
            var text = (stderr.Trim().Length > 0 ? stderr : stdout).Trim();
            s = await BuildLocalStateAsync(null, "");
            s.Message = exit == 0
                ? (s.LicenseExpiresAt is null ? "激活成功。" : "激活成功：到期日 " + s.LicenseExpiresAt)
                : (text.Length > 0 ? text : "激活失败（退出码 " + exit + "）");
            s.MessageKind = exit == 0 ? "ok" : "err";
            ErrorLog.Note(Tag, "activate exit=" + exit);
            await PushAsync(host, s);
        }
        catch (Exception ex)
        {
            ErrorLog.Report(Tag + "-activate", ex);
        }
    }

    private static async Task HandleDeactivateAsync(WebViewHost host)
    {
        State s;
        try
        {
            s = await BuildLocalStateAsync(null, "");
            if (!s.Installed)
            {
                s.Message = "还未安装高级组件。";
                s.MessageKind = "err";
                await PushAsync(host, s);
                return;
            }

            var (exit, stdout, stderr) = await RunCliAsync(["deactivate"]);
            var text = (stderr.Trim().Length > 0 ? stderr : stdout).Trim();
            var message = exit != 0
                ? (text.Length > 0 ? text : "取消激活失败（退出码 " + exit + "）")
                : (text.Length > 0 ? text : "已取消激活。");
            s = await BuildLocalStateAsync(message, exit == 0 ? "ok" : "err");
            s.Message = message;
            s.MessageKind = exit == 0 ? "ok" : "err";
            ErrorLog.Note(Tag, "deactivate exit=" + exit);
            await PushAsync(host, s);
        }
        catch (Exception ex)
        {
            ErrorLog.Report(Tag + "-deactivate", ex);
        }
    }

    // ---------------- 状态构建 ----------------

    private static async Task<State> BuildLocalStateAsync(string? message, string kind)
    {
        var s = new State { Message = message, MessageKind = kind };
        var exe = CliPath;
        s.Installed = File.Exists(exe);
        if (s.Installed)
        {
            s.Version = ReadFileVersion(exe);
            await ApplyCliStatusAsync(s);
        }
        return s;
    }

    private static string? ReadFileVersion(string exe)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exe);
            var text = info.FileVersion?.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>调 <c>panzcli status --json</c>，把许可 / 规则库状态并进 State。失败只记日志，保持默认。
    /// 只读 <c>license.expiresAt</c> / <c>license.expired</c> / <c>trial</c> / <c>rules</c>（字段解析不变）。
    /// </summary>
    private static async Task ApplyCliStatusAsync(State s)
    {
        var (exit, stdout, stderr) = await RunCliAsync(["status", "--json"]);
        if (exit != 0)
        {
            ErrorLog.Note(Tag, $"status 失败 exit={exit}：{Trim(stderr)}");
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;

            if (root.TryGetProperty("license", out var lic) && lic.ValueKind == JsonValueKind.Object)
            {
                s.LicenseExpiresAt = lic.TryGetProperty("expiresAt", out var e) && e.ValueKind == JsonValueKind.String
                    ? e.GetString()
                    : null;
                s.LicenseExpired = lic.TryGetProperty("expired", out var ex) && ex.ValueKind == JsonValueKind.True;
            }
            if (root.TryGetProperty("trial", out var t) && (t.ValueKind == JsonValueKind.True || t.ValueKind == JsonValueKind.False))
                s.Trial = t.GetBoolean();
            if (root.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Object)
            {
                if (rules.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.String)
                    s.RulesSource = src.GetString() ?? "builtin";
                if (rules.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var vv))
                    s.RulesV = vv;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            ErrorLog.Note(Tag, "status --json 解析失败：" + ex.Message);
        }
    }

    private static void ApplyPro(State s, ProInfo pro)
    {
        s.Latest = pro.Version;
        s.MinClient = pro.MinClient;
        s.UpdateAvailable = !s.Installed || IsOlder(s.Version, pro.Version);
        s.ClientTooOld = IsOlder(s.ClientVersion, pro.MinClient);
    }

    /// <summary>a 是否比 b 旧。解析不了按「不比」处理（不乱报新版）。</summary>
    private static bool IsOlder(string? a, string b)
    {
        if (!TryParseVersion(a, out var va) || !TryParseVersion(b, out var vb)) return false;
        return va < vb;
    }

    private static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        var cut = s.IndexOfAny([' ', '\t', '(']);
        if (cut > 0) s = s[..cut];
        if (s.Length > 1 && (s[0] is 'v' or 'V') && char.IsDigit(s[1])) s = s[1..];
        var parts = s.Split('.');
        if (parts.Length is < 1 or > 4) return false;
        var nums = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out var n) || n < 0) return false;
            nums[i] = n;
        }
        version = new Version(nums[0], nums[1], nums[2], nums[3]);
        return true;
    }

    // ---------------- pro.json / 下载 ----------------

    private static (ProInfo? Info, string? Error) ParseProJson(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            string? Str(string key) => root.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() : null;

            var version = Str("version");
            var url = Str("url");
            var sha = Str("sha256");
            var minClient = Str("minClient");
            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(url)
                || string.IsNullOrWhiteSpace(sha) || string.IsNullOrWhiteSpace(minClient))
                return (null, "pro.json 缺字段（version / url / sha256 / minClient）");
            if (sha!.Length != 64 || !sha.All(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return (null, "pro.json 的 sha256 不是 64 位小写十六进制");
            if (!IsTrustedUrl(url!))
                return (null, "pro.json 的 url 不在允许的域名内");
            return (new ProInfo(version!.Trim(), url!, sha, minClient!.Trim()), null);
        }
        catch (JsonException ex)
        {
            return (null, "pro.json 不是合法 JSON：" + ex.Message);
        }
    }

    private static async Task<(ProInfo? Info, string? Error)> FetchProAsync()
    {
        try
        {
            using var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(3),
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Panz-App");
            var text = await http.GetStringAsync(ProJsonUrl);
            return ParseProJson(text);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            return (null, ex is OperationCanceledException ? "超时" : ex.Message);
        }
    }

    private static async Task<(byte[]? Bytes, string? Error)> DownloadBytesAsync(string url)
    {
        if (!IsTrustedUrl(url))
            return (null, "下载地址不在允许的域名内。");
        try
        {
            using var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(5),
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Panz-App");

            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode)
                return (null, "下载失败：HTTP " + (int)resp.StatusCode);
            if (resp.Content.Headers.ContentLength is > MaxDownloadBytes)
                return (null, "下载文件超过大小上限。");
            var bytes = await resp.Content.ReadAsByteArrayAsync();
            if (bytes.Length > MaxDownloadBytes)
                return (null, "下载文件超过大小上限。");
            return (bytes, null);
        }
        catch (OperationCanceledException)
        {
            return (null, "下载超时。");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return (null, "下载失败：" + ex.Message);
        }
    }

    /// <summary>下载地址只允许 <c>https://panz.winshir.com/</c> 或 <c>https://download.winshir.com/</c>
    /// （pro.json 的 url 口径，2026-12-19-download-cdn）：只认 https、默认端口、无 userinfo；
    /// 其它域名（含任意子域）即使写在 pro.json 里也拒绝。</summary>
    private static bool IsTrustedUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && uri.Scheme == Uri.UriSchemeHttps
           && (uri.Host.Equals(StaticHost, StringComparison.OrdinalIgnoreCase)
               || uri.Host.Equals(DownloadHost, StringComparison.OrdinalIgnoreCase))
           && uri.IsDefaultPort
           && string.IsNullOrEmpty(uri.UserInfo);

    // ---------------- 子进程 ----------------

    /// <summary>
    /// 调 <c>panzcli</c>：追加 <c>--data-dir &lt;本客户端数据根&gt;</c>（保证与客户端同一份配置 / 库），
    /// 不弹控制台窗口、不提权。<paramref name="args"/> 是命令与位置参数。
    /// </summary>
    private static async Task<(int Exit, string Out, string Err)> RunCliAsync(IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = CliPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = AppPaths.Root,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--data-dir");
        psi.ArgumentList.Add(AppPaths.Root);

        try
        {
            using var proc = new Process { StartInfo = psi };
            if (!proc.Start())
                return (-1, "", "无法启动 panzcli.exe");

            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(CliTimeoutSeconds));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
                return (-1, "", "panzcli 执行超时（" + CliTimeoutSeconds + " 秒）");
            }

            return (proc.ExitCode, await outTask, await errTask);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (-1, "", "启动 panzcli 失败：" + ex.Message);
        }
    }

    private static string Trim(string s)
    {
        var t = s.Trim();
        return t.Length > 200 ? t[..200] + "…" : t;
    }

    // ---------------- 推送 ----------------

    private static async Task PushAsync(WebViewHost host, State s)
    {
        try
        {
            await host.ExecuteScriptAsync("window.__dwAdvanced && window.__dwAdvanced(" + ToJson(s) + ");")
                ;
        }
        catch (Exception ex)
        {
            ErrorLog.Report(Tag + "-push", ex);
        }
    }

    private static string ToJson(State s)
    {
        var sb = new StringBuilder(512);
        sb.Append("{\"installed\":").Append(JsonText.Bool(s.Installed))
          .Append(",\"version\":").Append(JsonText.Quote(s.Version))
          .Append(",\"latest\":").Append(JsonText.Quote(s.Latest))
          .Append(",\"minClient\":").Append(JsonText.Quote(s.MinClient))
          .Append(",\"clientVersion\":").Append(JsonText.Quote(s.ClientVersion))
          .Append(",\"updateAvailable\":").Append(JsonText.Bool(s.UpdateAvailable))
          .Append(",\"clientTooOld\":").Append(JsonText.Bool(s.ClientTooOld))
          .Append(",\"license\":");
        if (s.LicenseExpiresAt is null)
        {
            sb.Append("null");
        }
        else
        {
            sb.Append("{\"expiresAt\":").Append(JsonText.Quote(s.LicenseExpiresAt))
              .Append(",\"expired\":").Append(JsonText.Bool(s.LicenseExpired)).Append('}');
        }
        sb.Append(",\"trial\":").Append(JsonText.Bool(s.Trial))
          .Append(",\"rules\":{\"source\":").Append(JsonText.Quote(s.RulesSource))
          .Append(",\"v\":").Append(JsonText.Int(s.RulesV))
          .Append("},\"message\":");
        if (s.Message is null)
        {
            sb.Append("null");
        }
        else
        {
            sb.Append("{\"text\":").Append(JsonText.Quote(s.Message))
              .Append(",\"kind\":").Append(JsonText.Quote(s.MessageKind)).Append('}');
        }
        sb.Append('}');
        return sb.ToString();
    }
}
