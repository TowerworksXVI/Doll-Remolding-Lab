using System;
using System.Collections.Generic;
using System.Linq;
using Remold.Core.Bundles;
using Remold.Core.Model;
using Remold.Core.Workbench;

namespace Remold.Core.Search;

/// <summary>
/// Which roster items reach each indexed renderer and asset, answered from the index and the catalog alone. An
/// item owns a renderer by the rules its own model is built by (<see cref="SubjectModelBuilder"/>): the
/// renderer is in one of the bundles the item's scope resolves (<see cref="SubjectScope.ScopeBundles"/>,
/// catalog only), and it is a renderer of the item's own container root or its name carries the item's mesh
/// prefix. A mesh is reached through the renderers drawing it, a texture through the materials binding it, a
/// sprite through its sheet. Nothing is read from the game files, and no item's model is built.
/// </summary>
public sealed class RosterReach<TOwner> where TOwner : class
{
    private readonly GameSearchIndex _index;
    private readonly List<TOwner>?[] _slotOwners;
    private readonly Dictionary<TOwner, int> _order;

    private RosterReach(GameSearchIndex index, List<TOwner>?[] slotOwners, Dictionary<TOwner, int> order)
    {
        _index = index;
        _slotOwners = slotOwners;
        _order = order;
    }

    public GameSearchIndex Index => _index;

    public static RosterReach<TOwner> Build(GameSearchIndex index, CatalogIndex catalog,
        IEnumerable<(Outfit Outfit, TOwner Owner)> subjects)
    {
        var owners = new List<TOwner>?[index.Slots.Count];
        var order = new Dictionary<TOwner, int>(ReferenceEqualityComparer.Instance);
        foreach (var (outfit, owner) in subjects)
        {
            order.TryAdd(owner, order.Count);
            string root = outfit.Route?.RootName ?? outfit.Stem;
            var scope = SubjectScope.Build(catalog, _ => null, outfit);
            foreach (string bundle in scope.ScopeBundles)
            {
                int b = index.BundleIndexOf(bundle);
                if (b < 0) continue;
                foreach (int model in index.ModelsIn(b))
                {
                    var found = index.Models[model];
                    bool rootClaim = found.Kind == FoundModelKind.Prefab
                        && string.Equals(found.Name, root, StringComparison.Ordinal);
                    foreach (int s in index.SlotsOf(model))
                    {
                        if (!rootClaim
                            && !index.Slots[s].Name.StartsWith(outfit.MeshPrefix, StringComparison.OrdinalIgnoreCase))
                            continue;
                        var list = owners[s] ??= new List<TOwner>();
                        if (!list.Contains(owner)) list.Add(owner);
                    }
                }
            }
        }
        return new RosterReach<TOwner>(index, owners, order);
    }

    /// <summary>Where <paramref name="owner"/> was in the list the reach was built from.</summary>
    public int OrderOf(TOwner owner) => _order.TryGetValue(owner, out int at) ? at : int.MaxValue;

    /// <summary>The roster items owning one renderer, in the order they were given.</summary>
    public IReadOnlyList<TOwner> OwnersOfSlot(int slot) =>
        (IReadOnlyList<TOwner>?)_slotOwners[slot] ?? Array.Empty<TOwner>();

    /// <summary>The roster items reaching <paramref name="asset"/>, in the order they were given; empty when
    /// no roster item does.</summary>
    public IReadOnlyList<TOwner> OwnersOf(int asset)
    {
        List<TOwner>? result = null;
        foreach (int s in _index.SlotsReaching(asset))
            if (_slotOwners[s] is { } list)
                foreach (var owner in list)
                    if (!(result ??= new List<TOwner>()).Contains(owner)) result.Add(owner);
        return (IReadOnlyList<TOwner>?)result ?? Array.Empty<TOwner>();
    }

    /// <summary>Whether any roster item owns a renderer of <paramref name="model"/>.</summary>
    public bool AnyOwnerOfModel(int model) => _index.SlotsOf(model).Any(s => _slotOwners[s] is { Count: > 0 });
}
