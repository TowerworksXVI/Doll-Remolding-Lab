using System;
using System.Collections.Generic;
using System.Linq;
using Remold.Core.Model;
using Remold.Core.Project;

namespace Remold.Core.Search;

/// <summary>Where a scene is in one install: the record as it holds there, or why it cannot be named, as the
/// sentence the Edit page shows, the clause a Build issue ends with and the reason an Import gives.</summary>
public sealed record SceneResolution(SceneItem? Current, string Problem, string PlanProblem, string ImportProblem)
{
    public static SceneResolution Found(SceneItem current) => new(current, "", "", "");
}

/// <summary>What the index can offer as a scene, the item a scene is, and how one is found again in a later
/// game version. A scene's parts are the distinct meshes its renderers draw (<see cref="OutfitOf"/>).</summary>
public static class SceneRules
{
    /// <summary>Whether <paramref name="model"/> is a scene that can be an item: named, and drawing at least one
    /// mesh. The index never holds one the content policy blocks.</summary>
    public static bool IsScene(GameSearchIndex index, int model) =>
        index.Models[model] is { Kind: FoundModelKind.Scene, Name.Length: > 0 } found
        && !Bundles.RosterBlacklist.IsBlacklisted(found.Name)
        && index.SlotsOf(model).Count > 0;

    /// <summary>How many parts the scene has as an item: the distinct meshes its renderers draw.</summary>
    public static int PartCount(GameSearchIndex index, int model) =>
        index.SlotsOf(model).Select(s => index.Slots[s].Mesh).Where(mesh => mesh >= 0).Distinct().Count();

    /// <summary>The record a mod keeps for <paramref name="model"/>: the scene's name and bundle in the index's
    /// game version and the other bundles its renderers reach. It carries no id until the mod adds it.</summary>
    public static SceneItem Create(GameSearchIndex index, int model)
    {
        var found = index.Models[model];
        var bundles = new SortedSet<int>();
        foreach (int s in index.SlotsOf(model))
        {
            var slot = index.Slots[s];
            if (slot.Mesh >= 0) bundles.Add(index.Assets[slot.Mesh].Bundle);
            foreach (int m in slot.Materials)
            {
                if (m < 0) continue;
                bundles.Add(index.Materials[m].Bundle);
                foreach (int t in index.Materials[m].Textures) bundles.Add(index.Assets[t].Bundle);
            }
        }
        bundles.Remove(found.Bundle);
        return new SceneItem
        {
            Name = found.Name,
            GameBuild = index.CatalogVersion,
            Bundle = index.Bundles[found.Bundle],
            Bundles = bundles.Select(b => index.Bundles[b]).OrderBy(b => b, StringComparer.Ordinal).ToList(),
        };
    }

    /// <summary>The item a scene is read as: its name as the stem, read from its bundle with the recorded
    /// bundles. Each part pools alone, and it stays out of the sharing measurement, which reads the roster
    /// alone.</summary>
    public static Outfit OutfitOf(SceneItem scene) => new(0, scene.Name, OutfitKind.Other)
    {
        Route = SubjectRoute.Scene(scene.Bundle, scene.Name, scene.Bundles.ToArray()),
        DisplayName = scene.Name,
        ItemName = scene.Name,
        PartsPoolAlone = true,
    };

    /// <summary>Where a scene is in <paramref name="currentBuild"/>. In the version it was added in it is where
    /// it was recorded, with no index. In any other it is found again by name through that version's index: the
    /// scene of its name in the recorded bundle, else the one item of that name anywhere, scenes of one name
    /// that draw the very same things counting as one. None, more than one, or no index for that version is
    /// not found, and says why; a scene is never bound to a different one by guess.</summary>
    /// <param name="index">The index of <paramref name="currentBuild"/>, or null where none has been read.</param>
    public static SceneResolution Find(SceneItem scene, string currentBuild, GameSearchIndex? index)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (Bundles.RosterBlacklist.IsBlacklisted(scene.Name))
            return new SceneResolution(null, CoreStrings.GameModelNotFound(scene.Name),
                CoreStrings.PlanReasonSceneNotFound, CoreStrings.ImportReasonSceneNotFound(scene.Name));
        if (string.Equals(scene.GameBuild, currentBuild, StringComparison.Ordinal))
            return SceneResolution.Found(AuthoredEditSession.Clone(scene));
        if (index is null || !string.Equals(index.CatalogVersion, currentBuild, StringComparison.Ordinal))
            return new SceneResolution(null, CoreStrings.GameModelNeedsSearch(scene.Name),
                CoreStrings.PlanReasonSceneNeedsSearch, CoreStrings.ImportReasonSceneNeedsSearch(scene.Name));

        bool Same(int m) => index.Models[m] is { Kind: FoundModelKind.Scene } found
            && string.Equals(found.Name, scene.Name, StringComparison.Ordinal) && IsScene(index, m);
        int bundle = index.BundleIndexOf(scene.Bundle);
        var there = bundle < 0 ? new List<int>() : index.ModelsIn(bundle).Where(Same).ToList();
        var candidates = there.Count == 1 ? there
            : Enumerable.Range(0, index.Models.Count).Where(Same).Select(m => GameModelRules.ItemOf(index, m))
                .Distinct().Take(2).ToList();
        return candidates.Count switch
        {
            1 => SceneResolution.Found(WithId(Create(index, candidates[0]), scene.Id)),
            0 => new SceneResolution(null, CoreStrings.GameModelNotFound(scene.Name),
                CoreStrings.PlanReasonSceneNotFound, CoreStrings.ImportReasonSceneNotFound(scene.Name)),
            _ => new SceneResolution(null, CoreStrings.SceneAmbiguous(scene.Name),
                CoreStrings.PlanReasonSceneAmbiguous, CoreStrings.ImportReasonSceneAmbiguous(scene.Name)),
        };
    }

    private static SceneItem WithId(SceneItem scene, string id)
    {
        scene.Id = id;
        return scene;
    }

    /// <summary>The index's scene a record names in the index's own game version, or -1.</summary>
    public static int SceneAt(GameSearchIndex index, SceneItem scene)
    {
        if (!string.Equals(scene.GameBuild, index.CatalogVersion, StringComparison.Ordinal)) return -1;
        int bundle = index.BundleIndexOf(scene.Bundle);
        if (bundle < 0) return -1;
        foreach (int m in index.ModelsIn(bundle))
            if (index.Models[m] is { Kind: FoundModelKind.Scene } found
                && string.Equals(found.Name, scene.Name, StringComparison.Ordinal))
                return m;
        return -1;
    }

    /// <summary>The same scene: the same name in the same bundle of the same game build.</summary>
    public static bool SameScene(SceneItem left, SceneItem right) =>
        string.Equals(left.GameBuild, right.GameBuild, StringComparison.Ordinal)
        && string.Equals(left.Bundle, right.Bundle, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.Name, right.Name, StringComparison.Ordinal);
}
