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
    MiddleDown,
    MiddleUp,
    Wheel,
    Leave,
}

/// <summary>
/// 宿主事件发生时**正按着**的鼠标键 / 修饰键。刻意不用 WebView2 的
/// <c>COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS</c>：位值不一样（Win32 的 MK_* 和它不同），
/// 而且 <c>AppWindow</c> 不该知道 WebView2（ADR-001）。转换在 <c>WebViewHost</c> 里做。
/// </summary>
[Flags]
internal enum HostMouseModifiers
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 4,
    Shift = 8,
    Control = 16,
}

/// <summary>指针（触摸 / 笔）事件类型。和 <c>COREWEBVIEW2_POINTER_EVENT_KIND_*</c> 一一对应。</summary>
internal enum HostPointerKind
{
    Down,
    Update,
    Up,
    Enter,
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
    /// <summary>
    /// 转发鼠标。坐标是客户区物理像素（和 controller.Bounds 同一坐标系）。
    ///
    /// <paramref name="modifiers"/> 是**事件发生时仍按着**的键，必须如实传 ——
    /// 它对应 WebView2 的 <c>virtualKeys</c>，也是 Chromium 判断「这是拖动还是单纯移动」
    /// 的唯一依据。漏了它，滚动条拇指、文本拖选这类「按住 + 移动」全都做不了
    /// （2026-12-03 报的「滚动条拖不动」就是这里恒传 NONE）。
    /// </summary>
    void HostMouse(HostMouseKind kind, int x, int y, HostMouseModifiers modifiers, int wheelDelta);

    /// <summary>
    /// 转发触摸 / 笔。坐标是客户区物理像素。
    ///
    /// **触摸不能走鼠标那条路**：不处理 <c>WM_POINTER*</c> 时，系统会把触点提升成一条
    /// 合成的 <c>WM_LBUTTONDOWN</c>，手指一动提升立刻取消（它判定成滑动手势），
    /// 表现就是「点得动、拖不动、页面也不会跟着手指滚」。
    /// 交给 Chromium 的指针通道，滚动、惯性、双指缩放才是它自己的行为。
    /// </summary>
    void HostPointer(HostPointerKind kind, uint pointerId, int x, int y);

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
    ///
    /// <paramref name="force"/> 为 false 时做 80ms 节流 —— 拖动窗口时 WM_MOVE 每帧一条。
    /// 松手（WM_EXITSIZEMOVE）那一下传 true。
    /// </summary>
    void ParentMoved(bool force);

    /// <summary>
    /// 窗口换到另一块显示器，DPI 变了。visual hosting 下 WebView 检测不到这个变化，
    /// 缩放比会停在旧值（表现和启动时没设过一样：整页按 1.0 排版）。
    /// </summary>
    void DpiChanged(IntPtr parentWindow);
}
