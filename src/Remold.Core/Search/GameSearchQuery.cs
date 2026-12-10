using System;
using System.Collections.Generic;
using System.Linq;

namespace Remold.Core.Search;

/// <summary>One item a search found and the names of its meshes or images that matched, distinct and sorted.
/// The item is a roster item (<see cref="Owner"/>), a game model (<see cref="Model"/>, an index into
/// <see cref="GameSearchIndex.Models"/>), a scene (<see cref="Scene"/>, an index into the same list), a single
/// mesh (<see cref="Mesh"/>, its index in <see cref="GameSearchIndex.Assets"/>) or a single image
/// (<see cref="Image"/>, the index of the texture that stands for it there); exactly one is set.</summary>
public sealed record GameSearchHit<TOwner>(TOwner? Owner, int Model, IReadOnlyList<string> Matched, int Image = -1,
    int Scene = -1, int Mesh = -1)
    where TOwner : class
{
    public bool IsGameModel => Owner is null && Model >= 0;
    public bool IsSingleImage => Image >= 0;
    public bool IsScene => Scene >= 0;
    public bool IsSingleMesh => Mesh >= 0;
}

/// <summary>
/// A search over the index answered as items. An item matches when every word of the query is contained,
/// without case and in any order, in the name of ONE mesh one of its parts draws
/// (<see cref="SearchMode.Meshes"/>), or of one image one of its parts binds or one sprite cut from such an
/// image (<see cref="SearchMode.Images"/>). A renderer is a part of each
/// roster item that owns it (<see cref="RosterReach{TOwner}"/>) and of the game model or scene it belongs to
/// (<see cref="GameModelRules.IsGameModel{TOwner}"/>, <see cref="SceneRules.IsScene"/>), same-named models and
/// scenes that draw the very same things being one item (<see cref="GameModelRules.ItemOf"/>). A single mesh
/// matches by its own name (<see cref="SingleMeshRules"/>), a single image by its own name or by the name of a
/// sprite cut from it (<see cref="SingleImageRules"/>). A match no item reaches is no hit.
/// </summary>
public static class GameSearchQuery
{
    /// <summary>Every item the query finds. The items that ARE what was searched for come first: single
    /// meshes in a mesh search, single images in an image search, by name. Then the items that hold a match:
    /// roster items in the order the reach was built from, then game models and scenes, each by name.</summary>
    public static IReadOnlyList<GameSearchHit<TOwner>> Run<TOwner>(RosterReach<TOwner> reach, string query,
        SearchMode mode) where TOwner : class
    {
        var index = reach.Index;
        var byOwner = new Dictionary<TOwner, SortedSet<string>>(ReferenceEqualityComparer.Instance);
        var byModel = new Dictionary<int, SortedSet<string>>();
        var byImage = new Dictionary<int, SortedSet<string>>();
        var byScene = new Dictionary<int, SortedSet<string>>();
        var byMesh = new Dictionary<int, SortedSet<string>>();
        var gameModel = new Dictionary<int, bool>();
        foreach (int asset in index.MatchingAssets(query, mode))
        {
            var found = index.Assets[asset];
            string name = found.Name;
            foreach (int s in index.SlotsReaching(asset))
            {
                foreach (var owner in reach.OwnersOfSlot(s))
                    Names(byOwner, owner).Add(name);
                // same-named models that draw the very same things are one item
                int model = GameModelRules.ItemOf(index, index.Slots[s].Model);
                if (!gameModel.TryGetValue(model, out bool isItem))
                    gameModel[model] = isItem = GameModelRules.IsGameModel(reach, model);
                if (isItem) Names(byModel, model).Add(name);
                else if (SceneRules.IsScene(index, model)) Names(byScene, model).Add(name);
            }
            // a mesh no item draws is an item of its own
            if (found.Kind == FoundAssetKind.Mesh && SingleMeshRules.IsSingleMesh(reach, asset))
                Names(byMesh, asset).Add(name);
            // an image no item binds is an item of its own; a sprite belongs to the sheet it is cut from
            int sheet = found.Kind == FoundAssetKind.Sprite ? found.Sheet : asset;
            if (sheet >= 0 && SingleImageRules.SingleImageOf(reach, sheet) is var image and >= 0)
                Names(byImage, image).Add(name);
        }

        var hits = new List<GameSearchHit<TOwner>>(byOwner.Count + byModel.Count + byScene.Count + byMesh.Count
            + byImage.Count);
        // a mesh search finds no single image and an image search no single mesh, so these two never interleave
        hits.AddRange(byMesh
            .OrderBy(pair => index.Assets[pair.Key].Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => pair.Key)
            .Select(pair => new GameSearchHit<TOwner>(null, -1, pair.Value.ToList(), Mesh: pair.Key)));
        hits.AddRange(byImage
            .OrderBy(pair => index.Assets[pair.Key].Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => pair.Key)
            .Select(pair => new GameSearchHit<TOwner>(null, -1, pair.Value.ToList(), pair.Key)));
        hits.AddRange(byOwner.OrderBy(pair => reach.OrderOf(pair.Key))
            .Select(pair => new GameSearchHit<TOwner>(pair.Key, -1, pair.Value.ToList())));
        hits.AddRange(byModel
            .OrderBy(pair => index.Models[pair.Key].Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => pair.Key)
            .Select(pair => new GameSearchHit<TOwner>(null, pair.Key, pair.Value.ToList())));
        hits.AddRange(byScene
            .OrderBy(pair => index.Models[pair.Key].Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => pair.Key)
            .Select(pair => new GameSearchHit<TOwner>(null, -1, pair.Value.ToList(), Scene: pair.Key)));
        return hits;

        static SortedSet<string> Names<TKey>(Dictionary<TKey, SortedSet<string>> map, TKey key) where TKey : notnull
        {
            if (!map.TryGetValue(key, out var set))
                map[key] = set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            return set;
        }
    }
}
