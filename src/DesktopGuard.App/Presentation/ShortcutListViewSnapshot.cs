namespace DesktopGuard.App.Presentation;

internal sealed record ShortcutListViewSnapshot(
    IReadOnlyList<ShortcutListPresentationRow> VisibleRows,
    int AllCount,
    int NeedsReviewCount,
    int ApprovedCount,
    int RecoveryCount);
