using System.Globalization;
using ProductivityInsights.Models.GitTiming;

namespace ProductivityInsights.Services.GitTiming;

public static class GitTimingFormatting
{
    public const string Explanation = "Opened and merged times are the associated pull request's creation and completion times. Elapsed PR time is wall-clock time in total hours, rounded to two decimal places, not active engineering time. Each matching target-branch PR is shown separately.";
    public static string Date(DateTimeOffset? value) =>
        value?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) ?? "N/A";
    public static string Elapsed(GitPullRequestTiming pr) =>
        pr.Elapsed is { } elapsed
            ? Hours(elapsed.TotalHours)
            : "N/A";
    public static string Hours(double value) => value.ToString("F2", CultureInfo.InvariantCulture) + " hours";
    public static string NoMatch(GitCommitTiming timing) => timing.UnavailableReason is null
        ? "N/A - no associated PR targeting this branch." : "Unavailable - " + timing.UnavailableReason;
}
