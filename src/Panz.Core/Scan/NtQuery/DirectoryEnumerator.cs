namespace Panz.Core.Scan.NtQuery;

/// <summary>枚举出来的单个目录项。字段直接对应 <c>FILE_ID_FULL_DIR_INFORMATION</c>。</summary>
internal ref struct DirEntry
{
    public uint Attributes;

    /// <summary>逻辑大小（EndOfFile）。</summary>
    public long EndOfFile;

    /// <summary>目录枚举给出的分配大小。⚠️ WOF/Compact 压缩文件这里可能是 0，不可轻信。</summary>
    public long AllocationSize;

    /// <summary>NTFS 文件 ID。同一 ID 出现多次即硬链接。</summary>
    public ulong FileId;

    /// <summary>文件名（不含路径）。span 指向枚举缓冲区，下次 MoveNext 后失效。</summary>
    public ReadOnlySpan<char> Name;
}

/// <summary>
/// 单个目录的枚举器。<c>NtQueryDirectoryFile</c> 一次返回一批，这里按链表逐条走。
///
/// 缓冲区由调用方持有并复用 —— 一次全盘扫描是 8 万个目录，每个目录都 <c>AllocHGlobal(128 KB)</c>
/// 会直接把扫描拖成分钟级。
/// </summary>
internal sealed unsafe class DirectoryEnumerator : IDisposable
{
    private readonly IntPtr _handle;
    private readonly byte* _buffer;
    private readonly int _bufferSize;
    private readonly long _indexAlloc;
    private IntPtr _bufferPtr;

    private int _offset;
    private int _returned;
    private bool _exhausted;

    private DirectoryEnumerator(IntPtr handle, IntPtr buffer, int bufferSize, long indexAlloc)
    {
        _handle = handle;
        _bufferPtr = buffer;
        _buffer = (byte*)buffer;
        _bufferSize = bufferSize;
        _indexAlloc = indexAlloc;
    }

    /// <summary>
    /// 这个目录自己的 <c>$INDEX_ALLOCATION</c> 大小（B 树索引块）。
    ///
    /// 不能取枚举条目里的 AllocationSize —— NTFS 对目录报的是 <c>$DATA</c> 的分配量，
    /// 而目录的 <c>$DATA</c> 是空的，实测（2026-12-07）所有目录条目都返回 0；
    /// 句柄的 <c>FILE_STANDARD_INFO</c> 才给索引块（空目录 0、400 个文件的目录 98,304、
    /// System32 1,048,576）。句柄本来就已经打开、也带了 FILE_READ_ATTRIBUTES，
    /// 这里只多一次 NtQueryInformationFile，不需要重新解析路径。
    /// </summary>
    public long IndexAllocBytes => _indexAlloc;

    /// <summary>
    /// 打开目录。失败时 <paramref name="accessDenied"/> 为 true 表示被 ACL 挡住（要记 denied），
    /// false 表示是别的原因（路径不存在、重解析点等），两者在统计上含义不同。
    /// </summary>
    public static DirectoryEnumerator? TryOpen(string path, IntPtr buffer, out bool accessDenied)
    {
        accessDenied = false;

        var handle = NtNative.CreateFileW(
            NtNative.ToLongPath(path),
            NtNative.FileListDirectory | NtNative.FileReadAttributes | NtNative.Synchronize,
            NtNative.ShareAll,
            IntPtr.Zero,
            NtNative.OpenExisting,
            NtNative.FileFlagBackupSemantics,
            IntPtr.Zero);

        if (handle == NtNative.InvalidHandle)
        {
            var err = Marshal.GetLastWin32Error();
            // 5 = ERROR_ACCESS_DENIED。目录不存在之类的错误不该记成 denied。
            accessDenied = err == 5;
            return null;
        }

        return new DirectoryEnumerator(handle, buffer, NtNative.DirectoryBufferSize, QueryIndexAlloc(handle));
    }

    /// <summary>
    /// 句柄的分配量 = 目录的索引块大小（目录没有 $DATA，这个字段只可能是索引）。
    /// 查询失败按 0 处理：少报一个目录的 4 KB 比让整次扫描失败强。
    /// </summary>
    private static long QueryIndexAlloc(IntPtr handle)
    {
        var buf = stackalloc byte[24];   // FILE_STANDARD_INFO 实长 24（两个 LARGE_INTEGER + 4 + 1 + 1 + 补位）
        return NtNative.GetFileInformationByHandleEx(handle, NtNative.FileStandardInfo, (IntPtr)buf, 24)
            ? *(long*)buf
            : 0;
    }

    public bool MoveNext(out DirEntry entry)
    {
        entry = default;

        while (true)
        {
            if (_offset < _returned)
            {
                var off = _offset;
                var next = *(int*)(_buffer + off);

                var nameLength = *(int*)(_buffer + off + NtNative.OffsetFileNameLength);
                var name = new ReadOnlySpan<char>(
                    _buffer + off + NtNative.OffsetFileName, nameLength / 2);

                _offset = next == 0 ? _returned : off + next;

                // . 和 .. 不是真实条目
                if (IsDotEntry(name))
                    continue;

                entry = new DirEntry
                {
                    Attributes = *(uint*)(_buffer + off + NtNative.OffsetFileAttributes),
                    EndOfFile = *(long*)(_buffer + off + NtNative.OffsetEndOfFile),
                    AllocationSize = *(long*)(_buffer + off + NtNative.OffsetAllocationSize),
                    FileId = *(ulong*)(_buffer + off + NtNative.OffsetFileId),
                    Name = name,
                };
                return true;
            }

            if (_exhausted)
                return false;

            // 取下一批。首次 RestartScan=1，之后 0。
            var status = NtNative.NtQueryDirectoryFile(
                _handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                out var iosb, _bufferPtr, (uint)_bufferSize,
                NtNative.FileIdFullDirectoryInformation, 0, IntPtr.Zero,
                (byte)(_returned == 0 && _offset == 0 ? 1 : 0));

            if (status != 0)
            {
                // 0x8000001A = STATUS_NO_MORE_FILES，正常结束；其它状态码也一并收摊，
                // 单个目录读失败不该让整次扫描崩掉。
                _exhausted = true;
                return false;
            }

            _offset = 0;
            _returned = (int)iosb.Information;

            if (_returned <= 0)
            {
                _exhausted = true;
                return false;
            }
        }
    }

    private static bool IsDotEntry(ReadOnlySpan<char> name)
        => name.Length switch
        {
            1 => name[0] == '.',
            2 => name[0] == '.' && name[1] == '.',
            _ => false,
        };

    public void Dispose()
    {
        if (_handle != NtNative.InvalidHandle && _handle != IntPtr.Zero)
            NtNative.CloseHandle(_handle);
    }
}
