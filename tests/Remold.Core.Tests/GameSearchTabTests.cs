using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Remold.App.ViewModels;
using Remold.Core.Model;
using Remold.Core.Tests.Support;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>
/// The Game Search tab over a hand-built install: the first search reads every game file into the index and
/// stores it, a later session reads the stored one, a read that cannot finish stores nothing and says so, and
/// a roster item's row is the same checkbox as that item's row on its own tab.
/// </summary>
public class GameSearchTabTests
{
    private const string Stem = "DollZ";

    private static SearchInstall DollInstall()
    {
        var install = new SearchInstall();
        install.Add("doll.bundle", new SearchBundle("doll.bundle", "CAB-doll")
            .GameObject(1, Stem).Transform(2, 1)
            .GameObject(3, "c_DollZ_slg_coat_lod0").Transform(4, 3, 2).Skinned(5, 3, (0, 20), (0, 30))
            .Mesh(20, "c_DollZ_slg_coat_lod0").Material(30, "coat_mat", (0, 31)).Texture(31, "coat_d")
            .Contain("Assets/ConfigPrefab/Character/Player/DollZ/DollZ.prefab", 1));
        install.Address("Assets/ConfigPrefab/Character/Player/DollZ/DollZ.prefab", "doll.bundle");
        return install;
    }

    private static (MainWindowViewModel Vm, CharacterVm Tab) Window(SearchInstall install, string stored,
        int extraManifestEntries = 0, Core.Bundles.GameVfs? vfs = null)
    {
        var outfit = new Outfit(1, Stem, OutfitKind.Base);
        var character = new Character(1, Stem, "", 1, 0, new List<Outfit> { outfit });
        var vm = new MainWindowViewModel(startLoad: false, pageDispatch: work => work()) { IsScanning = false };
        vm.SetLoadedInstallForTest(vfs ?? install.Vfs(extraManifestEntries), install.Root, new[] { character });
        vm.SearchIndexFileFor = _ => stored;
        var tab = vm.SetCharactersTabForTest(new[] { character }).Single();
        vm.GameSearch.RosterChanged();
        return (vm, tab);
    }

    [Fact]
    public async Task The_first_search_builds_and_stores_the_index_and_a_later_session_reads_it_back()
    {
        using var install = DollInstall();
        string stored = Path.Combine(install.Root, "index", "search.bin");
        // one view of the install for both sessions: writing the manifest again would make it another install
        var vfs = install.Vfs();
        var (first, _) = Window(install, stored, vfs: vfs);
        first.GameSearch.Query = "coat";

        await first.GameSearch.SearchCommand.ExecuteAsync(null);

        Assert.True(File.Exists(stored));
        Assert.Equal("", first.GameSearch.ProblemLine);
        var row = Assert.Single(first.GameSearch.Rows);
        Assert.Equal(Stem, row.Name);
        Assert.Equal(Remold.App.Strings.PickTabCharacters, row.Kind);
        Assert.Equal("c_DollZ_slg_coat_lod0", row.Matched);

        foreach (var bundle in Directory.GetFiles(install.BundleDir, "*.bundle")
                     .Where(f => !f.Contains(Core.Bundles.GffManifest.ManifestHash)))
            File.Delete(bundle);
        var (later, _) = Window(install, stored, vfs: vfs);
        later.GameSearch.Query = "coat_d";
        later.GameSearch.SearchesImages = true;
        await later.GameSearch.SearchCommand.ExecuteAsync(null);

        Assert.Equal("coat_d", Assert.Single(later.GameSearch.Rows).Matched);
    }

    [Fact]
    public async Task A_search_over_files_that_cannot_all_be_read_stores_nothing_and_says_so()
    {
        using var install = DollInstall();
        string stored = Path.Combine(install.Root, "index", "search.bin");
        var (vm, _) = Window(install, stored, extraManifestEntries: 1);
        vm.GameSearch.Query = "coat";

        await vm.GameSearch.SearchCommand.ExecuteAsync(null);

        Assert.False(File.Exists(stored));
        Assert.Equal(Remold.App.Strings.GameSearchFilesUnreadable, vm.GameSearch.ProblemLine);
        Assert.Empty(vm.GameSearch.Rows);
    }

    [Fact]
    public async Task A_read_that_cannot_be_stored_is_searched_and_the_tab_says_the_next_session_reads_again()
    {
        using var install = DollInstall();
        // a folder where the index file would go: the store cannot replace it
        string stored = Path.Combine(install.Root, "index", "search.bin");
        Directory.CreateDirectory(stored);
        var (vm, _) = Window(install, stored);
        vm.GameSearch.Query = "coat";

        await vm.GameSearch.SearchCommand.ExecuteAsync(null);

        Assert.Single(vm.GameSearch.Rows);
        Assert.Equal(Remold.App.Strings.GameSearchNotStored, vm.GameSearch.ProblemLine);
    }

    [Fact]
    public async Task A_search_that_finds_nothing_says_so_and_a_search_never_runs_while_the_roster_is_read()
    {
        using var install = DollInstall();
        var (vm, _) = Window(install, Path.Combine(install.Root, "index", "search.bin"));
        vm.GameSearch.Query = "nothing_like_it";

        await vm.GameSearch.SearchCommand.ExecuteAsync(null);

        Assert.Equal(Remold.App.Strings.PickNoMatch("nothing_like_it"), vm.GameSearch.ProblemLine);
        vm.IsScanning = true;
        Assert.False(vm.GameSearch.SearchCommand.CanExecute(null));
        Assert.Equal(Remold.App.Strings.PickReadingGameFiles, vm.GameSearch.SearchHint);
        vm.IsScanning = false;
        vm.GameSearch.Query = "  ";
        Assert.False(vm.GameSearch.SearchCommand.CanExecute(null));
    }

    [Fact]
    public async Task Ticking_a_roster_row_ticks_the_item_on_its_own_tab_and_unticking_it_there_unticks_the_row()
    {
        using var install = DollInstall();
        var (vm, tab) = Window(install, Path.Combine(install.Root, "index", "search.bin"));
        vm.GameSearch.Query = "coat";
        await vm.GameSearch.SearchCommand.ExecuteAsync(null);
        var row = Assert.Single(vm.GameSearch.Rows);
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        row.IsInMod = true;

        Assert.True(tab.Outfits[0].IsInMod);
        Assert.True(tab.SubjectInMod);
        Assert.Contains(vm.EditSession.Snapshot().WorkspaceIndex!.Selection,
            entry => entry.Character == Stem && entry.Outfit == Stem);

        tab.SubjectInMod = false;
        await Task.Yield();

        Assert.False(row.IsInMod);
        Assert.Contains(nameof(GameSearchRowVm.IsInMod), raised);
        Assert.DoesNotContain(vm.EditSession.Snapshot().WorkspaceIndex!.Selection, entry => entry.Outfit == Stem);
    }

    public static TheoryData<string, bool> OtherTabs() => new()
    {
        { Remold.App.Strings.PickTabEnemies, false },
        { Remold.App.Strings.PickTabWeapons, true },
        { Remold.App.Strings.PickTabSupportTeams, true },
    };

    [Theory]
    [MemberData(nameof(OtherTabs))]
    public async Task A_row_of_any_roster_tab_is_that_tab_s_own_checkbox(string tabName, bool grouped)
    {
        using var install = DollInstall();
        // a one-outfit row, or the item as one of its group's outfits beside another that matches nothing
        var outfits = new List<Outfit> { new(1, Stem, OutfitKind.Other) };
        if (grouped) outfits.Add(new Outfit(2, "OtherZ", OutfitKind.Other));
        var entry = new Character(1, "GroupZ", "", 1, 0, outfits);
        var vm = new MainWindowViewModel(startLoad: false, pageDispatch: work => work()) { IsScanning = false };
        vm.SetLoadedInstallForTest(install.Vfs(), install.Root, new[] { entry });
        vm.SearchIndexFileFor = _ => Path.Combine(install.Root, "index", "search.bin");
        var tab = Assert.Single(vm.SetPickTabForTest(tabName, new[] { entry }));
        vm.GameSearch.RosterChanged();
        vm.GameSearch.Query = "coat";
        await vm.GameSearch.SearchCommand.ExecuteAsync(null);
        var row = Assert.Single(vm.GameSearch.Rows);
        Assert.Equal(tabName, row.Kind);
        var own = tab.Outfits.Single(outfit => outfit.Stem == Stem);

        row.IsInMod = true;

        Assert.True(own.IsInMod);
        Assert.Contains(vm.EditSession.Snapshot().WorkspaceIndex!.Selection,
            selected => selected.Character == "GroupZ" && selected.Outfit == Stem);

        own.IsInMod = false;
        tab.RefreshSubjectState();
        await Task.Yield();

        Assert.False(row.IsInMod);
        Assert.DoesNotContain(vm.EditSession.Snapshot().WorkspaceIndex!.Selection, selected => selected.Outfit == Stem);
    }

    [Fact]
    public async Task Ticking_a_roster_row_makes_no_edit_and_places_nothing()
    {
        using var install = DollInstall();
        var (vm, _) = Window(install, Path.Combine(install.Root, "index", "search.bin"));
        vm.GameSearch.Query = "coat";
        await vm.GameSearch.SearchCommand.ExecuteAsync(null);
        var before = vm.EditSession.Snapshot();

        Assert.Single(vm.GameSearch.Rows).IsInMod = true;

        var after = vm.EditSession.Snapshot();
        Assert.Empty(after.EditDefinitions);
        Assert.Equal(before.Always, after.Always);
        Assert.Equal(before.KeyGroups.Count, after.KeyGroups.Count);
        Assert.Empty(after.TargetSlots);
    }

    [Fact]
    public async Task A_freshly_ticked_row_puts_nothing_on_the_Build_page()
    {
        using var install = DollInstall();
        var (vm, _) = Window(install, Path.Combine(install.Root, "index", "search.bin"));
        vm.GameSearch.Query = "coat";
        await vm.GameSearch.SearchCommand.ExecuteAsync(null);

        Assert.Single(vm.GameSearch.Rows).IsInMod = true;
        vm.SelectedStep = WorkflowStep.Build;
        vm.BuildPage.Rebuild();
        await vm.BuildPage.ReplanAsync();

        Assert.Single(vm.EditSession.Snapshot().WorkspaceIndex!.Selection);
        Assert.Empty(vm.BuildPage.Subjects);
        Assert.Empty(vm.BuildPage.Groups);
        Assert.Empty(vm.BuildPage.BlockedRows);
        Assert.Empty(vm.BuildPage.WarningRows);
        Assert.False(vm.BuildPage.HasSubjects);
    }

    [Fact]
    public void A_row_names_its_first_matches_and_counts_the_rest()
    {
        Assert.Equal("a, b", GameSearchVm.Matched(new[] { "a", "b" }));
        Assert.Equal(Remold.App.Strings.GameSearchMoreNames("a, b, c", 2),
            GameSearchVm.Matched(new[] { "a", "b", "c", "d", "e" }));
    }
}
