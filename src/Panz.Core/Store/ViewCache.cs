using System.Security.Cryptography;
using System.Text;

namespace Panz.Core.Store;

/// <summary>
/// 派生视图的磁盘缓存（2026-11-15）。
///
/// 三样东西都是「快照 + 规则表」算出来的**纯派生结果**，进程一退就该留在盘上：
///   · <c>boot</c> —— 首屏那一整份 JSON（约 1 MB）。冷启动最大的开销就在这里（实测 1.2 s）；
///   · <c>snap</c> —— 单份快照 <c>{stamp, latest, apps, cats, diff}</c>（约 0.9 MB）。切快照用；
///   · <c>dirs</c> —— 全量目录行（约 14 MB）。按主体 / 按类别要的那一份。
///
/// **键必须是「全部输入」的指纹，不能只按快照 id**：
///   · 规则表一动，归属 / 应用名 / 类别全变，而快照 id 不变（重建归属时 id 也不变）；
///   · 剪掉旧快照之后「同链上一份」换了人，默认基线的 diff 跟着变；
///   · 首屏那份还带着该卷的快照列表（下拉、趋势），多扫一份就得多一行。
/// 所以键 = 版本号 + 种类 + 快照 id + 对比 id + **解析出来的基线 id** + 该卷快照指纹 + 规则表指纹。
///
/// 校验放在文件头：长度对不上（上次进程写到一半被杀）就当没有 —— 宁可重算一遍，
/// 也不能让半截 JSON 进页面。
///
/// 目录挂在 <see cref="AppPaths.Cache"/> 下（数据根之内），所以 <c>--data-dir</c> 一换，
/// 缓存跟着换，正式目录一个字节都不碰。
/// </summary>
public static class ViewCache
{
    /// <summary>
    /// 结构或口径变了就 +1。目录名带版本号，旧的一整份作废，不用逐个判断内容还对不对。
    /// <para>
    /// v2（2026-11-17）：趋势点加了 <c>r</c>（预留存储）。没升版本时页面一直读旧缓存 ——
    /// 卡片上有预留数字（<c>latest.reserved</c> 是老字段）、图上却没有那条线，看着像「数据没传到」。
    /// </para>
    /// <para>
    /// v3（2026-11-18）：diff 加了 <c>reservedPrev</c>（预留的变化要显示在卡片上）。
    /// </para>
    /// <para>
    /// v7（2026-11-18）：全量 <c>dirs</c> 的行补齐 hasKids + selfDenied（17 项）。
    /// 这份是「按主体 / 按类别」建树用的，之前只有 15 项。
    /// </para>
    /// <para>
    /// v6（2026-11-18）：<c>kids</c> / <c>ownerRows</c> 的行也带第 17 项 selfDenied 了。
    /// 之前只有首屏 <c>top</c> 带，一展开全变成浅色。
    /// </para>
    /// <para>
    /// v5（2026-11-18）：<c>den</c> 的取值改了 —— 卷根那条（「卷根散文件」）改看 SelfDenied。
    /// 值变了就得升版本，缓存里的旧值不会自己更新。
    /// </para>
    /// <para>
    /// v4（2026-11-18）：<c>apps</c> / <c>cats</c> 加了 <c>den</c>（这一组有没有读不到的目录），
    /// <c>dirs</c> 加了第 17 项 <c>selfDenied</c>。不升版本的话页面读到的还是旧缓存，
    /// 标黄一个都不出现 —— 看上去像功能没做。
    /// </para>
    /// <para>
    /// v10（2026-11-20）：<see cref="Kind.Dirs"/> 存的不再是 <c>"dirs":[…]</c> 片段，
    /// 而是整条消息 <c>{"__k":"dirs","id":N,"payload":{"dirs":[…]}}</c> ——
    /// 宿主读出来直接交给 <c>PostWebMessageAsJson</c>，省掉 15 MB 串的二次复制。
    /// 旧文件里是片段，发出去页面收不到，必须整批作废。
    /// </para>
    /// <para>
    /// v11（2026-12-07）：<c>snaps</c> 每行加了 <c>e</c>（engine）与 <c>sec</c>（扫描秒数），
    /// 面板新增「引擎 / 耗时」列；同时 delta 链定义从 (root, mode, engine) 收窄到 (root, mode)，
    /// 旧缓存里的 <c>g</c> 还是 null。不升版本 → 新列全是「—」，看着像功能没做。
    /// </para>
    /// <para>
    /// v12（2026-12-07）：<c>diff</c> 加了 <c>metaPrev</c> —— 「NTFS 元数据」卡要显示变化量。
    /// 旧缓存里没有这个键，徽标一个都不出现，同样像功能没做。
    /// </para>
    /// <para>
    /// v13（2026-12-22）：快照清单 <c>snaps</c> 每行加了 <c>note</c>（快照备注，迁移 024）。
    /// 旧缓存里没有这个字段，页面读出来全是没备注；不升版本会像功能没做。
    /// 另外快照备注改过之后，见 <c>Store.SnapshotShellKey</c>（备注指纹进 shellKey）——
    /// 备注不进缓存键的话，改完备注重启又会读到旧 boot 缓存里的旧备注。
    /// </para>
    /// </summary>
    public const int Format = 13;

    public enum Kind
    {
        /// <summary>首屏整份（dash + snap）。</summary>
        Boot,

        /// <summary>单份快照（head + cmp + latest + apps/cats + diff）。</summary>
        Snap,

        /// <summary>
        /// 整条 <c>dirs</c> 消息（<c>{"__k":"dirs","id":N,"payload":{"dirs":[…]}}</c>，
        /// 15 MB）。宿主读出来直接交给 WebView2，不做二次拼接。
        /// </summary>
        Dirs,
    }

    public static string Dir => Path.Combine(AppPaths.Cache, "v" + Format);

    /// <summary>命中 / 未命中次数。只给日志和冒烟打点用，不是线程安全的计数器。</summary>
    public static int Hits;
    public static int Misses;

    /// <summary>
    /// 算出一条缓存的文件路径。**同一份数据必须算出同一个路径，换了任何输入必须换路径**。
    /// </summary>
    /// <param name="shellKey">
    /// 只对 <see cref="Kind.Boot"/> 有意义：该卷快照表的指纹（份数 / 最大 id / 最大完成时间）。
    /// 首屏那份 JSON 里带着快照下拉和趋势线，扫完一份新的就得整份重算。
    /// </param>
    public static string Key(Store store, Kind kind, long snapshotId, long compareId, string shellKey = "")
    {
        var baseline = DashboardExport.BaselineIdOf(store, snapshotId, compareId);
        var raw = $"{Format}|{kind}|{snapshotId}|{compareId}|{baseline}|{shellKey}|{store.CacheRevision()}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..16];

        // Boot 的文件名带卷字母：它只服务「该盘最新一份」，所以**按卷各留一份**就够了。
        // 不带卷的话只能按「最近写的 3 份」收，两个盘扫几次就把对方挤掉 ——
        // 扫 D 盘之后 C 盘首屏要重算 600 ms（2026-11-18 用户报的）。
        var prefix = kind == Kind.Boot ? $"boot-{VolumeLetterOf(store, snapshotId)}" : Prefix(kind);
        return Path.Combine(Dir, $"{prefix}-{snapshotId}-{hash}.cache");
    }

    /// <summary>
    /// 读一段。没有文件 / 版本不对 / 长度对不上（写了一半）都返回 null，调用方照常现算。
    /// </summary>
    public static string? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
                bufferSize: 1 << 16);
            var head = reader.ReadLine();
            if (head is null || !head.StartsWith("PANZVIEW " + Format + " ", StringComparison.Ordinal))
                return null;

            if (!int.TryParse(head[(head.LastIndexOf(' ') + 1)..], out var length) || length <= 0)
                return null;

            var body = reader.ReadToEnd();
            return body.Length == length ? body : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 落盘。丢线程池（14 MB 那份在主线程上要几十毫秒），写失败只是下次重算，不影响功能。
    ///
    /// **写完顺手 GC**：上限只在写的时候收，不能等「下次启动」—— 一次会话里连着点十份快照，
    /// 「按主体」那份每份 14 MB，全攒着就是几百 MB（2026-11-15 自查出来的）。
    /// </summary>
    public static void Write(string path, string payload)
    {
        if (payload.Length == 0)
            return;

        // 临时名带 Guid：同一份数据有可能同时被两条流程写（启动预热 + 页面来要），
        // 共用 .tmp 名字会互相删对方的文件。
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var writer = new StreamWriter(tmp, append: false, new UTF8Encoding(false), 1 << 16))
                {
                    writer.Write("PANZVIEW ");
                    writer.Write(Format);
                    writer.Write(' ');
                    writer.Write(payload.Length);
                    writer.Write('\n');
                    writer.Write(payload);
                }

                // 同卷 rename 是原子的：读到的一定是完整的一份，不会读到半个文件
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                try { File.Delete(tmp); } catch { /* 下次 GC 收 */ }
            }

            // 刚写的那份 mtime 最新，GC 从最旧的开始删，不会误伤
            Gc();
        });
    }

    /// <summary>
    /// 收空间：每种只留最近写的几份（dirs 2 / 其余 3），外加清掉超过一小时的 .tmp。
    /// 按写入时间排序而不是按 id —— 用户常看的那几份刚写过，自然排在前面。
    ///
    /// 每次 <see cref="Write"/> 之后都跑一遍（在同一个线程池任务里，跟着写顺序），
    /// 所以磁盘占用从「会话结束后的上限」变成「随时都是上限」：
    /// 最多 3×1 MB + 3×0.95 MB + 2×14 MB ≈ 34 MB。
    /// </summary>
    public static void Gc()
    {
        try
        {
            if (!Directory.Exists(Dir))
                return;

            var all = new DirectoryInfo(Dir).GetFiles();
            foreach (var group in all.Where(f => f.Extension == ".cache").GroupBy(f => PrefixOf(f.Name)))
            {
                // boot 按卷各留 1 份（只服务该盘最新那份，历史的那份永远不会被读）；
                // dirs 大（14 MB）留 2；snap 留 3。
                var keep = group.Key.StartsWith("boot-", StringComparison.Ordinal) ? 1
                         : group.Key == "dirs" ? 2 : 3;
                foreach (var stale in group.OrderByDescending(f => f.LastWriteTimeUtc).Skip(keep))
                {
                    try { stale.Delete(); } catch { /* 正被读的那份，下次再来 */ }
                }
            }

            foreach (var tmp in all.Where(f => f.Extension == ".tmp"
                                               && f.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1)))
            {
                try { tmp.Delete(); } catch { }
            }
        }
        catch
        {
            // 缓存清理失败不算错
        }
    }

    /// <summary>
    /// 删掉**旧版本**的缓存目录（<c>v1</c> 这种）。进程内只跑一次，启动时调。
    ///
    /// <para>
    /// <see cref="Format"/> 一升，键就换了、旧目录再也不会被读 —— 但 <see cref="Gc"/> 只在
    /// 当前版本目录里收，它永远躺着：每升一次版最多多留 34 MB（2026-11-17 实测 v1 留了 29 MB）。
    /// 删的是纯派生数据，删了只是下次多花一秒重算。
    /// </para>
    /// </summary>
    public static void PruneOldVersions()
    {
        if (Interlocked.Exchange(ref _pruned, 1) == 1)
            return;

        try
        {
            var root = AppPaths.Cache;
            if (!Directory.Exists(root))
                return;

            var current = "v" + Format;
            foreach (var dir in Directory.GetDirectories(root))
            {
                if (string.Equals(Path.GetFileName(dir), current, StringComparison.OrdinalIgnoreCase))
                    continue;

                try { Directory.Delete(dir, recursive: true); }
                catch { /* 有文件正被读着就留着，下次启动还能再试 */ }
            }
        }
        catch
        {
            // 清理失败不算错
        }
    }

    private static int _pruned;

    /// <summary>
    /// 整份作废。规则表变了 / 重建了归属之后调用 —— 快照 id 不变而内容全变，
    /// 靠键区分也能挡住（规则指纹进了键），但旧文件会一直躺着，不如直接删。
    /// </summary>
    public static void Clear()
    {
        Hits = 0;
        Misses = 0;
        try
        {
            if (Directory.Exists(AppPaths.Cache))
                Directory.Delete(AppPaths.Cache, recursive: true);
        }
        catch
        {
            // 有文件正被读着就留着，下次启动还能用
        }
    }

    /// <summary>当前缓存占多少（诊断 / 冒烟用）。</summary>
    public static (int Files, long Bytes) Stat()
    {
        try
        {
            if (!Directory.Exists(Dir))
                return (0, 0);

            var files = new DirectoryInfo(Dir).GetFiles("*.cache");
            return (files.Length, files.Sum(f => f.Length));
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>快照所在卷的盘符（<c>C://</c> → <c>C</c>）；认不出来给 <c>_</c>。</summary>
    private static string VolumeLetterOf(Store store, long snapshotId)
    {
        var root = store.RootOf(snapshotId);
        return root.Length > 0 && char.IsLetter(root[0]) ? root[..1].ToUpperInvariant() : "_";
    }

    private static string Prefix(Kind kind) => kind switch
    {
        Kind.Boot => "boot",
        Kind.Snap => "snap",
        _ => "dirs",
    };

    /// <summary>
    /// 文件名里「同一类」的那一段。boot 带卷（<c>boot-C-…</c>），所以要连卷字母一起取 ——
    /// 否则两个盘的 boot 会被算成同一组，一起挤在同一份额度里。
    /// 分组键只到卷字母为止：<c>boot-C-70-…</c> 与 <c>boot-C-71-…</c> 同属 <c>boot-C</c>，
    /// 「每卷留 1 份」才真正生效（以前把快照 id 也切进分组键 = 每个快照 id 各留 1 份，永不回收）。
    /// </summary>
    internal static string PrefixOf(string fileName)
    {
        if (fileName.StartsWith("boot-", StringComparison.Ordinal))
        {
            // 新格式 boot-<卷>-<id>-<hash>：第 6 位是卷字母、第 7 位是 '-'，分组键取到卷字母（boot-C）。
            // 老格式 boot-<id>-<hash> 没有卷段，整组统一算 "boot"（额度 3，慢慢自然淘汰）。
            var hasVolume = fileName.Length > 7
                            && char.IsLetter(fileName[5])
                            && fileName[6] == '-';
            return hasVolume ? fileName[..6] : "boot";
        }

        var first = fileName.IndexOf('-');
        return first > 0 ? fileName[..first] : fileName;
    }
}
