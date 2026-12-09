using System.Collections.Immutable;
using System.Globalization;
using ProductivityInsights.Models.FeatureRegistry;
using ProductivityInsights.Services.GitTiming;

namespace ProductivityInsights.Services.FeatureRegistry;

public static class FeatureRegistryWorkItemFormatting
{
    public const string OpenDurationExplanation = "Work item open time is wall-clock time in total hours from creation to its recorded closed date. Uncompleted items show N/A (not completed). Missing creation dates, closed items without closure timestamps, and inconsistent dates are unavailable. This is not active engineering time or cumulative time across reopened periods; no state history is collected. Exports use captured timestamps.";

    public static string OpenDuration(FeatureRegistryWorkItemTiming? timing, DateTimeOffset? asOf)
    {
        if (timing?.CreatedAt is not { } created || created == default)
            return "Unavailable - creation time was not captured; run analysis again.";
        if (timing.ClosedAt is null && timing.State?.Trim().ToUpperInvariant() is "CLOSED" or "DONE" or "COMPLETED" or "REMOVED" or "CANCELED" or "CANCELLED")
            return "Unavailable - closed date was not recorded.";
        var end = timing.ClosedAt ?? asOf;
        if (end is null || end == default(DateTimeOffset))
            return "Unavailable - analysis time was not captured.";
        if (end < created || asOf is { } captured && end > captured)
            return "Unavailable - timestamps are out of order.";
        return timing.ClosedAt is null ? "N/A (not completed)"
            : GitTimingFormatting.Hours((end.Value - created).TotalHours) + " (to recorded close)";
    }

    public static string Url(int id) => "https://dev.azure.com/msdata/_workitems/edit/" + id.ToString(CultureInfo.InvariantCulture);

    public static string Title(FeatureRegistryWorkItem? item) => string.IsNullOrWhiteSpace(item?.Title) ? "Unavailable" : item.Title;

    public static string OpenedOn(FeatureRegistryWorkItemTiming? timing) => Date(timing?.CreatedAt);

    public static string ClosedOn(FeatureRegistryWorkItemTiming? timing) => timing?.ClosedAt is { } closed
        ? Date(closed) : timing is null ? "Unavailable" : "Not recorded";

    private static string Date(DateTimeOffset? value) => value is { } date && date != default
        ? date.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) : "Unavailable";

    public static string? Notice(ImmutableArray<int>? ids, bool descendantsCaptured,
        FeatureRegistryTitleWorkItemLookup? titleLookup = null) => ids is not { } items
        ? "Work item links were not captured; run analysis again."
        : items.IsEmpty ? titleLookup is { Candidates.IsEmpty: false }
            ? "No verified work items from the PR title." : "No linked work item."
        : descendantsCaptured ? null : "Child work items were not captured; run analysis again.";

    public static string? TitleNotice(FeatureRegistryTitleWorkItemLookup? lookup)
    {
        if (lookup is null || lookup.Candidates.IsEmpty) return null;
        var matched = lookup.Matched.ToHashSet();
        var missing = lookup.Candidates.Where(id => !matched.Contains(id)).ToArray();
        var notes = new List<string>();
        if (!lookup.Matched.IsEmpty)
            notes.Add("Title-derived work item IDs (inferred): " + string.Join(", ", lookup.Matched.Select(Id)) + ".");
        if (missing.Length != 0)
            notes.Add("Title numbers not verified (missing or inaccessible): " + string.Join(", ", missing.Select(Id)) + ".");
        return string.Join(" ", notes);

        static string Id(int id) => id.ToString(CultureInfo.InvariantCulture);
    }
}
