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
/// The skinning pass of a level with blend shapes, as the emitter writes it. A face's pass binds, while one of
/// its blend shapes is active, a buffer the game rebuilds from the shapes under a key that covers its size
/// alone, so the donor's draw at the pass runs under that key too, beside the face's own stream 1. Covers the
/// size-only key, the pinned text, and the stream-1 tag: reused where another change already tags the stream,
/// and walked for collisions with every other tag.
/// </summary>
public partial class SkinnedReplaceTests
{
    // ---- the size-only key ----------------------------------------------------------------------------

    [Theory]
    // a face's pass input while a blend shape is active, dumped (2,604 vertices)
    [InlineData(2604, 0xf5a00302u)]
    // the slot-0 buffer of a part posed without the pass, dumped (9,862 vertices)
    [InlineData(9862, 0x6099acf9u)]
    public void The_size_only_key_is_a_dynamic_vertex_buffer_of_the_stream_0_size(int vertices, uint dumped)
    {
        Assert.Equal(dumped, BufferHash.HashDynamicVertexBuffer((uint)(vertices * 40)));
    }

    [Fact]
    public void A_meshs_size_only_key_is_its_dynamic_slot_0_hash()
    {
        MakeEnv(lod0Shapes: 3);
        var field = new Remold.Core.Bundles.BundleReader()
            .GetMeshField(File.ReadAllBytes(Path.Combine(_root, "k0.bundle")), Part)!;
        var raw = Remold.Core.Mesh.MeshRaw.From(field);

        Assert.Equal(BufferHash.HashDynamicVertexBuffer((uint)(raw.VertexCount * 40)), BufferHash.Compute(raw).Vb0);
    }

    // ---- the emitted text -----------------------------------------------------------------------------

    /// <summary>One skinned replacement of a face, its full-detail level with blend shapes and its lower
    /// level without, behind the mod's key. Stream 0 <c>5a5a0001</c>, stream 2 <c>5b5b0001</c>, the size-only
    /// key <c>5c5c0001</c> and stream 1 <c>5d5d0001</c> at full detail.</summary>
    private PoolBuildRequest FaceRequest(IReadOnlyList<StockMapTag>? stockMaps = null, string stream1 = "5d5d0001")
    {
        string donor = Path.Combine(_root, "donor");
        SyntheticPool.WriteDonor(donor, verts: 8, unionBones: 2);
        string tierSkin = Path.Combine(_root, "tier_skin.buf");
        File.WriteAllBytes(tierSkin, File.ReadAllBytes(Path.Combine(donor, "stream2.buf")));
        return new PoolBuildRequest
        {
            OutDir = Path.Combine(_root, "out"),
            Pipelines = Array.Empty<ReplacePipeline>(),
            ToggleKey = "F6",
            Skinned = new[]
            {
                new SkinnedReplace
                {
                    Suffix = "face", Part = "face", DonorDir = donor,
                    Tiers = new[]
                    {
                        new SkinnedTier("face_lod0", "aaaa1111", "5a5a0001", "5b5b0001", 40,
                            Path.Combine(donor, "stream2.buf"), 32, ShapedHash: "5c5c0001", Stream1Hash: stream1),
                        new SkinnedTier("face_lod1", "aaaa2222", "5a5a0002", "5b5b0002", 40, tierSkin, 32),
                    },
                    TierLayouts = new Dictionary<string, RigidTierLayout>
                    {
                        ["aaaa2222"] = new("face_lod1", SyntheticPool.SkinnedLayout()),
                    },
                    StockMaps = stockMaps,
                },
            },
        };
    }

    [Fact]
    public void A_replaced_face_emits_the_pinned_text_contract()
    {
        var request = FaceRequest();
        new MigotoEmitter().Build(request);
        string emitted = File.ReadAllText(Path.Combine(request.OutDir, "mod.ini"));
        ModBuilderTests.AssertNoDuplicateSections(emitted);
        ModBuilderTests.AssertEveryReferencedFileShips(emitted, request.OutDir);
        Assert.False(HasPostCommand(emitted));

        bool regold = Environment.GetEnvironmentVariable("REMOLD_REGOLD") == "1";
        string goldenPath = Path.Combine(GoldenDir(), "mod_skinned_face.ini");
        if (regold) File.WriteAllText(goldenPath, emitted);
        Assert.True(File.Exists(goldenPath), $"golden asset missing: {goldenPath} (run once with REMOLD_REGOLD=1)");
        Assert.Equal(File.ReadAllText(goldenPath), emitted);
        Assert.False(regold, "REMOLD_REGOLD run regenerated the golden; rerun without it to compare");
    }

    [Fact]
    public void A_face_pass_reads_the_tag_another_change_already_puts_on_its_stream_1()
    {
        const string stream1 = "5d5d0001";
        var request = FaceRequest(new[] { new StockMapTag(stream1, StockMapKind.Albedo) });

        new MigotoEmitter().Build(request);

        string ini = File.ReadAllText(Path.Combine(request.OutDir, "mod.ini"));
        ModBuilderTests.AssertNoDuplicateSections(ini);
        string section = Assert.Single(SectionsOn(ini, stream1));
        Assert.StartsWith($"[TextureOverride_SlotTag_{stream1}]", section);
        Assert.Contains($"\nif vb1 == {MigotoEmitter.FilterAlbedo} && vb2 == {MigotoEmitter.RetexTag("5b5b0001")} "
            + "&& @so0 != 0\n", Assert.Single(SectionsOn(ini, "5c5c0001")));
    }

    [Fact]
    public void A_face_stream_1_tag_that_collides_with_another_tag_is_refused()
    {
        // 0x00e4e1c1 is 15,000,001: its derived tag is the one 00000001's is
        var request = FaceRequest(new[] { new StockMapTag("00000001", StockMapKind.Albedo) }, stream1: "00e4e1c1");
        Assert.Equal(MigotoEmitter.RetexTag("00000001"), MigotoEmitter.RetexTag("00e4e1c1"));

        Assert.Throws<AuthoredRefusalException>(() => new MigotoEmitter().Build(request));
    }
}
