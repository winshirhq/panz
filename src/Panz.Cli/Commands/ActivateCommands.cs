using Panz.Cli.Util;

namespace Panz.Cli.License;

/// <summary>
/// 激活登记相关命令：<c>activate &lt;码&gt;</c> / <c>deactivate</c> / <c>status [--json]</c>。
///
/// 激活口径（需求 2026-12-19-license-short-code §2 / API.md §9）：
///   ① 本地只做非空 / 规范化（格式）检查，不做任何密码学验签（码是 16 位随机短码，服务端查码表）；
///   ② 带规范化展示码 + 设备标识请求服务端登记；
///   ③ 服务端成功才写本地许可（<c>LICENSE</c> 的 license {code: 格式化码, expiresAt: 响应 expiresOn, activatedAt}）；
///      「已被使用」/ 无效 / 过期 / 网络失败 / 超时都报错且**不改本地**；
///   ④ 本地写失败仍提示「服务端已登记成功，但本地许可写入失败」并返回非 0。
/// </summary>
internal static class ActivateCommands
{
    public static async Task<int> ActivateAsync(string[] args)
    {
        var raw = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal)
            ? args[1]
            : Args.Option(args, "--code");
        if (string.IsNullOrWhiteSpace(raw))
        {
            Console.Error.WriteLine("usage: panzcli activate <激活码>");
            return 2;
        }

        // 本地只做规范化/格式检查：小写、缺横杠、带空白都接受；格式非法不发请求
        var parsed = LicenseCode.Parse(raw);
        if (parsed is null)
        {
            Console.Error.WriteLine("激活码格式无效（应为 P 或 R 开头、16 位字母数字短码，例 P-7K3M-9Q2X-4TRD-8VWN）。");
            return 1;
        }

        var (deviceId, deviceError) = DeviceIdentity.Current();
        if (deviceId is null)
        {
            Console.Error.WriteLine(deviceError!);
            return 1;
        }

        using var http = PanzApi.CreateDefault();
        var api = new PanzApi(http);
        var (result, failure) = await api.ActivateAsync(parsed.Display, deviceId, CancellationToken.None);
        if (failure is not null)
        {
            // 服务端拒绝 / 网络失败：原样报原因，本地许可不动
            Console.Error.WriteLine(FormatFailure("激活失败", failure));
            return 1;
        }

        // 服务端返回规范化后的展示码；照它存（拿不到就用手上的展示形态）
        var respCanonical = LicenseCode.Normalize(result!.Code);
        var storedCode = respCanonical is not null ? LicenseCode.Format(respCanonical) : parsed.Display;

        var cfg = CliConfig.Load();
        cfg.License = new CliConfig.LicenseSection(storedCode, result.ExpiresOnIso, result.ActivatedAt);
        if (cfg.Save() is { } saveError)
        {
            // 服务端已登记 —— 说清两步结果，别让用户以为没激活
            Console.Error.WriteLine("服务端已登记成功，但本地许可写入失败：" + saveError);
            return 1;
        }

        Console.WriteLine(FormatActivateSuccess(result.ExpiresOnIso, result.ActivatedAt));
        return 0;
    }

    /// <summary><c>activate</c> 成功文案（到期语义：到期日当天仍有效，次日 0 点起过期 → 查询回试用档 + 规则更新停止）。</summary>
    internal static string FormatActivateSuccess(string expiresOnIso, long activatedAt)
    {
        var when = activatedAt > 0
            ? DateTimeOffset.FromUnixTimeSeconds(activatedAt).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm")
            : "-";
        return $"激活成功：到期日 {expiresOnIso}，登记时间 {when}（北京时间）。有效期内完整档位与规则更新可用；过期后高级功能停止（查询回到试用档、规则更新停止）。";
    }

    public static async Task<int> DeactivateAsync(string[] args)
    {
        var cfg = CliConfig.Load();
        if (cfg.License is null)
        {
            Console.Error.WriteLine("本地没有已激活的许可，无需取消激活。");
            return 1;
        }

        var parsed = LicenseCode.Parse(cfg.License.Code);
        if (parsed is null)
        {
            Console.Error.WriteLine("本地许可里的激活码格式无效，未发送取消请求。");
            return 1;
        }

        var (deviceId, deviceError) = DeviceIdentity.Current();
        if (deviceId is null)
        {
            Console.Error.WriteLine(deviceError!);
            return 1;
        }

        using var http = PanzApi.CreateDefault();
        var api = new PanzApi(http);
        // 取消只认码（服务端只认当前激活设备），不查到期（过期码也能释放设备）
        var failure = await api.DeactivateAsync(parsed.Display, deviceId, CancellationToken.None);
        if (failure is not null)
        {
            // 失败不动本地许可：服务端还占着这个码，本地清掉只会让状态对不上
            Console.Error.WriteLine(FormatFailure("取消激活失败", failure));
            return 1;
        }

        cfg.License = null;
        if (cfg.Save() is { } saveError)
        {
            Console.Error.WriteLine("服务端已释放登记，但本地许可清除失败：" + saveError);
            return 1;
        }

        Console.WriteLine("已取消激活：服务端登记已释放，本地许可已清除。");
        return 0;
    }

    /// <summary><c>status [--json]</c>：本地许可 + 规则表现况（不联网）。</summary>
    public static int Status(string[] args)
    {
        var json = Args.HasFlag(args, "--json");
        var today = LicenseCode.TodayBeijing();
        var cfg = CliConfig.Load();
        var rt = LicenseRuntime.Evaluate(cfg, today);
        var rules = RulesState.Read();

        if (json)
        {
            var sb = new System.Text.StringBuilder(256);
            sb.Append("{\"version\":").Append(JsonOut.Quote(CliInfo.Version));
            if (rt.Valid && rt.Parsed is not null)
            {
                sb.Append(",\"license\":{\"code\":").Append(JsonOut.Quote(rt.Parsed.Display))
                  .Append(",\"expiresAt\":").Append(JsonOut.Quote(rt.ExpiresAtIso))
                  .Append(",\"activatedAt\":").Append(JsonOut.Int(rt.ActivatedAt))
                  .Append(",\"expired\":").Append(JsonOut.Bool(rt.Expired))
                  .Append('}');
            }
            else
            {
                sb.Append(",\"license\":null");
            }
            sb.Append(",\"trial\":").Append(JsonOut.Bool(rt.Trial));
            sb.Append(",\"rules\":{\"source\":").Append(JsonOut.Quote(rules.Source))
              .Append(",\"v\":").Append(JsonOut.Int(rules.V))
              .Append(",\"pkg\":").Append(JsonOut.Quote(rules.Pkg))
              .Append("}}");
            Console.WriteLine(sb.ToString());
            return 0;
        }

        Console.WriteLine($"panzcli      = {CliInfo.Version}");
        if (rt.Valid && rt.Parsed is not null)
        {
            if (rt.Expired)
            {
                Console.WriteLine($"激活状态     = 已过期（{rt.Parsed.Display}，到期日 {rt.ExpiresAtIso}）");
                Console.WriteLine("规则更新     = 已停止");
                Console.WriteLine("查询档位     = 试用档（快照只最新一份、增长 top 3、待复核只给总数；why 全量）");
            }
            else
            {
                Console.WriteLine($"激活状态     = 已激活（{rt.Parsed.Display}，到期日 {rt.ExpiresAtIso}）");
                Console.WriteLine("规则更新     = 可用");
                Console.WriteLine("查询档位     = 完整（非试用档）");
            }
        }
        else if (rt.Present)
        {
            Console.WriteLine("激活状态     = 本地许可无效（激活码格式或到期日不合法），按未激活处理");
            Console.WriteLine("查询档位     = 试用档（快照只最新一份、增长 top 3、待复核只给总数；why 全量）");
        }
        else
        {
            Console.WriteLine("激活状态     = 未激活");
            Console.WriteLine("查询档位     = 试用档（快照只最新一份、增长 top 3、待复核只给总数；why 全量）");
        }
        Console.WriteLine($"规则库       = source={rules.Source}  v={rules.V}  pkg={rules.Pkg}");
        return 0;
    }

    internal static string FormatFailure(string prefix, ApiFailure failure)
        => $"{prefix}：{failure.Message}（{failure.Code}）";
}
