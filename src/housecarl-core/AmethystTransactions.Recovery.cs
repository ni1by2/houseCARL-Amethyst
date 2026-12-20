namespace HousecarlCore;

public sealed partial class AmethystTransactionCoordinator
{
    /// <summary>Recover interrupted commits only when destination bytes exactly match the recorded old or new hash.</summary>
    AmethystTransactionOutcome Recover(AmethystTransactionJournal journal, AmethystTransactionLockSet locks)
    {
        var diagnostics = new List<string>();
        var interruptedUnitIds = journal.Artifacts.Where(a => a.State == "committing").Select(a => a.UnitId)
            .Concat(journal.Units.Where(u => u.State == AmethystUnitState.Committing).Select(u => u.Id))
            .ToHashSet(StringComparer.Ordinal);
        if (interruptedUnitIds.Count == 0)
        {
            if (journal.State == AmethystTransactionState.RecoveryRequired)
                return Outcome(false, "manual_resolution_required", journal,
                    ["No interrupted publication remains to restore. The recorded destination conflict is preserved; resolve it manually, then inspect the transaction again."],
                    ["manual_resolution"]);
            if (journal.State == AmethystTransactionState.Preparing && journal.Artifacts.Count == 0)
            {
                journal = journal with
                {
                    State = AmethystTransactionState.Aborted,
                    PendingDeployment = false,
                    SafeToRestartAmethyst = true,
                    RecoveryAction = null,
                    UpdatedUtc = DateTimeOffset.UtcNow,
                    Diagnostics = journal.Diagnostics.Append("The transaction stopped before it enrolled any output; no filesystem publication needed recovery.").ToArray()
                };
                WriteJournal(journal);
                WriteReceipt(journal);
                return Outcome(true, "recovered_no_publication", journal, [], AllowedActions(journal));
            }
            return Outcome(true, "nothing_to_recover", journal,
                ["No interrupted publication was found. Prepared and completed units remain unchanged."], AllowedActions(journal));
        }
        foreach (var artifact in journal.Artifacts.Where(a => interruptedUnitIds.Contains(a.UnitId) && (a.State is "committing" or "committed")).Reverse())
        {
            var (current, currentIdentity) = DestinationFingerprint(journal, artifact);
            if ((current == artifact.OriginalSha256 && currentIdentity == artifact.OriginalIdentity && artifact.OriginalExisted) || current is null && !artifact.OriginalExisted)
            {
                journal = UpdateArtifact(journal, artifact.Id, a => a with { State = "rolled_back" }, unitState: AmethystUnitState.RolledBack);
                continue;
            }
            var expectedCommitted = artifact.State == "committed" || artifact.CommittedIdentity is not null;
            if (!expectedCommitted || current != artifact.CommittedSha256 || currentIdentity != artifact.CommittedIdentity)
            {
                journal = MarkRecoveryRequired(journal, $"destination '{artifact.Destination}' matches neither recorded old nor new bytes; external content was preserved");
                diagnostics.Add("Destination differs from the recorded original and prepared hashes; no bytes were changed.");
                return Outcome(false, "external_conflict", journal, diagnostics, ["manual_resolution"]);
            }
            RestoreOriginal(journal.Id, artifact,
                expectedCommitted ? artifact.CommittedSha256 : artifact.PreparedSha256,
                expectedCommitted ? artifact.CommittedIdentity : null);
            journal = UpdateArtifact(journal, artifact.Id, a => a with { State = "rolled_back" }, unitState: AmethystUnitState.RolledBack);
        }
        // An interrupted unit is atomic: prepared siblings must not remain resumable after its
        // published siblings were recovered, or a paired asset could later be published alone.
        journal = journal with
        {
            Artifacts = journal.Artifacts.Select(a => interruptedUnitIds.Contains(a.UnitId) && a.State == "prepared"
                ? a with { State = "abandoned" } : a).ToArray(),
            Units = journal.Units.Select(u => interruptedUnitIds.Contains(u.Id)
                ? u with { State = AmethystUnitState.RolledBack } : u).ToArray(),
            UpdatedUtc = DateTimeOffset.UtcNow
        };
        WriteJournal(journal);
        CleanupTransactionCreatedParents(journal, journal.Artifacts.Where(a => interruptedUnitIds.Contains(a.UnitId)));
        journal = journal with
        {
            UpdatedUtc = DateTimeOffset.UtcNow,
            State = journal.Artifacts.Any(a => a.State == "committed") ? AmethystTransactionState.Partial : AmethystTransactionState.RolledBack,
            SafeToRestartAmethyst = false,
            RecoveryAction = null
        };
        WriteJournal(journal);
        WriteReceipt(journal);
        return Outcome(true, "recovered", journal, diagnostics, AllowedActions(journal));
    }

    /// <summary>Roll back completed items in reverse order, refusing any destination changed since commit.</summary>
    AmethystTransactionOutcome Rollback(AmethystTransactionJournal journal, AmethystTransactionLockSet locks)
    {
        var diagnostics = new List<string>();
        foreach (var artifact in journal.Artifacts.Where(a => a.State == "committed").Reverse())
        {
            var (current, currentIdentity) = DestinationFingerprint(journal, artifact);
            if (current != artifact.CommittedSha256 || currentIdentity != artifact.CommittedIdentity)
            {
                journal = MarkRecoveryRequired(journal, $"destination '{artifact.Destination}' changed after commit; external content was preserved");
                return Outcome(false, "external_conflict", journal,
                    ["Destination content changed after this transaction. No external bytes were overwritten."], ["manual_resolution"]);
            }
            RestoreOriginal(journal.Id, artifact, artifact.CommittedSha256, artifact.CommittedIdentity);
            journal = UpdateArtifact(journal, artifact.Id, a => a with { State = "rolled_back" }, unitState: AmethystUnitState.RolledBack);
        }
        CleanupTransactionCreatedParents(journal, journal.Artifacts);
        journal = journal with
        {
            UpdatedUtc = DateTimeOffset.UtcNow,
            State = AmethystTransactionState.RolledBack,
            PendingDeployment = false,
            SafeToRestartAmethyst = false,
            RecoveryAction = null
        };
        WriteJournal(journal);
        WriteReceipt(journal);
        return Outcome(true, "rolled_back", journal, diagnostics, ["refresh_amethyst", "redeploy_if_needed"]);
    }

    /// <summary>Resume only already-prepared remaining artifacts; never rerun source transformations.</summary>
    AmethystTransactionOutcome Resume(AmethystTransactionJournal journal, AmethystTransactionLockSet locks)
    {
        if (journal.State is not (AmethystTransactionState.Partial or AmethystTransactionState.Prepared or AmethystTransactionState.RecoveryRequired))
            return Outcome(false, "invalid_transition", journal, ["This transaction has no prepared remaining units to resume."], AllowedActions(journal));
        var resumableUnits = journal.Units.Where(u => u.State == AmethystUnitState.Prepared).Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        var remaining = journal.Artifacts.Where(a => a.State == "prepared" && resumableUnits.Contains(a.UnitId)).ToArray();
        if (remaining.Length == 0)
            return Outcome(false, "invalid_transition", journal, ["No recorded prepared artifact remains to resume."], AllowedActions(journal));
        var diagnostics = new List<string>();
        var failed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var artifact in remaining)
        {
            journal = ReadJournal(journal.Id);
            var unit = journal.Units.Single(u => u.Id == artifact.UnitId);
            if (failed.Contains(unit.Id))
                continue;
            if ((unit.DependsOn ?? []).Any(failed.Contains))
            {
                failed.Add(unit.Id);
                var reason = "a required dependency failed earlier in this transaction";
                journal = journal with
                {
                    UpdatedUtc = DateTimeOffset.UtcNow,
                    State = AmethystTransactionState.Partial,
                    SafeToRestartAmethyst = false,
                    Units = journal.Units.Select(u => u.Id == unit.Id ? u with { State = AmethystUnitState.Failed, Diagnostic = reason } : u).ToArray(),
                    FailedUnits = journal.FailedUnits.Append(unit.Id).Distinct(StringComparer.Ordinal).ToArray(),
                    Diagnostics = journal.Diagnostics.Append($"Unit '{unit.Id}' skipped: {reason}.").ToArray()
                };
                WriteJournal(journal);
                continue;
            }
            try { journal = Publish(journal.Id, artifact.Id, locks); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                journal = ReadJournal(journal.Id);
                var current = journal.Artifacts.Single(a => a.Id == artifact.Id);
                if (current.State == "committed") continue; // the response was lost after the durable commit
                if (current.State == "committing")
                {
                    var recovered = Recover(journal, locks);
                    journal = ReadJournal(journal.Id);
                    if (recovered.Code == "external_conflict") return recovered;
                }
                failed.Add(unit.Id);
                diagnostics.Add($"Unit '{unit.Id}' stopped: {ex.Message}");
                journal = journal with
                {
                    UpdatedUtc = DateTimeOffset.UtcNow,
                    State = AmethystTransactionState.Partial,
                    SafeToRestartAmethyst = false,
                    Units = journal.Units.Select(u => u.Id == unit.Id || (u.DependsOn ?? []).Any(failed.Contains)
                        ? u with { State = AmethystUnitState.Failed, Diagnostic = ex.Message } : u).ToArray(),
                    FailedUnits = journal.FailedUnits.Append(unit.Id).Distinct(StringComparer.Ordinal).ToArray(),
                    Diagnostics = journal.Diagnostics.Append(ex.Message).ToArray()
                };
                WriteJournal(journal);
            }
        }
        if (failed.Count > 0)
        {
            journal = ReadJournal(journal.Id) with { State = AmethystTransactionState.Partial, SafeToRestartAmethyst = false,
                FailedUnits = journal.FailedUnits.Concat(failed).Distinct(StringComparer.Ordinal).ToArray(), UpdatedUtc = DateTimeOffset.UtcNow };
            WriteJournal(journal);
            return Outcome(false, "partial_failure", journal, diagnostics, AllowedActions(journal));
        }
        return Outcome(true, "resumed", journal, [], AllowedActions(journal));
    }
}
