using System.Text;

namespace Panz.Core.Store;

/// <summary>
/// 扫描 / 重建这类「重任务」的跨进程互斥（2026-11-19）。
///
/// 为什么需要：扫描由提权 Helper 执行，重建由 App 执行，两者都写 dir_attribution 与
/// dirs 指标、抢同一把 SQLite 写锁；界面上又只有一颗 #scanBtn，后发的那条状态会把
/// 前一条顶掉。更麻烦的是 App 一关，<c>_scanInFlight</c>（内存字段）就没了 ——
/// 重开应用后不知道上一个 Helper 还在扫，于是又起一个，落两份一模一样的快照
/// （2026-11-19 实测：F 盘 id 70 / 71 的 dirCount / fileCount / dirAlloc 全等）。
///
/// 为什么用文件锁而不是命名互斥量：<see cref="System.Threading.Mutex"/> 有线程亲和性，
/// <c>ReleaseMutex</c> 必须在获取它的那个线程上调用；App 侧的重建要走
/// <c>await Task.Run</c>，续体换线程后释放直接抛 ApplicationException。文件句柄没有
/// 这个概念，进程一退出内核自动关句柄 —— 崩了也不会留下死锁。
///
/// 判活只看锁文件；<c>.task.owner</c> 只是给提示文案提供「谁在跑、扫哪个卷」。
/// owner 残留、写失败、读不到都不影响判断 —— 那种情况文案退化成「正在执行另一个任务」。
/// </summary>
public sealed class TaskLease : IDisposable
{
    private const string LockName = ".task.lock";
    private const string OwnerName = ".task.owner";

    private readonly FileStream _handle;
    private readonly string _ownerPath;

    private TaskLease(FileStream handle, string ownerPath)
    {
        _handle = handle;
        _ownerPath = ownerPath;
    }

    /// <summary>锁文件放 db 同目录：--data-dir 换库时互不干扰，App 与 Helper 拿到的是同一路径。</summary>
    private static string DirOf(string dbPath)
        => Path.GetDirectoryName(Path.GetFullPath(dbPath)) ?? AppPaths.Root;

    /// <summary>
    /// 拿到租约（独占），拿不到返回 null —— 说明另一个进程正在扫或重建。
    /// <paramref name="kind"/> 只有 <c>scan</c> / <c>rebuild</c> 两种，
    /// <paramref name="target"/> 是给人看的（"F:\" 或 "C"），只进 owner 文件。
    /// <paramref name="startedAt"/> 是「用户点下扫描」的时刻，扫描由 Helper 执行 ——
    /// 它自己拿到锁时已经晚了一个 UAC，拿那一刻当起点会让重开后少算几秒。
    /// </summary>
    public static TaskLease? TryAcquire(
        string dbPath, string kind, string target, DateTime? startedAt = null)
    {
        var dir = DirOf(dbPath);
        FileStream handle;
        try
        {
            // FileShare.None = 独占。别人拿着时这里抛 IOException。
            handle = new FileStream(Path.Combine(dir, LockName), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }

        var ownerPath = Path.Combine(dir, OwnerName);
        try
        {
            var at = startedAt ?? DateTime.Now;
            File.WriteAllText(ownerPath,
                kind + "|" + target + "|" + Environment.ProcessId + "|" + at.ToString("yyyy-MM-dd HH:mm:ss"),
                new UTF8Encoding(false));
        }
        catch { /* 只影响文案精度，不能因为写不了提示文件就不让干活 */ }

        return new TaskLease(handle, ownerPath);
    }

    /// <summary>owner 文件里那几行 —— 只给提示文案和「等它跑完要不要刷新」用。</summary>
    public readonly record struct OwnerInfo(string Kind, string Target, int Pid, string StartedAt);

    /// <summary>
    /// 有人在跑时返回它自报的身份；空闲返回 null。
    /// 判活只看锁，owner 读不到时只给出 Kind="?" —— 调用方要当成「有任务但不知道是谁」。
    /// </summary>
    public static OwnerInfo? Busy(string dbPath)
    {
        var dir = DirOf(dbPath);
        try
        {
            using var probe = new FileStream(Path.Combine(dir, LockName), FileMode.Open,
                FileAccess.Read, FileShare.None, 1, FileOptions.None);
            return null;                                    // 能独占打开 = 没人持有
        }
        catch (FileNotFoundException) { return null; }       // 还没有锁文件，当然没人跑
        catch (IOException) { }                              // 被占用，继续往下读 owner
        catch (UnauthorizedAccessException) { return new OwnerInfo("?", "?", 0, string.Empty); }

        try
        {
            var parts = File.ReadAllText(Path.Combine(dir, OwnerName)).Split('|');
            if (parts.Length >= 2)
            {
                return new OwnerInfo(parts[0], parts[1],
                    parts.Length > 2 && int.TryParse(parts[2], out var pid) ? pid : 0,
                    parts.Length > 3 ? parts[3] : string.Empty);
            }
        }
        catch { /* owner 读不到就退化成「不知道是谁」 */ }

        return new OwnerInfo("?", "?", 0, string.Empty);
    }

    /// <summary>有人在跑时返回一句「正在扫描 F:\」/「正在重建 C 盘」；空闲返回 null。</summary>
    public static string? BusyWith(string dbPath)
    {
        if (Busy(dbPath) is not { } info) { return null; }
        return Describe(info);
    }

    private static string Describe(OwnerInfo info) => info.Kind switch
    {
        "scan" => "正在扫描 " + info.Target,
        "rebuild" => "正在重建 " + info.Target + " 盘",
        _ => "另一个任务",
    };

    public void Dispose()
    {
        try { File.Delete(_ownerPath); } catch { /* 删不掉不影响判活 */ }
        _handle.Dispose();
    }
}
