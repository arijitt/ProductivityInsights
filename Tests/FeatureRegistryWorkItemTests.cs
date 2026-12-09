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

public static class FeatureRegistryWorkItemTests
{
    public static async Task RunAsync()
    {
        foreach (var view in new[] { "details", "trends", "teams" })
        {
            using var handler = Http();
            using var client = new HttpClient(handler);
            var data = await Collector(client).CollectAsync(Request(view), default);
            var records = data.Open.Concat(data.Completed).ToDictionary(pr => pr.Id);
            Require(records[1].WorkItemIds!.Value.SequenceEqual([101, 1101, 1201]) && records[2].WorkItemIds!.Value.IsEmpty
                && records[3].WorkItemIds!.Value.SequenceEqual([301, 302, 1302]) && records[4].WorkItemIds!.Value.SequenceEqual([101, 401, 1101, 1201])
                && records.Values.All(pr => pr.WorkItemDescendantsCaptured),
                "Capture linked items and all nested children, preserving empty associations and deduplicating overlapping roots and descendants.");
            var queries = handler.Requests.Where(url => url.Contains("/pullrequests/") && url.Contains("/workitems?")).ToArray();
            Require(queries.Length == 4 && records.Keys.All(id => queries.Count(url => url.Contains($"/pullrequests/{id}/workitems?")) == 1),
                "Read links once for each included PR, not abandoned or out-of-period PRs.");
            var fetchedIds = handler.Requests.Where(url => url.Contains("/_apis/wit/workitems?"))
                .SelectMany(url => QueryIds(url)).ToArray();
            Require(fetchedIds.Length == 8 && fetchedIds.Order().SequenceEqual([2, 101, 301, 302, 401, 1101, 1201, 1302]),
                "Fetch each hierarchy item and title candidate once per run, never parent, related or external links.");
            var snapshot = Wrap(data);
            var document = ReportDocumentBuilder.Build(snapshot);
            var before = handler.Requests.Count;
            var summary = HtmlSummaryReportWriter.Write(document, "Feature_Detailed.html");
            var detail = HtmlDetailedReportWriter.Write(document);
            var body = Element(summary, "body");
            var rows = body.Descendants("tr").Where(row => row.Element("td")?.Element("a") is not null).ToArray();
            Require(rows.Length == 4, "Each recorded PR needs one summary evidence row.");
            foreach (var row in rows)
            {
                var pr = records[int.Parse(row.Element("td")!.Value)];
                var evidence = row.ElementsAfterSelf("tr").First();
                var table = evidence.Descendants("table").SingleOrDefault(IsWorkItemTable);
                CheckLinks(table ?? evidence, pr);
                CheckTable(table, pr);
            }
            var fields = Element(detail, "main").Descendants("span").Where(span => span.Value == "Work Items:").ToArray();
            Require(fields.Length == 4 && body.Descendants("strong").Any(cell => cell.Value == "Work Items:"),
                "Detailed PR fields and summary evidence headers must use the Work Items label.");
            Require(new[] { summary, detail }.All(html => !html.Contains("Main work item")
                && !html.Contains("Multiple linked work items; no main item is specified.")),
                "Neither report may retain the main-item label or removed multiple-associations note.");
            foreach (var field in fields)
            {
                var idField = field.Parent!.Parent!.Descendants("span").Single(span => span.Value == "PR ID:");
                var id = int.Parse(((XText)idField.NextNode!).Value.Trim());
                var table = field.Ancestors("div").Single(div => ((string?)div.Attribute("class"))?.Split(' ').Contains("report-feature-pr-content") == true)
                    .Descendants("table").SingleOrDefault(IsWorkItemTable);
                CheckLinks(table ?? field.Parent, records[id]);
                CheckTable(table, records[id]);
            }
            using var summaryStream = new StringWriter();
            using var detailStream = new StringWriter();
            HtmlSummaryReportWriter.WriteTo(document, "Feature_Detailed.html", summaryStream);
            HtmlDetailedReportWriter.WriteTo(document, detailStream);
            Require(summaryStream.ToString() == summary && detailStream.ToString() == detail && handler.Requests.Count == before,
                "Both streamed HTML formats must preserve captured links without recollecting them.");
            Require(!summary.Contains("untrusted.example") && !detail.Contains("untrusted.example"),
                "Work item links must use validated IDs and the fixed organization, never untrusted response URLs.");

            var oldData = SnapshotForTest(data.Request,
                [data.Open[0] with { WorkItemIds = null, WorkItemDetails = null, LinkedPullRequests = null }], [], []);
            foreach (var html in new[] { HtmlSummaryReportWriter.Write(Wrap(oldData), "Feature_Detailed.html"), HtmlDetailedReportWriter.Write(Wrap(oldData)) })
                Require(html.Contains("Work item links were not captured; run analysis again.") && !html.Contains("/_workitems/edit/"),
                    "Older snapshots must disclose uncaptured links rather than claim no association or requery.");
            var directOnly = SnapshotForTest(data.Request,
                [data.Open[0] with { WorkItemIds = [101], WorkItemDetails = null, WorkItemDescendantsCaptured = false, LinkedPullRequests = null }], [], []);
            foreach (var html in new[] { HtmlSummaryReportWriter.Write(Wrap(directOnly), "Feature_Detailed.html"), HtmlDetailedReportWriter.Write(Wrap(directOnly)) })
                Require(html.Contains("Child work items were not captured; run analysis again.") && html.Contains("/_workitems/edit/101"),
                    "Older direct-only snapshots must keep their links while disclosing uncaptured children.");
            var unknown = SnapshotForTest(data.Request, [], [], [data.Open[0]]);
            Require(HtmlSummaryReportWriter.Write(Wrap(unknown), "Feature_Detailed.html").Contains("/_workitems/edit/101")
                && HtmlDetailedReportWriter.Write(Wrap(unknown)).Contains("/_workitems/edit/101"),
                "Membership-unavailable PRs must retain their work item evidence.");
            foreach (var ids in new[] { default(ImmutableArray<int>), ImmutableArray.Create(0), ImmutableArray.Create(101, 101) })
            {
                var invalid = SnapshotForTest(data.Request,
                    [data.Open[0] with { WorkItemIds = ids }], [], []);
                await AdoReportAssert.FailsAsync(() => Task.FromResult(ReportDocumentBuilder.Build(Wrap(invalid))), "work item links");
            }
        }

        using (var handler = Http())
        using (var client = new HttpClient(handler))
        {
            var data = await Collector(client).CollectAsync(Request("teams") with { Roster = [Alice], RosterParentIndices = [null] }, default);
            Require(data.Completed.IsEmpty && handler.Requests.Count(url => url.Contains("/pullrequests/") && url.Contains("/workitems?")) == 2,
                "Known outside-roster PRs must not trigger work item reads.");
        }
        foreach (var failure in new[] { "forbidden", "count", "partial", "missing", "invalid" })
        {
            using var handler = Http(message =>
            {
                if (!message.RequestUri!.AbsolutePath.EndsWith("/workitems")) return null;
                return failure switch
                {
                    "forbidden" => AdoReportTestHttp.Json(new { }, HttpStatusCode.Forbidden),
                    "count" => AdoReportTestHttp.Json(new { count = 1, value = System.Array.Empty<object>() }),
                    "partial" => AdoReportTestHttp.Json(new { count = 0, value = System.Array.Empty<object>(), isPartial = true }),
                    "missing" => AdoReportTestHttp.Json(new { count = 0 }),
                    _ => AdoReportTestHttp.Json(new { count = 1, value = new[] { new { id = "javascript:bad" } } })
                };
            });
            using var client = new HttpClient(handler);
            var expected = failure switch { "forbidden" => "403", "invalid" => "positive integer", "missing" => "value", _ => failure };
            await AdoReportAssert.FailsAsync(() => Collector(client).CollectAsync(Request(), default), expected);
        }
        using var cancellation = new CancellationTokenSource();
        using var cancelledHandler = Http(message =>
        {
            if (message.RequestUri!.AbsolutePath.EndsWith("/workitems")) cancellation.Cancel();
            return null;
        });
        using var cancelledClient = new HttpClient(cancelledHandler);
        try
        {
            await Collector(cancelledClient).CollectAsync(Request(), cancellation.Token);
            throw new InvalidOperationException("Work item collection ignored cancellation.");
        }
        catch (OperationCanceledException) { }
        await RecordedWorkItemIdentities();
        await DescendantFailures();
        await BatchingAndSharedRoots();
        await UnavailableMembershipChildren();
        await WorkItemDurations();
        await WorkItemTableEdgeCases();
    }

    private static async Task RecordedWorkItemIdentities()
    {
        foreach (var shape in new[] { "field only", "null id", "both" })
        {
            using var handler = Http(message =>
            {
                if (message.RequestUri!.AbsolutePath != "/msdata/_apis/wit/workitems") return null;
                if (AdoReportTestHttp.Query(message, "fields").Length != 0
                    && AdoReportTestHttp.Query(message, "$expand").Length != 0)
                    return AdoReportTestHttp.Json(new { message = "Field selection cannot be combined with relation expansion." }, HttpStatusCode.BadRequest);
                var items = QueryIds(message.RequestUri.AbsoluteUri).Where(id => id >= 100).Reverse().Select(id =>
                {
                    var item = WorkItem(id);
                    ((Dictionary<string, object?>)item["fields"]!)["System.Id"] = id;
                    if (shape == "field only") item.Remove("id");
                    if (shape == "null id") item["id"] = null;
                    return item;
                }).ToArray();
                return AdoReportTestHttp.Json(new { count = items.Length, value = items });
            });
            using var client = new HttpClient(handler);
            var data = await Collector(client).CollectAsync(Request(), default);
            var pr = data.Open.Single(pr => pr.Id == 1);
            Require(pr.WorkItemIds!.Value.SequenceEqual([101, 1101, 1201])
                && pr.WorkItemDetails![1101].Title!.StartsWith("Work item 1101 ", StringComparison.Ordinal)
                && pr.LinkedPullRequests!.Value.Single(link => link.Id == 11 && link.RepositoryId == Guid.Parse(LinkedRepositoryId))
                    .WorkItemIds.SequenceEqual([101, 1101]),
                "Use recorded work item identity, not response order, for descendants, details and linked PR associations.");
            var reads = handler.Requests.Where(url => url.Contains("/_apis/wit/workitems?")).ToArray();
            Require(reads.SelectMany(QueryIds).Order().SequenceEqual([2, 101, 301, 302, 401, 1101, 1201, 1302]),
                "Alternate work item identities must not require extra collection requests.");
        }
        foreach (var failure in new[] { "missing", "conflicting", "invalid id", "invalid field", "unexpected", "duplicate", "null row" })
        {
            using var handler = Http(message =>
            {
                if (message.RequestUri!.AbsolutePath != "/msdata/_apis/wit/workitems") return null;
                var items = QueryIds(message.RequestUri.AbsoluteUri).Where(id => id >= 100).Select(WorkItem).ToArray();
                var item = items.Single(value => (int)value["id"]! == 101);
                var fields = (Dictionary<string, object?>)item["fields"]!;
                if (failure != "invalid id") item.Remove("id");
                switch (failure)
                {
                    case "conflicting": item["id"] = 101; fields["System.Id"] = 301; break;
                    case "invalid id": item["id"] = "101"; fields["System.Id"] = 101; break;
                    case "invalid field": item["id"] = 101; fields["System.Id"] = "101"; break;
                    case "unexpected": fields["System.Id"] = 99999; break;
                    case "duplicate": fields["System.Id"] = 301; break;
                }
                return AdoReportTestHttp.Json(new { count = items.Length,
                    value = items.Select(value => failure == "null row" && ReferenceEquals(value, item) ? null : value).ToArray() });
            });
            using var client = new HttpClient(handler);
            var expected = failure switch
            {
                "invalid id" => "Field 'id'", "invalid field" => "Field 'System.Id'",
                "null row" => "missing requested item 101", _ => failure
            };
            await AdoReportAssert.FailsAsync(() => Collector(client).CollectAsync(Request(), default), "child work items", expected);
        }
    }

    private static async Task WorkItemTableEdgeCases()
    {
        using var handler = Http();
        using var client = new HttpClient(handler);
        var data = await Collector(client).CollectAsync(Request("teams"), default);
        var original = data.Open.Single(pr => pr.Id == 1);
        var before = handler.Requests.Count;
        var legacy = SnapshotForTest(data.Request, [original with { WorkItemDetails = null }], [], []);
        foreach (var html in new[] { HtmlSummaryReportWriter.Write(Wrap(legacy), "Feature_Detailed.html"), HtmlDetailedReportWriter.Write(Wrap(legacy)) })
        {
            var table = Element(html, html.Contains("<main>") ? "main" : "body").Descendants("table").Single(IsWorkItemTable);
            Require(table.Element("tbody")!.Elements("tr").All(row => row.Elements("td").Take(4)
                .All(cell => cell.Value.StartsWith("Unavailable", StringComparison.Ordinal))),
                "Older snapshots must retain linked IDs without inventing titles, dates or durations.");
            CheckLinks(table, original);
        }
        foreach (var invalid in new[] { ImmutableDictionary<int, FeatureRegistryWorkItem>.Empty,
            original.WorkItemDetails!.Remove(101).Add(999, original.WorkItemDetails[101]) })
            await AdoReportAssert.FailsAsync(() => Task.FromResult(ReportDocumentBuilder.Build(Wrap(
                SnapshotForTest(data.Request, [original with { WorkItemDetails = invalid }], [], [])))), "work item details");
        var title = "Full work item | [link](https://untrusted.example)\n```text\n<h3>untrusted</h3>\n" + new string('x', 8192);
        var item = original.WorkItemDetails![101] with { Title = title };
        var edited = original with { WorkItemDetails = original.WorkItemDetails.SetItem(101, item) };
        var snapshot = Wrap(SnapshotForTest(data.Request, [edited], [], []));
        foreach (var html in new[] { HtmlSummaryReportWriter.Write(snapshot, "Feature_Detailed.html"), HtmlDetailedReportWriter.Write(snapshot) })
        {
            var cell = Element(html, html.Contains("<main>") ? "main" : "body").Descendants("table").Single(IsWorkItemTable)
                .Element("tbody")!.Element("tr")!.Element("td")!;
            Require(cell.Value == title && !cell.Descendants("h3").Any() && !cell.Descendants("a").Any() && !cell.Descendants("code").Any(),
                "Work item titles must remain full encoded text, never interpreted as Markdown, links, code blocks or HTML.");
        }
        Require(MarkdownReportWriter.Write(snapshot).Contains("| Title | Opened on | Closed on | Duration | Link |"),
            "Legacy Markdown must use the same Work Items table layout.");
        var large = edited with { WorkItemDetails = edited.WorkItemDetails!.SetItem(101, item with { Title = new string('&', 900_000) }) };
        var repeated = SnapshotForTest(data.Request, Enumerable.Range(100, 15).Select(id => large with { Id = id }).ToImmutableArray(), [], []);
        var document = ReportDocumentBuilder.Build(Wrap(repeated));
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var bytes = HtmlDetailedReportWriter.WriteTo(document, TextWriter.Null);
        Require(bytes > 15L * 900_000 * "&amp;".Length
            && GC.GetAllocatedBytesForCurrentThread() - allocated < ReportRenderingLimits.MaximumInputCharacters
            && handler.Requests.Count == before,
            "Repeated full work item titles must stream outside structural Markdown, without truncation, duplicate allocation or export-time requests.");
    }

    private static async Task WorkItemDurations()
    {
        using var handler = Http(message =>
        {
            if (message.RequestUri!.Query.Contains("includeWorkItemRefs=false")
                && message.RequestUri.AbsolutePath.EndsWith("/pullrequests/11", StringComparison.Ordinal))
                return AdoReportTestHttp.Json(new { }, HttpStatusCode.NotFound);
            if (message.RequestUri.AbsolutePath != "/msdata/_apis/wit/workitems") return null;
            var items = QueryIds(message.RequestUri.AbsoluteUri).Where(id => id >= 100).Select(WorkItem).ToArray();
            foreach (var item in items)
            {
                var fields = (Dictionary<string, object?>)item["fields"]!;
                if ((int)item["id"]! == 101)
                {
                    fields["System.CreatedDate"] = Start.ToOffset(TimeSpan.FromHours(5.5));
                    fields["System.State"] = "Active";
                    fields.Remove("Microsoft.VSTS.Common.ClosedDate");
                }
                if ((int)item["id"]! == 1201) item.Remove("fields");
                if ((int)item["id"]! == 302)
                {
                    fields["System.State"] = "Done";
                    fields.Remove("Microsoft.VSTS.Common.ClosedDate");
                }
            }
            return AdoReportTestHttp.Json(new { count = items.Length, value = items });
        });
        using var client = new HttpClient(handler);
        var data = await Collector(client).CollectAsync(Request("teams"), default);
        var origin = data.Open.Single(pr => pr.Id == 1);
        var missing = origin.UnavailableLinkedPullRequests.Single(pr => pr.RepositoryId == Guid.Parse(LinkedRepositoryId));
        var timing = missing.WorkItemTimings![101];
        Require(timing.CreatedAt == Start && timing.ClosedAt is null && timing.State == "Active"
            && missing.WorkItemTimings.Keys.Order().SequenceEqual([101, 1101]),
            "Retain each work item's own dates and exact associations even when its linked PR metadata is unavailable.");
        const string openTime = "N/A (not completed)";
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new("fr-FR");
            Require(FeatureRegistryWorkItemFormatting.OpenDuration(timing, data.FinishedAt) == openTime
                && FeatureRegistryWorkItemFormatting.OpenDuration(timing, End) == openTime,
                "Uncompleted work items must show N/A rather than elapsed hours to the analysis time.");
            var closed = new FeatureRegistryWorkItemTiming(Start.ToOffset(TimeSpan.FromHours(5.5)),
                Start.AddHours(48.5).ToOffset(TimeSpan.FromHours(-7)), "Closed");
            Require(FeatureRegistryWorkItemFormatting.OpenDuration(closed, End) == "48.50 hours (to recorded close)"
                && FeatureRegistryWorkItemFormatting.OpenDuration(closed with { ClosedAt = Start }, End) == "0.00 hours (to recorded close)"
                && FeatureRegistryWorkItemFormatting.OpenDuration(closed with { State = "Active" }, End) == "48.50 hours (to recorded close)",
                "Closed durations must compare absolute instants, retain real zeroes and label recorded closure rather than invent reopened-state history.");
            foreach (var value in new FeatureRegistryWorkItemTiming?[] { null, timing with { CreatedAt = null },
                timing with { CreatedAt = default(DateTimeOffset) }, closed with { ClosedAt = Start.AddTicks(-1) },
                timing with { State = "Done" }, timing with { CreatedAt = End.AddDays(1) }, closed with { ClosedAt = End.AddDays(1) } })
                Require(FeatureRegistryWorkItemFormatting.OpenDuration(value, End).StartsWith("Unavailable - ", StringComparison.Ordinal),
                    "Missing or inconsistent work item dates must be explicit, not zero or fabricated still-open age.");
            Require(FeatureRegistryWorkItemFormatting.OpenDuration(timing, null).StartsWith("Unavailable - ", StringComparison.Ordinal),
                "An open work item must not substitute the current clock for a missing captured analysis time.");
        }
        finally { CultureInfo.CurrentCulture = culture; }
        var before = handler.Requests.Count;
        var document = ReportDocumentBuilder.Build(Wrap(data));
        foreach (var html in new[] { HtmlSummaryReportWriter.Write(document, "Feature_Detailed.html"), HtmlDetailedReportWriter.Write(document) })
        {
            Require(html.Contains("#101</a> - Open time: " + openTime)
                && html.Contains("#1101</a> - Open time: 1101.50 hours (to recorded close)")
                && html.Contains("#1201</a> - Open time: Unavailable - creation time was not captured; run analysis again.")
                && html.Contains("#302</a> - Open time: Unavailable - closed date was not recorded.")
                && !html.Contains("as of analysis"),
                "Both downloads must replace open durations with N/A while retaining closed and explicitly unavailable timings, including under unavailable linked PRs.");
        }
        Require(HtmlDetailedReportWriter.Write(document) == HtmlDetailedReportWriter.Write(document)
            && MarkdownReportWriter.Write(document).Contains(" - Open time: " + openTime.Replace("(", "\\(").Replace(")", "\\)"))
            && handler.Requests.Count == before,
            "Repeated and legacy Markdown exports must reuse work item dates and the snapshot clock without recollection.");
        var linked = origin.LinkedPullRequests!.Value.Single();
        var old = SnapshotForTest(data.Request, [origin with
        {
            LinkedPullRequests = [linked with { WorkItemTimings = null }],
            UnavailableLinkedPullRequests = []
        }], [], []);
        foreach (var html in new[] { HtmlSummaryReportWriter.Write(Wrap(old), "Feature_Detailed.html"), HtmlDetailedReportWriter.Write(Wrap(old)) })
            Require(html.Contains("#1101</a> - Open time: Unavailable - creation time was not captured; run analysis again."),
                "Legacy snapshots without work item timing must remain exportable with an explicit unavailable value.");
        foreach (var invalid in new[]
        {
            origin with { LinkedPullRequests = [linked with { WorkItemTimings = ImmutableDictionary<int, FeatureRegistryWorkItemTiming>.Empty }] },
            origin with { UnavailableLinkedPullRequests = [missing with { WorkItemTimings = ImmutableDictionary<int, FeatureRegistryWorkItemTiming>.Empty.Add(999, timing).Add(1101, timing) }] }
        })
            await AdoReportAssert.FailsAsync(() => Task.FromResult(ReportDocumentBuilder.Build(
                Wrap(SnapshotForTest(data.Request, [invalid], [], [])))), "work item timing");
        foreach (var field in new[] { "System.CreatedDate", "Microsoft.VSTS.Common.ClosedDate", "System.State", "System.Title", "fields" })
        {
            using var invalidHandler = Http(message =>
            {
                if (message.RequestUri!.AbsolutePath != "/msdata/_apis/wit/workitems") return null;
                var items = QueryIds(message.RequestUri.AbsoluteUri).Where(id => id >= 100).Select(WorkItem).ToArray();
                foreach (var item in items.Where(item => (int)item["id"]! == 101))
                    if (field == "fields") item["fields"] = "invalid";
                    else ((Dictionary<string, object?>)item["fields"]!)[field] = field is "System.State" or "System.Title" ? 42 : "not-a-date";
                return AdoReportTestHttp.Json(new { count = items.Length, value = items });
            });
            using var invalidClient = new HttpClient(invalidHandler);
            await AdoReportAssert.FailsAsync(() => Collector(invalidClient).CollectAsync(Request(), default), "work item 101, timing", field);
        }
    }

    private static async Task DescendantFailures()
    {
        foreach (var failure in new[] { "forbidden", "missing", "count", "duplicate", "unexpected", "partial", "relations", "URL", "cycle", "response limit" })
        {
            using var handler = Http(message =>
            {
                if (message.RequestUri!.AbsolutePath != "/msdata/_apis/wit/workitems") return null;
                var ids = QueryIds(message.RequestUri.AbsoluteUri);
                var values = ids.Select(WorkItem).ToArray();
                switch (failure)
                {
                    case "forbidden":
                        return ids.Contains(1201) ? AdoReportTestHttp.Json(new { }, HttpStatusCode.Forbidden) : null;
                    case "missing":
                        return AdoReportTestHttp.Json(new { count = values.Length - 1, value = values.Skip(1).ToArray() });
                    case "count":
                        return AdoReportTestHttp.Json(new { count = values.Length + 1, value = values });
                    case "duplicate":
                        values[1] = values[0];
                        break;
                    case "unexpected":
                        values[0] = WorkItem(99999);
                        break;
                    case "partial":
                        return AdoReportTestHttp.Json(new { count = values.Length, value = values, isPartial = true });
                    case "relations":
                        values[0]["relations"] = new { invalid = true };
                        break;
                    case "URL":
                        values[0]["relations"] = new[] { WorkItemRelation(101, url: "https://dev.azure.com/other/_apis/wit/workItems/101") };
                        break;
                    case "cycle":
                        foreach (var value in values.Where(value => (int)value["id"]! == 1101))
                            value["relations"] = new[] { WorkItemRelation(101) };
                        break;
                    case "response limit":
                        values[0]["unexpectedText"] = new string('x', 20_000);
                        break;
                }
                return AdoReportTestHttp.Json(new { count = values.Length, value = values });
            });
            using var client = new HttpClient(handler);
            var collector = Collector(client, failure == "response limit" ? new() { MaxResponseBytes = 8192 } : null);
            await AdoReportAssert.FailsAsync(() => collector.CollectAsync(Request(), default),
                "child work items", failure == "forbidden" ? "403" : failure);
        }
        using var cancellation = new CancellationTokenSource();
        using var cancelledHandler = Http(message =>
        {
            if (message.RequestUri!.AbsolutePath == "/msdata/_apis/wit/workitems"
                && QueryIds(message.RequestUri.AbsoluteUri).Contains(1101)) cancellation.Cancel();
            return null;
        });
        using var cancelledClient = new HttpClient(cancelledHandler);
        try
        {
            await Collector(cancelledClient).CollectAsync(Request(), cancellation.Token);
            throw new InvalidOperationException("Child work item collection ignored cancellation.");
        }
        catch (OperationCanceledException) { }
    }

    private static async Task BatchingAndSharedRoots()
    {
        using var handler = Http(message =>
        {
            if (message.RequestUri!.AbsolutePath == "/msdata/_apis/wit/workitems")
            {
                var ids = QueryIds(message.RequestUri.AbsoluteUri);
                Require(ids.Length <= 200, "Work item batches must respect the documented 200-ID limit.");
                var values = ids.Select(id => new
                {
                    id,
                    relations = id == 1 ? Enumerable.Range(1000, 401).Select(child => WorkItemRelation(child)).ToArray() : null
                }).ToArray();
                return AdoReportTestHttp.Json(new { count = values.Length, value = values });
            }
            if (message.RequestUri.AbsolutePath.EndsWith("/workitems"))
                return AdoReportTestHttp.Json(new { count = 1, value = new[] { new { id = "1" } } });
            return null;
        });
        using var client = new HttpClient(handler);
        var data = await Collector(client).CollectAsync(Request(), default);
        int[] expected = [1, .. Enumerable.Range(1000, 401)];
        Require(data.Open.Concat(data.Completed).All(pr => pr.WorkItemDescendantsCaptured
            && pr.WorkItemIds!.Value.SequenceEqual(expected)), "Every PR must retain every descendant of its shared linked item.");
        var batches = handler.Requests.Where(url => url.Contains("/_apis/wit/workitems?")).Select(QueryIds).ToArray();
        Require(batches.Length == 4 && batches.SelectMany(ids => ids).Order().SequenceEqual(expected),
            "Fetch all child batches, querying shared roots and children only once across all PRs.");

        using var emptyHandler = Http(message => message.RequestUri!.AbsolutePath.EndsWith("/workitems")
            ? AdoReportTestHttp.Json(new { count = 0, value = System.Array.Empty<object>() }) : null);
        using var emptyClient = new HttpClient(emptyHandler);
        var empty = await Collector(emptyClient).CollectAsync(Request(), default);
        Require(empty.Open.Concat(empty.Completed).All(pr => pr.WorkItemDescendantsCaptured && pr.WorkItemIds!.Value.IsEmpty)
            && emptyHandler.Requests.Where(url => url.Contains("/_apis/wit/")).All(url => url.Contains("errorPolicy=Omit")),
            "Empty associations may probe title numbers, but unavailable guesses must not create descendants or required hierarchy reads.");
    }

    private static async Task UnavailableMembershipChildren()
    {
        using var handler = Http();
        using var client = new HttpClient(handler);
        var request = Request("teams") with
        {
            Roster = [Alice with { Id = "one" }, Alice with { Id = "two" }], RosterParentIndices = [null, 0]
        };
        var data = await Collector(client).CollectAsync(request, default);
        Require(data.Open.IsEmpty && data.Completed.IsEmpty && data.Unattributed.Length == 2
            && data.Unattributed.Single(pr => pr.Id == 1).WorkItemIds!.Value.SequenceEqual([101, 1101, 1201]),
            "Membership-unavailable PRs must capture all children without receiving roster credit.");
        foreach (var html in new[] { HtmlSummaryReportWriter.Write(Wrap(data), "Feature_Detailed.html"), HtmlDetailedReportWriter.Write(Wrap(data)) })
            Require(html.Contains("/_workitems/edit/1201") && html.Contains("excluded from roster counts"),
                "Child evidence must remain available for membership-unavailable PRs in both reports.");
    }

    private static bool IsWorkItemTable(XElement table) => table.Element("thead")!.Descendants("th").Select(cell => cell.Value)
        .SequenceEqual(["Title", "Opened on", "Closed on", "Duration", "Link"]);

    private static void CheckTable(XElement? table, FeatureRegistryPullRequest pr)
    {
        var ids = pr.WorkItemIds!.Value;
        Require((table is null) == ids.IsEmpty, "Only recorded work item associations should produce a table.");
        if (table is null) return;
        var rows = table.Element("tbody")!.Elements("tr").ToArray();
        Require(rows.Length == ids.Length, "The work item table must retain every root and child, in captured ID order.");
        foreach (var (row, id) in rows.Zip(ids))
        {
            var item = pr.WorkItemDetails![id];
            Require(item.Title == $"Work item {id} <script>unsafe()</script> | [text]" && item.Timing.CreatedAt == Start.AddHours(-id),
                "Titles and timestamps must come from the work item's own captured fields.");
            Require(row.Elements("td").Select(cell => cell.Value).SequenceEqual(new[]
            {
                item.Title, Start.AddHours(-id).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture),
                "2026-07-01 00:30:00 UTC", $"{id}.50 hours (to recorded close)", $"#{id}"
            }) && !row.Descendants("script").Any(), "Both work item tables must keep the requested column order, encoded full titles and UTC timestamps.");
            Require(row.Elements("td").Last().Element("a")!.Attribute("href")!.Value == FeatureRegistryWorkItemFormatting.Url(id),
                "The Work Items Link column must link the exact recorded ID.");
        }
    }

    private static void CheckLinks(XElement element, FeatureRegistryPullRequest pr)
    {
        var ids = pr.WorkItemIds!.Value;
        Require(element.Descendants("a").Select(link => ((string?)link.Attribute("href") ?? "", link.Value))
            .SequenceEqual(ids.Select(id => ($"https://dev.azure.com/msdata/_workitems/edit/{id}", $"#{id}"))),
            $"PR {pr.Id} must show exactly its own work item links, using browser URLs instead of API URLs.");
        if (ids.IsEmpty) Require(element.Value.Contains(pr.TitleWorkItemLookup is { Candidates.IsEmpty: false }
            ? "No verified work items from the PR title." : "No linked work item."),
            "Empty associations must distinguish unverified title candidates from a verified empty selection.");
        Require(!element.Value.Contains("Multiple linked work items; no main item is specified."),
            "All work item links must appear without the removed main-item ambiguity note.");
    }

    private static int[] QueryIds(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url.StartsWith("GET ", StringComparison.Ordinal) ? url[4..] : url);
        return AdoReportTestHttp.Query(request, "ids").Split(',').Select(int.Parse).ToArray();
    }

    private static ReportSnapshot Wrap(FeatureRegistrySnapshot data) => new() { Request = data.Request, AsOf = data.FinishedAt, FeatureRegistry = data };

    private static XElement Element(string html, string tag) => XElement.Parse(
        html[html.IndexOf("<" + tag + ">", StringComparison.Ordinal)..(html.IndexOf("</" + tag + ">", StringComparison.Ordinal) + tag.Length + 3)]);
}
