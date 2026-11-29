using System.IO;
using DesktopGuard.Core.DesktopScanning;
using DesktopGuard.Core.Shortcuts;

namespace DesktopGuard.Core.State;

public sealed class InventoryReconciler
{
    public const int MaximumEventCount = 5000;
    public static readonly TimeSpan EventRetention = TimeSpan.FromDays(90);

    public InventoryReconciliation Reconcile(
        DesktopGuardState state,
        DesktopInventorySnapshot snapshot,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(snapshot);

        nowUtc = nowUtc.ToUniversalTime();
        List<DesktopRootCheckpoint> roots = [.. state.Roots];
        List<TrackedShortcut> shortcuts = [.. state.Shortcuts];
        List<DesktopEvent> events = state.Events
            .Where(item => item.TimestampUtc >= nowUtc - EventRetention && item.TimestampUtc <= nowUtc)
            .ToList();
        List<TrackedShortcut> newUserShortcuts = [];
        List<TrackedShortcut> newPublicShortcuts = [];
        List<DesktopEvent> newEvents = [];

        foreach (DesktopRootSnapshot rootSnapshot in snapshot.Roots)
        {
            if (!rootSnapshot.IsComplete
                || !Enum.IsDefined(rootSnapshot.RootKind)
                || !Path.IsPathFullyQualified(rootSnapshot.RootPath))
            {
                continue;
            }

            List<DesktopInventoryEntry> currentEntries = rootSnapshot.Entries
                .Where(entry => IsValidEntry(rootSnapshot, entry))
                .OrderBy(entry => entry.Path, GetPathComparer())
                .ToList();
            DesktopRootCheckpoint? existingRoot = roots.FirstOrDefault(
                root => root.RootKind == rootSnapshot.RootKind);
            bool sameRoot = existingRoot is not null
                && PathsEqual(existingRoot.RootPath, rootSnapshot.RootPath);
            if (existingRoot is not null && !sameRoot)
            {
                // A changed known-folder location is ambiguous. Preserve its prior checkpoint and decisions.
                continue;
            }

            bool needsBaseline = !sameRoot || existingRoot is not { IsBaselined: true };

            if (needsBaseline)
            {
                roots.RemoveAll(root => root.RootKind == rootSnapshot.RootKind);
                roots.Add(new DesktopRootCheckpoint(
                    rootSnapshot.RootKind,
                    rootSnapshot.RootPath,
                    IsBaselined: true,
                    currentEntries.Select(entry => entry.Path).Distinct(GetPathComparer()).ToArray()));

                if (rootSnapshot.RootKind is DesktopRootKind.User or DesktopRootKind.Public)
                {
                    shortcuts.RemoveAll(shortcut => shortcut.RootKind == rootSnapshot.RootKind
                            && PathsEqual(shortcut.RootPath, rootSnapshot.RootPath)
                            && shortcut.Operation == ShortcutOperation.None
                            && shortcut.Status != ShortcutStatus.Parked);

                    foreach (DesktopInventoryEntry entry in currentEntries.Where(
                        entry => entry.Kind == DesktopEntryKind.Shortcut))
                    {
                        if (FindActiveShortcut(shortcuts, entry) is null)
                        {
                            shortcuts.Add(CreateShortcut(entry, ShortcutStatus.ApprovedVisible));
                        }
                    }
                }

                continue;
            }

            HashSet<string> previouslyKnownPaths = existingRoot!.KnownPaths.ToHashSet(GetPathComparer());
            HashSet<string> deferredOperationTargets = currentEntries
                .Where(entry => !previouslyKnownPaths.Contains(entry.Path)
                    && IsUnresolvedOperationTarget(shortcuts, entry))
                .Select(entry => entry.Path)
                .ToHashSet(GetPathComparer());
            HashSet<string> currentPaths = currentEntries
                .Where(entry => !deferredOperationTargets.Contains(entry.Path))
                .Select(entry => entry.Path)
                .ToHashSet(GetPathComparer());

            foreach (DesktopInventoryEntry entry in currentEntries)
            {
                if (deferredOperationTargets.Contains(entry.Path))
                {
                    // An unresolved operation may own this file. Do not baseline or approve it yet.
                    continue;
                }

                bool isNew = !previouslyKnownPaths.Contains(entry.Path);
                TrackedShortcut? activeShortcut = FindActiveShortcut(shortcuts, entry);

                if (activeShortcut is { Status: ShortcutStatus.Pending, Operation: ShortcutOperation.None, AutoParkingEvaluated: false }
                    && entry.Kind == DesktopEntryKind.Shortcut)
                {
                    TrackedShortcut? parkedRule = FindMatchingParkedRule(shortcuts, entry);
                    int shortcutIndex = shortcuts.FindIndex(shortcut => shortcut.Id == activeShortcut.Id);
                    if (parkedRule is not null)
                    {
                        activeShortcut = activeShortcut with
                        {
                            Status = ShortcutStatus.ScheduledForAutoParking,
                            ShortcutIdentityHash = [.. entry.ShortcutIdentityHash!],
                            AutoParkingContentHash = [.. entry.SourceContentHash!],
                            AutoParkingSinceUtc = nowUtc,
                            AutoParkingEvaluated = true,
                        };
                        shortcuts[shortcutIndex] = activeShortcut;
                        events.Add(CreateActivityEvent(
                            activeShortcut,
                            nowUtc,
                            DesktopEventKind.AutoParkingScheduled,
                            DesktopEventOutcome.ScheduledForAutoParking,
                            DesktopEventReason.None,
                            DesktopActivityAction.AutoPark,
                            relatedShortcutId: parkedRule.Id));
                    }
                    else if (CanCompleteAutoParkingEvaluation(shortcuts, entry))
                    {
                        activeShortcut = activeShortcut with { AutoParkingEvaluated = true };
                        shortcuts[shortcutIndex] = activeShortcut;
                        events.Add(CreateActivityEvent(
                            activeShortcut,
                            nowUtc,
                            DesktopEventKind.AutoParkingEvaluated,
                            DesktopEventOutcome.ComparedNoMatch,
                            GetIdentityComparisonFailure(shortcuts, entry),
                            DesktopActivityAction.AutoPark));
                    }
                    else if (ShouldRecordDeferredIdentity(events, activeShortcut.Id))
                    {
                        events.Add(CreateActivityEvent(
                            activeShortcut,
                            nowUtc,
                            DesktopEventKind.AutoParkingDeferred,
                            DesktopEventOutcome.ComparedIdentityUnavailable,
                            DesktopEventReason.IdentityUnavailable,
                            DesktopActivityAction.AutoPark));
                    }
                }

                if (activeShortcut?.Status == ShortcutStatus.ScheduledForAutoParking
                    && !IsValidAutoParkingMatch(shortcuts, activeShortcut, entry))
                {
                    DesktopEventReason reason = GetInvalidAutoParkingReason(shortcuts, activeShortcut, entry);
                    int shortcutIndex = shortcuts.FindIndex(shortcut => shortcut.Id == activeShortcut.Id);
                    activeShortcut = activeShortcut with
                    {
                        Status = ShortcutStatus.Pending,
                        AutoParkingSinceUtc = null,
                        AutoParkingContentHash = null,
                        ShortcutIdentityHash = null,
                        AutoParkingEvaluated = true,
                    };
                    shortcuts[shortcutIndex] = activeShortcut;
                    events.Add(CreateActivityEvent(
                        activeShortcut,
                        nowUtc,
                        DesktopEventKind.AutoParkingCanceled,
                        DesktopEventOutcome.PendingReview,
                        reason,
                        DesktopActivityAction.AutoPark));
                    if (rootSnapshot.RootKind == DesktopRootKind.User)
                    {
                        newUserShortcuts.Add(activeShortcut);
                    }
                    else
                    {
                        newPublicShortcuts.Add(activeShortcut);
                    }
                }

                if (activeShortcut is not null
                    && activeShortcut.Operation == ShortcutOperation.None
                    && (activeShortcut.IsHidden != entry.IsHidden
                        || !string.Equals(activeShortcut.Name, entry.Name, StringComparison.Ordinal)
                        || !string.Equals(activeShortcut.OriginalPath, entry.Path, StringComparison.Ordinal)))
                {
                    int shortcutIndex = shortcuts.FindIndex(shortcut => shortcut.Id == activeShortcut.Id);
                    shortcuts[shortcutIndex] = activeShortcut with
                    {
                        Name = entry.Name,
                        OriginalPath = entry.Path,
                        IsHidden = entry.IsHidden,
                    };
                }

                if (isNew)
                {
                    DesktopEvent desktopEvent = new(entry.Name, entry.Path, nowUtc);

                    if (entry.Kind == DesktopEntryKind.Shortcut)
                    {
                        if (activeShortcut is null)
                        {
                            TrackedShortcut? parkedRule = FindMatchingParkedRule(shortcuts, entry);
                            TrackedShortcut shortcut = parkedRule is null
                                ? CreateShortcut(entry, ShortcutStatus.Pending)
                                : CreateScheduledShortcut(entry, nowUtc);
                            shortcuts.Add(shortcut);
                            if (parkedRule is not null)
                            {
                                events.Add(CreateActivityEvent(
                                    shortcut,
                                    nowUtc,
                                    DesktopEventKind.AutoParkingScheduled,
                                    DesktopEventOutcome.ScheduledForAutoParking,
                                    DesktopEventReason.None,
                                    DesktopActivityAction.AutoPark,
                                    relatedShortcutId: parkedRule.Id));
                            }

                            desktopEvent = desktopEvent with
                            {
                                Outcome = parkedRule is null
                                    ? entry.ShortcutIdentityHash is { Length: 32 }
                                        ? DesktopEventOutcome.ComparedNoMatch
                                        : DesktopEventOutcome.ComparedIdentityUnavailable
                                    : DesktopEventOutcome.ScheduledForAutoParking,
                                Reason = parkedRule is null
                                    ? GetIdentityComparisonFailure(shortcuts, entry)
                                    : DesktopEventReason.None,
                                Action = parkedRule is null ? null : DesktopActivityAction.AutoPark,
                                RootKind = entry.RootKind,
                                ShortcutId = shortcut.Id,
                                RelatedShortcutId = parkedRule?.Id,
                                Status = shortcut.Status,
                                Kind = DesktopEventKind.EntrySeen,
                            };
                            if (parkedRule is null && rootSnapshot.RootKind == DesktopRootKind.User)
                            {
                                newUserShortcuts.Add(shortcut);
                            }
                            else if (parkedRule is null)
                            {
                                newPublicShortcuts.Add(shortcut);
                            }
                        }
                    }

                    events.Add(desktopEvent);
                    newEvents.Add(desktopEvent);
                }
                else if (entry.Kind == DesktopEntryKind.Shortcut
                    && activeShortcut is null)
                {
                    // A path in the saved baseline is approved; an untracked path needs review.
                    TrackedShortcut shortcut = CreateShortcut(entry, ShortcutStatus.ApprovedVisible);
                    shortcuts.Add(shortcut);
                }
            }

            TrackedShortcut[] missingShortcuts = shortcuts.Where(shortcut =>
                    shortcut.RootKind == rootSnapshot.RootKind
                    && PathsEqual(shortcut.RootPath, rootSnapshot.RootPath)
                    && shortcut.Status != ShortcutStatus.Parked
                    && shortcut.Operation == ShortcutOperation.None
                    && !currentPaths.Contains(shortcut.OriginalPath))
                .ToArray();
            foreach (TrackedShortcut missingShortcut in missingShortcuts)
            {
                events.Add(CreateActivityEvent(
                    missingShortcut,
                    nowUtc,
                    DesktopEventKind.EntryMissing,
                    DesktopEventOutcome.None,
                    DesktopEventReason.SourceMissing,
                    null));
            }

            shortcuts.RemoveAll(shortcut => missingShortcuts.Any(missing => missing.Id == shortcut.Id));

            roots.Remove(existingRoot);
            roots.Add(existingRoot with
            {
                IsBaselined = true,
                KnownPaths = currentPaths.ToArray(),
            });
        }

        if (events.Count > MaximumEventCount)
        {
            events = events
                .OrderByDescending(item => item.TimestampUtc)
                .Take(MaximumEventCount)
                .OrderBy(item => item.TimestampUtc)
                .ToList();
        }

        DesktopGuardState nextState = state with
        {
            Roots = roots,
            Shortcuts = shortcuts,
            Events = events,
        };

        return new InventoryReconciliation(nextState, newUserShortcuts, newPublicShortcuts, newEvents);
    }

    private static TrackedShortcut CreateShortcut(DesktopInventoryEntry entry, ShortcutStatus status)
    {
        return new TrackedShortcut(
            Id: Guid.NewGuid(),
            RootKind: entry.RootKind,
            RootPath: entry.RootPath,
            Name: entry.Name,
            OriginalPath: entry.Path,
            Status: status,
            StatusBeforeParking: null,
            Operation: ShortcutOperation.None,
            RecoveryFolderId: null,
            IsHidden: entry.IsHidden,
            AutoParkingEvaluated: true);
    }

    private static TrackedShortcut CreateScheduledShortcut(DesktopInventoryEntry entry, DateTimeOffset nowUtc)
    {
        byte[] identityHash = entry.ShortcutIdentityHash is { Length: 32 } hash
            ? hash
            : throw new InvalidOperationException("A scheduled shortcut requires an identity hash.");
        TrackedShortcut shortcut = CreateShortcut(entry, ShortcutStatus.ScheduledForAutoParking);
        return shortcut with
        {
            ShortcutIdentityHash = [.. identityHash],
            AutoParkingSinceUtc = nowUtc,
            AutoParkingContentHash = [.. entry.SourceContentHash!],
        };
    }

    private static bool IsValidAutoParkingMatch(
        IEnumerable<TrackedShortcut> shortcuts,
        TrackedShortcut scheduledShortcut,
        DesktopInventoryEntry entry)
    {
        return entry.ShortcutIdentityHash is { Length: 32 } identityHash
            && scheduledShortcut.ShortcutIdentityHash is { Length: 32 } scheduledHash
            && scheduledHash.AsSpan().SequenceEqual(identityHash)
            && entry.SourceContentHash is { Length: 32 } contentHash
            && scheduledShortcut.AutoParkingContentHash is { Length: 32 } scheduledContentHash
            && scheduledContentHash.AsSpan().SequenceEqual(contentHash)
            && FindMatchingParkedRule(shortcuts, entry) is not null;
    }

    private static TrackedShortcut? FindMatchingParkedRule(
        IEnumerable<TrackedShortcut> shortcuts,
        DesktopInventoryEntry entry)
    {
        if (entry.ShortcutIdentityHash is not { Length: 32 } identityHash
            || entry.SourceContentHash is not { Length: 32 })
        {
            return null;
        }

        return shortcuts.FirstOrDefault(shortcut =>
            shortcut.Status == ShortcutStatus.Parked
                && shortcut.Operation == ShortcutOperation.None
                && shortcut.RootKind == entry.RootKind
                && PathsEqual(shortcut.RootPath, entry.RootPath)
                && shortcut.ShortcutIdentityHash is { Length: 32 } parkedHash
                && parkedHash.AsSpan().SequenceEqual(identityHash));
    }

    private static bool CanCompleteAutoParkingEvaluation(
        IEnumerable<TrackedShortcut> shortcuts,
        DesktopInventoryEntry entry)
    {
        TrackedShortcut[] parkedInRoot = shortcuts.Where(shortcut =>
            shortcut.Status == ShortcutStatus.Parked
                && shortcut.RootKind == entry.RootKind
                && PathsEqual(shortcut.RootPath, entry.RootPath)).ToArray();
        if (parkedInRoot.Length == 0)
        {
            return true;
        }

        if (entry.ShortcutIdentityHash is not { Length: 32 } identityHash)
        {
            return false;
        }

        if (parkedInRoot.Any(shortcut =>
                shortcut.Operation != ShortcutOperation.None
                    || shortcut.ShortcutIdentityHash is not { Length: 32 }))
        {
            return false;
        }

        bool hasIdentityMatch = parkedInRoot.Any(shortcut =>
            shortcut.ShortcutIdentityHash!.AsSpan().SequenceEqual(identityHash));
        return !hasIdentityMatch || entry.SourceContentHash is { Length: 32 };
    }

    private static bool HasParkedRuleWithoutIdentity(
        IEnumerable<TrackedShortcut> shortcuts,
        DesktopInventoryEntry entry)
    {
        return shortcuts.Any(shortcut => shortcut.Status == ShortcutStatus.Parked
            && shortcut.RootKind == entry.RootKind
            && PathsEqual(shortcut.RootPath, entry.RootPath)
            && shortcut.ShortcutIdentityHash is not { Length: 32 });
    }

    private static bool HasParkedRuleInRoot(
        IEnumerable<TrackedShortcut> shortcuts,
        DesktopInventoryEntry entry)
    {
        return shortcuts.Any(shortcut => shortcut.Status == ShortcutStatus.Parked
            && shortcut.RootKind == entry.RootKind
            && PathsEqual(shortcut.RootPath, entry.RootPath));
    }

    private static DesktopEventReason GetIdentityComparisonFailure(
        IEnumerable<TrackedShortcut> shortcuts,
        DesktopInventoryEntry entry)
    {
        if (entry.ShortcutIdentityHash is not { Length: 32 })
        {
            return DesktopEventReason.IdentityUnavailable;
        }

        if (!HasParkedRuleInRoot(shortcuts, entry))
        {
            return DesktopEventReason.NoMatchingParkedIdentity;
        }

        return HasParkedRuleWithoutIdentity(shortcuts, entry)
            ? DesktopEventReason.IdentityUnavailable
            : DesktopEventReason.NoMatchingParkedIdentity;
    }

    private static DesktopEventReason GetInvalidAutoParkingReason(
        IEnumerable<TrackedShortcut> shortcuts,
        TrackedShortcut scheduled,
        DesktopInventoryEntry entry)
    {
        if (entry.ShortcutIdentityHash is not { Length: 32 }
            || scheduled.ShortcutIdentityHash is not { Length: 32 })
        {
            return DesktopEventReason.IdentityUnavailable;
        }

        if (!scheduled.ShortcutIdentityHash.AsSpan().SequenceEqual(entry.ShortcutIdentityHash))
        {
            return DesktopEventReason.SourceChanged;
        }

        if (entry.SourceContentHash is not { Length: 32 }
            || scheduled.AutoParkingContentHash is not { Length: 32 }
            || !scheduled.AutoParkingContentHash.AsSpan().SequenceEqual(entry.SourceContentHash))
        {
            return DesktopEventReason.SourceChanged;
        }

        return FindMatchingParkedRule(shortcuts, entry) is null
            ? DesktopEventReason.MatchingParkedRuleUnavailable
            : DesktopEventReason.None;
    }

    private static bool ShouldRecordDeferredIdentity(IEnumerable<DesktopEvent> events, Guid shortcutId)
    {
        DesktopEvent? lastShortcutEvent = events.LastOrDefault(item => item.ShortcutId == shortcutId);
        return lastShortcutEvent is not
        {
            Kind: DesktopEventKind.AutoParkingDeferred,
            Reason: DesktopEventReason.IdentityUnavailable,
        };
    }

    private static DesktopEvent CreateActivityEvent(
        TrackedShortcut shortcut,
        DateTimeOffset timestampUtc,
        DesktopEventKind kind,
        DesktopEventOutcome outcome,
        DesktopEventReason reason,
        DesktopActivityAction? action,
        Guid? relatedShortcutId = null)
    {
        return new DesktopEvent(
            shortcut.Name,
            shortcut.OriginalPath,
            timestampUtc,
            kind,
            outcome,
            reason,
            action,
            null,
            shortcut.Status,
            shortcut.RootKind,
            shortcut.Id,
            relatedShortcutId);
    }

    private static TrackedShortcut? FindActiveShortcut(
        IEnumerable<TrackedShortcut> shortcuts,
        DesktopInventoryEntry entry)
    {
        return shortcuts.FirstOrDefault(shortcut =>
            shortcut.RootKind == entry.RootKind
                && PathsEqual(shortcut.RootPath, entry.RootPath)
                && (shortcut.Status != ShortcutStatus.Parked
                        && shortcut.Operation != ShortcutOperation.Restoring
                        && PathsEqual(shortcut.OriginalPath, entry.Path)
                    || shortcut.Operation == ShortcutOperation.Restoring
                        && PathsEqual(
                            Path.Combine(shortcut.RootPath, shortcut.TargetName ?? shortcut.Name),
                            entry.Path)
                    || shortcut.Operation == ShortcutOperation.Renaming
                        && shortcut.Status != ShortcutStatus.Parked
                        && PathsEqual(
                            Path.Combine(shortcut.RootPath, shortcut.TargetName!),
                            entry.Path))
            || shortcut.Operation == ShortcutOperation.Moving
                && shortcut.TargetRootKind == entry.RootKind
                && PathsEqual(shortcut.TargetRootPath!, entry.RootPath)
                && PathsEqual(
                    Path.Combine(shortcut.TargetRootPath!, shortcut.TargetName ?? shortcut.Name),
                    entry.Path));
    }

    private static bool IsUnresolvedOperationTarget(
        IEnumerable<TrackedShortcut> shortcuts,
        DesktopInventoryEntry entry)
    {
        return shortcuts.Any(shortcut => shortcut.Operation switch
        {
            ShortcutOperation.Creating =>
                shortcut.RootKind == entry.RootKind
                    && PathsEqual(shortcut.RootPath, entry.RootPath)
                    && PathsEqual(shortcut.OriginalPath, entry.Path),
            ShortcutOperation.Restoring =>
                shortcut.RootKind == entry.RootKind
                    && PathsEqual(shortcut.RootPath, entry.RootPath)
                    && PathsEqual(
                        Path.Combine(shortcut.RootPath, shortcut.TargetName ?? shortcut.Name),
                        entry.Path),
            ShortcutOperation.Renaming when shortcut.Status != ShortcutStatus.Parked =>
                shortcut.RootKind == entry.RootKind
                    && PathsEqual(shortcut.RootPath, entry.RootPath)
                    && PathsEqual(Path.Combine(shortcut.RootPath, shortcut.TargetName!), entry.Path),
            ShortcutOperation.Moving =>
                shortcut.TargetRootKind == entry.RootKind
                    && PathsEqual(shortcut.TargetRootPath!, entry.RootPath)
                    && PathsEqual(
                        Path.Combine(shortcut.TargetRootPath!, shortcut.TargetName ?? shortcut.Name),
                        entry.Path),
            _ => false,
        });
    }

    private static bool IsValidEntry(DesktopRootSnapshot rootSnapshot, DesktopInventoryEntry entry)
    {
        return entry.RootKind == rootSnapshot.RootKind
            && PathsEqual(entry.RootPath, rootSnapshot.RootPath)
            && DesktopCandidatePolicy.IsValidWindowsFileName(entry.Name)
            && PathsEqual(Path.GetFileName(entry.Path), entry.Name)
            && DesktopCandidatePolicy.IsDirectChildOf(rootSnapshot.RootPath, entry.Path)
            && DesktopEntryClassifier.Classify(entry.Name) == entry.Kind;
    }

    private static bool PathsEqual(string left, string right)
    {
        return string.Equals(left, right, GetPathComparison());
    }

    private static StringComparer GetPathComparer()
    {
        return OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    }

    private static StringComparison GetPathComparison()
    {
        return OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    }
}
