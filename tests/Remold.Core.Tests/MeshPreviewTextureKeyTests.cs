using System;
using System.IO;
using Remold.App.ViewModels.EditPage;
using Remold.Core.Export;
using Remold.Core.Mesh;
using Remold.Core.Tests.Support;
using Remold.Core.Workbench;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>A game mesh can be drawn by several parts that bind different game maps. The persisted mesh
/// preview is a picture of the mesh WITH its maps, so each set of maps gets its own picture, whichever
/// part is previewed first.</summary>
public class MeshPreviewTextureKeyTests
{
    private const string Mesh = "shared_mesh";
    private const string Version = "24535";

    private static readonly Rgba32 Red = new(220, 20, 20, 255);
    private static readonly Rgba32 Blue = new(20, 20, 220, 255);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoPartsSharingAMesh_WithDifferentGameMaps_EachPreviewShowsItsOwnMaps(bool blueFirst)
    {
        using var temp = new TempDir();
        var (bytes, pathId) = BuildMesh(temp);
        var service = new EditPreviewService(() => null, () => null, _ => bytes,
            new ThumbnailCache(Path.Combine(temp.Root, "cache")));
        var red = Part("part_red", pathId);
        var blue = Part("part_blue", pathId);

        var first = blueFirst ? Render(service, blue, Blue) : Render(service, red, Red);
        var second = blueFirst ? Render(service, red, Red) : Render(service, blue, Blue);
        var (redPng, bluePng) = blueFirst ? (second, first) : (first, second);

        Assert.True(Dominant(redPng) == 'r', "the red-mapped part's preview is not drawn with its red map");
        Assert.True(Dominant(bluePng) == 'b', "the blue-mapped part's preview is not drawn with its blue map");
    }

    [Fact]
    public void TheSameMaps_AskedAgain_AreServedFromTheCache()
    {
        using var temp = new TempDir();
        var (bytes, _) = BuildMesh(temp);
        var cache = new ThumbnailCache(Path.Combine(temp.Root, "cache"));

        var first = cache.EnsureMeshThumb(bytes, "bundle-a", Mesh, Version, Maps(Red));
        var again = cache.EnsureMeshThumb(Array.Empty<byte>(), "bundle-a", Mesh, Version, Maps(Red));

        Assert.NotNull(first);
        Assert.NotNull(again);
        Assert.Equal(first.Value.Path, again.Value.Path);
        Assert.Equal(3, again.Value.VertexCount);
    }

    /// <summary>A picture stored before the key named the maps cannot say which maps it was drawn with, so
    /// it is never served: the next ask renders afresh.</summary>
    [Fact]
    public void APictureStoredWithoutTheMapsInItsKey_IsNotServed()
    {
        using var temp = new TempDir();
        var (bytes, _) = BuildMesh(temp);
        string root = Path.Combine(temp.Root, "cache");
        string stale = Path.Combine(root, Version, "meshes7", "bundle-a", Mesh + ".png");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        WriteSolidPng(stale, Red);
        File.WriteAllText(Path.ChangeExtension(stale, ".vertices"), "3");
        var cache = new ThumbnailCache(root);

        var thumb = cache.EnsureMeshThumb(bytes, "bundle-a", Mesh, Version, Maps(Blue));

        Assert.NotNull(thumb);
        Assert.NotEqual(Path.GetFullPath(stale), Path.GetFullPath(thumb.Value.Path));
        Assert.True(Dominant(File.ReadAllBytes(thumb.Value.Path)) == 'b',
            "the preview was served from a picture whose key does not name its maps");
    }

    [Fact]
    public void TheTextureKey_TellsApartEveryDifferenceInWhatIsSampled()
    {
        var red = Solid(Red);
        var keys = new[]
        {
            ThumbnailCache.TextureDigest(null),
            ThumbnailCache.TextureDigest(new MeshPreviewRenderer.PreviewTexture?[] { null }),
            ThumbnailCache.TextureDigest(new MeshPreviewRenderer.PreviewTexture?[] { red }),
            ThumbnailCache.TextureDigest(new MeshPreviewRenderer.PreviewTexture?[] { Solid(Blue) }),
            ThumbnailCache.TextureDigest(new MeshPreviewRenderer.PreviewTexture?[] { red, null }),
            ThumbnailCache.TextureDigest(new MeshPreviewRenderer.PreviewTexture?[] { null, red }),
            ThumbnailCache.TextureDigest(new MeshPreviewRenderer.PreviewTexture?[]
                { new MeshPreviewRenderer.PreviewTexture(red.Pixels, 8, 2) }),
        };

        Assert.Equal(keys.Length, new System.Collections.Generic.HashSet<string>(keys).Count);
        Assert.Equal(keys[2], ThumbnailCache.TextureDigest(new MeshPreviewRenderer.PreviewTexture?[] { Solid(Red) }));
    }

    private static byte[] Render(EditPreviewService service, RecipePart part, Rgba32 color)
    {
        var render = service.RenderGameMesh(part, Maps(color),
            ownMaps: false);
        Assert.NotNull(render);
        return render.Value.Png;
    }

    private static (byte[] Bytes, long PathId) BuildMesh(TempDir temp)
    {
        Directory.CreateDirectory(temp.Root);
        string bundle = Path.Combine(temp.Root, "game.bundle");
        long pathId = SyntheticBundle.BuildOneMesh(bundle, Mesh,
            new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f }, new[] { 0, 1, 2 }, uvStream: true);
        return (File.ReadAllBytes(bundle), pathId);
    }

    private static RecipePart Part(string slot, long pathId) =>
        new(slot, Mesh, "", Array.Empty<RecipeTierSlot>(), "bundle-a", pathId);

    private static MeshPreviewRenderer.PreviewTexture?[] Maps(Rgba32 color) =>
        new MeshPreviewRenderer.PreviewTexture?[] { Solid(color) };

    private static MeshPreviewRenderer.PreviewTexture Solid(Rgba32 color)
    {
        var pixels = new Rgba32[4 * 4];
        Array.Fill(pixels, color);
        return new MeshPreviewRenderer.PreviewTexture(pixels, 4, 4);
    }

    private static void WriteSolidPng(string path, Rgba32 color)
    {
        using var image = new Image<Rgba32>(8, 8, color);
        image.SaveAsPng(path);
    }

    /// <summary>'r' or 'b' for whichever channel dominates the opaque pixels, '?' when neither does.</summary>
    private static char Dominant(byte[] png)
    {
        using var image = Image.Load<Rgba32>(png);
        long r = 0, b = 0;
        image.ProcessPixelRows(rows =>
        {
            for (int y = 0; y < rows.Height; y++)
                foreach (var p in rows.GetRowSpan(y))
                {
                    if (p.A == 0) continue;
                    r += p.R;
                    b += p.B;
                }
        });
        return r > 2 * b ? 'r' : b > 2 * r ? 'b' : '?';
    }

    private sealed class TempDir : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "gf2-mesh-texkey-" + Guid.NewGuid());
        public void Dispose() { try { Directory.Delete(Root, recursive: true); } catch { } }
    }
}
