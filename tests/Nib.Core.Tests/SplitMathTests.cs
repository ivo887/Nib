using Nib.Core.Model;
using Xunit;

namespace Nib.Core.Tests;

public class SplitMathTests
{
    [Theory]
    [InlineData(0.5, 1200, 0.5)]
    [InlineData(0.1, 1200, 0.25)]
    [InlineData(0.95, 1200, 0.75)]
    [InlineData(0.505, 1200, 0.5)] // snaps to the middle
    [InlineData(0.6, 1200, 0.6)]
    [InlineData(0.6, 500, 0.5)]
    [InlineData(double.NaN, 1200, 0.5)]
    public void The_divider_stays_where_both_pages_can_be_used(double ratio, double width, double expected) =>
        Assert.Equal(expected, SplitMath.Clamp(ratio, width), 6);

    [Fact]
    public void Two_pages_need_room() { Assert.False(SplitMath.Fits(599)); Assert.True(SplitMath.Fits(600)); }
}
