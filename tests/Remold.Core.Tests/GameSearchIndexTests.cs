using System;
using System.IO;
using System.Linq;
using Remold.Core.Model;
using Remold.Core.Search;
using Remold.Core.Tests.Support;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>
/// The game-wide search index: one walk of every logical bundle of a hand-built install, what it records
/// about each mesh, texture and sprite, what uses each one, that an incomplete walk builds nothing, and the
/// items a search over it answers with. The content-policy rules live with the other policy tests in
/// <see cref="RosterBlacklistTests"/>.
/// </summary>
public class GameSearchIndexTests
{
    private static GameSearchIndex Build(SearchInstall install)
    {
        var build = GameSearchIndexBuilder.Build(install.BundleDir, install.Vfs(), parallelism: 2);
        Assert.True(build.Complete, string.Join("; ", build.Problems));
        return build.Index!;
    }

    private static RosterReach<object> NoRoster(GameSearchIndex index, SearchInstall install) =>
        RosterReach<object>.Build(index, install.Vfs().Catalog, Array.Empty<(Outfit, object)>());

    [Fact]
    public void Same_named_objects_keep_their_own_identity_by_bundle_and_path_id()
    {
        using var install = new SearchInstall();
        install.Add("a.bundle", new SearchBundle("a.bundle", "CAB-a")
            .Texture(10, "shared_d", 64, 64).Texture(11, "shared_d", 32, 32));
        install.Add("b.bundle", new SearchBundle("b.bundle", "CAB-b").Texture(10, "shared_d", 64, 64));

        var index = Build(install);

        var hits = index.MatchingAssets("SHARED", SearchMode.Images);
        int a10 = index.AssetAt("a.bundle", 10), a11 = index.AssetAt("a.bundle", 11), b10 = index.AssetAt("b.bundle", 10);
        Assert.Equal(new[] { a10, a11, b10 }.OrderBy(i => i), hits.OrderBy(i => i));
        Assert.Equal((64, 64), (index.Assets[a10].Width, index.Assets[a10].Height));
        Assert.Equal((32, 32), (index.Assets[a11].Width, index.Assets[a11].Height));
        Assert.Equal(-1, index.AssetAt("a.bundle", 12));
        Assert.Empty(index.MatchingAssets("shared", SearchMode.Meshes));
        Assert.Empty(index.MatchingAssets("  ", SearchMode.Images));
    }

    [Fact]
    public void A_query_of_several_words_finds_the_names_that_hold_every_word_in_any_order()
    {
        using var install = new SearchInstall();
        install.Add("a.bundle", new SearchBundle("a.bundle", "CAB-a")
            .Texture(10, "01_garden_xyz_pool", 64, 64)
            .Texture(11, "02_garden_xyz_gate", 64, 64)
            .Texture(12, "pool_tiles", 64, 64));

        var index = Build(install);
        int both = index.AssetAt("a.bundle", 10), garden = index.AssetAt("a.bundle", 11);

        // every word has to be in the one name, wherever it sits and whatever the case
        Assert.Equal(new[] { both }, index.MatchingAssets("pool garden", SearchMode.Images));
        Assert.Equal(new[] { both }, index.MatchingAssets("  GARDEN " + (char)9 + " pool  ", SearchMode.Images));
        Assert.Equal(new[] { both, garden }, index.MatchingAssets("garden", SearchMode.Images));
        // a word no name holds finds nothing, however many of the others match
        Assert.Empty(index.MatchingAssets("pool garden lamp", SearchMode.Images));
        // a word is a piece of a name, not a whole token of it
        Assert.Equal(new[] { both }, index.MatchingAssets("gard poo xyz", SearchMode.Images));
    }

    [Fact]
    public void A_sprite_resolves_to_the_sheet_it_is_cut_from_across_bundles()
    {
        using var install = new SearchInstall();
        var ui = new SearchBundle("ui.bundle", "CAB-ui");
        int atlas = ui.External("CAB-atlas");
        install.Add("ui.bundle", ui.Sprite(5, "icon_star", (atlas, 40)));
        install.Add("atlas.bundle", new SearchBundle("atlas.bundle", "CAB-atlas").Texture(40, "icons_sheet", 256, 256));

        var index = Build(install);

        int sprite = index.MatchingAssets("icon_star", SearchMode.Images).Single();
        Assert.Equal(FoundAssetKind.Sprite, index.Assets[sprite].Kind);
        Assert.Equal(index.AssetAt("atlas.bundle", 40), index.Assets[sprite].Sheet);
        Assert.Equal(1, index.SpritesOnSheet(index.AssetAt("atlas.bundle", 40)));
    }

    [Fact]
    public void A_texture_and_mesh_reach_the_prefab_whose_renderer_uses_them()
    {
        using var install = new SearchInstall();
        var prefab = new SearchBundle("model.bundle", "CAB-model");
        int mats = prefab.External("CAB-mats");
        install.Add("model.bundle", prefab
            .GameObject(1, "prop_lamp").Transform(2, 1)
            .GameObject(3, "lamp_body").Transform(4, 3, 2)
            .Plain(5, 6, 3, (0, 20), (mats, 30))
            .Mesh(20, "lamp_body_mesh", vertices: 120)
            .Contain("Assets/prop_lamp.prefab", 1));
        install.Add("mats.bundle", new SearchBundle("mats.bundle", "CAB-mats").Material(30, "lamp_mat", (0, 31))
            .Texture(31, "lamp_d"));

        var index = Build(install);

        int texture = index.MatchingAssets("lamp_d", SearchMode.Images).Single();
        int model = index.ModelsUsing(texture).Single();
        Assert.Equal("prop_lamp", index.Models[model].Name);
        Assert.Equal(FoundModelKind.Prefab, index.Models[model].Kind);
        int mesh = index.MatchingAssets("lamp_body", SearchMode.Meshes).Single();
        Assert.Equal(model, index.ModelsUsing(mesh).Single());
        var slot = index.Slots[index.SlotsDrawing(mesh).Single()];
        Assert.Equal("lamp_body", slot.Name);
        Assert.False(slot.Skinned);
        Assert.Equal(120, index.Assets[mesh].VertexCount);
    }

    [Fact]
    public void A_recipe_mesh_resolves_through_the_catalog_and_wins_over_the_serialized_one()
    {
        using var install = new SearchInstall();
        install.Add("char.bundle", new SearchBundle("char.bundle", "CAB-char")
            .GameObject(1, "DollX", 2).Recipe(2, 1, ("DollX/c_DollX_slg_body_lod0", "Assets/Mesh/c_DollX_slg_body_lod0.asset"))
            .GameObject(3, "c_DollX_slg_body_lod0")
            .Skinned(4, 3, (0, 9))
            .Mesh(9, "placeholder_body")
            .Contain("Assets/DollX.prefab", 1));
        install.Add("mesh.bundle", new SearchBundle("mesh.bundle", "CAB-mesh")
            .Mesh(50, "c_DollX_slg_body_lod0", skinned: true)
            .Contain("c_DollX_slg_body_lod0", 50));
        install.Address("Assets/Mesh/c_DollX_slg_body_lod0.asset", "mesh.bundle");

        var index = Build(install);

        int body = index.AssetAt("mesh.bundle", 50);
        Assert.True(index.Assets[body].IsSkinnedMesh);
        Assert.Equal("DollX", index.Models[index.ModelsUsing(body).Single()].Name);
        Assert.Empty(index.ModelsUsing(index.AssetAt("char.bundle", 9)));
    }

    [Fact]
    public void Renderers_of_a_bundle_with_several_roots_go_to_the_root_above_them()
    {
        using var install = new SearchInstall();
        install.Add("pair.bundle", new SearchBundle("pair.bundle", "CAB-pair")
            .GameObject(1, "first_root").Transform(2, 1)
            .GameObject(3, "first_part").Transform(4, 3, 2).Skinned(5, 3, (0, 30))
            .GameObject(11, "second_root").Transform(12, 11)
            .GameObject(13, "second_part").Transform(14, 13, 12).Skinned(15, 13, (0, 31))
            .Mesh(30, "part_a").Mesh(31, "part_b")
            .Contain("first", 1).Contain("second", 11));

        var index = Build(install);

        Assert.Equal("first_root", index.Models[index.ModelsUsing(index.AssetAt("pair.bundle", 30)).Single()].Name);
        Assert.Equal("second_root", index.Models[index.ModelsUsing(index.AssetAt("pair.bundle", 31)).Single()].Name);
    }

    [Fact]
    public void A_renderer_under_a_root_filed_inside_another_belongs_to_both_roots()
    {
        using var install = new SearchInstall();
        install.Add("nest.bundle", new SearchBundle("nest.bundle", "CAB-nest")
            .GameObject(1, "outer_root").Transform(2, 1)
            .GameObject(3, "inner_root").Transform(4, 3, 2)
            .GameObject(5, "inner_part").Transform(6, 5, 4).Skinned(7, 5, (0, 30))
            .GameObject(8, "outer_part").Transform(9, 8, 2).Skinned(10, 8, (0, 31))
            .Mesh(30, "deep_mesh").Mesh(31, "shallow_mesh")
            .Contain("outer", 1).Contain("inner", 3));

        var index = Build(install);

        Assert.Equal(new[] { "inner_root", "outer_root" },
            index.ModelsUsing(index.AssetAt("nest.bundle", 30)).Select(m => index.Models[m].Name).OrderBy(n => n));
        Assert.Equal("outer_root", index.Models[index.ModelsUsing(index.AssetAt("nest.bundle", 31)).Single()].Name);
    }

    [Fact]
    public void A_renderer_under_no_filed_root_goes_to_the_top_of_its_chain_which_is_no_game_model()
    {
        using var install = new SearchInstall();
        install.Add("pair.bundle", new SearchBundle("pair.bundle", "CAB-pair")
            .GameObject(1, "filed_a").Transform(2, 1)
            .GameObject(3, "filed_b").Transform(4, 3)
            .GameObject(5, "stray_top").Transform(6, 5)
            .GameObject(7, "stray_part").Transform(8, 7, 6).Skinned(9, 7, (0, 30))
            .Mesh(30, "stray_mesh")
            .Contain("a", 1).Contain("b", 3));

        var index = Build(install);

        int model = index.ModelsUsing(index.AssetAt("pair.bundle", 30)).Single();
        Assert.Equal(("stray_top", FoundModelKind.Unfiled), (index.Models[model].Name, index.Models[model].Kind));
        Assert.False(GameModelRules.IsGameModel(NoRoster(index, install), model));
    }

    [Fact]
    public void A_bundle_that_cannot_be_read_builds_nothing()
    {
        using var install = new SearchInstall();
        install.Add("good.bundle", new SearchBundle("good.bundle", "CAB-good").Texture(1, "fine_d"));
        var broken = install.Add("broken.bundle", new SearchBundle("broken.bundle", "CAB-broken").Texture(1, "lost_d"));
        var bytes = File.ReadAllBytes(broken);
        Array.Clear(bytes, 40, bytes.Length - 40);
        File.WriteAllBytes(broken, bytes);

        var build = GameSearchIndexBuilder.Build(install.BundleDir, install.Vfs(), parallelism: 1);

        Assert.False(build.Complete);
        Assert.Null(build.Index);
        Assert.NotEmpty(build.Problems);
    }

    [Fact]
    public void A_walk_that_reads_fewer_bundles_than_the_manifest_addresses_builds_nothing()
    {
        using var install = new SearchInstall();
        install.Add("one.bundle", new SearchBundle("one.bundle", "CAB-one").Texture(1, "only_d"));

        var build = GameSearchIndexBuilder.Build(install.BundleDir, install.Vfs(extraManifestEntries: 1), parallelism: 1);

        Assert.False(build.Complete);
        Assert.Null(build.Index);
    }

    [Fact]
    public void A_cancelled_walk_throws_and_builds_nothing()
    {
        using var install = new SearchInstall();
        install.Add("one.bundle", new SearchBundle("one.bundle", "CAB-one").Texture(1, "only_d"));
        using var cts = new System.Threading.CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            GameSearchIndexBuilder.Build(install.BundleDir, install.Vfs(), cancel: cts.Token));
    }

    [Fact]
    public void The_stored_index_reads_back_whole_and_only_for_its_own_install()
    {
        using var install = new SearchInstall();
        install.Add("ui.bundle", new SearchBundle("ui.bundle", "CAB-ui").Texture(3, "sheet_a").Sprite(4, "cut_a", (0, 3)));
        install.Add("model.bundle", new SearchBundle("model.bundle", "CAB-model")
            .GameObject(1, "crate").Transform(2, 1).Skinned(3, 1, (0, 9)).Mesh(9, "crate_mesh", skinned: true)
            .Contain("crate", 1));
        var index = Build(install);
        string path = Path.Combine(install.Root, "search_test.bin");
        string identity = GameSearchIndexStore.ManifestIdentity(install.BundleDir);

        GameSearchIndexStore.Save(path, index, identity);
        var back = GameSearchIndexStore.TryLoad(path, "test", identity);

        Assert.NotNull(back);
        Assert.Equal(index.Assets, back!.Assets);
        Assert.Equal(index.Bundles, back.Bundles);
        Assert.Equal(index.Models, back.Models);
        Assert.Equal(index.Slots.Select(s => (s.Model, s.Name, s.Skinned, s.Mesh)),
            back.Slots.Select(s => (s.Model, s.Name, s.Skinned, s.Mesh)));
        Assert.Null(GameSearchIndexStore.TryLoad(path, "other", identity));
        Assert.Null(GameSearchIndexStore.TryLoad(path, "test", identity + "x"));
        File.WriteAllBytes(path, File.ReadAllBytes(path)[..^8]);
        Assert.Null(GameSearchIndexStore.TryLoad(path, "test", identity));
    }

    [Fact]
    public void A_roster_item_reaches_what_its_own_renderers_draw_and_nothing_beside_them()
    {
        using var install = new SearchInstall();
        install.Add("doll.bundle", new SearchBundle("doll.bundle", "CAB-doll")
            .GameObject(1, "DollY").Transform(2, 1)
            .GameObject(3, "c_DollY_slg_hair_lod0").Transform(4, 3, 2).Skinned(5, 3, (0, 20), (0, 30))
            .Mesh(20, "c_DollY_slg_hair_lod0").Material(30, "hair_mat", (0, 31)).Texture(31, "hair_d")
            .Contain("Assets/ConfigPrefab/Character/Player/DollY/DollY.prefab", 1));
        install.Add("other.bundle", new SearchBundle("other.bundle", "CAB-other").Texture(9, "hair_extra_d"));
        install.Address("Assets/ConfigPrefab/Character/Player/DollY/DollY.prefab", "doll.bundle");
        var vfs = install.Vfs();
        var index = GameSearchIndexBuilder.Build(install.BundleDir, vfs, parallelism: 1).Index!;
        var outfit = new Outfit(1, "DollY", OutfitKind.Base);
        var owner = new object();

        var reach = RosterReach<object>.Build(index, vfs.Catalog, new[] { (outfit, owner) });

        Assert.Same(owner, reach.OwnersOf(index.AssetAt("doll.bundle", 31)).Single());
        Assert.Same(owner, reach.OwnersOf(index.AssetAt("doll.bundle", 20)).Single());
        Assert.Empty(reach.OwnersOf(index.AssetAt("other.bundle", 9)));
        Assert.False(GameModelRules.IsGameModel(reach, index.ModelsUsing(index.AssetAt("doll.bundle", 20)).Single()));
    }

    /// <summary>A roster item, a game model sharing one of its textures, a game model of its own and a mesh
    /// no item draws, for the query tests.</summary>
    private static (GameSearchIndex Index, RosterReach<object> Reach, object Owner) Mixed(SearchInstall install)
    {
        install.Add("doll.bundle", new SearchBundle("doll.bundle", "CAB-doll")
            .GameObject(1, "DollY").Transform(2, 1)
            .GameObject(3, "c_DollY_slg_hair_lod0").Transform(4, 3, 2).Skinned(5, 3, (0, 20), (0, 30))
            .Mesh(20, "c_DollY_slg_hair_lod0").Material(30, "hair_mat", (0, 31)).Texture(31, "hair_d")
            .Contain("Assets/ConfigPrefab/Character/Player/DollY/DollY.prefab", 1));
        install.Address("Assets/ConfigPrefab/Character/Player/DollY/DollY.prefab", "doll.bundle");
        var wig = new SearchBundle("wig.bundle", "CAB-wig");
        int doll = wig.External("CAB-doll");
        install.Add("wig.bundle", wig
            .GameObject(1, "wig_stand").Transform(2, 1)
            .GameObject(3, "wig").Transform(4, 3, 2).Plain(5, 6, 3, (0, 20), (doll, 30))
            .GameObject(7, "stand").Transform(8, 7, 2).Plain(9, 10, 7, (0, 21))
            .Mesh(20, "hair_wig_mesh").Mesh(21, "stand_mesh")
            .Contain("Assets/wig_stand.prefab", 1));
        install.Add("loose.bundle", new SearchBundle("loose.bundle", "CAB-loose").Mesh(1, "hair_spare_mesh"));
        var vfs = install.Vfs();
        var index = GameSearchIndexBuilder.Build(install.BundleDir, vfs, parallelism: 1).Index!;
        var owner = new object();
        var reach = RosterReach<object>.Build(index, vfs.Catalog,
            new[] { (new Outfit(1, "DollY", OutfitKind.Base), owner) });
        return (index, reach, owner);
    }

    [Fact]
    public void A_mesh_search_answers_with_each_item_once_and_the_mesh_names_that_matched()
    {
        using var install = new SearchInstall();
        var (index, reach, owner) = Mixed(install);

        var hits = GameSearchQuery.Run(reach, "HAIR", SearchMode.Meshes);

        Assert.Equal(3, hits.Count);
        // a mesh no item draws is an item of its own, and in a mesh search it comes before the items that
        // only hold a matching mesh
        Assert.True(hits[0].IsSingleMesh);
        Assert.Equal(new[] { "hair_spare_mesh" }, hits[0].Matched);
        Assert.Same(owner, hits[1].Owner);
        Assert.Equal(new[] { "c_DollY_slg_hair_lod0" }, hits[1].Matched);
        Assert.True(hits[2].IsGameModel);
        Assert.Equal("wig_stand", index.Models[hits[2].Model].Name);
        Assert.Equal(new[] { "hair_wig_mesh" }, hits[2].Matched);
    }

    [Fact]
    public void An_image_search_finds_every_item_one_of_whose_parts_binds_the_image()
    {
        using var install = new SearchInstall();
        var (index, reach, owner) = Mixed(install);

        var hits = GameSearchQuery.Run(reach, "hair_d", SearchMode.Images);

        Assert.Equal(2, hits.Count);
        Assert.Same(owner, hits[0].Owner);
        Assert.Equal("wig_stand", index.Models[hits[1].Model].Name);
        Assert.All(hits, hit => Assert.Equal(new[] { "hair_d" }, hit.Matched));
        Assert.Empty(GameSearchQuery.Run(reach, "stand_mesh", SearchMode.Images));
    }

    [Fact]
    public void An_image_search_finds_an_item_through_a_sprite_cut_from_an_image_it_binds()
    {
        using var install = new SearchInstall();
        var model = new SearchBundle("sign.bundle", "CAB-sign");
        install.Add("sign.bundle", model
            .GameObject(1, "shop_sign").Transform(2, 1).Plain(3, 4, 1, (0, 20), (0, 30))
            .Mesh(20, "sign_board").Material(30, "sign_mat", (0, 31)).Texture(31, "sign_atlas")
            .Sprite(40, "logo_cut", (0, 31))
            .Contain("Assets/shop_sign.prefab", 1));
        var index = Build(install);

        var hit = Assert.Single(GameSearchQuery.Run(NoRoster(index, install), "logo", SearchMode.Images));

        Assert.Equal("shop_sign", index.Models[hit.Model].Name);
        Assert.Equal(new[] { "logo_cut" }, hit.Matched);
    }

    [Fact]
    public void A_mesh_no_item_draws_answers_as_an_item_of_its_own()
    {
        using var install = new SearchInstall();
        var (index, reach, _) = Mixed(install);

        int mesh = Assert.Single(index.MatchingAssets("spare", SearchMode.Meshes));
        var hit = Assert.Single(GameSearchQuery.Run(reach, "spare", SearchMode.Meshes));
        Assert.Equal(mesh, hit.Mesh);
        Assert.True(SingleMeshRules.IsSingleMesh(reach, mesh));
        // a mesh an item draws is no single mesh
        Assert.False(SingleMeshRules.IsSingleMesh(reach, Assert.Single(index.MatchingAssets("wig_mesh", SearchMode.Meshes))));
    }
}
