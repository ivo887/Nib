using System;
using Nib.Core.Device;

namespace Nib.Core.Ink;

/// <summary>
/// Pure tilt coordinate conversions for digitizers that report raw HID logical units or spherical
/// azimuth/altitude angles instead of pre-scaled X/Y tilt degrees.
/// </summary>
public static class TiltMath
{
    private const float Deg2Rad = MathF.PI / 180f;
    private const float Rad2Deg = 180f / MathF.PI;

    /// <summary>
    /// Converts a raw HID usage value (e.g. from <c>PointerPointProperties.GetUsageValue(0x0D, 0x3D)</c>)
    /// into degrees using the descriptor's physical range and unit exponent. Handles centidegrees
    /// (<c>[-9000..9000], exp = -2</c>), radians (unit 0x12), and plain degree logical ranges.
    /// </summary>
    public static float HidUsageToDegrees(int raw, in HidUsage u)
    {
        if (u.LogicalMax <= u.LogicalMin) return raw;
        double value;
        if (u.PhysicalMax > u.PhysicalMin)
        {
            double t = ((double)raw - u.LogicalMin) / ((double)u.LogicalMax - u.LogicalMin);
            value = u.PhysicalMin + t * ((double)u.PhysicalMax - u.PhysicalMin);
            value = ApplyUnit(value, u.Unit, u.UnitExponent);
        }
        else
        {
            value = raw;
            if (u.UnitExponent != 0 || (u.Unit & 0xFF) == 0x12)
                value = ApplyUnit(value, u.Unit, u.UnitExponent);
            else if (Math.Abs((long)u.LogicalMax) > 1000 || Math.Abs((long)u.LogicalMin) > 1000)
                value *= 0.01; // common centidegree descriptor missing physical bounds
        }
        float f = (float)value;
        return float.IsFinite(f) ? f : 0f;
    }

    private static double ApplyUnit(double value, uint unit, uint unitExponent)
    {
        int exp = (int)(unitExponent & 0xF);
        if (exp >= 8) exp -= 16; // HID unit exponent is a 4-bit signed integer
        if (exp != 0) value *= Math.Pow(10.0, exp);
        // HID unit 0x12 = SI rotation (radians); 0x14 = English rotation (degrees).
        if ((unit & 0xFF) == 0x12) value *= 180.0 / Math.PI;
        return value;
    }

    /// <summary>
    /// Converts HID Azimuth (0..360°, clockwise from +X or +Y depending on digitizer, standard HID 0x3F is
    /// clockwise from +X) and Altitude (0° flat on surface .. 90° perpendicular, HID 0x40) into
    /// Windows-style <c>(XTilt, YTilt)</c> in degrees (<c>-90..90</c>).
    /// </summary>
    public static (float TiltX, float TiltY) FromAzimuthAltitude(float azimuthDeg, float altitudeDeg)
    {
        if (!float.IsFinite(azimuthDeg) || !float.IsFinite(altitudeDeg)) return (0f, 0f);
        float alt = Math.Clamp(altitudeDeg, 1f, 90f) * Deg2Rad;
        float az = azimuthDeg * Deg2Rad;
        // Lean from vertical is (90° - altitude); cot(alt) = tan(lean).
        float tanLean = MathF.Cos(alt) / MathF.Sin(alt);
        if (tanLean < 1e-4f) return (0f, 0f);
        (float sinAz, float cosAz) = MathF.SinCos(az);
        float tx = MathF.Atan(tanLean * cosAz) * Rad2Deg;
        float ty = MathF.Atan(tanLean * sinAz) * Rad2Deg;
        return (Math.Clamp(tx, -89f, 89f), Math.Clamp(ty, -89f, 89f));
    }

    /// <summary>
    /// Computes the pen's 3D lean angle from vertical (degrees, 0..89) and azimuth direction (degrees, -180..180)
    /// from Windows <c>(XTilt, YTilt)</c>.
    /// </summary>
    public static (float LeanDeg, float AzimuthDeg) ToLeanAndAzimuth(float tiltX, float tiltY)
    {
        if (!float.IsFinite(tiltX) || !float.IsFinite(tiltY)) return (0f, 0f);
        if (tiltX == 0f && tiltY == 0f) return (0f, 0f);
        float tx = MathF.Tan(Math.Clamp(tiltX, -89f, 89f) * Deg2Rad);
        float ty = MathF.Tan(Math.Clamp(tiltY, -89f, 89f) * Deg2Rad);
        float mag = MathF.Sqrt(tx * tx + ty * ty);
        if (mag < 1e-4f) return (0f, 0f);
        return (MathF.Atan(mag) * Rad2Deg, MathF.Atan2(ty, tx) * Rad2Deg);
    }
}
