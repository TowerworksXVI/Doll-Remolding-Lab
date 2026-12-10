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
/// One part the game does not skin, answered by several replacements that key gates tell apart. The part's
/// one section per draw chooses among them by the same gates a skinned part's and a pooled part's sections
/// read, in both build modes alike.
/// </summary>
public partial class RigidReplaceTests
{
    private static readonly string[] Neither = Array.Empty<string>();

    /// <summary>The frame replaced in each position of an F7 group as <paramref name="states"/> says, built in
    /// <paramref name="mode"/> into a folder of its own. Answers past A replace it with donors of their own
    /// geometry.</summary>
    private (ModBuilder.Result Result, string Ini) BuildAnswers(BuildEnv env, BuildMode mode, string[][] states,
        int extraAnswers = 1, string? modKey = null, string folder = "answers")
    {
        var p = NewProject("Answers");
        p.Info.ToggleKey = modKey;
        WriteDonorGlb();
        AddReplaceTarget(p);
        var donors = Enumerable.Range(0, extraAnswers).Select(i =>
        {
            string file = $"donor-{(char)('b' + i)}.glb";
            WriteDonorGlb(file, seed: 31 + i);
            return file;
        }).ToList();
        var result = ReleasedBuild.Build(p, env, Path.Combine(_root, $"{folder}-{mode}"), zip: false, mode: mode,
            adapted: project => project.Answers(FrameTarget, "F7", donors, states));
        string ini = File.ReadAllText(Path.Combine(result.OutDir, "mod.ini"));
        ModBuilderTests.AssertNoDuplicateSections(ini);
        ModBuilderTests.AssertEveryReferencedFileShips(ini, result.OutDir);
        PostCheckScan.AssertNone(ini);
        return (result, ini);
    }

    private TargetPart FrameTarget => new() { Subject = "Crate", Outfit = "CrateMk2", RendererSlot = Part };

    private static string AnswerOf(string sfx) => Regex.Replace(sfx, @"^crate_frame", "");

    public static IEnumerable<object[]> AnswerShapes() => new[]
    {
        new object[] { new[] { new[] { "A" }, new[] { "B" } }, 1, null! },
        new object[] { new[] { new[] { "A" }, new[] { "B" }, new[] { "C" } }, 2, null! },
        new object[] { new[] { new[] { "A" }, new[] { "B" }, Neither }, 1, null! },
        new object[] { new[] { Neither, new[] { "A" }, new[] { "B" } }, 1, null! },
        new object[] { new[] { new[] { "A" }, new[] { "B" }, new[] { "hide" } }, 1, null! },
        new object[] { new[] { new[] { "A" }, new[] { "B" }, new[] { "A" }, Neither }, 1, null! },
        new object[] { new[] { new[] { "A" }, new[] { "B" } }, 1, "F6" },
    };

    /// <summary>In every position, at both detail levels: the game's draw is skipped exactly where an answer
    /// or a hide stands, and the answer standing there is the one that draws. With the mod's own key off,
    /// nothing is touched. A mod whose replacements are all of parts the game does not skin builds the same
    /// in both modes.</summary>
    [Theory]
    [MemberData(nameof(AnswerShapes))]
    public void Several_answers_of_one_unskinned_part_show_in_the_positions_that_place_them(string[][] states,
        int extraAnswers, string? modKey)
    {
        var env = MakeEnv(out string lod0Hash, out string lod1Hash, skinWidth: 0);
        var gpu = BuildAnswers(env, BuildMode.GpuSkinning, states, extraAnswers, modKey);
        var compatibility = BuildAnswers(env, BuildMode.Compatibility, states, extraAnswers, modKey);
        string? modVar = modKey is null ? null : ModKeys.VariableFor(modKey);

        foreach (string hash in new[] { lod0Hash, lod1Hash })
        {
            var table = GateWalk.Table(gpu.Ini, hash, "zz_key_f7", states.Length, AnswerOf, modVar);
            for (int s = 0; s < states.Length; s++)
                Assert.Equal($"{s}: " + (states[s] switch
                {
                    [] => "drawn",
                    ["hide"] => "skipped",
                    [var one] => "skipped + _s" + string.Join("_",
                        Enumerable.Range(0, states.Length).Where(k => states[k].Contains(one))),
                    _ => throw new InvalidOperationException(),
                }), table[s]);
            if (modVar is not null) Assert.Equal("off: drawn", table[^1]);
        }
        Assert.Equal(gpu.Ini, compatibility.Ini);
        Assert.Equal("rigid", Assert.Single(RepairData.Read(gpu.Result.OutDir).Changes
            .Select(change => change.Route).Distinct()));
    }

    [Fact]
    public void Each_answer_of_one_unskinned_part_ships_its_own_donor_and_one_section_per_draw_chooses()
    {
        var env = MakeEnv(out string lod0Hash, out string lod1Hash, skinWidth: 0);
        var (r, ini) = BuildAnswers(env, BuildMode.GpuSkinning, new[] { new[] { "A" }, new[] { "B" } });

        foreach (string sfx in new[] { "crate_frame_s0", "crate_frame_s1" })
        {
            foreach (string file in new[] { "rigid_vb0", "rigid_ib" })
                Assert.True(File.Exists(Path.Combine(r.OutDir, $"{file}_{sfx}.buf")), $"{file}_{sfx}.buf");
            Assert.Contains($"[CommandListRigid_{sfx}]\n", ini);
        }
        Assert.NotEqual(File.ReadAllBytes(Path.Combine(r.OutDir, "rigid_vb0_crate_frame_s0.buf")),
            File.ReadAllBytes(Path.Combine(r.OutDir, "rigid_vb0_crate_frame_s1.buf")));
        foreach (var (name, hash) in new[] { ("crate_frame", lod0Hash), ("crate_frame_1", lod1Hash) })
        {
            Assert.Equal($"[TextureOverride_Rigid_{name}]\nhash = {hash}\nmatch_priority = 0\n"
                + "if $zz_key_f7 == 0\nhandling = skip\nrun = CommandListRigid_crate_frame_s0\nendif\n"
                + "if $zz_key_f7 == 1\nhandling = skip\nrun = CommandListRigid_crate_frame_s1\nendif\n",
                GateWalk.OwnerOn(ini, hash).TrimEnd('\n') + "\n");
        }
        Assert.DoesNotContain("[TextureOverride_Rigid_crate_frame_s0", ini);
        Assert.Empty(r.Warnings);
    }

    /// <summary>A detail level whose donor ranges are routed per submesh: each answer's routed draw stands
    /// under its own gate in the one routed section per draw shape.</summary>
    [Fact]
    public void Two_answers_routed_per_submesh_share_the_routed_sections_each_under_its_own_gate()
    {
        var env = MakeEnv(out string lod0Hash, out string lod1Hash, tierOrdersTwoMaterialsItsOwnWay: true);
        var (_, ini) = BuildAnswers(env, BuildMode.GpuSkinning, new[] { new[] { "A" }, new[] { "B" } });

        var routed = Regex.Split(ini, @"(?m)(?=^\[)")
            .Where(s => s.Contains($"\nhash = {lod1Hash}\n", StringComparison.Ordinal)
                && s.Contains("\nmatch_first_index", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(routed);
        foreach (string section in routed)
        {
            Assert.StartsWith("[TextureOverride_Rigid_crate_frame_1_Draw", section);
            int s0 = section.IndexOf("if $zz_key_f7 == 0\nrun = CommandListRigidS", StringComparison.Ordinal);
            int s1 = section.IndexOf("if $zz_key_f7 == 1\nrun = CommandListRigidS", StringComparison.Ordinal);
            Assert.True(s0 >= 0 && s1 > s0, section);
            Assert.Contains("_crate_frame_s0\nendif\n", section);
            Assert.Contains("_crate_frame_s1\nendif\n", section);
        }
        foreach (int s in new[] { 0, 1 })
            Assert.Contains($"skipped + _s{s}", GateWalk.Table(ini, lod1Hash, "zz_key_f7", 2, AnswerOf)[s]);
    }

    /// <summary>A mod holding two answers of one part the game does not skin imports, and the imported
    /// project builds again to the same files, in either mode.</summary>
    [Theory]
    [InlineData(BuildMode.GpuSkinning)]
    [InlineData(BuildMode.Compatibility)]
    public void Two_answers_of_one_unskinned_part_import_and_build_again(BuildMode mode)
    {
        var env = MakeEnv(out _, out _, skinWidth: 0);
        var (first, firstIni) = BuildAnswers(env, mode, new[] { new[] { "A" }, new[] { "B" } }, folder: "first");
        string temp = Path.Combine(_root, "temp");
        Directory.CreateDirectory(temp);

        var inspection = ModImport.Inspect(first.OutDir, gameFilesRead: true, temp);
        Assert.Null(inspection.Refusal?.Message);
        using var mod = inspection.Mod!;
        string dest = Path.Combine(_root, $"imported-{mode}");
        var resolver = new LegacyProjectResolver(env);
        ModImport.Materialize(mod, dest, env.BundleContentHash ?? (_ => null), resolver.ResolvePart,
            resolver.RosterSlots, _ => Array.Empty<string>(), includeRepairData: true);
        var imported = AuthoredProjectSerializer.Load(dest);
        Assert.Empty(AuthoredProjectValidator.Errors(imported));
        Assert.Equal(2, imported.EditDefinitions.Count(edit => edit.Kind == EditDefinitionKind.Content));
        Assert.Equal(2, Assert.Single(imported.KeyGroups).States.Count);

        var plan = AuthoredBuildPlanner.Plan(imported, new ProductionAuthoredBuildBackend(resolver.ResolvePart));
        var second = ModBuilder.Build(AuthoredBuildExecution.Create(imported, plan), env,
            Path.Combine(_root, $"second-{mode}"), log: null, zip: false, mode: mode);

        foreach (string file in new[] { "rigid_vb0_crate_frame_s0.buf", "rigid_vb0_crate_frame_s1.buf",
                     "rigid_ib_crate_frame_s0.buf", "rigid_ib_crate_frame_s1.buf" })
            Assert.Equal(File.ReadAllBytes(Path.Combine(first.OutDir, file)),
                File.ReadAllBytes(Path.Combine(second.OutDir, file)));
        string secondIni = File.ReadAllText(Path.Combine(second.OutDir, "mod.ini"));
        PostCheckScan.AssertNone(secondIni);
        string lod0 = Regex.Match(firstIni, @"\[TextureOverride_Rigid_crate_frame\]\nhash = (\w+)\n").Groups[1].Value;
        Assert.Equal(GateWalk.Table(firstIni, lod0, "zz_key_f7", 2, AnswerOf),
            GateWalk.Table(secondIni, lod0, "zz_key_f7", 2, AnswerOf));
    }
}
