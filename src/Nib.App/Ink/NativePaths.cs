using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Nib.App.Services;
using WinRT;

namespace Nib.App.Ink;

/// <summary>
/// The Direct2D side of a Win2D device, so nib_native can write stroke paths without a call through Win2D for every line. The
/// slots are those of ICanvasResourceWrapperNative and ICanvasFactoryNative in Microsoft.Graphics.Canvas.native.h.
/// </summary>
internal sealed unsafe class NativePaths
{
    private const float Dpi = 96f;
    private static readonly ConditionalWeakTable<CanvasDevice, NativePaths> s_devices = new();
    private static readonly Guid ICanvasDevice = new("a27f0b5d-ec2c-4d4f-948f-0aa1e95e33e6");
    private static readonly Guid ICanvasResourceWrapperNative = new("5F10688D-EA55-4D55-A3B0-4DDB55C0C20A");
    private static readonly Guid ICanvasFactoryNative = new("695C440D-04B3-4EDD-BFD9-63E51E9F7202");
    private static readonly Guid ID2D1Device = new("47dd575d-ac05-4cdd-8049-9b02cd16f44c");
    private static int s_logged;

    private nint _device, _wrappers;

    /// <summary>The ID2D1Factory of the device, or 0 when it could not be had: then paths are built through Win2D.</summary>
    public nint Factory { get; private set; }

    public static NativePaths For(CanvasDevice device) => s_devices.GetValue(device, static d => new NativePaths(d));

    private NativePaths(CanvasDevice device)
    {
        nint wrapper = 0, d2d = 0;
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(((IWinRTObject)device).NativeObject.ThisPtr, in ICanvasDevice, out _device));
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(_device, in ICanvasResourceWrapperNative, out wrapper));
            Guid wanted = ID2D1Device;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, float, Guid*, nint*, int>)Slot(wrapper, 3))(wrapper, _device, Dpi, &wanted, &d2d));
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(ActivationFactory.Get("Microsoft.Graphics.Canvas.CanvasDevice").ThisPtr, in ICanvasFactoryNative, out _wrappers));
            nint factory;
            ((delegate* unmanaged[Stdcall]<nint, nint*, void>)Slot(d2d, 3))(d2d, &factory);
            Factory = factory;
        }
        catch (Exception e) { Failed(e); }
        finally
        {
            if (d2d != 0) Marshal.Release(d2d);
            if (wrapper != 0) Marshal.Release(wrapper);
        }
    }

    ~NativePaths()
    {
        if (Factory != 0) Marshal.Release(Factory);
        if (_wrappers != 0) Marshal.Release(_wrappers);
        if (_device != 0) Marshal.Release(_device);
    }

    /// <summary>Adds the paths to <paramref name="into"/> as Win2D geometry. False, with nothing added, when Win2D refused one.</summary>
    public bool Wrap(ReadOnlySpan<nint> paths, List<CanvasGeometry> into)
    {
        int first = into.Count;
        try
        {
            foreach (nint path in paths)
            {
                nint wrapped = 0;
                Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, nint, float, nint*, int>)Slot(_wrappers, 6))(_wrappers, _device, path, Dpi, &wrapped));
                try { into.Add(MarshalInspectable<CanvasGeometry>.FromAbi(wrapped)); }
                finally { Marshal.Release(wrapped); }
            }
            return true;
        }
        catch (Exception e)
        {
            Failed(e);
            for (int i = first; i < into.Count; i++) into[i].Dispose();
            into.RemoveRange(first, into.Count - first);
            return false;
        }
        finally { GC.KeepAlive(this); }
    }

    private static void* Slot(nint obj, int index) => (*(void***)obj)[index];

    /// <summary>Win2D takes over, so this is only worth one entry.</summary>
    private static void Failed(Exception e)
    {
        if (System.Threading.Interlocked.Exchange(ref s_logged, 1) == 0) CrashLog.Write(e);
    }
}
