using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Remold.Core.Bundles;
using Remold.Core.Project;
using Remold.Core.Search;
using Remold.Core.Workbench;
using Remold.App.ViewModels.EditPage;

namespace Remold.App.ViewModels;

/// <summary>Single images in the open mod: images the game ships that no part of any item binds, put in as
/// items of one part with one image and no mesh. Such an item has no model to read: its one part is its image,
/// found where the record says in the game version it was added in, and again by name, size and format through
/// the index of any other.</summary>
public partial class MainWindowViewModel
{
    /// <summary>Where each record of another game version was found in this install, by record.</summary>
    private readonly Dictionary<string, SingleImageResolution> _singleImagesFound = new(StringComparer.OrdinalIgnoreCase);

    private static string RecordKey(SingleImageItem image) =>
        $"{image.Id}\u001f{(image.Images.Count > 0 ? image.Images[0].GameBuild : "")}";

    private static bool OfBuild(SingleImageItem image, string build) =>
        image.Images.Count > 0 && string.Equals(image.Images[0].GameBuild, build, StringComparison.Ordinal);

    /// <summary>Where a record is in the loaded install, as far as is known without a read. Null while
    /// unknown.</summary>
    private SingleImageResolution? KnownSingleImage(SingleImageItem record)
    {
        if (_vfs is not { } vfs) return null;
        if (OfBuild(record, vfs.CatalogVersion)) return SingleImageRules.Find(record, vfs.CatalogVersion, null);
        ForgetGameModelAnswers(vfs);
        lock (_gameModelGate)
            return _singleImagesFound.TryGetValue(RecordKey(record), out var known) ? known : null;
    }

    /// <summary>Where a record is in <paramref name="vfs"/>, reading the stored index of that version where the
    /// record is of another one. Off the UI thread.</summary>
    private SingleImageResolution ResolveSingleImage(SingleImageItem record, GameVfs vfs)
    {
        if (OfBuild(record, vfs.CatalogVersion)) return SingleImageRules.Find(record, vfs.CatalogVersion, null);
        ForgetGameModelAnswers(vfs);
        lock (_gameModelGate)
            if (_singleImagesFound.TryGetValue(RecordKey(record), out var known)) return known;
        var found = SingleImageRules.Find(record, vfs.CatalogVersion, SearchIndexAtHand(vfs));
        lock (_gameModelGate)
            if (ReferenceEquals(_gameModelInstall, vfs)) _singleImagesFound[RecordKey(record)] = found;
        return found;
    }

    /// <summary>The single image an item of the open mod is, as the loaded install names it; null where the
    /// item is none, or the install does not name it (yet).</summary>
    private SingleImageItem? CurrentSingleImage(string subject, string outfit) =>
        EditSession.SingleImageOf(subject, outfit) is { } record && KnownSingleImage(record)?.Current is { } current
            ? current : null;

    /// <summary>How far the install is with a single image item: answered where it names the image, settled
    /// without it where it does not, read while a record of another version waits. Null for every other
    /// item.</summary>
    private EditSubjectRead? SingleImageRead(string subject, string outfit)
    {
        if (EditSession.SingleImageOf(subject, outfit) is not { } record) return null;
        if (_vfs is null) return IsScanning ? EditSubjectRead.Reading : EditSubjectRead.Unavailable;
        return KnownSingleImage(record) switch
        {
            { Current: not null } => EditSubjectRead.Answered,
            { Current: null } => EditSubjectRead.Unreadable,
            _ => EditSubjectRead.Reading,
        };
    }

    /// <summary>A single image's one map, read where its first copy is. An image whose name the export list
    /// covers has none to read, as any item's.</summary>
    private SubjectMap? SingleImageMap(TargetPart part) =>
        CurrentSingleImage(part.Subject, part.Outfit) is { Images.Count: > 0 } image
            && !Remold.Core.Export.ExportBlacklist.IsBlocked(image.Name)
            ? new SubjectMap("", image.Images[0].Name ?? image.Name, image.Images[0].LogicalBundle,
                image.Images[0].PathId, image.Images[0].File)
            : null;

    /// <summary>Settle where every single image of the open mod is, before anything reads them, and redraw
    /// both pages on the answer: it is the news that ends the wait on those items.</summary>
    private async Task ResolveSingleImagesAsync(GameVfs install)
    {
        var records = EditSession.SingleImages().Where(record => !OfBuild(record, install.CatalogVersion)).ToList();
        if (records.Count == 0) return;
        await Task.Run(() => { foreach (var record in records) ResolveSingleImage(record, install); });
        _pageDispatch(ForgetResolvedParts);
        SubjectModelWarmCompleted();
    }

    /// <summary>Drop every part's install answer, the page's and the resolver's, where an item has become
    /// readable that read as absent: a single image found again once the game is searched.</summary>
    private void ForgetResolvedParts()
    {
        lock (_editResolverGate)
        {
            _resolvedPartCache.Clear();
            _editResolver = null;
        }
        EditPage.ForgetInstallReads();
    }

    /// <summary>An index of the loaded version is now held: a single image of another version that was not
    /// found for want of one is looked for again.</summary>
    private void SingleImagesSearchable(GameVfs vfs)
    {
        var waiting = EditSession.SingleImages().Where(record => KnownSingleImage(record) is { Current: null }).ToList();
        if (waiting.Count == 0) return;
        lock (_gameModelGate)
            foreach (var record in waiting) _singleImagesFound.Remove(RecordKey(record));
        _ = Task.Run(() => { foreach (var record in waiting) ResolveSingleImage(record, vfs); })
            .ContinueWith(_ => _pageDispatch(() =>
            {
                ForgetResolvedParts();
                EditPage.Rebuild();
            }), TaskScheduler.Default);
    }

    /// <summary>The sentence the Edit page shows on a single image's row where the install cannot name it.</summary>
    private string? SingleImageProblem(string subject, string outfit) =>
        EditSession.SingleImageOf(subject, outfit) is { } record && KnownSingleImage(record) is { Current: null } lost
            ? lost.Problem : null;

    /// <summary>The clause a Build issue ends with for a single image this install cannot find. Asked off the
    /// UI thread.</summary>
    private string? SingleImagePlanProblem(TargetPart part) =>
        _vfs is { } vfs && EditSession.SingleImageOf(part.Subject, part.Outfit) is { } record
            && ResolveSingleImage(record, vfs) is { Current: null } lost ? lost.PlanProblem : null;
}
