using TouchNStars.Server.Controllers;
using Xunit;

namespace TouchNStars.Tests;

public class PinsControllerSameValueTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(128, 128, true)]
    [InlineData(128, 0, false)]
    [InlineData(6.3, 6.3f, true)]      // the device answers with a float
    [InlineData(5.004, 5.0, true)]     // the polling rounds to two decimals
    [InlineData(5.1, 5.0, false)]
    [InlineData(25.6, 6.5, false)]
    [InlineData(double.NaN, 6.5, false)]
    [InlineData(1.0, double.NaN, false)]
    public void ComparesTheRequestedWithTheRealValue(object requested, object actual, bool same)
    {
        Assert.Equal(same, PinsController.SameValue(requested, actual));
    }

    [Fact]
    public void AnUnknownValueIsNotTheRequestedOne()
    {
        Assert.False(PinsController.SameValue(1.0, null));
        Assert.False(PinsController.SameValue(true, null));
    }
}
