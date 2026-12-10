using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Remold.App.ViewModels;
using Remold.App.ViewModels.EditPage;
using Remold.Core.Bundles;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Search;
using Remold.Core.Tests.Support;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>A single image: an image no part of any item binds, held as an item of one part that has the image
/// and no mesh. What the index offers as one, how the project records it, and how its edit builds and imports.</summary>
[Collection("Dispatcher")]   // serialized with every other settings.json reader and writer
public sealed class SingleImageTests : IDisposable
{
    private const string Name = "Icon_Test";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "drl-image-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, byte[]> _bundles = new(StringComparer.Ordinal);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---- the index ------------------------------------------------------------------------------------

    /// <summary>An index holding: a model drawing "Shirt" through a material that binds "shirt_d"; "Icon_A"
    /// twice (two copies of one image) and once more at another size; "Sheet" with a sprite "Star" cut from
    /// it; "scene_d" that only a scene's material binds; and "float_d" in a format no mod can hash.</summary>
    private static GameSearchIndex Index()
    {
        var assets = new List<FoundAsset>
        {
            new(FoundAssetKind.Mesh, "Shirt_lod0", 0, 0, 10, 3, 0, 0, -1),          // 0
            new(FoundAssetKind.Texture, "shirt_d", 0, 0, 11, 4, 4, 4, -1),          // 1
            new(FoundAssetKind.Texture, "Icon_A", 1, 0, 20, 8, 8, 4, -1),           // 2
            new(FoundAssetKind.Texture, "Icon_A", 2, 0, 21, 8, 8, 4, -1),           // 3
            new(FoundAssetKind.Texture, "Icon_A", 2, 0, 22, 16, 16, 4, -1),         // 4
            new(FoundAssetKind.Texture, "Sheet", 1, 0, 30, 32, 32, 4, -1),          // 5
            new(FoundAssetKind.Sprite, "Star", 1, 0, 31, 4, 4, 0, 5),               // 6
            new(FoundAssetKind.Texture, "scene_d", 3, 0, 40, 4, 4, 4, -1),          // 7
            new(FoundAssetKind.Mesh, "rock", 3, 0, 41, 3, 0, 0, -1),                // 8
            new(FoundAssetKind.Texture, "float_d", 1, 0, 50, 4, 4, 17, -1),         // 9 (RGBAHalf: hashed, not editable)
            new(FoundAssetKind.Texture, "crunch_d", 1, 0, 51, 4, 4, 28, -1),        // 10 (DXT1Crunched)
            new(FoundAssetKind.Texture, "deep_d", 1, 1, 52, 4, 4, 4, -1),           // 11 (second file)
        };
        var materials = new[]
        {
            new FoundMaterial("M_shirt", 0, 0, 12, new[] { 1 }),
            new FoundMaterial("M_rock", 3, 0, 42, new[] { 7 }),
        };
        var models = new[]
        {
            new FoundModel("Shirt", FoundModelKind.Prefab, 0, 1),
            new FoundModel("Level", FoundModelKind.Scene, 3, 0),
        };
        var slots = new[]
        {
            new FoundSlot(0, "Shirt_lod0", false, 0, new[] { 0 }),
            new FoundSlot(1, "", false, 8, new[] { 1 }),
        };
        return new GameSearchIndex("100", new[] { "shirt.bundle", "ui.bundle", "ui2.bundle", "level.bundle" },
            assets, materials, models, slots);
    }

    private static RosterReach<object> Reach(GameSearchIndex index) =>
        RosterReach<object>.Build(index, CatalogIndex(), Array.Empty<(Remold.Core.Model.Outfit, object)>());

    private static Remold.Core.Bundles.CatalogIndex CatalogIndex() =>
        Remold.Core.Bundles.CatalogIndex.ForTest(Array.Empty<(string, string)>(), null, Array.Empty<(string, string)>());

    [Fact]
    public void An_image_no_item_binds_is_a_single_image_and_one_any_item_binds_is_not()
    {
        var reach = Reach(Index());

        // a game model's material binds the shirt's image; only a scene's binds the scene's
        Assert.Equal(-1, SingleImageRules.SingleImageOf(reach, 1));
        Assert.Equal(-1, SingleImageRules.SingleImageOf(reach, 7));
        // copies of one name, size and format are one image, standing as the first
        Assert.Equal(2, SingleImageRules.SingleImageOf(reach, 2));
        Assert.Equal(2, SingleImageRules.SingleImageOf(reach, 3));
        Assert.Equal(new[] { 2, 3 }, SingleImageRules.CopiesOf(reach.Index, 3));
        Assert.Equal(4, SingleImageRules.SingleImageOf(reach, 4));
    }

    [Fact]
    public void A_search_of_images_finds_single_images_by_their_names_and_a_sprite_by_its_sheet()
    {
        var reach = Reach(Index());

        var icons = GameSearchQuery.Run(reach, "icon_a", SearchMode.Images);
        Assert.Equal(new[] { 2, 4 }, icons.Select(hit => hit.Image));
        Assert.All(icons, hit => Assert.Equal(new[] { "Icon_A" }, hit.Matched));

        var star = Assert.Single(GameSearchQuery.Run(reach, "star", SearchMode.Images));
        Assert.Equal(5, star.Image);
        Assert.Equal(new[] { "Star" }, star.Matched);

        // an image only a scene binds is found through the scene, and is no single image
        var scene = Assert.Single(GameSearchQuery.Run(reach, "scene_d", SearchMode.Images));
        Assert.Equal(1, scene.Scene);
        Assert.Equal(new[] { "scene_d" }, scene.Matched);
        Assert.Empty(GameSearchQuery.Run(reach, "icon_a", SearchMode.Meshes));
        Assert.True(Assert.Single(GameSearchQuery.Run(reach, "shirt_d", SearchMode.Images)).IsGameModel);
    }

    [Fact]
    public void An_image_search_lists_the_single_images_before_the_items_that_only_bind_a_match()
    {
        var reach = Reach(Index());

        // "s" is in a single image's name and in the names of images a game model and a scene bind
        var hits = GameSearchQuery.Run(reach, "s", SearchMode.Images);

        Assert.Contains(hits, hit => hit.IsSingleImage);
        Assert.Contains(hits, hit => !hit.IsSingleImage);
        int lastImage = hits.Select((hit, at) => hit.IsSingleImage ? at : -1).Max();
        int firstOther = hits.Select((hit, at) => hit.IsSingleImage ? int.MaxValue : at).Min();
        Assert.True(lastImage < firstOther);
    }

    [Fact]
    public void An_image_a_mod_cannot_carry_says_which_way_it_cannot()
    {
        var index = Index();

        Assert.Equal(SingleImageDelivery.Deliverable, SingleImageRules.Delivery(index, 2));
        Assert.Equal(SingleImageDelivery.NotEditable, SingleImageRules.Delivery(index, 9));
        Assert.Equal(SingleImageDelivery.NoOfflineHash, SingleImageRules.Delivery(index, 10));
        // an image in another serialized file of its bundle is read there by its exact identity
        Assert.Equal(SingleImageDelivery.Deliverable, SingleImageRules.Delivery(index, 11));
        Assert.Equal(1, SingleImageRules.Create(index, 11).Images.Single().File);
    }

    [Fact]
    public void A_single_image_is_found_again_by_its_name_size_and_format_and_says_so_where_it_cannot_be()
    {
        var record = SingleImageRules.Create(Index(), 2);
        record.Id = "i";
        Assert.Equal(new[] { ("ui.bundle", 20L), ("ui2.bundle", 21L) },
            record.Images.Select(image => (image.LogicalBundle, image.PathId)));

        Assert.True(SingleImageRules.SameImage(record, SingleImageRules.Find(record, "100", null).Current!));
        Assert.Equal(CoreStrings.SingleImageNeedsSearch("Icon_A"), SingleImageRules.Find(record, "200", null).Problem);
        var gone = SingleImageRules.Find(record, "200", new GameSearchIndex("200", new[] { "x" },
            Array.Empty<FoundAsset>(), Array.Empty<FoundMaterial>(), Array.Empty<FoundModel>(), Array.Empty<FoundSlot>()));
        Assert.Equal(CoreStrings.PlanReasonSingleImageNotFound, gone.PlanProblem);
        var moved = new GameSearchIndex("200", new[] { "elsewhere.bundle" },
            new[] { new FoundAsset(FoundAssetKind.Texture, "Icon_A", 0, 0, 77, 8, 8, 4, -1) },
            Array.Empty<FoundMaterial>(), Array.Empty<FoundModel>(), Array.Empty<FoundSlot>());
        var found = SingleImageRules.Find(record, "200", moved).Current!;
        Assert.Equal(("i", "elsewhere.bundle", 77L), (found.Id, found.Images.Single().LogicalBundle, found.Images[0].PathId));
    }

    // ---- the project, the build, the import -----------------------------------------------------------

    private sealed record World(BuildEnv Env, AuthoredEditSession Session, SingleImageItem Image, TargetPart Part,
        string Root, string[] Hashes);

    /// <summary>A single image stored twice (two copies of one name, size and format, different pixels) in two
    /// bundles, held by a mod as an item.</summary>
    private World Make()
    {
        Directory.CreateDirectory(_root);
        long first = SyntheticBundle.BuildOneTexture(Path.Combine(_root, "ui.bin"), Name, 8, 8,
            0x10, 0x20, 0x30, 0xFF, bundleName: "ui.bundle");
        long second = SyntheticBundle.BuildOneTexture(Path.Combine(_root, "ui2.bin"), Name, 8, 8,
            0x40, 0x50, 0x60, 0xFF, bundleName: "ui2.bundle");
        _bundles["ui.bundle"] = File.ReadAllBytes(Path.Combine(_root, "ui.bin"));
        _bundles["ui2.bundle"] = File.ReadAllBytes(Path.Combine(_root, "ui2.bin"));
        var record = new SingleImageItem
        {
            Name = Name, Width = 8, Height = 8, Format = 4,
            Images = new List<GameAssetRef>
            {
                new() { GameBuild = "100", LogicalBundle = "ui.bundle", PathId = first, Name = Name },
                new() { GameBuild = "100", LogicalBundle = "ui2.bundle", PathId = second, Name = Name },
            },
        };
        string project = Path.Combine(_root, "mod");
        Directory.CreateDirectory(project);
        var session = new AuthoredEditSession(new AuthoredProject
        {
            RootDir = project, TransportRoot = Path.Combine(_root, "round-trips"),
            Info = new ProjectInfo { Name = "Images", Version = "1.0" },
        });
        var held = session.AddSingleImage(record);
        var env = new BuildEnv((_, _) => null, _ => null, logical => _bundles.GetValueOrDefault(logical), "100",
            "0.0.0-test", SingleImageOf: (subject, outfit) =>
                session.SingleImageOf(subject, outfit) is { } image ? image : null);
        var part = new TargetPart { Subject = held.Id, Outfit = Name, RendererSlot = "" };
        return new World(env, session, held, part, project,
            new[] { SyntheticBundle.StockTexHash(_bundles["ui.bundle"], Name),
                SyntheticBundle.StockTexHash(_bundles["ui2.bundle"], Name) });
    }

    private static string Edit(World world)
    {
        var resolver = new LegacyProjectResolver(world.Env);
        world.Session.EnsurePartSlots(world.Part, resolver.ResolvePart);
        return world.Session.CreateEdit(world.Part);
    }

    private static void Paint(World world, string edit, Rgba32 colour)
    {
        string source = Path.Combine(world.Root, "..", "paint.png");
        using (var image = new Image<Rgba32>(8, 8, colour)) image.SaveAsPng(source);
        string slot = world.Session.Snapshot().TargetSlots.Single(candidate => candidate.Input == TargetInputKind.Image).Id;
        var ingress = ProjectAssetIngress.Begin(world.Session.Snapshot(), edit, slot, source);
        var published = world.Session.PublishAssetForBinding(ingress, ProjectAssetKind.Picture, "paint",
            ProjectAssetIngress.Png);
        Assert.Equal(ProjectAssetPublishResult.Published, published.Result);
    }

    private static AuthoredBuildPlan Plan(World world, AuthoredProject project)
    {
        var resolver = new LegacyProjectResolver(world.Env);
        return AuthoredBuildPlanner.Plan(project, new ProductionAuthoredBuildBackend(resolver.ResolvePart));
    }

    [Fact]
    public void A_held_single_image_records_the_image_and_no_renderer_and_a_mod_with_none_saves_as_schema_3()
    {
        var world = Make();
        string edit = Edit(world);

        var project = world.Session.Snapshot();
        var slot = Assert.Single(project.TargetSlots);
        Assert.Equal((TargetInputKind.Image, TargetSlotDomain.Game), (slot.Input, slot.Domain));
        Assert.Equal(world.Image.Images[0].PathId, slot.Image!.PathId);
        Assert.Equal(new[] { edit }, project.Always);
        string json = AuthoredProjectSerializer.Serialize(project);
        Assert.Contains("\"schema\": 4", json, StringComparison.Ordinal);
        Assert.Contains("\"single_images\"", json, StringComparison.Ordinal);
        var written = System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("target_slots")[0];
        Assert.False(written.TryGetProperty("renderer", out _));
        Assert.Equal("image", written.GetProperty("input").GetString());
        var back = AuthoredProjectSerializer.Deserialize(json);
        Assert.Empty(AuthoredProjectValidator.Errors(back));
        Assert.Equal(slot.Image.PathId, back.TargetSlots.Single().Image!.PathId);

        world.Session.ForgetSubject(world.Image.Id, Name);
        string plain = AuthoredProjectSerializer.Serialize(world.Session.Snapshot());
        Assert.Contains("\"schema\": 3", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("single_images", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void A_single_image_with_no_edit_builds_nothing()
    {
        var world = Make();
        var project = world.Session.Snapshot();

        var plan = Plan(world, project);

        Assert.Empty(plan.Parts);
        var refusal = Assert.Throws<AuthoredRefusalException>(() => ModBuilder.Build(
            AuthoredBuildExecution.Create(project, plan), world.Env, Path.Combine(_root, "out"), zip: false));
        Assert.Equal(CoreStrings.BuildNothingToBuild, refusal.Message);
    }

    [Fact]
    public void An_image_edit_used_in_two_states_of_a_key_group_builds_with_the_switch_its_rebind_reads()
    {
        var world = Make();
        string edit = Edit(world);
        Paint(world, edit, new Rgba32(0xFF, 0x00, 0xFF, 0xFF));
        // a key group of three states, two of which use the edit
        string group = world.Session.CreateKeyGroup("VK_F6", edit);
        world.Session.DuplicateState(group, 0);
        var project = world.Session.Snapshot();
        var uses = project.KeyGroups.Single().States.Select(state => state.ActiveEditIds.Contains(edit)).ToList();
        Assert.Equal((3, 2), (uses.Count, uses.Count(used => used)));
        var plan = Plan(world, project);
        Assert.True(plan.CanBuild);

        var built = ModBuilder.Build(AuthoredBuildExecution.Create(project, plan), world.Env,
            Path.Combine(_root, "out"), zip: false);

        // every variable a rebind tests is one the mod declares and sets, or the image never changes in game
        string ini = File.ReadAllText(Path.Combine(built.OutDir, "mod.ini"));
        var tested = System.Text.RegularExpressions.Regex.Matches(ini, @"^\s*(?:else )?if (\$[A-Za-z0-9_]+)",
                System.Text.RegularExpressions.RegexOptions.Multiline)
            .Select(match => match.Groups[1].Value).Distinct().ToList();
        Assert.NotEmpty(tested);
        Assert.All(tested, variable => Assert.Matches(
            new System.Text.RegularExpressions.Regex(@"^\s*global (?:persist )?" + System.Text.RegularExpressions.Regex.Escape(variable) + "(?![A-Za-z0-9_])",
                System.Text.RegularExpressions.RegexOptions.Multiline), ini));
    }

    [Fact]
    public void An_edit_on_a_single_image_builds_a_game_wide_rebind_on_each_copy_s_hash_and_imports_back()
    {
        var world = Make();
        string edit = Edit(world);
        Paint(world, edit, new Rgba32(0xFF, 0x00, 0xFF, 0xFF));
        var project = world.Session.Snapshot();
        var plan = Plan(world, project);
        Assert.True(plan.CanBuild, string.Join("; ", plan.Bindings.Where(binding => binding.Decision.BlocksBuild)
            .Select(binding => binding.Decision.Reason)));

        var built = ModBuilder.Build(AuthoredBuildExecution.Create(project, plan), world.Env,
            Path.Combine(_root, "out"), zip: false);

        string ini = File.ReadAllText(Path.Combine(built.OutDir, "mod.ini"));
        var dds = Assert.Single(Directory.GetFiles(built.OutDir, "*.dds"));
        foreach (string hash in world.Hashes)
        {
            int at = ini.IndexOf($"hash = {hash}", StringComparison.Ordinal);
            Assert.True(at > 0, ini);
            Assert.Contains($"[TextureOverride_Retex_{SectionName(hash)}]", ini, StringComparison.Ordinal);
        }
        Assert.NotEqual(world.Hashes[0], world.Hashes[1]);
        string sidecar = File.ReadAllText(Path.Combine(built.OutDir, "gf2mod.json"));
        Assert.All(world.Hashes, hash => Assert.Contains(hash, sidecar, StringComparison.Ordinal));
        var repair = RepairData.Read(built.OutDir);
        var change = Assert.Single(repair.Changes);
        Assert.Equal((world.Image.Id, Name, ""), (change.Character, change.Outfit, change.Mesh));
        Assert.Equal(Path.GetFileName(dds), change.Image!.File);
        Assert.Equal(world.Image.Id, Assert.Single(repair.SingleImages!).Id);

        // the folder read back is the same mod: the item, its one edit placed in Always, and the picture
        var inspection = ModImport.Inspect(built.OutDir, gameFilesRead: true, Path.Combine(_root, "import-tmp"));
        Assert.Null(inspection.Refusal?.Message);
        using var mod = inspection.Mod!;
        var resolver = new LegacyProjectResolver(world.Env);
        var result = ModImport.Materialize(mod, Path.Combine(_root, "imported"), _ => null, resolver.ResolvePart,
            resolver.RosterSlots, _ => Array.Empty<string>(), includeRepairData: true);
        var imported = AuthoredProjectSerializer.Load(result.ProjectFolder);
        Assert.Empty(AuthoredProjectValidator.Errors(imported));
        Assert.Equal(world.Image.Id, Assert.Single(imported.SingleImages!).Id);
        var importedEdit = Assert.Single(imported.EditDefinitions);
        Assert.Equal(new[] { importedEdit.Id }, imported.Always);
        var binding = Assert.Single(importedEdit.Bindings);
        Assert.Equal(BindingKind.ProjectAsset, binding.Kind);
        Assert.Equal(TargetInputKind.Image, imported.TargetSlots.Single(slot => slot.Id == binding.SlotId).Input);
    }

    /// <summary>The section a rebind of one hash is named by: the image's name, then its hash.</summary>
    private static string SectionName(string hash) => $"{ModBuilder.PartName(Name, "i")}_{hash}";

    // ---- the app: the tab, the Edit page, Build ---------------------------------------------------------

    private const string UiBundle = "uiicons.bundle", UiHash = "44444444444444444444444444444444";

    /// <summary>An install holding one image no part of any item binds, and the index that knows it.</summary>
    private static (GameVfs Vfs, GameSearchIndex Index, string Hash) ImageInstall(TempGame game)
    {
        string abw = Path.Combine(game.Root, "AssetBundles_Windows");
        Directory.CreateDirectory(abw);
        string file = Path.Combine(abw, UiHash + ".bundle");
        long pathId = SyntheticBundle.BuildOneTexture(file, Name, 8, 8, 0x30, 0x60, 0x90, 0xFF, bundleName: UiBundle);
        var vfs = TestVfs.Create(game.Root, Array.Empty<(string, string)>(), null, (UiBundle, UiHash));
        var index = new GameSearchIndex(vfs.CatalogVersion, new[] { UiBundle },
            new[] { new FoundAsset(FoundAssetKind.Texture, Name, 0, 0, pathId, 8, 8, 4, -1) },
            Array.Empty<FoundMaterial>(), Array.Empty<FoundModel>(), Array.Empty<FoundSlot>());
        return (vfs, index, SyntheticBundle.StockTexHash(File.ReadAllBytes(file), Name));
    }

    private sealed class ImmediateProgress : IProgress<string>
    {
        public string Value { get; private set; } = "";
        public void Report(string value) => Value = value;
    }

    private static MainWindowViewModel Window(TempGame game, GameVfs vfs)
    {
        var vm = new MainWindowViewModel(startLoad: false, pageDispatch: work => work(),
            cacheRootFor: () => game.At("cache")) { IsScanning = false };
        vm.SetLoadedInstallForTest(vfs, game.Root, Array.Empty<Remold.Core.Model.Character>());
        vm.SearchIndexFileFor = _ => game.At(Path.Combine("index", "search.bin"));
        return vm;
    }

    private static async Task<EditNodeVm> ImagePart(MainWindowViewModel vm)
    {
        vm.SelectedStep = WorkflowStep.Edit;
        vm.EditPage.Rebuild();
        await vm.EditPage.InstallReadsLandedAsync();
        var subject = Assert.Single(vm.EditPage.Nodes);
        Assert.Equal(Name, subject.Title);
        Assert.False(subject.HasMesh);
        return Assert.Single(subject.Children, node => node.IsPart);
    }

    [Fact]
    public async Task A_single_image_s_card_and_its_Open_read_the_very_image_even_beside_another_of_its_name()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        string abw = Path.Combine(game.Root, "AssetBundles_Windows");
        Directory.CreateDirectory(abw);
        // the bundle holds an image of the name first, then the one the item is
        var ids = SyntheticBundle.Build(Path.Combine(abw, UiHash + ".bundle"), UiBundle,
            new SyntheticBundle.TextureSpec(Name, 8, 8, SyntheticBundle.SolidRgba32(8, 8, 0xFF, 0x00, 0x00, 0xFF)),
            new SyntheticBundle.TextureSpec(Name, 4, 4, SyntheticBundle.SolidRgba32(4, 4, 0x00, 0xFF, 0x00, 0xFF)));
        var vfs = TestVfs.Create(game.Root, Array.Empty<(string, string)>(), null, (UiBundle, UiHash));
        var index = new GameSearchIndex(vfs.CatalogVersion, new[] { UiBundle },
            new[]
            {
                new FoundAsset(FoundAssetKind.Texture, Name, 0, 0, ids[0], 8, 8, 4, -1),
                new FoundAsset(FoundAssetKind.Texture, Name, 0, 0, ids[1], 4, 4, 4, -1),
            },
            Array.Empty<FoundMaterial>(), Array.Empty<FoundModel>(), Array.Empty<FoundSlot>());
        var vm = Window(game, vfs);
        Assert.Null(await ((IGameSearchHost)vm).AddSingleImageAsync(SingleImageRules.Create(index, 1)));

        // the card's picture is the item's own image, kept apart from the other image of its name
        string thumb = new Remold.Core.Workbench.ThumbnailCache().PathFor(UiBundle, Name, vfs.CatalogVersion,
            Remold.Core.Bundles.BundleReader.TextureRef.ByPathId(ids[1]));
        File.Delete(thumb);
        var card = Assert.Single(Assert.Single((await ImagePart(vm)).MapGroups).Cards);
        var preview = await ((IEditPageShell)vm).LoadMapPreviewAsync(card.Slot);
        Assert.Equal("4×4", preview!.Dimensions);
        using (var shown = Image.Load<Rgba32>(thumb))
            Assert.Equal(((4, 4), new Rgba32(0x00, 0xFF, 0x00, 0xFF)), ((shown.Width, shown.Height), shown[0, 0]));

        string? opened = null;
        vm.LaunchImageEditorForTests = png => { opened = png; return true; };
        vm.ConfirmForTests = (_, _, _, _) => Task.FromResult(true);
        var status = new ImmediateProgress();
        Assert.True((await ((IEditPageShell)vm).OpenPictureAsync(card.Slot, status)).Launched, status.Value);
        using var handed = Image.Load<Rgba32>(opened!);
        Assert.Equal((4, 4), (handed.Width, handed.Height));
        Assert.Equal(new Rgba32(0x00, 0xFF, 0x00, 0xFF), handed[0, 0]);
    }

    [Fact]
    public async Task An_import_of_a_mod_whose_single_image_this_install_cannot_find_says_why_and_writes_nothing()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        new LabSettings { Author = "TestAuthor", LibraryRoot = game.At("library") }.Save();
        var (vfs, index, _) = ImageInstall(game);
        var vm = Window(game, vfs);
        Assert.Null(await ((IGameSearchHost)vm).AddSingleImageAsync(SingleImageRules.Create(index, 0)));
        var card = Assert.Single(Assert.Single((await ImagePart(vm)).MapGroups).Cards);
        string png = game.At("magenta.png");
        using (var image = new Image<Rgba32>(8, 8, new Rgba32(0xFF, 0x00, 0xFF, 0xFF))) image.SaveAsPng(png);
        vm.ConfirmForTests = (_, _, _, _) => Task.FromResult(true);
        vm.PickPictureForTests = () => png;
        await vm.EditPage.BrowseCardCommand.ExecuteAsync(card);
        AuthoredProjectSerializer.Save(vm.EditSession.Snapshot(), ModProject.ManifestPathFor(vm.EditSession.Snapshot().RootDir!));
        string built = GameModelTests.BuildInto(vm, vfs, game.At("built"), game.At("caches"));
        // the mod's image recorded in a game version this install has never been searched in
        string repair = Path.Combine(built, RepairData.FileName);
        var record = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(repair))!;
        record["single_images"]![0]!["images"]![0]!["game_build"] = "older";
        File.WriteAllText(repair, record.ToJsonString());
        string library = game.At("library");
        int before = Directory.GetDirectories(library).Length;

        var importer = Window(game, vfs);
        var notices = new List<(string Title, string Body)>();
        importer.NoticeForTests = (title, body) => notices.Add((title, body));
        Assert.False(await importer.ImportModAsync(built));

        var notice = Assert.Single(notices);
        Assert.Equal(Remold.App.Strings.ImportFailedTitle, notice.Title);
        Assert.Contains(CoreStrings.ImportReasonSingleImageNeedsSearch(Name).TrimEnd('.'), notice.Body,
            StringComparison.Ordinal);
        Assert.Equal(before, Directory.GetDirectories(library).Length);
        Assert.Empty(importer.EditSession.SingleImages());
    }

    [Fact]
    public async Task A_single_image_of_an_earlier_game_version_says_so_on_its_row_until_the_game_is_searched()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        var (vfs, index, _) = ImageInstall(game);
        var older = SingleImageRules.Create(index, 0);
        foreach (var copy in older.Images) copy.GameBuild = "older";
        string dir = game.At(Path.Combine("mods", "Older"));
        var session = new AuthoredEditSession(new AuthoredProject { Info = { Name = "Older" } });
        session.AddSingleImage(older);
        AuthoredProjectSerializer.Save(session.Snapshot(), ModProject.ManifestPathFor(dir));

        var vm = Window(game, vfs);
        Assert.True(await vm.OpenModAsync(dir));
        vm.SelectedStep = WorkflowStep.Edit;
        // the open looks for the item in the background
        for (int i = 0; i < 200 && (vm.EditPage.Nodes.Count != 1 || vm.EditPage.Nodes[0].Problem is null); i++)
            await Task.Delay(25);
        Assert.Equal(CoreStrings.SingleImageNeedsSearch(Name), Assert.Single(vm.EditPage.Nodes).Problem);

        ((IGameSearchHost)vm).HoldSearchIndex(vfs, index);
        // the item is looked for again in the background, and its card stands once it is found
        var part = await ImagePart(vm);
        for (int i = 0; i < 200 && part.MapGroups.Count == 0; i++)
        {
            await Task.Delay(25);
            part = await ImagePart(vm);
        }
        Assert.Null(Assert.Single(vm.EditPage.Nodes).Problem);
        Assert.Equal(Name, Assert.Single(Assert.Single(part.MapGroups).Cards).GameTextureName);
        Assert.Equal("older", Assert.Single(vm.EditSession.SingleImages()).Images[0].GameBuild);
    }

    [Fact]
    public async Task A_single_image_is_ticked_edited_through_its_map_card_and_built_as_any_item_is()
    {
        using var settings = new SettingsSnapshot();
        using var game = new TempGame();
        new LabSettings { Author = "TestAuthor", LibraryRoot = game.At("library") }.Save();
        var (vfs, index, hash) = ImageInstall(game);
        var vm = Window(game, vfs);
        ((IGameSearchHost)vm).HoldSearchIndex(vfs, index);
        vm.GameSearch.Query = "icon";
        vm.GameSearch.SearchesImages = true;
        await vm.GameSearch.SearchCommand.ExecuteAsync(null);

        // one row, one checkbox, the kind word Image; ticking it makes no edit
        var row = Assert.IsType<GameSearchImageRow>(Assert.Single(vm.GameSearch.Rows));
        Assert.Equal((Name, Remold.App.Strings.GameSearchKindImage, Name), (row.Name, row.Kind, row.Matched));
        Assert.True(row.CanTick);
        row.IsInMod = true;
        await Task.Yield();
        var held = Assert.Single(vm.EditSession.SingleImages());
        Assert.Empty(vm.EditSession.Snapshot().EditDefinitions);
        Assert.Empty(vm.EditSession.Snapshot().Always);
        vm.GameSearch.Query = "";
        Assert.Empty(vm.GameSearch.Rows);
        Assert.IsType<GameSearchImageRow>(Assert.Single(vm.GameSearch.ModRows));

        // the part: no mesh, one card, the map card a bare part's first edit starts from
        var part = await ImagePart(vm);
        Assert.False(part.HasMesh);
        Assert.False(part.ShowsMeshPreview);
        Assert.True(part.IsBarePart);
        var group = Assert.Single(part.MapGroups);
        Assert.False(group.IsMaterial);
        var card = Assert.Single(group.Cards);
        Assert.Equal((EditCardRole.FirstEdit, TargetInputKind.Image), (card.Role, card.Slot.Input));
        Assert.Null(card.SharingRefusal);
        // no mesh of the item samples the image, so its card offers no UV guide
        Assert.False(card.ShowsUvGuide);
        Assert.True(card.CanBrowse);
        Assert.True(card.CanOpen);
        Assert.Equal(Name, card.GameTextureName);

        // Browse on the bare card creates the edit, exactly as on any bare part
        string png = game.At("magenta.png");
        using (var image = new Image<Rgba32>(8, 8, new Rgba32(0xFF, 0x00, 0xFF, 0xFF))) image.SaveAsPng(png);
        vm.ConfirmForTests = (_, _, _, _) => Task.FromResult(true);
        vm.PickPictureForTests = () => png;
        await vm.EditPage.BrowseCardCommand.ExecuteAsync(card);
        // the line names the image, on no material
        Assert.Equal(Remold.App.Strings.EditBoundTo("magenta", "Edit 1", "image"), vm.EditPage.Status);
        var edit = Assert.Single(vm.EditSession.Snapshot().EditDefinitions);
        Assert.Equal(EditDefinitionKind.Content, edit.Kind);
        Assert.Equal((held.Id, Name, ""), (edit.Target.Subject, edit.Target.Outfit, edit.Target.RendererSlot));
        Assert.Equal(new[] { edit.Id }, vm.EditSession.Snapshot().Always);
        Assert.Equal(BindingKind.ProjectAsset, Assert.Single(edit.Bindings).Kind);

        // the edit is a row under the part with its own card, and an ordinary edit
        var editRow = Assert.Single((await ImagePart(vm)).Children, node => node.IsEdit);
        Assert.False(editRow.HasMesh);
        Assert.Empty(editRow.Children);
        var editCard = Assert.Single(Assert.Single(editRow.MapGroups).Cards);
        Assert.Equal((EditCardRole.Edited, TargetInputKind.Image), (editCard.Role, editCard.Slot.Input));
        Assert.False(editCard.ShowsUvGuide);
        Assert.True(editCard.CanRevert);
        vm.EditSession.RenameEdit(edit.Id, "Pink");
        string copy = vm.EditSession.DuplicateEdit(edit.Id);
        string keyGroup = vm.EditSession.CreateKeyGroup("F8", copy);
        Assert.Contains(vm.EditSession.Snapshot().KeyGroups, candidate => candidate.Id == keyGroup
            && candidate.States.Any(state => state.ActiveEditIds.Contains(copy)));
        vm.EditSession.DeleteEdit(copy);
        Assert.Equal("Pink", Assert.Single(vm.EditSession.Snapshot().EditDefinitions).Label);

        // it builds the game-wide rebind on the image's own hash
        string dir = vm.EditSession.Snapshot().RootDir!;
        AuthoredProjectSerializer.Save(vm.EditSession.Snapshot(), ModProject.ManifestPathFor(dir));
        var planning = vm.PlanBuild(vm.EditSession.Snapshot(), System.Threading.CancellationToken.None);
        Assert.True(planning.Plan!.CanBuild, string.Join("; ", planning.Plan.Bindings
            .Where(binding => binding.Decision.BlocksBuild).Select(binding => binding.Decision.Reason)
            .Concat(planning.Plan.Conflicts.Select(conflict => conflict.ToString()))));
        string built = GameModelTests.BuildInto(vm, vfs, game.At("built"), game.At("caches"));
        string ini = File.ReadAllText(Path.Combine(built, "mod.ini"));
        Assert.Contains("hash = " + hash, ini, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(built, "*.dds"));

        // and reopens with no index; Revert on its card takes the picture back
        var reopened = Window(game, vfs);
        Assert.True(await reopened.OpenModAsync(dir));
        var back = Assert.Single((await ImagePart(reopened)).Children, node => node.IsEdit);
        reopened.EditPage.RevertCardCommand.Execute(Assert.Single(Assert.Single(back.MapGroups).Cards));
        Assert.Equal(BindingKind.TargetGameValue, Assert.Single(Assert.Single(
            reopened.EditSession.Snapshot().EditDefinitions).Bindings).Kind);
        Assert.False(File.Exists(game.At(Path.Combine("index", "search.bin"))));
    }
}
