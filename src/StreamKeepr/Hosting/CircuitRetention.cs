using Microsoft.AspNetCore.Components.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;

namespace StreamKeepr.Hosting;

/// <summary>
/// Binds <c>Circuit:DisconnectedRetentionMinutes</c> and copies it into the framework's
/// <see cref="CircuitOptions.DisconnectedCircuitRetentionPeriod"/>.
/// </summary>
public static class CircuitRetention
{
    public static IServiceCollection AddStreamKeeprCircuitRetention(this IServiceCollection services)
    {
        services.AddOptions<CircuitRetentionOptions>()
            .BindConfiguration(CircuitRetentionOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<CircuitOptions>()
            .Configure<IOptions<CircuitRetentionOptions>>((circuit, retention) =>
                circuit.DisconnectedCircuitRetentionPeriod =
                    TimeSpan.FromMinutes(retention.Value.DisconnectedRetentionMinutes));

        return services;
    }
}
