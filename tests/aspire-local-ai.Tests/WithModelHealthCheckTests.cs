using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace AspireLocalAI.Tests;

public class WithModelHealthCheckTests
{
    [Fact]
    public void WithModelHealthCheck_CalledTwice_RegistersOneHealthCheck()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var ollama = appBuilder.AddOllama("ollama")
            .WithModelHealthCheck()
            .WithModelHealthCheck();

        var registrations = GetRegistrations(appBuilder);

        Assert.Single(registrations, r => r.Name == "ollama_model_check");
        Assert.Single(ollama.Resource.Annotations.OfType<HealthCheckAnnotation>());
    }

    [Fact]
    public void WithModelHealthCheck_TwoDifferentResources_RegistersDistinctKeys()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        appBuilder.AddOllama("ollama-a").WithModelHealthCheck();
        appBuilder.AddOllama("ollama-b").WithModelHealthCheck();

        var keys = GetRegistrations(appBuilder).Select(r => r.Name).ToList();

        Assert.Equal(2, keys.Count);
        Assert.Contains("ollama-a_model_check", keys);
        Assert.Contains("ollama-b_model_check", keys);
        Assert.Equal(keys.Distinct().Count(), keys.Count);
    }

    [Fact]
    public void WithModelHealthCheck_ZeroTimeout_ThrowsBeforeRegistering()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var ollama = appBuilder.AddOllama("ollama");
        var options = new LocalAIHealthCheckOptions { Timeout = TimeSpan.Zero };

        Assert.Throws<ArgumentOutOfRangeException>(() => ollama.WithModelHealthCheck(options));

        Assert.Empty(GetRegistrations(appBuilder));
        Assert.Empty(ollama.Resource.Annotations.OfType<HealthCheckAnnotation>());
    }

    private static IReadOnlyList<HealthCheckRegistration> GetRegistrations(IDistributedApplicationBuilder appBuilder)
    {
        using var provider = appBuilder.Services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.ToList();
    }
}
