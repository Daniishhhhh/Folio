using System;
using System.Collections.Generic;
using System.Numerics;

namespace Folio.Core;

public sealed record FlightPlanResult<T>(
    IReadOnlyList<T> AnimatedItems,
    IReadOnlyList<T> CoalescedItems);

/// <summary>
/// Pure scheduling, <c>N = 12</c> concurrency capping, reduced-motion bypass,
/// cubic-Bezier arc sampling, and post-animation grid completion logic (Task 4.7, Rules.md UI-03).
/// </summary>
public static class FlightAnimationLogic
{
    public const int MaxSimultaneousFlights = 12;
    public const int FlightDurationMilliseconds = 380;
    public const int StaggerMilliseconds = 20;

    public static FlightPlanResult<T> PartitionBatch<T>(
        IReadOnlyList<T> items,
        bool animationsEnabled)
    {
        ArgumentNullException.ThrowIfNull(items);

        if (items.Count == 0 || !animationsEnabled)
        {
            return new FlightPlanResult<T>([], items);
        }

        if (items.Count <= MaxSimultaneousFlights)
        {
            return new FlightPlanResult<T>(items, []);
        }

        List<T> animated = new(MaxSimultaneousFlights);
        List<T> coalesced = new(items.Count - MaxSimultaneousFlights);

        for (int i = 0; i < items.Count; i++)
        {
            if (i < MaxSimultaneousFlights)
            {
                animated.Add(items[i]);
            }
            else
            {
                coalesced.Add(items[i]);
            }
        }

        return new FlightPlanResult<T>(animated, coalesced);
    }

    public static Vector3 EvaluateCurvedPathPoint(Vector2 start, Vector2 end, float t)
    {
        float clampedT = Math.Clamp(t, 0.0f, 1.0f);
        float midX = (start.X + end.X) * 0.5f;
        float midY = Math.Min(start.Y, end.Y) - 48.0f;
        var control = new Vector2(midX, midY);

        float oneMinusT = 1.0f - clampedT;
        Vector2 pos = (oneMinusT * oneMinusT * start) +
                      (2.0f * oneMinusT * clampedT * control) +
                      (clampedT * clampedT * end);

        return new Vector3(pos.X, pos.Y, 0.0f);
    }

    public static void DispatchWithMockCompletion(
        IReadOnlyList<Guid> departingIds,
        bool animationsEnabled,
        Action<Guid> onStartAnimation,
        Action<Guid> onFinalizeItem)
    {
        ArgumentNullException.ThrowIfNull(departingIds);
        ArgumentNullException.ThrowIfNull(onStartAnimation);
        ArgumentNullException.ThrowIfNull(onFinalizeItem);

        FlightPlanResult<Guid> partitioned = PartitionBatch(departingIds, animationsEnabled);

        foreach (Guid coalesced in partitioned.CoalescedItems)
        {
            onFinalizeItem(coalesced);
        }

        foreach (Guid animated in partitioned.AnimatedItems)
        {
            onStartAnimation(animated);
        }
    }
}
