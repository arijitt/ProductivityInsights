using System.Collections.Immutable;
using System.Globalization;
using ProductivityInsights.Models.FeatureRegistry;
using ProductivityInsights.Models.Reports;
using ProductivityInsights.Services.FeatureRegistry;

namespace ProductivityInsights.Services.Reports;

internal static class FeatureRegistryReportPresentation
{
    internal static string DetailedTitle(ReportRequest request) =>
        $"{(request.IsTeams ? "Team " : "")}Feature Registry Pull Request Analysis ({ReportFormatting.CalendarDate(request.Start)} to {ReportFormatting.CalendarDate(request.End)})";

    internal static readonly string[] Headers =
        ["PR", "Title", "Status", "Author", "Source branch", "Target branch", "Created (UTC)", "Completed by", "Completed (UTC)"];

    internal static string[] Cells(FeatureRegistryPullRequest pr) =>
        [pr.Id.ToString(CultureInfo.InvariantCulture), pr.Title, pr.Status + (pr.IsDraft ? " (draft)" : ""),
            ReportFormatting.Identity(pr.Author), pr.SourceBranch, pr.TargetBranch, ReportFormatting.Date(pr.CreatedAt),
            pr.CompletedBy is null ? "-" : ReportFormatting.Identity(pr.CompletedBy), ReportFormatting.Date(pr.CompletedAt)];

    internal static ReportSnapshot Snapshot(FeatureRegistrySnapshot data) =>
        new() { Request = data.Request, AsOf = data.FinishedAt, FeatureRegistry = data };

    internal sealed record Contributor(string Key, ReportIdentity Identity, ImmutableArray<FeatureRegistryPullRequest> Records);

    internal static Contributor[] Contributors(FeatureRegistrySnapshot data, CancellationToken token)
    {
        var request = data.Request;
        var records = data.Open.Concat(data.Completed);
        var identities = new ReportIdentityCatalog(request, records.Select(pr => pr.Attribution), token);
        var groups = records.GroupBy(pr =>
            !request.IsTeams && string.IsNullOrWhiteSpace(pr.Attribution.Id)
                && !new[] { pr.Attribution.Email, pr.Attribution.PrincipalName, pr.Attribution.Name }
                    .Any(value => value?.Contains('@') == true)
                ? "pr:" + pr.EntityKey : identities.Get(pr.Attribution).Key)
            .Select(group => new Contributor(group.Key, group.First().Attribution, group.ToImmutableArray()))
            .ToDictionary(group => group.Key, StringComparer.Ordinal);
        if (request.IsTeams)
            foreach (var member in request.Roster)
            {
                token.ThrowIfCancellationRequested();
                var key = identities.Get(member).Key;
                groups[key] = new(key, member, groups.GetValueOrDefault(key)?.Records ?? []);
            }
        return groups.Values.OrderByDescending(group => group.Records.Count(pr => pr.Status == "completed"))
            .ThenByDescending(group => group.Records.Count(pr => pr.Status == "active"))
            .ThenBy(group => group.Identity.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.Key, StringComparer.Ordinal).ToArray();
    }

    internal static ReportDocument Build(ReportSnapshot snapshot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FeatureRegistrySource.Validate(snapshot.Request);
        var budget = ReportDocumentBuilder.Validate(snapshot, token);
        var data = snapshot.FeatureRegistry
            ?? throw new InvalidOperationException("Run Feature Registry analysis again to collect its PR snapshot; export cannot requery it.");
        if (data.Request != snapshot.Request || snapshot.AsOf != data.FinishedAt || data.FinishedAt < data.StartedAt
            || data.Open.IsDefault || data.Completed.IsDefault || data.Unattributed.IsDefault
            || !snapshot.Commits.IsEmpty || !snapshot.PullRequests.IsEmpty || !snapshot.WorkItems.IsEmpty
            || !snapshot.Incidents.IsEmpty || !snapshot.IncidentActions.IsEmpty || !snapshot.SkippedSources.IsEmpty)
            throw new InvalidOperationException("The Feature Registry export snapshot does not match the executed PR-only run.");
        foreach (var pr in data.Open.Concat(data.Completed).Concat(data.Unattributed))
        {
            budget.Record(pr.Title, pr.SourceBranch, pr.TargetBranch, pr.Url);
            budget.Identity(pr.Author);
            if (pr.CompletedBy is not null) budget.Identity(pr.CompletedBy);
            if (pr.WorkItemIds is { } workItemIds)
            {
                if (workItemIds.IsDefault)
                    throw new InvalidOperationException("Feature Registry work item links were not initialized. Run Analysis again.");
                var ids = new HashSet<int>();
                foreach (var id in workItemIds)
                {
                    token.ThrowIfCancellationRequested();
                    if (id <= 0 || !ids.Add(id))
                        throw new InvalidOperationException("Feature Registry work item links contain invalid or duplicate IDs. Run Analysis again.");
                    budget.Record();
                }
            }
            if (pr.WorkItemDetails is { } details)
            {
                if (pr.WorkItemIds is not { IsDefault: false } capturedItems || details.Count != capturedItems.Length)
                    throw new InvalidOperationException("Feature Registry work item details do not match captured associations. Run Analysis again.");
                foreach (var id in capturedItems)
                {
                    token.ThrowIfCancellationRequested();
                    if (!details.TryGetValue(id, out var item) || item?.Timing is null)
                        throw new InvalidOperationException("Feature Registry work item details are incomplete or have invalid associations. Run Analysis again.");
                    budget.Record(item.Title, item.Timing.State);
                }
            }
            if (pr.TitleWorkItemLookup is { } titleLookup)
            {
                if (titleLookup.Candidates.IsDefault || titleLookup.Matched.IsDefault
                    || pr.WorkItemIds is not { IsDefault: false } capturedItems || !pr.WorkItemDescendantsCaptured)
                    throw new InvalidOperationException("Feature Registry title work item lookup is incomplete. Run Analysis again.");
                var candidates = new HashSet<int>();
                foreach (var id in titleLookup.Candidates)
                {
                    if (id <= 0 || !candidates.Add(id))
                        throw new InvalidOperationException("Feature Registry title work item candidates are invalid or duplicated. Run Analysis again.");
                    budget.Record();
                }
                var matched = new HashSet<int>();
                var knownItems = capturedItems.ToHashSet();
                foreach (var id in titleLookup.Matched)
                {
                    if (!candidates.Contains(id) || !knownItems.Contains(id) || !matched.Add(id))
                        throw new InvalidOperationException("Feature Registry title work item matches are inconsistent. Run Analysis again.");
                    budget.Record();
                }
            }
            if (pr.LinkedPullRequests is { } linkedPrs)
            {
                if (linkedPrs.IsDefault || pr.WorkItemIds is not { IsDefault: false } capturedItems || !pr.WorkItemDescendantsCaptured)
                    throw new InvalidOperationException("Feature Registry linked PR evidence has no complete work item capture. Run Analysis again.");
                var knownItems = capturedItems.ToHashSet();
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var linked in linkedPrs)
                {
                    token.ThrowIfCancellationRequested();
                    if (linked.Id <= 0 || linked.ProjectId == Guid.Empty || linked.RepositoryId == Guid.Empty
                        || string.IsNullOrWhiteSpace(linked.Project) || string.IsNullOrWhiteSpace(linked.Repository) || linked.Title is null
                        || linked.Status is not ("active" or "completed" or "abandoned") || !keys.Add(linked.EntityKey)
                        || linked.WorkItemIds.IsDefaultOrEmpty)
                        throw new InvalidOperationException("Feature Registry linked PR evidence is invalid or duplicated. Run Analysis again.");
                    budget.Record(linked.Project, linked.Repository, linked.Title, linked.Status);
                    var linkedItems = new HashSet<int>();
                    foreach (var id in linked.WorkItemIds)
                    {
                        if (!knownItems.Contains(id) || !linkedItems.Add(id))
                            throw new InvalidOperationException("Feature Registry linked PR evidence has invalid work item associations. Run Analysis again.");
                        budget.Record();
                    }
                    ValidateWorkItemTimings(linked.WorkItemIds, linked.WorkItemTimings);
                }
            }
            if (pr.UnavailableLinkedPullRequests.IsDefault)
                throw new InvalidOperationException("Feature Registry unavailable linked PR evidence was not initialized. Run Analysis again.");
            if (!pr.UnavailableLinkedPullRequests.IsEmpty)
            {
                if (pr.LinkedPullRequests is not { IsDefault: false } capturedPrs
                    || pr.WorkItemIds is not { IsDefault: false } capturedItems || !pr.WorkItemDescendantsCaptured)
                    throw new InvalidOperationException("Feature Registry unavailable linked PR evidence has no complete work item capture. Run Analysis again.");
                var knownItems = capturedItems.ToHashSet();
                var keys = capturedPrs.Select(linked => (linked.RepositoryId, linked.Id)).ToHashSet();
                foreach (var linked in pr.UnavailableLinkedPullRequests)
                {
                    token.ThrowIfCancellationRequested();
                    if (linked.Id <= 0 || linked.ProjectId == Guid.Empty || linked.RepositoryId == Guid.Empty || linked.StatusCode != 404
                        || !keys.Add((linked.RepositoryId, linked.Id)) || linked.WorkItemIds.IsDefaultOrEmpty)
                        throw new InvalidOperationException("Feature Registry unavailable linked PR evidence is invalid or duplicated. Run Analysis again.");
                    budget.Record();
                    var linkedItems = new HashSet<int>();
                    foreach (var id in linked.WorkItemIds)
                    {
                        if (!knownItems.Contains(id) || !linkedItems.Add(id))
                            throw new InvalidOperationException("Feature Registry unavailable linked PR evidence has invalid work item associations. Run Analysis again.");
                        budget.Record();
                    }
                    ValidateWorkItemTimings(linked.WorkItemIds, linked.WorkItemTimings);
                }
            }
            if (pr.FileChanges is { } changes)
            {
                if (changes.IterationId <= 0 || changes.Files.IsDefault)
                    throw new InvalidOperationException("Feature Registry changed-file metadata is incomplete. Run Analysis again.");
                foreach (var file in changes.Files)
                {
                    if (string.IsNullOrWhiteSpace(file.Path) || string.IsNullOrWhiteSpace(file.ChangeType))
                        throw new InvalidOperationException("Feature Registry changed-file metadata has a missing path or change type. Run Analysis again.");
                    budget.Record(file.Path, file.OriginalPath, file.ChangeType);
                }
            }
        }
        return new ReportDocument
        {
            Snapshot = snapshot,
            Title = $"Feature Registry Pull Requests ({snapshot.Request.View})",
            SourceHeading = "Open PRs",
            OverallHeading = "Completed PRs",
            SourceRows = [],
            OverallRows = [],
            MetricNotes =
            [
                "Exact successful Run Analysis snapshot; exporting does not refresh PR state.",
                "Open PRs include drafts across all target branches, regardless of creation date. Completed PRs use the inclusive completion-time window. Abandoned PRs are excluded.",
                "Teams includes open PRs authored by a roster member and completed PRs completed by a roster member (closedBy). Unknown, ambiguous or conflicting membership is disclosed separately, not credited as roster activity.",
                "PRs are live paginated reads during the recorded collection interval, not an atomic historical snapshot. Run Analysis again to refresh.",
                "Linked PR evidence includes all recorded statuses and dates; it does not change Feature Registry contributor attribution, counts or date/status filters.",
                FeatureRegistryLinkedPullRequestFormatting.CompletionDurationExplanation,
                FeatureRegistryWorkItemFormatting.OpenDurationExplanation
            ]
        };

        void ValidateWorkItemTimings(ImmutableArray<int> ids, ImmutableDictionary<int, FeatureRegistryWorkItemTiming>? timings)
        {
            if (timings is null) return;
            if (timings.Count != ids.Length)
                throw new InvalidOperationException("Feature Registry work item timing does not match the linked PR associations. Run Analysis again.");
            foreach (var id in ids)
            {
                token.ThrowIfCancellationRequested();
                if (!timings.TryGetValue(id, out var timing) || timing is null)
                    throw new InvalidOperationException("Feature Registry work item timing is incomplete or has invalid associations. Run Analysis again.");
                budget.Record(timing.State);
            }
        }
    }

    internal static IEnumerable<(string Label, string Value)> Metadata(FeatureRegistrySnapshot data)
    {
        yield return ("Source", "msdata/A365/FeatureRegistry (all branches; PRs only)");
        yield return ("Analysis", "Feature Registry");
        yield return ("View", data.Request.View);
        yield return ("Run ID", data.Request.RunId.ToString());
        yield return ("Completed range start (inclusive)", ReportFormatting.Date(data.Request.Start));
        yield return ("Completed range end (inclusive)", ReportFormatting.Date(data.Request.End));
        yield return ("Collection started", ReportFormatting.Date(data.StartedAt));
        yield return ("Collection finished", ReportFormatting.Date(data.FinishedAt));
        yield return ("Manager", data.Request.Manager ?? "-");
    }

    internal static ReportOutput Summary(ReportDocument document, string detailedName, CancellationToken token,
        bool countOnly, TextWriter? destination, int maximumBytes)
    {
        var data = document.Snapshot.FeatureRegistry!;
        var teams = data.Request.IsTeams;
        var output = new ReportOutput(token, countOnly, destination, maximumBytes);
        if (teams)
        {
            output.Append("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\" />\n<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />\n<title>");
            output.Html(DetailedTitle(data.Request));
            output.Append("</title>\n<style>\n");
            HtmlSummaryReportWriter.WriteStyles(output, referenceStyle: true);
            output.Append("\n</style>\n</head>\n<body>\n<h1>");
            output.Html(DetailedTitle(data.Request));
            output.Append("</h1>\n<div class=\"meta\">Generated ");
            output.Html(ReportFormatting.CompactTimestamp(document.Snapshot.AsOf));
            output.Append("</div>\n");
            if (!data.Unattributed.IsEmpty)
                output.Append("<p class=\"report-warning\">Membership-unavailable PRs are excluded from roster counts, not evidence of zero activity. See the captured PR evidence below.</p>\n");
            AvailabilityWarning();
            var rows = Contributors(data, token).Select(group => new
            {
                Name = group.Identity.DisplayName,
                Open = group.Records.Count(pr => pr.Status == "active"),
                Completed = group.Records.Count(pr => pr.Status == "completed")
            }).ToArray();
            foreach (var byRepository in new[] { true, false })
            {
                output.Append("<h2>");
                output.Html($"TEAM FEATURE REGISTRY PULL REQUEST SUMMARY{(byRepository ? " BY REPOSITORY" : "")} ({ReportFormatting.CalendarDate(data.Request.Start)} to {ReportFormatting.CalendarDate(data.Request.End)})");
                output.Append("</h2>\n<table>\n<thead><tr>");
                var headers = byRepository
                    ? new[] { "\U0001F464 Team Member", "\U0001F4C2 Repository", "\U0001F513 Open PRs", "\u2705 Completed PRs" }
                    : new[] { "\U0001F464 Team Member", "\U0001F513 Open PRs", "\u2705 Completed PRs", "\U0001F4C2 Repositories" };
                foreach (var header in headers)
                {
                    output.Append("<th scope=\"col\">"); output.Html(header); output.Append("</th>");
                }
                output.Append("</tr></thead>\n<tbody>\n");
                foreach (var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    var active = row.Open != 0 || row.Completed != 0;
                    var cells = byRepository
                        ? new[] { row.Name, active ? "msdata/A365/FeatureRegistry" : "\u2014",
                            ReportFormatting.Number(row.Open), ReportFormatting.Number(row.Completed) }
                        : new[] { row.Name, ReportFormatting.Number(row.Open), ReportFormatting.Number(row.Completed),
                            active ? "FeatureRegistry" : "" };
                    output.Append("<tr>");
                    foreach (var cell in cells)
                    {
                        output.Append("<td>");
                        if (cell.Length != 0) output.Html(cell);
                        output.Append("</td>");
                    }
                    output.Append("</tr>\n");
                }
                output.Append("</tbody></table>\n");
            }
            output.Append("<details class=\"report-context\"><summary>Captured inputs, sources and PR evidence</summary>\n<div class=\"meta\">\n");
        }
        else
        {
            output.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>");
            output.Html(document.Title);
            output.Append("""
            </title><style>
            :root{color-scheme:dark}body{background:#1e1e1e;color:#e0e0e0;font-family:'Segoe UI',Arial,sans-serif;margin:24px}
            h1,h2,a{color:#9cdcfe}table{border-collapse:collapse;width:100%;table-layout:fixed}
            th,td{border:1px solid #3e3e42;padding:6px;vertical-align:top;white-space:pre-wrap;overflow-wrap:anywhere}th{background:#2d2d30}
            p,li,h1,h2{overflow-wrap:anywhere}@media print{:root{color-scheme:light}body{background:white;color:black}h1,h2,a{color:black}th{background:#eee}thead{display:table-header-group}}
            </style></head><body><h1>
            """);
            output.Html(document.Title);
            output.Append("</h1>");
            AvailabilityWarning();
        }
        foreach (var (label, value) in Metadata(data))
        {
            output.Append("<p><strong>"); output.Html(label); output.Append(":</strong> ");
            output.Html(value); output.Append("</p>");
        }
        output.Append("<ul>");
        foreach (var note in document.MetricNotes) { output.Append("<li>"); output.Html(note); output.Append("</li>"); }
        output.Append("</ul>");
        if (teams) output.Append("</div>\n");
        Table("Open PRs", data.Open);
        Table("Completed PRs", data.Completed);
        if (!data.Unattributed.IsEmpty)
            Table("Membership unavailable - excluded from roster counts, not evidence of zero activity", data.Unattributed);
        output.Append("<p><a href=\""); output.Html(ReportFormatting.MarkdownFileUrl(detailedName));
        output.Append("\">Read the detailed HTML report</a></p>");
        output.Append(teams ? "</details>\n</body>\n</html>\n" : "</body></html>");
        return output;

        void AvailabilityWarning()
        {
            if (!FeatureRegistryLinkedPullRequestFormatting.HasUnavailable(data)) return;
            output.Append("<p class=\"report-warning\">");
            output.Html(FeatureRegistryLinkedPullRequestFormatting.UnavailableNotice);
            output.Append("</p>\n");
        }

        void Table(string label, IReadOnlyList<FeatureRegistryPullRequest> records)
        {
            output.Append("<h2>"); output.Html($"{label} ({records.Count})"); output.Append("</h2>");
            if (records.Count == 0)
            {
                output.Append(data.Unattributed.IsEmpty ? "<p>No matching PRs in the collected snapshot.</p>"
                    : "<p>No attributed PRs; membership-unavailable records are listed separately.</p>");
                return;
            }
            output.Append("<table><thead><tr>");
            foreach (var header in Headers) { output.Append("<th>"); output.Html(header); output.Append("</th>"); }
            output.Append("</tr></thead><tbody>");
            foreach (var pr in records)
            {
                token.ThrowIfCancellationRequested();
                output.Append("<tr>");
                var cells = Cells(pr);
                for (var index = 0; index < cells.Length; index++)
                {
                    output.Append("<td>");
                    if (index < 2) { output.Append("<a href=\""); output.Html(pr.Url); output.Append("\">"); }
                    output.Html(cells[index]);
                    if (index < 2) output.Append("</a>");
                    output.Append("</td>");
                }
                output.Append("</tr><tr class=\"feature-registry-linked-evidence\"><td colspan=\"");
                output.Html(Headers.Length.ToString(CultureInfo.InvariantCulture));
                output.Append("\">");
                WorkItemTable(pr);
                output.Append("<strong>Linked PRs:</strong> ");
                if (FeatureRegistryLinkedPullRequestFormatting.Notice(pr.LinkedPullRequests, pr.TitleWorkItemLookup, pr.UnavailableLinkedPullRequests.Length) is { } linkedNotice)
                    output.Html(linkedNotice);
                if (pr.LinkedPullRequests is { IsEmpty: false } || !pr.UnavailableLinkedPullRequests.IsEmpty)
                {
                    output.Append("<table class=\"feature-registry-linked-table\" style=\"table-layout:fixed;margin:0\" aria-label=\"Linked PRs\"><thead><tr>");
                    foreach (var header in new[] { "Title", "Source Work Item", "Status", "Duration", "Link" })
                    {
                        output.Append(header == "Title" ? "<th scope=\"col\" style=\"width:35%\">" : "<th scope=\"col\">");
                        output.Html(header); output.Append("</th>");
                    }
                    output.Append("</tr></thead><tbody>");
                    if (pr.LinkedPullRequests is { } linkedPrs)
                        foreach (var linked in linkedPrs)
                        {
                            token.ThrowIfCancellationRequested();
                            output.Append("<tr><td>"); output.Html(linked.Title); output.Append("</td><td>");
                            LinkedWorkItems(linked.WorkItemIds, linked.WorkItemTimings);
                            output.Append("</td><td>"); output.Html(FeatureRegistryLinkedPullRequestFormatting.Status(linked));
                            output.Append("</td><td>"); output.Html(FeatureRegistryLinkedPullRequestFormatting.CompletionDuration(linked));
                            output.Append("</td><td><a href=\""); output.Html(linked.Url); output.Append("\">");
                            output.Html(FeatureRegistryLinkedPullRequestFormatting.Label(linked)); output.Append("</a></td></tr>");
                        }
                    foreach (var linked in pr.UnavailableLinkedPullRequests)
                    {
                        token.ThrowIfCancellationRequested();
                        output.Append("<tr><td>Unavailable</td><td>"); LinkedWorkItems(linked.WorkItemIds, linked.WorkItemTimings);
                        output.Append("</td><td>"); output.Html(FeatureRegistryLinkedPullRequestFormatting.Status(linked));
                        output.Append("</td><td>Unavailable</td><td>"); output.Html(FeatureRegistryLinkedPullRequestFormatting.Reference(linked));
                        output.Append("</td></tr>");
                    }
                    output.Append("</tbody></table>");
                }
                output.Append("</td></tr>");
            }
            output.Append("</tbody></table>");
        }

        void WorkItemTable(FeatureRegistryPullRequest pr)
        {
            output.Append("<strong>Work Items:</strong> ");
            if (FeatureRegistryWorkItemFormatting.Notice(pr.WorkItemIds, pr.WorkItemDescendantsCaptured, pr.TitleWorkItemLookup) is { } notice)
            {
                output.Html(notice); output.Append(" ");
            }
            if (FeatureRegistryWorkItemFormatting.TitleNotice(pr.TitleWorkItemLookup) is { } titleNotice)
            {
                output.Html(titleNotice); output.Append(" ");
            }
            if (pr.WorkItemIds is not { IsEmpty: false } ids) return;
            output.Append("<table class=\"feature-registry-work-item-table\" style=\"table-layout:fixed\" aria-label=\"Work Items\"><thead><tr>");
            foreach (var header in new[] { "Title", "Opened on", "Closed on", "Duration", "Link" })
            {
                output.Append(header == "Title" ? "<th scope=\"col\" style=\"width:35%\">" : "<th scope=\"col\">");
                output.Html(header); output.Append("</th>");
            }
            output.Append("</tr></thead><tbody>");
            foreach (var id in ids)
            {
                token.ThrowIfCancellationRequested();
                var item = pr.WorkItemDetails?.GetValueOrDefault(id);
                output.Append("<tr><td>"); output.Html(FeatureRegistryWorkItemFormatting.Title(item));
                output.Append("</td><td>"); output.Html(FeatureRegistryWorkItemFormatting.OpenedOn(item?.Timing));
                output.Append("</td><td>"); output.Html(FeatureRegistryWorkItemFormatting.ClosedOn(item?.Timing));
                output.Append("</td><td>"); output.Html(FeatureRegistryWorkItemFormatting.OpenDuration(item?.Timing, data.FinishedAt));
                output.Append("</td><td><a href=\""); output.Html(FeatureRegistryWorkItemFormatting.Url(id));
                output.Append("\">#"); output.Html(id.ToString(CultureInfo.InvariantCulture)); output.Append("</a></td></tr>");
            }
            output.Append("</tbody></table>");
        }

        void LinkedWorkItems(ImmutableArray<int> ids, ImmutableDictionary<int, FeatureRegistryWorkItemTiming>? timings)
        {
            for (var index = 0; index < ids.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                if (index != 0) output.Append(", ");
                output.Append("<a href=\""); output.Html(FeatureRegistryWorkItemFormatting.Url(ids[index]));
                output.Append("\">#"); output.Html(ids[index].ToString(CultureInfo.InvariantCulture)); output.Append("</a>");
                output.Append(" - Open time: ");
                output.Html(FeatureRegistryWorkItemFormatting.OpenDuration(timings?.GetValueOrDefault(ids[index]), data.FinishedAt));
            }
        }
    }
}
