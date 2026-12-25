using System.Globalization;
using System.Text;
using System.Text.Json;
using Panz.Core.Evidence;

namespace Panz.Core.Store;

/// <summary>
/// 给模型的「快照材料」和概述文件的读写。
///
/// 材料**不另算一遍**：直接解析 <see cref="DashboardExport.BuildSnapshot"/> 的产物，
/// 字段口径与面板完全一致。自己再算一份 diff 就会两处算岔 —— PS 版的注释里
/// 明确记过这个坑（2026-10-16 之前摘要自己算过一份，和面板对不上）。
/// 代价是多解析一次几 MB 的 JSON，一次性操作，几十毫秒。
/// </summary>
public static class SummaryDigest
{
    private const int TopDirs = 15;
    private const int TopApps = 12;
    private const int TopGone = 8;

    public static string Build(Store store, long snapshotId) => Build(store, snapshotId, 0, out _);

    /// <param name="compareId">
    /// 对比基线：0 = 同链上一份（缺省），大于 0 = 面板上选的那份更早的快照。
    /// </param>
    /// <param name="resolvedCompareId">
    /// 实际用上的基线 id（0 = 没有基线）。概述文件按「当前id_基线id」命名，
    /// 调用方拿它拼文件名 —— 自己再算一遍会跟这里的解析口径分家。
    /// </param>
    public static string Build(Store store, long snapshotId, long compareId, out long resolvedCompareId)
    {
        var json = DashboardExport.BuildSnapshot(store, snapshotId, compareId: compareId);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        resolvedCompareId = root.TryGetProperty("cmp", out var cmpEl)
                            && cmpEl.ValueKind == JsonValueKind.Number
                            && cmpEl.TryGetInt64(out var cmpId)
            ? cmpId
            : 0;

        var latest = root.GetProperty("latest");
        var diff = root.GetProperty("diff");

        // 目录树去重合计看 `latest.rootAlloc`（卷根那一行的 alloc），硬链接合计看 `linkTotal`。
        // 以前这里是去 `latest.dirs` 里找卷根行 —— dirs 有 15 MB，走的是 BuildDirsJson 那条
        // 单独的通道，**从来不在 latest 里**，所以这两个值一直是 0。模型拿到 dirAlloc=0，
        // hidden 看上去就等于整个已用，怎么解释都对不上（2026-11-27 才发现）。
        var dirAlloc = Long(latest, "rootAlloc");
        var linkAlloc = Long(latest, "linkTotal");

        var sb = new StringBuilder(1 << 15);
        sb.Append("{\"stamp\":").Append(Str(root, "stamp"));

        // ---- 卷级 ----
        // **体量一律给文字，不给字节**。模型自己换算会错，而且错得看不出：
        // 实测把 129,912,639,488 写成「129.9 GB」（按 10 亿算），面板是 120.99 GB。
        // 另外 2026-11-27 那次「预留存储被加到两个变化量上」也说明：材料里凡是能相加的
        // 数，它就会试着加。只给结论，它就没有拼装的余地。
        sb.Append(",\"volume\":{");
        sb.Append("\"totalText\":").Append(Quote(Human(Long(latest, "total"), signed: false)));
        sb.Append(",\"availText\":").Append(Quote(Human(Long(latest, "avail"), signed: false)));
        sb.Append(",\"usedText\":").Append(Quote(Human(Long(latest, "used"), signed: false)));
        // 用 NullableHuman：第一份快照没有对比基线，这里必须给 null。
        // 折成 0 的话模型看到的是「已用变化 0」，跟页面上的「—」对不上。
        sb.Append(",\"usedDeltaText\":").Append(NullableHuman(diff, "usedDelta"));
        // 目录树合计的变化（Σ 自身变化）。跟面板「目录树合计」卡上那个变化徽标同一个数
        // （2026-11-17 起「目录树变化」不再单独占一张卡，并入合计卡）；
        // 概述里引用它时才对得上卡片，别让它自己拿 topGrown 去加。
        sb.Append(",\"dirDeltaText\":").Append(NullableHuman(diff, "treeDelta"));
        sb.Append(",\"dirAllocText\":").Append(Quote(Human(dirAlloc, signed: false)));
        sb.Append(",\"linkText\":").Append(Quote(Human(linkAlloc, signed: false)));
        // 预留存储**不进材料**。2026-11-27 加过一次 reserved / reservedPrev，结果模型把它
        // 加到两个变化量上：`盘整体涨 +1.21 GB`（实际 1.18）`目录树 +1.22 GB`（实际 1.19），
        // 各多出正好 36.7 MB。差额里确实可能夹着它（几十 MB 级），提示词里用文字交代，不给数。
        sb.Append(",\"fileCount\":").Append(Long(latest, "fileCount"));
        sb.Append(",\"dirCount\":").Append(Long(latest, "dirCount"));
        sb.Append(",\"cloudText\":").Append(Quote(Human(Long(latest, "cloudBytes"), signed: false)));
        sb.Append(",\"vssText\":").Append(Quote(Human(Long(latest, "vssUsed"), signed: false)));
        sb.Append(",\"deniedCount\":").Append(Long(latest, "deniedCount"));
        sb.Append(",\"scanSec\":").Append(Long(latest, "scanSec"));
        sb.Append('}');

        // ---- 隐藏（卷级 used − 目录树去重合计 − NTFS 元数据 − 预留存储）----
        // 恒等式：used = dirAlloc + metaBytes + reserved + hidden.cur（四块加起来正好是卷已用）。
        // hiddenCur 由 DashboardExport.Hidden() 算，**元数据和预留都已经减过** ——
        // 所以材料里这个数就是面板「隐藏的目录 / 大小」卡上那个，不含已量到的元数据。
        // 差额就是 hidden 的变化，这里是唯一的口径出口。体量同样只给文字。
        sb.Append(",\"hidden\":{\"prevText\":").Append(NullableHuman(diff, "hiddenPrev", signed: false))
          .Append(",\"curText\":").Append(Quote(Human(Long(diff, "hiddenCur"), signed: false))).Append('}');

        // ---- 应用 / 类别：按变化量取前 N，同时把「占用最大」的也带上 ----
        // 只按变化排，第一份快照（全 0）就什么都拿不到；只按占用排，又看不到变化。
        //
        // **从根读，不是从 latest 读**：apps / cats 的 d 依赖基线，属于 BuildTail 那一段，
        // 跟 `diff` 同级挂在根上（见 DashboardExport.BuildPart 的注释）。以前这里读
        // `latest.apps`，结果永远是空数组 —— 材料里一个主体都没有，模型只能靠路径猜
        // 「这是哪个应用的缓存」（2026-11-26 才发现，一直在错）。
        AppendGroup(sb, "apps", root, "apps", TopApps);
        AppendGroup(sb, "cats", root, "cats", TopApps);

        // ---- 目录级变化（自身口径）----
        // 从 diff.nodes 里现排：宿主已经不再单独发 grown / shrunk 两个截断列表，
        // 而 nodes 是**最上层**有变化的目录（非新增有变化 + 最上层新增；本机实测 1k 出头），
        // 排一下只要几十微秒。新增目录的子孙被宿主裁掉了，**不再单列在这里**（口径已确认）：
        // 整棵新增子树的变化看它的最上层那条（topNew）；明细归页面按新增祖先继承。
        // AppendDirs 按 own 正负过滤：最上层新增里 own=0 的（第 4 位 1）两边都不收，跟以前一致。
        AppendDirs(sb, "topGrown", diff, true, TopDirs);
        AppendDirs(sb, "topShrunk", diff, false, TopDirs);

        // ---- 首见目录：nodes 里第 4 项为 1 的那些（只含最上层新增）----
        // 按 |自身变化| 降序取前 N：排序放这边是为了让「首见」里先出现体量大，
        // 而不是按目录树遍历顺序（那会先冒出 C:// 附近的浅层目录，参考价值低）。
        // 0 占用的最上层新目录（own=0）也在这批里，按 |own| 排自然靠后，前 N 有条数上限。
        sb.Append(",\"topNew\":[");
        {
            var fresh = new List<(string Path, long Own, long Total)>();
            if (diff.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in nodes.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() < 4) continue;
                    if (Long(item[3]) != 1) continue;
                    fresh.Add((item[0].GetString() ?? string.Empty, Long(item[1]), Long(item[2])));
                }
            }
            fresh.Sort(static (a, b) => Math.Abs(b.Own).CompareTo(Math.Abs(a.Own)));

            var newCount = Math.Min(TopDirs, fresh.Count);
            for (var i = 0; i < newCount; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"p\":").Append(Quote(fresh[i].Path))
                  .Append(",\"dText\":").Append(Quote(Human(fresh[i].Own)))
                  .Append(",\"tText\":").Append(Quote(Human(fresh[i].Total))).Append('}');
            }
        }
        sb.Append(']');

        // ---- 整块删掉的目录 ----
        // 字段叫 `freed` 而不是 `alloc`：这批路径**在这份快照里已经不存在**，
        // 数字是已释放的占用。叫 alloc 时模型会当成「盘上还占着、可以删」，
        // 把已删目录写进清理建议（2026-11-26 实际发生：72f 已删，被和 57c 并成
        // 「两套驱动包合计 4.5GB 可删」）。
        //
        // 口径是**自身**（该目录直接文件），不是含子树 —— 72f 自身 803.8 MB、
        // 它的子目录 post-processing\72f 3.17 GB，父比子小。原来的提示词写着
        // 「含子树 / 父子数值相同」，两句都不成立，模型照做会少算一个子目录。
        // `files` 不再输出：导出那边 x[3] 是硬编码 0，给模型看等于说「0 个文件」。
        sb.Append(",\"goneTop\":[");
        var goneCount = 0;
        if (diff.TryGetProperty("gone", out var gone) && gone.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in gone.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() < 4) continue;
                if (goneCount >= TopGone) break;
                if (goneCount > 0) sb.Append(',');
                sb.Append("{\"p\":").Append(Quote(item[0].GetString() ?? string.Empty))
                  .Append(",\"freedText\":").Append(Quote(Human(Long(item[1]), signed: false))).Append('}');
                goneCount++;
            }
        }
        sb.Append(']');

        // ---- 对比区间：概述末尾要写「对比基线 A → B」，模型从这里取 ----
        sb.Append(",\"fromT\":").Append(Str(diff, "fromT"));
        sb.Append(",\"toT\":").Append(Str(diff, "toT"));
        sb.Append('}');

        return sb.ToString();
    }

    /// <summary>
    /// 从材料里取对比区间。**必须用这里的值**，不要自己拿 StartedAt 拼 ——
    /// 页面用 payload.fromT 跟 diff.fromT 比字符串，判断「概述是不是对着一张过期的基线写的」。
    /// 两边格式不一致（StartedAt 是 UTC 微秒串、diff.fromT 是本地 ISO）就会天天误报。
    /// </summary>
    public static (string FromT, string ToT) IntervalOf(string digestJson)
    {
        using var doc = JsonDocument.Parse(digestJson);
        return (StrRaw(doc.RootElement, "fromT"), StrRaw(doc.RootElement, "toT"));
    }

    /// <summary>应用 / 类别：取「变化绝对值最大」和「占用最大」的并集，各取前 N。</summary>
    private static void AppendGroup(StringBuilder sb, string key, JsonElement source, string field, int take)
    {
        sb.Append(',').Append(Quote(key)).Append(':').Append('[');

        if (!source.TryGetProperty(field, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            sb.Append(']');
            return;
        }

        var rows = new List<(string Name, long Alloc, long Delta)>(list.GetArrayLength());
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            rows.Add((StrRaw(item, "n"), Long(item, "b"), Long(item, "d")));
        }

        var picked = new List<(string Name, long Alloc, long Delta)>(take * 2);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in rows.OrderByDescending(r => Math.Abs(r.Delta)))
        {
            if (picked.Count >= take) break;
            if (seen.Add(row.Name)) picked.Add(row);
        }
        foreach (var row in rows.OrderByDescending(r => r.Alloc))
        {
            if (picked.Count >= take * 2) break;
            if (seen.Add(row.Name)) picked.Add(row);
        }

        for (var i = 0; i < picked.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"n\":").Append(Quote(picked[i].Name))
              .Append(",\"allocText\":").Append(Quote(Human(picked[i].Alloc, signed: false)))
              .Append(",\"deltaText\":").Append(Quote(Human(picked[i].Delta))).Append('}');
        }
        sb.Append(']');
    }

    /// <summary>
    /// 目录级变化前 N 条。<paramref name="positive"/> = 只收增长 / 只收缩减。
    ///
    /// 源是 <c>diff.nodes</c>（<c>[path, 自身变化, 含子树, 是否新增]</c>，最上层有变化的目录）。
    /// 里面也含「最上层新增但 own=0」的目录（第 4 位 1）；这里按 own 正负过滤，0 不进任何一边。
    /// 新增目录的子孙不在 nodes 里（宿主裁剪），所以 topGrown / topShrunk 不再单列它们。
    /// 以前读 <c>diff.grown</c> / <c>diff.shrunk</c> 两个列表，那是宿主按 own 排好截断的 ——
    /// 页面改成按主体看 Top 之后，它们只剩这一处消费者，为省两份载荷改成现排。
    ///
    /// 不再输出 <c>n</c>（子目录数）：nodes 里没有这个字段，而提示词里只引用了 <c>d</c>。
    /// </summary>
    private static void AppendDirs(StringBuilder sb, string key, JsonElement diff, bool positive, int take)
    {
        sb.Append(',').Append(Quote(key)).Append(':').Append('[');

        if (!diff.TryGetProperty("nodes", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            sb.Append(']');
            return;
        }

        var picked = new List<(string Path, long Own, long Total)>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() < 3) continue;
            var own = Long(item[1]);
            if (positive ? own <= 0 : own >= 0) continue;
            picked.Add((item[0].GetString() ?? string.Empty, own, Long(item[2])));
        }
        picked.Sort((a, b) => positive ? b.Own.CompareTo(a.Own) : a.Own.CompareTo(b.Own));

        var n = Math.Min(take, picked.Count);
        for (var i = 0; i < n; i++)
        {
            if (i > 0) sb.Append(',');
            // dText = 自身变化，tText = 含子树变化
            sb.Append("{\"p\":").Append(Quote(picked[i].Path))
              .Append(",\"dText\":").Append(Quote(Human(picked[i].Own)))
              .Append(",\"tText\":").Append(Quote(Human(picked[i].Total))).Append('}');
        }
        sb.Append(']');
    }

    private static long Long(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object
           && obj.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.Number
           && v.TryGetInt64(out var n)
            ? n
            : 0;

    /// <summary>
    /// 跟 <see cref="Long"/> 一样，但**区分「这个字段没有」和「它是 0」**，没有就写成 JSON null。
    /// 链头快照（第一份）的 usedDelta / hidden.prev 是 null，不是 0 —— 概述里要是把 null 说成 0，
    /// 会写出「从 0 变成 1.81 GB」这种自相矛盾的话（2026-11-01 实际发生过）。
    /// </summary>
    private static string NullableLong(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object
           && obj.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.Number
           && v.TryGetInt64(out var n)
            ? n.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "null";

    /// <summary>
    /// 字节 → 面板上的写法。**逐条对过 dashboard.html 的 <c>fmt()</c> / <c>signed()</c>**：
    /// 1024 进制，GB 两位小数、MB 一位、KB 整数，符号用 ASCII 的 '-'。
    /// 模型自己换算会错，而且错得看不出：129,912,639,488 被写成「129.9 GB」（按 10 亿），
    /// 面板是 120.99 GB。所以材料里只给文字，不给字节。
    /// </summary>
    private static string Human(long bytes, bool signed = true)
    {
        var abs = Math.Abs(bytes);
        string text;
        if (abs >= 1L << 30)
            text = (abs / 1073741824.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
        else if (abs >= 1L << 20)
            text = (abs / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        else if (abs >= 1L << 10)
            text = (abs / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";
        else
            text = abs.ToString(CultureInfo.InvariantCulture) + " B";

        if (!signed || bytes == 0) return text;
        return (bytes > 0 ? "+" : "-") + text;
    }

    /// <summary>同 <see cref="NullableLong"/>，但输出的是面板写法的带引号文字，没有就是 null。</summary>
    private static string NullableHuman(JsonElement obj, string name, bool signed = true)
        => obj.ValueKind == JsonValueKind.Object
           && obj.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.Number
           && v.TryGetInt64(out var n)
            ? Quote(Human(n, signed))
            : "null";

    private static long Long(JsonElement number)
        => number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out var n) ? n : 0;

    private static string Str(JsonElement obj, string name) => Quote(StrRaw(obj, name));

    private static string StrRaw(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object
           && obj.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    private static string Quote(string value) => "\"" + EvidenceFiles.Escape(value) + "\"";
}

/// <summary>
/// 概述的落盘位置：<c>%LOCALAPPDATA%\Winshir\Panz\summaries\&lt;卷&gt;\&lt;当前快照id&gt;_&lt;对比快照id&gt;.json</c>。
/// 一个文件装全部（正文 + 生成时间 + 模型名 + 对比区间）—— 页面 paintSummary 正好要这几样。
/// 不放库里：概述是「对着某一份快照写的一篇文章」，重生成直接覆盖，不需要版本历史。
///
/// **为什么名字里要带对比 id**：面板允许跟任意一份更早的快照比，
/// 同一份快照配不同基线写出来的正文完全不同（数字全变），按单个 id 存等于后写的覆盖前一份。
/// 对比 id 为 0（首份快照，没有基线）时写成 <c>&lt;id&gt;_0.json</c>，不搞两种格式。
/// </summary>
public static class SummaryStore
{
    /// <summary>概述的根目录：<c>%LOCALAPPDATA%\Winshir\Panz\summaries</c>，下面按卷分目录。</summary>
    public static string BaseDir => AppPaths.Summaries;

    public static string DirOf(string volume)
        => Path.Combine(BaseDir, (volume ?? string.Empty).ToUpperInvariant());

    /// <summary>
    /// 概述文件名（不含扩展名）：<c>当前快照id_对比快照id</c>。
    /// 对比 id 为 0 时也带一个 0 —— 两种格式并存会让「清孤儿」和「读概述」各判一套。
    /// </summary>
    public static string NameOf(long snapshotId, long compareId)
        => snapshotId.ToString(System.Globalization.CultureInfo.InvariantCulture)
           + "_"
           + (compareId > 0 ? compareId : 0).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>已经有概述文件的卷。清孤儿、迁移时用，避免把卷符写死成 C~G。</summary>
    public static IReadOnlyList<string> Volumes()
    {
        if (!Directory.Exists(BaseDir))
            return [];

        var list = new List<string>(4);
        foreach (var dir in Directory.EnumerateDirectories(BaseDir))
        {
            var name = Path.GetFileName(dir).TrimEnd(':').ToUpperInvariant();
            if (name.Length > 0) list.Add(name);
        }
        return list;
    }

    public static string PathOf(string volume, string name)
        => Path.Combine(DirOf(volume), name + ".json");

    /// <summary>读一份概述；没有就返回 null（页面据此显示空态 + 生成按钮）。</summary>
    public static string? Load(string volume, string name)
    {
        try
        {
            var path = PathOf(volume, name);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>先写临时文件再换名：生成中途被关掉也不会留下半截 JSON。</summary>
    public static void Save(string volume, string name, string json)
    {
        var dir = DirOf(volume);
        Directory.CreateDirectory(dir);
        var path = PathOf(volume, name);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// 删掉没有主（对应快照已被裁掉）的概述文件，返回删了几个。
    ///
    /// 概述放在文件里而不是库里，就得自己管这个：`PruneSnapshots` 只动库，
    /// 不管文件的话，设了快照上限之后 summaries 目录会一直涨，永远没人看也永远不删。
    ///
    /// 判据是**文件名两段 id 都得还活着**：`12_9.json` = 快照 12、对比基线 9。
    /// 只查第一段不够 —— 基线被裁掉之后，那份文件在界面上再也选不出来
    /// （下拉里没有 9 这一行，默认基线也早换成更早的一份了），读不到也删不掉，就是死文件。
    /// 第二段为 `0`（首份快照，没有基线）时不受此限：0 不是快照，永远合法。
    ///
    /// 老命名（`&lt;stamp&gt;.json` 两段但第一段不是纯数字、`&lt;id&gt;.json` 只有一段）一律算孤儿：
    /// 换口径后读不到，留着的唯一作用是占地方。
    /// </summary>
    public static int PruneOrphans(string volume, IReadOnlyCollection<string> liveIds)
    {
        var dir = DirOf(volume);
        if (!Directory.Exists(dir))
            return 0;

        var keep = new HashSet<string>(liveIds, StringComparer.Ordinal);
        var removed = 0;

        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (IsAlive(name, keep)) continue;

            try
            {
                File.Delete(file);
                removed++;
            }
            catch (IOException)
            {
                // 被占用就下次再说，删孤儿不是关键路径
            }
        }

        return removed;
    }

    /// <summary>
    /// `12_9` → 两段都必须是「仍然存在的快照 id」（第二段 `0` 除外）。
    /// 取不出两段纯数字（老命名）直接判死。
    /// </summary>
    private static bool IsAlive(string name, HashSet<string> keep)
    {
        var cut = name.IndexOf('_');
        if (cut <= 0 || cut >= name.Length - 1) return false;

        var owner = name[..cut];
        var baseline = name[(cut + 1)..];

        if (!IsDigits(owner) || !IsDigits(baseline)) return false;
        if (!keep.Contains(owner)) return false;

        // 0 = 没有对比基线（该卷第一份快照写的概述），不要求它在快照表里。
        return baseline == "0" || keep.Contains(baseline);
    }

    private static bool IsDigits(string value)
    {
        foreach (var ch in value)
            if (!char.IsAsciiDigit(ch)) return false;
        return value.Length > 0;
    }

    /// <summary>组装页面要的 payload。字段与 <c>paintSummary</c> 一一对应。</summary>
    public static string Payload(string md, string model, DateTimeOffset generatedAt, string fromT, string toT)
    {
        var sb = new StringBuilder(md.Length + 256);
        sb.Append("{\"md\":\"").Append(EvidenceFiles.Escape(md)).Append('"');
        sb.Append(",\"model\":\"").Append(EvidenceFiles.Escape(model)).Append('"');
        sb.Append(",\"generatedAt\":\"").Append(generatedAt.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)).Append('"');
        sb.Append(",\"fromT\":\"").Append(EvidenceFiles.Escape(fromT)).Append('"');
        sb.Append(",\"toT\":\"").Append(EvidenceFiles.Escape(toT)).Append('"');
        sb.Append('}');
        return sb.ToString();
    }
}
