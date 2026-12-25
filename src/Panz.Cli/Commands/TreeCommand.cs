using System.Globalization;
using System.Text;
using Panz.Core.Store;
using Panz.Cli.License;
using Panz.Cli.Util;

namespace Panz.Cli.Commands;

/// <summary>
/// <c>panzcli tree --snapshot &lt;id&gt; [--json] [--limit N] [--db &lt;panz.db&gt;] [&lt;路径&gt;...]</c>：
/// 按指定快照一层一层展开目录树（AI 点开目录用）。
///
///   · 无路径：该快照卷根的直接子目录（最顶层）；
///   · 有路径（一个或多个）：每个路径在该快照里的**直接子目录**（一层，不递归）；
///     路径可带 <c>~</c>（<see cref="WhyCommand.CleanPath"/> 按当前用户主目录展开）；
///   · 每层按 <c>alloc</c> 倒序、同 alloc 按 <c>path</c> 升序；<c>--limit</c> 默认 20、**不设上限**；
///     被截断时必须给总数与实际显示数（默认模式 <c>total/shown/truncated</c>，路径模式每项 <c>totalChildren/shown/truncated</c>）；
///   · <c>--snapshot</c> 必填（缺 → stderr usage exit 1；非法 / 不存在 / 非 done → exit 2，
///     <c>--json</c> stdout <c>{"error":"SNAPSHOT_NOT_FOUND","message":"…"}</c>，同 <c>view</c>）；
///   · 许可同 <c>view</c> / <c>overview</c>：试用档（未激活 / 已过期）只许全库最新一份 done 快照（旧 id → <c>TRIAL_LIMIT</c> exit 3）；
///   · 路径不在快照里 / 别卷 / 非盘符 → 该条 <c>found:false</c> + <c>error</c>（不整条失败）；
///   · 只读：不写库、不碰 appmap / pending。行形状 = Core <c>ViewBuilder.AppendTreeRow</c>（与 <c>view --json</c> 的 <c>tree[]</c> 同一 TreeRow）。
/// </summary>
internal static class TreeCommand
{
    public const int DefaultLimit = 20;

    private sealed record SnapshotHeader(long Id, string Root, string StartedAt, string Stamp, string Mode, string Engine);

    private sealed class PathResult
    {
        public PathResult(string path, DirNode? node, IReadOnlyList<DirNode>? children, string? error)
        {
            Path = path;
            Node = node;
            Children = children ?? [];
            Error = error;
        }

        public string Path { get; }
        public DirNode? Node { get; }
        public IReadOnlyList<DirNode> Children { get; }
        public string? Error { get; }
        public int Total { get; init; }
    }

    public static int Run(string[] args)
    {
        var json = false;
        var helpRequested = false;
        string? snapArg = null;
        string? limitArg = null;
        var paths = new List<string>();

        for (var i = 1; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--snapshot")
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    snapArg = args[++i];
                continue;
            }
            if (a == "--limit")
            {
                limitArg = i + 1 < args.Length ? args[++i] : string.Empty;
                continue;
            }
            if (a == "--db")
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    i++;
                continue;
            }
            if (a == "--json")
            {
                json = true;
                continue;
            }
            if (a is "-h" or "--help")
            {
                helpRequested = true;
                continue;
            }
            // Main 已经消费过（数据根）或已经接管（控制台重定向），这里只跳过它们的值
            if (a is "--data-dir" or "--out")
            {
                i++;
                continue;
            }
            if (a.StartsWith("--", StringComparison.Ordinal))
                continue;
            paths.Add(a);
        }

        if (helpRequested || snapArg is null)
            return Usage();

        if (!long.TryParse(snapArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var snapshotId)
            || snapshotId <= 0)
            return QueryCommands.SnapshotNotFound(json, $"--snapshot 不是有效的快照 id：{snapArg}");

        var limit = DefaultLimit;
        if (limitArg is not null)
        {
            if (!int.TryParse(limitArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit <= 0)
            {
                Console.Error.WriteLine($"--limit 必须是正整数：{limitArg}");
                return 2;
            }
        }

        var rt = QueryCommands.ReadLicense();

        using var store = QueryCommands.OpenStore(args, out var exit);
        if (store is null) return exit;

        if (store.FindDoneSnapshot(snapshotId) is null)
            return QueryCommands.SnapshotNotFound(json, $"快照 {snapshotId} 不存在或不是 done。");

        // 许可：试用档（未激活 / 已过期）只许全库最新一份 done 快照；不额外限层数/条数。
        var done = store.ListDoneSnapshots();
        var latest = done[^1].Id;
        if (rt.Trial && snapshotId != latest)
            return QueryCommands.DenyTrialSnapshot(rt, latest, json);

        var header = BuildHeader(store, snapshotId);

        // ---- 默认模式：卷根的直接子目录（最顶层）----
        if (paths.Count == 0)
        {
            var (total, children) = store.ReadTreeChildren(snapshotId, header.Root, limit);
            var shown = children.Count;
            var truncated = shown < total;

            if (json)
            {
                var sb = new StringBuilder(1024);
                sb.Append("{\"snapshot\":");
                AppendHeader(sb, header);
                sb.Append(",\"limit\":").Append(JsonOut.Int(limit))
                  .Append(",\"total\":").Append(JsonOut.Int(total))
                  .Append(",\"shown\":").Append(JsonOut.Int(shown))
                  .Append(",\"truncated\":").Append(JsonOut.Bool(truncated))
                  .Append(",\"items\":[");
                for (var i = 0; i < shown; i++)
                {
                    if (i > 0) sb.Append(',');
                    ViewBuilder.AppendTreeRow(sb, children[i]);
                }
                sb.Append("]}");
                Console.WriteLine(sb.ToString());
                return 0;
            }

            Console.WriteLine($"快照 #{header.Id}  {header.Root}  {header.Stamp}（{header.Mode}/{header.Engine}）"
                              + $"  顶层目录：共 {total} 个，显示 {shown} 个"
                              + (truncated ? $"（--limit {limit}）" : string.Empty));
            foreach (var child in children)
                WriteRow(child);
            return 0;
        }

        // ---- 路径模式：每个路径一段（一层直接子目录）----
        var results = new List<PathResult>(paths.Count);
        foreach (var raw in paths)
        {
            var cleaned = WhyCommand.CleanPath(raw);
            var display = PathFold.Fold(cleaned);
            var formatError = WhyCommand.PathFormatError(cleaned);
            if (formatError is not null)
            {
                results.Add(new PathResult(display, null, null, formatError));
                continue;
            }

            var node = store.ReadTreeDir(snapshotId, cleaned);
            if (node is null)
            {
                results.Add(new PathResult(display, null, null, $"不在快照 #{snapshotId}（根 {header.Root}）里"));
                continue;
            }

            var (total, children) = store.ReadTreeChildren(snapshotId, node.Path, limit);
            results.Add(new PathResult(display, node, children, null) { Total = total });
        }

        if (json)
        {
            var sb = new StringBuilder(1024);
            sb.Append("{\"snapshot\":");
            AppendHeader(sb, header);
            sb.Append(",\"limit\":").Append(JsonOut.Int(limit))
              .Append(",\"items\":[");
            for (var i = 0; i < results.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var r = results[i];
                sb.Append("{\"path\":").Append(JsonOut.Quote(r.Path));
                if (r.Node is null)
                {
                    sb.Append(",\"found\":false,\"error\":").Append(JsonOut.Quote(r.Error ?? string.Empty)).Append('}');
                    continue;
                }

                var shown = r.Children.Count;
                sb.Append(",\"found\":true")
                  .Append(",\"alloc\":").Append(JsonOut.Int(r.Node.Alloc))
                  .Append(",\"selfAlloc\":").Append(JsonOut.Int(r.Node.SelfAlloc))
                  .Append(",\"files\":").Append(JsonOut.Int(r.Node.FileCount))
                  .Append(",\"childDirs\":").Append(JsonOut.Int(r.Node.ChildDirs))
                  .Append(",\"totalChildren\":").Append(JsonOut.Int(r.Total))
                  .Append(",\"shown\":").Append(JsonOut.Int(shown))
                  .Append(",\"truncated\":").Append(JsonOut.Bool(shown < r.Total))
                  .Append(",\"children\":[");
                for (var j = 0; j < shown; j++)
                {
                    if (j > 0) sb.Append(',');
                    ViewBuilder.AppendTreeRow(sb, r.Children[j]);
                }
                sb.Append("]}");
            }
            sb.Append("]}");
            Console.WriteLine(sb.ToString());
            return 0;
        }

        foreach (var r in results)
        {
            if (r.Node is null)
            {
                Console.WriteLine($"{r.Path}: {r.Error}");
                continue;
            }

            Console.WriteLine($"{r.Path}（共 {r.Total} 个子目录，显示 {r.Children.Count} 个）");
            foreach (var child in r.Children)
                WriteRow(child);
        }
        return 0;
    }

    private static int Usage()
    {
        Console.Error.WriteLine("usage: panzcli tree --snapshot <id> [--json] [--limit N] [--db <panz.db>] [<path>...]");
        Console.Error.WriteLine("  --snapshot <id>  必填：只看这一份快照的目录树（不默认最新）");
        Console.Error.WriteLine("  无路径：该快照卷根的直接子目录（最顶层）；有路径：每个路径在该快照里的直接子目录（一层，不递归）");
        Console.Error.WriteLine("  --limit N        每层 / 每路径最多列 N 条（默认 20，不设上限）；截断时给总数与实际显示数");
        Console.Error.WriteLine("  --json           单行 JSON（snapshot + items[]；默认 items 是 TreeRow，路径模式每项 found/children）");
        Console.Error.WriteLine("  路径可带 ~（按当前用户主目录展开）；不在快照 / 别卷 / 非盘符 → 该条 found:false + error");
        Console.Error.WriteLine("  试用档（未激活 / 已过期）只许全库最新一份 done 快照");
        return 1;
    }

    private static SnapshotHeader BuildHeader(Store store, long snapshotId)
    {
        var root = store.RootOf(snapshotId);
        var startedAt = store.StartedAtOf(snapshotId) ?? string.Empty;
        var row = store.ListSnapshotRows(root).FirstOrDefault(r => r.Id == snapshotId);
        var mode = row is { Mode.Length: > 0 } ? row.Mode : "normal";
        var engine = row?.Engine ?? string.Empty;
        return new SnapshotHeader(snapshotId, root, startedAt, DashboardExport.StampOf(startedAt), mode, engine);
    }

    private static void AppendHeader(StringBuilder sb, SnapshotHeader h)
    {
        sb.Append("{\"id\":").Append(JsonOut.Int(h.Id))
          .Append(",\"root\":").Append(JsonOut.Quote(h.Root))
          .Append(",\"startedAt\":").Append(JsonOut.Quote(h.StartedAt))
          .Append(",\"stamp\":").Append(JsonOut.Quote(h.Stamp))
          .Append(",\"mode\":").Append(JsonOut.Quote(h.Mode))
          .Append(",\"engine\":").Append(JsonOut.Quote(h.Engine))
          .Append('}');
    }

    private static void WriteRow(DirNode node)
    {
        var app = Dash(node.AppId);
        var cat = Dash(node.CategoryId);
        Console.WriteLine($"{QueryCommands.FmtBytes(node.Alloc),10}  自身 {QueryCommands.FmtBytes(node.SelfAlloc)}"
                          + $"  {app}/{cat}  {PathFold.Fold(node.Path)}");
    }

    private static string Dash(string? value) => string.IsNullOrEmpty(value) ? "—" : value;
}
