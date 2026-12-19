using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Remold.Core.Workbench;

namespace Remold.Core.Migoto;

/// <summary>Keep the original selector for ownership, material and key decisions. Only at emission do
/// the two implementations of a draw acquire mutually exclusive slot-0 constraints. Both buffers are
/// allocated without initial data, so their descriptors (including byte width) determine their hashes.</summary>
internal sealed class DualSkinning(string packageName)
{
    internal const string GpuFolder = "DISABLED_GPU_自动";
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

    // Both files use one namespace for keys, latches, resources and draw lists. Keep every file
    // reference in the root, where the original relative paths still resolve. The host excludes
    // DISABLED* from discovery. Only a UTF-8 reader resolves the explicit recursive include.
    public void Write(string directory, string ini)
    {
        string ns = "namespace = drl_" + NameKey.Of(packageName) + "\n\n";
        int start = ini.IndexOf("\n[", StringComparison.Ordinal) + 1;
        var main = new StringBuilder(ini[..start]).Append(ns)
            .Append($"[Include]\ninclude_recursive = {GpuFolder}\n\n");
        var gpu = new StringBuilder(ns);
        foreach (string section in Regex.Split(ini[start..], @"(?m)(?=^\[)"))
        {
            bool extension = section.StartsWith("[PoolSkin_", StringComparison.Ordinal)
                || section.StartsWith("[TextureOverride_Skin_", StringComparison.Ordinal)
                || section.StartsWith("[TextureOverride_SkinPass", StringComparison.Ordinal)
                || section.StartsWith("[CommandListSkin", StringComparison.Ordinal);
            (extension ? gpu : main).Append(section);
        }
        File.WriteAllText(Path.Combine(directory, "mod.ini"), main.ToString());
        Directory.CreateDirectory(Path.Combine(directory, GpuFolder));
        File.WriteAllText(Path.Combine(directory, GpuFolder, "gpu.ini"), gpu.ToString());
    }
}
