using System;
using System.Collections.Generic;
using System.Linq;
using Remold.Core.Export;

namespace Remold.Core.Workbench;

/// <summary>
/// Where a <see cref="SubjectModel"/>'s part list came from. The assembly prefab is the ONLY source: no
/// resolvable prefab means a part-less model with a loud Problems entry, never a name-guessed part list.
/// </summary>
public enum SubjectSource
{
    Prefab,
}

/// <summary>
/// One picked subject (outfit or enemy/NPC) resolved to parts (renderer slots) → materials (submesh
/// order) → texture maps, plus the skeleton. Immutable snapshot built off the UI thread by
/// <see cref="SubjectModelBuilder"/>. Two invariants: material order IS the submesh binding, so an empty
/// renderer slot becomes a placeholder <see cref="SubjectMaterial"/> named <c>""</c> and is never dropped
/// or reordered; and an unresolved part/material/map/skeleton surfaces in <see cref="Problems"/> and/or as
/// a marked error node — never a silently absent node.
/// </summary>
/// <param name="Character">The character's internal key (rendered friendly by the VM; never shown raw).</param>
/// <param name="Stem">The outfit/model stem (e.g. <c>KarstSSR01</c>).</param>
/// <param name="Source">The structure's provenance (<see cref="SubjectSource"/>).</param>
/// <param name="Parts">The renderer slots, grouped by part token (Fight/Dorm variants are distinct parts).</param>
/// <param name="Skeleton">The subject's rig, or null when it couldn't be read.</param>
/// <param name="Problems">Subject-level problems, loud and rolled up (empty on a clean read). Every
/// entry means the PART data is curtailed or suspect — consumers that need a complete part list (the
/// sharing measurement) key off this being empty.</param>
/// <param name="SkeletonProblem">Why <paramref name="Skeleton"/> is null, when it is (e.g. a bone name
/// two Transforms carry). Its own channel, not a <paramref name="Problems"/> entry: the parts stand
/// complete without a skeleton — the loss is display and scene-rig niceties, and it must not read as a
/// curtailed part list.</param>
/// <param name="PrimaryRoot">Root name of the PRIMARY candidate prefab — the skeleton source, and the
/// baseline a part's <see cref="SubjectPart.SourceRoot"/> is compared against to spot a stem-sibling
/// root. Empty when no prefab resolved.</param>
/// <param name="PrimaryBundle">Logical bundle id of that primary candidate prefab — where an smr-body
/// part's scene rig is read from when its own mesh bundle carries none. Empty when no prefab
/// resolved.</param>
/// <param name="PrefabBundles">Every logical bundle whose assembly prefab this build PARSED — the primary
/// and each merged stem-sibling — deduped in candidate order. Not the subject's dependency closure: the
/// scope opens bundles looking for prefabs and for CAB names, and only the ones that yielded a prefab
/// shaped this model. What a caller that has to know when its answer went stale records (the sharing
/// measurement does), since a prefab rewritten in place changes the slots, the recipe and the shadow flags
/// this model is made of while every name around it survives. Empty from a hand-built model — only
/// <see cref="SubjectModelBuilder.Build"/> can answer it.</param>
/// <param name="MaterialBundles">Every logical bundle a MATERIAL of this model was read out of — the
/// bundle the renderer's material PPtr resolved to, whose <c>m_SavedProperties</c> says which texture maps
/// exist and what each binds — deduped, ordinal-sorted. The same "parsed, not opened" discipline as
/// <paramref name="PrefabBundles"/>: the scope opens bundles speculatively while walking for a CAB name,
/// and one that never yielded a material shaped nothing here. It is a SEPARATE record from the texture
/// bundles a caller reaches through <see cref="SubjectMap.BundleId"/> — those coincide only when a texture
/// is local to its own material's bundle. A material rewritten in place to bind a different texture, or to
/// bind none, changes this model's map list with no bundle named anywhere else having moved. Empty from a
/// hand-built model — only <see cref="SubjectModelBuilder.Build"/> can answer it.</param>
/// <param name="PartsPoolAlone">Mirror of <see cref="Model.Outfit.PartsPoolAlone"/>, carried so the build
/// and the export ask the subject they hold rather than re-finding its roster row.</param>
public sealed record SubjectModel(
    string Character,
    string Stem,
    SubjectSource Source,
    IReadOnlyList<SubjectPart> Parts,
    SubjectSkeleton? Skeleton,
    IReadOnlyList<string> Problems,
    string PrimaryRoot = "",
    string PrimaryBundle = "",
    string? SkeletonProblem = null,
    IReadOnlyList<string>? PrefabBundles = null,
    IReadOnlyList<string>? MaterialBundles = null,
    bool PartsPoolAlone = false)
{
    /// <summary>Every part of this subject draws from a static renderer slot. A combined Blender session
    /// carries the SKINNED parts, so such a subject has none to carry and is authored one part at a time.
    /// False for a part-less model and for a MIXED subject, whose session carries its skinned parts.</summary>
    public bool AllPartsStatic => Parts.Count > 0 && Parts.All(p => p.IsStatic);
}

/// <summary>Where a rig's saved rest pose (an Avatar) lives: the logical bundle holding it and its path id.
/// A null <paramref name="Bundle"/> means the rig names an Avatar that can't be read from this install.</summary>
public sealed record RigPose(string? Bundle, long PathId);

/// <summary>
/// One renderer slot family (all LOD tiers of a garment collapse to one part). <see cref="SlotName"/> is
/// the representative <c>_lod0</c> slot's GameObject name, <see cref="MeshAddress"/> the recipe's mesh
/// addressable (empty for a slot with no recipe entry — enemy/NPC prefab bodies), <see cref="Materials"/>
/// the slot's ordered <c>m_Materials</c> (order == submesh binding), <see cref="SourceRoot"/> the
/// candidate prefab root that supplied it (the workbench merges parts across candidates).
/// </summary>
/// <param name="SiblingTiers">The part's OTHER tier slots for the LOD fan-out, each with its own slot
/// name + mesh identity. Empty for a single-tier or orphan part; the representative <c>_lod0</c> tier is
/// never repeated here.</param>
/// <param name="MeshBundle">smr-body only — the logical bundle holding the slot's serialized mesh. Null
/// on recipe-backed parts (their address resolves at export) and on unbacked parts.</param>
/// <param name="MeshPathId">smr-body only — the mesh's path id in <see cref="MeshBundle"/> (enemy
/// bundles ship same-named copies, so the id, not the name, is the selector). 0 otherwise.</param>
/// <param name="IsStatic">The representative slot is drawn by a plain <c>MeshRenderer</c> — a draw the
/// game does not pose per vertex. Read off the prefab, so it costs no mesh read; it describes the SLOT,
/// which is what decides whether the part can join a combined rigged session.</param>
/// <param name="CastsShadows">The representative slot's renderer takes part in the shadow pass. A part
/// that does not cast issues no draw at all while the camera can't see it, so it can neither feed another
/// part's palette recovery nor witness presence; its own Replace, Retexture and Hide are unaffected, since
/// each fires at its own draw. Read off the prefab, so it costs no mesh read. False requires a measured
/// Off.</param>
/// <param name="Visibility">The game-side mechanism, if any, that can leave the representative slot undrawn
/// while its name and wardrobe variant say it draws. Anything but
/// <see cref="Remold.Core.Model.VisibilityOverride.None"/> keeps the part out of every other part's pool
/// and off the witness stand; its own Replace, Retexture and Hide are unaffected. Read off the prefab, so
/// it costs no mesh read, and only a list that named this node sets it.</param>
/// <param name="RendererBundle">Logical bundle containing the representative renderer object.</param>
/// <param name="RendererPathId">Exact path id of the representative renderer object.</param>
/// <param name="AmbiguousMaterials">The game files hold more than one stock material configuration for
/// this part: the prefabs the subject is assembled from bind DIFFERENT materials at its renderer slots,
/// and not merely one filling in where another leaves a slot empty. The arrays here are the
/// highest-priority prefab's; a build that changes this part says so, since on the other configurations
/// the edit's colours land on different pieces.</param>
/// <param name="Pose">The saved rest pose (an Avatar) the rig drawing the representative renderer names.
/// Null when the rig names none, and then it rests at its prefab's saved Transforms.</param>
/// <param name="MeshFile">Which serialized file of <see cref="MeshBundle"/> holds the mesh, where it is not the
/// first.</param>
/// <param name="RendererFile">Which serialized file of <see cref="RendererBundle"/> holds the representative
/// renderer, where it is not the first.</param>
public sealed record SubjectPart(
    string Token,
    string SlotName,
    string MeshAddress,
    IReadOnlyList<SubjectMaterial> Materials,
    string SourceRoot = "",
    string? Problem = null,
    IReadOnlyList<RecipeTierSlot>? SiblingTiers = null,
    string? MeshBundle = null,
    long MeshPathId = 0,
    bool IsStatic = false,
    bool CastsShadows = true,
    Remold.Core.Model.VisibilityOverride Visibility = Remold.Core.Model.VisibilityOverride.None,
    string? RendererBundle = null,
    long RendererPathId = 0,
    bool AmbiguousMaterials = false,
    RigPose? Pose = null,
    int MeshFile = 0,
    int RendererFile = 0)
{
    /// <summary>The prefab-exact identity of one part: representative slot + sibling tiers, recipe-backed
    /// (address) or smr-backed (bundle+path-id). A part backed neither way yields a
    /// <see cref="RecipePart"/> a read fails loudly on rather than falling back to name matching.</summary>
    public RecipePart ToRecipePart() =>
        new(Token, SlotName, MeshAddress, SiblingTiers ?? Array.Empty<RecipeTierSlot>(),
            MeshBundle, MeshPathId, IsStatic, MeshFile);
}

/// <summary>
/// One material bound by a part's renderer slot, in submesh order. <see cref="Name"/> is <c>m_Name</c>
/// (shown; <c>""</c> marks a PLACEHOLDER for an empty renderer slot).
/// <see cref="PathId"/>/<see cref="Cab"/> are the renderer's PPtr (internal, NEVER shown) — a placeholder
/// is <c>(0, null)</c>. <see cref="Problem"/> is non-null when a non-empty material reference couldn't be
/// resolved.
/// </summary>
public sealed record SubjectMaterial(
    string Name,
    long PathId,
    string? Cab,
    IReadOnlyList<SubjectMap> Maps,
    string? Problem = null,
    string? Bundle = null,
    int File = 0)
{
    /// <summary>True for an empty renderer slot (PPtr 0:0) — a placeholder that holds submesh order.</summary>
    public bool IsPlaceholder => PathId == 0 && Cab is null;
}

/// <summary>One texture a material binds: shader <see cref="Slot"/> (<c>_BaseMap</c>/<c>_BumpMap</c>/…),
/// the Texture2D <see cref="TextureName"/>, and the logical <see cref="BundleId"/> (never shown). Texture
/// dimensions are NOT read at build time; the inspector reads them lazily on node selection.
///
/// <para><see cref="PathId"/> is WHICH texture in that bundle — the material's own PPtr, and the only thing
/// that selects when a bundle ships same-named assets, which every ramp library does. Reads go through it;
/// the name is what the modder is shown. A row the app synthesizes rather than reads off a material carries
/// 0, which reads as "nothing stands behind this slot".</para></summary>
/// <param name="File">Which serialized file of the bundle holds the texture, where it is not the first.</param>
public sealed record SubjectMap(string Slot, string TextureName, string BundleId, long PathId = 0, int File = 0)
{
    /// <summary>How to read this map out of its bundle: by pathId when there is one, else by name — the
    /// same fall-back <see cref="ProjectTarget"/> makes for a target recorded before pathIds.</summary>
    public Bundles.BundleReader.TextureRef Ref =>
        PathId != 0 ? Bundles.BundleReader.TextureRef.ByPathId(PathId, File) : TextureName;
}

/// <summary>The subject's rig, read from the assembly prefab's Transform hierarchy. <see cref="Bones"/> is
/// in read order with parent links. An unreadable hierarchy yields a null skeleton plus a loud Problems
/// entry, never a silent 0.</summary>
public sealed record SubjectSkeleton(IReadOnlyList<SubjectBone> Bones)
{
    public int BoneCount => Bones.Count;
}

/// <summary>One bone of a <see cref="SubjectSkeleton"/>: its GameObject name and the INDEX of its parent
/// within the same bone list (<c>-1</c> for a root or a parent outside the read set).</summary>
public sealed record SubjectBone(string Name, int ParentIndex);
