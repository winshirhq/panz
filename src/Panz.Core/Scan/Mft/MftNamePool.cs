namespace Panz.Core.Scan.Mft;

/// <summary>
/// 文件名池。一次扫描要存上百万个名字，每个 <see cref="string"/> 一次分配会让 GC 成为瓶颈，
/// 所以统一放进一个 <see cref="char"/> 数组，调用方只拿 (offset, length)。
///
/// 只在单线程的解析阶段写入；读出（拼路径）也在这条线程上，不加锁。
/// </summary>
internal sealed class MftNamePool
{
    private char[] _buf;
    private int _length;

    public MftNamePool(int initialCapacity = 1 << 22)
    {
        _buf = new char[Math.Max(initialCapacity, 1024)];
    }

    public int Count => _length;

    /// <summary>追加一段名字，返回起始下标（字符为单位）。</summary>
    public int Add(ReadOnlySpan<char> value)
    {
        if (_length + value.Length > _buf.Length)
            Grow(_length + value.Length);

        var offset = _length;
        value.CopyTo(_buf.AsSpan(offset));
        _length += value.Length;
        return offset;
    }

    public ReadOnlySpan<char> Slice(int offset, int length)
    {
        if ((uint)offset > (uint)_length || offset + length > _length)
            return ReadOnlySpan<char>.Empty;

        return new ReadOnlySpan<char>(_buf, offset, length);
    }

    private void Grow(int needed)
    {
        var size = _buf.Length;
        while (size < needed)
            size <<= 1;

        Array.Resize(ref _buf, size);
    }
}
