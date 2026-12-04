using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Folio.Core;
using Xunit;

namespace Folio.UnitTests;

public sealed class FlightAnimationTests
{
    [Fact]
    public void PartitionBatch_EnforcesCapOfTwelveAnimatedCardsAndCoalescesExcess()
    {
        List<Guid> items = Enumerable.Range(0, 15).Select(_ => Guid.NewGuid()).ToList();

        FlightPlanResult<Guid> result = FlightAnimationLogic.PartitionBatch(items, animationsEnabled: true);

        Assert.Equal(12, result.AnimatedItems.Count);
        Assert.Equal(3, result.CoalescedItems.Count);
        Assert.Equal(items.Take(12), result.AnimatedItems);
        Assert.Equal(items.Skip(12), result.CoalescedItems);
    }

    [Fact]
    public void PartitionBatch_WhenAnimationsDisabled_SkipsAllFlightAnimations()
    {
        List<Guid> items = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToList();

        FlightPlanResult<Guid> result = FlightAnimationLogic.PartitionBatch(items, animationsEnabled: false);

        Assert.Empty(result.AnimatedItems);
        Assert.Equal(8, result.CoalescedItems.Count);
    }

    [Fact]
    public void DispatchWithMockCompletion_KeepsAnimatedCardsInGridUntilAnimationFinishes()
    {
        var gridItems = new List<Guid> { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var pendingCallbacks = new List<Guid>();

        FlightAnimationLogic.DispatchWithMockCompletion(
            gridItems.ToList(),
            animationsEnabled: true,
            onStartAnimation: id => pendingCallbacks.Add(id),
            onFinalizeItem: id => gridItems.Remove(id));

        // Before animations complete, all 3 thumbnails remain visible in the grid.
        Assert.Equal(3, gridItems.Count);
        Assert.Equal(3, pendingCallbacks.Count);

        // Simulate completion of each Compositor animation batch.
        foreach (Guid completed in pendingCallbacks)
        {
            gridItems.Remove(completed);
        }

        Assert.Empty(gridItems);
    }

    [Fact]
    public void EvaluateCurvedPathPoint_ArcsAboveStraightChordMidpoint()
    {
        var start = new Vector2(500f, 300f);
        var end = new Vector2(100f, 300f);

        Vector3 mid = FlightAnimationLogic.EvaluateCurvedPathPoint(start, end, 0.5f);

        Assert.Equal(300f, mid.X, precision: 2);
        Assert.True(mid.Y < 300f, "Expected curved Bezier control elevation above the chord.");
    }
}
