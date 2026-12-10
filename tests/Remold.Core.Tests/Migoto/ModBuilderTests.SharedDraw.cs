using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Remold.Core.Migoto;
using Remold.Core.Export;
using Remold.Core.Project;
using Remold.Core.Tables;
using Remold.Core.Workbench;
using Remold.Core.Tests.Support;
using Remold.Core.Text;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>
/// Replacements of two different parts that would act at one draw. The rigid and skinned routes write one
/// section per draw for one part's replacements, and nothing at such a draw tells the two parts apart, so
/// the build refuses by name before anything is written.
/// </summary>
public partial class ModBuilderTests
{
    /// <summary>Every content edit of the project moved into one key group, one per position, so the plan
    /// proves no two of them act together.</summary>
    private static void OnePositionEach(AuthoredProject project)
    {
        var edits = project.EditDefinitions.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var content = project.Always.Where(id => edits[id].Kind == EditDefinitionKind.Content).ToList();
        foreach (var id in content) project.Always.Remove(id);
        project.KeyGroups.Add(new KeyGroup
        {
            Id = $"key-{project.KeyGroups.Count + 1:D4}",
            Key = "F7",
            States = content.Select((id, i) => new KeyGroupState
            {
                Id = $"state-{i + 1:D4}", ActiveEditIds = new List<string> { id },
            }).ToList(),
        });
    }

    /// <summary>Two parts on one index buffer that their base colors tell apart, each replaced in a position
    /// of its own: the twin guard's one section answers one part, so the pooled route refuses this project
    /// and both routes now say why, naming the two parts.</summary>
    [Theory]
    [InlineData(BuildMode.GpuSkinning)]
    [InlineData(BuildMode.Compatibility)]
    public void Two_guarded_twins_both_replaced_refuse_naming_both_parts(BuildMode mode)
    {
        var env = MakeSkinnedEnv(twinPart: true, twinPartPosSeed: 21, twinPartOwnAlbedo: true);
        var p = NewProject("TwinsBothReplaced");
        WriteDonorGlb();
        WriteDonorGlb("donor_twin.glb", TwinBones);
        AddReplaceTarget(p);
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "bundle2", ObjectName = "c_vesna01_body2_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaSSR01", ReplaceFile = "donor_twin.glb",
        });

        var ex = Assert.Throws<AuthoredRefusalException>(() => ModBuilder.Build(
            Authored(p, env, OnePositionEach), env, _out, zip: false, mode: mode));

        Assert.Equal(CoreStrings.BuildTwinsBothChanged(PartNames.Display("body"), PartNames.Display("body2")),
            ex.Message);
    }

    /// <summary>The same twins replaced with no key between them: the share check names the two outfits and
    /// parts first, in both modes.</summary>
    [Theory]
    [InlineData(BuildMode.GpuSkinning)]
    [InlineData(BuildMode.Compatibility)]
    public void Two_guarded_twins_both_replaced_unkeyed_refuse_as_one_shared_mesh(BuildMode mode)
    {
        var env = MakeSkinnedEnv(twinPart: true, twinPartPosSeed: 21, twinPartOwnAlbedo: true);
        var p = NewProject("TwinsBothReplacedUnkeyed");
        WriteDonorGlb();
        WriteDonorGlb("donor_twin.glb", TwinBones);
        AddReplaceTarget(p);
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "bundle2", ObjectName = "c_vesna01_body2_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaSSR01", ReplaceFile = "donor_twin.glb",
        });

        var ex = Assert.Throws<AuthoredRefusalException>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: mode));

        Assert.Equal(CoreStrings.BuildReplacementsShareMesh("Vesna · VesnaSSR01 · body",
            "Vesna · VesnaSSR01 · body2"), ex.Message);
    }

    /// <summary>Two skinned parts whose lower detail level is one mesh both reach, both replaced: the two
    /// replacements would meet on that level's draws, keyed or not. GPU skinning mode refuses, naming the
    /// second part and the first.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Two_skinned_parts_sharing_a_lower_detail_level_both_replaced_refuse(bool keyed)
    {
        var env = MakeSkinnedEnv(poolMate: true, mateSharesBodyLod1: true,
            bodyTierBones: BodyBones.Concat(MateBones).ToArray());
        var p = NewProject("SharedTierReplaced");
        WriteDonorGlb();
        WriteDonorGlb("donor_mate.glb", MateBones);
        AddReplaceTarget(p);
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "bundleM", ObjectName = "c_vesna01_mate_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaSSR01", ReplaceFile = "donor_mate.glb",
        });

        var ex = Assert.Throws<AuthoredRefusalException>(() => ModBuilder.Build(
            Authored(p, env, keyed ? OnePositionEach : _ => { }), env, _out, zip: false));

        Assert.Equal(CoreStrings.BuildReplacementOnOtherPart("Vesna · VesnaSSR01 · mate",
            "Vesna · VesnaSSR01 · body"), ex.Message);
    }

    /// <summary>A part the game does not skin whose lower detail level is the body's own lod1: in GPU skinning
    /// mode its rigid replacement and the body's skinned one would meet there; in compatibility mode its rigid
    /// replacement would act at a draw the body's pooled pipeline captures. Both refuse by name.</summary>
    [Theory]
    [InlineData(BuildMode.GpuSkinning)]
    [InlineData(BuildMode.Compatibility)]
    public void A_rigid_part_sharing_the_bodys_lower_detail_level_refuses_beside_a_body_replacement(BuildMode mode)
    {
        var env = WithPropOnBodyLod1(MakeSkinnedEnv());
        var p = NewProject("RigidSharedTier");
        WriteDonorGlb();
        AddReplaceTarget(p);
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "bundleProp", ObjectName = "c_vesna01_prop_lod0",
            SubjectCharacter = "Vesna", SubjectOutfit = "VesnaSSR01", ReplaceFile = "donor.glb",
        });

        var ex = Assert.Throws<AuthoredRefusalException>(() => ReleasedBuild.Build(p, env, _out, zip: false,
            mode: mode));

        // the rigid replacements claim their draws first; the skinned body is the second claimant in GPU
        // skinning mode, and in compatibility mode the prop meets the pooled capture of the body's lod1
        Assert.Equal(mode == BuildMode.GpuSkinning
            ? CoreStrings.BuildReplacementOnOtherPart("Vesna · VesnaSSR01 · body", "Vesna · VesnaSSR01 · prop")
            : CoreStrings.BuildReplacementOnOtherPart("Vesna · VesnaSSR01 · prop",
                "Vesna · VesnaSSR01 · body"), ex.Message);
    }

    /// <summary>A part the game does not skin, with a full-detail mesh of its own and the body's lod1 listed
    /// as its lower detail level.</summary>
    private BuildEnv WithPropOnBodyLod1(BuildEnv env)
    {
        string path = Path.Combine(_root, "sprop.bundle");
        SyntheticBundle.BuildOneMesh(path, "c_vesna01_prop_lod0", Cloud(14, 41), WrappedTris(14));
        byte[] propBytes = File.ReadAllBytes(path);
        var model = Assert.IsType<SubjectModel>(env.ResolveSubject("Vesna", "VesnaSSR01"));
        var shaped = model with
        {
            Parts = model.Parts.Append(new SubjectPart("prop", "c_vesna01_prop_lod0", "addr_prop",
                new[] { new SubjectMaterial("m_prop", 1, "cab-prop", new List<SubjectMap>()) },
                SiblingTiers: new[] { new RecipeTierSlot("c_vesna01_body_lod1", "addr_body_l1") })).ToArray(),
        };
        var resolve = env.ResolveSubject;
        var address = env.ResolveAddress;
        var deobfuscate = env.Deobfuscate;
        return (env with
        {
            ResolveSubject = (character, stem) => character == "Vesna" && stem == "VesnaSSR01"
                ? shaped : resolve(character, stem),
            ResolveAddress = a => a == "addr_prop" ? "bundleProp" : address(a),
            Deobfuscate = bundle => bundle == "bundleProp" ? propBytes : deobfuscate(bundle),
        }).Exact();
    }
}
