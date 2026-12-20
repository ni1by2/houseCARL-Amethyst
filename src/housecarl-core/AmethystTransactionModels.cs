namespace HousecarlCore;

public enum AmethystTransactionState
{
    Preparing, Prepared, Committing, Completed, PendingDeployment, Partial,
    RecoveryRequired, Verified, RolledBack, Aborted
}

/// <summary>One independently recoverable operation unit.</summary>
public enum AmethystUnitState { Prepared, Committing, Completed, Failed, RolledBack, RecoveryRequired }

/// <summary>Action requested through the staging management surface.</summary>
public enum AmethystTransactionAction { Verify, Recover, Resume, Rollback }

/// <summary>Typed refusal when Amethyst holds its own catalog lock.</summary>
public sealed class AmethystManagerCloseRequiredException(string message) : IOException(message)
{
    public string Code => "manager_close_required";
}

/// <summary>Typed refusal when the installed manager exposes no usable native lock contract.</summary>
public sealed class AmethystLockContractException(string message) : IOException(message)
{
    public string Code => "manager_lock_contract_unavailable";
}

/// <summary>Request context captured before a transaction may publish bytes.</summary>
public sealed record AmethystTransactionRequest(
    string Operation,
    string GameId,
    string ProfileId,
    string ManifestPath,
    string LibraryPath,
    string ManagerLockPath,
    long SnapshotGeneration,
    ulong InventoryGeneration,
    string ProducerContract,
    string RequestSha256,
    IReadOnlyList<AmethystTransactionUnit> Units,
    IReadOnlyList<string>? InputSha256 = null,
    IReadOnlyList<string>? ConsentScope = null,
    IReadOnlyList<string>? ToolVersions = null,
    bool Managed = true,
    bool ImmediateVisibility = false);

/// <summary>An ordered recovery unit with explicit dependencies and optional resume metadata.</summary>
public sealed record AmethystTransactionUnit(
    string Id,
    IReadOnlyList<string>? DependsOn = null,
    string? SourceRecord = null,
    string? RemapJson = null,
    AmethystUnitState State = AmethystUnitState.Prepared,
    string? Diagnostic = null);

/// <summary>One enrolled artifact and its expected old, prepared and committed identities.</summary>
public sealed record AmethystTransactionArtifact(
    string Id,
    string UnitId,
    string Role,
    string Destination,
    bool OriginalExisted,
    string? OriginalIdentity,
    string? OriginalSha256,
    string? PayloadRelativePath,
    string? BackupRelativePath,
    long PreparedSize,
    string? PreparedSha256,
    string? CommittedIdentity = null,
    string? CommittedSha256 = null,
    string State = "prepared",
    IReadOnlyList<string>? MissingParentDirectories = null,
    IReadOnlyDictionary<string, string>? CreatedParentIdentities = null);

/// <summary>Persisted deployment facts; pending is not equivalent to verified.</summary>
public sealed record AmethystTransactionVisibility(
    string Destination,
    string? LinkMode,
    bool Immediate,
    bool Pending,
    bool Verified,
    string? Evidence);

/// <summary>Schema-versioned durable journal. Paths and private payload metadata stay in the owner-only state directory.</summary>
public sealed record AmethystTransactionJournal(
    int SchemaVersion,
    string Id,
    string Operation,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    string RequestSha256,
    string GameId,
    string ProfileId,
    string ManifestPath,
    string LibraryPath,
    string LibraryIdentity,
    string ManagerLockPath,
    long SnapshotGeneration,
    ulong InventoryGeneration,
    string ProducerContract,
    IReadOnlyList<string> InputSha256,
    IReadOnlyList<string> ConsentScope,
    IReadOnlyList<string> ToolVersions,
    IReadOnlyList<AmethystTransactionUnit> Units,
    IReadOnlyList<AmethystTransactionArtifact> Artifacts,
    IReadOnlyList<AmethystTransactionVisibility> Visibility,
    IReadOnlyList<string> SuccessfulUnits,
    IReadOnlyList<string> FailedUnits,
    IReadOnlyList<string> SkippedUnits,
    IReadOnlyList<string> Diagnostics,
    AmethystTransactionState State,
    bool PendingDeployment,
    bool ImmediateVisibility,
    bool SafeToRestartAmethyst,
    string? RecoveryAction,
    bool Managed = true,
    IReadOnlyList<string>? RequiredProfileIds = null,
    IReadOnlyList<string>? VerifiedProfileIds = null);

/// <summary>One status entry. Corrupt/unknown journals remain visible and are never deleted by listing.</summary>
public sealed record AmethystTransactionStatus(
    string Id,
    string State,
    string Operation,
    DateTimeOffset? UpdatedUtc,
    bool PendingDeployment,
    bool SafeToRestartAmethyst,
    IReadOnlyList<string> NextActions,
    string? Diagnostic = null);

/// <summary>Action result with typed state and no implicit replay.</summary>
public sealed record AmethystTransactionOutcome(
    bool Success,
    string Code,
    string TransactionId,
    string State,
    bool PendingDeployment,
    bool ImmediateVisibility,
    bool SafeToRestartAmethyst,
    IReadOnlyList<AmethystTransactionArtifact> Items,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<string> NextActions);
