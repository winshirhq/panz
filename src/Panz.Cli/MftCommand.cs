using System.Diagnostics;
using System.Text;
using Panz.Core.Scan;
using Panz.Core.Scan.Mft;

namespace Panz.Cli;

/// <summary>
/// <c>panzcli mft &lt;卷根&gt;</c> —— 只跑 MFT 采集器，不落库。
///
/// 用途：A/B 对账的参考实现入口。和 <c>scan</c> 同口径（同一个 <see cref="ScanRequest"/>），
/// 区别只在真正落库那一段被换成打印 / 导出，方便逐目录和快照比。
///
/// 需要管理员：读 <c>\\.\X:</c> 时普通权限会被拒。
/// </summary>
internal static class MftCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var root = "C:\\";
        var minKb = 1024L;
        string? dumpPath = null;
        var top = 15;
        var debugFiles = false;
        var sawRoot = false;
        string? debugName = null;
        string? debugDir = null;
        var showOrphans = false;
        var audit = false;
        long? debugRecord = null;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--min-kb" when i + 1 < args.Length:
                    long.TryParse(args[++i], out minKb);
                    break;
                case "--dump" when i + 1 < args.Length:
                    dumpPath = args[++i];
                    break;
                case "--top" when i + 1 < args.Length:
                    int.TryParse(args[++i], out top);
                    break;
                case "--debug-files":
                    debugFiles = true;
                    break;
                case "--debug-name" when i + 1 < args.Length:
                    debugName = args[++i];
                    break;
                case "--orphans":
                    showOrphans = true;
                    break;
                case "--audit":
                    audit = true;
                    break;
                case "--debug-dir" when i + 1 < args.Length:
                    debugDir = args[++i];
                    break;
                case "--debug-record" when i + 1 < args.Length:
                    if (long.TryParse(args[++i], out var rn))
                        debugRecord = rn;
                    break;
                // 全局选项（Program 顶层已消费），这里只把值跳过 ——
                // 不跳的话 `--out x` 的 x 会被 default 分支当成卷根（2026-12-07 踩过：
                // 卷被解析成 mft_F.txt 的路径，扫的其实是 C 盘）。
                case "--out" or "--data-dir" when i + 1 < args.Length:
                    i++;
                    break;
                case "-h" or "--help":
                    PrintUsage();
                    return 0;
                default:
                    if (!sawRoot && !args[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        root = args[i];
                        sawRoot = true;
                    }
                    break;
            }
        }

        root = root.Replace('/', '\\').TrimEnd('\\') + "\\";

        var scanner = new MftScanner
        {
            DebugFiles = debugFiles,
            DebugRecordName = debugName,
            DebugDirPath = debugDir,
            DebugRecordNumber = debugRecord,
            Audit = audit,
        };
        var request = new ScanRequest
        {
            Volume = new VolumeTarget { Root = root, FileSystem = "NTFS" },
            Mode = ScanMode.Elevated,
            MinSizeBytes = minKb * 1024,
            CloudRoots = CloudRoots.Detect(root),
        };

        if (!scanner.CanHandle(request.Volume, request.Mode))
        {
            Console.Error.WriteLine($"MFT 不支持 {root}（需要提权 + NTFS）");
            return 3;
        }

        // VSS 先采：拿不到值（-1）就不用它 —— Inject 会跳过，SVI 照常留在树里。
        var shadow = VolumeShadow.Measure(root);
        // MFT 直读 SVI，不走注入；SviCoveredByVss 只对 NtQuery 有意义。

        var total = Stopwatch.StartNew();
        var dirs = new List<DirRec>(1 << 16);

        try
        {
            await foreach (var record in scanner.ScanAsync(request, CancellationToken.None))
                dirs.Add(record);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"扫描失败：{ex.GetType().Name}: {ex.Message}");
            return 4;
        }

        total.Stop();

        if (scanner.Engine != "mft")
        {
            Console.Error.WriteLine($"MFT 不可用，已回退到 {scanner.Engine}：{scanner.LastNote}");
            return 5;
        }

        var rootRec = dirs.Count > 0 ? dirs[0] : default;

        Console.WriteLine($"卷            {root}");
        Console.WriteLine($"引擎          {scanner.Engine}");
        Console.WriteLine($"诊断          {scanner.LastNote}");
        Console.WriteLine($"耗时          {total.Elapsed.TotalMilliseconds:F0} ms");
        if (scanner.LastTimings is { } t)
            Console.WriteLine($"分阶段        {t}");
        Console.WriteLine($"目录          {dirs.Count:N0}");
        Console.WriteLine($"文件          {rootRec.FileCount:N0}");
        Console.WriteLine($"占用(含链接)  {rootRec.Alloc:N0}");
        Console.WriteLine($"硬链接        {rootRec.Link:N0}");
        Console.WriteLine($"占用(去重)    {rootRec.UniqueAlloc:N0}");
        Console.WriteLine($"逻辑大小      {rootRec.Size:N0}");
        Console.WriteLine($"云端占位      {rootRec.CloudBytes:N0}");
        Console.WriteLine($"卷影          {shadow.Used}（{(shadow.Used >= 0 ? "已覆盖 SVI" : "未采到")}）");

        Console.WriteLine();
        Console.WriteLine($"占用 Top {top}（按去重占用）");
        foreach (var d in dirs.OrderByDescending(static x => x.UniqueAlloc).Take(top))
            Console.WriteLine($"  {d.UniqueAlloc,15:N0}  {d.FileCount,9:N0}  {d.Path}");

        if (scanner.LastDebugRecordDumps.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"记录属性 dump（匹配 \"{debugName}\"）");
            foreach (var d in scanner.LastDebugRecordDumps)
                Console.WriteLine(d);
        }

        if (scanner.LastAuditLines.Count > 0)
        {
            Console.WriteLine();
            foreach (var line in scanner.LastAuditLines)
                Console.WriteLine(line);
        }

        if (showOrphans)
        {
            Console.WriteLine();
            Console.WriteLine($"孤儿目录（{scanner.LastOrphanLines.Count} 条，最多列 200）");
            foreach (var line in scanner.LastOrphanLines)
                Console.WriteLine("  " + line);
        }

        if (scanner.LastDebugRecordLines.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("单记录对照");
            foreach (var line in scanner.LastDebugRecordLines)
                Console.WriteLine("  " + line);
        }

        if (scanner.LastDebugDirLines.Count > 0)
        {
            Console.WriteLine();
            foreach (var line in scanner.LastDebugDirLines)
                Console.WriteLine(line);
        }

        if (debugFiles && scanner.LastDebugLines.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("卷根直属文件（解析结果）");
            foreach (var line in scanner.LastDebugLines)
                Console.WriteLine("  " + line);
        }

        if (dumpPath is not null)
        {
            WriteDump(dumpPath, dirs);
            Console.WriteLine();
            Console.WriteLine($"已导出 {dirs.Count:N0} 行 → {dumpPath}");
        }

        return 0;
    }

    /// <summary>
    /// 一行一个目录，字段固定，给对账脚本直接读。
    /// **不要在这里做格式化**（不要千分位、不要取整）—— 对账要字节级比。
    /// </summary>
    private static void WriteDump(string path, List<DirRec> dirs)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var writer = new StreamWriter(path, append: false, new UTF8Encoding(false));
        writer.WriteLine("path\talloc\tlink\tsize\tfiles\tcloud\tself_alloc\tself_size");

        foreach (var d in dirs)
        {
            writer.Write(d.Path);
            writer.Write('\t');
            writer.Write(d.Alloc);
            writer.Write('\t');
            writer.Write(d.Link);
            writer.Write('\t');
            writer.Write(d.Size);
            writer.Write('\t');
            writer.Write(d.FileCount);
            writer.Write('\t');
            writer.Write(d.CloudBytes);
            writer.Write('\t');
            writer.Write(d.SelfAlloc);
            writer.Write('\t');
            writer.Write(d.SelfSize);
            writer.Write('\n');
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            用法: panzcli mft <卷根> [选项]

              --min-kb <n>   目录进结果的门槛（逻辑大小），默认 1024；0 = 不过滤
              --dump <path>  把目录行导出成 TSV（path/alloc/link/size/files/cloud/...）
              --top <n>      打印占用前 n 个目录，默认 15
              --debug-files  打印卷根直属文件的解析结果（name / size / alloc / 属性位）
              --orphans      打印孤儿目录明细（父链断在哪）
              --audit        审计：把「已用里没进树」的字节按归属拆开

            需要管理员权限。非 NTFS 或未提权会回退到 NtQuery 并返回退出码 5。
            """);
    }
}
