using ProductivityInsights.Utilities;

namespace ProductivityInsights.Services.GitTiming;

public static class GitTimingServiceRegistration
{
    public static IServiceCollection AddGitCommitTimings(this IServiceCollection services)
    {
        services.AddHttpClient("GitCommitTiming", client => client.Timeout = TimeSpan.FromMinutes(3));
        services.AddScoped<IGitCommitTimingCollector>(provider => new GitCommitTimingCollector(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("GitCommitTiming"),
            async token => (await UserToken.GetToken().WaitAsync(token)).Token));
        return services;
    }
}
