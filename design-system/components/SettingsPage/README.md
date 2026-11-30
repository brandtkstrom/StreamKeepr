The `/settings` page, for bookmarks and direct visits. The app's own Settings controls open the same sections in a sheet instead (`SettingsSheet`), so playback never stops. Signed in, it is three tabs, **Channels · Chat · Account**, one panel visible at a time, in a column capped at `form-max-width` (760px).

## Build it from

- **The page header:** an exit button (`SettingsExit`), then `MudText Typo.h5` "Settings" as the page's `h1`. The exit is a `MudIconButton Icon="@Icons.Material.Rounded.ArrowBack"` labelled "Exit settings" (`aria-keyshortcuts="Escape"`), with a tooltip ("Exit settings (Esc)") on a tight root. It goes back through browser history to the StreamKeepr page the viewer came from, or to Home (`/`) when the page was opened directly, from a bookmark, or after any full-page load (returning from Twitch sign-in, Disconnect). Esc does the same, except while typing in a field, with a modifier held, while a dialog, menu or other popover is open, or when the key repeats. One exit at a time: a double click or Esc with the button goes back once.
- Under the title, one `body2` / `text-secondary` line: "Changes save automatically."
- Signed in, a native tablist (`role="tablist"`, `[data-settings-tabs]`) of three `button role="tab"`s, **Channels** (with the channel count), **Chat**, **Account**, 48px tall, under a `divider` rule; the selected tab has a `primary` underline and `text-primary` text. Roving `tabindex`, ←/→ move and select (wrapping), and each tab's `aria-controls` names its `role="tabpanel"` (`aria-labelledby` back). All three panels stay mounted, so a half-typed channel or a dragged range survives a switch; the unselected ones are `hidden`.
- The URL fragment selects the tab: `#channels` (the default, also with no fragment), `#chat`, `#account`, and `#twitch` as an alias for Account, so "Add a channel" and "Manage Twitch connection" keep working. Switching replaces the fragment (`replace: true`) and never adds a history entry, so Back and the exit behave as before.
- Panels: **Channels** (`ChannelSettings`), **Chat** (`ChatSettings`) and **Account**, which holds the plain-HTTP `MudAlert Severity.Info Dense` (`role="note"`) when it applies, then:
  - **Twitch account** (`ManageAccounts`): the account's `ChannelAvatar` (`Size.Large`, its login's channel colour `channel-*`), the display name in `subtitle1`, the login in `caption`, a `success` dot with "Signed in" (the admin sign-in, not the EventSub connection), and an outlined "Disconnect" (a real form post). In private mode (`Auth:AllowedTwitchLogins` set) it is "Sign out" and leads to the sign-in page, like the account menu (`TwitchAccount`).
  - **Connection status** (`Wifi`): `ConnectionStatus`.
  Channels and Chat render bare in their panels (the tab names them); the Account cards keep their `SettingsSection` card and `h2`.
- Signed out: no tabs and no channel data. The plain-HTTP note (when it applies), the "Connect Twitch to manage channels" panel with the Twitch button (and the expired chip when the session lapsed), then **Chat**, the viewer's own preference, which needs no sign-in.
- About stays below the tabs (and below the signed-out panel).
- Render the tabs, the sections and the signed-out panel as one shared component (`SettingsSections`), so the page and the sheet never drift. Inside the sheet it stacks the same controls without tabs (`Tabbed` off).
- Below `Breakpoint.Md`, Settings is current in the bottom bar, and the page pads its bottom by `bottom-bar-height`.

Everything maps to `Settings.razor`. The app is dark only, so there is no theme setting.

## Rules

- "Previous page" means a page this tab's StreamKeepr session (the Blazor circuit) has shown; only a change of path counts. A viewer who opens Settings directly, goes Home, then uses the browser's Back button and exits leaves the app: accepted.

## Later (not built in #179)

- Pressing the app bar's Settings button again exits.
- The app bar's Settings button shows as current (`aria-current="page"`, `primary` tint) on Md and up.
- Below `Breakpoint.Md`, the dense top bar's back arrow is the exit.
