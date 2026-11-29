using System.Collections.Generic;
using System.Linq;
using Nib.Core.Model;
using Nib.Core.Rendering;
using Xunit;

namespace Nib.Core.Tests;

public class ColorPickerTests
{
    [Fact]
    public void Recent_colors_are_newest_first_unique_opaque_and_capped()
    {
        var recent = new List<uint>();
        Assert.True(RecentColors.Push(recent, 0x00123456));
        Assert.Equal(0xFF123456u, recent[0]);
        Assert.False(RecentColors.Push(recent, 0xFF123456)); // already first: nothing to save
        RecentColors.Push(recent, 0xFFABCDEF);
        RecentColors.Push(recent, 0xFF123456);
        Assert.Equal(new uint[] { 0xFF123456, 0xFFABCDEF }, recent);
        for (uint i = 0; i < 20; i++) RecentColors.Push(recent, 0xFF000000 | i);
        Assert.Equal(RecentColors.Max, recent.Count);
        Assert.Equal(0xFF000013u, recent[0]);
        Assert.Equal(recent.Count, recent.Distinct().Count());
    }

    [Fact]
    public void Recent_colors_from_settings_are_cleaned_up()
    {
        Assert.Empty(RecentColors.Normalize(null));
        var messy = new List<uint> { 0x00FF0000, 0xFFFF0000, 0xFF00FF00 };
        for (uint i = 0; i < 30; i++) messy.Add(0xFF000000 | i);
        var clean = RecentColors.Normalize(messy);
        Assert.Equal(RecentColors.Max, clean.Count);
        Assert.Equal(new uint[] { 0xFFFF0000, 0xFF00FF00 }, clean.Take(2));
        Assert.Empty(new AppSettings().RecentColors);
    }
}
