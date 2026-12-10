using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Tests.Support;
using Remold.Core.Workbench;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>
/// One skinned part answered by several replacements that key gates tell apart: each skinned at the part's
/// pass into its own pools, and the part's one section per draw choosing which pool to draw from by the key.
/// Covers the emitted text, a face, a detail level the donors are restated for, and a mod holding such a part
/// imported and built again in either mode.
/// </summary>
public partial class SkinnedReplaceTests
{
    private static readonly string[] NoAnswer = Array.Empty<string>();

    // ---- the emitted text -----------------------------------------------------------------------------

    /// <summary>Two replacements of one part, two detail levels each, behind the mod's key and positions 0
    /// and 1 of F7, both suppressed in position 2; the full-detail draw routed per submesh; each answer
    /// drawing an authored picture of its own; and a scoped retexture on the part's draws.</summary>
    private string RunKeyedEmitterBuild()
    {
        string donorA = Path.Combine(_root, "donor_a"), donorB = Path.Combine(_root, "donor_b");
        SyntheticPool.WriteDonor(donorA, verts: 8, unionBones: 2, submeshes: 2);
        SyntheticPool.WriteDonor(donorB, verts: 10, unionBones: 2, submeshes: 2);
        string pictureA = Path.Combine(_root, "a.dds"), pictureB = Path.Combine(_root, "b.dds");
        FlatDds.Write(pictureA, (10, 220, 90, 255));
        FlatDds.Write(pictureB, (220, 10, 90, 255));
        string scoped = Path.Combine(_root, "scoped.dds");
        FlatDds.Write(scoped, (90, 90, 90, 255));
        SkinnedReplace Answer(string sfx, string donor, int position, string picture, int submesh)
        {
            string tierSkin = Path.Combine(_root, $"tier_skin_{sfx}.buf");
            File.WriteAllBytes(tierSkin, File.ReadAllBytes(Path.Combine(donor, "stream2.buf")));
            return new SkinnedReplace
            {
                Suffix = sfx,
                Part = "body",
                DonorDir = donor,
                Tiers = new[]
                {
                    new SkinnedTier("body_lod0", "aaaa1111", "5a5a0001", "5b5b0001", 40,
                        Path.Combine(donor, "stream2.buf"), 32),
                    new SkinnedTier("body_lod1", "aaaa2222", "5a5a0002", "5b5b0002", 40, tierSkin, 32),
                },
                TierLayouts = new Dictionary<string, RigidTierLayout>
                {
                    ["aaaa2222"] = new("body_lod1", SyntheticPool.SkinnedLayout()),
                },
                ShapesByHash = new Dictionary<string, DrawShapeSet>
                {
                    ["aaaa1111"] = new(new[] { new DrawShape(0, 12), new DrawShape(12, 12) }, 24),
                },
                SubTextures = new Dictionary<int, SubmeshMaps>
                {
                    [submesh] = new(MapSlot.From(picture), MapSlot.Inherit, MapSlot.Inherit),
                },
                StockMaps = new[] { new StockMapTag("f1f1a1a1", StockMapKind.Albedo) },
                ToggleKey = new KeyRef("F7", position),
                SuppressWhen = new[] { new KeyRef("F7", 2) },
            };
        }
        string outDir = Path.Combine(_root, "keyed");
        new MigotoEmitter().Build(new PoolBuildRequest
        {
            OutDir = outDir,
            Pipelines = Array.Empty<ReplacePipeline>(),
            ToggleKey = "F6",
            KeyCycles = new[] { new KeyCycle("F7", 3, 0) },
            ScopedRetextures = new[]
            {
                new ScopedRetexEntry("skin", "c0c0c0c0", new[]
                {
                    new ScopedRetexImage(scoped, new[]
                    {
                        new ScopedAnchor("aaaa1111", "body_lod0"), new ScopedAnchor("aaaa2222", "body_lod1"),
                    }),
                }),
            },
            Skinned = new[]
            {
                Answer("body_s0", donorA, 0, pictureA, 1),
                Answer("body_s1", donorB, 1, pictureB, 0),
            },
        });
        return outDir;
    }

    [Fact]
    public void Two_skinned_answers_of_one_part_emit_the_pinned_text_contract()
    {
        string outDir = RunKeyedEmitterBuild();
        string emitted = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        ModBuilderTests.AssertNoDuplicateSections(emitted);
        ModBuilderTests.AssertEveryReferencedFileShips(emitted, outDir);
        PostCheckScan.AssertNone(emitted);
        Assert.True(emitted.All(c => c < 128), "the emitted ini is not ASCII");

        bool regold = Environment.GetEnvironmentVariable("REMOLD_REGOLD") == "1";
        string goldenPath = Path.Combine(GoldenDir(), "mod_skinned_keyed.ini");
        if (regold) File.WriteAllText(goldenPath, emitted);
        Assert.True(File.Exists(goldenPath), $"golden asset missing: {goldenPath} (run once with REMOLD_REGOLD=1)");
        Assert.Equal(File.ReadAllText(goldenPath), emitted);
        Assert.False(regold, "REMOLD_REGOLD run regenerated the golden; rerun without it to compare");
    }

    [Fact]
    public void Each_skinned_answer_is_skinned_into_its_own_pools_at_one_pass_section_per_level()
    {
        string ini = File.ReadAllText(Path.Combine(RunKeyedEmitterBuild(), "mod.ini"));

        foreach (var (pass, tail) in new[] { ("5a5a0001", ""), ("5a5a0002", "_1") })
        {
            string section = Assert.Single(SectionsOn(ini, pass));
            Assert.StartsWith($"[TextureOverride_SkinPass_body{tail}]\n", section);
            int tag = MigotoEmitter.RetexTag(tail.Length == 0 ? "5b5b0001" : "5b5b0002");
            // each answer's own work, its own donor drawn into its own pool, neither under a key
            Assert.Equal($"[TextureOverride_SkinPass_body{tail}]\nhash = {pass}\nmatch_priority = 0\n"
                + PassBody(tag, $"PoolSkin_body_s0{tail}", "$zz_copy_body_s0", "Resource_SkinVB0_body_s0",
                    $"Resource_SkinData_body_s0{tail}", 8).TrimEnd('\n') + "\n"
                + PassBody(tag, $"PoolSkin_body_s1{tail}", "$zz_copy_body_s1", "Resource_SkinVB0_body_s1",
                    $"Resource_SkinData_body_s1{tail}", 10), section);
            Assert.Contains($"[PoolSkin_body_s0{tail}]\n", ini);
            Assert.Contains($"[PoolSkin_body_s1{tail}]\n", ini);
        }
        // one tag section per stream, shared by both answers' work
        Assert.Single(SectionsOn(ini, "5b5b0001"));
        Assert.Single(SectionsOn(ini, "5b5b0002"));
    }

    [Fact]
    public void One_section_per_draw_chooses_the_answer_by_the_key_and_the_scoped_bind_reads_both_skips()
    {
        string ini = File.ReadAllText(Path.Combine(RunKeyedEmitterBuild(), "mod.ini"));

        // the routed full-detail draw: each answer's skip under its own key position and its own pool's mark,
        // one shared skip for the hiding position, and its routed draws under the same gates
        string owner = SectionOf(ini, "[TextureOverride_Skin_body]");
        Assert.Equal("[TextureOverride_Skin_body]\nhash = aaaa1111\nmatch_priority = 0\n"
            + "$zz_copy_body_s0 = @vb0\n$zz_skt_body_s0 = 0\n$zz_copy_body_s1 = @vb0\n$zz_skt_body_s1 = 0\n"
            + "$zz_skip = 0\n"
            + "if $zz_key_f6 == 0\nif $zz_key_f7 == 0\nif $PoolSkin_body_s0[$zz_copy_body_s0] == 1\n"
            + "handling = skip\n$zz_skip = 1\nendif\nendif\nendif\n"
            + "if $zz_key_f6 == 0\nif $zz_key_f7 == 2\nhandling = skip\n$zz_skip = 1\nendif\nendif\n"
            + "if $zz_key_f6 == 0\nif $zz_key_f7 == 1\nif $PoolSkin_body_s1[$zz_copy_body_s1] == 1\n"
            + "handling = skip\n$zz_skip = 1\nendif\nendif\nendif\n", owner);
        foreach (string routed in new[] { "[TextureOverride_Skin_body_DrawS0]", "[TextureOverride_Skin_body_DrawS1]" })
        {
            string section = SectionOf(ini, routed);
            Assert.Contains("if $zz_key_f6 == 0\nif $zz_key_f7 == 0\nif $PoolSkin_body_s0[$zz_copy_body_s0] == 1\n"
                + "run = CommandListSkinS", section);
            Assert.Contains("if $zz_key_f6 == 0\nif $zz_key_f7 == 1\nif $PoolSkin_body_s1[$zz_copy_body_s1] == 1\n"
                + "run = CommandListSkinS", section);
        }
        // the scoped bind sorts after the routed draws and repeats the game's draw only where nothing skipped it
        Assert.Contains("\nif $zz_skip == 0 && ($zz_bt", SectionOf(ini, "[TextureOverride_Skin_body_Scope]"));
        // the lower level draws inline, and the fold follows both answers' blocks
        string tier = SectionOf(ini, "[TextureOverride_Skin_body_1]");
        int s0 = tier.IndexOf("run = CommandListSkin_body_s0\n", StringComparison.Ordinal);
        int s1 = tier.IndexOf("run = CommandListSkin_body_s1\n", StringComparison.Ordinal);
        int redraw = tier.IndexOf("\nif $zz_skip == 0 && ($zz_bt", StringComparison.Ordinal);
        Assert.True(s0 > 0 && s1 > s0 && redraw > s1, $"s0 {s0}, s1 {s1}, redraw {redraw}");
        Assert.Contains("$zz_skt_body_s0 = 1\n", tier);
        Assert.Contains("if $PoolSkin_body_s1_1[$zz_copy_body_s1] == 1\n", tier);
        // each answer binds its own picture from its own draw list
        string ResourceIn(string list) => Regex.Match(SectionOf(ini, list), @"ps-t\d+ = (Resource_Tex\d+)\n")
            .Groups[1].Value;
        Assert.NotEqual(ResourceIn("[CommandListSkin_body_s0]"), ResourceIn("[CommandListSkin_body_s1]"));
        // and what each position does at both levels, read as the host runs it
        foreach (string hash in new[] { "aaaa1111", "aaaa2222" })
            Assert.Equal(new[] { "0: skipped + body_s0", "1: skipped + body_s1", "2: skipped", "off: drawn" },
                GateWalk.Table(ini, hash, "zz_key_f7", 3, sfx => sfx, "zz_key_f6"));
    }

    // ---- the build ------------------------------------------------------------------------------------

    /// <summary>The body answered in each position of an F7 group as <paramref name="states"/> says: answer A
    /// the cycling donor, B and on a donor of their own, built in <paramref name="mode"/>.</summary>
    private ModBuilder.Result BuildAnswers(BuildEnv env, string[][] states, int extraAnswers = 1,
        BuildMode mode = BuildMode.GpuSkinning, string folder = "answers")
    {
        WriteCyclingDonor();
        var donors = Enumerable.Range(0, extraAnswers).Select(i =>
        {
            string file = $"donor-{(char)('b' + i)}.glb";
            WriteCyclingDonor(file, seed: 31 + i);
            return file;
        }).ToList();
        var r = ReleasedBuild.Build(NewProject(), env, Path.Combine(_root, $"{folder}-{mode}"), zip: false,
            mode: mode, adapted: project => project.Answers(
                new TargetPart { Subject = "Bodyx", Outfit = "BodyxSSR01", RendererSlot = Part }, "F7", donors, states));
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        ModBuilderTests.AssertNoDuplicateSections(ini);
        ModBuilderTests.AssertEveryReferencedFileShips(ini, r.OutDir);
        PostCheckScan.AssertNone(ini);
        return r;
    }

    private static string AnswerOf(string sfx) => Regex.Replace(sfx, @"^bodyx_body", "");

    [Fact]
    public void A_face_with_two_answers_skins_both_under_both_keys_of_each_pass()
    {
        var env = MakeEnv(lod0Shapes: 5, tierShapes: 2);

        var r = BuildAnswers(env, new[] { new[] { "A" }, new[] { "B" } });

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        foreach (var (tail, h) in new[] { ("", Hashes("k0.bundle", Part)), ("_1", Hashes("k1.bundle", Tier)) })
        {
            int tag2 = MigotoEmitter.RetexTag($"{h.Vb2:x8}");
            int tag1 = MigotoEmitter.RetexTag($"{h.Vb1:x8}");
            string Work(string sfx, Func<int, string, string, string, string, int, string> body) =>
                body(tag2, $"PoolSkin_bodyx_body_{sfx}{tail}", $"$zz_copy_bodyx_body_{sfx}",
                    $"Resource_SkinVB0_bodyx_body_{sfx}", $"Resource_SkinData_bodyx_body_{sfx}{tail}", 6);
            string Shaped(int t2, string pool, string copy, string vb0, string skin, int verts) =>
                ShapedPassBody(tag1, t2, pool, copy, vb0, skin, verts);
            // with no blend shape active, and with one: each answer's work under the same test, in turn
            Assert.Equal(new[] { $"[TextureOverride_SkinPass_bodyx_body{tail}]\nhash = {h.Vb0Content:x8}\n"
                + "match_priority = 0\n" + Work("s0", PassBody).TrimEnd('\n') + "\n" + Work("s1", PassBody) },
                SectionsOn(ini, $"{h.Vb0Content:x8}"));
            Assert.Equal(new[] { $"[TextureOverride_SkinPassShaped_bodyx_body{tail}]\nhash = {h.Vb0:x8}\n"
                + "match_priority = 0\n" + Work("s0", Shaped).TrimEnd('\n') + "\n" + Work("s1", Shaped) },
                SectionsOn(ini, $"{h.Vb0:x8}"));
            Assert.Single(SectionsOn(ini, $"{h.Vb1:x8}"));
            Assert.Single(SectionsOn(ini, $"{h.Vb2:x8}"));
        }
        Assert.Equal(new[] { "0: skipped + _s0", "1: skipped + _s1" },
            GateWalk.Table(ini, $"{Hashes("k0.bundle", Part).Ib:x8}", "zz_key_f7", 2, AnswerOf));
        Assert.Contains("(TextureOverride_SkinPassShaped_*)", ini);
    }

    [Fact]
    public void Three_answers_and_a_position_using_none_draw_where_their_positions_place_them()
    {
        var env = MakeEnv();

        var r = BuildAnswers(env, new[] { new[] { "A" }, NoAnswer, new[] { "B" }, new[] { "C" } }, extraAnswers: 2);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        foreach (string hash in new[] { $"{Hashes("k0.bundle", Part).Ib:x8}", $"{Hashes("k1.bundle", Tier).Ib:x8}" })
            Assert.Equal(new[] { "0: skipped + _s0", "1: drawn", "2: skipped + _s2", "3: skipped + _s3" },
                GateWalk.Table(ini, hash, "zz_key_f7", 4, AnswerOf));
        Assert.Equal(3, Regex.Matches(GateWalk.Body(ini, "[TextureOverride_SkinPass_bodyx_body]"),
            @"(?m)^draw = 6, 0$").Count);
        Assert.Equal(new[] { "skinned", "skinned", "skinned" }, RepairData.Read(r.OutDir).Changes.Select(c => c.Route));
        Assert.Empty(r.Warnings);
    }

    /// <summary>A mod holding two answers of one skinned part imports, and the imported project builds again
    /// in either mode by that mode's route, with the same key account.</summary>
    [Theory]
    [InlineData(BuildMode.Compatibility, BuildMode.GpuSkinning)]
    [InlineData(BuildMode.Compatibility, BuildMode.Compatibility)]
    [InlineData(BuildMode.GpuSkinning, BuildMode.GpuSkinning)]
    [InlineData(BuildMode.GpuSkinning, BuildMode.Compatibility)]
    public void Two_answers_of_one_skinned_part_import_and_build_again_in_either_mode(BuildMode first, BuildMode second)
    {
        var env = MakeEnv();
        var built = BuildAnswers(env, new[] { new[] { "A" }, new[] { "B" } }, mode: first, folder: "first");
        string firstIni = File.ReadAllText(Path.Combine(built.OutDir, "mod.ini"));

        var inspection = ModImport.Inspect(built.OutDir, gameFilesRead: true, _temp);
        Assert.Null(inspection.Refusal?.Message);
        using var mod = inspection.Mod!;
        string dest = Path.Combine(_root, $"imported-{first}-{second}");
        var resolver = new LegacyProjectResolver(env);
        ModImport.Materialize(mod, dest, env.BundleContentHash ?? (_ => null), resolver.ResolvePart,
            resolver.RosterSlots, _ => Array.Empty<string>(), includeRepairData: true);
        var imported = AuthoredProjectSerializer.Load(dest);
        Assert.Empty(AuthoredProjectValidator.Errors(imported));
        Assert.Equal(2, imported.EditDefinitions.Count(edit => edit.Kind == EditDefinitionKind.Content));
        // each answer comes back with its own mesh
        var geometry = imported.ProjectAssets.Where(asset => asset.Kind == ProjectAssetKind.Geometry)
            .Select(asset => File.ReadAllBytes(imported.Resolve(asset.File))).ToList();
        Assert.Equal(2, geometry.Count);
        Assert.NotEqual(geometry[0], geometry[1]);

        var plan = AuthoredBuildPlanner.Plan(imported, new ProductionAuthoredBuildBackend(resolver.ResolvePart));
        var rebuilt = ModBuilder.Build(AuthoredBuildExecution.Create(imported, plan), env,
            Path.Combine(_root, $"second-{first}-{second}"), log: null, zip: false, mode: second);

        string ini = File.ReadAllText(Path.Combine(rebuilt.OutDir, "mod.ini"));
        ModBuilderTests.AssertNoDuplicateSections(ini);
        ModBuilderTests.AssertEveryReferencedFileShips(ini, rebuilt.OutDir);
        PostCheckScan.AssertNone(ini);
        Assert.Equal(second == BuildMode.GpuSkinning ? new[] { "skinned", "skinned" } : new[] { "pooled", "pooled" },
            RepairData.Read(rebuilt.OutDir).Changes.Select(change => change.Route));
        Assert.Equal(second == BuildMode.GpuSkinning, AsksForGpuSkinning(rebuilt.OutDir));
        string lod0 = $"{Hashes("k0.bundle", Part).Ib:x8}";
        Assert.Equal(GateWalk.Table(firstIni, lod0, "zz_key_f7", 2, AnswerOf),
            GateWalk.Table(ini, lod0, "zz_key_f7", 2, AnswerOf));
    }
}
