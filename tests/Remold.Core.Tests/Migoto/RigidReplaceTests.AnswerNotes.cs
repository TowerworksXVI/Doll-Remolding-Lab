using System.Linq;
using Remold.Core.Migoto;
using Remold.Core.Tests.Support;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>A part answered by several replacements: what is true of the part whichever replacement it
/// takes is said once, without an edit's name.</summary>
public partial class RigidReplaceTests
{
    [Fact]
    public void A_detail_level_with_no_place_for_a_material_is_said_once_for_a_part_with_two_answers()
    {
        var env = MakeEnv(out _, out _, skinWidth: 0, tierBindsAnotherMaterial: true);

        var (r, _) = BuildAnswers(env, BuildMode.GpuSkinning, new[] { new[] { "A" }, new[] { "B" } });

        var warning = Assert.Single(r.Warnings, NoPlace.IsMatch);
        Assert.Matches(CatalogShape.Of(CoreStrings.BuildTierNoPlace(CoreStrings.BuildDetailLevelFurthest,
            CatalogShape.Any, CoreStrings.BuildMaterialNamed("m_frame"))), warning);
        Assert.DoesNotContain(r.Warnings, w => w.StartsWith("Answer ", System.StringComparison.Ordinal));
    }
}
