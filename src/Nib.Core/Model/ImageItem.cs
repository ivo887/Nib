using System;
using System.Numerics;
using System.Security.Cryptography;
using Nib.Core.Geometry;
using Nib.Core.Spatial;

namespace Nib.Core.Model;

public enum AssetKind : byte
{
    /// <summary>A picture file as it was added (PNG, JPEG, GIF, BMP, WebP, TIFF, HEIC).</summary>
    Picture = 0,
    /// <summary>A whole PDF document; pages of it are shown by <see cref="ImageItem.PageIndex"/>.</summary>
    Pdf = 1,
}

/// <summary>The bytes of a picture or PDF, stored once however many pages show it. <see cref="Id"/> is the hash of the bytes.</summary>
public sealed record Asset(string Id, AssetKind Kind, float Width, float Height, string? Name, byte[] Data)
{
    public static string IdFor(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
}

/// <summary>
/// A picture or a PDF page on the page. Immutable; edits produce a new instance with the same id. The frame is the box the
/// visible (cropped) part fills before it is rotated around its center.
/// </summary>
public sealed class ImageItem : ISpatialItem
{
    public const float MinSize = 8f;

    public long Id { get; }
    public long Z { get; }
    public string AssetId { get; }
    /// <summary>Page of a PDF asset, or -1 for a picture.</summary>
    public int PageIndex { get; }
    public RectF Frame { get; }
    /// <summary>Clockwise rotation around the center of the frame, radians.</summary>
    public float Rotation { get; }
    /// <summary>The part of the picture that shows, as shares of its width and height (0..1).</summary>
    public RectF Crop { get; }
    /// <summary>Locked pictures stay put: the lasso, move and insert space leave them alone (imported PDF pages start locked).</summary>
    public bool Locked { get; init; }
    public int Layer { get; init; }

    public static readonly RectF FullCrop = new(0f, 0f, 1f, 1f);

    public bool IsPdf => PageIndex >= 0;

    int ISpatialItem.QueryStamp { get; set; }
    public RectF Bounds { get; }

    public ImageItem(long id, long z, string assetId, int pageIndex, RectF frame, float rotation = 0f, RectF? crop = null)
    {
        if (string.IsNullOrEmpty(assetId)) throw new ArgumentException("A picture needs its data.", nameof(assetId));
        if (frame.IsEmpty || !float.IsFinite(frame.Left) || !float.IsFinite(frame.Top) || !float.IsFinite(frame.Right) || !float.IsFinite(frame.Bottom))
            throw new ArgumentException("A picture needs a place on the page.", nameof(frame));
        Id = id; Z = z; AssetId = assetId; PageIndex = Math.Max(pageIndex, -1);
        Frame = frame;
        Rotation = float.IsFinite(rotation) ? MathF.IEEERemainder(rotation, MathF.Tau) : 0f;
        Crop = Valid(crop ?? FullCrop);
        Bounds = Rotation == 0f ? Frame : Frame.Transform(RotationMatrix);
    }

    /// <summary>Turns the unrotated frame into what is on the page.</summary>
    public Matrix3x2 RotationMatrix => Rotation == 0f ? Matrix3x2.Identity : Matrix3x2.CreateRotation(Rotation, new Vector2(Frame.CenterX, Frame.CenterY));

    private static RectF Valid(RectF c)
    {
        if (c.IsEmpty || !float.IsFinite(c.Left + c.Top + c.Right + c.Bottom)) return FullCrop;
        var r = new RectF(Math.Clamp(c.Left, 0f, 1f), Math.Clamp(c.Top, 0f, 1f), Math.Clamp(c.Right, 0f, 1f), Math.Clamp(c.Bottom, 0f, 1f));
        return r.Width < 0.005f || r.Height < 0.005f ? FullCrop : r;
    }

    public ImageItem With(RectF? frame = null, float? rotation = null, RectF? crop = null, long? id = null, long? z = null, bool? locked = null, int? layer = null) =>
        new(id ?? Id, z ?? Z, AssetId, PageIndex, frame ?? Frame, rotation ?? Rotation, crop ?? Crop) { Locked = locked ?? Locked, Layer = layer ?? Layer };

    /// <summary>Moved, resized evenly and turned, like ink under the lasso.</summary>
    public ImageItem Transformed(Matrix3x2 m)
    {
        float scale = MathF.Sqrt(MathF.Abs(m.M11 * m.M22 - m.M12 * m.M21));
        var c = Vector2.Transform(new Vector2(Frame.CenterX, Frame.CenterY), m);
        float w = MathF.Max(Frame.Width * scale, MinSize), h = MathF.Max(Frame.Height * scale, MinSize);
        return With(frame: RectF.FromCenter(c.X, c.Y, w / 2, h / 2), rotation: Rotation + MathF.Atan2(m.M12, m.M11));
    }

    /// <summary>The point in the frame's own unrotated coordinates.</summary>
    public Vector2 ToFrame(Vector2 page) =>
        Rotation == 0f ? page : Vector2.Transform(page, Matrix3x2.CreateRotation(-Rotation, new Vector2(Frame.CenterX, Frame.CenterY)));

    public bool Contains(float x, float y)
    {
        var p = ToFrame(new Vector2(x, y));
        return Frame.Contains(p.X, p.Y);
    }

    /// <summary>
    /// Shows another part of the picture without moving or scaling what stays visible: dragging the left edge inwards by a
    /// tenth hides that tenth and leaves the rest where it is.
    /// </summary>
    public ImageItem Cropped(RectF crop)
    {
        crop = Valid(crop);
        float fullW = Frame.Width / Crop.Width, fullH = Frame.Height / Crop.Height;
        float left = Frame.Left - Crop.Left * fullW, top = Frame.Top - Crop.Top * fullH;
        var frame = new RectF(left + crop.Left * fullW, top + crop.Top * fullH, left + crop.Right * fullW, top + crop.Bottom * fullH);
        if (Rotation != 0f)
        {
            // The frame turns around its center, which the crop moves: shift it so the visible part stays put.
            var was = Vector2.Transform(new Vector2(frame.CenterX, frame.CenterY), RotationMatrix);
            frame = frame.Offset(was.X - frame.CenterX, was.Y - frame.CenterY);
        }
        return With(frame: frame, crop: crop);
    }

    /// <summary>Size for a newly added picture: its own size at 96 DPI, made smaller to fit <paramref name="room"/>.</summary>
    public static (float Width, float Height) FitSize(float width, float height, float roomWidth, float roomHeight)
    {
        if (!(width > 0f) || !(height > 0f)) return (200f, 200f);
        float s = MathF.Min(1f, MathF.Min(roomWidth / width, roomHeight / height));
        if (!(s > 0f)) s = 1f;
        return (MathF.Max(width * s, MinSize), MathF.Max(height * s, MinSize));
    }
}
