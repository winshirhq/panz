using System.Text;

namespace Panz.Core.Store;

/// <summary>
/// 往已有的 <see cref="StringBuilder"/> 里写 JSON 字符串字面量（带引号，按需转义）。
///
/// 和「先 new 一个小 StringBuilder、转义完再 ToString、再 Append 到大串上」相比：
/// 每条字符串少两次分配和一次整串复制。dirs 那一段 8.2 万条路径（平均一百多字符，
/// 中文目录名不少），实测省 80–100 ms（2026-11-09）。
///
/// 实现上把「不用转义的连续段」整段 <c>Append(value, start, len)</c>，不逐字符 Append ——
/// 路径里几乎每个反斜杠都要转义，逐字符调用反而更慢。
/// </summary>
internal static class JsonWrite
{
    public static void AppendQuoted(StringBuilder sb, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            sb.Append("\"\"");
            return;
        }

        sb.Append('"');

        var start = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            var escaped = ch switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => null,
            };

            // 普通字符（>= 0x20 且不用转义）留在连续段里，一次 Append 带过
            if (escaped is null && ch >= 0x20)
                continue;

            if (i > start) sb.Append(value, start, i - start);
            if (escaped is not null) sb.Append(escaped);
            else sb.Append("\\u").Append(((int)ch).ToString("x4"));
            start = i + 1;
        }

        if (start < value.Length) sb.Append(value, start, value.Length - start);
        sb.Append('"');
    }
}
