namespace Panz.App.Platform;

/// <summary>
/// 宿主窗口要转给 WebView 的鼠标动作。**刻意不暴露 <c>COREWEBVIEW2_*</c>** ——
/// <c>AppWindow</c> 不该知道 WebView2 的存在（ADR-001：只许 <c>WebViewHost</c> 引那个命名空间）。
/// </summary>
internal enum HostMouseKind
{
    Move,
    LeftDown,
    LeftUp,
    RightDown,
    RightUp,
    Wheel,
    Leave,
}

/// <summary>
/// 宿主窗口把「落在客户区上的交互」交给 WebView 的通道。
///
/// 为什么需要：换成 composition（visual hosting）之后 WebView 不再有自己的子窗口
/// （2026-12-01，为了根治 ctfmon 累积，见 MEMORY-ctfmon.md §12），鼠标落在宿主窗口上，
/// 必须由宿主转发给 <c>ICoreWebView2CompositionController::SendMouseInput</c>。
/// 同样，页面里 <c>app-region:drag</c> 标出来的区域也要靠宿主在 WM_NCHITTEST 里问 WebView。
/// </summary>
internal interface IHostInput
{
    /// <summary>转发鼠标。坐标是客户区物理像素（和 controller.Bounds 同一坐标系）。</summary>
    void HostMouse(HostMouseKind kind, int x, int y, int wheelDelta);

    /// <summary>页面当前要的光标；<see cref="IntPtr.Zero"/> 表示没意见（走宿主默认）。</summary>
    IntPtr CurrentCursor();

    /// <summary>
    /// 该点属于 WebView 的哪个非客户区，返回 <c>COREWEBVIEW2_NON_CLIENT_REGION_KIND</c> 的数值；
    /// 拿不到时返回 -1。宿主据此回答 WM_NCHITTEST（2 = Caption，用来拖动窗口）。
    /// </summary>
    int NonClientRegion(int x, int y);
}
