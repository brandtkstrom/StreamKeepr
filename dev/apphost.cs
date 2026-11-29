// Dev-only Aspire AppHost for StreamKeepr. Never a production runtime: production runs from
// compose.yaml. It runs the web project locally so the Aspire dashboard can show its
// resource, health, console logs and restart. Start it with `aspire run` from this folder;
// see "Running under the Aspire AppHost" in the README.
//
// It is not part of StreamKeepr.sln and CI never builds it, so CI needs no Aspire CLI.
// It holds no secrets: in Development the app reads its own user secrets.

#:package Aspire.Hosting.AppHost@17.0.0
#:package Aspire.Hosting.Dotnet@17.0.0

var builder = DistributedApplication.CreateBuilder(args);

// AppHost:Environment picks the app environment (case-sensitive). Each maps to the app's
// launch profile for that environment in src/StreamKeepr/Properties/launchSettings.json,
// which supplies the URL.
const string EnvironmentSetting = "AppHost:Environment";
const string DefaultEnvironment = "Mock";
var launchProfiles = new Dictionary<string, string>(StringComparer.Ordinal)
{
    [DefaultEnvironment] = "Mock",
    ["Development"] = "http",
};

string environment = builder.Configuration[EnvironmentSetting] ?? DefaultEnvironment;
if (!launchProfiles.TryGetValue(environment, out string? launchProfile))
{
    Console.Error.WriteLine(
        $"Invalid {EnvironmentSetting} '{environment}'. Use one of: " +
        $"{string.Join(", ", launchProfiles.Keys)} (default {DefaultEnvironment}).");
    return 1;
}

// The resource name is also the OTEL_SERVICE_NAME the AppHost injects; keep it equal to the
// app's own service name (StreamKeeprTelemetry.ServiceName) so telemetry reads "streamkeepr".
builder.AddDotnetProject(
        "streamkeepr",
        Path.Combine("..", "src", "StreamKeepr", "StreamKeepr.csproj"),
        options => options.LaunchProfileName = launchProfile)
    // Set explicitly as well, so a renamed or edited launch profile cannot change it.
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", environment)
    // Telemetry is off by default in the app; turn it on so the dashboard gets traces,
    // metrics and logs over the OTLP endpoint the AppHost injects.
    .WithEnvironment("Telemetry__Enabled", "true")
    .WithHttpHealthCheck("/health/ready");

builder.Build().Run();
return 0;
