using System;
using System.Collections.Generic;
using System.Linq;
using Remold.Core.Workbench;

namespace Remold.Core.Migoto;

/// <summary>Keep the original selector for ownership, material and key decisions. Only at emission do
/// the two implementations of a draw acquire mutually exclusive slot-0 constraints. Both buffers are
/// allocated without initial data, so their descriptors (including byte width) determine their hashes.</summary>
internal sealed class DualSkinning
{
    readonly Dictionary<string, (string Cpu, string Gpu)> _poses = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _sources = new(StringComparer.Ordinal);

    public void AddSource(string key, string hash) => _sources.Add(key, hash);

    public int? SourceTag(string key) =>
        _sources.TryGetValue(key, out string? hash) ? MigotoEmitter.RetexTag(hash) : null;

    public void Add(string key, BufferHash.Hashes mesh)
    {
        var pose = (mesh.Vb0.ToString("x8"),
            BufferHash.HashSkinningOutput(checked((uint)(mesh.VertexCount * mesh.Stream0Stride))).ToString("x8"));
        if (!_poses.TryAdd(key, pose) && _poses[key] != pose)
            throw new InvalidOperationException($"Different posed buffers for one replacement draw '{key}'");
    }

    public IEnumerable<string> BufferHashes => _poses.Values.SelectMany(v => new[] { v.Cpu, v.Gpu }).Concat(_sources.Values);
    public bool Paired(string key) => _poses.ContainsKey(key);

    public string Key(string key, bool gpu)
    {
        if (!_poses.TryGetValue(key, out var buffers)) return key;
        return (DrawSelector.Parse(key) with { Vb0 = gpu ? buffers.Gpu : buffers.Cpu }).Key;
    }
}
