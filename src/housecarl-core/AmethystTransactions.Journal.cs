using System.Text.Json;

namespace HousecarlCore;

public sealed partial class AmethystTransactionCoordinator
{
    /// <summary>Read one validated journal; unsupported schema or malformed content is fail-closed.</summary>
    public AmethystTransactionJournal ReadJournal(string transactionId)
    {
        var id = ParseId(transactionId);
        using var root = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(_root);
        using var tx = LinuxAnchoredFileSystem.OpenRelativeDirectory(root, $"transactions/{id}");
        using var handle = LinuxAnchoredFileSystem.OpenFileAt(tx, "journal.json");
        using var stream = LinuxAnchoredFileSystem.Stream(handle, FileAccess.Read);
        using var memory = new MemoryStream(); stream.CopyTo(memory);
        var bytes = memory.ToArray();
        var journal = JsonSerializer.Deserialize<AmethystTransactionJournal>(bytes, Json)
            ?? throw new JsonException("transaction journal is empty");
        if (journal.SchemaVersion != JournalSchema) throw new InvalidOperationException($"transaction journal schema {journal.SchemaVersion} is unsupported; evidence was preserved and mutation is refused");
        if (journal.Id != id) throw new InvalidOperationException("transaction journal identity disagrees with its directory");
        ValidateJournal(journal);
        return journal;
    }

    void ValidateJournal(AmethystTransactionJournal journal)
    {
        if (string.IsNullOrWhiteSpace(journal.Operation) || !Path.IsPathFullyQualified(journal.LibraryPath) ||
            !Path.IsPathFullyQualified(journal.ManifestPath) || !Path.IsPathFullyQualified(journal.ManagerLockPath))
            throw new InvalidOperationException("transaction journal has invalid operation or context paths");
        if (LinuxFileIdentity.Canonical(journal.LibraryPath) != journal.LibraryPath ||
            StableIdentityString(LinuxFileIdentity.Of(journal.LibraryPath)) != journal.LibraryIdentity)
            throw new InvalidOperationException("transaction library identity changed; mutation is refused");
        if (journal.Units.Select(u => u.Id).Distinct(StringComparer.Ordinal).Count() != journal.Units.Count ||
            journal.Units.Any(u => (u.DependsOn ?? []).Any(d => !journal.Units.Any(x => x.Id == d))))
            throw new InvalidOperationException("transaction journal has duplicate units or invalid dependencies");
        if (journal.Artifacts.Select(a => a.Id).Distinct(StringComparer.Ordinal).Count() != journal.Artifacts.Count ||
            journal.Artifacts.Select(a => a.Destination).Distinct(StringComparer.OrdinalIgnoreCase).Count() != journal.Artifacts.Count)
            throw new InvalidOperationException("transaction journal has duplicate artifact identity or destination");
        foreach (var artifact in journal.Artifacts)
        {
            if (!journal.Units.Any(u => u.Id == artifact.UnitId) || string.IsNullOrWhiteSpace(artifact.Role))
                throw new InvalidOperationException("transaction artifact references an unknown unit or has no role");
            if (ValidateDestination(artifact.Destination, journal.LibraryPath, allowMissingLeaf: true) != artifact.Destination)
                throw new InvalidOperationException("transaction artifact path is not canonical");
            if (artifact.PayloadRelativePath is not null) ValidatePrivateRelativePath(artifact.PayloadRelativePath, "payloads/");
            if (artifact.BackupRelativePath is not null) ValidatePrivateRelativePath(artifact.BackupRelativePath, "backups/");
            if (artifact.PreparedSha256 is not null && !IsSha256(artifact.PreparedSha256) ||
                artifact.OriginalSha256 is not null && !IsSha256(artifact.OriginalSha256) ||
                artifact.CommittedSha256 is not null && !IsSha256(artifact.CommittedSha256))
                throw new InvalidOperationException("transaction artifact contains a malformed SHA-256 digest");
            var verifiedBackupReleased = journal.State == AmethystTransactionState.Verified && artifact.BackupRelativePath is null;
            if (artifact.OriginalExisted != (artifact.OriginalIdentity is not null && artifact.OriginalSha256 is not null) ||
                artifact.OriginalExisted && artifact.BackupRelativePath is null && !verifiedBackupReleased ||
                !artifact.OriginalExisted && artifact.BackupRelativePath is not null)
                throw new InvalidOperationException("transaction artifact original and recovery-copy metadata disagree");
        }
    }

    void ValidatePrivateRelativePath(string path, string expectedPrefix)
    {
        var parts = path.Split('/');
        if (!path.StartsWith(expectedPrefix, StringComparison.Ordinal) || parts.Length != 2 ||
            parts.Any(p => p.Length == 0 || p is "." or ".." || p.Contains('\\') || p.Contains(':')))
            throw new InvalidOperationException("transaction journal contains an unsafe private artifact path");
        var full = Path.GetFullPath(Path.Combine(TransactionDirectory("00000000000000000000000000000000"), path));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("transaction private artifact escapes state storage");
    }

    void WriteJournal(AmethystTransactionJournal journal)
    {
        using var root = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(_root);
        using var directory = LinuxAnchoredFileSystem.OpenRelativeDirectory(root, $"transactions/{ParseId(journal.Id)}");
        var temp = $"journal.{Guid.NewGuid():N}.tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(journal, Json);
        using (var file = LinuxAnchoredFileSystem.OpenFileAt(directory, temp, write: true, createNew: true))
        using (var stream = LinuxAnchoredFileSystem.Stream(file, FileAccess.Write))
        { stream.Write(bytes); stream.Flush(flushToDisk: true); LinuxAnchoredFileSystem.Sync(file); }
        LinuxAnchoredFileSystem.Rename(directory, temp, directory, "journal.json");
        LinuxAnchoredFileSystem.Sync(directory);
    }

    void WriteReceipt(AmethystTransactionJournal journal)
    {
        using var root = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(_root);
        using var directory = LinuxAnchoredFileSystem.OpenRelativeDirectory(root, $"transactions/{ParseId(journal.Id)}");
        var temp = $"receipt.{Guid.NewGuid():N}.tmp";
        using (var file = LinuxAnchoredFileSystem.OpenFileAt(directory, temp, write: true, createNew: true))
        using (var stream = LinuxAnchoredFileSystem.Stream(file, FileAccess.Write))
        { JsonSerializer.Serialize(stream, journal, Json); stream.Flush(flushToDisk: true); LinuxAnchoredFileSystem.Sync(file); }
        LinuxAnchoredFileSystem.Rename(directory, temp, directory, "receipt.json");
        LinuxAnchoredFileSystem.Sync(directory);
    }
}
