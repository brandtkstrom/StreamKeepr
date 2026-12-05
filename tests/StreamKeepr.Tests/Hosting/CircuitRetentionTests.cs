using System.Globalization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;

namespace StreamKeepr.Tests.Hosting;

/// <summary>
/// Circuit:DisconnectedRetentionMinutes keeps a phone's circuit across a long lock
/// (docs/research/background-playback-on-lock.md §6.2–6.3, #441).
/// </summary>
public sealed class CircuitRetentionTests
{
    [Fact]
    public void Without_configuration_a_disconnected_circuit_is_kept_for_an_hour()
    {
        using var factory = new StreamKeeprAppFactory();

        Assert.Equal(60, factory.Services.GetRequiredService<IOptions<CircuitRetentionOptions>>()
            .Value.DisconnectedRetentionMinutes);
        Assert.Equal(TimeSpan.FromMinutes(60), factory.Services.GetRequiredService<IOptions<CircuitOptions>>()
            .Value.DisconnectedCircuitRetentionPeriod);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(1440)]
    public void The_configured_minutes_become_the_circuit_retention_period(int minutes)
    {
        using var factory = new StreamKeeprAppFactory(new Dictionary<string, string?>
        {
            ["Circuit:DisconnectedRetentionMinutes"] = minutes.ToString(CultureInfo.InvariantCulture),
        });

        Assert.Equal(TimeSpan.FromMinutes(minutes), factory.Services.GetRequiredService<IOptions<CircuitOptions>>()
            .Value.DisconnectedCircuitRetentionPeriod);
    }
}
