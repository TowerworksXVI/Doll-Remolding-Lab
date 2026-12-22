using System;
using System.Collections.Generic;
using System.Linq;
using Remold.Core.Workbench;

namespace Remold.Core.Migoto;

/// <summary>Keep the original selector for ownership, material and key decisions. Only at emission do
/// the two implementations of a draw acquire mutually exclusive conditions. Both buffers are
/// allocated without initial data, so their descriptors (including byte width) determine their hashes.
/// Palette recovery takes every draw posed on the processor, and a draw the game's GPU skinning posed
/// wherever the loader hasn't passed the check the GPU route needs. The GPU route takes the rest.</summary>
internal sealed class DualSkinning
{
    readonly Dictionary<string, (string Cpu, string Gpu)> _poses = new(StringComparer.Ordinal);
    readonly Dictionary<string, (string Cpu, string Gpu)> _sources = new(StringComparer.Ordinal);

    /// <summary>A part palette recovery reads and the mod doesn't replace, with its slot-0 stream's size.</summary>
    public void AddSource(string key, uint bytes) => _sources.Add(key, Pose(
        BufferHash.HashDynamicVertexBuffer(bytes), bytes));

    /// <summary>The condition under which such a part's draw feeds palette recovery.</summary>
    public string? SourceCondition(string key) =>
        _sources.TryGetValue(key, out var pose) ? RecoveryTerm(pose) : null;

    static (string Cpu, string Gpu) Pose(uint cpu, uint bytes) =>
        (cpu.ToString("x8"), BufferHash.HashSkinningOutput(bytes).ToString("x8"));

    static string RecoveryTerm((string Cpu, string Gpu) pose) =>
        $"(vb0 == {MigotoEmitter.RetexTag(pose.Cpu)} || "
        + $"(vb0 == {MigotoEmitter.RetexTag(pose.Gpu)} && ${GuardedSkinning.ProbeSize} != {GuardedSkinning.ProbePassed}))";

    /// <summary>What a section keyed on a posed buffer tests in place of the bare slot, or null for a buffer
    /// that is no replaced part's.</summary>
    public string? PoseTerm(string vb0)
    {
        foreach (var pose in _poses.Values)
        {
            if (vb0 == pose.Cpu) return RecoveryTerm(pose);
            if (vb0 == pose.Gpu)
                return $"${GuardedSkinning.ProbeSize} == {GuardedSkinning.ProbePassed} && vb0 == {MigotoEmitter.RetexTag(vb0)}";
        }
        return null;
    }

    public void Add(string key, BufferHash.Hashes mesh)
    {
        var pose = Pose(mesh.Vb0, checked((uint)(mesh.VertexCount * mesh.Stream0Stride)));
        if (!_poses.TryAdd(key, pose) && _poses[key] != pose)
            throw new InvalidOperationException($"Different posed buffers for one replacement draw '{key}'");
    }

    public IEnumerable<string> BufferHashes => _poses.Values.Concat(_sources.Values)
        .SelectMany(v => new[] { v.Cpu, v.Gpu });
    public bool Paired(string key) => _poses.ContainsKey(key);

    public string Key(string key, bool gpu)
    {
        if (!_poses.TryGetValue(key, out var buffers)) return key;
        return (DrawSelector.Parse(key) with { Vb0 = gpu ? buffers.Gpu : buffers.Cpu }).Key;
    }
}
