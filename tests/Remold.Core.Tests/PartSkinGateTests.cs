using System;
using System.IO;
using Remold.Core.Migoto;
using Remold.Core.Text;
using Remold.Core.Tests.Support;
using Remold.Core.Workbench;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>
/// The per-part answer the Edit pane's Open verb reads: which half of the recoverable-skin rule refuses a
/// part's game mesh, resolved from its bundle identity. The two branches are separate answers because they
/// get different user-facing text, and a mesh the read can't reach is NOT an answer at all.
/// </summary>
public class PartSkinGateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gf2-skingate-" + Guid.NewGuid().ToString("N"));

    public PartSkinGateTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private static readonly float[] TriPositions = { 0, 0, 0, 1, 0, 0, 1, 1, 0 };
    private static readonly int[] TriIndices = { 0, 1, 2 };
    private static readonly uint[] Bones = { 11u, 22u, 33u };

    /// <summary>A one-bundle deobfuscate delegate over a file written by the fixture.</summary>
    private Func<string, byte[]?> Bundles(string logical, string file) =>
        id => id == logical ? File.ReadAllBytes(Path.Combine(_root, file)) : null;

    [Fact]
    public void AMeshWithBlendShapesAndASkinThePassReadsIsNotRefused()
    {
        // A face: the game's skinning pass skins its replacement from the bind pose, so it is offered.
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "face.bundle"), "face",
            TriPositions, TriIndices, Bones, blendShapes: 17);

        Assert.Null(PartSkinGate.Blocked(Bundles("b_face", "face.bundle"), "b_face", "face"));
    }

    [Fact]
    public void AMeshWithBlendShapesAndASkinNoPassReadsIsRefusedForItsSkin()
    {
        // The reason is the skin, not the blend shapes: a face with a readable skin is replaceable.
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "face3w.bundle"), "face",
            TriPositions, TriIndices, Bones, blendShapes: 17, skinWidth: 3);

        Assert.Equal(StreamDump.SkinRefusal.SkinLayout,
            PartSkinGate.Blocked(Bundles("b_face", "face3w.bundle"), "b_face", "face"));
        var field = Field("face3w.bundle", "face");
        Assert.Equal(StreamDump.SkinReason.UnreadableLayout, StreamDump.ReplaceRefusalWhy(field)?.Reason);
        Assert.False(StreamDump.LosesExpressions(field));
        Assert.Null(StreamDump.CompatibilityRefusalOf(field));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AMeshWithABelowFourSkinIsNotRefused(int skinWidth)
    {
        // The game's skinning pass reads one, two or four bones per vertex, so the replacement is skinned at
        // that width and the verb must be offered.
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, $"body{skinWidth}.bundle"), "body",
            TriPositions, TriIndices, Bones, skinWidth: skinWidth);

        Assert.Null(PartSkinGate.Blocked(Bundles("b_body", $"body{skinWidth}.bundle"), "b_body", "body"));
    }

    [Fact]
    public void AMeshStoringThreeInfluencesIsRefusedOnTheLayoutBranch()
    {
        // No skinning pass reads three bones per vertex, so the build refuses the replacement and the
        // verb is not offered.
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "body3.bundle"), "body",
            TriPositions, TriIndices, Bones, skinWidth: 3);

        Assert.Equal(StreamDump.SkinRefusal.SkinLayout,
            PartSkinGate.Blocked(Bundles("b_body", "body3.bundle"), "b_body", "body"));
    }

    [Fact]
    public void AMeshWhoseSkinStreamCarriesAThirdChannelIsRefusedOnTheLayoutBranch()
    {
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "shared.bundle"), "shared",
            TriPositions, TriIndices, Bones, extraSkinChannel: true);

        Assert.Equal(StreamDump.SkinRefusal.SkinLayout,
            PartSkinGate.Blocked(Bundles("b_shared", "shared.bundle"), "b_shared", "shared"));
    }

    [Fact]
    public void AMeshWithAOneInfluenceSkinIsNotRefused()
    {
        // One stored influence is a whole skin, widened where it is read, so the pooled swap takes it and
        // the verb must be offered.
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "weapon.bundle"), "weapon",
            TriPositions, TriIndices, Bones, skinWidth: 1);

        Assert.Null(PartSkinGate.Blocked(Bundles("b_weapon", "weapon.bundle"), "b_weapon", "weapon"));
    }

    [Fact]
    public void AStaticMeshIsNotRefused()
    {
        SyntheticBundle.BuildOneMesh(Path.Combine(_root, "prop.bundle"), "prop", TriPositions, TriIndices);

        Assert.Null(PartSkinGate.Blocked(Bundles("b_prop", "prop.bundle"), "b_prop", "prop"));
    }

    [Fact]
    public void AMeshWithTheFullSkinStreamAndNoShapesIsNotRefused()
    {
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "hair.bundle"), "hair",
            TriPositions, TriIndices, Bones);

        Assert.Null(PartSkinGate.Blocked(Bundles("b_hair", "hair.bundle"), "b_hair", "hair"));
    }

    [Fact]
    public void AMeshRidingASpringChainIsNotRefused()
    {
        // 0x05f0c65f = the Spring01 chain root. The game's own skinning pass poses those bones like any
        // other, so the mesh is routed by its skin like any other.
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "charm.bundle"), "charm",
            TriPositions, TriIndices, new uint[] { 0x9e3779b9, 0x05f0c65f });

        Assert.Null(PartSkinGate.Blocked(Bundles("b_charm", "charm.bundle"), "b_charm", "charm"));
    }

    [Fact]
    public void AMeshTheReadCannotReachIsNotCalledUnreplaceable()
    {
        // An unreadable bundle and an absent mesh are separate failures with their own routes. Answering
        // "unreplaceable" for either would disable the verb over a read that never happened.
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "hair2.bundle"), "hair2",
            TriPositions, TriIndices, Bones);

        Assert.Null(PartSkinGate.Blocked(_ => null, "b_gone", "hair2"));
        Assert.Null(PartSkinGate.Blocked(Bundles("b_hair2", "hair2.bundle"), "b_hair2", "not_here"));
        Assert.Null(PartSkinGate.Blocked(_ => throw new IOException("locked"), "b_hair2", "hair2"));
    }

    [Fact]
    public void ACollapsedPointsMeshRefusesBlenderEditingButNotReplacement()
    {
        // Every triangle zero-area (all corners on one point): a billboard cloud a game shader inflates.
        // Blender cannot carry its authored normals, so the Blender-edit answer refuses — while Blocked
        // stays null, because REPLACEMENT (the drop route, the build) still works on such a mesh.
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "pearl.bundle"), "pearl",
            new float[] { 1, 2, 3, 1, 2, 3, 1, 2, 3 }, TriIndices, Bones);

        Assert.True(PartSkinGate.TryBlenderEditAnswers(Bundles("b_pearl", "pearl.bundle"), "b_pearl",
            "pearl", 0, out var refusal, out bool collapsed));
        Assert.Null(refusal);
        Assert.True(collapsed);
        Assert.Null(PartSkinGate.Blocked(Bundles("b_pearl", "pearl.bundle"), "b_pearl", "pearl"));
    }

    [Fact]
    public void ARefusalBeatsTheCollapsedQuestion_AndItsGeometryIsNeverConsulted()
    {
        // A three-wide skin over collapsed positions: the refusal answers the whole question, so the
        // geometry half stays false and nothing that read could throw can disturb the refusal.
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "shapepearl.bundle"), "shapepearl",
            new float[] { 1, 2, 3, 1, 2, 3, 1, 2, 3 }, TriIndices, Bones, skinWidth: 3);

        Assert.True(PartSkinGate.TryBlenderEditAnswers(Bundles("b_sp", "shapepearl.bundle"), "b_sp",
            "shapepearl", 0, out var refusal, out bool collapsed));
        Assert.Equal(StreamDump.SkinRefusal.SkinLayout, refusal);
        Assert.False(collapsed);
    }

    [Fact]
    public void AnOrdinaryMeshIsNotCalledCollapsed_AndAnUnreachableReadSettlesNothing()
    {
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "body_real.bundle"), "body_real",
            TriPositions, TriIndices, Bones);

        Assert.True(PartSkinGate.TryBlenderEditAnswers(Bundles("b_real", "body_real.bundle"), "b_real",
            "body_real", 0, out var refusal, out bool collapsed));
        Assert.Null(refusal);
        Assert.False(collapsed);

        // an unreadable bundle is not an answer: the caller must not memoize it
        Assert.False(PartSkinGate.TryBlenderEditAnswers(_ => null, "b_gone", "body_real", 0,
            out _, out bool unreadCollapsed));
        Assert.False(unreadCollapsed);
    }

    // ---- the two build modes ------------------------------------------------------------------------

    /// <summary>The mesh field of a one-mesh bundle the fixture wrote.</summary>
    private AssetsTools.NET.AssetTypeValueField Field(string file, string mesh) =>
        new Bundles.BundleReader().GetMeshField(File.ReadAllBytes(Path.Combine(_root, file)), mesh)!;

    private const uint SpringRoot = 0x05f0c65f;   // the Spring01 chain root

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void ASkinnedMeshIsSkinnedByTheGameInGpuModeAndRecoveredInCompatibilityMode(int skinWidth)
    {
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, $"w{skinWidth}.bundle"), "body",
            TriPositions, TriIndices, Bones, skinWidth: skinWidth);
        var field = Field($"w{skinWidth}.bundle", "body");

        Assert.Equal(StreamDump.ReplaceRoute.Skinned, StreamDump.Route(field, BuildMode.GpuSkinning));
        Assert.Equal(StreamDump.ReplaceRoute.Pooled, StreamDump.Route(field, BuildMode.Compatibility));
        Assert.True(StreamDump.GameSkins(field));
    }

    [Fact]
    public void AThreeWideSkinHasNoGpuRouteAndIsRecoveredInCompatibilityMode()
    {
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "w3.bundle"), "body",
            TriPositions, TriIndices, Bones, skinWidth: 3);
        var field = Field("w3.bundle", "body");

        Assert.Null(StreamDump.Route(field, BuildMode.GpuSkinning));
        Assert.Equal(StreamDump.ReplaceRoute.Pooled, StreamDump.Route(field, BuildMode.Compatibility));
        Assert.False(StreamDump.GameSkins(field));
    }

    [Fact]
    public void AStaticMeshIsRigidInBothModes()
    {
        SyntheticBundle.BuildOneMesh(Path.Combine(_root, "rigid.bundle"), "prop", TriPositions, TriIndices);
        var field = Field("rigid.bundle", "prop");

        Assert.Equal(StreamDump.ReplaceRoute.Rigid, StreamDump.Route(field, BuildMode.GpuSkinning));
        Assert.Equal(StreamDump.ReplaceRoute.Rigid, StreamDump.Route(field, BuildMode.Compatibility));
        Assert.False(StreamDump.GameSkins(field));
        Assert.Null(StreamDump.CompatibilityRefusalOf(field));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void ABlendShapeMeshIsSkinnedByTheGameLosingItsExpressionsAndHasNoCompatibilityRoute(int skinWidth)
    {
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, $"shapes{skinWidth}.bundle"), "face",
            TriPositions, TriIndices, Bones, blendShapes: 4, skinWidth: skinWidth);
        var field = Field($"shapes{skinWidth}.bundle", "face");

        Assert.Equal(StreamDump.ReplaceRoute.Skinned, StreamDump.Route(field, BuildMode.GpuSkinning));
        Assert.True(StreamDump.GameSkins(field));
        Assert.True(StreamDump.LosesExpressions(field));
        Assert.Null(StreamDump.Route(field, BuildMode.Compatibility));
        Assert.Equal(StreamDump.CompatibilityRefusal.BlendShapes, StreamDump.CompatibilityRefusalOf(field));
        // the offering rule is GPU mode's, so the face is offered for Replace
        Assert.Null(StreamDump.ReplaceRefusal(field));
    }

    [Fact]
    public void ASpringChainMeshIsSkinnedByTheGameAndHasNoCompatibilityRoute()
    {
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "spring.bundle"), "charm",
            TriPositions, TriIndices, new uint[] { 0x9e3779b9, SpringRoot });
        var field = Field("spring.bundle", "charm");

        Assert.Equal(StreamDump.ReplaceRoute.Skinned, StreamDump.Route(field, BuildMode.GpuSkinning));
        Assert.Null(StreamDump.Route(field, BuildMode.Compatibility));
        Assert.Equal(StreamDump.CompatibilityRefusal.SpringChain, StreamDump.CompatibilityRefusalOf(field));
        // the offering rule is GPU mode's, so the part is still offered for Replace
        Assert.Null(StreamDump.ReplaceRefusal(field));
    }

    [Fact]
    public void TheModeAnswerSaysWhetherTheGameSkinsThePartAndWhyCompatibilityModeCannotBuildIt()
    {
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "spring2.bundle"), "charm",
            TriPositions, TriIndices, new uint[] { 0x9e3779b9, SpringRoot });
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "hair3.bundle"), "hair",
            TriPositions, TriIndices, Bones);
        SyntheticBundle.BuildOneMesh(Path.Combine(_root, "prop2.bundle"), "prop", TriPositions, TriIndices);
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "face6.bundle"), "face",
            TriPositions, TriIndices, Bones, blendShapes: 6);

        Assert.Equal(new PartSkinGate.ModeAnswer(true, StreamDump.CompatibilityRefusal.SpringChain),
            PartSkinGate.Modes(Bundles("b_spring", "spring2.bundle"), "b_spring", "charm"));
        Assert.Equal(new PartSkinGate.ModeAnswer(true, null),
            PartSkinGate.Modes(Bundles("b_hair", "hair3.bundle"), "b_hair", "hair"));
        Assert.Equal(new PartSkinGate.ModeAnswer(false, null),
            PartSkinGate.Modes(Bundles("b_prop", "prop2.bundle"), "b_prop", "prop"));
        Assert.Equal(new PartSkinGate.ModeAnswer(true, StreamDump.CompatibilityRefusal.BlendShapes, LosesExpressions: true),
            PartSkinGate.Modes(Bundles("b_face", "face6.bundle"), "b_face", "face"));
        Assert.Equal(CoreStrings.CompatibilityReasonSpringBones,
            PartSkinGate.CompatibilityReason(StreamDump.CompatibilityRefusal.SpringChain));
        Assert.Equal(CoreStrings.CompatibilityReasonExpressions,
            PartSkinGate.CompatibilityReason(StreamDump.CompatibilityRefusal.BlendShapes));
    }

    [Fact]
    public void AModeAnswerTheReadCannotReachIsNoAnswer()
    {
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "hair4.bundle"), "hair4",
            TriPositions, TriIndices, Bones);

        Assert.Null(PartSkinGate.Modes(_ => null, "b_gone", "hair4"));
        Assert.Null(PartSkinGate.Modes(Bundles("b_hair4", "hair4.bundle"), "b_hair4", "not_here"));
        Assert.Null(PartSkinGate.Modes(_ => throw new IOException("locked"), "b_hair4", "hair4"));
    }

    [Fact]
    public void TheMemoizedModeAnswerReadsAMeshOnceAndRetriesAReadThatFailed()
    {
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "spring5.bundle"), "charm",
            TriPositions, TriIndices, new uint[] { 0x9e3779b9, SpringRoot });
        byte[] bytes = File.ReadAllBytes(Path.Combine(_root, "spring5.bundle"));
        int reads = 0;
        bool held = true;
        var gate = new MeshEditGate(id =>
        {
            reads++;
            return held ? null : id == "b_spring" ? bytes : null;
        });

        Assert.Null(gate.Modes("b_spring", "charm"));
        held = false;
        var answer = gate.Modes("b_spring", "charm");
        Assert.Equal(StreamDump.CompatibilityRefusal.SpringChain, answer?.Compatibility);
        Assert.Equal(answer, gate.Modes("b_spring", "charm"));
        Assert.Equal(2, reads);
    }

    [Fact]
    public void TheBuildLogPhrasingComesFromTheSameAnswer()
    {
        // One rule, two renderings: the build log's sentence must not be able to drift from the branch the
        // pane reads.
        SyntheticBundle.BuildOneSkinnedMesh(Path.Combine(_root, "face2.bundle"), "face2",
            TriPositions, TriIndices, Bones, blendShapes: 28);
        var field = new Bundles.BundleReader()
            .GetMeshField(File.ReadAllBytes(Path.Combine(_root, "face2.bundle")), "face2");

        Assert.NotNull(field);
        Assert.Equal(StreamDump.SkinRefusal.BlendShapes, StreamDump.UnrecoverableSkin(field!)?.Kind);
        Assert.Equal(28, StreamDump.UnrecoverableSkin(field!)?.BlendShapes);
        Assert.Contains("28 blend shapes", StreamDump.UnrecoverableSkinReason(field!));
    }
}
