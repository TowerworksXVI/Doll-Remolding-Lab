using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Remold.Core.Bundles;
using Remold.Core.Mesh;
using Remold.Core.Textures;

namespace Remold.Core.Workbench;

/// <summary>
/// The persistent, async preview cache for the Outfit Workbench: a decoded Texture2D (base mip, BGRA)
/// downscaled to fit <see cref="MaxDim"/>×<see cref="MaxDim"/> and written as a PNG under
/// <c>%LOCALAPPDATA%\DollRemoldingLab\thumbs\&lt;catalogVersion&gt;\&lt;bundleId&gt;\&lt;textureName&gt;.png</c>.
/// Recipe mesh previews share that version directory under
/// <c>meshes8\&lt;bundleId&gt;\&lt;meshName&gt;.&lt;textureDigest&gt;.png</c>, with a vertex-count sidecar so a cache hit can populate the inspector without reopening the game bundle.
///
/// <para><b>Keying.</b> catalog version + source bundle + asset name — the same (bundle, name) identity the
/// texture targets use, so two same-named maps from DIFFERENT bundles are distinct thumbs. Bundle and name are
/// filesystem-safe in this game; any stray invalid char maps to <c>_</c>, whose unlikely collision would only
/// reuse one thumb for the other.</para>
///
/// <para><b>Failure is never cached.</b> A deobfuscation miss, an absent texture, or a decode fault returns
/// <c>null</c> and writes nothing — a transient sharing lock while the game runs must not poison the cache.
/// Callers show a placeholder and re-try on re-selection.</para>
///
/// <para>Thumbs are never upscaled: a texture already within <see cref="MaxDim"/> in both dimensions is copied
/// at native size, only larger maps scale down, aspect preserved.</para>
///
/// <para>Thread-safe: every write is pure over the filesystem, and atomic (temp + move), so a concurrent
/// reader never sees a half-written PNG. The only instance state records which version directories this
/// instance has swept for orphaned temps, so the sweep runs at most once per directory.</para>
/// </summary>
public sealed class ThumbnailCache
{
    /// <summary>The thumbnail fits within this many pixels on its longest side (~256px).</summary>
    public const int MaxDim = 256;

    // Windows reserves the DOS device names: a file OR directory whose stem case-insensitively equals one is
    // unopenable, so a texture literally named "CON"/"NUL"/… must be prefixed to become a writable thumb.
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly string _root;

    // Version dirs this instance has swept for orphaned temps (first-write-wins → sweep once per dir).
    private readonly ConcurrentDictionary<string, byte> _sweptDirs = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="rootOverride">Cache root; defaults to the regenerable-cache thumbs dir
    /// (<see cref="LabPaths.ThumbnailRoot"/>, <c>%LOCALAPPDATA%\DollRemoldingLab\thumbs</c>). Tests pass a temp dir.</param>
    public ThumbnailCache(string? rootOverride = null)
    {
        _root = rootOverride ?? LabPaths.ThumbnailRoot;
    }

    /// <summary>The on-disk path a thumb for this texture would live at, whether or not it exists yet. Bundle
    /// identity scopes it: the game carries same-named textures in different bundles as distinct
    /// assets.</summary>
    /// <param name="which">The texture's exact identity where the caller holds it: a bundle can ship several
    /// textures of one name, and a thumb keyed on the name alone would show whichever was read first. Its
    /// path id joins the key; a read by name keeps the name's own key.</param>
    public string PathFor(string bundleId, string textureName, string catalogVersion,
        BundleReader.TextureRef which = default) =>
        Path.Combine(_root, Sanitize(catalogVersion), Sanitize(bundleId), TextureStem(textureName, which) + ".png");

    private static string TextureStem(string textureName, BundleReader.TextureRef which) =>
        Sanitize(textureName) + (which.PathId == 0 ? ""
            : ".path-" + which.PathId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + (which.File == 0 ? "" : ".file-" + which.File.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>The read a thumb is made from: the exact object where one is named, else the first texture
    /// of the name.</summary>
    private static BundleReader.TextureRef ReadOf(string textureName, BundleReader.TextureRef which) =>
        which.PathId != 0 ? which : BundleReader.TextureRef.ByName(textureName);

    /// <summary>A cache hit: the thumb path if the PNG already exists, else null. Fast — one <c>File.Exists</c>,
    /// no deobfuscate. The batch calls this first to skip deobfuscating a bundle whose thumbs are all cached.</summary>
    public string? TryGetCachedPath(string bundleId, string textureName, string catalogVersion,
        BundleReader.TextureRef which = default)
    {
        var p = PathFor(bundleId, textureName, catalogVersion, which);
        return File.Exists(p) ? p : null;
    }

    /// <summary>A texture thumbnail plus the source texture's dimensions. The dimensions travel beside the
    /// thumbnail because the cached PNG is downscaled and cannot answer the card's size line.</summary>
    public readonly record struct TextureThumb(string Path, int Width, int Height);

    private string TextureDimensionsPathFor(string bundleId, string textureName, string catalogVersion,
        BundleReader.TextureRef which) =>
        Path.ChangeExtension(PathFor(bundleId, textureName, catalogVersion, which), ".dimensions");

    public TextureThumb? TryGetCachedTexture(string bundleId, string textureName, string catalogVersion,
        BundleReader.TextureRef which = default)
    {
        string path = PathFor(bundleId, textureName, catalogVersion, which);
        string dimensions = TextureDimensionsPathFor(bundleId, textureName, catalogVersion, which);
        if (!File.Exists(path) || !File.Exists(dimensions)) return null;
        try
        {
            var pieces = File.ReadAllText(dimensions).Split('x');
            if (pieces.Length == 2 && int.TryParse(pieces[0], out int width) && width > 0
                && int.TryParse(pieces[1], out int height) && height > 0)
                return new TextureThumb(path, width, height);
        }
        catch { /* incomplete or unreadable metadata is a cache miss */ }
        return null;
    }

    /// <summary>The cached mesh-preview PNG and the original mesh's vertex count.</summary>
    public readonly record struct MeshThumb(string Path, int VertexCount);

    /// <summary>The on-disk PNG path for a recipe mesh rendered with these submesh textures. Bundle identity
    /// is part of the key because the game carries same-named mesh copies in different bundles. The
    /// <paramref name="submeshTextures"/> join the key as a digest of their pixels, so two parts that share one
    /// game mesh but sample different maps are two entries, and no caller can store a render under a key that
    /// does not name what it sampled. The <c>meshes8</c> directory is the render-format discriminator:
    /// textured, Blender-handed and scene-rest-uprighted like the export. A change to what a render bakes in
    /// must bump it, which orphans the old renders instead of serving them (<c>meshes7</c> keyed no texture
    /// identity and served one owner's maps for every owner of a shared mesh). A selector
    /// <paramref name="which"/> other than a read by name joins the key, since it selects among same-named
    /// copies (<see cref="MeshSelector"/>).</summary>
    public string MeshPathFor(string bundleId, string meshName, string catalogVersion,
        IReadOnlyList<MeshPreviewRenderer.PreviewTexture?>? submeshTextures, MeshSelector which = default) =>
        Path.Combine(MeshDirFor(bundleId, catalogVersion),
            MeshStem(meshName, which) + "." + TextureDigest(submeshTextures) + ".png");

    private string MeshDirFor(string bundleId, string catalogVersion) =>
        Path.Combine(_root, Sanitize(catalogVersion), "meshes8", Sanitize(bundleId));

    private static string MeshStem(string meshName, MeshSelector which) =>
        Sanitize(meshName) + (which == default ? "" : "." + Sanitize(which.Token));

    // The vertex count is a property of the geometry alone, so its sidecar carries no texture digest: every
    // textured render of one mesh shares it, and the count-only read needs no samplers to find it.
    private string MeshCountPathFor(string bundleId, string meshName, string catalogVersion, MeshSelector which = default) =>
        Path.Combine(MeshDirFor(bundleId, catalogVersion), MeshStem(meshName, which) + ".vertices");

    /// <summary>The texture part of a mesh key: a digest over each submesh position's sampler, in order,
    /// with an absent sampler distinct from any present one and a shorter list distinct from a longer one.
    /// Equal digests mean the renderer would sample identical pixels at every position.</summary>
    internal static string TextureDigest(IReadOnlyList<MeshPreviewRenderer.PreviewTexture?>? submeshTextures)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[12];
        int count = submeshTextures?.Count ?? 0;
        BinaryPrimitives.WriteInt32LittleEndian(header, count);
        hash.AppendData(header[..4]);
        for (int i = 0; i < count; i++)
        {
            if (submeshTextures![i] is not { } texture)
            {
                BinaryPrimitives.WriteInt32LittleEndian(header, -1);
                hash.AppendData(header[..4]);
                continue;
            }
            BinaryPrimitives.WriteInt32LittleEndian(header, texture.Width);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], texture.Height);
            BinaryPrimitives.WriteInt32LittleEndian(header[8..], texture.Pixels.Length);
            hash.AppendData(header);
            hash.AppendData(MemoryMarshal.AsBytes(texture.Pixels.AsSpan()));
        }
        return Convert.ToHexString(hash.GetHashAndReset(), 0, 16).ToLowerInvariant();
    }

    /// <summary>A mesh cache hit requires both the PNG rendered with exactly these submesh textures and the
    /// mesh's parseable vertex-count sidecar. A partial/crashed write is a miss and will be regenerated from
    /// the game bundle.</summary>
    public MeshThumb? TryGetCachedMesh(string bundleId, string meshName, string catalogVersion,
        IReadOnlyList<MeshPreviewRenderer.PreviewTexture?>? submeshTextures, MeshSelector which = default)
    {
        var path = MeshPathFor(bundleId, meshName, catalogVersion, submeshTextures, which);
        if (!File.Exists(path)) return null;
        return TryGetCachedVertexCount(bundleId, meshName, catalogVersion, which) is { } count
            ? new MeshThumb(path, count) : null;
    }

    /// <summary>The cached original vertex count of a mesh some textured render has already stored, or
    /// null. Reads no PNG and needs no samplers: the count-only route.</summary>
    public int? TryGetCachedVertexCount(string bundleId, string meshName, string catalogVersion,
        MeshSelector which = default)
    {
        var countPath = MeshCountPathFor(bundleId, meshName, catalogVersion, which);
        if (!File.Exists(countPath)) return null;
        try
        {
            if (int.TryParse(File.ReadAllText(countPath), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int count) && count >= 0)
                return count;
        }
        catch { /* an unreadable sidecar is a cache miss */ }
        return null;
    }

    /// <summary>A mesh preview rendered but NOT persisted: the PNG bytes and the original vertex count.</summary>
    public readonly record struct MeshRender(byte[] Png, int VertexCount);

    /// <summary>Decode the recipe-named mesh from an already-deobfuscated bundle, render it, and atomically
    /// cache the PNG plus original vertex count. Any failure returns null and leaves no valid cache entry.
    /// <paramref name="submeshTextures"/> feeds the renderer's per-submesh base-color sampling, is baked
    /// into the cached PNG, and keys it (<see cref="MeshPathFor"/>).
    ///
    /// <para><b>Vanilla renders only.</b> The cache is install-wide and outlives any one project, so a render
    /// sampling ANY edited or authored map goes through <see cref="RenderMeshThumb"/>, which neither reads
    /// nor writes it: those pixels belong to one project.</para></summary>
    public MeshThumb? EnsureMeshThumb(byte[] deobfuscatedBundle, string bundleId, string meshName, string catalogVersion,
        IReadOnlyList<MeshPreviewRenderer.PreviewTexture?>? submeshTextures = null, MeshSelector which = default)
    {
        var hit = TryGetCachedMesh(bundleId, meshName, catalogVersion, submeshTextures, which);
        if (hit is not null) return hit;

        try
        {
            var render = RenderMesh(deobfuscatedBundle, meshName, submeshTextures, which);
            if (render is not { } r) return null;
            using var image = r.Image;
            return WriteMeshThumb(image, bundleId, meshName, catalogVersion, r.VertexCount,
                submeshTextures, which);
        }
        catch { return null; }
    }

    /// <summary>The vertex count of a bundled mesh, decoded WITHOUT rendering and WITHOUT touching the
    /// persisted cache in either direction. The route for a caller that needs only the number: a render
    /// would have to run untextured here, and caching that under the game-identity key would serve an
    /// untextured picture to every later textured ask. Null when the bundle carries no such mesh.</summary>
    public static int? MeshVertexCount(byte[] deobfuscatedBundle, string meshName, MeshSelector which = default)
    {
        try
        {
            var field = new BundleReader().GetMeshField(deobfuscatedBundle, meshName, which);
            return field is null ? null : UnityMesh.Decode(field).VertexCount;
        }
        catch { return null; }
    }

    /// <summary>Render a mesh preview to PNG bytes WITHOUT touching the persisted cache — neither a hit nor
    /// a write. The route for a render whose maps are the modder's own (see <see cref="EnsureMeshThumb"/>):
    /// those pixels belong to one project, and this cache is shared by every project. Null on any
    /// decode/render failure, exactly as the cached route.</summary>
    public MeshRender? RenderMeshThumb(byte[] deobfuscatedBundle, string meshName,
        IReadOnlyList<MeshPreviewRenderer.PreviewTexture?>? submeshTextures = null, MeshSelector which = default)
    {
        try
        {
            var render = RenderMesh(deobfuscatedBundle, meshName, submeshTextures, which);
            if (render is not { } r) return null;
            using var image = r.Image;
            using var stream = new MemoryStream();
            image.SaveAsPng(stream, TextureExport.FastPng);
            return new MeshRender(stream.ToArray(), r.VertexCount);
        }
        catch { return null; }
    }

    /// <summary>The shared render core both mesh routes run: decode the selected Mesh, upright, and
    /// rasterize. The caller owns the returned image. Null when the bundle carries no such mesh.</summary>
    private static (Image<Rgba32> Image, int VertexCount)? RenderMesh(byte[] deobfuscatedBundle, string meshName,
        IReadOnlyList<MeshPreviewRenderer.PreviewTexture?>? submeshTextures, MeshSelector which)
    {
        var field = new BundleReader().GetMeshField(deobfuscatedBundle, meshName, which);
        if (field is null) return null;
        var mesh = UnityMesh.Decode(field);
        // Prefab-shipped lying-down bodies render 90° wrong from raw bind space; the mesh's own bundle
        // carries the scene rig the export path uses, so the thumb applies the SAME snap. Character
        // parts have no SMR in their bundles, and a scene-less smr bundle degrades to the raw render.
        try
        {
            var skin = MeshSkin.Decode(field);
            if (skin.IsSkinned
                && Skeleton.SceneRig.TryRead(deobfuscatedBundle, meshName, skin, which)?.Uprighting is { } g)
                mesh = RestBake.Apply(mesh, g);
        }
        catch { /* preview-only nicety — a rig read failure keeps the raw render */ }
        return (MeshPreviewRenderer.Render(mesh, MaxDim, submeshTextures), mesh.VertexCount);
    }

    /// <summary>Ensure a thumb exists for a bundled texture, deobfuscating on demand. No-ops fast on a cache
    /// hit, never deobfuscating. Returns the PNG path, or null on any failure (not cached). The
    /// single-call convenience; the batch uses the byte[] overload to reuse one deobfuscated bundle across
    /// all its textures.</summary>
    public string? EnsureThumb(Func<string, byte[]?> tryDeobfuscate, string bundleId, string textureName, string catalogVersion,
        BundleReader.TextureRef which = default)
    {
        var hit = TryGetCachedPath(bundleId, textureName, catalogVersion, which);
        if (hit is not null) return hit;

        byte[]? deobfuscated;
        try { deobfuscated = tryDeobfuscate(bundleId); }
        catch { deobfuscated = null; }
        if (deobfuscated is null) return null;   // deobfuscation failure — not cached, retried on re-selection

        return EnsureThumb(deobfuscated, bundleId, textureName, catalogVersion, which);
    }

    /// <summary>Ensure a thumb exists from an already-deobfuscated bundle. No-ops fast on a cache hit. The
    /// <paramref name="bundleId"/> scopes the cache path only; the decode uses the supplied bytes. Returns
    /// the PNG path, or null if the texture is absent or won't decode.</summary>
    public string? EnsureThumb(byte[] deobfuscatedBundle, string bundleId, string textureName, string catalogVersion,
        BundleReader.TextureRef which = default)
        => EnsureTextureThumb(deobfuscatedBundle, bundleId, textureName, catalogVersion, which)?.Path;

    /// <summary>The batch form: ensures both pixels and source dimensions from bytes the caller already
    /// deobfuscated once for every missing texture in the bundle.</summary>
    public TextureThumb? EnsureTextureThumb(byte[] deobfuscatedBundle, string bundleId,
        string textureName, string catalogVersion, BundleReader.TextureRef which = default)
    {
        var hit = TryGetCachedTexture(bundleId, textureName, catalogVersion, which);
        if (hit is not null) return hit;

        try
        {
            var dec = new BundleReader().GetTexture(deobfuscatedBundle, ReadOf(textureName, which));
            if (dec is null) return null;   // texture not in this bundle — not cached
            // GetTexture returns Unity's native bottom-up rows; flip to top-down like TextureExport does.
            return WriteTextureThumb(dec.Value.Bgra, dec.Value.Width, dec.Value.Height, flip: true,
                bundleId, textureName, catalogVersion, which);
        }
        catch { return null; }   // decode fault — never cached
    }

    // Edited maps are re-thumbed by decoding the workspace PNG directly in the workbench VM, NOT through
    // this cache: the vanilla-thumb cache path must never be overwritten by mod-specific pixels.

    // ---- pixels → downscaled PNG on disk ----

    private TextureThumb WriteTextureThumb(byte[] bgra, int width, int height, bool flip,
        string bundleId, string textureName, string catalogVersion, BundleReader.TextureRef which)
    {
        using var image = Image.LoadPixelData<Bgra32>(bgra, width, height);
        if (flip) image.Mutate(x => x.Flip(FlipMode.Vertical));
        return WriteTextureThumb(image, width, height, bundleId, textureName, catalogVersion, which);
    }

    private TextureThumb WriteTextureThumb(Image<Bgra32> image, int sourceWidth, int sourceHeight,
        string bundleId, string textureName, string catalogVersion, BundleReader.TextureRef which)
    {
        var (w, h) = FitWithin(image.Width, image.Height, MaxDim);
        if (w != image.Width || h != image.Height)
            image.Mutate(x => x.Resize(w, h));

        var path = PathFor(bundleId, textureName, catalogVersion, which);
        var dimensionsPath = TextureDimensionsPathFor(bundleId, textureName, catalogVersion, which);
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        // first write into this version dir: clear any orphaned temps a killed process left
        if (_sweptDirs.TryAdd(dir, 0)) CacheTemps.Sweep(dir);
        // Atomic publish: encode to a unique temp, then move over the target, so a parallel reader never
        // observes a half-written PNG.
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var dimensionsTmp = dimensionsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            image.SaveAsPng(tmp, TextureExport.FastPng);
            File.WriteAllText(dimensionsTmp, sourceWidth.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "x" + sourceHeight.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.Move(dimensionsTmp, dimensionsPath, overwrite: true);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) { try { File.Delete(tmp); } catch { /* best-effort temp cleanup */ } }
            if (File.Exists(dimensionsTmp)) { try { File.Delete(dimensionsTmp); } catch { } }
        }
        return new TextureThumb(path, sourceWidth, sourceHeight);
    }

    private MeshThumb WriteMeshThumb(Image<Rgba32> image, string bundleId, string meshName,
        string catalogVersion, int vertexCount,
        IReadOnlyList<MeshPreviewRenderer.PreviewTexture?>? submeshTextures, MeshSelector which = default)
    {
        var path = MeshPathFor(bundleId, meshName, catalogVersion, submeshTextures, which);
        var countPath = MeshCountPathFor(bundleId, meshName, catalogVersion, which);
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        if (_sweptDirs.TryAdd(dir, 0)) CacheTemps.Sweep(dir);

        var id = Guid.NewGuid().ToString("N");
        var imageTmp = path + "." + id + ".tmp";
        var countTmp = countPath + "." + id + ".tmp";
        try
        {
            image.SaveAsPng(imageTmp, TextureExport.FastPng);
            File.WriteAllText(countTmp, vertexCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
            // The PNG is the completion marker: publish its sidecar first, then the image.
            File.Move(countTmp, countPath, overwrite: true);
            File.Move(imageTmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(imageTmp)) { try { File.Delete(imageTmp); } catch { /* best-effort temp cleanup */ } }
            if (File.Exists(countTmp)) { try { File.Delete(countTmp); } catch { /* best-effort temp cleanup */ } }
        }
        return new MeshThumb(path, vertexCount);
    }

    /// <summary>Fit (w,h) within a max box, preserving aspect and never upscaling. A larger source is scaled
    /// down by the tighter ratio. Result dimensions are ≥1.</summary>
    internal static (int W, int H) FitWithin(int w, int h, int max)
    {
        if (w <= 0 || h <= 0) return (1, 1);          // degenerate — guard, never upscale-to-fill
        if (w <= max && h <= max) return (w, h);      // no upscale
        double scale = Math.Min((double)max / w, (double)max / h);
        int nw = Math.Max(1, (int)Math.Round(w * scale, MidpointRounding.AwayFromZero));
        int nh = Math.Max(1, (int)Math.Round(h * scale, MidpointRounding.AwayFromZero));
        return (nw, nh);
    }

    private static string Sanitize(string name)
    {
        if (string.IsNullOrEmpty(name)) return "_";
        var invalid = Path.GetInvalidFileNameChars();
        Span<char> buf = name.Length <= 256 ? stackalloc char[name.Length] : new char[name.Length];
        for (int i = 0; i < name.Length; i++)
            buf[i] = Array.IndexOf(invalid, name[i]) >= 0 ? '_' : name[i];
        var cleaned = new string(buf);
        // A name whose stem is a reserved device name is unwritable on Windows even with an extension
        // ("CON.png" is still CON), so prefix "_".
        int dot = cleaned.IndexOf('.');
        var stem = dot >= 0 ? cleaned[..dot] : cleaned;
        return ReservedDeviceNames.Contains(stem) ? "_" + cleaned : cleaned;
    }
}
