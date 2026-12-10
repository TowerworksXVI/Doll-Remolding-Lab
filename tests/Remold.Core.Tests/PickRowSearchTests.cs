using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Remold.App.ViewModels;
using Remold.Core.Model;
using Remold.Core.Project;
using Remold.Core.Tests.Support;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>
/// The Pick page's Characters and Weapons search works at row level: a search lists only the rows that
/// match, each under its own group, and a group whose own name matches lists all its rows. The rows a
/// search hides keep their state, and the tab header counts them.
/// </summary>
public class PickRowSearchTests
{
    private static CharacterVm Group(string name, params (string Stem, string? Label, OutfitKind Kind)[] rows) =>
        Group(name, (_, _) => { }, (_, _) => { }, rows);

    internal static CharacterVm Group(string name, Action<CharacterVm, OutfitVm> onRow,
        Action<CharacterVm, bool> onGroup, params (string Stem, string? Label, OutfitKind Kind)[] rows)
    {
        var outfits = rows.Select((r, i) => new Outfit(i + 1, r.Stem, r.Kind) { DisplayName = r.Label }).ToList();
        var vm = new CharacterVm(new Character(1, name, name, 1000, 0, outfits) { DisplayName = name },
            onRow, onGroup);
        vm.Populate(outfits.Select(o => (o, (IEnumerable<string>)Array.Empty<string>())), lightUp: true);
        return vm;
    }

    private static (string Stem, string? Label, OutfitKind Kind) W(string stem, string label) =>
        (stem, label, OutfitKind.Other);

    private static List<CharacterVm> WeaponGroups() => new()
    {
        Group("Corvina", W("wpn_talon", "Talon"), W("wpn_quill", "Quill"), W("wpn_lantern", "Lantern")),
        Group("Ostra", W("wpn_fang", "Fang"), W("wpn_brine", "Brine")),
        Group("Skins · SMG", W("skin_smg_a", "Corvina Nightfall"), W("skin_smg_b", "Ashen Rain"),
            W("skin_smg_c", "Glass Tide")),
        Group("Skins · Sights", W("skin_sight_a", "Corvina Lens"), W("skin_sight_b", "Plain Lens")),
        Group("Skins · Rifle", W("skin_ar_a", "Ostra Glint")),
    };

    private static List<CharacterVm> CharacterGroups() => new()
    {
        Group("Corvina", ("corvina", null, OutfitKind.Base), ("corvina_s1", "Ember Veil", OutfitKind.Alt),
            ("corvina_s2", "Tidewalker", OutfitKind.Alt)),
        Group("Ostra", ("ostra", null, OutfitKind.Base), ("ostra_s1", "Ember Crown", OutfitKind.Alt)),
    };

    private static string Name(OutfitVm o) => o.Model.DisplayName ?? o.Stem;

    /// <summary>Each listed group with the outfit names it shows; a collapsed one-row group shows its row.</summary>
    private static List<(string Group, string[] Rows)> Shown(IEnumerable<CharacterVm> tab) =>
        tab.Select(c => (c.DisplayName, c.IsSingleOutfit
                ? new[] { Name(c.Outfits[0]) }
                : c.TreeChildren.Cast<OutfitVm>().Select(Name).ToArray()))
            .ToList();

    private static MainWindowViewModel Page(out List<CharacterVm> characters, out List<CharacterVm> weapons)
    {
        var vm = new MainWindowViewModel(startLoad: false);
        characters = CharacterGroups();
        weapons = WeaponGroups();
        vm.SetPickRostersForTest(characters, weapons);
        return vm;
    }

    [Fact]
    public void A_weapon_search_lists_only_the_matching_rows_under_their_own_groups()
    {
        var vm = Page(out _, out _);

        vm.WeaponSearchText = "corvina";

        var shown = Shown(vm.Weapons);
        Assert.Equal(new[] { "Corvina", "Skins · SMG", "Skins · Sights" }, shown.Select(s => s.Group).OrderBy(g => g, StringComparer.Ordinal));
        // the group whose own name matches keeps every row
        Assert.Equal(new[] { "Talon", "Quill", "Lantern" }, shown.Single(s => s.Group == "Corvina").Rows);
        // a group kept by its rows lists only those rows
        Assert.Equal(new[] { "Corvina Nightfall" }, shown.Single(s => s.Group == "Skins · SMG").Rows);
        Assert.Equal(new[] { "Corvina Lens" }, shown.Single(s => s.Group == "Skins · Sights").Rows);
        Assert.Equal(5, shown.Sum(s => s.Rows.Length));
    }

    [Fact]
    public void A_weapon_search_matches_a_row_by_its_stem()
    {
        var vm = Page(out _, out _);

        vm.WeaponSearchText = "skin_sight_b";

        var shown = Shown(vm.Weapons).Single();
        Assert.Equal("Skins · Sights", shown.Group);
        Assert.Equal(new[] { "Plain Lens" }, shown.Rows);
    }

    [Fact]
    public void An_outfit_search_lists_the_character_with_only_that_outfit()
    {
        var vm = Page(out _, out _);

        vm.SearchText = "ember veil";

        var shown = Shown(vm.Characters).Single();
        Assert.Equal("Corvina", shown.Group);
        Assert.Equal(new[] { "Ember Veil" }, shown.Rows);
    }

    [Fact]
    public void A_character_name_search_lists_every_outfit_of_that_character()
    {
        var vm = Page(out _, out _);

        vm.SearchText = "corvina";

        var shown = Shown(vm.Characters).Single();
        Assert.Equal("Corvina", shown.Group);
        Assert.Equal(3, shown.Rows.Length);
    }

    [Fact]
    public void An_outfit_search_does_not_match_on_the_kind_word_alone()
    {
        // every alternate outfit's label leads with the same kind word; a search for it is not a search for
        // any one outfit
        var vm = Page(out var characters, out _);
        var kindWord = characters[0].Outfits[1].Label.Split('·')[0].Trim();

        vm.SearchText = kindWord;

        Assert.Empty(vm.Characters);
    }

    [Fact]
    public void Clearing_the_search_restores_every_group_and_row()
    {
        var vm = Page(out var characters, out var weapons);
        var allWeapons = Shown(vm.Weapons);
        var allCharacters = Shown(vm.Characters);

        vm.WeaponSearchText = "corvina";
        vm.SearchText = "ember";
        Assert.NotEqual(allWeapons.Sum(s => s.Rows.Length), Shown(vm.Weapons).Sum(s => s.Rows.Length));
        Assert.NotEqual(allCharacters.Sum(s => s.Rows.Length), Shown(vm.Characters).Sum(s => s.Rows.Length));

        vm.WeaponSearchText = "";
        vm.SearchText = "";

        Assert.Equal(weapons.Count, vm.Weapons.Count);
        Assert.Equal(characters.Count, vm.Characters.Count);
        Assert.Equal(allWeapons.Sum(s => s.Rows.Length), Shown(vm.Weapons).Sum(s => s.Rows.Length));
        Assert.Equal(allCharacters.Sum(s => s.Rows.Length), Shown(vm.Characters).Sum(s => s.Rows.Length));
        Assert.Equal(weapons.Sum(c => c.Outfits.Count), Shown(vm.Weapons).Sum(s => s.Rows.Length));
    }

    [Fact]
    public void A_checked_row_hidden_by_a_search_stays_checked_and_counted()
    {
        var vm = Page(out var characters, out var weapons);
        var hiddenWeapon = weapons.Single(c => c.DisplayName == "Skins · SMG").Outfits.Single(o => o.Stem == "skin_smg_b");
        var hiddenOutfit = characters.Single(c => c.DisplayName == "Ostra").Outfits[0];
        hiddenWeapon.SetInModSilently(true);
        hiddenOutfit.SetInModSilently(true);
        var weaponsHeader = vm.WeaponsTabHeader;
        var charactersHeader = vm.CharactersTabHeader;

        vm.WeaponSearchText = "corvina";
        vm.SearchText = "ember veil";

        Assert.DoesNotContain(Shown(vm.Weapons).SelectMany(s => s.Rows), r => r == Name(hiddenWeapon));
        Assert.DoesNotContain(vm.Characters, c => c.DisplayName == "Ostra");
        Assert.True(hiddenWeapon.IsInMod);
        Assert.True(hiddenOutfit.IsInMod);
        Assert.Equal(weaponsHeader, vm.WeaponsTabHeader);
        Assert.Equal(charactersHeader, vm.CharactersTabHeader);

        vm.WeaponSearchText = "";
        vm.SearchText = "";
        Assert.True(hiddenWeapon.IsInMod);
        Assert.True(hiddenOutfit.IsInMod);
    }

    [Fact]
    public void A_narrowed_group_box_shows_the_state_of_its_shown_rows_only()
    {
        var vm = Page(out var characters, out _);
        var corvina = characters.Single(c => c.DisplayName == "Corvina");
        var shownRow = corvina.Outfits.Single(o => o.Stem == "corvina_s1");
        corvina.Outfits.Single(o => o.Stem == "corvina_s2").SetInModSilently(true);
        corvina.RefreshSubjectState();
        Assert.Null(corvina.CharacterInMod);

        var raised = new List<string?>();
        corvina.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        vm.SearchText = "ember veil";

        // the one shown row is unchecked; the checked row the search hides does not count
        Assert.False(corvina.CharacterInMod);
        Assert.Contains(nameof(CharacterVm.CharacterInMod), raised);

        shownRow.SetInModSilently(true);
        corvina.RefreshSubjectState();
        Assert.True(corvina.CharacterInMod);

        raised.Clear();
        vm.SearchText = "";
        Assert.Null(corvina.CharacterInMod);
        Assert.Contains(nameof(CharacterVm.CharacterInMod), raised);
    }

    [Fact]
    public void A_group_name_search_leaves_the_group_box_reading_every_row()
    {
        var vm = Page(out var characters, out _);
        var corvina = characters.Single(c => c.DisplayName == "Corvina");
        corvina.Outfits.Single(o => o.Stem == "corvina_s2").SetInModSilently(true);
        corvina.RefreshSubjectState();

        vm.SearchText = "corvina";

        Assert.Null(corvina.CharacterInMod);
    }
}

/// <summary>
/// The group checkbox on a Characters or Weapons group acts on the rows a search shows: ticking it adds
/// exactly those rows, unticking removes exactly those, and the rows the search hides keep their state and
/// still count in the tab header.
/// </summary>
[Collection("Dispatcher")]
public class PickRowSearchGroupBoxTests
{
    private static async Task<(MainWindowViewModel Page, CharacterVm Group, CharacterVm Single)> OpenAsync(string root)
    {
        var project = new AuthoredProject
        {
            Info = new ProjectInfo { Name = "Group box test", Version = "1.0", IncludeRepairData = true },
            WorkspaceIndex = new AuthoredWorkspaceIndex(),
        };
        string author = LabSettings.Load().Author;
        project.Info.Author = string.IsNullOrWhiteSpace(author) ? null : author.Trim();
        Directory.CreateDirectory(root);
        AuthoredProjectSerializer.Save(project, ModProject.ManifestPathFor(root));
        var page = new MainWindowViewModel(startLoad: false, pageDispatch: work => work());
        Assert.True(await page.OpenModAsync(root));

        var group = PickRowSearchTests.Group("Marisol", page.AddSubject, page.OnCharacterToggled,
            ("marisol", null, OutfitKind.Base), ("marisol_s1", "Harbor Dusk", OutfitKind.Alt),
            ("marisol_s2", "Saltglass", OutfitKind.Alt));
        var single = PickRowSearchTests.Group("Thessaly", page.AddSubject, page.OnCharacterToggled,
            ("thessaly_s1", "Harbor Bell", OutfitKind.Alt));
        page.SetPickRostersForTest(new[] { group, single }, Array.Empty<CharacterVm>());
        return (page, group, single);
    }

    private static string[] Selected(MainWindowViewModel page) =>
        page.EditSession.Snapshot().WorkspaceIndex!.Selection.Select(e => e.Outfit)
            .OrderBy(s => s, StringComparer.Ordinal).ToArray();

    private static string[] Checked(CharacterVm group) =>
        group.Outfits.Where(o => o.IsInMod).Select(o => o.Stem).OrderBy(s => s, StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task Ticking_a_narrowed_group_adds_only_its_shown_rows()
    {
        using var settings = new SettingsSnapshot();
        using var temp = new TempGame();
        var (page, group, _) = await OpenAsync(temp.At("group-box-add"));

        page.SearchText = "saltglass";
        Assert.False(group.CharacterInMod);
        group.CharacterInMod = true;

        Assert.Equal(new[] { "marisol_s2" }, Selected(page));
        Assert.Equal(new[] { "marisol_s2" }, Checked(group));
        Assert.True(group.CharacterInMod);
        Assert.Equal(Remold.App.Strings.PickTabCharactersCount(1), page.CharactersTabHeader);

        page.SearchText = "";
        Assert.Null(group.CharacterInMod);
    }

    [Fact]
    public async Task Unticking_a_narrowed_group_removes_only_its_shown_rows()
    {
        using var settings = new SettingsSnapshot();
        using var temp = new TempGame();
        var (page, group, _) = await OpenAsync(temp.At("group-box-remove"));
        group.CharacterInMod = true;
        Assert.Equal(new[] { "marisol", "marisol_s1", "marisol_s2" }, Selected(page));

        page.SearchText = "harbor dusk";
        Assert.True(group.CharacterInMod);
        group.CharacterInMod = false;

        Assert.Equal(new[] { "marisol", "marisol_s2" }, Selected(page));
        Assert.Equal(new[] { "marisol", "marisol_s2" }, Checked(group));
        Assert.False(group.CharacterInMod);
        // the hidden rows still checked are still counted
        Assert.Equal(Remold.App.Strings.PickTabCharactersCount(2), page.CharactersTabHeader);

        page.SearchText = "";
        Assert.Null(group.CharacterInMod);
    }

    [Fact]
    public async Task With_no_search_or_a_group_name_search_the_group_box_takes_every_row()
    {
        using var settings = new SettingsSnapshot();
        using var temp = new TempGame();
        var (page, group, _) = await OpenAsync(temp.At("group-box-all"));

        page.SearchText = "marisol";
        group.CharacterInMod = true;
        Assert.Equal(new[] { "marisol", "marisol_s1", "marisol_s2" }, Selected(page));

        page.SearchText = "";
        group.CharacterInMod = false;
        Assert.Empty(Selected(page));
        Assert.Empty(Checked(group));
    }

    [Fact]
    public async Task A_one_outfit_group_keeps_its_one_line_checkbox_under_a_search()
    {
        using var settings = new SettingsSnapshot();
        using var temp = new TempGame();
        var (page, _, single) = await OpenAsync(temp.At("group-box-single"));

        page.SearchText = "harbor";
        Assert.Contains(single, page.Characters);
        Assert.True(single.ShowSubjectBox);
        Assert.False(single.ShowCharacterBox);
        single.SubjectInMod = true;

        Assert.Equal(new[] { "thessaly_s1" }, Selected(page));
        Assert.True(single.SubjectInMod);
    }
}
