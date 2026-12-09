using System.Collections.Immutable;
using System.Net;
using ProductivityInsights.Models.FeatureRegistry;
using ProductivityInsights.Models.Reports;
using ProductivityInsights.ReportTests.AdoReports;
using ProductivityInsights.Services.Reports;
using static ProductivityInsights.ReportTests.CompatibilityTests;
using static ProductivityInsights.ReportTests.FeatureRegistryTests;

namespace ProductivityInsights.ReportTests;

public static class FeatureRegistryTitleWorkItemTests
{
    public static async Task RunAsync()
    {
        foreach (var view in new[] { "details", "trends", "teams" })
        {
            using var handler = WithTitle("FeatureAB#00101, workitem302 and #101; candidate42; 0; 2147483648");
            using var client = new HttpClient(handler);
            var data = await Collector(client).CollectAsync(Request(view), default);
            var pr = data.Open.Single(pr => pr.Id == 2);
            Require(pr.TitleWorkItemLookup is { } lookup && lookup.Candidates.SequenceEqual([42, 101, 302])
                && lookup.Matched.SequenceEqual([101, 302])
                && pr.WorkItemIds!.Value.SequenceEqual([101, 302, 1101, 1201, 1302])
                && pr.LinkedPullRequests!.Value.Length == 4,
                "Title fallback must parse embedded positive IDs, deduplicate them, verify matches and collect every matched root's children and linked PRs.");
            Require(data.Open.Single(pr => pr.Id == 1).TitleWorkItemLookup is null
                && data.Open.Length == 2 && data.Completed.Length == 2,
                "Explicit PR associations take precedence; title inference must not change contribution counts.");
            var reads = handler.Requests.Where(url => url.Contains("/_apis/wit/workitems?")).ToArray();
            var ids = reads.SelectMany(QueryIds).ToArray();
            Require(ids.Length == ids.Distinct().Count() && ids.Order().SequenceEqual([42, 101, 301, 302, 401, 1101, 1201, 1302])
                && handler.Requests.Count(url => url.Contains("includeWorkItemRefs=false")) == 4,
                "Reuse shared work item and linked-PR reads across recorded links and title candidates; do not query incidental numbers from explicitly linked PR titles.");
            var before = handler.Requests.Count;
            var report = Wrap(SnapshotForTest(data.Request, [pr], [], []));
            var summary = HtmlSummaryReportWriter.Write(report, "Feature_Detailed.html");
            var detail = HtmlDetailedReportWriter.Write(report);
            foreach (var html in new[] { summary, detail })
                Require(html.Contains("Title-derived work item IDs (inferred): 101, 302.")
                    && html.Contains("Title numbers not verified (missing or inaccessible): 42.")
                    && html.Contains("Linked PRs cover verified work items only; unverified title candidates are not covered.")
                    && html.Contains("/_workitems/edit/1302") && html.Contains("HDInsight/Worker")
                    && !html.Contains("/_workitems/edit/42\""),
                    "Both files must disclose title inference and unavailable candidates without fabricating links, while retaining descendants and linked PR evidence.");
            using var summaryStream = new StringWriter();
            using var detailStream = new StringWriter();
            var document = ReportDocumentBuilder.Build(report);
            HtmlSummaryReportWriter.WriteTo(document, "Feature_Detailed.html", summaryStream);
            HtmlDetailedReportWriter.WriteTo(document, detailStream);
            Require(summary == summaryStream.ToString() && detail == detailStream.ToString() && handler.Requests.Count == before,
                "Exports must reuse captured title lookup results, including streamed formats.");
            var changedTitle = SnapshotForTest(data.Request, [pr with { Title = "Different 55555" }], [], []);
            Require(!HtmlDetailedReportWriter.Write(Wrap(changedTitle)).Contains("/_workitems/edit/55555") && handler.Requests.Count == before,
                "Rendering must never re-extract or query work item numbers from an edited title.");
            foreach (var invalid in new[] { new FeatureRegistryTitleWorkItemLookup(default, []),
                new([101, 101], [101]), new([101], [302]), new([42], [42]) })
                await AdoReportAssert.FailsAsync(() => Task.FromResult(ReportDocumentBuilder.Build(Wrap(
                    SnapshotForTest(data.Request, [pr with { TitleWorkItemLookup = invalid }], [], [])))), "title work item");
        }
        using (var handler = WithTitle("No numeric reference"))
        using (var client = new HttpClient(handler))
        {
            var data = await Collector(client).CollectAsync(Request(), default);
            var pr = data.Open.Single(pr => pr.Id == 2);
            Require(pr.TitleWorkItemLookup is { Candidates.IsEmpty: true, Matched.IsEmpty: true } && pr.WorkItemIds!.Value.IsEmpty
                && handler.Requests.Where(url => url.Contains("/_apis/wit/")).All(url => url.Contains("errorPolicy=Fail")),
                "A title without candidate IDs must keep verified empty work item behavior and require no optional probes.");
            Require(HtmlDetailedReportWriter.Write(Wrap(data)).Contains("No linked work item."), "Genuine empty associations must stay distinct from unverified candidates.");
        }
        using (var handler = WithTitle("Feature #101"))
        using (var client = new HttpClient(handler))
        {
            var data = await Collector(client).CollectAsync(Request("teams") with
            { Roster = [Alice with { Id = "one" }, Alice with { Id = "two" }], RosterParentIndices = [null, 0] }, default);
            Require(data.Unattributed.Single(pr => pr.Id == 2).TitleWorkItemLookup!.Matched.SequenceEqual([101])
                && data.Open.IsEmpty && data.Completed.IsEmpty, "Title fallback must also retain membership-unavailable evidence without creating roster credit.");
        }
        await NullOptionalRows();
        await RequiredEvidenceAndFailures();
    }

    private static async Task NullOptionalRows()
    {
        foreach (var failure in new[] { "none", "required child", "required batch", "partial", "count", "malformed" })
        {
            using var handler = WithTitle("Candidate42", message =>
            {
                if (message.RequestUri!.AbsolutePath != "/msdata/_apis/wit/workitems") return null;
                var ids = QueryIds(message.RequestUri.AbsoluteUri);
                var items = ids.Select(id => id == 42 || failure == "required batch" && id == 1101
                    ? failure == "malformed" ? new Dictionary<string, object?>() : null
                    : WorkItem(id)).ToArray();
                if (failure == "required child" && ids.Contains(101))
                    items.Single(item => item is not null && (int)item["id"]! == 101)!["relations"] = new[] { WorkItemRelation(42) };
                return AdoReportTestHttp.Json(new { count = items.Length + (failure == "count" ? 1 : 0),
                    value = items, isPartial = failure == "partial" });
            });
            using var client = new HttpClient(handler);
            if (failure != "none")
            {
                await AdoReportAssert.FailsAsync(() => Collector(client).CollectAsync(Request(), default),
                    "child work items", failure switch
                    {
                        "required child" => "missing requested item 42", "required batch" => "not a work item object",
                        "malformed" => "identity", _ => failure
                    });
                continue;
            }
            var data = await Collector(client).CollectAsync(Request(), default);
            var pr = data.Open.Single(pr => pr.Id == 2);
            Require(pr.TitleWorkItemLookup is { Matched.IsEmpty: true } lookup && lookup.Candidates.SequenceEqual([42])
                && pr.WorkItemIds!.Value.IsEmpty && data.Open.Single(pr => pr.Id == 1).WorkItemIds!.Value.SequenceEqual([101, 1101, 1201]),
                "Null optional results must remain unverified title candidates without dropping required roots or descendants.");
            foreach (var html in new[] { HtmlSummaryReportWriter.Write(Wrap(data), "Feature_Detailed.html"), HtmlDetailedReportWriter.Write(Wrap(data)) })
                Require(html.Contains("Title numbers not verified (missing or inaccessible): 42.") && !html.Contains("/_workitems/edit/42\""),
                    "Null title lookup omissions must be disclosed in both downloads, never treated as verified work items.");
        }
    }

    private static async Task RequiredEvidenceAndFailures()
    {
        foreach (var failure in new[] { "required root", "required child", "403", "partial" })
        {
            using var handler = WithTitle("Candidate42 and candidate43", message =>
            {
                if (message.RequestUri!.AbsolutePath != "/msdata/_apis/wit/workitems") return null;
                var ids = QueryIds(message.RequestUri.AbsoluteUri);
                if (failure == "403") return AdoReportTestHttp.Json(new { }, HttpStatusCode.Forbidden);
                var items = ids.Where(id => id >= 100 && (failure != "required root" || id != 101)).Select(WorkItem).ToList();
                if (failure == "required child")
                    items.Add(new() { ["id"] = 42, ["relations"] = new[] { WorkItemRelation(43) } });
                return AdoReportTestHttp.Json(new { count = items.Count, value = items, isPartial = failure == "partial" });
            });
            using var client = new HttpClient(handler);
            await AdoReportAssert.FailsAsync(() => Collector(client).CollectAsync(Request(), default),
                failure.StartsWith("required") ? "missing requested item" : failure);
        }
        var retries = 0;
        using (var handler = WithTitle(string.Join(' ', Enumerable.Range(1000, 201)), message =>
        {
            if (message.RequestUri!.AbsolutePath != "/msdata/_apis/wit/workitems") return null;
            var ids = QueryIds(message.RequestUri.AbsoluteUri);
            if (ids.Contains(1000)) retries++;
            var items = ids.Where(id => id is 101 or 301 or 302 or 401 or 1101 or 1201 or 1302).Select(WorkItem).ToList();
            if (ids.Contains(1200)) items.Add(new() { ["id"] = 1200, ["relations"] = new[] { WorkItemRelation(1000) } });
            return AdoReportTestHttp.Json(new { count = items.Count, value = items });
        }))
        using (var client = new HttpClient(handler))
        {
            await AdoReportAssert.FailsAsync(() => Collector(client).CollectAsync(Request(), default), "missing requested item 1000");
            Require(retries == 2, "A previously unavailable guess that becomes a recorded child must be retried as required evidence, not silently omitted.");
        }
        using var cancellation = new CancellationTokenSource();
        using var cancelledHandler = WithTitle("Candidate42", message =>
        {
            if (message.RequestUri!.AbsolutePath == "/msdata/_apis/wit/workitems") cancellation.Cancel();
            return null;
        });
        using var cancelledClient = new HttpClient(cancelledHandler);
        try
        {
            await Collector(cancelledClient).CollectAsync(Request(), cancellation.Token);
            throw new InvalidOperationException("Title work item lookup ignored cancellation.");
        }
        catch (OperationCanceledException) { }
    }

    private static AdoReportTestHttp WithTitle(string title, Func<HttpRequestMessage, HttpResponseMessage?>? custom = null) => Http(message =>
    {
        if (custom?.Invoke(message) is { } response) return response;
        if (!message.RequestUri!.AbsolutePath.EndsWith("/pullrequests", StringComparison.Ordinal)
            || AdoReportTestHttp.Query(message, "searchCriteria.status") != "active") return null;
        var skip = int.Parse(AdoReportTestHttp.Query(message, "$skip"));
        var second = Pr(2, "active");
        second["title"] = title;
        var values = new[] { Pr(1, "active", draft: true), second }.Skip(skip).Take(1).ToArray();
        return AdoReportTestHttp.Json(new { count = values.Length, value = values });
    });

    private static int[] QueryIds(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url.StartsWith("GET ", StringComparison.Ordinal) ? url[4..] : url);
        return AdoReportTestHttp.Query(request, "ids").Split(',').Select(int.Parse).ToArray();
    }
    private static ReportSnapshot Wrap(FeatureRegistrySnapshot data) => new() { Request = data.Request, AsOf = data.FinishedAt, FeatureRegistry = data };
}
