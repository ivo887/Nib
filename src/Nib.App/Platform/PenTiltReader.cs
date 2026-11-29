using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Nib.Core.Device;
using Nib.Core.Ink;

namespace Nib.App.Platform;

/// <summary>
/// Multi-source pen tilt and twist reader (AOT-safe, zero-allocation on the hot path).
/// Reads <see cref="PointerPointProperties.XTilt"/> / <see cref="PointerPointProperties.YTilt"/> first,
/// and when a driver or framework layer leaves those at zero, falls back directly to Win32:
/// <list type="number">
/// <item><c>GetPointerPenInfo</c> (<c>PEN_MASK_TILT_X</c> / <c>PEN_MASK_TILT_Y</c> / <c>PEN_MASK_ROTATION</c>);</item>
/// <item><c>GetRawPointerDeviceData</c> for HID X/Y tilt (<c>0x0D/0x3D</c>, <c>0x0D/0x3E</c>) scaled by the probed descriptor;</item>
/// <item><c>GetRawPointerDeviceData</c> for HID Azimuth/Altitude (<c>0x0D/0x3F</c>, <c>0x0D/0x40</c>) converted to X/Y tilt.</item>
/// </list>
/// </summary>
internal static unsafe class PenTiltReader
{
    private const uint PEN_MASK_ROTATION = 0x00000002;
    private const uint PEN_MASK_TILT_X = 0x00000004;
    private const uint PEN_MASK_TILT_Y = 0x00000008;

    private static HidUsage s_xTiltUsage, s_yTiltUsage, s_azimuthUsage, s_altitudeUsage;
    private static bool s_hasHidTilt, s_hasHidAzAlt, s_hasTwist;

    /// <summary>Caches the digitizer's HID tilt descriptors from <see cref="DeviceProbe"/> so raw usage fallback scales accurately.</summary>
    public static void ConfigureHidUsages(IReadOnlyList<HidUsage> usages)
    {
        bool gotX = false, gotY = false, gotAz = false, gotAlt = false, gotTwist = false;
        HidUsage xt = default, yt = default, az = default, alt = default;
        for (int i = 0; i < usages.Count; i++)
        {
            var u = usages[i];
            if (u.Page != PenCapabilities.DigitizerPage) continue;
            switch (u.Id)
            {
                case PenCapabilities.XTilt: xt = u; gotX = true; break;
                case PenCapabilities.YTilt: yt = u; gotY = true; break;
                case PenCapabilities.Azimuth: az = u; gotAz = true; break;
                case PenCapabilities.Altitude: alt = u; gotAlt = true; break;
                case PenCapabilities.Twist: gotTwist = true; break;
            }
        }
        s_xTiltUsage = xt;
        s_yTiltUsage = yt;
        s_azimuthUsage = az;
        s_altitudeUsage = alt;
        s_hasHidTilt = gotX && gotY;
        s_hasHidAzAlt = gotAz && gotAlt;
        s_hasTwist = gotTwist;
    }

    public static (float TiltX, float TiltY, float Twist, string Source) Read(PointerPoint pt)
    {
        bool didFallback = false;
        (float, float, float, string) cachedFallback = default;
        return ReadFast(pt, ref didFallback, ref cachedFallback);
    }

    public static (float TiltX, float TiltY, float Twist, string Source) ReadFast(
        PointerPoint pt, ref bool didFallback, ref (float TiltX, float TiltY, float Twist, string Source) cachedFallback)
    {
        var pr = pt.Properties;
        float tx = pr.XTilt;
        float ty = pr.YTilt;
        float twist = pr.Twist;
        if (!float.IsFinite(tx)) tx = 0f;
        if (!float.IsFinite(ty)) ty = 0f;
        if (!float.IsFinite(twist)) twist = -1f;
        string source = "WinUI";

        if (tx == 0f && ty == 0f)
        {
            if (!didFallback)
            {
                didFallback = true;
                cachedFallback = ReadFallback(pt.PointerId, twist);
            }
            tx = cachedFallback.TiltX;
            ty = cachedFallback.TiltY;
            if (twist <= 0f && cachedFallback.Twist >= 0f) twist = cachedFallback.Twist;
            source = cachedFallback.Source;
        }
        else if (s_hasTwist && twist <= 0f)
        {
            if (!didFallback)
            {
                didFallback = true;
                cachedFallback = ReadFallback(pt.PointerId, twist);
            }
            if (cachedFallback.Twist >= 0f) twist = cachedFallback.Twist;
        }

        return (tx, ty, twist, source);
    }

    private static (float TiltX, float TiltY, float Twist, string Source) ReadFallback(uint pointerId, float twist)
    {
        // Fallback 1: Win32 GetPointerPenInfo directly from user32 (zero-alloc P/Invoke).
        if (TryReadWin32(pointerId, out float wx, out float wy, out float wTwist))
            return (wx, wy, wTwist >= 0f && twist <= 0f ? wTwist : twist, "Win32");
        // Fallback 2: raw HID X/Y tilt usages via GetRawPointerDeviceData.
        if (s_hasHidTilt && TryReadRawPair(pointerId, in s_xTiltUsage, in s_yTiltUsage, out int rx, out int ry))
            return (TiltMath.HidUsageToDegrees(rx, in s_xTiltUsage), TiltMath.HidUsageToDegrees(ry, in s_yTiltUsage), twist, "HID-XY");
        // Fallback 3: raw HID Azimuth/Altitude usages (older AES / Wacom digitizers).
        if (s_hasHidAzAlt && TryReadRawPair(pointerId, in s_azimuthUsage, in s_altitudeUsage, out int rawAz, out int rawAlt))
        {
            float az = TiltMath.HidUsageToDegrees(rawAz, in s_azimuthUsage);
            float alt = TiltMath.HidUsageToDegrees(rawAlt, in s_altitudeUsage);
            var (tx, ty) = TiltMath.FromAzimuthAltitude(az, alt);
            return (tx, ty, twist, "HID-AzAlt");
        }
        return (0f, 0f, twist, "WinUI");
    }

    private static bool TryReadWin32(uint pointerId, out float tx, out float ty, out float twist)
    {
        tx = ty = 0f;
        twist = -1f;
        try
        {
            if (!GetPointerPenInfo(pointerId, out var info)) return false;
            bool gotRot = (info.penMask & PEN_MASK_ROTATION) != 0;
            if (gotRot) twist = info.rotation;
            bool gotX = (info.penMask & PEN_MASK_TILT_X) != 0 && info.tiltX != 0;
            bool gotY = (info.penMask & PEN_MASK_TILT_Y) != 0 && info.tiltY != 0;
            if (!gotX && !gotY && !gotRot) return false;
            tx = info.tiltX;
            ty = info.tiltY;
            return true;
        }
        catch (Exception) { return false; }
    }

    private static bool TryReadRawPair(uint pointerId, in HidUsage first, in HidUsage second, out int v0, out int v1)
    {
        v0 = v1 = 0;
        try
        {
            POINTER_DEVICE_PROPERTY* props = stackalloc POINTER_DEVICE_PROPERTY[2];
            props[0] = ToNative(in first);
            props[1] = ToNative(in second);
            int* values = stackalloc int[2];
            if (!GetRawPointerDeviceData(pointerId, 1, 2, props, values)) return false;
            v0 = values[0];
            v1 = values[1];
            return v0 != 0 || v1 != 0;
        }
        catch (Exception) { return false; }
    }

    private static POINTER_DEVICE_PROPERTY ToNative(in HidUsage u) => new()
    {
        logicalMin = u.LogicalMin,
        logicalMax = u.LogicalMax,
        physicalMin = u.PhysicalMin,
        physicalMax = u.PhysicalMax,
        unit = u.Unit,
        unitExponent = u.UnitExponent,
        usagePageId = u.Page,
        usageId = u.Id,
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_INFO
    {
        public int pointerType;
        public uint pointerId;
        public uint frameId;
        public uint pointerFlags;
        public IntPtr sourceDevice;
        public IntPtr hwndTarget;
        public POINT ptPixelLocation;
        public POINT ptHimetricLocation;
        public POINT ptPixelLocationRaw;
        public POINT ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int inputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_PEN_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint penFlags;
        public uint penMask;
        public uint pressure;
        public uint rotation;
        public int tiltX;
        public int tiltY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_DEVICE_PROPERTY
    {
        public int logicalMin, logicalMax, physicalMin, physicalMax;
        public uint unit, unitExponent;
        public ushort usagePageId, usageId;
    }

    [DllImport("user32.dll", SetLastError = false)]
    private static extern bool GetPointerPenInfo(uint pointerId, out POINTER_PEN_INFO penInfo);

    [DllImport("user32.dll", SetLastError = false)]
    private static extern bool GetRawPointerDeviceData(uint pointerId, uint historyCount, uint propertiesCount, POINTER_DEVICE_PROPERTY* pProperties, int* pValues);
}
