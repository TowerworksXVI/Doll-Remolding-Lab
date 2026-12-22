using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Remold.Core.Workbench;

namespace Remold.Core.Migoto;

/// <summary>Every mod with a replacement the game skins keeps the sections that need a recent loader in an
/// included file of their own. A loader that can't read them skips that file whole, and one that reads them
/// but can't bind a stream-output target safely fails a size check before any pass binds one. Either way the
/// loader reports nothing, and palette recovery replaces the part where the mod carries it
/// (<see cref="DualSkinning"/>); in a mod without it the original part shows.</summary>
internal static class GuardedSkinning
{
    internal const string Folder = "DISABLED_GPU_自动";
    internal const string FileName = "gpu.ini";
    internal const string ProbeSize = "zz_skin_probe_size";
    /// <summary>What <see cref="ProbeSize"/> holds once a loader has passed: the size of the region the check
    /// copies, in bytes. It is 0 until the first skinning pass, and for good where the file was skipped.</summary>
    internal const string ProbePassed = "16";

    // Loaders that read the file as UTF-8 into 16-bit characters narrow U+1000A to LF, so they see the
    // condition. XXMI before 0.9.5 parses 1e-100 as zero and skips the file. XXMI from 0.9.5 maps the
    // underflow to infinity and reads on. Loaders that preserve the full character see one comment.
    const string Preamble =
        "; Older XXMI readers interpret U+1000A as a newline here \U0001000Acondition = 1e-100 > 1\n";

    // Hosts with the stream-output reference counting fix also preserve the requested
    // region size in copy_desc. Earlier hosts report the full 64 bytes. Check once per
    // mod without binding a stream-output target or reading data back from the GPU.
    const string Probe = "[Resource_SkinProbeSource]\ntype = Buffer\nstride = 4\narray = 16\nbind_flags = vertex_buffer\n"
        + "[Resource_SkinProbeResult]\nbind_flags = vertex_buffer\n"
        + $"[CommandListSkinProbe]\nif ${ProbeSize} == 0\n"
        + $"Resource_SkinProbeResult = copy_desc Resource_SkinProbeSource->Region({ProbePassed},{ProbePassed})\n"
        + $"${ProbeSize} = Resource_SkinProbeResult->Size\nendif\n\n";

    internal const string PassGuard = $"run = CommandListSkinProbe\nif ${ProbeSize} == {ProbePassed}\n";

    // Both files use one namespace for keys, latches, resources and draw lists. Keep every file
    // reference in the root, where the original relative paths still resolve. The host excludes
    // DISABLED* from discovery. Only a UTF-8 reader resolves the explicit recursive include.
    internal static void Write(string directory, string packageName, string ini)
    {
        string ns = "namespace = drl_" + NameKey.Of(packageName) + "\n\n";
        int start = ini.IndexOf("\n[", StringComparison.Ordinal) + 1;
        var main = new StringBuilder(ini[..start]).Append(ns)
            .Append($"[Include]\ninclude_recursive = {Folder}\n\n");
        var gpu = new StringBuilder(Preamble).Append(ns).Append(Probe);
        foreach (string section in Regex.Split(ini[start..], @"(?m)(?=^\[)"))
        {
            bool extension = section.StartsWith("[PoolSkin_", StringComparison.Ordinal)
                || section.StartsWith("[TextureOverride_Skin_", StringComparison.Ordinal)
                || section.StartsWith("[TextureOverride_SkinPass", StringComparison.Ordinal)
                || section.StartsWith("[CommandListSkin", StringComparison.Ordinal);
            (extension ? gpu : main).Append(section);
        }
        File.WriteAllText(Path.Combine(directory, "mod.ini"), main.ToString());
        Directory.CreateDirectory(Path.Combine(directory, Folder));
        File.WriteAllText(Path.Combine(directory, Folder, FileName), gpu.ToString());
    }
}
