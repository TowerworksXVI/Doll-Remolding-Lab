using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Text;
using Remold.Core.Tests.Support;
using Remold.Core.Workbench;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>
/// The build's note on a detail level that binds a weighted bone apart from the full-detail mesh: the donor is
/// restated for that level either way, and the build result says so only where some vertex moves a
/// millimetre or more. Below that, the build log says how far it moved.
/// </summary>
public partial class SkinnedReplaceTests
{
    // ---- the note on a restated level -----------------------------------------------------------------

    [Theory]
    [InlineData(0.0004f, false)]
    [InlineData(0.0009f, false)]
    [InlineData(0.002f, true)]
    [InlineData(0.5f, true)]
    public void A_restated_level_is_noted_in_the_build_result_only_when_a_vertex_moves_a_millimetre(float metres,
        bool noted)
    {
        var moved = new Dictionary<uint, Matrix4x4> { [Hip] = Matrix4x4.CreateTranslation(0, metres, 0) };
        var env = MakeEnv(tierBinds: moved);
        WriteCyclingDonor();

        var r = ReleasedBuild.Build(NewProject(), env, _out, zip: false);

        Assert.Equal(noted, r.Warnings.Any(IsRestatedNote));
        // the level is restated either way, and the build log says how far it moved
        Assert.True(File.Exists(Path.Combine(r.OutDir, "skin_vb0_bodyx_body_t1.buf")));
        Assert.Contains(r.Diagnostics, d => d.Contains("2 donor vertices restated", StringComparison.Ordinal)
            && d.Contains(" mm", StringComparison.Ordinal));
    }

    [Fact]
    public void The_restatement_measures_the_farthest_move_in_metres()
    {
        var lod0 = Facts(Part, new[] { Root, Hip, Tail }, new[] { Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity });
        var tier = Facts(Tier, new[] { Root, Hip, Tail },
            new[] { Matrix4x4.Identity, Matrix4x4.CreateTranslation(0, 0.003f, 0), Matrix4x4.Identity });
        var skin = SkinnedCompile.Retarget(SixVertices(), lod0, tier, SkinnedCompile.BoneAncestry.From(Skeleton), Part,
            h => h.ToString("x8"));

        var restated = SkinnedCompile.Restate(Stream0(SixPositions, SixNormals, SixTangents), 6,
            SyntheticPool.SkinnedLayout(), lod0, tier, skin, Part, h => h.ToString("x8"))!;

        // vertex 1 rides Hip alone, so it moves the whole 3 mm
        Assert.Equal(0.003f, restated.LargestMove, 5);
        Assert.True(restated.Noticeable);
        Assert.Equal(0.001f, SkinnedCompile.NoticeableMove);
        Assert.False((restated with { LargestMove = 0.000999f }).Noticeable);
        Assert.True((restated with { LargestMove = 0.001f }).Noticeable);
    }
}
