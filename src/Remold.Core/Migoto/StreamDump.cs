using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using AssetsTools.NET;
using Remold.Core.Bundles;
using Remold.Core.Mesh;

namespace Remold.Core.Migoto;

/// <summary>
/// Dump a skinned bundle mesh into the raw buffers an offline 3DMigoto LBS build consumes. Each vertex
/// stream IS a GPU buffer and m_IndexBuffer IS the index buffer, sliced without decode — except the skin
/// stream, which goes out in the canonical float4/uint4 shape (<see cref="Mesh.SkinLayout"/>) so a mesh
/// stored at any influence width reads like any other. Emits into <c>outDir</c>:
///   stream0.buf / stream1.buf / stream2.buf   raw stream slices (pos·nrm·tan / color·uv / weights·indices)
///   ib.buf                                     raw m_IndexBuffer bytes
///   bindpose.json                              per-bone bindpose(16) + rest pivot(3)
///   meta.json                                  stream manifest + counts + index format + channel table + submeshes
/// Operates on already-deobfuscated bundle bytes.
/// </summary>
public static class StreamDump
{
    public readonly record struct StreamInfo(int Stream, int Stride, int Bytes);

    public readonly record struct Result(
        string Mesh, int VertexCount, int BoneCount, int IndexFormat, int IndexBytes,
        IReadOnlyList<StreamInfo> Streams, string OutDir);

    /// <summary>Why a mesh's geometry is not offered for Replace. The kinds are separate answers because
    /// they are separate facts about the mesh, and a caller phrasing them for the modder says different
    /// things about each. They are the halves of the recoverable-skin rule
    /// (<see cref="UnrecoverableSkin"/>).</summary>
    public enum SkinRefusal
    {
        /// <summary>The mesh carries blend shapes, so its posed vertices aren't pure LBS.</summary>
        BlendShapes,

        /// <summary>The skin stream carries no per-vertex influences recovery can read: it is absent, or it
        /// is spelled in a shape no lossless widening brings to float4 weights + uint4 indices.</summary>
        SkinLayout,
    }

    /// <summary>Why this mesh can't feed palette recovery, or null when it can, plus the blend-shape count on
    /// the <see cref="SkinRefusal.BlendShapes"/> branch (0 on the other). Recovery needs a skin stream it can
    /// read as float4 weights + uint4 indices (<see cref="Mesh.SkinLayout"/>, which admits every stored
    /// influence width that widens into that shape losslessly) and pure-LBS posing: static layouts carry no
    /// such stream, and a blend-shape mesh's morphs would be absorbed as bone error. THE one home for the
    /// rule — every phrasing of it derives from here.</summary>
    public static (SkinRefusal Kind, int BlendShapes)? UnrecoverableSkin(AssetTypeValueField meshField)
    {
        int shapes = BlendShapeCount(meshField);
        if (shapes > 0) return (SkinRefusal.BlendShapes, shapes);
        return Mesh.SkinLayout.Recoverable(meshField) ? null : (SkinRefusal.SkinLayout, 0);
    }

    /// <summary>How many blend shapes the mesh declares. The game drives a face's expressions with
    /// them.</summary>
    internal static int BlendShapeCount(AssetTypeValueField meshField)
    {
        var shapesField = meshField["m_Shapes"];
        return shapesField.IsDummy ? 0 : shapesField["shapes"]["Array"].Children.Count;
    }

    /// <summary>Whether the mesh's skin is one the game's skinning pass reads and this app reads: a skin
    /// stream <see cref="Mesh.SkinLayout"/> takes, storing one, two or four influences per vertex. Blend
    /// shapes play no part in it.</summary>
    static bool PassReadsSkin(AssetTypeValueField meshField) =>
        Mesh.SkinLayout.Recoverable(meshField) && StoredInfluences(meshField) is 1 or 2 or 4;

    /// <summary>How a replacement of a mesh's geometry reaches the screen.</summary>
    public enum ReplaceRoute
    {
        /// <summary>The pooled swap: the game poses this draw per vertex, so the donor is skinned into a
        /// palette recovered from the captured vanilla draws.</summary>
        Pooled,

        /// <summary>A direct geometry swap: the draw carries no per-vertex posing to reproduce, so the
        /// compiled donor streams stand in for the vanilla ones and nothing is recovered.</summary>
        Rigid,

        /// <summary>The game skins the replacement: at each pass that skins the part, the donor is drawn
        /// a second time through the game's own bone matrices into a buffer of the mod's own, and the part's
        /// draws read that buffer (<see cref="SkinnedCompile"/>).</summary>
        Skinned,
    }

    /// <summary>The route a Replace on this mesh takes in <paramref name="mode"/>, or null when that mode
    /// can't replace its geometry at all. THE one home for the routing rule.
    ///
    /// <para>In <see cref="BuildMode.GpuSkinning"/> a mesh storing one, two or four influences per vertex in
    /// a skin stream this app reads is <see cref="ReplaceRoute.Skinned"/>: the game's own skinning pass reads
    /// exactly that width. That holds with blend shapes too: the replacement is skinned from its bind pose,
    /// so it shows none of the game's expressions (<see cref="LosesExpressions"/>). A mesh storing NO
    /// influences is <see cref="ReplaceRoute.Rigid"/>: nothing per vertex to reproduce, unless it carries
    /// blend shapes, which no route of this mode poses. A skin spelled in a shape this app can't read, or
    /// stored three wide, is refused.</para>
    ///
    /// <para>In <see cref="BuildMode.Compatibility"/> a mesh that can feed palette recovery is
    /// <see cref="ReplaceRoute.Pooled"/>, whatever width its skin is stored at, since its draws are posed by
    /// exactly what the stream carries; a mesh storing no influences is <see cref="ReplaceRoute.Rigid"/>.
    /// Blend shapes are refused, and so is a skin spelled in a shape recovery can't read, which IS posed per
    /// vertex and needs exactly the recovery its stream can't feed. A mesh
    /// <see cref="CompatibilityRefusalOf"/> refuses takes no route in this mode.</para></summary>
    public static ReplaceRoute? Route(AssetTypeValueField meshField, BuildMode mode) => mode switch
    {
        BuildMode.Compatibility => CompatibilityRefusalOf(meshField) is not null ? null
            : UnrecoverableSkin(meshField) switch
            {
                null => ReplaceRoute.Pooled,
                (SkinRefusal.BlendShapes, _) => null,
                _ => StoredInfluences(meshField) == 0 ? ReplaceRoute.Rigid : null,
            },
        _ => PassReadsSkin(meshField) ? ReplaceRoute.Skinned
            : StoredInfluences(meshField) == 0 && BlendShapeCount(meshField) == 0 ? ReplaceRoute.Rigid
            : null,
    };

    /// <summary>Why compatibility mode cannot build a Replace on a mesh that <see cref="BuildMode.GpuSkinning"/>
    /// builds. Each kind is its own answer because the modder reads a different reason for each.</summary>
    public enum CompatibilityRefusal
    {
        /// <summary>The mesh is skinned to a runtime spring chain (<see cref="Skeleton.BoneTable.HasSpringChain"/>):
        /// the game simulates those bones on its own, and the recovery compatibility mode poses a
        /// replacement with does not author against that simulation.</summary>
        SpringChain,

        /// <summary>The mesh carries blend shapes, which the game drives a face's expressions with: the
        /// recovery compatibility mode poses a replacement with reads posed vertices as pure bone skinning,
        /// and a blend shape's morph is not.</summary>
        BlendShapes,
    }

    /// <summary>Why compatibility mode cannot build a Replace on this mesh, or null when nothing about the
    /// mesh stops it there. Read off the mesh alone, so the answer is known before any build. A mesh no
    /// mode can replace (<see cref="ReplaceRefusal"/>) is not offered for Replace at all; this answer is
    /// only read beside that one, and names blend shapes only on a mesh GPU-skinning mode builds.</summary>
    public static CompatibilityRefusal? CompatibilityRefusalOf(AssetTypeValueField meshField) =>
        Skeleton.BoneTable.HasSpringChain(BoneNameHashes(meshField)) ? CompatibilityRefusal.SpringChain
        : LosesExpressions(meshField) ? CompatibilityRefusal.BlendShapes
        : null;

    /// <summary>Whether a Replace on this mesh, built in <see cref="BuildMode.GpuSkinning"/>, leaves the game's
    /// expressions off the replacement: the mesh carries blend shapes and the game's skinning pass skins
    /// the replacement from its bind pose. Bone-driven movement, such as the gaze, still shows.</summary>
    public static bool LosesExpressions(AssetTypeValueField meshField) =>
        BlendShapeCount(meshField) > 0 && PassReadsSkin(meshField);

    /// <summary>The mesh's own bone table, as bone-path hashes in the order its skin indexes them.</summary>
    internal static IEnumerable<uint> BoneNameHashes(AssetTypeValueField meshField) =>
        meshField["m_BoneNameHashes"]["Array"].Children.Select(c => c.AsUInt);

    /// <summary>Whether a Replace on this mesh is one the game skins in <see cref="BuildMode.GpuSkinning"/>,
    /// the one kind of Replace whose build differs between the two modes.</summary>
    public static bool GameSkins(AssetTypeValueField meshField) =>
        Route(meshField, BuildMode.GpuSkinning) == ReplaceRoute.Skinned;

    /// <summary>Why <see cref="Route"/> answers no route for this mesh in GPU-skinning mode, or null when it
    /// answers one: which parts are offered for Replace at all. A mesh with blend shapes and no skin
    /// weights is refused for its blend shapes; any other refusal is about the skin, a shape or a width no
    /// route reads. Every surface that refuses a Replace asks this, so none refuses what <see cref="Route"/>
    /// takes or offers what it refuses.</summary>
    public static (SkinRefusal Kind, int BlendShapes)? ReplaceRefusal(AssetTypeValueField meshField) =>
        Route(meshField, BuildMode.GpuSkinning) is not null ? null
            : BlendShapeCount(meshField) is > 0 and var shapes && StoredInfluences(meshField) == 0
                ? (SkinRefusal.BlendShapes, shapes)
                : (SkinRefusal.SkinLayout, 0);

    /// <summary><see cref="ReplaceRefusal"/> as a reason a modder reads, or null when the mesh takes a
    /// route.</summary>
    public static SkinWhy? ReplaceRefusalWhy(AssetTypeValueField meshField) =>
        ReplaceRefusal(meshField) switch
        {
            (SkinRefusal.BlendShapes, var n) => new SkinWhy(SkinReason.BlendShapes, n),
            (_, _) => new SkinWhy(StoredInfluences(meshField) == 0
                ? SkinReason.NoWeights : SkinReason.UnreadableLayout),
            null => null,
        };

    /// <summary>The mesh's stored per-vertex influence count: BlendWeight's stored dimension, or
    /// BlendIndices' when the layout stores indices alone (each weight implicitly 1), and 0 with neither
    /// channel — a static mesh. A channel's dimension byte carries the semantic count in its high nibble,
    /// so only the low one is the storage width.</summary>
    internal static int StoredInfluences(AssetTypeValueField meshField)
    {
        var ch = meshField["m_VertexData"]["m_Channels"]["Array"].Children;
        int Dim(int i) => i < ch.Count ? ch[i]["dimension"].AsByte & 0xF : 0;
        int weights = Dim(12);
        return weights > 0 ? weights : Dim(13);
    }

    /// <summary>What a refusal names as the reason a mesh's skin can't be replaced.</summary>
    public enum SkinReason
    {
        BlendShapes,
        NoWeights,
        UnreadableLayout,

        /// <summary>The skin rule passed the mesh, but its weights still did not read.</summary>
        WeightsUnread,
    }

    /// <summary>A skin refusal's reason, carried as a value so each surface phrases it: <see cref="English"/>
    /// for exception messages and the build log, <see cref="Shown"/> for the refusal a modder reads.
    /// <paramref name="BlendShapes"/> is the count on the <see cref="SkinReason.BlendShapes"/> branch.</summary>
    public readonly record struct SkinWhy(SkinReason Reason, int BlendShapes = 0)
    {
        public string English => Reason switch
        {
            SkinReason.BlendShapes => string.Create(CultureInfo.InvariantCulture,
                $"it has {BlendShapes} blend shapes, which the swap can't reproduce"),
            SkinReason.NoWeights => "it has no skin weights",
            SkinReason.UnreadableLayout => "its skin weights are stored in a shape this app can't read",
            _ => "its skin weights can't be read",
        };

        public string Shown => Reason switch
        {
            SkinReason.BlendShapes => CoreStrings.SkinReasonBlendShapes(BlendShapes),
            SkinReason.NoWeights => CoreStrings.SkinReasonNoWeights,
            SkinReason.UnreadableLayout => CoreStrings.SkinReasonUnreadableLayout,
            _ => CoreStrings.SkinReasonWeightsUnread,
        };
    }

    /// <summary>Why <see cref="UnrecoverableSkin"/> refuses the mesh, or null when the mesh can feed palette
    /// recovery. Every stored influence count 1–4 is one recovery accepts, so a layout refusal with
    /// influences present is about the shape they are spelled in — an index format, a stream, a channel
    /// sharing the stream — and only a mesh storing none is refused for the count itself.</summary>
    public static SkinWhy? UnrecoverableSkinWhy(AssetTypeValueField meshField) =>
        UnrecoverableSkin(meshField) switch
        {
            (SkinRefusal.BlendShapes, var n) => new SkinWhy(SkinReason.BlendShapes, n),
            (SkinRefusal.SkinLayout, _) => new SkinWhy(StoredInfluences(meshField) == 0
                ? SkinReason.NoWeights : SkinReason.UnreadableLayout),
            _ => null,
        };

    /// <summary><see cref="UnrecoverableSkinWhy"/> in English, for exception messages and the build log, or
    /// null when the mesh can feed palette recovery.</summary>
    public static string? UnrecoverableSkinReason(AssetTypeValueField meshField) =>
        UnrecoverableSkinWhy(meshField)?.English;

    /// <summary>The bone hashes this mesh's skin actually POSES: the ones carrying nonzero summed vertex
    /// weight. A hash listed in <c>m_BoneNameHashes</c> with no weight behind it moves no vertex, so the
    /// mesh asks a palette for nothing at that bone. The sum is the same one
    /// <see cref="PoolMath.BuildUnion"/> assigns ownership by and <see cref="MigotoEmitter.SummedWeights"/> reads
    /// off a dumped skin stream, so a caller reasoning about whether a bone's palette row would be WRITTEN
    /// reads the same quantity the writer does. Three sources, one quantity: they must agree, or a mesh's
    /// bones would be admitted by one gate and refused by another.
    ///
    /// <para>Throws <see cref="InvalidDataException"/> for a mesh the skin rule already refuses: without a
    /// skin stream <see cref="Mesh.SkinLayout"/> can read as float4 weights + uint4 indices there is nothing
    /// to sum.</para></summary>
    public static HashSet<uint> WeightedBoneHashes(AssetTypeValueField meshField)
    {
        if (UnrecoverableSkinReason(meshField) is { } why)
            throw new InvalidDataException($"the mesh's skin weights can't be read: {why}");
        var skin = MeshSkin.Decode(meshField);
        var s2 = Mesh.SkinLayout.Canonical(meshField);
        const int stride = Mesh.SkinLayout.CanonicalStride;
        var summed = new double[skin.BoneCount];
        for (int o = 0; o + stride <= s2.Length; o += stride)
            for (int k = 0; k < 4; k++)
            {
                float w = BitConverter.ToSingle(s2, o + k * 4);
                if (w <= 0) continue;
                uint local = BitConverter.ToUInt32(s2, o + 16 + k * 4);
                if (local < (uint)summed.Length) summed[local] += w;
            }
        var weighted = new HashSet<uint>();
        for (int b = 0; b < summed.Length; b++)
            if (summed[b] > 0) weighted.Add(skin.BoneHashes[b]);
        return weighted;
    }

    /// <summary><paramref name="reader"/> lets a caller dumping several meshes out of one bundle share the
    /// parse; null opens the bundle for this call alone.</summary>
    public static Result Dump(byte[] deobfuscatedBundle, string meshName, string outDir, MeshSelector which = default,
        BundleReader? reader = null)
    {
        var field = (reader ?? new BundleReader()).GetMeshField(deobfuscatedBundle, meshName, which)
            ?? throw new InvalidDataException(
                $"the game files no longer hold the mesh '{meshName}'. Rescan, then build again");
        if (UnrecoverableSkinReason(field) is { } why)
            throw new InvalidDataException($"'{meshName}' can't be replaced: {why}");

        var mesh = MeshRaw.From(field);
        var skin = MeshSkin.Decode(field);
        Directory.CreateDirectory(outDir);

        // the skin stream goes out in the canonical shape recovery reads, whatever width the mesh stores it
        // at; every other stream is a verbatim slice
        var skinBytes = Mesh.SkinLayout.Canonical(field, mesh);
        for (int s = 0; s < mesh.StreamIds.Count; s++)
            File.WriteAllBytes(Path.Combine(outDir, $"stream{mesh.StreamIds[s]}.buf"),
                mesh.StreamIds[s] == Mesh.SkinLayout.SkinStream ? skinBytes : mesh.StreamBytes(s));
        File.WriteAllBytes(Path.Combine(outDir, "ib.buf"), mesh.Index);

        // bindpose.json — bindpose(16, row-major) + rest pivot (translation of the inverse bind pose)
        var sb = new StringBuilder();
        sb.Append("{\n  \"boneCount\": ").Append(skin.BoneCount).Append(",\n  \"bones\": [\n");
        for (int b = 0; b < skin.BoneCount; b++)
        {
            var bp = skin.BindPoses[b];
            Matrix4x4.Invert(bp, out var restW);
            var rp = restW.Translation;
            float[] mm = { bp.M11, bp.M12, bp.M13, bp.M14, bp.M21, bp.M22, bp.M23, bp.M24,
                           bp.M31, bp.M32, bp.M33, bp.M34, bp.M41, bp.M42, bp.M43, bp.M44 };
            sb.Append("    { \"hash\": ").Append(skin.BoneHashes[b])
              .Append(", \"rest\": [").Append(F(rp.X)).Append(',').Append(F(rp.Y)).Append(',').Append(F(rp.Z))
              .Append("], \"bindpose\": [").Append(string.Join(",", Array.ConvertAll(mm, F))).Append("] }")
              .Append(b + 1 < skin.BoneCount ? ",\n" : "\n");
        }
        sb.Append("  ]\n}\n");
        File.WriteAllText(Path.Combine(outDir, "bindpose.json"), sb.ToString());

        // meta.json — stream manifest + counts + index format + channel table + submeshes
        var meta = new StringBuilder();
        meta.Append("{\n");
        meta.Append($"  \"mesh\": \"{meshName}\", \"verts\": {mesh.VertexCount}, \"boneCount\": {skin.BoneCount},\n");
        meta.Append($"  \"indexFormat\": \"{(mesh.IndexFormat == 0 ? "R16_UINT" : "R32_UINT")}\", \"indexBufferBytes\": {mesh.Index.Length},\n");
        // the emitted stride, which is the canonical one wherever the skin stream widened
        int Emitted(int s) => mesh.StreamIds[s] == Mesh.SkinLayout.SkinStream
            ? Mesh.SkinLayout.CanonicalStride : mesh.Stride(s);
        meta.Append("  \"streams\": [");
        for (int s = 0; s < mesh.StreamIds.Count; s++)
            meta.Append(s > 0 ? ", " : "").Append($"{{ \"stream\": {mesh.StreamIds[s]}, \"stride\": {Emitted(s)} }}");
        meta.Append("],\n");
        // the mesh's own table: it describes the verbatim streams, not the widened skin stream
        MetaChannels.Append(meta, UnityMesh.ChannelsOf(field));
        meta.Append(",\n  \"submeshes\": [");
        for (int s = 0; s < mesh.Submeshes.Count; s++)
            meta.Append(s > 0 ? ", " : "").Append($"{{ \"firstByte\": {mesh.Submeshes[s].FirstByte}, \"indexCount\": {mesh.Submeshes[s].IndexCount}, \"baseVertex\": {mesh.Submeshes[s].BaseVertex} }}");
        meta.Append("]\n}\n");
        File.WriteAllText(Path.Combine(outDir, "meta.json"), meta.ToString());

        var streams = new List<StreamInfo>();
        for (int s = 0; s < mesh.StreamIds.Count; s++)
            streams.Add(new StreamInfo(mesh.StreamIds[s], Emitted(s), mesh.VertexCount * Emitted(s)));
        return new Result(meshName, mesh.VertexCount, skin.BoneCount, mesh.IndexFormat, mesh.Index.Length, streams, outDir);
    }

    static string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);
}
