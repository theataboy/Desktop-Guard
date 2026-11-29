namespace DesktopGuard.Core.State;

public static class DesktopActivityHistory
{
    public static DesktopGuardState Append(DesktopGuardState state, DesktopEvent activity)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(activity);

        DateTimeOffset latestAllowed = activity.TimestampUtc.ToUniversalTime();
        List<DesktopEvent> retained = state.Events
            .Where(item => item.TimestampUtc >= latestAllowed - InventoryReconciler.EventRetention
                && item.TimestampUtc <= latestAllowed)
            .Append(activity with { TimestampUtc = latestAllowed })
            .OrderBy(item => item.TimestampUtc)
            .TakeLast(InventoryReconciler.MaximumEventCount)
            .ToList();

        return state with { Events = retained };
    }
}
