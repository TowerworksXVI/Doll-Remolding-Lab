using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Remold.Core.Mesh;
using Remold.Core.Project;

namespace Remold.Core.Migoto;

/// <summary>
/// The <c>repair.json</c> a build leaves at the mod root: everything a later pass needs to read the mod
/// back into a project without the author's workspace.
///
/// <para><b>What is here and what is not.</b> Everything the build reads from the GAME — which bundle an
/// address resolves to, the bytes behind it, the sharing measurement, wardrobe schemes, timeline overrides
/// — is re-read from whatever install the mod is read back on, so none of it is recorded. What is recorded
/// is the modder's INTENT, the IDENTITY of what that intent was pointed at, and the one key that makes the
/// shipped geometry portable: the bone order its blend indices address.</para>
///
/// <para><b>The shipped streams ARE the donor.</b> A Replace's <c>combined_*</c>/<c>rigid_*</c> buffers
/// hold the authored positions, UVs, skin and topology; they are unreadable against a different install
/// only because their blend indices address a bone order the mod otherwise does not describe, and their
/// channels sit at offsets only the target's layout table gives. Both travel here, so no donor glb and no
/// authored PNG has to ship.</para>
///
/// <para><b>Deterministic.</b> No timestamps, no paths off the building machine, and every list in the
/// build's own settled order — two builds of one project write identical bytes.</para>
/// </summary>
public static class RepairData
{
    public const string FileName = "repair.json";

    /// <summary>The payload's own schema, versioned independently of <c>gf2mod.json</c> (frozen at 1) so
    /// this can move without touching the sidecar a mod manager parses on every card.</summary>
    public const int LegacySchema = 1;
    public const int Schema = 2;

    // ---- the payload ------------------------------------------------------------------------------

    /// <summary>One subject the mod touches.</summary>
    public sealed record SubjectRef(
        [property: JsonPropertyName("character")] string Character,
        [property: JsonPropertyName("outfit")] string Outfit);

    /// <summary>Stable schema-2 asset identity needed to reconstruct authored intent. Runtime files are
    /// described by the change geometry/texture records; this metadata deliberately does not pretend the
    /// author's original workspace-relative file shipped unchanged.</summary>
    public sealed record IntentAssetRecord(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("label")] string Label,
        [property: JsonPropertyName("source")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProjectAssetSource? Source = null,
        [property: JsonPropertyName("value")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProjectAssetValue? Value = null);

    public sealed record IntentSourceSlotRecord(
        [property: JsonPropertyName("slot_id")] string SlotId,
        [property: JsonPropertyName("edit_definition_id")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EditDefinitionId = null,
        [property: JsonPropertyName("authored_slot")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TargetSlot? AuthoredSlot = null,
        [property: JsonPropertyName("authored_binding")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Binding? AuthoredBinding = null);

    public sealed record IntentProofRecord(
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("detail")] string Detail);

    public sealed record IntentTargetSlotRecord(
        [property: JsonPropertyName("domain")] string Domain,
        [property: JsonPropertyName("tier")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Tier,
        [property: JsonPropertyName("submesh_index")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SubmeshIndex,
        [property: JsonPropertyName("material_slot_index")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaterialSlotIndex,
        /// <summary>Absent on an image slot, whose part has no renderer.</summary>
        [property: JsonPropertyName("renderer")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GameAssetRef? Renderer,
        [property: JsonPropertyName("mesh")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GameAssetRef? Mesh,
        [property: JsonPropertyName("material")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GameAssetRef? Material,
        /// <summary>The image an image slot binds (<see cref="TargetSlot.Image"/>); absent on every other.</summary>
        [property: JsonPropertyName("image")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GameAssetRef? Image = null);

    /// <summary>One normalized binding as consumed by the successful Build plan. Requested intent and
    /// effective source remain separate so Import can recreate the binding rather than reverse-engineer
    /// it from an emitted resource name.</summary>
    public sealed record IntentBindingRecord(
        [property: JsonPropertyName("slot_id")] string SlotId,
        [property: JsonPropertyName("input")] string Input,
        [property: JsonPropertyName("semantic")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Semantic,
        [property: JsonPropertyName("target")] IntentTargetSlotRecord Target,
        [property: JsonPropertyName("requested_kind")] string RequestedKind,
        [property: JsonPropertyName("requested_project_asset_id")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestedProjectAssetId,
        [property: JsonPropertyName("requested_source_slot")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IntentSourceSlotRecord? RequestedSourceSlot,
        [property: JsonPropertyName("effective_kind")] string EffectiveKind,
        [property: JsonPropertyName("effective_project_asset_id")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EffectiveProjectAssetId,
        [property: JsonPropertyName("effective_game_asset")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GameAssetRef? EffectiveGameAsset,
        [property: JsonPropertyName("verdict")] string Verdict,
        [property: JsonPropertyName("reason")] string Reason,
        [property: JsonPropertyName("targeting_proof")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IntentProofRecord? TargetingProof,
        [property: JsonPropertyName("emission_ids")] IReadOnlyList<string> EmissionIds,
        [property: JsonPropertyName("shader_property")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ShaderProperty = null);

    /// <summary>The schema-2 edit activation identity that produced a shipped change.</summary>
    public sealed record IntentRecord(
        [property: JsonPropertyName("disposition")] string Disposition,
        [property: JsonPropertyName("edit_definition_id")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EditDefinitionId,
        [property: JsonPropertyName("bindings")] IReadOnlyList<IntentBindingRecord> Bindings,
        [property: JsonPropertyName("disabled_material_effects")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<DisabledMaterialEffect>? DisabledMaterialEffects = null,
        [property: JsonPropertyName("retained_material_sources")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<IntentSourceSlotRecord>? RetainedMaterialSources = null);

    /// <summary>What ONE position of a key group answers for the part this record belongs to.
    /// <paramref name="Label"/> is the edit's own name as the author gave it, carried so a read can show
    /// the position without having to invent one. <paramref name="StateLabel"/> is the POSITION's own
    /// name, which the author gives separately and which no edit name stands in for.</summary>
    public sealed record KeyGroupStateRecord(
        [property: JsonPropertyName("state")] int State,
        [property: JsonPropertyName("disposition")] string Disposition,
        [property: JsonPropertyName("edit_definition_id")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EditDefinitionId = null,
        [property: JsonPropertyName("label")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label = null,
        [property: JsonPropertyName("state_label")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StateLabel = null,
        [property: JsonPropertyName("shortcut")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Shortcut = null);

    /// <summary>One key group containing a placement for this change's part.</summary>
    public sealed record KeyGroupRecord(
        [property: JsonPropertyName("group_id")] string GroupId,
        [property: JsonPropertyName("key")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key,
        [property: JsonPropertyName("state_count")] int StateCount,
        [property: JsonPropertyName("start_state")] int StartState,
        [property: JsonPropertyName("state_index")] int StateIndex,
        [property: JsonPropertyName("states")] IReadOnlyList<KeyGroupStateRecord> States,
        [property: JsonPropertyName("persist")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Persist = false);

    /// <summary>A tier-2 key binding, whole: an off state and a start state travel with the key.</summary>
    public sealed record KeyBinding(
        [property: JsonPropertyName("key")] string Key,
        [property: JsonPropertyName("hide_when_off")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HideWhenOff,
        [property: JsonPropertyName("starts_off")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool StartsOff);

    /// <summary>The origin of a slot NO ask filled: the build carried the game map the donor geometry was
    /// shaded by across with it. Not one of <see cref="SlotOrigin"/>'s values, because the modder asked for
    /// nothing — a read that treats this as a chosen file would offer to preserve a decision nobody made.
    /// Today only the toon ramp is carried this way.</summary>
    public const string CarriedFromDonor = "DonorVanilla";

    /// <summary>What one map slot of one submesh asked for. <paramref name="Origin"/> is the whole
    /// per-slot contract — the emitted binds cannot tell blank-this from don't-touch-this — and
    /// <paramref name="File"/> names the shipped <c>.dds</c> the ask ships as, which is not derivable from
    /// the slot: one image authored on several submeshes ships once, under the first claimant's name.</summary>
    public sealed record SlotRecord(
        [property: JsonPropertyName("origin")] string Origin,
        [property: JsonPropertyName("file")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? File = null,
        [property: JsonPropertyName("stock")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StockTextureRef? Stock = null);

    /// <summary>The game texture a retexture slot overrides, by the identity the game carries it under.
    /// <paramref name="Users"/> is the recorded object name of every mesh binding it, which is what a
    /// reconstructed texture target is shown under. <paramref name="PathId"/> is WHICH object of that
    /// bundle, written where the source is known that exactly — a carried toon ramp, whose asset name a
    /// ramp library repeats across every ramp it holds. Null means the name selects, which is how a
    /// retextured picture map is reached and what a record written before ramp pathIds carries.</summary>
    public sealed record StockTextureRef(
        [property: JsonPropertyName("bundle")] string Bundle,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("users")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Users = null,
        [property: JsonPropertyName("path_id")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PathId = null);

    /// <summary>One submesh's map slots. A submesh with no record inherits every slot, and so does a slot
    /// with no record of its own — which is what an older mod, or one that ships none, writes for
    /// <paramref name="Ramp"/> and <paramref name="Blend"/>.</summary>
    public sealed record SubmeshRecord(
        [property: JsonPropertyName("submesh")] int Submesh,
        [property: JsonPropertyName("albedo")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SlotRecord? Albedo = null,
        [property: JsonPropertyName("normal")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SlotRecord? Normal = null,
        [property: JsonPropertyName("rmo")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SlotRecord? Rmo = null,
        [property: JsonPropertyName("ramp")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SlotRecord? Ramp = null,
        [property: JsonPropertyName("blend")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SlotRecord? Blend = null,
        [property: JsonPropertyName("textures")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<PropertySlotRecord>? Textures = null);

    /// <summary>One ordinary texture binding in repair data. The exact shader property is identity; the
    /// nested slot retains the same origin/file/stock contract as the fixed legacy fields.</summary>
    public sealed record PropertySlotRecord(
        [property: JsonPropertyName("shader_property")] string ShaderProperty,
        [property: JsonPropertyName("slot")] SlotRecord Slot);

    /// <summary>One appended coverage-group palette slot: the slot the shipped skin stream's blend indices
    /// use, and the bone it stands for. The union covers slots <c>0..bones-1</c>; a group bone's index is
    /// whatever the emission reserved, past the union and past the witness slots, so it is recorded as the
    /// pair rather than as an offset a reader would have to reconstruct.</summary>
    public sealed record GroupSlot(
        [property: JsonPropertyName("slot")] uint Slot,
        [property: JsonPropertyName("bone")] string Bone);

    /// <summary>The bone order the emitted blend indices address, with the bind pose each bone was stated
    /// under. <paramref name="BindPoses"/> is base64 little-endian float32, 16 per bone in
    /// <paramref name="Bones"/> order, row-major as the game stores them — number text would be several
    /// times the size for a few hundred bones. <paramref name="Space"/> is <c>scene_rest</c> or <c>anchor</c>.
    /// For a Replace hosted at its own part the poses are that part's own binds, in scene-rest space or in
    /// its own mesh space. Where a neighbouring part hosts the draw they are the replaced part's statement,
    /// the bind its Blender export states each bone under: in scene-rest space under <c>scene_rest</c>, and
    /// under <c>anchor</c> in the replaced part's own mesh space, not the space of the part hosting the
    /// draw.</summary>
    public sealed record UnionRecord(
        [property: JsonPropertyName("bones")] IReadOnlyList<string> Bones,
        [property: JsonPropertyName("bind_poses")] string BindPoses,
        [property: JsonPropertyName("space")] string Space);

    /// <summary>A vertex channel as the codec reads it: which stream it sits in, its byte offset inside
    /// that stream's stride, its Unity format tag, and its STORED component count.</summary>
    public sealed record ChannelRecord(
        [property: JsonPropertyName("stream")] int Stream,
        [property: JsonPropertyName("offset")] int Offset,
        [property: JsonPropertyName("format")] int Format,
        [property: JsonPropertyName("dimension")] int Dimension);

    /// <summary>One submesh of the emitted index buffer.</summary>
    public sealed record SubmeshSpan(
        [property: JsonPropertyName("first_byte")] int FirstByte,
        [property: JsonPropertyName("index_count")] int IndexCount,
        [property: JsonPropertyName("base_vertex")] int BaseVertex);

    /// <summary>One shipped vertex stream: the stream NUMBER the channel table indexes it by, and the
    /// basename the mod ships it under. The number is the join, not the filename — the two routes name the
    /// same stream 0 differently (<c>combined_bind_*</c> pooled, <c>rigid_vb0_*</c> rigid), and a reader
    /// that keyed on a role word would have to know which route it was looking at.</summary>
    public sealed record StreamFile(
        [property: JsonPropertyName("stream")] int Stream,
        [property: JsonPropertyName("file")] string File);

    /// <summary>Everything needed to read a Replace's shipped buffers back into a donor payload: the files
    /// themselves, the shape they are sliced in, and the bone order their skin indices address.
    ///
    /// <para><paramref name="Streams"/> holds every vertex stream the mod actually ships, ascending; a
    /// channel naming a stream absent from it is one whose bytes did not ship. The rigid route ships no
    /// skin stream — its draw is not posed per vertex — and may ship only stream 0.</para></summary>
    public sealed record GeometryRecord(
        [property: JsonPropertyName("streams")] IReadOnlyList<StreamFile> Streams,
        [property: JsonPropertyName("index_file")] string IndexFile,
        [property: JsonPropertyName("verts")] int Verts,
        [property: JsonPropertyName("index_format")] string IndexFormat,
        [property: JsonPropertyName("submeshes")] IReadOnlyList<SubmeshSpan> Submeshes,
        [property: JsonPropertyName("channels")] IReadOnlyList<ChannelRecord> Channels,
        [property: JsonPropertyName("anchor")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Anchor = null,
        [property: JsonPropertyName("pool")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Pool = null,
        [property: JsonPropertyName("union")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UnionRecord? Union = null,
        [property: JsonPropertyName("group_slots")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<GroupSlot>? GroupSlots = null);

    /// <summary>One change the mod ships, under the identity the project keys it by plus the identity of
    /// the game asset it was pointed at. <paramref name="Suffix"/> is the name this change's shipped files
    /// carry, and the join between this record and the folder around it.</summary>
    public sealed record ChangeRecord(
        [property: JsonPropertyName("verb")] string Verb,
        [property: JsonPropertyName("character")] string Character,
        [property: JsonPropertyName("outfit")] string Outfit,
        [property: JsonPropertyName("mesh")] string Mesh,
        /// <summary>The logical bundle the target's mesh resolved to on the building install. Absent when
        /// it did not resolve — an absent identity is a fact a reader can act on, an empty one is not.</summary>
        [property: JsonPropertyName("bundle")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Bundle,
        [property: JsonPropertyName("path_id")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PathId = null,
        [property: JsonPropertyName("bundle_content")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BundleContent = null,
        [property: JsonPropertyName("suffix")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Suffix = null,
        [property: JsonPropertyName("route")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Route = null,
        [property: JsonPropertyName("toggle_key")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] KeyBinding? ToggleKey = null,
        [property: JsonPropertyName("key_groups")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<KeyGroupRecord>? KeyGroups = null,
        [property: JsonPropertyName("baked_rest")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<float>? BakedRest = null,
        [property: JsonPropertyName("original_verts")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? OriginalVerts = null,
        [property: JsonPropertyName("donor_materials")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? DonorMaterials = null,
        [property: JsonPropertyName("geometry")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GeometryRecord? Geometry = null,
        [property: JsonPropertyName("textures")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SubmeshRecord>? Textures = null,
        [property: JsonPropertyName("intent")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IntentRecord? Intent = null,
        /// <summary>Replace only: the centre the replacement's file was moved by because the game starts its
        /// part hidden (3 floats, see <see cref="Workbench.HiddenPart"/>). The build took it back off before
        /// anything else, so what shipped sits where the part was modelled. Informational: an import writes
        /// the geometry as it shipped and does not read it. Absent on geometry left where it was
        /// modelled.</summary>
        [property: JsonPropertyName("shift")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<float>? Shift = null,
        /// <summary>A retexture of a part with no mesh only: the picture its one image became, and the image it
        /// replaces. Absent on every other change.</summary>
        [property: JsonPropertyName("image")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SlotRecord? Image = null,
        /// <summary>Replace only: true where the replacement was authored with hidden parts shown centred,
        /// which is the relation its bind reference was built under (<see cref="Mesh.BindReference.For"/>).
        /// Written only when true.</summary>
        [property: JsonPropertyName("hidden_centred")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HiddenCentred = null);

    /// <summary>One toon ramp the mod binds on a material of a part it does NOT replace. It is no
    /// <see cref="ChangeRecord"/>: nothing about the part's geometry or its pictures moves, so there is no
    /// verb, no suffix and no shipped geometry — only which material shades with which file. Identity is
    /// the MATERIAL, exactly as the project records the pick, since the runtime's texture hash reads too
    /// little of a ramp to tell two of them apart. The intent is the edit that made the pick, and the key
    /// groups say which positions that edit answers, as a change record's do. A record written by 0.4
    /// carries the part's first edit's intent and no key groups.
    ///
    /// <para><paramref name="Ramp"/> is the shipped <c>.dds</c>'s name inside the mod folder, which is not
    /// derivable from the pick: the build names the shipped copy itself.</para></summary>
    public sealed record StockRampRecord(
        [property: JsonPropertyName("character")] string Character,
        [property: JsonPropertyName("outfit")] string Outfit,
        [property: JsonPropertyName("mesh")] string Mesh,
        [property: JsonPropertyName("material")] string Material,
        [property: JsonPropertyName("ramp")] string Ramp,
        [property: JsonPropertyName("intent")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IntentRecord? Intent = null,
        [property: JsonPropertyName("key_groups")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<KeyGroupRecord>? KeyGroups = null);

    /// <summary>One edit whose shading values or effect disables the mod applies at the game's own draws of a
    /// part it does NOT replace. Like a <see cref="StockRampRecord"/> it is no <see cref="ChangeRecord"/>:
    /// nothing about the part's geometry or pictures moves, so there is no verb, no suffix and no shipped
    /// file. The intent holds the edit's rows, which is what a read makes the edit again from, and the key
    /// groups say which positions it answers, as a change record's do.</summary>
    public sealed record StockMaterialRecord(
        [property: JsonPropertyName("character")] string Character,
        [property: JsonPropertyName("outfit")] string Outfit,
        [property: JsonPropertyName("mesh")] string Mesh,
        [property: JsonPropertyName("intent")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IntentRecord? Intent = null,
        [property: JsonPropertyName("key_groups")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<KeyGroupRecord>? KeyGroups = null);

    /// <summary>The whole file.</summary>
    public sealed record Payload(
        [property: JsonPropertyName("schema")] int SchemaVersion,
        [property: JsonPropertyName("game_catalog")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? GameCatalog,
        [property: JsonPropertyName("app_version")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AppVersion,
        [property: JsonPropertyName("toggle_key")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToggleKey,
        [property: JsonPropertyName("subjects")] IReadOnlyList<SubjectRef> Subjects,
        [property: JsonPropertyName("changes")] IReadOnlyList<ChangeRecord> Changes,
        /// <summary>The ramp picks this mod SHIPS. Absent where it ships none — a mod built before picks
        /// existed and one whose picks were all held back write the same nothing, which is what they both
        /// carry.</summary>
        [property: JsonPropertyName("stock_ramps")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<StockRampRecord>? StockRamps = null,
        [property: JsonPropertyName("intent_assets")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<IntentAssetRecord>? IntentAssets = null,
        /// <summary>Whether the mod's own key keeps its position across launches. Written only when it
        /// does, so a mod whose key is per-session writes the bytes it always has. A record without it
        /// says nothing either way, and a read falls back to the emitted <c>mod.ini</c>.</summary>
        [property: JsonPropertyName("toggle_key_persist")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        bool? ToggleKeyPersist = null,
        /// <summary>The edits whose shading changes the mod applies at unreplaced parts' own draws. Absent
        /// where it ships none.</summary>
        [property: JsonPropertyName("stock_materials")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<StockMaterialRecord>? StockMaterials = null,
        /// <summary>The game models among <see cref="Subjects"/>: prefabs no roster tab lists, each as the
        /// project records it (its own id, the subject it is filed under, and its root in the game build it
        /// was added in), so Import reaches them without a search. Absent where the mod touches none.</summary>
        [property: JsonPropertyName("game_models")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<GameModelItem>? GameModels = null,
        /// <summary>The single images among <see cref="Subjects"/>, each as the project records it, so Import
        /// reaches them without a search. Absent where the mod touches none.</summary>
        [property: JsonPropertyName("single_images")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<SingleImageItem>? SingleImages = null,
        /// <summary>The scenes among <see cref="Subjects"/>, each as the project records it, so Import reaches
        /// them without a search. Absent where the mod touches none.</summary>
        [property: JsonPropertyName("scenes")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<SceneItem>? Scenes = null,
        /// <summary>The single meshes among <see cref="Subjects"/>, each as the project records it, so Import
        /// reaches them without a search. Absent where the mod touches none.</summary>
        [property: JsonPropertyName("single_meshes")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<SingleMeshItem>? SingleMeshes = null);

    // ---- the shapes this app writes -----------------------------------------------------------------

    /// <summary>Every property name this app's own writer puts in a record, by the record it belongs to.
    ///
    /// <para>The deserializer ignores a property it does not know, which turns a record written by another
    /// build into a record that reads as SMALLER than it is — a pre-release build wrote a change's key
    /// groups under another name, and a read that dropped them would come back with every placement
    /// collapsed into Always and nothing said about it. So a record carrying a property none of these sets
    /// names is refused whole.</para>
    ///
    /// <para>A field added to a record above is added to its set here in the same edit, or the record this
    /// app writes refuses to read back.</para></summary>
    public static class KnownProperties
    {
        /// <inheritdoc cref="Payload"/>
        public static readonly IReadOnlyCollection<string> Top = Set(
            "schema", "game_catalog", "app_version", "toggle_key", "toggle_key_persist", "subjects",
            "changes", "stock_ramps", "intent_assets", "stock_materials", "game_models", "single_images",
            "scenes", "single_meshes");

        /// <inheritdoc cref="ChangeRecord"/>
        public static readonly IReadOnlyCollection<string> Change = Set(
            "verb", "character", "outfit", "mesh", "bundle", "path_id", "bundle_content", "suffix",
            "route", "toggle_key", "key_groups", "baked_rest", "original_verts", "donor_materials",
            "geometry", "textures", "intent", "shift", "hidden_centred", "image");

        /// <inheritdoc cref="IntentRecord"/>
        public static readonly IReadOnlyCollection<string> Intent = Set(
            "disposition", "edit_definition_id", "bindings", "disabled_material_effects",
            "retained_material_sources");

        /// <inheritdoc cref="StockRampRecord"/>
        public static readonly IReadOnlyCollection<string> StockRamp = Set(
            "character", "outfit", "mesh", "material", "ramp", "intent", "key_groups");

        /// <inheritdoc cref="StockMaterialRecord"/>
        public static readonly IReadOnlyCollection<string> StockMaterial = Set(
            "character", "outfit", "mesh", "intent", "key_groups");

        /// <inheritdoc cref="KeyGroupRecord"/>
        public static readonly IReadOnlyCollection<string> KeyGroup = Set(
            "group_id", "key", "state_count", "start_state", "state_index", "states", "persist");

        private static HashSet<string> Set(params string[] names) => new(names, StringComparer.Ordinal);
    }

    /// <summary>The first property of the record at <paramref name="path"/> that
    /// <see cref="KnownProperties"/> does not name, or null when every one of them is known. A record this
    /// app cannot parse at all answers null: what is wrong with it is the reader's to report.</summary>
    public static string? FirstUnknownProperty(string path)
    {
        string file = Directory.Exists(path) ? Path.Combine(path, FileName) : path;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(File.ReadAllText(file)); }
        catch (JsonException) { return null; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Unknown(root, KnownProperties.Top) is { } top) return top;
            foreach (var change in Array(root, "changes"))
            {
                if (Unknown(change, KnownProperties.Change) is { } inChange) return inChange;
                if (IntentOf(change) is { } intent) return intent;
                foreach (var group in Array(change, "key_groups"))
                    if (Unknown(group, KnownProperties.KeyGroup) is { } inGroup) return inGroup;
            }
            foreach (var pick in Array(root, "stock_ramps"))
            {
                if (Unknown(pick, KnownProperties.StockRamp) is { } inPick) return inPick;
                if (IntentOf(pick) is { } intent) return intent;
                foreach (var group in Array(pick, "key_groups"))
                    if (Unknown(group, KnownProperties.KeyGroup) is { } inGroup) return inGroup;
            }
            foreach (var material in Array(root, "stock_materials"))
            {
                if (Unknown(material, KnownProperties.StockMaterial) is { } inMaterial) return inMaterial;
                if (IntentOf(material) is { } intent) return intent;
                foreach (var group in Array(material, "key_groups"))
                    if (Unknown(group, KnownProperties.KeyGroup) is { } inGroup) return inGroup;
            }
            return null;
        }

        static string? IntentOf(JsonElement owner) =>
            owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty("intent", out var intent)
                ? Unknown(intent, KnownProperties.Intent) : null;

        static IEnumerable<JsonElement> Array(JsonElement owner, string name) =>
            owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Array
                ? value.EnumerateArray() : Enumerable.Empty<JsonElement>();

        static string? Unknown(JsonElement record, IReadOnlyCollection<string> known)
        {
            if (record.ValueKind != JsonValueKind.Object) return null;
            foreach (var property in record.EnumerateObject())
                if (!known.Contains(property.Name)) return property.Name;
            return null;
        }
    }

    // ---- writing ----------------------------------------------------------------------------------

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Serialize and write <paramref name="payload"/> to <see cref="FileName"/> under
    /// <paramref name="modDir"/>.</summary>
    public static void Write(string modDir, Payload payload) =>
        File.WriteAllText(Path.Combine(modDir, FileName), JsonSerializer.Serialize(payload, Json));

    /// <summary>Consumption boundary for the future Import route. Released schema-1 records remain
    /// readable with null intent metadata; schema 2 carries normalized authored records.</summary>
    public static Payload Read(string path)
    {
        string file = Directory.Exists(path) ? Path.Combine(path, FileName) : path;
        if (!File.Exists(file)) throw new FileNotFoundException($"repair data not found: {file}", file);
        Payload? payload;
        try { payload = JsonSerializer.Deserialize<Payload>(File.ReadAllText(file), Json); }
        catch (JsonException e) { throw new InvalidDataException($"repair data is not valid JSON: {file}", e); }
        if (payload is null) throw new InvalidDataException($"repair data is empty: {file}");
        if (payload.SchemaVersion is not (LegacySchema or Schema))
            throw new InvalidDataException($"unsupported repair-data schema {payload.SchemaVersion}");
        if (payload.Subjects is null || payload.Changes is null)
            throw new InvalidDataException("repair data has no subject or change list");
        foreach (var model in payload.GameModels ?? Array.Empty<GameModelItem>())
            if (model is null || string.IsNullOrWhiteSpace(model.Id) || string.IsNullOrWhiteSpace(model.Name)
                || model.Root is null || string.IsNullOrWhiteSpace(model.Root.LogicalBundle) || model.Bundles is null
                || !payload.Subjects.Any(subject => string.Equals(subject.Character, model.Id, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(subject.Outfit, model.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("repair data has a game model it does not name as a subject");
        foreach (var image in payload.SingleImages ?? Array.Empty<SingleImageItem>())
            if (image is null || string.IsNullOrWhiteSpace(image.Id) || string.IsNullOrWhiteSpace(image.Name)
                || image.Images is not { Count: > 0 }
                || !payload.Subjects.Any(subject => string.Equals(subject.Character, image.Id, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(subject.Outfit, image.Name, StringComparison.Ordinal)))
                throw new InvalidDataException("repair data has a single image it does not name as a subject");
        foreach (var scene in payload.Scenes ?? Array.Empty<SceneItem>())
            if (scene is null || string.IsNullOrWhiteSpace(scene.Id) || string.IsNullOrWhiteSpace(scene.Name)
                || string.IsNullOrWhiteSpace(scene.Bundle) || scene.Bundles is null
                || !payload.Subjects.Any(subject => string.Equals(subject.Character, scene.Id, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(subject.Outfit, scene.Name, StringComparison.Ordinal)))
                throw new InvalidDataException("repair data has a scene it does not name as a subject");
        foreach (var mesh in payload.SingleMeshes ?? Array.Empty<SingleMeshItem>())
            if (mesh is null || string.IsNullOrWhiteSpace(mesh.Id) || string.IsNullOrWhiteSpace(mesh.Name)
                || mesh.Mesh is null || string.IsNullOrWhiteSpace(mesh.Mesh.LogicalBundle)
                || !payload.Subjects.Any(subject => string.Equals(subject.Character, mesh.Id, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(subject.Outfit, mesh.Name, StringComparison.Ordinal)))
                throw new InvalidDataException("repair data has a single mesh it does not name as a subject");
        if (payload.SchemaVersion == Schema
            && (payload.Changes.Any(change => change.Intent is null)
                || payload.StockRamps?.Any(ramp => ramp.Intent is null) == true
                || payload.StockMaterials?.Any(material => material.Intent is null) == true))
            throw new InvalidDataException("schema-2 repair data has a shipped change without intent metadata");
        if (payload.SchemaVersion == Schema)
        {
            var assetIds = (payload.IntentAssets ?? Array.Empty<IntentAssetRecord>())
                .Select(asset => asset.Id).ToHashSet(StringComparer.Ordinal);
            var intents = payload.Changes.Select(change => change.Intent!)
                .Concat(payload.StockRamps?.Select(ramp => ramp.Intent!)
                    ?? Enumerable.Empty<IntentRecord>())
                .Concat(payload.StockMaterials?.Select(material => material.Intent!)
                    ?? Enumerable.Empty<IntentRecord>()).ToList();
            var bindings = intents.SelectMany(intent => intent.Bindings).ToList();
            string? missing = bindings.SelectMany(binding => new[]
                {
                    binding.RequestedProjectAssetId,
                    binding.EffectiveProjectAssetId,
                }).Concat(intents.SelectMany(intent => intent.RetainedMaterialSources
                    ?? Array.Empty<IntentSourceSlotRecord>()).Select(source => source.AuthoredBinding?.ProjectAssetId))
                .FirstOrDefault(id => id is not null && !assetIds.Contains(id));
            if (missing is not null)
                throw new InvalidDataException(
                    $"schema-2 repair data references missing intent asset '{missing}'");
            foreach (var intent in intents)
            {
                var effects = new HashSet<(int, string)>();
                foreach (var effect in intent.DisabledMaterialEffects ?? Array.Empty<DisabledMaterialEffect>())
                    if (effect is null || effect.MaterialSlotIndex < 0
                        || MaterialEffectCatalog.Definition(effect.EffectId) is null
                        || !effects.Add((effect.MaterialSlotIndex, effect.EffectId)))
                        throw new InvalidDataException("repair data has an invalid disabled material effect");
                var sources = new HashSet<(string, string?)>();
                foreach (var source in intent.RetainedMaterialSources ?? Array.Empty<IntentSourceSlotRecord>())
                    if (source.AuthoredSlot is null || source.AuthoredSlot.Id != source.SlotId
                        || !sources.Add((source.SlotId, source.EditDefinitionId))
                        || source.EditDefinitionId is not null && source.AuthoredBinding?.SlotId != source.SlotId)
                        throw new InvalidDataException("repair data has an invalid retained material source");
            }
            // A key-group record whose numbers disagree with its own state list describes a group nothing
            // could have produced. Refused here rather than read: a reader taking the counts on trust would
            // show a position that is not there, or file this change's content under the wrong one.
            foreach (var (mesh, groups) in payload.Changes.Select(change => (change.Mesh, change.KeyGroups))
                         .Concat((payload.StockRamps ?? Array.Empty<StockRampRecord>())
                             .Select(pick => (pick.Mesh, pick.KeyGroups)))
                         .Concat((payload.StockMaterials ?? Array.Empty<StockMaterialRecord>())
                             .Select(material => (material.Mesh, material.KeyGroups))))
            {
                foreach (var group in groups ?? Array.Empty<KeyGroupRecord>())
                {
                    string at = $"'{mesh}'";
                    if (group.States is not { Count: > 0 } states)
                        throw new InvalidDataException($"schema-2 key group for {at} names no positions");
                    if (group.StateCount != states.Count)
                        throw new InvalidDataException($"schema-2 key group for {at} claims "
                            + $"{group.StateCount} positions and lists {states.Count}");
                    if (group.StateIndex < 0 || group.StateIndex >= group.StateCount)
                        throw new InvalidDataException($"schema-2 key group for {at} carries position "
                            + $"{group.StateIndex} of {group.StateCount}");
                    if (group.StartState < 0 || group.StartState >= group.StateCount)
                        throw new InvalidDataException($"schema-2 key group for {at} launches at position "
                            + $"{group.StartState} of {group.StateCount}");
                }
            }
        }
        return DropNonLod0Geometry(payload);
    }

    /// <summary>The same record without its geometry bindings on a tier other than <c>lod0</c>. Released
    /// 0.4 builds wrote one geometry binding per level of detail, all of them answered by the one
    /// replacement; a separate replacement per level was never something a modder could make, and no
    /// surface, plan or build reads those bindings any more. Dropped on the way IN so every reader sees
    /// one shape — nothing writes them again.</summary>
    private static Payload DropNonLod0Geometry(Payload payload)
    {
        var intents = payload.Changes.Select(change => change.Intent)
            .Concat(payload.StockRamps?.Select(pick => pick.Intent)
                ?? Enumerable.Empty<IntentRecord?>())
            .Concat(payload.StockMaterials?.Select(material => material.Intent)
                ?? Enumerable.Empty<IntentRecord?>());
        if (!intents.Any(intent => intent?.Bindings.Any(IsAlternateTierGeometry) == true)) return payload;
        return payload with
        {
            Changes = payload.Changes
                .Select(change => change.Intent is { } intent
                    ? change with { Intent = Kept(intent) } : change).ToList(),
            StockRamps = payload.StockRamps?
                .Select(pick => pick.Intent is { } intent
                    ? pick with { Intent = Kept(intent) } : pick).ToList(),
            StockMaterials = payload.StockMaterials?
                .Select(material => material.Intent is { } intent
                    ? material with { Intent = Kept(intent) } : material).ToList(),
        };

        static IntentRecord Kept(IntentRecord intent) =>
            intent.Bindings.Any(IsAlternateTierGeometry)
                ? intent with
                {
                    Bindings = intent.Bindings.Where(binding => !IsAlternateTierGeometry(binding)).ToList(),
                }
                : intent;
    }

    /// <inheritdoc cref="DropNonLod0Geometry"/>
    private static bool IsAlternateTierGeometry(IntentBindingRecord binding) =>
        string.Equals(binding.Input, "geometry", StringComparison.Ordinal)
        && binding.Target.Tier is { Length: > 0 } tier
        && !string.Equals(tier, "lod0", StringComparison.OrdinalIgnoreCase);

    // ---- shaping helpers --------------------------------------------------------------------------

    /// <summary>Bone hashes ride as DECIMAL STRINGS: they are full 32-bit unsigned values, and a reader
    /// taking them as JSON numbers through a signed int32 would wrap the top half of the space.</summary>
    public static string Bone(uint hash) => hash.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Base64 of the raw little-endian float32 bind poses, 16 per bone in the given order. Throws
    /// on a bone whose pose is not 16 floats rather than padding one out — a short pose would decode as a
    /// silently shifted table for every bone after it.</summary>
    public static string BindPoses(IReadOnlyList<float[]> poses)
    {
        var bytes = new byte[poses.Count * 16 * sizeof(float)];
        for (int b = 0; b < poses.Count; b++)
        {
            if (poses[b].Length != 16)
                throw new InvalidDataException(
                    $"bind pose {b} has {poses[b].Length} floats, not 16");
            Buffer.BlockCopy(poses[b], 0, bytes, b * 16 * sizeof(float), 16 * sizeof(float));
        }
        return Convert.ToBase64String(bytes);
    }

    /// <summary>The one shape of a <see cref="ProjectTarget.DonorTextures"/>-style texture set that reaches
    /// the file, with each slot's shipped file supplied by <paramref name="shipped"/> — the build's own
    /// record of which encoded <c>.dds</c> an ask landed on, since the encode collapses equal images onto
    /// one file. <paramref name="stockOf"/> answers the game texture a slot overrides, and answers null
    /// wherever nothing was — every slot of a Replace, whose donor maps bind at the anchor's draw rather
    /// than standing in for a named asset.
    ///
    /// <para>A row every slot of which asks for nothing is DROPPED: an empty row and an absent one mean the
    /// same thing (inherit everything), and writing both shapes would make two mods of one project differ
    /// on nothing.</para></summary>
    /// <param name="carriedOrigin">The origin of a slot filled by something OTHER than the modder's own
    /// choice (see <see cref="CarriedFromDonor"/>) — null wherever nothing filled one, which is what a
    /// caller with no such slots passes. It OUTRANKS the slot's own origin: a carried ramp is recorded on
    /// the row as an ask, exactly as a picked one is, and only this separates the two.</param>
    public static List<SubmeshRecord> Submeshes(IEnumerable<SubmeshTextures> sets,
        Func<SubmeshTextures, DonorMapSlot, string?> shipped,
        Func<SubmeshTextures, DonorMapSlot, StockTextureRef?>? stockOf = null,
        Func<SubmeshTextures, DonorMapSlot, string?>? carriedOrigin = null,
        Func<SubmeshTextures, string, string?>? shippedProperty = null,
        Func<SubmeshTextures, string, StockTextureRef?>? stockProperty = null)
    {
        var rows = new List<SubmeshRecord>();
        foreach (var t in sets.OrderBy(s => s.Submesh))
        {
            SlotRecord? Slot(SlotOrigin ask, DonorMapSlot which) =>
                carriedOrigin?.Invoke(t, which) is { } carried
                    ? new SlotRecord(carried, shipped(t, which), stockOf?.Invoke(t, which))
                    : ask != SlotOrigin.None
                        ? new SlotRecord(ask.RecordName(), shipped(t, which), stockOf?.Invoke(t, which))
                        : null;
            var albedo = Slot(t.AlbedoAsk, DonorMapSlot.BaseColor);
            var normal = Slot(t.NormalAsk, DonorMapSlot.Normal);
            var rmo = Slot(t.RmoAsk, DonorMapSlot.Rmo);
            var ramp = Slot(t.RampAsk, DonorMapSlot.Ramp);
            var blend = Slot(t.BlendAsk, DonorMapSlot.Blend);
            var properties = (t.Textures ?? new List<PropertyTextureBinding>())
                .Where(texture => !string.IsNullOrWhiteSpace(texture.ShaderProperty)
                    && texture.Ask != SlotOrigin.None)
                .OrderBy(texture => texture.ShaderProperty, StringComparer.Ordinal)
                .Select(texture => new PropertySlotRecord(texture.ShaderProperty,
                    new SlotRecord(texture.Ask.RecordName(),
                        shippedProperty?.Invoke(t, texture.ShaderProperty),
                        stockProperty?.Invoke(t, texture.ShaderProperty))))
                .ToList();
            if (albedo is null && normal is null && rmo is null && ramp is null && blend is null
                && properties.Count == 0) continue;
            rows.Add(new SubmeshRecord(t.Submesh, albedo, normal, rmo, ramp, blend,
                properties.Count > 0 ? properties : null));
        }
        return rows;
    }
}
