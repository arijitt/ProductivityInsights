using Microsoft.AspNetCore.Components;
using ProductivityInsights.Components.Pages;
using ProductivityInsights.Models.FeatureRegistry;
using ProductivityInsights.Models.Reports;
using ProductivityInsights.Models.Teams;
using ProductivityInsights.ReportTests.AdoReports;
using ProductivityInsights.Services.FeatureRegistry;
using static ProductivityInsights.ReportTests.ExportIntegrationTests;

namespace ProductivityInsights.ReportTests;

internal sealed class FeatureRegistryBrowserFixture(string fixture) : IFeatureRegistryPullRequestCollector
{
    private int calls;
    private int runs;
    private AnalysisOptions? component;
    private string gitConfirmationHtml = "";
    public object State => new { calls, runs, gitConfirmationHtml };

    public async Task<FeatureRegistrySnapshot> CollectAsync(ReportRequest request, CancellationToken token)
    {
        Interlocked.Increment(ref runs);
        if (!fixture.StartsWith("feature-", StringComparison.Ordinal))
            throw new InvalidOperationException("Feature Registry should not run for an ordinary browser fixture.");
        await (Task)Call(component!, "PublishOrdinaryAnalysisAsync", 1,
            (Action)(() => throw new InvalidOperationException("A stale ordinary completion overwrote the PR run.")))!;
        if (fixture == "feature-slow") await Task.Delay(2000, token);
        if (fixture == "feature-late") await Task.Delay(2000);
        using var handler = FeatureRegistryTests.Http(message =>
        {
            Interlocked.Increment(ref calls);
            if (fixture == "feature-work-item-durations" && message.RequestUri!.AbsolutePath == "/msdata/_apis/wit/workitems")
            {
                var items = AdoReportTestHttp.Query(message, "ids").Split(',').Select(int.Parse)
                    .Where(id => id >= 100).Select(FeatureRegistryTests.WorkItem).ToArray();
                foreach (var item in items)
                {
                    var fields = (Dictionary<string, object?>)item["fields"]!;
                    if ((int)item["id"]! == 101)
                    {
                        fields["System.CreatedDate"] = FeatureRegistryTests.Start;
                        fields["System.State"] = "Active";
                        fields.Remove("Microsoft.VSTS.Common.ClosedDate");
                    }
                    if ((int)item["id"]! == 1201) fields.Remove("System.CreatedDate");
                }
                return AdoReportTestHttp.Json(new { count = items.Length, value = items });
            }
            if (fixture == "feature-title-work-items")
            {
                if (message.RequestUri!.AbsolutePath.EndsWith("/pullrequests/1/workitems", StringComparison.Ordinal))
                    return AdoReportTestHttp.Json(new { count = 0, value = Array.Empty<object>() });
                if (message.RequestUri.AbsolutePath == "/msdata/_apis/wit/workitems")
                {
                    var ids = AdoReportTestHttp.Query(message, "ids").Split(',').Select(int.Parse).ToArray();
                    var items = ids.Where(id => id >= 100).Select(FeatureRegistryTests.WorkItem).ToList();
                    if (ids.Contains(1)) items.Add(new() { ["id"] = 1, ["relations"] = new[] { FeatureRegistryTests.WorkItemRelation(101) } });
                    return AdoReportTestHttp.Json(new { count = items.Count, value = items });
                }
            }
            if (fixture == "feature-linked-prs-unavailable" && runs == 1
                && message.RequestUri!.AbsolutePath.StartsWith($"/msdata/{FeatureRegistryTests.OtherLinkedProjectId}/", StringComparison.Ordinal))
                return AdoReportTestHttp.Json(new { }, System.Net.HttpStatusCode.NotFound);
            if (fixture == "feature-linked-prs-failed" && runs == 1
                && message.RequestUri!.AbsolutePath.StartsWith($"/msdata/{FeatureRegistryTests.OtherLinkedProjectId}/", StringComparison.Ordinal))
                return AdoReportTestHttp.Json(new { }, System.Net.HttpStatusCode.Forbidden);
            if (fixture == "feature-child-items-failed" && runs == 1
                && message.RequestUri!.AbsolutePath == "/msdata/_apis/wit/workitems"
                && AdoReportTestHttp.Query(message, "ids").Split(',').Contains("1201"))
                return AdoReportTestHttp.Json(new { }, System.Net.HttpStatusCode.Forbidden);
            if (fixture == "feature-work-items-failed" && runs == 1
                && message.RequestUri!.AbsolutePath.EndsWith("/pullrequests/3/workitems", StringComparison.Ordinal))
                return AdoReportTestHttp.Json(new { }, System.Net.HttpStatusCode.Forbidden);
            if (fixture == "feature-files-failed" && runs == 1
                && message.RequestUri!.AbsolutePath.EndsWith("/pullrequests/3/iterations/3/changes", StringComparison.Ordinal))
                return AdoReportTestHttp.Json(new { }, System.Net.HttpStatusCode.Forbidden);
            if (message.RequestUri!.AbsolutePath.EndsWith("/pullrequests", StringComparison.Ordinal))
            {
                if (fixture == "feature-empty") return AdoReportTestHttp.Json(new { count = 0, value = Array.Empty<object>() });
                if (fixture == "feature-failed" && runs == 1 && AdoReportTestHttp.Query(message, "searchCriteria.status") == "completed")
                    return AdoReportTestHttp.Json(new { }, System.Net.HttpStatusCode.Forbidden);
            }
            return null;
        });
        using var client = new HttpClient(handler);
        var data = await FeatureRegistryTests.Collector(client).CollectAsync(request, fixture == "feature-late" ? default : token);
        return fixture == "feature-work-item-durations"
            ? FeatureRegistryTests.SnapshotForTest(request, data.Open, data.Completed, data.Unattributed) : data;
    }

    internal IComponent Component()
    {
        component = PreparedComponent();
        Set(component, "selectedManager", new GraphUser { id = "alice", displayName = "Alice Author", mail = "alice@example.test" });
        Set(component, "orgTreeRoot", new OrgMember
        {
            Id = "alice", DisplayName = "Alice Author", Mail = "alice@example.test",
            Reports =
            [
                new() { Id = "bob", DisplayName = "Bob Closer", Mail = "bob@example.test" },
                new() { Id = "zero", DisplayName = "No activity", Mail = "zero@example.test" }
            ]
        });
        Set(component, "featureRegistryStart", FeatureRegistryTests.Start.UtcDateTime);
        Set(component, "featureRegistryEnd", FeatureRegistryTests.End.UtcDateTime);
        Call(component, "BeginReportExportContext", 1);
        Call(component, "CompleteReportExportContext", 1, true);
        gitConfirmationHtml = (string)Call(component, "BuildAnalysisParametersHtml")!;
        return component;
    }
}
