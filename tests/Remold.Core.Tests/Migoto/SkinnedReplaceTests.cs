using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Remold.Core.Export;
using Remold.Core.Mesh;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Skeleton;
using Remold.Core.Text;
using Remold.Core.Tests.Support;
using Remold.Core.Workbench;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>
/// A skinned part replaced through the game's own skinning pass: per detail level, the donor drawn a second
/// time at the pass into a buffer of the mod's own for each copy on screen, and the part's draws reading
/// that buffer. Covers the hash the pass is keyed on, the emitted text, the build rules (a bone the part
/// lacks, a bone a lower level lacks, a level reading fewer bones, a level stating a bone differently), the
/// sidecar's requirement and the import of a built mod.
/// </summary>
public partial class SkinnedReplaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gf2-skinned-" + Guid.NewGuid().ToString("N"));
    private readonly string _proj;
    private readonly string _out;
    private readonly string _temp;

    public SkinnedReplaceTests()
    {
        _proj = Path.Combine(_root, "proj");
        _out = Path.Combine(_root, "build");
        _temp = Path.Combine(_root, "temp");
        Directory.CreateDirectory(_proj);
        Directory.CreateDirectory(_out);
        Directory.CreateDirectory(_temp);
    }

    /// <summary>Every build this test left behind is scanned for what would make the host check every draw
    /// again after it, then removed.</summary>
    public void Dispose()
    {
        try { PostCheckScan.AssertNoneUnder(_root); }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    private const string Part = "c_bodyx01_body_lod0";
    /// <summary>The fixture part as a build sentence names it: its token, as the Edit page shows it.</summary>
    private const string ShownPart = "body";
    private const string Tier = "c_bodyx01_body_lod1";

    // the subject's own skeleton, Root > Hip > Tail, and a bone it does not hold; each mesh bone hash is a
    // path the skeleton spells
    private static readonly uint Root = BoneTable.Hash("Root");
    private static readonly uint Hip = BoneTable.Hash("Root/Hip");
    private static readonly uint Tail = BoneTable.Hash("Root/Hip/Tail");
    private static readonly uint Stray = BoneTable.Hash("Stray");

    private static readonly SubjectSkeleton Skeleton = new(new[]
    {
        new SubjectBone("Root", -1), new SubjectBone("Hip", 0), new SubjectBone("Tail", 1),
    });

    /// <summary>The name a bone carries in the donor file, which is the name Blender lists.</summary>
    private static string Joint(uint hash) => $"bone_{hash:x8}";

    private static float[] Cloud(int verts, int seed)
    {
        var pos = new float[verts * 3];
        for (int i = 0; i < pos.Length; i++)
        {
            uint h = (uint)(seed * 97) + (uint)i * 2654435761u;
            h ^= h >> 13; h *= 2246822519u; h ^= h >> 16;
            pos[i] = h % 1000 / 250f - 2f;
        }
        return pos;
    }

    private static int[] WrappedTris(int verts) =>
        Enumerable.Range(0, verts).SelectMany(v => new[] { v, (v + 1) % verts, (v + 2) % verts }).ToArray();

    /// <summary>The body: its full-detail mesh on <paramref name="lod0Bones"/>, its lower level on
    /// <paramref name="tierBones"/> read <paramref name="tierWidth"/> bones per vertex, with
    /// <paramref name="tierBinds"/> stating a bone apart from the identity every other bind takes, and each
    /// mesh declaring <paramref name="lod0Shapes"/> and <paramref name="tierShapes"/> blend shapes. With
    /// <paramref name="tierStatic"/> the lower level stores no bones and no skin weights.</summary>
    private BuildEnv MakeEnv(uint[]? lod0Bones = null, uint[]? tierBones = null, int tierWidth = 4,
        IReadOnlyDictionary<uint, Matrix4x4>? tierBinds = null, int lod0Shapes = 0, int tierShapes = 0,
        bool tierStatic = false)
    {
        string b0 = Path.Combine(_root, "k0.bundle");
        string b1 = Path.Combine(_root, "k1.bundle");
        SyntheticBundle.BuildOneSkinnedMesh(b0, Part, Cloud(32, 5), WrappedTris(32), lod0Bones ?? new[] { Root, Hip, Tail },
            blendShapes: lod0Shapes);
        if (tierStatic)
            SyntheticBundle.BuildOneMesh(b1, Tier, Cloud(24, 9), WrappedTris(24));
        else
            SyntheticBundle.BuildOneSkinnedMesh(b1, Tier, Cloud(24, 9), WrappedTris(24), tierBones ?? new[] { Root, Hip, Tail },
                skinWidth: tierWidth, bindPoses: tierBinds, blendShapes: tierShapes);
        var bytes = new Dictionary<string, byte[]>
        {
            ["bundle0"] = File.ReadAllBytes(b0),
            ["bundle1"] = File.ReadAllBytes(b1),
        };
        var addresses = new Dictionary<string, string> { ["addr_body"] = "bundle0", ["addr_body_l1"] = "bundle1" };
        var model = new SubjectModel("Bodyx", "BodyxSSR01", SubjectSource.Prefab, new[]
        {
            new SubjectPart("body", Part, "addr_body", Array.Empty<SubjectMaterial>(),
                SiblingTiers: new[] { new RecipeTierSlot(Tier, "addr_body_l1") }),
        }, Skeleton, Problems: Array.Empty<string>());
        return new BuildEnv(
            (c, s) => c == "Bodyx" && s == "BodyxSSR01" ? model : null,
            a => addresses.GetValueOrDefault(a),
            id => bytes.GetValueOrDefault(id),
            CatalogVersion: "12345",
            AppVersion: "test-1.0",
            BundleContentHash: id => id == "bundle0" ? "cafebabe" : null).Exact();
    }

    private BufferHash.Hashes Hashes(string bundleFile, string mesh) =>
        BufferHash.Compute(File.ReadAllBytes(Path.Combine(_root, bundleFile)), mesh);

    /// <summary>A six-vertex donor in two submeshes. <paramref name="influences"/> gives each vertex its
    /// (bone, weight) pairs, up to four.</summary>
    private void WriteDonorGlb(uint[] bones, Func<int, (uint Bone, float Weight)[]> influences,
        string file = "donor.glb", int seed = 11)
    {
        const int verts = 6;
        var bi = new float[verts * 4];
        var bw = new float[verts * 4];
        for (int v = 0; v < verts; v++)
        {
            var pairs = influences(v);
            for (int k = 0; k < pairs.Length; k++)
            {
                bi[v * 4 + k] = Array.IndexOf(bones, pairs[k].Bone);
                bw[v * 4 + k] = pairs[k].Weight;
            }
        }
        var mesh = new UnityMesh
        {
            Name = "donor",
            VertexCount = verts,
            Channels = new Dictionary<string, float[]>
            {
                ["Vertex"] = Cloud(verts, seed),
                ["Normal"] = Enumerable.Range(0, verts).SelectMany(_ => new float[] { 0, 1, 0 }).ToArray(),
                ["Tangent"] = Enumerable.Range(0, verts).SelectMany(_ => new float[] { 1, 0, 0, 1 }).ToArray(),
                ["TexCoord0"] = Enumerable.Range(0, verts).SelectMany(v => new float[] { v / 8f, v / 8f }).ToArray(),
                ["BlendWeight"] = bw,
                ["BlendIndices"] = bi,
            },
            Dims = new Dictionary<string, int>
            {
                ["Vertex"] = 3, ["Normal"] = 3, ["Tangent"] = 4, ["TexCoord0"] = 2,
                ["BlendWeight"] = 4, ["BlendIndices"] = 4,
            },
            Submeshes = new List<int[]> { new[] { 0, 1, 2 }, new[] { 3, 4, 5 } },
        };
        var skin = new MeshSkin { BoneHashes = bones, BindPoses = bones.Select(_ => Matrix4x4.Identity).ToArray() };
        MeshGltf.ExportRiggedGlb(mesh, skin, _ => null, Path.Combine(_proj, file));
    }

    /// <summary>Every vertex on one bone at full weight, cycling Root, Hip, Tail.</summary>
    private void WriteCyclingDonor(string file = "donor.glb", int seed = 11) =>
        WriteDonorGlb(new[] { Root, Hip, Tail }, v => new[] { (new[] { Root, Hip, Tail }[v % 3], 1f) }, file, seed);

    private ModProject NewProject(string name = "Skinned")
    {
        var p = new ModProject { RootDir = _proj };
        p.Info.Name = name;
        p.Selection.Add(new SelectionEntry { Character = "Bodyx", Outfit = "BodyxSSR01" });
        p.Targets.Add(new ProjectTarget
        {
            AssetType = "Mesh", Bundle = "bundle0", ObjectName = Part,
            SubjectCharacter = "Bodyx", SubjectOutfit = "BodyxSSR01", ReplaceFile = "donor.glb",
        });
        return p;
    }

    /// <summary>The (index, weight) pairs of one vertex of a four-wide skin stream.</summary>
    private static (uint Index, float Weight)[] Influences(byte[] stream, int vertex) =>
        Enumerable.Range(0, 4).Select(k => (BitConverter.ToUInt32(stream, vertex * 32 + 16 + 4 * k),
            BitConverter.ToSingle(stream, vertex * 32 + 4 * k))).Where(p => p.Item2 > 0).ToArray();

    // ---- the pass key ---------------------------------------------------------------------------------

    [Fact]
    public void The_pass_is_keyed_on_stream_0_hashed_as_a_static_buffer_of_its_content()
    {
        // The skinning pass binds the mesh's stream 0 in slot 0 as a static buffer created with that
        // content, so its hash covers the bytes and a vertex-buffer description of their length. The
        // dynamic slot-0 hash a pass-less draw binds covers the length alone.
        MakeEnv();
        var field = new Remold.Core.Bundles.BundleReader()
            .GetMeshField(File.ReadAllBytes(Path.Combine(_root, "k0.bundle")), Part)!;
        var raw = MeshRaw.From(field);
        var stream0 = raw.StreamBytes(raw.StreamIds.IndexOf(0));
        var desc = new byte[24];
        BitConverter.TryWriteBytes(desc.AsSpan(0, 4), (uint)stream0.Length);
        BitConverter.TryWriteBytes(desc.AsSpan(8, 4), 1u);   // vertex buffer, default usage, no CPU access

        uint expected = BufferHash.Crc32cSoftware(stream0.Concat(desc).ToArray());
        var hashes = BufferHash.Compute(raw);

        Assert.Equal(expected, hashes.Vb0Content);
        Assert.NotEqual(hashes.Vb0, hashes.Vb0Content);
        // the same rule the static streams 1 and 2 are hashed by
        var stream2 = raw.StreamBytes(raw.StreamIds.IndexOf(2));
        Assert.Equal(BufferHash.HashStatic(stream2, bind: 1), hashes.Vb2);
    }

    // ---- the build ------------------------------------------------------------------------------------

    /// <summary>A pass section's body: when slot 2 holds the level's tagged stream 2 and an output target is
    /// bound, mark the copy, draw the donor into the copy's element, and put back slots 0, 2 and the
    /// output target.</summary>
    private static string PassBody(int tag, string pool, string copy, string vb0, string skin, int verts) =>
        GuardedPass(PassWork(tag, pool, copy, vb0, skin, verts));

    /// <summary>A pass section's commands behind its check that the loader can run them.</summary>
    private static string GuardedPass(string work) => GuardedSkinning.PassGuard + work + "endif\n\n";

    private static string PassWork(int tag, string pool, string copy, string vb0, string skin, int verts) =>
        $"if vb2 == {tag} && @so0 != 0\n{copy} = @so0\n${pool}[{copy}] = 1\n"
        + "Resource_SaveVB0 = ref vb0\nResource_SaveVB2 = ref vb2\nResource_SaveSO0 = ref so0\n"
        + $"vb0 = {vb0}\nvb2 = {skin}\nso0 = ref {pool}[{copy}]\ndraw = {verts}, 0\n"
        + "vb0 = Resource_SaveVB0\nvb2 = Resource_SaveVB2\nso0 = ref Resource_SaveSO0\nendif\n";

    /// <summary>Whether any line of <paramref name="ini"/> is a command run after a draw.</summary>
    private static bool HasPostCommand(string ini) => ini.Split("\n[")
        .Any(section => !section.StartsWith("Present]") && Regex.IsMatch(section, @"(?m)^\s*post\s"));

    [Fact]
    public void A_build_whose_only_replacement_is_skinned_has_no_command_run_after_a_draw()
    {
        // the host checks every draw's slots a second time while any section has such a command
        var env = MakeEnv();
        var p = NewProject();
        WriteCyclingDonor();

        var r = ReleasedBuild.Build(p, env, _out, zip: false);

        string ini = BuiltIni.Read(r.OutDir);
        Assert.Contains("[TextureOverride_SkinPass_bodyx_body]", ini);
        Assert.False(HasPostCommand(ini), "a skinned build runs a command after a draw");
        // the emitter-level build with a routed draw and an authored picture neither
        Assert.False(HasPostCommand(BuiltIni.Read(RunEmitterBuild())));
    }

    [Fact]
    public void A_skinned_part_is_replaced_at_every_level_through_the_games_pass()
    {
        var env = MakeEnv();
        var p = NewProject();
        WriteCyclingDonor();

        var r = ReleasedBuild.Build(p, env, _out, zip: false);

        string ini = BuiltIni.Read(r.OutDir);
        ModBuilderTests.AssertNoDuplicateSections(ini);
        ModBuilderTests.AssertEveryReferencedFileShips(ini, r.OutDir);
        var lod0 = Hashes("k0.bundle", Part);
        var lod1 = Hashes("k1.bundle", Tier);
        // each level: a pool of the donor's six vertices in its stream-0 shape, the tag on its stream 2 and
        // its pass, which acts before the game's draw
        foreach (var (tail, h) in new[] { ("", lod0), ("_1", lod1) })
        {
            Assert.Contains($"[PoolSkin_bodyx_body{tail}]\npool_size = 16\npool_index_type = fifo\n"
                + "pool_element_type_switch_reset = 0\npool_expiration_timeout_frames = 30\ntype = Buffer\n"
                + "stride = 40\narray = 6\nbind_flags = stream_output vertex_buffer\n", ini);
            int tag = MigotoEmitter.RetexTag($"{h.Vb2:x8}");
            Assert.Contains($"[TextureOverride_SkinTag_{h.Vb2:x8}]\nhash = {h.Vb2:x8}\nfilter_index = {tag}\n"
                + "match_priority = 100\n\n", ini);
            Assert.Contains($"[TextureOverride_SkinPass_bodyx_body{tail}]\nhash = {h.Vb0Content:x8}\nmatch_priority = 0\n"
                + PassBody(tag, $"PoolSkin_bodyx_body{tail}", "$zz_copy_bodyx_body", "Resource_SkinVB0_bodyx_body",
                    $"Resource_SkinData_bodyx_body{tail}", 6), ini);
            // the draw takes this copy's key off slot 0, and draws only where the pass marked it
            Assert.Contains($"[TextureOverride_Skin_bodyx_body{tail}]\nhash = {h.Ib:x8}\nmatch_priority = 0\n"
                + "$zz_copy_bodyx_body = @vb0\n"
                + $"$zz_skt_bodyx_body = {(tail.Length == 0 ? 0 : 1)}\n"
                + $"if $PoolSkin_bodyx_body{tail}[$zz_copy_bodyx_body] == 1\nhandling = skip\n"
                + "run = CommandListSkin_bodyx_body\nendif\n", ini);
        }
        // the draw binds the copy's element of the drawing level's pool, the donor's stream 1 and index
        // buffer, draws each range from vertex 0, and leaves slot 3 alone
        string list = ini[ini.IndexOf("[CommandListSkin_bodyx_body]", StringComparison.Ordinal)..];
        Assert.StartsWith("[CommandListSkin_bodyx_body]\nResource_SaveVB0 = ref vb0\nResource_SaveVB1 = ref vb1\n"
            + "Resource_SaveIB = ref ib\n"
            + "if $zz_skt_bodyx_body == 0\nvb0 = ref PoolSkin_bodyx_body[$zz_copy_bodyx_body]\nendif\n"
            + "if $zz_skt_bodyx_body == 1\nvb0 = ref PoolSkin_bodyx_body_1[$zz_copy_bodyx_body]\nendif\n"
            + "vb1 = Resource_SkinVB1_bodyx_body\nib = Resource_SkinIB_bodyx_body\n"
            + "drawindexed = 3, 0, 0\ndrawindexed = 3, 3, 0\n"
            + "vb0 = Resource_SaveVB0\nvb1 = Resource_SaveVB1\nib = Resource_SaveIB\n", list);
        Assert.DoesNotContain("vb3", list);
        // no pooled-route artefacts at all
        var shipped = Directory.GetFiles(r.OutDir).Select(Path.GetFileName).ToList();
        Assert.DoesNotContain(shipped, f => f!.StartsWith("combined_") || f!.StartsWith("rigid_")
            || (f!.EndsWith(".hlsl") && f != GpuSkinningNotice.ShaderFile) || f!.Contains("_cpinv"));
        // the record names the route
        using var repair = JsonDocument.Parse(File.ReadAllText(Path.Combine(r.OutDir, "repair.json")));
        Assert.Equal("skinned", repair.RootElement.GetProperty("changes")[0].GetProperty("route").GetString());
    }

    [Fact]
    public void A_mod_with_a_skinned_replacement_says_it_needs_gpu_skinning_and_one_without_does_not()
    {
        var env = MakeEnv();
        var p = NewProject();
        WriteCyclingDonor();
        var r = ReleasedBuild.Build(p, env, _out, zip: false);
        using (var sidecar = JsonDocument.Parse(File.ReadAllText(Path.Combine(r.OutDir, "gf2mod.json"))))
        {
            Assert.True(sidecar.RootElement.GetProperty("requires_gpu_skinning").GetBoolean());
            // and a manager reading it sees every hash the passes act on
            var published = sidecar.RootElement.GetProperty("override_hashes").EnumerateArray()
                .Select(e => e.GetString()).ToList();
            Assert.Contains($"{Hashes("k0.bundle", Part).Vb0Content:x8}", published);
            Assert.Contains($"{Hashes("k1.bundle", Tier).Vb2:x8}", published);
        }

        var hide = new ModProject { RootDir = _proj };
        hide.Info.Name = "Hidden";
        hide.Selection.Add(new SelectionEntry { Character = "Bodyx", Outfit = "BodyxSSR01" });
        hide.SetHidden("Bodyx", "BodyxSSR01", Part, true);
        var hidden = ReleasedBuild.Build(hide, env, Path.Combine(_root, "hidden"), zip: false);
        using var plain = JsonDocument.Parse(File.ReadAllText(Path.Combine(hidden.OutDir, "gf2mod.json")));
        Assert.False(plain.RootElement.TryGetProperty("requires_gpu_skinning", out _));
    }

    [Fact]
    public void A_part_on_a_spring_chain_is_replaced_through_the_games_pass_with_the_chain_posing_the_new_mesh()
    {
        // the first bone of one of the game's spring chains, in the part's own table at every level
        uint spring = BoneTable.Hash("Root_M/Spring01");
        var bones = new[] { Root, Hip, Tail, spring };
        Assert.True(BoneTable.HasSpringChain(bones));
        var env = MakeEnv(lod0Bones: bones, tierBones: bones);
        var p = NewProject();
        WriteDonorGlb(new[] { Root, spring }, v => new[] { (v % 2 == 0 ? spring : Root, 1f) });

        var r = ReleasedBuild.Build(p, env, _out, zip: false);

        string ini = BuiltIni.Read(r.OutDir);
        Assert.Contains($"[TextureOverride_SkinPass_bodyx_body]\nhash = {Hashes("k0.bundle", Part).Vb0Content:x8}\n", ini);
        Assert.Contains($"[TextureOverride_SkinPass_bodyx_body_1]\nhash = {Hashes("k1.bundle", Tier).Vb0Content:x8}\n", ini);
        // the spring vertices are skinned by the chain's bone at both levels
        foreach (string file in new[] { "skin_data_bodyx_body.buf", "skin_data_bodyx_body_1.buf" })
        {
            var data = File.ReadAllBytes(Path.Combine(r.OutDir, file));
            for (int v = 0; v < 6; v++)
                Assert.Equal(new[] { (v % 2 == 0 ? 3u : 0u, 1f) }, Influences(data, v));
        }
    }

    /// <summary>The geometry asset marked as sent back from a session that showed the part centred on
    /// <paramref name="centre"/>.</summary>
    private static Action<AuthoredProject> Recorded(Vector3 centre) => project =>
    {
        var asset = project.ProjectAssets.Single(a => a.Kind == ProjectAssetKind.Geometry);
        asset.HiddenCentred = true;
        asset.Shift = HiddenPart.ToList(centre);
    };

    private static bool IsOriginalMeshChanged(string warning) =>
        CatalogShape.Of(CoreStrings.BuildOriginalMeshChanged(CatalogShape.Any)).IsMatch(warning);

    [Fact]
    public void A_part_the_game_starts_hidden_warns_when_its_original_mesh_no_longer_has_the_recorded_centre()
    {
        // the part shrunk out of sight by its placement, so Blender showed it centred
        var shrunk = Matrix4x4.CreateScale(0.01f) * Matrix4x4.CreateTranslation(0.5f, 1.25f, 0);
        var env = MakeEnv() with { PlacementOf = (_, _, _) => (shrunk, null) };
        var field = new Remold.Core.Bundles.BundleReader()
            .GetMeshField(File.ReadAllBytes(Path.Combine(_root, "k0.bundle")), Part)!;
        var stock = HiddenPart.Centre(UnityMesh.Decode(field), null);
        WriteCyclingDonor();

        var same = ReleasedBuild.Build(NewProject(), env, Path.Combine(_root, "same"), zip: false,
            adapted: Recorded(stock));
        var changed = ReleasedBuild.Build(NewProject(), env, Path.Combine(_root, "changed"), zip: false,
            adapted: Recorded(stock + new Vector3(0.25f, 0, -0.125f)));

        Assert.DoesNotContain(same.Warnings, IsOriginalMeshChanged);
        Assert.Single(changed.Warnings, IsOriginalMeshChanged);
    }

    // ---- the build rules ------------------------------------------------------------------------------

    [Fact]
    public void A_sentence_names_a_bone_without_the_hash_the_export_appends_unless_that_leaves_it_ambiguous()
    {
        var shown = SkinnedCompile.ShownJointNames(new Dictionary<uint, string>
        {
            [0x0000a001] = "Bip001 Pelvis_0000a001",
            // two bones of one name under different parents: each keeps the file's own name
            [0x0000a002] = "Skirt_0000a002",
            [0x0000a003] = "Skirt_0000a003",
            // a bone the export could not name is named by its hash, which stays
            [0x0000a004] = "bone_0000a004",
            // a name carrying no hash is shown as it is
            [0x0000a005] = "Tail",
        });

        Assert.Equal("Bip001 Pelvis", shown[0x0000a001]);
        Assert.Equal("Skirt_0000a002", shown[0x0000a002]);
        Assert.Equal("Skirt_0000a003", shown[0x0000a003]);
        Assert.Equal("bone_0000a004", shown[0x0000a004]);
        Assert.Equal("Tail", shown[0x0000a005]);
    }

    [Fact]
    public void The_weight_gate_reads_a_replacement_file_once_and_again_when_the_file_or_the_bones_change()
    {
        WriteDonorGlb(new[] { Root, Hip, Stray }, v => new[] { (v < 2 ? Stray : Root, 1f) });
        string file = Path.Combine(_proj, "donor.glb");
        var gate = new Remold.Core.Workbench.ReplacementWeightGate();

        var off = gate.OffTable(file, new[] { Root, Hip })!;
        var bone = Assert.Single(off);
        Assert.Equal(Stray, bone.Hash);
        Assert.Equal(2, bone.Vertices);
        // the same file against the same bones is the kept answer
        Assert.Same(off, gate.OffTable(file, new[] { Root, Hip }));
        // a table that has the bone answers for itself
        Assert.Empty(gate.OffTable(file, new[] { Root, Hip, Stray })!);
        // the file sent back again with its weights moved is read again
        WriteDonorGlb(new[] { Root, Hip }, v => new[] { (v < 2 ? Hip : Root, 1f) });
        File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddSeconds(2));
        Assert.Empty(gate.OffTable(file, new[] { Root, Hip })!);
        // a file that is not there is the build's to report
        Assert.Null(gate.OffTable(Path.Combine(_proj, "missing.glb"), new[] { Root }));
    }

    [Fact]
    public void A_donor_weighting_a_bone_the_part_lacks_is_refused_naming_the_part_the_bone_and_its_vertices()
    {
        var env = MakeEnv();
        var p = NewProject();
        WriteDonorGlb(new[] { Root, Hip, Stray }, v => new[] { (v < 2 ? Stray : Root, 1f) });

        var ex = Assert.Throws<AuthoredRefusalException>(() => ReleasedBuild.Build(p, env, _out, zip: false));

        Assert.Equal(CoreStrings.BuildSkinnedOffTable(ShownPart,
            CoreStrings.BuildSkinnedOffTableBone_Other(Joint(Stray), 2)), ex.Message);
    }

    [Theory]
    [InlineData(BuildMode.GpuSkinning)]
    [InlineData(BuildMode.Automatic)]
    [InlineData(BuildMode.Compatibility)]
    public void A_lower_level_storing_no_skin_weights_keeps_its_original_mesh_and_the_build_says_so(BuildMode mode)
    {
        var env = MakeEnv(tierStatic: true);
        var p = NewProject();
        WriteCyclingDonor();

        var r = ReleasedBuild.Build(p, env, _out, zip: false, mode: mode);

        // one line names the part and the level, whichever route the mode builds
        Assert.Single(r.Warnings, CatalogShape.Of(CoreStrings.BuildTierUnprepared(
            CoreStrings.BuildDetailLevelFurthest, ShownPart, CatalogShape.Any)).IsMatch);
        string ini = BuiltIni.Read(r.OutDir);
        ModBuilderTests.AssertNoDuplicateSections(ini);
        ModBuilderTests.AssertEveryReferencedFileShips(ini, r.OutDir);
        // the full-detail level is replaced; no section replaces or hides the lower level's draw
        Assert.NotEmpty(SectionsOn(ini, $"{Hashes("k0.bundle", Part).Ib:x8}"));
        var lod1 = Hashes("k1.bundle", Tier);
        Assert.DoesNotContain($"{lod1.Ib:x8}", ini);
        Assert.DoesNotContain($"{lod1.Vb0Content:x8}", ini);
    }

    [Fact]
    public void A_lower_level_storing_no_skin_weights_is_named_with_its_reason_in_a_gpu_skinning_build()
    {
        var env = MakeEnv(tierStatic: true);
        var p = NewProject();
        WriteCyclingDonor();

        var r = ReleasedBuild.Build(p, env, _out, zip: false);

        Assert.Equal(new[]
        {
            CoreStrings.BuildTierUnprepared(CoreStrings.BuildDetailLevelFurthest, ShownPart,
                CoreStrings.SkinReasonNoWeights),
        }, r.Warnings);
    }

    [Fact]
    public void A_lower_level_whose_skin_no_pass_reads_still_stops_the_build()
    {
        // three bones per vertex is a width the game's skinning pass does not read
        var env = MakeEnv(tierWidth: 3);
        var p = NewProject();
        WriteCyclingDonor();

        var ex = Assert.Throws<AuthoredRefusalException>(() => ReleasedBuild.Build(p, env, _out, zip: false));

        Assert.Equal(CoreStrings.BuildCantBeReplaced(ShownPart, CoreStrings.SkinReasonUnreadableLayout), ex.Message);
    }

    [Fact]
    public void A_bone_a_lower_level_lacks_moves_to_its_nearest_ancestor_there_and_the_build_says_so()
    {
        var env = MakeEnv(tierBones: new[] { Root, Hip });
        var p = NewProject();
        WriteCyclingDonor();

        var r = ReleasedBuild.Build(p, env, _out, zip: false);

        // the two Tail vertices follow Hip at the lower level, and only there: the result names the bone
        // once for the part, and the build log has the level's count
        Assert.Single(r.Warnings, CatalogShape.Of(CoreStrings.BuildSkinnedLowerLevelsLack_One(CatalogShape.Any,
            CoreStrings.BuildSkinnedBoneNamed(Joint(Tail)))).IsMatch);
        Assert.Contains(r.Diagnostics, d => d.Contains($"2 donor vertices on {Joint(Tail)} follow {Joint(Hip)}",
            StringComparison.Ordinal));
        var lower = File.ReadAllBytes(Path.Combine(r.OutDir, "skin_data_bodyx_body_1.buf"));
        for (int v = 0; v < 6; v++)
            Assert.Equal(new[] { ((uint)(v % 3 == 0 ? 0 : 1), 1f) }, Influences(lower, v));
        // the full-detail level keeps its own Tail
        var full = File.ReadAllBytes(Path.Combine(r.OutDir, "skin_data_bodyx_body.buf"));
        Assert.Equal(new[] { (2u, 1f) }, Influences(full, 2));
    }

    [Fact]
    public void A_bone_a_lower_level_lacks_with_no_ancestor_there_follows_the_levels_own_mesh_and_the_build_says_so()
    {
        // the level has neither Root nor anything above it; its own vertices alternate Hip and Tail
        var env = MakeEnv(tierBones: new[] { Hip, Tail });
        var p = NewProject();
        WriteCyclingDonor();

        var r = ReleasedBuild.Build(p, env, _out, zip: false);

        Assert.Single(r.Warnings, CatalogShape.Of(CoreStrings.BuildSkinnedLowerLevelsLack_One(CatalogShape.Any,
            CoreStrings.BuildSkinnedBoneNamed(Joint(Root)))).IsMatch);
        Assert.Contains(r.Diagnostics, d => d.Contains(
            $"2 donor vertices on {Joint(Root)} take the weights of the level's own nearest vertex",
            StringComparison.Ordinal));
        var placed = File.ReadAllBytes(Path.Combine(r.OutDir, "skin_vb0_bodyx_body.buf"));
        var own = Cloud(24, 9);
        var lower = File.ReadAllBytes(Path.Combine(r.OutDir, "skin_data_bodyx_body_1.buf"));
        for (int v = 0; v < 6; v++)
        {
            // a Root vertex takes the bone of the level's own nearest vertex; Hip and Tail keep their own
            uint slot = (v % 3) switch
            {
                0 => (uint)(Enumerable.Range(0, 24).MinBy(t => Vector3.DistanceSquared(Vec3(placed, v * 40),
                    new Vector3(own[t * 3], own[t * 3 + 1], own[t * 3 + 2]))) % 2),
                1 => 0u,
                _ => 1u,
            };
            Assert.Equal(new[] { (slot, 1f) }, Influences(lower, v));
        }
    }

    [Fact]
    public void A_vertex_weighted_to_more_bones_than_a_level_reads_keeps_its_strongest_there_and_the_build_says_so()
    {
        var env = MakeEnv(tierWidth: 1);
        var p = NewProject();
        WriteDonorGlb(new[] { Root, Hip, Tail }, v => new[] { (Root, 0.3f), (Hip, 0.7f) });

        var r = ReleasedBuild.Build(p, env, _out, zip: false);

        // all six vertices, at the one weight the level reads: one line for the part, the count in the log
        Assert.Single(r.Warnings, CatalogShape.Of(CoreStrings.BuildSkinnedLowerLevelsAdjusted(CatalogShape.Any))
            .IsMatch);
        Assert.Contains(r.Diagnostics, d => d.Contains(
            "6 donor vertices keep only their strongest 1 bone weight(s)", StringComparison.Ordinal));
        // one weight and one index per vertex at that level: Hip, renormalised to the whole weight
        var lower = File.ReadAllBytes(Path.Combine(r.OutDir, "skin_data_bodyx_body_1.buf"));
        Assert.Equal(6 * 8, lower.Length);
        for (int v = 0; v < 6; v++)
        {
            Assert.Equal(1f, BitConverter.ToSingle(lower, v * 8));
            Assert.Equal(1u, BitConverter.ToUInt32(lower, v * 8 + 4));
        }
    }

    /// <summary>The build result's one line on a part whose lower detail levels changed the new mesh,
    /// whichever of its sentences it is.</summary>
    private static bool IsLowerLevelsNote(string warning) =>
        CatalogShape.Of(CoreStrings.BuildSkinnedLowerLevelsAdjusted(CatalogShape.Any)).IsMatch(warning)
        || CatalogShape.Of(CoreStrings.BuildSkinnedLowerLevelsLack_One(CatalogShape.Any, CatalogShape.Any))
            .IsMatch(warning)
        || CatalogShape.Of(CoreStrings.BuildSkinnedLowerLevelsLack_Other(CatalogShape.Any, CatalogShape.Any))
            .IsMatch(warning);

    [Fact]
    public void Several_bones_a_lower_level_lacks_are_named_in_one_line_in_the_parts_own_bone_order()
    {
        var env = MakeEnv(tierBones: new[] { Root });
        var p = NewProject();
        WriteCyclingDonor();

        var r = ReleasedBuild.Build(p, env, _out, zip: false);

        string bones = Catalog.List(new[]
        {
            CoreStrings.BuildSkinnedBoneNamed(Joint(Hip)), CoreStrings.BuildSkinnedBoneNamed(Joint(Tail)),
        });
        Assert.Single(r.Warnings, CatalogShape.Of(CoreStrings.BuildSkinnedLowerLevelsLack_Other(CatalogShape.Any,
            bones)).IsMatch);
        Assert.Single(r.Warnings, IsLowerLevelsNote);
    }

    [Fact]
    public void A_part_whose_lower_level_lacks_a_bone_and_places_another_differently_gets_one_line()
    {
        var moved = new Dictionary<uint, Matrix4x4> { [Hip] = Matrix4x4.CreateTranslation(0, 0.5f, 0) };
        var env = MakeEnv(tierBones: new[] { Root, Hip }, tierBinds: moved);
        var p = NewProject();
        WriteCyclingDonor();

        var r = ReleasedBuild.Build(p, env, _out, zip: false);

        // the line names the bone the level lacks; the vertices moved to match are the build log's
        Assert.Single(r.Warnings, IsLowerLevelsNote);
        Assert.Single(r.Warnings, CatalogShape.Of(CoreStrings.BuildSkinnedLowerLevelsLack_One(CatalogShape.Any,
            CoreStrings.BuildSkinnedBoneNamed(Joint(Tail)))).IsMatch);
        Assert.Contains(r.Diagnostics, d => d.Contains("donor vertices restated", StringComparison.Ordinal));
    }

    [Fact]
    public void A_level_stating_a_weighted_bone_differently_gets_the_new_mesh_moved_to_match_and_says_so()
    {
        var moved = new Dictionary<uint, Matrix4x4> { [Hip] = Matrix4x4.CreateTranslation(0, 0.5f, 0) };
        var env = MakeEnv(tierBinds: moved);
        var p = NewProject();
        WriteCyclingDonor();

        var r = ReleasedBuild.Build(p, env, _out, zip: false);

        // the two Hip vertices moved, none of them blended with another bone
        Assert.Single(r.Warnings, CatalogShape.Of(CoreStrings.BuildSkinnedLowerLevelsAdjusted(CatalogShape.Any))
            .IsMatch);
        Assert.Contains(r.Diagnostics, d => d.Contains(
            "2 donor vertices restated (0 on bones that moved by different amounts)", StringComparison.Ordinal));
        // the lower level's pass draws from its own stream 0; the full-detail pass keeps the donor's
        string ini = BuiltIni.Read(r.OutDir);
        ModBuilderTests.AssertEveryReferencedFileShips(ini, r.OutDir);
        Assert.Contains("[Resource_SkinVB0_bodyx_body_t1]\ntype = Buffer\nstride = 40\n"
            + "filename = skin_vb0_bodyx_body_t1.buf\n", ini);
        var lod0 = Hashes("k0.bundle", Part);
        var lod1 = Hashes("k1.bundle", Tier);
        Assert.Contains($"[TextureOverride_SkinPass_bodyx_body]\nhash = {lod0.Vb0Content:x8}\nmatch_priority = 0\n"
            + PassBody(MigotoEmitter.RetexTag($"{lod0.Vb2:x8}"), "PoolSkin_bodyx_body", "$zz_copy_bodyx_body",
                "Resource_SkinVB0_bodyx_body", "Resource_SkinData_bodyx_body", 6), ini);
        Assert.Contains($"[TextureOverride_SkinPass_bodyx_body_1]\nhash = {lod1.Vb0Content:x8}\nmatch_priority = 0\n"
            + PassBody(MigotoEmitter.RetexTag($"{lod1.Vb2:x8}"), "PoolSkin_bodyx_body_1", "$zz_copy_bodyx_body",
                "Resource_SkinVB0_bodyx_body_t1", "Resource_SkinData_bodyx_body_1", 6), ini);
        // a Hip vertex sits half a unit lower in the level's own copy; the others are the donor's bytes
        var donor = File.ReadAllBytes(Path.Combine(r.OutDir, "skin_vb0_bodyx_body.buf"));
        var own = File.ReadAllBytes(Path.Combine(r.OutDir, "skin_vb0_bodyx_body_t1.buf"));
        for (int v = 0; v < 6; v++)
            if (v % 3 == 1)
                Assert.Equal(BitConverter.ToSingle(donor, v * 40 + 4) - 0.5f, BitConverter.ToSingle(own, v * 40 + 4), 4);
            else Assert.Equal(donor.AsSpan(v * 40, 40).ToArray(), own.AsSpan(v * 40, 40).ToArray());
    }

    [Fact]
    public void The_build_log_counts_the_moved_vertices_whose_bones_moved_by_different_amounts()
    {
        var moved = new Dictionary<uint, Matrix4x4> { [Hip] = Matrix4x4.CreateTranslation(0, 0.5f, 0) };
        var env = MakeEnv(tierBinds: moved);
        var p = NewProject();
        // vertices 0 and 1 blend Hip with Root, 2 and 3 ride Hip alone, 4 and 5 Root alone
        WriteDonorGlb(new[] { Root, Hip, Tail }, v => v switch
        {
            < 2 => new[] { (Root, 0.5f), (Hip, 0.5f) },
            < 4 => new[] { (Hip, 1f) },
            _ => new[] { (Root, 1f) },
        });

        var r = ReleasedBuild.Build(p, env, _out, zip: false);

        Assert.Single(r.Warnings, IsLowerLevelsNote);
        Assert.Contains(r.Diagnostics, d => d.Contains(
            "4 donor vertices restated (2 on bones that moved by different amounts)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_level_stating_a_bone_the_donor_does_not_weight_differently_still_builds()
    {
        var moved = new Dictionary<uint, Matrix4x4> { [Tail] = Matrix4x4.CreateTranslation(0, 0.5f, 0) };
        var env = MakeEnv(tierBinds: moved);
        var p = NewProject();
        WriteDonorGlb(new[] { Root, Hip, Tail }, v => new[] { (v % 2 == 0 ? Root : Hip, 1f) });

        var r = ReleasedBuild.Build(p, env, _out, zip: false);

        Assert.True(File.Exists(Path.Combine(r.OutDir, "skin_data_bodyx_body_1.buf")));
        // nothing moved, so nothing is said and the level shares the donor's stream 0
        Assert.DoesNotContain(r.Warnings, IsLowerLevelsNote);
        Assert.False(File.Exists(Path.Combine(r.OutDir, "skin_vb0_bodyx_body_t1.buf")));
    }

    // ---- the rules, one level at a time ---------------------------------------------------------------

    private static SkinnedCompile.TierFacts Facts(string mesh, params uint[] bones) =>
        new(mesh, bones, bones.Select(_ => Matrix4x4.Identity).ToArray(), SyntheticPool.SkinnedLayout());

    /// <summary>One donor vertex's (full-detail table index, weight) pairs, four wide, at the origin.</summary>
    private static SkinnedCompile.DonorSkin OneVertex(params (int Index, float Weight)[] pairs) =>
        OneVertexAt(Vector3.Zero, pairs);

    /// <summary>One donor vertex at <paramref name="at"/>.</summary>
    private static SkinnedCompile.DonorSkin OneVertexAt(Vector3 at, params (int Index, float Weight)[] pairs)
    {
        var idx = new float[4];
        var w = new float[4];
        for (int k = 0; k < pairs.Length; k++) { idx[k] = pairs[k].Index; w[k] = pairs[k].Weight; }
        return new SkinnedCompile.DonorSkin(1, 4, idx, w, new[] { at.X, at.Y, at.Z });
    }

    /// <summary>For a level whose table has every weighted bone: its own mesh is never read.</summary>
    private static SkinnedCompile.OwnSkin NoOwn() =>
        throw new InvalidOperationException("the level's own skin is not read here");

    /// <summary>A level's own mesh with nothing near a donor vertex at the origin: one vertex a hundred
    /// units off, on the level's first bone.</summary>
    private static SkinnedCompile.OwnSkin FarOwn() => Own((new Vector3(100, 0, 0), new[] { (0, 1f) }));

    /// <summary>A level's own mesh: each vertex's position and its (table slot, weight) pairs, four wide.</summary>
    private static SkinnedCompile.OwnSkin Own(params (Vector3 At, (int Slot, float Weight)[] On)[] vertices)
    {
        var idx = new float[vertices.Length * 4];
        var w = new float[vertices.Length * 4];
        var pos = new float[vertices.Length * 3];
        for (int v = 0; v < vertices.Length; v++)
        {
            pos[v * 3] = vertices[v].At.X; pos[v * 3 + 1] = vertices[v].At.Y; pos[v * 3 + 2] = vertices[v].At.Z;
            for (int k = 0; k < vertices[v].On.Length; k++)
            {
                idx[v * 4 + k] = vertices[v].On[k].Slot;
                w[v * 4 + k] = vertices[v].On[k].Weight;
            }
        }
        return new SkinnedCompile.OwnSkin(vertices.Length, 4, idx, w, pos);
    }

    [Fact]
    public void Weights_landing_on_one_bone_at_a_level_are_summed()
    {
        var lod0 = Facts(Part, Root, Hip, Tail);
        var tier = Facts(Tier, Root, Hip);

        var skin = SkinnedCompile.Retarget(OneVertex((1, 0.5f), (2, 0.5f)), lod0, tier, FarOwn,
            SkinnedCompile.BoneAncestry.From(Skeleton));

        Assert.Equal(new[] { (1u, 1f) }, Influences(skin.Stream, 0));
        Assert.Equal(new[] { new SkinnedCompile.Fold(Tail, Hip, 1) }, skin.Folds);
        Assert.Equal(0, skin.Reduced);
    }

    [Fact]
    public void A_weighted_bone_with_no_ancestor_at_a_level_gives_its_weight_to_the_bones_of_the_levels_own_nearest_vertex()
    {
        var lod0 = Facts(Part, Root, Hip);
        var tier = Facts(Tier, Tail, Stray);
        // the level's own mesh: a vertex on Tail at the origin, and one split between Stray and Tail far along x
        var own = Own((Vector3.Zero, new[] { (0, 1f) }), (new Vector3(10, 0, 0), new[] { (1, 0.75f), (0, 0.25f) }));

        var skin = SkinnedCompile.Retarget(OneVertexAt(new Vector3(9, 0, 0), (1, 1f)), lod0, tier, () => own,
            SkinnedCompile.BoneAncestry.From(Skeleton));

        Assert.Equal(new[] { (1u, 0.75f), (0u, 0.25f) }, Influences(skin.Stream, 0));
        Assert.Equal(new[] { new SkinnedCompile.Borrow(Hip, 1) }, skin.Borrows);
        Assert.Empty(skin.Folds);
    }

    [Fact]
    public void The_weight_taken_from_the_levels_own_mesh_adds_to_what_the_vertex_keeps_on_its_own_bones()
    {
        var lod0 = Facts(Part, Root, Hip, Tail);
        var tier = Facts(Tier, Tail, Stray);
        var own = Own((Vector3.Zero, new[] { (0, 1f) }), (new Vector3(10, 0, 0), new[] { (1, 0.75f), (0, 0.25f) }));

        // half on Tail, which the level has, and half on Hip, which it lacks along with Root
        var skin = SkinnedCompile.Retarget(OneVertexAt(new Vector3(9, 0, 0), (2, 0.5f), (1, 0.5f)), lod0, tier,
            () => own, SkinnedCompile.BoneAncestry.From(Skeleton));

        Assert.Equal(new[] { (0u, 0.625f), (1u, 0.375f) }, Influences(skin.Stream, 0));
        Assert.Equal(new[] { new SkinnedCompile.Borrow(Hip, 1) }, skin.Borrows);
    }

    [Fact]
    public void A_bone_with_an_ancestor_at_a_level_moves_to_it_where_the_levels_own_mesh_has_nothing_near()
    {
        var lod0 = Facts(Part, Root, Hip, Tail);
        var tier = Facts(Tier, Tail, Root);
        // the level's own nearest vertex is just past the two centimetres
        var own = Own((new Vector3(0.021f, 0, 0), new[] { (0, 1f) }));

        var skin = SkinnedCompile.Retarget(OneVertex((1, 1f)), lod0, tier, () => own,
            SkinnedCompile.BoneAncestry.From(Skeleton));

        Assert.Equal(new[] { (1u, 1f) }, Influences(skin.Stream, 0));
        Assert.Equal(new[] { new SkinnedCompile.Fold(Hip, Root, 1) }, skin.Folds);
        Assert.Empty(skin.Borrows);
    }

    [Fact]
    public void A_bone_with_an_ancestor_at_a_level_takes_the_levels_own_weights_where_its_mesh_has_a_vertex_near()
    {
        var lod0 = Facts(Part, Root, Hip, Tail);
        var tier = Facts(Tier, Tail, Root);
        // the level's own nearest vertex is inside the two centimetres, and on Tail
        var own = Own((new Vector3(0.019f, 0, 0), new[] { (0, 1f) }));

        var skin = SkinnedCompile.Retarget(OneVertex((1, 1f)), lod0, tier, () => own,
            SkinnedCompile.BoneAncestry.From(Skeleton));

        Assert.Equal(new[] { (0u, 1f) }, Influences(skin.Stream, 0));
        Assert.Equal(new[] { new SkinnedCompile.Borrow(Hip, 1) }, skin.Borrows);
        Assert.Empty(skin.Folds);
    }

    [Fact]
    public void One_bone_a_level_lacks_is_counted_apart_for_the_vertices_that_move_up_and_those_that_take_own_weights()
    {
        var lod0 = Facts(Part, Root, Hip, Tail);
        var tier = Facts(Tier, Tail, Root);
        var own = Own((Vector3.Zero, new[] { (0, 1f) }));
        // two vertices on Hip: one at the level's own vertex, one a unit away from it
        var donor = new SkinnedCompile.DonorSkin(2, 4, new float[] { 1, 0, 0, 0, 1, 0, 0, 0 },
            new float[] { 1, 0, 0, 0, 1, 0, 0, 0 }, new float[] { 0, 0, 0, 1, 0, 0 });

        var skin = SkinnedCompile.Retarget(donor, lod0, tier, () => own, SkinnedCompile.BoneAncestry.From(Skeleton));

        Assert.Equal(new[] { (0u, 1f) }, Influences(skin.Stream, 0));
        Assert.Equal(new[] { (1u, 1f) }, Influences(skin.Stream, 1));
        Assert.Equal(new[] { new SkinnedCompile.Borrow(Hip, 1) }, skin.Borrows);
        Assert.Equal(new[] { new SkinnedCompile.Fold(Hip, Root, 1) }, skin.Folds);
    }

    [Fact]
    public void Of_own_vertices_equally_near_the_first_gives_its_bones()
    {
        var lod0 = Facts(Part, Root, Hip);
        var tier = Facts(Tier, Tail, Stray);
        var own = Own((new Vector3(-1, 0, 0), new[] { (1, 1f) }), (new Vector3(1, 0, 0), new[] { (0, 1f) }));

        var skin = SkinnedCompile.Retarget(OneVertex((1, 1f)), lod0, tier, () => own,
            SkinnedCompile.BoneAncestry.From(Skeleton));

        Assert.Equal(new[] { (1u, 1f) }, Influences(skin.Stream, 0));
    }

    [Fact]
    public void Without_a_skeleton_a_bone_the_level_lacks_takes_the_levels_own_nearest_weights()
    {
        var lod0 = Facts(Part, Root, Hip);
        var tier = Facts(Tier, Root);
        var own = Own((Vector3.Zero, new[] { (0, 1f) }));

        var skin = SkinnedCompile.Retarget(OneVertex((1, 1f)), lod0, tier, () => own, null);

        Assert.Equal(new[] { (0u, 1f) }, Influences(skin.Stream, 0));
        Assert.Equal(new[] { new SkinnedCompile.Borrow(Hip, 1) }, skin.Borrows);
    }

    [Fact]
    public void A_levels_own_vertices_are_placed_as_the_full_detail_mesh_states_them()
    {
        var lod0 = Facts(Part, Root, Hip);
        // the level binds Hip half a unit up, so a vertex on Hip is stated half a unit lower there
        var tier = new SkinnedCompile.TierFacts(Tier, new[] { Root, Hip },
            new[] { Matrix4x4.Identity, Matrix4x4.CreateTranslation(0, 0.5f, 0) }, SyntheticPool.SkinnedLayout());

        var own = SkinnedCompile.OwnSkinOf(new float[] { 1, 1, 1, 1, 1, 1, 1, 1, 1 }, 4,
            new float[] { 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0 },
            new float[] { 1, 0, 0, 0, 0.5f, 0.5f, 0, 0, 1, 0, 0, 0 }, lod0, tier);

        // wholly on Hip, half on Hip and half on Root, wholly on Root
        Assert.Equal(new float[] { 1, 1.5f, 1, 1, 1.25f, 1, 1, 1, 1 }, own.Positions);
    }

    [Fact]
    public void A_donor_bone_counted_off_the_table_counts_each_vertex_once()
    {
        var mesh = new UnityMesh
        {
            Name = "d", VertexCount = 2,
            Channels = new Dictionary<string, float[]> { ["Vertex"] = new float[6] },
            Dims = new Dictionary<string, int> { ["Vertex"] = 3 },
            Submeshes = new List<int[]>(),
        };
        var payload = new MeshApply.Payload
        {
            Mesh = mesh,
            // vertex 0 rides Stray twice, vertex 1 not at all; a weightless Stray slot moves nothing
            JointIndices = new[] { 1, 1, 0, 0, 0, 1, 0, 0 },
            JointWeights = new[] { 0.5f, 0.5f, 0f, 0f, 1f, 0f, 0f, 0f },
            SkinJointHashes = new[] { Root, Stray },
        };

        var off = SkinnedCompile.OffTable(payload, new[] { Root, Hip }, h => h == Stray ? "Stray" : "?");

        Assert.Equal(new[] { new SkinnedCompile.OffTableBone(Stray, "Stray", 1) }, off);
    }

    [Fact]
    public void Donor_joints_naming_no_bone_are_each_listed_under_their_own_name_while_joints_sharing_a_bone_merge()
    {
        var mesh = new UnityMesh
        {
            Name = "d", VertexCount = 5,
            Channels = new Dictionary<string, float[]> { ["Vertex"] = new float[15] },
            Dims = new Dictionary<string, int> { ["Vertex"] = 3 },
            Submeshes = new List<int[]>(),
        };
        var payload = new MeshApply.Payload
        {
            Mesh = mesh,
            // vertex 0 on the first unnamed joint, 1 and 2 on the second, 3 and 4 on one spelling of Stray each
            JointIndices = new[] { 1, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0, 4, 0, 0, 0 },
            JointWeights = new[] { 1f, 0, 0, 0, 1f, 0, 0, 0, 1f, 0, 0, 0, 1f, 0, 0, 0, 1f, 0, 0, 0 },
            SkinJointHashes = new[] { Root, 0u, 0u, Stray, Stray },
            SkinJointNames = new[] { "Root", "ribbon_a", "ribbon_b", "Stray", "Stray.001" },
        };

        var off = SkinnedCompile.OffTable(payload, new[] { Root }, h => h == Stray ? "Stray" : "?");

        Assert.Equal(new[]
        {
            new SkinnedCompile.OffTableBone(0, "ribbon_a", 1),
            new SkinnedCompile.OffTableBone(0, "ribbon_b", 2),
            new SkinnedCompile.OffTableBone(Stray, "Stray", 2),
        }, off);
    }

    // ---- the donor restated for a level that binds bones apart from the full-detail mesh --------------

    /// <summary>A mesh's facts with the binds given per bone.</summary>
    private static SkinnedCompile.TierFacts Facts(string mesh, uint[] bones, Matrix4x4[] binds) =>
        new(mesh, bones, binds, SyntheticPool.SkinnedLayout());

    /// <summary>The full-detail binds the restatement tests start from: each bone somewhere else, turned
    /// and scaled a little, as a rig's binds are.</summary>
    private static readonly Matrix4x4[] FullBinds =
    {
        Matrix4x4.CreateTranslation(0.1f, -0.9f, 0.05f),
        Matrix4x4.CreateRotationZ(0.4f) * Matrix4x4.CreateTranslation(-0.2f, -1.1f, 0f),
        Matrix4x4.CreateScale(1.2f) * Matrix4x4.CreateRotationX(-0.7f) * Matrix4x4.CreateTranslation(0f, -1.4f, 0.3f),
    };

    /// <summary>Stream 0 in the fixture layout: float3 positions, float3 normals, float4 tangents.</summary>
    private static byte[] Stream0(Vector3[] pos, Vector3[] nrm, Vector4[] tan)
    {
        var only = SyntheticPool.SkinnedLayout().Select(c => c.Stream == 0 ? c : c with { Dimension = 0 }).ToList();
        return UnityMesh.Encode(only, pos.Length, new Dictionary<string, float[]>
        {
            ["Vertex"] = pos.SelectMany(p => new[] { p.X, p.Y, p.Z }).ToArray(),
            ["Normal"] = nrm.SelectMany(n => new[] { n.X, n.Y, n.Z }).ToArray(),
            ["Tangent"] = tan.SelectMany(t => new[] { t.X, t.Y, t.Z, t.W }).ToArray(),
        });
    }

    private static Vector3 Vec3(byte[] s, int at) =>
        new(BitConverter.ToSingle(s, at), BitConverter.ToSingle(s, at + 4), BitConverter.ToSingle(s, at + 8));

    /// <summary>Where linear blend skinning puts <paramref name="p"/>: per influence, through that bone's
    /// bind then its pose, weighted.</summary>
    private static Vector3 Skinned(Vector3 p, IEnumerable<(Matrix4x4 Bind, Matrix4x4 Pose, float Weight)> bones) =>
        bones.Aggregate(Vector3.Zero, (sum, b) => sum + Vector3.Transform(p, b.Bind * b.Pose) * b.Weight);

    /// <summary>An arbitrary pose per bone: a turn about a random axis, a move, and a scale near 1.</summary>
    private static Matrix4x4[] RandomPose(Random rng, int bones) => Enumerable.Range(0, bones).Select(_ =>
    {
        var axis = Vector3.Normalize(new Vector3(rng.NextSingle() - 0.5f, rng.NextSingle() - 0.5f,
            rng.NextSingle() - 0.5f));
        return Matrix4x4.CreateScale(0.8f + 0.4f * rng.NextSingle())
            * Matrix4x4.CreateFromAxisAngle(axis, 6.28f * rng.NextSingle())
            * Matrix4x4.CreateTranslation(rng.NextSingle(), rng.NextSingle(), rng.NextSingle());
    }).ToArray();

    /// <summary>Six donor vertices on the full-detail table (Root, Hip, Tail): alone on each bone, then
    /// blended two and three ways.</summary>
    private static SkinnedCompile.DonorSkin SixVertices()
    {
        var pairs = new (int, float)[][]
        {
            new[] { (0, 1f) }, new[] { (1, 1f) }, new[] { (2, 1f) },
            new[] { (0, 0.5f), (1, 0.5f) }, new[] { (1, 0.25f), (2, 0.75f) },
            new[] { (0, 0.2f), (1, 0.3f), (2, 0.5f) },
        };
        var idx = new float[24];
        var w = new float[24];
        for (int v = 0; v < 6; v++)
            for (int k = 0; k < pairs[v].Length; k++) { idx[v * 4 + k] = pairs[v][k].Item1; w[v * 4 + k] = pairs[v][k].Item2; }
        return new SkinnedCompile.DonorSkin(6, 4, idx, w, new float[18]);
    }

    private static readonly Vector3[] SixPositions =
    {
        new(0.3f, 1.2f, -0.1f), new(-0.4f, 0.9f, 0.2f), new(0.05f, 1.6f, 0.35f),
        new(0.5f, 1.0f, 0.0f), new(-0.2f, 1.45f, -0.3f), new(0.1f, 1.3f, 0.15f),
    };

    private static readonly Vector3[] SixNormals = SixPositions.Select(p => Vector3.Normalize(p)).ToArray();
    private static readonly Vector4[] SixTangents = Enumerable.Repeat(new Vector4(1, 0, 0, -1), 6).ToArray();

    [Fact]
    public void A_level_offsetting_every_bone_by_one_transform_skins_the_restated_mesh_where_the_full_detail_mesh_skins_the_original()
    {
        // every bone carried by one transform, scaled to a hundredth and turned a quarter
        var offset = Matrix4x4.CreateScale(0.01f) * Matrix4x4.CreateRotationY(MathF.PI / 2)
            * Matrix4x4.CreateTranslation(0.3f, -0.2f, 0.5f);
        var lod0 = Facts(Part, new[] { Root, Hip, Tail }, FullBinds);
        // the level orders its table differently
        var tier = Facts(Tier, new[] { Tail, Root, Hip },
            new[] { offset * FullBinds[2], offset * FullBinds[0], offset * FullBinds[1] });
        var donor = SixVertices();
        var skin = SkinnedCompile.Retarget(donor, lod0, tier, NoOwn, SkinnedCompile.BoneAncestry.From(Skeleton));
        var stream = Stream0(SixPositions, SixNormals, SixTangents);

        var restated = SkinnedCompile.Restate(stream, 6, SyntheticPool.SkinnedLayout(), lod0, tier, skin, Part,
            h => h.ToString("x8"));

        Assert.NotNull(restated);
        Assert.Equal(6, restated!.Moved);
        Assert.Equal(0, restated.Blended);
        var rng = new Random(7);
        for (int trial = 0; trial < 5; trial++)
        {
            var pose = RandomPose(rng, 3);   // by full-detail table index
            var poseOf = new Dictionary<uint, Matrix4x4> { [Root] = pose[0], [Hip] = pose[1], [Tail] = pose[2] };
            for (int v = 0; v < 6; v++)
            {
                var original = Skinned(SixPositions[v], Enumerable.Range(0, 4)
                    .Where(k => donor.Weights[v * 4 + k] > 0)
                    .Select(k => (FullBinds[(int)donor.Indices[v * 4 + k]], pose[(int)donor.Indices[v * 4 + k]],
                        donor.Weights[v * 4 + k])));
                var atLevel = Skinned(Vec3(restated.Stream0, v * 40), Enumerable.Range(0, 4)
                    .Where(k => skin.Weights[v * 4 + k] > 0)
                    .Select(k => (tier.BindPoses[(int)skin.Indices[v * 4 + k]],
                        poseOf[tier.Bones[(int)skin.Indices[v * 4 + k]]], skin.Weights[v * 4 + k])));
                Assert.True(Vector3.Distance(original, atLevel) < 1e-3f,
                    $"vertex {v}, pose {trial}: {atLevel} is not {original}");
            }
        }
    }

    [Fact]
    public void A_level_moving_one_bone_restates_its_vertices_exactly_and_leaves_the_rest_untouched()
    {
        var shift = Matrix4x4.CreateRotationX(0.3f) * Matrix4x4.CreateTranslation(0f, 0.12f, -0.04f);
        var lod0 = Facts(Part, new[] { Root, Hip, Tail }, FullBinds);
        var tier = Facts(Tier, new[] { Root, Hip, Tail }, new[] { FullBinds[0], shift * FullBinds[1], FullBinds[2] });
        var donor = SixVertices();
        var skin = SkinnedCompile.Retarget(donor, lod0, tier, NoOwn, SkinnedCompile.BoneAncestry.From(Skeleton));
        var stream = Stream0(SixPositions, SixNormals, SixTangents);

        var restated = SkinnedCompile.Restate(stream, 6, SyntheticPool.SkinnedLayout(), lod0, tier, skin, Part,
            h => h.ToString("x8"))!;

        // vertices 1, 3, 4 and 5 ride Hip; 3, 4 and 5 blend it with a bone that did not move
        Assert.Equal(4, restated.Moved);
        Assert.Equal(3, restated.Blended);
        foreach (int v in new[] { 0, 2 })
            Assert.Equal(stream.AsSpan(v * 40, 40).ToArray(), restated.Stream0.AsSpan(v * 40, 40).ToArray());

        Vector3 AtLevel(int v, Matrix4x4[] pose) => Skinned(Vec3(restated.Stream0, v * 40), Enumerable.Range(0, 4)
            .Where(k => skin.Weights[v * 4 + k] > 0)
            .Select(k => (tier.BindPoses[(int)skin.Indices[v * 4 + k]], pose[(int)skin.Indices[v * 4 + k]],
                skin.Weights[v * 4 + k])));
        Vector3 Original(int v, Matrix4x4[] pose) => Skinned(SixPositions[v], Enumerable.Range(0, 4)
            .Where(k => donor.Weights[v * 4 + k] > 0)
            .Select(k => (FullBinds[(int)donor.Indices[v * 4 + k]], pose[(int)donor.Indices[v * 4 + k]],
                donor.Weights[v * 4 + k])));

        // the vertex on the moved bone alone is exact in any pose
        var rng = new Random(11);
        for (int trial = 0; trial < 5; trial++)
        {
            var pose = RandomPose(rng, 3);
            Assert.True(Vector3.Distance(Original(1, pose), AtLevel(1, pose)) < 1e-4f, $"pose {trial}");
        }
        // the blended ones are exact in the bind pose, where each bone sits at the inverse of its full-detail bind
        var bindPose = FullBinds.Select(b => Matrix4x4.Invert(b, out var inv) ? inv : throw new InvalidOperationException())
            .ToArray();
        foreach (int v in new[] { 3, 4, 5 })
            Assert.True(Vector3.Distance(SixPositions[v], AtLevel(v, bindPose)) < 1e-4f, $"vertex {v}");
    }

    [Fact]
    public void Restated_normals_stay_unit_length_and_turn_with_the_level()
    {
        var turn = Matrix4x4.CreateRotationY(MathF.PI / 2);
        var offset = Matrix4x4.CreateScale(0.01f) * turn;
        var lod0 = Facts(Part, new[] { Root, Hip, Tail }, FullBinds);
        var tier = Facts(Tier, new[] { Root, Hip, Tail }, FullBinds.Select(b => offset * b).ToArray());
        var donor = SixVertices();
        var skin = SkinnedCompile.Retarget(donor, lod0, tier, NoOwn, SkinnedCompile.BoneAncestry.From(Skeleton));

        var restated = SkinnedCompile.Restate(Stream0(SixPositions, SixNormals, SixTangents), 6,
            SyntheticPool.SkinnedLayout(), lod0, tier, skin, Part, h => h.ToString("x8"))!;

        Matrix4x4.Invert(turn, out var back);
        for (int v = 0; v < 6; v++)
        {
            var n = Vec3(restated.Stream0, v * 40 + 12);
            Assert.Equal(1f, n.Length(), 4);
            Assert.True(Vector3.Distance(Vector3.TransformNormal(SixNormals[v], back), n) < 1e-4f, $"normal {v}: {n}");
            var t = Vec3(restated.Stream0, v * 40 + 24);
            Assert.True(Vector3.Distance(Vector3.TransformNormal(Vector3.UnitX, back), t) < 1e-4f, $"tangent {v}: {t}");
            // the tangent's sign is kept
            Assert.Equal(-1f, BitConverter.ToSingle(restated.Stream0, v * 40 + 36));
        }
    }

    [Fact]
    public void A_level_whose_bones_leave_nothing_to_restate_is_not_restated()
    {
        var lod0 = Facts(Part, new[] { Root, Hip, Tail }, FullBinds);
        var skin = SkinnedCompile.Retarget(SixVertices(), lod0, lod0 with { Mesh = Tier }, NoOwn,
            SkinnedCompile.BoneAncestry.From(Skeleton));

        Assert.Null(SkinnedCompile.Restate(Stream0(SixPositions, SixNormals, SixTangents), 6,
            SyntheticPool.SkinnedLayout(), lod0, lod0 with { Mesh = Tier }, skin, Part, h => h.ToString("x8")));
    }

    [Fact]
    public void A_vertex_whose_bones_moved_so_that_no_position_matches_is_refused_naming_the_level_and_its_bones()
    {
        // Hip mirrored at the level: a vertex half on Root and half on Hip collapses to a plane
        var lod0 = Facts(Part, new[] { Root, Hip }, new[] { Matrix4x4.Identity, Matrix4x4.Identity });
        var tier = Facts(Tier, new[] { Root, Hip }, new[] { Matrix4x4.Identity, Matrix4x4.CreateScale(-1, 1, 1) });
        var donor = OneVertex((0, 0.5f), (1, 0.5f));
        var skin = SkinnedCompile.Retarget(donor, lod0, tier, NoOwn, null);
        string Name(uint h) => h == Root ? "Root" : "Hip";

        var ex = Assert.Throws<AuthoredRefusalException>(() => SkinnedCompile.Restate(
            Stream0(new[] { Vector3.One }, new[] { Vector3.UnitY }, new[] { new Vector4(1, 0, 0, 1) }), 1,
            SyntheticPool.SkinnedLayout(), lod0, tier, skin, Part, Name));

        Assert.Equal(CoreStrings.BuildSkinnedRestateUnsolvable(Part, Tier, Catalog.List(new[]
        {
            CoreStrings.BuildSkinnedBoneNamed("Root"), CoreStrings.BuildSkinnedBoneNamed("Hip"),
        })), ex.Message);
    }

    // ---- the emitted text -----------------------------------------------------------------------------

    private static string GoldenDir([System.Runtime.CompilerServices.CallerFilePath] string self = "") =>
        Path.Combine(Path.GetDirectoryName(self)!, "golden");

    /// <summary>One skinned replacement of two detail levels behind the mod's key and a key of its own,
    /// its full-detail draw routed per submesh, one submesh drawing an authored picture, and any
    /// <paramref name="scoped"/> retextures on its draws.</summary>
    private string RunEmitterBuild(ScopedRetexEntry[]? scoped = null)
    {
        string donor = Path.Combine(_root, "donor");
        SyntheticPool.WriteDonor(donor, verts: 8, unionBones: 2, submeshes: 2);
        string tierSkin = Path.Combine(_root, "tier_skin.buf");
        File.WriteAllBytes(tierSkin, File.ReadAllBytes(Path.Combine(donor, "stream2.buf")));
        string albedo = Path.Combine(_root, "sub1.dds");
        FlatDds.Write(albedo, (10, 220, 90, 255));
        string outDir = Path.Combine(_root, "out");
        new MigotoEmitter().Build(new PoolBuildRequest
        {
            OutDir = outDir,
            Pipelines = Array.Empty<ReplacePipeline>(),
            ToggleKey = "F6",
            ScopedRetextures = scoped,
            Skinned = new[]
            {
                new SkinnedReplace
                {
                    Suffix = "body",
                    DonorDir = donor,
                    Tiers = new[]
                    {
                        new SkinnedTier("body_lod0", "aaaa1111", "5a5a0001", "5b5b0001", 40,
                            Path.Combine(donor, "stream2.buf"), 32),
                        new SkinnedTier("body_lod1", "aaaa2222", "5a5a0002", "5b5b0002", 40, tierSkin, 32),
                    },
                    TierLayouts = new Dictionary<string, RigidTierLayout>
                    {
                        ["aaaa2222"] = new("body_lod1", SyntheticPool.SkinnedLayout()),
                    },
                    ShapesByHash = new Dictionary<string, DrawShapeSet>
                    {
                        ["aaaa1111"] = new(new[] { new DrawShape(0, 12), new DrawShape(12, 12) }, 24),
                    },
                    SubTextures = new Dictionary<int, SubmeshMaps>
                    {
                        [1] = new(MapSlot.From(albedo), MapSlot.Inherit, MapSlot.Inherit),
                    },
                    StockMaps = new[] { new StockMapTag("f1f1a1a1", StockMapKind.Albedo) },
                    ToggleKey = new KeyRef("F7", 0),
                },
            },
        });
        return outDir;
    }

    [Fact]
    public void A_skinned_replacement_emits_the_pinned_text_contract()
    {
        string outDir = RunEmitterBuild();
        string emitted = BuiltIni.Read(outDir);
        ModBuilderTests.AssertNoDuplicateSections(emitted);
        ModBuilderTests.AssertEveryReferencedFileShips(emitted, outDir);
        Assert.True(emitted.Replace(GuardedSkinning.Folder, "").Replace("\U0001000A", "").All(c => c < 128),
            "the emitted ini holds more than the guard's own non-ASCII text");
        // nothing the pooled route prepares is written by a build with no pipeline
        Assert.DoesNotContain(Directory.GetFiles(outDir).Select(Path.GetFileName),
            f => (f!.EndsWith(".hlsl") && f != GpuSkinningNotice.ShaderFile) || f!.Contains("_cpinv") || f!.StartsWith("combined_"));

        bool regold = Environment.GetEnvironmentVariable("REMOLD_REGOLD") == "1";
        string goldenPath = Path.Combine(GoldenDir(), "mod_skinned.ini");
        if (regold) File.WriteAllText(goldenPath, emitted);
        Assert.True(File.Exists(goldenPath), $"golden asset missing: {goldenPath} (run once with REMOLD_REGOLD=1)");
        Assert.Equal(File.ReadAllText(goldenPath), emitted);
        Assert.False(regold, "REMOLD_REGOLD run regenerated the golden; rerun without it to compare");
    }

    /// <summary>One skinned replacement of one detail level drawn at <paramref name="drawKey"/>, its pass on
    /// stream 0 <c>5a5a0001</c> and stream 2 <c>5b5b0001</c>.</summary>
    private PoolBuildRequest OneLevelRequest(string drawKey = "aaaa1111")
    {
        string donor = Path.Combine(_root, "donor");
        SyntheticPool.WriteDonor(donor, verts: 8, unionBones: 2);
        return new PoolBuildRequest
        {
            OutDir = Path.Combine(_root, "out"),
            Pipelines = Array.Empty<ReplacePipeline>(),
            Skinned = new[]
            {
                new SkinnedReplace
                {
                    Suffix = "body", DonorDir = donor,
                    Tiers = new[]
                    {
                        new SkinnedTier("body_lod0", drawKey, "5a5a0001", "5b5b0001", 40,
                            Path.Combine(donor, "stream2.buf"), 32),
                    },
                },
            },
        };
    }

    /// <summary>Every section of <paramref name="ini"/> keyed on <paramref name="hash"/>, but for the ones that
    /// only watch for GPU skinning being off.</summary>
    private static List<string> SectionsOn(string ini, string hash) =>
        Regex.Split(BuiltIni.WithoutNotice(ini), @"(?m)(?=^\[)").Where(s =>
            s.Contains($"\nhash = {hash}\n", StringComparison.Ordinal)
            && !s.StartsWith("[TextureOverride_DrawTag_", StringComparison.Ordinal)).ToList();

    [Fact]
    public void A_one_level_pass_tags_its_stream_2_and_acts_before_the_games_draw()
    {
        var request = OneLevelRequest();

        new MigotoEmitter().Build(request);

        string ini = BuiltIni.Read(request.OutDir);
        int tag = MigotoEmitter.RetexTag("5b5b0001");
        // nothing else tags the stream, so the replacement mints the tag from its hash
        Assert.Equal(new[] { $"[TextureOverride_SkinTag_5b5b0001]\nhash = 5b5b0001\nfilter_index = {tag}\n"
            + "match_priority = 100\n\n" }, SectionsOn(ini, "5b5b0001"));
        Assert.Equal(new[] { "[TextureOverride_SkinPass_body]\nhash = 5a5a0001\nmatch_priority = 0\n"
            + PassBody(tag, "PoolSkin_body", "$zz_copy_body", "Resource_SkinVB0_body", "Resource_SkinData_body", 8) },
            SectionsOn(ini, "5a5a0001"));
        // the output target's save is declared once, beside the other slot saves
        Assert.Single(Regex.Matches(ini, @"(?m)^\[Resource_SaveSO0\]$"));
        Assert.Contains("[Resource_SaveVB2]\n\n[Resource_SaveSO0]\n\n", ini);
        Assert.DoesNotContain("zz_sk2", ini);
        Assert.False(HasPostCommand(ini));
    }

    [Theory]
    [InlineData("twin")]
    [InlineData("slot")]
    [InlineData("selector")]
    public void A_pass_reads_the_tag_another_change_already_puts_on_its_stream_2(string other)
    {
        const string stream2 = "5b5b0001";
        var request = other == "selector" ? OneLevelRequest($"aaaa1111_v0x_v1x_v2{stream2}") : OneLevelRequest();
        if (other == "twin")
            request = request with
            {
                TwinGuards = new[]
                {
                    new TwinGuard("aaaa1111", MigotoEmitter.TwinVar("aaaa1111"), new[] { 1 },
                        new[] { new TwinProbeTag(stream2, MigotoEmitter.RetexTag(stream2), 1) }),
                },
            };
        if (other == "slot")
            request = request with
            {
                Skinned = new[] { request.Skinned![0] with { StockMaps = new[] { new StockMapTag(stream2, StockMapKind.Albedo) } } },
            };

        new MigotoEmitter().Build(request);

        string ini = BuiltIni.Read(request.OutDir);
        ModBuilderTests.AssertNoDuplicateSections(ini);
        // one section carries the stream's one tag; the pass tests the value that section carries
        string section = Assert.Single(SectionsOn(ini, stream2));
        Assert.StartsWith(other switch
        {
            "twin" => $"[TextureOverride_TwinTag_{stream2}]",
            "slot" => $"[TextureOverride_SlotTag_{stream2}]",
            _ => $"[TextureOverride_SkinTag_{stream2}]",
        }, section);
        int value = int.Parse(Regex.Match(section, @"\nfilter_index = (\d+)\n").Groups[1].Value);
        Assert.Equal(other == "slot" ? MigotoEmitter.FilterAlbedo : MigotoEmitter.RetexTag(stream2), value);
        Assert.Contains($"\nif vb2 == {value} && @so0 != 0\n", Assert.Single(SectionsOn(ini, "5a5a0001")));
        Assert.DoesNotContain("[TextureOverride_DrawTag_", ini);
        // the draw selector tests the same value at the part's draws
        if (other == "selector") Assert.Contains($"\nif vb2 == {value}\n", ini);
    }

    [Fact]
    public void A_skinned_replacement_on_a_hidden_draw_is_refused()
    {
        string donor = Path.Combine(_root, "donor");
        SyntheticPool.WriteDonor(donor, verts: 8, unionBones: 2);
        var request = new PoolBuildRequest
        {
            OutDir = Path.Combine(_root, "out"),
            Pipelines = Array.Empty<ReplacePipeline>(),
            HideHashes = new[] { "aaaa1111" },
            Skinned = new[]
            {
                new SkinnedReplace
                {
                    Suffix = "body", DonorDir = donor,
                    Tiers = new[]
                    {
                        new SkinnedTier("body_lod0", "aaaa1111", "5a5a0001", "5b5b0001", 40,
                            Path.Combine(donor, "stream2.buf"), 32),
                    },
                },
            },
        };

        var ex = Assert.Throws<InvalidOperationException>(() => new MigotoEmitter().Build(request));

        Assert.Equal("'body' replaces draw aaaa1111, which is also hidden. The replacement's own suppression "
            + "already covers it", ex.Message);
    }

    // ---- import ---------------------------------------------------------------------------------------

    [Fact]
    public void Importing_a_skinned_mod_gives_back_a_donor_weighted_to_the_parts_own_bones()
    {
        var env = MakeEnv();
        var p = NewProject();
        WriteCyclingDonor();
        var built = ReleasedBuild.Build(p, env, _out, zip: false);

        var inspection = ModImport.Inspect(built.OutDir, gameFilesRead: true, _temp);
        Assert.Null(inspection.Refusal?.Message);
        using var mod = inspection.Mod!;
        string dest = Path.Combine(_root, "imported");
        var resolver = new LegacyProjectResolver(env);
        ModImport.Materialize(mod, dest, env.BundleContentHash ?? (_ => null), resolver.ResolvePart,
            resolver.RosterSlots, _ => Array.Empty<string>(), includeRepairData: true);

        var imported = AuthoredProjectSerializer.Load(dest);
        var geometry = imported.ProjectAssets.Single(asset => asset.Kind == ProjectAssetKind.Geometry);
        var payload = MeshGltf.ImportPayload(imported.Resolve(geometry.File!), lenient: true);
        Assert.True(payload.HasSkin);
        // every vertex comes back on the bone it was weighted to, at its full weight
        for (int v = 0; v < 6; v++)
        {
            int k = Enumerable.Range(0, 4).Single(i => payload.JointWeights![v * 4 + i] > 0);
            Assert.Equal(1f, payload.JointWeights![v * 4 + k], 5);
            Assert.Equal(new[] { Root, Hip, Tail }[v % 3], payload.SkinJointHashes![payload.JointIndices![v * 4 + k]]);
        }
    }
}
