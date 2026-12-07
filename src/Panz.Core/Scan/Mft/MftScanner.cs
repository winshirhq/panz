using System.Diagnostics;
using System.Runtime.CompilerServices;
using Panz.Core.Scan.NtQuery;

namespace Panz.Core.Scan.Mft;

/// <summary>
/// <see cref="IFileSystemScanner"/> 的第二实现：直读 NTFS 的 $MFT。
///
/// 和 <see cref="NtQueryScanner"/> 的关系是**增量并存，不是替换**：
///   · 要管理员（<c>\\.\X:</c>）；UAC 被拒时这里直接回退到 NtQuery，上层无感
///   · 只认 NTFS；ReFS / exFAT / 网络盘回退
///   · 机械盘上差一个数量级（实测 F 盘 355 s → 十几秒），SSD 上是 18 s → 几秒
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
    private readonly NtQueryScanner _fallback = new();

    /// <summary>
    /// 落库的引擎名。**回退到 NtQuery 时会变成 <c>ntquery</c>** —— 这个值必须在扫描
    /// 结束后才读，它就是 delta 的判据之一。
    /// </summary>
    public string Engine { get; private set; } = "mft";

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

    public IReadOnlyList<string> LastDebugDirLines { get; private set; } = [];

    public IReadOnlyList<string> LastDebugRecordLines { get; private set; } = [];

    public IReadOnlyList<string> LastDebugRecordDumps { get; private set; } = [];

    public bool CanHandle(VolumeTarget volume, ScanMode mode)
    {
        // MFT 要靠卷句柄，普通权限一定打不开 —— 直接让路由去选 NtQuery，
        // 免得每次扫描先试一次再失败。
        if (mode != ScanMode.Elevated)
            return false;

        if (MftNative.DevicePathOf(volume.Root) is null)
            return false;

        // 文件系统未知时放行：卷真打不开会在 ScanAsync 里回退，比在这里猜更准。
        var fs = volume.FileSystem;
        return string.IsNullOrEmpty(fs)
               || fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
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
        var fellBack = false;

        try
        {
            session = new MftSession(request)
            {
                DebugEnabled = DebugFiles,
                DebugName = DebugRecordName,
                DebugDir = DebugDirPath,
                DebugRecordNo = DebugRecordNumber,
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
        }
        catch (MftUnavailableException ex)
        {
            // 卷打不开（权限、非 NTFS、BitLocker 锁）—— 退回逐目录枚举，别让用户扫不了。
            // 回退原因要留在 LastNote 里：静默换成另一个引擎会让「为什么这次慢/数字变了」
            // 变成悬案。
            fellBack = true;
            LastNote = ex.Message;
            records = [];
        }
        finally
        {
            session?.Dispose();
        }

        if (fellBack)
        {
            Engine = _fallback.Engine;
            await foreach (var record in _fallback.ScanAsync(request, ct).ConfigureAwait(false))
                yield return record;

            LastTimings = _fallback.LastTimings;
            LastCounters = _fallback.LastCounters;
            LastDeniedPaths = _fallback.LastDeniedPaths;
            yield break;
        }

        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            yield return record;
        }
    }
}

/// <summary>卷打不开 —— 让 <see cref="MftScanner"/> 决定回退，而不是把异常抛给用户。</summary>
internal sealed class MftUnavailableException(string message) : Exception(message);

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
    private string _sviPath = "";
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
    private int _wantedHits;
    private int _mergeParseFail;
    private int _mergeBaseInvalid;
    private int _attributeListFollowed;
    private long _metaBytes;
    private int _orphans;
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

    public List<string> DebugRootFiles { get; } = [];

    public ScanTimings Timings => _timings;
    public ScanCounters Counters => _counters;

    public string Note =>
        $"mft records={_volume?.RecordCount ?? 0} used={_usedRecords} bad={_badRecords} " +
        $"(magic={_badMagic} unused={_badUnused} fixup={_badFixup}) " +
        $"hasAL={_hasAttrList} foundAL={_foundAttrList} nonResAL={_nonResidentAL} " +
        $"nonResFail={_nonResidentFailed} nonResEmpty={_nonResidentEmpty} " +
        $"hits={_wantedHits} badParse={_mergeParseFail} badBase={_mergeBaseInvalid} " +
        $"merged={_attributeListFollowed} meta={_metaBytes} orphans={_orphans} frags={_volume?.FragmentCount ?? 0} " +
        $"cached={(_mftRaw is not null ? "yes" : "no")}";

    public DirRec[] Run(CancellationToken ct)
    {
        var total = Stopwatch.StartNew();

        _rootPath = NormalizeRoot(_request.Volume.Root);
        _sviPath = _rootPath + "System Volume Information";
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

            if (!string.IsNullOrEmpty(DebugName))
                DumpMatchingRecords();

            if (!string.IsNullOrEmpty(DebugDir))
                DumpDirectory(DebugDir);

            if (DebugRecordNo is { } rn)
                DumpOneRecord(rn);

            _timings.Dirs = dirs.Count;
            _timings.Files = _fileCount;
            _timings.AllocThreads = 1;
            _timings.IsHdd = false;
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
            if (!e.InUse || !e.IsDirectory || e.NameCount == 0)
                continue;

            var parent = (int)(_names[e.FirstName].ParentRecord);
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
                if (_request.SviCoveredByVss
                    && path.Equals(_sviPath, StringComparison.OrdinalIgnoreCase))
                    continue;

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
        for (var i = 0; i < total; i++)
        {
            ref var e = ref _entries[i];
            if (e.InUse && e.IsDirectory && e.NameCount > 0 && dirIndexByRecord[i] < 0)
                _orphans++;
        }

        return (dirs, parentIndex, dirIndexByRecord);
    }

    private string DirPathOf(int record)
    {
        var cached = _dirPath[record];
        if (cached is not null)
            return cached;

        if (record == (int)RootRecord)
            return _dirPath[record] = _rootPath;

        ref var e = ref _entries[record];
        if (e.NameCount == 0)
            return _dirPath[record] = _rootPath;

        var parent = (int)_names[e.FirstName].ParentRecord;
        if (parent == record || parent < 0 || parent >= _entries.Length)
            return _dirPath[record] = _rootPath;

        var name = _pool.Slice(_names[e.FirstName].NameOffset, _names[e.FirstName].NameLength);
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
            if (!e.InUse || e.IsDirectory)
                continue;

            // 0..11 是 NTFS 固定元数据记录（$MFT / $LogFile / $Bitmap / $Secure …）。
            // 它们挂在卷根下，但目录枚举看不见 —— 单独计数，不进目录树。
            if (i < MetadataRecords)
            {
                if (!IsCloudPlaceholder(e.Attributes))
                    _metaBytes += e.Alloc;
                continue;
            }

            var isCloud = IsCloudPlaceholder(e.Attributes);
            var entryAlloc = isCloud ? 0 : e.Alloc;
            var hasPath = false;

            for (var k = 0; k < e.NameCount; k++)
            {
                var n = _names[e.FirstName + k];
                var parent = (int)n.ParentRecord;
                if (parent < 0 || parent >= total)
                    continue;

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

            foreach (var (parent, name) in EnumerateNames(i))
            {
                if (parent < 0 || parent >= total)
                    continue;

                var di = dirIndexByRecord[parent];
                if (di < 0)
                    continue;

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
    }
}
