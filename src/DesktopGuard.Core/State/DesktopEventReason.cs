namespace DesktopGuard.Core.State;

public enum DesktopEventReason
{
    None,
    NoMatchingParkedIdentity,
    IdentityUnavailable,
    MatchingParkedRuleUnavailable,
    SourceChanged,
    SourceMissing,
    RootIncomplete,
    FileNotStable,
    AccessDenied,
    FileLocked,
    InvalidState,
    InvalidPath,
    DestinationConflict,
    RecoveryUnavailable,
    AmbiguousRecovery,
    IoFailure,
    OperationInterrupted,
    Other,
}
