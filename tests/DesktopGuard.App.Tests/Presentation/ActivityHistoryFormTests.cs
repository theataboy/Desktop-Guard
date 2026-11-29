using System.Threading;
using System.Windows.Forms;
using DesktopGuard.App;
using DesktopGuard.Core.DesktopScanning;
using DesktopGuard.Core.Shortcuts;
using DesktopGuard.Core.State;

namespace DesktopGuard.App.Tests.Presentation;

[TestClass]
public sealed class ActivityHistoryFormTests
{
    [TestMethod]
    public void Dialog_UsesTrackedParkedShortcutWhenHistoryHasNoRecordForIt()
    {
        RunOnSta(() =>
        {
            string root = @"C:\Users\Tester\Desktop";
            Guid parkedId = Guid.NewGuid();
            TrackedShortcut parked = new(parkedId, DesktopRootKind.User, root, "Old.lnk",
                Path.Combine(root, "Old.lnk"), ShortcutStatus.Parked, ShortcutStatus.Pending,
                ShortcutOperation.None, Guid.NewGuid());
            DesktopEvent seen = new("New.lnk", Path.Combine(root, "New.lnk"), DateTimeOffset.UtcNow,
                DesktopEventKind.AutoParkingScheduled, RelatedShortcutId: parkedId);

            using ActivityHistoryForm dialog = new([seen], [parked]);
            DataGridView grid = GetDescendants(dialog).OfType<DataGridView>().Single();
            Assert.AreEqual(seen.Path, grid.Rows[0].Cells["path"].Value);
            StringAssert.Contains((string)grid.Rows[0].Cells["details"].Value!, "Old.lnk");
        });
    }

    [TestMethod]
    public void Dialog_ShowsNewestEventsAndFiltersByShortcutNameOrPath()
    {
        RunOnSta(() =>
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid shortcutId = Guid.NewGuid();
            Guid parkedRuleId = Guid.NewGuid();
            string desktop = @"C:\Users\Tester\Desktop";
            string name = "Creality Print 7.3.lnk";
            DesktopEvent[] events =
            [
                new("Previously Parked.lnk", Path.Combine(desktop, "Previously Parked.lnk"), now.AddMinutes(-2),
                    DesktopEventKind.ActionSucceeded, DesktopEventOutcome.Succeeded, Action: DesktopActivityAction.Park,
                    Operation: ShortcutOperation.Parking, Status: ShortcutStatus.Parked,
                    RootKind: DesktopRootKind.User, ShortcutId: parkedRuleId),
                new(name, Path.Combine(desktop, name), now.AddMinutes(-1), DesktopEventKind.EntrySeen,
                    DesktopEventOutcome.ScheduledForAutoParking, Action: DesktopActivityAction.AutoPark,
                    RootKind: DesktopRootKind.User, ShortcutId: shortcutId, RelatedShortcutId: parkedRuleId),
                new(name, Path.Combine(desktop, name), now, DesktopEventKind.ActionFailed,
                    DesktopEventOutcome.Failed, DesktopEventReason.FileLocked, DesktopActivityAction.AutoPark,
                    ShortcutOperation.Parking, ShortcutStatus.Pending, DesktopRootKind.User,
                    shortcutId, parkedRuleId, unchecked((int)0x80070020)),
                new(name, Path.Combine(desktop, name), now.AddSeconds(1), DesktopEventKind.NotificationRequested,
                    RootKind: DesktopRootKind.User, ShortcutId: shortcutId),
            ];

            using ActivityHistoryForm dialog = new(events);
            Assert.AreEqual("Activity history", dialog.Text);
            dialog.Show();
            System.Windows.Forms.Application.DoEvents();

            Control[] controls = GetDescendants(dialog).ToArray();
            TextBox searchBox = controls.OfType<TextBox>().Single();
            DataGridView grid = controls.OfType<DataGridView>().Single();
            Assert.IsTrue(controls.OfType<Label>().Any(label =>
                label.Text.Contains("cannot identify which program created a shortcut", StringComparison.Ordinal)));
            Assert.AreEqual(4, grid.Rows.Count);
            CollectionAssert.AreEqual(
                new[] { "Time", "Shortcut", "Original path", "Location", "Status", "Event", "Details" },
                grid.Columns.Cast<DataGridViewColumn>().Select(column => column.HeaderText).ToArray());
            Assert.AreEqual("Notification requested", grid.Rows[0].Cells["event"].Value);
            Assert.AreEqual("Pending review", grid.Rows[1].Cells["status"].Value);
            StringAssert.Contains((string)grid.Rows[1].Cells["details"].Value!, "The shortcut was in use.");
            StringAssert.Contains((string)grid.Rows[1].Cells["details"].Value!, "0x80070020");
            StringAssert.Contains((string)grid.Rows[1].Cells["details"].Value!, "Previously Parked.lnk");
            Assert.AreEqual("Parked in recovery", grid.Rows[3].Cells["status"].Value);

            searchBox.Text = "Creality Print";
            Assert.AreEqual(3, grid.Rows.Count);
            Assert.IsTrue(grid.Visible);

            searchBox.Text = "not found";
            System.Windows.Forms.Application.DoEvents();
            Assert.AreEqual(0, grid.Rows.Count);
            Assert.IsFalse(grid.Visible);
            Assert.IsTrue(controls.OfType<Label>().Any(label => label.Visible
                && label.Text == "No activity has been recorded yet."));
        });
    }

    private static IEnumerable<Control> GetDescendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (Control descendant in GetDescendants(child))
            {
                yield return descendant;
            }
        }
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        Thread uiThread = new(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();

        Assert.IsTrue(uiThread.Join(TimeSpan.FromSeconds(15)), "The activity history UI check did not finish.");
        if (failure is not null)
        {
            throw new AssertFailedException($"The activity history UI check failed: {failure}");
        }
    }
}
