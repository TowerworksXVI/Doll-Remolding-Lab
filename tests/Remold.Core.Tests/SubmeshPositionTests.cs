using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Remold.Core.Mesh;
using Remold.Core.Tests.Support;
using Remold.Core.Text;
using SharpGLTF.Schema2;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>
/// A submesh's position is the material position it draws under, and glTF cannot hold a primitive with
/// no indices. A submesh with no faces therefore has no primitive, and each primitive names the submesh
/// it is, so the submeshes after an empty one come back at their own positions rather than one lower.
/// </summary>
public class SubmeshPositionTests
{
    // three triangles over one six-vertex pool, one per submesh when all three are present
    private static readonly int[] First = { 0, 1, 2 };
    private static readonly int[] Second = { 1, 3, 2 };
    private static readonly int[] Third = { 3, 4, 5 };

    private static UnityMesh Patch(params int[][] submeshes) => new()
    {
        Name = "veil",
        VertexCount = 6,
        Channels = new Dictionary<string, float[]>
        {
            ["Vertex"] = new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0, 2, 1, 0, 2, 2, 0 },
            ["Normal"] = Enumerable.Range(0, 6).SelectMany(_ => new float[] { 0, 0, 1 }).ToArray(),
            ["TexCoord0"] = new float[] { 0, 0, 1, 0, 0, 1, 1, 1, 0.5f, 1, 0.5f, 0.5f },
            ["BlendWeight"] = Enumerable.Range(0, 6).SelectMany(_ => new float[] { 1, 0, 0, 0 }).ToArray(),
            ["BlendIndices"] = new float[6 * 4],
        },
        Dims = new Dictionary<string, int>
        {
            ["Vertex"] = 3, ["Normal"] = 3, ["TexCoord0"] = 2, ["BlendWeight"] = 4, ["BlendIndices"] = 4,
        },
        Submeshes = submeshes.ToList(),
    };

    private static MeshSkin OneBone() => new()
    {
        BoneHashes = new uint[] { 0x1234abcd },
        BindPoses = new[] { Matrix4x4.Identity },
    };

    /// <summary>The submesh each primitive of the file's one mesh names, in file order; null where a
    /// primitive names none.</summary>
    private static int?[] Named(string glb) =>
        ModelRoot.Load(glb).LogicalMeshes[0].Primitives
            .Select(primitive => (primitive.Extras as JsonObject)?[MeshGltf.SubmeshExtra]?.GetValue<int>())
            .ToArray();

    /// <summary>Rewrite what each primitive of the file's one mesh names; null removes the name.</summary>
    private static void Rename(string glb, params int?[] names)
    {
        var model = ModelRoot.Load(glb);
        var primitives = model.LogicalMeshes[0].Primitives;
        Assert.Equal(primitives.Count, names.Length);
        for (int i = 0; i < names.Length; i++)
            primitives[i].Extras = names[i] is { } name ? new JsonObject { [MeshGltf.SubmeshExtra] = name } : null;
        model.SaveGLB(glb);
    }

    private static string Png(string path, byte shade)
    {
        using var image = new Image<Rgba32>(4, 4, new Rgba32(shade, shade, shade, 255));
        image.SaveAsPng(path);
        return path;
    }

    [Fact]
    public void A_submesh_with_no_faces_keeps_the_ones_after_it_in_place()
    {
        using var game = new TempGame();
        string glb = game.At("gap.glb");

        MeshGltf.ExportGlb(Patch(Array.Empty<int>(), Second, Third), glb);
        var back = MeshGltf.ImportGlb(glb);

        Assert.Equal(new int?[] { 1, 2 }, Named(glb));
        Assert.Equal(3, back.Submeshes.Count);
        Assert.Empty(back.Submeshes[0]);
        Assert.Equal(3, back.Submeshes[1].Length);
        Assert.Equal(3, back.Submeshes[2].Length);
        // the two surviving triangles are different triangles, each at its own position
        Assert.Equal(Second.Order(), back.Submeshes[1].Order());
        Assert.Equal(Third.Order(), back.Submeshes[2].Order());
    }

    [Fact]
    public void A_rigged_mesh_keeps_its_positions_the_same_way()
    {
        using var game = new TempGame();
        string glb = game.At("gap-rigged.glb");

        MeshGltf.ExportRiggedGlb(Patch(First, Array.Empty<int>(), Third), OneBone(), _ => null, glb);
        var back = MeshGltf.ImportPayload(glb).Mesh;

        Assert.Equal(new int?[] { 0, 2 }, Named(glb));
        Assert.Equal(new[] { 3, 0, 3 }, back.Submeshes.Select(indices => indices.Length).ToArray());
        Assert.Equal(Third.Order(), back.Submeshes[2].Order());
    }

    [Fact]
    public void A_mesh_with_every_submesh_present_names_them_in_order()
    {
        using var game = new TempGame();
        string glb = game.At("full.glb");

        MeshGltf.ExportGlb(Patch(First, Second, Third), glb);

        Assert.Equal(new int?[] { 0, 1, 2 }, Named(glb));
        Assert.Equal(new[] { 3, 3, 3 },
            MeshGltf.ImportGlb(glb).Submeshes.Select(indices => indices.Length).ToArray());
    }

    /// <summary>What a Blender send looks like when the modder leaves the first slot without faces: two
    /// primitives, naming slots 1 and 2.</summary>
    [Fact]
    public void Primitives_naming_later_slots_land_on_those_slots()
    {
        using var game = new TempGame();
        string glb = game.At("returned.glb");
        MeshGltf.ExportGlb(Patch(Second, Third), glb);
        Rename(glb, 1, 2);

        var back = MeshGltf.ImportGlb(glb);

        Assert.Equal(new[] { 0, 3, 3 }, back.Submeshes.Select(indices => indices.Length).ToArray());
        Assert.Equal(Second.Order(), back.Submeshes[1].Order());
        Assert.Equal(Third.Order(), back.Submeshes[2].Order());
    }

    [Fact]
    public void Primitives_are_placed_by_name_whatever_order_the_file_lists_them_in()
    {
        using var game = new TempGame();
        string glb = game.At("reordered.glb");
        MeshGltf.ExportGlb(Patch(Second, Third), glb);
        Rename(glb, 2, 0);

        var back = MeshGltf.ImportGlb(glb);

        Assert.Equal(new[] { 3, 0, 3 }, back.Submeshes.Select(indices => indices.Length).ToArray());
        Assert.Equal(Third.Order(), back.Submeshes[0].Order());
        Assert.Equal(Second.Order(), back.Submeshes[2].Order());
    }

    /// <summary>Blender writes each primitive over its own vertices. Read back, the vertices follow file
    /// order and each primitive's triangles still point at its own, whichever slot it names.</summary>
    [Fact]
    public void Primitives_with_their_own_vertices_keep_them_when_placed_by_name()
    {
        using var game = new TempGame();
        string glb = game.At("own-pools.glb");
        var model = ModelRoot.CreateModel();
        var mesh = model.CreateMesh("veil");
        // the first primitive sits at x = 0..1, the second at x = 10..11
        foreach (float x in new[] { 0f, 10f })
            mesh.CreatePrimitive()
                .WithVertexAccessor("POSITION", new[]
                {
                    new Vector3(x, 0, 0), new Vector3(x + 1, 0, 0), new Vector3(x, 1, 0),
                })
                .WithIndicesAccessor(PrimitiveType.TRIANGLES, new[] { 0, 1, 2 });
        model.UseScene("scene").CreateNode("veil").WithMesh(mesh);
        model.SaveGLB(glb);
        Rename(glb, 2, 0);

        var back = MeshGltf.ImportGlb(glb);

        Assert.Equal(6, back.VertexCount);
        Assert.Equal(new[] { 3, 0, 3 }, back.Submeshes.Select(indices => indices.Length).ToArray());
        float[] xs = back.Channels["Vertex"].Where((_, i) => i % 3 == 0).Select(Math.Abs).ToArray();
        // the primitive naming slot 2 came first in the file and holds the vertices near the origin
        Assert.All(back.Submeshes[2], index => Assert.InRange(xs[index], 0f, 1f));
        Assert.All(back.Submeshes[0], index => Assert.InRange(xs[index], 10f, 11f));
    }

    [Fact]
    public void Primitives_naming_no_slot_are_read_in_file_order()
    {
        using var game = new TempGame();
        string glb = game.At("unnamed.glb");
        MeshGltf.ExportGlb(Patch(Second, Third), glb);
        Rename(glb, null, null);

        var back = MeshGltf.ImportGlb(glb);

        Assert.Equal(new[] { 3, 3 }, back.Submeshes.Select(indices => indices.Length).ToArray());
        Assert.Equal(Second.Order(), back.Submeshes[0].Order());
    }

    [Theory]
    [InlineData(1, null)]    // one primitive named, one not
    [InlineData(1, 1)]       // two primitives on one slot
    [InlineData(0, -1)]      // a slot below the first
    [InlineData(0, 40000)]   // a slot past any a mesh can have
    public void Slot_names_that_cannot_all_be_true_refuse_the_file(int first, int? second)
    {
        using var game = new TempGame();
        string glb = game.At("inconsistent.glb");
        MeshGltf.ExportGlb(Patch(Second, Third), glb);
        Rename(glb, first, second);

        var refusal = Assert.Throws<InvalidOperationException>(() => MeshGltf.ImportGlb(glb));

        Assert.Contains("veil", refusal.Message);
    }

    /// <summary>The returned maps are read per submesh, so a part that came back with its first slot
    /// emptied still answers for three: the emptied one keeps its rows, and a picture painted on the
    /// third lands on the third.</summary>
    [Fact]
    public void Returned_maps_answer_for_every_submesh_position()
    {
        using var game = new TempGame();
        string stock = Png(game.At("stock.png"), 20);
        string painted = Png(game.At("painted.png"), 90);
        string opened = game.At("opened.glb");
        string returned = game.At("returned.glb");
        MeshGltf.ExportGlb(Patch(First, Second, Third), opened, textureTransport: new[]
        {
            Source(0, stock), Source(1, stock), Source(2, stock),
        });
        MeshGltf.ExportGlb(Patch(Array.Empty<int>(), Second, Third), returned, textureTransport: new[]
        {
            Source(0, stock), Source(1, stock), Source(2, painted),
        });

        var maps = MeshGltf.ReadSubmeshMaps(returned, "veil", opened);

        Assert.Equal(3, maps.Count);
        Assert.Equal(MapAnswer.Untouched, maps[0].BaseColor.Answer);
        Assert.Equal(MapAnswer.Untouched, maps[1].BaseColor.Answer);
        Assert.Equal(MapAnswer.Authored, maps[2].BaseColor.Answer);

        static TextureTransportSource Source(int submesh, string png) =>
            new("veil", submesh, submesh, "_BaseMap", MapKind.BaseColor, png, $"stock{submesh}", "bundle",
                71 + submesh, true);
    }

    /// <summary>A picture painted on a slot that came back with no faces has nowhere to go. It is named
    /// in a note and not taken, rather than dropped without a word.</summary>
    [Fact]
    public void A_picture_painted_on_a_slot_with_no_faces_is_named_and_not_taken()
    {
        using var game = new TempGame();
        string stock = Png(game.At("stock.png"), 20);
        string painted = Png(game.At("painted.png"), 90);
        string opened = game.At("opened.glb");
        string returned = game.At("returned.glb");
        MeshGltf.ExportGlb(Patch(First, Second), opened, textureTransport: new[]
        {
            Source(0, stock), Source(1, stock),
        });
        MeshGltf.ExportGlb(Patch(Array.Empty<int>(), Second), returned, textureTransport: new[]
        {
            Source(0, painted), Source(1, stock),
        });
        var notes = new List<string>();

        var maps = MeshGltf.ReadSubmeshMaps(returned, "veil", opened, notes.Add);

        Assert.Equal(MapAnswer.None, maps[0].BaseColor.Answer);
        Assert.Equal(MapAnswer.Untouched, maps[1].BaseColor.Answer);
        Assert.Matches(CatalogShape.Of(CoreStrings.BlenderIgnoredNoSubmesh(CatalogShape.Any, 1)),
            Assert.Single(notes));

        static TextureTransportSource Source(int submesh, string png) =>
            new("veil", submesh, submesh, "_BaseMap", MapKind.BaseColor, png, $"stock{submesh}", "bundle",
                71 + submesh, true);
    }
}
