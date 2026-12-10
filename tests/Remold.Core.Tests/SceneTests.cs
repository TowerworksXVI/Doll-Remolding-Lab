using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Remold.App.ViewModels;
using Remold.App.ViewModels.EditPage;
using Remold.Core.Bundles;
using Remold.Core.Export;
using Remold.Core.Mesh;
using Remold.Core.Migoto;
using Remold.Core.Model;
using Remold.Core.Project;
using Remold.Core.Search;
using Remold.Core.Tests.Support;
using Remold.Core.Workbench;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>A scene: an item whose parts are the distinct meshes its renderers draw. How it reads, how it is
/// offered and held, and how its parts stand on the Edit and Build pages beside every other item's.</summary>
[Collection("Dispatcher")]   // serialized with every other settings.json reader and writer
public sealed class SceneTests
{
    private const string SceneName = "Market";
    private const string SceneBundleName = "scene.bundle", SceneHash = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
    private const string MeshBundleName = "wall.bundle", MeshHash = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
    private const string MatsBundleName = "stone.bundle", MatsHash = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3";
    private const string CrateBundleName = "crate.bundle", CrateHash = "d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4";

    private static readonly float[] Quad = { 0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0 };
    private static readonly int[] QuadTris = { 0, 1, 2, 1, 3, 2 };
    private static readonly float[] Tri = { 0, 0, 0, 2, 0, 0, 0, 2, 0 };
    private static readonly int[] TriTris = { 0, 1, 2 };

    private sealed record Install(GameVfs Vfs, long Rock, long SmallRock, long Flag, long Wall, long Material,
        long Texture);

    /// <summary>The scene "Market": two plain renderers drawing one mesh the scene stores itself ("rock", four
    /// vertices), a plain renderer drawing another mesh of that name the scene stores (three vertices), a
    /// skinned renderer drawing a mesh of its own ("flag"), and a plain renderer drawing "wall", a mesh of a
    /// bundle of its own. Every renderer draws with "M_stone", whose image "stone_d" sits beside it. A second
    /// bundle holds the prop "Crate", whose renderer draws the very same "wall".</summary>
    private static Install Make(TempGame game)
    {
        string abw = Path.Combine(game.Root, "AssetBundles_Windows");
        Directory.CreateDirectory(abw);
        long wall = SyntheticBundle.BuildOneMesh(Path.Combine(abw, MeshHash + ".bundle"), "wall", Quad, QuadTris,
            bundleName: MeshBundleName);
        SyntheticBundle.BuildOneMaterial(Path.Combine(abw, MatsHash + ".bundle"), MatsBundleName,
            materialName: "M_stone", materialPathId: 21, texEnvs: new[] { ("_BaseMap", 0, 2L) },
            externalCabs: Array.Empty<string>(),
            localTexture: new SyntheticBundle.TextureSpec("stone_d", 4, 4,
                SyntheticBundle.SolidRgba32(4, 4, 0x70, 0x70, 0x70, 0xFF)), cabName: "CAB-stone");
        var scene = new SceneBundle(SceneBundleName, SceneName);
        int meshes = scene.External("CAB-gf2synthetic"), stone = scene.External("CAB-stone");
        long rock = scene.Mesh("rock", Quad, QuadTris);
        long small = scene.Mesh("rock", Tri, TriTris);
        long flag = scene.Mesh("flag", Tri, new[] { 0, 2, 1 });
        scene.Plain("Rock_A", (0, rock), (stone, 21))
            .Plain("Rock_B", (0, rock), (stone, 21))
            .Plain("Pebble", (0, small), (stone, 21))
            .Skinned("Flag", (0, flag), (stone, 21))
            .Plain("Wall", (meshes, wall), (stone, 21));
        scene.Write(Path.Combine(abw, SceneHash + ".bundle"));
        WorkbenchPrefab.Build(Path.Combine(abw, CrateHash + ".bundle"), bundleName: CrateBundleName, rootName: "Crate",
            slots: new[] { new WorkbenchPrefab.SlotSpec("Crate_lod0", new[] { (2, 21L) }, Mesh: (1, wall), Renderer: SlotRenderer.Static) },
            recipe: null, externalCabs: new[] { "CAB-gf2synthetic", "CAB-stone" });
        var vfs = TestVfs.Create(game.Root, Array.Empty<(string, string)>(), null,
            (SceneBundleName, SceneHash), (MeshBundleName, MeshHash), (MatsBundleName, MatsHash), (CrateBundleName, CrateHash));
        return new Install(vfs, rock, small, flag, wall, 21, 2);
    }

    /// <summary>The index of that install: the scene, its meshes, the material and its image, and the prop
    /// "Crate" drawing the scene's "wall".</summary>
    private static GameSearchIndex Index(string build, Install install, bool crate = true)
    {
        var bundles = new[] { SceneBundleName, MeshBundleName, MatsBundleName, CrateBundleName };
        var assets = new List<FoundAsset>
        {
            new(FoundAssetKind.Mesh, "rock", 0, 1, install.Rock, 4, 0, 0, -1),        // 0
            new(FoundAssetKind.Mesh, "rock", 0, 1, install.SmallRock, 3, 0, 0, -1),   // 1
            new(FoundAssetKind.Mesh, "flag", 0, 1, install.Flag, 3, 0, 0, -1),        // 2
            new(FoundAssetKind.Mesh, "wall", 1, 0, install.Wall, 4, 0, 0, -1),        // 3
            new(FoundAssetKind.Texture, "stone_d", 2, 0, install.Texture, 4, 4, 4, -1), // 4
        };
        var materials = new[] { new FoundMaterial("M_stone", 2, 0, install.Material, new[] { 4 }) };
        var models = new List<FoundModel> { new(SceneName, FoundModelKind.Scene, 0, 0) };
        var slots = new List<FoundSlot>
        {
            new(0, "", false, 0, new[] { 0 }),
            new(0, "", false, 1, new[] { 0 }),
            new(0, "", true, 2, new[] { 0 }),
            new(0, "", false, 3, new[] { 0 }),
        };
        if (crate)
        {
            models.Add(new FoundModel("Crate", FoundModelKind.Prefab, 3, 1));
            slots.Add(new FoundSlot(1, "Crate_lod0", false, 3, new[] { 0 }));
        }
        return new GameSearchIndex(build, bundles, assets, materials, models, slots);
    }

    private static MainWindowViewModel Window(TempGame game, GameVfs vfs)
    {
        var vm = new MainWindowViewModel(startLoad: false, pageDispatch: work => work(),
            cacheRootFor: () => game.At("cache")) { IsScanning = false };
        vm.SetLoadedInstallForTest(vfs, game.Root, Array.Empty<Character>());
        vm.SearchIndexFileFor = _ => game.At(Path.Combine("index", "search.bin"));
        return vm;
    }

    private static async Task<EditNodeVm> SceneRow(MainWindowViewModel vm)
    {
        vm.SelectedStep = WorkflowStep.Edit;
        string id = Assert.Single(vm.EditSession.Scenes()).Id;
        for (int i = 0; i < 200 && vm.SubjectModels.TryGet(id, SceneName) is null; i++) await Task.Delay(25);
        vm.EditPage.Rebuild();
        await vm.EditPage.InstallReadsLandedAsync();
        return Assert.Single(vm.EditPage.Nodes, node => node.Subject == id);
    }

    // ---- the read ---------------------------------------------------------------------------------------

    [Fact]
    public void A_scene_reads_as_one_part_per_mesh_its_renderers_draw_each_read_where_it_is_stored()
    {
        using var game = new TempGame();
        var install = Make(game);
        var record = SceneRules.Create(Index("100", install), 0);
        Assert.Equal(SceneBundleName, record.Bundle);
        Assert.Equal(new[] { MatsBundleName, MeshBundleName }, record.Bundles);

        var model = SubjectModelBuilder.Build(install.Vfs.Catalog, logical => install.Vfs.TryDeobfuscateLogical(logical),
            SceneRules.OutfitOf(record), "s");

        Assert.Empty(model.Problems);
        // two renderers drawing one mesh are one part; two meshes of one name are told apart by their size
        Assert.Equal(new[] { "flag", "rock (3)", "rock (4)", "wall" }, model.Parts.Select(part => part.SlotName));
        var rock = model.Parts.Single(part => part.SlotName == "rock (4)");
        Assert.Equal((SceneBundleName, install.Rock, 1), (rock.MeshBundle, rock.MeshPathId, rock.MeshFile));
        Assert.True(rock.IsStatic);
        var wall = model.Parts.Single(part => part.SlotName == "wall");
        Assert.Equal((MeshBundleName, install.Wall, 0), (wall.MeshBundle, wall.MeshPathId, wall.MeshFile));
        Assert.False(model.Parts.Single(part => part.SlotName == "flag").IsStatic);
        var material = Assert.Single(wall.Materials);
        Assert.Equal(("M_stone", MatsBundleName), (material.Name, material.Bundle));
        Assert.Equal("stone_d", Assert.Single(material.Maps).TextureName);
        Assert.True(model.PartsPoolAlone);
        Assert.All(model.Parts, part => Assert.False(part.AmbiguousMaterials));
    }

    [Fact]
    public void A_scene_is_found_again_by_name_after_an_update_and_never_by_guess()
    {
        using var game = new TempGame();
        var install = Make(game);
        var record = SceneRules.Create(Index("100", install), 0);
        record.Id = "s";

        Assert.True(SceneRules.SameScene(record, SceneRules.Find(record, "100", null).Current!));
        Assert.Equal(CoreStrings.GameModelNeedsSearch(SceneName), SceneRules.Find(record, "200", null).Problem);
        var found = SceneRules.Find(record, "200", Index("200", install)).Current!;
        Assert.Equal(("s", "200", SceneBundleName), (found.Id, found.GameBuild, found.Bundle));
        var none = new GameSearchIndex("200", new[] { "x" }, Array.Empty<FoundAsset>(), Array.Empty<FoundMaterial>(),
            Array.Empty<FoundModel>(), Array.Empty<FoundSlot>());
        Assert.Equal(CoreStrings.PlanReasonSceneNotFound, SceneRules.Find(record, "200", none).PlanProblem);
        Assert.Equal(CoreStrings.ImportReasonSceneNotFound(SceneName), SceneRules.Find(record, "200", none).ImportProblem);
    }

    [Fact]
    public void Scenes_of_one_name_that_draw_the_very_same_things_are_one_row_and_others_are_told_apart()
    {
        using var game = new TempGame();
        var install = Make(game);
        var index = Index("100", install, crate: false);
        var models = index.Models.Append(new FoundModel(SceneName, FoundModelKind.Scene, 1, 0))
            .Append(new FoundModel(SceneName, FoundModelKind.Scene, 2, 0)).ToList();
        var slots = index.Slots.Concat(index.Slots.Select(slot => slot with { Model = 1 }))
            .Append(new FoundSlot(2, "", false, 3, new[] { 0 })).ToList();
        var three = new GameSearchIndex("100", index.Bundles, index.Assets, index.Materials, models, slots);

        Assert.Equal(0, GameModelRules.ItemOf(three, 1));
        Assert.Equal(2, GameModelRules.ItemOf(three, 2));
        Assert.Equal((4, 14), (GameModelRules.Distinction(three, 0)!.Parts, GameModelRules.Distinction(three, 0)!.Vertices));
        Assert.Equal((1, 4), (GameModelRules.Distinction(three, 2)!.Parts, GameModelRules.Distinction(three, 2)!.Vertices));
    }

    // ---- the tab, the Edit page, Build ------------------------------------------------------------------

    [Fact]
    public async Task A_scene_row_is_one_item_whose_tick_makes_no_edit_and_whose_mod_reopens_with_no_index()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        new LabSettings { Author = "TestAuthor", LibraryRoot = game.At("library") }.Save();
        var install = Make(game);
        var vm = Window(game, install.Vfs);
        ((IGameSearchHost)vm).HoldSearchIndex(install.Vfs, Index(install.Vfs.CatalogVersion, install));
        vm.GameSearch.Query = "rock";
        await vm.GameSearch.SearchCommand.ExecuteAsync(null);

        var row = Assert.IsType<GameSearchSceneRow>(Assert.Single(vm.GameSearch.Rows));
        Assert.Equal((SceneName, Remold.App.Strings.GameSearchKindScene, "rock"), (row.Name, row.Kind, row.Matched));
        // the row says how many parts ticking it will read, before it is ticked
        Assert.Equal(Remold.App.Strings.GameSearchParts_Other(4), row.Detail);
        Assert.True(row.CanTick);
        row.IsInMod = true;
        for (int i = 0; i < 200 && vm.EditSession.Scenes().Count == 0; i++) await Task.Delay(25);
        for (int i = 0; i < 200 && !row.CanTick; i++) await Task.Delay(25);
        Assert.True(row.IsInMod);
        var project = vm.EditSession.Snapshot();
        Assert.Empty(project.EditDefinitions);
        Assert.Empty(project.Always);
        Assert.Empty(project.KeyGroups);
        Assert.Equal(Remold.App.Strings.PickTabGameSearchCount(1), vm.GameSearchTabHeader);

        // on the Build page nowhere
        vm.SelectedStep = WorkflowStep.Build;
        vm.BuildPage.Rebuild();
        await vm.BuildPage.ReplanAsync();
        Assert.Empty(vm.BuildPage.Subjects);
        Assert.Empty(vm.BuildPage.Groups);

        // the mod reopens with the scene and its parts, with no index
        string dir = project.RootDir!;
        AuthoredProjectSerializer.Save(project, ModProject.ManifestPathFor(dir));
        Assert.Equal(AuthoredProject.SearchItemSchema, AuthoredProjectSerializer.SchemaOf(dir));
        var reopened = Window(game, install.Vfs);
        Assert.True(await reopened.OpenModAsync(dir));
        var scene = await SceneRow(reopened);
        Assert.Equal(SceneName, scene.Title);
        Assert.Equal(new[] { "flag", "rock (3)", "rock (4)", "wall" },
            scene.Children.Where(node => node.IsPart).Select(node => node.Part!.RendererSlot));
        Assert.False(File.Exists(game.At(Path.Combine("index", "search.bin"))));
        Assert.Equal(SceneName, Assert.IsType<GameSearchSceneRow>(Assert.Single(reopened.GameSearch.ModRows)).Name);

        // taken out, the mod saves as a mod holding none
        reopened.EditSession.ForgetSubject(Assert.Single(reopened.EditSession.Scenes()).Id, SceneName);
        string plain = AuthoredProjectSerializer.Serialize(reopened.EditSession.Snapshot());
        Assert.Contains("\"schema\": 3", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("\"scenes\"", plain, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_scene_part_takes_ordinary_edits_and_its_hide_builds_on_the_mesh_the_scene_stores()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        new LabSettings { Author = "TestAuthor", LibraryRoot = game.At("library") }.Save();
        var install = Make(game);
        var vm = Window(game, install.Vfs);
        Assert.Null(await ((IGameSearchHost)vm).AddSceneAsync(SceneRules.Create(Index(install.Vfs.CatalogVersion, install), 0)));
        var part = Assert.Single((await SceneRow(vm)).Children, node => node.IsPart && node.Part!.RendererSlot == "rock (4)");
        Assert.Equal(EditNodeKind.Part, part.Kind);
        Assert.True(part.HasMesh);
        Assert.Equal("stone_d", Assert.Single(Assert.Single(part.MapGroups).Cards).GameTextureName);

        vm.EditPage.NewEditCommand.Execute(part);
        var content = Assert.Single(vm.EditSession.Snapshot().EditDefinitions);
        Assert.Equal(new[] { content.Id }, vm.EditSession.Snapshot().Always);
        vm.EditSession.RenameEdit(content.Id, "Moss");
        string copy = vm.EditSession.DuplicateEdit(content.Id);
        vm.EditSession.CreateKeyGroup("F8", copy);
        vm.EditSession.DeleteEdit(copy);
        vm.EditSession.DeleteEdit(content.Id);
        Assert.Empty(vm.EditSession.Snapshot().EditDefinitions);

        vm.EditPage.HidePartCommand.Execute(Assert.Single((await SceneRow(vm)).Children,
            node => node.IsPart && node.Part!.RendererSlot == "rock (4)"));
        var hide = Assert.Single(vm.EditSession.Snapshot().EditDefinitions);
        Assert.Equal(EditDefinitionKind.Hide, hide.Kind);
        var slot = vm.EditSession.Snapshot().TargetSlots.Single(candidate => candidate.Input == TargetInputKind.Geometry);
        Assert.Equal((SceneBundleName, install.Rock, 1), (slot.Mesh!.LogicalBundle, slot.Mesh.PathId, slot.Mesh.File));
        AuthoredProjectSerializer.Save(vm.EditSession.Snapshot(), ModProject.ManifestPathFor(vm.EditSession.Snapshot().RootDir!));

        string built = GameModelTests.BuildInto(vm, install.Vfs, game.At("built"), game.At("caches"));

        string ini = File.ReadAllText(Path.Combine(built, "mod.ini"));
        var bytes = install.Vfs.TryDeobfuscateLogical(SceneBundleName)!;
        string ib = BufferHash.Compute(bytes, "rock", new MeshSelector(install.Rock, null, 1)).Ib.ToString("x8");
        Assert.Contains($"hash = {ib}", ini, StringComparison.Ordinal);
        Assert.Contains("handling = skip", ini, StringComparison.Ordinal);
        string id = Assert.Single(vm.EditSession.Scenes()).Id;
        Assert.DoesNotContain(id, ini, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(id, File.ReadAllText(Path.Combine(built, "gf2mod.json")), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"scenes\"", File.ReadAllText(Path.Combine(built, RepairData.FileName)), StringComparison.Ordinal);

        // the built mod imports with its scene and its hide
        var importer = Window(game, install.Vfs);
        Assert.True(await importer.ImportModAsync(built));
        var scene = Assert.Single(importer.EditSession.Scenes());
        Assert.Equal((id, SceneName), (scene.Id, scene.Name));
        var imported = Assert.Single(importer.EditSession.Snapshot().EditDefinitions);
        Assert.Equal((EditDefinitionKind.Hide, "rock (4)"), (imported.Kind, imported.Target.RendererSlot));
    }

    [Fact]
    public async Task A_replacement_on_a_plain_scene_part_builds_as_a_swap_of_that_mesh_s_own_buffers()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var install = Make(game);
        var vm = Window(game, install.Vfs);
        Assert.Null(await ((IGameSearchHost)vm).AddSceneAsync(SceneRules.Create(Index(install.Vfs.CatalogVersion, install), 0)));
        var wall = Assert.Single((await SceneRow(vm)).Children, node => node.IsPart && node.Part!.RendererSlot == "wall");

        // an ordinary edit on the part, given a new mesh the way a file sent back from Blender is
        vm.EditPage.NewEditCommand.Execute(wall);
        var edit = Assert.Single(vm.EditSession.Snapshot().EditDefinitions);
        string donor = game.At(Path.Combine("in", "pyramid.glb"));
        Directory.CreateDirectory(Path.GetDirectoryName(donor)!);
        WritePyramid(donor);
        string slot = vm.EditSession.Slots(edit.Id).Single(state => state.Slot.Input == TargetInputKind.Geometry).Slot.Id;
        var ingress = ProjectAssetIngress.Begin(vm.EditSession.Snapshot(), edit.Id, slot, donor);
        vm.EditSession.PublishAssetForBinding(ingress, ProjectAssetKind.Geometry, "pyramid", ProjectAssetIngress.Binary);
        AuthoredProjectSerializer.Save(vm.EditSession.Snapshot(), ModProject.ManifestPathFor(vm.EditSession.Snapshot().RootDir!));

        string built = GameModelTests.BuildInto(vm, install.Vfs, game.At("built"), game.At("caches"));

        // one section on the wall's own index buffer: the game's draw is skipped and the new buffers are
        // drawn in its place, with no bone of any model to pose them by
        string ini = File.ReadAllText(Path.Combine(built, "mod.ini"));
        string ib = BufferHash.Compute(install.Vfs.TryDeobfuscateLogical(MeshBundleName)!, "wall",
            new MeshSelector(install.Wall)).Ib.ToString("x8");
        string section = ini.Split((char)10 + "[").Single(part => part.StartsWith("TextureOverride_Rigid", StringComparison.Ordinal));
        Assert.Contains($"hash = {ib}", section, StringComparison.Ordinal);
        Assert.Contains("handling = skip", section, StringComparison.Ordinal);
        Assert.Contains("drawindexed = 18, 0, 0", ini, StringComparison.Ordinal);
        Assert.Contains(Directory.GetFiles(built), file => Path.GetFileName(file).StartsWith("rigid_vb0", StringComparison.Ordinal));
        Assert.Contains(Directory.GetFiles(built), file => Path.GetFileName(file).StartsWith("rigid_ib", StringComparison.Ordinal));
    }

    /// <summary>A five-vertex pyramid, six triangles, written as a glb.</summary>
    private static void WritePyramid(string file)
    {
        var mesh = new UnityMesh
        {
            Name = "donor",
            VertexCount = 5,
            Channels = new Dictionary<string, float[]>
            {
                ["Vertex"] = new float[] { 0, 0, 0, 4, 0, 0, 4, 0, 4, 0, 0, 4, 2, 6, 2 },
                ["Normal"] = Enumerable.Range(0, 5).SelectMany(_ => new float[] { 0, 1, 0 }).ToArray(),
                ["Tangent"] = Enumerable.Range(0, 5).SelectMany(_ => new float[] { 1, 0, 0, 1 }).ToArray(),
                ["TexCoord0"] = new float[] { 0, 0, 1, 0, 1, 1, 0, 1, 0.5f, 0.5f },
                ["BlendWeight"] = Enumerable.Range(0, 5).SelectMany(_ => new float[] { 1, 0, 0, 0 }).ToArray(),
                ["BlendIndices"] = new float[20],
            },
            Dims = new Dictionary<string, int>
            { ["Vertex"] = 3, ["Normal"] = 3, ["Tangent"] = 4, ["TexCoord0"] = 2, ["BlendWeight"] = 4, ["BlendIndices"] = 4 },
            Submeshes = new List<int[]> { new[] { 0, 1, 4, 1, 2, 4, 2, 3, 4, 3, 0, 4, 0, 2, 1, 0, 3, 2 } },
        };
        var skin = new MeshSkin { BoneHashes = new[] { 0x11111111u }, BindPoses = new[] { System.Numerics.Matrix4x4.Identity } };
        MeshGltf.ExportRiggedGlb(mesh, skin, _ => null, file);
    }

    [Fact]
    public async Task A_scene_ticked_in_one_mod_is_not_added_to_the_mod_opened_while_it_was_read()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var install = Make(game);
        var vm = Window(game, install.Vfs);
        // the modder starts another mod while the scene is still being read
        vm.SearchItemReadForTests = vm.NewMod;

        string? answer = await ((IGameSearchHost)vm).AddSceneAsync(
            SceneRules.Create(Index(install.Vfs.CatalogVersion, install), 0));

        // not added, with nothing to say about the row; the new mod holds no scene and saves as a mod with none
        Assert.Equal(GameSearchVm.NotAdded, answer);
        Assert.Empty(vm.EditSession.Scenes());
        Assert.Empty(vm.GameSearch.ModRows);
        Assert.Equal(AuthoredProject.CurrentSchema, AuthoredProject.SchemaFor(vm.EditSession.Snapshot()));
    }

    [Fact]
    public async Task A_scene_of_an_earlier_game_version_says_so_on_its_row_until_the_game_is_searched()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var install = Make(game);
        var older = SceneRules.Create(Index("older", install), 0);
        string dir = game.At(Path.Combine("mods", "Older"));
        var session = new AuthoredEditSession(new AuthoredProject { Info = { Name = "Older" } });
        session.AddScene(older);
        AuthoredProjectSerializer.Save(session.Snapshot(), ModProject.ManifestPathFor(dir));

        var vm = Window(game, install.Vfs);
        Assert.True(await vm.OpenModAsync(dir));
        vm.SelectedStep = WorkflowStep.Edit;
        // the open looks for the item in the background
        for (int i = 0; i < 200 && (vm.EditPage.Nodes.Count != 1 || vm.EditPage.Nodes[0].Problem is null); i++)
            await Task.Delay(25);
        var row = Assert.Single(vm.EditPage.Nodes);
        Assert.Equal(CoreStrings.GameModelNeedsSearch(SceneName), row.Problem);
        Assert.Equal(SceneName, row.Title);
        Assert.DoesNotContain(row.Children, node => node.IsPart);

        // the index of the loaded game version finds it again, with its parts, and the record keeps the
        // version it was added in
        ((IGameSearchHost)vm).HoldSearchIndex(install.Vfs, Index(install.Vfs.CatalogVersion, install));
        var found = await SceneRow(vm);
        for (int i = 0; i < 200 && !found.Children.Any(node => node.IsPart); i++)
        {
            await Task.Delay(25);
            found = await SceneRow(vm);
        }
        Assert.Null(found.Problem);
        Assert.Equal(new[] { "flag", "rock (3)", "rock (4)", "wall" },
            found.Children.Where(node => node.IsPart).Select(node => node.Part!.RendererSlot));
        Assert.Equal("older", Assert.Single(vm.EditSession.Scenes()).GameBuild);
    }

    [Fact]
    public void A_scene_part_opens_in_Blender_with_the_images_its_renderer_draws_it_with()
    {
        using var game = new TempGame();
        var install = Make(game);
        var index = Index(install.Vfs.CatalogVersion, install);
        var scene = SceneRules.Create(index, 0);
        scene.Id = "scene-item";
        string glb = game.At(Path.Combine("out", "wall.glb"));
        string texDir = game.At(Path.Combine("out", "textures"));
        var lines = new List<string>();

        AssetExporter.BuildRiggedGlbs(game.Root, install.Vfs, SceneRules.OutfitOf(scene), scene.Id,
            new List<(string, string, string, string?, IReadOnlyList<float>?, MeshSelector, string?)>
            {
                ("wall", MeshBundleName, "wall", glb, null, new MeshSelector(install.Wall), null),
            },
            texDir, log: new InlineProgress(lines.Add));

        // the part's material is the scene's own, so its image is written beside the mesh and nothing says
        // the part went out with none
        Assert.True(File.Exists(glb));
        Assert.Contains(Directory.GetFiles(texDir, "*.png"),
            png => Path.GetFileName(png).Contains("stone_d", StringComparison.Ordinal));
        Assert.DoesNotContain(CoreStrings.ExportUntextured("wall"), lines);
    }

    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    [Fact]
    public async Task A_scene_part_and_a_game_model_part_count_each_other_in_their_sharing_notes()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var install = Make(game);
        var index = Index(install.Vfs.CatalogVersion, install);
        var vm = Window(game, install.Vfs);
        IGameSearchHost host = vm;
        Assert.Null(await host.AddSceneAsync(SceneRules.Create(index, 0)));
        host.HoldSearchIndex(install.Vfs, index);
        async Task<EditNodeVm> Part(string slot) =>
            (await SceneRow(vm)).Children.Single(node => node.IsPart && node.Part!.RendererSlot == slot);
        var wall = await SharingOf(() => Part("wall"));

        Assert.Equal(Remold.App.Strings.EditSharedMesh_One(1) + " · " + Remold.App.Strings.EditSharedImages_One(1),
            wall!.Line);
        Assert.Equal("Crate", wall.Tip);
        Assert.Equal(Remold.App.Strings.EditSharedImages_One(1), (await SharingOf(() => Part("rock (4)")))!.Line);

        // the game model's part counts the scene
        var models = Window(game, install.Vfs);
        Assert.Null(await ((IGameSearchHost)models).AddGameModelAsync(GameModelRules.Create(index, 1)));
        ((IGameSearchHost)models).HoldSearchIndex(install.Vfs, index);
        models.SelectedStep = WorkflowStep.Edit;
        string id = Assert.Single(models.EditSession.GameModels()).Id;
        for (int i = 0; i < 200 && models.SubjectModels.TryGet(id, "Crate") is null; i++) await Task.Delay(25);
        EditNodeVm Crate()
        {
            models.EditPage.Rebuild();
            return Assert.Single(Assert.Single(models.EditPage.Nodes).Children, node => node.IsPart);
        }
        Crate();
        await models.EditPage.InstallReadsLandedAsync();
        Assert.Equal(SceneName, (await SharingOf(() => Task.FromResult(Crate())))!.Tip);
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
}
