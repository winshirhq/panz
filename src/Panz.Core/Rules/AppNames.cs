using System.Collections.Concurrent;
using System.Text;
using Panz.Core.Rules.Fingerprint;

namespace Panz.Core.Rules;

/// <summary>
/// 主体名（应用名）的显示规范化。**入库前统一走这里**：
///   · 中英文之间补一个空格：<c>QQ音乐</c> → <c>QQ 音乐</c>、<c>UU远程</c> → <c>UU 远程</c>、
///     <c>中国建设银行E路护航…</c> → <c>中国建设银行 E 路护航…</c>（已有空格的保持不动）；
///   · 大小写 / 多空格 / 漏空格的手输写法纠正成指纹库里的规范名：<c>Xbox 配件</c>、<c>XBOX配件</c>、
///     <c>Xbox配件</c> 全部归到 <c>XBOX 配件</c>；<c>vscode</c> / <c>VS Code</c> 归到 <c>Visual Studio Code</c>。
///
/// <para>
/// 规范名的来源是 <see cref="Fingerprints.Shared"/> 的 <c>aliases</c> 与 <c>entries[].a</c>：
/// **不受 <c>--no-fingerprint</c> 影响**（那个开关只关条目匹配，不关别名 / 类别关键词 / 名称纠正）。
/// </para>
/// <para>
/// 不在指纹库 / 别名里的名字只做「去多余空白 + 中英文空格」的整理，不猜测它像谁 —— 猜错会把两个不同
/// 应用并成一个，比留一个没加空格的显示名更糟。
/// </para>
/// </summary>
public static class AppNames
{
    /// <summary>内存里的规范名索引；Fingerprints 重建后一起换新。</summary>
    private sealed class Index
    {
        public readonly Dictionary<string, string> Canonical = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Alias = new(StringComparer.Ordinal);
    }

    private static volatile Index? _index;
    private static readonly object Gate = new();
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);

    /// <summary>丢掉缓存（换了外部规则文件之后调用，跟 <see cref="Fingerprints.Invalidate"/> 配对）。</summary>
    public static void Invalidate()
    {
        _index = null;
        Cache.Clear();
    }

    private static Index Load()
    {
        var cached = _index;
        if (cached is not null) return cached;

        lock (Gate)
        {
            if (_index is not null) return _index;
            var db = Fingerprints.Shared;
            var idx = new Index();
            foreach (var name in db.AppNames)
            {
                var key = Fold(name);
                if (key.Length > 0) idx.Canonical.TryAdd(key, name);
            }
            foreach (var pair in db.Aliases)
            {
                var key = Fold(pair.Key);
                if (key.Length == 0 || string.IsNullOrWhiteSpace(pair.Value)) continue;
                // 别名键与规范名撞键时规范名为准（不让外部文件把规范名改歪）
                if (idx.Canonical.TryGetValue(key, out var existing)
                    && !string.Equals(existing, pair.Value, StringComparison.Ordinal))
                    continue;
                idx.Alias.TryAdd(key, pair.Value.Trim());
            }
            return _index = idx;
        }
    }

    /// <summary>主体名的显示形态：整理空白与中英文间距，能对上规范名 / 别名就返回规范名。</summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return name ?? string.Empty;

        var trimmed = Collapse(name);
        if (trimmed.Length == 0) return trimmed;

        if (Cache.TryGetValue(trimmed, out var cached)) return cached;

        var idx = Load();
        var rawKey = Fold(trimmed);
        string result;
        if (idx.Alias.TryGetValue(rawKey, out var aliasHit))
        {
            result = aliasHit;
        }
        else if (idx.Canonical.TryGetValue(rawKey, out var canonicalHit))
        {
            result = canonicalHit;
        }
        else
        {
            var spaced = SpaceCjkLatin(trimmed);
            var spacedKey = Fold(spaced);
            if (idx.Alias.TryGetValue(spacedKey, out aliasHit))
                result = aliasHit;
            else if (idx.Canonical.TryGetValue(spacedKey, out canonicalHit))
                result = canonicalHit;
            else
                result = spaced;
        }

        // 防止无界增长：异常数据源（每行都不同）不会无限吃内存
        if (Cache.Count < 4096) Cache[trimmed] = result;
        return result;
    }

    /// <summary>去首尾空白、把连续空白压成一个空格（不碰全角空格之外的其他字符）。</summary>
    private static string Collapse(string s)
    {
        var sb = new StringBuilder(s.Length);
        var lastSpace = true;
        foreach (var ch in s.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace) sb.Append(' ');
                lastSpace = true;
            }
            else
            {
                sb.Append(ch);
                lastSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    /// <summary>中英文（汉字 ↔ ASCII 字母）相邻处补一个空格；已有空白不动。</summary>
    private static string SpaceCjkLatin(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (i > 0)
            {
                var prev = s[i - 1];
                if ((IsHan(prev) && IsAsciiLetter(c)) || (IsAsciiLetter(prev) && IsHan(c)))
                    sb.Append(' ');
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool IsHan(char c)
        => (c >= '\u3400' && c <= '\u4DBF') || (c >= '\u4E00' && c <= '\u9FFF')
           || (c >= '\uF900' && c <= '\uFAFF');

    private static bool IsAsciiLetter(char c)
        => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    /// <summary>查表用的键：小写 + 空白压成一个空格（保留空格位置，让「有空格 / 没空格」两种写法各存一条）。</summary>
    private static string Fold(string s)
        => Collapse(s).ToLowerInvariant();
}
