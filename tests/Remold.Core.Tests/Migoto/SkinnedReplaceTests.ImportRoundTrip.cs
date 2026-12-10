using System;
using System.IO;
using System.Linq;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Workbench;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>A mod built in either mode imports, and the imported project builds again in either mode by that
/// mode's rules: an own-bones Replace comes back as a donor on the part's own bones, which the game's skinning
/// pass and release 0.5's recovery both take.</summary>
public partial class SkinnedReplaceTests
{
    [Theory]
    [InlineData(BuildMode.Compatibility, BuildMode.GpuSkinning)]
    [InlineData(BuildMode.Compatibility, BuildMode.Compatibility)]
    [InlineData(BuildMode.GpuSkinning, BuildMode.GpuSkinning)]
    [InlineData(BuildMode.GpuSkinning, BuildMode.Compatibility)]
    public void A_built_own_bones_replacement_imports_and_builds_again_in_either_mode(BuildMode first, BuildMode second)
    {
        var env = MakeEnv();
        WriteCyclingDonor();
        var built = ReleasedBuild.Build(NewProject(), env, Path.Combine(_root, $"first-{first}"), zip: false,
            mode: first);
        Assert.Equal(first == BuildMode.GpuSkinning ? "skinned" : "pooled", RouteOf(built.OutDir));

        var inspection = ModImport.Inspect(built.OutDir, gameFilesRead: true, _temp);
        Assert.Null(inspection.Refusal?.Message);
        using var mod = inspection.Mod!;
        string dest = Path.Combine(_root, $"imported-{first}-{second}");
        var resolver = new LegacyProjectResolver(env);
        ModImport.Materialize(mod, dest, env.BundleContentHash ?? (_ => null), resolver.ResolvePart,
            resolver.RosterSlots, _ => Array.Empty<string>(), includeRepairData: true);
        var imported = AuthoredProjectSerializer.Load(dest);
        Assert.Empty(AuthoredProjectValidator.Errors(imported));

        var plan = AuthoredBuildPlanner.Plan(imported, new ProductionAuthoredBuildBackend(resolver.ResolvePart));
        var rebuilt = ModBuilder.Build(AuthoredBuildExecution.Create(imported, plan), env,
            Path.Combine(_root, $"second-{first}-{second}"), log: null, zip: false, mode: second);

        string ini = File.ReadAllText(Path.Combine(rebuilt.OutDir, "mod.ini"));
        ModBuilderTests.AssertNoDuplicateSections(ini);
        ModBuilderTests.AssertEveryReferencedFileShips(ini, rebuilt.OutDir);
        if (second == BuildMode.GpuSkinning)
        {
            Assert.Equal("skinned", RouteOf(rebuilt.OutDir));
            Assert.Contains("[TextureOverride_SkinPass_bodyx_body]", ini);
            Assert.True(AsksForGpuSkinning(rebuilt.OutDir));
        }
        else
        {
            Assert.Equal("pooled", RouteOf(rebuilt.OutDir));
            Assert.Contains("[CommandListDraw_bodyx_body]", ini);
            Assert.DoesNotContain("TextureOverride_SkinPass", ini);
            Assert.False(AsksForGpuSkinning(rebuilt.OutDir));
        }
        PostCheckScan.AssertNone(ini);
    }
}
