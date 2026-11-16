using System.Globalization;
using System.Text;

namespace Panz.App.Platform;

/// <summary>
/// 手写 JSON 片段。
///
/// **为什么不用 <c>JsonNode.ToJsonString()</c>**：NativeAOT 下 System.Text.Json 的
/// 反射序列化被裁掉了，`JsonNode.ToJsonString()` 会在运行时抛
/// <c>JsonTypeInfo metadata for type 'System.String' was not provided</c> ——
/// 而且抛的时候数据往往已经写进库了，表现成「界面没反应但库变了」。
/// 项目里 DashboardExport 那套字符串拼接也是同一个原因。
///
/// 解析（<c>JsonNode.Parse</c>）不受影响，那边继续用。
/// </summary>
internal static class JsonText
{
    /// <summary>带引号并转义的 JSON 字符串字面量。非 ASCII 原样输出（UTF-8 没问题）。</summary>
    public static string Quote(string? value)
    {
        if (value is null)
            return "null";

        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20)
                        sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(ch);
                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    public static string Bool(bool value) => value ? "true" : "false";

    public static string Int(long value) => value.ToString(CultureInfo.InvariantCulture);
}
