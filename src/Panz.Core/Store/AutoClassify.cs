using System.Diagnostics;
using Panz.Core.Diagnostics;
using Panz.Core.Rules;
using Panz.Core.Rules.Derive;
using Panz.Core.Rules.Fingerprint;

namespace Panz.Core.Store;

/// <summary>
/// 首扫自动归类：把「够格」的推导候选直接落成规则，然后重算 → 再推导，直到收敛。
///
/// **它不改推导算法**。候选还是 <see cref="Rules.Derive.Deriver"/> 那一套（指纹 → 卸载项 →
/// AppX → exe → …），这里只决定「哪些候选不用问人」。
///
/// 为什么在 Core 而不是 App：CLI（<c>panzcli autoclassify</c>）和未来的后台任务要能复用，
/// 而且它跟 <see cref="Reclassify"/> 一样属于「改归属」这件事，不该依赖任何 UI。
///
/// 三个阈值不同，是因为**失败代价不对称**（见 SPEC §4.1）：
///   · wide 判错 = 整棵摊开：每个子目录都浮到待复核，而自动归档只覆盖其中靠卸载项 / AppX
///     强证据的一小部分，剩下的大头要人一条条点 —— **人工负担最重**，不是「安全失败」。
///     三个出口差一个数量级：「唯一子目录是产品」那条只浮出 1 条、且它本身有强证据，
///     人工常为 0；最贵的是「子目录是容器」的链式传染（见 SPEC-derive-layering §4.2）
///   · app 判错 = 整棵子树归错应用，数字静默出错 → 88，且类别/名称有疑点就不动
///   · nonapp 判错 = 整块被藏起来，用户可能永远不知道 → 90
///
/// ⚠️ **wide 的门槛方向要收紧，不是放松。** 现行 80 是历史值（那时把「子目录浮出」当成
/// 「用户看得见就等于安全」，漏掉了它带来的人工成本）。判 wide 的正当前提只有两条：
/// ① 结构公理（AppData 系列等，子目录确实各归各的主）；② 子目录之间确实互不相干。
/// 能并进一个共同主题（开发仓库 / 下载 / 媒体库 / 游戏库 / 备份归档）就整棵判主体；
/// 看不出共同主题又判不出主体 → 判 nonapp，**不要退而求其次判 wide**。
/// 口径与 AI 取证提示词同源（<see cref="Llm.ReviewPrompt"/>：「wide 是最后手段」）。
///
/// 阈值必须是常量 + 单一出处。UI / 日志 / 提示词里出现的数字一律从这里读 ——
/// 写死过一次「每轮 8 次」的坑，模型照着复述。
/// </summary>
public static class AutoClassify
{
    /// <summary>
    /// wide（容器）自动落盘门槛。
    /// <para>
    /// ⚠️ 判错 wide 不写错数字，但会把整棵子目录摊到待复核 —— 而自动归档只覆盖其中一小部分，
    /// 所以它的真实代价是**人工负担**，比 app / nonapp 都重。现行 80 是历史值，方向是收紧
    /// （2026-11-26 用户定）。
    /// <para>
    /// 出口不同代价差一个数量级：壳（唯一子目录是产品）只浮出 1 条且大概率自动归档，
    /// 链式传染（子目录是容器）最贵。这个常量管的是整体门槛，**不能按最便宜的出口来定**，
    /// 也不能拿它去收紧最便宜的那条。见 SPEC-derive-layering §4.2。
    /// </para>
    /// </para>
    /// </summary>
    public const int WideMinConfidence = 80;

    /// <summary>app（主体）自动落盘门槛。判错会让整棵子树归错应用且数字静默出错。</summary>
    public const int AppMinConfidence = 88;

    /// <summary>nonapp（杂项）自动落盘门槛。判错等于整块被藏起来。</summary>
    public const int NonAppMinConfidence = 90;

    /// <summary>最多几轮。逐层剥最坏见过 9 层，第 9 层通常是 <c>AppData\Local\&lt;app&gt;\…</c>，价值低。</summary>
    public const int MaxRounds = 8;

    /// <summary>
    /// 构建阶段的时间预算。**只算这一段**：从扫描落库完到数据能上屏，不含枚举 / 扫描本身。
    /// 检查点在每轮开头，不在轮中 —— 事务不能被时间切断。
    /// </summary>
    public const int TimeBudgetMs = 60_000;

    /// <summary>每轮最多落几条。跟 <see cref="PendingScan.MaxItems"/> 同值，多的留给下一轮（或人工）。</summary>
    public const int MaxPerRound = 300;

    /// <summary>
    /// 这个置信度以上算「事实」而不是「推断」—— 对应 <c>卸载项/精确</c> 那一档。
    /// 只用来算摘要里的「其中 M 处是推断」，不参与落盘判定。
    /// </summary>
    public const int FactConfidence = 96;

    /// <summary>
    /// 安装区根（Program Files / ProgramData / AppData 各档）的固化置信度。
    /// 这是**结构事实**不是推断：这些目录不可能是某个应用，只能是「子目录各自判」的容器。
    /// 用 100 是为了让 <see cref="Result.Inferred"/> 不算它。
    /// </summary>
    public const int InstallAreaRootConfidence = 100;

    /// <summary>一轮落盘要写的东西：一条规则 + 删掉它对应的待复核行。</summary>
    public readonly record struct RuleWrite(
        string Key, bool IsPattern, string Form, string? App, string? Cat, string? Note,
        string PendingPath, int Confidence);

    /// <summary>循环结果。摘要文案要用的三个数都在这里，别让调用方自己数。</summary>
    public sealed class Result
    {
        /// <summary>本次落盘的规则总数。</summary>
        public int Written { get; set; }

        /// <summary>其中置信度低于 <see cref="FactConfidence"/> 的条数（属于「推断」）。</summary>
        public int Inferred { get; set; }

        /// <summary>循环结束后该卷还剩多少条待复核。</summary>
        public int PendingAfter { get; set; }

        /// <summary>实际跑了几轮。</summary>
        public int Rounds { get; set; }

        /// <summary>构建阶段耗时（毫秒）。</summary>
        public long ElapsedMs { get; set; }

        /// <summary>停止原因：no-candidate / max-rounds / time-budget / cancelled / dry-run / error。</summary>
        public string StopReason { get; set; } = string.Empty;

        /// <summary>没落盘就被跳过的条数（够格但被每轮上限截掉的）。</summary>
        public int Deferred { get; set; }

        /// <summary>落在安装区之外、被直接排除的条数（不参与自动归类，留给人工）。</summary>
        public int OutOfScope { get; set; }

        /// <summary>dry-run 时为 true：只算不写。</summary>
        public bool DryRun { get; set; }
    }

    /// <summary>
    /// 跑收敛循环。
    /// </summary>
    /// <param name="volume">盘符字母（<c>C</c>），不带反斜杠。</param>
    /// <param name="snapshotId">要重算的那份快照。必须已经是该卷最新的一份，否则 <see cref="Reclassify"/> 的守卫会拒绝同步待复核。</param>
    /// <param name="evidenceDir">
    /// 证据目录。<c>null</c> = 生产默认目录；<c>""</c>（空串）= 不跑推导 ——
    /// 后者会让下一层浮不出来，只用于「只想看本轮能落多少」的排查。
    /// </param>
    /// <param name="isCancelled">每轮开头问一次。返回 true 就停，已落盘的**不回滚**（每轮都是完整事务）。</param>
    /// <param name="cache">跨轮共享的推导缓存。不传就会每轮从零扫子目录，剥层收益直接归零。</param>
    /// <param name="dryRun">只算不写：跑一轮、把够格项算出来就停。</param>
    /// <param name="onRound">每轮结束回调（轮次、本轮写入数、当前待复核数、累计毫秒）。CLI 打印 / 页面推进度用。</param>
    public static Result Run(
        Store store,
        string volume,
        long snapshotId,
        string? evidenceDir = null,
        Func<bool>? isCancelled = null,
        Rules.Derive.DeriveCache? cache = null,
        bool dryRun = false,
        Action<int, int, int, long>? onRound = null)
    {
        ArgumentNullException.ThrowIfNull(store);

        var vol = volume.TrimEnd('\\', ':').ToUpperInvariant();
        var result = new Result { DryRun = dryRun };
        var clock = Stopwatch.StartNew();

        // 安装区名单：自动归类只在这个范围内生效（见 IsEligible）。
        // 指纹库是静态的，整个收敛循环取一次就够。
        var map0 = AppMap.Load(store, vol);
        var traits = map0.Traits;

        // **先把安装区根固化成容器**（2026-11-15 用户定）。
        // 首扫时这些目录一条规则都没有，只能靠推导现算 wide；只要哪天 exe / 卸载项
        // 把它们判成 app，整棵子树就归错了 —— 而它们是 Program Files 这一级的东西，
        // 错一次就是一整块。固化之后就固定是「容器，子目录各自判」。
        // 幂等：已经有容器规则 / 用户手工设过主体的一律跳过。
        var seeded = SeedInstallAreaRoots(store, vol, map0, traits);
        if (seeded > 0)
        {
            var mapSeeded = AppMap.Load(store, vol);
            var rs = Reclassify.Run(store, snapshotId, mapSeeded, evidenceDir, syncPending: true, cache: cache);
            ErrorLog.Note("autoclassify", $"seeded {seeded} 个安装区根为容器，重算后待复核 {rs.PendingCount} 条");
        }

        // 「有 pending 才跑」：没有待办就直接返回，日志里留一行说明。
        // 每次扫描都会走到这里（不是只在首扫），日常增量的绝大多数情况就是这一支。
        var initial = PendingOf(store, vol);
        if (initial.Count == 0)
        {
            result.PendingAfter = 0;
            result.StopReason = "no-pending";
            result.ElapsedMs = clock.ElapsedMilliseconds;
            ErrorLog.Note("autoclassify", $"skip vol={vol} snap=#{snapshotId}：没有待复核项");
            return result;
        }

        for (var round = 1; round <= MaxRounds; round++)
        {
            // 检查点放在轮开头：中途停会把一个事务切两半
            if (isCancelled?.Invoke() == true) { result.StopReason = "cancelled"; break; }
            if (clock.ElapsedMilliseconds >= TimeBudgetMs) { result.StopReason = "time-budget"; break; }

            var pending = PendingOf(store, vol);
            var eligible = new List<PendingRow>();
            foreach (var row in pending)
            {
                if (IsEligible(row, traits)) { eligible.Add(row); }
                else if (traits.InstallAreas.Count > 0 && !ContainerCheck.IsInstallArea(row.Path, traits))
                {
                    // 单列出来：这几条不是「置信度不够」，是「根本不在安装区」，
                    // 用户看到数字才知道为什么它们一直不动
                    result.OutOfScope++;
                }
            }

            if (eligible.Count == 0)
            {
                result.PendingAfter = pending.Count;
                result.StopReason = "no-candidate";
                Note(round, 0, 0, pending.Count, clock, "no-candidate");
                onRound?.Invoke(round, 0, pending.Count, clock.ElapsedMilliseconds);
                break;
            }

            // 占用大的先落：被每轮上限截断时，先保「数字影响最大」的那几条
            eligible.Sort(static (a, b) => b.Alloc.CompareTo(a.Alloc));
            result.Deferred += Math.Max(0, eligible.Count - MaxPerRound);
            if (eligible.Count > MaxPerRound) eligible.RemoveRange(MaxPerRound, eligible.Count - MaxPerRound);

            result.Rounds = round;

            if (dryRun)
            {
                // 只算不写：写进去的话这些行就不会再出现在 pending 里，第二轮立刻收敛，看不出规模
                foreach (var row in eligible) CountWrite(result, row);
                result.PendingAfter = pending.Count;
                result.StopReason = "dry-run";
                Note(round, eligible.Count, eligible.Count, pending.Count, clock, "dry-run");
                onRound?.Invoke(round, eligible.Count, pending.Count, clock.ElapsedMilliseconds);
                break;
            }

            var writes = new List<RuleWrite>(eligible.Count);
            foreach (var row in eligible)
            {
                var write = ToWrite(row);
                if (write is null) continue;          // 理论上不会：IsEligible 已经保证 form/app 齐
                writes.Add(write.Value);
                CountWrite(result, row);
            }

            if (writes.Count == 0)
            {
                result.StopReason = "no-candidate";
                Note(round, eligible.Count, 0, pending.Count, clock, "no-candidate");
                onRound?.Invoke(round, 0, pending.Count, clock.ElapsedMilliseconds);
                break;
            }

            try
            {
                store.ApplyAutoClassifiedRules(vol, writes);
            }
            catch (Exception ex)
            {
                // 单轮写库失败 = 整个循环停止，已提交的轮次保留。**不重试** ——
                // 重试会把同一批候选再写一遍。
                ErrorLog.Report("autoclassify-write", ex);
                result.StopReason = "error";
                result.Rounds = round;
                break;
            }

            // 规则变了必须重载；重建会重算归属 + 重算 pending（浮出下一层）
            var map = AppMap.Load(store, vol);
            var r = Reclassify.Run(store, snapshotId, map, evidenceDir, syncPending: true, cache: cache);
            result.PendingAfter = r.PendingCount;

            Note(round, eligible.Count, writes.Count, result.PendingAfter, clock, "");
            onRound?.Invoke(round, writes.Count, result.PendingAfter, clock.ElapsedMilliseconds);
        }

        if (result.StopReason.Length == 0) result.StopReason = "max-rounds";

        result.ElapsedMs = clock.ElapsedMilliseconds;
        ErrorLog.Note("autoclassify",
            $"done vol={vol} snap=#{snapshotId} rounds={result.Rounds} written={result.Written} " +
            $"inferred={result.Inferred} pending={result.PendingAfter} deferred={result.Deferred} " +
            $"outOfScope={result.OutOfScope} " +
            $"elapsed={result.ElapsedMs}ms stop={result.StopReason}");

        return result;
    }

    /// <summary>
    /// 够不够格自动落盘。**纯函数**，CLI / 页面要用同一个判据时调这里，别各写一份。
    ///
    /// <para>
    /// <paramref name="traits"/> 非空时还要过一道**安装区**：只自动归类落在
    /// <c>traits.installAreas</c> 里的目录（Program Files、ProgramData、AppData 各档、
    /// WindowsApps）。范围外的一律留给人 —— <c>C:\Windows</c>、用户自建的
    /// <c>D:\项目</c>、根目录下的临时目录，这些位置的「应用」往往是系统组件或用户自己的东西，
    /// 判错了不会有任何人去翻，而 pending 至少摆在那儿（2026-11-15 用户定）。
    /// </para>
    ///
    /// <para>
    /// 传 <c>null</c> = 不限范围（单测 / 排查用），生产路径必须传。
    /// </para>
    /// </summary>
    public static bool IsEligible(PendingRow row, FingerprintTraits? traits = null)
    {
        if (traits is not null && traits.InstallAreas.Count > 0 &&
            !ContainerCheck.IsInstallArea(row.Path, traits))
        {
            return false;
        }

        return row.Form switch
        {
            "wide" => row.Confidence >= WideMinConfidence,

            // 类别是猜的、或者名称有真冲突 → 整棵子树的数字都会跟着错，留给人工
            "app" => row.Confidence >= AppMinConfidence && !row.CatInferred && !row.NameReview,

            "nonapp" => row.Confidence >= NonAppMinConfidence,

            _ => false,
        };
    }

    /// <summary>某卷的待复核行。pending_items 按路径存，没有卷列 —— 按盘符前缀筛。</summary>
    public static IReadOnlyList<PendingRow> PendingOf(Store store, string volume)
    {
        var prefix = volume.TrimEnd('\\', ':') + ":";
        var all = store.ReadPendingAll();
        var list = new List<PendingRow>(all.Count);
        foreach (var row in all)
        {
            if (row.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                list.Add(row);
        }
        return list;
    }

    /// <summary>
    /// 把 <c>traits.installAreas</c> 里的每一项写成「容器」规则。返回写了几条。
    ///
    /// <para>
    /// 只在三种情况下跳过：已经有容器规则（幂等）、用户手工设成了主体（不抢人的结论）、
    /// 目录在这台机器上不存在（<c>Program Files (x86)</c> 不是每台都有）。
    /// </para>
    ///
    /// <para>
    /// <c>&lt;user&gt;</c> 按<b>本机</b>用户名展开 —— 指纹库是跨机器的，规则是这台机器的。
    /// </para>
    /// </summary>
    private static int SeedInstallAreaRoots(Store store, string vol, AppMap map, FingerprintTraits traits)
    {
        if (traits.InstallAreas.Count == 0) return 0;

        var user = PathCanon.LocalUserName();
        var writes = new List<RuleWrite>();
        foreach (var area in traits.InstallAreas)
        {
            var rel = area.Replace(PathCanon.UserToken, user, StringComparison.Ordinal);
            var path = vol + ":\\" + rel;

            // 「有没有被覆盖」用 Match —— 它一次查完精确规则 / 通配 / 容器 / **指纹库**。
            // 指纹库里这 9 个根本来就各有一条 wide 条目，命中就说明推导每次都会判 wide，
            // 再写一条规则只是把同一件事记两遍，规则表白白多出十条「自动 · 安装区根」
            // （2026-11-15 用户截图报的）。真正要补的只有「规则和指纹都没有」的那种情况。
            if (map.Match(path) is not null) continue;
            if (!Directory.Exists(path)) continue;       // 这台机器上没有这个目录

            writes.Add(new RuleWrite(
                Normalize(path), false, "wide", null, null,
                "自动 · 安装区根目录，子目录各自判", path, InstallAreaRootConfidence));
        }

        if (writes.Count == 0) return 0;

        store.ApplyAutoClassifiedRules(vol, writes);
        return writes.Count;
    }

    private static void CountWrite(Result result, PendingRow row)
    {
        result.Written++;
        if (row.Confidence < FactConfidence) result.Inferred++;
    }

    /// <summary>
    /// 待复核行 → 一条规则。
    ///
    /// 通配规则（AppX 层）必须用候选的 pattern，不能用 pending 行里的样本路径 ——
    /// 后者只会对一个包生效，下次扫描同系列的新包又要重新判一遍。
    /// </summary>
    private static RuleWrite? ToWrite(PendingRow row)
    {
        if (row.Form is not ("app" or "wide" or "nonapp")) return null;

        var pattern = row.CandPattern ?? string.Empty;
        var isPattern = pattern.Length > 0;
        var key = Normalize(isPattern ? pattern : row.Path);
        if (key.Length == 0) return null;

        // app 之外不带应用名：wide 是「壳」，nonapp 是「杂项」，挂个应用名会把子目录的归属带偏。
        // nonapp 也不带类别 —— AppMap 读到会忽略并记警告（历史上是 PS 版的坑）。
        var app = row.Form == "app" ? row.App : null;
        var cat = row.Form == "app" ? row.Cat : null;

        return new RuleWrite(key, isPattern, row.Form, app, cat, row.Note, row.Path, row.Confidence);
    }

    private static string Normalize(string path)
        => path.Trim().ToLowerInvariant().TrimEnd('\\');

    private static void Note(int round, int eligible, int written, int pending, Stopwatch clock, string stop)
        => ErrorLog.Note("autoclassify",
            $"round {round} | eligible {eligible} | written {written} | pending {pending} " +
            $"| elapsed {clock.ElapsedMilliseconds}ms | stop={stop}");
}
