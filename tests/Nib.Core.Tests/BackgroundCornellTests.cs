using Xunit;

namespace Nib.Core.Tests;

/// <summary>Cornell on an endless canvas keeps its defining cue column (it used to render as plain ruled lines).</summary>
public class InfiniteCornellTests
{
    private sealed class LineSink : Nib.Core.Rendering.IBackgroundSink
    {
        public readonly System.Collections.Generic.List<(float X0, float Y0, float X1, float Y1)> Lines = new();
        public void FillRect(Nib.Core.Geometry.RectF r, uint argb) { }
        public void Line(float x0, float y0, float x1, float y1, float width, uint argb) => Lines.Add((x0, y0, x1, y1));
        public void Dot(float x, float y, float radius, uint argb) { }
    }

    [Fact]
    public void InfiniteCornell_DrawsCueColumn_WhenVisible()
    {
        var layout = new Nib.Core.Model.PageLayout { Mode = Nib.Core.Model.PageMode.Infinite, Background = Nib.Core.Model.BackgroundSpec.Cornell };
        var sink = new LineSink();
        Nib.Core.Rendering.BackgroundPattern.Emit(layout, Nib.Core.Geometry.RectF.FromXYWH(0, 0, 800, 600), 1f, sink);
        Assert.Contains(sink.Lines, l => l.X0 == Nib.Core.Rendering.BackgroundPattern.CornellCueWidth && l.X1 == l.X0 && l.Y1 > l.Y0);
    }

    [Fact]
    public void InfiniteCornell_NoCueColumn_WhenScrolledPastIt()
    {
        var layout = new Nib.Core.Model.PageLayout { Mode = Nib.Core.Model.PageMode.Infinite, Background = Nib.Core.Model.BackgroundSpec.Cornell };
        var sink = new LineSink();
        Nib.Core.Rendering.BackgroundPattern.Emit(layout, Nib.Core.Geometry.RectF.FromXYWH(400, 0, 800, 600), 1f, sink);
        Assert.DoesNotContain(sink.Lines, l => l.X1 == l.X0);
    }
}
