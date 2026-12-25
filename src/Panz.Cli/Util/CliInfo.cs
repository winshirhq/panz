using Panz.Cli.License;

namespace Panz.Cli.Util;

/// <summary>当前 CLI 的身份信息（版本号）。</summary>
internal static class CliInfo
{
    public static string Version
    {
        get
        {
            var v = typeof(CliInfo).Assembly.GetName().Version;
            return v is null ? "0.0.0" : $"{Math.Max(0, v.Major)}.{Math.Max(0, v.Minor)}.{Math.Max(0, v.Build)}";
        }
    }

    /// <summary><paramref name="candidate"/> 是否比 <paramref name="current"/> 新（解析不了按不比）。</summary>
    public static bool IsNewer(string? candidate, string current)
    {
        if (!ClientVersionGate.TryParseVersion(candidate, out var c)) return false;
        if (!ClientVersionGate.TryParseVersion(current, out var cur)) return false;
        return c > cur;
    }
}
