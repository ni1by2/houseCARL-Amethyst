using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using MessagePack;
using Microsoft.Data.Sqlite;

namespace HousecarlCore;

/// <summary>A complete saved schema-9 or schema-10 filegraph, restored by its matching pinned native reader.</summary>
public sealed partial class AmethystSavedSnapshot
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
        ReadCatalog(deploymentOverride);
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
}
