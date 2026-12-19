using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Remold.Core;
using Remold.Core.Export;
using Remold.Core.Materials;
using Remold.Core.Mesh;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Skeleton;
using Remold.Core.Tests.Support;
using Bc7Encoder = Remold.Core.Textures.Bc7Encoder;
using Remold.Core.Workbench;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>The same fixtures built in compatibility mode, release 0.5's route: a Replace of a skinned
/// part goes through palette recovery. A test named <c>_in_compatibility_mode</c> pins compatibility mode's
/// account of a case the GPU-skinning test of the same name pins for the default mode.</summary>
public partial class ModBuilderTests
{
    [Fact]
    public void Effect_disables_share_numeric_patch_gates_and_restore_draw_resources_in_compatibility_mode()
    {
        var env = WithExactIdentities(MakeSkinnedEnv());
        var legacy = NewProject("Material effects");
        WriteDonorGlb();
        AddReplaceTarget(legacy);
        var resolver = new LegacyProjectResolver(env);
        var adaptation = LegacyProjectAdapter.Adapt(legacy, resolver.ResolvePart);
        Assert.True(adaptation.Report.CanSave);
        var session = new AuthoredEditSession(adaptation.Project);
        session.SetRootDir(_proj);
        var target = Slot("c_vesna01_body_lod0");
        string edit = session.Snapshot().EditDefinitions.Single().Id;
        string valueSlot = session.EnsureMaterialValueSlot(target, 0,
            MaterialValueSemantics.UseGiFlatten, resolver.ResolvePart);
        session.ChooseMaterialValue(edit, valueSlot, "0");
        string dormantValue = session.EnsureMaterialValueSlot(target, 0,
            "_DetailAlbedoIntensity", resolver.ResolvePart);
        session.ChooseMaterialValue(edit, dormantValue, "0.75");
        string dormantSource = session.EnsureMaterialValueSlot(target, 0,
            "_DetailNormalIntensity", resolver.ResolvePart);
        string sourceEdit = session.DuplicateEdit(edit);
        session.ChooseMaterialValue(sourceEdit, dormantSource, "0.6");
        session.ChooseSourceSlot(edit, dormantSource, dormantSource, sourceEdit);
        string unusedValue = session.EnsureMaterialValueSlot(target, 0,
            "_DetailRMIntensity", resolver.ResolvePart);
        session.ChooseMaterialValue(sourceEdit, unusedValue, "0.9");
        var project = session.Snapshot();
        project.EditDefinitions.Single(candidate => candidate.Id == edit).DisabledMaterialEffects = new()
        {
            new DisabledMaterialEffect(0, "detail"), new DisabledMaterialEffect(0, "outline"),
        };
        const string colorHash = "0123456789abcdef", outlineHash = "123456789abcdef0";
        var programs = new[]
        {
            new MaterialEffectOperation("detail", new[] { colorHash },
                new[] { new MaterialEffectBufferPatch(2, 592, new[]
                { new MaterialPatchWrite("_DetailAlbedoIntensity", 568, 0) }) },
                new[] { new MaterialEffectTexture(4, 1, 0, 0, 1) }),
            new MaterialEffectOperation("outline", new[] { outlineHash }, Array.Empty<MaterialEffectBufferPatch>(),
                Array.Empty<MaterialEffectTexture>(), true),
        };
        var backend = new ProductionAuthoredBuildBackend(resolver.ResolvePart, _ =>
            new MaterialRenderEvidence("material-family", new[] { colorHash },
                MaterialValueCatalog.UnityPerMaterial592, new[]
                {
                    new BuildMaterialValueField(MaterialValueSemantics.UseGiFlatten, 2, 492,
                        "the reflected field matches the material buffer"),
                }, "exact material program"), effectEvidence: _ => programs);
        var plan = AuthoredBuildPlanner.Plan(project, backend);
        Assert.True(plan.CanBuild, string.Join("; ", plan.Conflicts.Concat(plan.Diagnostics)));
        Assert.Equal(2, plan.RuntimeEmissions.Count(emission => emission.Emission.Kind == BuildEmissionKind.MaterialEffect));

        var result = ModBuilder.Build(AuthoredBuildExecution.Create(project, plan), env, _out, zip: false,
            mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(result.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        Assert.Equal(1, CountOf(ini, "[ShaderOverride_MaterialPass_" + colorHash + "]"));
        Assert.Contains("hash = " + colorHash + "\nfilter_index = 12486895", ini);
        const int outlineFilter = 4_790_320;
        Assert.Contains("hash = " + outlineHash + "\nfilter_index = " + outlineFilter, ini);
        string draw = IniSection(ini, "[CommandListDraw_vesna_body]");
        string color = "vesna_body_s0_c1";
        string outline = "vesna_body_s0_c0";
        Assert.Contains($"if $zz_material_ps_{outline} != {outlineFilter}", draw);
        Assert.Contains($"run = CustomShader_MaterialPatch_{color}\n", draw);
        Assert.Contains($"Resource_MaterialDraw_{color} = copy Resource_MaterialTarget_{color}\n", draw);
        Assert.Contains($"Resource_MaterialTextureSave_{color}_4 = ref ps-t4", draw);
        Assert.Contains($"ps-t4 = ref Resource_MaterialTextureSave_{color}_4", draw);
        Assert.Contains($"ps-cb2 = Resource_MaterialSource_{color}", draw);
        Assert.True(draw.IndexOf($"ps-t4 = Resource_MaterialTexture_{color}_4", StringComparison.Ordinal)
            < draw.IndexOf("drawindexed", StringComparison.Ordinal));
        Assert.True(draw.IndexOf("drawindexed", StringComparison.Ordinal)
            < draw.IndexOf($"ps-t4 = ref Resource_MaterialTextureSave_{color}_4", StringComparison.Ordinal));
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, File.ReadAllBytes(Path.Combine(result.OutDir,
            "effect_neutral_1001.dds"))[^4..]);
        Assert.Contains("    if (e == 35u) { v.z = 0x00000000u; }\n",
            File.ReadAllText(Path.Combine(result.OutDir, "generated", $"material_pass_{color}.hlsl")));
        Assert.DoesNotContain("cs-u0", ini);

        var repair = RepairData.Read(result.OutDir);
        var intent = Assert.Single(repair.Changes).Intent!;
        Assert.Equal(new[] { "detail", "outline" },
            intent.DisabledMaterialEffects!.Select(effect => effect.EffectId));
        Assert.DoesNotContain(intent.Bindings, binding => binding.Semantic?.StartsWith("effect:") == true);
        var retainedValue = Assert.Single(intent.Bindings, binding => binding.SlotId == dormantValue);
        Assert.Equal("inactive", retainedValue.EffectiveKind);
        Assert.Empty(retainedValue.EmissionIds);
        Assert.Equal("0.75", repair.IntentAssets!.Single(asset =>
            asset.Id == retainedValue.RequestedProjectAssetId).Value!.Value);
        var retainedSource = Assert.Single(intent.Bindings, binding => binding.SlotId == dormantSource);
        Assert.Equal("source_slot", retainedSource.RequestedKind);
        Assert.Equal(dormantSource, retainedSource.RequestedSourceSlot!.SlotId);
        Assert.Equal(sourceEdit, retainedSource.RequestedSourceSlot.EditDefinitionId);
        var sourceIdentity = Assert.Single(intent.RetainedMaterialSources!);
        Assert.Equal(dormantSource, sourceIdentity.AuthoredSlot!.Id);
        Assert.Equal("_DetailNormalIntensity", sourceIdentity.AuthoredSlot.Semantic);
        Assert.Equal(target.RendererSlot, sourceIdentity.AuthoredSlot.Part.RendererSlot);
        Assert.Equal(project.TargetSlots.Single(slot => slot.Id == dormantSource).Material!.PathId,
            sourceIdentity.AuthoredSlot.Material!.PathId);
        Assert.Equal("0.6", repair.IntentAssets!.Single(asset =>
            asset.Id == sourceIdentity.AuthoredBinding!.ProjectAssetId).Value!.Value);
        Assert.DoesNotContain(repair.IntentAssets!, asset => asset.Value?.Value == "0.9");
    }

    /// <summary>THE acceptance specimen for a part answered three ways: its replacement at position 0, the
    /// game's own at position 1, nothing at position 2. Every suppression the part takes is gated on the
    /// position that asks for it — the replacement's own skip where the donor draws, the hide's skip where
    /// the part is off screen — and position 1 is left alone, which is what makes the vanilla draw come
    /// back. Held at the part's lod0 AND at a tier, because LOD choice is not distance-only: a tier the
    /// hide missed would put the part back the moment the renderer picked it.</summary>
    [Fact]
    public void A_part_answered_three_ways_is_suppressed_only_in_the_positions_that_ask_in_compatibility_mode()
    {
        var env = WithExactIdentities(MakeSkinnedEnv());
        var p = NewProject("ThreeWays");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ModBuilder.Build(Authored(p, env,
                project => LongCycle(project, Slot("c_vesna01_body_lod0"), "F7")),
            env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        // the key cycles three positions and launches at the first
        Assert.Contains("global $zz_key_f7 = 0\n", ini);
        Assert.Contains("if $zz_key_f7 == 3\n", ini);
        foreach (string section in new[]
                 {
                     "[TextureOverride_Cap_vesna_body]", "[TextureOverride_Cap_vesna_body_lod1]",
                 })
        {
            var guards = SkipGuards(SectionBody(ini, section));
            Assert.Equal(2, guards.Count);
            // the replacement's own: the vanilla draw steps aside exactly where the donor draws
            Assert.Contains(guards, g => g.Contains("if $zz_key_f7 == 0"));
            // and the hide's: off screen in position 2, and nowhere else
            Assert.Contains(guards, g => g.Contains("if $zz_key_f7 == 2"));
            Assert.DoesNotContain(guards, g => g.Length == 0);
            Assert.DoesNotContain(guards, g => g.Contains("if $zz_key_f7 == 1"));
        }
    }

    /// <summary>A released project's starts-off key, adapted. The key launches where its group's first
    /// position is and the change answers the SECOND, so the mod ships with the change off and the first
    /// press turns it on — the launch the released registry recorded, said by position rather than by a
    /// flag beside it.</summary>
    [Fact]
    public void A_released_starts_off_key_keeps_its_launch_through_the_adapter_in_compatibility_mode()
    {
        var env = MakeSkinnedEnv();
        var p = NewProject("ReleasedStartsOff");
        WriteDonorGlb();
        AddReplaceTarget(p);
        p.SetChangeKey("Vesna", "VesnaSSR01", "c_vesna01_body_lod0", EditVerbs.Replace, "F7",
            startsOff: true);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        Assert.Contains("global $zz_key_f7 = 0\n", ini);
        // two positions, stepped and wrapped the one way every key is
        Assert.Contains("$zz_key_f7 = $zz_key_f7 + 1\nif $zz_key_f7 == 2\n$zz_key_f7 = 0\nendif\n", ini);
        // and the content answers the position the launch is NOT in
        var guards = SkipGuards(SectionBody(ini, "[TextureOverride_Cap_vesna_body]"));
        Assert.Equal(new[] { "if $zz_key_f7 == 1" }, Assert.Single(guards));
        Assert.Contains("if $zz_key_f7 == 1\n", SectionBody(ini, "[TextureOverride_Cap_vesna_body]"));
    }

    /// <summary>One change answering TWO positions of a three-position group, with a geometry replacement
    /// for content. The two positions are one work item — one pipeline, one payload, one draw chain — and
    /// what stands in for a position term in its gate is the content flag, raised in each of the two
    /// positions by the same recompute the hider flags use. The plan layer proves the flag is minted and
    /// the emitter proves it is rendered; this is the builder in between.</summary>
    [Fact]
    public void A_replacement_answering_two_positions_ships_once_under_its_content_flag_in_compatibility_mode()
    {
        var env = WithExactIdentities(MakeSkinnedEnv(poolMate: true));
        var p = NewProject("ShownReplace");
        WriteDonorGlb(bones: MateBones);
        AddReplaceTarget(p, "c_vesna01_mate_lod0");
        AddEditedTexture(p);

        var r = ModBuilder.Build(Authored(p, env, project => TwoPositionsOneChange(project,
            Slot("c_vesna01_mate_lod0"), Slot("c_vesna01_body_lod0"), "F7")), env, _out, zip: false,
                mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        const string flag = "$zz_shw_vesna_vesnassr01_c_vesna01_mate_lod0";
        // declared at load, beside the key it is computed from
        Assert.Contains($"global {flag} = 0\n", ini);
        // and recomputed there: cleared, then raised in each position that answers with this change
        Assert.Contains($"{flag} = 0\nif $zz_key_f7 == 0\n{flag} = 1\nendif\n"
            + $"if $zz_key_f7 == 2\n{flag} = 1\nendif\n",
            IniSection(ini, "[CommandListRecomputeHidden]"));
        // ONE pipeline for the two positions, not one per position
        Assert.Single(Regex.Matches(ini, Regex.Escape("[TextureOverride_Cap_vesna_mate]")));
        Assert.Single(Regex.Matches(ini, Regex.Escape("[CommandListDraw_vesna_mate]")));
        Assert.Single(Regex.Matches(ini, Regex.Escape("[CustomShaderPosePalette_vesna_mate_vesna_mate]")));
        // and one payload: the compiled streams ship under one name each
        Assert.Single(Directory.GetFiles(r.OutDir, "combined_ib_*.buf"));
        Assert.Single(Directory.GetFiles(r.OutDir, "combined_bind_*.buf"));
        // the suppression and the draw chain beside it both read the flag
        string cap = IniSection(ini, "[TextureOverride_Cap_vesna_mate]");
        Assert.Contains($"if {flag} == 1\nhandling = skip\nendif\n", cap);
        Assert.Contains($"if {flag} == 1\nrun = CustomShaderPoseBlock_vesna_mate_vesna_mate\n", cap);
        Assert.StartsWith("run = CustomShaderGather_vesna_mate\nrun = CustomShaderPosePalette_vesna_mate_vesna_mate\nrun = CustomShaderPoseSkin_vesna_mate_p0\n",
            PoseRouteEmissionTests.PoseBlock(ini, "vesna_mate_vesna_mate"));
        Assert.Contains("run = CommandListDraw_vesna_mate\n", cap);
        // and neither names a position: the flag IS the or-of-positions, and one of them named beside
        // it would gate the draw down to that one
        Assert.Empty(GatesReadingBothAContentFlagAndAKey(ini));
    }

    /// <summary>The same shape with the game-wide texture rebind for content. A retexture has no draw
    /// chain to gate, so what reads the flag is the bind itself — the one route whose whole gate is a
    /// single line, and the one most easily left always on.</summary>
    [Fact]
    public void A_retexture_answering_two_positions_binds_under_its_content_flag_in_compatibility_mode()
    {
        var env = WithExactIdentities(MakeSkinnedEnv(poolMate: true));
        var p = NewProject("ShownRetex");
        WriteDonorGlb(bones: MateBones);
        AddReplaceTarget(p, "c_vesna01_mate_lod0");
        AddEditedTexture(p);

        var r = ModBuilder.Build(Authored(p, env, project => TwoPositionsOneChange(project,
            Slot("c_vesna01_body_lod0"), Slot("c_vesna01_mate_lod0"), "F7")), env, _out, zip: false,
                mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        const string flag = "$zz_shw_vesna_vesnassr01_c_vesna01_body_lod0";
        Assert.Contains($"global {flag} = 0\n", ini);
        Assert.Contains($"{flag} = 0\nif $zz_key_f7 == 0\n{flag} = 1\nendif\n"
            + $"if $zz_key_f7 == 2\n{flag} = 1\nendif\n",
            IniSection(ini, "[CommandListRecomputeHidden]"));
        // one section for the stock texture, and its rebind stands under the flag rather than always on
        Assert.Single(Regex.Matches(ini, Regex.Escape("[TextureOverride_Retex_")));
        Assert.Contains($"if {flag} == 1\nthis = Resource_Rtx0\nendif\n",
            IniSection(ini, "[TextureOverride_Retex_"));
        Assert.Empty(GatesReadingBothAContentFlagAndAKey(ini));
        // the OTHER part's change answers ONE position, so it keeps its own position term and mints no
        // flag: a flag stands in for an or-of-positions and for nothing else
        Assert.Single(Regex.Matches(ini, @"global \$zz_shw_"));
        Assert.Contains("if $zz_key_f7 == 0\n", IniSection(ini, "[TextureOverride_Cap_vesna_mate]"));
    }

    /// <summary>One part answered by two DIFFERENT edits at ALTERNATING positions of a four-state group:
    /// the first at positions 0 and 2, the second at 1 and 3. Route: ModBuilder.Build over the authored
    /// execution — the pass that names a part's pipelines, and the emitter's own uniqueness check on the
    /// far side of it. Neither answer has a single position to be named after, so the positions it covers
    /// name it; naming them after the content flag instead would put a per-build identity on shipped
    /// files, and leaving them unnamed is the composition that used to fail the build.</summary>
    [Fact]
    public void Two_alternating_answers_of_one_part_are_named_by_the_positions_they_cover()
    {
        var env = MakeSkinnedEnv();
        var p = NewProject("Alternating");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ModBuilder.Build(Authored(p, env, project =>
            AlternatingAnswers(project, Slot("c_vesna01_body_lod0"), "F7")), env, _out, zip: false,
                mode: BuildMode.Compatibility);

        var shipped = Directory.GetFiles(r.OutDir, "combined_ib_*.buf").Select(Path.GetFileName).ToList();
        Assert.Equal(new[] { "combined_ib_vesna_body_s0_2.buf", "combined_ib_vesna_body_s1_3.buf" },
            shipped.OrderBy(name => name, StringComparer.Ordinal));
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        // both answers really do stand on a content flag rather than a position term — the shape whose
        // pipelines a name read off the position term alone cannot tell apart
        Assert.Equal(2, Regex.Matches(ini, @"global \$zz_shw_").Count);
        AssertNoDuplicateSections(ini);
    }

    /// <summary>The same part answered by two different edits at ONE position each. Route: the same. One
    /// position names its answer on its own, which is what every emission that predates alternatives said
    /// and what a rebuild of such a project has to keep saying.</summary>
    [Fact]
    public void Two_single_position_answers_of_one_part_are_named_by_their_own_position()
    {
        var env = MakeSkinnedEnv();
        var p = NewProject("OneEach");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ModBuilder.Build(Authored(p, env, project =>
            OneAnswerEach(project, Slot("c_vesna01_body_lod0"), "F7")), env, _out, zip: false,
                mode: BuildMode.Compatibility);

        var shipped = Directory.GetFiles(r.OutDir, "combined_ib_*.buf").Select(Path.GetFileName).ToList();
        Assert.Equal(new[] { "combined_ib_vesna_body_s0.buf", "combined_ib_vesna_body_s1.buf" },
            shipped.OrderBy(name => name, StringComparer.Ordinal));
        // one position each, so neither answer mints a content flag and the name is the position itself
        Assert.DoesNotContain("$zz_shw_", File.ReadAllText(Path.Combine(r.OutDir, "mod.ini")));
    }

    /// <summary>A part with ONE answer. Route: the same. Its shipped files carry no state in their names,
    /// whether or not a key switches the answer — the names an already-released mod rebuilds under.</summary>
    [Fact]
    public void A_part_with_one_answer_ships_files_no_state_names_in_compatibility_mode()
    {
        var env = MakeSkinnedEnv();
        var p = NewProject("OneAnswer");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ModBuilder.Build(Authored(p, env, project =>
            project.Keyed(Slot("c_vesna01_body_lod0"), "F7")), env, _out, zip: false, mode: BuildMode.Compatibility);

        Assert.Equal(new[] { "combined_ib_vesna_body.buf" },
            Directory.GetFiles(r.OutDir, "combined_ib_*.buf").Select(Path.GetFileName));
    }

    [Fact]
    public void A_replace_build_ships_one_map_for_two_submeshes_authored_from_one_image_in_compatibility_mode()
    {
        // The intake writes its OWN copy of an authored map per submesh, so one painted image reaches the
        // build under a name per submesh. This is the whole route — derivation, donor compile, encode,
        // emission — not just the encode claim underneath it.
        var env = MakeSkinnedEnv();
        var p = NewProject("Swap");
        WriteDonorGlb();
        using (var img = new Image<Rgba32>(8, 8, new Rgba32(200, 100, 50, 255)))
            img.SaveAsPng(Path.Combine(_proj, "authored.png"));
        foreach (var copy in new[] { "donor_s0_base.png", "donor_s1_base.png" })
            File.Copy(Path.Combine(_proj, "authored.png"), Path.Combine(_proj, copy));
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "bundle0", ObjectName = "c_vesna01_body_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaSSR01",
            ReplaceFile = "donor.glb",
            DonorTextures = new List<SubmeshTextures>
            {
                new() { Submesh = 0, Albedo = "donor_s0_base.png" },
                new() { Submesh = 1, Albedo = "donor_s1_base.png" },
            },
        });

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        Assert.Single(Directory.GetFiles(r.OutDir, "donor_*.dds"));
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        Assert.Equal(1, CountOf(ini, "[Resource_Tex0]"));
        Assert.DoesNotContain("Resource_Tex1", ini);
        // the first submesh binds that one resource and the second, wanting the same, rebinds nothing
        string list = ini[ini.IndexOf("[CommandListDraw_", StringComparison.Ordinal)..];
        Assert.Equal(1, CountOf(list, "if $zz_slot_a == 0\nps-t0 = Resource_Tex0\nendif\n"));
        Assert.Equal(2, CountOf(list, "drawindexed"));
    }

    [Fact]
    public void A_replace_ships_an_authored_normal_and_binds_it_on_its_own_submesh_only_in_compatibility_mode()
    {
        // Per-submesh, per-slot: the authored albedo and normal reach the draw of the submesh whose row
        // carried them, that row's unauthored RMO takes the neutral, and the other submesh — which
        // authored nothing — keeps the anchor's real maps on all three slots.
        var env = MakeSkinnedEnv(anchorNormal: true);
        var p = NewProject("Nrm");
        WriteDonorGlb();
        using (var img = new Image<Rgba32>(8, 8, new Rgba32(200, 100, 50, 255)))
            img.SaveAsPng(Path.Combine(_proj, "s0_base.png"));
        using (var img = new Image<Rgba32>(8, 8, new Rgba32(120, 130, 250, 255)))
            img.SaveAsPng(Path.Combine(_proj, "s0_nrm.png"));
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "bundle0", ObjectName = "c_vesna01_body_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaSSR01",
            ReplaceFile = "donor.glb",
            DonorTextures = new List<SubmeshTextures>
            {
                new() { Submesh = 0, Albedo = "s0_base.png", Normal = "s0_nrm.png" },
            },
        });

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        // both maps ship, and the anchor's own normal is tagged so the authored one has a slot to bind at
        Assert.Equal(2, Directory.GetFiles(r.OutDir, "donor_*.dds").Length);
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        Assert.Contains($"filter_index = {MigotoEmitter.FilterNormal}", ini);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("No original normal on ") && w.Contains("could be matched to a texture slot"));

        string list = ini[ini.IndexOf("[CommandListDraw_", StringComparison.Ordinal)..];
        var chunks = list.Split("drawindexed");
        string second = chunks[1][(chunks[1].IndexOf('\n') + 1)..];
        // submesh 0 binds both authored maps and the neutral its unauthored RMO defaults to; submesh 1
        // puts all three slots back to the anchor's own
        Assert.Contains("if $zz_slot_n == 0\nps-t0 = Resource_Tex1\nendif\n", chunks[0]);
        Assert.Contains("if $zz_slot_a == 0\nps-t0 = Resource_Tex0\nendif\n", chunks[0]);
        Assert.Contains("if $zz_slot_r == 0\nps-t0 = Resource_NeutralRMO\nendif\n", chunks[0]);
        Assert.Contains("if $zz_slot_n == 0\nps-t0 = Resource_SaveT0\nendif\n", second);
        Assert.Contains("if $zz_slot_a == 0\nps-t0 = Resource_SaveT0\nendif\n", second);
        Assert.Contains("if $zz_slot_r == 0\nps-t0 = Resource_SaveT0\nendif\n", second);
        // the normal was authored, so no flat normal is asked for, declared or shipped — only the RMO's
        Assert.DoesNotContain("Resource_NeutralN", ini);
        Assert.False(File.Exists(Path.Combine(r.OutDir, "neutral_n.dds")));
        Assert.True(File.Exists(Path.Combine(r.OutDir, "neutral_rmo.dds")));
    }

    [Fact]
    public void An_authored_albedo_alone_neutralises_its_own_submeshs_normal_and_rmo_in_compatibility_mode()
    {
        // The shape of a repaint donor: one authored albedo, nothing else. Its submesh draws on donor UVs,
        // so its normal and RMO take the flat maps rather than the anchor's relief read through foreign
        // UVs — and the untouched submesh next to it keeps every real map. With no original RMO on
        // the anchor, there is no RMO detail to remove and no missing edit to report.
        var env = MakeSkinnedEnv(anchorNormal: true);
        var p = NewProject("Flat");
        WriteDonorGlb();
        using (var img = new Image<Rgba32>(8, 8, new Rgba32(200, 100, 50, 255)))
            img.SaveAsPng(Path.Combine(_proj, "s0_base.png"));
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "bundle0", ObjectName = "c_vesna01_body_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaSSR01",
            ReplaceFile = "donor.glb",
            DonorTextures = new List<SubmeshTextures> { new() { Submesh = 0, Albedo = "s0_base.png" } },
        });

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        // one authored map ships; both flat maps ship because that one row now asks for them
        Assert.Single(Directory.GetFiles(r.OutDir, "donor_*.dds"));
        Assert.True(File.Exists(Path.Combine(r.OutDir, "neutral_n.dds")));
        Assert.True(File.Exists(Path.Combine(r.OutDir, "neutral_rmo.dds")));

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        string list = ini[ini.IndexOf("[CommandListDraw_", StringComparison.Ordinal)..];
        var chunks = list.Split("drawindexed");
        string second = chunks[1][(chunks[1].IndexOf('\n') + 1)..];
        Assert.Contains("if $zz_slot_a == 0\nps-t0 = Resource_Tex0\nendif\n", chunks[0]);
        Assert.Contains("if $zz_slot_n == 0\nps-t0 = Resource_NeutralN\nendif\n", chunks[0]);
        Assert.Contains("if $zz_slot_r == 0\nps-t0 = Resource_NeutralRMO\nendif\n", chunks[0]);
        Assert.Contains("if $zz_slot_a == 0\nps-t0 = Resource_SaveT0\nendif\n", second);
        Assert.Contains("if $zz_slot_n == 0\nps-t0 = Resource_SaveT0\nendif\n", second);
        Assert.Contains("if $zz_slot_r == 0\nps-t0 = Resource_SaveT0\nendif\n", second);

        Assert.Empty(r.Warnings);
    }

    /// <summary>The whole point of the intake's RMO slot: an RMO authored in Blender reaches its own
    /// submesh's draw, at whichever slot the probe found the anchor's RMO in.</summary>
    [Fact]
    public void An_authored_RMO_ships_and_binds_on_its_own_submesh_in_compatibility_mode()
    {
        var env = MakeSkinnedEnv(anchorNormal: true, anchorRmo: true);
        var p = NewProject("Rmo");
        WriteDonorGlb();
        using (var img = new Image<Rgba32>(8, 8, new Rgba32(40, 90, 210, 255)))
            img.SaveAsPng(Path.Combine(_proj, "s0_rmo.png"));
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "bundle0", ObjectName = "c_vesna01_body_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaSSR01",
            ReplaceFile = "donor.glb",
            DonorTextures = new List<SubmeshTextures>
            {
                new() { Submesh = 0, Rmo = "s0_rmo.png", RmoOrigin = SlotOrigin.Authored },
            },
        });

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        Assert.Single(Directory.GetFiles(r.OutDir, "donor_*.dds"));
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        Assert.Contains($"filter_index = {MigotoEmitter.FilterRmo}", ini);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("No original RMO on ") && w.Contains("could be matched to a texture slot"));

        string list = ini[ini.IndexOf("[CommandListDraw_", StringComparison.Ordinal)..];
        var chunks = list.Split("drawindexed");
        string second = chunks[1][(chunks[1].IndexOf('\n') + 1)..];
        Assert.Contains("if $zz_slot_r == 0\nps-t0 = Resource_Tex0\nendif\n", chunks[0]);
        Assert.Contains("if $zz_slot_r == 0\nps-t0 = Resource_SaveT0\nendif\n", second);
    }

    /// <summary>A stock map the modder left alone is NOT an unfilled slot. It keeps drawing, which is what
    /// the Edit pane's card has always shown.</summary>
    [Fact]
    public void A_stock_untouched_normal_beside_an_authored_albedo_keeps_the_real_map_in_compatibility_mode()
    {
        var env = MakeSkinnedEnv(anchorNormal: true);
        var p = NewProject("Own");
        WriteDonorGlb();
        using (var img = new Image<Rgba32>(8, 8, new Rgba32(200, 100, 50, 255)))
            img.SaveAsPng(Path.Combine(_proj, "s0_base.png"));
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "bundle0", ObjectName = "c_vesna01_body_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaSSR01",
            ReplaceFile = "donor.glb",
            DonorTextures = new List<SubmeshTextures>
            {
                new()
                {
                    Submesh = 0, Albedo = "s0_base.png",
                    NormalOrigin = SlotOrigin.Untouched, RmoOrigin = SlotOrigin.Untouched,
                },
            },
        });

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        string list = ini[ini.IndexOf("[CommandListDraw_", StringComparison.Ordinal)..];
        var chunks = list.Split("drawindexed");
        Assert.Contains("if $zz_slot_a == 0\nps-t0 = Resource_Tex0\nendif\n", chunks[0]);
        // no flat map is asked for, declared or shipped: the anchor's own normal and RMO keep drawing
        Assert.DoesNotContain("Resource_NeutralN", ini);
        Assert.DoesNotContain("Resource_NeutralRMO", ini);
        Assert.False(File.Exists(Path.Combine(r.OutDir, "neutral_n.dds")));
        Assert.False(File.Exists(Path.Combine(r.OutDir, "neutral_rmo.dds")));
        Assert.DoesNotContain("$zz_slot_n == 0\nps-t0 = ", chunks[0]);
        Assert.DoesNotContain("$zz_slot_r == 0\nps-t0 = ", chunks[0]);
        // and nothing warns about an RMO the modder never authored
        Assert.DoesNotContain(r.Warnings, w => w.Contains("RMO"));
    }

    /// <summary>Plugging the shipped neutral into a slot is the "blank this" gesture: it binds the flat
    /// map, ships no texture of its own, and leaves the slots it did not name alone.</summary>
    [Fact]
    public void An_explicit_neutral_normal_binds_the_flat_map_and_ships_nothing_in_compatibility_mode()
    {
        var env = MakeSkinnedEnv(anchorNormal: true);
        var p = NewProject("Blank");
        WriteDonorGlb();
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "bundle0", ObjectName = "c_vesna01_body_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaSSR01",
            ReplaceFile = "donor.glb",
            DonorTextures = new List<SubmeshTextures>
            {
                new()
                {
                    Submesh = 0,
                    AlbedoOrigin = SlotOrigin.Untouched,
                    NormalOrigin = SlotOrigin.ExplicitNeutral,
                    RmoOrigin = SlotOrigin.Untouched,
                },
            },
        });

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        Assert.Empty(Directory.GetFiles(r.OutDir, "donor_*.dds"));
        Assert.True(File.Exists(Path.Combine(r.OutDir, "neutral_n.dds")));
        Assert.False(File.Exists(Path.Combine(r.OutDir, "neutral_rmo.dds")));

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        string list = ini[ini.IndexOf("[CommandListDraw_", StringComparison.Ordinal)..];
        var chunks = list.Split("drawindexed");
        Assert.Contains("if $zz_slot_n == 0\nps-t0 = Resource_NeutralN\nendif\n", chunks[0]);
        Assert.DoesNotContain("Resource_NeutralRMO", ini);
        Assert.DoesNotContain("$zz_slot_a == 0\nps-t0 = ", chunks[0]);
    }

    /// <summary>Two outfits of one character can carry the same part token over DIFFERENT meshes: a roster
    /// can reuse another outfit's slot name without reusing its mesh. Both edits ship in one mod: the
    /// emitted name follows the mesh, so each Replace gets its own dump, its own capture section and its own
    /// pipeline instead of the second one colliding with the first on a shared name.</summary>
    [Fact]
    public void Two_outfits_of_one_character_replace_a_same_named_part_over_different_meshes_in_compatibility_mode()
    {
        var env = WithExactIdentities(MakeSkinnedEnv(sameTokenOutfit: true));
        var p = NewProject("SameTokenTwoOutfits");
        p.Selection.Add(new SelectionEntry { Character = "Vesna", Outfit = "VesnaAlt" });
        WriteDonorGlb();
        AddReplaceTarget(p);
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "bundleSameToken", ObjectName = "c_vesna01_body_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaAlt", ReplaceFile = "donor.glb",
        });

        var r = ModBuilder.Build(Authored(p, env, _ => { }), env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        string ssr01 = SkinnedKey("s0.bundle", "c_vesna01_body_lod0");
        string alt = SkinnedKey("ssametoken.bundle", "c_vesna01_body_lod0");
        Assert.NotEqual(ssr01, alt);
        // one capture section per mesh, each named after the mesh it captures rather than the shared token —
        // and by its bare ib, since the two meshes share no index buffer and need no slot predicate
        var caps = System.Text.RegularExpressions.Regex
            .Matches(ini, @"\[TextureOverride_Cap_(vesna_body[a-z0-9_]*)\]")
            .Select(m => m.Groups[1].Value).ToList();
        string ssr01Ib = DrawSelector.Parse(ssr01).Hash, altIb = DrawSelector.Parse(alt).Hash;
        Assert.NotEqual(ssr01Ib, altIb);
        Assert.Equal(new[] { $"vesna_body_{ssr01Ib}", $"vesna_body_{ssr01Ib}_lod1", $"vesna_body_{altIb}" }
            .OrderBy(n => n, StringComparer.Ordinal), caps.OrderBy(n => n, StringComparer.Ordinal));
        // and one pipeline each, so neither subject's replacement is dropped
        Assert.Equal(2, System.Text.RegularExpressions.Regex
            .Matches(ini, @"\[CommandListDraw_vesna_body[a-z0-9_]*\]").Count);
        Assert.Contains($"[CommandListDraw_vesna_body_{ssr01Ib}]", ini);
        Assert.Contains($"[CommandListDraw_vesna_body_{altIb}]", ini);
    }

    [Fact]
    public void A_variant_tier_keys_its_chain_by_lod_label_not_trailing_token()
    {
        // …_lod1_Fight is the lod1 link of its part's tier chain: the suffix keys the emitter's
        // cross-part tier pairing and the per-frame flag, so the trailing token must not stand in.
        var env = MakeSkinnedEnv(meshTail: "_Fight");
        var p = NewProject("SwapVariant");
        WriteDonorGlb();
        AddReplaceTarget(p, "c_vesna01_body_lod0_Fight");

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        Assert.Contains("vesna_body_lod1", ini);
        Assert.DoesNotContain("vesna_body_Fight", ini);
    }

    /// <summary>A mesh nothing else shares keeps the plain ib section it always had: no slot predicate, no
    /// tag section, and a sidecar naming the ib alone. The predicate is bought only where a same-ib sibling
    /// exists — so a draw binding fewer streams than the mesh carries still fires a bare section.</summary>
    [Fact]
    public void A_mesh_nothing_shares_keeps_its_bare_ib_section_and_mints_no_draw_tag_in_compatibility_mode()
    {
        var env = MakeSkinnedEnv();
        var p = NewProject("BareUnique");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        string ib = SkinnedIb("s0.bundle", "c_vesna01_body_lod0");
        Assert.Contains($"[TextureOverride_Cap_vesna_body]\nhash = {ib}\nmatch_priority = 0\n", ini);
        Assert.Equal("", DrawGuard(ini, ib));
        Assert.DoesNotContain("\nif vb", ini);
        Assert.DoesNotContain("[TextureOverride_DrawTag_", ini);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(r.OutDir, "gf2mod.json")));
        var published = doc.RootElement.GetProperty("override_hashes").EnumerateArray()
            .Select(x => x.GetString()!).ToList();
        Assert.Contains(ib, published);
        Assert.DoesNotContain(SkinnedVb1("s0.bundle", "c_vesna01_body_lod0"), published);
    }

    /// <summary>The roster shapes the predicate too: another outfit's mesh on the same ib is excluded by the
    /// slot where it differs, and only that slot — and the roster is asked by that emitted key, so the other
    /// outfit is not a wearer of this mesh and no presence latch is minted for it.</summary>
    [Theory]
    [InlineData("vb1")]
    [InlineData("vb2")]
    public void A_same_ib_mesh_worn_elsewhere_is_excluded_by_the_one_slot_that_differs_in_compatibility_mode(string slot)
    {
        var env = MakeSkinnedEnv();
        string ib = SkinnedIb("s0.bundle", "c_vesna01_body_lod0");
        var body = DrawSelector.Parse(SkinnedKey("s0.bundle", "c_vesna01_body_lod0"));
        var elsewhere = slot == "vb1" ? body with { Vb1 = "0badf00d" } : body with { Vb2 = "0badf00d" };
        env = env with
        {
            Sharing = SharingIndex.FromMeasurements("12345",
                new[] { new SharingIndex.Wearer("Vesna", null, "VesnaSSR01", null),
                    new SharingIndex.Wearer("Karst", null, "KarstDorm", null) },
                new Dictionary<string, int[]>(),
                new Dictionary<string, int[]> { [body.Key] = new[] { 0 }, [elsewhere.Key] = new[] { 1 } },
                new Dictionary<int, string[]> { [0] = new[] { body.Key } }),
        };
        var p = NewProject("RosterSlot" + slot);
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        string expected = slot == "vb1" ? body.Vb1! : body.Vb2!;
        Assert.Equal($"if {slot} == {MigotoEmitter.RetexTag(expected)}\n", DrawGuard(ini, ib));
        Assert.DoesNotContain(slot == "vb1" ? "vb2 ==" : "vb1 ==", ini);
        Assert.DoesNotContain("zz_seen", ini);
    }

    [Fact]
    public void An_ambiguous_target_whose_base_colors_differ_builds_behind_a_draw_time_guard_in_compatibility_mode()
    {
        // Same index buffer, different geometry, no vb1 to separate them — but the two parts bind
        // different base colors, so the section can ask at draw time which one is on the slots.
        var env = MakeSkinnedEnv(twinPart: true, twinPartPosSeed: 21, twinPartOwnAlbedo: true);
        var p = NewProject("SwapTwinGuard");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        string shared = SkinnedIb("s0.bundle", "c_vesna01_body_lod0");
        Assert.Equal(SkinnedIb("s2.bundle", "c_vesna01_body2_lod0"), shared);
        int own = MigotoEmitter.RetexTag(_stockTexHash), mate = MigotoEmitter.RetexTag(_altTexHash);
        string v = $"zz_tw_{SelectorKey(ini, shared)}";
        // the verdict is declared once and never reset, so a pass binding no base color acts on the
        // last identification rather than standing down
        Assert.Contains($"global ${v} = 0\n", ini);
        AssertStickyVerdictsSurviveTheFrame(ini);
        Assert.Contains($"[TextureOverride_TwinTag_{_stockTexHash}]\nhash = {_stockTexHash}\n"
            + $"filter_index = {own}\nmatch_priority = 100\n", ini);
        Assert.Contains($"[TextureOverride_TwinTag_{_altTexHash}]\nhash = {_altTexHash}\n"
            + $"filter_index = {mate}\nmatch_priority = 100\n", ini);
        string cap = SectionOn(ini, shared);
        // the probe answers for BOTH siblings, which is what corrects the verdict after a wardrobe change
        Assert.Contains($"$zz_t = ps-t0\nif $zz_t == {own}\n${v} = 1\nendif\n"
            + $"if $zz_t == {mate}\n${v} = 2\nendif\n", cap);
        // the capture AND the suppression sit inside the guard, and nothing else skips on this hash
        Assert.Contains($"if ${v} == 1\nResource_vesna_body_Posed = ref vb0\nhandling = skip\n", cap);
        Assert.Equal(1, CountOf(cap, "handling = skip"));
        Assert.EndsWith("run = CommandListDraw_vesna_body\nendif" + GuardClose(ini, shared), cap);
        Assert.Contains(r.Diagnostics, d => d.Contains("'body' shares a draw signature with 'body2'")
            && d.Contains("act while its own textures answer for it"));
        AssertTwinVerdictIsProbedWhereItIsTested(ini);
    }

    [Fact]
    public void An_ambiguous_target_whose_own_albedo_is_slot_tagged_probes_the_slot_tag_value_in_compatibility_mode()
    {
        // Authored donor maps already tag the anchor's own base color with the ALBEDO kind value. The
        // guard probes for that value rather than minting a second section on the hash, which the ini
        // parse would drop.
        var env = MakeSkinnedEnv(twinPart: true, twinPartPosSeed: 21, twinPartOwnAlbedo: true);
        var p = NewProject("SwapTwinSlotTagged");
        WriteDonorGlb();
        using (var img = new Image<Rgba32>(8, 8, new Rgba32(200, 100, 50, 255)))
            img.SaveAsPng(Path.Combine(_proj, "s0_base.png"));
        AddReplaceTarget(p, textures: new List<SubmeshTextures>
        {
            new() { Submesh = 0, Albedo = "s0_base.png" },
        });

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        string shared = SkinnedIb("s0.bundle", "c_vesna01_body_lod0");
        string v = $"zz_tw_{SelectorKey(ini, shared)}";
        // the slot tag stands, and it is the only section on that hash
        Assert.Contains($"[TextureOverride_SlotTag_{_stockTexHash}]\nhash = {_stockTexHash}\n"
            + "filter_index = 3301\nmatch_priority = 100\n", ini);
        Assert.DoesNotContain($"[TextureOverride_TwinTag_{_stockTexHash}]", ini);
        Assert.Equal(1, CountOf(ini, $"hash = {_stockTexHash}\n"));
        // the sibling's base color is tagged by nobody else, so it still mints one
        Assert.Contains($"[TextureOverride_TwinTag_{_altTexHash}]\nhash = {_altTexHash}\n"
            + $"filter_index = {MigotoEmitter.RetexTag(_altTexHash)}\nmatch_priority = 100\n", ini);
        string cap = SectionOn(ini, shared);
        Assert.Contains($"$zz_t = ps-t0\nif $zz_t == 3301\n${v} = 1\nendif\n", cap);
        Assert.Contains($"if ${v} == 1\nResource_vesna_body_Posed = ref vb0\n", cap);
        AssertTwinVerdictIsProbedWhereItIsTested(ini);
        AssertStickyVerdictsSurviveTheFrame(ini);
    }

    [Fact]
    public void A_replace_on_a_wardrobe_twin_acts_while_its_option_is_sighted_in_compatibility_mode()
    {
        // Nothing bound at the shared draw tells the two options apart, but they are worn one at a time
        // and each marries a companion mesh of its own. The companions' sections write the verdict, and
        // the swap's own section acts on it without probing a slot.
        var env = WithWardrobeScheme(MakeSkinnedEnv(wardrobe: new()));
        var p = NewProject("WardrobeWitness");
        WriteDonorGlb(bones: DressBones);
        AddReplaceTarget(p, "c_vesna01_dress1_lod0");

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        string shared = SkinnedIb("sd1.bundle", "c_vesna01_dress1_lod0");
        Assert.Equal(SkinnedIb("sd2.bundle", "c_vesna01_dress2_lod0"), shared);
        string v = $"zz_tw_{SelectorKey(ini, shared)}";
        // each option's companion mints a section of its own and writes that option's ordinal
        Assert.Contains($"[TextureOverride_TwinWit_{SelectorKey(ini, SkinnedIb("sb1.bundle", "c_vesna01_belt1_lod0"))}]\n"
            + $"hash = {SkinnedIb("sb1.bundle", "c_vesna01_belt1_lod0")}\nmatch_priority = 0\n{DrawGuard(ini, SkinnedIb("sb1.bundle", "c_vesna01_belt1_lod0"))}${v} = 1\n", ini);
        Assert.Contains($"[TextureOverride_TwinWit_{SelectorKey(ini, SkinnedIb("sb2.bundle", "c_vesna01_belt2_lod0"))}]\n"
            + $"hash = {SkinnedIb("sb2.bundle", "c_vesna01_belt2_lod0")}\nmatch_priority = 0\n{DrawGuard(ini, SkinnedIb("sb2.bundle", "c_vesna01_belt2_lod0"))}${v} = 2\n", ini);
        // the guarded section reads the verdict and probes no slot for it
        string cap = SectionOn(ini, shared);
        Assert.DoesNotContain("ps-t0\n", cap);
        Assert.StartsWith($"[TextureOverride_Cap_vesna_dress1]\nhash = {shared}\nmatch_priority = 0\n{DrawGuard(ini, shared)}if ${v} == 1\n"
            + "Resource_vesna_dress1_Posed = ref vb0\n", cap);
        Assert.Equal(1, CountOf(cap, "handling = skip"));
        Assert.Contains($"if ${v} == 1\nResource_vesna_dress1_Posed = ref vb0\nhandling = skip\n", cap);
        Assert.EndsWith("run = CommandListDraw_vesna_dress1\nendif" + GuardClose(ini, shared), cap);
        // declared once, and never cleared: the option holds between wardrobe changes
        Assert.Contains($"global ${v} = 0\n", ini);
        AssertStickyVerdictsSurviveTheFrame(ini);
        Assert.Contains(r.Diagnostics, d => d.Contains("'dress1' shares a draw signature with 'dress2'")
            && d.Contains("act while its wardrobe option is sighted"));
        // the companions carry sections of this mod's own, so a manager comparing two mods has to see
        // them: another mod overriding either hash fights this one for the draw
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(r.OutDir, "gf2mod.json")));
        var hashes = doc.RootElement.GetProperty("override_hashes")
            .EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Contains(SkinnedIb("sb1.bundle", "c_vesna01_belt1_lod0"), hashes);
        Assert.Contains(SkinnedIb("sb2.bundle", "c_vesna01_belt2_lod0"), hashes);
    }

    [Fact]
    public void A_one_influence_target_builds_through_palette_recovery()
    {
        // One stored influence is a full skin, not a missing one: the game poses the draw by that bone, so
        // the target goes through capture and recovery like any other pooled part rather than taking a
        // static swap that would freeze it at its bind pose.
        var env = MakeSkinnedEnv(bodySkinWidth: 1);
        var p = NewProject("SwapNarrow");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        AssertEveryReferencedFileShips(ini, r.OutDir);
        HlslCheck.EveryShaderCompilesClean(ini, r.OutDir);
        Assert.Contains($"[TextureOverride_Cap_vesna_body]\nhash = {SkinnedIb("s0.bundle", "c_vesna01_body_lod0")}\nmatch_priority = 0\n{DrawGuard(ini, SkinnedIb("s0.bundle", "c_vesna01_body_lod0"))}", ini);
        // its own pool and its own anchor: the per-copy pose passes recover and skin it
        Assert.Contains("CustomShaderPosePalette_vesna_body_vesna_body", ini);
        Assert.DoesNotContain("Rigid", ini);
        Assert.Empty(Directory.GetFiles(r.OutDir, "rigid_*"));
    }

    [Fact]
    public void A_two_influence_target_builds_through_palette_recovery()
    {
        // The stored pair is the mesh's whole skin — its draws are posed by exactly those two influences —
        // so it widens where it is read and the Replace derives and builds as a four-wide target does.
        var env = MakeSkinnedEnv(bodySkinWidth: 2);
        var p = NewProject("SwapPair");
        WriteDonorGlb();
        AddReplaceTarget(p);
        var lines = new List<string>();

        var r = ReleasedBuild.Build(p, env, _out, lines.Add, zip: false, mode: BuildMode.Compatibility);

        // pooled like any measured part, not held back and not narrow-restricted
        Assert.Contains("pool (vesna_body): c_vesna01_body_lod0 (anchor c_vesna01_body_lod0)", r.Diagnostics);
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        AssertEveryReferencedFileShips(ini, r.OutDir);
        HlslCheck.EveryShaderCompilesClean(ini, r.OutDir);
        Assert.Contains("CustomShaderPosePalette_vesna_body_vesna_body", ini);
        Assert.DoesNotContain("Rigid", ini);
        Assert.Empty(Directory.GetFiles(r.OutDir, "rigid_*"));
    }

    [Fact]
    public void A_one_influence_part_stays_out_of_another_parts_pool()
    {
        // It rides the shared bone at weight 1 on every vertex, so pooling it would hand it that bone's
        // palette row — recovered from a draw that only fires while the accessory is on screen.
        var env = MakeSkinnedEnv(narrowAccessory: true);
        var p = NewProject("SwapNarrowMate");
        WriteDonorGlb();
        AddReplaceTarget(p);
        var lines = new List<string>();

        var r = ReleasedBuild.Build(p, env, _out, lines.Add, zip: false, mode: BuildMode.Compatibility);

        Assert.Contains("pool (vesna_body): c_vesna01_body_lod0 (anchor c_vesna01_body_lod0)", r.Diagnostics);
        Assert.Contains(r.Diagnostics, d => d == "pool (vesna_body): left out: 'c_vesna01_acc_lod0' · "
            + "it stores one influence per vertex, so only a mesh edit on that part itself can use it");
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        Assert.DoesNotContain("vesna_acc", ini);
        // every union bone recovered from the body's own draw: the shape only such a pool takes
        Assert.Contains("CustomShaderPosePalette_vesna_body_vesna_body", ini);
        string union = File.ReadAllText(Path.Combine(r.OutDir, "union_vesna_body.json"));
        Assert.Equal(1, union.Split("\"part\":").Length - 1);
    }

    [Fact]
    public void A_one_influence_part_still_pools_for_a_replace_on_itself()
    {
        // The rule is about whose pool it may join, not whether it can be replaced: its own Replace derives
        // and builds exactly as any other pooled target, and the replaced part hosts the draw.
        var env = MakeSkinnedEnv(narrowAccessory: true);
        var p = NewProject("SwapNarrowSelf");
        WriteDonorGlb(bones: AccessoryBones);
        AddReplaceTarget(p, "c_vesna01_acc_lod0");
        var lines = new List<string>();

        var r = ReleasedBuild.Build(p, env, _out, lines.Add, zip: false, mode: BuildMode.Compatibility);

        // the body tables the shared bone too, so both pool — and the draw lands on the replaced part
        Assert.Contains("pool (vesna_acc): c_vesna01_body_lod0, c_vesna01_acc_lod0 (anchor c_vesna01_acc_lod0)",
            r.Diagnostics);
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        AssertEveryReferencedFileShips(ini, r.OutDir);
        HlslCheck.EveryShaderCompilesClean(ini, r.OutDir);
        // the body poses nothing the accessory's own draw does not, so it ships no capture and the
        // accessory recovers and skins itself in the per-copy pose passes
        Assert.DoesNotContain("Resource_vesna_body_Posed = ref vb0", ini);
        Assert.Contains("CustomShaderPosePalette_vesna_acc_vesna_acc", ini);
        Assert.DoesNotContain("Rigid", ini);
    }

    [Fact]
    public void A_donor_bone_the_outfit_only_tables_refuses_the_build()
    {
        // The whole route, not the rule in isolation: the probe measures which bones the body's lod0
        // actually poses, and a donor riding one it merely LISTS gets the refusal rather than a swap that
        // would tie those vertices to a bone the outfit never moves.
        var env = MakeSkinnedEnv(bodyTabledOnly: new uint[] { 0x00000107 });
        var p = NewProject("SwapTabled");
        WriteDonorGlb(bones: BodyBones.Append(0x00000107u).ToArray());
        AddReplaceTarget(p);

        var ex = Assert.Throws<AuthoredRefusalException>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: BuildMode.Compatibility));

        Assert.Equal(CoreStrings.BuildUnposedBones_One("body", 1), ex.Message);
    }

    [Fact]
    public void A_held_back_part_the_donor_never_rides_leaves_the_build_alone()
    {
        var env = MakeSkinnedEnv(facePart: true);
        var p = NewProject("SwapPastFace");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        Assert.Contains(r.Diagnostics, d =>
            d.Contains("part 'face' excluded from pool derivation") && d.Contains("21 blend shapes"));
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        Assert.DoesNotContain("vesna_face", ini);
        AssertNoDuplicateSections(ini);
    }

    [Fact]
    public void A_baked_rest_replace_compiles_the_donor_back_into_bind_space_in_compatibility_mode()
    {
        // A donor authored over a −90°X uprighting must land byte-identical to the same donor
        // authored with no bake: the un-bake is the exact inverse of the workspace bake.
        var g = new System.Numerics.Matrix4x4(
            1, 0, 0, 0,
            0, 0, -1, 0,
            0, 1, 0, 0,
            0, 0, 0, 1);
        var p1 = NewProject("SwapPlain");
        WriteDonorGlb();
        AddReplaceTarget(p1);
        var r1 = ReleasedBuild.Build(p1, MakeSkinnedEnv(), _out, zip: false, mode: BuildMode.Compatibility);
        byte[] plain = File.ReadAllBytes(Directory.GetFiles(r1.OutDir, "combined_bind_*.buf").Single());

        var p2 = NewProject("SwapBaked");
        WriteDonorGlb(rotate: g);
        AddReplaceTarget(p2, bakedRest: RestBake.ToList(g));
        var r2 = ReleasedBuild.Build(p2, MakeSkinnedEnv(), _out, zip: false, mode: BuildMode.Compatibility);
        byte[] unbaked = File.ReadAllBytes(Directory.GetFiles(r2.OutDir, "combined_bind_*.buf").Single());

        Assert.Equal(plain, unbaked);

        // A part the game starts hidden opens centred after its uprighting: the build takes the centre back
        // off first and the rest after it, landing on the same bytes. The centre is one whose shift undoes
        // exactly on these floats, which the premise checks.
        var centre = new System.Numerics.Vector3(0.5f, -0.25f, 1f);
        var upright = RestBake.Apply(ImportedDonor("donor.glb"), g);
        Assert.Equal(upright.Channels["Vertex"],
            RestBake.Unshift(RestBake.Shift(upright, centre), centre).Channels["Vertex"]);
        var p3 = NewProject("SwapCentred");
        WriteDonorGlb(rotate: g, centre: centre);
        AddReplaceTarget(p3, bakedRest: RestBake.ToList(g));
        var r3 = ReleasedBuild.Build(p3, MakeSkinnedEnv(), _out, zip: false, adapted: project =>
        {
            var asset = project.ProjectAssets.Single(a => a.Kind == ProjectAssetKind.Geometry);
            asset.Shift = Remold.Core.Workbench.HiddenPart.ToList(centre);
            asset.HiddenCentred = true;
        }, mode: BuildMode.Compatibility);
        Assert.Equal(plain, File.ReadAllBytes(Directory.GetFiles(r3.OutDir, "combined_bind_*.buf").Single()));
        // and the repair record states the centre and the relation, for an import to put back
        string repair = File.ReadAllText(Path.Combine(r3.OutDir, "repair.json"));
        Assert.Contains("\"shift\"", repair);
        Assert.Contains("\"hidden_centred\": true", repair);
        Assert.DoesNotContain("\"shift\"", File.ReadAllText(Path.Combine(r2.OutDir, "repair.json")));
    }

    [Fact]
    public void A_rest_pose_that_is_not_an_axis_aligned_rotation_warns_and_compiles_without_it_in_compatibility_mode()
    {
        // Un-baking inverts by transpose, which is the inverse only of the rotations the bake records. A
        // hand-edited project carrying anything else would otherwise ship skewed geometry under a build
        // that reported success.
        var p = NewProject("SwapSheared");
        WriteDonorGlb();
        AddReplaceTarget(p, bakedRest: new List<float>
        {
            1, 0, 0, 0,
            0.3f, 1, 0, 0,
            0, 0, 1, 0,
            0, 0, 0, 1,
        });

        var r = ReleasedBuild.Build(p, MakeSkinnedEnv(), _out, zip: false, mode: BuildMode.Compatibility);

        Assert.Contains(CoreStrings.BuildRestPoseUnapplied("body"), r.Warnings);
        // and it landed where a target with no bake at all lands
        var plainProject = NewProject("SwapNoRest");
        WriteDonorGlb();
        AddReplaceTarget(plainProject);
        var plain = ReleasedBuild.Build(plainProject, MakeSkinnedEnv(), _out, zip: false,
            mode: BuildMode.Compatibility);
        Assert.Equal(File.ReadAllBytes(Directory.GetFiles(plain.OutDir, "combined_bind_*.buf").Single()),
                     File.ReadAllBytes(Directory.GetFiles(r.OutDir, "combined_bind_*.buf").Single()));
    }

    [Fact]
    public void A_witness_that_is_the_pipelines_own_mesh_records_inside_that_capture_section_in_compatibility_mode()
    {
        // A latched Replace's own pool routinely contains the private mesh that witnesses the outfit. Two
        // sections on that ib would leave one of them dropped at parse time, and which one is not
        // something the emission decides — so the sighting rides the capture.
        var env = MakeSkinnedEnv();
        string lod0 = SkinnedIb("s0.bundle", "c_vesna01_body_lod0");
        string lod1 = SkinnedIb("s1.bundle", "c_vesna01_body_lod1");
        env = env with
        {
            Sharing = Measured(new Dictionary<string, int[]> { [lod0] = new[] { 0, 1 } },
                new Dictionary<int, string[]> { [0] = new[] { lod1 } }),
        };
        var p = NewProject("SwapWitness");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        Assert.Contains(r.Infos, i => i.Contains("shares meshes with Karst"));
        AssertNoDuplicateSections(ini);
        Assert.DoesNotContain("[TextureOverride_Witness_", ini);
        Assert.Contains($"[TextureOverride_Cap_vesna_body_lod1]\nhash = {lod1}\nmatch_priority = 0\n{DrawGuard(ini, lod1)}"
            + "Resource_vesna_body_lod1_Posed = ref vb0\n$zz_seen_vesnassr01 = 1\n", ini);
        // and the latch still gates the suppression it was built for
        Assert.Contains("if $zz_gate_vesnassr01 == 1\nhandling = skip\n", ini);
    }

    [Fact]
    public void A_zero_use_tier_carrier_ships_suppression_only_without_recovery_machinery()
    {
        // The union palette is built from the POOLED parts' top LODs, while each part's other tiers are
        // recovered against that same palette. Here the body's lod1 poses a cloth bone its own lod0 does
        // not, so the pool the donor's weights ask for has no slot to pose that tier in. The cloth draws
        // at lod1 too, so it can write that bone's row where the body's lod1 needs it.
        var env = MakeSkinnedEnv(clothWearer: true, clothTier: true,
            bodyTierBones: BodyBones.Append(ClothBones[0]).ToArray());
        var p = NewProject("TierCover");
        WriteDonorGlb();                     // rides the BODY's bones alone: the cloth is no donor's part
        AddReplaceTarget(p);
        var lines = new List<string>();

        var r = ReleasedBuild.Build(p, env, _out, lines.Add, zip: false, mode: BuildMode.Compatibility);

        // the cloth part joins the pool, at its roster position
        Assert.Contains(r.Diagnostics, d => d.StartsWith(
            "pool (vesna_body): c_vesna01_body_lod0, c_vesna01_cloth_lod0", StringComparison.Ordinal));
        // build-log only: the modder sees nothing about a part the mod doesn't change
        Assert.Contains(r.Diagnostics, d => d.Contains("'c_vesna01_cloth_lod0' is built alongside")
            && d.Contains("It is not changed"));
        Assert.DoesNotContain(r.Infos, i => i.Contains("is built alongside"));

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        // The draw section remains because routing/suppression ownership is independent of recovery.
        Assert.Contains($"[TextureOverride_Cap_vesna_cloth]\nhash = {SkinnedIb("sc.bundle", "c_vesna01_cloth_lod0")}\nmatch_priority = 0\n{DrawGuard(ini, SkinnedIb("sc.bundle", "c_vesna01_cloth_lod0"))}", ini);
        var clothSection = SectionBody(ini, "[TextureOverride_Cap_vesna_cloth]");
        Assert.DoesNotContain("Resource_vesna_cloth_Posed", clothSection);
        Assert.DoesNotContain("Resource_vesna_cloth_CB", clothSection);
        Assert.DoesNotContain("[CustomShaderRecover_vesna_cloth_vesna_body]", ini);
        Assert.False(File.Exists(Path.Combine(r.OutDir, "vesna_cloth_cpinv.buf")));
        Assert.False(File.Exists(Path.Combine(r.OutDir, "vesna_cloth_map_vesna_body.buf")));
        Assert.False(File.Exists(Path.Combine(r.OutDir, "recover_vesna_cloth_cs.hlsl")));
        var paletteLine = Assert.Single(r.Diagnostics,
            d => d.StartsWith("palette: vesna_body/vesna_cloth ", StringComparison.Ordinal));
        Assert.Contains("0/2 rows used - ships nothing", paletteLine, StringComparison.Ordinal);
        Assert.NotEmpty(SkipGuards(SectionBody(ini, "[TextureOverride_Cap_vesna_body]")));
        // and the tier that needed it recovers rather than being left vanilla
        Assert.Contains("[TextureOverride_Cap_vesna_body_lod1]", ini);
    }

    [Fact]
    public void A_tier_bone_the_tier_never_poses_leaves_the_pool_alone()
    {
        // The body's lod1 TABLES a cloth bone that moves none of its vertices. A cloth that could have
        // covered it stays out: the pool would have bought a capture, an operator and a cb slot to pose
        // nothing, and the emitter has to build the tier's scatter map without that bone's union slot.
        var env = MakeSkinnedEnv(clothWearer: true, clothTier: true,
            bodyTierTabledOnly: new[] { ClothBones[0] });
        var p = NewProject("TierTabledOnly");
        WriteDonorGlb();
        AddReplaceTarget(p);
        var lines = new List<string>();

        var r = ReleasedBuild.Build(p, env, _out, lines.Add, zip: false, mode: BuildMode.Compatibility);

        Assert.Contains(r.Diagnostics, d => d == "pool (vesna_body): c_vesna01_body_lod0 (anchor c_vesna01_body_lod0)");
        Assert.DoesNotContain(r.Diagnostics, d => d.Contains("is built alongside"));
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        Assert.DoesNotContain("[TextureOverride_Cap_vesna_cloth]", ini);
        // the tier still recovers — the unposed bone cost it nothing
        Assert.Contains("[TextureOverride_Cap_vesna_body_lod1]", ini);
    }

    [Fact]
    public void A_carrier_from_another_outfit_state_classifies_merged_and_builds_with_a_friendly_warning()
    {
        // The only part carrying the bone the body's lod1 poses is the DORM cloth, which never draws in
        // the frames this body draws in. Pooling it would pair the body's lod1 against a capture that
        // never fires, so its table classifies the row as merged without becoming a pool source. This
        // fixture has a null skeleton, pinning the build-log-only no-suffix diagnostic and its hash.
        var tierBones = BodyBones.Append(ClothBones[0]).ToArray();
        var env = MakeSkinnedEnv(clothWearer: true, clothTier: true, clothTail: "_Dorm",
            bodyTierBones: tierBones);
        var p = NewProject("TierCrossContext");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        Assert.Equal(
            CoreStrings.EmitterMergedTierWarning("body", "'cloth_Dorm'"),
            Assert.Single(r.Warnings,
                CatalogShape.Of(CoreStrings.EmitterMergedTierWarning(CatalogShape.Any, CatalogShape.Any)).IsMatch));
        Assert.Contains(r.Diagnostics, d => d.Contains(
            "affected part 'c_vesna01_body_lod0'; tier mesh 'c_vesna01_body_lod1'; owning parts "
            + "'c_vesna01_cloth_lod0_Dorm'; bones no matching chain suffix (0x00000201)",
            StringComparison.Ordinal));
        var map = File.ReadAllBytes(Path.Combine(r.OutDir, "vesna_body_lod1_map_vesna_body.buf"));
        AssertSentinelAtCompactBone(map, tierBones, ClothBones[0]);
    }

    [Fact]
    public void A_carrier_that_does_not_draw_at_the_asking_tier_classifies_merged_and_builds()
    {
        // Same bone, same carrier, but the cloth ships only a top LOD: the tier chain would fall back to
        // its lod0 recovery, whose capture a frame drawing only the body's lod1 never fires.
        var tierBones = BodyBones.Append(ClothBones[0]).ToArray();
        var env = MakeSkinnedEnv(clothWearer: true, bodyTierBones: tierBones);
        var p = NewProject("TierNoLodMate");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        Assert.Contains(r.Warnings, w => w.Contains(
            "some geometry from 'cloth'", StringComparison.Ordinal));
        var map = File.ReadAllBytes(Path.Combine(r.OutDir, "vesna_body_lod1_map_vesna_body.buf"));
        AssertSentinelAtCompactBone(map, tierBones, ClothBones[0]);
    }

    [Fact]
    public void A_tier_bone_no_readable_sibling_tables_classifies_lod1_only_and_builds_silently()
    {
        // Nothing in the outfit carries the bone, so there is no pool that poses this tier. The refusal
        // says what was needed and not found rather than reporting a union that came up short.
        var tierBones = BodyBones.Append(ClothBones[0]).ToArray();
        var env = MakeSkinnedEnv(bodyTierBones: tierBones);
        var p = NewProject("TierUncovered");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        Assert.DoesNotContain(r.Warnings,
            CatalogShape.Of(CoreStrings.EmitterMergedTierWarning(CatalogShape.Any, CatalogShape.Any)).IsMatch);
        var map = File.ReadAllBytes(Path.Combine(r.OutDir, "vesna_body_lod1_map_vesna_body.buf"));
        AssertSentinelAtCompactBone(map, tierBones, ClothBones[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_same_tier_world_warns_for_a_posing_sibling_and_is_silent_for_a_tabling_only_sibling(
        bool siblingPoses)
    {
        var tierBones = BodyBones.Append(ClothBones[0]).ToArray();
        var env = MakeSkinnedEnv(clothWearer: true,
            bodyTierBones: tierBones,
            clothBoneHashes: siblingPoses ? ClothBones : new[] { ClothBones[1] },
            clothTabledOnly: siblingPoses ? null : new[] { ClothBones[0] });
        var p = NewProject(siblingPoses ? "TierSiblingPoses" : "TierSiblingTables");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        if (siblingPoses)
            Assert.Contains(r.Warnings,
                CatalogShape.Of(CoreStrings.EmitterMergedTierWarning(CatalogShape.Any, "'cloth'")).IsMatch);
        else
            Assert.DoesNotContain(r.Warnings,
                CatalogShape.Of(CoreStrings.EmitterMergedTierWarning(CatalogShape.Any, CatalogShape.Any)).IsMatch);
        var map = File.ReadAllBytes(Path.Combine(r.OutDir, "vesna_body_lod1_map_vesna_body.buf"));
        AssertSentinelAtCompactBone(map, tierBones, ClothBones[0]);
    }

    [Fact]
    public void A_merged_own_tier_keeps_the_chain_suffix_in_the_log_and_out_of_the_warning()
    {
        const string suffix = "Shoes01_L/Shoes02_L";
        uint foldedBone = BoneTable.Hash(suffix);
        var tierBones = BodyBones.Append(foldedBone).ToArray();
        var skeleton = new SubjectSkeleton(new[]
        {
            new SubjectBone("Prefab", -1),
            new SubjectBone("Toes_L", 0),
            new SubjectBone("Shoes01_L", 1),
            new SubjectBone("Shoes02_L", 2),
        });
        var env = MakeSkinnedEnv(clothWearer: true,
            bodyTierBones: tierBones,
            clothBoneHashes: new[] { foldedBone }, skeleton: skeleton);
        var p = NewProject("TierMergedNamed");
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string warning = Assert.Single(r.Warnings,
            CatalogShape.Of(CoreStrings.EmitterMergedTierWarning(CatalogShape.Any, CatalogShape.Any)).IsMatch);
        Assert.Equal(
            CoreStrings.EmitterMergedTierWarning("body", "'cloth'"),
            warning);
        Assert.DoesNotContain("Shoes01_L/Shoes02_L", warning, StringComparison.Ordinal);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("0x", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(r.Diagnostics, d => d.Contains("tier mesh 'c_vesna01_body_lod1'", StringComparison.Ordinal)
            && d.Contains($"'Shoes01_L/Shoes02_L' (0x{foldedBone:x8})", StringComparison.Ordinal));
        var map = File.ReadAllBytes(Path.Combine(r.OutDir, "vesna_body_lod1_map_vesna_body.buf"));
        AssertSentinelAtCompactBone(map, tierBones, foldedBone);
    }

    [Fact]
    public void A_replace_that_hides_when_off_keeps_its_key_off_the_suppression_and_on_the_draw_in_compatibility_mode()
    {
        // The off-meaning travels from the change list's own binding to the emitted gates: the suppression
        // answers to the mod's key alone, so the part is absent while the change's key is down.
        var env = MakeSkinnedEnv();
        var p = NewProject("HidesWhenOff");
        WriteDonorGlb();
        AddReplaceTarget(p);
        p.Info.ToggleKey = "F6";
        p.SetChangeKey("Vesna", "VesnaSSR01", "c_vesna01_body_lod0", EditVerbs.Replace, "F7",
            hideWhenOff: true);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        string body = SectionBody(ini, "[TextureOverride_Cap_vesna_body]");
        Assert.All(SkipGuards(body), g =>
        {
            Assert.Contains("if $zz_key_f6 == 0", g);
            Assert.DoesNotContain("if $zz_key_f7 == 0", g);
        });
        Assert.Contains("if $zz_key_f6 == 0\nif $zz_key_f7 == 0\nrun = CustomShaderPoseBlock_vesna_body_", body);
    }

    [Fact]
    public void A_replace_that_reverts_to_vanilla_keeps_its_key_on_both_in_compatibility_mode()
    {
        var env = MakeSkinnedEnv();
        var p = NewProject("RevertsToVanilla");
        WriteDonorGlb();
        AddReplaceTarget(p);
        p.Info.ToggleKey = "F6";
        p.SetChangeKey("Vesna", "VesnaSSR01", "c_vesna01_body_lod0", EditVerbs.Replace, "F7");

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string body = SectionBody(File.ReadAllText(Path.Combine(r.OutDir, "mod.ini")),
            "[TextureOverride_Cap_vesna_body]");
        Assert.NotEmpty(SkipGuards(body));
        Assert.All(SkipGuards(body), g =>
        {
            Assert.Contains("if $zz_key_f6 == 0", g);
            Assert.Contains("if $zz_key_f7 == 0", g);
        });
    }

    /// <summary>The frozen fixture's project built in compatibility mode: release 0.5's folder, pinned by its
    /// own golden beside the default mode's.</summary>
    [Fact]
    public void A_representative_schema_1_output_folder_matches_the_frozen_fixture_in_compatibility_mode()
    {
        var env = MakeSkinnedEnv() with
        {
            ShaderSlotCatalogFile = Path.Combine(ProjectGoldenDir(), "frozen_charps_26109_r2.json"),
        };
        var project = NewProject("Legacy Output");
        WriteDonorGlb();
        AddReplaceTarget(project);
        project.SetChangeKey("Vesna", "VesnaSSR01", "c_vesna01_body_lod0",
            EditVerbs.Replace, "F7", hideWhenOff: true, startsOff: true);

        var built = ReleasedBuild.Build(project, env, _out, zip: false, mode: BuildMode.Compatibility);
        AssertOutputMatchesGolden(built.OutDir, "legacy_build_compatibility_v1.json");
    }

    // ---- several parts in one pool, reached through the replaced part's own table ----------------------
    // A Replace weights only its own part's bones, and a part's table lists bones it does not move. A donor
    // weighting such a bone pools the part that moves it. In each fixture below the replaced part tables
    // the bones the donor rides on its pool mate (the bodyTabledOnly and mateTabledOnly knobs) and moves
    // none of them.

    /// <summary>The same foreign hide over a retextured part the replacement also POOLS. Pooling holds
    /// the part's vanilla draw running — the retexture repaints it, and the pipeline suppresses only what
    /// it replaces — while the hide section loop leaves pooled slots to the capture sections. So the
    /// hiding position has exactly one place to land: the capture section that draw already owns, beside
    /// whatever the pipeline's own gate put there. Without it the authored hide does nothing at all, and
    /// nothing says so.</summary>
    [Theory]
    [InlineData(BuildMode.Compatibility, false)]
    [InlineData(BuildMode.Automatic, false)]
    [InlineData(BuildMode.Automatic, true)]
    public void A_hidden_retextured_part_the_replacement_pools_skips_in_its_capture_section(BuildMode mode, bool rooted)
    {
        var env = WithExactIdentities(MakeSkinnedEnv(poolMate: true, mateTabledOnly: BodyBones));
        if (rooted) env = Rooted(env);
        var p = NewProject("HiddenPooledRetex");
        // the donor rides bones of BOTH parts, so the mate's Replace pools the retextured body
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p, "c_vesna01_mate_lod0");
        AddEditedTexture(p);

        var r = ModBuilder.Build(
            Authored(p, env, HideTheBodyFrom("c_vesna01_mate_lod0")), env, _out, zip: false,
            mode: mode);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        // pooled, so the body has no hide section of its own to carry the skip
        Assert.DoesNotContain("[TextureOverride_Hide_", ini);
        // and the hiding position skips it in the one section its draw does own
        string cap = IniSection(ini, "[TextureOverride_Cap_vesna_body]");
        Assert.Contains("if $zz_key_f7 == 1\nhandling = skip\nendif\n", cap);
        if (rooted)
        {
            // The recovery ring takes only CPU poses. The keyed hide must also work on a GPU draw.
            Assert.Matches(@"if vb0 == \d+\n\$zz_cpu_draw = 1\n(?:if [^\n]*\n)?run = CustomShaderRingBlock_vesna_body", cap);
            Assert.Contains("if $zz_cpu_draw\n", IniSection(ini, "[Present]"));
            Assert.Contains("$zz_cpu_draw = 0", IniSection(ini, "[Present]"));
        }
        else if (mode == BuildMode.Automatic)
            Assert.Matches(@"if vb0 == \d+\nResource_vesna_body_Posed = ref vb0\nResource_vesna_body_CB = copy vs-cb1", cap);
        Assert.All(SkipGuards(cap), guards => Assert.DoesNotContain(guards, line => line.Contains("vb0 ==")));
        // once: the pipeline's own gate suppresses what it REPLACES, and the body is not that
        Assert.Single(Regex.Matches(cap, Regex.Escape("handling = skip")));
        // the retexture ships exactly as it did — a rebind of the stock resource, under no gate
        string retex = IniSection(ini, "[TextureOverride_Retex_");
        Assert.Contains("this = Resource_Rtx0\n", retex);
        Assert.DoesNotContain("if $zz_key", retex);
    }

    /// <summary>The same account for a part with no content of its own that a replacement POOLS. The
    /// pooling pipeline captures its draw for recovery, so the hide has one section to land in — and it
    /// lands there as a guarded skip per hiding position, not as the pipeline's own suppression. The part
    /// keeps drawing in every position nobody hid it in.</summary>
    [Fact]
    public void A_pooled_parts_hide_gated_to_one_position_skips_only_there()
    {
        var env = WithExactIdentities(MakeSkinnedEnv(poolMate: true, mateTabledOnly: BodyBones));
        var p = NewProject("PooledGatedHide");
        // the donor rides bones of BOTH parts, so the mate's Replace pools the body
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p, "c_vesna01_mate_lod0");
        p.SetHidden("Vesna", "VesnaSSR01", "c_vesna01_body_lod0", hidden: true);

        var r = ModBuilder.Build(Authored(p, env, project =>
        {
            var body = Slot("c_vesna01_body_lod0");
            string hide = project.EditDefinitions.Single(edit =>
                edit.Kind == EditDefinitionKind.Hide && edit.Target.SameAs(body)).Id;
            project.Always.Remove(hide);
            project.Keyed(Slot("c_vesna01_mate_lod0"), "F7").States[1].ActiveEditIds.Add(hide);
        }), env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        // pooled, so the body has no hide section of its own to carry the skip
        Assert.DoesNotContain("[TextureOverride_Hide_", ini);
        var guards = SkipGuards(SectionBody(ini, "[TextureOverride_Cap_vesna_body]"));
        // exactly one, on the position that hides it: the pipeline suppresses what it REPLACES, and the
        // body is not that
        Assert.Equal(new[] { "if $zz_key_f7 == 1" }, Assert.Single(guards));
    }

    [Fact]
    public void Two_pool_parts_sharing_one_index_buffer_refuse()
    {
        // One capture section serves one hash: two pool parts on the same ib would alias each
        // other's posed captures, so the build refuses rather than ship wrong geometry.
        var env = MakeSkinnedEnv(twinPart: true, bodyTabledOnly: TwinBones);
        var p = NewProject("SwapTwin");
        WriteDonorGlb(bones: BodyBones.Concat(TwinBones).ToArray());
        AddReplaceTarget(p);

        var ex = Assert.Throws<AuthoredRefusalException>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: BuildMode.Compatibility));
        Assert.Matches(CatalogShape.Of(CoreStrings.BuildClaimantsNotTellableApart(CatalogShape.Any, CatalogShape.Any)),
            ex.Message);
    }

    [Fact]
    public void A_wardrobe_sibling_is_excluded_from_the_pool_and_named_in_the_refusal()
    {
        // End to end through BuildEnv.PartSchemeFor: the scheme marks body2 a wardrobe option, the
        // presence filter keeps it out of the body's pool, and a donor riding the bones only it moves is
        // told so. The uvSeed keeps the two signature-separable, so no twin refusal fires ahead of this one.
        var env = MakeSkinnedEnv(twinPart: true, twinPartUvSeed: 7, bodyTabledOnly: TwinBones);
        env = env with
        {
            PartSchemeFor = stem => stem == "VesnaSSR01"
                ? new[]
                {
                    new Remold.Core.Tables.PartScheme.Slot(1, new[]
                    {
                        new Remold.Core.Tables.PartScheme.Variant(11, true, new[] { "body2" }),
                        new Remold.Core.Tables.PartScheme.Variant(12, false, new[] { "body9" }),
                    }),
                }
                : null,
        };
        var p = NewProject("WardrobePool");
        WriteDonorGlb(bones: BodyBones.Concat(TwinBones).ToArray());
        AddReplaceTarget(p);

        var ex = Assert.ThrowsAny<Exception>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: BuildMode.Compatibility));
        Assert.Contains("'body2' · it is a wardrobe option", ex.Message);
    }

    [Fact]
    public void A_shadow_off_sibling_is_excluded_from_the_pool_and_named_in_the_refusal()
    {
        // End to end through the roster probe: body2's renderer is outside the shadow pass, so the probe
        // must carry that flag onto PoolDerive.PartBones for the third exclusion to fire, and the donor
        // riding the bones only it moves is told which part it landed on. Pins ModBuilder's
        // `CastsShadows: p.CastsShadows` pass-through — without it every part reads as casting and body2
        // pools as normal. The uvSeed keeps the two signature-separable, so no twin refusal fires ahead of
        // it, and no scheme is wired, so the presence rule that precedes this one admits body2.
        var env = MakeSkinnedEnv(twinPart: true, twinPartUvSeed: 7, twinPartShadowOff: true,
            bodyTabledOnly: TwinBones);
        var p = NewProject("ShadowOffPool");
        WriteDonorGlb(bones: BodyBones.Concat(TwinBones).ToArray());
        AddReplaceTarget(p);

        var ex = Assert.ThrowsAny<Exception>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: BuildMode.Compatibility));

        Assert.Contains("'body2' · it casts no shadow, so the game stops drawing it the "
            + "moment it leaves the camera, and only a mesh edit on that part itself can use it", ex.Message);
    }

    [Fact]
    public void An_ambiguous_pool_part_whose_base_color_separates_it_captures_behind_a_guard()
    {
        // The ambiguous mesh is a Leave the Replace leans on for recovery, not the target. Its capture
        // would otherwise hold whichever of the two drew last; the guard keeps it to its own draws.
        var env = MakeSkinnedEnv(poolMate: true, clothWearer: true, clothTwinsMate: true, clothOwnAlbedo: true,
            bodyTabledOnly: MateBones);
        var p = NewProject("SwapPoolGuard");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        string shared = SkinnedIb("sm.bundle", "c_vesna01_mate_lod0");
        Assert.Equal(SkinnedIb("sc.bundle", "c_vesna01_cloth_lod0"), shared);
        string v = $"zz_tw_{SelectorKey(ini, shared)}";
        // roster order numbers the siblings, so the cloth answers 1 and the pooled mate 2
        int cloth = MigotoEmitter.RetexTag(_altTexHash), mate = MigotoEmitter.RetexTag(_stockTexHash);
        string cap = SectionOn(ini, shared);
        Assert.Contains($"$zz_t = ps-t0\nif $zz_t == {cloth}\n${v} = 1\nendif\n"
            + $"if $zz_t == {mate}\n${v} = 2\nendif\n", cap);
        Assert.Contains($"if ${v} == 2\nResource_vesna_mate_Posed = ref vb0\n", cap);
        Assert.Contains(r.Diagnostics, d => d.Contains("'mate' shares a draw signature with 'cloth'"));
        AssertTwinVerdictIsProbedWhereItIsTested(ini);
        AssertStickyVerdictsSurviveTheFrame(ini);
    }

    [Fact]
    public void An_ambiguous_pool_tier_whose_base_color_separates_it_is_guarded_rather_than_left_vanilla()
    {
        // The mate's lod1 draws on the body lod1's index buffer, so a capture on that hash would hold
        // whichever of the two drew last. The two parts bind different base colors, so the tier keeps
        // its section behind a guard instead of standing down to a vanilla draw.
        var env = MakeSkinnedEnv(poolMate: true, mateTierTwin: true, mateOwnAlbedo: true, bodyTabledOnly: MateBones);
        var p = NewProject("TierTwinGuard");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        string tierIb = SkinnedIb("s1.bundle", "c_vesna01_body_lod1");
        Assert.Equal(SkinnedIb("smt.bundle", "c_vesna01_mate_lod1"), tierIb);
        string v = $"zz_tw_{SelectorKey(ini, tierIb)}";
        Assert.DoesNotContain(r.Warnings,
            CatalogShape.Of(CoreStrings.BuildTierKeepsOriginal(CatalogShape.Any, CatalogShape.Any, CatalogShape.Any)).IsMatch);
        Assert.DoesNotContain(r.Warnings,
            CatalogShape.Of(CoreStrings.BuildTierUnprepared(CatalogShape.Any, CatalogShape.Any, CatalogShape.Any)).IsMatch);
        Assert.Contains("[TextureOverride_Cap_vesna_body_lod1]", ini);
        Assert.Contains($"global ${v} = 0\n", ini);
        string tier = SectionOn(ini, tierIb);
        Assert.Contains($"$zz_t = ps-t0\nif $zz_t == {MigotoEmitter.RetexTag(_stockTexHash)}\n${v} = 1\nendif\n"
            + $"if $zz_t == {MigotoEmitter.RetexTag(_altTexHash)}\n${v} = 2\nendif\n", tier);
        Assert.Contains($"if ${v} == 1\nResource_vesna_body_lod1_Posed = ref vb0\n", tier);
        AssertTwinVerdictIsProbedWhereItIsTested(ini);
        AssertStickyVerdictsSurviveTheFrame(ini);
    }

    [Fact]
    public void A_sighting_on_a_guarded_capture_section_records_ahead_of_the_guard()
    {
        // Presence is what the sighting records, and EITHER sibling's draw proves the outfit is on
        // screen. Inside the guard it would miss every frame the other sibling drew, and the latch would
        // read the outfit as absent.
        var env = MakeSkinnedEnv(poolMate: true, clothWearer: true, clothTwinsMate: true, clothOwnAlbedo: true,
            bodyTabledOnly: MateBones);
        string body = SkinnedIb("s0.bundle", "c_vesna01_body_lod0");
        string shared = SkinnedIb("sm.bundle", "c_vesna01_mate_lod0");
        env = env with
        {
            Sharing = Measured(new Dictionary<string, int[]> { [body] = new[] { 0, 1 } },
                new Dictionary<int, string[]> { [0] = new[] { shared } }),
        };
        var p = NewProject("SwapGuardSighting");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        Assert.DoesNotContain("[TextureOverride_Witness_", ini);
        // the OUTFIT sighting rides ahead of the guard (either sibling's draw proves the outfit is on
        // screen); the MESH latch sights INSIDE it — it witnesses the same event as the capture it
        // gates, and a sibling's draw captures nothing, so it must not read as presence
        Assert.Contains($"[TextureOverride_Cap_vesna_mate]\nhash = {shared}\nmatch_priority = 0\n{DrawGuard(ini, shared)}"
            + "$zz_seen_vesnassr01 = 1\n$zz_t = ps-t0\n", ini);
        Assert.Contains("Resource_vesna_mate_Posed = ref vb0\n"
            + "Resource_vesna_mate_CB = copy vs-cb1\n$zz_seen_src_vesna_mate = 1\n",
            SectionOn(ini, shared));
        AssertTwinVerdictIsProbedWhereItIsTested(ini);
        AssertStickyVerdictsSurviveTheFrame(ini);
    }

    [Fact]
    public void A_prefab_marked_part_keeps_its_own_mechanism_when_a_timeline_names_it_too()
    {
        // PRECEDENCE. Both inputs name body2: the prefab's own coat list, and a timeline hide list. The
        // part's own marker answers first, so the refusal teaches the mechanism that is actually resident
        // on the model rather than the one the build happened to read afterwards. Pins the
        // `if (part.Visibility != None) return part.Visibility;` line — without it the answer falls
        // through to the timeline and the refusal names the wrong data.
        var env = WithTimelineHides(
            MakeSkinnedEnv(twinPart: true, twinPartUvSeed: 7,
                twinPartVisibility: Remold.Core.Model.VisibilityOverride.CoatList, bodyTabledOnly: TwinBones),
            "c_vesna01_body2_lod0");
        var p = NewProject("VisibilityPrecedence");
        WriteDonorGlb(bones: BodyBones.Concat(TwinBones).ToArray());
        AddReplaceTarget(p);

        var ex = Assert.ThrowsAny<Exception>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: BuildMode.Compatibility));

        Assert.Contains("'body2' · the dorm dresses it on and off separately from the "
            + "scene, so only a mesh edit on that part itself can use it", ex.Message);
        // …and NOT the timeline's sentence, which is what a lost precedence would print
        Assert.DoesNotContain("a dorm scene can hide or reveal it mid-pose", ex.Message);
    }

    [Fact]
    public void A_timeline_naming_only_a_parts_SIBLING_TIER_still_demotes_the_whole_part()
    {
        // A timeline that can flip any ONE of a part's draws makes the whole part unsafe to lean on, so
        // every tier name is offered to the match — not just the representative's. Here the hide list
        // names ONLY c_vesna01_mate_lod1, and the part's own slot name appears in no list. Pins the
        // sibling-tier arm of VisibilityOf; without it the mate reads as unwithheld and pools as normal.
        // The control is A_timeline_naming_no_node_of_the_part_leaves_it_pooled below.
        var env = WithTimelineHides(MakeSkinnedEnv(poolMate: true, mateTier: true, bodyTabledOnly: MateBones),
            "c_vesna01_mate_lod1");
        var p = NewProject("TimelineTierDemotion");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);

        var ex = Assert.ThrowsAny<Exception>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: BuildMode.Compatibility));

        Assert.Contains("'mate' · a dorm scene can hide or reveal it mid-pose, so only a "
            + "mesh edit on that part itself can use it", ex.Message);
    }

    [Fact]
    public void A_timeline_naming_no_node_of_the_part_leaves_it_pooled()
    {
        // The control for the test above: the SAME fixture and a timeline that really is read, naming a
        // node this outfit does not carry. So it is the tier's name matching, and not the mere presence
        // of a timeline resolver, that decided the demotion.
        var env = WithTimelineHides(MakeSkinnedEnv(poolMate: true, mateTier: true, bodyTabledOnly: MateBones),
            "c_vesna01_nosuchnode_lod1");
        var p = NewProject("TimelineNoMatch");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        Assert.False(string.IsNullOrEmpty(r.OutDir));
    }

    [Fact]
    public void A_pooled_companion_writes_its_verdict_inside_its_own_capture_section()
    {
        // The donor rides the companion too, so its ib already owns a capture section. A second override
        // on that hash would be dropped at parse time, so the sighting rides the capture — ahead of
        // everything else in it, as a latch sighting does.
        var env = WithWardrobeScheme(MakeSkinnedEnv(wardrobe: new() { DressTabledOnly = Belt1Bones }));
        var p = NewProject("WardrobePooledWitness");
        WriteDonorGlb(bones: DressBones.Concat(Belt1Bones).ToArray());
        AddReplaceTarget(p, "c_vesna01_dress1_lod0");

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        string v = $"zz_tw_{SelectorKey(ini, SkinnedIb("sd1.bundle", "c_vesna01_dress1_lod0"))}";
        string belt1 = SkinnedIb("sb1.bundle", "c_vesna01_belt1_lod0");
        Assert.Contains($"[TextureOverride_Cap_vesna_belt1]\nhash = {belt1}\nmatch_priority = 0\n{DrawGuard(ini, belt1)}${v} = 1\n"
            + "Resource_vesna_belt1_Posed = ref vb0\n", ini);
        Assert.DoesNotContain($"[TextureOverride_TwinWit_{SelectorKey(ini, belt1)}]", ini);
        // the unpooled option's companion still mints one
        Assert.Contains($"[TextureOverride_TwinWit_{SelectorKey(ini, SkinnedIb("sb2.bundle", "c_vesna01_belt2_lod0"))}]", ini);
    }

    [Fact]
    public void A_replacement_hosted_away_from_its_part_warns_about_the_foreign_material()
    {
        // The donor's weights reach only bones the body tables and never moves. The mate tables and moves
        // all of them and comes later in roster order, so it hosts the draw — the replacement renders in
        // the mate's material, and the modder hears it as a warning, never as a silently repainted mesh in
        // game.
        var env = MakeSkinnedEnv(poolMate: true, bodyTabledOnly: MateBones);
        var p = NewProject("SwapForeignAnchor");
        WriteDonorGlb(bones: MateBones);
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        Assert.Contains("pool (vesna_body): c_vesna01_body_lod0, c_vesna01_mate_lod0 (anchor c_vesna01_mate_lod0)",
            r.Diagnostics);
        Assert.Single(r.Warnings, CatalogShape.Of(CoreStrings.BuildDrawnAsOtherPart(CatalogShape.Any, CatalogShape.Any))
            .IsMatch);
        Assert.Contains(CoreStrings.BuildDrawnAsOtherPart("body", "mate"), r.Warnings);
    }

    [Fact]
    public void An_unposed_bone_a_held_back_part_tables_names_that_part_and_why()
    {
        // The build itself removed the part that moves those bones, so telling the author nothing moves
        // them would blame them for a hole the build made.
        var env = MakeSkinnedEnv(facePart: true, bodyTabledOnly: FaceBones);
        var p = NewProject("SwapAcross");
        WriteDonorGlb(bones: BodyBones.Concat(FaceBones).ToArray());
        AddReplaceTarget(p);

        var ex = Assert.Throws<AuthoredRefusalException>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: BuildMode.Compatibility));

        Assert.Contains("is weighted to 2 bones that no part in the build moves", ex.Message);
        Assert.Contains("'face' · " + CoreStrings.SkinReasonBlendShapes(21), ex.Message);
    }

    [Fact]
    public void A_held_back_part_of_unknown_bones_is_named_over_any_unposed_bone()
    {
        // Nothing read off the part, so nothing rules it out as the one moving the bone.
        var env = MakeSkinnedEnv(ghostPart: true, bodyTabledOnly: new uint[] { 0x00000909 });
        var p = NewProject("SwapGhost");
        WriteDonorGlb(bones: BodyBones.Append(0x00000909u).ToArray());
        AddReplaceTarget(p);

        var ex = Assert.Throws<AuthoredRefusalException>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: BuildMode.Compatibility));

        Assert.Contains("'ghost' · the game files for part", ex.Message);
    }

    [Fact]
    public void A_part_whose_weights_cant_be_read_is_held_back_with_the_bones_it_owns()
    {
        // The weight read fails past the skin rule, and the bone table was already in hand. Losing it
        // would make the part a suspect in every unposed-bone refusal on this subject and put the read's
        // own .NET text where the diagnosis belongs.
        var env = MakeSkinnedEnv(unreadableWeightsPart: true, bodyTabledOnly: new uint[] { 0x00000909 });
        var p = NewProject("SwapUnread");
        WriteDonorGlb(bones: BodyBones.Append(0x00000909u).ToArray());
        AddReplaceTarget(p);

        var ex = Assert.Throws<AuthoredRefusalException>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: BuildMode.Compatibility));

        Assert.Equal(CoreStrings.BuildUnposedBones_One("body", 1), ex.Message);
    }

    [Fact]
    public void A_part_whose_weights_cant_be_read_never_reaches_the_pool()
    {
        // Offered without a measured posed set, the part would answer the posed gate from its TABLE —
        // exactly the answer that gate exists to refuse. It stays out, and the build log carries the read.
        var env = MakeSkinnedEnv(unreadableWeightsPart: true, bodyTabledOnly: UnreadBones);
        var p = NewProject("SwapUnreadPool");
        WriteDonorGlb(bones: BodyBones.Concat(UnreadBones).ToArray());
        AddReplaceTarget(p);

        var ex = Assert.Throws<AuthoredRefusalException>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: BuildMode.Compatibility));

        Assert.Contains("'unread' · " + CoreStrings.SkinReasonWeightsUnread, ex.Message);
        Assert.DoesNotContain("poses", ex.Message);
    }

    [Fact]
    public void A_shared_animation_source_does_not_describe_the_private_replacement_as_shared()
    {
        var env = MakeSkinnedEnv(poolMate: true, bodyTabledOnly: MateBones);
        string body = SkinnedIb("s0.bundle", "c_vesna01_body_lod0");
        string mate = SkinnedIb("sm.bundle", "c_vesna01_mate_lod0");
        env = env with
        {
            Sharing = Measured(new Dictionary<string, int[]> { [mate] = new[] { 0, 1 } },
                new Dictionary<int, string[]> { [0] = new[] { body } }),
        };
        var p = NewProject("PrivateReplacement");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);

        var result = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        Assert.Contains(result.Diagnostics, d => d.Contains("pool (") && d.Contains("mate"));
        Assert.DoesNotContain(result.Infos, CatalogShape.Of(
            CoreStrings.BuildReplacementSharesMeshes(CatalogShape.Any, CatalogShape.Any, CatalogShape.Any)).IsMatch);
        Assert.Contains("$zz_gate_vesnassr01", File.ReadAllText(Path.Combine(result.OutDir, "mod.ini")));
    }

    [Fact]
    public void A_scoped_retexture_on_a_pooled_leave_binds_inside_that_parts_capture_section()
    {
        // The retextured part rides the Replace's pool as a Leave, so its ib already owns a capture
        // section. The scoped bind block is self-contained (save, probe, bind, restore), so it runs
        // there rather than minting a second override on the same hash.
        var env = MakeSkinnedEnv(poolMate: true, bodyTabledOnly: MateBones);
        string mate = SkinnedIb("sm.bundle", "c_vesna01_mate_lod0");
        env = env with
        {
            Sharing = Measured(new Dictionary<string, int[]>(), new Dictionary<int, string[]>(),
                tex: new Dictionary<string, int[]> { [_stockTexHash] = new[] { 0, 1 } }),
        };
        var p = NewProject("SwapLeaveRetex");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);
        AddEditedTexture(p, user: "c_vesna01_mate_lod0");

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        Assert.DoesNotContain("[TextureOverride_RetexScope_", ini);
        // the block landed in the capture section that owns the mate's hash, after its chain lines
        string cap = ini[ini.IndexOf($"hash = {mate}", StringComparison.Ordinal)..];
        cap = cap[..cap.IndexOf("\n\n", StringComparison.Ordinal)];
        Assert.Contains("Resource_RtxSave0 = ref ps-t0\n", cap);
        Assert.Contains($"if $zz_rt == {MigotoEmitter.RetexTag(_stockTexHash)}\n$zz_rslot = 0\nendif\n", cap);
        Assert.Contains("if $zz_rslot == 0\nps-t0 = Resource_Rtx0\n$zz_bt0 = 1\nendif\n", cap);
        // the section draws the game's draw itself and restores before it, as every draw-scoped bind on
        // a part the mod does not replace does
        Assert.Contains("if $zz_bt0 == 1\nps-t0 = Resource_RtxSave0\nendif\n", cap);
        Assert.DoesNotContain("post ", cap);
        // the tag section the probe reads back still stands on its own
        Assert.Contains($"[TextureOverride_RetexTag_{_stockTexHash}]", ini);
    }

    [Fact]
    public void Two_pipelines_pooling_meshes_that_share_an_index_buffer_refuse()
    {
        // The refusal has to span the whole build, not one Replace: the capture sections are merged by
        // hash ACROSS pipelines, so two subjects' pools colliding aliases just as badly as one pool's.
        var env = MakeTwoSubjectSharedPoolEnv();
        var p = NewProject("TwoPools");
        p.Selection.Add(new SelectionEntry { Character = "Karst", Outfit = "KarstDorm" });
        WriteDonorGlb("donor_v.glb", BodyBones.Concat(TwinBones).ToArray());
        WriteDonorGlb("donor_k.glb", ClothBones.Concat(MateBones).ToArray());
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "vBody", ObjectName = "c_vesna01_body_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaSSR01", ReplaceFile = "donor_v.glb",
        });
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "kBody", ObjectName = "c_karst01_torso_lod0",
            SubjectCharacter = "Karst", SubjectOutfit = "KarstDorm", ReplaceFile = "donor_k.glb",
        });

        var ex = Assert.Throws<AuthoredRefusalException>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: BuildMode.Compatibility));

        Assert.Matches(CatalogShape.Of(CoreStrings.BuildClaimantsNotTellableApart(CatalogShape.Any, CatalogShape.Any)),
            ex.Message);
        Assert.Contains("KarstDorm", ex.Message);
        Assert.Contains("VesnaSSR01", ex.Message);
    }

    [Fact]
    public void Two_pipelines_whose_tiers_share_an_index_buffer_refuse()
    {
        var env = MakeTwoSubjectSharedTierEnv();
        var p = NewProject("TwoTiers");
        p.Selection.Add(new SelectionEntry { Character = "Karst", Outfit = "KarstDorm" });
        WriteDonorGlb("donor_v.glb", BodyBones.Concat(TwinBones).ToArray());
        WriteDonorGlb("donor_k.glb", ClothBones.Concat(MateBones).ToArray());
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "vBody", ObjectName = "c_vesna01_body_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaSSR01", ReplaceFile = "donor_v.glb",
        });
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "kBody", ObjectName = "c_karst01_torso_lod0",
            SubjectCharacter = "Karst", SubjectOutfit = "KarstDorm", ReplaceFile = "donor_k.glb",
        });

        var ex = Assert.Throws<AuthoredRefusalException>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: BuildMode.Compatibility));

        Assert.Matches(CatalogShape.Of(CoreStrings.BuildClaimantsNotTellableApart(CatalogShape.Any, CatalogShape.Any)),
            ex.Message);
        Assert.Contains("KarstDorm", ex.Message);
        Assert.Contains("VesnaSSR01", ex.Message);
        // each outfit's part is named as the Edit page shows it
        Assert.Contains("KarstDorm · acc'", ex.Message);
        Assert.Contains("VesnaSSR01 · acc'", ex.Message);
    }

    [Fact]
    public void Two_replaces_on_one_outfit_ride_one_capture_per_shared_pool_part()
    {
        // Several Replaces on ONE outfit is the shape the app is for, and their pools span the same parts
        // by construction. The second pipeline re-reaches the first's hashes on the very same meshes, so
        // it rides those capture sections — a hash claimed twice by one mesh is not a collision.
        var env = Rooted(MakeSkinnedEnv(poolMate: true, bodyTabledOnly: MateBones, mateTabledOnly: BodyBones));
        var p = NewProject("TwoOnOne");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);
        AddReplaceTarget(p, "c_vesna01_mate_lod0");

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        AssertEveryReferencedFileShips(ini, r.OutDir);
        HlslCheck.EveryShaderCompilesClean(ini, r.OutDir);
        // both Replaces draw each copy from its own pose, each taking the other one's part as a source
        Assert.Contains("if $zz_drew_vesna_mate == 1\n", ini);
        Assert.Contains("run = CustomShaderPosePalette_vesna_mate_vesna_body\n", ini);
        Assert.Contains("if $zz_drew_vesna_body == 1\n", ini);
        Assert.Contains("run = CustomShaderPosePalette_vesna_body_vesna_mate\n", ini);
        Assert.Contains("run = CommandListDraw_vesna_body\n", ini);
        Assert.Contains("run = CommandListDraw_vesna_mate\n", ini);
        Assert.DoesNotContain("zz_done_", ini);
        Assert.Contains(r.Diagnostics, d => d.StartsWith("vesna_body: copies of the replaced part each keep their own pose", StringComparison.Ordinal));
        Assert.Contains(r.Diagnostics, d => d.StartsWith("vesna_mate: copies of the replaced part each keep their own pose", StringComparison.Ordinal));
        // one capture per pooled part, merged across the two pipelines rather than emitted per pipeline: the
        // part's own passes and its ring slot for the other Replace ride the same section
        Assert.Equal(1, SectionsOn(ini, SkinnedIb("s0.bundle", "c_vesna01_body_lod0")));
        Assert.Equal(1, SectionsOn(ini, SkinnedIb("sm.bundle", "c_vesna01_mate_lod0")));
        Assert.Contains("run = CustomShaderRingBlock_vesna_body\n", SectionBody(ini, "[TextureOverride_Cap_vesna_body]"));
        Assert.Contains("run = CustomShaderRingBlock_vesna_mate\n", SectionBody(ini, "[TextureOverride_Cap_vesna_mate]"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(ini, @"^\[CustomShaderRingBlock_vesna_body\]$",
            System.Text.RegularExpressions.RegexOptions.Multiline));
    }

    [Fact]
    public void Two_replaces_on_one_outfit_ride_one_capture_per_shared_tier()
    {
        // The tier walk claims on the pool part's terms, so it rides the same way: both pipelines reach
        // both parts' lod1 tiers, and the second finds each hash held by the mesh it is claiming for.
        var env = Rooted(MakeSkinnedEnv(poolMate: true, mateTier: true, bodyTabledOnly: MateBones,
            mateTabledOnly: BodyBones));
        var p = NewProject("TwoOnOneTiers");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);
        AddReplaceTarget(p, "c_vesna01_mate_lod0");

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        AssertEveryReferencedFileShips(ini, r.OutDir);
        HlslCheck.EveryShaderCompilesClean(ini, r.OutDir);
        Assert.Equal(1, SectionsOn(ini, SkinnedIb("s1.bundle", "c_vesna01_body_lod1")));
        Assert.Equal(1, SectionsOn(ini, SkinnedIb("smo.bundle", "c_vesna01_mate_lod1")));
        // each tier's one section runs its own Replace's passes at that detail level, and the ring slot the
        // other Replace reads it through
        string bodyTier = SectionBody(ini, "[TextureOverride_Cap_vesna_body_lod1]");
        Assert.Contains("run = CustomShaderPoseBlock_vesna_body_lod1_vesna_body\n", bodyTier);
        Assert.Contains("run = CustomShaderPoseAnchorMat_vesna_body\n", PoseRouteEmissionTests.PoseBlock(ini, "vesna_body_lod1_vesna_body"));
        Assert.Contains("run = CustomShaderRingBlock_vesna_body_lod1\n", bodyTier);
        string mateTier = SectionBody(ini, "[TextureOverride_Cap_vesna_mate_lod1]");
        Assert.Contains("run = CustomShaderPoseBlock_vesna_mate_lod1_vesna_mate\n", mateTier);
        Assert.Contains("run = CustomShaderPoseAnchorMat_vesna_mate\n", PoseRouteEmissionTests.PoseBlock(ini, "vesna_mate_lod1_vesna_mate"));
        Assert.Contains("run = CustomShaderRingBlock_vesna_mate_lod1\n", mateTier);
        Assert.DoesNotContain("zz_done_", ini);
    }

    [Fact]
    public void A_pool_mates_uncovered_tier_row_builds_silently_and_keeps_the_original_tier_draw()
    {
        var tierBones = MateBones.Append(ClothBones[0]).ToArray();
        var env = MakeSkinnedEnv(poolMate: true, mateTier: true, mateTierBones: tierBones, bodyTabledOnly: MateBones);
        var p = NewProject("TierMateRow");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        Assert.DoesNotContain(r.Warnings,
            CatalogShape.Of(CoreStrings.EmitterMergedTierWarning(CatalogShape.Any, CatalogShape.Any)).IsMatch);
        var map = File.ReadAllBytes(Path.Combine(r.OutDir, "vesna_mate_lod1_map_vesna_body.buf"));
        AssertSentinelAtCompactBone(map, tierBones, ClothBones[0]);
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        Assert.DoesNotContain("handling = skip",
            SectionBody(ini, "[TextureOverride_Cap_vesna_mate_lod1]"));
    }

    [Fact]
    public void A_target_merged_row_survives_a_mate_first_shared_tier_capture()
    {
        var sharedTierBones = MateBones.Append(ClothBones[0]).ToArray();
        var targetTierBones = BodyBones.Append(ClothBones[0]).ToArray();
        var env = Rooted(MakeSkinnedEnv(clothWearer: true, poolMate: true, mateTierTwin: true,
            bodyTierBones: targetTierBones,
            mateTierBones: sharedTierBones, mateOwnAlbedo: true, poolMateFirst: true,
            mateTierBlendShapes: 1, bodyTabledOnly: MateBones));
        var p = NewProject("TierMateFirstSharedCapture");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);
        var lines = new List<string>();

        var r = ReleasedBuild.Build(p, env, _out, lines.Add, zip: false, mode: BuildMode.Compatibility);

        Assert.Contains(r.Diagnostics, d => d.StartsWith(
            "pool (vesna_body): c_vesna01_mate_lod0, c_vesna01_body_lod0",
            StringComparison.Ordinal));
        Assert.Contains(CoreStrings.EmitterMergedTierWarning("body", "'cloth'"), r.Warnings);
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        Assert.Contains("[TextureOverride_Cap_vesna_body_lod1]", ini);
        var map = File.ReadAllBytes(Path.Combine(r.OutDir, "vesna_body_lod1_map_vesna_body.buf"));
        AssertSentinelAtCompactBone(map, targetTierBones, ClothBones[0]);
        // with the parts it takes rows from placed, the replacement draws each copy from its own pose
        Assert.Contains(r.Diagnostics, d => d.StartsWith("vesna_body: copies of the replaced part each keep their own pose",
            StringComparison.Ordinal));
        AssertEveryReferencedFileShips(ini, r.OutDir);
        HlslCheck.EveryShaderCompilesClean(ini, r.OutDir);
    }

    [Fact]
    public void An_unkeyed_replace_does_not_unconditionally_skip_its_pool_mates_draw()
    {
        // The un-keyed pipeline's gate is always-on, so a suppression it contributed to the OTHER
        // pipeline's part would collapse that part's skip to an unconditional one — the keyed part would
        // vanish outright the moment its key is off: no vanilla draw and no replacement.
        var env = MakeSkinnedEnv(poolMate: true, bodyTabledOnly: MateBones, mateTabledOnly: BodyBones);
        var p = NewProject("TwoOnOneHalfKeyed");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);
        AddReplaceTarget(p, "c_vesna01_mate_lod0");
        p.SetChangeKey("Vesna", "VesnaSSR01", "c_vesna01_body_lod0", EditVerbs.Replace, "F6");

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        var bodySkips = SkipGuards(SectionBody(ini, "[TextureOverride_Cap_vesna_body]"));
        var mateSkips = SkipGuards(SectionBody(ini, "[TextureOverride_Cap_vesna_mate]"));
        Assert.NotEmpty(bodySkips);
        Assert.All(bodySkips, g => Assert.Contains("if $zz_key_f6 == 0", g));
        // the un-keyed pipeline's own target keeps its unconditional skip
        Assert.Contains(mateSkips, g => g.Length == 0);
    }

    [Fact]
    public void Identical_material_values_on_two_replaces_both_reach_the_emitted_mod_in_compatibility_mode()
    {
        var env = WithExactIdentities(MakeSkinnedEnv(poolMate: true, bodyTabledOnly: MateBones,
            mateTabledOnly: BodyBones));
        var legacy = NewProject("Two material patches");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        WriteDonorGlb("donor-mate.glb", BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(legacy);
        AddReplaceTarget(legacy, "c_vesna01_mate_lod0");
        legacy.Targets[^1].ReplaceFile = "donor-mate.glb";
        var resolver = new LegacyProjectResolver(env);
        var adaptation = LegacyProjectAdapter.Adapt(legacy, resolver.ResolvePart);
        Assert.True(adaptation.Report.CanSave,
            string.Join("; ", adaptation.Report.Items.Select(item => item.Detail)));
        var session = new AuthoredEditSession(adaptation.Project);
        session.SetRootDir(_proj);
        var body = Slot("c_vesna01_body_lod0");
        var mate = Slot("c_vesna01_mate_lod0");

        Author(body);
        Author(mate);
        var project = session.Snapshot();
        var backend = new ProductionAuthoredBuildBackend(resolver.ResolvePart, _ =>
            new MaterialRenderEvidence("proved-material-family",
                new[] { "45dbffd6cb513d80" },
                MaterialValueCatalog.UnityPerMaterial544,
                new[]
                {
                    new BuildMaterialValueField(MaterialValueSemantics.UseGiFlatten, 2, 492,
                        "the reflected field matches the active material layout"),
                },
                "the active shader family proves the material field and carrier layout"));
        var plan = AuthoredBuildPlanner.Plan(project, backend);
        Assert.True(plan.CanBuild, string.Join("; ", plan.Conflicts));
        var patchOutputs = plan.OutputArtifacts.Where(output => string.Equals(
            output.Artifact.Purpose, MaterialValueBuildSupport.OutputPurpose,
            StringComparison.Ordinal)).ToList();
        Assert.Equal(2, patchOutputs.Count);
        Assert.Single(patchOutputs.Select(output => output.Artifact.FunctionalIdentity).Distinct());
        Assert.All(patchOutputs, output => Assert.Null(output.Artifact.File));

        var result = ModBuilder.Build(AuthoredBuildExecution.Create(project, plan), env, _out,
            zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(result.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        foreach (string suffix in new[] { "vesna_body", "vesna_mate" })
        {
            string draw = IniSection(ini, $"[CommandListDraw_{suffix}]");
            Assert.Equal(1, CountOf(draw, $"local $zz_material_ps_{suffix}_s0 = ps"));
            Assert.Equal(2, CountOf(draw, $"$zz_material_ps_{suffix}_s0 = ps"));
            Assert.Contains($"Resource_MaterialSource_{suffix}_s0", ini);
        }
        Assert.Equal(2, Directory.GetFiles(result.OutDir, "material_pass_*.hlsl",
            SearchOption.AllDirectories).Length);
        Assert.Empty(Directory.GetFiles(result.OutDir, "material_patch_*.hlsl", SearchOption.AllDirectories));

        void Author(TargetPart target)
        {
            string edit = session.Snapshot().EditDefinitions.Single(candidate =>
                candidate.Target.SameAs(target)).Id;
            string slot = session.EnsureMaterialValueSlot(target, 0,
                MaterialValueSemantics.UseGiFlatten, resolver.ResolvePart);
            session.ChooseMaterialValue(edit, slot, "0");
        }
    }

    [Fact]
    public void Twins_whose_vb1_differs_build_with_ib_and_bound_vb1_predicates_in_compatibility_mode()
    {
        // Same triangle list, different geometry AND different stream-1 bytes: each mesh's sections keep the
        // shared ib as their match and test the one slot that tells the two apart — vb1 — and nothing more.
        var env = MakeSkinnedEnv(twinPart: true, twinPartUvSeed: 7, bodyTabledOnly: TwinBones);
        var p = NewProject("SwapTwinVb1");
        WriteDonorGlb(bones: BodyBones.Concat(TwinBones).ToArray());
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        string sharedIb = SkinnedIb("s0.bundle", "c_vesna01_body_lod0");
        string bodyVb1 = SkinnedVb1("s0.bundle", "c_vesna01_body_lod0");
        Assert.Equal(SkinnedIb("s2.bundle", "c_vesna01_body2_lod0"), sharedIb);
        Assert.Contains($"[TextureOverride_Cap_vesna_body]\nhash = {sharedIb}\nmatch_priority = 0\n", ini);
        Assert.Contains($"[TextureOverride_Cap_vesna_body2]\nhash = {sharedIb}\nmatch_priority = 0\n", ini);
        foreach (var (section, bundle) in new[] { ("[TextureOverride_Cap_vesna_body]", "s0.bundle"),
                     ("[TextureOverride_Cap_vesna_body2]", "s2.bundle") })
        {
            string body = SectionBody(ini, section);
            string guard = Regex.Match(body, @"(?m)^if .*$").Value;
            Assert.Equal($"if vb1 == {MigotoEmitter.RetexTag(SkinnedVb1(bundle, section.Contains("body2") ? "c_vesna01_body2_lod0" : "c_vesna01_body_lod0"))}",
                guard.TrimEnd('\r'));
        }
        // the ib is the section's own match, never a predicate term, so no tag section is minted for it
        Assert.DoesNotContain("ib ==", ini);
        Assert.DoesNotContain($"[TextureOverride_DrawTag_{sharedIb}]", ini);

        // the sidecar publishes every hash the sections act on — the ib each matches and the slot each
        // tests — so a twin mod released before the predicates, which recorded its vb1 hash as its key,
        // still meets this build in the install conflict read
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(r.OutDir, "gf2mod.json")));
        var published = doc.RootElement.GetProperty("override_hashes").EnumerateArray()
            .Select(x => x.GetString()!).ToList();
        Assert.Contains(sharedIb, published);
        Assert.Contains(bodyVb1, published);
        Assert.Equal(new[] { "older-twin-mod" }, ModInstall.Overlapping(published,
            new[] { ("older-twin-mod", (IReadOnlyList<string>)new[] { bodyVb1 }) }));
    }

    [Theory]
    [InlineData("hide")]
    [InlineData("replace")]
    [InlineData("maps")]
    public void Equal_topology_and_uvs_with_different_skin_bytes_have_separate_build_owners_in_compatibility_mode(string edit)
    {
        var twinBones = TwinBones.Concat(new uint[] { 717171 }).ToArray();
        var env = MakeSkinnedEnv(twinPart: true, twinPartPosSeed: 21,
            twinPartSharedAlbedo: true, twinPartBones: twinBones, bodyTabledOnly: twinBones);
        string a = SkinnedKey("s0.bundle", "c_vesna01_body_lod0");
        string b = SkinnedKey("s2.bundle", "c_vesna01_body2_lod0");
        Assert.Equal(DrawSelector.Parse(a).Hash, DrawSelector.Parse(b).Hash);
        Assert.Equal(DrawSelector.Parse(a).Vb1, DrawSelector.Parse(b).Vb1);
        Assert.NotEqual(DrawSelector.Parse(a).Vb2, DrawSelector.Parse(b).Vb2);
        var p = NewProject("SkinOwners");
        if (edit == "replace")
        {
            WriteDonorGlb(bones: BodyBones.Concat(twinBones).ToArray());
            AddReplaceTarget(p);
        }
        else if (edit == "hide")
        {
            p.SetHidden("Vesna", "VesnaSSR01", "c_vesna01_body_lod0", true);
            p.SetHidden("Vesna", "VesnaSSR01", "c_vesna01_body2_lod0", true);
        }
        else
        {
            env = env with { Sharing = Measured(new(), new(),
                new() { [_stockTexHash] = new[] { 0, 1 } }) };
            AddEditedTexture(p);
        }
        var result = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);
        string ini = File.ReadAllText(Path.Combine(result.OutDir, "mod.ini"));
        AssertNoDuplicateSections(ini);
        Assert.DoesNotContain("global $zz_tw_", ini);
        Assert.DoesNotContain(result.Warnings,
            CatalogShape.Of(CoreStrings.BuildHideAlsoHides(CatalogShape.Any, CatalogShape.Any)).IsMatch);
        foreach (string key in new[] { a, b })
            Assert.Contains($"vb2 == {MigotoEmitter.RetexTag(DrawSelector.Parse(key).Vb2!)}", ini);
        if (edit == "replace")
        {
            Assert.Contains("Resource_vesna_body_Posed = ref vb0", ini);
            Assert.Contains("Resource_vesna_body2_Posed = ref vb0", ini);
        }
        if (edit == "maps") Assert.Contains("Resource_Rtx", ini);
    }

    [Fact]
    public void Two_keyed_replaces_on_one_outfit_skip_each_part_under_its_own_key_in_compatibility_mode()
    {
        // Each pipeline suppresses only the part IT replaces. The other pipeline pools that part for
        // recovery, and a pooling pipeline that also suppressed it would put the mate's key on the body's
        // skip: turning the mate off would leave the body's vanilla draw skipped by nobody's replacement.
        var env = Rooted(MakeSkinnedEnv(poolMate: true, bodyTabledOnly: MateBones, mateTabledOnly: BodyBones));
        var p = NewProject("TwoOnOneKeyed");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);
        AddReplaceTarget(p, "c_vesna01_mate_lod0");
        p.SetChangeKey("Vesna", "VesnaSSR01", "c_vesna01_body_lod0", EditVerbs.Replace, "F6");
        p.SetChangeKey("Vesna", "VesnaSSR01", "c_vesna01_mate_lod0", EditVerbs.Replace, "F7");

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        var bodySkips = SkipGuards(SectionBody(ini, "[TextureOverride_Cap_vesna_body]"));
        var mateSkips = SkipGuards(SectionBody(ini, "[TextureOverride_Cap_vesna_mate]"));
        Assert.NotEmpty(bodySkips);
        Assert.NotEmpty(mateSkips);
        Assert.All(bodySkips, g =>
        {
            Assert.Contains("if $zz_key_f6 == 0", g);
            Assert.DoesNotContain("if $zz_key_f7 == 0", g);
        });
        Assert.All(mateSkips, g =>
        {
            Assert.Contains("if $zz_key_f7 == 0", g);
            Assert.DoesNotContain("if $zz_key_f6 == 0", g);
        });
        // each part's ring slot is written only while the OTHER part's Replace, the one reading it, is on
        Assert.Contains("if $zz_key_f6 == 0\nrun = CustomShaderRingBlock_vesna_mate\n$zz_drew_vesna_mate = 1\n",
            SectionBody(ini, "[TextureOverride_Cap_vesna_mate]"));
        Assert.Contains("if $zz_key_f7 == 0\nrun = CustomShaderRingBlock_vesna_body\n$zz_drew_vesna_body = 1\n",
            SectionBody(ini, "[TextureOverride_Cap_vesna_body]"));
        // and the frame number advances while either is on
        Assert.Contains("if ($zz_key_f6 == 0) || ($zz_key_f7 == 0)\nrun = CustomShaderPoseFrame\n", ini);
    }

    [Fact]
    public void Different_byte_lodm0_meshes_across_parts_build_behind_a_texture_guard_in_compatibility_mode()
    {
        var env = MakeSkinnedEnv(midTier: true, midTierLod: "lodm0", midTierVerts: 24,
            poolMate: true, mateTierTwin: true, mateTierLod: "lodm0", mateOwnAlbedo: true,
            bodyTabledOnly: MateBones);
        var p = NewProject("CrossPartMidGuard");
        WriteDonorGlb(bones: BodyBones.Concat(MateBones).ToArray());
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        string shared = SkinnedIb("smid.bundle", "c_vesna01_body_lodm0");
        Assert.Equal(shared, SkinnedIb("smt.bundle", "c_vesna01_mate_lodm0"));
        Assert.Equal(1, SectionsOn(ini, shared));
        Assert.Contains($"global $zz_tw_{SelectorKey(ini, shared)} = 0", ini);
        Assert.Contains(r.Diagnostics, d => d.Contains("shares a draw signature with 'mate'")
            && d.Contains("act while its own textures answer for it"));
        AssertTwinVerdictIsProbedWhereItIsTested(ini);
        AssertNoDuplicateSections(ini);
    }
}
