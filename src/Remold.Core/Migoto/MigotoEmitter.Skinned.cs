using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Remold.Core.Mesh;
using Remold.Core.Project;

namespace Remold.Core.Migoto;

/// <summary>One detail level of a <see cref="SkinnedReplace"/>: the mesh it is, the key its draws are
/// matched on, the content hashes of the two streams its skinning pass binds (stream 0 in slot 0, the
/// pass's own key; stream 2 in slot 2, which tells this mesh's pass apart from another mesh sharing its
/// stream 0), the stride of stream 0, which the pass also writes out in, the donor's skin data
/// re-indexed for this level's bone table (<see cref="SkinnedCompile.Retarget"/>) with its stride, and,
/// where this level binds bones apart from the full-detail mesh, the donor's stream 0 restated for it
/// (<see cref="SkinnedCompile.Restate"/>) in the layout the donor was compiled in. Null shares the donor's
/// own stream 0.
///
/// <para>A level whose mesh carries blend shapes (a face) also names <paramref name="ShapedHash"/> and
/// <paramref name="Stream1Hash"/>. While one of its blend shapes is active the game binds, in slot 0 of the
/// pass, a buffer it rebuilds from the shapes each frame, whose key covers its size alone (any buffer of
/// that size shares it), so the pass also runs under that key and tells this mesh's pass apart by its own
/// stream 1 in slot 1, the content hash in <paramref name="Stream1Hash"/>. Both null on any other
/// level.</para></summary>
public sealed record SkinnedTier(string Mesh, string DrawHash, string PassHash, string SkinHash,
    int Stream0Stride, string SkinFile, int SkinStride, string? Stream0File = null,
    string? ShapedHash = null, string? Stream1Hash = null, string? CpuPosedHash = null);

/// <summary>
/// One replacement the game skins: at each pass that skins the replaced part, the donor is drawn a second
/// time with the game's own bone matrices still bound, into an element of a pool of the mod's own buffers
/// keyed by the game's output buffer, so each copy of the part on screen has its own. The part's draws then
/// read that element in place of the game's output. Everything at the draws — gates, latches, twin guards,
/// routing per submesh, material maps, texture binds and material patches — is the rigid replacement's
/// (<see cref="RigidReplace"/>).
/// </summary>
public sealed record SkinnedReplace
{
    /// <summary>Names this replacement's shipped resources; unique across the whole build.</summary>
    public required string Suffix { get; init; }

    /// <summary>The emission name of the part this replaces, as the mod.ini header names it.</summary>
    public string? Part { get; init; }

    /// <summary>The compiled donor dir: <c>stream*.buf</c> + <c>ib.buf</c> + <c>meta.json</c>, in the
    /// part's full-detail layout and bone table (<see cref="SwapCompile.CompilePart"/>).</summary>
    public required string DonorDir { get; init; }

    /// <summary>The part's detail levels, the full-detail mesh first. Each gets its own pass, pool and
    /// draws.</summary>
    public required IReadOnlyList<SkinnedTier> Tiers { get; init; }

    /// <summary>Per lower detail level's draw hash, that mesh's name and channel table: the donor's streams
    /// 0 and 1 are re-encoded for a level storing them differently from the full-detail mesh.</summary>
    public IReadOnlyDictionary<string, RigidTierLayout>? TierLayouts { get; init; }

    /// <inheritdoc cref="RigidReplace.SubTextures"/>
    public IReadOnlyDictionary<int, SubmeshMaps>? SubTextures { get; init; }

    /// <inheritdoc cref="RigidReplace.StockMaps"/>
    public IReadOnlyList<StockMapTag>? StockMaps { get; init; }

    /// <inheritdoc cref="RigidReplace.StockProperties"/>
    public IReadOnlyList<StockPropertyTag>? StockProperties { get; init; }

    /// <inheritdoc cref="RigidReplace.ToggleKey"/>
    public KeyRef? ToggleKey { get; init; }

    /// <inheritdoc cref="RigidReplace.HiddenBy"/>
    public string? HiddenBy { get; init; }

    /// <inheritdoc cref="RigidReplace.ShownBy"/>
    public string? ShownBy { get; init; }

    /// <inheritdoc cref="RigidReplace.SuppressWhen"/>
    public IReadOnlyList<KeyRef>? SuppressWhen { get; init; }

    /// <inheritdoc cref="RigidReplace.HideWhenOff"/>
    public bool HideWhenOff { get; init; }

    /// <inheritdoc cref="RigidReplace.Latch"/>
    public string? Latch { get; init; }

    /// <inheritdoc cref="RigidReplace.ShapesByHash"/>
    public IReadOnlyDictionary<string, DrawShapeSet>? ShapesByHash { get; init; }

    /// <inheritdoc cref="RigidReplace.MapsByHash"/>
    public IReadOnlyDictionary<string, TierMaterialMap>? MapsByHash { get; init; }

    /// <summary>Every draw hash this replacement owns a section for, the full-detail mesh's first.</summary>
    public IEnumerable<string> Hashes => Tiers.Select(t => t.DrawHash);
}

public sealed partial class MigotoEmitter
{
    /// <summary>What a skinned replacement adds to its rigid-shaped draw side: per detail level the pass
    /// it draws at and the buffers that pass binds, and the donor's vertex count, which every pool element
    /// holds.</summary>
    sealed record SkinnedEmission(IReadOnlyList<SkinnedPassEmission> Passes, int Vertices,
        IReadOnlyList<StreamVariant> Vb0Variants);

    /// <summary>One detail level's pass: its stream-0 and stream-2 keys, the stride the pool's elements
    /// take, the shipped skin data with its stride, and which copy of the donor's stream 0 (0 = primary)
    /// the pass binds, or the level's own restated stream 0 and its stride where it has one. A level with
    /// blend shapes also carries the size-only key its pass binds while a shape is active and the stream-1
    /// key that tells its pass apart there (<see cref="SkinnedTier"/>). <c>CpuPosedHash</c> is the slot-0
    /// key the level's draws bind while the game's GPU skinning is off.</summary>
    sealed record SkinnedPassEmission(string PassHash, string SkinHash, int PoolStride, string SkinFile,
        int SkinStride, int Vb0Variant, string? OwnVb0File = null, int OwnVb0Stride = 0,
        string? ShapedHash = null, string? Stream1Hash = null, string? CpuPosedHash = null);

    /// <summary>The buffer hashes a skinned pass reads by a tag: each level's stream 2, and a level with
    /// blend shapes its stream 1.</summary>
    static IEnumerable<string> SkinTaggedHashes(SkinnedPassEmission pass) =>
        pass.Stream1Hash is { } stream1 ? new[] { pass.SkinHash, stream1 } : new[] { pass.SkinHash };

    /// <summary>The resource holding a detail level's own restated stream 0.</summary>
    static string SkinOwnVb0(string sfx, int tier) => $"Resource_SkinVB0_{sfx}_t{tier}";

    /// <summary>A name suffix per detail level: none for the full-detail mesh, <c>_i</c> past it.</summary>
    static string SkinTail(int tier) => tier == 0 ? "" : $"_{tier}";

    /// <summary>The pool holding one detail level's buffers, one element per copy of the part.</summary>
    static string SkinPool(string sfx, int tier) => $"PoolSkin_{sfx}{SkinTail(tier)}";

    /// <summary>The variable holding the copy's key: the identity of the game's output buffer, read at
    /// the pass from slot <c>so0</c> and at the draws from slot <c>vb0</c>.</summary>
    static string SkinCopyVar(string sfx) => $"zz_copy_{sfx}";

    /// <summary>Which detail level the next draw list of the replacement binds the pool of.</summary>
    static string SkinTierVar(string sfx) => $"zz_skt_{sfx}";

    /// <summary>The draw-side condition that the pass marked this copy's element of the level's pool.</summary>
    static GateVarState SkinMarked(string sfx, int tier) => new($"{SkinPool(sfx, tier)}[${SkinCopyVar(sfx)}]", 1);

    /// <summary>The variables a skinned replacement reads, declared once and never reset: each is written
    /// before it is read.</summary>
    static IEnumerable<string> SkinnedVars(RigidEmission r)
    {
        if (r.Skinned is not { } sk) yield break;
        yield return SkinCopyVar(r.Sfx);
        if (sk.Passes.Count > 1) yield return SkinTierVar(r.Sfx);
    }

    /// <summary>The <c>filter_index</c> a skinning pass tests slot 2 (or, under a face's size-only key,
    /// slot 1) for, and whether the skinned replacement writes the tag section on that hash itself
    /// (<see cref="Own"/>) or another change's section already carries it.</summary>
    sealed record SkinSlotTag(int Value, bool Own);

    /// <summary>The tag every skinned pass reads its level's stream 2 by, and a level with blend shapes its
    /// stream 1, per buffer hash. A slot operand
    /// answers with the <c>filter_index</c> of the highest-priority section on the bound hash, so a hash
    /// carries one tag value across the whole ini: a hash another change already tags keeps that section,
    /// and the pass tests the value it carries, following the same order the slot-tag, retexture, ramp and
    /// probe tag sections are written in. Any other hash is tagged by the skinned replacement with the
    /// value derived from the hash, which is also the value a draw selector constraining that slot tests
    /// for, so the selector's lowering finds the tag already there.</summary>
    static Dictionary<string, SkinSlotTag> SkinSlotTags(IEnumerable<RigidEmission> rigids,
        IReadOnlyDictionary<string, StockMapKind> slotTagKinds, IEnumerable<StockPropertyTag> propertyTags,
        IEnumerable<RetexEntry> retextures, IEnumerable<ScopedRetexEntry> scoped,
        IEnumerable<string> mintedProbeTags, IEnumerable<StockRampBind> ramps)
    {
        var scopedHashes = scoped.Select(e => e.StockHash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rampHashes = ramps.Select(b => b.RampHash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var derived = propertyTags.Select(t => t.Hash).Concat(mintedProbeTags)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retextured = retextures.Select(e => e.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tags = new Dictionary<string, SkinSlotTag>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rigids)
            foreach (var h in (r.Skinned?.Passes ?? (IReadOnlyList<SkinnedPassEmission>)Array.Empty<SkinnedPassEmission>())
                         .SelectMany(SkinTaggedHashes))
            {
                if (tags.ContainsKey(h)) continue;
                tags[h] = scopedHashes.Contains(h) ? new(RetexTag(h), false)
                    : slotTagKinds.TryGetValue(h, out var kind) ? new(KindFilter(kind), false)
                    : rampHashes.Contains(h) ? new(FilterRamp, false)
                    : derived.Contains(h) ? new(RetexTag(h), false)
                    // a retexture's own section on the hash carries no tag, and a second section on one
                    // hash would leave one of the two to the ini parse
                    : retextured.Contains(h) ? throw new InvalidOperationException(
                        $"'{r.Sfx}' reads buffer {h} at its skinning pass, which a retexture also overrides "
                        + "untagged, so the pass could not tell its stream apart")
                    : new(RetexTag(h), true);
            }
        return tags;
    }

    /// <summary>Ship a skinned replacement's donor streams and read what its sections need. The donor's
    /// streams are in the full-detail layout; a lower detail level storing stream 0 or 1 differently gets
    /// a re-encoded copy, as a rigid replacement's tiers do, and one binding bones apart from the
    /// full-detail mesh its own restated stream 0. Draws start at vertex 0.</summary>
    RigidEmission SkinnedEmissionOf(SkinnedReplace s, string outDir, List<string> diagnostics,
        Func<string, IEnumerable<KeyValuePair<int, SubmeshMaps>>, int, SubmeshMaps?[]> subMapsFor, out int vcount)
    {
        string sfx = s.Suffix;
        if (s.Tiers.Count == 0) throw new InvalidOperationException($"{sfx}: a skinned replacement has no tiers");
        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(s.DonorDir, "meta.json")));
        var root = meta.RootElement;
        vcount = root.GetProperty("verts").GetInt32();
        // the donor's own channel table says how its streams are sliced, and what each tier re-encodes from
        var builtFor = MetaChannels.Read(s.DonorDir)
            ?? throw new InvalidOperationException($"{sfx}: the compiled donor records no channel table");
        var streams = UnityMesh.StreamInfo(builtFor, 1).strides;
        string idxFmt = root.TryGetProperty("indexFormat", out var ifmt) ? (ifmt.GetString() ?? "") : "";
        string ibFmt = idxFmt.Contains("R32") ? "DXGI_FORMAT_R32_UINT" : "DXGI_FORMAT_R16_UINT";
        int bpi = ibFmt.Contains("R16") ? 2 : 4;

        File.Copy(Path.Combine(s.DonorDir, "stream0.buf"), Path.Combine(outDir, $"skin_vb0_{sfx}.buf"), true);
        bool hasVb1 = File.Exists(Path.Combine(s.DonorDir, "stream1.buf"));
        if (hasVb1)
            File.Copy(Path.Combine(s.DonorDir, "stream1.buf"), Path.Combine(outDir, $"skin_vb1_{sfx}.buf"), true);
        File.Copy(Path.Combine(s.DonorDir, "ib.buf"), Path.Combine(outDir, $"skin_ib_{sfx}.buf"), true);

        var draws = new List<(int Count, int Start, int Base)>();
        if (root.TryGetProperty("submeshes", out var sm) && sm.ValueKind == JsonValueKind.Array
            && sm.GetArrayLength() > 0)
            foreach (var e in sm.EnumerateArray())
                draws.Add((e.GetProperty("indexCount").GetInt32(), e.GetProperty("firstByte").GetInt32() / bpi, 0));
        else
            draws.Add((File.ReadAllBytes(Path.Combine(s.DonorDir, "ib.buf")).Length / bpi, 0, 0));
        var subMaps = subMapsFor(sfx, s.SubTextures ?? new Dictionary<int, SubmeshMaps>(), draws.Count);

        var tierLayouts = s.Tiers.Skip(1).Select(t =>
            s.TierLayouts is not null && s.TierLayouts.TryGetValue(t.DrawHash, out var tl)
                ? new TierLayout(t.DrawHash, tl.Mesh, null, tl.Channels)
                : new TierLayout(t.DrawHash, t.Mesh, null, null)).ToList();
        // a level with its own restated stream 0 binds that instead of any copy of the donor's
        var ownVb0 = s.Tiers.Where(t => t.Stream0File is not null).Select(t => t.DrawHash)
            .ToHashSet(StringComparer.Ordinal);
        var (vb0Variants, tierVb0) = StreamVariants(outDir, $"skin_vb0_{sfx}", vcount, builtFor,
            stream: 0, tierLayouts.Where(t => !ownVb0.Contains(t.Key)), diagnostics);
        var (vb1Variants, tierVb1) = hasVb1
            ? StreamVariants(outDir, $"skin_vb1_{sfx}", vcount, builtFor, stream: 1, tierLayouts, diagnostics)
            : (new List<StreamVariant>(), new Dictionary<string, int>(StringComparer.Ordinal));

        var passes = new List<SkinnedPassEmission>();
        for (int i = 0; i < s.Tiers.Count; i++)
        {
            var t = s.Tiers[i];
            string file = $"skin_data_{sfx}{SkinTail(i)}.buf";
            var bytes = File.ReadAllBytes(t.SkinFile);
            if (t.SkinStride <= 0 || bytes.Length != vcount * t.SkinStride)
                throw new InvalidOperationException($"{sfx}: the skin data for '{t.Mesh}' holds {bytes.Length} "
                    + $"bytes, not {vcount} vertices at {t.SkinStride}");
            File.WriteAllBytes(Path.Combine(outDir, file), bytes);
            var (ownFile, ownStride) = t.Stream0File is { } restated
                ? OwnStream0(s, i, restated, outDir, vcount, builtFor, streams.GetValueOrDefault(0), diagnostics)
                : ((string?)null, 0);
            if ((t.ShapedHash is null) != (t.Stream1Hash is null))
                throw new InvalidOperationException(
                    $"{sfx}: '{t.Mesh}' names its size-only pass key without the stream 1 that tells it apart");
            passes.Add(new SkinnedPassEmission(t.PassHash, t.SkinHash, t.Stream0Stride, file, t.SkinStride,
                tierVb0.GetValueOrDefault(t.DrawHash), ownFile, ownStride, t.ShapedHash, t.Stream1Hash,
                t.CpuPosedHash));
        }
        diagnostics.Add($"{sfx}: skinned by the game at {passes.Count} detail level(s), {vcount} vertices");

        return new RigidEmission(sfx, s.Hashes.ToList(), streams.GetValueOrDefault(0),
            hasVb1 ? streams.GetValueOrDefault(1) : null, ibFmt, draws, subMaps, s.ToggleKey, s.Latch,
            s.HideWhenOff, s.HiddenBy, s.ShownBy, s.SuppressWhen, s.ShapesByHash, s.MapsByHash,
            new List<StreamVariant>(), new Dictionary<string, int>(StringComparer.Ordinal), vb1Variants, tierVb1,
            s.Part ?? sfx)
        {
            Skinned = new SkinnedEmission(passes, vcount, vb0Variants),
        };
    }

    /// <summary>Ship detail level <paramref name="tier"/>'s own restated stream 0, written in that level's
    /// stream-0 layout, as <c>skin_vb0_{sfx}_t{tier}.buf</c>; returns the file and its stride.
    /// <paramref name="restated"/> is sliced in <paramref name="builtFor"/>, the donor's layout.</summary>
    static (string File, int Stride) OwnStream0(SkinnedReplace s, int tier, string restated, string outDir,
        int vcount, IReadOnlyList<UnityMesh.ChannelDef> builtFor, int builtStride, List<string> diagnostics)
    {
        var t = s.Tiers[tier];
        var bytes = File.ReadAllBytes(restated);
        if (builtStride <= 0 || bytes.Length != vcount * builtStride)
            throw new InvalidOperationException($"{s.Suffix}: the restated stream 0 for '{t.Mesh}' holds "
                + $"{bytes.Length} bytes, not {vcount} vertices at {builtStride}");
        var layout = tier > 0 && s.TierLayouts is not null && s.TierLayouts.TryGetValue(t.DrawHash, out var tl)
            ? tl.Channels
            : throw new InvalidOperationException(
                $"{s.Suffix}: no vertex layout is recorded for '{t.Mesh}', so its restated stream 0 cannot be "
                + "written in the layout its pass reads");
        if (!UnityMesh.SameStreamLayout(builtFor, layout, 0))
        {
            try { bytes = UnityMesh.TranscodeStream(bytes, vcount, builtFor, layout, 0); }
            catch (FormatException ex)
            {
                throw new AuthoredRefusalException(
                    CoreStrings.EmitterStreamTranscode(CoreStrings.EmitterLodLabel(t.Mesh), ex.Message));
            }
        }
        string file = $"skin_vb0_{s.Suffix}_t{tier}.buf";
        File.WriteAllBytes(Path.Combine(outDir, file), bytes);
        diagnostics.Add($"{t.Mesh}: binds bones apart from the lod0, so its pass draws the replacement from "
            + $"its own restated {file}");
        return (file, bytes.Length / vcount);
    }

    /// <summary>The resources a skinned replacement binds: the donor's streams as shipped, each re-encoded
    /// copy, its index buffer, and per detail level its skin data.</summary>
    static string SkinnedDeclarations(RigidEmission r, SkinnedEmission sk)
    {
        var P = new StringBuilder();
        P.Append($"[Resource_SkinVB0_{r.Sfx}]\ntype = Buffer\nstride = {r.Vb0Stride}\nfilename = skin_vb0_{r.Sfx}.buf\n");
        for (int k = 0; k < sk.Vb0Variants.Count; k++)
            P.Append($"[Resource_SkinVB0_{r.Sfx}_v{k + 1}]\ntype = Buffer\nstride = {sk.Vb0Variants[k].Stride}\n"
                   + $"filename = {sk.Vb0Variants[k].File}\n");
        for (int i = 0; i < sk.Passes.Count; i++)
            if (sk.Passes[i].OwnVb0File is { } own)
                P.Append($"[{SkinOwnVb0(r.Sfx, i)}]\ntype = Buffer\nstride = {sk.Passes[i].OwnVb0Stride}\n"
                       + $"filename = {own}\n");
        if (r.Vb1Stride is { } vb1)
            P.Append($"[Resource_SkinVB1_{r.Sfx}]\ntype = Buffer\nstride = {vb1}\nfilename = skin_vb1_{r.Sfx}.buf\n");
        for (int k = 0; k < r.Vb1Variants.Count; k++)
            P.Append($"[Resource_SkinVB1_{r.Sfx}_v{k + 1}]\ntype = Buffer\nstride = {r.Vb1Variants[k].Stride}\n"
                   + $"filename = {r.Vb1Variants[k].File}\n");
        P.Append($"[Resource_SkinIB_{r.Sfx}]\ntype = Buffer\nformat = {r.IbFmt}\nfilename = skin_ib_{r.Sfx}.buf\n");
        for (int i = 0; i < sk.Passes.Count; i++)
            P.Append($"[Resource_SkinData_{r.Sfx}{SkinTail(i)}]\ntype = Buffer\nstride = {sk.Passes[i].SkinStride}\n"
                   + $"filename = {sk.Passes[i].SkinFile}\n");
        // the pools, declared with the resources ahead of every section naming them
        for (int i = 0; i < sk.Passes.Count; i++)
            P.Append($"[{SkinPool(r.Sfx, i)}]\npool_size = 16\npool_index_type = fifo\npool_element_type_switch_reset = 0\n"
                   + "pool_expiration_timeout_frames = 30\ntype = Buffer\n"
                   + $"stride = {sk.Passes[i].PoolStride}\narray = {sk.Vertices}\nbind_flags = stream_output vertex_buffer\n");
        return P.ToString();
    }

    /// <summary>Per detail level: the tag section on the level's own stream 2 where this replacement is the
    /// one to write it (once per hash across the build, claimed in <paramref name="tagged"/>), and the pass
    /// section. The pass section acts before the game's own draw, when slot 2 holds the level's own stream 2
    /// and an output target is bound: mark the copy's element, bind the donor's bind-pose vertices and skin
    /// data in the game's place with the element as the output, draw the donor into it, and put back what
    /// it bound. The host binds a saved output target back at offset 0, where the game bound it, so the
    /// game's draw that follows writes its own buffer from the start as before. No command runs after a
    /// draw: while any section has one, the host checks every draw's slots a second time. No key, latch or
    /// twin guard decides here: an element no draw reads shows nothing.
    ///
    /// <para>A level with blend shapes binds, while a shape is active, a rebuilt buffer under a size-only key
    /// in place of its stream 0, so the same work also runs in a second section on that key. Any buffer of
    /// that size shares the key, so there it also needs slot 1 to hold the level's own stream 1, by the tag
    /// on that stream's hash. With the game's skinning off, the part's own draws bind a buffer under the
    /// same key, and no output target is bound there, so nothing runs.</para>
    ///
    /// <para>A part with several replacements (<paramref name="group"/>) has one pass section per level,
    /// holding each replacement's own work in turn: each draws its own donor into its own pool, shown or
    /// not, and the part's draws decide which pool they read.</para></summary>
    static string SkinnedPassSections(IReadOnlyList<RigidEmission> group,
        IReadOnlyDictionary<string, SkinSlotTag> tags, HashSet<string> tagged, HashSet<string> usedNames)
    {
        var P = new StringBuilder();
        void EmitPass(string test, int tier)
        {
            P.Append(GuardedSkinning.PassGuard);
            foreach (var r in group) P.Append(test).Append(SkinPassWork(r, tier));
            P.Append("endif\n\n");
        }

        var first = group[0].Skinned!;
        string groupName = GroupName(group);
        for (int i = 0; i < first.Passes.Count; i++)
        {
            var pass = first.Passes[i];
            var tag = tags[pass.SkinHash];
            foreach (var r in group)
                if (r.Skinned!.Passes.Count != first.Passes.Count
                    || !string.Equals(r.Skinned.Passes[i].PassHash, pass.PassHash, StringComparison.Ordinal)
                    || !string.Equals(r.Skinned.Passes[i].SkinHash, pass.SkinHash, StringComparison.Ordinal)
                    || !string.Equals(r.Skinned.Passes[i].ShapedHash, pass.ShapedHash, StringComparison.Ordinal)
                    || !string.Equals(r.Skinned.Passes[i].Stream1Hash, pass.Stream1Hash, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"'{group[0].Sfx}' and '{r.Sfx}' replace one part but name different skinning passes");
            // the tag carries no command: the pass reads it through the slot operand
            foreach (string h in SkinTaggedHashes(pass))
                if (tags[h] is { Own: true } own && tagged.Add(h))
                    P.Append($"[TextureOverride_SkinTag_{h}]\nhash = {h}\n"
                           + $"filter_index = {own.Value}\nmatch_priority = 100\n\n");
            string passName = $"SkinPass_{groupName}{SkinTail(i)}";
            while (!usedNames.Add(passName)) passName += "_";
            OpenTextureOverride(P, passName, pass.PassHash);
            EmitPass($"if vb2 == {tag.Value} && @so0 != 0\n", i);
            if (pass.ShapedHash is { } shaped)
            {
                string shapedName = $"SkinPassShaped_{groupName}{SkinTail(i)}";
                while (!usedNames.Add(shapedName)) shapedName += "_";
                OpenTextureOverride(P, shapedName, shaped);
                EmitPass($"if vb1 == {tags[pass.Stream1Hash!].Value} && vb2 == {tag.Value} && @so0 != 0\n", i);
            }
        }
        return P.ToString();
    }

    /// <summary>One replacement's work at its detail level <paramref name="tier"/>'s pass, behind the pass
    /// section's test: mark the copy's element, bind the donor's bind-pose vertices and skin data in the
    /// game's place with the element as the output, draw the donor into it, and put back what it
    /// bound.</summary>
    static string SkinPassWork(RigidEmission r, int tier)
    {
        var sk = r.Skinned!;
        var pass = sk.Passes[tier];
        string copy = $"${SkinCopyVar(r.Sfx)}";
        string pool = SkinPool(r.Sfx, tier);
        string vb0 = pass.OwnVb0File is not null ? SkinOwnVb0(r.Sfx, tier)
            : pass.Vb0Variant == 0 ? $"Resource_SkinVB0_{r.Sfx}" : $"Resource_SkinVB0_{r.Sfx}_v{pass.Vb0Variant}";
        return $"{copy} = @so0\n"
               + $"${pool}[{copy}] = 1\n"
               + $"Resource_SaveVB0 = ref vb0\nResource_SaveVB2 = ref vb2\n{SkinSaveSo0} = ref so0\n"
               + $"vb0 = {vb0}\nvb2 = Resource_SkinData_{r.Sfx}{SkinTail(tier)}\n"
               + $"so0 = ref {pool}[{copy}]\n"
               + $"draw = {sk.Vertices}, 0\n"
               + $"vb0 = Resource_SaveVB0\nvb2 = Resource_SaveVB2\nso0 = ref {SkinSaveSo0}\n"
               + "endif\n";
    }

    /// <summary>The save of the game's stream-output target around a skinning pass's donor draw.</summary>
    const string SkinSaveSo0 = "Resource_SaveSO0";

    /// <summary>The vertex and index binds of a skinned replacement's draw lists: slot 0 takes the copy's
    /// element of the drawing level's pool, slot 1 the donor's stream 1 (or the level's copy of it), the
    /// index buffer the donor's. Slot 3 is left alone.</summary>
    static string SkinnedBinds(RigidEmission r, SkinnedEmission sk)
    {
        var b = new StringBuilder();
        string copy = $"${SkinCopyVar(r.Sfx)}";
        // Only the drawing level's pool is read: the copy's key is that level's output buffer, and reading
        // another level's pool under it would bind that pool's unassigned element.
        if (sk.Passes.Count == 1) b.Append($"vb0 = ref {SkinPool(r.Sfx, 0)}[{copy}]\n");
        else
            for (int i = 0; i < sk.Passes.Count; i++)
                b.Append($"if ${SkinTierVar(r.Sfx)} == {i}\nvb0 = ref {SkinPool(r.Sfx, i)}[{copy}]\nendif\n");
        if (r.Vb1Stride is not null)
        {
            b.Append($"vb1 = Resource_SkinVB1_{r.Sfx}\n");
            for (int k = 1; k <= r.Vb1Variants.Count; k++)
                b.Append($"if ${RigidStreamVar(r.Sfx, 1)} == {k}\nvb1 = Resource_SkinVB1_{r.Sfx}_v{k}\nendif\n");
        }
        return b.Append($"ib = Resource_SkinIB_{r.Sfx}\n").ToString();
    }

    /// <summary>The lines a skinned replacement's draw section runs ahead of its gates: the copy's key from
    /// slot 0, and which detail level this draw is.</summary>
    static string SkinnedDrawPrelude(RigidEmission r, SkinnedEmission sk, int tier) =>
        $"${SkinCopyVar(r.Sfx)} = @vb0\n"
        + (sk.Passes.Count > 1 ? $"${SkinTierVar(r.Sfx)} = {tier}\n" : "");

    /// <summary>A skinned replacement's draw lists: the rigid lists' shape, saving and restoring slots 0,
    /// 1 and the index buffer.</summary>
    void EmitSkinnedLists(StringBuilder P, RigidEmission r, SkinnedEmission sk,
        IReadOnlyDictionary<string, TwinGuard> guards, IReadOnlyList<StockMapTag> slotTags,
        IReadOnlyList<StockPropertyTag> propertyTags, IReadOnlyDictionary<string, string> texRes,
        IReadOnlyList<MaterialPatchGroup> patchGroups)
    {
        const string save = "Resource_SaveVB0 = ref vb0\nResource_SaveVB1 = ref vb1\nResource_SaveIB = ref ib\n";
        const string restore = "vb0 = Resource_SaveVB0\nvb1 = Resource_SaveVB1\nib = Resource_SaveIB\n";
        bool texed = DonorTexed(r.SubMaps);
        bool ramped = RampTexed(r.SubMaps);
        var patches = patchGroups.Where(group => group.Sfx == r.Sfx).ToList();
        var restores = TextureRestores(BoundSlotVars(r.SubMaps));
        P.Append($"[{SkinListStem}_{r.Sfx}]\n").Append(save).Append(SkinnedBinds(r, sk));
        EmitDrawTextures(P, texed, ramped, r.SubMaps, r.Draws, slotTags, propertyTags, texRes, patches);
        P.Append(restore).Append(restores);
        if (r.Hashes.Any(h => r.RoutesOn(h, guards)))
            for (int di = 0; di < r.Draws.Count; di++)
            {
                if (r.Draws[di].Count == 0) continue;   // as the rigid per-range lists
                P.Append($"\n[{SkinListStem}S{di}_{r.Sfx}]\n").Append(save).Append(SkinnedBinds(r, sk));
                EmitDrawTextures(P, texed, ramped, r.SubMaps, r.Draws, slotTags, propertyTags, texRes, patches,
                    only: di);
                P.Append(restore).Append(restores);
            }
    }

    /// <summary>The stem of a skinned replacement's draw-list names.</summary>
    const string SkinListStem = "CommandListSkin";
}
