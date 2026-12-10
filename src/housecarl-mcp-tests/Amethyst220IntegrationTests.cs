using System.Text.Json;
using HousecarlCore;
using HousecarlMcp;
using Xunit;

namespace HousecarlMcpTests;

/// <summary>Upstream 2.2 selection and refusal contracts through the real Linux snapshot and transaction filters.</summary>
public sealed class Amethyst220IntegrationTests
{
    [Fact]
    public void ASecondMeshEditReadsTheStagedMeshWithoutRefresh()
    {
        using var fixture = new AmethystWireFixture();
        const string mesh = "meshes/hcguard.nif";
        var original = NifSetMeshes.Guard();
        fixture.World.AddSavedFile("Beta", mesh, original);
        var first = fixture.Server.Call(ToolNames.NifSet, JsonSerializer.Serialize(new
        {
            paths = new[] { mesh }, op = "rename_shape", target = "GuardShape", new_name = "EditedGuard",
            patch = "RepeatedEdit"
        }));
        Assert.False(first.IsError, first.Describe());
        var second = fixture.Server.Call(ToolNames.NifSet, JsonSerializer.Serialize(new
        {
            paths = new[] { mesh }, op = "set_scale", target = "EditedGuard", scale = "2",
            into = "houseCARL - RepeatedEdit", confirm_amethyst_redeploy = true, confirm_live_deployment_change = true
        }));
        Assert.False(second.IsError, second.Describe());
        var output = Path.Combine(fixture.World.Library, "mods", "houseCARL - RepeatedEdit", "meshes", "hcguard.nif");
        Assert.Equal(2f, NifSetMeshes.ShapeOf(File.ReadAllBytes(output), "EditedGuard")!.Scale);
    }

    [Fact]
    public void ReeditingAnActiveOwnedMeshKeepsTheSavedWinnerAndUsesTheStagedBytes()
    {
        using var fixture = new AmethystWireFixture();
        const string mesh = "meshes/hcactive.nif";
        fixture.World.AddSavedFile("Beta", mesh, NifSetMeshes.Guard());
        var mod = Path.Combine(fixture.World.Library, "mods", "Beta");
        File.WriteAllText(Path.Combine(mod, "meta.ini"), "[houseCARL]\ngenerated=true\n");
        var path = BethesdaPath.Under(mod, mesh);
        var first = fixture.Server.Call(ToolNames.NifSet, JsonSerializer.Serialize(new
        {
            paths = new[] { mesh }, op = "rename_shape", target = "GuardShape", new_name = "EditedGuard",
            into = "Beta", confirm_amethyst_redeploy = true, confirm_live_deployment_change = true
        }));
        Assert.False(first.IsError, first.Text);
        var second = fixture.Server.Call(ToolNames.NifSet, JsonSerializer.Serialize(new
        {
            paths = new[] { mesh }, op = "set_scale", target = "EditedGuard", scale = "2",
            into = "Beta", confirm_amethyst_redeploy = true, confirm_live_deployment_change = true
        }));
        Assert.False(second.IsError, second.Text);
        Assert.Equal(2f, NifSetMeshes.ShapeOf(File.ReadAllBytes(path), "EditedGuard")!.Scale);
    }

    [Fact]
    public void CleanupOnlyRemovesTheImagePublishedByThisSnapshot()
    {
        using var world = new AmethystSnapshotWorld();
        var snapshot = AmethystSavedSnapshot.Capture(world.Manifest);
        var folder = Directory.CreateTempSubdirectory("hc-png-cleanup-").FullName;
        try
        {
            var replaced = Path.Combine(folder, "replaced.png");
            var untouched = Path.Combine(folder, "untouched.png");
            snapshot.PublishNewExternalArtifact(replaced, [1, 2, 3]);
            snapshot.PublishNewExternalArtifact(untouched, [1, 2, 3]);
            File.Move(replaced, replaced + ".old");
            File.WriteAllText(replaced, "external replacement");
            Assert.Throws<AggregateException>(snapshot.RemoveFailedArtifacts);
            Assert.Equal("external replacement", File.ReadAllText(replaced));
            Assert.False(File.Exists(untouched));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void TexturePngExportRefusesProtectedFoldersAndLeavesAnExistingImageAlone()
    {
        using var fixture = new AmethystWireFixture();
        const string texture = "textures/hctiny.dds";
        fixture.World.AddSavedFile("Beta", texture, [.. TextureHeaderTests.Dds(1, 1, dxgi: 28), 20, 30, 40, 255]);
        var external = Directory.CreateTempSubdirectory("hc-texture-output-").FullName;
        try
        {
            string Args(string path) => JsonSerializer.Serialize(new
            {
                paths = new[] { texture }, project = new { form = "texture", pixels = true, images = path }
            });
            var refused = fixture.Server.Call(ToolNames.AssetStatus, Args(fixture.World.Profile));
            Assert.True(refused.IsError, refused.Describe());
            var served = fixture.Server.Call(ToolNames.AssetStatus, Args(external));
            Assert.False(served.IsError, served.Describe());
            var files = Directory.GetFiles(external, "*.png");
            Assert.Equal(2, files.Length);
            File.WriteAllText(files[0], "keep");
            var again = fixture.Server.Call(ToolNames.AssetStatus, Args(external));
            Assert.Contains("could not write it", again.Text);
            Assert.Equal("keep", File.ReadAllText(files[0]));
        }
        finally { Directory.Delete(external, true); }
    }

    [Fact]
    public void BatchDecompileReportsUnreadableSiblingsInCaseDistinctHostFolders()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new AmethystWireFixture();
        var root = Directory.CreateTempSubdirectory("hc-case-batch-").FullName;
        try
        {
            var inputs = new List<string>();
            foreach (var (folder, name) in new[] { ("Donor", "HcUpper"), ("donor", "HcLower") })
            {
                var dir = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
                var path = Path.Combine(dir, name + ".pex");
                PexWriter.WritePex(path, name, null);
                inputs.Add(path);
            }
            File.WriteAllBytes(Path.Combine(root, "donor", "Broken.pex"), [1, 2, 3, 4]);
            var result = fixture.Server.Call(ToolNames.DecompileScript, JsonSerializer.Serialize(new
            {
                paths = inputs, out_path = Path.Combine(root, "sources"), format = "json"
            }));
            Assert.False(result.IsError, result.Describe());
            Assert.Contains("could not be read", result.Text);
            Assert.Contains(Path.Combine(root, "donor"), result.Text);
            Assert.Equal(2, Directory.GetFiles(Path.Combine(root, "sources"), "*.psc").Length);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void BatchDecompilePublishesCapturedScriptsAsOneStagedGroup()
    {
        using var fixture = new AmethystWireFixture();
        var world = fixture.World;
        foreach (var name in new[] { "HcBatchOne", "HcBatchTwo" })
        {
            var path = Path.Combine(world.Root, name + ".pex");
            PexWriter.WritePex(path, name, null);
            world.AddSavedFile("Beta", "Scripts/" + name + ".pex", File.ReadAllBytes(path));
        }
        var profile = Directory.GetFiles(world.Profile).ToDictionary(p => p, File.ReadAllBytes);
        var result = fixture.Server.Call(ToolNames.DecompileScript, JsonSerializer.Serialize(new
        {
            paths = new[] { "scripts/hcbatchone.pex", "scripts/hcbatchtwo.pex" }, patch = "BatchScripts", format = "json"
        }));
        Assert.False(result.IsError, result.Describe());
        using var body = JsonDocument.Parse(result.Text);
        Assert.Equal(2, body.RootElement.GetProperty("rows").GetArrayLength());
        var folder = Path.Combine(world.Library, "mods", "houseCARL - BatchScripts", "Source", "Scripts");
        Assert.Equal(2, Directory.GetFiles(folder, "*.psc").Length);
        foreach (var (path, bytes) in profile) Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Contains("pending", result.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BatchBackendRefusalIsAnMcpErrorAndCreatesNoOutputFolder()
    {
        using var fixture = new AmethystWireFixture();
        var output = Path.Combine(fixture.World.Library, "mods", "houseCARL - RefusedBatch");
        var result = fixture.Server.Call(ToolNames.DecompileScript, JsonSerializer.Serialize(new
        {
            paths = new[] { "scripts/one.pex", "scripts/two.pex" }, patch = "RefusedBatch",
            decompiler_backend = "not-a-backend", format = "json"
        }));
        Assert.True(result.IsError, result.Describe());
        Assert.Contains("decompiler_backend", result.Text);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public void PapyrusFreshnessAllowsOnlyTheTransactionsOwnNewEntries()
    {
        using var world = new AmethystSnapshotWorld();
        var snapshot = AmethystSavedSnapshot.Capture(world.Manifest);
        _ = snapshot.CapturePapyrusTree(snapshot.ModsDir, ".psc");
        var output = Path.Combine(snapshot.ModsDir, "FreshOutput", "Source", "Scripts");
        var directories = new HashSet<string>(StringComparer.Ordinal);
        for (var at = output; at != snapshot.ModsDir; at = Path.GetDirectoryName(at)!) directories.Add(at);
        Directory.CreateDirectory(output);
        snapshot.CheckUnchanged(null, directories);
        var ownFile = Path.Combine(output, "Own.psc");
        File.WriteAllText(ownFile, "Scriptname Own");
        var outputs = new HashSet<string>(StringComparer.Ordinal) { ownFile };
        // The new folder was never an input subtree, but its new siblings still must be transaction-owned.
        var unexpected = Path.Combine(snapshot.ModsDir, "Unrelated.psc");
        File.WriteAllText(unexpected, "Scriptname Unrelated");
        Assert.Throws<InvalidOperationException>(() => snapshot.CheckUnchanged(outputs, directories));
        File.Delete(unexpected);
        snapshot.CheckUnchanged(outputs, directories);
    }

    [Fact]
    public void BatchDecompileRetainsTheNativeChampollionBackend()
    {
        if (!OperatingSystem.IsLinux()) return;
        var caprica = Environment.GetEnvironmentVariable("HOUSECARL_TEST_CAPRICA");
        if (string.IsNullOrWhiteSpace(caprica)) return; // native acceptance runs provide the packaged utilities
        var executable = Path.Combine(Path.GetDirectoryName(caprica)!, "champollion");
        Assert.True(File.Exists(executable), executable);
        using var fixture = new AmethystWireFixture();
        var world = fixture.World;
        var inputs = new List<string>();
        foreach (var name in new[] { "HcNativeBatchOne", "HcNativeBatchTwo" })
        {
            var path = Path.Combine(world.Root, name + ".pex");
            PexWriter.WritePex(path, name, null);
            inputs.Add(path);
        }
        var configured = fixture.Server.Call(ToolNames.SetToolPath, JsonSerializer.Serialize(new { tool = "champollion", path = executable }));
        Assert.False(configured.IsError, configured.Describe());
        var outputRoot = Directory.CreateTempSubdirectory("hc-native-batch-").FullName;
        try
        {
            var output = Path.Combine(outputRoot, "sources");
            var result = fixture.Server.Call(ToolNames.DecompileScript, JsonSerializer.Serialize(new
            {
                paths = inputs, out_path = output, decompiler_backend = "champollion", format = "json"
            }));
            Assert.False(result.IsError, result.Describe());
            Assert.True(Directory.Exists(output), result.Describe());
            Assert.Equal(2, Directory.GetFiles(output, "*.psc").Length);
            Assert.Contains("Champollion reconstruction is unverified", result.Text);
        }
        finally { Directory.Delete(outputRoot, true); }
    }

    [Fact]
    public void AmbiguousLinuxAssetDirectoriesRefuseInsteadOfChoosingOne()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("hc-linux-ambiguous-").FullName;
        try
        {
            foreach (var name in new[] { "Textures", "textures" })
            {
                Directory.CreateDirectory(Path.Combine(root, "Mod", name));
                File.WriteAllText(Path.Combine(root, "Mod", name, "same.dds"), name);
            }
            using var resolver = AssetResolver.Build("", root, "", ["Mod"], []);
            Assert.Throws<AmbiguousBethesdaPathException>(() => resolver.Resolve(@"textures\same.dds"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void LinuxJoinKeepsExistingParentCasingForANewOutputAndRejectsTraversal()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("hc-linux-join-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Meshes", "Armor"));
            Assert.Equal(Path.Combine(root, "Meshes", "Armor", "new.nif"), LooseListings.OnDisk(root, @"meshes\armor\new.nif"));
            Assert.Equal(root, LooseListings.OnDisk(root, ""));
            Assert.Throws<ArgumentException>(() => LooseListings.OnDisk(root, @"..\escape.nif"));
        }
        finally { Directory.Delete(root, true); }
    }
}
