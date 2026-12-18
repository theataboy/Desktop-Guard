using DesktopGuard.App.DesktopScanning;
using DesktopGuard.App.Persistence;
using DesktopGuard.App.ShortcutManagement;
using DesktopGuard.Core.DesktopScanning;
using DesktopGuard.Core.Shortcuts;
using DesktopGuard.Core.State;

namespace DesktopGuard.App.Tests.ShortcutManagement;

[TestClass]
public sealed class ShortcutFileManagerTests
{
    [TestMethod]
    public void ToExtendedLengthPath_UsesDriveAndUncPrefixesAndRejectsDevicePaths()
    {
        string drivePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "DesktopGuard", "Program.lnk"));
        Assert.AreEqual(@"\\?\" + drivePath, ShortcutFileTransfer.ToExtendedLengthPath(drivePath));
        Assert.AreEqual(
            @"\\?\UNC\server\share\Desktop\Program.lnk",
            ShortcutFileTransfer.ToExtendedLengthPath(@"\\server\share\Desktop\Program.lnk"));
        Assert.ThrowsExactly<ArgumentException>(
            () => ShortcutFileTransfer.ToExtendedLengthPath(@"\\.\PhysicalDrive0"));
        Assert.ThrowsExactly<ArgumentException>(
            () => ShortcutFileTransfer.ToExtendedLengthPath(@"\\?\C:\Desktop\Program.lnk"));
    }

    [TestMethod]
    public async Task ParkAndRestore_MovesOnlyTheShortcutAndPreservesItsContents()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string shortcutPath = Path.Combine(desktop, "Program.lnk");
        const string contents = "untrusted shortcut bytes";
        File.WriteAllText(shortcutPath, contents);
        DateTime originalLastWriteUtc = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(shortcutPath, originalLastWriteUtc);
        File.SetAttributes(shortcutPath, File.GetAttributes(shortcutPath) | FileAttributes.Hidden);
        ShortcutFileManager manager = CreateManager(desktop, data);
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk") with { IsHidden = true };
        DesktopGuardState parking = ShortcutStateTransitions.BeginParking(
            new DesktopGuardState
            {
                Roots = [new DesktopRootCheckpoint(DesktopRootKind.User, desktop, true, [shortcutPath])],
                Shortcuts = [shortcut],
            },
            shortcut.Id,
            Guid.NewGuid());

        await manager.ParkAsync(parking.Shortcuts.Single(), CancellationToken.None);

        string recoveryPath = manager.GetRecoveryFilePath(parking.Shortcuts.Single());
        Assert.IsFalse(File.Exists(shortcutPath));
        Assert.IsTrue(File.Exists(recoveryPath));
        Assert.AreEqual(contents, File.ReadAllText(recoveryPath));
        Assert.AreEqual(originalLastWriteUtc, File.GetLastWriteTimeUtc(recoveryPath));
        Assert.AreNotEqual((FileAttributes)0, File.GetAttributes(recoveryPath) & FileAttributes.Hidden);
        Assert.AreEqual(
            PendingOperationResolution.OperationMovedFile,
            manager.ResolveInterruptedOperation(parking.Shortcuts.Single()));

        DesktopGuardState parked = ShortcutStateTransitions.CompleteParking(parking, shortcut.Id);
        DesktopGuardState restoring = ShortcutStateTransitions.BeginRestore(parked, shortcut.Id);
        await manager.RestoreAsync(restoring.Shortcuts.Single(), CancellationToken.None);

        Assert.IsTrue(File.Exists(shortcutPath));
        Assert.AreEqual(contents, File.ReadAllText(shortcutPath));
        Assert.AreEqual(originalLastWriteUtc, File.GetLastWriteTimeUtc(shortcutPath));
        Assert.AreEqual((FileAttributes)0, File.GetAttributes(shortcutPath) & FileAttributes.Hidden);
        Assert.IsFalse(File.Exists(recoveryPath));
        Assert.AreEqual(
            PendingOperationResolution.OperationMovedFile,
            manager.ResolveInterruptedOperation(restoring.Shortcuts.Single()));
    }

    [TestMethod]
    public async Task Rename_SupportsDesktopPathLongerThanMaxPath()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = CreateLongDesktopDirectory(temporaryDirectory.Path);
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string sourcePath = Path.Combine(desktop, "Program.lnk");
        File.WriteAllText(sourcePath, "long-path shortcut bytes");
        Assert.IsGreaterThan(260, sourcePath.Length);

        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk");
        DesktopGuardState renaming = ShortcutStateTransitions.BeginRename(
            new DesktopGuardState { Shortcuts = [shortcut] },
            shortcut.Id,
            "Renamed.lnk");
        ShortcutFileManager manager = CreateManager(desktop, data, new LocalShortcutActionExecutor());

        await manager.RenameAsync(renaming.Shortcuts.Single(), CancellationToken.None);

        string destinationPath = Path.Combine(desktop, "Renamed.lnk");
        Assert.IsGreaterThan(260, destinationPath.Length);
        Assert.IsFalse(File.Exists(sourcePath));
        Assert.AreEqual("long-path shortcut bytes", File.ReadAllText(destinationPath));
    }

    [TestMethod]
    public async Task Park_SupportsDesktopSourcePathLongerThanMaxPath()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = CreateLongDesktopDirectory(temporaryDirectory.Path);
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string sourcePath = Path.Combine(desktop, "Program.lnk");
        File.WriteAllText(sourcePath, "long-path shortcut bytes");
        Assert.IsGreaterThan(260, sourcePath.Length);

        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk");
        DesktopGuardState parking = ShortcutStateTransitions.BeginParking(
            new DesktopGuardState
            {
                Roots = [new DesktopRootCheckpoint(DesktopRootKind.User, desktop, true, [])],
                Shortcuts = [shortcut],
            },
            shortcut.Id,
            Guid.NewGuid());
        ShortcutFileManager manager = CreateManager(desktop, data);

        await manager.ParkAsync(parking.Shortcuts.Single(), CancellationToken.None);

        string recoveryPath = manager.GetRecoveryFilePath(parking.Shortcuts.Single());
        Assert.IsFalse(File.Exists(sourcePath));
        Assert.AreEqual("long-path shortcut bytes", File.ReadAllText(recoveryPath));
    }

    [TestMethod]
    public async Task Restore_SupportsDesktopDestinationPathLongerThanMaxPath()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = CreateLongDesktopDirectory(temporaryDirectory.Path);
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk");
        DesktopGuardState parking = ShortcutStateTransitions.BeginParking(
            new DesktopGuardState
            {
                Roots = [new DesktopRootCheckpoint(DesktopRootKind.User, desktop, true, [])],
                Shortcuts = [shortcut],
            },
            shortcut.Id,
            Guid.NewGuid());
        DesktopGuardState parked = ShortcutStateTransitions.CompleteParking(parking, shortcut.Id);
        TrackedShortcut parkedShortcut = parked.Shortcuts.Single();
        string recoveryFolder = Path.Combine(
            data,
            "Recovery",
            parkedShortcut.RecoveryFolderId!.Value.ToString("N"));
        string recoveryPath = Path.Combine(recoveryFolder, parkedShortcut.Name);
        Directory.CreateDirectory(recoveryFolder);
        File.WriteAllText(recoveryPath, "long-path shortcut bytes");
        string desktopPath = Path.Combine(desktop, parkedShortcut.Name);
        Assert.IsGreaterThan(260, desktopPath.Length);
        ShortcutFileManager manager = CreateManager(desktop, data);
        DesktopGuardState restoring = ShortcutStateTransitions.BeginRestore(parked, shortcut.Id);

        await manager.RestoreAsync(restoring.Shortcuts.Single(), CancellationToken.None);

        Assert.AreEqual("long-path shortcut bytes", File.ReadAllText(desktopPath));
        Assert.IsFalse(File.Exists(recoveryPath));
    }

    [TestMethod]
    public async Task PublicShortcut_CanBeParkedAndRestoredWithoutChangingItsDecision()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string userDesktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "UserDesktop")).FullName;
        string publicDesktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "PublicDesktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string publicPath = Path.Combine(publicDesktop, "Shared.url");
        const string contents = "untrusted public shortcut bytes";
        File.WriteAllText(publicPath, contents);
        ShortcutFileManager manager = CreateManager(userDesktop, publicDesktop, data);
        TrackedShortcut shortcut = CreateShortcut(publicDesktop, "Shared.url", DesktopRootKind.Public) with
        {
            Status = ShortcutStatus.ApprovedVisible,
        };
        DesktopGuardState baseline = StateWithRoots(shortcut, userDesktop, publicDesktop);
        DesktopGuardState parking = ShortcutStateTransitions.BeginParking(baseline, shortcut.Id, Guid.NewGuid());

        await manager.ParkAsync(parking.Shortcuts.Single(), CancellationToken.None);
        DesktopGuardState parked = ShortcutStateTransitions.CompleteParking(parking, shortcut.Id);
        DesktopGuardState restoring = ShortcutStateTransitions.BeginRestore(parked, shortcut.Id);
        await manager.RestoreAsync(restoring.Shortcuts.Single(), CancellationToken.None);

        Assert.IsTrue(File.Exists(publicPath));
        Assert.AreEqual(contents, File.ReadAllText(publicPath));
        Assert.AreEqual(ShortcutStatus.ApprovedVisible, ShortcutStateTransitions.CompleteRestore(
            restoring,
            shortcut.Id).Shortcuts.Single().Status);
    }

    [TestMethod]
    public async Task MoveBetweenDesktops_PreservesApprovedStatusFromPublic()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string userDesktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "UserDesktop")).FullName;
        string publicDesktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "PublicDesktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string publicPath = Path.Combine(publicDesktop, "Shared.lnk");
        string userPath = Path.Combine(userDesktop, "Shared.lnk");
        const string contents = "opaque shortcut bytes";
        File.WriteAllText(publicPath, contents);
        ShortcutFileManager manager = CreateManager(userDesktop, publicDesktop, data);
        TrackedShortcut shortcut = CreateShortcut(publicDesktop, "Shared.lnk", DesktopRootKind.Public) with
        {
            Status = ShortcutStatus.ApprovedVisible,
        };
        DesktopGuardState baseline = StateWithRoots(shortcut, userDesktop, publicDesktop);
        DesktopGuardState movingToUser = ShortcutStateTransitions.BeginMove(
            baseline,
            shortcut.Id,
            DesktopRootKind.User,
            userDesktop);

        await manager.MoveBetweenDesktopsAsync(movingToUser.Shortcuts.Single(), CancellationToken.None);
        DesktopGuardState moved = ShortcutStateTransitions.CompleteMove(movingToUser, shortcut.Id);

        Assert.IsFalse(File.Exists(publicPath));
        Assert.IsTrue(File.Exists(userPath));
        Assert.AreEqual(contents, File.ReadAllText(userPath));
        Assert.AreEqual(ShortcutStatus.ApprovedVisible, moved.Shortcuts.Single().Status);
        Assert.AreEqual(DesktopRootKind.User, moved.Shortcuts.Single().RootKind);
    }

    [TestMethod]
    public async Task Rename_ChangesBasenameAndPreservesShortcutExtension()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string sourcePath = Path.Combine(desktop, "Program.url");
        string destinationPath = Path.Combine(desktop, "Renamed.url");
        File.WriteAllText(sourcePath, "untrusted shortcut bytes");
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.url");
        DesktopGuardState state = new()
        {
            Roots = [new DesktopRootCheckpoint(DesktopRootKind.User, desktop, true, [sourcePath])],
            Shortcuts = [shortcut],
        };
        DesktopGuardState renaming = ShortcutStateTransitions.BeginRename(state, shortcut.Id, "Renamed.url");
        ShortcutFileManager manager = CreateManager(desktop, data, new LocalShortcutActionExecutor());

        await manager.RenameAsync(renaming.Shortcuts.Single(), CancellationToken.None);

        Assert.IsFalse(File.Exists(sourcePath));
        Assert.AreEqual("untrusted shortcut bytes", File.ReadAllText(destinationPath));
        Assert.AreEqual(
            PendingOperationResolution.OperationMovedFile,
            manager.ResolveInterruptedOperation(renaming.Shortcuts.Single()));
        TrackedShortcut completed = ShortcutStateTransitions.CompleteRename(renaming, shortcut.Id).Shortcuts.Single();
        Assert.AreEqual("Renamed.url", completed.Name);
        Assert.AreEqual(destinationPath, completed.OriginalPath);
    }

    [TestMethod]
    public async Task Rename_CaseOnlyChangeCanBeRecoveredAfterTheMove()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string sourcePath = Path.Combine(desktop, "Program.lnk");
        File.WriteAllText(sourcePath, "shortcut bytes");
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk");
        DesktopGuardState pending = ShortcutStateTransitions.BeginRename(
            new DesktopGuardState
            {
                Roots = [new DesktopRootCheckpoint(DesktopRootKind.User, desktop, true, [sourcePath])],
                Shortcuts = [shortcut],
            },
            shortcut.Id,
            "PROGRAM.lnk");
        ShortcutFileManager manager = CreateManager(desktop, data, new LocalShortcutActionExecutor());

        Assert.AreEqual(PendingOperationResolution.OperationDidNotMoveFile,
            manager.ResolveInterruptedOperation(pending.Shortcuts.Single()));
        manager.EnsureRenameDestinationAvailable(shortcut, "PROGRAM.lnk");
        await manager.RenameAsync(pending.Shortcuts.Single(), CancellationToken.None);

        Assert.AreEqual("PROGRAM.lnk", Path.GetFileName(Directory.GetFiles(desktop).Single()));
        Assert.AreEqual(PendingOperationResolution.OperationMovedFile,
            manager.ResolveInterruptedOperation(pending.Shortcuts.Single()));
        await manager.RetryPendingOperationAsync(pending.Shortcuts.Single(), CancellationToken.None);
        DesktopGuardState completed = ShortcutStateTransitions.CompleteRename(pending, shortcut.Id);
        Assert.IsTrue(DesktopStateValidator.IsValid(completed));
    }

    [TestMethod]
    public async Task Rename_ParkedShortcutRenamesOnlyItsRecoveryFile()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string sourcePath = Path.Combine(desktop, "Program.lnk");
        File.WriteAllText(sourcePath, "shortcut bytes");
        ShortcutFileManager manager = CreateManager(desktop, data, new LocalShortcutActionExecutor());
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk");
        DesktopGuardState parking = ShortcutStateTransitions.BeginParking(
            new DesktopGuardState { Shortcuts = [shortcut] },
            shortcut.Id,
            Guid.NewGuid());
        await manager.ParkAsync(parking.Shortcuts.Single(), CancellationToken.None);
        DesktopGuardState parked = ShortcutStateTransitions.CompleteParking(parking, shortcut.Id);
        DesktopGuardState renaming = ShortcutStateTransitions.BeginRename(parked, shortcut.Id, "Archive.lnk");
        string originalRecoveryPath = manager.GetRecoveryFilePath(renaming.Shortcuts.Single());

        await manager.RenameAsync(renaming.Shortcuts.Single(), CancellationToken.None);

        TrackedShortcut renamed = ShortcutStateTransitions.CompleteRename(renaming, shortcut.Id).Shortcuts.Single();
        Assert.IsFalse(File.Exists(originalRecoveryPath));
        Assert.AreEqual("shortcut bytes", File.ReadAllText(manager.GetRecoveryFilePath(renamed)));
        Assert.IsFalse(File.Exists(Path.Combine(desktop, "Archive.lnk")));
    }

    [TestMethod]
    public async Task Rename_ParkedShortcutSupportsCaseOnlyChange()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string sourcePath = Path.Combine(desktop, "Program.lnk");
        File.WriteAllText(sourcePath, "shortcut bytes");
        ShortcutFileManager manager = CreateManager(desktop, data, new LocalShortcutActionExecutor());
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk");
        DesktopGuardState parking = ShortcutStateTransitions.BeginParking(
            new DesktopGuardState
            {
                Roots = [new DesktopRootCheckpoint(DesktopRootKind.User, desktop, true, [sourcePath])],
                Shortcuts = [shortcut],
            }, shortcut.Id, Guid.NewGuid());
        await manager.ParkAsync(parking.Shortcuts.Single(), CancellationToken.None);
        DesktopGuardState parked = ShortcutStateTransitions.CompleteParking(parking, shortcut.Id);
        DesktopGuardState renaming = ShortcutStateTransitions.BeginRename(parked, shortcut.Id, "PROGRAM.lnk");

        await manager.RenameAsync(renaming.Shortcuts.Single(), CancellationToken.None);

        string recoveryFolder = Path.GetDirectoryName(manager.GetRecoveryFilePath(renaming.Shortcuts.Single()))!;
        Assert.AreEqual("PROGRAM.lnk", Path.GetFileName(Directory.GetFiles(recoveryFolder).Single()));
        Assert.AreEqual(PendingOperationResolution.OperationMovedFile,
            manager.ResolveInterruptedOperation(renaming.Shortcuts.Single()));
        Assert.IsTrue(DesktopStateValidator.IsValid(ShortcutStateTransitions.CompleteRename(renaming, shortcut.Id)));
    }

    [TestMethod]
    public void EnsureRenameDestinationAvailable_RejectsCollisionWithoutChangingEitherShortcut()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string sourcePath = Path.Combine(desktop, "Program.lnk");
        string destinationPath = Path.Combine(desktop, "Existing.lnk");
        File.WriteAllText(sourcePath, "source");
        File.WriteAllText(destinationPath, "destination");
        ShortcutFileManager manager = CreateManager(desktop, data, new LocalShortcutActionExecutor());
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk");

        ShortcutFileOperationException exception = Assert.Throws<ShortcutFileOperationException>(
            () => manager.EnsureRenameDestinationAvailable(shortcut, "Existing.lnk"));

        Assert.AreEqual(ShortcutFileOperationFailure.DestinationConflict, exception.Failure);
        Assert.AreEqual("source", File.ReadAllText(sourcePath));
        Assert.AreEqual("destination", File.ReadAllText(destinationPath));
    }

    [TestMethod]
    public async Task Delete_DesktopShortcutUsesRecycleBinAction()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string shortcutPath = Path.Combine(desktop, "Program.lnk");
        File.WriteAllText(shortcutPath, "shortcut bytes");
        LocalShortcutActionExecutor actions = new();
        ShortcutFileManager manager = CreateManager(desktop, data, actions);
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk");
        DesktopGuardState deleting = ShortcutStateTransitions.BeginDelete(
            new DesktopGuardState { Shortcuts = [shortcut] },
            shortcut.Id);

        await manager.DeleteAsync(deleting.Shortcuts.Single(), CancellationToken.None);

        Assert.AreEqual(1, actions.RecycleBinDeleteCount);
        Assert.AreEqual(0, actions.PermanentDeleteCount);
        Assert.IsFalse(File.Exists(shortcutPath));
        Assert.AreEqual(
            PendingOperationResolution.OperationMovedFile,
            manager.ResolveInterruptedOperation(deleting.Shortcuts.Single()));
    }

    [TestMethod]
    public async Task Delete_ParkedShortcutIsPermanentlyRemovedFromRecovery()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string shortcutPath = Path.Combine(desktop, "Program.lnk");
        File.WriteAllText(shortcutPath, "shortcut bytes");
        LocalShortcutActionExecutor actions = new();
        ShortcutFileManager manager = CreateManager(desktop, data, actions);
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk");
        DesktopGuardState parking = ShortcutStateTransitions.BeginParking(
            new DesktopGuardState { Shortcuts = [shortcut] },
            shortcut.Id,
            Guid.NewGuid());
        await manager.ParkAsync(parking.Shortcuts.Single(), CancellationToken.None);
        DesktopGuardState parked = ShortcutStateTransitions.CompleteParking(parking, shortcut.Id);
        string recoveryPath = manager.GetRecoveryFilePath(parked.Shortcuts.Single());
        DesktopGuardState deleting = ShortcutStateTransitions.BeginDelete(parked, shortcut.Id);

        await manager.DeleteAsync(deleting.Shortcuts.Single(), CancellationToken.None);

        Assert.AreEqual(0, actions.RecycleBinDeleteCount);
        Assert.AreEqual(1, actions.PermanentDeleteCount);
        Assert.IsFalse(File.Exists(recoveryPath));
    }

    [TestMethod]
    public async Task MakeVisible_ClearsOnlyHiddenAttribute()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string shortcutPath = Path.Combine(desktop, "Hidden.lnk");
        File.WriteAllText(shortcutPath, "shortcut bytes");
        File.SetAttributes(shortcutPath, File.GetAttributes(shortcutPath) | FileAttributes.Hidden | FileAttributes.ReadOnly);
        ShortcutFileManager manager = CreateManager(desktop, data, new LocalShortcutActionExecutor());
        TrackedShortcut shortcut = CreateShortcut(desktop, "Hidden.lnk") with { IsHidden = true };

        try
        {
            await manager.MakeVisibleAsync(shortcut, CancellationToken.None);

            FileAttributes attributes = File.GetAttributes(shortcutPath);
            Assert.AreEqual((FileAttributes)0, attributes & FileAttributes.Hidden);
            Assert.AreNotEqual((FileAttributes)0, attributes & FileAttributes.ReadOnly);
        }
        finally
        {
            if (File.Exists(shortcutPath))
            {
                File.SetAttributes(shortcutPath, File.GetAttributes(shortcutPath) & ~FileAttributes.ReadOnly);
            }
        }
    }

    [TestMethod]
    public async Task RetryPendingOperation_CleansOnlyItsOwnIncompleteStagingFile()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string sourcePath = Path.Combine(desktop, "Program.lnk");
        File.WriteAllText(sourcePath, "shortcut bytes");
        ShortcutFileManager manager = CreateManager(desktop, data);
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk");
        DesktopGuardState parking = ShortcutStateTransitions.BeginParking(
            new DesktopGuardState { Shortcuts = [shortcut] },
            shortcut.Id,
            Guid.NewGuid());
        string recoveryPath = manager.GetRecoveryFilePath(parking.Shortcuts.Single());
        string operationDirectory = ShortcutFileTransfer.GetOperationDirectory(
            recoveryPath,
            parking.Shortcuts.Single().OperationId!.Value);
        Directory.CreateDirectory(operationDirectory);
        File.WriteAllText(Path.Combine(operationDirectory, "transfer.tmp"), "partial");

        Assert.AreEqual(
            PendingOperationResolution.Ambiguous,
            manager.ResolveInterruptedOperation(parking.Shortcuts.Single()));
        await manager.RetryPendingOperationAsync(parking.Shortcuts.Single(), CancellationToken.None);

        Assert.IsFalse(File.Exists(sourcePath));
        Assert.AreEqual("shortcut bytes", File.ReadAllText(recoveryPath));
        Assert.IsFalse(Directory.Exists(operationDirectory));
    }

    [TestMethod]
    public async Task Restore_WhenChosenTargetBecomesOccupied_PreservesAllFiles()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string shortcutPath = Path.Combine(desktop, "Program.url");
        File.WriteAllText(shortcutPath, "parked file");
        ShortcutFileManager manager = CreateManager(desktop, data);
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.url");
        DesktopGuardState parking = ShortcutStateTransitions.BeginParking(
            new DesktopGuardState
            {
                Roots = [new DesktopRootCheckpoint(DesktopRootKind.User, desktop, true, [shortcutPath])],
                Shortcuts = [shortcut],
            },
            shortcut.Id,
            Guid.NewGuid());
        await manager.ParkAsync(parking.Shortcuts.Single(), CancellationToken.None);
        string recoveryPath = manager.GetRecoveryFilePath(parking.Shortcuts.Single());
        File.WriteAllText(shortcutPath, "replacement at original path");
        DesktopGuardState parked = ShortcutStateTransitions.CompleteParking(parking, shortcut.Id);
        string numberedPath = Path.Combine(desktop, "Program(2).url");
        DesktopGuardState restoring = ShortcutStateTransitions.BeginRestore(
            parked,
            shortcut.Id,
            "Program(2).url");
        File.WriteAllText(numberedPath, "racing destination");

        ShortcutFileOperationException exception = await Assert.ThrowsAsync<ShortcutFileOperationException>(
            () => manager.RestoreAsync(restoring.Shortcuts.Single(), CancellationToken.None));

        Assert.AreEqual(ShortcutFileOperationFailure.DestinationConflict, exception.Failure);
        Assert.AreEqual("replacement at original path", File.ReadAllText(shortcutPath));
        Assert.AreEqual("racing destination", File.ReadAllText(numberedPath));
        Assert.AreEqual("parked file", File.ReadAllText(recoveryPath));
    }

    [TestMethod]
    public void GetRestoreTargetName_ChoosesLowestCaseInsensitiveFreeSuffix()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string userDesktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "UserDesktop")).FullName;
        string publicDesktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "PublicDesktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        File.WriteAllText(Path.Combine(userDesktop, "MY_LINK.URL"), "existing");
        Directory.CreateDirectory(Path.Combine(userDesktop, "my_link(2).url"));
        string hiddenCollision = Path.Combine(userDesktop, "my_link(3).url");
        File.WriteAllText(hiddenCollision, "existing");
        File.SetAttributes(hiddenCollision, File.GetAttributes(hiddenCollision) | FileAttributes.Hidden);
        ShortcutFileManager manager = CreateManager(userDesktop, publicDesktop, data);
        TrackedShortcut parked = CreateShortcut(userDesktop, "my_link.url") with
        {
            Status = ShortcutStatus.Parked,
            StatusBeforeParking = ShortcutStatus.Pending,
            RecoveryFolderId = Guid.NewGuid(),
        };

        string targetName = manager.GetRestoreTargetName(parked);

        Assert.AreEqual("my_link(4).url", targetName);
    }

    [TestMethod]
    public void ResolveInterruptedParking_WhenOnlyOriginalFileExists_ReportsNoMove()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        File.WriteAllText(Path.Combine(desktop, "Program.lnk"), "shortcut");
        ShortcutFileManager manager = CreateManager(desktop, Path.Combine(temporaryDirectory.Path, "AppData"));
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk");
        DesktopGuardState parking = ShortcutStateTransitions.BeginParking(
            new DesktopGuardState { Shortcuts = [shortcut] },
            shortcut.Id,
            Guid.NewGuid());

        PendingOperationResolution result = manager.ResolveInterruptedOperation(parking.Shortcuts.Single());

        Assert.AreEqual(PendingOperationResolution.OperationDidNotMoveFile, result);
    }

    [TestMethod]
    public void ResolveInterruptedParking_WhenRecoveryFolderIsUnsafe_ReportsAmbiguous()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string recoveryRoot = Directory.CreateDirectory(Path.Combine(data, "Recovery")).FullName;
        File.WriteAllText(Path.Combine(desktop, "Program.lnk"), "shortcut");
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk");
        DesktopGuardState parking = ShortcutStateTransitions.BeginParking(
            new DesktopGuardState { Shortcuts = [shortcut] },
            shortcut.Id,
            Guid.NewGuid());
        File.WriteAllText(
            Path.Combine(recoveryRoot, parking.Shortcuts.Single().RecoveryFolderId!.Value.ToString("N")),
            "unexpected file instead of recovery directory");
        ShortcutFileManager manager = CreateManager(desktop, data);

        PendingOperationResolution result = manager.ResolveInterruptedOperation(parking.Shortcuts.Single());

        Assert.AreEqual(PendingOperationResolution.Ambiguous, result);
    }

    [TestMethod]
    public async Task Park_RejectsNonShortcutAndTraversalPaths()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        ShortcutFileManager manager = CreateManager(desktop, data);
        TrackedShortcut nonShortcut = CreateShortcut(desktop, "Notes.txt");
        DesktopGuardState nonShortcutParking = ShortcutStateTransitions.BeginParking(
            new DesktopGuardState { Shortcuts = [nonShortcut] },
            nonShortcut.Id,
            Guid.NewGuid());

        ShortcutFileOperationException nonShortcutException = await Assert.ThrowsAsync<ShortcutFileOperationException>(
            () => manager.ParkAsync(nonShortcutParking.Shortcuts.Single(), CancellationToken.None));
        Assert.AreEqual(ShortcutFileOperationFailure.InvalidState, nonShortcutException.Failure);

        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk") with
        {
            OriginalPath = Path.Combine(temporaryDirectory.Path, "outside.lnk"),
        };
        DesktopGuardState traversalParking = ShortcutStateTransitions.BeginParking(
            new DesktopGuardState { Shortcuts = [shortcut] },
            shortcut.Id,
            Guid.NewGuid());
        ShortcutFileOperationException pathException = await Assert.ThrowsAsync<ShortcutFileOperationException>(
            () => manager.ParkAsync(traversalParking.Shortcuts.Single(), CancellationToken.None));
        Assert.AreEqual(ShortcutFileOperationFailure.InvalidPath, pathException.Failure);
    }

    [TestMethod]
    public async Task Park_WhenSourceChangesDuringStabilityCheck_LeavesItOnDesktop()
    {
        using TemporaryDirectory temporaryDirectory = new();
        string desktop = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Desktop")).FullName;
        string data = Path.Combine(temporaryDirectory.Path, "AppData");
        string shortcutPath = Path.Combine(desktop, "Program.lnk");
        File.WriteAllText(shortcutPath, "initial");
        IDesktopRootProvider provider = new FixedDesktopRootProvider(desktop);
        ShortcutFileManager manager = new(
            provider,
            new DesktopGuardStateStore(data),
            TimeSpan.FromMilliseconds(150));
        TrackedShortcut shortcut = CreateShortcut(desktop, "Program.lnk");
        DesktopGuardState parking = ShortcutStateTransitions.BeginParking(
            new DesktopGuardState { Shortcuts = [shortcut] },
            shortcut.Id,
            Guid.NewGuid());

        Task parkTask = manager.ParkAsync(parking.Shortcuts.Single(), CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(25));
        File.AppendAllText(shortcutPath, " changed");

        ShortcutFileOperationException exception = await Assert.ThrowsAsync<ShortcutFileOperationException>(
            () => parkTask);

        Assert.AreEqual(ShortcutFileOperationFailure.FileNotStable, exception.Failure);
        Assert.IsTrue(File.Exists(shortcutPath));
        Assert.AreEqual("initial changed", File.ReadAllText(shortcutPath));
        Assert.IsFalse(Directory.Exists(Path.Combine(data, "Recovery")));
    }

    private static ShortcutFileManager CreateManager(
        string desktop,
        string dataDirectory,
        IShortcutActionExecutor? actionExecutor = null)
    {
        IDesktopRootProvider provider = new FixedDesktopRootProvider(desktop);
        DesktopGuardStateStore store = new(dataDirectory);
        return new ShortcutFileManager(
            provider,
            store,
            new ShortcutMoveExecutor(new NoElevationBroker()),
            TimeSpan.Zero,
            actionExecutor: actionExecutor);
    }

    private static string CreateLongDesktopDirectory(string basePath)
    {
        string desktop = basePath;
        while (Path.Combine(desktop, "Program.lnk").Length <= 260)
        {
            desktop = Path.Combine(desktop, "d" + new string('x', 79));
            Directory.CreateDirectory(desktop);
        }

        return desktop;
    }

    private static ShortcutFileManager CreateManager(
        string userDesktop,
        string publicDesktop,
        string dataDirectory,
        IShortcutActionExecutor? actionExecutor = null)
    {
        IDesktopRootProvider provider = new FixedDesktopRootProvider(userDesktop, publicDesktop);
        DesktopGuardStateStore store = new(dataDirectory);
        return new ShortcutFileManager(
            provider,
            store,
            new ShortcutMoveExecutor(new NoElevationBroker()),
            TimeSpan.Zero,
            actionExecutor: actionExecutor);
    }

    private static TrackedShortcut CreateShortcut(
        string desktop,
        string name,
        DesktopRootKind rootKind = DesktopRootKind.User)
    {
        return new TrackedShortcut(
            Guid.NewGuid(),
            rootKind,
            desktop,
            name,
            Path.Combine(desktop, name),
            ShortcutStatus.Pending,
            StatusBeforeParking: null,
            Operation: ShortcutOperation.None,
            RecoveryFolderId: null);
    }

    private static DesktopGuardState StateWithRoots(
        TrackedShortcut shortcut,
        string userDesktop,
        string publicDesktop)
    {
        return new DesktopGuardState
        {
            Roots =
            [
                new DesktopRootCheckpoint(DesktopRootKind.User, userDesktop, true, []),
                new DesktopRootCheckpoint(DesktopRootKind.Public, publicDesktop, true, [shortcut.OriginalPath]),
            ],
            Shortcuts = [shortcut],
        };
    }

    private sealed class FixedDesktopRootProvider(string desktop, string? publicDesktop = null) : IDesktopRootProvider
    {
        public IReadOnlyList<DesktopRoot> GetRoots()
        {
            return publicDesktop is null
                ? [new DesktopRoot(DesktopRootKind.User, desktop)]
                : [
                    new DesktopRoot(DesktopRootKind.User, desktop),
                    new DesktopRoot(DesktopRootKind.Public, publicDesktop),
                ];
        }
    }

    private sealed class NoElevationBroker : IShortcutElevationBroker
    {
        public Task ExecuteAsync(ElevatedShortcutOperationRequest request, CancellationToken cancellationToken)
        {
            throw new AssertFailedException("Tests must not start the elevation helper.");
        }
    }

    private sealed class LocalShortcutActionExecutor : IShortcutActionExecutor
    {
        public int RecycleBinDeleteCount { get; private set; }

        public int PermanentDeleteCount { get; private set; }

        public Task RenameAsync(
            string sourcePath,
            string destinationPath,
            ElevatedShortcutOperationRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(sourcePath, destinationPath);
            return Task.CompletedTask;
        }

        public Task DeleteToRecycleBinAsync(
            string path,
            ElevatedShortcutOperationRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RecycleBinDeleteCount++;
            File.Delete(path);
            return Task.CompletedTask;
        }

        public Task DeletePermanentlyAsync(
            string path,
            ElevatedShortcutOperationRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PermanentDeleteCount++;
            File.Delete(path);
            return Task.CompletedTask;
        }

        public Task MakeVisibleAsync(
            string path,
            ElevatedShortcutOperationRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.Hidden);
            return Task.CompletedTask;
        }

        public void OpenProperties(string path)
        {
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "DesktopGuard.App.Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
