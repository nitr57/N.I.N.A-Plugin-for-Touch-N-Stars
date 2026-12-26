using System;
using System.Collections.Generic;
using NINA.Core.Enum;
using TouchNStars.Server;
using Xunit;

namespace TouchNStars.Tests;

public class MountControlSocketStopTests
{
    [Fact]
    public void AFailedStopOfTheFirstAxisStillStopsTheSecond()
    {
        var stops = new List<(TelescopeAxes, int)>();

        Assert.Throws<InvalidOperationException>(() => MountControlSocket.StopAll((axis, sign) =>
        {
            stops.Add((axis, sign));
            if (axis == TelescopeAxes.Primary)
            {
                throw new InvalidOperationException("not confirmed");
            }
        }));

        Assert.Equal([(TelescopeAxes.Primary, 0), (TelescopeAxes.Secondary, 0)], stops);
    }
}
