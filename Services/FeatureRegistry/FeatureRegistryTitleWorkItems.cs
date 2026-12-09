using System.Collections.Immutable;
using System.Globalization;
using ProductivityInsights.Services.Reports;

namespace ProductivityInsights.Services.FeatureRegistry;

internal static class FeatureRegistryTitleWorkItems
{
    internal static ImmutableArray<int> Candidates(string title, ReportInputBudget budget, CancellationToken token)
    {
        var ids = new SortedSet<int>();
        for (var index = 0; index < title.Length;)
        {
            token.ThrowIfCancellationRequested();
            if (title[index] is < '0' or > '9') { index++; continue; }
            var start = index++;
            while (index < title.Length && title[index] is >= '0' and <= '9') index++;
            budget.Record();
            if (int.TryParse(title.AsSpan(start, index - start), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                ids.Add(id);
        }
        return ids.ToImmutableArray();
    }
}
