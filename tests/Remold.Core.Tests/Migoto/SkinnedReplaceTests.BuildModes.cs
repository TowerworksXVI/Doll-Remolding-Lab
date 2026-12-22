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

        string gpuIni = BuiltIni.Read(gpu.OutDir);
        string compatIni = File.ReadAllText(Path.Combine(compat.OutDir, "mod.ini"));
        Assert.Equal("skinned", RouteOf(gpu.OutDir));
        Assert.Contains("[TextureOverride_SkinPass_bodyx_body]", gpuIni);
        Assert.True(AsksForGpuSkinning(gpu.OutDir));

        Assert.Equal("pooled", RouteOf(compat.OutDir));
        Assert.DoesNotContain("TextureOverride_SkinPass", compatIni);
        Assert.DoesNotContain("PoolSkin", compatIni);
        Assert.DoesNotContain("SkinProbe", compatIni);
        Assert.DoesNotContain("zz_skin_probe_size", compatIni);
        Assert.DoesNotContain(GpuSkinningNotice.Needed, compatIni);
        Assert.False(File.Exists(Path.Combine(compat.OutDir, GpuSkinningNotice.ImageFile)));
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
        string gpu = File.ReadAllText(Path.Combine(build.OutDir, GuardedSkinning.Folder, "gpu.ini"));
        Assert.Contains("include_recursive = " + GuardedSkinning.Folder, main);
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
            int cpu = MigotoEmitter.RetexTag(mesh.Vb0.ToString("x8"));
            string output = BufferHash.HashSkinningOutput((uint)(mesh.VertexCount * mesh.Stream0Stride)).ToString("x8");
            int posed = MigotoEmitter.RetexTag(output);
            // every draw is one route's: recovery takes the game's GPU-posed draws until the loader passes
            // the check, and for good on a loader that never does
            string recovery = $"if (vb0 == {cpu} || (vb0 == {posed} && $zz_skin_probe_size != 16))\n";
            string game = $"if $zz_skin_probe_size == 16 && vb0 == {posed}\n";
            string ib = mesh.Ib.ToString("x8");
            Assert.Contains($"hash = {ib}\nmatch_priority = 0\n{recovery}", main);
            Assert.Contains($"hash = {ib}\nmatch_priority = 0\n{game}", gpu);
            Assert.DoesNotContain($"vb0 == {cpu}", gpu);
            Assert.DoesNotContain($"vb0 == {posed}", main.Replace(recovery, ""));
            Assert.DoesNotContain($"vb0 == {posed}", gpu.Replace(game, ""));
        }
        Assert.Equal("pooled", RouteOf(build.OutDir));
        using var sidecar = JsonDocument.Parse(File.ReadAllText(Path.Combine(build.OutDir, "gf2mod.json")));
        Assert.True(sidecar.RootElement.GetProperty("supports_gpu_skinning").GetBoolean());
        Assert.False(sidecar.RootElement.TryGetProperty("requires_gpu_skinning", out _));
        using var zip = System.IO.Compression.ZipFile.OpenRead(build.ZipPath!);
        Assert.Contains(zip.Entries, entry => entry.FullName.EndsWith("/" + GuardedSkinning.Folder + "/gpu.ini"));
        ModBuilderTests.AssertNoDuplicateSections(main + gpu);
    }

    /// <summary>A mod with no compatibility route: its main file holds only what an older loader reads, and
    /// a draw of the replaced part from the buffer the game poses on the processor starts the message, which
    /// the mod's own key silences.</summary>
    [Fact]
    public void A_gpu_only_mod_says_on_screen_that_gpu_skinning_is_off()
    {
        var env = MakeEnv();
        WriteCyclingDonor();
        var project = NewProject();
        project.Info.ToggleKey = "F9";
        var build = ReleasedBuild.Build(project, env, _out, zip: false, mode: BuildMode.GpuSkinning);
        string main = File.ReadAllText(Path.Combine(build.OutDir, "mod.ini"));
        foreach (string modern in new[] { "[Pool", "$Pool", "@", "->", "so0", "[TextureOverride_SkinPass" })
            Assert.DoesNotContain(main.Split('\n'), l => !l.StartsWith(';') && l.Contains(modern));

        var dual = ReleasedBuild.Build(NewProject(), env, Path.Combine(_root, "dual"), zip: false, mode: BuildMode.Automatic);
        string both = File.ReadAllText(Path.Combine(dual.OutDir, "mod.ini"));
        Assert.DoesNotContain(GpuSkinningNotice.Needed, both);
        Assert.False(File.Exists(Path.Combine(dual.OutDir, GpuSkinningNotice.ImageFile)));

        // the message waits for the same draws the default build's compatibility half answers
        var off = System.Text.RegularExpressions.Regex.Matches(main,
            @"\[TextureOverride_GpuSkinningOff_\d+\]\nhash = (\w+)\nmatch_priority = 0\nif vb0 == (\d+)\nif index_count > 0\n\$zz_gpu_skinning_off = 1\nendif\nendif\n");
        Assert.Equal(2, off.Count);
        foreach (System.Text.RegularExpressions.Match m in off)
        {
            Assert.Contains($"filter_index = {m.Groups[2].Value}\n", main);
            Assert.Contains($"vb0 == {m.Groups[2].Value}", both);
        }
        Assert.Contains("if $zz_gpu_skinning_off && $zz_key_f9 == 0\nif $zz_notice_until == 0\n"
            + "$zz_notice_until = time + 10\nendif\nif time < $zz_notice_until\n"
            + "run = CustomShaderGpuSkinningNotice\nendif\nendif", GateWalk.Body(main, "[Present]"));
        ModBuilderTests.AssertEveryReferencedFileShips(main, build.OutDir);
        Assert.Equal($"WARNING: {project.Info.Name} requires GPU skinning to be enabled through your mod loader",
            GpuSkinningNotice.TextFor(project.Info.Name));
        // the picture is that text, and the next mod's starts below it
        var (width, height) = DdsHeader(File.ReadAllBytes(Path.Combine(build.OutDir, GpuSkinningNotice.ImageFile)));
        var drawn = NoticeText.Draw(GpuSkinningNotice.TextFor(project.Info.Name), 1000);
        Assert.Equal((drawn.Width, drawn.Height), (width, height));
        Assert.Contains((byte)255, drawn.Coverage);
        Assert.Contains($"x113 = x113 + {height + 5}\n", main);
        Assert.Contains("post x113 = 0", GateWalk.Body(main, "[Present]"));

        static (int, int) DdsHeader(byte[] dds) => (BitConverter.ToInt32(dds, 16), BitConverter.ToInt32(dds, 12));
    }

    [Theory]
    [InlineData(BuildMode.Automatic)]
    [InlineData(BuildMode.GpuSkinning)]
    public void The_gpu_file_is_guarded_and_checks_the_host_before_each_skinning_pass(BuildMode mode)
    {
        var env = MakeEnv();
        WriteCyclingDonor();
        var build = ReleasedBuild.Build(NewProject(), env, _out, mode: mode);
        string main = File.ReadAllText(Path.Combine(build.OutDir, "mod.ini"));
        Assert.Equal(0, GateWalk.Globals(main)["zz_skin_probe_size"]);
        Assert.DoesNotContain("SkinProbe", main);
        Assert.DoesNotContain("->Region", main);

        using var zip = System.IO.Compression.ZipFile.OpenRead(build.ZipPath!);
        var entry = Assert.Single(zip.Entries, e => e.FullName.EndsWith("/DISABLED_GPU_自动/gpu.ini", StringComparison.Ordinal));
        using var reader = new StreamReader(entry.Open(), new System.Text.UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        string gpu = reader.ReadToEnd();
        string first = gpu[..gpu.IndexOf('\n')];
        Assert.StartsWith(";", first);
        Assert.EndsWith("\U0001000Acondition = 1e-100 > 1", first);
        Assert.Contains("stride = 4\narray = 16\n", GateWalk.Body(gpu, "[Resource_SkinProbeSource]"));
        Assert.Equal("if $zz_skin_probe_size == 0\n"
            + "Resource_SkinProbeResult = copy_desc Resource_SkinProbeSource->Region(16,16)\n"
            + "$zz_skin_probe_size = Resource_SkinProbeResult->Size\nendif",
            GateWalk.Body(gpu, "[CommandListSkinProbe]").TrimEnd());
        var passes = gpu.Split('\n').Where(l => l.StartsWith("[TextureOverride_SkinPass", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, passes.Length);
        foreach (string pass in passes)
        {
            string body = GateWalk.Body(gpu, pass);
            Assert.Contains("run = CommandListSkinProbe\nif $zz_skin_probe_size == 16\nif vb2 == ", body);
            Assert.EndsWith("so0 = ref Resource_SaveSO0\nendif\nendif", body.TrimEnd());
        }
    }

    [Fact]
    public void Automatic_keeps_the_gpu_requirement_for_a_face()
    {
        var env = MakeEnv(lod0Shapes: 1, tierShapes: 1);
        WriteCyclingDonor();
        var result = ReleasedBuild.Build(NewProject(), env, _out, mode: BuildMode.Automatic);
        Assert.True(AsksForGpuSkinning(result.OutDir));
        Assert.EndsWith("_GPU-Skinning.zip", result.ZipPath);
        Assert.Contains(GpuSkinningNotice.Needed, File.ReadAllText(Path.Combine(result.OutDir, "mod.ini")));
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
            return (r, reads - before, BuiltIni.Read(r.OutDir));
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
        Assert.True(File.Exists(Path.Combine(automaticAgain.Result.OutDir, GuardedSkinning.Folder, "gpu.ini")));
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
