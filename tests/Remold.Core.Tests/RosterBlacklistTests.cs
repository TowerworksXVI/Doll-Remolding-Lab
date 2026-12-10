using System;
using System.Collections.Generic;
using System.Linq;
using Remold.App.ViewModels;
using System.IO;
using Remold.Core.Bundles;
using Remold.Core.Project;
using Remold.Core.Search;
using Remold.Core.Model;
using Remold.Core.Tables;
using Remold.Core.Tests.Support;
using Remold.Core.Text;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>
/// The silent blacklist predicate (<c>Bundles/RosterBlacklist</c>) — the child-NPC content policy.
/// Load-bearing: a failure here means an enforcement point was removed, and that removal is the bug.
/// The resolution surfaces have their own tests (<see cref="SubjectScopeTests"/>: a blacklisted stem
/// builds an EMPTY scope).
/// </summary>
public class RosterBlacklistTests
{
    [Theory]
    [InlineData("c_Helena_body_lod0", true)]
    [InlineData("C_HELENA_BODY", true)]      // case-insensitive
    [InlineData("Helena", true)]
    [InlineData("Melanie", true)]
    [InlineData("c_Melanie_dress_lod0", true)]
    [InlineData("c_Helen_body", false)]      // a different character, not a prefix of this one
    [InlineData("c_Wren_body", false)]
    public void IsBlacklisted_DropsTheBlockedNameSilently(string name, bool expected) =>
        Assert.Equal(expected, RosterBlacklist.IsBlacklisted(name));

    [Fact]
    public void Phase_one_rows_drop_a_blacklisted_db_character_before_game_files_load()
    {
        using var game = new TempGame();
        game.WriteTable("GunCharacterData", TempGame.TableBytes(new[]
        {
            TempGame.GunCharRow(1, "Helena", "HelenaNPC", 100, 0),
            TempGame.GunCharRow(2, "Vesna", "VesnaSSR", 200, 0),
        }));
        game.WriteTable("ModelConfigData", TempGame.TableBytes(new[]
        {
            TempGame.ModelConfigRow(100, "HelenaNPC01"),
            TempGame.ModelConfigRow(200, "VesnaSSR01"),
        }));
        game.WriteTable("BattleSummonedData", TempGame.TableBytes(Array.Empty<byte[]>()));

        // This is the exact Phase-1 source the CharacterVm rows are built from. No GameVfs is created:
        // the later game-file/index load can fail without ever having exposed the blocked row.
        var roster = MainWindowViewModel.PhaseOnePlayableRoster(GameDatabase.FromGameDir(game.Root), null);
        var rows = roster.Select(character => new CharacterVm(character, (_, _) => { }, (_, _) => { }))
            .ToList();
        for (int i = 0; i < roster.Count; i++)
            rows[i].Populate(roster[i].Outfits.Select(outfit =>
                (outfit, (System.Collections.Generic.IEnumerable<string>)Array.Empty<string>())),
                lightUp: false);

        Assert.Contains(rows, row => row.Name == "Vesna");
        Assert.DoesNotContain(rows, row => RosterBlacklist.IsBlacklisted(row.Name)
            || row.Outfits.Any(outfit => RosterBlacklist.IsBlacklisted(outfit.Stem)));
    }

    [Fact]
    public void Phase_one_enemy_rows_drop_blacklisted_stems_and_names_before_game_files_load()
    {
        var stems = new Dictionary<long, string>
        {
            [1] = "HelenaNpc",
            [2] = "MaskedChild",
            [3] = "FB_Commander",
        };
        var rows = new (long, long, string?)[]
        {
            (1, 1, "Alias"),
            (2, 2, "Melanie"),
            (3, 3, "Commander"),
        };

        var roster = GameDatabase.BuildEnemyRoster(rows, stems);

        var allowed = Assert.Single(roster);
        Assert.Equal("FB_Commander", allowed.Name);
        Assert.Equal("Commander", allowed.DisplayName);
    }

    [Fact]
    public void Phase_one_weapon_rows_drop_blacklisted_group_keys_and_labels_before_game_files_load()
    {
        var weapons = new[]
        {
            new WeaponRoster.WeaponEntry(1, 2, "Player/HelenaSSR01/HelenaSSR01_WL", 5, "Blocked key"),
            new WeaponRoster.WeaponEntry(2, 2, "Player/MaskedSSR01/MaskedSSR01_WL", 5, "Blocked label"),
            new WeaponRoster.WeaponEntry(3, 2, "Player/VesnaSSR01/VesnaSSR01_WL", 5, "Allowed"),
        };
        var playable = new[]
        {
            Character("Masked", "Melanie"),
            Character("Vesna", "Mirel"),
        };

        var roster = WeaponRoster.BuildWeaponsByCharacter(weapons, playable);

        var allowed = Assert.Single(roster);
        Assert.Equal("Vesna_Weapons", allowed.Name);
        Assert.Equal("Mirel", allowed.DisplayName);
    }

    [Fact]
    public void Phase_one_enemy_dedup_keeps_blacklisted_playable_stems_in_exclusions()
    {
        using var game = new TempGame();
        game.WriteTable("GunCharacterData", TempGame.TableBytes(new[]
        {
            TempGame.GunCharRow(1, "Helena", "HelenaNPC", 100, 0),
        }));
        game.WriteTable("ModelConfigData", TempGame.TableBytes(new[]
        {
            TempGame.ModelConfigRow(100, "HelenaNPC01"),
        }));
        game.WriteTable("BattleSummonedData", TempGame.TableBytes(Array.Empty<byte[]>()));

        var visible = MainWindowViewModel.PhaseOnePlayableRoster(
            GameDatabase.FromGameDir(game.Root), null, out var enemyExclusions);

        Assert.DoesNotContain(visible, character => character.Name == "Helena");
        Assert.Contains("HelenaNPC01", enemyExclusions);
    }

    [Fact]
    public void Filtered_phase_one_rosters_add_no_blacklisted_friendly_lookup()
    {
        var enemies = GameDatabase.BuildEnemyRoster(
            new[] { (1L, 1L, (string?)"Helena") },
            new Dictionary<long, string> { [1] = "MaskedChild" });
        var weapons = WeaponRoster.BuildWeaponsByCharacter(
            new[] { new WeaponRoster.WeaponEntry(1, 2, "Player/HelenaSSR01/HelenaSSR01_WL", 5, "Blocked") },
            Array.Empty<Character>());

        var friendly = FriendlyNames.FromRoster(enemies.Concat(weapons).ToList());

        Assert.Equal("MaskedChild", friendly.Character("MaskedChild"));
    }

    private static Character Character(string name, string display) =>
        new(CharId: 1, Name: name, Family: "", GunId: 0, DormModelConfigId: 0,
            Outfits: new List<Outfit>())
        { DisplayName = display };
}

/// <summary>The blacklist under another UI language. These change the process's UI language, so they run with
/// the other tests that do.</summary>
[Collection("UiCulture")]
public class RosterBlacklistLanguageTests
{
    /// <summary>The blacklist reads the weapon group's key, the internal name, which a bracketed or translated
    /// display name never changes.</summary>
    [Fact]
    public void A_blacklisted_weapon_group_stays_out_under_the_pseudolocale()
    {
        try
        {
            Catalog.Apply(Catalog.Pseudo);
            var weapons = new[]
            {
                new WeaponRoster.WeaponEntry(1, 2, "Player/HelenaSSR01/HelenaSSR01_WL", 5, "Blocked key"),
                new WeaponRoster.WeaponEntry(2, 2, "Player/VesnaSSR01/VesnaSSR01_WL", 5, "Allowed"),
            };
            var playable = new[]
            {
                new Character(CharId: 1, Name: "Helena", Family: "", GunId: 0, DormModelConfigId: 0,
                    Outfits: new List<Outfit>()) { DisplayName = "[X]" },
                new Character(CharId: 2, Name: "Vesna", Family: "", GunId: 0, DormModelConfigId: 0,
                    Outfits: new List<Outfit>()) { DisplayName = "[Mirel]" },
            };

            var allowed = Assert.Single(WeaponRoster.BuildWeaponsByCharacter(weapons, playable));

            Assert.Equal("Vesna_Weapons", allowed.Name);
            Assert.Equal("[Mirel]", allowed.DisplayName);
        }
        finally { Catalog.Apply(Catalog.English); }
    }
}

/// <summary>The game search index applies the policy while it is assembled: what it stores never holds a
/// blocked name, nor anything only blocked models, renderers or materials use, and nothing else is dropped.</summary>
public class SingleImageBlacklistTests
{
    private static SingleImageItem Record(string name) => new()
    {
        Id = "i", Name = name, Width = 4, Height = 4, Format = 4,
        Images = new List<GameAssetRef> { new() { GameBuild = "100", LogicalBundle = "ui.bundle", PathId = 5, Name = name } },
    };

    [Fact]
    public void A_single_image_whose_name_the_roster_test_covers_is_never_found()
    {
        var found = SingleImageRules.Find(Record("Icon_Helena_A"), "100", null);

        Assert.Null(found.Current);
        Assert.Equal(CoreStrings.SingleImageNotFound("Icon_Helena_A"), found.Problem);
        Assert.NotNull(SingleImageRules.Find(Record("Icon_Plain_A"), "100", null).Current);
    }

    [Fact]
    public void A_build_of_a_single_image_whose_name_the_build_list_covers_refuses_as_any_blocked_asset()
    {
        string root = Path.Combine(Path.GetTempPath(), "drl-blocked-image-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var record = Record("Icon_Helena_A");
            var session = new AuthoredEditSession(new AuthoredProject
            {
                RootDir = root, TransportRoot = Path.Combine(root, "round-trips"),
                Info = new ProjectInfo { Name = "Blocked", Version = "1.0" },
            });
            var held = session.AddSingleImage(record);
            var env = new Remold.Core.Migoto.BuildEnv((_, _) => null, _ => null, _ => null, "100", "0.0.0-test",
                SingleImageOf: (subject, outfit) => session.SingleImageOf(subject, outfit));
            var part = new TargetPart { Subject = held.Id, Outfit = held.Name, RendererSlot = "" };
            var resolver = new LegacyProjectResolver(env);
            session.EnsurePartSlots(part, resolver.ResolvePart);
            string edit = session.CreateEdit(part);
            string png = Path.Combine(root, "paint.png");
            using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(4, 4))
                SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, png);
            var ingress = ProjectAssetIngress.Begin(session.Snapshot(), edit, session.Snapshot().TargetSlots.Single().Id, png);
            session.PublishAssetForBinding(ingress, ProjectAssetKind.Picture, "paint", ProjectAssetIngress.Png);
            var project = session.Snapshot();
            var plan = AuthoredBuildPlanner.Plan(project, new ProductionAuthoredBuildBackend(resolver.ResolvePart));

            var refusal = Assert.Throws<Remold.Core.Migoto.BlockedAssetException>(() => Remold.Core.Migoto.ModBuilder.Build(
                Remold.Core.Migoto.AuthoredBuildExecution.Create(project, plan), env, Path.Combine(root, "out"), zip: false));
            Assert.Equal(CoreStrings.BuildAssetNotSupported("Icon_Helena_A"), refusal.Message);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

public class GameSearchIndexBlacklistTests
{
    private static Search.GameSearchIndex Build(SearchInstall install)
    {
        var build = Search.GameSearchIndexBuilder.Build(install.BundleDir, install.Vfs(), parallelism: 1);
        Assert.True(build.Complete, string.Join("; ", build.Problems));
        return build.Index!;
    }

    private static string[] Names(Search.GameSearchIndex index) =>
        index.Assets.Select(a => a.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    [Fact]
    public void Rule_one_an_object_material_model_or_renderer_with_a_blocked_name_is_not_stored()
    {
        using var install = new SearchInstall();
        install.Add("mixed.bundle", new SearchBundle("mixed.bundle", "CAB-mixed")
            .Texture(1, "c_Helena_dress_d").Mesh(3, "c_Melanie_hat")
            .Sprite(5, "Helena_icon", (0, 1)).Material(7, "Helena_mat", (0, 1)));
        install.Add("model.bundle", new SearchBundle("model.bundle", "CAB-model")
            .GameObject(1, "Helena_dorm").Transform(2, 1)
            .GameObject(3, "part").Transform(4, 3, 2).Skinned(5, 3, (0, 9))
            .Mesh(9, "plain_part")
            .Contain("Helena_dorm", 1));
        install.Add("room.bundle", new SearchBundle("room.bundle", "CAB-room")
            .GameObject(1, "reading_room").Transform(2, 1)
            .GameObject(3, "c_Helena_book").Transform(4, 3, 2).Plain(5, 6, 3, (0, 9))
            .GameObject(7, "shelf").Transform(8, 7, 2).Plain(10, 11, 7, (0, 12))
            .Mesh(9, "book_mesh").Mesh(12, "shelf_mesh")
            .Contain("reading_room", 1));

        var index = Build(install);

        Assert.Equal(new[] { "shelf_mesh" }, Names(index));
        Assert.Empty(index.Materials);
        Assert.Equal("reading_room", index.Models.Single().Name);
        Assert.Equal("shelf", index.Slots.Single().Name);
    }

    [Fact]
    public void Rule_two_an_object_used_only_by_blocked_models_renderers_or_materials_is_not_stored()
    {
        using var install = new SearchInstall();
        install.Add("blocked.bundle", new SearchBundle("blocked.bundle", "CAB-blocked")
            .GameObject(1, "Melanie_npc").Transform(2, 1)
            .GameObject(3, "body").Transform(4, 3, 2).Skinned(5, 3, (0, 10), (0, 20))
            .Mesh(10, "npc_body").Material(20, "npc_body_mat", (0, 21)).Texture(21, "npc_body_d")
            .Material(22, "c_Helena_skin", (0, 23)).Texture(23, "skin_only_d")
            .Material(24, "c_Helena_shared", (0, 25)).Material(26, "open_shared", (0, 25)).Texture(25, "shared_d")
            .Contain("Melanie_npc", 1));

        var index = Build(install);

        Assert.Equal(new[] { "shared_d" }, Names(index));
        Assert.Equal(new[] { "open_shared" }, index.Materials.Select(m => m.Name).ToArray());
    }

    [Fact]
    public void Rule_two_a_sprite_cut_from_a_blocked_sheet_is_not_stored()
    {
        using var install = new SearchInstall();
        install.Add("ui.bundle", new SearchBundle("ui.bundle", "CAB-ui")
            .Texture(1, "Helena_sheet").Sprite(2, "plain_icon", (0, 1)).Texture(3, "other_sheet"));

        var index = Build(install);

        Assert.Equal(new[] { "other_sheet" }, Names(index));
    }

    [Fact]
    public void Rule_three_a_bundle_holding_a_match_keeps_everything_else_and_so_does_a_shared_object()
    {
        using var install = new SearchInstall();
        install.Add("mixed.bundle", new SearchBundle("mixed.bundle", "CAB-mixed")
            .Texture(1, "c_Helena_dress_d").Texture(2, "street_sign_d")
            .Mesh(3, "c_Melanie_hat").Mesh(4, "street_lamp")
            .Sprite(6, "sign_icon", (0, 2)).Material(8, "sign_mat", (0, 2)));
        install.Add("shared.bundle", new SearchBundle("shared.bundle", "CAB-shared").Mesh(1, "crate")
            .Material(2, "crate_mat", (0, 3)).Texture(3, "crate_d"));
        foreach (var (logical, root) in new[] { ("a.bundle", "Helena_room"), ("b.bundle", "warehouse") })
        {
            var b = new SearchBundle(logical, "CAB-" + root);
            int s = b.External("CAB-shared");
            install.Add(logical, b.GameObject(1, root).Transform(2, 1)
                .GameObject(3, "crate_node").Transform(4, 3, 2).Plain(5, 6, 3, (s, 1), (s, 2))
                .Contain(root, 1));
        }

        var index = Build(install);

        Assert.Equal(new[] { "crate", "crate_d", "sign_icon", "street_lamp", "street_sign_d" }, Names(index));
        Assert.Equal(new[] { "crate_mat", "sign_mat" }, index.Materials.Select(m => m.Name).OrderBy(n => n));
        Assert.Equal("warehouse", index.Models.Single().Name);
    }

    [Fact]
    public void The_stored_index_holds_no_blocked_name_and_a_search_for_one_finds_nothing()
    {
        using var install = new SearchInstall();
        install.Add("mixed.bundle", new SearchBundle("mixed.bundle", "CAB-mixed")
            .Texture(1, "c_Helena_dress_d").Texture(2, "plain_d").Sprite(3, "Melanie_cut", (0, 2))
            .GameObject(10, "Helena_room").Transform(11, 10)
            .GameObject(12, "c_Melanie_part").Transform(13, 12, 11).Skinned(14, 12, (0, 20), (0, 30))
            .Mesh(20, "room_mesh").Material(30, "Helena_mat", (0, 1))
            .Contain("Helena_room", 10));
        var index = Build(install);
        string path = System.IO.Path.Combine(install.Root, "stored.bin");
        string identity = Search.GameSearchIndexStore.ManifestIdentity(install.BundleDir);

        Search.GameSearchIndexStore.Save(path, index, identity);
        var stored = Search.GameSearchIndexStore.TryLoad(path, "test", identity)!;

        var everyName = stored.Assets.Select(a => a.Name).Concat(stored.Materials.Select(m => m.Name))
            .Concat(stored.Models.Select(m => m.Name)).Concat(stored.Slots.Select(s => s.Name));
        Assert.DoesNotContain(everyName, RosterBlacklist.IsBlacklisted);
        Assert.Equal(new[] { "plain_d" }, Names(stored));
        var reach = Search.RosterReach<object>.Build(stored, install.Vfs().Catalog, Array.Empty<(Outfit, object)>());
        Assert.Empty(Search.GameSearchQuery.Run(reach, "Helena", Search.SearchMode.Images));
        Assert.Empty(Search.GameSearchQuery.Run(reach, "Melanie", Search.SearchMode.Meshes));
    }
}

/// <summary>The same policy on what an item from the game search holds once it is read: a scene or a game
/// model whose own name is clean can still draw a blocked mesh, or draw with a blocked material or image.
/// None of those reaches the item's parts.</summary>
public class SearchItemReadBlacklistTests
{
    private static readonly float[] Quad = { 0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0 };
    private static readonly int[] QuadTris = { 0, 1, 2, 1, 3, 2 };
    private static readonly float[] Tri = { 0, 0, 0, 2, 0, 0, 0, 2, 0 };
    private static readonly int[] TriTris = { 0, 1, 2 };

    [Fact]
    public void A_scene_s_read_holds_no_part_material_or_image_of_a_blocked_name()
    {
        using var game = new TempGame();
        string abw = Path.Combine(game.Root, "AssetBundles_Windows");
        Directory.CreateDirectory(abw);
        const string sceneHash = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1", stoneHash = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3",
            clothHash = "d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4";
        // a clean material binding a blocked image, and a blocked material binding a clean image
        SyntheticBundle.BuildOneMaterial(Path.Combine(abw, stoneHash + ".bundle"), "stone.bundle",
            materialName: "M_stone", materialPathId: 21, texEnvs: new[] { ("_BaseMap", 0, 2L) },
            externalCabs: Array.Empty<string>(),
            localTexture: new SyntheticBundle.TextureSpec("c_Helena_body_d", 4, 4,
                SyntheticBundle.SolidRgba32(4, 4, 0x70, 0x70, 0x70, 0xFF)), cabName: "CAB-stone");
        SyntheticBundle.BuildOneMaterial(Path.Combine(abw, clothHash + ".bundle"), "cloth.bundle",
            materialName: "M_Melanie_dress", materialPathId: 22, texEnvs: new[] { ("_BaseMap", 0, 2L) },
            externalCabs: Array.Empty<string>(),
            localTexture: new SyntheticBundle.TextureSpec("plain_d", 4, 4,
                SyntheticBundle.SolidRgba32(4, 4, 0x30, 0x30, 0x30, 0xFF)), cabName: "CAB-cloth");
        var scene = new SceneBundle("scene.bundle", "Plaza");
        int stone = scene.External("CAB-stone"), cloth = scene.External("CAB-cloth");
        long rock = scene.Mesh("rock", Quad, QuadTris);
        long blocked = scene.Mesh("c_Helena_body_lod0", Tri, TriTris);
        long post = scene.Mesh("post", Tri, new[] { 0, 2, 1 });
        scene.Plain("Rock", (0, rock), (stone, 21))
            .Plain("Figure", (0, blocked), (stone, 21))
            .Plain("Post", (0, post), (cloth, 22));
        scene.Write(Path.Combine(abw, sceneHash + ".bundle"));
        var vfs = TestVfs.Create(game.Root, Array.Empty<(string, string)>(), null,
            ("scene.bundle", sceneHash), ("stone.bundle", stoneHash), ("cloth.bundle", clothHash));
        var record = new SceneItem
        {
            Id = "s1", Name = "Plaza", GameBuild = vfs.CatalogVersion, Bundle = "scene.bundle",
            Bundles = new List<string> { "cloth.bundle", "stone.bundle" },
        };

        var model = Remold.Core.Workbench.SubjectModelBuilder.Build(vfs.Catalog,
            logical => vfs.TryDeobfuscateLogical(logical), SceneRules.OutfitOf(record), record.Id);

        // the blocked mesh is no part; the others stand
        Assert.Equal(new[] { "post", "rock" }, model.Parts.Select(part => part.SlotName));
        // the clean material keeps its place and its name, without the blocked image
        var rockMaterial = Assert.Single(model.Parts.Single(part => part.SlotName == "rock").Materials);
        Assert.Equal("M_stone", rockMaterial.Name);
        Assert.Empty(rockMaterial.Maps);
        // the blocked material is an empty position
        Assert.True(Assert.Single(model.Parts.Single(part => part.SlotName == "post").Materials).IsPlaceholder);
        // and no name the read hands on is a blocked one
        Assert.DoesNotContain(model.Parts.SelectMany(part => new[] { part.SlotName, part.Token }
                .Concat(part.Materials.Select(material => material.Name))
                .Concat(part.Materials.SelectMany(material => material.Maps.Select(map => map.TextureName)))),
            RosterBlacklist.IsBlacklisted);
    }

    [Fact]
    public void A_game_model_s_read_holds_no_part_whose_renderer_or_mesh_has_a_blocked_name()
    {
        using var game = new TempGame();
        string abw = Path.Combine(game.Root, "AssetBundles_Windows");
        Directory.CreateDirectory(abw);
        const string propHash = "11111111111111111111111111111111", meshHash = "22222222222222222222222222222222";
        // a mesh of a blocked name in a bundle of its own, drawn by a renderer of a clean name
        long mesh = SyntheticBundle.BuildOneMesh(Path.Combine(abw, meshHash + ".bundle"), "c_Melanie_dress_lod0",
            Quad, QuadTris, bundleName: "mesh.bundle");
        WorkbenchPrefab.Build(Path.Combine(abw, propHash + ".bundle"), bundleName: "prop.bundle", rootName: "Stall",
            slots: new[]
            {
                new WorkbenchPrefab.SlotSpec("Stall_lod0", new[] { (0, 0L) }, Mesh: (0, 902L), Renderer: SlotRenderer.Static),
                new WorkbenchPrefab.SlotSpec("Stall_cover", new[] { (0, 0L) }, Mesh: (1, mesh), Renderer: SlotRenderer.Static),
                new WorkbenchPrefab.SlotSpec("c_Helena_hat", new[] { (0, 0L) }, Mesh: (0, 903L), Renderer: SlotRenderer.Static),
            },
            recipe: null, externalCabs: new[] { "CAB-gf2synthetic" });
        var vfs = TestVfs.Create(game.Root, Array.Empty<(string, string)>(), null,
            ("prop.bundle", propHash), ("mesh.bundle", meshHash));
        long root = new BundleReader().ListAssets(vfs.TryDeobfuscateLogical("prop.bundle")!, 1)
            .Single(entry => entry.Name == "Stall").PathId;
        var record = new GameModelItem
        {
            Id = "m1", Name = "Stall",
            Root = new GameAssetRef { GameBuild = vfs.CatalogVersion, LogicalBundle = "prop.bundle", PathId = root, Name = "Stall" },
            Bundles = new List<string> { "mesh.bundle" },
        };

        var model = Remold.Core.Workbench.SubjectModelBuilder.Build(vfs.Catalog,
            logical => vfs.TryDeobfuscateLogical(logical), GameModelRules.OutfitOf(record), record.Id);

        // the renderer named for a blocked character and the renderer drawing a blocked mesh are no parts
        Assert.Equal(new[] { "Stall_lod0" }, model.Parts.Select(part => part.SlotName));
    }
}
