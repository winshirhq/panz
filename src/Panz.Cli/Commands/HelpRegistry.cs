using System.Text;

namespace Panz.Cli.Commands;

/// <summary>
/// CLI help 的唯一注册表（需求 2026-12-25-cli-help-and-skill-slim）。
///
/// 主 help（<c>panzcli --help</c>）、危险命令区、逐命令 / 逐子命令 help 都从这份元数据生成 ——
/// 加命令 / 加子命令 / 改选项时只改这里，并同步 <c>Program.Main</c> 的分发 switch
/// （测试会对照 switch 的命令清单与 <see cref="TopLevelKeys"/>，漏了会红）。
///
/// 约定：
///   · <c>Dangerous</c> 只标偏运维、破坏性更强的命令：<c>migrate</c> / <c>import-ndjson</c> /
///     <c>store prune</c> / <c>reclassify</c>（主 help 末尾单独一节，普通区不重复列）；
///     常规写操作（activate / deactivate / rules update / pending apply / export-ndjson /
///     review call --persist / model set 等）不进危险区，只在各自 help 写清会改什么。
///   · 每份 help 固定六段：用途 / 用法 / 参数 / 示例 / 退出码 / 限制（有子命令的多一段「子命令」）；
///     会输出 <c>--json</c> 的命令再可带一段「JSON 字段」（<see cref="HelpEntry.JsonFields"/>，位置在
///     「参数」之后、「示例」之前；没有 <c>JsonFields</c> 的条目输出与原来逐字一致）。
///   · <c>--help</c> / <c>-h</c> 是纯帮助：在任何逻辑之前打印到 stdout、退出码 0，
///     不联网、不加载 e_sqlite3.dll、不读 / 不建库、不写 --out、不建数据根、不跑许可 gate。
///   · <c>ConfirmLine</c>（仅四个 <c>Dangerous</c> 条目填写）只供危险命令确认门
///     <see cref="DangerConfirm"/> 用，**不进任何 help 输出**（主 help 与逐命令 --help 都不打印）。
/// </summary>
internal static class HelpRegistry
{
    internal sealed record HelpEntry(
        string Key,
        string Summary,
        string Usage,
        string[] Purpose,
        string[] Options,
        string[] Examples,
        string[] ExitCodes,
        string[] Limits,
        string[]? Subcommands = null,
        bool Dangerous = false,
        string? DangerLine = null,
        string? ConfirmLine = null,
        string[]? JsonFields = null);

    internal static readonly (string Name, string[] Commands)[] Categories =
    [
        ("判读", ["why"]),
        ("库", ["store", "export-ndjson", "view", "verify"]),
        ("推导", ["derive", "fingerprint"]),
        ("AI", ["review", "prompt", "model"]),
        ("激活与规则库", ["activate", "deactivate", "refresh", "status", "rules"]),
        ("查询", ["overview", "snapshots", "growth", "tree", "pending"]),
    ];

    /// <summary>危险命令区（主 help 末尾）。只这四个，别的写操作不进。</summary>
    internal static readonly string[] DangerousKeys =
    [
        "migrate",
        "import-ndjson",
        "store prune",
        "reclassify",
    ];

    private static readonly string[] GlobalOptions =
    [
        "--data-dir <dir>   全局：覆盖数据根（同环境变量 PANZ_DATA_DIR；必须绝对路径；默认 %LOCALAPPDATA%\\Winshir\\Panz）",
        "--out <file>       全局：把输出写到文件（会创建 / 覆盖该文件；--help 时不写）",
        "-h, --help         打印本命令帮助后退出 0（不联网、不加载 e_sqlite3.dll、不读库、不写文件）",
    ];

    // ---------------- 「JSON 字段」段（仅会输出 --json 的命令；单一来源，改输出字段必须同批改这里与测试） ----------------

    private static readonly string[] TreeRowFields =
    [
        "TreeRow（view.tree[] 与 tree 的 items / children 共用）：path,parent,alloc,link,selfAlloc,files,cloud,delta,childDirs,app,cat,denied,selfDenied。",
        "path 目录完整路径（家目录折叠 ~）；parent 父目录路径（顶层目录行 = 卷根如 C:\\；卷根节点自身为空串）。",
        "alloc 子树去重占用（含子树；父子不能相加）；link 子树里被去重掉的硬链接量（不在 alloc 内）。",
        "selfAlloc 本目录自身净占用（不含子目录）；files 子树文件数；cloud 子树云占位文件逻辑大小合计（字节；不占本地 alloc）。",
        "delta 同卷同权限链上一份快照的 alloc 差（没有上一份为 0；负值=变小）；childDirs 直接子目录数。",
        "app 归属主体（空串=未归属）；cat 归属类别（空串=未归属）；denied 子树内有被拒目录（向上传播）；selfDenied 本目录自己枚举被拒（不传播）。",
    ];

    private static readonly string[] WhyJsonFields =
    [
        "顶层 items[]，每项对应一个输入路径。",
        "无效 / 非法路径项只有：path / volume / valid:false / error（volume 为空串或盘符；error 给原因）。",
        "正常项：path 规范化后的路径（家目录折叠 ~）；volume 盘符（单字母）；valid:true；snapshot{id,startedAt}|null（该卷最新 done 快照，无则 null）。",
        "dir{found,alloc,selfAlloc,files,delta,denied,selfDenied,form,app,category}：目录客观数据与生效归属。",
        "found 是否在该快照里（found:false = 快照里没有这条路径，不是 0：数值为 0、字段为空）；alloc 去重占用（含子树）；selfAlloc 自身净占用；files 文件数；delta 相对同链上一份变化（无基线为 null，负值=变小）。",
        "denied 子树有被拒目录；selfDenied 自己枚举被拒；form 归属形态（app_cat / wide / nonapp / none / scatter）；app 主体（空为 null）；category 类别（空串）。",
        "pending{present,form,app,category,note,reason}：待复核条目（待复核表自己的列，不是生效归属）。",
        "present 是否在待复核表；form / app / category / note 是待复核的结论 / 建议列；reason 是待复核原因（如「未归入任何主体」）；note 是建议 / 备注列（候选建议文案可能带 [conf N · 规则]，置信度 / 规则提示在这里、不在 reason）。",
        "rules{exact[],pattern[]}：命中的规则（exact 精确、pattern 通配）；元素 {key,form,app,category,note,source}：key 规则键 / 路径模式、form/app/category/note 规则结论、source 规则来源。",
        "fingerprint{hit,key,form,app,category,score,note,source,entries}：指纹库匹配。hit 是否命中；key 条目 key；form/app/category 命中结论；score 分数；note 备注；source 指纹库来源；entries 条目总数；加载失败时多 error（其余为空 / 默认）。",
        "exe?{scanned,seen,read,truncated,dominantProduct,groups[]{name,company,product,version,files,bytes},error}：仅 --exe 时出现（会碰盘扫该目录一层 exe 版本资源）。",
        "scanned 是否实际扫描；seen 见到的 exe 数；read 读出版本资源的 exe 数；truncated 是否截断；dominantProduct 主导产品名（可能为 null）；groups[] 按产品 / 公司分组（name 组名、company 公司、product 产品、version 版本、files 文件数、bytes 总字节）；error 失败原因或 null。",
        "缺失值：-1 / null = 没采到（不是 0）；found:false = 不在快照里。错误（没有库）走 stderr 文本 + exit 2，不输出 JSON。",
    ];

    private static readonly string[] ViewJsonFields =
    [
        "顶层：root 卷根；totalAlloc 整卷目录树去重占用（字节，= overview.volume.tree）；totalFiles 整卷文件数；apps[]、buckets[]、cats[]、tree[]。",
        "apps[]{app,cat,alloc,selfAlloc,ownLink,ownFiles,ownCloud,ownDelta,roots[]{path,alloc,files}}：按主体（应用）+ 类别分组。app 主体名；cat 类别；alloc 该组占用（去重，含子树）；selfAlloc 该组自身净占用（不含子目录）；ownLink 自身硬链接去重量；ownFiles 自身文件数；ownCloud 自身云占位文件逻辑大小（字节）；ownDelta 该组自身变化（负值=变小）：只合计本快照里仍归该组的目录相对同链上一份的差，本快照已不存在（已删除 / 已移出该组）的目录不计入——不是该组 alloc 较上一份的差；问某主体总占用较上一份变了多少要拿两份快照的 alloc 相减（view --snapshot <id> 对比），或按目录用 growth --from <旧id> --to <新id>；roots[] 该组覆盖的应用根目录（path 路径、alloc 占用、files 文件数）。",
        "buckets[]{kind,app,cat,alloc,selfAlloc,ownFiles,ownDelta}：未归到具体应用的桶行。kind：0 未归类 / 1 容器（wide）/ 2 杂项（nonapp）/ 3 零散（scatter）；app、cat 为对应值（可能为空串）；其余字段口径同 apps（ownDelta 只合计本快照仍在桶里的目录，不含已消失目录）。",
        "cats[]{cat,selfAlloc,ownLink,ownFiles,ownCloud,ownDelta}：按类别汇总。cat 类别；selfAlloc 自身净占用；ownLink 自身硬链接去重量；ownFiles 自身文件数；ownCloud 自身云占位逻辑大小（字节）；ownDelta 该类别自身变化（负值=变小），口径同 apps.ownDelta：只合计本快照仍归该类别的目录，不含已消失 / 已移出目录，不是类别总占用较上一份的差。",
        "tree[]：只含卷根直接子目录（depth=1、不限条数、按 alloc 倒序、同 alloc 按 path 升序），每项为下面的 TreeRow。",
        .. TreeRowFields,
        "对账恒等式：Σapps.alloc + Σbuckets.alloc == totalAlloc；Σcats.selfAlloc + Σbuckets.selfAlloc == totalAlloc。",
        "缺失值：-1 = 没采到（不是 0）。",
        "错误 JSON（--json 走 stdout）：SNAPSHOT_NOT_FOUND = {\"error\":\"SNAPSHOT_NOT_FOUND\",\"message\":\"…\"}（exit 2，快照不存在 / 非 done）；TRIAL_LIMIT = {\"error\":\"TRIAL_LIMIT\",\"message\":\"…\",\"latest\":<全库最新快照 id>}（exit 3，试用档请求旧快照）。其余错误（没有库 / 没有 done 快照）走 stderr 文本 + exit 2。",
    ];

    private static readonly string[] TreeJsonFields =
    [
        "顶层模式（不带路径）：snapshot{id,root,startedAt,stamp,mode,engine} 快照头（id 快照 id；root 卷根；startedAt 扫描开始时间 UTC ISO；stamp 本地时间戳 yyyy-MM-dd_HHmm；mode 扫描权限 / 模式；engine 扫描引擎标识）；limit 每层上限（默认 20，不设上限）；total 卷根直接子目录总数；shown 实际返回条数；truncated 是否截断；items[] 为 TreeRow（只含卷根直接子目录，depth=1）。",
        "路径模式（带 <路径>）：snapshot{}、limit、items[] 每项 {path,found:true,alloc,selfAlloc,files,childDirs,totalChildren,shown,truncated,children[TreeRow]} 或 {path,found:false,error}。",
        "alloc / selfAlloc / files 是该路径目录的统计；childDirs 直接子目录总数、totalChildren 同上、shown 本次返回的 children 条数、truncated 是否还有更多；found:false = 不在该快照 / 跨卷 / 路径无效（不是 0），error 给原因。一次只展开一层，不递归。",
        .. TreeRowFields,
        "错误 JSON（--json 走 stdout）：SNAPSHOT_NOT_FOUND = {\"error\":\"SNAPSHOT_NOT_FOUND\",\"message\":\"…\"}（exit 2，快照不存在 / 非 done）；TRIAL_LIMIT = {\"error\":\"TRIAL_LIMIT\",\"message\":\"…\",\"latest\":<全库最新快照 id>}（exit 3，试用档请求旧快照）。缺 --snapshot 走 stderr usage + exit 1；没有库走 stderr 文本 + exit 2。",
    ];

    private static readonly string[] OverviewJsonFields =
    [
        "顶层 {snapshot,volume,cards,closureOk}。",
        "snapshot{id,root,startedAt,stamp,mode,engine}：快照头。id 快照 id；root 卷根（如 C:\\）；startedAt 扫描开始时间（UTC ISO）；stamp 本地时间戳 yyyy-MM-dd_HHmm；mode 扫描权限 / 模式；engine 扫描引擎标识。",
        "volume{total,used,avail,reserved,storageReserve,metaBytes,hidden,tree,linkTotal,files,dirs,scanSec,cluster}：卷容量账（容量 / 占用类字段单位字节；files 文件数、dirs 目录数、scanSec 扫描秒数、cluster 簇大小字节；-1 = 没采到，不是 0）。",
        "total 总容量；used 已用；avail 可用（已扣预留，别再减）；reserved 卷保留（NTFS 满盘预留 + Windows 保留存储）；storageReserve 其中 Windows 保留存储部分；metaBytes NTFS 元数据占用（$MFT 等 + 目录索引块）。",
        "hidden 隐藏 / 未归户占用（hidden = used − tree − max(reserved,0) − max(metaBytes,0)）；tree 目录树去重合计（= view.totalAlloc）；linkTotal 硬链接合计；files 文件总数；dirs 目录数；scanSec 扫描耗时（秒）；cluster 簇大小（字节）。",
        "cards{tree,reserved,hidden,meta}：概览四张卡（目录树 / 预留存储 / 隐藏 / 元数据）的数值，对应 volume 的 tree / reserved / hidden / metaBytes。",
        "closureOk：四段闭合校验，true / false / null。hidden、reserved、metaBytes 都已知（>=0）时按 used == tree + (reserved>0?reserved:0) + hidden + (metaBytes>0?metaBytes:0) 判定；任一未知为 null。",
        "错误 JSON（仅 --json 走 stdout）：TRIAL_LIMIT = {\"error\":\"TRIAL_LIMIT\",\"message\":\"…\",\"latest\":<全库最新快照 id>}（exit 3，试用档显式指定旧快照时；用 latest 改查最新）。",
        "其余错误（--snapshot 与 --vol 同用 / 无效盘符 / 没有库 / 没有 done 快照 / 快照不存在或非 done）走 stderr 文本 + exit 2，不输出 JSON。",
    ];

    private static readonly string[] SnapshotsJsonFields =
    [
        "trial 是否处于试用档（未激活 / 已过期）；limit 生效条数上限（试用档 1，已激活按请求 --limit，默认 20、上限 100）；total 符合 --vol 过滤的 done 快照总数（不给 --vol 即全库）；truncated 是否还有没显示的（total 大于已显示条数）。",
        "volumes[]{root,latestId,startedAt,mode,count}：每卷最新一份（不受 --limit 影响）。root 卷根；latestId 该卷最新 done 快照 id；startedAt 该最新快照开始时间（UTC ISO）；mode 该快照模式；count 该卷 done 快照数。",
        "items[]{id,root,startedAt,mode,engine,alloc,delta}：快照列表（按 id 倒序）。id 快照 id；root 卷根；startedAt 开始时间（UTC ISO）；mode 模式；engine 引擎；alloc 该快照卷根去重占用（字节）；delta 相对同卷同权限链上一份的变化（没有上一份为 null；负值=变小）。",
        "缺失值：-1 = 没采到（不是 0）；null = 没有可比基线。错误（参数或数据错误，含没有库）走 stderr 文本 + exit 2，不输出 JSON。",
    ];

    private static readonly string[] GrowthJsonFields =
    [
        "相邻模式（不传 --from / --to / --days）：trial 是否试用档；snapshot 当前快照 id；previous 同卷同权限链上一份快照 id；limit 生效上限（试用档 3，否则按 --limit，默认 20、上限 100）；truncated 是否截断。",
        "items[]{path,delta,alloc,files}：只列正增长目录。path 目录路径（家目录折叠 ~）；delta 增长量（字节）；alloc 当前占用；files 当前文件数。",
        "区间模式（--from <id> --to <id> 或 --days N [--to <id>]）：trial；from 基线快照 id；to 目标快照 id；days 只在 --days 时是请求天数，否则为 null；limit 生效上限（试用档 3，否则默认 20、上限 100）；truncated；items[]{path,delta,alloc,allocFrom,files}。",
        "path / files 同上；allocFrom 基线占用、alloc 目标占用、delta = alloc − allocFrom（字节）；同样只列正增长。",
        "父子目录平铺，不能相加；试用档 trial:true 且只给 top 3。缺失值：-1 = 没采到（不是 0）；null 见 days。",
        "错误（参数冲突 / 快照不存在或非 done / 不可比 / 没有可比上一份 / 没有库）走 stderr 文本 + exit 2，不输出 JSON。",
    ];

    private static readonly string[] PendingJsonFields =
    [
        "已激活：trial:false、total、matched、limit、truncated、categories[]、items[]{path,alloc,files,form,app,cat,note,reason}。",
        "total 全部待复核条数；matched 经 --cat / --app / --min-size 筛选后的条数；limit 生效上限（默认 20、上限 100）；truncated 是否截断；categories 合法类别清单（pending apply 的 form=app 要求 cat 在其中）。",
        "items 按 alloc 倒序、同占用按路径升序：path 路径（家目录折叠 ~）、alloc 去重占用、files 文件数、form / app / cat / note 为待复核结论 / 建议列（note 可能带 [conf N · 规则] 候选提示）、reason 为待复核原因（如「未归入任何主体」）。",
        "试用档（未激活 / 已过期）：trial:true、total、truncated（total>0 时 truncated:true），不给 items / categories。",
        "缺失值 / 空串 = 未填，不是 0。错误（参数或数据错误，含没有库）走 stderr 文本 + exit 2，不输出 JSON。",
    ];

    private static readonly string[] StatusJsonFields =
    [
        "version：panzcli 版本。",
        "license：null（未激活或本地许可无效）或 {code,expiresAt,activatedAt,expired}。code 激活码（取自验签通过的许可 payload）；expiresAt 到期日 YYYY-MM-DD；activatedAt 激活时间 Unix 秒；expired 是否已过期（到期判定 today > expiresAt，到期日当天仍有效）。",
        "trial：是否处于试用档（未激活 / 本地许可无效 / 已过期均为 true）。",
        "rules{source,v,pkg}：source 规则库来源（builtin / external）；v 规则库版本号；pkg 规则包标识。",
    ];

    private static readonly string[] RulesStatusJsonFields =
    [
        "source 规则库来源（builtin / external）；v 规则库版本号；pkg 规则包标识；dir 规则目录（默认 <数据根>\\rules）。",
        "files[]{name,exists,bytes}：规则文件清单。name 文件名（fingerprints.json）；exists 文件是否存在；bytes 文件字节数（不存在为 0）。",
        "错误（参数 / 用法错误）走 stderr 文本 + exit 2，不输出 JSON。",
    ];

    private static readonly string[] RefreshJsonFields =
    [
        "成功（exit 0）：单行 {\"code\":\"…\",\"expiresAt\":\"YYYY-MM-DD\",\"activatedAt\":N,\"expired\":false}，与 status --json 的 license 对象同构（字段、顺序一致，同一个拼法）。",
        "code 激活码（规范化展示码，取自验签通过的许可 payload）；expiresAt 到期日 YYYY-MM-DD（服务端最新值，已写回本地 LICENSE）；activatedAt 激活 / 登记时间 Unix 秒；expired 是否已过期（today > expiresAt，北京时间；到期日当天仍有效）。",
        "过期也按成功输出（服务端对过期码也回 200，只读不改库）：expiresAt 照服务端值写回，expired:true。",
        "失败（exit 1）不输出 JSON：失败原因走 stderr 一行（--json 下同样只打 stderr）；失效类错误码（LICENSE_INVALID / LICENSE_DEVICE_MISMATCH / LICENSE_DEACTIVATED / LICENSE_NOT_ACTIVATED）会清本地许可（--json / --out 下静默清），文本模式的清除提示也是 stderr。",
    ];

    private static readonly string[] RulesUpdateJsonFields =
    [
        "成功（exit 0）：{\"ok\":true,\"pkg\":\"…\",\"v\":N,\"installed\":[\"…\"],\"reminder\":\"请运行 panzcli reclassify --all\"}。pkg 规则包标识；v 规则库版本号；installed 本次写入的规则文件名；reminder 固定提示（不自动重建）。",
        "失败（exit 1）：{\"ok\":false,\"code\":\"…\",\"error\":\"…\"}。code 错误码（LICENSE_INVALID / LICENSE_EXPIRED / DEVICE_ID / CLIENT_VERSION / CLIENT_TOO_OLD / BAD_MANIFEST / INSTALL_FAILED / 网络错误码等）；error 失败原因文本。",
        "--json 下失败也输出 stdout JSON（不写 stderr 的失败行）；失效类错误码会清本地许可（--json / --out 下静默）。",
    ];

    private static readonly string[] PendingApplyJsonFields =
    [
        "成功（exit 0）：{\"ok\":true,\"dryRun\":false,\"mode\":\"conclusion\",\"applied\":N,\"items\":[{path,form,app,cat,note,ok}]}。",
        "dryRun 是否只校验不写库；mode 写入模式：conclusion（默认，只写待复核表 form/app/cat/note 四列）/ rule（--save-rule，写 source=manual 规则并移出待复核）；applied 写入（或 --dry-run 校验通过）条数。",
        "items[] 每项：path 路径；form 形态（app / wide / nonapp）；app / cat（非 app 形态为空串）；note 备注；ok:true。",
        "失败（exit 2）：{\"ok\":false,\"errors\":[{index,path,code,message}]}。index 输入数组下标；path 路径；code 错误码（BAD_INPUT / BAD_PATH / BAD_FORM / BAD_CATEGORY / DUPLICATE / NOT_PENDING / NO_SNAPSHOT / NOT_FOUND）；message 原因。整批校验，任一条不过整批不写。",
        "许可 gate（未激活 / 已过期）：stderr 文本 + exit 3，不输出 JSON、不读输入、不建库。",
    ];

    private static readonly Dictionary<string, HelpEntry> Entries = Build();

    internal static IReadOnlyList<string> TopLevelKeys { get; } =
        Categories.SelectMany(static c => c.Commands).Concat(DangerousKeys)
            .Where(static k => !k.Contains(' '))
            .Distinct(StringComparer.Ordinal).ToArray();

    internal static IReadOnlyList<string> AllKeys { get; } = Entries.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();

    internal static HelpEntry Get(string key) => Entries[key];

    private static Dictionary<string, HelpEntry> Build()
    {
        var list = new List<HelpEntry>
        {
            // ---------------- 判读 ----------------
            new(
                "why",
                "一个目录为什么被判成这样（占用 / 归属 / 待复核理由 / 命中的规则 / 指纹）",
                "panzcli why <path>... [--db <panz.db>] [--json] [--exe] [--kids N]",
                ["读库里最新 done 快照的目录、待复核、规则与指纹，解释一个或多个路径的最终结论；不重跑推导、不扫描磁盘、不写库。",
                 "--exe 是唯一会碰盘的动作：额外扫本层 exe 版本资源，回答「exe 到底有没有读到」。默认关。"],
                ["--db <panz.db>     库路径（默认 <数据根>\\panz.db；文件不存在报错 exit 2，不建库）",
                 "--json             单行 JSON：{\"items\":[…]}; 每项 path/volume/valid/snapshot/dir/pending/rules/fingerprint（--exe 多 exe）",
                 "--exe              额外扫本层 exe 版本资源（只读磁盘；云同步目录按口径不扫）",
                 "--kids <N>         列几个子目录（默认 5，0 = 不列；只影响文本输出）",
                 "<path>...          必填一个或多个；只认盘符路径（~ 按当前用户主目录展开；/ 也接受；非盘符项 --json 里 valid:false）"],
                ["panzcli why \"C:/Program Files/Git\"",
                 "panzcli why \"C:/Users/me/AppData/Local\" --json",
                 "panzcli why \"D:/Games\" --exe --kids 10"],
                ["0  成功（含路径未命中 / 无归属）",
                 "1  缺 <path> 参数（文本 usage）",
                 "2  没有库（--db 指向的文件不存在）或数据错误"],
                ["只读、不写库、不联网；不要求激活（未激活 / 已过期也全量）。",
                 "默认看该卷最新一份 done 快照；路径不在最新快照里会如实说明。"],
                JsonFields: WhyJsonFields),

            // ---------------- 库 ----------------
            new(
                "store",
                "存储层工具：库自检 / TSV 导出 / 裁剪（dump* 需有效激活；prune 为危险命令）",
                "panzcli store <self-test|dump|dump-attribution|dump-pending|prune> [--db <panz.db>] ...",
                ["存储层命令集合。self-test 用内存库跑读写闭环自检；dump* 导出 TSV（只读库，但需有效激活）；",
                 "prune 裁掉旧快照并清孤儿概述（会删数据，属危险命令）。子命令的完整参数看各自 --help。"],
                ["--db <panz.db>     库路径（dump / dump-attribution / dump-pending / prune 用；除 prune 外缺省按各子命令）",
                 "--keep <n>         prune：保留最新多少份 done 快照（必填正整数）",
                 "--vacuum           prune：删完后 VACUUM 回收空闲页"],
                ["panzcli store self-test",
                 "panzcli store dump --db panz.db",
                 "panzcli store prune --db panz.db --keep 30 --vacuum"],
                ["0  成功",
                 "1  用法错 / 缺参数 / 自检失败",
                 "2  参数或数据错误",
                 "3  未激活 / 已过期（dump / dump-attribution / dump-pending 的许可 gate）"],
                ["self-test 不读库、不要求激活；dump* 只读库但需有效激活（未激活 / 已过期 exit 3，不建库也不写输出文件）；",
                 "prune 会写库并删概述文件、不进许可 gate —— 危险命令，轻易不要使用，除非用户明确要求。"],
                Subcommands:
                [
                    "self-test          内存库读写闭环自检（不读磁盘库）",
                    "dump               导出 dir_metrics 联表 dirs 的 TSV（需有效激活）",
                    "dump-attribution   导出 dir_attribution 联表 dirs 的 TSV（需有效激活）",
                    "dump-pending       导出 pending_items 的 TSV（需有效激活）",
                    "prune              ⚠ 危险：裁到最新 N 份 done 快照（删行 + 清孤儿概述）",
                ]),

            new(
                "store self-test",
                "用内存库跑一遍完整读写闭环自检",
                "panzcli store self-test",
                ["在内存 SQLite 上跑建快照 → 写目录 / 指标 / 归属 → 结束 → 增量读回 → 恒等式与终态单向迁移校验；",
                 "不读也不写磁盘库，任何库文件都不动。"],
                [],
                ["panzcli store self-test"],
                ["0  全部通过（输出 RESULT: STORE_SELFTEST_OK）", "1  有失败项"],
                ["只用内存库，不读库、不写文件、不联网；不要求激活；不进许可 gate。"]),

            new(
                "store dump",
                "导出 dir_metrics 联表 dirs 的 TSV（需有效激活）",
                "panzcli store dump --db <panz.db> [--out <file>]",
                ["把库里 dir_metrics 联表 dirs 导出成 TSV（路径 / size / alloc / files / cloud / denied / link），供对账和排查。",
                 "只读库，但需要有效激活（许可 gate 在打开库 / 创建 --out 之前）。"],
                ["--db <panz.db>     必填，库路径（打不开会报错；许可 gate 不过时不打开、不建库）"],
                ["panzcli store dump --db panz.db",
                 "panzcli store dump --db panz.db --out dump.tsv"],
                ["0  成功", "1  缺 --db 参数", "2  参数或数据错误", "3  未激活 / 已过期（不建库、不建 --out 文件）"],
                ["只读库；需有效激活（未激活 / 已过期 exit 3）；不联网；--out 会创建文件。"]),

            new(
                "store dump-attribution",
                "导出 dir_attribution 联表 dirs 的 TSV（需有效激活）",
                "panzcli store dump-attribution --db <panz.db> [--out <file>]",
                ["把库里 dir_attribution 联表 dirs 导出成 TSV，验证归属写库与规则重建效果。只读库，但需要有效激活。"],
                ["--db <panz.db>     必填，库路径"],
                ["panzcli store dump-attribution --db panz.db",
                 "panzcli store dump-attribution --db panz.db --out attribution.tsv"],
                ["0  成功", "1  缺 --db 参数", "2  参数或数据错误", "3  未激活 / 已过期"],
                ["只读库；需有效激活（未激活 / 已过期 exit 3）；不联网。"]),

            new(
                "store dump-pending",
                "导出 pending_items 的 TSV（需有效激活）",
                "panzcli store dump-pending --db <panz.db> [--out <file>]",
                ["把库里 pending_items（待复核）导出成 TSV，验证 derive 候选与写回。只读库，但需要有效激活。"],
                ["--db <panz.db>     必填，库路径"],
                ["panzcli store dump-pending --db panz.db",
                 "panzcli store dump-pending --db panz.db --out pending.tsv"],
                ["0  成功", "1  缺 --db 参数", "2  参数或数据错误", "3  未激活 / 已过期"],
                ["只读库；需有效激活（未激活 / 已过期 exit 3）；不联网。"]),

            new(
                "store prune",
                "裁库到只剩最新 N 份 done 快照（删行 + 清孤儿概述；不可恢复）",
                "panzcli store prune --db <panz.db> --keep <n> [--vacuum]",
                ["把库里的 done 快照裁到只剩最新 N 份：删旧快照行、清对应孤儿概述文件；--vacuum 顺带回收空闲页。",
                 "只保留最新 N 份（按 id）；结论与归属历史随之删除，不可恢复。**会改库、删数据，轻易不要使用，除非用户明确要求。**"],
                ["--db <panz.db>     必填，库路径",
                 "--keep <n>         必填，保留最新多少份 done 快照（正整数）",
                 "--vacuum           可选：删完后 VACUUM 回收空闲页"],
                ["panzcli store prune --db panz.db --keep 30",
                 "panzcli store prune --db panz.db --keep 30 --vacuum"],
                ["0  成功", "1  缺参数 / 参数非法（usage）"],
                ["写库并删概述文件（不可恢复）；不要求激活、不进许可 gate、不联网。",
                 "⚠ 危险命令：除非用户明确要求，否则不要执行。"],
                Dangerous: true,
                DangerLine: "裁库到只剩最新 N 份 done 快照（删快照行 + 清孤儿概述；不可恢复）",
                ConfirmLine: "此操作会导致库里较早的 done 快照及对应孤儿概述文件被永久删除、数据丢失且不可恢复，请确认是否执行？确认执行请在命令后加 -y。"),

            new(
                "export-ndjson",
                "把快照原 ndjson 行导出到 stdout（需有效激活）",
                "panzcli export-ndjson --db <panz.db> [--snapshot <id>] [--out <file>]",
                ["按原样（LF 行尾）导出库里快照的 raw_json 行；不给 --snapshot 导出全部，给了只导出指定 id。",
                 "只读库，但需有效激活（许可 gate）。"],
                ["--db <panz.db>     必填，库路径",
                 "--snapshot <id>    可选：只导出这一份快照"],
                ["panzcli export-ndjson --db panz.db",
                 "panzcli export-ndjson --db panz.db --snapshot 12 --out snapshots.ndjson"],
                ["0  成功", "1  缺 --db 参数", "2  参数或数据错误", "3  未激活 / 已过期"],
                ["只读库；写 stdout 或 --out 文件；需有效激活；不联网；不是危险命令（常规导出）。"]),

            new(
                "view",
                "三视图聚合（按主体 / 按类别）+ 对账恒等式",
                "panzcli view [--db <panz.db>] [--snapshot <id>] [--json]",
                ["读一份 done 快照，输出按主体 / 按类别的聚合与三条对账恒等式（文本模式 DIFF 退出码 1）；",
                 "--json 输出给前端那份 ViewBuilder JSON（tree[] 只给卷根直接子目录，更深一层层用 tree）。缺省最新 done 快照；不写库。"],
                ["--db <panz.db>     库路径（默认 <数据根>\\panz.db；文件不存在报错 exit 2，不建库）",
                 "--snapshot <id>    可选：指定快照（默认全库最新一份 done；非法 / 不存在 / 非 done → SNAPSHOT_NOT_FOUND exit 2）",
                 "--json             输出单行 JSON（前端同款；不含文本恒等式）"],
                ["panzcli view",
                 "panzcli view --json --db panz.db",
                 "panzcli view --snapshot 142 --db panz.db"],
                ["0  成功（文本模式三条恒等式全 OK）",
                 "1  文本模式恒等式 DIFF",
                 "2  没有库 / 没有 done 快照 / SNAPSHOT_NOT_FOUND",
                 "3  试用档（未激活 / 已过期）显式指定旧快照（TRIAL_LIMIT）"],
                ["只读、不联网；不要求激活，但试用档（未激活 / 已过期）只许全库最新一份 done 快照，显式旧 id → exit 3。"],
                JsonFields: ViewJsonFields),

            new(
                "verify",
                "对账复算（卷级四段 / 主体合计 / 类别合计三条等式）",
                "panzcli verify --db <panz.db> [--snapshot <id> | --all]",
                ["复算指定 / 最新 / 全部 done 快照的三条等式：E1 卷级四段、E2 主体合计、E3 类别合计。",
                 "缺 totals 的 SKIP 不算失败（数据不全）；任何一条 DIFF 退出码 1。只读、不写库。"],
                ["--db <panz.db>     必填，库路径",
                 "--snapshot <id>    可选：只验这一份",
                 "--all              可选：验全部 done 快照（与 --snapshot 互斥使用；都没给 = 最新一份）"],
                ["panzcli verify --db panz.db",
                 "panzcli verify --db panz.db --snapshot 142",
                 "panzcli verify --db panz.db --all"],
                ["0  全部 OK 或 SKIP", "1  有 DIFF / 缺 --db / 没有 done 快照", "2  参数错误 / 快照不存在或不是 done"],
                ["只读、不写库、不联网；不要求激活（无试用档限幅）。"]),

            // ---------------- 推导 ----------------
            new(
                "derive",
                "跑一遍待复核的确定性推导，打印候选（不落库）",
                "panzcli derive --pending <pending.json> [--appmap <json>] [--evidence <dir>] [--tree-from <db>] [--prewarm <json>]",
                ["离线跑规则推导：读 pending 输入、可选 appmap / 证据索引 / 目录树，打印 candidates / blocked / skipped（TSV + 摘要）。",
                 "只打印、不写库、不修改输入文件；不扫描磁盘（除读取给定 JSON / 证据目录）。"],
                ["--pending <pending.json>  必填：待复核输入 JSON",
                 "--appmap <json>           可选：已有 appmap 应用名表（判同族）",
                 "--evidence <dir>          可选：证据索引目录（卸载项 / AppX / 快捷方式）",
                 "--tree-from <db>          可选：从该库读目录树（P1 判子目录参与推导）",
                 "--prewarm <json>          可选：先拿另一份 pending 预热缓存（对照实验）"],
                ["panzcli derive --pending pending.json",
                 "panzcli derive --pending pending.json --tree-from panz.db",
                 "panzcli derive --pending pending.json --evidence evidence --appmap appmap.json"],
                ["0  成功", "1  缺 --pending 参数（usage）", "非 0 输入文件读取或解析失败"],
                ["只读、不写库、不联网；不要求激活；不扫描磁盘（除读取输入 / 证据文件）。"]),

            new(
                "fingerprint",
                "指纹库只读工具：统计 / 查一条路径 / 自检 / 覆盖率",
                "panzcli fingerprint <dump|lookup <path>|check|coverage> [--file <fingerprints.json>] [--db <panz.db>] [--vol <C>]",
                ["用出厂路径指纹库匹配路径（不接入归属、不写库、不联网）。不传 --file 时优先读 <数据根>\\rules\\fingerprints.json，",
                 "坏了回落内置；传 --file 才按显式文件加载（坏了报错）。子命令用法看各自 --help。"],
                ["--file <fingerprints.json>  显式指纹库文件（默认：数据根 rules 覆盖优先，回落内置）",
                 "--db <panz.db>             coverage 用：库路径（默认 <数据根>\\panz.db）",
                 "--vol <C>                  coverage 用：卷字母（默认 C）"],
                ["panzcli fingerprint dump",
                 "panzcli fingerprint lookup \"C:/Users/me/AppData/Local\"",
                 "panzcli fingerprint coverage --db panz.db --vol C"],
                ["0  成功", "1  未知子命令 / 缺 lookup 路径 / 加载失败 / 自检失败 / coverage 库不存在"],
                ["只读、不联网、不写库；不要求激活。"],
                Subcommands:
                [
                    "dump       指纹库统计（条目 / 通配桶 / traits / 形态分布）",
                    "lookup     查一条路径的规范化结果与命中条目",
                    "check      自检（幂等 / 首段白名单 / 作用域 / 桶上限 / 冒烟查询）",
                    "coverage   覆盖率（该卷规则与快照目录命中多少）",
                ]),

            new(
                "fingerprint dump",
                "指纹库统计（条目数 / 通配桶分布 / 按形态）",
                "panzcli fingerprint dump [--file <fingerprints.json>]",
                ["打印当前加载指纹库的来源、条目数、通配桶大小、traits 数量与按形态分布。只读、不改文件、不读库。"],
                ["--file <fingerprints.json>  显式指纹库文件（默认数据根覆盖优先，回落内置）"],
                ["panzcli fingerprint dump",
                 "panzcli fingerprint dump --file rules/fingerprints.json"],
                ["0  成功", "1  指纹库加载失败"],
                ["只读；不联网；不要求激活。"]),

            new(
                "fingerprint lookup",
                "查一条路径的规范化结果与指纹命中",
                "panzcli fingerprint lookup <path> [--file <fingerprints.json>]",
                ["把一个路径规范化（canonical / volume）并查出厂指纹库，打印命中条目（或未命中）；只读、不写库。"],
                ["<path>                      必填：要查的路径（含空格可整段加引号；多段会粘起来）",
                 "--file <fingerprints.json>  显式指纹库文件"],
                ["panzcli fingerprint lookup \"C:/Users/me/AppData/Local\"",
                 "panzcli fingerprint lookup \"C:/ProgramData/Intel Package Cache {1ceac85d-2f4b-4c39-9a2d-0736f0a4f0c1}\""],
                ["0  查询完成（命中或未命中都是成功）", "1  缺路径参数 / 指纹库加载失败"],
                ["只读；不联网；不要求激活。"]),

            new(
                "fingerprint check",
                "指纹库自检（幂等 / 白名单 / 作用域 / 桶上限 / 冒烟查询）",
                "panzcli fingerprint check [--file <fingerprints.json>]",
                ["对当前加载的指纹库做自检：规范化幂等、首段白名单、作用域一致、桶大小上限与冒烟查询。", "失败逐条列出并 exit 1。"],
                ["--file <fingerprints.json>  显式指纹库文件"],
                ["panzcli fingerprint check"],
                ["0  自检通过", "1  有失败项 / 指纹库加载失败"],
                ["只读；不联网；不要求激活。"]),

            new(
                "fingerprint coverage",
                "指纹库覆盖率（规则 / 快照目录命中多少）",
                "panzcli fingerprint coverage [--file <fingerprints.json>] [--db <panz.db>] [--vol <C>]",
                ["读库该卷的 appmap 规则与最新 done 快照目录，统计指纹命中比例与按形态分布；只读库，库不存在 exit 1。"],
                ["--db <panz.db>              库路径（默认 <数据根>\\panz.db）",
                 "--vol <C>                   卷字母（默认 C）",
                 "--file <fingerprints.json>  显式指纹库文件"],
                ["panzcli fingerprint coverage --db panz.db --vol C"],
                ["0  成功", "1  库不存在 / 指纹库加载失败"],
                ["只读库（不写库、不建库）、不联网；不要求激活。"]),

            // ---------------- AI ----------------
            new(
                "review",
                "AI 复核取证工具：工具定义 / 回放一次取证 / 工具层自检 / 端到端直连模型",
                "panzcli review <spec|call|selftest|llm> [选项]",
                ["AI 复核（取证）相关的开发 / 验证命令。spec 打工具定义、call 回放调用（可 --persist 落库）、",
                 "selftest 跑工具层自检、llm 端到端直连模型。写库与联网看子命令；子命令参数见各自 --help。"],
                ["--pending <path>    call / llm：待复核目录路径",
                 "--calls <json>      call：调用 JSON 数组",
                 "--calls-file <file> call：从文件读调用 JSON",
                 "--persist           call：把审计写入 review_calls（写库）",
                 "--db <panz.db>      库路径（默认 <数据根>\\panz.db）",
                 "--file <model.json> llm：自定义档模型配置（默认 %USERPROFILE%\\.panz\\model.json）"],
                ["panzcli review spec",
                 "panzcli review call --pending \"C:/X\" --calls '[{\"tool\":\"path_facts\",\"args\":{\"path\":\"C:/X\"}}]'",
                 "panzcli review selftest",
                 "panzcli review llm --pending \"C:/X\""],
                ["0  成功", "1  用法错 / 缺参数", "2  配置或库不可用", "3  没有结论 / 待复核里没有这条", "4  调用失败", "5  模型没下结论"],
                ["spec / selftest 只读（selftest 在真实库上跑但只读）；call 加 --persist 才写 review_calls；llm 会联网请求所配置模型接口；",
                 "不要求激活（模型配置自备 / `ai.trialKey` 免费试用档）。"],
                Subcommands:
                [
                    "spec       打印 AI 复核工具定义 JSON（固定 8 个工具）",
                    "call       回放一次取证调用（--calls / --calls-file；--persist 审计落库）",
                    "selftest   工具层自检（取证 / 越界 / 预算 / 结论校验）",
                    "llm        端到端直连模型跑一条待复核（需模型已配置）",
                ]),

            new(
                "review spec",
                "打印 AI 复核工具定义 JSON（OpenAI tools 形状）",
                "panzcli review spec [--db <panz.db>]",
                ["输出固定 8 个复核工具定义（JSON，stdout）；类别来源行写 stderr（读库类别表，缺库回落种子表）。",
                 "工具 JSON 与库类别表无关（cross-category 字节一致）。不写库、不联网。"],
                ["--db <panz.db>      可选：类别清单来源库（默认 <数据根>\\panz.db；缺库回落种子表）"],
                ["panzcli review spec", "panzcli review spec --db panz.db"],
                ["0  成功"],
                ["只读（可选读库类别表，不写库）、不联网；不要求激活。"]),

            new(
                "review call",
                "回放一次取证调用（--calls JSON 或 --calls-file），--persist 把审计落库",
                "panzcli review call --pending <path> (--calls '<json array>' | --calls-file <file>) [--db <panz.db>] [--persist]",
                ["对指定待复核路径按给定调用序列执行取证工具，打印每条结果 / 取证次数 / 结论。",
                 "--persist 会把本轮审计写进 review_calls（写库）；默认不写库。不联网。"],
                ["--pending <path>     必填：待复核目录路径",
                 "--calls <json>       调用 JSON 数组（元素 {\"tool\",\"args\"}）；与 --calls-file 二选一",
                 "--calls-file <file>  从文件读调用 JSON；文件不存在则按没给 --calls 处理",
                 "--db <panz.db>       库路径（默认 <数据根>\\panz.db）",
                 "--persist            把审计记录写入 review_calls（写库）"],
                ["panzcli review call --pending \"C:/X\" --calls '[{\"tool\":\"path_facts\",\"args\":{\"path\":\"C:/X\"}}]'",
                 "panzcli review call --pending \"C:/X\" --calls-file calls.json --db panz.db --persist"],
                ["0  有 decide 结论", "1  缺参数 / --calls 不是 JSON 数组", "2  该卷还没有 done 快照", "3  本轮没有 decide 结论"],
                ["不联网；读库；--persist 写 review_calls（写库）；不要求激活。"]),

            new(
                "review selftest",
                "工具层自检（正常取证 / 越界拒绝 / 未知工具 / 预算 / 结论校验）",
                "panzcli review selftest [--db <panz.db>]",
                ["在指定库（默认数据根库）上跑工具层自检，用库里待复核条目做样本；不写库、不联网。"],
                ["--db <panz.db>      库路径（默认 <数据根>\\panz.db）"],
                ["panzcli review selftest", "panzcli review selftest --db panz.db"],
                ["0  全部通过", "1  有失败项"],
                ["读库、不写库、不联网；不要求激活。"]),

            new(
                "review llm",
                "端到端直连模型跑一条待复核（模型 → 工具 → 结论）",
                "panzcli review llm --pending <path> [--db <panz.db>] [--file <model.json>]",
                ["按当前模型配置（自定义档 model.json 或免费试用档 settings.json ai.mode=trial）跑一条复核，打印过程与结论。",
                 "会联网请求模型接口（自定义档 baseUrl 或免费通道）；读库、不写库。"],
                ["--pending <path>      必填：待复核目录路径",
                 "--db <panz.db>        库路径（默认 <数据根>\\panz.db）",
                 "--file <model.json>   自定义档模型配置（默认 %USERPROFILE%\\.panz\\model.json；trial 档不用它）"],
                ["panzcli review llm --pending \"C:/X\"",
                 "panzcli review llm --pending \"C:/X\" --db panz.db --file model.json"],
                ["0  有结论", "1  缺 --pending 参数", "2  模型未配置", "3  待复核里没有这条", "4  运行失败", "5  模型没下结论"],
                ["会联网（请求所配置的模型接口）；读库、不写库；不要求激活。"]),

            new(
                "prompt",
                "查看内置提示词（只打 stdout，不写文件、不联网）",
                "panzcli prompt view [summary|review|all]",
                ["查看内置概述 / 复核提示词原文，供核对模型实际收到的内容。只打印，不写文件、不改数据根、不联网。"],
                ["--db <panz.db>      review / all 时类别清单读哪个库（默认 <数据根>\\panz.db；缺库回落种子表）"],
                ["panzcli prompt view", "panzcli prompt view summary", "panzcli prompt view review --db panz.db"],
                ["0  成功", "1  内置资源缺失 / 缺子命令", "2  不认识的提示词名"],
                ["只读、不写文件、不联网；不要求激活（无需 SQLite，除非 review 要读库类别表）。"],
                Subcommands:
                [
                    "view       查看内置提示词（summary 概述 / review 复核系统提示词 / all 两份）",
                ]),

            new(
                "prompt view",
                "打印内置提示词（summary 概述 / review 复核系统提示词 / all 两份）",
                "panzcli prompt view [summary|review|all] [--db <panz.db>]",
                ["缺省或 all 先打 summary 再打 review（中间空一行）；review 末尾附类别清单并说明来源。",
                 "不写文件、不联网；读库只为类别清单（缺库回落种子表）。"],
                ["[summary|review|all]   位置参数：缺省 all；其它值报不认识的提示词 exit 2",
                 "--db <panz.db>         类别清单来源库（默认 <数据根>\\panz.db；缺库回落种子表）"],
                ["panzcli prompt view", "panzcli prompt view summary", "panzcli prompt view review --db panz.db"],
                ["0  成功", "1  内置资源缺失", "2  不认识的提示词名（stderr 列出可选）"],
                ["只读、不写文件、不联网；不要求激活。"]),

            new(
                "model",
                "自定义档模型配置（~/.panz/model.json）：查看 / 写配置 / 直连测试",
                "panzcli model <show|set|test> [--file <model.json>] [--base-url <url>] [--model <name>] [--api-key <key>]",
                ["操作自定义档模型配置（默认 %USERPROFILE%\\.panz\\model.json）：show 查看（API Key 打码）、set 写配置、test 直连测试。",
                 "trial 档的授权码在 <数据根>\\settings.json 的 ai.trialKey（model show 打出当前 mode），test 在 trial 下只提示不发请求。"],
                ["--file <model.json>   配置路径（默认 %USERPROFILE%\\.panz\\model.json）",
                 "--base-url <url>      set：接口地址",
                 "--model <name>        set：模型名",
                 "--api-key <key>       set：API Key（不回显全文）"],
                ["panzcli model show", "panzcli model set --base-url https://api.example.com --model my-model --api-key <key>", "panzcli model test"],
                ["0  成功（test 连通或 trial 跳过）", "1  未知子命令", "2  test 未配置完整", "4  test 失败"],
                ["show 只读；set 写 model.json；test 在自定义档会联网请求 baseUrl（trial 不发请求）；不要求激活。"],
                Subcommands:
                [
                    "show       打印当前 mode 与自定义档配置（API Key 打码）",
                    "set        写自定义档配置（--base-url / --model / --api-key）",
                    "test       直连测试自定义档配置（trial 档只提示不发请求）",
                ]),

            new(
                "model show",
                "查看自定义档模型配置（API Key 打码）与当前 ai.mode",
                "panzcli model show [--file <model.json>]",
                ["打印 model.json 的 baseUrl / model / apiKey（前 6 位 + 长度）/ ready，首行带当前 mode（来自 settings.json 的 ai.mode）。", "只读、不联网。"],
                ["--file <model.json>   配置路径（默认 %USERPROFILE%\\.panz\\model.json）"],
                ["panzcli model show", "panzcli model show --file model.json"],
                ["0  成功"],
                ["只读；不联网；不要求激活。"]),

            new(
                "model set",
                "写自定义档模型配置（--base-url / --model / --api-key）",
                "panzcli model set [--file <model.json>] [--base-url <url>] [--model <name>] [--api-key <key>]",
                ["只改给出的字段并写回 model.json（默认 %USERPROFILE%\\.panz\\model.json；会创建目录 / 文件）；不修改 settings.json 的 ai.mode。",
                 "属于常规写操作，不进危险命令区；但会覆盖你给的 Key，请确认目标文件。"],
                ["--file <model.json>   配置路径（默认 %USERPROFILE%\\.panz\\model.json）",
                 "--base-url <url>      接口地址（不给就保留原值）",
                 "--model <name>        模型名（不给就保留原值）",
                 "--api-key <key>       API Key（不给就保留原值）"],
                ["panzcli model set --base-url https://api.example.com --model my-model --api-key <key>",
                 "panzcli model set --file model.json --model other-model"],
                ["0  成功", "非 0  写盘失败"],
                ["写 model.json（会创建文件 / 目录）；不联网；不要求激活；不改变 settings.json 的档位。"]),

            new(
                "model test",
                "直连测试自定义档模型配置（trial 档只提示不发请求）",
                "panzcli model test [--file <model.json>]",
                ["自定义档：用 model.json 发一次测试请求（Ping）看是否连通；免费试用档（ai.mode=trial）只提示不发请求。",
                 "会联网（仅自定义档）；不改配置、不写库。"],
                ["--file <model.json>   配置路径（默认 %USERPROFILE%\\.panz\\model.json）"],
                ["panzcli model test", "panzcli model test --file model.json"],
                ["0  连通 / trial 跳过", "2  未配置完整", "4  测试失败"],
                ["自定义档会联网；trial 不发请求；只读配置、不写文件；不要求激活。"]),

            // ---------------- 激活与规则库 ----------------
            new(
                "activate",
                "用激活码激活本机（本地规范化 → 服务端登记 → 成功才写本地许可）",
                "panzcli activate <激活码>",
                ["激活码是 P / R 开头 16 位 Crockford Base32 短码（可带 - / 小写 / 空白）。本地只做规范化与格式校验，",
                 "然后带设备标识请求服务端查码表登记；服务端 200 只回 ECDSA 签名的许可串（PZL1…），",
                 "本地公开钥验签 + deviceId 等于本机 + code 等于本次的码，全过才写本地许可（明文 v:2 LICENSE）。任何失败都不改本地许可。"],
                ["<激活码>            必填（位置参数；也可用 --code <码> 指定）",
                 "--code <码>         同上，替代位置参数"],
                ["panzcli activate P-7K3M-9Q2X-4TRD-8VWN",
                 "panzcli activate p7k3m9q2x4trd8vwn"],
                ["0  激活成功并写入本地许可",
                 "1  激活码格式无效 / 服务端拒绝 / 响应许可串验签不过（BAD_RESPONSE）/ 网络失败 / 本地写盘失败",
                 "2  缺激活码（用法错）"],
                ["会联网（激活登记）；写 <数据根>\\LICENSE；不要求已激活；设备标识按 MachineGuid 派生。"]),

            new(
                "deactivate",
                "取消激活（服务端释放本机登记 + 清除本地许可）",
                "panzcli deactivate",
                ["本地有许可才发请求；服务端释放当前激活设备后清本地 LICENSE；任何失败都不动本地许可。",
                 "过期码也可取消激活（服务端只认码与当前设备）。"],
                [],
                ["panzcli deactivate"],
                ["0  取消成功（服务端登记已释放，本地许可已清除）",
                 "1  本地没有许可 / 本地码格式无效 / 服务端拒绝 / 网络失败 / 本地写盘失败"],
                ["会联网（释放登记）；改本地 LICENSE；不要求激活有效（有本地许可即可，可过期）；无参数。"]),

            new(
                "refresh",
                "刷新有效期（带本地许可的码 + 设备调服务端，把最新到期日写回本地许可）",
                "panzcli refresh [--json]",
                ["本地有许可（已激活或已过期都行）才发请求：拿本地许可的规范化码 + 设备标识调 POST /license/refresh，",
                 "200 只回重新签发的许可串（PZL1…）：验签通过才把 payload 的 expiresOn / activatedAt 写回 <数据根>\\LICENSE。",
                 "服务端对过期码也回 200（只读不改库）：照样写回，按本地今天判是否仍过期。本地无许可 / 许可无效不发请求。"],
                ["--json              单行 JSON：{code,expiresAt,activatedAt,expired}（与 status --json 的 license 同构）；失败不输出 JSON"],
                ["panzcli refresh",
                 "panzcli refresh --json"],
                ["0  刷新成功（到期日已写回本地许可；仍过期也是 0，文本追加「（已过期）」）",
                 "1  本地未激活 / 本地许可无效 / 拿不到设备标识 / 服务端拒绝 / 响应许可串验签不过（BAD_RESPONSE）/ 网络失败 / 本地写盘失败"],
                ["会联网（POST /license/refresh）；写 <数据根>\\LICENSE；不要求未过期（有本地许可即可）；",
                 "失效类错误码会清本地许可（--json / --out 下静默清）；不改规则库、不碰 rules.appliedVersion / check.at。"],
                JsonFields: RefreshJsonFields),

            new(
                "status",
                "激活状态 / 试用档 / 规则库来源与版本（不联网，只读本地）",
                "panzcli status [--json]",
                ["打印本地许可状态（未激活 / 已激活 / 已过期）、到期判定（today > 到期日）、当前查询档位与规则库状态；不联网。"],
                ["--json              单行 JSON：version/license(code,expiresAt,activatedAt,expired 或 null)/trial/rules(source,v,pkg)"],
                ["panzcli status", "panzcli status --json"],
                ["0  总是成功（只读本地配置）"],
                ["只读本地文件、不联网；不要求激活。"],
                JsonFields: StatusJsonFields),

            new(
                "rules",
                "规则库状态与在线更新（status 只读；update 需有效激活并联网）",
                "panzcli rules <status|update> [--json] [--panz-exe <Panz.exe>]",
                ["status 看本机规则库来源 / 版本 / 文件（只读不联网）；update 联网检查并按有效激活更新规则库（写 <数据根>\\rules\\）。",
                 "子命令完整选项 / 退出码看各自 --help。"],
                ["--json                 status / update 输出单行 JSON",
                 "--panz-exe <Panz.exe>  update：显式客户端 exe 路径（默认 client.json → 注册表 → 默认路径）"],
                ["panzcli rules status", "panzcli rules update --json", "panzcli rules update --panz-exe \"C:/Program Files/Panz/Panz.exe\""],
                ["0  成功", "1  未知子命令 / update 失败"],
                ["status 只读不联网、不要求激活；update 需有效且未过期激活、会联网、写 rules 目录；失败不破坏现有规则文件。"],
                Subcommands:
                [
                    "status     规则库状态（来源 builtin / external、v、pkg、文件）",
                    "update     联网检查并更新规则库（需有效且未过期激活）",
                ]),

            new(
                "rules status",
                "规则库状态（来源 builtin / external、v、pkg、文件）",
                "panzcli rules status [--json]",
                ["打印当前规则库来源（builtin / external）、版本、pkg 与目录里各文件是否存在 / 字节数；只读、不联网。"],
                ["--json              单行 JSON：source/v/pkg/dir/files[{name,exists,bytes}]"],
                ["panzcli rules status", "panzcli rules status --json"],
                ["0  成功"],
                ["只读、不联网；不要求激活。"],
                JsonFields: RulesStatusJsonFields),

            new(
                "rules update",
                "联网更新规则库（需有效且未过期激活；下载校验后原子写 rules 目录）",
                "panzcli rules update [--panz-exe <Panz.exe>] [--json]",
                ["检查本地许可（有效且未过期）+ 客户端版本 → 带 X-Panz-License / X-Panz-Device 请求清单 → 比对 minClient →",
                 "下载规则包并 sha256 校验 → 原子写 <数据根>\\rules\\。成功后提示自行运行 panzcli reclassify --all（不自动重建）。",
                 "失败 / 已过期不破坏现有规则文件；失效类错误码会清本地许可（--json / --out 下静默）。"],
                ["--panz-exe <Panz.exe>  显式客户端 exe（读 FileVersion 判版本；默认 client.json → 注册表 → 默认路径）",
                 "--json                 单行 JSON：成功 {\"ok\":true,pkg,v,installed[],reminder}；失败 {\"ok\":false,code,error}"],
                ["panzcli rules update",
                 "panzcli rules update --json",
                 "panzcli rules update --panz-exe \"C:/Program Files/Panz/Panz.exe\""],
                ["0  更新成功（--json ok:true）",
                 "1  失败（未激活 LICENSE_INVALID / 已过期 LICENSE_EXPIRED / DEVICE_ID / CLIENT_VERSION / CLIENT_TOO_OLD /",
                 "   BAD_MANIFEST / 下载或安装失败等；--json 仍输出 ok:false 对象）"],
                ["需有效且未过期激活；会联网；写 <数据根>\\rules\\；失效类错误码会清本地许可；",
                 "不要求 PC 运行中的客户端；不自动跑 reclassify。"],
                JsonFields: RulesUpdateJsonFields),

            // ---------------- 查询 ----------------
            new(
                "overview",
                "卷级概览（快照头 + 总容量 / 已用 / 可用 + 四卡 + 四段闭合）",
                "panzcli overview [--json] [--snapshot <id> | --vol <C>] [--db <panz.db>]",
                ["输出卷级概览：快照头、卷容量 / 已用 / 可用 / 预留存储、四卡（tree/reserved/hidden/meta）与四段闭合判定。",
                 "只读、不写库；试用档（未激活 / 已过期）只许全库最新一份 done 快照。"],
                ["--json             单行 JSON（snapshot/volume/cards/closureOk）",
                 "--snapshot <id>    指定快照（与 --vol 互斥；非法 / 不存在 / 非 done → exit 2）",
                 "--vol <C>          取该卷最新 done 快照（与 --snapshot 互斥；单个盘符字母）",
                 "--db <panz.db>     库路径（默认 <数据根>\\panz.db；文件不存在报 exit 2）"],
                ["panzcli overview",
                 "panzcli overview --json",
                 "panzcli overview --vol C --db panz.db"],
                ["0  成功",
                 "2  --snapshot 与 --vol 同用 / 无效盘符 / 没有库 / 没有 done 快照 / 快照不存在",
                 "3  试用档显式指定旧快照（TRIAL_LIMIT）"],
                ["只读、不联网；不要求激活，但试用档（未激活 / 已过期）只许全库最新一份 done 快照。"],
                JsonFields: OverviewJsonFields),

            new(
                "snapshots",
                "快照列表与根 delta",
                "panzcli snapshots [--json] [--limit N] [--vol <C>] [--db <panz.db>]",
                ["列出 done 快照（id / 卷根 / 时间 / 权限模式 / alloc / delta）；--json 带 volumes[]（每卷最新快照 id，不受 --limit 影响）。",
                 "只读；试用档只显示最新一份。limit 默认 20、上限 100（传大夹到上限）。"],
                ["--json             单行 JSON（trial/limit/total/truncated/volumes[]/items[]）",
                 "--limit <N>        默认 20、上限 100（有效范围 1..100）",
                 "--vol <C>          只列该卷",
                 "--db <panz.db>     库路径（默认 <数据根>\\panz.db）"],
                ["panzcli snapshots",
                 "panzcli snapshots --json --limit 5",
                 "panzcli snapshots --vol C --db panz.db"],
                ["0  成功", "2  参数或数据错误（含没有库）"],
                ["只读、不联网；不要求激活，但试用档（未激活 / 已过期）只显示最新一份；--limit 强制上限 100。"],
                JsonFields: SnapshotsJsonFields),

            new(
                "growth",
                "增长 / 缩减 top N（只列正增长）",
                "panzcli growth [--json] [--limit N] [--snapshot <id> | --from <id> --to <id> | --days <N> [--to <id>]] [--db <panz.db>]",
                ["列出目录占用增长 top N（只列正增长）：默认同权限链相邻两份；--from/--to 任意两份可比快照；",
                 "--days N 用 N 天前最近一份为基线；试用档只 top 3。"],
                ["--json             单行 JSON",
                 "--limit <N>        默认 20、上限 100",
                 "--snapshot <id>    可选：只与它的同权限上一份比（与 --days 互斥）",
                 "--from <id> / --to <id>  可选：两份都写、存在且 done、from != to、同卷同权限才可比（排除卷根）",
                 "--days <N>         可选：N 天前最近一份为基线（与 --from 互斥；正整数）",
                 "--db <panz.db>     库路径（默认 <数据根>\\panz.db）"],
                ["panzcli growth",
                 "panzcli growth --snapshot 142 --limit 10",
                 "panzcli growth --from 120 --to 142 --json",
                 "panzcli growth --days 7 --to 142"],
                ["0  成功",
                 "2  参数冲突 / 非法 / 快照不存在或非 done / 不可比 / 没有可比上一份 / 没有库"],
                ["只读、不联网；不要求激活，但试用档（未激活 / 已过期）只 top 3。"],
                JsonFields: GrowthJsonFields),

            new(
                "tree",
                "按快照一层层看目录（--snapshot 必填；顶层或路径直接子目录）",
                "panzcli tree --snapshot <id> [--json] [--limit N] [--db <panz.db>] [<path>...]",
                ["按指定快照查看目录树：无路径 = 该快照卷根的直接子目录（顶层）；有路径（可多个）= 每个路径在该快照里的直接子目录",
                 "（一层，不递归；~ 按当前用户主目录展开）。按 alloc 倒序、同 alloc 按 path 升序。只读，不写库。"],
                ["--snapshot <id>    必填：快照 id（缺 → stderr usage exit 1；非法 / 不存在 / 非 done → SNAPSHOT_NOT_FOUND exit 2）",
                 "--json             单行 JSON（行形状同 view --json 的 tree[] / ViewBuilder.AppendTreeRow）",
                 "--limit <N>        默认 20、不设上限（<=0 或非数字 exit 2）；截断时给 total / totalChildren / shown / truncated",
                 "--db <panz.db>     库路径（默认 <数据根>\\panz.db）",
                 "<path>...          可选：一个或多个路径；不在快照 / 别卷 / 非盘符 → 该项 found:false + error（不整条失败）"],
                ["panzcli tree --snapshot 142",
                 "panzcli tree --snapshot 142 --limit 50",
                 "panzcli tree --snapshot 142 \"C:/Users/me\" --json"],
                ["0  成功", "1  缺 --snapshot 参数（usage）",
                 "2  参数非法 / 快照不存在或非 done / 没有库",
                 "3  试用档显式指定旧快照（TRIAL_LIMIT）"],
                ["只读、不联网、不写库；不要求激活，但试用档（未激活 / 已过期）只许全库最新一份 done 快照。"],
                JsonFields: TreeJsonFields),

            new(
                "pending",
                "待复核清单（只读查询）；pending apply 写回结论 / 规则",
                "panzcli pending [--json] [--limit N] [--cat <类别>] [--app <应用>] [--min-size <MB>] [--db <panz.db>]",
                ["读待复核清单，默认按占用倒序 top N；--cat / --app / --min-size 过滤；试用档只给总数。只读、不写库。",
                 "写回见子命令 pending apply（需有效激活，会写库）。"],
                ["--json             单行 JSON（items / total / truncated；已激活时带 categories[] 合法类别名）",
                 "--limit <N>        默认 20、上限 100",
                 "--cat <类别>       按分类过滤（必须来自 categories[]）",
                 "--app <应用>       按主体过滤",
                 "--min-size <MB>    最小占用（MB）",
                 "--db <panz.db>     库路径（默认 <数据根>\\panz.db）"],
                ["panzcli pending",
                 "panzcli pending --json --limit 10",
                 "panzcli pending --cat 系统组件 --min-size 100"],
                ["0  成功", "2  参数或数据错误（含没有库）"],
                ["查询只读、不联网；不要求激活，但试用档（未激活 / 已过期）只给总数。pending apply 需有效激活。"],
                Subcommands:
                [
                    "apply      待复核写回（默认写 pending_items 四列；--save-rule 写规则并移出待复核；需有效激活）",
                ],
                JsonFields: PendingJsonFields),

            new(
                "pending apply",
                "待复核写回：默认写 pending_items 四列；--save-rule 写 manual 规则并移出待复核",
                "panzcli pending apply --from <file|-> [--save-rule] [--dry-run] [--json] [--db <panz.db>]",
                ["读 JSON 数组候选（元素 {\"path\",\"form\":\"app|wide|nonapp\",\"app\",\"cat\",\"note\"}），全部校验通过才写：",
                 "默认只更新 pending_items 的 form/app/cat/note 并清旧候选列（行仍在待复核、不改归属、不写规则表）；",
                 "--save-rule 走 AppMapAdmin.ConfirmPending 写 source=manual 规则并删待复核行；--dry-run 只校验不写。"],
                ["--from <file|->    必填：输入 JSON 文件（- 读 stdin）",
                 "--save-rule        写 manual 规则并移出待复核（改写库；提示 reclassify --vol <V> --all）",
                 "--dry-run          只校验不写库",
                 "--json             单行 JSON 输出 / 错误（{\"error\",\"message\",...}）",
                 "--db <panz.db>     库路径（默认 <数据根>\\panz.db）"],
                ["panzcli pending apply --from pending-apply.json --dry-run",
                 "panzcli pending apply --from - --json < apply.json",
                 "panzcli pending apply --from apply.json --save-rule --db panz.db"],
                ["0  成功",
                 "1  缺 --from 参数（usage）",
                 "2  输入 / 校验失败（BAD_INPUT / BAD_PATH / BAD_FORM / BAD_CATEGORY / DUPLICATE / NOT_PENDING / NOT_FOUND / NO_SNAPSHOT；整批不写）",
                 "3  未激活 / 已过期（许可 gate，不读输入、不建库、不建 --out 文件）"],
                ["写库，需有效激活（gate 在最前）；不联网；校验全部先做、任一条不过整批一条都不写；--dry-run 只校验。"],
                JsonFields: PendingApplyJsonFields),
        };

        // ---------------- 危险命令（主 help 末尾独立一节，普通区不重复列） ----------------
        list.Add(new HelpEntry(
            "migrate",
            "从 snapshots.ndjson 新建数据库（写新库文件，绝不覆盖已有库；需有效激活）",
            "panzcli migrate --from <snapshots.ndjson> --db <out.db>",
            ["从 snapshots.ndjson 灌入一个新库；原 ndjson 只读（前后校验大小 / mtime / sha256）；目标库已存在直接拒绝（exit 2，不覆盖）。",
             "**会新建库文件，属库维护 / 破坏性运维；轻易不要使用，除非用户明确要求。** 需有效激活（许可 gate）。"],
            ["--from <snapshots.ndjson>  必填：输入的 ndjson 文件（只读）",
             "--db <out.db>              必填：输出新库路径（必须还不存在）"],
            ["panzcli migrate --from snapshots.ndjson --db new.db"],
            ["0  成功", "1  缺参数（usage）", "2  目标库已存在（拒绝覆盖）", "3  未激活 / 已过期"],
            ["写新库文件、不动原 ndjson；需有效激活；不联网；危险命令（轻易不要使用，除非用户明确要求）。"],
            Dangerous: true,
            DangerLine: "从 snapshots.ndjson 新建库文件（原文件只读；目标库已存在拒绝覆盖；需有效激活）",
            ConfirmLine: "此操作会在目标路径新建数据库文件并写入全部快照数据（目标库已存在会拒绝，原 ndjson 只读），请确认是否执行？确认执行请在命令后加 -y。"));

        list.Add(new HelpEntry(
            "import-ndjson",
            "把 ndjson 行灌回库（会写库；--create 才允许新建目标库；需有效激活）",
            "panzcli import-ndjson --from <export.ndjson> --db <panz.db> [--create]",
            ["逐行把导出的 ndjson 灌回库（每行一条完整快照记录）；目标库不存在时只有 --create 才新建，否则 exit 2。",
             "会改库（追加快照数据、可能重复导入）；属库维护 / 破坏性运维，**轻易不要使用，除非用户明确要求。** 需有效激活。"],
            ["--from <export.ndjson>  必填：输入 ndjson 文件",
             "--db <panz.db>          必填：目标库路径（不存在需 --create）",
             "--create                可选：目标库不存在时新建"],
            ["panzcli import-ndjson --from export.ndjson --db panz.db",
             "panzcli import-ndjson --from export.ndjson --db new.db --create"],
            ["0  成功", "1  缺参数（usage）", "2  目标库不存在且没给 --create", "3  未激活 / 已过期"],
            ["写库；需有效激活；不联网；危险命令（轻易不要使用，除非用户明确要求）。"],
            Dangerous: true,
            DangerLine: "把 ndjson 灌回库（写库、可能重复导入；需有效激活）",
            ConfirmLine: "此操作会向目标库追加写入快照数据（可能重复导入、改变最新快照），请确认是否执行？确认执行请在命令后加 -y。"));

        list.Add(new HelpEntry(
            "reclassify",
            "用当前规则表重建库里的归属与待复核（只读现有快照，不重扫；会写库）",
            "panzcli reclassify [--db <panz.db>] [--vol <C>] [--all | --stamp <id|stamp>] [--force] [--no-fingerprint]",
            ["按现有快照重跑归属推导并写回 dir_attribution 与 pending（会写库），不重新扫描磁盘、不改磁盘文件。",
             "默认只重算该卷最新一份 done 快照（或 --stamp 指定）；--all 重算该卷所有 done 快照。",
             "规则表为空且没 --force → exit 3（防止把整盘标成未归类）。**会改历史归属，属库维护 / 破坏性操作；轻易不要使用，除非用户明确要求。**"],
            ["--db <panz.db>       库路径（默认 <数据根>\\panz.db；不存在 exit 2）",
             "--vol <C>            卷字母（默认 C）",
             "--stamp <id|stamp>  指定一份快照：纯数字按 id / 否则按分钟 stamp（默认最新）",
             "--all                重算该卷所有 done 快照（与 --stamp 互斥：给了 --all 忽略 --stamp）",
             "--force              规则表为空时也强行重算",
             "--no-fingerprint     不接指纹，只吃规则表（对账基线用）"],
            ["panzcli reclassify --vol C --all",
             "panzcli reclassify --vol D --stamp 12",
             "panzcli reclassify --force --no-fingerprint --db panz.db"],
            ["0  成功", "2  没有库 / 该卷无扫描数据 / 找不到快照", "3  规则表为空且没给 --force"],
            ["写库（dir_attribution / pending）；不要求激活、不进许可 gate、不联网；不扫描磁盘（只读现有快照）；",
             "危险命令（轻易不要使用，除非用户明确要求）。"],
            Dangerous: true,
            DangerLine: "按规则表重建归属与待复核（写库、可能改历史归属；空规则表需 --force）",
            ConfirmLine: "此操作会导致库里原有归属与待复核数据被覆盖丢失（历史快照结论可能改变），请确认是否执行？确认执行请在命令后加 -y。"));

        var dict = new Dictionary<string, HelpEntry>(StringComparer.Ordinal);
        foreach (var e in list)
            dict[e.Key] = e;
        return dict;
    }

    internal static bool IsHelpRequested(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
            if (args[i] is "-h" or "--help")
                return true;
        return false;
    }

    /// <summary>
    /// 解析 help 目标：已知顶层命令 / 已知子命令 → 对应条目；随便给的未知子命令返回父命令 help（help 优先，不校验参数）。
    /// 未知顶层命令 / --version 等非命令返回 false（调用方走原分发，未知命令仍是 exit 1）。
    /// </summary>
    internal static bool TryResolve(string[] args, out HelpEntry entry)
    {
        entry = null!;
        if (args.Length == 0) return false;
        var cmd = args[0];
        if (cmd is "-h" or "--help" or "--version" or "-v") return false;
        if (!Entries.TryGetValue(cmd, out var top)) return false;
        if (args.Length > 1 && !args[1].StartsWith("-", StringComparison.Ordinal)
            && Entries.TryGetValue(cmd + " " + args[1], out var sub))
        {
            entry = sub;
            return true;
        }
        entry = top;
        return true;
    }

    internal static void PrintMain()
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("panzcli - Panz 磁盘分析 CLI（读客户端扫出的快照；不扫描、不删磁盘文件）");
        sb.AppendLine();
        sb.AppendLine("用法：panzcli <命令> [选项]");
        sb.AppendLine("每个命令可加 --help 看详细用法（例如 panzcli why --help、panzcli store dump --help）；-h 等价。");
        sb.AppendLine();

        foreach (var (name, commands) in Categories)
        {
            sb.AppendLine(name);
            foreach (var key in commands)
            {
                var e = Entries[key];
                sb.Append("  ").AppendLine(StripCommand(e.Usage));
                sb.Append("      ").AppendLine(e.Summary);
            }
            sb.AppendLine();
        }

        sb.AppendLine("危险命令（非只读，轻易不要使用）");
        sb.AppendLine("  以下命令属于库维护 / 重建类，会改库或删数据；除非用户明确要求，否则不要执行。详情看各命令 --help：");
        foreach (var key in DangerousKeys)
        {
            var e = Entries[key];
            sb.Append("  ").AppendLine(StripCommand(e.Usage));
            sb.Append("      ").AppendLine(e.DangerLine ?? e.Summary);
        }
        sb.AppendLine();

        sb.AppendLine("全局选项");
        sb.AppendLine("  --out <file>        把输出写到文件（会创建 / 覆盖该文件；--help 时不写）");
        sb.AppendLine("  --data-dir <dir>    覆盖数据根（同环境变量 PANZ_DATA_DIR；必须绝对路径；默认 %LOCALAPPDATA%\\Winshir\\Panz）");
        sb.AppendLine("  --version, -v       打印版本（含 git 提交号与 exe 路径）");
        sb.AppendLine("  --help, -h          打印本帮助（退出码 0）");
        sb.AppendLine();

        sb.AppendLine("退出码");
        sb.AppendLine("  0 成功");
        sb.AppendLine("  1 用法错 / 未知命令 / 对账 DIFF");
        sb.AppendLine("  2 参数或数据错误（含没有库、SNAPSHOT_NOT_FOUND）");
        sb.AppendLine("  3 许可受限（未激活 / 已过期 / 试用档限最新）或空规则表需 --force");
        sb.AppendLine();

        sb.AppendLine("数据");
        sb.AppendLine("  数据目录默认 %LOCALAPPDATA%\\Winshir\\Panz；CLI 只读客户端最近一次扫描写下的快照，不扫描磁盘、不删磁盘文件。");
        sb.AppendLine("  库文件 <数据根>\\panz.db 可混有多块盘；默认「最新快照」= 全库 id 最大的 done 快照。");
        sb.AppendLine("  测试用 --data-dir 或 PANZ_DATA_DIR 指到临时目录（日志等不写正式数据）。");

        Console.Write(sb.ToString());
    }

    internal static void PrintEntry(HelpEntry e)
    {
        var sb = new StringBuilder(4096);
        sb.Append("panzcli ").Append(e.Key).Append(" - ").AppendLine(e.Summary);
        sb.AppendLine();

        sb.AppendLine("用途");
        foreach (var line in e.Purpose) sb.Append("  ").AppendLine(line);
        sb.AppendLine();

        sb.AppendLine("用法");
        sb.Append("  ").AppendLine(e.Usage);
        sb.AppendLine();

        if (e.Subcommands is { Length: > 0 })
        {
            sb.AppendLine("子命令");
            foreach (var line in e.Subcommands) sb.Append("  ").AppendLine(line);
            sb.Append("  各子命令可加 --help 看详细用法（例如 panzcli ").Append(e.Key).Append(" <子命令> --help）。").AppendLine();
            sb.AppendLine();
        }

        sb.AppendLine("参数");
        foreach (var line in e.Options) sb.Append("  ").AppendLine(line);
        foreach (var line in GlobalOptions) sb.Append("  ").AppendLine(line);
        sb.AppendLine();

        if (e.JsonFields is { Length: > 0 })
        {
            sb.AppendLine("JSON 字段");
            foreach (var line in e.JsonFields) sb.Append("  ").AppendLine(line);
            sb.AppendLine();
        }

        sb.AppendLine("示例");
        foreach (var line in e.Examples) sb.Append("  ").AppendLine(line);
        sb.AppendLine();

        sb.AppendLine("退出码");
        foreach (var line in e.ExitCodes) sb.Append("  ").AppendLine(line);
        sb.AppendLine();

        sb.AppendLine("限制");
        foreach (var line in e.Limits) sb.Append("  ").AppendLine(line);

        Console.Write(sb.ToString());
    }

    private static string StripCommand(string usage)
        => usage.StartsWith("panzcli ", StringComparison.Ordinal) ? usage["panzcli ".Length..] : usage;
}
