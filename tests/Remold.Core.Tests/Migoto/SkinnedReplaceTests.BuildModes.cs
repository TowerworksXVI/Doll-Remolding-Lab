using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Skeleton;
using Remold.Core.Text;
using Remold.Core.Workbench;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>
/// The build modes over the skinned body: GPU skinning routes a Replace through the
/// game's own skinning pass, and compatibility mode builds the same project through release 0.5's recovery.
/// Covers the routing, a spring-chain part, the own-bones refusal both modes share, the zip's name, the
/// completion cache across modes, and what the plan says about the modes before a build.
/// </summary>
public partial class SkinnedReplaceTests
{
    private static readonly uint SpringBone = BoneTable.Hash("Root_M/Spring01");

    /// <summary>Whether the build's sidecar asks for the game's GPU skinning.</summary>
    private static bool AsksForGpuSkinning(string outDir)
    {
        using var sidecar = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "gf2mod.json")));
        return sidecar.RootElement.TryGetProperty("requires_gpu_skinning", out var flag) && flag.GetBoolean();
    }

    private static string RouteOf(string outDir)
    {
        using var repair = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "repair.json")));
        return repair.RootElement.GetProperty("changes")[0].GetProperty("route").GetString()!;
    }

    [Fact]
    public void The_same_project_is_skinned_by_the_game_in_gpu_mode_and_recovered_in_compatibility_mode()
    {
        var env = MakeEnv();
        WriteCyclingDonor();

        var gpu = ReleasedBuild.Build(NewProject(), env, Path.Combine(_root, "gpu"), zip: false);
        var compat = ReleasedBuild.Build(NewProject(), env, Path.Combine(_root, "compat"), zip: false,
            mode: BuildMode.Compatibility);

        string gpuIni = File.ReadAllText(Path.Combine(gpu.OutDir, "mod.ini"));
        string compatIni = File.ReadAllText(Path.Combine(compat.OutDir, "mod.ini"));
        Assert.Equal("skinned", RouteOf(gpu.OutDir));
        Assert.Contains("[TextureOverride_SkinPass_bodyx_body]", gpuIni);
        Assert.True(AsksForGpuSkinning(gpu.OutDir));

        Assert.Equal("pooled", RouteOf(compat.OutDir));
        Assert.DoesNotContain("TextureOverride_SkinPass", compatIni);
        Assert.DoesNotContain("PoolSkin", compatIni);
        Assert.Contains("[CommandListDraw_bodyx_body]", compatIni);
        Assert.False(AsksForGpuSkinning(compat.OutDir));
        Assert.Contains(compat.Diagnostics, d => d.StartsWith("pool (bodyx_body)", StringComparison.Ordinal));
        ModBuilderTests.AssertNoDuplicateSections(compatIni);
        ModBuilderTests.AssertEveryReferencedFileShips(compatIni, compat.OutDir);
    }

    [Fact]
    public void Automatic_packages_both_routes_with_exclusive_pose_checks_and_one_repair_record()
    {
        var env = MakeEnv();
        WriteCyclingDonor();
        var build = ReleasedBuild.Build(NewProject(), env, _out, mode: BuildMode.Automatic);
        string main = File.ReadAllText(Path.Combine(build.OutDir, "mod.ini"));
        string gpu = File.ReadAllText(Path.Combine(build.OutDir, DualSkinning.GpuFolder, "gpu.ini"));
        Assert.Contains("include_recursive = " + DualSkinning.GpuFolder, main);
        Assert.DoesNotContain("@so0", main);
        Assert.DoesNotContain("[PoolSkin_", main);
        Assert.Contains("CommandListDraw_bodyx_body", main);
        Assert.Contains("@so0", gpu);
        Assert.Contains("[PoolSkin_", gpu);
        Assert.Contains("[CommandListSkin_", gpu);
        Assert.DoesNotContain("[Constants]", gpu);
        Assert.Contains(main.Split('\n').Single(l => l.StartsWith("namespace = ")), gpu);
        foreach (var mesh in new[] { Hashes("k0.bundle", Part), Hashes("k1.bundle", Tier) })
        {
            string cpuTag = $"vb0 == {MigotoEmitter.RetexTag(mesh.Vb0.ToString("x8"))}";
            string output = BufferHash.HashSkinningOutput((uint)(mesh.VertexCount * mesh.Stream0Stride)).ToString("x8");
            string gpuTag = $"vb0 == {MigotoEmitter.RetexTag(output)}";
            Assert.Contains(cpuTag, main);
            Assert.Contains(gpuTag, gpu);
            Assert.DoesNotContain(cpuTag, gpu);
            Assert.DoesNotContain(gpuTag, main);
        }
        Assert.Equal("pooled", RouteOf(build.OutDir));
        using var sidecar = JsonDocument.Parse(File.ReadAllText(Path.Combine(build.OutDir, "gf2mod.json")));
        Assert.True(sidecar.RootElement.GetProperty("supports_gpu_skinning").GetBoolean());
        Assert.False(sidecar.RootElement.TryGetProperty("requires_gpu_skinning", out _));
        using var zip = System.IO.Compression.ZipFile.OpenRead(build.ZipPath!);
        Assert.Contains(zip.Entries, entry => entry.FullName.EndsWith("/" + DualSkinning.GpuFolder + "/gpu.ini"));
        ModBuilderTests.AssertNoDuplicateSections(main + gpu);
    }

    [Fact]
    public void Automatic_keeps_the_gpu_requirement_for_a_face()
    {
        var env = MakeEnv(lod0Shapes: 1, tierShapes: 1);
        WriteCyclingDonor();
        var result = ReleasedBuild.Build(NewProject(), env, _out, mode: BuildMode.Automatic);
        Assert.True(AsksForGpuSkinning(result.OutDir));
        Assert.EndsWith("_GPU-Skinning.zip", result.ZipPath);
        Assert.False(Directory.Exists(Path.Combine(result.OutDir, DualSkinning.GpuFolder)));
        Assert.DoesNotContain("supports_gpu_skinning", File.ReadAllText(Path.Combine(result.OutDir, "gf2mod.json")));
    }

    [Fact]
    public void A_part_on_a_spring_chain_has_no_compatibility_build()
    {
        var bones = new[] { Root, Hip, Tail, SpringBone };
        var env = MakeEnv(lod0Bones: bones, tierBones: bones);
        WriteDonorGlb(new[] { Root, SpringBone }, v => new[] { (v % 2 == 0 ? SpringBone : Root, 1f) });

        var ex = Assert.Throws<AuthoredRefusalException>(() =>
            ReleasedBuild.Build(NewProject(), env, _out, zip: false, mode: BuildMode.Compatibility));

        Assert.Equal(CoreStrings.BuildSpringBonesUnreplaceable(ShownPart), ex.Message);
    }

    [Fact]
    public void A_donor_weighting_a_bone_the_part_lacks_is_refused_with_the_same_sentence_in_both_modes()
    {
        var env = MakeEnv();
        WriteDonorGlb(new[] { Root, Stray }, v => new[] { (v < 2 ? Stray : Root, 1f) });

        var gpu = Assert.Throws<AuthoredRefusalException>(() =>
            ReleasedBuild.Build(NewProject(), env, _out, zip: false));
        var compat = Assert.Throws<AuthoredRefusalException>(() =>
            ReleasedBuild.Build(NewProject(), env, _out, zip: false, mode: BuildMode.Compatibility));

        Assert.Equal(CoreStrings.BuildSkinnedOffTable(ShownPart,
            CoreStrings.BuildSkinnedOffTableBone_Other(Joint(Stray), 2)), compat.Message);
        Assert.Equal(gpu.Message, compat.Message);
    }

    // ---- what the build publishes --------------------------------------------------------------------

    private static string[] ZipsIn(string outRoot) =>
        Directory.GetFiles(outRoot, "*.zip").Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal)
            .ToArray()!;

    [Fact]
    public void A_gpu_skinning_build_holding_a_skinned_replacement_names_its_zip_for_the_switch()
    {
        var env = MakeEnv();
        WriteCyclingDonor();
        string outRoot = Path.Combine(_root, "zip-gpu");

        var r = ReleasedBuild.Build(NewProject("Zipped"), env, outRoot);

        string package = Path.GetFileName(r.OutDir);
        Assert.Equal(Path.Combine(outRoot, package + ModBuilder.GpuSkinningZipSuffix + ".zip"), r.ZipPath);
        Assert.Equal(new[] { package + "_GPU-Skinning.zip" }, ZipsIn(outRoot));
    }

    [Fact]
    public void A_compatibility_build_says_so_in_its_zip_name_and_keeps_the_same_folder()
    {
        var env = MakeEnv();
        WriteCyclingDonor();
        string outRoot = Path.Combine(_root, "zip-compat");

        var gpu = ReleasedBuild.Build(NewProject("Zipped"), env, Path.Combine(_root, "zip-compat-gpu"));
        var r = ReleasedBuild.Build(NewProject("Zipped"), env, outRoot, mode: BuildMode.Compatibility);

        string package = Path.GetFileName(r.OutDir);
        Assert.Equal(Path.GetFileName(gpu.OutDir), package);
        Assert.Equal(Path.Combine(outRoot, package + ModBuilder.CompatibilityZipSuffix + ".zip"), r.ZipPath);
        Assert.Equal(new[] { package + "_Compatibility.zip" }, ZipsIn(outRoot));
    }

    [Fact]
    public void A_build_holding_no_skinned_replacement_keeps_the_plain_zip_name_in_gpu_skinning_mode()
    {
        var env = MakeEnv();
        string outRoot = Path.Combine(_root, "zip-hide");
        var hide = new ModProject { RootDir = _proj };
        hide.Info.Name = "Zipped";
        hide.Selection.Add(new SelectionEntry { Character = "Bodyx", Outfit = "BodyxSSR01" });
        hide.SetHidden("Bodyx", "BodyxSSR01", Part, true);

        var r = ReleasedBuild.Build(hide, env, outRoot);

        string package = Path.GetFileName(r.OutDir);
        Assert.Equal(Path.Combine(outRoot, package + ".zip"), r.ZipPath);
        Assert.Equal(new[] { package + ".zip" }, ZipsIn(outRoot));
        Assert.Equal("Zipped.zip", ModBuilder.ZipName("Zipped", BuildMode.GpuSkinning, holdsGameSkinnedReplace: false));
        Assert.Equal("Zipped.zip", ModBuilder.ZipName("Zipped", BuildMode.Compatibility, holdsGameSkinnedReplace: false));
        Assert.Equal("Zipped.zip", ModBuilder.ZipName("Zipped", BuildMode.Automatic, holdsGameSkinnedReplace: true));
        Assert.Equal("Zipped_Compatibility.zip", ModBuilder.ZipName("Zipped", BuildMode.Compatibility, holdsGameSkinnedReplace: true));
    }

    [Fact]
    public void The_completion_cache_never_serves_a_build_made_in_the_other_mode()
    {
        var source = MakeEnv();
        WriteCyclingDonor();
        int reads = 0;
        var env = source with
        {
            Deobfuscate = bundle => { reads++; return source.Deobfuscate(bundle); },
            BundleContentHash = bundle => "content-" + bundle,
            CatalogIdentity = "catalog-file-A",
            CompilerIdentity = "compiler-A",
        };
        var caches = new BuildCaches(Path.Combine(_root, "cache-op"), Path.Combine(_root, "cache-tex"),
            Path.Combine(_root, "cache-results"));
        string outRoot = Path.Combine(_root, "cached");
        // one execution, as the app plans one project: an adaptation per build would mint new ids each time
        var execution = ExecutionOf(NewProject("Cached"), source);
        string package = ModNaming.PackageFolderName(execution.Project.Info);
        // the folder has one name in both modes, so each run's ini is read before the next run replaces it
        (ModBuilder.Result Result, int Reads, string Ini) Run(BuildMode mode)
        {
            int before = reads;
            var r = ModBuilder.Build(execution, env, outRoot, caches: caches, mode: mode);
            return (r, reads - before, File.ReadAllText(Path.Combine(r.OutDir, "mod.ini")));
        }

        var gpu = Run(BuildMode.GpuSkinning);
        var gpuAgain = Run(BuildMode.GpuSkinning);
        var compat = Run(BuildMode.Compatibility);
        var compatAgain = Run(BuildMode.Compatibility);
        var automatic = Run(BuildMode.Automatic);
        var automaticAgain = Run(BuildMode.Automatic);
        Assert.Equal(Path.Combine(outRoot, package + ".zip"), automatic.Result.ZipPath);
        Assert.Equal(Path.Combine(outRoot, package + "_Compatibility.zip"), compat.Result.ZipPath);
        Assert.Equal(3, ZipsIn(outRoot).Length);
        Assert.True(automatic.Reads > 0);
        Assert.Equal(0, automaticAgain.Reads);
        Assert.Contains("include_recursive", automaticAgain.Ini);
        Assert.True(File.Exists(Path.Combine(automaticAgain.Result.OutDir, DualSkinning.GpuFolder, "gpu.ini")));
        var gpuLast = Run(BuildMode.GpuSkinning);

        // an unchanged rebuild in one mode is served whole, and reads nothing
        Assert.True(gpu.Reads > 0);
        Assert.Equal(0, gpuAgain.Reads);
        Assert.Equal(gpu.Result.ZipPath, gpuAgain.Result.ZipPath);
        Assert.Equal(0, compatAgain.Reads);
        // a build in the other mode is never served the first mode's result, either way round
        Assert.True(compat.Reads > 0);
        Assert.DoesNotContain("TextureOverride_SkinPass", compat.Ini);
        Assert.Equal(compat.Ini, compatAgain.Ini);
        Assert.Equal(Path.Combine(outRoot, package + "_Compatibility.zip"), compatAgain.Result.ZipPath);
        Assert.True(gpuLast.Reads > 0);
        Assert.Contains("[TextureOverride_SkinPass_bodyx_body]", gpuLast.Ini);
        Assert.Equal(gpu.Ini, gpuLast.Ini);
        Assert.Equal(Path.Combine(outRoot, package + "_GPU-Skinning.zip"), gpuLast.Result.ZipPath);
        Assert.True(File.Exists(gpuLast.Result.ZipPath));
    }

    // ---- what the plan says about the two modes before a build -----------------------------------------

    /// <summary>The plan a build of <paramref name="project"/> reads, adapted as the released boundary
    /// adapts it.</summary>
    private static AuthoredBuildPlan PlanOf(ModProject project, BuildEnv env) => ExecutionOf(project, env).Plan;

    private static AuthoredBuildExecution ExecutionOf(ModProject project, BuildEnv env)
    {
        var resolver = new LegacyProjectResolver(env);
        var adapted = LegacyProjectAdapter.Adapt(project, resolver.ResolvePart, resolver.RosterSlots).Project;
        return AuthoredBuildExecution.Create(adapted,
            AuthoredBuildPlanner.Plan(adapted, new ProductionAuthoredBuildBackend(resolver.ResolvePart)));
    }

    private static MeshEditGate GateOver(BuildEnv env) => new(id => env.Deobfuscate(id));

    [Fact]
    public void The_plan_says_a_skinned_replacement_builds_differently_in_the_two_modes()
    {
        var env = MakeEnv();
        WriteCyclingDonor();

        var facts = BuildModeFacts.Of(PlanOf(NewProject(), env), GateOver(env));

        Assert.True(facts.HoldsGameSkinnedReplace);
        Assert.False(facts.HoldsUnreadReplace);
        Assert.Null(facts.CompatibilityBlocked);
        Assert.False(facts.BuildsTheSameInBothModes);
    }

    [Fact]
    public void The_plan_names_a_spring_chain_replacement_compatibility_mode_cannot_build()
    {
        var bones = new[] { Root, Hip, Tail, SpringBone };
        var env = MakeEnv(lod0Bones: bones, tierBones: bones);
        WriteDonorGlb(new[] { Root, SpringBone }, v => new[] { (v % 2 == 0 ? SpringBone : Root, 1f) });

        var facts = BuildModeFacts.Of(PlanOf(NewProject(), env), GateOver(env));

        Assert.True(facts.HoldsGameSkinnedReplace);
        Assert.Equal(Part, facts.CompatibilityBlocked?.Part.RendererSlot);
        Assert.Equal(StreamDump.CompatibilityRefusal.SpringChain, facts.CompatibilityBlocked?.Reason);
    }

    [Fact]
    public void The_plan_says_a_mod_without_a_replacement_builds_the_same_in_both_modes()
    {
        var env = MakeEnv();
        var hide = new ModProject { RootDir = _proj };
        hide.Info.Name = "Hidden";
        hide.Selection.Add(new SelectionEntry { Character = "Bodyx", Outfit = "BodyxSSR01" });
        hide.SetHidden("Bodyx", "BodyxSSR01", Part, true);

        var facts = BuildModeFacts.Of(PlanOf(hide, env), GateOver(env));

        Assert.True(facts.BuildsTheSameInBothModes);
        Assert.Equal(BuildModeFacts.None, facts);
    }

    [Fact]
    public void The_plan_counts_a_replacement_it_cannot_read_as_unknown_rather_than_the_same()
    {
        var env = MakeEnv();
        WriteCyclingDonor();

        var facts = BuildModeFacts.Of(PlanOf(NewProject(), env), new MeshEditGate(_ => null));

        Assert.False(facts.HoldsGameSkinnedReplace);
        Assert.True(facts.HoldsUnreadReplace);
        Assert.False(facts.BuildsTheSameInBothModes);
    }
}
