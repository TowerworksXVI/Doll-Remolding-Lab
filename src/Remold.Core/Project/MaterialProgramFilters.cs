using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Remold.Core.Project;

internal static class MaterialProgramFilters
{
    // A host keeps just one filter_index per shader across all loaded mods. Use the program itself as
    // the key, leaving a separate range of exactly representable integers for collisions. Allocating
    // those in hash order keeps the result independent of bundle traversal and the mod's edits.
    internal static IReadOnlyDictionary<string, int> Assign(IEnumerable<string> programs)
    {
        var filters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<int>();
        int spare = 16_000_000;
        foreach (string hash in programs.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            ulong value = ulong.Parse(hash, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            int filter = 1_000_000 + (int)(value % 15_000_000UL);
            if (!used.Add(filter))
            {
                if (spare > 16_777_216) throw new InvalidOperationException("Too many material programs");
                filter = spare++;
            }
            filters.Add(hash, filter);
        }
        return filters;
    }
}
