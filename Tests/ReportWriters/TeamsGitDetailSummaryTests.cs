using System.Collections.Immutable;
using System.Xml.Linq;
using ProductivityInsights.Models.GitTiming;
using ProductivityInsights.Models.Reports;
using ProductivityInsights.Services.Reports;

namespace ProductivityInsights.ReportTests.ReportWriters;

public static class TeamsGitDetailSummaryTests
{
    public static void Run()
    {
        var baseline = ExportIntegrationTests.Snapshot(ExportIntegrationTests.Request(ExportIntegrationTests.PreparedComponent()), 3);
        var mainSource = baseline.Request.Sources[0];
        var overlap = mainSource with { Key = "overlap" };
        var otherSource = mainSource with { Key = "other", Scope = "Other <repository> & code" };
        var manager = baseline.Request.Roster[0];
        var idle = new ReportIdentity("Idle <member> & peer", "idle@example.test", "idle");
        var commits = baseline.Commits.SetItem(2, baseline.Commits[2] with
        {
            SourceKey = otherSource.Key, RepositoryId = "other-repository"
        }).Add(baseline.Commits[0] with { SourceKey = overlap.Key })
            .Add(baseline.Commits[0] with { Id = new string('f', 40), Author = manager, Committer = manager });
        var snapshot = baseline with
        {
            Request = baseline.Request with
            {
                Sources = [mainSource, overlap, otherSource],
                Roster = baseline.Request.Roster.Add(idle),
                RosterParentIndices = [null, 0, 0]
            },
            Commits = commits
        };
        var opened = baseline.AsOf.AddDays(-4);
        GitPullRequestTiming Pr(int id, double hours) => new(id, "refs/heads/" + mainSource.Branch, "completed",
            opened, opened.AddHours(hours), "https://example.test/pr/" + id);
        var sources = snapshot.Request.Sources.ToDictionary(source => source.Key);
        var timings = commits.Select(commit =>
        {
            var source = sources[commit.SourceKey];
            ImmutableArray<GitPullRequestTiming> prs = commit.RepositoryId == "other-repository" ? [Pr(17, 10)]
                : commit.Id == new string('f', 40) ? [Pr(99, 100)]
                : commit.Id == baseline.Commits[0].Id
                    ? [Pr(17, 2), Pr(18, 4), Pr(20, 0), Pr(21, 0) with { Status = "active", MergedAt = null },
                        Pr(22, 0) with { Status = "abandoned", MergedAt = null }]
                    : [Pr(17, 2)];
            return new GitCommitTiming(new(source.Key, source.Organization, source.Project, source.Scope, source.Branch!),
                commit.RepositoryId, commit.Id, prs);
        }).ToImmutableArray();
        snapshot = snapshot with { CommitTimings = timings };

        var document = ReportDocumentBuilder.Build(snapshot);
        var html = HtmlDetailedReportWriter.Write(document);
        var main = MainElement(html);
        CheckFileTotals(main, "0", "0", "48");
        var timingTable = TimingTable(main);
        var commitSummaryHeading = main.Elements("h2").Single(element => element.Value.Contains("TEAM CODE COMMIT SUMMARY (", StringComparison.Ordinal));
        var timingHeading = timingTable.Parent!.PreviousNode as XElement;
        Require(timingHeading is not null && timingHeading.Attribute("class")?.Value == commitSummaryHeading.Attribute("class")?.Value
            && timingTable.Parent.Attribute("class")?.Value == commitSummaryHeading.ElementsAfterSelf().First().Attribute("class")?.Value
            && commitSummaryHeading.ElementsAfterSelf().Skip(1).First() == timingHeading,
            "Timing statistics must follow the overall commit summary with the same section heading and scrollable table format.");
        Require(timingTable.Element("thead")!.Element("tr")!.Elements("th").Select(cell => cell.Value).SequenceEqual(
            ["\U0001F464 Team Member", "\U0001F500 PRs Timed", "Total duration", "Max duration", "Min duration", "Average duration", "Median duration"]),
            "The member timing table must label its completed-PR count and five duration measures, without a Coverage column.");
        Require(timingTable.Element("tbody")!.Elements("tr").Select(row => row.Element("td")!.Value).SequenceEqual(
            commitSummaryHeading.ElementsAfterSelf().First().Element("table")!.Element("tbody")!.Elements("tr").Select(row => row.Element("td")!.Value)),
            "Member identities and ordering must match the existing overall commit summary.");
        CheckTimingRow(main, "Example Contributor", "4", "16.00 hours", "10.00 hours", "0.00 hours", "4.00 hours", "3.00 hours");
        CheckTimingRow(main, manager.DisplayName, "1", "100.00 hours", "100.00 hours", "100.00 hours", "100.00 hours", "100.00 hours");
        CheckTimingRow(main, idle.DisplayName, "0", "N/A", "N/A", "N/A", "N/A", "N/A");
        var member = Summary(main, "Example Contributor");
        Check(member, "16.00 hours", "10.00 hours", "0.00 hours", "4.00 hours", "3.00 hours");
        Require(member.Value.Contains("Based on 4 distinct completed PRs")
            && !member.Value.Contains("unavailable"), "Count distinct source-qualified completed PRs, including zero duration, but not unmerged PRs.");
        var notes = Notes(member);
        Require(notes.Elements("div").Count() == 2 && notes.Value.Contains("Based on 4 distinct completed PRs")
            && notes.Value.Contains("Total duration is the sum of elapsed times")
            && !notes.Descendants("span").Any(element => Class(element, "report-label")),
            "Only PR calculation notes, not the summary metrics, belong in the smaller-text block.");
        Require(Fields(member)["Total Commits:"] == "3" && Fields(member)["Total Lines Added:"] == "+234"
            && Fields(member)["Total Lines Deleted:"] == "-36" && Fields(member)["Total Files Changed:"] == "36",
            "Member contribution totals must match the existing deduplicated report counts.");
        Check(Summary(main, manager.DisplayName), "100.00 hours", "100.00 hours", "100.00 hours", "100.00 hours", "100.00 hours");
        Check(Summary(main, idle.DisplayName), "N/A", "N/A", "N/A", "N/A", "N/A");
        Require(Fields(Summary(main, idle.DisplayName))["Total Commits:"] == "0",
            "Zero-commit members need an explicit summary, not fabricated PR durations.");

        var people = main.Descendants("details").Where(element => Class(element, "report-person-details")).ToArray();
        Require(people.Length == 3 && main.Descendants("section").Count(element => Class(element, "report-git-repository")) == 3,
            "Each member and source-qualified repository must retain a separate recorded section.");
        foreach (var person in people)
        {
            var content = person.Elements("div").Single(element => Class(element, "report-person-content"));
            Require(Class(content.Elements().First(), "report-git-member-summary"),
                "A member's summary must precede that member's repositories.");
            var repositories = content.Elements("section").Where(element => Class(element, "report-git-repository")).ToArray();
            Require(repositories.Sum(repository => repository.Elements("details").Count()) == person.Descendants("details").Count(),
                "Each PR/commit fold must be inside its own repository, never outside or nested under another PR.");
        }
        Require(main.Descendants("a").Where(link => Class(link, "report-member-link"))
            .All(link => main.Descendants().Count(element => (string?)element.Attribute("id") == ((string)link.Attribute("href")!)[1..]) == 1),
            "Every captured member link must keep its unique destination.");
        Require(!main.Descendants("repository").Any() && !main.Descendants("member").Any(),
            "Captured member and repository names must remain encoded text.");
        using var stream = new StringWriter();
        HtmlDetailedReportWriter.WriteTo(document, stream);
        Require(stream.ToString() == html, "Streamed and buffered detailed HTML must preserve identical grouping and summaries.");

        var odd = snapshot with
        {
            CommitTimings = timings.Select(timing => timing with
                { PullRequests = timing.PullRequests.Where(pr => pr.Id != 20).ToImmutableArray() }).ToImmutableArray()
        };
        Check(Summary(MainElement(HtmlDetailedReportWriter.Write(odd)), "Example Contributor"),
            "16.00 hours", "10.00 hours", "2.00 hours", "5.33 hours", "4.00 hours");
        var secondIndex = Array.FindIndex(timings.ToArray(), timing => timing.CommitId == baseline.Commits[1].Id);
        var partial = snapshot with
        {
            CommitTimings = timings.SetItem(secondIndex, timings[secondIndex] with { PullRequests = [], UnavailableReason = "HTTP 403" })
        };
        var partialMain = MainElement(HtmlDetailedReportWriter.Write(partial));
        member = Summary(partialMain, "Example Contributor");
        CheckTimingRow(partialMain, "Example Contributor", "4", "16.00 hours", "10.00 hours", "0.00 hours", "4.00 hours", "3.00 hours");
        Check(member, "16.00 hours", "10.00 hours", "0.00 hours", "4.00 hours", "3.00 hours");
        Require(member.Value.Contains("known completed PR durations only"), "Unavailable timing must disclose partial statistical coverage.");
        Require(Notes(member).Value.Contains("Some PR timing or source data is unavailable or inconsistent."),
            "Timing-availability warnings must share the smaller explanatory-note style.");
        var partialSources = snapshot with
        {
            Commits = snapshot.Commits.Where(commit => commit.SourceKey != otherSource.Key).ToImmutableArray(),
            CommitTimings = timings.Where(timing => timing.Source.Key != otherSource.Key).ToImmutableArray(),
            SkippedSources = [new(otherSource.Key, "HTTP 403")]
        };
        var partialSourcesMain = MainElement(HtmlDetailedReportWriter.Write(partialSources));
        member = Summary(partialSourcesMain, "Example Contributor");
        CheckFileTotals(partialSourcesMain, "0", "0", "36");
        CheckTimingRow(partialSourcesMain, "Example Contributor", "3", "6.00 hours", "4.00 hours", "0.00 hours", "2.00 hours", "2.00 hours");
        CheckTimingRow(partialSourcesMain, idle.DisplayName, "Unavailable", "Unavailable", "Unavailable", "Unavailable", "Unavailable", "Unavailable");
        Check(member, "6.00 hours", "4.00 hours", "0.00 hours", "2.00 hours", "2.00 hours");
        Require(Notes(member).Elements("div").Count() == 4
            && Notes(member).Value.Contains("Contribution counts cover collected commits only. Activity from skipped sources is unavailable, not zero."),
            "All four calculation and availability notes must remain together without losing the collected-count disclosure.");
        var conflict = snapshot with
        {
            CommitTimings = timings.SetItem(secondIndex, timings[secondIndex] with { PullRequests = [Pr(17, 3)] })
        };
        var conflictMain = MainElement(HtmlDetailedReportWriter.Write(conflict));
        member = Summary(conflictMain, "Example Contributor");
        CheckTimingRow(conflictMain, "Example Contributor", "3", "14.00 hours", "10.00 hours", "0.00 hours", "4.67 hours", "4.00 hours");
        Check(member, "14.00 hours", "10.00 hours", "0.00 hours", "4.67 hours", "4.00 hours");
        Require(member.Value.Contains("inconsistent"), "Conflicting copies must not arbitrarily choose one PR duration.");
        var missingMain = MainElement(HtmlDetailedReportWriter.Write(snapshot with { CommitTimings = null }));
        CheckTimingRow(missingMain, "Example Contributor", "Unavailable", "Unavailable", "Unavailable", "Unavailable", "Unavailable", "Unavailable");
        Check(Summary(missingMain, "Example Contributor"),
            "Unavailable", "Unavailable", "Unavailable", "Unavailable", "Unavailable");
        Check(Summary(MainElement(HtmlDetailedReportWriter.Write(snapshot with
        {
            CommitTimings = timings.Select(timing => timing with { PullRequests = [] }).ToImmutableArray()
        })), "Example Contributor"), "N/A", "N/A", "N/A", "N/A", "N/A");
        var skipped = snapshot with
        {
            Commits = [], PullRequests = [], CommitTimings = [],
            SkippedSources = snapshot.Request.Sources.Select(source => new ReportSkippedSource(source.Key, "HTTP 404")).ToImmutableArray()
        };
        var skippedMain = MainElement(HtmlDetailedReportWriter.Write(skipped));
        member = Summary(skippedMain, "Example Contributor");
        foreach (var identity in skipped.Request.Roster)
            CheckTimingRow(skippedMain, identity.DisplayName, "Unavailable", "Unavailable", "Unavailable", "Unavailable", "Unavailable", "Unavailable");
        Require(Fields(member)["Total Commits:"] == "Unavailable", "Skipped sources must not become zero-activity summaries.");
        Check(member, "Unavailable", "Unavailable", "Unavailable", "Unavailable", "Unavailable");
        Require(skippedMain.Elements("h2").Single(element => element.Value == "Distinct Git totals")
            .ElementsAfterSelf().First().Name == "p", "Unavailable sources must retain an explicit totals disclosure, not zero file counts.");
        CheckFileTotals(MainElement(HtmlDetailedReportWriter.Write(snapshot with { Commits = [], PullRequests = [], CommitTimings = [] })),
            "0", "0", "0");

        foreach (var view in new[] { "details", "trends" })
        {
            var otherHtml = HtmlDetailedReportWriter.Write(snapshot with { Request = snapshot.Request with { View = view, RosterParentIndices = [] } });
            Require(!otherHtml
                .Contains("report-git-member-summary", StringComparison.Ordinal),
                "Other views must not acquire Teams-only layout or summaries.");
            Require(!GitTotals(MainElement(otherHtml)).ContainsKey("Files added:"),
                "Other views must retain their existing distinct totals format.");
            Require(!otherHtml.Contains("TEAM CODE COMMIT TIME STATISTICS", StringComparison.Ordinal),
                "Other views must not acquire the Teams timing summary table.");
        }
        Require(!MarkdownReportWriter.Write(snapshot).Contains("TEAM CODE COMMIT TIME STATISTICS", StringComparison.Ordinal)
            && !HtmlSummaryReportWriter.Write(snapshot, "report_Detailed.html").Contains("TEAM CODE COMMIT TIME STATISTICS", StringComparison.Ordinal),
            "Legacy Markdown and summary HTML must retain their existing layouts.");
        Require(!MarkdownReportWriter.Write(snapshot).Contains("Summary for ", StringComparison.Ordinal)
            && !MarkdownReportWriter.Write(snapshot).Contains("- **Files added:**", StringComparison.Ordinal)
            && !HtmlSummaryReportWriter.Write(snapshot, "report_Detailed.html").Contains("report-git-member-summary", StringComparison.Ordinal),
            "Legacy Markdown and summary HTML must not acquire the new member summaries.");

        var changed = baseline.Commits[0] with
        {
            Files =
            [
                new("/added.cs", "add", 200, 0), new("/deleted.cs", "delete", 0, 500),
                new("/edited.cs", "edit", 1, 1), new("/renamed.cs", "targetRename", 0, 0),
                new("/previous.cs", "sourceRename", 0, 0)
            ]
        };
        var fileCounts = snapshot with
        {
            Commits = [changed, changed with { SourceKey = overlap.Key }], PullRequests = [], CommitTimings = null
        };
        var heading = Summary(MainElement(HtmlDetailedReportWriter.Write(fileCounts)), "Example Contributor")
            .Ancestors("details").Single().Element("summary")!.Value.Trim();
        CheckFileTotals(MainElement(HtmlDetailedReportWriter.Write(fileCounts)), "1", "1", "2");
        Require(heading.EndsWith(": 1 commit (+1/-1/2 files)", StringComparison.Ordinal),
            "Headings must use added/deleted/edited file counts, not line totals or all changed files, and must deduplicate overlapping sources and split renames.");
        fileCounts = fileCounts with
        {
            Commits = fileCounts.Commits.Add(changed with { SourceKey = otherSource.Key, RepositoryId = "other-repository" })
        };
        heading = Summary(MainElement(HtmlDetailedReportWriter.Write(fileCounts)), "Example Contributor")
            .Ancestors("details").Single().Element("summary")!.Value.Trim();
        CheckFileTotals(MainElement(HtmlDetailedReportWriter.Write(fileCounts)), "2", "2", "4");
        Require(heading.EndsWith(": 2 commits (+2/-2/4 files)", StringComparison.Ordinal),
            "File counts must retain distinct same-SHA commits in different repositories.");
    }

    private static XElement MainElement(string html) => XElement.Parse(
        html[html.IndexOf("<main>", StringComparison.Ordinal)..(html.IndexOf("</main>", StringComparison.Ordinal) + "</main>".Length)]);

    private static XElement TimingTable(XElement main) => main.Elements("h2")
        .Single(element => element.Value.Contains("TEAM CODE COMMIT TIME STATISTICS", StringComparison.Ordinal))
        .ElementsAfterSelf().First().Element("table")!;

    private static void CheckTimingRow(XElement main, string name, string count, params string[] durations)
    {
        var cells = TimingTable(main).Element("tbody")!.Elements("tr").Select(row => row.Elements("td").Select(cell => cell.Value).ToArray())
            .Single(row => row[0] == name);
        Require(cells.SequenceEqual([name, count, .. durations]),
            "Timing row for " + name + " must preserve source-qualified member statistics and unavailable values: " + string.Join(" / ", cells));
    }

    private static Dictionary<string, string> GitTotals(XElement main) => main.Elements("h2")
        .Single(element => element.Value == "Distinct Git totals").ElementsAfterSelf().First().Elements("li")
        .ToDictionary(item => item.Element("strong")!.Value, item => item.Value[(item.Value.IndexOf(':') + 1)..].Trim());

    private static void CheckFileTotals(XElement main, string added, string deleted, string edited)
    {
        var totals = GitTotals(main);
        Require(totals.GetValueOrDefault("Files added:") == added && totals.GetValueOrDefault("Files deleted:") == deleted
            && totals.GetValueOrDefault("Files edited:") == edited,
            "Distinct file totals must cover all members, deduplicate overlapping sources and retain separate repositories.");
    }

    private static XElement Summary(XElement main, string name) => main.Descendants("section")
        .Single(element => Class(element, "report-git-member-summary")
            && element.Value.TrimStart().StartsWith("\U0001F4CA Summary for " + name, StringComparison.Ordinal));

    private static XElement Notes(XElement summary) => summary.Elements("div").Single(element => Class(element, "report-git-summary-notes"));

    private static Dictionary<string, string> Fields(XElement summary) => summary.Descendants("div")
        .Where(element => Class(element, "report-line") && element.Elements("span").Any(span => Class(span, "report-label")))
        .ToDictionary(element => element.Elements("span").Single(span => Class(span, "report-label")).Value,
            element => element.Value[(element.Value.IndexOf(':') + 1)..].Trim(), StringComparer.Ordinal);

    private static void Check(XElement summary, params string[] values)
    {
        var fields = Fields(summary);
        var labels = new[] { "Total duration:", "Max duration:", "Min duration:", "Average duration:", "Median duration:" };
        for (var index = 0; index < labels.Length; index++)
            Require(fields.GetValueOrDefault(labels[index]) == values[index], labels[index] + " must be " + values[index]);
    }

    private static bool Class(XElement element, string name) => ((string?)element.Attribute("class"))?.Split(' ').Contains(name) == true;
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Teams Git detail summaries: " + message);
    }
}
