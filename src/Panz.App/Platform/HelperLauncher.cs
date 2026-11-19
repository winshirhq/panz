using System.Runtime.InteropServices;

namespace Panz.App.Platform;

/// <summary>
/// 拉起提权 Helper（ADR-003 §1）。用 <c>ShellExecuteEx(runas)</c> 触发 UAC，一次扫描只弹一次。
///
/// 不等待 Helper 结束：Helper 是「用完即退」，主程序靠 watermark 轮询 <c>snapshots.status</c>
/// （running → done）拿结果（ADR-003 §2 数据面走 SQLite，不走 IPC）。
///
/// UAC 被拒（用户点「否」）返回 <see cref="LaunchResult.Cancelled"/>，调用方走降级路径
/// （以当前权限直接跑同一套扫描，mode=degraded）。
/// </summary>
internal static class HelperLauncher
{
    public enum LaunchResult
    {
        /// <summary>Helper 已启动（UAC 通过）。</summary>
        Success,
        /// <summary>UAC 被用户取消（ERROR_CANCELLED = 1223）。</summary>
        Cancelled,
        /// <summary>其他失败（Helper 不存在、策略禁止提权等）。</summary>
        Failed,
    }

    private const int SEE_MASK_NOCLOSEPROCESS = 0x40;
    private const int SW_HIDE = 0;
    private const int ERROR_CANCELLED = 1223;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFOW
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteExW(ref SHELLEXECUTEINFOW lpExecInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    /// <summary>
    /// 以 runas 拉起 Helper。不等待其结束。
    /// <paramref name="processHandle"/> 是 Helper 的进程句柄（失败时为 <see cref="IntPtr.Zero"/>），
    /// 由调用方负责 <see cref="Release"/>。留着它是为了判断「进程已退出但没产出结果」——
    /// 只看快照表的话，Helper 启动即崩会表现为界面永远「扫描中」。
    /// </summary>
    public static LaunchResult Launch(string helperPath, string arguments, out IntPtr processHandle)
    {
        processHandle = IntPtr.Zero;

        var sei = new SHELLEXECUTEINFOW
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFOW>(),
            fMask = SEE_MASK_NOCLOSEPROCESS,
            lpVerb = "runas",
            lpFile = helperPath,
            lpParameters = arguments,
            nShow = SW_HIDE,
        };

        if (ShellExecuteExW(ref sei))
        {
            processHandle = sei.hProcess;
            return LaunchResult.Success;
        }

        var error = Marshal.GetLastWin32Error();
        return error == ERROR_CANCELLED ? LaunchResult.Cancelled : LaunchResult.Failed;
    }

    /// <summary>零超时等一次：true = 进程已经退出。</summary>
    public static bool HasExited(IntPtr processHandle)
        => processHandle != IntPtr.Zero && WaitForSingleObject(processHandle, 0) == 0;

    /// <summary>
    /// 已经退出的进程的退出码；还活着 / 拿不到时返回 null。
    /// 只为区分「撞上另一个任务（7）」和「自己崩了」—— 两者的提示文案不能一样。
    /// </summary>
    public static int? ExitCode(IntPtr processHandle)
    {
        if (processHandle == IntPtr.Zero) { return null; }
        if (!GetExitCodeProcess(processHandle, out var code)) { return null; }
        return code == StillActive ? null : (int)code;
    }

    private const uint StillActive = 259;    // STILL_ACTIVE

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    /// <summary>关闭句柄。必须和 <see cref="Launch"/> 成对出现，否则泄漏一个内核句柄。</summary>
    public static void Release(IntPtr processHandle)
    {
        if (processHandle != IntPtr.Zero)
            CloseHandle(processHandle);
    }
}
