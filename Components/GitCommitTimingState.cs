using System.Collections.Immutable;
using ProductivityInsights.Models.GitTiming;

namespace ProductivityInsights.Components;

public sealed class GitCommitTimingState(ImmutableArray<GitTimingRequest> requests)
{
    private ImmutableArray<GitCommitTiming>? results;
    private ILookup<(string, string, string, string), GitCommitTiming>? byCommit;
    public ImmutableArray<GitTimingRequest> Requests { get; } = requests;
    public ImmutableArray<GitCommitTiming>? Results
    {
        get => results;
        set
        {
            results = value;
            byCommit = value?.ToLookup(timing => Key(timing.Source.Organization, timing.Source.Project,
                timing.RepositoryId, timing.CommitId));
        }
    }
    public string? Error { get; set; }

    public IEnumerable<GitCommitTiming> ForCommit(string? organization, string? project, string? repositoryId, string? commitId) =>
        byCommit?[Key(organization, project, repositoryId, commitId)] ?? [];

    private static (string, string, string, string) Key(string? organization, string? project, string? repositoryId, string? commitId) =>
        (organization?.ToUpperInvariant() ?? "", project?.ToUpperInvariant() ?? "",
            repositoryId?.ToUpperInvariant() ?? "", commitId?.ToUpperInvariant() ?? "");
}
