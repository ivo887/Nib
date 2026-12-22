using System;
using System.Runtime.InteropServices;
using Nib.Core.Ink;

namespace Nib.Core.Native;

internal static unsafe class NibNative
{
    private const string DllName = "nib_native";

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStrokeDesc
    {
        public InkPoint* Points;
        public int Count;
        public float Width;
        public byte IsBackground;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeFillResult
    {
        public byte Outcome;
        public float CellSize;
        public float BoundsL;
        public float BoundsT;
        public float BoundsR;
        public float BoundsB;
        public InkPoint* Points;
        public int PointCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePenParams
    {
        public byte Kind;
        public byte Flags;
        public byte PressureEnabled;
        public byte Pad;
        public uint Color;
        public float Width;
        public float MinWidthRatio;
        public float TiltSensitivity;
        public float SpeedSensitivity;
        public float InputMin;
        public float InvSpan;
        public float* Lut;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStrokeRun
    {
        public uint BaseColor;
        public float Strength;
        public uint FillColor;
        public byte Multiply;
        public byte Pad0;
        public byte Pad1;
        public byte Pad2;
        public uint CmdStart;
        public uint CmdCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePathResult
    {
        public NativeStrokeRun* Runs;
        public nint* Paths;
        public int Count;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeGeomResult
    {
        public NativeStrokeRun* Runs;
        public int RunCount;
        public byte* Cmds;
        public int CmdCount;
        public float* Coords;
        public int CoordCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeExportRun
    {
        public uint BaseColor;
        public float Strength;
        public uint FillColor;
        public byte Multiply;
        public byte Pad0;
        public byte Pad1;
        public byte Pad2;
        public uint ByteStart;
        public uint ByteLen;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeExportResult
    {
        public NativeExportRun* Runs;
        public int RunCount;
        public byte* Bytes;
        public int ByteLen;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeCutPiece
    {
        public int Start;
        public int Count;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeCutResult
    {
        public byte Untouched;
        public int PieceCount;
        public NativeCutPiece* Pieces;
        public InkPoint* Points;
    }

    internal static readonly bool IsAvailable = CheckAvailable();

    private static bool CheckAvailable()
    {
        try
        {
            return nib_native_abi_version() == 1;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Added later than the rest: a library built before it still serves the others.</summary>
    internal static readonly bool HasDarkPicture = CheckDarkPicture();

    private static bool CheckDarkPicture()
    {
        if (!IsAvailable) return false;
        try
        {
            nib_dark_picture(null, 0, 0, 0);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Added later than the rest, like <see cref="HasDarkPicture"/>.</summary>
    internal static readonly bool HasInkPack = CheckInkPack();

    private static bool CheckInkPack()
    {
        if (!IsAvailable) return false;
        try
        {
            return nib_ink_pack(null, null, 0, null, 0) == 0;
        }
        catch
        {
            return false;
        }
    }

    internal static readonly bool HasShapeMatch = CheckShapeMatch();

    private static bool CheckShapeMatch()
    {
        if (!IsAvailable) return false;
        try
        {
            return nib_shape_match(null, null, null, 0, 0, null) == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Added later than the rest, like <see cref="HasDarkPicture"/>.</summary>
    internal static readonly bool HasPaths = CheckPaths();

    private static bool CheckPaths()
    {
        if (!IsAvailable) return false;
        try
        {
            return nib_build_paths(null, null, 0, 0).Count < 0;
        }
        catch
        {
            return false;
        }
    }

    internal static readonly bool HasDense = CheckDense();

    private static bool CheckDense()
    {
        if (!IsAvailable) return false;
        try
        {
            return nib_dense(null, null, null, 0, null, 0, 0) == 0;
        }
        catch
        {
            return false;
        }
    }

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nib_dense(float* weights, float* bias, float* x, int inputs, float* y, int outputs, byte positive);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nib_shape_match(double* points, double* templates, double* minCos, int count, byte closed, ShapeMatch.Result* results);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nib_ink_pack(byte* data, int* lengths, int count, byte* output, int capacity);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nib_ink_unpack(byte* data, int size, int count, int* lengths, byte* output, int capacity);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void nib_dark_picture(byte* bgra, int pixels, uint paper, uint ink);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint nib_native_abi_version();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern NativeFillResult nib_region_fill(
        NativeStrokeDesc* strokes,
        int strokeCount,
        float seedX,
        float seedY,
        float winL,
        float winT,
        float winR,
        float winB,
        float cell,
        float gap);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern NativeGeomResult nib_build_stroke_geometry(
        NativePenParams* penParams,
        InkPoint* points,
        int pointCount);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern NativePathResult nib_build_paths(
        NativePenParams* penParams,
        InkPoint* points,
        int pointCount,
        nint factory);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern NativeGeomResult nib_build_joined(
        NativePenParams* penParams,
        InkPoint* points,
        int pointCount);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nib_ink_decode_points(
        byte* data,
        int dataLen,
        int startPos,
        int pointCount,
        byte hasTilt,
        byte hasTwist,
        InkPoint* outPts,
        float* outMinX,
        float* outMinY,
        float* outMaxX,
        float* outMaxY);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nib_ink_encode_points(
        InkPoint* pts,
        int pointCount,
        byte hasTilt,
        byte hasTwist,
        byte* outBuf,
        int outCap);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern NativeExportResult nib_build_stroke_pdf(
        NativePenParams* penParams,
        InkPoint* points,
        int pointCount);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern NativeExportResult nib_build_stroke_svg(
        NativePenParams* penParams,
        InkPoint* points,
        int pointCount);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern byte nib_eraser_touches(
        InkPoint* pts,
        int pointCount,
        float strokeWidth,
        float ax,
        float ay,
        float bx,
        float by,
        float radius);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern NativeCutResult nib_eraser_cut(
        InkPoint* pts,
        int pointCount,
        float strokeWidth,
        float ax,
        float ay,
        float bx,
        float by,
        float radius);
}
