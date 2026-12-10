using System.Buffers.Binary;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using MessagePack;
using Microsoft.Data.Sqlite;
using Org.BouncyCastle.Crypto.Digests;

namespace HousecarlCore;

/// <summary>A complete saved schema-9 or schema-10 filegraph, restored by its matching pinned native reader.</summary>
public sealed class AmethystSavedSnapshot
{
    /// <summary>The tested producer contract, Amethyst 2.5.5-beta.1 / stable 2.5.4; native API 13, schema 9 and engine 1.</summary>
    public const ulong RulesRevision = 13;
    /// <summary>The captured producer contract; revalidation must match the same pair, not merely another supported pair.</summary>
    internal int SchemaVersion { get; private set; }
    internal ulong ProducerRulesRevision { get; private set; }
    /// <summary>Exact captured contract retained by durable staging and recovery journals.</summary>
    public string ProducerContract => $"amethyst-schema{SchemaVersion}-engine1-rules{ProducerRulesRevision}";
    public IReadOnlyCollection<string>? ProviderNames { get; private set; }
    /// <summary>The selected profile and catalog generation, with an unverified-freshness warning.</summary>
    public AmethystSnapshotProvenance Provenance { get; private set; } = null!;
    /// <summary>Canonical profile folder selected by deploy_state.json.</summary>
    public string ProfileDir { get; private set; } = "";
    /// <summary>Amethyst root containing the selected profile folder tree.</summary>
    public string ProfileRoot { get; private set; } = "";
    /// <summary>Whether this profile has an isolated staging library rather than sharing the root mods library.</summary>
    public bool ProfileSpecificMods { get; private set; }
    /// <summary>Profile directories that use this transaction's shared library and must each be deployment-checked.</summary>
    public IReadOnlyList<string> SharedLibraryProfileDirs { get; private set; } = [];
    /// <summary>Schema-v1 manifest used to select this saved profile.</summary>
    public string ManifestPath { get; private set; } = "";
    /// <summary>Effective staging mods root; shared or profile-specific.</summary>
    public string ModsDir { get; private set; } = "";
    /// <summary>Effective overwrite provider root.</summary>
    public string OverwriteDir { get; private set; } = "";
    /// <summary>Effective root-folder provider root.</summary>
    public string RootFolderDir { get; private set; } = "";
    /// <summary>Effective game installation root, including a non-default profile's override.</summary>
    public string GameDir { get; private set; } = "";
    /// <summary>Effective selected Proton prefix from profile settings, falling back to the Amethyst paths manifest.</summary>
    public string? PrefixPath { get; private set; }
    /// <summary>The validated vanilla Data source selected for the saved deployment mode.</summary>
    public string VanillaDataDir { get; private set; } = "";
    /// <summary>The validated physical or shadow-tree Data destination for this profile.</summary>
    public string DeploymentDataDir { get; private set; } = "";
    /// <summary>Whether the selected profile has a validated current shadow-tree VFS deployment.</summary>
    public bool UsesShadowTreeVfs { get; private set; }
    /// <summary>True only when Amethyst's native committed plan matches this profile generation and saved deployment mode.</summary>
    public bool DeploymentTargetVerified { get; private set; }
    /// <summary>Whether the selected saved profile currently records a deployment, rather than only an undeployed staging view.</summary>
    public bool DeploymentIsActive => _deploymentExpected;
    /// <summary>Directory containing the effective Skyrim.ini source, when present.</summary>
    public string? EffectiveIniDir { get; private set; }
    /// <summary>Engine-loaded vanilla archives whose activation is established by Skyrim.ini and saved plugin state.</summary>
    public IReadOnlyList<ActiveArchive> VanillaArchives { get; private set; } = [];
    /// <summary>The profile's saved filegraph catalog.</summary>
    public string DatabasePath { get; private set; } = "";
    /// <summary>Existing Amethyst native filegraph lock adjacent to its selected library catalog.</summary>
    public string ManagerLockPath => Path.Combine(Path.GetDirectoryName(DatabasePath)!, "filegraph.lock");
    /// <summary>Stable hashes of captured input contents, for transaction provenance.</summary>
    public IReadOnlyList<string> InputSha256 => _inputs.Values.Where(x => x.Bytes is not null)
        .Select(x => Convert.ToHexString(SHA256.HashData(x.Bytes!)).ToLowerInvariant()).Order(StringComparer.Ordinal).ToArray();
    /// <summary>Profile text composition, used only for plugin order/activation and user diagnostics.</summary>
    public Mo2Composition Composition { get; private set; } = null!;
    /// <summary>Exact staged or vanilla paths of active plugins, in the profile's load order.</summary>
    public IReadOnlyList<string> OrderedPluginPaths { get; private set; } = [];
    /// <summary>Captured input contents and identity stamps, including absent optional files.</summary>
    readonly Dictionary<string, (byte[]? Bytes, LinuxFileIdentity? Identity)> _inputs = new(StringComparer.Ordinal);
    /// <summary>Source identities observed during this call; checked again before publishing its results.</summary>
    readonly Dictionary<string, LinuxFileIdentity> _readSources = new(StringComparer.Ordinal);
    /// <summary>New result artifacts created during this call, removable if final validation refuses.</summary>
    readonly Dictionary<string, byte[]?> _artifacts = new(StringComparer.Ordinal);
    readonly Dictionary<string, (LinuxFileIdentity Directory, LinuxFileIdentity File)> _newExternalArtifacts = new(StringComparer.Ordinal);
    /// <summary>Canonical source roots, used to refuse escaping links and root changes during a call.</summary>
    readonly Dictionary<string, string> _roots = new(StringComparer.Ordinal);
    /// <summary>Directory listings that participated in effective INI and VFS state selection.</summary>
    readonly Dictionary<string, string[]> _inputDirectories = new(StringComparer.Ordinal);
    readonly Dictionary<string, string[]> _strictDirectoryListings = new(StringComparer.Ordinal);
    readonly Dictionary<string, string[]> _papyrusSourceDirectories = new(StringComparer.Ordinal);
    readonly Dictionary<string, string[]> _papyrusTreeListings = new(StringComparer.Ordinal);
    readonly HashSet<string> _protectedRoots = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _effectiveIniPaths = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (string Strings, string Archives)> _stringFolders = new(StringComparer.Ordinal);
    string? _stringScratch;
    readonly Dictionary<string, string[]> _watchedEntries = new(StringComparer.Ordinal);
    readonly Dictionary<string, string[]> _watchedCandidates = new(StringComparer.Ordinal);
    /// <summary>Configured or plugin-bound archives confirmed absent from the vanilla root; appearance invalidates this capture.</summary>
    readonly HashSet<string> _absentVanillaArchives = new(StringComparer.OrdinalIgnoreCase);
    byte[]? _cccBytes;
    string? _cccPath;
    bool _vanillaArchiveCoverageIncomplete;
    bool _deploymentExpected;
    bool _nativeDeploymentMatches;
    string _deployMode = "hardlink";
    static readonly string[] SkyrimImplicitMasters = ["Skyrim.esm", "Update.esm", "Dawnguard.esm", "HearthFires.esm", "Dragonborn.esm"];
    string[] _enginePluginNames = [];
    HashSet<string> _enginePluginStems = new(StringComparer.OrdinalIgnoreCase);
    HashSet<string> _iniArchiveNames = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>All candidate rows of the profile's selected variants, including disabled-mod source lookup.</summary>
    readonly Dictionary<long, Candidate> _candidates = [];
    /// <summary>Producer-restored winners, indexed by their saved namespace and destination key.</summary>
    readonly Dictionary<(int Namespace, string Destination), long> _winners = [];
    /// <summary>Saved contenders per destination; engine activation filters plugin-bound archives at read time.</summary>
    readonly Dictionary<string, List<Candidate>> _providers = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Saved ranks order contenders when engine activation excludes the producer's recorded winner.</summary>
    readonly Dictionary<string, long> _modRanks = [], _archiveRanks = [], _pluginRanks = [];
    /// <summary>The database path identity at capture, independent of WAL or main-file content stamps.</summary>
    LinuxFileIdentity _databaseIdentity;
    /// <summary>Saved intent used only during capture, then disposed; it is never substituted for live freshness evidence.</summary>
    JsonDocument _intent = null!;

    /// <summary>One persisted provider's destination, exact source, saved variant, and catalog content stamp.</summary>
    /// <param name="Id">Candidate identifier used by saved winner rows.</param>
    /// <param name="Kind">Producer kind: loose 0, root 1, overwrite 2, archive member 3.</param>
    /// <param name="Mod">Exact source mod folder or special provider name.</param>
    /// <param name="ModKey">Producer's normalized mod identity.</param>
    /// <param name="Target">Producer destination domain; Skyrim's game domain is supported here.</param>
    /// <param name="Destination">Safe game-relative key; casing does not choose the winner.</param>
    /// <param name="Source">Exact native source-relative path, preserved from UTF-8 bytes.</param>
    /// <param name="LegacyRel">Producer's archive-entry or post-strip path.</param>
    /// <param name="Size">Raw source file size, including the archive size for an archive member.</param>
    /// <param name="MtimeNs">Raw source last-write time in nanoseconds.</param>
    /// <param name="Enabled">Whether the saved profile enables this provider.</param>
    /// <param name="Deployable">Whether the producer permits deployment of a loose candidate.</param>
    /// <param name="Identities">Producer's saved exclusive identity groups, unsupported for this Skyrim contract.</param>
    /// <param name="PluginKey">Producer's plugin binding for an archive; never inferred from its staged folder.</param>
    /// <param name="ArchiveKey">Producer's saved composite archive identity.</param>
    /// <param name="Ordinal">Producer's inventory ordering of this raw file.</param>
    sealed record Candidate(long Id, int Kind, string Mod, string ModKey, string Target,
        string Destination, string Source, string LegacyRel, long Size, long MtimeNs,
        bool Enabled, bool Deployable, List<string> Identities, string? PluginKey, string? ArchiveKey, uint Ordinal)
    {
        /// <summary>The namespace dictated by the producer's stored provider kind.</summary>
        public int Namespace => Kind == 1 ? 1 : Kind == 3 ? 2 : 0;
    }

    /// <summary>Capture one saved generation without invoking any manager mutation or migration.</summary>
    /// <param name="manifestPath">Explicitly selected schema-v1 connection manifest.</param>
    /// <returns>A complete read-only capture; unknown versions and inconsistent state throw actionable errors.</returns>
    public static AmethystSavedSnapshot Capture(string manifestPath)
        => CaptureCore(manifestPath, null);

    /// <summary>Test seam for transaction verification against synthetic manager deployment receipts.</summary>
    internal static AmethystSavedSnapshot CaptureForDeploymentTest(string manifestPath, bool deploymentMatches)
        => CaptureCore(manifestPath, deploymentMatches);

    static AmethystSavedSnapshot CaptureCore(string manifestPath, bool? deploymentOverride)
    {
        if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("Amethyst saved-snapshot mode requires Linux");
        var snapshot = new AmethystSavedSnapshot();
        try { snapshot.Read(manifestPath, deploymentOverride); return snapshot; }
        catch (Exception ex) when (ex is SqliteException or JsonException or MessagePackSerializationException or DecoderFallbackException)
        { throw new InvalidOperationException($"cannot read Amethyst's saved filegraph: {ex.Message}; refresh the selected profile in Amethyst and retry", ex); }
        finally { snapshot._intent?.Dispose(); }
    }

    /// <summary>Read connection roots, one SQLite transaction, and the selected profile's plugin paths.</summary>
    void Read(string manifestPath, bool? deploymentOverride)
    {
        ManifestPath = Path.GetFullPath(manifestPath);
        Input(manifestPath, required: true);
        var connection = AmethystConnection.Open(manifestPath);
        ProfileRoot = Path.GetFullPath(connection.ProfileRoot);
        Protect(connection.ProfileRoot);
        Protect(connection.GameConfigDir);
        Protect(Path.GetDirectoryName(connection.PathsFile)!);
        Protect(Path.GetDirectoryName(ManifestPath)!);
        using var paths = JsonDocument.Parse(Input(connection.PathsFile, true)!);
        using var deploy = JsonDocument.Parse(Input(connection.DeployStateFile, true)!);
        var profileName = deploy.RootElement.TryGetProperty("last_active_profile", out var active)
            ? active.GetString() ?? throw new InvalidOperationException("Amethyst last_active_profile is empty") : "default";
        SafePart(profileName, "selected profile");
        ProfileDir = Root(Path.Combine(connection.ProfileRoot, "profiles", profileName));
        using var state = JsonDocument.Parse(Input(Path.Combine(ProfileDir, "profile_state.json"), false) ?? "{}"u8.ToArray());
        JsonElement settings = default;
        if (state.RootElement.TryGetProperty("profile_settings", out var currentSettings)) settings = currentSettings;
        else if (Input(Path.Combine(ProfileDir, "profile_settings.json"), false) is { } legacy)
        {
            using var legacySettings = JsonDocument.Parse(legacy);
            settings = legacySettings.RootElement.Clone();
        }
        var savedMode = settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("deploy_mode", out var modeOverride) && modeOverride.ValueKind == JsonValueKind.String
            ? modeOverride.GetString() : paths.RootElement.TryGetProperty("deploy_mode", out var globalMode) && globalMode.ValueKind == JsonValueKind.String ? globalMode.GetString() : null;
        _deployMode = savedMode is "symlink" or "copy" ? "symlink" : "hardlink";
        var specific = settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("profile_specific_mods", out var specificValue)
            && specificValue.ValueKind == JsonValueKind.True;
        ProfileSpecificMods = specific;
        CaptureSharedProfileDirectory(connection.ProfileRoot, profileName);
        var library = Root(specific ? ProfileDir : connection.ProfileRoot);
        ModsDir = Root(Path.Combine(library, "mods"));
        OverwriteDir = Path.Combine(library, "overwrite");
        RootFolderDir = Path.Combine(library, "Root_Folder");
        var game = paths.RootElement.GetProperty("game_path").GetString()
            ?? throw new InvalidOperationException("Amethyst paths.json has no game_path; configure the game in Amethyst");
        if (profileName != "default" && settings.ValueKind == JsonValueKind.Object &&
            settings.TryGetProperty("game_path", out var overridePath) && overridePath.GetString() is { Length: > 0 } selectedGame)
            game = selectedGame;
        GameDir = Root(game);
        Protect(GameDir);
        Protect(ProfileDir);
        Protect(library);
        DatabasePath = Path.Combine(library, "filegraph.sqlite3");
        Protect(Path.GetDirectoryName(DatabasePath)!);
        Protect(OverwriteDir);
        Protect(RootFolderDir);
        var prefixValue = settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("prefix_path", out var profilePrefix)
            && profilePrefix.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(profilePrefix.GetString())
            ? profilePrefix.GetString()
            : paths.RootElement.TryGetProperty("prefix_path", out var globalPrefix) && globalPrefix.ValueKind == JsonValueKind.String
                ? globalPrefix.GetString() : null;
        if (!string.IsNullOrWhiteSpace(prefixValue))
        {
            if (!Path.IsPathFullyQualified(prefixValue)) throw new InvalidOperationException("Amethyst selected prefix_path is not absolute; configure a valid Proton prefix before invoking Windows tools");
            PrefixPath = Path.GetFullPath(prefixValue);
            Protect(PrefixPath);
        }
        SelectDeploymentRoots(deployed: deploy.RootElement.TryGetProperty("deploy_active", out var flag) && flag.ValueKind == JsonValueKind.True);
        Protect(VanillaDataDir);
        Protect(DeploymentDataDir);
        _databaseIdentity = LinuxFileIdentity.Of(DatabasePath);
        using (var database = OpenDatabase(DatabasePath))
        {
            Execute(database, "BEGIN");
            SchemaVersion = Convert.ToInt32(Scalar(database, "PRAGMA user_version"));
            ProducerRulesRevision = MetaNumber(database, "rules_revision");
            if (MetaNumber(database, "engine_revision") != 1 ||
                AmethystNativeSnapshot.ReaderFor(SchemaVersion, ProducerRulesRevision) is null)
                throw new InvalidOperationException($"unsupported Amethyst filegraph schema or engine/rules revision; found schema {SchemaVersion}, rules {ProducerRulesRevision}; this build supports schema 9/rules 13 or schema 10/rules 14, 15, 18 or 19, engine 1");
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
        ReadEffectiveInputs(paths.RootElement);
        Composition = ReadComposition();
        _enginePluginNames = EngineOrderedPluginNames();
        _enginePluginStems = _enginePluginNames.Select(name => Path.GetFileNameWithoutExtension(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ReadVanillaArchives();
        if (ProviderNames is not null)
            ProviderNames = ProviderNames.Concat(VanillaArchives.Select(a => Path.GetFileName(a.Path))).Distinct(StringComparer.Ordinal).ToArray();
        OrderedPluginPaths = ResolvePlugins();
        Provenance = Provenance with { VanillaArchivesOmitted = _vanillaArchiveCoverageIncomplete };
        DeploymentTargetVerified = !_deploymentExpected || _nativeDeploymentMatches;
        CheckUnchanged();
    }

    void CaptureSharedProfileDirectory(string profileRoot, string selectedProfile)
    {
        var profiles = Path.Combine(profileRoot, "profiles");
        if (!Directory.Exists(profiles)) throw new InvalidOperationException("Amethyst profile directory is missing; shared-profile verification is unavailable");
        var dirs = Directory.EnumerateDirectories(profiles).OrderBy(Path.GetFileName, StringComparer.Ordinal).ToArray();
        _strictDirectoryListings[profiles] = Directory.EnumerateFileSystemEntries(profiles)
            .Select(Path.GetFileName).Where(name => name is not null).Cast<string>().Order(StringComparer.Ordinal).ToArray();
        var shared = new List<string>();
        foreach (var directory in dirs)
        {
            if (new DirectoryInfo(directory).LinkTarget is not null)
                throw new InvalidOperationException($"Amethyst profile directory is a symlink; shared-profile verification is unsafe: '{directory}'");
            var statePath = Path.Combine(directory, "profile_state.json");
            var settingsPath = statePath;
            var bytes = Input(statePath, required: false);
            if (bytes is null)
            {
                settingsPath = Path.Combine(directory, "profile_settings.json");
                bytes = Input(settingsPath, required: false);
            }
            bool profileSpecific = false;
            if (bytes is not null)
            {
                using var state = JsonDocument.Parse(bytes);
                var settings = state.RootElement.TryGetProperty("profile_settings", out var nested) ? nested : state.RootElement;
                profileSpecific = settings.TryGetProperty("profile_specific_mods", out var setting) && setting.ValueKind == JsonValueKind.True;
            }
            if (!profileSpecific) shared.Add(Path.GetFullPath(directory));
        }
        SharedLibraryProfileDirs = ProfileSpecificMods ? [Path.GetFullPath(Path.Combine(profiles, selectedProfile))] : shared;
    }

    /// <summary>Select the producer's physical or current shadow-tree roots without treating a merged Data tree as vanilla.</summary>
    void SelectDeploymentRoots(bool deployed)
    {
        var data = Path.Combine(GameDir, "Data");
        var core = Path.Combine(GameDir, "Data_Core");
        var state = Path.Combine(ProfileDir, ".amethyst-vfs");
        TrackEntries(ProfileDir, ".amethyst-vfs");
        if (Directory.Exists(state) && new DirectoryInfo(state).LinkTarget is not null)
            throw new InvalidOperationException("Amethyst profile VFS state is a symlink; repair the selected profile before reading");
        var pending = Path.Combine(state, "pending");
        if (File.Exists(pending))
            throw new InvalidOperationException("Amethyst has an unfinished VFS deployment for the selected profile; finish or recover Deploy/Restore in Amethyst");
        var manifestPath = Path.Combine(state, "manifest.json");
        var manifestBytes = Input(manifestPath, required: false);
        if (Directory.Exists(state) && manifestBytes is null)
            throw new InvalidOperationException("Amethyst VFS state exists without a manifest; restore or repair this profile before reading");
        if (manifestBytes is not null)
        {
            _deploymentExpected = true;
            using var manifest = JsonDocument.Parse(manifestBytes);
            var root = manifest.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetProperty("version").GetInt32() != 1 ||
                root.GetProperty("backend").GetString() != "shadow-tree")
                throw new InvalidOperationException("Amethyst VFS backend or manifest version is unsupported; restore this profile to physical deployment before reading");
            if (root.GetProperty("profile").GetString() != Path.GetFileName(ProfileDir))
                throw new InvalidOperationException("Amethyst VFS manifest belongs to another profile; restore or repair the selected profile before reading");
            if (!root.TryGetProperty("bind_hidden_source_symlinks", out var bindHiddenLinks) || bindHiddenLinks.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidOperationException("Amethyst VFS manifest has no valid bind_hidden_source_symlinks setting; restore or repair the selected profile before reading");
            var dataRelative = Path.GetRelativePath(GameDir, data);
            RequireRecordedPath(root, "game_root", GameDir);
            RequireRecordedPath(root, "data_root", data);
            var view = Path.Combine(state, "view");
            var rootUpper = Path.Combine(state, "root-upper");
            RequireRecordedPath(root, "view_root", view);
            RequireRecordedPath(root, "root_layer", view);
            RequireRecordedPath(root, "data_layer", Path.Combine(view, dataRelative));
            RequireRecordedPath(root, "root_upper", rootUpper);
            RequireRecordedPath(root, "data_upper", OverwriteDir);
            EnsureRealDirectory(state, "VFS state");
            EnsureRealDirectory(view, "VFS shadow view");
            EnsureRealDirectory(rootUpper, "VFS root upper");
            Root(state); Root(view); Root(rootUpper);
            TrackEntries(state, "manifest.json", "pending");
            var viewData = view;
            foreach (var part in dataRelative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                viewData = Path.Combine(viewData, part);
                if (Directory.Exists(viewData) && new DirectoryInfo(viewData).LinkTarget is not null)
                    throw new InvalidOperationException($"Amethyst VFS shadow Data path contains a symlink: '{viewData}'");
            }
            EnsureRealDirectory(viewData, "VFS shadow Data");
            if (!Directory.Exists(data)) throw new InvalidOperationException("Amethyst shadow-tree VFS has no original game Data directory; restore or repair the vanilla game files before reading");
            UsesShadowTreeVfs = true;
            DeploymentDataDir = Root(viewData);
            VanillaDataDir = Root(data);
            return;
        }
        if (deployed && !Directory.Exists(core))
            throw new InvalidOperationException("Amethyst is physically deployed but its vanilla Data_Core is missing; restore or repair the vanilla backup in Amethyst before reading");
        _deploymentExpected = deployed;
        DeploymentDataDir = Root(data);
        VanillaDataDir = Root(Directory.Exists(core) ? core : data);
    }

    /// <summary>Validate one absolute path recorded by Amethyst against its fixed profile-owned path.</summary>
    static void RequireRecordedPath(JsonElement manifest, string key, string expected)
    {
        if (!manifest.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { } path || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException($"Amethyst VFS manifest has no valid {key}; restore or repair the selected profile before reading");
        if (LinuxFileIdentity.Canonical(path) != LinuxFileIdentity.Canonical(expected))
            throw new InvalidOperationException($"Amethyst VFS manifest {key} does not match the selected profile's fixed path; restore or repair the profile before reading");
    }

    static void EnsureRealDirectory(string path, string label)
    {
        if (!Directory.Exists(path) || new DirectoryInfo(path).LinkTarget is not null)
            throw new InvalidOperationException($"Amethyst {label} is missing or is a symlink: '{path}'; restore or repair the selected profile before reading");
    }

    /// <summary>Capture per-file profile-first INI inputs and the game's implicit-plugin manifest from saved locations.</summary>
    void ReadEffectiveInputs(JsonElement paths)
    {
        var profileIniEnabled = paths.TryGetProperty("profile_ini_files", out var profileSetting) && profileSetting.ValueKind == JsonValueKind.True;
        var profileIniDir = profileIniEnabled ? Path.Combine(ProfileDir, "ini files") : null;
        string? prefixIniDir = null;
        if (PrefixPath is { Length: > 0 } prefixPath)
            prefixIniDir = Path.Combine(prefixPath, "drive_c", "users", "steamuser", "Documents", "My Games", "Skyrim Special Edition");

        var profileFiles = profileIniDir is null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : CaptureIniDirectory(profileIniDir);
        var prefixFiles = prefixIniDir is null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : CaptureIniDirectory(prefixIniDir);
        var names = profileFiles.Keys.Concat(prefixFiles.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var name in names)
        {
            profileFiles.TryGetValue(name, out var profileFile);
            prefixFiles.TryGetValue(name, out var prefixFile);
            // Track the absent side too. Directory listings catch new INI names; these optional file stamps
            // catch appearance/removal of this exact candidate even when the other side remains effective.
            if (profileIniDir is not null)
                Input(profileFile ?? Path.Combine(profileIniDir, Path.GetFileName(prefixFile ?? name)), required: false);
            if (prefixIniDir is not null)
                Input(prefixFile ?? Path.Combine(prefixIniDir, Path.GetFileName(profileFile ?? name)), required: false);
            var effective = profileIniEnabled ? profileFile ?? prefixFile : prefixFile;
            if (effective is not null) _effectiveIniPaths[name] = effective;
        }
        if (_effectiveIniPaths.TryGetValue("Skyrim.ini", out var effectiveSkyrimIni))
            EffectiveIniDir = Path.GetDirectoryName(effectiveSkyrimIni);

        var cccPath = Path.Combine(GameDir, "Skyrim.ccc");
        TrackEntries(GameDir, "Skyrim.ccc");
        _cccBytes = Input(cccPath, required: false);
        if (_cccBytes is not null) _cccPath = cccPath;
    }

    /// <summary>Capture an INI candidate directory and its listing without creating a missing prefix or profile path.</summary>
    Dictionary<string, string> CaptureIniDirectory(string directory)
    {
        Root(directory);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var entries = Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory).Where(p => Path.GetExtension(p).Equals(".ini", StringComparison.OrdinalIgnoreCase))
                .OrderBy(Path.GetFileName, StringComparer.Ordinal).ToArray()
            : [];
        _inputDirectories[directory] = entries.Select(p => Path.GetFileName(p)!).ToArray();
        foreach (var file in entries)
        {
            var filename = Path.GetFileName(file);
            if (!result.TryAdd(filename, file))
                throw new InvalidOperationException($"effective INI directory has case-colliding '{filename}' files");
            Input(file, required: true);
        }
        return result;
    }

    /// <summary>Build only the vanilla archive sources whose activation is established by effective INIs and engine-loaded plugins.</summary>
    void ReadVanillaArchives()
    {
        if (!_effectiveIniPaths.ContainsKey("Skyrim.ini"))
            _vanillaArchiveCoverageIncomplete = true;
        var baseArchives = new[] { "sResourceArchiveList", "sResourceArchiveList2" }
            .SelectMany(key => (ReadIniValue("Archive", key, allowEmpty: true).Value ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray();

        _iniArchiveNames = baseArchives.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var activePlugins = _enginePluginNames;
        var archives = new List<ActiveArchive>();
        var rank = 0;
        foreach (var archive in baseArchives)
        {
            SafePart(archive, "vanilla archive filename");
            if (HasManagedArchive(archive)) { rank++; continue; }
            var source = VanillaFile(archive, trackArchiveAbsence: true);
            if (source is not null) archives.Add(new(source, ArchiveDiscovery.IniArchiveOwner, rank, "Data"));
            rank++;
        }
        var managedNames = SavedArchives().Select(a => Path.GetFileName(a.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in activePlugins)
        {
            var baseName = Path.GetFileNameWithoutExtension(plugin);
            foreach (var filename in new[] { baseName + ".bsa", baseName + " - Textures.bsa" })
            {
                if (managedNames.Contains(filename)) continue;
                if (HasManagedArchive(filename)) continue;
                var source = VanillaFile(filename, trackArchiveAbsence: true);
                if (source is not null) archives.Add(new(source, plugin, rank, "Data"));
            }
            rank++;
        }
        VanillaArchives = archives;
    }

    string[] EngineOrderedPluginNames()
    {
        var result = new List<string>();
        void Add(string name) { if (!result.Contains(name, StringComparer.OrdinalIgnoreCase)) result.Add(name); }
        foreach (var name in SkyrimImplicitMasters) Add(name);
        foreach (var name in Composition.OrderedPluginNames)
            if (Composition.ActivePluginNames.Contains(name) || Composition.ImplicitPluginNames.Contains(name, StringComparer.OrdinalIgnoreCase)) Add(name);
        foreach (var name in Composition.ActivePluginNames) Add(name);
        foreach (var name in Composition.ImplicitPluginNames) Add(name);
        return result.ToArray();
    }

    /// <summary>Only engine-forced master names and installed manifest entries can be implicitly active.</summary>
    IEnumerable<string> EngineImplicitPluginNames()
    {
        foreach (var name in SkyrimImplicitMasters) yield return name;
        if (_cccBytes is not null)
            foreach (var raw in Encoding.UTF8.GetString(_cccBytes).TrimStart('\uFEFF').Split('\n'))
            {
                var name = raw.Trim();
                if (name.Length == 0 || name.StartsWith('#')) continue;
                SafePart(name, "Skyrim.ccc plugin filename");
                yield return name;
            }
    }

    bool HasManagedArchive(string filename)
    {
        var managed = SavedArchives().Where(a => Path.GetFileName(a.Path).Equals(filename, StringComparison.OrdinalIgnoreCase)).ToList();
        if (managed.Count > 1) throw new InvalidOperationException($"more than one saved managed archive overrides vanilla '{filename}'; refresh the selected Amethyst profile");
        return managed.Count == 1;
    }

    void TrackEntries(string directory, params string[] names)
    {
        _watchedCandidates[directory] = names.OrderBy(n => n, StringComparer.Ordinal).ToArray();
        _watchedEntries[directory] = names.Where(n => File.Exists(Path.Combine(directory, n)) || Directory.Exists(Path.Combine(directory, n)))
            .OrderBy(n => n, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Check the saved profile's intent and generation; serialized payload contents must agree with their columns.</summary>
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

    /// <summary>Register an artifact written by this call so a raced refusal cannot leave a seemingly valid result file.</summary>
    public void RegisterArtifact(string path, byte[]? previous) => _artifacts.TryAdd(path, previous);

    /// <summary>Refuse exports that alias manager, game, profile, catalog, or staging roots.</summary>
    public void ValidateExternalDestination(string path)
    {
        var full = Path.GetFullPath(path);
        foreach (var root in _protectedRoots)
        {
            var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.Equals(root, StringComparison.Ordinal) || full.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidOperationException($"external export destination '{full}' aliases protected Amethyst/game path '{root}'");
        }
    }

    void Protect(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path)) return;
        _protectedRoots.Add(LinuxFileIdentity.Canonical(path));
    }

    /// <summary>Capture an explicit user-provided input file so its exact bytes enter transaction provenance and are revalidated before publication.</summary>
    public byte[] CaptureAdditionalInput(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException("additional transaction inputs must be absolute paths");
        return Input(Path.GetFullPath(path), required: true)!;
    }

    /// <summary>Read the current copy in an owned mod folder, including files staged since Refresh.</summary>
    public byte[] ReadOwnedStagedAsset(string path)
    {
        var stamp = LinuxFileIdentity.Of(path);
        if (LinuxFileIdentity.Canonical(path) != path)
            throw new InvalidOperationException($"staged asset passes through a symlink: '{path}'");
        var bytes = File.ReadAllBytes(path);
        RetainExactFile(path, stamp);
        return bytes;
    }

    /// <summary>Keep the identity of a file compared or read in place as an input to this call.</summary>
    public void RetainExactFile(string path, LinuxFileIdentity stamp)
    {
        if (LinuxFileIdentity.Canonical(path) != path || LinuxFileIdentity.Of(path) != stamp)
            throw new InvalidOperationException($"source changed or passes through a symlink: '{path}'; retry");
        RememberSource(path, stamp);
    }

    /// <summary>Write a new export into an existing external directory through a no-follow directory handle.</summary>
    public void PublishNewExternalArtifact(string path, byte[] bytes)
    {
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full)!;
        ValidateExternalDestination(full);
        using var directory = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(parent);
        var directoryStamp = LinuxAnchoredFileSystem.Identity(directory);
        RequireExternalDirectory(parent, directoryStamp);
        var leaf = Path.GetFileName(full);
        var temporary = $".housecarl-export-{Guid.NewGuid():N}.tmp";
        using var staged = LinuxAnchoredFileSystem.OpenFileAt(directory, temporary, write: true, createNew: true);
        bool published = false;
        try
        {
            using (var stream = LinuxAnchoredFileSystem.Stream(staged, FileAccess.Write)) stream.Write(bytes);
            var stamp = LinuxAnchoredFileSystem.Identity(staged);
            RequireExternalDirectory(parent, directoryStamp);
            LinuxAnchoredFileSystem.Rename(directory, temporary, directory, leaf, noReplace: true);
            published = true;
            try
            {
                RequireExternalDirectory(parent, directoryStamp);
                using var current = LinuxAnchoredFileSystem.OpenFileAt(directory, leaf);
                if (LinuxAnchoredFileSystem.Identity(current) != stamp)
                    throw new IOException($"export changed immediately after publication: '{full}'");
            }
            catch
            {
                RemoveExternalFile(directory, full, stamp);
                throw;
            }
            _newExternalArtifacts[full] = (directoryStamp, stamp);
        }
        finally
        {
            if (!published) LinuxAnchoredFileSystem.Unlink(directory, temporary);
        }
    }

    static bool SameNode(LinuxFileIdentity a, LinuxFileIdentity b)
        => (a.DeviceMajor, a.DeviceMinor, a.Inode) == (b.DeviceMajor, b.DeviceMinor, b.Inode);

    static void RequireExternalDirectory(string path, LinuxFileIdentity stamp)
    {
        using var directory = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(path);
        if (!SameNode(stamp, LinuxAnchoredFileSystem.Identity(directory)))
            throw new IOException($"external export directory changed during the call: '{path}'");
    }

    static void RemoveNewExternalArtifact(string path, (LinuxFileIdentity Directory, LinuxFileIdentity File) stamp)
    {
        using var directory = LinuxAnchoredFileSystem.OpenAbsoluteDirectory(Path.GetDirectoryName(path)!);
        if (!SameNode(stamp.Directory, LinuxAnchoredFileSystem.Identity(directory)))
            throw new IOException($"external export directory changed; contents preserved: '{path}'");
        RemoveExternalFile(directory, path, stamp.File);
    }

    static void RemoveExternalFile(Microsoft.Win32.SafeHandles.SafeFileHandle directory, string path, LinuxFileIdentity stamp)
    {
        var leaf = Path.GetFileName(path);
        using var current = LinuxAnchoredFileSystem.TryOpenFileAt(directory, leaf);
        if (current.IsInvalid) return;
        if (LinuxAnchoredFileSystem.Identity(current) != stamp)
            throw new IOException($"export changed during the call and was preserved: '{path}'");

        // Move aside and verify what the rename actually selected before deleting it.
        var temporary = $".housecarl-export-{Guid.NewGuid():N}.cleanup";
        LinuxAnchoredFileSystem.Rename(directory, leaf, directory, temporary, noReplace: true);
        using var selected = LinuxAnchoredFileSystem.OpenFileAt(directory, temporary);
        if (LinuxAnchoredFileSystem.Identity(selected) != stamp)
        {
            LinuxAnchoredFileSystem.Rename(directory, temporary, directory, leaf, noReplace: true);
            throw new IOException($"export changed during cleanup and was preserved: '{path}'");
        }
        LinuxAnchoredFileSystem.Unlink(directory, temporary);
    }

    /// <summary>Capture an exact direct-child listing for user metadata that participates in a read result.</summary>
    public IReadOnlyList<string> CaptureAdditionalDirectoryListing(string directory)
    {
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            throw new InvalidOperationException($"additional input directory is missing or not absolute: '{directory}'");
        var full = Path.GetFullPath(directory);
        Root(full);
        var entries = Directory.EnumerateFileSystemEntries(full).Select(Path.GetFileName).Where(name => name is not null)
            .Cast<string>().Order(StringComparer.Ordinal).ToArray();
        if (_strictDirectoryListings.TryGetValue(full, out var prior) && !prior.SequenceEqual(entries, StringComparer.Ordinal))
            throw new InvalidOperationException($"additional input directory changed while capturing: '{full}'");
        _strictDirectoryListings[full] = entries;
        return entries;
    }

    /// <summary>Capture the exact case-sensitive membership of a Papyrus compiler import directory.</summary>
    public IReadOnlyList<string> CapturePapyrusSourceDirectory(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new InvalidOperationException("Papyrus import directories must be absolute paths");
        var full = Path.GetFullPath(directory);
        if (!Directory.Exists(full)) throw new InvalidOperationException($"Papyrus import directory is missing: '{full}'");
        string[] entries;
        try
        {
            entries = Directory.EnumerateFiles(full, "*", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName).Where(n => n is not null && n.EndsWith(".psc", StringComparison.OrdinalIgnoreCase))
                .Cast<string>().OrderBy(n => n, StringComparer.Ordinal).ToArray();
        }
        catch (Exception ex) { throw new InvalidOperationException($"Papyrus import directory could not be listed completely: '{full}' ({ex.Message})", ex); }
        if (_papyrusSourceDirectories.TryGetValue(full, out var earlier) && !earlier.SequenceEqual(entries, StringComparer.Ordinal))
            throw new InvalidOperationException($"Papyrus import source listing changed while capturing: '{full}'; retry");
        _papyrusSourceDirectories[full] = entries;
        return entries.Select(name => Path.Combine(full, name)).ToArray();
    }

    /// <summary>Capture every matching Papyrus input under a tree (or one directory), plus the exact directory-entry
    /// listings that bound the walk. Symlinks and incomplete walks refuse instead of weakening provenance.</summary>
    public IReadOnlyList<string> CapturePapyrusTree(string root, string extension, bool recursive = true)
    {
        if (!Path.IsPathFullyQualified(root)) throw new InvalidOperationException("Papyrus source roots must be absolute paths");
        if (extension is not (".psc" or ".pex")) throw new ArgumentException("Papyrus tree extension must be .psc or .pex", nameof(extension));
        var fullRoot = Path.GetFullPath(root);
        var pending = new Stack<string>(); pending.Push(fullRoot);
        var files = new List<string>();
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            var listing = ReadPapyrusDirectoryListing(directory);
            if (_papyrusTreeListings.TryGetValue(directory, out var earlier) && !earlier.SequenceEqual(listing, StringComparer.Ordinal))
                throw new InvalidOperationException($"Papyrus source/PEX directory changed while capturing: '{directory}'; retry");
            _papyrusTreeListings[directory] = listing;
            foreach (var entry in listing)
            {
                var path = Path.Combine(directory, entry[2..]);
                if (entry.StartsWith("D:", StringComparison.Ordinal))
                {
                    if (recursive) pending.Push(path);
                }
                else if (entry.StartsWith("F:", StringComparison.Ordinal) && path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    if (files.Count >= 50_000) throw new InvalidOperationException("Papyrus source/PEX tree exceeded the 50,000-file capture limit; refusing because provenance is incomplete.");
                    _ = CaptureAdditionalInput(path);
                    files.Add(path);
                }
            }
        }
        return files;
    }

    static string[] ReadPapyrusDirectoryListing(string directory)
    {
        if (!Directory.Exists(directory)) throw new InvalidOperationException($"Papyrus source directory disappeared: '{directory}'");
        try
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"Papyrus source root is a symbolic/reparse link and cannot be snapshotted safely: '{directory}'");
            var entries = Directory.EnumerateFileSystemEntries(directory).Select(path =>
            {
                var name = Path.GetFileName(path);
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException($"Papyrus source tree contains a symbolic/reparse link that cannot be snapshotted safely: '{path}'");
                return ((attributes & FileAttributes.Directory) != 0 ? "D:" : "F:") + name;
            }).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            return entries;
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex) { throw new InvalidOperationException($"Papyrus source directory could not be listed completely: '{directory}' ({ex.Message})", ex); }
    }

    /// <summary>Return only bytes captured earlier in this call; a caller must not substitute a later path read.</summary>
    public byte[]? CapturedInput(string path)
        => _inputs.TryGetValue(Path.GetFullPath(path), out var input) ? input.Bytes?.ToArray() : null;
    /// <summary>Remove new artifacts and restore replaced artifacts from this failed call; all cleanup failures are reported.</summary>
    public void RemoveFailedArtifacts()
    {
        var failures = new List<Exception>();
        foreach (var (path, previous) in _artifacts)
            try { if (previous is null) File.Delete(path); else AtomicFile.WriteAllBytes(path, previous); }
            catch (Exception ex) { failures.Add(ex); }
        foreach (var (path, stamp) in _newExternalArtifacts)
            try { RemoveNewExternalArtifact(path, stamp); }
            catch (Exception ex) { failures.Add(ex); }
        _newExternalArtifacts.Clear();
        if (failures.Count > 0) throw new AggregateException("Could not roll back all artifacts from the failed read", failures);
        _artifacts.Clear();
    }

    /// <summary>Capture exact input bytes and identity, including an absent optional file.</summary>
    byte[]? Input(string path, bool required)
    {
        if (_inputs.TryGetValue(path, out var captured)) return captured.Bytes;
        var before = File.Exists(path) ? (LinuxFileIdentity?)LinuxFileIdentity.Of(path) : null;
        var bytes = ReadInput(path, required);
        var after = bytes is null ? (LinuxFileIdentity?)null : LinuxFileIdentity.Of(path);
        if (before != after) throw new InvalidOperationException($"Amethyst input changed while opening: '{path}'; retry");
        _inputs[path] = (bytes, after);
        return bytes;
    }

    /// <summary>Read a file without equating inaccessible data with an absent optional input.</summary>
    static byte[]? ReadInput(string path, bool required)
    {
        try { return File.ReadAllBytes(path); }
        catch (FileNotFoundException) when (!required) { return null; }
        catch (DirectoryNotFoundException) when (!required) { return null; }
    }

    /// <summary>Remember a canonical source root so symlink changes are detected at publication.</summary>
    string Root(string path) { var canonical = LinuxFileIdentity.Canonical(path); _roots[path] = canonical; return canonical; }
    /// <summary>Profile lines from the captured bytes; comments and empty lines have no composition meaning.</summary>
    IEnumerable<string> Lines(string name) => Encoding.UTF8.GetString(Input(Path.Combine(ProfileDir, name), false) ?? []).Split('\n')
        .Select(l => l.Trim().TrimStart('\uFEFF')).Where(l => l.Length > 0 && !l.StartsWith('#'));
    /// <summary>Refuse traversal and path-shaped names before selecting a profile or source mod.</summary>
    static void SafePart(string value, string label)
    { if (value is "" or "." or ".." || value.Contains('/') || value.Contains('\\') || value.Contains('\0')) throw new InvalidOperationException($"unsafe {label}: '{value}'"); }
    /// <summary>Decode exact UTF-8 path bytes and refuse absolute/traversing paths rather than guessing their spelling.</summary>
    static string Relative(byte[] bytes)
    {
        var text = new UTF8Encoding(false, true).GetString(bytes);
        if (text.Length == 0 || text.StartsWith('/') || text.Contains('\0') || text.Contains('\\') || text.Split('/').Any(p => p is "" or "." or ".."))
            throw new InvalidOperationException("Amethyst filegraph contains an unsafe or unsupported source/destination path");
        return text;
    }
    /// <summary>Decode the producer's serde byte arrays, with binary encoding also accepted for producer-built fixtures.</summary>
    static byte[] PayloadBytes(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetBytesFromBase64()
        : value.EnumerateArray().Select(v => v.GetByte()).ToArray();
    /// <summary>Open an existing catalog read-only, with ordinary WAL support and a bounded busy timeout.</summary>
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
