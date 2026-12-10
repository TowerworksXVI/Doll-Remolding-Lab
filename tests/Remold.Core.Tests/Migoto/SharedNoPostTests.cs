using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>
/// The draw-scoped binds on a part the mod does not replace (scoped retextures, ramp picks, material changes)
/// put back what they bound before the game's draw ends, so no texture override carries a post half and the
/// host does not check every draw's slots a second time. Where a section bound anything it skips the game's
/// draw, draws it itself with <c>draw = from_caller</c>, and restores; where it bound nothing the game's
/// draw runs untouched; where this mod already skips the draw (a hide, a replacement drawing in its place, a
/// material that omits its draw) it draws nothing.
/// </summary>
public class SharedNoPostTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gf2-nopost-" + Guid.NewGuid().ToString("N"));

    public SharedNoPostTests() => Directory.CreateDirectory(_root);

    /// <summary>Every build this test left behind is scanned for what would make the host check every draw
    /// again after it, then removed.</summary>
    public void Dispose()
    {
        try { PostCheckScan.AssertNoneUnder(_root); }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    /// <summary>What a section checks ahead of its own draw of the game's draw: every register the shipped
    /// measurement says a stock picture map can be bound in, each explicitly before the draw. The list is the
    /// build's own and follows no loader's.</summary>
    internal const string RedrawChecks = "pre checktextureoverride = ps-t0\npre checktextureoverride = ps-t1\n"
        + "pre checktextureoverride = ps-t2\npre checktextureoverride = ps-t3\npre checktextureoverride = ps-t4\n"
        + "pre checktextureoverride = ps-t5\npre checktextureoverride = ps-t6\npre checktextureoverride = ps-t7\n"
        + "pre checktextureoverride = ps-t8\npre checktextureoverride = ps-t9\npre checktextureoverride = ps-t10\n";

    [Fact]
    public void The_redraw_checks_are_the_shipped_stock_map_registers()
    {
        Assert.Equal(RedrawChecks, string.Concat(ShaderSlotPlan.Shipped.StockMaps
            .Select(register => $"pre checktextureoverride = ps-t{register}\n")));
    }

    /// <summary>The section's own draw of the game's draw, after its condition line.</summary>
    internal const string Redraw = RedrawChecks + "handling = skip\ndraw = from_caller\nendif\n";

    private static string GoldenDir([System.Runtime.CompilerServices.CallerFilePath] string self = "") =>
        Path.Combine(Path.GetDirectoryName(self)!, "golden");

    private const string Ib = "aa11bb22", RampHash = "d1ce0002", Stock = "f0f0f0f0";
    private const string Program = "45dbffd6cb513d80", Outline = "123456789abcdef0";
    private static readonly DrawShape Range = new(120, 300);

    private string Dds(string name)
    {
        string p = Path.Combine(_root, name);
        FlatDds.Write(p, (90, 90, 90, 255));
        return p;
    }

    private string Ramp(string name = "picked_ramp.dds")
    {
        string path = Path.Combine(_root, name);
        var px = new byte[256 * 16 * 8];
        for (int i = 0; i < px.Length; i += 2)
            BitConverter.TryWriteBytes(px.AsSpan(i, 2), (Half)((i / 2 % 31) / 30f));
        using var s = File.Create(path);
        DdsWriter.Write(s, DdsWriter.R16G16B16A16_FLOAT, 256, 16, new[] { px });
        return path;
    }

    private static string Section(string ini, string header)
    {
        int at = ini.IndexOf(header, StringComparison.Ordinal);
        Assert.True(at >= 0, $"{header} is not in the emitted ini");
        int end = ini.IndexOf("\n\n", at, StringComparison.Ordinal);
        return end < 0 ? ini[at..] : ini[at..(end + 1)];
    }

    // ---- what switches the host's second check on ------------------------------------------------------

    [Fact]
    public void A_post_line_in_a_texture_override_is_found()
    {
        Assert.Single(PostCheckScan.Triggers("[TextureOverride_A]\nhash = 1\nif $x == 1\npost ps-t0 = R\nendif\n"));
    }

    [Fact]
    public void A_post_line_reached_through_command_lists_is_found_and_one_not_reached_is_not()
    {
        const string lists = "[CommandListB]\npost ps-t0 = R\n\n[CommandListA]\nrun = CommandListB\n\n"
                             + "[CommandListQuiet]\nif $x == 1\nps-t0 = R\nendif\n\n";
        Assert.NotEmpty(PostCheckScan.Triggers("[TextureOverride_A]\nhash = 1\nrun = CommandListA\n\n" + lists));
        // a run whose target has no post half is dropped from the post list by the host's optimiser
        Assert.Empty(PostCheckScan.Triggers("[TextureOverride_A]\nhash = 1\nrun = CommandListQuiet\n\n" + lists));
        // an explicit pre run goes to the pre list alone
        Assert.Empty(PostCheckScan.Triggers("[TextureOverride_A]\nhash = 1\npre run = CommandListA\n\n" + lists));
        // a list nothing but [Constants] runs reaches no texture override
        Assert.Empty(PostCheckScan.Triggers("[Constants]\nrun = CommandListA\npost run = CommandListA\n\n" + lists));
    }

    [Fact]
    public void A_custom_shader_post_line_and_constants_and_present_post_lines_are_not_found()
    {
        Assert.Empty(PostCheckScan.Triggers("[TextureOverride_A]\nhash = 1\nrun = CustomShaderX\n\n"
                                            + "[CustomShaderX]\nDispatch = 1, 1, 1\npost cs-u1 = null\n\n"
                                            + "[Constants]\npost run = CommandListK\n\n[Present]\npost $x = 0\n\n"
                                            + "[CommandListK]\n$x = 1\n"));
    }

    [Fact]
    public void Commands_that_default_to_both_lists_are_found()
    {
        Assert.Single(PostCheckScan.Triggers("[TextureOverride_A]\nhash = 1\nchecktextureoverride = ps-t0\n"));
        Assert.Single(PostCheckScan.Triggers("[TextureOverride_A]\nhash = 1\nhandling = abort\n"));
        Assert.Empty(PostCheckScan.Triggers("[TextureOverride_A]\nhash = 1\nhandling = skip\ndraw = from_caller\n"));
    }

    /// <summary>Every pinned emission, of either build route.</summary>
    [Fact]
    public void No_golden_ini_switches_the_second_check_on()
    {
        var goldens = Directory.GetFiles(GoldenDir(), "*.ini");
        Assert.Contains(goldens, f => Path.GetFileName(f) == "mod_scoped.ini");
        Assert.Contains(goldens, f => Path.GetFileName(f) == "mod_skinned.ini");
        foreach (string file in goldens) PostCheckScan.AssertNone(File.ReadAllText(file), Path.GetFileName(file));
    }

    // ---- one hidden part carrying all three families ----------------------------------------------------

    /// <summary>A hidden part that also carries a scoped retexture, a ramp pick and two material changes, one
    /// of which omits its draw, every change behind its own key.</summary>
    private string AllFamiliesOnAHiddenPart()
    {
        string outDir = Path.Combine(_root, "all");
        new MigotoEmitter().BuildOverlaysOnly(outDir, entries: null, modKey: "F6",
            hideHashes: new[] { Ib },
            hideClaims: new Dictionary<string, IReadOnlyList<HideClaim>>
            {
                [Ib] = new[] { new HideClaim(new[] { new KeyRef("F7", 1) }) },
            },
            scopedEntries: new[]
            {
                new ScopedRetexEntry("skin", Stock, new[]
                {
                    new ScopedRetexImage(Dds("skin.dds"), new[] { new ScopedAnchor(Ib, "body") }, new KeyRef("F8")),
                }),
            },
            stockRamps: new[] { new StockRampBind("body_ramp", Ib, Range, RampHash, Ramp(), new KeyRef("F9")) },
            materialPatches: new[]
            {
                new MaterialPatchEmission("body_m1", 0, "detail_0", -1, 1, new[] { Program }, 0,
                    new[] { new MaterialEffectTexture(4, 1, 0, 0, 1) }, IsEffect: true),
                new MaterialPatchEmission("body_m1", 0, "outline_0", -1, 1, new[] { Outline }, 0,
                    SkipDraw: true, IsEffect: true),
            },
            stockDraws: new[] { new StockDrawSite("body_m1", Ib, Range, "body", new KeyRef("F10")) });
        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        ModBuilderTests.AssertNoDuplicateSections(ini);
        return ini;
    }

    [Fact]
    public void A_hidden_part_stays_hidden_while_its_binds_are_on()
    {
        string ini = AllFamiliesOnAHiddenPart();
        string hide = Section(ini, "[TextureOverride_Hide_0]");
        Assert.Contains("global $zz_skip = 0\n", ini);
        int clear = hide.IndexOf("\n$zz_skip = 0\n", StringComparison.Ordinal);
        int hideSkip = hide.IndexOf("handling = skip\n$zz_skip = 1\nendif\n", StringComparison.Ordinal);
        int firstBind = hide.IndexOf("= Resource_Rtx", StringComparison.Ordinal);
        int redraw = hide.IndexOf("\nif $zz_skip == 0 && (", StringComparison.Ordinal);
        Assert.True(clear >= 0 && hideSkip > clear && firstBind > hideSkip && redraw > firstBind,
            $"clear {clear}, hide skip {hideSkip}, first bind {firstBind}, redraw {redraw}");
        // the omitted draw raises the same flag, so the section's own draw passes it by too
        Assert.Equal(2, CountOf(hide, "handling = skip\n$zz_skip = 1\n"));
        // the section draws the game's draw at most once, whatever families it carries
        Assert.Equal(1, CountOf(hide, "draw = from_caller\n"));
        Assert.DoesNotContain("post ", hide);
    }

    [Fact]
    public void Every_save_precedes_every_probe_and_bind()
    {
        var lines = Section(AllFamiliesOnAHiddenPart(), "[TextureOverride_Hide_0]").Split('\n');
        int lastSave = Array.FindLastIndex(lines, l => l.Contains(" = ref ps-", StringComparison.Ordinal));
        int firstProbe = Array.FindIndex(lines, l => l.EndsWith(" = ps-t0", StringComparison.Ordinal));
        int firstBind = Array.FindIndex(lines, l => l.StartsWith("ps-", StringComparison.Ordinal));
        Assert.True(lastSave >= 0 && lastSave < firstProbe && lastSave < firstBind,
            $"last save {lastSave}, first probe {firstProbe}, first bind {firstBind}");
    }

    [Fact]
    public void Each_register_is_restored_once_after_the_sections_own_draw()
    {
        var lines = Section(AllFamiliesOnAHiddenPart(), "[TextureOverride_Hide_0]").Split('\n');
        int redraw = Array.IndexOf(lines, "draw = from_caller");
        var restores = lines.Select((l, i) => (l, i))
            .Where(x => x.l.StartsWith("ps-t", StringComparison.Ordinal) && x.l.Contains("Save", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(restores);
        Assert.All(restores, x => Assert.True(x.i > redraw, $"'{x.l}' is restored before the section's draw"));
        var registers = restores.Select(x => x.l[..x.l.IndexOf(' ')]).ToList();
        Assert.Equal(registers.Distinct().Count(), registers.Count);
    }

    /// <summary>Every bound flag is raised under the mod's key, so with the keys off nothing is bound, the
    /// section's own draw does not open, and the game's draw is left completely alone: the one skip outside
    /// a key gate is the one that repeats the draw, and it waits on a bound flag.</summary>
    [Fact]
    public void A_section_whose_gates_are_off_leaves_the_games_draw_alone()
    {
        string hide = Section(AllFamiliesOnAHiddenPart(), "[TextureOverride_Hide_0]");
        var open = new List<string>();
        foreach (string line in hide.Split('\n'))
        {
            if (line.StartsWith("if ", StringComparison.Ordinal)) { open.Add(line); continue; }
            if (line == "endif") { open.RemoveAt(open.Count - 1); continue; }
            bool keyed = open.Any(g => g.StartsWith("if $zz_key_f6 == 0", StringComparison.Ordinal));
            if (line.StartsWith("$zz_bt", StringComparison.Ordinal) || line.StartsWith("$zz_bcb_", StringComparison.Ordinal))
                Assert.True(keyed, $"'{line}' is raised outside the mod's key");
            if (line is "handling = skip" or "draw = from_caller" && !keyed)
                Assert.True(open.Count == 1 && open[0].StartsWith("if $zz_skip == 0 && (", StringComparison.Ordinal),
                    $"'{line}' stands outside the mod's key under [{string.Join(" / ", open)}]");
        }
    }

    // ---- a body folded into a pooled replacement's routed draw --------------------------------------------

    [Fact]
    public void A_routed_pooled_hash_clears_and_raises_the_flag_its_scope_section_reads()
    {
        string dumps = Path.Combine(_root, "dumps");
        SyntheticPool.WritePartDump(Path.Combine(dumps, "alpha"), seed: 10, verts: 64, boneHashes: new uint[] { 101, 102 });
        SyntheticPool.WritePartDump(Path.Combine(dumps, "beta"), seed: 60, verts: 64, boneHashes: new uint[] { 201, 202 });
        string donor = Path.Combine(_root, "donor");
        SyntheticPool.WriteDonor(donor, verts: 8, unionBones: 4, submeshes: 2);
        string outDir = Path.Combine(_root, "routed");
        new MigotoEmitter().Build(new PoolBuildRequest
        {
            OutDir = outDir,
            Pipelines = new[]
            {
                new ReplacePipeline
                {
                    Suffix = "swap",
                    Parts = new[] { new PoolPart("alpha", Path.Combine(dumps, "alpha")), new PoolPart("beta", Path.Combine(dumps, "beta")) },
                    DonorDir = donor,
                    CaptureHashes = new Dictionary<string, string> { ["alpha"] = "aaaa1111", ["beta"] = "bbbb2222" },
                    AnchorShapes = new DrawShapeSet(new[] { new DrawShape(0, 60), new DrawShape(60, 84) }, 144),
                },
            },
            ScopedRetextures = new[]
            {
                new ScopedRetexEntry("skin_d", "a1b2c3d4", new[]
                {
                    new ScopedRetexImage(Dds("scoped.dds"), new[] { new ScopedAnchor("bbbb2222", "beta") }),
                }),
            },
        });
        string ini = File.ReadAllText(Path.Combine(outDir, "mod.ini"));
        ModBuilderTests.AssertNoDuplicateSections(ini);

        string owner = Section(ini, "[TextureOverride_Cap_beta]");
        int clear = owner.IndexOf("\n$zz_skip = 0\n", StringComparison.Ordinal);
        int skip = owner.IndexOf("handling = skip\n$zz_skip = 1\n", StringComparison.Ordinal);
        Assert.True(clear >= 0 && skip > clear, $"clear {clear}, skip {skip}");
        Assert.DoesNotContain("draw = from_caller", owner);
        // the section that sorts after the draw sections repeats the draw only where the owner did not skip it
        string scope = Section(ini, "[TextureOverride_Cap_beta_Scope]");
        Assert.Contains("\nif $zz_skip == 0 && ($zz_bt0 == 1", scope);
        Assert.DoesNotContain("$zz_skip = 0\n", scope);
        Assert.DoesNotContain("post ", ini.Replace("post cs-u1 = null", ""));
        // the other pooled part carries no scoped body, so its section is as the route writes it
        Assert.DoesNotContain("$zz_skip", Section(ini, "[TextureOverride_Cap_alpha]"));
    }

    private static int CountOf(string text, string token) => text.Split(token).Length - 1;
}
