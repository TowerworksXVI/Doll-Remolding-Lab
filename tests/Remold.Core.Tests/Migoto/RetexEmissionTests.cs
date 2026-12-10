using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Tests.Support;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>
/// The Retexture emission: ONE section per stock texture, keyed on that texture's own resource hash and
/// rebinding it with <c>this =</c> — no slot binds, no pass branches, no save/restore. Covers standalone
/// vs appended-to-pool composition, where the pooled prefix stays golden-identical.
/// </summary>
public class RetexEmissionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gf2-retex-" + Guid.NewGuid().ToString("N"));

    public RetexEmissionTests() => Directory.CreateDirectory(_root);
    /// <summary>Every build this test left behind is scanned for what would make the host check every draw
    /// again after it, then removed.</summary>
    public void Dispose()
    {
        try { PostCheckScan.AssertNoneUnder(_root); }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    private string Dds(string name)
    {
        string p = Path.Combine(_root, name);
        FlatDds.Write(p, (90, 90, 90, 255));
        return p;
    }

    /// <summary>One entry, several images. Route: MigotoEmitter.BuildOverlaysOnly, the overlay-only
    /// emission of the retexture sections. The hash owns one section, so the images are told apart inside
    /// it — one gated rebind each, in the order the entry lists them — and every key an image gates on is
    /// declared, since an overlay-only mod has nowhere else to declare one.</summary>
    [Fact]
    public void An_entry_rebinds_once_per_image_under_that_images_own_gate()
    {
        string outDir = Path.Combine(_root, "out-images");
        new MigotoEmitter().BuildOverlaysOnly(outDir, new[]
        {
            new RetexEntry("ilse_face_a", "3ff9db6d", new[]
            {
                new RetexImage(Dds("red_a.dds"), new KeyRef("F7", 0)),
                new RetexImage(Dds("blue_a.dds"), new KeyRef("F7", 2)),
            }),
        }, hideHashes: null);

        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        Assert.Contains("[Resource_Rtx0]\nfilename = red_a.dds\n", ini);
        Assert.Contains("[Resource_Rtx1]\nfilename = blue_a.dds\n", ini);
        Assert.Contains("[TextureOverride_Retex_ilse_face_a]\nhash = 3ff9db6d\nmatch_priority = 0\n"
            + "if $zz_key_f7 == 0\nthis = Resource_Rtx0\nendif\n"
            + "if $zz_key_f7 == 2\nthis = Resource_Rtx1\nendif\n", ini);
        Assert.Contains("$zz_key_f7", ini[..ini.IndexOf("[TextureOverride", StringComparison.Ordinal)]);
    }

    /// <summary>An entry with nothing to bind. Route: the same. It would emit a section that claims the
    /// stock hash and then leaves it alone, which is a caller bug rather than a mod.</summary>
    [Fact]
    public void An_entry_carrying_no_image_refuses_by_name()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new MigotoEmitter().BuildOverlaysOnly(
            Path.Combine(_root, "out-empty"),
            new[] { new RetexEntry("ilse_face_a", "3ff9db6d", Array.Empty<RetexImage>()) },
            hideHashes: null));

        Assert.Equal("retexture 'ilse_face_a' on texture hash 3ff9db6d carries no image", ex.Message);
    }

    [Fact]
    public void Two_scoped_entries_on_one_stock_hash_are_an_internal_inconsistency()
    {
        string hash = "3ff9db6d";
        var ex = Assert.Throws<InvalidOperationException>(() => new MigotoEmitter().BuildOverlaysOnly(
            Path.Combine(_root, "out-duplicate-scoped"), entries: null, scopedEntries: new[]
            {
                new ScopedRetexEntry("detail_color", hash, new[]
                {
                    new ScopedRetexImage(Dds("detail.dds"),
                        new[] { new ScopedAnchor("aaaa1111", "body") }),
                }),
                new ScopedRetexEntry("detail_mask", hash, new[]
                {
                    new ScopedRetexImage(Dds("mask.dds"),
                        new[] { new ScopedAnchor("aaaa1111", "body") }),
                }),
            }));

        Assert.Equal("draw-scoped retexture entries 'detail_color' and 'detail_mask' both override texture "
            + $"hash {hash}; one scoped entry per stock hash is required", ex.Message);
    }

    [Fact]
    public void An_entry_on_a_guards_probe_tag_writes_the_verdict_at_bind_time()
    {
        // The rebind hides the stock texture from the guard's draw probe — the bound replacement
        // answers to no tag — so the retexture's section writes the tagged sibling's verdict itself,
        // outside the gate and with the tag, and no separate TwinTag section is minted on the hash.
        string outDir = Path.Combine(_root, "out-twin");
        string hash = "3ff9db6d";
        int tag = MigotoEmitter.RetexTag(hash);
        var r = new MigotoEmitter().BuildOverlaysOnly(outDir,
            new[] { new RetexEntry("ilse_face_a", hash, Dds("face_a.dds")) },
            hideHashes: new[] { "aaaa1111" },
            twinGuards: new[]
            {
                new TwinGuard("aaaa1111", MigotoEmitter.TwinVar("aaaa1111"), new[] { 1 },
                    new[]
                    {
                        new TwinProbeTag(hash, tag, 1),
                        new TwinProbeTag("22bb33cc", MigotoEmitter.RetexTag("22bb33cc"), 2),
                    }),
            });

        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        Assert.Contains(
            "[TextureOverride_Retex_ilse_face_a]\n"
            + $"hash = {hash}\n"
            + $"filter_index = {tag}\nmatch_priority = 100\n"
            + "$zz_tw_aaaa1111 = 1\n"
            + "this = Resource_Rtx0\n", ini);
        Assert.DoesNotContain($"[TextureOverride_TwinTag_{hash}]", ini);
        // the unrepainted sibling's tag still gets its own minted section, with no verdict write
        Assert.Contains("[TextureOverride_TwinTag_22bb33cc]\nhash = 22bb33cc\n"
            + $"filter_index = {MigotoEmitter.RetexTag("22bb33cc")}\nmatch_priority = 100\n\n", ini);
    }

    [Fact]
    public void An_entry_emits_the_exact_section_and_nothing_pass_shaped()
    {
        string outDir = Path.Combine(_root, "out");
        var r = new MigotoEmitter().BuildOverlaysOnly(outDir, new[]
        {
            new RetexEntry("ilse_face_a", "3ff9db6d", Dds("face_a.dds")),
        });

        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        Assert.Contains(
            "[Resource_Rtx0]\n"
            + "filename = face_a.dds\n"
            + "\n"
            + "[TextureOverride_Retex_ilse_face_a]\n"
            + "hash = 3ff9db6d\nmatch_priority = 0\n"
            + "this = Resource_Rtx0\n",
            ini);
        // the bind-time swap needs no pass knowledge at all
        Assert.DoesNotContain("$zz_pass", ini);
        Assert.DoesNotContain("ps-t", ini);
        Assert.DoesNotContain("Resource_RtxSave", ini);
        Assert.DoesNotContain("match_first_index", ini);
        Assert.True(File.Exists(Path.Combine(outDir, "face_a.dds")));
        Assert.Equal(0, r.UnionBones);
    }

    [Fact]
    public void Several_maps_of_one_part_are_several_independent_sections()
    {
        string outDir = Path.Combine(_root, "out");
        new MigotoEmitter().BuildOverlaysOnly(outDir, new[]
        {
            new RetexEntry("body_a", "aaaa0001", Dds("a.dds")),
            new RetexEntry("body_n", "aaaa0002", Dds("n.dds")),
            new RetexEntry("body_r", "aaaa0003", Dds("r.dds")),
        });
        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));

        Assert.Contains("[TextureOverride_Retex_body_a]\nhash = aaaa0001\nmatch_priority = 0\nthis = Resource_Rtx0\n", ini);
        Assert.Contains("[TextureOverride_Retex_body_n]\nhash = aaaa0002\nmatch_priority = 0\nthis = Resource_Rtx1\n", ini);
        Assert.Contains("[TextureOverride_Retex_body_r]\nhash = aaaa0003\nmatch_priority = 0\nthis = Resource_Rtx2\n", ini);
    }

    [Fact]
    public void One_replacement_shared_by_two_stock_textures_is_copied_once()
    {
        string outDir = Path.Combine(_root, "out");
        string shared = Dds("shared.dds");
        new MigotoEmitter().BuildOverlaysOnly(outDir, new[]
        {
            new RetexEntry("one", "aaaa0001", shared),
            new RetexEntry("two", "aaaa0002", shared),
        });
        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));

        Assert.Equal(1, CountOf(ini, "filename = shared.dds"));
        Assert.Contains("[TextureOverride_Retex_one]\nhash = aaaa0001\nmatch_priority = 0\nthis = Resource_Rtx0\n", ini);
        Assert.Contains("[TextureOverride_Retex_two]\nhash = aaaa0002\nmatch_priority = 0\nthis = Resource_Rtx0\n", ini);
    }

    [Fact]
    public void Appended_to_a_pooled_build_the_pooled_prefix_stays_golden_identical()
    {
        // The golden fixture plus one retexture: past the header, which says what this mod does and so names
        // the retexture too, the ini must START with the exact golden bytes, since the pooled emission is a
        // hard prefix.
        string dumps = Path.Combine(_root, "dumps");
        SyntheticPool.WritePartDump(Path.Combine(dumps, "alpha"), seed: 10, verts: 64, boneHashes: new uint[] { 101, 102 });
        SyntheticPool.WritePartDump(Path.Combine(dumps, "beta"), seed: 60, verts: 64, boneHashes: new uint[] { 201, 202 });
        string donor = Path.Combine(_root, "donor");
        SyntheticPool.WriteDonor(donor, verts: 8, unionBones: 4, submeshes: 4);

        string outDir = Path.Combine(_root, "out");
        new MigotoEmitter().Build(new PoolBuildRequest
        {
            OutDir = outDir,
            HideHashes = new[] { "cccc3333", "dddd4444" },
            Retextures = new[] { new RetexEntry("face_a", "ffff0000", Dds("face_a.dds")) },
            Pipelines = new[]
            {
                new ReplacePipeline
                {
                    Suffix = "swap",
                    Parts = new[] { new PoolPart("alpha", Path.Combine(dumps, "alpha")), new PoolPart("beta", Path.Combine(dumps, "beta")) },
                    DonorDir = donor,
                    CaptureHashes = new Dictionary<string, string> { ["alpha"] = "aaaa1111", ["beta"] = "bbbb2222" },
                    SubTextures = MigotoEmitterGoldenTests.MixedMaps(_root),
                    StockMaps = new[]
                    {
                        new StockMapTag("f1f1a1a1", StockMapKind.Albedo),
                        new StockMapTag("f2f2b2b2", StockMapKind.Normal),
                        new StockMapTag("f3f3c3c3", StockMapKind.Rmo),
                    },
                },
            },
        });

        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        string golden = File.ReadAllText(Path.Combine(
            Path.GetDirectoryName(GoldenSelfPath())!, "golden", "mod.ini"));
        static string Body(string text) => text[text.IndexOf("\n\n", StringComparison.Ordinal)..];
        Assert.StartsWith(Body(golden), Body(ini));
        Assert.StartsWith("; Generated by Doll Remolding Lab.\n"
            + "; Replaces the mesh of 1 part, hides 3 original meshes, and changes 1 original texture.\n"
            + "; beta's replacement is skinned once a frame from the bone matrices recovered at the last draw of each\n"
            + "; part it is weighted to (CustomShaderRecover_*, CustomShaderConvert_*, CustomShaderSkin_*), so every\n"
            + "; copy of it on screen shares that pose.\n"
            + "; The if-blocks on $zz_t in CommandListDraw_* find which slot the game bound each of the\n"
            + "; part's textures in, so the replacement's textures bind to the same slots.\n"
            + "; TextureOverride_Retex_* bind the replacement textures by the original's hash.\n\n", ini);
        Assert.Contains("[TextureOverride_Retex_face_a]\nhash = ffff0000\nmatch_priority = 0\n", ini);
    }

    private static string GoldenSelfPath([System.Runtime.CompilerServices.CallerFilePath] string self = "") => self;

    [Fact]
    public void A_captured_anchor_carries_every_scoped_image_inside_its_own_section()
    {
        // The scoped anchor's ib is already a pipeline capture hash, so that section owns it: BOTH images'
        // blocks run there rather than minting an override on a hash that already has one. They share the
        // single probe and differ only in their latch gate, in the order the entry lists them.
        string dumps = Path.Combine(_root, "capdumps");
        SyntheticPool.WritePartDump(Path.Combine(dumps, "alpha"), seed: 10, verts: 64, boneHashes: new uint[] { 101, 102 });
        string donor = Path.Combine(_root, "capdonor");
        SyntheticPool.WriteDonor(donor, verts: 6, unionBones: 2);

        string outDir = Path.Combine(_root, "capout");
        new MigotoEmitter().Build(new PoolBuildRequest
        {
            OutDir = outDir,
            Pipelines = new[]
            {
                new ReplacePipeline
                {
                    Suffix = "swap",
                    Parts = new[] { new PoolPart("alpha", Path.Combine(dumps, "alpha")) },
                    DonorDir = donor,
                    CaptureHashes = new Dictionary<string, string> { ["alpha"] = "aaaa1111" },
                },
            },
            ScopedRetextures = new[]
            {
                new ScopedRetexEntry("face_a", "ffff0000", new[]
                {
                    new ScopedRetexImage(Dds("one.dds"), new[] { new ScopedAnchor("aaaa1111", "one", "outfit_a") }),
                    new ScopedRetexImage(Dds("two.dds"), new[] { new ScopedAnchor("aaaa1111", "two", "outfit_b") }),
                }),
            },
            Latches = new[]
            {
                new WitnessLatch("outfit_a", new[] { "1111aaaa" }),
                new WitnessLatch("outfit_b", new[] { "2222bbbb" }),
            },
        });

        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        ModBuilderTests.AssertNoDuplicateSections(ini);
        Assert.DoesNotContain("[TextureOverride_RetexScope_", ini);

        string cap = ini[ini.IndexOf("hash = aaaa1111", StringComparison.Ordinal)..];
        cap = cap[..cap.IndexOf("\n\n", StringComparison.Ordinal)];
        Assert.Contains("Resource_RtxSave0 = ref ps-t0\n", cap);
        Assert.Equal(1, CountOf(cap, "$zz_rslot = -1"));
        Assert.Contains($"if $zz_rt == {MigotoEmitter.RetexTag("ffff0000")}\n$zz_rslot = 0\nendif\n", cap);
        Assert.Contains("if $zz_gate_outfit_a == 1\nif $zz_rslot == 0\nps-t0 = Resource_Rtx0\n$zz_bt0 = 1\nendif\n", cap);
        Assert.Contains("if $zz_gate_outfit_b == 1\nif $zz_rslot == 0\nps-t0 = Resource_Rtx1\n$zz_bt0 = 1\nendif\n", cap);
        Assert.True(cap.IndexOf("$zz_gate_outfit_a", StringComparison.Ordinal)
            < cap.IndexOf("$zz_gate_outfit_b", StringComparison.Ordinal), "images emit in the entry's order");
        Assert.Contains("\nps-t0 = Resource_RtxSave0\n", cap);
    }

    [Fact]
    public void Loud_failures_duplicate_hash_and_basename_collision()
    {
        var e1 = Assert.Throws<InvalidOperationException>(() =>
            new MigotoEmitter().BuildOverlaysOnly(Path.Combine(_root, "o1"), new[]
            {
                new RetexEntry("x", "aaaa0000", Dds("x.dds")),
                new RetexEntry("y", "aaaa0000", Dds("y.dds")),
            }));
        Assert.Contains("both override texture hash aaaa0000", e1.Message);

        string subdir = Path.Combine(_root, "other");
        Directory.CreateDirectory(subdir);
        string a = Dds("same.dds");
        string b = Path.Combine(subdir, "same.dds");
        File.Copy(a, b);
        var e2 = Assert.Throws<InvalidOperationException>(() =>
            new MigotoEmitter().BuildOverlaysOnly(Path.Combine(_root, "o2"), new[]
            {
                new RetexEntry("x", "aaaa0000", a),
                new RetexEntry("y", "bbbb0000", b),
            }));
        Assert.Contains("basename", e2.Message);
    }

    // ---- the derived slot tag has to be unique inside one build -----------------------------------

    // The tag is a hash remainder mod 15,000,000, so these two stock hashes derive one value. Every
    // probe in the emission compares tag VALUES, and a shared one is indistinguishable at draw time.
    private const string TagTwin1 = "00000001", TagTwin2 = "00e4e1c1";

    [Fact]
    public void Two_scoped_stock_textures_deriving_one_tag_refuse()
    {
        Assert.Equal(MigotoEmitter.RetexTag(TagTwin1), MigotoEmitter.RetexTag(TagTwin2));

        var ex = Assert.Throws<AuthoredRefusalException>(() =>
            new MigotoEmitter().BuildOverlaysOnly(Path.Combine(_root, "tagdupe"), entries: null,
                scopedEntries: new[]
                {
                    new ScopedRetexEntry("one", TagTwin1, new[]
                    {
                        new ScopedRetexImage(Dds("one.dds"), new[] { new ScopedAnchor("aaaa1111", "one") }),
                    }, "body"),
                    new ScopedRetexEntry("two", TagTwin2, new[]
                    {
                        new ScopedRetexImage(Dds("two.dds"), new[] { new ScopedAnchor("bbbb2222", "two") }),
                    }, "cloth1"),
                }));

        // the parts are what the author can find on the change list; the hashes appear nowhere else. Both
        // hashes came in as retextures, so both are changes the author can leave out — named in the words
        // the change row itself shows
        Assert.Equal(CoreStrings.EmitterSlotTagCollision(CoreStrings.EmitterTextureOnPart(TagTwin1, "body"),
            CoreStrings.EmitterTextureOnPart(TagTwin2, "cloth1"), MigotoEmitter.RetexTag(TagTwin1),
            CoreStrings.EmitterFixLeaveOneRowTextures), ex.Message);
    }

    /// <summary>One hash owns one TextureOverride section, and a hidden mesh a scoped retexture also
    /// anchors on needs both the skip and the repaint. The retexture hands its body to the hide's section
    /// rather than minting a second one the ini parse would drop — the same fold a capture unit's and a
    /// rigid replacement's sections already take. The two never contradict each other: while the skip
    /// stands it says so, and the repaint does not draw the hidden mesh again.</summary>
    [Fact]
    public void A_hidden_mesh_claimed_as_a_scoped_anchor_carries_both_in_one_section()
    {
        string outDir = Path.Combine(_root, "hidescope");
        new MigotoEmitter().BuildOverlaysOnly(outDir, entries: null,
            hideHashes: new[] { "abcd1234" },
            scopedEntries: new[]
            {
                new ScopedRetexEntry("skin_d", "f0f0f0f0", new[]
                {
                    new ScopedRetexImage(Dds("hs.dds"),
                        new[] { new ScopedAnchor("abcd1234", "vesna_body_lod0") }),
                }),
            });

        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        Assert.Single(Regex.Matches(ini, Regex.Escape("hash = abcd1234")));
        Assert.DoesNotContain("[TextureOverride_RetexScope_", ini);
        string section = Section(ini, "[TextureOverride_Hide_0]");
        // the hide's skip says so, and the bind's own draw of the game's draw waits on it
        Assert.Contains("handling = skip\n$zz_skip = 1\n", section);
        Assert.Contains("= Resource_Rtx0\n", section);
        // the saves come before the binds and the restores after, exactly as in a section of its own
        Assert.True(section.IndexOf("Resource_RtxSave", StringComparison.Ordinal)
            < section.IndexOf("= Resource_Rtx0", StringComparison.Ordinal));
        Assert.True(section.IndexOf("handling = skip\n$zz_skip = 1", StringComparison.Ordinal)
            < section.IndexOf("if $zz_skip == 0 && (", StringComparison.Ordinal));
        Assert.Contains("\nps-t0 = Resource_RtxSave0\n", section);
        Assert.DoesNotContain("post ", section);
    }

    [Fact]
    public void A_scoped_blend_retexture_probes_the_shipped_t9_and_t10_registers()
    {
        string outDir = Path.Combine(_root, "blend-upper-slots");
        new MigotoEmitter().BuildOverlaysOnly(outDir, entries: null,
            scopedEntries: new[]
            {
                new ScopedRetexEntry("body_b", "f0f0f0f0", new[]
                {
                    new ScopedRetexImage(Dds("blend.dds"),
                        new[] { new ScopedAnchor("abcd1234", "body") }),
                }, "Effect map on body"),
            });

        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        string section = Section(ini, "[TextureOverride_RetexScope_body]");
        foreach (int slot in new[] { 9, 10 })
        {
            Assert.Contains($"Resource_RtxSave{slot} = ref ps-t{slot}\n", section);
            Assert.Contains($"$zz_rt = ps-t{slot}\n", section);
            Assert.Contains($"ps-t{slot} = Resource_Rtx0\n", section);
            Assert.Contains($"\nps-t{slot} = Resource_RtxSave{slot}\n", section);
        }
    }

    /// <inheritdoc cref="A_hidden_mesh_claimed_as_a_scoped_anchor_carries_both_in_one_section"/>
    [Fact]
    public void A_hidden_mesh_claimed_as_a_scoped_anchor_folds_on_the_pooled_route_too()
    {
        string dumps = Path.Combine(_root, "hidescopedumps");
        SyntheticPool.WritePartDump(Path.Combine(dumps, "alpha"), seed: 10, verts: 64, boneHashes: new uint[] { 101, 102 });
        string donor = Path.Combine(_root, "hidescopedonor");
        SyntheticPool.WriteDonor(donor, verts: 6, unionBones: 2);
        string outDir = Path.Combine(_root, "hidescopeout");

        new MigotoEmitter().Build(new PoolBuildRequest
        {
            OutDir = outDir,
            HideHashes = new[] { "abcd1234" },
            Pipelines = new[]
            {
                new ReplacePipeline
                {
                    Suffix = "swap",
                    Parts = new[] { new PoolPart("alpha", Path.Combine(dumps, "alpha")) },
                    DonorDir = donor,
                    CaptureHashes = new Dictionary<string, string> { ["alpha"] = "aaaa1111" },
                },
            },
            ScopedRetextures = new[]
            {
                new ScopedRetexEntry("skin_d", "f0f0f0f0", new[]
                {
                    new ScopedRetexImage(Dds("hsp.dds"),
                        new[] { new ScopedAnchor("abcd1234", "vesna_body_lod0") }),
                }),
            },
        });

        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        Assert.Single(Regex.Matches(ini, Regex.Escape("hash = abcd1234")));
        Assert.DoesNotContain("[TextureOverride_RetexScope_", ini);
        string section = Section(ini, "[TextureOverride_Hide_0]");
        // the hide's skip says so, and the bind's own draw of the game's draw waits on it
        Assert.Contains("handling = skip\n$zz_skip = 1\n", section);
        Assert.Contains("= Resource_Rtx0\n", section);
    }

    // ---- the registers a game-wide retexture's own meshes check ------------------------------------------

    private static string Checks(params int[] registers) =>
        string.Concat(registers.Select(register => $"pre checktextureoverride = ps-t{register}\n"));

    /// <summary>The rebind runs where something checks the register its texture is bound in. Each mesh the
    /// entry names checks its registers at its own draws, so the rebind does not depend on which registers
    /// the loader checks. A mesh two entries name checks the union once, and a mesh named with no registers
    /// checks the stock picture-map range.</summary>
    [Fact]
    public void Each_mesh_of_a_game_wide_retexture_checks_its_registers_at_its_own_draws()
    {
        string outDir = Path.Combine(_root, "checks");
        new MigotoEmitter().BuildOverlaysOnly(outDir, new[]
        {
            new RetexEntry("body_a", "aaaa0001", new[] { new RetexImage(Dds("a.dds")) }, new[]
            {
                new RetexMesh("abcd1234", "vesna_body_lod0", new[] { 0, 1, 2, 3, 4 }),
                new RetexMesh("abcd5678", "vesna_body_lod1", new[] { 0, 1, 2, 3, 4 }),
            }),
            new RetexEntry("body_n", "aaaa0002", new[] { new RetexImage(Dds("n.dds")) }, new[]
            {
                new RetexMesh("abcd1234", "vesna_body_lod0", new[] { 2, 3, 4, 5, 6, 7 }),
                new RetexMesh("abcd9abc", "vesna_arm_lod0"),
            }),
        }, hideHashes: null);

        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        ModBuilderTests.AssertNoDuplicateSections(ini);
        Assert.Equal("[TextureOverride_RetexCheck_vesna_body_lod0]\nhash = abcd1234\nmatch_priority = 0\n"
            + Checks(0, 1, 2, 3, 4, 5, 6, 7), Section(ini, "[TextureOverride_RetexCheck_vesna_body_lod0]"));
        Assert.Equal("[TextureOverride_RetexCheck_vesna_body_lod1]\nhash = abcd5678\nmatch_priority = 0\n"
            + Checks(0, 1, 2, 3, 4), Section(ini, "[TextureOverride_RetexCheck_vesna_body_lod1]"));
        Assert.Equal("[TextureOverride_RetexCheck_vesna_arm_lod0]\nhash = abcd9abc\nmatch_priority = 0\n"
            + string.Concat(ShaderSlotPlan.Shipped.StockMaps.Select(register => Checks(register))),
            Section(ini, "[TextureOverride_RetexCheck_vesna_arm_lod0]"));
        // the rebind sections themselves are as they are without the meshes
        Assert.Contains("[TextureOverride_Retex_body_a]\nhash = aaaa0001\nmatch_priority = 0\nthis = Resource_Rtx0\n", ini);
        // nothing is bound at those draws: no variable, nothing drawn again, nothing saved or restored
        Assert.DoesNotContain("[Constants]", ini);
        Assert.DoesNotContain("$zz_skip", ini);
        Assert.DoesNotContain("draw = from_caller", ini);
        Assert.DoesNotContain("= ref ps-t", ini);
    }

    /// <summary>One hash owns one section. A mesh the mod also hides carries the checks in its hide section,
    /// which neither clears nor raises the flag only a draw-scoped bind reads.</summary>
    [Fact]
    public void A_hidden_mesh_carries_the_checks_in_its_hide_section()
    {
        string outDir = Path.Combine(_root, "checkshide");
        new MigotoEmitter().BuildOverlaysOnly(outDir, new[]
        {
            new RetexEntry("body_a", "aaaa0001", new[] { new RetexImage(Dds("a.dds")) }, new[]
            {
                new RetexMesh("abcd1234", "vesna_body_lod0", new[] { 0, 3 }),
            }),
        }, hideHashes: new[] { "abcd1234" });

        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        Assert.Single(Regex.Matches(ini, Regex.Escape("hash = abcd1234")));
        Assert.DoesNotContain("[TextureOverride_RetexCheck_", ini);
        Assert.Equal("[TextureOverride_Hide_0]\nhash = abcd1234\nmatch_priority = 0\nhandling = skip\n"
            + Checks(0, 3), Section(ini, "[TextureOverride_Hide_0]"));
        Assert.DoesNotContain("$zz_skip", ini);
    }

    /// <summary>A mesh carrying a draw-scoped bind as well: the checks follow every probe and bind, since a
    /// probe looks for the game's own texture, and they come ahead of the section's own draw of the game's
    /// draw, which then checks only the registers not already checked.</summary>
    [Fact]
    public void A_mesh_with_a_scoped_bind_checks_after_its_probes_and_before_its_own_draw()
    {
        string outDir = Path.Combine(_root, "checksscoped");
        new MigotoEmitter().BuildOverlaysOnly(outDir, new[]
        {
            new RetexEntry("body_n", "aaaa0002", new[] { new RetexImage(Dds("n.dds")) }, new[]
            {
                new RetexMesh("abcd1234", "vesna_body_lod0", new[] { 5, 7 }),
            }),
        }, hideHashes: null, scopedEntries: new[]
        {
            new ScopedRetexEntry("skin_d", "f0f0f0f0", new[]
            {
                new ScopedRetexImage(Dds("s.dds"), new[] { new ScopedAnchor("abcd1234", "vesna_body_lod0") }),
            }),
        });

        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        Assert.Single(Regex.Matches(ini, Regex.Escape("hash = abcd1234")));
        Assert.DoesNotContain("[TextureOverride_RetexCheck_", ini);
        string section = Section(ini, "[TextureOverride_RetexScope_vesna_body_lod0]");
        int lastProbe = section.LastIndexOf("$zz_rt = ps-t", StringComparison.Ordinal);
        // the scoped image is declared second, after the game-wide one
        int lastBind = section.LastIndexOf("= Resource_Rtx1\n", StringComparison.Ordinal);
        int checks = section.IndexOf(Checks(5, 7) + "if $zz_skip == 0 && (", StringComparison.Ordinal);
        Assert.True(lastProbe >= 0 && lastBind > lastProbe && checks > lastBind,
            $"last probe {lastProbe}, last bind {lastBind}, checks {checks}");
        // the section's own draw checks every other stock picture-map register, each once
        var own = ShaderSlotPlan.Shipped.StockMaps.Where(register => register is not (5 or 7)).ToArray();
        Assert.Contains(")\n" + Checks(own) + "handling = skip\ndraw = from_caller\nendif\n", section);
        Assert.Equal(ShaderSlotPlan.Shipped.StockMaps.Count,
            Regex.Matches(section, "pre checktextureoverride = ").Count);
    }

    /// <summary>A mesh a pooled replacement captures owns its section the same way: the checks run there,
    /// after the capture, and the section raises no flag for them.</summary>
    [Fact]
    public void A_captured_mesh_carries_the_checks_in_its_capture_section()
    {
        string dumps = Path.Combine(_root, "checkdumps");
        SyntheticPool.WritePartDump(Path.Combine(dumps, "alpha"), seed: 10, verts: 64, boneHashes: new uint[] { 101, 102 });
        string donor = Path.Combine(_root, "checkdonor");
        SyntheticPool.WriteDonor(donor, verts: 6, unionBones: 2);
        string outDir = Path.Combine(_root, "checkpool");

        new MigotoEmitter().Build(new PoolBuildRequest
        {
            OutDir = outDir,
            Pipelines = new[]
            {
                new ReplacePipeline
                {
                    Suffix = "swap",
                    Parts = new[] { new PoolPart("alpha", Path.Combine(dumps, "alpha")) },
                    DonorDir = donor,
                    CaptureHashes = new Dictionary<string, string> { ["alpha"] = "aaaa1111" },
                },
            },
            Retextures = new[]
            {
                new RetexEntry("face_a", "ffff0000", new[] { new RetexImage(Dds("face_a.dds")) }, new[]
                {
                    new RetexMesh("aaaa1111", "alpha", new[] { 3, 4 }),
                    new RetexMesh("bbbb2222", "vesna_face_lod0", new[] { 3, 4 }),
                }),
            },
        });

        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        ModBuilderTests.AssertNoDuplicateSections(ini);
        Assert.Single(Regex.Matches(ini, Regex.Escape("hash = aaaa1111")));
        string capture = Section(ini, "[TextureOverride_Cap_alpha]");
        Assert.EndsWith(Checks(3, 4), capture);
        Assert.DoesNotContain("$zz_skip", ini);
        // a mesh nothing else owns gets a section of its own
        Assert.Equal("[TextureOverride_RetexCheck_vesna_face_lod0]\nhash = bbbb2222\nmatch_priority = 0\n"
            + Checks(3, 4), Section(ini, "[TextureOverride_RetexCheck_vesna_face_lod0]"));
    }

    /// <summary>A section body, up to the blank line that ends it.</summary>
    private static string Section(string ini, string header)
    {
        int at = ini.IndexOf(header, StringComparison.Ordinal);
        Assert.True(at >= 0, $"{header} is not in the emitted ini");
        return ini[at..(ini.IndexOf("\n\n", at, StringComparison.Ordinal) + 1)];
    }

    [Fact]
    public void Two_slot_tagged_stock_maps_deriving_one_tag_refuse()
    {
        // A Replace draw accepts a tagged hash's derived tag as its own kind's probe answer, so the
        // collision reaches the pooled path through those acceptance lines with no retexture in sight.
        string dumps = Path.Combine(_root, "tagdumps");
        SyntheticPool.WritePartDump(Path.Combine(dumps, "alpha"), seed: 10, verts: 64, boneHashes: new uint[] { 101, 102 });
        string donor = Path.Combine(_root, "tagdonor");
        SyntheticPool.WriteDonor(donor, verts: 6, unionBones: 2);

        var ex = Assert.Throws<AuthoredRefusalException>(() =>
            new MigotoEmitter().Build(new PoolBuildRequest
            {
                OutDir = Path.Combine(_root, "tagout"),
                Pipelines = new[]
                {
                    new ReplacePipeline
                    {
                        Suffix = "swap",
                        Parts = new[] { new PoolPart("alpha", Path.Combine(dumps, "alpha")) },
                        DonorDir = donor,
                        CaptureHashes = new Dictionary<string, string> { ["alpha"] = "aaaa1111" },
                        StockMaps = new[]
                        {
                            new StockMapTag(TagTwin1, StockMapKind.Albedo, "body"),
                            new StockMapTag(TagTwin2, StockMapKind.Normal, "body"),
                        },
                    },
                },
            }));

        // both are the anchor part's own stock maps, so the part the author has to find is named twice; no
        // retexture is in this build, so the fix must not send the author hunting for one to drop
        Assert.Equal(CoreStrings.EmitterSlotTagCollision(CoreStrings.EmitterTextureOnPart(TagTwin1, "body"),
            CoreStrings.EmitterTextureOnPart(TagTwin2, "body"), MigotoEmitter.RetexTag(TagTwin1),
            CoreStrings.EmitterFixLeaveRowWithMesh), ex.Message);
        Assert.DoesNotContain("retexture", ex.Message);
        Assert.DoesNotContain("new textures", ex.Message);
    }

    [Fact]
    public void A_twin_guards_minted_tag_colliding_with_a_scoped_tag_refuses()
    {
        // The guard's tag section carries a value derived the same way a scoped retexture's does. Sharing
        // one value would let the scoped texture identify the wrong sibling, so the walk that refuses over
        // the other tag families covers this one too.
        var ex = Assert.Throws<AuthoredRefusalException>(() =>
            new MigotoEmitter().BuildOverlaysOnly(Path.Combine(_root, "tagtwinguard"), entries: null,
                hideHashes: new[] { "aaaa1111" },
                scopedEntries: new[]
                {
                    new ScopedRetexEntry("one", TagTwin1, new[]
                    {
                        new ScopedRetexImage(Dds("one.dds"), new[] { new ScopedAnchor("bbbb2222", "one") }),
                    }, "body"),
                },
                twinGuards: new[]
                {
                    new TwinGuard("aaaa1111", "zz_tw_aaaa1111", new[] { 1 }, new[]
                    {
                        new TwinProbeTag(TagTwin2, MigotoEmitter.RetexTag(TagTwin2), 1),
                    }),
                }));

        Assert.Matches(CatalogShape.Of(CoreStrings.EmitterSlotTagCollision(
            CoreStrings.EmitterTextureOnPart(TagTwin1, "body"), CatalogShape.Any, MigotoEmitter.RetexTag(TagTwin1),
            CatalogShape.Any)), ex.Message);
        Assert.Contains(TagTwin2, ex.Message);
    }

    [Fact]
    public void A_tag_collision_with_no_part_labels_still_names_both_ways_out()
    {
        // A caller with no labels (a synthetic build, a fixture) gets the same three arms without them: the
        // refusal degrades to the hashes rather than to a sentence with a hole in it.
        var ex = Assert.Throws<AuthoredRefusalException>(() =>
            new MigotoEmitter().BuildOverlaysOnly(Path.Combine(_root, "tagnolabel"), entries: null,
                scopedEntries: new[]
                {
                    new ScopedRetexEntry("one", TagTwin1, new[]
                    {
                        new ScopedRetexImage(Dds("one.dds"), new[] { new ScopedAnchor("aaaa1111", "one") }),
                    }),
                    new ScopedRetexEntry("two", TagTwin2, new[]
                    {
                        new ScopedRetexImage(Dds("two.dds"), new[] { new ScopedAnchor("bbbb2222", "two") }),
                    }),
                }));

        Assert.Equal(CoreStrings.EmitterSlotTagCollision(TagTwin1, TagTwin2, MigotoEmitter.RetexTag(TagTwin1),
            CoreStrings.EmitterFixLeaveOneRowTextures), ex.Message);
    }

    [Fact]
    public void A_slot_tag_colliding_with_a_retexture_names_both_ways_out()
    {
        string dumps = Path.Combine(_root, "tagmixdumps");
        SyntheticPool.WritePartDump(Path.Combine(dumps, "alpha"), seed: 10, verts: 64, boneHashes: new uint[] { 101, 102 });
        string donor = Path.Combine(_root, "tagmixdonor");
        SyntheticPool.WriteDonor(donor, verts: 6, unionBones: 2);

        var ex = Assert.Throws<AuthoredRefusalException>(() =>
            new MigotoEmitter().Build(new PoolBuildRequest
            {
                OutDir = Path.Combine(_root, "tagmixout"),
                Pipelines = new[]
                {
                    new ReplacePipeline
                    {
                        Suffix = "swap",
                        Parts = new[] { new PoolPart("alpha", Path.Combine(dumps, "alpha")) },
                        DonorDir = donor,
                        CaptureHashes = new Dictionary<string, string> { ["alpha"] = "aaaa1111" },
                        StockMaps = new[] { new StockMapTag(TagTwin1, StockMapKind.Albedo, "body") },
                    },
                },
                ScopedRetextures = new[]
                {
                    new ScopedRetexEntry("two", TagTwin2, new[]
                    {
                        new ScopedRetexImage(Dds("mix.dds"), new[] { new ScopedAnchor("bbbb2222", "two") }),
                    }, "cloth1"),
                },
            }));

        // each way out names WHICH part is which: one row ships new textures, the other a new mesh
        Assert.Equal(CoreStrings.EmitterSlotTagCollision(CoreStrings.EmitterTextureOnPart(TagTwin1, "body"),
            CoreStrings.EmitterTextureOnPart(TagTwin2, "cloth1"), MigotoEmitter.RetexTag(TagTwin1),
            CoreStrings.EmitterFixLeaveEither(CoreStrings.EmitterNewTexturesOn("cloth1"),
                CoreStrings.EmitterNewMeshOn("body"))), ex.Message);
    }

    private static int CountOf(string text, string token)
    {
        int n = 0;
        for (int i = text.IndexOf(token, StringComparison.Ordinal); i >= 0;
             i = text.IndexOf(token, i + 1, StringComparison.Ordinal)) n++;
        return n;
    }
}
