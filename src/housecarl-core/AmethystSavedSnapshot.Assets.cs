using System.Buffers.Binary;
using System.Text;
using Microsoft.Data.Sqlite;

namespace HousecarlCore;

public sealed partial class AmethystSavedSnapshot
{
    void ReadWinners(SqliteConnection database, bool? deploymentOverride)
    {
        // Testing 2f54fdd derives exclusive identities only for BG3 .pak files, never Skyrim.
        // Refuse an unexpected identity contract rather than emulate another game's suppression rules.
        if (_candidates.Values.Any(c => c.Identities.Count > 0))
            throw new InvalidOperationException("unsupported exclusive-identity candidates in a Skyrim saved filegraph");
        _nativeDeploymentMatches = AmethystNativeSnapshot.Read(database, ProfileDir, Provenance.Generation, Provenance.InventoryGeneration, SchemaVersion, ProducerRulesRevision, _deployMode, row =>
        {
            var ns = row.GetProperty("namespace").GetString() switch
            { "normal" => 0, "root" => 1, "archive" => 2, _ => throw new InvalidOperationException("unsupported Amethyst winner namespace") };
            var id = row.GetProperty("candidate_id").GetInt64();
            var destination = Relative(PayloadBytes(row.GetProperty("destination_key")));
            if (!_candidates.TryGetValue(id, out var candidate) || candidate.Namespace != ns || candidate.Destination != destination ||
                candidate.Target != row.GetProperty("target").GetString() || candidate.ModKey != row.GetProperty("mod_key").GetString() ||
                candidate.Source != Relative(PayloadBytes(row.GetProperty("source_rel"))) || !candidate.Enabled)
                throw new InvalidOperationException("Amethyst native snapshot winner joins are incomplete or inconsistent");
            if (candidate.Target != "game") throw new InvalidOperationException($"unsupported Skyrim filegraph target '{candidate.Target}'");
            if (!_winners.TryAdd((ns, destination), id)) throw new InvalidOperationException("Amethyst native snapshot contains duplicate winners");
        }, deploymentOverride);
        foreach (var candidate in _candidates.Values)
        {
            if (!candidate.Enabled || candidate.Target != "game" || (candidate.Kind != 3 && !candidate.Deployable)) continue;
            if (candidate.Kind != 3 && _intent.RootElement.GetProperty("disabled_plugin_paths").TryGetProperty(candidate.ModKey, out var disabled) &&
                !candidate.LegacyRel.Contains('/') && !candidate.LegacyRel.Contains('\\') &&
                disabled.EnumerateArray().Any(path => Encoding.UTF8.GetString(PayloadBytes(path)) == candidate.LegacyRel.ToLowerInvariant())) continue;
            if (!_providers.TryGetValue(candidate.Destination, out var providers)) _providers[candidate.Destination] = providers = [];
            providers.Add(candidate);
        }
        foreach (var providers in _providers.Values) providers.Sort((left, right) => SavedCopyRank(right).CompareTo(SavedCopyRank(left)));
        // A recorded winner must survive all saved selection checks; inconsistent data is never a guessed winner.
        foreach (var pair in _winners)
            if (!_providers.GetValueOrDefault(pair.Key.Destination, []).Any(c => c.Id == pair.Value))
                throw new InvalidOperationException("Amethyst saved winner is excluded by its own profile intent");
    }

    /// <summary>Order contenders by the pinned producer's saved ranks while preserving the native winner IDs.</summary>
    (long Primary, long Secondary, uint Ordinal, long Id) SavedCopyRank(Candidate candidate)
    {
        var normal = candidate.Kind == 2 ? long.MaxValue / 4 : _modRanks.GetValueOrDefault(candidate.ModKey);
        if (candidate.Kind != 3) return (normal, normal, candidate.Ordinal, candidate.Id);
        var archive = candidate.ArchiveKey is { } key ? _archiveRanks.GetValueOrDefault(key, normal) : normal;
        return candidate.PluginKey is { } plugin
            ? (long.MaxValue / 8 + _pluginRanks.GetValueOrDefault(plugin.ToLowerInvariant(), normal), archive, candidate.Ordinal, candidate.Id)
            : (archive, normal, candidate.Ordinal, candidate.Id);
    }

    /// <summary>Read plugin order and activation from the already-hashed profile inputs; file ownership comes only from the graph.</summary>
    Mo2Composition ReadComposition()
    {
        var mods = _intent.RootElement.GetProperty("mods").EnumerateArray().ToList();
        var enabled = mods.Where(m => m.GetProperty("enabled").GetBoolean()).Select(m => m.GetProperty("name").GetString()!).ToList();
        var disabled = mods.Where(m => !m.GetProperty("enabled").GetBoolean()).Select(m => m.GetProperty("name").GetString()!).ToList();
        var ordered = Lines("loadorder.txt").Select(p => p.TrimStart('*')).ToList();
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inactive = new List<string>();
        foreach (var name in Lines("plugins.txt"))
            if (name.StartsWith('*')) active.Add(name[1..]); else inactive.Add(name);
        var forced = EngineImplicitPluginNames().Where(name => ResolveAssets(name).FirstOrDefault()?.Kind == AssetKind.Loose)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var implicitNames = ordered.Concat(forced).Where(name => !active.Contains(name) && forced.Contains(name, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        inactive.RemoveAll(name => active.Contains(name) || implicitNames.Contains(name, StringComparer.OrdinalIgnoreCase));
        inactive.AddRange(ordered.Where(name => !active.Contains(name) && !implicitNames.Contains(name, StringComparer.OrdinalIgnoreCase)
            && !inactive.Contains(name, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase));
        return new(enabled, disabled, ordered, active, inactive, implicitNames);
    }

    /// <summary>Resolve active plugin filenames through saved Data winners and the distinct vanilla backup.</summary>
    IReadOnlyList<string> ResolvePlugins()
    {
        var paths = new List<string>();
        var explicitActive = Composition.ActivePluginNames;
        foreach (var plugin in _enginePluginNames)
        {
            SafePart(plugin, "plugin filename");
            var sources = ResolveAssets(plugin);
            if (sources.Count == 0 || sources[0].Kind != AssetKind.Loose)
            {
                if (!explicitActive.Contains(plugin)) { _vanillaArchiveCoverageIncomplete = true; continue; }
                throw new InvalidOperationException($"active plugin '{plugin}' has no saved filegraph or vanilla source; refresh Amethyst");
            }
            paths.Add(sources[0].LooseFilePath!);
        }
        return paths;
    }

    /// <summary>Read exact sources for one Data-relative asset. Saved root winners overlay normal winners; loose wins over archive.</summary>
    /// <param name="relative">Validated Bethesda Data-relative path.</param>
    /// <returns>Recorded winners first within each namespace; additional saved copies never choose the winner.</returns>
    public IReadOnlyList<PlacementSource> ResolveAssets(string relative) => ResolveAssets(relative, null);

    internal IReadOnlyList<PlacementSource> ResolveAssets(string relative, string? stagedLoosePath)
    {
        var rel = AssetResolver.ValidateRelPath(relative).Replace('\\', '/');
        var destination = "Data/" + rel;
        var result = new List<PlacementSource>();
        if (_providers.TryGetValue(destination, out var candidates))
        {
            foreach (var ns in new[] { 1, 0, 2 })
            {
                if (!_winners.TryGetValue((ns, destination.ToLowerInvariant()), out var winner))
                    winner = _winners.FirstOrDefault(p => p.Key.Namespace == ns && p.Key.Destination.Equals(destination, StringComparison.OrdinalIgnoreCase)).Value;
                if (winner == 0) continue;
                foreach (var candidate in candidates.Where(c => c.Namespace == ns && EngineArchiveActive(c)).OrderByDescending(c => c.Id == winner))
                {
                    var path = SourcePath(candidate, stagedLoosePath);
                    result.Add(candidate.Kind == 3
                        ? new(Path.GetFileName(path), AssetKind.Bsa, null, path, candidate.LegacyRel.Replace('/', '\\'), OwningMod: candidate.Mod)
                        : new(candidate.ModKey == "[overwrite]" ? "overwrite" : candidate.Mod, AssetKind.Loose, path, null, rel.Replace('/', '\\')));
                }
            }
        }
        var vanilla = VanillaFile(rel);
        if (vanilla is not null)
        {
            var source = new PlacementSource("Data", AssetKind.Loose, vanilla, null, rel.Replace('/', '\\'));
            var firstArchive = result.FindIndex(s => s.Kind == AssetKind.Bsa);
            result.Insert(firstArchive < 0 ? result.Count : firstArchive, source);
        }
        return result;
    }

    /// <summary>Saved Data-relative asset keys; this does not discover out-of-band staging additions.</summary>
    public IEnumerable<string> AssetPaths => _winners.Keys.Where(k => k.Namespace != 2 ||
            _providers.GetValueOrDefault(k.Destination, []).Any(c => c.Kind == 3 && EngineArchiveActive(c)))
        .Select(k => k.Destination).Where(d => d.StartsWith("data/", StringComparison.OrdinalIgnoreCase))
        .Select(d => d[5..].Replace('/', '\\')).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names in this capture's selected variants, including disabled donors; never probes staging folders.</summary>
    public bool HasSavedProvider(string name) => _candidates.Values.Any(c => Named(c, name));

    public bool HasActiveProvider(string name) => _providers.Values.Any(copies => copies.Any(c => EngineArchiveActive(c) && Named(c, name)));

    /// <summary>Native archive contender order is preserved; plugin activation and INI loading determine engine eligibility.</summary>
    bool EngineArchiveActive(Candidate candidate) => candidate.Kind != 3 || candidate.PluginKey is null ||
        _enginePluginStems.Contains(candidate.PluginKey) || _iniArchiveNames.Contains(Path.GetFileName(candidate.Source));

    bool Named(Candidate c, string name) => AssetSourceSelection.NameMatches(
        c.Kind == 3 ? Path.GetFileName(c.Source) : c.ModKey == "[overwrite]" ? "overwrite" : c.Mod,
        c.Kind == 3 ? c.Mod : null, name, ProviderNames);

    /// <summary>An explicit donor read from the selected saved variant, respecting routing and file exclusions.</summary>
    public OffOrderLookup ResolveNamedAsset(string? provider, string relative)
    {
        if (string.IsNullOrWhiteSpace(provider)) return OffOrderLookup.NotConsulted;
        var destination = "Data/" + AssetResolver.ValidateRelPath(relative).Replace('\\', '/');
        if (!HasSavedProvider(provider))
            throw new InvalidOperationException($"Provider '{provider}' is not in Amethyst's saved inventory; Refresh the selected profile before reading it");
        var choices = _candidates.Values.Where(c => Named(c, provider) && c.Target == "game"
            && c.Destination.Equals(destination, StringComparison.OrdinalIgnoreCase) && (c.Kind == 3 || c.Deployable))
            .OrderBy(c => c.Kind == 3).ThenByDescending(SavedCopyRank).ToList();
        if (choices.Count == 0) return new(null, OffOrderReason.NoCopyInFolder);
        var candidate = choices[0];
        var path = SourcePath(candidate);
        var copy = candidate.Kind == 3
            ? new PlacementSource(provider, AssetKind.Bsa, null, path, candidate.LegacyRel.Replace('/', '\\'),
                OffOrder: true, OwningMod: candidate.Mod, OwnerEnabled: candidate.Enabled)
            : new PlacementSource(provider, AssetKind.Loose, path, null, relative, OffOrder: true, OwnerEnabled: candidate.Enabled);
        return new(copy, OffOrderReason.Found);
    }

    /// <summary>A value from the already-captured effective INIs, with SkyrimCustom overriding Skyrim key by key.</summary>
    public (string? Value, string Ini) IniValue(string section, string key)
        => ReadIniValue(section, key, allowEmpty: false);

    /// <summary>Archive lists also accept an explicit empty override, which clears the inherited list.</summary>
    (string? Value, string Ini) ReadIniValue(string section, string key, bool allowEmpty)
    {
        foreach (var name in new[] { "SkyrimCustom.ini", "Skyrim.ini" })
        {
            if (!_effectiveIniPaths.TryGetValue(name, out var path) || CapturedInput(path) is not { } bytes) continue;
            bool inside = false;
            using var input = new MemoryStream(bytes, writable: false);
            using var reader = new StreamReader(input, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } raw)
            {
                var line = raw.Trim();
                if (line.StartsWith('[')) { inside = line.Equals("[" + section + "]", StringComparison.OrdinalIgnoreCase); continue; }
                if (!inside || line.StartsWith(';') || line.StartsWith('#')) continue;
                var eq = line.IndexOf('=');
                if (eq >= 0 && line[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)
                    && line[(eq + 1)..].Trim() is { } value && (allowEmpty || value.Length > 0))
                    return (value, path);
            }
        }
        return (null, _effectiveIniPaths.GetValueOrDefault("Skyrim.ini") ?? "captured Amethyst effective INIs");
    }

    /// <summary>Give Mutagen a private, exact set of winning tables, including split folders and archive providers.
    /// It must never discover a disabled table beside another table or the plugin itself.</summary>
    internal (string Strings, string Archives) StringFolders(string pluginPath, Mutagen.Bethesda.Strings.Language language)
    {
        var cacheKey = Path.GetFullPath(pluginPath) + ":" + language;
        if (_stringFolders.TryGetValue(cacheKey, out var found)) return found;
        _stringScratch ??= Directory.CreateTempSubdirectory("hc-amethyst-strings-").FullName;
        var folder = Path.Combine(_stringScratch, _stringFolders.Count.ToString());
        Directory.CreateDirectory(folder);
        var archiveFolder = Path.Combine(folder, "archives");
        Directory.CreateDirectory(archiveFolder);
        // Read the fixed TES4 flags directly: the generic header reader opens through ReadFor and would recurse here.
        Span<byte> header = stackalloc byte[12];
        using (var stream = File.OpenRead(pluginPath)) stream.ReadExactly(header);
        if (!header[..4].SequenceEqual("TES4"u8)) throw new InvalidOperationException("String source has no TES4 header");
        if ((BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) & 0x80) != 0)
        {
            string? donor = null;
            if (!OrderedPluginPaths.Contains(Path.GetFullPath(pluginPath), StringComparer.Ordinal))
            {
                var candidate = _candidates.Values.FirstOrDefault(c => c.Kind != 3
                    && Path.GetFullPath(Path.Combine(ModsDir, c.Mod, c.Source)) == Path.GetFullPath(pluginPath));
                if (candidate is null) throw new InvalidOperationException("Localized source is outside Amethyst's saved inventory; Refresh the selected profile before reading");
                donor = candidate.Mod;
            }
            using var resolver = AssetResolver.BuildSavedSnapshot(this);
            foreach (var kind in LocalizedStrings.Kinds)
            {
                var name = $"{Path.GetFileNameWithoutExtension(pluginPath)}_{language}.{kind}";
                var relative = "Strings/" + name;
                var copy = donor is null ? resolver.ResolveForPlacement(relative).Sources.FirstOrDefault()
                    : ResolveNamedAsset(donor, relative).Source;
                // A localized plugin need not use every table kind; unresolved references retain the read engine's explicit diagnostic.
                if (copy is null) continue;
                var (bytes, error) = AssetResolver.ReadPlacementSource(copy);
                if (bytes is null) throw new GameLanguageRefusedException($"Could not read saved string table {name}: {error}");
                File.WriteAllBytes(Path.Combine(folder, name), bytes);
            }
        }
        return _stringFolders[cacheKey] = (folder, archiveFolder);
    }

    /// <summary>Remove only private string-table copies after the request's overlays have closed.</summary>
    public void ReleaseStringFiles()
    {
        if (_stringScratch is { } root) Directory.Delete(root, recursive: true);
        _stringScratch = null;
        _stringFolders.Clear();
    }

    /// <summary>Top-level Data files supplied by an enabled saved loose provider; never discovers new staging files.</summary>
    public IReadOnlyCollection<string> LooseRootFiles(string provider) => _providers.Values.SelectMany(p => p)
        .Where(c => c.Kind != 3 && Named(c, provider)
            && c.Destination.StartsWith("data/", StringComparison.OrdinalIgnoreCase) && !c.Destination[5..].Contains('/'))
        .Select(c => c.Destination[5..]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Archive provenance from selected saved members, for consumers that need the owning mod/plugin.</summary>
    public IReadOnlyList<ActiveArchive> SavedArchives() => _providers.Values.SelectMany(p => p).Where(c => c.Kind == 3 && EngineArchiveActive(c))
        .GroupBy(c => (c.Mod, c.Source)).Select(g =>
        {
            var candidate = g.First();
            var plugin = _enginePluginNames.FirstOrDefault(p => Path.GetFileNameWithoutExtension(p).Equals(candidate.PluginKey, StringComparison.OrdinalIgnoreCase));
            var rank = plugin is null ? -1 : Array.IndexOf(_enginePluginNames, plugin);
            return new ActiveArchive(SourcePath(candidate), plugin ?? ArchiveDiscovery.IniArchiveOwner, rank, candidate.Mod);
        }).Concat(VanillaArchives).ToList();

    /// <summary>Recorded plugin copies, including disabled providers, for source/header diagnostics; no directory rescan.</summary>
    public IReadOnlyList<PluginFileHit> PluginCopies(string filename)
    {
        SafePart(filename, "plugin filename");
        var copies = _candidates.Values.Where(c => c.Kind != 3 && Path.GetFileName(c.Destination).Equals(filename, StringComparison.OrdinalIgnoreCase))
            .GroupBy(c => (c.Mod, c.Source)).Select(g => g.First())
            .Select(c => new PluginFileHit(SourcePath(c), $"saved mod '{c.Mod}'", c.Enabled)).ToList();
        var vanilla = VanillaFile(filename);
        if (vanilla is not null) copies.Add(new(vanilla, "vanilla Data", true));
        return copies;
    }

    /// <summary>Root-level Data plugins from a named saved provider, retaining exact source identities and stamps.</summary>
    public IReadOnlyList<string> ProviderPluginPaths(string provider)
    {
        if (!HasSavedProvider(provider))
            return [];
        return _candidates.Values.Where(c => c.Kind != 3 && c.Deployable && c.Target == "game" && Named(c, provider)
                && c.Destination.StartsWith("Data/", StringComparison.OrdinalIgnoreCase) && !c.Destination[5..].Contains('/')
                && Path.GetExtension(c.Destination).ToLowerInvariant() is ".esp" or ".esm" or ".esl")
            .GroupBy(c => (c.Mod, c.Source)).Select(g => g.First())
            .OrderBy(c => Path.GetFileName(c.Destination), StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Source, StringComparer.Ordinal).Select(candidate => SourcePath(candidate)).ToArray();
    }

    /// <summary>Locate an inactive source from the saved inventory, without rescanning staging priorities.</summary>
    public string? LocatePlugin(string filename, string? mod = null)
    {
        SafePart(filename, "plugin filename");
        var candidates = _candidates.Values.Where(c => c.Kind != 3 && Path.GetFileName(c.Destination).Equals(filename, StringComparison.OrdinalIgnoreCase)
            && (mod is null || AssetSourceSelection.NameMatches(c.Mod, null, mod, ProviderNames))).GroupBy(c => (c.Mod, c.Source)).Select(g => g.First()).ToList();
        if (candidates.Count > 1) throw new InvalidOperationException($"'{filename}' has several saved sources; specify source.mod to choose one");
        return candidates.Count == 1 ? SourcePath(candidates[0]) : mod is null ? VanillaFile(filename) : null;
    }

    /// <summary>Validate a candidate's exact source and catalog stamps, then retain its identity for final revalidation.</summary>
    string SourcePath(Candidate candidate, string? stagedLoosePath = null)
    {
        var root = candidate.ModKey switch { "[overwrite]" => OverwriteDir, "[root_folder]" => RootFolderDir, _ => Path.Combine(ModsDir, candidate.Mod) };
        var path = Path.Combine(root, candidate.Source);
        var canonicalRoot = Root(root);
        var actual = LinuxFileIdentity.Canonical(path);
        if (!actual.StartsWith(canonicalRoot + "/", StringComparison.Ordinal)) throw new InvalidOperationException($"saved source escapes its provider root: '{path}'");
        var stamp = LinuxFileIdentity.Of(path);
        bool selectedStagedCopy = candidate.Kind != 3 && string.Equals(path, stagedLoosePath, StringComparison.Ordinal)
            && actual == path && _readSources.TryGetValue(path, out var readStamp) && readStamp == stamp;
        if (!selectedStagedCopy && ((long)stamp.Size != candidate.Size || stamp.MtimeNs != candidate.MtimeNs))
            throw new InvalidOperationException($"Amethyst saved source changed: '{path}'; refresh the selected profile before reading");
        RememberSource(path, stamp);
        return path;
    }

    /// <summary>Find a case-preserving vanilla file only inside the distinct vanilla root; ambiguity refuses.</summary>
    string? VanillaFile(string relative, bool trackArchiveAbsence = false)
    {
        if (trackArchiveAbsence) SafePart(relative, "vanilla archive filename");
        var current = VanillaDataDir;
        foreach (var part in relative.Replace('\\', '/').Split('/'))
        {
            var entries = Directory.EnumerateFileSystemEntries(current).Where(p => Path.GetFileName(p).Equals(part, StringComparison.OrdinalIgnoreCase)).ToList();
            if (entries.Count == 0)
            {
                if (trackArchiveAbsence) _absentVanillaArchives.Add(relative);
                return null;
            }
            if (entries.Count > 1) throw new InvalidOperationException($"vanilla paths differ only by case under '{current}'");
            current = entries[0];
        }
        if (!File.Exists(current))
        {
            if (trackArchiveAbsence) throw new InvalidOperationException($"vanilla archive '{relative}' is not an accessible file; repair its source and retry");
            return null;
        }
        var canonical = LinuxFileIdentity.Canonical(current);
        if (!canonical.StartsWith(VanillaDataDir + "/", StringComparison.Ordinal)) throw new InvalidOperationException("vanilla file escapes its source root");
        RememberSource(current, LinuxFileIdentity.Of(current));
        return current;
    }

    /// <summary>Detect a source that changed after an earlier read in this call.</summary>
    void RememberSource(string path, LinuxFileIdentity stamp)
    {
        if (_readSources.TryGetValue(path, out var earlier) && earlier != stamp) throw new InvalidOperationException($"source changed during the call: '{path}'; retry");
        _readSources[path] = stamp;
    }
}
