using System;
using System.Collections.Generic;
using System.Linq;

namespace Remold.Core.Project;

/// <summary>Scenes and single meshes held as items. Each is an item like any other: its parts, edits and
/// placements are the ones every item has, and taking it out is <see cref="ForgetSubject(string, string)"/>,
/// which drops its record with it. What this adds is the record that reaches the item with no search.</summary>
public sealed partial class AuthoredEditSession
{
    /// <summary>Put one scene into the mod and select it, as ticking a roster item does, and answer the record
    /// it is held as. The same scene (the same name in the same bundle of the same game build) already in the
    /// mod is that item, and nothing changes. A record with no id, or with one the mod already holds, is given
    /// one. Selecting it makes no edit.</summary>
    public SceneItem AddScene(SceneItem scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (string.IsNullOrWhiteSpace(scene.Name) || string.IsNullOrWhiteSpace(scene.Bundle))
            throw new ArgumentException("a scene needs a name and a bundle", nameof(scene));
        SceneItem? held = null;
        Change(project =>
        {
            project.Scenes ??= new List<SceneItem>();
            held = project.Scenes.FirstOrDefault(candidate => SameScene(candidate, scene));
            if (held is not null) return;
            var added = Clone(scene);
            if (string.IsNullOrWhiteSpace(added.Id) || project.Scenes.Any(candidate => SameName(candidate.Id, added.Id)))
                added.Id = Guid.NewGuid().ToString("N");
            project.Scenes.Add(added);
            held = added;
            Select(project, added.Id, added.Name);
        });
        return Clone(held!);
    }

    /// <summary>Every scene in the mod, in the order they were added.</summary>
    public IReadOnlyList<SceneItem> Scenes()
    {
        lock (_gate) return (_project.Scenes ?? new List<SceneItem>()).Select(Clone).ToArray();
    }

    /// <summary>The scene whose item is (<paramref name="subject"/>, <paramref name="outfit"/>), or null when that
    /// item is not one.</summary>
    public SceneItem? SceneOf(string subject, string outfit)
    {
        lock (_gate)
            return _project.Scenes?.FirstOrDefault(scene => IsItem(scene, subject, outfit)) is { } held
                ? Clone(held) : null;
    }

    private static void ForgetScene(AuthoredProject project, string subject, string outfit)
    {
        if (project.Scenes is null) return;
        project.Scenes.RemoveAll(scene => IsItem(scene, subject, outfit));
        if (project.Scenes.Count == 0) project.Scenes = null;
        project.Schema = AuthoredProject.SchemaFor(project);
    }

    /// <summary>Put one single mesh into the mod and select it, and answer the record it is held as. The same
    /// mesh object in the same game build already in the mod is that item, and nothing changes. A record with no
    /// id, or with one the mod already holds, is given one. Selecting it makes no edit.</summary>
    public SingleMeshItem AddSingleMesh(SingleMeshItem mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (string.IsNullOrWhiteSpace(mesh.Name) || mesh.Mesh is null || mesh.Mesh.PathId == 0)
            throw new ArgumentException("a single mesh needs a name and a mesh", nameof(mesh));
        SingleMeshItem? held = null;
        Change(project =>
        {
            project.SingleMeshes ??= new List<SingleMeshItem>();
            held = project.SingleMeshes.FirstOrDefault(candidate => SameMesh(candidate, mesh));
            if (held is not null) return;
            var added = Clone(mesh);
            if (string.IsNullOrWhiteSpace(added.Id)
                || project.SingleMeshes.Any(candidate => SameName(candidate.Id, added.Id)))
                added.Id = Guid.NewGuid().ToString("N");
            project.SingleMeshes.Add(added);
            held = added;
            Select(project, added.Id, added.Name);
        });
        return Clone(held!);
    }

    /// <summary>Every single mesh in the mod, in the order they were added.</summary>
    public IReadOnlyList<SingleMeshItem> SingleMeshes()
    {
        lock (_gate) return (_project.SingleMeshes ?? new List<SingleMeshItem>()).Select(Clone).ToArray();
    }

    /// <summary>The single mesh whose item is (<paramref name="subject"/>, <paramref name="outfit"/>), or null
    /// when that item is not one.</summary>
    public SingleMeshItem? SingleMeshOf(string subject, string outfit)
    {
        lock (_gate)
            return _project.SingleMeshes?.FirstOrDefault(mesh => IsItem(mesh, subject, outfit)) is { } held
                ? Clone(held) : null;
    }

    private static void ForgetSingleMesh(AuthoredProject project, string subject, string outfit)
    {
        if (project.SingleMeshes is null) return;
        project.SingleMeshes.RemoveAll(mesh => IsItem(mesh, subject, outfit));
        if (project.SingleMeshes.Count == 0) project.SingleMeshes = null;
        project.Schema = AuthoredProject.SchemaFor(project);
    }

    /// <summary>The name the item is shown by where it is one the game search found
    /// (<see cref="AuthoredProject.SearchItemName"/>), else null.</summary>
    public string? SearchItemName(string subject, string outfit)
    {
        lock (_gate) return _project.SearchItemName(subject, outfit);
    }

    /// <summary>Select an item the mod has just been given, as ticking a roster item does.</summary>
    private void Select(AuthoredProject project, string subject, string outfit)
    {
        var index = project.WorkspaceIndex ?? new AuthoredWorkspaceIndex();
        if (!index.Selection.Any(entry => SameName(entry.Character, subject)
                && string.Equals(entry.Outfit, outfit, StringComparison.Ordinal)))
            index.Selection.Add(new SelectionEntry { Character = subject, Outfit = outfit });
        SetWorkspaceIndex(project, index);
        project.Schema = AuthoredProject.SchemaFor(project);
    }

    private static bool IsItem(SceneItem scene, string subject, string outfit) =>
        SameName(scene.Id, subject) && string.Equals(scene.Name, outfit, StringComparison.Ordinal);

    private static bool IsItem(SingleMeshItem mesh, string subject, string outfit) =>
        SameName(mesh.Id, subject) && string.Equals(mesh.Name, outfit, StringComparison.Ordinal);

    private static bool SameScene(SceneItem left, SceneItem right) =>
        string.Equals(left.GameBuild, right.GameBuild, StringComparison.Ordinal)
        && string.Equals(left.Bundle, right.Bundle, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.Name, right.Name, StringComparison.Ordinal);

    private static bool SameMesh(SingleMeshItem left, SingleMeshItem right) =>
        string.Equals(left.Mesh.GameBuild, right.Mesh.GameBuild, StringComparison.Ordinal)
        && string.Equals(left.Mesh.LogicalBundle, right.Mesh.LogicalBundle, StringComparison.OrdinalIgnoreCase)
        && left.Mesh.PathId == right.Mesh.PathId && left.Mesh.File == right.Mesh.File;

    internal static SceneItem Clone(SceneItem source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        GameBuild = source.GameBuild,
        Bundle = source.Bundle,
        Bundles = source.Bundles.ToList(),
    };

    internal static SingleMeshItem Clone(SingleMeshItem source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        VertexCount = source.VertexCount,
        Skinned = source.Skinned,
        Mesh = Clone(source.Mesh),
    };
}
