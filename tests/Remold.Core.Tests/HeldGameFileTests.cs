using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Remold.App.ViewModels;
using Remold.App.ViewModels.EditPage;
using Remold.Core.Bundles;
using Remold.Core.Migoto;
using Remold.Core.Model;
using Remold.Core.Project;
using Remold.Core.Tests.Support;
using Remold.Core.Workbench;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>
/// A game file that is on disk but held open with a share mode that denies reading is reported as held by
/// the game, never as missing, and no read keeps that failure as an answer: the first read after the file
/// is released succeeds without a rescan.
/// </summary>
[Collection("Dispatcher")]
public class HeldGameFileTests
{
    private const string Logical = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeee01.bundle";
    private static readonly string Phys = new('e', 32);
    private const string Character = "Doll", Stem = "DollA01";
    private const string Slot = "c_DollA01_body_lod0";
    private const string Address = "Assets/X/body_standalone.mesh";

    private static TargetPart Part => new() { Subject = Character, Outfit = Stem, RendererSlot = Slot };

    /// <summary>One install whose single bundle carries the part's mesh. Returns the bundle's path, the file a
    /// test holds.</summary>
    private static (GameVfs Vfs, string BundlePath) Install(TempGame g)
    {
        var abw = g.At("AssetBundles_Windows");
        Directory.CreateDirectory(abw);
        string path = Path.Combine(abw, Phys + ".bundle");
        SyntheticBundle.BuildOneMesh(path, Slot, new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 },
            new[] { 0, 1, 2 }, bundleName: Logical, containerKey: Path.GetFileNameWithoutExtension(Address));
        var shell = TestVfs.Create(g.Root, new[] { (Address, Logical) }, null, (Logical, Phys));
        var catalog = CatalogIndex.ForTest(new[] { (Address, Logical) }, null,
            new[] { (Logical, Phys + ".bundle") });
        return (GameVfs.ForTest(abw, "test", catalog, shell.Manifest), path);
    }

    private static SubjectModel Model() => new(Character, Stem, SubjectSource.Prefab, new[]
    {
        new SubjectPart("body", Slot, Address, Array.Empty<SubjectMaterial>(),
            RendererBundle: Logical, RendererPathId: 9),
    }, Skeleton: null, Problems: Array.Empty<string>());

    /// <summary>Open the way the running game opens its files: reading denied to everyone else. Another program
    /// can be reading a file this new, a virus scanner for one, so a refused open is tried again for a few
    /// seconds.</summary>
    private static FileStream Hold(string path)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try { return new(path, FileMode.Open, FileAccess.Read, FileShare.None); }
            catch (IOException) when (waited.Elapsed < TimeSpan.FromSeconds(5)) { Thread.Sleep(20); }
        }
    }

    [Fact]
    public void A_held_bundle_reads_as_held_and_reads_once_released()
    {
        using var g = new TempGame();
        var (vfs, path) = Install(g);

        using (Hold(path))
        {
            var held = Assert.Throws<GameFileHeldException>(() => vfs.TryDeobfuscateLogical(Logical));
            Assert.Equal(GameFilesGate.Held, held.Message);
        }

        Assert.NotNull(vfs.TryDeobfuscateLogical(Logical));
    }

    /// <summary>A part whose bundle is held throws out of the resolver and is not kept: the next ask, after
    /// the release, resolves its mesh.</summary>
    [Fact]
    public void The_resolver_keeps_no_answer_for_a_held_part()
    {
        using var g = new TempGame();
        var (vfs, path) = Install(g);
        var model = Model();
        var resolver = new LegacyProjectResolver(new BuildEnv((c, s) => c == Character && s == Stem ? model : null,
            vfs.Catalog.ResolveAddress, vfs.TryDeobfuscateLogical, "26109", null));

        using (Hold(path))
            Assert.Throws<GameFileHeldException>(() => resolver.ResolvePart(Part));

        var resolved = resolver.ResolvePart(Part)!;
        Assert.Equal(Logical, resolved.Mesh.LogicalBundle);
        Assert.NotEqual(0L, resolved.Mesh.PathId);
    }

    /// <summary>New edit on a part whose bundle the game holds says the game has its files open, and the bare
    /// part's line says the same; once the file is released, New edit on the same part adds the edit without
    /// a rescan.</summary>
    [UiFact]
    public async Task New_edit_on_a_held_part_says_the_game_holds_it_and_works_once_released()
    {
        using var settings = new SettingsSnapshot();
        using var g = new TempGame();
        var (vfs, path) = Install(g);
        // held before the window has the install, so no read of its own gets there first
        using var hold = Hold(path);
        var vm = new MainWindowViewModel(startLoad: false, cacheRootFor: () => g.At("cache"),
            pageDispatch: PumpedUiThread.Current!.Dispatch) { IsScanning = false };
        vm.SetLoadedInstallForTest(vfs, g.Root, new[]
        {
            new Character(1, Character, Character, 1, 1, new List<Outfit> { new(1, Stem, OutfitKind.Alt) }),
        });
        vm.SubjectModels.GetOrBuild(Character, Stem, Model);
        var index = new AuthoredWorkspaceIndex();
        index.Selection.Add(new SelectionEntry { Character = Character, Outfit = Stem });
        vm.EditSession.SetWorkspaceIndex(index);

        EditNodeVm PartRow() => Assert.Single(Assert.Single(vm.EditPage.Nodes).Children, node => node.IsPart);

        using (hold)
        {
            vm.SelectedStep = WorkflowStep.Edit;
            // a read's redraw is queued after the read itself completes, so wait for the line it draws
            var waited = Stopwatch.StartNew();
            while (PartRow().OriginalsNote is null && waited.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(10);
            Assert.Equal(GameFilesGate.Held, PartRow().OriginalsNote);

            vm.EditPage.NewEditCommand.Execute(PartRow());

            Assert.Equal(GameFilesGate.Held, vm.EditPage.Status);
            Assert.DoesNotContain(vm.EditSession.Snapshot().EditDefinitions, edit => edit.Target.SameAs(Part));
            await vm.EditPage.InstallReadsLandedAsync();
            await Task.Yield();
        }

        vm.EditPage.NewEditCommand.Execute(PartRow());

        Assert.NotEqual(GameFilesGate.Held, vm.EditPage.Status);
        var added = Assert.Single(vm.EditSession.Snapshot().EditDefinitions, edit => edit.Target.SameAs(Part));
        Assert.Equal(EditDefinitionKind.Content, added.Kind);
        Assert.Contains(vm.EditSession.Snapshot().TargetSlots, slot => slot.Part.SameAs(Part)
            && slot.Input == TargetInputKind.Geometry && slot.Mesh?.PathId is not (null or 0));
    }
}
