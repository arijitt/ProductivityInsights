using System.Collections.Immutable;

namespace ProductivityInsights.Models.GitTiming;

public sealed record GitTimingSource(string Key, string Organization, string Project, string Repository, string Branch)
{
    public string Label => $"{Organization}/{Project}/{Repository} ({Branch})";
}

public sealed record GitTimingRequest(GitTimingSource Source, ImmutableArray<string> CommitIds);

public sealed record GitPullRequestTiming(int Id, string TargetBranch, string Status,
    DateTimeOffset OpenedAt, DateTimeOffset? MergedAt, string Url)
{
    public TimeSpan? Elapsed => MergedAt - OpenedAt;
}

public sealed record GitCommitTiming(GitTimingSource Source, string RepositoryId, string CommitId,
    ImmutableArray<GitPullRequestTiming> PullRequests, string? UnavailableReason = null);
