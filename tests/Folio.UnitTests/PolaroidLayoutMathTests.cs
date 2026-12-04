using System;
using System.Collections.Generic;
using Folio.Core;
using Xunit;

namespace Folio.UnitTests;

public sealed class PolaroidLayoutMathTests
{
    [Fact]
    public void ComputeDeterministicTilt_AlwaysWithinBoundsAndReproducible()
    {
        Guid sample = Guid.Parse("7A91C452-2F1E-4D18-9A41-3C82B917E401");
        double first = PolaroidLayoutMath.ComputeDeterministicTilt(sample);
        double second = PolaroidLayoutMath.ComputeDeterministicTilt(sample);
        Assert.Equal(first, second);

        var observedAngles = new HashSet<double>();
        for (int i = 0; i < 1000; i++)
        {
            double tilt = PolaroidLayoutMath.ComputeDeterministicTilt(Guid.NewGuid());
            Assert.InRange(tilt, -2.5, 2.5);
            observedAngles.Add(tilt);
        }

        Assert.True(observedAngles.Count >= 9, $"Expected broad tilt distribution across [-2.5, +2.5], got {observedAngles.Count} values.");
    }
}
