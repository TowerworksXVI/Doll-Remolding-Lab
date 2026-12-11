using System.Collections.Generic;
using System.Linq;
using Remold.App.ViewModels;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>Which roster candidates a launch settles from reusable rows alone and which it reads: a
/// candidate with a reusable row for each of its rows is settled, whoever else needs a read.</summary>
public class PickRosterFillTests
{
    private static (IReadOnlyList<string> Settled, IReadOnlyList<string> ToFill) Split(
        Dictionary<string, long[]> candidates, params long[] missing) =>
        MainWindowViewModel.SplitByMissingRows(candidates.Keys.ToList(), name => candidates[name],
            new HashSet<long>(missing));

    private static readonly Dictionary<string, long[]> Roster = new()
    {
        ["Vesna"] = new long[] { 1, 2 },
        ["Karst"] = new long[] { 3 },
        ["Mirel"] = new long[] { 4, 5 },
    };

    [Fact]
    public void NothingMissing_SettlesEveryCandidate()
    {
        var (settled, toFill) = Split(Roster);

        Assert.Equal(new[] { "Vesna", "Karst", "Mirel" }, settled);
        Assert.Empty(toFill);
    }

    [Fact]
    public void SomeRowsMissing_SettlesTheCandidatesWithNoneOfThem()
    {
        // one of Mirel's two rows needs a read; Vesna and Karst are settled all the same
        var (settled, toFill) = Split(Roster, 5);

        Assert.Equal(new[] { "Vesna", "Karst" }, settled);
        Assert.Equal(new[] { "Mirel" }, toFill);
    }

    [Fact]
    public void EveryCandidateMissingARow_SettlesNone()
    {
        var (settled, toFill) = Split(Roster, 1, 3, 4);

        Assert.Empty(settled);
        Assert.Equal(new[] { "Vesna", "Karst", "Mirel" }, toFill);
    }
}
