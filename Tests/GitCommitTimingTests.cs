using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using ProductivityInsights.Components.Pages;
using ProductivityInsights.Models.GitTiming;
using ProductivityInsights.Models.Reports;
using ProductivityInsights.Services.GitTiming;
using ProductivityInsights.Services.Reports;
using static ProductivityInsights.ReportTests.CompatibilityTests;

namespace ProductivityInsights.ReportTests;

public static class GitCommitTimingTests
{
    private const string RepositoryId = "c5343108-2903-41ce-983a-e642e38cbbd1";
    private static readonly string Sha = 1.ToString("x40");
    private static readonly DateTimeOffset Opened = DateTimeOffset.Parse("2026-07-08T12:00:00-07:00");
    private static readonly DateTimeOffset Merged = DateTimeOffset.Parse("2026-07-10T20:30:05+01:00");

    public static async Task RunAsync()
    {
        ElapsedHours();
        await AssociationsAsync();
        await SourceAvailabilityAsync();
        await FailuresAsync();
        await ReportsAsync();
        await InlineDetailsAsync();
        MemberTimingTables();
        MemberDurationStatistics();
        CapturedInputs();
    }

    private static void ElapsedHours()
    {
        var pr = new GitPullRequestTiming(17, "refs/heads/main", "completed", Opened, Merged, "https://example.test/pr/17");
        var originalCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("fr-FR");
            foreach (var (duration, expected) in new[]
            {
                (TimeSpan.Zero, "0.00 hours"),
                (TimeSpan.FromMinutes(30), "0.50 hours"),
                (TimeSpan.FromHours(1), "1.00 hours"),
                (TimeSpan.FromMinutes(80), "1.33 hours"),
                (TimeSpan.FromMinutes(100), "1.67 hours"),
                (TimeSpan.FromDays(2) + TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(5), "48.50 hours")
            })
                Require(GitTimingFormatting.Elapsed(pr with { MergedAt = Opened + duration }) == expected,
                    "Elapsed PR time must use invariant total hours rounded to two decimal places: " + expected);
            Require(GitTimingFormatting.Elapsed(pr with { Status = "active", MergedAt = null }) == "N/A",
                "An unmerged PR must not acquire an elapsed duration.");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = originalCulture;
        }
    }

    private static object Pr(int id, string branch = "main", string status = "completed") => new
    {
        pullRequestId = id, repository = new { id = RepositoryId }, status, targetRefName = "refs/heads/" + branch,
        creationDate = Opened, closedDate = Merged
    };

    private static GitTimingRequest Request(string key = "main", string repository = "repo", string branch = "main",
        ImmutableArray<string>? ids = null) => new(new(key, "org", "project", repository, branch), ids ?? [Sha]);

    private static async Task AssociationsAsync()
    {
        var queries = 0;
        var details = 0;
        using var handler = new Handler(async message =>
        {
            var path = message.RequestUri!.AbsolutePath;
            Require(!message.RequestUri.Query.Contains("minTime") && !message.RequestUri.Query.Contains("maxTime"),
                "PR lifecycle lookup must not discard openings or merges outside the commit selection period.");
            if (path.EndsWith("/repositories/repo")) return Json(new { id = RepositoryId, name = "repo" });
            if (path.EndsWith("/pullrequests/17")) { details++; return Json(Pr(17)); }
            Require(path.EndsWith("/pullrequestquery") && message.Method == HttpMethod.Post,
                "Commit associations must use the documented batched lookup, not message parsing or PR-wide scans.");
            queries++;
            using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync());
            var inputs = body.RootElement.GetProperty("queries");
            Require(inputs.GetArrayLength() == 2 && inputs[0].GetProperty("type").GetString() == "commit"
                && inputs[1].GetProperty("type").GetString() == "lastMergeCommit",
                "Both ordinary commit and merge/squash-result associations are required.");
            var ids = inputs[0].GetProperty("items").EnumerateArray().Select(item => item.GetString()!).ToArray();
            Require(ids.Length <= 100, "PR queries must remain bounded.");
            var first = new Dictionary<string, object>();
            var second = new Dictionary<string, object>();
            if (ids.Contains(Sha))
            {
                first.Add(Sha, new object[] { new { pullRequestId = 17 }, Pr(18, "release"), Pr(19, status: "abandoned") });
                second.Add(Sha, new object[] { new { pullRequestId = 17 } });
            }
            return Json(new { results = new[] { first, second } });
        });
        using var client = new HttpClient(handler);
        var ids = Enumerable.Range(1, 201).Select(index => index.ToString("x40")).ToImmutableArray();
        var result = await new GitCommitTimingCollector(client, _ => Task.FromResult("fixture")).CollectAsync(
            [Request(ids: ids), Request("release", branch: "release")], CancellationToken.None);
        Require(queries == 3 && details == 1, "Overlapping branches must share batched queries and fetch missing PR detail once.");
        var main = result.Single(item => item.Source.Key == "main" && item.CommitId == Sha);
        Require(main.PullRequests.Select(pr => pr.Id).SequenceEqual(new[] { 17, 19 }), "Branch filtering or duplicate-PR removal failed.");
        var completed = main.PullRequests[0];
        Require(completed.OpenedAt.Offset == TimeSpan.Zero && completed.MergedAt!.Value.Offset == TimeSpan.Zero
            && completed.Elapsed == TimeSpan.FromDays(2) + TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(5),
            "PR elapsed time must use actual instants, including offsets, not commit dates.");
        Require(main.PullRequests[1].MergedAt is null && main.PullRequests[1].Elapsed is null,
            "An abandoned PR close time is not a merge time.");
        Require(result.Single(item => item.Source.Key == "release").PullRequests.Single().Id == 18,
            "Each selected target branch must retain its own timing.");
        Require(result.Count(item => item.PullRequests.IsEmpty) == 200,
            "Commits with a verified empty association must remain explicit.");
        Require(GitTimingFormatting.Elapsed(completed) == "48.50 hours", "Elapsed formatting must not wrap after 24 hours.");
    }

    private static async Task SourceAvailabilityAsync()
    {
        using var handler = new Handler(message => Task.FromResult(
            message.RequestUri!.AbsolutePath.EndsWith("/repositories/denied") ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : message.RequestUri.AbsolutePath.EndsWith("/repositories/repo") ? Json(new { id = RepositoryId, name = "repo" })
                : Json(new { results = new[] { new Dictionary<string, object>(), new() } })));
        using var client = new HttpClient(handler);
        var result = await new GitCommitTimingCollector(client, _ => Task.FromResult("fixture")).CollectAsync(
            [Request("denied", repository: "denied"), Request("available")], CancellationToken.None);
        Require(result.Length == 2 && result[0].UnavailableReason?.Contains("403") == true
            && result[1].UnavailableReason is null && result[1].RepositoryId == RepositoryId && result[1].PullRequests.IsEmpty,
            "One unavailable repository must not hide other results or become a false no-PR claim.");
    }

    private static async Task FailuresAsync()
    {
        foreach (var scenario in new[] { "partial", "missing-result", "unrelated-commit", "negative-duration", "wrong-repository", "budget", "forbidden" })
        {
            using var handler = new Handler(message =>
            {
                if (message.RequestUri!.AbsolutePath.EndsWith("/repositories/repo"))
                    return Task.FromResult(scenario == "forbidden" ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                        : Json(new { id = RepositoryId, name = "repo" }));
                object pr = scenario == "negative-duration"
                    ? new { pullRequestId = 17, repository = new { id = RepositoryId }, status = "completed",
                        targetRefName = "refs/heads/main", creationDate = Merged, closedDate = Opened }
                    : scenario == "wrong-repository"
                        ? new { pullRequestId = 17, repository = new { id = Guid.Empty.ToString() }, status = "completed",
                            targetRefName = "refs/heads/main", creationDate = Opened, closedDate = Merged }
                        : Pr(17);
                var entries = new Dictionary<string, object> { [scenario == "unrelated-commit" ? new string('f', 40) : Sha] = new[] { pr } };
                object payload = scenario == "partial" ? new { isPartial = true, results = new[] { entries, new() } }
                    : scenario == "missing-result" ? new { results = new[] { entries } }
                    : new { results = new[] { entries, new() } };
                return Task.FromResult(Json(payload));
            });
            using var client = new HttpClient(handler);
            var collector = new GitCommitTimingCollector(client, _ => Task.FromResult("fixture"),
                scenario == "budget" ? new AdoReportCollectionLimits { MaxResponseBytes = 16 } : null);
            ImmutableArray<GitCommitTiming> result = [];
            var failed = false;
            try
            {
                result = await collector.CollectAsync([Request()], CancellationToken.None);
            }
            catch (InvalidOperationException) when (scenario != "forbidden") { failed = true; }
            Require(scenario == "forbidden" ? result.Single().UnavailableReason is not null && result.Single().PullRequests.IsEmpty
                : failed, "Invalid timing must not become successful empty evidence: " + scenario);
        }
        using var never = new Handler(_ => throw new InvalidOperationException("Cancelled work performed HTTP."));
        using var neverClient = new HttpClient(never);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await new GitCommitTimingCollector(neverClient, _ => Task.FromResult("fixture")).CollectAsync([Request()], cancelled.Token);
            throw new InvalidOperationException("Expected cancellation.");
        }
        catch (OperationCanceledException) { }
    }

    private static async Task ReportsAsync()
    {
        var request = ExportIntegrationTests.Request(ExportIntegrationTests.PreparedComponent());
        foreach (var view in new[] { "details", "trends", "teams" })
        {
            var captured = request with
            {
                View = view,
                Roster = view == "teams" ? request.Roster : [],
                RosterParentIndices = view == "teams" ? request.RosterParentIndices : [],
                Manager = view == "teams" ? request.Manager : null
            };
            var snapshot = ExportIntegrationTests.Snapshot(captured, 3);
            var timingCollector = new FixtureCollector();
            var service = new ReportCollectionService(() => new SnapshotCollector(snapshot), () => throw new InvalidOperationException(),
                gitTiming: () => timingCollector);
            var enriched = await service.CollectAsync(snapshot.Request, null, CancellationToken.None);
            Require(enriched.Commits == snapshot.Commits && enriched.PullRequests == snapshot.PullRequests,
                "Timing enrichment must not change commit or PR completion totals.");
            var summary = HtmlSummaryReportWriter.Write(enriched, "details.html");
            var detail = HtmlDetailedReportWriter.Write(enriched);
            foreach (var html in new[] { summary, detail })
                Require(html.Contains("Opened (UTC)") && html.Contains("Merged (UTC)") && html.Contains("48.50 hours")
                    && !html.Contains("days.hours:minutes:seconds")
                    && html.Contains("no associated PR") && html.Contains("active")
                    && html.Contains("not active engineering time"), "Both reports must expose complete, honestly labeled timing: " + view);
            var unavailable = enriched with
            {
                CommitTimings = enriched.CommitTimings!.Value.SetItem(0,
                    enriched.CommitTimings.Value[0] with { PullRequests = [], UnavailableReason = "Fixture: HTTP 403" })
            };
            Require(HtmlSummaryReportWriter.Write(unavailable, "details.html").Contains("Unavailable - Fixture: HTTP 403")
                && HtmlDetailedReportWriter.Write(unavailable).Contains("Unavailable - Fixture: HTTP 403"),
                "Both downloaded files must disclose unavailable timing without inventing a duration.");
            try
            {
                ReportDocumentBuilder.Build(enriched with { CommitTimings = enriched.CommitTimings!.Value.RemoveAt(0) });
                throw new InvalidOperationException("Expected missing timing rejection.");
            }

            catch (InvalidOperationException exception) when (exception.Message.Contains("missing selected commits")) { }
        }
    }

    private static async Task InlineDetailsAsync()
    {
        var component = ExportIntegrationTests.PreparedComponent();
        var source = new Services.Analysis.AnalysisSource("msdata", "A365", "BBC-VHD", "master");
        var commit = new Models.CommitChanges.CommitValue
        {
            commitId = Sha, author = new() { name = "Example Contributor" }, committer = new() { name = "Example Contributor" },
            comment = "Merged PR 17: Example change"
        };
        var selection = new Services.Analysis.SelectionAnalysisResult(
            new("gitCommits", "details", "daily", DateTime.MinValue, DateTime.MaxValue, [source]),
            [], new() { [commit] = source }, null);
        var client = new SelectionAnalysisTests.FixtureClient();
        ExportIntegrationTests.Set(component, "SelectionAnalysis", new Services.Analysis.SelectionAnalysisService(client));
        ExportIntegrationTests.Set(component, "selectedView", "details");
        ExportIntegrationTests.Set(component, "displayedSelectionResult", selection);
        ExportIntegrationTests.Set(component, "commitCollection", selection.Commits);
        ExportIntegrationTests.Call(component, "BeginReportExportContext", 1);
        ExportIntegrationTests.Call(component, "CompleteReportExportContext", 1, true);
        var run = ExportIntegrationTests.Get(component, "displayedExportRun")!;
        var timing = (Components.GitCommitTimingState)run.GetType().GetProperty("CommitTiming")!.GetValue(run)!;
        var initial = await (Task<string>)ExportIntegrationTests.Call(component, "GetCodeContributionDetails", "Example Contributor")!;
        Require(initial.Contains("class='commit-pr-timing") && initial.Contains("Opened (UTC)")
            && initial.Contains("Loading..."), "Expanded commit entries must show timing fields even while timing is still loading.");
        var html = (Dictionary<string, string>)ExportIntegrationTests.Get(component, "contributorDetails")!;
        html["Example Contributor"] = initial;
        var pr = new GitPullRequestTiming(17, "refs/heads/master", "completed", Opened, Merged, "https://example.test/pr/17");
        var capturedSource = timing.Requests.Single().Source;
        var matching = new GitCommitTiming(capturedSource, "BBC-VHD", Sha, [pr]);
        timing.Results =
        [
            matching with { RepositoryId = "unrelated-repository", PullRequests = [pr with { Id = 999, MergedAt = Opened }] },
            matching
        ];
        ExportIntegrationTests.Call(component, "RefreshGitCommitTimingDetails", run, timing);
        var refreshed = html["Example Contributor"];
        Require(refreshed.Contains("Opened (UTC)") && refreshed.Contains("2026-07-08 19:00:00 UTC")
            && refreshed.Contains("Merged (UTC)") && refreshed.Contains("48.50 hours")
            && !refreshed.Contains("#999") && !refreshed.Contains("Loading..."),
            "Late timing must refresh the actual cached commit entry and must not match a same-SHA commit in another repository.");
        timing.Results = [matching with { PullRequests = [] }];
        ExportIntegrationTests.Call(component, "RefreshGitCommitTimingDetails", run, timing);
        Require(html["Example Contributor"].Contains("Opened (UTC):</strong> N/A")
            && html["Example Contributor"].Contains("no associated PR"), "Verified no-PR entries need explicit inline N/A fields.");
        timing.Error = "Fixture: timing failed <unsafe>";
        ExportIntegrationTests.Call(component, "RefreshGitCommitTimingDetails", run, timing);
        Require(html["Example Contributor"].Contains("Merged (UTC):</strong> Unavailable")
            && html["Example Contributor"].Contains("&lt;unsafe&gt;") && !html["Example Contributor"].Contains("<unsafe>"),
            "Timing failures must be encoded and explicit inside each commit entry.");
        Require(client.Calls.Count == 1, "Refreshing inline timing must not refetch commit/file details.");

        ExportIntegrationTests.Call(component, "BeginReportExportContext", 1);
        ExportIntegrationTests.Call(component, "CompleteReportExportContext", 1, true);
        var before = html["Example Contributor"];
        ExportIntegrationTests.Call(component, "OnGitCommitTimingChanged", timing);
        Require(html["Example Contributor"] == before, "A previous run's timing completion must not rewrite the displayed commit entries.");
    }

    private static void MemberTimingTables()
    {
        var component = ExportIntegrationTests.PreparedComponent();
        var source = new GitTimingSource("source", "org", "project", "repo", "main");
        var timing = new Components.GitCommitTimingState([]);
        var newer = new Models.GitCommit
        {
            Organization = "org", ProjectName = "project", RepositoryId = RepositoryId, CommitId = 3.ToString("x40"),
            CommitterDate = new(2026, 7, 10, 10, 0, 0), Comment = "Newer member commit"
        };
        var older = new Models.GitCommit
        {
            Organization = "org", ProjectName = "project", RepositoryId = RepositoryId, CommitId = 1.ToString("x40"),
            CommitterDate = new(2026, 7, 9, 10, 0, 0), Comment = "Older member commit"
        };
        var other = new Models.GitCommit
        {
            Organization = "org", ProjectName = "project", RepositoryId = RepositoryId, CommitId = 2.ToString("x40"),
            CommitterDate = new(2026, 7, 8, 10, 0, 0), Comment = "Other member commit"
        };
        var pr = new GitPullRequestTiming(17, "refs/heads/main", "completed", Opened, Merged, "https://example.test/pr/17");
        timing.Results =
        [
            new(source, RepositoryId, newer.CommitId!, [pr]),
            new(source, RepositoryId, older.CommitId!, [pr with { Id = 18 }]),
            new(source, RepositoryId, other.CommitId!, [pr with { Id = 999 }])
        ];
        var input = new Models.GitCommitCollection { Count = 2, Value = [newer, older] };
        var html = (string)ExportIntegrationTests.Call(component, "BuildCodeContributionDetails", "Member <A>", input, timing)!;
        Require(html.IndexOf("Older member commit", StringComparison.Ordinal) < html.IndexOf("Newer member commit", StringComparison.Ordinal)
            && ReferenceEquals(input.Value[0], newer), "Commit details must sort oldest-first without mutating the captured collection.");
        var table = html[html.IndexOf("<section class='member-git-timing", StringComparison.Ordinal)..];
        Require(table.Contains("Member &lt;A&gt;") && !table.Contains("#999") && !table.Contains(other.CommitId!)
            && table.IndexOf(older.CommitId!, StringComparison.Ordinal) < table.IndexOf(newer.CommitId!, StringComparison.Ordinal),
            "The member's table must be encoded, exclude other members, and follow the same chronological order.");
        var otherHtml = (string)ExportIntegrationTests.Call(component, "BuildCodeContributionDetails", "Member B",
            new Models.GitCommitCollection { Count = 1, Value = [other] }, timing)!;
        var otherTable = otherHtml[otherHtml.IndexOf("<section class='member-git-timing", StringComparison.Ordinal)..];
        Require(otherTable.Contains("#999") && !otherTable.Contains(older.CommitId!) && !otherTable.Contains(newer.CommitId!),
            "Each expanded member must receive only their own commit timing rows.");
    }

    private static void MemberDurationStatistics()
    {
        var component = ExportIntegrationTests.PreparedComponent();
        var source = new GitTimingSource("source", "org", "project", "repo", "main");
        var first = Commit(1);
        var second = Commit(2);
        var foreign = Commit(1, "other-repository");
        var outside = Commit(3);
        var pr = new GitPullRequestTiming(17, "refs/heads/main", "completed", Opened, Opened.AddHours(2), "https://example.test/pr/17");
        var zero = pr with { Id = 20, MergedAt = Opened };
        var active = pr with { Id = 21, Status = "active", MergedAt = null };
        var abandoned = pr with { Id = 22, Status = "abandoned", MergedAt = null };
        ImmutableArray<GitCommitTiming> complete =
        [
            new(source, RepositoryId, first.CommitId!, [pr, pr with { Id = 18, MergedAt = Opened.AddHours(4) }, zero, active, abandoned]),
            new(source, RepositoryId, second.CommitId!, [pr]),
            new(source with { Key = "overlap", Organization = "ORG" }, RepositoryId.ToUpperInvariant(), second.CommitId!, [pr]),
            new(source with { Repository = "other-repository" }, foreign.RepositoryId!, foreign.CommitId!, [pr with { MergedAt = Opened.AddHours(10) }]),
            new(source, RepositoryId, outside.CommitId!, [pr with { Id = 999, MergedAt = Opened.AddHours(100) }])
        ];
        var timing = new Components.GitCommitTimingState([]) { Results = complete };
        var members = new[] { first, second, foreign };
        var summary = Render(members, timing);
        Check(summary, "16.00 hours", "10.00 hours", "0.00 hours", "4.00 hours", "3.00 hours");
        Require(summary.Contains("Based on 4 distinct completed PRs") && !summary.Contains("text-warning"),
            "Statistics must count zero durations, deduplicate overlapping commit/branch associations, distinguish repositories, and exclude other members and unmerged PRs.");

        timing.Results = complete.SetItem(0, complete[0] with { PullRequests = complete[0].PullRequests.Remove(zero) });
        Check(Render(members, timing), "16.00 hours", "10.00 hours", "2.00 hours", "5.33 hours", "4.00 hours");

        timing.Results = complete.SetItem(4, complete[4] with { PullRequests = [], UnavailableReason = "HTTP 403" });
        summary = Render([.. members, outside], timing);
        Check(summary, "16.00 hours", "10.00 hours", "0.00 hours", "4.00 hours", "3.00 hours");
        Require(summary.Contains("Some PR timing is unavailable") && summary.Contains("known completed PR durations only"),
            "Partial timing must disclose that statistics cover only known completed PRs.");

        timing.Results =
        [
            complete[0] with { PullRequests = [pr] },
            complete[1] with { PullRequests = [pr with { MergedAt = Opened.AddHours(3) }] }
        ];
        Check(Render([first, second], timing), "Unavailable", "Unavailable", "Unavailable", "Unavailable", "Unavailable");

        var fraction = pr with { MergedAt = Opened.AddSeconds(14) };
        timing.Results = [complete[0] with { PullRequests = [fraction, fraction with { Id = 18 }] }];
        Check(Render([first], timing), "0.01 hours", "0.00 hours", "0.00 hours", "0.00 hours", "0.00 hours");

        foreach (var prs in new[] { ImmutableArray<GitPullRequestTiming>.Empty, ImmutableArray.Create(active, abandoned) })
        {
            timing.Results = [complete[0] with { PullRequests = prs }];
            summary = Render([first], timing);
            Check(summary, "N/A", "N/A", "N/A", "N/A", "N/A");
            Require(summary.Contains("Based on 0 distinct completed PRs"), "No completed PRs must not invent a zero-hour duration.");
        }
        timing.Results = [complete[0] with { PullRequests = [pr with { MergedAt = null }] }];
        Check(Render([first], timing), "Unavailable", "Unavailable", "Unavailable", "Unavailable", "Unavailable");
        timing.Results = [];
        Check(Render([first], timing), "Unavailable", "Unavailable", "Unavailable", "Unavailable", "Unavailable");
        timing.Results = null;
        Check(Render([first], timing), "Loading...", "Loading...", "Loading...", "Loading...", "Loading...");
        timing.Results = complete;
        timing.Error = "Collection failed";
        Check(Render([first], timing), "Unavailable", "Unavailable", "Unavailable", "Unavailable", "Unavailable");
        Check(Render([first], null), "Unavailable", "Unavailable", "Unavailable", "Unavailable", "Unavailable");

        Models.GitCommit Commit(int id, string repository = RepositoryId) => new()
        {
            Organization = source.Organization, ProjectName = source.Project, RepositoryId = repository,
            CommitId = id.ToString("x40"), CommitterDate = Opened.UtcDateTime
        };
        string Render(Models.GitCommit[] commits, Components.GitCommitTimingState? state)
        {
            var html = (string)ExportIntegrationTests.Call(component, "BuildCodeContributionDetails", "Member",
                new Models.GitCommitCollection { Count = commits.Length, Value = commits.ToList() }, state)!;
            var start = html.IndexOf("<div class='member-git-timing-statistics", StringComparison.Ordinal);
            Require(start >= 0, "The online member timing section must include duration statistics.");
            var explanation = html.IndexOf("<p class='small text-muted mb-0'>", start, StringComparison.Ordinal);
            return html[start..(html.IndexOf("</div>", explanation, StringComparison.Ordinal) + "</div>".Length)];
        }
        static void Check(string html, params string[] expected)
        {
            var labels = new[] { "Total duration", "Max duration", "Min duration", "Average duration", "Median duration" };
            for (var index = 0; index < labels.Length; index++)
                Require(html.Contains("<div><strong>" + labels[index] + ":</strong> " + expected[index] + "</div>"),
                    labels[index] + " must be " + expected[index] + ". Actual statistics: " + html);
        }
    }

    internal static void SeedInlineDetails(AnalysisOptions component)
    {
        var run = ExportIntegrationTests.Get(component, "displayedExportRun")!;
        var timing = (Components.GitCommitTimingState)run.GetType().GetProperty("CommitTiming")!.GetValue(run)!;
        var snapshot = ExportIntegrationTests.Snapshot(ExportIntegrationTests.Request(component), 3);
        var commits = new Models.GitCommitCollection
        {
            Count = 3,
            Value = snapshot.Commits.Select((commit, index) => new Models.GitCommit
            {
                Organization = commit.Organization, ProjectName = snapshot.Request.Sources[0].Project,
                RepositoryId = commit.RepositoryId, CommitId = commit.Id, Comment = commit.Message,
                AuthorName = commit.Author.Name, AuthorEmail = commit.Author.Email, AuthorDate = commit.AuthorDate.UtcDateTime,
                CommitterName = commit.Committer.Name, CommitterEmail = commit.Committer.Email, CommitterDate = commit.CommitterDate.UtcDateTime.AddHours(2 - index),
                AddedLines = commit.Added, DeletedLines = commit.Deleted,
                ChangedFilesCommitTypes = commit.Files.ToDictionary(file => file.Path, _ => Models.CommitChanges.CommitTypes.Edit),
                ChangedFilesAddedLineCounts = commit.Files.ToDictionary(file => file.Path, file => file.Added),
                ChangedFilesDeletedLineCounts = commit.Files.ToDictionary(file => file.Path, file => file.Deleted)
            }).ToList()
        };
        ExportIntegrationTests.Call(component, "RememberGitCommitDetails", run, 1, "Example Contributor", commits);
        ExportIntegrationTests.Call(component, "RefreshGitCommitTimingDetails", run, timing);
        ExportIntegrationTests.Set(component, "expandedRows", new HashSet<string> { "Example Contributor" });
    }

    internal static Task<ReportSnapshot> AddTimingAsync(ReportSnapshot snapshot, CancellationToken token) =>
        new ReportCollectionService(() => new SnapshotCollector(snapshot), () => throw new InvalidOperationException(),
            gitTiming: () => new FixtureCollector()).CollectAsync(snapshot.Request, null, token);

    private static void CapturedInputs()
    {
        var component = ExportIntegrationTests.PreparedComponent();
        ExportIntegrationTests.Set(component, "commitCollection", new Models.CommitChanges.CommitCollection
        {
            value = [new() { commitId = Sha }], count = 1
        });
        ExportIntegrationTests.Call(component, "BeginReportExportContext", 1);
        ExportIntegrationTests.Call(component, "CompleteReportExportContext", 1, true);
        var run = ExportIntegrationTests.Get(component, "displayedExportRun")!;
        var timing = (Components.GitCommitTimingState)run.GetType().GetProperty("CommitTiming")!.GetValue(run)!;
        ExportIntegrationTests.Set(component, "selectedGitCommitCombinations", new List<string> { "different" });
        ExportIntegrationTests.Set(component, "commitCollection", new Models.CommitChanges.CommitCollection { value = [], count = 0 });
        Require(timing.Requests.Single().CommitIds.Single() == Sha && timing.Requests.Single().Source.Repository == "BBC-VHD",
            "Form or collection edits must not relabel or redirect captured PR timing.");
        ExportIntegrationTests.Call(component, "HideReportExportContext", true);
        ExportIntegrationTests.Call(component, "RestoreReportExportContext", "teams:gitCommits");
        Require(ReferenceEquals(run, ExportIntegrationTests.Get(component, "displayedExportRun")),
            "Restored analysis must retain its timing state.");
    }

    internal sealed class FixtureCollector : IGitCommitTimingCollector
    {
        public async Task<ImmutableArray<GitCommitTiming>> CollectAsync(
            ImmutableArray<GitTimingRequest> requests, CancellationToken cancellationToken)
        {
            await Task.Delay(75, cancellationToken);
            return requests.SelectMany(request => request.CommitIds.Select(id =>
            {
                var branch = "refs/heads/" + request.Source.Branch;
                var completed = new GitPullRequestTiming(17, branch, "completed", Opened.ToUniversalTime(), Merged.ToUniversalTime(),
                    "https://example.test/pr/17");
                ImmutableArray<GitPullRequestTiming> prs = id.EndsWith("0")
                    ? [completed, completed with { Id = 18, Url = "https://example.test/pr/18" }]
                    : id.EndsWith("2") ? [completed with { Id = 19, Status = "active", MergedAt = null }] : [];
                return new GitCommitTiming(request.Source, "example-repository", id, prs);
            })).ToImmutableArray();
        }
    }

    private sealed class SnapshotCollector(ReportSnapshot snapshot) : IReportCollector
    {
        public Task<ReportSnapshot> CollectAsync(ReportRequest request, IProgress<string>? progress, CancellationToken cancellationToken)
            => Task.FromResult(snapshot);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
}
