using System.Globalization;
using DesktopGuard.App.Application;
using DesktopGuard.App.Presentation;
using DesktopGuard.App.Resources;
using DesktopGuard.Core.DesktopScanning;
using DesktopGuard.Core.Shortcuts;
using DesktopGuard.Core.State;

namespace DesktopGuard.App;

internal sealed class ActivityHistoryForm : Form
{
    private readonly DesktopGuardController? _controller;
    private readonly TextBox _searchBox;
    private readonly Label _scopeNote;
    private readonly Label _loadStatusLabel;
    private readonly DataGridView _eventsGrid;
    private readonly Label _emptyLabel;
    private readonly Button _retryButton;
    private readonly System.Windows.Forms.Timer _searchDebounceTimer;
    private IReadOnlyList<ActivityHistoryDisplayRow> _allRows = [];
    private IReadOnlyList<ActivityHistoryDisplayRow> _visibleRows = [];
    private CancellationTokenSource? _refreshCancellation;
    private long _refreshGeneration;
    private bool _historyDirty = true;
    private bool _hasSuccessfulBuild;

    public ActivityHistoryForm(DesktopGuardController controller)
        : this()
    {
        ArgumentNullException.ThrowIfNull(controller);
        _controller = controller;
        _controller.StateChanged += OnControllerStateChanged;
        FormClosed += (_, _) =>
        {
            _controller.StateChanged -= OnControllerStateChanged;
            Interlocked.Increment(ref _refreshGeneration);
            CancelRefreshQuietly(_refreshCancellation);
        };
        Shown += (_, _) => RequestRefresh(rebuildHistory: true);
    }

    public ActivityHistoryForm(IReadOnlyList<DesktopEvent> events, IReadOnlyList<TrackedShortcut>? shortcuts = null)
        : this()
    {
        ArgumentNullException.ThrowIfNull(events);
        _allRows = BuildRows(events, shortcuts ?? [], CancellationToken.None);
        _hasSuccessfulBuild = true;
        PublishRows(
            FilterRows(_allRows, string.Empty, CancellationToken.None),
            preservePosition: false,
            visibleRowsChanged: true);
    }

    private ActivityHistoryForm()
    {
        Text = AppStrings.ActivityHistoryTitle;
        Name = nameof(ActivityHistoryForm);
        AccessibleName = AppStrings.ActivityHistoryTitle;
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(780, 460);
        Size = new Size(1080, 650);
        MinimizeBox = false;
        ShowInTaskbar = false;
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(System.Windows.Forms.Application.ExecutablePath)
            ?? SystemIcons.Application;

        _searchBox = new TextBox
        {
            Dock = DockStyle.Fill,
            PlaceholderText = AppStrings.ActivityHistorySearch,
            AccessibleName = AppStrings.ActivityHistorySearch,
            Margin = new Padding(0, 0, 0, 10),
        };
        _searchDebounceTimer = new System.Windows.Forms.Timer { Interval = 120 };
        _searchBox.TextChanged += (_, _) =>
        {
            if (_controller is null)
            {
                IReadOnlyList<ActivityHistoryDisplayRow> visibleRows =
                    FilterRows(_allRows, _searchBox.Text.Trim(), CancellationToken.None);
                PublishRows(
                    visibleRows,
                    preservePosition: true,
                    visibleRowsChanged: !visibleRows.SequenceEqual(_visibleRows));
                return;
            }

            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        };

        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            RequestRefresh(rebuildHistory: false);
        };
        Disposed += (_, _) => _searchDebounceTimer.Dispose();

        _scopeNote = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(1000, 0),
            Text = AppStrings.ActivityHistoryScopeNote,
            Margin = new Padding(0, 0, 0, 8),
        };

        _loadStatusLabel = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            Visible = false,
            Margin = new Padding(0, 0, 0, 8),
        };

        _eventsGrid = new DataGridView
        {
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToOrderColumns = true,
            AllowUserToResizeRows = false,
            AutoGenerateColumns = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.DisplayedCells,
            BackgroundColor = SystemColors.Window,
            BorderStyle = BorderStyle.FixedSingle,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            Dock = DockStyle.Fill,
            MultiSelect = false,
            ReadOnly = true,
            RowHeadersVisible = false,
            RowTemplate = { Height = 30 },
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            DefaultCellStyle = new DataGridViewCellStyle { WrapMode = DataGridViewTriState.True },
        };
        AddTextColumn("time", nameof(ActivityHistoryDisplayRow.Time), AppStrings.ActivityHistoryTimeColumn, 18);
        AddTextColumn("shortcut", nameof(ActivityHistoryDisplayRow.Shortcut), AppStrings.ActivityHistoryShortcutColumn, 18);
        AddTextColumn("path", nameof(ActivityHistoryDisplayRow.Path), AppStrings.ActivityHistoryPathColumn, 24);
        AddTextColumn("location", nameof(ActivityHistoryDisplayRow.Location), AppStrings.ActivityHistoryLocationColumn, 13);
        AddTextColumn("status", nameof(ActivityHistoryDisplayRow.Status), AppStrings.StatusColumn, 16);
        AddTextColumn("event", nameof(ActivityHistoryDisplayRow.EventLabel), AppStrings.ActivityHistoryEventColumn, 16);
        AddTextColumn("details", nameof(ActivityHistoryDisplayRow.Details), AppStrings.ActivityHistoryDetailsColumn, 19);
        _eventsGrid.CellFormatting += EventsGrid_CellFormatting;

        _emptyLabel = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            Text = AppStrings.ActivityHistoryLoading,
            TextAlign = ContentAlignment.MiddleCenter,
            Visible = true,
        };

        Button closeButton = new()
        {
            Anchor = AnchorStyles.Right,
            AutoSize = true,
            Text = AppStrings.ActivityHistoryCloseButton,
            DialogResult = DialogResult.OK,
            Margin = new Padding(0, 0, 0, 0),
        };
        _retryButton = new Button
        {
            AutoSize = true,
            Text = AppStrings.RetryLoading,
            Visible = false,
            Margin = new Padding(0, 0, 8, 0),
        };
        _retryButton.Click += (_, _) => RequestRefresh(rebuildHistory: true);

        FlowLayoutPanel buttonPanel = new()
        {
            AutoSize = true,
            Anchor = AnchorStyles.Right,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 10, 0, 0),
        };
        buttonPanel.Controls.Add(_retryButton);
        buttonPanel.Controls.Add(closeButton);

        TableLayoutPanel layout = new()
        {
            ColumnCount = 1,
            Dock = DockStyle.Fill,
            Padding = new Padding(16),
            RowCount = 5,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(_searchBox, 0, 0);
        layout.Controls.Add(_scopeNote, 0, 1);
        layout.Controls.Add(_loadStatusLabel, 0, 2);

        Panel gridPanel = new() { Dock = DockStyle.Fill };
        gridPanel.Controls.Add(_eventsGrid);
        gridPanel.Controls.Add(_emptyLabel);
        layout.Controls.Add(gridPanel, 0, 3);
        layout.Controls.Add(buttonPanel, 0, 4);
        Controls.Add(layout);

        AcceptButton = closeButton;
        CancelButton = closeButton;
        WindowsTheme.Apply(this);
    }

    private void AddTextColumn(string name, string propertyName, string header, float fillWeight)
    {
        _eventsGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
            DataPropertyName = propertyName,
            FillWeight = fillWeight,
            HeaderText = header,
            Name = name,
            SortMode = DataGridViewColumnSortMode.NotSortable,
        });
    }

    private void OnControllerStateChanged()
    {
        Interlocked.Increment(ref _refreshGeneration);
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action(() => RequestRefresh(rebuildHistory: true)));
            }
            catch (InvalidOperationException)
            {
                // The dialog is closing.
            }

            return;
        }

        RequestRefresh(rebuildHistory: true);
    }

    private void RequestRefresh(bool rebuildHistory)
    {
        if (IsDisposed || _controller is null)
        {
            return;
        }

        _historyDirty |= rebuildHistory;
        long generation = Interlocked.Increment(ref _refreshGeneration);
        CancellationTokenSource cancellation = new();
        CancellationTokenSource? previous = _refreshCancellation;
        _refreshCancellation = cancellation;
        CancelRefreshQuietly(previous);

        bool rebuild = _historyDirty;
        DesktopGuardState state = _controller.State;
        IReadOnlyList<ActivityHistoryDisplayRow> existingRows = _allRows;
        IReadOnlyList<ActivityHistoryDisplayRow> previousVisibleRows = _visibleRows;
        string search = _searchBox.Text.Trim();
        _ = PrepareAndPublishAsync(
            generation,
            cancellation,
            rebuild,
            state,
            existingRows,
            previousVisibleRows,
            search);
    }

    private async Task PrepareAndPublishAsync(
        long generation,
        CancellationTokenSource cancellation,
        bool rebuildHistory,
        DesktopGuardState state,
        IReadOnlyList<ActivityHistoryDisplayRow> existingRows,
        IReadOnlyList<ActivityHistoryDisplayRow> previousVisibleRows,
        string search)
    {
        CancellationToken token = cancellation.Token;
        try
        {
            IReadOnlyList<ActivityHistoryDisplayRow> rows = rebuildHistory
                ? await Task.Run(() => BuildRows(state.Events, state.Shortcuts, token), token)
                : existingRows;
            IReadOnlyList<ActivityHistoryDisplayRow> visibleRows = await Task.Run(
                () => FilterRows(rows, search, token),
                token);
            bool visibleRowsChanged = !visibleRows.SequenceEqual(previousVisibleRows);
            token.ThrowIfCancellationRequested();
            if (IsDisposed || generation != Interlocked.Read(ref _refreshGeneration))
            {
                return;
            }

            PublishRows(visibleRows, preservePosition: true, visibleRowsChanged: visibleRowsChanged);
            _allRows = rows;
            _historyDirty = false;
            _hasSuccessfulBuild = true;
            _loadStatusLabel.Visible = false;
            _retryButton.Visible = false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!IsDisposed && generation == Interlocked.Read(ref _refreshGeneration))
            {
                _retryButton.Visible = true;
                if (_hasSuccessfulBuild)
                {
                    _loadStatusLabel.Text = AppStrings.ActivityHistoryBuildFailure;
                    _loadStatusLabel.Visible = true;
                }
                else
                {
                    _emptyLabel.Text = AppStrings.ActivityHistoryBuildFailure;
                    _emptyLabel.Visible = true;
                    _eventsGrid.Visible = false;
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_refreshCancellation, cancellation))
            {
                _refreshCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private void PublishRows(
        IReadOnlyList<ActivityHistoryDisplayRow> rows,
        bool preservePosition,
        bool visibleRowsChanged)
    {
        using DataGridViewRedrawScope? redrawScope = visibleRowsChanged && rows.Count > 0
            ? new DataGridViewRedrawScope(_eventsGrid)
            : null;
        DesktopEvent? selectedEvent = preservePosition && visibleRowsChanged
            ? GetEventForRow(_eventsGrid.CurrentRow)
            : null;
        DesktopEvent? firstVisibleEvent = preservePosition && visibleRowsChanged && _eventsGrid.Rows.Count > 0
            && _eventsGrid.FirstDisplayedScrollingRowIndex >= 0
                ? GetEventForRow(_eventsGrid.Rows[_eventsGrid.FirstDisplayedScrollingRowIndex])
                : null;

        if (visibleRowsChanged)
        {
            object? previousDataSource = _eventsGrid.DataSource;
            try
            {
                _eventsGrid.DataSource = rows;
            }
            catch
            {
                _eventsGrid.DataSource = previousDataSource;
                throw;
            }

            _visibleRows = rows;
        }

        bool hasRows = rows.Count > 0;
        _eventsGrid.Visible = hasRows;
        _emptyLabel.Text = AppStrings.ActivityHistoryEmpty;
        _emptyLabel.Visible = !hasRows;

        if (selectedEvent is DesktopEvent selected)
        {
            SelectEvent(selected, scroll: false);
        }

        if (firstVisibleEvent is DesktopEvent visible)
        {
            SelectEvent(visible, scroll: true, select: false);
        }
    }

    private bool SelectEvent(DesktopEvent activity, bool scroll, bool select = true)
    {
        for (int index = 0; index < _eventsGrid.Rows.Count; index++)
        {
            if (_eventsGrid.Rows[index].DataBoundItem is not ActivityHistoryDisplayRow row
                || row.Activity != activity)
            {
                continue;
            }

            if (select)
            {
                _eventsGrid.Rows[index].Selected = true;
                _eventsGrid.CurrentCell = _eventsGrid.Rows[index].Cells[0];
            }

            if (scroll)
            {
                _eventsGrid.FirstDisplayedScrollingRowIndex = index;
            }

            return true;
        }

        return false;
    }

    private static DesktopEvent? GetEventForRow(DataGridViewRow? row)
    {
        return row?.DataBoundItem is ActivityHistoryDisplayRow item ? item.Activity : null;
    }

    private static IReadOnlyList<ActivityHistoryDisplayRow> BuildRows(
        IReadOnlyList<DesktopEvent> events,
        IReadOnlyList<TrackedShortcut> shortcuts,
        CancellationToken cancellationToken)
    {
        DesktopEvent[] orderedEvents = events.OrderByDescending(item => item.TimestampUtc).ToArray();
        Dictionary<Guid, DesktopEvent> relatedEvents = [];
        foreach (DesktopEvent activity in orderedEvents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (activity.ShortcutId is Guid shortcutId)
            {
                relatedEvents[shortcutId] = activity;
            }
        }

        Dictionary<Guid, string> shortcutNames = shortcuts.ToDictionary(item => item.Id, item => item.Name);
        ActivityHistoryDisplayRow[] rows = new ActivityHistoryDisplayRow[orderedEvents.Length];
        for (int index = 0; index < orderedEvents.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DesktopEvent activity = orderedEvents[index];
            rows[index] = new ActivityHistoryDisplayRow(
                activity,
                activity.TimestampUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                activity.FileName,
                activity.Path,
                GetLocation(activity),
                AppStrings.ActivityStatusText(activity.Status),
                AppStrings.ActivityEventLabel(activity.Kind),
                GetDetails(activity, relatedEvents, shortcutNames),
                activity.Status is ShortcutStatus.Pending or ShortcutStatus.ScheduledForAutoParking,
                activity.Status == ShortcutStatus.ApprovedVisible,
                activity.Status == ShortcutStatus.Parked);
        }

        return rows;
    }

    private static IReadOnlyList<ActivityHistoryDisplayRow> FilterRows(
        IReadOnlyList<ActivityHistoryDisplayRow> rows,
        string search,
        CancellationToken cancellationToken)
    {
        if (search.Length == 0)
        {
            return rows;
        }

        List<ActivityHistoryDisplayRow> visibleRows = [];
        foreach (ActivityHistoryDisplayRow row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row.Activity.FileName.Contains(search, StringComparison.OrdinalIgnoreCase)
                || row.Activity.Path.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                visibleRows.Add(row);
            }
        }

        return visibleRows.ToArray();
    }

    private static string GetDetails(
        DesktopEvent activity,
        IReadOnlyDictionary<Guid, DesktopEvent> relatedEvents,
        IReadOnlyDictionary<Guid, string> shortcutNames)
    {
        List<string> details = [];
        string action = AppStrings.ActivityActionText(activity.Action);
        if (action.Length > 0)
        {
            details.Add(action);
        }

        string reason = AppStrings.ActivityReasonText(activity.Reason);
        if (reason.Length > 0)
        {
            details.Add(reason);
        }

        if (activity.RelatedShortcutId is Guid relatedId)
        {
            if (relatedEvents.TryGetValue(relatedId, out DesktopEvent? related))
            {
                details.Add(AppStrings.ActivityHistoryMatchedShortcutFormat(related.FileName));
            }
            else if (shortcutNames.TryGetValue(relatedId, out string? name))
            {
                details.Add(AppStrings.ActivityHistoryMatchedShortcutFormat(name));
            }
        }

        if (activity.SystemErrorCode is int errorCode)
        {
            details.Add(AppStrings.ActivityHistoryErrorCodeFormat($"0x{unchecked((uint)errorCode):X8}"));
        }

        if (activity.Kind == DesktopEventKind.NotificationRequested)
        {
            details.Add(AppStrings.ActivityHistoryNotificationUnconfirmed);
        }

        return string.Join(" ", details);
    }

    private void EventsGrid_CellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || _eventsGrid.Rows[e.RowIndex].DataBoundItem is not ActivityHistoryDisplayRow item)
        {
            return;
        }

        WindowsTheme.ApplyGridCellStyle(e.CellStyle, e.RowIndex);
        DataGridViewColumn? statusColumn = _eventsGrid.Columns["status"];
        if (statusColumn is not null && e.ColumnIndex == statusColumn.Index)
        {
            WindowsTheme.ApplyStatusCell(e.CellStyle, item.NeedsReview, item.Approved, item.Recovery);
        }
    }

    private static void CancelRefreshQuietly(CancellationTokenSource? cancellation)
    {
        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A completed refresh released its source between reading and canceling it.
        }
    }

    private static string GetLocation(DesktopEvent activity)
    {
        if (activity.Kind == DesktopEventKind.ActionSucceeded)
        {
            return activity.Operation switch
            {
                ShortcutOperation.Parking => AppStrings.ActivityLocationRecovery,
                ShortcutOperation.Restoring or ShortcutOperation.Moving =>
                    AppStrings.ActivityLocationName(activity.RootKind),
                ShortcutOperation.DeletingToRecycleBin => AppStrings.ActivityLocationRecycleBin,
                ShortcutOperation.DeletingPermanently or ShortcutOperation.RemovingRecoveryDuplicate =>
                    AppStrings.ActivityLocationDeleted,
                _ when activity.Status == ShortcutStatus.Parked => AppStrings.ActivityLocationRecovery,
                _ => AppStrings.ActivityLocationName(activity.RootKind),
            };
        }

        if (activity.Status == ShortcutStatus.Parked
            || activity.Operation is ShortcutOperation.Restoring
                or ShortcutOperation.DeletingPermanently
                or ShortcutOperation.RemovingRecoveryDuplicate)
        {
            return AppStrings.ActivityLocationRecovery;
        }

        if (activity.Operation == ShortcutOperation.DeletingToRecycleBin)
        {
            return AppStrings.ActivityLocationName(activity.RootKind);
        }

        return AppStrings.ActivityLocationName(activity.RootKind);
    }

    private sealed record ActivityHistoryDisplayRow(
        DesktopEvent Activity,
        string Time,
        string Shortcut,
        string Path,
        string Location,
        string Status,
        string EventLabel,
        string Details,
        bool NeedsReview,
        bool Approved,
        bool Recovery);
}
