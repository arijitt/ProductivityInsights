using System.Collections.Immutable;
using System.Net;
using System.Text;
using ProductivityInsights.Models;
using ProductivityInsights.Models.GitTiming;
using ProductivityInsights.Services.GitTiming;

namespace ProductivityInsights.Components.Pages;

public partial class AnalysisOptions
{
    private GitCommitTimingLoader? gitTimingLoader;
    private bool CanRetryGitCommitTiming => displayedExportRun?.CommitTiming is { } timing
        && (timing.Error is not null || (timing.Results?.Any(result => result.UnavailableReason is not null) ?? false));

    private async Task RetryGitCommitTimingAsync()
    {
        if (gitTimingLoader is { } loader && ReferenceEquals(loader.State, displayedExportRun?.CommitTiming))
            await loader.RetryAsync();
        else
            ReportExportLogger.LogDebug("Ignoring PR timing retry for an inactive analysis.");
    }

    private void RememberGitCommitDetails(ExportRun? run, int version, string contributor, GitCommitCollection commits)
    {
        if (run is not null && ReferenceEquals(run, displayedExportRun) && version == analysisOperationVersion)
            run.CommitDetails[contributor] = commits;
    }

    private void OnGitCommitTimingChanged(GitCommitTimingState timing)
    {
        if (reportDisposed || displayedExportRun is not { } run || !ReferenceEquals(run.CommitTiming, timing))
            return;
        RefreshGitCommitTimingDetails(run, timing);
        StateHasChanged();
    }

    private void RefreshGitCommitTimingDetails(ExportRun run, GitCommitTimingState timing)
    {
        foreach (var (contributor, commits) in run.CommitDetails)
            contributorDetails[contributor] = BuildCodeContributionDetails(contributor, commits, timing);
    }

    private static void AppendInlineGitCommitTiming(StringBuilder html, GitCommit commit, GitCommitTimingState? timing)
    {
        html.Append("<div class='commit-pr-timing mt-2 mb-2'>");
        foreach (var row in GitCommitTimingRows(commit, timing))
        {
            Field("\U0001F680", "Opened (UTC)", row.Opened);
            Field("\U0001F500", "Merged (UTC)", row.Merged);
            Field("\u23F1\uFE0F", "Elapsed PR time", row.Elapsed);
        }
        html.Append("<div class='small text-muted'>Elapsed PR time is wall-clock time, not active engineering time. Duration is shown in total hours, rounded to two decimal places.</div></div>");

        void Field(string icon, string label, string value) =>
            html.Append("<div class='commit-info'><span aria-hidden='true'>").Append(icon)
                .Append("</span> <strong>").Append(WebUtility.HtmlEncode(label))
                .Append(":</strong> ").Append(WebUtility.HtmlEncode(value)).Append("</div>");
    }

    private static void AppendMemberGitCommitTimingTable(StringBuilder html, string contributor,
        IReadOnlyList<GitCommit> commits, GitCommitTimingState? timing)
    {
        html.Append("<hr class='commit-separator'/>")
            .Append("<section class='member-git-timing mt-3'><h6>Commit PR timing for ")
            .Append(WebUtility.HtmlEncode(contributor)).Append("</h6>");
        html.Append("<p class='small text-muted'>Oldest to newest by recorded commit time. Elapsed PR time is wall-clock time, not active engineering time. Duration is shown in total hours, rounded to two decimal places.</p>")
            .Append("<div class='table-responsive'><table class='table table-sm table-bordered'><thead><tr>");
        foreach (var heading in new[] { "Source", "Commit", "Commit time", "PR", "Opened (UTC)", "Merged (UTC)", "Elapsed PR time" })
            html.Append("<th scope='col'>").Append(heading).Append("</th>");
        html.Append("</tr></thead><tbody>");
        foreach (var commit in commits)
            foreach (var row in GitCommitTimingRows(commit, timing))
            {
                html.Append("<tr>");
                Cell(row.Source);
                Cell(commit.CommitId ?? "Unavailable");
                Cell(commit.CommitterDate == default ? "Unavailable"
                    : commit.CommitterDate.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
                html.Append("<td>");
                if (Uri.TryCreate(row.Url, UriKind.Absolute, out var url) && url.Scheme is "https" or "http")
                    html.Append("<a href='").Append(WebUtility.HtmlEncode(row.Url))
                        .Append("' target='_blank' rel='noopener noreferrer'>").Append(WebUtility.HtmlEncode(row.PullRequest)).Append("</a>");
                else html.Append(WebUtility.HtmlEncode(row.PullRequest));
                html.Append("</td>");
                Cell(row.Opened);
                Cell(row.Merged);
                Cell(row.Elapsed);
                html.Append("</tr>");
            }
        html.Append("</tbody></table></div></section>");

        void Cell(string value) => html.Append("<td>").Append(WebUtility.HtmlEncode(value)).Append("</td>");
    }

    private static void AppendMemberGitTimingStatistics(StringBuilder html, IReadOnlyList<GitCommit> commits,
        GitCommitTimingState? timing)
    {
        var unavailable = timing is null || timing.Error is not null;
        var loading = timing is { Error: null, Results: null };
        var records = new List<GitCommitTiming>();
        if (timing is { Error: null, Results: not null })
            foreach (var commit in commits)
            {
                var matches = timing.ForCommit(commit.Organization, commit.ProjectName, commit.RepositoryId, commit.CommitId).ToArray();
                if (matches.Length == 0 || matches.Any(match => match.UnavailableReason is not null))
                    unavailable = true;
                records.AddRange(matches.Where(match => match.UnavailableReason is null));
            }

        var hours = new List<double>();
        foreach (var group in records.SelectMany(record => record.PullRequests.Select(pr => new
        {
            Key = (record.Source.Organization.ToUpperInvariant(), record.Source.Project.ToUpperInvariant(),
                record.RepositoryId.ToUpperInvariant(), pr.Id),
            Pr = pr
        })).GroupBy(item => item.Key, item => item.Pr))
        {
            if (group.Select(pr => (pr.Status.ToUpperInvariant(), pr.OpenedAt, pr.MergedAt)).Distinct().Skip(1).Any())
            {
                unavailable = true;
                continue;
            }
            var pr = group.First();
            if (!string.Equals(pr.Status, "completed", StringComparison.OrdinalIgnoreCase)) continue;
            if (pr.Elapsed is not { } elapsed || elapsed < TimeSpan.Zero)
            {
                unavailable = true;
                continue;
            }
            hours.Add(elapsed.TotalHours);
        }

        hours.Sort();
        var count = hours.Count;
        double? total = count == 0 ? null : hours.Sum();
        double? median = count == 0 ? null : count % 2 == 0
            ? (hours[count / 2 - 1] + hours[count / 2]) / 2 : hours[count / 2];
        var empty = loading ? "Loading..." : unavailable ? "Unavailable" : "N/A";
        html.Append("<div class='member-git-timing-statistics mb-3'><h6 class='fw-bold mt-3'><span aria-hidden='true'>\u23F1\uFE0F</span> Commit PR elapsed time</h6>");
        Field("Total duration", total);
        Field("Max duration", count == 0 ? null : hours[^1]);
        Field("Min duration", count == 0 ? null : hours[0]);
        Field("Average duration", count == 0 ? null : total / count);
        Field("Median duration", median);
        html.Append("<p class='small text-muted mb-0'>");
        if (loading) html.Append("PR timing is being collected.");
        else if (count == 0 && unavailable) html.Append("No completed PR durations are available.");
        else html.Append("Based on ").Append(count).Append(" distinct completed PRs with recorded durations.");
        html.Append(" Total duration is the sum of elapsed times (average duration multiplied by PR count), calculated before rounding. Each source-qualified PR is counted once per member, even across multiple commits. Unmerged PRs are excluded.</p>");
        if (unavailable)
            html.Append("<p class='small text-warning mb-0'>Some PR timing is unavailable or inconsistent. Statistics cover known completed PR durations only; missing durations are not treated as zero.</p>");
        html.Append("</div>");

        void Field(string label, double? value) => html.Append("<div><strong>").Append(label)
            .Append(":</strong> ")
            .Append(WebUtility.HtmlEncode(value is { } number ? GitTimingFormatting.Hours(number) : empty))
            .Append("</div>");
    }

    private sealed record GitTimingRow(string Source, string PullRequest, string Opened, string Merged, string Elapsed, string? Url = null);

    private static IEnumerable<GitTimingRow> GitCommitTimingRows(GitCommit commit, GitCommitTimingState? timing)
    {
        var source = $"{commit.Organization}/{commit.ProjectName}/{commit.RepositoryId}";
        if (timing?.Error is { } error)
            return [Missing("Unavailable", error)];
        if (timing is null)
            return [Missing("Unavailable", "Run this analysis again to capture PR timing.")];
        if (timing.Results is null)
            return [Missing("Loading...", "PR timing is being collected.")];
        var matches = timing.ForCommit(commit.Organization, commit.ProjectName, commit.RepositoryId, commit.CommitId).ToArray();
        if (matches.Length == 0)
            return [Missing("Unavailable", "No source-qualified PR timing was collected for this commit.")];
        return matches.SelectMany(match => match.PullRequests.IsEmpty
            ? new[] { Missing(match.UnavailableReason is null ? "N/A" : "Unavailable", GitTimingFormatting.NoMatch(match)) with { Source = match.Source.Label } }
            : match.PullRequests.Select(pr => new GitTimingRow(match.Source.Label, $"#{pr.Id} ({pr.Status})",
                GitTimingFormatting.Date(pr.OpenedAt), GitTimingFormatting.Date(pr.MergedAt), GitTimingFormatting.Elapsed(pr), pr.Url)));

        GitTimingRow Missing(string value, string reason) => new(source, reason, value, value, value);
    }

    private GitCommitTimingState CaptureGitCommitTiming(ExportRun run)
    {
        var requests = new Dictionary<GitTimingSource, List<string>>();
        void Add(string organization, string project, string repository, string branch, string? commitId)
        {
            var source = run.Request.Sources.SingleOrDefault(source =>
                string.Equals(source.Organization, organization, StringComparison.OrdinalIgnoreCase)
                && string.Equals(source.Project, project, StringComparison.OrdinalIgnoreCase)
                && string.Equals(source.Scope, repository, StringComparison.OrdinalIgnoreCase)
                && source.Branch == branch)
                ?? throw new InvalidOperationException("Commit PR timing has no matching captured source.");
            if (string.IsNullOrWhiteSpace(commitId))
                throw new InvalidOperationException("Commit PR timing requires a recorded commit ID.");
            var key = new GitTimingSource(source.Key, source.Organization, source.Project, source.Scope, source.Branch!);
            if (!requests.TryGetValue(key, out var ids)) requests.Add(key, ids = []);
            ids.Add(commitId);
        }
        try
        {
            if (run.Request.View != "teams" && displayedSelectionResult is { } selection)
            {
                foreach (var (commit, source) in selection.CommitSources)
                    Add(source.Organization, source.Project, source.Scope, source.Branch!, commit.commitId);
            }
            else
            {
                foreach (var commit in commitCollection?.value ?? [])
                {
                    if (run.Request.View == "teams" && commit.commitId is { } id && teamsCommitSourceMap.TryGetValue(id, out var source))
                        Add(source.Org, source.Project, source.Repo, source.Branch, id);
                    else if (run.Request.Sources.Length == 1)
                    {
                        var captured = run.Request.Sources[0];
                        Add(captured.Organization, captured.Project, captured.Scope, captured.Branch!, commit.commitId);
                    }
                    else throw new InvalidOperationException("The commit's source is unavailable; PR timing cannot be inferred.");
                }
            }
            return new(requests.Select(pair => new GitTimingRequest(pair.Key,
                pair.Value.Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray())).ToImmutableArray());
        }
        catch (InvalidOperationException exception)
        {
            ReportExportLogger?.LogWarning(exception, "Commit PR timing input capture failed");
            return new([]) { Error = exception.Message };
        }
    }
}
