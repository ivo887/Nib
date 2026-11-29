using Microsoft.UI.Input;
using Windows.Foundation;

namespace Nib.App.Ink;

/// <summary>
/// One pointer sample for the page's input handlers. Pen and touch come from the page's own input source on the ink thread:
/// then it just wraps that <see cref="PointerPoint"/> and reads through to it (pen tilt and stroke prediction use
/// <see cref="Native"/>). The mouse comes from XAML on the UI thread, whose <see cref="PointerPoint"/> can't be read on the
/// ink thread (RPC_E_WRONG_THREAD), so <see cref="Copy"/> takes the values the handlers need on the UI thread.
/// </summary>
internal readonly struct InputPoint
{
    private readonly PointerPoint? _native;
    private readonly uint _id;
    private readonly PointerDeviceType _type;
    private readonly Point _position;
    private readonly ulong _timestamp;
    private readonly bool _inContact, _left, _right, _middle, _horizontalWheel;
    private readonly int _wheelDelta;
    private readonly Rect _contactRect;

    /// <summary>A point of the page's own input source (same thread).</summary>
    public InputPoint(PointerPoint native)
    {
        this = default;
        _native = native;
    }

    private InputPoint(uint id, PointerDeviceType type, Point position, ulong timestamp, bool inContact,
        bool left, bool right, bool middle, int wheelDelta, bool horizontalWheel, Rect contactRect)
    {
        _native = null;
        _id = id; _type = type; _position = position; _timestamp = timestamp; _inContact = inContact;
        _left = left; _right = right; _middle = middle; _wheelDelta = wheelDelta; _horizontalWheel = horizontalWheel;
        _contactRect = contactRect;
    }

    /// <summary>Copies a XAML (UI-thread) point so the ink thread can use it. Call on the thread that owns <paramref name="p"/>.</summary>
    public static InputPoint Copy(PointerPoint p)
    {
        var pr = p.Properties;
        return new InputPoint(p.PointerId, p.PointerDeviceType, p.Position, p.Timestamp, p.IsInContact,
            pr.IsLeftButtonPressed, pr.IsRightButtonPressed, pr.IsMiddleButtonPressed, pr.MouseWheelDelta, pr.IsHorizontalMouseWheel,
            p.PointerDeviceType == PointerDeviceType.Touch ? pr.ContactRect : default);
    }

    /// <summary>The page source's own point (pen, touch), or null for a copied (mouse) point.</summary>
    public PointerPoint? Native => _native;

    public uint PointerId => _native?.PointerId ?? _id;
    public PointerDeviceType PointerDeviceType => _native?.PointerDeviceType ?? _type;
    public Point Position => _native?.Position ?? _position;
    public ulong Timestamp => _native?.Timestamp ?? _timestamp;
    public bool IsInContact => _native?.IsInContact ?? _inContact;

    public bool IsLeftButtonPressed => _native?.Properties.IsLeftButtonPressed ?? _left;
    public bool IsRightButtonPressed => _native?.Properties.IsRightButtonPressed ?? _right;
    public bool IsMiddleButtonPressed => _native?.Properties.IsMiddleButtonPressed ?? _middle;
    public int MouseWheelDelta => _native?.Properties.MouseWheelDelta ?? _wheelDelta;
    public bool IsHorizontalMouseWheel => _native?.Properties.IsHorizontalMouseWheel ?? _horizontalWheel;

    // Pen and touch. A copied point (mouse, or a touch that reached XAML) has no pen state; a copied touch keeps its contact rect.
    public bool IsEraser => _native?.Properties.IsEraser ?? false;
    public bool IsInverted => _native?.Properties.IsInverted ?? false;
    public bool IsBarrelButtonPressed => _native?.Properties.IsBarrelButtonPressed ?? false;
    public float Pressure => _native?.Properties.Pressure ?? 0.5f;
    public Rect ContactRect => _native?.Properties.ContactRect ?? _contactRect;
}
