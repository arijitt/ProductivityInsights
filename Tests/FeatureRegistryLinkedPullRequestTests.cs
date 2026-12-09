using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Xml.Linq;
using ProductivityInsights.Models.FeatureRegistry;
using ProductivityInsights.Models.Reports;
using ProductivityInsights.ReportTests.AdoReports;
using ProductivityInsights.Services.FeatureRegistry;
using ProductivityInsights.Services.Reports;
using static ProductivityInsights.ReportTests.CompatibilityTests;
using static ProductivityInsights.ReportTests.FeatureRegistryTests;

namespace ProductivityInsights.ReportTests;

public static class FeatureRegistryLinkedPullRequestTests
{
    public static async Task RunAsync()
    {
        foreach (var view in new[] { "details", "trends", "teams" })
        {
            using var handler = Http();
            using var client = new HttpClient(handler);
            var data = await Collector(client).CollectAsync(Request(view), default);
            var records = data.Open.Concat(data.Completed).ToDictionary(pr => pr.Id);
            string[] Expected(int id) => id switch
            {
                1 => ["A365/Engine/11:101,1101", "A365/Engine/12:1101", "HDInsight/Worker/11:1201"],
                2 => [],
                3 => ["A365/Engine/13:302"],
                _ => ["A365/Engine/11:101,1101", "A365/Engine/12:401,1101", "HDInsight/Worker/11:1201"]
            };
            foreach (var pr in records.Values)
                Require(pr.LinkedPullRequests is { } linked && linked.Select(item =>
                    $"{item.Project}/{item.Repository}/{item.Id}:{string.Join(',', item.WorkItemIds)}").SequenceEqual(Expected(pr.Id)),
                    "Each Feature Registry PR must retain exactly the PRs linked to its own work item closure, with deduplicated item associations.");
            Require(records[1].LinkedPullRequests!.Value.Count(pr => pr.Id == 11) == 2
                && records[1].LinkedPullRequests!.Value.Any(pr => pr.IsDraft && pr.Status == "active")
                && records[3].LinkedPullRequests!.Value.Single().Status == "abandoned"
                && data.Open.Length == 2 && data.Completed.Length == 2,
                "Linked PRs include drafts, old completions and abandoned PRs without merging same-numbered repositories or changing contributor totals.");
            var metadataReads = handler.Requests.Where(url => url.Contains("includeWorkItemRefs=false")).ToArray();
            Require(metadataReads.Length == 4 && metadataReads.Distinct().Count() == 4,
                "Read each source-qualified linked PR once across all work items and Feature Registry PRs.");
            var before = handler.Requests.Count;
            var document = ReportDocumentBuilder.Build(Wrap(data));
            var summary = HtmlSummaryReportWriter.Write(document, "Feature_Detailed.html");
            var detail = HtmlDetailedReportWriter.Write(document);
            Require(!summary.Contains("Open duration") && !detail.Contains("Open duration"),
                "Primary Feature Registry PRs must not retain an open-duration field or column.");
            var summaryRows = Element(summary, "body").Descendants("tr").Where(row => row.Element("td")?.Element("a") is not null).ToArray();
            foreach (var row in summaryRows)
            {
                var pr = records[int.Parse(row.Element("td")!.Value)];
                var cell = row.ElementsAfterSelf("tr").First().Element("td")!;
                Require((string?)cell.Attribute("colspan") == row.Elements("td").Count().ToString(CultureInfo.InvariantCulture),
                    "Linked PR evidence must span the full originating PR row rather than squeeze into one evidence column.");
                var lines = cell.Descendants("table").Where(IsLinkedTable).SelectMany(table => table.Element("tbody")!.Elements("tr")).ToArray();
                Require(lines.Length == pr.LinkedPullRequests!.Value.Length, "The summary must retain every linked PR under its originating PR.");
                foreach (var (line, linked) in lines.Zip(pr.LinkedPullRequests.Value)) CheckRow(line, linked);
                if (lines.Length == 0) Require(cell.Element("table") is null && cell.Value.EndsWith("No linked PRs found for verified work items; unverified title candidates are not covered.", StringComparison.Ordinal),
                    "Unverified title candidates must not be presented as complete zero-linked-PR evidence.");
            }
            var main = Element(detail, "main");
            var detailLines = main.Descendants("table").Where(IsLinkedTable).SelectMany(table => table.Element("tbody")!.Elements("tr")).ToArray();
            Require(detailLines.Length == 7, "The detailed report must show every source-qualified linked PR occurrence beneath its Feature Registry PR.");
            foreach (var line in detailLines)
            {
                var idField = line.Ancestors("div").Single(div => HasClass(div, "report-feature-pr-content"))
                    .Descendants("span").Single(span => span.Value == "PR ID:");
                var pr = records[int.Parse(((XText)idField.NextNode!).Value.Trim())];
                var href = line.Elements("td").Last().Element("a")!.Attribute("href")!.Value;
                var linked = pr.LinkedPullRequests!.Value.Single(item => item.Url == href);
                CheckRow(line, linked);
                if (view == "teams")
                {
                    var person = line.Ancestors("details").Single(element => HasClass(element, "report-person-details"));
                    Require(person.Element("summary")!.Value.Contains(pr.Id <= 2 ? Alice.Name : Bob.Name),
                        "Linked PR evidence must stay within the original Feature Registry author's/completer's person section.");
                }
            }
            Require(!main.Descendants("script").Any() && !summary.Contains("untrusted.example") && !detail.Contains("untrusted.example")
                && main.Descendants("h4").Count(heading => HasClass(heading, "report-record-heading")) == 4,
                "Linked titles must stay encoded and must not become extra counted Feature Registry PRs or use untrusted service URLs.");
            using var summaryStream = new StringWriter();
            using var detailStream = new StringWriter();
            HtmlSummaryReportWriter.WriteTo(document, "Feature_Detailed.html", summaryStream);
            HtmlDetailedReportWriter.WriteTo(document, detailStream);
            Require(summary == summaryStream.ToString() && detail == detailStream.ToString() && handler.Requests.Count == before,
                "Both streamed formats must preserve the same captured linked PRs without recollection.");

            var old = SnapshotForTest(data.Request, [data.Open[0] with { LinkedPullRequests = null }], [], []);
            foreach (var html in new[] { HtmlSummaryReportWriter.Write(Wrap(old), "Feature_Detailed.html"), HtmlDetailedReportWriter.Write(Wrap(old)) })
                Require(html.Contains("Linked PRs were not captured; run analysis again.") && !html.Contains("No PRs linked to these work items."),
                    "Legacy snapshots must distinguish uncaptured PR links from a verified empty list.");
            var link = records[1].LinkedPullRequests!.Value[0];
            foreach (var invalid in new[] { default(ImmutableArray<FeatureRegistryLinkedPullRequest>),
                ImmutableArray.Create(link, link), ImmutableArray.Create(link with { WorkItemIds = [999] }),
                ImmutableArray.Create(link with { WorkItemIds = [] }), ImmutableArray.Create(link with { ProjectId = Guid.Empty }) })
            {
                var invalidData = SnapshotForTest(data.Request, [data.Open[0] with { LinkedPullRequests = invalid }], [], []);
                await AdoReportAssert.FailsAsync(() => Task.FromResult(ReportDocumentBuilder.Build(Wrap(invalidData))), "linked PR evidence");
            }
        }
        await ShortReferences();
        await CompletionDurations();
        await MissingLinkedPullRequests();
        await FailuresAndCancellation();
        await UnavailableAndLargeTitles();
    }

    private static bool IsLinkedTable(XElement table) => table.Element("thead")!.Descendants("th").Select(cell => cell.Value)
        .SequenceEqual(["Title", "Source Work Item", "Status", "Duration", "Link"]);

    private static void CheckRow(XElement row, FeatureRegistryLinkedPullRequest linked)
    {
        var cells = row.Elements("td").ToArray();
        Require(cells.Length == 5 && cells[0].Value == linked.Title
            && cells[2].Value == linked.Status + (linked.IsDraft ? " (draft)" : "")
            && cells[3].Value == (linked.Status == "completed" ? "48.50 hours" : "N/A (not completed)")
            && cells[4].Element("a")!.Attribute("href")!.Value == linked.Url
            && cells[4].Value == $"{linked.Project}/{linked.Repository} #{linked.Id}"
            && cells[1].Value == string.Join(", ", linked.WorkItemIds.Select(id => $"#{id} - Open time: {id}.50 hours (to recorded close)"))
            && linked.WorkItemTimings is { } timings && timings.Keys.Order().SequenceEqual(linked.WorkItemIds.Order())
            && cells[1].Descendants("a").Select(a => a.Attribute("href")!.Value)
                .SequenceEqual(linked.WorkItemIds.Select(id => $"https://dev.azure.com/msdata/_workitems/edit/{id}")),
            "Each linked PR table row must retain Title, Source Work Item, Status, Duration and source-qualified Link in that order.");
    }

    private static async Task CompletionDurations()
    {
        using var handler = Http();
        using var client = new HttpClient(handler);
        var data = await Collector(client).CollectAsync(Request("teams"), default);
        var origin = data.Open.Single(pr => pr.Id == 1);
        var completed = origin.LinkedPullRequests!.Value.Single(pr => pr.Id == 12);
        var active = origin.LinkedPullRequests.Value.Single(pr => pr.Id == 11 && pr.ProjectId == Guid.Parse(LinkedProjectId));
        var abandoned = data.Completed.Single(pr => pr.Id == 3).LinkedPullRequests!.Value.Single();
        Require(completed.CreatedAt == Start.AddYears(-1).AddDays(-2).AddMinutes(-30)
            && completed.CompletedAt == Start.AddYears(-1)
            && active.CreatedAt == completed.CreatedAt && active.CompletedAt is null && abandoned.CompletedAt is null,
            "Capture linked PR timestamps from their own metadata, not their Feature Registry PR or selected date window; noncompleted PRs must not inherit stale closed dates.");
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new("fr-FR");
            Require(FeatureRegistryLinkedPullRequestFormatting.CompletionDuration(completed) == "48.50 hours",
                "Linked PR completion duration must use invariant total hours across days.");
            var offsets = completed with { CreatedAt = completed.CreatedAt!.Value.ToOffset(TimeSpan.FromHours(5.5)),
                CompletedAt = completed.CompletedAt!.Value.ToOffset(TimeSpan.FromHours(-7)) };
            Require(FeatureRegistryLinkedPullRequestFormatting.CompletionDuration(offsets) == "48.50 hours"
                && FeatureRegistryLinkedPullRequestFormatting.CompletionDuration(completed with { CompletedAt = completed.CreatedAt }) == "0.00 hours",
                "Compare absolute instants and retain valid zero-duration completions.");
            foreach (var pr in new[] { active, abandoned, active with { CompletedAt = completed.CompletedAt } })
                Require(FeatureRegistryLinkedPullRequestFormatting.CompletionDuration(pr) == "N/A (not completed)",
                    "Active/draft and abandoned PRs must not acquire a completion duration from creation age or a stale closed date.");
            foreach (var pr in new[] { completed with { CreatedAt = null }, completed with { CompletedAt = null },
                completed with { CompletedAt = completed.CreatedAt!.Value.AddSeconds(-1) } })
                Require(FeatureRegistryLinkedPullRequestFormatting.CompletionDuration(pr).StartsWith("Unavailable - ", StringComparison.Ordinal),
                    "Missing or out-of-order linked PR timestamps must be explicit, not clamped to zero.");
        }
        finally { CultureInfo.CurrentCulture = culture; }
        var before = handler.Requests.Count;
        var legacy = SnapshotForTest(data.Request,
            [origin with { LinkedPullRequests = [completed with { CreatedAt = null, CompletedAt = null }] }], [], []);
        foreach (var html in new[] { HtmlSummaryReportWriter.Write(Wrap(legacy), "Feature_Detailed.html"), HtmlDetailedReportWriter.Write(Wrap(legacy)) })
            Require(Element(html, html.Contains("<main>") ? "main" : "body").Descendants("table").Where(IsLinkedTable)
                .Single().Element("tbody")!.Element("tr")!.Elements("td").ElementAt(3).Value == "Unavailable - timestamps were not captured; run analysis again."
                && !html.Contains("Open duration"), "Older snapshots must disclose uncaptured linked PR timing in both downloads.");
        var document = ReportDocumentBuilder.Build(Wrap(data));
        var markdown = MarkdownReportWriter.Write(document);
        Require(markdown.Contains("| Title | Source Work Item | Status | Duration | Link |")
            && markdown.Contains(" | 48.50 hours | ") && !markdown.Contains("Open duration")
            && handler.Requests.Count == before, "Exports must reuse captured linked PR completion timestamps without any source calls.");
    }

    private static async Task ShortReferences()
    {
        foreach (var mode in new[] { "short", "mixed", "conflict", "missing project", "repository mismatch", "404", "mixed404" })
        {
            var missing = mode is "404" or "mixed404";
            var recordedProject = mode is "mixed" or "mixed404" or "conflict";
            using var handler = Http(message =>
            {
                var uri = message.RequestUri!;
                if (uri.AbsolutePath == "/msdata/_apis/wit/workitems")
                {
                    var ids = AdoReportTestHttp.Query(message, "ids").Split(',').Select(int.Parse);
                    var items = ids.Where(id => id >= 100).Select(id =>
                    {
                        var item = WorkItem(id);
                        if (id == 101)
                        {
                            List<object> relations = [WorkItemRelation(1101), ShortPrRelation(), ShortPrRelation(encoded: false)];
                            if (recordedProject) relations.Add(PrRelation(11));
                            if (mode == "conflict") relations.Add(new { rel = "ArtifactLink",
                                url = $"vstfs:///Git/PullRequestId/{OtherLinkedProjectId}%2F{LinkedRepositoryId}%2F11" });
                            item["relations"] = relations;
                        }
                        if (id == 1101) item["relations"] = new[] { WorkItemRelation(1201), ShortPrRelation(), PrRelation(12) };
                        if (id == 1201) item["relations"] = new[] { ShortPrRelation(other: true) };
                        return item;
                    }).ToArray();
                    return AdoReportTestHttp.Json(new { count = items.Length, value = items });
                }
                if (!uri.AbsolutePath.EndsWith($"/repositories/{LinkedRepositoryId}/pullrequests/11", StringComparison.Ordinal)) return null;
                if (missing) return AdoReportTestHttp.Json(new { }, HttpStatusCode.NotFound);
                if (mode == "repository mismatch") return AdoReportTestHttp.Json(LinkedPr(LinkedProjectId, OtherLinkedRepositoryId, 11));
                if (mode == "missing project") return AdoReportTestHttp.Json(LinkedPr(Guid.Empty.ToString(), LinkedRepositoryId, 11));
                return null;
            });
            using var client = new HttpClient(handler);
            var failure = mode switch
            {
                "conflict" => "conflicting project IDs",
                "missing project" or "repository mismatch" => "does not match",
                _ => null
            };
            if (failure is not null)
            {
                await AdoReportAssert.FailsAsync(() => Collector(client).CollectAsync(Request("teams"), default), "linked PR", failure);
                continue;
            }
            var data = await Collector(client).CollectAsync(Request("teams"), default);
            var metadataReads = handler.Requests.Where(url => url.Contains("includeWorkItemRefs=false")).ToArray();
            Require(metadataReads.Length == 4 && metadataReads.Count(url => url.Contains($"/{LinkedRepositoryId}/pullrequests/11?")) == 1
                && metadataReads.Any(url => url.StartsWith($"GET https://dev.azure.com/msdata{(recordedProject ? "/" + LinkedProjectId : "")}/_apis/git/repositories/{LinkedRepositoryId}/pullrequests/11?", StringComparison.Ordinal)),
                "Resolve short references without a guessed project; mixed formats must use their recorded project and fetch each linked PR only once.");
            foreach (var pr in data.Open.Concat(data.Completed).Where(pr => pr.Id is 1 or 4))
            {
                var links = pr.LinkedPullRequests!.Value;
                var worker = links.Single(link => link.RepositoryId == Guid.Parse(OtherLinkedRepositoryId) && link.Id == 11);
                Require(links.Length == (missing ? 2 : 3) && worker.ProjectId == Guid.Parse(OtherLinkedProjectId)
                    && worker.WorkItemIds.SequenceEqual([1201]),
                    "Short and full references must combine their exact work item associations without conflating same-numbered PRs in different repositories.");
                if (missing)
                {
                    var unavailable = pr.UnavailableLinkedPullRequests.Single();
                    Require(unavailable.RepositoryId == Guid.Parse(LinkedRepositoryId) && unavailable.Id == 11
                        && unavailable.ProjectId == (recordedProject ? Guid.Parse(LinkedProjectId) : (Guid?)null)
                        && unavailable.StatusCode == 404 && unavailable.WorkItemIds.SequenceEqual([101, 1101]),
                        "HTTP 404 must retain one unavailable reference with exact recorded IDs and combined work items, without guessing an omitted project.");
                }
                else
                {
                    var engine = links.Single(link => link.RepositoryId == Guid.Parse(LinkedRepositoryId) && link.Id == 11);
                    Require(engine.ProjectId == Guid.Parse(LinkedProjectId) && engine.WorkItemIds.SequenceEqual([101, 1101])
                        && pr.UnavailableLinkedPullRequests.IsEmpty, "Resolved references must retain their canonical project and work items.");
                }
            }
            var before = handler.Requests.Count;
            var document = ReportDocumentBuilder.Build(Wrap(data));
            foreach (var html in new[] { HtmlSummaryReportWriter.Write(document, "Feature_Detailed.html"), HtmlDetailedReportWriter.Write(document) })
                Require(html.Contains($"https://dev.azure.com/msdata/{LinkedProjectId}/_git/{LinkedRepositoryId}/pullrequest/11") == !missing
                    && html.Contains($"https://dev.azure.com/msdata/{OtherLinkedProjectId}/_git/{OtherLinkedRepositoryId}/pullrequest/11"),
                    "Both reports must link only resolved PRs; unavailable references must not become broken links.");
            Require(handler.Requests.Count == before, "Short references must be fully resolved during analysis, never during export.");
        }
        foreach (var suffix in new[] { $"{Guid.Empty}%2F11", "invalid%2F11", $"{LinkedRepositoryId}%2F0", $"{LinkedRepositoryId}%2F2147483648" })
        {
            using var handler = Http(message =>
            {
                if (message.RequestUri!.AbsolutePath != "/msdata/_apis/wit/workitems") return null;
                var items = AdoReportTestHttp.Query(message, "ids").Split(',').Select(int.Parse).Where(id => id >= 100).Select(WorkItem).ToArray();
                items[0]["relations"] = new[] { new { rel = "ArtifactLink", url = "vstfs:///Git/PullRequestId/" + suffix } };
                return AdoReportTestHttp.Json(new { count = items.Length, value = items });
            });
            using var client = new HttpClient(handler);
            await AdoReportAssert.FailsAsync(() => Collector(client).CollectAsync(Request(), default), "linked PRs", "invalid");
        }

        static object ShortPrRelation(bool other = false, bool encoded = true) => new
        {
            rel = "ArtifactLink",
            url = $"vstfs:///Git/PullRequestId/{(other ? OtherLinkedRepositoryId : LinkedRepositoryId)}{(encoded ? "%2F" : "/")}11",
            attributes = new { name = "Pull Request" }
        };
    }

    private static async Task MissingLinkedPullRequests()
    {
        foreach (var view in new[] { "details", "trends", "teams" })
        {
            var missing = true;
            using var handler = Http(message => missing && message.RequestUri!.Query.Contains("includeWorkItemRefs=false")
                ? AdoReportTestHttp.Json(new { }, HttpStatusCode.NotFound) : null);
            using var client = new HttpClient(handler);
            var data = await Collector(client).CollectAsync(Request(view), default);
            var records = data.Open.Concat(data.Completed).ToArray();
            Require(data.Open.Length == 2 && data.Completed.Length == 2
                && records.All(pr => pr.LinkedPullRequests is { IsEmpty: true })
                && records.Sum(pr => pr.UnavailableLinkedPullRequests.Length) == 7,
                "Missing auxiliary PR metadata must not change Feature Registry counts or lose any recorded reference.");
            var before = handler.Requests.Count;
            var document = ReportDocumentBuilder.Build(Wrap(data));
            foreach (var html in new[] { HtmlSummaryReportWriter.Write(document, "Feature_Detailed.html"), HtmlDetailedReportWriter.Write(document) })
            {
                Require(html.Contains("Some linked PR metadata is unavailable") && !html.Contains("No PRs linked to these work items.")
                    && !html.Contains($"/_git/{LinkedRepositoryId}/pullrequest/") && !html.Contains($"/_git/{OtherLinkedRepositoryId}/pullrequest/"),
                    "Both reports must disclose unavailable metadata without zero-activity claims or broken PR links.");
                var container = Element(html, html.Contains("<main>") ? "main" : "body");
                Require(container.Descendants("p").Any(p => p.Value.StartsWith("Some linked PR metadata is unavailable")
                    && !p.Ancestors("details").Any()), "The availability warning must remain visible outside collapsed report sections.");
                foreach (var unavailable in records.SelectMany(pr => pr.UnavailableLinkedPullRequests))
                {
                    Require(html.Contains(unavailable.RepositoryId.ToString("D")) && html.Contains(unavailable.ProjectId!.Value.ToString("D")),
                        "Unavailable references must preserve recorded source IDs in both files.");
                }
            }
            var detail = Element(HtmlDetailedReportWriter.Write(document), "main");
            var unavailableLines = detail.Descendants("table").Where(IsLinkedTable).SelectMany(table => table.Element("tbody")!.Elements("tr")).ToArray();
            Require(unavailableLines.Length == 7 && unavailableLines.All(line => line.Descendants("a").Any()
                && line.Descendants("a").All(anchor => anchor.Attribute("href")!.Value.StartsWith("https://dev.azure.com/msdata/_workitems/edit/"))
                && line.Elements("td").Select(cell => cell.Value).Take(4).Where((_, index) => index != 1)
                    .SequenceEqual(["Unavailable", "Unavailable (HTTP 404: missing or inaccessible)", "Unavailable"])
                && !line.Elements("td").Last().Descendants("a").Any()),
                "Unavailable detail entries must retain their linking work items, not invent PR titles, statuses or hyperlinks.");
            Require(handler.Requests.Count == before, "Exports must reuse captured availability without retrying source calls.");
            var original = data.Open.Single(pr => pr.Id == 1);
            var reference = original.UnavailableLinkedPullRequests[0];
            foreach (var invalid in new[] { default(ImmutableArray<FeatureRegistryUnavailableLinkedPullRequest>),
                ImmutableArray.Create(reference, reference), ImmutableArray.Create(reference with { WorkItemIds = [999] }),
                ImmutableArray.Create(reference with { ProjectId = Guid.Empty }), ImmutableArray.Create(reference with { StatusCode = 503 }) })
            {
                var bad = SnapshotForTest(data.Request, [original with { UnavailableLinkedPullRequests = invalid }], [], []);
                await AdoReportAssert.FailsAsync(() => Task.FromResult(ReportDocumentBuilder.Build(Wrap(bad))), "linked PR evidence");
            }
            missing = false;
            var recovered = await Collector(client).CollectAsync(Request(view), default);
            Require(recovered.Open.Single(pr => pr.Id == 1).LinkedPullRequests!.Value.Length == 3
                && recovered.Open.Concat(recovered.Completed).All(pr => pr.UnavailableLinkedPullRequests.IsEmpty)
                && handler.Requests.Count(url => url.Contains("includeWorkItemRefs=false")) == 8,
                "Run Analysis must retry every missing reference; a restored PR must replace its unavailable record.");
        }
        foreach (var suffix in new[] { "/FeatureRegistry", "/pullrequests", "/workitems", "/iterations" })
        {
            using var handler = Http(message => message.RequestUri!.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal)
                ? AdoReportTestHttp.Json(new { }, HttpStatusCode.NotFound) : null);
            using var client = new HttpClient(handler);
            await AdoReportAssert.FailsAsync(() => Collector(client).CollectAsync(Request("teams"), default), "HTTP 404");
        }
        using var cancellation = new CancellationTokenSource();
        using var cancelledHandler = Http(message =>
        {
            if (!message.RequestUri!.Query.Contains("includeWorkItemRefs=false")) return null;
            cancellation.Cancel();
            return AdoReportTestHttp.Json(new { }, HttpStatusCode.NotFound);
        });
        using var cancelledClient = new HttpClient(cancelledHandler);
        try
        {
            await Collector(cancelledClient).CollectAsync(Request(), cancellation.Token);
            throw new InvalidOperationException("An auxiliary 404 swallowed cancellation.");
        }
        catch (OperationCanceledException) { }
    }

    private static async Task FailuresAndCancellation()
    {
        foreach (var failure in new[] { "reference", "unsupported provider", "401", "403", "500", "transport", "match", "title", "creationDate", "closedDate", "partial", "response limit" })
        {
            using var handler = Http(message =>
            {
                var uri = message.RequestUri!;
                if (failure is "reference" or "unsupported provider")
                {
                    if (uri.AbsolutePath != "/msdata/_apis/wit/workitems") return null;
                    var ids = AdoReportTestHttp.Query(message, "ids").Split(',').Select(int.Parse).ToArray();
                    var items = ids.Select(WorkItem).ToArray();
                    items[0]["relations"] = new[] { new { rel = "ArtifactLink",
                        url = failure == "reference" ? "vstfs:///Git/PullRequestId/invalid" : "vstfs:///GitHub/PullRequest/unknown",
                        attributes = new { name = "Pull Request" } } };
                    return AdoReportTestHttp.Json(new { count = items.Length, value = items });
                }
                if (!uri.AbsolutePath.StartsWith($"/msdata/{LinkedProjectId}/", StringComparison.Ordinal)) return null;
                if (failure == "403") return AdoReportTestHttp.Json(new { }, HttpStatusCode.Forbidden);
                if (failure == "401") return AdoReportTestHttp.Json(new { }, HttpStatusCode.Unauthorized);
                if (failure == "500") return AdoReportTestHttp.Json(new { }, HttpStatusCode.InternalServerError);
                if (failure == "transport") throw new HttpRequestException("Transport failure.");
                var parts = uri.AbsolutePath.Split('/');
                var pr = LinkedPr(parts[2], parts[^3], int.Parse(parts[^1]));
                if (failure == "match") pr["pullRequestId"] = 999;
                if (failure == "title") pr.Remove("title");
                if (failure == "creationDate") pr["creationDate"] = "invalid date";
                if (failure == "closedDate") pr.Remove("closedDate");
                if (failure == "partial") pr["isPartial"] = true;
                if (failure == "response limit") pr["title"] = new string('x', 20_000);
                return AdoReportTestHttp.Json(pr);
            });
            using var client = new HttpClient(handler);
            var collector = Collector(client, failure == "response limit" ? new() { MaxResponseBytes = 8192 } : null);
            await AdoReportAssert.FailsAsync(() => collector.CollectAsync(Request(), default), "linked PR", failure == "transport" ? "could not be completed" : failure);
        }
        using var cancellation = new CancellationTokenSource();
        using var cancelledHandler = Http(message =>
        {
            if (message.RequestUri!.AbsolutePath.StartsWith($"/msdata/{LinkedProjectId}/", StringComparison.Ordinal)) cancellation.Cancel();
            return null;
        });
        using var cancelledClient = new HttpClient(cancelledHandler);
        try
        {
            await Collector(cancelledClient).CollectAsync(Request(), cancellation.Token);
            throw new InvalidOperationException("Linked PR metadata collection ignored cancellation.");
        }
        catch (OperationCanceledException) { }
    }

    private static async Task UnavailableAndLargeTitles()
    {
        using var handler = Http();
        using var client = new HttpClient(handler);
        var unavailable = await Collector(client).CollectAsync(Request("teams") with
        { Roster = [Alice with { Id = "one" }, Alice with { Id = "two" }], RosterParentIndices = [null, 0] }, default);
        Require(unavailable.Open.IsEmpty && unavailable.Completed.IsEmpty && unavailable.Unattributed.Single(pr => pr.Id == 1)
            .LinkedPullRequests!.Value.Length == 3, "Membership-unavailable PRs must retain linked PR evidence without receiving contribution credit.");
        foreach (var html in new[] { HtmlSummaryReportWriter.Write(Wrap(unavailable), "Feature_Detailed.html"), HtmlDetailedReportWriter.Write(Wrap(unavailable)) })
            Require(html.Contains("HDInsight/Worker") && html.Contains("excluded from roster counts"), "Unattributed linked evidence must remain available in both files.");
        var baseline = await Collector(client).CollectAsync(Request("teams"), default);
        var original = baseline.Open[0];
        var multiline = "Full linked title | [link](https://untrusted.example)\n```text\n<h3>untrusted</h3>\n" + new string('x', 8192);
        var link = original.LinkedPullRequests!.Value[0] with { Title = multiline };
        var data = SnapshotForTest(baseline.Request, [original with { LinkedPullRequests = [link] }], [], []);
        var main = Element(HtmlDetailedReportWriter.Write(Wrap(data)), "main");
        var line = main.Descendants("table").Single(IsLinkedTable).Element("tbody")!.Element("tr")!.Element("td")!;
        Require(line.Value == multiline && !line.Descendants("h3").Any() && !line.Descendants("code").Any() && !line.Descendants("a").Any(),
            "Full multiline linked PR titles must remain streamed encoded text, not Markdown, headings or code blocks.");
        link = link with { Title = new string('&', 900_000) };
        var repeated = SnapshotForTest(baseline.Request, Enumerable.Range(100, 15)
            .Select(id => original with { Id = id, LinkedPullRequests = [link] }).ToImmutableArray(), [], []);
        var document = ReportDocumentBuilder.Build(Wrap(repeated));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var bytes = HtmlDetailedReportWriter.WriteTo(document, TextWriter.Null);
        Require(bytes > 15L * link.Title.Length * "&amp;".Length
            && GC.GetAllocatedBytesForCurrentThread() - before < ReportRenderingLimits.MaximumInputCharacters,
            "Repeated linked titles must stream outside the structural Markdown buffer without truncation or duplicate text allocation.");
    }

    private static bool HasClass(XElement element, string value) => ((string?)element.Attribute("class"))?.Split(' ').Contains(value) == true;
    private static ReportSnapshot Wrap(FeatureRegistrySnapshot data) => new() { Request = data.Request, AsOf = data.FinishedAt, FeatureRegistry = data };
    private static XElement Element(string html, string tag) => XElement.Parse(
        html[html.IndexOf("<" + tag + ">", StringComparison.Ordinal)..(html.IndexOf("</" + tag + ">", StringComparison.Ordinal) + tag.Length + 3)]);
}
