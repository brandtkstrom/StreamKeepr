using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using StreamKeepr.Components;

namespace StreamKeepr.Tests.Ui;

/// <summary>
/// The seam's release path: an island that was never booted, or a circuit that is already gone,
/// must not turn a teardown into an interop call the renderer can fail on.
/// </summary>
public sealed class IslandSeamTests
{
    [Fact]
    public async Task A_dispose_without_a_boot_never_imports_the_registry()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.SetupModule(Islands.ModulePath);

        await Islands.DisposeAsync(context.JSInterop.JSRuntime, "shell", default(ElementReference));

        Assert.Empty(context.JSInterop.Invocations);
    }

    [Fact]
    public async Task A_dispose_after_a_boot_releases_the_island_once()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.SetupModule(Islands.ModulePath);

        await Islands.BootAsync(context.JSInterop.JSRuntime, "shell", default(ElementReference));
        await Islands.DisposeAsync(context.JSInterop.JSRuntime, "shell", default(ElementReference));

        // The registry is imported once for the circuit, then booted and released.
        Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "import");
        Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "boot");
        Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "dispose");
    }

    [Fact]
    public async Task A_dispose_after_a_disconnected_circuit_is_silent()
    {
        var runtime = new GoneRuntime();
        await Assert.ThrowsAsync<JSDisconnectedException>(async () =>
            await Islands.BootAsync(runtime, "shell", default(ElementReference)));

        await Islands.DisposeAsync(runtime, "shell", default(ElementReference));
    }

    /// <summary>A circuit that has already disconnected: every interop call fails.</summary>
    private sealed class GoneRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            throw new JSDisconnectedException("the circuit is gone");

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken,
            object?[]? args) => throw new JSDisconnectedException("the circuit is gone");
    }
}
