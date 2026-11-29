namespace DesktopGuard.Core.State;

using DesktopGuard.Core.DesktopScanning;
using DesktopGuard.Core.Shortcuts;

public sealed record DesktopEvent(
    string FileName,
    string Path,
    DateTimeOffset TimestampUtc,
    DesktopEventKind Kind = DesktopEventKind.EntrySeen,
    DesktopEventOutcome Outcome = DesktopEventOutcome.None,
    DesktopEventReason Reason = DesktopEventReason.None,
    DesktopActivityAction? Action = null,
    ShortcutOperation? Operation = null,
    ShortcutStatus? Status = null,
    DesktopRootKind? RootKind = null,
    Guid? ShortcutId = null,
    Guid? RelatedShortcutId = null,
    int? SystemErrorCode = null);
