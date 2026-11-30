using Bunit;
using Microsoft.JSInterop;
using StreamKeepr.Components.Features.Settings;

namespace StreamKeepr.Tests.Ui;

public sealed class SettingsSectionTests
{
    [Fact]
    public async Task A_section_is_labelled_by_its_h2()
    {
        await using var context = CreateContext();

        var cut = context.Render<SettingsSection>(Section);

        var heading = cut.Find("section > div > h2");
        Assert.Equal("Channels", heading.TextContent.Trim());
        Assert.Equal(heading.Id, cut.Find("section").GetAttribute("aria-labelledby"));
    }

    private static void Section(ComponentParameterCollectionBuilder<SettingsSection> parameters) => parameters
        .Add(section => section.HeadingId, "sk-settings-channels")
        .Add(section => section.Title, "Channels")
        .Add(section => section.Icon, MudBlazor.Icons.Material.Rounded.LiveTv);

    private static BunitContext CreateContext()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddStreamKeeprMudServices();
        return context;
    }
}
