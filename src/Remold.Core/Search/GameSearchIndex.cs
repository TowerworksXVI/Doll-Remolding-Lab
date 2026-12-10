using System;
using System.Collections.Generic;
using System.Linq;

namespace Remold.Core.Search;

/// <summary>What a found object is.</summary>
public enum FoundAssetKind : byte
{
    Mesh = 1,
    Texture = 2,
    /// <summary>A rectangle cut from a texture sheet (<see cref="FoundAsset.Sheet"/>).</summary>
    Sprite = 3,
}

/// <summary>What kind of thing draws a found object.</summary>
public enum FoundModelKind : byte
{
    /// <summary>A prefab root the bundle files in its container.</summary>
    Prefab = 1,
    /// <summary>Every renderer of one scene.</summary>
    Scene = 2,
    /// <summary>A top-level object of a prefab bundle that the bundle does not file in its container. The
    /// subject reader reaches a prefab only through a filed root, so this is never an item of its own.</summary>
    Unfiled = 3,
}

/// <summary>One Mesh, Texture2D or Sprite of the game. Its identity is the logical bundle, the serialized
/// file inside it and the path id; the name is display data, and the game ships distinct objects under one
/// name.</summary>
/// <param name="Bundle">Index into <see cref="GameSearchIndex.Bundles"/>.</param>
/// <param name="File">The serialized file inside the bundle. The readers read an object in any of them by
/// its exact identity; the prefab route a game model's parts are read by follows a renderer's mesh into the
/// first file of its bundle only, so only a first-file mesh is a game model's (<see cref="IsDeliverable"/>).</param>
/// <param name="Width">Texture: width in pixels. Sprite: its rectangle's width. Mesh: vertex count.</param>
/// <param name="Height">Texture: height in pixels. Sprite: its rectangle's height. Mesh: 1 when the mesh
/// carries a skin (bone hashes), else 0.</param>
/// <param name="Format">Texture: Unity <c>m_TextureFormat</c>. Otherwise 0.</param>
/// <param name="Sheet">Sprite: the index of the texture it is cut from, or -1 when that texture is not in
/// the index. Otherwise -1.</param>
public readonly record struct FoundAsset(FoundAssetKind Kind, string Name, int Bundle, int File, long PathId,
    int Width, int Height, int Format, int Sheet)
{
    public bool IsDeliverable => File == 0;
    public bool IsSkinnedMesh => Kind == FoundAssetKind.Mesh && Height != 0;
    public int VertexCount => Kind == FoundAssetKind.Mesh ? Width : 0;
}

/// <summary>One material: its identity and the indexed textures it binds.</summary>
public readonly record struct FoundMaterial(string Name, int Bundle, int File, long PathId, int[] Textures);

/// <summary>One model: a prefab root, a scene, or an unfiled top-level object.</summary>
/// <param name="RootPathId">The root GameObject's path id in file 0 (0 for a scene).</param>
public readonly record struct FoundModel(string Name, FoundModelKind Kind, int Bundle, long RootPathId);

/// <summary>One renderer of a model, reduced to what it draws: the renderer GameObject's name (empty in a
/// scene), whether it is a skinned renderer, the mesh it draws and its ordered materials (-1 for an empty or
/// unindexed material position). A renderer is a slot of every model whose root it sits under, and of the
/// only filed root of a bundle filing one, which owns the whole file as the subject reader reads it.</summary>
public readonly record struct FoundSlot(int Model, string Name, bool Skinned, int Mesh, int[] Materials);

/// <summary>What a search looks for: the meshes items draw, or the images they bind.</summary>
public enum SearchMode
{
    Meshes,
    Images,
}

/// <summary>
/// The game-wide name index: every Mesh, Texture2D and Sprite the game ships, each with its exact identity,
/// and what uses each one (materials that bind a texture, renderers that draw a mesh, the model a renderer
/// belongs to). Built by one walk of every logical bundle (<see cref="GameSearchIndexBuilder"/>), stored per
/// catalog version (<see cref="GameSearchIndexStore"/>) and read whole. Immutable once built, so any
/// thread may query it.
/// </summary>
public sealed class GameSearchIndex
{
    public string CatalogVersion { get; }
    public IReadOnlyList<string> Bundles { get; }
    public IReadOnlyList<FoundAsset> Assets { get; }
    public IReadOnlyList<FoundMaterial> Materials { get; }
    public IReadOnlyList<FoundModel> Models { get; }
    public IReadOnlyList<FoundSlot> Slots { get; }

    private readonly int[][] _slotsByMesh;
    private readonly int[][] _materialsByTexture;
    private readonly int[][] _slotsByMaterial;
    private readonly int[][] _slotsByModel;
    private readonly int[] _spritesBySheet;
    private readonly Dictionary<string, int> _bundleIndex;
    private readonly Dictionary<(int Bundle, int File, long PathId), int> _assetIndex;
    private readonly Dictionary<int, int[]> _modelsByBundle;

    public GameSearchIndex(string catalogVersion, IReadOnlyList<string> bundles,
        IReadOnlyList<FoundAsset> assets, IReadOnlyList<FoundMaterial> materials,
        IReadOnlyList<FoundModel> models, IReadOnlyList<FoundSlot> slots)
    {
        CatalogVersion = catalogVersion;
        Bundles = bundles;
        Assets = assets;
        Materials = materials;
        Models = models;
        Slots = slots;

        _bundleIndex = new Dictionary<string, int>(bundles.Count, StringComparer.Ordinal);
        for (int i = 0; i < bundles.Count; i++) _bundleIndex[bundles[i]] = i;
        _assetIndex = new Dictionary<(int, int, long), int>(assets.Count);
        for (int i = 0; i < assets.Count; i++)
            _assetIndex[(assets[i].Bundle, assets[i].File, assets[i].PathId)] = i;

        var byMesh = Lists(assets.Count);
        var byMaterial = Lists(materials.Count);
        var byModel = Lists(models.Count);
        for (int s = 0; s < slots.Count; s++)
        {
            var slot = slots[s];
            if (slot.Mesh >= 0) byMesh[slot.Mesh].Add(s);
            byModel[slot.Model].Add(s);
            foreach (int m in slot.Materials.Distinct())
                if (m >= 0) byMaterial[m].Add(s);
        }
        var byTexture = Lists(assets.Count);
        for (int m = 0; m < materials.Count; m++)
            foreach (int t in materials[m].Textures.Distinct())
                byTexture[t].Add(m);
        _spritesBySheet = new int[assets.Count];
        foreach (var asset in assets)
            if (asset.Kind == FoundAssetKind.Sprite && asset.Sheet >= 0) _spritesBySheet[asset.Sheet]++;
        _slotsByMesh = byMesh.Select(l => l.ToArray()).ToArray();
        _materialsByTexture = byTexture.Select(l => l.ToArray()).ToArray();
        _slotsByMaterial = byMaterial.Select(l => l.ToArray()).ToArray();
        _slotsByModel = byModel.Select(l => l.ToArray()).ToArray();
        _modelsByBundle = Enumerable.Range(0, models.Count).GroupBy(m => models[m].Bundle)
            .ToDictionary(g => g.Key, g => g.ToArray());

        static List<int>[] Lists(int n)
        {
            var lists = new List<int>[n];
            for (int i = 0; i < n; i++) lists[i] = new List<int>();
            return lists;
        }
    }

    /// <summary>The bundle's index, or -1 when the index holds no such bundle.</summary>
    public int BundleIndexOf(string logicalBundle) =>
        _bundleIndex.TryGetValue(logicalBundle, out int i) ? i : -1;

    /// <summary>The asset at an exact identity, or -1.</summary>
    public int AssetAt(string logicalBundle, long pathId, int file = 0) =>
        BundleIndexOf(logicalBundle) is var b and >= 0 && _assetIndex.TryGetValue((b, file, pathId), out int a)
            ? a : -1;

    /// <summary>The renderers that draw this mesh.</summary>
    public IReadOnlyList<int> SlotsDrawing(int mesh) => _slotsByMesh[mesh];

    /// <summary>The materials that bind this texture.</summary>
    public IReadOnlyList<int> MaterialsBinding(int texture) => _materialsByTexture[texture];

    /// <summary>The renderers that draw with this material.</summary>
    public IReadOnlyList<int> SlotsUsing(int material) => _slotsByMaterial[material];

    /// <summary>The renderers of one model.</summary>
    public IReadOnlyList<int> SlotsOf(int model) => _slotsByModel[model];

    /// <summary>The models whose bundle is <paramref name="bundle"/>.</summary>
    public IReadOnlyList<int> ModelsIn(int bundle) =>
        _modelsByBundle.TryGetValue(bundle, out var m) ? m : Array.Empty<int>();

    /// <summary>How many indexed sprites are cut from this texture.</summary>
    public int SpritesOnSheet(int texture) => _spritesBySheet[texture];

    /// <summary>The renderers an asset reaches: a mesh's own renderers; a texture's through every material
    /// binding it; a sprite's through its sheet.</summary>
    public IEnumerable<int> SlotsReaching(int asset)
    {
        var a = Assets[asset];
        switch (a.Kind)
        {
            case FoundAssetKind.Mesh:
                return _slotsByMesh[asset];
            case FoundAssetKind.Texture:
                return _materialsByTexture[asset].SelectMany(m => _slotsByMaterial[m]).Distinct();
            default:
                return a.Sheet >= 0 ? SlotsReaching(a.Sheet) : Array.Empty<int>();
        }
    }

    /// <summary>The models an asset is used by, distinct, in index order.</summary>
    public IReadOnlyList<int> ModelsUsing(int asset) =>
        SlotsReaching(asset).Select(s => Slots[s].Model).Distinct().OrderBy(m => m).ToList();

    /// <summary>The words of a query: what white space separates. A name matches when it contains every one
    /// of them, compared without case, wherever each sits in the name and in whatever order.</summary>
    public static string[] QueryWords(string query) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Every asset a search in <paramref name="mode"/> looks at whose name contains every word of
    /// <paramref name="query"/> (<see cref="QueryWords"/>), in index order: meshes for
    /// <see cref="SearchMode.Meshes"/>, textures and sprites for <see cref="SearchMode.Images"/>. A query of
    /// nothing but white space finds nothing.</summary>
    public IReadOnlyList<int> MatchingAssets(string query, SearchMode mode)
    {
        var words = QueryWords(query);
        var hits = new List<int>();
        if (words.Length == 0) return hits;
        for (int a = 0; a < Assets.Count; a++)
        {
            var asset = Assets[a];
            bool kind = mode == SearchMode.Meshes
                ? asset.Kind == FoundAssetKind.Mesh
                : asset.Kind is FoundAssetKind.Texture or FoundAssetKind.Sprite;
            if (!kind) continue;
            bool all = true;
            foreach (string word in words)
                if (!asset.Name.Contains(word, StringComparison.OrdinalIgnoreCase)) { all = false; break; }
            if (all) hits.Add(a);
        }
        return hits;
    }
}
