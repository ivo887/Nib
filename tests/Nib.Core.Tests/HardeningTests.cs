using System;
using System.Linq;
using Nib.Core.Editing;
using Nib.Core.Model;
using Nib.Core.Serialization;
using Xunit;

namespace Nib.Core.Tests;

/// <summary>Damaged data must be rejected cleanly (one bad row never takes a page or a list down with it).</summary>
public class HardeningTests
{
    private static byte[] TextHeader(float x = 10, float y = 20, float width = 300, float measured = 0)
    {
        var w = new VarintWriter();
        w.Byte(TextCodec.Version);
        w.Single(x); w.Single(y); w.Single(width); w.Single(measured);
        return w.ToArray();
    }

    private static byte[] Concat(byte[] a, params byte[][] more) => more.Aggregate(a, (acc, b) => acc.Concat(b).ToArray());

    private static byte[] UVar(ulong v)
    {
        var w = new VarintWriter();
        w.UVar(v);
        return w.ToArray();
    }

    [Fact]
    public void A_huge_paragraph_count_is_rejected_before_allocating()
    {
        var blob = Concat(TextHeader(), UVar(2_000_000_000)); // claims 2 billion paragraphs in a few bytes
        Assert.Throws<FormatException>(() => TextCodec.Decode(1, 1, blob));
        var beyondInt = Concat(TextHeader(), UVar(ulong.MaxValue >> 1)); // used to throw OverflowException, which nothing caught
        Assert.Throws<FormatException>(() => TextCodec.Decode(1, 1, beyondInt));
    }

    [Fact]
    public void Text_box_with_damaged_coordinates_is_rejected()
    {
        var blob = Concat(TextHeader(x: float.NaN), UVar(0));
        Assert.Throws<FormatException>(() => TextCodec.Decode(1, 1, blob));
    }

    [Fact]
    public void Valid_text_still_round_trips()
    {
        var t = new TextContainer(5, 3, 40, 50, 250, RichText.FromPlain("Hello\nWorld"));
        var back = TextCodec.Decode(5, 3, TextCodec.Encode(t));
        Assert.Equal("Hello\nWorld", back.Text.PlainText);
        Assert.Equal(250, back.Width);
    }

    [Fact]
    public void Stroke_with_a_damaged_width_is_rejected()
    {
        var s = TestStrokes.Make(TestStrokes.Line(0, 0, 40, 0, 6));
        var blob = InkCodec.Encode(s);
        // Header: version, kind, flags, color (4 bytes), then the width as a float at offset 7.
        BitConverter.GetBytes(float.PositiveInfinity).CopyTo(blob, 7);
        Assert.Throws<FormatException>(() => InkCodec.Decode(1, 1, blob));
    }

    [Fact]
    public void Damaged_layout_or_defaults_json_falls_back_instead_of_throwing()
    {
        Assert.Null(NibJson.DeserializePageLayout("{\"Mode\": \"no such mode\""));
        Assert.Null(NibJson.DeserializePageDefaults("not json at all"));
        Assert.NotNull(NibJson.DeserializePageLayout(NibJson.Serialize(new PageLayout())));
    }

    [Fact]
    public void Undo_keeps_the_newest_steps_up_to_its_limit()
    {
        var page = new Page(1, "", new PageLayout());
        page.Undo.Limit = 3;
        for (int i = 0; i < 5; i++) page.Execute(StrokesCommand.Add(TestStrokes.Make(TestStrokes.Line(0, i * 10, 40, i * 10, 6), id: 100 + i, z: i + 1)));
        Assert.Equal(3, page.Undo.UndoCount);
        while (page.UndoLast()) { }
        Assert.Equal(new long[] { 100, 101 }, page.Strokes.Select(s => s.Id).ToArray()); // the two oldest can no longer be undone
    }
}
