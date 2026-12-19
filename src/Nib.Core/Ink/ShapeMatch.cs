using System;
using System.Runtime.InteropServices;

namespace Nib.Core.Ink;

/// <summary>
/// Finds which outline a drawn one resembles most: every start point, both directions, and the best turn and stretch for each.
/// The Rust library does the same (src/Nib.Native/src/shape_match.rs) with exactly the same numbers.
/// </summary>
internal static unsafe class ShapeMatch
{
    /// <summary>Points of every outline.</summary>
    public const int N = 64;

    /// <summary>How a template fits: the error (mean squared, as a share of the size of the drawing; 2 = not at all), the direction of its x axis and the stretch along its axes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Result
    {
        public double Err, Ux, Uy, Sx, Sy;
    }

    /// <summary><paramref name="p"/> and each template: N points as x, y, around their mean.</summary>
    public static void Find(double[] p, double[] templates, double[] minCos, bool closed, Result[] results)
    {
        if (!Native.NibNative.HasShapeMatch) { FindManaged(p, templates, minCos, closed, results); return; }
        fixed (double* pp = p, t = templates, m = minCos)
        fixed (Result* r = results)
            Native.NibNative.nib_shape_match(pp, t, m, minCos.Length, closed ? (byte)1 : (byte)0, r);
    }

    internal static void FindManaged(double[] p, double[] templates, double[] minCos, bool closed, Result[] results)
    {
        for (int i = 0; i < minCos.Length; i++) results[i] = Best(p, templates.AsSpan(i * 2 * N, 2 * N), closed, minCos[i]);
    }

    private static Result Best(ReadOnlySpan<double> p, ReadOnlySpan<double> t, bool closed, double minCos)
    {
        var found = new Result { Err = 2, Ux = 1, Sx = 1, Sy = 1 };
        double pp = 0, t11 = 0, t22 = 0;
        for (int i = 0; i < N; i++)
        {
            pp += p[2 * i] * p[2 * i] + p[2 * i + 1] * p[2 * i + 1];
            t11 += t[2 * i] * t[2 * i];
            t22 += t[2 * i + 1] * t[2 * i + 1];
        }
        if (!(pp > 0) || !(t11 > 0) || !(t22 > 0)) return found;
        int shifts = closed ? N : 1;
        for (int dir = 0; dir < 2; dir++)
            for (int shift = 0; shift < shifts; shift++)
            {
                double m11 = 0, m21 = 0, m12 = 0, m22 = 0;
                for (int i = 0; i < N; i++)
                {
                    int k = dir == 0 ? (i + shift) % N : (2 * N - 1 - i - shift) % N;
                    double x = p[2 * i], y = p[2 * i + 1], ta = t[2 * k], tb = t[2 * k + 1];
                    m11 += x * ta;
                    m21 += y * ta;
                    m12 += x * tb;
                    m22 += y * tb;
                }
                // The turn u that explains most: the main axis of a 2x2 matrix.
                double a = m11 * m11 / t11 + m22 * m22 / t22;
                double b = m11 * m21 / t11 - m22 * m12 / t22;
                double d = m21 * m21 / t11 + m12 * m12 / t22;
                double half = (a - d) * 0.5;
                double root = Math.Sqrt(half * half + b * b);
                double gain = (a + d) * 0.5 + root;
                double err = 1.0 - gain / pp;
                if (!(err < found.Err)) continue;
                double ux, uy;
                if (half >= 0) { ux = half + root; uy = b; } else { ux = b; uy = root - half; }
                double len = Math.Sqrt(ux * ux + uy * uy);
                if (!(len > 0)) continue;
                ux /= len;
                uy /= len;
                double sx = (ux * m11 + uy * m21) / t11;
                double sy = (ux * m22 - uy * m12) / t22;
                if (sx < 0 && sy < 0) { ux = -ux; uy = -uy; sx = -sx; sy = -sy; }
                // Mirrored, or stretched beyond recognition.
                if (!(sx > 0) || !(sy > 0) || sx > 2.6 * sy || sy > 2.6 * sx || ux < minCos) continue;
                found = new Result { Err = err, Ux = ux, Uy = uy, Sx = sx, Sy = sy };
            }
        return found;
    }
}
