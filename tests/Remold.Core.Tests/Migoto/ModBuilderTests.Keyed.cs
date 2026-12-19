using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Tests.Support;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>
/// One skinned part answered by several replacements that key gates tell apart, built in GPU skinning mode
/// and held against the same project built in compatibility mode, whose pooled route is the reference for
/// which position shows what. Each position's account is read off the part's own draw section
/// (<see cref="GateWalk"/>): whether the game's draw is skipped and which answer draws.
/// </summary>
public partial class ModBuilderTests
{
    private static readonly string[] Neither = Array.Empty<string>();

    /// <summary>The donor files answers B and C replace the body with: the same mesh as answer A's, moved,
    /// so each ships bytes of its own.</summary>
    private string[] WriteAnswerDonors(int count)
    {
        var files = new string[count];
        for (int i = 0; i < count; i++)
        {
            files[i] = $"donor-{(char)('b' + i)}.glb";
            WriteDonorGlb(files[i], centre: new Vector3(0.25f * (i + 1), 0, 0));
        }
        return files;
    }

    /// <summary>The body replaced in each position of an F7 group as <paramref name="states"/> says, built
    /// in <paramref name="mode"/> into a folder of its own; <paramref name="extra"/> shapes the project
    /// further before it is planned.</summary>
    private (ModBuilder.Result Result, string Ini) BuildAnswers(BuildMode mode, string[][] states,
        int extraAnswers = 1, Action<AuthoredProject>? extra = null, string? modKey = null)
    {
        var env = MakeSkinnedEnv();
        var p = NewProject("Answers");
        p.Info.ToggleKey = modKey;
        WriteDonorGlb();
        AddReplaceTarget(p);
        var donors = WriteAnswerDonors(extraAnswers);
        var result = ModBuilder.Build(Authored(p, env, project =>
            {
                project.Answers(Slot("c_vesna01_body_lod0"), "F7", donors, states);
                extra?.Invoke(project);
            }),
            env, Path.Combine(_root, $"answers-{mode}"), zip: false, mode: mode);
        string ini = File.ReadAllText(Path.Combine(result.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        AssertEveryReferencedFileShips(ini, result.OutDir);
        PostCheckScan.AssertNone(ini);
        return (result, ini);
    }

    /// <summary>A replacement's suffix as the answer it is: the position suffix both routes name a part's
    /// several answers by.</summary>
    private static string AnswerOf(string sfx) => Regex.Replace(sfx, @"^vesna_body", "");

    /// <summary>What each position does at the body's full-detail and lower-detail draws.</summary>
    private IReadOnlyList<string> AnswerTable(string ini, int states, string? modVar = null) =>
        GateWalk.Table(ini, SkinnedIb("s0.bundle", "c_vesna01_body_lod0"), "zz_key_f7", states, AnswerOf, modVar)
            .Concat(GateWalk.Table(ini, SkinnedIb("s1.bundle", "c_vesna01_body_lod1"), "zz_key_f7", states,
                AnswerOf, modVar).Select(row => "lod1 " + row))
            .ToList();

    public static IEnumerable<object[]> AnswerShapes() => new[]
    {
        new object[] { "two positions", new[] { new[] { "A" }, new[] { "B" } }, 1, null! },
        new object[] { "three answers", new[] { new[] { "A" }, new[] { "B" }, new[] { "C" } }, 2, null! },
        new object[] { "a position using neither", new[] { new[] { "A" }, new[] { "B" }, Neither }, 1, null! },
        new object[] { "starting with neither", new[] { Neither, new[] { "A" }, new[] { "B" } }, 1, null! },
        new object[] { "a hiding position", new[] { new[] { "A" }, new[] { "B" }, new[] { "hide" } }, 1, null! },
        new object[] { "an answer in two positions",
            new[] { new[] { "A" }, new[] { "B" }, new[] { "A" }, Neither }, 1, null! },
        new object[] { "the whole-mod key", new[] { new[] { "A" }, new[] { "B" } }, 1, "F6" },
    };

    /// <summary>Which position shows what, read off the draw sections both modes build for the same project:
    /// the game's draw is skipped exactly where an answer or a hide stands, and the answer standing there is
    /// the one that draws.</summary>
    [Theory]
    [MemberData(nameof(AnswerShapes))]
    public void Several_answers_of_one_skinned_part_show_in_the_positions_the_pooled_route_shows_them(
        string shape, string[][] states, int extraAnswers, string? modKey)
    {
        var gpu = BuildAnswers(BuildMode.GpuSkinning, states, extraAnswers, modKey: modKey);
        var compatibility = BuildAnswers(BuildMode.Compatibility, states, extraAnswers, modKey: modKey);
        string? modVar = modKey is null ? null : ModKeys.VariableFor(modKey);

        var expected = AnswerTable(compatibility.Ini, states.Length, modVar);
        var actual = AnswerTable(gpu.Ini, states.Length, modVar);

        Assert.True(expected.SequenceEqual(actual), $"{shape}\ncompatibility:\n{string.Join("\n", expected)}\n"
            + $"GPU skinning:\n{string.Join("\n", actual)}");
        // and that account is the one the positions ask for, not merely the same in both
        for (int s = 0; s < states.Length; s++)
        {
            string answer = states[s] switch
            {
                [] => "drawn",
                ["hide"] => "skipped",
                [var one] => $"skipped + {AnswerSuffix(states, one)}",
                _ => throw new InvalidOperationException(),
            };
            Assert.Equal($"{s}: {answer}", actual[s]);
        }
        if (modVar is not null) Assert.Equal("off: drawn", actual[states.Length]);
    }

    /// <summary>The position suffix the build names answer <paramref name="letter"/> by: the positions it
    /// stands in.</summary>
    private static string AnswerSuffix(string[][] states, string letter) =>
        "_s" + string.Join("_", Enumerable.Range(0, states.Length).Where(s => states[s].Contains(letter)));

    [Fact]
    public void Each_answer_of_one_skinned_part_ships_its_own_donor_and_pools_and_is_skinned_at_every_pass()
    {
        var (r, ini) = BuildAnswers(BuildMode.GpuSkinning, new[] { new[] { "A" }, new[] { "B" } });

        foreach (string sfx in new[] { "vesna_body_s0", "vesna_body_s1" })
        {
            foreach (string file in new[] { "skin_vb0", "skin_vb1", "skin_ib", "skin_data" })
                Assert.True(File.Exists(Path.Combine(r.OutDir, $"{file}_{sfx}.buf")), $"{file}_{sfx}.buf");
            Assert.True(File.Exists(Path.Combine(r.OutDir, $"skin_data_{sfx}_1.buf")));
            Assert.Contains($"[PoolSkin_{sfx}]\n", ini);
            Assert.Contains($"[PoolSkin_{sfx}_1]\n", ini);
            Assert.Contains($"[CommandListSkin_{sfx}]\n", ini);
        }
        // the two donors are not one mesh shipped twice
        Assert.NotEqual(File.ReadAllBytes(Path.Combine(r.OutDir, "skin_vb0_vesna_body_s0.buf")),
            File.ReadAllBytes(Path.Combine(r.OutDir, "skin_vb0_vesna_body_s1.buf")));
        // one pass section per level, skinning each answer into its own pool, ungated by the key
        foreach (string tail in new[] { "", "_1" })
        {
            string pass = GateWalk.Body(ini, $"[TextureOverride_SkinPass_vesna_body{tail}]");
            Assert.Equal(2, Regex.Matches(pass, @"(?m)^draw = 6, 0$").Count);
            Assert.Contains($"so0 = ref PoolSkin_vesna_body_s0{tail}[$zz_copy_vesna_body_s0]\n", pass);
            Assert.Contains($"so0 = ref PoolSkin_vesna_body_s1{tail}[$zz_copy_vesna_body_s1]\n", pass);
            Assert.DoesNotContain("zz_key", pass);
            Assert.DoesNotContain($"[TextureOverride_SkinPass_vesna_body_s0{tail}]", ini);
        }
        // one draw section per level, which binds each answer's copy key and draws the one its key stands on
        foreach (var (tail, level) in new[] { ("", 0), ("_1", 1) })
        {
            string draw = GateWalk.Body(ini, $"[TextureOverride_Skin_vesna_body{tail}]");
            Assert.StartsWith($"hash = {SkinnedIb(tail.Length == 0 ? "s0.bundle" : "s1.bundle", tail.Length == 0 ? "c_vesna01_body_lod0" : "c_vesna01_body_lod1")}\n"
                + "match_priority = 0\n"
                + $"$zz_copy_vesna_body_s0 = @vb0\n$zz_skt_vesna_body_s0 = {level}\n"
                + $"$zz_copy_vesna_body_s1 = @vb0\n$zz_skt_vesna_body_s1 = {level}\n"
                + $"if $zz_key_f7 == 0\nif $PoolSkin_vesna_body_s0{tail}[$zz_copy_vesna_body_s0] == 1\n"
                + "handling = skip\nrun = CommandListSkin_vesna_body_s0\nendif\nendif\n"
                + $"if $zz_key_f7 == 1\nif $PoolSkin_vesna_body_s1{tail}[$zz_copy_vesna_body_s1] == 1\n"
                + "handling = skip\nrun = CommandListSkin_vesna_body_s1\nendif\nendif\n", draw);
        }
        // the record names each answer's own route and files
        var repair = RepairData.Read(r.OutDir);
        Assert.Equal(new[] { "skinned", "skinned" }, repair.Changes.Select(change => change.Route));
        Assert.Equal(new[] { "vesna_body_s0", "vesna_body_s1" },
            repair.Changes.Select(change => change.Suffix).OrderBy(s => s, StringComparer.Ordinal));
        Assert.Empty(r.Warnings);
    }

    /// <summary>The key's own declarations — its cycle, its persistence and a position's shortcut — are the
    /// build's, not a route's, so both modes declare them alike.</summary>
    [Fact]
    public void Several_answers_keep_the_keys_persistence_and_shortcuts_the_pooled_route_declares()
    {
        void Shape(AuthoredProject project)
        {
            var group = project.KeyGroups.Single();
            group.Persist = true;
            group.States[1].Shortcut = "CTRL F9";
        }
        var gpu = BuildAnswers(BuildMode.GpuSkinning, new[] { new[] { "A" }, new[] { "B" } }, extra: Shape);
        var compatibility = BuildAnswers(BuildMode.Compatibility, new[] { new[] { "A" }, new[] { "B" } },
            extra: Shape);

        static IEnumerable<string> KeySections(string ini) => Regex.Split(ini, @"(?m)(?=^\[)")
            .Where(s => s.StartsWith("[Key", StringComparison.Ordinal)
                || s.StartsWith("[CommandListKey", StringComparison.Ordinal));
        Assert.Equal(KeySections(compatibility.Ini), KeySections(gpu.Ini));
        Assert.Contains("global persist $zz_key_f7 = 0\n", gpu.Ini);
        Assert.Contains("[Key_zz_key_ctrl_f9]\nkey = CTRL F9\n", gpu.Ini);
        // the shortcut's position draws its own answer
        var vars = GateWalk.At(gpu.Ini, "zz_key_f7", 0);
        GateWalk.Walk(GateWalk.Body(gpu.Ini, "[CommandListKey_zz_key_ctrl_f9]"), vars);
        Assert.Equal(new[] { "vesna_body_s1" },
            GateWalk.Walk(GateWalk.OwnerOn(gpu.Ini, SkinnedIb("s0.bundle", "c_vesna01_body_lod0")), vars).Drawn);
    }

    /// <summary>Each answer binds its own pictures, from its own draw list, and only while it draws.</summary>
    [Theory]
    [InlineData(BuildMode.GpuSkinning)]
    [InlineData(BuildMode.Automatic)]
    public void Two_answers_of_one_skinned_part_each_bind_their_own_pictures(BuildMode mode)
    {
        using (var img = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(8, 8,
                   new SixLabors.ImageSharp.PixelFormats.Rgba32(200, 100, 50, 255)))
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(img, Path.Combine(_proj, "a_base.png"));
        using (var img = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(8, 8,
                   new SixLabors.ImageSharp.PixelFormats.Rgba32(20, 210, 90, 255)))
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(img, Path.Combine(_proj, "b_base.png"));
        var env = MakeSkinnedEnv();
        var p = NewProject("Pictures");
        WriteDonorGlb();
        AddReplaceTarget(p, textures: new List<SubmeshTextures> { new() { Submesh = 0, Albedo = "a_base.png" } });
        var donors = WriteAnswerDonors(1);

        var r = ModBuilder.Build(Authored(p, env, project =>
        {
            project.Answers(Slot("c_vesna01_body_lod0"), "F7", donors, new[] { "A" }, new[] { "B" });
            // answer B's own picture in place of A's
            var asset = project.ProjectAssets.Single(a => a.File == "a_base.png");
            project.ProjectAssets.Add(new ProjectAsset
            {
                Id = "picture-b", Kind = asset.Kind, Label = "Picture B", File = "b_base.png",
            });
            foreach (var binding in project.EditDefinitions.Single(e => e.Id == "edit-answer-b").Bindings
                         .Where(b => b.ProjectAssetId == asset.Id))
                binding.ProjectAssetId = "picture-b";
        }), env, _out, zip: false, mode: mode);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        string prefix = mode == BuildMode.Automatic ? "gpu_" : "";
        if (mode == BuildMode.Automatic)
            ini += File.ReadAllText(Path.Combine(r.OutDir, DualSkinning.GpuFolder, "gpu.ini"));
        AssertNoDuplicateSections(ini);
        AssertEveryReferencedFileShips(ini, r.OutDir);
        Assert.Equal(2, Directory.GetFiles(r.OutDir, "donor_*.dds").Length);
        string ResourceIn(string list) => Regex.Match(GateWalk.Body(ini, list), @"ps-t\d+ = (Resource_Tex\d+)\n")
            .Groups[1].Value;
        string a = ResourceIn($"[CommandListSkin_{prefix}vesna_body_s0]"), b = ResourceIn($"[CommandListSkin_{prefix}vesna_body_s1]");
        Assert.NotEqual("", a);
        Assert.NotEqual(a, b);
        Assert.NotEqual(File.ReadAllBytes(Path.Combine(r.OutDir, ResourceFile(ini, a))),
            File.ReadAllBytes(Path.Combine(r.OutDir, ResourceFile(ini, b))));
    }

    /// <summary>Two answers of one part that no key gate tells apart cannot both show, and the plan refuses
    /// them by name before either route is chosen, in both modes alike: both always on, or each in a key
    /// group of its own, whose positions can stand together. One position holding both is not a project the
    /// model admits at all.</summary>
    [Theory]
    [InlineData(BuildMode.GpuSkinning, "both always on")]
    [InlineData(BuildMode.Compatibility, "both always on")]
    [InlineData(BuildMode.GpuSkinning, "two key groups")]
    [InlineData(BuildMode.Compatibility, "two key groups")]
    public void Two_answers_of_one_part_no_key_tells_apart_are_refused_naming_the_part_and_both(BuildMode mode,
        string shape)
    {
        var env = MakeSkinnedEnv();
        var p = NewProject("Together");
        WriteDonorGlb();
        AddReplaceTarget(p);
        var donors = WriteAnswerDonors(1);
        var resolver = new LegacyProjectResolver(env);
        var project = LegacyProjectAdapter.Adapt(p, resolver.ResolvePart).Project;
        project.RootDir = _proj;
        var group = project.Answers(Slot("c_vesna01_body_lod0"), "F7", donors, new[] { "A" }, new[] { "B" });
        string first = group.States[0].ActiveEditIds.Single();
        if (shape == "both always on")
        {
            project.KeyGroups.Remove(group);
            project.Always.Add(first);
            project.Always.Add("edit-answer-b");
        }
        else
        {
            group.States[1].ActiveEditIds.Clear();
            project.KeyGroups.Add(new KeyGroup
            {
                Id = "key-0002", Key = "F8",
                States = new List<KeyGroupState>
                {
                    new() { Id = "state-0001", ActiveEditIds = new List<string> { "edit-answer-b" } },
                    new() { Id = "state-0002", ActiveEditIds = new List<string>() },
                },
            });
        }
        Assert.Empty(AuthoredProjectValidator.Errors(project));

        var plan = AuthoredBuildPlanner.Plan(project, new ProductionAuthoredBuildBackend(resolver.ResolvePart));

        Assert.False(plan.CanBuild);
        var together = CatalogShape.Of(CoreStrings.PlanActiveTogether(CatalogShape.Any, CatalogShape.Any,
            CatalogShape.Any, CatalogShape.Any, CatalogShape.Any));
        string conflict = Assert.Single(plan.Conflicts, line => together.IsMatch(line));
        Assert.Contains("Answer A", conflict);
        Assert.Contains("Answer B", conflict);
        Assert.Contains(AuthoredBuildPlanner.ShownPartName(Slot("c_vesna01_body_lod0")), conflict);
        // every other line the plan blocks on is catalogued as well
        Assert.All(plan.Conflicts.Where(line => line != conflict), line => Assert.Matches(CatalogShape.Of(
            CoreStrings.PlanMeshReplacementsAtOnce(CatalogShape.Any, CatalogShape.Any)), line));
        var refusal = Assert.Throws<AuthoredRefusalException>(() =>
            ModBuilder.Build(AuthoredBuildExecution.Create(project, plan), env, _out, zip: false, mode: mode));
        Assert.Equal(CoreStrings.BuildNotReady, refusal.Message);
    }

    /// <summary>One position holding two answers of one part is not a project at all: the model says a
    /// position places one content edit per part.</summary>
    [Fact]
    public void One_position_holding_two_answers_of_one_part_is_not_a_valid_project()
    {
        var env = MakeSkinnedEnv();
        var p = NewProject("OnePosition");
        WriteDonorGlb();
        AddReplaceTarget(p);
        var donors = WriteAnswerDonors(1);
        var project = LegacyProjectAdapter.Adapt(p, new LegacyProjectResolver(env).ResolvePart).Project;

        project.Answers(Slot("c_vesna01_body_lod0"), "F7", donors, new[] { "A", "B" }, Neither);

        Assert.Contains(AuthoredProjectValidator.Errors(project), error => error.Contains("places content edits"));
    }
}
