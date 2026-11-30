using Panz.Core.Diagnostics;

namespace Panz.App.Platform;

/// <summary>
/// 启动时把 ctfmon 换掉。
///
/// **当前未接入（2026-11-30 撤下）**：`Program.Main` 里的调用已移除，本类保留是为了留一份
/// 可用的实现和它的实测依据。撤下的理由——每次启动都无条件 TerminateProcess，没有门控；
/// 冷启动时 ctfmon 本来就在基线，没有累积可归零，而代价（输入法状态重置、正在组词的字断掉）
/// 是确定的。同日根因已定并修掉（每次 WM_ACTIVATE 后 Post 一次 MoveFocus，见
/// `AppWindow.OnActivated` 与 `WebViewHost.FocusContent`），累积不再发生，这个类没有要恢复
/// 的场景，留着只是存档。
///
/// 为什么当初要做：用户每次从别的窗口切回 Panz，ctfmon 私有堆 +4 MB
/// （实测 25.9 → 30.0），而且**不会自己回收** —— 客户端退出、静置两分钟都不掉。
/// 反复开关累积到阈值就 fail-fast 崩一次，崩的那几秒整个桌面收不到输入。
/// 当时的归因是「每个 controller 计费一次」，这个归因是错的：计费的是 Chromium 窗口自己
/// 收到 WM_SETFOCUS 那一下，和 controller 数量无关。
///
/// 这不是修 bug：新进程照样每次切回再 +4，只是把「累积」变成「每次启动归零」。
/// 崩溃机制、30+ 轮已否清单见 .workbuddy/memory/MEMORY-ctfmon.md。
///
/// 代价：杀掉到系统拉起约 6~14 ms，但那一下输入法状态会重置（正在打的字会断）。
/// 普通权限就够（`Process.Kill()` 对同会话 ctfmon 成功），不需要 Panz.Helper、不需要 UAC。
/// </summary>
internal static class CtfmonReset
{
    /// <summary>
    /// 结束当前会话的 ctfmon，交给系统自己拉起。**任何失败都只记日志，不抛** ——
    /// 输入法重启失败不能连累客户端启动。
    /// </summary>
    public static void TryReset(string reason)
    {
        try
        {
            var sessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId;
            var killed = 0;

            foreach (var p in System.Diagnostics.Process.GetProcessesByName("ctfmon"))
            {
                using (p)
                {
                    // 多用户登录时会有别的会话的 ctfmon，那不是我们的。
                    if (p.SessionId != sessionId) continue;
                    try
                    {
                        p.Kill();
                        killed++;
                    }
                    catch (Exception ex)
                    {
                        ErrorLog.Note("ctfmon", $"{reason}：结束 pid={p.Id} 失败（{ex.GetType().Name}）");
                    }
                }
            }

            ErrorLog.Note("ctfmon", killed > 0
                ? $"{reason}：已结束 {killed} 个 ctfmon，等系统自行拉起"
                : $"{reason}：当前会话没有 ctfmon，跳过");
        }
        catch (Exception ex)
        {
            ErrorLog.Note("ctfmon", $"{reason}：重置出错（{ex.GetType().Name}: {ex.Message}）");
        }
    }
}
