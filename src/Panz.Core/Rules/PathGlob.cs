namespace Panz.Core.Rules;

/// <summary>
/// 通配匹配。对应 PowerShell 的 <c>-like</c>，但**只实现实际用到的那部分**。
///
/// 支持：
///   <c>*</c>  任意长度（含空）
///   <c>?</c>  恰好一个字符
///
/// **不支持** <c>[abc]</c> / <c>[a-z]</c>：PowerShell 的字符类还会做范围与转义，
/// 语义比"看起来的"复杂（例如 <c>[</c> 未闭合时的行为）。当前 61 条 pattern 里
/// 一个都没用到字符类（2026-10-29 实测），所以按普通字符处理。
/// 将来要支持，先写测试固定 PS 侧行为，再照着实现 —— 别凭印象加。
/// </summary>
public static class PathGlob
{
    public static bool IsMatch(ReadOnlySpan<char> input, ReadOnlySpan<char> pattern)
    {
        // 经典双指针回溯：p/s 记录星号位置，失配时回到星号后一格重试。
        // 递归写法在长路径上会爆栈（路径最长 32k），穷举写法是 O(n*m)。
        int s = 0, p = 0, starP = -1, starS = 0;

        while (s < input.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == input[s]))
            {
                s++;
                p++;
                continue;
            }

            if (p < pattern.Length && pattern[p] == '*')
            {
                starP = p;
                starS = s;
                p++;
                continue;
            }

            if (starP >= 0)
            {
                // 上一个星号多吃一个字符，再往后试
                p = starP + 1;
                starS++;
                s = starS;
                continue;
            }

            return false;
        }

        while (p < pattern.Length && pattern[p] == '*')
            p++;

        return p == pattern.Length;
    }

    public static bool IsMatch(string input, string pattern)
        => IsMatch(input.AsSpan(), pattern.AsSpan());
}
