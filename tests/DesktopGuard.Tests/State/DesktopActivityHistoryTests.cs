using DesktopGuard.Core.State;

namespace DesktopGuard.Tests.State;

[TestClass]
public sealed class DesktopActivityHistoryTests
{
    [TestMethod]
    public void Append_PrunesExpiredAndFutureEventsAndNormalizesTimestamp()
    {
        DateTimeOffset now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        DesktopEvent expired = new("Expired.lnk", @"C:\Desktop\Expired.lnk", now.AddDays(-91));
        DesktopEvent future = new("Future.lnk", @"C:\Desktop\Future.lnk", now.AddMinutes(1));
        DesktopGuardState state = new() { Events = [expired, future] };
        DesktopEvent added = new("Current.lnk", @"C:\Desktop\Current.lnk", now.ToOffset(TimeSpan.FromHours(1)));

        DesktopGuardState updated = DesktopActivityHistory.Append(state, added);

        Assert.HasCount(1, updated.Events);
        Assert.AreEqual("Current.lnk", updated.Events[0].FileName);
        Assert.AreEqual(now, updated.Events[0].TimestampUtc);
    }

    [TestMethod]
    public void Append_KeepsTheNewestEventsAtCapacity()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string path = Path.Combine(@"C:\Desktop", "App.lnk");
        DesktopEvent[] existing = Enumerable.Range(0, InventoryReconciler.MaximumEventCount)
            .Select(index => new DesktopEvent("App.lnk", path, now.AddSeconds(index - 10_000)))
            .ToArray();
        DesktopGuardState state = new() { Events = [.. existing] };

        DesktopGuardState updated = DesktopActivityHistory.Append(
            state,
            new DesktopEvent("App.lnk", path, now));

        Assert.HasCount(InventoryReconciler.MaximumEventCount, updated.Events);
        Assert.AreEqual(now, updated.Events[^1].TimestampUtc);
        Assert.IsFalse(updated.Events.Any(item => item.TimestampUtc == existing[0].TimestampUtc));
    }
}
