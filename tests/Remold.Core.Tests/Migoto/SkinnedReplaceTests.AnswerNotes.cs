using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Remold.Core.Tests.Support;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>A part answered by several replacements: each line of the build result about one of them names
/// the edit it is about, since the part's name alone would not say which.</summary>
public partial class SkinnedReplaceTests
{
    [Fact]
    public void A_detail_level_restated_for_two_answers_restates_each_and_says_which()
    {
        var moved = new Dictionary<uint, Matrix4x4> { [Hip] = Matrix4x4.CreateTranslation(0, 0.5f, 0) };
        var env = MakeEnv(tierBinds: moved);

        var r = BuildAnswers(env, new[] { new[] { "A" }, new[] { "B" } });

        string ini = File.ReadAllText(Path.Combine(r.OutDir, "mod.ini"));
        // each answer's lower level draws from its own restated stream 0, at its own pool
        foreach (string sfx in new[] { "s0", "s1" })
        {
            Assert.True(File.Exists(Path.Combine(r.OutDir, $"skin_vb0_bodyx_body_{sfx}_t1.buf")));
            Assert.Contains($"vb0 = Resource_SkinVB0_bodyx_body_{sfx}_t1\nvb2 = Resource_SkinData_bodyx_body_{sfx}_1\n"
                + $"so0 = ref PoolSkin_bodyx_body_{sfx}_1[$zz_copy_bodyx_body_{sfx}]\n", ini);
        }
        // the two donors are moved apart, so their restated levels differ too
        Assert.NotEqual(File.ReadAllBytes(Path.Combine(r.OutDir, "skin_vb0_bodyx_body_s0_t1.buf")),
            File.ReadAllBytes(Path.Combine(r.OutDir, "skin_vb0_bodyx_body_s1_t1.buf")));
        // and the build result says it once for each answer, naming the answer
        var notes = r.Warnings.Where(w => w.Contains(CoreStrings.BuildDetailLevelFurthest, StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, notes.Count);
        foreach (string answer in new[] { "Answer A", "Answer B" })
        {
            string note = Assert.Single(notes, n => n.StartsWith(answer, StringComparison.Ordinal));
            var shape = CatalogShape.Of(CoreStrings.BuildNoteOfEdit(answer, CatalogShape.Any));
            Assert.True(IsRestatedNote(shape.Match(note).Groups[1].Value), note);
        }
    }
}
