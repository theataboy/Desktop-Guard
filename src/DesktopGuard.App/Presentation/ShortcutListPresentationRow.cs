using DesktopGuard.App.Application;
using DesktopGuard.App.Resources;

namespace DesktopGuard.App.Presentation;

internal sealed record ShortcutListPresentationRow(
    ShortcutListEntry Entry,
    string Location,
    string Status,
    bool NeedsReview,
    bool Approved,
    bool Recovery,
    bool IsHidden = false)
{
    public string DisplayName => IsHidden ? AppStrings.HiddenNameFormat(Entry.Name) : Entry.Name;
}
