using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using Nib.Core.Geometry;
using Nib.Core.Spatial;

namespace Nib.Core.Model;

[Flags]
public enum TextStyleFlags : byte
{
    None = 0,
    Bold = 1,
    Italic = 2,
    Underline = 4,
    Strikethrough = 8,
}

/// <summary>Character formatting of a run.</summary>
public readonly record struct TextStyle(TextStyleFlags Flags, float SizePt, uint Color, uint Highlight, string? Font)
{
    public static readonly TextStyle Default = new(TextStyleFlags.None, 11f, 0xFF1F1F1F, 0, null);
    /// <summary>Where a tap on this text goes: a web address or a Nib page (see <see cref="PageLink"/>). Null: nowhere.</summary>
    public string? Link { get; init; }
    public bool Bold => (Flags & TextStyleFlags.Bold) != 0;
    public bool Italic => (Flags & TextStyleFlags.Italic) != 0;
    public bool Underline => (Flags & TextStyleFlags.Underline) != 0;
    public bool Strikethrough => (Flags & TextStyleFlags.Strikethrough) != 0;
    /// <summary>Font size in page units (points × 96/72).</summary>
    public float SizeUnits => SizePt * 96f / 72f;
}

public sealed record TextRun(string Text, TextStyle Style);

public enum ParagraphKind : byte
{
    Normal = 0,
    Heading1 = 1,
    Heading2 = 2,
    Heading3 = 3,
    Bullet = 4,
    Numbered = 5,
}

/// <summary>A paragraph with its tags. To-Do state is stored per paragraph.</summary>
public sealed record Paragraph
{
    public ParagraphKind Kind { get; init; }
    /// <summary>Indent level 0..8.</summary>
    public int Indent { get; init; }
    public ImmutableArray<TextRun> Runs { get; init; } = ImmutableArray<TextRun>.Empty;
    public ImmutableArray<int> TagIds { get; init; } = ImmutableArray<int>.Empty;
    /// <summary>Checked state for checkbox tags (To Do).</summary>
    public bool Checked { get; init; }

    public string PlainText
    {
        get
        {
            if (Runs.Length == 0) return string.Empty;
            if (Runs.Length == 1) return Runs[0].Text;
            var sb = new StringBuilder();
            foreach (var r in Runs) sb.Append(r.Text);
            return sb.ToString();
        }
    }

    public static Paragraph Plain(string text, TextStyle? style = null) =>
        new() { Runs = ImmutableArray.Create(new TextRun(text, style ?? TextStyle.Default)) };

    public Paragraph WithTag(int tagId, bool on)
    {
        bool has = TagIds.Contains(tagId);
        if (has == on) return this;
        var next = on ? TagIds.Add(tagId) : TagIds.Remove(tagId);
        bool keepChecked = on ? Checked : (Checked && tagId != TagDefinition.ToDo && next.Length > 0);
        return this with { TagIds = next, Checked = keepChecked };
    }
}

/// <summary>Rich text content of a note container. Immutable.</summary>
public sealed record RichText
{
    public ImmutableArray<Paragraph> Paragraphs { get; init; } = ImmutableArray<Paragraph>.Empty;

    public static readonly RichText Empty = new() { Paragraphs = ImmutableArray.Create(Paragraph.Plain(string.Empty)) };

    public static RichText FromPlain(string text, TextStyle? style = null)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var b = ImmutableArray.CreateBuilder<Paragraph>(lines.Length);
        foreach (var l in lines) b.Add(Paragraph.Plain(l, style));
        return new RichText { Paragraphs = b.MoveToImmutable() };
    }

    public string PlainText
    {
        get
        {
            var sb = new StringBuilder();
            for (int i = 0; i < Paragraphs.Length; i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(Paragraphs[i].PlainText);
            }
            return sb.ToString();
        }
    }

    public bool IsBlank
    {
        get
        {
            foreach (var p in Paragraphs)
                if (!string.IsNullOrWhiteSpace(p.PlainText) || p.TagIds.Length > 0) return false;
            return true;
        }
    }

    public RichText ReplaceParagraph(int index, Paragraph p) => this with { Paragraphs = Paragraphs.SetItem(index, p) };
}

/// <summary>A movable text box on the page. Immutable; edits produce a new instance with the same id.</summary>
public sealed class TextContainer : ISpatialItem
{
    public long Id { get; }
    public long Z { get; }
    public float X { get; }
    public float Y { get; }
    /// <summary>Wrap width in page units.</summary>
    public float Width { get; }
    public RichText Text { get; }
    /// <summary>Layout height measured by the renderer (0 until first layout). Persisted so bounds are known before layout.</summary>
    public float MeasuredHeight { get; }

    /// <summary>Renderer cache (text layout). Ink-thread owned.</summary>
    public object? RenderCache { get; set; }
    private float _estimatedHeight = -1f;

    /// <summary>Sticky note: the paper color. 0 for plain text.</summary>
    public uint Paper { get; init; }
    /// <summary>Sticky note: the note is at least this high (page units, text area), and grows with its text.</summary>
    public float MinHeight { get; init; }
    /// <summary>Layer of the page it belongs to.</summary>
    public int Layer { get; init; }

    public bool IsNote => Paper != 0;

    /// <summary>Paper around the text of a sticky note. The sides leave room for tag symbols.</summary>
    public const float NotePadX = TagGutter, NotePadY = 18f;
    public const float NoteSize = 200f;

    /// <summary>Paper colors offered for sticky notes.</summary>
    public static readonly uint[] NoteColors = { 0xFFFFF1A6, 0xFFFFD9A8, 0xFFFFC7C7, 0xFFFBC6E6, 0xFFD9CCFF, 0xFFBFE0FF, 0xFFB9EBE4, 0xFFCBEEB5, 0xFFE9EAEE };

    /// <summary>The paper of a sticky note.</summary>
    public RectF NoteRect => RectF.FromXYWH(X - NotePadX, Y - NotePadY, Width + 2 * NotePadX, MathF.Max(MathF.Max(MeasuredHeight, EstimatedHeight), MinHeight) + 2 * NotePadY);

    /// <summary>A new square sticky note with its top left corner at (x, y).</summary>
    public static TextContainer Note(long id, long z, float x, float y, uint paper, RichText? text = null) =>
        new(id, z, x + NotePadX, y + NotePadY, NoteSize - 2 * NotePadX,
            text ?? RichText.FromPlain(string.Empty, TextStyle.Default with { SizePt = 14f }))
        { Paper = paper | 0xFF000000u, MinHeight = NoteSize - 2 * NotePadY };

    int ISpatialItem.QueryStamp { get; set; }

    public RectF Bounds => IsNote ? NoteRect : RectF.FromXYWH(X - TagGutter, Y, Width + TagGutter, MathF.Max(MeasuredHeight, EstimatedHeight));
    RectF ISpatialItem.Bounds => Bounds;

    /// <summary>Space left of the text for tag symbols.</summary>
    public const float TagGutter = 22f;
    public const float DefaultWidth = 480f;

    public TextContainer(long id, long z, float x, float y, float width, RichText text, float measuredHeight = 0)
    {
        Id = id; Z = z; X = x; Y = y;
        Width = float.IsFinite(width) ? MathF.Max(width, 40f) : 40f;
        Text = text;
        MeasuredHeight = float.IsFinite(measuredHeight) && measuredHeight > 0f ? measuredHeight : 0f;
    }

    /// <summary>Rough height before the renderer has measured the layout.</summary>
    public float EstimatedHeight
    {
        get
        {
            if (_estimatedHeight >= 0f) return _estimatedHeight;
            float h = 0;
            var paras = Text.Paragraphs;
            for (int i = 0; i < paras.Length; i++)
            {
                var p = paras[i];
                var runs = p.Runs;
                float size = runs.Length > 0 ? runs[0].Style.SizeUnits : TextStyle.Default.SizeUnits;
                int chars = 0;
                for (int r = 0; r < runs.Length; r++) chars += runs[r].Text.Length;
                int lines = Math.Max(1, (int)MathF.Ceiling(chars * size * 0.5f / Width));
                h += lines * size * 1.35f;
            }
            return _estimatedHeight = MathF.Max(h, 20f);
        }
    }

    /// <summary>A copy with some of it changed; everything not named stays, note paper and layer included.</summary>
    public TextContainer With(float? x = null, float? y = null, float? width = null, RichText? text = null, float? measuredHeight = null,
        long? id = null, long? z = null, uint? paper = null, float? minHeight = null, int? layer = null) =>
        new(id ?? Id, z ?? Z, x ?? X, y ?? Y, width ?? Width, text ?? Text, measuredHeight ?? MeasuredHeight)
        { Paper = paper ?? Paper, MinHeight = minHeight ?? MinHeight, Layer = layer ?? Layer };

    public TextContainer WithText(RichText text, float measuredHeight = 0) => With(text: text, measuredHeight: measuredHeight);
    public TextContainer MovedTo(float x, float y) => With(x, y);
    public TextContainer WithWidth(float w) => With(width: w, measuredHeight: 0);
    public TextContainer WithMeasuredHeight(float h) => With(measuredHeight: h);
}
