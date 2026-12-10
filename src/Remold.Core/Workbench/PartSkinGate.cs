using System;
using System.Collections.Generic;
using System.Linq;
using Remold.Core.Bundles;
using Remold.Core.Mesh;
using Remold.Core.Migoto;

namespace Remold.Core.Workbench;

/// <summary>
/// Whether a part's GAME mesh can be replaced at all — the routing rule
/// (<see cref="StreamDump.Route"/>) asked of a part's bundle identity instead of an already-read
/// mesh field. The build's own refusal is a separate surface; this is the one the pane reads so the verb is
/// never offered for a mesh it cannot end in.
///
/// <para>The read costs a bundle deobfuscate plus a Mesh type-tree deserialize, so callers ask LAZILY, at a
/// seam that already resolves the part's mesh, and memoize the answer.</para>
/// </summary>
public static class PartSkinGate
{
    /// <summary>Why this mesh's geometry can't be replaced, or null when it can be replaced by SOME
    /// route (<see cref="StreamDump.ReplaceRefusal"/>), which is the build's own rule. Null too when the
    /// bundle won't deobfuscate
    /// or carries no such mesh: that is a DIFFERENT failure, with its own loud route, and answering
    /// "unreplaceable" for it would blame the mesh for a read that never happened.</summary>
    /// <param name="tryDeobfuscate">non-throwing logical-bundle → plain bytes (null when absent/unreadable).</param>
    /// <param name="which">which of the bundle's Mesh objects (<see cref="MeshSelector"/>).</param>
    public static StreamDump.SkinRefusal? Blocked(Func<string, byte[]?> tryDeobfuscate, string bundle,
        string meshName, MeshSelector which = default, BundleReader? reader = null)
    {
        TryBlocked(tryDeobfuscate, bundle, meshName, which, out var refusal, reader);
        return refusal;
    }

    /// <summary>Read the refusal and say whether that read settled an answer. False is the same fail-open
    /// null as <see cref="Blocked"/>, but identifies an unreadable bundle or a throwing mesh parse so a
    /// caller must not memoize that momentary answer.</summary>
    internal static bool TryBlocked(Func<string, byte[]?> tryDeobfuscate, string bundle,
        string meshName, MeshSelector which, out StreamDump.SkinRefusal? refusal, BundleReader? reader = null) =>
        TryBlenderEditAnswers(tryDeobfuscate, bundle, meshName, which, out refusal, out _, reader,
            readGeometry: false);

    /// <summary>Both per-mesh answers the Blender-edit surfaces need, from ONE bundle read: the
    /// replaceability refusal (<see cref="Blocked"/>) and whether the mesh is drawn from COLLAPSED POINTS —
    /// every triangle exactly zero-area, a billboard cloud a game shader inflates at draw time. Blender
    /// cannot carry such a mesh's authored normals, so editing it there is meaningless and the Open verbs
    /// refuse; replacement itself stays possible, which is why this answer deliberately never joins
    /// <see cref="Blocked"/> — the Build plan's question. Same settled-read contract as
    /// <see cref="TryBlocked"/>: false means nothing was read and nothing may be memoized.</summary>
    internal static bool TryBlenderEditAnswers(Func<string, byte[]?> tryDeobfuscate, string bundle,
        string meshName, MeshSelector which, out StreamDump.SkinRefusal? refusal, out bool collapsedBillboard,
        BundleReader? reader = null, bool readGeometry = true)
    {
        refusal = null;
        collapsedBillboard = false;
        if (string.IsNullOrEmpty(bundle) || (string.IsNullOrEmpty(meshName) && !which.IsExact)) return true;
        try
        {
            var dec = tryDeobfuscate(bundle);
            if (dec is null) return false;
            var field = (reader ?? new BundleReader()).GetMeshField(dec, meshName, which);
            if (field is null) return true;
            refusal = StreamDump.ReplaceRefusal(field)?.Kind;
            // The geometry decode is the one read here that can throw on data the header checks accept
            // (an unknown vertex format, a truncated stream). It runs only when no refusal is settled —
            // a refused part's geometry is never consulted — and its own failure reads as "not
            // collapsed" IN ITS OWN CATCH, so it can never discard the refusal above: a corrupt vertex
            // stream is not evidence the part is editable, and even less that it is a billboard.
            if (readGeometry && refusal is null)
                try { collapsedBillboard = MeshGltf.AllFacesZeroArea(UnityMesh.Decode(field)); }
                catch { collapsedBillboard = false; }
            return true;
        }
        catch { return false; }
    }

    /// <summary>What a Replace on one part means for the two build modes, read off the part's mesh alone so
    /// it is known before any build. <paramref name="GameSkins"/>: GPU-skinning mode routes the Replace
    /// through the game's own skinning pass, so the two modes build it differently.
    /// <paramref name="Compatibility"/>: why compatibility mode cannot build it, or null when nothing about
    /// the mesh stops it there. <paramref name="LosesExpressions"/>: the mesh carries blend shapes and the
    /// game skins the Replace, so the replacement shows none of the game's expressions
    /// (<see cref="StreamDump.LosesExpressions"/>).</summary>
    public readonly record struct ModeAnswer(bool GameSkins, StreamDump.CompatibilityRefusal? Compatibility,
        bool LosesExpressions = false);

    /// <summary>The part's <see cref="ModeAnswer"/>, or null when the bundle won't deobfuscate, carries no
    /// such mesh, or the mesh won't parse: nothing was read, and nothing may be concluded or memoized from
    /// it.</summary>
    public static ModeAnswer? Modes(Func<string, byte[]?> tryDeobfuscate, string bundle, string meshName,
        MeshSelector which = default, BundleReader? reader = null) =>
        TryModes(tryDeobfuscate, bundle, meshName, which, out var answer, out _, reader) ? answer : null;

    /// <summary><see cref="Modes"/> and, from the same read, the mesh's own bone table: the bones a
    /// replacement of the part may be weighted to. False when nothing was read, and nothing may be concluded
    /// or memoized then.</summary>
    internal static bool TryModes(Func<string, byte[]?> tryDeobfuscate, string bundle, string meshName,
        MeshSelector which, out ModeAnswer answer, out IReadOnlyList<uint> ownBones, BundleReader? reader = null)
    {
        answer = default;
        ownBones = Array.Empty<uint>();
        if (string.IsNullOrEmpty(bundle) || (string.IsNullOrEmpty(meshName) && !which.IsExact)) return false;
        try
        {
            var dec = tryDeobfuscate(bundle);
            if (dec is null) return false;
            var field = (reader ?? new BundleReader()).GetMeshField(dec, meshName, which);
            if (field is null) return false;
            answer = new ModeAnswer(StreamDump.GameSkins(field), StreamDump.CompatibilityRefusalOf(field),
                StreamDump.LosesExpressions(field));
            ownBones = StreamDump.BoneNameHashes(field).ToList();
            return true;
        }
        catch { return false; }
    }

    /// <summary>A replacement weighted outside its part's own bones, as a Build plan verdict reason: the
    /// page puts the edit and the part in front of it. <paramref name="bones"/> is the list of those bones,
    /// each with its vertex count.</summary>
    public static string PlanOffTableRefusal(string bones) => CoreStrings.PlanReasonOffTable(bones);

    /// <summary>The compatibility refusal as a clause that follows a colon: the Build page's tooltip on
    /// <c>Build in compatibility mode</c> and the warning on the Edit page's replacement both put their own
    /// lead in front of it.</summary>
    public static string CompatibilityReason(StreamDump.CompatibilityRefusal refusal) => refusal switch
    {
        StreamDump.CompatibilityRefusal.SpringChain => CoreStrings.CompatibilityReasonSpringBones,
        StreamDump.CompatibilityRefusal.BlendShapes => CoreStrings.CompatibilityReasonExpressions,
        _ => throw new ArgumentOutOfRangeException(nameof(refusal), refusal, null),
    };

    /// <summary>The collapsed-points refusal as the ② Edit page says it — one home beside
    /// <see cref="EditRefusal"/> for the disabled opens' hover reason and the refused click's status
    /// line.</summary>
    public static string CollapsedBillboardRefusal => CoreStrings.MeshEditCollapsedPoints;

    /// <summary>The refusal as the ② Edit page says it: the disabled opens' hover reason and the refused
    /// click's status line, one home so the two cannot drift apart. One short sentence — the live map,
    /// shading and Hide controls beside it already show what the part still takes.</summary>
    public static string EditRefusal(StreamDump.SkinRefusal refusal) => refusal switch
    {
        StreamDump.SkinRefusal.BlendShapes => CoreStrings.MeshEditExpressions,
        _ => CoreStrings.MeshEditUnreadableSkin,
    };

    /// <summary>The refusal as a Build plan verdict reason: the ③ Blocked box renders it beside the edit it
    /// names, so it states the fact about the original mesh rather than pointing at buttons.</summary>
    public static string PlanRefusal(StreamDump.SkinRefusal refusal) => refusal switch
    {
        StreamDump.SkinRefusal.BlendShapes => CoreStrings.PlanReasonExpressions,
        _ => CoreStrings.PlanReasonUnreadableSkin,
    };
}
