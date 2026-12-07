using System.Runtime.InteropServices;

namespace Panz.Core.Scan.NtQuery;

/// <summary>
/// 一次扫描的全部状态与四个阶段。与 PowerShell 版 <c>Dw.Scan2.ps1</c> 逐段对应，
/// 差异只在数据结构和并行策略上。
///
/// 阶段：
///   1. 枚举 —— 栈式 DFS，<c>NtQueryDirectoryFile</c> 逐目录取条目
///   2. 分配 —— 逐文件算占用（快路径 / 句柄路径）
///   3. 硬链接 —— 同一 FileId 出现多次时，按完整路径排序取第一条算占用，其余记 link
///   4. 累加 —— 逆先序把子目录的合计加到父目录
///
/// **不并行**：PowerShell 版用 16 线程跑分配阶段，因为句柄调用慢。这里先串行 ——
/// 99% 的文件走快路径（纯算术），真正的瓶颈是少数压缩/稀疏文件的句柄调用。
/// 并行化留到 S4 实测后按数据决定：先保证口径对，再谈快。
/// </summary>
internal sealed class ScanSession : IDisposable
{
    private struct FileJob
    {
        public int DirIndex;
        public string Path;
        public long Length;
        public ulong FileId;
        public long Alloc;
    }

    private readonly ScanRequest _request;
    private readonly ScanCounters _counters = new();
    private readonly ScanTimings _timings = new();
    private readonly List<string> _deniedPaths = new();

    /// <summary>低于这个文件数就串行分配 —— 并行调度（约 50 µs）比句柄调用还贵。</summary>
    private const int ParallelAllocThreshold = 2048;

    /// <summary>
    /// 机械盘上的分配并发上限。5400 rpm 在 QD16 下单次请求延迟从 12 ms 涨到 100 ms 量级，
    /// 前台程序的任何 IO 都得排在后面；压到 4 换「卡顿降一个量级、总时间 +20~40%」。
    /// 依据：低端机械盘上的扫描性能实测（2026-10-22）§4.2 / §5 方案 1。
    /// </summary>
    private const int HddAllocThreads = 4;

    /// <summary>分配阶段并发度。按卷介质定，见 <see cref="AllocThreadsFor"/>。</summary>
    private readonly int _allocThreads;

    /// <summary>
    /// 枚举阶段并发度（2026-11-15 起枚举也并行）。
    /// SSD 跟核数走但封顶 8 —— 每目录一次 NtQueryDirectoryFile 是元数据随机读，
    /// 再高只是加句柄数量；机械盘压到 2，磁头抖动会把前台 IO 挤到队列后面。
    /// </summary>
    private readonly int _enumThreads;

    /// <summary>卷是否机械盘。探测失败按固态处理 —— 宁可不降，也不平白拖慢 SSD。</summary>
    private readonly bool _isHdd;

    private IntPtr _directoryBuffer;

    /// <summary>
    /// 所有目录的 <c>$INDEX_ALLOCATION</c> 合计。枚举父目录时，子目录条目里的
    /// <c>AllocationSize</c> 就是子目录自己的 B 树索引块大小（实测空目录 0、
    /// 400 个文件的目录 98,304、System32 1,048,576，全是 4096 的整数倍），
    /// 顺手累加，不需要额外系统调用。这些字节不属于任何文件，MFT 引擎也单独报
    /// <c>MetaBytes</c>，两边同口径（见 <see cref="DirRec.MetaBytes"/>）。
    /// </summary>
    private long _indexAllocBytes;

    public ScanSession(ScanRequest request)
    {
        _request = request;
        _isHdd = VolumeInfo.Describe(request.Volume.Root).IsHdd;
        _allocThreads = AllocThreadsFor(_isHdd);
        _enumThreads = EnumThreadsFor(_isHdd);
    }

    /// <summary>
    /// 枚举阶段该开几个线程。SSD 封顶 8：枚举全是元数据随机读，NVMe 上 8 路已经能把
    /// 队列压满；再多只是多开句柄、多占 128 KB 缓冲。机械盘 2 —— 见字段注释。
    /// </summary>
    private static int EnumThreadsFor(bool isHdd)
    {
        var cpu = Math.Min(Environment.ProcessorCount, 8);
        return isHdd ? Math.Min(cpu, 2) : cpu;
    }

    /// <summary>
    /// 分配阶段该开几个线程。SSD 跟核数走（封顶 16，再高只是加调度开销）；
    /// 机械盘封顶 4 —— 句柄调用是随机元数据读，并发越高磁头抖动越厉害，
    /// 还会把前台程序的 IO 挤到队列后面。
    ///
    /// 这个判断对 SSD 用户零成本：探测走 IOCTL，四个卷合计 0.5 ms，
    /// 不用 WMI（`Get-PhysicalDisk` 首调 3.7 s，绝不能进启动路径）。
    /// </summary>
    private static int AllocThreadsFor(bool isHdd)
    {
        var cpu = Math.Min(Environment.ProcessorCount, 16);
        return isHdd ? Math.Min(cpu, HddAllocThreads) : cpu;
    }

    public ScanCounters Counters => _counters;

    public ScanTimings Timings => _timings;

    /// <summary>
    /// 枚举失败的目录路径，**不含被传染的父目录**。口径与 PS 版的 <c>DeniedPaths</c> 一致。
    /// 别拿「DirRec.Denied 为 true 的目录数」当拒访数 —— 那个包含了整条祖先链。
    /// </summary>
    public IReadOnlyList<string> DeniedPaths => _deniedPaths;

    /// <summary>
    /// 这一条虽然枚举失败，但占用另有来源（卷影副本已经采到了），不该记成无权限。
    /// 目前只有 <c>System Volume Information</c> 走这条路。
    /// </summary>
    private bool SkipDenied(string path) =>
        _request.SviCoveredByVss
        && path.EndsWith("System Volume Information", StringComparison.OrdinalIgnoreCase);

    public DirRec[] Run(CancellationToken ct)
    {
        _directoryBuffer = Marshal.AllocHGlobal(NtNative.DirectoryBufferSize);
        var total = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var dirs = new List<DirRec>(1 << 16);
            var parentIndex = new List<int>(1 << 16);
            var jobs = new List<FileJob>(1 << 19);
            var ownFiles = new List<int>(1 << 16);
            var ownSize = new List<long>(1 << 16);
            var ownCloudBytes = new List<long>(1 << 16);
            var idCount = new Dictionary<ulong, int>(1 << 18);

            var cluster = VolumeInfo.ClusterSize(_request.Volume.Root);

            // 1. 枚举
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Enumerate(dirs, parentIndex, jobs, ownFiles, ownSize, ownCloudBytes, idCount, ct);
            _timings.EnumerateMs = sw.Elapsed.TotalMilliseconds;

            // 2. 分配
            sw.Restart();
            var alloc = ResolveAllocations(jobs, dirs.Count, cluster, ct);
            _timings.AllocateMs = sw.Elapsed.TotalMilliseconds;

            // 3. 硬链接
            sw.Restart();
            var linkAlloc = ResolveHardLinks(jobs, dirs.Count, idCount);
            _timings.LinkMs = sw.Elapsed.TotalMilliseconds;

            // 4. 累加 + 填结果
            sw.Restart();
            Accumulate(dirs, parentIndex, alloc, linkAlloc, ownFiles, ownSize, ownCloudBytes);
            ApplyMetaBytes(dirs);
            var result = BuildResult(dirs);
            _timings.AccumulateMs = sw.Elapsed.TotalMilliseconds;

            _timings.Dirs = dirs.Count;
            _timings.Files = jobs.Count;
            _timings.AllocThreads = _allocThreads;
            _timings.IsHdd = _isHdd;
            return result;
        }
        finally
        {
            _timings.TotalMs = total.Elapsed.TotalMilliseconds;
            Marshal.FreeHGlobal(_directoryBuffer);
            _directoryBuffer = IntPtr.Zero;
        }
    }

    /// <summary>
    /// 枚举（2026-11-15 起并行）。原实现见 <see cref="EnumerateSerial"/>。
    ///
    /// 单线程 DFS 在 8 万目录上要 13 秒，占全盘扫描七成 —— 而分配阶段早就 16 线程了。
    /// 现在改成「任务队列 + N 个 worker」：worker 取一个目录，用**自己那块** 128 KB 缓冲枚举，
    /// 把子目录塞回队列。缓冲必须独占 —— 两个线程往同一块 FILE_ID_BOTH_DIR_INFO 里写会互相踩。
    ///
    /// 不变量照旧：worker 先占 index 再枚举，子目录是枚举完才入队的，所以 parentIndex[i] &lt; i
    /// 恒成立，Accumulate 的逆序累加不用改。收尾再 ReorderToDfs 把「完成序」排回 DFS 序，
    /// 输出与串行版逐字节一致。
    /// </summary>
    private void Enumerate(
        List<DirRec> dirs,
        List<int> parentIndex,
        List<FileJob> jobs,
        List<int> ownFiles,
        List<long> ownSize,
        List<long> ownCloudBytes,
        Dictionary<ulong, int> idCount,
        CancellationToken ct)
    {
        var cloudRoots = _request.CloudRoots;

        // 入口就统一成反斜杠。库里存的路径必须与历史快照逐字符一致，
        // 混进正斜杠会让 delta 全部对不上（它按 path 精确匹配）。
        var root = _request.Volume.Root.Replace('/', '\\').TrimEnd('\\') + "\\";

        // A/B 对照开关：设 PANZ_ENUM_SERIAL=1 走原单线程实现，用来验证并行版结果一致。
        if (_enumThreads <= 1 || Environment.GetEnvironmentVariable("PANZ_ENUM_SERIAL") == "1")
        {
            EnumerateSerial(dirs, parentIndex, jobs, ownFiles, ownSize, ownCloudBytes, idCount, ct);
            return;
        }

        var work = new System.Collections.Concurrent.ConcurrentQueue<(string Path, int Depth, int Parent)>();
        // 还没处理完的目录数（队列里 + 正在枚举）。降到 0 就说明整棵树走完了。
        var outstanding = 1;
        var dirLock = new object();
        var idByFile = new System.Collections.Concurrent.ConcurrentDictionary<ulong, int>(_enumThreads * 4, 1 << 18);

        work.Enqueue((root, 0, -1));

        var locals = new List<FileJob>?[_enumThreads];

        System.Threading.Tasks.Parallel.For(0, _enumThreads,
            new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = _enumThreads },
            worker =>
            {
                var buffer = Marshal.AllocHGlobal(NtNative.DirectoryBufferSize);
                var myJobs = new List<FileJob>(1 << 14);
                locals[worker] = myJobs;
                var visited = 0;
                try
                {
                    while (true)
                    {
                        if (!work.TryDequeue(out var item))
                        {
                            if (Volatile.Read(ref outstanding) == 0) break;
                            Thread.Yield();
                            continue;
                        }

                        if ((visited++ & 0x3FF) == 0)
                            ct.ThrowIfCancellationRequested();

                        // 先占 index 再枚举：子目录入队时父的 index 已经定了
                        int index;
                        lock (dirLock)
                        {
                            index = dirs.Count;
                            dirs.Add(new DirRec { Path = item.Path });
                            parentIndex.Add(item.Parent);
                            ownFiles.Add(0);
                            ownSize.Add(0);
                            ownCloudBytes.Add(0);
                        }

                        var enumerator = DirectoryEnumerator.TryOpen(item.Path, buffer, out var accessDenied);
                        if (enumerator is null)
                        {
                            // 打不开的目录记 denied，Alloc 是 0 而不是真实值 —— 差额归因器靠这个标记。
                            if (!accessDenied)
                                Interlocked.Increment(ref _counters.NonAclOpenFailures);

                            lock (dirLock)
                            {
                                if (!SkipDenied(item.Path))
                                    _deniedPaths.Add(item.Path);
                                var denied = dirs[index];
                                if (!SkipDenied(item.Path))
                                {
                                    denied.Denied = true;
                                    denied.SelfDenied = true;   // 自己枚举失败，计数只认这个
                                }
                                dirs[index] = denied;
                            }

                            if (Interlocked.Decrement(ref outstanding) == 0) break;
                            continue;
                        }

                        // 这个目录自己的索引块。枚举条目对目录的 AllocationSize 恒为 0，
                        // 必须问句柄要（见 DirectoryEnumerator.IndexAllocBytes）。
                        Interlocked.Add(ref _indexAllocBytes, enumerator.IndexAllocBytes);

                        var fileCount = 0;
                        long size = 0;
                        long cloudBytes = 0;

                        using (enumerator)
                        {
                            while (enumerator.MoveNext(out var entry))
                            {
                                var name = entry.Name;
                                if (name.IsEmpty)
                                    continue;

                                var childPath = item.Path.Length > 0 && item.Path[^1] == '\\'
                                    ? string.Concat(item.Path, name)
                                    : string.Concat(item.Path, "\\", name);

                                if ((entry.Attributes & NtNative.FaDirectory) != 0)
                                {
                                    // 重解析点不跟：符号链接 / 挂载点会绕成环或跑到别的卷。
                                    if ((entry.Attributes & NtNative.FaReparsePoint) != 0 && !IsCloudRoot(childPath, cloudRoots))
                                        continue;

                                    Interlocked.Increment(ref outstanding);
                                    work.Enqueue((childPath, item.Depth + 1, index));
                                    continue;
                                }

                                fileCount++;

                                // 逻辑大小在云占位 / 零长判断**之前**累加（理由见 EnumerateSerial）
                                size += entry.EndOfFile;

                                var isCloud = (entry.Attributes & NtNative.FaPinned) == 0
                                              && ((entry.Attributes & NtNative.FaOffline) != 0
                                                  || (entry.Attributes & NtNative.FaRecallOnDataAccess) != 0);

                                if (isCloud)
                                {
                                    cloudBytes += entry.EndOfFile;
                                    continue;
                                }

                                if (entry.EndOfFile <= 0)
                                    continue;

                                myJobs.Add(new FileJob
                                {
                                    DirIndex = index,
                                    Path = childPath,
                                    Length = entry.EndOfFile,
                                    FileId = entry.FileId,
                                });

                                idByFile.AddOrUpdate(entry.FileId, 1, static (_, v) => v + 1);
                            }
                        }

                        lock (dirLock)
                        {
                            ownFiles[index] = fileCount;
                            ownSize[index] = size;
                            ownCloudBytes[index] = cloudBytes;
                        }

                        if (Interlocked.Decrement(ref outstanding) == 0) break;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            });

        foreach (var local in locals)
            if (local is not null)
                jobs.AddRange(local);

        foreach (var kv in idByFile)
            idCount[kv.Key] = idCount.TryGetValue(kv.Key, out var prev) ? prev + kv.Value : kv.Value;

        ReorderToDfs(dirs, parentIndex, ownFiles, ownSize, ownCloudBytes, jobs);
    }

    /// <summary>
    /// 把并行的「完成序」重排成串行 DFS 的顺序，并把 parentIndex / own* / jobs.DirIndex 一起重映射。
    ///
    /// 为什么要这一趟：数值本身与顺序无关（Accumulate 只按 parentIndex 走），但 dirs 的排列
    /// 会一路传到写库与对账输出。保持与串行版一模一样，A/B 对账才只需要看数值，
    /// 不用再解释「为什么两份文件的行序不同」。
    ///
    /// 顺序细节：串行版是 Stack 后进先出 —— 子目录按枚举顺序正着入栈，先弹出来的是**最后一个**。
    /// 所以这里也按正序压栈，才是同一个访问顺序。
    /// </summary>
    private static void ReorderToDfs(
        List<DirRec> dirs,
        List<int> parentIndex,
        List<int> ownFiles,
        List<long> ownSize,
        List<long> ownCloudBytes,
        List<FileJob> jobs)
    {
        var n = dirs.Count;
        if (n <= 1)
            return;

        var children = new List<int>?[n];
        for (var i = 1; i < n; i++)
        {
            var p = parentIndex[i];
            if (p < 0 || p >= n)
                continue;
            (children[p] ??= new List<int>(4)).Add(i);
        }

        var order = new List<int>(n);
        var stack = new Stack<int>(n);
        stack.Push(0);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            order.Add(cur);
            if (children[cur] is { } kids)
                for (var k = 0; k < kids.Count; k++)
                    stack.Push(kids[k]);
        }

        // 兜底：父链断裂的孤立节点（理论上不该有）按原顺序补在后面，宁可顺序怪也不丢目录
        if (order.Count < n)
        {
            var seen = new bool[n];
            foreach (var o in order)
                seen[o] = true;
            for (var i = 0; i < n; i++)
                if (!seen[i])
                    order.Add(i);
        }

        var map = new int[n];
        for (var ni = 0; ni < order.Count; ni++)
            map[order[ni]] = ni;

        var newDirs = new DirRec[n];
        var newParent = new int[n];
        var nf = new int[n];
        var ns = new long[n];
        var nc = new long[n];
        for (var ni = 0; ni < n; ni++)
        {
            var oi = order[ni];
            newDirs[ni] = dirs[oi];
            var p = parentIndex[oi];
            newParent[ni] = p < 0 ? -1 : map[p];
            nf[ni] = ownFiles[oi];
            ns[ni] = ownSize[oi];
            nc[ni] = ownCloudBytes[oi];
        }

        dirs.Clear();
        dirs.AddRange(newDirs);
        parentIndex.Clear();
        parentIndex.AddRange(newParent);
        ownFiles.Clear();
        ownFiles.AddRange(nf);
        ownSize.Clear();
        ownSize.AddRange(ns);
        ownCloudBytes.Clear();
        ownCloudBytes.AddRange(nc);

        var span = CollectionsMarshal.AsSpan(jobs);
        for (var j = 0; j < span.Length; j++)
            span[j].DirIndex = map[span[j].DirIndex];
    }

    /// <summary>串行枚举（原实现，保留作 A/B 对照）。PANZ_ENUM_SERIAL=1 时走这里。</summary>
    private void EnumerateSerial(
        List<DirRec> dirs,
        List<int> parentIndex,
        List<FileJob> jobs,
        List<int> ownFiles,
        List<long> ownSize,
        List<long> ownCloudBytes,
        Dictionary<ulong, int> idCount,
        CancellationToken ct)
    {
        var cloudRoots = _request.CloudRoots;
        var stack = new Stack<(string Path, int Depth, int Parent)>();

        // 入口就统一成反斜杠。库里存的路径必须与历史快照逐字符一致，
        // 混进正斜杠会让 delta 全部对不上（它按 path 精确匹配）。
        var root = _request.Volume.Root.Replace('/', '\\').TrimEnd('\\') + "\\";
        stack.Push((root, 0, -1));

        var visited = 0;
        while (stack.Count > 0)
        {
            if ((visited++ & 0x3FF) == 0)
                ct.ThrowIfCancellationRequested();

            var (path, depth, parent) = stack.Pop();

            var index = dirs.Count;
            dirs.Add(new DirRec { Path = path });
            parentIndex.Add(parent);
            ownFiles.Add(0);
            ownSize.Add(0);
            ownCloudBytes.Add(0);

            var enumerator = DirectoryEnumerator.TryOpen(path, _directoryBuffer, out var accessDenied);
            if (enumerator is null)
            {
                // 打不开的目录记 denied，Alloc 是 0 而不是真实值 —— 差额归因器靠这个标记。
                // 与 PS 版一致：不管失败原因（ACL 还是别的）都算一条。
                if (!accessDenied)
                    Interlocked.Increment(ref _counters.NonAclOpenFailures);

                // VSS 已经采到 → 这个目录的占用是已知的，不该标成「读不到」。
                // 在标记的这一刻就跳过，而不是标完再回滚祖先（2026-11-18）。
                if (!SkipDenied(path))
                {
                    _deniedPaths.Add(path);
                    var denied = dirs[index];
                    denied.Denied = true;
                    denied.SelfDenied = true;   // 自己枚举失败，计数只认这个
                    dirs[index] = denied;
                }
                continue;
            }

            // 这个目录自己的索引块，口径见并行版同一处。
            _indexAllocBytes += enumerator.IndexAllocBytes;

            var fileCount = 0;
            long size = 0;
            long cloudBytes = 0;

            using (enumerator)
            {
                while (enumerator.MoveNext(out var entry))
                {
                    var name = entry.Name;
                    if (name.IsEmpty)
                        continue;

                    var childPath = path.Length > 0 && path[^1] == '\\'
                        ? string.Concat(path, name)
                        : string.Concat(path, "\\", name);

                    if ((entry.Attributes & NtNative.FaDirectory) != 0)
                    {
                        // 重解析点不跟：符号链接 / 挂载点会绕成环或跑到别的卷。
                        // 云同步根是例外，但那是 P1，当前一律跳过。
                        if ((entry.Attributes & NtNative.FaReparsePoint) != 0 && !IsCloudRoot(childPath, cloudRoots))
                            continue;

                        stack.Push((childPath, depth + 1, index));
                        continue;
                    }

                    fileCount++;

                    // 逻辑大小在云占位 / 零长判断**之前**累加 —— PS 版是 `sz += eof` 后接 cloud 判断，
                    // 所以云占位的逻辑大小同时进 Size 和 Cloud（Cloud 是 Size 的子集）。
                    // 顺序调换会让有 OneDrive 的机器上 Size 少一截。
                    size += entry.EndOfFile;

                    var isCloud = (entry.Attributes & NtNative.FaPinned) == 0
                                  && ((entry.Attributes & NtNative.FaOffline) != 0
                                      || (entry.Attributes & NtNative.FaRecallOnDataAccess) != 0);

                    if (isCloud)
                    {
                        // 云占位：逻辑大小照算，占用记 0（数据不在本地）
                        cloudBytes += entry.EndOfFile;
                        continue;
                    }

                    // 空文件不占簇，也不参与硬链接
                    if (entry.EndOfFile <= 0)
                        continue;

                    jobs.Add(new FileJob
                    {
                        DirIndex = index,
                        Path = childPath,
                        Length = entry.EndOfFile,
                        FileId = entry.FileId,
                    });

                    ref var seen = ref CollectionsMarshal.GetValueRefOrAddDefault(idCount, entry.FileId, out _);
                    seen++;
                }
            }

            ownFiles[index] = fileCount;
            ownSize[index] = size;
            ownCloudBytes[index] = cloudBytes;
        }
    }

    /// <summary>
    /// 逐文件算占用，结果写回 <c>jobs[i].Alloc</c>（硬链接阶段要用），同时按目录累加。
    ///
    /// ⚠️ 2026-11-15 起**每个文件都开句柄**（口径原因见 <see cref="FileAllocator"/>），
    /// 所以这一步从纯算术变成了 IO 密集：实测 60 µs/文件，13,078 个文件串行 787 ms，
    /// 占整个扫描耗时的七成。并行把它压回 100 ms 量级 —— 这是全句柄方案成立的前提。
    ///
    /// 并发写法有三处讲究：
    ///   1. 每个 job 只写自己那一格（`jobs[i].Alloc`），跨线程不冲突，用裸指针直接改原地。
    ///   2. 目录累加用 <c>Interlocked.Add</c>：每文件一次原子加，200 万文件约 40 ms；
    ///      换成「每线程一份 long[dirCount]」在深盘上要几十 MB（8 万目录 × 16 线程 = 10 MB，
    ///      全盘目录更多时更糟），不值。
    ///   3. 小批量走串行：并行调度本身要几十 µs，比两千次句柄调用还贵。
    /// </summary>
    private long[] ResolveAllocations(List<FileJob> jobs, int dirCount, int cluster, CancellationToken ct)
    {
        var alloc = new long[dirCount];
        if (jobs.Count == 0)
            return alloc;

        var span = CollectionsMarshal.AsSpan(jobs);

        if (span.Length < ParallelAllocThreshold)
        {
            for (var i = 0; i < span.Length; i++)
            {
                ct.ThrowIfCancellationRequested();

                var a = FileAllocator.Resolve(span[i].Path, span[i].Length, cluster, _counters);
                span[i].Alloc = a;
                if (a != 0)
                    alloc[span[i].DirIndex] += a;
            }

            return alloc;
        }

        // CS8500（取托管类型 FileJob 的地址）是明知故犯，不是漏看：
        //   · 安全：fixed 钉住的是 jobs 的整个底层数组，GC 不动这块内存；数组里元素
        //     持有的 `Path` 引用照常由 GC 维护（钉住数组 ≠ 钉住它引用的对象），
        //     所以 `p[i] = job` 把整结构拷回去也不会把引用写坏 —— 这一句只为带上 Alloc。
        //   · 为什么要指针：Parallel.For 的 lambda 捕获不了 Span<FileJob>（ref struct），
        //     只能退化成「钉住 + 裸指针 + 下标」。改成 jobs[i] 索引器当然也能跑，
        //     但那是扫描最热的一段（每文件一次句柄调用），没测过之前不动它。
#pragma warning disable CS8500
        unsafe
        {
            fixed (FileJob* head = span)
            {
                var basePtr = (IntPtr)head;
                var opts = new ParallelOptions
                {
                    MaxDegreeOfParallelism = _allocThreads,
                    CancellationToken = ct,
                };

                Parallel.For(0, span.Length, opts, i =>
                {
                    var p = (FileJob*)basePtr;
                    var job = p[i];

                    var a = FileAllocator.Resolve(job.Path, job.Length, cluster, _counters);
                    job.Alloc = a;
                    p[i] = job;

                    if (a != 0)
                        Interlocked.Add(ref alloc[job.DirIndex], a);
                });
            }
        }
#pragma warning restore CS8500

        return alloc;
    }

    /// <summary>
    /// 硬链接归属：同一 FileId 的多个路径里，**按完整路径 Ordinal 排序取第一条**算占用，
    /// 其余记进 <c>Link</c>。
    ///
    /// ⚠️ 任何地方都不许写 <c>Alloc - Link</c> —— 那是扣两遍。对外去重口径直接看 <c>Alloc</c>。
    /// </summary>
    private static long[] ResolveHardLinks(List<FileJob> jobs, int dirCount, Dictionary<ulong, int> idCount)
    {
        var linkAlloc = new long[dirCount];

        List<int>? multi = null;
        for (var i = 0; i < jobs.Count; i++)
            if (idCount.TryGetValue(jobs[i].FileId, out var count) && count > 1)
                (multi ??= []).Add(i);

        if (multi is null)
            return linkAlloc;

        // 按完整路径排序，保证「第一条」是确定的 —— 换机器、换扫描顺序结果都一样
        var ordered = new List<FileJob>(multi.Count);
        foreach (var i in multi)
            ordered.Add(jobs[i]);
        ordered.Sort(static (a, b) => string.CompareOrdinal(a.Path, b.Path));

        var seen = new HashSet<ulong>(ordered.Count);
        foreach (var job in ordered)
        {
            if (seen.Add(job.FileId))
                continue; // 第一条保留占用

            linkAlloc[job.DirIndex] += job.Alloc;
        }

        return linkAlloc;
    }

    private static void Accumulate(
        List<DirRec> dirs,
        List<int> parentIndex,
        long[] alloc,
        long[] linkAlloc,
        List<int> ownFiles,
        List<long> ownSize,
        List<long> ownCloudBytes)
    {
        var span = CollectionsMarshal.AsSpan(dirs);

        // 自身值先落盘
        for (var i = 0; i < span.Length; i++)
        {
            span[i].SelfAlloc = alloc[i];
            span[i].Alloc = alloc[i];
            span[i].Link = linkAlloc[i];
            span[i].SelfSize = ownSize[i];
            span[i].Size = ownSize[i];
            span[i].FileCount = ownFiles[i];
            span[i].CloudBytes = ownCloudBytes[i];
        }

        // 逆序累加：dirs 是 DFS 压栈顺序，父一定在子之前，倒着走时子已经算完
        for (var i = span.Length - 1; i > 0; i--)
        {
            var parent = parentIndex[i];
            if (parent < 0 || parent >= i)
                continue;

            span[parent].Alloc += span[i].Alloc;
            span[parent].Link += span[i].Link;
            span[parent].Size += span[i].Size;
            span[parent].FileCount += span[i].FileCount;
            span[parent].CloudBytes += span[i].CloudBytes;

            // 只传 Denied，不传 SelfDenied —— 父级只是「子树里有禁区」，
            // 它自己没被拒，不能进 deniedCount。
            if (span[i].Denied)
                span[parent].Denied = true;
        }

        // ParentPath 最后统一填，避免枚举期反复查表
        for (var i = 1; i < span.Length; i++)
        {
            var parent = parentIndex[i];
            if (parent >= 0)
                span[i].ParentPath = span[parent].Path;
        }

    }

    /// <summary>
    /// 把 NTFS 元数据记到卷根那一条上（口径见 <see cref="DirRec.MetaBytes"/>）。
    ///
    /// NtQuery 拿不到卷句柄，只报量得到的部分：枚举时顺手累加的目录索引块
    /// （<c>_indexAllocBytes</c>）+ <see cref="MetaProbe"/> 按名字查到的
    /// <c>$MFT</c> / <c>$MFTMirr</c> / <c>$AttrDef</c> / <c>$UpCase</c> 与根目录索引块。
    /// <c>$LogFile</c> / <c>$Bitmap</c> / <c>$Boot</c> / <c>$Secure</c> / <c>$Extend</c> 子树
    /// 读不到，仍留在 hidden 里 —— 卡片上只放量出来的数，不推算。
    /// </summary>
    private void ApplyMetaBytes(List<DirRec> dirs)
    {
        if (dirs.Count == 0)
            return;

        var root = dirs[0];
        root.MetaBytes = _indexAllocBytes + MetaProbe.Probe(root.Path);
        dirs[0] = root;
    }

    /// <summary>
    /// 应用 <c>MinSizeBytes</c> 门槛。门槛只决定「进不进结果」，**不影响已经累加好的父目录值** ——
    /// 否则卷根的总数会跟着门槛变，那就不是同一个口径了。
    /// </summary>
    private DirRec[] BuildResult(List<DirRec> dirs)
    {
        var threshold = _request.MinSizeBytes;
        if (threshold <= 0)
            return dirs.ToArray();

        var span = CollectionsMarshal.AsSpan(dirs);
        var result = new List<DirRec>(span.Length);
        for (var i = 0; i < span.Length; i++)
            // 门槛用 Size（逻辑大小）不是 Alloc —— 对齐 PS collect.ps1:417 `$record.Size -ge $minBytes`。
            // 云占位目录 alloc≈0（数据在云端）但逻辑大小可观，用 Alloc 会把它们整棵漏掉
            // （实测 CrossDevice 23.6 GB 云占位目录被误过滤，全盘 Size 对账暴露）。
            if (i == 0 || span[i].Size >= threshold || span[i].Denied)
                result.Add(span[i]);

        return result.ToArray();
    }

    private static bool IsCloudRoot(string path, IReadOnlyList<string>? roots)
    {
        if (roots is null || roots.Count == 0)
            return false;

        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root))
                continue;
            if (path.Length >= root.Length
                && path.AsSpan(0, root.Length).Equals(root, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (_directoryBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_directoryBuffer);
            _directoryBuffer = IntPtr.Zero;
        }
    }
}
