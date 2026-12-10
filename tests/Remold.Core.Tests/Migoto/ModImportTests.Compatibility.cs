using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Remold.App.ViewModels;
using Remold.Core;
using Remold.Core.Mesh;
using Remold.Core.Migoto;
using Remold.Core.Export;
using Remold.Core.Project;
using Remold.Core.Tests.Support;
using Remold.Core.Textures;
using Remold.Core.Workbench;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>The same fixtures built in compatibility mode, release 0.5's route: a Replace of a skinned
/// part goes through palette recovery. A test named <c>_in_compatibility_mode</c> pins compatibility mode's
/// account of a case the GPU-skinning test of the same name pins for the default mode.</summary>
public partial class ModImportTests
{
    [Fact]
    public void A_replacement_on_a_part_that_ships_lying_down_rebuilds_to_the_same_files_in_compatibility_mode()
    {
        // The other arm: the part's OWN rig stands it up, so the union is stated in scene-rest space and
        // the shipped floats are already stood up. The recorded rest is still what the file says about
        // itself, and the import must carry it through without standing anything up a second time.
        var env = MakeEnv(lyingDown: true);
        var p = NewProject("Lying");
        WriteDonorGlb(BodyBones, uprighting: QuarterTurn);
        AddReplace(p).BakedRest = RestBake.ToList(QuarterTurn);

        var (first, second) = RoundTrip(p, env, mode: BuildMode.Compatibility);

        var record = JsonDocument.Parse(File.ReadAllText(Path.Combine(first, "repair.json")))
            .RootElement.GetProperty("changes")[0];
        Assert.True(record.TryGetProperty("baked_rest", out _), "the fixture recorded no rest pose");
        Assert.Equal("scene_rest", record.GetProperty("geometry").GetProperty("union")
            .GetProperty("space").GetString());
        AssertRebuildsIdentically(first, second);
        AssertRepairDataMatches(first, second);
    }

    [Fact]
    public void A_replacement_on_its_own_part_builds_the_files_it_always_has_whatever_rest_its_file_records_in_compatibility_mode()
    {
        // Pins that a Replace hosted at its own part builds the same files it built before, whatever rest its
        // file records, and that the import rebuilds them. It does not pin that those files draw where the
        // Blender export showed: here the recorded rest is not the one the part's rig measures, and the new
        // mesh draws rotated by the recorded rest times the transpose of the measured one (row-vector) against
        // the export. That difference between the record and the measurement is a separate matter.
        var env = MakeEnv(lyingDown: true);
        var p = NewProject("LyingElsewhere");
        WriteDonorGlb(BodyBones, uprighting: QuarterTurnZ);
        AddReplace(p).BakedRest = RestBake.ToList(QuarterTurnZ);

        var (first, second) = RoundTrip(p, env, mode: BuildMode.Compatibility);

        Assert.Equal("scene_rest", JsonDocument.Parse(File.ReadAllText(Path.Combine(first, "repair.json")))
            .RootElement.GetProperty("changes")[0].GetProperty("geometry").GetProperty("union")
            .GetProperty("space").GetString());
        ModBuilderTests.AssertOutputMatchesGolden(first, "own_part_recorded_rest_build_compatibility_v1.json");
        AssertRebuildsIdentically(first, second);
    }

    [Fact]
    public void A_file_the_record_names_and_the_folder_does_not_hold_is_named_in_compatibility_mode()
    {
        var env = MakeEnv();
        var p = NewProject("Missing");
        WriteDonorGlb(BodyBones);
        AddReplace(p);
        var built = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);
        string gone = Directory.GetFiles(built.OutDir, "combined_skin_*.buf").Single();
        File.Delete(gone);

        var inspection = ModImport.Inspect(built.OutDir, gameFilesRead: true, _temp);

        Assert.Equal(ImportRefusalCause.MissingFile, inspection.Refusal!.Cause);
        Assert.Equal(CoreStrings.ImportMissingFile(Path.GetFileName(built.OutDir), Path.GetFileName(gone)),
            inspection.Refusal.Message);
    }

    [Fact]
    public void A_failed_import_leaves_no_folder_behind_in_compatibility_mode()
    {
        var env = MakeEnv();
        var p = NewProject("Broken");
        WriteDonorGlb(BodyBones);
        AddReplace(p);
        var built = ReleasedBuild.Build(p, env, _out, zip: false, mode: BuildMode.Compatibility);
        using var mod = ModImport.Inspect(built.OutDir, gameFilesRead: true, _temp).Mod!;
        // the buffer is named by the record and present at inspection, then gone by the time it is read
        File.Delete(Directory.GetFiles(built.OutDir, "combined_bind_*.buf").Single());
        string dest = Path.Combine(_root, "half");

        Assert.ThrowsAny<Exception>(() => Import(mod, dest, env));

        Assert.False(Directory.Exists(dest));
    }

    [Fact]
    public void Two_edits_naming_one_asset_come_back_with_the_mesh_each_of_them_ships_in_compatibility_mode()
    {
        // One asset, two positions, two different meshes: each position's own buffers are in the mod, and
        // reading one mesh back for both of them answers one of the two positions with the other's work.
        var env = MakeEnv();
        WriteDonorGlb(BodyBones, file: "donor2.glb", seed: 29);
        string built = BuildAuthored(TwoStateProjectOnOnePart(env, "donor2.glb"), env, "two-states",
            mode: BuildMode.Compatibility);
        NameOneAssetForEveryEdit(built);

        var (first, second) = RoundTrip(built, env, mode: BuildMode.Compatibility);

        var imported = AuthoredProjectSerializer.Load(
            Directory.GetDirectories(_root, "imported-*").Single());
        var meshes = imported.EditDefinitions
            .Where(edit => edit.Kind == EditDefinitionKind.Content)
            .Select(edit => ReplacementPositions(imported, edit)).ToList();
        Assert.Equal(2, meshes.Count);
        Assert.False(meshes[0].SequenceEqual(meshes[1]),
            "both positions came back with the same mesh");
        AssertRebuildsIdentically(first, second);
    }

    [Fact]
    public void A_named_key_group_position_comes_back_with_its_name_in_compatibility_mode()
    {
        var env = MakeEnv();
        WriteDonorGlb(BodyBones, file: "donor2.glb", seed: 29);
        string built = BuildAuthored(TwoStateProjectOnOnePart(env, "donor2.glb"), env, "named-state",
            mode: BuildMode.Compatibility);
        using var mod = ModImport.Inspect(built, gameFilesRead: true, _temp).Mod!;
        string dest = Path.Combine(_root, "named-state-project");

        Import(mod, dest, env);

        var imported = AuthoredProjectSerializer.Load(dest);
        var group = Assert.Single(imported.KeyGroups);
        Assert.Equal(new string?[] { null, "Second look" },
            group.States.Select(state => state.Label).ToArray());
    }

    /// <summary>A state's shortcut is built as a key that sets the group's position, recorded on that
    /// state, and comes back on the same state when the mod is imported.</summary>
    [Fact]
    public void A_state_shortcut_is_built_recorded_and_comes_back_on_its_state_in_compatibility_mode()
    {
        var env = MakeEnv();
        WriteDonorGlb(BodyBones, file: "donor2.glb", seed: 29);
        var project = TwoStateProjectOnOnePart(env, "donor2.glb");
        project.KeyGroups.Single().States[1].Shortcut = "CTRL F9";
        string built = BuildAuthored(project, env, "shortcut", mode: BuildMode.Compatibility);

        string ini = File.ReadAllText(Path.Combine(built, "mod.ini"));
        Assert.Contains("[Key_zz_key_ctrl_f9]\nkey = CTRL F9\nrun = CommandListKey_zz_key_ctrl_f9\n", ini);
        Assert.Contains("[CommandListKey_zz_key_ctrl_f9]\n$zz_key_f7 = 1\n", ini);
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(built, "repair.json"))))
            foreach (var change in doc.RootElement.GetProperty("changes").EnumerateArray())
            {
                var states = Assert.Single(change.GetProperty("key_groups").EnumerateArray())
                    .GetProperty("states").EnumerateArray().ToList();
                Assert.False(states[0].TryGetProperty("shortcut", out _));
                Assert.Equal("CTRL F9", states[1].GetProperty("shortcut").GetString());
            }

        using var mod = ModImport.Inspect(built, gameFilesRead: true, _temp).Mod!;
        string dest = Path.Combine(_root, "shortcut-project");
        Import(mod, dest, env);

        var group = Assert.Single(AuthoredProjectSerializer.Load(dest).KeyGroups);
        Assert.Equal(new string?[] { null, "CTRL F9" }, group.States.Select(state => state.Shortcut).ToArray());
    }

    /// <summary>A part answered two ways: two content edits, each with its own replacement, in the two
    /// positions of one key group. The second position carries a name of its own.</summary>
    private AuthoredProject TwoStateProjectOnOnePart(BuildEnv env, string secondGlb)
    {
        var p = NewProject("Two states");
        WriteDonorGlb(BodyBones);
        AddReplace(p);
        var project = LegacyProjectAdapter.Adapt(p, new LegacyProjectResolver(env).ResolvePart).Project;
        project.RootDir = _proj;

        var first = project.EditDefinitions.Single(edit => edit.Kind == EditDefinitionKind.Content);
        var geometrySlot = project.TargetSlots.Single(slot => slot.Input == TargetInputKind.Geometry);
        project.ProjectAssets.Add(new ProjectAsset
        {
            Id = "mesh-second", Kind = ProjectAssetKind.Geometry, Label = "Second", File = secondGlb,
        });
        project.EditDefinitions.Add(new EditDefinition
        {
            Id = "edit-second",
            Kind = EditDefinitionKind.Content,
            Target = new TargetPart
            {
                Subject = first.Target.Subject,
                Outfit = first.Target.Outfit,
                RendererSlot = first.Target.RendererSlot,
            },
            Label = "Second",
            Bindings = first.Bindings.Select(binding => new Binding
            {
                SlotId = binding.SlotId,
                Kind = binding.Kind,
                ProjectAssetId = string.Equals(binding.SlotId, geometrySlot.Id, StringComparison.Ordinal)
                    ? "mesh-second" : binding.ProjectAssetId,
            }).ToList(),
        });
        project.Always.Remove(first.Id);
        project.KeyGroups.Add(new KeyGroup
        {
            Id = "group-0001",
            Key = "F7",
            States = new List<KeyGroupState>
            {
                new() { Id = "state-0001", ActiveEditIds = new List<string> { first.Id } },
                new()
                {
                    Id = "state-0002",
                    Label = "Second look",
                    ActiveEditIds = new List<string> { "edit-second" },
                },
            },
        });
        Assert.Empty(AuthoredProjectValidator.Errors(project));
        return project;
    }

    [Fact]
    public void A_pooled_replace_with_maps_rebuilds_to_the_same_files()
    {
        // The whole bar in one case: the shipped streams are read back into a donor, the shipped maps into
        // authored pictures, and the rebuild lands on the same bytes. The body lists the mate's bone and
        // never moves it, so the donor weighting it pools the mate.
        var env = MakeEnv(bodyTabledOnly: new[] { MateBones[0] });
        var p = NewProject();
        WriteDonorGlb(BodyBones.Append(MateBones[0]).ToArray());
        using (var img = new Image<Rgba32>(8, 8, new Rgba32(200, 100, 50, 255)))
            img.SaveAsPng(Path.Combine(_proj, "s0.png"));
        AddReplace(p, new List<SubmeshTextures>
        {
            new() { Submesh = 0, Albedo = "s0.png" },
            new() { Submesh = 1 },
        });

        var (first, second) = RoundTrip(p, env, mode: BuildMode.Compatibility);

        AssertRebuildsIdentically(first, second);
        AssertRepairDataMatches(first, second);
    }

    [Fact]
    public void A_replace_over_a_coverage_group_rebuilds_to_the_same_files()
    {
        // The group bones ride palette slots past the union, and only the record says which bone each slot
        // stands for. Read back against the union alone they would name the wrong bones — silently.
        var env = MakeEnv(contextSiblings: true, bodyTabledOnly: new[] { GroupBone });
        var p = NewProject("Group");
        WriteDonorGlb(BodyBones.Append(GroupBone).ToArray());
        AddReplace(p);

        var (first, second) = RoundTrip(p, env, mode: BuildMode.Compatibility);

        AssertRebuildsIdentically(first, second);
    }

    [Theory]
    [InlineData(BuildMode.Compatibility)]
    [InlineData(BuildMode.GpuSkinning)]
    public void A_released_replacement_weighting_another_parts_bone_imports_and_its_rebuild_names_the_bone(
        BuildMode rebuild)
    {
        // A released mod's replacement can weight another part's bones. Such a mod is built here against an
        // install whose body lists the mate's bone, and read back against one whose body does not: the
        // record is a released pooled one, its union holding the mate's bone the donor rides. It
        // imports into a project like any other, and its rebuild is refused in either mode with the
        // sentence that names the bone.
        var p = NewProject("Borrowed");
        WriteDonorGlb(BodyBones.Append(MateBones[0]).ToArray());
        AddReplace(p);
        string released = ReleasedBuild.Build(p, MakeEnv(bodyTabledOnly: new[] { MateBones[0] }), _out,
            zip: false, mode: BuildMode.Compatibility).OutDir;
        var record = JsonDocument.Parse(File.ReadAllText(Path.Combine(released, "repair.json")))
            .RootElement.GetProperty("changes")[0].GetProperty("geometry");
        Assert.Contains(MateBones[0].ToString(), record.GetProperty("union").GetProperty("bones")
            .EnumerateArray().Select(e => e.GetString()));

        var ex = Assert.Throws<AuthoredRefusalException>(() => RoundTrip(released, MakeEnv(), mode: rebuild));

        // the imported donor names the bone by the joint its record rigs, the hash the record stores
        Assert.Equal(CoreStrings.BuildSkinnedOffTable("body",
            CoreStrings.BuildSkinnedOffTableBone_Other($"bone_{MateBones[0]:x8}", 2)), ex.Message);
    }
}
