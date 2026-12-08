using System.Diagnostics;
using System.Runtime.CompilerServices;
using Panz.Core.Scan.NtQuery;

namespace Panz.Core.Scan.Mft;

/// <summary>
/// <see cref="IFileSystemScanner"/> 的第二实现：直读 NTFS 的 $MFT。
///
/// 和 <see cref="NtQueryScanner"/> 的关系是**按卷能力路由，且不回退**（2026-12-07 用户定）：
///   · 提权 + NTFS → 走这里；其余（普通权限 / ReFS / exFAT / 网络盘）由调用方选 NtQuery
///   · **卷打不开就是错**，不偷偷换引擎 —— 静默换引擎会让用户面对一次慢 20 倍的扫描，
///     而快照里的 engine 又变了，事后谁也说不清「为什么这次数字不一样」
///   · 机械盘上差一个数量级（实测 F 盘 355 s → 11 s），SSD 上是 18 s → 几秒
///
/// 口径（2026-12-07 用 WizTree 4.34 的 CSV 对 C/F 两盘逐目录核过）：
///   · **硬链接沿用现有规则**：同一 FileId 的多个路径按完整路径 Ordinal 排序，
///     第一条算占用、其余记 Link。**不是** WizTree 的「遍历顺序第一条」——
///     那个规则会让 WinSxS 的归属每次扫描都可能换位置（实测 C 盘两套规则差 3.5 GB）。
///   · 云占位按文件属性位判（同 NtQuery 版），alloc 记 0、逻辑大小照计。
///   · ADS 计入 alloc：MFT 里命名流是独立 $DATA 属性，各取整到簇后相加。
///     `Steam\config\stplug-in` 实测 483,328 B，与句柄口径逐字节相同。
/// </summary>
public sealed class MftScanner : IFileSystemScanner, IScanDiagnostics
{
    /// <summary>
    /// 落库的引擎名，恒为 <c>mft</c>：这个类不再回退，跑不出结果就抛异常。
    /// engine 已不是 delta 判据（2026-12-07 收窄到 (root, mode)，跨引擎照样连着算），
    /// 但名字仍必须是实际用上的那个 —— 面板「引擎 / 耗时」列靠它解释
    /// 「升级那一次 delta 为什么会跳」。所以不能出现「标着 mft、实际是逐目录枚举」的快照。
    /// </summary>
    public string Engine => "mft";

    public ScanTimings? LastTimings { get; private set; }

    public ScanCounters? LastCounters { get; private set; }

    public IReadOnlyList<string> LastDeniedPaths { get; private set; } = [];

    /// <summary>最近一次扫描的诊断摘要（fixup 失败记录数、$ATTRIBUTE_LIST 跟随数、孤儿数）。</summary>
    public string? LastNote { get; private set; }

    /// <summary>调试：把卷根直属文件的解析结果带出来。只在 CLI 探针里打开。</summary>
    public bool DebugFiles { get; set; }

    public IReadOnlyList<string> LastDebugLines { get; private set; } = [];

    /// <summary>调试：文件名包含这个子串时，把它的属性级细节带出来。</summary>
    public string? DebugRecordName { get; set; }

    /// <summary>调试：列出这个目录下的直属文件（记录号 / 大小 / 占用 / 属性位）。</summary>
    public string? DebugDirPath { get; set; }

    /// <summary>调试：把这一条记录的 Parse 结果原样打出来（判断标志位有没有置上）。</summary>
    public long? DebugRecordNumber { get; set; }

    /// <summary>审计：把「已用里没进树」的字节按归属拆开（--audit）。</summary>
    public bool Audit { get; set; }

    public IReadOnlyList<string> LastAuditLines { get; private set; } = [];

    public IReadOnlyList<string> LastDebugDirLines { get; private set; } = [];

    public IReadOnlyList<string> LastDebugRecordLines { get; private set; } = [];

    /// <summary>孤儿目录明细（--orphans 打印）。</summary>
    public IReadOnlyList<string> LastOrphanLines { get; private set; } = [];

    public IReadOnlyList<string> LastDebugRecordDumps { get; private set; } = [];

    public bool CanHandle(VolumeTarget volume, ScanMode mode)
    {
        // MFT 要靠卷句柄，普通权限一定打不开 —— 直接让路由去选 NtQuery，
        // 免得每次扫描先试一次再失败。
        if (mode != ScanMode.Elevated)
            return false;

        if (MftNative.DevicePathOf(volume.Root) is null)
            return false;

        // **只认 NTFS，文件系统读不出来也算「其余」**（2026-12-07 用户定：NTFS + 管理员才走 MFT）。
        // 以前这里对空字符串放行，理由是「真打不开会在 ScanAsync 里回退」—— 现在不回了，
        // 放行就等于让一个可能不是 NTFS 的卷直接失败，不如交给 NtQuery。
        var fs = volume.FileSystem;
        return fs is not null && fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
    }

    public async IAsyncEnumerable<DirRec> ScanAsync(
        ScanRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!CanHandle(request.Volume, request.Mode))
            throw new NotSupportedException($"volume {request.Volume} is not supported by {nameof(MftScanner)}");

        ct.ThrowIfCancellationRequested();

        MftSession? session = null;
        DirRec[] records;

        try
        {
            session = new MftSession(request)
            {
                DebugEnabled = DebugFiles,
                DebugName = DebugRecordName,
                DebugDir = DebugDirPath,
                DebugRecordNo = DebugRecordNumber,
                AuditEnabled = Audit,
            };
            records = await Task.Run(() => session.Run(ct), ct).ConfigureAwait(false);

            LastTimings = session.Timings;
            LastCounters = session.Counters;
            LastDeniedPaths = [];
            LastNote = session.Note;
            LastDebugLines = session.DebugRootFiles;
            LastDebugRecordDumps = session.DebugRecordDumps;
            LastDebugDirLines = session.DebugDirLines;
            LastDebugRecordLines = session.DebugRecordLines;
            LastAuditLines = session.AuditLines;
            LastOrphanLines = session.OrphanLines;
        }
        finally
        {
            session?.Dispose();
        }

        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            yield return record;
        }
    }
}

/// <summary>
/// 卷读不了（非 NTFS、BitLocker 锁、句柄被独占、卷数据结构异常）。
/// **对调用方是硬错误**：这张卡不再静默回退到逐目录枚举（2026-12-07 用户定），
/// Helper 捕获它 → 记日志 + 非零退出，App 提示「这次没扫成」，而不是给一份慢 20 倍的快照。
/// </summary>
public sealed class MftUnavailableException(string message) : Exception(message);

/// <summary>
/// 一次 MFT 扫描的全部状态。流程与 <c>ScanSession</c> 的四个阶段对应，只是
/// 「枚举 + 分配」被一次顺序读取代：
///   1. 读 $MFT（分块顺序读，两遍：第一遍建索引，第二遍补 $ATTRIBUTE_LIST 溢出）
///   2. 建路径（目录缓存后拼文件路径）
///   3. 硬链接（按完整路径排序，同 NtQuery 版）
///   4. 逆先序累加
/// </summary>
internal sealed class MftSession : IDisposable
{
    private const ulong RootRecord = 5;

    /// <summary>每批读 256 条记录（1 KB 记录 ⇒ 256 KB）。太小系统调用多，太大占内存且不流式。</summary>
    private const int BatchRecords = 256;

    private readonly ScanRequest _request;
    private readonly ScanTimings _timings = new();
    private readonly ScanCounters _counters = new();

    private readonly MftNamePool _pool = new();
    private readonly List<MftNameRef> _names = new();

    /// <summary>
    /// $ATTRIBUTE_LIST 溢出的名字。key 是基础记录号 —— 只对 1 万量级的记录存在，
    /// 用字典而不是给每条记录留字段（145 万条 × 8 B 不值）。
    /// </summary>
    private readonly Dictionary<int, List<MftNameRef>> _extensionNames = [];

    private readonly Dictionary<int, List<ulong>> _attrListByBase = [];

    /// <summary>非驻留的 $ATTRIBUTE_LIST：列表本身在盘上，要等这一遍读完再回读。</summary>
    private readonly List<(ulong RecordNo, long DataSize, MftVolume.Run[] Runs)> _pendingAttrLists = [];

    private MftVolume? _volume;
    private MftRecordInfo[] _entries = [];
    private string[] _dirPath = [];

    /// <summary>
    /// 整个 $MFT 的原始字节。**这是和 WizTree 的耗时差所在**：
    /// 分块读 + 事后回读一遍补 $ATTRIBUTE_LIST，等于把同样的 1.66 GB 读两次
    /// （F 盘实测 enum 9.8 s + alloc 9.7 s，171 MB/s 是那块盘的顺序读上限）。
    /// 全量进内存后只有一遍 IO，第二遍是内存访问。
    /// 超过 <see cref="MaxCachedMftBytes"/> 就退回两遍顺序读 —— 别把磁盘工具做成内存杀手。
    /// </summary>
    private byte[]? _mftRaw;

    private const long MaxCachedMftBytes = 2_000_000_000;

    private string _rootPath = "C:\\";
    private string _extendPath = "";

    private int _badRecords;
    private int _badMagic;
    private int _badUnused;
    private int _badFixup;
    private int _usedRecords;
    private int _hasAttrList;
    private int _foundAttrList;
    private int _nonResidentAL;
    private int _nonResidentFailed;
    private int _nonResidentEmpty;

    /// <summary>卷的直接 IO 按扇区对齐。NTFS 的簇不会小于它。</summary>
    private const int SectorSize = 512;

    /// <summary>记录号 0..11 是 NTFS 保留的元数据文件（$Extend 是第 11 条，目录）。</summary>
    private const int MetadataRecords = 12;

    /// <summary>$Extend 的固定记录号。</summary>
    private const uint ExtendRecord = 11;
    private int _wantedHits;
    private int _mergeParseFail;
    private int _mergeBaseInvalid;
    private int _attributeListFollowed;
    private long _metaBytes;

    /// <summary>
    /// 每条记录是否属于「NTFS 元数据」：0 = 未判定，1 = 是，2 = 不是。
    /// $Extend 整棵子树靠父链记忆化判定（见 <see cref="MarkMetaRecords"/>）。
    /// </summary>
    private byte[] _metaMark = [];
    private int _orphans;
    private int _namesFromExtension;
    private int _skippedLinks;
    private int _fileCount;

    public MftSession(ScanRequest request)
    {
        _request = request;
    }

    /// <summary>调试开关：收集卷根直属文件的解析结果，用于定位「占用离谱」这类问题。</summary>
    public bool DebugEnabled { get; init; }

    /// <summary>调试：文件名包含这个子串的记录，把属性级细节打出来（最多 5 条）。</summary>
    public string? DebugName { get; init; }

    /// <summary>调试：列出这个目录的直属文件。alloc=0 且 size>1 GB 的顺便打属性。</summary>
    public string? DebugDir { get; init; }

    public List<string> DebugRecordDumps { get; } = [];

    public List<string> DebugDirLines { get; } = [];

    public long? DebugRecordNo { get; init; }

    public List<string> DebugRecordLines { get; } = [];

    /// <summary>孤儿目录明细（最多 200 条）：记录号 / 父号 / 名字 / 断在哪。</summary>
    public List<string> OrphanLines { get; } = [];

    /// <summary>审计开关：把「已用里没进树」的字节按归属拆开。</summary>
    public bool AuditEnabled { get; init; }

    public List<string> AuditLines { get; } = [];

    public List<string> DebugRootFiles { get; } = [];

    public ScanTimings Timings => _timings;
    public ScanCounters Counters => _counters;

    public string Note =>
        $"mft records={_volume?.RecordCount ?? 0} used={_usedRecords} bad={_badRecords} " +
        $"(magic={_badMagic} unused={_badUnused} fixup={_badFixup}) " +
        $"hasAL={_hasAttrList} foundAL={_foundAttrList} nonResAL={_nonResidentAL} " +
        $"nonResFail={_nonResidentFailed} nonResEmpty={_nonResidentEmpty} " +
        $"hits={_wantedHits} badParse={_mergeParseFail} badBase={_mergeBaseInvalid} " +
        $"merged={_attributeListFollowed} extNames={_namesFromExtension} meta={_metaBytes} " +
        $"orphans={_orphans} skipped={_skippedLinks} " +
        $"frags={_volume?.FragmentCount ?? 0} " +
        $"cached={(_mftRaw is not null ? "yes" : "no")}";

    public DirRec[] Run(CancellationToken ct)
    {
        var total = Stopwatch.StartNew();

        _rootPath = NormalizeRoot(_request.Volume.Root);
        _extendPath = _rootPath + "$Extend";

        _volume = MftVolume.TryOpen(_request.Volume.Root, out var error)
                  ?? throw new MftUnavailableException(error);

        try
        {
            var sw = Stopwatch.StartNew();
            ReadAllRecords(ct);
            _timings.EnumerateMs = sw.Elapsed.TotalMilliseconds;

            ProcessNonResidentAttributeLists();

            sw.Restart();
            FollowAttributeLists(ct);
            _timings.AllocateMs = sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            var (dirs, parentIndex, dirIndexByRecord) = BuildDirectoryTree();
            var dirCount = dirs.Count;
            var (ownAlloc, ownSize, ownFiles, ownCloud) = AggregateFiles(dirIndexByRecord, dirCount);
            var linkAlloc = ResolveHardLinks(dirIndexByRecord, dirCount);
            _timings.LinkMs = sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            Accumulate(dirs, parentIndex, ownAlloc, linkAlloc, ownFiles, ownSize, ownCloud);
            var result = ApplyThreshold(dirs);

            // 元数据占用挂在卷根那一条上，供 build 写进 totals（面板单独出卡片）。
            for (var r = 0; r < result.Length; r++)
            {
                if (string.Equals(result[r].Path, _rootPath, StringComparison.OrdinalIgnoreCase))
                {
                    result[r].MetaBytes = _metaBytes;
                    break;
                }
            }
            _timings.AccumulateMs = sw.Elapsed.TotalMilliseconds;

            if (AuditEnabled)
                RunAudit(dirIndexByRecord);

            if (!string.IsNullOrEmpty(DebugName))
                DumpMatchingRecords();

            if (!string.IsNullOrEmpty(DebugDir))
                DumpDirectory(DebugDir);

            if (DebugRecordNo is { } rn)
                DumpOneRecord(rn);

            _timings.Dirs = dirs.Count;
            _timings.Files = _fileCount;
            _timings.AllocThreads = 1;
            // 介质要真探一次，不能写死。MFT 路径不按介质调线程（单线程顺序读 MFT），
            // 但日志里那行 media 是排查「这次扫描为什么慢」时唯一的介质依据 ——
            // 写死 false 会让 HDD 显示成 ssd（2026-12-08 实测 F 盘 WD40EZRZ 就这么被标错，
            // 顺着日志查枚举开销时先得回头核实盘到底是啥）。
            // 探测失败返回 false、按 ssd 处理，与 ScanSession 的 _isHdd 同口径。
            _timings.IsHdd = VolumeInfo.Describe(_request.Volume.Root).IsHdd;
            return result;
        }
        finally
        {
            _timings.TotalMs = total.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>把名字匹配 <see cref="DebugName"/> 的记录（最多 5 条）按属性级 dump 出来。</summary>
    private unsafe void DumpMatchingRecords()
    {
        var volume = _volume!;
        var recordSize = volume.BytesPerRecord;
        var buffer = new byte[recordSize];
        var wanted = DebugName.AsSpan();

        for (var i = 0; i < _entries.Length && DebugRecordDumps.Count < 5; i++)
        {
            ref var e = ref _entries[i];
            if (!e.InUse || e.NameCount == 0)
                continue;

            var name = _pool.Slice(_names[e.FirstName].NameOffset, _names[e.FirstName].NameLength);
            if (name.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            volume.ReadLogical((long)i * recordSize, buffer, 0, recordSize);

            fixed (byte* p = buffer)
            {
                var text = MftRecordParser.Describe(p, recordSize, volume.BytesPerCluster);
                DebugRecordDumps.Add($"record {i} name={new string(name)}\n{text}");
            }
        }
    }

    /// <summary>
    /// 列一个目录的直属文件。**为什么需要**：逐目录对账只告出「某个目录 self 少了 96 GB」，
    /// 是哪个文件、属性长什么样，只看聚合值是猜的（2026-12-07 猜了三轮）。
    /// </summary>
    private unsafe void DumpDirectory(string targetPath)
    {
        var volume = _volume!;
        var recordSize = volume.BytesPerRecord;
        // _dirPath 里的路径不带尾部反斜杠（卷根除外），这里两边都裁掉再比。
        var want = targetPath.Replace('/', '\\').TrimEnd('\\');

        var target = -1;
        for (var i = 0; i < _dirPath.Length; i++)
        {
            if (_dirPath[i] is not null
                && string.Equals(_dirPath[i].TrimEnd('\\'), want, StringComparison.OrdinalIgnoreCase))
            {
                target = i;
                break;
            }
        }

        if (target < 0)
        {
            DebugDirLines.Add($"(未找到目录 {want})");
            return;
        }

        var buffer = new byte[recordSize];
        var total = _entries.Length;

        DebugDirLines.Add($"目录 {want} (record {target})，直属文件：");

        for (var i = 0; i < total; i++)
        {
            ref var e = ref _entries[i];
            if (!e.InUse || e.IsDirectory)
                continue;

            foreach (var (parent, name) in EnumerateNames(i))
            {
                if (parent != target)
                    continue;

                var nm = _pool.Slice(name.NameOffset, name.NameLength).ToString();
                DebugDirLines.Add($"  rec={i} size={e.Size} alloc={e.Alloc} attrs=0x{e.Attributes:X8} {nm}");

                if (e.Alloc == 0 && e.Size > (1L << 30))
                {
                    volume.ReadLogical((long)i * recordSize, buffer, 0, recordSize);
                    fixed (byte* p = buffer)
                        DebugDirLines.Add(MftRecordParser.Describe(p, recordSize, volume.BytesPerCluster));
                }

                break;
            }
        }
    }

    /// <summary>
    /// 只看一条记录：Parse 的结论 vs 直接从字节里找 $ATTRIBUTE_LIST 的结论。
    /// 两者不一致就说明标志位没置上（2026-12-07：$ATTRIBUTE_LIST 明明在记录里，
    /// hasAL 却没算到它，只能靠这个对照定位）。
    /// </summary>
    private unsafe void DumpOneRecord(long recordNumber)
    {
        if (recordNumber < 0 || recordNumber >= _entries.Length)
        {
            DebugRecordLines.Add($"(记录号 {recordNumber} 越界)");
            return;
        }

        var volume = _volume!;
        var recordSize = volume.BytesPerRecord;
        var idx = (int)recordNumber;

        ref var e = ref _entries[idx];
        DebugRecordLines.Add($"record {recordNumber}: queuedAL={_nonResidentAL} mergedAL={_attributeListFollowed} "
                             + $"inBaseList={_attrListByBase.ContainsKey(idx)} ");
        DebugRecordLines.Add($"record {recordNumber}: InUse={e.InUse} Dir={e.IsDirectory} "
                             + $"Names={e.NameCount} attrs=0x{e.Attributes:X8} size={e.Size} alloc={e.Alloc} "
                             + $"HasAL={e.HasAttributeList} BaseRef={e.BaseRef} HasData={e.HasData}");

        var buffer = new byte[recordSize];
        volume.ReadLogical(recordNumber * recordSize, buffer, 0, recordSize);

        fixed (byte* p = buffer)
        {
            var loc = MftRecordParser.FindAttributeList(p, recordSize);
            DebugRecordLines.Add($"FindAttributeList: Found={loc.Found} Resident={loc.IsResident} "
                                 + $"valueOff={loc.ValueOffset} valueLen={loc.ValueLength} "
                                 + $"runOff={loc.RunListOffset} runLen={loc.RunListLength} dataSize={loc.DataSize}");

            var names = new List<MftNameRef>(4);
            var ok = MftRecordParser.Parse(p, recordSize, (ulong)recordNumber, _pool, names, out var info,
                null, volume.BytesPerCluster);
            DebugRecordLines.Add($"Parse fresh: ok={ok} HasAL={info.HasAttributeList} BaseRef={info.BaseRef} "
                                 + $"size={info.Size} alloc={info.Alloc} HasData={info.HasData}");
            DebugRecordLines.Add(MftRecordParser.Describe(p, recordSize, volume.BytesPerCluster));
        }

        // 缓存副本 vs 直接读：两份不一致说明「内存里的 $MFT」和逻辑偏移对不上，
        // 那 Pass 1 看到的就是别的记录（正文里的 AL 自然也就查不到）。
        if (_mftRaw is not null)
        {
            var at = recordNumber * recordSize;
            if (at < 0 || at + recordSize > _mftRaw.Length)
            {
                DebugRecordLines.Add($"(缓存副本不含该记录: at={at} len={_mftRaw.Length})");
                return;
            }

            fixed (byte* cp = _mftRaw)
            {
                var cr = cp + at;
                var loc2 = MftRecordParser.FindAttributeList(cr, recordSize);
                DebugRecordLines.Add($"缓存副本: magic=0x{MftRecordParser.U32(cr):X8} usedSize={MftRecordParser.U32(cr + 24)} "
                                     + $"attrsOff={MftRecordParser.U16(cr + 20)} "
                                     + $"FindAL Found={loc2.Found} Resident={loc2.IsResident} dataSize={loc2.DataSize} "
                                     + $"seq={MftRecordParser.U16(cr + 16)} baseRef=0x{MftRecordParser.U64(cr + 32):X16}");

                var n = Math.Min(48, recordSize);
                var a = new byte[n];
                var b = new byte[n];
                for (var k = 0; k < n; k++)
                {
                    a[k] = cr[k];
                    b[k] = buffer[k];
                }

                DebugRecordLines.Add("缓存前 48 字节: " + Convert.ToHexString(a));
                DebugRecordLines.Add("直读前 48 字节: " + Convert.ToHexString(b));

                var used = (int)Math.Min(MftRecordParser.U32(cr + 24), (uint)recordSize);
                var all = new byte[used];
                for (var k = 0; k < used; k++)
                    all[k] = cr[k];
                DebugRecordLines.Add($"记录全文 {used} 字节: " + Convert.ToHexString(all));

                if (loc2.Found && !loc2.IsResident)
                {
                    var rl = new byte[16];
                    for (var k = 0; k < 16; k++)
                        rl[k] = cr[loc2.RunListOffset + k];
                    DebugRecordLines.Add($"runOff={loc2.RunListOffset} runLen={loc2.RunListLength} "
                                         + $"runlist16={Convert.ToHexString(rl)} "
                                         + $"decodeRuns={MftRecordParser.DecodeRunList(cr + loc2.RunListOffset, loc2.RunListLength).Length} "
                                         + $"countClusters={MftRecordParser.CountAllocatedClusters(cr + loc2.RunListOffset, loc2.RunListLength)}");
                }
            }
        }
    }

    private static string NormalizeRoot(string root)
    {
        var r = root.Replace('/', '\\').TrimEnd('\\');
        return r + "\\";
    }

    // ---------------------------------------------------------------- 1. 读记录

    /// <summary>
    /// 顺序读整个 $MFT。每批的缓冲**整个 pin 住**再用指针走 —— 逐条 fixed 会让
    /// 145 万次扫描变成 145 万次 pin/unpin。
    /// </summary>
    private unsafe void ReadAllRecords(CancellationToken ct)
    {
        var volume = _volume!;
        var recordSize = volume.BytesPerRecord;
        var total = volume.RecordCount;
        // 记录数一定在 int 范围内（4 TB 卷、1 KB 记录 = 40 亿条是理论上限，实际几百万）。
        if (total > int.MaxValue)
            throw new MftUnavailableException($"$MFT 记录数 {total} 超出单数组上限");

        _entries = new MftRecordInfo[(int)total];
        _dirPath = new string[(int)total];

        var totalBytes = total * recordSize;
        var useCache = totalBytes <= MaxCachedMftBytes
                       && Environment.GetEnvironmentVariable("PANZ_MFT_NO_CACHE") != "1";

        if (useCache)
        {
            _mftRaw = new byte[totalBytes];
            volume.ReadLogical(0, _mftRaw, 0, _mftRaw.Length);
        }

        var batch = new byte[recordSize * BatchRecords];

        for (long start = 0; start < total; start += BatchRecords)
        {
            ct.ThrowIfCancellationRequested();

            var count = (int)Math.Min(BatchRecords, total - start);
            var baseOffset = 0;

            if (_mftRaw is not null)
            {
                baseOffset = (int)(start * recordSize);
            }
            else
            {
                volume.ReadLogical(start * recordSize, batch, 0, count * recordSize);
            }

            var source = _mftRaw ?? batch;

            fixed (byte* head = source)
            {
                for (var i = 0; i < count; i++)
                {
                    var recordNo = (ulong)(start + i);
                    var first = _names.Count;
                    var recPtr = head + baseOffset + i * recordSize;

                    // 坏记录分三类，否则「bad=20 万」看不出是没用的空闲记录还是解挂了。
                    if (MftRecordParser.U32(recPtr) != 0x454C4946)
                    {
                        _badMagic++;
                        _badRecords++;
                        continue;
                    }

                    if ((MftRecordParser.U16(recPtr + 22) & 0x0001) == 0)
                    {
                        _badUnused++;
                        _badRecords++;
                        continue;
                    }

                    if (!MftRecordParser.Parse(recPtr, recordSize, recordNo,
                            _pool, _names, out var info, null, volume.BytesPerCluster))
                    {
                        if (_names.Count > first)
                            _names.RemoveRange(first, _names.Count - first);
                        _badFixup++;
                        _badRecords++;
                        continue;
                    }

                    // 扩展记录：属性属于基础记录，这一遍不收（见 FollowAttributeLists）。
                    if (info.BaseRef != 0)
                    {
                        if (_names.Count > first)
                            _names.RemoveRange(first, _names.Count - first);
                        continue;
                    }

                    var kept = MftRecordParser.PickNames(_names, first, info.NameCount);
                    if (kept < info.NameCount)
                        _names.RemoveRange(first + kept, info.NameCount - kept);
                    info.NameCount = kept;

                    _entries[recordNo] = info;
                    _usedRecords++;

                    // $ATTRIBUTE_LIST 可能本身是非驻留的（列表太大，塞不进 1 KB 记录），
                    // 那种只能把 runlist 记下来、读完这一遍再去盘上取内容。
                    if (info.HasAttributeList)
                    {
                        _hasAttrList++;
                        var rec = head + baseOffset + i * recordSize;
                        var loc = MftRecordParser.FindAttributeList(rec, recordSize);
                        if (loc.Found)
                        {
                            _foundAttrList++;
                            if (DebugRecordNo is { } dn2 && recordNo == (ulong)dn2)
                                DebugRecordLines.Add($"pass1 #{recordNo}: FindAL Found=yes Resident={loc.IsResident} "
                                                     + $"valueLen={loc.ValueLength} dataSize={loc.DataSize}");

                            if (loc.IsResident)
                            {
                                var refs = new List<ulong>(8);
                                MftRecordParser.CollectAttributeList(rec + loc.ValueOffset, loc.ValueLength, refs);
                                if (refs.Count > 0)
                                    _attrListByBase[(int)recordNo] = Deduplicate(refs);
                            }
                            else
                            {
                                var runs = MftRecordParser.DecodeRunList(rec + loc.RunListOffset, loc.RunListLength);
                                if (DebugRecordNo is { } dn && recordNo == (ulong)dn)
                                    DebugRecordLines.Add($"pass1 #{recordNo}: 非驻留 AL runLen={loc.RunListLength} "
                                                         + $"runs={runs.Length} dataSize={loc.DataSize} "
                                                         + $"guard={(runs.Length > 0 && loc.DataSize is > 0 and <= 4 << 20)}");

                                if (runs.Length > 0 && loc.DataSize is > 0 and <= 4 << 20)
                                {
                                    _pendingAttrLists.Add((recordNo, loc.DataSize, runs));
                                    _nonResidentAL++;
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// 读非驻留的 $ATTRIBUTE_LIST 的内容。列表本身是一个文件流（`data.1` 那份 24 KB / 9 簇），
    /// 按 runlist 拿物理位置直接读，不经过路径 —— 它不在命名空间里。
    /// </summary>
    private unsafe void ProcessNonResidentAttributeLists()
    {
        if (_pendingAttrLists.Count == 0)
            return;

        var volume = _volume!;

        foreach (var (recordNo, dataSize, runs) in _pendingAttrLists)
        {
            // 卷句柄的 ReadFile **要求读取长度按扇区对齐**。列表大小是「实际字节数」
            // （data.1 那份 24,704 B = 48.25 扇区），直接拿去读会被拒 —— 表现就是
            // 「$ATTRIBUTE_LIST 明明找到了，一条也没并进来」（2026-12-07 踩）。
            // 缓冲多留一个扇区，长度上取整到 512。
            var bytes = new byte[dataSize + SectorSize];
            var written = 0;
            var ok = true;

            foreach (var run in runs)
            {
                var want = (int)Math.Min(run.Clusters * volume.BytesPerCluster, dataSize - written);
                if (want <= 0)
                    break;

                want = (want + SectorSize - 1) & ~(SectorSize - 1);
                if (written + want > bytes.Length)
                    want = bytes.Length - written;

                if (!volume.TryReadClusters(run.Lcn, want, bytes, written))
                {
                    ok = false;
                    break;
                }

                written += want;
            }

            if (!ok || written == 0)
            {
                _nonResidentFailed++;
                continue;
            }

            var refs = new List<ulong>(32);
            fixed (byte* p = bytes)
                MftRecordParser.CollectAttributeList(p, written, refs);

            if (refs.Count > 0)
                _attrListByBase[(int)recordNo] = Deduplicate(refs);
            else
                _nonResidentEmpty++;
        }

        _pendingAttrLists.Clear();
    }

    private static List<ulong> Deduplicate(List<ulong> refs)
    {
        var seen = new HashSet<ulong>(refs.Count);
        var list = new List<ulong>(refs.Count);
        foreach (var r in refs)
            if (seen.Add(r))
                list.Add(r);
        return list;
    }

    /// <summary>
    /// 第二遍：把 $ATTRIBUTE_LIST 指向的扩展记录里的属性并回基础记录。
    ///
    /// 不跟的后果不是「数字小一点」，是**整个文件消失**：C 盘实测 11,816 条基础记录受影响，
    /// 漏掉 7,696 条路径。第二条顺序读而不是按记录号随机 IOCTL —— 机械盘上后者是
    /// 1.2 万次 seek，前面省下的时间全还回去。
    /// </summary>
    private unsafe void FollowAttributeLists(CancellationToken ct)
    {
        if (_attrListByBase.Count == 0)
            return;

        var wanted = new HashSet<long>();
        foreach (var list in _attrListByBase.Values)
            foreach (var r in list)
                wanted.Add((long)r);

        var volume = _volume!;
        var recordSize = volume.BytesPerRecord;
        var total = volume.RecordCount;
        var batch = new byte[recordSize * BatchRecords];

        for (long start = 0; start < total; start += BatchRecords)
        {
            ct.ThrowIfCancellationRequested();

            var count = (int)Math.Min(BatchRecords, total - start);
            var baseOffset = 0;

            if (_mftRaw is not null)
            {
                baseOffset = (int)(start * recordSize);
            }
            else
            {
                volume.ReadLogical(start * recordSize, batch, 0, count * recordSize);
            }

            var source = _mftRaw ?? batch;

            fixed (byte* head = source)
            {
                for (var i = 0; i < count; i++)
                {
                    var recordNo = start + i;
                    if (!wanted.Contains(recordNo))
                        continue;

                    _wantedHits++;

                    var first = _names.Count;

                    if (!MftRecordParser.Parse(head + baseOffset + i * recordSize, recordSize, (ulong)recordNo,
                            _pool, _names, out var info, null, volume.BytesPerCluster,
                            alreadyFixed: _mftRaw is not null))
                    {
                        _mergeParseFail++;
                        if (_names.Count > first)
                            _names.RemoveRange(first, _names.Count - first);
                        continue;
                    }

                    var baseIndex = (int)info.BaseRef;
                    if (info.BaseRef == 0 || baseIndex < 0 || baseIndex >= _entries.Length
                        || !_entries[baseIndex].InUse)
                    {
                        _mergeBaseInvalid++;
                        if (_names.Count > first)
                            _names.RemoveRange(first, _names.Count - first);
                        continue;
                    }

                    var kept = MftRecordParser.PickNames(_names, first, info.NameCount);
                    info.NameCount = kept;

                    ref var b = ref _entries[baseIndex];
                    b.Alloc += info.Alloc;
                    b.IndexAlloc += info.IndexAlloc;
                    if (!b.HasData && info.HasData)
                    {
                        b.HasData = true;
                        b.Size = info.Size;
                    }
                    b.HasReparsePoint |= info.HasReparsePoint;
                    if (b.Attributes == 0)
                        b.Attributes = info.Attributes;

                    if (kept > 0)
                    {
                        if (!_extensionNames.TryGetValue(baseIndex, out var list))
                        {
                            list = new List<MftNameRef>(kept);
                            _extensionNames[baseIndex] = list;
                        }

                        for (var k = 0; k < kept; k++)
                            list.Add(_names[first + k]);
                    }

                    if (_names.Count > first)
                        _names.RemoveRange(first, _names.Count - first);

                    _attributeListFollowed++;
                }
            }
        }
    }

    // ---------------------------------------------------------------- 2. 建树

    /// <summary>
    /// 按父子关系建目录树，DFS 产出。顺序与串行 NtQuery 版一致（子目录正序压栈）。
    ///
    /// 排除规则（和 NtQuery 版同口径）：
    ///   · 重解析点目录不跟 —— 符号链接 / 挂载点会绕成环或跑到别的卷；云同步根例外
    ///   · SVI 有 VSS 值时整棵跳过 —— 否则会和「还原点」那一条重复计
    /// </summary>
    private (List<DirRec> Dirs, List<int> ParentIndex, int[] DirIndexByRecord) BuildDirectoryTree()
    {
        var total = _entries.Length;
        var dirs = new List<DirRec>(1 << 16);
        var parentIndex = new List<int>(1 << 16);
        var dirIndexByRecord = new int[total];
        Array.Fill(dirIndexByRecord, -1);

        var firstChild = new int[total];
        var nextSibling = new int[total];
        Array.Fill(firstChild, -1);
        Array.Fill(nextSibling, -1);

        for (var i = 0; i < total; i++)
        {
            ref var e = ref _entries[i];
            if (!e.InUse || !e.IsDirectory)
                continue;

            // 名字可能在扩展记录里（见 TryGetNameRecord），不能只看 e.NameCount。
            if (!TryGetNameRecord(i, out var parentRecord, out _))
                continue;

            var parent = (int)parentRecord;
            if (parent < 0 || parent >= total || parent == i)
                continue;

            ref var p = ref _entries[parent];
            if (!p.InUse || !p.IsDirectory)
                continue;

            nextSibling[i] = firstChild[parent];
            firstChild[parent] = i;
        }

        var stack = new Stack<(int Record, int ParentIndex)>();
        stack.Push(((int)RootRecord, -1));

        while (stack.Count > 0)
        {
            var (record, parent) = stack.Pop();

            if (record < 0 || record >= total)
                continue;

            ref var entry = ref _entries[record];
            if (!entry.InUse || !entry.IsDirectory)
                continue;

            var path = DirPathOf(record);

            if (record != (int)RootRecord)
            {
                // SVI 不跳过：MFT 直读记录，不需要 ACL、也不需要逐目录枚举，
                // 里面那几个 {GUID} 差异区文件能如实读到（C 盘实测 6.5 GB）。
                // 所以 MFT 扫描不做卷影注入 —— 两件事只能选一件，否则同一份字节算两遍。

                // $Extend 是 NTFS 的元数据目录（$UsnJrnl / $Quota / $ObjId / $Reparse），
                // 目录枚举同样看不见。不排除的话它会作为普通目录进树，
                // F 盘实测多出 78 MB，和 NtQuery 口径对不上。
                if (path.Equals(_extendPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (entry.HasReparsePoint && !IsCloudRoot(path))
                    continue;
            }

            var index = dirs.Count;
            dirs.Add(new DirRec { Path = path });
            parentIndex.Add(parent);
            dirIndexByRecord[record] = index;

            // 子目录正序压栈 ⇒ 弹出反序，和 ScanSession.EnumerateSerial 的访问顺序一致。
            // 顺序不影响数值，但影响写库后的行序，A/B 对账时少一层解释。
            var kids = new List<int>();
            for (var c = firstChild[record]; c >= 0; c = nextSibling[c])
                kids.Add(c);

            for (var k = kids.Count - 1; k >= 0; k--)
                stack.Push((kids[k], index));
        }

        // 有名字但没进树 = 父链断（活卷上记录被复用的结果）。统计出来，别让它静默消失。
        // 明细留着：光一个数字看不出是「父记录被回收」还是「父不是目录」，修法完全不同。
        for (var i = 0; i < total; i++)
        {
            ref var e = ref _entries[i];
            if (!e.InUse || !e.IsDirectory || dirIndexByRecord[i] >= 0)
                continue;

            if (!TryGetNameRecord(i, out var parentRecord, out var nameRef, tally: false))
                continue;

            if (OrphanLines.Count >= 200)
                continue;

            var parent = (int)parentRecord;
            var name = _pool.Slice(nameRef.NameOffset, nameRef.NameLength).ToString();

            // 分类顺序很重要：先排掉「按口径本来就不跟」的，否则真断了的那几条会被淹没
            // （2026-12-07：91 条里 80 多条是 junction 和 $Extend，一开始全标成「祖先断」）。
            string why;
            if (IsUnderExtend(i)) why = "$Extend 子树（口径跳过）";
            else if (e.HasReparsePoint) why = "重解析点（junction / 符号链接，口径不跟）";
            else if (parent == i) why = "父号指向自己";
            else if (parent < 0 || parent >= total) why = "父记录号越界";
            else if (!_entries[parent].InUse) why = "父记录已回收";
            else if (!_entries[parent].IsDirectory) why = "父记录不是目录";
            else why = "父目录没进树（其它）";

            var parentName = "";
            if (parent >= 0 && parent < total && TryGetNameRecord(parent, out _, out var pn, tally: false))
                parentName = _pool.Slice(pn.NameOffset, pn.NameLength).ToString();

            // 前两类是**按口径本就不跟**，不是丢失 —— 只统计后四类，否则诊断行会吓人
            // （2026-12-07：C 盘 91 条里 86 是 junction、5 是 $Extend，真断链 0 条）。
            if (why.StartsWith("$Extend", StringComparison.Ordinal)
                || why.StartsWith("重解析点", StringComparison.Ordinal))
                _skippedLinks++;
            else
                _orphans++;

            OrphanLines.Add($"rec={i} parent={parent}" + (parentName.Length > 0 ? $"({parentName})" : "")
                            + $" name={name}  ← {why}");
        }

        return (dirs, parentIndex, dirIndexByRecord);
    }

    /// <summary>
    /// 取一条记录的「可用名字」：自己的 $FILE_NAME 优先，没有就问 $ATTRIBUTE_LIST 合并进来的扩展记录。
    ///
    /// **为什么不能只看 e.NameCount**：巨型目录（C://Users//&lt;user&gt;//.workbuddy，11,370 个子目录）
    /// 的 $INDEX_ALLOCATION 占满整条 1 KB 记录，NTFS 会把 $FILE_NAME 挪进扩展记录。
    /// 只读自己的名字时它 NameCount=0，建树直接跳过 —— 整棵子树（67,570 个文件 / 8.3 GB）
    /// 一条都不进树，而且不报错（2026-12-07 实测）。文件那边早就两处都看，所以只有目录中招。
    /// </summary>
    private bool TryGetNameRecord(int record, out ulong parentRecord, out MftNameRef name, bool tally = true)
    {
        ref var e = ref _entries[record];
        if (e.NameCount > 0)
        {
            name = _names[e.FirstName];
            parentRecord = name.ParentRecord;

            // **自己只剩一个 8.3 短名时，长名在 $ATTRIBUTE_LIST 的扩展记录里。**
            // WinSxS 的组分名（amd64_microsoft-edge-webview_31bf3856ad364e35_10.0.26100.1_…）
            // 放不进 1 KB 的基础记录，NTFS 把长名挪进扩展记录、基础记录里只留 AM5B15~1.1_N
            // 这类短名。这里只认自己的 $FILE_NAME 就会把短名当成真名，
            // 目录树上出现一堆 FOO~1（C 盘实测 1,941 个，其中 1,839 个在 WinSxS，2026-12-07）。
            // 扩展记录里找**同父号**的长名替换 —— 父号不同的是硬链接，不能互相顶替。
            if (name.Namespace == MftRecordParser.NameSpaceDos
                && _extensionNames.TryGetValue(record, out var alt)
                && alt.Count > 0)
            {
                for (var k = 0; k < alt.Count; k++)
                {
                    if (alt[k].ParentRecord == parentRecord
                        && alt[k].Namespace != MftRecordParser.NameSpaceDos)
                    {
                        name = alt[k];
                        if (tally)
                            _namesFromExtension++;
                        break;
                    }
                }
            }

            return true;
        }

        if (_extensionNames.TryGetValue(record, out var extra) && extra.Count > 0)
        {
            if (tally)
                _namesFromExtension++;
            // 扩展记录里可能先塞了 DOS 短名，优先取非 DOS 的。
            var pick = extra[0];
            for (var k = 0; k < extra.Count; k++)
            {
                if (extra[k].Namespace != MftRecordParser.NameSpaceDos)
                {
                    pick = extra[k];
                    break;
                }
            }

            name = pick;
            parentRecord = pick.ParentRecord;
            return true;
        }

        name = default;
        parentRecord = 0;
        return false;
    }

    /// <summary>
    /// 标出「属于 NTFS 元数据」的记录。记录 0..11 是固定位置，$Extend 的子孙只能靠
    /// 父链往上追 —— 逐条走一遍太慢，这里按路径记忆化：一条链只判定一次，
    /// 整卷 O(记录数)，F 盘 144 万条实测几十毫秒。
    /// </summary>
    private void MarkMetaRecords()
    {
        var n = _entries.Length;
        _metaMark = new byte[n];
        if (n <= ExtendRecord)
            return;

        var stack = new int[64];

        for (var i = 0; i < n; i++)
        {
            if (!_entries[i].InUse || _metaMark[i] != 0)
                continue;

            var depth = 0;
            var cur = i;
            var hit = false;

            while (true)
            {
                if (cur < 0 || cur >= n)
                    break;

                if (cur == (int)ExtendRecord)
                {
                    hit = true;
                    break;
                }

                // 撞上已经判定过的祖先，直接继承结论
                if (_metaMark[cur] != 0)
                {
                    hit = _metaMark[cur] == 1;
                    break;
                }

                if (depth >= stack.Length)
                    break;

                stack[depth++] = cur;

                if (!TryGetNameRecord(cur, out var parentRecord, out _, tally: false))
                    break;

                var parent = (int)parentRecord;
                if (parent == cur)
                    break;

                cur = parent;
            }

            var mark = hit ? (byte)1 : (byte)2;

            if (depth == 0)
                _metaMark[i] = mark;
            else
                for (var k = 0; k < depth; k++)
                    _metaMark[stack[k]] = mark;
        }
    }

    private bool IsMetaRecord(int record) =>
        record >= 0 && record < _metaMark.Length && _metaMark[record] == 1;

    /// <summary>这条记录是不是挂在 $Extend 底下（那个目录按口径整棵跳过）。</summary>
    /// <summary>
    /// 审计：把「已用里没进树」的字节按归属拆开。
    ///
    /// 存在的理由：`hidden = used − 目录树 − 预留存储 − 元数据` 是个**减出来的余数**，
    /// 数字对得上也说明不了是谁。F 盘实测还剩 147 MiB / 2.4 TB，这个量级没法靠猜
    /// （2026-12-07：先怀疑「索引块漏了」，量完索引块 264 MiB 早就进了 meta，白猜一轮）。
    /// 这里逐条记录走：能挂上路径的、归元数据的、剩下的按「为什么没挂上」分类。
    /// </summary>
    private void RunAudit(int[] dirIndexByRecord)
    {
        var total = _entries.Length;

        long placedBytes = 0;
        var placedFiles = 0;
        long unplacedBytes = 0;
        var unplacedFiles = 0;

        var buckets = new Dictionary<string, (long Bytes, int Count, string Example)>(StringComparer.Ordinal);
        var top = new List<(long Bytes, string Text)>(32);

        for (var i = 0; i < total; i++)
        {
            ref var e = ref _entries[i];
            if (!e.InUse || e.Alloc <= 0)
                continue;

            if (i < MetadataRecords || IsMetaRecord(i))
                continue;

            // 判据必须和 AggregateFiles 完全一致：任一名字的父目录进了树，这条就有路径。
            var placed = false;
            for (var k = 0; k < e.NameCount; k++)
            {
                var p = (int)_names[e.FirstName + k].ParentRecord;
                if (p >= 0 && p < total && dirIndexByRecord[p] >= 0)
                {
                    placed = true;
                    break;
                }
            }

            if (!placed && _extensionNames.TryGetValue(i, out var extra))
            {
                for (var k = 0; k < extra.Count; k++)
                {
                    var p = (int)extra[k].ParentRecord;
                    if (p >= 0 && p < total && dirIndexByRecord[p] >= 0)
                    {
                        placed = true;
                        break;
                    }
                }
            }

            if (placed)
            {
                placedBytes += e.Alloc;
                placedFiles++;
                continue;
            }

            unplacedBytes += e.Alloc;
            unplacedFiles++;

            var why = ClassifyUnplaced(i, dirIndexByRecord, out var owner);
            var name = NameOfRecord(i);

            if (buckets.TryGetValue(why, out var b))
                buckets[why] = (b.Bytes + e.Alloc, b.Count + 1,
                    b.Example.Length > 0 ? b.Example : owner + "\\" + name);
            else
                buckets[why] = (e.Alloc, 1, owner + "\\" + name);

            if (top.Count < 32)
                top.Add((e.Alloc, $"{e.Alloc,15:N0}  {why}  {owner}\\{name}"));
            else
            {
                var minIdx = 0;
                for (var k = 1; k < top.Count; k++)
                    if (top[k].Bytes < top[minIdx].Bytes)
                        minIdx = k;
                if (e.Alloc > top[minIdx].Bytes)
                    top[minIdx] = (e.Alloc, $"{e.Alloc,15:N0}  {why}  {owner}\\{name}");
            }
        }

        var space = VolumeInfo.GetSpace(_request.Volume.Root);
        var used = space.TotalBytes - space.FreeBytes;
        var reserved = space.ReservedBytes + space.StorageReserveBytes;
        var accounted = placedBytes + reserved + _metaBytes + unplacedBytes;

        AuditLines.Add($"审计  卷级已用 {used:N0}（总 {space.TotalBytes:N0} − 可用 {space.FreeBytes:N0}）  " +
                       $"预留 {reserved:N0}");
        AuditLines.Add($"      进树 {placedBytes:N0}（{placedFiles:N0} 个文件）  " +
                       $"元数据 {_metaBytes:N0}  未进树 {unplacedBytes:N0}（{unplacedFiles:N0} 个文件）  " +
                       $"合计 {accounted:N0}  差 {used - accounted:N0}");

        if (unplacedBytes == 0)
            return;

        AuditLines.Add("  未进树的按原因拆：");
        foreach (var kv in buckets.OrderByDescending(x => x.Value.Bytes))
            AuditLines.Add($"    {kv.Key}  {kv.Value.Bytes,15:N0}  {kv.Value.Count,7:N0} 个  " +
                           $"例：{kv.Value.Example}");

        AuditLines.Add("  最大的 20 个：");
        foreach (var (bytes, text) in top.OrderByDescending(x => x.Bytes).Take(20))
            AuditLines.Add("    " + text);
    }

    /// <summary>
    /// 一条没挂上路径的记录，断在哪、属于谁。断点 = 「进了树的那个祖先」下面那个目录，
    /// 那是被整棵丢掉的那棵子树的根 —— 名字就是用户能认出来的那一层。
    /// </summary>
    private string ClassifyUnplaced(int record, int[] dirIndexByRecord, out string owner)
    {
        owner = "";

        var total = _entries.Length;
        var e = _entries[record];

        if (e.NameCount == 0 && !_extensionNames.ContainsKey(record))
            return "没有名字（记录里和扩展记录里都没有 $FILE_NAME）";

        var cur = e.NameCount > 0
            ? (int)_names[e.FirstName].ParentRecord
            : (int)_extensionNames[record][0].ParentRecord;

        var below = cur;

        for (var depth = 0; depth < 64; depth++)
        {
            if (cur < 0 || cur >= total)
            {
                owner = NameOfRecord(below);
                return "父记录号越界";
            }

            if (!_entries[cur].InUse)
            {
                owner = NameOfRecord(below);
                return "父记录已回收（记录被复用的中间态）";
            }

            if (dirIndexByRecord[cur] >= 0)
            {
                owner = NameOfRecord(below);
                return below >= 0 && below < total && _entries[below].HasReparsePoint
                    ? "重解析点子树（口径不跟）"
                    : "子目录没进树（其它原因）";
            }

            if (cur == (int)ExtendRecord)
            {
                owner = "$Extend";
                return "$Extend 子树（应该已被元数据收走）";
            }

            if (!TryGetNameRecord(cur, out var parentRecord, out _, tally: false))
            {
                owner = NameOfRecord(below);
                return "父链断（中间某级没有名字）";
            }

            var next = (int)parentRecord;
            if (next == cur)
            {
                owner = NameOfRecord(cur);
                return "父号指向自己";
            }

            below = cur;
            cur = next;
        }

        owner = NameOfRecord(below);
        return "父链超过 64 层";
    }

    private string NameOfRecord(int record)
    {
        if (record < 0 || record >= _entries.Length)
            return "?";

        if (!TryGetNameRecord(record, out _, out var name, tally: false))
            return "?";

        return _pool.Slice(name.NameOffset, name.NameLength).ToString();
    }

    private bool IsUnderExtend(int record)
    {
        var cur = record;
        for (var depth = 0; depth < 64 && cur > 0 && cur < _entries.Length; depth++)
        {
            if (cur == (int)ExtendRecord)
                return true;

            if (!TryGetNameRecord(cur, out var parent, out _, tally: false))
                return false;

            if ((int)parent == cur)
                return false;

            cur = (int)parent;
        }

        return false;
    }

    private string DirPathOf(int record)
    {
        var cached = _dirPath[record];
        if (cached is not null)
            return cached;

        if (record == (int)RootRecord)
            return _dirPath[record] = _rootPath;

        if (!TryGetNameRecord(record, out var parentRecord, out var nameRef))
            return _dirPath[record] = _rootPath;

        var parent = (int)parentRecord;
        if (parent == record || parent < 0 || parent >= _entries.Length)
            return _dirPath[record] = _rootPath;

        var name = _pool.Slice(nameRef.NameOffset, nameRef.NameLength);
        var prefix = DirPathOf(parent);
        var path = prefix.EndsWith('\\')
            ? string.Concat(prefix, name)
            : string.Concat(prefix, "\\", name);

        return _dirPath[record] = path;
    }

    // ---------------------------------------------------------------- 3. 文件归属

    private (long[] Alloc, long[] Size, int[] Files, long[] Cloud) AggregateFiles(
        int[] dirIndexByRecord, int dirCount)
    {
        // $Extend 子树的标记必须在这里做 —— 上一版替换没命中（签名从 1 参变 2 参），
        // 这行静默丢了，结果 $Extend 那 78 MB 一直没进 meta（2026-12-07 审计抓出来）。
        MarkMetaRecords();

        var total = _entries.Length;

        var alloc = new long[dirCount];
        var size = new long[dirCount];
        var files = new int[dirCount];
        var cloud = new long[dirCount];
        var fileCount = 0;

        // 这一层是 145 万次的循环，**不许用 iterator / 闭包** —— 每次分配一个
        // 状态机会让整个阶段慢一个数量级（NtQuery 版同样的坑在 ScanSession 里注释过）。
        for (var i = 0; i < total; i++)
        {
            ref var e = ref _entries[i];
            if (!e.InUse)
                continue;

            // 目录的 B 树索引块（$INDEX_ALLOCATION）：不在目录树里、不属于任何文件，
            // 两条引擎都算不到，一直落在 hidden 里。全部记进元数据。
            if (e.IndexAlloc > 0)
                _metaBytes += e.IndexAlloc;

            // NTFS 元数据：记录 0..11（$MFT / $LogFile / $Bitmap / $Secure …）
            // 加上 $Extend 整棵子树（$UsnJrnl / $Quota / $Reparse / $RmMetadata）。
            // 它们挂在卷根下，但目录枚举看不见 —— 单独报数，不进目录树。
            //
            // **判断要排在 IsDirectory 之前**：记录 5（根）和 11（$Extend）本身是目录，
            // $RmMetadata / $Txf / $TxfLog 也是目录，先跳过目录就把这棵子树漏光了
            // （2026-12-07：漏掉的那 78,381,056 字节一直落在 hidden 里，标签是错的）。
            if (i < MetadataRecords || IsMetaRecord(i))
            {
                if (!IsCloudPlaceholder(e.Attributes))
                    _metaBytes += e.Alloc;
                continue;
            }

            if (e.IsDirectory)
                continue;

            var isCloud = IsCloudPlaceholder(e.Attributes);
            var entryAlloc = isCloud ? 0 : e.Alloc;
            var hasPath = false;

            // 同一个目录项的多个名字（长名 / 8.3 短名）只算一次 —— 判据是父号。
            // 一份表跨下面两个循环共用：名字可能一部分自己留着、一部分被 $ATTRIBUTE_LIST
            // 挪进扩展记录，**两处都要判**。只查「基础记录里有没这个父号」不够 ——
            // 基础记录的名字属于别的目录、扩展记录里却有两条同父号的（长名 + 短名），
            // 那两条都过判据，整条记录的 entryAlloc 又被加两遍
            // （C 盘实测残留 5 个目录正好 2.00×，Edge 的 EmbeddedBrowserWebView.dll，
            //  links=6、基础记录 1 条 $FILE_NAME、扩展里 2 条同父，2026-12-08）。
            var seenParents = new List<int>(e.NameCount);

            for (var k = 0; k < e.NameCount; k++)
            {
                var n = _names[e.FirstName + k];
                var parent = (int)n.ParentRecord;
                if (parent < 0 || parent >= total)
                    continue;

                if (seenParents.Contains(parent))
                    continue;
                seenParents.Add(parent);

                if (DebugEnabled && parent == (int)RootRecord && DebugRootFiles.Count < 40)
                {
                    var nm = _pool.Slice(n.NameOffset, n.NameLength).ToString();
                    DebugRootFiles.Add($"{nm}\tsize={e.Size}\talloc={e.Alloc}\tattrs=0x{e.Attributes:X8}\tnames={e.NameCount}\treparse={e.HasReparsePoint}");
                }

                var di = dirIndexByRecord[parent];
                if (di < 0)
                    continue;

                hasPath = true;
                alloc[di] += entryAlloc;
                size[di] += e.Size;
                files[di]++;
                if (isCloud)
                    cloud[di] += e.Size;
            }

            if (_extensionNames.TryGetValue(i, out var extra))
            {
                for (var k = 0; k < extra.Count; k++)
                {
                    var parent = (int)extra[k].ParentRecord;
                    if (parent < 0 || parent >= total)
                        continue;

                    var di = dirIndexByRecord[parent];
                    if (di < 0)
                        continue;

                    // 同父号 = 同一个目录项的另一种写法，不管这名字留在自己的记录里、
                    // 还是被挪进了扩展记录，都只能算一次。
                    if (seenParents.Contains(parent))
                        continue;
                    seenParents.Add(parent);

                    hasPath = true;
                    alloc[di] += entryAlloc;
                    size[di] += e.Size;
                    files[di]++;
                    if (isCloud)
                        cloud[di] += e.Size;
                }
            }

            if (hasPath)
                fileCount++;
        }

        _fileCount = fileCount;
        return (alloc, size, files, cloud);
    }

    private int CountNames(int record)
    {
        ref var e = ref _entries[record];
        return e.NameCount + (_extensionNames.TryGetValue(record, out var extra) ? extra.Count : 0);
    }

    /// <summary>枚举一条记录的全部 (父记录号, 名字)，主名字区 + $ATTRIBUTE_LIST 溢出区。</summary>
    private IEnumerable<(int Parent, MftNameRef Name)> EnumerateNames(int record)
    {
        // 不能拿 ref 局部：这是 iterator，编译器不许 ref 跨 yield 边界。
        // 结构体按值拷一份，几十字节，比修生成器的代价低。
        var e = _entries[record];

        for (var k = 0; k < e.NameCount; k++)
        {
            var n = _names[e.FirstName + k];
            yield return ((int)n.ParentRecord, n);
        }

        if (_extensionNames.TryGetValue(record, out var extra))
        {
            for (var k = 0; k < extra.Count; k++)
            {
                var n = extra[k];
                yield return ((int)n.ParentRecord, n);
            }
        }
    }

    /// <summary>
    /// 硬链接：同一 FileId 的多个路径，按**完整路径 Ordinal** 排序取第一条算占用，
    /// 其余记 Link。与 <c>ScanSession.ResolveHardLinks</c> 逐字同规则 ——
    /// 这条规则是「归属稳定」的前提，换成遍历顺序会让 WinSxS 的 3.5 GB 每次换主人。
    /// </summary>
    private long[] ResolveHardLinks(int[] dirIndexByRecord, int dirCount)
    {
        var linkAlloc = new long[dirCount];
        var total = _entries.Length;

        for (var i = 0; i < total; i++)
        {
            ref var e = ref _entries[i];
            if (!e.InUse || e.IsDirectory || e.Alloc <= 0)
                continue;

            var names = CountNames(i);
            if (names <= 1)
                continue;

            var paths = new List<(string Path, int DirIndex)>(names);
            // 同父号的多个名字是**同一个目录项**的另一种写法（长名 / 8.3 短名），
            // 判据必须和 BuildFiles 里 alloc 的那份一致，否则两边记账对不上：
            // alloc 只认一条、link 却按名字个数累加，UniqueAlloc（= Alloc − Link）会算成负数
            // （EdgeCore 实测 −275 MB、EdgeCore\Optimized −317 MB，2026-12-08 对 WizTree 时发现）。
            var seenParents = new List<int>(names);

            foreach (var (parent, name) in EnumerateNames(i))
            {
                if (parent < 0 || parent >= total)
                    continue;

                var di = dirIndexByRecord[parent];
                if (di < 0)
                    continue;

                var dupParent = false;
                for (var j = 0; j < seenParents.Count; j++)
                {
                    if (seenParents[j] == parent)
                    {
                        dupParent = true;
                        break;
                    }
                }
                if (dupParent)
                    continue;
                seenParents.Add(parent);

                var parentPath = DirPathOf(parent);
                var leaf = _pool.Slice(name.NameOffset, name.NameLength);
                var path = parentPath.EndsWith('\\')
                    ? string.Concat(parentPath, leaf)
                    : string.Concat(parentPath, "\\", leaf);

                paths.Add((path, di));
            }

            if (paths.Count <= 1)
                continue;

            paths.Sort(static (a, b) => string.CompareOrdinal(a.Path, b.Path));

            // 第一条保留占用，其余算重复。
            for (var k = 1; k < paths.Count; k++)
                linkAlloc[paths[k].DirIndex] += e.Alloc;
        }

        return linkAlloc;
    }

    // ---------------------------------------------------------------- 4. 累加

    /// <summary>
    /// 逆先序累加。**必须与 <c>ScanSession.Accumulate</c> 保持逐字一致** ——
    /// 两处只要有一处把 Denied/SelfDenied 传反，面板上「读不到的目录」计数就对不上。
    /// </summary>
    private static void Accumulate(
        List<DirRec> dirs,
        List<int> parentIndex,
        long[] alloc,
        long[] linkAlloc,
        int[] ownFiles,
        long[] ownSize,
        long[] ownCloud)
    {
        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(dirs);

        for (var i = 0; i < span.Length; i++)
        {
            span[i].SelfAlloc = alloc[i];
            span[i].Alloc = alloc[i];
            span[i].Link = linkAlloc[i];
            span[i].SelfSize = ownSize[i];
            span[i].Size = ownSize[i];
            span[i].FileCount = ownFiles[i];
            span[i].CloudBytes = ownCloud[i];
        }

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

            if (span[i].Denied)
                span[parent].Denied = true;
        }

        for (var i = 1; i < span.Length; i++)
        {
            var parent = parentIndex[i];
            if (parent >= 0)
                span[i].ParentPath = span[parent].Path;
        }
    }

    private DirRec[] ApplyThreshold(List<DirRec> dirs)
    {
        var threshold = _request.MinSizeBytes;
        if (threshold <= 0)
            return dirs.ToArray();

        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(dirs);
        var result = new List<DirRec>(span.Length);

        for (var i = 0; i < span.Length; i++)
            // 门槛按 Size 判（对齐 collect.ps1）：云占位目录 alloc≈0 但逻辑大小可观。
            if (i == 0 || span[i].Size >= threshold || span[i].Denied)
                result.Add(span[i]);

        return result.ToArray();
    }

    // ---------------------------------------------------------------- 口径判据

    private const uint FaReparsePoint = 0x400;
    private const uint FaOffline = 0x1000;
    private const uint FaPinned = 0x80000;
    private const uint FaRecallOnDataAccess = 0x400000;

    /// <summary>
    /// 云占位：不是「固定」（PINNED）且带 OFFLINE / RECALL_ON_DATA_ACCESS。
    /// 与 <c>ScanSession.Enumerate</c> 里的判据一致 —— 属性位在 $STANDARD_INFORMATION 里，
    /// MFT 直接读得到，不需要 reparse tag。
    /// </summary>
    private static bool IsCloudPlaceholder(uint attributes)
        => (attributes & FaPinned) == 0
           && ((attributes & FaOffline) != 0 || (attributes & FaRecallOnDataAccess) != 0);

    private bool IsCloudRoot(string path)
    {
        var roots = _request.CloudRoots;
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
        _volume?.Dispose();
        _volume = null;
        _mftRaw = null;
        _entries = [];
        _dirPath = [];
        _metaMark = [];
    }
}
