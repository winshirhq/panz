namespace Panz.Core.Llm;

/// <summary>
/// 取证工具的路径白名单。**这是整层唯一的安全边界**，别的都能商量，这条不能松。
///
/// 允许的范围只有三处：
///   · 待复核路径本身
///   · 它的子树
///   · 它的**父目录**（只到父这一层 —— 判 wide / split 要列同级兄弟，但不需要读兄弟的子树）
///
/// 为什么卡这么死：这些工具是交给远程模型的，模型可以（也会）编出一个路径。
/// 白名单一松，一次幻觉调用就能把 <c>C:\Users\xxx\Documents</c> 的文件名发到网上。
/// 拒绝的时候要说清楚「允许的范围是什么」，否则模型会反复撞墙。
/// </summary>
public sealed class PathGuard
{
    private readonly string _target;   // 归一化：小写、反斜杠、无尾斜杠

    public PathGuard(string pendingPath)
    {
        _target = Normalize(pendingPath) ?? throw new ArgumentException("待复核路径为空", nameof(pendingPath));
    }

    /// <summary>允许访问的根（归一化后的待复核路径）。</summary>
    public string Target => _target;

    /// <summary>父目录；卷根（<c>c:</c>）没有父目录，返回空串。</summary>
    public string Parent
    {
        get
        {
            var cut = _target.LastIndexOf('\\');
            if (cut < 0) return string.Empty;        // 已经是卷根 c:
            if (cut == 2) return _target[..2];       // c:\users → c:\ 的归一化形式是 "c:"
            return _target[..cut];
        }
    }

    /// <summary>
    /// 判定并归一化。<paramref name="reason"/> 只在拒绝时有值，且要能直接喂给模型看。
    /// </summary>
    public bool Allows(string? path, out string normalized, out string reason)
    {
        normalized = string.Empty;
        reason = string.Empty;

        if (string.IsNullOrWhiteSpace(path))
        {
            reason = "路径为空";
            return false;
        }

        var p = Normalize(path);
        if (p is null)
        {
            reason = "不是绝对路径（要形如 c:\\folder）";
            return false;
        }

        normalized = p;

        if (string.Equals(p, _target, StringComparison.Ordinal))
            return true;

        if (p.StartsWith(_target + "\\", StringComparison.Ordinal))
            return true;

        // 父目录本身可以列（看同级兄弟），但父的子树里、待复核目录之外的东西不行
        var parent = Parent;
        if (parent.Length > 0 && string.Equals(p, parent, StringComparison.Ordinal))
            return true;

        reason = $"超出取证范围：只能访问 {_target} 本身、它的子树，以及父目录 {(parent.Length > 0 ? parent : "（无）")}";
        return false;
    }

    /// <summary>
    /// 归一化：去引号、去空白、斜杠转反斜杠、小写、去尾部分隔符、折叠重复分隔符。
    /// 不是绝对路径（没有 <c>x:</c> 前缀）时返回 null —— 相对路径能借工作目录跳出白名单。
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (path is null) return null;

        var s = path.Trim().Trim('"', '\'');
        if (s.Length == 0) return null;

        // 拒绝任何形式的 ..（归一化之前判断，别指望后面的字符串比较兜住）
        if (s.Contains("..", StringComparison.Ordinal)) return null;

        s = s.Replace('/', '\\');

        // 折叠重复反斜杠（保留开头的 \\ 只有 UNC，这里直接拒）
        while (s.Contains("\\\\", StringComparison.Ordinal))
            s = s.Replace("\\\\", "\\", StringComparison.Ordinal);

        s = s.ToLowerInvariant();

        if (s.Length >= 2 && s[1] == ':')
        {
            // c: / c:\ / c:\path\ → c / c: / c:\path
            if (s.Length == 2) return s;
            while (s.Length > 3 && s.EndsWith('\\')) s = s[..^1];
            return s.Length == 3 && s[2] == '\\' ? s[..2] : s;
        }

        return null;   // UNC / 相对路径一律不认
    }
}
