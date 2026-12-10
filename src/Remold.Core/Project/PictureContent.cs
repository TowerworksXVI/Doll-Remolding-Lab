using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Remold.Core.Project;

/// <summary>What a picture's file should hold (<see cref="ProjectAsset.ContentSha256"/>). Every route that
/// writes a picture into the mod folder records it in the step that writes the file, so a file whose bytes
/// no longer match its record was changed outside the app and skipped the decode and normalization an
/// app-made picture goes through.</summary>
public static class PictureContent
{
    /// <summary>The record for the file at <paramref name="path"/> as it stands.</summary>
    public static string Of(string path) => ProjectAssetIngress.FileIdentity(path);

    internal static bool IsRecord(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    /// <summary>Give every picture that has no record the one its file holds now. A mod saved before pictures
    /// carried a record gains it here, from the files it was opened with; a picture whose file is not there is
    /// left without one.</summary>
    public static void RecordMissing(AuthoredProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.RootDir is null) return;
        foreach (var asset in project.ProjectAssets)
        {
            if (asset is not { Kind: ProjectAssetKind.Picture, ContentSha256: null }) continue;
            string path = ProjectAssetIngress.Resolve(project, asset.File);
            if (File.Exists(path)) asset.ContentSha256 = Of(path);
        }
    }

    /// <summary>Whether a file whose record is <paramref name="identity"/> (<see cref="Of"/>) holds what
    /// <paramref name="asset"/> records. Anything that is not a picture with a record has nothing to disagree
    /// with.</summary>
    public static bool Holds(ProjectAsset asset, string identity) =>
        asset is not { Kind: ProjectAssetKind.Picture, ContentSha256: { } recorded }
        || string.Equals(identity, recorded, StringComparison.OrdinalIgnoreCase);

    /// <summary>The pictures among <paramref name="files"/> (project-relative) whose files are present and no
    /// longer hold what their assets record. A missing file is not reported here; the build names those on
    /// their own.</summary>
    public static IReadOnlySet<string> Changed(AuthoredProject project, IEnumerable<string> files)
    {
        ArgumentNullException.ThrowIfNull(project);
        var wanted = files.Select(Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in project.ProjectAssets)
        {
            if (asset is not { Kind: ProjectAssetKind.Picture, ContentSha256: not null }) continue;
            string relative = Normalize(asset.File);
            if (!wanted.Contains(relative) || changed.Contains(relative)) continue;
            string path = ProjectAssetIngress.Resolve(project, asset.File);
            if (File.Exists(path) && !Holds(asset, Of(path))) changed.Add(relative);
        }
        return changed;
    }

    private static string Normalize(string file) => file.Replace('\\', '/');
}
