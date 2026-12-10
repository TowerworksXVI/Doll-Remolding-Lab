using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Remold.App.ViewModels;
using Remold.App.ViewModels.EditPage;
using Remold.Core.Bundles;
using Remold.Core.Migoto;
using Remold.Core.Model;
using Remold.Core.Project;
using Remold.Core.Search;
using Remold.Core.Tests.Support;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>A single mesh: a mesh no part of any item draws, held as an item of one part, the mesh. What the
/// index offers as one, how it is held, and how its part stands on the Edit and Build pages.</summary>
[Collection("Dispatcher")]   // serialized with every other settings.json reader and writer
public sealed class SingleMeshTests
{
    private const string Name = "bolt_lod0";
    private const string BoltBundle = "bolt.bundle", BoltHash = "e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5";

    private static (GameVfs Vfs, GameSearchIndex Index, long PathId) Make(TempGame game)
    {
        string abw = Path.Combine(game.Root, "AssetBundles_Windows");
        Directory.CreateDirectory(abw);
        long pathId = SyntheticBundle.BuildOneMesh(Path.Combine(abw, BoltHash + ".bundle"), Name,
            new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0 }, new[] { 0, 1, 2, 1, 3, 2 }, bundleName: BoltBundle);
        var vfs = TestVfs.Create(game.Root, Array.Empty<(string, string)>(), null, (BoltBundle, BoltHash));
        var index = new GameSearchIndex(vfs.CatalogVersion, new[] { BoltBundle },
            new[]
            {
                new FoundAsset(FoundAssetKind.Mesh, Name, 0, 0, pathId, 4, 0, 0, -1),
                new FoundAsset(FoundAssetKind.Mesh, "", 0, 0, pathId + 100, 4, 0, 0, -1),
            },
            Array.Empty<FoundMaterial>(), Array.Empty<FoundModel>(), Array.Empty<FoundSlot>());
        return (vfs, index, pathId);
    }

    private static MainWindowViewModel Window(TempGame game, GameVfs vfs)
    {
        var vm = new MainWindowViewModel(startLoad: false, pageDispatch: work => work(),
            cacheRootFor: () => game.At("cache")) { IsScanning = false };
        vm.SetLoadedInstallForTest(vfs, game.Root, Array.Empty<Character>());
        vm.SearchIndexFileFor = _ => game.At(Path.Combine("index", "search.bin"));
        return vm;
    }

    private static async Task<EditNodeVm> MeshPart(MainWindowViewModel vm)
    {
        vm.SelectedStep = WorkflowStep.Edit;
        string id = Assert.Single(vm.EditSession.SingleMeshes()).Id;
        for (int i = 0; i < 200 && vm.SubjectModels.TryGet(id, Name) is null; i++) await Task.Delay(25);
        vm.EditPage.Rebuild();
        await vm.EditPage.InstallReadsLandedAsync();
        var subject = Assert.Single(vm.EditPage.Nodes);
        Assert.Equal(Name, subject.Title);
        return Assert.Single(subject.Children, node => node.IsPart);
    }

    [Fact]
    public void A_named_mesh_no_item_draws_is_a_single_mesh_found_again_by_its_name_and_vertex_count()
    {
        using var game = new TempGame();
        var (vfs, index, pathId) = Make(game);
        var reach = RosterReach<object>.Build(index, vfs.Catalog, Array.Empty<(Outfit, object)>());

        Assert.True(SingleMeshRules.IsSingleMesh(reach, 0));
        Assert.False(SingleMeshRules.IsSingleMesh(reach, 1));   // a nameless mesh can be found by no name
        var hit = Assert.Single(GameSearchQuery.Run(reach, "bolt", SearchMode.Meshes));
        Assert.Equal(0, hit.Mesh);

        var record = SingleMeshRules.Create(index, 0);
        record.Id = "m";
        Assert.Equal((Name, 4, BoltBundle, pathId), (record.Name, record.VertexCount, record.Mesh.LogicalBundle, record.Mesh.PathId));
        Assert.Equal(CoreStrings.GameModelNeedsSearch(Name), SingleMeshRules.Find(record, "200", null).Problem);
        var moved = new GameSearchIndex("200", new[] { "moved.bundle" },
            new[] { new FoundAsset(FoundAssetKind.Mesh, Name, 0, 0, 7, 4, 0, 0, -1) },
            Array.Empty<FoundMaterial>(), Array.Empty<FoundModel>(), Array.Empty<FoundSlot>());
        Assert.Equal(("m", "moved.bundle", 7L), (SingleMeshRules.Find(record, "200", moved).Current!.Id,
            SingleMeshRules.Find(record, "200", moved).Current!.Mesh.LogicalBundle,
            SingleMeshRules.Find(record, "200", moved).Current!.Mesh.PathId));
        Assert.Equal(CoreStrings.PlanReasonMeshNotFound, SingleMeshRules.Find(record, "200", new GameSearchIndex("200",
            new[] { "x" }, Array.Empty<FoundAsset>(), Array.Empty<FoundMaterial>(), Array.Empty<FoundModel>(),
            Array.Empty<FoundSlot>())).PlanProblem);
    }

    [Fact]
    public async Task A_single_mesh_is_ticked_with_no_edit_hidden_like_any_part_and_built_and_imported()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        new LabSettings { Author = "TestAuthor", LibraryRoot = game.At("library") }.Save();
        var (vfs, index, pathId) = Make(game);
        var vm = Window(game, vfs);
        ((IGameSearchHost)vm).HoldSearchIndex(vfs, index);
        vm.GameSearch.Query = "bolt";
        await vm.GameSearch.SearchCommand.ExecuteAsync(null);

        var row = Assert.IsType<GameSearchMeshRow>(Assert.Single(vm.GameSearch.Rows));
        Assert.Equal((Name, Remold.App.Strings.GameSearchKindMesh, Name), (row.Name, row.Kind, row.Matched));
        row.IsInMod = true;
        for (int i = 0; i < 200 && vm.EditSession.SingleMeshes().Count == 0; i++) await Task.Delay(25);
        Assert.Empty(vm.EditSession.Snapshot().EditDefinitions);
        Assert.Empty(vm.EditSession.Snapshot().Always);

        // one part: its mesh, with no maps and nothing said about them
        var part = await MeshPart(vm);
        Assert.True(part.HasMesh);
        Assert.Empty(part.MapGroups);
        Assert.Null(part.OriginalsNote);
        Assert.Null(part.Sharing);

        vm.EditPage.HidePartCommand.Execute(part);
        var hide = Assert.Single(vm.EditSession.Snapshot().EditDefinitions);
        Assert.Equal(EditDefinitionKind.Hide, hide.Kind);
        string dir = vm.EditSession.Snapshot().RootDir!;
        AuthoredProjectSerializer.Save(vm.EditSession.Snapshot(), ModProject.ManifestPathFor(dir));
        // the part's slot names its mesh and no renderer
        var written = System.Text.Json.JsonDocument.Parse(File.ReadAllText(ModProject.ManifestPathFor(dir))).RootElement;
        var slot = written.GetProperty("target_slots")[0];
        Assert.False(slot.TryGetProperty("renderer", out _));
        Assert.Equal(pathId, slot.GetProperty("mesh").GetProperty("path_id").GetInt64());

        string built = GameModelTests.BuildInto(vm, vfs, game.At("built"), game.At("caches"));
        string ib = BufferHash.Compute(vfs.TryDeobfuscateLogical(BoltBundle)!, Name, pathId).Ib.ToString("x8");
        string ini = File.ReadAllText(Path.Combine(built, "mod.ini"));
        Assert.Contains($"hash = {ib}", ini, StringComparison.Ordinal);
        Assert.Contains("handling = skip", ini, StringComparison.Ordinal);

        // reopened with no index, and imported from the built mod
        var reopened = Window(game, vfs);
        Assert.True(await reopened.OpenModAsync(dir));
        Assert.Equal(Name, (await MeshPart(reopened)).Part!.RendererSlot);
        Assert.False(File.Exists(game.At(Path.Combine("index", "search.bin"))));
        var importer = Window(game, vfs);
        Assert.True(await importer.ImportModAsync(built));
        Assert.Equal(Name, Assert.Single(importer.EditSession.SingleMeshes()).Name);
        Assert.Equal(EditDefinitionKind.Hide, Assert.Single(importer.EditSession.Snapshot().EditDefinitions).Kind);
    }

    [Fact]
    public async Task A_single_mesh_of_an_earlier_game_version_says_so_on_its_row_until_the_game_is_searched()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var (vfs, index, _) = Make(game);
        var older = SingleMeshRules.Create(index, 0);
        older.Mesh.GameBuild = "older";
        string dir = game.At(Path.Combine("mods", "Older"));
        var session = new AuthoredEditSession(new AuthoredProject { Info = { Name = "Older" } });
        session.AddSingleMesh(older);
        AuthoredProjectSerializer.Save(session.Snapshot(), ModProject.ManifestPathFor(dir));

        var vm = Window(game, vfs);
        Assert.True(await vm.OpenModAsync(dir));
        vm.SelectedStep = WorkflowStep.Edit;
        // the open looks for the item in the background
        for (int i = 0; i < 200 && (vm.EditPage.Nodes.Count != 1 || vm.EditPage.Nodes[0].Problem is null); i++)
            await Task.Delay(25);
        var row = Assert.Single(vm.EditPage.Nodes);
        Assert.Equal(CoreStrings.GameModelNeedsSearch(Name), row.Problem);
        Assert.Equal(Name, row.Title);
        Assert.DoesNotContain(row.Children, node => node.IsPart);

        // the index of the loaded game version finds it again by its name and vertex count, and the record
        // keeps the version it was added in
        ((IGameSearchHost)vm).HoldSearchIndex(vfs, index);
        var part = await MeshPart(vm);

        Assert.Null(Assert.Single(vm.EditPage.Nodes).Problem);
        Assert.Equal(Name, part.Part!.RendererSlot);
        Assert.Equal("older", Assert.Single(vm.EditSession.SingleMeshes()).Mesh.GameBuild);
    }
}
