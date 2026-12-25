using System.Globalization;
using System.Text;

namespace Panz.Cli.Util;

/// <summary>手写 JSON 的小工具。AOT 下不靠反射序列化，--json 输出保持紧凑、可预测。</summary>
internal static class JsonOut
{
    public static string Quote(string? s)
    {
        if (s is null) return "null";
        var sb = new StringBuilder(s.Length + 8);
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    public static string Bool(bool b) => b ? "true" : "false";
    public static string Int(long n) => n.ToString(CultureInfo.InvariantCulture);
    public static string NullableInt(long? n) => n is null ? "null" : Int(n.Value);
}

/// <summary>路径显示折叠：家目录前缀换成 <c>~</c>。只影响显示，不影响查询 / 落盘。</summary>
internal static class PathFold
{
    public static string Fold(string path) => Fold(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public static string Fold(string path, string? home)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(home))
            return path;

        var h = home.TrimEnd('\\', '/');
        if (path.Length < h.Length) return path;
        if (!path.StartsWith(h, StringComparison.OrdinalIgnoreCase)) return path;
        if (path.Length == h.Length) return "~";
        var next = path[h.Length];
        return next is '\\' or '/' ? "~" + path[h.Length..] : path;
    }
}

/// <summary>新命令的参数读取（和 Program 里的 OptionValue 同义，但带索引与默认值）。</summary>
internal static class Args
{
    public static string? Option(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == name)
                return args[i + 1];
        return null;
    }

    public static bool HasFlag(string[] args, string name)
        => Array.IndexOf(args, name) >= 0;

    public static int IntOption(string[] args, string name, int fallback, int min, int max)
    {
        var raw = Option(args, name);
        if (raw is null || !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            return fallback;
        return Math.Clamp(n, min, max);
    }
}
