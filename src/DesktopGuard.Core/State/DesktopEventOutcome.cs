namespace DesktopGuard.Core.State;

public enum DesktopEventOutcome
{
    None,
    PendingReview,
    ScheduledForAutoParking,
    ComparedNoMatch,
    ComparedIdentityUnavailable,
    Deferred,
    Started,
    Succeeded,
    Failed,
    Unresolved,
}
