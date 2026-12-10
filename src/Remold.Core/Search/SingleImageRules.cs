using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Textures;
using ATTextureFormat = AssetsTools.NET.Texture.TextureFormat;

namespace Remold.Core.Search;

/// <summary>Whether a single image can be put into a mod, and if not, why.</summary>
public enum SingleImageDelivery
{
    Deliverable,

    /// <summary>The image's format has no hash a mod can match it by.</summary>
    NoOfflineHash,

    /// <summary>The image's format cannot be decoded for editing or encoded back.</summary>
    NotEditable,
}

/// <summary>Where a single image is in one install: the record as it holds there, or why it cannot be named,
/// as the sentence the Edit page shows, the clause a Build issue ends with and the reason an Import gives.</summary>
public sealed record SingleImageResolution(SingleImageItem? Current, string Problem, string PlanProblem,
    string ImportProblem)
{
    public static SingleImageResolution Found(SingleImageItem current) => new(current, "", "", "");
}

/// <summary>
/// What the index can offer as a single image: an image no part of any item binds, an item of one part that
/// has the image and no mesh. "Any item" is a roster item, a game model or a scene, so an image only a
/// scene's materials bind is no single image. An image is the image by its name, size and format: copies the
/// game stores under one name are one image, and it is a single image only where no item binds any of them.
/// A sprite belongs to the sheet it is cut from.
/// </summary>
public static class SingleImageRules
{
    private static readonly ConditionalWeakTable<GameSearchIndex, Dictionary<(string, int, int, int), int[]>> Copies = new();
    private static readonly ConditionalWeakTable<object, bool[]> Bound = new();

    /// <summary>Every texture of <paramref name="texture"/>'s name, size and format, in index order; the first
    /// stands for the image.</summary>
    public static IReadOnlyList<int> CopiesOf(GameSearchIndex index, int texture) =>
        Copies.GetValue(index, Group)[Key(index.Assets[texture])];

    private static (string, int, int, int) Key(FoundAsset asset) => (asset.Name, asset.Width, asset.Height, asset.Format);

    private static Dictionary<(string, int, int, int), int[]> Group(GameSearchIndex index)
    {
        var groups = new Dictionary<(string, int, int, int), List<int>>();
        for (int a = 0; a < index.Assets.Count; a++)
        {
            if (index.Assets[a].Kind != FoundAssetKind.Texture) continue;
            var key = Key(index.Assets[a]);
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<int>();
            list.Add(a);
        }
        return groups.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray());
    }

    /// <summary>Whether a part of some item binds <paramref name="texture"/> itself: a renderer a roster item
    /// owns, a renderer of a game model, or a renderer of a scene draws with a material that binds it.</summary>
    public static bool BoundByItem<TOwner>(RosterReach<TOwner> reach, int texture) where TOwner : class =>
        Bound.GetValue(reach, _ => Mark(reach))[texture];

    private static bool[] Mark<TOwner>(RosterReach<TOwner> reach) where TOwner : class
    {
        var index = reach.Index;
        var bound = new bool[index.Assets.Count];
        var isItem = new Dictionary<int, bool>();
        for (int s = 0; s < index.Slots.Count; s++)
        {
            var slot = index.Slots[s];
            bool item = reach.OwnersOfSlot(s).Count > 0;
            if (!item)
            {
                if (!isItem.TryGetValue(slot.Model, out item))
                    isItem[slot.Model] = item = index.Models[slot.Model].Kind == FoundModelKind.Scene
                        || GameModelRules.IsGameModel(reach, slot.Model);
            }
            if (!item) continue;
            foreach (int m in slot.Materials)
                if (m >= 0)
                    foreach (int t in index.Materials[m].Textures) bound[t] = true;
        }
        return bound;
    }

    /// <summary>The texture that stands for <paramref name="texture"/>'s image where that image is a single
    /// image, else -1.</summary>
    public static int SingleImageOf<TOwner>(RosterReach<TOwner> reach, int texture) where TOwner : class
    {
        var index = reach.Index;
        if (index.Assets[texture].Kind != FoundAssetKind.Texture) return -1;
        var copies = CopiesOf(index, texture);
        return copies.Any(copy => BoundByItem(reach, copy)) ? -1 : copies[0];
    }

    /// <summary>Whether an image of this kind can be put into a mod: hashed offline by its format, and decoded
    /// and encoded back for editing. It is read by its exact identity in whichever serialized file of its
    /// bundle holds it.</summary>
    public static SingleImageDelivery Delivery(FoundAsset image)
    {
        var format = (ATTextureFormat)image.Format;
        if (TextureHash.Dxgi(format, srgb: false) is null) return SingleImageDelivery.NoOfflineHash;
        return TextureCodec.IsSupported(format) ? SingleImageDelivery.Deliverable : SingleImageDelivery.NotEditable;
    }

    /// <summary>Whether every copy of an image can be put into a mod.</summary>
    public static SingleImageDelivery Delivery(GameSearchIndex index, int texture) =>
        CopiesOf(index, texture).Select(copy => Delivery(index.Assets[copy]))
            .FirstOrDefault(delivery => delivery != SingleImageDelivery.Deliverable, SingleImageDelivery.Deliverable);

    /// <summary>The record a mod keeps for <paramref name="texture"/>'s image: its name, size and format, and
    /// every copy in the index's game version. It carries no id until the mod adds it.</summary>
    public static SingleImageItem Create(GameSearchIndex index, int texture)
    {
        var image = index.Assets[texture];
        return new SingleImageItem
        {
            Name = image.Name,
            Width = image.Width,
            Height = image.Height,
            Format = image.Format,
            Images = CopiesOf(index, texture).Select(copy => new GameAssetRef
            {
                GameBuild = index.CatalogVersion,
                LogicalBundle = index.Bundles[index.Assets[copy].Bundle],
                PathId = index.Assets[copy].PathId,
                Name = index.Assets[copy].Name,
                File = index.Assets[copy].File,
            }).ToList(),
        };
    }

    /// <summary>Where a single image is in <paramref name="currentBuild"/>. In the version it was added in it
    /// is where it was recorded, with no index. In any other it is found again by its name, size and format
    /// through that version's index, every copy of them; none, or no index for that version, is not found and
    /// says why. It is never bound to a different image by guess.</summary>
    /// <param name="index">The index of <paramref name="currentBuild"/>, or null where none has been read.</param>
    public static SingleImageResolution Find(SingleImageItem image, string currentBuild, GameSearchIndex? index)
    {
        ArgumentNullException.ThrowIfNull(image);
        // the roster test, on the image's own name, before anything is read
        if (Bundles.RosterBlacklist.IsBlacklisted(image.Name))
            return new SingleImageResolution(null, CoreStrings.SingleImageNotFound(image.Name),
                CoreStrings.PlanReasonSingleImageNotFound, CoreStrings.ImportReasonSingleImageNotFound(image.Name));
        if (image.Images.Count > 0
            && string.Equals(image.Images[0].GameBuild, currentBuild, StringComparison.Ordinal))
            return SingleImageResolution.Found(AuthoredEditSession.Clone(image));
        if (index is null || !string.Equals(index.CatalogVersion, currentBuild, StringComparison.Ordinal))
            return new SingleImageResolution(null, CoreStrings.SingleImageNeedsSearch(image.Name),
                CoreStrings.PlanReasonSingleImageNeedsSearch, CoreStrings.ImportReasonSingleImageNeedsSearch(image.Name));
        int first = -1;
        for (int a = 0; a < index.Assets.Count && first < 0; a++)
            if (index.Assets[a] is { Kind: FoundAssetKind.Texture } asset
                && string.Equals(asset.Name, image.Name, StringComparison.Ordinal)
                && asset.Width == image.Width && asset.Height == image.Height && asset.Format == image.Format)
                first = a;
        if (first < 0)
            return new SingleImageResolution(null, CoreStrings.SingleImageNotFound(image.Name),
                CoreStrings.PlanReasonSingleImageNotFound, CoreStrings.ImportReasonSingleImageNotFound(image.Name));
        var found = Create(index, first);
        found.Id = image.Id;
        return SingleImageResolution.Found(found);
    }

    /// <summary>The same image: the same copies in the same game build.</summary>
    public static bool SameImage(SingleImageItem left, SingleImageItem right) =>
        left.Images.Count == right.Images.Count
        && left.Images.Zip(right.Images).All(pair =>
            string.Equals(pair.First.GameBuild, pair.Second.GameBuild, StringComparison.Ordinal)
            && string.Equals(pair.First.LogicalBundle, pair.Second.LogicalBundle, StringComparison.OrdinalIgnoreCase)
            && pair.First.PathId == pair.Second.PathId && pair.First.File == pair.Second.File);
}
