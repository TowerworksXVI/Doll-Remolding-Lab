using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Remold.Core.Model;
using Remold.Core.Project;

namespace Remold.Core.Search;

/// <summary>Where a game model is in one install: the record as it holds there, or why it cannot be named, as
/// the sentence the Edit page shows (<see cref="Problem"/>), as the clause a Build issue ends with
/// (<see cref="PlanProblem"/>) and as the reason an Import gives (<see cref="ImportProblem"/>).</summary>
public sealed record GameModelResolution(GameModelItem? Current, string Problem, string PlanProblem,
    string ImportProblem)
{
    public static GameModelResolution Found(GameModelItem current) => new(current, "", "", "");
}

/// <summary>What the index can offer as a game model, the item such a model is, and how one is found again in a
/// later game version. The offer and the record answer from the index alone; whether the subject reader can
/// read the model is a read of the game files.</summary>
public static class GameModelRules
{
    /// <summary>Whether <paramref name="model"/> is a game model: a container root (the subject reader reaches
    /// a prefab through no other door), named, no renderer of which a roster item owns, and drawing at least
    /// one mesh a mod can reach. The index never holds a model the content policy blocks.</summary>
    public static bool IsGameModel<TOwner>(RosterReach<TOwner> reach, int model) where TOwner : class
    {
        var index = reach.Index;
        var found = index.Models[model];
        if (found.Kind != FoundModelKind.Prefab || found.Name.Length == 0 || reach.AnyOwnerOfModel(model))
            return false;
        return index.SlotsOf(model).Any(s => index.Slots[s].Mesh is var mesh and >= 0
            && index.Assets[mesh].IsDeliverable);
    }

    private sealed record Groups(int[] Item, Dictionary<string, int[]> PrefabsByName);

    private static readonly ConditionalWeakTable<GameSearchIndex, Groups> Items = new();

    /// <summary>The model that stands for <paramref name="model"/> as an item: the first, in index order, of the
    /// container roots (or of the scenes) of its name whose renderers draw the very same mesh objects with the
    /// very same material objects. Such models are the same thing to a mod, which overrides the meshes and
    /// images themselves, so they are one item. Every other model stands for itself.</summary>
    public static int ItemOf(GameSearchIndex index, int model) => Items.GetValue(index, Group).Item[model];

    private static Groups Group(GameSearchIndex index)
    {
        var item = Enumerable.Range(0, index.Models.Count).ToArray();
        var first = new Dictionary<(FoundModelKind Kind, string Name, string Draws), int>();
        var byName = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int m = 0; m < index.Models.Count; m++)
        {
            var found = index.Models[m];
            if (found.Kind is not (FoundModelKind.Prefab or FoundModelKind.Scene) || index.SlotsOf(m).Count == 0)
                continue;
            var key = (found.Kind, found.Name, Draws(index, m));
            if (first.TryGetValue(key, out int at)) item[m] = at;
            else first[key] = m;
            string name = NameKey(found);
            if (!byName.TryGetValue(name, out var named)) byName[name] = named = new List<int>();
            named.Add(m);
        }
        return new Groups(item, byName.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal));
    }

    /// <summary>What a model's renderers draw, as exact objects: each distinct mesh with its ordered materials.</summary>
    /// <summary>A model's name within its kind: a scene and a container root of one name are not namesakes.</summary>
    private static string NameKey(FoundModel model) => $"{(int)model.Kind}|{model.Name}";

    private static string Draws(GameSearchIndex index, int model) => string.Join(";", index.SlotsOf(model)
        .Select(s => index.Slots[s])
        .Select(slot => slot.Mesh + ":" + string.Join(",", slot.Materials))
        .Distinct(StringComparer.Ordinal)
        .OrderBy(draw => draw, StringComparer.Ordinal));

    /// <summary>What tells <paramref name="model"/>'s item apart from the other items of its name: nothing where
    /// no other container root of its name draws other things; else its size, then its material names, then its
    /// image names, as far as is needed for every item of the name to differ from the rest (all three where
    /// even they do not). Asked of exact objects in the index, so two items it cannot tell apart look alike in
    /// every one of these.</summary>
    public static GameModelDistinction? Distinction(GameSearchIndex index, int model)
    {
        var groups = Items.GetValue(index, Group);
        int item = groups.Item[model];
        if (!groups.PrefabsByName.TryGetValue(NameKey(index.Models[model]), out var named)) return null;
        var namesakes = named.Select(m => groups.Item[m]).Distinct().ToList();
        if (namesakes.Count < 2 || !namesakes.Contains(item)) return null;

        var facts = namesakes.ToDictionary(m => m, m => Facts(index, m));
        var facets = new Func<GameModelDistinction, string>[]
        {
            d => $"{d.Parts}|{d.Vertices}",
            d => string.Join("\u001f", d.Materials!),
            d => string.Join("\u001f", d.Images!),
        };
        int needed = facets.Length;
        for (int k = 1; k <= facets.Length; k++)
            if (facts.Values.Select(d => string.Join("\u001e", facets.Take(k).Select(f => f(d)))).Distinct().Count()
                == facts.Count)
            {
                needed = k;
                break;
            }
        var own = facts[item];
        return own with
        {
            Materials = needed >= 2 ? own.Materials : null,
            Images = needed >= 3 ? own.Images : null,
        };
    }

    private static GameModelDistinction Facts(GameSearchIndex index, int model)
    {
        var slots = index.SlotsOf(model).Select(s => index.Slots[s]).ToList();
        var materials = slots.SelectMany(slot => slot.Materials).Where(m => m >= 0).Distinct().ToList();
        // a game model's parts are its renderers; a scene's are the distinct meshes they draw
        return new GameModelDistinction(
            index.Models[model].Kind == FoundModelKind.Scene
                ? slots.Select(slot => slot.Mesh).Distinct().Count()
                : slots.Select(slot => slot.Name).Distinct(StringComparer.Ordinal).Count(),
            slots.Select(slot => slot.Mesh).Distinct().Sum(mesh => index.Assets[mesh].VertexCount),
            materials.Select(m => index.Materials[m].Name).Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal).ToList(),
            materials.SelectMany(m => index.Materials[m].Textures).Select(t => index.Assets[t].Name)
                .Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToList());
    }

    /// <summary>The record a mod keeps for <paramref name="model"/>: its root in the index's game version and
    /// the bundles its renderers reach. It carries no id until the mod adds it.</summary>
    public static GameModelItem Create(GameSearchIndex index, int model)
    {
        var found = index.Models[model];
        int own = found.Bundle;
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
        bundles.Remove(own);
        return new GameModelItem
        {
            Name = found.Name,
            Root = new GameAssetRef
            {
                GameBuild = index.CatalogVersion,
                LogicalBundle = index.Bundles[own],
                PathId = found.RootPathId,
                Name = found.Name,
            },
            Bundles = bundles.Select(b => index.Bundles[b]).OrderBy(b => b, StringComparer.Ordinal).ToList(),
        };
    }

    /// <summary>The roster outfit a game model is read as: its name as the stem, read straight from its root's
    /// bundle at that root with the recorded bundles. Its parts are the renderers under its root, each part
    /// pools alone, and it stays out of the sharing measurement, which reads the roster alone.</summary>
    public static Outfit OutfitOf(GameModelItem model) => new(0, model.Name, OutfitKind.Other)
    {
        // by the root's own path id: a bundle can file several roots of this name that draw different things
        Route = SubjectRoute.DirectBundle(model.Root.LogicalBundle, model.Name, model.Bundles.ToArray())
            .AtRoot(model.Root.PathId),
        DisplayName = model.Name,
        ItemName = model.Name,
        PartsPoolAlone = true,
    };

    /// <summary>Where a game model is in <paramref name="currentBuild"/>. In the version it was added in it is
    /// where it was recorded, with no index. In any other it is found again by name through that version's
    /// index: the container root of the same name at the recorded bundle (at its recorded path id where that
    /// bundle holds several), else the one item of that name anywhere, same-named roots that draw the very same
    /// things counting as one. None, more than one, or no index for that version is not found, and says why; a
    /// model is never bound to a different one by guess.</summary>
    /// <param name="index">The index of <paramref name="currentBuild"/>, or null where none has been read.</param>
    public static GameModelResolution Find(GameModelItem model, string currentBuild, GameSearchIndex? index)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (string.Equals(model.Root.GameBuild, currentBuild, StringComparison.Ordinal))
            return GameModelResolution.Found(AuthoredEditSession.Clone(model));
        if (index is null || !string.Equals(index.CatalogVersion, currentBuild, StringComparison.Ordinal))
            return new GameModelResolution(null, CoreStrings.GameModelNeedsSearch(model.Name),
                CoreStrings.PlanReasonGameModelNeedsSearch, CoreStrings.ImportReasonGameModelNeedsSearch(model.Name));

        bool Same(int m) => index.Models[m] is { Kind: FoundModelKind.Prefab } found
            && string.Equals(found.Name, model.Name, StringComparison.Ordinal);
        int bundle = index.BundleIndexOf(model.Root.LogicalBundle);
        var there = bundle < 0 ? new List<int>() : index.ModelsIn(bundle).Where(Same).ToList();
        if (there.Count > 1) there = there.Where(m => index.Models[m].RootPathId == model.Root.PathId).ToList();
        var candidates = there.Count == 1 ? there
            : Enumerable.Range(0, index.Models.Count).Where(Same).Select(m => ItemOf(index, m)).Distinct().Take(2)
                .ToList();
        return candidates.Count switch
        {
            1 => GameModelResolution.Found(WithId(Create(index, candidates[0]), model.Id)),
            0 => new GameModelResolution(null, CoreStrings.GameModelNotFound(model.Name),
                CoreStrings.PlanReasonGameModelNotFound, CoreStrings.ImportReasonGameModelNotFound(model.Name)),
            _ => new GameModelResolution(null, CoreStrings.GameModelAmbiguous(model.Name),
                CoreStrings.PlanReasonGameModelAmbiguous, CoreStrings.ImportReasonGameModelAmbiguous(model.Name)),
        };
    }

    private static GameModelItem WithId(GameModelItem model, string id)
    {
        model.Id = id;
        return model;
    }

    /// <summary>The index's model a record names in the index's own game version: its root, or -1.</summary>
    public static int ModelAt(GameSearchIndex index, GameModelItem model)
    {
        if (!string.Equals(model.Root.GameBuild, index.CatalogVersion, StringComparison.Ordinal)) return -1;
        int bundle = index.BundleIndexOf(model.Root.LogicalBundle);
        if (bundle < 0) return -1;
        foreach (int m in index.ModelsIn(bundle))
            if (index.Models[m] is { Kind: FoundModelKind.Prefab } found && found.RootPathId == model.Root.PathId)
                return m;
        return -1;
    }

    /// <summary>The same model: the same root in the same game version.</summary>
    public static bool SameModel(GameModelItem left, GameModelItem right) =>
        string.Equals(left.Root.GameBuild, right.Root.GameBuild, StringComparison.Ordinal)
        && string.Equals(left.Root.LogicalBundle, right.Root.LogicalBundle, StringComparison.OrdinalIgnoreCase)
        && left.Root.PathId == right.Root.PathId;
}

/// <summary>What tells one game model's item apart from other items of its name: how many parts it has and how
/// many vertices its meshes hold (each mesh object once), then, only where those do not tell the items of the
/// name apart, its material names, then its image names.</summary>
public sealed record GameModelDistinction(int Parts, int Vertices, IReadOnlyList<string>? Materials,
    IReadOnlyList<string>? Images);
