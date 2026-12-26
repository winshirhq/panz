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
/// 为什么在 Core 而不是 App：命令行工具和未来的后台任务要能复用，
/// 而且它跟 <see cref="Reclassify"/> 一样属于「改归属」这件事，不该依赖任何 UI。
///
/// 三档门槛**现在统一是 90**（2026-11-26 用户定），但三个常量分开留着 —— 它们是三个不同的
/// 失败面，将来要单独调时不必再拆。
///
/// 为什么先统一（旧口径是 wide 80 / app 88 / nonapp 90）：那套数字按「失败代价不对称」推出来，
/// 隐含假设是「同一形态的候选，可信度和代价都一样」。实际不是 —— wide 里「唯一子目录是产品」
/// 只浮出 1 条，「子目录是容器」会逐层放大；app 里「卸载项精确」和「exe 同族」差着两个证据档。
/// 统一门槛之后，**档位差异全部交给判据自己的分数表达**，门槛只剩一条「够不够硬」的线。
///
/// ⚠️ 门槛抬到 90 的当天，现行分数下能自动落盘的只剩 92 以上那批（卸载项精确 / AppX 安装目录 /
/// 安装区根 / 跨区精确），wide 85、app 88、nonapp 80 全部落在线下。这是预期状态 ——
/// 接下来按「判错之后能不能被自动归档覆盖」逐条给判据重打分数，把该自动的抬回线上。
///
/// **不看路径在哪**（2026-11-26 用户定）。原来还有一道「必须在 <c>traits.installAreas</c> 内」
/// 的守卫，已摘掉 —— 安装区不该是一票否决，将来作为**判据分数的加分项**（在安装区内 → 加分），
/// 而不是闸门。理由：范围外也有大量真应用（`D:\Program Files\X`、便携软件目录），
/// 一刀切拦掉等于把它们永久钉在待复核上；而真正的风险（`C:\Windows` 里的系统组件）
/// 该由分数和判据表达，不该靠路径白名单。
///
/// wide 的口径仍然最高：判错它不写错数字，但会把子目录摊到待复核，代价落在人身上。
/// 判 wide 的正当前提只有两条：① 结构公理（AppData 系列等，子目录确实各归各的主）；
/// ② 子目录之间确实互不相干。能并进一个共同主题（开发仓库 / 下载 / 媒体库 / 游戏库 /
/// 备份归档）就整棵判主体；看不出共同主题又判不出主体 → 判 nonapp，**不要退而求其次判 wide**。
/// 与 AI 取证提示词同源（<see cref="Llm.ReviewPrompt"/>：「wide 是最后手段」）。
///
/// 阈值必须是常量 + 单一出处。UI / 日志 / 提示词里出现的数字一律从这里读 ——
/// 写死过一次「每轮 8 次」的坑，模型照着复述。
/// </summary>
public static class AutoClassify
{
    /// <summary>
    /// wide（容器）自动落盘门槛。现行 90，与另外两档同值（见类注释）。
    /// <para>
    /// 判错 wide 不写错数字，但会把整棵子目录摊到待复核，代价是人。所以它的分数应当由
    /// **「判 wide 之后有多少条能被自动归档覆盖」**决定：全部覆盖 → 代价为 0 → 高分；
    /// 有子目录认不出 → 那几条必然要人点 → 低分。这个判据待落地（2026-11-26 定方向）。
    /// </para>
    /// </summary>
    public const int WideMinConfidence = Confidence.AutoArchive;

    /// <summary>app（主体）自动落盘门槛。判错会让整棵子树归错应用且数字静默出错。</summary>
    public const int AppMinConfidence = Confidence.AutoArchive;

    /// <summary>nonapp（杂项）自动落盘门槛。判错等于整块被藏起来。</summary>
    public const int NonAppMinConfidence = Confidence.AutoArchive;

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
        Action<int, int, int, long>? onRound = null,
        string? usersRoot = null)
    {
        ArgumentNullException.ThrowIfNull(store);

        var vol = volume.TrimEnd('\\', ':').ToUpperInvariant();
        var result = new Result { DryRun = dryRun };
        var clock = Stopwatch.StartNew();

        // 指纹库是静态的，整个收敛循环取一次就够。traits 只给 SeedInstallAreaRoots 用 ——
        // **自动落盘本身不看路径在哪**（安装区守卫已摘，将来作为加分项）。
        var map0 = AppMap.Load(store, vol);
        var traits = map0.Traits;

        // **先把安装区根固化成容器**（2026-11-15 用户定）。
        // 首扫时这些目录一条规则都没有，只能靠推导现算 wide；只要哪天 exe / 卸载项
        // 把它们判成 app，整棵子树就归错了 —— 而它们是 Program Files 这一级的东西，
        // 错一次就是一整块。固化之后就固定是「容器，子目录各自判」。
        // 幂等：已经有容器规则 / 用户手工设过主体的一律跳过。
        var seeded = SeedInstallAreaRoots(store, vol, map0, traits, dryRun);

        // **再把非当前用户的用户目录固化**（2026-12-05 用户定）。
        // 推导层已经有 `IsOtherUserHome`，但它只处理**进了待复核**的目录；低于 1 MB 门槛的
        // 用户目录根本不进待复核，于是它的子目录会被 `users\<user>\xxx` 这类指纹规则抢走 ——
        // 那类条目把 `<user>` 抹成任意用户名，别人的桌面 / 图库会被算成「当前用户的」。
        // 提前写成精确规则，整棵先封住，指纹就没机会了。
        // 返回（写入条数, 撤销条数）。dryRun 时两个数都只是「拟」，不写库。
        var (seededUsers, removedOtherUsers) = SeedOtherUserHomes(store, vol, usersRoot, dryRun);

        // removed 也要算进来：撤销旧规则同样会改归属，writes==0 时以前会漏掉这次 Reclassify
        // （换过登录用户后撤掉「其他用户目录」规则，快照归属要到下次扫描才变）。
        if (!dryRun && seeded + seededUsers + removedOtherUsers > 0)
        {
            var mapSeeded = AppMap.Load(store, vol);
            var rs = Reclassify.Run(store, snapshotId, mapSeeded, evidenceDir, syncPending: true, cache: cache);
            ErrorLog.Note("autoclassify",
                $"seeded {seeded} 个安装区根 + {seededUsers} 个其他用户目录，撤销 {removedOtherUsers} 条，" +
                $"重算后待复核 {rs.PendingCount} 条");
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
                if (IsEligible(row)) eligible.Add(row);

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
            $"elapsed={result.ElapsedMs}ms stop={result.StopReason}");

        return result;
    }

    /// <summary>
    /// 够不够格自动落盘。**纯函数**，CLI / 页面要用同一个判据时调这里，别各写一份。
    ///
    /// <para>
    /// 只看形态和分数，**不看路径在哪**（2026-11-26 用户定）。这里原来还有一道守卫：
    /// 「必须在 <c>traits.installAreas</c> 内才自动归档」，判定理由是范围外的「应用」
    /// 往往是系统组件或用户自己的东西，判错了没人会去翻。现在摘掉了 —— 安装区不该是
    /// 一票否决，将来作为**判据分数的加分项**处理（在安装区内 → 分数更高）。
    /// 加分项落地前，范围外的候选跟范围内一样按分数判。
    /// </para>
    /// </summary>
    public static bool IsEligible(PendingRow row)
    {
        return row.Form switch
        {
            "wide" => row.Confidence >= WideMinConfidence,

            // 名称有真冲突（快捷方式名与卸载项名互不包含）→ 主体可能选错，留给人工。
            // **类别是猜的不再拦**（2026-11-26 用户定）：类别错了人一眼就能看出来、改一下
            // 就行，为它把整条候选钉在待复核上不划算。
            "app" => row.Confidence >= AppMinConfidence && !row.NameReview,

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
    private static int SeedInstallAreaRoots(
        Store store, string vol, AppMap map, FingerprintTraits traits, bool dryRun = false)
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

        // `--dry-run` 说「只算不写」，那这里也不能写 —— 以前写了，于是 dry-run 之后规则表里
        // 多出几条，再跑一次就看不到「本来会写几条」。
        if (dryRun)
        {
            ErrorLog.Note("autoclassify", $"dry-run：拟固化 {writes.Count} 个安装区根（未写库）");
            return writes.Count;
        }

        store.ApplyAutoClassifiedRules(vol, writes);
        return writes.Count;
    }

    /// <summary>
    /// 这条规则是 <see cref="SeedOtherUserHomes"/> 写的 —— 靠它认领，不靠 `source='auto'`
    /// （规则表里 auto 的还有一堆自动归档的结论，删错了会把人家的判定抹掉）。
    /// </summary>
    private const string OtherUserHomeNote =
        "自动 · 非当前用户的用户目录，整棵归「其他或公共用户数据」";

    /// <summary>
    /// 把 `c:\users` 下**除当前用户以外**的每个目录提前写成规则，整棵归「其他或公共用户数据」。
    ///
    /// **为什么要有这一步（推导层的 `IsOtherUserHome` 不够）**：那一条只在待复核里跑，
    /// 而待复核有 1 MB 门槛。0 字节 / 几百 KB 的用户目录根本不进待复核 —— 它自己的子目录
    /// 会被 `users\&lt;user&gt;\desktop` / `pictures` / `videos` 这类指纹条目抢走。<c>&lt;user&gt;</c>
    /// 不是通配、是「任意用户名」，所以别人家的桌面会被算成「当前用户的桌面」。
    /// 精确规则在 <see cref="AppMap.Match"/> 里排在指纹之前，写进去就把整棵封住了。
    ///
    /// **换用户要能自愈**：规则是持久的，<c>IsOtherUserHome</c> 是当轮算的。所以这里同时做
    /// 反向清理 —— 当前用户那条如果是本函数写的（note 认领 + <c>source='auto'</c>），删掉；
    /// 用户手工改过的（source 变 manual）不碰。
    ///
    /// 三条跳过：用户自己已经定过的精确规则（不抢人的结论）、junction（`All Users` /
    /// `Default User` 指向别处，扫描器本来就不跟进，写规则只是多一行噪音）、
    /// 非系统盘（`users` 跟着系统盘走，指纹里首段也是 `sys`）。
    /// </summary>
    /// <param name="usersRootOverride">
    /// 只给离线调用传 `--users-root` 用（造几个假用户目录就能验这条路径，不必真建
    /// Windows 账户）。默认 null = 取当前用户目录的父级。
    /// </param>
    /// <returns>
    /// （写入条数, 撤销条数）。<c>dryRun=true</c> 时两个数都只是拟数：不删规则、不写规则 ——
    /// 以前撤销那一支没受 dryRun 保护，dry-run 会真把库里的自动规则删掉。
    /// </returns>
    private static (int Written, int Removed) SeedOtherUserHomes(
        Store store, string vol, string? usersRootOverride = null, bool dryRun = false)
    {
        // 拿不到当前用户名就不动 —— 分不清谁是「其他用户」，一动就会把当前用户自己封掉。
        var localUser = PathCanon.LocalUserName();
        if (localUser.Length == 0) return (0, 0);

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length == 0) return (0, 0);

        var sysVol = Path.GetPathRoot(profile)?.TrimEnd('\\', ':').ToUpperInvariant() ?? string.Empty;
        if (sysVol.Length == 0 || !string.Equals(sysVol, vol, StringComparison.OrdinalIgnoreCase))
            return (0, 0);

        var usersRoot = usersRootOverride is { Length: > 0 }
            ? usersRootOverride
            : Path.GetDirectoryName(profile.TrimEnd('\\'));
        if (string.IsNullOrEmpty(usersRoot) || !Directory.Exists(usersRoot)) return (0, 0);

        // 一次读全卷规则，按 key 建精确索引（不区分大小写：库里的 key 是小写，盘上给的是原样大小写）
        var exact = new Dictionary<string, AppMapRuleRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in store.ReadAppMapRules(vol))
            if (!rule.IsPattern) exact[rule.Key] = rule;

        var writes = new List<RuleWrite>();
        var removed = 0;

        // 枚举失败就整段跳过：`C:\Users` 读不了（权限 / 网络重定向 / 盘被拔了）不该把整轮
        // 自动归类带崩 —— 这一步是补盲，不是主流程。
        string[] dirs;
        try
        {
            dirs = Directory.GetDirectories(usersRoot);
        }
        catch (Exception ex)
        {
            ErrorLog.Note("autoclassify", $"users 层固化跳过：枚举 {usersRoot} 失败（{ex.GetType().Name}）");
            return (0, 0);
        }

        foreach (var dir in dirs)
        {
            var name = Path.GetFileName(dir);
            if (name.Length == 0) continue;

            var key = Normalize(dir);

            if (string.Equals(name, localUser, StringComparison.OrdinalIgnoreCase))
            {
                // 这台机器换过登录用户：之前按「其他用户」封住的那条要撤，否则他自己的目录也被封着。
                if (exact.TryGetValue(key, out var own)
                    && own.Source == "auto"
                    && string.Equals(own.Note, OtherUserHomeNote, StringComparison.Ordinal))
                {
                    // dry-run 只统计不写库 —— 以前这一支不受 dryRun 保护，dry-run 会真删规则。
                    if (dryRun)
                        removed++;
                    else
                        removed += store.DeleteAppMapRule(vol, key, false);
                }
                continue;
            }

            if (IsReparsePoint(dir)) continue;

            // 已经有精确规则就不动 —— 不管是谁写的、写的什么。这一层是「补盲」，不是「改判」。
            if (exact.ContainsKey(key)) continue;

            writes.Add(new RuleWrite(
                key, false, "app", Deriver.OtherUserApp, Deriver.DataVaultCategory,
                OtherUserHomeNote, dir, Confidence.OtherUserData));
        }

        if (dryRun)
        {
            if (writes.Count > 0 || removed > 0)
                ErrorLog.Note("autoclassify",
                    $"dry-run：拟写入 {writes.Count} 条其他用户目录、拟撤销 {removed} 条（未写库）");
            return (writes.Count, removed);
        }

        if (writes.Count > 0)
            store.ApplyAutoClassifiedRules(vol, writes);

        if (writes.Count > 0 || removed > 0)
            ErrorLog.Note("autoclassify",
                $"users 层固化：写入 {writes.Count} 条其他用户目录，撤销 {removed} 条（当前用户换人）");

        return (writes.Count, removed);
    }

    /// <summary>目录本身是不是 reparse point（junction / 符号链接）。读不到属性就当是 —— 宁可少写一条。</summary>
    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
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
