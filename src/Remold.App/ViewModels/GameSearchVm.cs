using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Remold.Core;
using Remold.Core.Bundles;
using Remold.Core.Model;
using Remold.Core.Project;
using Remold.Core.Search;
using Remold.Core.Text;

namespace Remold.App.ViewModels;

/// <summary>A roster item as the search reaches it: its identity, and the row of its own tab when the tab lists
/// it. A roster outfit no tab lists still owns its renderers, so they are never offered as anything else, and
/// it answers with no row.</summary>
public sealed record GameSearchOwner(string Character, Outfit Outfit, CharacterVm? Tab, OutfitVm? Row, string TabName);

/// <summary>What the Game Search tab needs from the app: the install it searches, whether the roster is
/// settled, the roster items, where the index is stored, and how an index already read is kept.</summary>
public interface IGameSearchHost
{
    /// <summary>The loaded install and its bundle folder, or null when no game is loaded.</summary>
    (GameVfs Vfs, string BundleDir)? SearchInstall();

    /// <summary>False while the roster is still being read; a search waits for it.</summary>
    bool RosterSettled { get; }

    /// <summary>Every roster item, tab order: Characters, Enemies, Weapons, Support Teams, then the outfits no
    /// tab lists.</summary>
    IReadOnlyList<GameSearchOwner> SearchOwners();

    /// <summary>Where the index of one catalog version is stored.</summary>
    string SearchIndexFile(string catalogVersion);

    /// <summary>The index the app holds for this install, if one has been read.</summary>
    GameSearchIndex? HeldSearchIndex(GameVfs vfs);

    /// <summary>Keep an index read or built for this install.</summary>
    void HoldSearchIndex(GameVfs vfs, GameSearchIndex index);

    /// <summary>Which roster items reach what over <paramref name="index"/>, built once per index and roster.
    /// Off the UI thread.</summary>
    RosterReach<GameSearchOwner> SearchReach(GameVfs vfs, GameSearchIndex index, IReadOnlyList<GameSearchOwner> owners);

    /// <summary>Open a roster row in Edit, as a double-click on its own tab does.</summary>
    void OpenRosterRow(GameSearchOwner owner);

    /// <summary>The game models the open mod holds, each as the loaded install names it where it does.</summary>
    IReadOnlyList<GameModelItem> ModGameModels();

    /// <summary>Whether the open mod holds this model.</summary>
    bool GameModelInMod(GameModelItem model);

    /// <summary>Why this model cannot be put into the mod, or null where it can.</summary>
    string? GameModelRefusal(GameModelItem model);

    /// <summary>What tells this model's row apart from the rows of other game models of its name, or null where
    /// no other has its name or the index of the loaded game version is not held.</summary>
    string? GameModelDetail(GameModelItem model);

    /// <summary>The item of this model has edits in the mod.</summary>
    bool GameModelHasEdits(GameModelItem model);

    /// <summary>Read the model as an item and put it into the mod. Null when it went in, else why not.</summary>
    Task<string?> AddGameModelAsync(GameModelItem model);

    /// <summary>Take the model out of the mod, asking first where it holds edits. False when it stays.</summary>
    Task<bool> RemoveGameModelAsync(GameModelItem model);

    /// <summary>Open the model in Edit, putting it into the mod first, as a double-click on any tab does.</summary>
    Task OpenGameModelAsync(GameModelItem model);

    /// <summary>The single images the open mod holds, each as the loaded install names it where it does.</summary>
    IReadOnlyList<SingleImageItem> ModSingleImages();

    /// <summary>Whether the open mod holds this image.</summary>
    bool SingleImageInMod(SingleImageItem image);

    /// <summary>The item of this image has edits in the mod.</summary>
    bool SingleImageHasEdits(SingleImageItem image);

    /// <summary>Put the image into the mod. Null when it went in, else why not.</summary>
    Task<string?> AddSingleImageAsync(SingleImageItem image);

    /// <summary>Take the image out of the mod, asking first where it holds edits. False when it stays.</summary>
    Task<bool> RemoveSingleImageAsync(SingleImageItem image);

    /// <summary>Open the image in Edit, putting it into the mod first.</summary>
    Task OpenSingleImageAsync(SingleImageItem image);

    /// <summary>The scenes the open mod holds, each as the loaded install names it where it does.</summary>
    IReadOnlyList<SceneItem> ModScenes();

    /// <summary>Whether the open mod holds this scene.</summary>
    bool SceneInMod(SceneItem scene);

    /// <summary>Why this scene cannot be put into the mod, or null where it can.</summary>
    string? SceneRefusal(SceneItem scene);

    /// <summary>What a scene's row says after its kind: how many parts it holds, and what else tells it apart
    /// from another scene of its name. Null where no index of the loaded game version is held.</summary>
    string? SceneDetail(SceneItem scene);

    /// <summary>The item of this scene has edits in the mod.</summary>
    bool SceneHasEdits(SceneItem scene);

    /// <summary>Read the scene as an item and put it into the mod. Null when it went in, else why not.</summary>
    Task<string?> AddSceneAsync(SceneItem scene);

    /// <summary>Take the scene out of the mod, asking first where it holds edits. False when it stays.</summary>
    Task<bool> RemoveSceneAsync(SceneItem scene);

    /// <summary>Open the scene in Edit, putting it into the mod first.</summary>
    Task OpenSceneAsync(SceneItem scene);

    /// <summary>The single meshes the open mod holds, each as the loaded install names it where it does.</summary>
    IReadOnlyList<SingleMeshItem> ModSingleMeshes();

    /// <summary>Whether the open mod holds this mesh.</summary>
    bool SingleMeshInMod(SingleMeshItem mesh);

    /// <summary>Why this mesh cannot be put into the mod, or null where it can.</summary>
    string? SingleMeshRefusal(SingleMeshItem mesh);

    /// <summary>The item of this mesh has edits in the mod.</summary>
    bool SingleMeshHasEdits(SingleMeshItem mesh);

    /// <summary>Read the mesh as an item and put it into the mod. Null when it went in, else why not.</summary>
    Task<string?> AddSingleMeshAsync(SingleMeshItem mesh);

    /// <summary>Take the mesh out of the mod, asking first where it holds edits. False when it stays.</summary>
    Task<bool> RemoveSingleMeshAsync(SingleMeshItem mesh);

    /// <summary>Open the mesh in Edit, putting it into the mod first.</summary>
    Task OpenSingleMeshAsync(SingleMeshItem mesh);
}

/// <summary>
/// The Game Search tab: one query, Meshes or Images, a search that runs on Enter or the button, and a flat list
/// of items, each with one checkbox meaning "this item is in the mod". Above it, the items this tab already
/// put into the mod. The first search of a game version reads
/// every game file into the index (<see cref="GameSearchIndexBuilder"/>) and stores it; later searches and later
/// sessions read the stored one. A roster item's row is that item's own checkbox state on its own tab.
/// </summary>
public sealed partial class GameSearchVm : ObservableObject
{
    /// <summary>How many rows a search shows at most; the tab says so when a search finds more.</summary>
    internal const int RowLimit = 1000;

    /// <summary>How many matched names a row lists before it counts the rest.</summary>
    internal const int NamesShown = 3;

    /// <summary>What an add answers when the item was not added and there is nothing to say about it: the mod
    /// the row was ticked in is no longer the open one. The row unticks and stays usable.</summary>
    internal const string NotAdded = "";

    private readonly IGameSearchHost _host;
    private CancellationTokenSource? _building;

    /// <summary>A search has run and its rows are on show.</summary>
    private bool _showingResults;

    public GameSearchVm(IGameSearchHost host) => _host = host;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand))]
    private string _query = "";

    /// <summary>An emptied query takes the last search's rows away. The mod's own items stay listed above.</summary>
    partial void OnQueryChanged(string value)
    {
        if (value.Trim().Length > 0 || !_showingResults) return;
        ProblemLine = "";
        LimitLine = "";
        ClearResults();
    }

    /// <summary>Images rather than meshes.</summary>
    [ObservableProperty] private bool _searchesImages;

    /// <summary>What the last search found, at most <see cref="RowLimit"/> rows.</summary>
    public ObservableCollection<GameSearchRowVm> Rows { get; } = new();

    /// <summary>The items this tab put into the mod, listed above the search's rows whatever was searched, so
    /// an item stays in reach to untick after the search that found it is replaced. Roster items are not
    /// listed: each has its own tab.</summary>
    public ObservableCollection<GameSearchRowVm> ModRows { get; } = new();

    public bool HasModRows => ModRows.Count > 0;

    /// <summary>The walk that builds the index is running: how many logical bundles it has read, of how many.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadingLine))]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand))]
    private bool _isReading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadingLine))]
    private int _readCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadingLine))]
    private int _readTotal;

    public string ReadingLine => IsReading ? Strings.GameSearchReading(ReadCount, ReadTotal) : "";

    /// <summary>What stopped the last search, or what it found nothing for; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblemLine))]
    private string _problemLine = "";

    public bool HasProblemLine => ProblemLine.Length > 0;

    /// <summary>The limit on what is shown, stated when a search found more items than it shows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLimitLine))]
    private string _limitLine = "";

    public bool HasLimitLine => LimitLine.Length > 0;

    /// <summary>Why the Search button is off, for its hover line; empty while it can run.</summary>
    public string SearchHint => !_host.RosterSettled ? Strings.PickReadingGameFiles
        : _host.SearchInstall() is null ? GameFilesGate.Unavailable : "";

    private bool CanSearch() => !IsReading && Query.Trim().Length > 0 && _host.RosterSettled
        && _host.SearchInstall() is not null;

    /// <summary>The roster or the install changed: rows built against the old one are dropped, and the Search
    /// button asks again whether it can run.</summary>
    public void RosterChanged()
    {
        ProblemLine = "";
        LimitLine = "";
        ClearResults();
        ListModItems();
        SearchCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SearchHint));
    }

    /// <summary>What the mod holds changed: the mod's own items are listed again, and every row of the last
    /// search reads its item's state again.</summary>
    public void ModChanged()
    {
        ListModItems();
        foreach (var row in Rows) row.Refresh();
    }

    /// <summary>The game models, scenes, single meshes and single images the mod holds, with no search. A row
    /// tells itself apart from others of its name from the index of the loaded game version, so where none is
    /// held the stored one is read for it, off the UI thread, and the rows are listed again once it is; where
    /// none is stored the rows have no detail.</summary>
    private void ListModItems()
    {
        foreach (var row in ModRows) row.Detach();
        ModRows.Clear();
        var models = _host.ModGameModels();
        foreach (var model in models)
            ModRows.Add(new GameSearchModelRow(model, "", _host));
        var scenes = _host.ModScenes();
        foreach (var scene in scenes)
            ModRows.Add(new GameSearchSceneRow(scene, "", _host));
        foreach (var mesh in _host.ModSingleMeshes())
            ModRows.Add(new GameSearchMeshRow(mesh, "", null, _host));
        foreach (var image in _host.ModSingleImages())
            ModRows.Add(new GameSearchImageRow(image, "", null, null, _host));
        OnPropertyChanged(nameof(HasModRows));
        if (models.Count + scenes.Count > 0 && _host.SearchInstall() is { } install
            && _host.HeldSearchIndex(install.Vfs) is null)
            _ = ReadStoredIndexAsync(install);
    }

    /// <summary>The install whose stored index the mod's own rows last looked for.</summary>
    private GameVfs? _storedIndexAsked;

    private async Task ReadStoredIndexAsync((GameVfs Vfs, string BundleDir) install)
    {
        if (ReferenceEquals(_storedIndexAsked, install.Vfs)) return;
        _storedIndexAsked = install.Vfs;
        string file = _host.SearchIndexFile(install.Vfs.CatalogVersion);
        var stored = await Task.Run(() =>
        {
            var index = GameSearchIndexStore.TryLoad(file, install.Vfs.CatalogVersion,
                GameSearchIndexStore.ManifestIdentity(install.BundleDir));
            // the rows' detail groups the models by what they draw; that is settled here, not on the UI thread
            if (index is { Models.Count: > 0 }) GameModelRules.ItemOf(index, 0);
            return index;
        });
        if (stored is null || _host.SearchInstall() is not { } now || !ReferenceEquals(now.Vfs, install.Vfs)) return;
        _host.HoldSearchIndex(install.Vfs, stored);
        ListModItems();
    }

    [RelayCommand(CanExecute = nameof(CanSearch))]
    private async Task SearchAsync()
    {
        if (_host.SearchInstall() is not { } install) return;
        string query = Query.Trim();
        var mode = SearchesImages ? SearchMode.Images : SearchMode.Meshes;
        ProblemLine = "";
        LimitLine = "";
        var (index, notStored) = await IndexAsync(install);
        if (index is null) return;

        var owners = _host.SearchOwners();
        var hits = await Task.Run(() =>
        {
            var reach = _host.SearchReach(install.Vfs, index, owners);
            var found = GameSearchQuery.Run(reach, query, mode)
                .Where(hit => hit.Owner is null or { Row: not null, Tab: not null })
                .ToList();
            // an image row tells itself apart from another image row of its name by its size
            var imageNames = found.Where(hit => hit.IsSingleImage)
                .GroupBy(hit => index.Assets[hit.Image].Name, StringComparer.Ordinal)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            // a mesh row tells itself apart from another mesh row of its name by its vertex count
            var meshNames = found.Where(hit => hit.IsSingleMesh)
                .GroupBy(hit => index.Assets[hit.Mesh].Name, StringComparer.Ordinal)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            return found.Select(hit => (hit.Owner,
                    Model: hit.IsGameModel ? GameModelRules.Create(index, hit.Model) : null,
                    Image: hit.IsSingleImage ? SingleImageRules.Create(index, hit.Image) : null,
                    Scene: hit.IsScene ? SceneRules.Create(index, hit.Scene) : null,
                    Mesh: hit.IsSingleMesh ? SingleMeshRules.Create(index, hit.Mesh) : null,
                    Delivery: hit.IsSingleImage ? SingleImageRules.Delivery(index, hit.Image) : SingleImageDelivery.Deliverable,
                    Sized: hit.IsSingleImage && imageNames.Contains(index.Assets[hit.Image].Name)
                        || hit.IsSingleMesh && meshNames.Contains(index.Assets[hit.Mesh].Name),
                    hit.Matched))
                .ToList();
        });

        _showingResults = true;
        ClearRows();
        foreach (var hit in hits.Take(RowLimit))
            Rows.Add(hit.Owner is { Row: { } row, Tab: { } tab } owner
                ? new GameSearchRosterRow(owner, tab, row, Matched(hit.Matched))
                : hit.Image is { } image
                    ? new GameSearchImageRow(image, Matched(hit.Matched),
                        hit.Sized ? Strings.GameSearchImageSize(image.Width, image.Height) : null,
                        Refusal(hit.Delivery), _host)
                    : hit.Scene is { } scene
                        ? new GameSearchSceneRow(scene, Matched(hit.Matched), _host)
                        : hit.Mesh is { } mesh
                            ? new GameSearchMeshRow(mesh, Matched(hit.Matched),
                                hit.Sized ? Catalog.Plural(mesh.VertexCount, Strings.GameSearchVertices_One(mesh.VertexCount),
                                    Strings.GameSearchVertices_Other(mesh.VertexCount)) : null, _host)
                            : new GameSearchModelRow(hit.Model!, Matched(hit.Matched), _host));
        ProblemLine = notStored ?? (hits.Count == 0 ? Strings.PickNoMatch(query) : "");
        if (hits.Count > RowLimit) LimitLine = Strings.GameSearchLimit(RowLimit, hits.Count);
    }

    /// <summary>Stop the walk that builds the index. It stores nothing.</summary>
    [RelayCommand]
    private void CancelReading() => _building?.Cancel();

    /// <summary>The index for this install: the one already held, else the stored one, else one built by a
    /// walk of every game file and stored. Null, with the tab saying why, when the walk could not finish. A
    /// walk that finished and could not be stored is searched, with the sentence that says so.</summary>
    private async Task<(GameSearchIndex? Index, string? NotStored)> IndexAsync((GameVfs Vfs, string BundleDir) install)
    {
        if (_host.HeldSearchIndex(install.Vfs) is { } held) return (held, null);
        string file = _host.SearchIndexFile(install.Vfs.CatalogVersion);
        string identity = GameSearchIndexStore.ManifestIdentity(install.BundleDir);
        var stored = await Task.Run(() => GameSearchIndexStore.TryLoad(file, install.Vfs.CatalogVersion, identity));
        if (stored is not null)
        {
            _host.HoldSearchIndex(install.Vfs, stored);
            return (stored, null);
        }

        using var cancel = new CancellationTokenSource();
        _building = cancel;
        ReadCount = 0;
        ReadTotal = install.Vfs.Manifest.EntryCount;
        IsReading = true;
        try
        {
            var progress = new Progress<int>(n => ReadCount = Math.Max(ReadCount, n));
            var build = await Task.Run(() =>
                GameSearchIndexBuilder.Build(install.BundleDir, install.Vfs, progress, cancel.Token));
            if (build.Index is null)
            {
                AppLog.Write("The game search couldn't read every game file",
                    string.Join(Environment.NewLine, build.Problems));
                ProblemLine = Strings.GameSearchFilesUnreadable;
                return (null, null);
            }
            string? notStored = null;
            try { await Task.Run(() => GameSearchIndexStore.Save(file, build.Index, identity)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                AppLog.Write("The game search index couldn't be stored", e);
                notStored = Strings.GameSearchNotStored;
            }
            _host.HoldSearchIndex(install.Vfs, build.Index);
            return (build.Index, notStored);
        }
        catch (OperationCanceledException)
        {
            ProblemLine = Strings.GameSearchStopped;
            return (null, null);
        }
        catch (GameFileHeldException)
        {
            ProblemLine = GameFilesGate.Held;
            return (null, null);
        }
        finally
        {
            _building = null;
            IsReading = false;
        }
    }

    /// <summary>Why an image cannot be put into a mod, or null where it can.</summary>
    private static string? Refusal(SingleImageDelivery delivery) => delivery switch
    {
        SingleImageDelivery.NoOfflineHash => Strings.GameSearchImageNoHash,
        SingleImageDelivery.NotEditable => Strings.GameSearchImageNotEditable,
        _ => null,
    };

    /// <summary>The names under a row: the first few, then how many more.</summary>
    internal static string Matched(IReadOnlyList<string> names) =>
        names.Count <= NamesShown
            ? string.Join(Remold.Core.CoreStrings.ListSeparator, names)
            : Strings.GameSearchMoreNames(string.Join(Remold.Core.CoreStrings.ListSeparator, names.Take(NamesShown)),
                names.Count - NamesShown);

    private void ClearRows()
    {
        foreach (var row in Rows) row.Detach();
        Rows.Clear();
    }

    /// <summary>Take the last search's rows away.</summary>
    private void ClearResults()
    {
        _showingResults = false;
        ClearRows();
    }

    /// <summary>Open a row's item in Edit.</summary>
    public void Open(GameSearchRowVm row)
    {
        if (row is GameSearchRosterRow roster) _host.OpenRosterRow(roster.Owner);
        else if (row is GameSearchModelRow { CanTick: true } model) _ = _host.OpenGameModelAsync(model.Model);
        else if (row is GameSearchImageRow { CanTick: true } image) _ = _host.OpenSingleImageAsync(image.Image);
        else if (row is GameSearchSceneRow { CanTick: true } scene) _ = _host.OpenSceneAsync(scene.Scene);
        else if (row is GameSearchMeshRow { CanTick: true } mesh) _ = _host.OpenSingleMeshAsync(mesh.Mesh);
    }
}

/// <summary>One result row: one item, one checkbox meaning "this item is in the mod", what the item is, and the
/// names that matched the query.</summary>
public abstract partial class GameSearchRowVm : ObservableObject
{
    protected GameSearchRowVm(string name, string kind, string matched, string? detail = null)
    {
        Name = name;
        Kind = kind;
        Matched = matched;
        Detail = detail ?? "";
    }

    public string Name { get; }

    /// <summary>What tells the row apart from others of its name, after its kind; empty where nothing needs
    /// to.</summary>
    public string Detail { get; }

    public bool HasDetail => Detail.Length > 0;

    /// <summary>What the item is: the name of a roster item's own tab, or the kind of an item only this tab
    /// offers.</summary>
    public string Kind { get; }

    public string Matched { get; }
    public bool HasMatched => Matched.Length > 0;

    /// <summary>The item is in the mod. Setting it adds or removes the item as its own checkbox does.</summary>
    public abstract bool IsInMod { get; set; }

    public abstract bool HasEdits { get; }

    /// <summary>The item can be added; false greys the checkbox, with <see cref="TickTip"/> saying why.</summary>
    public virtual bool CanTick => true;

    public virtual string? TickTip => null;

    /// <summary>Stop following the item's state; the row is no longer shown.</summary>
    public virtual void Detach() { }

    /// <summary>Read the item's state again.</summary>
    public virtual void Refresh() { }
}

/// <summary>A game model's row. Ticking it reads the model as an item and puts it into the mod; a model whose
/// parts cannot be read is not added, and its checkbox greys with the reason as its hover line. Unticking it
/// takes the item out, asking first where it holds edits, as every tab does.</summary>
public sealed class GameSearchModelRow : GameSearchRowVm
{
    private readonly IGameSearchHost _host;
    private bool _inMod;
    private bool _busy;
    private string? _refusal;

    public GameSearchModelRow(GameModelItem model, string matched, IGameSearchHost host)
        : base(model.Name, Strings.GameSearchKindGameModel, matched, host.GameModelDetail(model))
    {
        Model = model;
        _host = host;
        _inMod = host.GameModelInMod(model);
        _refusal = _inMod ? null : host.GameModelRefusal(model);
    }

    /// <summary>The model as the index of the loaded game version names it.</summary>
    public GameModelItem Model { get; }

    public override bool IsInMod
    {
        get => _inMod;
        set
        {
            if (value == _inMod || _busy) return;
            _ = value ? AddAsync() : RemoveAsync();
        }
    }

    public override bool HasEdits => _inMod && _host.GameModelHasEdits(Model);
    public override bool CanTick => !_busy && (_inMod || _refusal is null);
    public override string? TickTip => _inMod ? null : _refusal;

    private async Task AddAsync()
    {
        SetBusy(true, inMod: true);
        string? refusal;
        try { refusal = await _host.AddGameModelAsync(Model); }
        catch (Exception e)
        {
            // whatever stopped the add, the row says the model was not read and takes ticks again
            AppLog.Write($"Couldn't add the game model '{Name}'", e);
            refusal = Strings.GameSearchModelUnreadable;
        }
        _refusal = refusal is { Length: > 0 } ? refusal : null;
        SetBusy(false, inMod: refusal is null);
    }

    private async Task RemoveAsync()
    {
        SetBusy(true, inMod: false);
        bool removed = await _host.RemoveGameModelAsync(Model);
        SetBusy(false, inMod: !removed);
    }

    private void SetBusy(bool busy, bool inMod)
    {
        _busy = busy;
        _inMod = inMod;
        Raise();
    }

    public override void Refresh()
    {
        if (_busy) return;
        _inMod = _host.GameModelInMod(Model);
        if (!_inMod) _refusal ??= _host.GameModelRefusal(Model);
        Raise();
    }

    private void Raise()
    {
        OnPropertyChanged(nameof(IsInMod));
        OnPropertyChanged(nameof(CanTick));
        OnPropertyChanged(nameof(TickTip));
        OnPropertyChanged(nameof(HasEdits));
    }
}

/// <summary>A row of an item the subject reader reads when it is ticked: a scene or a single mesh. Ticking it
/// reads the item and puts it into the mod; one whose parts cannot be read is not added, and its checkbox greys
/// with the reason as its hover line. Unticking it takes the item out, asking first where it holds edits, as
/// every tab does.</summary>
public abstract class GameSearchReadRow : GameSearchRowVm
{
    private bool _inMod;
    private bool _busy;
    private string? _refusal;

    protected GameSearchReadRow(string name, string kind, string matched, string? detail)
        : base(name, kind, matched, detail) { }

    /// <summary>Read the row's state off the host; called once the row's item is in place.</summary>
    protected void Start()
    {
        _inMod = InMod();
        _refusal = _inMod ? null : RefusalOf();
    }

    protected abstract bool InMod();
    protected abstract string? RefusalOf();
    protected abstract bool ItemHasEdits();
    protected abstract Task<string?> AddItemAsync();
    protected abstract Task<bool> RemoveItemAsync();

    /// <summary>What the row says when its item could not be read.</summary>
    protected abstract string Unreadable { get; }

    public override bool IsInMod
    {
        get => _inMod;
        set
        {
            if (value == _inMod || _busy) return;
            _ = value ? AddAsync() : RemoveAsync();
        }
    }

    public override bool HasEdits => _inMod && ItemHasEdits();
    public override bool CanTick => !_busy && (_inMod || _refusal is null);
    public override string? TickTip => _inMod ? null : _refusal;

    private async Task AddAsync()
    {
        SetBusy(true, inMod: true);
        string? refusal;
        try { refusal = await AddItemAsync(); }
        catch (Exception e)
        {
            // whatever stopped the add, the row says the item was not read and takes ticks again
            AppLog.Write($"Couldn't add '{Name}'", e);
            refusal = Unreadable;
        }
        _refusal = refusal is { Length: > 0 } ? refusal : null;
        SetBusy(false, inMod: refusal is null);
    }

    private async Task RemoveAsync()
    {
        SetBusy(true, inMod: false);
        bool removed = await RemoveItemAsync();
        SetBusy(false, inMod: !removed);
    }

    private void SetBusy(bool busy, bool inMod)
    {
        _busy = busy;
        _inMod = inMod;
        Raise();
    }

    public override void Refresh()
    {
        if (_busy) return;
        _inMod = InMod();
        if (!_inMod) _refusal ??= RefusalOf();
        Raise();
    }

    private void Raise()
    {
        OnPropertyChanged(nameof(IsInMod));
        OnPropertyChanged(nameof(CanTick));
        OnPropertyChanged(nameof(TickTip));
        OnPropertyChanged(nameof(HasEdits));
    }
}

/// <summary>A scene's row: the kind word Scene, how many parts it holds, and what else tells it apart from
/// another scene of its name.</summary>
public sealed class GameSearchSceneRow : GameSearchReadRow
{
    private readonly IGameSearchHost _host;

    public GameSearchSceneRow(SceneItem scene, string matched, IGameSearchHost host)
        : base(scene.Name, Strings.GameSearchKindScene, matched, host.SceneDetail(scene))
    {
        Scene = scene;
        _host = host;
        Start();
    }

    /// <summary>The scene as the index of the loaded game version names it.</summary>
    public SceneItem Scene { get; }

    protected override bool InMod() => _host.SceneInMod(Scene);
    protected override string? RefusalOf() => _host.SceneRefusal(Scene);
    protected override bool ItemHasEdits() => _host.SceneHasEdits(Scene);
    protected override Task<string?> AddItemAsync() => _host.AddSceneAsync(Scene);
    protected override string Unreadable => Strings.GameSearchSceneUnreadable;
    protected override Task<bool> RemoveItemAsync() => _host.RemoveSceneAsync(Scene);
}

/// <summary>A single mesh's row: the kind word Mesh, and its vertex count where another mesh row has its
/// name.</summary>
public sealed class GameSearchMeshRow : GameSearchReadRow
{
    private readonly IGameSearchHost _host;

    public GameSearchMeshRow(SingleMeshItem mesh, string matched, string? detail, IGameSearchHost host)
        : base(mesh.Name, Strings.GameSearchKindMesh, matched, detail)
    {
        Mesh = mesh;
        _host = host;
        Start();
    }

    /// <summary>The mesh as the index of the loaded game version names it.</summary>
    public SingleMeshItem Mesh { get; }

    protected override bool InMod() => _host.SingleMeshInMod(Mesh);
    protected override string? RefusalOf() => _host.SingleMeshRefusal(Mesh);
    protected override bool ItemHasEdits() => _host.SingleMeshHasEdits(Mesh);
    protected override Task<string?> AddItemAsync() => _host.AddSingleMeshAsync(Mesh);
    protected override string Unreadable => Strings.GameSearchMeshUnreadable;
    protected override Task<bool> RemoveItemAsync() => _host.RemoveSingleMeshAsync(Mesh);
}

/// <summary>A single image's row: an image no part of any item binds, an item of its own. Ticking it puts the
/// image into the mod; an image a mod cannot carry greys the checkbox with the reason as its hover line.
/// Unticking it takes the item out, asking first where it holds edits, as every tab does.</summary>
public sealed class GameSearchImageRow : GameSearchRowVm
{
    private readonly IGameSearchHost _host;
    private readonly string? _refusal;
    private bool _inMod;
    private bool _busy;

    public GameSearchImageRow(SingleImageItem image, string matched, string? detail, string? refusal,
        IGameSearchHost host)
        : base(image.Name, Strings.GameSearchKindImage, matched, detail)
    {
        Image = image;
        _host = host;
        _refusal = refusal;
        _inMod = host.SingleImageInMod(image);
    }

    /// <summary>The image as the index of the loaded game version names it.</summary>
    public SingleImageItem Image { get; }

    public override bool IsInMod
    {
        get => _inMod;
        set
        {
            if (value == _inMod || _busy) return;
            _ = value ? AddAsync() : RemoveAsync();
        }
    }

    public override bool HasEdits => _inMod && _host.SingleImageHasEdits(Image);
    public override bool CanTick => !_busy && (_inMod || _refusal is null);
    public override string? TickTip => _inMod ? null : _refusal;

    private async Task AddAsync()
    {
        SetBusy(true, inMod: true);
        string? refusal = await _host.AddSingleImageAsync(Image);
        SetBusy(false, inMod: refusal is null);
    }

    private async Task RemoveAsync()
    {
        SetBusy(true, inMod: false);
        bool removed = await _host.RemoveSingleImageAsync(Image);
        SetBusy(false, inMod: !removed);
    }

    private void SetBusy(bool busy, bool inMod)
    {
        _busy = busy;
        _inMod = inMod;
        Raise();
    }

    public override void Refresh()
    {
        if (_busy) return;
        _inMod = _host.SingleImageInMod(Image);
        Raise();
    }

    private void Raise()
    {
        OnPropertyChanged(nameof(IsInMod));
        OnPropertyChanged(nameof(CanTick));
        OnPropertyChanged(nameof(TickTip));
        OnPropertyChanged(nameof(HasEdits));
    }
}

/// <summary>A roster item's row. Its checkbox IS the item's checkbox on its own tab: it reads and sets that
/// row's state, so ticking either shows on both at once, and unticking runs the tab's own remove, which asks
/// first where the item holds edits.</summary>
public sealed class GameSearchRosterRow : GameSearchRowVm
{
    private readonly CharacterVm _tab;
    private readonly OutfitVm _row;

    public GameSearchRosterRow(GameSearchOwner owner, CharacterVm tab, OutfitVm row, string matched)
        : base(NameOf(tab, row), owner.TabName, matched)
    {
        Owner = owner;
        _tab = tab;
        _row = row;
        _row.PropertyChanged += OnRowChanged;
    }

    public GameSearchOwner Owner { get; }

    /// <summary>The way the item's own tab names it: a one-outfit row by its name, an outfit of a group by the
    /// group's name and its own label.</summary>
    private static string NameOf(CharacterVm tab, OutfitVm row) => tab.IsSingleOutfit
        ? tab.DisplayName
        : $"{tab.DisplayName}  ·  {row.Label}";

    public override bool IsInMod
    {
        get => _row.IsInMod;
        set
        {
            if (_row.IsInMod == value) return;
            _row.IsInMod = value;
            _tab.RefreshSubjectState();
        }
    }

    public override bool HasEdits => _row.HasEdits;

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OutfitVm.IsInMod)) OnPropertyChanged(nameof(IsInMod));
        else if (e.PropertyName == nameof(OutfitVm.HasEdits)) OnPropertyChanged(nameof(HasEdits));
    }

    public override void Detach() => _row.PropertyChanged -= OnRowChanged;
}
