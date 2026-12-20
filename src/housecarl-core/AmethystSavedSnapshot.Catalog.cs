using System.Buffers.Binary;
using System.Text;
using Microsoft.Data.Sqlite;
using Org.BouncyCastle.Crypto.Digests;

namespace HousecarlCore;

public sealed partial class AmethystSavedSnapshot
{
    void ReadCatalog(bool? deploymentOverride)
    {
        _databaseIdentity = LinuxFileIdentity.Of(DatabasePath);
        using (var database = OpenDatabase(DatabasePath))
        {
            Execute(database, "BEGIN");
            SchemaVersion = Convert.ToInt32(Scalar(database, "PRAGMA user_version"));
            ProducerRulesRevision = MetaNumber(database, "rules_revision");
            if (MetaNumber(database, "engine_revision") != 1 ||
                AmethystReaderContracts.Find(SchemaVersion, ProducerRulesRevision) is null)
                throw new InvalidOperationException($"unsupported Amethyst filegraph schema or engine/rules revision; found schema {SchemaVersion}, rules {ProducerRulesRevision}; this build supports {AmethystReaderContracts.Supported}, engine 1");
            if (!Meta(database, "ready").AsSpan().SequenceEqual(new byte[] { 1 }))
                throw new InvalidOperationException("Amethyst filegraph catalog is not ready; refresh it in Amethyst");
            var inventory = MetaNumber(database, "inventory_generation");
            if (inventory == 0) throw new InvalidOperationException("Amethyst filegraph inventory is empty; refresh it in Amethyst");
            if (Convert.ToInt64(Scalar(database, "SELECT COUNT(*) FROM operations WHERE state NOT IN ('committed','failed')")) != 0)
                throw new InvalidOperationException("Amethyst has an unfinished filegraph operation; finish Refresh or recover Deploy/Restore in Amethyst");
            using (var foreignKeys = Command(database, "PRAGMA foreign_key_check"))
            using (var rows = foreignKeys.ExecuteReader())
                if (rows.Read()) throw new InvalidOperationException("Amethyst filegraph has broken joins; repair it with Amethyst Refresh");
            ReadProfile(database, inventory);
            ReadCandidates(database);
            ReadWinners(database, deploymentOverride);
            Execute(database, "ROLLBACK");
        }
    }

    void ReadProfile(SqliteConnection database, ulong inventory)
    {
        using var query = Command(database, "SELECT generation,inventory_generation,ready,intent_hash,rules_hash,intent_payload FROM profiles WHERE profile_id=$profile");
        using var row = query.ExecuteReader();
        if (!row.Read()) throw new InvalidOperationException($"selected Amethyst profile is absent from filegraph: '{ProfileDir}'; open and refresh that profile in Amethyst");
        var generation = row.GetInt64(0);
        if (generation <= 0 || row.GetInt64(2) != 1 || row.GetInt64(1) != checked((long)inventory))
            throw new InvalidOperationException("Amethyst profile graph is incomplete or behind its inventory; refresh the selected profile");
        var intentHash = row.GetFieldValue<byte[]>(3);
        var rulesHash = row.GetFieldValue<byte[]>(4);
        if (intentHash.Length != 24 || rulesHash.Length != 20)
            throw new InvalidOperationException("Amethyst profile fingerprints are malformed; refresh the selected profile");
        _intent = AmethystIntentPayload.Read(row.GetFieldValue<byte[]>(5));
        var intent = _intent.RootElement;
        if (intent.GetProperty("profile_id").GetString() != ProfileDir ||
            !PayloadBytes(intent.GetProperty("intent_hash")).AsSpan().SequenceEqual(intentHash) ||
            !PayloadBytes(intent.GetProperty("rules_hash")).AsSpan().SequenceEqual(rulesHash))
            throw new InvalidOperationException("Amethyst profile intent payload disagrees with its saved identity/fingerprints");
        if (!intent.GetProperty("loose_beats_archive").GetBoolean())
            throw new InvalidOperationException("unsupported Amethyst asset precedence for Skyrim; select a Skyrim SE profile");
        var digest = new Blake2bDigest(192);
        foreach (var name in new[] { "modlist.txt", "profile_state.json", "plugins.txt", "loadorder.txt" })
        {
            var label = Encoding.UTF8.GetBytes(name);
            digest.BlockUpdate(label, 0, label.Length);
            var bytes = Input(Path.Combine(ProfileDir, name), name is "modlist.txt" or "loadorder.txt") ?? new byte[] { 0 };
            digest.BlockUpdate(bytes, 0, bytes.Length);
        }
        var current = new byte[24]; digest.DoFinal(current, 0);
        if (!current.AsSpan().SequenceEqual(intentHash))
            throw new InvalidOperationException("Amethyst profile intent changed since its last saved filegraph; refresh the selected profile before reading");
        var vanillaArchivesOmitted = false;
        Provenance = new(ProfileDir, generation, inventory, vanillaArchivesOmitted);
    }

    /// <summary>Read only this profile's selected persisted variants; dynamic routing has already been performed by Amethyst.</summary>
    void ReadCandidates(SqliteConnection database)
    {
        var modEntries = _intent.RootElement.GetProperty("mods").EnumerateArray().ToList();
        for (var i = 0; i < modEntries.Count; i++) _modRanks[modEntries[i].GetProperty("key").GetString()!] = modEntries.Count - i;
        foreach (var name in new[] { "archive_order", "plugin_order" })
        {
            var ranks = name == "archive_order" ? _archiveRanks : _pluginRanks;
            long index = 1;
            foreach (var value in _intent.RootElement.GetProperty(name).EnumerateArray())
            {
                var key = value.GetString()!;
                ranks[name == "archive_order" ? key : key.ToLowerInvariant()] = index++;
            }
        }
        var mods = _intent.RootElement.GetProperty("mods").EnumerateArray().ToDictionary(
            m => m.GetProperty("key").GetString()!, m => (Variant: m.GetProperty("variant_key").GetString()!, Enabled: m.GetProperty("enabled").GetBoolean()), StringComparer.Ordinal);
        var specials = _intent.RootElement.GetProperty("special_variants").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        using (var query = Command(database, "SELECT m.name_key,pm.enabled,rv.variant_key FROM profile_mods pm JOIN mods m USING(mod_id) LEFT JOIN route_variants rv USING(variant_id) WHERE pm.profile_id=$profile"))
        using (var rows = query.ExecuteReader())
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            while (rows.Read())
            {
                var key = rows.GetString(0);
                if (!mods.TryGetValue(key, out var mod) || rows.IsDBNull(2) || mod.Variant != rows.GetString(2) || mod.Enabled != (rows.GetInt64(1) != 0))
                    throw new InvalidOperationException("Amethyst selected profile variants disagree with saved intent; refresh the profile");
                found.Add(key);
            }
            if (!found.SetEquals(mods.Keys)) throw new InvalidOperationException("Amethyst profile is missing required mod manifests; refresh the profile");
        }
        using (var query = Command(database, """
            SELECT c.candidate_id,c.provider_kind,m.name_display,m.name_key,t.target_key,d.path_key,
                   rf.source_rel,c.legacy_rel,rf.size,rf.mtime_ns,c.deployable,rv.variant_key,rf.mod_id,rv.mod_id,c.plugin_key,c.archive_key,rf.ordinal
            FROM candidates c JOIN route_variants rv USING(variant_id) JOIN mods m ON m.mod_id=rv.mod_id
            JOIN raw_files rf USING(file_id) JOIN destinations d USING(destination_id) JOIN targets t USING(target_id)
            """))
        using (var rows = query.ExecuteReader())
        {
            while (rows.Read())
            {
                var modKey = rows.GetString(3);
                var variant = rows.GetString(11);
                var selected = mods.TryGetValue(modKey, out var mod) ? mod.Variant : specials.GetValueOrDefault(modKey);
                if (selected != variant) continue;
                var kind = checked((int)rows.GetInt64(1));
                if (kind is < 0 or > 3 || rows.GetInt64(12) != rows.GetInt64(13))
                    throw new InvalidOperationException("Amethyst candidate kind or source-mod join is invalid");
                var name = rows.GetString(2);
                if (!specials.ContainsKey(modKey)) SafePart(name, "mod folder");
                var candidate = new Candidate(rows.GetInt64(0), kind, name, modKey, rows.GetString(4),
                    Relative(rows.GetFieldValue<byte[]>(5)), Relative(rows.GetFieldValue<byte[]>(6)), rows.GetString(7),
                    rows.GetInt64(8), rows.GetInt64(9), specials.ContainsKey(modKey) || mod.Enabled, rows.GetInt64(10) != 0, [], rows.IsDBNull(14) ? null : rows.GetString(14),
                    rows.IsDBNull(15) ? null : rows.GetString(15), checked((uint)rows.GetInt64(16)));
                AssetResolver.ValidateRelPath(candidate.LegacyRel);
                _candidates.Add(candidate.Id, candidate);
            }
        }
        using var identities = Command(database, "SELECT candidate_id,identity_key FROM candidate_identities");
        using var identitiesReader = identities.ExecuteReader();
        while (identitiesReader.Read())
            if (_candidates.TryGetValue(identitiesReader.GetInt64(0), out var candidate))
                candidate.Identities.Add(Convert.ToHexString(identitiesReader.GetFieldValue<byte[]>(1)));
        if (ProducerRulesRevision >= 19)
            ProviderNames = _candidates.Values
                .SelectMany(c => c.Kind == 3 ? new[] { c.Mod, Path.GetFileName(c.Source) } : new[] { c.ModKey == "[overwrite]" ? "overwrite" : c.Mod })
                .Concat(_intent.RootElement.GetProperty("mods").EnumerateArray().Select(m => m.GetProperty("name").GetString()!))
                .Append("Data").Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Use the same native snapshot restoration as Amethyst; its SQL winner projection can omit valid entries.</summary>

    static SqliteConnection OpenDatabase(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly,
            Pooling = false, Cache = SqliteCacheMode.Default, DefaultTimeout = 2 }.ToString());
        try { connection.Open(); Execute(connection, "PRAGMA query_only=ON"); Execute(connection, "PRAGMA busy_timeout=2000"); return connection; }
        catch { connection.Dispose(); throw; }
    }
    /// <summary>Create a constant SQL query, binding the canonical profile identity when requested.</summary>
    SqliteCommand Command(SqliteConnection connection, string sql)
    { var command = connection.CreateCommand(); command.CommandText = sql; if (sql.Contains("$profile")) command.Parameters.AddWithValue("$profile", ProfileDir); return command; }
    /// <summary>Execute a scalar constant query; missing values are invalid saved data.</summary>
    object Scalar(SqliteConnection connection, string sql) { using var command = Command(connection, sql); return command.ExecuteScalar() ?? throw new InvalidOperationException("Amethyst filegraph metadata is missing"); }
    /// <summary>Execute read-transaction/connection pragmas only; no schema or data writes are issued.</summary>
    static void Execute(SqliteConnection connection, string sql) { using var command = connection.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }
    /// <summary>Read one required metadata blob without changing the producer's catalog.</summary>
    static byte[] Meta(SqliteConnection connection, string key)
    { using var command = connection.CreateCommand(); command.CommandText = "SELECT value FROM meta WHERE key=$key"; command.Parameters.AddWithValue("$key", key); return command.ExecuteScalar() as byte[] ?? throw new InvalidOperationException($"Amethyst metadata '{key}' is missing"); }
    /// <summary>Decode one producer little-endian 64-bit counter; malformed counters refuse.</summary>
    static ulong MetaNumber(SqliteConnection connection, string key)
    { var bytes = Meta(connection, key); if (bytes.Length != 8) throw new InvalidOperationException($"Amethyst metadata '{key}' is malformed"); return BinaryPrimitives.ReadUInt64LittleEndian(bytes); }
}
