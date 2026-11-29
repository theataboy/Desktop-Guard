using DesktopGuard.App.Application;

namespace DesktopGuard.App.Presentation;

internal sealed class ShortcutListPresentation
{
    private IReadOnlyList<ShortcutListPresentationRow> _rows = [];

    public ShortcutListFilter Filter { get; private set; }

    public int TotalCount => _rows.Count;

    public string SearchText { get; private set; } = string.Empty;

    public ShortcutListSortColumn SortColumn { get; private set; } = ShortcutListSortColumn.Name;

    public bool SortDescending { get; private set; }

    public void SetRows(IEnumerable<ShortcutListPresentationRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        _rows = rows.ToArray();
    }

    public void SetFilter(ShortcutListFilter filter)
    {
        Filter = filter;
    }

    public void SetSearchText(string? searchText)
    {
        SearchText = searchText?.Trim() ?? string.Empty;
    }

    public void SortBy(ShortcutListSortColumn column)
    {
        if (SortColumn == column)
        {
            SortDescending = !SortDescending;
            return;
        }

        SortColumn = column;
        SortDescending = false;
    }

    public int CountFor(ShortcutListFilter filter)
    {
        return FilterBySearch(_rows).Count(row => MatchesFilter(row, filter));
    }

    public IReadOnlyList<ShortcutListPresentationRow> GetVisibleRows()
    {
        return CreateSnapshot(_rows, Filter, SearchText, SortColumn, SortDescending).VisibleRows;
    }

    public static ShortcutListViewSnapshot CreateSnapshot(
        IEnumerable<ShortcutListPresentationRow> rows,
        ShortcutListFilter filter,
        string? searchText,
        ShortcutListSortColumn sortColumn,
        bool sortDescending,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        string search = searchText?.Trim() ?? string.Empty;
        List<ShortcutListPresentationRow> filteredBySearch = [];
        foreach (ShortcutListPresentationRow row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (search.Length == 0
                || row.Entry.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase))
            {
                filteredBySearch.Add(row);
            }
        }

        int allCount = filteredBySearch.Count;
        int needsReviewCount = CountFor(filteredBySearch, ShortcutListFilter.NeedsReview, cancellationToken);
        int approvedCount = CountFor(filteredBySearch, ShortcutListFilter.Approved, cancellationToken);
        int recoveryCount = CountFor(filteredBySearch, ShortcutListFilter.Recovery, cancellationToken);
        List<ShortcutListPresentationRow> visibleRows = [];
        foreach (ShortcutListPresentationRow row in filteredBySearch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MatchesFilter(row, filter))
            {
                visibleRows.Add(row);
            }
        }

        StringComparer comparer = StringComparer.CurrentCultureIgnoreCase;
        visibleRows.Sort((left, right) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            int comparison = sortColumn switch
            {
                ShortcutListSortColumn.Location => comparer.Compare(left.Location, right.Location),
                ShortcutListSortColumn.Status => comparer.Compare(left.Status, right.Status),
                _ => comparer.Compare(left.Entry.Name, right.Entry.Name),
            };

            if (sortDescending)
            {
                comparison = comparison < 0 ? 1 : comparison > 0 ? -1 : 0;
            }

            if (comparison != 0)
            {
                return comparison;
            }

            comparison = comparer.Compare(left.Entry.Name, right.Entry.Name);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = left.Entry.RootKind.CompareTo(right.Entry.RootKind);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = comparer.Compare(left.Location, right.Location);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = comparer.Compare(left.Status, right.Status);
            if (comparison != 0)
            {
                return comparison;
            }

            return Nullable.Compare(left.Entry.Shortcut?.Id, right.Entry.Shortcut?.Id);
        });

        return new ShortcutListViewSnapshot(
            visibleRows.ToArray(),
            allCount,
            needsReviewCount,
            approvedCount,
            recoveryCount);
    }

    private static int CountFor(
        IEnumerable<ShortcutListPresentationRow> rows,
        ShortcutListFilter filter,
        CancellationToken cancellationToken)
    {
        int count = 0;
        foreach (ShortcutListPresentationRow row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MatchesFilter(row, filter))
            {
                count++;
            }
        }

        return count;
    }

    private IEnumerable<ShortcutListPresentationRow> FilterBySearch(IEnumerable<ShortcutListPresentationRow> rows)
    {
        if (SearchText.Length == 0)
        {
            return rows;
        }

        return rows.Where(row => row.Entry.Name.Contains(SearchText, StringComparison.CurrentCultureIgnoreCase));
    }

    private static bool MatchesFilter(ShortcutListPresentationRow row, ShortcutListFilter filter)
    {
        return filter switch
        {
            ShortcutListFilter.NeedsReview => row.NeedsReview,
            ShortcutListFilter.Approved => row.Approved,
            ShortcutListFilter.Recovery => row.Recovery,
            _ => true,
        };
    }
}
