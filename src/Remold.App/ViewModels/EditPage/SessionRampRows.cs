using Remold.Core.Text;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.IO;
using Avalonia.Media.Imaging;
using Remold.App.Textures;

namespace Remold.App.ViewModels.EditPage;

/// <summary>A decoded session ramp candidate. Choice is the exact answer the picker applies; labels are the
/// material places (or project-asset name) from which the same candidate was reached.</summary>
/// <param name="Problem">Why this candidate has no picture and will not get one, as the sentence its row
/// shows. Null while the read is still running, and for a candidate with nothing to read. Only the two
/// rows the list always holds carry one — the material's own and the one in use; any other candidate that
/// cannot be read is left out and counted.</param>
internal sealed record SessionRampReadCandidate(RampChoice Choice, IReadOnlyList<string> Labels,
    bool IsOwn, bool IsBound, RampImage.Read? Image, byte[]? PreviewPng = null, string? Problem = null);

/// <summary>Turn session-owned ramp candidates into the picker's model without consulting a legacy project.
/// Non-own rows fold by stored fp16 bytes; the semantic keep-own row remains distinct even when another place
/// happens to carry the same curve.</summary>
internal static class SessionRampRows
{
    /// <param name="unread">How many candidates could not be read and have no row. The list says so in one
    /// line, so a list shortened by a failed read is not taken for a mod with few ramps.</param>
    /// <param name="unreadCause">The sentence for that line where the cause is known, in place of the
    /// count.</param>
    internal static RampPickLoad Fold(IReadOnlyList<SessionRampReadCandidate> candidates, int unread = 0,
        string? unreadCause = null)
    {
        var groups = new List<(SessionRampReadCandidate First, RampImage.Read Read,
            List<string> Labels, bool Bound)>();
        var byContent = new Dictionary<string, int>(StringComparer.Ordinal);
        SessionRampReadCandidate? unreadOwn = null;
        SessionRampReadCandidate? unreadBound = null;

        foreach (var candidate in candidates)
        {
            if (candidate.Image is not { } image)
            {
                if (candidate.IsOwn) unreadOwn = candidate;
                else if (candidate.IsBound) unreadBound = candidate;
                continue;
            }
            string key = candidate.IsOwn ? "own"
                : Convert.ToHexString(SHA256.HashData(image.Fp16));
            if (byContent.TryGetValue(key, out int at))
            {
                foreach (string label in candidate.Labels)
                    if (!groups[at].Labels.Contains(label, StringComparer.Ordinal))
                        groups[at].Labels.Add(label);
                if (candidate.IsBound && !groups[at].Bound)
                    groups[at] = groups[at] with { Bound = true };
                continue;
            }
            byContent[key] = groups.Count;
            groups.Add((candidate, image, new List<string>(candidate.Labels), candidate.IsBound));
        }

        var rows = new List<RampPickRowVm>(groups.Count + (unreadOwn is null ? 0 : 1));
        if (unreadOwn is not null) rows.Add(Own(unreadOwn, null));
        if (unreadBound is not null) rows.Add(Unread(unreadBound));
        foreach (var group in groups)
        {
            var row = group.First.IsOwn
                ? Own(group.First with { IsBound = group.Bound }, group.Read)
                : Place(group.First.Choice, group.Labels, group.Bound, group.Read,
                    group.First.PreviewPng);
            rows.Add(row);
        }
        // The material's own row first and every other row in the order it was offered. Taken apart and
        // put back together rather than sorted: a sort is free to reorder rows that compare equal.
        var ordered = rows.Where(row => row.IsOwn).Concat(rows.Where(row => !row.IsOwn)).ToList();
        string? note = unread <= 0 ? null
            : unreadCause ?? Catalog.Plural(unread, Strings.RampPickerUnread_One(unread),
                Strings.RampPickerUnread_Other(unread));
        return new RampPickLoad(ordered, note);
    }

    /// <summary>Why a ramp file of the mod's cannot be shown: the file is gone, or it is not a toon ramp.
    /// </summary>
    internal static string FileProblem(string path) =>
        !File.Exists(path) ? Strings.MapFileMissing(Path.GetFileName(path))
        : RampImage.RefuseAsRamp(path)
            ?? Strings.RampNotARamp(Path.GetFileName(path)) + " " + Strings.RampRequirement;

    /// <summary>Put one finished read into the streamed list at its candidate's offered position. A read
    /// that replaces a waiting row takes that row's place, and one with no waiting row goes where the
    /// offered order puts it, so the settled list reads in the order the candidates were offered whichever
    /// read finished first.</summary>
    internal static void Upsert(List<SessionRampReadCandidate> decoded,
        IReadOnlyDictionary<(bool Own, RampChoice Choice), int> order, SessionRampReadCandidate row)
    {
        int existing = decoded.FindIndex(item => item.IsOwn == row.IsOwn && item.Choice == row.Choice);
        if (existing >= 0) { decoded[existing] = row; return; }
        int rank = order.GetValueOrDefault((row.IsOwn, row.Choice), int.MaxValue);
        int insertAt = decoded.FindIndex(item =>
            order.GetValueOrDefault((item.IsOwn, item.Choice), int.MaxValue) > rank);
        if (insertAt < 0) decoded.Add(row); else decoded.Insert(insertAt, row);
    }

    private static RampPickRowVm Own(SessionRampReadCandidate candidate, RampImage.Read? image)
    {
        var preview = image is { } read ? Preview(candidate, read) : null;
        return new RampPickRowVm
        {
            Choice = RampChoice.KeepOwn,
            Title = candidate.Labels.FirstOrDefault() ?? Strings.RampRowDefault,
            SourcesTip = candidate.Labels.Count > 1 ? string.Join('\n', candidate.Labels.Skip(1)) : null,
            Dimensions = image is { } shown ? $"{shown.Width}×{shown.Height}" : "",
            IsOwn = true,
            IsBound = candidate.IsBound,
            Problem = image is null ? candidate.Problem ?? "" : "",
        }.Settled(preview);
    }

    /// <summary>The row in use while it has no picture. It waits while its read runs; once the read has
    /// failed it stops waiting and says why, and it stays on the list either way, because it is what the
    /// material uses now.</summary>
    private static RampPickRowVm Unread(SessionRampReadCandidate candidate)
    {
        var row = new RampPickRowVm
        {
            Choice = candidate.Choice,
            Title = candidate.Labels.FirstOrDefault() ?? candidate.Choice.Texture ?? Strings.RampRowUnnamed,
            IsBound = true,
            Problem = candidate.Problem ?? "",
        };
        return candidate.Problem is null ? row : row.Settled(null);
    }

    private static RampPickRowVm Place(RampChoice choice, IReadOnlyList<string> labels, bool bound,
        RampImage.Read image, byte[]? previewPng) => new RampPickRowVm
        {
            Choice = choice,
            Title = labels.FirstOrDefault() ?? (choice.File is { } file
                ? System.IO.Path.GetFileName(file) : choice.Texture ?? Strings.RampRowUnnamed),
            Source = labels.Count > 1
                ? Catalog.Plural(labels.Count - 1, Strings.RampRowAndMore_One(labels.Count - 1),
                    Strings.RampRowAndMore_Other(labels.Count - 1))
                : "",
            SourcesTip = labels.Count > 1 ? string.Join('\n', labels) : null,
            Dimensions = $"{image.Width}×{image.Height}",
            IsBound = bound,
        }.Settled(PreviewFor(choice, image, previewPng));

    private static Bitmap? Preview(SessionRampReadCandidate candidate, RampImage.Read image) =>
        PreviewFor(candidate.Choice, image, candidate.PreviewPng);

    private static Bitmap? PreviewFor(RampChoice choice, RampImage.Read image, byte[]? cached)
    {
        if (cached is not null)
        {
            try
            {
                using var stream = new MemoryStream(cached, writable: false);
                return Bitmap.DecodeToWidth(stream, image.Width);
            }
            catch { }
        }
        return RampImage.TryPreview(image.Width, image.Height, image.Fp16);
    }

    internal static byte[]? RenderPreview(RampImage.Read image)
    {
        try
        {
            using var preview = RampImage.TryPreview(image.Width, image.Height, image.Fp16);
            if (preview is null) return null;
            using var stream = new MemoryStream();
            preview.Save(stream);
            return stream.ToArray();
        }
        catch { return null; }
    }
}
