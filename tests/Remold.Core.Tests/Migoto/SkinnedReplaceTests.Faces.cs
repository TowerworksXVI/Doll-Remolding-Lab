using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Text;
using Remold.Core.Tests.Support;
using Remold.Core.Workbench;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>
/// A replaced face, built: each level's pass under both of its keys, the draw side a skinned replacement's,
/// a lower level without blend shapes an ordinary level, compatibility mode's refusal, and what the plan
/// says about the two modes.
/// </summary>
public partial class SkinnedReplaceTests
{
    // ---- the build ------------------------------------------------------------------------------------

    /// <summary>The pass work under a face's size-only key: the content pass's, behind a test of slot 1 for
    /// the face's own stream 1 as well as slot 2 for its stream 2.</summary>
    private static string ShapedPassBody(int stream1Tag, int stream2Tag, string pool, string copy, string vb0,
        string skin, int verts) =>
        GuardedPass(ShapedPassWork(stream1Tag, stream2Tag, pool, copy, vb0, skin, verts));

    private static string ShapedPassWork(int stream1Tag, int stream2Tag, string pool, string copy, string vb0,
        string skin, int verts)
    {
        string body = PassWork(stream2Tag, pool, copy, vb0, skin, verts);
        return $"if vb1 == {stream1Tag} && vb2 == {stream2Tag} && @so0 != 0\n" + body[(body.IndexOf('\n') + 1)..];
    }

    [Fact]
    public void A_face_is_replaced_at_each_level_through_both_keys_of_its_pass()
    {
        var env = MakeEnv(lod0Shapes: 5, tierShapes: 2);
        WriteCyclingDonor();

        var r = ReleasedBuild.Build(NewProject(), env, _out, zip: false);

        string ini = BuiltIni.Read(r.OutDir);
        ModBuilderTests.AssertNoDuplicateSections(ini);
        ModBuilderTests.AssertEveryReferencedFileShips(ini, r.OutDir);
        Assert.False(HasPostCommand(ini), "a face's pass runs a command after a draw");
        Assert.Equal("skinned", RouteOf(r.OutDir));
        foreach (var (tail, h) in new[] { ("", Hashes("k0.bundle", Part)), ("_1", Hashes("k1.bundle", Tier)) })
        {
            int tag2 = MigotoEmitter.RetexTag($"{h.Vb2:x8}");
            int tag1 = MigotoEmitter.RetexTag($"{h.Vb1:x8}");
            string pool = $"PoolSkin_bodyx_body{tail}", skin = $"Resource_SkinData_bodyx_body{tail}";
            // both streams the pass reads by tag carry one, with no command
            Assert.Equal(new[] { $"[TextureOverride_SkinTag_{h.Vb2:x8}]\nhash = {h.Vb2:x8}\nfilter_index = {tag2}\n"
                + "match_priority = 100\n\n" }, SectionsOn(ini, $"{h.Vb2:x8}"));
            Assert.Equal(new[] { $"[TextureOverride_SkinTag_{h.Vb1:x8}]\nhash = {h.Vb1:x8}\nfilter_index = {tag1}\n"
                + "match_priority = 100\n\n" }, SectionsOn(ini, $"{h.Vb1:x8}"));
            // with no blend shape active: stream 0 under its content hash, as for any part
            Assert.Equal(new[] { $"[TextureOverride_SkinPass_bodyx_body{tail}]\nhash = {h.Vb0Content:x8}\n"
                + "match_priority = 0\n"
                + PassBody(tag2, pool, "$zz_copy_bodyx_body", "Resource_SkinVB0_bodyx_body", skin, 6) },
                SectionsOn(ini, $"{h.Vb0Content:x8}"));
            // with one active: the rebuilt buffer under its size-only key, and the face's own stream 1
            Assert.Equal(new[] { $"[TextureOverride_SkinPassShaped_bodyx_body{tail}]\nhash = {h.Vb0:x8}\n"
                + "match_priority = 0\n"
                + ShapedPassBody(tag1, tag2, pool, "$zz_copy_bodyx_body", "Resource_SkinVB0_bodyx_body", skin, 6) },
                SectionsOn(ini, $"{h.Vb0:x8}"));
            // the draws are a skinned replacement's: the original unless the pass marked this copy
            Assert.Contains($"[TextureOverride_Skin_bodyx_body{tail}]\nhash = {h.Ib:x8}\nmatch_priority = 0\n"
                + "$zz_copy_bodyx_body = @vb0\n"
                + $"$zz_skt_bodyx_body = {(tail.Length == 0 ? 0 : 1)}\n"
                + $"if ${pool}[$zz_copy_bodyx_body] == 1\nhandling = skip\n"
                + "run = CommandListSkin_bodyx_body\nendif\n", ini);
        }
        // the header says what the second key is for
        Assert.Contains("(TextureOverride_SkinPassShaped_*)", ini);
        // and a manager reading the sidecar sees every hash the passes act on
        using var sidecar = JsonDocument.Parse(File.ReadAllText(Path.Combine(r.OutDir, "gf2mod.json")));
        var published = sidecar.RootElement.GetProperty("override_hashes").EnumerateArray()
            .Select(e => e.GetString()).ToList();
        var lod0 = Hashes("k0.bundle", Part);
        Assert.Contains($"{lod0.Vb0:x8}", published);
        Assert.Contains($"{lod0.Vb1:x8}", published);
    }

    [Fact]
    public void A_lower_level_without_blend_shapes_is_an_ordinary_level()
    {
        var env = MakeEnv(lod0Shapes: 5);
        WriteCyclingDonor();

        var r = ReleasedBuild.Build(NewProject(), env, _out, zip: false);

        string ini = BuiltIni.Read(r.OutDir);
        var lod0 = Hashes("k0.bundle", Part);
        var lod1 = Hashes("k1.bundle", Tier);
        Assert.Single(SectionsOn(ini, $"{lod0.Vb0:x8}"));
        Assert.Single(SectionsOn(ini, $"{lod0.Vb1:x8}"));
        Assert.DoesNotContain("[TextureOverride_SkinPassShaped_bodyx_body_1]", ini);
        Assert.Empty(SectionsOn(ini, $"{lod1.Vb0:x8}"));
        Assert.Empty(SectionsOn(ini, $"{lod1.Vb1:x8}"));
        Assert.Contains($"[TextureOverride_SkinPass_bodyx_body_1]\nhash = {lod1.Vb0Content:x8}\n", ini);
    }

    [Fact]
    public void A_part_without_blend_shapes_emits_no_second_key()
    {
        var env = MakeEnv();
        WriteCyclingDonor();

        var r = ReleasedBuild.Build(NewProject(), env, _out, zip: false);

        string ini = BuiltIni.Read(r.OutDir);
        Assert.DoesNotContain("SkinPassShaped", ini);
        Assert.Empty(SectionsOn(ini, $"{Hashes("k0.bundle", Part).Vb1:x8}"));
    }

    [Fact]
    public void A_face_has_no_compatibility_build()
    {
        var env = MakeEnv(lod0Shapes: 5, tierShapes: 2);
        WriteCyclingDonor();

        var ex = Assert.Throws<AuthoredRefusalException>(() =>
            ReleasedBuild.Build(NewProject(), env, _out, zip: false, mode: BuildMode.Compatibility));

        Assert.Equal(CoreStrings.BuildExpressionsUnreplaceable(ShownPart), ex.Message);
    }

    [Fact]
    public void The_plan_names_a_face_compatibility_mode_cannot_build()
    {
        var env = MakeEnv(lod0Shapes: 5);
        WriteCyclingDonor();

        var facts = BuildModeFacts.Of(PlanOf(NewProject(), env), GateOver(env));

        Assert.True(facts.HoldsGameSkinnedReplace);
        Assert.Equal(Part, facts.CompatibilityBlocked?.Part.RendererSlot);
        Assert.Equal(StreamDump.CompatibilityRefusal.BlendShapes, facts.CompatibilityBlocked?.Reason);
        Assert.Equal(CoreStrings.CompatibilityReasonExpressions,
            PartSkinGate.CompatibilityReason(facts.CompatibilityBlocked!.Reason));
    }
}
