using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using ProductivityInsights.Models.FeatureRegistry;
using ProductivityInsights.Services.Reports;
using static ProductivityInsights.Services.Reports.AdoReportHttp;

namespace ProductivityInsights.Services.FeatureRegistry;

internal static class FeatureRegistryWorkItemCollector
{
    internal sealed record Evidence(ImmutableArray<int> Ids, ImmutableArray<FeatureRegistryLinkedPullRequest> LinkedPullRequests,
        ImmutableArray<FeatureRegistryUnavailableLinkedPullRequest> UnavailableLinkedPullRequests,
        FeatureRegistryTitleWorkItemLookup? TitleLookup, ImmutableDictionary<int, FeatureRegistryWorkItem> WorkItems);

    internal static async Task<Dictionary<int, Evidence>> CollectAsync(AdoReportHttp http,
        IEnumerable<FeatureRegistryPullRequest> records, ReportInputBudget budget, CancellationToken token)
    {
        const string context = "Feature Registry, child work items";
        var prs = records.ToArray();
        var discovered = new HashSet<int>();
        var required = new HashSet<int>();
        var unavailable = new HashSet<int>();
        var titleCandidates = new Dictionary<int, ImmutableArray<int>>();
        var pending = new Queue<int>();
        var children = new Dictionary<int, ImmutableArray<int>>();
        var details = new Dictionary<int, FeatureRegistryWorkItem>();
        var links = new Dictionary<int, HashSet<FeatureRegistryLinkedPullRequestKey>>();
        foreach (var pr in prs)
        {
            token.ThrowIfCancellationRequested();
            if (pr.WorkItemIds is not { } ids || ids.IsDefault)
                throw Error(context, "PR work item associations have not been captured.");
            foreach (var id in ids)
            {
                required.Add(id);
                if (discovered.Add(id)) pending.Enqueue(id);
            }
            if (ids.IsEmpty) titleCandidates.Add(pr.Id, FeatureRegistryTitleWorkItems.Candidates(pr.Title, budget, token));
        }
        foreach (var ids in titleCandidates.Values)
            foreach (var id in ids)
                if (discovered.Add(id)) pending.Enqueue(id);
        while (pending.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            var batch = new List<int>(200);
            while (batch.Count < 200 && pending.TryDequeue(out var id)) batch.Add(id);
            var errorPolicy = batch.All(required.Contains) ? "Fail" : "Omit";
            // Relation expansion includes fields; combining it with an explicit fields list is rejected.
            var response = await http.JsonAsync(HttpMethod.Get,
                "https://dev.azure.com/msdata/_apis/wit/workitems?ids="
                    + string.Join(",", batch.Select(id => id.ToString(CultureInfo.InvariantCulture)))
                    + $"&$expand=relations&errorPolicy={errorPolicy}&api-version=7.1", null, context, token);
            if (Boolean(response, "isPartial", context) == true || Boolean(response, "isTruncated", context) == true)
                throw Error(context, "The service returned a partial work item hierarchy.");
            var values = Array(response, "value", context);
            if (Integer(response, "count", context) != values.GetArrayLength() || values.GetArrayLength() > batch.Count)
                throw Error(context, "The work item hierarchy response is missing requested items or has an inconsistent count.");
            var remaining = batch.ToHashSet();
            foreach (var item in values.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                // Validate omissions against remaining IDs below, never by response position.
                if (item.ValueKind == JsonValueKind.Null && errorPolicy == "Omit") continue;
                var id = WorkItemId(item, context);
                if (!remaining.Remove(id))
                    throw Error(context, "The work item hierarchy response contains duplicate or unexpected IDs.");
                budget.Record();
                var detail = ReadDetails(item, $"Feature Registry, work item {id}, timing");
                budget.Record(detail.Title, detail.Timing.State);
                details.Add(id, detail);
                var childIds = new HashSet<int>();
                var linkedPrs = new HashSet<FeatureRegistryLinkedPullRequestKey>();
                // Items without links can omit the relations property.
                if (item.TryGetProperty("relations", out var relations) && relations.ValueKind != JsonValueKind.Null)
                    foreach (var relation in Array(item, "relations", context).EnumerateArray())
                    {
                        token.ThrowIfCancellationRequested();
                        var type = Text(relation, "rel", context);
                        budget.Record(type);
                        if (type == "ArtifactLink")
                        {
                            if (FeatureRegistryLinkedPullRequestCollector.Parse(relation, $"Feature Registry, work item {id}, linked PRs") is { } key)
                                linkedPrs.Add(key);
                            continue;
                        }
                        if (type != "System.LinkTypes.Hierarchy-Forward") continue;
                        var child = ChildId(Text(relation, "url", context), context);
                        childIds.Add(child);
                        required.Add(child);
                        if (discovered.Add(child) || unavailable.Remove(child)) pending.Enqueue(child);
                    }
                children.Add(id, childIds.ToImmutableArray());
                links.Add(id, linkedPrs);
            }
            foreach (var id in remaining)
            {
                // Omit is allowed only for title guesses, never recorded associations or children.
                if (required.Contains(id))
                    throw Error(context, $"The work item hierarchy response is missing requested item {id}. Required associations and children cannot be omitted.");
                unavailable.Add(id);
            }
        }
        ValidateAcyclic(children, token, context);
        var metadata = await FeatureRegistryLinkedPullRequestCollector.CollectAsync(http, links.Values.SelectMany(keys => keys), budget, token);
        var result = new Dictionary<int, Evidence>();
        foreach (var pr in prs)
        {
            token.ThrowIfCancellationRequested();
            var titleLookup = titleCandidates.TryGetValue(pr.Id, out var candidates)
                ? new FeatureRegistryTitleWorkItemLookup(candidates, candidates.Where(children.ContainsKey).ToImmutableArray()) : null;
            var ids = new SortedSet<int>();
            var stack = new Stack<int>(titleLookup?.Matched ?? pr.WorkItemIds!.Value);
            while (stack.TryPop(out var id))
            {
                budget.Record();
                if (!ids.Add(id)) continue;
                foreach (var child in children[id]) stack.Push(child);
            }
            var associations = new Dictionary<FeatureRegistryLinkedPullRequestKey, SortedSet<int>>();
            foreach (var id in ids)
                foreach (var key in links[id])
                {
                    budget.Record();
                    var canonicalKey = metadata[key].Key;
                    if (!associations.TryGetValue(canonicalKey, out var workItems)) associations.Add(canonicalKey, workItems = []);
                    workItems.Add(id);
                }
            var available = new List<FeatureRegistryLinkedPullRequest>();
            var unavailablePrs = new List<FeatureRegistryUnavailableLinkedPullRequest>();
            foreach (var (key, workItems) in associations)
            {
                token.ThrowIfCancellationRequested();
                var associatedItems = workItems.ToImmutableArray();
                var associatedTimings = workItems.ToImmutableDictionary(id => id, id => details[id].Timing);
                if (metadata[key].Record is { } record)
                    available.Add(record with { WorkItemIds = associatedItems, WorkItemTimings = associatedTimings });
                else unavailablePrs.Add(new(key.ProjectId, key.RepositoryId, key.Id, 404, associatedItems)
                {
                    WorkItemTimings = associatedTimings
                });
            }
            var linked = available
                .OrderBy(item => item.Project, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Repository, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Id).ThenBy(item => item.EntityKey, StringComparer.Ordinal).ToImmutableArray();
            result.Add(pr.Id, new(ids.ToImmutableArray(), linked, unavailablePrs.OrderBy(item => item.ProjectId)
                .ThenBy(item => item.RepositoryId).ThenBy(item => item.Id).ToImmutableArray(), titleLookup,
                ids.ToImmutableDictionary(id => id, id => details[id])));
        }
        return result;
    }

    private static int WorkItemId(JsonElement item, string context)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw Error(context, "The hierarchy response contains a value that is not a work item object; its identity cannot be verified.");
        int? id = item.TryGetProperty("id", out var value) && value.ValueKind != JsonValueKind.Null
            ? Integer(item, "id", context, 1) : null;
        int? fieldId = item.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object
            && fields.TryGetProperty("System.Id", out value) && value.ValueKind != JsonValueKind.Null
            ? Integer(fields, "System.Id", context, 1) : null;
        if (id.HasValue && fieldId.HasValue && id != fieldId)
            throw Error(context, "The work item hierarchy response contains conflicting 'id' and 'System.Id' values.");
        return id ?? fieldId ?? throw Error(context,
            "Work item identity is missing: neither 'id' nor 'fields[System.Id]' was returned.");
    }

    private static FeatureRegistryWorkItem ReadDetails(JsonElement item, string context)
    {
        if (!item.TryGetProperty("fields", out var value) || value.ValueKind == JsonValueKind.Null)
            return new(null, new(null, null, null));
        var fields = Object(item, "fields", context);
        return new(OptionalText(fields, "System.Title", context),
            new(OptionalDate("System.CreatedDate"), OptionalDate("Microsoft.VSTS.Common.ClosedDate"),
                OptionalText(fields, "System.State", context)));

        DateTimeOffset? OptionalDate(string field) => fields.TryGetProperty(field, out var date) && date.ValueKind != JsonValueKind.Null
            ? Date(fields, field, context) : null;
    }

    private static int ChildId(string value, string context)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw Error(context, "The child work item URL is not a valid msdata work item reference.");
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var validScope = uri.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase)
            && parts.Length is 5 or 6 && parts[0].Equals("msdata", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("msdata.visualstudio.com", StringComparison.OrdinalIgnoreCase)
                && (parts.Length is 4 or 5 || parts.Length == 6 && parts[0].Equals("DefaultCollection", StringComparison.OrdinalIgnoreCase));
        if (!validScope || !parts[^4].Equals("_apis", StringComparison.OrdinalIgnoreCase)
            || !parts[^3].Equals("wit", StringComparison.OrdinalIgnoreCase)
            || !parts[^2].Equals("workitems", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(parts[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw Error(context, "The child work item URL is not a valid msdata work item reference.");
        return id;
    }

    private static void ValidateAcyclic(Dictionary<int, ImmutableArray<int>> children, CancellationToken token, string context)
    {
        var incoming = children.Keys.ToDictionary(id => id, _ => 0);
        foreach (var ids in children.Values)
        {
            token.ThrowIfCancellationRequested();
            foreach (var id in ids) incoming[id]++;
        }
        var roots = new Queue<int>(incoming.Where(pair => pair.Value == 0).Select(pair => pair.Key));
        var visited = 0;
        while (roots.TryDequeue(out var id))
        {
            token.ThrowIfCancellationRequested();
            visited++;
            foreach (var child in children[id])
                if (--incoming[child] == 0) roots.Enqueue(child);
        }
        if (visited != children.Count)
            throw Error(context, "The recorded work item hierarchy contains a cycle; no complete PR result is available.");
    }
}
