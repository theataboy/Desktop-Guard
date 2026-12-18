using System.Collections.Concurrent;
using DesktopGuard.App.DesktopScanning;
using DesktopGuard.App.Notifications;
using DesktopGuard.App.Persistence;
using DesktopGuard.App.ShortcutManagement;
using DesktopGuard.App.Startup;
using DesktopGuard.Core.DesktopScanning;
using DesktopGuard.Core.Shortcuts;
using DesktopGuard.Core.State;

namespace DesktopGuard.App.Application;

internal sealed class DesktopGuardController
{
    private const int MaximumNotificationsPerScan = 5;
    private const long MaximumIdentityReadBytesPerScan = 64 * 1024 * 1024;
    private const long MaximumIdentityBackfillBytes = 64 * 1024 * 1024;

    private readonly DesktopInventoryScanner _scanner;
    private readonly InventoryReconciler _reconciler;
    private readonly IDesktopGuardStateStore _stateStore;
    private readonly ShortcutFileManager _fileManager;
    private readonly IStartAtSignInManager _startAtSignInManager;
    private readonly WindowsNotificationService _notifications;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, byte> _unresolvedOperationIds = new();

    private DesktopGuardState _state = new();
    private DesktopInventorySnapshot _inventory = new([]);
    private IReadOnlyList<DesktopScanIssue> _scanIssues = [];
    private Exception? _lastFailure;
    private Exception? _startupFailure;
    private Guid? _nextRecoveryDuplicateCandidateId;
    private bool _hasCompletedScan;

    public DesktopGuardController(
        DesktopInventoryScanner scanner,
        InventoryReconciler reconciler,
        IDesktopGuardStateStore stateStore,
        ShortcutFileManager fileManager,
        IStartAtSignInManager startAtSignInManager,
        WindowsNotificationService notifications)
    {
        ArgumentNullException.ThrowIfNull(scanner);
        ArgumentNullException.ThrowIfNull(reconciler);
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(fileManager);
        ArgumentNullException.ThrowIfNull(startAtSignInManager);
        ArgumentNullException.ThrowIfNull(notifications);
        _scanner = scanner;
        _reconciler = reconciler;
        _stateStore = stateStore;
        _fileManager = fileManager;
        _startAtSignInManager = startAtSignInManager;
        _notifications = notifications;
    }

    public event Action? StateChanged;

    public DesktopGuardState State => _state;

    public bool HasLoadedState { get; private set; }

    public bool HasCompletedScan => _hasCompletedScan;

    public IReadOnlyList<DesktopEvent> ActivityHistory => _state.Events.ToArray();

    public IReadOnlyList<DesktopScanIssue> ScanIssues => _scanIssues;

    public Exception? LastFailure => _lastFailure;

    public Exception? StartupFailure => _startupFailure;

    public bool ContainsShortcut(Guid shortcutId)
    {
        return shortcutId != Guid.Empty && _state.Shortcuts.Any(shortcut => shortcut.Id == shortcutId);
    }

    public bool IsOperationUnresolved(Guid shortcutId)
    {
        return _unresolvedOperationIds.ContainsKey(shortcutId);
    }

    public bool IsManageableShortcut(Guid shortcutId)
    {
        TrackedShortcut? shortcut = _state.Shortcuts.FirstOrDefault(item => item.Id == shortcutId);
        DesktopRootCheckpoint? userRoot = _state.Roots.FirstOrDefault(root => root.RootKind == DesktopRootKind.User);
        if (shortcut is null
            || userRoot is null
            || !IsRootCurrentAndComplete(DesktopRootKind.User, userRoot.RootPath)
            || !IsRootCurrentAndComplete(shortcut.RootKind, shortcut.RootPath))
        {
            return false;
        }

        if (ShortcutStateTransitions.IsDesktopShortcutName(shortcut.Name)
            && (_state.Roots.FirstOrDefault(root => root.RootKind == DesktopRootKind.Public) is not DesktopRootCheckpoint publicRoot
                || !IsRootCurrentAndComplete(DesktopRootKind.Public, publicRoot.RootPath)))
        {
            return false;
        }

        return shortcut.Operation != ShortcutOperation.Moving
            || shortcut.TargetRootKind is DesktopRootKind targetKind
                && shortcut.TargetRootPath is not null
                && IsRootCurrentAndComplete(targetKind, shortcut.TargetRootPath);
    }

    public bool IsCurrentUserShortcut(Guid shortcutId)
    {
        TrackedShortcut? shortcut = _state.Shortcuts.FirstOrDefault(item => item.Id == shortcutId);
        return shortcut is not null
            && shortcut.RootKind == DesktopRootKind.User
            && IsManageableShortcut(shortcutId);
    }

    public string RecoveryDirectoryPath => _stateStore.RecoveryDirectoryPath;

    public int ParkedShortcutsWithoutIdentityCount => _state.Shortcuts.Count(shortcut =>
        shortcut.Status == ShortcutStatus.Parked && shortcut.ShortcutIdentityHash is null);

    public int RecoveryDuplicateRemovalFailureCount { get; private set; }

    public bool CanAddDesktopShortcut
    {
        get
        {
            DesktopRootCheckpoint? userRoot = _state.Roots.FirstOrDefault(root => root.RootKind == DesktopRootKind.User);
            DesktopRootCheckpoint? publicRoot = _state.Roots.FirstOrDefault(root => root.RootKind == DesktopRootKind.Public);
            return userRoot is not null
                && publicRoot is not null
                && IsRootCurrentAndComplete(DesktopRootKind.User, userRoot.RootPath)
                && IsRootCurrentAndComplete(DesktopRootKind.Public, publicRoot.RootPath)
                && !_state.Shortcuts.Any(shortcut => ShortcutStateTransitions.IsDesktopShortcutName(shortcut.Name))
                && !_inventory.Roots.Any(root => root.Entries.Any(entry =>
                    ShortcutStateTransitions.IsDesktopShortcutName(entry.Name)));
        }
    }

    public IReadOnlyList<ShortcutListEntry> GetShortcutList(CancellationToken cancellationToken = default)
    {
        DesktopGuardState state = _state;
        DesktopInventorySnapshot inventory = _inventory;
        List<ShortcutListEntry> entries = [];
        foreach (TrackedShortcut shortcut in state.Shortcuts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.Add(new ShortcutListEntry(
                shortcut.Name,
                shortcut.RootKind,
                shortcut.Status,
                shortcut,
                TryReadHidden(shortcut)));
        }

        foreach (DesktopRootSnapshot publicRoot in inventory.Roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (publicRoot.RootKind != DesktopRootKind.Public || !publicRoot.IsComplete)
            {
                continue;
            }

            DesktopRootCheckpoint? publicCheckpoint = state.Roots.FirstOrDefault(
                root => root.RootKind == DesktopRootKind.Public);
            bool checkpointMatchesRoot = publicCheckpoint is not null
                && PathsEqual(publicCheckpoint.RootPath, publicRoot.RootPath);
            foreach (DesktopInventoryEntry entry in publicRoot.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Kind != DesktopEntryKind.Shortcut
                    || (checkpointMatchesRoot
                        && !publicCheckpoint!.KnownPaths.Any(path => PathsEqual(path, entry.Path)))
                    || (checkpointMatchesRoot && state.Shortcuts.Any(shortcut =>
                        shortcut.RootKind == DesktopRootKind.Public
                        && PathsEqual(shortcut.RootPath, publicRoot.RootPath)
                        && PathsEqual(shortcut.OriginalPath, entry.Path))))
                {
                    continue;
                }

                entries.Add(new ShortcutListEntry(
                    entry.Name,
                    DesktopRootKind.Public,
                    Status: null,
                    Shortcut: null,
                    IsHidden: entry.IsHidden));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return entries
            .OrderBy(entry => entry.RootKind)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private bool TryReadHidden(TrackedShortcut shortcut)
    {
        try
        {
            return _fileManager.IsHidden(shortcut);
        }
        catch (Exception exception) when (exception is ShortcutFileOperationException
            or StateStoreException
            or IOException
            or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            return shortcut.IsHidden;
        }
    }

    public void Initialize()
    {
        LoadState();
        CompleteInitialization();
    }

    public void LoadState()
    {
        _state = _stateStore.Load();
        HasLoadedState = true;
    }

    public void CompleteInitialization()
    {
        if (!HasLoadedState)
        {
            throw new InvalidOperationException("The state must be loaded before initialization can continue.");
        }

        ResolveInterruptedOperations();
        BackfillParkedShortcutIdentities();

        RefreshAsync(CancellationToken.None, showNotifications: true).GetAwaiter().GetResult();

        try
        {
            _startAtSignInManager.SetEnabled(_state.StartAtSignIn, _state.StartMinimized);
        }
        catch (Exception exception) when (IsExpectedStartupException(exception))
        {
            _startupFailure = exception;
        }

        StateChanged?.Invoke();
    }

    public async Task RefreshAsync(CancellationToken cancellationToken, bool showNotifications = true)
    {
        InventoryReconciliation? reconciliation = null;
        List<(TrackedShortcut Shortcut, DesktopEventReason Reason)> autoParkingFailures = [];
        int removedDuplicates = 0;
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DesktopScanResult scanResult = await Task.Run(_scanner.Scan, cancellationToken).ConfigureAwait(false);
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            (DesktopInventorySnapshot inventory, Dictionary<string, ShortcutIdentityReadResult> identities) =
                EnrichSnapshotWithShortcutIdentities(scanResult.Inventory);
            reconciliation = _reconciler.Reconcile(_state, inventory, nowUtc);
            _state = _stateStore.Save(reconciliation.State);
            _inventory = inventory;
            autoParkingFailures = await AutoParkDueShortcutsAsync(identities, nowUtc, cancellationToken)
                .ConfigureAwait(false);
            removedDuplicates = RemoveRecoveryDuplicates();
            List<DesktopScanIssue> issues = [.. scanResult.Issues];
            foreach (DesktopRootSnapshot scannedRoot in scanResult.Inventory.Roots)
            {
                DesktopRootCheckpoint? savedRoot = _state.Roots.FirstOrDefault(
                    root => root.RootKind == scannedRoot.RootKind);
                if (savedRoot is not null
                    && scannedRoot.IsComplete
                    && !PathsEqual(savedRoot.RootPath, scannedRoot.RootPath))
                {
                    issues.Add(new DesktopScanIssue(scannedRoot.RootKind, DesktopScanIssueKind.RootPathChanged));
                }
            }

            _scanIssues = issues;
            _lastFailure = null;
            _hasCompletedScan = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _lastFailure = exception;
            throw;
        }
        finally
        {
            _stateGate.Release();
        }

        StateChanged?.Invoke();
        if (showNotifications && reconciliation is not null)
        {
            await ShowNewItemNotificationsAsync(
                reconciliation,
                autoParkingFailures,
                removedDuplicates,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ApproveAsync(Guid shortcutId, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureManageableShortcut(shortcutId);
            TrackedShortcut shortcut = FindShortcut(shortcutId);
            DesktopGuardState updated = ShortcutStateTransitions.Approve(_state, shortcutId);
            SaveWithActivity(
                updated,
                shortcut,
                DesktopEventKind.ActionSucceeded,
                DesktopActivityAction.Approve,
                DesktopEventOutcome.Succeeded);
            _lastFailure = null;
        }
        catch (Exception exception)
        {
            if (exception is not OperationCanceledException)
            {
                _lastFailure = exception;
            }

            throw;
        }
        finally
        {
            _stateGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task RenameAsync(Guid shortcutId, string baseName, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool started = false;
        try
        {
            EnsureManageableShortcut(shortcutId);
            TrackedShortcut shortcut = FindShortcut(shortcutId);
            string targetName = baseName + Path.GetExtension(shortcut.Name);
            _fileManager.EnsureRenameDestinationAvailable(shortcut, targetName);
            bool isHidden = _fileManager.IsHidden(shortcut);
            DesktopGuardState prepared = ShortcutStateTransitions.SetHidden(_state, shortcutId, isHidden);
            DesktopGuardState pending = ShortcutStateTransitions.BeginRename(prepared, shortcutId, targetName);
            SaveWithActivity(
                pending,
                shortcut,
                DesktopEventKind.ActionStarted,
                DesktopActivityAction.Rename,
                DesktopEventOutcome.Started);
            started = true;

            try
            {
                await _fileManager.RenameAsync(FindShortcut(pending, shortcutId), cancellationToken)
                    .ConfigureAwait(false);
                DesktopGuardState completed = ShortcutStateTransitions.CompleteRename(_state, shortcutId);
                SaveWithActivity(
                    completed,
                    FindShortcut(completed, shortcutId),
                    DesktopEventKind.ActionSucceeded,
                    DesktopActivityAction.Rename,
                    DesktopEventOutcome.Succeeded);
                _unresolvedOperationIds.TryRemove(shortcutId, out _);
                _lastFailure = null;
            }
            catch (Exception exception)
            {
                if (TryReconcileFailedOperation(shortcutId, exception) != PendingOperationResolution.OperationMovedFile)
                {
                    throw;
                }
            }
        }
        catch (Exception exception)
        {
            if (!started && exception is not OperationCanceledException)
            {
                TrySavePreflightFailure(shortcutId, DesktopActivityAction.Rename, exception);
            }

            if (exception is not OperationCanceledException)
            {
                _lastFailure = exception;
            }

            throw;
        }
        finally
        {
            _stateGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task DeleteAsync(Guid shortcutId, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureManageableShortcut(shortcutId);
            TrackedShortcut shortcut = FindShortcut(shortcutId);
            DesktopGuardState pending = ShortcutStateTransitions.BeginDelete(_state, shortcutId);
            SaveWithActivity(
                pending,
                shortcut,
                DesktopEventKind.ActionStarted,
                DesktopActivityAction.Delete,
                DesktopEventOutcome.Started);

            try
            {
                await _fileManager.DeleteAsync(FindShortcut(pending, shortcutId), cancellationToken)
                    .ConfigureAwait(false);
                DesktopGuardState completed = ShortcutStateTransitions.CompleteDelete(_state, shortcutId);
                SaveWithActivity(
                    completed,
                    shortcut,
                    DesktopEventKind.ActionSucceeded,
                    DesktopActivityAction.Delete,
                    DesktopEventOutcome.Succeeded);
                _unresolvedOperationIds.TryRemove(shortcutId, out _);
                _lastFailure = null;
            }
            catch (Exception exception)
            {
                if (TryReconcileFailedOperation(shortcutId, exception) != PendingOperationResolution.OperationMovedFile)
                {
                    throw;
                }
            }
        }
        catch (Exception exception)
        {
            if (exception is not OperationCanceledException)
            {
                _lastFailure = exception;
            }

            throw;
        }
        finally
        {
            _stateGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task MakeVisibleAsync(Guid shortcutId, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureManageableShortcut(shortcutId);
            TrackedShortcut shortcut = FindShortcut(shortcutId);
            SaveWithActivity(
                _state,
                shortcut,
                DesktopEventKind.ActionStarted,
                DesktopActivityAction.MakeVisible,
                DesktopEventOutcome.Started);
            try
            {
                await _fileManager.MakeVisibleAsync(shortcut, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                TrySaveActivityFailure(_state, shortcut, DesktopActivityAction.MakeVisible, exception);
                throw;
            }

            DesktopGuardState updated = ShortcutStateTransitions.SetHidden(_state, shortcutId, false);
            SaveWithActivity(
                updated,
                shortcut,
                DesktopEventKind.ActionSucceeded,
                DesktopActivityAction.MakeVisible,
                DesktopEventOutcome.Succeeded);
            _lastFailure = null;
        }
        catch (Exception exception)
        {
            if (exception is not OperationCanceledException)
            {
                _lastFailure = exception;
            }

            throw;
        }
        finally
        {
            _stateGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task OpenPropertiesAsync(Guid shortcutId, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureManageableShortcut(shortcutId);
            TrackedShortcut shortcut = FindShortcut(shortcutId);
            SaveWithActivity(
                _state,
                shortcut,
                DesktopEventKind.ActionStarted,
                DesktopActivityAction.OpenProperties,
                DesktopEventOutcome.Started);
            try
            {
                _fileManager.OpenProperties(shortcut);
            }
            catch (Exception exception)
            {
                TrySaveActivityFailure(_state, shortcut, DesktopActivityAction.OpenProperties, exception);
                throw;
            }

            SaveWithActivity(
                _state,
                shortcut,
                DesktopEventKind.ActionSucceeded,
                DesktopActivityAction.OpenProperties,
                DesktopEventOutcome.Succeeded);
            _lastFailure = null;
        }
        catch (Exception exception)
        {
            if (exception is not OperationCanceledException)
            {
                _lastFailure = exception;
            }

            throw;
        }
        finally
        {
            _stateGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task SetStartupPreferencesAsync(
        bool startAtSignIn,
        bool startMinimized,
        int autoParkDelayMinutes,
        CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DesktopGuardState updated = ShortcutStateTransitions.SetStartMinimized(
                ShortcutStateTransitions.SetStartAtSignIn(
                    ShortcutStateTransitions.SetAutoParkDelayMinutes(_state, autoParkDelayMinutes),
                    startAtSignIn),
                startMinimized);
            _startAtSignInManager.SetEnabled(updated.StartAtSignIn, updated.StartMinimized);
            _state = _stateStore.Save(updated);
            _startupFailure = null;
            _lastFailure = null;
        }
        catch (Exception exception)
        {
            _lastFailure = exception;
            try
            {
                _startAtSignInManager.SetEnabled(_state.StartAtSignIn, _state.StartMinimized);
            }
            catch (Exception rollbackException) when (IsExpectedStartupException(rollbackException))
            {
                _startupFailure = rollbackException;
            }

            throw;
        }
        finally
        {
            _stateGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task AddDesktopShortcutAsync(CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool stateMayHaveChanged = false;
        try
        {
            if (!CanAddDesktopShortcut)
            {
                throw new ShortcutFileOperationException(ShortcutFileOperationFailure.InvalidPath);
            }

            DesktopRootCheckpoint userRoot = _state.Roots.Single(root => root.RootKind == DesktopRootKind.User);
            _fileManager.EnsureDesktopShortcutAvailable(userRoot.RootPath);
            DesktopGuardState pending = ShortcutStateTransitions.BeginCreation(
                _state,
                userRoot.RootPath,
                DesktopShortcutCreator.LinkName);
            Guid shortcutId = pending.Shortcuts[^1].Id;
            stateMayHaveChanged = true;
            TrackedShortcut creatingShortcut = FindShortcut(pending, shortcutId);
            SaveWithActivity(
                pending,
                creatingShortcut,
                DesktopEventKind.ActionStarted,
                DesktopActivityAction.CreateDesktopShortcut,
                DesktopEventOutcome.Started);

            try
            {
                _fileManager.CreateDesktopShortcut(
                    FindShortcut(pending, shortcutId),
                    System.Windows.Forms.Application.ExecutablePath,
                    contentHash =>
                    {
                        DesktopGuardState hashed = ShortcutStateTransitions.RecordCreationHash(
                            _state,
                            shortcutId,
                            contentHash);
                        _state = _stateStore.Save(hashed);
                    });
                DesktopGuardState completed = ShortcutStateTransitions.CompleteCreation(_state, shortcutId);
                SaveWithActivity(
                    completed,
                    FindShortcut(completed, shortcutId),
                    DesktopEventKind.ActionSucceeded,
                    DesktopActivityAction.CreateDesktopShortcut,
                    DesktopEventOutcome.Succeeded);
                _unresolvedOperationIds.TryRemove(shortcutId, out _);
                _lastFailure = null;
            }
            catch (Exception exception)
            {
                if (TryReconcileFailedOperation(shortcutId, exception) != PendingOperationResolution.OperationMovedFile)
                {
                    throw;
                }
            }
        }
        catch (Exception exception)
        {
            _lastFailure = exception;
            throw;
        }
        finally
        {
            _stateGate.Release();
            if (stateMayHaveChanged)
            {
                StateChanged?.Invoke();
            }
        }
    }

    public async Task ParkAsync(Guid shortcutId, CancellationToken cancellationToken)
    {
        int removedDuplicates = 0;
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool started = false;
        try
        {
            EnsureManageableShortcut(shortcutId);
            TrackedShortcut originalShortcut = FindShortcut(shortcutId);
            bool isHidden = _fileManager.IsHidden(originalShortcut);
            DesktopGuardState prepared = ShortcutStateTransitions.SetHidden(_state, shortcutId, isHidden);
            DesktopGuardState pending = ShortcutStateTransitions.BeginParking(prepared, shortcutId, Guid.NewGuid());
            SaveWithActivity(
                pending,
                originalShortcut,
                DesktopEventKind.ActionStarted,
                DesktopActivityAction.Park,
                DesktopEventOutcome.Started);
            started = true;

            try
            {
                TrackedShortcut pendingShortcut = FindShortcut(pending, shortcutId);
                await _fileManager.ParkAsync(pendingShortcut, cancellationToken).ConfigureAwait(false);
                byte[]? identityHash = TryReadRecoveryIdentityForParking(pendingShortcut)?.IdentityHash;
                DesktopGuardState completed = ShortcutStateTransitions.CompleteParking(
                    _state,
                    shortcutId,
                    identityHash);
                SaveWithActivity(
                    completed,
                    FindShortcut(completed, shortcutId),
                    DesktopEventKind.ActionSucceeded,
                    DesktopActivityAction.Park,
                    DesktopEventOutcome.Succeeded);
                _unresolvedOperationIds.TryRemove(shortcutId, out _);
                _lastFailure = null;
            }
            catch (Exception exception)
            {
                if (TryReconcileFailedOperation(shortcutId, exception) != PendingOperationResolution.OperationMovedFile)
                {
                    throw;
                }
            }

            removedDuplicates = RemoveRecoveryDuplicates();
        }
        catch (Exception exception)
        {
            if (!started && exception is not OperationCanceledException)
            {
                TrySavePreflightFailure(shortcutId, DesktopActivityAction.Park, exception);
            }

            _lastFailure = exception;
            throw;
        }
        finally
        {
            _stateGate.Release();
        }

        StateChanged?.Invoke();
        if (removedDuplicates > 0)
        {
            _notifications.ShowRecoveryDuplicatesRemoved(removedDuplicates);
        }
    }

    public async Task RestoreAsync(Guid shortcutId, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool started = false;
        try
        {
            EnsureManageableShortcut(shortcutId);
            TrackedShortcut shortcutToRestore = FindShortcut(_state, shortcutId);
            string targetName = _fileManager.GetRestoreTargetName(shortcutToRestore);
            DesktopGuardState pending = ShortcutStateTransitions.BeginRestore(_state, shortcutId, targetName);
            SaveWithActivity(
                pending,
                shortcutToRestore,
                DesktopEventKind.ActionStarted,
                DesktopActivityAction.Restore,
                DesktopEventOutcome.Started);
            started = true;

            try
            {
                await _fileManager.RestoreAsync(FindShortcut(pending, shortcutId), cancellationToken)
                    .ConfigureAwait(false);
                DesktopGuardState completed = ShortcutStateTransitions.CompleteRestore(_state, shortcutId);
                SaveWithActivity(
                    completed,
                    FindShortcut(completed, shortcutId),
                    DesktopEventKind.ActionSucceeded,
                    DesktopActivityAction.Restore,
                    DesktopEventOutcome.Succeeded);
                _unresolvedOperationIds.TryRemove(shortcutId, out _);
                _lastFailure = null;
            }
            catch (ShortcutFileOperationException exception)
                when (exception.Failure == ShortcutFileOperationFailure.DestinationConflict)
            {
                CancelDesktopOperationAfterDestinationConflict(shortcutId, exception);
                throw;
            }
            catch (Exception exception)
            {
                if (TryReconcileFailedOperation(shortcutId, exception) != PendingOperationResolution.OperationMovedFile)
                {
                    throw;
                }
            }
        }
        catch (Exception exception)
        {
            if (!started && exception is not OperationCanceledException)
            {
                TrySavePreflightFailure(shortcutId, DesktopActivityAction.Restore, exception);
            }

            _lastFailure = exception;
            throw;
        }
        finally
        {
            _stateGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task MoveAsync(
        Guid shortcutId,
        DesktopRootKind destinationRootKind,
        CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool started = false;
        try
        {
            EnsureManageableShortcut(shortcutId);
            if (!Enum.IsDefined(destinationRootKind)
                || destinationRootKind == FindShortcut(shortcutId).RootKind)
            {
                throw new ShortcutFileOperationException(ShortcutFileOperationFailure.InvalidPath);
            }

            DesktopRootCheckpoint? targetRoot = _state.Roots.FirstOrDefault(root =>
                root.RootKind == destinationRootKind
                    && IsRootCurrentAndComplete(destinationRootKind, root.RootPath));
            if (targetRoot is null)
            {
                throw new ShortcutFileOperationException(ShortcutFileOperationFailure.InvalidPath);
            }

            TrackedShortcut shortcutToMove = FindShortcut(shortcutId);
            string targetName = _fileManager.GetMoveTargetName(
                shortcutToMove,
                destinationRootKind,
                targetRoot.RootPath);
            DesktopGuardState pending = ShortcutStateTransitions.BeginMove(
                _state,
                shortcutId,
                destinationRootKind,
                targetRoot.RootPath,
                targetName);
            DesktopActivityAction moveAction = destinationRootKind == DesktopRootKind.Public
                ? DesktopActivityAction.MoveToPublicDesktop
                : DesktopActivityAction.MoveToUserDesktop;
            SaveWithActivity(
                pending,
                shortcutToMove,
                DesktopEventKind.ActionStarted,
                moveAction,
                DesktopEventOutcome.Started);
            started = true;

            try
            {
                await _fileManager.MoveBetweenDesktopsAsync(FindShortcut(pending, shortcutId), cancellationToken)
                    .ConfigureAwait(false);
                DesktopGuardState completed = ShortcutStateTransitions.CompleteMove(_state, shortcutId);
                SaveWithActivity(
                    completed,
                    FindShortcut(completed, shortcutId),
                    DesktopEventKind.ActionSucceeded,
                    moveAction,
                    DesktopEventOutcome.Succeeded);
                _unresolvedOperationIds.TryRemove(shortcutId, out _);
                _lastFailure = null;
            }
            catch (ShortcutFileOperationException exception)
                when (exception.Failure == ShortcutFileOperationFailure.DestinationConflict)
            {
                CancelDesktopOperationAfterDestinationConflict(shortcutId, exception);
                throw;
            }
            catch (Exception exception)
            {
                if (TryReconcileFailedOperation(shortcutId, exception) != PendingOperationResolution.OperationMovedFile)
                {
                    throw;
                }
            }
        }
        catch (Exception exception)
        {
            if (!started && exception is not OperationCanceledException && Enum.IsDefined(destinationRootKind))
            {
                TrySavePreflightFailure(shortcutId,
                    destinationRootKind == DesktopRootKind.Public
                        ? DesktopActivityAction.MoveToPublicDesktop : DesktopActivityAction.MoveToUserDesktop,
                    exception);
            }

            _lastFailure = exception;
            throw;
        }
        finally
        {
            _stateGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task RetryPendingOperationAsync(Guid shortcutId, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureManageableShortcut(shortcutId);
            if (!_unresolvedOperationIds.ContainsKey(shortcutId))
            {
                throw new ShortcutFileOperationException(ShortcutFileOperationFailure.InvalidState);
            }

            TrackedShortcut pendingShortcut = FindShortcut(shortcutId);
            if (pendingShortcut.Operation == ShortcutOperation.RemovingRecoveryDuplicate)
            {
                if (TryReconcileFailedOperation(shortcutId) == PendingOperationResolution.Ambiguous)
                {
                    throw new ShortcutFileOperationException(ShortcutFileOperationFailure.AmbiguousRecovery);
                }

                // A later scan may retry only after reading and validating both copies again.
                return;
            }

            DesktopActivityAction retryAction = GetActivityAction(pendingShortcut);
            SaveWithActivity(
                _state,
                pendingShortcut,
                DesktopEventKind.ActionStarted,
                retryAction,
                DesktopEventOutcome.Started);
            await _fileManager.RetryPendingOperationAsync(
                pendingShortcut,
                cancellationToken,
                contentHash =>
                {
                    DesktopGuardState hashed = ShortcutStateTransitions.RecordCreationHash(
                        _state,
                        shortcutId,
                        contentHash);
                    _state = _stateStore.Save(hashed);
                }).ConfigureAwait(false);
            DesktopGuardState completed = pendingShortcut.Operation switch
            {
                ShortcutOperation.Parking => ShortcutStateTransitions.CompleteParking(_state, shortcutId),
                ShortcutOperation.Restoring => ShortcutStateTransitions.CompleteRestore(_state, shortcutId),
                ShortcutOperation.Moving => ShortcutStateTransitions.CompleteMove(_state, shortcutId),
                ShortcutOperation.Creating => ShortcutStateTransitions.CompleteCreation(_state, shortcutId),
                ShortcutOperation.Renaming => ShortcutStateTransitions.CompleteRename(_state, shortcutId),
                ShortcutOperation.DeletingToRecycleBin or ShortcutOperation.DeletingPermanently =>
                    ShortcutStateTransitions.CompleteDelete(_state, shortcutId),
                _ => throw new ShortcutFileOperationException(ShortcutFileOperationFailure.InvalidState),
            };
            TrackedShortcut completedShortcut = completed.Shortcuts.FirstOrDefault(item => item.Id == shortcutId)
                ?? pendingShortcut;
            SaveWithActivity(
                completed,
                completedShortcut,
                DesktopEventKind.ActionSucceeded,
                retryAction,
                DesktopEventOutcome.Succeeded);
            _unresolvedOperationIds.TryRemove(shortcutId, out _);
            _lastFailure = null;
        }
        catch (ShortcutFileOperationException exception)
            when (exception.Failure == ShortcutFileOperationFailure.DestinationConflict)
        {
            _lastFailure = exception;
            if (!CancelDesktopOperationAfterDestinationConflict(shortcutId, exception))
            {
                _ = TryReconcileFailedOperation(shortcutId, exception);
            }

            throw;
        }
        catch (Exception exception)
        {
            _lastFailure = exception;
            if (exception is not OperationCanceledException)
            {
                _ = TryReconcileFailedOperation(shortcutId, exception);
            }

            throw;
        }
        finally
        {
            _stateGate.Release();
            StateChanged?.Invoke();
        }
    }

    public void EnsureRecoveryDirectory()
    {
        _stateStore.EnsureRecoveryDirectory();
    }

    private void ResolveInterruptedOperations()
    {
        DesktopGuardState working = _state;
        foreach (TrackedShortcut shortcut in working.Shortcuts.Where(
            item => item.Operation is ShortcutOperation.Parking
                or ShortcutOperation.Restoring
                or ShortcutOperation.Moving
                or ShortcutOperation.Creating
                or ShortcutOperation.Renaming
                or ShortcutOperation.DeletingToRecycleBin
                or ShortcutOperation.DeletingPermanently
                or ShortcutOperation.RemovingRecoveryDuplicate).ToArray())
        {
            DesktopActivityAction action = GetActivityAction(shortcut);
            Guid? relatedShortcutId = GetRelatedShortcutId(shortcut.Id);
            PendingOperationResolution resolution;
            try
            {
                resolution = _fileManager.ResolveInterruptedOperation(shortcut);
            }
            catch (Exception exception) when (exception is ShortcutFileOperationException
                or IOException
                or UnauthorizedAccessException
                or System.Security.SecurityException)
            {
                _unresolvedOperationIds.TryAdd(shortcut.Id, 0);
                TryRecordNeedsRecovery(shortcut, action, exception, relatedShortcutId);
                working = _state;
                continue;
            }

            DesktopGuardState? recovered = ApplyOperationResolution(working, shortcut.Id, resolution);

            if (recovered is not null)
            {
                TrackedShortcut eventShortcut = recovered.Shortcuts.FirstOrDefault(item => item.Id == shortcut.Id)
                    ?? shortcut;
                DesktopEventKind kind = resolution == PendingOperationResolution.OperationMovedFile
                    ? DesktopEventKind.ActionSucceeded
                    : DesktopEventKind.ActionFailed;
                DesktopEventOutcome outcome = resolution == PendingOperationResolution.OperationMovedFile
                    ? DesktopEventOutcome.Succeeded
                    : DesktopEventOutcome.Failed;
                SaveWithActivity(
                    recovered,
                    eventShortcut,
                    kind,
                    action,
                    outcome,
                    DesktopEventReason.OperationInterrupted,
                    relatedShortcutId: relatedShortcutId);
                working = _state;
            }
            else
            {
                _unresolvedOperationIds.TryAdd(shortcut.Id, 0);
                TryRecordNeedsRecovery(
                    shortcut,
                    action,
                    new ShortcutFileOperationException(ShortcutFileOperationFailure.AmbiguousRecovery),
                    relatedShortcutId);
                working = _state;
            }
        }

        _state = working;
    }

    private int RemoveRecoveryDuplicates()
    {
        // Use saved identities only to select candidates. Removal requires fresh identities and locked byte checks.
        RecoveryShortcutSnapshot[] saved = _state.Shortcuts
            .Where(shortcut => shortcut.ShortcutIdentityHash is { Length: 32 })
            .Select(shortcut => new RecoveryShortcutSnapshot(shortcut.Id, shortcut.ShortcutIdentityHash!, DateTimeOffset.MinValue))
            .ToArray();
        HashSet<Guid> candidateIds = RecoveryDuplicatePolicy.FindDuplicates(_state.Shortcuts, saved)
            .SelectMany(pair => new[] { pair.DuplicateId, pair.KeeperId }).ToHashSet();
        TrackedShortcut[] candidates = _state.Shortcuts
            .Where(shortcut => candidateIds.Contains(shortcut.Id))
            .ToArray();
        int firstCandidateIndex = _nextRecoveryDuplicateCandidateId is Guid nextId
            ? Array.FindIndex(candidates, shortcut => shortcut.Id == nextId)
            : -1;
        if (firstCandidateIndex < 0)
        {
            firstCandidateIndex = 0;
        }

        Dictionary<Guid, ShortcutIdentityReadResult> identities = [];
        List<RecoveryShortcutSnapshot> snapshots = [];
        int failures = 0;
        int candidateCount = Math.Min(candidates.Length, (int)(MaximumIdentityBackfillBytes / (1024 * 1024)));
        for (int offset = 0; offset < candidateCount; offset++)
        {
            TrackedShortcut shortcut = candidates[(firstCandidateIndex + offset) % candidates.Length];
            ShortcutIdentityReadResult? identity;
            try
            {
                identity = _fileManager.TryReadParkedIdentity(shortcut);
            }
            catch (Exception exception) when (IsExpectedIdentityReadException(exception))
            {
                identity = null;
            }

            if (identity is null || !identity.IdentityHash.AsSpan().SequenceEqual(shortcut.ShortcutIdentityHash))
            {
                failures++;
                continue;
            }

            identities.Add(shortcut.Id, identity);
            snapshots.Add(new RecoveryShortcutSnapshot(shortcut.Id, identity.IdentityHash, identity.LastWriteUtc));
        }

        _nextRecoveryDuplicateCandidateId = candidates.Length == 0
            ? null
            : candidates[(firstCandidateIndex + candidateCount) % candidates.Length].Id;

        int removed = 0;
        foreach ((Guid duplicateId, Guid keeperId) in RecoveryDuplicatePolicy.FindDuplicates(_state.Shortcuts, snapshots))
        {
            TrackedShortcut duplicate = FindShortcut(_state, duplicateId);
            DesktopGuardState pending = ShortcutStateTransitions.BeginRecoveryDuplicateRemoval(_state, duplicateId, keeperId);
            SaveWithActivity(
                pending,
                duplicate,
                DesktopEventKind.ActionStarted,
                DesktopActivityAction.RemoveRecoveryDuplicate,
                DesktopEventOutcome.Started,
                relatedShortcutId: keeperId);
            try
            {
                _fileManager.RemoveRecoveryDuplicate(FindShortcut(duplicateId), identities[duplicateId],
                    FindShortcut(keeperId), identities[keeperId]);
                DesktopGuardState completed = ShortcutStateTransitions.CompleteDelete(_state, duplicateId);
                SaveWithActivity(
                    completed,
                    duplicate,
                    DesktopEventKind.ActionSucceeded,
                    DesktopActivityAction.RemoveRecoveryDuplicate,
                    DesktopEventOutcome.Succeeded,
                    relatedShortcutId: keeperId);
                _unresolvedOperationIds.TryRemove(duplicateId, out _);
                removed++;
            }
            catch (Exception exception) when (IsExpectedIdentityReadException(exception))
            {
                if (TryReconcileFailedOperation(duplicateId, exception) == PendingOperationResolution.OperationMovedFile)
                {
                    removed++;
                }
                else
                {
                    failures++;
                }
            }
        }

        RecoveryDuplicateRemovalFailureCount = failures;
        return removed;
    }

    private void BackfillParkedShortcutIdentities()
    {
        DesktopGuardState updated = _state;
        long totalReadBytes = 0;
        foreach (TrackedShortcut shortcut in _state.Shortcuts.Where(shortcut =>
                     shortcut.Status == ShortcutStatus.Parked && shortcut.ShortcutIdentityHash is null))
        {
            if (!ReserveIdentityReadBudget(shortcut.Name, MaximumIdentityBackfillBytes, ref totalReadBytes))
            {
                continue;
            }

            ShortcutIdentityReadResult? identity;
            int chargedBytes = ShortcutFileManager.GetIdentityReservation(shortcut.Name);
            try
            {
                identity = _fileManager.TryReadParkedIdentity(shortcut, out chargedBytes);
            }
            catch (Exception exception) when (IsExpectedIdentityReadException(exception))
            {
                continue;
            }
            finally
            {
                totalReadBytes -= ShortcutFileManager.GetIdentityReservation(shortcut.Name) - chargedBytes;
            }

            if (identity is null)
            {
                continue;
            }

            updated = ShortcutStateTransitions.SetShortcutIdentityHash(
                updated,
                shortcut.Id,
                identity.IdentityHash);
        }

        if (!ReferenceEquals(updated, _state))
        {
            _state = _stateStore.Save(updated);
        }
    }

    private (DesktopInventorySnapshot Inventory, Dictionary<string, ShortcutIdentityReadResult> Identities)
        EnrichSnapshotWithShortcutIdentities(DesktopInventorySnapshot inventory)
    {
        StringComparer pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        Dictionary<string, ShortcutIdentityReadResult> identities = new(pathComparer);
        List<DesktopRootSnapshot> enrichedRoots = [];
        long totalReadBytes = 0;

        foreach (DesktopRootSnapshot root in inventory.Roots)
        {
            DesktopRootCheckpoint? checkpoint = _state.Roots.FirstOrDefault(item => item.RootKind == root.RootKind);
            bool sameRoot = checkpoint is { IsBaselined: true }
                && PathsEqual(checkpoint.RootPath, root.RootPath);
            bool hasParkedRules = sameRoot && _state.Shortcuts.Any(shortcut =>
                shortcut.Status == ShortcutStatus.Parked
                    && shortcut.RootKind == root.RootKind
                    && PathsEqual(shortcut.RootPath, root.RootPath)
                    && shortcut.ShortcutIdentityHash is { Length: 32 });
            if (!root.IsComplete || !hasParkedRules)
            {
                enrichedRoots.Add(root);
                continue;
            }

            HashSet<string> knownPaths = checkpoint!.KnownPaths.ToHashSet(pathComparer);
            HashSet<string> scheduledPaths = _state.Shortcuts
                .Where(shortcut => (shortcut.Status == ShortcutStatus.ScheduledForAutoParking
                        || shortcut.Status == ShortcutStatus.Pending && !shortcut.AutoParkingEvaluated)
                    && shortcut.RootKind == root.RootKind
                    && PathsEqual(shortcut.RootPath, root.RootPath))
                .Select(shortcut => shortcut.OriginalPath)
                .ToHashSet(pathComparer);
            List<DesktopInventoryEntry> entries = [];
            foreach (DesktopInventoryEntry entry in root.Entries)
            {
                if (entry.Kind != DesktopEntryKind.Shortcut
                    || knownPaths.Contains(entry.Path) && !scheduledPaths.Contains(entry.Path)
                    || !ReserveIdentityReadBudget(entry.Name, MaximumIdentityReadBytesPerScan, ref totalReadBytes))
                {
                    entries.Add(entry);
                    continue;
                }

                ShortcutIdentityReadResult? identity;
                int chargedBytes = ShortcutFileManager.GetIdentityReservation(entry.Name);
                try
                {
                    identity = _fileManager.TryReadDesktopIdentity(entry, out chargedBytes);
                }
                catch (Exception exception) when (IsExpectedIdentityReadException(exception))
                {
                    identity = null;
                }
                finally
                {
                    totalReadBytes -= ShortcutFileManager.GetIdentityReservation(entry.Name) - chargedBytes;
                }

                if (identity is null)
                {
                    entries.Add(entry);
                    continue;
                }

                identities[entry.Path] = identity;
                entries.Add(entry with { ShortcutIdentityHash = identity.IdentityHash, SourceContentHash = identity.SourceContentHash });
            }

            enrichedRoots.Add(root with { Entries = entries });
        }

        return (new DesktopInventorySnapshot(enrichedRoots), identities);
    }

    internal static bool ReserveIdentityReadBudget(string name, long maximumBytes, ref long reservedBytes)
    {
        // Reserve the entire per-file limit and the final EOF probe even if parsing fails.
        long reservation = ShortcutFileManager.GetIdentityReservation(name);
        if (reservedBytes > maximumBytes - reservation)
        {
            return false;
        }

        reservedBytes += reservation;
        return true;
    }

    private async Task<List<(TrackedShortcut Shortcut, DesktopEventReason Reason)>> AutoParkDueShortcutsAsync(
        IReadOnlyDictionary<string, ShortcutIdentityReadResult> identities,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        List<(TrackedShortcut Shortcut, DesktopEventReason Reason)> failedShortcuts = [];
        DateTimeOffset dueBefore = nowUtc - TimeSpan.FromMinutes(_state.AutoParkDelayMinutes);
        foreach (TrackedShortcut scheduled in _state.Shortcuts
                     .Where(shortcut => shortcut.Status == ShortcutStatus.ScheduledForAutoParking
                         && shortcut.AutoParkingSinceUtc is DateTimeOffset sinceUtc
                         && sinceUtc <= dueBefore)
                     .ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (scheduled.AutoParkingSinceUtc is null)
            {
                RecordAutoParkingDeferred(scheduled, DesktopEventReason.OperationInterrupted);
                continue;
            }

            DesktopRootSnapshot? root = _inventory.Roots.FirstOrDefault(item =>
                item.RootKind == scheduled.RootKind && PathsEqual(item.RootPath, scheduled.RootPath));
            if (root is null || !root.IsComplete)
            {
                RecordAutoParkingDeferred(scheduled, DesktopEventReason.RootIncomplete);
                continue;
            }

            if (!identities.TryGetValue(scheduled.OriginalPath, out ShortcutIdentityReadResult? identity)
                || scheduled.ShortcutIdentityHash is not { Length: 32 } expectedIdentity
                || !expectedIdentity.AsSpan().SequenceEqual(identity.IdentityHash))
            {
                RecordAutoParkingDeferred(scheduled,
                    identity is null ? DesktopEventReason.IdentityUnavailable : DesktopEventReason.SourceChanged);
                continue;
            }

            if (!HasMatchingParkedRule(_state, scheduled))
            {
                RecordAutoParkingDeferred(scheduled, DesktopEventReason.MatchingParkedRuleUnavailable);
                continue;
            }

            if (!root.Entries.Any(entry => PathsEqual(entry.Path, scheduled.OriginalPath)))
            {
                RecordAutoParkingDeferred(scheduled, DesktopEventReason.SourceMissing);
                continue;
            }

            Guid? matchedParkedShortcutId = FindMatchingParkedRuleId(_state, scheduled);
            DesktopGuardState pending = ShortcutStateTransitions.BeginAutomaticParking(
                _state,
                scheduled.Id,
                Guid.NewGuid());
            SaveWithActivity(
                pending,
                scheduled,
                DesktopEventKind.ActionStarted,
                DesktopActivityAction.AutoPark,
                DesktopEventOutcome.Started,
                relatedShortcutId: matchedParkedShortcutId);

            try
            {
                TrackedShortcut pendingShortcut = FindShortcut(pending, scheduled.Id);
                await _fileManager.ParkAutomaticallyAsync(
                    pendingShortcut,
                    identity.SourceContentHash,
                    cancellationToken).ConfigureAwait(false);
                byte[]? recoveryIdentityHash = TryReadRecoveryIdentityForParking(pendingShortcut)?.IdentityHash;
                DesktopGuardState completed = ShortcutStateTransitions.CompleteParking(
                    _state,
                    scheduled.Id,
                    recoveryIdentityHash);
                SaveWithActivity(
                    completed,
                    FindShortcut(completed, scheduled.Id),
                    DesktopEventKind.ActionSucceeded,
                    DesktopActivityAction.AutoPark,
                    DesktopEventOutcome.Succeeded,
                    relatedShortcutId: matchedParkedShortcutId);
                _unresolvedOperationIds.TryRemove(scheduled.Id, out _);
            }
            catch (Exception exception)
            {
                PendingOperationResolution resolution = TryReconcileFailedOperation(scheduled.Id, exception);
                if (resolution == PendingOperationResolution.OperationDidNotMoveFile)
                {
                    TrackedShortcut pendingShortcut = FindShortcut(scheduled.Id);
                    if (pendingShortcut.Status == ShortcutStatus.Pending
                        && pendingShortcut.Operation == ShortcutOperation.None)
                    {
                        failedShortcuts.Add((pendingShortcut, GetActivityReason(exception)));
                    }
                }

                if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
            }
        }

        return failedShortcuts;
    }

    private ShortcutIdentityReadResult? TryReadRecoveryIdentityForParking(TrackedShortcut shortcut)
    {
        try
        {
            return _fileManager.TryReadRecoveryIdentityForParking(shortcut);
        }
        catch (Exception exception) when (IsExpectedIdentityReadException(exception))
        {
            return null;
        }
    }

    private static bool HasMatchingParkedRule(DesktopGuardState state, TrackedShortcut scheduled)
    {
        return FindMatchingParkedRuleId(state, scheduled) is not null;
    }

    private static Guid? FindMatchingParkedRuleId(DesktopGuardState state, TrackedShortcut scheduled)
    {
        return state.Shortcuts.FirstOrDefault(rule => rule.Status == ShortcutStatus.Parked
            && rule.Operation == ShortcutOperation.None
            && rule.RootKind == scheduled.RootKind
            && PathsEqual(rule.RootPath, scheduled.RootPath)
            && rule.ShortcutIdentityHash is { Length: 32 } ruleHash
            && scheduled.ShortcutIdentityHash is { Length: 32 } scheduledHash
            && ruleHash.AsSpan().SequenceEqual(scheduledHash))?.Id;
    }

    private void RecordAutoParkingDeferred(TrackedShortcut scheduled, DesktopEventReason reason)
    {
        DesktopEvent? lastForShortcut = _state.Events.LastOrDefault(item => item.ShortcutId == scheduled.Id);
        if (lastForShortcut is { Kind: DesktopEventKind.AutoParkingDeferred } lastDeferred
            && lastDeferred.Reason == reason)
        {
            return;
        }

        TrackedShortcut current = FindShortcut(_state, scheduled.Id);
        SaveWithActivity(
            _state,
            current,
            DesktopEventKind.AutoParkingDeferred,
            DesktopActivityAction.AutoPark,
            DesktopEventOutcome.Deferred,
            reason,
            relatedShortcutId: FindMatchingParkedRuleId(_state, current));
    }

    private static bool IsExpectedIdentityReadException(Exception exception)
    {
        return exception is ShortcutFileOperationException
            or StateStoreException
            or IOException
            or UnauthorizedAccessException
            or System.Security.SecurityException
            or System.Runtime.InteropServices.COMException;
    }

    private async Task ShowNewItemNotificationsAsync(
        InventoryReconciliation reconciliation,
        IReadOnlyList<(TrackedShortcut Shortcut, DesktopEventReason Reason)> autoParkingFailures,
        int removedDuplicates,
        CancellationToken cancellationToken)
    {
        // Windows may suppress notifications. The pending list and Public Desktop list remain authoritative.
        int shown = 0;
        foreach (var failure in autoParkingFailures
                     .Where(item => item.Reason == DesktopEventReason.AccessDenied))
        {
            if (shown++ >= MaximumNotificationsPerScan)
            {
                return;
            }

            TrackedShortcut shortcut = failure.Shortcut;
            await RecordNotificationRequestedAsync(shortcut, cancellationToken).ConfigureAwait(false);
            _notifications.ShowAutoParkingAccessDenied(shortcut, shortcut.Name);
        }

        if (removedDuplicates > 0)
        {
            _notifications.ShowRecoveryDuplicatesRemoved(removedDuplicates);
            shown++;
        }
        foreach (TrackedShortcut shortcut in reconciliation.NewUserShortcuts)
        {
            if (shown++ >= MaximumNotificationsPerScan)
            {
                return;
            }

            await RecordNotificationRequestedAsync(shortcut, cancellationToken).ConfigureAwait(false);
            _notifications.ShowNewShortcut(shortcut, shortcut.Name, isPublic: false);
        }

        foreach (TrackedShortcut shortcut in reconciliation.NewPublicShortcuts)
        {
            if (shown++ >= MaximumNotificationsPerScan)
            {
                return;
            }

            await RecordNotificationRequestedAsync(shortcut, cancellationToken).ConfigureAwait(false);
            _notifications.ShowNewShortcut(shortcut, shortcut.Name, isPublic: true);
        }

        foreach (var failure in autoParkingFailures
                     .Where(item => item.Reason != DesktopEventReason.AccessDenied))
        {
            if (shown++ >= MaximumNotificationsPerScan)
            {
                return;
            }

            TrackedShortcut shortcut = failure.Shortcut;
            await RecordNotificationRequestedAsync(shortcut, cancellationToken).ConfigureAwait(false);
            _notifications.ShowNewShortcut(
                shortcut,
                shortcut.Name,
                isPublic: shortcut.RootKind == DesktopRootKind.Public);
        }
    }

    private async Task RecordNotificationRequestedAsync(
        TrackedShortcut shortcut,
        CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TrackedShortcut current = _state.Shortcuts.FirstOrDefault(item => item.Id == shortcut.Id) ?? shortcut;
            try
            {
                SaveWithActivity(
                    _state,
                    current,
                    DesktopEventKind.NotificationRequested,
                    action: null,
                    outcome: DesktopEventOutcome.None);
            }
            catch (Exception exception)
            {
                _lastFailure = exception;
            }
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private PendingOperationResolution TryReconcileFailedOperation(Guid shortcutId, Exception? failure = null)
    {
        TrackedShortcut? operationShortcut = null;
        DesktopActivityAction action = DesktopActivityAction.Park;
        try
        {
            operationShortcut = FindShortcut(shortcutId);
            action = GetActivityAction(operationShortcut);
            Guid? relatedShortcutId = GetRelatedShortcutId(operationShortcut.Id);
            PendingOperationResolution resolution = _fileManager.ResolveInterruptedOperation(operationShortcut);
            DesktopGuardState? reconciled = ApplyOperationResolution(_state, shortcutId, resolution);
            if (reconciled is null)
            {
                _unresolvedOperationIds.TryAdd(shortcutId, 0);
                TryRecordNeedsRecovery(operationShortcut, action, failure, relatedShortcutId);
                return PendingOperationResolution.Ambiguous;
            }

            TrackedShortcut eventShortcut = reconciled.Shortcuts.FirstOrDefault(item => item.Id == shortcutId)
                ?? operationShortcut;
            DesktopEventKind eventKind = resolution == PendingOperationResolution.OperationMovedFile
                ? DesktopEventKind.ActionSucceeded
                : DesktopEventKind.ActionFailed;
            DesktopEventOutcome outcome = resolution == PendingOperationResolution.OperationMovedFile
                ? DesktopEventOutcome.Succeeded
                : DesktopEventOutcome.Failed;
            DesktopEventReason reason = resolution == PendingOperationResolution.OperationMovedFile
                ? DesktopEventReason.None
                : failure is null ? DesktopEventReason.OperationInterrupted : GetActivityReason(failure);
            SaveWithActivity(
                reconciled,
                eventShortcut,
                eventKind,
                action,
                outcome,
                reason,
                failure,
                relatedShortcutId);
            _unresolvedOperationIds.TryRemove(shortcutId, out _);
            _lastFailure = null;
            return resolution;
        }
        catch (Exception resolutionFailure)
        {
            // Keep the durable operation intent if its file state or new state cannot be saved safely.
            _unresolvedOperationIds.TryAdd(shortcutId, 0);
            if (operationShortcut is not null)
            {
                TryRecordNeedsRecovery(operationShortcut, action,
                    failure ?? resolutionFailure,
                    GetRelatedShortcutId(operationShortcut.Id));
            }

            return PendingOperationResolution.Ambiguous;
        }
    }

    private void TryRecordNeedsRecovery(
        TrackedShortcut shortcut,
        DesktopActivityAction action,
        Exception? failure,
        Guid? relatedShortcutId = null)
    {
        try
        {
            SaveWithActivity(
                _state,
                shortcut,
                DesktopEventKind.NeedsRecovery,
                action,
                DesktopEventOutcome.Unresolved,
                failure is null ? DesktopEventReason.OperationInterrupted : GetActivityReason(failure),
                failure,
                relatedShortcutId);
        }
        catch (Exception)
        {
            // The durable operation intent remains authoritative if history cannot be saved.
        }
    }

    private void SaveWithActivity(
        DesktopGuardState state,
        TrackedShortcut shortcut,
        DesktopEventKind kind,
        DesktopActivityAction? action,
        DesktopEventOutcome outcome,
        DesktopEventReason reason = DesktopEventReason.None,
        Exception? failure = null,
        Guid? relatedShortcutId = null)
    {
        TrackedShortcut? currentShortcut = state.Shortcuts.FirstOrDefault(item => item.Id == shortcut.Id);
        ShortcutStatus? status = currentShortcut?.Status;
        if (status is null && kind != DesktopEventKind.ActionSucceeded)
        {
            status = shortcut.Status;
        }

        DesktopEvent activity = new(
            shortcut.Name,
            shortcut.OriginalPath,
            DateTimeOffset.UtcNow,
            kind,
            outcome,
            reason,
            action,
            GetActivityOperation(state, shortcut.Id, kind, action),
            status,
            shortcut.RootKind,
            shortcut.Id,
            relatedShortcutId,
            GetSystemErrorCode(failure));
        DesktopGuardState updated = DesktopActivityHistory.Append(state, activity);
        _state = _stateStore.Save(updated);
    }

    private static ShortcutOperation? GetActivityOperation(
        DesktopGuardState state,
        Guid shortcutId,
        DesktopEventKind kind,
        DesktopActivityAction? action)
    {
        ShortcutOperation? currentOperation = state.Shortcuts.FirstOrDefault(item => item.Id == shortcutId)?.Operation;
        if (currentOperation is ShortcutOperation operation && operation != ShortcutOperation.None)
        {
            return operation;
        }

        if (kind is not (DesktopEventKind.ActionSucceeded or DesktopEventKind.ActionFailed or DesktopEventKind.NeedsRecovery)
            || action is null)
        {
            return null;
        }

        return state.Events.LastOrDefault(item => item.ShortcutId == shortcutId
            && item.Kind == DesktopEventKind.ActionStarted
            && item.Action == action)?.Operation;
    }

    private Guid? GetRelatedShortcutId(Guid shortcutId)
    {
        return _state.Events.LastOrDefault(item => item.ShortcutId == shortcutId
            && item.RelatedShortcutId is not null)?.RelatedShortcutId;
    }

    private static DesktopEventReason GetActivityReason(Exception exception)
    {
        if (exception is ShortcutFileOperationException fileException)
        {
            return fileException.Failure switch
            {
                ShortcutFileOperationFailure.SourceChanged => DesktopEventReason.SourceChanged,
                ShortcutFileOperationFailure.SourceMissing => DesktopEventReason.SourceMissing,
                ShortcutFileOperationFailure.FileNotStable => DesktopEventReason.FileNotStable,
                ShortcutFileOperationFailure.AccessDenied => DesktopEventReason.AccessDenied,
                ShortcutFileOperationFailure.FileLocked => DesktopEventReason.FileLocked,
                ShortcutFileOperationFailure.InvalidState => DesktopEventReason.InvalidState,
                ShortcutFileOperationFailure.InvalidPath => DesktopEventReason.InvalidPath,
                ShortcutFileOperationFailure.DestinationConflict => DesktopEventReason.DestinationConflict,
                ShortcutFileOperationFailure.RecoveryUnavailable => DesktopEventReason.RecoveryUnavailable,
                ShortcutFileOperationFailure.AmbiguousRecovery => DesktopEventReason.AmbiguousRecovery,
                ShortcutFileOperationFailure.IoFailure => DesktopEventReason.IoFailure,
                _ => DesktopEventReason.Other,
            };
        }

        return exception switch
        {
            UnauthorizedAccessException or System.Security.SecurityException => DesktopEventReason.AccessDenied,
            IOException => DesktopEventReason.IoFailure,
            _ => DesktopEventReason.Other,
        };
    }

    private static int? GetSystemErrorCode(Exception? exception)
    {
        if (exception is ShortcutFileOperationException fileException)
        {
            exception = fileException.InnerException;
        }

        while (exception?.InnerException is not null)
        {
            exception = exception.InnerException;
        }

        if (exception is System.ComponentModel.Win32Exception win32Exception)
        {
            return win32Exception.NativeErrorCode == 0 ? null : win32Exception.NativeErrorCode;
        }

        if (exception is IOException or System.Runtime.InteropServices.COMException)
        {
            return exception.HResult == 0 ? null : exception.HResult;
        }

        return null;
    }

    private DesktopActivityAction GetActivityAction(TrackedShortcut shortcut)
    {
        DesktopEvent? lastStarted = _state.Events.LastOrDefault(item =>
            item.ShortcutId == shortcut.Id
                && item.Kind == DesktopEventKind.ActionStarted
                && item.Action is not null);
        if (lastStarted?.Action is DesktopActivityAction action)
        {
            return action;
        }

        return shortcut.Operation switch
        {
            ShortcutOperation.Parking => DesktopActivityAction.Park,
            ShortcutOperation.Restoring => DesktopActivityAction.Restore,
            ShortcutOperation.Moving when shortcut.TargetRootKind == DesktopRootKind.Public =>
                DesktopActivityAction.MoveToPublicDesktop,
            ShortcutOperation.Moving => DesktopActivityAction.MoveToUserDesktop,
            ShortcutOperation.Creating => DesktopActivityAction.CreateDesktopShortcut,
            ShortcutOperation.Renaming => DesktopActivityAction.Rename,
            ShortcutOperation.DeletingToRecycleBin or ShortcutOperation.DeletingPermanently =>
                DesktopActivityAction.Delete,
            ShortcutOperation.RemovingRecoveryDuplicate => DesktopActivityAction.RemoveRecoveryDuplicate,
            _ => DesktopActivityAction.Park,
        };
    }

    private void TrySavePreflightFailure(Guid shortcutId, DesktopActivityAction action, Exception failure)
    {
        TrackedShortcut? shortcut = _state.Shortcuts.FirstOrDefault(item => item.Id == shortcutId);
        if (shortcut is not null)
        {
            TrySaveActivityFailure(_state, shortcut, action, failure);
        }
    }

    private void TrySaveActivityFailure(
        DesktopGuardState state,
        TrackedShortcut shortcut,
        DesktopActivityAction action,
        Exception failure)
    {
        try
        {
            SaveWithActivity(
                state,
                shortcut,
                DesktopEventKind.ActionFailed,
                action,
                DesktopEventOutcome.Failed,
                GetActivityReason(failure),
                failure);
        }
        catch (Exception)
        {
            // Keep the original file-operation failure visible if the history write also fails.
        }
    }

    private bool CancelDesktopOperationAfterDestinationConflict(Guid shortcutId, Exception failure)
    {
        TrackedShortcut shortcut = FindShortcut(_state, shortcutId);
        DesktopActivityAction action = GetActivityAction(shortcut);
        DesktopGuardState? canceled = shortcut.Operation switch
        {
            ShortcutOperation.Restoring => ShortcutStateTransitions.CancelRestore(_state, shortcutId),
            ShortcutOperation.Moving => ShortcutStateTransitions.CancelMove(_state, shortcutId),
            _ => null,
        };
        if (canceled is null)
        {
            return false;
        }

        try
        {
            SaveWithActivity(
                canceled,
                shortcut,
                DesktopEventKind.ActionFailed,
                action,
                DesktopEventOutcome.Failed,
                GetActivityReason(failure),
                failure);
        }
        catch
        {
            _unresolvedOperationIds.TryAdd(shortcutId, 0);
            throw;
        }

        _unresolvedOperationIds.TryRemove(shortcutId, out _);
        return true;
    }

    private static DesktopGuardState? ApplyOperationResolution(
        DesktopGuardState state,
        Guid shortcutId,
        PendingOperationResolution resolution)
    {
        TrackedShortcut shortcut = FindShortcut(state, shortcutId);
        return shortcut.Operation switch
        {
            ShortcutOperation.Parking when resolution == PendingOperationResolution.OperationDidNotMoveFile =>
                ShortcutStateTransitions.CancelParking(state, shortcutId),
            ShortcutOperation.Parking when resolution == PendingOperationResolution.OperationMovedFile =>
                ShortcutStateTransitions.CompleteParking(state, shortcutId),
            ShortcutOperation.Restoring when resolution == PendingOperationResolution.OperationDidNotMoveFile =>
                ShortcutStateTransitions.CancelRestore(state, shortcutId),
            ShortcutOperation.Restoring when resolution == PendingOperationResolution.OperationMovedFile =>
                ShortcutStateTransitions.CompleteRestore(state, shortcutId),
            ShortcutOperation.Moving when resolution == PendingOperationResolution.OperationDidNotMoveFile =>
                ShortcutStateTransitions.CancelMove(state, shortcutId),
            ShortcutOperation.Moving when resolution == PendingOperationResolution.OperationMovedFile =>
                ShortcutStateTransitions.CompleteMove(state, shortcutId),
            ShortcutOperation.Creating when resolution == PendingOperationResolution.OperationDidNotMoveFile =>
                ShortcutStateTransitions.CancelCreation(state, shortcutId),
            ShortcutOperation.Creating when resolution == PendingOperationResolution.OperationMovedFile =>
                ShortcutStateTransitions.CompleteCreation(state, shortcutId),
            ShortcutOperation.Renaming when resolution == PendingOperationResolution.OperationDidNotMoveFile =>
                ShortcutStateTransitions.CancelRename(state, shortcutId),
            ShortcutOperation.Renaming when resolution == PendingOperationResolution.OperationMovedFile =>
                ShortcutStateTransitions.CompleteRename(state, shortcutId),
            ShortcutOperation.DeletingToRecycleBin or ShortcutOperation.DeletingPermanently or ShortcutOperation.RemovingRecoveryDuplicate
                when resolution == PendingOperationResolution.OperationDidNotMoveFile =>
                ShortcutStateTransitions.CancelDelete(state, shortcutId),
            ShortcutOperation.DeletingToRecycleBin or ShortcutOperation.DeletingPermanently or ShortcutOperation.RemovingRecoveryDuplicate
                when resolution == PendingOperationResolution.OperationMovedFile =>
                ShortcutStateTransitions.CompleteDelete(state, shortcutId),
            _ => null,
        };
    }

    private TrackedShortcut FindShortcut(Guid shortcutId)
    {
        return FindShortcut(_state, shortcutId);
    }

    private void EnsureManageableShortcut(Guid shortcutId)
    {
        if (!IsManageableShortcut(shortcutId))
        {
            throw new ShortcutFileOperationException(ShortcutFileOperationFailure.InvalidPath);
        }

        _ = FindShortcut(shortcutId);
    }

    private bool IsRootCurrentAndComplete(DesktopRootKind kind, string path)
    {
        DesktopRootSnapshot? currentRoot = _inventory.Roots.FirstOrDefault(root => root.RootKind == kind);
        DesktopRootCheckpoint? checkpoint = _state.Roots.FirstOrDefault(root => root.RootKind == kind);
        return currentRoot is not null
            && currentRoot.IsComplete
            && checkpoint is not null
            && PathsEqual(currentRoot.RootPath, path)
            && PathsEqual(checkpoint.RootPath, path);
    }

    private static TrackedShortcut FindShortcut(DesktopGuardState state, Guid shortcutId)
    {
        return state.Shortcuts.FirstOrDefault(shortcut => shortcut.Id == shortcutId)
            ?? throw new KeyNotFoundException("The shortcut is no longer in the current inventory.");
    }

    private static bool IsExpectedStartupException(Exception exception)
    {
        return exception is IOException
            or UnauthorizedAccessException
            or System.Security.SecurityException
            or InvalidOperationException
            or System.ComponentModel.Win32Exception;
    }

    private static bool PathsEqual(string left, string right)
    {
        return string.Equals(
            left,
            right,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
