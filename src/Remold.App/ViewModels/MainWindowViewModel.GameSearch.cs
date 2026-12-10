using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Remold.Core;
using Remold.Core.Bundles;
using Remold.Core.Model;
using Remold.Core.Project;
using Remold.Core.Search;
using Remold.Core.Text;
using Remold.Core.Workbench;

namespace Remold.App.ViewModels;

/// <summary>The Game Search tab's host: the install it searches, the roster items it finds, and the one index the
/// session holds for the loaded install.</summary>
public partial class MainWindowViewModel : IGameSearchHost
{
    public GameSearchVm GameSearch { get; }

    /// <summary>The tab's header, counting the items in the mod that only this tab lists.</summary>
    public string GameSearchTabHeader => EditSession.GameModels().Count + EditSession.SingleImages().Count
        + EditSession.Scenes().Count + EditSession.SingleMeshes().Count is var n and > 0
        ? Strings.PickTabGameSearchCount(n) : Strings.PickTabGameSearch;

    private readonly object _searchIndexGate = new();
    private (GameVfs Vfs, GameSearchIndex Index)? _searchIndex;

    /// <summary>Where the index of one catalog version is kept. Tests point it at their own folder.</summary>
    internal Func<string, string> SearchIndexFileFor { get; set; } = LabPaths.GameSearchIndexFile;

    (GameVfs Vfs, string BundleDir)? IGameSearchHost.SearchInstall() =>
        _vfs is { } vfs ? (vfs, vfs.BundleDir) : null;

    bool IGameSearchHost.RosterSettled => !IsScanning;

    string IGameSearchHost.SearchIndexFile(string catalogVersion) => SearchIndexFileFor(catalogVersion);

    GameSearchIndex? IGameSearchHost.HeldSearchIndex(GameVfs vfs)
    {
        lock (_searchIndexGate)
            return _searchIndex is { } held && ReferenceEquals(held.Vfs, vfs) ? held.Index : null;
    }

    void IGameSearchHost.HoldSearchIndex(GameVfs vfs, GameSearchIndex index)
    {
        lock (_searchIndexGate)
        {
            if (!ReferenceEquals(vfs, _vfs)) return;
            _searchIndex = (vfs, index);
        }
        // the parts of the mod's game models can say now which other items share them, and a model of an
        // earlier version can be found again
        _pageDispatch(() =>
        {
            GameModelsSearchable(vfs);
            SingleImagesSearchable(vfs);
            ScenesAndMeshesSearchable(vfs);
            EditPage.Rebuild();
        });
    }

    RosterReach<GameSearchOwner> IGameSearchHost.SearchReach(GameVfs vfs, GameSearchIndex index,
        IReadOnlyList<GameSearchOwner> owners) => ReachFor(index, vfs, owners);

    IReadOnlyList<GameSearchOwner> IGameSearchHost.SearchOwners()
    {
        var owners = new List<GameSearchOwner>();
        var listed = new HashSet<(string, string)>(SubjectIdentityComparer.Instance);
        void Tab(IEnumerable<CharacterVm> rows, string tabName)
        {
            foreach (var character in rows)
                foreach (var outfit in character.Outfits)
                    if (listed.Add((character.Name, outfit.Stem)))
                        owners.Add(new GameSearchOwner(character.Name, outfit.Model, character, outfit, tabName));
        }
        Tab(_allCharacters, Strings.PickTabCharacters);
        Tab(_allEnemies, Strings.PickTabEnemies);
        Tab(_allWeapons, Strings.PickTabWeapons);
        Tab(_allSupportTeams, Strings.PickTabSupportTeams);
        foreach (var character in _roster)
            foreach (var outfit in character.Outfits)
                if (listed.Add((character.Name, outfit.Stem)))
                    owners.Add(new GameSearchOwner(character.Name, outfit, null, null, ""));
        return owners;
    }

    void IGameSearchHost.OpenRosterRow(GameSearchOwner owner)
    {
        if (owner.Tab is not { } tab || owner.Row is not { } row) return;
        OpenSubjectInEdit(tab.IsSingleOutfit ? tab : row);
    }

    partial void OnIsScanningChanged(bool value)
    {
        lock (_searchIndexGate) _searchReach = null;
        GameSearch.RosterChanged();
    }

    // ---- game models -----------------------------------------------------------------------------------

    /// <summary>The model a record names in the loaded install, where it is known; else the record.</summary>
    private GameModelItem Current(GameModelItem record) => KnownGameModel(record)?.Current ?? record;

    /// <summary>The mod's record of the model a row offers, by its root in the loaded install.</summary>
    private GameModelItem? RecordOf(GameModelItem model) =>
        EditSession.GameModels().FirstOrDefault(record => GameModelRules.SameModel(Current(record), model));

    IReadOnlyList<GameModelItem> IGameSearchHost.ModGameModels() =>
        EditSession.GameModels().Select(Current).ToList();

    bool IGameSearchHost.GameModelInMod(GameModelItem model) => RecordOf(model) is not null;

    string? IGameSearchHost.GameModelRefusal(GameModelItem model)
    {
        lock (_gameModelGate)
            return ReferenceEquals(_gameModelInstall, _vfs)
                && _gameModelRefusals.TryGetValue(RootKey(model), out var why) ? why : null;
    }

    bool IGameSearchHost.GameModelHasEdits(GameModelItem model) =>
        RecordOf(model) is { } record
        && EditSession.Snapshot().EditDefinitions.Any(edit => edit.Kind == EditDefinitionKind.Content
            && string.Equals(edit.Target.Subject, record.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(edit.Target.Outfit, record.Name, StringComparison.OrdinalIgnoreCase));

    string? IGameSearchHost.GameModelDetail(GameModelItem model)
    {
        if (_vfs is not { } vfs || SearchIndexHeld(vfs) is not { } index) return null;
        int at = GameModelRules.ModelAt(index, model);
        if (at < 0 || GameModelRules.Distinction(index, at) is not { } distinction) return null;
        var facts = new List<string>
        {
            Catalog.Plural(distinction.Parts, Strings.GameSearchParts_One(distinction.Parts),
                Strings.GameSearchParts_Other(distinction.Parts)),
            Catalog.Plural(distinction.Vertices, Strings.GameSearchVertices_One(distinction.Vertices),
                Strings.GameSearchVertices_Other(distinction.Vertices)),
        };
        if (distinction.Materials is { Count: > 0 } materials) facts.Add(GameSearchVm.Matched(materials));
        if (distinction.Images is { Count: > 0 } images) facts.Add(GameSearchVm.Matched(images));
        return string.Join(" · ", facts);
    }

    /// <summary>Runs once an item from the search has been read and before it is put into the mod, so a test
    /// can stand in for what the modder did meanwhile.</summary>
    internal Action? SearchItemReadForTests { get; set; }

    /// <summary>Read the model through the subject reader, off the UI thread, and put it into the mod where the
    /// reader finds a part. A model it reads no part from is not added, and every row of it says why for the
    /// rest of this install's session.</summary>
    async Task<string?> IGameSearchHost.AddGameModelAsync(GameModelItem model)
    {
        if (_vfs is not { } vfs) return GameFilesGate.Unavailable;
        if (RecordOf(model) is not null) return null;
        if (((IGameSearchHost)this).GameModelRefusal(model) is { } refused) return refused;
        // the item's own identity is minted before the read, so the read is filed under it
        var candidate = new GameModelItem
        {
            Id = model.Id.Length > 0 ? model.Id : Guid.NewGuid().ToString("N"),
            Name = model.Name,
            Root = model.Root,
            Bundles = model.Bundles.ToList(),
        };
        var outfit = GameModelRules.OutfitOf(candidate);
        // the mod the tick was made in: the read takes a while, and the model belongs to no other
        var document = _projectDocument;
        SubjectModel built;
        try
        {
            // the read and the shading of every material it names, both off the UI thread
            built = await Task.Run(() =>
            {
                var read = SubjectModelBuilder.Build(vfs.Catalog, logical => ReadSubjectBundle(vfs, logical), outfit,
                    candidate.Id);
                return read.Parts.Count > 0 ? PrepareCurrentSubject(vfs, read) : read;
            });
        }
        catch (GameFileHeldException) { return GameFilesGate.Held; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            AppLog.Write($"The game model '{model.Name}' couldn't be read", e);
            return Strings.GameSearchModelUnreadable;
        }
        SearchItemReadForTests?.Invoke();
        if (!ReferenceEquals(vfs, _vfs)) return GameFilesGate.Unavailable;
        // another mod was opened, or this one closed, while the model was read: it is added to neither
        if (!ReferenceEquals(document, _projectDocument)) return GameSearchVm.NotAdded;
        if (!built.Parts.Any(part => part.SlotName.Length > 0))
        {
            AppLog.Write($"The game model '{model.Name}' can't be read as an item",
                string.Join(" ", built.Problems.DefaultIfEmpty("It has no parts.")));
            ForgetGameModelAnswers(vfs);
            lock (_gameModelGate) _gameModelRefusals[RootKey(model)] = Strings.GameSearchModelUnreadable;
            return Strings.GameSearchModelUnreadable;
        }
        var record = EditSession.AddGameModel(candidate);
        if (record.Id == candidate.Id)
            _subjectModels.GetOrBuild(record.Id, record.Name, () => built);
        AutoNameFromSubject(record.Name);
        EnsureModRoot();
        SyncSubjectsFromLedger();
        SubjectModelWarmCompleted();
        TryStartRiggedGlbPrewarm();
        return null;
    }

    Task<bool> IGameSearchHost.RemoveGameModelAsync(GameModelItem model) =>
        RecordOf(model) is { } record
            ? RemoveSubjectAsync(record.Id, record.Name, GameModelRules.OutfitOf(record).MeshPrefix,
                SubjectLabel(record.Id, record.Name))
            : Task.FromResult(true);

    async Task IGameSearchHost.OpenGameModelAsync(GameModelItem model)
    {
        var host = (IGameSearchHost)this;
        if (RecordOf(model) is null)
        {
            if (await host.AddGameModelAsync(model) is not null) { GameSearch.ModChanged(); return; }
            GameSearch.ModChanged();
        }
        if (RecordOf(model) is not { } record) return;
        SelectedStep = WorkflowStep.Edit;
        EditPage.SelectSubject(record.Id, record.Name);
    }

    // ---- single images ---------------------------------------------------------------------------------

    /// <summary>The image a record names in the loaded install, where it is known; else the record.</summary>
    private SingleImageItem Current(SingleImageItem record) => KnownSingleImage(record)?.Current ?? record;

    /// <summary>The mod's record of the image a row offers, by its copies in the loaded install.</summary>
    private SingleImageItem? RecordOf(SingleImageItem image) =>
        EditSession.SingleImages().FirstOrDefault(record => SingleImageRules.SameImage(Current(record), image));

    IReadOnlyList<SingleImageItem> IGameSearchHost.ModSingleImages() =>
        EditSession.SingleImages().Select(Current).ToList();

    bool IGameSearchHost.SingleImageInMod(SingleImageItem image) => RecordOf(image) is not null;

    bool IGameSearchHost.SingleImageHasEdits(SingleImageItem image) =>
        RecordOf(image) is { } record
        && EditSession.Snapshot().EditDefinitions.Any(edit => edit.Kind == EditDefinitionKind.Content
            && string.Equals(edit.Target.Subject, record.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(edit.Target.Outfit, record.Name, StringComparison.Ordinal));

    Task<string?> IGameSearchHost.AddSingleImageAsync(SingleImageItem image)
    {
        if (_vfs is null) return Task.FromResult<string?>(GameFilesGate.Unavailable);
        if (RecordOf(image) is not null) return Task.FromResult<string?>(null);
        var record = EditSession.AddSingleImage(image);
        AutoNameFromSubject(record.Name);
        EnsureModRoot();
        SyncSubjectsFromLedger();
        SubjectModelWarmCompleted();
        return Task.FromResult<string?>(null);
    }

    Task<bool> IGameSearchHost.RemoveSingleImageAsync(SingleImageItem image) =>
        RecordOf(image) is { } record
            ? RemoveSubjectAsync(record.Id, record.Name, "", record.Name)
            : Task.FromResult(true);

    async Task IGameSearchHost.OpenSingleImageAsync(SingleImageItem image)
    {
        var host = (IGameSearchHost)this;
        if (RecordOf(image) is null && await host.AddSingleImageAsync(image) is not null) return;
        GameSearch.ModChanged();
        if (RecordOf(image) is not { } record) return;
        SelectedStep = WorkflowStep.Edit;
        EditPage.SelectSubject(record.Id, record.Name);
    }

    /// <summary>Characters-tab rows over hand-built roster characters, wired to the same add and remove a
    /// loaded roster's rows run. Tests only; production fills the tab in the roster load.</summary>
    internal IReadOnlyList<CharacterVm> SetCharactersTabForTest(IEnumerable<Remold.Core.Model.Character> characters) =>
        SetPickTabForTest(Strings.PickTabCharacters, characters);

    /// <summary>One Pick tab's rows, named by the tab's own name, over hand-built roster entries, wired to the
    /// same add and remove a loaded roster's rows run. Tests only.</summary>
    internal IReadOnlyList<CharacterVm> SetPickTabForTest(string tabName, IEnumerable<Remold.Core.Model.Character> entries)
    {
        var rows = entries.Select(character =>
        {
            var row = new CharacterVm(character, OnSubjectToggled, OnCharacterToggled);
            row.Populate(character.Outfits.Select(outfit => (outfit, Enumerable.Empty<string>())));
            return row;
        }).ToList();
        var shown = tabName == Strings.PickTabEnemies ? Enemies
            : tabName == Strings.PickTabWeapons ? Weapons
            : tabName == Strings.PickTabSupportTeams ? SupportTeams
            : Characters;
        if (ReferenceEquals(shown, Enemies)) _allEnemies = rows;
        else if (ReferenceEquals(shown, Weapons)) _allWeapons = rows;
        else if (ReferenceEquals(shown, SupportTeams)) _allSupportTeams = rows;
        else _allCharacters = rows;
        shown.Clear();
        foreach (var row in rows) shown.Add(row);
        return rows;
    }
}
