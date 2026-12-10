using System.Collections.Generic;
using System.Linq;

namespace Remold.Core.Search;

/// <summary>The other items whose parts use a mesh or an image: roster items in the order the reach was built
/// from, then game models by name, then scenes by name.</summary>
public sealed record GameSearchUsers<TOwner>(IReadOnlyList<TOwner> RosterItems, IReadOnlyList<int> GameModels,
    IReadOnlyList<int> Scenes)
    where TOwner : class
{
    public int Count => RosterItems.Count + GameModels.Count + Scenes.Count;
}

/// <summary>Who else draws what a part draws, told apart by what is shared: the part's mesh, and its images.
/// A mod overrides a mesh or an image itself, so an edit on a part shows on every other item whose parts use
/// the same mesh or image; the index knows them.</summary>
public sealed record GameSearchSharingAnswer<TOwner>(GameSearchUsers<TOwner> Mesh, GameSearchUsers<TOwner> Images)
    where TOwner : class;

public static class GameSearchSharing
{
    /// <summary>The items other than <paramref name="self"/> (the models or scenes standing for this item,
    /// <see cref="GameModelRules.ItemOf"/>) whose parts draw one of <paramref name="meshes"/>, and those whose
    /// parts bind one of <paramref name="images"/>, each object named by its exact identity in the index's game
    /// version: its bundle, its serialized file and its path id. An identity the index does not hold reaches
    /// nothing.</summary>
    public static GameSearchSharingAnswer<TOwner> OthersUsing<TOwner>(RosterReach<TOwner> reach,
        IEnumerable<(string Bundle, long PathId, int File)> meshes,
        IEnumerable<(string Bundle, long PathId, int File)> images,
        IReadOnlyCollection<int> self) where TOwner : class
    {
        var isItem = new Dictionary<int, bool>();
        return new GameSearchSharingAnswer<TOwner>(Users(meshes), Users(images));

        GameSearchUsers<TOwner> Users(IEnumerable<(string Bundle, long PathId, int File)> objects)
        {
            var index = reach.Index;
            var owners = new List<TOwner>();
            var byName = Comparer<int>.Create((a, b) =>
                string.Compare(index.Models[a].Name, index.Models[b].Name, System.StringComparison.OrdinalIgnoreCase)
                    is var named and not 0 ? named : a.CompareTo(b));
            var models = new SortedSet<int>(byName);
            var scenes = new SortedSet<int>(byName);
            foreach (var (bundle, pathId, file) in objects)
            {
                int asset = index.AssetAt(bundle, pathId, file);
                if (asset < 0) continue;
                foreach (int s in index.SlotsReaching(asset))
                {
                    foreach (var owner in reach.OwnersOfSlot(s))
                        if (!owners.Contains(owner)) owners.Add(owner);
                    // one item per set of same-named models that draw the very same things
                    int model = GameModelRules.ItemOf(index, index.Slots[s].Model);
                    if (self.Contains(model)) continue;
                    if (!isItem.TryGetValue(model, out bool item))
                        isItem[model] = item = GameModelRules.IsGameModel(reach, model);
                    if (item) models.Add(model);
                    else if (SceneRules.IsScene(index, model)) scenes.Add(model);
                }
            }
            return new GameSearchUsers<TOwner>(owners.OrderBy(reach.OrderOf).ToList(), models.ToList(),
                scenes.ToList());
        }
    }
}
