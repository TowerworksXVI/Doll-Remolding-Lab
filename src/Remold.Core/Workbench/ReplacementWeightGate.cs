using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Remold.Core.Mesh;
using Remold.Core.Migoto;

namespace Remold.Core.Workbench;

/// <summary>
/// Which bones a replacement mesh file weights that its part does not have, asked before any build. The
/// rule is the build's own (<see cref="SkinnedCompile.OffTable"/>): a replacement weights only the bones of
/// the part it replaces, and the build refuses one that does not.
///
/// <para>Reading a file parses its whole mesh, so each answer is kept for the file as it stands on disk
/// (its length and last write) against one bone table, and a changed file or another table is read
/// again.</para>
/// </summary>
public sealed class ReplacementWeightGate
{
    private sealed record Answer(long Length, DateTime WrittenUtc, uint[] Table,
        IReadOnlyList<SkinnedCompile.OffTableBone> Off);

    private readonly ConcurrentDictionary<string, Answer> _answers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The bones <paramref name="file"/> weights outside <paramref name="ownBones"/>, each with the
    /// vertices on it; empty when it weights only the part's own. Null when the file cannot be read or
    /// parsed, which is the build's to report.</summary>
    public IReadOnlyList<SkinnedCompile.OffTableBone>? OffTable(string file, IReadOnlyList<uint> ownBones)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(ownBones);
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists) return null;
            uint[] table = ownBones.ToArray();
            if (_answers.TryGetValue(file, out var kept) && kept.Length == info.Length
                && kept.WrittenUtc == info.LastWriteTimeUtc && kept.Table.AsSpan().SequenceEqual(table))
                return kept.Off;
            var payload = MeshGltf.ImportPayload(file, lenient: true);
            var off = SkinnedCompile.OffTable(payload, table, SkinnedCompile.BoneNamer(payload, null));
            _answers[file] = new Answer(info.Length, info.LastWriteTimeUtc, table, off);
            return off;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }
}
