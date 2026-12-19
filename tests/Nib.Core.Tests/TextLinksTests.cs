using System.Collections.Immutable;
using System.Linq;
using Nib.Core.Model;
using Xunit;

namespace Nib.Core.Tests;

public class TextLinksTests
{
    private static RichText Text(params Paragraph[] p) => new() { Paragraphs = p.ToImmutableArray() };
    private static Paragraph Para(params TextRun[] runs) => new() { Runs = runs.ToImmutableArray() };
    private static TextRun Run(string t, string? link = null) => new(t, TextStyle.Default with { Link = link });

    [Fact]
    public void Links_are_read_by_position_and_set_back()
    {
        var text = Text(Para(Run("see "), Run("cells", "nib:page/1")), Para(Run("and "), Run("osmosis", "nib:page/2"), Run(" too")));
        var spans = TextLinks.Of(text);
        Assert.Equal(new[] { new LinkSpan(4, 9, "nib:page/1"), new LinkSpan(14, 21, "nib:page/2") }, spans);
        var back = TextLinks.With(TextLinks.With(text, System.Array.Empty<LinkSpan>()), spans);
        for (int i = 0; i < 2; i++) Assert.Equal(text.Paragraphs[i].Runs.ToArray(), back.Paragraphs[i].Runs.ToArray());
    }

    [Fact]
    public void A_link_can_start_in_the_middle_of_a_run_and_cross_paragraphs()
    {
        var t = TextLinks.With(Text(Para(Run("abcdef")), Para(Run("ghi"))), new[] { new LinkSpan(3, 9, "x") });
        Assert.Equal(new[] { "abc", "def" }, t.Paragraphs[0].Runs.Select(r => r.Text));
        Assert.Equal(new[] { "gh", "i" }, t.Paragraphs[1].Runs.Select(r => r.Text));
        Assert.Equal("x", t.Paragraphs[0].Runs[1].Style.Link);
        Assert.Null(t.Paragraphs[1].Runs[1].Style.Link);
        Assert.Equal("abcdef\nghi", t.PlainText);
    }

    [Fact]
    public void One_link_with_a_bold_word_is_one_span()
    {
        var bold = new TextRun("b", TextStyle.Default with { Flags = TextStyleFlags.Bold, Link = "x" });
        Assert.Equal(new[] { new LinkSpan(0, 3, "x") }, TextLinks.Of(Text(Para(Run("a", "x"), bold, Run("c", "x")))));
    }

    [Fact]
    public void Deleted_words_leave_no_link_and_empty_lines_stay()
    {
        var t = TextLinks.With(Text(Para(Run("")), Para(Run("a"))), new[] { new LinkSpan(1, 1, "x") });
        Assert.Single(t.Paragraphs[0].Runs);
        Assert.Empty(TextLinks.Of(t));
    }
}
