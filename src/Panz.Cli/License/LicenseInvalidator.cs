namespace Panz.Cli.License;

/// <summary>
/// 联网时收到「本地许可已失效」类错误码 → 清本地许可（<c>LICENSE</c> 的 <c>license=null</c>）。
///
/// 口径（需求 2026-12-19-license-short-code §2.4）：
///   · 要清：<c>LICENSE_DEVICE_MISMATCH</c>、<c>LICENSE_NOT_ACTIVATED</c>、<c>LICENSE_DEACTIVATED</c>、<c>LICENSE_INVALID</c>；
///   · 不清：<c>LICENSE_EXPIRED</c>（要保留本地许可才能显示「已过期」、才能 deactivate 或填新码）、
///     <c>RATE_LIMITED</c>、<c>SERVER_BUSY</c>、<c>NETWORK</c> / 超时 / 坏响应；
///   · 普通文本模式在 stderr 打一行提示，不改退出码；<c>--json</c> / <c>--out</c> 下（<c>silent</c>）只静默清、不打印。
///   · 只改本地许可，不碰 <c>rules.appliedVersion</c> / <c>check.at</c>。
/// </summary>
internal static class LicenseInvalidator
{
    public static bool ShouldClear(string? code)
        => code is "LICENSE_DEVICE_MISMATCH" or "LICENSE_NOT_ACTIVATED" or "LICENSE_DEACTIVATED" or "LICENSE_INVALID";

    /// <summary>清本地许可并写盘。返回（是否真的清了，保存错误或 null）。</summary>
    public static (bool Cleared, string? SaveError) Clear(CliConfig cfg, string code, string? serverMessage, bool silent)
    {
        if (!ShouldClear(code) || cfg.License is null)
            return (false, null);

        cfg.License = null;
        var saveError = cfg.Save();

        if (!silent)
        {
            var detail = string.IsNullOrWhiteSpace(serverMessage) ? code : serverMessage!.Trim();
            Console.Error.WriteLine($"提示：激活状态已失效（{detail}），本机许可已清除，请重新激活。");
            if (saveError is not null)
                Console.Error.WriteLine("提示：清除本地许可写盘失败：" + saveError);
        }

        return (saveError is null, saveError);
    }
}
