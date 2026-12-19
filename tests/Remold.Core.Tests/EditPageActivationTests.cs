using Remold.App;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Remold.App.ViewModels;
using Remold.App.ViewModels.EditPage;
using Remold.Core.Blender;
using Remold.Core.Model;
using Remold.Core.Project;
using Remold.Core.Tests.Support;
using Remold.Core.Workbench;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>
/// The window's half of the ② Edit page: which session it is holding, and when it is handed one.
///
/// <para>The page holds the SESSION rather than the document, so it cannot see a project open, close or
/// convert on its own — every one of those is the window handing it the new one. What each test asserts is
/// the page's own tree, since a page pointed at nothing draws nothing and a page pointed at intent draws a
/// row per subject in it.</para>
/// </summary>
[Collection("Dispatcher")]
public class EditPageActivationTests
{
    private const string Character = "Vesna", Outfit = "VesnaSSR01", Mesh = "c_vesna01_body_lod0";

    /// <summary>The line an image editor's save that landed says, whichever picture, edit and map it names.</summary>
    private static System.Text.RegularExpressions.Regex SavedPicture => CatalogShape.Of(
        Strings.PictureSavedTo(CatalogShape.Any, CatalogShape.Any, CatalogShape.Any));

    private static TargetPart Part => new() { Subject = Character, Outfit = Outfit, RendererSlot = Mesh };

    private static SubjectModel WarmModel() => new(Character, Outfit, SubjectSource.Prefab,
        new[] { new SubjectPart("body", Mesh, "body-address", Array.Empty<SubjectMaterial>()) },
        Skeleton: null, Problems: Array.Empty<string>());

    [Fact]
    public void Material_evidence_is_shared_within_one_install_and_replaced_with_the_install()
    {
        using var firstRoot = new TempGame();
        using var secondRoot = new TempGame();
        var firstVfs = TestVfs.Create(firstRoot.At("first"),
            Array.Empty<(string Address, string OwnerBundle)>(), null,
            ("first.bundle", new string('1', 32)));
        var secondVfs = TestVfs.Create(secondRoot.At("second"),
            Array.Empty<(string Address, string OwnerBundle)>(), null,
            ("second.bundle", new string('2', 32)));
        var vm = new MainWindowViewModel(startLoad: false);

        var first = vm.MaterialEvidenceFor(firstVfs);

        Assert.Same(first, vm.MaterialEvidenceFor(firstVfs));
        Assert.NotSame(first, vm.MaterialEvidenceFor(secondVfs));
        Assert.Same(vm.MaterialEvidenceFor(secondVfs), vm.MaterialEvidenceFor(secondVfs));
    }

    private sealed class ImmediateProgress : IProgress<string>
    {
        public string Value { get; private set; } = "";
        public void Report(string value) => Value = value;
    }

    private static (CharacterVm Character, OutfitVm Outfit) PickRows()
    {
        var outfit = new Outfit(1, Outfit, OutfitKind.Alt);
        var character = new Character(1, Character, "Vesna", 1, 1, new List<Outfit> { outfit });
        var vm = new CharacterVm(character, (_, _) => { }, (_, _) => { });
        vm.Populate(new[] { (outfit, (IEnumerable<string>)new[] { "body" }) });
        return (vm, Assert.Single(vm.Outfits));
    }

    private static AuthoredEditSession AuthorPart(MainWindowViewModel vm)
    {
        var session = vm.ProjectDocument.Session!;
        session.EnsurePartSlots(Part, part => new LegacyResolvedPart(part,
            new GameAssetRef { GameBuild = "26109", LogicalBundle = "vesna", PathId = 1, Name = Mesh },
            new GameAssetRef { GameBuild = "26109", LogicalBundle = "vesna", PathId = 2, Name = Mesh },
            Array.Empty<LegacyResolvedMaterial>()));
        session.CreateEdit(Part);
        return session;
    }

    /// <summary>Stepping onto ② Edit points the page at the open project's intent. The step is where the
    /// modder arrives from Pick, and a page still holding the previous project's session would be showing
    /// another mod's rows.</summary>
    [Fact]
    public void SteppingOntoEditPointsThePageAtTheOpenProject()
    {
        var vm = new MainWindowViewModel(startLoad: false);
        AuthorPart(vm);

        vm.SelectedStep = WorkflowStep.Edit;

        var subject = Assert.Single(vm.EditPage.Nodes);
        Assert.Equal(Character, subject.Subject);
        Assert.Equal(Outfit, subject.Outfit);
        Assert.True(vm.EditPage.HasNodes);
    }

    /// <summary>The step list clearing its selection (a Ctrl+click on the selected step) leaves the step where
    /// it was and tells the list the current step again; selecting that step afterwards enters it again,
    /// while selecting it with no clear in between does not.</summary>
    [Fact]
    public void ClearingTheStepListReassertsTheStepAndReselectingItEntersItAgain()
    {
        var vm = new MainWindowViewModel(startLoad: false);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.SelectedStepItem = null!;

        Assert.Equal(WorkflowStep.Pick, vm.SelectedStep);
        Assert.Equal(WorkflowStep.Pick, vm.SelectedStepItem.Step);
        Assert.Contains(nameof(MainWindowViewModel.SelectedStepItem), changed);

        // the Pick step's enter path redraws the tab headers
        changed.Clear();
        vm.SelectedStepItem = vm.Steps[(int)WorkflowStep.Pick];
        Assert.Contains(nameof(MainWindowViewModel.CharactersTabHeader), changed);

        changed.Clear();
        vm.SelectedStepItem = vm.Steps[(int)WorkflowStep.Pick];
        Assert.DoesNotContain(nameof(MainWindowViewModel.CharactersTabHeader), changed);
    }

    /// <summary>A page verb on a mod that has NEVER been saved. The autosave is the app's other route to a
    /// republished projection, and it returns before it gets there while there is no folder to write into —
    /// so without a regeneration of its own the change would be in the model and in nothing every other pane
    /// reads.</summary>
    [Fact]
    public void ASessionMutationOnAModWithNoFolderRedrawsWithoutAProjection()
    {
        using var settings = new SettingsSnapshot();
        var vm = new MainWindowViewModel(startLoad: false);
        var session = AuthorPart(vm);
        vm.SelectedStep = WorkflowStep.Edit;
        Assert.Null(session.Snapshot().RootDir);

        string hide = session.CreateHideEdit(Part);
        session.PlaceEdit(hide);

        Assert.Contains(hide, session.Snapshot().Always);
        Assert.Equal(EditDefinitionKind.Hide, session.Snapshot().EditDefinitions
            .Single(edit => edit.Id == hide).Kind);
        Assert.Contains(Assert.Single(vm.EditPage.Nodes).Children.Single(node => node.IsPart)
            .Children, node => node.IsHideEdit);
    }

    /// <summary>A refused open is an ordinary outcome — a mod on the older format with no game files to
    /// convert it against says so and stays shut — so the line the open put up has to come back down. Left
    /// standing, "Opening…" describes work that stopped, on a page still showing the mod that was already
    /// open.</summary>
    [Fact]
    public async Task A_refused_open_settles_the_status_line_it_put_up()
    {
        using var temp = new TempGame();
        string dir = temp.At("older-format");
        new ModProject { RootDir = dir, Info = { Name = "Older" } }.Save();
        var vm = new MainWindowViewModel(startLoad: false, pageDispatch: work => work());
        var before = vm.ProjectDocument;

        Assert.False(await vm.OpenModAsync(dir));

        Assert.Equal("", vm.EditPage.Status);
        Assert.Same(before, vm.ProjectDocument);   // the workspace is exactly as it was
    }

    /// <summary>Whether the tree has drawn a part row yet, read from OUTSIDE the redraw that fills it.
    ///
    /// <para>These tests hand the window a dispatch that runs where it is called, so the redraw the warm
    /// fires runs on that worker: a wait that walks the rows can walk them mid-refill and throw. In the app
    /// the same redraws are marshalled to the UI thread, where the walk is — so the catch is the harness's,
    /// and it answers "not yet", which is what a half-filled tree is.</para></summary>
    private static bool HasPartRow(MainWindowViewModel vm)
    {
        try { return vm.EditPage.Nodes.SelectMany(node => node.Children).Any(node => node.IsPart); }
        catch (InvalidOperationException) { return false; }
    }

    [Fact]
    public async Task Adding_a_cold_subject_reads_its_install_parts_without_reopening()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var vm = new MainWindowViewModel(startLoad: false, subjectModelWarm: (_, _) =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return WarmModel();
        }, pageDispatch: work => work());
        vm.SelectedStep = WorkflowStep.Edit;
        var rows = PickRows();

        vm.AddSubject(rows.Character, rows.Outfit);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal("0 parts", Assert.Single(vm.EditPage.Nodes).Detail);
        var status = new ImmediateProgress();
        await vm.OpenSubjectInBlenderAsync(Character, Outfit, status);
        Assert.Equal(GameFilesGate.SubjectReading, status.Value);

        release.Set();
        for (int i = 0; i < 200 && !HasPartRow(vm); i++) await Task.Delay(5);

        var part = Assert.Single(Assert.Single(vm.EditPage.Nodes).Children, node => node.IsPart);
        Assert.Equal("body", part.Title);
    }

    [Fact]
    public async Task One_memo_warm_redraws_Edit_and_Build_part_names()
    {
        var vm = new MainWindowViewModel(startLoad: false, pageDispatch: work => work());
        AuthorPart(vm);
        vm.SelectedStep = WorkflowStep.Edit;
        vm.BuildPage.Enter();
        Assert.Equal(Mesh, Assert.Single(Assert.Single(vm.EditPage.Nodes).Children, node => node.IsPart).Title);
        Assert.Equal(Mesh, Assert.Single(Assert.Single(vm.BuildPage.Subjects).Parts).Label);

        vm.SubjectModels.GetOrBuild(Character, Outfit, WarmModel);
        vm.SubjectModelWarmCompleted();
        // The Edit redraw ran inline; the Build redraw rides the plan the warm started, which lands on a
        // worker. A plan asked for here supersedes it and is applied before this returns, so the rows
        // below are read after the last redraw rather than beside it.
        await vm.BuildPage.ReplanAsync();

        Assert.Equal("body", Assert.Single(Assert.Single(vm.EditPage.Nodes).Children, node => node.IsPart).Title);
        Assert.Equal("body", Assert.Single(Assert.Single(vm.BuildPage.Subjects).Parts).Label);
    }

    // ---- what a card's picture resolves to, through the REAL shell ----
    //
    // A replacement's own output slot is not one shape. Asked what to draw it answers three different
    // things, and the window's loader answered null to all of them until it read the binding: the card then
    // said "No preview" on every map of a fresh replacement, which is every map it has until the modder
    // paints one. These pin the resolution through the window's own loader rather than through a fake.

    private static SubjectModel MappedModel() => new(Character, GoldenOutfit, SubjectSource.Prefab,
        new[]
        {
            new SubjectPart("body", GoldenBody.RendererSlot, "body-address", new[]
            {
                new SubjectMaterial("body_material", 74001, "cab", new[]
                {
                    new SubjectMap("_BaseMap", "body_base", "characters/vesna_ssr01_textures", 81001),
                    new SubjectMap("_BumpMap", "body_normal", "characters/vesna_ssr01_textures", 81003),
                    new SubjectMap("_RampMap", "body_ramp", "characters/vesna_ssr01_textures", 81002),
                    new SubjectMap("_DetailAlbedo", "body_detail", "characters/vesna_ssr01_textures", 81004),
                    new SubjectMap("_DetailMask", "body_detail_mask", "characters/vesna_ssr01_textures", 81005),
                }),
            }),
        },
        Skeleton: null, Problems: Array.Empty<string>());

    private static LegacyResolvedPart MappedResolved(TargetPart part) => new(
        part, Asset(70001, part.RendererSlot), Asset(72001, "body_mesh"),
        new[]
        {
            new LegacyResolvedMaterial(0, "body_material", Asset(74001, "body_material"), new[]
            {
                new LegacyResolvedTexture(TargetInputKind.BaseColor, "textures", "body_base", 81001,
                    Asset(81001, "body_base"), "_BaseMap"),
                new LegacyResolvedTexture(TargetInputKind.Normal, "textures", "body_normal", 81003,
                    Asset(81003, "body_normal"), "_BumpMap"),
                new LegacyResolvedTexture(TargetInputKind.Ramp, "textures", "body_ramp", 81002,
                    Asset(81002, "body_ramp"), "_RampMap"),
                new LegacyResolvedTexture(TargetInputKind.Texture, "textures", "body_detail", 81004,
                    Asset(81004, "body_detail"), "_DetailAlbedo"),
                new LegacyResolvedTexture(TargetInputKind.Texture, "textures", "body_detail_mask", 81005,
                    Asset(81005, "body_detail_mask"), "_DetailMask"),
            }),
        }, MaterialIndexCounts: new[] { 3 });

    private static TargetPart GoldenBody => AuthoredEditFixtures.Body;
    private static string GoldenOutfit => GoldenBody.Outfit;

    /// <summary>The window with one pinned project OPEN — through its own open path, so the page and the
    /// loader are pointed at it the way the app points them — and an install that can name the body's
    /// material and its three maps.</summary>
    private static async Task<(MainWindowViewModel Window, AuthoredEditSession Session)> MappedWindowAsync(
        string root, AuthoredProject project)
    {
        Directory.CreateDirectory(root);
        AuthoredProjectSerializer.Save(project, ModProject.ManifestPathFor(root));
        var vm = new MainWindowViewModel(startLoad: false, pageDispatch: work => work());
        Assert.True(await vm.OpenModAsync(root));
        vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, MappedModel);
        return (vm, vm.ProjectDocument.Session!);
    }

    /// <summary>An output that keeps the carrier's value draws the part's ORIGINAL map. The shell names that
    /// map, which is what the card stands on and what its thumbnail is read from; before the loader read the
    /// binding, every such card had no name and no picture.</summary>
    [Fact]
    public async Task An_inherited_carrier_output_resolves_to_the_installed_map()
    {
        using var settings = new SettingsSnapshot();
        string root = Path.Combine(Path.GetTempPath(), "remold-inherited-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (vm, session) = await MappedWindowAsync(root, AuthoredEditFixtures.WithOwnedSlots());
            session.EnsurePartSlots(GoldenBody, MappedResolved);
            session.RecordReplacementOutputs("edit-long", 1);
            var inherited = session.Slots("edit-long").Single(state =>
                state.Slot.Domain == TargetSlotDomain.EditOutput
                && state.Slot.SubmeshIndex == 0 && state.Slot.Input == TargetInputKind.Normal);
            Assert.Equal(BindingKind.InheritedLiveCarrier, inherited.Binding.Kind);

            string? named = ((IEditPageShell)vm).GameTextureName(new EditSlotRef(
                new EditRef(GoldenBody, "edit-long", "Long body"), inherited.Slot.Id,
                inherited.Slot.Input, inherited.Slot.Domain, inherited.Slot.MaterialSlotIndex, null, null,
                inherited.Binding.Kind, null, GameMaterialSlotIndex: 0,
                ShaderProperty: inherited.Slot.ShaderProperty));

            Assert.Equal("body_normal", named);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    /// <summary>An output answered by a SOURCE slot draws what that slot draws. Naming the part's game ramp
    /// slot — the recorded keep-the-original answer — resolves to the original ramp.</summary>
    [Fact]
    public async Task A_source_slot_output_naming_a_game_slot_resolves_through_it()
    {
        using var settings = new SettingsSnapshot();
        string root = Path.Combine(Path.GetTempPath(), "remold-sourceramp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (vm, session) = await MappedWindowAsync(root, AuthoredEditFixtures.WithOwnedSlots());
            session.EnsurePartSlots(GoldenBody, MappedResolved);
            session.RecordReplacementOutputs("edit-long", 1);
            var output = session.Slots("edit-long").Single(state =>
                state.Slot.Domain == TargetSlotDomain.EditOutput
                && state.Slot.SubmeshIndex == 0 && state.Slot.Input == TargetInputKind.Ramp);
            string gameRamp = session.GameRampSlot(GoldenBody, 0);
            session.ChooseSourceSlot("edit-long", output.Slot.Id, gameRamp);

            string? named = ((IEditPageShell)vm).GameTextureName(new EditSlotRef(
                new EditRef(GoldenBody, "edit-long", "Long body"), output.Slot.Id, output.Slot.Input,
                output.Slot.Domain, output.Slot.MaterialSlotIndex, null, null,
                BindingKind.SourceSlot, new EditSlotSource(null, gameRamp), GameMaterialSlotIndex: 0,
                ShaderProperty: output.Slot.ShaderProperty));

            Assert.Equal("body_ramp", named);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Ordinary_texture_lookup_uses_the_exact_shader_property()
    {
        using var settings = new SettingsSnapshot();
        string root = Path.Combine(Path.GetTempPath(), "remold-property-map-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (vm, _) = await MappedWindowAsync(root, AuthoredEditFixtures.Saved());
            var edit = new EditRef(GoldenBody, "edit-long", "Long body");
            var detail = new EditSlotRef(edit, "detail", TargetInputKind.Texture,
                TargetSlotDomain.Game, 0, "body_material", null,
                ShaderProperty: "_DetailAlbedo");
            var mask = detail with { SlotId = "mask", ShaderProperty = "_DetailMask" };

            Assert.Equal("body_detail", ((IEditPageShell)vm).GameTextureName(detail));
            Assert.Equal("body_detail_mask", ((IEditPageShell)vm).GameTextureName(mask));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    /// <summary>A source answer that lands on the mod's own file draws THAT file. The loader answers with a
    /// picture rather than with nothing, which is what a card reading "No preview" over a picture the modder
    /// bound was.</summary>
    [Fact]
    public async Task A_source_slot_output_naming_an_authored_file_reads_that_file()
    {
        using var settings = new SettingsSnapshot();
        string root = Path.Combine(Path.GetTempPath(), "remold-sourcefile-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (vm, session) = await MappedWindowAsync(root, AuthoredEditFixtures.WithOwnedSlots());
            Directory.CreateDirectory(Path.Combine(root, "textures"));
            File.WriteAllBytes(Path.Combine(root, "textures", "skin.png"), new byte[] { 1, 2, 3 });
            var borrowing = session.Slots("edit-long").Single(state =>
                state.Slot.Id == "slot-owned-2");
            Assert.Equal(BindingKind.SourceSlot, borrowing.Binding.Kind);

            var preview = await ((IEditPageShell)vm).LoadMapPreviewAsync(new EditSlotRef(
                new EditRef(GoldenBody, "edit-long", "Long body"), borrowing.Slot.Id, borrowing.Slot.Input,
                borrowing.Slot.Domain, borrowing.Slot.MaterialSlotIndex, null, null,
                BindingKind.SourceSlot,
                new EditSlotSource("edit-long", borrowing.Binding.SourceSlot!.SlotId),
                GameMaterialSlotIndex: 0));

            // A slot the loader cannot resolve answers null outright; this one answered with the file.
            Assert.NotNull(preview);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    // ---- the shared-stock capability boundary, through the window's own shell ----
    //
    // The build rebinds a stock texture by its resource identity, so a picture bound at one material
    // position lands on every position of the item that draws that texture — a second position of the SAME
    // part included. What counts as shared is therefore counted here, off the subject model, which is why
    // these drive the real shell rather than a number a fake handed back.

    private const string MapBundle = "characters/vesna_ssr01_textures";

    /// <summary>One material position binding one base map, pinned by the path id the build rebinds on.</summary>
    private static SubjectMaterial Position(string name, long materialPathId, long texturePathId) =>
        new(name, materialPathId, "cab",
            new[] { new SubjectMap("_BaseMap", "tex" + texturePathId, MapBundle, texturePathId) });

    private static SubjectPart InstallPart(TargetPart part, params SubjectMaterial[] positions) =>
        new(part.RendererSlot, part.RendererSlot, part.RendererSlot + "-address", positions);

    private static SubjectModel Install(params SubjectPart[] parts) =>
        new(Character, GoldenOutfit, SubjectSource.Prefab, parts, Skeleton: null,
            Problems: Array.Empty<string>());

    /// <summary>One texture (81001) drawn at BOTH of one part's material positions — the shape the
    /// count-the-parts gate read as private, since it is one part.</summary>
    private static SubjectModel TwoPositionsOfOnePart() => Install(InstallPart(GoldenBody,
        Position("body_material", 74001, 81001), Position("body_material_1", 74002, 81001)));

    /// <summary>The same texture drawn by two different parts.</summary>
    private static SubjectModel TwoParts() => Install(
        InstallPart(GoldenBody, Position("body_material", 74001, 81001)),
        InstallPart(AuthoredEditFixtures.Hair, Position("hair_material", 74003, 81001)));

    /// <summary>The same texture at three position-grain uses, for the consent ceiling.</summary>
    private static SubjectModel ThreePlaces() => Install(
        InstallPart(GoldenBody, Position("body_material", 74001, 81001),
            Position("body_material_1", 74002, 81001)),
        InstallPart(AuthoredEditFixtures.Hair, Position("hair_material", 74003, 81001)));

    /// <summary>One use of 81001 anywhere on the item.</summary>
    private static SubjectModel OneUse() => Install(InstallPart(GoldenBody,
        Position("body_material", 74001, 81001), Position("body_material_1", 74002, 81002)));

    private static GameAssetRef Asset(long pathId, string name) => new()
    {
        GameBuild = "26109", LogicalBundle = "characters/vesna_ssr01", PathId = pathId, Name = name,
    };

    /// <summary>What the install hands back for the body: two material positions, each with a base colour,
    /// so the project holds a slot at each of the positions the models above bind.</summary>
    private static LegacyResolvedPart InstalledBody(TargetPart part) => new(
        part, Asset(70001, part.RendererSlot), Asset(72001, "body_mesh"),
        new[]
        {
            new LegacyResolvedMaterial(0, "body_material", Asset(74001, "body_material"), new[]
            {
                new LegacyResolvedTexture(TargetInputKind.BaseColor, "characters/vesna_ssr01_textures",
                    "tex81001", null, Asset(81001, "tex81001")),
            }),
            new LegacyResolvedMaterial(1, "body_material_1", Asset(74002, "body_material_1"), new[]
            {
                new LegacyResolvedTexture(TargetInputKind.BaseColor, "characters/vesna_ssr01_textures",
                    "tex81001", null, Asset(81001, "tex81001")),
            }),
        },
        MaterialIndexCounts: new[] { 1, 1 });

    /// <summary>The mod these tests open. Its folder is NAMED for it, so the app's own rename-the-folder-to-
    /// match-the-name autosave has nothing to do and the root the test writes into stays the root.</summary>
    private const string BoundaryModName = "shared stock probe";

    /// <summary>A mod open on the body part with one edit on it, and nothing read for the subject yet.</summary>
    /// <param name="warm">What the install answers for a subject's model. Null hands the window NO warm
    /// delegate, which is the production shape — the models come from the scan itself, and a machine with a
    /// game spends the whole of its first scan, and of every rescan, in exactly that state.</param>
    /// <param name="scanning">Whether the app is still reading the game. True is the app's own starting
    /// value; false is a finished app, where a subject with no model is one the read never attempted or
    /// ended without.</param>
    private static async Task<MainWindowViewModel> BoundaryWindowAsync(string root,
        Func<string, string, SubjectModel?>? warm = null, bool scanning = true, bool createEdit = true)
    {
        Directory.CreateDirectory(root);
        // The slots and the edit are in the project BEFORE the open, so the page is drawn once, from the
        // whole thing, rather than racing the autosave a mutation after the open would fire.
        var authored = new AuthoredEditSession(AuthoredEditFixtures.SlotsOnly());
        authored.EnsurePartSlots(GoldenBody, InstalledBody);
        if (createEdit) authored.CreateEdit(GoldenBody);
        var project = authored.Snapshot();
        project.Info.Name = BoundaryModName;
        AuthoredProjectSerializer.Save(project, ModProject.ManifestPathFor(root));
        var vm = new MainWindowViewModel(startLoad: false, subjectModelWarm: warm,
            pageDispatch: work => work()) { IsScanning = scanning };
        Assert.True(await vm.OpenModAsync(root));
        vm.SelectedStep = WorkflowStep.Edit;
        return vm;
    }

    /// <summary>The edit's base-colour card at the part's first material position, as the page drew it.
    ///
    /// <para>Waited for, and read in ONE attempt that either finds the card or does not: a redraw empties the
    /// rows before it refills them, and these tests hand the window a dispatch that runs where it is called,
    /// so a redraw the open's own background work fires runs on that worker — between two reads of the tree
    /// as easily as before either. In the app those redraws are marshalled to the UI thread, where the read
    /// is, so the retry is the harness's own and nothing it hides can happen there.</para></summary>
    private static async Task<EditMapCardVm> BaseColorCardAsync(MainWindowViewModel vm)
    {
        for (int i = 0; i < 200; i++)
        {
            if (BaseColorCardOrNull(vm) is { } drawn) return drawn;
            await Task.Delay(5);
        }
        return BaseColorCardOrNull(vm)
            ?? throw new InvalidOperationException("the page never drew the body's base-colour card");
    }

    private static EditMapCardVm? BaseColorCardOrNull(MainWindowViewModel vm)
    {
        try
        {
            var part = vm.EditPage.Nodes.FirstOrDefault()?.Children
                .FirstOrDefault(node => node.IsPart && node.Part!.SameAs(GoldenBody));
            return (part?.Children.FirstOrDefault()?.MapGroups ?? part?.MapGroups)?
                .SelectMany(group => group.Cards)
                .FirstOrDefault(card => card.Slot.Input == TargetInputKind.BaseColor
                    && card.Slot.MaterialSlotIndex == 0);
        }
        // A redraw is refilling the rows. A list read mid-mutation fails either way: the enumerator sees
        // the version change, or an index it just checked is gone by the time it is read.
        catch (InvalidOperationException) { return null; }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>The card as the page redrew it once this install's read of the subject ended without a
    /// model. The cache records that answer first and the redraw follows on the read's own thread, so the
    /// record alone is not the page: a card taken between the two still says the read is coming.</summary>
    private static async Task<EditMapCardVm> UnreadableCardAsync(MainWindowViewModel vm)
    {
        for (int i = 0; i < 400; i++)
        {
            if (vm.SubjectModels.IsUnreadable(Character, GoldenOutfit)
                && BaseColorCardOrNull(vm) is { Sharing: EditTextureSharing.Unreadable } drawn)
                return drawn;
            await Task.Delay(5);
        }
        Assert.True(vm.SubjectModels.IsUnreadable(Character, GoldenOutfit), "the read never ended");
        var card = await BaseColorCardAsync(vm);
        Assert.Equal(EditTextureSharing.Unreadable, card.Sharing);
        return card;
    }

    private static EditSlotRef BareSlot(AuthoredEditSession session, TargetInputKind input)
    {
        var state = session.Snapshot().TargetSlots.First(slot => slot.Part.SameAs(GoldenBody)
            && slot.Domain == TargetSlotDomain.Game && slot.Input == input
            && (slot.MaterialSlotIndex ?? slot.SubmeshIndex) == 0);
        return new EditSlotRef(new EditRef(GoldenBody, "", ""), "", state.Input, state.Domain,
            state.MaterialSlotIndex, state.Material?.Name, null, ShaderProperty: state.ShaderProperty);
    }

    private static async Task AssertAllPictureGesturesRefusedAsync(MainWindowViewModel vm, string root,
        string expected)
    {
        var card = await BaseColorCardAsync(vm);
        string png = TestImages.WritePng(Path.Combine(root, "in", "boundary.png"));
        var status = new ImmediateProgress();

        Assert.True(vm.EditPage.CanAcceptDrop(card));
        // a map a mesh samples keeps its UV button while the button is off, with the reason as its hover line
        Assert.True(card.ShowsUvGuide);
        Assert.False(card.CanOpenUvGuide);
        Assert.Equal(expected, card.UvHint);
        await vm.EditPage.HandleDropAsync(new[] { png }, card);
        Assert.Equal(expected, vm.EditPage.Status);

        Assert.Null(await ((IEditPageShell)vm).AcceptDroppedPictureAsync(card.Slot, png, status,
            confirmed: true));
        Assert.Equal(expected, status.Value);
        Assert.False((await ((IEditPageShell)vm).OpenPictureAsync(card.Slot, status)).Launched);
        Assert.Equal(expected, status.Value);

        var session = vm.ProjectDocument.Session!;
        var transport = ProjectAssetIngress.Begin(session.Snapshot(),
            card.Slot.Edit.EditDefinitionId, card.Slot.SlotId, png);
        var ingress = new MainWindowViewModel.PictureIngress(card.Slot, session, transport, "boundary",
            null);
        vm.PublishPictureReturn(ingress, status);
        Assert.Equal(MainWindowViewModel.PictureSaveGateRefusal(card.Slot, expected), status.Value);
        Assert.DoesNotContain(session.Snapshot().ProjectAssets,
            asset => asset.Kind == ProjectAssetKind.Picture);
    }

    private static async Task<T> InTempMod<T>(string name, Func<string, Task<T>> work)
    {
        string parent = Path.Combine(Path.GetTempPath(), name + Guid.NewGuid().ToString("N"));
        try { return await work(Path.Combine(parent, ModNaming.Slug(BoundaryModName))); }
        finally { try { Directory.Delete(parent, recursive: true); } catch { } }
    }

    [Fact]
    public void The_bare_part_uv_route_never_looks_up_its_empty_edit_id()
    {
        using var temp = new TempGame();
        var project = new AuthoredProject { RootDir = temp.Root };
        var slot = new EditSlotRef(new EditRef(GoldenBody, "", ""), "",
            TargetInputKind.BaseColor, TargetSlotDomain.Game, 3, "body_material", null);

        var route = MainWindowViewModel.UvGuideRouteFor(slot,
            new AuthoredEditSession(project), project);

        Assert.Equal(3, route.Submesh);
        Assert.Null(route.ModdedGlb);
        Assert.Null(route.MissingGeometry);
    }

    [Fact]
    public void The_OpenUvGuide_route_for_a_ProjectAsset_output_uses_its_picture_and_edit_glb()
    {
        using var temp = new TempGame();
        var project = AuthoredEditFixtures.Golden();
        project.RootDir = temp.Root;
        string mesh = Path.Combine(temp.Root, "meshes", "long.glb");
        Directory.CreateDirectory(Path.GetDirectoryName(mesh)!);
        File.WriteAllBytes(mesh, new byte[] { 1, 2, 3 });
        string picture = TestImages.WritePng(Path.Combine(temp.Root, "textures", "effect.png"), 37, 19);
        project.ProjectAssets.Add(new ProjectAsset
        {
            Id = "guide-picture", Kind = ProjectAssetKind.Picture, Label = "Effect",
            File = Path.GetRelativePath(temp.Root, picture),
        });
        var session = new AuthoredEditSession(project);
        session.EnsurePartSlots(GoldenBody, InstalledBody);
        session.RecordReplacementOutputs("edit-long", 1);
        var output = session.Slots("edit-long").Single(state =>
            state.Slot.Domain == TargetSlotDomain.EditOutput
            && state.Slot.Input == TargetInputKind.BaseColor);
        session.ChooseProjectAsset("edit-long", output.Slot.Id, "guide-picture");
        output = session.Slots("edit-long").Single(state => state.Slot.Id == output.Slot.Id);
        var slot = new EditSlotRef(new EditRef(GoldenBody, "edit-long", "Long body"), output.Slot.Id,
            output.Slot.Input, output.Slot.Domain, output.Slot.MaterialSlotIndex, null,
            output.ProjectAsset!.File, output.Binding.Kind, GameMaterialSlotIndex: 0,
            SubmeshIndex: output.Slot.SubmeshIndex);

        var route = MainWindowViewModel.UvGuideRouteFor(slot, session, session.Snapshot());

        Assert.Equal(0, route.Submesh);
        Assert.Equal(mesh, route.ModdedGlb);
        Assert.Null(route.MissingGeometry);
        Assert.Equal("effect.png", route.ReplacementName);
        Assert.Equal("effect.png", route.GuideSource);
        Assert.Equal((37, 19), route.CanvasSize);
    }

    /// <summary>A texture ONE part draws at TWO of its material positions is shared. The build binds a
    /// picture by the texture's identity, so an edit made at position 0 repaints position 1 too — the card
    /// promised one map and delivered two, with nothing on screen saying so.</summary>
    [Fact]
    public async Task A_texture_two_of_one_parts_positions_draw_is_shared_at_position_grain()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-uses-onepart-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, TwoPositionsOfOnePart);
            vm.EditPage.Rebuild();
            var card = await BaseColorCardAsync(vm);

            // Two positions bind 81001 in the fixture above; the old gate counted the one PART and let it by.
            Assert.Equal(2, ((IEditPageShell)vm).TextureUses(card.Slot));
            Assert.Equal(EditTextureSharing.Shared, card.Sharing);
            Assert.Equal(2, card.SharingUses);
            Assert.True(card.CanOpen);
            Assert.True(vm.EditPage.CanAcceptDrop(card));
            return 0;
        });
    }

    /// <summary>The same texture drawn by two different parts: the boundary's original case, unchanged.</summary>
    [Fact]
    public async Task A_texture_two_parts_draw_is_shared_and_actionable_with_consent()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-uses-twoparts-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, TwoParts);
            vm.EditPage.Rebuild();
            var card = await BaseColorCardAsync(vm);

            Assert.Equal(2, ((IEditPageShell)vm).TextureUses(card.Slot));
            Assert.Equal(EditTextureSharing.Shared, card.Sharing);
            Assert.True(vm.EditPage.CanAcceptDrop(card));
            return 0;
        });
    }

    /// <summary>A texture with ONE use on the item is one exact place, and the picture lands: the boundary
    /// is drawn at sharing rather than at stock textures, and the publish route agrees with the card.</summary>
    [Fact]
    public async Task A_texture_with_one_use_takes_the_picture_through_the_publish_route()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-uses-private-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            vm.EditPage.Rebuild();
            var card = await BaseColorCardAsync(vm);
            Assert.Equal(1, ((IEditPageShell)vm).TextureUses(card.Slot));
            Assert.Equal(EditTextureSharing.Private, card.Sharing);
            Assert.True(vm.EditPage.CanAcceptDrop(card));

            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));
            var status = new ImmediateProgress();
            var published = await ((IEditPageShell)vm).AcceptDroppedPictureAsync(card.Slot, png, status,
                confirmed: true);

            Assert.NotNull(published);
            return 0;
        });
    }

    private static EditDefinition AssertNewEdit(AuthoredEditSession session, AuthoredProject before)
    {
        var after = session.Snapshot();
        Assert.Equal(before.EditDefinitions.Count + 1, after.EditDefinitions.Count);
        if (before.EditDefinitions.Count > 0)
        {
            var old = Assert.Single(before.EditDefinitions);
            var kept = after.EditDefinitions.Single(candidate => candidate.Id == old.Id);
            Assert.Equal(old.Bindings.Select(binding => (binding.SlotId, binding.Kind)),
                kept.Bindings.Select(binding => (binding.SlotId, binding.Kind)));
            Assert.Equal(before.Always, after.Always);
        }
        return Assert.Single(after.EditDefinitions, edit => before.EditDefinitions.All(old => old.Id != edit.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_original_map_drop_mints_and_binds_in_one_session_change(bool existingEdit)
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-bare-drop-", async root =>
        {
            var vm = await BoundaryWindowAsync(root, createEdit: existingEdit);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            var session = vm.ProjectDocument.Session!;
            var before = session.Snapshot();
            var slot = BareSlot(session, TargetInputKind.BaseColor);
            Assert.Equal(existingEdit ? 1 : 0, before.EditDefinitions.Count);
            int changes = 0;
            session.Changed += (_, _) => changes++;
            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));

            var result = await ((IEditPageShell)vm).AcceptDroppedPictureAsync(slot, png,
                new ImmediateProgress(), confirmed: true);

            var edit = AssertNewEdit(session, before);
            Assert.Equal(1, changes);
            Assert.True(File.Exists(png));
            Assert.Equal(edit.Id, result!.Target!.Edit.EditDefinitionId);
            Assert.Equal(BindingKind.ProjectAsset, session.Slots(edit.Id).Single(state =>
                state.Slot.Id == result.Target.SlotId).Binding.Kind);
            return 0;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_original_map_picture_open_mints_nothing_until_its_first_save(bool existingEdit)
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-bare-open-", async root =>
        {
            var vm = await BoundaryWindowAsync(root, createEdit: existingEdit);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            var session = vm.ProjectDocument.Session!;
            var before = session.Snapshot();
            var slot = BareSlot(session, TargetInputKind.BaseColor);
            MainWindowViewModel.PictureIngress? ingress = null;
            vm.PictureIngressOpenedForTests = opened => ingress = opened;
            vm.LaunchImageEditorForTests = _ => true;
            vm.ExportGamePictureForTests = destination => TestImages.WritePng(destination);

            var status = new ImmediateProgress();
            var opened = await ((IEditPageShell)vm).OpenPictureAsync(slot, status);

            Assert.True(opened.Launched, status.Value);
            Assert.NotNull(ingress);
            Assert.Equal(before.EditDefinitions.Count, session.Snapshot().EditDefinitions.Count);
            int changes = 0;
            session.Changed += (_, _) => changes++;
            TestImages.WritePng(ingress!.Outbound, g: 77);
            vm.PublishPictureReturn(ingress, new ImmediateProgress());
            AssertNewEdit(session, before);
            Assert.Equal(1, changes);
            Assert.True(File.Exists(ingress.Outbound));

            TestImages.WritePng(ingress.Outbound, g: 88);
            vm.PublishPictureReturn(ingress, new ImmediateProgress());
            TestImages.WritePng(ingress.Outbound, g: 99);
            vm.PublishPictureReturn(ingress, new ImmediateProgress());

            string runDirectory = ingress.Folder;
            string slotDirectory = Directory.GetParent(runDirectory)!.FullName;
            Assert.Single(Directory.GetDirectories(slotDirectory));
            Assert.Equal(3, changes);
            AssertNewEdit(session, before);
            return 0;
        });
    }

    [Fact]
    public async Task A_stale_bare_drop_reports_its_first_edit_refusal_without_an_image_decode_wrapper()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-bare-drop-stale-", async root =>
        {
            var vm = await BoundaryWindowAsync(root, createEdit: false);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            var session = vm.ProjectDocument.Session!;
            var stale = BareSlot(session, TargetInputKind.BaseColor) with { ShaderProperty = "_RemovedMap" };
            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));
            var status = new ImmediateProgress();

            Assert.Null(await ((IEditPageShell)vm).AcceptDroppedPictureAsync(stale, png, status,
                confirmed: true));

            Assert.Equal(Strings.MapNotInGameFiles, status.Value);
            Assert.Empty(session.Snapshot().EditDefinitions);
            return 0;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_original_map_ramp_apply_mints_and_binds_in_one_session_change(bool existingEdit)
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-bare-ramp-", async root =>
        {
            var vm = await BoundaryWindowAsync(root, createEdit: existingEdit);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            var session = vm.ProjectDocument.Session!;
            var before = session.Snapshot();
            var slot = BareSlot(session, TargetInputKind.Ramp);
            int changes = 0;
            session.Changed += (_, _) => changes++;
            string ramp = Path.Combine(root, "in", "ramp.dds");
            Directory.CreateDirectory(Path.GetDirectoryName(ramp)!);
            File.WriteAllBytes(ramp, new byte[] { 1, 2, 3, 4 });

            var result = vm.PublishFirstEditAsset(session, slot, ramp, ProjectAssetKind.Ramp,
                "Ramp", ProjectAssetIngress.Binary, null);

            var edit = AssertNewEdit(session, before);
            Assert.Equal(1, changes);
            Assert.True(File.Exists(ramp));
            Assert.Equal(edit.Id, result.Target!.Edit.EditDefinitionId);
            Assert.Equal(BindingKind.ProjectAsset, session.Slots(edit.Id).Single(state =>
                state.Slot.Id == result.Target.SlotId).Binding.Kind);
            return 0;
        });
    }

    /// <summary>The first-edit route's confirmed flag never invents shared consent from the live read. It
    /// carries the card snapshot the dialog described; if that offer did not say Shared, a later shared live
    /// answer refuses. A matching shared offer proceeds.</summary>
    [Fact]
    public async Task A_confirmed_drop_grants_only_the_shared_consent_its_card_snapshot_offered()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-uses-race-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            var cold = await BaseColorCardAsync(vm);
            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));
            var status = new ImmediateProgress();

            Assert.Null(((IEditPageShell)vm).TextureUses(cold.Slot));
            Assert.Equal(EditTextureSharing.Unknown, cold.Sharing);
            Assert.False(cold.CanOpen);
            Assert.True(vm.EditPage.CanAcceptDrop(cold));
            Assert.Equal(GameFilesGate.SubjectReading, cold.DropHint);
            Assert.Null(await ((IEditPageShell)vm).AcceptDroppedPictureAsync(cold.Slot, png, status,
                confirmed: true));
            Assert.Equal(GameFilesGate.SubjectReading, status.Value);

            // The read lands between the question and bind. The cold card did not offer shared consent, so
            // confirmed alone cannot bless the live shared answer.
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, TwoPositionsOfOnePart);

            Assert.Null(await ((IEditPageShell)vm).AcceptDroppedPictureAsync(cold.Slot, png, status,
                confirmed: true, offered: new EditTextureSharingOffer(cold.Sharing, cold.SharingUses)));
            Assert.Equal(EditMapCardVm.SharedConsentRequired(2), status.Value);
            Assert.False((await ((IEditPageShell)vm).OpenPictureAsync(cold.Slot, status,
                confirmed: true, offered: new EditTextureSharingOffer(cold.Sharing, cold.SharingUses))).Launched);
            Assert.Equal(EditMapCardVm.SharedConsentRequired(2), status.Value);
            Assert.DoesNotContain(vm.ProjectDocument.Session!.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);

            vm.EditPage.Rebuild();
            var shared = await BaseColorCardAsync(vm);
            Assert.Equal(EditTextureSharing.Shared, shared.Sharing);
            vm.SubjectModels.Clear();
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, ThreePlaces);
            Assert.Null(await ((IEditPageShell)vm).AcceptDroppedPictureAsync(shared.Slot, png, status,
                confirmed: true, offered: new EditTextureSharingOffer(shared.Sharing, shared.SharingUses)));
            Assert.Equal(EditMapCardVm.SharedConsentRequired(3), status.Value);
            Assert.False((await ((IEditPageShell)vm).OpenPictureAsync(shared.Slot, status,
                confirmed: true, offered: new EditTextureSharingOffer(shared.Sharing, shared.SharingUses))).Launched);
            Assert.Equal(EditMapCardVm.SharedConsentRequired(3), status.Value);

            vm.EditPage.Rebuild();
            shared = await BaseColorCardAsync(vm);
            Assert.NotNull(await ((IEditPageShell)vm).AcceptDroppedPictureAsync(shared.Slot, png, status,
                confirmed: true, offered: new EditTextureSharingOffer(shared.Sharing, shared.SharingUses)));
            Assert.Contains(vm.ProjectDocument.Session!.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);
            return 0;
        });
    }

    /// <summary>The app's own scan is one of the states with no answer. The tree turns interactive at the
    /// end of the load's first phase and the forward view lands in the second, so on a machine WITH a game
    /// there is a stretch — all of the first run, and all of every rescan — where nothing is in hand and
    /// nothing is coming yet. Read as "no install", that stretch answers zero uses, which is private, which
    /// takes the picture: the card offers the drop, the publish route agrees, and the mod ends up owning a
    /// texture the whole item draws.
    ///
    /// <para>The second half is what that reading was protecting, and it still holds: an app that has
    /// FINISHED with no install at all counts nothing, hides nothing, and lets the modder work.</para>
    /// </summary>
    [Fact]
    public async Task The_scan_before_the_install_lands_is_not_an_app_with_no_install()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-uses-scanning-", async root =>
        {
            // No warm delegate and no forward view: the production shape, mid-scan.
            var scanning = await BoundaryWindowAsync(root);
            var card = await BaseColorCardAsync(scanning);
            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));
            var status = new ImmediateProgress();

            Assert.True(scanning.IsScanning);
            Assert.Equal(EditTextureSharing.Unknown, card.Sharing);
            Assert.False(card.CanOpen);
            Assert.True(scanning.EditPage.CanAcceptDrop(card));
            Assert.False(card.CanOpenUvGuide);
            Assert.Equal(GameFilesGate.SubjectReading, card.UvHint);
            Assert.Null(await ((IEditPageShell)scanning).AcceptDroppedPictureAsync(card.Slot, png, status,
                confirmed: true));
            Assert.Equal(GameFilesGate.SubjectReading, status.Value);
            return 0;
        });
        await InTempMod("remold-uses-noinstall-", async root =>
        {
            var offline = await BoundaryWindowAsync(root, scanning: false);
            var card = await BaseColorCardAsync(offline);

            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));
            var status = new ImmediateProgress();
            Assert.Equal(EditTextureSharing.Unavailable, card.Sharing);
            Assert.False(card.CanOpen);
            Assert.True(offline.EditPage.CanAcceptDrop(card));
            Assert.Equal(GameFilesGate.Unavailable, card.OpenHint);
            Assert.False(card.CanOpenUvGuide);
            Assert.Equal(GameFilesGate.Unavailable, card.UvHint);
            Assert.Null(await ((IEditPageShell)offline).AcceptDroppedPictureAsync(card.Slot, png, status,
                confirmed: true));
            Assert.Equal(GameFilesGate.Unavailable, status.Value);
            return 0;
        });
    }

    /// <summary>An item the install will never answer for — the roster does not carry it, or its files could
    /// not be read. The read is not retried inside one forward view, so "still being read" on those cards
    /// was a promise the app could not keep for as long as it stayed open. The card says what is true
    /// instead, and so does the verb that needs the same model; a re-read of the game is what changes the
    /// answer, and when it does the card goes back to the ordinary boundary.</summary>
    [Fact]
    public async Task An_item_the_read_finished_without_says_so_instead_of_promising_a_wait()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-uses-unreadable-", async root =>
        {
            // The install is there and answers nothing for this subject, and the app is not scanning: the
            // warm pass runs, fails, and nothing after it will try again.
            var vm = await BoundaryWindowAsync(root, warm: (_, _) => null, scanning: false);
            var card = await UnreadableCardAsync(vm);
            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));
            var status = new ImmediateProgress();

            Assert.Equal(EditTextureSharing.Unreadable, card.Sharing);
            Assert.NotEqual(GameFilesGate.SubjectReading, card.DropHint);
            Assert.Equal(GameFilesGate.SubjectUnreadable, card.DropHint);
            Assert.Equal(GameFilesGate.SubjectUnreadable, card.OpenHint);
            Assert.True(vm.EditPage.CanAcceptDrop(card));
            Assert.False(card.CanOpenUvGuide);
            Assert.Equal(GameFilesGate.SubjectUnreadable, card.UvHint);
            Assert.Null(await ((IEditPageShell)vm).AcceptDroppedPictureAsync(card.Slot, png, status,
                confirmed: true));
            Assert.Equal(GameFilesGate.SubjectUnreadable, status.Value);

            // The same state on the verb that needs the same model, which said "game files unavailable" over
            // a game the app had already found.
            await ((IEditPageShell)vm).OpenSubjectInBlenderAsync(Character, GoldenOutfit, status);
            Assert.Equal(GameFilesGate.SubjectUnreadable, status.Value);

            // A re-read lands the model: the item is ordinary again, counted rather than refused.
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            vm.EditPage.Rebuild();
            var read = await BaseColorCardAsync(vm);

            Assert.Equal(EditTextureSharing.Private, read.Sharing);
            Assert.True(vm.EditPage.CanAcceptDrop(read));
            return 0;
        });
    }

    /// <summary>Opening the image editor on a shared texture is refused on the ROUTE, not only on the card.
    /// The open is what materializes the game's texture into the mod on first touch, so a click that got
    /// past the card — a stale card, a rescan under it — must find the same answer at the shell: nothing is
    /// prepared, no editor is handed anything, and the sentence lands on the status line the verb owns.</summary>
    [Fact]
    public async Task The_editor_open_asks_for_shared_consent_before_preparing_anything()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-uses-open-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, TwoParts);
            vm.EditPage.Rebuild();
            var card = await BaseColorCardAsync(vm);
            var status = new ImmediateProgress();
            string? title = null, body = null, button = null;
            vm.ConfirmForTests = (t, b, c, _) =>
            {
                title = t; body = b; button = c;
                return Task.FromResult(false);
            };

            Assert.False((await ((IEditPageShell)vm).OpenPictureAsync(card.Slot, status)).Launched);

            Assert.Equal(Strings.EditThisMapTitle, title);
            Assert.Equal(Strings.EditThisMapBody(Strings.MapOnMaterial(BaseColorLabel, card.Slot.MaterialName),
                Strings.MapSharedConsequence(2)), body);
            Assert.Equal(Strings.EditThisMapButton, button);
            title = body = button = null;
            Assert.False((await ((IEditPageShell)vm).OpenPictureAsync(
                card.Slot with { MaterialName = null }, status)).Launched);
            Assert.Equal(Strings.EditThisMapTitle, title);
            Assert.Equal(Strings.EditThisMapBody(Strings.MapOnMaterial(BaseColorLabel, Strings.MaterialByPosition(0)),
                Strings.MapSharedConsequence(2)), body);
            Assert.Equal(Strings.EditThisMapButton, button);
            // Nothing was opened: a transport would have minted a folder in the mod's round-trip folder.
            Assert.Empty(Directory.GetDirectories(vm.ProjectDocument.Session!.Snapshot().TransportRoot!));
            Assert.DoesNotContain(vm.ProjectDocument.Session!.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);
            return 0;
        });
    }

    [Fact]
    public async Task All_three_unmeasured_states_refuse_drop_open_and_save_back_with_their_gate_sentence()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-gate-reading-", async root =>
        {
            var vm = await BoundaryWindowAsync(root, scanning: true);
            await AssertAllPictureGesturesRefusedAsync(vm, root, GameFilesGate.SubjectReading);
            return 0;
        });
        await InTempMod("remold-gate-unavailable-", async root =>
        {
            var vm = await BoundaryWindowAsync(root, scanning: false);
            await AssertAllPictureGesturesRefusedAsync(vm, root, GameFilesGate.Unavailable);
            return 0;
        });
        await InTempMod("remold-gate-unreadable-", async root =>
        {
            var vm = await BoundaryWindowAsync(root, warm: (_, _) => null, scanning: false);
            await UnreadableCardAsync(vm);
            await AssertAllPictureGesturesRefusedAsync(vm, root, GameFilesGate.SubjectUnreadable);
            return 0;
        });
    }

    [Fact]
    public async Task Removing_the_install_does_not_let_a_cached_measurement_keep_answering_private()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-gate-stale-cache-", async root =>
        {
            var vm = await BoundaryWindowAsync(root, scanning: true);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            vm.EditPage.Rebuild();
            Assert.Equal(EditTextureSharing.Private, (await BaseColorCardAsync(vm)).Sharing);

            vm.IsScanning = false;
            vm.EditPage.Rebuild();
            var offline = await BaseColorCardAsync(vm);

            Assert.Equal(EditTextureSharing.Unavailable, offline.Sharing);
            Assert.Equal(GameFilesGate.Unavailable, offline.OpenHint);
            Assert.True(vm.EditPage.CanAcceptDrop(offline));
            Assert.False(offline.CanOpenUvGuide);
            Assert.Equal(GameFilesGate.Unavailable, offline.UvHint);
            return 0;
        });
    }

    [Fact]
    public async Task A_shared_drop_asks_once_and_later_drops_on_the_bound_picture_do_not_repeat_the_reach()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-uses-drop-consent-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, TwoParts);
            vm.EditPage.Rebuild();
            var card = await BaseColorCardAsync(vm);
            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));
            string? title = null, body = null, button = null;
            bool accept = false;
            vm.ConfirmForTests = (t, b, c, _) =>
            {
                title = t; body = b; button = c;
                return Task.FromResult(accept);
            };

            await vm.EditPage.HandleDropAsync(new[] { png }, card);
            Assert.Equal("Apply paint.png?", title);
            Assert.Equal(Strings.ApplyImageBecomesEditMap("paint.png", EditMapCardVm.MapInSentence(card.Slot))
                + "\n\n" + Strings.MapSharedConsequence(2), body);
            Assert.Equal("Apply", button);
            Assert.DoesNotContain(vm.ProjectDocument.Session!.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);

            accept = true;
            await vm.EditPage.HandleDropAsync(new[] { png }, card);
            Assert.Contains(vm.ProjectDocument.Session!.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);

            vm.EditPage.Rebuild();
            var bound = await BaseColorCardAsync(vm);
            Assert.Equal(BindingKind.ProjectAsset, bound.Binding);
            string later = TestImages.WritePng(Path.Combine(root, "in", "later.png"), g: 77);
            body = null;
            await vm.EditPage.HandleDropAsync(new[] { later }, bound);
            Assert.Equal(Strings.ApplyImageBecomesEditMap("later.png", EditMapCardVm.MapInSentence(bound.Slot)), body);
            Assert.DoesNotContain("places", body);
            return 0;
        });
    }

    /// <summary>The first save changes the session slot from the game's value to the mod's picture. A later
    /// save classifies that live binding, not the transport's launch record, so losing the install cannot
    /// strand an editor on a slot the mod already owns.</summary>
    [Fact]
    public async Task A_second_editor_save_uses_the_live_project_binding_after_the_install_disappears()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-uses-saveback-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            vm.EditPage.Rebuild();
            var card = await BaseColorCardAsync(vm);
            var session = vm.ProjectDocument.Session!;
            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));
            // The transport the open hands the image editor, opened on the same slot the card carries.
            var transport = ProjectAssetIngress.Begin(session.Snapshot(),
                card.Slot.Edit.EditDefinitionId, card.Slot.SlotId, png);
            var ingress = new MainWindowViewModel.PictureIngress(card.Slot, session, transport, "paint",
                null);
            var status = new ImmediateProgress();

            // One use: the save lands, exactly as it did before the check was added — and the line says
            // WHERE it landed, the way the drop's own result line does: the edit, the map, the material.
            vm.PublishPictureReturn(ingress, status);
            Assert.Equal(Strings.PictureSavedTo("paint", card.Slot.Edit.Label, Strings.MapOnMaterial(
                EditMapCardVm.LabelInSentence(CoreStrings.MapBaseColor), card.Slot.MaterialName!)), status.Value);
            Assert.DoesNotContain("this map", status.Value);
            int landed = session.Snapshot().ProjectAssets.Count(
                asset => asset.Kind == ProjectAssetKind.Picture);

            // The install disappears while the editor remains open. The captured card still says
            // TargetGameValue, but the session slot now says ProjectAsset.
            vm.SubjectModels.Clear();
            vm.IsScanning = false;
            TestImages.WritePng(transport.OutboundSnapshot, r: 0, g: 255);

            vm.PublishPictureReturn(ingress, status);

            Assert.Matches(SavedPicture, status.Value);
            Assert.DoesNotContain(GameFilesGate.Unavailable, status.Value);
            Assert.Equal(landed + 1, session.Snapshot().ProjectAssets.Count(
                asset => asset.Kind == ProjectAssetKind.Picture));
            return 0;
        });
    }

    [Fact]
    public async Task Reopening_an_owned_picture_preserves_its_friendly_label_on_save_back()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-picture-label-", async root =>
        {
            var (vm, session) = await MappedWindowAsync(root, AuthoredEditFixtures.WithOwnedSlots());
            var state = session.Slots("edit-long").Single(candidate =>
                candidate.Slot.Id == "slot-owned");
            string canonical = Path.Combine(root, state.ProjectAsset!.File);
            Directory.CreateDirectory(Path.GetDirectoryName(canonical)!);
            TestImages.WritePng(canonical);
            var slot = new EditSlotRef(new EditRef(GoldenBody, "edit-long", "Long body"),
                state.Slot.Id, state.Slot.Input, state.Slot.Domain, state.Slot.MaterialSlotIndex,
                state.Slot.Material?.Name, state.ProjectAsset.File, state.Binding.Kind,
                SubmeshIndex: state.Slot.SubmeshIndex, ShaderProperty: state.Slot.ShaderProperty);

            string label = MainWindowViewModel.PictureIngressLabel(session.Snapshot(), slot, supplied: null);
            var transport = ProjectAssetIngress.Begin(session.Snapshot(),
                slot.Edit.EditDefinitionId, slot.SlotId);
            TestImages.WritePng(transport.OutboundSnapshot, g: 77);
            var ingress = new MainWindowViewModel.PictureIngress(slot, session, transport, label, null);

            var status = new ImmediateProgress();
            vm.PublishPictureReturn(ingress, status);

            var rebound = session.Slots("edit-long").Single(candidate =>
                candidate.Slot.Id == "slot-owned").ProjectAsset!;
            Assert.Equal("Skin", label);
            Assert.Equal("Skin", rebound.Label);
            Assert.StartsWith("asset-", Path.GetFileNameWithoutExtension(rebound.File));
            Assert.Equal(Strings.PictureSavedTo("Skin", "Long body",
                EditMapCardVm.LabelInSentence(CoreStrings.MapBaseColor)), status.Value);
            return 0;
        });
    }

    [Fact]
    public async Task The_shell_open_route_launches_the_transport_with_the_friendly_ingress_label()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-picture-open-label-", async root =>
        {
            var (vm, session) = await MappedWindowAsync(root, AuthoredEditFixtures.WithOwnedSlots());
            var state = session.Slots("edit-long").Single(candidate => candidate.Slot.Id == "slot-owned");
            string canonical = Path.Combine(root, state.ProjectAsset!.File);
            Directory.CreateDirectory(Path.GetDirectoryName(canonical)!);
            TestImages.WritePng(canonical);
            var slot = new EditSlotRef(new EditRef(GoldenBody, "edit-long", "Long body"),
                state.Slot.Id, state.Slot.Input, state.Slot.Domain, state.Slot.MaterialSlotIndex,
                state.Slot.Material?.Name, state.ProjectAsset.File, state.Binding.Kind,
                SubmeshIndex: state.Slot.SubmeshIndex, ShaderProperty: state.Slot.ShaderProperty);
            MainWindowViewModel.PictureIngress? opened = null;
            string? launched = null;
            vm.PictureIngressOpenedForTests = ingress => opened = ingress;
            vm.LaunchImageEditorForTests = file => { launched = file; return true; };
            var status = new ImmediateProgress();

            var result = await ((IEditPageShell)vm).OpenPictureAsync(slot, status);

            Assert.True(result.Launched);
            Assert.NotNull(opened);
            Assert.Equal("Skin", opened!.Label);
            Assert.Equal(opened!.Outbound, launched);
            Assert.Equal(Strings.ImageEditorOpened("Skin"), status.Value);
            return 0;
        });
    }

    [Fact]
    public async Task Opening_a_stock_picture_carries_the_game_texture_name_on_save_back()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-stock-picture-label-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            vm.EditPage.Rebuild();
            var card = await BaseColorCardAsync(vm);
            var session = vm.ProjectDocument.Session!;
            string png = TestImages.WritePng(Path.Combine(root, "in", "stock.png"));
            string label = MainWindowViewModel.PictureIngressLabel(session.Snapshot(), card.Slot,
                supplied: null, gameTextureName: "body_base");
            var transport = ProjectAssetIngress.Begin(session.Snapshot(),
                card.Slot.Edit.EditDefinitionId, card.Slot.SlotId, png);
            var ingress = new MainWindowViewModel.PictureIngress(card.Slot, session, transport, label, null);

            var status = new ImmediateProgress();
            vm.PublishPictureReturn(ingress, status);

            var rebound = session.Slots(card.Slot.Edit.EditDefinitionId).Single(candidate =>
                candidate.Slot.Id == card.Slot.SlotId).ProjectAsset!;
            Assert.Equal("body_base", label);
            Assert.Equal("body_base", rebound.Label);
            Assert.Equal(Strings.PictureSavedTo("body_base", "Edit 1", "base color on body_material"), status.Value);
            return 0;
        });
    }

    [Fact]
    public async Task An_unconsented_editor_launch_still_refuses_a_new_live_shared_reach()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-uses-saveback-live-shared-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            vm.EditPage.Rebuild();
            var card = await BaseColorCardAsync(vm);
            var session = vm.ProjectDocument.Session!;
            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));
            var transport = ProjectAssetIngress.Begin(session.Snapshot(),
                card.Slot.Edit.EditDefinitionId, card.Slot.SlotId, png);
            var ingress = new MainWindowViewModel.PictureIngress(card.Slot, session, transport, "paint",
                null);
            var status = new ImmediateProgress();

            vm.SubjectModels.Clear();
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, TwoParts);
            vm.PublishPictureReturn(ingress, status);

            Assert.Equal(MainWindowViewModel.PictureSaveSharingRefusal(card.Slot, 2), status.Value);
            Assert.DoesNotContain(session.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);
            return 0;
        });
    }

    [Fact]
    public async Task A_shared_launch_with_consent_publishes_later_saves_without_asking_again()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-uses-consented-save-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, TwoParts);
            vm.EditPage.Rebuild();
            var card = await BaseColorCardAsync(vm);
            var session = vm.ProjectDocument.Session!;
            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));
            var transport = ProjectAssetIngress.Begin(session.Snapshot(),
                card.Slot.Edit.EditDefinitionId, card.Slot.SlotId, png);
            var ingress = new MainWindowViewModel.PictureIngress(card.Slot, session, transport, "paint",
                null, EditTextureSharing.Shared, 2, SharedConsent: true);
            int confirms = 0;
            vm.ConfirmForTests = (_, _, _, _) =>
            {
                confirms++;
                return Task.FromResult(false);
            };
            var status = new ImmediateProgress();

            vm.PublishPictureReturn(ingress, status);

            Assert.Equal(EditTextureSharing.Shared, ingress.LaunchSharing);
            Assert.Equal(2, ingress.LaunchUses);
            Assert.True(ingress.SharedConsent);
            Assert.Equal(0, confirms);
            Assert.Matches(SavedPicture, status.Value);
            Assert.Contains(session.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);
            return 0;
        });
    }

    [Fact]
    public async Task Shared_save_consent_accepts_fewer_live_uses_but_refuses_a_larger_count()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-uses-consent-fewer-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, TwoParts);
            vm.EditPage.Rebuild();
            var card = await BaseColorCardAsync(vm);
            var session = vm.ProjectDocument.Session!;
            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));
            var transport = ProjectAssetIngress.Begin(session.Snapshot(),
                card.Slot.Edit.EditDefinitionId, card.Slot.SlotId, png);
            var ingress = new MainWindowViewModel.PictureIngress(card.Slot, session, transport, "paint",
                null, EditTextureSharing.Shared, 2, SharedConsent: true);
            var status = new ImmediateProgress();

            vm.SubjectModels.Clear();
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            vm.PublishPictureReturn(ingress, status);

            Assert.Matches(SavedPicture, status.Value);
            Assert.Contains(session.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);
            return 0;
        });
        await InTempMod("remold-uses-consent-more-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, TwoParts);
            vm.EditPage.Rebuild();
            var card = await BaseColorCardAsync(vm);
            var session = vm.ProjectDocument.Session!;
            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));
            var transport = ProjectAssetIngress.Begin(session.Snapshot(),
                card.Slot.Edit.EditDefinitionId, card.Slot.SlotId, png);
            var ingress = new MainWindowViewModel.PictureIngress(card.Slot, session, transport, "paint",
                null, EditTextureSharing.Shared, 2, SharedConsent: true);
            var status = new ImmediateProgress();

            vm.SubjectModels.Clear();
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, ThreePlaces);
            vm.PublishPictureReturn(ingress, status);

            Assert.Equal(MainWindowViewModel.PictureSaveSharingRefusal(card.Slot, 3), status.Value);
            Assert.DoesNotContain(session.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);
            return 0;
        });
    }

    /// <summary>Renaming the mod moves its folder and nothing the image editor holds: the editor was handed a
    /// file in the mod's own round-trip folder, which follows the mod, so its next save lands on the same
    /// map.</summary>
    [Fact]
    public async Task An_image_editor_save_lands_after_the_mod_folder_is_renamed()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-rename-", async root =>
        {
            var (vm, ingress, status) = await OpenedInImageEditorAsync(root);

            vm.PackageName = "Renamed probe";
            Assert.Null(vm.TryAutoSaveProject());
            string moved = vm.ProjectDocument.Session!.Snapshot().RootDir!;
            Assert.NotEqual(Path.GetFullPath(root), Path.GetFullPath(moved));
            Assert.False(Directory.Exists(root), "the mod folder was never renamed");

            TestImages.WritePng(ingress.Outbound, g: 77);
            vm.ScanPictureSaves();

            Assert.Matches(SavedPicture, status.Value);
            Assert.Contains(vm.ProjectDocument.Session!.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);
            return 0;
        });
    }

    /// <summary>A save made while the mod is closed waits in the editor's file, and the mod takes it when it
    /// opens again, with its own line after the open's.</summary>
    [Fact]
    public async Task An_image_editor_save_made_while_the_mod_was_closed_lands_when_it_opens()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-reopen-", async root =>
        {
            var (vm, ingress, _) = await OpenedInImageEditorAsync(root);
            vm.NewMod();

            TestImages.WritePng(ingress.Outbound, g: 88);
            Assert.True(await vm.OpenModAsync(root));

            Assert.Matches(SavedPicture, vm.EditPage.Status);
            Assert.Contains(vm.ProjectDocument.Session!.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);
            // …and only once: opening again finds nothing new in the file.
            int pictures = vm.ProjectDocument.Session!.Snapshot().ProjectAssets
                .Count(asset => asset.Kind == ProjectAssetKind.Picture);
            vm.NewMod();
            Assert.True(await vm.OpenModAsync(root));
            Assert.Equal(pictures, vm.ProjectDocument.Session!.Snapshot().ProjectAssets
                .Count(asset => asset.Kind == ProjectAssetKind.Picture));
            return 0;
        });
    }

    /// <summary>The app closing is the same as the mod closing: the next run takes the save when the mod
    /// opens, checked against the slot the editor was opened for.</summary>
    [Fact]
    public async Task An_image_editor_save_made_while_the_app_was_closed_lands_on_the_next_run()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-restart-", async root =>
        {
            var (first, ingress, _) = await OpenedInImageEditorAsync(root);
            first.NewMod();

            TestImages.WritePng(ingress.Outbound, g: 99);
            // The next run of the app: a new window over the same round-trip folders.
            var next = new MainWindowViewModel(startLoad: false, pageDispatch: work => work())
                { IsScanning = true, RoundTrips = first.RoundTrips };
            next.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            Assert.True(await next.OpenModAsync(root));

            Assert.Matches(SavedPicture, next.EditPage.Status);
            Assert.Contains(next.ProjectDocument.Session!.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);
            return 0;
        });
    }

    /// <summary>A bare card's first save makes the edit. After a restart the transport remembers that it
    /// did, so the next save lands on that edit instead of making a second one.</summary>
    [Fact]
    public async Task A_bare_card_save_after_a_restart_lands_on_the_edit_its_first_save_made()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-bare-", async root =>
        {
            var vm = await BoundaryWindowAsync(root, createEdit: false);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            var slot = BareSlot(vm.ProjectDocument.Session!, TargetInputKind.BaseColor);
            MainWindowViewModel.PictureIngress? ingress = null;
            vm.PictureIngressOpenedForTests = opened => ingress = opened;
            vm.LaunchImageEditorForTests = _ => true;
            vm.ExportGamePictureForTests = destination => TestImages.WritePng(destination);
            var status = new ImmediateProgress();
            Assert.True((await ((IEditPageShell)vm).OpenPictureAsync(slot, status)).Launched, status.Value);
            TestImages.WritePng(ingress!.Outbound, g: 40);
            vm.ScanPictureSaves();
            Assert.Single(vm.ProjectDocument.Session!.Snapshot().EditDefinitions);
            vm.NewMod();

            TestImages.WritePng(ingress.Outbound, g: 41);
            var next = new MainWindowViewModel(startLoad: false, pageDispatch: work => work())
                { IsScanning = true, RoundTrips = vm.RoundTrips };
            next.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            Assert.True(await next.OpenModAsync(root));

            Assert.Matches(SavedPicture, next.EditPage.Status);
            Assert.Single(next.ProjectDocument.Session!.Snapshot().EditDefinitions);
            return 0;
        });
    }

    /// <summary>The round-trip folder older versions kept inside the mod is cleared when the mod opens. A
    /// Blender send left in it cannot land, and the notice cell says so.</summary>
    [Fact]
    public async Task Opening_a_mod_clears_its_old_round_trip_folder_and_names_a_send_left_there()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-legacy-", async root =>
        {
            string legacy = Path.Combine(root, ProjectAssetIngress.LegacyDirectoryName);
            Directory.CreateDirectory(Path.Combine(legacy, "blender", "run"));
            File.WriteAllText(Path.Combine(legacy, "blender", "run", "return" + BlenderBridge.SidecarSuffix), "{}");

            var vm = await BoundaryWindowAsync(root);

            Assert.False(Directory.Exists(legacy), "the old round-trip folder was left in the mod");
            Assert.Contains(MainWindowViewModel.LegacyBlenderSendNotice().Detail, vm.NoticeStatus.Detail);
            return 0;
        });
    }

    [Fact]
    public async Task An_old_round_trip_folder_with_no_send_in_it_goes_quietly()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-legacy-quiet-", async root =>
        {
            string legacy = Path.Combine(root, ProjectAssetIngress.LegacyDirectoryName);
            TestImages.WritePng(Path.Combine(legacy, "edit", "slot", "id", "outbound.png"));

            var vm = await BoundaryWindowAsync(root);

            Assert.False(Directory.Exists(legacy), "the old round-trip folder was left in the mod");
            Assert.DoesNotContain(MainWindowViewModel.LegacyBlenderSendNotice().Detail, vm.NoticeStatus.Detail);
            return 0;
        });
    }

    /// <summary>A save made while another mod is open is news on that page: it names the mod it is for and
    /// says when it lands, and the open mod takes nothing.</summary>
    [Fact]
    public async Task An_image_editor_save_for_a_mod_that_is_not_open_says_when_it_lands()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-elsewhere-", async root =>
        {
            var (vm, ingress, _) = await OpenedInImageEditorAsync(root);
            vm.NewMod();

            TestImages.WritePng(ingress.Outbound, g: 66);

            string expected = MainWindowViewModel.PictureSaveModClosed(BoundaryModName);
            for (int i = 0; i < 200 && vm.EditPage.Status != expected; i++) await Task.Delay(50);
            Assert.Equal(expected, vm.EditPage.Status);
            Assert.Empty(vm.ProjectDocument.Session!.Snapshot().ProjectAssets);
            return 0;
        });
    }

    /// <summary>A save the open finds while its subject is still being read waits for the read, then lands:
    /// the modder did not just save, so there is nothing for them to retry.</summary>
    [Fact]
    public async Task A_save_found_while_its_subject_is_being_read_lands_when_the_read_does()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-reading-", async root =>
        {
            var (vm, ingress, _) = await OpenedInImageEditorAsync(root);
            vm.NewMod();
            TestImages.WritePng(ingress.Outbound, g: 55);
            vm.SubjectModels.Clear();

            Assert.True(await vm.OpenModAsync(root));
            Assert.DoesNotContain(vm.ProjectDocument.Session!.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);

            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            vm.SubjectModelWarmCompleted(replanBuild: false);

            Assert.Matches(SavedPicture, vm.EditPage.Status);
            Assert.Contains(vm.ProjectDocument.Session!.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);
            return 0;
        });
    }

    /// <summary>A save for a map removed from the mod says so, in words about the map, once: a later open
    /// that finds the same save retries it without saying the refusal again.</summary>
    [Fact]
    public async Task A_save_for_a_removed_map_says_so_once()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-removed-", async root =>
        {
            var (vm, ingress, status) = await OpenedInImageEditorAsync(root);
            var session = vm.ProjectDocument.Session!;
            session.DeleteEdit(ingress.Slot.Edit.EditDefinitionId);
            ingress.Session = null;   // as after a reopen: the transport is rebuilt from its folder

            TestImages.WritePng(ingress.Outbound, g: 44);
            vm.ScanPictureSaves();
            Assert.Equal(Strings.PictureSaveApplyFailed(Strings.PictureMapRemoved), status.Value);

            status.Report("unchanged");
            vm.ScanPictureSaves();
            Assert.Equal("unchanged", status.Value);
            return 0;
        });
    }

    /// <summary>The image editor's save, reported by the watch on the mod's round-trip folder as it happens,
    /// lands with its line: the route every live save takes.</summary>
    [Fact]
    public async Task A_live_image_editor_save_lands_through_the_folder_watch()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-live-", async root =>
        {
            var (vm, ingress, status) = await OpenedInImageEditorAsync(root);
            vm.PictureSaveDispatch = work => work();

            TestImages.WritePng(ingress.Outbound, g: 33);

            for (int i = 0; i < 200 && !SavedPicture.IsMatch(status.Value); i++)
                await Task.Delay(50);
            Assert.Matches(SavedPicture, status.Value);
            Assert.Contains(vm.ProjectDocument.Session!.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);
            return 0;
        });
    }

    /// <summary>Rename the mod, close it, reopen it from its new folder: a save made meanwhile lands.</summary>
    [Fact]
    public async Task An_image_editor_save_lands_after_a_rename_and_a_reopen()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-rename-reopen-", async root =>
        {
            var (vm, ingress, _) = await OpenedInImageEditorAsync(root);
            vm.PackageName = "Renamed probe";
            for (int i = 0; i < 20 && vm.TryAutoSaveProject() is not null; i++) await Task.Delay(50);
            string moved = vm.ProjectDocument.Session!.Snapshot().RootDir!;
            Assert.NotEqual(Path.GetFullPath(root), Path.GetFullPath(moved));
            vm.NewMod();

            TestImages.WritePng(ingress.Outbound, g: 22);
            Assert.True(await vm.OpenModAsync(moved));

            Assert.Matches(SavedPicture, vm.EditPage.Status);
            return 0;
        });
    }

    /// <summary>A save refused when it was found, then taken by a later open, says it landed: only the
    /// refusal is not repeated.</summary>
    [Fact]
    public async Task A_save_refused_once_says_so_when_a_later_open_lands_it()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-refused-", async root =>
        {
            var (vm, ingress, _) = await OpenedInImageEditorAsync(root);
            vm.NewMod();
            TestImages.WritePng(ingress.Outbound, g: 11);
            vm.SubjectModels.Clear();
            vm.IsScanning = false;   // no game loaded and none coming: the save is refused, not waited for
            Assert.True(await vm.OpenModAsync(root));
            Assert.DoesNotContain(vm.ProjectDocument.Session!.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);

            vm.NewMod();
            vm.IsScanning = true;
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            Assert.True(await vm.OpenModAsync(root));

            Assert.Matches(SavedPicture, vm.EditPage.Status);
            return 0;
        });
    }

    /// <summary>A reopened image editor whose map was given another picture since Open is refused, as a
    /// save into the open transport would be.</summary>
    [Fact]
    public async Task A_reopened_save_into_a_map_that_changed_since_open_is_refused()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-moved-", async root =>
        {
            var (vm, ingress, _) = await OpenedInImageEditorAsync(root);
            vm.NewMod();
            Assert.True(await vm.OpenModAsync(root));
            var card = await BaseColorCardAsync(vm);
            string png = TestImages.WritePng(Path.Combine(root, "in", "other.png"), g: 90);
            Assert.NotNull(await ((IEditPageShell)vm).AcceptDroppedPictureAsync(card.Slot, png,
                new ImmediateProgress(), confirmed: true));
            vm.NewMod();

            TestImages.WritePng(ingress.Outbound, g: 91);
            Assert.True(await vm.OpenModAsync(root));

            Assert.Contains(CoreStrings.SessionEditMovedWhileOpen.TrimEnd('.'), vm.EditPage.Status);
            return 0;
        });
    }

    /// <summary>A save for a mod whose folder is gone names no mod it cannot find: it says the mod was moved
    /// or deleted.</summary>
    [Fact]
    public async Task A_save_for_a_moved_or_deleted_mod_says_so()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-gone-", async root =>
        {
            var (vm, ingress, _) = await OpenedInImageEditorAsync(root);
            vm.NewMod();
            Directory.Delete(root, recursive: true);

            TestImages.WritePng(ingress.Outbound, g: 12);

            for (int i = 0; i < 200 && vm.EditPage.Status != Strings.PictureSaveForMissingMod; i++)
                await Task.Delay(50);
            Assert.Equal(Strings.PictureSaveForMissingMod, vm.EditPage.Status);
            return 0;
        });
    }

    /// <summary>A mod that cannot be saved hands the image editor nothing: its round trips would be lost to
    /// the next run.</summary>
    [Fact]
    public async Task An_image_editor_open_is_refused_when_the_mod_cannot_be_saved()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-unsaved-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            vm.EditPage.Rebuild();
            var card = await BaseColorCardAsync(vm);
            vm.LaunchImageEditorForTests = _ => throw new InvalidOperationException("never launched");
            vm.ExportGamePictureForTests = destination => TestImages.WritePng(destination);
            string manifest = ModProject.ManifestPathFor(root);
            File.SetAttributes(manifest, FileAttributes.ReadOnly);
            try
            {
                var status = new ImmediateProgress();
                Assert.False((await ((IEditPageShell)vm).OpenPictureAsync(card.Slot, status)).Launched);
                Assert.Equal(MainWindowViewModel.RoundTripIdNotSaved(blender: false), status.Value);
            }
            finally { File.SetAttributes(manifest, FileAttributes.Normal); }
            return 0;
        });
    }

    /// <summary>On the Home screen, where the Edit page's line is not shown, a save for a mod is said in the
    /// notice cell.</summary>
    [Fact]
    public async Task A_save_for_a_mod_made_on_the_home_screen_is_said_in_the_notice_cell()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-roundtrip-home-", async root =>
        {
            var (vm, ingress, _) = await OpenedInImageEditorAsync(root);
            vm.NewMod();
            vm.ShowHome = true;

            TestImages.WritePng(ingress.Outbound, g: 13);

            string expected = MainWindowViewModel.PictureSaveModClosed(BoundaryModName);
            for (int i = 0; i < 200 && !vm.NoticeStatus.Detail.Contains(expected); i++) await Task.Delay(50);
            Assert.Contains(expected, vm.NoticeStatus.Detail);
            return 0;
        });
    }

    /// <summary>Open a picture on the boundary mod's base-colour card in a stubbed image editor.</summary>
    private static async Task<(MainWindowViewModel Vm, MainWindowViewModel.PictureIngress Ingress,
        ImmediateProgress Status)> OpenedInImageEditorAsync(string root)
    {
        var vm = await BoundaryWindowAsync(root);
        vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
        vm.EditPage.Rebuild();
        var card = await BaseColorCardAsync(vm);
        MainWindowViewModel.PictureIngress? ingress = null;
        vm.PictureIngressOpenedForTests = opened => ingress = opened;
        vm.LaunchImageEditorForTests = _ => true;
        vm.ExportGamePictureForTests = destination => TestImages.WritePng(destination);
        var status = new ImmediateProgress();
        Assert.True((await ((IEditPageShell)vm).OpenPictureAsync(card.Slot, status)).Launched, status.Value);
        Assert.NotNull(ingress);
        Assert.DoesNotContain(Path.GetFullPath(root), Path.GetFullPath(ingress!.Outbound),
            StringComparison.OrdinalIgnoreCase);
        return (vm, ingress, status);
    }

    /// <summary>A save that arrives for a mod that is no longer open lands nothing in the open mod and SAYS
    /// so, naming the mod it is for: on a page showing another mod, an editor save that produced no line at
    /// all is indistinguishable from paint thrown away.</summary>
    [Fact]
    public async Task A_save_for_a_mod_that_is_no_longer_open_says_so_and_names_it()
    {
        using var settings = new SettingsSnapshot();
        await InTempMod("remold-uses-saveback-closed-", async root =>
        {
            var vm = await BoundaryWindowAsync(root);
            vm.SubjectModels.GetOrBuild(Character, GoldenOutfit, OneUse);
            vm.EditPage.Rebuild();
            var card = await BaseColorCardAsync(vm);
            string png = TestImages.WritePng(Path.Combine(root, "in", "paint.png"));
            // A transport opened on a DIFFERENT mod's session — the shape a save gets when the modder
            // opens another mod while the image editor is still up.
            var elsewhere = new AuthoredEditSession(new AuthoredProject());
            elsewhere.SetName("Other mod");
            var transport = ProjectAssetIngress.Begin(vm.ProjectDocument.Session!.Snapshot(),
                card.Slot.Edit.EditDefinitionId, card.Slot.SlotId, png);
            var ingress = new MainWindowViewModel.PictureIngress(card.Slot, elsewhere, transport, "paint",
                null);
            var status = new ImmediateProgress();

            vm.PublishPictureReturn(ingress, status);

            Assert.Equal(MainWindowViewModel.PictureSaveModClosed("Other mod"), status.Value);
            Assert.Contains("Other mod", status.Value);
            // Nothing was taken into the mod that IS open.
            Assert.DoesNotContain(vm.ProjectDocument.Session!.Snapshot().ProjectAssets,
                asset => asset.Kind == ProjectAssetKind.Picture);
            return 0;
        });
    }

    // ---- what the 3D preview SAMPLES, through the same shell ----
    //
    // Route: MainWindowViewModel.RenderMeshAsync reads the row's plan off SamplerPlan on the UI thread and
    // hands it to BuildSamplers on a worker. These call that plan builder, which is where the answer for
    // each submesh is decided.
    //
    // The subject part is the fixture's own MappedModel: one material, whose base map the install names
    // body_base in characters/vesna_ssr01_textures. The mod's own file is textures/skin.png, which
    // WithBorrowedSlot binds to slot-owned under edit-long and lets edit-short borrow through slot-base.

    private static SubjectPart MappedBody() => Assert.Single(MappedModel().Parts);

    /// <summary>An edit whose slot takes another edit's answer renders THAT edit's file. The card beside the
    /// render already followed the source; the render read the direct binding alone and drew the GAME's map,
    /// so one row showed two answers for one slot — and neither was what the build ships.</summary>
    [Fact]
    public async Task A_borrowed_base_colour_samples_the_source_edits_file()
    {
        using var settings = new SettingsSnapshot();
        string root = Path.Combine(Path.GetTempPath(), "remold-borrowplan-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (vm, session) = await MappedWindowAsync(root, AuthoredEditFixtures.WithBorrowedSlot());
            Directory.CreateDirectory(Path.Combine(root, "textures"));
            File.WriteAllBytes(Path.Combine(root, "textures", "skin.png"), new byte[] { 1, 2, 3 });

            var sampled = Assert.Single(vm.SamplerPlan(MappedBody(), session.Slots("edit-short"), root));

            Assert.True(sampled.Own);
            Assert.Equal(Path.GetFullPath(Path.Combine(root, "textures", "skin.png")), sampled.File);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    /// <summary>The borrowed answer keeps the direct answer's honesty rule: a file that will not resolve
    /// renders that submesh untextured. Falling back to the game's map would put the picture the edit
    /// replaced back on screen under the edit's own name.</summary>
    [Fact]
    public async Task A_borrowed_file_that_is_gone_renders_untextured_rather_than_stock()
    {
        using var settings = new SettingsSnapshot();
        string root = Path.Combine(Path.GetTempPath(), "remold-borrowgone-" + Guid.NewGuid().ToString("N"));
        try
        {
            // The mod folder is never given textures/skin.png at all.
            var (vm, session) = await MappedWindowAsync(root, AuthoredEditFixtures.WithBorrowedSlot());

            var sampled = Assert.Single(vm.SamplerPlan(MappedBody(), session.Slots("edit-short"), root));

            Assert.True(sampled.Own);
            Assert.Null(sampled.File);
            Assert.Null(sampled.Bundle);
            Assert.Null(sampled.Texture);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    /// <summary>A replacement's outputs are per submesh, and several submeshes can fold onto one installed
    /// material. The renderer samples by submesh, so the plan is laid out by submesh whenever outputs exist:
    /// the submesh that kept the original draws the game's map for its material, and the one the modder
    /// answered draws their file. Planned by material position, both submeshes shared one entry and the
    /// added submesh's picture landed on submesh 0 while submesh 1 drew nothing.</summary>
    [Fact]
    public async Task A_replacements_plan_is_laid_out_by_submesh_not_by_installed_material()
    {
        using var settings = new SettingsSnapshot();
        string root = Path.Combine(Path.GetTempPath(), "remold-submeshplan-" + Guid.NewGuid().ToString("N"));
        try
        {
            var project = AuthoredEditFixtures.Saved();
            var ramp = project.TargetSlots.Single(slot => slot.Id == "slot-ramp");
            ramp.ShaderProperty = "_RampMap";
            var baseSlot = new TargetSlot
            {
                Id = "slot-base", Part = ramp.Part, Tier = ramp.Tier, SubmeshIndex = 0, MaterialSlotIndex = 0,
                Input = TargetInputKind.BaseColor, ShaderProperty = "_BaseMap", Renderer = ramp.Renderer,
                Material = ramp.Material,
            };
            project.TargetSlots.Add(baseSlot);
            project.EditDefinitions.Single(edit => edit.Id == "edit-long").Bindings.Add(
                new Binding { SlotId = baseSlot.Id, Kind = BindingKind.TargetGameValue });
            Assert.Empty(AuthoredProjectValidator.Errors(project));
            var (vm, session) = await MappedWindowAsync(root, project);

            // a two-submesh replacement over the one-material part; the added submesh gets its own picture
            session.RecordReplacementOutputs("edit-long", 2);
            var added = session.Snapshot().TargetSlots.Single(slot => slot.Domain == TargetSlotDomain.EditOutput
                && slot.SubmeshIndex == 1 && slot.Input == TargetInputKind.BaseColor);
            string source = Path.Combine(root, "painted.png");
            Directory.CreateDirectory(root);
            using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(2, 2))
                SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, source);
            var ingress = ProjectAssetIngress.Begin(session.Snapshot(), "edit-long", added.Id, source);
            string assetId = session.PublishAssetForBinding(ingress, ProjectAssetKind.Picture, "Painted",
                ProjectAssetIngress.Png).ProjectAssetId!;
            // The window opened the fixture's own project, whose root is the one the publish writes under.
            string sessionRoot = session.Snapshot().RootDir!;
            string published = Path.GetFullPath(Path.Combine(sessionRoot,
                session.Snapshot().ProjectAssets.Single(asset => asset.Id == assetId).File));

            var plan = vm.SamplerPlan(MappedBody(), session.Slots("edit-long"), sessionRoot);

            Assert.Equal(2, plan.Count);
            Assert.False(plan[0].Own);
            Assert.Equal(("characters/vesna_ssr01_textures", "body_base"), (plan[0].Bundle, plan[0].Texture));
            Assert.True(plan[1].Own);
            Assert.Equal(published, plan[1].File);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    /// <summary>A source that answers with no file of the mod's is not an answer, and the submesh draws the
    /// game's own map — the same fallback an unanswered slot takes.</summary>
    [Fact]
    public async Task A_borrowed_answer_with_no_file_behind_it_draws_the_game_map()
    {
        using var settings = new SettingsSnapshot();
        string root = Path.Combine(Path.GetTempPath(), "remold-borrowstock-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (vm, session) = await MappedWindowAsync(root, AuthoredEditFixtures.WithBorrowedSlot());
            Directory.CreateDirectory(Path.Combine(root, "textures"));
            File.WriteAllBytes(Path.Combine(root, "textures", "skin.png"), new byte[] { 1, 2, 3 });
            // The source stops naming a file of the mod's, so what edit-short borrows is no longer one.
            session.ChooseInheritedCarrier("edit-long", "slot-owned");

            var sampled = Assert.Single(vm.SamplerPlan(MappedBody(), session.Slots("edit-short"), root));

            Assert.False(sampled.Own);
            Assert.Equal("characters/vesna_ssr01_textures", sampled.Bundle);
            Assert.Equal("body_base", sampled.Texture);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    /// <summary>The direct answer is untouched and the borrowed one beside it resolves to the same file:
    /// edit-long owns two submesh outputs at position 0, binds the file on the first and borrows it on the
    /// second, and the plan — laid out by submesh, as the renderer samples — is that file on both.</summary>
    [Fact]
    public async Task A_direct_binding_plans_its_own_file()
    {
        using var settings = new SettingsSnapshot();
        string root = Path.Combine(Path.GetTempPath(), "remold-directplan-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (vm, session) = await MappedWindowAsync(root, AuthoredEditFixtures.WithBorrowedSlot());
            Directory.CreateDirectory(Path.Combine(root, "textures"));
            File.WriteAllBytes(Path.Combine(root, "textures", "skin.png"), new byte[] { 1, 2, 3 });

            var plan = vm.SamplerPlan(MappedBody(), session.Slots("edit-long"), root);

            Assert.Equal(2, plan.Count);
            Assert.All(plan, sampled =>
            {
                Assert.True(sampled.Own);
                Assert.Equal(Path.GetFullPath(Path.Combine(root, "textures", "skin.png")), sampled.File);
            });
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    /// <summary>An edit that answers nothing at the position draws the game's own map. The fallback the
    /// borrowed path must never reach when the modder HAS answered.</summary>
    [Fact]
    public async Task An_unanswered_position_draws_the_game_map()
    {
        using var settings = new SettingsSnapshot();
        string root = Path.Combine(Path.GetTempPath(), "remold-noanswer-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (vm, session) = await MappedWindowAsync(root, AuthoredEditFixtures.Golden());

            var sampled = Assert.Single(vm.SamplerPlan(MappedBody(), session.Slots("edit-long"), root));

            Assert.False(sampled.Own);
            Assert.Equal("characters/vesna_ssr01_textures", sampled.Bundle);
            Assert.Equal("body_base", sampled.Texture);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    // ---- a card whose answer names a file the mod folder does not hold ----
    //
    // Route: MainWindowViewModel.LoadMapPreviewAsync, the one producer of every card's picture.
    //
    // The slot is WithBorrowedSlot's slot-base: a GAME-domain base-colour slot at material position 0, which
    // is the position MappedModel's install answers with body_base. That is what makes the two answers
    // separable — the game HAS a map for this card, so a loader that cannot tell "no file bound" from "the
    // bound file is gone" hands back the original under the edit's own name.

    /// <summary>A file the edit binds and the mod folder does not hold is reported as that file, by name. It
    /// is not the game's texture: the record carries no picture at all, and the card's missing state is what
    /// the page reads off it.</summary>
    [Fact]
    public async Task A_bound_map_file_that_is_gone_is_reported_missing_by_name()
    {
        using var settings = new SettingsSnapshot();
        string root = Path.Combine(Path.GetTempPath(), "remold-mapgone-" + Guid.NewGuid().ToString("N"));
        try
        {
            // textures/skin.png is never written into the mod folder.
            var (vm, session) = await MappedWindowAsync(root, AuthoredEditFixtures.WithBorrowedSlot());
            var bound = session.Slots("edit-long").Single(state => state.Slot.Id == "slot-base");
            Assert.Equal(BindingKind.ProjectAsset, bound.Binding.Kind);
            Assert.Equal("textures/skin.png", bound.ProjectAsset!.File);
            var card = new EditSlotRef(new EditRef(GoldenBody, "edit-long", "Long body"), bound.Slot.Id,
                bound.Slot.Input, bound.Slot.Domain, bound.Slot.MaterialSlotIndex, null,
                bound.ProjectAsset.File, bound.Binding.Kind);
            // The install answers this exact card with a game texture, so the fall-through was reachable.
            Assert.Equal("body_base", ((IEditPageShell)vm).GameTextureName(card));

            var preview = await ((IEditPageShell)vm).LoadMapPreviewAsync(card);

            Assert.Equal("textures/skin.png", preview?.MissingFile);
            Assert.Null(preview!.Image);
            Assert.Equal(EditMapCardVm.NoDimensions, preview.Dimensions);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    /// <summary>And through a borrow: the file a source answer resolves to is this card's answer as surely as
    /// one bound here, so its absence is this card's missing state. Named by the file, which is the only place
    /// a borrowing card can say it — the card names no file of its own.</summary>
    [Fact]
    public async Task A_borrowed_map_file_that_is_gone_is_reported_missing_by_name()
    {
        using var settings = new SettingsSnapshot();
        string root = Path.Combine(Path.GetTempPath(), "remold-borrowmapgone-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (vm, session) = await MappedWindowAsync(root, AuthoredEditFixtures.WithBorrowedSlot());
            var borrowing = session.Slots("edit-short").Single(state => state.Slot.Id == "slot-base");
            Assert.Equal(BindingKind.SourceSlot, borrowing.Binding.Kind);
            Assert.Null(borrowing.ProjectAsset);
            var card = new EditSlotRef(new EditRef(GoldenBody, "edit-short", "Short body"), borrowing.Slot.Id,
                borrowing.Slot.Input, borrowing.Slot.Domain, borrowing.Slot.MaterialSlotIndex, null, null,
                BindingKind.SourceSlot,
                new EditSlotSource(borrowing.Binding.SourceSlot!.EditDefinitionId,
                    borrowing.Binding.SourceSlot.SlotId), GameMaterialSlotIndex: 0);

            var preview = await ((IEditPageShell)vm).LoadMapPreviewAsync(card);

            Assert.Equal("textures/skin.png", preview?.MissingFile);
            Assert.Null(preview!.Image);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    /// <summary>A card with no file of the mod's behind it keeps the game's own map. Nothing is missing there:
    /// the slot names no file, so there is none to be gone, and the card stands on the install's texture.
    /// </summary>
    [Fact]
    public async Task An_unbound_game_card_claims_nothing_missing_and_keeps_the_game_map()
    {
        using var settings = new SettingsSnapshot();
        string root = Path.Combine(Path.GetTempPath(), "remold-mapstock-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (vm, session) = await MappedWindowAsync(root, AuthoredEditFixtures.WithBorrowedSlot());
            // The same slot as the missing pins, taken back to the game's own value.
            session.ChooseTargetGameValue("edit-long", "slot-base");
            var unbound = session.Slots("edit-long").Single(state => state.Slot.Id == "slot-base");
            Assert.Equal(BindingKind.TargetGameValue, unbound.Binding.Kind);
            var card = new EditSlotRef(new EditRef(GoldenBody, "edit-long", "Long body"), unbound.Slot.Id,
                unbound.Slot.Input, unbound.Slot.Domain, unbound.Slot.MaterialSlotIndex, null, null,
                unbound.Binding.Kind);

            var preview = await ((IEditPageShell)vm).LoadMapPreviewAsync(card);

            Assert.Null(preview?.MissingFile);
            Assert.Equal("body_base", ((IEditPageShell)vm).GameTextureName(card));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public void Overlapping_Blender_prepare_scopes_hold_rescan_until_both_end()
    {
        var vm = new MainWindowViewModel(startLoad: false) { IsScanning = false };
        var first = vm.BeginSessionBlenderPrepare(combined: true);
        var second = vm.BeginSessionBlenderPrepare(combined: true);
        Assert.True(vm.RescanMustWait);

        first.Dispose();
        Assert.True(vm.RescanMustWait);

        second.Dispose();
        Assert.False(vm.RescanMustWait);
        first.Dispose();
        Assert.False(vm.RescanMustWait);
    }

    [Theory]
    [InlineData("disk full", "disk full")]
    [InlineData("The file is locked.", "The file is locked")]
    public void A_publish_failure_says_nothing_was_changed(string reason, string shown) =>
        Assert.Equal(Strings.BlenderPublishFailure(shown), MainWindowViewModel.BlenderPublishFailure(reason));

    /// <summary>A return whose mod was closed while it waited names that mod and says when it lands.</summary>
    [Fact]
    public void A_return_for_a_closed_mod_names_it()
    {
        foreach (string mod in new[] { "Vesna casual", Strings.UntitledModDisplay })
            Assert.Equal(Strings.BlenderReturnModClosed(mod), MainWindowViewModel.BlenderReturnModClosed(mod));
    }

    /// <summary>The base colour card's label, which the map confirmations open with.</summary>
    private static string BaseColorLabel => Remold.Core.Textures.TextureMap.SlotLabel(TargetInputKind.BaseColor, null);

    /// <summary>The two lines a return's own progress is told in. Running work takes the single ellipsis
    /// character, and both name the action rather than the transport behind it.</summary>
    [Fact]
    public void A_returns_own_lines_are_the_words_the_page_uses()
    {
        Assert.EndsWith("…", Strings.BlenderReturnApplying);
    }

    [Fact]
    public void A_returns_final_count_line_includes_unchanged_parts()
    {
        Assert.Equal(Strings.BlenderReturnSummary(Strings.BlenderSentBack_One_One(1, 1)),
            MainWindowViewModel.BlenderReturnCounts(1, 1, 0));
        Assert.Equal(Strings.BlenderReturnSummaryUnchanged(Strings.BlenderSentBack_Other_Other(2, 3),
            Strings.BlenderUnchangedParts_One(1)), MainWindowViewModel.BlenderReturnCounts(2, 3, 1));
        Assert.Equal(Strings.BlenderReturnSummaryUnchanged(Strings.BlenderSentBackNothing,
            Strings.BlenderUnchangedParts_One(1)), MainWindowViewModel.BlenderReturnCounts(0, 0, 1));
        Assert.Equal(Strings.BlenderReturnSummaryUnchanged(Strings.BlenderSentBack_One_Other(1, 0),
            Strings.BlenderUnchangedParts_Other(2)), MainWindowViewModel.BlenderReturnCounts(1, 0, 2));
    }

    /// <summary>A mod on the older project format, opened with no game files to convert it against. The
    /// conversion is the only support that format has, so the open FAILS and the workspace is left exactly
    /// as it was — the modder keeps whatever was open, rather than being handed a page that draws nothing
    /// over a mod that is full.</summary>
    [Fact]
    public async Task AModOnTheOlderFormatWithNoGameFilesDoesNotOpen()
    {
        using var settings = new SettingsSnapshot();
        var root = Path.Combine(Path.GetTempPath(), "remold-released-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var released = new ModProject { RootDir = root };
            released.Info.Name = "Released";
            released.Selection.Add(new SelectionEntry { Character = Character, Outfit = Outfit });
            released.Save();

            var vm = new MainWindowViewModel(startLoad: false);
            var standing = vm.ProjectDocument;

            Assert.False(await vm.OpenModAsync(root));

            Assert.Same(standing, vm.ProjectDocument);
            Assert.True(vm.ShowHome);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    /// <summary>A new mod replaces the document, and the page takes the new session with it. Left holding
    /// the old one it would keep drawing — and writing to — the project the modder just left.</summary>
    [Fact]
    public void StartingANewModEmptiesThePage()
    {
        var vm = new MainWindowViewModel(startLoad: false);
        AuthorPart(vm);
        vm.SelectedStep = WorkflowStep.Edit;
        Assert.True(vm.EditPage.HasNodes);

        vm.NewMod();

        Assert.Empty(vm.EditPage.Nodes);
        Assert.True(vm.EditPage.IsEmpty);
    }
}
