using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Remold.Core.Model;
using Remold.Core.Project;

namespace Remold.Core.Search;

/// <summary>Where a single mesh is in one install: the record as it holds there, or why it cannot be named, as
/// the sentence the Edit page shows, the clause a Build issue ends with and the reason an Import gives.</summary>
public sealed record SingleMeshResolution(SingleMeshItem? Current, string Problem, string PlanProblem,
    string ImportProblem)
{
    public static SingleMeshResolution Found(SingleMeshItem current) => new(current, "", "", "");
}

/// <summary>
/// What the index can offer as a single mesh: a named mesh that is a part of no item, an item of one part,
/// the mesh itself. "Any item" is a roster item, a game model or a scene, so a mesh whose only users are models
/// the app cannot read as items is a single mesh. Each mesh object is its own item: the game stores a few
/// meshes more than once under one name, and a part names one mesh object, so each copy stands on its own.
/// </summary>
public static class SingleMeshRules
{
    private static readonly ConditionalWeakTable<object, bool[]> Drawn = new();

    /// <summary>Whether a part of some item draws <paramref name="mesh"/>: a renderer a roster item owns, a
    /// renderer of a game model, or a renderer of a scene.</summary>
    public static bool DrawnByItem<TOwner>(RosterReach<TOwner> reach, int mesh) where TOwner : class =>
        Drawn.GetValue(reach, _ => Mark(reach))[mesh];

    private static bool[] Mark<TOwner>(RosterReach<TOwner> reach) where TOwner : class
    {
        var index = reach.Index;
        var drawn = new bool[index.Assets.Count];
        var isItem = new Dictionary<int, bool>();
        for (int s = 0; s < index.Slots.Count; s++)
        {
            var slot = index.Slots[s];
            if (slot.Mesh < 0 || drawn[slot.Mesh]) continue;
            bool item = reach.OwnersOfSlot(s).Count > 0;
            if (!item && !isItem.TryGetValue(slot.Model, out item))
                isItem[slot.Model] = item = SceneRules.IsScene(index, slot.Model)
                    || GameModelRules.IsGameModel(reach, slot.Model);
            if (item) drawn[slot.Mesh] = true;
        }
        return drawn;
    }

    /// <summary>Whether <paramref name="asset"/> is a single mesh: a named mesh no part of any item draws.</summary>
    public static bool IsSingleMesh<TOwner>(RosterReach<TOwner> reach, int asset) where TOwner : class =>
        reach.Index.Assets[asset] is { Kind: FoundAssetKind.Mesh, Name.Length: > 0 }
        && !DrawnByItem(reach, asset);

    /// <summary>The record a mod keeps for <paramref name="mesh"/>: its name, vertex count and skin, and the mesh
    /// object in the index's game version. It carries no id until the mod adds it.</summary>
    public static SingleMeshItem Create(GameSearchIndex index, int mesh)
    {
        var found = index.Assets[mesh];
        return new SingleMeshItem
        {
            Name = found.Name,
            VertexCount = found.VertexCount,
            Skinned = found.IsSkinnedMesh,
            Mesh = new GameAssetRef
            {
                GameBuild = index.CatalogVersion,
                LogicalBundle = index.Bundles[found.Bundle],
                PathId = found.PathId,
                Name = found.Name,
                File = found.File,
            },
        };
    }

    /// <summary>The item a single mesh is read as: one part, the mesh, read where the record names it. It pools
    /// alone and stays out of the sharing measurement.</summary>
    public static Outfit OutfitOf(SingleMeshItem mesh) => new(0, mesh.Name, OutfitKind.Other)
    {
        Route = SubjectRoute.Mesh(mesh.Mesh.LogicalBundle, mesh.Name, mesh.Mesh.PathId, mesh.Mesh.File),
        DisplayName = mesh.Name,
        ItemName = mesh.Name,
        PartsPoolAlone = true,
    };

    /// <summary>Where a single mesh is in <paramref name="currentBuild"/>. In the version it was added in it is
    /// where it was recorded, with no index. In any other it is found again by its name and vertex count through
    /// that version's index; none, more than one, or no index for that version is not found and says why. It is
    /// never bound to a different mesh by guess.</summary>
    /// <param name="index">The index of <paramref name="currentBuild"/>, or null where none has been read.</param>
    public static SingleMeshResolution Find(SingleMeshItem mesh, string currentBuild, GameSearchIndex? index)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (Bundles.RosterBlacklist.IsBlacklisted(mesh.Name))
            return new SingleMeshResolution(null, CoreStrings.GameModelNotFound(mesh.Name),
                CoreStrings.PlanReasonMeshNotFound, CoreStrings.ImportReasonMeshNotFound(mesh.Name));
        if (string.Equals(mesh.Mesh.GameBuild, currentBuild, StringComparison.Ordinal))
            return SingleMeshResolution.Found(AuthoredEditSession.Clone(mesh));
        if (index is null || !string.Equals(index.CatalogVersion, currentBuild, StringComparison.Ordinal))
            return new SingleMeshResolution(null, CoreStrings.GameModelNeedsSearch(mesh.Name),
                CoreStrings.PlanReasonMeshNeedsSearch, CoreStrings.ImportReasonMeshNeedsSearch(mesh.Name));
        var matches = new List<int>();
        for (int a = 0; a < index.Assets.Count && matches.Count < 2; a++)
            if (index.Assets[a] is { Kind: FoundAssetKind.Mesh } asset
                && string.Equals(asset.Name, mesh.Name, StringComparison.Ordinal)
                && asset.VertexCount == mesh.VertexCount)
                matches.Add(a);
        return matches.Count switch
        {
            1 => SingleMeshResolution.Found(WithId(Create(index, matches[0]), mesh.Id)),
            0 => new SingleMeshResolution(null, CoreStrings.GameModelNotFound(mesh.Name),
                CoreStrings.PlanReasonMeshNotFound, CoreStrings.ImportReasonMeshNotFound(mesh.Name)),
            _ => new SingleMeshResolution(null, CoreStrings.MeshAmbiguous(mesh.Name),
                CoreStrings.PlanReasonMeshAmbiguous, CoreStrings.ImportReasonMeshAmbiguous(mesh.Name)),
        };
    }

    private static SingleMeshItem WithId(SingleMeshItem mesh, string id)
    {
        mesh.Id = id;
        return mesh;
    }

    /// <summary>The same mesh: the same object in the same game build.</summary>
    public static bool SameMesh(SingleMeshItem left, SingleMeshItem right) =>
        string.Equals(left.Mesh.GameBuild, right.Mesh.GameBuild, StringComparison.Ordinal)
        && string.Equals(left.Mesh.LogicalBundle, right.Mesh.LogicalBundle, StringComparison.OrdinalIgnoreCase)
        && left.Mesh.PathId == right.Mesh.PathId && left.Mesh.File == right.Mesh.File;
}
