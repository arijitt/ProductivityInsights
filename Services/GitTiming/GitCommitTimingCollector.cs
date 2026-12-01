using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using ProductivityInsights.Models.GitTiming;
using ProductivityInsights.Services.Reports;
using static ProductivityInsights.Services.Reports.AdoReportHttp;

namespace ProductivityInsights.Services.GitTiming;

public interface IGitCommitTimingCollector
{
    Task<ImmutableArray<GitCommitTiming>> CollectAsync(
        ImmutableArray<GitTimingRequest> requests, CancellationToken cancellationToken);
}

public sealed class GitCommitTimingCollector(HttpClient client,
    Func<CancellationToken, Task<string>> tokenProvider, AdoReportCollectionLimits? limits = null)
    : IGitCommitTimingCollector
{
    public async Task<ImmutableArray<GitCommitTiming>> CollectAsync(
        ImmutableArray<GitTimingRequest> requests, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (requests.IsDefault || requests.Any(request => request.CommitIds.IsDefault))
            throw new InvalidOperationException("Commit timing inputs are uninitialized.");
        var count = requests.Sum(request => (long)request.CommitIds.Length);
        if (count > ReportRenderingLimits.MaximumRecords)
            throw new InvalidOperationException("Too many commits for PR timing collection. Narrow the selected sources or dates.");
        foreach (var request in requests)
        {
            var source = request.Source;
            if (new[] { source.Key, source.Organization, source.Project, source.Repository, source.Branch }.Any(string.IsNullOrWhiteSpace)
                || request.CommitIds.Any(id => id is null || id.Length != 40 || !id.All(Uri.IsHexDigit)))
                throw new InvalidOperationException("PR timing requires a complete source, branch and valid commit IDs.");
        }
        var budget = limits ?? new AdoReportCollectionLimits();
        budget.Validate();
        var http = new AdoReportHttp(client, tokenProvider, budget);
        var output = ImmutableArray.CreateBuilder<GitCommitTiming>();
        foreach (var group in requests.Where(request => !request.CommitIds.IsEmpty).GroupBy(request =>
            (request.Source.Organization.ToUpperInvariant(), request.Source.Project.ToUpperInvariant(),
                request.Source.Repository.ToUpperInvariant())))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                output.AddRange(await CollectRepositoryAsync(http, group.ToArray(), cancellationToken));
            }
            catch (AdoReportRequestException exception)
            {
                foreach (var request in group)
                    foreach (var id in request.CommitIds.Distinct(StringComparer.OrdinalIgnoreCase))
                        output.Add(new(request.Source, request.Source.Repository, id, [], exception.Message));
            }
        }
        return output.ToImmutable();
    }

    private static async Task<ImmutableArray<GitCommitTiming>> CollectRepositoryAsync(
        AdoReportHttp http, GitTimingRequest[] requests, CancellationToken token)
    {
        var source = requests[0].Source;
        var context = $"Git PR timing {source.Organization}/{source.Project}/{source.Repository}";
        var projectUrl = $"https://dev.azure.com/{Escape(source.Organization)}/{Escape(source.Project)}";
        var repository = await http.JsonAsync(HttpMethod.Get,
            $"{projectUrl}/_apis/git/repositories/{Escape(source.Repository)}?api-version=7.1", null, context, token);
        var repositoryId = Text(repository, "id", context);
        if (!Guid.TryParse(repositoryId, out _)
            || !(string.Equals(repositoryId, source.Repository, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Text(repository, "name", context), source.Repository, StringComparison.OrdinalIgnoreCase)))
            throw Error(context, "Repository metadata does not identify the selected repository.");
        var endpoint = $"{projectUrl}/_apis/git/repositories/{Escape(repositoryId)}";
        var ids = requests.SelectMany(request => request.CommitIds).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var matches = ids.ToDictionary(id => id, _ => new HashSet<int>(), StringComparer.OrdinalIgnoreCase);
        var pullRequests = new Dictionary<int, JsonElement>();
        var needsDetail = new HashSet<int>();
        var associations = 0;
        foreach (var batch in ids.Chunk(100))
        {
            var response = await http.JsonAsync(HttpMethod.Post, $"{endpoint}/pullrequestquery?api-version=7.1",
                new { queries = new[] { new { type = "commit", items = batch }, new { type = "lastMergeCommit", items = batch } } },
                context, token);
            Complete(response, context);
            var results = Array(response, "results", context);
            if (results.GetArrayLength() != 2)
                throw Error(context, "The commit-to-PR response is missing a query result.");
            foreach (var result in results.EnumerateArray())
            {
                if (result.ValueKind != JsonValueKind.Object)
                    throw Error(context, "A commit-to-PR result is not a dictionary.");
                foreach (var entry in result.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    if (!batch.Contains(entry.Name, StringComparer.OrdinalIgnoreCase) || entry.Value.ValueKind != JsonValueKind.Array)
                        throw Error(context, "The commit-to-PR response contains an unexpected commit or invalid PR list.");
                    foreach (var pr in entry.Value.EnumerateArray())
                    {
                        Complete(pr, context);
                        var id = Integer(pr, "pullRequestId", context, 1);
                        if (++associations > ReportRenderingLimits.MaximumRecords)
                            throw Error(context, "Too many PR associations. Narrow the source/date range; no associations were omitted.");
                        matches[entry.Name].Add(id);
                        if (pullRequests.TryGetValue(id, out var previous))
                        {
                            if (Signature(previous) != Signature(pr)) needsDetail.Add(id);
                        }
                        else pullRequests.Add(id, pr);
                    }
                }
            }
        }
        var records = new Dictionary<int, GitPullRequestTiming>();
        foreach (var (id, initial) in pullRequests)
        {
            token.ThrowIfCancellationRequested();
            var pr = initial;
            if (needsDetail.Contains(id) || !HasFields(pr))
                pr = await http.JsonAsync(HttpMethod.Get, $"{endpoint}/pullrequests/{id}?api-version=7.1",
                    null, $"{context}, PR {id}", token);
            Complete(pr, context);
            if (Integer(pr, "pullRequestId", context, 1) != id
                || !string.Equals(Text(Object(pr, "repository", context), "id", context), repositoryId, StringComparison.OrdinalIgnoreCase))
                throw Error(context, "A PR detail identifies a different PR or repository.");
            var status = Text(pr, "status", context).ToLowerInvariant();
            if (status is not ("completed" or "active" or "abandoned"))
                throw Error(context, "A PR has an unsupported status.");
            var opened = Date(pr, "creationDate", context).ToUniversalTime();
            DateTimeOffset? merged = status == "completed" ? Date(pr, "closedDate", context).ToUniversalTime() : null;
            if (merged < opened)
                throw Error(context, $"PR {id} completed before it opened.");
            records.Add(id, new(id, Text(pr, "targetRefName", context), status, opened, merged,
                $"{projectUrl}/_git/{Escape(repositoryId)}/pullrequest/{id.ToString(CultureInfo.InvariantCulture)}"));
        }
        var output = ImmutableArray.CreateBuilder<GitCommitTiming>();
        foreach (var request in requests)
        {
            var target = request.Source.Branch.StartsWith("refs/", StringComparison.Ordinal)
                ? request.Source.Branch : "refs/heads/" + request.Source.Branch;
            foreach (var id in request.CommitIds.Distinct(StringComparer.OrdinalIgnoreCase))
                output.Add(new(request.Source, repositoryId, id,
                    matches[id].Select(pr => records[pr]).Where(pr => pr.TargetBranch == target)
                        .OrderBy(pr => pr.OpenedAt).ThenBy(pr => pr.Id).ToImmutableArray()));
        }
        return output.ToImmutable();
    }

    private static void Complete(JsonElement value, string context)
    {
        if (value.ValueKind != JsonValueKind.Object
            || Boolean(value, "isPartial", context) == true || Boolean(value, "isTruncated", context) == true)
            throw Error(context, "PR timing data is malformed, partial or truncated.");
    }

    private static bool HasFields(JsonElement pr) =>
        new[] { "status", "creationDate", "targetRefName" }.All(name =>
            pr.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
        && pr.TryGetProperty("repository", out var repository) && repository.ValueKind == JsonValueKind.Object
        && repository.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString())
        && (!string.Equals(pr.GetProperty("status").GetString(), "completed", StringComparison.OrdinalIgnoreCase)
            || pr.TryGetProperty("closedDate", out var date) && date.ValueKind == JsonValueKind.String);

    private static string Signature(JsonElement pr) => string.Join("|",
        new[] { "status", "creationDate", "closedDate", "targetRefName", "repository" }
            .Select(name => pr.TryGetProperty(name, out var value) ? value.GetRawText() : ""));
}
