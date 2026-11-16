using System.Diagnostics;
using Panz.Core.Rules.Derive;

namespace Panz.Core.Evidence;

/// <summary>一次证据采集的结果：哪些重采了、哪些吃了缓存，各自多少条。</summary>
public sealed record EvidenceRefresh(
    int UninstallCount,
    int AppxCount,
    int ShortcutCount,
    string UninstallSource,
    string AppxSource,
    string ShortcutSource,
    long ElapsedMs)
{
    /// <summary>三个都是缓存命中（这次什么都没碰盘/注册表）。</summary>
    public bool AllCached => UninstallSource == "cache" && AppxSource == "cache" && ShortcutSource == "cache";

    public string Describe()
        => $"卸载项 {UninstallCount}（{UninstallSource}）/ AppX {AppxCount}（{AppxSource}）"
           + $" / 快捷方式 {ShortcutCount}（{ShortcutSource}）/ {ElapsedMs} ms";
}

/// <summary>
/// 证据采集的编排层。**对齐 <c>derive_rules.ps1</c> 的触发语义**：
///
/// <list type="bullet">
/// <item>三个文件永远存在（缺就采，过期就采）；这是「有没有证据」的问题</item>
/// <item><c>forceRefresh</c> = 跳过 7 天 TTL 整份重采；这是「证据新不新」的问题</item>
/// <item>调用方在 **pending 非空**时传 <c>forceRefresh: true</c> —— pending 出现的主因就是
///       「装了新软件 / 卸了旧软件 / 换了安装位置」，拿 7 天前的卸载项去判今天的目录，
///       会把已卸载的判成在装、新装的判成未知</item>
/// </list>
///
/// 机器级、只有一份：卸载表 / AppX / 开始菜单描述的是「这台机器装了什么」，
/// 装在 D 盘的程序照样在这台机器的卸载表里。多卷绝不能各采一份。
/// </summary>
public static class EvidenceCollector
{
    /// <summary>
    /// 保证证据可用并返回本次的来源。**不会抛**：任何一个读取器失败都只是让那个文件缺一份，
    /// 证据缺失不能拖垮扫描（derive 那边本来就能空转）。
    /// </summary>
    public static EvidenceRefresh EnsureFresh(
        string directory,
        bool forceRefresh,
        bool includeAppx = true,
        int ttlDays = EvidenceFiles.TtlDays)
    {
        var sw = Stopwatch.StartNew();
        var dir = string.IsNullOrWhiteSpace(directory) ? EvidenceFiles.DefaultDirectory : directory;

        var uninstallPath = EvidenceFiles.UninstallPath(dir);
        var appxPath = EvidenceFiles.AppxPath(dir);
        var shortcutsPath = EvidenceFiles.ShortcutsPath(dir);

        int uninstallCount = 0, appxCount = 0, shortcutCount = 0;
        var uninstallSrc = "cache";
        var appxSrc = "cache";
        var shortcutSrc = "cache";

        // ---- 卸载项 ----
        if (forceRefresh || !EvidenceFiles.IsFresh(uninstallPath, out _))
        {
            uninstallSrc = "collect";
            try
            {
                var t = Stopwatch.StartNew();
                var r = UninstallReader.Collect();
                t.Stop();
                uninstallCount = r.Items.Count;
                EvidenceFiles.Write(uninstallPath,
                    EvidenceFiles.Compose(t.ElapsedMilliseconds, UninstallReader.StatsJson(r),
                        UninstallReader.ToJson(r.Items)));
            }
            catch
            {
                uninstallSrc = "failed";
            }
        }
        else
        {
            uninstallCount = CountItems(uninstallPath);
        }

        // ---- AppX ----
        if (includeAppx)
        {
            if (forceRefresh || !EvidenceFiles.IsFresh(appxPath, out _))
            {
                appxSrc = "collect";
                try
                {
                    var t = Stopwatch.StartNew();
                    var r = AppxReader.Collect();
                    t.Stop();
                    appxCount = r.Items.Count;
                    EvidenceFiles.Write(appxPath,
                        EvidenceFiles.Compose(t.ElapsedMilliseconds, AppxReader.StatsJson(r),
                            AppxReader.ToJson(r.Items)));
                }
                catch
                {
                    appxSrc = "failed";
                }
            }
            else
            {
                appxCount = CountItems(appxPath);
            }
        }
        else
        {
            appxSrc = "skipped";
        }

        // ---- 开始菜单快捷方式 ----
        if (forceRefresh || !EvidenceFiles.IsFresh(shortcutsPath, out _))
        {
            shortcutSrc = "collect";
            try
            {
                var t = Stopwatch.StartNew();
                var r = ShortcutReader.Collect(includeTaskbar: true);
                t.Stop();
                shortcutCount = r.Items.Count;
                EvidenceFiles.Write(shortcutsPath,
                    EvidenceFiles.Compose(t.ElapsedMilliseconds, ShortcutReader.StatsJson(r, true),
                        ShortcutReader.ToJson(r.Items)));
            }
            catch
            {
                shortcutSrc = "failed";
            }
        }
        else
        {
            shortcutCount = CountItems(shortcutsPath);
        }

        sw.Stop();
        return new EvidenceRefresh(uninstallCount, appxCount, shortcutCount,
            uninstallSrc, appxSrc, shortcutSrc, sw.ElapsedMilliseconds);
    }

    /// <summary>加载证据索引；目录不存在或三个文件都缺时返回 null（derive 会空转，不报错）。</summary>
    public static EvidenceIndex? Load(string directory)
    {
        var dir = string.IsNullOrWhiteSpace(directory) ? EvidenceFiles.DefaultDirectory : directory;
        if (!Directory.Exists(dir))
            return null;

        try
        {
            return EvidenceIndex.Load(dir);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>数一下已有文件里的 items 条数，不解析全量（缓存命中时要给计数）。</summary>
    private static int CountItems(string path)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
            return doc.RootElement.TryGetProperty("items", out var items)
                   && items.ValueKind == System.Text.Json.JsonValueKind.Array
                ? items.GetArrayLength()
                : 0;
        }
        catch
        {
            return 0;
        }
    }
}
