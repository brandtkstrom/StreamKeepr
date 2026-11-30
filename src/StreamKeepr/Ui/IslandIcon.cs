using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.AspNetCore.Components;

namespace StreamKeepr.Ui;

/// <summary>
/// A MudBlazor Material Rounded glyph as a plain inline <c>&lt;svg&gt;</c>, for the JS-owned islands
/// (player, stats, chat) that must not contain MudBlazor components (ADR 0012, issue #180), and for
/// any other control whose module swaps its glyph.
/// </summary>
/// <remarks>
/// The <c>data-icon</c> value is the <c>Icons.Material.Rounded</c> field name. Modules swap glyphs
/// from <c>wwwroot/js/island-icons.js</c>, which mirrors the same markup and names; IslandIconTests
/// keeps that copy equal to the MudBlazor constants.
/// </remarks>
public static class IslandIcon
{
    private static readonly ConcurrentDictionary<string, MarkupString> Cache = new(StringComparer.Ordinal);

    /// <summary>The decorative SVG for <paramref name="name"/>, e.g. <c>PlayArrow</c>.</summary>
    /// <exception cref="ArgumentException">No Material Rounded glyph has that name.</exception>
    public static MarkupString Svg(string name) => Build(name, typeof(MudBlazor.Icons.Material.Rounded));

    /// <summary>
    /// The Material Outlined glyph, for the "off" half of a filled/outlined pair (design system:
    /// fill shows an "on" state only). Outlined glyphs are not mirrored in island-icons.js, so
    /// only Blazor-rendered controls use them.
    /// </summary>
    /// <exception cref="ArgumentException">No Material Outlined glyph has that name.</exception>
    public static MarkupString OutlinedSvg(string name) => Build(name, typeof(MudBlazor.Icons.Material.Outlined));

    private static MarkupString Build(string name, Type family)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Cache.GetOrAdd($"{family.Name}:{name}", _ =>
        {
            FieldInfo? field = family.GetField(name, BindingFlags.Public | BindingFlags.Static);
            if (field?.GetValue(null) is not string glyph)
                throw new ArgumentException($"Icons.Material.{family.Name} has no glyph named '{name}'.", nameof(name));

            return new MarkupString(
                $"<svg viewBox=\"0 0 24 24\" aria-hidden=\"true\" focusable=\"false\" data-icon=\"{name}\">{glyph}</svg>");
        });
    }
}
