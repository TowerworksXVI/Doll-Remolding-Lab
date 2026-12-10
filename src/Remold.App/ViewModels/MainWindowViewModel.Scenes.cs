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

/// <summary>Scenes and single meshes in the open mod, put in as items from the Game Search tab. Each resolves
/// by subject and outfit like any roster item, through <see cref="PickOutfit"/>: a scene read whole into its
/// parts, a single mesh into its one. The roster the load read, its caches and the sharing measurement never
/// hold one.</summary>
public partial class MainWindowViewModel
{
    /// <summary>Where each scene record of another game version was found in this install, by record.</summary>
    private readonly Dictionary<string, SceneResolution> _scenesFound = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Where each single mesh record of another game version was found in this install, by record.</summary>
    private readonly Dictionary<string, SingleMeshResolution> _singleMeshesFound = new(StringComparer.OrdinalIgnoreCase);

    private static string RecordKey(SceneItem scene) => $"{scene.Id}\u001f{scene.GameBuild}\u001f{scene.Bundle}";

    private static string RecordKey(SingleMeshItem mesh) =>
        $"{mesh.Id}\u001f{mesh.Mesh.GameBuild}\u001f{mesh.Mesh.LogicalBundle}\u001f{mesh.Mesh.PathId}";

    private static string PlaceKey(SceneItem scene) => $"{scene.GameBuild}\u001f{scene.Bundle}\u001f{scene.Name}";

    private static string PlaceKey(SingleMeshItem mesh) =>
        $"{mesh.Mesh.GameBuild}\u001f{mesh.Mesh.LogicalBundle}\u001f{mesh.Mesh.File}\u001f{mesh.Mesh.PathId}";

    // ---- where a record is in this install ---------------------------------------------------------------

    /// <summary>Where a scene record is in the loaded install, as far as is already known without a read.
    /// Null while unknown.</summary>
    private SceneResolution? KnownScene(SceneItem record)
    {
        if (_vfs is not { } vfs) return null;
        if (string.Equals(record.GameBuild, vfs.CatalogVersion, StringComparison.Ordinal))
            return SceneRules.Find(record, vfs.CatalogVersion, null);
        ForgetGameModelAnswers(vfs);
        lock (_gameModelGate)
            return _scenesFound.TryGetValue(RecordKey(record), out var known) ? known : null;
    }

    /// <summary>Where a scene record is in <paramref name="vfs"/>, reading the stored index of that version where
    /// the record is of another one. Off the UI thread.</summary>
    private SceneResolution ResolveScene(SceneItem record, GameVfs vfs)
    {
        if (string.Equals(record.GameBuild, vfs.CatalogVersion, StringComparison.Ordinal))
            return SceneRules.Find(record, vfs.CatalogVersion, null);
        ForgetGameModelAnswers(vfs);
        lock (_gameModelGate)
            if (_scenesFound.TryGetValue(RecordKey(record), out var known)) return known;
        var found = SceneRules.Find(record, vfs.CatalogVersion, SearchIndexAtHand(vfs));
        lock (_gameModelGate)
            if (ReferenceEquals(_gameModelInstall, vfs)) _scenesFound[RecordKey(record)] = found;
        return found;
    }

    /// <summary>Where a single mesh record is in the loaded install, as far as is known without a read.</summary>
    private SingleMeshResolution? KnownSingleMesh(SingleMeshItem record)
    {
        if (_vfs is not { } vfs) return null;
        if (string.Equals(record.Mesh.GameBuild, vfs.CatalogVersion, StringComparison.Ordinal))
            return SingleMeshRules.Find(record, vfs.CatalogVersion, null);
        ForgetGameModelAnswers(vfs);
        lock (_gameModelGate)
            return _singleMeshesFound.TryGetValue(RecordKey(record), out var known) ? known : null;
    }

    /// <summary>Where a single mesh record is in <paramref name="vfs"/>, reading the stored index of that version
    /// where the record is of another one. Off the UI thread.</summary>
    private SingleMeshResolution ResolveSingleMesh(SingleMeshItem record, GameVfs vfs)
    {
        if (string.Equals(record.Mesh.GameBuild, vfs.CatalogVersion, StringComparison.Ordinal))
            return SingleMeshRules.Find(record, vfs.CatalogVersion, null);
        ForgetGameModelAnswers(vfs);
        lock (_gameModelGate)
            if (_singleMeshesFound.TryGetValue(RecordKey(record), out var known)) return known;
        var found = SingleMeshRules.Find(record, vfs.CatalogVersion, SearchIndexAtHand(vfs));
        lock (_gameModelGate)
            if (ReferenceEquals(_gameModelInstall, vfs)) _singleMeshesFound[RecordKey(record)] = found;
        return found;
    }

    /// <summary>Settle where every scene and single mesh of the open mod is, before anything reads them.</summary>
    private Task ResolveScenesAndMeshesAsync(GameVfs install)
    {
        var scenes = EditSession.Scenes()
            .Where(record => !string.Equals(record.GameBuild, install.CatalogVersion, StringComparison.Ordinal))
            .ToList();
        var meshes = EditSession.SingleMeshes()
            .Where(record => !string.Equals(record.Mesh.GameBuild, install.CatalogVersion, StringComparison.Ordinal))
            .ToList();
        if (scenes.Count == 0 && meshes.Count == 0) return Task.CompletedTask;
        return Task.Run(() =>
        {
            foreach (var record in scenes) ResolveScene(record, install);
            foreach (var record in meshes) ResolveSingleMesh(record, install);
        });
    }

    /// <summary>An index of the loaded version is now held: a scene or single mesh of another version that was
    /// not found for want of one is looked for again, and read again where it is found.</summary>
    private void ScenesAndMeshesSearchable(GameVfs vfs)
    {
        var scenes = EditSession.Scenes().Where(record => KnownScene(record) is { Current: null }).ToList();
        var meshes = EditSession.SingleMeshes().Where(record => KnownSingleMesh(record) is { Current: null }).ToList();
        if (scenes.Count == 0 && meshes.Count == 0) return;
        lock (_gameModelGate)
        {
            foreach (var record in scenes) _scenesFound.Remove(RecordKey(record));
            foreach (var record in meshes) _singleMeshesFound.Remove(RecordKey(record));
        }
        foreach (var record in scenes) _subjectModels.ForgetUnreadable(record.Id, record.Name);
        foreach (var record in meshes) _subjectModels.ForgetUnreadable(record.Id, record.Name);
        if (ReferenceEquals(vfs, _vfs)) _ = WarmSubjectModelsAsync();
    }

    /// <summary>The outfit a scene or single mesh of the open mod is read as, where the install names it.</summary>
    private Outfit? SceneOrMeshOutfit(string subject, string outfit) =>
        EditSession.SceneOf(subject, outfit) is { } scene
            ? KnownScene(scene)?.Current is { } current ? SceneRules.OutfitOf(current) : null
            : EditSession.SingleMeshOf(subject, outfit) is { } mesh && KnownSingleMesh(mesh)?.Current is { } found
                ? SingleMeshRules.OutfitOf(found) : null;

    /// <summary>The sentence the Edit page shows on a scene's or single mesh's row where the install cannot name
    /// it.</summary>
    private string? SceneOrMeshProblem(string subject, string outfit) =>
        EditSession.SceneOf(subject, outfit) is { } scene
            ? KnownScene(scene) is { Current: null } lost ? lost.Problem : null
            : EditSession.SingleMeshOf(subject, outfit) is { } mesh && KnownSingleMesh(mesh) is { Current: null } gone
                ? gone.Problem : null;

    /// <summary>The clause a Build issue ends with for a scene or single mesh this install cannot find. Asked
    /// off the UI thread.</summary>
    private string? SceneOrMeshPlanProblem(TargetPart part)
    {
        if (_vfs is not { } vfs) return null;
        if (EditSession.SceneOf(part.Subject, part.Outfit) is { } scene)
            return ResolveScene(scene, vfs) is { Current: null } lost ? lost.PlanProblem : null;
        return EditSession.SingleMeshOf(part.Subject, part.Outfit) is { } mesh
            && ResolveSingleMesh(mesh, vfs) is { Current: null } gone ? gone.PlanProblem : null;
    }

    // ---- the tab's rows ----------------------------------------------------------------------------------

    /// <summary>Items of this install the subject reader read no part from, by place, with the reason.</summary>
    private readonly Dictionary<string, string> _searchItemRefusals = new(StringComparer.OrdinalIgnoreCase);

    private SceneItem CurrentScene(SceneItem record) => KnownScene(record)?.Current ?? record;
    private SingleMeshItem CurrentMesh(SingleMeshItem record) => KnownSingleMesh(record)?.Current ?? record;

    private SceneItem? RecordOf(SceneItem scene) =>
        EditSession.Scenes().FirstOrDefault(record => SceneRules.SameScene(CurrentScene(record), scene));

    private SingleMeshItem? RecordOf(SingleMeshItem mesh) =>
        EditSession.SingleMeshes().FirstOrDefault(record => SingleMeshRules.SameMesh(CurrentMesh(record), mesh));

    IReadOnlyList<SceneItem> IGameSearchHost.ModScenes() => EditSession.Scenes().Select(CurrentScene).ToList();

    bool IGameSearchHost.SceneInMod(SceneItem scene) => RecordOf(scene) is not null;

    string? IGameSearchHost.SceneRefusal(SceneItem scene) => Refusal("s\u001f" + PlaceKey(scene));

    bool IGameSearchHost.SceneHasEdits(SceneItem scene) =>
        RecordOf(scene) is { } record && HasEdits(record.Id, record.Name);

    string? IGameSearchHost.SceneDetail(SceneItem scene)
    {
        if (_vfs is not { } vfs || SearchIndexHeld(vfs) is not { } index) return null;
        int at = SceneRules.SceneAt(index, scene);
        if (at < 0) return null;
        // every scene's row says how many parts it holds, since ticking it reads them all; where another
        // scene has its name, the line that tells the two apart already starts with that count
        int parts = SceneRules.PartCount(index, at);
        return DistinctionLine(index, at)
            ?? Catalog.Plural(parts, Strings.GameSearchParts_One(parts), Strings.GameSearchParts_Other(parts));
    }

    IReadOnlyList<SingleMeshItem> IGameSearchHost.ModSingleMeshes() =>
        EditSession.SingleMeshes().Select(CurrentMesh).ToList();

    bool IGameSearchHost.SingleMeshInMod(SingleMeshItem mesh) => RecordOf(mesh) is not null;

    string? IGameSearchHost.SingleMeshRefusal(SingleMeshItem mesh) => Refusal("m\u001f" + PlaceKey(mesh));

    bool IGameSearchHost.SingleMeshHasEdits(SingleMeshItem mesh) =>
        RecordOf(mesh) is { } record && HasEdits(record.Id, record.Name);

    private string? Refusal(string key)
    {
        lock (_gameModelGate)
            return ReferenceEquals(_gameModelInstall, _vfs) && _searchItemRefusals.TryGetValue(key, out var why)
                ? why : null;
    }

    private bool HasEdits(string subject, string outfit) =>
        EditSession.Snapshot().EditDefinitions.Any(edit => edit.Kind == EditDefinitionKind.Content
            && string.Equals(edit.Target.Subject, subject, StringComparison.OrdinalIgnoreCase)
            && string.Equals(edit.Target.Outfit, outfit, StringComparison.Ordinal));

    /// <summary>What tells one model's or scene's row apart from the others of its name, from the index.</summary>
    private static string? DistinctionLine(GameSearchIndex index, int model)
    {
        if (GameModelRules.Distinction(index, model) is not { } distinction) return null;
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

    /// <summary>Read an item from the search through the subject reader, off the UI thread, and put it into the
    /// mod where the reader finds a part. One it reads no part from is not added, and every row of it says why
    /// for the rest of this install's session.</summary>
    private async Task<string?> AddSearchItemAsync(Outfit outfit, string id, string name, string refusalKey,
        string unreadable, Action<string> add)
    {
        if (_vfs is not { } vfs) return GameFilesGate.Unavailable;
        if (Refusal(refusalKey) is { } refused) return refused;
        // the mod the tick was made in: the read takes a while, and the item belongs to no other
        var document = _projectDocument;
        SubjectModel built;
        try
        {
            // the read and the shading of every material it names, both off the UI thread: a scene names
            // hundreds of materials
            built = await Task.Run(() =>
            {
                var read = SubjectModelBuilder.Build(vfs.Catalog, logical => ReadSubjectBundle(vfs, logical), outfit, id);
                return read.Parts.Count > 0 ? PrepareCurrentSubject(vfs, read) : read;
            });
        }
        catch (InvalidOperationException) when (!ReferenceEquals(vfs, _vfs)) { return GameFilesGate.Unavailable; }
        catch (GameFileHeldException) { return GameFilesGate.Held; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            AppLog.Write($"'{name}' couldn't be read", e);
            return unreadable;
        }
        SearchItemReadForTests?.Invoke();
        if (!ReferenceEquals(vfs, _vfs)) return GameFilesGate.Unavailable;
        // another mod was opened, or this one closed, while the item was read: it is added to neither
        if (!ReferenceEquals(document, _projectDocument)) return GameSearchVm.NotAdded;
        if (!built.Parts.Any(part => part.SlotName.Length > 0))
        {
            AppLog.Write($"'{name}' can't be read as an item",
                string.Join(" ", built.Problems.DefaultIfEmpty("It has no parts.")));
            ForgetGameModelAnswers(vfs);
            lock (_gameModelGate) _searchItemRefusals[refusalKey] = unreadable;
            return unreadable;
        }
        if (built.Problems.Count > 0)
            AppLog.Write($"'{name}' was read with parts it couldn't read", string.Join(" ", built.Problems));
        add(id);
        // the read is filed under the item's own identity, so the Edit page opens on it with no second read
        _subjectModels.GetOrBuild(id, name, () => built);
        AutoNameFromSubject(name);
        EnsureModRoot();
        SyncSubjectsFromLedger();
        SubjectModelWarmCompleted();
        TryStartRiggedGlbPrewarm();
        return null;
    }

    async Task<string?> IGameSearchHost.AddSceneAsync(SceneItem scene)
    {
        if (RecordOf(scene) is not null) return null;
        // the item's own identity is minted before the read, so the read is filed under it
        var candidate = new SceneItem
        {
            Id = scene.Id.Length > 0 ? scene.Id : Guid.NewGuid().ToString("N"),
            Name = scene.Name, GameBuild = scene.GameBuild, Bundle = scene.Bundle, Bundles = scene.Bundles.ToList(),
        };
        return await AddSearchItemAsync(SceneRules.OutfitOf(candidate), candidate.Id, candidate.Name,
            "s\u001f" + PlaceKey(scene), Strings.GameSearchSceneUnreadable,
            id => EditSession.AddScene(candidate));
    }

    async Task<string?> IGameSearchHost.AddSingleMeshAsync(SingleMeshItem mesh)
    {
        if (RecordOf(mesh) is not null) return null;
        var candidate = new SingleMeshItem
        {
            Id = mesh.Id.Length > 0 ? mesh.Id : Guid.NewGuid().ToString("N"),
            Name = mesh.Name, VertexCount = mesh.VertexCount, Skinned = mesh.Skinned, Mesh = mesh.Mesh,
        };
        return await AddSearchItemAsync(SingleMeshRules.OutfitOf(candidate), candidate.Id, candidate.Name,
            "m\u001f" + PlaceKey(mesh), Strings.GameSearchMeshUnreadable,
            id => EditSession.AddSingleMesh(candidate));
    }

    Task<bool> IGameSearchHost.RemoveSceneAsync(SceneItem scene) =>
        RecordOf(scene) is { } record
            ? RemoveSubjectAsync(record.Id, record.Name, "", record.Name)
            : Task.FromResult(true);

    Task<bool> IGameSearchHost.RemoveSingleMeshAsync(SingleMeshItem mesh) =>
        RecordOf(mesh) is { } record
            ? RemoveSubjectAsync(record.Id, record.Name, "", record.Name)
            : Task.FromResult(true);

    async Task IGameSearchHost.OpenSceneAsync(SceneItem scene)
    {
        var host = (IGameSearchHost)this;
        if (RecordOf(scene) is null && await host.AddSceneAsync(scene) is not null) { GameSearch.ModChanged(); return; }
        GameSearch.ModChanged();
        if (RecordOf(scene) is not { } record) return;
        SelectedStep = WorkflowStep.Edit;
        EditPage.SelectSubject(record.Id, record.Name);
    }

    async Task IGameSearchHost.OpenSingleMeshAsync(SingleMeshItem mesh)
    {
        var host = (IGameSearchHost)this;
        if (RecordOf(mesh) is null && await host.AddSingleMeshAsync(mesh) is not null) { GameSearch.ModChanged(); return; }
        GameSearch.ModChanged();
        if (RecordOf(mesh) is not { } record) return;
        SelectedStep = WorkflowStep.Edit;
        EditPage.SelectSubject(record.Id, record.Name);
    }
}
