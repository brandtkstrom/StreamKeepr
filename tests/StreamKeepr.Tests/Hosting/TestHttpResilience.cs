using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;

namespace StreamKeepr.Tests.Hosting;

/// <summary>
/// Keeps the app's real outbound resilience pipeline but removes its retry delays. Polly takes
/// its clock from DI, so a host that registers a <c>FakeTimeProvider</c> would otherwise wait
/// on a retry delay that never elapses.
/// </summary>
internal static class TestHttpResilience
{
    public static IServiceCollection WithoutRetryDelays(this IServiceCollection services) =>
        services.PostConfigureAll<HttpStandardResilienceOptions>(
            options => options.Retry.Delay = TimeSpan.Zero);
}
