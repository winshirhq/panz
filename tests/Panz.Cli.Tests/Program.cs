using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Panz.Core;
using Panz.Core.Rules;
using Panz.Core.Store;
using Panz.Cli.Commands;
using Panz.Cli.License;
using Panz.Cli.Util;
using Panz.Cli;

namespace Panz.Cli.Tests;

internal static class Program
{
    // 与服务端 internal/license/license_test.go 同一组固定向量（16 位 Crockford Base32 随机短码）
    private const string VecCanonicalP = "P7K3M9Q2X4TRD8VWN";
    private const string VecDisplayP = "P-7K3M-9Q2X-4TRD-8VWN";
    private const string VecCanonicalR = "R0123456789ABCDEF";
    private const string VecDisplayR = "R-0123-4567-89AB-CDEF";

    // 测试里冒充设备标识（CLI 实际发的是 DeviceIdentity 算出来的 64 位 hex，这里只要非空且稳定）
    private const string DeviceA = "device-hash-A";

    private static string _tempRoot = string.Empty;

    private static async Task<int> Main()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "panz-pro-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
        var err = AppPaths.Use(_tempRoot);
        if (err is not null)
        {
            Console.Error.WriteLine(err);
            return 2;
        }

        // 许可串验签：单测全程用测试公钥表 + 固定设备标识 —— 生产公钥不进单测的验签路径
        LicenseVerifier.KeyTableOverride = TestLicenses.TestKeys;
        LicenseVerifier.DeviceIdOverride = () => DeviceA;

        try
        {
            await T.Run("license 短码规范化 / 格式化 / 解析（与服务端同向量）", TestLicenseCode);
            await T.Run("到期边界（激活 / 规则更新）", TestExpiryBoundaries);
            await T.Run("设备标识：加盐哈希", TestDeviceIdentity);
            await T.Run("本地配置与许可运行时判定", TestConfigAndRuntime);
            await T.Run("许可串验签：API.md §9 测试向量通过 / payload 改 1 字节、签名改 1 字节、换公钥、未知 kid、设备不符都拒", TestLicenseVerifier);
            await T.Run("LICENSE 明文 v:2：验签通过写入 / 手改按未激活 / 旧 AES 信封与旧明文不认 / 坏文件", TestCliConfigStorage);
            await T.Run("本地许可失效清除（四类码清 / 其余不清 / 静默）", TestLicenseInvalidator);
            await T.Run("版本闸四级读取链", TestVersionChain);
            await T.Run("版本比较 / minClient", TestVersionCompare);
            await T.Run("规则清单解析", TestManifestParse);
            await T.Run("静态站域名白名单", TestStaticUrlWhitelist);
            await T.RunAsync("静态站规则清单与包下载（双请求头 / 缺设备标识不发请求）", TestStaticManifestAndPack);
            await T.Run("docs/CLI.md 存在且脱敏（CLI 纪律随仓库公开）", TestCliDocs);
            await T.Run("规则包白名单 / 哈希 / 原子写", TestRulePackInstall);
            await T.RunAsync("PanzApi 激活 / 取消各分支", TestPanzApiBranches);
            await T.RunAsync("activate 各分支（格式 / 设备 / 服务端拒绝 / 许可串验签失败不写本地 / 成功写入）", TestActivateBranches);
            await T.RunAsync("rules update 各分支（设备头 / 清许可 / 不清）", TestRulesUpdateBranches);
            await T.RunAsync("refresh 各分支（POST /license/refresh / 写回本地 / 四类错误清本地 / 不改本地）", TestRefreshBranches);
            await T.Run("status --json（未激活）", () => TestStatusJson(activated: false));
            await T.Run("status --json（已激活）", () => TestStatusJson(activated: true));
            await T.Run("status --json（本地坏码 / 手改到期日）", TestStatusJsonTampered);
            await T.Run("status（已过期：文本 + --json）", TestStatusExpired);
            await T.Run("查询命令：试用档裁剪", TestQueryTrialTier);
            await T.Run("查询命令：已过期降回试用档（--json 不打印提示 / 文本首行区分）", TestQueryExpiredTier);
            await T.Run("查询命令：完整档 + 过滤 + limit", TestQueryFullTier);
            await T.Run("查询：overview 概览字段与四段闭合（true / false / null）+ 试用限最新", TestOverview);
            await T.Run("查询：pending apply（默认写四列 / 幂等 / --dry-run / --save-rule / 校验整批不写 / gate）", TestPendingApply);
            await T.Run("查询：growth --from/--to/--days 任意两份 + 新目录按 0 / 排除卷根 / 试用 top3", TestGrowthBetween);
            await T.RunAsync("许可 gate：七命令未激活 / 已过期 exit 3 且不建库不建 --out 文件", TestLicenseGateCli);
            await T.Run("查询：view 正式化（缺省最新 / SNAPSHOT_NOT_FOUND / 试用限最新）", TestViewFormalization);
            await T.Run("判读：why --json 字段与 --exe / 非盘符路径", TestWhyJson);
            await T.Run("目录树：view --json 只出顶层 + tree 命令（必填快照 / 顶层 / 路径直接子目录 / limit 无上限 / 试用限）", TestTreeCommand);
            await T.Run("路径缺少分隔符提示：tree / why / pending apply 统一新文案 + 正常路径不回归", TestPathMissingSeparator);
            await T.Run("可用性：~ 往返 / view tree 顶层（旧省略参数忽略）/ snapshots volumes / pending categories / overview --vol / reclassify 缺省库", TestAgentErgonomics);
            await T.RunAsync("自动检查：规则库新版（设备头 / 静默清除 / 跳过分支）", TestAutoCheckRules);
            await T.RunAsync("prompt view：内置提示词 / 不读覆盖 / 分支与退出码", TestPromptViewCli);
            await T.RunAsync("review spec / decide.cat：跨类别库字节一致、无 enum；运行时类别校验", TestReviewSpecAndRuntimeCategories);
            await T.Run("AI 双档配置解析（settings.json ai / model.json）", TestAiConfig);
            await T.RunAsync("LlmClient 分流：trial /ai/relay 无 model、custom 带 model、trial 不探活", TestLlmModeRouting);
            await T.Run("model show 显示 mode / model test 在 trial 不发请求", TestModelCommandMode);
            await T.RunAsync("CLI help 体系：主 help / 危险区 / 逐命令 --help 纯帮助且全命令覆盖", TestHelpSystem);
            await T.RunAsync("CLI help JSON 字段段：11 个 --json 命令有段/次序/字段覆盖，无 --json 命令没有", TestHelpJsonFields);
            await T.RunAsync("危险命令确认门：无 -y 拦下（stderr 一行 + exit 1，不建库不写 --out 不联网）/ 带 -y 照旧 / 许可优先 / help 不提", TestDangerConfirm);
            await T.Run("CORE-01 外键：连接级开关生效 / 子表拒孤儿 / 迁移后 foreign_key_check 与声明式文案", TestCore01ForeignKeys);
            await T.Run("CORE-02 boot 缓存分组：PrefixOf 按卷归组、Gc 同卷只留最新 1 份 / 各卷各 1 / snap 留 3", TestCore02BootCacheGrouping);
            await T.Run("CORE-03 BuildDiff 走 StartedAtOf：fromT/toT 与快照开始时间一致，源码不再调 ListSnapshots", TestCore03BuildDiffStartedAt);
            await T.Run("CORE-05 dry-run 不删规则、removed>0 且 writes==0 也触发 Reclassify", TestCore05DryRunRemoved);
            await T.Run("CORE-06 RulePack 备份阶段失败把已挪走的原文件移回原位、不留 .bak，正常安装仍成功", TestCore06RulePackBackupRollback);
            await T.RunAsync("CLI-01 verify --snapshot 显式校验（非正整数 / 不存在 / 非 done → exit 2 + stderr）/ 缺省验最新 / --all 不变", TestCli01VerifySnapshot);
            await T.Run("CORE-07 LoadDirRecs 顺序=ORDER BY d.path 字典序；注释与 Store/Labeler 实现对上", TestCore07ReclassifyComment);
            await T.Run("CORE-08 ReadDirFacts 加 path_hash 条件：新旧结果一致 + EXPLAIN QUERY PLAN 走 idx_dirs_hash", TestCore08ReadDirFactsIndex);
            await T.Run("APP-01 DevTools 仅 DEBUG 构建开、发布分支 false（源码断言）", TestApp01DevToolsRelease);
            await T.Run("规则知识并入指纹库：alias / appCategoryRules 可用，主体名入库前统一规范化", TestAppNamesAndMergedRules);
            await T.Run("appCategoryRules 与指纹 126 应用名对齐（AI 工具 / 终端 / 新增窄词 / 9 条例外）", TestAppCategoryRulesAlignedWithFingerprint);
        }
        finally
        {
            // 保留临时目录（给命令行验收拿测试库用）：设 PANZ_KEEP_TEST_TMP=1
            if (Environment.GetEnvironmentVariable("PANZ_KEEP_TEST_TMP") == "1")
                Console.Error.WriteLine("test temp kept: " + _tempRoot);
            else
                try { Directory.Delete(_tempRoot, true); } catch { /* 临时目录清理失败不影响结果 */ }
        }

        Console.WriteLine($"tests: pass={T.Passed} fail={T.Failures.Count}");
        foreach (var f in T.Failures)
            Console.WriteLine("FAIL " + f);
        return T.Failures.Count == 0 ? 0 : 1;
    }

    // ---------------- license ----------------

    private static void TestLicenseCode()
    {
        // 规范化正例：标准大写 / 展示形态 / 小写+连字符+空白 / 中间空白与多余连字符 / R 前缀 / 全数字
        var okCases = new[]
        {
            (VecCanonicalP, VecCanonicalP),
            (VecDisplayP, VecCanonicalP),
            ("  p-7k3m-9q2x-4trd-8vwn\n", VecCanonicalP),
            ("p7k3m 9q2x--4trd\t8vwn", VecCanonicalP),
            (VecDisplayR, VecCanonicalR),
            ("R-0000-0000-0000-0000", "R0000000000000000"),
        };
        foreach (var (raw, want) in okCases)
        {
            var label = raw.Replace("\n", "\\n").Replace("\t", "\\t");
            T.Eq(want, LicenseCode.Normalize(raw) ?? "<null>", $"Normalize({label})");
        }

        // 规范化反例：空 / 空白 / 少一位 / 多一位 / 前缀非法 / 易混字母 I L O U / 杂字符 / 全角
        var badCases = new[]
        {
            "", "   ", "P",
            "P7K3M9Q2X4TRD8VW",     // 少一位
            "P7K3M9Q2X4TRD8VWNX",   // 多一位
            "X7K3M9Q2X4TRD8VWN",    // 前缀非法
            "p7k3m9q2x4trd8vwnx",   // 前缀非法（规范化后仍非法）
            "P7K3M9Q2X4TRD8VWI",    // I 不在 Crockford 字母表
            "P7K3M9Q2X4TRD8VWL",    // L
            "P7K3M9Q2X4TRD8VWO",    // O
            "P7K3M9Q2X4TRD8VWU",    // U
            "P7K3M9Q2X4TRD8VWN!",   // 杂字符
            "Ｐ7K3M9Q2X4TRD8VWN",   // 全角字符
            "P-7K3M-9Q2X-4TRD-8VWN-!" // 杂字符
        };
        foreach (var raw in badCases)
            T.Check(LicenseCode.Normalize(raw) is null, $"非法码规范化被拒「{raw}」");
        T.Check(LicenseCode.Normalize(null) is null, "null 被拒");

        // 展示形态：前缀后 4 位一组加连字符；非 17 位原样返回
        T.Eq(VecDisplayP, LicenseCode.Format(VecCanonicalP), "Format(P 向量)");
        T.Eq(VecDisplayR, LicenseCode.Format(VecCanonicalR), "Format(R 向量)");
        T.Eq("R-9999-9999-9999-9999", LicenseCode.Format("R9999999999999999"), "Format(全数字)");
        T.Eq("bad", LicenseCode.Format("bad"), "Format(非 17 位原样返回)");
        T.Eq(VecCanonicalP, LicenseCode.Normalize(LicenseCode.Format(VecCanonicalP)) ?? "<null>", "Normalize(Format(c)) 往返 P");
        T.Eq(VecCanonicalR, LicenseCode.Normalize(LicenseCode.Format(VecCanonicalR)) ?? "<null>", "Normalize(Format(c)) 往返 R");

        // Parse：展示形态 / 小写 / 去横杠都认；Canonical 为 17 位、Display 为分组展示码
        var parsed = LicenseCode.Parse("  p7k3m9q2x4trd8vwn ");
        T.Check(parsed is not null, "Parse 认小写去横杠");
        T.Eq(VecCanonicalP, parsed?.Canonical, "Parse.Canonical");
        T.Eq(VecDisplayP, parsed?.Display, "Parse.Display");
        T.Check(LicenseCode.Parse("not-a-code") is null, "Parse 非法返回 null");
        T.Check(LicenseCode.Parse("") is null, "Parse 空返回 null");
        T.Check(LicenseCode.Parse(null) is null, "Parse null 返回 null");
    }

    private static void TestExpiryBoundaries()
    {
        // 到期判定唯一口径：today > 到期日 才过期（到期日当天仍有效，次日 0 点起过期；北京时间）
        T.Check(!LicenseCode.Expired("20261216", "20261215"), "到期前一天未过期");
        T.Check(!LicenseCode.Expired("20261216", "20261216"), "到期日当天仍有效");
        T.Check(LicenseCode.Expired("20261216", "20261217"), "到期次日已过期");
        T.Check(!LicenseCode.Expired("20261216", "20260101"), "更早的日期未过期");
        T.Check(LicenseCode.Expired("20261216", "20270101"), "更晚的日期已过期");

        // 北京时间：UTC 16:30 = 北京次日 00:30
        T.Eq("20261217", LicenseCode.TodayBeijing(new DateTimeOffset(2026, 12, 16, 16, 30, 0, TimeSpan.Zero)), "北京时间跨日");

        // 到期日合法性与日期互转
        T.Check(LicenseCode.ValidDate("20271216"), "ValidDate 合法日期");
        T.Check(LicenseCode.ValidDate("20280229"), "ValidDate 闰年 2 月 29");
        foreach (var bad in new[] { "", "2027121", "20270230", "20271301", "abcd1234", null })
            T.Check(!LicenseCode.ValidDate(bad), $"ValidDate 非法：{bad ?? "<null>"}");
        T.Eq("20271216", LicenseCode.CompactDate("2027-12-16"), "CompactDate YYYY-MM-DD");
        T.Eq("20271216", LicenseCode.CompactDate("20271216"), "CompactDate YYYYMMDD");
        T.Check(LicenseCode.CompactDate("2027/12/16") is null, "CompactDate 怪格式返回 null");
    }

    private static void TestDeviceIdentity()
    {
        var a = DeviceIdentity.Compute("ABCD-1234");
        var b = DeviceIdentity.Compute("abcd-1234");
        T.Eq(a, b, "MachineGuid 大小写归一");
        T.Eq(64, a.Length, "设备标识长度 64");
        T.Check(a.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')), "设备标识小写 hex");
        T.NotContains("abcd-1234", a, "设备标识不含明文");
        T.Check(DeviceIdentity.Compute("ABCD-5678") != a, "不同机器不同哈希");
    }

    private static void TestConfigAndRuntime()
    {
        var cfg = new CliConfig();
        T.Check(cfg.License is null, "空配置无许可");

        var section = TestLicenses.Section(VecDisplayP, "2027-12-16", 1765432100, DeviceA);
        T.Check(section.Raw.StartsWith("PZL1.", StringComparison.Ordinal), "许可串前缀 PZL1.");
        cfg.License = section;
        cfg.RulesAppliedVersion = "7";
        var path = Path.Combine(_tempRoot, "config-test.json");
        T.Check(cfg.Save(path) is null, "配置保存成功");
        var loaded = CliConfig.Load(path);
        T.Check(loaded.License is not null, "配置读回许可（验签通过）");
        T.Eq(VecDisplayP, loaded.License!.Code, "读回 code（格式化展示码）");
        T.Eq("2027-12-16", loaded.License.ExpiresAt, "读回 expiresAt");
        T.Eq(1765432100L, loaded.License.ActivatedAt, "读回 activatedAt");
        T.Eq(section.Raw, loaded.License.Raw, "读回许可串原文（逐字节一致）");
        T.Eq("7", loaded.RulesAppliedVersion, "读回 rules.appliedVersion");
        T.Check(new CliConfig().RulesAppliedVersion is null, "没记录过 appliedVersion 为 null");

        // 落盘是明文 JSON v:2：{"v":2,"license":"PZL1…","check":{"at":N},"rules":{"appliedVersion":"…"}}
        var raw = File.ReadAllText(path);
        T.Contains("{\"v\":2,\"license\":\"PZL1.", raw, "LICENSE 为明文 v:2 JSON，license 是 PZL1 许可串");
        T.Contains(",\"check\":{\"at\":0},\"rules\":{\"appliedVersion\":\"7\"}", raw, "check.at / rules.appliedVersion 明文保留");
        T.NotContains("nonce", raw, "不再是 AES 信封（无 nonce / data）");
        T.NotContains("\"v\":1", raw, "落盘版本是 2 不是 1");
        // 许可串在文件里是 base64url（payload 原文被编码）：码与到期日的字面量都不出现在明文里
        T.NotContains(VecDisplayP, raw, "明文文件里没有展示码字面量（在 base64url payload 里）");
        T.NotContains("2027-12-16", raw, "明文文件里没有到期日字面量（在 base64url payload 里）");
        T.Check(cfg.Save(path) is null, "再保存一次");
        T.Eq(raw, File.ReadAllText(path), "同内容两次保存字节一致（明文，无随机 nonce）");

        var valid = LicenseRuntime.Evaluate(loaded, "20271215");
        T.Check(valid.Present && valid.Valid && !valid.Trial, "有效许可不是试用档");
        T.Check(valid.RulesEntitled && !valid.Expired, "到期前规则更新可用");
        T.Eq(VecDisplayP, valid.Parsed?.Display, "运行时带格式化展示码");

        var onExpiry = LicenseRuntime.Evaluate(loaded, "20271216");
        T.Check(onExpiry.Valid && !onExpiry.Trial && !onExpiry.Expired, "到期日当天仍有效（查询完整）");
        T.Check(onExpiry.RulesEntitled, "到期日当天规则更新仍允许");

        var nextDay = LicenseRuntime.Evaluate(loaded, "20271217");
        T.Check(nextDay.Valid && nextDay.Trial && nextDay.Expired, "到期次日：回到试用档（expired=true, trial=true）");
        T.Check(!nextDay.RulesEntitled, "到期次日不可更新规则");

        // activate 成功文案（新到期口径）
        var activateText = ActivateCommands.FormatActivateSuccess("2027-12-16", 1765432100);
        T.Contains("激活成功：到期日 2027-12-16，登记时间 2025-12-11 13:48（北京时间）。", activateText, "activate 成功文案头部");
        T.Contains("有效期内完整档位与规则更新可用；过期后高级功能停止（查询回到试用档、规则更新停止）。", activateText, "activate 成功文案到期口径");

        // 运行时层的防御判定：码格式非法 / 到期日不是真实日期 → 按未激活（试用档）。
        // （正常路径上这两类 payload 根本签不出来：验签层 / 许可串校验已先拦下，见 TestLicenseVerifier）
        var badCode = CliConfig.Load(path);
        badCode.License = badCode.License! with { Code = "P-7K3M-9Q2X-4TRD-8VWI" };
        var bad = LicenseRuntime.Evaluate(badCode, "20271215");
        T.Check(bad.Present && !bad.Valid && bad.Trial && !bad.RulesEntitled, "本地码格式非法 → 试用档且不可更新规则");

        var badDate = CliConfig.Load(path);
        badDate.License = badDate.License! with { ExpiresAt = "2027-02-30" };
        var bd = LicenseRuntime.Evaluate(badDate, "20271215");
        T.Check(!bd.Valid && bd.Trial, "本地到期日不是真实日期 → 按未激活");

        // 手改 LICENSE 里的许可串（把 payload 的到期日改晚）→ 读时验签失败，按未激活（不再「本地按文件判有效」）
        var forgedText = raw.Replace(section.Raw, TestLicenses.ReplaceInPayload(section.Raw, "2027-12-16", "2099-12-31"));
        T.Check(forgedText != raw, "手改到期日：文件字节确实变了");
        File.WriteAllText(path, forgedText);
        var oldErr = Console.Error;
        var sw = new StringWriter();
        Console.SetError(sw);
        var forged = CliConfig.Load(path);
        Console.SetError(oldErr);
        T.Check(forged.License is null, "手改到期日：验签失败按未激活");
        T.Contains("按未激活处理", sw.ToString(), "手改到期日：stderr 提示按未激活");
        var fg = LicenseRuntime.Evaluate(forged, "20271215");
        T.Check(fg.Trial && !fg.RulesEntitled && !fg.Present, "手改到期日：回到试用档且不可更新规则");
    }

    private static void TestLicenseVerifier()
    {
        var oldKeys = LicenseVerifier.KeyTableOverride;
        var oldDevice = LicenseVerifier.DeviceIdOverride;
        var oldErr = Console.Error;
        try
        {
            // ---------- API.md §9 测试向量（测试公钥表；生产公钥不进这条路径） ----------
            LicenseVerifier.KeyTableOverride = TestLicenses.VectorKeys;
            LicenseVerifier.DeviceIdOverride = () => TestLicenses.VectorDevice;

            var parts = TestLicenses.VectorLicense.Split('.');
            T.Eq(3, parts.Length, "测试向量许可串恰三段");
            T.Eq("PZL1", parts[0], "测试向量前缀 PZL1");
            T.NotContains("=", parts[1], "测试向量 payload base64url 无填充");
            T.NotContains("=", parts[2], "测试向量签名 base64url 无填充");
            T.Eq(TestLicenses.VectorPayloadJson, Encoding.UTF8.GetString(TestLicenses.DecodeBase64Url(parts[1])),
                "测试向量 payload 原文逐字节一致（与 API.md §9 一致）");
            T.Eq(64, TestLicenses.DecodeBase64Url(parts[2]).Length, "测试向量签名解码后 64 字节（P1363）");

            var ok = LicenseVerifier.Verify(TestLicenses.VectorLicense, TestLicenses.VectorDevice);
            T.Check(ok.Ok && ok.Payload is not null, "测试向量验签通过：" + ok.Reason);
            T.Eq(TestLicenses.VectorKid, ok.Payload?.Kid, "向量 payload.kid");
            T.Eq(TestLicenses.VectorCode, ok.Payload?.Code, "向量 payload.code");
            T.Eq(TestLicenses.VectorDevice, ok.Payload?.DeviceId, "向量 payload.deviceId");
            T.Eq(TestLicenses.VectorExpiresOn, ok.Payload?.ExpiresOn, "向量 payload.expiresOn");
            T.Eq(TestLicenses.VectorActivatedAt, ok.Payload?.ActivatedAt ?? 0, "向量 payload.activatedAt");
            T.Eq(TestLicenses.VectorIat, ok.Payload?.Iat ?? 0, "向量 payload.iat");

            // 请求码比对：规范化后相等才算（展示形态 / 小写 / 无横杠都认）
            T.Check(LicenseVerifier.Verify(TestLicenses.VectorLicense, TestLicenses.VectorDevice, TestLicenses.VectorCode).Ok,
                "向量 + 请求码一致：通过");
            T.Check(LicenseVerifier.Verify(TestLicenses.VectorLicense, TestLicenses.VectorDevice, "p7k3m9q2x4trd8vwn").Ok,
                "向量 + 请求码小写无横杠：规范化后一致，通过");
            var otherCode = LicenseVerifier.Verify(TestLicenses.VectorLicense, TestLicenses.VectorDevice, VecDisplayR);
            T.Check(!otherCode.Ok, "code 与请求的码不符 → 拒");
            T.Contains("code", otherCode.Reason, "码不符：原因点名 code");

            // 必拒之一：payload 改 1 字节（2027-01-10 → 2027-01-19，签名不变）
            var payloadChanged = TestLicenses.ReplaceInPayload(TestLicenses.VectorLicense, "2027-01-10", "2027-01-19");
            T.Check(payloadChanged != TestLicenses.VectorLicense, "改 payload 后许可串确实变了");
            var pc = LicenseVerifier.Verify(payloadChanged, TestLicenses.VectorDevice);
            T.Check(!pc.Ok, "payload 改 1 字节 → 拒");
            T.Contains("验签失败", pc.Reason, "payload 改 1 字节：原因验签失败");

            // 必拒之二：payload 里码改 1 个字符（同一字节改动，还可能是「另一个合法码」）
            var codeChanged = TestLicenses.ReplaceInPayload(TestLicenses.VectorLicense, TestLicenses.VectorCode, "P-7K3M-9Q2X-4TRD-8VWM");
            T.Check(!LicenseVerifier.Verify(codeChanged, TestLicenses.VectorDevice).Ok, "payload 里码改 1 个字符 → 拒");

            // 必拒之三：签名改 1 字节
            var sigChanged = TestLicenses.FlipSigChar(TestLicenses.VectorLicense);
            T.Check(sigChanged != TestLicenses.VectorLicense, "改签名后许可串确实变了");
            var sc = LicenseVerifier.Verify(sigChanged, TestLicenses.VectorDevice);
            T.Check(!sc.Ok, "签名改 1 字节 → 拒");
            T.Contains("验签失败", sc.Reason, "签名改 1 字节：原因验签失败");

            // 必拒之四：payload 原样、但表里 k1 是另一把公钥（换一把公钥）
            LicenseVerifier.KeyTableOverride = TestLicenses.TestKeys;
            var otherKey = LicenseVerifier.Verify(TestLicenses.VectorLicense, TestLicenses.VectorDevice);
            T.Check(!otherKey.Ok, "payload 原样、换一把公钥 → 拒");
            T.Contains("验签失败", otherKey.Reason, "换公钥：原因验签失败");
            LicenseVerifier.KeyTableOverride = TestLicenses.VectorKeys;

            // 必拒之五：deviceId 不是本机 / 读不到本机设备标识
            var devOther = LicenseVerifier.Verify(TestLicenses.VectorLicense, "some-other-device");
            T.Check(!devOther.Ok, "deviceId 与本机不符 → 拒");
            T.Contains("deviceId", devOther.Reason, "设备不符：原因点名 deviceId");
            var devNull = LicenseVerifier.Verify(TestLicenses.VectorLicense, null);
            T.Check(!devNull.Ok, "读不到本机设备标识 → 拒");
            T.Contains("读不到本机设备标识", devNull.Reason, "读不到设备标识：原因");

            // ---------- 形态类拒绝（签名都对，只有许可串形态错） ----------
            LicenseVerifier.KeyTableOverride = TestLicenses.TestKeys;
            foreach (var (bad, label) in new (string?, string)[]
                     {
                         (null, "null"),
                         ("", "空串"),
                         ("PZL2." + parts[1] + "." + parts[2], "前缀不是 PZL1"),
                         ("PZL1." + parts[1], "只有两段"),
                         ("PZL1." + parts[1] + "." + parts[2] + ".x", "四段"),
                         ("PZL1.." + parts[2], "payload 为空"),
                         ("PZL1." + parts[1] + ".", "签名为空"),
                         ("PZL1." + parts[1] + ".AAAA", "签名解码不是 64 字节"),
                         ("PZL1." + parts[1] + "." + parts[2] + "=", "带 = 填充不认"),
                         ("PZL1.!!!." + parts[2], "payload 不是 base64url"),
                         ("PZL1." + parts[1] + "." + parts[2][..^1] + "!", "签名含 base64url 之外的字符"),
                     })
            {
                var r = LicenseVerifier.Verify(bad, TestLicenses.VectorDevice);
                T.Check(!r.Ok, $"许可串形态非法被拒：{label}");
            }

            // 未知 kid：payload 里 kid 换成表里没有的值（签名由测试密钥签得对，但 kid 不在表里 → 不验签直接拒）
            var unknownKid = TestLicenses.Sign(TestLicenses.VectorCode, DeviceA, "2027-01-10", 1700000000, kid: "k9");
            var uk = LicenseVerifier.Verify(unknownKid, DeviceA);
            T.Check(!uk.Ok, "未知 kid k9 → 拒");
            T.Contains("k9", uk.Reason, "未知 kid：原因点名 k9");
            T.Contains("公钥表里没有", uk.Reason, "未知 kid：说明不在公钥表");

            // payload 不合法（签名对，字段缺 / 类型错 / expiresOn 不是合法 YYYY-MM-DD）→ 拒
            foreach (var (payloadJson, label) in new[]
                     {
                         ("{\"kid\":\"k1\"}", "只有 kid"),
                         ("not json", "payload 不是 JSON"),
                         ("[1,2,3]", "payload 不是对象"),
                         ("{\"kid\":\"k1\",\"code\":\"" + VecDisplayP + "\",\"deviceId\":\"" + DeviceA + "\",\"expiresOn\":\"2027-01-10\",\"activatedAt\":1700000000}", "缺 iat"),
                         ("{\"kid\":\"k1\",\"code\":\"" + VecDisplayP + "\",\"deviceId\":\"" + DeviceA + "\",\"expiresOn\":\"2027-01-10\",\"iat\":1766000000}", "缺 activatedAt"),
                         ("{\"kid\":\"k1\",\"code\":\"" + VecDisplayP + "\",\"expiresOn\":\"2027-01-10\",\"activatedAt\":1700000000,\"iat\":1766000000}", "缺 deviceId"),
                         ("{\"kid\":\"k1\",\"deviceId\":\"" + DeviceA + "\",\"expiresOn\":\"2027-01-10\",\"activatedAt\":1700000000,\"iat\":1766000000}", "缺 code"),
                         ("{\"kid\":\"k1\",\"code\":\"" + VecDisplayP + "\",\"deviceId\":\"" + DeviceA + "\",\"expiresOn\":\"2027-02-30\",\"activatedAt\":1700000000,\"iat\":1766000000}", "expiresOn 不是真实日期"),
                         ("{\"kid\":\"k1\",\"code\":\"" + VecDisplayP + "\",\"deviceId\":\"" + DeviceA + "\",\"expiresOn\":\"20270210\",\"activatedAt\":1700000000,\"iat\":1766000000}", "expiresOn 不是 YYYY-MM-DD（8 位）"),
                         ("{\"kid\":\"k1\",\"code\":\"" + VecDisplayP + "\",\"deviceId\":\"" + DeviceA + "\",\"expiresOn\":\"明年\",\"activatedAt\":1700000000,\"iat\":1766000000}", "expiresOn 不是日期"),
                         ("{\"kid\":\"k1\",\"code\":\"" + VecDisplayP + "\",\"deviceId\":\"" + DeviceA + "\",\"expiresOn\":\"2027-01-10\",\"activatedAt\":\"1700000000\",\"iat\":1766000000}", "activatedAt 不是数字"),
                         ("{\"kid\":\"k1\",\"code\":\"" + VecDisplayP + "\",\"deviceId\":\"" + DeviceA + "\",\"expiresOn\":\"2027-01-10\",\"activatedAt\":1700000000,\"iat\":\"x\"}", "iat 不是数字"),
                     })
            {
                var lic = TestLicenses.SignRawPayload(payloadJson);
                var r = LicenseVerifier.Verify(lic, DeviceA);
                T.Check(!r.Ok, $"payload 不合法被拒：{label}");
            }

            // 测试密钥签的合法许可串照样能过（后面各分支用例的素材都靠它）
            var mine = TestLicenses.Sign(VecDisplayP, DeviceA, "2027-12-16", 1700000000);
            var m = LicenseVerifier.Verify(mine, DeviceA, VecDisplayP);
            T.Check(m.Ok && m.Payload?.Code == VecDisplayP, "进程内测试密钥签的许可串：验签 + 设备 + 码全过：" + m.Reason);

            // 响应包装：任一不过 → 本地 BAD_RESPONSE（不新增服务端错误码）
            var (rpOk, rpErr) = LicenseVerifier.VerifyResponse("激活", mine, DeviceA, VecDisplayP);
            T.Check(rpErr is null && rpOk?.Code == VecDisplayP, "VerifyResponse：通过时给 payload");
            var (rpBad, rpBadErr) = LicenseVerifier.VerifyResponse("刷新", TestLicenses.FlipSigChar(mine), DeviceA, VecDisplayP);
            T.Check(rpBad is null && rpBadErr is not null && rpBadErr.Code == "BAD_RESPONSE", "VerifyResponse：验签不过报本地 BAD_RESPONSE");
            T.Eq(200, rpBadErr?.HttpStatus ?? 0, "VerifyResponse：本地 BAD_RESPONSE 带 200（沿用现有呈现）");
            T.Contains("服务端刷新响应的许可串无效", rpBadErr?.Message, "VerifyResponse：错误消息沿用现有措辞");
        }
        finally
        {
            Console.SetError(oldErr);
            LicenseVerifier.KeyTableOverride = oldKeys;
            LicenseVerifier.DeviceIdOverride = oldDevice;
        }
    }

    private static void TestCliConfigStorage()
    {
        var path = Path.Combine(_tempRoot, "storage-LICENSE");
        var oldKeys = LicenseVerifier.KeyTableOverride;
        var oldDevice = LicenseVerifier.DeviceIdOverride;
        var oldErr = Console.Error;
        try
        {
            // 1) API.md §9 测试向量：验签通过 → 写入 LICENSE（v:2 明文，许可串原文落盘）→ 读回字段全来自 payload
            LicenseVerifier.KeyTableOverride = TestLicenses.VectorKeys;
            LicenseVerifier.DeviceIdOverride = () => TestLicenses.VectorDevice;
            var vcfg = new CliConfig
            {
                License = new CliConfig.LicenseSection(
                    TestLicenses.VectorLicense, TestLicenses.VectorCode, TestLicenses.VectorExpiresOn, TestLicenses.VectorActivatedAt),
                CheckedAt = 1765432100,
            };
            T.Check(vcfg.Save(path) is null, "测试向量：保存 LICENSE 成功");
            var vtext = File.ReadAllText(path);
            T.Eq("{\"v\":2,\"license\":" + JsonOut.Quote(TestLicenses.VectorLicense)
                    + ",\"check\":{\"at\":1765432100},\"rules\":{\"appliedVersion\":null}}",
                vtext, "测试向量：LICENSE v:2 明文形状逐字一致（v / license / check.at / rules.appliedVersion）");
            var vloaded = CliConfig.Load(path);
            T.Check(vloaded.License is not null, "测试向量：读回许可（验签通过）");
            T.Eq(TestLicenses.VectorLicense, vloaded.License?.Raw, "测试向量：许可串原文原样落盘读回");
            T.Eq(TestLicenses.VectorCode, vloaded.License?.Code, "测试向量：code 来自 payload");
            T.Eq(TestLicenses.VectorExpiresOn, vloaded.License?.ExpiresAt, "测试向量：expiresAt 来自 payload.expiresOn");
            T.Eq(TestLicenses.VectorActivatedAt, vloaded.License?.ActivatedAt ?? 0, "测试向量：activatedAt 来自 payload");
            T.Eq(1765432100L, vloaded.CheckedAt, "测试向量：check.at 读回");
            var vrt = LicenseRuntime.Evaluate(vloaded, "20270109");
            T.Check(vrt.Present && vrt.Valid && !vrt.Trial && vrt.RulesEntitled, "测试向量：到期前一天有效且可更新规则");
            var vrtOn = LicenseRuntime.Evaluate(vloaded, "20270110");
            T.Check(vrtOn.Valid && !vrtOn.Expired && !vrtOn.Trial, "测试向量：到期日当天仍有效");
            var vrtNext = LicenseRuntime.Evaluate(vloaded, "20270111");
            T.Check(vrtNext.Expired && vrtNext.Trial && !vrtNext.RulesEntitled, "测试向量：到期次日回到试用档");

            // 2) 拷到别的机器（验签过但 deviceId 不是本机）→ 按未激活 + stderr 提示（不动文件）
            LicenseVerifier.DeviceIdOverride = () => "another-machine";
            var sw = new StringWriter(); Console.SetError(sw);
            var onOther = CliConfig.Load(path);
            Console.SetError(oldErr);
            T.Check(onOther.License is null, "设备不匹配：按未激活");
            T.Contains("按未激活处理", sw.ToString(), "设备不匹配：stderr 提示按未激活");
            T.Contains("deviceId 与本机不符", sw.ToString(), "设备不匹配：原因");
            T.Eq(vtext, File.ReadAllText(path), "设备不匹配：不改写文件");

            // 3) 读不到设备标识：同样不通过
            LicenseVerifier.DeviceIdOverride = () => null;
            sw = new StringWriter(); Console.SetError(sw);
            var noDev = CliConfig.Load(path);
            Console.SetError(oldErr);
            T.Check(noDev.License is null, "读不到设备标识：按未激活");
            T.Contains("读不到本机设备标识", sw.ToString(), "读不到设备标识：原因");

            // 4) 手改许可串（payload 到期日改晚 / 签名改 1 字符）→ 验签失败按未激活；旧文件不迁移、不回写；
            //    check / rules 是明文段照读（不因许可坏了丢自动检查节流与已应用规则版本）
            LicenseVerifier.DeviceIdOverride = () => TestLicenses.VectorDevice;
            foreach (var (tamperedLic, label) in new[]
                     {
                         (TestLicenses.ReplaceInPayload(TestLicenses.VectorLicense, "2027-01-10", "2029-01-10"), "改 payload 到期日"),
                         (TestLicenses.FlipSigChar(TestLicenses.VectorLicense), "改签名 1 字节"),
                     })
            {
                var tamperedFile = "{\"v\":2,\"license\":" + JsonOut.Quote(tamperedLic)
                                   + ",\"check\":{\"at\":5},\"rules\":{\"appliedVersion\":\"3\"}}";
                File.WriteAllText(path, tamperedFile);
                sw = new StringWriter(); Console.SetError(sw);
                var t = CliConfig.Load(path);
                Console.SetError(oldErr);
                T.Check(t.License is null, $"手改许可串（{label}）：按未激活");
                T.Contains("许可串无效", sw.ToString(), $"手改许可串（{label}）：stderr 提示");
                T.Contains("验签失败", sw.ToString(), $"手改许可串（{label}）：原因验签失败");
                var rt = LicenseRuntime.Evaluate(t, "20261215");
                T.Check(!rt.Present && rt.Trial && !rt.RulesEntitled, $"手改许可串（{label}）：按未激活（试用档 + 不可更新规则）");
                T.Eq(5L, t.CheckedAt, $"手改许可串（{label}）：check.at 明文段照读");
                T.Eq("3", t.RulesAppliedVersion, $"手改许可串（{label}）：rules.appliedVersion 明文段照读");
                T.Eq(tamperedFile, File.ReadAllText(path), $"手改许可串（{label}）：读不改写文件（不迁移不回写）");
            }

            // 5) license 为 null / 缺省 = 未激活（不提示；check / rules 照读）
            var clearedText = "{\"v\":2,\"license\":null,\"check\":{\"at\":7},\"rules\":{\"appliedVersion\":\"3\"}}";
            File.WriteAllText(path, clearedText);
            sw = new StringWriter(); Console.SetError(sw);
            var afterClear = CliConfig.Load(path);
            Console.SetError(oldErr);
            T.Check(afterClear.License is null, "license=null：未激活（deactivate 清后就是这个形态）");
            T.Eq(string.Empty, sw.ToString(), "license=null：不打印提示");
            T.Eq(7L, afterClear.CheckedAt, "license=null：check.at 读回");
            T.Eq("3", afterClear.RulesAppliedVersion, "license=null：appliedVersion 读回");
            T.Check(LicenseRuntime.Evaluate(afterClear, "20261215").Trial, "license=null：试用档");
            File.WriteAllText(path, "{\"v\":2,\"check\":{\"at\":1}}");
            sw = new StringWriter(); Console.SetError(sw);
            var noLicField = CliConfig.Load(path);
            Console.SetError(oldErr);
            T.Check(noLicField.License is null && noLicField.CheckedAt == 1 && sw.ToString().Length == 0,
                "没有 license 字段：未激活、不提示、check.at 照读");

            // 6) 旧 AES 信封（{"v":1,"nonce":…,"data":…}）→ 按未激活；旧文件不迁移、不改写、不自动 refresh
            var aesEnvelope = "{\"v\":1,\"nonce\":\"AAAAAAAAAAAAAAAA\",\"data\":\"BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB\"}\n";
            File.WriteAllText(path, aesEnvelope);
            sw = new StringWriter(); Console.SetError(sw);
            var legacy = CliConfig.Load(path);
            Console.SetError(oldErr);
            T.Check(legacy.License is null && legacy.CheckedAt == 0 && legacy.RulesAppliedVersion is null,
                "旧 AES 信封 v:1：按未激活（空配置）");
            T.Contains("按未激活处理", sw.ToString(), "旧 AES 信封：stderr 提示");
            T.Check(LicenseRuntime.Evaluate(legacy, "20261215").Trial, "旧 AES 信封：试用档（不自动 refresh，也不回写）");
            T.Eq(aesEnvelope, File.ReadAllText(path), "旧 AES 信封：不改写文件（不迁移）");

            // 7) 更早的明文格式（没有 v、license 是对象）→ 不认，按未激活
            var legacyPlain = "{\"license\":{\"code\":\"" + VecDisplayP
                              + "\",\"expiresAt\":\"2099-12-31\",\"activatedAt\":1765432100},\"check\":{\"at\":7},\"rules\":{\"appliedVersion\":\"3\"}}\n";
            File.WriteAllText(path, legacyPlain);
            sw = new StringWriter(); Console.SetError(sw);
            var plain = CliConfig.Load(path);
            Console.SetError(oldErr);
            T.Check(plain.License is null, "旧明文格式（无 v）：按未激活");
            T.Contains("按未激活处理", sw.ToString(), "旧明文格式：stderr 提示");
            T.Eq(legacyPlain, File.ReadAllText(path), "旧明文格式：不改写文件");

            // 8) 不认识的 v（3）/ 坏 JSON / 根不是对象 → 按未激活 + 提示，不改写
            foreach (var (badText, label) in new[]
                     {
                         ("not json", "坏 JSON"),
                         ("[]", "根不是 JSON 对象"),
                         ("{\"v\":3,\"license\":\"PZL1.x.y\"}", "不认识的 v:3"),
                     })
            {
                File.WriteAllText(path, badText);
                sw = new StringWriter(); Console.SetError(sw);
                var b = CliConfig.Load(path);
                Console.SetError(oldErr);
                T.Check(b.License is null, $"{label}：按未激活");
                T.Contains("按未激活处理", sw.ToString(), $"{label}：stderr 提示");
                T.Eq(badText, File.ReadAllText(path), $"{label}：不改写文件");
            }

            // 9) v:2 但 license 不是字符串（畸形）→ 按未激活 + 提示
            var malformed = "{\"v\":2,\"license\":{\"code\":\"" + VecDisplayP + "\"}}";
            File.WriteAllText(path, malformed);
            sw = new StringWriter(); Console.SetError(sw);
            var badLic = CliConfig.Load(path);
            Console.SetError(oldErr);
            T.Check(badLic.License is null, "v:2 但 license 是对象：按未激活");
            T.Contains("许可串无效", sw.ToString(), "v:2 但 license 是对象：stderr 提示");

            // 10) 文件不存在 → 空配置、不提示
            var missing = Path.Combine(_tempRoot, "no-such-LICENSE");
            sw = new StringWriter(); Console.SetError(sw);
            var none = CliConfig.Load(missing);
            Console.SetError(oldErr);
            T.Check(none.License is null && none.CheckedAt == 0 && none.RulesAppliedVersion is null && sw.ToString().Length == 0,
                "LICENSE 不存在：空配置、不提示");
        }
        finally
        {
            Console.SetError(oldErr);
            LicenseVerifier.KeyTableOverride = oldKeys;
            LicenseVerifier.DeviceIdOverride = oldDevice;
        }
    }

    private static void TestLicenseInvalidator()
    {
        // 要清：四类失效码
        foreach (var code in new[] { "LICENSE_DEVICE_MISMATCH", "LICENSE_NOT_ACTIVATED", "LICENSE_DEACTIVATED", "LICENSE_INVALID" })
            T.Check(LicenseInvalidator.ShouldClear(code), $"要清：{code}");
        // 不清：到期 / 限速 / 服务端忙 / 网络 / 其它
        foreach (var code in new[] { "LICENSE_EXPIRED", "RATE_LIMITED", "SERVER_BUSY", "NETWORK", "LICENSE_IN_USE", "LICENSE_NOT_OWNER", "HTTP_500", "DEVICE_ID", null, "" })
            T.Check(!LicenseInvalidator.ShouldClear(code), $"不清：{code ?? "<null>"}");

        var oldErr = Console.Error;

        // 普通文本模式：清 + stderr 一行提示；不动 appliedVersion / check.at
        var path = Path.Combine(_tempRoot, "invalidator-LICENSE");
        var cfg = new CliConfig
        {
            License = TestLicenses.Section(VecDisplayP, "2027-12-16", 1700000000, DeviceA),
            CheckedAt = 123,
            RulesAppliedVersion = "5",
        };
        var sw = new StringWriter();
        bool cleared;
        Console.SetError(sw);
        try { (cleared, _) = LicenseInvalidator.Clear(cfg, "LICENSE_DEVICE_MISMATCH", "该激活码在另一台设备上激活", silent: false); }
        finally { Console.SetError(oldErr); }
        T.Check(cleared && cfg.License is null, "DEVICE_MISMATCH：清本地许可");
        T.Eq("提示：激活状态已失效（该激活码在另一台设备上激活），本机许可已清除，请重新激活。",
            sw.ToString().Trim(), "文本模式打一行清除提示");
        T.Check(cfg.Save(path) is null, "清后保存成功");
        var saved = File.ReadAllText(path);
        T.Contains("\"v\":2", saved, "落盘为明文 v:2 配置");
        T.Contains("\"license\":null", saved, "清除后 license 落成 null");
        T.NotContains("PZL1.", saved, "清除后文件里没有许可串");
        T.NotContains(VecDisplayP, saved, "明文文件里没有展示码字面量");
        var afterClear = CliConfig.Load(path);
        T.Check(afterClear.License is null, "读回 license 为 null");
        T.Eq("5", afterClear.RulesAppliedVersion, "清除不动 rules.appliedVersion");
        T.Eq(123L, afterClear.CheckedAt, "清除不动 check.at");

        // 不该清的码：不改 cfg、不打印
        var keep = new CliConfig { License = TestLicenses.Section(VecDisplayP, "2027-12-16", 1700000000, DeviceA) };
        foreach (var code in new[] { "LICENSE_EXPIRED", "RATE_LIMITED", "SERVER_BUSY", "NETWORK" })
        {
            var outSw = new StringWriter();
            Console.SetError(outSw);
            try { (cleared, _) = LicenseInvalidator.Clear(keep, code, "服务端消息", silent: false); }
            finally { Console.SetError(oldErr); }
            T.Check(!cleared && keep.License is not null && outSw.ToString().Length == 0, $"{code}：不清本地许可不打印");
        }

        // 已无本地许可：什么都不做、不打印
        var empty = new CliConfig();
        var emptySw = new StringWriter();
        Console.SetError(emptySw);
        try { (cleared, _) = LicenseInvalidator.Clear(empty, "LICENSE_DEVICE_MISMATCH", "设备不符", silent: false); }
        finally { Console.SetError(oldErr); }
        T.Check(!cleared && emptySw.ToString().Length == 0, "本地本就无许可：不打印");

        // --json / --out（silent）：只静默清，不打印
        var silentCfg = new CliConfig { License = TestLicenses.Section(VecDisplayP, "2027-12-16", 1700000000, DeviceA) };
        var silentSw = new StringWriter();
        Console.SetError(silentSw);
        try { (cleared, _) = LicenseInvalidator.Clear(silentCfg, "LICENSE_DEVICE_MISMATCH", "设备不符", silent: true); }
        finally { Console.SetError(oldErr); }
        T.Check(cleared && silentCfg.License is null && silentSw.ToString().Length == 0, "silent 模式静默清除不打印");
    }

    // ---------------- client version gate ----------------

    private static void TestVersionChain()
    {
        var dataRoot = Path.Combine(_tempRoot, "gate-root");
        Directory.CreateDirectory(dataRoot);
        var explicitExe = Path.Combine(_tempRoot, "exe-explicit", "Panz.exe");
        var jsonExe = Path.Combine(_tempRoot, "exe-json", "Panz.exe");
        var regDir = Path.Combine(_tempRoot, "exe-reg");
        var regExe = Path.Combine(regDir, "Panz.exe");
        var defExe = Path.Combine(_tempRoot, "exe-default", "Panz.exe");

        var versions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [explicitExe] = "0.3.0.0",
            [jsonExe] = "0.2.1.0",
            [regExe] = "0.2.0.0",
            [defExe] = "0.1.0.0",
        };
        string? Read(string p) => versions.TryGetValue(p, out var v) ? v : null;

        // 1) --panz-exe
        var r1 = ClientVersionGate.Resolve(explicitExe, dataRoot, () => regDir, Read, defExe);
        T.Eq("--panz-exe", r1.Info?.Source, "四级链：--panz-exe 优先");
        T.Eq("0.3.0.0", r1.Info?.Version, "四级链：读到的 FileVersion");

        // --panz-exe 给了但读不到 → 直接报错，不往下溜
        var r1bad = ClientVersionGate.Resolve(Path.Combine(_tempRoot, "nope", "Panz.exe"), dataRoot, () => regDir, Read, defExe);
        T.Check(r1bad.Info is null && r1bad.Error!.Contains("--panz-exe"), "--panz-exe 读不到直接报错");

        // 2) client.json
        File.WriteAllText(Path.Combine(dataRoot, "client.json"), "{\"exe\":\"" + jsonExe.Replace("\\", "\\\\") + "\",\"version\":\"0.2.1\"}");
        var r2 = ClientVersionGate.Resolve(null, dataRoot, () => regDir, Read, defExe);
        T.Eq("client.json", r2.Info?.Source, "四级链：client.json");
        T.Eq("0.2.1.0", r2.Info?.Version, "client.json 的 exe 版本");

        // 3) 注册表（client.json 指向的 exe 读不到 → 继续往下）
        File.WriteAllText(Path.Combine(dataRoot, "client.json"), "{\"exe\":\"C:\\\\gone\\\\Panz.exe\"}");
        var r3 = ClientVersionGate.Resolve(null, dataRoot, () => regDir, Read, defExe);
        T.Eq("registry", r3.Info?.Source, "四级链：注册表 InstallLocation");
        T.Eq("0.2.0.0", r3.Info?.Version, "注册表路径的 exe 版本");

        // 4) 默认路径
        var r4 = ClientVersionGate.Resolve(null, dataRoot, () => null, Read, defExe);
        T.Eq("default", r4.Info?.Source, "四级链：默认路径");
        T.Eq("0.1.0.0", r4.Info?.Version, "默认路径的 exe 版本");

        // 全读不到 → 报错不猜
        var r5 = ClientVersionGate.Resolve(null, dataRoot, () => null, Read, Path.Combine(_tempRoot, "nope2", "Panz.exe"));
        T.Check(r5.Info is null && r5.Error!.Contains("读取客户端版本失败（不猜）"), "四级链全失败报错不猜");

        // 注册表抛异常也按读不到处理
        var r6 = ClientVersionGate.Resolve(null, dataRoot, () => throw new UnauthorizedAccessException("deny"), Read, defExe);
        T.Eq("default", r6.Info?.Source, "注册表异常时落到默认路径");
    }

    private static void TestVersionCompare()
    {
        T.Check(ClientVersionGate.IsBelow("0.0.5", "0.1.0", out _), "0.0.5 < 0.1.0");
        T.Check(!ClientVersionGate.IsBelow("0.1.0", "0.1.0", out _), "0.1.0 == 0.1.0 不算低");
        T.Check(!ClientVersionGate.IsBelow("0.2.0", "0.1.0", out _), "0.2.0 > 0.1.0");
        T.Check(ClientVersionGate.TryParseVersion("1.2.3.4", out var v) && v.Major == 1 && v.Build == 3, "解析 4 段版本");
        T.Check(!ClientVersionGate.TryParseVersion("abc", out _), "非法版本号");
    }

    // ---------------- rules manifest / pack ----------------

    private static void TestManifestParse()
    {
        var sha = new string('a', 64);
        var ok = "{\"version\":\"1\",\"pkg\":\"rules-1\",\"v\":7,\"minClient\":\"0.1.0\",\"files\":[" +
                 "{\"name\":\"fingerprints.json\",\"sha256\":\"" + sha + "\",\"url\":\"https://panz.winshir.com/rules/2026-12-17/fingerprints.json\"}]}";
        var err = RulePack.TryParseManifest(ok, out var manifest);
        T.Check(err is null && manifest is not null, "合法清单解析");
        T.Eq("rules-1", manifest?.Pkg, "清单 pkg");
        T.Eq(7, manifest?.V ?? -1, "清单 v");
        T.Eq("0.1.0", manifest?.MinClient, "清单 minClient");
        T.Eq(1, manifest?.Files.Count ?? -1, "清单 files 数");
        T.Check(manifest is not null && PanzApi.ValidateManifestFiles(manifest) is null, "静态站清单 files[].url 通过白名单");

        var bads = new Dictionary<string, string>
        {
            ["非 JSON"] = "not json",
            ["缺 version"] = "{\"pkg\":\"p\",\"v\":1,\"minClient\":\"0.1.0\",\"files\":[]}",
            ["缺 pkg"] = "{\"version\":\"1\",\"v\":1,\"minClient\":\"0.1.0\",\"files\":[]}",
            ["缺 minClient"] = "{\"version\":\"1\",\"pkg\":\"p\",\"v\":1,\"files\":[]}",
            ["v 非整数"] = "{\"version\":\"1\",\"pkg\":\"p\",\"v\":\"7\",\"minClient\":\"0.1.0\",\"files\":[]}",
            ["files 空"] = "{\"version\":\"1\",\"pkg\":\"p\",\"v\":1,\"minClient\":\"0.1.0\",\"files\":[]}",
            ["sha 非法"] = "{\"version\":\"1\",\"pkg\":\"p\",\"v\":1,\"minClient\":\"0.1.0\",\"files\":[{\"name\":\"fingerprints.json\",\"sha256\":\"xyz\",\"url\":\"https://x\"}]}",
            ["重复文件名"] = "{\"version\":\"1\",\"pkg\":\"p\",\"v\":1,\"minClient\":\"0.1.0\",\"files\":[" +
                           "{\"name\":\"fingerprints.json\",\"sha256\":\"" + sha + "\",\"url\":\"https://x\"}," +
                           "{\"name\":\"fingerprints.json\",\"sha256\":\"" + sha + "\",\"url\":\"https://y\"}]}",
        };
        foreach (var (name, json) in bads)
            T.Check(RulePack.TryParseManifest(json, out _) is not null, $"坏清单被拒：{name}");
    }

    private static void TestRulePackInstall()
    {
        var dir = Path.Combine(_tempRoot, "rules-install");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "fingerprints.json"), "OLD-FP");

        var fp = Encoding.UTF8.GetBytes("{\"new\":\"fp\"}");
        var goodFp = new RulePackFile("fingerprints.json", RulePack.Sha256Hex(fp), "https://x/f");

        // 白名单外文件名被拒，现有文件不动（2026-12-26 起旧 rule-tables.json 也不在白名单里）
        var evilBytes = Encoding.UTF8.GetBytes("x");
        var evilFile = new RulePackFile("..\\evil.json", RulePack.Sha256Hex(evilBytes), "https://x/e");
        var evil = RulePack.Install(dir, [(evilFile, evilBytes)]);
        T.Contains("白名单", evil, "白名单外文件名被拒");
        T.Eq("OLD-FP", File.ReadAllText(Path.Combine(dir, "fingerprints.json")), "拒绝后现有文件不变");
        var legacy = RulePack.Install(dir, [(new RulePackFile("rule-tables.json", RulePack.Sha256Hex(evilBytes), "https://x/t"), evilBytes)]);
        T.Contains("白名单", legacy, "旧 rule-tables.json 不再接受");

        // sha 不匹配：不写
        var badSha = new RulePackFile("fingerprints.json", new string('0', 64), "https://x/f");
        var errSha = RulePack.Install(dir, [(badSha, fp)]);
        T.Contains("sha256", errSha, "sha256 不匹配被拒");
        T.Eq("OLD-FP", File.ReadAllText(Path.Combine(dir, "fingerprints.json")), "sha 失败后 fp 不变");

        // 成功：原子替换
        var errOk = RulePack.Install(dir, [(goodFp, fp)]);
        T.Check(errOk is null, "合法规则包安装成功：" + errOk);
        T.Eq("{\"new\":\"fp\"}", File.ReadAllText(Path.Combine(dir, "fingerprints.json")), "fp 已替换");
        var leftovers = Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(x => x).ToArray();
        T.Eq("fingerprints.json", string.Join(",", leftovers), "没有残留临时文件 / 备份");

        // FileReplace：客户端更新 exe 也走这里 —— 哈希不符不覆盖，成功才换名
        var fr = Path.Combine(_tempRoot, "file-replace.bin");
        File.WriteAllBytes(fr, [1, 2, 3]);
        T.Contains("sha256", FileReplace.Write(fr, [4, 5, 6], new string('0', 64)), "FileReplace sha 不匹配报错");
        T.Check(File.ReadAllBytes(fr).SequenceEqual(new byte[] { 1, 2, 3 }), "FileReplace sha 失败不覆盖");
        T.Check(FileReplace.Write(fr, [4, 5, 6], RulePack.Sha256Hex(new byte[] { 4, 5, 6 })) is null, "FileReplace 成功写入");
        T.Check(File.ReadAllBytes(fr).SequenceEqual(new byte[] { 4, 5, 6 }), "FileReplace 内容已替换");
    }

    private static void TestStaticUrlWhitelist()
    {
        T.Check(PanzApi.IsAllowedStaticUrl("https://panz.winshir.com/rules/manifest.json"), "允许静态站清单地址");
        T.Check(PanzApi.IsAllowedStaticUrl("https://panz.winshir.com/rules/2026-12-17/fingerprints.json"), "允许静态站多级路径");
        T.Check(PanzApi.IsAllowedStaticUrl("https://PANZ.winshir.com/rules/x.json"), "主机大小写不敏感");
        var bad = new[]
        {
            "https://evil.example/rules/a.json",
            "https://panz.winshir.com.evil.example/rules/a.json",
            "https://panz.winshir.com@evil.example/rules/a.json",
            "https://panzapi.winshir.com/rules/pack/rule-tables.json",   // 旧接口主机
            "http://panz.winshir.com/rules/a.json",
            "https://panz.winshir.com:8443/rules/a.json",
            "https://panz.winshir.com:443/rules/a.json",
            "https://other.winshir.com/rules/a.json",
            "/rules/a.json",
            "//panz.winshir.com/rules/a.json",
            "rules/a.json",
            "",
            null,
        };
        foreach (var u in bad)
            T.Check(!PanzApi.IsAllowedStaticUrl(u), $"静态站白名单拒绝：{u ?? "<null>"}");
    }

    private static async Task TestStaticManifestAndPack()
    {
        // 注意：PanzApi 的 baseUrl 故意给别的值，证明规则清单/包不用它、固定静态站
        var handler = new FakeHandler();
        var api = new PanzApi(new HttpClient(handler), "https://panzapi.test");

        // 清单：固定 https://panz.winshir.com/rules/manifest.json，带 X-Panz-License + X-Panz-Device
        handler.Responder = _ => FakeHandler.Json("{\"version\":\"1\",\"pkg\":\"p\",\"v\":1,\"minClient\":\"0.1.0\",\"files\":[]}");
        var (json, err) = await api.GetManifestAsync(VecDisplayP, DeviceA, CancellationToken.None);
        T.Check(err is null && json is not null, "清单请求成功");
        T.Eq(1, handler.Requests.Count, "清单只发一条请求");
        var mreq = handler.Requests[0];
        T.Eq("https://panz.winshir.com/rules/manifest.json", mreq.RequestUri!.ToString(), "清单固定请求 panz.winshir.com/rules/manifest.json");
        T.Eq("panz.winshir.com", mreq.RequestUri!.Host, "清单请求主机");
        T.Eq(VecDisplayP, mreq.Headers.GetValues("X-Panz-License").First(), "清单请求带 X-Panz-License");
        T.Eq(DeviceA, mreq.Headers.GetValues("X-Panz-Device").First(), "清单请求带 X-Panz-Device");

        // 拿不到设备标识：不发请求、报 DEVICE_ID、不清本地许可
        handler.Requests.Clear();
        handler.Responder = _ => throw new InvalidOperationException("缺设备标识不该发请求");
        foreach (var blank in new[] { null, "", "   " })
        {
            var (j2, e2) = await api.GetManifestAsync(VecDisplayP, blank!, CancellationToken.None);
            T.Check(j2 is null && e2 is not null && e2.Code == "DEVICE_ID", $"清单缺设备标识不发请求（DEVICE_ID）：{blank ?? "<null>"}");
        }
        var (b2, pe2) = await api.GetPackByUrlAsync(VecDisplayP, " ", "https://panz.winshir.com/rules/2026-12-17/rule-tables.json", CancellationToken.None);
        T.Check(b2 is null && pe2 is not null && pe2.Code == "DEVICE_ID", "包下载缺设备标识不发请求（DEVICE_ID）");
        T.Eq(0, handler.Requests.Count, "缺设备标识一个请求都不发");

        // 外域 / 相对包地址：拒绝且一个请求都不发（激活码不外泄）
        handler.Responder = _ => throw new InvalidOperationException("外域/相对地址不该发出请求");
        var rejected = new[]
        {
            "https://evil.example/rules/rule-tables.json",
            "https://panzapi.winshir.com/rules/pack/rule-tables.json",
            "http://panz.winshir.com/rules/rule-tables.json",
            "/rules/rule-tables.json",
            "//evil.example/rule-tables.json",
            "https://panz.winshir.com@evil.example/rules/rule-tables.json",
        };
        foreach (var url in rejected)
        {
            var (badBytes, badFail) = await api.GetPackByUrlAsync(VecDisplayP, DeviceA, url, CancellationToken.None);
            T.Check(badBytes is null && badFail is not null && badFail.Code == "BAD_MANIFEST",
                $"外域/相对包地址被拒（BAD_MANIFEST）：{url}");
        }
        T.Eq(0, handler.Requests.Count, "被拒的包地址不发出任何请求");

        // 合法静态站包地址：照常请求并带激活码 + 设备头
        const string goodUrl = "https://panz.winshir.com/rules/2026-12-17/rule-tables.json";
        handler.Responder = req => req.RequestUri!.AbsolutePath == "/rules/2026-12-17/rule-tables.json"
            ? FakeHandler.Bytes([1, 2, 3])
            : new HttpResponseMessage(HttpStatusCode.NotFound);
        var (bytes, fail) = await api.GetPackByUrlAsync(VecDisplayP, DeviceA, goodUrl, CancellationToken.None);
        T.Check(fail is null && bytes is not null && bytes.SequenceEqual(new byte[] { 1, 2, 3 }), "静态站包地址下载成功");
        T.Eq(1, handler.Requests.Count, "合法包地址发一条请求");
        T.Eq(goodUrl, handler.Requests[0].RequestUri!.ToString(), "包请求 URL 取清单 files[].url");
        T.Eq(VecDisplayP, handler.Requests[0].Headers.GetValues("X-Panz-License").First(), "包请求带 X-Panz-License");
        T.Eq(DeviceA, handler.Requests[0].Headers.GetValues("X-Panz-Device").First(), "包请求带 X-Panz-Device");
    }

    // 原「install-prompt.txt 正文」用例：那份静态提示词已随站点迁到 site/（本轮内容原样不动），
    // 不再由 client 仓库分发 / 校验；这里改成校验随 CLI 源码一起公开的 docs/CLI.md 在位、
    // 覆盖单测入口且不含本机用户路径（三条判据数量与原来一致）。
    private static void TestCliDocs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Panz.sln")))
            dir = dir.Parent;
        T.Check(dir is not null, "从测试输出目录能找到 client 仓库根");
        var path = dir is null ? string.Empty : Path.Combine(dir.FullName, "docs", "CLI.md");
        T.Check(File.Exists(path), "client/docs/CLI.md 存在");
        var text = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        T.Check(text.Contains("Panz.Cli.Tests", StringComparison.Ordinal)
                && !text.Contains("C:" + (char)92 + "Users" + (char)92, StringComparison.OrdinalIgnoreCase),
            "docs/CLI.md 有单测入口且无本机用户绝对路径");
    }

    // ---------------- rules update 分支 ----------------

    private static string ManifestJson(string minClient, params (string Name, string Url, string Sha)[] files)
    {
        var sb = new StringBuilder();
        sb.Append("{\"version\":\"1\",\"pkg\":\"rules-test\",\"v\":7,\"minClient\":").Append(JsonOut.Quote(minClient)).Append(",\"files\":[");
        for (var i = 0; i < files.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"name\":").Append(JsonOut.Quote(files[i].Name))
              .Append(",\"sha256\":").Append(JsonOut.Quote(files[i].Sha))
              .Append(",\"url\":").Append(JsonOut.Quote(files[i].Url)).Append('}');
        }
        return sb.Append("]}").ToString();
    }

    /// <summary>
    /// 本地已激活配置（<c>expiresAt</c> 形如 YYYY-MM-DD）：用进程内测试私钥签一个许可串
    /// （deviceId = <see cref="DeviceA"/>，kid k1 = <see cref="TestLicenses.TestKeys"/> 那把测试公钥）。
    /// 只是内存里的 <see cref="CliConfig"/>；要落盘再读回的用例必须走 <c>Save</c> + <c>Load</c>（读时真验签）。
    /// </summary>
    private static CliConfig CfgFor(string expiresAtIso, string code = VecDisplayP)
        => new() { License = TestLicenses.Section(code, expiresAtIso, 1700000000, DeviceA) };

    private static string FreshRulesDir(string tag)
    {
        var dir = Path.Combine(_tempRoot, "rules-" + tag + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task TestPanzApiBranches()
    {
        var handler = new FakeHandler();
        var api = new PanzApi(new HttpClient(handler), "https://panzapi.test");

        // 激活成功：200 只认 license 字段（许可串原样返回，不解析旧明文三字段），请求体带 code + deviceId
        handler.Requests.Clear();
        string? seenBody = null;
        handler.Responder = req =>
        {
            if (req.RequestUri!.AbsolutePath == "/license/activate" && req.Content is not null)
                seenBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return FakeHandler.Json("{\"license\":" + JsonOut.Quote(TestLicenses.VectorLicense) + "}");
        };
        var (ok, fail) = await api.ActivateAsync(VecDisplayP, DeviceA, CancellationToken.None);
        T.Check(fail is null && ok is not null, "激活 200 解析成功");
        T.Eq(TestLicenses.VectorLicense, ok?.License, "激活响应取 license 字段原文");
        T.Check(seenBody is not null && seenBody.Contains(VecDisplayP) && seenBody.Contains(DeviceA), "激活请求体带 code + deviceId");
        T.Check(handler.Requests[0].RequestUri!.AbsolutePath == "/license/activate", "激活走 POST /license/activate");
        T.Check(handler.Requests[0].Method == HttpMethod.Post, "激活方法是 POST");

        // 刷新 200 与激活同一形状：只含 license
        handler.Responder = _ => FakeHandler.Json("{\"license\":" + JsonOut.Quote(TestLicenses.VectorLicense) + "}");
        var (rOk, rFail) = await api.RefreshAsync(VecDisplayP, DeviceA, CancellationToken.None);
        T.Check(rFail is null && rOk?.License == TestLicenses.VectorLicense, "刷新 200 只认 license 字段");

        // 旧版明文响应（code / expiresOn / activatedAt，没有 license）→ BAD_RESPONSE，不做兼容
        handler.Responder = req => FakeHandler.Json("{\"code\":\"" + VecDisplayP + "\",\"expiresOn\":\"2027-12-16\",\"activatedAt\":1765432100}");
        var (rOld, fOld) = await api.ActivateAsync(VecDisplayP, DeviceA, CancellationToken.None);
        T.Check(rOld is null && fOld is not null && fOld.Code == "BAD_RESPONSE", "旧明文响应（无 license）报 BAD_RESPONSE");
        T.Contains("license", fOld?.Message, "旧明文响应：原因说缺 license");
        var (rOldRef, fOldRef) = await api.RefreshAsync(VecDisplayP, DeviceA, CancellationToken.None);
        T.Check(rOldRef is null && fOldRef is not null && fOldRef.Code == "BAD_RESPONSE", "刷新旧明文响应（无 license）报 BAD_RESPONSE");

        // license 缺失 / null / 空串 / 不是字符串 → BAD_RESPONSE
        foreach (var body in new[] { "{}", "{\"license\":null}", "{\"license\":\"\"}", "{\"license\":123}", "[]" })
        {
            handler.Responder = _ => FakeHandler.Json(body);
            var (rBadLic, fBadLic) = await api.ActivateAsync(VecDisplayP, DeviceA, CancellationToken.None);
            T.Check(rBadLic is null && fBadLic is not null && fBadLic.Code == "BAD_RESPONSE", $"坏 license 响应报 BAD_RESPONSE：{body}");
        }

        // 已被使用 / 坏码 / 过期 / 缺设备：错误码与消息原样返回
        foreach (var (status, code, message) in new[]
                 {
                     (HttpStatusCode.Conflict, "LICENSE_IN_USE", "激活码已在其他设备激活"),
                     (HttpStatusCode.Unauthorized, "LICENSE_INVALID", "激活码无效"),
                     (HttpStatusCode.Forbidden, "LICENSE_EXPIRED", "激活码已过期"),
                     (HttpStatusCode.BadRequest, "LICENSE_DEVICE_MISSING", "缺 deviceId"),
                 })
        {
            handler.Responder = _ => FakeHandler.Error(status, code, message);
            var (r, f) = await api.ActivateAsync(VecDisplayP, DeviceA, CancellationToken.None);
            T.Check(r is null && f is not null && f.Code == code, $"激活错误分支：{code}");
            T.Eq(message, f?.Message, $"激活错误消息透传：{code}");
            T.Eq((int)status, f?.HttpStatus ?? 0, $"激活错误状态码：{code}");
        }

        // 网络异常 → NETWORK（不改本地由调用方保证：失败不 Save）
        handler.Responder = _ => throw new HttpRequestException("connection refused");
        var (rNet, fNet) = await api.ActivateAsync(VecDisplayP, DeviceA, CancellationToken.None);
        T.Check(rNet is null && fNet is not null && fNet.Code == "NETWORK", "激活网络异常归 NETWORK");
        T.Contains("连不上服务端", fNet?.Message, "网络错误说明");

        // 取消激活：成功 / 非本人取消 / 未登记 / 已取消 / 查无此码
        handler.Responder = _ => FakeHandler.Json("{\"released\":true}");
        T.Check(await api.DeactivateAsync(VecDisplayP, DeviceA, CancellationToken.None) is null, "取消激活 200 成功");

        handler.Responder = _ => FakeHandler.Error(HttpStatusCode.Forbidden, "LICENSE_NOT_OWNER", "激活码在其他设备上激活，不能在此取消");
        var dFail = await api.DeactivateAsync(VecDisplayP, "device-hash-B", CancellationToken.None);
        T.Check(dFail is not null && dFail.Code == "LICENSE_NOT_OWNER", "取消激活 403 NOT_OWNER 透传");
        T.Contains("不能在此取消", dFail?.Message, "取消激活错误消息透传");

        handler.Responder = _ => FakeHandler.Error(HttpStatusCode.Forbidden, "LICENSE_NOT_ACTIVATED", "激活码尚未激活");
        var dFail2 = await api.DeactivateAsync(VecDisplayP, DeviceA, CancellationToken.None);
        T.Check(dFail2 is not null && dFail2.Code == "LICENSE_NOT_ACTIVATED", "取消激活 403 NOT_ACTIVATED 透传");

        handler.Responder = _ => FakeHandler.Error(HttpStatusCode.Forbidden, "LICENSE_DEACTIVATED", "激活码已取消激活");
        var dFail3 = await api.DeactivateAsync(VecDisplayP, DeviceA, CancellationToken.None);
        T.Check(dFail3 is not null && dFail3.Code == "LICENSE_DEACTIVATED", "取消激活 403 DEACTIVATED 透传");

        handler.Responder = _ => FakeHandler.Error(HttpStatusCode.NotFound, "LICENSE_NOT_FOUND", "激活码不存在");
        var dFail4 = await api.DeactivateAsync(VecDisplayP, DeviceA, CancellationToken.None);
        T.Check(dFail4 is not null && dFail4.Code == "LICENSE_NOT_FOUND", "取消激活 404 NOT_FOUND 透传");

        // 非 JSON 错误体 / 200 但响应坏：优雅报错不抛
        handler.Responder = _ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html>502</html>", Encoding.UTF8, "text/html"),
        };
        var (rBad, fBad) = await api.ActivateAsync(VecDisplayP, DeviceA, CancellationToken.None);
        T.Check(rBad is null && fBad is not null && fBad.Code == "HTTP_502", "非 JSON 错误体按 HTTP 状态报");

        handler.Responder = _ => FakeHandler.Json("{\"unexpected\":true}");
        var (rBroken, fBroken) = await api.ActivateAsync(VecDisplayP, DeviceA, CancellationToken.None);
        T.Check(rBroken is null && fBroken is not null && fBroken.Code == "BAD_RESPONSE", "激活响应缺字段报 BAD_RESPONSE");
        var dBroken = await api.DeactivateAsync(VecDisplayP, DeviceA, CancellationToken.None);
        T.Check(dBroken is not null && dBroken.Code == "BAD_RESPONSE", "取消响应未确认释放报 BAD_RESPONSE");
    }

    private static async Task TestActivateBranches()
    {
        var handler = new FakeHandler();
        var api = new PanzApi(new HttpClient(handler), "https://panzapi.test");
        static string LicBody(string license) => "{\"license\":" + JsonOut.Quote(license) + "}";

        // 带 stderr 捕获的调用助手（activate 的流程核心可注入设备标识与 API）
        async Task<(ActivateOutcome Result, string Err)> RunActivateAsync(
            string rawCode, PanzApi theApi, Func<(string? DeviceId, string? Error)>? device = null)
        {
            var oldErr = Console.Error;
            var sw = new StringWriter();
            Console.SetError(sw);
            try
            {
                var res = await ActivateCore.RunAsync(rawCode, device ?? (() => (DeviceA, null)), theApi, CancellationToken.None);
                return (res, sw.ToString());
            }
            finally
            {
                Console.SetError(oldErr);
            }
        }

        // ① 激活码格式非法：不发请求、不写 LICENSE
        ResetLocalConfig();
        {
            handler.Requests.Clear();
            var (r, err) = await RunActivateAsync("P-7K3M-9Q2X-4TRD-8VWI", api);
            T.Check(!r.Ok && r.Code == "LICENSE_FORMAT", "activate 格式非法：报 LICENSE_FORMAT");
            T.Contains("激活码格式无效", r.Message, "activate 格式非法：文案不变");
            T.Eq(0, handler.Requests.Count, "activate 格式非法：不发请求");
            T.Eq(0, err.Length, "activate core 不自己打印（由命令入口打一行）");
            T.Check(!File.Exists(CliConfig.FilePath), "activate 格式非法：不建 LICENSE");
        }

        // ② 拿不到设备标识：不发请求、不写 LICENSE
        {
            handler.Requests.Clear();
            var (r, _) = await RunActivateAsync(VecDisplayP, api, () => (null, "读取 MachineGuid 失败：拒绝访问"));
            T.Check(!r.Ok && r.Code == "DEVICE_ID", "activate 设备标识缺失：报 DEVICE_ID");
            T.Contains("读取 MachineGuid 失败", r.Message, "activate 设备标识缺失：原样报设备错误");
            T.Eq(0, handler.Requests.Count, "activate 设备标识缺失：不发请求");
            T.Check(!File.Exists(CliConfig.FilePath), "activate 设备标识缺失：不建 LICENSE");
        }

        // ③ 服务端拒绝（已被使用 / 无效 / 过期）：错误码透传，本地不动
        foreach (var (status, code, message) in new[]
                 {
                     (HttpStatusCode.Conflict, "LICENSE_IN_USE", "激活码已在其他设备激活"),
                     (HttpStatusCode.Unauthorized, "LICENSE_INVALID", "激活码无效"),
                     (HttpStatusCode.Forbidden, "LICENSE_EXPIRED", "激活码已过期"),
                 })
        {
            handler.Responder = _ => FakeHandler.Error(status, code, message);
            var (r, _) = await RunActivateAsync(VecDisplayP, api);
            T.Check(!r.Ok && r.Code == code, $"activate 服务端拒绝透传：{code}");
            T.Contains("激活失败", r.Message, $"activate 服务端拒绝：失败行带「激活失败」");
            T.Contains(code, r.Message, $"activate 服务端拒绝：失败行带错误码 {code}");
            T.Check(!File.Exists(CliConfig.FilePath), $"activate 服务端拒绝（{code}）：不建 LICENSE");
        }

        // ④ 200 但许可串验签不过：本地原本没有许可 → 报 BAD_RESPONSE，且不写本地 LICENSE
        ResetLocalConfig();
        {
            handler.Responder = _ => FakeHandler.Json(LicBody(
                TestLicenses.FlipSigChar(TestLicenses.Sign(VecDisplayP, DeviceA, "2099-12-31", 1800000000))));
            var (r, _) = await RunActivateAsync(VecDisplayP, api);
            T.Check(!r.Ok && r.Code == "BAD_RESPONSE", "activate 验签失败（本地原本没许可）：报 BAD_RESPONSE");
            T.Contains("激活失败", r.Message, "activate 验签失败：失败行带「激活失败」");
            T.Contains("BAD_RESPONSE", r.Message, "activate 验签失败：失败行带本地错误码 BAD_RESPONSE");
            T.Contains("验签失败", r.Message, "activate 验签失败：原因验签失败");
            T.Contains("服务端激活响应的许可串无效", r.Message, "activate 验签失败：沿用现有失败措辞（服务端…响应的许可串无效）");
            T.Check(!File.Exists(CliConfig.FilePath), "activate 验签失败：不写本地 LICENSE");
        }

        // ④b 本地已有旧许可时：许可串任何一项不过 → 报 BAD_RESPONSE，旧 LICENSE 一个字节都不动
        ResetLocalConfig();
        {
            var existing = TestLicenses.Section(VecDisplayP, "2027-12-16", 1700000000, DeviceA);
            T.Check(new CliConfig { License = existing, CheckedAt = 42 }.Save() is null, "activate 坏响应用例：先落一份旧本地许可");
            var beforeFile = File.ReadAllText(CliConfig.FilePath);
            var cases = new (string Body, string Expect, string Label)[]
            {
                ("{\"code\":\"" + VecDisplayP + "\",\"expiresOn\":\"2099-12-31\",\"activatedAt\":1800000000}", "缺 license", "旧版明文响应（只有 code/expiresOn/activatedAt）"),
                ("{\"unexpected\":true}", "缺 license", "缺 license 字段"),
                ("not json", "不是合法 JSON", "坏 JSON"),
                (LicBody(TestLicenses.FlipSigChar(TestLicenses.Sign(VecDisplayP, DeviceA, "2099-12-31", 1800000000))), "验签失败", "签名改 1 字节"),
                (LicBody(TestLicenses.ReplaceInPayload(TestLicenses.Sign(VecDisplayP, DeviceA, "2099-12-31", 1800000000), "2099-12-31", "2099-12-30")), "验签失败", "payload 改 1 字节"),
                (LicBody(TestLicenses.Sign(VecDisplayP, DeviceA, "2099-12-31", 1800000000, kid: "k9")), "公钥表里没有 kid k9", "未知 kid k9"),
                (LicBody(TestLicenses.Sign(VecDisplayP, "device-hash-B", "2099-12-31", 1800000000)), "deviceId 与本机不符", "payload deviceId 不是本机"),
                (LicBody(TestLicenses.Sign(VecDisplayR, DeviceA, "2099-12-31", 1800000000)), "code 与请求的激活码不符", "payload code 是别的码"),
                (LicBody(TestLicenses.Sign(VecDisplayP, DeviceA, "2099-02-30", 1800000000)), "expiresOn 不是合法", "payload 到期日不是真实日期"),
            };
            foreach (var (body, expect, label) in cases)
            {
                handler.Responder = _ => FakeHandler.Json(body);
                var (r, err) = await RunActivateAsync(VecDisplayP, api);
                T.Check(!r.Ok && r.Code == "BAD_RESPONSE", $"activate 坏响应（{label}）：报 BAD_RESPONSE");
                T.Contains(expect, r.Message, $"activate 坏响应（{label}）：原因");
                T.Eq(0, err.Length, $"activate 坏响应（{label}）：不打印清除提示");
                T.Eq(beforeFile, File.ReadAllText(CliConfig.FilePath), $"activate 坏响应（{label}）：旧 LICENSE 一个字节都没动");
                var reloaded = CliConfig.Load();
                T.Check(reloaded.License is not null && reloaded.License.Raw == existing.Raw
                        && reloaded.License.ExpiresAt == "2027-12-16" && reloaded.CheckedAt == 42,
                    $"activate 坏响应（{label}）：旧许可原样（许可串 / 到期日 / check.at 未变）");
            }

            // 换一把公钥（表里 k1 是另一把）：验签不过 → BAD_RESPONSE，旧 LICENSE 不动
            var oldKeys = LicenseVerifier.KeyTableOverride;
            try
            {
                LicenseVerifier.KeyTableOverride = TestLicenses.VectorKeys;
                handler.Responder = _ => FakeHandler.Json(LicBody(TestLicenses.Sign(VecDisplayP, DeviceA, "2099-12-31", 1800000000)));
                var (r, _) = await RunActivateAsync(VecDisplayP, api);
                T.Check(!r.Ok && r.Code == "BAD_RESPONSE", "activate 换一把公钥（验签不过）：报 BAD_RESPONSE");
                T.Contains("验签失败", r.Message, "activate 换一把公钥：原因验签失败");
                T.Eq(beforeFile, File.ReadAllText(CliConfig.FilePath), "activate 换一把公钥：旧 LICENSE 未改动");
            }
            finally
            {
                LicenseVerifier.KeyTableOverride = oldKeys;
            }
        }

        // ⑤ 成功：服务端 200 回许可串 → 验签 + 设备绑定 + 码一致全过 → 写本地 LICENSE（v:2 明文）→ status --json 形状不变
        ResetLocalConfig();
        {
            handler.Requests.Clear();
            string? seenBody = null;
            var signed = TestLicenses.Sign(VecDisplayP, DeviceA, "2027-12-16", 1765432100);
            handler.Responder = req =>
            {
                if (req.Content is not null)
                    seenBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                return FakeHandler.Json(LicBody(signed));
            };
            // 输入小写 / 去横杠 / 带空白：本地规范化成展示码再发请求
            var (r, _) = await RunActivateAsync("  p-7k3m 9q2x--4trd\t8vwn ", api);
            T.Check(r.Ok, "activate 成功：" + r.Message);
            T.Contains("激活成功：到期日 2027-12-16，登记时间 2025-12-11 13:48（北京时间）。", r.Message, "activate 成功文案（到期日 / 登记时间取自 payload）");
            T.Eq(1, handler.Requests.Count, "activate 成功：只发 1 条请求");
            T.Check(handler.Requests[0].Method == HttpMethod.Post
                    && handler.Requests[0].RequestUri!.AbsolutePath == "/license/activate",
                "activate 走 POST /license/activate");
            T.Contains(VecDisplayP, seenBody, "activate 请求体带规范化展示码");
            T.Contains(DeviceA, seenBody, "activate 请求体带设备标识");

            var text = File.ReadAllText(CliConfig.FilePath);
            T.Contains("\"v\":2", text, "activate 成功：LICENSE 为明文 v:2");
            T.Contains("{\"v\":2,\"license\":" + JsonOut.Quote(signed), text, "activate 成功：许可串原文落盘");
            var reloaded = CliConfig.Load();
            T.Eq(signed, reloaded.License?.Raw, "activate 成功：重读验签通过、许可串逐字一致");
            T.Eq(VecDisplayP, reloaded.License?.Code, "activate 成功：code 取自 payload");
            T.Eq("2027-12-16", reloaded.License?.ExpiresAt, "activate 成功：expiresAt 取自 payload.expiresOn");
            T.Eq(1765432100L, reloaded.License?.ActivatedAt ?? 0, "activate 成功：activatedAt 取自 payload");

            // status --json 形状不变：version / license{code,expiresAt,activatedAt,expired} / trial / rules{source,v,pkg}
            var (exit, output, _) = Capture(() => ActivateCommands.Status(["--json"]));
            T.Eq(0, exit, "activate 后 status --json exit 0");
            using var doc = JsonDocument.Parse(output.Trim());
            T.Eq("version,license,trial,rules", string.Join(",", doc.RootElement.EnumerateObject().Select(static p => p.Name)),
                "status --json 顶层字段与顺序不变");
            var lic = doc.RootElement.GetProperty("license");
            T.Eq("code,expiresAt,activatedAt,expired", string.Join(",", lic.EnumerateObject().Select(static p => p.Name)),
                "status --json 的 license 字段与顺序不变");
            T.Eq(VecDisplayP, lic.GetProperty("code").GetString(), "status --json license.code");
            T.Eq("2027-12-16", lic.GetProperty("expiresAt").GetString(), "status --json license.expiresAt");
            T.Eq(1765432100L, lic.GetProperty("activatedAt").GetInt64(), "status --json license.activatedAt");
            T.Check(!lic.GetProperty("expired").GetBoolean(), "status --json license.expired=false");
            T.Check(!doc.RootElement.GetProperty("trial").GetBoolean(), "status --json trial=false（已激活）");
            T.Eq("source,v,pkg", string.Join(",", doc.RootElement.GetProperty("rules").EnumerateObject().Select(static p => p.Name)),
                "status --json 的 rules 字段与顺序不变");
        }

        ResetLocalConfig();
    }

    private static async Task TestRulesUpdateBranches()
    {
        const string today = "20261215";   // P 码许可 2027-12-16 未到期；R 码许可 2026-12-16 明天到期
        const string manifestPath = "/rules/manifest.json";
        const string fpUrl = "https://panz.winshir.com/rules/2026-12-17/fingerprints.json";
        const string fpPath = "/rules/2026-12-17/fingerprints.json";
        var handler = new FakeHandler();
        var api = new PanzApi(new HttpClient(handler), "https://panzapi.test");

        // 带 stderr 捕获的调用助手（验「文本模式打一行清除提示 / 静默不打印」）
        async Task<(RulesUpdateResult Result, string Err)> RunUpdateAsync(
            CliConfig cfg, string day, string dir, PanzApi theApi, bool silent = false,
            Func<(string? Version, string? Error)>? client = null,
            Func<(string? DeviceId, string? Error)>? device = null)
        {
            var oldErr = Console.Error;
            var sw = new StringWriter();
            Console.SetError(sw);
            try
            {
                var res = await RulesUpdateCore.RunAsync(
                    cfg, day, dir,
                    client ?? (() => ("0.1.0", null)),
                    device ?? (() => (DeviceA, null)),
                    theApi, CancellationToken.None, silent);
                return (res, sw.ToString());
            }
            finally
            {
                Console.SetError(oldErr);
            }
        }

        static bool HasBothHeaders(FakeHandler http, string code, string device)
            => http.Requests.Count >= 1 && http.Requests.All(x =>
                x.Headers.TryGetValues("X-Panz-License", out var lv) && lv.First() == code
                && x.Headers.TryGetValues("X-Panz-Device", out var dv) && dv.First() == device);

        // ① 拿不到设备标识：不发请求、报 DEVICE_ID、本地许可不动
        {
            handler.Requests.Clear();
            var cfg = CfgFor("2027-12-16");
            var (r, err) = await RunUpdateAsync(cfg, today, FreshRulesDir("nodevice"), api,
                device: () => (null, "读取 MachineGuid 失败：拒绝访问"));
            T.Check(!r.Ok && r.Code == "DEVICE_ID", "拿不到设备标识报 DEVICE_ID");
            T.Contains("未发送规则请求", r.Message, "设备标识缺失说明");
            T.Eq(0, handler.Requests.Count, "设备标识缺失不发请求");
            T.Check(cfg.License is not null && !r.Cleared && err.Length == 0, "设备标识缺失不误清本地许可");
        }

        // ② 未激活
        {
            handler.Requests.Clear();
            var (r, _) = await RunUpdateAsync(new CliConfig(), today, FreshRulesDir("nolic"), api);
            T.Check(!r.Ok && r.Code == "LICENSE_INVALID", "未激活被拒");
            T.Eq(0, handler.Requests.Count, "未激活不发请求");
        }

        // ③a 到期日当天：本地不拒（到期日当天仍有效，进入联网阶段；不是 LICENSE_EXPIRED）
        {
            handler.Requests.Clear();
            handler.Responder = req => req.RequestUri!.AbsolutePath == manifestPath
                ? FakeHandler.Error(HttpStatusCode.TooManyRequests, "RATE_LIMITED", "请求太频繁，请稍后再试")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
            var onDayCfg = CfgFor("2026-12-16", VecDisplayR);
            var (r, _) = await RunUpdateAsync(onDayCfg, "20261216", FreshRulesDir("expiryday"), api);
            T.Check(!r.Ok && r.Code == "RATE_LIMITED", "到期日当天 rules update 不被本地拒（进联网阶段）");
            T.Eq(1, handler.Requests.Count, "到期日当天发出清单请求");
            T.Check(HasBothHeaders(handler, VecDisplayR, DeviceA), "到期日当天清单请求带双头");
            T.Check(onDayCfg.License is not null, "到期日当天不清本地许可");
        }

        // ③b 到期次日：本地就拒（LICENSE_EXPIRED），新文案含「已过期」「已回到试用档」，不发请求、不清许可
        {
            var expiredDir = FreshRulesDir("expired");
            File.WriteAllText(Path.Combine(expiredDir, "fingerprints.json"), "OLD");
            var expiredCfg = CfgFor("2026-12-16", VecDisplayR);
            expiredCfg.RulesAppliedVersion = "0";
            handler.Requests.Clear();
            var (r, _) = await RunUpdateAsync(expiredCfg, "20261217", expiredDir, api);
            T.Check(!r.Ok && r.Code == "LICENSE_EXPIRED", "到期次日拒规则更新");
            T.Eq("激活码已过期（到期日 2026-12-16）：已回到试用档，续期或重新激活后再运行 rules update。",
                r.Message, "到期 rules update 新文案");
            T.Eq("OLD", File.ReadAllText(Path.Combine(expiredDir, "fingerprints.json")), "过期不写文件");
            T.Eq("0", expiredCfg.RulesAppliedVersion, "失败的 rules update 不改 appliedVersion");
            T.Eq(0, handler.Requests.Count, "过期在本地就拒，不发请求");
            T.Check(expiredCfg.License is not null, "过期不清本地许可");
        }

        // ④ 读不到客户端版本（不发请求）
        {
            handler.Requests.Clear();
            var (r, _) = await RunUpdateAsync(CfgFor("2027-12-16"), today, FreshRulesDir("noclient"), api,
                client: () => (null, "读取客户端版本失败（不猜）"));
            T.Check(!r.Ok && r.Code == "CLIENT_VERSION", "客户端版本读不到被拒");
            T.Eq(0, handler.Requests.Count, "客户端版本读不到不发请求");
        }

        // ⑤ 清单接口失败——不清类（限速 / 服务端忙 / 到期 / 网络）：错误码透传、本地许可保留、不写文件
        foreach (var (mode, status, code, message) in new[]
                 {
                     ("status", HttpStatusCode.TooManyRequests, "RATE_LIMITED", "请求太频繁，请稍后再试"),
                     ("status", HttpStatusCode.InternalServerError, "SERVER_BUSY", "服务端开小差，请稍后再试"),
                     ("status", HttpStatusCode.Forbidden, "LICENSE_EXPIRED", "激活码已过期"),
                     ("throw", HttpStatusCode.ServiceUnavailable, "NETWORK", "connection refused"),
                 })
        {
            handler.Requests.Clear();
            handler.Responder = req => req.RequestUri!.AbsolutePath == manifestPath
                ? (mode == "throw"
                    ? throw new HttpRequestException(message)
                    : FakeHandler.Error(status, code, message))
                : new HttpResponseMessage(HttpStatusCode.NotFound);
            var cfg = CfgFor("2027-12-16");
            var dir = FreshRulesDir("apierr");
            var (r, err) = await RunUpdateAsync(cfg, today, dir, api);
            T.Check(!r.Ok && r.Code == code, $"清单错误码透传：{code}");
            T.Check(!r.Cleared && cfg.License is not null, $"{code} 不清本地许可");
            T.Eq(0, err.Length, $"{code} 不打印清除提示");
            T.Check(!Directory.EnumerateFiles(dir).Any(), $"{code} 接口失败不写文件");
            T.Check(handler.Requests.Count >= 1
                    && handler.Requests.All(x => x.RequestUri!.Host == "panz.winshir.com"
                                                 && x.RequestUri!.AbsolutePath == manifestPath)
                    && HasBothHeaders(handler, VecDisplayP, DeviceA),
                $"{code}：清单请求发到静态站且带 X-Panz-License + X-Panz-Device");
        }

        // ⑤b 清单接口失败——失效类四码：清本地许可 + 文本模式一行提示，结果 Cleared=true
        foreach (var (status, code, message) in new[]
                 {
                     (HttpStatusCode.Forbidden, "LICENSE_DEVICE_MISMATCH", "激活码在当前设备已失效"),
                     (HttpStatusCode.Forbidden, "LICENSE_NOT_ACTIVATED", "该码还没有激活登记"),
                     (HttpStatusCode.Forbidden, "LICENSE_DEACTIVATED", "该码的登记已取消激活"),
                     (HttpStatusCode.Unauthorized, "LICENSE_INVALID", "激活码无效"),
                 })
        {
            handler.Requests.Clear();
            handler.Responder = req => req.RequestUri!.AbsolutePath == manifestPath
                ? FakeHandler.Error(status, code, message)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
            var cfg = CfgFor("2027-12-16");
            var dir = FreshRulesDir("clearerr");
            var (r, err) = await RunUpdateAsync(cfg, today, dir, api);
            T.Check(!r.Ok && r.Code == code && r.Cleared, $"{code}：失败且 Cleared");
            T.Check(cfg.License is null, $"{code}：清本地许可");
            T.Contains("本地许可已清除", r.Message, $"{code}：结果说明点出已清除");
            T.Eq($"提示：激活状态已失效（{message}），本机许可已清除，请重新激活。", err.Trim(), $"{code}：文本模式一行提示");
            T.Check(!Directory.EnumerateFiles(dir).Any(), $"{code}：失败不写规则文件");
            T.Check(HasBothHeaders(handler, VecDisplayP, DeviceA), $"{code}：请求带双头");
        }

        // ⑤c --json / --out（silent）：失效类错误照样清本地许可，但不打印清除提示
        {
            handler.Responder = _ => FakeHandler.Error(HttpStatusCode.Forbidden, "LICENSE_DEVICE_MISMATCH", "激活码在当前设备已失效");
            var cfg = CfgFor("2027-12-16");
            var (r, err) = await RunUpdateAsync(cfg, today, FreshRulesDir("clearsilent"), api, silent: true);
            T.Check(!r.Ok && r.Cleared && cfg.License is null, "silent：失效类错误清本地许可");
            T.Eq("", err, "silent：不打印清除提示");
        }

        // ⑤d 下载规则包阶段遇到失效类错误码也清本地许可
        {
            var packClearBytes = Encoding.UTF8.GetBytes("{\"fp\":1}");
            var manifest = ManifestJson("0.1.0", ("fingerprints.json", fpUrl, RulePack.Sha256Hex(packClearBytes)));
            handler.Requests.Clear();
            handler.Responder = req => req.RequestUri!.AbsolutePath switch
            {
                manifestPath => FakeHandler.Json(manifest),
                fpPath => FakeHandler.Error(HttpStatusCode.Forbidden, "LICENSE_DEVICE_MISMATCH", "激活码在当前设备已失效"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
            var cfg = CfgFor("2027-12-16");
            var (r, err) = await RunUpdateAsync(cfg, today, FreshRulesDir("packclear"), api);
            T.Check(!r.Ok && r.Code == "LICENSE_DEVICE_MISMATCH" && r.Cleared, "包下载遇到 DEVICE_MISMATCH：Cleared");
            T.Check(cfg.License is null, "包下载遇到 DEVICE_MISMATCH：清本地许可");
            T.Contains("提示：激活状态已失效（激活码在当前设备已失效），本机许可已清除，请重新激活。", err, "包下载清除也打一行提示");
        }

        // ⑥ 清单坏 JSON
        {
            handler.Requests.Clear();
            handler.Responder = req => FakeHandler.Json("not json");
            var (r, _) = await RunUpdateAsync(CfgFor("2027-12-16"), today, FreshRulesDir("badmanifest"), api);
            T.Check(!r.Ok && r.Code == "BAD_MANIFEST", "坏清单被拒");
            T.Eq(1, handler.Requests.Count, "坏清单只请求过清单本身");
        }

        // ⑦ 客户端版本低于 minClient
        {
            var oldDir = FreshRulesDir("oldclient");
            File.WriteAllText(Path.Combine(oldDir, "fingerprints.json"), "OLD");
            handler.Requests.Clear();
            handler.Responder = req => req.RequestUri!.AbsolutePath == manifestPath
                ? FakeHandler.Json(ManifestJson("0.1.0", ("fingerprints.json", fpUrl, new string('a', 64))))
                : new HttpResponseMessage(HttpStatusCode.NotFound);
            var (r, _) = await RunUpdateAsync(CfgFor("2027-12-16"), today, oldDir, api, client: () => ("0.0.5", null));
            T.Check(!r.Ok && r.Code == "CLIENT_TOO_OLD", "旧客户端被 minClient 拦住");
            T.Eq("OLD", File.ReadAllText(Path.Combine(oldDir, "fingerprints.json")), "旧客户端不写文件");
            T.Check(handler.Requests.All(x => x.RequestUri!.AbsolutePath != fpPath), "版本不足不下载包");
            T.Check(HasBothHeaders(handler, VecDisplayP, DeviceA), "清单请求带双头");
        }

        // ⑧ 下载包失败（RULES_PACK_NOT_FOUND：不清类）
        var fpBytes = Encoding.UTF8.GetBytes("{\"fp\":1}");
        var shaF = RulePack.Sha256Hex(fpBytes);
        var fullManifest = ManifestJson("0.1.0",
            ("fingerprints.json", fpUrl, shaF));
        {
            var packDir = FreshRulesDir("packfail");
            File.WriteAllText(Path.Combine(packDir, "fingerprints.json"), "OLD");
            handler.Requests.Clear();
            handler.Responder = req => req.RequestUri!.AbsolutePath switch
            {
                manifestPath => FakeHandler.Json(fullManifest),
                fpPath => FakeHandler.Error(HttpStatusCode.NotFound, "RULES_PACK_NOT_FOUND", "规则包不在清单里"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
            var cfg = CfgFor("2027-12-16");
            var (r, _) = await RunUpdateAsync(cfg, today, packDir, api);
            T.Check(!r.Ok && r.Code == "RULES_PACK_NOT_FOUND", "包下载错误码透传");
            T.Check(!r.Cleared && cfg.License is not null, "包不存在不清本地许可");
            T.Eq("OLD", File.ReadAllText(Path.Combine(packDir, "fingerprints.json")), "包下载失败不落盘");
            T.Check(Directory.GetFiles(packDir).Length == 1, "包下载失败不产生新文件");
            T.Check(handler.Requests.All(x => x.RequestUri!.Host == "panz.winshir.com"), "清单与包请求都只发 panz.winshir.com");
            T.Check(handler.Requests.All(x => x.RequestUri!.AbsolutePath is manifestPath or fpPath), "请求路径为静态站清单 / 包地址");
            T.Check(HasBothHeaders(handler, VecDisplayP, DeviceA), "清单与包请求都带双头");
        }

        // ⑨ sha 不匹配：一个都不写
        {
            var shaBad = ManifestJson("0.1.0", ("fingerprints.json", fpUrl, new string('b', 64)));
            var shaDir = FreshRulesDir("shafail");
            File.WriteAllText(Path.Combine(shaDir, "fingerprints.json"), "OLD");
            handler.Requests.Clear();
            handler.Responder = req => req.RequestUri!.AbsolutePath switch
            {
                manifestPath => FakeHandler.Json(shaBad),
                fpPath => FakeHandler.Bytes(fpBytes),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
            var (r, _) = await RunUpdateAsync(CfgFor("2027-12-16"), today, shaDir, api);
            T.Check(!r.Ok && r.Code == "INSTALL_FAILED", "sha 不匹配被拒");
            T.Contains("sha256", r.Message, "sha 错误说明");
            T.Eq("OLD", File.ReadAllText(Path.Combine(shaDir, "fingerprints.json")), "sha 失败旧文件不变");
        }

        // ⑩ 成功：带凭据 + 设备头请求、清单 → 包 → 写入；提示语只提示 reclassify
        {
            var okDir = FreshRulesDir("ok");
            handler.Requests.Clear();
            handler.Responder = req => req.RequestUri!.AbsolutePath switch
            {
                manifestPath => FakeHandler.Json(fullManifest),
                fpPath => FakeHandler.Bytes(fpBytes),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
            var okCfg = CfgFor("2027-12-16");
            var (r, _) = await RunUpdateAsync(okCfg, today, okDir, api);
            T.Check(r.Ok, "rules update 成功：" + r.Message);
            T.Eq("rules-test", r.Manifest?.Pkg, "结果里的清单 pkg");
            T.Eq("1", okCfg.RulesAppliedVersion, "rules update 成功后记住清单 appliedVersion");
            T.Check(okCfg.License is not null, "成功后本地许可仍在");
            T.Eq("{\"fp\":1}", File.ReadAllText(Path.Combine(okDir, "fingerprints.json")), "写入 fingerprints.json");
            T.Eq(RulesUpdateCore.Reminder, "请运行 panzcli reclassify --all", "提示语固定");
            T.Eq(2, handler.Requests.Count, "成功时共 2 条请求（清单 + 包）");
            T.Check(handler.Requests.All(x => x.RequestUri!.Host == "panz.winshir.com"), "成功路径全部访问 panz.winshir.com");
            T.Check(HasBothHeaders(handler, VecDisplayP, DeviceA), "清单与包都带 X-Panz-License + X-Panz-Device");
        }

        // ⑪ 清单 files[].url 不是 https://panz.winshir.com/ 前缀：BAD_MANIFEST，且只请求过清单本身
        {
            var evilUrls = new[]
            {
                "https://evil.example/rules/fingerprints.json",
                "https://panz.winshir.com.evil.example/rules/fingerprints.json",
                "https://panz.winshir.com@evil.example/rules/fingerprints.json",
                "https://panzapi.winshir.com/rules/pack/fingerprints.json",   // 旧主机
                "http://panz.winshir.com/rules/fingerprints.json",
                "/rules/fingerprints.json",
                "//evil.example/fingerprints.json",
            };
            foreach (var badUrl in evilUrls)
            {
                handler.Requests.Clear();
                var badManifest = ManifestJson("0.1.0", ("fingerprints.json", badUrl, shaF));
                handler.Responder = req => req.RequestUri!.AbsolutePath == manifestPath
                    ? FakeHandler.Json(badManifest)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fpBytes) };
                var badDir = FreshRulesDir("badurl");
                File.WriteAllText(Path.Combine(badDir, "fingerprints.json"), "OLD");
                var cfg = CfgFor("2027-12-16");
                var (r, _) = await RunUpdateAsync(cfg, today, badDir, api);
                T.Check(!r.Ok && r.Code == "BAD_MANIFEST", $"外域/相对 files[].url 被拒（BAD_MANIFEST）：{badUrl}");
                T.Contains("files[", r.Message, $"错误说明点出 files[]：{badUrl}");
                T.Check(cfg.License is not null, $"files[].url 非法不清本地许可：{badUrl}");
                T.Eq(1, handler.Requests.Count, $"files[].url 非法时只发过清单请求：{badUrl}");
                T.Check(handler.Requests.All(x => x.RequestUri!.Host == "panz.winshir.com"
                                                 && x.RequestUri!.AbsolutePath == manifestPath),
                    $"未把激活码发去别的主机 / 未下载任何包：{badUrl}");
                T.Check(HasBothHeaders(handler, VecDisplayP, DeviceA), $"清单请求带双头：{badUrl}");
                T.Eq("OLD", File.ReadAllText(Path.Combine(badDir, "fingerprints.json")), $"files[].url 非法不写文件：{badUrl}");
            }
        }
    }

    // ---------------- refresh（刷新有效期，2026-12-27） ----------------

    private static async Task TestRefreshBranches()
    {
        var handler = new FakeHandler();
        var api = new PanzApi(new HttpClient(handler), "https://panzapi.test");
        const string today = "20261215";

        // 200 响应体：只含 license 一个字段（API.md §9「许可串格式」）
        static string LicBody(string license) => "{\"license\":" + JsonOut.Quote(license) + "}";

        // 带 stderr 捕获的调用助手（验「文本模式打一行清除提示 / 静默不打印」）
        async Task<(RefreshResult Result, string Err)> RunRefreshAsync(
            CliConfig cfg, PanzApi theApi, bool silent = false, string day = today,
            Func<(string? DeviceId, string? Error)>? device = null)
        {
            var oldErr = Console.Error;
            var sw = new StringWriter();
            Console.SetError(sw);
            try
            {
                var res = await RefreshCore.RunAsync(
                    cfg, day, device ?? (() => (DeviceA, null)), theApi, CancellationToken.None, silent);
                return (res, sw.ToString());
            }
            finally
            {
                Console.SetError(oldErr);
            }
        }

        // ① 本地没有许可：不发请求、报未激活、不写文件
        ResetLocalConfig();
        {
            handler.Requests.Clear();
            var cfg = new CliConfig();
            var (r, err) = await RunRefreshAsync(cfg, api);
            T.Check(!r.Ok && r.Code == "LICENSE_INVALID", "refresh 本地无许可：报 LICENSE_INVALID");
            T.Contains("尚未激活", r.Message, "refresh 本地无许可：提示未激活");
            T.Check(cfg.License is null && !r.Cleared, "refresh 本地无许可：不清也不写许可");
            T.Eq(0, handler.Requests.Count, "refresh 本地无许可：不发请求");
            T.Eq(0, err.Length, "refresh 本地无许可：core 不打印（由命令入口打一行）");
            T.Check(!File.Exists(CliConfig.FilePath), "refresh 本地无许可：不建 LICENSE 文件");
        }

        // ② 本地许可无效（坏码 / 坏到期日）：同样不发请求
        foreach (var (badCode, badExp, label) in new[]
                 {
                     ("P-7K3M-9Q2X-4TRD-8VWI", "2027-12-16", "本地坏码"),
                     (VecDisplayP, "2027-99-99", "本地坏到期日"),
                 })
        {
            handler.Requests.Clear();
            var cfg = new CliConfig { License = TestLicenses.Section(badCode, badExp, 1700000000, DeviceA) };
            var (r, _) = await RunRefreshAsync(cfg, api);
            T.Check(!r.Ok && r.Code == "LICENSE_INVALID", $"{label}：报 LICENSE_INVALID");
            T.Contains("本地许可无效", r.Message, $"{label}：提示本地许可无效");
            T.Eq(0, handler.Requests.Count, $"{label}：不发请求");
        }

        // ③ 拿不到设备标识：不发请求、本地不动
        {
            handler.Requests.Clear();
            var cfg = CfgFor("2027-12-16");
            var (r, _) = await RunRefreshAsync(cfg, api, device: () => (null, "读取 MachineGuid 失败：拒绝访问"));
            T.Check(!r.Ok && r.Code == "DEVICE_ID", "refresh 设备标识缺失报 DEVICE_ID");
            T.Contains("未发送刷新请求", r.Message, "refresh 设备标识缺失说明");
            T.Eq(0, handler.Requests.Count, "refresh 设备标识缺失不发请求");
            T.Check(cfg.License is not null && cfg.License.ExpiresAt == "2027-12-16" && !r.Cleared,
                "refresh 设备标识缺失不误清 / 不改本地许可");
        }

        // ④ 成功（本地已过期 → 服务端回新签发的许可串）：POST /license/refresh（码 + 设备）→ 验签通过 → 写回本地 → 同构输出
        ResetLocalConfig();
        {
            handler.Requests.Clear();
            string? seenBody = null;
            var signed = TestLicenses.Sign(VecDisplayP, DeviceA, "2099-12-31", 1800000000);
            handler.Responder = req =>
            {
                if (req.RequestUri!.AbsolutePath == "/license/refresh" && req.Content is not null)
                    seenBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                return FakeHandler.Json(LicBody(signed));
            };
            var cfg = CfgFor("2026-12-01");   // 本地到期日已过
            T.Check(cfg.Save() is null, "refresh 成功用例：先落一份已过期的本地许可");
            var (r, err) = await RunRefreshAsync(cfg, api);
            T.Check(r.Ok, "refresh 成功：" + r.Message);
            T.Eq("2099-12-31", r.ExpiresAtIso, "refresh 成功：结果取许可 payload 的 expiresOn");
            T.Eq(1800000000L, r.ActivatedAt, "refresh 成功：结果取许可 payload 的 activatedAt");
            T.Check(!r.Expired, "refresh 成功：新到期日在未来 → expired=false");
            T.Eq(VecDisplayP, r.Code, "refresh 成功：code 为规范化展示码");
            T.Eq(1, handler.Requests.Count, "refresh 成功：只发 1 条请求");
            T.Check(handler.Requests[0].Method == HttpMethod.Post
                    && handler.Requests[0].RequestUri!.AbsolutePath == "/license/refresh",
                "refresh 走 POST /license/refresh");
            T.Check(seenBody is not null && seenBody.Contains(VecDisplayP) && seenBody.Contains(DeviceA),
                "refresh 请求体带 code + deviceId");
            T.Eq(0, err.Length, "refresh 成功：不打印 stderr");
            T.Check(cfg.License is not null && cfg.License.ExpiresAt == "2099-12-31"
                    && cfg.License.ActivatedAt == 1800000000L && cfg.License.Code == VecDisplayP,
                "refresh 成功：内存里的本地许可已写回 expiresOn / activatedAt");
            T.Eq(signed, cfg.License?.Raw, "refresh 成功：许可串原文写回（不重新序列化）");

            var reloaded = CliConfig.Load();
            T.Check(reloaded.License is not null && reloaded.License.ExpiresAt == "2099-12-31"
                    && reloaded.License.ActivatedAt == 1800000000L,
                "refresh 成功：LICENSE 落盘（重读验签通过、得到新到期日）");
            T.Eq(signed, reloaded.License?.Raw, "refresh 成功：重读的许可串就是服务端签的那一串");

            T.Eq("到期日 2099-12-31", ActivateCommands.FormatRefreshText(r), "refresh 文本输出：到期日 YYYY-MM-DD");
            var refreshJson = ActivateCommands.FormatRefreshJson(r);
            T.Eq("{\"code\":\"" + VecDisplayP + "\",\"expiresAt\":\"2099-12-31\",\"activatedAt\":1800000000,\"expired\":false}",
                refreshJson, "refresh --json 单行 JSON 字段与顺序");
            var (stExit, stOut, _) = Capture(() => ActivateCommands.Status(["--json"]));
            T.Eq(0, stExit, "刷新后 status --json exit 0");
            T.Contains("\"license\":" + refreshJson + ",", stOut, "refresh --json 与 status --json 的 license 同构（逐字一致）");
        }

        // ⑤ 过期也 200：照样验签写回，按本地今天判 expired=true；文本追加「（已过期）」
        {
            handler.Requests.Clear();
            handler.Responder = _ => FakeHandler.Json(LicBody(TestLicenses.Sign(VecDisplayP, DeviceA, "2020-01-01", 1800000000)));
            var cfg = CfgFor("2099-12-31");
            var (r, _) = await RunRefreshAsync(cfg, api, day: "20261215");
            T.Check(r.Ok && r.Expired, "refresh 服务端仍回过期日：成功且 expired=true");
            T.Eq("2020-01-01", r.ExpiresAtIso, "refresh 服务端仍回过期日：照样写回服务端值");
            T.Eq("到期日 2020-01-01（已过期）", ActivateCommands.FormatRefreshText(r), "refresh 文本输出：过期追加「（已过期）」");
            T.Contains("\"expired\":true", ActivateCommands.FormatRefreshJson(r), "refresh --json：expired=true");
            var reloaded = CliConfig.Load();
            T.Check(reloaded.License is not null && reloaded.License.ExpiresAt == "2020-01-01", "refresh 过期日也写回本地");
        }

        // ⑤b 到期日当天：仍不算过期（today == expiresOn）
        {
            handler.Responder = _ => FakeHandler.Json(LicBody(TestLicenses.Sign(VecDisplayP, DeviceA, "2026-12-15", 1800000000)));
            var (r, _) = await RunRefreshAsync(CfgFor("2020-01-01"), api, day: "20261215");
            T.Check(r.Ok && !r.Expired, "refresh 到期日当天不算过期（today == expiresAt → expired=false）");
            T.Eq("到期日 2026-12-15", ActivateCommands.FormatRefreshText(r), "refresh 到期日当天文本不带「（已过期）」");
        }

        // 许可 payload 里 code 是小写 / 无横杠：规范化后与本地码一致 → 通过，存规范化展示码
        {
            handler.Responder = _ => FakeHandler.Json(LicBody(TestLicenses.Sign("p7k3m9q2x4trd8vwn", DeviceA, "2099-12-31", 1800000000)));
            var (r, _) = await RunRefreshAsync(CfgFor("2027-01-01"), api);
            T.Check(r.Ok && r.Code == VecDisplayP, "refresh 许可 payload 的码小写无横杠 → 规范化后等价，存规范化展示码");
            T.Check(CliConfig.Load().License?.Code == VecDisplayP, "refresh 许可 payload 的码规范化后落盘");
        }

        // ⑥ 坏响应（缺 license / 坏 JSON / payload 不合法 / 验签不过 / 设备不符 / 码不符 / 未知 kid / 旧明文响应）：
        //    报本地 BAD_RESPONSE，旧 LICENSE 一个字节都不动、内存里的本地许可也不改
        var goodOld = TestLicenses.Section(VecDisplayP, "2027-12-16", 1700000000, DeviceA);
        foreach (var (body, expect, label, note) in new[]
                 {
                     ("{\"unexpected\":true}", "缺 license", "缺 license 字段", ""),
                     ("not json", "不是合法 JSON", "坏 JSON", ""),
                     ("{\"code\":\"" + VecDisplayP + "\",\"expiresOn\":\"2099-12-31\",\"activatedAt\":1800000000}", "缺 license", "旧版明文响应（只有 code/expiresOn/activatedAt）", ""),
                     (LicBody(TestLicenses.Sign(VecDisplayP, DeviceA, "2027-02-30", 1800000000)), "expiresOn 不是合法", "payload 到期日不是真实日期", "本地许可未改动"),
                     (LicBody(TestLicenses.Sign(VecDisplayP, DeviceA, "明年", 1800000000)), "expiresOn 不是合法", "payload 到期日不是 YYYY-MM-DD", "本地许可未改动"),
                     (LicBody(TestLicenses.SignRawPayload(TestLicenses.PayloadJson("k1", VecDisplayP, DeviceA, "2099-12-31", 1800000000).Replace(",\"iat\":1766000000", string.Empty))), "缺字段 iat", "payload 缺 iat", "本地许可未改动"),
                     (LicBody(TestLicenses.Sign(VecDisplayP, "device-hash-B", "2099-12-31", 1800000000)), "deviceId 与本机不符", "payload deviceId 不是本机", "本地许可未改动"),
                     (LicBody(TestLicenses.Sign(VecDisplayR, DeviceA, "2099-12-31", 1800000000)), "code 与请求的激活码不符", "payload code 是别的码", "本地许可未改动"),
                     (LicBody(TestLicenses.Sign(VecDisplayP, DeviceA, "2099-12-31", 1800000000, kid: "k9")), "公钥表里没有 kid k9", "未知 kid k9", "本地许可未改动"),
                     (LicBody(TestLicenses.ReplaceInPayload(TestLicenses.Sign(VecDisplayP, DeviceA, "2099-12-31", 1800000000), "2099-12-31", "2099-12-30")), "验签失败", "payload 被改 1 字节", "本地许可未改动"),
                     (LicBody(TestLicenses.FlipSigChar(TestLicenses.Sign(VecDisplayP, DeviceA, "2099-12-31", 1800000000))), "验签失败", "签名被改 1 字节", "本地许可未改动"),
                 })
        {
            handler.Responder = _ => FakeHandler.Json(body);
            var cfg = new CliConfig { License = goodOld };
            T.Check(cfg.Save() is null, $"refresh 坏响应（{label}）：先落本地许可");
            var before = File.ReadAllText(CliConfig.FilePath);
            var (r, err) = await RunRefreshAsync(cfg, api);
            T.Check(!r.Ok && r.Code == "BAD_RESPONSE", $"refresh 坏响应（{label}）：报 BAD_RESPONSE");
            T.Contains(expect, r.Message, $"refresh 坏响应（{label}）：原因");
            if (note.Length > 0)
                T.Contains(note, r.Message, $"refresh 坏响应（{label}）：说明本地未动");
            T.Eq(0, err.Length, $"refresh 坏响应（{label}）：不打印清除提示");
            T.Check(!r.Cleared, $"refresh 坏响应（{label}）：不清本地许可");
            T.Eq(before, File.ReadAllText(CliConfig.FilePath), $"refresh 坏响应（{label}）：本地 LICENSE 一个字节都没动");
            var reloaded = CliConfig.Load();
            T.Check(reloaded.License is not null && reloaded.License.ExpiresAt == "2027-12-16"
                    && reloaded.License.ActivatedAt == 1700000000L && reloaded.License.Raw == goodOld.Raw,
                $"refresh 坏响应（{label}）：旧 LICENSE 原样（到期日 / 登记时间 / 许可串未变）");
            T.Check(cfg.License is not null && cfg.License.ExpiresAt == "2027-12-16" && cfg.License.Raw == goodOld.Raw,
                $"refresh 坏响应（{label}）：内存里的本地许可也未改");
        }

        // ⑦ 不清类错误（限速 / 服务端忙 / 服务端说过期 / 网络）：报错、本地许可保留、不打印清除提示
        foreach (var (mode, status, code, message) in new[]
                 {
                     ("status", HttpStatusCode.TooManyRequests, "RATE_LIMITED", "请求太频繁，请稍后再试"),
                     ("status", HttpStatusCode.InternalServerError, "SERVER_BUSY", "服务端开小差，请稍后再试"),
                     ("status", HttpStatusCode.Forbidden, "LICENSE_EXPIRED", "激活码已过期"),
                     ("throw", HttpStatusCode.ServiceUnavailable, "NETWORK", "connection refused"),
                 })
        {
            handler.Responder = _ => mode == "throw"
                ? throw new HttpRequestException(message)
                : FakeHandler.Error(status, code, message);
            var cfg = CfgFor("2027-12-16");
            T.Check(cfg.Save() is null, $"refresh {code}：先落本地许可");
            var (r, err) = await RunRefreshAsync(cfg, api);
            T.Check(!r.Ok && r.Code == code, $"refresh 错误码透传：{code}");
            T.Contains("刷新失败", r.Message, $"refresh {code}：失败行带「刷新失败」");
            T.Contains(code, r.Message, $"refresh {code}：失败行带错误码");
            T.Check(!r.Cleared && cfg.License is not null && cfg.License.ExpiresAt == "2027-12-16",
                $"refresh {code}：不清也不改本地许可");
            T.Eq(0, err.Length, $"refresh {code}：不打印清除提示");
            var reloaded = CliConfig.Load();
            T.Check(reloaded.License is not null && reloaded.License.ExpiresAt == "2027-12-16",
                $"refresh {code}：本地 LICENSE 原样");
            T.Eq(1, r.Message!.Trim().Split('\n').Length, $"refresh {code}：失败消息是一行");
        }

        // ⑧ 失效类四码：按 LicenseInvalidator 口径清本地 + 文本模式一行提示
        foreach (var (status, code, message) in new[]
                 {
                     (HttpStatusCode.Forbidden, "LICENSE_DEVICE_MISMATCH", "激活码在当前设备已失效"),
                     (HttpStatusCode.Forbidden, "LICENSE_NOT_ACTIVATED", "该码还没有激活登记"),
                     (HttpStatusCode.Forbidden, "LICENSE_DEACTIVATED", "该码的登记已取消激活"),
                     (HttpStatusCode.Unauthorized, "LICENSE_INVALID", "激活码无效"),
                 })
        {
            handler.Responder = _ => FakeHandler.Error(status, code, message);
            var cfg = CfgFor("2027-12-16");
            T.Check(cfg.Save() is null, $"refresh {code}：先落本地许可");
            var (r, err) = await RunRefreshAsync(cfg, api);
            T.Check(!r.Ok && r.Code == code && r.Cleared, $"refresh {code}：失败且 Cleared");
            T.Check(cfg.License is null, $"refresh {code}：清内存里的本地许可");
            T.Contains("刷新失败", r.Message, $"refresh {code}：失败行带「刷新失败」");
            T.Contains("本地许可已清除", r.Message, $"refresh {code}：失败行点出已清除（--json 下也看得到）");
            T.Eq($"提示：激活状态已失效（{message}），本机许可已清除，请重新激活。", err.Trim(),
                $"refresh {code}：文本模式一行清除提示（LicenseInvalidator 原文）");
            var reloaded = CliConfig.Load();
            T.Check(reloaded.License is null, $"refresh {code}：本地 LICENSE 已清（重读为未激活）");
            T.Contains("\"license\":null", File.ReadAllText(CliConfig.FilePath), $"refresh {code}：落盘 license 为 null");
        }

        // ⑧b --json / --out（silent）：照清本地，但不打印清除提示；失败行仍带「本地许可已清除」
        {
            handler.Responder = _ => FakeHandler.Error(HttpStatusCode.Unauthorized, "LICENSE_INVALID", "激活码无效");
            var cfg = CfgFor("2027-12-16");
            T.Check(cfg.Save() is null, "refresh silent：先落本地许可");
            var (r, err) = await RunRefreshAsync(cfg, api, silent: true);
            T.Check(!r.Ok && r.Cleared && cfg.License is null, "refresh silent：失效类错误静默清本地许可");
            T.Eq("", err, "refresh silent：不打印清除提示");
            T.Contains("本地许可已清除", r.Message, "refresh silent：失败行仍点出已清除");
            T.Check(CliConfig.Load().License is null, "refresh silent：本地 LICENSE 已清");
        }

        // ⑨ 命令入口：本地未激活（--json 与文本）→ 不发请求、stdout 无 JSON、stderr 恰一行、exit 1
        ResetLocalConfig();
        {
            var (exitJson, outJson, errJson) = await CaptureAsync(() => ActivateCommands.RefreshAsync(["--json"]));
            T.Eq(1, exitJson, "refresh --json 本地未激活 exit 1");
            T.Eq(string.Empty, outJson.Trim(), "refresh --json 本地未激活不输出 JSON");
            T.Contains("尚未激活", errJson, "refresh --json 本地未激活 stderr 报未激活");
            T.Eq(1, errJson.Trim().Split('\n').Length, "refresh --json 本地未激活 stderr 恰一行");

            var (exitText, outText, errText) = await CaptureAsync(() => ActivateCommands.RefreshAsync([]));
            T.Eq(1, exitText, "refresh 本地未激活 exit 1（文本）");
            T.Eq(string.Empty, outText.Trim(), "refresh 本地未激活 stdout 为空");
            T.Contains("尚未激活", errText, "refresh 文本 stderr 报未激活");
            T.Check(!File.Exists(CliConfig.FilePath), "refresh 本地未激活不建 LICENSE 文件");
        }

        ResetLocalConfig();
    }

    // ---------------- AI 双档（custom / trial，2026-12-20） ----------------

    private static void TestAiConfig()
    {
        var settingsPath = Path.Combine(_tempRoot, "ai-settings-test.json");
        var modelPath = Path.Combine(_tempRoot, "ai-model-test.json");
        try
        {
            if (File.Exists(settingsPath)) File.Delete(settingsPath);
            if (File.Exists(modelPath)) File.Delete(modelPath);

            // 无 settings.json / 无 ai 段 → custom + 空授权码；trial 地址常量写死
            var c0 = Panz.Core.Llm.AiConfig.Load(modelPath, settingsPath);
            T.Eq(Panz.Core.Llm.AiConfig.ModeCustom, c0.Mode, "无 settings.json 按 custom");
            T.Check(!c0.IsTrial && !c0.IsReady, "无配置不 ready");
            T.Eq("https://panzapi.winshir.com/ai/relay", Panz.Core.Llm.AiConfig.TrialEndpoint,
                "免费试用通道常量地址 /ai/relay");

            // 自定义档继续读 model.json 原字段
            File.WriteAllText(modelPath,
                "{\"baseUrl\":\"https://api.example.com/v1\",\"model\":\"demo-model\",\"apiKey\":\"sk-test-123456\",\"maxRounds\":9}\n",
                new UTF8Encoding(false));

            // 非法 mode 按 custom；trialKey 读回并去首尾空白
            File.WriteAllText(settingsPath,
                "{\"theme\":\"dark\",\"ai\":{\"mode\":\"bogus\",\"trialKey\":\" pz_live_abc \"}}\n",
                new UTF8Encoding(false));
            var c1 = Panz.Core.Llm.AiConfig.Load(modelPath, settingsPath);
            T.Eq("custom", c1.Mode, "非法 mode 按 custom");
            T.Eq("pz_live_abc", c1.TrialKey, "trialKey 读回并 trim");
            T.Eq("demo-model", c1.Custom.Model, "custom model 读回");
            T.Eq(9, c1.MaxRounds, "custom maxRounds 读回");
            T.Check(c1.IsReady, "custom 档 ready 看三项齐");

            // mode=trial：ready 看授权码非空；自定义字段仍在（切档不互删）
            File.WriteAllText(settingsPath,
                "{\"ai\":{\"mode\":\"trial\",\"trialKey\":\"pz_live_abc\"}}\n",
                new UTF8Encoding(false));
            var c2 = Panz.Core.Llm.AiConfig.Load(modelPath, settingsPath);
            T.Eq("trial", c2.Mode, "mode=trial 读回");
            T.Check(c2.IsTrial && c2.IsReady, "trial 档 ready 看授权码非空");
            T.Eq("demo-model", c2.Custom.Model, "trial 档仍保留自定义 model.json");
            T.Eq(6, c2.MaxRounds, "trial 档恒用默认 6，忽略 model.json");
            T.Eq(3, c2.MaxCallsPerRound, "trial 档单轮上限恒用默认 3，忽略 model.json");
            T.Eq(12, c2.MaxEvidenceCalls, "trial 档总上限恒用默认 12，忽略 model.json");

            // 损坏的 settings.json → 回落 custom，不抛
            File.WriteAllText(settingsPath, "{not json", new UTF8Encoding(false));
            var c3 = Panz.Core.Llm.AiConfig.Load(modelPath, settingsPath);
            T.Eq("custom", c3.Mode, "坏 settings.json 回落 custom");
            T.Eq("", c3.TrialKey, "坏 settings.json 授权码为空");
        }
        finally
        {
            try { File.Delete(settingsPath); } catch { }
            try { File.Delete(modelPath); } catch { }
        }
    }

    private static async Task TestLlmModeRouting()
    {
        const string replyJson = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"pong\"},\"finish_reason\":\"stop\"}]}";

        // trial：URL 固定 /ai/relay、Authorization 用授权码、body 不带 model、不泄露自定义 key
        var trialHandler = new FakeHandler();
        var trialUrl = "";
        var trialAuth = "";
        var trialBody = "";
        trialHandler.Responder = r =>
        {
            trialUrl = r.RequestUri?.ToString() ?? "";
            trialAuth = r.Headers.Authorization?.ToString() ?? "";
            trialBody = r.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return FakeHandler.Json(replyJson);
        };
        var trial = new Panz.Core.Llm.AiConfig
        {
            Mode = Panz.Core.Llm.AiConfig.ModeTrial,
            TrialKey = "pz_live_testkey",
            Custom = new Panz.Core.Llm.ModelConfig
            {
                BaseUrl = "https://ignored.example.com", Model = "should-not-appear", ApiKey = "sk-custom-secret",
            },
        };
        using (var http = new HttpClient(trialHandler))
        {
            var client = new Panz.Core.Llm.LlmClient(trial, http);
            var reply = await client.ChatAsync(
                [Panz.Core.Llm.LlmClient.Message("user", "hi")], withTools: false, maxTokens: 16,
                CancellationToken.None);
            T.Check(reply.Ok, "trial ChatAsync ok");
        }
        T.Eq(1, trialHandler.Requests.Count, "trial 只发一次请求");
        T.Eq("https://panzapi.winshir.com/ai/relay", trialUrl, "trial URL 固定 /ai/relay");
        T.Eq("Bearer pz_live_testkey", trialAuth, "trial Authorization 用授权码");
        T.NotContains("\"model\"", trialBody, "trial 请求体不带 model");
        T.Contains("\"messages\"", trialBody, "trial 请求体有 messages");
        T.NotContains("sk-custom-secret", trialBody, "trial 不泄露自定义 key");

        // trial：流式同样打 /ai/relay、body 不带 model（降级重试只会在 400 时发生，这里直接 200 SSE）
        var streamHandler = new FakeHandler();
        var streamUrl = "";
        var streamBody = "";
        streamHandler.Responder = r =>
        {
            streamUrl = r.RequestUri?.ToString() ?? "";
            streamBody = r.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            const string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\n"
                               + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
        };
        using (var http = new HttpClient(streamHandler))
        {
            var client = new Panz.Core.Llm.LlmClient(trial, http);
            var reply = await client.ChatStreamAsync(
                [Panz.Core.Llm.LlmClient.Message("user", "hi")], withTools: false, maxTokens: 16,
                onDelta: null, CancellationToken.None);
            T.Check(reply.Ok && reply.Content == "ok", "trial ChatStreamAsync ok");
        }
        T.Eq("https://panzapi.winshir.com/ai/relay", streamUrl, "trial 流式 URL 固定 /ai/relay");
        T.NotContains("\"model\"", streamBody, "trial 流式请求体不带 model");
        T.Contains("\"stream\":true", streamBody, "trial 流式请求保留 stream");

        // custom：URL 按 baseUrl 拼 /chat/completions，body 带 model，Authorization 用 API Key
        var customHandler = new FakeHandler();
        var customUrl = "";
        var customAuth = "";
        var customBody = "";
        customHandler.Responder = r =>
        {
            customUrl = r.RequestUri?.ToString() ?? "";
            customAuth = r.Headers.Authorization?.ToString() ?? "";
            customBody = r.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return FakeHandler.Json(replyJson);
        };
        var custom = new Panz.Core.Llm.AiConfig
        {
            Mode = Panz.Core.Llm.AiConfig.ModeCustom,
            TrialKey = "pz_live_should_not_use",
            Custom = new Panz.Core.Llm.ModelConfig
            {
                BaseUrl = "https://api.example.com/v1", Model = "demo-model", ApiKey = "sk-custom-123",
            },
        };
        using (var http = new HttpClient(customHandler))
        {
            var client = new Panz.Core.Llm.LlmClient(custom, http);
            var reply = await client.ChatAsync(
                [Panz.Core.Llm.LlmClient.Message("user", "hi")], withTools: false, maxTokens: 16,
                CancellationToken.None);
            T.Check(reply.Ok, "custom ChatAsync ok");
        }
        T.Eq("https://api.example.com/v1/chat/completions", customUrl, "custom URL 不变");
        T.Eq("Bearer sk-custom-123", customAuth, "custom Authorization 用 API Key");
        T.Contains("\"model\":\"demo-model\"", customBody, "custom 请求体仍带 model");
        T.NotContains("pz_live_should_not_use", customBody, "custom 不泄露授权码");

        // trial 档 PingAsync（测试连接）不发请求
        var pingHandler = new FakeHandler();
        using (var http = new HttpClient(pingHandler))
        {
            var client = new Panz.Core.Llm.LlmClient(trial, http);
            var (ok, message) = await client.PingAsync(CancellationToken.None);
            T.Check(!ok, "trial PingAsync 返回失败提示");
            T.Contains("没有测试连接", message, "trial PingAsync 提示无测试连接");
        }
        T.Eq(0, pingHandler.Requests.Count, "trial PingAsync 不发请求");
    }

    private static void TestModelCommandMode()
    {
        var settingsPath = Panz.Core.AppPaths.SettingsFile;
        var oldSettings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;
        var modelPath = Path.Combine(_tempRoot, "model-show-test.json");
        try
        {
            File.WriteAllText(modelPath,
                "{\"baseUrl\":\"\",\"model\":\"\",\"apiKey\":\"\"}\n", new UTF8Encoding(false));

            // trial：model show 显示 mode=trial；model test 只提示、不发请求（exit 0）
            File.WriteAllText(settingsPath,
                "{\"ai\":{\"mode\":\"trial\",\"trialKey\":\"pz_live_demo\"}}\n", new UTF8Encoding(false));
            var (exit, output, err) = Capture(() => Panz.Cli.Program.ModelCommand(["model", "show", "--file", modelPath]));
            T.Eq(0, exit, "model show trial exit 0");
            T.Eq("", err, "model show 无 stderr");
            T.Contains("mode    = trial", output, "model show 显示当前 mode=trial");
            T.Contains("file    = " + modelPath, output, "model show 仍显示自定义 model.json 路径");

            (exit, output, err) = Capture(() => Panz.Cli.Program.ModelCommand(["model", "test", "--file", modelPath]));
            T.Eq(0, exit, "trial 下 model test exit 0（只提示）");
            T.Contains("免费试用档", output, "trial 下 model test 提示当前是免费试用档");
            T.Contains("无需测试连接", output, "trial 下 model test 提示无需测试连接");

            // custom：mode 回 custom；未配齐 test exit 2
            File.WriteAllText(settingsPath, "{\"ai\":{\"mode\":\"custom\"}}\n", new UTF8Encoding(false));
            (exit, output, err) = Capture(() => Panz.Cli.Program.ModelCommand(["model", "show", "--file", modelPath]));
            T.Eq(0, exit, "model show custom exit 0");
            T.Contains("mode    = custom", output, "model show 显示当前 mode=custom");
            (exit, output, err) = Capture(() => Panz.Cli.Program.ModelCommand(["model", "test", "--file", modelPath]));
            T.Eq(2, exit, "custom 未配齐 model test exit 2");
            T.Contains("未配置完整", err, "custom 未配齐提示");
        }
        finally
        {
            if (oldSettings is null) { try { File.Delete(settingsPath); } catch { } }
            else File.WriteAllText(settingsPath, oldSettings, new UTF8Encoding(false));
            try { File.Delete(modelPath); } catch { }
        }
    }

    // ---------------- status / 查询 / 自动检查 ----------------

    private static (int Exit, string Out, string Err) Capture(Func<int> action)
    {
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        var swOut = new StringWriter();
        var swErr = new StringWriter();
        Console.SetOut(swOut);
        Console.SetError(swErr);
        try
        {
            var code = action();
            return (code, swOut.ToString(), swErr.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }

    private static async Task<(int Exit, string Out, string Err)> CaptureAsync(Func<Task<int>> action)
    {
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        var swOut = new StringWriter();
        var swErr = new StringWriter();
        Console.SetOut(swOut);
        Console.SetError(swErr);
        try
        {
            var code = await action();
            return (code, swOut.ToString(), swErr.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }

    private static void ResetLocalConfig()
    {
        if (File.Exists(CliConfig.FilePath)) File.Delete(CliConfig.FilePath);
    }

    private static void WriteActiveLicense()
    {
        var cfg = new CliConfig { License = TestLicenses.Section(VecDisplayP, "2099-12-31", 1700000000, DeviceA) };
        var err = cfg.Save();
        T.Check(err is null, "写本地许可：" + err);
    }

    private static void TestStatusJson(bool activated)
    {
        ResetLocalConfig();
        if (activated) WriteActiveLicense();
        var (exit, output, _) = Capture(() => ActivateCommands.Status(["--json"]));
        T.Eq(0, exit, "status 退出码 0");
        using var doc = JsonDocument.Parse(output.Trim());
        var root = doc.RootElement;
        T.Eq("builtin", root.GetProperty("rules").GetProperty("source").GetString(), "未安装外部规则时 rules.source=builtin");
        T.Eq(1, root.GetProperty("rules").GetProperty("v").GetInt32(), "未安装外部规则时 rules.v=1");

        if (!activated)
        {
            T.Eq(JsonValueKind.Null, root.GetProperty("license").ValueKind, "未激活 license=null");
            T.Check(root.GetProperty("trial").GetBoolean(), "未激活 trial=true");
        }
        else
        {
            var lic = root.GetProperty("license");
            T.Eq(VecDisplayP, lic.GetProperty("code").GetString(), "已激活 license.code 为格式化展示码");
            T.Eq("2099-12-31", lic.GetProperty("expiresAt").GetString(), "已激活 license.expiresAt");
            T.Eq(1700000000L, lic.GetProperty("activatedAt").GetInt64(), "已激活 license.activatedAt");
            T.Check(!lic.GetProperty("expired").GetBoolean(), "已激活 license.expired=false");
            T.Check(!lic.TryGetProperty("rules" + "Expired", out _), "status --json 的 license 段没有已删除的第二个到期字段");
            T.Check(!root.GetProperty("trial").GetBoolean(), "已激活 trial=false");
        }
    }

    private static void TestStatusJsonTampered()
    {
        // 本地 LICENSE 里许可串验签通过、但 payload 的码格式非法（只有服务端签得出这种；运行时防御判无效）
        // → 按未激活（license=null、试用档）
        ResetLocalConfig();
        var badCfg = new CliConfig { License = TestLicenses.Section("P-7K3M-9Q2X-4TRD-8VWI", "2099-12-31", 1700000000, DeviceA) };
        T.Check(badCfg.Save() is null, "写本地坏码许可（payload 里码格式非法）");
        var (exit, output, err) = Capture(() => ActivateCommands.Status(["--json"]));
        T.Eq(0, exit, "坏码 status 退出码 0");
        T.Eq(string.Empty, err, "坏码 status：验签通过，stderr 无提示");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Eq(JsonValueKind.Null, doc.RootElement.GetProperty("license").ValueKind, "坏码 status license=null");
            T.Check(doc.RootElement.GetProperty("trial").GetBoolean(), "坏码 status 按试用档");
        }

        // 手改 LICENSE 里的许可串（把 payload 的到期日从 2027-12-16 改晚到 2099-12-31）→ 验签失败，按未激活（试用档）：
        // 本地不再「按文件判到期」，到期 / 码 / 设备都以服务端签发的 payload 为准
        var good = TestLicenses.Section(VecDisplayP, "2027-12-16", 1700000000, DeviceA);
        T.Check(new CliConfig { License = good }.Save() is null, "写正常许可（供手改用）");
        var tampered = TestLicenses.ReplaceInPayload(good.Raw, "2027-12-16", "2099-12-31");
        T.Check(new CliConfig { License = good with { Raw = tampered } }.Save() is null, "写手改到期日的许可串");
        (exit, output, err) = Capture(() => ActivateCommands.Status(["--json"]));
        T.Eq(0, exit, "手改到期日 status 退出码 0");
        T.Contains("许可串无效", err, "手改到期日：stderr 提示许可串无效（按未激活处理）");
        T.Contains("验签失败", err, "手改到期日：stderr 给出原因验签失败");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Eq(JsonValueKind.Null, doc.RootElement.GetProperty("license").ValueKind, "手改到期日：license=null（按未激活）");
            T.Check(doc.RootElement.GetProperty("trial").GetBoolean(), "手改到期日：trial=true（试用档）");
        }

        // 旧 AES 信封 LICENSE 同样按未激活（不迁移、不自动 refresh）
        File.WriteAllText(CliConfig.FilePath, "{\"v\":1,\"nonce\":\"AAAAAAAAAAAAAAAA\",\"data\":\"BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB\"}");
        (exit, output, err) = Capture(() => ActivateCommands.Status(["--json"]));
        T.Eq(0, exit, "旧 AES 信封 status 退出码 0");
        T.Contains("按未激活处理", err, "旧 AES 信封：stderr 提示按未激活处理");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Eq(JsonValueKind.Null, doc.RootElement.GetProperty("license").ValueKind, "旧 AES 信封：license=null");
            T.Check(doc.RootElement.GetProperty("trial").GetBoolean(), "旧 AES 信封：trial=true");
        }
        ResetLocalConfig();
    }

    private static void TestStatusExpired()
    {
        // 本地许可到期日 2020-01-01（肯定已过）→ 已过期：文本与 --json 都明确、trial=true
        ResetLocalConfig();
        var cfg = new CliConfig { License = TestLicenses.Section(VecDisplayP, "2020-01-01", 1700000000, DeviceA) };
        T.Check(cfg.Save() is null, "写已过期本地许可");

        var (exit, jsonOut, _) = Capture(() => ActivateCommands.Status(["--json"]));
        T.Eq(0, exit, "过期 status --json 退出码 0");
        using (var doc = JsonDocument.Parse(jsonOut.Trim()))
        {
            var root = doc.RootElement;
            var lic = root.GetProperty("license");
            T.Eq(VecDisplayP, lic.GetProperty("code").GetString(), "过期 status license.code");
            T.Eq("2020-01-01", lic.GetProperty("expiresAt").GetString(), "过期 status license.expiresAt");
            T.Check(lic.GetProperty("expired").GetBoolean(), "过期 status license.expired=true");
            T.Check(!lic.TryGetProperty("rules" + "Expired", out _), "过期 status 无第二个到期字段");
            T.Check(root.GetProperty("trial").GetBoolean(), "过期 status trial=true（回到试用档）");
        }

        var (exit2, textOut, _) = Capture(() => ActivateCommands.Status([]));
        T.Eq(0, exit2, "过期 status 文本退出码 0");
        T.Contains($"激活状态     = 已过期（{VecDisplayP}，到期日 2020-01-01）", textOut, "过期 status 文本显示已过期");
        T.Contains("规则更新     = 已停止", textOut, "过期 status 规则更新已停止");
        T.Contains("查询档位     = 试用档（快照只最新一份、增长 top 3、待复核只给总数；why 全量）", textOut, "过期 status 查询档位为试用档");
        T.Check(!textOut.Contains("已激活", StringComparison.Ordinal), "过期 status 文本不再出现「已激活」");

        // 未过期：文本维持「已激活 / 可用 / 完整」
        ResetLocalConfig();
        WriteActiveLicense();
        var (exit3, okOut, _) = Capture(() => ActivateCommands.Status([]));
        T.Eq(0, exit3, "未过期 status 文本退出码 0");
        T.Contains($"激活状态     = 已激活（{VecDisplayP}，到期日 2099-12-31）", okOut, "未过期 status 显示已激活");
        T.Contains("规则更新     = 可用", okOut, "未过期 status 规则更新可用");
        T.Contains("查询档位     = 完整（非试用档）", okOut, "未过期 status 查询档位完整");
        ResetLocalConfig();
    }

    private static string BuildQueryDb(out long latestId, out long firstId)
    {
        var db = Path.Combine(_tempRoot, "query-" + Guid.NewGuid().ToString("N")[..6] + ".db");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        const long mb = 1024 * 1024;
        using var store = Store.Open(db);

        var s1 = store.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev", "{}", DateTimeOffset.Parse("2026-12-01T00:00:00Z"));
        var rootDir = store.GetOrCreateDir("C:\\", null, 0);
        var app1 = store.GetOrCreateDir("C:\\Data\\App1", rootDir, 1);
        var app2 = store.GetOrCreateDir("C:\\Data\\App2", rootDir, 1);
        store.InsertMetrics([
            new MetricRow(SnapshotId: s1, DirId: rootDir, Alloc: 3 * mb, Link: 0, SelfAlloc: 0, FileCount: 0, CloudCount: 0, Delta: 0),
            new MetricRow(SnapshotId: s1, DirId: app1, Alloc: 1 * mb, Link: 0, SelfAlloc: 1 * mb, FileCount: 2, CloudCount: 0, Delta: 0),
            new MetricRow(SnapshotId: s1, DirId: app2, Alloc: 1 * mb, Link: 0, SelfAlloc: 1 * mb, FileCount: 2, CloudCount: 0, Delta: 0),
        ]);
        store.FinishSnapshot(s1, "done", 10);

        var s2 = store.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev", "{}", DateTimeOffset.Parse("2026-12-02T00:00:00Z"));
        var grow1 = store.GetOrCreateDir("C:\\Data\\Grow1", rootDir, 1);
        var growHome = store.GetOrCreateDir(home + "\\GrowHome", rootDir, 1);
        var grow3 = store.GetOrCreateDir("C:\\Data\\Grow3", rootDir, 1);
        var grow4 = store.GetOrCreateDir("C:\\Data\\Grow4", rootDir, 1);
        var grow5 = store.GetOrCreateDir("C:\\Data\\Grow5", rootDir, 1);
        store.InsertMetrics([
            new MetricRow(SnapshotId: s2, DirId: rootDir, Alloc: 3 * mb + 25 * mb, Link: 0, SelfAlloc: 0, FileCount: 0, CloudCount: 0, Delta: 25 * mb),
            new MetricRow(SnapshotId: s2, DirId: grow1, Alloc: 9 * mb, Link: 0, SelfAlloc: 9 * mb, FileCount: 3, CloudCount: 0, Delta: 9 * mb),
            new MetricRow(SnapshotId: s2, DirId: growHome, Alloc: 7 * mb, Link: 0, SelfAlloc: 7 * mb, FileCount: 3, CloudCount: 0, Delta: 7 * mb),
            new MetricRow(SnapshotId: s2, DirId: grow3, Alloc: 5 * mb, Link: 0, SelfAlloc: 5 * mb, FileCount: 3, CloudCount: 0, Delta: 5 * mb),
            new MetricRow(SnapshotId: s2, DirId: grow4, Alloc: 3 * mb, Link: 0, SelfAlloc: 3 * mb, FileCount: 3, CloudCount: 0, Delta: 3 * mb),
            new MetricRow(SnapshotId: s2, DirId: grow5, Alloc: 1 * mb, Link: 0, SelfAlloc: 1 * mb, FileCount: 3, CloudCount: 0, Delta: 1 * mb),
        ]);
        store.FinishSnapshot(s2, "done", 10);

        store.UpsertPending([
            new PendingRow(Path: "C:\\Data\\App1", Alloc: 5 * mb, RawAlloc: 5 * mb, OwnAlloc: 5 * mb, Files: 3, GuessCat: "", SubCat: "", WideParent: "", Reason: "r1", Form: "app", Cat: "开发", App: "App1", Note: "结论A"),
            new PendingRow(Path: "C:\\Data\\App2", Alloc: 3 * mb, RawAlloc: 3 * mb, OwnAlloc: 3 * mb, Files: 3, GuessCat: "工具", SubCat: "", WideParent: "", Reason: "r2", App: "App2"),
            new PendingRow(Path: "C:\\Data\\Big1", Alloc: 2 * mb, RawAlloc: 2 * mb, OwnAlloc: 2 * mb, Files: 2, GuessCat: "", SubCat: "", WideParent: "", Reason: "r3", Cat: "开发", App: "App1"),
            new PendingRow(Path: "C:\\Data\\Small", Alloc: 512 * 1024, RawAlloc: 512 * 1024, OwnAlloc: 512 * 1024, Files: 1, GuessCat: "", SubCat: "", WideParent: "", Reason: "r4", Cat: "工具"),
        ]);

        latestId = s2;
        firstId = s1;
        return db;
    }

    private static void TestQueryTrialTier()
    {
        ResetLocalConfig();
        var db = BuildQueryDb(out var latest, out _);

        var (exit, output, _) = Capture(() => QueryCommands.Snapshots(["--json", "--db", db]));
        T.Eq(0, exit, "trial snapshots 退出码");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(root.GetProperty("trial").GetBoolean(), "trial snapshots trial=true");
            T.Eq(1, root.GetProperty("items").GetArrayLength(), "trial snapshots 只 1 行");
            T.Check(root.GetProperty("truncated").GetBoolean(), "trial snapshots 带截断");
            T.Eq(latest, root.GetProperty("items")[0].GetProperty("id").GetInt64(), "trial snapshots 是最新一份");
        }

        (exit, output, _) = Capture(() => QueryCommands.Growth(["--json", "--db", db]));
        T.Eq(0, exit, "trial growth 退出码");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(root.GetProperty("trial").GetBoolean(), "trial growth trial=true");
            T.Eq(3, root.GetProperty("items").GetArrayLength(), "trial growth 只 top 3");
            T.Check(root.GetProperty("truncated").GetBoolean(), "trial growth 带截断");
            T.Eq(9 * 1024 * 1024L, root.GetProperty("items")[0].GetProperty("delta").GetInt64(), "增长排序 desc");
        }

        (exit, output, _) = Capture(() => QueryCommands.Pending(["--json", "--db", db]));
        T.Eq(0, exit, "trial pending 退出码");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(root.GetProperty("trial").GetBoolean(), "trial pending trial=true");
            T.Eq(4, root.GetProperty("total").GetInt32(), "trial pending 只给总数");
            T.Check(!root.TryGetProperty("groups", out _), "trial pending 不给分类汇总");
            T.Check(!root.TryGetProperty("items", out _), "trial pending 不给明细");
        }
    }

    private static void TestQueryExpiredTier()
    {
        ResetLocalConfig();
        var expiredCfg = new CliConfig { License = TestLicenses.Section(VecDisplayP, "2020-01-01", 1700000000, DeviceA) };
        T.Check(expiredCfg.Save() is null, "写已过期本地许可（查询用）");
        var db = BuildQueryDb(out var latest, out _);

        // --json：正常输出试用档（trial:true、限幅），一行 JSON、不打印提示
        var (exit, output, err) = Capture(() => QueryCommands.Snapshots(["--json", "--db", db]));
        T.Eq(0, exit, "过期 snapshots --json 退出码 0");
        T.Eq("", err, "过期 snapshots --json 不打印提示");
        T.Eq(1, output.Trim().Split('\n').Length, "过期 snapshots --json 只有一行 JSON");
        T.Check(output.TrimStart().StartsWith('{'), "过期 snapshots --json 是 JSON");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(root.GetProperty("trial").GetBoolean(), "过期 snapshots trial=true");
            T.Eq(1, root.GetProperty("limit").GetInt32(), "过期 snapshots 限 1 份");
            T.Eq(1, root.GetProperty("items").GetArrayLength(), "过期 snapshots 只最新 1 条");
            T.Check(root.GetProperty("truncated").GetBoolean(), "过期 snapshots 带截断");
            T.Eq(latest, root.GetProperty("items")[0].GetProperty("id").GetInt64(), "过期 snapshots 是最新一份");
        }

        (exit, output, err) = Capture(() => QueryCommands.Growth(["--json", "--db", db]));
        T.Eq(0, exit, "过期 growth --json 退出码 0");
        T.Eq("", err, "过期 growth --json 不打印提示");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(root.GetProperty("trial").GetBoolean(), "过期 growth trial=true");
            T.Eq(3, root.GetProperty("items").GetArrayLength(), "过期 growth 只 top 3");
            T.Check(root.GetProperty("truncated").GetBoolean(), "过期 growth 带截断");
        }

        (exit, output, err) = Capture(() => QueryCommands.Pending(["--json", "--db", db]));
        T.Eq(0, exit, "过期 pending --json 退出码 0");
        T.Eq("", err, "过期 pending --json 不打印提示");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(root.GetProperty("trial").GetBoolean(), "过期 pending trial=true");
            T.Eq(4, root.GetProperty("total").GetInt32(), "过期 pending 只给总数");
            T.Check(!root.TryGetProperty("groups", out _), "过期 pending 不给分类汇总");
            T.Check(!root.TryGetProperty("items", out _), "过期 pending 不给明细");
        }

        // 文本模式：首行区分「已过期」，提示含「已过期」「已回到试用档」与各命令对应限幅
        (exit, output, err) = Capture(() => QueryCommands.Snapshots(["--db", db]));
        T.Eq(0, exit, "过期 snapshots 文本退出码 0");
        T.Eq("", err, "过期 snapshots 文本无 stderr");
        T.Eq("激活码已过期（到期日 2020-01-01）：已回到试用档，snapshots 只显示最新一份（续期或重新激活后恢复完整）。",
            output.Split('\n')[0].Trim(), "过期 snapshots 首行提示");

        (exit, output, _) = Capture(() => QueryCommands.Growth(["--db", db]));
        T.Eq(0, exit, "过期 growth 文本退出码 0");
        T.Eq("激活码已过期（到期日 2020-01-01）：已回到试用档，growth 只显示 top 3（续期或重新激活后恢复完整）。",
            output.Split('\n')[0].Trim(), "过期 growth 首行提示");

        (exit, output, _) = Capture(() => QueryCommands.Pending(["--db", db]));
        T.Eq(0, exit, "过期 pending 文本退出码 0");
        T.Eq("激活码已过期（到期日 2020-01-01）：已回到试用档，pending 只给总数（续期或重新激活后恢复完整）。",
            output.Split('\n')[0].Trim(), "过期 pending 首行提示");

        // 未激活首行仍是「试用档：未激活…」（与已过期区分）
        ResetLocalConfig();
        (exit, output, _) = Capture(() => QueryCommands.Snapshots(["--db", db]));
        T.Eq(0, exit, "未激活 snapshots 文本退出码 0");
        T.Check(output.Split('\n')[0].StartsWith("试用档：未激活", StringComparison.Ordinal), "未激活 snapshots 首行仍为未激活提示");
        ResetLocalConfig();
    }

    private static void TestQueryFullTier()
    {
        ResetLocalConfig();
        WriteActiveLicense();
        var db = BuildQueryDb(out var latest, out var first);

        // snapshots：完整档列全部，--limit 生效，强制上限 100
        var (exit, output, _) = Capture(() => QueryCommands.Snapshots(["--json", "--limit", "10", "--db", db]));
        T.Eq(0, exit, "full snapshots 退出码");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(!root.GetProperty("trial").GetBoolean(), "已激活不是试用档");
            T.Eq(2, root.GetProperty("items").GetArrayLength(), "full snapshots 全部 2 份");
            T.Check(!root.GetProperty("truncated").GetBoolean(), "full snapshots 不截断");
            T.Eq(latest, root.GetProperty("items")[0].GetProperty("id").GetInt64(), "快照降序：最新在前");
        }

        (exit, output, _) = Capture(() => QueryCommands.Snapshots(["--json", "--limit", "1", "--db", db]));
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Eq(1, doc.RootElement.GetProperty("items").GetArrayLength(), "snapshots --limit 1");
            T.Check(doc.RootElement.GetProperty("truncated").GetBoolean(), "snapshots --limit 1 截断");
        }

        (exit, output, _) = Capture(() => QueryCommands.Snapshots(["--json", "--limit", "9999", "--db", db]));
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq(QueryCommands.MaxLimit, doc.RootElement.GetProperty("limit").GetInt32(), "snapshots limit 强制上限 100");

        // growth：默认给全部正增长 5 条，家目录路径折叠 ~
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        (exit, output, _) = Capture(() => QueryCommands.Growth(["--json", "--db", db]));
        T.Eq(0, exit, "full growth 退出码");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(!root.GetProperty("trial").GetBoolean(), "已激活 growth 不是试用档");
            T.Eq(latest, root.GetProperty("snapshot").GetInt64(), "growth 默认最新快照");
            T.Eq(first, root.GetProperty("previous").GetInt64(), "growth previous=上一份");
            T.Eq(5, root.GetProperty("items").GetArrayLength(), "growth 5 条正增长");
            T.Eq(PathFold.Fold(home + "\\GrowHome"), root.GetProperty("items")[1].GetProperty("path").GetString(), "growth 家目录折叠 ~");
        }

        (exit, output, _) = Capture(() => QueryCommands.Growth(["--json", "--limit", "2", "--db", db]));
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Eq(2, doc.RootElement.GetProperty("items").GetArrayLength(), "growth --limit 2");
            T.Check(doc.RootElement.GetProperty("truncated").GetBoolean(), "growth --limit 2 截断");
        }

        // growth 可指定快照（第一份没有上一份可比）
        (exit, _, var err) = Capture(() => QueryCommands.Growth(["--json", "--snapshot", first.ToString(), "--db", db]));
        T.Eq(2, exit, "growth 首份无可比上一份 → 退出码 2");
        T.Contains("没有可比上一份", err, "growth 首份提示");

        // pending：默认按占用倒序（不再按类别汇总）；form/app/cat/note 取 pending_items 原值（NULL→空串，不用 GuessCat 兜底）
        (exit, output, _) = Capture(() => QueryCommands.Pending(["--json", "--db", db]));
        T.Eq(0, exit, "full pending 退出码");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(!root.GetProperty("trial").GetBoolean(), "full pending trial=false");
            T.Eq(4, root.GetProperty("total").GetInt32(), "pending 总数");
            T.Eq(4, root.GetProperty("matched").GetInt32(), "pending 默认 matched=total");
            T.Eq(4, root.GetProperty("items").GetArrayLength(), "pending 默认列出全部 items");
            T.Check(!root.TryGetProperty("groups", out _), "pending 不再输出按类别汇总 groups");
            var items = root.GetProperty("items");
            T.Eq(5 * 1024 * 1024L, items[0].GetProperty("alloc").GetInt64(), "pending 按占用倒序：第一条最大");
            T.Eq(3 * 1024 * 1024L, items[1].GetProperty("alloc").GetInt64(), "pending 按占用倒序：第二条");
            T.Eq(2 * 1024 * 1024L, items[2].GetProperty("alloc").GetInt64(), "pending 按占用倒序：第三条");
            T.Eq("C:\\Data\\App1", items[0].GetProperty("path").GetString(), "pending 第一条路径");
            T.Eq(3, items[0].GetProperty("files").GetInt32(), "pending items.files");
            T.Eq("app", items[0].GetProperty("form").GetString(), "pending form 取原值");
            T.Eq("App1", items[0].GetProperty("app").GetString(), "pending app 取原值");
            T.Eq("开发", items[0].GetProperty("cat").GetString(), "pending cat 取原值");
            T.Eq("结论A", items[0].GetProperty("note").GetString(), "pending note 取原值");
            T.Eq("r1", items[0].GetProperty("reason").GetString(), "pending reason 取原值");
            T.Eq("", items[1].GetProperty("form").GetString(), "pending NULL form → 空串");
            T.Eq("", items[1].GetProperty("cat").GetString(), "pending NULL cat → 空串（不用 GuessCat 工具 兜底）");
            T.Eq("", items[1].GetProperty("note").GetString(), "pending NULL note → 空串");
        }

        // pending 文本：按占用倒序 + form/app/cat/path 行
        (exit, output, _) = Capture(() => QueryCommands.Pending(["--db", db]));
        T.Eq(0, exit, "full pending 文本退出码");
        T.Eq("待复核 4 条，按占用倒序（全部）", output.Split('\n')[0].Trim(), "pending 文本首行");
        T.Contains("app  App1/开发  C:\\Data\\App1", output, "pending 文本行含 form / app/cat / path");
        T.Contains("—  —/工具  C:\\Data\\Small", output, "pending 文本 NULL form/app 打 —");

        // pending 按类别筛（按 Cat 列，不用 GuessCat 兜底）
        (exit, output, _) = Capture(() => QueryCommands.Pending(["--json", "--cat", "开发", "--db", db]));
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Eq(2, root.GetProperty("matched").GetInt32(), "pending --cat 开发 筛出 2 条");
            T.Eq(5 * 1024 * 1024L, root.GetProperty("items")[0].GetProperty("alloc").GetInt64(), "按占用降序");
        }

        // --cat 不再把 GuessCat=工具（Cat 为 NULL）算进「工具」
        (exit, output, _) = Capture(() => QueryCommands.Pending(["--json", "--cat", "工具", "--db", db]));
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Eq(1, root.GetProperty("matched").GetInt32(), "pending --cat 工具 只认 Cat 列（Small），不认 GuessCat");
        }

        // pending 按应用筛
        (exit, output, _) = Capture(() => QueryCommands.Pending(["--json", "--app", "App1", "--db", db]));
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq(2, doc.RootElement.GetProperty("matched").GetInt32(), "pending --app App1 筛出 2 条");

        // pending 按体积筛
        (exit, output, _) = Capture(() => QueryCommands.Pending(["--json", "--min-size", "1", "--db", db]));
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq(3, doc.RootElement.GetProperty("matched").GetInt32(), "pending --min-size 1 筛出 3 条");

        // 组合筛 + limit 上限
        (exit, output, _) = Capture(() => QueryCommands.Pending(["--json", "--cat", "开发", "--min-size", "4", "--limit", "9999", "--db", db]));
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Eq(1, doc.RootElement.GetProperty("matched").GetInt32(), "pending 类别+体积组合筛出 1 条");
            T.Eq(QueryCommands.MaxLimit, doc.RootElement.GetProperty("limit").GetInt32(), "pending limit 强制上限 100");
        }

        ResetLocalConfig();
    }

    // ---------------- overview / pending apply / growth between / gate / view / why --json ----------------

    private static string NewDbPath(string tag)
        => Path.Combine(_tempRoot, tag + "-" + Guid.NewGuid().ToString("N")[..6] + ".db");

    private static string WriteInput(string name, string text)
    {
        var path = Path.Combine(_tempRoot, name + "-" + Guid.NewGuid().ToString("N")[..6] + ".json");
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    /// <summary>待复核表 + 规则表 + 归属表的全量指纹（比较「改没改库」用）。</summary>
    private static string PendingSnapshotState(string db)
    {
        using var store = Store.Open(db);
        var sb = new StringBuilder();
        foreach (var p in store.ReadPendingAll().OrderBy(p => p.Path, StringComparer.Ordinal))
        {
            sb.Append('P').Append('|').Append(p.Path).Append('|').Append(p.Form).Append('|').Append(p.App)
              .Append('|').Append(p.Cat).Append('|').Append(p.Note).Append('|').Append(p.Confidence)
              .Append('|').Append(p.CandPattern).Append('|').Append(p.CatInferred).Append('|').Append(p.NameReview)
              .Append('\n');
        }
        foreach (var r in store.ReadAppMapRules("C").Concat(store.ReadAppMapRules("D"))
                     .OrderBy(r => r.Key, StringComparer.Ordinal).ThenBy(r => r.IsPattern))
        {
            sb.Append('R').Append('|').Append(r.Key).Append('|').Append(r.IsPattern).Append('|').Append(r.Form)
              .Append('|').Append(r.App).Append('|').Append(r.Cat).Append('|').Append(r.Note)
              .Append('|').Append(r.Source).Append('\n');
        }
        using var cmd = store.Connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM dir_attribution";
        sb.Append("A|").Append(cmd.ExecuteScalar()).Append('\n');
        return sb.ToString();
    }

    private static void TestOverview()
    {
        const long mb = 1024 * 1024;
        ResetLocalConfig();

        var db = NewDbPath("overview");
        long snapOk, snapDiff, snapNull;
        {
            using var store = Store.Open(db);
            var root = store.GetOrCreateDir("C:\\", null, 0);
            var a = store.GetOrCreateDir("C:\\A", root, 1);

            // 闭合 true：used 55MB = tree 50 + reserved 2 + hidden 2 + meta 1
            var totalsOk = "{\"total\":104857600,\"used\":57671680,\"avail\":47185920,\"reserved\":2097152,"
                         + "\"storageReserve\":1048576,\"metaBytes\":1048576,\"scanSec\":7,\"cluster\":4096}";
            snapOk = store.BeginSnapshot("C:\\", "elevated", "mft", 4, "rev", totalsOk,
                DateTimeOffset.Parse("2026-12-19T15:50:00Z"));
            store.InsertMetrics([
                new MetricRow(snapOk, root, 50 * mb, 0, 2 * mb, 4, 0, 0),
                new MetricRow(snapOk, a, 50 * mb, 0, 48 * mb, 10, 0, 0),
            ]);
            store.FinishSnapshot(snapOk, "done", 10);

            // 闭合 false：used 10MB < 目录树 50MB → hidden 夹到 0，等式对不上
            var totalsDiff = "{\"total\":104857600,\"used\":10485760,\"avail\":94371840,\"reserved\":0,"
                           + "\"storageReserve\":0,\"metaBytes\":0,\"scanSec\":3,\"cluster\":4096}";
            snapDiff = store.BeginSnapshot("C:\\", "elevated", "mft", 4, "rev", totalsDiff,
                DateTimeOffset.Parse("2026-12-19T16:00:00Z"));
            store.InsertMetrics([
                new MetricRow(snapDiff, root, 50 * mb, 0, 2 * mb, 4, 0, 0),
                new MetricRow(snapDiff, a, 50 * mb, 0, 48 * mb, 10, 0, 0),
            ]);
            store.FinishSnapshot(snapDiff, "done", 10);

            // 闭合 null：metaBytes 没采到（-1）
            var totalsNull = "{\"total\":104857600,\"used\":57671680,\"avail\":47185920,\"reserved\":0,\"storageReserve\":-1}";
            snapNull = store.BeginSnapshot("C:\\", "normal", "ntquery", 4, "rev", totalsNull,
                DateTimeOffset.Parse("2026-12-19T17:00:00Z"));
            store.InsertMetrics([
                new MetricRow(snapNull, root, 50 * mb, 0, 2 * mb, 4, 0, 0),
                new MetricRow(snapNull, a, 50 * mb, 0, 48 * mb, 10, 0, 0),
            ]);
            store.FinishSnapshot(snapNull, "done", 10);
        }

        using (var store = Store.Open(db))
        {
            var ok = DashboardExport.Overview(store, snapOk);
            T.Eq(snapOk, ok.Id, "overview id");
            T.Eq("C:\\", ok.Root, "overview root");
            T.Eq("elevated", ok.Mode, "overview mode");
            T.Eq("mft", ok.Engine, "overview engine");
            T.Check(ok.StartedAt.Length > 0 && ok.Stamp.Length > 0, "overview startedAt/stamp 非空");
            T.Eq(100 * mb, ok.Total, "overview total");
            T.Eq(55 * mb, ok.Used, "overview used");
            T.Eq(45 * mb, ok.Avail, "overview avail");
            T.Eq(2 * mb, ok.Reserved, "overview reserved");
            T.Eq(1 * mb, ok.StorageReserve, "overview storageReserve");
            T.Eq(1 * mb, ok.MetaBytes, "overview metaBytes");
            T.Eq(2 * mb, ok.Hidden, "overview hidden（已扣预留与元数据）");
            T.Eq(50 * mb, ok.Tree, "overview tree = TotalAlloc");
            T.Eq(0L, ok.LinkTotal, "overview linkTotal");
            T.Eq(4L, ok.Files, "overview files（卷根 file_count）");
            T.Eq(2L, ok.Dirs, "overview dirs = view.Tree.Count");
            T.Eq(7L, ok.ScanSec, "overview scanSec");
            T.Eq(4096L, ok.Cluster, "overview cluster");
            T.Eq<bool?>(true, ok.ClosureOk, "overview closureOk=true");

            var diff = DashboardExport.Overview(store, snapDiff);
            T.Eq(0L, diff.Hidden, "overview DIFF hidden 夹到 0");
            T.Eq<bool?>(false, diff.ClosureOk, "overview closureOk=false（DIFF）");

            var nul = DashboardExport.Overview(store, snapNull);
            T.Eq(-1L, nul.MetaBytes, "overview null metaBytes=-1");
            T.Eq<bool?>(null, nul.ClosureOk, "overview 任一未知 closureOk=null");
        }

        // 试用档（未激活）：缺省/最新可用，显式旧 id 拒绝 exit 3
        var (exit, output, err) = Capture(() => QueryCommands.Overview(["--json", "--db", db]));
        T.Eq(0, exit, "overview 未激活缺省 exit 0");
        T.Eq("", err, "overview 未激活缺省无 stderr");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Eq(snapNull, root.GetProperty("snapshot").GetProperty("id").GetInt64(), "overview 缺省取最新 done");
            T.Eq("C:\\", root.GetProperty("snapshot").GetProperty("root").GetString(), "overview JSON snapshot.root");
            T.Check(root.GetProperty("snapshot").GetProperty("startedAt").GetString()!.Length > 0, "overview JSON snapshot.startedAt");
            T.Check(root.GetProperty("snapshot").GetProperty("stamp").GetString()!.Length > 0, "overview JSON snapshot.stamp");
            T.Eq("normal", root.GetProperty("snapshot").GetProperty("mode").GetString(), "overview JSON snapshot.mode");
            T.Eq("ntquery", root.GetProperty("snapshot").GetProperty("engine").GetString(), "overview JSON snapshot.engine");
            var vol = root.GetProperty("volume");
            T.Eq(100 * mb, vol.GetProperty("total").GetInt64(), "overview JSON volume.total");
            T.Eq(55 * mb, vol.GetProperty("used").GetInt64(), "overview JSON volume.used");
            T.Eq(45 * mb, vol.GetProperty("avail").GetInt64(), "overview JSON volume.avail");
            T.Eq(0L, vol.GetProperty("reserved").GetInt64(), "overview JSON volume.reserved");
            T.Eq(-1L, vol.GetProperty("storageReserve").GetInt64(), "overview JSON volume.storageReserve");
            T.Eq(-1L, vol.GetProperty("metaBytes").GetInt64(), "overview JSON volume.metaBytes");
            T.Eq(5 * mb, vol.GetProperty("hidden").GetInt64(), "overview JSON volume.hidden");
            T.Eq(50 * mb, vol.GetProperty("tree").GetInt64(), "overview JSON volume.tree");
            T.Eq(0L, vol.GetProperty("linkTotal").GetInt64(), "overview JSON volume.linkTotal");
            T.Eq(4L, vol.GetProperty("files").GetInt64(), "overview JSON volume.files");
            T.Eq(2L, vol.GetProperty("dirs").GetInt64(), "overview JSON volume.dirs");
            T.Eq(0L, vol.GetProperty("scanSec").GetInt64(), "overview JSON volume.scanSec 缺省 0");
            T.Eq(4096L, vol.GetProperty("cluster").GetInt64(), "overview JSON volume.cluster 兜底 4096");
            var cards = root.GetProperty("cards");
            T.Eq(50 * mb, cards.GetProperty("tree").GetInt64(), "overview JSON cards.tree");
            T.Eq(0L, cards.GetProperty("reserved").GetInt64(), "overview JSON cards.reserved");
            T.Eq(5 * mb, cards.GetProperty("hidden").GetInt64(), "overview JSON cards.hidden");
            T.Eq(-1L, cards.GetProperty("meta").GetInt64(), "overview JSON cards.meta");
            T.Eq(JsonValueKind.Null, root.GetProperty("closureOk").ValueKind, "overview JSON closureOk=null");
            T.Check(!root.TryGetProperty("trial", out _), "overview JSON 不加 trial 字段");
        }

        (exit, output, err) = Capture(() => QueryCommands.Overview(["--json", "--db", db, "--snapshot", snapOk.ToString()]));
        T.Eq(3, exit, "overview 试用档显式旧 id --json exit 3");
        T.Eq("", err, "overview TRIAL_LIMIT --json 不打 stderr");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Eq("TRIAL_LIMIT", root.GetProperty("error").GetString(), "overview 旧 id error=TRIAL_LIMIT");
            T.Eq(snapNull, root.GetProperty("latest").GetInt64(), "overview 旧 id latest=最新");
            T.Contains($"试用档只能看最新快照（#{snapNull}）", root.GetProperty("message").GetString(), "overview TRIAL_LIMIT message");
        }
        (exit, output, err) = Capture(() => QueryCommands.Overview(["--db", db, "--snapshot", snapOk.ToString()]));
        T.Eq(3, exit, "overview 试用档显式旧 id 文本 exit 3");
        T.Eq("", output, "overview 旧 id 文本无 stdout");
        T.Eq($"试用档只能看最新快照（#{snapNull}）；激活后可看任意历史快照。", err.Trim(), "overview 旧 id 文本 stderr 文案");

        // 已过期：规则同 view，首句「激活码已过期（到期日 D）」
        var expiredCfg = new CliConfig { License = TestLicenses.Section(VecDisplayP, "2020-01-01", 1700000000, DeviceA) };
        T.Check(expiredCfg.Save() is null, "写已过期本地许可（overview）");
        (exit, output, _) = Capture(() => QueryCommands.Overview(["--json", "--db", db, "--snapshot", snapOk.ToString()]));
        T.Eq(3, exit, "overview 已过期旧 id exit 3");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Contains("激活码已过期（到期日 2020-01-01）：试用档只能看最新快照（#", doc.RootElement.GetProperty("message").GetString(), "overview 已过期 message");
        (exit, _, err) = Capture(() => QueryCommands.Overview(["--db", db, "--snapshot", snapOk.ToString()]));
        T.Check(err.StartsWith("激活码已过期（到期日 2020-01-01）：试用档只能看最新快照（#" + snapNull + "）", StringComparison.Ordinal), "overview 已过期 stderr");
        (exit, _, _) = Capture(() => QueryCommands.Overview(["--json", "--db", db, "--snapshot", snapNull.ToString()]));
        T.Eq(0, exit, "overview 已过期看最新允许");

        // 已激活：任意快照；文本四段闭合 OK / DIFF / 未知，exit 0
        ResetLocalConfig();
        WriteActiveLicense();
        (exit, output, _) = Capture(() => QueryCommands.Overview(["--json", "--db", db, "--snapshot", snapOk.ToString()]));
        T.Eq(0, exit, "overview 已激活旧快照 exit 0");
        T.Eq(1, output.Trim().Split('\n').Length, "overview --json 单行紧凑");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(root.GetProperty("closureOk").GetBoolean(), "overview JSON closureOk=true");
            T.Eq(2 * mb, root.GetProperty("cards").GetProperty("reserved").GetInt64(), "overview JSON reserved");
            T.Eq(1 * mb, root.GetProperty("cards").GetProperty("meta").GetInt64(), "overview JSON meta");
            T.Eq(1 * mb, root.GetProperty("volume").GetProperty("storageReserve").GetInt64(), "overview JSON storageReserve");
            T.Eq(7L, root.GetProperty("volume").GetProperty("scanSec").GetInt64(), "overview JSON scanSec");
        }

        (exit, output, _) = Capture(() => QueryCommands.Overview(["--db", db, "--snapshot", snapOk.ToString()]));
        T.Eq(0, exit, "overview 文本 OK exit 0");
        T.Contains("总容量", output, "overview 文本总容量");
        T.Contains("已用", output, "overview 文本已用");
        T.Contains("可用", output, "overview 文本可用");
        T.Contains("目录树", output, "overview 文本四卡：目录树");
        T.Contains("预留存储", output, "overview 文本四卡：预留存储");
        T.Contains("隐藏", output, "overview 文本四卡：隐藏");
        T.Contains("NTFS 元数据", output, "overview 文本四卡：NTFS 元数据");
        T.Contains("OK", output, "overview 文本闭合 OK");
        T.Contains("used", output, "overview 文本闭合等式");

        (exit, output, _) = Capture(() => QueryCommands.Overview(["--db", db, "--snapshot", snapDiff.ToString()]));
        T.Eq(0, exit, "overview 文本 DIFF exit 0（不判错）");
        T.Contains("DIFF", output, "overview 文本 DIFF");

        (exit, output, _) = Capture(() => QueryCommands.Overview(["--db", db, "--snapshot", snapNull.ToString()]));
        T.Eq(0, exit, "overview 文本未知 exit 0");
        T.Contains("未知", output, "overview 文本闭合未知");
        T.Contains("—", output, "overview 文本 -1 打 —");

        // 显式不存在 / 非 done → exit 2
        (exit, _, err) = Capture(() => QueryCommands.Overview(["--db", db, "--snapshot", "999"]));
        T.Eq(2, exit, "overview 不存在快照 exit 2");
        T.Contains("999", err, "overview 不存在快照 stderr");

        // 库不存在 / 无 done 快照 → exit 2
        var missingDb = Path.Combine(_tempRoot, "no-such-overview.db");
        (exit, _, err) = Capture(() => QueryCommands.Overview(["--db", missingDb]));
        T.Eq(2, exit, "overview 库不存在 exit 2");
        T.Contains($"没有库：{Path.GetFullPath(missingDb)}", err, "overview 库不存在 stderr");
        T.Check(!File.Exists(missingDb), "overview 库不存在不建库");

        var emptyDb = NewDbPath("overview-empty");
        using (var store = Store.Open(emptyDb)) { }
        (exit, _, err) = Capture(() => QueryCommands.Overview(["--db", emptyDb]));
        T.Eq(2, exit, "overview 无 done 快照 exit 2");
        T.Contains("库里没有 done 快照", err, "overview 无 done 快照 stderr");

        ResetLocalConfig();
    }

    private static string BuildApplyDb()
    {
        const long mb = 1024 * 1024;
        var db = NewDbPath("apply");
        using var store = Store.Open(db);
        store.AddAppMapCategory("开发");
        store.AddAppMapCategory("工具");

        var s = store.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev", "{}", DateTimeOffset.Parse("2026-12-18T00:00:00Z"));
        var root = store.GetOrCreateDir("C:\\", null, 0);
        var data = store.GetOrCreateDir("C:\\Data", root, 1);
        var app1 = store.GetOrCreateDir("C:\\Data\\App1", data, 2);
        var app2 = store.GetOrCreateDir("C:\\Data\\App2", data, 2);
        var big1 = store.GetOrCreateDir("C:\\Data\\Big1", data, 2);
        var small = store.GetOrCreateDir("C:\\Data\\Small", data, 2);
        store.InsertMetrics([
            new MetricRow(s, root, 11 * mb, 0, 0, 0, 0, 0, 0),
            new MetricRow(s, data, 11 * mb, 0, 0, 0, 0, 0, 0),
            new MetricRow(s, app1, 5 * mb, 0, 5 * mb, 2, 0, 0, 0),
            new MetricRow(s, app2, 3 * mb, 0, 3 * mb, 2, 0, 0, 0),
            new MetricRow(s, big1, 2 * mb, 0, 2 * mb, 1, 0, 0, 0),
            new MetricRow(s, small, 512 * 1024, 0, 512 * 1024, 1, 0, 0, 0),
        ]);
        store.FinishSnapshot(s, "done", 10);

        store.UpsertPending([
            new PendingRow("C:\\Data\\App1", 5 * mb, 5 * mb, 5 * mb, 2, "", "", "", "r1",
                Confidence: 96, CandPattern: "app1.exe", CatInferred: true, NameReview: true),
            new PendingRow("C:\\Data\\App2", 3 * mb, 3 * mb, 3 * mb, 2, "工具", "", "", "r2"),
            new PendingRow("C:\\Data\\Big1", 2 * mb, 2 * mb, 2 * mb, 1, "", "", "", "r3"),
            new PendingRow("C:\\Data\\Small", 512 * 1024, 512 * 1024, 512 * 1024, 1, "", "", "", "r4"),
            new PendingRow("C:\\Data\\Ghost", 1 * mb, 1 * mb, 1 * mb, 1, "", "", "", "rg"),
            new PendingRow("D:\\Data\\NoSnap", 1 * mb, 1 * mb, 1 * mb, 1, "", "", "", "rd"),
        ]);
        return db;
    }

    private static void TestPendingApply()
    {
        var db = BuildApplyDb();
        var state0 = PendingSnapshotState(db);
        ResetLocalConfig();

        var validOne = WriteInput("apply-valid",
            """[{"path":"C:\\Data\\App1","form":"app","app":"App1 Pro","cat":"开发","note":"AI 复核"}]""");

        // ---- 许可 gate：未激活 / 已过期 exit 3，不读输入、不改库 ----
        var (exit, output, err) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", validOne, "--json", "--db", db]));
        T.Eq(3, exit, "pending apply 未激活 exit 3");
        T.Eq("", output, "pending apply 未激活 --json stdout 空");
        T.Contains("pending apply 需要已激活的 Pro 激活码：先运行 panzcli activate <激活码>", err, "pending apply 未激活 gate 文案");
        T.Eq(state0, PendingSnapshotState(db), "pending apply 未激活不改库");

        var expiredCfg = new CliConfig { License = TestLicenses.Section(VecDisplayP, "2020-01-01", 1700000000, DeviceA) };
        T.Check(expiredCfg.Save() is null, "写已过期本地许可（apply）");
        (exit, output, err) = Capture(() => PendingApplyCommand.Run(
            ["pending", "apply", "--from", validOne, "--dry-run", "--json", "--db", db]));
        T.Eq(3, exit, "pending apply --dry-run 已过期先过 gate exit 3");
        T.Eq("", output, "pending apply 已过期 stdout 空");
        T.Contains("激活码已过期（到期日 2020-01-01）：pending apply 需要有效激活码，续期或重新激活后再试。", err, "pending apply 已过期 gate 文案");
        T.Eq(state0, PendingSnapshotState(db), "pending apply 已过期不改库");

        ResetLocalConfig();
        WriteActiveLicense();

        // ---- 校验失败：整批一条都不写（--json → stdout errors；文本 → stderr）----
        var badCat = WriteInput("apply-badcat",
            """[{"path":"C:\\Data\\App1","form":"app","app":"App1 Pro","cat":"不存在类"}]""");
        (exit, output, err) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", badCat, "--json", "--db", db]));
        T.Eq(2, exit, "pending apply BAD_CATEGORY exit 2");
        T.Eq("", err, "pending apply --json 校验错误不走 stderr");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(!root.GetProperty("ok").GetBoolean(), "BAD_CATEGORY ok=false");
            var e0 = root.GetProperty("errors")[0];
            T.Eq("BAD_CATEGORY", e0.GetProperty("code").GetString(), "BAD_CATEGORY code");
            T.Eq(0, e0.GetProperty("index").GetInt32(), "BAD_CATEGORY index");
            T.Eq("C:\\Data\\App1", e0.GetProperty("path").GetString(), "BAD_CATEGORY path");
            T.Check(e0.GetProperty("message").GetString()!.Length > 0, "BAD_CATEGORY message");
        }

        var badForm = WriteInput("apply-badform",
            """[{"path":"C:\\Data\\App1","form":"app","app":"","cat":"开发"}]""");
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", badForm, "--json", "--db", db]));
        T.Eq(2, exit, "pending apply form=app 缺 app exit 2");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq("BAD_FORM", doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString(), "app 缺 app → BAD_FORM");

        var wideWithApp = WriteInput("apply-wideapp",
            """[{"path":"C:\\Data\\App1","form":"wide","app":"X"}]""");
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", wideWithApp, "--json", "--db", db]));
        T.Eq(2, exit, "pending apply wide 带 app exit 2");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq("BAD_FORM", doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString(), "wide 带 app → BAD_FORM");

        var badFormValue = WriteInput("apply-badformval",
            """[{"path":"C:\\Data\\App1","form":"bogus"}]""");
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", badFormValue, "--json", "--db", db]));
        T.Eq(2, exit, "pending apply form 非枚举 exit 2");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq("BAD_FORM", doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString(), "form bogus → BAD_FORM");

        var badPath = WriteInput("apply-badpath",
            """[{"path":"relative\\dir","form":"wide"}]""");
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", badPath, "--json", "--db", db]));
        T.Eq(2, exit, "pending apply 非盘符 path exit 2");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq("BAD_PATH", doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString(), "非盘符 path → BAD_PATH");

        var dup = WriteInput("apply-dup",
            """[{"path":"C:\\Data\\App1","form":"wide"},{"path":"c:/data/app1/","form":"wide"}]""");
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", dup, "--json", "--db", db]));
        T.Eq(2, exit, "pending apply 同批重复 exit 2");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var e = doc.RootElement.GetProperty("errors")[0];
            T.Eq("DUPLICATE", e.GetProperty("code").GetString(), "重复路径 → DUPLICATE");
            T.Eq(1, e.GetProperty("index").GetInt32(), "DUPLICATE 指向后一条");
        }

        var notPending = WriteInput("apply-notpending",
            """[{"path":"C:\\Data\\App1","form":"wide"},{"path":"C:\\Data\\NotPending","form":"wide"}]""");
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", notPending, "--json", "--db", db]));
        T.Eq(2, exit, "pending apply NOT_PENDING exit 2");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var e = doc.RootElement.GetProperty("errors")[0];
            T.Eq("NOT_PENDING", e.GetProperty("code").GetString(), "不在待复核 → NOT_PENDING");
            T.Eq(1, e.GetProperty("index").GetInt32(), "NOT_PENDING index=1");
            T.Eq("C:\\Data\\NotPending", e.GetProperty("path").GetString(), "NOT_PENDING path");
        }

        var notFound = WriteInput("apply-notfound",
            """[{"path":"C:\\Data\\Ghost","form":"wide"}]""");
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", notFound, "--json", "--db", db]));
        T.Eq(2, exit, "pending apply NOT_FOUND exit 2");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq("NOT_FOUND", doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString(), "不在最新快照目录 → NOT_FOUND");

        var noSnap = WriteInput("apply-nosnap",
            """[{"path":"D:\\Data\\NoSnap","form":"wide"}]""");
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", noSnap, "--json", "--db", db]));
        T.Eq(2, exit, "pending apply NO_SNAPSHOT exit 2");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq("NO_SNAPSHOT", doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString(), "卷无 done 快照 → NO_SNAPSHOT");

        var badJson = WriteInput("apply-badjson", "{not json");
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", badJson, "--json", "--db", db]));
        T.Eq(2, exit, "pending apply 坏 JSON exit 2");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq("BAD_INPUT", doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString(), "坏 JSON → BAD_INPUT");

        // 文本模式错误走 stderr
        (exit, output, err) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", badCat, "--db", db]));
        T.Eq(2, exit, "pending apply 文本校验失败 exit 2");
        T.Eq("", output, "pending apply 文本校验失败 stdout 空");
        T.Contains("BAD_CATEGORY", err, "pending apply 文本错误走 stderr 带 code");
        T.Contains("整批未写入", err, "pending apply 文本错误提示整批未写入");

        T.Eq(state0, PendingSnapshotState(db), "所有校验失败后整批一条都没写");

        // ---- --dry-run：全部校验通过但不写库 ----
        var batch3 = WriteInput("apply-batch3", """
            [{"path":"C:\\Data\\App1","form":"app","app":"App1 Pro","cat":"开发","note":"AI 复核"},
             {"path":"C:\\Data\\App2","form":"wide"},
             {"path":"C:\\Data\\Small","form":"nonapp","app":"","cat":""}]
            """);
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(
            ["pending", "apply", "--from", batch3, "--dry-run", "--json", "--db", db]));
        T.Eq(0, exit, "pending apply --dry-run --json exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(root.GetProperty("ok").GetBoolean(), "dry-run ok=true");
            T.Check(root.GetProperty("dryRun").GetBoolean(), "dry-run dryRun=true");
            T.Eq("conclusion", root.GetProperty("mode").GetString(), "dry-run mode=conclusion");
            T.Eq(3, root.GetProperty("applied").GetInt32(), "dry-run applied=将写入条数");
            var items = root.GetProperty("items");
            T.Eq(3, items.GetArrayLength(), "dry-run items 3 条");
            T.Eq("C:\\Data\\App1", items[0].GetProperty("path").GetString(), "dry-run items[0].path");
            T.Eq("app", items[0].GetProperty("form").GetString(), "dry-run items[0].form");
            T.Eq("App1 Pro", items[0].GetProperty("app").GetString(), "dry-run items[0].app");
            T.Eq("开发", items[0].GetProperty("cat").GetString(), "dry-run items[0].cat");
            T.Eq("AI 复核", items[0].GetProperty("note").GetString(), "dry-run items[0].note");
            T.Check(items[0].GetProperty("ok").GetBoolean(), "dry-run items[0].ok");
            T.Eq("复核", items[1].GetProperty("note").GetString(), "note 缺省 复核");
            T.Eq("", items[1].GetProperty("app").GetString(), "wide app 输出空串");
        }
        T.Eq(state0, PendingSnapshotState(db), "dry-run 不改库");

        (exit, output, _) = Capture(() => PendingApplyCommand.Run(
            ["pending", "apply", "--from", validOne, "--dry-run", "--db", db]));
        T.Eq(0, exit, "pending apply --dry-run 文本 exit 0");
        T.Contains("[dry-run] OK  C:\\Data\\App1  → app 应用「App1 Pro」/ 开发", output, "dry-run 文本行前缀");
        T.Contains("[dry-run] 将写待复核结论 1 条（仅更新待复核表；写规则请加 --save-rule）", output, "dry-run 文本结尾");
        T.Eq(state0, PendingSnapshotState(db), "dry-run 文本也不写库");

        // ---- 默认模式：只更新 pending_items 四列 + 清旧候选；保留行、不写规则、不动归属 ----
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(
            ["pending", "apply", "--from", batch3, "--json", "--db", db]));
        T.Eq(0, exit, "pending apply 默认 --json exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(root.GetProperty("ok").GetBoolean(), "apply ok=true");
            T.Check(!root.GetProperty("dryRun").GetBoolean(), "apply dryRun=false");
            T.Eq("conclusion", root.GetProperty("mode").GetString(), "apply mode=conclusion");
            T.Eq(3, root.GetProperty("applied").GetInt32(), "apply applied=3");
        }

        using (var store = Store.Open(db))
        {
            var pending = store.ReadPendingAll().ToDictionary(p => p.Path, StringComparer.OrdinalIgnoreCase);
            T.Eq(6, pending.Count, "默认 apply 后待复核行数不变（行仍保留）");
            var p1 = pending["C:\\Data\\App1"];
            T.Eq("app", p1.Form, "apply 写 form");
            T.Eq("App1 Pro", p1.App, "apply 写 app");
            T.Eq("开发", p1.Cat, "apply 写 cat");
            T.Eq("AI 复核", p1.Note, "apply 写 note");
            T.Eq(0, p1.Confidence, "apply 清 confidence");
            T.Eq("", p1.CandPattern, "apply 清 cand_pattern");
            T.Check(!p1.CatInferred, "apply 清 cat_inferred");
            T.Check(!p1.NameReview, "apply 清 name_review");
            var p2 = pending["C:\\Data\\App2"];
            T.Eq("wide", p2.Form, "wide form 写入");
            T.Check(p2.App is null && p2.Cat is null, "wide app/cat 为 NULL");
            T.Eq("复核", p2.Note, "wide note 缺省 复核");
            var p3 = pending["C:\\Data\\Small"];
            T.Eq("nonapp", p3.Form, "nonapp form 写入");
            T.Check(p3.App is null && p3.Cat is null, "nonapp app/cat 为 NULL");
            T.Eq(0, store.ReadAppMapRules("C").Count, "默认 apply 不写 appmap_rules");
            using var cmd = store.Connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM dir_attribution";
            T.Eq(0L, Convert.ToInt64(cmd.ExecuteScalar()), "默认 apply 不动 dir_attribution");
        }

        // 幂等：同一批再 apply 一次，状态完全一致
        var stateAfter = PendingSnapshotState(db);
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(
            ["pending", "apply", "--from", batch3, "--json", "--db", db]));
        T.Eq(0, exit, "二次 apply 幂等 exit 0");
        T.Eq(stateAfter, PendingSnapshotState(db), "二次 apply 结果一致（幂等）");

        // pending --json 立刻能看到写回的 form/app/cat/note
        (exit, output, _) = Capture(() => QueryCommands.Pending(["--json", "--db", db]));
        T.Eq(0, exit, "apply 后 pending --json exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var items = doc.RootElement.GetProperty("items");
            var first = items.EnumerateArray().First(i => i.GetProperty("path").GetString() == "C:\\Data\\App1");
            T.Eq("app", first.GetProperty("form").GetString(), "pending --json 立刻看到 form");
            T.Eq("App1 Pro", first.GetProperty("app").GetString(), "pending --json 立刻看到 app");
            T.Eq("开发", first.GetProperty("cat").GetString(), "pending --json 立刻看到 cat");
            T.Eq("AI 复核", first.GetProperty("note").GetString(), "pending --json 立刻看到 note");
            var wide = items.EnumerateArray().First(i => i.GetProperty("path").GetString() == "C:\\Data\\App2");
            T.Eq("wide", wide.GetProperty("form").GetString(), "pending --json 看到 wide");
            T.Eq("", wide.GetProperty("app").GetString(), "wide app 输出空串");
            T.Eq("复核", wide.GetProperty("note").GetString(), "pending --json 看到默认 note");
        }

        // 结论模式文本
        var textInput = WriteInput("apply-text",
            """[{"path":"C:\\Data\\Big1","form":"nonapp","note":"文本"}]""");
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", textInput, "--db", db]));
        T.Eq(0, exit, "pending apply 结论模式文本 exit 0");
        T.Contains("OK  C:\\Data\\Big1  → nonapp", output, "结论模式文本行（nonapp 不带 app/cat）");
        T.Contains("已写待复核结论 1 条（仅更新待复核表；写规则请加 --save-rule）", output, "结论模式结尾提示");

        // ---- --save-rule：写 manual 规则 + 移出待复核 + 提示 reclassify ----
        var ruleInput = WriteInput("apply-rule", """
            [{"path":"C:\\Data\\App1","form":"app","app":"App1 Pro","cat":"开发","note":"落规则"},
             {"path":"C:\\Data\\App2","form":"wide","note":"wide 规则"}]
            """);
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(
            ["pending", "apply", "--from", ruleInput, "--save-rule", "--json", "--db", db]));
        T.Eq(0, exit, "pending apply --save-rule --json exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(root.GetProperty("ok").GetBoolean(), "--save-rule ok=true");
            T.Eq("rule", root.GetProperty("mode").GetString(), "--save-rule mode=rule");
            T.Eq(2, root.GetProperty("applied").GetInt32(), "--save-rule applied=2");
            T.Check(!root.GetProperty("dryRun").GetBoolean(), "--save-rule dryRun=false");
        }

        using (var store = Store.Open(db))
        {
            var pending = store.ReadPendingAll().ToDictionary(p => p.Path, StringComparer.OrdinalIgnoreCase);
            T.Check(!pending.ContainsKey("C:\\Data\\App1"), "--save-rule 移出 App1 的 pending 行");
            T.Check(!pending.ContainsKey("C:\\Data\\App2"), "--save-rule 移出 App2 的 pending 行");
            T.Check(pending.ContainsKey("C:\\Data\\Big1"), "--save-rule 不动其它 pending 行");
            var rules = store.ReadAppMapRules("C").OrderBy(r => r.Key, StringComparer.Ordinal).ToList();
            T.Eq(2, rules.Count, "--save-rule 写 2 条规则（source=manual）");
            var r1 = rules.First(r => r.Key == "c:\\data\\app1");
            T.Check(!r1.IsPattern, "规则精确");
            T.Eq("app", r1.Form, "规则 form=app");
            T.Eq("App1 Pro", r1.App, "规则 app");
            T.Eq("开发", r1.Cat, "规则 cat");
            T.Eq("落规则", r1.Note, "规则 note");
            T.Eq("manual", r1.Source, "规则 source=manual");
            var r2 = rules.First(r => r.Key == "c:\\data\\app2");
            T.Eq("wide", r2.Form, "规则 wide");
            T.Check(r2.App is null && r2.Cat is null, "规则 wide 无 app/cat");
            T.Eq("wide 规则", r2.Note, "规则 wide note");
            T.Eq("manual", r2.Source, "规则 wide source=manual");
        }

        // --save-rule 文本（单卷提示 reclassify --vol C --all）
        var smallRule = WriteInput("apply-srule",
            """[{"path":"C:\\Data\\Small","form":"nonapp","note":"s"}]""");
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(
            ["pending", "apply", "--from", smallRule, "--save-rule", "--db", db]));
        T.Eq(0, exit, "pending apply --save-rule 文本 exit 0");
        T.Contains("OK  C:\\Data\\Small  → nonapp", output, "--save-rule 文本行");
        T.Contains("已写规则 1 条并移出待复核；请运行 panzcli reclassify --vol C --all", output, "--save-rule 结尾提示 reclassify");

        // --save-rule --dry-run：不写库 + [dry-run] 前缀
        var bigRule = WriteInput("apply-srule-dry",
            """[{"path":"C:\\Data\\Big1","form":"app","app":"Big1 App","cat":"工具"}]""");
        var stateBeforeDryRule = PendingSnapshotState(db);
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(
            ["pending", "apply", "--from", bigRule, "--save-rule", "--dry-run", "--db", db]));
        T.Eq(0, exit, "--save-rule --dry-run exit 0");
        T.Contains("[dry-run] OK  C:\\Data\\Big1  → app 应用「Big1 App」/ 工具", output, "--save-rule --dry-run 行");
        T.Contains("[dry-run] 将写规则 1 条并移出待复核；请运行 panzcli reclassify --vol C --all", output, "--save-rule --dry-run 结尾");
        T.Eq(stateBeforeDryRule, PendingSnapshotState(db), "--save-rule --dry-run 不写库");

        // ---- --from - 读 stdin ----
        var oldIn = Console.In;
        Console.SetIn(new StringReader("""[{"path":"C:\\Data\\Big1","form":"wide","note":"stdin"}]"""));
        try
        {
            (exit, output, _) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--from", "-", "--json", "--db", db]));
        }
        finally
        {
            Console.SetIn(oldIn);
        }
        T.Eq(0, exit, "pending apply --from - stdin exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq("C:\\Data\\Big1", doc.RootElement.GetProperty("items")[0].GetProperty("path").GetString(), "stdin apply 路径");
        using (var store = Store.Open(db))
        {
            var p = store.ReadPendingAll().FirstOrDefault(x => x.Path == "C:\\Data\\Big1");
            T.Eq("wide", p.Form, "stdin apply 写 form");
            T.Eq("stdin", p.Note, "stdin apply 写 note");
        }

        // 缺 --from → usage exit 1
        (exit, _, err) = Capture(() => PendingApplyCommand.Run(["pending", "apply", "--db", db]));
        T.Eq(1, exit, "pending apply 缺 --from exit 1");
        T.Contains("usage: panzcli pending apply", err, "pending apply usage");

        ResetLocalConfig();
    }

    private static void TestGrowthBetween()
    {
        const long mb = 1024 * 1024;
        var db = NewDbPath("growth");
        long s1, s2, s3, s4, sD, s5;
        {
            using var store = Store.Open(db);
            var rootC = store.GetOrCreateDir("C:\\", null, 0);
            var app1 = store.GetOrCreateDir("C:\\App1", rootC, 1);
            var app2 = store.GetOrCreateDir("C:\\App2", rootC, 1);
            var grow1 = store.GetOrCreateDir("C:\\Grow1", rootC, 1);
            var grow2 = store.GetOrCreateDir("C:\\Grow2", rootC, 1);
            var grow3 = store.GetOrCreateDir("C:\\Grow3", rootC, 1);
            var rootD = store.GetOrCreateDir("D:\\", null, 0);

            long Make(string root, string mode, DateTimeOffset when, params (long Dir, long Alloc, int Files, long Delta)[] rows)
            {
                var id = store.BeginSnapshot(root, mode, "ntfs", 4, "rev", "{}", when);
                var metrics = new List<MetricRow>();
                foreach (var r in rows)
                    metrics.Add(new MetricRow(id, r.Dir, r.Alloc, 0, r.Alloc, r.Files, 0, r.Delta, 0, 0));
                store.InsertMetrics(metrics);
                store.FinishSnapshot(id, "done", 10);
                return id;
            }

            s1 = Make("C:\\", "normal", DateTimeOffset.Parse("2026-12-01T00:00:00Z"),
                (rootC, 3 * mb, 0, 0), (app1, 1 * mb, 1, 0), (app2, 1 * mb, 1, 0));
            s2 = Make("C:\\", "normal", DateTimeOffset.Parse("2026-12-03T00:00:00Z"),
                (rootC, 5 * mb, 0, 2 * mb), (app1, 2 * mb, 2, 1 * mb), (app2, 1 * mb, 1, 0), (grow1, 2 * mb, 2, 2 * mb));
            s3 = Make("C:\\", "normal", DateTimeOffset.Parse("2026-12-10T00:00:00Z"),
                (rootC, 15 * mb, 0, 10 * mb), (app1, 1536 * 1024, 3, 512 * 1024), (grow1, 5 * mb, 5, 3 * mb),
                (grow2, 1 * mb, 1, 1 * mb), (grow3, 512 * 1024, 1, 512 * 1024));
            s4 = Make("C:\\", "elevated", DateTimeOffset.Parse("2026-12-11T00:00:00Z"),
                (rootC, 15 * mb, 0, 0), (app1, 1536 * 1024, 3, 0));
            sD = Make("D:\\", "normal", DateTimeOffset.Parse("2026-12-13T00:00:00Z"),
                (rootD, 1 * mb, 0, 0));
            s5 = Make("C:\\", "normal", DateTimeOffset.Parse("2026-12-12T00:00:00Z"),
                (rootC, 16 * mb, 0, 1 * mb), (grow1, 6 * mb, 6, 1 * mb), (app1, 1536 * 1024, 3, 0),
                (grow2, 1 * mb, 1, 0), (grow3, 512 * 1024, 1, 0));
        }

        ResetLocalConfig();
        WriteActiveLicense();

        // ---- --from/--to：任意两份快照 ----
        var (exit, output, _) = Capture(() => QueryCommands.Growth(
            ["--json", "--from", s1.ToString(), "--to", s3.ToString(), "--db", db]));
        T.Eq(0, exit, "growth --from/--to exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(!root.GetProperty("trial").GetBoolean(), "between trial=false");
            T.Eq(s1, root.GetProperty("from").GetInt64(), "between from");
            T.Eq(s3, root.GetProperty("to").GetInt64(), "between to");
            T.Eq(JsonValueKind.Null, root.GetProperty("days").ValueKind, "between days=null");
            T.Eq(QueryCommands.DefaultLimit, root.GetProperty("limit").GetInt32(), "between limit 默认 20");
            T.Check(!root.GetProperty("truncated").GetBoolean(), "between 不截断");
            var items = root.GetProperty("items");
            T.Eq(4, items.GetArrayLength(), "between 只列正增长 4 条（排除卷根、已删 App2 不算）");
            T.Eq("C:\\Grow1", items[0].GetProperty("path").GetString(), "between 第一名 Grow1");
            T.Eq(5 * mb, items[0].GetProperty("delta").GetInt64(), "新目录 from 按 0 → delta=alloc");
            T.Eq(5 * mb, items[0].GetProperty("alloc").GetInt64(), "between alloc 取 to");
            T.Eq(0L, items[0].GetProperty("allocFrom").GetInt64(), "from 没有的目录 allocFrom=0");
            T.Eq(5, items[0].GetProperty("files").GetInt32(), "files 取 to");
            T.Eq("C:\\Grow2", items[1].GetProperty("path").GetString(), "between 第二名 Grow2");
            T.Eq(1 * mb, items[1].GetProperty("delta").GetInt64(), "Grow2 delta");
            T.Eq("C:\\App1", items[2].GetProperty("path").GetString(), "between delta 相同按路径升序（App1 在 Grow3 前）");
            T.Eq(512 * 1024L, items[2].GetProperty("delta").GetInt64(), "App1 delta 0.5MB");
            T.Eq(1536 * 1024L, items[2].GetProperty("alloc").GetInt64(), "App1 alloc 取 to 1.5MB");
            T.Eq(1 * mb, items[2].GetProperty("allocFrom").GetInt64(), "App1 allocFrom=from 1MB");
            T.Eq("C:\\Grow3", items[3].GetProperty("path").GetString(), "between 第四名 Grow3");
            T.Check(!items.EnumerateArray().Any(i => i.GetProperty("path").GetString() == "C:\\"), "between 排除卷根");
            T.Check(!items.EnumerateArray().Any(i => i.GetProperty("path").GetString() == "C:\\App2"), "between 已删目录不算");
        }

        // s2 → s3：Grow1 3MB / Grow2 1MB / Grow3 0.5MB（App1 缩小不算）
        (exit, output, _) = Capture(() => QueryCommands.Growth(
            ["--json", "--from", s2.ToString(), "--to", s3.ToString(), "--db", db]));
        T.Eq(0, exit, "growth s2→s3 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var items = doc.RootElement.GetProperty("items");
            T.Eq(3, items.GetArrayLength(), "s2→s3 3 条正增长");
            T.Eq("C:\\Grow1", items[0].GetProperty("path").GetString(), "s2→s3 第一名");
            T.Eq(3 * mb, items[0].GetProperty("delta").GetInt64(), "s2→s3 Grow1 delta 3MB");
            T.Eq(5 * mb, items[0].GetProperty("alloc").GetInt64(), "s2→s3 Grow1 alloc 取 to");
            T.Eq(2 * mb, items[0].GetProperty("allocFrom").GetInt64(), "s2→s3 Grow1 allocFrom 取 from 2MB");
        }

        // 限制条数 / 截断
        (exit, output, _) = Capture(() => QueryCommands.Growth(
            ["--json", "--from", s1.ToString(), "--to", s3.ToString(), "--limit", "2", "--db", db]));
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Eq(2, root.GetProperty("limit").GetInt32(), "between --limit 2");
            T.Eq(2, root.GetProperty("items").GetArrayLength(), "between --limit 2 两条");
            T.Check(root.GetProperty("truncated").GetBoolean(), "between --limit 2 带截断");
        }

        // ---- 校验报错 ----
        (exit, _, var err) = Capture(() => QueryCommands.Growth(["--from", s1.ToString(), "--db", db]));
        T.Eq(2, exit, "growth --from 缺 --to exit 2");
        T.Contains("--from 与 --to 必须同时给出", err, "growth --from 缺 --to 提示");

        (exit, _, err) = Capture(() => QueryCommands.Growth(["--to", s3.ToString(), "--db", db]));
        T.Eq(2, exit, "growth 只有 --to 无 --days exit 2");

        (exit, _, err) = Capture(() => QueryCommands.Growth(["--from", s1.ToString(), "--to", s1.ToString(), "--db", db]));
        T.Eq(2, exit, "growth from==to exit 2");
        T.Contains("同一份快照", err, "growth from==to 提示");

        (exit, _, err) = Capture(() => QueryCommands.Growth(["--from", "999", "--to", s2.ToString(), "--db", db]));
        T.Eq(2, exit, "growth from 不存在 exit 2");
        T.Contains("999", err, "growth from 不存在提示");

        (exit, _, err) = Capture(() => QueryCommands.Growth(["--from", s1.ToString(), "--to", "999", "--db", db]));
        T.Eq(2, exit, "growth to 不存在 exit 2");
        T.Contains("999", err, "growth to 不存在提示");

        (exit, _, err) = Capture(() => QueryCommands.Growth(["--from", s1.ToString(), "--to", s4.ToString(), "--db", db]));
        T.Eq(2, exit, "growth 跨权限口径 exit 2");
        T.Contains("不可比：不同卷或不同权限口径（#", err, "growth 跨 mode 不可比文案");
        T.Contains("/normal vs #", err, "growth 不可比带 root/mode（from）");
        T.Contains("/elevated）", err, "growth 不可比带 root/mode（to）");

        (exit, _, err) = Capture(() => QueryCommands.Growth(["--from", s1.ToString(), "--to", sD.ToString(), "--db", db]));
        T.Eq(2, exit, "growth 跨卷 exit 2");
        T.Contains("不可比：不同卷或不同权限口径", err, "growth 跨卷不可比文案");

        (exit, _, err) = Capture(() => QueryCommands.Growth(
            ["--snapshot", s2.ToString(), "--from", s1.ToString(), "--to", s3.ToString(), "--db", db]));
        T.Eq(2, exit, "growth --snapshot 与 --from/--to 同用 exit 2");
        T.Contains("--snapshot 不能与 --from", err, "growth 互斥提示");

        (exit, _, err) = Capture(() => QueryCommands.Growth(
            ["--days", "3", "--from", s1.ToString(), "--db", db]));
        T.Eq(2, exit, "growth --days 与 --from 互斥 exit 2");
        T.Contains("--days 与 --from 互斥", err, "growth --days/--from 互斥提示");

        (exit, _, err) = Capture(() => QueryCommands.Growth(["--days", "0", "--db", db]));
        T.Eq(2, exit, "growth --days 0 exit 2");
        T.Contains("--days 必须是正整数", err, "growth --days 0 提示");

        (exit, _, err) = Capture(() => QueryCommands.Growth(["--days", "abc", "--db", db]));
        T.Eq(2, exit, "growth --days abc exit 2");

        // ---- --days 基线解析 ----
        (exit, output, _) = Capture(() => QueryCommands.Growth(
            ["--json", "--days", "4", "--to", s3.ToString(), "--db", db]));
        T.Eq(0, exit, "growth --days 4 --to s3 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Eq(s2, root.GetProperty("from").GetInt64(), "--days 4 基线 = 12-03 那份（s2）");
            T.Eq(s3, root.GetProperty("to").GetInt64(), "--days --to 生效");
            T.Eq(4, root.GetProperty("days").GetInt32(), "days 字段=4");
            var items = root.GetProperty("items");
            T.Eq(3, items.GetArrayLength(), "--days 4 结果 = s2→s3 的 3 条");
            T.Eq("C:\\Grow1", items[0].GetProperty("path").GetString(), "--days 基线结果同 s2→s3");
            T.Eq(2 * mb, items[0].GetProperty("allocFrom").GetInt64(), "--days allocFrom 取解析出的 from");
        }

        (exit, output, _) = Capture(() => QueryCommands.Growth(["--json", "--days", "3", "--db", db]));
        T.Eq(0, exit, "growth --days 3（--to 缺省最新）exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Eq(s5, root.GetProperty("to").GetInt64(), "--days 缺省 --to = 最新 done（s5）");
            T.Eq(s2, root.GetProperty("from").GetInt64(), "--days 3 基线 = s2（12-03）");
            T.Eq(3, root.GetProperty("days").GetInt32(), "--days 3 days 字段");
        }

        (exit, _, err) = Capture(() => QueryCommands.Growth(
            ["--days", "100", "--to", s3.ToString(), "--db", db]));
        T.Eq(2, exit, "growth --days 无足够早基线 exit 2");
        T.Contains($"链里最早 #{s1}", err, "--days 取不到时说明链里最早一份 id");
        T.Contains("2026-12-01", err, "--days 取不到时说明链里最早一份时间");

        (exit, _, err) = Capture(() => QueryCommands.Growth(["--days", "1", "--to", s1.ToString(), "--db", db]));
        T.Eq(2, exit, "growth --days 链头没更早快照 exit 2");
        T.Contains("没有更早的 done 快照", err, "--days 链头提示");

        (exit, _, err) = Capture(() => QueryCommands.Growth(["--days", "3", "--to", "999", "--db", db]));
        T.Eq(2, exit, "growth --days --to 不存在 exit 2");
        T.Contains("999", err, "--days --to 不存在提示");

        // 文本：首行 `快照 #<to> 相比 #<from> 的增长（…）`，--days 注明近 N 天基线
        (exit, output, _) = Capture(() => QueryCommands.Growth(["--from", s1.ToString(), "--to", s3.ToString(), "--db", db]));
        T.Eq(0, exit, "growth between 文本 exit 0");
        T.Eq($"快照 #{s3} 相比 #{s1} 的增长（全部）", output.Split('\n')[0].Trim(), "growth between 文本首行");
        T.Contains("C:\\Grow1", output, "growth between 文本行");

        (exit, output, _) = Capture(() => QueryCommands.Growth(["--days", "4", "--to", s3.ToString(), "--db", db]));
        T.Eq(0, exit, "growth --days 文本 exit 0");
        T.Contains($"快照 #{s3} 相比 #{s2} 的增长（近 4 天基线；全部）", output, "growth --days 文本首行注明近 N 天基线");

        // 相邻模式不变（最新 s5 vs 同链上一份 s3）
        (exit, output, _) = Capture(() => QueryCommands.Growth(["--json", "--db", db]));
        T.Eq(0, exit, "growth 相邻模式 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Eq(s5, root.GetProperty("snapshot").GetInt64(), "相邻模式 snapshot=最新");
            T.Eq(s3, root.GetProperty("previous").GetInt64(), "相邻模式 previous=同链上一份（跳过 elevated/别的卷）");
            T.Check(!root.TryGetProperty("from", out _), "相邻模式 JSON 无 from 字段");
            T.Eq("C:\\Grow1", root.GetProperty("items")[0].GetProperty("path").GetString(), "相邻模式 items 用存储 delta");
        }

        // 试用档：top 3 + truncated；已过期同样
        ResetLocalConfig();
        (exit, output, _) = Capture(() => QueryCommands.Growth(
            ["--json", "--from", s1.ToString(), "--to", s3.ToString(), "--limit", "10", "--db", db]));
        T.Eq(0, exit, "growth between 试用档 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(root.GetProperty("trial").GetBoolean(), "between 试用档 trial=true");
            T.Eq(3, root.GetProperty("limit").GetInt32(), "between 试用档 limit=3");
            T.Eq(3, root.GetProperty("items").GetArrayLength(), "between 试用档只 top 3");
            T.Check(root.GetProperty("truncated").GetBoolean(), "between 试用档带截断");
        }

        var expiredCfg = new CliConfig { License = TestLicenses.Section(VecDisplayP, "2020-01-01", 1700000000, DeviceA) };
        T.Check(expiredCfg.Save() is null, "写已过期本地许可（growth between）");
        (exit, output, _) = Capture(() => QueryCommands.Growth(
            ["--json", "--from", s1.ToString(), "--to", s3.ToString(), "--db", db]));
        T.Eq(0, exit, "growth between 已过期 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(root.GetProperty("trial").GetBoolean(), "growth between 已过期 trial=true");
            T.Eq(3, root.GetProperty("items").GetArrayLength(), "growth between 已过期只 top 3");
            T.Check(root.GetProperty("truncated").GetBoolean(), "growth between 已过期带截断");
            T.Eq(3, root.GetProperty("limit").GetInt32(), "growth between 已过期 limit=3");
        }

        (exit, output, _) = Capture(() => QueryCommands.Growth(
            ["--from", s1.ToString(), "--to", s3.ToString(), "--db", db]));
        T.Check(output.StartsWith("激活码已过期（到期日 2020-01-01）：已回到试用档，growth 只显示 top 3", StringComparison.Ordinal),
            "growth between 已过期文本首行沿用现有文案");

        ResetLocalConfig();
    }

    private static async Task TestLicenseGateCli()
    {
        ResetLocalConfig();
        var tag = Guid.NewGuid().ToString("N")[..6];
        var dbPath = Path.Combine(_tempRoot, $"gate-db-{tag}.db");
        var outPath = Path.Combine(_tempRoot, $"gate-out-{tag}.txt");
        var fromPath = Path.Combine(_tempRoot, $"gate-from-{tag}.ndjson");
        var migDb = Path.Combine(_tempRoot, $"gate-mig-{tag}.db");
        var impDb = Path.Combine(_tempRoot, $"gate-imp-{tag}.db");
        File.WriteAllText(fromPath, "{}\n", new UTF8Encoding(false));

        var cases = new (string Label, string Cmd, string[] Args)[]
        {
            ("export-ndjson", "export-ndjson", ["export-ndjson", "--db", dbPath, "--out", outPath]),
            ("import-ndjson", "import-ndjson", ["import-ndjson", "--from", fromPath, "--db", impDb, "--create", "--out", outPath]),
            ("store dump", "store dump", ["store", "dump", "--db", dbPath, "--out", outPath]),
            ("store dump-attribution", "store dump-attribution", ["store", "dump-attribution", "--db", dbPath, "--out", outPath]),
            ("store dump-pending", "store dump-pending", ["store", "dump-pending", "--db", dbPath, "--out", outPath]),
            ("migrate", "migrate", ["migrate", "--from", fromPath, "--db", migDb, "--out", outPath]),
            ("pending apply", "pending apply", ["pending", "apply", "--from", fromPath, "--json", "--db", dbPath, "--out", outPath]),
        };

        foreach (var (label, cmd, cliArgs) in cases)
        {
            var full = cliArgs.Concat(["--data-dir", _tempRoot]).ToArray();
            var (exit, output, err) = await CaptureAsync(() => Panz.Cli.Program.Main(full));
            T.Eq(3, exit, $"gate 未激活 {label} exit 3");
            T.Eq("", output, $"gate 未激活 {label} 不输出 stdout");
            T.Contains($"{cmd} 需要已激活的 Pro 激活码：先运行 panzcli activate <激活码>", err, $"gate 未激活 {label} 文案");
            T.Check(!File.Exists(dbPath), $"gate 未激活 {label} 不建库");
            T.Check(!File.Exists(outPath), $"gate 未激活 {label} 不建 --out 文件");
            T.Check(!File.Exists(migDb), $"gate 未激活 {label} 不建 migrate 目标库");
            T.Check(!File.Exists(impDb), $"gate 未激活 {label} 不建 import 目标库");
        }

        // 已过期：同样 exit 3，文案带到期日，不产生任何文件
        var expiredCfg = new CliConfig { License = TestLicenses.Section(VecDisplayP, "2020-01-01", 1700000000, DeviceA) };
        T.Check(expiredCfg.Save() is null, "写已过期本地许可（gate）");
        foreach (var (label, cmd, cliArgs) in cases)
        {
            var full = cliArgs.Concat(["--data-dir", _tempRoot]).ToArray();
            var (exit, output, err) = await CaptureAsync(() => Panz.Cli.Program.Main(full));
            T.Eq(3, exit, $"gate 已过期 {label} exit 3");
            T.Eq("", output, $"gate 已过期 {label} 不输出 stdout");
            T.Contains($"激活码已过期（到期日 2020-01-01）：{cmd} 需要有效激活码，续期或重新激活后再试。", err,
                $"gate 已过期 {label} 文案");
            T.Check(!File.Exists(dbPath) && !File.Exists(outPath) && !File.Exists(migDb) && !File.Exists(impDb),
                $"gate 已过期 {label} 不产生文件");
        }
        ResetLocalConfig();

        // 不进 gate：store --help / 无子命令 / prune / self-test / --help / 普通查询与其它命令
        // （测试工程没有内嵌 native dll，不能走完整 Main；这里直接验 gate 判定 + usage 正文）
        T.Eq(0, LicenseGate.Check(["store", "--help"]), "store --help 不进 gate");
        T.Eq(0, LicenseGate.Check(["store"]), "store 无子命令不进 gate");
        T.Eq(0, LicenseGate.Check(["store", "prune", "--db", "x"]), "store prune 不进 gate");
        T.Eq(0, LicenseGate.Check(["store", "self-test"]), "store self-test 不进 gate");
        T.Eq(0, LicenseGate.Check(["--help"]), "--help 不进 gate");
        T.Eq(0, LicenseGate.Check(["snapshots", "--db", "x"]), "snapshots 不进 gate");
        T.Eq(0, LicenseGate.Check(["overview", "--db", "x"]), "overview 不进 gate");
        T.Eq(0, LicenseGate.Check(["view", "--db", "x"]), "view 不进 gate");
        T.Eq(0, LicenseGate.Check(["tree", "--snapshot", "1", "--db", "x"]), "tree 不进 gate");
        T.Eq(0, LicenseGate.Check(["why", "C:\\x"]), "why 不进 gate");
        T.Eq(0, LicenseGate.Check(["pending", "--db", "x"]), "pending（查询）不进 gate");
        T.Eq(0, LicenseGate.Check(["store", "dump", "--help"]), "store dump --help 帮助调用不进 gate");
        var dumpGate = Capture(() => LicenseGate.Check(["store", "dump", "--db", "x"]));
        T.Eq(3, dumpGate.Exit, "store dump 进 gate（未激活）");
        T.Contains("store dump 需要已激活的 Pro 激活码", dumpGate.Err, "store dump gate 文案");
        var applyGate = Capture(() => LicenseGate.Check(["pending", "apply", "--from", "x", "--db", "y"]));
        T.Eq(3, applyGate.Exit, "pending apply 进 gate（未激活）");
        T.Contains("pending apply 需要已激活的 Pro 激活码", applyGate.Err, "pending apply gate 文案");

        var (uExit, uOut, _) = Capture(() =>
        {
            Panz.Cli.Program.PrintUsage();
            return 0;
        });
        T.Eq(0, uExit, "PrintUsage 可调用");
        T.Contains("overview [--json] [--snapshot <id> | --vol <C>] [--db <panz.db>]", uOut, "usage 含 overview");
        T.NotContains("--no-tree", uOut, "usage 不含已删的 view --no-tree");
        T.NotContains("几十 MB", uOut, "usage 不含 view --json 几十 MB 过期说明");
        T.Contains("tree --snapshot <id> [--json] [--limit N] [--db <panz.db>] [<path>...]", uOut, "usage 含 tree");
        T.Contains("每个命令可加 --help 看详细用法", uOut, "usage 指向逐命令 --help");
        T.Contains("退出码", uOut, "usage 含退出码说明");
        T.Contains("不扫描、不删磁盘文件", uOut, "usage 含边界说明");
        T.Contains("pending [--json] [--limit N] [--cat <类别>] [--app <应用>] [--min-size <MB>] [--db <panz.db>]", uOut, "usage 含 pending");
        T.Contains("--from <id> --to <id>", uOut, "usage 含 growth --from/--to");
        T.Contains("--days <N>", uOut, "usage 含 growth --days");
        T.Contains("why <path>... [--db <panz.db>] [--json]", uOut, "usage 含 why --json");
        T.Contains("view [--db <panz.db>] [--snapshot <id>] [--json]", uOut, "usage 含 view 缺省 --db");
        T.NotContains("按类别汇总", uOut, "usage 不含过期说法「按类别汇总」");
    }

    // ---------------- CLI help 体系（2026-12-25） ----------------

    private static async Task TestHelpSystem()
    {
        // 1) 注册表与 Main 分发 switch 对齐（源码直查：加命令忘加 help 会红）
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Panz.sln")))
            dir = dir.Parent;
        T.Check(dir is not null, "help 测试能找到 client 仓库根");
        var programCs = dir is null ? string.Empty
            : File.ReadAllText(Path.Combine(dir.FullName, "src", "Panz.Cli", "Program.cs"));
        var start = programCs.IndexOf("var exitCode = args[0] switch", StringComparison.Ordinal);
        T.Check(start >= 0, "能找到 Main 的分发 switch");
        var rest = start >= 0 ? programCs[start..] : string.Empty;
        var end = rest.IndexOf("};", StringComparison.Ordinal);
        if (end >= 0) rest = rest[..end];
        var dispatched = Regex.Matches(rest, "\"([a-z][a-z-]*)\"\\s*=>")
            .Select(static m => m.Groups[1].Value).Distinct()
            .OrderBy(static s => s, StringComparer.Ordinal).ToList();
        var declared = HelpRegistry.TopLevelKeys.OrderBy(static s => s, StringComparer.Ordinal).ToList();
        T.Eq(23, dispatched.Count, "Main switch 顶层命令数 23");
        T.Check(dispatched.SequenceEqual(declared), "Main switch 的每个顶层命令都有 help（清单一致）");

        // 2) 危险区恰为四个，且与条目 Dangerous 标记一致
        T.Check(HelpRegistry.DangerousKeys.SequenceEqual(["migrate", "import-ndjson", "store prune", "reclassify"]),
            "危险命令固定为 migrate / import-ndjson / store prune / reclassify");
        foreach (var k in HelpRegistry.AllKeys)
        {
            var want = HelpRegistry.DangerousKeys.Contains(k, StringComparer.Ordinal);
            T.Eq(want, HelpRegistry.Get(k).Dangerous, $"危险标记与危险区一致：{k}");
            if (want)
                T.Check(!string.IsNullOrWhiteSpace(HelpRegistry.Get(k).DangerLine), $"{k} 有危险说明");
        }

        // 3) 主 help：--help / -h exit 0；普通区列全部顶层命令；危险区只在末尾一节且不混入常规写命令
        var (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["--help"]));
        T.Eq(0, exit, "panzcli --help exit 0");
        T.Eq(string.Empty, err, "panzcli --help 无 stderr");
        T.Contains("危险命令（非只读，轻易不要使用）", outText, "主 help 有危险命令区");
        T.Contains("除非用户明确要求，否则不要执行", outText, "危险区有提示语");
        T.Contains("每个命令可加 --help 看详细用法", outText, "主 help 有逐命令 --help 指引");
        T.Contains("全局选项", outText, "主 help 有全局选项");
        T.Contains("--data-dir <dir>", outText, "主 help 含 --data-dir");
        T.Contains("退出码", outText, "主 help 有退出码");
        T.Contains("数据", outText, "主 help 有数据提示");
        foreach (var cmd in declared)
        {
            T.Contains(cmd, outText, $"主 help 列出 {cmd}");
            var e = HelpRegistry.Get(cmd);
            T.Contains(e.Dangerous ? e.DangerLine! : e.Summary, outText, $"主 help 含 {cmd} 的一句话用途");
        }
        var dangerIdx = outText.IndexOf("危险命令（非只读，轻易不要使用）", StringComparison.Ordinal);
        var normal = dangerIdx > 0 ? outText[..dangerIdx] : outText;
        var danger = dangerIdx > 0 ? outText[dangerIdx..] : string.Empty;
        foreach (var dangerKey in HelpRegistry.DangerousKeys)
        {
            T.NotContains(dangerKey, normal, $"主 help 普通区不重复列危险命令 {dangerKey}");
            T.Contains(dangerKey, danger, $"主 help 危险区列 {dangerKey}");
        }
        foreach (var okCmd in new[] { "activate", "deactivate", "rules update", "pending apply", "export-ndjson", "review call", "model set" })
            T.NotContains(okCmd, danger, $"危险区不混入常规写命令 {okCmd}");

        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["-h"]));
        T.Eq(0, exit, "panzcli -h exit 0");
        T.Eq(string.Empty, err, "panzcli -h 无 stderr");
        T.Contains("危险命令（非只读，轻易不要使用）", outText, "-h 输出主 help");

        // 4) 无参数仍 exit 1；未知命令仍 stderr + 主 help、exit 1
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main([]));
        T.Eq(1, exit, "无参数仍 exit 1");
        T.Contains("危险命令（非只读，轻易不要使用）", outText, "无参数打印主 help");
        // 未知命令走到 AppPaths.Use：带 --data-dir 显式指回测试临时根，免得把已设定的数据根清成正式目录
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["bogus", "--data-dir", _tempRoot]));
        T.Eq(1, exit, "未知命令仍 exit 1");
        T.Contains("unknown command: bogus", err, "未知命令 stderr 报错");
        T.Contains("用法：panzcli", outText, "未知命令仍打印主 help");
        (exit, _, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["bogus", "--help"]));
        T.Eq(1, exit, "未知命令 + --help 仍 exit 1");
        T.Contains("unknown command: bogus", err, "未知命令 + --help stderr 报错");

        // 5) 每个顶层命令 / 子命令 × --help / -h：exit 0、stdout 自身 help、六段齐全、不建数据根不写 --out
        var helpRoot = Path.Combine(_tempRoot, "help-empty-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(helpRoot);
        var outFile = Path.Combine(_tempRoot, "help-out-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        var sections = new[] { "用途", "用法", "参数", "示例", "退出码", "限制" };
        T.Check(HelpRegistry.AllKeys.Count >= 40, $"help 条目覆盖顶层 + 子命令（{HelpRegistry.AllKeys.Count} 条）");
        foreach (var key in HelpRegistry.AllKeys)
        {
            var parts = key.Split(' ', 2);
            foreach (var flag in new[] { "--help", "-h" })
            {
                var cliArgs = parts.Concat([flag, "--data-dir", helpRoot, "--out", outFile]).ToArray();
                (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(cliArgs));
                T.Eq(0, exit, $"{key} {flag} exit 0");
                T.Eq(string.Empty, err, $"{key} {flag} 无 stderr");
                var norm = outText.Replace("\r\n", "\n");
                T.Contains("panzcli " + key + " - ", norm, $"{key} {flag} 输出自身 help");
                foreach (var sec in sections)
                    T.Contains("\n" + sec + "\n", norm, $"{key} {flag} 含「{sec}」段");
                T.Contains("--data-dir <dir>", norm, $"{key} {flag} 参数含全局 --data-dir");
                T.Contains("-h, --help", norm, $"{key} {flag} 参数含 --help");
            }
        }
        T.Check(Directory.GetFileSystemEntries(helpRoot).Length == 0, "全部 --help 不建数据根 / 不写任何文件");
        T.Check(!File.Exists(outFile), "--help 不写 --out 文件");
        T.Check(!Directory.Exists(Path.Combine(helpRoot, "native")), "--help 不生成 native 目录");

        // 6) 父命令列全部子命令；纯帮助不校验必填参数（tree 缺 --snapshot / activate 缺码都不报用法错）
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["store", "--help"]));
        T.Eq(0, exit, "store --help exit 0");
        foreach (var sub in new[] { "self-test", "dump", "dump-attribution", "dump-pending", "prune" })
            T.Contains(sub, outText, $"store --help 列子命令 {sub}");
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["pending", "--help"]));
        T.Eq(0, exit, "pending --help exit 0");
        T.Contains("apply", outText, "pending --help 列子命令 apply");
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["tree", "--help"]));
        T.Eq(0, exit, "tree --help（无 --snapshot）exit 0");
        T.Contains("--snapshot <id>", outText, "tree --help 说明必填 --snapshot");
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["activate", "--help"]));
        T.Eq(0, exit, "activate --help（未给码）exit 0");
        T.Contains("<激活码>", outText, "activate --help 说明激活码");
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["pending", "apply", "--help"]));
        T.Eq(0, exit, "pending apply --help exit 0");
        T.Contains("--save-rule", outText, "pending apply --help 列 --save-rule");
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["rules", "update", "--help"]));
        T.Eq(0, exit, "rules update --help exit 0");
        T.Contains("--panz-exe", outText, "rules update --help 列 --panz-exe");
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["overview", "--help"]));
        T.Eq(0, exit, "overview --help exit 0");
        T.Contains("--vol <C>", outText, "overview --help 列 --vol");
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["review", "call", "--help"]));
        T.Eq(0, exit, "review call --help exit 0");
        T.Contains("--persist", outText, "review call --help 列 --persist");
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["model", "set", "--help"]));
        T.Eq(0, exit, "model set --help exit 0");
        T.Contains("--api-key", outText, "model set --help 列 --api-key");
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["verify", "--help"]));
        T.Eq(0, exit, "verify --help exit 0");
        T.Eq(string.Empty, err, "verify --help 无 stderr");
        T.Contains("0  全部 OK 或 SKIP", outText, "verify --help 保留退出码 0 行");
        T.Contains("2  参数错误 / 快照不存在或不是 done", outText,
            "verify --help 退出码补 2 参数错误 / 快照不存在或不是 done（CLI-01）");

        // 7) 未激活 / 已过期也放行 help（纯帮助在 gate 之前返回）
        ResetLocalConfig();
        var expiredCfg = CfgFor("2020-01-01");
        T.Check(expiredCfg.Save() is null, "写已过期本地许可（help 放行测试）");
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
            ["pending", "apply", "--help", "--data-dir", helpRoot]));
        T.Eq(0, exit, "已过期 / 未激活也能看 pending apply --help");
        T.Contains("用途", outText, "已过期 help 仍正常输出");
        ResetLocalConfig();
    }

    // ---------------- CLI help「JSON 字段」段（2026-12-26） ----------------

    private static readonly (string Key, string[] Words)[] HelpJsonFieldExpectations =
    [
        ("overview", ["snapshot", "volume", "cards", "closureOk", "storageReserve", "metaBytes", "hidden", "scanSec", "TRIAL_LIMIT", "stdout"]),
        ("snapshots", ["trial", "limit", "total", "truncated", "volumes", "latestId", "items", "engine", "delta"]),
        ("view", ["totalAlloc", "totalFiles", "apps", "buckets", "cats", "tree", "ownDelta", "SNAPSHOT_NOT_FOUND", "TRIAL_LIMIT"]),
        ("tree", ["snapshot", "items", "found", "totalChildren", "children", "SNAPSHOT_NOT_FOUND", "TRIAL_LIMIT"]),
        ("growth", ["trial", "snapshot", "previous", "limit", "items", "allocFrom", "days", "null"]),
        ("why", ["dir", "pending", "rules", "fingerprint", "exe", "reason", "note", "[conf N · 规则]", "未归入任何主体"]),
        ("pending", ["trial", "total", "matched", "categories", "items", "reason", "note", "试用档"]),
        ("status", ["version", "license", "expiresAt", "activatedAt", "expired", "trial", "rules", "pkg"]),
        ("refresh", ["code", "expiresAt", "activatedAt", "expired", "status --json", "stderr", "LICENSE_INVALID", "exit 0"]),
        ("rules status", ["source", "pkg", "dir", "files", "exists", "bytes"]),
        ("rules update", ["ok", "pkg", "installed", "reminder", "code", "error"]),
        ("pending apply", ["ok", "dryRun", "mode", "applied", "items", "errors", "conclusion", "rule", "NOT_PENDING", "BAD_CATEGORY"]),
    ];

    private static readonly string[] TreeRowFieldNames =
        ["path", "parent", "alloc", "link", "selfAlloc", "files", "cloud", "delta", "childDirs", "app", "cat", "denied", "selfDenied"];

    private static async Task TestHelpJsonFields()
    {
        var jsonKeys = HelpJsonFieldExpectations.Select(static e => e.Key).ToHashSet(StringComparer.Ordinal);

        // 1) 12 个会输出 --json 的命令：含「JSON 字段」段，位于「参数」之后、「示例」之前，两空格缩进，关键字段词覆盖
        foreach (var (key, words) in HelpJsonFieldExpectations)
        {
            var parts = key.Split(' ', 2);
            foreach (var flag in new[] { "--help", "-h" })
            {
                var (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
                    parts.Concat([flag, "--data-dir", _tempRoot]).ToArray()));
                T.Eq(0, exit, $"{key} {flag} exit 0");
                T.Eq(string.Empty, err, $"{key} {flag} 无 stderr");
                var norm = outText.Replace("\r\n", "\n");
                var jsonIdx = norm.IndexOf("\nJSON 字段\n", StringComparison.Ordinal);
                T.Check(jsonIdx >= 0, $"{key} {flag} 含 JSON 字段 段");
                if (jsonIdx < 0) continue;
                var argsIdx = norm.IndexOf("\n参数\n", StringComparison.Ordinal);
                var exIdx = norm.IndexOf("\n示例\n", StringComparison.Ordinal);
                T.Check(argsIdx >= 0 && argsIdx < jsonIdx, $"{key} {flag} 参数段在 JSON 字段 之前");
                T.Check(exIdx > jsonIdx, $"{key} {flag} JSON 字段 段在 示例 之前");
                var body = norm[(jsonIdx + "\nJSON 字段\n".Length)..exIdx];
                var lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                T.Check(lines.Length > 0 && lines.All(static l => l.StartsWith("  ", StringComparison.Ordinal)
                                                                 && (l.Length == 2 || l[2] != ' ')),
                    $"{key} {flag} JSON 字段 段每行两空格缩进");
                foreach (var w in words)
                    T.Contains(w, body, $"{key} {flag} JSON 字段 段含「{w}」");
            }
        }

        // 2) view / tree 都列全 TreeRow 13 字段
        foreach (var key in new[] { "view", "tree" })
        {
            var (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main([key, "--help", "--data-dir", _tempRoot]));
            T.Eq(0, exit, $"{key} --help exit 0（TreeRow）");
            T.Eq(string.Empty, err, $"{key} --help 无 stderr（TreeRow）");
            var norm = outText.Replace("\r\n", "\n");
            var jsonIdx = norm.IndexOf("\nJSON 字段\n", StringComparison.Ordinal);
            var exIdx = norm.IndexOf("\n示例\n", StringComparison.Ordinal);
            T.Check(jsonIdx >= 0 && exIdx > jsonIdx, $"{key} --help 有 JSON 字段 段（TreeRow）");
            var body = jsonIdx >= 0 && exIdx > jsonIdx ? norm[jsonIdx..exIdx] : norm;
            T.Contains("TreeRow", body, $"{key} --help JSON 字段 段标出 TreeRow");
            T.Contains("path,parent,alloc,link,selfAlloc,files,cloud,delta,childDirs,app,cat,denied,selfDenied",
                body, $"{key} --help 列出 TreeRow 全字段");
            foreach (var f in TreeRowFieldNames)
                T.Contains(f, body, $"{key} --help TreeRow 字段 {f}");
        }

        // 3) 错误 JSON 通道按实际实现写：overview 只有 TRIAL_LIMIT 走 stdout，其余走 stderr；view / tree 写 SNAPSHOT_NOT_FOUND + TRIAL_LIMIT
        var (ovExit, ovOut, ovErr) = await CaptureAsync(() => Panz.Cli.Program.Main(["overview", "--help", "--data-dir", _tempRoot]));
        T.Eq(0, ovExit, "overview --help exit 0（错误通道）");
        T.Eq(string.Empty, ovErr, "overview --help 无 stderr（错误通道）");
        var ovNorm = ovOut.Replace("\r\n", "\n");
        var ovJsonIdx = ovNorm.IndexOf("\nJSON 字段\n", StringComparison.Ordinal);
        var ovExIdx = ovNorm.IndexOf("\n示例\n", StringComparison.Ordinal);
        var ovBody = ovJsonIdx >= 0 && ovExIdx > ovJsonIdx ? ovNorm[ovJsonIdx..ovExIdx] : ovNorm;
        T.Contains("TRIAL_LIMIT", ovBody, "overview JSON 字段 段写明 TRIAL_LIMIT");
        T.Contains("错误 JSON（仅 --json 走 stdout）", ovBody, "overview 写明 TRIAL_LIMIT 走 stdout JSON");
        T.Contains("走 stderr 文本 + exit 2，不输出 JSON", ovBody, "overview 其余错误写明走 stderr 文本");
        T.Contains("scanSec 扫描秒数", ovBody, "overview 标明 scanSec 单位（秒）");
        T.Contains("files 文件数", ovBody, "overview 标明 files 单位（文件数，不是字节）");
        T.NotContains("SNAPSHOT_NOT_FOUND", ovNorm, "overview --help 不误写 SNAPSHOT_NOT_FOUND JSON");
        foreach (var key in new[] { "view", "tree" })
        {
            var (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main([key, "--help", "--data-dir", _tempRoot]));
            T.Eq(0, exit, $"{key} --help exit 0（错误通道）");
            T.Eq(string.Empty, err, $"{key} --help 无 stderr（错误通道）");
            var norm = outText.Replace("\r\n", "\n");
            T.Contains("SNAPSHOT_NOT_FOUND", norm, $"{key} --help 写明 SNAPSHOT_NOT_FOUND");
            T.Contains("TRIAL_LIMIT", norm, $"{key} --help 写明 TRIAL_LIMIT");
            T.Contains("--json 走 stdout", norm, $"{key} --help 写明错误 JSON 走 stdout");
        }

        // 3b) growth 没有 exit 3 分支（试用档只限 top 3、exit 0）：退出码不列 TRIAL_LIMIT 旧行
        var (gExit, gOut, gErr) = await CaptureAsync(() => Panz.Cli.Program.Main(["growth", "--help", "--data-dir", _tempRoot]));
        T.Eq(0, gExit, "growth --help exit 0（退出码）");
        T.Eq(string.Empty, gErr, "growth --help 无 stderr（退出码）");
        var gNorm = gOut.Replace("\r\n", "\n");
        T.NotContains("试用档显式指定旧快照", gNorm, "growth --help 不列过期 exit 3 行");
        T.NotContains("TRIAL_LIMIT", gNorm, "growth --help 不提 TRIAL_LIMIT");
        T.NotContains("\n  3  ", gNorm, "growth --help 退出码区不列 3");
        T.Contains("\n  0  成功", gNorm, "growth --help 退出码保留 0 成功");
        T.Contains("\n  2  参数冲突", gNorm, "growth --help 退出码保留 2 错误");

        // 3c) view --help 的 ownDelta 口径：不是 alloc 差、不含已消失目录（2026-12-26）
        var (vExit, vOut, vErr) = await CaptureAsync(() => Panz.Cli.Program.Main(["view", "--help", "--data-dir", _tempRoot]));
        T.Eq(0, vExit, "view --help exit 0（ownDelta 口径）");
        T.Eq(string.Empty, vErr, "view --help 无 stderr（ownDelta 口径）");
        var vNorm = vOut.Replace("\r\n", "\n");
        var vJsonIdx = vNorm.IndexOf("\nJSON 字段\n", StringComparison.Ordinal);
        var vExIdx = vNorm.IndexOf("\n示例\n", StringComparison.Ordinal);
        var vBody = vJsonIdx >= 0 && vExIdx > vJsonIdx ? vNorm[(vJsonIdx + "\nJSON 字段\n".Length)..vExIdx] : string.Empty;
        T.Contains("不是该组 alloc 较上一份的差", vBody, "view JSON 字段 段：ownDelta 不是该组 alloc 差");
        T.Contains("已不存在", vBody, "view JSON 字段 段：写明已不存在目录");
        T.Contains("口径同 apps.ownDelta", vBody, "view JSON 字段 段：cats ownDelta 口径同 apps");
        T.Contains("不含已消失目录", vBody, "view JSON 字段 段：buckets ownDelta 不含已消失目录");
        T.NotContains("ownDelta 自身较同链上一份的变化", vNorm, "view --help 不再用旧 ownDelta 措辞");

        // 4) 不输出 --json 的命令（activate / store prune / verify / model show 等）没有 JSON 字段 段
        foreach (var key in HelpRegistry.AllKeys)
        {
            if (jsonKeys.Contains(key)) continue;
            T.Check(HelpRegistry.Get(key).JsonFields is null, $"{key} 的 HelpEntry.JsonFields 为 null");
            var parts = key.Split(' ', 2);
            var (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
                parts.Concat(["--help", "--data-dir", _tempRoot]).ToArray()));
            T.Eq(0, exit, $"{key} --help exit 0（无 JSON 字段）");
            T.Eq(string.Empty, err, $"{key} --help 无 stderr（无 JSON 字段）");
            T.NotContains("JSON 字段", outText, $"{key} --help 不出现 JSON 字段 段");
        }
        foreach (var key in new[] { "activate", "store prune", "verify", "model show" })
        {
            T.Check(!jsonKeys.Contains(key), $"无 --json 命令 {key} 不在 JSON 字段 清单里");
            T.Check(HelpRegistry.Get(key).JsonFields is null, $"{key} 没有 JsonFields");
        }

        // 5) 主 help 不展开 JSON 字段 段
        var (mExit, mOut, mErr) = await CaptureAsync(() => Panz.Cli.Program.Main(["--help"]));
        T.Eq(0, mExit, "主 help exit 0（不含 JSON 字段）");
        T.Eq(string.Empty, mErr, "主 help 无 stderr（不含 JSON 字段）");
        T.NotContains("JSON 字段", mOut, "主 help 不展开 JSON 字段 段");
    }

    // ---------------- CLI 危险命令确认门（2026-12-25） ----------------

    private static string[] SnapshotTempTree()
        => Directory.GetFileSystemEntries(_tempRoot, "*", SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.Ordinal).ToArray();

    private static async Task TestDangerConfirm()
    {
        ResetLocalConfig();

        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["migrate"] = "此操作会在目标路径新建数据库文件并写入全部快照数据（目标库已存在会拒绝，原 ndjson 只读），请确认是否执行？确认执行请在命令后加 -y。",
            ["import-ndjson"] = "此操作会向目标库追加写入快照数据（可能重复导入、改变最新快照），请确认是否执行？确认执行请在命令后加 -y。",
            ["store prune"] = "此操作会导致库里较早的 done 快照及对应孤儿概述文件被永久删除、数据丢失且不可恢复，请确认是否执行？确认执行请在命令后加 -y。",
            ["reclassify"] = "此操作会导致库里原有归属与待复核数据被覆盖丢失（历史快照结论可能改变），请确认是否执行？确认执行请在命令后加 -y。",
        };
        var banned = new[] { "-y", "确认执行", "请确认是否执行", "双重确认" };

        // 1) 元数据：四个危险条目 ConfirmLine 逐字对齐需求；非危险条目为 null
        T.Check(HelpRegistry.DangerousKeys.SequenceEqual(["migrate", "import-ndjson", "store prune", "reclassify"]),
            "确认门：危险命令仍为固定四个");
        foreach (var key in HelpRegistry.DangerousKeys)
        {
            var e = HelpRegistry.Get(key);
            T.Check(e.Dangerous, $"{key} 标 Dangerous");
            T.Eq(expected[key], e.ConfirmLine ?? string.Empty, $"{key} ConfirmLine 文案逐字");
        }
        foreach (var key in HelpRegistry.AllKeys)
        {
            var e = HelpRegistry.Get(key);
            if (e.Dangerous) T.Check(!string.IsNullOrWhiteSpace(e.ConfirmLine), $"{key} 危险条目有 ConfirmLine");
            else T.Check(e.ConfirmLine is null, $"{key} 非危险条目 ConfirmLine 为 null");
        }

        // 2) 主 help / 每条 --help 都不含禁用词、不打印 ConfirmLine；--help 带 -y 仍纯帮助 exit 0
        var (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(["--help"]));
        T.Eq(0, exit, "危险确认门：panzcli --help exit 0");
        T.Eq(string.Empty, err, "危险确认门：panzcli --help 无 stderr");
        foreach (var word in banned)
            T.NotContains(word, outText, $"主 help 不含「{word}」");
        foreach (var line in expected.Values)
            T.NotContains(line, outText, "主 help 不打印 ConfirmLine");

        foreach (var key in HelpRegistry.AllKeys)
        {
            var parts = key.Split(' ', 2);
            var cliArgs = parts.Concat(["--help"]).ToArray();
            (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(cliArgs));
            T.Eq(0, exit, $"{key} --help exit 0");
            foreach (var word in banned)
                T.NotContains(word, outText + err, $"{key} --help 不含「{word}」");
            foreach (var line in expected.Values)
                T.NotContains(line, outText, $"{key} --help 不打印 ConfirmLine");
        }

        foreach (var cliArgs in new string[][]
                 {
                     ["--help", "-y"],
                     ["migrate", "--help", "-y"],
                     ["import-ndjson", "-y", "--help"],
                     ["store", "prune", "--help", "-y"],
                     ["reclassify", "--help", "-y"],
                 })
        {
            (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(cliArgs));
            var label = string.Join(' ', cliArgs);
            T.Eq(0, exit, $"{label} exit 0（--help 带 -y 仍纯帮助）");
            T.Eq(string.Empty, err, $"{label} 无 stderr");
            T.Contains("用法", outText, $"{label} 仍输出帮助");
            foreach (var word in banned)
                T.NotContains(word, outText, $"{label} 不含「{word}」");
        }

        // 3) 解析：判定以 HelpRegistry.DangerousKeys 为准；-y 精确 token（Ordinal），任意位置
        var dangerousCases = new (string Key, string[] Args)[]
        {
            ("migrate", ["migrate", "--from", "a.ndjson", "--db", "b.db"]),
            ("import-ndjson", ["import-ndjson", "--from", "a.ndjson", "--db", "b.db", "--create"]),
            ("store prune", ["store", "prune", "--db", "b.db", "--keep", "1"]),
            ("reclassify", ["reclassify", "--vol", "C", "--all"]),
        };
        foreach (var (key, cliArgs) in dangerousCases)
        {
            T.Eq(expected[key], DangerConfirm.WarningFor(cliArgs) ?? string.Empty, $"{key} 无 -y 命中确认文案");
            T.Check(!DangerConfirm.Confirmed(cliArgs), $"{key} 无 -y 未确认");
            var (cexit, cout, cerr) = Capture(() => DangerConfirm.Check(cliArgs));
            T.Eq(1, cexit, $"{key} 无 -y Check exit 1");
            T.Eq(string.Empty, cout, $"{key} 无 -y Check 不写 stdout");
            T.Eq(expected[key] + "\n", cerr.Replace("\r\n", "\n"), $"{key} 无 -y Check stderr 恰一行确认文案");
        }

        T.Check(DangerConfirm.Confirmed(["migrate", "-y"]), "-y 紧跟命令算确认");
        T.Check(DangerConfirm.Confirmed(["migrate", "--from", "x", "-y", "--db", "y"]), "-y 在中间算确认");
        T.Check(DangerConfirm.Confirmed(["reclassify", "--vol", "C", "--all", "-y"]), "-y 在末尾算确认");
        T.Check(!DangerConfirm.Confirmed(["migrate", "--yes"]), "--yes 不算确认");
        T.Check(!DangerConfirm.Confirmed(["migrate", "-Y"]), "-Y 不算确认");
        T.Check(!DangerConfirm.Confirmed(["migrate", "-y1"]), "-y1 不算确认");
        T.Eq(1, Capture(() => DangerConfirm.Check(["migrate", "--yes"])).Exit, "--yes 未确认仍 exit 1");
        T.Eq(1, Capture(() => DangerConfirm.Check(["migrate", "-Y"])).Exit, "-Y 未确认仍 exit 1");
        T.Eq(0, DangerConfirm.Check(["migrate", "-y", "--from", "x"]), "带 -y 放行");

        foreach (var cliArgs in new string[][]
                 {
                     ["store", "dump", "--db", "x"],
                     ["pending", "apply", "--from", "x"],
                     ["activate", VecDisplayP],
                     ["rules", "update"],
                     ["why", @"C:\"],
                     ["view", "--db", "x"],
                     ["store"],
                     ["store", "self-test"],
                     [],
                 })
        {
            var label = cliArgs.Length == 0 ? "(空)" : string.Join(' ', cliArgs);
            T.Check(DangerConfirm.WarningFor(cliArgs) is null, $"非危险命令 WarningFor 为 null：{label}");
            T.Eq(0, DangerConfirm.Check(cliArgs), $"非危险命令 Check 放行：{label}");
        }

        // 4) Main 无 -y：未激活下 store prune / reclassify 被确认门拦下（exit 1、stdout 空、stderr 恰一行）
        //    不建库、不写 --out、不建 native\、不产生任何文件
        var tag = Guid.NewGuid().ToString("N")[..6];
        var missingDb = Path.Combine(_tempRoot, $"dc-missing-{tag}.db");
        var outPath = Path.Combine(_tempRoot, $"dc-out-{tag}.txt");
        var before = SnapshotTempTree();

        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
            ["store", "prune", "--db", missingDb, "--keep", "1", "--out", outPath, "--data-dir", _tempRoot]));
        T.Eq(1, exit, "Main 无 -y store prune exit 1");
        T.Eq(string.Empty, outText, "Main 无 -y store prune stdout 为空");
        T.Eq(expected["store prune"] + "\n", err.Replace("\r\n", "\n"), "Main 无 -y store prune stderr 恰一行");
        T.Check(!File.Exists(missingDb), "Main 无 -y store prune 不建库");
        T.Check(!File.Exists(outPath), "Main 无 -y store prune 不写 --out");
        T.Check(!Directory.Exists(Path.Combine(_tempRoot, "native")), "Main 无 -y store prune 不建 native");
        T.Check(SnapshotTempTree().SequenceEqual(before), "Main 无 -y store prune 不改数据根任何文件");

        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
            ["reclassify", "--vol", "C", "--db", missingDb, "--all", "--force", "--no-fingerprint", "--out", outPath, "--data-dir", _tempRoot]));
        T.Eq(1, exit, "Main 无 -y reclassify exit 1");
        T.Eq(string.Empty, outText, "Main 无 -y reclassify stdout 为空");
        T.Eq(expected["reclassify"] + "\n", err.Replace("\r\n", "\n"), "Main 无 -y reclassify stderr 恰一行");
        T.Check(!File.Exists(missingDb), "Main 无 -y reclassify 不建库");
        T.Check(!File.Exists(outPath), "Main 无 -y reclassify 不写 --out");
        T.Check(SnapshotTempTree().SequenceEqual(before), "Main 无 -y reclassify 不改数据根任何文件");

        // 5) 许可优先：未激活 / 已过期调 migrate / import-ndjson 不带 -y 仍先 exit 3，stderr 是许可文案（不含确认文案）
        var fromPath = Path.Combine(_tempRoot, $"dc-from-{tag}.ndjson");
        var bs = (char)92;
        var ndjsonLine = "{\"t\":\"2026-12-01T00:00:00Z\",\"used\":300,\"total\":400,\"dirs\":[["
            + JsonOut.Quote("C:" + bs) + ",300,300,2,0,0,0],["
            + JsonOut.Quote("C:" + bs + "Data") + ",200,200,1,0,0,0]]}";
        File.WriteAllText(fromPath, ndjsonLine + "\n", new UTF8Encoding(false));
        before = SnapshotTempTree();

        foreach (var (key, cliArgs) in new (string Key, string[] Args)[]
                 {
                     ("migrate", ["migrate", "--from", fromPath, "--db", Path.Combine(_tempRoot, $"dc-mig-un-{tag}.db"), "--out", outPath]),
                     ("import-ndjson", ["import-ndjson", "--from", fromPath, "--db", Path.Combine(_tempRoot, $"dc-imp-un-{tag}.db"), "--create", "--out", outPath]),
                 })
        {
            var full = cliArgs.Concat(["--data-dir", _tempRoot]).ToArray();
            (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(full));
            T.Eq(3, exit, $"未激活 {key} 无 -y 仍先 exit 3");
            T.Eq(string.Empty, outText, $"未激活 {key} 无 -y stdout 为空");
            T.Contains($"{key} 需要已激活的 Pro 激活码", err, $"未激活 {key} 无 -y 是许可文案");
            T.NotContains(expected[key], err, $"未激活 {key} 无 -y 不出确认文案");
            T.Check(SnapshotTempTree().SequenceEqual(before), $"未激活 {key} 无 -y 不产生任何文件");
        }

        var expiredCfg = CfgFor("2020-01-01");
        T.Check(expiredCfg.Save() is null, "写已过期本地许可（危险确认门）");
        before = SnapshotTempTree();
        foreach (var (key, cliArgs) in new (string Key, string[] Args)[]
                 {
                     ("migrate", ["migrate", "--from", fromPath, "--db", Path.Combine(_tempRoot, $"dc-mig-ex-{tag}.db"), "--out", outPath]),
                     ("import-ndjson", ["import-ndjson", "--from", fromPath, "--db", Path.Combine(_tempRoot, $"dc-imp-ex-{tag}.db"), "--create", "--out", outPath]),
                 })
        {
            var full = cliArgs.Concat(["--data-dir", _tempRoot]).ToArray();
            (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(full));
            T.Eq(3, exit, $"已过期 {key} 无 -y 仍先 exit 3");
            T.Contains($"激活码已过期（到期日 2020-01-01）：{key} 需要有效激活码", err, $"已过期 {key} 无 -y 是许可文案");
            T.NotContains(expected[key], err, $"已过期 {key} 无 -y 不出确认文案");
            T.Check(SnapshotTempTree().SequenceEqual(before), $"已过期 {key} 无 -y 不产生任何文件");
        }
        ResetLocalConfig();

        // 6) 已激活：migrate / import-ndjson 无 -y 被确认门拦下，不建目标库、不写 --out、不触发 AutoCheck（CheckedAt 不变）
        var activeCfg = CfgFor("2027-12-16");
        activeCfg.CheckedAt = 1;   // 故意过期 TTL：若走到 AutoCheck 会先写 check.at 并联网
        T.Check(activeCfg.Save() is null, "写有效激活许可（确认门拦截用）");
        before = SnapshotTempTree();

        foreach (var (key, db, cliArgs) in new (string Key, string Db, string[] Args)[]
                 {
                     ("migrate", Path.Combine(_tempRoot, $"dc-mig-blk-{tag}.db"),
                         ["migrate", "--from", fromPath, "--db", Path.Combine(_tempRoot, $"dc-mig-blk-{tag}.db"), "--out", outPath]),
                     ("import-ndjson", Path.Combine(_tempRoot, $"dc-imp-blk-{tag}.db"),
                         ["import-ndjson", "--from", fromPath, "--db", Path.Combine(_tempRoot, $"dc-imp-blk-{tag}.db"), "--create", "--out", outPath]),
                 })
        {
            var full = cliArgs.Concat(["--data-dir", _tempRoot]).ToArray();
            (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(full));
            T.Eq(1, exit, $"已激活 {key} 无 -y exit 1");
            T.Eq(string.Empty, outText, $"已激活 {key} 无 -y stdout 为空");
            T.Eq(expected[key] + "\n", err.Replace("\r\n", "\n"), $"已激活 {key} 无 -y stderr 恰一行");
            T.Check(!File.Exists(db), $"已激活 {key} 无 -y 不建目标库");
            T.Check(!File.Exists(outPath), $"已激活 {key} 无 -y 不写 --out");
            T.Check(SnapshotTempTree().SequenceEqual(before), $"已激活 {key} 无 -y 不改数据根任何文件");
        }
        T.Eq(1L, CliConfig.Load().CheckedAt, "被拦下时不触发 AutoCheck（check.at 未写）");

        // 7) 带 -y 真执行：四个危险命令照常跑（-y 被忽略为普通参数），exit 0
        activeCfg = CfgFor("2027-12-16");
        activeCfg.CheckedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();   // TTL 内：AutoCheck 不发请求
        T.Check(activeCfg.Save() is null, "写有效激活许可（带 -y 真执行用）");

        const long mb = 1024 * 1024;
        var pruneDb = Path.Combine(_tempRoot, $"dc-prune-{tag}.db");
        using (var seed = Store.Open(pruneDb))
        {
            var rootDir = seed.GetOrCreateDir("C:" + bs, null, 0);
            for (var i = 1; i <= 3; i++)
            {
                var sid = seed.BeginSnapshot("C:" + bs, "normal", "ntfs", 4, "rev", "{}",
                    DateTimeOffset.Parse($"2026-12-0{i}T00:00:00Z"));
                var child = seed.GetOrCreateDir("C:" + bs + "Data" + i, rootDir, 1);
                seed.InsertMetrics([
                    new MetricRow(SnapshotId: sid, DirId: rootDir, Alloc: 2 * mb, Link: 0, SelfAlloc: 0, FileCount: 0, CloudCount: 0, Delta: 0),
                    new MetricRow(SnapshotId: sid, DirId: child, Alloc: 2 * mb, Link: 0, SelfAlloc: 2 * mb, FileCount: 1, CloudCount: 0, Delta: 0),
                ]);
                seed.FinishSnapshot(sid, "done", 10);
            }
        }
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
            ["store", "prune", "--db", pruneDb, "--keep", "1", "-y", "--data-dir", _tempRoot]));
        T.Eq(0, exit, "带 -y store prune exit 0");
        T.Contains("prune:", outText, "带 -y store prune 正常输出 prune 摘要");
        T.Contains("3 → 1", outText, "带 -y store prune 真删掉 2 份");
        using (var after = Store.Open(pruneDb))
            T.Eq(1, after.ListDoneSnapshots().Count, "带 -y store prune 后库剩 1 份 done 快照");

        var reclassDb = BuildQueryDb(out _, out _);
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
            ["reclassify", "--vol", "C", "-y", "--all", "--force", "--no-fingerprint", "--db", reclassDb, "--data-dir", _tempRoot]));
        T.Eq(0, exit, "带 -y reclassify exit 0");
        T.Contains("快照   =", outText, "带 -y reclassify 正常重建输出");
        T.NotContains(expected["reclassify"], err, "带 -y reclassify 不出确认文案");

        var migDbY = Path.Combine(_tempRoot, $"dc-mig-y-{tag}.db");
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
            ["migrate", "-y", "--from", fromPath, "--db", migDbY, "--data-dir", _tempRoot]));
        T.Eq(0, exit, "带 -y migrate exit 0");
        T.Eq(string.Empty, err, "带 -y migrate 无 stderr");
        T.Contains("snapshots   = 1", outText, "带 -y migrate 真导入 1 条");
        T.Check(File.Exists(migDbY), "带 -y migrate 已建新库");

        var impDbY = Path.Combine(_tempRoot, $"dc-imp-y-{tag}.db");
        (exit, outText, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
            ["import-ndjson", "--from", fromPath, "-y", "--db", impDbY, "--create", "--data-dir", _tempRoot]));
        T.Eq(0, exit, "带 -y import-ndjson exit 0");
        T.Eq(string.Empty, err, "带 -y import-ndjson 无 stderr");
        T.Contains("imported = 1", outText, "带 -y import-ndjson 真导入 1 条");
        T.Check(File.Exists(impDbY), "带 -y import-ndjson 已建目标库");

        ResetLocalConfig();
    }

    private static void TestViewFormalization()
    {
        var db = BuildQueryDb(out var latest, out var first);
        ResetLocalConfig();

        // 试用档：缺省 = 最新 done 快照 → 正常输出（--json 不加额外字段）
        var (exit, output, err) = Capture(() => Panz.Cli.Program.View(["--json", "--db", db]));
        T.Eq(0, exit, "view 试用档缺省 exit 0");
        T.Eq("", err, "view 试用档缺省无 stderr");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Eq("C:\\", root.GetProperty("root").GetString(), "view --json 字段不变（root）");
            T.Check(root.TryGetProperty("totalAlloc", out var ta) && ta.GetInt64() == 28 * 1024 * 1024L,
                "view 缺省最新快照（totalAlloc = 最新份 28MB 而不是 #1 的 3MB）");
            T.Check(root.TryGetProperty("apps", out _) && root.TryGetProperty("cats", out _)
                    && root.TryGetProperty("buckets", out _) && root.TryGetProperty("tree", out _),
                "view --json 字段不变（apps/cats/buckets/tree）");
            T.Check(!root.TryGetProperty("trial", out _), "view --json 不加额外字段");
        }

        // 试用档显式旧快照 → TRIAL_LIMIT exit 3
        (exit, output, err) = Capture(() => Panz.Cli.Program.View(["--json", "--db", db, "--snapshot", first.ToString()]));
        T.Eq(3, exit, "view 试用档旧快照 --json exit 3");
        T.Eq("", err, "view 试用档旧快照 --json 不打 stderr");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Eq("TRIAL_LIMIT", root.GetProperty("error").GetString(), "view 旧快照 error=TRIAL_LIMIT");
            T.Eq(latest, root.GetProperty("latest").GetInt64(), "view 旧快照 latest=最新");
            T.Contains($"试用档只能看最新快照（#{latest}）", root.GetProperty("message").GetString(), "view TRIAL_LIMIT message");
        }

        (exit, output, err) = Capture(() => Panz.Cli.Program.View(["--db", db, "--snapshot", first.ToString()]));
        T.Eq(3, exit, "view 试用档旧快照 文本 exit 3");
        T.Eq("", output, "view 旧快照文本不输出正文");
        T.Eq($"试用档只能看最新快照（#{latest}）；激活后可看任意历史快照。", err.Trim(), "view 旧快照文本 stderr 文案");

        (exit, _, _) = Capture(() => Panz.Cli.Program.View(["--json", "--db", db, "--snapshot", latest.ToString()]));
        T.Eq(0, exit, "view 试用档显式最新允许");

        // 已过期：首句换「激活码已过期（到期日 D）…」
        var expiredCfg = new CliConfig { License = TestLicenses.Section(VecDisplayP, "2020-01-01", 1700000000, DeviceA) };
        T.Check(expiredCfg.Save() is null, "写已过期本地许可（view）");
        (exit, output, _) = Capture(() => Panz.Cli.Program.View(["--json", "--db", db, "--snapshot", first.ToString()]));
        T.Eq(3, exit, "view 已过期旧快照 --json exit 3");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var msg = doc.RootElement.GetProperty("message").GetString()!;
            T.Check(msg.StartsWith("激活码已过期（到期日 2020-01-01）", StringComparison.Ordinal), "view 已过期 message 首句");
            T.Contains($"试用档只能看最新快照（#{latest}）", msg, "view 已过期 message 含最新 id");
        }
        (exit, _, err) = Capture(() => Panz.Cli.Program.View(["--db", db, "--snapshot", first.ToString()]));
        T.Eq(3, exit, "view 已过期旧快照 文本 exit 3");
        T.Check(err.StartsWith("激活码已过期（到期日 2020-01-01）", StringComparison.Ordinal)
                && err.Contains($"试用档只能看最新快照（#{latest}）；激活后可看任意历史快照。"), "view 已过期 stderr 首句");

        // 已激活：任意历史快照可看
        ResetLocalConfig();
        WriteActiveLicense();
        (exit, output, _) = Capture(() => Panz.Cli.Program.View(["--json", "--db", db, "--snapshot", first.ToString()]));
        T.Eq(0, exit, "view 已激活可看旧快照");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Check(doc.RootElement.TryGetProperty("totalAlloc", out _), "view 已激活旧快照 JSON");

        // 显式不存在 / 非 done → SNAPSHOT_NOT_FOUND exit 2
        (exit, output, err) = Capture(() => Panz.Cli.Program.View(["--json", "--db", db, "--snapshot", "999"]));
        T.Eq(2, exit, "view 不存在快照 --json exit 2");
        T.Eq("", err, "view SNAPSHOT_NOT_FOUND --json 走 stdout");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Eq("SNAPSHOT_NOT_FOUND", doc.RootElement.GetProperty("error").GetString(), "view SNAPSHOT_NOT_FOUND code");
            T.Contains("999", doc.RootElement.GetProperty("message").GetString(), "view SNAPSHOT_NOT_FOUND message");
        }
        (exit, output, err) = Capture(() => Panz.Cli.Program.View(["--db", db, "--snapshot", "999"]));
        T.Eq(2, exit, "view 不存在快照 文本 exit 2");
        T.Check(output == "" && err.Contains("999"), "view 不存在快照文本 stderr");

        // 库不存在：不建库，stderr `没有库：` exit 2
        var missingDb = Path.Combine(_tempRoot, "no-such-view.db");
        (exit, _, err) = Capture(() => Panz.Cli.Program.View(["--json", "--db", missingDb]));
        T.Eq(2, exit, "view 库不存在 exit 2");
        T.Contains($"没有库：{Path.GetFullPath(missingDb)}", err, "view 库不存在 stderr");
        T.Check(!File.Exists(missingDb), "view 库不存在不建库");

        // --db 缺省 = AppPaths.Db（不存在时同样 stderr 没有库 / 或库里没有 done 快照）
        (exit, _, err) = Capture(() => Panz.Cli.Program.View(["--json"]));
        T.Eq(2, exit, "view 缺省 --db exit 2");
        T.Check(err.Contains("没有库：", StringComparison.Ordinal) || err.Contains("库里没有 done 快照", StringComparison.Ordinal),
            "view 缺省 --db 指向 AppPaths.Db");

        // 没有 done 快照 → exit 2
        var emptyDb = NewDbPath("view-empty");
        using (var store = Store.Open(emptyDb)) { }
        (exit, _, err) = Capture(() => Panz.Cli.Program.View(["--db", emptyDb]));
        T.Eq(2, exit, "view 无 done 快照 exit 2");
        T.Contains("库里没有 done 快照", err, "view 无 done 快照 stderr");

        ResetLocalConfig();
    }

    private static string BuildWhyDb()
    {
        const long mb = 1024 * 1024;
        var db = NewDbPath("why");
        using var store = Store.Open(db);
        var s = store.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev", "{}", DateTimeOffset.Parse("2026-12-18T12:00:00Z"));
        var root = store.GetOrCreateDir("C:\\", null, 0);
        var data = store.GetOrCreateDir("C:\\Data", root, 1);
        var app1 = store.GetOrCreateDir("C:\\Data\\App1", data, 2);
        store.InsertMetrics([
            new MetricRow(s, root, 5 * mb, 0, 0, 0, 0, 0),
            new MetricRow(s, data, 5 * mb, 0, 0, 0, 0, 0),
            new MetricRow(s, app1, 5 * mb, 1 * mb, 4 * mb, 3, 0, 2 * mb, 0, 0),
        ]);
        store.InsertAttribution(s, app1, "App1", "开发", "app_cat", "rule");
        store.FinishSnapshot(s, "done", 10);
        store.UpsertPending([
            new PendingRow("C:\\Data\\App1", 5 * mb, 5 * mb, 5 * mb, 3, "", "", "", "r1",
                Form: "app", App: "App1", Cat: "开发", Note: "备注"),
        ]);
        AppMapAdmin.UpsertRule(store, "C", "C:\\Data\\App1", "App1", "开发", wide: false, nonApp: false, note: "手写规则");
        return db;
    }

    private static void TestWhyJson()
    {
        var db = BuildWhyDb();
        ResetLocalConfig();   // why 不要求激活

        var (exit, output, err) = Capture(() => WhyCommand.Run(["why", "C:\\Data\\App1", "--json", "--db", db]));
        T.Eq(0, exit, "why --json exit 0");
        T.Eq("", err, "why --json 无 stderr");
        T.Eq(1, output.Trim().Split('\n').Length, "why --json 单行紧凑");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            var items = root.GetProperty("items");
            T.Eq(1, items.GetArrayLength(), "why --json items 1 条");
            var it = items[0];
            T.Eq("C:\\Data\\App1", it.GetProperty("path").GetString(), "why path 规范化");
            T.Eq("C", it.GetProperty("volume").GetString(), "why volume");
            T.Check(it.GetProperty("valid").GetBoolean(), "why valid=true");
            var snap = it.GetProperty("snapshot");
            T.Check(snap.GetProperty("id").GetInt64() > 0, "why snapshot.id");
            T.Check(snap.GetProperty("startedAt").GetString()!.Length > 0, "why snapshot.startedAt");
            var dir = it.GetProperty("dir");
            T.Check(dir.GetProperty("found").GetBoolean(), "why dir.found=true");
            T.Eq(5 * 1024 * 1024L, dir.GetProperty("alloc").GetInt64(), "why dir.alloc");
            T.Eq(4 * 1024 * 1024L, dir.GetProperty("selfAlloc").GetInt64(), "why dir.selfAlloc");
            T.Eq(3, dir.GetProperty("files").GetInt32(), "why dir.files");
            T.Eq(2 * 1024 * 1024L, dir.GetProperty("delta").GetInt64(), "why dir.delta");
            T.Check(!dir.GetProperty("denied").GetBoolean(), "why dir.denied=false");
            T.Check(!dir.GetProperty("selfDenied").GetBoolean(), "why dir.selfDenied=false");
            T.Eq("app_cat", dir.GetProperty("form").GetString(), "why dir.form");
            T.Eq("App1", dir.GetProperty("app").GetString(), "why dir.app");
            T.Eq("开发", dir.GetProperty("category").GetString(), "why dir.category");
            var pending = it.GetProperty("pending");
            T.Check(pending.GetProperty("present").GetBoolean(), "why pending.present=true");
            T.Eq("app", pending.GetProperty("form").GetString(), "why pending.form");
            T.Eq("App1", pending.GetProperty("app").GetString(), "why pending.app");
            T.Eq("开发", pending.GetProperty("category").GetString(), "why pending.category");
            T.Eq("备注", pending.GetProperty("note").GetString(), "why pending.note");
            T.Eq("r1", pending.GetProperty("reason").GetString(), "why pending.reason");
            var rules = it.GetProperty("rules");
            T.Eq(1, rules.GetProperty("exact").GetArrayLength(), "why rules.exact 1 条");
            var rule = rules.GetProperty("exact")[0];
            T.Eq("c:\\data\\app1", rule.GetProperty("key").GetString(), "why rule.key");
            T.Eq("app", rule.GetProperty("form").GetString(), "why rule.form");
            T.Eq("App1", rule.GetProperty("app").GetString(), "why rule.app");
            T.Eq("开发", rule.GetProperty("category").GetString(), "why rule.category");
            T.Eq("手写规则", rule.GetProperty("note").GetString(), "why rule.note");
            T.Eq("manual", rule.GetProperty("source").GetString(), "why rule.source");
            T.Eq(0, rules.GetProperty("pattern").GetArrayLength(), "why rules.pattern 0");
            var fp = it.GetProperty("fingerprint");
            T.Check(fp.TryGetProperty("hit", out var hit) && hit.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "why fingerprint.hit bool");
            T.Check(fp.TryGetProperty("key", out _) && fp.TryGetProperty("form", out _)
                    && fp.TryGetProperty("app", out _) && fp.TryGetProperty("category", out _)
                    && fp.TryGetProperty("score", out _) && fp.TryGetProperty("note", out _)
                    && fp.TryGetProperty("source", out _)
                    && fp.TryGetProperty("entries", out var entries) && entries.GetInt32() > 0,
                "why fingerprint 字段齐全");
            T.Check(!it.TryGetProperty("exe", out _), "why 不带 --exe 时无 exe 字段");
        }

        // 不在快照 / 不在待复核 / 无规则
        (exit, output, _) = Capture(() => WhyCommand.Run(["why", "C:\\Nope\\x", "--json", "--db", db]));
        T.Eq(0, exit, "why --json 未知路径 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var it = doc.RootElement.GetProperty("items")[0];
            T.Check(it.GetProperty("valid").GetBoolean(), "未知盘符路径 valid=true");
            T.Check(!it.GetProperty("dir").GetProperty("found").GetBoolean(), "未知路径 dir.found=false");
            T.Check(!it.GetProperty("pending").GetProperty("present").GetBoolean(), "未知路径 pending.present=false");
            T.Eq(0, it.GetProperty("rules").GetProperty("exact").GetArrayLength(), "未知路径 rules.exact 空");
        }

        // 非盘符路径：valid=false，只带 path/volume/valid（+error）
        (exit, output, _) = Capture(() => WhyCommand.Run(["why", "relative\\dir", "--json", "--db", db]));
        T.Eq(0, exit, "why 非盘符路径 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var it = doc.RootElement.GetProperty("items")[0];
            T.Eq("relative\\dir", it.GetProperty("path").GetString(), "非盘符 path 原样");
            T.Eq("", it.GetProperty("volume").GetString(), "非盘符 volume 空");
            T.Check(!it.GetProperty("valid").GetBoolean(), "非盘符 valid=false");
            T.Check(it.TryGetProperty("error", out _), "非盘符带 error 说明");
            T.Check(!it.TryGetProperty("dir", out _) && !it.TryGetProperty("pending", out _)
                    && !it.TryGetProperty("snapshot", out _), "非盘符只带 path/volume/valid/error");
        }

        // --exe：目录不存在 → scanned=false + error；--json 与 --exe 同用允许；--kids 对 JSON 无影响
        (exit, output, _) = Capture(() => WhyCommand.Run(
            ["why", "C:\\Nope\\x", "--json", "--exe", "--kids", "0", "--db", db, "C:\\Data\\App1"]));
        T.Eq(0, exit, "why --json --exe 多路径 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var items = doc.RootElement.GetProperty("items");
            T.Eq(2, items.GetArrayLength(), "why 多路径 2 条");
            var exe = items[0].GetProperty("exe");
            T.Check(!exe.GetProperty("scanned").GetBoolean(), "exe 不存在目录 scanned=false");
            T.Eq(0, exe.GetProperty("seen").GetInt32(), "exe seen=0");
            T.Eq(0, exe.GetProperty("groups").GetArrayLength(), "exe groups 空");
            T.Contains("目录不存在", exe.GetProperty("error").GetString(), "exe error 说明");
            T.Check(items[1].TryGetProperty("exe", out _), "why --exe 每条都带 exe");
            T.Check(!items[0].TryGetProperty("kids", out _), "why --json 忽略 --kids");
        }

        // 没有库：stderr + exit 2（保持现状）
        var missingDb = Path.Combine(_tempRoot, "no-such-why.db");
        (exit, output, err) = Capture(() => WhyCommand.Run(["why", "C:\\x", "--json", "--db", missingDb]));
        T.Eq(2, exit, "why 没有库 exit 2");
        T.Contains($"没有库：{Path.GetFullPath(missingDb)}", err, "why 没有库 stderr");
        T.Check(!File.Exists(missingDb), "why 没有库不建库");
        T.Eq("", output, "why 没有库 stdout 空");

        // 文本模式行为不变
        (exit, output, _) = Capture(() => WhyCommand.Run(["why", "C:\\Data\\App1", "--db", db]));
        T.Eq(0, exit, "why 文本 exit 0");
        T.Contains("路径     C:\\Data\\App1", output, "why 文本路径");
        T.Contains("待复核   是", output, "why 文本待复核");

        ResetLocalConfig();
    }

    private static string BuildTreeDb(out long s1, out long s2, out long sOther, out long sRunning)
    {
        const long mb = 1024 * 1024;
        const long kb = 1024;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var db = NewDbPath("tree");
        using var store = Store.Open(db);

        var root = store.GetOrCreateDir("C:\\", null, 0);
        var users = store.GetOrCreateDir("C:\\Users", root, 1);
        var me = store.GetOrCreateDir("C:\\Users\\me", users, 2);
        var docs = store.GetOrCreateDir("C:\\Users\\me\\Docs", me, 3);
        var pub = store.GetOrCreateDir("C:\\Users\\Public", users, 2);
        var homeDir = store.GetOrCreateDir(home, users, 2);
        var probe = store.GetOrCreateDir(home + "\\TreeProbe", homeDir, 3);
        var probeChild = store.GetOrCreateDir(home + "\\TreeProbe\\Child", probe, 4);
        var win = store.GetOrCreateDir("C:\\Windows", root, 1);
        var sys32 = store.GetOrCreateDir("C:\\Windows\\System32", win, 2);
        var wtemp = store.GetOrCreateDir("C:\\Windows\\Temp", win, 2);
        var many = store.GetOrCreateDir("C:\\Many", root, 1);
        var manyKids = new List<long>();
        for (var i = 1; i <= 25; i++)
            manyKids.Add(store.GetOrCreateDir("C:\\Many\\M" + i.ToString("00"), many, 2));
        var bulks = new List<long>();
        for (var i = 1; i <= 20; i++)
            bulks.Add(store.GetOrCreateDir("C:\\Bulk" + i.ToString("00"), root, 1));
        var empty = store.GetOrCreateDir("C:\\Empty", root, 1);

        void Fill(long snap)
        {
            var rows = new List<MetricRow>
            {
                new MetricRow(SnapshotId: snap, DirId: root, Alloc: 8 * mb, Link: 0, SelfAlloc: 0, FileCount: 0, CloudCount: 0, Delta: 0),
                new MetricRow(SnapshotId: snap, DirId: users, Alloc: 4 * mb, Link: 0, SelfAlloc: 1 * mb, FileCount: 10, CloudCount: 0, Delta: 1 * mb),
                new MetricRow(SnapshotId: snap, DirId: me, Alloc: 3 * mb, Link: 0, SelfAlloc: 512 * kb, FileCount: 5, CloudCount: 0, Delta: 0),
                new MetricRow(SnapshotId: snap, DirId: docs, Alloc: 2 * mb, Link: 0, SelfAlloc: 2 * mb, FileCount: 2, CloudCount: 0, Delta: 0),
                new MetricRow(SnapshotId: snap, DirId: pub, Alloc: 1 * mb, Link: 0, SelfAlloc: 1 * mb, FileCount: 1, CloudCount: 0, Delta: 0),
                new MetricRow(SnapshotId: snap, DirId: homeDir, Alloc: 256 * kb, Link: 0, SelfAlloc: 128 * kb, FileCount: 1, CloudCount: 0, Delta: 0),
                new MetricRow(SnapshotId: snap, DirId: probe, Alloc: 128 * kb, Link: 0, SelfAlloc: 0, FileCount: 0, CloudCount: 0, Delta: 0),
                new MetricRow(SnapshotId: snap, DirId: probeChild, Alloc: 64 * kb, Link: 0, SelfAlloc: 64 * kb, FileCount: 1, CloudCount: 0, Delta: 0),
                new MetricRow(SnapshotId: snap, DirId: win, Alloc: 2 * mb, Link: 0, SelfAlloc: 1 * mb, FileCount: 5, CloudCount: 0, Delta: 0, Denied: 1),
                new MetricRow(SnapshotId: snap, DirId: sys32, Alloc: 1536 * kb, Link: 0, SelfAlloc: 1 * mb, FileCount: 3, CloudCount: 0, Delta: 0, Denied: 1),
                new MetricRow(SnapshotId: snap, DirId: wtemp, Alloc: 512 * kb, Link: 0, SelfAlloc: 512 * kb, FileCount: 1, CloudCount: 0, Delta: 0, SelfDenied: 1),
                new MetricRow(SnapshotId: snap, DirId: many, Alloc: 1 * mb, Link: 0, SelfAlloc: 0, FileCount: 0, CloudCount: 0, Delta: 0),
                new MetricRow(SnapshotId: snap, DirId: empty, Alloc: 0, Link: 0, SelfAlloc: 0, FileCount: 0, CloudCount: 0, Delta: 0, SelfDenied: 1),
            };
            for (var i = 0; i < manyKids.Count; i++)
            {
                var a = (long)(25 - i) * kb;
                rows.Add(new MetricRow(SnapshotId: snap, DirId: manyKids[i], Alloc: a, Link: 0, SelfAlloc: a, FileCount: 1, CloudCount: 0, Delta: 0));
            }
            for (var i = 0; i < bulks.Count; i++)
            {
                var a = (long)(20 - i) * kb;
                rows.Add(new MetricRow(SnapshotId: snap, DirId: bulks[i], Alloc: a, Link: 0, SelfAlloc: a, FileCount: 1, CloudCount: 0, Delta: 0));
            }
            store.InsertMetrics(rows);
        }

        s1 = store.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev", "{}", DateTimeOffset.Parse("2026-12-19T16:43:00Z"));
        Fill(s1);
        store.InsertAttribution(s1, users, "用户资料", "个人", "app_cat", "rule");
        store.InsertAttribution(s1, win, "Windows 系统组件", "系统", "app_cat", "rule");
        store.FinishSnapshot(s1, "done", 10);

        // 另一块盘（D）的旧快照：id 介于 s1 与 s2 之间，全库最新 done 仍是 s2
        var rootD = store.GetOrCreateDir("D:\\", null, 0);
        var games = store.GetOrCreateDir("D:\\Games", rootD, 1);
        sOther = store.BeginSnapshot("D:\\", "normal", "ntfs", 4, "rev", "{}", DateTimeOffset.Parse("2026-12-18T00:00:00Z"));
        store.InsertMetrics([
            new MetricRow(SnapshotId: sOther, DirId: rootD, Alloc: 1 * mb, Link: 0, SelfAlloc: 0, FileCount: 0, CloudCount: 0, Delta: 0),
            new MetricRow(SnapshotId: sOther, DirId: games, Alloc: 1 * mb, Link: 0, SelfAlloc: 1 * mb, FileCount: 2, CloudCount: 0, Delta: 0),
        ]);
        store.FinishSnapshot(sOther, "done", 10);

        s2 = store.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev", "{}", DateTimeOffset.Parse("2026-12-19T18:00:00Z"));
        Fill(s2);
        store.InsertAttribution(s2, users, "用户资料", "个人", "app_cat", "rule");
        store.InsertAttribution(s2, win, "Windows 系统组件", "系统", "app_cat", "rule");
        store.FinishSnapshot(s2, "done", 10);

        // running（非 done）：tree --snapshot 应拒绝
        sRunning = store.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev", "{}", DateTimeOffset.Parse("2026-12-19T19:00:00Z"));
        return db;
    }

    private static void TestTreeCommand()
    {
        const long mb = 1024 * 1024;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var db = BuildTreeDb(out var s1, out var s2, out var sOther, out var sRunning);
        string startedAtS1;
        using (var st = Store.Open(db)) startedAtS1 = st.StartedAtOf(s1) ?? string.Empty;
        var stampS1 = DashboardExport.StampOf(startedAtS1);

        ResetLocalConfig();
        WriteActiveLicense();

        // ---- view --json：tree 只出卷根直接子目录（24 条 > 默认 limit 20，不限条数）、alloc 倒序、含 denied/selfDenied ----
        var (exit, output, err) = Capture(() => Panz.Cli.Program.View(["--json", "--db", db, "--snapshot", s1.ToString()]));
        T.Eq(0, exit, "view --json（tree 顶层）exit 0");
        T.Eq("", err, "view --json（tree 顶层）无 stderr");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var tree = doc.RootElement.GetProperty("tree");
            T.Eq(24, tree.GetArrayLength(), "view --json tree 只含卷根直接子目录且不限条数（24 条 > 默认 20）");
            T.Eq("C:\\Users", tree[0].GetProperty("path").GetString(), "view tree 第 1 名 Users（alloc 倒序）");
            T.Eq("C:\\Windows", tree[1].GetProperty("path").GetString(), "view tree 第 2 名 Windows");
            T.Eq("C:\\Many", tree[2].GetProperty("path").GetString(), "view tree 第 3 名 Many");
            T.Eq("C:\\Bulk01", tree[3].GetProperty("path").GetString(), "view tree 第 4 名 Bulk01");
            T.Eq("C:\\Empty", tree[23].GetProperty("path").GetString(), "view tree 末位 Empty（alloc 0）");
            T.Check(!tree.EnumerateArray().Any(n => n.GetProperty("path").GetString() == "C:\\Users\\me"), "view tree 不含孙目录（me）");
            T.Check(!tree.EnumerateArray().Any(n => n.GetProperty("path").GetString() == "C:\\Windows\\System32"), "view tree 不含 Windows 子目录");
            var usersRow = tree[0];
            T.Eq("C:\\", usersRow.GetProperty("parent").GetString(), "view tree row.parent=卷根");
            T.Eq(4 * mb, usersRow.GetProperty("alloc").GetInt64(), "view tree row.alloc");
            T.Eq(1 * mb, usersRow.GetProperty("selfAlloc").GetInt64(), "view tree row.selfAlloc");
            T.Eq(10, usersRow.GetProperty("files").GetInt32(), "view tree row.files");
            T.Eq(1 * mb, usersRow.GetProperty("delta").GetInt64(), "view tree row.delta");
            T.Eq(3, usersRow.GetProperty("childDirs").GetInt32(), "view tree row.childDirs");
            T.Eq("用户资料", usersRow.GetProperty("app").GetString(), "view tree row.app");
            T.Eq("个人", usersRow.GetProperty("cat").GetString(), "view tree row.cat");
            T.Check(usersRow.TryGetProperty("denied", out var ud) && ud.ValueKind == JsonValueKind.False, "view tree row 含 denied");
            T.Check(usersRow.TryGetProperty("selfDenied", out var usd) && usd.ValueKind == JsonValueKind.False, "view tree row 含 selfDenied");
            T.Check(tree[1].GetProperty("denied").GetBoolean(), "view tree Windows denied=true");
            T.Check(tree[23].GetProperty("selfDenied").GetBoolean(), "view tree Empty selfDenied=true");
            T.Eq("path,parent,alloc,link,selfAlloc,files,cloud,delta,childDirs,app,cat,denied,selfDenied",
                string.Join(",", usersRow.EnumerateObject().Select(p => p.Name)), "TreeRow 字段顺序与集合（view/tree 共用）");
        }

        // ---- view --no-tree 已删：视为未知参数忽略，tree 照常顶层 ----
        (exit, output, _) = Capture(() => Panz.Cli.Program.View(["--json", "--no-tree", "--db", db, "--snapshot", s1.ToString()]));
        T.Eq(0, exit, "view --json --no-tree 未知参数忽略 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq(24, doc.RootElement.GetProperty("tree").GetArrayLength(), "view --no-tree 不再省略 tree（仍顶层 24 条）");

        // ---- tree 缺 --snapshot / usage ----
        (exit, output, err) = Capture(() => TreeCommand.Run(["tree"]));
        T.Eq(1, exit, "tree 缺 --snapshot exit 1");
        T.Eq("", output, "tree 缺 --snapshot stdout 空");
        T.Contains("usage: panzcli tree --snapshot <id>", err, "tree 缺 --snapshot usage 走 stderr");
        (exit, output, err) = Capture(() => TreeCommand.Run(["tree", "--json", "--limit", "5", "--db", db]));
        T.Eq(1, exit, "tree 只有 --json 没 --snapshot 也 exit 1");
        T.Eq("", output, "tree 缺 snapshot 即使 --json 也不输出 JSON");
        T.Contains("usage: panzcli tree", err, "tree 缺 snapshot usage");

        // ---- --snapshot 非法 / 不存在 / 非 done → exit 2 SNAPSHOT_NOT_FOUND ----
        (exit, output, err) = Capture(() => TreeCommand.Run(["tree", "--snapshot", "abc", "--json", "--db", db]));
        T.Eq(2, exit, "tree --snapshot abc exit 2");
        T.Eq("", err, "tree SNAPSHOT_NOT_FOUND --json 走 stdout");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Eq("SNAPSHOT_NOT_FOUND", doc.RootElement.GetProperty("error").GetString(), "tree 非法 id error=SNAPSHOT_NOT_FOUND");
            T.Contains("abc", doc.RootElement.GetProperty("message").GetString(), "tree 非法 id message");
        }
        (exit, output, _) = Capture(() => TreeCommand.Run(["tree", "--snapshot", "999999", "--json", "--db", db]));
        T.Eq(2, exit, "tree --snapshot 999999 exit 2");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Eq("SNAPSHOT_NOT_FOUND", doc.RootElement.GetProperty("error").GetString(), "tree 不存在快照 SNAPSHOT_NOT_FOUND");
            T.Contains("999999", doc.RootElement.GetProperty("message").GetString(), "tree 不存在快照 message");
        }
        (exit, output, _) = Capture(() => TreeCommand.Run(["tree", "--snapshot", sRunning.ToString(), "--json", "--db", db]));
        T.Eq(2, exit, "tree --snapshot 非 done exit 2");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Contains("不是 done", doc.RootElement.GetProperty("message").GetString(), "tree 非 done message");
        (exit, _, err) = Capture(() => TreeCommand.Run(["tree", "--snapshot", "999999", "--db", db]));
        T.Eq(2, exit, "tree 不存在快照文本 exit 2");
        T.Contains("999999", err, "tree 不存在快照文本 stderr");

        // ---- 默认模式（无路径）：顶层直接子目录、limit 默认 20、截断给 total/shown ----
        (exit, output, err) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--json", "--db", db]));
        T.Eq(0, exit, "tree 默认 --json exit 0");
        T.Eq("", err, "tree 默认 --json 无 stderr");
        T.Eq(1, output.Trim().Split('\n').Length, "tree --json 单行紧凑");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var rootEl = doc.RootElement;
            var snap = rootEl.GetProperty("snapshot");
            T.Eq(s1, snap.GetProperty("id").GetInt64(), "tree snapshot.id");
            T.Eq("C:\\", snap.GetProperty("root").GetString(), "tree snapshot.root");
            T.Check(snap.GetProperty("startedAt").GetString()!.Length > 0, "tree snapshot.startedAt");
            T.Eq(stampS1, snap.GetProperty("stamp").GetString(), "tree snapshot.stamp");
            T.Eq("normal", snap.GetProperty("mode").GetString(), "tree snapshot.mode");
            T.Eq("ntfs", snap.GetProperty("engine").GetString(), "tree snapshot.engine");
            T.Eq(20, rootEl.GetProperty("limit").GetInt32(), "tree 默认 limit=20");
            T.Eq(24, rootEl.GetProperty("total").GetInt32(), "tree 默认 total=24");
            T.Eq(20, rootEl.GetProperty("shown").GetInt32(), "tree 默认 shown=20");
            T.Check(rootEl.GetProperty("truncated").GetBoolean(), "tree 默认 truncated=true");
            var items = rootEl.GetProperty("items");
            T.Eq(20, items.GetArrayLength(), "tree 默认 items 20 条");
            T.Eq("C:\\Users", items[0].GetProperty("path").GetString(), "tree 顶层第 1 名 Users");
            T.Eq("C:\\Windows", items[1].GetProperty("path").GetString(), "tree 顶层第 2 名 Windows");
            T.Eq("C:\\Many", items[2].GetProperty("path").GetString(), "tree 顶层第 3 名 Many");
            T.Eq("C:\\Bulk02", items[4].GetProperty("path").GetString(), "tree 顶层第 5 名 Bulk02");
            T.Check(items[0].TryGetProperty("denied", out _) && items[0].TryGetProperty("selfDenied", out _),
                "tree TreeRow 含 denied/selfDenied");
            T.Check(!rootEl.TryGetProperty("trial", out _), "tree JSON 不加 trial 字段");
        }

        // --limit 5 截断；--limit 1000 不设上限（不夹到 100）
        (exit, output, _) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--json", "--limit", "5", "--db", db]));
        T.Eq(0, exit, "tree --limit 5 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var rootEl = doc.RootElement;
            T.Eq(5, rootEl.GetProperty("limit").GetInt32(), "tree --limit 5 limit 回显");
            T.Eq(24, rootEl.GetProperty("total").GetInt32(), "tree --limit 5 total=24");
            T.Eq(5, rootEl.GetProperty("shown").GetInt32(), "tree --limit 5 shown=5");
            T.Check(rootEl.GetProperty("truncated").GetBoolean(), "tree --limit 5 truncated=true");
            T.Eq(5, rootEl.GetProperty("items").GetArrayLength(), "tree --limit 5 items 5 条");
        }
        (exit, output, _) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--json", "--limit", "1000", "--db", db]));
        T.Eq(0, exit, "tree --limit 1000 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var rootEl = doc.RootElement;
            T.Eq(1000, rootEl.GetProperty("limit").GetInt32(), "tree --limit 1000 不夹到 100（不设上限）");
            T.Eq(24, rootEl.GetProperty("total").GetInt32(), "tree --limit 1000 total=24");
            T.Eq(24, rootEl.GetProperty("shown").GetInt32(), "tree --limit 1000 shown=24");
            T.Check(!rootEl.GetProperty("truncated").GetBoolean(), "tree --limit 1000 不截断");
            T.Eq(24, rootEl.GetProperty("items").GetArrayLength(), "tree --limit 1000 全部 24 条");
        }

        // --limit 非法 exit 2
        (exit, output, err) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--json", "--limit", "0", "--db", db]));
        T.Eq(2, exit, "tree --limit 0 exit 2");
        T.Eq("", output, "tree --limit 0 stdout 空");
        T.Contains("--limit 必须是正整数", err, "tree --limit 0 提示");
        (exit, _, err) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--limit", "abc", "--db", db]));
        T.Eq(2, exit, "tree --limit abc exit 2");
        T.Contains("--limit 必须是正整数", err, "tree --limit abc 提示");
        (exit, _, _) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--limit", "-3", "--db", db]));
        T.Eq(2, exit, "tree --limit -3 exit 2");

        // ---- 路径模式：直接子目录（一层，不递归）----
        (exit, output, _) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--json", "C:\\Users", "--db", db]));
        T.Eq(0, exit, "tree 路径模式 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var rootEl = doc.RootElement;
            T.Eq(20, rootEl.GetProperty("limit").GetInt32(), "tree 路径模式 limit=20");
            T.Check(!rootEl.TryGetProperty("total", out _), "tree 路径模式外层无 total");
            var items = rootEl.GetProperty("items");
            T.Eq(1, items.GetArrayLength(), "tree 路径模式 1 项");
            var it = items[0];
            T.Eq("C:\\Users", it.GetProperty("path").GetString(), "tree 路径项 path");
            T.Check(it.GetProperty("found").GetBoolean(), "tree 路径项 found=true");
            T.Eq(4 * mb, it.GetProperty("alloc").GetInt64(), "tree 路径项 alloc");
            T.Eq(1 * mb, it.GetProperty("selfAlloc").GetInt64(), "tree 路径项 selfAlloc");
            T.Eq(10, it.GetProperty("files").GetInt32(), "tree 路径项 files");
            T.Eq(3, it.GetProperty("childDirs").GetInt32(), "tree 路径项 childDirs=3");
            T.Eq(3, it.GetProperty("totalChildren").GetInt32(), "tree 路径项 totalChildren=3");
            T.Eq(3, it.GetProperty("shown").GetInt32(), "tree 路径项 shown=3");
            T.Check(!it.GetProperty("truncated").GetBoolean(), "tree 路径项 truncated=false");
            var children = it.GetProperty("children");
            T.Eq(3, children.GetArrayLength(), "tree 路径项 children 3 条");
            T.Eq("C:\\Users\\me", children[0].GetProperty("path").GetString(), "children 按 alloc 倒序 me 第一");
            T.Eq("C:\\Users\\Public", children[1].GetProperty("path").GetString(), "children 第二 Public");
            T.Eq("~", children[2].GetProperty("path").GetString(), "children 第三 home 路径折叠 ~");
            T.Check(!children.EnumerateArray().Any(n => n.GetProperty("path").GetString() == "C:\\Users\\me\\Docs"),
                "children 不含孙目录（一层不递归）");
            T.Eq("C:\\Users", children[0].GetProperty("parent").GetString(), "children row.parent");
            T.Check(children[0].TryGetProperty("denied", out _) && children[0].TryGetProperty("selfDenied", out _),
                "children TreeRow 含 denied/selfDenied");
        }

        // 多路径 p1 p2：各自 children；Windows 子目录 denied/selfDenied
        (exit, output, _) = Capture(() => TreeCommand.Run(
            ["tree", "--snapshot", s1.ToString(), "--json", "C:\\Users", "C:\\Windows", "--db", db]));
        T.Eq(0, exit, "tree 多路径 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var items = doc.RootElement.GetProperty("items");
            T.Eq(2, items.GetArrayLength(), "tree 多路径 2 项");
            T.Eq("C:\\Users", items[0].GetProperty("path").GetString(), "多路径第 1 项 Users");
            T.Eq("C:\\Windows", items[1].GetProperty("path").GetString(), "多路径第 2 项 Windows");
            var winChildren = items[1].GetProperty("children");
            T.Eq(2, winChildren.GetArrayLength(), "Windows children 2 条");
            T.Eq("C:\\Windows\\System32", winChildren[0].GetProperty("path").GetString(), "Windows 子目录 System32 在前");
            T.Eq("C:\\Windows\\Temp", winChildren[1].GetProperty("path").GetString(), "Windows 子目录 Temp 在后");
            T.Check(winChildren[0].GetProperty("denied").GetBoolean(), "System32 denied=true");
            T.Check(winChildren[1].GetProperty("selfDenied").GetBoolean(), "Temp selfDenied=true");
            T.Eq(2, items[1].GetProperty("childDirs").GetInt32(), "Windows childDirs=2");
            T.Eq(2, items[1].GetProperty("totalChildren").GetInt32(), "Windows totalChildren=2");
        }

        // ~ 路径：CleanPath 展开；输出折叠回 ~
        (exit, output, _) = Capture(() => TreeCommand.Run(
            ["tree", "--snapshot", s1.ToString(), "--json", "~\\TreeProbe", "--db", db]));
        T.Eq(0, exit, "tree ~ 路径 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var it = doc.RootElement.GetProperty("items")[0];
            T.Eq("~\\TreeProbe", it.GetProperty("path").GetString(), "tree ~ 路径展开后显示仍折叠 ~");
            T.Check(it.GetProperty("found").GetBoolean(), "tree ~ 路径 found=true");
            var children = it.GetProperty("children");
            T.Eq(1, children.GetArrayLength(), "tree ~ 路径 1 个子目录");
            T.Eq("~\\TreeProbe\\Child", children[0].GetProperty("path").GetString(), "tree ~ 子目录折叠 ~");
            T.Eq("~\\TreeProbe", children[0].GetProperty("parent").GetString(), "tree ~ 子目录 parent 折叠 ~");
        }

        // 空目录：found:true、children []、totalChildren 0、shown 0、truncated false
        (exit, output, _) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--json", "C:\\Empty", "--db", db]));
        T.Eq(0, exit, "tree 空目录 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var it = doc.RootElement.GetProperty("items")[0];
            T.Check(it.GetProperty("found").GetBoolean(), "空目录 found=true");
            T.Eq(0, it.GetProperty("childDirs").GetInt32(), "空目录 childDirs=0");
            T.Eq(0, it.GetProperty("totalChildren").GetInt32(), "空目录 totalChildren=0");
            T.Eq(0, it.GetProperty("shown").GetInt32(), "空目录 shown=0");
            T.Check(!it.GetProperty("truncated").GetBoolean(), "空目录 truncated=false");
            T.Eq(0, it.GetProperty("children").GetArrayLength(), "空目录 children=[]");
        }

        // 路径模式 --limit 截断：Many 25 个子目录，--limit 5 → totalChildren 25 / shown 5 / truncated true；--limit 1000 全出
        (exit, output, _) = Capture(() => TreeCommand.Run(
            ["tree", "--snapshot", s1.ToString(), "--json", "C:\\Many", "--limit", "5", "--db", db]));
        T.Eq(0, exit, "tree Many --limit 5 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var it = doc.RootElement.GetProperty("items")[0];
            T.Eq(25, it.GetProperty("childDirs").GetInt32(), "Many childDirs=25");
            T.Eq(25, it.GetProperty("totalChildren").GetInt32(), "Many --limit 5 totalChildren=25");
            T.Eq(5, it.GetProperty("shown").GetInt32(), "Many --limit 5 shown=5");
            T.Check(it.GetProperty("truncated").GetBoolean(), "Many --limit 5 truncated=true");
            var children = it.GetProperty("children");
            T.Eq(5, children.GetArrayLength(), "Many --limit 5 children 5 条");
            T.Eq("C:\\Many\\M01", children[0].GetProperty("path").GetString(), "Many 子目录排序 M01 第一");
            T.Eq("C:\\Many\\M05", children[4].GetProperty("path").GetString(), "Many 子目录排序 M05 第五");
        }
        (exit, output, _) = Capture(() => TreeCommand.Run(
            ["tree", "--snapshot", s1.ToString(), "--json", "C:\\Many", "--limit", "1000", "--db", db]));
        T.Eq(0, exit, "tree Many --limit 1000 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var it = doc.RootElement.GetProperty("items")[0];
            T.Eq(1000, doc.RootElement.GetProperty("limit").GetInt32(), "路径模式 --limit 1000 不设上限");
            T.Eq(25, it.GetProperty("totalChildren").GetInt32(), "Many --limit 1000 totalChildren=25");
            T.Eq(25, it.GetProperty("shown").GetInt32(), "Many --limit 1000 shown=25");
            T.Check(!it.GetProperty("truncated").GetBoolean(), "Many --limit 1000 不截断");
        }

        // found:false：不存在 / 别卷 / 非盘符（同批不整条失败）
        (exit, output, _) = Capture(() => TreeCommand.Run(
            ["tree", "--snapshot", s1.ToString(), "--json", "C:\\Nope", "D:\\Games", "relative\\dir", "\\\\server\\share", "C:\\Users", "--db", db]));
        T.Eq(0, exit, "tree 混合路径 found:false 不整条失败 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var items = doc.RootElement.GetProperty("items");
            T.Eq(5, items.GetArrayLength(), "tree 混合路径 5 项");
            T.Check(!items[0].GetProperty("found").GetBoolean(), "C:\\Nope found=false");
            T.Contains($"不在快照 #{s1}（根 C:\\）里", items[0].GetProperty("error").GetString(), "C:\\Nope error");
            T.Check(!items[1].GetProperty("found").GetBoolean(), "别卷 D:\\Games found=false");
            T.Contains($"不在快照 #{s1}（根 C:\\）里", items[1].GetProperty("error").GetString(), "别卷 error");
            T.Check(!items[2].GetProperty("found").GetBoolean(), "相对路径 found=false");
            T.Contains("只认盘符路径", items[2].GetProperty("error").GetString(), "相对路径 error");
            T.Check(!items[3].GetProperty("found").GetBoolean(), "UNC 路径 found=false");
            T.Contains("只认盘符路径", items[3].GetProperty("error").GetString(), "UNC 路径 error");
            T.Check(items[4].GetProperty("found").GetBoolean(), "同批合法路径 found=true");
            T.Check(!items[0].TryGetProperty("children", out _) && !items[0].TryGetProperty("alloc", out _),
                "found:false 项不带 children/alloc");
        }

        // ---- 文本模式 ----
        (exit, output, _) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--limit", "5", "--db", db]));
        T.Eq(0, exit, "tree 默认文本 exit 0");
        var lines = output.TrimEnd('\n').Split('\n');
        T.Eq($"快照 #{s1}  C:\\  {stampS1}（normal/ntfs）  顶层目录：共 24 个，显示 5 个（--limit 5）",
            lines[0].TrimEnd(), "tree 默认文本首行（截断补 --limit）");
        T.Contains("4.0 MB  自身 1.0 MB  用户资料/个人  C:\\Users", lines[1], "tree 文本行格式");
        T.Eq(6, lines.Length, "tree 默认文本 1 行头 + 5 行目录");

        (exit, output, _) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--limit", "1000", "--db", db]));
        T.Eq(0, exit, "tree 默认文本不截断 exit 0");
        T.Contains("顶层目录：共 24 个，显示 24 个", output.Split('\n')[0], "tree 文本不截断");
        T.NotContains("（--limit 1000）", output, "tree 文本不截断不补 --limit");

        (exit, output, _) = Capture(() => TreeCommand.Run(
            ["tree", "--snapshot", s1.ToString(), "C:\\Users", "C:\\Nope", "C:\\Empty", "--db", db]));
        T.Eq(0, exit, "tree 路径文本 exit 0");
        T.Contains("C:\\Users（共 3 个子目录，显示 3 个）", output, "tree 路径文本段头");
        T.Contains("C:\\Users\\me", output, "tree 路径文本子行");
        T.Contains($"C:\\Nope: 不在快照 #{s1}（根 C:\\）里", output, "tree 路径文本 found:false 行 = {path}: {error}");
        T.NotContains("找不到（", output, "tree 路径文本 found:false 不再套 找不到（）");
        T.Contains("C:\\Empty（共 0 个子目录，显示 0 个）", output, "tree 空目录文本段头");

        (exit, output, _) = Capture(() => TreeCommand.Run(
            ["tree", "--snapshot", s1.ToString(), "C:\\Many", "--limit", "5", "--db", db]));
        T.Eq(0, exit, "tree 路径文本 --limit 5 exit 0");
        T.Contains("C:\\Many（共 25 个子目录，显示 5 个）", output, "tree 路径文本截断写明共 N 个显示 M 个");

        (exit, output, _) = Capture(() => TreeCommand.Run(
            ["tree", "--snapshot", s1.ToString(), "~\\TreeProbe", "--db", db]));
        T.Eq(0, exit, "tree 路径文本 ~ exit 0");
        T.Contains("~\\TreeProbe（共 1 个子目录，显示 1 个）", output, "tree 文本 ~ 段头折叠");
        T.Contains("~\\TreeProbe\\Child", output, "tree 文本 ~ 子行折叠");

        // 缺库 exit 2 stderr 没有库
        var missingDb = Path.Combine(_tempRoot, "no-such-tree.db");
        (exit, output, err) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--json", "--db", missingDb]));
        T.Eq(2, exit, "tree 缺库 exit 2");
        T.Contains($"没有库：{Path.GetFullPath(missingDb)}", err, "tree 缺库 stderr");
        T.Check(!File.Exists(missingDb), "tree 缺库不建库");
        T.Eq("", output, "tree 缺库 stdout 空");

        // ---- 试用档 / 已过期：只许全库最新一份 done（s2）；旧 id / 别卷 → TRIAL_LIMIT exit 3 ----
        ResetLocalConfig();
        (exit, output, _) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s2.ToString(), "--json", "--db", db]));
        T.Eq(0, exit, "tree 试用档最新 s2 允许 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Eq(s2, doc.RootElement.GetProperty("snapshot").GetProperty("id").GetInt64(), "tree 试用档最新快照 id");
            T.Eq(24, doc.RootElement.GetProperty("total").GetInt32(), "tree 试用档最新顶层 total=24");
            T.Check(!doc.RootElement.TryGetProperty("trial", out _), "tree JSON 不加 trial 字段");
        }
        (exit, output, err) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--json", "--db", db]));
        T.Eq(3, exit, "tree 试用档旧 id --json exit 3");
        T.Eq("", err, "tree TRIAL_LIMIT --json 不打 stderr");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Eq("TRIAL_LIMIT", doc.RootElement.GetProperty("error").GetString(), "tree 旧 id error=TRIAL_LIMIT");
            T.Eq(s2, doc.RootElement.GetProperty("latest").GetInt64(), "tree 旧 id latest=最新");
            T.Contains($"试用档只能看最新快照（#{s2}）", doc.RootElement.GetProperty("message").GetString(), "tree TRIAL_LIMIT message");
        }
        (exit, output, err) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--db", db]));
        T.Eq(3, exit, "tree 试用档旧 id 文本 exit 3");
        T.Eq("", output, "tree 旧 id 文本无 stdout");
        T.Contains($"试用档只能看最新快照（#{s2}）", err, "tree 旧 id 文本 stderr");
        (exit, output, _) = Capture(() => TreeCommand.Run(["tree", "--snapshot", sOther.ToString(), "--json", "--db", db]));
        T.Eq(3, exit, "tree 试用档别卷旧 id exit 3");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq("TRIAL_LIMIT", doc.RootElement.GetProperty("error").GetString(), "tree 别卷旧 id TRIAL_LIMIT");

        // 已过期：首句带到期日；最新仍允许
        var expiredCfg = new CliConfig { License = TestLicenses.Section(VecDisplayP, "2020-01-01", 1700000000, DeviceA) };
        T.Check(expiredCfg.Save() is null, "写已过期本地许可（tree）");
        (exit, output, _) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s1.ToString(), "--json", "--db", db]));
        T.Eq(3, exit, "tree 已过期旧 id exit 3");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Contains("激活码已过期（到期日 2020-01-01）：试用档只能看最新快照（#",
                doc.RootElement.GetProperty("message").GetString(), "tree 已过期 message");
        (exit, output, _) = Capture(() => TreeCommand.Run(["tree", "--snapshot", s2.ToString(), "--json", "--db", db]));
        T.Eq(0, exit, "tree 已过期最新快照允许");

        ResetLocalConfig();
    }

    /// <summary>
    /// 路径缺少分隔符（`C:Users` / `C:` —— 常见于 bash 把 `\U` 吃掉）：tree / why / pending apply 共用同一判定与文案；
    /// 不自动猜补；其它非盘符路径（相对 / UNC）保持旧文案；合法路径（C:\Users / c:/users / 'C:\Users' / C:\）不回归。
    /// </summary>
    private static void TestPathMissingSeparator()
    {
        var expectUsers = "路径缺少分隔符：C:Users（应为 C:\\Users；bash 里请加单引号 'C:\\Users' 或用正斜杠 C:/Users）";
        var expectRoot = "路径缺少分隔符：C:（应为 C:\\；bash 里请加单引号 'C:\\' 或用正斜杠 C:/）";

        var treeDb = BuildTreeDb(out var s1, out _, out _, out _);
        ResetLocalConfig();
        WriteActiveLicense();

        // ---- tree：C:Users / C: 新文案（found:false + error）；路径不自动补分隔符 ----
        var (exit, output, err) = Capture(() => TreeCommand.Run(
            ["tree", "--snapshot", s1.ToString(), "--json", "C:Users", "C:", "--db", treeDb]));
        T.Eq(0, exit, "tree C:Users/C: found:false exit 0");
        T.Eq("", err, "tree C:Users/C: 无 stderr");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var items = doc.RootElement.GetProperty("items");
            T.Eq(2, items.GetArrayLength(), "tree C:Users/C: items 2 项");
            T.Check(!items[0].GetProperty("found").GetBoolean(), "tree C:Users found=false");
            T.Eq("C:Users", items[0].GetProperty("path").GetString(), "tree C:Users path 原样（不自动补 \\）");
            T.Eq(expectUsers, items[0].GetProperty("error").GetString(), "tree C:Users 新文案");
            T.Check(!items[1].GetProperty("found").GetBoolean(), "tree C: found=false");
            T.Eq("C:", items[1].GetProperty("path").GetString(), "tree C: path 原样");
            T.Eq(expectRoot, items[1].GetProperty("error").GetString(), "tree C: 新文案");
            T.Check(!items[0].TryGetProperty("children", out _), "tree C:Users 不带 children");
            T.Check(items[0].GetProperty("found").ValueKind == JsonValueKind.False
                    && items[0].GetProperty("error").GetString()!.Contains("单引号", StringComparison.Ordinal),
                "tree 新文案含单引号提示");
        }
        // 其它非盘符路径保持旧文案
        (exit, output, _) = Capture(() => TreeCommand.Run(
            ["tree", "--snapshot", s1.ToString(), "--json", "relative\\dir", "--db", treeDb]));
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Eq("只认盘符路径（C:\\…），UNC / 相对路径查不了",
                doc.RootElement.GetProperty("items")[0].GetProperty("error").GetString(), "tree 相对路径保持旧文案");
        }
        // 文本 found:false 行 = {path}: {error}（不再套「找不到（…）」）
        (exit, output, _) = Capture(() => TreeCommand.Run(
            ["tree", "--snapshot", s1.ToString(), "C:Users", "C:\\Nope", "--db", treeDb]));
        T.Eq(0, exit, "tree C:Users 文本 exit 0");
        T.Contains($"C:Users: {expectUsers}", output, "tree 文本 C:Users 行 = path: error");
        T.Contains($"C:\\Nope: 不在快照 #{s1}（根 C:\\）里", output, "tree 文本不在快照行 = path: error");
        T.NotContains("找不到（", output, "tree 文本 found:false 不再套 找不到（");
        // 合法路径不回归：C:\Users / c:/users / 'C:\Users' / C:/Users/ 都找到 Users，children 3；C:\ 顶层 24
        foreach (var raw in new[] { "C:\\Users", "c:/users", "'C:\\Users'", "C:/Users/" })
        {
            (exit, output, _) = Capture(() => TreeCommand.Run(
                ["tree", "--snapshot", s1.ToString(), "--json", raw, "--db", treeDb]));
            T.Eq(0, exit, $"tree 合法路径 {raw} exit 0");
            using (var doc = JsonDocument.Parse(output.Trim()))
            {
                var it = doc.RootElement.GetProperty("items")[0];
                T.Check(it.GetProperty("found").GetBoolean(), $"tree 合法路径 {raw} found=true");
                T.Eq(PathFold.Fold(WhyCommand.CleanPath(raw)), it.GetProperty("path").GetString(), $"tree 合法路径 {raw} 规范化 path");
                T.Eq(3, it.GetProperty("totalChildren").GetInt32(), $"tree 合法路径 {raw} children 3");
            }
        }
        (exit, output, _) = Capture(() => TreeCommand.Run(
            ["tree", "--snapshot", s1.ToString(), "--json", "C:\\", "--db", treeDb]));
        T.Eq(0, exit, "tree C:\\ exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var it = doc.RootElement.GetProperty("items")[0];
            T.Check(it.GetProperty("found").GetBoolean(), "tree C:\\ 卷根 found=true");
            T.Eq(24, it.GetProperty("totalChildren").GetInt32(), "tree C:\\ 顶层 24");
        }

        // ---- why：--json valid:false + 新文案；文本打同一句；合法路径不回归 ----
        var whyDb = BuildWhyDb();
        (exit, output, err) = Capture(() => WhyCommand.Run(["why", "C:Users", "C:", "--json", "--db", whyDb]));
        T.Eq(0, exit, "why C:Users/C: --json exit 0");
        T.Eq("", err, "why C:Users/C: --json 无 stderr");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var items = doc.RootElement.GetProperty("items");
            T.Eq(2, items.GetArrayLength(), "why C:Users/C: 2 项");
            T.Check(!items[0].GetProperty("valid").GetBoolean(), "why C:Users valid=false");
            T.Eq("C:Users", items[0].GetProperty("path").GetString(), "why C:Users path");
            T.Eq(expectUsers, items[0].GetProperty("error").GetString(), "why C:Users 新文案");
            T.Check(!items[0].TryGetProperty("dir", out _) && !items[0].TryGetProperty("pending", out _),
                "why C:Users 不带 dir/pending");
            T.Check(!items[1].GetProperty("valid").GetBoolean(), "why C: valid=false");
            T.Eq("C:", items[1].GetProperty("path").GetString(), "why C: path");
            T.Eq(expectRoot, items[1].GetProperty("error").GetString(), "why C: 新文案");
        }
        // 其它非盘符路径保持旧文案
        (exit, output, _) = Capture(() => WhyCommand.Run(["why", "relative\\dir", "--json", "--db", whyDb]));
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Eq("只认盘符路径（C:\\…），UNC / 相对路径查不了",
                doc.RootElement.GetProperty("items")[0].GetProperty("error").GetString(), "why 相对路径保持旧文案");
        }
        (exit, output, _) = Capture(() => WhyCommand.Run(["why", "C:Users", "--db", whyDb]));
        T.Eq(0, exit, "why C:Users 文本 exit 0");
        T.Contains(expectUsers, output, "why 文本 C:Users 打同一句新文案");
        T.NotContains("只认盘符路径", output, "why 文本 C:Users 不再报只认盘符路径");
        T.NotContains("卷       C", output, "why 文本 C:Users 不继续打快照/归属");
        foreach (var raw in new[] { "C:\\Data\\App1", "c:/data/app1" })
        {
            (exit, output, _) = Capture(() => WhyCommand.Run(["why", raw, "--json", "--db", whyDb]));
            using (var doc = JsonDocument.Parse(output.Trim()))
            {
                var it = doc.RootElement.GetProperty("items")[0];
                T.Check(it.GetProperty("valid").GetBoolean(), $"why 合法路径 {raw} valid=true");
                T.Check(it.GetProperty("dir").GetProperty("found").GetBoolean(), $"why 合法路径 {raw} dir.found=true");
            }
        }

        // ---- pending apply：C:Data\App1 / C: 仍 BAD_PATH，message 用新文案；相对路径旧文案；合法路径不回归 ----
        var applyDb = BuildApplyDb();
        var expectData = "路径缺少分隔符：C:Data\\App1（应为 C:\\Data\\App1；bash 里请加单引号 'C:\\Data\\App1' 或用正斜杠 C:/Data/App1）";
        var input = WriteInput("apply-missing-sep",
            """[{"path":"C:Data\\App1","form":"wide"},{"path":"C:","form":"wide"},{"path":"relative\\dir","form":"wide"}]""");
        (exit, output, err) = Capture(() => PendingApplyCommand.Run(
            ["pending", "apply", "--from", input, "--json", "--db", applyDb]));
        T.Eq(2, exit, "pending apply C:Data\\App1 BAD_PATH exit 2");
        T.Eq("", err, "pending apply BAD_PATH --json 无 stderr");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var rootEl = doc.RootElement;
            T.Check(!rootEl.GetProperty("ok").GetBoolean(), "pending apply BAD_PATH ok=false");
            var errs = rootEl.GetProperty("errors");
            T.Eq(3, errs.GetArrayLength(), "pending apply 3 条 BAD_PATH");
            T.Eq("BAD_PATH", errs[0].GetProperty("code").GetString(), "C:Data\\App1 code=BAD_PATH");
            T.Eq(0, errs[0].GetProperty("index").GetInt32(), "C:Data\\App1 index=0");
            T.Eq("C:Data\\App1", errs[0].GetProperty("path").GetString(), "C:Data\\App1 path");
            T.Eq(expectData, errs[0].GetProperty("message").GetString(), "C:Data\\App1 BAD_PATH 新文案");
            T.Eq("BAD_PATH", errs[1].GetProperty("code").GetString(), "C: code=BAD_PATH");
            T.Eq(expectRoot, errs[1].GetProperty("message").GetString(), "C: BAD_PATH 新文案");
            T.Eq("BAD_PATH", errs[2].GetProperty("code").GetString(), "relative code=BAD_PATH");
            T.Eq("只认盘符路径（C:\\…），UNC / 相对路径查不了", errs[2].GetProperty("message").GetString(),
                "relative 保持旧文案");
        }
        // 文本模式 stderr 同一句
        (exit, output, err) = Capture(() => PendingApplyCommand.Run(
            ["pending", "apply", "--from", input, "--db", applyDb]));
        T.Eq(2, exit, "pending apply BAD_PATH 文本 exit 2");
        T.Eq("", output, "pending apply BAD_PATH 文本 stdout 空");
        T.Contains(expectData, err, "pending apply 文本 stderr 新文案");
        // 合法路径不回归：C:\Data\Big1（退出码 0；正斜杠 C:/Data/Big1 同样接受）
        var okInput = WriteInput("apply-ok-path",
            """[{"path":"C:\\Data\\Big1","form":"wide","note":"sep-ok"}]""");
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(
            ["pending", "apply", "--from", okInput, "--json", "--db", applyDb]));
        T.Eq(0, exit, "pending apply 合法路径不回归 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            T.Check(doc.RootElement.GetProperty("ok").GetBoolean(), "pending apply 合法路径 ok=true");
            T.Eq("C:\\Data\\Big1", doc.RootElement.GetProperty("items")[0].GetProperty("path").GetString(),
                "pending apply 合法路径 path");
        }
        var slashInput = WriteInput("apply-slash-path",
            """[{"path":"C:/Data/Big1","form":"wide","note":"sep-slash"}]""");
        (exit, output, _) = Capture(() => PendingApplyCommand.Run(
            ["pending", "apply", "--from", slashInput, "--json", "--db", applyDb]));
        T.Eq(0, exit, "pending apply 正斜杠合法路径 exit 0");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Check(doc.RootElement.GetProperty("ok").GetBoolean(), "pending apply 正斜杠合法路径 ok=true");

        ResetLocalConfig();
    }

    private static async Task<(AutoCheckOutcome Outcome, string Err)> RunAutoAsync(
        CliConfig cfg,
        string today,
        long now,
        Func<string, string, CancellationToken, Task<(string? Json, ApiFailure? Error)>> fetch,
        string[]? args = null,
        Func<(string? DeviceId, string? Error)>? resolveDevice = null)
    {
        var oldErr = Console.Error;
        var sw = new StringWriter();
        Console.SetError(sw);
        try
        {
            var outcome = await AutoCheck.RunAsync(
                args ?? ["snapshots"], cfg, today, now, fetch, resolveDevice ?? (() => (DeviceA, null)));
            return (outcome, sw.ToString());
        }
        finally
        {
            Console.SetError(oldErr);
        }
    }

    /// <summary>
    /// 冷启动 AI 可用性：查询输出的 ~ 路径能喂回 why；view --json 的 tree 只出顶层（旧省略参数已删，传了按未知参数忽略）；
    /// snapshots --json 给每卷最新 id；pending --json 给合法类别清单；overview --vol 取该卷最新；
    /// reclassify 缺省 --db 走数据根库（rules update / pending apply 的提示命令才能直接跑）。
    /// </summary>
    private static void TestAgentErgonomics()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        ResetLocalConfig();
        WriteActiveLicense();

        // 1) why 接受折叠后的 ~ 路径（pending/growth/view 输出里的 ~ 能直接传入）
        var whyDb = BuildQueryDb(out var latest, out _);
        var (exit, output, err) = Capture(() => WhyCommand.Run(["why", "~\\GrowHome", "--json", "--db", whyDb]));
        T.Eq(0, exit, "why ~ 路径退出码");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var it = doc.RootElement.GetProperty("items")[0];
            T.Check(it.GetProperty("valid").GetBoolean(), "why ~ 有效");
            T.Eq(home + "\\GrowHome", it.GetProperty("path").GetString(), "why ~ 展开为主目录");
            T.Check(it.GetProperty("dir").GetProperty("found").GetBoolean(), "why ~ 找到目录");
        }

        // 2) view --json：tree[] 只出卷根直接子目录；--no-tree 已删（视为未知参数忽略，tree 照常输出）
        (exit, output, err) = Capture(() => Panz.Cli.Program.View(["--json", "--no-tree", "--db", whyDb]));
        T.Eq(0, exit, "view 传已删参数 --no-tree 视为未知参数忽略 exit 0");
        T.Eq("", err, "view --no-tree 无 stderr");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var root = doc.RootElement;
            T.Check(root.TryGetProperty("apps", out _) && root.TryGetProperty("buckets", out _)
                    && root.TryGetProperty("cats", out _) && root.TryGetProperty("totalAlloc", out _),
                "view --json 保留 apps/buckets/cats/totalAlloc");
            T.Check(root.TryGetProperty("tree", out var treeEl) && treeEl.ValueKind == JsonValueKind.Array,
                "view --no-tree 不再省略 tree（未知参数忽略，tree 照常顶层）");
        }
        (exit, output, _) = Capture(() => Panz.Cli.Program.View(["--json", "--db", whyDb]));
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var treeEl = doc.RootElement.GetProperty("tree");
            T.Eq(5, treeEl.GetArrayLength(), "view --json 最新快照 tree 只有顶层 5 条（不是整棵树）");
            T.Check(treeEl.EnumerateArray().All(n => n.GetProperty("parent").GetString() == "C:\\"),
                "view --json tree 行 parent 全是卷根（只有顶层）");
            T.Eq(PathFold.Fold(home + "\\GrowHome"), treeEl[1].GetProperty("path").GetString(), "view --json tree 行路径折叠 ~");
            T.Eq(9 * 1024 * 1024L, treeEl[0].GetProperty("alloc").GetInt64(), "view --json tree 按 alloc 倒序");
        }

        // 3) snapshots --json volumes[]：每卷最新 done 快照，不受 --limit 影响
        (exit, output, _) = Capture(() => QueryCommands.Snapshots(["--json", "--limit", "1", "--db", whyDb]));
        T.Eq(0, exit, "snapshots volumes 退出码");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var vols = doc.RootElement.GetProperty("volumes");
            T.Eq(1, vols.GetArrayLength(), "snapshots volumes 1 个卷");
            T.Eq(latest, vols[0].GetProperty("latestId").GetInt64(), "volumes[0].latestId=最新");
            T.Eq(2, vols[0].GetProperty("count").GetInt32(), "volumes[0].count=2（不受 limit=1 影响）");
        }

        // 4) pending --json categories[]：合法类别清单（form=app 的 cat 必须在这里）
        var applyDb = BuildApplyDb();
        (exit, output, _) = Capture(() => QueryCommands.Pending(["--json", "--db", applyDb]));
        T.Eq(0, exit, "pending categories 退出码");
        using (var doc = JsonDocument.Parse(output.Trim()))
        {
            var cats = doc.RootElement.GetProperty("categories").EnumerateArray().Select(e => e.GetString()).ToList();
            T.Check(cats.Contains("开发") && cats.Contains("工具"), "pending categories 含 开发/工具");
        }

        // 5) overview --vol：取该卷最新；无快照 / 非法卷 / 与 --snapshot 同用均 exit 2
        (exit, output, _) = Capture(() => QueryCommands.Overview(["--json", "--vol", "C", "--db", whyDb]));
        T.Eq(0, exit, "overview --vol C 退出码");
        using (var doc = JsonDocument.Parse(output.Trim()))
            T.Eq(latest, doc.RootElement.GetProperty("snapshot").GetProperty("id").GetInt64(), "overview --vol C 取 C 卷最新");
        (exit, _, err) = Capture(() => QueryCommands.Overview(["--json", "--vol", "D", "--db", whyDb]));
        T.Eq(2, exit, "overview --vol 无 done 快照 exit 2");
        T.Contains("没有 done 快照", err, "overview --vol 无快照提示");
        (exit, _, err) = Capture(() => QueryCommands.Overview(["--json", "--vol", "C", "--snapshot", latest.ToString(), "--db", whyDb]));
        T.Eq(2, exit, "overview --vol 与 --snapshot 互斥");
        T.Contains("不能同用", err, "overview 互斥提示");
        (exit, _, err) = Capture(() => QueryCommands.Overview(["--json", "--vol", "CD", "--db", whyDb]));
        T.Eq(2, exit, "overview --vol 非法盘符 exit 2");
        T.Contains("只接受盘符字母", err, "overview 非法盘符提示");

        // 6) reclassify 缺省 --db 走数据根库（提示命令「reclassify --vol C --all」不用再带 --db）
        try
        {
            const long mb = 1024 * 1024;
            Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.Db)!);
            using (var seed = Store.Open(AppPaths.Db))
            {
                var sid = seed.BeginSnapshot("C:////", "normal", "ntfs", 4, "rev", "{}", DateTimeOffset.Parse("2026-12-18T00:00:00Z"));
                var root = seed.GetOrCreateDir("C:////", null, 0);
                var dir = seed.GetOrCreateDir("C:////Data", root, 1);
                seed.InsertMetrics([
                    new MetricRow(SnapshotId: sid, DirId: root, Alloc: 5 * mb, Link: 0, SelfAlloc: 0, FileCount: 0, CloudCount: 0, Delta: 0),
                    new MetricRow(SnapshotId: sid, DirId: dir, Alloc: 5 * mb, Link: 0, SelfAlloc: 5 * mb, FileCount: 1, CloudCount: 0, Delta: 0),
                ]);
                seed.FinishSnapshot(sid, "done", 1);
            }
            (exit, output, err) = Capture(() => Panz.Cli.Program.ReclassifyCmd(["--vol", "C", "--all", "--force", "--no-fingerprint"]));
            T.Eq(0, exit, "reclassify 缺省 --db 退出码");
            T.Contains("快照   =", output, "reclassify 缺省库输出");
        }
        finally
        {
            ResetLocalConfig();
        }
    }

    private static async Task TestAutoCheckRules()
    {
        // 纯函数口径
        T.Check(AutoCheck.Due(0, 100), "从未检查过 → 该查");
        T.Check(!AutoCheck.Due(1000, 1000 + 3600), "1 小时内不重复查");
        T.Check(AutoCheck.Due(1000, 1000 + AutoCheck.TtlSeconds), "满 24 小时再查");
        T.Check(AutoCheck.FormatHint("1", "1") is null, "清单 version 与 appliedVersion 相同：不提示");
        T.Eq("提示：规则库有新版本 2，说「更新规则库」或运行 panzcli rules update 更新。",
            AutoCheck.FormatHint("1", "2"), "清单 version 不同：单行提示格式");
        T.Check(AutoCheck.FormatHint(null, "2") is not null, "没记录过 appliedVersion → 有清单就提示一次");
        T.Check(AutoCheck.FormatHint("1", " 1 ") is null, "版本比较去空白");
        T.Check(AutoCheck.FormatHint("1", "") is null, "清单 version 为空不提示");

        // 跳过口径：无参数 / --version|--help / 首子命令 activate|deactivate|refresh|rules；
        // --json / --out 不再整体跳过（照发一次带设备头的请求，只是静默）
        T.Check(AutoCheck.ShouldSkip([]), "无参数跳过自动检查");
        T.Check(AutoCheck.ShouldSkip(["--version"]), "--version 跳过自动检查");
        T.Check(AutoCheck.ShouldSkip(["-v"]), "-v 跳过自动检查");
        T.Check(AutoCheck.ShouldSkip(["--help"]), "--help 跳过自动检查");
        T.Check(AutoCheck.ShouldSkip(["-h"]), "-h 跳过自动检查");
        T.Check(AutoCheck.ShouldSkip(["activate", VecDisplayP]), "activate 跳过自动检查");
        T.Check(AutoCheck.ShouldSkip(["deactivate"]), "deactivate 跳过自动检查");
        T.Check(AutoCheck.ShouldSkip(["refresh"]), "refresh 跳过自动检查（许可命令自己联网 / 不自动查规则库）");
        T.Check(AutoCheck.ShouldSkip(["refresh", "--json"]), "refresh --json 跳过自动检查");
        T.Check(AutoCheck.ShouldSkip(["rules", "status"]), "rules 子命令跳过自动检查");
        T.Check(AutoCheck.ShouldSkip(["snapshots", "--version"]), "参数里带 --version 也跳过");
        T.Check(!AutoCheck.ShouldSkip(["snapshots"]), "普通命令走自动检查");
        T.Check(!AutoCheck.ShouldSkip(["--json"]), "--json 不再整体跳过自动检查");
        T.Check(!AutoCheck.ShouldSkip(["snapshots", "--json"]), "带 --json 的命令照跑自动检查（静默）");
        T.Check(!AutoCheck.ShouldSkip(["snapshots", "--out", "x.json"]), "带 --out 的命令照跑自动检查（静默）");
        T.Check(AutoCheck.HasMachineOutput(["--json"]), "--json 算机器输出模式");
        T.Check(AutoCheck.HasMachineOutput(["snapshots", "--out", "x.json"]), "--out 算机器输出模式");
        T.Check(!AutoCheck.HasMachineOutput(["snapshots"]), "普通文本模式不算机器输出");

        var manifestV1 = ManifestJson("0.1.0",
            ("fingerprints.json", "https://panz.winshir.com/rules/2026-12-17/fingerprints.json", new string('a', 64)));
        var manifestV2 = manifestV1.Replace("\"version\":\"1\"", "\"version\":\"2\"");
        var manifestEvilUrl = ManifestJson("0.1.0",
            ("fingerprints.json", "https://evil.example/rules/2026-12-17/fingerprints.json", new string('a', 64)));
        const string today = "20261215";   // P 码许可 2027-12-16 有效且规则权益未过期
        const long now = 2000000000;

        // 未激活：不发请求、不打印、不动 check.at
        {
            var cfg = new CliConfig { CheckedAt = 0 };
            var calls = 0;
            var (o, err) = await RunAutoAsync(cfg, today, now, (_, _, _) =>
            {
                calls++;
                return Task.FromResult<(string?, ApiFailure?)>((manifestV2, null));
            });
            T.Check(calls == 0 && !o.Requested && o.Hint is null && err.Length == 0, "未激活：不发请求不打印");
            T.Eq(0L, cfg.CheckedAt, "未激活：不写 check.at");
        }

        // 到期日当天仍算有效（today > 到期日 才过期）：TTL 到期时照常带码 + 设备头发请求
        {
            var cfg = CfgFor("2026-12-16", VecDisplayR);
            cfg.CheckedAt = 0;
            cfg.RulesAppliedVersion = "1";
            var calls = 0;
            string? seenCode = null, seenDevice = null;
            var (o, err) = await RunAutoAsync(cfg, "20261216", now, (code, device, _) =>
            {
                calls++;
                seenCode = code;
                seenDevice = device;
                return Task.FromResult<(string?, ApiFailure?)>((manifestV1, null));
            });
            T.Eq(VecDisplayR, seenCode, "到期日当天自动检查带本地码");
            T.Eq(DeviceA, seenDevice, "到期日当天自动检查带设备标识");
            T.Check(calls == 1 && o.Requested && o.Hint is null && err.Length == 0, "到期日当天仍发自动检查请求（同版本静默）");
            T.Eq(now, cfg.CheckedAt, "到期日当天照常记 check.at");
        }

        // 到期次日（已过期）：不发请求、不打印、不动 check.at、不清本地许可
        {
            var cfg = CfgFor("2026-12-16", VecDisplayR);
            cfg.CheckedAt = 0;
            var calls = 0;
            var (o, err) = await RunAutoAsync(cfg, "20261217", now, (_, _, _) =>
            {
                calls++;
                return Task.FromResult<(string?, ApiFailure?)>((manifestV2, null));
            });
            T.Check(calls == 0 && !o.Requested && o.Hint is null && !o.Cleared && err.Length == 0, "已过期：不发请求不打印");
            T.Eq(0L, cfg.CheckedAt, "已过期：不写 check.at");
            T.Check(cfg.License is not null, "已过期：不清本地许可");
        }

        // 已过期 + --json / --out：同样不发请求、不写 check.at、不打印
        {
            var cfg = CfgFor("2026-12-16", VecDisplayR);
            cfg.CheckedAt = 0;
            var calls = 0;
            var (o, err) = await RunAutoAsync(cfg, "20261217", now, (_, _, _) =>
            {
                calls++;
                return Task.FromResult<(string?, ApiFailure?)>((manifestV2, null));
            }, ["snapshots", "--json"]);
            T.Check(calls == 0 && !o.Requested && o.Hint is null && err.Length == 0, "已过期 + --json：不发请求不打印");
            T.Eq(0L, cfg.CheckedAt, "已过期 + --json：不写 check.at");
            T.Check(cfg.License is not null, "已过期 + --json：不清本地许可");
        }

        // TTL 未到：不发请求
        {
            var cfg = CfgFor("2027-12-16");
            cfg.CheckedAt = now - 100;
            var calls = 0;
            var (o, err) = await RunAutoAsync(cfg, today, now, (_, _, _) =>
            {
                calls++;
                return Task.FromResult<(string?, ApiFailure?)>((manifestV2, null));
            });
            T.Check(calls == 0 && !o.Requested && err.Length == 0, "TTL 未到：不发请求不打印");
            T.Eq(now - 100, cfg.CheckedAt, "TTL 未到：不刷新 check.at");
        }

        // 拿不到设备标识：不发请求、不记 check.at、不清本地许可、不打印
        {
            var cfg = CfgFor("2027-12-16");
            cfg.CheckedAt = 0;
            var calls = 0;
            var (o, err) = await RunAutoAsync(cfg, today, now, (_, _, _) =>
            {
                calls++;
                return Task.FromResult<(string?, ApiFailure?)>((manifestV2, null));
            }, resolveDevice: () => (null, "读取 MachineGuid 失败：拒绝访问"));
            T.Check(calls == 0 && !o.Requested && !o.Cleared && o.Hint is null && err.Length == 0,
                "拿不到设备标识：不发请求不打印");
            T.Eq(0L, cfg.CheckedAt, "拿不到设备标识：不写 check.at");
            T.Check(cfg.License is not null, "拿不到设备标识：不误清本地许可");
        }

        // 满 TTL + 有效许可 + 未记录 appliedVersion：带码 + 设备头请求，提示一行，落 check.at
        {
            var cfg = CfgFor("2027-12-16");
            cfg.CheckedAt = 0;
            cfg.RulesAppliedVersion = null;
            string? seenCode = null, seenDevice = null;
            var (o, err) = await RunAutoAsync(cfg, today, now, (code, device, _) =>
            {
                seenCode = code;
                seenDevice = device;
                return Task.FromResult<(string?, ApiFailure?)>((manifestV1, null));
            });
            T.Eq(VecDisplayP, seenCode, "自动检查带本地格式化码请求规则清单");
            T.Eq(DeviceA, seenDevice, "自动检查带设备标识请求规则清单");
            T.Check(o.Requested && o.SavedCheckAt, "满 TTL 发起请求并记 check.at");
            T.Eq(now, cfg.CheckedAt, "请求前把 check.at 记为本次时间");
            T.Contains("规则库有新版本 1", err, "无记录版本 → 提示清单版本");
            T.Eq(1, err.Trim().Split('\n').Length, "提示只有一行");
            T.Eq(AutoCheck.FormatHint(null, "1"), err.Trim(), "stderr 就是那一行提示");
            T.Check(o.Hint is not null, "outcome 带提示");
        }

        // 清单 version 与 appliedVersion 相同：请求但不提示（一行都不打）
        {
            var cfg = CfgFor("2027-12-16");
            cfg.CheckedAt = 0;
            cfg.RulesAppliedVersion = "1";
            var calls = 0;
            var (o, err) = await RunAutoAsync(cfg, today, now, (_, _, _) =>
            {
                calls++;
                return Task.FromResult<(string?, ApiFailure?)>((manifestV1, null));
            });
            T.Check(calls == 1 && o.Requested && o.Hint is null && err.Length == 0, "清单版本相同：静默");
            T.Eq(now, cfg.CheckedAt, "相同版本也记 check.at");
        }

        // 清单 version 不同：提示一行
        {
            var cfg = CfgFor("2027-12-16");
            cfg.CheckedAt = 0;
            cfg.RulesAppliedVersion = "1";
            var (o, err) = await RunAutoAsync(cfg, today, now, (_, _, _) =>
                Task.FromResult<(string?, ApiFailure?)>((manifestV2, null)));
            T.Check(o.Hint is not null, "清单版本不同：有提示");
            T.Contains("规则库有新版本 2", err, "提示带新版本号");
        }

        // 失败 / 坏清单 / 外域包地址清单 / 抛异常 / 不清类错误码：静默，但 check.at 已记（失败也计 TTL），不清许可
        var failures = new (string Name, Func<string, string, CancellationToken, Task<(string? Json, ApiFailure? Error)>> Fetch)[]
        {
            ("接口错误 NETWORK", (_, _, _) => Task.FromResult<(string?, ApiFailure?)>((null, new ApiFailure("NETWORK", "连不上服务端", 0)))),
            ("限速 RATE_LIMITED", (_, _, _) => Task.FromResult<(string?, ApiFailure?)>((null, new ApiFailure("RATE_LIMITED", "请求太频繁", 429)))),
            ("服务端忙 SERVER_BUSY", (_, _, _) => Task.FromResult<(string?, ApiFailure?)>((null, new ApiFailure("SERVER_BUSY", "服务端开小差", 500)))),
            ("到期 LICENSE_EXPIRED", (_, _, _) => Task.FromResult<(string?, ApiFailure?)>((null, new ApiFailure("LICENSE_EXPIRED", "激活码已过期", 403)))),
            ("坏清单", (_, _, _) => Task.FromResult<(string?, ApiFailure?)>(("not json", null))),
            ("外域 files[].url 清单（同口径按坏清单静默）", (_, _, _) => Task.FromResult<(string?, ApiFailure?)>((manifestEvilUrl, null))),
            ("抛异常", (_, _, _) => throw new InvalidOperationException("boom")),
        };
        foreach (var (name, fetch) in failures)
        {
            var cfg = CfgFor("2027-12-16");
            cfg.CheckedAt = 0;
            cfg.RulesAppliedVersion = "1";
            var (o, err) = await RunAutoAsync(cfg, today, now, fetch);
            T.Check(o.Requested && o.SavedCheckAt && !o.Cleared && o.Hint is null && err.Length == 0, $"{name}：静默不打印");
            T.Eq(now, cfg.CheckedAt, $"{name}：失败也记 check.at");
            T.Check(cfg.License is not null, $"{name}：不清本地许可");
            T.Eq("1", cfg.RulesAppliedVersion, $"{name}：不动 appliedVersion");
        }

        // 失效类四码：普通文本模式清本地许可 + stderr 一行提示，check.at 已记、appliedVersion 不动
        foreach (var code in new[] { "LICENSE_DEVICE_MISMATCH", "LICENSE_NOT_ACTIVATED", "LICENSE_DEACTIVATED", "LICENSE_INVALID" })
        {
            var cfg = CfgFor("2027-12-16");
            cfg.CheckedAt = 0;
            cfg.RulesAppliedVersion = "2";
            var serverMessage = "服务端消息-" + code;
            var (o, err) = await RunAutoAsync(cfg, today, now, (_, _, _) =>
                Task.FromResult<(string?, ApiFailure?)>((null, new ApiFailure(code, serverMessage, 403))));
            T.Check(o.Requested && o.Cleared && cfg.License is null, $"{code}：自动检查清本地许可");
            T.Eq($"提示：激活状态已失效（{serverMessage}），本机许可已清除，请重新激活。", err.Trim(),
                $"{code}：文本模式一行清除提示");
            T.Eq(1, err.Trim().Split('\n').Length, $"{code}：清除提示只有一行");
            T.Eq(now, cfg.CheckedAt, $"{code}：仍记 check.at");
            T.Eq("2", cfg.RulesAppliedVersion, $"{code}：不清 rules.appliedVersion");
        }

        // 失效类错误 + --json / --out：照跑（发一次请求）、静默清本地许可、不打印任何提示
        string[][] machineArgs = [["snapshots", "--json"], ["snapshots", "--out", "out.json"]];
        foreach (var args in machineArgs)
        {
            var cfg = CfgFor("2027-12-16");
            cfg.CheckedAt = 0;
            var (o, err) = await RunAutoAsync(cfg, today, now, (_, _, _) =>
                Task.FromResult<(string?, ApiFailure?)>((null, new ApiFailure("LICENSE_DEVICE_MISMATCH", "激活码在另一台设备上激活", 403))), args);
            T.Check(o.Requested && o.Cleared && cfg.License is null, $"{args[1]}：静默清本地许可");
            T.Eq("", err, $"{args[1]}：不打印清除提示");
            T.Check(o.Hint is null, $"{args[1]}：无提示");
        }

        // --json / --out 有新版本：照发请求但不打印（只有普通文本模式才提示）
        foreach (var args in machineArgs)
        {
            var cfg = CfgFor("2027-12-16");
            cfg.CheckedAt = 0;
            cfg.RulesAppliedVersion = "1";
            var calls = 0;
            var (o, err) = await RunAutoAsync(cfg, today, now, (_, _, _) =>
            {
                calls++;
                return Task.FromResult<(string?, ApiFailure?)>((manifestV2, null));
            }, args);
            T.Check(calls == 1 && o.Requested && o.SavedCheckAt && o.Hint is null && err.Length == 0,
                $"{args[1]} 有新版本：请求但不打印");
            T.Eq(now, cfg.CheckedAt, $"{args[1]} 有新版本：记 check.at");
            T.Check(cfg.License is not null, $"{args[1]} 有新版本：不清本地许可");
        }

        // 跳过类：rules / activate 子命令与 --version 不请求、不记 check.at
        string[][] skippedArgs = [["rules", "update"], ["activate", VecDisplayP], ["deactivate"], ["--version"]];
        foreach (var args in skippedArgs)
        {
            var cfg = CfgFor("2027-12-16");
            cfg.CheckedAt = 0;
            var calls = 0;
            var (o, _) = await RunAutoAsync(cfg, today, now, (_, _, _) =>
            {
                calls++;
                return Task.FromResult<(string?, ApiFailure?)>((manifestV2, null));
            }, args);
            T.Check(calls == 0 && !o.Requested, $"{args[0]} 跳过自动检查");
            T.Eq(0L, cfg.CheckedAt, $"{args[0]} 跳过时不写 check.at");
        }

        // LICENSE 落盘：appliedVersion 与 check.at 往返（自动检查读的就是这份文件）
        {
            var path = Path.Combine(_tempRoot, "autocheck-LICENSE");
            var cfg = CfgFor("2027-12-16");
            cfg.CheckedAt = now;
            cfg.RulesAppliedVersion = "2";
            T.Check(cfg.Save(path) is null, "保存含 check.at / appliedVersion 的配置");
            var loaded = CliConfig.Load(path);
            T.Eq("2", loaded.RulesAppliedVersion, "appliedVersion 读回");
            T.Eq(now, loaded.CheckedAt, "check.at 读回");
        }
    }

    private static async Task TestPromptViewCli()
    {
        var missingDb = Path.Combine(_tempRoot, "prompt-view-missing.db");
        var overrideSummary = Path.Combine(_tempRoot, "summary_prompt.md");
        var overrideReview = Path.Combine(_tempRoot, "review_prompt.md");
        File.WriteAllText(overrideSummary, "OVERRIDDEN SUMMARY\n", new UTF8Encoding(false));
        File.WriteAllText(overrideReview, "OVERRIDDEN REVIEW\n", new UTF8Encoding(false));

        // summary：只打内置正文（逐字一致），不读数据根覆盖文件、不改它、不建 native 等文件
        var (exit, output, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
            ["prompt", "view", "summary", "--data-dir", _tempRoot]));
        T.Eq(0, exit, "prompt view summary exit 0");
        T.Eq(string.Empty, err, "prompt view summary 无 stderr");
        T.Eq(Panz.Core.Llm.SummaryPrompt.Builtin, output, "prompt view summary 等于内置正文");
        T.NotContains("OVERRIDDEN", output, "prompt view summary 不读数据根覆盖文件");
        T.Eq("OVERRIDDEN SUMMARY\n", File.ReadAllText(overrideSummary), "prompt view 不动 summary_prompt.md");
        T.Check(!Directory.Exists(Path.Combine(_tempRoot, "native")), "prompt view 不解内嵌 SQLite、不改数据根");

        // review：内置系统提示词（无占位符 / 不写死额度 / 无收尾轮）+ 大类来源行 + 分隔行 + 类别清单
        (exit, output, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
            ["prompt", "view", "review", "--data-dir", _tempRoot, "--db", missingDb]));
        T.Eq(0, exit, "prompt view review exit 0");
        T.Eq(string.Empty, err, "prompt view review 无 stderr");
        T.Contains("本轮取证次数", output, "prompt view review 输出提示词正文");
        T.Contains("最后一轮", output, "prompt view review 提示词说明最后一轮");
        T.Contains("以每轮开头那条消息为准", output, "prompt view review 数字以轮次消息为准");
        T.NotContains("最多 " + Panz.Core.Llm.ReviewTools.MaxCallsPerRound + " 次", output,
            "prompt view review 不写死每轮额度");
        T.NotContains("最多 " + Panz.Core.Llm.ReviewTools.MaxEvidenceCalls + " 次", output,
            "prompt view review 不写死总额度");
        T.NotContains("这一轮最多", output, "prompt view review 不含旧的写死额度句");
        T.NotContains("%ROUND%", output, "prompt view review 不含 %ROUND%");
        T.NotContains("%TOTAL%", output, "prompt view review 不含 %TOTAL%");
        T.NotContains("收尾轮", output, "prompt view review 不含收尾轮");
        T.NotContains("OVERRIDDEN", output, "prompt view review 不读数据根覆盖文件");
        T.Contains("（大类 15 个，来自种子表（库不存在：", output, "prompt view review 大类来源回落种子表");
        T.Contains("—— 用户消息末尾附带的类别清单 ——", output, "prompt view review 带类别清单分隔行");
        T.Contains("系统组件 / 数据仓", output, "prompt view review 带类别清单");
        T.NotContains("（内置，", output, "prompt view review 不再打（内置，N 字）头");
        T.Eq("OVERRIDDEN REVIEW\n", File.ReadAllText(overrideReview),
            "prompt view 不动 review_prompt.md");

        // 缺省 / all：先 summary 再 review，两份都在
        (exit, output, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
            ["prompt", "view", "all", "--data-dir", _tempRoot, "--db", missingDb]));
        T.Eq(0, exit, "prompt view all exit 0");
        T.Check(output.StartsWith(Panz.Core.Llm.SummaryPrompt.Builtin, StringComparison.Ordinal),
            "prompt view all 先打 summary");
        T.Contains("—— 用户消息末尾附带的类别清单 ——", output, "prompt view all 含 review 段");

        // 不认识的提示词：stderr 提示可选名、exit 2
        (exit, output, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
            ["prompt", "view", "bogus", "--data-dir", _tempRoot]));
        T.Eq(2, exit, "prompt view bogus exit 2");
        T.Eq(string.Empty, output, "prompt view bogus 不输出 stdout");
        T.Contains("可选 summary / review", err, "prompt view bogus 提示可选名");

        // prompt 无子命令：stderr usage、exit 1（现状不变）
        (exit, output, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
            ["prompt", "--data-dir", _tempRoot]));
        T.Eq(1, exit, "prompt 无子命令 exit 1");
        T.Eq(string.Empty, output, "prompt 无子命令 stdout 空");
        T.Contains("usage: panzcli prompt view [summary|review|all]", err, "prompt 无子命令 stderr usage");

        // prompt -h / --help：纯帮助 stdout、exit 0、无 stderr（2026-12-25 help 体系）
        foreach (var flag in new[] { "-h", "--help" })
        {
            (exit, output, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
                ["prompt", flag, "--data-dir", _tempRoot]));
            T.Eq(0, exit, $"prompt {flag} exit 0");
            T.Eq(string.Empty, err, $"prompt {flag} 无 stderr");
            T.Contains("panzcli prompt - ", output, $"prompt {flag} 打命令 help");
            T.Contains("子命令", output, $"prompt {flag} 列出子命令");
        }

        // prompt dump 已删除：stderr 报不认识、exit 非 0
        (exit, _, err) = await CaptureAsync(() => Panz.Cli.Program.Main(
            ["prompt", "dump", "--data-dir", _tempRoot]));
        T.Check(exit != 0, "prompt dump 不再是合法命令");
        T.Contains("unknown command: prompt dump", err, "prompt dump 报不认识");

        // usage 同步：只列 prompt view 与 review spec/call/selftest/llm
        var usage = new StringWriter();
        var oldOut = Console.Out;
        Console.SetOut(usage);
        try { Panz.Cli.Program.PrintUsage(); }
        finally { Console.SetOut(oldOut); }
        var text = usage.ToString();
        T.Contains("prompt view [summary|review|all]", text, "usage 列 prompt view");
        T.Contains("review <spec|call|selftest|llm>", text, "usage 列 review 子命令");
        T.NotContains("prompt dump", text, "usage 不含 prompt dump");
        T.NotContains("review prompt", text, "usage 不含 review prompt");
        T.NotContains("review spec | prompt", text, "usage 不含 review prompt 分支");

        File.Delete(overrideSummary);
        File.Delete(overrideReview);
    }

    private static async Task TestReviewSpecAndRuntimeCategories()
    {
        var missingDb = Path.Combine(_tempRoot, "review-spec-missing.db");
        var customDb = Path.Combine(_tempRoot, "review-spec-custom.db");
        using (var seed = Store.Open(customDb))
            seed.EnsureAppMapCategories(["测试类A", "测试类B"]);

        // 缺库（回落种子表）与自定义类别库：stdout 的工具 JSON 必须逐字节相同（不依赖库类别表）。
        // 走真实 panzcli 进程：Main 会解压内嵌 SQLite，测试进程本身没有那份嵌入资源。
        var (exit1, stdout1, stderr1) = await RunPanzCli(
            ["review", "spec", "--data-dir", _tempRoot, "--db", missingDb]);
        T.Eq(0, exit1, "review spec 缺库 exit 0");
        T.Contains("种子表（库不存在：", stderr1, "review spec 类别来源行如实反映（缺库）");

        var (exit2, stdout2, stderr2) = await RunPanzCli(
            ["review", "spec", "--data-dir", _tempRoot, "--db", customDb]);
        T.Eq(0, exit2, "review spec 自定义类别库 exit 0");
        T.Contains("大类 2 个", stderr2, "review spec 类别来源行如实反映（自定义库）");
        T.Contains(customDb, stderr2, "review spec 来源行带库路径");
        T.Eq(stdout1, stdout2, "review spec 不同类别库 stdout 逐字节一致");

        T.NotContains("%CAT_ENUM%", stdout1, "review spec 不含 %CAT_ENUM%");
        T.Contains("\"cat\":{\"type\":\"string\"", stdout1, "decide.cat 是普通 string");
        using (var doc = JsonDocument.Parse(stdout1))
        {
            var functions = doc.RootElement.EnumerateArray().ToList();
            T.Eq(8, functions.Count, "tools 固定 8 个");
            T.Check(!functions.Any(f => f.GetProperty("function").GetProperty("name").GetString() == "undecided"),
                "tools 不含 undecided");
            var decide = functions.FirstOrDefault(f =>
                f.GetProperty("function").GetProperty("name").GetString() == "decide");
            T.Check(decide.ValueKind == JsonValueKind.Object, "tools 含 decide");
            var cat = decide.GetProperty("function").GetProperty("parameters")
                .GetProperty("properties").GetProperty("cat");
            T.Eq("string", cat.GetProperty("type").GetString(), "decide.cat.type=string");
            T.Check(!cat.TryGetProperty("enum", out _), "decide.cat 无 enum");
        }

        // 运行时类别校验：临时库类别表被换成「测试类A / 测试类B」，
        // 运行时表里的新类别被接受，种子表里已删掉的「系统组件」被拒。
        using var probe = Store.OpenInMemory();
        probe.EnsureAppMapCategories(["测试类A", "测试类B"]);
        var tools = new Panz.Core.Llm.ReviewTools(probe, 0, @"C:\PanzProTest\Pending");
        T.Eq("测试类A / 测试类B", string.Join(" / ", tools.Categories), "ReviewTools 类别来自运行时库表");
        tools.BeginRound();
        var rejected = tools.Call("decide",
            "{\"form\":\"app\",\"app\":\"PanzProTestApp\",\"cat\":\"系统组件\",\"note\":\"种子表类别应被拒\"}");
        T.Check(!rejected.Ok && (rejected.Error ?? "").Contains("测试类A", StringComparison.Ordinal)
                && (rejected.Error ?? "").Contains("系统组件", StringComparison.Ordinal),
            "decide 拒绝种子表已删类别：" + (rejected.Error ?? string.Empty));
        tools.BeginRound();
        var accepted = tools.Call("decide",
            "{\"form\":\"app\",\"app\":\"PanzProTestApp\",\"cat\":\"测试类A\",\"note\":\"校验运行时类别表\"}");
        T.Check(accepted.Ok, "decide 接受运行时类别表的新类别：" + (accepted.Error ?? accepted.Json));
    }

    // ---------------- 1.0.0 巡检 Wave 1（CORE-01/02/03/05/06、CLI-01） ----------------

    /// <summary>从测试输出目录往上找到 client 仓库根（同 TestCliDocs / TestHelpSystem）。</summary>
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Panz.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? string.Empty;
    }

    private static void TestCore01ForeignKeys()
    {
        // 1) 连接级开关：内存库 / 文件库都应为 1
        using (var mem = Store.OpenInMemory())
        {
            using var cmd = mem.Connection.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys";
            T.Eq(1L, Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture),
                "CORE-01 OpenInMemory：PRAGMA foreign_keys = 1");
        }

        var db = NewDbPath("core01-fk");
        using (var file = Store.Open(db))
        {
            using var cmd = file.Connection.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys";
            T.Eq(1L, Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture),
                "CORE-01 文件库：PRAGMA foreign_keys = 1");

            // 2) 子表指向不存在的父键被拒（dir_id / snapshot_id 两列各验一次）
            var snap = file.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev", "{}");
            var validDir = file.GetOrCreateDir("C:\\Core01Probe", null, 1);

            var errDir = string.Empty;
            try
            {
                file.InsertMetrics([new MetricRow(snap, 999999, 100, 0, 100, 1, 0)]);
            }
            catch (Exception ex)
            {
                errDir = ex.Message;
            }
            T.Contains("FOREIGN KEY constraint failed", errDir, "CORE-01 dir_metrics 指向不存在的 dirs 行被外键拒绝");

            var errSnap = string.Empty;
            try
            {
                file.InsertMetrics([new MetricRow(999999, validDir, 100, 0, 100, 1, 0)]);
            }
            catch (Exception ex)
            {
                errSnap = ex.Message;
            }
            T.Contains("FOREIGN KEY constraint failed", errSnap, "CORE-01 dir_metrics 指向不存在的 snapshots 行被外键拒绝");
        }

        // 3) 迁移：基线 v20 库带孤儿行 → 迁移期间关外键、完成后 foreign_key_check 抛错，文案是事实
        SqliteRuntime.EnsureInitialized();

        void MakeBaselineDb(string path, bool withOrphan)
        {
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + path);
            conn.Open();
            using (var off = conn.CreateCommand())
            {
                off.CommandText = "PRAGMA foreign_keys = OFF;";
                off.ExecuteNonQuery();
            }

            using (var stream = typeof(Store).Assembly.GetManifestResourceStream("store/schema.sql"))
            {
                T.Check(stream is not null, "CORE-01 内嵌 store/schema.sql 可取");
                string schema;
                using (var reader = new StreamReader(stream!)) schema = reader.ReadToEnd();
                using var create = conn.CreateCommand();
                create.CommandText = schema;
                create.ExecuteNonQuery();
            }

            using var seed = conn.CreateCommand();
            seed.CommandText = """
                INSERT INTO snapshots (id, started_at, root, mode, engine, status, totals_json)
                VALUES (1, '2026-12-19T00:00:00.0000000+00:00', 'C:\', 'normal', 'ntfs', 'done', '{}');
                INSERT INTO schema_version (version, applied_at, description)
                VALUES (20, '2026-12-19T00:00:00Z', 'baseline');
                PRAGMA user_version = 20;
                """;
            seed.ExecuteNonQuery();

            if (!withOrphan)
                return;

            using var orphan = conn.CreateCommand();
            orphan.CommandText = """
                INSERT INTO dir_metrics (snapshot_id, dir_id, alloc, link, self_alloc, file_count, cloud_count)
                VALUES (1, 999999, 100, 0, 100, 1, 0);
                """;
            orphan.ExecuteNonQuery();
        }

        var migOrphanDb = NewDbPath("core01-mig-orphan");
        MakeBaselineDb(migOrphanDb, withOrphan: true);
        var migErr = string.Empty;
        try
        {
            using var s = Store.Open(migOrphanDb);
        }
        catch (Exception ex)
        {
            migErr = ex.Message;
        }
        T.Contains("外键校验失败", migErr, "CORE-01 迁移后孤儿行触发 foreign_key_check 抛错");
        T.Contains("不会回滚", migErr, "CORE-01 外键校验失败文案说明已应用的版本不会回滚");
        T.NotContains("已回滚到迁移前状态", migErr, "CORE-01 不实的「库已回滚到迁移前状态」文案已去掉");

        // 无孤儿行：迁移照常完成，完成后外键保持打开
        var migCleanDb = NewDbPath("core01-mig-clean");
        MakeBaselineDb(migCleanDb, withOrphan: false);
        using (var ok = Store.Open(migCleanDb))
        {
            using var cmd = ok.Connection.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys";
            T.Eq(1L, Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture),
                "CORE-01 迁移完成后外键开回");
            cmd.CommandText = "PRAGMA user_version";
            T.Eq((long)MigrationRunner.LatestVersion,
                Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture),
                "CORE-01 基线后增量脚本全部应用");
        }
    }

    private static void TestCore02BootCacheGrouping()
    {
        // PrefixOf：分组键到卷字母为止；老格式统一 "boot"
        T.Eq("boot-C", ViewCache.PrefixOf("boot-C-70-abcdef1234567890.cache"), "CORE-02 PrefixOf boot-C-<id>-… → boot-C");
        T.Eq("boot-C", ViewCache.PrefixOf("boot-C-71-deadbeef.cache"), "CORE-02 同卷不同快照 id 属同一组 boot-C");
        T.Eq("boot-D", ViewCache.PrefixOf("boot-D-70-abcdef.cache"), "CORE-02 不同卷各自成组 boot-D");
        T.Eq("boot", ViewCache.PrefixOf("boot-42-deadbeef.cache"), "CORE-02 老格式 boot-<id>-… → boot");
        T.Eq("snap", ViewCache.PrefixOf("snap-70-abcd.cache"), "CORE-02 snap-<id>-… → snap");
        T.Eq("dirs", ViewCache.PrefixOf("dirs-70-abcd.cache"), "CORE-02 dirs-<id>-… → dirs");

        // Gc：每个 boot-<卷> 组只留最新 1 份；snap 留 3 份
        var dir = ViewCache.Dir;
        Directory.CreateDirectory(dir);
        var baseTime = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        void Touch(string name, int minute)
        {
            var p = Path.Combine(dir, name);
            File.WriteAllText(p, "x");
            File.SetLastWriteTimeUtc(p, baseTime.AddMinutes(minute));
        }

        Touch("boot-C-70-aaaa.cache", 1);
        Touch("boot-C-71-bbbb.cache", 2);
        Touch("boot-D-80-cccc.cache", 3);
        Touch("boot-D-81-dddd.cache", 4);
        Touch("snap-70-s1.cache", 5);
        Touch("snap-71-s2.cache", 6);
        Touch("snap-72-s3.cache", 7);
        Touch("snap-73-s4.cache", 8);

        ViewCache.Gc();

        T.Check(!File.Exists(Path.Combine(dir, "boot-C-70-aaaa.cache")), "CORE-02 Gc：同卷旧快照的 boot 缓存被回收");
        T.Check(File.Exists(Path.Combine(dir, "boot-C-71-bbbb.cache")), "CORE-02 Gc：同卷最新快照的 boot 缓存保留");
        T.Check(!File.Exists(Path.Combine(dir, "boot-D-80-cccc.cache")), "CORE-02 Gc：D 卷旧快照 boot 被回收");
        T.Check(File.Exists(Path.Combine(dir, "boot-D-81-dddd.cache")), "CORE-02 Gc：D 卷最新 boot 保留（各卷互不挤占）");
        T.Check(File.Exists(Path.Combine(dir, "snap-71-s2.cache"))
                && File.Exists(Path.Combine(dir, "snap-72-s3.cache"))
                && File.Exists(Path.Combine(dir, "snap-73-s4.cache")),
            "CORE-02 Gc：snap 归一组留最新 3 份");
        T.Check(!File.Exists(Path.Combine(dir, "snap-70-s1.cache")), "CORE-02 Gc：snap 第 4 份（最旧）被回收");
    }

    private static string LocalIso(string iso)
    {
        if (DateTimeOffset.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var dto))
        {
            var local = dto.ToLocalTime();
            return local.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                 + local.ToString("zzz", System.Globalization.CultureInfo.InvariantCulture);
        }
        return iso;
    }

    private static void TestCore03BuildDiffStartedAt()
    {
        const long mb = 1024 * 1024;
        var db = NewDbPath("core03-diff");
        long s1, s2;
        using (var store = Store.Open(db))
        {
            var root = store.GetOrCreateDir("C:\\", null, 0);
            s1 = store.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev",
                "{\"total\":104857600,\"used\":52428800,\"avail\":52428800}", DateTimeOffset.Parse("2026-12-19T16:43:00Z"));
            store.InsertMetrics([new MetricRow(s1, root, 50 * mb, 0, 50 * mb, 1, 0, 0)]);
            store.FinishSnapshot(s1, "done", 10);

            s2 = store.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev",
                "{\"total\":104857600,\"used\":57671680,\"avail\":47185920}", DateTimeOffset.Parse("2026-12-19T18:00:00Z"));
            store.InsertMetrics([new MetricRow(s2, root, 55 * mb, 0, 55 * mb, 1, 0, 5 * mb)]);
            store.FinishSnapshot(s2, "done", 10);
        }

        using (var store = Store.Open(db))
        {
            var fromExpected = LocalIso(store.StartedAtOf(s1) ?? string.Empty);
            var toExpected = LocalIso(store.StartedAtOf(s2) ?? string.Empty);

            var json = DashboardExport.BuildSnapshot(store, s2, fillVolume: false, compareId: s1);
            using var doc = JsonDocument.Parse(json);
            var diff = doc.RootElement.GetProperty("diff");
            T.Eq(fromExpected, diff.GetProperty("fromT").GetString(), "CORE-03 BuildDiff fromT 与基线 startedAt 一致");
            T.Eq(toExpected, diff.GetProperty("toT").GetString(), "CORE-03 BuildDiff toT 与当前快照 startedAt 一致");

            var autoJson = DashboardExport.BuildSnapshot(store, s2);
            using var autoDoc = JsonDocument.Parse(autoJson);
            var autoDiff = autoDoc.RootElement.GetProperty("diff");
            T.Eq(fromExpected, autoDiff.GetProperty("fromT").GetString(), "CORE-03 缺省基线（同链上一份）fromT 一致");
            T.Eq(toExpected, autoDiff.GetProperty("toT").GetString(), "CORE-03 缺省基线 toT 一致");
        }

        // 源码断言：BuildDiff 不再用 ListSnapshots（那张表带 raw_json）
        var rootDir = RepoRoot();
        T.Check(rootDir.Length > 0, "CORE-03 能找到 client 仓库根");
        var source = rootDir.Length == 0
            ? string.Empty
            : File.ReadAllText(Path.Combine(rootDir, "src", "Panz.Core", "Store", "DashboardExport.cs"));
        T.Check(!source.Contains("store.ListSnapshots()", StringComparison.Ordinal),
            "CORE-03 DashboardExport 源码里不再调用 ListSnapshots()");
        T.Check(source.Contains("store.StartedAtOf(snapshotId) ?? string.Empty", StringComparison.Ordinal),
            "CORE-03 DashboardExport 用 StartedAtOf(snapshotId) 取开始时间");
    }

    private static bool HasExactRule(Store store, string volume, string key)
    {
        foreach (var r in store.ReadAppMapRules(volume))
            if (!r.IsPattern && string.Equals(r.Key, key, StringComparison.Ordinal))
                return true;
        return false;
    }

    private static string ReadAppended(string file, long from)
    {
        if (!File.Exists(file))
            return string.Empty;
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (from > fs.Length) from = 0;
        fs.Seek(from, SeekOrigin.Begin);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static void TestCore05DryRunRemoved()
    {
        const string otherUserApp = "其他或公共用户数据";
        const string otherUserCat = "数据仓";
        const string otherUserNote = "自动 · 非当前用户的用户目录，整棵归「其他或公共用户数据」";

        var user = Panz.Core.Rules.Fingerprint.PathCanon.LocalUserName();
        T.Check(user.Length > 0, "CORE-05 能取到本机用户目录名");
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var vol = Path.GetPathRoot(profile)?.TrimEnd('\\', ':').ToUpperInvariant() ?? string.Empty;
        T.Check(vol.Length == 1, "CORE-05 系统盘盘符可判定：" + vol);

        var usersRoot = Path.Combine(_tempRoot, "core05-users-" + Guid.NewGuid().ToString("N")[..6]);
        var home = Path.Combine(usersRoot, user);
        Directory.CreateDirectory(home);
        var key = home.Trim().ToLowerInvariant().TrimEnd('\\');

        var db = NewDbPath("core05");
        using var store = Store.Open(db);

        // 预置所有安装区根为 wide：让 SeedInstallAreaRoots 全部跳过（seeded=0），
        // 本用例只观察 removed 这一条路径（否则 seeded>0 会顺带触发 Reclassify，掩盖问题）。
        var map0 = AppMap.Load(store, vol);
        foreach (var area in map0.Traits.InstallAreas)
        {
            var rel = area.Replace(Panz.Core.Rules.Fingerprint.PathCanon.UserToken, user, StringComparison.Ordinal);
            var areaPath = vol + ":\\" + rel;
            store.UpsertAppMapRule(vol, areaPath.Trim().ToLowerInvariant().TrimEnd('\\'), false, "wide", null, null, "test-seed");
        }

        var rootId = store.GetOrCreateDir(vol + ":\\", null, 0);
        var dirId = store.GetOrCreateDir(home, rootId, 1);
        var snapId = store.BeginSnapshot(vol + ":\\", "normal", "ntfs", 4, "rev", "{}",
            DateTimeOffset.Parse("2026-12-20T10:00:00Z"));
        store.InsertMetrics([
            new MetricRow(snapId, rootId, 4 * 1024 * 1024, 0, 0, 0, 0, 0),
            new MetricRow(snapId, dirId, 2 * 1024 * 1024, 0, 2 * 1024 * 1024, 3, 0, 0),
        ]);
        store.FinishSnapshot(snapId, "done", 10);

        // 现场一条「之前按其他用户封住」的自动规则，并把归属算出来（规则在时归 otherUserApp）
        store.UpsertAppMapRule(vol, key, false, "app", otherUserApp, otherUserCat, otherUserNote, source: "auto");
        Reclassify.Run(store, snapId, AppMap.Load(store, vol), "", syncPending: false);
        T.Eq(otherUserApp, store.AttributionAppOf(snapId, home) ?? "", "CORE-05 预置：自动规则在时归属为「其他或公共用户数据」");

        var logFile = Path.Combine(Panz.Core.Diagnostics.ErrorLog.Directory, $"app-{DateTime.Now:yyyyMMdd}.log");
        var logStart = File.Exists(logFile) ? new FileInfo(logFile).Length : 0;

        // dryRun：规则必须还在，归属不动，日志报「拟撤销」
        var dry = AutoClassify.Run(store, vol, snapId, evidenceDir: "", dryRun: true, usersRoot: usersRoot);
        T.Check(dry.DryRun, "CORE-05 dry-run Result.DryRun=true");
        T.Check(HasExactRule(store, vol, key), "CORE-05 dryRun=true 不删已存在的自动规则（只统计）");
        T.Eq(otherUserApp, store.AttributionAppOf(snapId, home) ?? "", "CORE-05 dryRun=true 不重算归属");
        var logText = ReadAppended(logFile, logStart);
        T.Contains("拟撤销 1 条", logText, "CORE-05 dryRun 日志报「拟撤销」条数且标明未写库");

        // 非 dryRun，且 writes==0：规则被删，且 removed>0 触发 Reclassify（归属重新算过）
        AutoClassify.Run(store, vol, snapId, evidenceDir: "", dryRun: false, usersRoot: usersRoot);
        T.Check(!HasExactRule(store, vol, key), "CORE-05 非 dryRun 删除已存在的自动规则");
        T.Check(!string.Equals(otherUserApp, store.AttributionAppOf(snapId, home) ?? "", StringComparison.Ordinal),
            "CORE-05 removed>0 且 writes==0 也触发 Reclassify（归属不再是旧规则给的「其他或公共用户数据」）");
    }

    private static void TestCore06RulePackBackupRollback()
    {
        // 2026-12-26 起安装白名单只剩 fingerprints.json 一个文件；本用例改成锁住唯一目标，
        // 验备份阶段失败时原文件仍在原位、不留 .bak / .new 残留，解锁后安装成功。
        var dir = Path.Combine(_tempRoot, "rules-bak-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, "fingerprints.json");
        File.WriteAllText(target, "OLD-FP");

        var fp = Encoding.UTF8.GetBytes("{\"new\":\"fp\"}");
        var goodFp = new RulePackFile("fingerprints.json", RulePack.Sha256Hex(fp), "https://x/f");

        string? error;
        using (var hold = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            error = RulePack.Install(dir, [(goodFp, fp)]);

        T.Check(error is not null, "CORE-06 目标被独占占用时 Install 返回错误");
        T.Check(error is null || error.Contains("失败", StringComparison.Ordinal), "CORE-06 错误文案：" + error);
        T.Check(File.Exists(target), "CORE-06 失败后原文件仍在原位");
        T.Eq("OLD-FP", File.Exists(target) ? File.ReadAllText(target) : "<缺失>", "CORE-06 原文件内容未被换掉");
        var leftovers = Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        T.Eq("fingerprints.json", string.Join(",", leftovers),
            "CORE-06 备份失败后不留 .bak-<pid> / .new-<pid> 残留");

        // 正常路径不变：解锁后安装成功并清理备份
        var ok = RulePack.Install(dir, [(goodFp, fp)]);
        T.Check(ok is null, "CORE-06 解锁后正常安装成功：" + ok);
        T.Eq("{\"new\":\"fp\"}", File.ReadAllText(target), "CORE-06 正常安装 fp 已替换");
        leftovers = Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        T.Eq("fingerprints.json", string.Join(",", leftovers), "CORE-06 正常安装后无临时文件 / 备份残留");
    }

    private static async Task TestCli01VerifySnapshot()
    {
        ResetLocalConfig();
        const long mb = 1024 * 1024;
        var db = NewDbPath("cli01-verify");
        long snapId, runningId;
        using (var store = Store.Open(db))
        {
            var root = store.GetOrCreateDir("C:\\", null, 0);
            var totals = "{\"total\":104857600,\"used\":52428800,\"avail\":52428800,\"reserved\":0,\"metaBytes\":0,\"scanSec\":1,\"cluster\":4096}";
            snapId = store.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev", totals, DateTimeOffset.Parse("2026-12-19T16:00:00Z"));
            store.InsertMetrics([new MetricRow(snapId, root, 50 * mb, 0, 50 * mb, 1, 0, 0)]);
            store.FinishSnapshot(snapId, "done", 10);

            runningId = store.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev", totals, DateTimeOffset.Parse("2026-12-19T17:00:00Z"));
        }

        string[] baseArgs = ["verify", "--db", db, "--data-dir", _tempRoot];

        var (exit, outText, err) = await RunPanzCli([.. baseArgs, "--snapshot", "abc"]);
        T.Eq(2, exit, "CLI-01 verify --snapshot abc exit 2");
        T.Eq("", outText, "CLI-01 verify --snapshot abc 不往 stdout 打 checked 行（不许静默改验最新）");
        T.Contains("--snapshot 不是有效的快照 id", err, "CLI-01 verify --snapshot abc stderr 文案");

        (exit, outText, err) = await RunPanzCli([.. baseArgs, "--snapshot", "0"]);
        T.Eq(2, exit, "CLI-01 verify --snapshot 0（非正整数）exit 2");
        T.Eq("", outText, "CLI-01 verify --snapshot 0 不往 stdout 打 checked 行");
        T.Contains("--snapshot 不是有效的快照 id", err, "CLI-01 verify --snapshot 0 stderr 文案");

        (exit, outText, err) = await RunPanzCli([.. baseArgs, "--snapshot", "999999"]);
        T.Eq(2, exit, "CLI-01 verify --snapshot 999999 exit 2");
        T.Eq("", outText, "CLI-01 verify --snapshot 999999 不往 stdout 打 checked 行");
        T.Contains("快照 999999 不存在或不是 done", err, "CLI-01 verify --snapshot 999999 stderr 文案");

        (exit, outText, err) = await RunPanzCli([.. baseArgs, "--snapshot", runningId.ToString()]);
        T.Eq(2, exit, "CLI-01 verify --snapshot 非 done exit 2");
        T.Contains("不存在或不是 done", err, "CLI-01 verify --snapshot 非 done stderr 文案");

        // 未给 --snapshot：仍验最新一份 done，行为不变
        (exit, outText, err) = await RunPanzCli(baseArgs);
        T.Eq(0, exit, "CLI-01 verify 缺省（不给 --snapshot）exit 0");
        T.Contains("verify: checked=1 ok=1 fail=0 skip=0", outText, "CLI-01 verify 缺省验最新一份 done");
        T.Eq("", err, "CLI-01 verify 缺省无 stderr");

        // --all 不变
        (exit, outText, err) = await RunPanzCli([.. baseArgs, "--all"]);
        T.Eq(0, exit, "CLI-01 verify --all exit 0");
        T.Contains("verify: checked=1 ok=1 fail=0 skip=0", outText, "CLI-01 verify --all 行为不变");
        T.Eq("", err, "CLI-01 verify --all 无 stderr");

        // 显式给合法 done id 正常验那一份
        (exit, outText, err) = await RunPanzCli([.. baseArgs, "--snapshot", snapId.ToString()]);
        T.Eq(0, exit, "CLI-01 verify --snapshot <done id> exit 0");
        T.Contains("verify: checked=1 ok=1 fail=0 skip=0", outText, "CLI-01 verify --snapshot <done id> 正常输出");
    }

    // ---------------- 1.0.0 巡检 Wave 2（CORE-07 / CORE-08 / APP-01） ----------------

    private static void TestCore07ReclassifyComment()
    {
        // 行为：LoadDirRecs 的顺序 = ReadSnapshotDirs 的 ORDER BY d.path（字典序），不是按路径长度。
        // 造两条长度顺序与字典序相反（等长不做）的路径：C:\aa（5 字符）与 C:\b（4 字符）。
        var db = NewDbPath("core07");
        long snap;
        using (var store = Store.Open(db))
        {
            var b = store.GetOrCreateDir("C:\\b", null, 1);
            var aa = store.GetOrCreateDir("C:\\aa", null, 1);
            snap = store.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev", "{}",
                DateTimeOffset.Parse("2026-12-21T00:00:00Z"));
            store.InsertMetrics([
                new MetricRow(snap, b, 1000, 0, 1000, 1, 0, 0),
                new MetricRow(snap, aa, 1000, 0, 1000, 1, 0, 0),
            ]);
            store.FinishSnapshot(snap, "done", 10);
        }

        using (var store = Store.Open(db))
        {
            var recs = Reclassify.LoadDirRecs(store, snap);
            T.Eq("C:\\aa|C:\\b", string.Join("|", recs.Select(r => r.Path)),
                "CORE-07 LoadDirRecs 顺序 = ORDER BY d.path（字典序：aa 在 b 前），不是按长度（b 在 aa 前）");
        }

        // 源码：注释与实现对上（Store.ReadSnapshotDirs 默认 ORDER BY d.path；Labeler 自行按 Path.Length 稳定排序）
        var root = RepoRoot();
        T.Check(root.Length > 0, "CORE-07 能找到 client 仓库根");
        var reclassify = root.Length == 0
            ? string.Empty
            : File.ReadAllText(Path.Combine(root, "src", "Panz.Core", "Store", "Reclassify.cs"));
        T.NotContains("ReadSnapshotDirs 已按路径长度升序", reclassify, "CORE-07 失实的「已按路径长度升序」注释已改掉");
        T.Contains("字典序", reclassify, "CORE-07 注释写明 ReadSnapshotDirs 按路径字典序（父先于子）");
        T.Contains("Path.Length", reclassify, "CORE-07 注释点明 Labeler 自行按 Path.Length 稳定排序");
        var storeSrc = root.Length == 0
            ? string.Empty
            : File.ReadAllText(Path.Combine(root, "src", "Panz.Core", "Store", "Store.cs"));
        T.Contains("orderById ? \" ORDER BY m.dir_id;\" : \" ORDER BY d.path;\"", storeSrc,
            "CORE-07 Store.ReadSnapshotDirs 默认确实按 d.path 排序（与注释一致）");
        var labelerSrc = root.Length == 0
            ? string.Empty
            : File.ReadAllText(Path.Combine(root, "src", "Panz.Core", "Rules", "Labeler.cs"));
        T.Contains(".OrderBy(i => dirs[i].Path.Length)", labelerSrc,
            "CORE-07 Labeler 自行按 Path.Length 稳定排序（注释依据）");
    }

    private static void TestCore08ReadDirFactsIndex()
    {
        const long mb = 1024 * 1024;
        var db = NewDbPath("core08");
        long snap;
        using (var store = Store.Open(db))
        {
            var rootId = store.GetOrCreateDir("C:\\", null, 0);
            var users = store.GetOrCreateDir("C:\\Users", rootId, 1);
            var me = store.GetOrCreateDir("C:\\Users\\Me", users, 2);
            var docs = store.GetOrCreateDir("C:\\Users\\Me\\Docs", me, 3);
            var other = store.GetOrCreateDir("C:\\Other", rootId, 1);
            snap = store.BeginSnapshot("C:\\", "normal", "ntfs", 4, "rev", "{}",
                DateTimeOffset.Parse("2026-12-21T00:00:00Z"));
            store.InsertMetrics([
                new MetricRow(snap, rootId, 8 * mb, 0, 0, 0, 0, 0, ChildDirs: 0),
                new MetricRow(snap, users, 4 * mb, 0, 1 * mb, 10, 0, 1 * mb, ChildDirs: 0),
                new MetricRow(snap, me, 3 * mb, 0, 512 * 1024, 5, 0, 0, ChildDirs: 0),
                new MetricRow(snap, docs, 2 * mb, 0, 2 * mb, 2, 0, 0, ChildDirs: 0),
                new MetricRow(snap, other, 1 * mb, 0, 1 * mb, 1, 0, 0, ChildDirs: 0),
            ]);
            store.InsertAttribution(snap, docs, "测试应用", "测试类", "app_cat", "rule");
            store.FinishSnapshot(snap, "done", 10);
        }

        using var st = Store.Open(db);
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        static string NormFactPath(string path) => path.EndsWith(':') ? path + "\\" : path.TrimEnd('\\');

        // 改前实现（只有 d.path COLLATE NOCASE = $p）的原文 SQL：拿来做新旧结果对照
        string OldFacts(string queryPath)
        {
            using var cmd = st.Connection.CreateCommand();
            cmd.CommandText = """
                SELECT m.alloc, m.link, m.self_alloc, m.file_count, m.cloud_count,
                       m.delta, m.denied, m.child_dirs,
                       COALESCE(a.app_id, ''), COALESCE(a.category_id, '')
                  FROM dirs d
                  JOIN dir_metrics m ON m.dir_id = d.id AND m.snapshot_id = $s
                  LEFT JOIN dir_attribution a ON a.dir_id = d.id AND a.snapshot_id = $s
                 WHERE d.path COLLATE NOCASE = $p
                 LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$s", snap);
            cmd.Parameters.AddWithValue("$p", NormFactPath(queryPath));
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return "<null>";
            return string.Join("|",
                r.GetInt64(0).ToString(inv), r.GetInt64(1).ToString(inv), r.GetInt64(2).ToString(inv),
                r.GetInt32(3).ToString(inv), r.GetInt64(4).ToString(inv),
                r.IsDBNull(5) ? "null" : r.GetInt64(5).ToString(inv),
                r.GetInt64(6) != 0 ? "true" : "false",
                r.GetInt32(7).ToString(inv), r.GetString(8), r.GetString(9));
        }

        string NewFacts(string queryPath)
        {
            if (st.ReadDirFacts(snap, queryPath) is not { } f) return "<null>";
            return string.Join("|",
                f.Alloc.ToString(inv), f.Link.ToString(inv), f.SelfAlloc.ToString(inv),
                f.FileCount.ToString(inv), f.CloudCount.ToString(inv),
                f.Delta?.ToString(inv) ?? "null", f.Denied ? "true" : "false",
                f.ChildDirs.ToString(inv), f.App, f.Category);
        }

        var queries = new[]
        {
            "C:\\Users\\Me\\Docs",       // 原样大小写
            "c:\\users\\me\\docs",       // 归一化小写（实际调用方传的形状）
            "C:\\USERS\\ME\\DOCS\\",     // 大写 + 尾斜杠（TrimEnd 后仍命中）
            "C:\\Users\\Me",             // 父目录
            "C:\\",                      // 卷根：dirs.path 带尾斜杠
            "c:",                        // 归一化卷根（要补回尾斜杠）
            "C:\\Users",                 // 无归属的目录
            "C:\\Users\\Nobody",         // 不存在
        };
        foreach (var q in queries)
            T.Eq(OldFacts(q), NewFacts(q), $"CORE-08 新旧结果一致：{q}");

        T.Eq("2097152|0|2097152|2|0|0|false|0|测试应用|测试类", NewFacts("c:\\users\\me\\docs"),
            "CORE-08 命中目录返回客观数据 + 归属（与改前同值）");
        T.Eq("<null>", NewFacts("C:\\Users\\Nobody"), "CORE-08 不存在的路径返回 null");
        T.Eq("8388608", NewFacts("c:").Split('|')[0], "CORE-08 卷根 c: 补尾斜杠后命中（alloc=8MB）");

        // EXPLAIN QUERY PLAN：按路径定位走 idx_dirs_hash，不再 SCAN dirs
        var probe = "C:\\Users\\Me\\Docs";
        var planSql = "EXPLAIN QUERY PLAN " + Store.DirFactsSql;
        using (var plan = st.Connection.CreateCommand())
        {
            plan.CommandText = planSql;
            plan.Parameters.AddWithValue("$s", snap);
            plan.Parameters.AddWithValue("$h", Store.PathHash(NormFactPath(probe)));
            plan.Parameters.AddWithValue("$p", NormFactPath(probe));
            var details = new List<string>();
            using (var r = plan.ExecuteReader())
                while (r.Read())
                    details.Add(Convert.ToString(r.GetValue(3), inv) ?? string.Empty);
            var text = string.Join(" | ", details);
            T.Contains("idx_dirs_hash", text, $"CORE-08 EXPLAIN QUERY PLAN 走 idx_dirs_hash（plan: {text}）");
            T.Check(!text.Contains("SCAN dirs", StringComparison.Ordinal)
                    && !text.Contains("SCAN d ", StringComparison.Ordinal)
                    && !text.EndsWith("SCAN d", StringComparison.Ordinal),
                $"CORE-08 EXPLAIN QUERY PLAN 不再 SCAN dirs（plan: {text}）");
        }
    }

    private static void TestApp01DevToolsRelease()
    {
        var root = RepoRoot();
        T.Check(root.Length > 0, "APP-01 能找到 client 仓库根");
        var srcPath = root.Length == 0
            ? string.Empty
            : Path.Combine(root, "src", "Panz.App", "WebView", "WebViewHost.cs");
        T.Check(File.Exists(srcPath), "APP-01 WebViewHost.cs 存在");
        var src = File.Exists(srcPath) ? File.ReadAllText(srcPath) : string.Empty;

        // 注释：仅调试构建开，发布关
        T.Contains("仅调试构建开", src, "APP-01 注释写明 DevTools 仅调试构建开");
        T.Contains("发布关", src, "APP-01 注释写明发布关");
        T.NotContains("开发期开 DevTools，发布前关掉", src, "APP-01 旧的「开发期开」注释已改掉");

        // 发布分支必须是 false：AreDevToolsEnabled 的赋值必须被 #if DEBUG / #else / #endif 包住，
        // DEBUG 支为 true，发布（#else）支为 false。
        var assign = src.IndexOf("AreDevToolsEnabled", StringComparison.Ordinal);
        T.Check(assign > 0, "APP-01 找到 AreDevToolsEnabled 赋值");
        var ifDebug = src.LastIndexOf("#if DEBUG", assign, StringComparison.Ordinal);
        var trueIdx = src.IndexOf("AreDevToolsEnabled = true", assign, StringComparison.Ordinal);
        var elseIdx = src.IndexOf("#else", assign, StringComparison.Ordinal);
        var falseIdx = src.IndexOf("AreDevToolsEnabled = false", assign, StringComparison.Ordinal);
        var endIdx = elseIdx > 0 ? src.IndexOf("#endif", elseIdx, StringComparison.Ordinal) : -1;
        T.Check(ifDebug >= 0 && trueIdx >= 0 && elseIdx > 0 && falseIdx > 0 && endIdx > elseIdx
                && ifDebug < trueIdx && trueIdx < elseIdx && elseIdx < falseIdx && falseIdx < endIdx,
            $"APP-01 AreDevToolsEnabled 由 #if DEBUG→true / #else→false / #endif 包住（ifDebug={ifDebug} true={trueIdx} else={elseIdx} false={falseIdx} endif={endIdx}）");

        // 源码里不应再有「无条件 true」的旧赋值：上面区间外的其它赋值只允许这处条件分支
        var trueCount = 0;
        for (var i = src.IndexOf("AreDevToolsEnabled", StringComparison.Ordinal); i >= 0;
             i = src.IndexOf("AreDevToolsEnabled", i + 1, StringComparison.Ordinal))
            trueCount++;
        T.Check(trueCount >= 2, "APP-01 AreDevToolsEnabled 出现 true / false 两个分支赋值（实际 " + trueCount + " 处）");
    }

    private static async Task<(int Exit, string Out, string Err)> RunPanzCli(string[] cliArgs)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "panzcli.exe");
        var psi = new System.Diagnostics.ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var a in cliArgs) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 panzcli.exe");
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await outTask, await errTask);
    }

    private static void TestAppNamesAndMergedRules()
    {
        // 1) 数据：aliases / appCategoryRules 已在指纹库，别名目标全是指纹库规范名
        var lib = Panz.Core.Rules.Fingerprint.Fingerprints.Shared;
        T.Check(lib.Aliases.Count > 100, "合并后 aliases 条数 > 100");
        T.Eq(14, lib.AppCategoryGroups.Count, "合并后 appCategoryGroups 14 组（含 AI 工具）");
        T.Eq(0, lib.RuleWarnings.Count, "合并后规则知识无警告");
        var appSet = new HashSet<string>(lib.AppNames, StringComparer.Ordinal);
        var badTargets = lib.Aliases.Where(kv => !appSet.Contains(kv.Value)).Select(kv => kv.Key + "→" + kv.Value).ToArray();
        T.Eq(0, badTargets.Length, "别名目标全是规范应用名：" + string.Join(",", badTargets.Take(3)));
        T.Check(appSet.Contains("QQ 音乐") && appSet.Contains("UU 远程") && appSet.Contains("中国建设银行 E 路护航网银安全组件"),
            "指纹库三个中英文相邻名称已补空格");

        // 2) 显示规范化：大小写 / 少空格 / 多空格 -> 指纹库规范名；未知名称只补中英文空格
        T.Eq("XBOX 配件", AppNames.Normalize("Xbox 配件"), "Xbox 配件 -> XBOX 配件");
        T.Eq("XBOX 配件", AppNames.Normalize("XBOX配件"), "XBOX配件 -> XBOX 配件");
        T.Eq("XBOX 配件", AppNames.Normalize("Xbox配件"), "Xbox配件 -> XBOX 配件");
        T.Eq("XBOX 配件", AppNames.Normalize("  xbox   配件 "), "多空格/小写 -> XBOX 配件");
        T.Eq("Visual Studio Code", AppNames.Normalize("vscode"), "vscode -> Visual Studio Code");
        T.Eq("Visual Studio Code", AppNames.Normalize("VS Code"), "VS Code -> Visual Studio Code");
        T.Eq("QQ 音乐", AppNames.Normalize("QQ音乐"), "QQ音乐 -> QQ 音乐");
        T.Eq("QQ 音乐", AppNames.Normalize("qq音乐"), "qq音乐 -> QQ 音乐");
        T.Eq("UU 远程", AppNames.Normalize("UU远程"), "UU远程 -> UU 远程");
        T.Eq("中国建设银行 E 路护航网银安全组件", AppNames.Normalize("中国建设银行E路护航网银安全组件"),
            "中英文相邻补空格（建行）");
        T.Eq("不存在应用 App", AppNames.Normalize("不存在应用App"), "未知名称只补中英文空格");
        T.Eq("Unknown App", AppNames.Normalize("  Unknown   App  "), "未知名称压空白");

        // 3) 入库前统一规范化：规则 / 自动归档 / 待复核 / 归属字典四条写路径
        var bs = (char)92;
        var db = NewDbPath("app-names");
        using (var store = Store.Open(db))
        {
            var k1 = "c:" + bs + "norm1";
            store.UpsertAppMapRule("C", k1, false, "app", "xbox配件", "其他", null);
            T.Eq("XBOX 配件", store.ReadAppMapRules("C").Single(r => r.Key == k1).App ?? "",
                "手写规则入库规范化");

            var k2 = "c:" + bs + "norm2";
            store.ApplyAutoClassifiedRules("C",
            [
                new AutoClassify.RuleWrite(k2, false, "app", "QQ音乐", "其他", null, "C:" + bs + "norm2", 95)
            ]);
            T.Eq("QQ 音乐", store.ReadAppMapRules("C").Single(r => r.Key == k2).App ?? "",
                "自动归档规则入库规范化");

            var p3 = "C:" + bs + "norm3";
            store.UpsertPending([
                new PendingRow(p3, 1024, 1024, 1024, 1, "", "", "", "r", Form: "app", App: "UU远程", Cat: "其他")
            ]);
            T.Eq("UU 远程", store.ReadPendingAll().Single(r => r.Path == p3).App ?? "",
                "待复核写入规范化");
            var updated = store.UpdatePendingConclusions([
                (p3, "app", "Xbox配件", "其他", null)
            ]);
            T.Eq(1, updated, "UpdatePendingConclusions 成功");
            T.Eq("XBOX 配件", store.ReadPendingAll().Single(r => r.Path == p3).App ?? "",
                "待复核结论写入规范化");

            var rootPath = "C:" + bs;
            var p4 = "C:" + bs + "Norm4";
            var snap = store.BeginSnapshot(rootPath, "normal", "ntfs", 4, "rev", "{}", DateTimeOffset.Parse("2026-12-26T12:00:00Z"));
            var root = store.GetOrCreateDir(rootPath, null, 0);
            var dir = store.GetOrCreateDir(p4, root, 1);
            store.InsertMetrics([new MetricRow(snap, dir, 1024, 0, 1024, 1, 0, 0)]);
            store.InsertAttribution(snap, dir, "vs code", "其他", "app_cat", "rule");
            T.Eq("Visual Studio Code", store.AttributionAppOf(snap, p4) ?? "",
                "归属字典落库规范化");
            store.FinishSnapshot(snap, "done", 1);
        }

        // 4) --no-fingerprint 只管 entries：传 null 时条目匹配关掉，别名与类别关键词照常生效
        using (var store = Store.Open(db))
        {
            var steamPath = "C:" + bs + "Program Files (x86)" + bs + "Steam";
            var withFp = AppMap.Load(store, "C");
            var noFp = AppMap.Load(store, "C", null);
            T.Check(withFp.Match(steamPath) is not null, "默认指纹条目匹配生效");
            T.Check(noFp.Match(steamPath) is null, "--no-fingerprint 时指纹条目不参与匹配");
        }
        var aliasMatcher = new Panz.Core.Rules.Derive.ExistingAppMatcher([]);
        var aliasHit = aliasMatcher.Find("vscode");
        T.Eq("Visual Studio Code", aliasHit.Name, "--no-fingerprint 口径下别名仍生效");
        T.Eq("alias-new", aliasHit.Via, "别名命中走 alias-new");
        T.Eq("浏览器与商店", Panz.Core.Rules.Derive.CategoryResolver.FromApp("Microsoft Store"),
            "--no-fingerprint 口径下 appCategoryRules 仍生效");
    }

    private static void TestAppCategoryRulesAlignedWithFingerprint()
    {
        var lib = Panz.Core.Rules.Fingerprint.Fingerprints.Shared;

        // 1) 组序：AI 工具在办公与文档之后、游戏之前
        var groupNames = lib.AppCategoryGroups.Select(g => g.Name).ToArray();
        T.Eq(14, groupNames.Length, "appCategoryGroups 14 组");
        T.Check(groupNames.Contains("AI 工具"), "AppCategoryGroups 含 AI 工具");
        var docIdx = Array.IndexOf(groupNames, "办公与文档");
        var aiIdx = Array.IndexOf(groupNames, "AI 工具");
        var gameIdx = Array.IndexOf(groupNames, "游戏");
        T.Check(docIdx >= 0 && aiIdx == docIdx + 1 && aiIdx < gameIdx,
            "AI 工具紧跟在办公与文档之后、游戏之前");

        // 2) 126 个指纹应用名：FromApp(name) 必须 == 指纹 c，只有既定 9 条允许为空
        var byApp = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in lib.Entries)
        {
            if (e.App.Length == 0)
                continue;
            if (byApp.TryGetValue(e.App, out var prev))
                T.Eq(prev, e.Category, "同名指纹应用类别一致：" + e.App);
            else
                byApp[e.App] = e.Category;
        }
        T.Eq(126, byApp.Count, "指纹库应用名去重后 126 个");

        var allowedEmpty = new HashSet<string>(StringComparer.Ordinal)
        {
            "桌面", "下载", "图片", "视频", "系统恢复镜像", "系统还原点（卷影副本）", "天气", "Messaging", "Cat",
        };
        var mismatches = new List<string>();
        var empty = new List<string>();
        foreach (var (app, cat) in byApp)
        {
            var got = Panz.Core.Rules.Derive.CategoryResolver.FromApp(app);
            if (got.Length == 0)
            {
                empty.Add(app);
                if (!allowedEmpty.Contains(app))
                    mismatches.Add($"{app}: 空串 != {cat}");
            }
            else if (!got.Equals(cat, StringComparison.Ordinal))
            {
                mismatches.Add($"{app}: {got} != {cat}");
            }
        }
        T.Eq(0, mismatches.Count, "FromApp(指纹应用名) 与指纹 c 对齐：" + string.Join("；", mismatches.Take(5)));
        T.Eq(9, empty.Count, "空串恰好 9 个：" + string.Join(",", empty.OrderBy(x => x, StringComparer.Ordinal)));
        T.Check(empty.All(allowedEmpty.Contains), "空串名单 = 既定 9 条例外");

        // 3) 关键点
        string App(string name) => Panz.Core.Rules.Derive.CategoryResolver.FromApp(name);
        T.Eq("AI 工具", App("Copilot"), "Copilot → AI 工具");
        T.Eq("AI 工具", App("WorkBuddy"), "WorkBuddy → AI 工具");
        T.Eq("AI 工具", App("豆包"), "豆包 → AI 工具");
        T.Eq("办公与文档", App("Microsoft 365 Copilot"),
            "Microsoft 365 Copilot 先被办公与文档命中（不被 copilot 吃掉）");
        T.Eq("浏览器与商店", App("Microsoft Store"), "Microsoft Store → 浏览器与商店");
        T.Eq("系统组件", App("Windows 地图"), "Windows 地图 → 系统组件");
        T.Eq("硬件驱动", App("XBOX 配件"), "XBOX 配件 → 硬件驱动");
        T.Eq("办公与文档", App("Microsoft Teams"), "Microsoft Teams → 办公与文档");
        T.Eq("网络与远程", App("EasyTier 管理器"), "EasyTier 管理器 → 网络与远程");
        T.Eq("系统工具与安全", App("终端"), "终端 → 系统工具与安全");
        T.Eq("媒体与资讯", App("QQ 音乐"), "QQ 音乐 → 媒体与资讯（不被社交与通讯的 qq 抢先）");
        T.Eq("", App("Cat"), "删除 cat 关键词后 Cat 不再命中（归其他比把别的归错好，靠路径/其他兜底）");
        T.Eq("网络与远程", App("CatRoute"), "catroute → 网络与远程");
        T.Eq("网络与远程", App("UU 远程"), "UU 远程（带空格名）→ 网络与远程");
        T.Eq("硬件驱动", App("SenarySmartAudio"), "SenarySmartAudio → 硬件驱动");
        T.Eq("开发工具", App("pip"), "pip → 开发工具");
        T.Eq("系统组件", App("uwp"), "uwp → 系统组件");
        T.Eq("系统工具与安全", App("Windows 终端"), "Windows 终端 → 系统工具与安全");
        T.Eq("系统组件", App("Windows 系统组件"), "Windows 系统组件 → 系统组件（具体词）");
        T.Eq("", App("Windows 未知产品"), "删除宽词 windows 后 Windows 未知产品 不再判系统组件");

        // 4) 路径表：shell 路径词移到系统工具与安全
        var bs = (char)92;
        T.Eq("系统工具与安全", CategoryTable.FromPath("C:" + bs + "Program Files" + bs + "PowerShell" + bs + "7"),
            "CategoryTable：\\powershell 从系统组件移到系统工具与安全");
        T.Eq("系统工具与安全", CategoryTable.FromPath("C:" + bs + "Windows" + bs + "System32" + bs + "WindowsPowerShell" + bs + "v1.0"),
            "CategoryTable：System32\\WindowsPowerShell 归系统工具与安全（先于系统组件的 \\system32）");
        T.Eq("系统工具与安全", CategoryTable.FromPath("C:" + bs + "Program Files" + bs + "WindowsPowerShell" + bs + "Modules"),
            "CategoryTable：Program Files\\WindowsPowerShell 归系统工具与安全（先于系统组件的 windows）");
        T.Eq("系统组件", CategoryTable.FromPath("C:" + bs + "Windows" + bs + "System32" + bs + "cmd.exe"),
            "CategoryTable：System32 其他路径仍由 \\system32 判系统组件");
    }
}
