using System.Globalization;
using DesktopGuard.App.Resources;
using DesktopGuard.Core.DesktopScanning;
using DesktopGuard.Core.Shortcuts;
using DesktopGuard.Core.State;

namespace DesktopGuard.App;

internal sealed class ActivityHistoryForm : Form
{
    private readonly IReadOnlyList<DesktopEvent> _events;
    private readonly IReadOnlyDictionary<Guid, string> _shortcutNames;
    private readonly TextBox _searchBox;
    private readonly Label _scopeNote;
    private readonly DataGridView _eventsGrid;
    private readonly Label _emptyLabel;

    public ActivityHistoryForm(IReadOnlyList<DesktopEvent> events, IReadOnlyList<TrackedShortcut>? shortcuts = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        _events = events.OrderByDescending(item => item.TimestampUtc).ToArray();
        _shortcutNames = (shortcuts ?? []).ToDictionary(item => item.Id, item => item.Name);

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
        _searchBox.TextChanged += (_, _) => RefreshRows();

        _scopeNote = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(1000, 0),
            Text = AppStrings.ActivityHistoryScopeNote,
            Margin = new Padding(0, 0, 0, 8),
        };

        _eventsGrid = new DataGridView
        {
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToOrderColumns = true,
            AllowUserToResizeRows = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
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
        AddTextColumn("time", AppStrings.ActivityHistoryTimeColumn, 18);
        AddTextColumn("shortcut", AppStrings.ActivityHistoryShortcutColumn, 18);
        AddTextColumn("path", AppStrings.ActivityHistoryPathColumn, 24);
        AddTextColumn("location", AppStrings.ActivityHistoryLocationColumn, 13);
        AddTextColumn("status", AppStrings.StatusColumn, 16);
        AddTextColumn("event", AppStrings.ActivityHistoryEventColumn, 16);
        AddTextColumn("details", AppStrings.ActivityHistoryDetailsColumn, 19);

        _emptyLabel = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            Text = AppStrings.ActivityHistoryEmpty,
            TextAlign = ContentAlignment.MiddleCenter,
            Visible = false,
        };

        Button closeButton = new()
        {
            Anchor = AnchorStyles.Right,
            AutoSize = true,
            Text = AppStrings.ActivityHistoryCloseButton,
            DialogResult = DialogResult.OK,
            Margin = new Padding(0, 10, 0, 0),
        };

        TableLayoutPanel layout = new()
        {
            ColumnCount = 1,
            Dock = DockStyle.Fill,
            Padding = new Padding(16),
            RowCount = 4,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(_searchBox, 0, 0);
        layout.Controls.Add(_scopeNote, 0, 1);

        Panel gridPanel = new() { Dock = DockStyle.Fill };
        gridPanel.Controls.Add(_eventsGrid);
        gridPanel.Controls.Add(_emptyLabel);
        layout.Controls.Add(gridPanel, 0, 2);
        layout.Controls.Add(closeButton, 0, 3);
        Controls.Add(layout);

        AcceptButton = closeButton;
        CancelButton = closeButton;
        WindowsTheme.Apply(this);
        RefreshRows();
    }

    private void AddTextColumn(string name, string header, float fillWeight)
    {
        _eventsGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
            FillWeight = fillWeight,
            HeaderText = header,
            Name = name,
            SortMode = DataGridViewColumnSortMode.NotSortable,
        });
    }

    private void RefreshRows()
    {
        string search = _searchBox.Text.Trim();
        _eventsGrid.Rows.Clear();

        foreach (DesktopEvent activity in _events)
        {
            if (search.Length > 0
                && !activity.FileName.Contains(search, StringComparison.OrdinalIgnoreCase)
                && !activity.Path.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int rowIndex = _eventsGrid.Rows.Add(
                activity.TimestampUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                activity.FileName,
                activity.Path,
                GetLocation(activity),
                AppStrings.ActivityStatusText(activity.Status),
                AppStrings.ActivityEventLabel(activity.Kind),
                GetDetails(activity));
            DataGridViewRow row = _eventsGrid.Rows[rowIndex];
            WindowsTheme.ApplyGridRow(_eventsGrid, row);
            WindowsTheme.ApplyStatusCell(
                row.Cells["status"],
                needsReview: activity.Status is ShortcutStatus.Pending or ShortcutStatus.ScheduledForAutoParking,
                approved: activity.Status == ShortcutStatus.ApprovedVisible,
                recovery: activity.Status == ShortcutStatus.Parked);
        }

        _emptyLabel.Visible = _eventsGrid.Rows.Count == 0;
        _eventsGrid.Visible = _eventsGrid.Rows.Count > 0;
    }

    private string GetDetails(DesktopEvent activity)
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
            DesktopEvent? related = _events.LastOrDefault(item => item.ShortcutId == relatedId);
            if (related is not null)
            {
                details.Add(AppStrings.ActivityHistoryMatchedShortcutFormat(related.FileName));
            }
            else if (_shortcutNames.TryGetValue(relatedId, out string? name))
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
}
