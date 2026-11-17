using System.Text;
using System.Text.Json;
using Panz.Core.Diagnostics;
using Panz.Core.Scan;
using Panz.Core.Store;

namespace Panz.App.Platform;

/// <summary>
/// 首屏总览要的卷清单。两路数据拼起来：
///
///   · 容量 / 卷标 / 簇大小 / 型号 / 总线 / 介质 —— 直接问 Windows，实测 4 个卷合计 0.5 ms
///     （见 <see cref="VolumeInfo.Describe"/>），不需要管理员权限，也不用 WMI。
///   · 文件数 / 目录数 / 无权限 / 上次扫描耗时 —— 该卷最新一份 done 快照的 totals。
///     没扫过的卷这几项给 null，页面显示「—」，绝不编数。
///
/// 输出直接是页面 <c>__dwVolumes()</c> 的入参（数组字面量）。
/// </summary>
internal static class VolumeInventory
{
    public static string CollectJson(string? dbPath)
    {
        /* **先量卷，再碰自己的库**。打开 SQLite（WAL 模式）会在同一块盘上建 -wal / -shm，
           那一瞬间读到的「已用」比稳定时高一块 —— 顺序反了就是「卡片数字无端涨一截，
           等一下又自己回去」（2026-11-17 用户报的）。GetSpace 是纯内核调用，先取它不影响谁。 */
        var space = new Dictionary<string, (long Total, long Free)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || d.DriveType != DriveType.Fixed)
                    continue;

                var r = d.Name;
                if (r.Length < 2 || r[1] != ':')
                    continue;

                var (t, f, _) = VolumeInfo.GetSpace(r);
                if (t > 0)
                    space[r] = (t, f);
            }
        }
        catch (Exception ex)
        {
            ErrorLog.Report("volumes", ex);
        }

        IReadOnlyDictionary<string, (long Id, string StartedAt, int DurationMs, string? Totals)> byRoot;
        try
        {
            var path = dbPath ?? Panz.Core.AppPaths.Db;

            if (File.Exists(path))
            {
                using var store = Store.Open(path);
                byRoot = store.LatestDoneByRoot();
            }
            else
            {
                byRoot = new Dictionary<string, (long, string, int, string?)>();
            }
        }
        catch (Exception ex)
        {
            ErrorLog.Report("volumes", ex);
            byRoot = new Dictionary<string, (long, string, int, string?)>();
        }

        var sb = new StringBuilder(2048);
        sb.Append('[');
        var first = true;

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                // 只认固定磁盘：光驱、网络盘、RAM 盘不该出现在总览里
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    continue;

                var root = drive.Name;                          // "C:\"
                if (root.Length < 2 || root[1] != ':')
                    continue;

                var letter = root[..1].ToUpperInvariant();      // "C"
                if (!space.TryGetValue(root, out var sp) || sp.Total <= 0)
                    continue;
                var (total, free) = sp;

                // 记录每次读数之间的变化：卡片上那点无端浮动到底是「真写盘」还是「我们自己的
                // 库/缓存」，靠这行日志分辨。只记变化超过 1 MB 的，免得每次切卷都刷一行。
                NoteUsed(letter, total - free);

                var (model, bus, isHdd) = VolumeInfo.Describe(root);
                var cluster = VolumeInfo.ClusterSize(root);

                if (!first) sb.Append(',');
                first = false;

                sb.Append("{\"letter\":").Append('"').Append(letter).Append('"');
                sb.Append(",\"root\":").Append(Json(root));
                sb.Append(",\"label\":").Append(Json(drive.VolumeLabel));
                sb.Append(",\"total\":").Append(total);
                sb.Append(",\"free\":").Append(free);
                sb.Append(",\"model\":").Append(Json(model));
                sb.Append(",\"bus\":").Append(Json(bus));
                sb.Append(",\"hdd\":").Append(isHdd ? "true" : "false");
                sb.Append(",\"cluster\":").Append(cluster);

                if (byRoot.TryGetValue(root, out var snap))
                {
                    AppendScan(sb, snap.Totals, snap.StartedAt, snap.DurationMs);
                }
                else
                {
                    // 明确给 null：页面区分「没扫过」和「扫出来是 0」
                    sb.Append(",\"files\":null,\"dirs\":null,\"denied\":null,\"scanSec\":null,\"scannedAt\":null");
                }

                sb.Append('}');
            }
        }
        catch (Exception ex)
        {
            ErrorLog.Report("volumes-enum", ex);
        }

        sb.Append(']');
        return sb.ToString();
    }

    private static readonly Dictionary<string, long> LastUsed = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object UsedGate = new();

    /// <summary>
    /// 相邻两次读数的差超过 1 MB 才记一行。用来分辨卡片数字的浮动来自真实写盘、
    /// 还是我们自己打开库 / 写缓存时产生的临时占用（2026-11-17 排查）。
    /// </summary>
    private static void NoteUsed(string letter, long usedNow)
    {
        lock (UsedGate)
        {
            if (LastUsed.TryGetValue(letter, out var before))
            {
                var delta = usedNow - before;
                if (Math.Abs(delta) > 1024 * 1024)
                {
                    ErrorLog.Note("volumes", $"{letter} 已用 {before:N0} → {usedNow:N0} B（{delta:+#,0;-#,0}）");
                    ErrorLog.Note("volumes", "  可疑: " + Suspects());
                }
            }
            LastUsed[letter] = usedNow;
        }
    }

    /// <summary>
    /// 读数一跳就抓一次现场：WAL / shm 有没有、多大，%TEMP% 里最大的几个文件是谁。
    /// 只在变化超过 1 MB 时跑，平时不碰文件系统（2026-11-17 追那个 57 MB 的幽灵）。
    /// </summary>
    private static string Suspects()
    {
        var parts = new List<string>();
        try
        {
            var db = Panz.Core.AppPaths.Db;
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            {
                var f = db + suffix;
                if (File.Exists(f))
                {
                    parts.Add(Path.GetFileName(f) + "=" + new FileInfo(f).Length.ToString("N0"));
                }
            }
        }
        catch { }

        try
        {
            var tmp = Path.GetTempPath();
            var big = new DirectoryInfo(tmp).GetFiles()
                .Where(f => f.Length > 5L * 1024 * 1024)
                .OrderByDescending(f => f.Length)
                .Take(5);
            foreach (var f in big)
            {
                parts.Add("tmp:" + f.Name + "=" + f.Length.ToString("N0"));
            }
        }
        catch { }

        return parts.Count > 0 ? string.Join(" | ", parts) : "（没有可疑文件）";
    }

    private static void AppendScan(StringBuilder sb, string? totals, string startedAt, int durationMs)
    {
        long? files = null, dirs = null, denied = null;
        double? scanSec = null;

        if (!string.IsNullOrEmpty(totals))
        {
            try
            {
                using var doc = JsonDocument.Parse(totals);
                var e = doc.RootElement;
                files = ReadLong(e, "fileCount");
                dirs = ReadLong(e, "dirCount");
                denied = ReadLong(e, "deniedCount");
                // 0 一律当「没记录」：BuildStep 以前把 0 写死进 totals 和 duration_ms，
                // 直接拿来显示会变成「<1 秒」这种假数。两者都 0 就给 null（页面显示 —），
                // 宁可显示没测到，也不编一个数（2026-11-15 用户报）。
                var sec = ReadLong(e, "scanSec");
                scanSec = sec is > 0
                    ? sec
                    : durationMs > 0 ? durationMs / 1000.0 : null;
            }
            catch (Exception ex)
            {
                ErrorLog.Report("volumes-totals", ex);
            }
        }

        sb.Append(",\"files\":").Append(files?.ToString() ?? "null");
        sb.Append(",\"dirs\":").Append(dirs?.ToString() ?? "null");
        sb.Append(",\"denied\":").Append(denied?.ToString() ?? "null");
        sb.Append(",\"scanSec\":").Append(scanSec is null ? "null" : scanSec.Value.ToString("F1",
            System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(",\"scannedAt\":").Append(Json(startedAt));
    }

    private static long? ReadLong(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? (long)v.GetDouble()
            : null;

    private static string Json(string? s)
    {
        if (string.IsNullOrEmpty(s))
            return "\"\"";

        var sb = new StringBuilder(s.Length + 8);
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
