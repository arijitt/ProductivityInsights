using System.Globalization;
using System.Net;
using System.Text.Json;
using ProductivityInsights.Models.FeatureRegistry;
using ProductivityInsights.Services.Reports;
using static ProductivityInsights.Services.Reports.AdoReportHttp;

namespace ProductivityInsights.Services.FeatureRegistry;

internal readonly record struct FeatureRegistryLinkedPullRequestKey(Guid? ProjectId, Guid RepositoryId, int Id);

internal static class FeatureRegistryLinkedPullRequestCollector
{
    internal sealed record Lookup(FeatureRegistryLinkedPullRequestKey Key, FeatureRegistryLinkedPullRequest? Record);

    internal static FeatureRegistryLinkedPullRequestKey? Parse(JsonElement relation, string context)
    {
        const string prefix = "vstfs:///Git/PullRequestId/";
        var url = Text(relation, "url", context);
        if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var name = relation.TryGetProperty("attributes", out var attributes) && attributes.ValueKind != JsonValueKind.Null
                ? OptionalText(Object(relation, "attributes", context), "name", context) : null;
            if (name?.Contains("Pull Request", StringComparison.OrdinalIgnoreCase) == true
                || url.StartsWith("vstfs:///Git/PullRequestId", StringComparison.OrdinalIgnoreCase))
                throw Error(context, "A linked PR reference is malformed or uses an unsupported provider; no PRs were omitted.");
            return null;
        }
        var parts = Uri.UnescapeDataString(url[prefix.Length..]).Split('/');
        Guid? project = null;
        if (parts.Length == 3)
        {
            if (!Guid.TryParse(parts[0], out var projectId) || projectId == Guid.Empty)
                throw Error(context, "A linked PR reference has an invalid project, repository or PR ID.");
            project = projectId;
        }
        if (parts.Length is not (2 or 3) || !Guid.TryParse(parts[^2], out var repository) || repository == Guid.Empty
            || !int.TryParse(parts[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw Error(context, "A linked PR reference has an invalid project, repository or PR ID.");
        return new(project, repository, id);
    }

    internal static async Task<Dictionary<FeatureRegistryLinkedPullRequestKey, Lookup>> CollectAsync(
        AdoReportHttp http, IEnumerable<FeatureRegistryLinkedPullRequestKey> keys, ReportInputBudget budget, CancellationToken token)
    {
        var result = new Dictionary<FeatureRegistryLinkedPullRequestKey, Lookup>();
        foreach (var group in keys.Distinct().GroupBy(key => (key.RepositoryId, key.Id))
            .OrderBy(group => group.Key.RepositoryId).ThenBy(group => group.Key.Id))
        {
            token.ThrowIfCancellationRequested();
            var (repositoryId, id) = group.Key;
            var projects = group.Select(key => key.ProjectId).OfType<Guid>().Distinct().ToArray();
            var context = $"Feature Registry, linked PR repository {repositoryId:D}, PR {id}";
            if (projects.Length > 1)
                throw Error(context, "Linked PR references have conflicting project IDs for the same repository and PR.");
            var projectPath = projects.Length == 0 ? "" : $"/{projects[0]:D}";
            JsonElement response;
            try
            {
                response = await http.JsonAsync(HttpMethod.Get,
                    $"https://dev.azure.com/msdata{projectPath}/_apis/git/repositories/{repositoryId:D}/pullrequests/{id}"
                        + "?includeCommits=false&includeWorkItemRefs=false&api-version=7.1", null, context, token);
            }
            catch (AdoReportRequestException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
            {
                token.ThrowIfCancellationRequested();
                budget.Record();
                Add(new(new(projects.Length == 0 ? null : projects[0], repositoryId, id), null), group);
                continue;
            }
            if (Boolean(response, "isPartial", context) == true || Boolean(response, "isTruncated", context) == true)
                throw Error(context, "The service returned a partial linked PR response.");
            var repository = Object(response, "repository", context);
            var project = Object(repository, "project", context);
            if (Integer(response, "pullRequestId", context, 1) != id
                || !Guid.TryParse(Text(repository, "id", context), out var actualRepository) || actualRepository != repositoryId
                || !Guid.TryParse(Text(project, "id", context), out var projectId) || projectId == Guid.Empty
                || projects.Length != 0 && projectId != projects[0])
                throw Error(context, "The linked PR response does not match the recorded project, repository and PR ID.");
            var status = Text(response, "status", context).ToLowerInvariant();
            if (status is not ("active" or "completed" or "abandoned"))
                throw Error(context, "The linked PR has an unsupported status.");
            var pr = new FeatureRegistryLinkedPullRequest(projectId, Text(project, "name", context),
                repositoryId, Text(repository, "name", context), id, Text(response, "title", context, allowEmpty: true),
                status, Boolean(response, "isDraft", context) ?? throw Error(context, "The linked PR draft flag is missing."), [])
            {
                CreatedAt = Date(response, "creationDate", context),
                CompletedAt = status == "completed" ? Date(response, "closedDate", context) : null
            };
            budget.Record(pr.Project, pr.Repository, pr.Title, pr.Status);
            Add(new(new(projectId, repositoryId, id), pr), group);
        }
        return result;

        void Add(Lookup lookup, IEnumerable<FeatureRegistryLinkedPullRequestKey> references)
        {
            result.Add(lookup.Key, lookup);
            foreach (var key in references) result[key] = lookup;
        }
    }
}
