using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Remold.Core.Migoto;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>A scoped retexture on the skinned part's own draws folds into the replacement's sections. Where the
/// copy's element was marked the replacement skips the game's draw and draws itself, and the fold draws
/// nothing; where it was not, the fold draws the game's draw with what it bound. Nothing runs after a draw,
/// and the pass sections are what they are without the fold.</summary>
public partial class SkinnedReplaceTests
{
    private string RunEmitterBuildWithScope()
    {
        string withScope = RunEmitterBuild();
        string plain = Path.Combine(_root, "plain");
        Directory.Move(withScope, plain);
        string dds = Path.Combine(_root, "scoped.dds");
        FlatDds.Write(dds, (90, 90, 90, 255));
        string outDir = RunEmitterBuild(new[]
        {
            new ScopedRetexEntry("skin", "c0c0c0c0", new[]
            {
                new ScopedRetexImage(dds, new[]
                {
                    new ScopedAnchor("aaaa1111", "body_lod0"), new ScopedAnchor("aaaa2222", "body_lod1"),
                }),
            }),
        });
        return outDir;
    }

    [Fact]
    public void A_scoped_retexture_folded_into_a_skinned_part_draws_only_where_the_part_is_not_replaced()
    {
        string ini = File.ReadAllText(Path.Combine(RunEmitterBuildWithScope(), "mod.ini"));
        ModBuilderTests.AssertNoDuplicateSections(ini);
        PostCheckScan.AssertNone(ini);

        // the routed full-detail draw: the owner clears the flag, its skip raises it, and the scope section
        // that sorts after the draw sections reads it
        string owner = SectionOf(ini, "[TextureOverride_Skin_body]");
        int clear = owner.IndexOf("\n$zz_skip = 0\n", StringComparison.Ordinal);
        int skip = owner.IndexOf("if $PoolSkin_body[$zz_copy_body] == 1\nhandling = skip\n$zz_skip = 1\nendif\n",
            StringComparison.Ordinal);
        Assert.True(clear >= 0 && skip > clear, $"clear {clear}, skip {skip}");
        string scope = SectionOf(ini, "[TextureOverride_Skin_body_Scope]");
        Assert.Contains("\nif $zz_skip == 0 && ($zz_bt", scope);
        Assert.Contains("handling = skip\ndraw = from_caller\nendif\n", scope);

        // the lower level draws inline: skip, flag and the donor's list, then the fold
        string tier = SectionOf(ini, "[TextureOverride_Skin_body_1]");
        int tierSkip = tier.IndexOf("if $PoolSkin_body_1[$zz_copy_body] == 1\nhandling = skip\n$zz_skip = 1\n"
            + "run = CommandListSkin_body\nendif\n", StringComparison.Ordinal);
        int tierRedraw = tier.IndexOf("\nif $zz_skip == 0 && ($zz_bt", StringComparison.Ordinal);
        Assert.True(tier.IndexOf("\n$zz_skip = 0\n", StringComparison.Ordinal) is var tierClear
                    && tierClear >= 0 && tierSkip > tierClear && tierRedraw > tierSkip,
            $"clear {tierClear}, skip {tierSkip}, redraw {tierRedraw}");
    }

    [Fact]
    public void A_fold_leaves_the_skinning_pass_sections_as_they_are()
    {
        string withScope = File.ReadAllText(Path.Combine(RunEmitterBuildWithScope(), "mod.ini"));
        string plain = File.ReadAllText(Path.Combine(_root, "plain", "mod.ini"));
        foreach (string pass in new[] { "[TextureOverride_SkinPass_body]", "[TextureOverride_SkinPass_body_1]" })
            Assert.Equal(SectionOf(plain, pass), SectionOf(withScope, pass));
        foreach (Match list in Regex.Matches(plain, @"^\[CommandListSkin[^\]]*\]", RegexOptions.Multiline))
            Assert.Equal(SectionOf(plain, list.Value), SectionOf(withScope, list.Value));
    }

    private static string SectionOf(string ini, string header)
    {
        int at = ini.IndexOf(header + "\n", StringComparison.Ordinal);
        Assert.True(at >= 0, $"{header} is not in the emitted ini");
        // a section ends at a blank line or where the next one opens
        var end = Regex.Match(ini[(at + header.Length)..], @"\n(\n|\[)");
        return end.Success ? ini[at..(at + header.Length + end.Index + 1)] : ini[at..];
    }
}
