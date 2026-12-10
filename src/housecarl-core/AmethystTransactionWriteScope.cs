using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace HousecarlCore;

/// <summary>Request-scoped bridge from Mutagen's single plugin commit chokepoint to durable Amethyst transactions.</summary>
public sealed class AmethystTransactionWriteScope : IDisposable
{
    static readonly AsyncLocal<AmethystTransactionWriteScope?> Active = new();
    static readonly AsyncLocal<int> SuppressDepth = new();
    readonly AmethystTransactionWriteScope? _previous;
    readonly AmethystTransactionCoordinator _coordinator;
    readonly AmethystTransactionLockSet _locks;
    readonly string _transactionId;
    readonly string _allowedRoot;
    readonly string _unitId;
    readonly string _metadataUnitId;
    readonly Action _validateInputs;
    readonly Dictionary<string, (string Contents, string? ExpectedOriginalSha256, bool TrackPluginHash)> _metadata = new(StringComparer.Ordinal);
    readonly HashSet<string> _preparedMetadata = new(StringComparer.Ordinal);
    readonly HashSet<string> _publishedMetadata = new(StringComparer.Ordinal);
    readonly List<(string Path, string Hash)> _plugins = [];
    bool _disposed;

    public static AmethystTransactionWriteScope? Current => SuppressDepth.Value == 0 ? Active.Value : null;

    /// <summary>Private reshape builds have not published a caller-visible output.</summary>
    internal static bool PublicationIsSuspended => SuppressDepth.Value > 0;

    /// <summary>Allow a complex producer to build and validate private scratch files before enrolling their destinations.</summary>
    public static IDisposable SuspendPublication()
    {
        SuppressDepth.Value++;
        return new RestoreSuppression();
    }

    sealed class RestoreSuppression : IDisposable
    {
        bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            SuppressDepth.Value--;
        }
    }
    public AmethystTransactionJournal Journal => _coordinator.ReadJournal(_transactionId);

    public AmethystTransactionWriteScope(AmethystTransactionCoordinator coordinator,
        AmethystTransactionJournal journal, AmethystTransactionLockSet locks,
        string allowedRoot, Action validateInputs, string unitId = "record-output", string metadataUnitId = "owner-metadata")
    {
        _coordinator = coordinator; _transactionId = journal.Id; _locks = locks;
        _allowedRoot = allowedRoot; _validateInputs = validateInputs; _unitId = unitId; _metadataUnitId = metadataUnitId;
        _previous = Active.Value; Active.Value = this;
    }

    public void DeferOwnerMetadata(string destination, string contents, string? expectedOriginalSha256 = null, bool trackPluginHash = true)
    {
        var path = Path.GetFullPath(destination);
        if (_metadata.TryGetValue(path, out var existing))
        {
            if (_preparedMetadata.Contains(path)) throw new InvalidOperationException("owner metadata was re-enrolled after preparation");
            if (existing.ExpectedOriginalSha256 != expectedOriginalSha256)
                throw new InvalidOperationException("transaction received conflicting owner-metadata preconditions");
            _metadata[path] = (contents, expectedOriginalSha256, trackPluginHash);
        }
        else _metadata.Add(path, (contents, expectedOriginalSha256, trackPluginHash));
        if (_plugins.Count > 0) PrepareMetadata(path, trackPluginHash ? _plugins[^1].Hash : null);
    }

    /// <summary>Prepare the serializer's completed sibling bytes, enroll paired owner metadata, then publish the plugin.</summary>
    public void CommitPlugin(string stagedPath, string destination)
    {
        _validateInputs();
        using var source = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        var artifact = _coordinator.PrepareArtifact(_transactionId, _unitId, destination, "plugin", source, _allowedRoot);
        if (artifact.PreparedSha256 is null) throw new IOException("prepared plugin has no durable content hash");
        foreach (var path in _metadata.Keys.ToArray())
            PrepareMetadata(path, _metadata[path].TrackPluginHash ? artifact.PreparedSha256 : null);
        _validateInputs();
        _coordinator.Publish(_transactionId, artifact.Id, _locks);
        _plugins.Add((Path.GetFullPath(destination), artifact.PreparedSha256));
    }

    /// <summary>Finish paired owner metadata only after the caller's native plugin round-trip succeeded.</summary>
    public void PublishOwnerMetadata()
    {
        _validateInputs();
        var journal = Journal;
        var eligibleUnits = journal.Units
            .Where(u => u.State is not (AmethystUnitState.Failed or AmethystUnitState.RolledBack or AmethystUnitState.RecoveryRequired))
            .Where(u => journal.Artifacts.Any(a => a.UnitId == u.Id && a.Role != "owner_metadata" && a.State == "committed"))
            .Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var unit in journal.Units.Where(u => u.Id == _metadataUnitId &&
                     u.State is not (AmethystUnitState.Failed or AmethystUnitState.RolledBack or AmethystUnitState.RecoveryRequired)))
            if ((unit.DependsOn ?? []).Count > 0 && (unit.DependsOn ?? []).All(eligibleUnits.Contains))
                eligibleUnits.Add(unit.Id);
        var defaultUnit = journal.Units.FirstOrDefault(u => u.Id == _metadataUnitId);
        var metadataUnit = defaultUnit is not null && eligibleUnits.Contains(defaultUnit.Id)
            ? defaultUnit.Id : eligibleUnits.FirstOrDefault();
        // A newly-created asset folder gets ownership metadata only when an output unit succeeded.
        if (_metadata.Count > 0 && metadataUnit is not null)
            foreach (var (path, item) in _metadata.ToArray())
                if (!_preparedMetadata.Contains(path)) PrepareMetadata(path, null, metadataUnit);
        journal = Journal;
        foreach (var artifact in journal.Artifacts.Where(a => a.Role == "owner_metadata" && a.State == "prepared" && eligibleUnits.Contains(a.UnitId)).ToArray())
        {
            _coordinator.Publish(_transactionId, artifact.Id, _locks);
            _publishedMetadata.Add(artifact.Destination);
        }
    }

    /// <summary>Prepare every member before publishing any; a failed preparation leaves the unit unpublished.</summary>
    public void CommitArtifactGroup(string unitId, IReadOnlyList<(string StagedPath, string Destination, string Role)> artifacts)
    {
        _validateInputs();
        if (artifacts.Count == 0) throw new InvalidOperationException("transaction artifact group is empty");
        var prepared = new List<AmethystTransactionArtifact>(artifacts.Count + _metadata.Count);
        var pluginHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (stagedPath, destination, role) in artifacts)
        {
            using var stream = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
            var artifact = _coordinator.PrepareArtifact(_transactionId, unitId, destination, role, stream, _allowedRoot);
            if (role == "new_archive" && artifact.OriginalExisted)
                throw new IOException($"archive destination '{destination}' appeared before publication; repack never replaces an existing archive");
            if (role == "new_extracted_asset" && artifact.OriginalExisted)
                throw new IOException($"extraction destination '{destination}' appeared before publication; extraction never replaces a file");
            prepared.Add(artifact);
            if (role == "plugin") pluginHashes[Path.GetDirectoryName(Path.GetFullPath(destination))!] = artifact.PreparedSha256!;
        }
        // Plugin output and its owner marker are one producer unit. Asset-only calls defer
        // ownership metadata until the successful asset unit is known in PublishOwnerMetadata.
        foreach (var (path, item) in _metadata.Where(_ => artifacts.Any(a => a.Role == "plugin")))
        {
            var hash = item.TrackPluginHash ? pluginHashes.GetValueOrDefault(Path.GetDirectoryName(path)!) : null;
            var artifact = PrepareMetadata(path, hash, unitId);
            prepared.Add(artifact);
        }
        _validateInputs();
        foreach (var artifact in prepared)
        {
            _coordinator.Publish(_transactionId, artifact.Id, _locks);
            if (artifact.Role == "plugin") _plugins.Add((artifact.Destination, artifact.PreparedSha256!));
            if (artifact.Role == "owner_metadata") _publishedMetadata.Add(artifact.Destination);
        }
    }

    AmethystTransactionArtifact PrepareMetadata(string path, string? pluginHash = null, string? unitId = null)
    {
        if (!_preparedMetadata.Add(path))
            return Journal.Artifacts.Single(a => a.Destination == path);
        var item = _metadata[path];
        var contents = item.Contents;
        if (pluginHash is not null) contents = WithPluginHash(contents, pluginHash);
        using var metadata = new MemoryStream(Encoding.UTF8.GetBytes(contents));
        var metadataArtifact = _coordinator.PrepareArtifact(_transactionId, unitId ?? _metadataUnitId, path, "owner_metadata", metadata, _allowedRoot);
        if (item.ExpectedOriginalSha256 is not null && metadataArtifact.OriginalSha256 != item.ExpectedOriginalSha256 ||
            item.ExpectedOriginalSha256 is null && metadataArtifact.OriginalExisted)
        {
            _preparedMetadata.Remove(path);
            throw new IOException("owner metadata changed while preparing the transaction; retry without overwriting concurrent edits");
        }
        return metadataArtifact;
    }

    // Replace the owner's hash within its section, including duplicates left by an earlier patch update.
    static string WithPluginHash(string contents, string pluginHash)
    {
        var section = Regex.Match(contents, @"(?im)^[ \t]*\[houseCARL\][ \t]*(?:\r?\n|$)");
        if (!section.Success) throw new IOException("plugin owner metadata has no [houseCARL] section");
        int start = section.Index + section.Length;
        var next = Regex.Match(contents[start..], @"(?m)^[ \t]*\[");
        int end = next.Success ? start + next.Index : contents.Length;
        var body = Regex.Replace(contents[start..end], @"(?im)^[ \t]*patchSha256[ \t]*=[^\r\n]*(?:\r?\n|$)", "");
        var newline = contents.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var header = contents[..start];
        if (!header.EndsWith('\n')) header += newline;
        return header + $"patchSha256={pluginHash}" + newline + body + contents[end..];
    }

    public AmethystTransactionOutcome Abort()
        => _coordinator.AbortWithLocks(_transactionId, _locks);

    /// <summary>Record a producer-level per-item refusal when the unit has no enrolled filesystem effects.</summary>
    public AmethystTransactionJournal FailUnit(string unitId, string diagnostic)
        => _coordinator.FailUnit(_transactionId, unitId, diagnostic);

    public AmethystTransactionJournal Seal()
        => _locks.ReleaseAndSeal(_coordinator, _transactionId);

    /// <summary>Release held locks without asserting restart safety when the journal still requires recovery.</summary>
    public AmethystTransactionJournal ReleaseForRecovery()
    {
        _locks.Dispose();
        return Journal;
    }

    public IReadOnlyList<(string Path, string Hash)> PublishedPlugins => _plugins;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Active.Value = _previous;
    }
}
