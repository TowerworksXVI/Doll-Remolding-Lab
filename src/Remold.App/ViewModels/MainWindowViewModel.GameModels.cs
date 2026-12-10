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
using Remold.App.ViewModels.EditPage;

namespace Remold.App.ViewModels;

/// <summary>Game models in the open mod: prefabs the game ships that no roster tab lists, put in as items from
/// the Game Search tab. Each resolves by subject and outfit like any roster item, through
/// <see cref="PickOutfit"/>; the roster the load read, its caches and the sharing measurement never hold one.</summary>
public partial class MainWindowViewModel
{
    private readonly object _gameModelGate = new();
    private GameVfs? _gameModelInstall;

    /// <summary>Where each record of another game version was found in this install, by record.</summary>
    private readonly Dictionary<string, GameModelResolution> _gameModelsFound = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Models of this install the subject reader read no part from, by root, with the reason.</summary>
    private readonly Dictionary<string, string> _gameModelRefusals = new(StringComparer.OrdinalIgnoreCase);

    private (GameSearchIndex Index, RosterReach<GameSearchOwner> Reach)? _searchReach;

    private static string RecordKey(GameModelItem model) =>
        $"{model.Id}\u001f{model.Root.GameBuild}\u001f{model.Root.LogicalBundle}\u001f{model.Root.PathId}";

    private static string RootKey(GameModelItem model) =>
        $"{model.Root.GameBuild}\u001f{model.Root.LogicalBundle}\u001f{model.Root.PathId}";

    /// <summary>Drop what was learned about game models when the install is read again.</summary>
    private void ForgetGameModelAnswers(GameVfs? install)
    {
        lock (_gameModelGate)
        {
            if (ReferenceEquals(_gameModelInstall, install)) return;
            _gameModelInstall = install;
            _gameModelsFound.Clear();
            _gameModelRefusals.Clear();
            _singleImagesFound.Clear();
            _scenesFound.Clear();
            _singleMeshesFound.Clear();
            _searchItemRefusals.Clear();
        }
    }

    /// <summary>Where a record is in the loaded install, as far as is already known without a read: in its own
    /// game version where it was recorded, in another one as an earlier read found it. Null while unknown.</summary>
    private GameModelResolution? KnownGameModel(GameModelItem record)
    {
        if (_vfs is not { } vfs) return null;
        if (string.Equals(record.Root.GameBuild, vfs.CatalogVersion, StringComparison.Ordinal))
            return GameModelRules.Find(record, vfs.CatalogVersion, null);
        ForgetGameModelAnswers(vfs);
        lock (_gameModelGate)
            return _gameModelsFound.TryGetValue(RecordKey(record), out var known) ? known : null;
    }

    /// <summary>Where a record is in <paramref name="vfs"/>, reading the stored index of that version where
    /// the record is of another one. Off the UI thread: the read takes a second or two.</summary>
    private GameModelResolution ResolveGameModel(GameModelItem record, GameVfs vfs)
    {
        if (string.Equals(record.Root.GameBuild, vfs.CatalogVersion, StringComparison.Ordinal))
            return GameModelRules.Find(record, vfs.CatalogVersion, null);
        ForgetGameModelAnswers(vfs);
        lock (_gameModelGate)
            if (_gameModelsFound.TryGetValue(RecordKey(record), out var known)) return known;
        var found = GameModelRules.Find(record, vfs.CatalogVersion, SearchIndexAtHand(vfs));
        lock (_gameModelGate)
            if (ReferenceEquals(_gameModelInstall, vfs)) _gameModelsFound[RecordKey(record)] = found;
        return found;
    }

    /// <summary>An index of the loaded version is now held: a game model of another version that was not found
    /// for want of one is looked for again, and read again where it is found.</summary>
    private void GameModelsSearchable(GameVfs vfs)
    {
        var waiting = EditSession.GameModels().Where(record => KnownGameModel(record) is { Current: null }).ToList();
        if (waiting.Count == 0) return;
        lock (_gameModelGate)
            foreach (var record in waiting) _gameModelsFound.Remove(RecordKey(record));
        foreach (var record in waiting) _subjectModels.ForgetUnreadable(record.Id, record.Name);
        if (ReferenceEquals(vfs, _vfs)) _ = WarmSubjectModelsAsync();
    }

    /// <summary>Settle where every game model of the open mod is, before anything reads them.</summary>
    private Task ResolveGameModelsAsync(GameVfs install)
    {
        var records = EditSession.GameModels()
            .Where(record => !string.Equals(record.Root.GameBuild, install.CatalogVersion, StringComparison.Ordinal))
            .ToList();
        if (records.Count == 0) return Task.CompletedTask;
        return Task.Run(() => { foreach (var record in records) ResolveGameModel(record, install); });
    }

    /// <summary>The outfit a game model of the open mod is read as, where the install names it.</summary>
    private Outfit? GameModelOutfit(string subject, string outfit) =>
        EditSession.GameModelOf(subject, outfit) is { } record && KnownGameModel(record)?.Current is { } current
            ? GameModelRules.OutfitOf(current) : null;

    public string? ItemProblem(string subject, string outfit) =>
        EditSession.GameModelOf(subject, outfit) is { } record && KnownGameModel(record) is { Current: null } lost
            ? lost.Problem : SingleImageProblem(subject, outfit) ?? SceneOrMeshProblem(subject, outfit);

    /// <summary>The clause a Build issue ends with for a part of a game model this install cannot find; null
    /// for every other part, which the plan's own reasons answer for. Asked off the UI thread.</summary>
    private string? GameModelPlanProblem(TargetPart part) =>
        _vfs is { } vfs && EditSession.GameModelOf(part.Subject, part.Outfit) is { } record
            && ResolveGameModel(record, vfs) is { Current: null } lost ? lost.PlanProblem
            : SingleImagePlanProblem(part) ?? SceneOrMeshPlanProblem(part);

    // ---- the index, held or stored ---------------------------------------------------------------------

    private GameSearchIndex? SearchIndexHeld(GameVfs vfs)
    {
        lock (_searchIndexGate)
            return _searchIndex is { } held && ReferenceEquals(held.Vfs, vfs) ? held.Index : null;
    }

    /// <summary>The index of the loaded version: the one held, else the stored one, read and held. Never a
    /// walk of the game files: only a search builds the index.</summary>
    private GameSearchIndex? SearchIndexAtHand(GameVfs vfs)
    {
        if (SearchIndexHeld(vfs) is { } held) return held;
        var stored = GameSearchIndexStore.TryLoad(SearchIndexFileFor(vfs.CatalogVersion), vfs.CatalogVersion,
            GameSearchIndexStore.ManifestIdentity(vfs.BundleDir));
        if (stored is not null) ((IGameSearchHost)this).HoldSearchIndex(vfs, stored);
        return stored;
    }

    /// <summary>Which roster items reach what, over an index, built once per index and roster.</summary>
    private RosterReach<GameSearchOwner> ReachFor(GameSearchIndex index, GameVfs vfs,
        IReadOnlyList<GameSearchOwner> owners)
    {
        lock (_searchIndexGate)
            if (_searchReach is { } held && ReferenceEquals(held.Index, index)) return held.Reach;
        var reach = RosterReach<GameSearchOwner>.Build(index, vfs.Catalog, owners.Select(owner => (owner.Outfit, owner)));
        lock (_searchIndexGate) _searchReach = (index, reach);
        return reach;
    }

    private RosterReach<GameSearchOwner>? HeldReach(GameSearchIndex index)
    {
        lock (_searchIndexGate)
            return _searchReach is { } held && ReferenceEquals(held.Index, index) ? held.Reach : null;
    }

    // ---- the sharing note ------------------------------------------------------------------------------

    private bool _sharingReachPending;

    /// <summary>The models of an index standing for an item from the search, where the part is one's and the
    /// install names it: a game model's or a scene's own; none for a single mesh or a single image, which no
    /// other item's part uses by definition. Null for a roster item's part, and while the install has not
    /// named the item.</summary>
    private Func<GameSearchIndex, IReadOnlyCollection<int>>? SearchItemModels(TargetPart part)
    {
        if (EditSession.GameModelOf(part.Subject, part.Outfit) is { } record)
            return KnownGameModel(record)?.Current is { } current
                ? index => GameModelRules.ModelAt(index, current) is var at and >= 0
                    ? new[] { GameModelRules.ItemOf(index, at) } : Array.Empty<int>()
                : null;
        if (EditSession.SceneOf(part.Subject, part.Outfit) is { } scene)
            return KnownScene(scene)?.Current is { } found
                ? index => SceneRules.SceneAt(index, found) is var at and >= 0
                    ? new[] { GameModelRules.ItemOf(index, at) } : Array.Empty<int>()
                : null;
        return null;
    }

    /// <summary>The sharing note on a part of an item from the search: how many other items use its mesh or one
    /// of its images, the first few by name on hover, from the index of the loaded version. Where no index of
    /// it is held or stored, the note says the other items are not known; while the stored one is read, or the
    /// part is, there is no note yet. Roster items' parts carry none.</summary>
    public EditSharingNote? PartSharing(TargetPart part)
    {
        if (_vfs is not { } vfs || SearchItemModels(part) is not { } selfOf) return null;
        if (SubjectPartOf(part) is not { } read) return null;
        if (SearchIndexHeld(vfs) is not { } index)
        {
            if (ReferenceEquals(_sharingUnknown, vfs)) return new EditSharingNote(Strings.EditSharingUnknown, null);
            _ = SharingReachAsync(vfs);
            return null;
        }
        if (HeldReach(index) is not { } reach)
        {
            _ = SharingReachAsync(vfs);
            return null;
        }
        var meshes = new List<(string, long, int)>();
        if (read.MeshBundle is { } meshBundle && read.MeshPathId != 0)
            meshes.Add((meshBundle, read.MeshPathId, read.MeshFile));
        var images = read.Materials.SelectMany(material => material.Maps)
            .Where(map => map.PathId != 0 && map.BundleId.Length > 0)
            .Select(map => (map.BundleId, map.PathId, map.File)).Distinct().ToList();
        var others = GameSearchSharing.OthersUsing(reach, meshes, images, selfOf(index));
        if (others.Mesh.Count == 0 && others.Images.Count == 0) return null;
        // what is shared, each half with its own count, so the line claims nothing for an edit that touches
        // only the other half
        var halves = new List<string>();
        if (others.Mesh.Count > 0)
            halves.Add(Catalog.Plural(others.Mesh.Count, Strings.EditSharedMesh_One(others.Mesh.Count),
                Strings.EditSharedMesh_Other(others.Mesh.Count)));
        if (others.Images.Count > 0)
            halves.Add(Catalog.Plural(others.Images.Count, Strings.EditSharedImages_One(others.Images.Count),
                Strings.EditSharedImages_Other(others.Images.Count)));
        var names = others.Mesh.RosterItems.Concat(others.Images.RosterItems).Distinct()
            .Select(owner => SubjectLabel(owner.Character, owner.Outfit.Stem))
            .Concat(others.Mesh.GameModels.Concat(others.Images.GameModels).Distinct()
                .Select(model => index.Models[model].Name))
            .Concat(others.Mesh.Scenes.Concat(others.Images.Scenes).Distinct()
                .Select(scene => index.Models[scene].Name))
            .ToList();
        return new EditSharingNote(string.Join(" · ", halves), GameSearchVm.Matched(names));
    }

    /// <summary>Read the stored index and build the reach the sharing note asks, off the UI thread, then draw the
    /// page again. Where no index is stored for this version, the note says the other items are not known.</summary>
    private async Task SharingReachAsync(GameVfs vfs)
    {
        if (_sharingReachPending || IsScanning) return;
        _sharingReachPending = true;
        try
        {
            var owners = ((IGameSearchHost)this).SearchOwners();
            bool landed = await Task.Run(() =>
            {
                if (SearchIndexAtHand(vfs) is not { } index) return false;
                ReachFor(index, vfs, owners);
                return true;
            });
            if (!ReferenceEquals(vfs, _vfs)) return;
            if (!landed) _sharingUnknown = vfs;
            _pageDispatch(EditPage.Rebuild);
        }
        finally { _sharingReachPending = false; }
    }

    private GameVfs? _sharingUnknown;
}
