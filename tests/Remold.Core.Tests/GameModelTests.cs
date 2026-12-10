using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Remold.App.ViewModels;
using Remold.App.ViewModels.EditPage;
using Remold.Core.Bundles;
using Remold.Core.Model;
using Remold.Core.Project;
using Remold.Core.Search;
using Remold.Core.Tests.Support;
using Remold.Core.Workbench;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>A game model: a prefab the game ships that no roster tab lists, put into the mod as an item. Its
/// record from the index, the item it reads as, its project record, adding and removing it, finding it again
/// after a game update, and how it stands on the Edit page beside every other item.</summary>
[Collection("Dispatcher")]   // serialized with every other settings.json reader and writer
public sealed class GameModelTests
{
    private const string PropBundle = "prop.bundle", MatsBundle = "mats.bundle";
    private const string PropHash = "11111111111111111111111111111111", MatsHash = "22222222222222222222222222222222";

    /// <summary>An index holding the prop model "Desk" (its renderer draws a mesh of its own bundle with a
    /// material whose texture sits in a second bundle), and optionally a second model drawing the same mesh.</summary>
    private static GameSearchIndex PropIndex(string build, bool sharedMesh = false, string deskBundle = PropBundle,
        bool sharedImage = false, (string Name, int Bundle, long Root)[]? more = null)
    {
        var bundles = new[] { deskBundle, MatsBundle, "other.bundle" };
        var assets = new List<FoundAsset>
        {
            new(FoundAssetKind.Mesh, "Desk_lod0", 0, 0, 902, 24, 0, 0, -1),
            new(FoundAssetKind.Texture, "desk_d", 1, 0, 2, 4, 4, 4, -1),
            new(FoundAssetKind.Mesh, "Other_lod0", 2, 0, 77, 12, 0, 0, -1),
        };
        var materials = new[] { new FoundMaterial("M_desk", 1, 0, 21, new[] { 1 }) };
        var models = new List<FoundModel> { new("Desk", FoundModelKind.Prefab, 0, 1) };
        var slots = new List<FoundSlot> { new(0, "Desk_lod0", false, 0, new[] { 0 }) };
        if (sharedMesh)
        {
            models.Add(new FoundModel("Chair", FoundModelKind.Prefab, 2, 5));
            slots.Add(new FoundSlot(1, "Chair_lod0", false, 0, Array.Empty<int>()));
        }
        if (sharedImage)
        {
            models.Add(new FoundModel("Lamp", FoundModelKind.Prefab, 2, 6));
            models.Add(new FoundModel("Shelf", FoundModelKind.Prefab, 2, 7));
            slots.Add(new FoundSlot(models.Count - 2, "Lamp_lod0", false, 2, new[] { 0 }));
            slots.Add(new FoundSlot(models.Count - 1, "Shelf_lod0", false, 2, new[] { 0 }));
        }
        foreach (var (name, bundle, at) in more ?? Array.Empty<(string, int, long)>())
        {
            models.Add(new FoundModel(name, FoundModelKind.Prefab, bundle, at));
            slots.Add(new FoundSlot(models.Count - 1, name + "_lod0", false, 2, Array.Empty<int>()));
        }
        return new GameSearchIndex(build, bundles, assets, materials, models, slots);
    }

    /// <summary>The prop's two bundles on disk: "Desk" (two detail levels of one static part) beside a sibling
    /// root whose renderer is not the model's, and its material with one texture.</summary>
    private static GameVfs PropInstall(TempGame game)
    {
        string abw = Path.Combine(game.Root, "AssetBundles_Windows");
        Directory.CreateDirectory(abw);
        WorkbenchPrefab.Build(Path.Combine(abw, PropHash + ".bundle"),
            bundleName: PropBundle, rootName: "Desk",
            slots: new[]
            {
                new WorkbenchPrefab.SlotSpec("Desk_lod0", new[] { (1, 21L) }, Mesh: (0, 902L), Renderer: SlotRenderer.Static),
                new WorkbenchPrefab.SlotSpec("Desk_lod1", new[] { (1, 21L) }, Mesh: (0, 903L), Renderer: SlotRenderer.Static),
            },
            recipe: null, externalCabs: new[] { "CAB-matA" },
            siblingRoot: ("Desk_spare", new[] { new WorkbenchPrefab.SlotSpec("Desk_spare_lod0", new[] { (0, 0L) }, Mesh: (0, 904L)) }));
        SyntheticBundle.BuildOneMaterial(Path.Combine(abw, MatsHash + ".bundle"),
            MatsBundle, materialName: "M_desk", materialPathId: 21,
            texEnvs: new[] { ("_BaseMap", 0, 2L) }, externalCabs: Array.Empty<string>(),
            localTexture: new SyntheticBundle.TextureSpec("desk_d", 4, 4,
                SyntheticBundle.SolidRgba32(4, 4, 0x22, 0x88, 0x22, 0xFF)), cabName: "CAB-matA");
        return TestVfs.Create(game.Root, Array.Empty<(string, string)>(), null,
            (PropBundle, PropHash), (MatsBundle, MatsHash));
    }

    private const string MeshBundle = "deskmesh.bundle", MeshHash = "33333333333333333333333333333333";

    /// <summary><see cref="PropInstall"/> with real geometry: Desk's one part draws a static mesh of a bundle of
    /// its own, which a build can hash. Answers the record that reaches it.</summary>
    private const string SecondPropBundle = "prop2.bundle", SecondPropHash = "55555555555555555555555555555555";
    private const string SecondMeshBundle = "deskmesh2.bundle", SecondMeshHash = "66666666666666666666666666666666";

    /// <param name="secondDesk">Adds a second bundle whose own root, also named "Desk", draws a mesh of a bundle
    /// of its own that is a byte-for-byte copy of the first one's, so the game draws both through one index
    /// buffer: a second game model of one name, whose draws a mod cannot tell from the first's.</param>
    private static (GameVfs Vfs, GameModelItem Model) BuildablePropInstall(TempGame game, bool secondDesk = false)
    {
        string abw = Path.Combine(game.Root, "AssetBundles_Windows");
        Directory.CreateDirectory(abw);
        long mesh = SyntheticBundle.BuildOneMesh(Path.Combine(abw, MeshHash + ".bundle"), "Desk_lod0",
            new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0 }, new[] { 0, 1, 2, 1, 3, 2 }, bundleName: MeshBundle);
        WorkbenchPrefab.Build(Path.Combine(abw, PropHash + ".bundle"),
            bundleName: PropBundle, rootName: "Desk",
            slots: new[] { new WorkbenchPrefab.SlotSpec("Desk_lod0", new[] { (1, 21L) }, Mesh: (2, mesh), Renderer: SlotRenderer.Static) },
            recipe: null, externalCabs: new[] { "CAB-matA", "CAB-gf2synthetic" });
        if (secondDesk)
        {
            long copy = SyntheticBundle.BuildOneMesh(Path.Combine(abw, SecondMeshHash + ".bundle"), "Desk_lod0",
                new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0 }, new[] { 0, 1, 2, 1, 3, 2 },
                bundleName: SecondMeshBundle);
            WorkbenchPrefab.Build(Path.Combine(abw, SecondPropHash + ".bundle"),
                bundleName: SecondPropBundle, rootName: "Desk",
                slots: new[] { new WorkbenchPrefab.SlotSpec("Desk_lod0", new[] { (1, 21L) }, Mesh: (2, copy), Renderer: SlotRenderer.Static) },
                recipe: null, externalCabs: new[] { "CAB-matA", "CAB-gf2synthetic" });
        }
        SyntheticBundle.BuildOneMaterial(Path.Combine(abw, MatsHash + ".bundle"),
            MatsBundle, materialName: "M_desk", materialPathId: 21,
            texEnvs: new[] { ("_BaseMap", 0, 2L) }, externalCabs: Array.Empty<string>(),
            localTexture: new SyntheticBundle.TextureSpec("desk_d", 4, 4,
                SyntheticBundle.SolidRgba32(4, 4, 0x22, 0x88, 0x22, 0xFF)), cabName: "CAB-matA");
        var vfs = secondDesk
            ? TestVfs.Create(game.Root, Array.Empty<(string, string)>(), null,
                (PropBundle, PropHash), (MatsBundle, MatsHash), (MeshBundle, MeshHash), (SecondPropBundle, SecondPropHash),
                (SecondMeshBundle, SecondMeshHash))
            : TestVfs.Create(game.Root, Array.Empty<(string, string)>(), null,
                (PropBundle, PropHash), (MatsBundle, MatsHash), (MeshBundle, MeshHash));
        var model = new GameModelItem
        {
            Name = "Desk",
            Root = new GameAssetRef { GameBuild = vfs.CatalogVersion, LogicalBundle = PropBundle, PathId = 1, Name = "Desk" },
            Bundles = new List<string> { MeshBundle, MatsBundle },
        };
        return (vfs, model);
    }

    // ---- the record, the item, finding it again ----------------------------------------------------------

    [Fact]
    public void A_model_from_the_index_records_its_root_and_the_bundles_its_renderers_reach()
    {
        var model = GameModelRules.Create(PropIndex("100"), 0);

        Assert.Equal("Desk", model.Name);
        Assert.Equal(("100", PropBundle, 1L), (model.Root.GameBuild, model.Root.LogicalBundle, model.Root.PathId));
        Assert.Equal(new[] { MatsBundle }, model.Bundles);
        var outfit = GameModelRules.OutfitOf(model);
        Assert.Equal("Desk", outfit.Stem);
        Assert.Equal("Desk", outfit.DisplayName);
        Assert.True(outfit.PartsPoolAlone);
        Assert.Equal(PropBundle, outfit.Route!.Bundle);
        Assert.Equal("Desk", outfit.Route.RootName);
        Assert.Equal(new[] { MatsBundle }, outfit.Route.ExtraBundles);
    }

    [Fact]
    public void A_model_reads_as_an_item_of_its_root_renderers_with_its_materials_from_the_recorded_bundle()
    {
        using var game = new TempGame();
        PropInstall(game);
        var catalog = CatalogIndex.ForTest(Array.Empty<(string, string)>(), null,
            new[] { (PropBundle, PropHash + ".bundle"), (MatsBundle, MatsHash + ".bundle") });

        var model = SubjectModelBuilder.Build(catalog,
            FixtureCrawl.DeobfuscateOver(Path.Combine(game.Root, "AssetBundles_Windows")),
            GameModelRules.OutfitOf(GameModelRules.Create(PropIndex("100"), 0)), "Desk");

        Assert.Empty(model.Problems);
        var part = Assert.Single(model.Parts);
        Assert.Equal("Desk_lod0", part.SlotName);
        Assert.True(part.IsStatic);
        Assert.Equal("Desk_lod1", Assert.Single(part.SiblingTiers!).SlotName);
        Assert.Equal("desk_d", Assert.Single(Assert.Single(part.Materials).Maps).TextureName);
        Assert.True(model.PartsPoolAlone);
    }

    [Fact]
    public async Task A_game_model_ticked_in_one_mod_is_not_added_to_the_mod_opened_while_it_was_read()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var vfs = PropInstall(game);
        var vm = Window(game, vfs, game.At(Path.Combine("index", "search.bin")));
        // the modder starts another mod while the model is still being read
        vm.SearchItemReadForTests = vm.NewMod;

        string? answer = await ((IGameSearchHost)vm).AddGameModelAsync(GameModelRules.Create(PropIndex(vfs.CatalogVersion), 0));

        Assert.Equal(GameSearchVm.NotAdded, answer);
        Assert.Empty(vm.EditSession.GameModels());
        Assert.Equal(AuthoredProject.CurrentSchema, AuthoredProject.SchemaFor(vm.EditSession.Snapshot()));
    }

    [Fact]
    public void Two_models_of_one_name_in_one_bundle_are_each_read_at_their_own_root()
    {
        using var game = new TempGame();
        string abw = Path.Combine(game.Root, "AssetBundles_Windows");
        Directory.CreateDirectory(abw);
        // one bundle filing two roots named "Desk": the first draws "Desk_lod0", the second "Desk_glass_lod0"
        WorkbenchPrefab.Build(Path.Combine(abw, PropHash + ".bundle"), bundleName: PropBundle, rootName: "Desk",
            slots: new[] { new WorkbenchPrefab.SlotSpec("Desk_lod0", new[] { (0, 0L) }, Mesh: (0, 902L), Renderer: SlotRenderer.Static) },
            recipe: null, externalCabs: Array.Empty<string>(),
            siblingRoot: ("Desk", new[] { new WorkbenchPrefab.SlotSpec("Desk_glass_lod0", new[] { (0, 0L) }, Mesh: (0, 904L)) }));
        var catalog = CatalogIndex.ForTest(Array.Empty<(string, string)>(), null,
            new[] { (PropBundle, PropHash + ".bundle") });
        var deobfuscate = FixtureCrawl.DeobfuscateOver(abw);
        var roots = new BundleReader().ListAssets(deobfuscate(PropBundle)!, 1).Where(entry => entry.Name == "Desk")
            .Select(entry => entry.PathId).ToList();
        Assert.Equal(2, roots.Count);

        // the item a row names is read at the root the row stands for, whichever of the two it is
        var parts = roots.Select(root => string.Join(",", SubjectModelBuilder.Build(catalog, deobfuscate,
            GameModelRules.OutfitOf(new GameModelItem
            {
                Id = "d" + root, Name = "Desk",
                Root = new GameAssetRef { GameBuild = "100", LogicalBundle = PropBundle, PathId = root, Name = "Desk" },
            }), "d" + root).Parts.Select(part => part.SlotName))).ToList();
        Assert.Equal(new[] { "Desk_glass_lod0", "Desk_lod0" }, parts.OrderBy(name => name, StringComparer.Ordinal));
    }

    [Fact]
    public void A_model_is_where_it_was_recorded_in_its_own_game_version_without_an_index()
    {
        var model = GameModelRules.Create(PropIndex("100"), 0);

        var found = GameModelRules.Find(model, "100", null);

        Assert.True(GameModelRules.SameModel(model, found.Current!));
    }

    [Fact]
    public void After_an_update_a_model_is_found_again_by_name_through_that_version_s_index_and_never_by_guess()
    {
        var model = GameModelRules.Create(PropIndex("100"), 0);

        var unsearched = GameModelRules.Find(model, "200", null);
        Assert.Null(unsearched.Current);
        Assert.Equal(CoreStrings.GameModelNeedsSearch("Desk"), unsearched.Problem);
        Assert.Equal(CoreStrings.PlanReasonGameModelNeedsSearch, unsearched.PlanProblem);

        var moved = GameModelRules.Find(model, "200", PropIndex("200", deskBundle: "moved.bundle"));
        Assert.Equal(("200", "moved.bundle"), (moved.Current!.Root.GameBuild, moved.Current.Root.LogicalBundle));

        var atItsBundle = GameModelRules.Find(model, "200", PropIndex("200", more: new[] { ("Desk", 2, 40L) }));
        Assert.Equal(PropBundle, atItsBundle.Current!.Root.LogicalBundle);

        var gone = GameModelRules.Find(model, "200", new GameSearchIndex("200", new[] { "x.bundle" },
            Array.Empty<FoundAsset>(), Array.Empty<FoundMaterial>(), Array.Empty<FoundModel>(), Array.Empty<FoundSlot>()));
        Assert.Equal(CoreStrings.GameModelNotFound("Desk"), gone.Problem);

        var two = GameModelRules.Find(model, "200",
            PropIndex("200", deskBundle: "moved.bundle", more: new[] { ("Desk", 2, 40L) }));
        Assert.Null(two.Current);
        Assert.Equal(CoreStrings.GameModelAmbiguous("Desk"), two.Problem);
        Assert.Equal(CoreStrings.PlanReasonGameModelAmbiguous, two.PlanProblem);

        // copies that draw the very same things are one model, found again wherever they moved; at the recorded
        // bundle a copy is told from its neighbours by its own root
        var copies = new[] { ("Lamp", 2, 40L), ("Lamp", 2, 41L) };
        var copy = GameModelRules.Create(PropIndex("100", more: copies), 2);
        copy.Id = "c";
        var atRoot = GameModelRules.Find(copy, "200", PropIndex("200", more: copies));
        Assert.Equal(41L, atRoot.Current!.Root.PathId);
        Assert.Equal("c", atRoot.Current.Id);
        copy.Root.LogicalBundle = "gone.bundle";
        Assert.Equal(40L, GameModelRules.Find(copy, "200", PropIndex("200", more: copies)).Current!.Root.PathId);
    }

    [Fact]
    public void Build_refuses_a_part_of_a_game_model_the_install_cannot_find_with_the_reason_the_model_is_not_found()
    {
        var slot = new TargetSlot { Id = "s", Part = new TargetPart { Subject = "d1", Outfit = "Desk", RendererSlot = "Desk_lod0" } };
        var backend = new ProductionAuthoredBuildBackend(_ => null,
            itemProblem: part => part.Subject == "d1" ? CoreStrings.PlanReasonGameModelNotFound : null);

        var resolution = backend.ResolveSlot(slot);

        Assert.Equal(BuildPlanVerdict.Unresolved, resolution.Verdict);
        Assert.Equal(CoreStrings.PlanReasonGameModelNotFound, resolution.Reason);
        Assert.Equal(CoreStrings.PlanReasonPartGone, new ProductionAuthoredBuildBackend(_ => null).ResolveSlot(slot).Reason);
    }

    // ---- the project ------------------------------------------------------------------------------------

    private static AuthoredEditSession NewSession() => new(new AuthoredProject
    {
        Info = new ProjectInfo { Name = "Models", Version = "1.0" },
    });

    [Fact]
    public void A_project_holding_no_game_model_writes_no_record_of_them_and_stays_schema_3()
    {
        string json = AuthoredProjectSerializer.Serialize(new AuthoredProject { Info = { Name = "Plain" } });

        Assert.Contains("\"schema\": 3", json, StringComparison.Ordinal);
        Assert.DoesNotContain("game_models", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Adding_a_game_model_selects_it_makes_no_edit_and_writes_schema_4_until_it_is_removed()
    {
        var session = NewSession();
        var model = GameModelRules.Create(PropIndex("100"), 0);

        var held = session.AddGameModel(model);
        Assert.Equal(held.Id, session.AddGameModel(model).Id);

        var project = session.Snapshot();
        Assert.Equal("Desk", Assert.Single(project.GameModels!).Name);
        Assert.NotEqual("", held.Id);
        var entry = Assert.Single(project.WorkspaceIndex!.Selection);
        Assert.Equal((held.Id, "Desk"), (entry.Character, entry.Outfit));
        Assert.Empty(project.EditDefinitions);
        Assert.Empty(project.Always);
        Assert.Empty(project.KeyGroups);
        string json = AuthoredProjectSerializer.Serialize(project);
        Assert.Contains("\"schema\": 4", json, StringComparison.Ordinal);
        var back = AuthoredProjectSerializer.Deserialize(json);
        Assert.True(GameModelRules.SameModel(model, Assert.Single(back.GameModels!)));
        Assert.Equal(new[] { MatsBundle }, back.GameModels![0].Bundles);

        session.ForgetSubject(held.Id, "Desk");

        var after = AuthoredProjectSerializer.Serialize(session.Snapshot());
        Assert.Contains("\"schema\": 3", after, StringComparison.Ordinal);
        Assert.DoesNotContain("game_models", after, StringComparison.Ordinal);
        Assert.Empty(session.Snapshot().WorkspaceIndex!.Selection);
    }

    [Fact]
    public void A_project_listing_one_game_model_twice_is_refused_and_two_of_one_name_are_two_items()
    {
        var model = GameModelRules.Create(PropIndex("100"), 0);
        model.Id = "a";
        var project = new AuthoredProject
        {
            Schema = AuthoredProject.SearchItemSchema,
            Info = { Name = "Twice" },
            GameModels = new List<GameModelItem> { model, model },
        };

        Assert.Contains(AuthoredProjectValidator.Errors(project), error => error.Contains("more than once"));

        var index = PropIndex("100", more: new[] { ("Desk", 2, 40L) });
        var session = NewSession();
        var first = session.AddGameModel(GameModelRules.Create(index, 0));
        var second = session.AddGameModel(GameModelRules.Create(index, 1));
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(new[] { "Desk", "Desk" }, session.GameModels().Select(held => held.Name));
        Assert.Equal(new[] { (first.Id, "Desk"), (second.Id, "Desk") },
            session.Snapshot().WorkspaceIndex!.Selection.Select(entry => (entry.Character, entry.Outfit)));
        Assert.Empty(AuthoredProjectValidator.Errors(session.Snapshot()));
        session.ForgetSubject(first.Id, "Desk");
        Assert.Equal(second.Id, Assert.Single(session.GameModels()).Id);
    }

    // ---- the app ----------------------------------------------------------------------------------------

    private static MainWindowViewModel Window(TempGame game, GameVfs vfs, string indexFile)
    {
        var vm = new MainWindowViewModel(startLoad: false, pageDispatch: work => work(),
            cacheRootFor: () => game.At("cache")) { IsScanning = false };
        vm.SetLoadedInstallForTest(vfs, game.Root, Array.Empty<Character>());
        vm.SearchIndexFileFor = _ => indexFile;
        return vm;
    }

    private static async Task<EditNodeVm> PartRow(MainWindowViewModel vm)
    {
        vm.SelectedStep = WorkflowStep.Edit;
        // the open reads the mod's items in the background
        string id = Assert.Single(vm.EditSession.GameModels()).Id;
        for (int i = 0; i < 200 && vm.SubjectModels.TryGet(id, "Desk") is null; i++) await Task.Delay(25);
        vm.EditPage.Rebuild();
        await vm.EditPage.InstallReadsLandedAsync();
        var subject = Assert.Single(vm.EditPage.Nodes);
        Assert.Equal("Desk", subject.Title);
        return Assert.Single(subject.Children, node => node.IsPart);
    }

    [Fact]
    public async Task A_game_model_added_from_the_tab_makes_no_edit_and_its_mod_reopens_with_no_index()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var vfs = PropInstall(game);
        string indexFile = game.At(Path.Combine("index", "search.bin"));
        var vm = Window(game, vfs, indexFile);
        IGameSearchHost host = vm;
        var model = GameModelRules.Create(PropIndex(vfs.CatalogVersion), 0);

        Assert.Null(await host.AddGameModelAsync(model));

        var project = vm.EditSession.Snapshot();
        Assert.Empty(project.EditDefinitions);
        Assert.Empty(project.Always);
        Assert.Empty(project.KeyGroups);
        Assert.True(host.GameModelInMod(model));
        Assert.Equal(Remold.App.Strings.PickTabGameSearchCount(1), vm.GameSearchTabHeader);
        Assert.Equal("Desk", Assert.Single(vm.GameSearch.ModRows).Name);

        string dir = game.At(Path.Combine("mods", "Desk mod"));
        AuthoredProjectSerializer.Save(project, ModProject.ManifestPathFor(dir));
        Assert.Equal(AuthoredProject.SearchItemSchema, AuthoredProjectSerializer.SchemaOf(dir));
        Assert.False(File.Exists(indexFile));

        var reopened = Window(game, vfs, indexFile);
        Assert.True(await reopened.OpenModAsync(dir));

        Assert.True(GameModelRules.SameModel(model, Assert.Single(reopened.EditSession.GameModels())));
        var part = await PartRow(reopened);
        Assert.Equal("Desk_lod0", part.Part!.RendererSlot);
        Assert.False(File.Exists(indexFile));
    }

    [Fact]
    public async Task A_searched_game_model_row_adds_its_model_and_a_model_that_cannot_be_read_greys_with_why()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var vfs = PropInstall(game);
        var vm = Window(game, vfs, game.At(Path.Combine("index", "search.bin")));
        ((IGameSearchHost)vm).HoldSearchIndex(vfs, PropIndex(vfs.CatalogVersion, more: new[] { ("Stool", 2, 40L) }));
        vm.GameSearch.Query = "_lod0";

        await vm.GameSearch.SearchCommand.ExecuteAsync(null);

        var rows = vm.GameSearch.Rows.OfType<GameSearchModelRow>().ToDictionary(row => row.Name);
        Assert.Equal(new[] { "Desk", "Stool" }, rows.Keys.OrderBy(n => n));
        Assert.All(rows.Values, row => Assert.Equal(Remold.App.Strings.GameSearchKindGameModel, row.Kind));
        Assert.Equal("Desk_lod0", rows["Desk"].Matched);

        rows["Desk"].IsInMod = true;
        for (int i = 0; i < 200 && vm.EditSession.GameModels().Count == 0; i++) await Task.Delay(25);
        Assert.True(rows["Desk"].IsInMod);
        Assert.Empty(vm.EditSession.Snapshot().EditDefinitions);

        rows["Stool"].IsInMod = true;
        for (int i = 0; i < 200 && rows["Stool"].TickTip is null; i++) await Task.Delay(25);
        Assert.False(rows["Stool"].IsInMod);
        Assert.False(rows["Stool"].CanTick);
        Assert.Equal(Remold.App.Strings.GameSearchModelUnreadable, rows["Stool"].TickTip);
        Assert.Single(vm.EditSession.GameModels());

        // the model the tab put into the mod is listed above the search's rows while they are on show, and
        // still is once the query is emptied and they are gone
        Assert.NotEmpty(vm.GameSearch.Rows);
        Assert.Equal("Desk", Assert.Single(vm.GameSearch.ModRows).Name);
        vm.GameSearch.Query = "";
        Assert.Empty(vm.GameSearch.Rows);
        Assert.Equal("Desk", Assert.Single(vm.GameSearch.ModRows).Name);
        Assert.True(Assert.Single(vm.GameSearch.ModRows).IsInMod);
        Assert.True(vm.GameSearch.HasModRows);

        // a freshly ticked game model is on the Build page nowhere
        vm.SelectedStep = WorkflowStep.Build;
        vm.BuildPage.Rebuild();
        await vm.BuildPage.ReplanAsync();
        Assert.Empty(vm.BuildPage.Subjects);
        Assert.Empty(vm.BuildPage.Groups);
        Assert.Empty(vm.BuildPage.BlockedRows);
        Assert.Empty(vm.BuildPage.WarningRows);
    }

    [Fact]
    public async Task Same_named_models_that_draw_the_same_things_are_one_row_and_others_are_told_apart()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var vfs = PropInstall(game);
        var vm = Window(game, vfs, game.At(Path.Combine("index", "search.bin")));
        // two more models named Desk that draw the very same mesh with the very same (no) materials
        var index = PropIndex(vfs.CatalogVersion, more: new[] { ("Desk", 2, 40L), ("Desk", 2, 41L) });
        ((IGameSearchHost)vm).HoldSearchIndex(vfs, index);
        vm.GameSearch.Query = "lod0";

        await vm.GameSearch.SearchCommand.ExecuteAsync(null);

        var rows = vm.GameSearch.Rows.OfType<GameSearchModelRow>().ToList();
        Assert.Equal(new[] { "Desk", "Desk" }, rows.Select(row => row.Name));
        Assert.Equal(new[] { 1L, 40L }, rows.Select(row => row.Model.Root.PathId).OrderBy(id => id));
        string Detail(int parts, int vertices) =>
            Remold.App.Strings.GameSearchParts_One(parts) + " · " + Remold.App.Strings.GameSearchVertices_Other(vertices);
        Assert.Equal(Detail(1, 24), rows.Single(row => row.Model.Root.PathId == 1).Detail);
        Assert.Equal(Detail(1, 12), rows.Single(row => row.Model.Root.PathId == 40).Detail);
        Assert.Equal(1, GameModelRules.ItemOf(index, 2));
        Assert.Null(GameModelRules.Distinction(PropIndex(vfs.CatalogVersion), 0));
    }

    [Fact]
    public async Task Same_named_models_listed_with_no_search_are_told_apart_from_the_stored_index_and_without_one_say_nothing()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var vfs = PropInstall(game);
        string indexFile = game.At(Path.Combine("index", "search.bin"));
        var index = PropIndex(vfs.CatalogVersion, more: new[] { ("Desk", 2, 40L) });
        void Hold(MainWindowViewModel vm)
        {
            vm.EditSession.AddGameModel(GameModelRules.Create(index, 0));
            vm.EditSession.AddGameModel(GameModelRules.Create(index, 1));
            vm.GameSearch.ModChanged();
        }

        // no index stored: the rows stand, with no detail
        var bare = Window(game, vfs, indexFile);
        Hold(bare);
        await Task.Delay(100);
        Assert.Equal(2, bare.GameSearch.ModRows.Count);
        Assert.All(bare.GameSearch.ModRows, row => Assert.False(row.HasDetail));

        Directory.CreateDirectory(Path.GetDirectoryName(indexFile)!);
        GameSearchIndexStore.Save(indexFile, index, GameSearchIndexStore.ManifestIdentity(vfs.BundleDir));
        var vm = Window(game, vfs, indexFile);
        Hold(vm);
        for (int i = 0; i < 200 && !vm.GameSearch.ModRows.All(row => row.HasDetail); i++) await Task.Delay(25);

        string Detail(int vertices) =>
            Remold.App.Strings.GameSearchParts_One(1) + " · " + Remold.App.Strings.GameSearchVertices_Other(vertices);
        var rows = vm.GameSearch.ModRows.OfType<GameSearchModelRow>().ToList();
        Assert.Equal(Detail(24), rows.Single(row => row.Model.Root.PathId == 1).Detail);
        Assert.Equal(Detail(12), rows.Single(row => row.Model.Root.PathId == 40).Detail);
        Assert.Empty(vm.EditSession.Snapshot().EditDefinitions);
    }

    [Fact]
    public async Task A_game_model_part_takes_ordinary_edits_through_the_commands_an_enemy_part_takes()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var vfs = PropInstall(game);
        var vm = Window(game, vfs, game.At(Path.Combine("index", "search.bin")));
        Assert.Null(await ((IGameSearchHost)vm).AddGameModelAsync(GameModelRules.Create(PropIndex(vfs.CatalogVersion), 0)));
        var part = await PartRow(vm);
        Assert.Equal(EditNodeKind.Part, part.Kind);

        vm.EditPage.HidePartCommand.Execute(part);

        var hide = Assert.Single(vm.EditSession.Snapshot().EditDefinitions);
        Assert.Equal(EditDefinitionKind.Hide, hide.Kind);
        Assert.Equal(new[] { hide.Id }, vm.EditSession.Snapshot().Always);
        vm.EditSession.RenameEdit(hide.Id, "Gone");
        string group = vm.EditSession.CreateKeyGroup("F8", hide.Id);
        Assert.Contains(vm.EditSession.Snapshot().KeyGroups, g => g.Id == group
            && g.States.Any(state => state.ActiveEditIds.Contains(hide.Id)));
        Assert.Equal("Gone", Assert.Single(vm.EditSession.Snapshot().EditDefinitions).Label);
        vm.EditSession.DeleteEdit(hide.Id);
        Assert.Empty(vm.EditSession.Snapshot().EditDefinitions);

        vm.EditPage.NewEditCommand.Execute(await PartRow(vm));
        var content = Assert.Single(vm.EditSession.Snapshot().EditDefinitions);
        Assert.Equal(EditDefinitionKind.Content, content.Kind);
        Assert.Equal(new[] { content.Id }, vm.EditSession.Snapshot().Always);
        string copy = vm.EditSession.DuplicateEdit(content.Id);
        Assert.Equal(2, vm.EditSession.Snapshot().EditDefinitions.Count(edit => edit.Kind == EditDefinitionKind.Content
            && edit.Target.SameAs(content.Target)));
        Assert.NotEqual(content.Id, copy);
    }

    [Fact]
    public async Task A_game_model_part_says_which_other_items_an_edit_on_it_shows_on_and_nothing_when_none()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var vfs = PropInstall(game);
        string indexFile = game.At(Path.Combine("index", "search.bin"));
        var vm = Window(game, vfs, indexFile);
        IGameSearchHost host = vm;
        var shared = PropIndex(vfs.CatalogVersion, sharedMesh: true);
        Assert.Null(await host.AddGameModelAsync(GameModelRules.Create(shared, 0)));
        host.HoldSearchIndex(vfs, shared);

        var note = await SharingOf(() => PartRow(vm));

        Assert.Equal(Remold.App.Strings.EditSharedMesh_One(1), note!.Line);
        Assert.Equal("Chair", note.Tip);

        var images = Window(game, vfs, indexFile);
        var both = PropIndex(vfs.CatalogVersion, sharedMesh: true, sharedImage: true);
        Assert.Null(await ((IGameSearchHost)images).AddGameModelAsync(GameModelRules.Create(both, 0)));
        ((IGameSearchHost)images).HoldSearchIndex(vfs, both);
        var imageNote = await SharingOf(() => PartRow(images));
        Assert.Equal(Remold.App.Strings.EditSharedMesh_One(1) + " · " + Remold.App.Strings.EditSharedImages_Other(2),
            imageNote!.Line);
        Assert.Equal("Chair, Lamp, Shelf", imageNote.Tip);

        var alone = Window(game, vfs, indexFile);
        Assert.Null(await ((IGameSearchHost)alone).AddGameModelAsync(GameModelRules.Create(PropIndex(vfs.CatalogVersion), 0)));
        ((IGameSearchHost)alone).HoldSearchIndex(vfs, PropIndex(vfs.CatalogVersion));
        Assert.Null(await SharingOf(() => PartRow(alone)));

        var unknown = Window(game, vfs, indexFile);
        Assert.Null(await ((IGameSearchHost)unknown).AddGameModelAsync(GameModelRules.Create(PropIndex(vfs.CatalogVersion), 0)));
        Assert.Equal(Remold.App.Strings.EditSharingUnknown, (await SharingOf(() => PartRow(unknown)))!.Line);
    }

    /// <summary>The sharing note of the row <paramref name="row"/> finds. A row asks for its note when it is
    /// read; where the window has to read the index's answer first, that read draws the page again, and the
    /// new row has the note. Null once the wait is over and no row had one.</summary>
    private static async Task<EditSharingNote?> SharingOf(Func<Task<EditNodeVm>> row)
    {
        for (int i = 0; i < 40; i++)
        {
            if ((await row()).Sharing is { } note) return note;
            await Task.Delay(25);
        }
        return null;
    }

    /// <summary>Build the open mod into <paramref name="outRoot"/>, nothing installed; the built folder.</summary>
    internal static string BuildInto(MainWindowViewModel vm, GameVfs vfs, string outRoot, string caches)
    {
        var project = vm.EditSession.Snapshot();
        var planning = vm.PlanBuild(project, System.Threading.CancellationToken.None);
        Assert.Null(planning.Failure);
        var execution = Remold.Core.Migoto.AuthoredBuildExecution.Create(project, planning.Plan!);
        return Remold.Core.Migoto.ModBuilder.Build(execution, vm.NewBuildEnv(vfs), outRoot, zip: false,
            caches: new Remold.Core.Migoto.BuildCaches(Path.Combine(caches, "op"), Path.Combine(caches, "tex"))).OutDir;
    }

    [Fact]
    public async Task A_built_mod_holding_a_game_model_imports_with_the_model_and_its_edit()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        new LabSettings { Author = "TestAuthor", LibraryRoot = game.At("library") }.Save();
        var (vfs, desk) = BuildablePropInstall(game);
        string indexFile = game.At(Path.Combine("index", "search.bin"));
        var vm = Window(game, vfs, indexFile);
        Assert.Null(await ((IGameSearchHost)vm).AddGameModelAsync(desk));
        vm.EditPage.HidePartCommand.Execute(await PartRow(vm));
        var held = Assert.Single(vm.EditSession.GameModels());
        string built = BuildInto(vm, vfs, game.At("built"), game.At("caches"));
        Assert.Contains("game_models", File.ReadAllText(Path.Combine(built, Remold.Core.Migoto.RepairData.FileName)));
        // the identity the mod minted for the item is in no file another tool or the game reads
        foreach (string shipped in new[] { "mod.ini", "gf2mod.json" })
            Assert.DoesNotContain(held.Id, File.ReadAllText(Path.Combine(built, shipped)), StringComparison.OrdinalIgnoreCase);

        var importer = Window(game, vfs, indexFile);
        Assert.True(await importer.ImportModAsync(built));

        var model = Assert.Single(importer.EditSession.GameModels());
        Assert.Equal((held.Id, "Desk"), (model.Id, model.Name));
        Assert.True(GameModelRules.SameModel(held, model));
        var hide = Assert.Single(importer.EditSession.Snapshot().EditDefinitions);
        Assert.Equal(EditDefinitionKind.Hide, hide.Kind);
        Assert.Equal((held.Id, "Desk", "Desk_lod0"), (hide.Target.Subject, hide.Target.Outfit, hide.Target.RendererSlot));
        Assert.Equal(new[] { hide.Id }, importer.EditSession.Snapshot().Always);
        Assert.Equal("Desk", (await PartRow(importer)).Part!.Outfit);

        // the same mod with its game model recorded in an earlier game version, never searched since: the
        // import stops before anything is written
        string repair = Path.Combine(built, Remold.Core.Migoto.RepairData.FileName);
        var record = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(repair))!;
        record["game_models"]![0]!["root"]!["game_build"] = "older";
        File.WriteAllText(repair, record.ToJsonString());
        string library = game.At("library");
        int before = Directory.GetDirectories(library).Length;
        Assert.False(await Window(game, vfs, game.At(Path.Combine("index", "none.bin"))).ImportModAsync(built));
        Assert.Equal(before, Directory.GetDirectories(library).Length);
    }

    /// <summary>A donor mesh of two triangles, written where an edit's geometry is published from.</summary>
    internal static void WriteDonorGlb(string file)
    {
        var mesh = new Remold.Core.Mesh.UnityMesh
        {
            Name = "donor",
            VertexCount = 4,
            Channels = new Dictionary<string, float[]>
            {
                ["Vertex"] = new float[] { 0, 0, 0, 2, 0, 0, 0, 2, 0, 2, 2, 1 },
                ["Normal"] = Enumerable.Range(0, 4).SelectMany(_ => new float[] { 0, 0, 1 }).ToArray(),
                ["Tangent"] = Enumerable.Range(0, 4).SelectMany(_ => new float[] { 1, 0, 0, 1 }).ToArray(),
                ["TexCoord0"] = new float[] { 0, 0, 1, 0, 0, 1, 1, 1 },
                ["BlendWeight"] = Enumerable.Range(0, 4).SelectMany(_ => new float[] { 1, 0, 0, 0 }).ToArray(),
                ["BlendIndices"] = new float[16],
            },
            Dims = new Dictionary<string, int>
            {
                ["Vertex"] = 3, ["Normal"] = 3, ["Tangent"] = 4, ["TexCoord0"] = 2, ["BlendWeight"] = 4,
                ["BlendIndices"] = 4,
            },
            Submeshes = new List<int[]> { new[] { 0, 1, 2, 1, 3, 2 } },
        };
        // a skin of one bone, which a replacement of a mesh the game does not skin drops
        var skin = new Remold.Core.Mesh.MeshSkin
        {
            BoneHashes = new[] { 0x11111111u },
            BindPoses = new[] { System.Numerics.Matrix4x4.Identity },
        };
        Remold.Core.Mesh.MeshGltf.ExportRiggedGlb(mesh, skin, _ => null, file);
    }

    /// <summary>Give an edit the donor as its geometry, through the session command a file sent back from
    /// Blender lands by.</summary>
    internal static void Replace(AuthoredEditSession session, string edit, string donor)
    {
        string slot = session.Slots(edit).Single(state => state.Slot.Input == TargetInputKind.Geometry).Slot.Id;
        var ingress = ProjectAssetIngress.Begin(session.Snapshot(), edit, slot, donor);
        Assert.Equal(ProjectAssetPublishResult.Published, session.PublishAssetForBinding(ingress,
            ProjectAssetKind.Geometry, "donor", ProjectAssetIngress.Binary).Result);
    }

    [Fact]
    public async Task Two_game_models_whose_replacements_fight_over_one_mesh_are_refused_by_name_and_never_by_identity()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        new LabSettings { Author = "TestAuthor", LibraryRoot = game.At("library") }.Save();
        var (vfs, desk) = BuildablePropInstall(game, secondDesk: true);
        var vm = Window(game, vfs, game.At(Path.Combine("index", "search.bin")));
        IGameSearchHost host = vm;
        var other = AuthoredEditSession.Clone(desk);
        other.Root.LogicalBundle = SecondPropBundle;
        other.Bundles = new List<string> { SecondMeshBundle, MatsBundle };
        Assert.Null(await host.AddGameModelAsync(desk));
        Assert.Null(await host.AddGameModelAsync(other));
        var ids = vm.EditSession.GameModels().Select(model => model.Id).ToList();
        Assert.Equal(2, ids.Distinct().Count());

        vm.SelectedStep = WorkflowStep.Edit;
        for (int i = 0; i < 200 && ids.Any(id => vm.SubjectModels.TryGet(id, "Desk") is null); i++) await Task.Delay(25);
        vm.EditPage.Rebuild();
        await vm.EditPage.InstallReadsLandedAsync();
        var parts = vm.EditPage.Nodes.Select(node => Assert.Single(node.Children, child => child.IsPart)).ToList();
        Assert.Equal(2, parts.Count);
        string donor = game.At("donor.glb");
        WriteDonorGlb(donor);
        foreach (var part in parts)
        {
            vm.EditPage.NewEditCommand.Execute(part);
            var edit = vm.EditSession.Snapshot().EditDefinitions.Single(candidate =>
                candidate.Target.SameAs(part.Part!));
            Replace(vm.EditSession, edit.Id, donor);
        }
        Assert.Equal(2, vm.EditSession.Snapshot().Always.Count);
        AuthoredProjectSerializer.Save(vm.EditSession.Snapshot(),
            ModProject.ManifestPathFor(vm.EditSession.Snapshot().RootDir!));

        // the plan sees two meshes, each replaced once; only the draws say they are one
        var planning = vm.PlanBuild(vm.EditSession.Snapshot(), System.Threading.CancellationToken.None);
        Assert.True(planning.Plan!.CanBuild, string.Join("; ", planning.Plan.Conflicts));
        var refusal = Assert.ThrowsAny<Exception>(() => BuildInto(vm, vfs, game.At("built"), game.At("caches")));

        Assert.Matches(CatalogShape.Of(CoreStrings.BuildReplacementsShareMesh(CatalogShape.Any, CatalogShape.Any)),
            refusal.Message);
        Assert.Contains("Desk", refusal.Message, StringComparison.Ordinal);
        Assert.All(ids, id => Assert.DoesNotContain(id, refusal.Message, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void An_import_that_cannot_find_a_game_model_gives_the_reason_in_the_modder_s_words()
    {
        var model = GameModelRules.Create(PropIndex("100"), 0);

        Assert.Equal(CoreStrings.ImportReasonGameModelNeedsSearch("Desk"), GameModelRules.Find(model, "200", null).ImportProblem);
        var gone = GameModelRules.Find(model, "200", new GameSearchIndex("200", new[] { "x.bundle" },
            Array.Empty<FoundAsset>(), Array.Empty<FoundMaterial>(), Array.Empty<FoundModel>(), Array.Empty<FoundSlot>()));
        Assert.Equal(CoreStrings.ImportReasonGameModelNotFound("Desk"), gone.ImportProblem);
    }

    [Fact]
    public async Task A_game_model_of_an_earlier_game_version_says_so_on_its_row_until_the_game_is_searched()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var vfs = PropInstall(game);
        var older = GameModelRules.Create(PropIndex("older"), 0);
        string dir = game.At(Path.Combine("mods", "Older"));
        var project = new AuthoredProject { Info = { Name = "Older" } };
        var session = new AuthoredEditSession(project);
        string olderId = session.AddGameModel(older).Id;
        AuthoredProjectSerializer.Save(session.Snapshot(), ModProject.ManifestPathFor(dir));

        var vm = Window(game, vfs, game.At(Path.Combine("index", "none.bin")));
        Assert.True(await vm.OpenModAsync(dir));
        vm.SelectedStep = WorkflowStep.Edit;
        // the open reads the mod's items in the background
        for (int i = 0; i < 200 && !vm.SubjectModels.IsUnreadable(olderId, "Desk"); i++) await Task.Delay(25);
        vm.EditPage.Rebuild();
        await vm.EditPage.InstallReadsLandedAsync();

        var row = Assert.Single(vm.EditPage.Nodes);
        Assert.Equal(CoreStrings.GameModelNeedsSearch("Desk"), row.Problem);
        Assert.Equal("Desk", row.Title);
        Assert.Single(vm.EditSession.GameModels());

        ((IGameSearchHost)vm).HoldSearchIndex(vfs, PropIndex(vfs.CatalogVersion));
        var part = await PartRow(vm);

        Assert.Null(Assert.Single(vm.EditPage.Nodes).Problem);
        Assert.Equal("Desk_lod0", part.Part!.RendererSlot);
        Assert.Equal("older", Assert.Single(vm.EditSession.GameModels()).Root.GameBuild);
    }
}
