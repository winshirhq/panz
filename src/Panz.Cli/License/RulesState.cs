using Panz.Core;
using Panz.Core.Rules.Derive;
using Panz.Core.Rules.Fingerprint;

namespace Panz.Cli.License;

/// <summary>规则表现况：来源（builtin / external）、内容版本 v、pkg。</summary>
internal sealed record RulesState(string Source, int V, string Pkg)
{
    /// <summary>
    /// 以 Panz.Core 的加载器为准：数据根 <c>rules\</c> 下有合法外部文件就用外部；
    /// 外部解析失败、或外部 <c>pkg</c> 严格旧于内置时回落内置（都算 builtin，和客户端实际读到的保持一致）。
    /// <c>v</c> 取指纹库的条目版本（库里的 <c>v</c> 字段；内置是 1）。
    /// </summary>
    public static RulesState Read()
    {
        try
        {
            var tables = RuleTables.Source;
            var fp = Fingerprints.Shared;
            var external = !string.Equals(tables, "embedded", StringComparison.OrdinalIgnoreCase)
                           || !string.Equals(fp.Source, "embedded", StringComparison.OrdinalIgnoreCase);
            var pkg = !string.IsNullOrWhiteSpace(fp.Pkg) ? fp.Pkg : RuleTables.Pkg;
            return new RulesState(external ? "external" : "builtin", fp.EntryVersion, pkg);
        }
        catch (Exception ex) when (ex is FingerprintLoadException or InvalidOperationException)
        {
            // 内置资源都缺了属于发布事故；status 仍要能打出东西，按内置缺省报
            return new RulesState("builtin", 1, "unknown");
        }
    }
}

/// <summary><c>rules status</c>：本地规则文件落点与来源（不联网）。</summary>
internal static class RulesStatus
{
    public static readonly string[] Files = ["rule-tables.json", "fingerprints.json"];

    public sealed record FileEntry(string Name, bool Exists, long Bytes);

    public static (RulesState State, string Dir, IReadOnlyList<FileEntry> Files) Read()
    {
        var state = RulesState.Read();
        var dir = AppPaths.RulesDir;
        var files = new List<FileEntry>();
        foreach (var name in Files)
        {
            var path = Path.Combine(dir, name);
            var exists = File.Exists(path);
            files.Add(new FileEntry(name, exists, exists ? new FileInfo(path).Length : 0));
        }
        return (state, dir, files);
    }
}
