using System;
using System.Linq;
using Nib.Core.Ink;
using Nib.Core.Serialization;
using Xunit;

namespace Nib.Core.Tests;

public class PressureCurveEditTests
{
    [Fact]
    public void Points_move_between_their_neighbors_and_the_ends_only_up_and_down()
    {
        var c = PressureCurve.Soft.WithCalibration(0.1f, 0.8f);
        var left = PressureCurveEdit.Move(c, 1, -5f, 2f);
        Assert.Equal(PressureCurveKind.Custom, left.Kind);
        Assert.Equal(PressureCurveEdit.MinGap, left.Points[1].X, 4);
        Assert.Equal(1f, left.Points[1].Y);
        Assert.Equal(0.1f, left.InputMin);
        Assert.Equal(0.8f, left.InputMax);
        var right = PressureCurveEdit.Move(c, 1, 5f, 0.5f);
        Assert.Equal(c.Points[2].X - PressureCurveEdit.MinGap, right.Points[1].X, 4);
        Assert.Equal((0f, 0.3f), PressureCurveEdit.Move(c, 0, 0.5f, 0.3f).Points[0]);
        Assert.Equal((1f, 0.6f), PressureCurveEdit.Move(c, 3, 0.5f, 0.6f).Points[3]);
        Assert.Same(c, PressureCurveEdit.Move(c, 9, 0.5f, 0.5f));
        Assert.Same(c, PressureCurveEdit.Move(c, 1, float.NaN, 0.5f));
    }

    [Fact]
    public void Points_are_added_up_to_the_limit_and_removed_except_the_ends()
    {
        var c = PressureCurveEdit.Insert(PressureCurve.Linear, 0.5f, 0.8f, out int i);
        Assert.Equal(1, i);
        Assert.Equal(new[] { (0f, 0f), (0.5f, 0.8f), (1f, 1f) }, c.Points);
        Assert.Equal(0.8f, c.Evaluate(0.5f), 2);
        Assert.Same(c, PressureCurveEdit.Insert(c, 0.001f, 0f, out i));
        Assert.Equal(-1, i);
        Assert.Same(c, PressureCurveEdit.Remove(c, 0));
        Assert.Same(c, PressureCurveEdit.Remove(c, 2));
        Assert.Equal(2, PressureCurveEdit.Remove(c, 1).Points.Count);
        for (int k = 1; k < 20; k++) c = PressureCurveEdit.Insert(c, k / 20f + 0.01f, k / 20f, out _);
        Assert.Equal(PressureCurveEdit.MaxPoints, c.Points.Count);
    }

    [Fact]
    public void Hit_finds_the_nearest_point_in_reach()
    {
        var c = PressureCurve.Soft;
        Assert.Equal(1, PressureCurveEdit.Hit(c, 0.27f, 0.43f, 0.06f, 0.1f));
        Assert.Equal(-1, PressureCurveEdit.Hit(c, 0.45f, 0.1f, 0.06f, 0.1f));
    }

    [Fact]
    public void Any_row_of_edits_gives_a_rising_curve_that_survives_saving()
    {
        var rnd = new Random(7);
        var c = PressureCurveEdit.AsCustom(PressureCurve.Firm);
        for (int n = 0; n < 3000; n++)
        {
            float x = (float)rnd.NextDouble() * 1.4f - 0.2f, y = (float)rnd.NextDouble() * 1.4f - 0.2f;
            c = rnd.Next(4) switch
            {
                0 => PressureCurveEdit.Insert(c, x, y, out _),
                1 => PressureCurveEdit.Remove(c, rnd.Next(c.Points.Count)),
                _ => PressureCurveEdit.Move(c, rnd.Next(c.Points.Count), x, y),
            };
            Assert.Equal(0f, c.Points[0].X);
            Assert.Equal(1f, c.Points[^1].X);
            for (int i = 1; i < c.Points.Count; i++) Assert.True(c.Points[i].X > c.Points[i - 1].X);
            Assert.InRange(c.Evaluate(x), 0f, 1f);
        }
        var settings = new Nib.Core.Model.AppSettings();
        settings.Pens[0] = settings.Pens[0] with { Dynamics = new PenDynamics { Curve = c } };
        var back = NibJson.DeserializeSettings(NibJson.Serialize(settings))!;
        Assert.Equal(c.Points.Count, back.Pens[0].Dynamics.Curve.Points.Count);
        Assert.Equal(PressureCurveKind.Custom, back.Pens[0].Dynamics.Curve.Kind);
    }
}
