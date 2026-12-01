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

    /// <summary>
    /// 父窗口的位置或尺寸变了。窗口型 controller 下 WebView 有自己的子窗口、跟着父窗口走，
    /// 宿主不用管；visual hosting 下它没有可跟随的窗口，**必须由宿主通报**，
    /// 否则它内部的坐标缓存（IME 候选框、页面内下拉、上下文菜单的落点）会停在旧值上。
    /// </summary>
    void ParentMoved();

    /// <summary>
    /// 窗口换到另一块显示器，DPI 变了。visual hosting 下 WebView 检测不到这个变化，
    /// 缩放比会停在旧值（表现和启动时没设过一样：整页按 1.0 排版）。
    /// </summary>
    void DpiChanged(IntPtr parentWindow);

    /// <summary>
    /// 「窗口刚动过」。visual hosting 下 Chromium 的 TSF 文本存储会因此失锚（候选框贴到
    /// 客户区左上角），需要页面侧对当前可编辑元素做一次重锚才能恢复。宿主只管通报时机。
    /// </summary>
    void ImeArm(bool force);
}
