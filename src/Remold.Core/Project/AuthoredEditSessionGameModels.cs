using System;
using System.Collections.Generic;
using System.Linq;

namespace Remold.Core.Project;

/// <summary>Game models and single images held as items. Each is an item like any other: its parts, edits and placements are the
/// ones every item has, and taking it out is <see cref="ForgetSubject(string, string)"/>, which drops its record
/// with it. What this adds is the record that reaches the model with no search.</summary>
public sealed partial class AuthoredEditSession
{
    /// <summary>Put one game model into the mod and select it, as ticking a roster item does, and answer the
    /// record it is held as. The same model (the same root in the same game build) already in the mod is that
    /// item, and nothing changes. A record with no id, or with one the mod already holds, is given one.
    /// Selecting it makes no edit.</summary>
    public GameModelItem AddGameModel(GameModelItem model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (string.IsNullOrWhiteSpace(model.Name))
            throw new ArgumentException("a game model needs a name", nameof(model));
        GameModelItem? held = null;
        Change(project =>
        {
            project.GameModels ??= new List<GameModelItem>();
            held = project.GameModels.FirstOrDefault(candidate => SameRoot(candidate, model));
            if (held is not null) return;
            var added = Clone(model);
            if (string.IsNullOrWhiteSpace(added.Id)
                || project.GameModels.Any(candidate => SameName(candidate.Id, added.Id)))
                added.Id = Guid.NewGuid().ToString("N");
            project.GameModels.Add(added);
            held = added;
            var index = project.WorkspaceIndex ?? new AuthoredWorkspaceIndex();
            if (!index.Selection.Any(entry => IsItem(added, entry.Character, entry.Outfit)))
                index.Selection.Add(new SelectionEntry { Character = added.Id, Outfit = added.Name });
            SetWorkspaceIndex(project, index);
            project.Schema = AuthoredProject.SchemaFor(project);
        });
        return Clone(held!);
    }

    /// <summary>Every game model in the mod, in the order they were added.</summary>
    public IReadOnlyList<GameModelItem> GameModels()
    {
        lock (_gate) return (_project.GameModels ?? new List<GameModelItem>()).Select(Clone).ToArray();
    }

    /// <summary>The game model whose item is (<paramref name="subject"/>, <paramref name="outfit"/>), or null
    /// when that item is not one.</summary>
    public GameModelItem? GameModelOf(string subject, string outfit)
    {
        lock (_gate)
            return _project.GameModels?.FirstOrDefault(model => IsItem(model, subject, outfit)) is { } held
                ? Clone(held) : null;
    }

    private static void ForgetGameModel(AuthoredProject project, string subject, string outfit)
    {
        if (project.GameModels is null) return;
        project.GameModels.RemoveAll(model => IsItem(model, subject, outfit));
        if (project.GameModels.Count == 0) project.GameModels = null;
        project.Schema = AuthoredProject.SchemaFor(project);
    }

    /// <summary>Put one single image into the mod and select it, and answer the record it is held as. The same
    /// image (the same copies in the same game build) already in the mod is that item, and nothing changes. A
    /// record with no id, or with one the mod already holds, is given one. Selecting it makes no edit.</summary>
    public SingleImageItem AddSingleImage(SingleImageItem image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (string.IsNullOrWhiteSpace(image.Name) || image.Images.Count == 0)
            throw new ArgumentException("a single image needs a name and an image", nameof(image));
        SingleImageItem? held = null;
        Change(project =>
        {
            project.SingleImages ??= new List<SingleImageItem>();
            held = project.SingleImages.FirstOrDefault(candidate => SameImage(candidate, image));
            if (held is not null) return;
            var added = Clone(image);
            if (string.IsNullOrWhiteSpace(added.Id)
                || project.SingleImages.Any(candidate => SameName(candidate.Id, added.Id)))
                added.Id = Guid.NewGuid().ToString("N");
            project.SingleImages.Add(added);
            held = added;
            var index = project.WorkspaceIndex ?? new AuthoredWorkspaceIndex();
            if (!index.Selection.Any(entry => IsItem(added, entry.Character, entry.Outfit)))
                index.Selection.Add(new SelectionEntry { Character = added.Id, Outfit = added.Name });
            SetWorkspaceIndex(project, index);
            project.Schema = AuthoredProject.SchemaFor(project);
        });
        return Clone(held!);
    }

    /// <summary>Every single image in the mod, in the order they were added.</summary>
    public IReadOnlyList<SingleImageItem> SingleImages()
    {
        lock (_gate) return (_project.SingleImages ?? new List<SingleImageItem>()).Select(Clone).ToArray();
    }

    /// <summary>The single image whose item is (<paramref name="subject"/>, <paramref name="outfit"/>), or null
    /// when that item is not one.</summary>
    public SingleImageItem? SingleImageOf(string subject, string outfit)
    {
        lock (_gate)
            return _project.SingleImages?.FirstOrDefault(image => IsItem(image, subject, outfit)) is { } held
                ? Clone(held) : null;
    }

    private static void ForgetSingleImage(AuthoredProject project, string subject, string outfit)
    {
        if (project.SingleImages is null) return;
        project.SingleImages.RemoveAll(image => IsItem(image, subject, outfit));
        if (project.SingleImages.Count == 0) project.SingleImages = null;
        project.Schema = AuthoredProject.SchemaFor(project);
    }

    private static bool IsItem(SingleImageItem image, string subject, string outfit) =>
        SameName(image.Id, subject) && string.Equals(image.Name, outfit, StringComparison.Ordinal);

    private static bool SameImage(SingleImageItem left, SingleImageItem right) =>
        left.Images.Count == right.Images.Count
        && left.Images.Zip(right.Images).All(pair =>
            string.Equals(pair.First.GameBuild, pair.Second.GameBuild, StringComparison.Ordinal)
            && string.Equals(pair.First.LogicalBundle, pair.Second.LogicalBundle, StringComparison.OrdinalIgnoreCase)
            && pair.First.PathId == pair.Second.PathId);

    internal static SingleImageItem Clone(SingleImageItem source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        Width = source.Width,
        Height = source.Height,
        Format = source.Format,
        Images = source.Images.Select(image => Clone(image)).ToList(),
    };

    private static bool IsItem(GameModelItem model, string subject, string outfit) =>
        SameName(model.Id, subject) && SameName(model.Name, outfit);

    private static bool SameName(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool SameRoot(GameModelItem left, GameModelItem right) =>
        string.Equals(left.Root.GameBuild, right.Root.GameBuild, StringComparison.Ordinal)
        && string.Equals(left.Root.LogicalBundle, right.Root.LogicalBundle, StringComparison.OrdinalIgnoreCase)
        && left.Root.PathId == right.Root.PathId;

    internal static GameModelItem Clone(GameModelItem source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        Root = Clone(source.Root),
        Bundles = source.Bundles.ToList(),
    };
}
