using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Infrastructure;
using MudBlazor;
using MudBlazor.Services;
using StreamKeepr.Configuration;
using StreamKeepr.Components.Features.Chat;
using StreamKeepr.Components.Features.Library;
using StreamKeepr.Components.Features.Player;
using StreamKeepr.Components.Features.Settings;
using StreamKeepr.Components.Layout;
using StreamKeepr.Infrastructure.Emotes;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Tests.Emotes;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

/// <summary>
/// A component can be removed while its island's boot still waits on the registry import: a phone's
/// first breakpoint report swaps the watch page's desktop tree for the compact one. The boot then
/// resumes with a disposed <see cref="DotNetObjectReference"/>, which must not end the circuit.
/// </summary>
public sealed class IslandBootRaceTests
{
    [Fact]
    public async Task A_chart_replaced_while_the_registry_is_importing_does_not_fault_the_circuit()
    {
        await using BunitContext context = CreateContext(out HeldImportRuntime runtime);
        IRenderedComponent<ViewersPanel> cut = context.Render<ViewersPanel>(p => p
            .Add(c => c.Recording, Recording())
            .Add(c => c.Tab, false));
        cut.Render(p => p.Add(c => c.Tab, true));

        await cut.InvokeAsync(runtime.CompleteImport);

        await AssertNoFaultAsync(context);
        // Only the chart still on the page boots.
        Assert.Equal(1, runtime.Boots);
    }

    /// <summary>Every component that hands its island a reference to itself.</summary>
    [Theory]
    [InlineData(typeof(AppShell))]
    [InlineData(typeof(ChatPane))]
    [InlineData(typeof(SearchField))]
    [InlineData(typeof(SettingsExit))]
    [InlineData(typeof(StatsPanel))]
    [InlineData(typeof(VideoPlayer))]
    [InlineData(typeof(ViewerChart))]
    public async Task A_component_removed_while_the_registry_is_importing_does_not_fault_the_circuit(Type component)
    {
        await using BunitContext context = CreateContext(out HeldImportRuntime runtime);
        context.Render<MudPopoverProvider>();
        IRenderedComponent<Removable> cut = context.Render<Removable>(p => p.Add(c => c.Component, component));
        Assert.True(runtime.ImportPending, "the boot is waiting on the import");
        cut.Render(p => p.Add(c => c.Component, null));

        await cut.InvokeAsync(runtime.CompleteImport);

        await AssertNoFaultAsync(context);
    }

    private static async Task AssertNoFaultAsync(BunitContext context)
    {
        // The seam resumes off the renderer's context, so a fault can land just after the import.
        Task<Exception> fault = context.Renderer.UnhandledException;
        if (await Task.WhenAny(fault, Task.Delay(TimeSpan.FromMilliseconds(250))) == fault)
            Assert.Fail((await fault).ToString());
    }

    private static BunitContext CreateContext(out HeldImportRuntime runtime)
    {
        var context = new BunitContext();
        runtime = new HeldImportRuntime();
        context.Services.AddStreamKeeprMudServices();
        context.Services.AddLogging();
        context.Services.AddSingleton<IJSRuntime>(runtime);
        context.Services.AddSingleton<IBrowserViewportService>(new TestBrowserViewport());
        context.Services.AddSingleton(Options.Create(new LinksOptions
        {
            GitHub = "https://github.com/example/streamkeepr",
            Twitch = "https://twitch.example/",
        }));
        context.Services.AddSingleton<IClientStateStore>(new TestClientStateStore());
        context.Services.AddScoped<UiPreferences>();
        context.Services.AddScoped<ViewerPanelState>();
        context.Services.AddScoped<ViewerClock>();
        context.Services.AddScoped<PlayerBridge>();
        context.Services.AddSingleton(TimeProvider.System);
        context.Services.AddSingleton<IViewingStore>(new TestViewingStore());
        context.Services.AddScoped<CurrentViewer>();
        context.Services.AddSingleton<IRecordingAdmin>(new TestRecordingAdmin());
        context.Services.AddSingleton<IAudioOnlyAvailability>(new TestAudioOnlyAvailability());
        context.Services.AddSingleton<IEmoteProviderSettings>(new FakeEmoteProviderSettings());
        context.Services.AddScoped<IEmoteSettingsView, EmoteSettingsView>();
        context.AddAuthorization().SetNotAuthorized();
        return context;
    }

    /// <summary>Renders one component until its type is cleared, which removes it.</summary>
    private sealed class Removable : ComponentBase
    {
        [Parameter] public Type? Component { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (Component is null)
                return;

            builder.OpenComponent(0, Component);
            if (Component.GetProperty("Recording") is not null)
                builder.AddComponentParameter(1, "Recording", Recording());
            builder.CloseComponent();
        }
    }

    private static RecordingView Recording()
    {
        DateTimeOffset now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
        return new("r1", "ann", "Title", "Food", now.AddHours(-2), now.AddHours(-1), 3600,
            RecordingState.Saved, 8, 1, 1024, null, "/media/ann/r1/index.m3u8", null, []);
    }

    /// <summary>
    /// The framework's own runtime, so arguments go through its real serialization (bUnit's fake
    /// never serializes them), with the registry import held until the test completes it.
    /// </summary>
    private sealed class HeldImportRuntime : JSRuntime
    {
        private readonly List<long> _imports = [];

        public bool ImportPending => _imports.Count > 0;

        public int Boots { get; private set; }

        public void CompleteImport()
        {
            foreach (long id in _imports.ToArray())
                Complete(id, """{"__jsObjectId":1}""");
        }

        protected override void BeginInvokeJS(
            long taskId, string identifier, string? argsJson, JSCallResultType resultType, long targetInstanceId) =>
            Begin(taskId, identifier);

        protected override void BeginInvokeJS(in JSInvocationInfo invocationInfo) =>
            Begin(invocationInfo.AsyncHandle, invocationInfo.Identifier);

        protected override void EndInvokeDotNet(
            DotNetInvocationInfo invocationInfo, in DotNetInvocationResult invocationResult) =>
            throw new NotSupportedException();

        private void Begin(long taskId, string identifier)
        {
            if (identifier == "import")
            {
                _imports.Add(taskId);
                return;
            }

            if (identifier == "boot")
                Boots++;
            Complete(taskId, "null");
        }

        private void Complete(long taskId, string result) =>
            DotNetDispatcher.EndInvokeJS(this, $"[{taskId},true,{result}]");
    }
}
