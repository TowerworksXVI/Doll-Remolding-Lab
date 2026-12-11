using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using AssetsTools.NET;
using Remold.Core.Mesh;
using Remold.Core.Project;
using Remold.Core.Text;
using Remold.Core.Workbench;

namespace Remold.Core.Migoto;

/// <summary>
/// The build rules of a replacement the game skins (<see cref="StreamDump.ReplaceRoute.Skinned"/>). The donor
/// is compiled once onto the part's full-detail mesh, its bone table and its layout; each lower-detail mesh
/// of the part then gets the donor's skin data re-indexed onto that mesh's own bone table and encoded in that
/// mesh's own skin layout, because the game skins each detail level with that level's own bones.
///
/// <para>The rules, in the order the build meets them: a donor weighting a bone the full-detail table lacks
/// is refused (<see cref="OffTable"/>); at a detail level whose table lacks a bone the donor weights, a
/// vertex gives that weight to the bones the level's own mesh weights its nearest vertex to
/// (<see cref="OwnSkin"/>) where that vertex is near (<see cref="NearOwnVertex"/>) or the level has no
/// ancestor of the bone, and otherwise the weight moves to the nearest ancestor the level has; a vertex
/// weighted to more bones than a level reads keeps its strongest weights, renormalised
/// (<see cref="Retarget"/>); and at a level stating a weighted
/// bone's bind differently from the full-detail mesh, the donor's vertices are restated for that level
/// (<see cref="Restate"/>).</para>
/// </summary>
public static class SkinnedCompile
{
    /// <summary>The weight channel and the index channel of a Unity channel table.</summary>
    const int WeightChannel = 12, IndexChannel = 13;

    /// <summary>One mesh of the part as the route reads it: its bone table in the order its blend indices
    /// address, each bone's bind (row-vector), its channel table, and how many bones per vertex its skinning
    /// pass reads, which is the stored width of its skin channels.</summary>
    public sealed record TierFacts(string Mesh, IReadOnlyList<uint> Bones, IReadOnlyList<Matrix4x4> BindPoses,
        IReadOnlyList<UnityMesh.ChannelDef> Channels)
    {
        /// <summary>Bones per vertex, read off the channel table: the weight channel's stored width, or the
        /// index channel's where the layout stores indices alone (each weight implicitly 1).</summary>
        public int Width => Channels.Count > WeightChannel && Channels[WeightChannel].Dimension > 0
            ? Channels[WeightChannel].Dimension
            : Channels.Count > IndexChannel ? Channels[IndexChannel].Dimension : 0;

        /// <summary>True when the layout stores a weight per influence.</summary>
        public bool HasWeights => Channels.Count > WeightChannel && Channels[WeightChannel].Dimension > 0;

        /// <summary>The stride of stream 0, the stream the skinning pass reads in slot 0 and writes out in
        /// the same shape.</summary>
        public int Stream0Stride => UnityMesh.StreamInfo(Channels, 1).strides.GetValueOrDefault(0);

        public static TierFacts Of(string mesh, AssetTypeValueField field)
        {
            var skin = MeshSkin.Decode(field);
            if (skin.BindPoses.Count != skin.BoneCount)
                throw new InvalidDataException(
                    $"'{mesh}' lists {skin.BoneCount} bones but {skin.BindPoses.Count} bind poses");
            return new TierFacts(mesh, skin.BoneHashes, skin.BindPoses, UnityMesh.ChannelsOf(field));
        }
    }

    /// <summary>The subject's own skeleton as a parent relation over bone hashes. A mesh's bone hash is
    /// the CRC of some suffix of the bone's full path, so every suffix spelling names the bone; a hash two
    /// different bones can spell names neither.</summary>
    public sealed class BoneAncestry
    {
        readonly Dictionary<uint, int> _indexOf = new();
        readonly IReadOnlyList<SubjectBone> _bones;

        BoneAncestry(IReadOnlyList<SubjectBone> bones) => _bones = bones;

        /// <summary>Null when the subject's skeleton was not read: nothing then says what a bone's
        /// ancestors are.</summary>
        public static BoneAncestry? From(SubjectSkeleton? skeleton)
        {
            if (skeleton is null || skeleton.BoneCount == 0) return null;
            var a = new BoneAncestry(skeleton.Bones);
            var ambiguous = new HashSet<uint>();
            for (int i = 0; i < skeleton.BoneCount; i++)
            {
                var segments = new List<string>();
                var seen = new HashSet<int>();
                for (int cur = i; cur >= 0 && cur < skeleton.BoneCount && seen.Add(cur);
                     cur = skeleton.Bones[cur].ParentIndex)
                    segments.Add(skeleton.Bones[cur].Name);
                segments.Reverse();
                for (int k = 0; k < segments.Count; k++)
                {
                    uint h = Skeleton.BoneTable.Hash(string.Join("/", segments.Skip(k)));
                    if (a._indexOf.TryGetValue(h, out int prev))
                    {
                        if (prev != i) ambiguous.Add(h);
                    }
                    else a._indexOf[h] = i;
                }
            }
            foreach (uint h in ambiguous) a._indexOf.Remove(h);
            return a;
        }

        /// <summary>The bone's name, or null when the skeleton does not know the hash.</summary>
        public string? Name(uint hash) => _indexOf.TryGetValue(hash, out int i) ? _bones[i].Name : null;

        /// <summary>The nearest ancestor of <paramref name="hash"/> that <paramref name="table"/> carries, as
        /// the table spells it, or null when the skeleton does not know the bone or no ancestor is in the
        /// table.</summary>
        public uint? NearestIn(uint hash, IReadOnlyList<uint> table)
        {
            if (!_indexOf.TryGetValue(hash, out int bone)) return null;
            var byIndex = new Dictionary<int, uint>();
            foreach (uint h in table)
                if (_indexOf.TryGetValue(h, out int i)) byIndex.TryAdd(i, h);
            var seen = new HashSet<int> { bone };
            for (int cur = _bones[bone].ParentIndex; cur >= 0 && cur < _bones.Count && seen.Add(cur);
                 cur = _bones[cur].ParentIndex)
                if (byIndex.TryGetValue(cur, out uint found)) return found;
            return null;
        }
    }

    /// <summary>One bone the donor weights that the part's table lacks, and how many vertices carry weight
    /// on it.</summary>
    public readonly record struct OffTableBone(uint Hash, string Name, int Vertices);

    /// <summary>The bones the donor weights that <paramref name="table"/> lacks, ordered by the donor's own
    /// joint order. A weightless influence on such a bone moves nothing and is not counted. Joints sharing a
    /// bone hash are one entry; a joint with hash 0 names no bone, so each such joint is its own entry under
    /// its own joint name. <paramref name="name"/> names a bone by hash.</summary>
    public static IReadOnlyList<OffTableBone> OffTable(MeshApply.Payload payload, IReadOnlyList<uint> table,
        Func<uint, string> name)
    {
        if (!payload.HasSkin) return Array.Empty<OffTableBone>();
        var have = new HashSet<uint>(table);
        var joints = payload.SkinJointHashes!;
        var counts = new int[joints.Length];
        int n = payload.VertexCount;
        var seen = new HashSet<int>();
        for (int v = 0; v < n; v++)
        {
            seen.Clear();
            for (int k = 0; k < 4; k++)
            {
                int j = payload.JointIndices![v * 4 + k];
                if (payload.JointWeights![v * 4 + k] == 0 || j < 0 || j >= joints.Length) continue;
                if (!have.Contains(joints[j]) && seen.Add(j)) counts[j]++;
            }
        }
        var off = new List<OffTableBone>();
        var named = new HashSet<uint>();
        for (int j = 0; j < joints.Length; j++)
        {
            if (counts[j] == 0) continue;
            // a joint whose bone can't be identified is its own entry, under its own name
            if (joints[j] == 0)
            {
                string? own = payload.SkinJointNames is { } names && j < names.Length && names[j].Length > 0
                    ? names[j] : null;
                off.Add(new OffTableBone(0, own ?? name(0), counts[j]));
                continue;
            }
            // two joints carrying one hash are one bone
            if (!named.Add(joints[j]))
            {
                int at = off.FindIndex(b => b.Hash == joints[j]);
                off[at] = off[at] with { Vertices = off[at].Vertices + counts[j] };
                continue;
            }
            off.Add(new OffTableBone(joints[j], name(joints[j]), counts[j]));
        }
        return off;
    }

    /// <summary>How a refusal or a build note names a bone: by the donor file's name for the joint where it
    /// carries one (<see cref="ShownJointNames"/>), else as the subject's skeleton names it, else by its
    /// hash.</summary>
    public static Func<uint, string> BoneNamer(MeshApply.Payload payload, BoneAncestry? ancestry)
    {
        var jointNames = new Dictionary<uint, string>();
        for (int j = 0; j < (payload.SkinJointHashes?.Length ?? 0); j++)
            if (payload.SkinJointNames is { } jn && j < jn.Length && jn[j].Length > 0)
                jointNames.TryAdd(payload.SkinJointHashes![j], jn[j]);
        var shown = ShownJointNames(jointNames);
        return h => shown.GetValueOrDefault(h) ?? ancestry?.Name(h) ?? h.ToString("x8");
    }

    /// <summary>Each joint's name as a sentence shows it. The Blender export names a joint
    /// <c>&lt;bone&gt;_&lt;hash&gt;</c>, and the sentence drops that hash where the bone's name alone still
    /// tells it from every other joint of the file. Two joints that would share a name both keep the
    /// file's own, and so does a bone the export could not name, whose name is its hash.</summary>
    internal static Dictionary<uint, string> ShownJointNames(IReadOnlyDictionary<uint, string> byHash)
    {
        var bare = byHash.ToDictionary(pair => pair.Key, pair =>
        {
            string suffix = $"_{pair.Key:x8}";
            return pair.Value.Length > suffix.Length
                && pair.Value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(pair.Value, "bone" + suffix, StringComparison.OrdinalIgnoreCase)
                    ? pair.Value[..^suffix.Length] : pair.Value;
        });
        var shared = bare.Values.GroupBy(name => name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        return bare.ToDictionary(pair => pair.Key,
            pair => shared.Contains(pair.Value) ? byHash[pair.Key] : pair.Value);
    }

    /// <summary>The bones of <see cref="OffTable"/> as one list for a sentence, each with the number of
    /// vertices weighted to it.</summary>
    public static string OffTableList(IReadOnlyList<OffTableBone> off) =>
        Catalog.List(off.Select(b => Catalog.Plural(b.Vertices,
            CoreStrings.BuildSkinnedOffTableBone_One(b.Name, b.Vertices),
            CoreStrings.BuildSkinnedOffTableBone_Other(b.Name, b.Vertices))).ToList());

    /// <summary>Refuse a donor that weights any bone outside <paramref name="table"/>, the replaced part's
    /// own full-detail bone table, naming the part as the Edit page shows it (<paramref name="part"/>),
    /// each such bone and how many vertices it moves. A Replace weights only its own part's bones in every
    /// build mode, so both routes that skin a donor ask this before they compile one.</summary>
    public static void RefuseOffTable(MeshApply.Payload payload, IReadOnlyList<uint> table,
        Func<uint, string> boneName, string part)
    {
        var off = OffTable(payload, table, boneName);
        if (off.Count > 0)
            throw new AuthoredRefusalException(CoreStrings.BuildSkinnedOffTable(part, OffTableList(off)));
    }

    /// <summary>A bone's weight moved onto its nearest ancestor at one detail level, and how many donor
    /// vertices carried weight on it.</summary>
    public readonly record struct Fold(uint From, uint To, int Vertices);

    /// <summary>A bone one detail level lacks, whose weight some donor vertices gave to the bones the
    /// level's own mesh weights its nearest vertex to, and how many vertices did.</summary>
    public readonly record struct Borrow(uint From, int Vertices);

    /// <summary>How near, in metres, the level's own nearest vertex has to be for a donor vertex to take its
    /// weights for a bone the level lacks but has an ancestor of: two centimetres. Farther than that the
    /// level's mesh has nothing at the vertex, and the ancestor is the better guide. Meshes state their
    /// vertices in metres.</summary>
    public const float NearOwnVertex = 0.02f;

    /// <summary>The donor's skin at one detail level: the stream in that level's layout, its stride, the
    /// folds and the borrows it took, how many vertices kept only their strongest weights, and per vertex
    /// the <paramref name="Width"/> table slots and weights the stream encodes.</summary>
    public sealed record TierSkin(byte[] Stream, int Stride, IReadOnlyList<Fold> Folds,
        IReadOnlyList<Borrow> Borrows, int Reduced, int Width, float[] Indices, float[] Weights);

    /// <summary>A donor skin as the compiled streams store it: per vertex <paramref name="Width"/> table
    /// indices and weights (each weight 1 where the layout stores none), and its position, three floats, in
    /// the full-detail mesh's bind space.</summary>
    public sealed record DonorSkin(int Vertices, int Width, float[] Indices, float[] Weights, float[] Positions);

    /// <summary>Read the compiled donor's skin stream and the positions of its stream 0, each sliced in
    /// <paramref name="channels"/>.</summary>
    public static DonorSkin ReadSkin(byte[] stream0, byte[] skinStream, int vertices,
        IReadOnlyList<UnityMesh.ChannelDef> channels)
    {
        var only = SkinOnly(channels);
        var mesh = UnityMesh.DecodeRaw("skin", vertices, only, skinStream, 0, Array.Empty<byte>(),
            Array.Empty<UnityMesh.SubMeshDef>());
        int width = only[IndexChannel].Dimension;
        var indices = mesh.Channels.GetValueOrDefault("BlendIndices") ?? new float[vertices * width];
        var weights = mesh.Channels.GetValueOrDefault("BlendWeight");
        if (weights is null)
        {
            weights = new float[vertices * width];
            for (int v = 0; v < vertices; v++) weights[v * width] = 1f;
        }
        var (placed, _, _) = DecodeStream0(stream0, vertices, channels);
        return new DonorSkin(vertices, width, indices, weights, Positions3(placed));
    }

    /// <summary>Stream 0 alone decoded, with the channel table that slices it and its stride. Refused when
    /// the bytes are not <paramref name="vertices"/> rows of that stride or store no positions.</summary>
    static (UnityMesh Mesh, List<UnityMesh.ChannelDef> Only, int Stride) DecodeStream0(byte[] stream0, int vertices,
        IReadOnlyList<UnityMesh.ChannelDef> channels)
    {
        var only = channels.Select(c => c.Stream == 0 ? c : c with { Dimension = 0 }).ToList();
        int stride = UnityMesh.StreamInfo(only, vertices).strides.GetValueOrDefault(0);
        if (stride <= 0 || stream0.Length != vertices * stride)
            throw new InvalidDataException(
                $"stream 0 holds {stream0.Length} bytes, not {vertices} vertices at {stride}");
        var mesh = UnityMesh.DecodeRaw("stream0", vertices, only, stream0, 0, Array.Empty<byte>(),
            Array.Empty<UnityMesh.SubMeshDef>());
        if (!mesh.Channels.TryGetValue("Vertex", out _) || mesh.Dims["Vertex"] < 3)
            throw new InvalidDataException("the compiled stream 0 stores no positions");
        return (mesh, only, stride);
    }

    /// <summary>A decoded mesh's positions as three floats a vertex.</summary>
    static float[] Positions3(UnityMesh mesh)
    {
        if (!mesh.Channels.TryGetValue("Vertex", out var pos) || mesh.Dims["Vertex"] < 3)
            throw new InvalidDataException($"'{mesh.Name}' stores no positions");
        int pd = mesh.Dims["Vertex"];
        if (pd == 3) return pos;
        var three = new float[mesh.VertexCount * 3];
        for (int v = 0; v < mesh.VertexCount; v++) Array.Copy(pos, v * pd, three, v * 3, 3);
        return three;
    }

    /// <summary>One detail level's own mesh as the game skins it: per vertex its position, three floats,
    /// stated in the full-detail mesh's bind space, and the <paramref name="Width"/> table slots and weights
    /// it reads (each weight 1 on the first slot where the layout stores none).</summary>
    public sealed record OwnSkin(int Vertices, int Width, float[] Indices, float[] Weights, float[] Positions);

    /// <summary>Read <paramref name="tier"/>'s own skin off its mesh.</summary>
    public static OwnSkin ReadOwnSkin(AssetTypeValueField field, TierFacts lod0, TierFacts tier)
    {
        var mesh = UnityMesh.Decode(field, tier.Mesh);
        if (!mesh.Channels.TryGetValue("BlendIndices", out var indices))
            throw new InvalidDataException($"'{tier.Mesh}' stores no bone indices");
        int width = mesh.Dims["BlendIndices"];
        var weights = mesh.Channels.GetValueOrDefault("BlendWeight");
        if (weights is null)
        {
            weights = new float[mesh.VertexCount * width];
            for (int v = 0; v < mesh.VertexCount; v++) weights[v * width] = 1f;
        }
        return OwnSkinOf(Positions3(mesh), width, indices, weights, lod0, tier);
    }

    /// <summary>A level's own skin from its mesh's own positions, which the mesh states in the space the
    /// level binds them in. With <c>back</c> per bone (<see cref="TierToFullDetail"/>) and the vertex's own
    /// weights <c>w_k</c> on bones <c>b_k</c>, the blend <c>M = Σ w_k·back_{b_k} / Σ w_k</c> is what skinning
    /// through the level adds in the bind pose, so the level's position <c>p</c> is the full-detail position
    /// <c>p·M</c>: the reverse of <see cref="Restate"/>. A vertex none of whose bones the level binds
    /// differently keeps its position.</summary>
    public static OwnSkin OwnSkinOf(float[] positions, int width, float[] indices, float[] weights,
        TierFacts lod0, TierFacts tier)
    {
        int n = positions.Length / 3;
        var back = TierToFullDetail(lod0, tier);
        if (back.All(b => b is null)) return new OwnSkin(n, width, indices, weights, positions);
        var stated = (float[])positions.Clone();
        for (int v = 0; v < n; v++)
        {
            var m = new Matrix4x4();
            float total = 0;
            bool differs = false;
            for (int k = 0; k < width; k++)
            {
                float w = weights[v * width + k];
                if (w <= 0) continue;
                int slot = (int)indices[v * width + k];
                if (slot < 0 || slot >= back.Length)
                    throw new InvalidDataException($"'{tier.Mesh}' names bone {slot} of {back.Length}");
                differs |= back[slot] is not null;
                m += (back[slot] ?? Matrix4x4.Identity) * w;
                total += w;
            }
            if (!differs || total <= 0) continue;
            m *= 1f / total;
            var q = Vector3.Transform(new Vector3(stated[v * 3], stated[v * 3 + 1], stated[v * 3 + 2]), m);
            stated[v * 3] = q.X; stated[v * 3 + 1] = q.Y; stated[v * 3 + 2] = q.Z;
        }
        return new OwnSkin(n, width, indices, weights, stated);
    }

    /// <summary>The donor's skin re-indexed onto <paramref name="tier"/>'s bone table by bone hash and
    /// encoded in its skin layout. For a bone the tier lacks, a vertex gives the bone's weight to the bones
    /// <paramref name="own"/> weights its nearest vertex to, in that vertex's own proportions, where that
    /// vertex is within <see cref="NearOwnVertex"/>; of several own vertices equally near, the first. A
    /// vertex farther from every own vertex folds the weight onto the bone's nearest ancestor the tier has,
    /// and takes the nearest own vertex's bones all the same where the tier has no ancestor of the bone or
    /// nothing says what its ancestors are. Weights landing on one bone are summed, and a vertex left with
    /// more bones than the tier reads keeps its strongest, renormalised.
    ///
    /// <para><paramref name="own"/> is read only when the donor weights a bone the tier lacks. A bone whose
    /// bind the tier states differently from <paramref name="lod0"/> is <see cref="Restate"/>'s to
    /// answer.</para></summary>
    public static TierSkin Retarget(DonorSkin donor, TierFacts lod0, TierFacts tier, Func<OwnSkin> own,
        BoneAncestry? ancestry)
    {
        var tierSlot = new Dictionary<uint, int>();
        for (int i = 0; i < tier.Bones.Count; i++) tierSlot[tier.Bones[i]] = i;
        // per full-detail table index: the tier slot of the bone itself, else of its nearest ancestor at
        // the tier (Lacked), else none (-1), resolved on first use
        var landing = new (int Slot, bool Lacked)?[lod0.Bones.Count];
        var folds = new Dictionary<(uint From, uint To), int>();
        var borrows = new Dictionary<uint, int>();
        (int Slot, bool Lacked) Land(int lod0Index)
        {
            if (landing[lod0Index] is { } known) return known;
            uint h = lod0.Bones[lod0Index];
            (int, bool) at = tierSlot.TryGetValue(h, out int direct) ? (direct, false)
                : ancestry?.NearestIn(h, tier.Bones) is uint to ? (tierSlot[to], true)
                : (-1, true);
            landing[lod0Index] = at;
            return at;
        }

        OwnSkin? level = null;
        (int Vertex, bool Near) Nearest(int v)
        {
            level ??= own();
            if (level.Vertices == 0)
                throw new InvalidDataException($"'{tier.Mesh}' has no vertices to take weights from");
            float x = donor.Positions[v * 3], y = donor.Positions[v * 3 + 1], z = donor.Positions[v * 3 + 2];
            int best = 0;
            float bestSq = float.MaxValue;
            for (int t = 0; t < level.Vertices; t++)
            {
                float dx = level.Positions[t * 3] - x, dy = level.Positions[t * 3 + 1] - y,
                    dz = level.Positions[t * 3 + 2] - z;
                float sq = dx * dx + dy * dy + dz * dz;
                if (sq < bestSq) { bestSq = sq; best = t; }
            }
            return (best, bestSq <= NearOwnVertex * NearOwnVertex);
        }

        int width = tier.Width;
        if (width is not (1 or 2 or 4))
            throw new InvalidOperationException($"'{tier.Mesh}' reads {width} bones per vertex");
        int n = donor.Vertices;
        var outIdx = new float[n * width];
        var outW = new float[n * width];
        int reduced = 0;
        var sums = new List<(int Slot, float Weight)>(4);
        var foldedHere = new HashSet<(uint, uint)>();
        var borrowedHere = new HashSet<uint>();
        void Add(int slot, float w)
        {
            int at = sums.FindIndex(s => s.Slot == slot);
            if (at >= 0) sums[at] = (slot, sums[at].Weight + w);
            else sums.Add((slot, w));
        }
        for (int v = 0; v < n; v++)
        {
            sums.Clear();
            foldedHere.Clear();
            borrowedHere.Clear();
            float loose = 0;
            (int Vertex, bool Near)? near = null;
            for (int k = 0; k < donor.Width; k++)
            {
                float w = donor.Weights[v * donor.Width + k];
                if (w <= 0) continue;
                int li = (int)donor.Indices[v * donor.Width + k];
                if (li < 0 || li >= lod0.Bones.Count)
                    throw new InvalidDataException($"the compiled skin names bone {li} of {lod0.Bones.Count}");
                var (slot, lacked) = Land(li);
                uint from = lod0.Bones[li];
                if (!lacked)
                {
                    Add(slot, w);
                    continue;
                }
                near ??= Nearest(v);
                if (slot < 0 || near.Value.Near)
                {
                    loose += w;
                    borrowedHere.Add(from);
                    continue;
                }
                foldedHere.Add((from, tier.Bones[slot]));
                Add(slot, w);
            }
            foreach (var f in foldedHere) folds[f] = folds.GetValueOrDefault(f) + 1;
            if (loose > 0)
            {
                foreach (uint from in borrowedHere) borrows[from] = borrows.GetValueOrDefault(from) + 1;
                int at = near!.Value.Vertex;
                float total = 0;
                for (int k = 0; k < level!.Width; k++) total += MathF.Max(0, level.Weights[at * level.Width + k]);
                if (total <= 0)
                    throw new InvalidDataException($"'{tier.Mesh}' has a vertex weighted to no bone");
                for (int k = 0; k < level.Width; k++)
                {
                    float ow = level.Weights[at * level.Width + k];
                    if (ow <= 0) continue;
                    int slot = (int)level.Indices[at * level.Width + k];
                    if (slot < 0 || slot >= tier.Bones.Count)
                        throw new InvalidDataException($"'{tier.Mesh}' names bone {slot} of {tier.Bones.Count}");
                    Add(slot, loose * ow / total);
                }
            }
            // strongest first; a tie keeps the donor's own order
            var ranked = sums.Select((s, i) => (s.Slot, s.Weight, i))
                .OrderByDescending(s => s.Weight).ThenBy(s => s.i).ToList();
            float kept = 1f;
            if (ranked.Count > width)
            {
                reduced++;
                kept = ranked.Take(width).Sum(s => s.Weight);
            }
            for (int k = 0; k < width && k < ranked.Count; k++)
            {
                outIdx[v * width + k] = ranked[k].Slot;
                outW[v * width + k] = ranked.Count > width && kept > 0 ? ranked[k].Weight / kept : ranked[k].Weight;
            }
        }

        var arrays = new Dictionary<string, float[]> { ["BlendIndices"] = outIdx };
        if (tier.HasWeights) arrays["BlendWeight"] = outW;
        var only = SkinOnly(tier.Channels);
        var bytes = UnityMesh.Encode(only, n, arrays);
        int stride = UnityMesh.StreamInfo(only, n).strides.GetValueOrDefault(SkinLayout.SkinStream);
        return new TierSkin(bytes, stride,
            folds.Select(kv => new Fold(kv.Key.From, kv.Key.To, kv.Value))
                .OrderBy(f => f.From).ThenBy(f => f.To).ToList(),
            borrows.Select(kv => new Borrow(kv.Key, kv.Value)).OrderBy(b => b.From).ToList(),
            reduced, width, outIdx, outW);
    }

    /// <summary>The donor's stream 0 restated for one detail level, in the layout it was compiled in, how
    /// many vertices moved (all of them, and those whose bones moved by different amounts), and the
    /// farthest any vertex moved, in the mesh's own units: metres, as Blender shows the part.</summary>
    public sealed record Restatement(byte[] Stream0, int Moved, int Blended, float LargestMove)
    {
        /// <summary>Whether some vertex moved far enough that the build says so
        /// (<see cref="NoticeableMove"/>). A smaller restatement is still made, and said only in the build
        /// log.</summary>
        public bool Noticeable => LargestMove >= NoticeableMove;
    }

    /// <summary>How far, in metres, a restated vertex has to move for the build to say so: one millimetre.
    /// Meshes state their vertices in metres.</summary>
    public const float NoticeableMove = 0.001f;

    /// <summary>Per bone of <paramref name="tier"/>'s table, the transform carrying a vertex from the
    /// full-detail mesh's bind space to the space the tier binds it in: <c>Bt · inverse(B0)</c> (row-vector),
    /// or null where the two binds are the same (<see cref="BindReference.SameBind"/>).</summary>
    public static Matrix4x4?[] TierToFullDetail(TierFacts lod0, TierFacts tier)
    {
        var lod0Slot = new Dictionary<uint, int>();
        for (int i = 0; i < lod0.Bones.Count; i++) lod0Slot.TryAdd(lod0.Bones[i], i);
        var back = new Matrix4x4?[tier.Bones.Count];
        for (int s = 0; s < tier.Bones.Count; s++)
        {
            // A fold target the full-detail table lacks has no full-detail bindpose, so nothing is compared
            // or restated for it: the donor's vertices are skinned through it as the tier states it.
            if (!lod0Slot.TryGetValue(tier.Bones[s], out int li)) continue;
            var b0 = lod0.BindPoses[li];
            var bt = tier.BindPoses[s];
            if (BindReference.SameBind(b0, bt)) continue;
            if (!Matrix4x4.Invert(b0, out var inv0))
                throw new InvalidDataException($"'{lod0.Mesh}' states a bindpose it can't invert");
            back[s] = bt * inv0;
        }
        return back;
    }

    /// <summary>The donor's vertices restated for <paramref name="tier"/>, or null when nothing there needs
    /// it. The donor is compiled in the full-detail mesh's bind space, and the game skins a level's vertices
    /// through that level's own bindposes, so a vertex weighted to a bone the level binds differently would
    /// land elsewhere. With <c>back</c> per bone (<see cref="TierToFullDetail"/>) and the vertex's weights at
    /// this level <c>w_k</c> on bones <c>b_k</c> (<paramref name="skin"/>), the blend
    /// <c>M = Σ w_k·back_{b_k} / Σ w_k</c> is what skinning through the level adds in the bind pose, and the
    /// position <c>p·inverse(M)</c> undoes it: exact in the bind pose, and in every pose where the vertex's
    /// bones share one <c>back</c>. Normals and tangents turn by the rotation of <c>inverse(M)</c>, its scale
    /// removed, and are renormalised; a tangent's sign is kept. A vertex none of whose bones moved keeps its
    /// bytes.
    ///
    /// <para><paramref name="stream0"/> is stream 0 alone, <paramref name="vertices"/> rows sliced in
    /// <paramref name="channels"/>. Refused, naming <paramref name="part"/>, the tier mesh and the vertex's
    /// bones, when <c>M</c> cannot be inverted.</para></summary>
    public static Restatement? Restate(byte[] stream0, int vertices, IReadOnlyList<UnityMesh.ChannelDef> channels,
        TierFacts lod0, TierFacts tier, TierSkin skin, string part, Func<uint, string> boneName,
        string? level = null)
    {
        var back = TierToFullDetail(lod0, tier);
        if (back.All(b => b is null)) return null;
        var (mesh, only, stride) = DecodeStream0(stream0, vertices, channels);
        var pos = mesh.Channels["Vertex"];
        int pd = mesh.Dims["Vertex"];
        var nrm = mesh.Channels.GetValueOrDefault("Normal");
        int nd = nrm is null ? 0 : mesh.Dims["Normal"];
        var tan = mesh.Channels.GetValueOrDefault("Tangent");
        int td = tan is null ? 0 : mesh.Dims["Tangent"];

        var moved = new List<int>();
        int blended = 0;
        float largest = 0;
        var bones = new List<(int Slot, float Weight)>(skin.Width);
        for (int v = 0; v < vertices; v++)
        {
            bones.Clear();
            for (int k = 0; k < skin.Width; k++)
            {
                // a layout storing indices alone weights its first influence 1, as the game reads it
                float w = tier.HasWeights ? skin.Weights[v * skin.Width + k] : k == 0 ? 1f : 0f;
                if (w > 0) bones.Add(((int)skin.Indices[v * skin.Width + k], w));
            }
            if (!bones.Any(b => back[b.Slot] is not null)) continue;

            var m = new Matrix4x4();
            float total = 0;
            foreach (var (slot, w) in bones)
            {
                m += (back[slot] ?? Matrix4x4.Identity) * w;
                total += w;
            }
            m *= 1f / total;
            var first = back[bones[0].Slot] ?? Matrix4x4.Identity;
            if (bones.Any(b => !BindReference.SameBind(back[b.Slot] ?? Matrix4x4.Identity, first))) blended++;
            if (Singular(m) || !Matrix4x4.Invert(m, out var inv))
                throw new AuthoredRefusalException(CoreStrings.BuildSkinnedRestateUnsolvable(part, level ?? tier.Mesh,
                    Catalog.List(bones.Select(b => CoreStrings.BuildSkinnedBoneNamed(boneName(tier.Bones[b.Slot])))
                        .Distinct().ToList())));
            var was = new Vector3(pos[v * pd], pos[v * pd + 1], pos[v * pd + 2]);
            var p = Vector3.Transform(was, inv);
            largest = MathF.Max(largest, Vector3.Distance(was, p));
            pos[v * pd] = p.X; pos[v * pd + 1] = p.Y; pos[v * pd + 2] = p.Z;
            if (nrm is not null || tan is not null)
            {
                var turn = RotationOf(inv);
                if (nrm is not null && nd >= 3) Turn(nrm, v * nd, turn);
                if (tan is not null && td >= 3) Turn(tan, v * td, turn);
            }
            moved.Add(v);
        }
        if (moved.Count == 0) return null;

        // only the moved vertices take re-encoded bytes; every other row is the donor's own
        var encoded = UnityMesh.Encode(only, vertices, mesh.Channels);
        var restated = (byte[])stream0.Clone();
        foreach (int v in moved) Buffer.BlockCopy(encoded, v * stride, restated, v * stride, stride);
        return new Restatement(restated, moved.Count, blended, largest);
    }

    /// <summary>True when the linear part of <paramref name="m"/> is too close to singular to invert
    /// meaningfully: its determinant is negligible against the product of its rows' lengths, which does not
    /// depend on the overall scale.</summary>
    static bool Singular(Matrix4x4 m)
    {
        var r0 = new Vector3(m.M11, m.M12, m.M13);
        var r1 = new Vector3(m.M21, m.M22, m.M23);
        var r2 = new Vector3(m.M31, m.M32, m.M33);
        double scale = (double)r0.Length() * r1.Length() * r2.Length();
        double det = Vector3.Dot(r0, Vector3.Cross(r1, r2));
        return scale == 0 || Math.Abs(det) < 1e-6 * scale;
    }

    /// <summary>The orthogonal factor of the linear part of <paramref name="m"/> (its polar decomposition):
    /// the rotation left once scale and shear are removed. Scaled Newton iteration.</summary>
    static Matrix4x4 RotationOf(Matrix4x4 m)
    {
        var r = new Matrix4x4(m.M11, m.M12, m.M13, 0, m.M21, m.M22, m.M23, 0, m.M31, m.M32, m.M33, 0, 0, 0, 0, 1);
        for (int i = 0; i < 64; i++)
        {
            if (!Matrix4x4.Invert(r, out var inv)) break;
            var invT = Matrix4x4.Transpose(inv);
            float gamma = MathF.Sqrt(Frobenius(invT) / Frobenius(r));
            var next = (r * gamma + invT * (1f / gamma)) * 0.5f;
            next.M44 = 1;
            float change = Frobenius(next - r);
            r = next;
            if (change < 1e-7f) break;
        }
        return r;
    }

    static float Frobenius(Matrix4x4 m) => MathF.Sqrt(
        m.M11 * m.M11 + m.M12 * m.M12 + m.M13 * m.M13 + m.M21 * m.M21 + m.M22 * m.M22 + m.M23 * m.M23
        + m.M31 * m.M31 + m.M32 * m.M32 + m.M33 * m.M33);

    /// <summary>Turn the direction stored at <paramref name="at"/> by <paramref name="rotation"/> and
    /// renormalise it; components past the third (a tangent's sign, a pad) are kept.</summary>
    static void Turn(float[] values, int at, Matrix4x4 rotation)
    {
        var d = new Vector3(values[at], values[at + 1], values[at + 2]);
        if (d == Vector3.Zero) return;
        d = Vector3.Normalize(Vector3.TransformNormal(d, rotation));
        values[at] = d.X; values[at + 1] = d.Y; values[at + 2] = d.Z;
    }

    /// <summary>The channel table with every channel but the two skin ones emptied, so the codec reads and
    /// writes the skin stream alone, starting at byte 0.</summary>
    static List<UnityMesh.ChannelDef> SkinOnly(IReadOnlyList<UnityMesh.ChannelDef> channels) =>
        channels.Select((c, i) => i is WeightChannel or IndexChannel ? c : c with { Dimension = 0 }).ToList();
}
