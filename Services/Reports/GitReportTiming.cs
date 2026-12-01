using System.Collections.Immutable;
using ProductivityInsights.Models.GitTiming;
using ProductivityInsights.Models.Reports;
using ProductivityInsights.Services.GitTiming;

namespace ProductivityInsights.Services.Reports;

internal static class GitReportTiming
{
    public static string[] DurationCells(ReportDurationStatistics statistics, bool unavailable)
    {
        return [Duration(statistics.Count == 0 ? null : statistics.Total), Duration(statistics.Maximum),
            Duration(statistics.Minimum), Duration(statistics.Average), Duration(statistics.Median)];

        string Duration(double? value) => value is { } hours ? GitTimingFormatting.Hours(hours)
            : unavailable ? "Unavailable" : "N/A";
    }

    public static (ReportDurationStatistics Statistics, bool Unavailable) Summarize(
        IEnumerable<GitCommitDocument> commits, ILookup<(string, string), GitCommitTiming>? timings,
        bool incompleteSources, CancellationToken token)
    {
        var unavailable = timings is null || incompleteSources;
        var prs = new Dictionary<(string, string, string, int), GitPullRequestTiming>();
        var conflicts = new HashSet<(string, string, string, int)>();
        foreach (var commit in commits)
        {
            token.ThrowIfCancellationRequested();
            foreach (var sourceKey in commit.Entity.SourceKeys)
            {
                var matches = timings?[(sourceKey, commit.Entity.Record.Id.ToUpperInvariant())].ToArray() ?? [];
                if (matches.Length == 0) unavailable = true;
                foreach (var timing in matches)
                {
                    token.ThrowIfCancellationRequested();
                    if (timing.UnavailableReason is not null)
                    {
                        unavailable = true;
                        continue;
                    }
                    foreach (var pr in timing.PullRequests)
                    {
                        token.ThrowIfCancellationRequested();
                        var key = (timing.Source.Organization.ToUpperInvariant(), timing.Source.Project.ToUpperInvariant(),
                            timing.RepositoryId.ToUpperInvariant(), pr.Id);
                        if (prs.TryGetValue(key, out var previous))
                        {
                            if (previous.Status != pr.Status || previous.OpenedAt != pr.OpenedAt || previous.MergedAt != pr.MergedAt)
                            {
                                conflicts.Add(key);
                                unavailable = true;
                            }
                        }
                        else prs.Add(key, pr);
                    }
                }
            }
        }
        var values = prs.Where(pair => !conflicts.Contains(pair.Key) && pair.Value.Status == "completed")
            .Select(pair => pair.Value.Elapsed is { } elapsed ? elapsed.TotalHours
                : throw new InvalidOperationException("A completed PR is missing its required elapsed duration."));
        return (ReportDocumentBuilder.DurationStatistics(values, token), unavailable);
    }

    public static async Task<ReportSnapshot> CollectAsync(ReportSnapshot snapshot,
        IGitCommitTimingCollector collector, CancellationToken token)
    {
        var sources = snapshot.Request.Sources.ToDictionary(source => source.Key, StringComparer.Ordinal);
        var requests = snapshot.Commits.GroupBy(commit => commit.SourceKey, StringComparer.Ordinal).Select(group =>
        {
            var source = sources[group.Key];
            return new GitTimingRequest(new(source.Key, source.Organization, source.Project, source.Scope, source.Branch!),
                group.Select(commit => commit.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray());
        }).ToImmutableArray();
        return snapshot with { CommitTimings = await collector.CollectAsync(requests, token) };
    }

    public static void Validate(ReportSnapshot snapshot, ReportInputBudget budget, CancellationToken token)
    {
        if (snapshot.CommitTimings is not { } timings) return;
        if (snapshot.Request.Analysis != "gitCommits" || timings.IsDefault)
            throw new InvalidOperationException("Commit PR timing is uninitialized or attached to a different analysis.");
        var expected = snapshot.Commits.GroupBy(commit => (commit.SourceKey, Id: commit.Id.ToUpperInvariant()))
            .ToDictionary(group => group.Key, group => group.First());
        var sources = snapshot.Request.Sources.ToDictionary(source => source.Key);
        var seen = new HashSet<(string SourceKey, string Id)>();
        foreach (var timing in timings)
        {
            token.ThrowIfCancellationRequested();
            budget.Record(timing.Source.Key, timing.Source.Organization, timing.Source.Project, timing.Source.Repository,
                timing.Source.Branch, timing.RepositoryId, timing.CommitId, timing.UnavailableReason);
            var key = (timing.Source.Key, timing.CommitId.ToUpperInvariant());
            if (!expected.TryGetValue(key, out var commit) || !seen.Add(key)
                || !sources.TryGetValue(timing.Source.Key, out var source)
                || timing.Source.Organization != source.Organization || timing.Source.Project != source.Project
                || timing.Source.Repository != source.Scope || timing.Source.Branch != source.Branch
                || timing.PullRequests.IsDefault
                || timing.UnavailableReason is null && !string.Equals(timing.RepositoryId, commit.RepositoryId, StringComparison.OrdinalIgnoreCase)
                || timing.UnavailableReason is not null && (!timing.PullRequests.IsEmpty || string.IsNullOrWhiteSpace(timing.UnavailableReason)))
                throw new InvalidOperationException("Commit PR timing has incomplete, conflicting or unrelated source evidence.");
            var target = source.Branch!.StartsWith("refs/", StringComparison.Ordinal) ? source.Branch : "refs/heads/" + source.Branch;
            var prs = new HashSet<int>();
            foreach (var pr in timing.PullRequests)
            {
                budget.Record(pr.TargetBranch, pr.Status, pr.Url);
                if (pr.Id <= 0 || !prs.Add(pr.Id) || pr.TargetBranch != target
                    || pr.Status is not ("active" or "completed" or "abandoned")
                    || (pr.Status == "completed") != pr.MergedAt.HasValue || pr.MergedAt < pr.OpenedAt)
                    throw new InvalidOperationException("Commit PR timing has invalid status, dates or target branch.");
            }
        }
        if (seen.Count != expected.Count)
            throw new InvalidOperationException("PR timing is missing selected commits; absence is not a verified empty PR association.");
    }
}
