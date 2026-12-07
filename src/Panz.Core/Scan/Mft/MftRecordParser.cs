namespace Panz.Core.Scan.Mft;

/// <summary>
/// 一条 $FILE_NAME 属性。硬链接就是同一条记录里有多个父号不同的这个名字 ——
/// 一个文件在多个目录里可见，但只占一份空间。
/// </summary>
internal struct MftNameRef
{
    /// <summary>父目录记录号（$FILE_NAME 的 parentRef 低 48 位）。</summary>
    public ulong ParentRecord;
    public int NameOffset;
    public int NameLength;
    public byte Namespace;
}

/// <summary>一条 MFT 记录的解析结果。字段对齐 <see cref="DirRec"/> 需要的输入。</summary>
internal struct MftRecordInfo
{
    public bool InUse;
    public bool IsDirectory;
    public ulong FileId;
    /// <summary>非 0 = 这是扩展记录，属性属于 <see cref="BaseRef"/> 指向的基础记录。</summary>
    public ulong BaseRef;
    /// <summary>$STANDARD_INFORMATION 的 FileAttributes（云占位、重解析点都靠它判）。</summary>
    public uint Attributes;
    /// <summary>Σ 所有 $DATA 流的分配合计（常驻记 0）。已按簇取整。</summary>
    public long Alloc;

    /// <summary>
    /// 目录的 B 树索引块占用（`$INDEX_ALLOCATION`，属性 0xA0）。
    /// 不分给任何文件、目录枚举也看不见 —— 归到「NTFS 元数据」，不进目录树。
    /// </summary>
    public long IndexAlloc;
    /// <summary>主数据流的逻辑大小。没有主数据流时为 0。</summary>
    public long Size;
    public bool HasData;
    public bool HasReparsePoint;
    public bool HasAttributeList;
    /// <summary>名字在调用方 names 列表里的起始下标与条数。</summary>
    public int FirstName;
    public int NameCount;
    /// <summary>
    /// 从扩展记录（$ATTRIBUTE_LIST 溢出）合并进来的名字。单独一段是因为主名字区
    /// 是「按记录号顺序追加」的，回填会踩到后一条记录的名字。
    /// </summary>
    public int ExtraFirst;
    public int ExtraNameCount;

    public readonly int TotalNames => NameCount + ExtraNameCount;
}

/// <summary>
/// MFT 记录解析。只读原始字节，不持有任何状态 —— 一遍扫 $MFT 时反序列化上百万次，
/// 每次分配对象都算在关键路径上。
///
/// 记录布局（MS-FSCC 2.1 / NTFS 文档）：头部 48 字节 + 属性列表，每条记录以 512 字节为
/// 一个「保护单元」，最后一个 ushort 被替换成 update sequence number（fixup），
/// 不还原就会读到 EOF 标记的垃圾值。
/// </summary>
internal static unsafe class MftRecordParser
{
    public const uint AttrStandardInformation = 0x10;
    public const uint AttrAttributeList = 0x20;
    public const uint AttrFileName = 0x30;
    public const uint AttrData = 0x80;
    public const uint AttrEnd = 0xFFFFFFFF;
    public const uint AttrIndexAllocation = 0xA0;
    public const uint AttrReparsePoint = 0xC0;

    public const byte NameSpacePosix = 0;
    public const byte NameSpaceWin32 = 1;
    public const byte NameSpaceDos = 2;
    public const byte NameSpaceWin32Dos = 3;

    /// <summary>fixup 的保护单元大小。NTFS 上固定 512（不是簇大小）。</summary>
    private const int FixupStride = 512;

    private const ushort FlagInUse = 0x0001;
    private const ushort FlagDirectory = 0x0002;

    public static ushort U16(byte* p) => *(ushort*)p;
    public static uint U32(byte* p) => *(uint*)p;
    public static ulong U64(byte* p) => *(ulong*)p;
    public static long I64(byte* p) => *(long*)p;

    /// <summary>
    /// 解析一条记录。返回 false 表示这不是一条可用记录（坏记录 / 未使用 / 扩展记录）。
    ///
    /// 已应用 fixup 的记录会被**原地改写** —— 调用方每次读记录都是独立缓冲，不影响别处。
    /// </summary>
    /// <param name="alreadyFixed">
    /// 记录已经在同一块内存里解过一次 fixup。$MFT 全量缓存时第二遍必须传 true ——
    /// 再解一次会撞上「扇区尾不等于 USA[0]」的校验，整条记录被判坏（2026-12-07：
    /// C 盘 16,711 条 $ATTRIBUTE_LIST 一条都没并进来，少了 12 万文件）。
    /// </param>
    public static bool Parse(byte* rec, int recordSize, ulong recordNumber,
        MftNamePool pool, List<MftNameRef> names, out MftRecordInfo info,
        List<ulong>? attrRefs = null, int bytesPerCluster = 0, bool alreadyFixed = false)
    {
        info = default;

        // "FILE"
        if (U32(rec) != 0x454C4946)
            return false;

        if (!alreadyFixed)
        {
            var usaOffset = U16(rec + 4);
            var usaCount = U16(rec + 6);
            if (!ApplyFixup(rec, recordSize, usaOffset, usaCount))
                return false;
        }

        var sequence = U16(rec + 16);
        var flags = U16(rec + 22);

        // baseFileRecord 是 **FileReference**：低 48 位记录号 + 高 16 位序列号。
        // 不 mask 直接拿它当下标，会溢出成一条无关记录 —— 属性被并到别人身上，
        // 表现是「某个目录的占用突然多出几百 GB」（2026-12-07 实测：卷根 460 GB）。
        var baseRef = U64(rec + 32) & 0x0000FFFFFFFFFFFFUL;

        info.FileId = recordNumber | ((ulong)sequence << 48);
        info.BaseRef = baseRef;
        info.InUse = (flags & FlagInUse) != 0;
        info.IsDirectory = (flags & FlagDirectory) != 0;

        if (!info.InUse)
            return false;

        var attrsOffset = (int)U16(rec + 20);
        var usedSize = U32(rec + 24);
        if (usedSize > recordSize)
            usedSize = (uint)recordSize;

        var first = names.Count;
        var alloc = 0L;
        var indexAlloc = 0L;
        var size = 0L;
        var hasData = false;
        var hasSi = false;
        var attrs = 0u;

        var offset = attrsOffset;
        while (offset + 4 <= usedSize)
        {
            var type = U32(rec + offset);
            if (type == AttrEnd)
                break;

            var length = U32(rec + offset + 4);
            if (length < 16 || offset + length > recordSize)
                break;

            var p = rec + offset;
            var nonResident = *(p + 8) != 0;
            var nameLength = *(p + 9);

            switch (type)
            {
                case AttrStandardInformation:
                    // 常驻：值区起点 +32 是 FileAttributes。
                    if (!nonResident && !hasSi)
                    {
                        var valueOffset = U16(p + 20);
                        if (valueOffset + 36 <= length)
                        {
                            attrs = U32(p + valueOffset + 32);
                            hasSi = true;
                        }
                    }
                    break;

                case AttrFileName:
                    CollectName(p, nonResident, pool, names);
                    break;

                case AttrData:
                    // 分配量**不信 $DATA 头里的 allocatedSize**，直接数 runlist 里的簇。
                    // 两个原因，都实测踩过（2026-12-07）：
                    //   · 大文件（几十 GB）的 runlist 放不进一条记录，会被拆成多个属性段，
                    //     allocatedSize 只有第一段有意义 —— 段被 $ATTRIBUTE_LIST 索引到
                    //     别的记录里，合并逻辑一出错就整段丢失（Granblue 的 data.1 丢了 101 GB）。
                    //   · 稀疏文件（`$BadClus:$Bad`）的 allocatedSize 报的是**卷大小**，
                    //     F 盘 4 TB、C 盘 448 GB 的假占用全从这一条来。
                    // 数簇对两种情况都天然正确：稀疏 run（偏移字节数为 0）不计入。
                    if (nonResident && bytesPerCluster > 0)
                    {
                        var runListOffset = U16(p + 32);
                        if (runListOffset > 0 && runListOffset < length)
                        {
                            var clusters = CountAllocatedClusters(p + runListOffset, (int)(length - runListOffset));
                            if (clusters > 0)
                                alloc += clusters * bytesPerCluster;
                        }
                    }

                    // 主数据流（无名）才算逻辑大小。命名流（ADS）只进 alloc。
                    // **只认 lowestVcn == 0 那一段**：大文件的 $DATA 会被拆成多段，
                    // 后续段的 dataSize 字段是 0 或垃圾，取到最后一段会让 76 GB 的文件
                    // 逻辑大小变成 0（2026-12-07：data.1 alloc 对了、size 还是 0）。
                    if (nameLength == 0)
                    {
                        var lowestVcn = nonResident ? I64(p + 16) : 0;
                        if (lowestVcn == 0)
                        {
                            hasData = true;
                            size = nonResident ? I64(p + 48) : U32(p + 16);
                        }
                    }
                    break;

                case AttrIndexAllocation:
                    // 目录的 B 树索引块（子项的索引页）。**谁也不认它**：
                    //   · 不属于任何文件 —— 按文件求和永远拿不到；
                    //   · 不在目录枚举的可见范围 —— 资源管理器的「大小」只算文件；
                    //   · 所以两条引擎都漏，一直落在 hidden 里。
                    // 同样是 runlist 数簇（稀疏段不计），和 $DATA 一套算法。
                    if (nonResident && bytesPerCluster > 0)
                    {
                        var runListOffset = U16(p + 32);
                        if (runListOffset > 0 && runListOffset < length)
                        {
                            var clusters = CountAllocatedClusters(p + runListOffset, (int)(length - runListOffset));
                            if (clusters > 0)
                                indexAlloc += clusters * bytesPerCluster;
                        }
                    }
                    break;

                case AttrReparsePoint:
                    info.HasReparsePoint = true;
                    break;

                case AttrAttributeList:
                    info.HasAttributeList = true;
                    if (attrRefs is not null && !nonResident)
                    {
                        var listLength = U32(p + 16);
                        var listOffset = U16(p + 20);
                        if (listOffset + 26 <= length)
                        {
                            var available = (int)Math.Min(listLength, (uint)(length - listOffset));
                            CollectAttributeList(p + listOffset, available, attrRefs);
                        }
                    }
                    break;
            }

            offset += (int)length;
        }

        info.Attributes = attrs;
        info.Alloc = alloc;
        info.IndexAlloc = indexAlloc;
        info.Size = size;
        info.HasData = hasData;
        info.FirstName = first;
        info.NameCount = names.Count - first;
        return true;
    }

    /// <summary>
    /// 把名字塞进池子。8.3 短名（namespace=2）先收但不作为首选 ——
    /// 同父号的长名和短名指向同一个目录项，留下短名会让界面上一堆 FOO~1。
    /// 去重在 <see cref="PickNames"/> 里做。
    /// </summary>
    private static void CollectName(byte* attr, bool nonResident, MftNamePool pool, List<MftNameRef> names)
    {
        if (nonResident)
            return;

        var valueLength = U32(attr + 16);
        var valueOffset = U16(attr + 20);
        if (valueLength < 66 || valueOffset + 66 > U32(attr + 4))
            return;

        var v = attr + valueOffset;
        var parent = U64(v) & 0x0000FFFFFFFFFFFFUL;
        var nameChars = *(v + 64);
        var ns = *(v + 65);

        if (nameChars == 0)
            return;
        if (valueOffset + 66 + nameChars * 2 > U32(attr + 4))
            return;

        var span = new ReadOnlySpan<char>(v + 66, nameChars);
        var off = pool.Add(span);

        names.Add(new MftNameRef
        {
            ParentRecord = parent,
            NameOffset = off,
            NameLength = nameChars,
            Namespace = ns,
        });
    }

    /// <summary>
    /// 从一条记录的名字里挑出「这个文件在树里的位置」：
    ///   · 跳过 8.3 短名（同父号已有长名时）
    ///   · 同父号只留一条（长名优先）
    ///   · 不同父号 = 硬链接，全部保留
    /// 返回真正的名字条数；names[first..first+count) 之外的不再使用。
    /// </summary>
    public static int PickNames(List<MftNameRef> names, int first, int count)
    {
        if (count <= 1)
            return count;

        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(names);
        var slice = span.Slice(first, count);

        // 同一父号最多留一条：优先非 DOS 名字。
        var kept = 0;
        for (var i = 0; i < slice.Length; i++)
        {
            var candidate = slice[i];
            var merged = false;

            for (var k = 0; k < kept; k++)
            {
                if (slice[k].ParentRecord != candidate.ParentRecord)
                    continue;

                // 同父号：如果已留下的是 DOS 短名而当前是长名，替换掉。
                if (slice[k].Namespace == NameSpaceDos && candidate.Namespace != NameSpaceDos)
                    slice[k] = candidate;

                merged = true;
                break;
            }

            if (!merged)
                slice[kept++] = candidate;
        }

        return kept;
    }

    /// <summary>$ATTRIBUTE_LIST 在记录里的位置。常驻直接读 value，非驻留要按 runlist 去卷上读。</summary>
    public struct AttrListLocation
    {
        public bool Found;
        public bool IsResident;
        /// <summary>常驻：记录内 value 起点。非驻留时为 0。</summary>
        public int ValueOffset;
        /// <summary>常驻：value 字节数。</summary>
        public int ValueLength;
        /// <summary>非驻留：记录内 runlist 起点与长度。</summary>
        public int RunListOffset;
        public int RunListLength;
        /// <summary>非驻留：列表在磁盘上的有效字节数。</summary>
        public long DataSize;
    }

    /// <summary>
    /// 定位 $ATTRIBUTE_LIST。**假设 fixup 已经应用过**（同一个 buffer 刚被
    /// <see cref="Parse"/> 处理过），所以这里不再动保护单元。
    ///
    /// 为什么单独找一遍而不是在 Parse 里顺手收：列表本身可能是非驻留的
    /// （`data.1` 的列表 24 KB、9 簇），Parse 在内存里读不到盘上的内容，
    /// 只能把「去哪读」交回给调用方。
    /// </summary>
    public static AttrListLocation FindAttributeList(byte* rec, int recordSize)
    {
        var result = default(AttrListLocation);
        if (U32(rec) != 0x454C4946)
            return result;

        var attrsOffset = (int)U16(rec + 20);
        var usedSize = U32(rec + 24);
        if (usedSize > recordSize) usedSize = (uint)recordSize;

        var offset = attrsOffset;
        while (offset + 4 <= usedSize)
        {
            var type = U32(rec + offset);
            if (type == AttrEnd) break;

            var length = U32(rec + offset + 4);
            if (length < 16 || offset + length > recordSize) break;

            if (type == AttrAttributeList)
            {
                var p = rec + offset;
                var nonResident = *(p + 8) != 0;

                result.Found = true;
                result.IsResident = !nonResident;

                if (nonResident)
                {
                    // 头里的 mapping-pairs 偏移是**相对属性起点**的。之前直接返回它，
                    // 调用方又按「记录内偏移」去加，读到的是属性后面那几十字节
                    // （2026-12-07：data.1 的 $ATTRIBUTE_LIST 解出 0 个 run，
                    // 76 GB + 18 GB 的文件占用被算成 0）。这里统一折成记录内绝对偏移。
                    var runOff = (int)U16(p + 32);
                    result.RunListOffset = offset + runOff;
                    result.RunListLength = (int)length - runOff;
                    result.DataSize = I64(p + 48);
                }
                else
                {
                    result.ValueOffset = offset + U16(p + 20);
                    result.ValueLength = (int)U32(p + 16);
                }

                return result;
            }

            offset += (int)length;
        }

        return result;
    }

    /// <summary>
    /// $ATTRIBUTE_LIST 的项：type(4) + len(2) + nameLen(1) + nameOff(1) + lowestVcn(8)
    /// + fileRef(8) + attrId(2) + name。只收真的带数据的三种属性 ——
    /// $BITMAP / $EA 之类跟着走只是白读一遍记录。
    /// </summary>
    public static void CollectAttributeList(byte* p, int length, List<ulong> refs)
    {
        var i = 0;
        while (i + 26 <= length)
        {
            var entryLength = U16(p + i + 4);
            if (entryLength < 26 || i + entryLength > length)
                break;

            var type = U32(p + i);
            if (type is AttrData or AttrFileName or AttrStandardInformation)
            {
                var fileRef = U64(p + i + 16) & 0x0000FFFFFFFFFFFFUL;
                if (fileRef != 0)
                    refs.Add(fileRef);
            }

            i += entryLength;
        }
    }

    private static bool ApplyFixup(byte* rec, int recordSize, int usaOffset, int usaCount)
    {
        if (usaCount <= 0 || usaOffset + usaCount * 2 > recordSize)
            return false;

        var usa = rec + usaOffset;
        var usn = *(ushort*)usa;

        for (var i = 1; i < usaCount; i++)
        {
            var pos = i * FixupStride - 2;
            if (pos + 2 > recordSize)
                return false;

            // 保护单元的尾部不是 USN，说明这条记录读到的是中间态 —— 活卷上常见，
            // 跳过它比读出错值好（漏一条会被「活卷一致性」的统计看见）。
            if (*(ushort*)(rec + pos) != usn)
                return false;

            *(ushort*)(rec + pos) = *(ushort*)(usa + i * 2);
        }

        return true;
    }

    /// <summary>
    /// 只取记录 0 的 $DATA runlist。给 <see cref="MftVolume"/> 定位 $MFT 用 ——
    /// 这一步必须成立，否则后面的记录都读不到。
    /// </summary>
    public static MftVolume.Run[] ReadDataRunList(byte[] record, int recordSize, out string error)
    {
        error = string.Empty;

        fixed (byte* rec = record)
        {
            if (U32(rec) != 0x454C4946)
            {
                error = "记录 0 没有 FILE 标记";
                return [];
            }

            var usaOffset = U16(rec + 4);
            var usaCount = U16(rec + 6);
            if (!ApplyFixup(rec, recordSize, usaOffset, usaCount))
            {
                error = "记录 0 fixup 校验失败";
                return [];
            }

            var attrsOffset = (int)U16(rec + 20);
            var usedSize = U32(rec + 24);
            if (usedSize > recordSize)
                usedSize = (uint)recordSize;

            var offset = attrsOffset;
            while (offset + 4 <= usedSize)
            {
                var type = U32(rec + offset);
                if (type == AttrEnd)
                    break;

                var length = U32(rec + offset + 4);
                if (length < 16 || offset + length > recordSize)
                    break;

                var p = rec + offset;
                var nonResident = *(p + 8) != 0;
                var nameLength = *(p + 9);

                // $MFT 自己的主数据流：无名 + 非常驻。
                if (type == AttrData && nonResident && nameLength == 0)
                {
                    var runListOffset = U16(p + 32);
                    var runs = DecodeRunList(p + runListOffset, (int)(length - runListOffset));
                    if (runs.Length == 0)
                        error = "记录 0 的 $DATA runlist 为空";
                    return runs;
                }

                offset += (int)length;
            }
        }

        error = "记录 0 里没有主 $DATA 属性";
        return [];
    }

    /// <summary>
    /// 把一条记录的所有属性打成多行文本。**只给探针用** —— 生产路径上一个字节都不该走这里。
    /// 用途：某个文件的占用对不上时，看它的 $DATA 到底几段、runlist 多长、簇算出来多少。
    /// </summary>
    public static string Describe(byte* rec, int recordSize, int bytesPerCluster)
    {
        var sb = new System.Text.StringBuilder();

        if (U32(rec) != 0x454C4946)
            return "不是 FILE 记录";

        var usaOffset = U16(rec + 4);
        var usaCount = U16(rec + 6);
        var fixOk = ApplyFixup(rec, recordSize, usaOffset, usaCount);

        var flags = U16(rec + 22);
        var baseRef = U64(rec + 32) & 0x0000FFFFFFFFFFFFUL;
        sb.Append($"fixup={(fixOk ? "ok" : "FAIL")} flags=0x{flags:X4} seq={U16(rec + 16)} base={baseRef} links={U16(rec + 18)}");

        var attrsOffset = (int)U16(rec + 20);
        var usedSize = U32(rec + 24);
        if (usedSize > recordSize) usedSize = (uint)recordSize;

        var offset = attrsOffset;
        while (offset + 4 <= usedSize)
        {
            var type = U32(rec + offset);
            if (type == AttrEnd) break;

            var length = U32(rec + offset + 4);
            if (length < 16 || offset + length > recordSize) break;

            var p = rec + offset;
            var nonResident = *(p + 8) != 0;
            var nameLen = *(p + 9);
            var nameOff = U16(p + 10);
            var attrFlags = U16(p + 12);

            var name = nameLen > 0 && nameOff + nameLen * 2 <= length
                ? string.Concat(":", new string((char*)(p + nameOff), 0, nameLen))
                : string.Empty;

            if (nonResident)
            {
                var lowest = I64(p + 16);
                var highest = I64(p + 24);
                var runOff = U16(p + 32);
                var allocated = I64(p + 40);
                var dataSize = I64(p + 48);
                var clusters = runOff > 0 && runOff < length
                    ? CountAllocatedClusters(p + runOff, (int)(length - runOff))
                    : -1;

                sb.Append($"\n  type=0x{type:X2}{name} NR len={length} flags=0x{attrFlags:X4} "
                          + $"vcn={lowest}..{highest} runOff={runOff} allocated={allocated} dataSize={dataSize} "
                          + $"clusters={clusters} bytes={(clusters > 0 ? clusters * (long)bytesPerCluster : 0)}");
            }
            else
            {
                var valueLen = U32(p + 16);
                var valueOff = U16(p + 20);
                sb.Append($"\n  type=0x{type:X2}{name} R len={length} flags=0x{attrFlags:X4} valueLen={valueLen} valueOff={valueOff}");
            }

            offset += (int)length;
        }

        return sb.ToString();
    }

    /// <summary>
    /// 数一个 runlist 里**实际占簇**的簇数。
    /// 稀疏段（偏移字节数为 0，没有对应 LCN）不占物理空间，必须跳过 ——
    /// 不跳的话 `$BadClus:$Bad` 会报成整个卷那么大。
    /// </summary>
    public static long CountAllocatedClusters(byte* p, int length)
    {
        long total = 0;
        var i = 0;

        while (i < length)
        {
            var header = p[i++];
            if (header == 0)
                break;

            var lengthBytes = header & 0x0F;
            var offsetBytes = header >> 4;

            if (lengthBytes is 0 or > 8 || offsetBytes > 8)
                break;

            if (i + lengthBytes + offsetBytes > length)
                break;

            var runLength = ReadLE(p + i, lengthBytes);
            i += lengthBytes + offsetBytes;

            if (runLength <= 0)
                break;

            if (offsetBytes == 0)
                continue;

            total += runLength;
        }

        return total;
    }

    /// <summary>
    /// runlist 解码。每项 = 头字节（低 4 位长度字节数、高 4 位偏移字节数）+ 长度 + 相对偏移。
    /// 偏移是**相对上一个 LCN**的增量，不是绝对值。
    /// </summary>
    public static MftVolume.Run[] DecodeRunList(byte* p, int length)
    {
        var runs = new List<MftVolume.Run>(64);
        var lcn = 0L;
        var vcn = 0L;
        var i = 0;

        while (i < length)
        {
            var header = p[i++];
            if (header == 0)
                break;

            var lengthBytes = header & 0x0F;
            var offsetBytes = header >> 4;

            if (lengthBytes is 0 or > 8 || offsetBytes > 8)
                break;

            if (i + lengthBytes + offsetBytes > length)
                break;

            var runLength = ReadLE(p + i, lengthBytes);
            i += lengthBytes;

            var runOffset = ReadSignedLE(p + i, offsetBytes);
            i += offsetBytes;

            lcn += runOffset;

            if (runLength <= 0)
                break;

            runs.Add(new MftVolume.Run(vcn, lcn, runLength));
            vcn += runLength;
        }

        return runs.ToArray();
    }

    private static long ReadLE(byte* p, int bytes)
    {
        var v = 0L;
        for (var i = bytes - 1; i >= 0; i--)
            v = (v << 8) | p[i];
        return v;
    }

    private static long ReadSignedLE(byte* p, int bytes)
    {
        if (bytes == 0)
            return 0;

        var v = ReadLE(p, bytes);

        // 符号扩展：偏移是**有符号**的，向后跳的 run 会拿到负数。
        var signBit = 1L << (bytes * 8 - 1);
        if ((v & signBit) != 0)
            v -= 1L << (bytes * 8);

        return v;
    }
}
