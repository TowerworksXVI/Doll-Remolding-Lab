using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Remold.Core.Project;

/// <summary>The authored project shape consumed by resolution. It contains intent only: game-install
/// hashes, shader layouts, carriers and emitted files belong to later derived records.</summary>
public sealed class AuthoredProject
{
    // 3: a geometry asset may record the centre a part the game starts hidden was moved by (shift) and
    // that it was returned from a session in which such parts opened centred (hidden_centred). Both change
    // what the project builds, so a version that would drop them on save must not open the project.
    public const int CurrentSchema = 3;

    // 4: the mod holds an item found by the game search (game_models, single_images, scenes,
    // single_meshes). Only such a mod is written at 4, so a version that would drop the record on save
    // refuses the project, and a mod holding none is written as 3.
    public const int SearchItemSchema = 4;

    /// <summary>The first authored schema. Every schema from here to <see cref="SearchItemSchema"/> reads
    /// with nothing to convert, and is saved as <see cref="SchemaFor"/> says.</summary>
    public const int FirstAuthoredSchema = 2;

    /// <summary>Whether a manifest of <paramref name="schema"/> is authored intent this version reads.</summary>
    public static bool IsAuthored(int schema) => schema is >= FirstAuthoredSchema and <= SearchItemSchema;

    /// <summary>The schema a project is written at: <see cref="SearchItemSchema"/> when it holds an item the
    /// game search found, else <see cref="CurrentSchema"/>.</summary>
    public static int SchemaFor(AuthoredProject project) =>
        project.GameModels is { Count: > 0 } || project.SingleImages is { Count: > 0 }
            || project.Scenes is { Count: > 0 } || project.SingleMeshes is { Count: > 0 }
            ? SearchItemSchema : CurrentSchema;

    [JsonPropertyName("schema")] public int Schema { get; set; } = CurrentSchema;
    [JsonPropertyName("app_version")] public string? AppVersion { get; set; }
    [JsonPropertyName("info")] public ProjectInfo Info { get; set; } = new();
    [JsonPropertyName("authored_against")] public AuthoredAgainst? AuthoredAgainst { get; set; }
    [JsonPropertyName("project_assets")] public List<ProjectAsset> ProjectAssets { get; set; } = new();
    [JsonPropertyName("target_slots")] public List<TargetSlot> TargetSlots { get; set; } = new();
    [JsonPropertyName("edit_definitions")] public List<EditDefinition> EditDefinitions { get; set; } = new();
    [JsonPropertyName("always")] public List<string> Always { get; set; } = new();
    [JsonPropertyName("key_groups")] public List<KeyGroup> KeyGroups { get; set; } = new();

    /// <summary>The game models the mod holds as items, in the order they were added, so the mod reopens with
    /// no search. Null when it holds none, which keeps the manifest as it was before game models existed.</summary>
    [JsonPropertyName("game_models")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<GameModelItem>? GameModels { get; set; }

    /// <summary>The single images the mod holds as items, in the order they were added, so the mod reopens with
    /// no search. Null when it holds none.</summary>
    [JsonPropertyName("single_images")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SingleImageItem>? SingleImages { get; set; }

    /// <summary>The scenes the mod holds as items, in the order they were added, so the mod reopens with no
    /// search. Null when it holds none.</summary>
    [JsonPropertyName("scenes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SceneItem>? Scenes { get; set; }

    /// <summary>The single meshes the mod holds as items, in the order they were added, so the mod reopens with
    /// no search. Null when it holds none.</summary>
    [JsonPropertyName("single_meshes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SingleMeshItem>? SingleMeshes { get; set; }

    /// <summary>The name the item (<paramref name="subject"/>, <paramref name="outfit"/>) is shown by where its
    /// subject is an identity this mod minted for an item the game search found. That identity never reaches
    /// the screen, a build line or a shipped file: the item's name stands in its place. Null for every other
    /// item, whose subject is the character it is shown by.</summary>
    public string? SearchItemName(string subject, string outfit)
    {
        foreach (var model in GameModels ?? Enumerable.Empty<GameModelItem>())
            if (string.Equals(model.Id, subject, StringComparison.OrdinalIgnoreCase)
                && string.Equals(model.Name, outfit, StringComparison.OrdinalIgnoreCase))
                return model.Name;
        foreach (var image in SingleImages ?? Enumerable.Empty<SingleImageItem>())
            if (string.Equals(image.Id, subject, StringComparison.OrdinalIgnoreCase)
                && string.Equals(image.Name, outfit, StringComparison.Ordinal))
                return image.Name;
        foreach (var scene in Scenes ?? Enumerable.Empty<SceneItem>())
            if (string.Equals(scene.Id, subject, StringComparison.OrdinalIgnoreCase)
                && string.Equals(scene.Name, outfit, StringComparison.Ordinal))
                return scene.Name;
        foreach (var mesh in SingleMeshes ?? Enumerable.Empty<SingleMeshItem>())
            if (string.Equals(mesh.Id, subject, StringComparison.OrdinalIgnoreCase)
                && string.Equals(mesh.Name, outfit, StringComparison.Ordinal))
                return mesh.Name;
        return null;
    }

    /// <summary>Whether (<paramref name="subject"/>, <paramref name="outfit"/>) is a single mesh the project
    /// holds, whose one part has a mesh and no renderer.</summary>
    public bool IsSingleMesh(string subject, string outfit) =>
        SingleMeshes?.Any(mesh => mesh is not null
            && string.Equals(mesh.Id, subject, StringComparison.OrdinalIgnoreCase)
            && string.Equals(mesh.Name, outfit, StringComparison.Ordinal)) == true;

    /// <summary>Materialized workspace inventory used to project the existing one-edit-per-part controls.
    /// It carries no edit, visibility, build-inclusion, key or ramp decisions; those are reconstructed
    /// exclusively from <see cref="EditDefinitions"/>, <see cref="Always"/> and
    /// <see cref="KeyGroups"/>.</summary>
    [JsonPropertyName("workspace_index")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthoredWorkspaceIndex? WorkspaceIndex { get; set; }

    /// <summary>The name of this mod's round-trip folder (see <see cref="RoundTripStore"/>). The app gives
    /// it to a mod when the mod opens, and it is saved with the mod's next save, or just before the mod
    /// first hands a file to Blender or an image editor. It names the mod rather than the folder the mod
    /// sits in, so the mod keeps its round trips wherever its folder goes.</summary>
    [JsonPropertyName("round_trip_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RoundTripId { get; set; }

    [JsonIgnore] public string? RootDir { get; set; }

    /// <summary>The app-owned folder this mod's round trips live in, outside <see cref="RootDir"/>. Every
    /// file an outside editor is handed sits here, so renaming the mod folder never moves a file Blender or
    /// an image editor still holds. Not part of the manifest: the app binds it once the mod folder is
    /// known.</summary>
    [JsonIgnore] public string? TransportRoot { get; set; }

    /// <summary>Resolve a workspace-relative path against <see cref="RootDir"/>.</summary>
    public string Resolve(string relative)
    {
        if (RootDir is null)
            throw new InvalidOperationException("project has no RootDir (load or save it first)");
        return Path.GetFullPath(Path.Combine(RootDir, relative));
    }
}

/// <summary>A prefab the game ships that is in no roster tab, held by the mod as an item. Its parts, edits,
/// placements and selection are those of the item whose subject is <see cref="Id"/> and whose outfit is
/// <see cref="Name"/>, the name of the model's root object, which the subject reader reads it by. The game
/// ships distinct models under one name, so the name alone is not the item. The record reaches the model with
/// no search.</summary>
public sealed class GameModelItem
{
    /// <summary>The item's own identity in this mod, minted when it is added and never shown.</summary>
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    /// <summary>The root object's name, as the game names it.</summary>
    [JsonPropertyName("name")] public string Name { get; set; } = "";

    /// <summary>The root object in the game build it was added in.</summary>
    [JsonPropertyName("root")] public GameAssetRef Root { get; set; } = new();

    /// <summary>The logical bundles other than the root's that the model's renderers reach in that build:
    /// their meshes', materials' and textures'. They stand in for the dependency list the catalog does not
    /// give a bundle read directly.</summary>
    [JsonPropertyName("bundles")] public List<string> Bundles { get; set; } = new();
}

/// <summary>An image the game ships that no part of any item binds, held by the mod as an item of one part
/// with one image and no mesh. The item's subject is <see cref="Id"/> and its outfit is <see cref="Name"/>;
/// its one part names no renderer, since there is none. The image is the image by its name, size and format:
/// the game stores some images more than once under one name, and the item covers every such copy.</summary>
public sealed class SingleImageItem
{
    /// <summary>The item's own identity in this mod, minted when it is added and never shown.</summary>
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    /// <summary>The image's name, as the game names it.</summary>
    [JsonPropertyName("name")] public string Name { get; set; } = "";

    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }

    /// <summary>The image's stored format, as the game records it.</summary>
    [JsonPropertyName("format")] public int Format { get; set; }

    /// <summary>Every copy of the image in the game build it was added in.</summary>
    [JsonPropertyName("images")] public List<GameAssetRef> Images { get; set; } = new();
}

/// <summary>A scene the game ships, held by the mod as an item. Its parts are the distinct meshes its renderers
/// draw. Its parts, edits, placements and selection are those of the item whose subject is <see cref="Id"/>
/// and whose outfit is <see cref="Name"/>. The game ships distinct scenes under one name, so the name alone is
/// not the item. The record reaches the scene with no search.</summary>
public sealed class SceneItem
{
    /// <summary>The item's own identity in this mod, minted when it is added and never shown.</summary>
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    /// <summary>The scene's name, as the game names it.</summary>
    [JsonPropertyName("name")] public string Name { get; set; } = "";

    /// <summary>The game build the scene was added in.</summary>
    [JsonPropertyName("game_build")] public string GameBuild { get; set; } = "";

    /// <summary>The logical bundle that holds the scene in that build.</summary>
    [JsonPropertyName("bundle")] public string Bundle { get; set; } = "";

    /// <summary>The other logical bundles the scene's renderers reach in that build: their meshes',
    /// materials' and textures'.</summary>
    [JsonPropertyName("bundles")] public List<string> Bundles { get; set; } = new();
}

/// <summary>A mesh the game ships that is a part of no item, held by the mod as an item of one part: the mesh.
/// It has no materials and no renderer, since nothing the app can read draws it. The item's subject is
/// <see cref="Id"/> and its outfit is <see cref="Name"/>; its one part is named after the mesh.</summary>
public sealed class SingleMeshItem
{
    /// <summary>The item's own identity in this mod, minted when it is added and never shown.</summary>
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    /// <summary>The mesh's name, as the game names it.</summary>
    [JsonPropertyName("name")] public string Name { get; set; } = "";

    /// <summary>How many vertices the mesh holds: with its name, what finds it again after a game update.</summary>
    [JsonPropertyName("vertex_count")] public int VertexCount { get; set; }

    /// <summary>The mesh carries a skin (bone hashes).</summary>
    [JsonPropertyName("skinned")] public bool Skinned { get; set; }

    /// <summary>The mesh object in the game build it was added in.</summary>
    [JsonPropertyName("mesh")] public GameAssetRef Mesh { get; set; } = new();
}

/// <summary>One immutable object in one game build. The name is display metadata; the build, logical
/// bundle and path id are its identity.</summary>
public sealed class GameAssetRef
{
    [JsonPropertyName("game_build")] public string GameBuild { get; set; } = "";
    [JsonPropertyName("logical_bundle")] public string LogicalBundle { get; set; } = "";
    [JsonPropertyName("path_id")] public long PathId { get; set; }
    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    /// <summary>Which serialized file of the bundle holds the object, where it is not the first. A bundle can
    /// hold several, and a path id names an object only inside its own file. Absent means the first.</summary>
    [JsonPropertyName("file")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int File { get; set; }
}

public enum ProjectAssetKind
{
    Unknown,
    Geometry,
    Picture,
    Ramp,
    StructuredValue,
}

/// <summary>An authored file or structured value owned by the project. Lineage explains where it came
/// from and never selects a target slot.</summary>
public sealed class ProjectAsset
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("kind")] public ProjectAssetKind Kind { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("file")] public string File { get; set; } = "";
    [JsonPropertyName("source")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectAssetSource? Source { get; set; }
    [JsonPropertyName("value")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectAssetValue? Value { get; set; }
    /// <summary>Geometry only: the scene-rest uprighting the file is baked by (<see cref="Mesh.RestBake"/>,
    /// 16 floats), recorded from the session file the Blender return came back through. Absent where
    /// nothing was recorded — a converted 0.3.x project states the space on its workspace record instead,
    /// and a return taken before this field existed is bind-space geometry.</summary>
    [JsonPropertyName("baked_rest")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<float>? BakedRest { get; set; }
    /// <summary>Geometry only: the centre a part the game starts hidden was moved by so it opened centred
    /// in Blender (<see cref="Workbench.HiddenPart"/>, 3 floats, applied after <see cref="BakedRest"/>),
    /// recorded from the session file the return came back through. Absent on geometry left where it was
    /// modelled. Kept apart from the rest: a rest record refuses a translation.</summary>
    [JsonPropertyName("shift")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<float>? Shift { get; set; }
    /// <summary>Geometry only: true on geometry returned from a Blender session in which parts the game
    /// starts hidden opened centred, whether or not its own part is one. Its build carries a bone to or from
    /// a hidden part by where that part showed; geometry without it was authored before, and builds as it
    /// did then (<see cref="Mesh.BindReference.For"/>). Written only when true.</summary>
    [JsonPropertyName("hidden_centred")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HiddenCentred { get; set; }
    /// <summary>Picture only: the SHA-256 of the file's bytes as this app wrote them, so a build can tell a
    /// file changed outside the app (<see cref="PictureContent"/>). Absent on a picture whose file was not in
    /// the mod folder when the mod was opened.</summary>
    [JsonPropertyName("content_sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContentSha256 { get; set; }
}

/// <summary>A narrow semantic authored value. The semantic is the portable identity; a backend-specific
/// register or offset is never persisted here.</summary>
public sealed class ProjectAssetValue
{
    [JsonPropertyName("semantic")] public string Semantic { get; set; } = "";
    [JsonPropertyName("value")] public string Value { get; set; } = "";
}

/// <summary>Optional provenance for a project asset. Exactly one member is populated when present.</summary>
public sealed class ProjectAssetSource
{
    [JsonPropertyName("game_asset")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameAssetRef? GameAsset { get; set; }

    [JsonPropertyName("project_asset_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectAssetId { get; set; }
}

/// <summary>The cross-build structural identity of one logical renderer/part.</summary>
public sealed class TargetPart
{
    [JsonPropertyName("subject")] public string Subject { get; set; } = "";
    [JsonPropertyName("outfit")] public string Outfit { get; set; } = "";
    [JsonPropertyName("renderer_slot")] public string RendererSlot { get; set; } = "";

    public bool SameAs(TargetPart? other) => other is not null
        && string.Equals(Subject, other.Subject, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Outfit, other.Outfit, StringComparison.OrdinalIgnoreCase)
        && string.Equals(RendererSlot, other.RendererSlot, StringComparison.OrdinalIgnoreCase);

    internal string Key => $"{Subject}\u001f{Outfit}\u001f{RendererSlot}";
}

public enum TargetInputKind
{
    Unknown,
    Geometry,
    BaseColor,
    Normal,
    Rmo,
    RmoAlpha,
    Ramp,
    Visibility,
    MaterialValue,
    /// <summary>The shader's effect overlay (<c>_BlendTex</c>): the hair specular band, the face
    /// blush/expression tint. An ordinary picture slot, authored and shipped the way base
    /// colour/normal/RMO are.</summary>
    Blend,
    /// <summary>An ordinary texture binding with no known special semantics. The exact shader property is
    /// the slot identity; this coarse value says only that the binding takes an ordinary picture.</summary>
    Texture,
    /// <summary>The one image of a part that has no mesh (<see cref="SingleImageItem"/>). The slot names the
    /// image itself (<see cref="TargetSlot.Image"/>) and no renderer, mesh, material or shader property.</summary>
    Image,
}

/// <summary>Whether a slot belongs to the installed game object or to geometry created by this edit.
/// Replacement submeshes own their material inputs; stock texture and ramp choices address game slots.</summary>
public enum TargetSlotDomain
{
    Game,
    EditOutput,
}

/// <summary>An exact place a value can be bound. Structural fields are the cross-build rejoin route;
/// embedded game references pin the objects selected in the build where that route was resolved.</summary>
public sealed class TargetSlot
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    /// <summary>Pre-transpose filing metadata retained for input compatibility only. Domain and the
    /// structural route, never this value, determine what a slot is and whether two slots correspond.</summary>
    [JsonPropertyName("owner_edit_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OwnerEditId { get; set; }
    [JsonPropertyName("part")] public TargetPart Part { get; set; } = new();
    [JsonPropertyName("tier")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tier { get; set; }
    [JsonPropertyName("submesh_index")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SubmeshIndex { get; set; }
    [JsonPropertyName("material_slot_index")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaterialSlotIndex { get; set; }
    [JsonPropertyName("input")] public TargetInputKind Input { get; set; }
    /// <summary>The material's exact shader-property name for a texture binding. Optional only for
    /// compatibility with schema-2 rows written before texture slots carried their property; every newly
    /// resolved texture slot records it. Presentation tables may label this value but never enumerate by
    /// them.</summary>
    [JsonPropertyName("shader_property")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShaderProperty { get; set; }
    [JsonPropertyName("domain")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public TargetSlotDomain Domain { get; set; }
    [JsonPropertyName("semantic")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Semantic { get; set; }
    /// <summary>The renderer the slot's part draws with. An image slot's part and a single mesh's part have
    /// none: an empty one stands here in memory and is never written.</summary>
    [JsonIgnore] public GameAssetRef Renderer { get; set; } = new();

    [JsonPropertyName("renderer")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameAssetRef? RendererRecord
    {
        get => Input == TargetInputKind.Image
            || (Renderer.LogicalBundle.Length == 0 && Renderer.PathId == 0) ? null : Renderer;
        set => Renderer = value ?? new GameAssetRef();
    }
    [JsonPropertyName("mesh")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameAssetRef? Mesh { get; set; }
    [JsonPropertyName("material")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameAssetRef? Material { get; set; }

    /// <summary>The image an <see cref="TargetInputKind.Image"/> slot binds, in the game build the slot was
    /// resolved in: the first copy of its item's image. Null on every other slot.</summary>
    [JsonPropertyName("image")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameAssetRef? Image { get; set; }

    /// <summary>The current install's index count at this material position. Derived during re-anchoring,
    /// never authored or persisted; zero proves that the game submits no carrier geometry here.</summary>
    [JsonIgnore] public int? DrawIndexCount { get; set; }

    /// <summary>The current install's complete material draw shape on the lod0 geometry anchor. Runtime
    /// evidence used to fold replacement submeshes onto installed material positions; never authored or
    /// persisted.</summary>
    [JsonIgnore] public IReadOnlyList<int>? MaterialIndexCounts { get; set; }

    /// <summary>Whether the current install still binds this material property. Null means the part has not
    /// been re-anchored in this process; false preserves a stale authored route for diagnostics/build repair
    /// while keeping it out of the current card inventory. Never persisted.</summary>
    [JsonIgnore] public bool? MaterialBindingPresent { get; set; }

    /// <summary>Whether two slots address the same place: the cross-build structural route, the domain and
    /// the material-value semantic. Transient filing metadata is deliberately not asked. This is the
    /// identity a command asking "does the project already know this slot" wants.</summary>
    public bool SameRoute(TargetSlot? other) => other is not null
        && Part.SameAs(other.Part)
        && string.Equals(Tier, other.Tier, StringComparison.OrdinalIgnoreCase)
        && SubmeshIndex == other.SubmeshIndex
        && MaterialSlotIndex == other.MaterialSlotIndex
        && Input == other.Input
        && Domain == other.Domain
        // A missing property is the legacy spelling of a known input. It is a wildcard only during
        // re-anchoring, where EnsurePartSlots immediately enriches it from the installed binding. A generic
        // Texture can never take this arm because validation requires its property.
        && (string.IsNullOrWhiteSpace(ShaderProperty)
            || string.IsNullOrWhiteSpace(other.ShaderProperty)
            || string.Equals(ShaderProperty, other.ShaderProperty, StringComparison.Ordinal))
        && string.Equals(Semantic, other.Semantic, StringComparison.Ordinal);
}

public enum BindingKind
{
    Unknown,
    TargetGameValue,
    ProjectAsset,
    SourceSlot,
    InheritedLiveCarrier,
    Neutral,
    Hidden,
}

/// <summary>An exact game slot when <see cref="EditDefinitionId"/> is absent, or a slot owned by the
/// named edit definition when it is present.</summary>
public sealed class BindingSourceSlot
{
    [JsonPropertyName("slot_id")] public string SlotId { get; set; } = "";
    [JsonPropertyName("edit_definition_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EditDefinitionId { get; set; }
}

/// <summary>One explicit request for one slot. Unsupported, unresolved and conflict are resolver
/// verdicts and are deliberately not binding kinds.</summary>
public sealed class Binding
{
    [JsonPropertyName("slot_id")] public string SlotId { get; set; } = "";
    [JsonPropertyName("kind")] public BindingKind Kind { get; set; }
    [JsonPropertyName("project_asset_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectAssetId { get; set; }
    [JsonPropertyName("source_slot")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BindingSourceSlot? SourceSlot { get; set; }
}

public enum EditDefinitionKind
{
    Content,
    Hide,
}

/// <summary>One named, project-owned answer for one logical renderer/part. Hide is a first-class
/// alternative so it can coexist with content edits and later participate in the same option cycle.</summary>
public sealed class EditDefinition
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public EditDefinitionKind Kind { get; set; }
    [JsonPropertyName("target")] public TargetPart Target { get; set; } = new();
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("return_warning")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReturnWarning { get; set; }
    [JsonPropertyName("bindings")] public List<Binding> Bindings { get; set; } = new();
    [JsonPropertyName("disabled_material_effects")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DisabledMaterialEffect>? DisabledMaterialEffects { get; set; }
    [JsonPropertyName("copied_material_shading")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CopiedMaterialShading>? CopiedMaterialShading { get; set; }
}

/// <summary>An authored off switch. Numeric bindings remain intact while this switch is off.</summary>
public sealed record DisabledMaterialEffect(
    [property: JsonPropertyName("material_slot_index")] int MaterialSlotIndex,
    [property: JsonPropertyName("effect_id")] string EffectId);

/// <summary>Where one material position's shading was copied from. Provenance only: the copied
/// numbers are the edit's own values, never a live link to the source.</summary>
public sealed record CopiedMaterialShading(
    [property: JsonPropertyName("material_slot_index")] int MaterialSlotIndex,
    [property: JsonPropertyName("source_part")] TargetPart SourcePart,
    [property: JsonPropertyName("source_material_slot_index")] int SourceMaterialSlotIndex,
    [property: JsonPropertyName("source_material_name")] string SourceMaterialName);

/// <summary>One runtime key and the ordered states it cycles through. A missing key is valid authored intent
/// but cannot build until the card is assigned one.</summary>
public sealed class KeyGroup
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; set; }
    [JsonPropertyName("label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; set; }
    [JsonPropertyName("states")] public List<KeyGroupState> States { get; set; } = new();

    /// <summary>Whether the group's position survives a game restart. Opt-in: false is the per-session
    /// reset every group had before the choice existed, and a manifest that names it not means false.</summary>
    [JsonPropertyName("persist")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Persist { get; set; }
}

/// <summary>One stable, ordered position of a key group's cycle. Absence means the game's own draw.</summary>
public sealed class KeyGroupState
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; set; }
    [JsonPropertyName("active_edit_ids")] public List<string> ActiveEditIds { get; set; } = new();

    /// <summary>A key that puts the group straight into this state from any other, or null for none. It
    /// differs from its own group's key and from the group's other shortcuts. It may match another group's
    /// key or shortcut, or the whole-mod key, and then one press does both.</summary>
    [JsonPropertyName("shortcut")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Shortcut { get; set; }
}

/// <summary>Non-authoritative materialization metadata needed by the current Edit surface. Authored
/// decisions are deliberately absent, so this index cannot become a second project model.</summary>
public sealed class AuthoredWorkspaceIndex
{
    [JsonPropertyName("selection")] public List<SelectionEntry> Selection { get; set; } = new();
    [JsonPropertyName("records")] public List<AuthoredWorkspaceRecord> Records { get; set; } = new();

    /// <summary>The earlier schema-2 workspace cache. It is accepted only while deserializing an older
    /// manifest, normalized into <see cref="Records"/>, and cleared before validation or serialization.</summary>
    [JsonPropertyName("targets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ProjectTarget>? LegacyTargets { get; set; }

}

/// <summary>One materialized workspace artifact addressed by structural part, exact game object and,
/// where the authored model already has it, exact slot id. It carries cache/baseline facts only; edit
/// selection, bindings, fan-out users and edited state are deliberately absent.</summary>
public sealed class AuthoredWorkspaceRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("kind")] public ProjectAssetKind Kind { get; set; }
    [JsonPropertyName("part")] public TargetPart Part { get; set; } = new();
    [JsonPropertyName("game_asset")] public GameAssetRef GameAsset { get; set; } = new();
    [JsonPropertyName("slot_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SlotId { get; set; }
    [JsonPropertyName("project_file")] public string ProjectFile { get; set; } = "";
    [JsonPropertyName("baseline_file")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BaselineFile { get; set; }
    [JsonPropertyName("original_vertices")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OriginalVertices { get; set; }
    [JsonPropertyName("lod_slots")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Export.LodSlot>? LodSlots { get; set; }
    [JsonPropertyName("baked_rest")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<float>? BakedRest { get; set; }
    [JsonPropertyName("source")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; set; }
}

internal static class AuthoredWorkspaceNormalizer
{
    internal static void Normalize(AuthoredProject project)
    {
        foreach (var edit in project.EditDefinitions ?? new List<EditDefinition>())
        {
            if (edit?.DisabledMaterialEffects is { Count: 0 }) edit.DisabledMaterialEffects = null;
            if (edit?.CopiedMaterialShading is { Count: 0 }) edit.CopiedMaterialShading = null;
        }
        if (project.GameModels is { Count: 0 }) project.GameModels = null;
        if (project.SingleImages is { Count: 0 }) project.SingleImages = null;
        if (project.Scenes is { Count: 0 }) project.Scenes = null;
        if (project.SingleMeshes is { Count: 0 }) project.SingleMeshes = null;
        var index = project.WorkspaceIndex;
        if (index?.LegacyTargets is not { } legacy) return;

        index.Records ??= new List<AuthoredWorkspaceRecord>();
        int next = 1;
        var taken = index.Records.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var target in legacy)
            foreach (var candidate in Candidates(project, target))
            {
                if (index.Records.Any(record => SameRecord(record, candidate))) continue;
                while (!taken.Add(candidate.Id = $"workspace-{next++:D4}")) { }
                index.Records.Add(candidate);
            }
        index.LegacyTargets = null;
    }

    private static IEnumerable<AuthoredWorkspaceRecord> Candidates(AuthoredProject project,
        ProjectTarget target)
    {
        if (!AuthoredProjectValidator.IsProjectRelativeFile(target.ReplaceFile)) yield break;
        bool geometry = string.Equals(target.AssetType, "Mesh", StringComparison.OrdinalIgnoreCase);
        var slots = project.TargetSlots.Where(slot => geometry
                ? slot.Input == TargetInputKind.Geometry && MatchesPart(target, slot.Part)
                : slot.Input is TargetInputKind.BaseColor or TargetInputKind.Normal or TargetInputKind.Rmo
                    or TargetInputKind.Blend or TargetInputKind.Ramp or TargetInputKind.Texture)
            .ToDictionary(slot => slot.Id, StringComparer.Ordinal);
        var assets = project.ProjectAssets.ToDictionary(asset => asset.Id, StringComparer.Ordinal);
        var bound = project.EditDefinitions.SelectMany(edit => edit.Bindings)
            .Where(binding => slots.ContainsKey(binding.SlotId) && binding.ProjectAssetId is not null
                && assets.TryGetValue(binding.ProjectAssetId, out var asset)
                && SameFile(asset.File, target.ReplaceFile)
                && asset.Source?.GameAsset is not null)
            .Select(binding => (Slot: slots[binding.SlotId],
                Game: assets[binding.ProjectAssetId!].Source!.GameAsset!))
            .Where(value => geometry || MatchesLegacyTarget(target, value.Game))
            .DistinctBy(value => (value.Slot.Id, GameKey(value.Game))).ToList();

        if (geometry)
        {
            var slot = slots.Values.OrderBy(value => value.Tier is null
                    || string.Equals(value.Tier, "lod0", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(value => value.Id, StringComparer.Ordinal).FirstOrDefault();
            if (slot?.Mesh is not null)
                yield return Record(target, slot.Part, slot.Mesh, slot.Id, ProjectAssetKind.Geometry);
            yield break;
        }

        foreach (var value in bound)
            yield return Record(target, value.Slot.Part, value.Game, value.Slot.Id,
                target.ObjectName.Contains("ramp", StringComparison.OrdinalIgnoreCase)
                    ? ProjectAssetKind.Ramp : ProjectAssetKind.Picture);

        if (bound.Count > 0) yield break;
        if (target.PathId is not { } pathId || pathId == 0 || string.IsNullOrWhiteSpace(target.Bundle))
            yield break;
        string build = project.TargetSlots.Select(slot => slot.Renderer.GameBuild)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            ?? project.AuthoredAgainst?.CatalogVersion ?? "legacy-schema-2";
        IEnumerable<string> users = target.Users is { Count: > 0 }
            ? target.Users : new[] { target.ObjectName };
        foreach (string user in users)
            yield return Record(target, new TargetPart
            {
                Subject = target.SubjectCharacter ?? project.Info.Character ?? "legacy",
                Outfit = target.SubjectOutfit ?? project.Info.Outfit ?? "legacy",
                RendererSlot = user,
            }, new GameAssetRef
            {
                GameBuild = build,
                LogicalBundle = target.Bundle,
                PathId = pathId,
                Name = target.ObjectName,
            }, null, ProjectAssetKind.Picture);
    }

    private static AuthoredWorkspaceRecord Record(ProjectTarget source, TargetPart part,
        GameAssetRef game, string? slotId, ProjectAssetKind kind) => new()
    {
        Kind = kind,
        Part = Clone(part),
        GameAsset = Clone(game),
        SlotId = slotId,
        ProjectFile = NormalizeFile(source.ReplaceFile),
        BaselineFile = AuthoredProjectValidator.IsProjectRelativeFile(source.OriginalFile)
            ? NormalizeFile(source.OriginalFile!) : null,
        OriginalVertices = source.OriginalVerts,
        LodSlots = source.LodSlots?.Select(slot => new Export.LodSlot
        {
            ObjectName = slot.ObjectName, Bundle = slot.Bundle, PathId = slot.PathId,
        }).ToList(),
        BakedRest = source.BakedRest?.ToList(),
        Source = source.Source,
    };

    private static bool MatchesPart(ProjectTarget target, TargetPart part) =>
        (string.IsNullOrWhiteSpace(target.SubjectCharacter)
            || string.Equals(target.SubjectCharacter, part.Subject, StringComparison.OrdinalIgnoreCase))
        && (string.IsNullOrWhiteSpace(target.SubjectOutfit)
            || string.Equals(target.SubjectOutfit, part.Outfit, StringComparison.OrdinalIgnoreCase))
        && string.Equals(target.ObjectName, part.RendererSlot, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesLegacyTarget(ProjectTarget target, GameAssetRef game) =>
        (target.PathId is null || target.PathId == game.PathId)
        && (string.IsNullOrWhiteSpace(target.Bundle)
            || string.Equals(target.Bundle, game.LogicalBundle, StringComparison.OrdinalIgnoreCase))
        && (string.IsNullOrWhiteSpace(target.ObjectName)
            || string.Equals(target.ObjectName, game.Name, StringComparison.OrdinalIgnoreCase));

    private static bool SameRecord(AuthoredWorkspaceRecord left, AuthoredWorkspaceRecord right) =>
        left.Part.SameAs(right.Part)
        && left.Kind == right.Kind
        && string.Equals(left.SlotId, right.SlotId, StringComparison.Ordinal)
        && string.Equals(GameKey(left.GameAsset), GameKey(right.GameAsset), StringComparison.Ordinal)
        && SameFile(left.ProjectFile, right.ProjectFile);

    private static bool SameFile(string left, string right) => string.Equals(NormalizeFile(left),
        NormalizeFile(right), StringComparison.OrdinalIgnoreCase);
    private static string NormalizeFile(string file) => file.Replace('\\', '/');
    private static string GameKey(GameAssetRef value) =>
        $"{value.GameBuild}\u001f{value.LogicalBundle}\u001f{value.PathId}";
    private static TargetPart Clone(TargetPart source) => new()
    {
        Subject = source.Subject, Outfit = source.Outfit, RendererSlot = source.RendererSlot,
    };
    private static GameAssetRef Clone(GameAssetRef source) => new()
    {
        GameBuild = source.GameBuild, LogicalBundle = source.LogicalBundle,
        PathId = source.PathId, Name = source.Name, File = source.File,
    };
}

/// <summary>Structural validation for authored intent. It rejects ambiguous identity and
/// malformed references before resolution can mistake them for a capability result.</summary>
public static class AuthoredProjectValidator
{
    public static IReadOnlyList<string> Errors(AuthoredProject project)
    {
        var errors = new List<string>();
        if (project.Schema != AuthoredProject.SchemaFor(project))
            errors.Add($"schema must be {AuthoredProject.SchemaFor(project)}");
        if (project.Info is null) errors.Add("info is required");
        if (project.Always is null) errors.Add("always list is required");

        var projectAssets = project.ProjectAssets ?? new List<ProjectAsset>();
        var targetSlots = project.TargetSlots ?? new List<TargetSlot>();
        var editDefinitions = project.EditDefinitions ?? new List<EditDefinition>();
        var assets = Unique(project.ProjectAssets, a => a.Id, "project asset", errors);
        var slots = Unique(project.TargetSlots, s => s.Id, "target slot", errors);
        var edits = Unique(project.EditDefinitions, e => e.Id, "edit definition", errors);

        if (project.WorkspaceIndex is { } workspace)
        {
            if (workspace.LegacyTargets is not null)
                errors.Add("workspace index still contains legacy targets");
            var records = Unique(workspace.Records, record => record.Id, "workspace record", errors);
            foreach (var record in (workspace.Records ?? new List<AuthoredWorkspaceRecord>())
                         .Where(record => record is not null))
            {
                string at = $"workspace record '{record.Id}'";
                if (record.Kind is not (ProjectAssetKind.Geometry or ProjectAssetKind.Picture
                    or ProjectAssetKind.Ramp)) errors.Add($"{at} has unsupported kind {record.Kind}");
                ValidatePart(record.Part, at, errors);
                ValidateGameRef(record.GameAsset, $"{at} game asset", errors);
                if (!IsProjectRelativeFile(record.ProjectFile)) errors.Add($"{at} has an invalid project file");
                if (record.BaselineFile is not null && !IsProjectRelativeFile(record.BaselineFile))
                    errors.Add($"{at} has an invalid baseline file");
                if (record.SlotId is { } slotId)
                {
                    if (!slots.TryGetValue(slotId, out var slot))
                        errors.Add($"{at} names missing target slot '{slotId}'");
                    else if (!slot.Part.SameAs(record.Part))
                        errors.Add($"{at} names a slot on another part");
                }
            }
        }

        foreach (var asset in projectAssets.Where(a => a is not null))
        {
            string at = $"project asset '{asset.Id}'";
            if (asset.Kind == ProjectAssetKind.Unknown) errors.Add($"{at} has no kind");
            if (string.IsNullOrWhiteSpace(asset.Label)) errors.Add($"{at} has no label");
            if (!IsProjectRelativeFile(asset.File)) errors.Add($"{at} has an invalid project file");
            if (asset.Kind == ProjectAssetKind.StructuredValue)
            {
                if (asset.Value is null || string.IsNullOrWhiteSpace(asset.Value.Semantic)
                    || string.IsNullOrWhiteSpace(asset.Value.Value))
                    errors.Add($"{at} has no semantic structured value");
            }
            else if (asset.Value is not null)
                errors.Add($"{at} carries a structured value for {asset.Kind}");
            if (asset.ContentSha256 is { } content)
            {
                if (asset.Kind != ProjectAssetKind.Picture)
                    errors.Add($"{at} carries a content record for {asset.Kind}");
                else if (!PictureContent.IsRecord(content))
                    errors.Add($"{at} has a malformed content record");
            }
            if (asset.Source is not null)
            {
                int sources = (asset.Source.GameAsset is null ? 0 : 1)
                    + (string.IsNullOrWhiteSpace(asset.Source.ProjectAssetId) ? 0 : 1);
                if (sources != 1) errors.Add($"{at} lineage must name exactly one source");
                if (asset.Source.GameAsset is not null)
                    ValidateGameRef(asset.Source.GameAsset, $"{at} source", errors);
                if (asset.Source.ProjectAssetId is { } sourceId && !assets.ContainsKey(sourceId))
                    errors.Add($"{at} names missing source project asset '{sourceId}'");
                if (string.Equals(asset.Id, asset.Source.ProjectAssetId, StringComparison.Ordinal))
                    errors.Add($"{at} cannot be its own source");
            }
        }
        ValidateLineageCycles(projectAssets, assets, errors);

        foreach (var slot in targetSlots.Where(s => s is not null))
        {
            string at = $"target slot '{slot.Id}'";
            ValidatePart(slot.Part, at, errors, IsSingleImagePart(project, slot.Part));
            if (slot.Input == TargetInputKind.Unknown) errors.Add($"{at} has no input kind");
            if (slot.Input == TargetInputKind.Texture && string.IsNullOrWhiteSpace(slot.ShaderProperty))
                errors.Add($"{at} has no shader property");
            if (!Enum.IsDefined(slot.Domain)) errors.Add($"{at} has an unknown domain");
            if (slot.Domain == TargetSlotDomain.EditOutput && slot.Material is not null)
                errors.Add($"{at} edit-output slot carries a game material reference");
            if (slot.SubmeshIndex < 0) errors.Add($"{at} has a negative submesh index");
            if (slot.MaterialSlotIndex < 0) errors.Add($"{at} has a negative material-slot index");
            if (slot.Input == TargetInputKind.MaterialValue && string.IsNullOrWhiteSpace(slot.Semantic))
                errors.Add($"{at} has no material-value semantic");
            if (slot.Input != TargetInputKind.MaterialValue && slot.Semantic is not null)
                errors.Add($"{at} carries a semantic for a non-material input");
            if (slot.Input == TargetInputKind.Image)
            {
                if (slot.Domain != TargetSlotDomain.Game || slot.Mesh is not null || slot.Material is not null
                    || slot.ShaderProperty is not null || slot.SubmeshIndex is not null
                    || slot.MaterialSlotIndex is not null)
                    errors.Add($"{at} image slot names something other than its image");
                if (!IsSingleImagePart(project, slot.Part)) errors.Add($"{at} image slot is not on a single image");
                ValidateGameRef(slot.Image, $"{at} image", errors);
                continue;
            }
            if (slot.Image is not null) errors.Add($"{at} names an image but is not an image slot");
            // a single mesh's one part has a mesh and no renderer, and names none
            if (slot.Part is { } owner && project.IsSingleMesh(owner.Subject, owner.Outfit))
            {
                if (slot.Renderer.LogicalBundle.Length > 0 || slot.Renderer.PathId != 0)
                    errors.Add($"{at} names a renderer on a single mesh");
            }
            else ValidateGameRef(slot.Renderer, $"{at} renderer", errors);
            if (slot.Input == TargetInputKind.Geometry && slot.Mesh is null)
                errors.Add($"{at} has no exact mesh reference");
            if (slot.Mesh is not null) ValidateGameRef(slot.Mesh, $"{at} mesh", errors);
            if (NeedsMaterial(slot.Input) && slot.Domain == TargetSlotDomain.Game && slot.Material is null)
                errors.Add($"{at} has no exact material reference");
            if (slot.Material is not null) ValidateGameRef(slot.Material, $"{at} material", errors);
        }

        // Duplicate structural routes are valid across different edits, but one edit cannot answer the same
        // place twice.
        foreach (var edit in editDefinitions.Where(e => e is not null))
        {
            string at = $"edit definition '{edit.Id}'";
            ValidatePart(edit.Target, at, errors, IsSingleImagePart(project, edit.Target));
            if (string.IsNullOrWhiteSpace(edit.Label)) errors.Add($"{at} has no label");
            if (edit.DisabledMaterialEffects is { } disabledEffects)
            {
                if (edit.Kind != EditDefinitionKind.Content && disabledEffects.Count > 0)
                    errors.Add($"{at} cannot disable material effects on a hide edit");
                var effectRoutes = new HashSet<(int, string)>();
                foreach (var effect in disabledEffects)
                {
                    if (effect is null)
                    {
                        errors.Add($"{at} has an empty material effect");
                        continue;
                    }
                    if (effect.MaterialSlotIndex < 0)
                        errors.Add($"{at} has a negative effect material-slot index");
                    if (MaterialEffectCatalog.Definition(effect.EffectId) is null)
                        errors.Add($"{at} cannot disable material effect '{effect.EffectId}'");
                    if (!effectRoutes.Add((effect.MaterialSlotIndex, effect.EffectId)))
                        errors.Add($"{at} disables material effect '{effect.EffectId}' more than once");
                }
            }
            if (edit.CopiedMaterialShading is { } copies)
            {
                var copiedPositions = new HashSet<int>();
                foreach (var copy in copies)
                {
                    if (copy is null)
                    {
                        errors.Add($"{at} has an empty shading copy record");
                        continue;
                    }
                    if (copy.MaterialSlotIndex < 0 || copy.SourceMaterialSlotIndex < 0)
                        errors.Add($"{at} has a negative shading copy material-slot index");
                    if (copy.SourcePart is null) errors.Add($"{at} has a shading copy with no source part");
                    else ValidatePart(copy.SourcePart, $"{at} shading copy source", errors);
                    if (!copiedPositions.Add(copy.MaterialSlotIndex))
                        errors.Add($"{at} records more than one shading copy for material {copy.MaterialSlotIndex}");
                }
            }
            var bound = new HashSet<string>(StringComparer.Ordinal);
            var bindings = (edit.Bindings ?? new List<Binding>()).Where(b => b is not null).ToList();
            foreach (var binding in bindings)
            {
                string bat = $"{at} binding '{binding.SlotId}'";
                if (string.IsNullOrWhiteSpace(binding.SlotId))
                {
                    errors.Add($"{at} has a binding with no slot id");
                    continue;
                }
                if (!bound.Add(binding.SlotId)) errors.Add($"{at} binds slot '{binding.SlotId}' more than once");
                if (!slots.TryGetValue(binding.SlotId, out var slot))
                {
                    errors.Add($"{bat} names a missing target slot");
                    continue;
                }
                if (slot.Part is null || !slot.Part.SameAs(edit.Target)) errors.Add($"{bat} targets another part");
                ValidateBinding(binding, slot, assets, slots, edits, bat, errors);
            }

            var boundSlots = bindings.Where(binding => slots.ContainsKey(binding.SlotId))
                .Select(binding => slots[binding.SlotId]).ToList();
            for (int i = 0; i < boundSlots.Count; i++)
                for (int j = i + 1; j < boundSlots.Count; j++)
                    if (boundSlots[i].SameRoute(boundSlots[j]))
                        errors.Add($"{at} binds the same route through slots '{boundSlots[i].Id}' and "
                            + $"'{boundSlots[j].Id}'");

            bool hide = edit.Kind == EditDefinitionKind.Hide;
            if (hide)
            {
                var hidden = bindings.Where(binding => slots.TryGetValue(binding.SlotId, out var slot)
                    && slot.Input == TargetInputKind.Visibility && binding.Kind == BindingKind.Hidden).ToList();
                if (bindings.Count != 1 || hidden.Count != 1)
                    errors.Add($"{at} hide edit must contain exactly one hidden visibility binding");
            }
            // A content edit binds geometry, pictures, ramp and material values, never visibility: whether a
            // part draws at all is a hide's one answer, so a content edit may not reach a visibility slot
            // with any binding, and is not owed one either.
            else if (bindings.Any(binding => slots.TryGetValue(binding.SlotId, out var slot)
                         && slot.Input == TargetInputKind.Visibility))
                errors.Add($"{at} binds a visibility slot but is not a hide edit");

            if (bindings.Count == 0) errors.Add($"{at} has no target slots");
            if (!hide)
            {
                var requiredRoutes = new List<TargetSlot>();
                foreach (var slot in targetSlots.Where(slot => slot is not null
                             && slot.Part.SameAs(edit.Target) && slot.Domain == TargetSlotDomain.Game
                             && slot.Input != TargetInputKind.Visibility))
                    if (!requiredRoutes.Any(route => route.SameRoute(slot))) requiredRoutes.Add(slot);
                foreach (var route in requiredRoutes.Where(route =>
                             !boundSlots.Any(slot => slot.SameRoute(route))))
                    errors.Add($"{at} has no binding for target route represented by slot '{route.Id}'");
            }
        }

        ValidatePlacements(project.Always, edits, "always", contentLimit: false, errors);
        ValidateKeyGroups(project, edits, errors);
        ValidateGameModels(project.GameModels, errors);
        ValidateSingleImages(project.SingleImages, errors);
        ValidateScenes(project.Scenes, errors);
        ValidateSingleMeshes(project.SingleMeshes, errors);

        return errors;
    }

    /// <summary>Non-blocking authored observations. Build surfaces carry these beside the settled plan.</summary>
    public static IReadOnlyList<string> Warnings(AuthoredProject project)
    {
        var warnings = new List<string>();
        foreach (var group in (project.KeyGroups ?? new List<KeyGroup>()).Where(group => group is not null))
        {
            var states = (group.States ?? new List<KeyGroupState>()).Where(state => state is not null).ToList();
            if (states.Count < 2) continue;
            string signature = StateSignature(states[0]);
            if (states.Skip(1).All(state => string.Equals(signature, StateSignature(state),
                    StringComparison.Ordinal)))
                warnings.Add(CoreStrings.PlanGroupSwitchesNothing(PlacementNames.Group(group)));
        }
        return warnings;
    }

    private static void ValidateKeyGroups(AuthoredProject project,
        IReadOnlyDictionary<string, EditDefinition> edits, List<string> errors)
    {
        Unique(project.KeyGroups, g => g.Id, "key group", errors);
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var group in (project.KeyGroups ?? new List<KeyGroup>()).Where(g => g is not null))
        {
            string at = $"key group '{group.Id}'";
            if (group.Key is { } key)
            {
                if (ModKeys.Normalize(key) is not { } normalized
                    || !string.Equals(normalized, key, StringComparison.Ordinal))
                    errors.Add($"{at} has an invalid key");
                else if (!keys.TryAdd(normalized, group.Id))
                    errors.Add($"{at} shares key '{normalized}' with key group '{keys[normalized]}'");
            }

            var states = (group.States ?? new List<KeyGroupState>()).Where(s => s is not null).ToList();
            if (states.Count < 2)
                errors.Add($"{at} has fewer than two states; delete the group instead");
            var stateIds = new HashSet<string>(StringComparer.Ordinal);
            var shortcuts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < states.Count; i++)
            {
                string sat = $"{at} state {i}";
                if (string.IsNullOrWhiteSpace(states[i].Id)) errors.Add($"{sat} has no id");
                else if (!stateIds.Add(states[i].Id))
                    errors.Add($"{at} has duplicate state id '{states[i].Id}'");
                ValidatePlacements(states[i].ActiveEditIds, edits, sat, contentLimit: true, errors);
                if (states[i].Shortcut is not { } shortcut) continue;
                if (ModKeys.Normalize(shortcut) is not { } normal
                    || !string.Equals(normal, shortcut, StringComparison.Ordinal))
                    errors.Add($"{sat} has an invalid shortcut");
                else if (ModKeys.SameKey(group.Key, normal))
                    errors.Add($"{sat} has its group's own key '{normal}' as its shortcut");
                else if (!shortcuts.TryAdd(normal, i))
                    errors.Add($"{sat} shares shortcut '{normal}' with state {shortcuts[normal]}");
            }
        }
    }

    private static void ValidatePlacements(IReadOnlyList<string>? placements,
        IReadOnlyDictionary<string, EditDefinition> edits, string at, bool contentLimit,
        List<string> errors)
    {
        if (placements is null)
        {
            errors.Add($"{at} has no active-edit list");
            return;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var content = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? editId in placements)
        {
            if (string.IsNullOrWhiteSpace(editId))
            {
                errors.Add($"{at} has a placement with no edit id");
                continue;
            }
            if (!seen.Add(editId)) errors.Add($"{at} places edit definition '{editId}' more than once");
            if (!edits.TryGetValue(editId, out var edit))
            {
                errors.Add($"{at} names missing edit definition '{editId}'");
                continue;
            }
            if (!contentLimit || edit.Kind != EditDefinitionKind.Content || edit.Target is null) continue;
            if (content.TryGetValue(edit.Target.Key, out string? other))
                errors.Add($"{at} places content edits '{other}' and '{edit.Id}' for part "
                    + $"'{edit.Target.RendererSlot}'");
            else content.Add(edit.Target.Key, edit.Id);
        }
    }

    private static void ValidateSingleImages(IReadOnlyList<SingleImageItem>? images, List<string> errors)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var copies = new HashSet<(string, string, long)>();
        foreach (var image in images ?? Array.Empty<SingleImageItem>())
        {
            if (image is null) { errors.Add("single image entry is required"); continue; }
            string at = $"single image '{image.Name}'";
            if (string.IsNullOrWhiteSpace(image.Name)) errors.Add("single image has no name");
            if (string.IsNullOrWhiteSpace(image.Id)) errors.Add($"{at} has no id");
            else if (!ids.Add(image.Id)) errors.Add($"{at} is listed more than once");
            if (image.Width <= 0 || image.Height <= 0) errors.Add($"{at} has no size");
            if (image.Images is not { Count: > 0 }) { errors.Add($"{at} names no image"); continue; }
            foreach (var copy in image.Images)
            {
                ValidateGameRef(copy, $"{at} image", errors);
                if (copy is not null
                    && !copies.Add((copy.GameBuild, copy.LogicalBundle.ToLowerInvariant(), copy.PathId)))
                    errors.Add($"{at} names an image another single image names");
            }
        }
    }

    private static void ValidateScenes(IReadOnlyList<SceneItem>? scenes, List<string> errors)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var places = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var scene in scenes ?? Array.Empty<SceneItem>())
        {
            if (scene is null) { errors.Add("scene entry is required"); continue; }
            string at = $"scene '{scene.Name}'";
            if (string.IsNullOrWhiteSpace(scene.Name)) errors.Add("scene has no name");
            if (string.IsNullOrWhiteSpace(scene.Id)) errors.Add($"{at} has no id");
            else if (!ids.Add(scene.Id)) errors.Add($"{at} is listed more than once");
            if (string.IsNullOrWhiteSpace(scene.GameBuild)) errors.Add($"{at} has no game build");
            if (string.IsNullOrWhiteSpace(scene.Bundle)) errors.Add($"{at} has no bundle");
            else if (!places.Add($"{scene.GameBuild}\u001f{scene.Bundle}\u001f{scene.Name}"))
                errors.Add($"{at} names a scene another scene names");
            if (scene.Bundles is null || scene.Bundles.Any(string.IsNullOrWhiteSpace))
                errors.Add($"{at} has an empty bundle");
        }
    }

    private static void ValidateSingleMeshes(IReadOnlyList<SingleMeshItem>? meshes, List<string> errors)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var objects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mesh in meshes ?? Array.Empty<SingleMeshItem>())
        {
            if (mesh is null) { errors.Add("single mesh entry is required"); continue; }
            string at = $"single mesh '{mesh.Name}'";
            if (string.IsNullOrWhiteSpace(mesh.Name)) errors.Add("single mesh has no name");
            if (string.IsNullOrWhiteSpace(mesh.Id)) errors.Add($"{at} has no id");
            else if (!ids.Add(mesh.Id)) errors.Add($"{at} is listed more than once");
            ValidateGameRef(mesh.Mesh, $"{at} mesh", errors);
            if (mesh.Mesh is { } m
                && !objects.Add($"{m.GameBuild}\u001f{m.LogicalBundle}\u001f{m.File}\u001f{m.PathId}"))
                errors.Add($"{at} names a mesh another single mesh names");
        }
    }

    private static void ValidateGameModels(IReadOnlyList<GameModelItem>? models, List<string> errors)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in models ?? Array.Empty<GameModelItem>())
        {
            if (model is null) { errors.Add("game model entry is required"); continue; }
            string at = $"game model '{model.Name}'";
            if (string.IsNullOrWhiteSpace(model.Name)) errors.Add("game model has no name");
            if (string.IsNullOrWhiteSpace(model.Id)) errors.Add($"{at} has no id");
            else if (!ids.Add(model.Id)) errors.Add($"{at} is listed more than once");
            if (model.Root is { } root && !roots.Add($"{root.GameBuild}\u001f{root.LogicalBundle}\u001f{root.PathId}"))
                errors.Add($"{at} names a root another game model names");
            ValidateGameRef(model.Root, $"{at} root", errors);
            if (model.Bundles is null || model.Bundles.Any(string.IsNullOrWhiteSpace))
                errors.Add($"{at} has an empty bundle");
        }
    }

    internal static string StateSignature(KeyGroupState state) => string.Join('\x1e',
        (state.ActiveEditIds ?? new List<string>()).OrderBy(id => id, StringComparer.Ordinal));

    private static Dictionary<string, T> Unique<T>(IEnumerable<T>? items, Func<T, string> id,
        string label, List<string> errors) where T : class
    {
        var found = new Dictionary<string, T>(StringComparer.Ordinal);
        if (items is null) { errors.Add($"{label} list is required"); return found; }
        foreach (var item in items)
        {
            if (item is null) { errors.Add($"{label} entry is required"); continue; }
            string key = id(item);
            if (string.IsNullOrWhiteSpace(key)) { errors.Add($"{label} id is required"); continue; }
            if (!found.TryAdd(key, item)) errors.Add($"duplicate {label} id '{key}'");
        }
        return found;
    }

    private static void ValidateBinding(Binding binding, TargetSlot slot,
        IReadOnlyDictionary<string, ProjectAsset> assets, IReadOnlyDictionary<string, TargetSlot> slots,
        IReadOnlyDictionary<string, EditDefinition> edits, string at, List<string> errors)
    {
        bool hasAsset = binding.ProjectAssetId is not null;
        bool hasSource = binding.SourceSlot is not null;
        if (binding.Kind == BindingKind.Unknown) errors.Add($"{at} has no binding kind");
        if (binding.Kind == BindingKind.ProjectAsset)
        {
            if (!hasAsset || !assets.TryGetValue(binding.ProjectAssetId!, out var asset))
                errors.Add($"{at} names a missing project asset");
            else if (!Compatible(asset.Kind, slot.Input))
                errors.Add($"{at} binds {asset.Kind} to {slot.Input}");
            else if (slot.Input == TargetInputKind.MaterialValue
                && !string.Equals(asset.Value?.Semantic, slot.Semantic, StringComparison.Ordinal))
                errors.Add($"{at} binds another material-value semantic");
            if (hasSource) errors.Add($"{at} carries a source slot with a project asset");
        }
        else if (binding.Kind == BindingKind.SourceSlot)
        {
            if (!hasSource || string.IsNullOrWhiteSpace(binding.SourceSlot!.SlotId)
                || !slots.TryGetValue(binding.SourceSlot.SlotId, out var source))
                errors.Add($"{at} names a missing source slot");
            else
            {
                if (source.Input != slot.Input) errors.Add($"{at} source slot has another input kind");
                if (slot.Input == TargetInputKind.MaterialValue
                    && !string.Equals(source.Semantic, slot.Semantic, StringComparison.Ordinal))
                    errors.Add($"{at} source slot has another material-value semantic");
                // A source that names no edit is asking the installed game, and what addresses the game is
                // the slot's domain: a save files a part's game slots under the edit that answers it, so
                // asking who holds one would refuse a stock pick on every project from its first save on.
                if (binding.SourceSlot.EditDefinitionId is null && source.Domain != TargetSlotDomain.Game)
                    errors.Add($"{at} names an edit-output source slot as a game slot");
                if (binding.SourceSlot.EditDefinitionId is { } sourceEdit)
                {
                    if (!edits.TryGetValue(sourceEdit, out var namedEdit))
                        errors.Add($"{at} names a missing source edit");
                    else if (!namedEdit.Bindings.Any(candidate =>
                                 string.Equals(candidate.SlotId, source.Id, StringComparison.Ordinal)))
                        errors.Add($"{at} source slot is not bound by its named edit");
                }
            }
            if (hasAsset) errors.Add($"{at} carries a project asset with a source slot");
        }
        else if (hasAsset || hasSource) errors.Add($"{at} carries a payload its binding kind does not use");

        // Domain says whether there is an installed game value to request. Edit outputs have none.
        if (binding.Kind == BindingKind.TargetGameValue && slot.Domain != TargetSlotDomain.Game)
            errors.Add($"{at} asks an edit-output slot for a target game value");
        if (binding.Kind == BindingKind.Neutral && slot.Input is not (TargetInputKind.Normal or TargetInputKind.Rmo))
            errors.Add($"{at} asks an input with no neutral value to use neutral");
        if (binding.Kind == BindingKind.Hidden && slot.Input is not (TargetInputKind.Geometry or TargetInputKind.Visibility))
            errors.Add($"{at} hides a non-renderable input");
    }

    private static bool Compatible(ProjectAssetKind asset, TargetInputKind input) => (asset, input) switch
    {
        (ProjectAssetKind.Geometry, TargetInputKind.Geometry) => true,
        (ProjectAssetKind.Picture, TargetInputKind.BaseColor or TargetInputKind.Normal
            or TargetInputKind.Rmo or TargetInputKind.Blend or TargetInputKind.Texture
            or TargetInputKind.Image) => true,
        (ProjectAssetKind.Ramp, TargetInputKind.Ramp) => true,
        (ProjectAssetKind.StructuredValue, TargetInputKind.RmoAlpha or TargetInputKind.MaterialValue) => true,
        _ => false,
    };

    private static bool NeedsMaterial(TargetInputKind input) => input is
        TargetInputKind.BaseColor or TargetInputKind.Normal or TargetInputKind.Rmo
        or TargetInputKind.Blend or TargetInputKind.Texture or TargetInputKind.RmoAlpha or TargetInputKind.Ramp
        or TargetInputKind.MaterialValue;

    private static void ValidateGameRef(GameAssetRef? value, string at, List<string> errors)
    {
        if (value is null) { errors.Add($"{at} is required"); return; }
        if (string.IsNullOrWhiteSpace(value.GameBuild)) errors.Add($"{at} has no game build");
        if (string.IsNullOrWhiteSpace(value.LogicalBundle)) errors.Add($"{at} has no logical bundle");
        if (value.PathId == 0) errors.Add($"{at} has no path id");
    }

    /// <param name="imagePart">The part is a single image's one part, which has no renderer and names none.</param>
    private static void ValidatePart(TargetPart? part, string at, List<string> errors, bool imagePart = false)
    {
        if (part is null) { errors.Add($"{at} has no target part"); return; }
        if (string.IsNullOrWhiteSpace(part.Subject)) errors.Add($"{at} has no subject");
        if (string.IsNullOrWhiteSpace(part.Outfit)) errors.Add($"{at} has no outfit");
        if (imagePart ? part.RendererSlot is not "" : string.IsNullOrWhiteSpace(part.RendererSlot))
            errors.Add(imagePart ? $"{at} names a renderer on a single image" : $"{at} has no renderer slot");
    }

    /// <summary>Whether <paramref name="part"/> is the one part of a single image the project holds.</summary>
    private static bool IsSingleImagePart(AuthoredProject project, TargetPart? part) =>
        part is not null && project.SingleImages?.Any(image => image is not null
            && string.Equals(image.Id, part.Subject, StringComparison.OrdinalIgnoreCase)
            && string.Equals(image.Name, part.Outfit, StringComparison.Ordinal)) == true;

    internal static bool IsProjectRelativeFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Contains(':')) return false;
        return !path.Replace('\\', '/').Split('/').Any(p => p is "" or "." or "..");
    }

    private static void ValidateLineageCycles(IEnumerable<ProjectAsset> all,
        IReadOnlyDictionary<string, ProjectAsset> assets, List<string> errors)
    {
        foreach (var start in all)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            ProjectAsset? current = start;
            while (current?.Source?.ProjectAssetId is { } next && assets.TryGetValue(next, out current))
                if (!seen.Add(next)) { errors.Add($"project asset '{start.Id}' has cyclic lineage"); break; }
        }
    }
}

/// <summary>Schema-aware JSON persistence for authored intent. It only overwrites another authored
/// manifest, so loading a released project can never make a later save silently replace it. A manifest of
/// an earlier authored schema reads as the current one, and its next save writes the current schema.</summary>
public static class AuthoredProjectSerializer
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
    };

    public static string Serialize(AuthoredProject project)
    {
        AuthoredWorkspaceNormalizer.Normalize(project);
        project.Schema = AuthoredProject.SchemaFor(project);
        ThrowIfInvalid(project);
        return JsonSerializer.Serialize(project, Json);
    }

    /// <summary>What an open says about a project file it cannot read at all. The three ways a file fails
    /// that read — not JSON, no version in it, nothing in it — are one thing to the person opening it, and
    /// none of them has an action in this app.</summary>

    /// <summary>What an open says about a project file written by a version this one does not read, naming
    /// the mod by its folder where the file is known. Said by app version rather than by the number in the
    /// file, which names nothing the modder can act on.</summary>
    public static string NewerProject(string? mod) => mod is null
        ? CoreStrings.ProjectNewer
        : CoreStrings.ProjectNewerNamed(mod);

    /// <summary>The name a refusal gives the mod whose manifest is <paramref name="file"/>: its folder's.</summary>
    internal static string ModNameOf(string file) =>
        Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(file))) is { Length: > 0 } name ? name : file;


    /// <param name="mod">the mod's name for a refusal (<see cref="NewerProject"/>); null where the json
    /// came from no file.</param>
    public static AuthoredProject Deserialize(string json, string? mod = null)
    {
        int schema = ReadSchema(json);
        if (!AuthoredProject.IsAuthored(schema))
            throw new InvalidDataException(schema > AuthoredProject.SearchItemSchema
                ? NewerProject(mod) : CoreStrings.ProjectDamaged);

        AuthoredProject? project;
        try { project = JsonSerializer.Deserialize<AuthoredProject>(json, Json); }
        catch (JsonException e) { throw new InvalidDataException(CoreStrings.ProjectDamaged, e); }
        if (project is null) throw new InvalidDataException(CoreStrings.ProjectDamaged);
        // An earlier authored schema lacks only fields that are optional in the current one, so it is the
        // current schema as it stands.
        DropAlternateTierGeometry(project);
        AuthoredWorkspaceNormalizer.Normalize(project);
        project.Schema = AuthoredProject.SchemaFor(project);
        ThrowIfInvalid(project);
        return project;
    }

    /// <summary>Take out the geometry slots on a level of detail other than <c>lod0</c>, and every binding
    /// to them. Projects saved by 0.4 carry one geometry slot per level, all of them answered by the one
    /// replacement; a separate replacement per level was never something a modder could make, and no
    /// surface, plan or build reads those slots now. A tolerance of the READ alone — nothing writes them
    /// again, so a project saved after it is opened carries only the slots this app mints.</summary>
    private static void DropAlternateTierGeometry(AuthoredProject project)
    {
        var dropped = (project.TargetSlots ?? new List<TargetSlot>())
            .Where(slot => slot is { Input: TargetInputKind.Geometry } && slot.Tier is { Length: > 0 } tier
                && !string.Equals(tier, "lod0", StringComparison.OrdinalIgnoreCase))
            .Select(slot => slot.Id).ToHashSet(StringComparer.Ordinal);
        if (dropped.Count == 0) return;
        project.TargetSlots!.RemoveAll(slot => dropped.Contains(slot.Id));
        foreach (var edit in project.EditDefinitions ?? new List<EditDefinition>())
            edit?.Bindings?.RemoveAll(binding => dropped.Contains(binding.SlotId));
        // a cache row addressed one of them by id; the row still describes its part's replacement
        foreach (var record in project.WorkspaceIndex?.Records ?? new List<AuthoredWorkspaceRecord>())
            if (record?.SlotId is { } slotId && dropped.Contains(slotId)) record.SlotId = null;
    }

    /// <summary>Detach one workspace index from whoever handed it over. The Edit-side session takes the
    /// inventory by value like everything else it holds, so a caller still writing to its own copy cannot
    /// reach inside a committed transaction.</summary>
    internal static string SerializeWorkspaceIndex(AuthoredWorkspaceIndex index) =>
        JsonSerializer.Serialize(index, Json);

    /// <inheritdoc cref="SerializeWorkspaceIndex"/>
    internal static AuthoredWorkspaceIndex DeserializeWorkspaceIndex(string json) =>
        JsonSerializer.Deserialize<AuthoredWorkspaceIndex>(json, Json)
        ?? throw new InvalidDataException("workspace index is empty");

    public static AuthoredProject Load(string path)
    {
        string file = Directory.Exists(path) ? ModProject.ManifestPathFor(path) : path;
        if (!File.Exists(file)) throw new FileNotFoundException(CoreStrings.ProjectMissing(file), file);
        var project = Deserialize(File.ReadAllText(file), ModNameOf(file));
        project.RootDir = Path.GetDirectoryName(Path.GetFullPath(file));
        return project;
    }

    /// <summary>Write a new manifest or update an existing authored manifest atomically, as the current
    /// schema. A schema-1 file requires the explicit migration save route that consumes a migration
    /// report.</summary>
    public static void Save(AuthoredProject project, string path)
    {
        string file = Directory.Exists(path) || path.EndsWith(Path.DirectorySeparatorChar)
            || !path.EndsWith(ModProject.FileName, StringComparison.OrdinalIgnoreCase)
            ? ModProject.ManifestPathFor(path)
            : path;
        string json = Serialize(project);
        if (File.Exists(file) && !AuthoredProject.IsAuthored(ReadSchema(File.ReadAllText(file))))
            throw new InvalidOperationException(
                "authored project save refuses to overwrite a manifest that is not authored intent");

        string dir = Path.GetDirectoryName(Path.GetFullPath(file))!;
        Directory.CreateDirectory(dir);
        AtomicWrite(file, json, backup: false);
        project.RootDir = dir;
    }

    /// <summary>Atomically replace a released schema-1 manifest with the authored intent that supersedes it.
    /// The outgoing manifest is retained as <c>mod.drlproj.bak</c>.
    ///
    /// <para>Whether the conversion was faithful enough to write at all is settled where the conversion
    /// happens — a blocked adaptation never becomes an edit session, so no such project reaches here.</para>
    /// </summary>
    public static void SaveMigrated(AuthoredProject project, string path)
    {
        ArgumentNullException.ThrowIfNull(project);
        string file = ProjectFile(path);
        string json = Serialize(project);
        string dir = Path.GetDirectoryName(Path.GetFullPath(file))!;
        Directory.CreateDirectory(dir);
        AtomicWrite(file, json, backup: true);
        project.RootDir = dir;
    }

    internal static int ReadSchema(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("schema", out var schema)
                || !schema.TryGetInt32(out int value))
                throw new InvalidDataException(CoreStrings.ProjectDamaged);
            return value;
        }
        catch (JsonException e) { throw new InvalidDataException(CoreStrings.ProjectDamaged, e); }
    }

    /// <summary>Refuse a project the validator will not stand behind, saying the one thing an open or a save
    /// can say about it. The validator's own list is per FIELD — a slot id, a binding kind, a placement that
    /// names nothing — and none of it is a sentence for the person holding the mod, so it rides an inner
    /// exception into the log the surface writes rather than onto the surface itself.</summary>
    private static void ThrowIfInvalid(AuthoredProject project)
    {
        var errors = AuthoredProjectValidator.Errors(project);
        if (errors.Count > 0)
            throw new InvalidDataException(CoreStrings.ProjectDamaged, new InvalidDataException(
                "authored project is invalid: " + string.Join("; ", errors)));
    }

    private static void AtomicWrite(string file, string json, bool backup)
    {
        string tmp = file + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        // The swap is the one step another process can refuse for a moment — a virus scanner or an indexer
        // holding the live manifest it just saw change. The temp file is complete, so the swap is retried
        // the way the Mods folder's busy operations are; exhaustion throws with the live manifest untouched
        // and the temp file beside it.
        ModInstall.RetryBusy(() =>
        {
            if (File.Exists(file)) File.Replace(tmp, file, backup ? file + ".bak" : null,
                ignoreMetadataErrors: true);
            else File.Move(tmp, file);
        });
    }

    /// <summary>Read only the manifest version so the application can select released compatibility or
    /// authored loading without deserializing one shape as the other.</summary>
    public static int SchemaOf(string path)
    {
        string file = Directory.Exists(path) ? ModProject.ManifestPathFor(path) : path;
        if (!File.Exists(file)) throw new FileNotFoundException(CoreStrings.ProjectMissing(file), file);
        return ReadSchema(File.ReadAllText(file));
    }

    private static string ProjectFile(string path) =>
        Directory.Exists(path) || path.EndsWith(Path.DirectorySeparatorChar)
            || !path.EndsWith(ModProject.FileName, StringComparison.OrdinalIgnoreCase)
            ? ModProject.ManifestPathFor(path)
            : path;
}
