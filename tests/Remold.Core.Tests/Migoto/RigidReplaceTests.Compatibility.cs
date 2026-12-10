using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Remold.Core.Export;
using Remold.Core.Mesh;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Tests.Support;
using Remold.Core.Workbench;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>The same fixtures built in compatibility mode, release 0.5's route: a Replace of a skinned
/// part goes through palette recovery. A test named <c>_in_compatibility_mode</c> pins compatibility mode's
/// account of a case the GPU-skinning test of the same name pins for the default mode.</summary>
public partial class RigidReplaceTests
{
    [Theory]
    [InlineData(false)]   // BlendWeight x1 + BlendIndices x1
    [InlineData(true)]    // BlendIndices alone, each weight implicitly 1
    public void A_one_influence_part_takes_the_pooled_route_as_a_single_part_pool(bool implicitWeights)
    {
        // Its one bone poses every vertex, so the draw the game issues IS posed and the direct swap would
        // freeze it. The part is its own pool and its own anchor: capture, recover, convert, then the
        // donor drawn through the palette — and no direct buffer swap anywhere. Both narrow spellings
        // carry the same skin, so both reach the same emission.
        var env = MakeEnv(out string lod0Hash, out string lod1Hash, skinWidth: 1, implicitWeights);
        var p = NewProject();
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));

        Assert.Contains($"[TextureOverride_Cap_crate_frame]\nhash = {lod0Hash}\nmatch_priority = 0\n{ModBuilderTests.DrawGuard(ini, lod0Hash)}", ini);
        Assert.Contains($"[TextureOverride_Cap_crate_frame_lod1]\nhash = {lod1Hash}\nmatch_priority = 0\n", ini);
        // its own pool and its own anchor: the per-copy pose passes recover and skin it at each level
        Assert.Contains("CustomShaderPosePalette_crate_frame_crate_frame", ini);
        Assert.Contains("CustomShaderPosePalette_crate_frame_lod1_crate_frame", ini);
        Assert.DoesNotContain("Rigid", ini);
        Assert.Empty(Directory.GetFiles(r.OutDir, "rigid_*"));
        // the pool is the part alone, so the union is its own one-bone table
        string union = File.ReadAllText(Path.Combine(r.OutDir, "union_crate_frame.json"));
        Assert.Contains("\"unionBones\": 1", union);
        Assert.Equal(1, union.Split("\"part\":").Length - 1);
        // the compiled donor's skin ships in the canonical shape the compute pass reads: 6 verts x 32 bytes,
        // which is what the narrow anchor layout would otherwise have cut to one influence
        Assert.Equal(6 * 32, new FileInfo(Path.Combine(r.OutDir, "combined_skin_crate_frame.buf")).Length);
        ModBuilderTests.AssertNoDuplicateSections(ini);
        ModBuilderTests.AssertEveryReferencedFileShips(ini, r.OutDir);
        HlslCheck.EveryShaderCompilesClean(ini, r.OutDir);
    }

    [Fact]
    public void A_two_influence_part_takes_the_pooled_route_as_a_single_part_pool()
    {
        // The stored pair is the mesh's whole skin: the game poses the draw by exactly those influences,
        // so the part goes through capture and recovery like the one-influence case — and never the direct
        // swap, which would freeze it at its bind pose.
        var env = MakeEnv(out string lod0Hash, out _, skinWidth: 2);
        var p = NewProject();
        WriteDonorGlb();
        AddReplaceTarget(p);

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));

        Assert.Contains($"[TextureOverride_Cap_crate_frame]\nhash = {lod0Hash}\nmatch_priority = 0\n{ModBuilderTests.DrawGuard(ini, lod0Hash)}", ini);
        Assert.Contains("CustomShaderPosePalette_crate_frame_crate_frame", ini);
        Assert.DoesNotContain("Rigid", ini);
        Assert.Empty(Directory.GetFiles(r.OutDir, "rigid_*"));
        // the compiled donor's skin ships in the canonical shape the compute pass reads
        Assert.Equal(6 * 32, new FileInfo(Path.Combine(r.OutDir, "combined_skin_crate_frame.buf")).Length);
        ModBuilderTests.AssertNoDuplicateSections(ini);
        ModBuilderTests.AssertEveryReferencedFileShips(ini, r.OutDir);
        HlslCheck.EveryShaderCompilesClean(ini, r.OutDir);
    }

    [Fact]
    public void A_pooled_and_a_rigid_replace_ship_in_one_mod()
    {
        // Two routes, one ini: one header says what both replacements do, each owns its own sections and
        // shipped files, and no hash or resource name is claimed twice.
        var env = MixedEnv();
        var p = NewProject("Mixed");
        p.Selection.Add(new SelectionEntry { Character = "Vesna", Outfit = "VesnaSSR01" });
        WriteDonorGlb();
        WriteDonorGlb("donor_body.glb");
        AddReplaceTarget(p);
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "bundleS", ObjectName = "c_vesna01_body_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaSSR01", ReplaceFile = "donor_body.glb",
        });

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);
        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));

        Assert.StartsWith("; Generated by Doll Remolding Lab test-1.0.\n; Replaces the meshes of 2 parts.\n"
            + "; At each draw of a replaced mesh, custom shader passes read the game's posed vertices,\n"
            + "; recover that draw's bone matrices (CustomShaderGather_*, CustomShaderPosePalette_*),\n"
            + "; skin the replacement with them (CustomShaderPoseSkin_*) and draw it in place of the\n"
            + "; original (CommandListDraw_*), so each copy of the part on screen is posed from its own draw.\n"
            + "; crate_frame's replacement is drawn in place of the original without per-vertex\n"
            + "; posing (CommandListRigid_*).\n",
            ini.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.Contains("[CommandListRigid_crate_frame]", ini);
        Assert.Contains("[CommandListDraw_vesna_body]", ini);
        Assert.Contains("[CustomShaderPosePalette_vesna_body_vesna_body]", ini);
        ModBuilderTests.AssertNoDuplicateSections(ini);
    }
}
