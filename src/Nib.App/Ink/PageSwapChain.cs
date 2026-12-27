using System;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;

namespace Nib.App.Ink;

/// <summary>
/// The page's swap chain, made with DXGI directly and wrapped for Win2D, because Win2D cannot ask for tearing. Without it Present
/// waits for the display (about 15 ms on a 60 Hz panel, whatever the interval, buffer count or frame latency), so no frame rate
/// above the refresh rate is ever reached. A present that may tear returns at once and the display switches to the new picture in
/// the middle of a refresh, as a game does with V-Sync off. Falls back to a plain Win2D swap chain, which never tears.
/// Ink thread only.
/// </summary>
internal sealed unsafe class PageSwapChain : IDisposable
{
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87, DXGI_USAGE_RENDER_TARGET_OUTPUT = 0x20, DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL = 3, DXGI_ALPHA_MODE_IGNORE = 3;
    private const uint DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING = 2048, DXGI_PRESENT_ALLOW_TEARING = 512, Buffers = 3;
    private const int DXGI_FEATURE_PRESENT_ALLOW_TEARING = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct SwapChainDesc1
    {
        public uint Width, Height, Format;
        public int Stereo;
        public uint SampleCount, SampleQuality, Usage, BufferCount, Scaling, SwapEffect, AlphaMode, Flags;
    }

    [DllImport("Microsoft.Graphics.Canvas.dll", ExactSpelling = true)]
    private static extern int DllGetActivationFactory(IntPtr className, out IntPtr factory);
    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string text, int length, out IntPtr hstring);
    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    private IntPtr _native; // IDXGISwapChain1, or 0 for a plain Win2D swap chain
    private bool _waitingFailed;

    /// <summary>What Win2D draws into and the panel shows.</summary>
    public CanvasSwapChain Canvas { get; }
    /// <summary>Presents need not wait for the display.</summary>
    public bool CanTear => _native != IntPtr.Zero;

    private PageSwapChain(CanvasSwapChain canvas, IntPtr native) { Canvas = canvas; _native = native; }

    /// <summary>
    /// Opaque (alpha "ignore"): the page always covers the panel, and an opaque swap chain lets the compositor skip blending it and,
    /// on GPUs that support it (Intel Xe2 does), scan it out from a hardware overlay plane instead of copying it into the desktop image.
    /// 3 buffers with a frame latency of 1 keep drawing from blocking when a frame finishes early.
    /// </summary>
    public static PageSwapChain Create(CanvasDevice device, float w, float h, float dpi)
    {
        IntPtr native = IntPtr.Zero;
        try
        {
            native = CreateTearing(device, Pixels(w, dpi), Pixels(h, dpi));
            if (native != IntPtr.Zero)
            {
                UndoDisplayScale(native, dpi);
                return new PageSwapChain(Wrap(device, native, dpi), native);
            }
        }
        catch (Exception e) when (e is COMException or DllNotFoundException or EntryPointNotFoundException or InvalidCastException or ArgumentException)
        {
            if (native != IntPtr.Zero) Marshal.Release(native);
        }
        return new PageSwapChain(new CanvasSwapChain(device, w, h, dpi, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, (int)Buffers, CanvasAlphaMode.Ignore), IntPtr.Zero);
    }

    /// <summary>
    /// The panel enlarges its swap chain by the display's scale, and this one already has a pixel for every pixel of the display.
    /// Win2D undoes that for the swap chains it makes itself, not for one it is handed: without this, the page is drawn 1.25 times
    /// too large at 125 %, and ink appears away from the pen, further the further it is from the top left corner.
    /// </summary>
    private static void UndoDisplayScale(IntPtr swap, float dpi)
    {
        Guid swapChain2 = new("a8be2ac4-199f-4946-b331-79599fb98de7");
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(swap, in swapChain2, out IntPtr two));
        try
        {
            float s = 96f / dpi;
            float* matrix = stackalloc float[6] { s, 0, 0, s, 0, 0 };
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, float*, int>)Slot(two, 34))(two, matrix)); // SetMatrixTransform
        }
        finally { Release(two); }
    }

    private static uint Pixels(float dips, float dpi) => (uint)Math.Max(1, (int)MathF.Round(dips * dpi / 96f));

    private static IntPtr CreateTearing(CanvasDevice device, uint width, uint height)
    {
        Guid dxgiAccess = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1"), dxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c"), factory5 = new("7632e1f5-ee65-4dca-87fd-84cd75f8838d");
        IntPtr access = IntPtr.Zero, dxgi = IntPtr.Zero, adapter = IntPtr.Zero, factory = IntPtr.Zero, swap = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(((WinRT.IWinRTObject)device).NativeObject.ThisPtr, in dxgiAccess, out access));
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(access, 3))(access, &dxgiDevice, &dxgi)); // GetInterface
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(dxgi, 7))(dxgi, &adapter)); // GetAdapter
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(adapter, 6))(adapter, &factory5, &factory)); // GetParent
            int tearing = 0;
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, void*, uint, int>)Slot(factory, 28))(factory, DXGI_FEATURE_PRESENT_ALLOW_TEARING, &tearing, sizeof(int)); // CheckFeatureSupport
            if (hr < 0 || tearing == 0) return IntPtr.Zero;
            var desc = new SwapChainDesc1
            {
                Width = width, Height = height, Format = DXGI_FORMAT_B8G8R8A8_UNORM, SampleCount = 1, Usage = DXGI_USAGE_RENDER_TARGET_OUTPUT, BufferCount = Buffers,
                SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL, AlphaMode = DXGI_ALPHA_MODE_IGNORE, Flags = DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING,
            };
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, SwapChainDesc1*, IntPtr, IntPtr*, int>)Slot(factory, 24))(factory, dxgi, &desc, IntPtr.Zero, &swap)); // CreateSwapChainForComposition
            return swap;
        }
        finally
        {
            Release(factory); Release(adapter); Release(dxgi); Release(access);
        }
    }

    /// <summary>ICanvasFactoryNative.GetOrCreate, which Win2D offers to C++ only.</summary>
    private static CanvasSwapChain Wrap(CanvasDevice device, IntPtr swap, float dpi)
    {
        const string DeviceClass = "Microsoft.Graphics.Canvas.CanvasDevice";
        Guid factoryNative = new("695c440d-04b3-4edd-bfd9-63e51e9f7202"), canvasDevice = new("a27f0b5d-ec2c-4d4f-948f-0aa1e95e33e6");
        IntPtr name = IntPtr.Zero, factory = IntPtr.Zero, native = IntPtr.Zero, owner = IntPtr.Zero, wrapper = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(WindowsCreateString(DeviceClass, DeviceClass.Length, out name));
            Marshal.ThrowExceptionForHR(DllGetActivationFactory(name, out factory));
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(factory, in factoryNative, out native));
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(((WinRT.IWinRTObject)device).NativeObject.ThisPtr, in canvasDevice, out owner));
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, float, IntPtr*, int>)Slot(native, 6))(native, owner, swap, dpi, &wrapper));
            return WinRT.MarshalInspectable<CanvasSwapChain>.FromAbi(wrapper);
        }
        finally
        {
            Release(wrapper); Release(owner); Release(native); Release(factory);
            WindowsDeleteString(name);
        }
    }

    private static void Release(IntPtr com)
    {
        if (com != IntPtr.Zero) Marshal.Release(com);
    }

    private static IntPtr Slot(IntPtr com, int index) => (*(IntPtr**)com)[index];

    /// <summary>False when the swap chain has to be made again instead: Win2D keeps the scale it was wrapped with.</summary>
    public bool Resize(float w, float h, float dpi)
    {
        if (_native == IntPtr.Zero) { Canvas.ResizeBuffers(w, h, dpi); return true; }
        if (Canvas.Dpi != dpi) return false;
        // Not through Win2D: it drops the tearing flag, which DXGI refuses.
        return ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, uint, int>)Slot(_native, 13))(_native, Buffers, Pixels(w, dpi), Pixels(h, dpi), DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING) >= 0;
    }

    /// <param name="immediate">Show the picture now, even in the middle of a refresh, and don't wait for the display.</param>
    public void Present(bool immediate)
    {
        if (_native != IntPtr.Zero)
        {
            // Interval 0 also without tearing: the compositor then replaces superseded frames instead of working through a backlog.
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)Slot(_native, 8))(_native, 0, immediate ? DXGI_PRESENT_ALLOW_TEARING : 0));
            return;
        }
        if (!_waitingFailed)
        {
            try { Canvas.Present(0); return; }
            catch (Exception e) when (e is ArgumentException or NotSupportedException) { _waitingFailed = true; }
        }
        Canvas.Present();
    }

    /// <summary>Lets go of the native swap chain. The panel keeps the Win2D one alive for as long as it shows it.</summary>
    public void Dispose()
    {
        if (_native != IntPtr.Zero) Marshal.Release(_native);
        _native = IntPtr.Zero;
    }
}
