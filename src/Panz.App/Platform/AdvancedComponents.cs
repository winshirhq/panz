using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Panz.Core;
using Panz.Core.Diagnostics;
using Panz.App.WebView;

namespace Panz.App.Platform;

/// <summary>
/// 「高级」页（<c>panzcli.exe</c>）的宿主逻辑：本地状态 / 激活 / 取消激活 / 刷新有效期 / 规则库升级 /
/// 打开官网教程页（系统默认浏览器）。
///
/// 边界（需求 2026-12-25-cli-bundle-into-client）：
///   · <c>panzcli.exe</c> 随客户端安装包装进应用安装目录（与 <c>Panz.exe</c> 同目录），
///     **不写 PATH、不提权**；不再单独下载 / 更新；
///     找不到它（被删 / 被安全软件隔离）直接给出明确错误，不联网下载；
///   · 激活 / 取消激活 / 刷新有效期 / 状态 / 规则库升级都调 <c>panzcli</c> 子进程（联网在 CLI 里做，
///     失败原因原样给页面），传输参数用 <c>--data-dir &lt;本客户端的数据根&gt;</c>，
///     保证两边读写同一份 <c>LICENSE</c> / 规则库；
///   · <c>op=state</c> 只推本地状态（CLI 在不在、版本、许可、规则库 pkg），不联网；
///   · 规则库状态只显示当前 <c>pkg</c>（取自 <c>panzcli status --json</c> 的 <c>rules.pkg</c>）；
///     <c>op=rules-upgrade</c> 调 <c>panzcli rules update --json</c>，成功提示去「规则」页重建；
///   · <c>op=refresh</c>（需求 2026-12-27-license-expiry-refresh §3.4）调 <c>panzcli refresh --json</c>：
///     成功用返回的 <c>expiresAt</c> / <c>expired</c> 刷新状态行并提示「有效期已刷新，到期日 D」，
///     失败把 CLI 的 stderr 一行原样给页面；本地许可没了（被清）时重新读状态会回到未激活；
///   · 外链（<c>op=open</c>）只认枚举 <c>pro</c> / <c>free</c> / <c>site</c> → 固定三个官网地址（教程页 / 免费页 / 官网首页），用系统默认浏览器打开，
///     不接受页面传任意 URL；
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

    /// <summary>外链白名单（2026-12-20 确认；2027-01-02 加 site 给「关于」页官网地址）：只认这三个固定地址，不接收页面传任意 URL。</summary>
    private const string SiteUrl = "https://panz.winshir.com";
    private const string ProUrl = "https://panz.winshir.com/pro";
    private const string FreeUrl = "https://panz.winshir.com/free";

    private const int MaxCodeLength = 128;
    private const int CliTimeoutSeconds = 25;
    /// <summary>rules update 要下载规则包，25 秒可能不够；单独放宽到 120 秒。</summary>
    private const int RulesUpdateTimeoutSeconds = 120;

    /// <summary>随包 CLI 缺失时给页面的统一提示（不联网补装）。</summary>
    private const string MissingCliMessage =
        "未找到 panzcli.exe，请重新安装客户端。";

    /// <summary>随包的 panzcli.exe：与 Panz.exe 同目录（安装后 {app}\panzcli.exe）。</summary>
    public static string CliPath => Path.Combine(AppContext.BaseDirectory, "panzcli.exe");

    private sealed class State
    {
        public bool Installed;
        public string? Version;
        public string? LicenseExpiresAt;
        /// <summary>已过期（到期判定唯一口径 <c>today &gt; 到期日</c>，北京时间；到期日当天仍有效，次日 0 点起过期）。
        /// 过期后查询回试用档、规则更新停止；本地许可仍保留（仍可取消激活 / 填新码重新激活）。</summary>
        public bool LicenseExpired;
        /// <summary><c>panzcli status --json</c> 的 trial：未激活 / 本地许可无效 / 已过期都为 true。
        /// </summary>
        public bool Trial = true;
        /// <summary>当前规则库 pkg（<c>panzcli status --json</c> 的 <c>rules.pkg</c>；缺省回落内置 pkg）。</summary>
        public string RulesPkg = Panz.Core.Rules.Fingerprint.Fingerprints.Shared.Pkg;
        public string? Message;
        public string MessageKind = "";
        /// <summary>提示属于哪张卡片（lic / rules；空 = 无卡片归属）。</summary>
        public string MessageArea = "";
    }

    // ---------------- 页面入口 ----------------

    public static async Task HandleAsync(WebViewHost host, JsonObject msg)
    {
        var op = msg["op"]?.GetValue<string>() ?? "state";
        switch (op)
        {
            case "state":
                // 打开高级页只推本地状态：不联网。
                await HandleStateAsync(host);
                break;
            case "activate":
                await HandleActivateAsync(host, msg["code"]?.GetValue<string>());
                break;
            case "deactivate":
                await HandleDeactivateAsync(host);
                break;
            case "refresh":
                await HandleRefreshAsync(host);
                break;
            case "rules-upgrade":
                await HandleRulesUpgradeAsync(host);
                break;
            case "open":
                await HandleOpenAsync(host, msg["target"]?.GetValue<string>());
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
            // 只推本地状态（随包 CLI 在不在 / 版本 / 激活 / 规则库 pkg），不联网。
            var local = await BuildLocalStateAsync(null, "");
            if (!local.Installed)
            {
                local.Message = MissingCliMessage;
                local.MessageKind = "err";
                local.MessageArea = "lic";
            }
            await PushAsync(host, local);
        }
        catch (Exception ex)
        {
            ErrorLog.Report(Tag + "-state", ex);
        }
    }

    private static async Task HandleActivateAsync(WebViewHost host, string? rawCode)
    {
        State s;
        try
        {
            s = await BuildLocalStateAsync(null, "", "lic");
            if (!s.Installed)
            {
                s.Message = MissingCliMessage;
                s.MessageKind = "err";
                s.MessageArea = "lic";
                await PushAsync(host, s);
                return;
            }

            var code = (rawCode ?? string.Empty).Trim();
            if (code.Length == 0 || code.Length > MaxCodeLength
                || code.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                s.Message = "请输入有效的激活码（不能为空，不能含空格）。";
                s.MessageKind = "err";
                await PushAsync(host, s);
                return;
            }

            var (exit, stdout, stderr) = await RunCliAsync(["activate", code]);
            var text = (stderr.Trim().Length > 0 ? stderr : stdout).Trim();
            s = await BuildLocalStateAsync(null, "", "lic");
            s.Message = exit == 0
                ? (s.LicenseExpiresAt is null ? "激活成功" : "激活成功，有效期至 " + s.LicenseExpiresAt)
                : (text.Length > 0 ? text : "激活失败（退出码 " + exit + "）");
            s.MessageKind = exit == 0 ? "ok" : "err";
            s.MessageArea = "lic";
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
            s = await BuildLocalStateAsync(null, "", "lic");
            if (!s.Installed)
            {
                s.Message = MissingCliMessage;
                s.MessageKind = "err";
                s.MessageArea = "lic";
                await PushAsync(host, s);
                return;
            }

            var (exit, stdout, stderr) = await RunCliAsync(["deactivate"]);
            var text = (stderr.Trim().Length > 0 ? stderr : stdout).Trim();
            var message = exit != 0
                ? (text.Length > 0 ? text : "取消激活失败（退出码 " + exit + "）")
                : (text.Length > 0 ? text : "已取消激活");
            s = await BuildLocalStateAsync(message, exit == 0 ? "ok" : "err", "lic");
            s.Message = message;
            s.MessageKind = exit == 0 ? "ok" : "err";
            s.MessageArea = "lic";
            ErrorLog.Note(Tag, "deactivate exit=" + exit);
            await PushAsync(host, s);
        }
        catch (Exception ex)
        {
            ErrorLog.Report(Tag + "-deactivate", ex);
        }
    }

    /// <summary>
    /// 「刷新有效期」：调 <c>panzcli refresh --json</c>（自动带 <c>--data-dir</c>，需求 2026-12-27-license-expiry-refresh §3.4）。
    /// 成功：用返回的 <c>expiresAt</c> / <c>expired</c> 刷新状态行并提示「有效期已刷新，到期日 D」；
    /// 失败：CLI 的 stderr 一行原样给页面（失效类错误 CLI 已清本地许可，下面重新读的状态自然回到未激活）。
    /// 按钮只在本机有许可（已激活 / 已过期）时显示，未激活不显示（页面侧控制，见 dashboard.html）。
    /// </summary>
    private static async Task HandleRefreshAsync(WebViewHost host)
    {
        State s;
        try
        {
            s = await BuildLocalStateAsync(null, "", "lic");
            if (!s.Installed)
            {
                s.Message = MissingCliMessage;
                s.MessageKind = "err";
                s.MessageArea = "lic";
                await PushAsync(host, s);
                return;
            }

            var (exit, stdout, stderr) = await RunCliAsync(["refresh", "--json"]);
            string? expiresAt = null;
            var expired = false;
            try
            {
                using var doc = JsonDocument.Parse(stdout);
                var root = doc.RootElement;
                if (root.TryGetProperty("expiresAt", out var e) && e.ValueKind == JsonValueKind.String)
                    expiresAt = e.GetString();
                expired = root.TryGetProperty("expired", out var ex) && ex.ValueKind == JsonValueKind.True;
            }
            catch (JsonException)
            {
                // 失败时 CLI 不输出 JSON（只打 stderr 一行）：下面按 exit / stderr 兜底。
            }

            if (exit != 0 || string.IsNullOrEmpty(expiresAt))
            {
                var text = stderr.Trim().Length > 0
                    ? stderr.Trim()
                    : (stdout.Trim().Length > 0 ? stdout.Trim() : "刷新有效期失败（退出码 " + exit + "）");
                ErrorLog.Note(Tag, "refresh fail exit=" + exit);
                var failed = await BuildLocalStateAsync(text, "err", "lic");
                await PushAsync(host, failed);
                return;
            }

            // 重新读本地状态（CLI 已把新到期日写回 LICENSE），再用返回值覆盖到期日 / 已过期，保证与这次响应一致
            var refreshed = await BuildLocalStateAsync(null, "", "lic");
            refreshed.LicenseExpiresAt = expiresAt;
            refreshed.LicenseExpired = expired;
            refreshed.Trial = expired;
            refreshed.Message = "有效期已刷新，到期日 " + expiresAt;
            refreshed.MessageKind = "ok";
            refreshed.MessageArea = "lic";
            ErrorLog.Note(Tag, "refresh ok expiresAt=" + expiresAt + " expired=" + JsonText.Bool(expired));
            await PushAsync(host, refreshed);
        }
        catch (Exception ex)
        {
            ErrorLog.Report(Tag + "-refresh", ex);
        }
    }

    /// <summary>
    /// 「升级规则库」：调 <c>panzcli rules update --json</c>（自动带 <c>--data-dir</c>）。
    /// 成功提示去「规则」页点「重建」；失败原因原样给页面（含 LICENSE_EXPIRED / 未激活 / 未安装）。
    /// </summary>
    private static async Task HandleRulesUpgradeAsync(WebViewHost host)
    {
        State s;
        try
        {
            s = await BuildLocalStateAsync(null, "");
            if (!s.Installed)
            {
                s.Message = MissingCliMessage;
                s.MessageKind = "err";
                s.MessageArea = "rules";
                await PushAsync(host, s);
                return;
            }

            var (exit, stdout, stderr) = await RunCliAsync(["rules", "update", "--json"], RulesUpdateTimeoutSeconds);
            var ok = false;
            string? pkg = null;
            var errText = string.Empty;
            string? code = null;
            try
            {
                using var doc = JsonDocument.Parse(stdout);
                var root = doc.RootElement;
                ok = exit == 0 && root.TryGetProperty("ok", out var okv) && okv.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("pkg", out var pv) && pv.ValueKind == JsonValueKind.String)
                    pkg = pv.GetString();
                if (root.TryGetProperty("error", out var ev) && ev.ValueKind == JsonValueKind.String)
                    errText = ev.GetString() ?? string.Empty;
                if (root.TryGetProperty("code", out var cv) && cv.ValueKind == JsonValueKind.String)
                    code = cv.GetString();
            }
            catch (JsonException)
            {
                // CLI 没按 --json 打出 JSON（比如启动失败 / 超时）：下面按 exit / stderr 兜底。
            }

            if (!ok)
            {
                var text = errText.Length > 0
                    ? errText
                    : (stderr.Trim().Length > 0 ? stderr.Trim() : stdout.Trim());
                if (text.Length == 0)
                    text = "规则库更新失败（退出码 " + exit + "）";
                if (!string.IsNullOrEmpty(code) && !text.Contains(code, StringComparison.Ordinal))
                    text += "（" + code + "）";
                s.Message = text;
                s.MessageKind = "err";
                s.MessageArea = "rules";
                ErrorLog.Note(Tag, "rules-upgrade fail exit=" + exit + " code=" + (code ?? ""));
                await PushAsync(host, s);
                return;
            }

            // 重新读本地状态（rules.pkg 从 status --json 取最新），再补成功提示。
            var refreshed = await BuildLocalStateAsync(null, "", "rules");
            var newPkg = pkg ?? refreshed.RulesPkg;
            refreshed.Message = "规则库已升级到 " + newPkg + "，请到「规则」页点「重建」使其生效";
            refreshed.MessageKind = "ok";
            refreshed.MessageArea = "rules";
            ErrorLog.Note(Tag, "rules-upgrade ok pkg=" + newPkg);
            await PushAsync(host, refreshed);
        }
        catch (Exception ex)
        {
            ErrorLog.Report(Tag + "-rules-upgrade", ex);
        }
    }

    /// <summary>
    /// 打开官网页面：只认枚举 <c>pro</c> / <c>free</c> / <c>site</c> → 固定三个地址，交给系统默认浏览器；
    /// 不接受页面传任意 URL（页面只能发枚举值）。
    /// </summary>
    private static async Task HandleOpenAsync(WebViewHost host, string? target)
    {
        var url = target switch
        {
            "site" => SiteUrl,
            "pro" => ProUrl,
            "free" => FreeUrl,
            _ => null,
        };
        if (url is null)
        {
            var s = await BuildLocalStateAsync("无法打开该链接", "err");
            await PushAsync(host, s);
            return;
        }

        try
        {
            // 系统默认浏览器打开，不在 WebView 内导航。
            using var proc = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            ErrorLog.Note(Tag, "open " + target);
        }
        catch (Exception ex)
        {
            ErrorLog.Report(Tag + "-open", ex);
            var s = await BuildLocalStateAsync("打开浏览器失败：" + ex.Message, "err");
            await PushAsync(host, s);
        }
    }

    // ---------------- 状态构建 ----------------

    private static async Task<State> BuildLocalStateAsync(string? message, string kind, string area = "")
    {
        var s = new State { Message = message, MessageKind = kind, MessageArea = area };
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

    /// <summary>调 <c>panzcli status --json</c>，把许可 / 规则库 pkg 并进 State。失败只记日志，保持默认。
    /// 只读 <c>license.expiresAt</c> / <c>license.expired</c> / <c>trial</c> / <c>rules.pkg</c>。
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
                // 规则库状态只显示当前 pkg（来源 / v / appliedVersion 不再进界面）。
                if (rules.TryGetProperty("pkg", out var pkg) && pkg.ValueKind == JsonValueKind.String)
                {
                    var pkgText = (pkg.GetString() ?? string.Empty).Trim();
                    if (pkgText.Length > 0)
                        s.RulesPkg = pkgText;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            ErrorLog.Note(Tag, "status --json 解析失败：" + ex.Message);
        }
    }

    // ---------------- 子进程 ----------------

    /// <summary>
    /// 调 <c>panzcli</c>：追加 <c>--data-dir &lt;本客户端数据根&gt;</c>（保证与客户端同一份配置 / 库），
    /// 不弹控制台窗口、不提权。<paramref name="args"/> 是命令与位置参数。
    /// </summary>
    private static async Task<(int Exit, string Out, string Err)> RunCliAsync(
        IReadOnlyList<string> args, int timeoutSeconds = CliTimeoutSeconds)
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
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
                return (-1, "", "panzcli 超时（" + timeoutSeconds + " 秒）");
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
          .Append(",\"rules\":{\"pkg\":").Append(JsonText.Quote(s.RulesPkg))
          .Append("},\"message\":");
        if (s.Message is null)
        {
            sb.Append("null");
        }
        else
        {
            sb.Append("{\"text\":").Append(JsonText.Quote(s.Message))
              .Append(",\"kind\":").Append(JsonText.Quote(s.MessageKind))
              .Append(",\"area\":").Append(JsonText.Quote(s.MessageArea)).Append('}');
        }
        sb.Append('}');
        return sb.ToString();
    }
}
