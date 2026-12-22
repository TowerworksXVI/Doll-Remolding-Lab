using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Remold.Core.Tests.Migoto;

/// <summary>
/// Reads an emitted draw section the way the host runs it, for one setting of the mod's variables: which
/// conditions hold, whether the game's draw is skipped, and which of the mod's draw lists run. It reads the
/// key, latch and flag tests a draw section carries and takes every pool mark as set (the pass drew this
/// copy). The content flags start where the ini declares them and are raised by the recompute list the key
/// presses run, so a state is read with them as the key leaves them.
/// </summary>
internal static class GateWalk
{
    /// <summary>What one draw of the section does: whether the game's draw is skipped, and the suffix of
    /// each replacement whose draw list runs, in the order they run.</summary>
    internal sealed record Outcome(bool Skipped, IReadOnlyList<string> Drawn)
    {
        public override string ToString() =>
            (Skipped ? "skipped" : "drawn") + (Drawn.Count > 0 ? " + " + string.Join(", ", Drawn) : "");
    }

    /// <summary>Every <c>global</c> variable of the ini at the value it is declared with.</summary>
    internal static Dictionary<string, int> Globals(string ini) =>
        Regex.Matches(ini, @"(?m)^global (?:persist )?\$(\w+) = (-?\d+)$")
            .ToDictionary(m => m.Groups[1].Value, m => int.Parse(m.Groups[2].Value), StringComparer.Ordinal);

    /// <summary>The section body under <paramref name="header"/>, up to the next section.</summary>
    internal static string Body(string ini, string header)
    {
        int start = ini.IndexOf(header + "\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"no section {header} in the ini");
        start += header.Length + 1;
        int next = ini.IndexOf("\n[", start, StringComparison.Ordinal);
        return next < 0 ? ini[start..] : ini[start..next];
    }

    /// <summary>The section on <paramref name="hash"/> that owns its draws: the one with no draw-shape filter
    /// and no <c>filter_index</c>, which is where every replacement's gates live.</summary>
    internal static string OwnerOn(string ini, string hash)
    {
        var owners = Regex.Split(ini, @"(?m)(?=^\[)")
            .Where(s => s.Contains($"\nhash = {hash}\n", StringComparison.Ordinal)
                && !s.Contains("\nmatch_first_index", StringComparison.Ordinal)
                && !s.Contains("\nfilter_index", StringComparison.Ordinal)
                && !s.StartsWith("[TextureOverride_SkinPass", StringComparison.Ordinal)
                && !s.StartsWith("[TextureOverride_GpuSkinningOff", StringComparison.Ordinal)
                && !Regex.IsMatch(s, @"^\[TextureOverride_\w+_Scope\]"))
            .ToList();
        return Assert.Single(owners);
    }

    /// <summary>The variables as the key leaves them in position <paramref name="state"/> of
    /// <paramref name="keyVar"/>, with the mod's own key at <paramref name="modState"/> where the mod has
    /// one: the declared values, then the recompute list run over them.</summary>
    internal static Dictionary<string, int> At(string ini, string keyVar, int state, string? modVar = null,
        int modState = 0)
    {
        var vars = Globals(ini);
        vars[keyVar] = state;
        if (modVar is not null) vars[modVar] = modState;
        const string recompute = "[CommandListRecomputeHidden]";
        if (ini.Contains(recompute + "\n", StringComparison.Ordinal)) Walk(Body(ini, recompute), vars);
        return vars;
    }

    /// <summary>Run <paramref name="body"/> over <paramref name="vars"/>, assigning as it goes.</summary>
    internal static Outcome Walk(string body, Dictionary<string, int> vars)
    {
        var open = new List<bool>();
        bool skipped = false;
        var drawn = new List<string>();
        foreach (var raw in body.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';')) continue;
            if (line.StartsWith("if ", StringComparison.Ordinal))
            {
                open.Add(Holds(line[3..], vars));
                continue;
            }
            if (line == "endif")
            {
                open.RemoveAt(open.Count - 1);
                continue;
            }
            if (open.Any(o => !o)) continue;
            if (line == "handling = skip") skipped = true;
            else if (Regex.Match(line, @"^run = CommandList(?:Draw|Skin|Rigid)(?:S\d+)?_(\w+)$") is { Success: true } run)
                drawn.Add(run.Groups[1].Value);
            else if (Regex.Match(line, @"^\$(\w+) = (-?\d+)$") is { Success: true } set)
                vars[set.Groups[1].Value] = int.Parse(set.Groups[2].Value);
        }
        return new Outcome(skipped, drawn.Distinct(StringComparer.Ordinal).ToList());
    }

    static bool Holds(string condition, IReadOnlyDictionary<string, int> vars) =>
        condition.Split(" && ").All(term =>
        {
            if (term.StartsWith('(') && term.EndsWith(')'))
                return term[1..^1].Split(" || ").Any(any => Holds(any, vars));
            if (Regex.IsMatch(term, @"^\$PoolSkin_\w+\[\$\w+\] == 1$")) return true;
            var m = Regex.Match(term, @"^\$(\w+) == (-?\d+)$");
            Assert.True(m.Success, $"the walk does not read the condition '{term}'");
            return vars.GetValueOrDefault(m.Groups[1].Value) == int.Parse(m.Groups[2].Value);
        });

    /// <summary>What the section on <paramref name="hash"/> does in each position of
    /// <paramref name="keyVar"/>'s <paramref name="states"/>, then with the mod's own key off where
    /// <paramref name="modVar"/> names it. Each replacement's suffix is read as the answer
    /// <paramref name="answer"/> names it, so two routes naming their files apart compare.</summary>
    internal static IReadOnlyList<string> Table(string ini, string hash, string keyVar, int states,
        Func<string, string> answer, string? modVar = null)
    {
        string section = OwnerOn(ini, hash);
        // the routed draw sections on the hash run each replacement's list under the same gates
        var companions = Regex.Split(ini, @"(?m)(?=^\[)")
            .Where(s => s.Contains($"\nhash = {hash}\n", StringComparison.Ordinal)
                && s.Contains("\nmatch_first_index", StringComparison.Ordinal))
            .ToList();
        var rows = new List<string>();
        for (int s = 0; s < states; s++)
            rows.Add($"{s}: {Read(At(ini, keyVar, s, modVar))}");
        if (modVar is not null) rows.Add($"off: {Read(At(ini, keyVar, 0, modVar, 1))}");
        return rows;

        string Read(Dictionary<string, int> vars)
        {
            var own = Walk(section, new Dictionary<string, int>(vars));
            var drawn = own.Drawn.Concat(companions.SelectMany(c => Walk(c, new Dictionary<string, int>(vars)).Drawn))
                .Select(answer).Distinct(StringComparer.Ordinal).ToList();
            return new Outcome(own.Skipped, drawn).ToString();
        }
    }
}
