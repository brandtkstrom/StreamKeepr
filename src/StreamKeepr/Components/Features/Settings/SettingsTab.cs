namespace StreamKeepr.Components.Features.Settings;

/// <summary>The Settings page's tabs (details/auth/settings contract §8), selected by URL fragment.</summary>
public enum SettingsTab
{
    Channels,
    Chat,
    Recordings,
    Account,
}

public static class SettingsTabs
{
    /// <summary>
    /// The tab a URL's fragment selects: <c>#chat</c>, <c>#recordings</c>, <c>#account</c> and its older alias
    /// <c>#twitch</c>. Anything else, including no fragment, is Channels.
    /// </summary>
    public static SettingsTab FromUri(string uri)
    {
        string fragment = new Uri(uri, UriKind.Absolute).Fragment;
        return fragment.ToLowerInvariant() switch
        {
            "#chat" => SettingsTab.Chat,
            "#recordings" => SettingsTab.Recordings,
            "#account" or "#twitch" => SettingsTab.Account,
            _ => SettingsTab.Channels,
        };
    }

    /// <summary>The fragment (without <c>#</c>) the tab writes to the URL.</summary>
    public static string Fragment(this SettingsTab tab) => tab switch
    {
        SettingsTab.Chat => "chat",
        SettingsTab.Recordings => "recordings",
        SettingsTab.Account => "account",
        _ => "channels",
    };

    /// <summary><paramref name="uri"/> with its fragment replaced by the one for <paramref name="tab"/>.</summary>
    public static string WithTab(string uri, SettingsTab tab)
    {
        UriBuilder builder = new(uri) { Fragment = tab.Fragment() };
        return builder.Uri.AbsoluteUri;
    }
}
