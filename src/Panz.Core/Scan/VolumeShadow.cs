using System.Runtime.InteropServices;

namespace Panz.Core.Scan;

/// <summary>
/// 卷影副本（VSS 差异区）占用的取值与注入。
///
/// 为什么必须单独取：<c>C:\System Volume Information</c> 里能遍历到的只有几 MB 元数据，
/// 真正的差异数据块由 NTFS 直接持有 —— **目录扫描永远看不到它**。不取的话这堆字节会留在
/// <c>hidden = 卷级 used − 目录树合计</c> 里，看着像「无权限目录 + NTFS 元数据」，
/// 实际是卷影（本机实测 6.66 GB 的 hidden 就是这么来的）。
///
/// 数据源与 PS 版 <c>collect.ps1</c> 一致：<c>Win32_ShadowStorage</c>。
/// C# 侧没有 <c>System.Management</c>（三个 exe 都是 NativeAOT，<c>ComImport</c> 也不可用），
/// 所以这里手写 WMI 的最小调用链：IWbemLocator → IWbemServices → IEnumWbemClassObject → IWbemClassObject。
/// vtable 序号全部照 <c>WbemCli.Idl</c>（SDK 10.0.26100）数出来的，见每处注释。
///
/// **失败一律返回 <c>Used = -1</c>（未知），绝不返回 0** —— 0 的含义是「这个卷确实没有卷影」，
/// 两者在面板上一个显示 0 B、一个显示「—」，混淆了就是把不知道当成了没有。
/// 普通权限下 WMI 这个类会 AccessDenied，正是走 -1 这条路。
/// </summary>
public static unsafe class VolumeShadow
{
    /// <summary>卷影占用（字节）与备份点数量。<see cref="Used"/> 为 -1 表示本次没采到。</summary>
    public readonly record struct ShadowInfo(long Used, long Max, int Count)
    {
        public static ShadowInfo Unknown => new(-1, -1, -1);
        public bool IsKnown => Used >= 0;
    }

    /// <summary>一条 WMI 关联：差异区所在的卷（设备路径）+ 已用 / 上限。</summary>
    private readonly record struct StorageRow(string DiffVolume, long Used, long Max);

    /// <summary>
    /// 取本卷的卷影占用。需要管理员 —— 普通权限下返回 <see cref="ShadowInfo.Unknown"/>。
    /// <paramref name="trace"/> 非空时逐段写入诊断信息（CLI 的 <c>vss --trace</c> 用）。
    /// </summary>
    public static ShadowInfo Measure(string root, List<string>? trace = null)
    {
        if (root.Length < 2 || root[1] != ':')
            return ShadowInfo.Unknown;

        // 差异区挂在哪个卷上才是「占了这个盘的多少空间」。拿设备路径做比对，
        // 不比较盘符 —— 同一块盘可以有多个卷，盘符也可能被挪。
        var volumeGuid = VolumeGuidOf(root);
        trace?.Add($"volumeGuid={volumeGuid}");
        if (volumeGuid.Length == 0)
            return ShadowInfo.Unknown;

        // 备份点数量单独查一次（Win32_ShadowCopy）：ShadowStorage 只报「差异区用了多少」，
        // 不报「有几个还原点」。**先查它、且不受下面失败影响** —— 两件事是独立证据，
        // 差异区读不到不代表点数也读不到。两次 WMI 各初始化一次 COM，多花几十毫秒，
        // 比把两件事塞进同一次会话里好读 —— 快照一天一次，这点开销无所谓。
        var count = -1;
        if (Wmi.QueryShadowCopyCount(volumeGuid, out var copies, trace))
            count = copies;

        if (!Wmi.QueryShadowStorage(out var rows, trace))
            return new ShadowInfo(-1, -1, count);

        trace?.Add($"rows={rows.Count}");
        foreach (var row in rows)
            trace?.Add($"  row diffVolume={row.DiffVolume} used={row.Used} max={row.Max}");

        // 正常只有一条；多卷各挂差异区时按 DiffVolume 挑，不能像 PS 那样「取全局最大的那条」
        // （PS 那份排序取 [0] 在多盘机器上会把别的盘的卷影算到这个盘头上）。
        long used = 0, max = 0;
        var matched = false;
        foreach (var row in rows)
        {
            if (!MatchesVolume(row.DiffVolume, volumeGuid))
                continue;

            used += row.Used;
            if (row.Max > max) max = row.Max;
            matched = true;
        }

        // 没有匹配的关联 = 这个卷上确实没有差异区，是 0 而不是「不知道」。
        return matched ? new ShadowInfo(used, max, count) : new ShadowInfo(0, 0, count);
    }

    /// <summary>
    /// 差异区记录里的卷路径跟真实设备路径对不上号 —— 必须按 **GUID 片段**比：
    /// WMI 引用属性回的是 WQL 对象路径，反斜杠被转义过：
    /// <c>Win32_Volume.DeviceID="\\\\?\\Volume{guid}\\"</c>（实际字符是每个 \ 变成两个），
    /// 拿 <c>\\?\Volume{guid}\</c> 去做 IndexOf 永远匹配不到，静默返回 0 B。
    /// 实测 2026-10-31：第一次就是这么错的，探针打出 used=2.58 GB 而结论是 0。
    /// </summary>
    public static bool MatchesVolume(string diffVolume, string volumeGuid)
    {
        if (diffVolume.Length == 0 || volumeGuid.Length == 0)
            return false;

        var start = volumeGuid.IndexOf("Volume{", StringComparison.OrdinalIgnoreCase);
        var end = volumeGuid.IndexOf('}', start + 7);
        var token = start >= 0 && end > start ? volumeGuid[start..(end + 1)] : volumeGuid;

        return diffVolume.Contains(token, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 把卷影占用写进目录树：<c>&lt;卷根&gt;System Volume Information</c> 这条记录。
    ///
    /// 两种情形，处理错一种就会让 SVI 在差异里显示成「整块被删」（PS 版 2026-10-17 丢过一次）：
    ///   ① 树里没有这条（普通用户：SVI 的 ACL 只给 SYSTEM）→ 补一条，根的占用同步加上。
    ///   ② 树里已经有（管理员：目录本身列得出来，但里面只有几 MB 元数据）→ 用它覆盖，
    ///      差额补给根，否则根和子目录会同时算一遍。
    ///
    /// 只改 <c>Alloc</c> / <c>Size</c> / <c>SelfSize</c> 这些数值，
    /// <b>但会把 <c>Denied</c> 清掉</b>：这个目录真正占多少已经由 VSS 报告值覆盖了，
    /// 再标「无权限」会让面板的「N 个读不到的目录」把它算进去 —— 用户会以为
    /// 这块空间没统计到，其实它就在树上挂着（2026-11-18 用户要求剔除）。
    /// 返回改了几条（0 或 1）。
    /// </summary>
    public static int Inject(List<DirRec> dirs, string root, long vssUsed)
    {
        if (vssUsed < 0 || dirs.Count == 0)
            return 0;

        var trimmed = root.EndsWith('\\') ? root : root + "\\";
        var sviPath = trimmed + "System Volume Information";

        var rootIndex = -1;
        var sviIndex = -1;
        for (var i = 0; i < dirs.Count; i++)
        {
            var path = dirs[i].Path;
            if (rootIndex < 0 && string.Equals(path, trimmed, StringComparison.OrdinalIgnoreCase))
                rootIndex = i;
            if (sviIndex < 0 && string.Equals(path, sviPath, StringComparison.OrdinalIgnoreCase))
                sviIndex = i;
        }

        if (rootIndex < 0)
            return 0;

        if (sviIndex < 0)
        {
            dirs.Add(new DirRec
            {
                Path = sviPath,
                ParentPath = trimmed,
                Alloc = vssUsed,
                Size = vssUsed,
                SelfAlloc = vssUsed,
                SelfSize = vssUsed,
                Link = 0,
                FileCount = 0,
                CloudBytes = 0,
                // 这条记录是「按 VSS 报告值补的」，不是真的枚举出来的：
                // 标成 denied 会让 deniedCount 和「部分无权限」徽标凭空多一个。
                Denied = false,
            });

            var rootRec = dirs[rootIndex];
            rootRec.Alloc += vssUsed;
            rootRec.Size += vssUsed;
            dirs[rootIndex] = rootRec;
            return 1;
        }

        var existing = dirs[sviIndex];
        var allocDelta = vssUsed - existing.Alloc;
        var sizeDelta = vssUsed - existing.Size;
        existing.Alloc = vssUsed;
        existing.Size = vssUsed;
        existing.SelfAlloc = vssUsed;
        existing.SelfSize = vssUsed;
        // 枚举确实被拒过，但占用已经拿到手了 —— 两种「denied」都要清：
        // Denied 影响树里的徽标，SelfDenied 影响卡片的「N 个」计数。
        var wasDenied = existing.Denied;
        existing.Denied = false;
        existing.SelfDenied = false;
        dirs[sviIndex] = existing;

        // 它自己的标记清了还不够：扫描时这个 denied 是**向上传播**过的，
        // 卷根那一条已经在它名下打了标记。不撤的话会出现「D:// 显示部分无权限、
        // 下面一个都没有」——父级的标记找不到任何来源（2026-11-18 用户报的）。
        if (wasDenied)
            ClearAncestors(dirIndex: dirs, fromPath: sviPath);

        var root0 = dirs[rootIndex];
        root0.Alloc += allocDelta;
        root0.Size += sizeDelta;
        dirs[rootIndex] = root0;
        return 1;
    }

    /// <summary>
    /// 从 <paramref name="fromPath"/> 往上，把「只因为它才被标记」的祖先清掉。
    /// <para>
    /// 判断依据：这一层还有没有别的直接子目录带 Denied。有就停 —— 上面的标记
    /// 仍然成立，不能动。每层都重新判断，所以清一层能让更上层也跟着清。
    /// </para>
    /// </summary>
    private static void ClearAncestors(List<DirRec> dirIndex, string fromPath)
    {
        var parentOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hasDeniedChild = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < dirIndex.Count; i++)
        {
            var d = dirIndex[i];
            indexOf[d.Path] = i;
            if (string.IsNullOrEmpty(d.ParentPath))
                continue;
            parentOf[d.Path] = d.ParentPath;
            if (d.Denied)
                hasDeniedChild.Add(d.ParentPath);
        }

        var cur = fromPath;
        while (parentOf.TryGetValue(cur, out var parent))
        {
            if (hasDeniedChild.Contains(parent))
                break;                       // 这一层还有别的禁区，标记是对的
            if (!indexOf.TryGetValue(parent, out var idx))
                break;

            var rec = dirIndex[idx];
            if (!rec.Denied)
                break;                       // 本来就没错标

            rec.Denied = false;
            dirIndex[idx] = rec;
            cur = parent;
        }
    }

    /// <summary>卷的 NT 设备路径 <c>\\?\Volume{guid}\</c>，拿不到返回空串。</summary>
    private static string VolumeGuidOf(string root)
    {
        var mount = root.EndsWith('\\') ? root : root + "\\";

        // 缓冲先清零：API 成功时不保证写满，不清零 new string(char*) 会读到旧栈数据。
        var buffer = stackalloc char[64];
        for (var i = 0; i < 64; i++) buffer[i] = '\0';

        return GetVolumeNameForVolumeMountPointW(mount, buffer, 64) ? new string(buffer) : string.Empty;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, char* name, int length);

    // ---------------- WMI 最小调用链 ----------------
    //
    // 手写原因：NativeAOT 下 ComImport / System.Management 都用不了，只能读 vtable 直接调。
    // 每处 Slot(p, n) 的 n 都是从 WbemCli.Idl 里数出来的，改动前先回去数一遍。

    private static readonly Guid ClsidWbemLocator = new("4590f811-1d3a-11d0-891f-00aa004b2e24");
    private static readonly Guid IidWbemLocator = new("dc12a687-737f-11cf-884d-00aa004b2e24");
    private static readonly Guid IidWbemServices = new("9556dc99-828c-11cf-a37e-00aa003240c7");
    private static readonly Guid IidEnumWbemClassObject = new("027947e1-d731-11ce-a357-000000000001");

    private const int ClsctxInprocServer = 1;
    private const int CoinitMultithreaded = 0;
    private const int RpcEAuthnWinnt = 10;
    private const int RpcEImpLevelImpersonate = 3;
    private const int RpcEAuthnLevelCall = 3;
    private const int WbemFlagForwardOnly = 0x20;
    private const int WbemFlagReturnImmediately = 0x10;
    private const int WbemInfinite = -1;

    // VARIANT 在 x64 上是 **24 字节**（8 字节头 + 16 字节联合体，为了让 DECIMAL 8 字节对齐）。
    // 写成 16 会在 VariantClear 里踩坏栈。
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Variant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public IntPtr Pointer;
        [FieldOffset(8)] public long I64;
        [FieldOffset(8)] public ulong U64;
        [FieldOffset(8)] public int I32;
    }

    private const ushort VtEmpty = 0;
    private const ushort VtNull = 1;
    private const ushort VtI4 = 3;
    private const ushort VtBstr = 8;
    private const ushort VtUi4 = 19;
    private const ushort VtI8 = 20;
    private const ushort VtUi8 = 21;

    private static void* Slot(IntPtr instance, int index) => ((void**)*(void**)instance)[index];

    private static uint Release(IntPtr instance)
    {
        if (instance == IntPtr.Zero) return 0;
        return ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(instance, 2))(instance);
    }

    private static class Wmi
    {
        /// <summary>
        /// 查 Win32_ShadowStorage。<c>DiffVolume</c> 是引用属性，WMI 回的是设备路径字符串
        /// （形如 <c>\\?\Volume{guid}\</c>），所以调用方按包含匹配即可。
        /// </summary>
        public static bool QueryShadowStorage(out List<StorageRow> rows, List<string>? trace)
        {
            var list = new List<StorageRow>(2);
            var ok = Run("SELECT UsedSpace, MaxSpace, DiffVolume FROM Win32_ShadowStorage", obj =>
            {
                var diffVolume = ReadString(obj, "DiffVolume");
                var used = ReadLong(obj, "UsedSpace");
                var max = ReadLong(obj, "MaxSpace");
                trace?.Add($"  对象 diffVolume='{diffVolume}' used={used} max={max}");
                if (diffVolume.Length > 0)
                    list.Add(new StorageRow(diffVolume, used < 0 ? 0 : used, max < 0 ? 0 : max));
            }, trace);

            rows = list;
            return ok;
        }

        /// <summary>
        /// 数本卷有几个备份点（<c>Win32_ShadowCopy.VolumeName</c> 是**源卷**的设备路径）。
        /// 取不到时 <paramref name="count"/> 返回 -1 —— 与 Used 一样，「不知道」不能当 0。
        /// </summary>
        public static bool QueryShadowCopyCount(string volumeGuid, out int count, List<string>? trace)
        {
            var hits = 0;
            var objects = 0;
            var named = 0;
            var ok = Run("SELECT VolumeName FROM Win32_ShadowCopy", obj =>
            {
                objects++;
                var name = ReadString(obj, "VolumeName");
                trace?.Add($"  shadowVolume='{name}'");
                if (name.Length == 0)
                    return;
                named++;
                if (MatchesVolume(name, volumeGuid))
                    hits++;
            }, trace);

            // **拿回对象却一个 VolumeName 都没有 = 属性名写错或读不到，不是「没有备份点」。**
            // 这正是这个文件最怕的失败模式：静默返回 0，页面上就成了「0 个还原点」。
            if (ok && objects > 0 && named == 0)
            {
                trace?.Add($"Win32_ShadowCopy 返回 {objects} 个对象但 VolumeName 全空 → 当未知");
                count = -1;
                return false;
            }

            count = ok ? hits : -1;
            trace?.Add($"备份点 = {(ok ? hits.ToString() : "未知")}（扫描对象 {objects} 个）");
            return ok;
        }

        /// <summary>
        /// 跑一条 WQL，把每个结果对象交给 <paramref name="onObject"/>（对象用完就释放）。
        ///
        /// COM 那段是 NativeAOT 下唯一可行的写法：ComImport / System.Management 都不可用，
        /// 只能按 vtable 号直接调。两处查询共用这一段，改 vtable 号时只改一处。
        /// </summary>
        private static bool Run(string wql, Action<IntPtr> onObject, List<string>? trace)
        {
            var hr = CoInitializeEx(IntPtr.Zero, CoinitMultithreaded);
            trace?.Add($"CoInitializeEx hr=0x{hr:X8}");
            var ownsCom = hr >= 0;   // RPC_E_CHANGED_MODE 时线程已经初始化过，不归我们管
            try
            {
                var locator = CreateLocator();
                trace?.Add($"CoCreateInstance locator={(locator == IntPtr.Zero ? "null" : "ok")}");
                if (locator == IntPtr.Zero)
                    return false;

                try
                {
                    var services = ConnectServer(locator, trace);
                    trace?.Add($"ConnectServer services={(services == IntPtr.Zero ? "null" : "ok")}");
                    if (services == IntPtr.Zero)
                        return false;

                    try
                    {
                        // 同一进程内的 ROOT\CIMV2 也要设一次，否则中文名/权限相关信息可能拿不全。
                        // 失败不致命（本地调用通常已经够权限），继续走。
                        var blanket = CoSetProxyBlanket(services, RpcEAuthnWinnt, 0, IntPtr.Zero,
                            RpcEAuthnLevelCall, RpcEImpLevelImpersonate, IntPtr.Zero, 0);
                        trace?.Add($"CoSetProxyBlanket hr=0x{blanket:X8}");

                        return ExecQuery(services, wql, onObject, trace);
                    }
                    finally
                    {
                        Release(services);
                    }
                }
                finally
                {
                    Release(locator);
                }
            }
            finally
            {
                if (ownsCom) CoUninitialize();
            }
        }

        private static IntPtr CreateLocator()
        {
            var clsid = ClsidWbemLocator;
            var iid = IidWbemLocator;
            return CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxInprocServer, ref iid, out var instance) < 0
                ? IntPtr.Zero
                : instance;
        }

        /// <summary>IWbemLocator::ConnectServer 是接口的第 0 个方法（vtable 3）。</summary>
        private static IntPtr ConnectServer(IntPtr locator, List<string>? trace)
        {
            var ns = Marshal.StringToBSTR("ROOT\\CIMV2");
            try
            {
                var services = IntPtr.Zero;
                var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr, IntPtr*, int>)
                    Slot(locator, 3);
                var hr = fn(locator, ns, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, &services);
                trace?.Add($"ConnectServer hr=0x{hr:X8}");
                return hr < 0 ? IntPtr.Zero : services;
            }
            finally
            {
                Marshal.FreeBSTR(ns);
            }
        }

        private static bool ExecQuery(IntPtr services, string wql, Action<IntPtr> onObject, List<string>? trace)
        {
            var language = Marshal.StringToBSTR("WQL");
            var query = Marshal.StringToBSTR(wql);
            try
            {
                var enumerator = IntPtr.Zero;
                // IWbemServices::ExecQuery 是第 17 个方法（之前 17 个：OpenNamespace / CancelAsyncCall /
                // QueryObjectSink / GetObject / GetObjectAsync / PutClass / PutClassAsync / DeleteClass /
                // DeleteClassAsync / CreateClassEnum / CreateClassEnumAsync / PutInstance / PutInstanceAsync /
                // DeleteInstance / DeleteInstanceAsync / CreateInstanceEnum / CreateInstanceEnumAsync）
                // ⇒ vtable 3 + 17。
                var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr*, int>)
                    Slot(services, 20);
                var hr = fn(services, language, query, WbemFlagForwardOnly | WbemFlagReturnImmediately,
                    IntPtr.Zero, &enumerator);
                trace?.Add($"ExecQuery '{wql}' hr=0x{hr:X8} enum={(enumerator == IntPtr.Zero ? "null" : "ok")}");
                if (hr < 0)
                    return false;
                if (enumerator == IntPtr.Zero)
                    return true;   // 没有关联也算成功（空结果）

                try
                {
                    return ReadAll(enumerator, onObject, trace);
                }
                finally
                {
                    Release(enumerator);
                }
            }
            finally
            {
                Marshal.FreeBSTR(language);
                Marshal.FreeBSTR(query);
            }
        }

        /// <summary>
        /// 取完整个结果集。返回 false = 取不到（**不能当成 0 条**）。
        ///
        /// ⚠️ 普通权限下 <c>ExecQuery</c> 是成功的，错误要等到 <c>Next</c> 才冒出来：
        /// 实测返回 <c>0x80041014 WBEM_E_INITIALIZATION_FAILURE</c> —— 这正是 PS 版注释里
        /// 说的「普通用户下会初始化失败」。不判这个 hr 就会把「没权限」当成「没有卷影」，
        /// 面板上显示 0 B 而不是「—」。
        /// </summary>
        private static bool ReadAll(IntPtr enumerator, Action<IntPtr> onObject, List<string>? trace)
        {
            // IEnumWbemClassObject::Next 是第 1 个方法（Reset / Next / NextAsync / Clone / Skip）⇒ vtable 4。
            var next = (delegate* unmanaged[Stdcall]<IntPtr, int, uint, IntPtr*, uint*, int>)Slot(enumerator, 4);

            // 用栈上缓冲区取对象指针：一次一个，够用且不用管释放长度。
            IntPtr* objects = stackalloc IntPtr[1];
            var guard = 0;
            var total = 0;
            while (true)
            {
                uint returned = 0;
                objects[0] = IntPtr.Zero;
                var hr = next(enumerator, WbemInfinite, 1, objects, &returned);
                if (hr < 0)
                {
                    trace?.Add($"Next 失败 hr=0x{hr:X8}（0x80041014 = WBEM_E_INITIALIZATION_FAILURE，通常是没提权）");
                    return false;
                }

                if (returned == 0 || objects[0] == IntPtr.Zero)
                {
                    trace?.Add($"Next 结束 hr=0x{hr:X8}，共 {total} 行");
                    return true;   // WBEM_S_FALSE：正常结束
                }

                if (++guard > 256)
                    return true;   // 防死循环（同时是数量上限）：差异区关联就几条，备份点一般也就几十个

                total++;
                try
                {
                    onObject(objects[0]);
                }
                finally
                {
                    Release(objects[0]);
                }
            }
        }

        /// <summary>IWbemClassObject::Get 是第 1 个方法（GetQualifierSet 在前）⇒ vtable 4。</summary>
        private static bool GetProperty(IntPtr obj, string name, out Variant value)
        {
            value = default;
            var wide = Marshal.StringToHGlobalUni(name);
            try
            {
                Variant local = default;
                var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, Variant*, int*, int*, int>)
                    Slot(obj, 4);
                var hr = fn(obj, wide, 0, &local, null, null);
                if (hr < 0)
                    return false;
                value = local;
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(wide);
            }
        }

        private static string ReadString(IntPtr obj, string name)
        {
            if (!GetProperty(obj, name, out var value))
                return string.Empty;

            try
            {
                return value.Vt == VtBstr && value.Pointer != IntPtr.Zero
                    ? Marshal.PtrToStringUni(value.Pointer) ?? string.Empty
                    : string.Empty;
            }
            finally
            {
                VariantClear(&value);
            }
        }

        /// <summary>
        /// uint64 的 CIM 属性经 WMI 回来一般是 BSTR 而不是 VT_UI8 —— 两种都认，
        /// 不认 BSTR 的话 UsedSpace 会恒等于 0（看着像「没有卷影」）。
        /// </summary>
        private static long ReadLong(IntPtr obj, string name)
        {
            if (!GetProperty(obj, name, out var value))
                return -1;

            try
            {
                switch (value.Vt)
                {
                    case VtUi8: return (long)value.U64;
                    case VtI8: return value.I64;
                    case VtI4: return value.I32;
                    case VtUi4: return (uint)value.I32;
                    case VtBstr:
                        return value.Pointer != IntPtr.Zero && long.TryParse(Marshal.PtrToStringUni(value.Pointer), out var parsed)
                            ? parsed
                            : -1;
                    case VtNull:
                    case VtEmpty:
                        return 0;
                    default:
                        return -1;
                }
            }
            finally
            {
                VariantClear(&value);
            }
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, int coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int context, ref Guid iid, out IntPtr instance);

    [DllImport("ole32.dll")]
    private static extern int CoSetProxyBlanket(IntPtr proxy, int authnSvc, int authzSvc, IntPtr serverPrincipleName,
        int authnLevel, int impLevel, IntPtr authInfo, int capabilities);

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(Variant* value);
}
