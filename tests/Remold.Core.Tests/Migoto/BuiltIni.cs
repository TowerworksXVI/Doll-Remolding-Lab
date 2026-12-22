using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Remold.Core.Migoto;

namespace Remold.Core.Tests.Migoto;

/// <summary>What a built mod gives a loader that reads all of it: <c>mod.ini</c>, then the file it includes
/// for the replacements the game skins, where the mod has one, from its first section on: its header names the
/// namespace the main file already named.</summary>
internal static class BuiltIni
{
    internal static string GpuFile(string modDir) => Path.Combine(modDir, GuardedSkinning.Folder, GuardedSkinning.FileName);

    /// <summary>The text without the sections that only watch for GPU skinning being off, which key on the same
    /// draws as the replacements and change none of them.</summary>
    internal static string WithoutNotice(string ini) => string.Concat(Regex.Split(ini, @"(?m)(?=^\[)")
        .Where(s => !s.StartsWith("[TextureOverride_GpuSkinningOff_", System.StringComparison.Ordinal)));

    internal static string Read(string modDir)
    {
        string main = File.ReadAllText(Path.Combine(modDir, "mod.ini"));
        if (!File.Exists(GpuFile(modDir))) return main;
        string gpu = File.ReadAllText(GpuFile(modDir));
        return main + gpu[(gpu.IndexOf("\n[", System.StringComparison.Ordinal) + 1)..];
    }
}
