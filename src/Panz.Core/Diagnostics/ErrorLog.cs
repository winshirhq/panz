namespace Panz.Core.Diagnostics;

/// <summary>
/// 最低限度的异常落盘。App 和 Helper 都是 WinExe，没有控制台，写 stderr 等于丢弃。
///
/// 正式的崩溃上报（签名、显式同意上传、网络出口三分）属于 P1，见 ADR-001。
/// 这个类只保证「出事能查到」，不承担任何隐私相关的职责 —— 它只写本地文件。
/// </summary>
public static class ErrorLog
{
    // 用属性而不是 static readonly：--data-dir 在 Main 里设置，而静态字段的求值时机
    // 取决于「谁先被访问」，赌这个顺序等于把「日志写错目录」做成随机行为。
    private static string LogDirectory => AppPaths.Logs;

    private static readonly Lock Gate = new();

    /// <summary>
    /// 日志保留天数。<c>app-yyyyMMdd.log</c> 按文件名里的日期算，超过就删。
    /// 一天一个文件，所以这是「最多留多少天」，不是「最多多少 MB」—— 后者在
    /// <see cref="MaxBytesPerDay"/> 那条卡住。
    /// </summary>
    public const int KeepDays = 30;

    /// <summary>
    /// 单个日志文件的字节上限（默认 8 MB）。到顶之后当天**不再写**，而不是截断：
    /// 截断会把最早那段（通常正是出事的开头）切掉，留一截没有前因的尾巴更没用。
    ///
    /// 存在的理由只有一个：坏路径刷屏（报错被反复触发 / 扫描反复重试）时别把盘写满。
    /// 正常使用一天只有十几 KB，一年都到不了这个数。
    /// </summary>
    /// <remarks>可写是为了 <c>--self-test</c> 能临时调到 0 验证封顶真的生效 —— 8 MB 的测试文件没法造。</remarks>
    public static long MaxBytesPerDay = 8L * 1024 * 1024;

    /// <summary>当前正在写的那个文件 + 它已经多大（缓存，避免每写一行都 stat 一次）。</summary>
    private static string? _sizeOfFile;
    private static long _size;

    /// <summary>日志目录，供诊断界面显示「日志在哪」。</summary>
    public static string Directory => LogDirectory;

    public static void Report(string source, Exception ex)
    {
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(LogDirectory);
                Append(TodayFile(),
                    $"[{DateTime.Now:HH:mm:ss.fff}] {source}{Environment.NewLine}" +
                    $"{ex}{Environment.NewLine}{Environment.NewLine}");
            }
        }
        catch
        {
            // 日志本身失败不能连累主流程。这是全工程唯一允许空 catch 的地方。
        }
    }

    public static void Report(string source, string message)
        => Report(source, new InvalidOperationException(message));

    /// <summary>
    /// 记一条非异常信息。App / Helper 都是 WinExe 没有控制台，
    /// <c>Console.WriteLine</c> 写出去等于丢掉 —— 需要留痕的走这里。
    /// </summary>
    public static void Note(string source, string message)
    {
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(LogDirectory);
                Append(TodayFile(), $"[{DateTime.Now:HH:mm:ss.fff}] {source} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // 同 Report：日志失败不能连累主流程。
        }
    }

    private static string TodayFile()
        => Path.Combine(LogDirectory, $"app-{DateTime.Now:yyyyMMdd}.log");

    /// <summary>
    /// 当前 GC 已用堆（MB，**不触发回收**）。给「这一步分配了多少」打点用 ——
    /// 切一份快照的瞬时峰值到底花在哪一段，只能一步一步量。
    ///
    /// 别拿它判断泄漏：这个数含还没回收的垃圾，只有强制回收之后的数才是活对象。
    /// 也别在热路径上强制回收 —— 8.9 万节点的堆上做一次完整回收实测卡 1.9 s。
    /// </summary>
    public static long MemMb() => GC.GetTotalMemory(forceFullCollection: false) >> 20;

    /// <summary>
    /// 当前线程**累计分配**了多少（MB，只增不减）。和 <see cref="MemMb"/> 是两件事：
    ///
    ///   · <c>MemMb</c> 是「堆里此刻有多少」，回收就掉，被 GC 时机干扰；
    ///   · 这个是「这一步一共造了多少垃圾」，回收不影响，减一下就是这一步的真实代价。
    ///
    /// 所以「峰值为什么这么高」要用后者量 —— 前者只能说明「当时还没回收」。
    /// 只在同一个线程上做差有意义（跨线程各算各的）。
    /// </summary>
    public static long AllocMb() => GC.GetAllocatedBytesForCurrentThread() >> 20;

    /// <summary>
    /// 唯一的写入点。带字节上限，超出就静默丢弃 —— 日志写不进去不能连累主流程，
    /// 也不能因为「写不进去」再写一条日志把自己套死。
    /// </summary>
    private static void Append(string file, string text)
    {
        if (!ReferenceEquals(_sizeOfFile, file))
        {
            _sizeOfFile = file;
            _size = SafeLength(file);
        }

        if (_size >= MaxBytesPerDay)
            return;

        File.AppendAllText(file, text);
        _size += System.Text.Encoding.UTF8.GetByteCount(text);
    }

    private static long SafeLength(string file)
    {
        try
        {
            var info = new FileInfo(file);
            return info.Exists ? info.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 删掉超过 <see cref="KeepDays"/> 天的日志。启动时调一次就够。
    ///
    /// 按**文件名里的日期**判断，不看 mtime：文件被复制/还原过之后 mtime 会变，
    /// 而名字是当初写它的那天，那个才是我们要的「日志属于哪天」。
    /// </summary>
    /// <returns>删掉了几个文件（自检用）。</returns>
    public static int Prune(int keepDays = KeepDays)
    {
        var removed = 0;
        try
        {
            if (!System.IO.Directory.Exists(LogDirectory))
                return 0;

            var cutoff = DateTime.Today.AddDays(-keepDays);
            foreach (var path in System.IO.Directory.EnumerateFiles(LogDirectory, "app-*.log"))
            {
                var name = Path.GetFileNameWithoutExtension(path);   // app-yyyyMMdd
                if (name.Length != 12)
                    continue;
                if (!DateTime.TryParseExact(name.Substring(4), "yyyyMMdd",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var day))
                    continue;
                if (day >= cutoff)
                    continue;

                try
                {
                    File.Delete(path);
                    removed++;
                }
                catch
                {
                    // 删不掉（被别的进程占着）就留着，下次启动再来
                }
            }
        }
        catch
        {
            // 清理失败不影响主流程
        }

        return removed;
    }

    /// <summary>
    /// 读当天日志末尾若干行。只用于「失败原因回显到界面」，
    /// 让用户不必去翻 %LOCALAPPDATA% 就知道为什么。
    /// </summary>
    public static string Tail(int lines = 3)
    {
        try
        {
            var file = TodayFile();
            if (!File.Exists(file))
                return string.Empty;

            var all = File.ReadAllLines(file)
                .Where(l => l.Trim().Length > 0)
                .ToArray();
            if (all.Length == 0)
                return string.Empty;

            var tail = string.Join(" / ", all.Skip(Math.Max(0, all.Length - lines)));
            return tail.Length > 200 ? tail[..200] : tail;
        }
        catch
        {
            return string.Empty;
        }
    }
}
