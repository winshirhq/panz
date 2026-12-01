using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Panz.App.Platform;

/// <summary>
/// DirectComposition 的最小封装：device → target(宿主 HWND) → visual。
///
/// **为什么需要它**：换成 <c>CoreWebView2CompositionController</c> 之后，WebView 不再有
/// 自己的子窗口，页面画在宿主提供的 visual 上。这条是 2026-12-01 定下的 ctfmon 根治方案
/// （见 .workbuddy/memory/MEMORY-ctfmon.md §12）：composition 下 ctfmon 零增长，
/// 窗口型每会话 +4~7 MB、三四个会话就 fail-fast。
///
/// **为什么用 GeneratedComInterface 而不是 ComImport**：Panz 是 NativeAOT，
/// ComImport 在 AOT 下不可用。GeneratedComInterface 是编译器生成 marshalling 的路线，
/// AOT 下已验证（spike/S5-AotComposition 截图确认页面真画出来了）。
///
/// **接口方法顺序 = vtable 顺序**，前三个槽被 IUnknown 占掉，所以：
///   3 Commit / 4 WaitForCommitCompletion / 5 GetFrameStatistics /
///   6 CreateTargetForHwnd / 7 CreateVisual
/// 手写函数指针时数错一位会调成 WaitForCommitCompletion —— 它返回 S_OK 但什么都不写，
/// 表现是 hr=0、out 指针=0，极难看出来。这也是不手写函数指针的原因。
/// </summary>
internal sealed class DirectComposition : IDisposable
{
    private static readonly Guid IID_IDCompositionDevice = new("C37EA93A-E7AA-450D-B16F-9746CB0407F3");
    private static readonly Guid IID_IDXGIDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");

    private readonly IDCompositionDevice _device;
    private readonly IDCompositionTarget _target;
    private readonly IntPtr _d3d;
    private bool _disposed;

    private DirectComposition(IDCompositionDevice device, IDCompositionTarget target, IntPtr d3d)
    {
        _device = device;
        _target = target;
        _d3d = d3d;
    }

    /// <summary>建 device 并把 target 挂到 <paramref name="hwnd"/> 上。</summary>
    public static unsafe DirectComposition Create(IntPtr hwnd)
    {
        // 没有 rendering device 时建不出 surface，WebView2 的渲染树挂不上。
        // 硬件设备拿不到就退 WARP（远程桌面 / 无独显的机器上会走到）。
        var d3d = IntPtr.Zero;
        foreach (var driver in new[] { 1 /*HARDWARE*/, 5 /*WARP*/ })
        {
            var hr = D3D11CreateDevice(IntPtr.Zero, driver, IntPtr.Zero, 0,
                IntPtr.Zero, 0, 7, out d3d, out _, out _);
            if (hr >= 0 && d3d != IntPtr.Zero) break;
            d3d = IntPtr.Zero;
        }
        if (d3d == IntPtr.Zero)
            throw new InvalidOperationException("D3D11CreateDevice failed (hardware + WARP)");

        var hrQi = Marshal.QueryInterface(d3d, in IID_IDXGIDevice, out var dxgi);
        if (hrQi != 0)
        {
            Marshal.Release(d3d);
            throw new InvalidOperationException($"QueryInterface(IDXGIDevice) hr=0x{hrQi:X}");
        }

        var hrDev = DCompositionCreateDevice2(dxgi, in IID_IDCompositionDevice, out var pDev);
        Marshal.Release(dxgi);
        if (hrDev != 0)
        {
            Marshal.Release(d3d);
            throw new InvalidOperationException($"DCompositionCreateDevice2 hr=0x{hrDev:X}");
        }

        var device = ComInterfaceMarshaller<IDCompositionDevice>.ConvertToManaged((void*)pDev)
            ?? throw new InvalidOperationException("IDCompositionDevice ConvertToManaged failed");
        Marshal.Release(pDev);

        var hrTarget = device.CreateTargetForHwnd(hwnd, 1 /*topmost*/, out var pTarget);
        if (hrTarget != 0)
            throw new InvalidOperationException($"CreateTargetForHwnd hr=0x{hrTarget:X}");

        var target = ComInterfaceMarshaller<IDCompositionTarget>.ConvertToManaged((void*)pTarget)
            ?? throw new InvalidOperationException("IDCompositionTarget ConvertToManaged failed");
        Marshal.Release(pTarget);

        return new DirectComposition(device, target, d3d);
    }

    /// <summary>
    /// 建一个 visual 并设为 root，返回它的原始指针 —— 要交给
    /// <c>ICoreWebView2CompositionController::put_RootVisualTarget</c>。
    ///
    /// <para><b>调用方不得 <c>Marshal.Release</c> 这个指针。</b>所有权在
    /// <c>put_RootVisualTarget</c> 那一刻交给了 WebView，由它在 controller 销毁时释放。
    /// 实测依据（2026-12-01，两次都验过）：</para>
    /// <list type="bullet">
    /// <item>在 <c>SetRoot</c> 之后立刻 Release → 页面**整片空白**（窗口在、内容全无），
    /// 启动日志报 <c>ComWrappers.DetermineIdentityAndInner</c> → <c>ComObject.FromPointer</c>
    /// 空引用。说明这一 Release 直接把对象放死了，WebView 手里那份跟着失效。</item>
    /// <item>拖到 controller 关闭之后再 Release → 退出时访问违例
    /// （NativeAOT 报成 <c>NullReferenceException</c>，栈顶在 <c>WebViewHost.Dispose</c>）。</item>
    /// </list>
    /// <para>两次都说明**这个指针不是宿主拥有的引用**。DComp 的 <c>SetRoot</c> 与
    /// WebView2 的 <c>put_RootVisualTarget</c> 在这条链上没有按「每个持有者各 AddRef 一次」
    /// 的常规语义走，所以宿主这边既不能提前放、也不能延后放 —— 干脆不放。</para>
    /// </summary>
    public IntPtr CreateRootVisual()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var hr = _device.CreateVisual(out var visual);
        if (hr != 0) throw new InvalidOperationException($"CreateVisual hr=0x{hr:X}");

        var hrRoot = _target.SetRoot(visual);
        if (hrRoot != 0)
        {
            Marshal.Release(visual);
            throw new InvalidOperationException($"IDCompositionTarget::SetRoot hr=0x{hrRoot:X}");
        }

        Commit();
        return visual;
    }

    public void Commit()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var hr = _device.Commit();
        if (hr != 0) throw new InvalidOperationException($"IDCompositionDevice::Commit hr=0x{hr:X}");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_d3d != IntPtr.Zero) Marshal.Release(_d3d);
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software,
        uint flags, IntPtr pFeatureLevels, uint featureLevels, uint sdkVersion,
        out IntPtr device, out int featureLevel, out IntPtr context);

    [DllImport("dcomp.dll")]
    private static extern int DCompositionCreateDevice2(IntPtr renderingDevice, in Guid iid, out IntPtr device);
}

[GeneratedComInterface]
[Guid("C37EA93A-E7AA-450D-B16F-9746CB0407F3")]
internal partial interface IDCompositionDevice
{
    [PreserveSig] int Commit();
    [PreserveSig] int WaitForCommitCompletion();
    [PreserveSig] int GetFrameStatistics(IntPtr statistics);
    [PreserveSig] int CreateTargetForHwnd(IntPtr hwnd, int topmost, out IntPtr target);
    [PreserveSig] int CreateVisual(out IntPtr visual);
}

[GeneratedComInterface]
[Guid("EACDD04C-117E-4E17-88F4-D1B12B0E3D89")]
internal partial interface IDCompositionTarget
{
    [PreserveSig] int SetRoot(IntPtr visual);
}
