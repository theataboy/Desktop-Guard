using System.Diagnostics;
using DesktopGuard.App.Application;
using DesktopGuard.App.DesktopScanning;
using DesktopGuard.App.Persistence;
using DesktopGuard.App.Presentation;
using DesktopGuard.App.Resources;
using DesktopGuard.App.ShortcutManagement;
using DesktopGuard.Core.DesktopScanning;
using DesktopGuard.Core.Shortcuts;
using Microsoft.Win32;

namespace DesktopGuard.App;

internal partial class MainForm : Form
{
    private const int MaximumDisplayedIssues = 5;

    private readonly DesktopGuardController _controller;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly RuntimeWarningSet _runtimeWarnings = new();
    private readonly ShortcutListPresentation _presentation = new();
    private Button _shortcutActionsButton = null!;
    private ContextMenuStrip _shortcutActionsMenu = null!;
    private ToolStripMenuItem _renameShortcutMenuItem = null!;
    private ToolStripMenuItem _deleteShortcutMenuItem = null!;
    private ToolStripMenuItem _propertiesMenuItem = null!;
    private ToolStripMenuItem _makeVisibleMenuItem = null!;
    private Button _retryPresentationButton = null!;
    private IReadOnlyList<ShortcutListPresentationRow> _sourceRows = [];
    private ShortcutListViewSnapshot _currentView = new([], 0, 0, 0, 0);
    private CancellationTokenSource? _presentationRefreshCancellation;
    private long _presentationGeneration;
    private bool _sourceRowsDirty = true;
    private bool _hasSuccessfulPresentation;
    private bool _stateLoaded;
    private bool _isPreparingPresentation;
    private Guid? _pendingShortcutSelection;
    private string? _presentationFailure;
    private string? _unavailableMessage;
    private bool _isUpdatingView;
    private bool _isBusy;
    private bool _canManage;
    private bool _issuesExpanded;
    private bool _shutdownStarted;

    public event Action? ThemeChanged;

    public event Action? CommandAvailabilityChanged;

    public event Action<bool>? SettingsDialogVisibilityChanged;

    public MainForm(DesktopGuardController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        _controller = controller;
        InitializeComponent();
        InitializeShortcutActions();
        Text = AppStrings.ApplicationTitle;
        titleLabel.Text = AppStrings.ApplicationTitle;
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(System.Windows.Forms.Application.ExecutablePath)
            ?? SystemIcons.Application;
        scanButton.Text = AppStrings.ScanNowButton;
        new ToolTip(components).SetToolTip(aboutButton, AppStrings.AboutButtonAccessibleName);
        addDesktopShortcutButton.Text = AppStrings.AddDesktopShortcutButton;
        moreButton.Text = AppStrings.More;
        openRecoveryFolderMenuItem.Text = AppStrings.OpenRecoveryFolderMenuItem;
        ToolStripMenuItem activityHistoryMenuItem = new(AppStrings.ActivityHistoryMenuItem)
        {
            Name = "activityHistoryMenuItem",
        };
        activityHistoryMenuItem.Click += (_, _) => ShowActivityHistory();
        moreMenu.Items.Insert(1, activityHistoryMenuItem);
        settingsMenuItem.Text = AppStrings.SettingsMenuItem;
        allFilterButton.Text = AppStrings.AllFilterFormat(0);
        needsReviewFilterButton.Text = AppStrings.NeedsReviewFilterFormat(0);
        approvedFilterButton.Text = AppStrings.ApprovedFilterFormat(0);
        recoveryFilterButton.Text = AppStrings.RecoveryFilterFormat(0);
        searchTextBox.PlaceholderText = AppStrings.SearchShortcuts;
        nameColumn.HeaderText = AppStrings.NameColumn;
        locationColumn.HeaderText = AppStrings.LocationColumn;
        statusColumn.HeaderText = AppStrings.StatusColumn;
        approveButton.Text = AppStrings.Approve;
        parkButton.Text = AppStrings.Park;
        restoreButton.Text = AppStrings.Restore;
        moveToUserButton.Text = AppStrings.MoveToUserDesktop;
        moveToPublicButton.Text = AppStrings.MoveToPublicDesktop;
        retryOperationButton.Text = AppStrings.RetryOperation;
        issuesToggleButton.Text = AppStrings.IssuesCountFormat(0);
        statusLabel.Text = AppStrings.Loading;
        selectedItemLabel.Text = AppStrings.SelectShortcutForActions;
        emptyStateLabel.Text = AppStrings.Loading;
        emptyStateLabel.Visible = true;
        nameColumn.DataPropertyName = nameof(ShortcutListPresentationRow.DisplayName);
        locationColumn.DataPropertyName = nameof(ShortcutListPresentationRow.Location);
        statusColumn.DataPropertyName = nameof(ShortcutListPresentationRow.Status);
        entriesGrid.AutoGenerateColumns = false;
        entriesGrid.CellFormatting += EntriesGrid_CellFormatting;

        _retryPresentationButton = new Button
        {
            AutoSize = true,
            Name = "retryPresentationButton",
            Text = AppStrings.RetryLoading,
            Visible = false,
        };
        _retryPresentationButton.Click += (_, _) => RefreshView();
        actionPanel.Controls.Add(_retryPresentationButton);

        scanButton.Click += async (_, _) => await ScanNowAsync();
        aboutButton.Click += (_, _) => ShowAboutDialog();
        addDesktopShortcutButton.Click += async (_, _) => await AddDesktopShortcutAsync();
        moreButton.Click += (_, _) => ShowMoreMenu();
        openRecoveryFolderMenuItem.Click += (_, _) => OpenRecoveryFolder();
        settingsMenuItem.Click += async (_, _) => await OpenSettingsAsync();
        approveButton.Click += async (_, _) => await ApproveSelectedAsync();
        parkButton.Click += async (_, _) => await ParkSelectedAsync();
        restoreButton.Click += async (_, _) => await RestoreSelectedAsync();
        moveToUserButton.Click += async (_, _) => await MoveSelectedAsync(DesktopRootKind.User);
        moveToPublicButton.Click += async (_, _) => await MoveSelectedAsync(DesktopRootKind.Public);
        retryOperationButton.Click += async (_, _) => await RetrySelectedOperationAsync();
        _shortcutActionsButton.Click += (_, _) => ShowShortcutActionsMenu();
        _renameShortcutMenuItem.Click += async (_, _) => await RenameSelectedAsync();
        _deleteShortcutMenuItem.Click += async (_, _) => await DeleteSelectedAsync();
        _propertiesMenuItem.Click += async (_, _) => await OpenPropertiesSelectedAsync();
        _makeVisibleMenuItem.Click += async (_, _) => await MakeVisibleSelectedAsync();
        allFilterButton.CheckedChanged += (_, _) => FilterButton_CheckedChanged(allFilterButton, ShortcutListFilter.All);
        needsReviewFilterButton.CheckedChanged += (_, _) => FilterButton_CheckedChanged(needsReviewFilterButton, ShortcutListFilter.NeedsReview);
        approvedFilterButton.CheckedChanged += (_, _) => FilterButton_CheckedChanged(approvedFilterButton, ShortcutListFilter.Approved);
        recoveryFilterButton.CheckedChanged += (_, _) => FilterButton_CheckedChanged(recoveryFilterButton, ShortcutListFilter.Recovery);
        searchTextBox.TextChanged += (_, _) => SearchTextBox_TextChanged();
        entriesGrid.SelectionChanged += (_, _) =>
        {
            if (!_isUpdatingView)
            {
                UpdateCommandAvailability();
            }
        };
        entriesGrid.ColumnHeaderMouseClick += EntriesGrid_ColumnHeaderMouseClick;
        issuesToggleButton.Click += (_, _) => ToggleIssues();
        KeyPreview = true;
        KeyDown += MainForm_KeyDown;
        _controller.StateChanged += OnControllerStateChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        ApplyTheme();
        UpdateCommandAvailability();
    }

    private void InitializeShortcutActions()
    {
        _shortcutActionsButton = new Button
        {
            AutoSize = true,
            Margin = new Padding(0, 0, 6, 4),
            Name = "shortcutActionsButton",
            Text = AppStrings.MoreShortcutActions,
            UseVisualStyleBackColor = true,
        };
        _shortcutActionsMenu = new ContextMenuStrip(components);
        _renameShortcutMenuItem = new ToolStripMenuItem(AppStrings.Rename);
        _propertiesMenuItem = new ToolStripMenuItem(AppStrings.Properties);
        _makeVisibleMenuItem = new ToolStripMenuItem(AppStrings.MakeVisible);
        _deleteShortcutMenuItem = new ToolStripMenuItem(AppStrings.Delete);
        _shortcutActionsMenu.Items.AddRange([
            _renameShortcutMenuItem,
            _propertiesMenuItem,
            _makeVisibleMenuItem,
            new ToolStripSeparator(),
            _deleteShortcutMenuItem,
        ]);
        actionPanel.Controls.Add(_shortcutActionsButton);
    }

    private void ShowAboutDialog()
    {
        string applicationDirectory = Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath)
            ?? throw new InvalidOperationException("The Desktop Guard executable path has no parent directory.");
        using AboutDialog dialog = new(
            AboutInformation.FromAssembly(typeof(MainForm).Assembly),
            new AboutActionLauncher(applicationDirectory));
        dialog.ShowDialog(this);
    }

    private void ShowActivityHistory()
    {
        using ActivityHistoryForm dialog = new(_controller);
        dialog.Icon = Icon;
        dialog.ShowDialog(this);
    }

    private void ShowShortcutActionsMenu()
    {
        if (_shortcutActionsButton.Enabled)
        {
            _shortcutActionsMenu.Show(_shortcutActionsButton, new Point(0, _shortcutActionsButton.Height));
        }
    }

    private async Task RenameSelectedAsync()
    {
        if (GetSelectedEntry()?.Shortcut is not TrackedShortcut shortcut)
        {
            return;
        }

        using RenameShortcutDialog dialog = new(shortcut.Name);
        if (dialog.ShowDialog(this) != DialogResult.OK
            || string.Equals(
                dialog.BaseName,
                Path.GetFileNameWithoutExtension(shortcut.Name),
                StringComparison.Ordinal))
        {
            return;
        }

        await RunCommandAsync(
            () => _controller.RenameAsync(shortcut.Id, dialog.BaseName, _shutdown.Token),
            AppStrings.Renaming,
            showFailureDialog: true);
    }

    private async Task DeleteSelectedAsync()
    {
        if (GetSelectedEntry()?.Shortcut is not TrackedShortcut shortcut)
        {
            return;
        }

        if (shortcut.Status == ShortcutStatus.Parked
            && MessageBox.Show(
                this,
                AppStrings.PermanentDeleteConfirmationFormat(shortcut.Name),
                AppStrings.ApplicationTitle,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        await RunCommandAsync(
            () => _controller.DeleteAsync(shortcut.Id, _shutdown.Token),
            shortcut.Status == ShortcutStatus.Parked ? AppStrings.PermanentlyDeleting : AppStrings.MovingToRecycleBin,
            showFailureDialog: true);
    }

    private async Task OpenPropertiesSelectedAsync()
    {
        if (GetSelectedEntry()?.Shortcut is not TrackedShortcut shortcut)
        {
            return;
        }

        await RunCommandAsync(
            () => _controller.OpenPropertiesAsync(shortcut.Id, _shutdown.Token),
            AppStrings.OpeningProperties,
            showFailureDialog: true);
    }

    private async Task MakeVisibleSelectedAsync()
    {
        if (GetSelectedEntry()?.Shortcut is not TrackedShortcut shortcut)
        {
            return;
        }

        await RunCommandAsync(
            () => _controller.MakeVisibleAsync(shortcut.Id, _shutdown.Token),
            AppStrings.MakingShortcutVisible,
            showFailureDialog: true);
    }

    public bool CanScanNow => _canManage && !_isBusy && !_isPreparingPresentation;

    public bool CanOpenRecoveryFolder => _canManage;

    public bool CanChangeStartupPreferences => _canManage && !_isBusy;

    public bool CanAddDesktopShortcut => _canManage
        && !_isBusy
        && !_isPreparingPresentation
        && _controller.CanAddDesktopShortcut;

    public Task ScanNowAsync()
    {
        return RunCommandAsync(
            () => _controller.RefreshAsync(_shutdown.Token),
            AppStrings.Scanning);
    }

    public Task AddDesktopShortcutAsync()
    {
        return RunCommandAsync(
            () => _controller.AddDesktopShortcutAsync(_shutdown.Token),
            AppStrings.AddingDesktopShortcut,
            showFailureDialog: true);
    }

    public void OpenRecoveryFolder(bool showFailureDialog = false)
    {
        try
        {
            _controller.EnsureRecoveryDirectory();
            _ = Process.Start(new ProcessStartInfo(_controller.RecoveryDirectoryPath)
            {
                UseShellExecute = true,
            });
            ClearRuntimeWarning("recovery");
        }
        catch (Exception)
        {
            if (showFailureDialog)
            {
                MessageBox.Show(
                    this,
                    AppStrings.RecoveryFolderUnavailable,
                    AppStrings.ApplicationTitle,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            else
            {
                SetRuntimeWarning("recovery", AppStrings.RecoveryFolderUnavailable);
            }
        }
    }

    public void SetNotificationUnavailable()
    {
        SetRuntimeWarning("notifications", AppStrings.NotificationUnavailable);
    }

    public void SetRuntimeWarning(string warning)
    {
        SetRuntimeWarning(warning, warning);
    }

    public void SetRuntimeWarning(string source, string warning)
    {
        UpdateRuntimeWarning(source, warning);
    }

    public void ClearRuntimeWarning(string source)
    {
        UpdateRuntimeWarning(source, null);
    }

    public void SetUnavailable(string message)
    {
        _canManage = false;
        _unavailableMessage = message;
        SetRuntimeWarning("initialization", message);
        UpdateCommandAvailability();
        RefreshView();
    }

    public void SetStateLoaded()
    {
        _stateLoaded = true;
        _sourceRowsDirty = true;
        RefreshView();
    }

    public void SetReady()
    {
        _stateLoaded = true;
        _unavailableMessage = null;
        _canManage = true;
        RefreshView();
    }

    public void SetWatchFailure(DesktopRootKind rootKind)
    {
        string rootName = GetRootName(rootKind);
        SetRuntimeWarning($"watch:{rootKind}", string.Format(AppStrings.RootWatchFailedFormat, rootName));
    }

    public void ClearWatchFailure(DesktopRootKind rootKind)
    {
        ClearRuntimeWarning($"watch:{rootKind}");
    }

    public void ShowAndSelectShortcut(Guid? shortcutId)
    {
        if (!Visible)
        {
            Show();
        }

        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }

        Activate();
        if (shortcutId is not Guid id || id == Guid.Empty)
        {
            return;
        }

        int rowIndex = FindVisibleShortcut(id);
        if (rowIndex < 0)
        {
            _pendingShortcutSelection = id;
            _isUpdatingView = true;
            try
            {
                allFilterButton.Checked = true;
                searchTextBox.Clear();
            }
            finally
            {
                _isUpdatingView = false;
            }

            _presentation.SetFilter(ShortcutListFilter.All);
            _presentation.SetSearchText(string.Empty);
            UpdateFilterButtonColors();
            RefreshGrid(selectedKey: null);
            return;
        }

        SelectGridRow(rowIndex, scrollToRow: true);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (!_shutdownStarted)
        {
            _shutdownStarted = true;
            _controller.StateChanged -= OnControllerStateChanged;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            CancelRefreshQuietly(_presentationRefreshCancellation);
            _shutdown.Cancel();
            _shutdown.Dispose();
        }

        base.OnFormClosed(e);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (issuesListBox is not null && mainLayout is not null)
        {
            issuesListBox.Width = Math.Max(400, mainLayout.ClientSize.Width - mainLayout.Padding.Horizontal);
        }
    }

    private async Task ApproveSelectedAsync()
    {
        ShortcutListEntry? entry = GetSelectedEntry();
        if (entry?.Shortcut is not TrackedShortcut shortcut)
        {
            return;
        }

        await RunCommandAsync(
            () => _controller.ApproveAsync(shortcut.Id, _shutdown.Token),
            string.Empty);
    }

    private async Task ParkSelectedAsync()
    {
        ShortcutListEntry? entry = GetSelectedEntry();
        if (entry?.Shortcut is not TrackedShortcut shortcut)
        {
            return;
        }

        await RunCommandAsync(
            () => _controller.ParkAsync(shortcut.Id, _shutdown.Token),
            AppStrings.Parking);
    }

    private async Task RestoreSelectedAsync()
    {
        ShortcutListEntry? entry = GetSelectedEntry();
        if (entry?.Shortcut is not TrackedShortcut shortcut)
        {
            return;
        }

        await RunCommandAsync(
            () => _controller.RestoreAsync(shortcut.Id, _shutdown.Token),
            AppStrings.Restoring);
    }

    private async Task MoveSelectedAsync(DesktopRootKind destinationRootKind)
    {
        ShortcutListEntry? entry = GetSelectedEntry();
        if (entry?.Shortcut is not TrackedShortcut shortcut)
        {
            return;
        }

        if (destinationRootKind == DesktopRootKind.Public
            && MessageBox.Show(
                this,
                AppStrings.PublicVisibilityConfirmation,
                AppStrings.ApplicationTitle,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        await RunCommandAsync(
            () => _controller.MoveAsync(shortcut.Id, destinationRootKind, _shutdown.Token),
            AppStrings.Moving);
    }

    private async Task RetrySelectedOperationAsync()
    {
        ShortcutListEntry? entry = GetSelectedEntry();
        if (entry?.Shortcut is not TrackedShortcut shortcut)
        {
            return;
        }

        string progressMessage = shortcut.Operation switch
        {
            ShortcutOperation.Creating => AppStrings.AddingDesktopShortcut,
            ShortcutOperation.Parking => AppStrings.Parking,
            ShortcutOperation.Restoring => AppStrings.Restoring,
            ShortcutOperation.Moving => AppStrings.Moving,
            ShortcutOperation.Renaming => AppStrings.Renaming,
            ShortcutOperation.DeletingToRecycleBin => AppStrings.MovingToRecycleBin,
            ShortcutOperation.DeletingPermanently => AppStrings.PermanentlyDeleting,
            _ => AppStrings.Moving,
        };
        await RunCommandAsync(
            () => _controller.RetryPendingOperationAsync(shortcut.Id, _shutdown.Token),
            progressMessage,
            showFailureDialog: true);
    }

    private async Task OpenSettingsAsync()
    {
        if (!_canManage || _isBusy)
        {
            return;
        }

        SettingsDialogVisibilityChanged?.Invoke(true);
        try
        {
            using SettingsForm settings = new(
                _controller.State.StartAtSignIn,
                _controller.State.StartMinimized,
                _controller.State.AutoParkDelayMinutes);
            settings.ApplyRequested += () => ApplySettingsAsync(settings, settings);
            if (settings.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            await ApplySettingsAsync(settings, this);
        }
        finally
        {
            SettingsDialogVisibilityChanged?.Invoke(false);
        }
    }

    private void ShowMoreMenu()
    {
        if (!moreButton.Enabled)
        {
            return;
        }

        openRecoveryFolderMenuItem.Enabled = _canManage;
        settingsMenuItem.Enabled = _canManage && !_isBusy;
        moreMenu.Show(moreButton, new Point(0, moreButton.Height));
    }

    private async Task ApplySettingsAsync(SettingsForm settings, IWin32Window failureDialogOwner)
    {
        if (!settings.HasChanges)
        {
            return;
        }

        bool startAtSignIn = settings.StartAtSignIn;
        bool startMinimized = settings.StartMinimized;
        int autoParkDelayMinutes = settings.AutoParkDelayMinutes;
        await RunCommandAsync(
            async () =>
            {
                await _controller.SetStartupPreferencesAsync(
                    startAtSignIn,
                    startMinimized,
                    autoParkDelayMinutes,
                    _shutdown.Token);
                ClearRuntimeWarning("startup");
            },
            string.Empty,
            showFailureDialog: true,
            failureDialogOwner);

        if (_controller.State.StartAtSignIn == startAtSignIn
            && _controller.State.StartMinimized == startMinimized
            && _controller.State.AutoParkDelayMinutes == autoParkDelayMinutes)
        {
            settings.MarkChangesSaved(startAtSignIn, startMinimized, autoParkDelayMinutes);
        }
    }

    private void FilterButton_CheckedChanged(RadioButton button, ShortcutListFilter filter)
    {
        if (_isUpdatingView || !button.Checked)
        {
            return;
        }

        _presentation.SetFilter(filter);
        UpdateFilterButtonColors();
        RefreshGrid(GetCurrentSelectionKey());
    }

    private void SearchTextBox_TextChanged()
    {
        if (_isUpdatingView)
        {
            return;
        }

        _presentation.SetSearchText(searchTextBox.Text);
        RefreshGrid(GetCurrentSelectionKey());
    }

    private void EntriesGrid_ColumnHeaderMouseClick(object? sender, DataGridViewCellMouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || e.ColumnIndex < 0)
        {
            return;
        }

        ShortcutListSortColumn column = entriesGrid.Columns[e.ColumnIndex].Name switch
        {
            "locationColumn" => ShortcutListSortColumn.Location,
            "statusColumn" => ShortcutListSortColumn.Status,
            _ => ShortcutListSortColumn.Name,
        };
        _presentation.SortBy(column);
        RefreshGrid(GetCurrentSelectionKey());
    }

    private void RefreshView(string? progressMessage = null, bool refreshSourceRows = true)
    {
        if (IsDisposed)
        {
            return;
        }

        ShortcutSelectionKey? selectedKey = GetCurrentSelectionKey();
        ShortcutSelectionKey? topVisibleKey = GetTopVisibleSelectionKey();
        if (_controller.RecoveryDuplicateRemovalFailureCount == 0)
        {
            _runtimeWarnings.Clear("recovery-duplicates");
        }
        else
        {
            _runtimeWarnings.Set("recovery-duplicates",
                AppStrings.RecoveryDuplicateRemovalFailedFormat(_controller.RecoveryDuplicateRemovalFailureCount));
        }
        if (_controller.ParkedShortcutsWithoutIdentityCount == 0)
        {
            _runtimeWarnings.Clear("shortcut-identity");
        }
        else
        {
            _runtimeWarnings.Set(
                "shortcut-identity",
                AppStrings.ShortcutIdentityUnavailableFormat(_controller.ParkedShortcutsWithoutIdentityCount));
        }

        DisplayStatus(progressMessage, _sourceRows.Count);
        DisplayIssues();
        SchedulePresentationRefresh(refreshSourceRows, selectedKey, topVisibleKey, progressMessage);
    }

    private void RefreshGrid(ShortcutSelectionKey? selectedKey)
    {
        SchedulePresentationRefresh(
            refreshSourceRows: false,
            selectedKey: selectedKey,
            topVisibleKey: GetTopVisibleSelectionKey(),
            progressMessage: null);
    }

    private void SchedulePresentationRefresh(
        bool refreshSourceRows,
        ShortcutSelectionKey? selectedKey,
        ShortcutSelectionKey? topVisibleKey,
        string? progressMessage)
    {
        if (IsDisposed)
        {
            return;
        }

        _sourceRowsDirty |= refreshSourceRows;
        _isPreparingPresentation = true;
        UpdateCommandAvailability();
        DisplayStatus(progressMessage, _sourceRows.Count);

        long generation = Interlocked.Increment(ref _presentationGeneration);
        CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        CancellationTokenSource? previous = Interlocked.Exchange(ref _presentationRefreshCancellation, cancellation);
        CancelRefreshQuietly(previous);

        bool rebuildSourceRows = _sourceRowsDirty;
        IReadOnlyList<ShortcutListPresentationRow> sourceRows = _sourceRows;
        IReadOnlyList<ShortcutListPresentationRow> previousVisibleRows = _currentView.VisibleRows;
        ShortcutListFilter filter = _presentation.Filter;
        string searchText = _presentation.SearchText;
        ShortcutListSortColumn sortColumn = _presentation.SortColumn;
        bool sortDescending = _presentation.SortDescending;
        _ = PrepareAndPublishPresentationAsync(
            generation,
            cancellation,
            rebuildSourceRows,
            sourceRows,
            previousVisibleRows,
            filter,
            searchText,
            sortColumn,
            sortDescending,
            selectedKey,
            topVisibleKey,
            progressMessage);
    }

    private async Task PrepareAndPublishPresentationAsync(
        long generation,
        CancellationTokenSource cancellation,
        bool rebuildSourceRows,
        IReadOnlyList<ShortcutListPresentationRow> existingRows,
        IReadOnlyList<ShortcutListPresentationRow> previousVisibleRows,
        ShortcutListFilter filter,
        string searchText,
        ShortcutListSortColumn sortColumn,
        bool sortDescending,
        ShortcutSelectionKey? selectedKey,
        ShortcutSelectionKey? topVisibleKey,
        string? progressMessage)
    {
        CancellationToken token = cancellation.Token;
        try
        {
            IReadOnlyList<ShortcutListPresentationRow> sourceRows = rebuildSourceRows
                ? await Task.Run(() => BuildShortcutPresentationRows(token), token).ConfigureAwait(false)
                : existingRows;
            ShortcutListViewSnapshot snapshot = await Task.Run(
                () => ShortcutListPresentation.CreateSnapshot(
                    sourceRows,
                    filter,
                    searchText,
                    sortColumn,
                    sortDescending,
                    token),
                token).ConfigureAwait(false);
            bool visibleRowsChanged = !snapshot.VisibleRows.SequenceEqual(previousVisibleRows);
            token.ThrowIfCancellationRequested();
            PostToUi(() =>
            {
                if (IsDisposed || generation != Interlocked.Read(ref _presentationGeneration))
                {
                    return;
                }

                try
                {
                    PublishPresentation(
                        sourceRows,
                        snapshot,
                        visibleRowsChanged,
                        selectedKey,
                        topVisibleKey,
                        progressMessage);
                }
                catch (Exception)
                {
                    ShowPresentationFailure();
                }
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            PostToUi(() =>
            {
                if (IsDisposed || generation != Interlocked.Read(ref _presentationGeneration))
                {
                    return;
                }

                ShowPresentationFailure();
            });
        }
        finally
        {
            Interlocked.CompareExchange(ref _presentationRefreshCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private IReadOnlyList<ShortcutListPresentationRow> BuildShortcutPresentationRows(CancellationToken cancellationToken)
    {
        IReadOnlyList<ShortcutListEntry> entries = _controller.GetShortcutList(cancellationToken);
        List<ShortcutListPresentationRow> rows = new(entries.Count);
        foreach (ShortcutListEntry entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows.Add(CreatePresentationRow(entry));
        }

        return rows.ToArray();
    }

    private void PublishPresentation(
        IReadOnlyList<ShortcutListPresentationRow> sourceRows,
        ShortcutListViewSnapshot snapshot,
        bool visibleRowsChanged,
        ShortcutSelectionKey? selectedKey,
        ShortcutSelectionKey? topVisibleKey,
        string? progressMessage)
    {
        using DataGridViewRedrawScope? redrawScope = visibleRowsChanged && snapshot.VisibleRows.Count > 0
            ? new DataGridViewRedrawScope(entriesGrid)
            : null;
        _isUpdatingView = true;
        try
        {
            if (visibleRowsChanged)
            {
                object? previousDataSource = entriesGrid.DataSource;
                try
                {
                    entriesGrid.DataSource = snapshot.VisibleRows;
                }
                catch
                {
                    entriesGrid.DataSource = previousDataSource;
                    throw;
                }
            }

            _sourceRows = sourceRows;
            _sourceRowsDirty = false;
            _currentView = snapshot;
            UpdateFilterLabels(snapshot);
            UpdateFilterButtonColors();

            bool selectionRestored = selectedKey is ShortcutSelectionKey key
                && SelectVisibleEntry(entry => key.Matches(entry.Entry), scroll: false);
            bool pendingSelectionApplied = false;
            if (!selectionRestored && _pendingShortcutSelection is Guid pendingId)
            {
                selectionRestored = SelectVisibleEntry(
                    entry => entry.Entry.Shortcut?.Id == pendingId,
                    scroll: true);
                pendingSelectionApplied = selectionRestored;
                if (selectionRestored || _controller.HasCompletedScan)
                {
                    _pendingShortcutSelection = null;
                }
            }

            if (!selectionRestored)
            {
                entriesGrid.ClearSelection();
                entriesGrid.CurrentCell = null;
            }

            if (!pendingSelectionApplied && topVisibleKey is ShortcutSelectionKey visibleKey)
            {
                SelectVisibleEntry(entry => visibleKey.Matches(entry.Entry), scroll: true, select: false);
            }

            emptyStateLabel.Text = _unavailableMessage
                ?? (_sourceRows.Count == 0
                    ? _controller.HasCompletedScan ? AppStrings.NoShortcuts : AppStrings.Loading
                    : AppStrings.NoMatchingShortcuts);
            emptyStateLabel.Visible = snapshot.VisibleRows.Count == 0;
            _retryPresentationButton.Visible = false;
            _presentationFailure = null;
            _hasSuccessfulPresentation |= _stateLoaded;
            _isPreparingPresentation = false;

            nameColumn.HeaderCell.SortGlyphDirection = _presentation.SortColumn == ShortcutListSortColumn.Name
                ? _presentation.SortDescending ? SortOrder.Descending : SortOrder.Ascending
                : SortOrder.None;
            locationColumn.HeaderCell.SortGlyphDirection = _presentation.SortColumn == ShortcutListSortColumn.Location
                ? _presentation.SortDescending ? SortOrder.Descending : SortOrder.Ascending
                : SortOrder.None;
            statusColumn.HeaderCell.SortGlyphDirection = _presentation.SortColumn == ShortcutListSortColumn.Status
                ? _presentation.SortDescending ? SortOrder.Descending : SortOrder.Ascending
                : SortOrder.None;
        }
        finally
        {
            _isUpdatingView = false;
        }

        UpdateCommandAvailability();
        DisplayStatus(progressMessage, sourceRows.Count);
        DisplayIssues();
    }

    private void ShowPresentationFailure()
    {
        _isPreparingPresentation = false;
        _presentationFailure = AppStrings.ShortcutListBuildFailure;
        _retryPresentationButton.Visible = true;
        if (!_hasSuccessfulPresentation)
        {
            emptyStateLabel.Text = _presentationFailure;
            emptyStateLabel.Visible = true;
        }

        statusLabel.Text = _presentationFailure;
        UpdateCommandAvailability();
    }

    private bool SelectVisibleEntry(
        Func<ShortcutListPresentationRow, bool> predicate,
        bool scroll,
        bool select = true)
    {
        for (int index = 0; index < _currentView.VisibleRows.Count; index++)
        {
            if (!predicate(_currentView.VisibleRows[index]))
            {
                continue;
            }

            DataGridViewRow row = entriesGrid.Rows[index];
            if (select)
            {
                row.Selected = true;
                entriesGrid.CurrentCell = row.Cells[nameColumn.Index];
            }

            if (scroll)
            {
                entriesGrid.FirstDisplayedScrollingRowIndex = index;
            }
            return true;
        }

        return false;
    }

    private int FindVisibleShortcut(Guid shortcutId)
    {
        for (int index = 0; index < _currentView.VisibleRows.Count; index++)
        {
            if (_currentView.VisibleRows[index].Entry.Shortcut?.Id == shortcutId)
            {
                return index;
            }
        }

        return -1;
    }

    private void SelectGridRow(int rowIndex, bool scrollToRow)
    {
        if (rowIndex < 0 || rowIndex >= entriesGrid.Rows.Count)
        {
            return;
        }

        DataGridViewRow row = entriesGrid.Rows[rowIndex];
        row.Selected = true;
        entriesGrid.CurrentCell = row.Cells[nameColumn.Index];
        if (scrollToRow)
        {
            entriesGrid.FirstDisplayedScrollingRowIndex = rowIndex;
        }
    }

    private void EntriesGrid_CellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0
            || entriesGrid.Rows[e.RowIndex].DataBoundItem is not ShortcutListPresentationRow item)
        {
            return;
        }

        WindowsTheme.ApplyGridCellStyle(e.CellStyle, e.RowIndex);
        if (e.ColumnIndex == statusColumn.Index)
        {
            WindowsTheme.ApplyStatusCell(e.CellStyle, item.NeedsReview, item.Approved, item.Recovery);
        }
    }

    private void PostToUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // The window is closing.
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

    private ShortcutListPresentationRow CreatePresentationRow(ShortcutListEntry entry)
    {
        string status = GetStatusName(entry);
        TrackedShortcut? shortcut = entry.Shortcut;
        bool recovery = entry.Status == ShortcutStatus.Parked
            || shortcut is not null && (shortcut.Operation != ShortcutOperation.None
                || _controller.HasCompletedScan && !_controller.IsManageableShortcut(shortcut.Id));
        bool needsReview = !recovery && (shortcut is null || entry.Status == ShortcutStatus.Pending);
        bool approved = !recovery && entry.Status == ShortcutStatus.ApprovedVisible;
        return new ShortcutListPresentationRow(
            entry,
            GetLocationName(entry),
            status,
            needsReview,
            approved,
            recovery,
            entry.IsHidden);
    }

    private void UpdateFilterLabels(ShortcutListViewSnapshot snapshot)
    {
        allFilterButton.Text = AppStrings.AllFilterFormat(snapshot.AllCount);
        needsReviewFilterButton.Text = AppStrings.NeedsReviewFilterFormat(snapshot.NeedsReviewCount);
        approvedFilterButton.Text = AppStrings.ApprovedFilterFormat(snapshot.ApprovedCount);
        recoveryFilterButton.Text = AppStrings.RecoveryFilterFormat(snapshot.RecoveryCount);
    }

    private void UpdateFilterButtonColors()
    {
        foreach (RadioButton button in new[]
                 {
                     allFilterButton,
                     needsReviewFilterButton,
                     approvedFilterButton,
                     recoveryFilterButton,
                 })
        {
            WindowsTheme.ApplyFilterButton(button);
        }
    }

    private void ApplyTheme()
    {
        WindowsTheme.Apply(this);
        WindowsTheme.Apply(moreMenu);
        WindowsTheme.Apply(_shortcutActionsMenu);
        UpdateFilterButtonColors();
        entriesGrid.Invalidate();
        ThemeChanged?.Invoke();
    }

    private void UpdateCommandAvailability()
    {
        ShortcutListPresentationRow? selectedRow = GetSelectedRow();
        ShortcutListEntry? selected = selectedRow?.Entry;
        TrackedShortcut? shortcut = selected?.Shortcut;
        bool manageable = shortcut is not null && _controller.IsManageableShortcut(shortcut.Id);
        bool noOperation = manageable
            && shortcut!.Operation == ShortcutOperation.None
            && shortcut.Status != ShortcutStatus.ScheduledForAutoParking;
        bool activeShortcut = shortcut?.Status is ShortcutStatus.Pending or ShortcutStatus.ApprovedVisible;
        bool canApprove = _canManage && noOperation && shortcut?.Status == ShortcutStatus.Pending;
        bool canPark = _canManage && noOperation && activeShortcut;
        bool canRestore = _canManage && noOperation && shortcut?.Status == ShortcutStatus.Parked;
        bool canMoveToUser = _canManage && noOperation && activeShortcut
            && selected?.RootKind == DesktopRootKind.Public;
        bool canMoveToPublic = _canManage && noOperation && activeShortcut
            && selected?.RootKind == DesktopRootKind.User
            && shortcut is { IsDesktopGuardShortcut: false };
        bool canRetry = _canManage && manageable && shortcut?.Operation != ShortcutOperation.None
            && shortcut is not null
            && _controller.IsOperationUnresolved(shortcut.Id);
        bool canUseShortcutActions = _canManage && !_isPreparingPresentation && noOperation && shortcut is not null;

        SetActionButton(approveButton, canApprove);
        SetActionButton(parkButton, canPark);
        SetActionButton(restoreButton, canRestore);
        SetActionButton(moveToUserButton, canMoveToUser);
        SetActionButton(moveToPublicButton, canMoveToPublic);
        SetActionButton(retryOperationButton, canRetry);
        SetActionButton(_shortcutActionsButton, canUseShortcutActions);
        _renameShortcutMenuItem.Enabled = canUseShortcutActions;
        _deleteShortcutMenuItem.Enabled = canUseShortcutActions;
        _propertiesMenuItem.Enabled = canUseShortcutActions;
        _makeVisibleMenuItem.Enabled = canUseShortcutActions && selectedRow?.Entry.IsHidden == true;

        if (selectedRow is null)
        {
            selectedItemLabel.Text = AppStrings.SelectShortcutForActions;
        }
        else
        {
            selectedItemLabel.Text = AppStrings.SelectedShortcutFormat(selected!.Name, selectedRow.Status);
        }

        scanButton.Enabled = CanScanNow;
        addDesktopShortcutButton.Visible = _canManage && _controller.CanAddDesktopShortcut;
        addDesktopShortcutButton.Enabled = CanAddDesktopShortcut;
        moreButton.Enabled = _canManage && !_isPreparingPresentation;
        CommandAvailabilityChanged?.Invoke();
    }

    private async Task RunCommandAsync(
        Func<Task> command,
        string progressMessage,
        bool showFailureDialog = false,
        IWin32Window? failureDialogOwner = null)
    {
        if (!_canManage || _isBusy)
        {
            return;
        }

        _isBusy = true;
        RefreshView(progressMessage, refreshSourceRows: false);
        try
        {
            await command();
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // Detailed exception text can include untrusted paths, so show a bounded resource message instead.
            if (showFailureDialog)
            {
                MessageBox.Show(
                    failureDialogOwner ?? this,
                    GetFailureMessage(exception),
                    AppStrings.ApplicationTitle,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }
        finally
        {
            _isBusy = false;
            RefreshView();
        }
    }

    private void OnControllerStateChanged()
    {
        Interlocked.Increment(ref _presentationGeneration);
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action(() =>
                {
                    _sourceRowsDirty = true;
                    RefreshView();
                }));
            }
            catch (InvalidOperationException)
            {
                // The window is closing.
            }

            return;
        }

        _sourceRowsDirty = true;
        RefreshView();
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color)
            || IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(new Action(ApplyTheme));
        }
        catch (InvalidOperationException)
        {
            // The window is closing.
        }
    }

    private void DisplayStatus(string? progressMessage, int itemCount)
    {
        if (!string.IsNullOrWhiteSpace(progressMessage))
        {
            statusLabel.Text = progressMessage;
            return;
        }

        if (_controller.LastFailure is not null)
        {
            statusLabel.Text = GetFailureMessage(_controller.LastFailure);
            return;
        }

        if (_controller.StartupFailure is not null)
        {
            statusLabel.Text = AppStrings.StartupFailure;
            return;
        }

        if (_presentationFailure is not null)
        {
            statusLabel.Text = _presentationFailure;
            return;
        }

        if (_unavailableMessage is not null)
        {
            statusLabel.Text = _unavailableMessage;
            return;
        }

        IReadOnlyList<string> runtimeWarningMessages = _runtimeWarnings.Messages;
        if (runtimeWarningMessages.Count > 0)
        {
            statusLabel.Text = runtimeWarningMessages[0];
            return;
        }

        if (!_stateLoaded || !_controller.HasCompletedScan)
        {
            statusLabel.Text = _stateLoaded ? AppStrings.Scanning : AppStrings.Loading;
            return;
        }

        statusLabel.Text = _controller.ScanIssues.Count == 0
            ? string.Format(AppStrings.ScanCompleteFormat, itemCount)
            : string.Format(AppStrings.ScanCompleteWithIssuesFormat, itemCount, _controller.ScanIssues.Count);
    }

    private void DisplayIssues()
    {
        List<string> messages = [];
        if (_controller.LastFailure is not null)
        {
            messages.Add(GetFailureMessage(_controller.LastFailure));
        }

        if (_controller.StartupFailure is not null)
        {
            messages.Add(AppStrings.StartupFailure);
        }

        IReadOnlyList<string> runtimeWarningMessages = _runtimeWarnings.Messages;
        messages.AddRange(runtimeWarningMessages);
        messages.AddRange(_controller.ScanIssues.Take(MaximumDisplayedIssues).Select(GetIssueMessage));
        int totalMessageCount = (_controller.LastFailure is null ? 0 : 1)
            + (_controller.StartupFailure is null ? 0 : 1)
            + runtimeWarningMessages.Count
            + _controller.ScanIssues.Count;
        issuesPanel.Visible = totalMessageCount > 0;
        if (totalMessageCount == 0)
        {
            _issuesExpanded = false;
            issuesListBox.Visible = false;
            return;
        }

        issuesToggleButton.Text = AppStrings.IssuesCountFormat(totalMessageCount);
        issuesToggleButton.TextAlign = ContentAlignment.MiddleLeft;
        issuesListBox.BeginUpdate();
        issuesListBox.Items.Clear();
        foreach (string message in messages.Take(MaximumDisplayedIssues))
        {
            issuesListBox.Items.Add(message);
        }

        if (totalMessageCount > MaximumDisplayedIssues)
        {
            issuesListBox.Items.Add(string.Format(
                AppStrings.AdditionalIssuesFormat,
                totalMessageCount - MaximumDisplayedIssues));
        }

        issuesListBox.EndUpdate();
        issuesListBox.Visible = _issuesExpanded;
    }

    private void ToggleIssues()
    {
        _issuesExpanded = !_issuesExpanded;
        issuesListBox.Visible = _issuesExpanded;
    }

    private void SetActionButton(Button button, bool canRun)
    {
        button.Visible = canRun;
        button.Enabled = canRun && !_isBusy && !_isPreparingPresentation;
    }

    private ShortcutListEntry? GetSelectedEntry()
    {
        return GetSelectedRow()?.Entry;
    }

    private ShortcutListPresentationRow? GetSelectedRow()
    {
        return entriesGrid.CurrentRow?.DataBoundItem as ShortcutListPresentationRow
            ?? entriesGrid.SelectedRows.Cast<DataGridViewRow>()
                .Select(row => row.DataBoundItem as ShortcutListPresentationRow)
                .FirstOrDefault(row => row is not null);
    }

    private ShortcutSelectionKey? GetCurrentSelectionKey()
    {
        return GetSelectionKey(GetSelectedEntry());
    }

    private ShortcutSelectionKey? GetTopVisibleSelectionKey()
    {
        int rowIndex = entriesGrid.FirstDisplayedScrollingRowIndex;
        return rowIndex >= 0 && rowIndex < entriesGrid.Rows.Count
            ? GetSelectionKey((entriesGrid.Rows[rowIndex].DataBoundItem as ShortcutListPresentationRow)?.Entry)
            : null;
    }

    private static ShortcutSelectionKey? GetSelectionKey(ShortcutListEntry? entry)
    {
        return entry is null
            ? null
            : entry.Shortcut is TrackedShortcut shortcut
                ? new ShortcutSelectionKey(shortcut.Id, entry.RootKind, entry.Name)
                : new ShortcutSelectionKey(null, entry.RootKind, entry.Name);
    }

    private static string GetLocationName(ShortcutListEntry entry)
    {
        return entry.Status == ShortcutStatus.Parked
            ? AppStrings.RecoveryFolder
            : entry.RootKind == DesktopRootKind.Public
                ? AppStrings.PublicDesktop
                : AppStrings.UserDesktop;
    }

    private string GetStatusName(ShortcutListEntry entry)
    {
        if (entry.Shortcut is not TrackedShortcut shortcut)
        {
            return AppStrings.ReviewRequired;
        }

        if (_controller.IsOperationUnresolved(shortcut.Id))
        {
            return AppStrings.RecoveryCheckRequired;
        }

        if (_controller.HasCompletedScan && !_controller.IsManageableShortcut(shortcut.Id))
        {
            return AppStrings.RecoveryCheckRequired;
        }

        return shortcut.Operation switch
        {
            ShortcutOperation.Parking => AppStrings.Parking,
            ShortcutOperation.Restoring => AppStrings.Restoring,
            ShortcutOperation.Moving => AppStrings.Moving,
            ShortcutOperation.Creating => AppStrings.CreatingDesktopShortcut,
            ShortcutOperation.Renaming => AppStrings.Renaming,
            ShortcutOperation.DeletingToRecycleBin => AppStrings.MovingToRecycleBin,
            ShortcutOperation.DeletingPermanently or ShortcutOperation.RemovingRecoveryDuplicate => AppStrings.PermanentlyDeleting,
            _ => shortcut.Status switch
            {
                ShortcutStatus.Pending => AppStrings.PendingReview,
                ShortcutStatus.ApprovedVisible => AppStrings.ApprovedVisible,
                ShortcutStatus.Parked => AppStrings.Parked,
                ShortcutStatus.ScheduledForAutoParking => AppStrings.ScheduledForAutoParking,
                _ => AppStrings.RecoveryCheckRequired,
            },
        };
    }

    private static string GetRootName(DesktopRootKind rootKind)
    {
        return rootKind == DesktopRootKind.Public ? AppStrings.PublicDesktop : AppStrings.UserDesktop;
    }

    private static string GetIssueMessage(DesktopScanIssue issue)
    {
        string rootName = GetRootName(issue.RootKind);
        return issue.Kind switch
        {
            DesktopScanIssueKind.RootUnavailable => string.Format(AppStrings.RootUnavailableFormat, rootName),
            DesktopScanIssueKind.RootPathChanged => string.Format(AppStrings.RootPathChangedFormat, rootName),
            DesktopScanIssueKind.RootCouldNotBeRead => string.Format(AppStrings.RootCouldNotBeReadFormat, rootName),
            DesktopScanIssueKind.EntryCouldNotBeInspected => string.Format(AppStrings.EntryCouldNotBeInspectedFormat, rootName),
            DesktopScanIssueKind.EntryOutsideRootSkipped => string.Format(AppStrings.EntryOutsideRootSkippedFormat, rootName),
            DesktopScanIssueKind.ReparsePointSkipped => string.Format(AppStrings.ReparsePointSkippedFormat, rootName),
            DesktopScanIssueKind.EntryLimitReached => string.Format(AppStrings.EntryLimitReachedFormat, rootName),
            _ => AppStrings.UnknownScanIssue,
        };
    }

    private static string GetFailureMessage(Exception exception)
    {
        if (exception is ShortcutFileOperationException fileException)
        {
            return fileException.Failure switch
            {
                ShortcutFileOperationFailure.DestinationConflict => AppStrings.DestinationConflict,
                ShortcutFileOperationFailure.DesktopShortcutAlreadyExists => AppStrings.DesktopShortcutAlreadyExists,
                ShortcutFileOperationFailure.FileNotStable => AppStrings.FileNotStable,
                ShortcutFileOperationFailure.SourceChanged => AppStrings.FileNotStable,
                ShortcutFileOperationFailure.SourceMissing => AppStrings.SourceMissing,
                ShortcutFileOperationFailure.AccessDenied => AppStrings.AccessDenied,
                ShortcutFileOperationFailure.FileLocked => AppStrings.FileLocked,
                ShortcutFileOperationFailure.ElevationCancelled => AppStrings.ElevationCancelled,
                ShortcutFileOperationFailure.ElevationFailed => AppStrings.ElevationFailed,
                ShortcutFileOperationFailure.InvalidPath => AppStrings.InvalidPath,
                ShortcutFileOperationFailure.RecoveryUnavailable => AppStrings.RecoveryUnavailable,
                ShortcutFileOperationFailure.AmbiguousRecovery => AppStrings.AmbiguousRecovery,
                ShortcutFileOperationFailure.IoFailure => AppStrings.IoFailure,
                _ => AppStrings.OperationFailure,
            };
        }

        if (exception is StateStoreException stateException)
        {
            return stateException.Kind switch
            {
                StateStoreFailureKind.Corrupt or StateStoreFailureKind.UnsafePath => AppStrings.StateLoadFailure,
                StateStoreFailureKind.TooLarge => AppStrings.StateTooLarge,
                _ => AppStrings.StateUnavailable,
            };
        }

        return exception is UnauthorizedAccessException or System.Security.SecurityException
            ? AppStrings.AccessDenied
            : AppStrings.OperationFailure;
    }

    private async void MainForm_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F12 && e.Modifiers == (Keys.Control | Keys.Shift | Keys.Alt))
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            MessageBox.Show(
                this,
                EmbeddedContent.Read(),
                AppStrings.ApplicationTitle,
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        if (e.KeyCode == Keys.F && e.Modifiers == Keys.Control)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            searchTextBox.Focus();
            searchTextBox.SelectAll();
            return;
        }

        if (e.Modifiers != Keys.None || !entriesGrid.ContainsFocus)
        {
            return;
        }

        switch (e.KeyCode)
        {
            case Keys.F2 when _renameShortcutMenuItem.Enabled && !_isBusy:
                e.Handled = true;
                e.SuppressKeyPress = true;
                await RenameSelectedAsync();
                break;
            case Keys.Delete when _deleteShortcutMenuItem.Enabled && !_isBusy:
                e.Handled = true;
                e.SuppressKeyPress = true;
                await DeleteSelectedAsync();
                break;
        }
    }

    private void UpdateRuntimeWarning(string source, string? warning)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action(() => UpdateRuntimeWarning(source, warning)));
            }
            catch (InvalidOperationException)
            {
                // The window is closing.
            }

            return;
        }

        bool changed = warning is null
            ? _runtimeWarnings.Clear(source)
            : _runtimeWarnings.Set(source, warning);
        if (changed)
        {
            RefreshView(refreshSourceRows: false);
        }
    }

    private sealed record ShortcutSelectionKey(Guid? Id, DesktopRootKind RootKind, string Name)
    {
        public bool Matches(ShortcutListEntry entry)
        {
            return Id is Guid id
                ? entry.Shortcut?.Id == id
                : entry.Shortcut is null
                    && entry.RootKind == RootKind
                    && string.Equals(entry.Name, Name, StringComparison.OrdinalIgnoreCase);
        }
    }
}
