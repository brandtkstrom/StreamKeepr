using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using StreamKeepr.Components.Features.Player;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

/// <summary>The title-row viewer chip's dynamic value island (design system: RecordingDetails, Viewers).</summary>
public sealed class ViewerCountValueTests
{
    private const string Module = "./Components/Features/Player/ViewerCountValue.razor.js";
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Renders_the_value_hooks_and_the_chip_ids_once()
    {
        using BunitContext context = CreateContext(out _);

        IRenderedComponent<ViewerCountValue> cut = context.Render<ViewerCountValue>(p => p
            .Add(component => component.Recording, Recording("r1")));

        Assert.Single(cut.FindAll("[data-sk='viewer-count-value']"));
        Assert.Single(cut.FindAll("[data-sk='viewer-count-at']"));
        Assert.Single(cut.FindAll("[data-sk='viewer-estimate-mark']"));
        Assert.Single(cut.FindAll("[data-sk='viewer-estimate-text']"));
        Assert.Equal("sk-viewers-count-value", cut.Find("[data-sk='viewer-count-value']").Id);
        Assert.Equal("sk-viewers-count-at", cut.Find("[data-sk='viewer-count-at']").Id);
        Assert.Equal("sk-viewers-estimate", cut.Find("[data-sk='viewer-estimate-text']").Id);
        Assert.Equal("—", cut.Find("[data-sk='viewer-count-value']").TextContent);
    }

    [Fact]
    public void Passes_a_recording_change_to_the_module_without_re_rendering()
    {
        using BunitContext context = CreateContext(out BunitJSModuleInterop module);
        IRenderedComponent<ViewerCountValue> cut = context.Render<ViewerCountValue>(p => p
            .Add(component => component.Recording, Recording("r1")));

        cut.WaitForAssertion(() => Assert.Contains(module.Invocations, call => call.Identifier == "init"));
        JSRuntimeInvocation init = Assert.Single(module.Invocations, call => call.Identifier == "init");
        Assert.Equal("r1", Payload(init.Arguments[1]).GetProperty("recordingId").GetString());

        cut.Render(p => p.Add(component => component.Recording, Recording("r2")));

        cut.WaitForAssertion(() => Assert.Contains(module.Invocations, call => call.Identifier == "update"));
        JSRuntimeInvocation update = Assert.Single(module.Invocations, call => call.Identifier == "update");
        Assert.Equal("r2", Payload(update.Arguments[1]).GetProperty("recordingId").GetString());
        Assert.Single(module.Invocations, call => call.Identifier == "init");
    }

    [Fact]
    public async Task Disposes_the_module()
    {
        using BunitContext context = CreateContext(out BunitJSModuleInterop module);
        IRenderedComponent<ViewerCountValue> cut = context.Render<ViewerCountValue>(p => p
            .Add(component => component.Recording, Recording("r1")));

        cut.WaitForAssertion(() => Assert.Contains(module.Invocations, call => call.Identifier == "init"));
        await cut.Instance.DisposeAsync();

        Assert.Contains(module.Invocations, call => call.Identifier == "dispose");
    }

    private static JsonElement Payload(object? argument) =>
        JsonSerializer.SerializeToElement(argument, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static BunitContext CreateContext(out BunitJSModuleInterop module)
    {
        var context = new BunitContext();
        context.Services.AddLogging();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        module = context.JSInterop.SetupModule(Module);
        module.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static RecordingView Recording(string id) =>
        new(id, "ann", $"Title {id}", "Food", Now.AddHours(-2), Now.AddHours(-1), 3600,
            RecordingState.Saved, 8, 1, 1024, null, $"/media/ann/{id}/index.m3u8",
            null, []);
}
