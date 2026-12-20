namespace HousecarlCore;

public sealed partial class AmethystSavedSnapshot
{
    /// <summary>Revalidate profile/configuration, canonical roots, database identity/generation and all observed sources.</summary>
    public void CheckUnchanged() => CheckUnchanged(transactionOutputs: null);

    /// <summary>Revalidate saved inputs while excluding files the active transaction has deliberately replaced.</summary>
    public void CheckUnchanged(IReadOnlySet<string>? transactionOutputs, IReadOnlySet<string>? transactionDirectories = null)
    {
        foreach (var (path, expected) in _inputs)
        {
            var bytes = ReadInput(path, false);
            var identity = bytes is null ? (LinuxFileIdentity?)null : LinuxFileIdentity.Of(path);
            if (expected.Identity != identity || !(expected.Bytes is null ? bytes is null : bytes is not null && expected.Bytes.AsSpan().SequenceEqual(bytes)))
                throw new InvalidOperationException($"Amethyst configuration or profile changed during the call: '{path}'; retry after Refresh");
        }
        foreach (var (path, canonical) in _roots)
            if (LinuxFileIdentity.Canonical(path) != canonical) throw new InvalidOperationException($"Amethyst source root changed during the call: '{path}'; retry");
        if (_absentVanillaArchives.Count > 0)
        {
            var appeared = Directory.EnumerateFileSystemEntries(VanillaDataDir).Select(Path.GetFileName)
                .FirstOrDefault(name => name is not null && _absentVanillaArchives.Contains(name));
            if (appeared is not null) throw new InvalidOperationException($"vanilla archive appeared during the call: '{appeared}'; retry");
        }
        foreach (var (directory, expected) in _inputDirectories)
        {
            var actual = Directory.Exists(directory)
                ? Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).Where(n => n is not null).Cast<string>()
                    .Where(n => expected.Contains(n, StringComparer.Ordinal) || n.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(n => n, StringComparer.Ordinal).ToArray()
                : [];
            if (!actual.SequenceEqual(expected, StringComparer.Ordinal)) throw new InvalidOperationException($"Amethyst VFS or effective INI directory changed during the call: '{directory}'; retry");
        }
        foreach (var (directory, expected) in _strictDirectoryListings)
        {
            var actual = Directory.Exists(directory)
                ? Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).Where(name => name is not null)
                    .Cast<string>().Order(StringComparer.Ordinal).ToArray()
                : [];
            if (!actual.SequenceEqual(expected, StringComparer.Ordinal))
                throw new InvalidOperationException($"Amethyst profile set changed during deployment verification: '{directory}'; retry");
        }
        foreach (var (directory, expected) in _papyrusSourceDirectories)
        {
            var actual = Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                    .Select(Path.GetFileName).Where(n => n is not null && n.EndsWith(".psc", StringComparison.OrdinalIgnoreCase))
                    .Cast<string>().OrderBy(n => n, StringComparer.Ordinal).ToArray()
                : [];
            if (!actual.SequenceEqual(expected, StringComparer.Ordinal))
                throw new InvalidOperationException($"Papyrus import source listing changed during the call: '{directory}'; retry");
        }
        foreach (var (directory, expected) in _papyrusTreeListings)
        {
            var actual = ReadPapyrusDirectoryListing(directory);
            // Only new entries created by this transaction may be added to an input-tree listing. An old entry
            // disappearing, an unrelated addition, and every captured input's bytes still require an exact match.
            actual = actual.Where(entry => expected.Contains(entry, StringComparer.Ordinal)
                || !(entry.StartsWith("F:", StringComparison.Ordinal) && transactionOutputs?.Contains(Path.Combine(directory, entry[2..])) == true
                    || entry.StartsWith("D:", StringComparison.Ordinal) && transactionDirectories?.Contains(Path.Combine(directory, entry[2..])) == true)).ToArray();
            if (!actual.SequenceEqual(expected, StringComparer.Ordinal))
                throw new InvalidOperationException($"Papyrus source/PEX directory changed during the call: '{directory}'; retry");
        }
        foreach (var (directory, expected) in _watchedEntries)
        {
            var actual = Directory.Exists(directory)
                ? Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).Where(n => n is not null)
                    .Cast<string>().Where(n => _watchedCandidates[directory].Contains(n, StringComparer.Ordinal)).OrderBy(n => n, StringComparer.Ordinal).ToArray()
                : [];
            if (!actual.SequenceEqual(expected, StringComparer.Ordinal))
                throw new InvalidOperationException($"Amethyst VFS or implicit-plugin source state changed during the call: '{directory}'; retry");
        }
        var identityNow = LinuxFileIdentity.Of(DatabasePath);
        if ((identityNow.DeviceMajor, identityNow.DeviceMinor, identityNow.Inode) != (_databaseIdentity.DeviceMajor, _databaseIdentity.DeviceMinor, _databaseIdentity.Inode))
            throw new InvalidOperationException("Amethyst filegraph database was replaced during the call; retry");
        using var database = OpenDatabase(DatabasePath);
        Execute(database, "BEGIN");
        if (MetaNumber(database, "inventory_generation") != Provenance.InventoryGeneration ||
            Convert.ToInt32(Scalar(database, "PRAGMA user_version")) != SchemaVersion ||
            !Meta(database, "ready").AsSpan().SequenceEqual(new byte[] { 1 }) ||
            MetaNumber(database, "rules_revision") != ProducerRulesRevision || MetaNumber(database, "engine_revision") != 1 ||
            Convert.ToInt64(Scalar(database, "SELECT COUNT(*) FROM operations WHERE state NOT IN ('committed','failed')")) != 0)
            throw new InvalidOperationException("Amethyst filegraph inventory changed during the call; retry after Refresh");
        using var query = Command(database, "SELECT generation,inventory_generation,ready FROM profiles WHERE profile_id=$profile");
        using var row = query.ExecuteReader();
        if (!row.Read() || row.GetInt64(0) != Provenance.Generation || row.GetInt64(1) != checked((long)Provenance.InventoryGeneration) || row.GetInt64(2) != 1)
            throw new InvalidOperationException("Amethyst filegraph generation changed during the call; retry");
        foreach (var (path, stamp) in _readSources)
            if ((transactionOutputs is null || !transactionOutputs.Contains(Path.GetFullPath(path))) && LinuxFileIdentity.Of(path) != stamp)
                throw new InvalidOperationException($"source changed during the call: '{path}'; retry");
    }
}
