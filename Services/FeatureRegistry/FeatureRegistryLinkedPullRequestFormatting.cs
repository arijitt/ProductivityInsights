using System.Collections.Immutable;
using System.Globalization;
using ProductivityInsights.Models.FeatureRegistry;
using ProductivityInsights.Services.GitTiming;

namespace ProductivityInsights.Services.FeatureRegistry;

public static class FeatureRegistryLinkedPullRequestFormatting
{
    public const string UnavailableNotice = "Some linked PR metadata is unavailable (HTTP 404: missing or inaccessible). Recorded references and linking work items are retained; Feature Registry PR counts are unchanged. Run Analysis to retry.";
    public const string CompletionDurationExplanation = "Linked PR completion duration is wall-clock time in total hours, rounded to two decimals, from creation to completion. Active and abandoned PRs are not completed; missing captured timestamps are unavailable. It is not active engineering time.";

    public static string CompletionDuration(FeatureRegistryLinkedPullRequest pr)
    {
        if (pr.Status is "active" or "abandoned") return "N/A (not completed)";
        if (pr.Status != "completed") return "Unavailable - unsupported PR status.";
        if (pr.CreatedAt is not { } created || created == default || pr.CompletedAt is not { } completed || completed == default)
            return "Unavailable - timestamps were not captured; run analysis again.";
        if (completed < created) return "Unavailable - timestamps are out of order.";
        return GitTimingFormatting.Hours((completed - created).TotalHours);
    }

    public static bool HasUnavailable(FeatureRegistrySnapshot data) => data.Open.Concat(data.Completed).Concat(data.Unattributed)
        .Any(pr => !pr.UnavailableLinkedPullRequests.IsDefaultOrEmpty);

    public static string Label(FeatureRegistryLinkedPullRequest pr) =>
        $"{pr.Project}/{pr.Repository} #{pr.Id.ToString(CultureInfo.InvariantCulture)}";

    public static string Status(FeatureRegistryLinkedPullRequest pr) => pr.Status + (pr.IsDraft ? " (draft)" : "");

    public static string Status(FeatureRegistryUnavailableLinkedPullRequest pr) =>
        $"Unavailable (HTTP {pr.StatusCode}: missing or inaccessible)";

    public static string Reference(FeatureRegistryUnavailableLinkedPullRequest pr) =>
        $"PR #{pr.Id.ToString(CultureInfo.InvariantCulture)} (repository {pr.RepositoryId:D}; project {pr.ProjectId?.ToString("D") ?? "not recorded"})";

    public static string Label(FeatureRegistryUnavailableLinkedPullRequest pr) =>
        Reference(pr) + " - " + Status(pr);

    public static string? Notice(ImmutableArray<FeatureRegistryLinkedPullRequest>? records,
        FeatureRegistryTitleWorkItemLookup? titleLookup = null, int unavailableCount = 0)
    {
        if (records is not { } items) return "Linked PRs were not captured; run analysis again.";
        var titleNotice = titleLookup is { } lookup && lookup.Matched.Length != lookup.Candidates.Length
            ? items.IsEmpty && unavailableCount == 0 ? "No linked PRs found for verified work items; unverified title candidates are not covered."
                : "Linked PRs cover verified work items only; unverified title candidates are not covered."
            : null;
        if (unavailableCount != 0) return UnavailableNotice + (titleNotice is null ? "" : " " + titleNotice);
        return titleNotice ?? (items.IsEmpty ? "No PRs linked to these work items." : null);
    }
}
