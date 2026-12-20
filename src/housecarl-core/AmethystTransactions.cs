using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HousecarlCore;

/// <summary>
/// Amethyst transaction storage, write-ahead journal and Linux advisory lock coordinator.
/// It is independent of MCP and never opens Amethyst's live SQLite catalog.
/// </summary>
public sealed partial class AmethystTransactionCoordinator
{
    const int JournalSchema = 1;
    static readonly JsonSerializerOptions Json = CreateJsonOptions();
    readonly string _root;
    readonly Action<string>? _fault;
    readonly Func<string, AmethystSavedSnapshot> _snapshotCapture;

    static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions { WriteIndented = true, PropertyNameCaseInsensitive = false };
        options.Converters.Add(new JsonStringEnumConverter<AmethystTransactionState>(JsonNamingPolicy.SnakeCaseLower));
        options.Converters.Add(new JsonStringEnumConverter<AmethystUnitState>(JsonNamingPolicy.SnakeCaseLower));
        return options;
    }

    /// <summary>Create a coordinator at an explicit state root; the default uses XDG_STATE_HOME.</summary>
    public AmethystTransactionCoordinator(string? stateRoot = null, Action<string>? faultInjector = null)
        : this(stateRoot, faultInjector, AmethystSavedSnapshot.Capture)
    { }

    internal AmethystTransactionCoordinator(string? stateRoot, Action<string>? faultInjector,
        Func<string, AmethystSavedSnapshot> snapshotCapture)
    {
        _root = Path.GetFullPath(stateRoot ?? DefaultStateRoot());
        _fault = faultInjector;
        _snapshotCapture = snapshotCapture;
    }

    /// <summary>State directory used for journals and receipts.</summary>
    public string StateRoot => _root;

    /// <summary>Default durable state root, independent of the installed program directory.</summary>
    public static string DefaultStateRoot()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        string basePath;
        if (!string.IsNullOrWhiteSpace(xdg))
        {
            if (!Path.IsPathFullyQualified(xdg)) throw new IOException("XDG_STATE_HOME must be an absolute path for Amethyst transaction storage");
            basePath = xdg;
        }
        else
        {
            basePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(basePath)) throw new IOException("cannot determine the user's home directory for Amethyst transaction storage");
            basePath = Path.Combine(basePath, ".local", "state");
        }
        return Path.Combine(basePath, "housecarl-amethyst");
    }

    /// <summary>Acquire the shared-library lock first, then Amethyst's existing native filegraph.lock.</summary>
    public AmethystTransactionLockSet AcquireWriteLocks(string libraryPath, string managerLockPath, TimeSpan? timeout = null)
    {
        EnsurePrivateDirectory(_root);
        return AmethystTransactionLockSet.Acquire(_root, libraryPath, managerLockPath, timeout ?? TimeSpan.FromSeconds(2));
    }

    /// <summary>Acquire only houseCARL's shared-library lock for an explicitly external export destination.</summary>
    public AmethystTransactionLockSet AcquireExternalWriteLock(string libraryPath, TimeSpan? timeout = null)
    {
        EnsurePrivateDirectory(_root);
        return AmethystTransactionLockSet.AcquireExternal(_root, libraryPath, timeout ?? TimeSpan.FromSeconds(2));
    }

    /// <summary>Create a private transaction directory and durably persist its initial journal before any output is allowed.</summary>
    public AmethystTransactionJournal Begin(AmethystTransactionRequest request)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Amethyst transaction coordination currently requires Linux advisory locks");
        ValidateRequest(request);
        EnsurePrivateDirectory(_root);
        var id = Guid.NewGuid().ToString("N");
        using (var state = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(_root))
        {
            LinuxAnchoredFileSystem.CreateDirectories(state, "transactions");
            using var transactions = LinuxAnchoredFileSystem.OpenRelativeDirectory(state, "transactions");
            LinuxAnchoredFileSystem.TryMkdirAt(transactions, id, 0x1c0);
            using var tx = LinuxAnchoredFileSystem.OpenDirectoryAt(transactions, id);
            LinuxAnchoredFileSystem.SetMode(tx, 0x1c0);
            LinuxAnchoredFileSystem.CreateDirectories(tx, "payloads");
            LinuxAnchoredFileSystem.CreateDirectories(tx, "backups");
            LinuxAnchoredFileSystem.Sync(transactions);
        }
        var library = LinuxFileIdentity.Canonical(request.LibraryPath);
        var now = DateTimeOffset.UtcNow;
        var units = request.Units.Select(u => u with { DependsOn = u.DependsOn ?? [] }).ToArray();
        var journal = new AmethystTransactionJournal(JournalSchema, id, request.Operation, now, now,
            request.RequestSha256.ToLowerInvariant(), request.GameId, request.ProfileId,
            Path.GetFullPath(request.ManifestPath), library, StableIdentityString(LinuxFileIdentity.Of(library)), Path.GetFullPath(request.ManagerLockPath),
            request.SnapshotGeneration, request.InventoryGeneration, request.ProducerContract,
            request.InputSha256 ?? [], request.ConsentScope ?? [], request.ToolVersions ?? [], units, [],
            [], [], [], [], [], AmethystTransactionState.Preparing, request.Managed, request.ImmediateVisibility,
            false, null, request.Managed);
        WriteJournal(journal);
        _fault?.Invoke("after_begin_journal");
        return journal;
    }

    /// <summary>Stream prepared bytes into private storage, independently copy an existing destination, and journal both hashes.</summary>
    public AmethystTransactionArtifact PrepareArtifact(string transactionId, string unitId, string destination,
        string role, Stream preparedContents, string allowedRoot)
    {
        var journal = ReadJournal(transactionId);
        RequireWritable(journal);
        if (!journal.Units.Any(u => u.Id == unitId)) throw new InvalidOperationException($"transaction unit '{unitId}' is not in the journal");
        var root = LinuxFileIdentity.Canonical(allowedRoot);
        if (journal.Managed && !IsWithin(root, journal.LibraryPath)) throw new IOException("transaction allowed root is outside the enrolled Amethyst library");
        if (!journal.Managed && root != journal.LibraryPath) throw new IOException("external transaction allowed root must equal its enrolled destination root");
        var target = ValidateDestination(destination, root, allowMissingLeaf: true);
        if (journal.Artifacts.Any(a => StringComparer.OrdinalIgnoreCase.Equals(a.Destination, target)))
            throw new InvalidOperationException("transaction contains a duplicate artifact destination");

        var artifactId = Guid.NewGuid().ToString("N");
        var payloadRel = $"payloads/{artifactId}.bin";
        var (size, hash) = WritePrivateArtifact(transactionId, payloadRel, preparedContents);
        _fault?.Invoke("after_payload_flush");

        var missingParents = MissingParentDirectories(journal, target);
        using var anchoredDestination = missingParents.Count == 0
            ? OpenDestinationParent(journal, target, createParents: false)
            : null;
        var original = anchoredDestination is null
            ? new SafeFileHandle(new IntPtr(-1), ownsHandle: true)
            : LinuxAnchoredFileSystem.TryOpenFileAt(anchoredDestination.Parent, anchoredDestination.Leaf);
        var exists = !original.IsInvalid;
        string? originalIdentity = null, originalHash = null, backupRel = null;
        if (exists)
        {
            var identity = LinuxAnchoredFileSystem.Identity(original);
            originalIdentity = IdentityString(identity);
            originalHash = LinuxAnchoredFileSystem.Hash(original);
            backupRel = $"backups/{artifactId}.bak";
            using (var source = LinuxAnchoredFileSystem.Stream(original, FileAccess.Read))
                _ = WritePrivateArtifact(transactionId, backupRel, source);
            if (HashPrivateArtifact(transactionId, backupRel) != originalHash ||
                IdentityString(LinuxAnchoredFileSystem.Identity(original)) != originalIdentity)
                throw new IOException("transaction recovery copy did not match the original destination");
        }
        var artifact = new AmethystTransactionArtifact(artifactId, unitId, role, target, exists,
            originalIdentity, originalHash, payloadRel, backupRel, size, hash,
            MissingParentDirectories: missingParents);
        var next = journal with
        {
            UpdatedUtc = DateTimeOffset.UtcNow,
            State = AmethystTransactionState.Prepared,
            Units = journal.Units.Select(u => u.Id == unitId ? u with { State = AmethystUnitState.Prepared } : u).ToArray(),
            Artifacts = journal.Artifacts.Append(artifact).ToArray(),
            SafeToRestartAmethyst = true
        };
        WriteJournal(next);
        _fault?.Invoke("after_prepared_journal");
        return artifact;
    }

    /// <summary>Persist an independently refused producer unit that never enrolled filesystem effects.</summary>
    public AmethystTransactionJournal FailUnit(string transactionId, string unitId, string diagnostic)
    {
        var journal = ReadJournal(transactionId);
        RequireWritable(journal);
        var unit = journal.Units.SingleOrDefault(u => u.Id == unitId)
            ?? throw new InvalidOperationException($"transaction unit '{unitId}' is not in the journal");
        if (unit.State == AmethystUnitState.Failed) return journal;
        if (unit.State != AmethystUnitState.Prepared)
            throw new InvalidOperationException($"transaction unit '{unitId}' cannot be failed from state '{unit.State}'");
        var enrolled = journal.Artifacts.Where(a => a.UnitId == unitId).ToArray();
        if (enrolled.Any(a => a.State != "prepared"))
            throw new InvalidOperationException($"transaction unit '{unitId}' has publication in progress and cannot be marked as a producer refusal");
        var updated = journal with
        {
            Artifacts = journal.Artifacts.Select(a => a.UnitId == unitId ? a with { State = "abandoned" } : a).ToArray(),
            Units = journal.Units.Select(u => u.Id == unitId ? u with { State = AmethystUnitState.Failed, Diagnostic = diagnostic } : u).ToArray(),
            FailedUnits = journal.FailedUnits.Append(unitId).Distinct(StringComparer.Ordinal).ToArray(),
            Diagnostics = journal.Diagnostics.Append($"{unitId}: {diagnostic}").ToArray(),
            UpdatedUtc = DateTimeOffset.UtcNow
        };
        if (updated.Units.All(u => u.State is AmethystUnitState.Completed or AmethystUnitState.Failed))
            updated = updated with { State = AmethystTransactionState.Partial };
        WriteJournal(updated);
        return updated;
    }

    /// <summary>Publish one enrolled artifact through a unique same-directory file after rechecking the old destination.</summary>
    public AmethystTransactionJournal Publish(string transactionId, string artifactId, AmethystTransactionLockSet locks)
    {
        var journal = ReadJournal(transactionId);
        locks.RequireFor(journal.LibraryPath, journal.ManagerLockPath, journal.Managed);
        RequireWritable(journal);
        var artifact = journal.Artifacts.SingleOrDefault(a => a.Id == artifactId)
            ?? throw new InvalidOperationException("transaction artifact is not enrolled");
        if (artifact.State == "committed") return journal;
        if (artifact.State != "prepared") throw new InvalidOperationException($"artifact transition {artifact.State} → committing is not allowed");
        var unit = journal.Units.Single(u => u.Id == artifact.UnitId);
        foreach (var dependency in unit.DependsOn ?? [])
            if (!journal.Units.Any(u => u.Id == dependency && u.State == AmethystUnitState.Completed))
                throw new InvalidOperationException($"unit '{unit.Id}' is waiting for dependency '{dependency}'");

        journal = UpdateArtifact(journal, artifactId, a => a with { State = "committing" },
            state: AmethystTransactionState.Committing,
            unitState: AmethystUnitState.Committing,
            diagnostic: null);
        journal = journal with { SafeToRestartAmethyst = false, UpdatedUtc = DateTimeOffset.UtcNow };
        WriteJournal(journal);
        _fault?.Invoke("after_committing_journal");
        var target = artifact.Destination;
        ValidateDestination(target, journal.LibraryPath, allowMissingLeaf: true);
        using var destination = OpenDestinationParent(journal, target, createParents: true);
        if (destination.CreatedParentIdentities.Count > 0)
        {
            journal = UpdateArtifact(journal, artifactId, a => a with { CreatedParentIdentities = destination.CreatedParentIdentities });
            artifact = journal.Artifacts.Single(a => a.Id == artifactId);
        }
        VerifyOriginalUnchanged(artifact, destination.Parent, destination.Leaf);
        _fault?.Invoke("after_destination_parent_open");
        using (var reopened = OpenDestinationParent(journal, target, createParents: false))
            if (LinuxAnchoredFileSystem.Identity(destination.Parent) != LinuxAnchoredFileSystem.Identity(reopened.Parent))
                throw new IOException("destination parent was replaced after it was anchored; no publication occurred");
        var sibling = $".housecarl-{journal.Id}-{artifact.Id}-{Guid.NewGuid():N}.tmp";
        using (var payload = OpenPrivateArtifact(transactionId, artifact.PayloadRelativePath!))
        using (var input = LinuxAnchoredFileSystem.Stream(payload, FileAccess.Read))
        using (var outputHandle = LinuxAnchoredFileSystem.OpenFileAt(destination.Parent, sibling, write: true, createNew: true))
        using (var output = LinuxAnchoredFileSystem.Stream(outputHandle, FileAccess.Write))
        { input.CopyTo(output); output.Flush(true); LinuxAnchoredFileSystem.Sync(outputHandle); }
        using (var staged = LinuxAnchoredFileSystem.OpenFileAt(destination.Parent, sibling))
        {
            var stagedHash = LinuxAnchoredFileSystem.Hash(staged);
            if (stagedHash != artifact.PreparedSha256) throw new IOException("publication staging file does not match the prepared payload");
            var stagedIdentity = IdentityString(LinuxAnchoredFileSystem.Identity(staged));
            journal = UpdateArtifact(journal, artifactId, a => a with { CommittedIdentity = stagedIdentity, CommittedSha256 = stagedHash });
            artifact = journal.Artifacts.Single(a => a.Id == artifactId);
        }
        VerifyOriginalUnchanged(artifact, destination.Parent, destination.Leaf);
        _fault?.Invoke("after_final_destination_check");
        MidCallChange.BeforeCommit();
        EnsureDestinationParentStillAnchored(journal, target, destination.Parent);
        if (artifact.OriginalExisted)
        {
            LinuxAnchoredFileSystem.Exchange(destination.Parent, sibling, destination.Leaf);
            using var old = LinuxAnchoredFileSystem.OpenFileAt(destination.Parent, sibling);
            if (IdentityString(LinuxAnchoredFileSystem.Identity(old)) != artifact.OriginalIdentity || LinuxAnchoredFileSystem.Hash(old) != artifact.OriginalSha256)
            {
                LinuxAnchoredFileSystem.Exchange(destination.Parent, sibling, destination.Leaf);
                LinuxAnchoredFileSystem.Unlink(destination.Parent, sibling);
                throw new IOException("destination changed at publication; external content was preserved");
            }
            MidCallChange.AfterCommit(target);
            LinuxAnchoredFileSystem.Unlink(destination.Parent, sibling);
        }
        else
        {
            LinuxAnchoredFileSystem.Rename(destination.Parent, sibling, destination.Parent, destination.Leaf, noReplace: true);
            MidCallChange.AfterCommit(target);
        }
        LinuxAnchoredFileSystem.Sync(destination.Parent);
        using var committed = LinuxAnchoredFileSystem.OpenFileAt(destination.Parent, destination.Leaf);
        var committedIdentity = LinuxAnchoredFileSystem.Identity(committed);
        var committedHash = LinuxAnchoredFileSystem.Hash(committed);
        if (committedHash != artifact.PreparedSha256 || IdentityString(committedIdentity) != artifact.CommittedIdentity)
            return MarkRecoveryRequired(journal, $"published destination '{target}' does not match the prepared bytes");
        _fault?.Invoke("after_publish");

        journal = UpdateArtifact(journal, artifactId, a => a with
        {
            State = "committed", CommittedIdentity = IdentityString(committedIdentity), CommittedSha256 = committedHash
        });
        if (journal.Artifacts.Where(a => a.UnitId == artifact.UnitId).All(a => a.State == "committed"))
        {
            journal = journal with
            {
                Units = journal.Units.Select(u => u.Id == artifact.UnitId ? u with { State = AmethystUnitState.Completed } : u).ToArray(),
                SuccessfulUnits = journal.SuccessfulUnits.Append(artifact.UnitId).Distinct(StringComparer.Ordinal).ToArray(),
                UpdatedUtc = DateTimeOffset.UtcNow
            };
            WriteJournal(journal);
        }
        var allDone = journal.Units.All(u => u.State is AmethystUnitState.Completed or AmethystUnitState.Failed);
        if (allDone)
        {
            var hasFailures = journal.Units.Any(u => u.State == AmethystUnitState.Failed);
            journal = journal with
            {
                State = hasFailures ? AmethystTransactionState.Partial
                    : journal.PendingDeployment ? AmethystTransactionState.PendingDeployment : AmethystTransactionState.Completed,
                UpdatedUtc = DateTimeOffset.UtcNow,
                SafeToRestartAmethyst = false,
                SuccessfulUnits = journal.Units.Where(u => u.State == AmethystUnitState.Completed).Select(u => u.Id).ToArray()
            };
            WriteJournal(journal);
            WriteReceipt(journal);
            _fault?.Invoke("after_completed_journal");
        }
        else
        {
            // Completed units are durable independently; later prepared units are not an interrupted commit.
            journal = journal with
            {
                State = journal.Units.Any(u => u.State == AmethystUnitState.Failed)
                    ? AmethystTransactionState.Partial : AmethystTransactionState.Prepared,
                UpdatedUtc = DateTimeOffset.UtcNow
            };
            WriteJournal(journal);
        }
        return journal;
    }

    /// <summary>Inspect journals without changing them; corrupt and unknown schemas are surfaced in place.</summary>
    public IReadOnlyList<AmethystTransactionStatus> Status(string? transactionId = null)
    {
        var transactions = Path.Combine(_root, "transactions");
        if (!Directory.Exists(transactions)) return [];
        if (new DirectoryInfo(_root).LinkTarget is not null || new DirectoryInfo(transactions).LinkTarget is not null)
            throw new IOException("transaction state root is a symlink; preserve journals and inspect manually");
        IEnumerable<string> directories = Directory.EnumerateDirectories(transactions).OrderByDescending(Directory.GetLastWriteTimeUtc);
        if (transactionId is not null) directories = directories.Where(d => Path.GetFileName(d) == transactionId);
        var result = new List<AmethystTransactionStatus>();
        foreach (var directory in directories)
        {
            var id = Path.GetFileName(directory);
            try
            {
                if (new DirectoryInfo(directory).LinkTarget is not null)
                    throw new IOException("transaction directory is a symlink; preserve it and inspect manually");
                var journal = ReadJournal(id);
                result.Add(ToStatus(journal));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
            { result.Add(new(id, "corrupt", "unknown", null, false, false, [], ex.Message)); }
        }
        return result;
    }

    /// <summary>Small pending-work summary for the existing load-order status response.</summary>
    public IReadOnlyList<AmethystTransactionStatus> PendingSummary(int limit = 5)
    {
        if (limit is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(limit));
        return Status().Where(s => s.State == "corrupt" || s.State is "preparing" or "prepared" or "committing" or "pending_deployment" or "partial" or "recovery_required")
            .Take(limit).ToArray();
    }

    SafeFileHandle OpenPrivateArtifact(string transactionId, string relativePath)
    {
        ValidatePrivateRelativePath(relativePath, relativePath.StartsWith("payloads/", StringComparison.Ordinal) ? "payloads/" : "backups/");
        using var root = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(_root);
        using var tx = LinuxAnchoredFileSystem.OpenRelativeDirectory(root, $"transactions/{ParseId(transactionId)}");
        var parts = relativePath.Split('/');
        using var parent = LinuxAnchoredFileSystem.OpenRelativeDirectory(tx, parts[0]);
        return LinuxAnchoredFileSystem.OpenFileAt(parent, parts[1]);
    }

    string HashPrivateArtifact(string transactionId, string relativePath)
    {
        using var file = OpenPrivateArtifact(transactionId, relativePath);
        return LinuxAnchoredFileSystem.Hash(file);
    }

    (long Size, string Sha256) WritePrivateArtifact(string transactionId, string relativePath, Stream source)
    {
        ValidatePrivateRelativePath(relativePath, relativePath.StartsWith("payloads/", StringComparison.Ordinal) ? "payloads/" : "backups/");
        using var root = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(_root);
        using var tx = LinuxAnchoredFileSystem.OpenRelativeDirectory(root, $"transactions/{ParseId(transactionId)}");
        var parts = relativePath.Split('/');
        using var parent = LinuxAnchoredFileSystem.OpenRelativeDirectory(tx, parts[0]);
        using var file = LinuxAnchoredFileSystem.OpenFileAt(parent, parts[1], write: true, createNew: true);
        using var output = LinuxAnchoredFileSystem.Stream(file, FileAccess.Write);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024]; long size = 0; int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        { output.Write(buffer, 0, read); hash.AppendData(buffer, 0, read); size = checked(size + read); }
        output.Flush(true); LinuxAnchoredFileSystem.Sync(file); LinuxAnchoredFileSystem.Sync(parent);
        return (size, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }

    sealed class DestinationParent(SafeFileHandle parent, string leaf, IReadOnlyDictionary<string, string>? createdParentIdentities = null) : IDisposable
    {
        public SafeFileHandle Parent { get; } = parent;
        public string Leaf { get; } = leaf;
        public IReadOnlyDictionary<string, string> CreatedParentIdentities { get; } = createdParentIdentities ?? new Dictionary<string, string>();
        public void Dispose() => Parent.Dispose();
    }

    List<string> MissingParentDirectories(AmethystTransactionJournal journal, string destination)
    {
        var rootPath = journal.LibraryPath.TrimEnd(Path.DirectorySeparatorChar);
        var relative = Path.GetRelativePath(rootPath, destination);
        var parts = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1) return [];
        using var root = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(rootPath);
        if (StableIdentityString(LinuxAnchoredFileSystem.Identity(root)) != journal.LibraryIdentity)
            throw new IOException("enrolled library root identity changed; managed write refused");
        var missing = new List<string>();
        var parentParts = parts[..^1];
        for (var i = 1; i <= parentParts.Length; i++)
        {
            var prefix = string.Join('/', parentParts[..i]);
            using var opened = LinuxAnchoredFileSystem.TryOpenRelativeDirectory(root, prefix);
            if (!opened.IsInvalid) continue;
            for (var j = i; j <= parentParts.Length; j++)
                missing.Add(string.Join('/', parentParts[..j]));
            break;
        }
        return missing;
    }

    DestinationParent OpenDestinationParent(AmethystTransactionJournal journal, string destination, bool createParents)
    {
        var rootPath = journal.LibraryPath.TrimEnd(Path.DirectorySeparatorChar);
        var relative = Path.GetRelativePath(rootPath, destination);
        var parts = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p is "." or ".." || p.Contains('/'))) throw new IOException("unsafe enrolled destination path");
        var root = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(rootPath);
        try
        {
            if (StableIdentityString(LinuxAnchoredFileSystem.Identity(root)) != journal.LibraryIdentity)
                throw new IOException("enrolled library root identity changed; managed write refused");
            if (parts.Length > 1)
            {
                var parentRel = string.Join('/', parts[..^1]);
                SafeFileHandle parent;
                if (createParents)
                {
                    var created = LinuxAnchoredFileSystem.CreateDirectoriesTracked(root, parentRel);
                    parent = LinuxAnchoredFileSystem.OpenRelativeDirectory(root, parentRel);
                    var identities = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var createdPath in created)
                    {
                        using var createdDirectory = LinuxAnchoredFileSystem.OpenRelativeDirectory(root, createdPath);
                        identities[createdPath] = StableIdentityString(LinuxAnchoredFileSystem.Identity(createdDirectory));
                    }
                    root.Dispose();
                    return new DestinationParent(parent, parts[^1], identities);
                }
                else
                {
                    parent = LinuxAnchoredFileSystem.TryOpenRelativeDirectory(root, parentRel);
                    if (parent.IsInvalid)
                    { parent.Dispose(); throw new DirectoryNotFoundException("transaction destination parent is missing"); }
                }
                root.Dispose();
                return new DestinationParent(parent, parts[^1]);
            }
            return new DestinationParent(root, parts[^1]);
        }
        catch { root.Dispose(); throw; }
    }

    void EnsureDestinationParentStillAnchored(AmethystTransactionJournal journal, string destination, SafeFileHandle heldParent)
    {
        using var reopened = OpenDestinationParent(journal, destination, createParents: false);
        var held = LinuxAnchoredFileSystem.Identity(heldParent);
        var current = LinuxAnchoredFileSystem.Identity(reopened.Parent);
        if (held.DeviceMajor != current.DeviceMajor || held.DeviceMinor != current.DeviceMinor || held.Inode != current.Inode)
            throw new IOException("destination parent changed after it was anchored; managed write refused");
    }

    /// <summary>Manage one transaction. No wildcard, implicit replay, or automatic Amethyst/game process control.</summary>
    public AmethystTransactionOutcome Manage(string transactionId, AmethystTransactionAction action,
        bool confirmAmethystRedeploy = false, bool confirmLiveDeploymentChange = false)
    {
        var journal = ReadJournal(transactionId);
        var requested = action.ToString().ToLowerInvariant();
        if (!Enum.IsDefined(action) || !AllowedActions(journal).Contains(requested, StringComparer.Ordinal))
            return Outcome(false, "invalid_transition", journal, [$"Action '{requested}' is not valid for state '{StateName(journal.State)}'."], AllowedActions(journal));
        if (action == AmethystTransactionAction.Verify)
        {
            // Verification changes only the private journal, so it can run while Amethyst is open;
            // the shared houseCARL library lock still serializes it with another houseCARL call.
            using var verifyLock = AcquireExternalWriteLock(journal.LibraryPath);
            journal = ReadJournal(transactionId);
            return VerifyDeployment(journal);
        }
        using var locks = journal.Managed ? AcquireWriteLocks(journal.LibraryPath, journal.ManagerLockPath)
            : AcquireExternalWriteLock(journal.LibraryPath);
        journal = ReadJournal(transactionId);
        if (journal.ImmediateVisibility && !confirmLiveDeploymentChange)
            return Outcome(false, "live_deployment_confirmation_required", journal,
                ["This transaction may change bytes immediately visible through a deployed symlink."], ["confirm_live_deployment_change=true"]);
        if (action is AmethystTransactionAction.Rollback && journal.PendingDeployment && !confirmAmethystRedeploy)
            return Outcome(false, "amethyst_redeploy_confirmation_required", journal,
                ["Rolling back staged files may require a later Amethyst redeployment before the game view is safe."], ["confirm_amethyst_redeploy=true"]);

        var outcome = action switch
        {
            AmethystTransactionAction.Recover => Recover(journal, locks),
            AmethystTransactionAction.Rollback => Rollback(journal, locks),
            AmethystTransactionAction.Resume => Resume(journal, locks),
            _ => Outcome(false, "invalid_action", journal, ["Unsupported transaction action."], AllowedActions(journal))
        };
        if (outcome.Success && outcome.State is not "recovery_required")
        {
            var completed = ReadJournal(journal.Id) with { SafeToRestartAmethyst = true, UpdatedUtc = DateTimeOffset.UtcNow };
            WriteJournal(completed);
            return Outcome(true, outcome.Code, completed, outcome.Diagnostics, outcome.NextActions);
        }
        return outcome;
    }

    /// <summary>Verify committed outputs against a fresh Amethyst snapshot and the actual deployed winners.</summary>
    AmethystTransactionOutcome VerifyDeployment(AmethystTransactionJournal journal)
    {
        if (!journal.Managed)
            return Outcome(false, "external_output", journal,
                ["External exports are outside Amethyst deployment and cannot be marked deployed or verified."], ["inspect_external_output"]);
        if (journal.State is not (AmethystTransactionState.PendingDeployment or AmethystTransactionState.Completed))
            return Outcome(false, "invalid_transition", journal, ["Only a fully completed transaction can be deployment-verified."], AllowedActions(journal));
        try
        {
            var snapshot = _snapshotCapture(journal.ManifestPath);
            if (!string.Equals(Path.GetFullPath(snapshot.ModsDir), Path.GetFullPath(journal.LibraryPath), StringComparison.Ordinal))
                return Outcome(false, "profile_changed", journal,
                    ["Amethyst's selected profile uses a different staging library from this transaction; verification was not recorded."], ["select_transaction_profile", "refresh_amethyst"]);
            if (!snapshot.DeploymentIsActive)
                return Outcome(false, "deployment_pending", journal,
                    ["The selected Amethyst profile is not deployed. Refresh, enable and deploy it before verification."], ["refresh_amethyst", "deploy_amethyst"]);
            if (!snapshot.DeploymentTargetVerified)
                return Outcome(false, "deployment_not_current", journal,
                    ["Amethyst's native committed deployment evidence does not match the selected saved generation."], ["refresh_amethyst", "deploy_amethyst"]);
            var requiredProfiles = snapshot.SharedLibraryProfileDirs.Order(StringComparer.Ordinal).ToArray();
            if (!requiredProfiles.Contains(Path.GetFullPath(snapshot.ProfileDir), StringComparer.Ordinal))
                return Outcome(false, "profile_changed", journal,
                    ["The selected profile does not belong to the saved set of profiles that use this staging library."], ["select_profile_using_library"]);
            var priorRequired = journal.RequiredProfileIds ?? [];
            var priorVerified = journal.VerifiedProfileIds ?? [];
            if (priorRequired.Count > 0 && priorRequired.Except(requiredProfiles, StringComparer.Ordinal).Any())
                return Outcome(false, "shared_profile_set_changed", journal,
                    ["A profile previously covered by this transaction no longer exists or no longer uses the shared library. Retained recovery data requires manual review before changing the verification set."], ["inspect_shared_profiles", "keep_recovery_data"]);
            var verifiedProfiles = priorVerified.Intersect(requiredProfiles, StringComparer.Ordinal).Append(Path.GetFullPath(snapshot.ProfileDir))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

            var evidence = new List<AmethystTransactionVisibility>();
            var verifiedFiles = new List<(string Source, string Destination, LinuxFileIdentity SourceStamp,
                LinuxFileIdentity DestinationStamp, string ExpectedHash)>();
            var failures = new List<string>();
            var owningProfile = string.Equals(Path.GetFullPath(snapshot.ProfileDir), Path.GetFullPath(journal.ProfileId), StringComparison.Ordinal);
            foreach (var artifact in journal.Artifacts.Where(a => a.State == "committed"))
            {
                if (artifact.Role.Equals("owner_metadata", StringComparison.OrdinalIgnoreCase)) continue;
                var source = Path.GetFullPath(artifact.Destination);
                var modRoot = Path.GetDirectoryName(source);
                while (modRoot is not null && !string.Equals(Path.GetDirectoryName(modRoot), snapshot.ModsDir, StringComparison.Ordinal))
                    modRoot = Path.GetDirectoryName(modRoot);
                if (modRoot is null)
                {
                    failures.Add($"'{source}' is not inside the selected staging library, so no Amethyst deployed winner can be established.");
                    continue;
                }
                var relative = Path.GetRelativePath(modRoot, source).Replace(Path.DirectorySeparatorChar, '/');
                if (relative.StartsWith("Data/", StringComparison.OrdinalIgnoreCase)) relative = relative[5..];
                if (relative.Contains('/') && relative.Split('/').Any(part => part is "" or "." or ".."))
                {
                    failures.Add($"'{source}' does not map to a safe game-relative deployment path.");
                    continue;
                }

                var deployedPath = Path.Combine(snapshot.DeploymentDataDir, relative.Replace('/', Path.DirectorySeparatorChar));
                if (Path.GetExtension(relative).Equals(".esp", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetExtension(relative).Equals(".esm", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetExtension(relative).Equals(".esl", StringComparison.OrdinalIgnoreCase))
                {
                    if (!snapshot.OrderedPluginPaths.Any(path => SameCanonicalFile(path, source)))
                    {
                        if (owningProfile) failures.Add($"plugin '{source}' is not an active saved winner in the transaction's profile.");
                        else evidence.Add(new(deployedPath, null, false, false, true,
                            $"profile={snapshot.ProfileDir}; generation={snapshot.Provenance.Generation}; plugin is not active in this shared profile"));
                        continue;
                    }
                }
                else if (artifact.Role.Equals("new_archive", StringComparison.OrdinalIgnoreCase))
                {
                    if (!snapshot.SavedArchives().Any(archive => SameCanonicalFile(archive.Path, source)))
                    {
                        if (owningProfile) failures.Add($"archive '{source}' is not active in the transaction's profile.");
                        else evidence.Add(new(deployedPath, null, false, false, true,
                            $"profile={snapshot.ProfileDir}; generation={snapshot.Provenance.Generation}; archive is not active in this shared profile"));
                        continue;
                    }
                }
                else
                {
                    var winner = snapshot.ResolveAssets(relative).FirstOrDefault();
                    if (winner?.LooseFilePath is null || !SameCanonicalFile(winner.LooseFilePath, source))
                    {
                        if (owningProfile) failures.Add($"'{relative}' is not won by this staged output in the transaction's profile.");
                        else evidence.Add(new(deployedPath, null, false, false, true,
                            $"profile={snapshot.ProfileDir}; generation={snapshot.Provenance.Generation}; another provider wins '{relative}'"));
                        continue;
                    }
                }

                if (!File.Exists(source) || !File.Exists(deployedPath))
                {
                    failures.Add($"deployed output is missing for '{relative}'.");
                    continue;
                }
                var sourceStamp = LinuxFileIdentity.Of(source);
                var deployedStamp = LinuxFileIdentity.Of(deployedPath);
                var expectedHash = artifact.CommittedSha256;
                if (expectedHash is null || HashFile(source) != expectedHash || HashFile(deployedPath) != expectedHash)
                {
                    failures.Add($"staged or deployed bytes for '{relative}' do not match the committed transaction hash.");
                    continue;
                }
                if (LinuxFileIdentity.Of(source) != sourceStamp || LinuxFileIdentity.Of(deployedPath) != deployedStamp)
                {
                    failures.Add($"staged or deployed file identity changed while verifying '{relative}'.");
                    continue;
                }
                var deployedInfo = new FileInfo(deployedPath);
                string mode;
                if (deployedInfo.LinkTarget is not null)
                {
                    if (!SameCanonicalFile(deployedPath, source))
                    {
                        failures.Add($"deployed symlink for '{relative}' points to a different source.");
                        continue;
                    }
                    mode = "symlink";
                }
                else if (sourceStamp.DeviceMajor == deployedStamp.DeviceMajor && sourceStamp.DeviceMinor == deployedStamp.DeviceMinor && sourceStamp.Inode == deployedStamp.Inode)
                    mode = "hardlink";
                else mode = "copy";
                evidence.Add(new(deployedPath, mode, journal.ImmediateVisibility, false, true,
                    $"profile={snapshot.ProfileDir}; generation={snapshot.Provenance.Generation}; saved winner source hash matches transaction"));
                verifiedFiles.Add((source, deployedPath, sourceStamp, deployedStamp, expectedHash));
            }
            if (failures.Count > 0)
                return Outcome(false, "deployment_verification_failed", journal, failures, ["inspect_winners", "refresh_amethyst", "deploy_amethyst"]);
            if (evidence.Count == 0)
                return Outcome(false, "no_deployable_outputs", journal,
                    ["The transaction has no committed game-deployable artifact to verify."], ["inspect_transaction"]);

            foreach (var file in verifiedFiles)
                if (LinuxFileIdentity.Of(file.Source) != file.SourceStamp || LinuxFileIdentity.Of(file.Destination) != file.DestinationStamp ||
                    HashFile(file.Source) != file.ExpectedHash || HashFile(file.Destination) != file.ExpectedHash)
                    return Outcome(false, "deployment_changed_during_verification", journal,
                        [$"Staged or deployed bytes changed during verification for '{file.Destination}'."], ["retry_verify"]);
            snapshot.CheckUnchanged();

            var accumulatedEvidence = (journal.Visibility ?? []).Where(item =>
                item.Evidence is null || !item.Evidence.StartsWith($"profile={snapshot.ProfileDir};", StringComparison.Ordinal))
                .Concat(evidence).ToArray();
            var allProfilesVerified = requiredProfiles.All(verifiedProfiles.Contains);
            if (!allProfilesVerified)
            {
                var waiting = journal with
                {
                    RequiredProfileIds = requiredProfiles,
                    VerifiedProfileIds = verifiedProfiles,
                    Visibility = accumulatedEvidence,
                    State = AmethystTransactionState.PendingDeployment,
                    PendingDeployment = true,
                    UpdatedUtc = DateTimeOffset.UtcNow,
                    SafeToRestartAmethyst = true,
                    Diagnostics = journal.Diagnostics.Append($"Profile {snapshot.ProfileDir} verified; shared-library verification remains for {string.Join(", ", requiredProfiles.Except(verifiedProfiles, StringComparer.Ordinal))}.").ToArray()
                };
                WriteJournal(waiting);
                WriteReceipt(waiting);
                return Outcome(false, "shared_profile_verification_pending", waiting,
                    ["This profile's deployed outputs match, but the staging library is shared. Select each remaining profile in Amethyst, Refresh and Deploy it, then run verify again before recovery data is eligible for cleanup."],
                    ["switch_to_remaining_profile", "refresh_amethyst", "deploy_amethyst", "verify"]);
            }

            var verified = journal with
            {
                RequiredProfileIds = requiredProfiles,
                VerifiedProfileIds = verifiedProfiles,
                Visibility = accumulatedEvidence,
                State = AmethystTransactionState.Verified,
                PendingDeployment = false,
                UpdatedUtc = DateTimeOffset.UtcNow,
                SafeToRestartAmethyst = true,
                RecoveryAction = null,
                Diagnostics = journal.Diagnostics.Append($"Verified against Amethyst generation {snapshot.Provenance.Generation}.").ToArray()
            };
            WriteJournal(verified);
            WriteReceipt(verified);
            var chainOpen = HasUnresolvedDestinationChain(verified);
            var retained = chainOpen
                ? verified.Artifacts.Where(a => a.BackupRelativePath is not null)
                    .Select(a => $"{a.BackupRelativePath}: retained because another transaction for this destination is unresolved").ToArray()
                : DeleteRecoveryCopies(verified);
            verified = ReadJournal(verified.Id);
            if (retained.Count > 0)
            {
                verified = verified with
                { Diagnostics = verified.Diagnostics.Append("Some eligible recovery copies could not be cleaned up and remain retained: " + string.Join("; ", retained)).ToArray(), UpdatedUtc = DateTimeOffset.UtcNow };
                WriteJournal(verified); WriteReceipt(verified);
            }
            return Outcome(true, "verified", verified, [], AllowedActions(verified));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return Outcome(false, "verification_unavailable", journal,
                [$"Fresh Amethyst deployment evidence could not be established: {ex.Message}"], ["refresh_amethyst", "retry_verify"]);
        }
    }

    IReadOnlyList<string> DeleteRecoveryCopies(AmethystTransactionJournal journal)
    {
        var retained = new List<string>();
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var artifact in journal.Artifacts.Where(a => a.BackupRelativePath is not null))
        {
            try
            {
                DeletePrivateArtifact(journal.Id, artifact.BackupRelativePath!);
                deleted.Add(artifact.Id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { retained.Add($"{artifact.BackupRelativePath}: {ex.Message}"); }
        }
        if (deleted.Count > 0)
        {
            var updated = ReadJournal(journal.Id) with
            {
                Artifacts = ReadJournal(journal.Id).Artifacts.Select(a => deleted.Contains(a.Id) ? a with { BackupRelativePath = null } : a).ToArray(),
                UpdatedUtc = DateTimeOffset.UtcNow
            };
            WriteJournal(updated);
            WriteReceipt(updated);
        }
        return retained;
    }

    bool HasUnresolvedDestinationChain(AmethystTransactionJournal journal)
    {
        var destinations = journal.Artifacts.Where(a => a.State == "committed")
            .Select(a => Path.GetFullPath(a.Destination)).ToHashSet(StringComparer.Ordinal);
        if (destinations.Count == 0) return true;
        var directory = Path.Combine(_root, "transactions");
        if (!Directory.Exists(directory)) return true;
        foreach (var path in Directory.EnumerateDirectories(directory))
        {
            var id = Path.GetFileName(path);
            if (id == journal.Id) continue;
            AmethystTransactionJournal other;
            try { other = ReadJournal(id); }
            catch { return true; } // an unreadable receipt could refer to an overlapping destination
            if (other.Artifacts.Any(a => destinations.Contains(Path.GetFullPath(a.Destination))) &&
                other.State is not (AmethystTransactionState.Verified or AmethystTransactionState.RolledBack or AmethystTransactionState.Aborted))
                return true;
        }
        return false;
    }

    void DeletePrivateArtifact(string transactionId, string relativePath)
    {
        ValidatePrivateRelativePath(relativePath, "backups/");
        using var root = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(_root);
        using var tx = LinuxAnchoredFileSystem.OpenRelativeDirectory(root, $"transactions/{ParseId(transactionId)}");
        var parts = relativePath.Split('/');
        using var parent = LinuxAnchoredFileSystem.OpenRelativeDirectory(tx, parts[0]);
        LinuxAnchoredFileSystem.Unlink(parent, parts[1]);
        LinuxAnchoredFileSystem.Sync(parent);
    }

    static bool SameCanonicalFile(string left, string right)
    {
        try { return LinuxFileIdentity.Canonical(left) == LinuxFileIdentity.Canonical(right); }
        catch (IOException) { return false; }
    }

    static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    internal AmethystTransactionJournal MarkLocksReleased(string transactionId)
    {
        var journal = ReadJournal(transactionId);
        if (journal.State == AmethystTransactionState.RecoveryRequired ||
            journal.Artifacts.Any(a => a.State == "committing") ||
            journal.Units.Any(u => u.State is AmethystUnitState.Committing or AmethystUnitState.RecoveryRequired))
            throw new InvalidOperationException("transaction has an unresolved unit; restart safety cannot be asserted");
        var updated = journal with { SafeToRestartAmethyst = true, UpdatedUtc = DateTimeOffset.UtcNow };
        WriteJournal(updated);
        return updated;
    }

    internal AmethystTransactionOutcome RecoverWithLocks(string transactionId, AmethystTransactionLockSet locks)
    {
        var journal = ReadJournal(transactionId);
        locks.RequireFor(journal.LibraryPath, journal.ManagerLockPath, journal.Managed);
        return Recover(journal, locks);
    }

    internal AmethystTransactionOutcome AbortWithLocks(string transactionId, AmethystTransactionLockSet locks)
    {
        var journal = ReadJournal(transactionId);
        locks.RequireFor(journal.LibraryPath, journal.ManagerLockPath, journal.Managed);
        if (journal.State is AmethystTransactionState.Committing or AmethystTransactionState.RecoveryRequired ||
            journal.Units.Any(u => u.State is AmethystUnitState.Committing or AmethystUnitState.RecoveryRequired))
            return Recover(journal, locks);
        return journal.Artifacts.Any(a => a.State == "committed") ? Rollback(journal, locks) : Recover(journal, locks);
    }

    AmethystTransactionJournal UpdateArtifact(AmethystTransactionJournal journal, string artifactId,
        Func<AmethystTransactionArtifact, AmethystTransactionArtifact> update,
        AmethystTransactionState? state = null, AmethystUnitState? unitState = null, string? diagnostic = null)
    {
        var artifact = journal.Artifacts.Single(a => a.Id == artifactId);
        var updated = journal with
        {
            UpdatedUtc = DateTimeOffset.UtcNow,
            State = state ?? journal.State,
            Artifacts = journal.Artifacts.Select(a => a.Id == artifactId ? update(a) : a).ToArray(),
            Units = unitState is null ? journal.Units : journal.Units.Select(u => u.Id == artifact.UnitId ? u with { State = unitState.Value, Diagnostic = diagnostic } : u).ToArray(),
            Diagnostics = diagnostic is null ? journal.Diagnostics : journal.Diagnostics.Append(diagnostic).ToArray()
        };
        WriteJournal(updated);
        return updated;
    }

    AmethystTransactionJournal MarkRecoveryRequired(AmethystTransactionJournal journal, string diagnostic)
    {
        var updated = journal with
        {
            UpdatedUtc = DateTimeOffset.UtcNow,
            State = AmethystTransactionState.RecoveryRequired,
            SafeToRestartAmethyst = false,
            RecoveryAction = "Resolve the recorded destination conflict manually, then inspect this transaction again.",
            Diagnostics = journal.Diagnostics.Append(diagnostic).ToArray(),
            Units = journal.Units.Select(u => u.State == AmethystUnitState.Committing ? u with { State = AmethystUnitState.RecoveryRequired, Diagnostic = diagnostic } : u).ToArray()
        };
        WriteJournal(updated);
        return updated;
    }

    void RestoreOriginal(string transactionId, AmethystTransactionArtifact artifact, string? expectedCurrentHash, string? expectedIdentity)
    {
        var journal = ReadJournal(transactionId);
        using var destination = OpenDestinationParent(journal, artifact.Destination, createParents: false);
        var leaf = destination.Leaf;
        var displacedName = $".housecarl-{transactionId}-{artifact.Id}-{Guid.NewGuid():N}.recovery";
        if (!artifact.OriginalExisted)
        {
            using var marker = LinuxAnchoredFileSystem.OpenFileAt(destination.Parent, displacedName, write: true, createNew: true);
            using var current = LinuxAnchoredFileSystem.TryOpenFileAt(destination.Parent, leaf);
            if (current.IsInvalid)
            { LinuxAnchoredFileSystem.Unlink(destination.Parent, displacedName); return; }
            if (LinuxAnchoredFileSystem.Hash(current) != expectedCurrentHash ||
                (expectedIdentity is not null && IdentityString(LinuxAnchoredFileSystem.Identity(current)) != expectedIdentity))
            { LinuxAnchoredFileSystem.Unlink(destination.Parent, displacedName); throw new IOException("destination changed during recovery; external content was preserved"); }
            EnsureDestinationParentStillAnchored(journal, artifact.Destination, destination.Parent);
            LinuxAnchoredFileSystem.Exchange(destination.Parent, displacedName, leaf);
            using var displaced = LinuxAnchoredFileSystem.OpenFileAt(destination.Parent, displacedName);
            if (LinuxAnchoredFileSystem.Hash(displaced) != expectedCurrentHash ||
                (expectedIdentity is not null && IdentityString(LinuxAnchoredFileSystem.Identity(displaced)) != expectedIdentity))
            { LinuxAnchoredFileSystem.Exchange(destination.Parent, displacedName, leaf); LinuxAnchoredFileSystem.Unlink(destination.Parent, displacedName); throw new IOException("destination changed at recovery removal; external content was preserved"); }
            LinuxAnchoredFileSystem.Unlink(destination.Parent, displacedName);
            LinuxAnchoredFileSystem.Unlink(destination.Parent, leaf);
            LinuxAnchoredFileSystem.Sync(destination.Parent);
            return;
        }
        var backupRel = artifact.BackupRelativePath ?? throw new InvalidOperationException("recorded original has no recovery copy");
        using var backup = OpenPrivateArtifact(transactionId, backupRel);
        if (LinuxAnchoredFileSystem.Hash(backup) != artifact.OriginalSha256) throw new IOException("transaction recovery copy is missing or corrupt; original was not replaced");
        using (var input = LinuxAnchoredFileSystem.Stream(backup, FileAccess.Read))
        using (var temp = LinuxAnchoredFileSystem.OpenFileAt(destination.Parent, displacedName, write: true, createNew: true))
        using (var output = LinuxAnchoredFileSystem.Stream(temp, FileAccess.Write))
        { input.CopyTo(output); output.Flush(true); LinuxAnchoredFileSystem.Sync(temp); }
        using var actual = LinuxAnchoredFileSystem.TryOpenFileAt(destination.Parent, leaf);
        if (actual.IsInvalid || LinuxAnchoredFileSystem.Hash(actual) != expectedCurrentHash ||
            (expectedIdentity is not null && IdentityString(LinuxAnchoredFileSystem.Identity(actual)) != expectedIdentity))
        { LinuxAnchoredFileSystem.Unlink(destination.Parent, displacedName); throw new IOException("destination changed during recovery; external content was preserved"); }
        EnsureDestinationParentStillAnchored(journal, artifact.Destination, destination.Parent);
        LinuxAnchoredFileSystem.Exchange(destination.Parent, displacedName, leaf);
        using var displacedOriginal = LinuxAnchoredFileSystem.OpenFileAt(destination.Parent, displacedName);
        if (LinuxAnchoredFileSystem.Hash(displacedOriginal) != expectedCurrentHash ||
            (expectedIdentity is not null && IdentityString(LinuxAnchoredFileSystem.Identity(displacedOriginal)) != expectedIdentity))
        { LinuxAnchoredFileSystem.Exchange(destination.Parent, displacedName, leaf); LinuxAnchoredFileSystem.Unlink(destination.Parent, displacedName); throw new IOException("destination changed at recovery publication; external content was preserved"); }
        LinuxAnchoredFileSystem.Unlink(destination.Parent, displacedName);
        LinuxAnchoredFileSystem.Sync(destination.Parent);
        using var restored = LinuxAnchoredFileSystem.OpenFileAt(destination.Parent, leaf);
        if (LinuxAnchoredFileSystem.Hash(restored) != artifact.OriginalSha256) throw new IOException("restored original hash verification failed");
    }

    (string? Hash, string? Identity) DestinationFingerprint(AmethystTransactionJournal journal, AmethystTransactionArtifact artifact)
    {
        DestinationParent parent;
        try { parent = OpenDestinationParent(journal, artifact.Destination, createParents: false); }
        catch (DirectoryNotFoundException) { return (null, null); }
        using (parent)
        {
        using var file = LinuxAnchoredFileSystem.TryOpenFileAt(parent.Parent, parent.Leaf);
        return file.IsInvalid ? (null, null) : (LinuxAnchoredFileSystem.Hash(file), IdentityString(LinuxAnchoredFileSystem.Identity(file)));
        }
    }

    static void CleanupTransactionCreatedParents(AmethystTransactionJournal journal, IEnumerable<AmethystTransactionArtifact> artifacts)
    {
        var identities = artifacts.SelectMany(a => a.CreatedParentIdentities ?? new Dictionary<string, string>())
            .GroupBy(pair => pair.Key, StringComparer.Ordinal).Select(group => group.First()).ToArray();
        using var root = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(journal.LibraryPath);
        foreach (var (path, identity) in identities.OrderByDescending(pair => pair.Key.Count(c => c == '/')))
        {
            var parentPath = Path.GetDirectoryName(path.Replace('/', Path.DirectorySeparatorChar))?.Replace(Path.DirectorySeparatorChar, '/');
            var leaf = Path.GetFileName(path);
            if (string.IsNullOrEmpty(leaf)) continue;
            using var parent = string.IsNullOrEmpty(parentPath)
                ? LinuxAnchoredFileSystem.Duplicate(root)
                : LinuxAnchoredFileSystem.TryOpenRelativeDirectory(root, parentPath);
            if (parent.IsInvalid) continue;
            using var directory = LinuxAnchoredFileSystem.TryOpenDirectoryAt(parent, leaf);
            if (directory.IsInvalid || StableIdentityString(LinuxAnchoredFileSystem.Identity(directory)) != identity) continue;
            LinuxAnchoredFileSystem.RemoveEmptyDirectoryAt(parent, leaf);
            LinuxAnchoredFileSystem.Sync(parent);
        }
    }

    void VerifyOriginalUnchanged(AmethystTransactionArtifact artifact, SafeFileHandle parent, string leaf)
    {
        using var current = LinuxAnchoredFileSystem.TryOpenFileAt(parent, leaf);
        if (!artifact.OriginalExisted)
        {
            if (!current.IsInvalid)
                throw new IOException($"transaction destination appeared after preflight: '{artifact.Destination}'");
            return;
        }
        if (current.IsInvalid || IdentityString(LinuxAnchoredFileSystem.Identity(current)) != artifact.OriginalIdentity ||
            LinuxAnchoredFileSystem.Hash(current) != artifact.OriginalSha256)
            throw new IOException($"transaction destination changed after preflight: '{artifact.Destination}'");
    }

    static string ValidateDestination(string destination, string allowedRoot, bool allowMissingLeaf)
    {
        if (!Path.IsPathFullyQualified(destination)) throw new IOException("transaction destination must be an absolute path");
        var rootPrefix = Path.GetFullPath(allowedRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!destination.StartsWith(rootPrefix, StringComparison.Ordinal))
            throw new IOException("transaction destination is outside its enrolled staging root");
        var rawRelative = destination[rootPrefix.Length..];
        if (rawRelative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p is "." or ".."))
            throw new IOException("transaction destination contains traversal components");
        var full = Path.GetFullPath(destination);
        var root = Path.GetFullPath(allowedRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.Ordinal) || full == allowedRoot)
            throw new IOException("transaction destination is outside its enrolled staging root");
        var relative = Path.GetRelativePath(allowedRoot, full);
        var current = allowedRoot;
        var parts = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p is "." or ".." || p.Contains('\0')))
            throw new IOException("transaction destination has an unsafe path component");
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            if (File.Exists(current) || Directory.Exists(current))
            {
                RefuseSymlink(current);
                var canonical = LinuxFileIdentity.Canonical(current);
                if (i < parts.Length - 1 && !Directory.Exists(current)) throw new IOException("transaction destination parent is not a directory");
                var prefix = allowedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!canonical.StartsWith(prefix, StringComparison.Ordinal)) throw new IOException("transaction destination escapes its enrolled staging root through a symlink");
            }
            else if (i < parts.Length - 1 && !allowMissingLeaf)
                throw new DirectoryNotFoundException($"transaction destination parent is missing: '{current}'");
        }
        return full;
    }

    static bool IsWithin(string path, string root)
    {
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path) == Path.GetFullPath(root) || Path.GetFullPath(path).StartsWith(normalizedRoot, StringComparison.Ordinal);
    }

    static void RefuseSymlink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"transaction destination is a symlink or reparse point: '{path}'");
    }

    static string IdentityString(LinuxFileIdentity identity) => $"{identity.DeviceMajor}:{identity.DeviceMinor}:{identity.Inode}:{identity.Size}:{identity.MtimeNs}";
    static string StableIdentityString(LinuxFileIdentity identity) => $"{identity.DeviceMajor}:{identity.DeviceMinor}:{identity.Inode}";
    static bool IsSha256(string hash) => hash.Length == 64 && hash.All(Uri.IsHexDigit);

    static void ValidateRequest(AmethystTransactionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Operation) || string.IsNullOrWhiteSpace(request.GameId) ||
            string.IsNullOrWhiteSpace(request.ProfileId) || string.IsNullOrWhiteSpace(request.ProducerContract))
            throw new ArgumentException("transaction operation, game, profile and producer contract are required", nameof(request));
        if (request.RequestSha256.Length != 64 || request.RequestSha256.Any(c => !Uri.IsHexDigit(c)))
            throw new ArgumentException("transaction request digest must be a SHA-256 hex string", nameof(request));
        if (request.Units.Count == 0 || request.Units.Select(u => u.Id).Distinct(StringComparer.Ordinal).Count() != request.Units.Count ||
            request.Units.Any(u => string.IsNullOrWhiteSpace(u.Id) || u.Id.Contains('/') || u.Id.Contains('\\')))
            throw new ArgumentException("transaction requires uniquely named safe units", nameof(request));
        foreach (var unit in request.Units)
            if ((unit.DependsOn ?? []).Any(d => !request.Units.Any(u => u.Id == d) || d == unit.Id))
                throw new ArgumentException($"transaction unit '{unit.Id}' has an invalid dependency", nameof(request));
    }

    static void RequireWritable(AmethystTransactionJournal journal)
    {
        if (journal.State is AmethystTransactionState.RecoveryRequired or AmethystTransactionState.Verified or AmethystTransactionState.RolledBack or AmethystTransactionState.Aborted)
            throw new InvalidOperationException($"transaction state '{journal.State}' does not allow publication");
    }

    static string ParseId(string value)
        => Guid.TryParseExact(value, "N", out var id) ? id.ToString("N") : throw new ArgumentException("transaction_id must be a 32-character transaction UUID", nameof(value));
    string TransactionDirectory(string id) => Path.Combine(_root, "transactions", ParseId(id));

    static AmethystTransactionStatus ToStatus(AmethystTransactionJournal journal) => new(
        journal.Id, StateName(journal.State), journal.Operation, journal.UpdatedUtc,
        journal.PendingDeployment, journal.SafeToRestartAmethyst, AllowedActions(journal));

    static IReadOnlyList<string> AllowedActions(AmethystTransactionJournal journal) => journal.State switch
    {
        AmethystTransactionState.Preparing or AmethystTransactionState.Committing => ["recover", "rollback"],
        AmethystTransactionState.Prepared => ["recover", "resume", "rollback"],
        AmethystTransactionState.PendingDeployment => ["verify", "rollback"],
        AmethystTransactionState.Partial => ["recover", "resume", "rollback"],
        AmethystTransactionState.RecoveryRequired => ["recover", "rollback"],
        AmethystTransactionState.Completed => ["verify", "rollback"],
        _ => []
    };

    static AmethystTransactionOutcome Outcome(bool success, string code, AmethystTransactionJournal journal,
        IReadOnlyList<string> diagnostics, IReadOnlyList<string> actions) => new(
        success, code, journal.Id, StateName(journal.State), journal.PendingDeployment,
        journal.ImmediateVisibility, journal.SafeToRestartAmethyst, journal.Artifacts, diagnostics, actions);

    static string StateName(AmethystTransactionState state) => JsonNamingPolicy.SnakeCaseLower.ConvertName(state.ToString());

    internal static void EnsurePrivateDirectory(string path)
    {
        using var directory = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(path, create: true);
        LinuxAnchoredFileSystem.SetMode(directory, 0x1c0);
        LinuxAnchoredFileSystem.Sync(directory);
    }

    internal static class Native
    {
        internal const int O_RDONLY = 0;
        internal const int O_RDWR = 2;
        internal const int O_CREAT = 0x40;
        internal const int O_NONBLOCK = 0x800;
        internal const int O_DIRECTORY = 0x10000;
        internal const int O_NOFOLLOW = 0x20000;
        internal const int O_CLOEXEC = 0x80000;
        internal const int LOCK_EX = 2;
        internal const int LOCK_NB = 4;
        internal const int LOCK_UN = 8;
        internal const int EWOULDBLOCK = 11;
        [DllImport("libc", EntryPoint = "open", SetLastError = true)] internal static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);
        [DllImport("libc", EntryPoint = "flock", SetLastError = true)] internal static extern int flock(int fd, int operation);
        [DllImport("libc", EntryPoint = "fsync", SetLastError = true)] internal static extern int fsync(int fd);
        [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)] internal static extern int fchmod(int fd, uint mode);
        [DllImport("libc", EntryPoint = "statx", SetLastError = true)] internal static extern int statx(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, [Out] byte[] result);
        [DllImport("libc", EntryPoint = "geteuid")] internal static extern uint geteuid();
    }

}
