using Nib.Core.Input;
using Xunit;

namespace Nib.Core.Tests;

public class FlickTrackerTests
{
    private static FlickTracker Moving(double perMs, int samples = 12)
    {
        var t = new FlickTracker();
        for (int i = 0; i < samples; i++) t.Add(i * 8 * perMs, 5, i * 8);
        return t;
    }

    [Fact]
    public void Speed_comes_from_the_last_samples()
    {
        var (x, y) = Moving(1.5).Velocity(11 * 8);
        Assert.Equal(1500, x, 3);
        Assert.Equal(0, y, 3);
    }

    [Fact]
    public void A_pointer_that_came_to_rest_throws_nothing() => Assert.Equal((0d, 0d), Moving(2).Velocity(11 * 8 + 120));

    [Fact]
    public void One_sample_has_no_speed()
    {
        Assert.Equal((0d, 0d), Moving(2, samples: 1).Velocity(0));
        var t = Moving(2);
        t.Reset();
        Assert.Equal((0d, 0d), t.Velocity(88));
    }

    [Fact]
    public void Momentum_carries_on_in_the_same_direction()
    {
        Assert.Equal(499, FlickTracker.Project(1000), 1);
        Assert.Equal(-499, FlickTracker.Project(-1000), 1);
    }
}
