using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Text;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>A mod records what each of its pictures holds when the picture lands, and a build refuses a
/// picture whose file no longer holds it. A mod saved before pictures carried that record gains it when it
/// opens, and builds as it did.</summary>
public sealed class PictureContentTests : IDisposable
{
    private readonly ModBuilderTests _world = new();

    public void Dispose() => _world.Dispose();

    [Fact]
    public void A_picture_that_lands_records_what_its_file_holds()
    {
        var fixture = Fixture();
        string assetId = Author(fixture, "paint.png", new Rgba32(10, 20, 30, 255));

        var asset = Asset(fixture.Session.Snapshot(), assetId);

        Assert.Equal(Sha256(Path.Combine(fixture.Root, asset.File)), asset.ContentSha256);
    }

    [Fact]
    public void A_picture_changed_outside_the_app_stops_the_build_naming_its_file()
    {
        var fixture = Fixture();
        string assetId = Author(fixture, "paint.png", new Rgba32(10, 20, 30, 255));
        var project = fixture.Session.Snapshot();
        string file = Asset(project, assetId).File;
        Paint(Path.Combine(fixture.Root, file), new Rgba32(250, 0, 0, 255));

        var refusal = Assert.Throws<AuthoredRefusalException>(() => Build(fixture));

        Assert.Equal(CoreStrings.BuildPicturesChanged(CoreStrings.BuildFileOfMesh(
            AuthoredBuildPlanner.ShownPartName(fixture.Target), file)), refusal.Message);
    }

    [Fact]
    public void A_picture_rewritten_with_other_bytes_for_the_same_pixels_still_stops_the_build()
    {
        var fixture = Fixture();
        string assetId = Author(fixture, "paint.png", new Rgba32(10, 20, 30, 255));
        string path = Path.Combine(fixture.Root, Asset(fixture.Session.Snapshot(), assetId).File);
        using (var image = Image.Load<Rgba32>(path))
            image.SaveAsPng(path, new SixLabors.ImageSharp.Formats.Png.PngEncoder
            {
                CompressionLevel = SixLabors.ImageSharp.Formats.Png.PngCompressionLevel.NoCompression,
            });

        Assert.Throws<AuthoredRefusalException>(() => Build(fixture));
    }

    [Fact]
    public void An_unchanged_picture_builds()
    {
        var fixture = Fixture();
        Author(fixture, "paint.png", new Rgba32(10, 20, 30, 255));

        var result = Build(fixture);

        Assert.True(Directory.Exists(result.OutDir));
    }

    [Fact]
    public void A_mod_saved_before_pictures_carried_a_record_gains_it_on_open_and_builds()
    {
        var fixture = Fixture();
        string assetId = Author(fixture, "paint.png", new Rgba32(10, 20, 30, 255));
        SaveWithoutRecords(fixture);

        var opened = AuthoredProjectDocument.Load(fixture.Root);
        var asset = Asset(opened.Authored, assetId);

        Assert.Equal(Sha256(Path.Combine(fixture.Root, asset.File)), asset.ContentSha256);
        var result = Build(fixture with { Session = opened.Session });
        Assert.True(Directory.Exists(result.OutDir));
        opened.Save();
        var saved = JsonNode.Parse(File.ReadAllText(ModProject.ManifestPathFor(fixture.Root)))!;
        Assert.Equal(asset.ContentSha256, saved["project_assets"]!.AsArray()
            .Single(node => (string?)node!["id"] == assetId)!["content_sha256"]!.GetValue<string>());
    }

    [Fact]
    public void A_picture_changed_after_a_mod_without_records_opens_stops_the_build()
    {
        var fixture = Fixture();
        string assetId = Author(fixture, "paint.png", new Rgba32(10, 20, 30, 255));
        SaveWithoutRecords(fixture);
        var opened = AuthoredProjectDocument.Load(fixture.Root);
        Paint(Path.Combine(fixture.Root, Asset(opened.Authored, assetId).File), new Rgba32(250, 0, 0, 255));

        Assert.Throws<AuthoredRefusalException>(() => Build(fixture with { Session = opened.Session }));
    }

    [Fact]
    public void A_mod_copied_with_save_as_keeps_its_records_and_builds()
    {
        var fixture = Fixture();
        string assetId = Author(fixture, "paint.png", new Rgba32(10, 20, 30, 255));
        var document = AuthoredProjectDocument.Load(SavedRoot(fixture));
        string recorded = Asset(document.Authored, assetId).ContentSha256!;
        string copyRoot = Path.Combine(Path.GetDirectoryName(fixture.Root)!, "copy-of-mod");

        var copy = document.SaveCopyAs(copyRoot, "Copy of mod");

        Assert.Equal(recorded, Asset(copy.Authored, assetId).ContentSha256);
        var result = Build(fixture with { Session = copy.Session, Root = copyRoot });
        Assert.True(Directory.Exists(result.OutDir));
    }

    [Fact]
    public void Dropping_the_changed_picture_back_on_its_map_lands_it_and_the_mod_builds()
    {
        var fixture = Fixture();
        string assetId = Author(fixture, "paint.png", new Rgba32(10, 20, 30, 255));
        string changed = Path.Combine(fixture.Root, Asset(fixture.Session.Snapshot(), assetId).File);
        Paint(changed, new Rgba32(250, 0, 0, 255));

        var ingress = ProjectAssetIngress.Begin(fixture.Session.Snapshot(), fixture.Edit, fixture.Slot, changed);
        var published = fixture.Session.PublishAssetForBinding(ingress, ProjectAssetKind.Picture, "paint",
            ProjectAssetIngress.Png);

        Assert.Equal(ProjectAssetPublishResult.Published, published.Result);
        var result = Build(fixture);
        Assert.True(Directory.Exists(result.OutDir));
    }

    [Fact]
    public void A_content_record_belongs_to_pictures_only()
    {
        var fixture = Fixture();
        string assetId = Author(fixture, "paint.png", new Rgba32(10, 20, 30, 255));
        var project = fixture.Session.Snapshot();
        var asset = Asset(project, assetId);

        asset.ContentSha256 = "not a digest";
        Assert.Contains(AuthoredProjectValidator.Errors(project),
            error => error.Contains("malformed content record", StringComparison.Ordinal));
        asset.ContentSha256 = new string('A', 64);
        asset.Kind = ProjectAssetKind.Ramp;
        Assert.Contains(AuthoredProjectValidator.Errors(project),
            error => error.Contains("content record for Ramp", StringComparison.Ordinal));
    }

    // ---- fixture -------------------------------------------------------------------------------------

    private sealed record TestFixture(BuildEnv Env, AuthoredEditSession Session, TargetPart Target,
        string Edit, string Slot, string Root);

    private TestFixture Fixture()
    {
        var env = _world.MakeEnv(out _, out _);
        string root = _world.NewProject("Picture record").RootDir!;
        var target = new TargetPart
        {
            Subject = "Vesna", Outfit = "VesnaSSR01", RendererSlot = "c_vesna01_body_lod0",
        };
        var session = new AuthoredEditSession(new AuthoredProject
        {
            RootDir = root, TransportRoot = Path.Combine(root, "round-trips"),
        });
        session.SetName("Picture record");
        session.SetWorkspaceIndex(new AuthoredWorkspaceIndex
        {
            Selection = new List<SelectionEntry> { new() { Character = target.Subject, Outfit = target.Outfit } },
        });
        session.EnsurePartSlots(target, new LegacyProjectResolver(env).ResolvePart);
        string edit = session.CreateEdit(target);
        string slot = session.Snapshot().TargetSlots.Single(candidate =>
            candidate.Domain == TargetSlotDomain.Game && candidate.Input == TargetInputKind.BaseColor).Id;
        return new TestFixture(env, session, target, edit, slot, root);
    }

    private static string Author(TestFixture fixture, string file, Rgba32 colour)
    {
        string source = Path.Combine(fixture.Root, file);
        Paint(source, colour);
        var ingress = ProjectAssetIngress.Begin(fixture.Session.Snapshot(), fixture.Edit, fixture.Slot, source);
        var published = fixture.Session.PublishAssetForBinding(ingress, ProjectAssetKind.Picture,
            Path.GetFileNameWithoutExtension(file), ProjectAssetIngress.Png);
        Assert.Equal(ProjectAssetPublishResult.Published, published.Result);
        return published.ProjectAssetId!;
    }

    /// <summary>Save the fixture's mod, then take every picture's record back out of its manifest: the
    /// shape a mod saved before pictures carried one has.</summary>
    private static void SaveWithoutRecords(TestFixture fixture)
    {
        string manifest = ModProject.ManifestPathFor(SavedRoot(fixture));
        var json = JsonNode.Parse(File.ReadAllText(manifest))!;
        foreach (var asset in json["project_assets"]!.AsArray()) asset!.AsObject().Remove("content_sha256");
        File.WriteAllText(manifest, json.ToJsonString());
        Assert.DoesNotContain("content_sha256", File.ReadAllText(manifest), StringComparison.Ordinal);
    }

    private static string SavedRoot(TestFixture fixture)
    {
        AuthoredProjectSerializer.Save(fixture.Session.Snapshot(), fixture.Root);
        return fixture.Root;
    }

    private ModBuilder.Result Build(TestFixture fixture)
    {
        var project = fixture.Session.Snapshot();
        var resolver = new LegacyProjectResolver(fixture.Env);
        var plan = AuthoredBuildPlanner.Plan(project, new ProductionAuthoredBuildBackend(resolver.ResolvePart));
        Assert.True(plan.CanBuild, string.Join("; ", plan.Conflicts.Concat(plan.Bindings
            .Where(binding => binding.Decision.BlocksBuild)
            .Select(binding => $"{binding.RowId}: {binding.Decision.Reason}"))));
        return ModBuilder.Build(AuthoredBuildExecution.Create(project, plan), fixture.Env, _world.OutRoot,
            zip: false);
    }

    private static ProjectAsset Asset(AuthoredProject project, string id) =>
        project.ProjectAssets.Single(asset => asset.Id == id);

    private static void Paint(string path, Rgba32 colour)
    {
        using var image = new Image<Rgba32>(8, 8, colour);
        image.SaveAsPng(path);
    }

    private static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
