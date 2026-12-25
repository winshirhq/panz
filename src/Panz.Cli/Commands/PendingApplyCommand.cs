using System.Globalization;
using System.Text;
using System.Text.Json;
using Panz.Core.Rules;
using Panz.Core.Store;
using Panz.Cli.License;
using Panz.Cli.Util;

namespace Panz.Cli.Commands;

/// <summary>
/// <c>panzcli pending apply</c>（G2）：待复核写回。
///
/// 两种落点：
///   · 默认（结论模式）：只写 <c>pending_items</c> 自己的 <c>form/app/cat/note</c> 四列并清旧候选
///     （<c>confidence / cand_pattern / cat_inferred / name_review</c>），**保留待复核行、不写规则表、不改归属**；
///     幂等，可重复 apply。落点 = <see cref="Store.UpdatePendingConclusions"/>。
///   · <c>--save-rule</c>：每条走 <see cref="AppMapAdmin.ConfirmPending"/>（写 <c>source=manual</c> 规则 +
///     删 pending 行，单条一个事务）；不自动重算，结尾提示 <c>panzcli reclassify --vol &lt;V&gt; --all</c>。
///
/// 输入是 JSON 数组（<c>--from &lt;file&gt;</c> 或 <c>--from -</c> 读 stdin），元素
/// <c>{"path","form":"app|wide|nonapp","app","cat","note"}</c>；
/// 校验全部先做，任一条不过**整批一条都不写**（exit 2）：
/// <c>BAD_PATH</c> / <c>BAD_FORM</c> / <c>BAD_CATEGORY</c> / <c>DUPLICATE</c> / <c>NOT_PENDING</c> /
/// <c>NO_SNAPSHOT</c> / <c>NOT_FOUND</c> / <c>BAD_INPUT</c>。
///
/// 仅有效激活可用（G7 gate）：未激活 / 已过期在**读输入、开库之前**就 exit 3。
/// </summary>
internal static class PendingApplyCommand
{
    public const string DefaultNote = "复核";

    private static readonly HashSet<string> Forms = new(StringComparer.Ordinal) { "app", "wide", "nonapp" };

    private sealed class Candidate
    {
        public int Index;
        public string Path = string.Empty;     // 规范化显示路径（同 why 的 CleanPath）
        public string Key = string.Empty;      // pending_items 主键（NormalizePendingKey）
        public string Form = string.Empty;
        public string? App;                    // form=app 时非空；wide/nonapp 恒 null
        public string? Cat;
        public string Note = DefaultNote;
    }

    private sealed record ApplyError(int Index, string Path, string Code, string Message);

    public static int Run(string[] args)
    {
        // 许可 gate 最先过：未激活 / 已过期连输入文件都不读、库都不开（不建库、不建 --out 文件）。
        var gate = LicenseGate.Check(args);
        if (gate != 0) return gate;

        var json = Args.HasFlag(args, "--json");
        var saveRule = Args.HasFlag(args, "--save-rule");
        var dryRun = Args.HasFlag(args, "--dry-run");

        var fromArg = Args.Option(args, "--from");
        if (fromArg is null)
        {
            Console.Error.WriteLine("usage: panzcli pending apply --from <file|-> [--save-rule] [--dry-run] [--json] [--db <panz.db>]");
            return 1;
        }

        // ---- 读输入（文件或 stdin）----
        string text;
        try
        {
            if (fromArg == "-")
            {
                text = Console.In.ReadToEnd();
            }
            else
            {
                var fromPath = Path.GetFullPath(fromArg);
                if (!File.Exists(fromPath))
                    return FailInput(json, "BAD_INPUT", $"输入文件不存在：{fromPath}");
                text = File.ReadAllText(fromPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FailInput(json, "BAD_INPUT", $"读取输入失败：{ex.Message}");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            return FailInput(json, "BAD_INPUT", $"输入不是有效 JSON：{ex.Message}");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return FailInput(json, "BAD_INPUT", "输入必须是 JSON 数组");

            // ---- 第一阶段：结构校验（不碰库）----
            var errors = new List<ApplyError>();
            var candidates = new List<Candidate>();
            var seenKeys = new Dictionary<string, int>(StringComparer.Ordinal);
            var index = 0;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var itemErrors = new List<ApplyError>();
                var indexNow = index++;

                if (el.ValueKind != JsonValueKind.Object)
                {
                    errors.Add(new ApplyError(indexNow, string.Empty, "BAD_INPUT", "元素必须是 JSON 对象"));
                    continue;
                }

                // path：必填、盘符绝对路径（规范化同 why）
                string? rawPath = null;
                if (el.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.String)
                    rawPath = pathEl.GetString();
                var path = rawPath is null ? string.Empty : WhyCommand.CleanPath(rawPath);
                var pathError = WhyCommand.PathFormatError(path);
                var pathValid = pathError is null;
                if (!pathValid)
                {
                    itemErrors.Add(new ApplyError(indexNow, path, "BAD_PATH", pathError!));
                }

                // form
                string form = string.Empty;
                if (el.TryGetProperty("form", out var formEl) && formEl.ValueKind == JsonValueKind.String)
                    form = formEl.GetString() ?? string.Empty;
                if (!Forms.Contains(form))
                {
                    itemErrors.Add(new ApplyError(indexNow, path,
                        "BAD_FORM", "form 必填且必须是 app / wide / nonapp"));
                    form = string.Empty;
                }

                // app / cat / note
                var app = ReadOptString(el, "app", out var appBad);
                var cat = ReadOptString(el, "cat", out var catBad);
                var note = ReadOptString(el, "note", out var noteBad);
                if (appBad || catBad)
                    itemErrors.Add(new ApplyError(indexNow, path, "BAD_FORM", "app / cat 必须是字符串（或省略）"));
                if (noteBad)
                    itemErrors.Add(new ApplyError(indexNow, path, "BAD_INPUT", "note 必须是字符串（或省略）"));
                if (note is null)
                    note = DefaultNote;

                string? appNorm = null, catNorm = null;
                if (form == "app")
                {
                    appNorm = app?.Trim();
                    catNorm = cat?.Trim();
                    if (string.IsNullOrWhiteSpace(appNorm) || string.IsNullOrWhiteSpace(catNorm))
                        itemErrors.Add(new ApplyError(indexNow, path,
                            "BAD_FORM", "form=app 需要非空 app 与非空 cat"));
                }
                else if (form.Length > 0)
                {
                    if (!string.IsNullOrEmpty(app) || !string.IsNullOrEmpty(cat))
                        itemErrors.Add(new ApplyError(indexNow, path,
                            "BAD_FORM", $"{form} 不许带 app / cat（省略或空串）"));
                }

                // 同批重复路径（归一化主键）
                if (pathValid)
                {
                    var key = Store.NormalizePendingKey(path);
                    if (seenKeys.TryGetValue(key, out var first))
                    {
                        itemErrors.Add(new ApplyError(indexNow, path,
                            "DUPLICATE", $"同一批重复路径（首次出现在第 {first} 条）"));
                    }
                    else
                    {
                        seenKeys[key] = indexNow;
                    }
                }

                if (itemErrors.Count > 0)
                {
                    errors.AddRange(itemErrors);
                    continue;
                }

                candidates.Add(new Candidate
                {
                    Index = indexNow,
                    Path = path,
                    Key = Store.NormalizePendingKey(path),
                    Form = form,
                    App = appNorm,
                    Cat = catNorm,
                    Note = note,
                });
            }

            if (errors.Count > 0)
                return Fail(json, errors);

            // ---- 第二阶段：库校验 + 写入（校验全部先做，任一条不过整批不写）----
            var db = Path.GetFullPath(Args.Option(args, "--db") ?? Panz.Core.AppPaths.Db);
            if (!File.Exists(db))
            {
                Console.Error.WriteLine($"没有库：{db}");
                Console.Error.WriteLine("先用客户端扫一次盘，或用 --db / --data-dir 指到别的库。");
                return 2;
            }

            using var store = Store.Open(db);

            var categories = new HashSet<string>(store.ReadAppMapCategories(), StringComparer.Ordinal);
            var pendingKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in store.ReadPendingAll())
                pendingKeys.Add(Store.NormalizePendingKey(row.Path));

            var latestCache = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
            long? LatestOf(string vol)
            {
                if (!latestCache.TryGetValue(vol, out var got))
                {
                    got = store.LatestDoneSnapshotIdForVolume(vol);
                    latestCache[vol] = got;
                }
                return got;
            }

            var dbErrors = new List<ApplyError>();
            foreach (var c in candidates)
            {
                if (c.Form == "app" && c.Cat is not null && !categories.Contains(c.Cat))
                {
                    dbErrors.Add(new ApplyError(c.Index, c.Path,
                        "BAD_CATEGORY", $"类别不在 appmap_categories：{c.Cat}"));
                    continue;
                }

                if (!pendingKeys.Contains(c.Key))
                {
                    dbErrors.Add(new ApplyError(c.Index, c.Path,
                        "NOT_PENDING", "路径不在待复核清单里（可能已保存规则或被清理）；重新运行 panzcli pending --json 查看现状"));
                    continue;
                }

                var vol = char.ToUpperInvariant(c.Path[0]).ToString();
                var latest = LatestOf(vol);
                if (latest is null)
                {
                    dbErrors.Add(new ApplyError(c.Index, c.Path, "NO_SNAPSHOT", $"卷 {vol}: 没有 done 快照"));
                    continue;
                }
                if (store.ReadDirFacts(latest.Value, c.Key) is null)
                {
                    dbErrors.Add(new ApplyError(c.Index, c.Path,
                        "NOT_FOUND", $"路径不在卷 {vol} 最新 done 快照 #{latest} 的目录树里"));
                }
            }

            if (dbErrors.Count > 0)
            {
                dbErrors.Sort(static (a, b) => a.Index.CompareTo(b.Index));
                return Fail(json, dbErrors);
            }

            var mode = saveRule ? "rule" : "conclusion";
            var applied = candidates.Count;

            if (!dryRun)
            {
                if (saveRule)
                {
                    foreach (var c in candidates)
                    {
                        var vol = char.ToUpperInvariant(c.Path[0]).ToString();
                        var latest = LatestOf(vol) ?? 0;
                        AppMapAdmin.ConfirmPending(
                            store, vol, latest, c.Path,
                            c.Form == "app" ? c.App : null,
                            c.Form == "app" ? c.Cat : null,
                            wide: c.Form == "wide",
                            nonApp: c.Form == "nonapp",
                            note: c.Note);
                    }
                }
                else
                {
                    var rows = new List<(string Path, string Form, string? App, string? Cat, string? Note)>(candidates.Count);
                    foreach (var c in candidates)
                        rows.Add((c.Path, c.Form, c.App, c.Cat, c.Note));

                    var updated = store.UpdatePendingConclusions(rows);
                    if (updated < 0)
                    {
                        // 并发：某行在写前被移走 → 整批已回滚，重新读库找出缺的那几条按 NOT_PENDING 报
                        var nowKeys = new HashSet<string>(
                            store.ReadPendingAll().Select(p => Store.NormalizePendingKey(p.Path)),
                            StringComparer.Ordinal);
                        var raceErrors = new List<ApplyError>();
                        foreach (var c in candidates)
                        {
                            if (!nowKeys.Contains(c.Key))
                            {
                                raceErrors.Add(new ApplyError(c.Index, c.Path,
                                    "NOT_PENDING", "路径已不在待复核清单（整批已回滚）"));
                            }
                        }
                        if (raceErrors.Count == 0)
                        {
                            raceErrors.Add(new ApplyError(candidates[0].Index, candidates[0].Path,
                                "NOT_PENDING", "待复核写入失败（整批已回滚）"));
                        }
                        return Fail(json, raceErrors);
                    }
                    applied = updated;
                }
            }

            // ---- 输出 ----
            if (json)
            {
                var sb = new StringBuilder(256);
                sb.Append("{\"ok\":true,\"dryRun\":").Append(JsonOut.Bool(dryRun))
                  .Append(",\"mode\":").Append(JsonOut.Quote(mode))
                  .Append(",\"applied\":").Append(JsonOut.Int(applied))
                  .Append(",\"items\":[");
                for (var i = 0; i < candidates.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    var c = candidates[i];
                    sb.Append("{\"path\":").Append(JsonOut.Quote(c.Path))
                      .Append(",\"form\":").Append(JsonOut.Quote(c.Form))
                      .Append(",\"app\":").Append(JsonOut.Quote(c.App ?? string.Empty))
                      .Append(",\"cat\":").Append(JsonOut.Quote(c.Cat ?? string.Empty))
                      .Append(",\"note\":").Append(JsonOut.Quote(c.Note))
                      .Append(",\"ok\":true}");
                }
                sb.Append("]}");
                Console.WriteLine(sb.ToString());
                return 0;
            }

            var prefix = dryRun ? "[dry-run] " : string.Empty;
            foreach (var c in candidates)
            {
                var formText = c.Form == "app" ? $"app 应用「{c.App}」/ {c.Cat}" : c.Form;
                Console.WriteLine($"{prefix}OK  {c.Path}  → {formText}");
            }

            if (saveRule)
            {
                var vols = new List<string>();
                foreach (var c in candidates)
                {
                    var vol = char.ToUpperInvariant(c.Path[0]).ToString();
                    if (!vols.Contains(vol, StringComparer.OrdinalIgnoreCase))
                        vols.Add(vol);
                }

                var verb = dryRun ? "将写" : "已写";
                if (vols.Count <= 1)
                {
                    var vol = vols.Count == 1 ? vols[0] : string.Empty;
                    Console.WriteLine($"{prefix}{verb}规则 {applied} 条并移出待复核；请运行 panzcli reclassify --vol {vol} --all");
                }
                else
                {
                    Console.WriteLine($"{prefix}{verb}规则 {applied} 条并移出待复核；请运行：");
                    foreach (var vol in vols)
                        Console.WriteLine($"{prefix}panzcli reclassify --vol {vol} --all");
                }
            }
            else if (dryRun)
            {
                Console.WriteLine($"[dry-run] 将写待复核结论 {applied} 条（仅更新待复核表；写规则请加 --save-rule）");
            }
            else
            {
                Console.WriteLine($"已写待复核结论 {applied} 条（仅更新待复核表；写规则请加 --save-rule）");
            }

            return 0;
        }
    }

    private static string? ReadOptString(JsonElement el, string name, out bool bad)
    {
        bad = false;
        if (!el.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return null;
        if (v.ValueKind == JsonValueKind.String)
            return v.GetString();
        bad = true;
        return null;
    }

    private static int FailInput(bool json, string code, string message)
    {
        if (json)
        {
            Console.WriteLine("{\"ok\":false,\"errors\":[{\"index\":0,\"path\":\"\",\"code\":"
                              + JsonOut.Quote(code) + ",\"message\":" + JsonOut.Quote(message) + "}]}");
        }
        else
        {
            Console.Error.WriteLine(message);
        }
        return 2;
    }

    private static int Fail(bool json, List<ApplyError> errors)
    {
        if (json)
        {
            var sb = new StringBuilder(256);
            sb.Append("{\"ok\":false,\"errors\":[");
            for (var i = 0; i < errors.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var e = errors[i];
                sb.Append("{\"index\":").Append(JsonOut.Int(e.Index))
                  .Append(",\"path\":").Append(JsonOut.Quote(e.Path))
                  .Append(",\"code\":").Append(JsonOut.Quote(e.Code))
                  .Append(",\"message\":").Append(JsonOut.Quote(e.Message))
                  .Append('}');
            }
            sb.Append("]}");
            Console.WriteLine(sb.ToString());
        }
        else
        {
            Console.Error.WriteLine($"校验失败（整批未写入，{errors.Count} 条错误）：");
            foreach (var e in errors)
                Console.Error.WriteLine($"  #{e.Index} {e.Path}: {e.Code} — {e.Message}");
        }
        return 2;
    }
}
