using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace Nib.Core.Export;

/// <summary>A picture ready for an export: straight (not premultiplied) BGRA pixels of the whole picture, or a JPEG file used as it is.</summary>
public sealed record ExportImage(int Width, int Height, byte[] Bgra, byte[]? Jpeg = null)
{
    public bool HasAlpha
    {
        get
        {
            for (int i = 3; i < Bgra.Length; i += 4) if (Bgra[i] != 255) return true;
            return false;
        }
    }

    /// <summary>The pixels as a PNG file.</summary>
    public byte[] ToPng()
    {
        bool alpha = HasAlpha;
        int bpp = alpha ? 4 : 3;
        var raw = new byte[(Width * bpp + 1) * Height];
        int o = 0;
        for (int y = 0, i = 0; y < Height; y++)
        {
            raw[o++] = 0;
            for (int x = 0; x < Width; x++, i += 4)
            {
                raw[o++] = Bgra[i + 2]; raw[o++] = Bgra[i + 1]; raw[o++] = Bgra[i];
                if (alpha) raw[o++] = Bgra[i + 3];
            }
        }
        using var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true)) z.Write(raw);
        using var png = new MemoryStream();
        png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> head = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(head, Width);
        BinaryPrimitives.WriteInt32BigEndian(head[4..], Height);
        head[8] = 8; head[9] = alpha ? (byte)6 : (byte)2; head[10] = head[11] = head[12] = 0;
        Chunk(png, "IHDR"u8, head);
        Chunk(png, "IDAT"u8, packed.GetBuffer().AsSpan(0, (int)packed.Length));
        Chunk(png, "IEND"u8, default);
        return png.ToArray();
    }

    private static void Chunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(n, data.Length);
        s.Write(n);
        s.Write(type);
        s.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(n, Crc(data, Crc(type, 0xFFFFFFFF)) ^ 0xFFFFFFFF);
        s.Write(n);
    }

    private static readonly uint[] s_crc = BuildCrc();

    private static uint[] BuildCrc()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    private static uint Crc(ReadOnlySpan<byte> data, uint crc)
    {
        foreach (byte b in data) crc = s_crc[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}

/// <summary>Gives exports the pixels of the pictures on a page. Returns null when a picture can't be read: the export goes on without it.</summary>
public interface IExportImages
{
    ExportImage? Load(Nib.Core.Model.ImageItem image);
}
