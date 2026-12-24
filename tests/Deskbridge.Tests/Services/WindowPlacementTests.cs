using System.Windows;
using Deskbridge.Core.Settings;
using Deskbridge.Services;
using Size = System.Windows.Size;

namespace Deskbridge.Tests.Services;

/// <summary>The window always opens where it can be seen and moved.</summary>
public sealed class WindowPlacementTests
{
    private static readonly Size Minimum = new(800, 500);
    private static readonly Rect Main = new(0, 0, 1920, 1040);
    private static readonly Rect TwoScreens = new(-1920, 0, 3840, 1080);

    private static Rect Fit(double x, double y, double width, double height, Rect all) =>
        WindowPlacement.Fit(new WindowStateRecord(x, y, width, height, false, true, 280), Minimum, all, Main);

    [Fact]
    public void ASavedPosition_IsUsed_AlsoOnASecondScreen()
    {
        Fit(100, 80, 1300, 800, Main).Should().Be(new Rect(100, 80, 1300, 800));
        Fit(-1800, 80, 1300, 800, TwoScreens).Should().Be(new Rect(-1800, 80, 1300, 800));
    }

    [Theory]
    [InlineData(-1800, 80, 1300, 800)]      // the second screen is gone
    [InlineData(100, 5000, 1300, 800)]
    [InlineData(100, -200, 1300, 800)]      // title bar above the screen
    [InlineData(-32000, -32000, 160, 28)]   // saved while minimised
    [InlineData(double.NaN, 0, 1300, 800)]
    [InlineData(1900, 80, 1300, 800)]       // only a sliver left to grab
    public void APositionNobodyCouldReach_IsCentredInstead(double x, double y, double width, double height)
    {
        var placed = Fit(x, y, width, height, Main);

        Main.Contains(placed).Should().BeTrue($"{placed} has to be on the screen");
        placed.Width.Should().BeGreaterThanOrEqualTo(Minimum.Width);
        (placed.X + placed.Width / 2).Should().BeApproximately(Main.Width / 2, 1);
    }

    [Fact]
    public void OnASmallScreen_TheWindowFits()
    {
        var small = new Rect(0, 0, 1280, 680);
        var placed = WindowPlacement.Fit(WindowStateRecord.Default, Minimum, small, small);
        small.Contains(placed).Should().BeTrue();
        placed.Width.Should().BeLessThan(small.Width * 0.95, "it has to look like a window that can be moved");
        placed.Height.Should().BeLessThan(small.Height * 0.95);
    }
}
