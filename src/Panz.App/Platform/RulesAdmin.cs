using System.Text;
using System.Text.Json.Nodes;
using Panz.Core.Rules;
using Panz.Core.Rules.Fingerprint;
using Panz.Core.Store;

namespace Panz.App.Platform;

/// <summary>
/// 规则页的读写口。**只碰库，不碰 WebView** —— 页面那侧由 Program 里的消息分发接。
///
/// 为什么单独一个文件：Program.cs 已经一千多行，规则增删改的校验（形态、类别是否存在、
/// key 归一化）是一整套，塞进去会把消息分发淹掉。
///
/// 归一化的口径必须和 <see cref="AppMap"/> 那边一致：小写 + 去尾随反斜杠。
/// 不然页面上「看起来没重复」的两条规则，进库以后会变成两个不同的主键，
/// build 时按第一条命中，删的时候删不掉。
///
/// **写入口只有一个 <see cref="ApplyBatch"/>**：页面上的增删改先攒在内存里，
/// 点保存时整批下来，一个事务写完。逐条立即落库的旧入口已经删掉 ——
/// 留两条写路径，早晚会出现「某条操作绕过了暂存」。**改历史只需要重算，不需要重扫**。
/// </summary>
internal static class RulesAdmin
{
    private static readonly string[] Forms = ["app", "wide", "nonapp"];

    /// <summary>
    /// 一条规则改动的暂存形态（页面 → 宿主）。<c>FromAuto</c> = 这一条是自动归档页点「确认」来的：
    /// 内容没改过，只是要把 <c>source</c> 从 auto 写回 manual。只影响回执文案（说「确认」
    /// 而不是「修改」），不影响写入 —— 两者都走同一条 Upsert。
    /// </summary>
    private sealed record RuleChange(
        string St, string Key, bool IsPattern, string Form, string App, string Cat, string Note,
        string PrevKey, bool PrevPattern, bool FromAuto = false);

    /// <summary>一条分类改动的暂存形态。</summary>
    private sealed record CatChange(string St, string Name, string From);

    /// <summary>
    /// 一条待复核项的处理：<c>confirm</c> 确认（原样写进规则表）、<c>edit</c> 改过后确认、
    /// <c>del</c> 直接丢弃。前两种都会「写规则 + 从 pending 删掉」，第三种只删 pending。
    /// </summary>
    /// <remarks>
    /// <c>Path</c> 是扫描时的原始路径（<b>永不改写</b>），去 pending_items 里删行靠它；
    /// <c>Key</c> 是用户在编辑器里可能改过的新路径，落规则用它。两者分开是因为
    /// 合用一个字段时，改了路径的项会去找一条库里不存在的 pending 行，删不掉、白留一条。
    /// </remarks>
    private sealed record PendChange(
        string St, string Path, string Key, string Form, string App, string Cat, string Note);

    public static string DefaultDb() => Panz.Core.AppPaths.Db;

    private static string NormalizeVolume(string? volume)
    {
        var v = (volume ?? "C").Trim().TrimEnd(':', '\\');
        return v.Length > 0 ? v.Substring(0, 1).ToUpperInvariant() : "C";
    }

    /// <summary>与 AppMap.Norm 同一口径：小写 + 去尾随反斜杠。</summary>
    private static string NormalizeKey(string? key)
    {
        var k = (key ?? string.Empty).Trim().Replace('/', '\\');
        // 折叠重复反斜杠：老版页面的占位符教用户写 `C://Program Files//Foo`，
        // 只换斜杠会得到 `c:\\program files\\foo`（双反斜杠），永远匹配不上真路径。
        // 库里现有键全是单反斜杠，折叠对它们没有影响。
        while (k.Contains(@"\\", StringComparison.Ordinal))
            k = k.Replace(@"\\", @"\", StringComparison.Ordinal);
        return k.Length == 0 ? string.Empty : k.ToLowerInvariant().TrimEnd('\\');
    }

    /// <summary>带 <c>*</c> 或 <c>?</c> 就当通配规则。页面上不用单独选，省一个字段。</summary>
    private static bool LooksLikePattern(string key) => key.Contains('*') || key.Contains('?');

    /// <summary>root 是不是这个卷上的（<c>C:\</c> 和 <c>C:\Windows\Fonts\</c> 都算 C 卷）。</summary>
    private static bool RootOnVolume(string root, string vol)
        => root.Length >= 2 && root[1] == ':' && char.ToUpperInvariant(root[0]) == vol[0];

    /// <summary>
    /// 读一份给页面用的完整快照（卷清单 + 分类 + 该卷规则 + 该卷历史份数）。
    /// <paramref name="msg"/> / <paramref name="error"/> 是给这次操作的回执，页面弹一句提示用。
    ///
    /// <c>snapshots</c> 是给保存对话框用的：选「重建全部历史」时得告诉用户到底要重算几份。
    /// </summary>
    public static string BuildJson(string? dbPath, string? volume, string? msg = null, string? error = null)
    {
        var vol = NormalizeVolume(volume);
        var categories = new List<string>();
        var rules = new List<AppMapRuleRow>();
        var apps = new List<string>();
        var fpApps = new List<string>();
        var fpAppCats = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyDictionary<string, string> appCats = new Dictionary<string, string>();
        var pends = new List<PendingRow>();
        var snapshotCount = 0;
        var pendingSnap = 0L;
        var pendingTotal = 0;

        try
        {
            var db = dbPath ?? DefaultDb();
            if (File.Exists(db))
            {
                using var store = Store.Open(db);
                categories = store.ReadAppMapCategories().ToList();
                rules = store.ReadAppMapRules(vol).ToList();
                apps = store.ReadAppMapAppNames().ToList();
                // 指纹库里的全部主体 + 它们的分类。编辑弹窗的主体候选 = 完整指纹库 ∪ 所有卷的规则，
                // apps 只覆盖后者，fpItems 只覆盖「本卷适用且没固化」的那些（见 BuildFingerprintLibJson）。
                try
                {
                    var fpEntries = Fingerprints.Shared.Entries;
                    fpApps = fpEntries
                        .Select(static e => e.App)
                        .Where(static a => !string.IsNullOrWhiteSpace(a))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(static a => a, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    // 指纹库里那些「本卷用不上」的主体（fpItems 不列它们）选中后也要能带出分类。
                    // 规则表里已有的不覆盖 —— 那是用户自己的结论，优先于出厂知识。
                    foreach (var e in fpEntries)
                    {
                        if (string.IsNullOrWhiteSpace(e.App) || string.IsNullOrWhiteSpace(e.Category)) continue;
                        if (!appCats.ContainsKey(e.App)) fpAppCats[e.App] = e.Category;
                    }
                }
                catch (Exception ex)
                {
                    Core.Diagnostics.ErrorLog.Report("rules-fpapps", ex);
                }
                appCats = store.ReadAppMapAppCats();
                snapshotCount = store.ListDoneSnapshotRoots()
                    .Count(s => RootOnVolume(s.Root, vol));

                // 待复核按路径存（migration 006 起不再挂 snapshot_id），全表读出来按卷过滤。
                pends = store.ReadPendingAll()
                    .Where(p => p.Path.Length >= 2 && p.Path[1] == ':'
                                && char.ToUpperInvariant(p.Path[0]) == vol[0])
                    .ToList();
                pendingSnap = pends.Count > 0 ? 1 : 0;   // 只作「有没有」的标记，页面不靠它
                pendingTotal = store.CountPending();
            }
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("rules-list", ex);
            error = ex.Message;
        }

        // 手写 JSON，不用 JsonNode.ToJsonString —— AOT 下它会抛缺元数据（见 JsonText 注释）
        var sb = new StringBuilder(4096);
        sb.Append("{\"volume\":").Append(JsonText.Quote(vol))
          .Append(",\"snapshots\":").Append(JsonText.Int(snapshotCount));

        // 不再推 volumes：盘符那排按钮由 __dwVolumes 一次推给整页，
        // 规则页和首页共用同一排，这里再带一份就多一个会走偏的副本。
        // 应用名清单：规则页那个选择框用。应用没有独立的表，就是规则里的 app 字段
        sb.Append(",\"apps\":[");
        for (var i = 0; i < apps.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(JsonText.Quote(apps[i]));
        }

        // 应用 → 分类：选已有主体时把分类带过来（不再让人对着名字猜该选哪个）。
        // 跨卷汇总，跟 apps 同源 —— 换到没扫过的卷也能带上正确的分类。
        sb.Append("],\"appCats\":{");
        var first = true;
        foreach (var pair in appCats)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append(JsonText.Quote(pair.Key)).Append(':').Append(JsonText.Quote(pair.Value));
        }

        foreach (var pair in fpAppCats)
        {
            // appCats 上面已经写过一遍了，这里只追加指纹库独有的那些。
            // first 要接着用 —— 规则表为空时第一条前面不能有逗号。
            if (!first) sb.Append(',');
            first = false;
            sb.Append(JsonText.Quote(pair.Key)).Append(':').Append(JsonText.Quote(pair.Value));
        }

        sb.Append("},\"fpApps\":[");
        for (var i = 0; i < fpApps.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(JsonText.Quote(fpApps[i]));
        }

        sb.Append("],\"categories\":[");
        for (var i = 0; i < categories.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(JsonText.Quote(categories[i]));
        }

        // 内置分类清单：前端据此把「改名 / 删除」换成「内置」标记。
        // **不在前端写死这 17 个名字** —— 那样加删类别又得改前端。
        sb.Append("],\"builtinCats\":[");
        var builtins = Panz.Core.Rules.AppMapSeed.DefaultCategories;
        for (var i = 0; i < builtins.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(JsonText.Quote(builtins[i]));
        }

        sb.Append("],\"pendingSnap\":").Append(JsonText.Int(pendingSnap))
          .Append(",\"pendingTotal\":").Append(JsonText.Int(pendingTotal))
          .Append(",\"pending\":[");

        for (var i = 0; i < pends.Count; i++)
        {
            var p = pends[i];
            if (i > 0) sb.Append(',');
            // form 可能还是空的（derive 没补到）。**原样传空串**，页面上显示「待定」——
            // 拿 app 冒充会让人以为「这条已经判定是应用了，直接点确认就行」，
            // 而实际上连应用名都没有，点确认必然被校验打回来。
            var form = p.Form ?? string.Empty;

            // pattern = 这条待复核该落的通配键（空串 = 就该是精确路径）。
            // 优先用推导给的 cand_pattern（AppX 层产的就是 `windowsapps\<包名>_*`）；
            // 没有的话再按路径现算一次 —— 包名格式是死的，哪一层判出来的不重要。
            // 少这一段的时候，页面上的「确认」只会落精确规则：包一更新规则就失效，
            // 而自动归档那条路落的是通配，同一件事两个结果（2026-11-20 用户报的）。
            var pattern = p.CandPattern.Length > 0
                ? p.CandPattern
                : Panz.Core.Rules.AppxKey.PatternOf(p.Path);

            sb.Append("{\"key\":").Append(JsonText.Quote(p.Path))
              .Append(",\"pattern\":").Append(JsonText.Quote(pattern))
              .Append(",\"form\":").Append(JsonText.Quote(form))
              .Append(",\"app\":").Append(JsonText.Quote(p.App ?? string.Empty))
              .Append(",\"cat\":").Append(JsonText.Quote(p.Cat ?? string.Empty))
              .Append(",\"note\":").Append(JsonText.Quote(p.Note ?? string.Empty))
              .Append(",\"reason\":").Append(JsonText.Quote(p.Reason ?? string.Empty))
              .Append(",\"alloc\":").Append(JsonText.Int(p.Alloc))
              .Append(",\"files\":").Append(JsonText.Int(p.Files))
              .Append('}');
        }

        sb.Append("],\"rules\":[");
        for (var i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"key\":").Append(JsonText.Quote(r.Key))
              .Append(",\"pattern\":").Append(JsonText.Bool(r.IsPattern))
              .Append(",\"form\":").Append(JsonText.Quote(r.Form))
              .Append(",\"app\":").Append(JsonText.Quote(r.App ?? string.Empty))
              .Append(",\"cat\":").Append(JsonText.Quote(r.Cat ?? string.Empty))
              .Append(",\"note\":").Append(JsonText.Quote(r.Note ?? string.Empty))
              // 'manual' / 'auto'。前端「自动归档」那一栏就靠它筛，不另发一份列表 ——
              // 同一批规则两个副本，迟早会走偏。
              .Append(",\"src\":").Append(JsonText.Quote(r.Source))
              .Append('}');
        }
        sb.Append(']');

        if (msg is not null) sb.Append(",\"msg\":").Append(JsonText.Quote(msg));
        if (error is not null) sb.Append(",\"error\":").Append(JsonText.Quote(error));
        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>
    /// 规则页「指纹库」一栏：出厂指纹库里**在本卷真的落到某个目录上**的条目，
    /// 再排除本卷已经有精确规则的。
    ///
    /// 这一栏是解释性的：告诉用户「这些目录我没问你，是出厂知识直接判的」。
    /// 所以只列命中的 —— 278 条里大半在这台机器上根本没装，列出来只是噪音
    /// （2026-11-20 用户要求）。
    ///
    /// 判定「命中」要拿本卷最新一份快照的目录集合来比：
    ///   · 精确条目 → 拼上盘符查哈希表，O(1)；
    ///   · 通配条目（63 条，全是 `program files\windowsapps\&lt;包名&gt;_*`）→ 取 <c>*</c> 之前的
    ///     字面前缀，在排好序的路径表里二分定位，只扫落在前缀下的那几条。
    ///
    /// 两条口径：
    ///   · 条目 <c>vol</c> 是 <c>any</c> 或 <c>sys</c>。<c>sys</c> 只在本机系统盘上生效。
    ///   · 本卷已有**精确规则**的键、以及落在这些键**下面**的条目都不再列出（用户已经对那棵子树
    ///     拍过板，不需要再解释）。通配规则不参与比对：它是「一条压一片」，跟单条指纹对不上号。
    /// </summary>
    public static string BuildFingerprintLibJson(string? dbPath, string? volume)
    {
        var vol = NormalizeVolume(volume);
        var items = new List<(string Key, bool Pattern, string Form, string App, string Cat, string Note, int Score)>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var total = 0;
        var hit = 0;          // 命中本卷目录的条数（含后面被规则盖住的）
        var excluded = 0;
        string? error = null;

        try
        {
            var lib = Fingerprints.Shared;
            total = lib.Entries.Count;

            // 本卷已有的精确规则。**键要先去掉盘符**：规则存的是绝对路径
            // （c:\program files），指纹条目的 k 是卷内相对路径（program files）——
            // 直接比会一条都对不上，用户固化过的条目照样列出来（2026-11-06 用户报的）。
            var byKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // 键（无盘符）-> 形态
            var drivePrefix = vol.ToLowerInvariant() + ":" + (char)92;

            // 本卷最新一份快照的目录路径（小写、已排序）。判「这条指纹在本卷有没有落点」用。
            // 没有快照（新库 / 没扫过这盘）时留空 —— 那时一条都不算命中，列表空着是对的。
            List<string>? paths = null;
            HashSet<string>? pathSet = null;

            var db = dbPath ?? DefaultDb();
            if (File.Exists(db))
            {
                using var store = Store.Open(db);
                foreach (var rule in store.ReadAppMapRules(vol))
                {
                    // **通配规则也收**（2026-11-06 用户报）。原先跳过，理由是「一条压一片，
                    // 跟单条指纹对不上号」—— 但指纹库里那些 AppX 条目本身就是通配
                    // （program files\windowsapps\microsoft.bingweather_*），
                    // 用户从指纹页固化出来的规则键是**原样复制的同一个模式串**，
                    // 两边字符串相等就说明是同一条。跳过的话，固化完的条目永远列在这里、
                    // 保存成功也不消失，重启还在（实测 8 条 AppX 条目全中）。
                    var rel = rule.Key.StartsWith(drivePrefix, StringComparison.OrdinalIgnoreCase)
                        ? rule.Key[drivePrefix.Length..]
                        : rule.Key;
                    byKey[rel] = rule.Form;
                }

                var snap = store.LatestDoneSnapshotIdForVolume(vol);
                if (snap is not null)
                {
                    paths = store.ReadSnapshotPaths(snap.Value);
                    pathSet = new HashSet<string>(paths, StringComparer.Ordinal);
                }
            }

            // 规则盖住了哪些指纹条目，**先摊平成一张表**：规则十几条、条目 283 条，
            // 摊一次之后主循环里只剩一次 Contains，不用每个条目再沿父路径回溯。
            // （原先那条 while(true) 实测总共只要 1 ms —— 这一页真正的开销是打开数据库 52 ms，
            //  这里改成摊平是为了读起来直，不是为了快。）
            // 条目键里的 <user> 要先展开成真实用户名，才能跟规则键比：规则键是真实路径
            // （migration 020 之后），条目键是跨机器形式。不展开的话固化过的条目一条都不会
            // 被排除，而前端 fpRuleKey 展开后又能认出它们 —— 结果是「列出来并且全标着已固化」
            // （2026-11-09 用户报的）。显示仍用原始键，跨机器语义不变。
            var userName = Panz.Core.Rules.Fingerprint.PathCanon.LocalUserName();
            // 展开成小写：下面要跟快照路径（`ReadSnapshotPaths` 统一转小写）逐字比，
            // 而用户名本身可能是大写开头。covered 那边用 OrdinalIgnoreCase，小写不影响。
            string Flat(string key) => key.Replace(
                Panz.Core.Rules.Fingerprint.PathCanon.UserToken, userName,
                StringComparison.OrdinalIgnoreCase).ToLowerInvariant();

            /* 这条指纹在本卷有没有落点。
               精确条目查哈希表；通配条目取 * / ? 之前的字面前缀，在排好序的路径表里二分，
               只扫落在前缀下的那几条 —— 63 条 AppX 通配的前缀精确到包名，候选通常 0~2 条。
               直接拿 8.9 万个目录逐条 Match 是几百万次调用，这一页会从「几十毫秒」变成「几秒」。 */
            bool Hits(string rel)
            {
                if (pathSet is null || paths is null || rel.Length == 0)
                    return false;

                var full = drivePrefix + rel;

                // `{*}` 是 <c>PathCanon</c> 的 GUID 占位，**不是通配符**（见 FingerprintDb.HasWildcard）：
                // 输入路径和条目键过同一套规范化，两边都变成字面 `{*}` 走精确字典。
                // 但路径表里存的是真实 GUID，精确比对永远不中 —— 这里换成 `*` 当通配处理，
                // 代价是会顺带吃掉同前缀的兄弟段。库里只有一条这种（intel package cache）。
                var probe = full.Replace("{*}", "*", StringComparison.Ordinal);

                var cut = probe.IndexOf('*');
                var q = probe.IndexOf('?');
                if (q >= 0 && (cut < 0 || q < cut)) cut = q;

                if (cut < 0)
                    return pathSet.Contains(full);

                var prefix = cut == 0 ? drivePrefix : probe[..cut];

                int lo = 0, hi = paths.Count;
                while (lo < hi)
                {
                    var mid = (lo + hi) >> 1;
                    if (string.CompareOrdinal(paths[mid], prefix) < 0) lo = mid + 1;
                    else hi = mid;
                }

                for (var i = lo; i < paths.Count; i++)
                {
                    var p = paths[i];
                    if (!p.StartsWith(prefix, StringComparison.Ordinal)) break;
                    if (PathGlob.IsMatch(p, probe)) return true;
                }
                return false;
            }

            var entryKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in lib.Entries)
                entryKeys.Add(Flat(entry.Key));

            var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rule in byKey)
            {
                // 条目自己就有规则：什么形态都算（这条路径已经不是指纹说了算）
                if (entryKeys.Contains(rule.Key))
                    covered.Add(rule.Key);

                // 容器（wide）往下不盖：子目录本来就要各自判，指纹条目还有用
                if (rule.Value.Equals("wide", StringComparison.OrdinalIgnoreCase))
                    continue;

                // 通配规则只做上面那条「完全相同」，不做前缀扩散 ——
                // 它的键里带 * / ?，拼上反斜杠当前缀去 StartsWith 匹配不到任何东西，
                // 真按模式去展开又会把整片 AppX 条目都算成「被盖住」。
                if (rule.Key.IndexOf('*') >= 0 || rule.Key.IndexOf('?') >= 0)
                    continue;

                var prefix = rule.Key + (char)92;
                foreach (var entry in lib.Entries)
                {
                    if (Flat(entry.Key).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        covered.Add(Flat(entry.Key));
                }
            }

            foreach (var entry in lib.Entries)
            {
                if (!VolumeApplies(entry.Volume, vol, lib.SystemDrive))
                    continue;

                // 这台机器上没装的东西不列：出厂知识再有道理，目录不存在就是噪音。
                if (!Hits(Flat(entry.Key)))
                    continue;

                hit++;

                if (covered.Contains(Flat(entry.Key)))
                {
                    excluded++;
                    continue;
                }

                items.Add((entry.Key,
                    entry.Key.Contains('*') || entry.Key.Contains('?'),
                    entry.Form, entry.App, entry.Category, entry.Note, entry.Score));
            }

            items.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
            // 一行汇总：「用户报了条目没被顶掉」时看这个就知道是比对没命中还是根本没固化。
            // 耗时也带上 —— 这一页现在会读一次快照目录（8.9 万行），变慢了第一个怀疑它。
            Core.Diagnostics.ErrorLog.Note("rules-fplib",
                $"vol={vol} 库 {total} / 命中 {hit} / 已有规则 {byKey.Count} / 被规则盖住 {excluded} / 列出 {items.Count} / {clock.ElapsedMilliseconds}ms");
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("rules-fplib", ex);
            error = ex.Message;
        }

        var sb = new StringBuilder(1024 + items.Count * 200);
        sb.Append("{\"volume\":").Append(JsonText.Quote(vol))
          // 本机用户名：页面固化指纹时要把键里的 <user> 展开成它（2026-11-09）。
          // 不展开的话存下去的是条规则表永远匹配不上的死规则。
          .Append(",\"userName\":").Append(JsonText.Quote(Panz.Core.Rules.Fingerprint.PathCanon.LocalUserName()))
          .Append(",\"total\":").Append(JsonText.Int(total))
          .Append(",\"hit\":").Append(JsonText.Int(hit))
          .Append(",\"excluded\":").Append(JsonText.Int(excluded))
          .Append(",\"count\":").Append(JsonText.Int(items.Count))
          .Append(",\"items\":[");

        for (var i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"key\":").Append(JsonText.Quote(it.Key))
              .Append(",\"pattern\":").Append(JsonText.Bool(it.Pattern))
              .Append(",\"form\":").Append(JsonText.Quote(it.Form))
              .Append(",\"app\":").Append(JsonText.Quote(it.App))
              .Append(",\"cat\":").Append(JsonText.Quote(it.Cat))
              .Append(",\"note\":").Append(JsonText.Quote(it.Note))
              .Append(",\"score\":").Append(JsonText.Int(it.Score))
              .Append('}');
        }

        sb.Append(']');
        if (error is not null) sb.Append(",\"error\":").Append(JsonText.Quote(error));
        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>指纹条目的 <c>vol</c> 是不是对这个卷生效（<c>any</c> 恒真，<c>sys</c> 只认系统盘）。</summary>
    private static bool VolumeApplies(string entryVolume, string vol, string systemDrive)
        => entryVolume.Equals("any", StringComparison.Ordinal)
           || (entryVolume.Equals("sys", StringComparison.Ordinal)
               && systemDrive.Length > 0
               && vol.Equals(systemDrive, StringComparison.OrdinalIgnoreCase));

    private static string Str(JsonNode? node)
    {
        try
        {
            return node is null ? string.Empty : node.GetValue<string>() ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;    // 存的不是字符串（页面不会这么发，但别为一个字段炸掉整批）
        }
    }

    private static List<RuleChange> ReadRuleChanges(JsonNode? node)
    {
        var list = new List<RuleChange>();
        if (node is not JsonArray arr)
            return list;

        foreach (var item in arr)
        {
            if (item is not JsonObject o)
                continue;

            var key = NormalizeKey(Str(o["key"]));
            var prevKey = NormalizeKey(Str(o["prevKey"]));
            var st = Str(o["st"]).ToLowerInvariant();
            if (st is not ("new" or "edit" or "del"))
                st = "edit";

            var prevPattern = o["prevPattern"] is JsonNode pp
                ? pp.GetValueKind() == System.Text.Json.JsonValueKind.True
                : LooksLikePattern(prevKey);

            list.Add(new RuleChange(
                st, key, LooksLikePattern(key), Str(o["form"]).Trim().ToLowerInvariant(),
                Str(o["app"]).Trim(), Str(o["cat"]).Trim(), Str(o["note"]).Trim(),
                prevKey, prevPattern,
                o["auto"] is JsonNode au && au.GetValueKind() == System.Text.Json.JsonValueKind.True));
        }

        return list;
    }

    private static List<CatChange> ReadCatChanges(JsonNode? node)
    {
        var list = new List<CatChange>();
        if (node is not JsonArray arr)
            return list;

        foreach (var item in arr)
        {
            if (item is not JsonObject o)
                continue;

            var st = Str(o["st"]).ToLowerInvariant();
            if (st is not ("new" or "edit" or "del"))
                continue;           // 不认识的改动直接忽略，别把整批挡下来

            list.Add(new CatChange(st, Str(o["name"]).Trim(), Str(o["from"]).Trim()));
        }

        return list;
    }

    private static List<PendChange> ReadPendingChanges(JsonNode? node)
    {
        var list = new List<PendChange>();
        if (node is not JsonArray arr)
            return list;

        foreach (var item in arr)
        {
            if (item is not JsonObject o)
                continue;

            var st = Str(o["st"]).ToLowerInvariant();
            if (st is not ("confirm" or "edit" or "del"))
                continue;

            // 原始路径要保住大小写：pending_items 里存的是扫描时的样子，
            // 删的时候靠 NOCASE + rtrim 匹配，但传个已经小写的值过去也不算错。
            var rawPath = Str(o["path"]).Trim();
            var key = Str(o["key"]).Trim();
            if (rawPath.Length == 0) rawPath = key;
            if (key.Length == 0) key = rawPath;

            list.Add(new PendChange(
                st, rawPath, key, Str(o["form"]).Trim().ToLowerInvariant(),
                Str(o["app"]).Trim(), Str(o["cat"]).Trim(), Str(o["note"]).Trim()));
        }

        return list;
    }

    /// <summary>一条待复核的「形态/主体/分类」摘要，只用在报错文案里。</summary>
    private static string PendLabel(PendChange p)
        => $"{p.Form}/{p.App}/{p.Cat}";

    /// <summary>
    /// 把页面攒的一批改动一个事务写完。**校验全部通过才动手**，任何一条不过就整批不落库
    /// —— 半批写进去比一条没写更糟：界面已经 reload 成新数据，用户根本不知道哪几条生效了。
    ///
    /// 顺序：分类 ← 规则 ← 悬空引用检查。分类先走，是因为规则行引用的可能是同一批新加/改名的分类；
    /// 悬空检查放最后，是因为「分类和它的规则在同一批里一起删掉」是合法的，
    /// 中途判会误杀。
    ///
    /// **自动归档的「确认」也走这里**：页面上只是把那一行标成待保存，保存时作为一条
    /// `st=edit` 的规则原样重存 —— 内容不变，`source` 落回 `manual`（UpsertAppMapRule
    /// 的默认值）。以前有一条即时写库的 `ConfirmAutoRule`，点一下行就从列表里消失，
    /// 想反悔也没机会，而且它绕开了这里的事务和校验，两条入口迟早写出不一样的结果。
    /// </summary>
    public static (bool Ok, string Text) ApplyBatch(string? dbPath, JsonObject msg)
    {
        var vol = NormalizeVolume(msg["volume"]?.GetValue<string>());
        var ruleChanges = ReadRuleChanges(msg["rules"]);
        var catChanges = ReadCatChanges(msg["cats"]);
        var pendChanges = ReadPendingChanges(msg["pending"]);

        if (ruleChanges.Count == 0 && catChanges.Count == 0 && pendChanges.Count == 0)
            return (false, "没有要保存的改动");

        try
        {
            var db = dbPath ?? DefaultDb();
            if (!File.Exists(db))
                return (false, "数据库还不存在，先扫一次盘");

            using var store = Store.Open(db);

            // ---- 校验（先算「改完之后的分类集合」，用它判 cat 是否存在） ----
            var catSet = new HashSet<string>(store.ReadAppMapCategories(), StringComparer.Ordinal);
            foreach (var c in catChanges)
            {
                switch (c.St)
                {
                    case "new":
                        if (c.Name.Length == 0) return (false, "分类名不能为空");
                        if (!catSet.Add(c.Name))
                            return (false, $"分类「{c.Name}」已经存在");
                        break;

                    case "edit":
                        if (c.Name.Length == 0) return (false, "新分类名不能为空");
                        if (Panz.Core.Rules.AppMapSeed.IsBuiltinCategory(c.From))
                            return (false, $"「{c.From}」是内置分类，不能改名 —— 推导的关键词表、路径表、"
                                + "卷级公理都按这些名字输出类别，改了名它们会静默判成「其他」。要新类目请用「新增」。");
                        if (!catSet.Remove(c.From))
                            return (false, $"没找到分类「{c.From}」");
                        if (!catSet.Add(c.Name))
                            return (false, $"分类「{c.Name}」已经存在");
                        break;

                    case "del":
                        if (Panz.Core.Rules.AppMapSeed.IsBuiltinCategory(c.Name))
                            return (false, $"「{c.Name}」是内置分类，不能删除 —— 判据要按这个名字归类，"
                                + "删掉之后命中它的应用全都会变成「其他」。");
                        if (!catSet.Remove(c.Name))
                            return (false, $"没找到分类「{c.Name}」");
                        break;
                }
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in ruleChanges)
            {
                if (r.St == "del")
                    continue;

                if (r.Key.Length == 0)
                    return (false, "路径/模式不能为空");
                if (!Forms.Contains(r.Form))
                    return (false, $"形态不认识：{r.Form}");
                if (!seen.Add(r.Key + "\u0001" + (r.IsPattern ? "1" : "0")))
                    return (false, $"同一批里有两行路径重复：{r.Key}");

                if (r.Form != "app")
                    continue;
                if (r.App.Length == 0)
                    return (false, $"「{r.Key}」是主体形态，必须填主体名");
                if (r.Cat.Length == 0)
                    return (false, $"「{r.Key}」是主体形态，必须选分类");
                if (!catSet.Contains(r.Cat))
                    return (false, $"分类「{r.Cat}」不在分类表里");
            }

            // 待复核项：确认/编辑都要落成一条规则，所以校验口径跟规则完全一样。
            // 只丢弃（del）不需要校验 —— 删掉一条本来就不生效的记录。
            foreach (var pc in pendChanges)
            {
                if (pc.St == "del")
                    continue;

                var pendKey = NormalizeKey(pc.Key);
                if (pendKey.Length == 0)
                    return (false, "待复核项缺路径");
                // 待定项（形态还没判出来的）不能直接确认 —— 页面已经不给这颗按钮，
                // 这里挡的是旧页面 / 脚本直接发过来的。原来会掉进下面那句
                // 「形态不认识：」后面跟个空串，看着像 bug。
                if (pc.Form.Length == 0)
                    return (false, $"「{pendKey}」还没选形态（主体 / 容器 / 杂项）");
                if (!Forms.Contains(pc.Form))
                    return (false, $"形态不认识：{pc.Form}");
                if (pc.Form != "app")
                    continue;
                if (pc.App.Length == 0)
                    return (false, $"「{pendKey}」是主体形态，必须填主体名");
                if (pc.Cat.Length == 0)
                    return (false, $"「{pendKey}」是主体形态，必须选分类");
                if (!catSet.Contains(pc.Cat))
                    return (false, $"分类「{pc.Cat}」不在分类表里");
            }

            // 多条待复核会收敛成同一条通配规则：同一个 AppX 包的 x64 / x86 两个目录，
            // 转出来都是 `windowsapps\<包名>_*`。分两次 upsert 就是后写覆盖前写 ——
            // 面板上点确认两条，规则表里只会剩一条，内容取决于写入顺序，静默出错。
            // 所以先归并：内容一致就合成一条，不一致就在这里打回，让人自己改成一致。
            var pendWrites = new List<PendChange>(pendChanges.Count);
            var pendSlots = new Dictionary<string, PendChange>(StringComparer.Ordinal);
            foreach (var pc in pendChanges)
            {
                pendWrites.Add(pc);
                if (pc.St == "del")
                    continue;

                var slotKey = NormalizeKey(pc.Key) + "\u0001"
                    + (LooksLikePattern(NormalizeKey(pc.Key)) ? "1" : "0");
                if (!pendSlots.TryGetValue(slotKey, out var first))
                {
                    pendSlots[slotKey] = pc;
                    continue;
                }

                // Note 不参与比较：两条待复核的备注本来就是各自推导写的，合并时留第一条的就行。
                if (first.Form != pc.Form
                    || !string.Equals(first.App, pc.App, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(first.Cat, pc.Cat, StringComparison.Ordinal))
                {
                    return (false,
                        $"有好几条待复核会合并成同一条通配规则，但「{NormalizeKey(pc.Key)}」上的"
                        + $"形态或主体不一致（{PendLabel(first)} / {PendLabel(pc)}）——"
                        + "先打开这两条改成一致，再一起确认");
                }
            }

            // ---- 写 ----
            var added = 0;
            var edited = 0;
            var autoConfirmed = 0;
            var deleted = 0;
            var catAdded = 0;
            var catRenamed = 0;
            var catDeleted = 0;
            var pendConfirmed = 0;
            var pendDropped = 0;
            var coveredDropped = 0;   // 被本批落下的通配规则盖住、顺手清掉的待复核行
            var synced = 0;

            // 本批要落下的通配规则会把 pending 里一批行变成「已经有归属」——
            // 不清的话，「先不重建」这条路上它们会一直挂着：页面上明明并掉了，
            // 重开一次又原样冒出来，点确认还会撞上同一条规则（2026-11-20 用户定）。
            //
            // **必须在开事务之前算**：ReadPendingAll 不带事务参数，
            // 事务内调它会抛「command requires a transaction」。
            var wild = new List<string>();
            foreach (var pc in pendWrites)
            {
                if (pc.St == "del") continue;
                var k = NormalizeKey(pc.Key);
                if (LooksLikePattern(k)) wild.Add(k);
            }
            foreach (var r in ruleChanges)
            {
                if (r.St == "del" || !r.IsPattern) continue;
                wild.Add(r.Key);
            }

            var coveredPaths = new List<string>();
            if (wild.Count > 0)
            {
                // 本批点过名的路径不再参与下面的匹配：删第二次是 0 行，
                // 留着只会让「并入 N 条」这个数字虚高。
                var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pc in pendWrites)
                    if (pc.Path.Length > 0) touched.Add(pc.Path);

                foreach (var row in store.ReadPendingAll())
                {
                    // pending_items 没有卷列，按盘符前缀筛 —— 跟 AutoClassify.PendingOf 同口径
                    if (row.Path.Length < 2 || row.Path[1] != ':') continue;
                    if (char.ToUpperInvariant(row.Path[0]) != vol[0]) continue;
                    if (touched.Contains(row.Path)) continue;

                    var low = row.Path.ToLowerInvariant();
                    foreach (var w in wild)
                    {
                        if (Panz.Core.Rules.PathGlob.IsMatch(low, w)) { coveredPaths.Add(row.Path); break; }
                    }
                }
            }

            using var tx = store.Connection.BeginTransaction();
            try
            {
                foreach (var c in catChanges)
                {
                    switch (c.St)
                    {
                        case "new":
                            if (!store.AddAppMapCategoryInTransaction(tx, c.Name))
                                return (false, $"分类「{c.Name}」已经存在");
                            catAdded++;
                            break;
                        case "edit":
                            store.RenameAppMapCategoryInTransaction(tx, c.From, c.Name);
                            catRenamed++;
                            break;
                        case "del":
                            store.DeleteAppMapCategoryInTransaction(tx, c.Name);
                            catDeleted++;
                            break;
                    }
                }

                // 先删后写：改过路径的规则要清掉旧主键，否则库里留一条永远命中不了的规则
                foreach (var r in ruleChanges)
                {
                    if (r.St == "new")
                        continue;

                    var prevKey = r.PrevKey.Length > 0 ? r.PrevKey : r.Key;
                    var prevPattern = r.PrevKey.Length > 0 ? r.PrevPattern : r.IsPattern;

                    if (r.St == "del")
                    {
                        deleted += store.DeleteAppMapRuleInTransaction(tx, vol, prevKey, prevPattern);
                        continue;
                    }

                    if (prevKey != r.Key || prevPattern != r.IsPattern)
                        store.DeleteAppMapRuleInTransaction(tx, vol, prevKey, prevPattern);
                }

                foreach (var r in ruleChanges)
                {
                    if (r.St == "del")
                        continue;

                    // wide / nonapp 不记应用与类别；AppMap 那边也会忽略，这里先清掉，
                    // 免得库里留下一列看着像生效但其实没用的值。
                    var isApp = r.Form == "app";
                    store.UpsertAppMapRuleInTransaction(
                        tx, vol, r.Key, r.IsPattern, r.Form,
                        isApp && r.App.Length > 0 ? r.App : null,
                        isApp && r.Cat.Length > 0 ? r.Cat : null,
                        r.Note.Length > 0 ? r.Note : null);

                    if (r.St == "new") added++;
                    else if (r.FromAuto) autoConfirmed++;
                    else edited++;
                }

                // 待复核：确认 / 改过后确认 = 写一条规则 + 把这条从 pending 抹掉；
                // 直接丢弃 = 只抹掉。两者必须在同一个事务里 —— 分开做会出现
                // 「规则写进去了、待复核还挂着」或者相反，用户看两次都是错的。
                var writtenPend = new HashSet<string>(StringComparer.Ordinal);
                foreach (var pc in pendWrites)
                {
                    // 按路径删、跨所有快照：同一条目录在每份快照里都有一行，
                    // 只删当期那份的话，下次合并读取它会再从旧快照里冒出来。
                    if (pc.St == "del")
                    {
                        pendDropped += store.DeletePendingByPathInTransaction(tx, pc.Path);
                        continue;
                    }

                    var pendKey = NormalizeKey(pc.Key);
                    var pendIsApp = pc.Form == "app";

                    // 归并到同一条通配键的只写一次（上面已经校验过内容一致）。
                    var slot = pendKey + "\u0001" + (LooksLikePattern(pendKey) ? "1" : "0");
                    if (writtenPend.Add(slot))
                    {
                        store.UpsertAppMapRuleInTransaction(
                            tx, vol, pendKey, LooksLikePattern(pendKey), pc.Form,
                            pendIsApp && pc.App.Length > 0 ? pc.App : null,
                            pendIsApp && pc.Cat.Length > 0 ? pc.Cat : null,
                            pc.Note.Length > 0 ? pc.Note : null);
                        pendConfirmed++;
                    }

                    // **合并掉的那条也要删**：规则不重写，但它的待办必须消掉 ——
                    // 规则已经生效、列表里还挂着一条点不掉的项，用户只会以为保存失败。
                    store.DeletePendingByPathInTransaction(tx, pc.Path);
                }

                // 被这批通配盖住的待复核行：跟规则写入同一个事务，要么都生效要么都不生效。
                foreach (var path in coveredPaths)
                    coveredDropped += store.DeletePendingByPathInTransaction(tx, path);

                // 分类跟着**主体**走，不是跟着某一条路径走：这一批里给了「主体 + 分类」的，
                // 把其他卷 / 其他路径上同名主体的规则一起改过来。不改的话，同一个应用
                // 在面板上会同时出现在两个类别里，看着像数据错了。
                // 同批里同一个主体给了两个分类时**以最后一条为准**（页面上不可能这么发，
                // 规则行 + 确认行撞名时会走到，取后写入的那条跟写库顺序一致）。
                var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in ruleChanges)
                {
                    if (r.St == "del" || r.Form != "app" || r.App.Length == 0 || r.Cat.Length == 0)
                        continue;
                    wanted[r.App] = r.Cat;
                }
                foreach (var pc in pendChanges)
                {
                    if (pc.St == "del" || pc.Form != "app" || pc.App.Length == 0 || pc.Cat.Length == 0)
                        continue;
                    wanted[pc.App] = pc.Cat;
                }

                foreach (var pair in wanted)
                    synced += store.SyncAppCategoryInTransaction(tx, pair.Key, pair.Value);

                // 悬空引用：删分类时把还引用它的规则留下了 ⇒ 整批回滚
                var dangling = store.DanglingCategoryRefs(tx);
                if (dangling.Count > 0)
                {
                    tx.Rollback();
                    var first = dangling[0];
                    return (false, dangling.Count == 1
                        ? $"分类「{first.Cat}」还有 {first.Count} 条规则在用，先把它们改到别的分类"
                        : $"有 {dangling.Count} 个分类还被规则引用（最多的是「{first.Cat}」，{first.Count} 条），不能删");
                }

                tx.Commit();
            }
            catch
            {
                try { tx.Rollback(); } catch (Exception) { /* 已经回滚过就别再抛 */ }
                throw;
            }

            var parts = new List<string>();
            if (added > 0) parts.Add($"新增 {added}");
            if (edited > 0) parts.Add($"修改 {edited}");
            if (autoConfirmed > 0) parts.Add($"确认自动判定 {autoConfirmed}");
            if (deleted > 0) parts.Add($"删除 {deleted}");
            if (synced > 0) parts.Add($"同步同主体分类 {synced} 条");
            if (catAdded > 0) parts.Add($"新分类 {catAdded}");
            if (catRenamed > 0) parts.Add($"改名分类 {catRenamed}");
            if (catDeleted > 0) parts.Add($"删分类 {catDeleted}");
            if (pendConfirmed > 0) parts.Add($"确认 {pendConfirmed}");
            if (pendDropped > 0) parts.Add($"丢弃待复核 {pendDropped}");
            if (coveredDropped > 0) parts.Add($"并入 {coveredDropped} 条被通配覆盖的待复核");

            return (true, "已保存：" + (parts.Count > 0 ? string.Join(" / ", parts) : "无实际变化"));
        }
        catch (Exception ex)
        {
            Core.Diagnostics.ErrorLog.Report("rules-apply", ex);
            return (false, "保存失败：" + ex.Message);
        }
    }
}
