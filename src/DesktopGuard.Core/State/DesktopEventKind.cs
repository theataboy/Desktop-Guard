namespace DesktopGuard.Core.State;

public enum DesktopEventKind
{
    EntrySeen,
    EntryMissing,
    AutoParkingScheduled,
    AutoParkingEvaluated,
    AutoParkingDeferred,
    AutoParkingCanceled,
    ActionStarted,
    ActionSucceeded,
    ActionFailed,
    NeedsRecovery,
    NotificationRequested,
}
