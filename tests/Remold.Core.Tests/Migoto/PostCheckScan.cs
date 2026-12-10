using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>
/// Finds what in an emitted ini makes the host check every draw's slots a second time, after the draw. The
/// host runs that check unless every <c>[TextureOverride…]</c> section's post command list comes out empty
/// of its command-list optimiser, so one such section anywhere in an installed mod costs the whole game.
///
/// <para>What puts a command in a section's post list, as the host parses and optimises it:</para>
/// <list type="bullet">
/// <item>a line prefixed <c>post</c>;</item>
/// <item>an unprefixed command whose default is both lists: <c>run = CommandList…</c>,
/// <c>checktextureoverride</c>, <c>handling = abort</c>, and a <c>commandlist…</c> copy. A run stays in
/// the post list only while the list it runs has a post half of its own, through any depth of runs; the
/// other three always stay;</item>
/// <item>an <c>if</c> block, only through the commands inside it.</item>
/// </list>
/// <para>Not counted: <c>run = CustomShader…</c>, which goes to the pre list alone, so a custom shader's own
/// <c>post</c> lines never reach a section's post list; commands prefixed <c>pre</c>; and every section that
/// is not a texture override (<c>[Constants]</c>, <c>[Present]</c>, keys, shader overrides).</para>
/// </summary>
internal static class PostCheckScan
{
    /// <summary>Every line that gives a texture override a post half, as "[section] line", including the
    /// line of a command list a texture override reaches through runs.</summary>
    public static IReadOnlyList<string> Triggers(string ini)
    {
        var sections = Parse(ini);
        var memo = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var found = new List<string>();
        foreach (var (name, lines) in sections)
            if (name.StartsWith("textureoverride", StringComparison.Ordinal))
                found.AddRange(PostHalf(name, lines, sections, memo, new HashSet<string>(StringComparer.Ordinal)));
        return found;
    }

    /// <summary>Fails naming every trigger <see cref="Triggers"/> finds.</summary>
    public static void AssertNone(string ini, string what = "the emitted ini")
    {
        var found = Triggers(ini);
        Assert.True(found.Count == 0,
            $"{what} makes the host check every draw again after it: {string.Join("; ", found)}");
    }

    /// <summary><see cref="AssertNone"/> over every <c>mod.ini</c> under <paramref name="root"/>: the builds a
    /// test class left behind, scanned as it cleans up.</summary>
    public static void AssertNoneUnder(string root)
    {
        if (!System.IO.Directory.Exists(root)) return;
        foreach (string file in System.IO.Directory.GetFiles(root, "mod.ini", System.IO.SearchOption.AllDirectories))
            AssertNone(System.IO.File.ReadAllText(file), file);
    }

    static List<string> PostHalf(string name, List<string> lines, Dictionary<string, List<string>> sections,
        Dictionary<string, List<string>> memo, HashSet<string> visiting)
    {
        if (memo.TryGetValue(name, out var known)) return known;
        var found = new List<string>();
        // a list that runs itself is cut off by the host as a cycle
        if (!visiting.Add(name)) return found;
        foreach (string line in lines)
        {
            if (IsFlowControl(line)) continue;
            int eq = line.IndexOf('=');
            string key = (eq < 0 ? line : line[..eq]).Trim();
            string value = eq < 0 ? "" : line[(eq + 1)..].Trim();
            if (key.StartsWith("pre ", StringComparison.Ordinal)) continue;
            if (key.StartsWith("post ", StringComparison.Ordinal)
                || key == "checktextureoverride"
                || (key == "handling" && value == "abort")
                || key.StartsWith("commandlist", StringComparison.Ordinal))
            {
                found.Add($"[{name}] {line}");
                continue;
            }
            if (key == "run" && (value.StartsWith("commandlist", StringComparison.Ordinal)
                                 || value.StartsWith("builtincommandlist", StringComparison.Ordinal))
                && sections.TryGetValue(value, out var target)
                && PostHalf(value, target, sections, memo, visiting).Count > 0)
            {
                found.Add($"[{name}] {line}");
                found.AddRange(memo[value]);
            }
        }
        visiting.Remove(name);
        memo[name] = found;
        return found;
    }

    static bool IsFlowControl(string line) =>
        line.StartsWith("if ", StringComparison.Ordinal) || line.StartsWith("elif ", StringComparison.Ordinal)
        || line.StartsWith("else if ", StringComparison.Ordinal) || line == "else" || line == "endif";

    /// <summary>Section name to its command lines, lower-cased and trimmed as the host reads them, with
    /// comments and blank lines dropped.</summary>
    static Dictionary<string, List<string>> Parse(string ini)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string>? current = null;
        foreach (string raw in ini.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim().ToLowerInvariant();
            if (line.Length == 0 || line.StartsWith(';')) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                string name = line[1..^1].Trim();
                if (!sections.TryGetValue(name, out current)) sections[name] = current = new List<string>();
                continue;
            }
            current?.Add(line);
        }
        return sections;
    }
}
