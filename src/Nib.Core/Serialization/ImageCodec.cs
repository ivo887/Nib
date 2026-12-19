using System;
using Nib.Core.Geometry;
using Nib.Core.Model;

namespace Nib.Core.Serialization;

/// <summary>Binary format of a picture's place on the page. The asset id, z order and layer have their own columns.</summary>
public static class ImageCodec
{
    public const byte Version = 1;

    public static byte[] Encode(ImageItem i)
    {
        var w = new VarintWriter(64);
        w.Byte(Version);
        w.Byte(i.Locked ? (byte)1 : (byte)0);
        w.SVar(i.PageIndex);
        w.Single(i.Frame.Left); w.Single(i.Frame.Top); w.Single(i.Frame.Right); w.Single(i.Frame.Bottom);
        w.Single(i.Rotation);
        w.Single(i.Crop.Left); w.Single(i.Crop.Top); w.Single(i.Crop.Right); w.Single(i.Crop.Bottom);
        return w.WrittenSpan.ToArray();
    }

    public static ImageItem Decode(long id, long z, int layer, string asset, ReadOnlySpan<byte> data)
    {
        var r = new VarintReader(data);
        byte v = r.Byte();
        if (v != Version) throw new FormatException($"Unsupported picture format version {v}.");
        bool locked = (r.Byte() & 1) != 0;
        int page = (int)Math.Clamp(r.SVar(), -1, int.MaxValue);
        var frame = new RectF(r.Single(), r.Single(), r.Single(), r.Single());
        float rotation = r.Single();
        var crop = new RectF(r.Single(), r.Single(), r.Single(), r.Single());
        return new ImageItem(id, z, asset, page, frame, rotation, crop) { Locked = locked, Layer = layer };
    }
}
